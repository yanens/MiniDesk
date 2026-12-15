using System.Security.Cryptography;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using MiniDesk.App.Controls;
using MiniDesk.Core;
using MiniDesk.Core.Connections;
using MiniDesk.Core.Input;
using MiniDesk.Core.Localization;
using MiniDesk.Windows.Input;
using MiniDesk.Windows.Security;
namespace MiniDesk.App.Services;

/// <summary>What the bridge needs to know about its connection; supplied by RdpSessionViewModel.</summary>
public sealed record MouseBridgeOwner(
    string Name,
    Func<ConnectionProfile> Profile,
    Func<Window?> HostWindow,
    Func<DesktopDisplayHost?> Surface,
    Func<bool> CanCapture,
    Func<bool> IsViewOnly,
    Func<bool> FocusDesktop,
    Func<HotkeyGesture?> Hotkey);   // latest saved Settings › General shortcut; null = disabled

/// <summary>
/// One connection's 3D relative mouse bridge: foreground Raw Input → TCP → tools/mouse-receiver in the target session.
/// Every exit path is fail-open: Stop() frees the cursor (ClipCursor(NULL) first), releases mouse capture and the
/// mouse Raw Input registration, sends button-up events for anything held, then closes the socket.
/// </summary>
public sealed class MouseBridgeSession : IDisposable
{
    public const string LogModule="MouseBridge";
    readonly MouseBridgeOwner owner;
    readonly FileLog log;
    readonly UserDialogs dialogs;
    readonly Dispatcher dispatcher=Dispatcher.CurrentDispatcher;
    readonly DispatcherTimer watchdog=new(){Interval=TimeSpan.FromMilliseconds(250)};
    readonly MouseButtonState buttons=new();
    RawMouseCaptureControl? capture;
    RelativeMouseClient? client;
    Window? observedWindow;
    bool starting,disposed;
    HotkeyGesture? reportedConflict;
    public MouseBridgeSession(MouseBridgeOwner owner,FileLog log,UserDialogs dialogs)
    {
        this.owner=owner;this.log=log;this.dialogs=dialogs;
        watchdog.Tick+=(_,_)=>Evaluate();
    }
    public bool IsActive=>capture?.IsCapturing==true&&client?.IsConnected==true;
    public bool IsStarting=>starting;
    /// <summary>The configured hotkey could not be registered (another program owns it).</summary>
    public bool IsHotkeyConflict=>capture?.ArmFailed==true;
    /// <summary>The configured toggle hotkey ("Alt+F12"), or "" when disabled.</summary>
    public string HotkeyDisplay=>owner.Hotkey()?.Display??"";
    /// <summary>Raised on the UI thread whenever IsActive may have changed.</summary>
    public event Action? Changed;
    /// <summary>Short status for the connection's detail line (UI thread).</summary>
    public event Action<string>? Status;

