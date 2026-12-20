using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MiniDesk.Core.Tasks;
namespace MiniDesk.Windows.Tasks;

/// <summary>Runs the queue in MiniDesk's own account and session (no companion runner). Managed System.Diagnostics.Process only:
/// no P/Invoke, nothing in other sessions. Process trees are ended with Kill(entireProcessTree:true) after a graceful close.
/// Limitation: helpers that outlive the launched root process are not tracked (the companion runner's Job Object does that).
/// Output: stdout/stderr bytes go to the step logs unchanged; streamed lines are decoded per line by <see cref="DecodeLine"/>
/// (strict UTF-8, else the Windows ANSI code page such as GBK / CP936), so Chinese tool output is never garbled.</summary>
public sealed class LocalTaskQueueRunner(string logRoot,LocalGameAccountService? accounts=null,Func<string,bool>? isRunning=null) : ITaskQueueRunner,IRunnerCompanionApi
{
    readonly Func<string,bool> isRunning=isRunning??LocalGameAccountService.IsRunningInThisSession;
    LocalGameAccountService? accounts=accounts;
    /// <summary>Game accounts in MiniDesk's own account (created on first use).</summary>
    public LocalGameAccountService Accounts=>accounts??=new LocalGameAccountService(isRunning:this.isRunning);
    static readonly TimeSpan LogPoll=TimeSpan.FromMilliseconds(500);
    volatile bool skip,stop;
    int running;
    public TimeSpan PollInterval {get;init;}=TimeSpan.FromMilliseconds(100);

    public Task<TaskRunnerStatus> PingAsync(CancellationToken token=default)
    {
        using var self=Process.GetCurrentProcess();
        return Task.FromResult(new TaskRunnerStatus(Volatile.Read(ref running)!=0,null,self.SessionId,false));
    }
    public Task SkipCurrentAsync(){skip=true;return Task.CompletedTask;}
    public Task StopAsync(){stop=true;return Task.CompletedTask;}
    public ValueTask DisposeAsync(){stop=true;return ValueTask.CompletedTask;}

