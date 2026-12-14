using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MiniDesk.App.Controls;
using MiniDesk.App.Services;
using MiniDesk.App.Views;
using MiniDesk.Core;
using MiniDesk.Core.Connections;
using MiniDesk.Core.Displays;
using MiniDesk.Core.Input;
using MiniDesk.Core.Localization;
using MiniDesk.Core.Sessions;
using MiniDesk.Core.Windows;
using MiniDesk.Windows.Rdp;
namespace MiniDesk.App.ViewModels;

/// <summary>One "Remote keys" menu entry: localized description plus the physical key combination.</summary>
public sealed class RemoteKeyOption(RemoteKeyCombo combo,string key) : ObservableObject
{
    public RemoteKeyCombo Combo {get;}=combo;
    public string Keys {get;}=RemoteKeySequence.Display(combo);
    public string Name=>Text.T(key);
    public void Refresh()=>Raise(nameof(Name));
}
/// <summary>Main-window services a session needs; supplied by MainWindow.</summary>
public sealed record WorkbenchContext(Window Main,Grid EmbeddedSurface,WindowFullscreen MainFullscreen,FileLog Log,UserDialogs Dialogs);

/// <summary>
/// One open RDP connection (tab or detached window). Owns its pooled SessionManager/controller, its own
/// DesktopDisplayHost and timers; operations here never touch any other connection.
/// </summary>
public sealed class RdpSessionViewModel : ObservableObject
{
    readonly PooledSession<RdpSessionController> entry;
    readonly WorkbenchContext context;
    readonly Dispatcher dispatcher=Dispatcher.CurrentDispatcher;
    readonly CancellationTokenSource lifetime=new();
    readonly DispatcherTimer resizeTimer=new(){Interval=ResizeDebouncer.Delay};
    readonly DispatcherTimer confirmationTimer=new(){Interval=TimeSpan.FromSeconds(4)};
    readonly Stopwatch clock=Stopwatch.StartNew();
    readonly List<AsyncCommand> commands=[];
    readonly MouseBridgeSession bridge;
    DesktopDisplayHost? surface;
    DesktopWindow? window;
    WindowFullscreen? windowFullscreen;
    PixelSize viewport;
    string scaleMode,details=Text.T("Ready");
    bool busy,selected,relativeMouse,transportConnected,closed,fullscreenApplied;
    Exception? lastError;
    public RdpSessionViewModel(PooledSession<RdpSessionController> entry,WorkbenchContext context)
    {
        this.entry=entry;this.context=context;scaleMode=entry.Profile.ScaleMode;
        AsyncCommand Command(Func<Task> action,Func<bool>? allowed=null){var c=new AsyncCommand(()=>Guard(action),()=>!busy&&!closed&&(allowed?.Invoke()??true));commands.Add(c);return c;}
        ConnectCommand=Command(()=>ConnectAsync(false),()=>!IsConnected&&!IsWorking);
        ReconnectCommand=Command(()=>ConnectAsync(true));
        DisconnectCommand=Command(DisconnectAsync,()=>IsConnected);
        PopoutCommand=Command(()=>MoveAsync(DesktopLocation.Detached),()=>!IsDetached&&!entry.Presentation.Moving);
        ReturnCommand=Command(()=>MoveAsync(DesktopLocation.Embedded),()=>IsDetached&&!entry.Presentation.Moving);
        CloseCommand=Command(()=>{CloseRequested?.Invoke(this);return Task.CompletedTask;});
        FullscreenCommand=new(()=>{ToggleFullscreen();return Task.CompletedTask;});
        ToggleViewOnlyCommand=new(()=>{IsViewOnly=!IsViewOnly;return Task.CompletedTask;});
        ShowWindowCommand=new(()=>{ShowDetachedWindow();return Task.CompletedTask;},()=>IsDetached);
        bridge=new(new MouseBridgeOwner(entry.Profile.Name,()=>BridgeProfile,()=>IsDetached?window:context.Main,()=>surface,
            ()=>!closed&&IsConnected&&(IsDetached||selected)&&!entry.Presentation.Moving,()=>IsViewOnly,()=>surface?.FocusDesktop()==true),context.Log,context.Dialogs);
        // Not wrapped in Guard: the bridge must not mark the connection busy (CanCapture would then refuse).
        ToggleMouseBridgeCommand=new(()=>bridge.ToggleAsync(),()=>!closed&&IsConnected&&IsMouseBridgeAvailable&&!bridge.IsStarting);
        SendRemoteKeysCommand=new(SendRemoteKeysAsync,_=>CanSendRemoteKeys);
        bridge.Changed+=OnBridgeChanged;bridge.Status+=OnBridgeStatus;
        entry.Manager.StateChanged+=OnState;
        Controller.TransportConnected+=OnTransportConnected;Controller.ActualSizeChanged+=OnActualSize;Controller.MouseInputModeChanged+=OnMouseInputMode;Controller.FocusReleased+=OnFocusReleased;
        resizeTimer.Tick+=OnResizeDue;confirmationTimer.Tick+=OnConfirmationTimeout;
        context.MainFullscreen.Changed+=OnFullscreenChanged;
        Mount(context.EmbeddedSurface);
    }
    RdpSessionController Controller=>entry.Backend;
    public string Id=>entry.Id;
    /// <summary>Settings of the current/next connection (refreshed from the saved profile on every connect).</summary>
    public ConnectionProfile Profile=>Controller.Profile;
    public string Name=>Profile.Name;
    /// <summary>Latest saved settings for this connection (bridge token/port may change after the tab opened).</summary>
    public Func<string,ConnectionProfile?>? ProfileLookup {get;set;}
    ConnectionProfile BridgeProfile=>ProfileLookup?.Invoke(Id)??Profile;
    public bool IsMouseBridgeAvailable=>BridgeProfile.RelativeBridgeEnabled;
    public bool IsMouseBridgeActive=>bridge.IsActive;
    public AsyncCommand ToggleMouseBridgeCommand {get;}
    /// <summary>Fail-open release requested from outside (sidebar page switch, main window closing).</summary>
    public void ReleaseMouseBridge(string reason)=>bridge.Stop(reason);
    void OnBridgeChanged(){Raise(nameof(IsMouseBridgeActive));Raise(nameof(DisplayMetrics));ToggleMouseBridgeCommand.Refresh();}
    void OnBridgeStatus(string message)=>Details=message;
    public string Endpoint=>Profile.Endpoint;
    /// <summary>Toolbar "Remote keys" entries (shared; refreshed on language change).</summary>
    public static RemoteKeyOption[] SharedRemoteKeyOptions {get;}=
    [
        new(RemoteKeyCombo.Win,"RemoteKeyWin"),new(RemoteKeyCombo.WinTab,"RemoteKeyWinTab"),new(RemoteKeyCombo.AltTab,"RemoteKeyAltTab"),
        new(RemoteKeyCombo.WinD,"RemoteKeyWinD"),new(RemoteKeyCombo.CtrlShiftEsc,"RemoteKeyCtrlShiftEsc"),new(RemoteKeyCombo.CtrlAltEnd,"RemoteKeyCtrlAltEnd"),
    ];
    public RemoteKeyOption[] RemoteKeyOptions=>SharedRemoteKeyOptions;
    public bool CanSendRemoteKeys=>!closed&&IsConnected&&!IsViewOnly;
    public RelayCommand SendRemoteKeysCommand {get;}
    /// <summary>
    /// Sends a system shortcut to the remote through IMsRdpClientNonScriptable::SendKeys (no local hook, no
    /// SendInput). The remote input window gets focus first and again afterwards (the menu returns focus to WPF).
    /// </summary>
    async Task SendRemoteKeysAsync(object? parameter)
    {
        RemoteKeyCombo? combo=parameter switch {RemoteKeyOption option=>option.Combo,RemoteKeyCombo value=>value,_=>null};
        if(combo is not {} keys||!CanSendRemoteKeys)return;
        string label=RemoteKeySequence.Display(keys);
        _ = FocusDesktop();
        try
        {
            if(Controller.TrySendRemoteKeys(keys))context.Log.Write("Info",LogModule,$"RemoteKeys sent: {label}");
            else Details=Text.F("RemoteKeysUnavailable",label);
        }
        catch(Exception error)
        {
            Details=Text.F("RemoteKeysFailed",label);
            context.Log.Write("Warning",LogModule,$"RemoteKeys {label} failed 0x{error.HResult:X8}: {error.Message}",error.HResult);
        }
        await Dispatcher.Yield(DispatcherPriority.Input);
        ScheduleFocus();
    }
    public SessionState State=>entry.Manager.State;
    public string StateLabel=>Text.T("State"+State);
    public bool IsConnected=>State==SessionState.Connected;
    public bool IsWorking=>State is SessionState.Checking or SessionState.Initializing or SessionState.Connecting or SessionState.Disconnecting or SessionState.LoggingOff;
    /// <summary>connected | working | failed | idle — drives the status dot.</summary>
    public string StatusKind=>IsConnected?"connected":IsWorking?"working":State==SessionState.Failed?"failed":"idle";
    public bool IsDetached=>entry.Presentation.Location==DesktopLocation.Detached;
    public bool IsFullscreen=>IsDetached?windowFullscreen?.IsFullscreen==true:selected&&context.MainFullscreen.IsFullscreen;
    public bool DesktopHasKeyboardFocus=>surface?.DesktopHasKeyboardFocus==true;
    public string Details {get=>details;private set=>Set(ref details,value);}
    public string ConnectedTime=>Controller.ConnectedAt is {} at?(DateTimeOffset.Now-at).ToString(@"hh\:mm\:ss"):"--";
    public bool IsSelected
    {
        get=>selected;
        set{if(selected==value)return;selected=value;if(!value)bridge.Stop("tab switch");Raise();UpdateSurfaceVisibility();if(value&&IsConnected&&!IsDetached)ScheduleFocus();}
    }
    public bool IsViewOnly
    {
        get=>entry.ViewOnly;
        set
        {
            if(entry.ViewOnly==value)return;
            // Controller owns the ActiveX lock; the surface only mirrors it for focus handling.
            if(value)bridge.Stop("view-only lock");   // mutually exclusive with 3D mouse capture
            entry.ViewOnly=value;Controller.SetViewOnly(value);surface?.SetViewOnly(value);bridge.Evaluate();
            context.Log.Write("Info",LogModule,value?"View-only lock on":"View-only lock off");
            Raise();Raise(nameof(DisplayMetrics));Raise(nameof(CanSendRemoteKeys));SendRemoteKeysCommand.Refresh();
        }
    }
    public string ScaleMode
    {
        get=>scaleMode;
        set{if(value==null||!Enum.TryParse<DisplayMode>(value,out var parsed)||!Enum.IsDefined(parsed)||value==scaleMode)return;scaleMode=value;entry.Resolution.Retry();Raise();ApplyDisplay();QueueDynamic();}
    }
    /// <summary>Display scaling choices shared by every tab and detached window (refreshed on language change).</summary>
    public static LocalizedOption[] SharedModeOptions {get;}=[new("Fit","ModeFit"),new("Actual","ModeActual"),new("Fill","ModeFill"),new("Dynamic","ModeDynamic")];
    public LocalizedOption[] ModeOptions=>SharedModeOptions;
    DisplayMode Mode=>Enum.TryParse<DisplayMode>(scaleMode,out var mode)?mode:DisplayMode.Fit;
    public string DisplayMetrics
    {
        get
        {
            var resolution=entry.Resolution;
            string actual=resolution.Actual is {} a?$"{a.Width} × {a.Height}":Text.T("UnknownResolution");
            string scale=resolution.Actual!=null&&surface?.EffectiveScale is {} applied?applied.ToString("P1"):"--";
            bool limited=resolution.Actual is {} size&&Mode==DisplayMode.Fill&&viewport.Width>0&&Math.Max((double)viewport.Width/size.Width,(double)viewport.Height/size.Height)>3;
            return Text.F("DisplayMetrics",actual,$"{viewport.Width} × {viewport.Height}",scale,Text.T("Mode"+Mode),Text.T(relativeMouse?"On":"Off"),Text.T(IsViewOnly?"On":"Off"))
                +(bridge.IsActive?" · "+Text.T("MouseBridgeActiveHint"):"")+(limited?" · "+Text.T("ZoomLimited"):"")+(resolution.Pending!=null?" · "+Text.T("ResolutionWaiting"):resolution.ReconnectRequired?" · "+Text.T("DynamicReconnect"):"");
        }
    }
    public AsyncCommand ConnectCommand {get;}public AsyncCommand ReconnectCommand {get;}public AsyncCommand DisconnectCommand {get;}
    public AsyncCommand PopoutCommand {get;}public AsyncCommand ReturnCommand {get;}public AsyncCommand CloseCommand {get;}
    public AsyncCommand FullscreenCommand {get;}public AsyncCommand ToggleViewOnlyCommand {get;}public AsyncCommand ShowWindowCommand {get;}
    public event Action<RdpSessionViewModel>? CloseRequested;
    public event Action<RdpSessionViewModel>? ActivationRequested;
    public event Action<RdpSessionViewModel>? StatusChanged;
    public event Action<RdpSessionViewModel,DesktopWindowPlacement>? PlacementChanged;
    string LogModule=>$"RDP/{Name}";
    async Task Guard(Func<Task> action)
    {
        if(busy||closed)return;busy=true;Refresh();
        try{await action();}
        catch(Exception e){lastError=e;Details=Text.Error(e);context.Log.Write("Error",LogModule,e.Message,e.HResult);}
        finally{busy=false;Refresh();}
    }
    /// <summary>First connect after the tab is shown; waits for layout so the HWND host exists.</summary>
    public Task StartAsync()=>Guard(async()=>{await Dispatcher.Yield(DispatcherPriority.Loaded);await ConnectAsync(false);});
    async Task ConnectAsync(bool reconnect)
    {
        entry.Resolution.Reset();confirmationTimer.Stop();entry.Resize.Clear();transportConnected=false;
        // Apply settings edited since the tab opened (keyboard hook mode, Windows key, audio, ...) on this connect.
        if(ProfileLookup?.Invoke(Id) is {} saved)
        {
            try {Controller.QueueProfile(ConnectionStore.Snapshot(saved));}
            catch(Exception error) when(error is ArgumentException or System.IO.InvalidDataException)
            {context.Log.Write("Warning",LogModule,$"Saved settings not applied: {error.Message}");}
        }
        var size=new PixelSize(Profile.Resolution.Width,Profile.Resolution.Height);
        if(Mode==DisplayMode.Dynamic&&viewport.Width>0&&viewport.Height>0)size=DisplayGeometry.Normalize(viewport);
        Controller.Width=size.Width;Controller.Height=size.Height;
        Details=Text.F("ConnectingTo",Endpoint);
        var result=reconnect?await entry.Manager.ReconnectAsync(lifetime.Token):await entry.Manager.ConnectAsync(lifetime.Token);
        Show(result);ApplyDisplay();Raise(nameof(Name));Raise(nameof(Endpoint));
        if(IsConnected)
        {
            if(surface!=null)UpdateViewport(surface.Viewport);
            QueueDynamic();
            if(Profile.PreferFullscreen&&!fullscreenApplied&&!IsFullscreen){fullscreenApplied=true;ToggleFullscreen();}
            if(IsSelected||IsDetached)ScheduleFocus();
            // One diagnostic line after the post-login focus attempt has run.
            _ = dispatcher.BeginInvoke(DispatcherPriority.ContextIdle,()=>{if(!closed&&IsConnected&&!Controller.Host.IsDisposed)Controller.Host.LogKeyboardFocus("login");});
        }
    }
    async Task DisconnectAsync(){Show(await entry.Manager.DisconnectAsync(lifetime.Token));}
    /// <summary>Disconnect only (never sign out) and release all native resources of this connection.</summary>
    public async Task<SessionResult> ShutdownAsync(SessionPool<RdpSessionController> pool)
    {
        if(closed)return new(true,"Closed");
        closed=true;bridge.Stop("connection closed");lifetime.Cancel();resizeTimer.Stop();confirmationTimer.Stop();Refresh();
        if(IsFullscreen&&!IsDetached)context.MainFullscreen.Exit();
        SessionResult result;
        try {result=IsConnected||IsWorking?await entry.Manager.DisconnectAsync(CancellationToken.None):new(true,"Not connected");}
        catch(Exception e){result=new(false,e.Message,e.HResult);}
        SavePlacement();
        Unhook();
        Unmount();bridge.Dispose();
        if(window!=null){window.CloseOwnedDisplay();window=null;windowFullscreen=null;}
        pool.Release(entry);
        context.Log.Write("Info",LogModule,$"Connection closed (disconnect only): {result.Message}");
        return result;
    }
    void Unhook()
    {
        entry.Manager.StateChanged-=OnState;bridge.Changed-=OnBridgeChanged;bridge.Status-=OnBridgeStatus;
        Controller.TransportConnected-=OnTransportConnected;Controller.ActualSizeChanged-=OnActualSize;Controller.MouseInputModeChanged-=OnMouseInputMode;Controller.FocusReleased-=OnFocusReleased;
        resizeTimer.Tick-=OnResizeDue;confirmationTimer.Tick-=OnConfirmationTimeout;context.MainFullscreen.Changed-=OnFullscreenChanged;
    }
    void Show(SessionResult result){Details=result.Success?Text.T("Done"):Text.F("OperationFailed",result.Message)+(result.ErrorCode.HasValue?$" Error={result.ErrorCode}":"");}
    void Mount(Grid parent)
    {
        surface=new(Controller.Host);surface.ViewportChanged+=UpdateViewport;surface.SetViewOnly(IsViewOnly);bridge.Attach(surface);
        parent.Children.Add(surface);UpdateSurfaceVisibility();ApplyDisplay();
    }
    void Unmount()
    {
        if(surface==null)return;bridge.Detach();surface.ViewportChanged-=UpdateViewport;
        if(surface.Parent is Grid grid)grid.Children.Remove(surface);
        surface.ReleaseRdp();surface=null;
    }
    void UpdateSurfaceVisibility()
    {
        // Hidden tabs keep their connection; only the WPF/HWND visibility changes.
        if(surface!=null)surface.Visibility=IsDetached||selected?Visibility.Visible:Visibility.Collapsed;
    }
    /// <summary>Plan B: disconnect → 1 s grace → rebuild this connection's own AxHost → mount → single reconnect.</summary>
    async Task MoveAsync(DesktopLocation target)
    {
        if(IsConnected&&!context.Dialogs.Confirm(Text.T("ConfirmDisplayMove")))return;
        bridge.Stop("display move");
        if(!entry.Presentation.Begin(target))return;
        bool connected=IsConnected;
        entry.Resolution.Reset();confirmationTimer.Stop();entry.Resize.Clear();transportConnected=false;Details=Text.T("DisplayReconnecting");
        try
        {
            if(connected)
            {
                var result=await entry.Manager.DisconnectAsync(lifetime.Token);
                if(!result.Success)throw new InvalidOperationException(result.Message);
                // OnDisconnected precedes client teardown on the tested machine. One grace period, one reconnect; never a retry loop.
                await Task.Delay(TimeSpan.FromSeconds(1),lifetime.Token);
            }
            if(IsFullscreen)(IsDetached?windowFullscreen:context.MainFullscreen)?.Exit();
            Unmount();Controller.ReplaceDisplayHost(new RdpActiveXHost());
            if(target==DesktopLocation.Detached)
            {
                window=new DesktopWindow{DataContext=this,Language=context.Main.Language};
                windowFullscreen=new(window);windowFullscreen.Changed+=OnFullscreenChanged;
                window.ReturnRequested+=OnWindowReturnRequested;window.FocusDesktopRequested+=FocusFromWindow;window.RemoteHasKeyboardFocus=()=>DesktopHasKeyboardFocus;
                var placement=Profile.Window;window.Width=placement.Width;window.Height=placement.Height;
                if(placement.Left is {} left&&placement.Top is {} top)
                {window.Left=Math.Clamp(left,SystemParameters.VirtualScreenLeft,SystemParameters.VirtualScreenLeft+SystemParameters.VirtualScreenWidth-160);window.Top=Math.Clamp(top,SystemParameters.VirtualScreenTop,SystemParameters.VirtualScreenTop+SystemParameters.VirtualScreenHeight-100);}
                entry.Presentation.Commit(target);
                Mount(window.Surface);window.Show();
            }
            else
            {
                SavePlacement();CloseWindow();
                entry.Presentation.Commit(target);
                Mount(context.EmbeddedSurface);ActivationRequested?.Invoke(this);
            }
            Raise(nameof(IsDetached));Raise(nameof(IsFullscreen));Refresh();
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            if(connected)
            {
                var result=await entry.Manager.ConnectAsync(lifetime.Token);
                if(!result.Success)throw new InvalidOperationException(result.Message);
                ScheduleFocus();
            }
            Details=Text.T("Done");ApplyDisplay();if(surface!=null)UpdateViewport(surface.Viewport);QueueDynamic();
            context.Log.Write("Info",LogModule,$"Display location={target}; reconnect={connected}");
        }
        catch
        {
            entry.Presentation.Abort();
            // Leave exactly one usable owner: fall back to the main-window tab.
            if(surface?.Parent is not Grid)
            {
                Unmount();CloseWindow();
                if(entry.Presentation.Location!=DesktopLocation.Embedded&&entry.Presentation.Begin(DesktopLocation.Embedded))entry.Presentation.Commit(DesktopLocation.Embedded);
                Mount(context.EmbeddedSurface);
            }
            Raise(nameof(IsDetached));Refresh();throw;
        }
    }
    void CloseWindow()
    {
        if(window==null)return;
        window.ReturnRequested-=OnWindowReturnRequested;window.FocusDesktopRequested-=FocusFromWindow;
        if(windowFullscreen!=null)windowFullscreen.Changed-=OnFullscreenChanged;
        window.CloseOwnedDisplay();window=null;windowFullscreen=null;
    }
    void OnWindowReturnRequested(){if(ReturnCommand.CanExecute(null))ReturnCommand.Execute(null);}
    /// <summary>Connected, or showing the remote Windows logon screen after TransportConnected.</summary>
    bool CanInteract=>IsConnected||(transportConnected&&State==SessionState.Connecting);
    void FocusFromWindow(){if(CanInteract)surface?.FocusDesktop();}
    void SavePlacement()
    {
        if(window==null||windowFullscreen==null)return;
        var bounds=windowFullscreen.RestorableBounds;
        if(bounds.IsEmpty)return;
        var placement=new DesktopWindowPlacement{Left=bounds.Left,Top=bounds.Top,Width=Math.Clamp(bounds.Width,800,10000),Height=Math.Clamp(bounds.Height,520,10000)};
        Profile.Window=placement;PlacementChanged?.Invoke(this,placement);
    }
    public void ShowDetachedWindow()
    {
        if(window==null){ActivationRequested?.Invoke(this);return;}
        window.Show();if(window.WindowState==WindowState.Minimized)window.WindowState=WindowState.Normal;window.Activate();
        if(IsConnected)ScheduleFocus();
    }
    public void ToggleFullscreen()
    {
        if(closed)return;
        if(IsDetached)windowFullscreen?.Toggle();
        else{ActivationRequested?.Invoke(this);context.MainFullscreen.Toggle();}
        if(IsConnected)ScheduleFocus();
    }
    void OnFullscreenChanged(){Raise(nameof(IsFullscreen));}
    public void ScheduleFocus()
    {
        var host=IsDetached?(Window?)window:context.Main;
        if(host==null||closed||IsViewOnly)return;
        host.Dispatcher.BeginInvoke(DispatcherPriority.Input,()=>{if(host.IsActive&&CanInteract&&(IsDetached||selected))surface?.FocusDesktop();});
    }
    public bool FocusDesktop()=>!closed&&surface?.FocusDesktop()==true;
    void OnFocusReleased(int direction)=>dispatcher.BeginInvoke(()=>{bridge.Stop("Ctrl+Alt+Left/Right (FocusReleased)");if(IsDetached)window?.FocusToolbar();else FocusReleased?.Invoke(this);});
    public event Action<RdpSessionViewModel>? FocusReleased;
    void OnState(SessionState state)
    {
        if(state is not (SessionState.Connecting or SessionState.Connected))transportConnected=false;
        if(state!=SessionState.Connected){bridge.Stop($"connection state {state}");bridge.Evaluate();relativeMouse=false;resizeTimer.Stop();confirmationTimer.Stop();entry.Resize.Clear();}
        Refresh();ApplyDisplay();StatusChanged?.Invoke(this);
    }
    void OnTransportConnected()=>dispatcher.BeginInvoke(()=>
    {
        if(closed||State!=SessionState.Connecting)return;
        transportConnected=true;ApplyDisplay();
        if(IsSelected||IsDetached)ScheduleFocus();
    });
    void OnActualSize(int width,int height)
    {entry.Resolution.Confirm(new(width,height));confirmationTimer.Stop();dispatcher.BeginInvoke(()=>{ApplyDisplay();QueueDynamic();});}
    void OnMouseInputMode(bool relative){relativeMouse=relative;context.Log.Write("Info",LogModule,$"MouseInputModeChanged relative={relative}");dispatcher.BeginInvoke(()=>Raise(nameof(DisplayMetrics)));}
    void ApplyDisplay()
    {
        // Only a completed login may change visual COM properties (ZoomLevel/SmartSizing);
        // once TransportConnected fires, show the surface so interactive Windows logon screens are visible.
        string message=IsConnected?"":State==SessionState.Failed?Details:IsWorking?Text.F("PlaceholderWorking",Name,StateLabel):Text.F("PlaceholderIdle",Name);
        surface?.SetConnectionActive(IsConnected,message,showTransport:transportConnected&&State==SessionState.Connecting);
        var reference=entry.Resolution.Actual??new PixelSize(Math.Clamp(Profile.Resolution.Width,800,3840),Math.Clamp(Profile.Resolution.Height,600,2160));
        surface?.SetDisplay(reference,Mode);Raise(nameof(DisplayMetrics));
    }
    void UpdateViewport(PixelSize value)
    {
        if(value.Width<=0||value.Height<=0)return;bool changed=viewport!=value;viewport=value;Raise(nameof(DisplayMetrics));
        if(changed)QueueDynamic();
    }
    void QueueDynamic(){if(Mode==DisplayMode.Dynamic&&IsConnected&&viewport.Width>0&&viewport.Height>0){entry.Resize.Submit(DisplayGeometry.Normalize(viewport),clock.Elapsed);resizeTimer.Stop();resizeTimer.Start();}}
    void OnResizeDue(object? sender,EventArgs e)
    {
        resizeTimer.Stop();if(!IsConnected||Mode!=DisplayMode.Dynamic||busy||!entry.Resize.TryTake(clock.Elapsed,out var size))return;
        if(!entry.Resolution.Begin(size,clock.Elapsed))return;
        try
        {
            if(Controller.Host.TryResizeDesktop(size.Width,size.Height,out var note))confirmationTimer.Start();
            else{entry.Resolution.Fail();Details=Text.T("DynamicReconnect");context.Log.Write("Warning",LogModule,note);}
        }
        catch(Exception error){entry.Resolution.Fail();Details=Text.T("DynamicReconnect");context.Log.Write("Warning",LogModule,error.Message,error.HResult);}
        Raise(nameof(DisplayMetrics));
    }
    void OnConfirmationTimeout(object? sender,EventArgs e)
    {confirmationTimer.Stop();if(entry.Resolution.Expire(clock.Elapsed)){Details=Text.T("DynamicReconnect");context.Log.Write("Warning",LogModule,"Remote size confirmation timed out; no automatic reconnect");Raise(nameof(DisplayMetrics));}}
    public void Refresh()
    {
        foreach(string name in new[]{nameof(State),nameof(StateLabel),nameof(IsConnected),nameof(IsWorking),nameof(StatusKind),nameof(IsDetached),nameof(IsFullscreen),nameof(ConnectedTime),nameof(IsViewOnly),nameof(IsMouseBridgeAvailable),nameof(IsMouseBridgeActive),nameof(CanSendRemoteKeys)})Raise(name);
        foreach(var command in commands)command.Refresh();ShowWindowCommand.Refresh();ToggleMouseBridgeCommand.Refresh();SendRemoteKeysCommand.Refresh();
    }
    public void OnLanguage(){Raise(nameof(StateLabel));Raise(nameof(DisplayMetrics));Details=lastError==null?(IsConnected?Text.T("Done"):Text.T("Ready")):Text.Error(lastError);ApplyDisplay();window?.SetCurrentValue(FrameworkElement.LanguageProperty,context.Main.Language);}
}
