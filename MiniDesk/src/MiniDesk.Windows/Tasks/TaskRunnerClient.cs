using System.Net.Sockets;
using MiniDesk.Core.Tasks;
using MiniDesk.Windows.Security;
namespace MiniDesk.Windows.Tasks;

/// <summary>Loopback TCP JSON-Lines client for the companion runner (orchestrator.py --serve) in the target account.
/// The token is decrypted only while hashing (char[] zeroed at once); only its SHA-256 is sent. No P/Invoke.</summary>
public sealed class TaskRunnerClient(string host,int port,Func<char[]> secret) : ITaskQueueRunner,IRunnerCompanionApi
{
    public static readonly TimeSpan ConnectTimeout=TimeSpan.FromSeconds(3);
    public static readonly TimeSpan ReplyTimeout=TimeSpan.FromSeconds(10);
    public static readonly TimeSpan ReconnectWindow=TimeSpan.FromSeconds(30);
    volatile Connection? active;
    int running;

    public static TaskRunnerClient FromSettings(TaskRunnerSettings settings)
    {
        try {TaskQueueStore.ValidateRunnerHost(settings.Host);}
        catch(InvalidDataException e){throw new TaskRunnerException(TaskRunnerFailure.Refused,e.Message);}
        if(!settings.HasToken)throw new TaskRunnerException(TaskRunnerFailure.NoToken,"No runner token is set");
        string cipher=settings.EncryptedToken!;
        return new(settings.Host,settings.Port,()=>CredentialVault.Unprotect(cipher,CredentialVault.TaskRunnerTokenPurpose));
    }

    public async Task<TaskRunnerStatus> PingAsync(CancellationToken token=default)
    {
        if(active is {} current)return await current.PingAsync(token);
        await using var connection=await ConnectAsync(token);
        return await connection.PingAsync(token);
    }

    public async Task<TaskRunResult> RunAsync(string runId,TaskQueueConfiguration config,IReadOnlyList<TaskQueueItem> tasks,Action<TaskRunEvent> onEvent,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(onEvent);
        if(tasks.Count is <1 or >TaskQueueStore.MaxTasks)throw new ArgumentOutOfRangeException(nameof(tasks),"1..20 tasks");
        foreach(var t in tasks)if(TaskRunnerProtocol.RunnerPathProblem(t) is {} problem)throw new TaskRunnerException(TaskRunnerFailure.Refused,problem);
        if(Interlocked.Exchange(ref running,1)!=0)throw new TaskRunnerException(TaskRunnerFailure.Busy,"queue already running");
        Connection? connection=null;
        try
        {
            connection=await ConnectAsync(token);
            if(connection.Hello.Running)throw new TaskRunnerException(TaskRunnerFailure.Busy,"queue already running");
            active=connection;
            await connection.WriteAsync(TaskRunnerProtocol.StartQueue(runId,config,tasks),token);
            bool started=false;
            using var stopOnCancel=token.Register(()=>{_=active?.TryWriteAsync(TaskRunnerProtocol.Command("stop_queue"));});
            while(true)
            {
                TaskRunnerProtocol.Message? message;
                try {message=await connection.ReadAsync(token,started?null:ReplyTimeout);}
                catch(Exception e) when(started&&e is IOException or SocketException or ObjectDisposedException or InvalidDataException)
                {message=null;}
                if(message==null)
                {
                    if(!started)throw new TaskRunnerException(TaskRunnerFailure.Protocol,"Runner closed the connection before starting the queue");
                    // The run continues in the runner when the connection drops: reconnect and keep following it.
                    var resumed=await ReconnectAsync(runId,token);
                    await connection.DisposeAsync();
                    if(resumed==null)return new(runId,"UNKNOWN","connection to the runner was lost before the run finished");
                    connection=resumed;active=connection;continue;
                }
                switch(message.Type)
                {
                    case "queue_started":started=true;break;
                    case "error" when !started:
                        string reason=message.Str("message")??"start refused";
                        throw new TaskRunnerException(reason.Contains("already running",StringComparison.OrdinalIgnoreCase)?TaskRunnerFailure.Busy:TaskRunnerFailure.Refused,reason);
                    case "auth_error":throw new TaskRunnerException(TaskRunnerFailure.Rejected,"Runner rejected the token");
                    default:
                        if(TaskRunnerProtocol.ToEvent(message) is not {} e||(e.RunId.Length>0&&e.RunId!=runId))break;
                        onEvent(e);
                        if(e.Type==TaskRunEvent.RunFinished)return new(runId,e.Overall??"UNKNOWN",e.Detail);
                        break;
                }
            }
        }
        finally
        {
            active=null;
            if(connection!=null)await connection.DisposeAsync();
            Volatile.Write(ref running,0);
        }
    }
    public Task SkipCurrentAsync()=>Send("skip_current");
    public Task StopAsync()=>Send("stop_queue");
    async Task Send(string command)
    {
        if(active is {} connection){await connection.TryWriteAsync(TaskRunnerProtocol.Command(command));return;}
        // Not following a run from here (for example after MiniDesk restarted): a short-lived connection still reaches the runner.
        await using var temporary=await ConnectAsync(CancellationToken.None);
        await temporary.WriteAsync(TaskRunnerProtocol.Command(command),CancellationToken.None);
        while(await temporary.ReadAsync(CancellationToken.None,ReplyTimeout) is {} reply)
        {
            if(reply.Type=="ack")return;
            if(reply.Type=="error")throw new TaskRunnerException(TaskRunnerFailure.Refused,reply.Str("message")??"refused");
        }
    }
    public ValueTask DisposeAsync(){var current=active;active=null;return current?.DisposeAsync()??ValueTask.CompletedTask;}