    public async Task<TaskRunResult> RunAsync(string runId,TaskQueueConfiguration config,IReadOnlyList<TaskQueueItem> tasks,Action<TaskRunEvent> onEvent,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(onEvent);
        if(Interlocked.Exchange(ref running,1)!=0)throw new TaskRunnerException(TaskRunnerFailure.Busy,"queue already running");
        skip=stop=false;
        using var stopOnCancel=token.Register(()=>stop=true);
        var statuses=new List<TaskStepStatus>();
        try
        {
            string? stopRemaining=null;
            string date=DateTime.Now.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
            string dayDir=Path.Combine(logRoot,date);Directory.CreateDirectory(dayDir);
            for(int i=0;i<tasks.Count;i++)
            {
                var task=tasks[i];
                string? reason=stopRemaining??(stop?"queue stopped by user":null);
                if(reason!=null)
                {
                    statuses.Add(TaskStepStatus.Skipped);
                    onEvent(new(){Type=TaskRunEvent.StepFinished,RunId=runId,StepId=task.Id,Status=TaskStepStatus.Skipped,Detail=reason,DurationSeconds=0});
                    continue;
                }
                skip=false;   // before step_started: a skip sent right after it applies to this step
                onEvent(new(){Type=TaskRunEvent.StepStarted,RunId=runId,StepId=task.Id,Name=task.Name});
                var begin=Stopwatch.GetTimestamp();
                void Log(OutputLine line)=>onEvent(new(){Type=TaskRunEvent.StepLog,RunId=runId,StepId=task.Id,Stream=line.Stream,Line=line.Text});
                var (status,detail,exit)=await Task.Run(()=>SwitchAccount(task,config,Log)) is {} problem
                    ?(TaskStepStatus.Failed,problem,(int?)null)
                    :await RunStepAsync(task,config,dayDir,date,Log);
                if(task.StopGameAfterRun&&task.GameProcessNames.Count>0&&status!=TaskStepStatus.Skipped)
                {
                    string games=await Task.Run(()=>StopGames(task.GameProcessNames,config.KillGraceSeconds));
                    onEvent(new(){Type=TaskRunEvent.StepLog,RunId=runId,StepId=task.Id,Stream="runner",Line="game stop: "+games});
                }
                if(status==TaskStepStatus.Pass&&!string.IsNullOrWhiteSpace(task.GameAccountId))
                    await Task.Run(()=>RefreshAccountAfterPass(task,Log));   // after the game stop; skipped while the game still runs
                statuses.Add(status);
                onEvent(new(){Type=TaskRunEvent.StepFinished,RunId=runId,StepId=task.Id,Status=status,Detail=detail,ExitCode=exit,DurationSeconds=Stopwatch.GetElapsedTime(begin).TotalSeconds});
                if(status is TaskStepStatus.Failed or TaskStepStatus.TimedOut&&config.StopOnFailure)stopRemaining=$"previous step '{task.Id}' {TaskRunEvent.Wire(status)} and stop_on_failure=true";
                if(task.CooldownSeconds>0&&i<tasks.Count-1&&stopRemaining==null&&!stop)
                {
                    var until=DateTime.UtcNow.AddSeconds(task.CooldownSeconds);
                    while(DateTime.UtcNow<until&&!stop)await Task.Delay(PollInterval,CancellationToken.None);
                }
            }
            string overall=statuses.Contains(TaskStepStatus.Cancelled)?"CANCELLED":statuses.All(s=>s==TaskStepStatus.Skipped)?"SKIPPED":statuses.Where(s=>s!=TaskStepStatus.Skipped).All(s=>s==TaskStepStatus.Pass)?"PASS":"FAILED";
            onEvent(new(){Type=TaskRunEvent.RunFinished,RunId=runId,Overall=overall});
            token.ThrowIfCancellationRequested();
            return new(runId,overall);
        }
        finally {Volatile.Write(ref running,0);}
    }

    public readonly record struct OutputLine(string Stream,string Text);

    /// <summary>Pre-step account switch (same rules as the runner): null when there is nothing to do or it worked, else why the step fails.
    /// A running game is closed first only when the task may close it (StopGameAfterRun); the log names the label, never values.</summary>
    string? SwitchAccount(TaskQueueItem task,TaskQueueConfiguration config,Action<OutputLine> onLine)
    {
        if(string.IsNullOrWhiteSpace(task.GameAccountId))return null;
        if(GameRegistrySpec.Find(task.GameId) is not {} spec)return $"account switch failed: unsupported game '{task.GameId}'";
        try
        {
            string label=Accounts.Label(task.GameAccountId);
            if(isRunning(spec.Process))
            {
                if(!task.StopGameAfterRun)return $"{spec.Process} is running: close the game before switching accounts (or enable stopping the game)";
                onLine(new("runner","game stop before account switch: "+StopGames([spec.Process,..task.GameProcessNames],config.KillGraceSeconds)));
                if(isRunning(spec.Process))return $"{spec.Process} is still running: account switch failed";
            }
            Accounts.Switch(task.GameAccountId,task.GameId);
            onLine(new("runner",$"Switched {task.GameId} account to '{label}'"));
            return null;
        }
        catch(CompanionException e){return "account switch failed: "+e.Message;}
    }

    /// <summary>Rolling write-back after a Pass (the game may have rotated its login token). Logs the label only; never fails the step.</summary>
    void RefreshAccountAfterPass(TaskQueueItem task,Action<OutputLine> onLine)
    {
        try
        {
            var (updated,label)=Accounts.RefreshIfChanged(task.GameAccountId,task.GameId);
            if(updated)onLine(new("runner",$"Refreshed saved account snapshot '{label}'"));
        }
        catch(Exception e) when(e is CompanionException or IOException or UnauthorizedAccessException)
        {
            onLine(new("runner",$"saved account snapshot not refreshed ({(e as CompanionException)?.Code??e.GetType().Name})"));
        }
    }

