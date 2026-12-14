using System.Runtime.InteropServices;
using MiniDesk.Core.Connections;
using MiniDesk.Windows.Rdp;
using Xunit;
namespace MiniDesk.Core.Tests;
public class RdpSettingsTests
{
    static async Task RunSta(Action body)
    {
        var completion=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>{try{body();completion.SetResult();}catch(Exception error){completion.SetException(error);}}){IsBackground=true};
        thread.SetApartmentState(ApartmentState.STA);thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }
    static async Task WithClient(Action<object> body)=>await RunSta(()=>
    {
        object? control=null;
        try
        {
            var type=Type.GetTypeFromCLSID(new Guid("A0C63C30-F08D-4AB4-907C-34905D770C7D"),throwOnError:true)!;
            control=Activator.CreateInstance(type)!;
            body(control);
        }
        finally {if(control!=null&&Marshal.IsComObject(control))Marshal.ReleaseComObject(control);}
    });
    static ConnectionProfile Profile=>new(){Id="t",Name="t",Host="127.0.0.2",Port=3389,Username="GameBot1"};

    [Fact,Trait("Category","WindowsInteractive")]
    public async Task RealMsRdpClient10ReadsBackEveryConfiguredSetting()=>await WithClient(control=>
    {
        Assert.True(RdpComSupport.HasInterface(control,RdpComSupport.Client9));
        Assert.True(RdpComSupport.HasInterface(control,RdpNonScriptable.TscNonScriptable));
        Assert.True(RdpComSupport.HasInterface(control,RdpNonScriptable.ClientNonScriptable3));
        Assert.True(RdpComSupport.HasInterface(control,RdpNonScriptable.ClientNonScriptable5));
        dynamic client=control;
        var log=new List<string>();
        var profile=Profile with {Host="192.168.56.10",Port=13389,Domain="LAB",RelativeMouseMode=true,KeyboardHookMode=2,EnableWindowsKey=false,AudioMode="remote",ClipboardEnabled=true,AuthenticationLevel=0};
        RdpActiveXHost.ConfigureClient(control,profile,1280,720,log.Add);
        Assert.Equal("192.168.56.10",(string)client.Server);
        Assert.Equal(13389,(int)client.AdvancedSettings7.RDPPort);
        Assert.Equal("GameBot1",(string)client.UserName);
        Assert.Equal("LAB",(string)client.Domain);
        Assert.True((bool)client.AdvancedSettings7.RelativeMouseMode);
        Assert.Equal(1,(int)client.SecuredSettings2.AudioRedirectionMode);
        Assert.Equal(2,(int)client.SecuredSettings2.KeyboardHookMode);
        Assert.Equal(0,(int)client.AdvancedSettings2.EnableWindowsKey);
        Assert.True((bool)client.AdvancedSettings6.RedirectClipboard);
        Assert.Equal(0u,Convert.ToUInt32(client.AdvancedSettings5.AuthenticationLevel));
        Assert.True((bool)client.AdvancedSettings2.GrabFocusOnConnect);
        Assert.True((bool)client.AdvancedSettings2.SmartSizing);
        Assert.Equal(32,(int)client.ColorDepth);
        Assert.True((bool)client.AdvancedSettings7.EnableCredSspSupport);
        Assert.Equal(1280,(int)client.DesktopWidth);Assert.Equal(720,(int)client.DesktopHeight);
        Assert.True(RdpNonScriptable.GetAllowPromptingForCredentials(control));
        Assert.True(RdpNonScriptable.GetPromptForCredentials(control));
        Assert.Equal(0,(int)client.Connected);
        Assert.DoesNotContain(log,l=>l.Contains("192.168.56.10")||l.Contains("GameBot1")||l.Contains("LAB"));

        // Second profile on the same object proves values are written, not defaulted.
        RdpActiveXHost.ConfigureClient(control,Profile with {CredentialMode="saved",EncryptedPassword="AQID"},1920,1080,viewOnly:true);
        Assert.Equal("127.0.0.2",(string)client.Server);
        Assert.Equal(3389,(int)client.AdvancedSettings7.RDPPort);
        Assert.False((bool)client.AdvancedSettings7.RelativeMouseMode);
        Assert.Equal(2,(int)client.SecuredSettings2.AudioRedirectionMode);
        Assert.Equal(1,(int)client.SecuredSettings2.KeyboardHookMode);
        Assert.Equal(1,(int)client.AdvancedSettings2.EnableWindowsKey);
        Assert.False((bool)client.AdvancedSettings6.RedirectClipboard);
        Assert.Equal(2u,Convert.ToUInt32(client.AdvancedSettings5.AuthenticationLevel));
        Assert.False((bool)client.AdvancedSettings2.GrabFocusOnConnect);
        Assert.False(RdpNonScriptable.GetPromptForCredentials(control));
        Assert.True(RdpNonScriptable.GetAllowPromptingForCredentials(control));
    });
    [Fact,Trait("Category","WindowsInteractive")]
    public async Task DeferredSmartSizingAndAudioModesMapToDocumentedValues()=>await WithClient(control=>
    {
        dynamic client=control;
        client.AdvancedSettings2.SmartSizing=false;
        var log=new List<string>();
        RdpActiveXHost.ConfigureClient(control,Profile with {AudioMode="local"},1280,720,log.Add,enableSmartSizing:false);
        Assert.False((bool)client.AdvancedSettings2.SmartSizing);
        Assert.Contains(log,l=>l.Contains("deferred"));
        Assert.Equal(0,(int)client.SecuredSettings2.AudioRedirectionMode);
        Assert.Equal(0,RdpActiveXHost.AudioRedirectionMode("local"));Assert.Equal(1,RdpActiveXHost.AudioRedirectionMode("remote"));Assert.Equal(2,RdpActiveXHost.AudioRedirectionMode("mute"));
        Assert.Throws<ArgumentOutOfRangeException>(()=>RdpActiveXHost.AudioRedirectionMode("loud"));
        Assert.Throws<ArgumentOutOfRangeException>(()=>RdpActiveXHost.ConfigureClient(control,Profile,640,480));
        Assert.Throws<InvalidDataException>(()=>RdpActiveXHost.ConfigureClient(control,Profile with {Host="bad host"},1280,720));
    });
    [Fact,Trait("Category","WindowsInteractive")]
    public async Task InitializedButDisconnectedAxHostDefersAllVisualScaleChanges()=>await RunSta(()=>
    {
        using var container=new System.Windows.Forms.Form();
        using var host=new RdpActiveXHost();
        container.Controls.Add(host);_ = container.Handle;host.CreateControl();
        var diagnostics=new List<string>();host.Diagnostic+=diagnostics.Add;
        host.EnsureClient();Assert.True(host.IsHandleCreated);Assert.False(host.IsConnected);
        // Bug 1 guard: TransportConnected may show the surface early, but scaling waits for LoginComplete.
        Assert.False(host.IsLoginComplete);
        foreach(var (scale,actual) in new[]{(0.8,false),(1.03,false),(1.5,false),(1d,true)})
        {
            Assert.False(host.TrySetVisualScale(scale,actual,out double applied));
            Assert.Equal(Math.Min(scale,1),applied);
        }
        Assert.Empty(diagnostics);
    });
    [Fact,Trait("Category","WindowsInteractive")]
    public async Task DisconnectedAxHostNeverFocusesOrMutatesState()=>await RunSta(()=>
    {
        using var container=new System.Windows.Forms.Form();
        using var host=new RdpActiveXHost();
        container.Controls.Add(host);_ = container.Handle;host.CreateControl();
        Assert.False(host.TryFocusDesktop());
        Assert.False(host.IsRelativeMouseMode);
        host.SetViewOnly(true);Assert.True(host.IsViewOnly);Assert.False(host.TryFocusDesktop());
        host.SetViewOnly(true);Assert.True(host.IsViewOnly);
        host.SetViewOnly(false);Assert.False(host.IsViewOnly);Assert.True(host.Enabled);
        nint cached=0;
        Assert.False(MiniDesk.Windows.Native.WindowScope.TryFocus(0,ref cached));
        Assert.Equal(0,MiniDesk.Windows.Native.WindowScope.FindInputTarget(0));
    });
    [Fact,Trait("Category","WindowsInteractive")]
    public async Task RepeatedViewOnlyLockNeverLeavesNestedChildDisabled()=>await RunSta(()=>
    {
        using var root=new System.Windows.Forms.Form();
        using var middle=new System.Windows.Forms.Panel{Dock=System.Windows.Forms.DockStyle.Fill};
        using var inner=new System.Windows.Forms.Panel{Dock=System.Windows.Forms.DockStyle.Fill};
        middle.Controls.Add(inner);root.Controls.Add(middle);
        root.CreateControl();middle.CreateControl();inner.CreateControl();
        root.Visible=true;middle.Visible=true;inner.Visible=true;
        try
        {
            nint first=MiniDesk.Windows.Native.WindowScope.FindInputTarget(root.Handle,includeDisabled:true);
            Assert.Equal(inner.Handle,first);
            Assert.True(MiniDesk.Windows.Native.WindowScope.SetEnabled(first,false));
            // Calling FindInputTarget(includeDisabled:true) again must still locate inner, not walk up to middle.
            nint second=MiniDesk.Windows.Native.WindowScope.FindInputTarget(root.Handle,includeDisabled:true);
            Assert.Equal(inner.Handle,second);
            Assert.True(MiniDesk.Windows.Native.WindowScope.SetEnabled(second,true));
            Assert.True(inner.Enabled);Assert.True(middle.Enabled);
        }
        finally { root.Visible=false; }
    });
    sealed class ChildWindow : System.Windows.Forms.NativeWindow, IDisposable
    {
        public ChildWindow(nint parent)=>CreateHandle(new System.Windows.Forms.CreateParams{ClassName="STATIC",Parent=parent,Style=0x40000000|0x10000000,Width=50,Height=50});
        public void Dispose()=>DestroyHandle();
    }
    static System.Windows.Forms.Form OffscreenForm()=>new(){StartPosition=System.Windows.Forms.FormStartPosition.Manual,Location=new(-32000,-32000),ShowInTaskbar=false,Width=900,Height=700};
    [Fact,Trait("Category","WindowsInteractive")]
    public async Task ViewOnlyLockIsIdempotentAndUnlockReEnablesEveryNestedWindow()=>await RunSta(()=>
    {
        using var form=OffscreenForm();
        using var host=new RdpActiveXHost{Width=800,Height=600};
        form.Controls.Add(host);form.Show();host.EnsureClient();
        using var container=new ChildWindow(host.Handle);   // stands in for UIContainerClass
        using var input=new ChildWindow(container.Handle);  // stands in for IHWindowClass (deepest)
        var log=new List<string>();host.Diagnostic+=log.Add;
        for(int i=0;i<3;i++)host.SetViewOnly(true);          // repeated lock, as on LoginComplete re-apply
        Assert.True(host.IsViewOnly);Assert.False(host.Enabled);
        Assert.False(MiniDesk.Windows.Native.WindowScope.IsEnabled(input.Handle));
        Assert.True(MiniDesk.Windows.Native.WindowScope.IsEnabled(container.Handle),"repeated lock must not walk up to the parent container");
        Assert.False(host.TryFocusDesktop());
        Assert.Single(log,l=>l.StartsWith("View-only lock applied"));
        // The original bug left the parent disabled too; unlock must recover every nested window.
        MiniDesk.Windows.Native.WindowScope.SetEnabled(container.Handle,false);
        host.SetViewOnly(false);
        Assert.False(host.IsViewOnly);Assert.True(host.Enabled);
        Assert.True(MiniDesk.Windows.Native.WindowScope.IsEnabled(input.Handle));
        Assert.True(MiniDesk.Windows.Native.WindowScope.IsEnabled(container.Handle));
        // Lock/unlock cycles stay symmetric.
        host.SetViewOnly(true);host.SetViewOnly(false);host.SetViewOnly(false);
        Assert.True(MiniDesk.Windows.Native.WindowScope.IsEnabled(input.Handle));Assert.True(host.Enabled);
        Assert.Equal(0,MiniDesk.Windows.Native.WindowScope.EnableDisabledDescendants(host.Handle));
        form.Hide();
    });
    [Fact,Trait("Category","WindowsInteractive")]
    public async Task ControllerIsSingleViewOnlyOwnerAcrossReplaceDisplayHost()=>await RunSta(()=>
    {
        var original=new RdpActiveXHost();
        using var controller=new RdpSessionController(Profile with {StartViewOnly=true},_=>{},original);
        Assert.True(controller.IsViewOnly);
        var first=new RdpActiveXHost();
        controller.ReplaceDisplayHost(first);                 // Plan B pop-out
        Assert.True(original.IsDisposed);Assert.Same(first,controller.Host);
        Assert.True(first.IsViewOnly,"rebuilt host keeps the lock");
        controller.SetViewOnly(false);controller.SetViewOnly(false);
        Assert.False(first.IsViewOnly);
        var second=new RdpActiveXHost();
        controller.ReplaceDisplayHost(second);                // return to main window
        Assert.False(second.IsViewOnly);Assert.True(first.IsDisposed);
        controller.SetViewOnly(true);Assert.True(second.IsViewOnly);Assert.True(controller.IsViewOnly);
    });
    [DllImport("oleaut32.dll",CharSet=CharSet.Unicode)]
    static extern int LoadTypeLibEx(string file,int kind,out System.Runtime.InteropServices.ComTypes.ITypeLib library);
    [Fact,Trait("Category","WindowsInteractive")]
    public void MstscaxTypeLibraryPlacesSendKeysAtSlot14()
    {
        Marshal.ThrowExceptionForHR(LoadTypeLibEx(Path.Combine(Environment.SystemDirectory,"mstscax.dll"),2,out var library));   // REGKIND_NONE
        var iid=RdpNonScriptable.ClientNonScriptable;
        library.GetTypeInfoOfGuid(ref iid,out var info);
        info.GetTypeAttr(out nint attrPointer);
        try
        {
            var attr=Marshal.PtrToStructure<System.Runtime.InteropServices.ComTypes.TYPEATTR>(attrPointer);
            var slots=new Dictionary<string,int>();
            for(int i=0;i<attr.cFuncs;i++)
            {
                info.GetFuncDesc(i,out nint funcPointer);
                try
                {
                    var func=Marshal.PtrToStructure<System.Runtime.InteropServices.ComTypes.FUNCDESC>(funcPointer);
                    var names=new string[4];info.GetNames(func.memid,names,names.Length,out int count);
                    slots[names[0]]=func.oVft/IntPtr.Size;
                    if(names[0]=="SendKeys"){Assert.Equal(3,func.cParams);Assert.Equal(["SendKeys","numKeys","pbArrayKeyUp","plKeyData"],names[..count]);}
                }
                finally {info.ReleaseFuncDesc(funcPointer);}
            }
            Assert.Equal(14,slots["SendKeys"]);Assert.Equal(13,slots["NotifyRedirectDeviceChange"]);
        }
        finally {info.ReleaseTypeAttr(attrPointer);}
    }
    [Fact,Trait("Category","WindowsInteractive")]
    public async Task SendKeysOnRealControlIsReachableAndRefusedWhileDisconnected()=>await WithClient(control=>
    {
        Assert.True(RdpComSupport.HasInterface(control,RdpNonScriptable.ClientNonScriptable));
        // Measured on Windows 11: a disconnected MsRdpClient10 answers E_FAIL for every count (0, 1, 2, 20, 21, 1000)
        // before reading the arrays, so nothing reaches a server and no buffer is overread.
        foreach(int n in new[]{1,2,20,21})
        {
            var error=Assert.ThrowsAny<Exception>(()=>RdpNonScriptable.SendKeysUnchecked(control,new short[n],new int[n]));
            Assert.Equal(unchecked((int)0x80004005),error.HResult);
        }
        var events=MiniDesk.Core.Input.RemoteKeySequence.Build(MiniDesk.Core.Input.RemoteKeyCombo.CtrlAltEnd);
        var refused=Assert.ThrowsAny<Exception>(()=>RdpNonScriptable.SendKeys(control,events.Select(e=>e.Up).ToArray(),events.Select(e=>e.KeyData).ToArray()));
        Assert.Equal(unchecked((int)0x80004005),refused.HResult);
        // Local validation rejects bad input before any COM call.
        Assert.Throws<ArgumentException>(()=>RdpNonScriptable.SendKeys(control,new bool[2],new int[1]));
        Assert.Throws<ArgumentOutOfRangeException>(()=>RdpNonScriptable.SendKeys(control,[],[]));
        Assert.Throws<ArgumentOutOfRangeException>(()=>RdpNonScriptable.SendKeys(control,new bool[21],new int[21]));
    });
    [Fact,Trait("Category","WindowsInteractive")]
    public async Task DisconnectedHostNeverSendsRemoteKeys()=>await RunSta(()=>
    {
        using var container=new System.Windows.Forms.Form();
        using var host=new RdpActiveXHost();
        container.Controls.Add(host);_ = container.Handle;host.CreateControl();
        foreach(var combo in MiniDesk.Core.Input.RemoteKeySequence.All)Assert.False(host.TrySendRemoteKeys(combo));
        host.SetViewOnly(true);
        Assert.False(host.TrySendRemoteKeys(MiniDesk.Core.Input.RemoteKeyCombo.Win));
        Assert.StartsWith("RDP keyboard focus: hookMode=-1 winKey=-1 focusClass=",host.DescribeKeyboardFocus());
        Assert.Contains(" rawKb=",host.DescribeKeyboardFocus());
    });
    [Fact,Trait("Category","WindowsInteractive")]
    public async Task ReconnectPicksUpLatestSavedProfileOnlyWhileDisconnected()=>await RunSta(()=>
    {
        var lines=new List<string>();
        using var controller=new RdpSessionController(Profile with {KeyboardHookMode=2,EnableWindowsKey=false},lines.Add);
        Assert.Throws<ArgumentException>(()=>controller.QueueProfile(Profile with {Id="other"}));
        Assert.Throws<InvalidDataException>(()=>controller.QueueProfile(Profile with {KeyboardHookMode=7}));
        controller.QueueProfile(Profile with {KeyboardHookMode=1,EnableWindowsKey=true});
        Assert.Equal(2,controller.Profile.KeyboardHookMode);           // not applied until the next connect
        controller.CheckAsync(CancellationToken.None).GetAwaiter().GetResult();
        Assert.Equal(1,controller.Profile.KeyboardHookMode);Assert.True(controller.Profile.EnableWindowsKey);
        Assert.Contains(lines,l=>l.Contains("keyboardHookMode=1 winKey=1, keyboard changed"));
        Assert.False(controller.TrySendRemoteKeys(MiniDesk.Core.Input.RemoteKeyCombo.AltTab));
    });
    [Fact]
    public void RdpEventSinkRoutesFocusReleaseAndRelativeMouseMode()
    {
        int? releasedDirection=null;
        bool? relativeMode=null;
        var sink=new RdpConnectionEvents((_,_)=>{},focusReleased:d=>releasedDirection=d,mouseInputModeChanged:r=>relativeMode=r);
        sink.OnFocusReleased(1);
        sink.OnMouseInputModeChanged(true);
        Assert.Equal(1,releasedDirection);
        Assert.True(relativeMode);
        sink.OnMouseInputModeChanged(false);
        Assert.False(relativeMode);
    }
}