    // ---- accounts_*: one short-lived "rpc" connection per call, never while this client follows a run.
    public bool IsRunning=>Volatile.Read(ref running)!=0;
    async Task<TaskRunnerProtocol.Message> CallAsync(byte[] request,string expected,CancellationToken token)
    {
        if(IsRunning)throw new TaskRunnerException(TaskRunnerFailure.Busy,"queue already running");
        await using var connection=await ConnectAsync(token,rpc:true);
        await connection.WriteAsync(request,token);
        while(await connection.ReadAsync(token,ReplyTimeout) is {} reply)
        {
            if(reply.Type==expected)return reply;
            if(reply.Type=="error")throw TaskRunnerProtocol.ToError(reply);
        }
        throw new TaskRunnerException(TaskRunnerFailure.Protocol,"Runner closed the connection");
    }
    static GameAccountInfo Account(TaskRunnerProtocol.Message m)=>
        (m.Root.TryGetProperty("account",out var a)?TaskRunnerProtocol.ToAccount(a):null)??throw new TaskRunnerException(TaskRunnerFailure.Protocol,"Runner sent an invalid account");
    public async Task<GameAccountList> ListAccountsAsync(string? gameId,CancellationToken token=default)=>
        TaskRunnerProtocol.ToAccounts(await CallAsync(TaskRunnerProtocol.AccountsList(gameId),"accounts",token));
    public async Task<GameAccountInfo> CaptureAccountAsync(string gameId,string label,CancellationToken token=default)=>
        Account(await CallAsync(TaskRunnerProtocol.AccountsCapture(gameId,label),"account_saved",token));
    public async Task<GameAccountInfo> SwitchAccountAsync(string accountId,CancellationToken token=default)=>
        Account(await CallAsync(TaskRunnerProtocol.AccountsSwitch(accountId),"account_switched",token));
    /// <summary>accounts_refresh → account_saved. A runner from before Phase 7A answers "unknown message type": reported as
    /// runner_outdated so the user knows to update and restart the companion runner.</summary>
    public async Task<GameAccountInfo> RefreshAccountAsync(string accountId,CancellationToken token=default)
    {
        try {return Account(await CallAsync(TaskRunnerProtocol.AccountsRefresh(accountId),"account_saved",token));}
        catch(CompanionException e) when(e.Code=="refused"&&e.Message.Contains("unknown message type",StringComparison.OrdinalIgnoreCase))
        {
            throw new CompanionException("runner_outdated","this companion runner does not support accounts_refresh");
        }
    }
    public async Task<GameAccountInfo> RenameAccountAsync(string accountId,string label,CancellationToken token=default)=>
        Account(await CallAsync(TaskRunnerProtocol.AccountsRename(accountId,label),"account_saved",token));
    public Task DeleteAccountAsync(string accountId,CancellationToken token=default)=>CallAsync(TaskRunnerProtocol.AccountsDelete(accountId),"ack",token);

    async Task<Connection?> ReconnectAsync(string runId,CancellationToken token)
    {
        var deadline=DateTime.UtcNow+ReconnectWindow;
        while(DateTime.UtcNow<deadline&&!token.IsCancellationRequested)
        {
            try
            {
                var connection=await ConnectAsync(token);
                if(connection.Hello.Running&&connection.Hello.ActiveRunId==runId)return connection;
                await connection.DisposeAsync();return null;   // run already ended (its run_finished was missed)
            }
            catch(TaskRunnerException e) when(e.Kind is TaskRunnerFailure.Unreachable or TaskRunnerFailure.Timeout){}
            await Task.Delay(TimeSpan.FromSeconds(2),token);
        }
        return null;
    }