    // ---- IRunnerCompanionApi in MiniDesk's own account
    public Task<GameAccountList> ListAccountsAsync(string? gameId,CancellationToken token=default)=>Task.Run(()=>Accounts.List(gameId),token);
    public Task<GameAccountInfo> CaptureAccountAsync(string gameId,string label,CancellationToken token=default){Idle();return Task.Run(()=>Accounts.Capture(gameId,label),token);}
    public Task<GameAccountInfo> SwitchAccountAsync(string accountId,CancellationToken token=default){Idle();return Task.Run(()=>Accounts.Switch(accountId),token);}
    public Task<GameAccountInfo> RefreshAccountAsync(string accountId,CancellationToken token=default){Idle();return Task.Run(()=>Accounts.Refresh(accountId),token);}
    public Task<GameAccountInfo> RenameAccountAsync(string accountId,string label,CancellationToken token=default){Idle();return Task.Run(()=>Accounts.Rename(accountId,label),token);}
    public Task DeleteAccountAsync(string accountId,CancellationToken token=default){Idle();return Task.Run(()=>Accounts.Delete(accountId),token);}
    void Idle(){if(Volatile.Read(ref running)!=0)throw new CompanionException("queue_running","the queue is running: try again when it has finished");}

    async Task<(TaskStepStatus Status,string Detail,int? Exit)> RunStepAsync(TaskQueueItem task,TaskQueueConfiguration config,string dayDir,string date,Action<OutputLine> onLine)
    {
        string stamp=DateTime.Now.ToString("HHmmss",CultureInfo.InvariantCulture);
        string workingDir=Environment.ExpandEnvironmentVariables(task.WorkingDir);
        if(!Path.IsPathFullyQualified(workingDir))return (TaskStepStatus.Failed,"working folder must be an absolute path",null);
        string executable=Environment.ExpandEnvironmentVariables(task.Executable);
        if(!Path.IsPathFullyQualified(executable))executable=Path.GetFullPath(Path.Combine(workingDir,executable));
        if(!Directory.Exists(workingDir))return (TaskStepStatus.Failed,"working folder not found",null);
        if(!File.Exists(executable))return (TaskStepStatus.Failed,"executable not found",null);
        ProcessStartInfo info;
        try {info=BuildStartInfo(executable,RenderArgs(task.Args,workingDir,date,dayDir,task.Id));}
        catch(ArgumentException e){return (TaskStepStatus.Failed,e.Message,null);}
        info.WorkingDirectory=workingDir;info.UseShellExecute=false;info.CreateNoWindow=true;   // output is captured; GUI tools still show their windows
        info.RedirectStandardOutput=info.RedirectStandardError=true;info.RedirectStandardInput=false;
        info.Environment.TryAdd("PYTHONIOENCODING","utf-8");   // Python-based tools: UTF-8 output unless the user set it
        info.Environment.TryAdd("PYTHONUTF8","1");

        Regex? pattern=task.CompletionMode==TaskCompletionMode.LogPattern?new Regex(task.CompletionPattern,RegexOptions.None,TimeSpan.FromSeconds(1)):null;
        LogTail? tail=pattern!=null&&!string.IsNullOrWhiteSpace(task.CompletionLogPath)?new(ResolveLogPath(workingDir,task.CompletionLogPath)):null;
        int matched=0,closed=0;
        await using var stdout=new FileStream(Path.Combine(dayDir,$"{stamp}-{task.Id}.stdout.log"),FileMode.Append,FileAccess.Write,FileShare.Read);
        await using var stderr=new FileStream(Path.Combine(dayDir,$"{stamp}-{task.Id}.stderr.log"),FileMode.Append,FileAccess.Write,FileShare.Read);
        void Line(string stream,string text)
        {
            if(Volatile.Read(ref closed)!=0)return;   // a child still holding the pipe after the step ended
            text=TaskRunnerProtocol.Cut(text,TaskRunnerProtocol.MaxLogLine);
            onLine(new(stream,text));
            try {if(pattern!=null&&Volatile.Read(ref matched)==0&&pattern.IsMatch(text))Volatile.Write(ref matched,1);}
            catch(RegexMatchTimeoutException){}
        }
        using var process=new Process{StartInfo=info,EnableRaisingEvents=true};
        try {if(!process.Start())return (TaskStepStatus.Failed,"launch failed",null);}
        catch(Exception e) when(e is System.ComponentModel.Win32Exception or InvalidOperationException){return (TaskStepStatus.Failed,"launch failed: "+e.Message,null);}
        Task[] pumps=[PumpAsync(process.StandardOutput.BaseStream,stdout,text=>Line("stdout",text)),PumpAsync(process.StandardError.BaseStream,stderr,text=>Line("stderr",text))];
        try
        {
            var deadline=DateTime.UtcNow.AddMinutes(task.TimeoutMinutes);
            var nextTail=DateTime.MinValue;
            bool exited=false;
            while(true)
            {
                if(tail!=null&&DateTime.UtcNow>=nextTail){nextTail=DateTime.UtcNow+LogPoll;foreach(string text in tail.Poll())Line("file",text);}
                if(!exited&&process.HasExited)
                {
                    exited=true;
                    // Drain the last output; a child that inherited the pipe may keep it open, so wait only briefly.
                    await Task.WhenAny(Task.WhenAll(pumps),Task.Delay(TimeSpan.FromSeconds(2),CancellationToken.None));
                }
                if(Volatile.Read(ref matched)!=0){await TerminateAsync(process,config.KillGraceSeconds);return (TaskStepStatus.Pass,"matched completion pattern",ExitOrNull(process));}
                if(stop){await TerminateAsync(process,config.KillGraceSeconds);return (TaskStepStatus.Cancelled,"stopped by user; process tree terminated",ExitOrNull(process));}
                if(skip){await TerminateAsync(process,config.KillGraceSeconds);return (TaskStepStatus.Skipped,"skipped by user; process tree terminated",ExitOrNull(process));}
                if(exited&&(pattern==null||tail==null))
                {
                    int code=process.ExitCode;
                    if(pattern!=null)return (TaskStepStatus.Failed,$"exited without matching completion pattern (exit code {code})",code);
                    return code==0?(TaskStepStatus.Pass,"",code):(TaskStepStatus.Failed,$"exit code {code}",code);
                }
                // log_pattern with a log file: a launcher may exit while the tool keeps writing, so keep following until the timeout.
                if(DateTime.UtcNow>=deadline){await TerminateAsync(process,config.KillGraceSeconds);return (TaskStepStatus.TimedOut,$"exceeded timeout of {task.TimeoutMinutes:g} min; process tree terminated",ExitOrNull(process));}
                await Task.Delay(PollInterval,CancellationToken.None);
            }
        }
        finally {Volatile.Write(ref closed,1);}   // late lines from a child holding the pipe are dropped
    }

