using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Threading;
using MiniDesk.App.Controls;
using MiniDesk.Windows.Rdp;
using Xunit;
using Forms=System.Windows.Forms;
namespace MiniDesk.Integration.Tests;

public class DesktopDisplayHostTests
{
    static void Pump()
    {
        var frame=new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,()=>frame.Continue=false);
        Dispatcher.PushFrame(frame);
    }
    static void RunSta(Action body)
    {
        Exception? failure=null;
        var thread=new Thread(()=>{try{body();}catch(Exception e){failure=e;}finally{Dispatcher.CurrentDispatcher.InvokeShutdown();}}){IsBackground=true};
        thread.SetApartmentState(ApartmentState.STA);thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)),"STA test timed out");
        if(failure!=null)ExceptionDispatchInfo.Capture(failure).Throw();
    }
    [Fact,Trait("Category","WindowsInteractive")]
    public void TransportConnectedShowsLogonSurfaceSizedToViewportWithoutVisualScaling()=>RunSta(()=>
    {
        var rdp=new RdpActiveXHost();
        var host=new DesktopDisplayHost(rdp);
        var window=new Window{Content=host,Width=1000,Height=700,Left=-32000,Top=-32000,ShowInTaskbar=false,ShowActivated=false,WindowStyle=WindowStyle.None};
        try
        {
            window.Show();Pump();rdp.EnsureClient();Pump();
            var viewport=Assert.IsType<Forms.Panel>(host.Child);
            var placeholder=viewport.Controls.OfType<Forms.Label>().Single();

            host.SetConnectionActive(false,"Connecting");Pump();
            Assert.False(rdp.Visible);Assert.True(placeholder.Visible);Assert.False(host.IsSurfaceVisible);

            // TransportConnected: the remote Windows logon screen must be visible and fill the viewport.
            host.SetConnectionActive(false,"Connecting",showTransport:true);Pump();
            Assert.True(rdp.Visible);Assert.False(placeholder.Visible);Assert.True(host.IsSurfaceVisible);
            Assert.Equal(viewport.ClientSize,rdp.Size);Assert.Equal(System.Drawing.Point.Empty,rdp.Location);
            Assert.Null(host.EffectiveScale);Assert.False(rdp.IsLoginComplete);
            int index=viewport.Controls.GetChildIndex(rdp);
            host.SetConnectionActive(false,"Connecting",showTransport:true);host.SetConnectionActive(false,"Connecting",showTransport:true);
            Assert.Equal(index,viewport.Controls.GetChildIndex(rdp));

            // Resizing during the logon screen keeps the control sized to the viewport.
            window.Width=1300;window.Height=820;Pump();
            Assert.Equal(viewport.ClientSize,rdp.Size);

            // Even marked active, nothing may scale before LoginComplete (TrySetVisualScale refuses).
            host.SetConnectionActive(true,"");Pump();
            Assert.Null(host.EffectiveScale);Assert.True(rdp.Visible);

            // View-only mirrors: no focus attempts while locked.
            host.SetViewOnly(true);Assert.True(host.IsViewOnly);Assert.False(host.FocusDesktop());host.SetViewOnly(false);

            // Failure / disconnect / reconnect start: placeholder returns with the message.
            host.SetConnectionActive(false,"Failed: 0x904");Pump();
            Assert.False(rdp.Visible);Assert.True(placeholder.Visible);Assert.Equal("Failed: 0x904",placeholder.Text);Assert.False(host.IsSurfaceVisible);
            Assert.Null(host.EffectiveScale);
        }
        finally
        {
            window.Close();host.ReleaseRdp();rdp.Dispose();
        }
    });
}
