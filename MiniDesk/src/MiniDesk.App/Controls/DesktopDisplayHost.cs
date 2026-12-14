using System.Drawing;
using System.Windows;
using System.Windows.Forms.Integration;
using System.Windows.Input;
using MiniDesk.Core.Displays;
using MiniDesk.Windows.Input;
using MiniDesk.Windows.Native;
using MiniDesk.Windows.Rdp;
using Forms=System.Windows.Forms;
namespace MiniDesk.App.Controls;

// Crop in a native HWND panel: WPF ClipToBounds does not clip an ActiveX HWND.
// One instance per connection; hidden tabs only toggle Visibility and are never rebuilt.
public sealed class DesktopDisplayHost : WindowsFormsHost
{
    readonly Forms.Panel viewport=new(){BackColor=Color.Black,Dock=Forms.DockStyle.Fill};
    readonly RdpActiveXHost rdp;
    readonly RawMouseCaptureControl capture=new();
    readonly Forms.Label placeholder=new(){Dock=Forms.DockStyle.Fill,TextAlign=ContentAlignment.MiddleCenter,ForeColor=Color.White,BackColor=Color.Black};
    bool arranging,connectionActive,surfaceVisible,viewOnly;
    string placeholderText="";
    PixelSize remote=new(1280,720);
    DisplayMode mode;
    Rectangle? lastBounds;
    PixelSize? lastViewport;
    public event Action<PixelSize>? ViewportChanged;
    public bool DesktopHasKeyboardFocus=>surfaceVisible&&!viewOnly&&!rdp.IsDisposed&&rdp.IsHandleCreated&&(rdp.ContainsFocus||WindowScope.Contains(rdp.Handle,WindowScope.FocusedWindow));
    public PixelSize Viewport=>new(viewport.ClientSize.Width,viewport.ClientSize.Height);
    /// <summary>Invisible foreground-only Raw Input capture for the 3D relative mouse bridge.</summary>
    public RawMouseCaptureControl MouseCapture=>capture;
    /// <summary>The visible RDP viewport in physical screen pixels (empty when hidden).</summary>
    public System.Drawing.Rectangle ViewportScreenBounds=>viewport.IsHandleCreated&&viewport.Visible&&IsVisible?viewport.RectangleToScreen(viewport.ClientRectangle):System.Drawing.Rectangle.Empty;
    public double? EffectiveScale {get;private set;}
    public DesktopDisplayHost(RdpActiveXHost rdp)
    {
        this.rdp=rdp;Child=viewport;viewport.Controls.Add(rdp);viewport.Controls.Add(placeholder);viewport.Controls.Add(capture);rdp.Visible=false;
        viewport.SizeChanged+=OnViewport;viewport.MouseDown+=OnViewportMouseDown;
        GotKeyboardFocus+=OnHostGotKeyboardFocus;
        AccessKeyManager.AddAccessKeyPressedHandler(this,OnAccessKeyPressed);
        Loaded+=(_,_)=>ArrangeDesktop();
    }
    void OnViewport(object? sender,EventArgs e){ArrangeDesktop();ViewportChanged?.Invoke(Viewport);}
    void OnViewportMouseDown(object? sender,Forms.MouseEventArgs e){if(surfaceVisible&&!viewOnly)FocusDesktop();}
    void OnHostGotKeyboardFocus(object sender,KeyboardFocusChangedEventArgs e){if(surfaceVisible&&!viewOnly)FocusDesktop();}
    /// <summary>
    /// While the remote has keyboard focus, Alt+letter belongs to the remote session: limit WPF's access-key search
    /// to this host (which has no access keys), so WPF does not consume WM_SYSCHAR as a mnemonic for its own chrome
    /// and the message keeps flowing to the RDP input window.
    /// </summary>
    void OnAccessKeyPressed(object sender,AccessKeyPressedEventArgs e)
    {
        if(!DesktopHasKeyboardFocus)return;
        e.Scope=this;e.Target=null;e.Handled=true;
    }
    protected override void OnDpiChanged(DpiScale oldDpi,DpiScale newDpi)
    {base.OnDpiChanged(oldDpi,newDpi);Dispatcher.BeginInvoke(()=>{lastBounds=null;ArrangeDesktop();ViewportChanged?.Invoke(Viewport);});}
    /// <summary>Focuses the remote input window while the RDP surface is shown (logon screen included).</summary>
    public bool FocusDesktop()=>surfaceVisible&&!viewOnly&&!rdp.IsDisposed&&rdp.TryFocusDesktop();
    public bool IsSurfaceVisible=>surfaceVisible;
    public bool IsViewOnly=>viewOnly;
    /// <summary>
    /// Mirrors the connection's view-only state for local focus decisions only. The ActiveX lock itself is owned by
    /// RdpSessionController.SetViewOnly (single owner, so ApplyViewOnly never runs twice per toggle).
    /// </summary>
    public void SetViewOnly(bool value)
    {
        if(viewOnly==value)return;
        viewOnly=value;
        if(!value&&surfaceVisible&&IsVisible)Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input,()=>FocusDesktop());
    }
    public void SetDisplay(PixelSize reference,DisplayMode displayMode)
    {
        bool unchanged=remote==reference&&mode==displayMode&&lastBounds!=null&&lastViewport==Viewport;
        remote=reference;mode=displayMode;
        if(unchanged||!surfaceVisible)return;
        // The panel/Host bounds are hardware pixels already. Never apply WPF DPI twice.
        ArrangeDesktop();
    }
    /// <summary>
    /// Idempotent: repeated calls with the same state do not reorder HWNDs (no Z-order jitter).
    /// When showTransport is true before LoginComplete, the RDP surface is shown so an interactive Windows
    /// sign-in screen is visible, while visual COM scaling (ZoomLevel/SmartSizing) stays deferred until active=true.
    /// </summary>
    public void SetConnectionActive(bool active,string message,bool showTransport=false)
    {
        if(placeholderText!=message){placeholderText=message;placeholder.Text=message;}
        bool show=active||showTransport;
        if(connectionActive==active&&surfaceVisible==show)return;
        bool visibilityChanged=surfaceVisible!=show;
        connectionActive=active;surfaceVisible=show;lastBounds=null;lastViewport=null;
        if(visibilityChanged){placeholder.Visible=!show;rdp.Visible=show;}
        if(show){if(visibilityChanged)rdp.BringToFront();ArrangeDesktop();}
        else{EffectiveScale=null;placeholder.BringToFront();}
    }
    void ArrangeDesktop()
    {
        if(arranging||!surfaceVisible||viewport.IsDisposed||rdp.IsDisposed)return;
        arranging=true;
        try
        {
            var currentViewport=Viewport;
            if(!connectionActive)
            {
                // Transport is connected (e.g. remote Windows logon screen), but login is not complete yet:
                // size the control to fill the viewport without touching ZoomLevel/SmartSizing COM properties.
                if(currentViewport.Width<=0||currentViewport.Height<=0)return;
                var logonBounds=new Rectangle(0,0,currentViewport.Width,currentViewport.Height);
                lastViewport=currentViewport;
                if(lastBounds!=logonBounds){rdp.SetBounds(logonBounds.X,logonBounds.Y,logonBounds.Width,logonBounds.Height);lastBounds=logonBounds;}
                return;
            }
            var rect=DisplayGeometry.Arrange(remote,currentViewport,mode);if(rect.Width<=0||rect.Height<=0)return;
            bool accepted=rdp.TrySetVisualScale(rect.Scale,mode==DisplayMode.Actual,out double applied);EffectiveScale=accepted?applied:null;
            int w=Math.Max(1,(int)Math.Round(remote.Width*applied)),h=Math.Max(1,(int)Math.Round(remote.Height*applied));
            var bounds=new Rectangle((currentViewport.Width-w)/2,(currentViewport.Height-h)/2,w,h);
            lastViewport=currentViewport;
            if(lastBounds!=bounds){rdp.SetBounds(bounds.X,bounds.Y,bounds.Width,bounds.Height);lastBounds=bounds;}
        }
        finally{arranging=false;}
    }
    /// <summary>Detaches the RDP control (owned by the session controller) and disposes this host.</summary>
    public void ReleaseRdp()
    {
        viewport.SizeChanged-=OnViewport;viewport.MouseDown-=OnViewportMouseDown;GotKeyboardFocus-=OnHostGotKeyboardFocus;
        AccessKeyManager.RemoveAccessKeyPressedHandler(this,OnAccessKeyPressed);
        capture.Disarm();viewport.Controls.Remove(capture);capture.Dispose();
        viewport.Controls.Remove(rdp);Child=null;viewport.Dispose();Dispose();
    }
}
