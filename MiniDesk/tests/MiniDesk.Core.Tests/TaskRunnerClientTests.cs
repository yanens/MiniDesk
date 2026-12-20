using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using MiniDesk.Core.Tasks;
using MiniDesk.Windows.Security;
using MiniDesk.Windows.Tasks;
using Xunit;
namespace MiniDesk.Core.Tests;

/// <summary>TaskRunnerClient against an in-process loopback mock of orchestrator.py --serve (protocol v1).</summary>
public sealed class TaskRunnerClientTests
{
    const string Token="minidesk-test-token-0001";
    static readonly TaskQueueItem Step=TaskTemplates.Create(TaskTemplates.BetterGi) with {Id="genshin",WorkingDir=@"C:\Tools\BetterGI"};

    sealed class MockRunner : IAsyncDisposable
    {
        readonly TcpListener listener=new(IPAddress.Loopback,0);
        public int Port=>((IPEndPoint)listener.LocalEndpoint).Port;
        public List<string> Received {get;}=[];
        public MockRunner(Func<StreamReader,StreamWriter,Task> session)
        {
            listener.Start();
            Served=Task.Run(async()=>
            {
                while(true)
                {
                    TcpClient client;
                    try {client=await listener.AcceptTcpClientAsync();}catch(Exception){return;}
                    _=Task.Run(async()=>
                    {
                        using(client)
                        {
                            var stream=client.GetStream();
                            var reader=new StreamReader(stream,new UTF8Encoding(false));var writer=new StreamWriter(stream,new UTF8Encoding(false)){AutoFlush=true,NewLine="\n"};
                            try {await session(new LoggingReader(reader,Received),writer);}catch(IOException){}catch(ObjectDisposedException){}
                        }
                    });
                }
            });
        }
        public Task Served {get;}
        public ValueTask DisposeAsync(){listener.Stop();return ValueTask.CompletedTask;}
    }
    /// <summary>Records every line the client sends.</summary>
    sealed class LoggingReader(StreamReader inner,List<string> log) : StreamReader(Stream.Null)
    {
        public override async Task<string?> ReadLineAsync(){var line=await inner.ReadLineAsync();if(line!=null)lock(log)log.Add(line);return line;}
    }
    static async Task<bool> Authenticate(StreamReader reader,StreamWriter writer,bool running=false,string? active=null)
    {
        var hello=JsonNode.Parse((await reader.ReadLineAsync())!)!;
        bool ok=(string?)hello["type"]=="auth"&&(int?)hello["version"]==1&&(string?)hello["tokenHash"]==TaskRunnerProtocol.TokenHash(Token);
        await writer.WriteLineAsync(ok?$"{{\"type\":\"auth_ok\",\"version\":1,\"running\":{(running?"true":"false")},\"activeRunId\":{(active==null?"null":$"\"{active}\"")},\"sessionId\":3,\"admin\":true}}":"{\"type\":\"auth_error\",\"message\":\"authentication failed\"}");
        return ok;
    }
    static TaskRunnerClient Client(int port,string token=Token)=>new("127.0.0.1",port,()=>token.ToCharArray());

    [Fact] public async Task AuthenticatesWithHashOnlyAndPings()
    {
        await using var mock=new MockRunner(async(r,w)=>
        {
            if(!await Authenticate(r,w))return;
            while(await r.ReadLineAsync() is {} line)if(line.Contains("\"ping\""))await w.WriteLineAsync("{\"type\":\"pong\",\"version\":1,\"running\":false,\"activeRunId\":null,\"sessionId\":3,\"admin\":true}");
        });
        var status=await Client(mock.Port).PingAsync();
        Assert.Equal(new TaskRunnerStatus(false,null,3,true),status);
        lock(mock.Received)
        {
            Assert.All(mock.Received,line=>Assert.DoesNotContain(Token,line));
            Assert.Contains(TaskRunnerProtocol.TokenHash(Token),mock.Received[0]);
        }
    }
    [Fact] public async Task WrongTokenIsRejected()
    {
        await using var mock=new MockRunner(async(r,w)=>await Authenticate(r,w));
        var e=await Assert.ThrowsAsync<TaskRunnerException>(()=>Client(mock.Port,"wrong-token-0000000").PingAsync());
        Assert.Equal(TaskRunnerFailure.Rejected,e.Kind);
    }
    [Fact] public async Task InvalidOrUnreadableTokensNeverConnect()
    {
        var e=await Assert.ThrowsAsync<TaskRunnerException>(()=>new TaskRunnerClient("127.0.0.1",1,()=>throw new System.Security.Cryptography.CryptographicException()).PingAsync());
        Assert.Equal(TaskRunnerFailure.Unreachable,e.Kind);   // nothing listens on port 1: fails before the token is touched
        Assert.Equal(TaskRunnerFailure.NoToken,Assert.Throws<TaskRunnerException>(()=>TaskRunnerClient.FromSettings(new TaskRunnerSettings())).Kind);
        Assert.Equal(TaskRunnerFailure.Refused,Assert.Throws<TaskRunnerException>(()=>TaskRunnerClient.FromSettings(new TaskRunnerSettings{Host="192.168.1.20",EncryptedToken="QUJD"})).Kind);
        await using var mock=new MockRunner(async(r,w)=>await Authenticate(r,w));
        Assert.Equal(TaskRunnerFailure.NoToken,(await Assert.ThrowsAsync<TaskRunnerException>(()=>Client(mock.Port,"short").PingAsync())).Kind);
    }
    [Fact] public async Task DpapiTokenRoundTripsThroughTheVaultPurpose()
    {
        string cipher=CredentialVault.Protect(Token,CredentialVault.TaskRunnerTokenPurpose);
        Assert.DoesNotContain(Token,cipher);
        Assert.Throws<System.Security.Cryptography.CryptographicException>(()=>CredentialVault.Unprotect(cipher,CredentialVault.RelativeMouseTokenPurpose));
        await using var mock=new MockRunner(async(r,w)=>
        {
            if(!await Authenticate(r,w))return;
            while(await r.ReadLineAsync() is {} line)if(line.Contains("\"ping\""))await w.WriteLineAsync("{\"type\":\"pong\",\"running\":false}");
        });
        var client=TaskRunnerClient.FromSettings(new TaskRunnerSettings{Host="127.0.0.1",Port=mock.Port,EncryptedToken=cipher});
        Assert.False((await client.PingAsync()).Running);
    }
    [Fact] public async Task RunStreamsEventsAndSkipReachesTheRunner()
    {
        var skipSeen=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var mock=new MockRunner(async(r,w)=>
        {
            if(!await Authenticate(r,w))return;
            var start=JsonNode.Parse((await r.ReadLineAsync())!)!;
            Assert.Equal("start_queue",(string?)start["type"]);string run=(string)start["runId"]!;
            Assert.Equal("genshin",(string?)start["config"]!["steps"]![0]!["id"]);
            await w.WriteLineAsync($"{{\"type\":\"queue_started\",\"runId\":\"{run}\",\"steps\":1}}");
            await w.WriteLineAsync($"{{\"type\":\"step_started\",\"runId\":\"{run}\",\"stepId\":\"genshin\",\"name\":\"G\",\"index\":1,\"total\":1}}");
            await w.WriteLineAsync($"{{\"type\":\"step_log\",\"runId\":\"{run}\",\"stepId\":\"genshin\",\"stream\":\"stdout\",\"line\":\"hello\"}}");
            await w.WriteLineAsync("{\"type\":\"step_log\",\"runId\":\"someone-else\",\"stepId\":\"genshin\",\"stream\":\"stdout\",\"line\":\"foreign\"}");
            string? control=await r.ReadLineAsync();
            Assert.Contains("\"skip_current\"",control);skipSeen.SetResult();
            await w.WriteLineAsync("{\"type\":\"ack\",\"command\":\"skip_current\"}");
            await w.WriteLineAsync($"{{\"type\":\"step_finished\",\"runId\":\"{run}\",\"stepId\":\"genshin\",\"status\":\"SKIPPED\",\"detail\":\"skipped by user\",\"exitCode\":null,\"durationSeconds\":2.5}}");
            await w.WriteLineAsync($"{{\"type\":\"run_finished\",\"runId\":\"{run}\",\"overall\":\"SKIPPED\",\"counts\":{{}}}}");
        });
        var client=Client(mock.Port);var events=new List<TaskRunEvent>();
        var logged=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run=client.RunAsync("run-42",new TaskQueueConfiguration(),[Step],e=>{lock(events)events.Add(e);if(e.Type==TaskRunEvent.StepLog)logged.TrySetResult();});
        await logged.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await client.SkipCurrentAsync();
        await skipSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var result=await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new TaskRunResult("run-42","SKIPPED"),result);
        Assert.Equal([TaskRunEvent.StepStarted,TaskRunEvent.StepLog,TaskRunEvent.StepFinished,TaskRunEvent.RunFinished],events.Select(e=>e.Type));
        Assert.Equal("hello",events[1].Line);Assert.Equal((TaskStepStatus.Skipped,2.5),(events[2].Status,events[2].DurationSeconds));
    }
    [Fact] public async Task BusyRunnerAndRefusedQueuesThrowTypedErrors()
    {
        await using var busy=new MockRunner(async(r,w)=>await Authenticate(r,w,running:true,active:"other"));
        Assert.Equal(TaskRunnerFailure.Busy,(await Assert.ThrowsAsync<TaskRunnerException>(()=>Client(busy.Port).RunAsync("r",new(),[Step],_=>{}))).Kind);
        await using var refuse=new MockRunner(async(r,w)=>
        {
            if(!await Authenticate(r,w))return;
            await r.ReadLineAsync();
            await w.WriteLineAsync("{\"type\":\"error\",\"command\":\"start_queue\",\"message\":\"config error: steps[0].executable missing\"}");
        });
        var e=await Assert.ThrowsAsync<TaskRunnerException>(()=>Client(refuse.Port).RunAsync("r",new(),[Step],_=>{}));
        Assert.Equal(TaskRunnerFailure.Refused,e.Kind);Assert.Contains("config error",e.Message);
        Assert.Equal(TaskRunnerFailure.Refused,(await Assert.ThrowsAsync<TaskRunnerException>(()=>Client(refuse.Port).RunAsync("r",new(),[Step with {WorkingDir="relative"}],_=>{}))).Kind);
    }
    [Fact] public async Task LostConnectionResumesTheSameRunAfterReconnect()
    {
        int connections=0;
        await using var mock=new MockRunner(async(r,w)=>
        {
            int n=Interlocked.Increment(ref connections);
            if(n==1)
            {
                if(!await Authenticate(r,w))return;
                var start=JsonNode.Parse((await r.ReadLineAsync())!)!;
                await w.WriteLineAsync($"{{\"type\":\"queue_started\",\"runId\":\"{start["runId"]}\",\"steps\":1}}");
                await w.WriteLineAsync($"{{\"type\":\"step_started\",\"runId\":\"{start["runId"]}\",\"stepId\":\"genshin\"}}");
                return;   // drop the connection mid-run
            }
            if(!await Authenticate(r,w,running:true,active:"keep-1"))return;
            await w.WriteLineAsync("{\"type\":\"step_finished\",\"runId\":\"keep-1\",\"stepId\":\"genshin\",\"status\":\"PASS\",\"detail\":\"matched completion pattern\"}");
            await w.WriteLineAsync("{\"type\":\"run_finished\",\"runId\":\"keep-1\",\"overall\":\"PASS\"}");
        });
        var events=new List<TaskRunEvent>();
        var result=await Client(mock.Port).RunAsync("keep-1",new(),[Step],e=>{lock(events)events.Add(e);}).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("PASS",result.Overall);Assert.Equal(2,connections);
        Assert.Contains(events,e=>e.Type==TaskRunEvent.StepFinished&&e.Status==TaskStepStatus.Pass);
    }
    // ---- Phase 6B: accounts_* over short-lived "rpc" connections
    [Fact] public async Task CompanionCallsUseRpcConnectionsAndKeepOnlyMetadata()
    {
        int connections=0;
        await using var mock=new MockRunner(async(r,w)=>
        {
            Interlocked.Increment(ref connections);
            if(!await Authenticate(r,w))return;
            while(await r.ReadLineAsync() is {} line)
            {
                var m=JsonNode.Parse(line)!;
                string reply=(string?)m["type"] switch
                {
                    "accounts_list"=>"""{"type":"accounts","accounts":[{"id":"0a1b2c3d","gameId":"genshin_cn","label":"主号","isActive":true,"updatedAt":"2026-12-13T08:00:00Z","payload":"SECRET"}],"active":{"genshin_cn":"0a1b2c3d"},"present":{"genshin_cn":true}}""",
                    "accounts_capture"=>$$$"""{"type":"account_saved","account":{"id":"0a1b2c3e","gameId":"{{{m["gameId"]}}}","label":"{{{m["label"]}}}","isActive":true}}""",
                    "accounts_switch"=>"""{"type":"error","command":"accounts_switch","code":"game_running","message":"Close the game before switching accounts (YuanShen.exe is running)"}""",
                    "accounts_rename"=>"""{"type":"account_saved","account":{"id":"0a1b2c3d","gameId":"genshin_cn","label":"Main","isActive":false}}""",
                    "accounts_delete"=>"""{"type":"ack","command":"accounts_delete"}""",
                    _=>"""{"type":"error","code":"refused","message":"unknown command"}"""
                };
                await w.WriteLineAsync(reply);
            }
        });
        var client=Client(mock.Port);
        var list=await client.ListAccountsAsync(null);
        Assert.Equal(new GameAccountInfo("0a1b2c3d","genshin_cn","主号",null,"2026-12-13T08:00:00Z",true),Assert.Single(list.Accounts));
        Assert.Equal("0a1b2c3d",list.Active["genshin_cn"]);
        Assert.Equal("小号",(await client.CaptureAccountAsync("genshin_cn","小号")).Label);
        var refused=await Assert.ThrowsAsync<CompanionException>(()=>client.SwitchAccountAsync("0a1b2c3d"));
        Assert.Equal("game_running",refused.Code);
        Assert.Equal("Main",(await client.RenameAccountAsync("0a1b2c3d","Main")).Label);
        await client.DeleteAccountAsync("0a1b2c3d");
        Assert.Equal(5,connections);   // one short-lived connection per call
        lock(mock.Received)
        {
            Assert.All(mock.Received,line=>Assert.DoesNotContain(Token,line));
            Assert.All(mock.Received.Where(l=>l.Contains("\"auth\"")),line=>Assert.Contains("\"role\":\"rpc\"",line));
        }
    }
    /// <summary>Phase 7A: accounts_refresh wire format, account_saved reply, typed errors, and the message for a runner from before 7A.</summary>
    [Fact] public async Task RefreshAccountSendsAccountsRefreshAndMapsErrors()
    {
        bool outdated=false;
        await using var mock=new MockRunner(async(r,w)=>
        {
            if(!await Authenticate(r,w))return;
            while(await r.ReadLineAsync() is {} line)
            {
                var m=JsonNode.Parse(line)!;
                string id=(string?)m["accountId"]??"";
                string reply=outdated?"""{"type":"error","message":"unknown message type 'accounts_refresh'"}"""
                    :(string?)m["type"]!="accounts_refresh"?"""{"type":"error","code":"refused","message":"unexpected"}"""
                    :id=="0a1b2c3d"?"""{"type":"account_saved","command":"accounts_refresh","account":{"id":"0a1b2c3d","gameId":"genshin_cn","label":"Main","createdAt":"2026-12-10T08:00:00Z","updatedAt":"2026-12-16T09:30:00Z","isActive":true}}"""
                    :id=="0a1b2c3e"?"""{"type":"error","command":"accounts_refresh","code":"duplicate_login","message":"Current sign-in already belongs to another saved account 'Alt'"}"""
                    :"""{"type":"error","command":"accounts_refresh","code":"queue_running","message":"a queue is running: try again when it has finished"}""";
                await w.WriteLineAsync(reply);
            }
        });
        var client=Client(mock.Port);
        var saved=await client.RefreshAccountAsync("0a1b2c3d");
        Assert.Equal(new GameAccountInfo("0a1b2c3d","genshin_cn","Main","2026-12-10T08:00:00Z","2026-12-16T09:30:00Z",true),saved);
        Assert.Equal("duplicate_login",(await Assert.ThrowsAsync<CompanionException>(()=>client.RefreshAccountAsync("0a1b2c3e"))).Code);
        Assert.Equal("queue_running",(await Assert.ThrowsAsync<CompanionException>(()=>client.RefreshAccountAsync("0a1b2c3f"))).Code);
        outdated=true;
        Assert.Equal("runner_outdated",(await Assert.ThrowsAsync<CompanionException>(()=>client.RefreshAccountAsync("0a1b2c3d"))).Code);
        lock(mock.Received)
        {
            var request=JsonNode.Parse(mock.Received.First(l=>l.Contains("accounts_refresh")))!.AsObject();
            Assert.Equal(["type","accountId"],request.Select(p=>p.Key));
            Assert.Equal(("accounts_refresh","0a1b2c3d"),((string?)request["type"],(string?)request["accountId"]));
            Assert.All(mock.Received.Where(l=>l.Contains("\"auth\"")),line=>Assert.Contains("\"role\":\"rpc\"",line));
        }
        Assert.Equal("""{"type":"accounts_refresh","accountId":"0a1b2c3d"}""",Encoding.UTF8.GetString(TaskRunnerProtocol.AccountsRefresh("0a1b2c3d")).TrimEnd('\n'));
    }
    [Fact] public async Task CompanionCallsAreRefusedWhileThisClientFollowsARun()
    {
        var release=new TaskCompletionSource();
        await using var mock=new MockRunner(async(r,w)=>
        {
            if(!await Authenticate(r,w))return;
            while(await r.ReadLineAsync() is {} line)
            {
                if(line.Contains("\"start_queue\"")){await w.WriteLineAsync("{\"type\":\"queue_started\",\"runId\":\"busy-1\"}");await release.Task;
                    await w.WriteLineAsync("{\"type\":\"run_finished\",\"runId\":\"busy-1\",\"overall\":\"PASS\"}");}
            }
        });
        var client=Client(mock.Port);
        var run=client.RunAsync("busy-1",new(),[Step],_=>{});
        for(int i=0;i<100&&!client.IsRunning;i++)await Task.Delay(20);
        var busy=await Assert.ThrowsAsync<TaskRunnerException>(()=>client.ListAccountsAsync(null));
        Assert.Equal(TaskRunnerFailure.Busy,busy.Kind);
        release.SetResult();
        Assert.Equal("PASS",(await run.WaitAsync(TimeSpan.FromSeconds(20))).Overall);
    }
}

