namespace MiniDesk.Core.Sessions;

public enum SessionState { Idle, Checking, Initializing, Connecting, Connected, Disconnecting, Disconnected, LoggingOff, Failed }
public record SessionResult(bool Success, string Message, int? ErrorCode = null);
public sealed class SessionOperationException(int errorCode,string message) : Exception(message)
{
    public int ErrorCode { get; } = errorCode;
}
public interface ISessionBackend
{
    event Action<string>? ConnectionLost;
    Task CheckAsync(CancellationToken token);
    Task InitializeAsync(CancellationToken token);
    Task ConnectAsync(CancellationToken token);
    Task DisconnectAsync(CancellationToken token);
    Task LogoffAsync(CancellationToken token);
}
public sealed class SessionManager
{
    readonly ISessionBackend backend;
    readonly SemaphoreSlim gate = new(1, 1);
    readonly Action<string> log;
    public SessionState State { get; private set; } = SessionState.Idle;
    public event Action<SessionState>? StateChanged;
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);
    public SessionManager(ISessionBackend backend, Action<string>? log = null)
    {
        this.backend = backend; this.log = log ?? (_ => { });
        backend.ConnectionLost += reason => { this.log(reason); if (State is SessionState.Connected or SessionState.Connecting) Set(SessionState.Disconnected); };
    }
    void Set(SessionState state) { log($"State {State} -> {state}"); State = state; StateChanged?.Invoke(state); }
    public Task<SessionResult> ConnectAsync(CancellationToken cancellationToken) => Run(Connect, cancellationToken);
    public Task<SessionResult> ReconnectAsync(CancellationToken cancellationToken) => Run(async t => { await Disconnect(t); await Connect(t); }, cancellationToken);
    public Task<SessionResult> DisconnectAsync(CancellationToken cancellationToken) => Run(Disconnect, cancellationToken);
    public Task<SessionResult> LogoffAsync(CancellationToken cancellationToken) => Run(async t => { Set(SessionState.LoggingOff); await backend.LogoffAsync(t); Set(SessionState.Idle); }, cancellationToken);
    async Task Connect(CancellationToken t)
    {
        if (State == SessionState.Connected) return;
        Set(SessionState.Checking); await backend.CheckAsync(t); t.ThrowIfCancellationRequested();
        Set(SessionState.Initializing); await backend.InitializeAsync(t); t.ThrowIfCancellationRequested();
        Set(SessionState.Connecting);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(t);
        deadline.CancelAfter(Timeout);
        try { await backend.ConnectAsync(deadline.Token); deadline.Token.ThrowIfCancellationRequested(); Set(SessionState.Connected); }
        catch (OperationCanceledException) when (!t.IsCancellationRequested) { throw new TimeoutException("RDP 登录等待超时；底层调用不保证已取消。"); }
    }
    async Task Disconnect(CancellationToken t) { Set(SessionState.Disconnecting); await backend.DisconnectAsync(t); Set(SessionState.Disconnected); }
    async Task<SessionResult> Run(Func<CancellationToken, Task> operation, CancellationToken t)
    {
        if (!await gate.WaitAsync(0, CancellationToken.None)) return new(false, "另一个会话操作正在进行。");
        try { t.ThrowIfCancellationRequested(); await operation(t); return new(true, "完成"); }
        catch (Exception e) { Set(SessionState.Failed); log($"{e.GetType().Name} 0x{e.HResult:X8}: {e}"); return new(false, e.Message, e is SessionOperationException s ? s.ErrorCode : e is System.ComponentModel.Win32Exception w ? w.NativeErrorCode : e.HResult); }
        finally { gate.Release(); }
    }
}
