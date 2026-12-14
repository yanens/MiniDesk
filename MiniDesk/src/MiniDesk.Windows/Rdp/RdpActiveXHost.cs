using System.Runtime.InteropServices;
using System.Windows.Forms;
using MiniDesk.Core.Connections;
using MiniDesk.Core.Input;
using MiniDesk.Windows.Native;
using MiniDesk.Windows.Security;
namespace MiniDesk.Windows.Rdp;

/// <summary>Standard RDP client (MsRdpClient10NotSafeForScripting) hosted as one AxHost per connection.</summary>
public sealed class RdpActiveXHost : AxHost
{
    ConnectionPointCookie? cookie;
    RdpConnectionEvents? sink;
    double? visualScale;
    bool actualPixels;
    uint zoomLevel=100;
    nint cachedInputWindow;
    int keyboardHookMode=-1,windowsKey=-1;
    string? lastFocusLine;
    readonly List<nint> lockedInputWindows=[];
    public event Action<string,int>? RdpEvent;
    public event Action<string>? Diagnostic;
    public event Action<int,int>? DesktopSizeChanged;
    public event Action<int>? FocusReleased;
    public event Action<bool>? MouseInputModeChanged;
    public bool IsRelativeMouseMode {get;private set;}
    /// <summary>True only between LoginComplete and the next disconnect. Visual COM properties are never touched before it.</summary>
    public bool IsLoginComplete {get;private set;}
    /// <summary>View-only lock: the remote picture keeps rendering, local mouse/keyboard input is not delivered.</summary>
    public bool IsViewOnly {get;private set;}
    public string ClientVersion { get { Verify(); return (string)((dynamic)Client).Version; } }
    public RdpActiveXHost() : base("A0C63C30-F08D-4AB4-907C-34905D770C7D") { Dock = DockStyle.None; }
    public bool SupportsDynamicResolution {get;private set;}
    void Verify() { if (Thread.CurrentThread.GetApartmentState()!=ApartmentState.STA || InvokeRequired) throw new InvalidOperationException("ActiveX 必须由 UI STA 线程访问"); }
    object Client => GetOcx() ?? throw new InvalidOperationException("ActiveX 控件尚未初始化");
    /// <summary>Creates the native control and records optional capabilities. No connection is attempted.</summary>
    public void EnsureClient()
    {
        Verify(); _ = Handle; _ = Client;
        SupportsDynamicResolution=RdpComSupport.HasInterface(Client,RdpComSupport.Client9);
    }
    /// <summary>
    /// Applies the profile and starts the connection. A saved password is decrypted here, written through
    /// IMsTscNonScriptable.ClearTextPassword as a zeroed BSTR, and its char buffer cleared before returning.
    /// </summary>
    public void Connect(ConnectionProfile profile,int width,int height)
    {
        Verify(); EnsureClient(); visualScale=null; cachedInputWindow=0; IsRelativeMouseMode=false; IsLoginComplete=false;
        keyboardHookMode=profile.KeyboardHookMode; windowsKey=profile.EnableWindowsKey?1:0; lastFocusLine=null;
        void Log(string message)=>Diagnostic?.Invoke(message);
        ConfigureClient(Client,profile,width,height,Log,enableSmartSizing:zoomLevel==100,viewOnly:IsViewOnly);
        if(profile.CredentialMode==ConnectionStore.SavedCredentials)
        {
            if(string.IsNullOrEmpty(profile.EncryptedPassword))throw new InvalidOperationException("Saved credential mode has no stored password.");
            char[] password=CredentialVault.Unprotect(profile.EncryptedPassword,CredentialVault.RdpPasswordPurpose);
            try { ComStep("NonScriptable.ClearTextPassword=<redacted>",()=>RdpNonScriptable.SetClearTextPassword(Client,password),Log); }
            finally { Array.Clear(password); }
        }
        ComStep("Connect()", () => ((dynamic)Client).Connect(), Log);
    }
    internal static void ConfigureClient(object control,ConnectionProfile profile,int width,int height,Action<string>? log=null,bool enableSmartSizing=true,bool viewOnly=false)
    {
        ConnectionStore.ValidateProfile(profile);
        if(width is < 800 or > 3840 || height is < 600 or > 2160)
            throw new ArgumentOutOfRangeException(nameof(width),$"无效桌面尺寸 {width}×{height}");
        dynamic client = control;
        ComStep("Server=<host>",()=>client.Server = profile.Host,log);
        ComStep($"AdvancedSettings7.RDPPort={profile.Port}",()=>client.AdvancedSettings7.RDPPort = profile.Port,log);
        ComStep("UserName=<user>",()=>client.UserName = profile.Username,log);
        if(profile.Domain.Length>0)ComStep("Domain=<domain>",()=>client.Domain = profile.Domain,log);
        ComStep($"DesktopWidth={width}",()=>client.DesktopWidth = width,log);
        ComStep($"DesktopHeight={height}",()=>client.DesktopHeight = height,log);
        // Do not rely on legacy defaults (16-bit color and CredSSP disabled).
        ComStep("ColorDepth=32",()=>client.ColorDepth = 32,log);
        ComStep("AdvancedSettings7.EnableCredSspSupport=true",()=>client.AdvancedSettings7.EnableCredSspSupport = true,log);
        ComStep($"AdvancedSettings5.AuthenticationLevel={profile.AuthenticationLevel}",()=>client.AdvancedSettings5.AuthenticationLevel = (uint)profile.AuthenticationLevel,log);
        // Prompt mode leaves authentication to the native Windows credential dialog; saved mode may still
        // fall back to that dialog if the stored password is rejected.
        bool prompt=profile.CredentialMode==ConnectionStore.PromptCredentials;
        ComStep("NonScriptable5.AllowPromptingForCredentials=true",()=>RdpNonScriptable.SetAllowPromptingForCredentials(control,true),log);
        ComStep($"NonScriptable3.PromptForCredentials={prompt}",()=>RdpNonScriptable.SetPromptForCredentials(control,prompt),log);
        ComStep($"AdvancedSettings2.EnableWindowsKey={(profile.EnableWindowsKey?1:0)}",()=>
        {
            client.AdvancedSettings2.EnableWindowsKey = profile.EnableWindowsKey?1:0;
            if(((int)client.AdvancedSettings2.EnableWindowsKey!=0)!=profile.EnableWindowsKey)
                throw new NotSupportedException("RDP EnableWindowsKey readback mismatch.");
        },log);
        ComStep($"AdvancedSettings2.GrabFocusOnConnect={!viewOnly}",()=>client.AdvancedSettings2.GrabFocusOnConnect = !viewOnly,log);
        // A retained AxHost can still have ZoomLevel > 100 after disconnect.
        // Do not reset zoom while disconnected or enable its mutually exclusive
        // SmartSizing. Apply the requested visual mode only after login completes.
        if(enableSmartSizing)ComStep("AdvancedSettings2.SmartSizing=true",()=>client.AdvancedSettings2.SmartSizing = true,log);
        else log?.Invoke("RDP SmartSizing initialization deferred: retained visual zoom; update after login");
        // KeyboardHookMode belongs to IMsRdpClientSecuredSettings, not AdvancedSettings. 1 routes shortcuts
        // (Alt+Tab, Win) to the remote while the control's input window has focus; 2 means "only in the RDP
        // control's own fullscreen mode", which MiniDesk never uses (its fullscreen is a borderless WPF window),
        // so 2 leaves them local. Both values are written before Connect() and read back.
        ComStep($"SecuredSettings2.KeyboardHookMode={profile.KeyboardHookMode}",()=>
        {
            client.SecuredSettings2.KeyboardHookMode = profile.KeyboardHookMode;
            if((int)client.SecuredSettings2.KeyboardHookMode!=profile.KeyboardHookMode)
                throw new NotSupportedException("RDP keyboard redirection readback mismatch.");
        },log);
        int audio=AudioRedirectionMode(profile.AudioMode);
        ComStep($"SecuredSettings2.AudioRedirectionMode={audio}",()=>client.SecuredSettings2.AudioRedirectionMode = audio,log);
        ComStep($"AdvancedSettings6.RedirectClipboard={profile.ClipboardEnabled}",()=>client.AdvancedSettings6.RedirectClipboard = profile.ClipboardEnabled,log);
        ComStep($"AdvancedSettings7.RelativeMouseMode={profile.RelativeMouseMode}",()=>
        {
            client.AdvancedSettings7.RelativeMouseMode = profile.RelativeMouseMode;
            if((bool)client.AdvancedSettings7.RelativeMouseMode!=profile.RelativeMouseMode)
                throw new NotSupportedException("RDP relative mouse mode readback mismatch.");
        },log);
    }
    /// <summary>0 = play on this computer, 1 = play on the remote computer, 2 = do not play.</summary>
    internal static int AudioRedirectionMode(string mode)=>mode switch {"local"=>0,"remote"=>1,"mute"=>2,_=>throw new ArgumentOutOfRangeException(nameof(mode))};
    static void ComStep(string step,Action action,Action<string>? log)
    {
        log?.Invoke($"RDP COM begin: {step}");
        try { action(); log?.Invoke($"RDP COM OK: {step}"); }
        catch(Exception e)
        {
            log?.Invoke($"RDP COM failed: {step}; {e.GetType().Name} 0x{e.HResult:X8}: {e.Message}");
            throw new RdpOperationException(step,e);
        }
    }
    public bool IsConnected { get { Verify(); return IsHandleCreated && (short)((dynamic)Client).Connected != 0; } }
    public bool TrySetVisualScale(double scale,bool actual,out double applied)
    {
        Verify();applied=Math.Min(scale,1);
        // The control can have an HWND while no RDP connection exists. ZoomLevel in that
        // state crashed the native client (0xc0000005); try/catch cannot make that call safe.
        // Connected is already non-zero on TransportConnected (Windows logon screen): wait for LoginComplete too.
        if(!IsHandleCreated||IsDisposed||!IsLoginComplete||!IsConnected)return false;
        if(visualScale==scale&&actualPixels==actual){applied=scale;return true;}
        try
        {
            uint zoom=scale>1?(uint)Math.Clamp(Math.Round(scale*100),100,300):100;
            if(zoomLevel!=zoom)
            {
                if(zoomLevel==100)((dynamic)Client).AdvancedSettings2.SmartSizing=false;
                object value=zoom;var extended=(IMsRdpExtendedSettings)Client;extended.Put("ZoomLevel",ref value);
                if(Convert.ToUInt32(extended.Get("ZoomLevel"))!=zoom)throw new NotSupportedException("RDP ZoomLevel readback mismatch");
                zoomLevel=zoom;Diagnostic?.Invoke($"RDP visual zoom confirmed {zoom}%");
            }
            if(zoom==100)((dynamic)Client).AdvancedSettings2.SmartSizing=scale<=1&&!actual;
            visualScale=scale;actualPixels=actual;applied=scale;return true;
        }
        catch(Exception error)
        {visualScale=null;Diagnostic?.Invoke($"Visual scale rejected 0x{error.HResult:X8}: {error.Message}; no nonuniform stretching");return false;}
    }
    public string DescribeDisconnect(int reason)
    {
        Verify();
        string meaning=reason==516 ? "Windows Sockets 连接失败" : "RDP 连接断开";
        try
        {
            dynamic client=Client;
            int extended=(int)client.ExtendedDisconnectReason;
            string description=(string)client.GetErrorDescription(reason,extended);
            return $"RDP Disconnected={reason} (0x{reason:X}), ExtendedDisconnectReason={extended}: {meaning}。{description}";
        }
        catch(Exception e)
        {
            Diagnostic?.Invoke($"RDP disconnect description lookup failed 0x{e.HResult:X8}: {e.Message}");
            return $"RDP Disconnected={reason} (0x{reason:X}): {meaning}；扩展说明读取失败 0x{e.HResult:X8}";
        }
    }
    /// <summary>Ends the RDP connection only. The remote Windows session is never signed out.</summary>
    public void Disconnect() { Verify(); cachedInputWindow=0; IsRelativeMouseMode=false; IsLoginComplete=false; if(IsConnected) ((dynamic)Client).Disconnect(); }
    public void SetViewOnly(bool viewOnly)
    {
        Verify();
        bool changed=IsViewOnly!=viewOnly;
        IsViewOnly=viewOnly;
        if(!IsHandleCreated||IsDisposed)return;
        ApplyViewOnly(changed);
    }
    void ApplyViewOnly(bool logChange=true)
    {
        if(!IsHandleCreated||IsDisposed)return;
        if(IsViewOnly)
        {
            // Disable the inner input window (IHWindowClass) and the control itself; rendering continues.
            // Use includeDisabled=true so repeated ApplyViewOnly calls never walk up to a parent container and overwrite the saved handle.
            nint target=WindowScope.FindInputTarget(Handle,includeDisabled:true);
            if(target!=0&&target!=Handle)
            {
                if(!lockedInputWindows.Contains(target))lockedInputWindows.Add(target);
                _ = WindowScope.SetEnabled(target,false);
            }
            cachedInputWindow=0;Enabled=false;
            if(logChange)Diagnostic?.Invoke("View-only lock applied: local input to this RDP surface is disabled");
        }
        else
        {
            Enabled=true;
            // Saved handles survive disconnects; re-enable only those still inside this control.
            foreach(nint hwnd in lockedInputWindows)if(WindowScope.Contains(Handle,hwnd))_ = WindowScope.SetEnabled(hwnd,true);
            lockedInputWindows.Clear();
            // Safety net: the lock is the only thing that disables windows inside this control.
            int restored=WindowScope.EnableDisabledDescendants(Handle);
            cachedInputWindow=0;
            if(logChange)Diagnostic?.Invoke(restored>0?$"View-only lock released ({restored} nested window(s) re-enabled)":"View-only lock released");
        }
    }
    public void FocusDesktop() { _ = TryFocusDesktop(); }
    const int OLEIVERB_UIACTIVATE=-4;
    bool uiActivateFailed;
    /// <summary>
    /// Gives keyboard focus to the remote. Order matters: first make the AxHost the active WinForms control and
    /// UI-activate the OLE object (so mstscax treats itself as the focused in-place control and its keyboard
    /// redirection is live), then put Win32 focus on its IHWindowClass input window. A raw SetFocus on the inner
    /// window alone left the AxHost inactive.
    /// </summary>
    public bool TryFocusDesktop()
    {
        Verify();
        if(IsViewOnly||!IsHandleCreated||IsDisposed||!Visible||!IsConnected)return false;
        nint before=WindowScope.FocusedWindow;
        bool inputHadFocus=before!=Handle&&WindowScope.Contains(Handle,before);
        if(!inputHadFocus)
        {
            if(!ContainsFocus&&CanSelect)Select();
            if(!uiActivateFailed)
            {
                try {DoVerb(OLEIVERB_UIACTIVATE);}
                catch(Exception error) when(error is COMException or InvalidOperationException)
                {uiActivateFailed=true;Diagnostic?.Invoke($"RDP UI-activate verb unavailable 0x{error.HResult:X8}; using focus only");}
            }
        }
        bool focused=WindowScope.TryFocus(Handle,ref cachedInputWindow);
        if(!focused){Focus();focused=WindowScope.Contains(Handle,WindowScope.FocusedWindow);}
        if(focused&&!inputHadFocus)LogKeyboardFocus("focus");
        return focused;
    }
    /// <summary>One line describing whether system keys can reach the remote; repeated identical lines are suppressed.</summary>
    public string DescribeKeyboardFocus()
        =>$"RDP keyboard focus: hookMode={keyboardHookMode} winKey={windowsKey} focusClass={WindowScope.FocusedClassName} containsFocus={(IsHandleCreated&&!IsDisposed&&ContainsFocus).ToString().ToLowerInvariant()} rawKb={WindowScope.DescribeKeyboardRawInput()}";
    /// <summary>Logs the keyboard focus line (deduplicated). The app calls it once after its post-login focus attempt.</summary>
    public void LogKeyboardFocus(string trigger)
    {
        Verify();
        if(!IsHandleCreated||IsDisposed)return;
        string line=DescribeKeyboardFocus();
        if(line==lastFocusLine)return;
        lastFocusLine=line;Diagnostic?.Invoke($"{line} ({trigger})");
    }
    /// <summary>
    /// Sends a system shortcut to the remote session through IMsRdpClientNonScriptable::SendKeys. Works with any
    /// KeyboardHookMode and needs no local hook or SendInput. No-op while not logged in or view-only.
    /// </summary>
    public bool TrySendRemoteKeys(RemoteKeyCombo combo)
    {
        Verify();
        if(!IsHandleCreated||IsDisposed||IsViewOnly||!IsLoginComplete||!IsConnected)return false;
        var events=RemoteKeySequence.Build(combo);
        Span<bool> up=stackalloc bool[events.Length];
        Span<int> data=stackalloc int[events.Length];
        for(int i=0;i<events.Length;i++){up[i]=events[i].Up;data[i]=events[i].KeyData;}
        RdpNonScriptable.SendKeys(Client,up,data);
        return true;
    }
    public bool TryResizeDesktop(int width,int height,out string details)
    {
        Verify();
        if(!IsConnected) { details="尚未连接"; return false; }
        if(!RdpComSupport.HasInterface(Client,RdpComSupport.Client9)) {details="当前控件不支持 IMsRdpClient9 动态分辨率；请重连应用尺寸。";return false;}
        width=Math.Clamp(width,800,3840); height=Math.Clamp(height,600,2160);
        try
        {
            // Native method uses ULONG values; physical dimensions are millimetres.
            ((dynamic)Client).UpdateSessionDisplaySettings((uint)width,(uint)height,(uint)Math.Max(1,width*254/960),(uint)Math.Max(1,height*254/960),0u,100u,100u);
            details=$"已提交远端分辨率 {width}×{height}，画面仍需实测";
            Diagnostic?.Invoke(details); return true;
        }
        catch(Exception e) { details=$"动态分辨率不可用（0x{e.HResult:X8}），保持 SmartSizing；需重连应用新尺寸。"; Diagnostic?.Invoke(details); return false; }
    }
    protected override void OnHandleDestroyed(EventArgs e) { lastFocusLine=null; uiActivateFailed=false; cachedInputWindow=0; lockedInputWindows.Clear(); IsRelativeMouseMode=false; IsLoginComplete=false; base.OnHandleDestroyed(e); }
    protected override void CreateSink()
    {
        base.CreateSink();
        sink = new(
            (name,code)=>
            {
                if(name is "Disconnected" or "FatalError"){cachedInputWindow=0;IsRelativeMouseMode=false;IsLoginComplete=false;}
                if(name=="LoginComplete")IsLoginComplete=true;
                // The input window is created during login: re-apply an active lock once it exists.
                if(name=="LoginComplete"&&IsViewOnly&&IsHandleCreated)BeginInvoke(()=>ApplyViewOnly(logChange:false));
                RdpEvent?.Invoke(name,code);
            },
            (width,height)=>DesktopSizeChanged?.Invoke(width,height),
            direction=>FocusReleased?.Invoke(direction),
            relative=>{ IsRelativeMouseMode=relative; MouseInputModeChanged?.Invoke(relative); });
        cookie = new(Client,sink,typeof(IRdpEvents));
    }
    protected override void DetachSink() { cachedInputWindow=0; IsRelativeMouseMode=false; IsLoginComplete=false; try { cookie?.Disconnect(); } finally { cookie=null; sink=null; base.DetachSink(); } }
    // AxHost owns the RCW and releases its COM site during Dispose; never FinalRelease a shared RCW.
}