    const int MaxPartialLine=65536;
    /// <summary>Copies raw pipe bytes to the step log and emits each '\n'-terminated line decoded by <see cref="DecodeLine"/>.</summary>
    static Task PumpAsync(Stream source,Stream file,Action<string> onLine)=>Task.Run(async()=>
    {
        var buffer=new byte[8192];
        using var pending=new MemoryStream();
        void Emit()
        {
            var span=pending.GetBuffer().AsSpan(0,(int)pending.Length);
            if(span.Length>0&&span[^1]==(byte)'\r')span=span[..^1];
            onLine(DecodeLine(span));
            pending.SetLength(0);
        }
        try
        {
            int read;
            while((read=await source.ReadAsync(buffer).ConfigureAwait(false))>0)
            {
                try {await file.WriteAsync(buffer.AsMemory(0,read)).ConfigureAwait(false);await file.FlushAsync().ConfigureAwait(false);}
                catch(ObjectDisposedException){}   // step already finished; keep draining so the child never blocks on a full pipe
                int from=0;
                for(int i=0;i<read;i++)if(buffer[i]==(byte)'\n'){pending.Write(buffer,from,i-from);Emit();from=i+1;}
                pending.Write(buffer,from,read-from);
                if(pending.Length>MaxPartialLine)Emit();
            }
            if(pending.Length>0)Emit();
        }
        catch(Exception e) when(e is IOException or ObjectDisposedException or InvalidOperationException){}
    });

