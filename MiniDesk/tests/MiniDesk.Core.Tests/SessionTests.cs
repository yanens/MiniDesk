using MiniDesk.Core.Sessions;
using Xunit;
namespace MiniDesk.Core.Tests;
public class SessionTests
{
    sealed class Backend : ISessionBackend
    {
        public event Action<string>? ConnectionLost;
        public Func<CancellationToken,Task> Connect = _=>Task.CompletedTask;
        public int Calls;
        public Task CheckAsync(CancellationToken t)=>Task.CompletedTask;
        public Task InitializeAsync(CancellationToken t)=>Task.CompletedTask;
        public Task ConnectAsync(CancellationToken t) { Calls++; return Connect(t); }
        public Task DisconnectAsync(CancellationToken t)=>Task.CompletedTask;
        public Task LogoffAsync(CancellationToken t)=>Task.CompletedTask;
        public void Drop()=>ConnectionLost?.Invoke("drop");
    }
    [Fact] public async Task Lifecycle()
    {
        var backend=new Backend(); var manager=new SessionManager(backend); var states=new List<SessionState>(); manager.StateChanged+=states.Add;
        Assert.True((await manager.ConnectAsync(default)).Success); Assert.Equal(SessionState.Connected,manager.State);
        Assert.Equal(new[]{SessionState.Checking,SessionState.Initializing,SessionState.Connecting,SessionState.Connected},states);
        await manager.ConnectAsync(default); Assert.Equal(1,backend.Calls);
        await manager.DisconnectAsync(default); Assert.Equal(SessionState.Disconnected,manager.State);
        await manager.ReconnectAsync(default); Assert.Equal(SessionState.Connected,manager.State);
        await manager.LogoffAsync(default); Assert.Equal(SessionState.Idle,manager.State);
    }
    [Fact] public async Task ConcurrentOperationsAreRejected()
    {
        var pending=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend=new Backend { Connect=_=>pending.Task }; var manager=new SessionManager(backend);
        var first=manager.ConnectAsync(default);
        Assert.False((await manager.ConnectAsync(default)).Success);
        Assert.False((await manager.DisconnectAsync(default)).Success);
        Assert.False((await manager.LogoffAsync(default)).Success);
        pending.SetResult(); Assert.True((await first).Success); Assert.Equal(1,backend.Calls);
    }
    [Fact] public async Task Win32FailureMapsAndCanRecover()
    {
        var logs=new List<string>(); var backend=new Backend { Connect=_=>throw new System.ComponentModel.Win32Exception(5) }; var manager=new SessionManager(backend,logs.Add);
        var result=await manager.ConnectAsync(default); Assert.False(result.Success); Assert.Equal(5,result.ErrorCode); Assert.Equal(SessionState.Failed,manager.State);
        Assert.Contains(logs,s=>s.Contains("Win32Exception") && s.Contains("0x"));
        backend.Connect=_=>Task.CompletedTask; Assert.True((await manager.ConnectAsync(default)).Success);
    }
    [Fact] public async Task TimeoutStopsWaitAndAllowsRetry()
    {
        var backend=new Backend { Connect=t=>Task.Delay(-1,t) }; var manager=new SessionManager(backend) { Timeout=TimeSpan.FromMilliseconds(30) };
        var result=await manager.ConnectAsync(default); Assert.False(result.Success); Assert.Contains("超时",result.Message);
        backend.Connect=_=>Task.CompletedTask; Assert.True((await manager.ConnectAsync(default)).Success);
    }
    [Fact] public async Task CancellationDuringConnectIsNotSuccess()
    {
        var backend=new Backend { Connect=t=>Task.Delay(-1,t) }; var manager=new SessionManager(backend);
        using var source=new CancellationTokenSource(); var request=manager.ConnectAsync(source.Token); source.Cancel();
        Assert.False((await request).Success); Assert.Equal(SessionState.Failed,manager.State);
        backend.Connect=_=>Task.CompletedTask; Assert.True((await manager.ConnectAsync(default)).Success);
    }
    [Fact] public async Task PreCancelledDoesNotCallBackend()
    {
        var backend=new Backend(); var manager=new SessionManager(backend);
        Assert.False((await manager.ConnectAsync(new CancellationToken(true))).Success); Assert.Equal(0,backend.Calls);
    }
    [Fact] public async Task DropDoesNotMeanLogoff()
    {
        var backend=new Backend(); var manager=new SessionManager(backend); await manager.ConnectAsync(default); backend.Drop(); Assert.Equal(SessionState.Disconnected,manager.State);
    }
    [Fact] public async Task RdpDisconnectCodeIsPreserved()
    {
        var backend=new Backend { Connect=_=>throw new SessionOperationException(516,"Windows Sockets 连接失败") };
        var manager=new SessionManager(backend);
        var result=await manager.ConnectAsync(default);
        Assert.False(result.Success); Assert.Equal(516,result.ErrorCode); Assert.Contains("Sockets",result.Message);
    }
    [Fact] public async Task FileLogWritesTimestampAndError()
    {
        var directory=Path.Combine(Path.GetTempPath(),"MiniDesk.Tests",Guid.NewGuid().ToString("N"));
        await using var log=new FileLog(directory); log.Write("COM 0x80004005");await log.FlushAsync();
        var text=File.ReadAllText(Directory.GetFiles(directory).Single()); Assert.Contains("0x80004005",text); Assert.Contains(DateTime.Now.ToString("yyyy-MM-dd"),text);
    }
}
