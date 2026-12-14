using MiniDesk.Core.Connections;
using MiniDesk.Windows.Rdp;
using MiniDesk.Windows.Shell;
using Xunit;
namespace MiniDesk.Integration.Tests;
public class CompositionTests
{
    [Fact] public void RuntimeAssembliesHaveNoRemovedAgentContractDependency()
    {
        foreach(var assembly in new[]{typeof(RdpActiveXHost).Assembly,typeof(ConnectionStore).Assembly})
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(),a=>a.Name?.Contains("Contracts",StringComparison.Ordinal)==true||a.Name?.Contains("Agent",StringComparison.Ordinal)==true);
    }
    static readonly System.Reflection.Assembly[] Product=[typeof(RdpActiveXHost).Assembly,typeof(ConnectionStore).Assembly,typeof(MiniDesk.App.App).Assembly];
    [Fact] public void RemovedChildSessionAndP4MouseBridgeTypesAreGone()
    {
        // P4 Child Session + cross-session mouse bridge stay removed. The P5 relative mouse bridge (MouseBridgeFlags,
        // MouseBridgeSession, foreground-only RawMouseCaptureControl) is a different, same-process design.
        foreach(var assembly in Product)
            Assert.DoesNotContain(assembly.GetTypes(),t=>t.Name.Contains("ChildSession",StringComparison.Ordinal)
                ||t.Name is "ChildMouseBridgeHost" or "ChildMouseBridgeRunner" or "MouseBridgeProtocol" or "WtsNative" or "Win32Native" or "SessionStateReader");
    }
    [Fact] public void ProductDeclaresNoHookInjectionOrCrossSessionNativeCalls()
    {
        string[] forbidden=["SetWindowsHookEx","SetWindowsHookExW","SetWindowsHookExA","OpenProcess","OpenProcessToken","CreateProcessWithTokenW","CreateProcessAsUserW",
            "WTSEnumerateProcesses","WTSEnumerateProcessesW","WTSQueryUserToken","DuplicateTokenEx","SendInput","keybd_event","mouse_event","WriteProcessMemory","CreateRemoteThread","GetAsyncKeyState","SetWinEventHook"];
        const System.Reflection.BindingFlags all=System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.DeclaredOnly;
        var imports=Product.SelectMany(a=>a.GetTypes()).SelectMany(t=>t.GetMethods(all))
            .Where(m=>(m.Attributes&System.Reflection.MethodAttributes.PinvokeImpl)!=0)
            .Select(m=>m.GetCustomAttributes(typeof(System.Runtime.InteropServices.DllImportAttribute),false).OfType<System.Runtime.InteropServices.DllImportAttribute>().FirstOrDefault()?.EntryPoint??m.Name)
            .ToArray();
        Assert.NotEmpty(imports);
        Assert.Contains("RegisterRawInputDevices",imports);
        Assert.Contains("RegisterHotKey",imports);        // Ctrl+Alt+G: foreground-scoped hotkey, not keyboard Raw Input or a hook
        Assert.DoesNotContain(imports,name=>forbidden.Contains(name,StringComparer.OrdinalIgnoreCase));
    }
    [Fact] public async Task ActualSingleInstanceActivationIsSeparateFromDesktopConnection()
    {
        string scope="MiniDesk.Test."+Guid.NewGuid().ToString("N");using var stop=new ManualResetEventSlim();
        var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var activated=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);Exception? failure=null;
        var thread=new Thread(()=>
        {
            try{using var first=new SingleInstanceGate(scope);Assert.True(first.IsPrimary);first.Listen(()=>activated.TrySetResult(),_=>{});ready.SetResult();stop.Wait(TimeSpan.FromSeconds(10));}
            catch(Exception e){failure=e;ready.TrySetException(e);}
        }){IsBackground=true};thread.Start();
        try{await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));using var second=new SingleInstanceGate(scope);Assert.False(second.IsPrimary);Assert.True(await second.ActivateExistingAsync());await activated.Task.WaitAsync(TimeSpan.FromSeconds(5));}
        finally{stop.Set();thread.Join(5000);}
        Assert.Null(failure);
    }
}