    /// <summary>Binds to the current display host (called on every mount). Any previous capture ends first.</summary>
    public void Attach(DesktopDisplayHost surface)
    {
        if(disposed)return;
        Detach();
        capture=surface.MouseCapture;
        capture.MouseInput+=OnMouseInput;capture.ToggleRequested+=OnToggleRequested;capture.CaptureLost+=OnCaptureLost;
        watchdog.Start();
    }
    public void Detach()
    {
        Stop("display host released");
        if(capture!=null)
        {
            capture.MouseInput-=OnMouseInput;capture.ToggleRequested-=OnToggleRequested;capture.CaptureLost-=OnCaptureLost;
            capture.Disarm();capture=null;
        }
        watchdog.Stop();ObserveWindow(null);
    }
    public Task ToggleAsync()
    {
        if(IsActive){Stop("toggle");return Task.CompletedTask;}
        return StartAsync();
    }
    public async Task StartAsync()
    {
        if(disposed||starting||IsActive||capture==null)return;
        var profile=owner.Profile();
        if(!profile.RelativeBridgeEnabled){Status?.Invoke(Text.T("MouseBridgeNotEnabled"));return;}
        if(owner.IsViewOnly()){Status?.Invoke(Text.T("MouseBridgeViewOnly"));return;}
        if(!owner.CanCapture()||!ForegroundReady(out _)){Status?.Invoke(Text.T("MouseBridgeNotReady"));return;}
        if(!profile.HasBridgeToken){Report(Text.T("MouseBridgeNoToken"));return;}
        starting=true;Changed?.Invoke();
        string endpoint=$"{profile.RelativeBridgeHost}:{profile.RelativeBridgePort}";
        byte[]? digest=null;
        RelativeMouseClient? connected=null;
        try
        {
            char[] token=CredentialVault.Unprotect(profile.EncryptedBridgeToken!,CredentialVault.RelativeMouseTokenPurpose);
            try {digest=RelativeMouseProtocol.TokenDigest(token);}
            finally {Array.Clear(token);}
            log.Write("Info",LogModule,$"[{owner.Name}] connecting to receiver {endpoint}");
            connected=await RelativeMouseClient.ConnectAsync(profile.RelativeBridgeHost,profile.RelativeBridgePort,digest);
        }
        catch(MouseBridgeException error)
        {
            log.Write("Warning",LogModule,$"[{owner.Name}] {error.Kind}: {error.Message}");
            Report(Text.F(error.Kind switch
            {
                MouseBridgeFailure.Rejected=>"MouseBridgeRejected",
                MouseBridgeFailure.Timeout=>"MouseBridgeTimeout",
                _=>"MouseBridgeUnreachable",
            },endpoint));
            return;
        }
        catch(Exception error) when(error is CryptographicException or FormatException or ArgumentException)
        {
            log.Write("Warning",LogModule,$"[{owner.Name}] bridge token unusable: {error.GetType().Name}");
            Report(Text.T("MouseBridgeTokenUnreadable"));
            return;
        }
        finally
        {
            if(digest!=null)CryptographicOperations.ZeroMemory(digest);
            starting=false;Changed?.Invoke();
        }
        // Anything may have changed while connecting (tab switch, Alt+Tab, view-only, disconnect): re-check.
        if(disposed||capture==null||!owner.CanCapture()||owner.IsViewOnly()||!ForegroundReady(out var surface))
        {
            await connected.DisposeAsync();
            Status?.Invoke(Text.T("MouseBridgeNotReady"));
            return;
        }
        client=connected;buttons.Clear();
        client.Disconnected+=OnClientDisconnected;
        // Keyboard stays on the RDP channel: give the remote input window focus before taking the mouse.
        owner.FocusDesktop();
        ArmHotkey();   // optional: if another program owns it (or it is disabled), the toolbar toggle still works
        if(!capture.StartCapture(surface.ViewportScreenBounds))
        {
            Stop("capture could not start");
            Report(Text.T("MouseBridgeCaptureFailed"));
            return;
        }
        log.Write("Info",LogModule,$"[{owner.Name}] 3D mouse captured via {endpoint}");
        Status?.Invoke(HotkeyDisplay is {Length:>0} keys?Text.F("MouseBridgeActiveHint",keys):Text.T("MouseBridgeActiveHintNoHotkey"));
        Changed?.Invoke();
    }
    /// <summary>Fail-open release; idempotent and safe from any path.</summary>
    public void Stop(string reason)
    {
        bool wasActive=capture?.IsCapturing==true||client!=null;
        capture?.StopCapture();
        var current=client;client=null;
        if(current!=null)
        {
            current.Disconnected-=OnClientDisconnected;
            foreach(var release in RelativeMouseProtocol.ReleaseAll(buttons))current.Post(release);
            _ = CloseAsync(current);
        }
        buttons.Clear();
        if(wasActive)
        {
            log.Write("Info",LogModule,$"[{owner.Name}] 3D mouse released: {reason}");
            Changed?.Invoke();
        }
    }
    static async Task CloseAsync(RelativeMouseClient current)
    {
        try {await current.DisposeAsync();}
        catch(Exception error) when(error is System.IO.IOException or ObjectDisposedException){}
    }
    void OnMouseInput(MouseBridgePacket packet)
    {
        if(client is not {} current)return;
        if(current.Post(packet))buttons.Track(packet);
    }
    void OnToggleRequested()
    {
        if(IsActive)Stop($"hotkey ({HotkeyDisplay})");
        else _ = StartAsync();
    }
    void OnCaptureLost(string reason)=>Stop(reason);
    void OnClientDisconnected(string reason)=>dispatcher.BeginInvoke(()=>
    {
        Stop("bridge: "+reason);
        Status?.Invoke(Text.F("MouseBridgeLost",reason));
    });
    void Report(string message)
    {
        Status?.Invoke(message);
        if(!disposed)dialogs.Error(message);
    }
    bool ForegroundReady(out DesktopDisplayHost surface)
    {
        surface=owner.Surface()!;
        var window=owner.HostWindow();
        if(window==null||surface==null)return false;
        nint hwnd=new WindowInteropHelper(window).Handle;
        return hwnd!=0&&window.IsActive&&window.IsVisible&&window.WindowState!=WindowState.Minimized
            &&surface.IsVisible&&surface.IsSurfaceVisible&&!surface.ViewportScreenBounds.IsEmpty
            &&RawMouseCaptureControl.ForegroundWindow==hwnd;
    }
    /// <summary>
    /// Registers the configured gesture (re-registers when it changed). A failure is logged and surfaced once per
    /// gesture per arm cycle, never on every watchdog tick.
    /// </summary>
    void ArmHotkey()
    {
        if(capture==null)return;
        var gesture=owner.Hotkey();
        if(gesture==null)
        {
            bool had=capture.ArmFailed||reportedConflict!=null;
            capture.ReleaseHotkey();reportedConflict=null;   // disabled: never touches an active capture
            if(had)Changed?.Invoke();
            return;
        }
        bool wasConflict=capture.ArmFailed;
        if(capture.Arm(gesture)){if(wasConflict||reportedConflict!=null){reportedConflict=null;Changed?.Invoke();}return;}
        if(!capture.ArmFailed||reportedConflict==gesture)return;
        reportedConflict=gesture;
        log.Write("Warning",LogModule,$"[{owner.Name}] 3D mouse hotkey {gesture.Display} could not be registered (Win32 {capture.LastArmError}); another app may own it");
        Changed?.Invoke();
    }
    /// <summary>
    /// Settings › General was saved: applies a changed shortcut at once. When this window is foreground-ready the new
    /// gesture replaces the old one in place (an active capture is kept); otherwise the old one is simply removed.
    /// </summary>
    public void RefreshHotkey()
    {
        if(capture==null||disposed)return;
        var gesture=owner.Hotkey();
        if(capture.ArmedGesture==gesture&&!(gesture==null&&capture.ArmFailed))return;
        reportedConflict=null;
        if(owner.Profile().RelativeBridgeEnabled&&owner.CanCapture()&&!owner.IsViewOnly()&&ForegroundReady(out _))ArmHotkey();   // swaps in place; capture kept
        else capture.ReleaseHotkey();   // not foreground: the watchdog arms the new gesture when this window is active again
        Changed?.Invoke();
    }
    /// <summary>
    /// 250 ms watchdog (and the window Deactivated/StateChanged handlers, view-only and connection changes):
    /// the toggle hotkey registration follows the active foreground connection with the bridge enabled and is
    /// removed the moment that stops being true; capture ends the moment any condition fails.
    /// </summary>
    public void Evaluate()
    {
        if(capture==null||disposed)return;
        ObserveWindow(owner.HostWindow());
        if(!owner.Profile().RelativeBridgeEnabled||!owner.CanCapture()||owner.IsViewOnly()||!ForegroundReady(out var surface))
        {
            if(capture.IsCapturing||client!=null)Stop("focus, visibility or connection changed");
            if(capture.IsArmed||capture.ArmFailed){capture.Disarm();if(reportedConflict!=null){reportedConflict=null;Changed?.Invoke();}}
            return;
        }
        if(!capture.IsArmed)ArmHotkey();
        if(capture.IsCapturing)
        {
            if(client?.IsConnected!=true){Stop("bridge not connected");return;}
            capture.UpdateClip(surface.ViewportScreenBounds);
        }
    }
    void ObserveWindow(Window? window)
    {
        if(ReferenceEquals(window,observedWindow))return;
        if(observedWindow!=null){observedWindow.Deactivated-=OnWindowChanged;observedWindow.StateChanged-=OnWindowChanged;observedWindow.LocationChanged-=OnWindowChanged;}
        observedWindow=window;
        if(window!=null){window.Deactivated+=OnWindowChanged;window.StateChanged+=OnWindowChanged;window.LocationChanged+=OnWindowChanged;}
    }
    void OnWindowChanged(object? sender,EventArgs e)=>Evaluate();
    public void Dispose()
    {
        if(disposed)return;
        Detach();disposed=true;
    }
}