    async Task<Connection> ConnectAsync(CancellationToken token,bool rpc=false)
    {
        try {TaskQueueStore.ValidateRunnerHost(host);}
        catch(InvalidDataException e){throw new TaskRunnerException(TaskRunnerFailure.Refused,e.Message);}
        string address=host=="localhost"?"127.0.0.1":host;
        var client=new TcpClient(address.Contains(':')?AddressFamily.InterNetworkV6:AddressFamily.InterNetwork){NoDelay=true};
        try
        {
            using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(ConnectTimeout);
                try {await client.ConnectAsync(System.Net.IPAddress.Parse(address),port,timeout.Token);}
                catch(OperationCanceledException) when(!token.IsCancellationRequested){throw new TaskRunnerException(TaskRunnerFailure.Timeout,$"Runner at {host}:{port} did not answer");}
                catch(SocketException e){throw new TaskRunnerException(TaskRunnerFailure.Unreachable,$"Runner at {host}:{port} is not reachable ({e.SocketErrorCode})",e);}
            }
            var connection=new Connection(client);
            string hash;
            char[] plain;
            try {plain=secret();}
            catch(Exception e) when(e is System.Security.Cryptography.CryptographicException or FormatException or ArgumentException)
            {throw new TaskRunnerException(TaskRunnerFailure.NoToken,"The saved runner token cannot be decrypted by this Windows account; set it again",e);}
            try
            {
                if(!TaskRunnerProtocol.IsValidToken(plain))throw new TaskRunnerException(TaskRunnerFailure.NoToken,"Runner token must be 16..256 printable ASCII characters");
                hash=TaskRunnerProtocol.TokenHash(plain);
            }
            finally {Array.Clear(plain);}
            try
            {
                await connection.WriteAsync(rpc?TaskRunnerProtocol.AuthRpc(hash):TaskRunnerProtocol.Auth(hash),token);
                var hello=await connection.ReadAsync(token,ReplyTimeout);
                if(hello?.Type!="auth_ok")throw new TaskRunnerException(TaskRunnerFailure.Rejected,"Runner rejected the token");
                connection.Hello=new(hello.Bool("running"),hello.Str("activeRunId",64),hello.Int("sessionId"),hello.Bool("admin"));
                return connection;
            }
            catch(Exception e) when(e is IOException or InvalidDataException or System.Text.Json.JsonException)
            {await connection.DisposeAsync();throw new TaskRunnerException(TaskRunnerFailure.Rejected,"Runner closed the connection during authentication",e);}
            catch {await connection.DisposeAsync();throw;}
        }
        catch(TaskRunnerException){client.Dispose();throw;}
    }

    sealed class Connection(TcpClient client) : IAsyncDisposable
    {
        readonly NetworkStream stream=client.GetStream();
        readonly SemaphoreSlim writeLock=new(1,1);
        readonly byte[] buffer=new byte[65536];
        readonly MemoryStream pending=new();
        int start,end,disposed;
        public TaskRunnerStatus Hello {get;set;}=new(false,null,null,false);
        public async Task WriteAsync(byte[] line,CancellationToken token)
        {
            await writeLock.WaitAsync(token);
            try {await stream.WriteAsync(line,token);await stream.FlushAsync(token);}
            finally {writeLock.Release();}
        }
        public async Task TryWriteAsync(byte[] line)
        {
            try {await WriteAsync(line,CancellationToken.None);}
            catch(Exception e) when(e is IOException or ObjectDisposedException or SocketException){}
        }
        public async Task<TaskRunnerStatus> PingAsync(CancellationToken token)
        {
            await WriteAsync(TaskRunnerProtocol.Command("ping"),token);
            while(await ReadAsync(token,ReplyTimeout) is {} reply)
                if(reply.Type=="pong")return new(reply.Bool("running"),reply.Str("activeRunId",64),reply.Int("sessionId"),reply.Bool("admin"));
            throw new TaskRunnerException(TaskRunnerFailure.Protocol,"Runner closed the connection");
        }
        /// <summary>Next message, or null at end of stream. A timeout throws TaskRunnerException(Timeout).</summary>
        public async Task<TaskRunnerProtocol.Message?> ReadAsync(CancellationToken token,TimeSpan? timeout)
        {
            using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
            if(timeout is {} t)limit.CancelAfter(t);
            pending.SetLength(0);
            while(true)
            {
                int newline=Array.IndexOf(buffer,(byte)'\n',start,end-start);
                if(newline>=0)
                {
                    pending.Write(buffer,start,newline-start);start=newline+1;
                    if(pending.Length==0)continue;
                    return TaskRunnerProtocol.Parse(pending.GetBuffer().AsSpan(0,(int)pending.Length));
                }
                pending.Write(buffer,start,end-start);start=end=0;
                if(pending.Length>TaskRunnerProtocol.MaxLineBytes)throw new InvalidDataException("Runner message too large");
                int read;
                try {read=await stream.ReadAsync(buffer,limit.Token);}
                catch(OperationCanceledException) when(!token.IsCancellationRequested){throw new TaskRunnerException(TaskRunnerFailure.Timeout,"Runner did not reply in time");}
                if(read==0)return null;
                end=read;
            }
        }
        public ValueTask DisposeAsync()
        {
            if(Interlocked.Exchange(ref disposed,1)==0){client.Dispose();writeLock.Dispose();pending.Dispose();}
            return ValueTask.CompletedTask;
        }
    }
}