/// <summary>Local mode runs harmless cmd.exe batch files in this test's own session (no game, no other session).</summary>
public sealed class LocalTaskQueueRunnerTests
{
    static string Temp(){string d=Path.Combine(Path.GetTempPath(),"MiniDesk.Tests",Guid.NewGuid().ToString("N"));Directory.CreateDirectory(d);return d;}
    static TaskQueueItem Script(string dir,string id,string body,TaskCompletionMode mode=TaskCompletionMode.ProcessExit,string pattern="",string log="")
    {
        File.WriteAllText(Path.Combine(dir,id+".cmd"),"@echo off\r\n"+body.Replace("\n","\r\n")+"\r\n");
        return TaskTemplates.Create(TaskTemplates.Custom) with {Id=id,Name=id,WorkingDir=dir,Executable=id+".cmd",TimeoutMinutes=1,CooldownSeconds=0,CompletionMode=mode,CompletionPattern=pattern,CompletionLogPath=log};
    }
    static async Task<(TaskRunResult Result,List<TaskRunEvent> Events)> Run(LocalTaskQueueRunner runner,TaskQueueConfiguration config,IReadOnlyList<TaskQueueItem> tasks,Action<TaskRunEvent>? also=null)
    {
        var events=new List<TaskRunEvent>();
        var result=await runner.RunAsync("local-1",config,tasks,e=>{lock(events)events.Add(e);also?.Invoke(e);}).WaitAsync(TimeSpan.FromSeconds(60));
        return (result,events);
    }
    const string Chinese="测试成功：原神启动";
    static bool AnsiIsChinese=>LocalTaskQueueRunner.FallbackEncoding.CodePage is 936 or 54936;
    static byte[] Gbk(string text){Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);return Encoding.GetEncoding("gb18030").GetBytes(text);}
    [Fact] public void DecodeLineReadsUtf8StrictlyAndFallsBackToTheAnsiCodePage()
    {
        Assert.Equal(Chinese,LocalTaskQueueRunner.DecodeLine(Encoding.UTF8.GetBytes(Chinese)));
        Assert.Equal("plain",LocalTaskQueueRunner.DecodeLine("plain"u8));
        string gbk=LocalTaskQueueRunner.DecodeLine(Gbk(Chinese));
        if(AnsiIsChinese){Assert.Equal(Chinese,gbk);Assert.DoesNotContain('\uFFFD',gbk);}   // Chinese Windows (ANSI code page 936), as on the target machines
        else Assert.Equal(LocalTaskQueueRunner.FallbackEncoding.GetString(Gbk(Chinese)),gbk);
        Assert.NotNull(LocalTaskQueueRunner.DecodeLine([0xFF,0xFE,0x81]));
    }
    [Fact] public async Task Utf8AndGbkToolOutputStreamsWithoutMojibake()
    {
        if(!AnsiIsChinese)return;   // GBK output is decoded with the system ANSI code page: only meaningful on Chinese Windows (936)
        string dir=Temp();var runner=new LocalTaskQueueRunner(Path.Combine(dir,"logs"));
        File.WriteAllBytes(Path.Combine(dir,"gbk.txt"),[..Gbk(Chinese),(byte)'\r',(byte)'\n']);
        File.WriteAllBytes(Path.Combine(dir,"utf8.txt"),[..Encoding.UTF8.GetBytes("一条龙和配置组任务结束"),(byte)'\n']);
        var task=Script(dir,"enc","type gbk.txt\ntype utf8.txt\necho env %PYTHONIOENCODING% %PYTHONUTF8%\nexit /b 0");
        string log=Path.Combine(dir,"tool.log");File.WriteAllBytes(log,[]);
        var tail=new LocalTaskQueueRunner.LogTail(log);
        using(var f=new FileStream(log,FileMode.Append))f.Write([..Gbk(Chinese),(byte)'\r',(byte)'\n']);
        Assert.Equal([Chinese],tail.Poll());
        var (result,events)=await Run(runner,new TaskQueueConfiguration{KillGraceSeconds=1},[task]);
        Assert.Equal("PASS",result.Overall);
        var lines=events.Where(e=>e.Type==TaskRunEvent.StepLog&&e.Stream=="stdout").Select(e=>e.Line).ToList();
        // TryAdd: a value the user already has (e.g. utf-8:surrogateescape) is kept; otherwise utf-8 / 1.
        string env=$"env {Environment.GetEnvironmentVariable("PYTHONIOENCODING") ?? "utf-8"} {Environment.GetEnvironmentVariable("PYTHONUTF8") ?? "1"}";
        Assert.Equal([Chinese,"一条龙和配置组任务结束",env],lines);
        Assert.DoesNotContain(lines,l=>l!.Contains('\uFFFD'));
        string day=Directory.GetDirectories(Path.Combine(dir,"logs")).Single();
        byte[] raw=File.ReadAllBytes(Directory.GetFiles(day,"*-enc.stdout.log").Single());
        Assert.True(raw.AsSpan().IndexOf(Gbk(Chinese))>=0,"the step log must keep the tool's bytes unchanged");
    }
    [Fact] public async Task ProcessExitAndLogPatternAndStopOnFailure()
    {
        string dir=Temp();var runner=new LocalTaskQueueRunner(Path.Combine(dir,"logs"));
        var ok=Script(dir,"ok","echo hello from ok\nexit /b 0");
        var fail=Script(dir,"fail","echo failing 1>&2\nexit /b 3");
        var pattern=Script(dir,"pattern","echo working\necho ALL TASKS DONE\nping -n 60 127.0.0.1 >nul",TaskCompletionMode.LogPattern,@"TASKS\s+DONE");
        var never=Script(dir,"never","exit /b 0");
        var (result,events)=await Run(runner,new TaskQueueConfiguration{KillGraceSeconds=1,StopOnFailure=true},[ok,pattern,fail,never]);
        Assert.Equal("FAILED",result.Overall);
        var finished=events.Where(e=>e.Type==TaskRunEvent.StepFinished).ToDictionary(e=>e.StepId!);
        Assert.Equal(TaskStepStatus.Pass,finished["ok"].Status);
        Assert.Equal((TaskStepStatus.Pass,"matched completion pattern"),(finished["pattern"].Status,finished["pattern"].Detail));
        Assert.True(finished["pattern"].DurationSeconds<30,"pattern match must end the step without waiting for the tool");
        Assert.Equal((TaskStepStatus.Failed,3),(finished["fail"].Status,finished["fail"].ExitCode));
        Assert.Equal(TaskStepStatus.Skipped,finished["never"].Status);Assert.Contains("stop_on_failure",finished["never"].Detail);
        Assert.Contains(events,e=>e.Type==TaskRunEvent.StepLog&&e.StepId=="ok"&&e.Line=="hello from ok");
        Assert.Contains(events,e=>e.Type==TaskRunEvent.StepLog&&e.StepId=="fail"&&e.Stream=="stderr");
        string day=Directory.GetDirectories(Path.Combine(dir,"logs")).Single();
        Assert.Contains(Directory.GetFiles(day,"*-ok.stdout.log"),f=>File.ReadAllText(f).Contains("hello from ok"));
    }
    [Fact] public async Task LogFilePatternIgnoresStaleLinesAndStopCancelsTheTree()
    {
        string dir=Temp();var runner=new LocalTaskQueueRunner(Path.Combine(dir,"logs"));
        string log=Path.Combine(dir,"tool.log");File.WriteAllText(log,"COMPLETE from yesterday\r\n");
        var tail=Script(dir,"tail","ping -n 3 127.0.0.1 >nul\necho new run COMPLETE>>\"%~dp0tool.log\"\nping -n 60 127.0.0.1 >nul",TaskCompletionMode.LogPattern,"COMPLETE","tool.log");
        var (result,events)=await Run(runner,new TaskQueueConfiguration{KillGraceSeconds=1},[tail]);
        Assert.Equal("PASS",result.Overall);
        var done=events.Single(e=>e.Type==TaskRunEvent.StepFinished);
        Assert.True(done.DurationSeconds>=1.5,"matched a stale line");
        Assert.Contains(events,e=>e.Stream=="file"&&e.Line!.Contains("new run COMPLETE"));
        Assert.DoesNotContain(events,e=>e.Stream=="file"&&e.Line!.Contains("yesterday"));

        var slow=Script(dir,"slow","ping -n 60 127.0.0.1 >nul");var after=Script(dir,"after","exit /b 0");
        (result,events)=await Run(runner,new TaskQueueConfiguration{KillGraceSeconds=1},[slow,after],e=>{if(e.Type==TaskRunEvent.StepStarted)_=runner.StopAsync();});
        Assert.Equal("CANCELLED",result.Overall);
        var finished=events.Where(e=>e.Type==TaskRunEvent.StepFinished).ToArray();
        Assert.Equal([TaskStepStatus.Cancelled,TaskStepStatus.Skipped],finished.Select(e=>e.Status!.Value));
        Assert.True(finished[0].DurationSeconds<30);
    }
    [Fact] public async Task SkipEndsOnlyTheCurrentStepAndBadInputsFailCleanly()
    {
        string dir=Temp();var runner=new LocalTaskQueueRunner(Path.Combine(dir,"logs"));
        var slow=Script(dir,"slow","ping -n 60 127.0.0.1 >nul");var next=Script(dir,"next","exit /b 0");
        var missing=TaskTemplates.Create(TaskTemplates.Custom) with {Id="missing",WorkingDir=dir,Executable="nope.exe"};
        var txt=Script(dir,"txt","x") with {Executable="txt.txt"};File.WriteAllText(Path.Combine(dir,"txt.txt"),"x");
        var (result,events)=await Run(runner,new TaskQueueConfiguration{KillGraceSeconds=1},[slow,next,missing,txt],e=>{if(e.Type==TaskRunEvent.StepStarted&&e.StepId=="slow")_=runner.SkipCurrentAsync();});
        var finished=events.Where(e=>e.Type==TaskRunEvent.StepFinished).ToDictionary(e=>e.StepId!);
        Assert.Equal(TaskStepStatus.Skipped,finished["slow"].Status);Assert.Equal(TaskStepStatus.Pass,finished["next"].Status);
        Assert.Equal((TaskStepStatus.Failed,"executable not found"),(finished["missing"].Status,finished["missing"].Detail));
        Assert.Equal(TaskStepStatus.Failed,finished["txt"].Status);Assert.Contains("unsupported executable type",finished["txt"].Detail);
        Assert.Equal("FAILED",result.Overall);
        Assert.Equal(["a","2026-01-02","{x}",dir+"\\x"],LocalTaskQueueRunner.RenderArgs(["a","{date}","{{x}}","{working_dir}\\x"],dir,"2026-01-02","L","s"));
        Assert.Equal(["/c",@"C:\t\a.bat","-x"],LocalTaskQueueRunner.BuildStartInfo(@"C:\t\a.bat",["-x"]).ArgumentList);
        Assert.Equal("powershell.exe",LocalTaskQueueRunner.BuildStartInfo(@"C:\t\a.ps1",[]).FileName);
        Assert.Equal("no game process running",LocalTaskQueueRunner.StopGames(["MiniDeskNoSuchGame-"+Guid.NewGuid().ToString("N")[..8]+".exe"],0));
    }
}