    static readonly UTF8Encoding StrictUtf8=new(false,throwOnInvalidBytes:true);
    static readonly Lazy<Encoding> Fallback=new(ResolveFallback);
    static Encoding ResolveFallback()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var ansi=Encoding.GetEncoding(0);   // the system ANSI code page (936 / GBK on Chinese Windows)
            return ansi.CodePage is 65001 or 20127?Encoding.GetEncoding("gb18030"):ansi;
        }
        catch(Exception e) when(e is ArgumentException or NotSupportedException){return new UTF8Encoding(false,false);}
    }
    /// <summary>The ANSI fallback used by <see cref="DecodeLine"/> (exposed for diagnostics and tests).</summary>
    public static Encoding FallbackEncoding=>Fallback.Value;
    /// <summary>Strict UTF-8 first (valid UTF-8 is never misread); otherwise the ANSI code page / GB18030 with replacement.</summary>
    public static string DecodeLine(ReadOnlySpan<byte> bytes)
    {
        try {return StrictUtf8.GetString(bytes);}
        catch(DecoderFallbackException){}
        try {return Fallback.Value.GetString(bytes);}
        catch(DecoderFallbackException){return Encoding.UTF8.GetString(bytes);}
    }
    static int? ExitOrNull(Process p){try {return p.HasExited?p.ExitCode:null;}catch(InvalidOperationException){return null;}}

    /// <summary>Graceful close request to the root window, then Kill(entireProcessTree:true) after the grace period.</summary>
    static async Task TerminateAsync(Process process,int graceSeconds)
    {
        try
        {
            if(process.HasExited)return;
            if(process.CloseMainWindow())
            {
                using var grace=new CancellationTokenSource(TimeSpan.FromSeconds(graceSeconds));
                try {await process.WaitForExitAsync(grace.Token);return;}
                catch(OperationCanceledException){}
            }
            process.Kill(entireProcessTree:true);
            using var wait=new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try {await process.WaitForExitAsync(wait.Token);}catch(OperationCanceledException){}
        }
        catch(Exception e) when(e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException){}
    }

    /// <summary>Closes the named games in this logon session only (other sessions' processes are never touched).</summary>
    public static string StopGames(IEnumerable<string> names,int graceSeconds)
    {
        int session;using(var self=Process.GetCurrentProcess())session=self.SessionId;
        Process[] Find(string name)=>Process.GetProcessesByName(Path.GetFileNameWithoutExtension(name)).Where(p=>{try{return p.SessionId==session;}catch(InvalidOperationException){return false;}}).ToArray();
        var found=names.Where(n=>{var p=Find(n);foreach(var x in p)x.Dispose();return p.Length>0;}).ToArray();
        if(found.Length==0)return "no game process running";
        foreach(string name in found)foreach(var p in Find(name))using(p){try{p.CloseMainWindow();}catch(InvalidOperationException){}}
        var deadline=DateTime.UtcNow.AddSeconds(graceSeconds);
        while(DateTime.UtcNow<deadline&&found.Any(n=>{var p=Find(n);foreach(var x in p)x.Dispose();return p.Length>0;}))Thread.Sleep(1000);
        var forced=new List<string>();
        foreach(string name in found)foreach(var p in Find(name))using(p){try{p.Kill(true);forced.Add(name);}catch(Exception e) when(e is InvalidOperationException or System.ComponentModel.Win32Exception){}}
        return $"closed [{string.Join(", ",found)}]"+(forced.Count>0?$"; force-terminated [{string.Join(", ",forced.Distinct())}]":"");
    }

    /// <summary>Same launchers as the companion runner; never a shell command line.</summary>
    public static ProcessStartInfo BuildStartInfo(string executable,IEnumerable<string> args)
    {
        string ext=Path.GetExtension(executable).ToLowerInvariant();
        var info=ext switch
        {
            ".exe"=>new ProcessStartInfo(executable),
            ".bat" or ".cmd"=>new ProcessStartInfo("cmd.exe"){ArgumentList={"/c",executable}},
            ".ps1"=>new ProcessStartInfo("powershell.exe"){ArgumentList={"-NoProfile","-ExecutionPolicy","Bypass","-File",executable}},
            ".py"=>new ProcessStartInfo("python.exe"){ArgumentList={executable}},
            _=>throw new ArgumentException($"unsupported executable type '{ext}'; use .exe, .bat, .cmd, .ps1 or .py")
        };
        foreach(string a in args)info.ArgumentList.Add(a);
        return info;
    }
    /// <summary>{working_dir} {date} {log_dir} {step_id}; {{ and }} are literal braces (Python str.format semantics).</summary>
    public static List<string> RenderArgs(IEnumerable<string> args,string workingDir,string date,string logDir,string stepId)
    {
        var values=new Dictionary<string,string>{["working_dir"]=workingDir,["date"]=date,["log_dir"]=logDir,["step_id"]=stepId};
        return args.Select(a=>Regex.Replace(a,@"\{\{|\}\}|\{([^{}]*)\}",m=>m.Value=="{{"?"{":m.Value=="}}"?"}":
            values.TryGetValue(m.Groups[1].Value,out var v)?v:throw new ArgumentException($"unknown placeholder {m.Value}"))).ToList();
    }
    static string ResolveLogPath(string workingDir,string path){path=Environment.ExpandEnvironmentVariables(path);return Path.IsPathFullyQualified(path)?path:Path.GetFullPath(Path.Combine(workingDir,path));}

    /// <summary>Lines appended after the step started (start offset = size then, 0 if missing; restarts at 0 when the file shrinks).</summary>
    public sealed class LogTail
    {
        readonly string path;long offset;byte[] partial=[];
        public LogTail(string path){this.path=path;try{offset=new FileInfo(path).Exists?new FileInfo(path).Length:0;}catch(IOException){offset=0;}}
        public List<string> Poll()
        {
            var lines=new List<string>();
            try
            {
                var file=new FileInfo(path);if(!file.Exists)return lines;
                long size=file.Length;
                if(size<offset){offset=0;partial=[];}
                if(size==offset)return lines;
                using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                stream.Seek(offset,SeekOrigin.Begin);
                var chunk=new byte[(int)Math.Min(size-offset,4*1024*1024)];
                int read=stream.ReadAtLeast(chunk,chunk.Length,false);
                offset+=read;
                byte[] data=[..partial,..chunk.AsSpan(0,read)];
                int from=0;
                for(int i=0;i<data.Length;i++)if(data[i]==(byte)'\n'){lines.Add(TaskRunnerProtocol.Cut(DecodeLine(data.AsSpan(from,i-from)).TrimEnd('\r'),TaskRunnerProtocol.MaxLogLine));from=i+1;}
                partial=data[from..];if(partial.Length>65536)partial=partial[^65536..];
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException){}
            return lines;
        }
    }
}
