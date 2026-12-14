using MiniDesk.Core.Connections;
using MiniDesk.Core.Input;
using MiniDesk.Core.Sessions;
namespace MiniDesk.Windows.Rdp;

/// <summary>
/// Session backend for one standard RDP connection. Owns exactly one RdpActiveXHost at a time; the host can be
/// replaced (display move, plan B) only while disconnected. Disconnect never signs the remote account out.
/// </summary>
public sealed class RdpSessionController : ISessionBackend, IDisposable
{
    RdpActiveXHost host;
    readonly Action<string> log;
    TaskCompletionSource? login;
    TaskCompletionSource? disconnected;
    bool disposed,viewOnly;
    ConnectionProfile? pendingProfile;
    public RdpSessionController(ConnectionProfile profile,Action<string> log,RdpActiveXHost? host=null)
    {
        ConnectionStore.ValidateProfile(profile);
        Profile=profile;this.log=log;this.host=host??new RdpActiveXHost();Width=profile.Resolution.Width;Height=profile.Resolution.Height;viewOnly=profile.StartViewOnly;
        Attach(this.host);
    }
    /// <summary>Settings used by the next Connect(). Replaced only between connections (see <see cref="QueueProfile"/>).</summary>
    public ConnectionProfile Profile {get;private set;}
    /// <summary>
    /// Latest saved settings for this connection, applied at the start of the next connect/reconnect once the
    /// control is disconnected, so edits (keyboard hook mode, Windows key, audio, clipboard, relative mouse,
    /// credentials) take effect on Reconnect without closing the tab. Must be the same connection id.
    /// </summary>
    public void QueueProfile(ConnectionProfile latest)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(!string.Equals(latest.Id,Profile.Id,StringComparison.Ordinal))throw new ArgumentException("Profile belongs to another connection.",nameof(latest));
        ConnectionStore.ValidateProfile(latest);
        pendingProfile=latest;
    }
    void ApplyPendingProfile()
    {
        if(pendingProfile is not {} latest||host.IsConnected)return;
        pendingProfile=null;
        if(ReferenceEquals(latest,Profile))return;
        bool keyboardChanged=latest.KeyboardHookMode!=Profile.KeyboardHookMode||latest.EnableWindowsKey!=Profile.EnableWindowsKey;
        Profile=latest;
        log($"Connection settings refreshed from saved profile (keyboardHookMode={latest.KeyboardHookMode} winKey={(latest.EnableWindowsKey?1:0)}{(keyboardChanged?", keyboard changed":"")})");
    }
    /// <summary>Sends a remote system shortcut via IMsRdpClientNonScriptable::SendKeys (no local hook, no SendInput).</summary>
    public bool TrySendRemoteKeys(RemoteKeyCombo combo)=>!disposed&&!viewOnly&&!host.IsDisposed&&host.TrySendRemoteKeys(combo);
    public RdpActiveXHost Host=>host;
    public int Width {get;set;}
    public int Height {get;set;}
    public DateTimeOffset? ConnectedAt {get;private set;}
    public bool IsViewOnly=>viewOnly;
    public event Action<string>? ConnectionLost;
    public event Action? TransportConnected;
    public event Action<int,int>? ActualSizeChanged;
    public event Action<int>? FocusReleased;
    public event Action<bool>? MouseInputModeChanged;
    void Attach(RdpActiveXHost target){target.RdpEvent+=OnRdpEvent;target.Diagnostic+=log;target.DesktopSizeChanged+=OnDesktopSizeChanged;target.FocusReleased+=OnFocusReleased;target.MouseInputModeChanged+=OnMouseInputModeChanged;}
    void Detach(RdpActiveXHost target){target.RdpEvent-=OnRdpEvent;target.Diagnostic-=log;target.DesktopSizeChanged-=OnDesktopSizeChanged;target.FocusReleased-=OnFocusReleased;target.MouseInputModeChanged-=OnMouseInputModeChanged;}
    /// <summary>Replaces the ActiveX control (detached-window move). Only valid while disconnected.</summary>
    public void ReplaceDisplayHost(RdpActiveXHost replacement)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(host.IsConnected||login!=null||disconnected!=null)throw new InvalidOperationException("Disconnect before rebuilding display host");
        Detach(host);
        try{host.Dispose();}catch(Exception error){log($"Previous display host disposal error 0x{error.HResult:X8}: {error.Message}");}
        host=replacement;Attach(host);
        // The rebuilt control must keep the connection's lock (applied to its input window again on LoginComplete).
        if(!host.IsDisposed)host.SetViewOnly(viewOnly);
    }
    /// <summary>Single owner of the view-only lock on the ActiveX control. Idempotent; safe before the handle exists.</summary>
    public void SetViewOnly(bool value){viewOnly=value;if(!host.IsDisposed)host.SetViewOnly(value);}
    void OnDesktopSizeChanged(int width,int height){if(width>0&&height>0){log($"RDP reported desktop size {width}x{height}");ActualSizeChanged?.Invoke(width,height);}}
    void OnFocusReleased(int direction){log($"RDP FocusReleased direction={direction}");FocusReleased?.Invoke(direction);}
    void OnMouseInputModeChanged(bool relative){log($"RDP MouseInputModeChanged relative={relative}");MouseInputModeChanged?.Invoke(relative);}
    public Task CheckAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();ObjectDisposedException.ThrowIf(disposed,this);
        ApplyPendingProfile();
        ConnectionStore.ValidateProfile(Profile);
        if(Profile.CredentialMode==ConnectionStore.SavedCredentials&&!Profile.HasSavedPassword)throw new InvalidOperationException("Saved credential mode has no stored password.");
        return Task.CompletedTask;
    }
    public Task InitializeAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        host.EnsureClient();host.SetViewOnly(viewOnly);
        log($"RDP client ready; dynamic resolution={host.SupportsDynamicResolution}");
        return Task.CompletedTask;
    }
    public async Task ConnectAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(host.IsConnected)await DisconnectAsync(token);
        ApplyPendingProfile();
        var attempt=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);login=attempt;
        try
        {
            log($"Connect requested {Width}x{Height} port={Profile.Port} credentials={Profile.CredentialMode}");
            host.Connect(Profile,Width,Height);
            await attempt.Task.WaitAsync(token);
            ConnectedAt=DateTimeOffset.Now;log("RDP login complete");
        }
        catch
        {
            try {await DisconnectAsync(CancellationToken.None);} catch(Exception e) {log($"Connect cleanup 0x{e.HResult:X8}: {e.Message}");}
            throw;
        }
        finally {if(ReferenceEquals(login,attempt))login=null;}
    }
    public async Task DisconnectAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(host.IsDisposed||!host.IsHandleCreated||!host.IsConnected){ConnectedAt=null;return;}
        disconnected=new(TaskCreationOptions.RunContinuationsAsynchronously);
        try {host.Disconnect();await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(8),token);}
        finally {disconnected=null;ConnectedAt=null;}
    }
    /// <summary>MiniDesk P5 never signs a remote account out; this is intentionally unsupported.</summary>
    public Task LogoffAsync(CancellationToken token)=>throw new NotSupportedException("MiniDesk only disconnects RDP; it never signs remote sessions out.");
    void OnRdpEvent(string name,int code)
    {
        log($"RDP {name} code={code} (0x{code:X8})");
        if(name=="TransportConnected")TransportConnected?.Invoke();
        if(name=="LoginComplete")login?.TrySetResult();
        if(name is "Disconnected" or "FatalError")
        {
            var reason=name=="Disconnected"?host.DescribeDisconnect(code):$"RDP {name} code={code}";
            log(reason);
            login?.TrySetException(new SessionOperationException(code,reason));disconnected?.TrySetResult();ConnectedAt=null;ConnectionLost?.Invoke(reason);
        }
    }
    public void Dispose()
    {
        if(disposed)return;disposed=true;
        try {if(!host.IsDisposed&&host.IsHandleCreated)host.Disconnect();} catch(Exception e) {log($"Dispose 0x{e.HResult:X8} {e.Message}");}
        Detach(host);host.Dispose();log("ActiveX disposed; remote session left signed in (disconnect only)");
    }
}
