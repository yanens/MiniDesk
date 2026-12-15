using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MiniDesk.Core.Connections;
using MiniDesk.Core.Diagnostics;
using MiniDesk.Core.Tasks;
using Xunit;
namespace MiniDesk.Core.Tests;

public class TaskQueueTests
{
    static string Temp()=>Path.Combine(Path.GetTempPath(),"MiniDesk.Tests",Guid.NewGuid().ToString("N"));
    static TaskQueueItem Valid(string id="genshin")=>TaskTemplates.Create(TaskTemplates.BetterGi) with {Id=id,WorkingDir=@"C:\Tools\BetterGI"};

    [Fact] public async Task MissingFileYieldsEmptyManualQueueWithSafeDefaults()
    {
        var store=new TaskQueueStore(Temp());var config=await store.LoadAsync();
        Assert.Null(store.LoadError);Assert.Empty(config.Tasks);
        Assert.Equal((TaskExecutionMode.Runner,"127.0.0.1",28766,(string?)null),(config.ExecutionMode,config.Runner.Host,config.Runner.Port,config.Runner.EncryptedToken));
        Assert.True(config.SkipCompletedToday);Assert.False(config.StopOnFailure);Assert.True(config.AutoViewOnly);Assert.Equal(20,config.KillGraceSeconds);
        Assert.Equal("",config.CompletedDate);Assert.Empty(config.CompletedTaskIds);
        TaskQueueStore.Validate(config);   // an empty queue is valid
    }
    [Fact] public async Task AtomicRoundTripPreservesFieldsUsesWireNamesAndLeavesNoTemporaryFiles()
    {
        string directory=Temp();var store=new TaskQueueStore(directory);
        var item=Valid() with {Args=["--startOneDragon","{log_dir}\\{step_id}-{date}.log"],CompletionMode=TaskCompletionMode.LogPattern,CompletionPattern=@"done\s+\d+",CompletionLogPath=@"log\bgi.log",GameAccountId="main@cn",TimeoutMinutes=45.5};
        var config=new TaskQueueConfiguration{ExecutionMode=TaskExecutionMode.Local,TargetConnectionId="bot",StopOnFailure=true,KillGraceSeconds=5,CompletedDate="2026-12-13",CompletedTaskIds=["genshin"],
            Runner=new(){Host="::1",Port=30000,EncryptedToken=Convert.ToBase64String([1,2,3])},Tasks=[item,TaskTemplates.Create(TaskTemplates.Custom) with {Id="script",WorkingDir=@"D:\s",Executable="run.ps1"}]};
        await store.SaveAsync(config);
        var loaded=await store.LoadAsync();
        Assert.Null(store.LoadError);Assert.Empty(Directory.GetFiles(directory,"*.tmp"));
        Assert.Equal(item.Args,loaded.Tasks[0].Args);Assert.Equal(item with {Args=loaded.Tasks[0].Args,GameProcessNames=loaded.Tasks[0].GameProcessNames},loaded.Tasks[0]);
        Assert.Equal(config.Runner,loaded.Runner);Assert.Equal(TaskExecutionMode.Local,loaded.ExecutionMode);Assert.Equal(["genshin"],loaded.CompletedTaskIds);
        string json=await File.ReadAllTextAsync(store.FilePath);
        Assert.Contains("\"schemaVersion\": 1",json);Assert.Contains("\"executionMode\": \"local\"",json);Assert.Contains("\"completionMode\": \"log_pattern\"",json);Assert.Contains("\"completionMode\": \"process_exit\"",json);
        Assert.Contains("\"encryptedToken\"",json);Assert.DoesNotContain("\"token\"",json,StringComparison.OrdinalIgnoreCase);
    }
    /// <summary>Phase 6C: a tasks.json written by 6B (configPath set, no logPaneHeight) loads without a corrupt backup and keeps configPath on save.</summary>
    [Fact] public async Task Phase6BFileWithConfigPathAndNoLogPaneHeightLoadsAndSavesCleanly()
    {
        string directory=Temp();Directory.CreateDirectory(directory);var store=new TaskQueueStore(directory);
        const string old="""
            {
              "schemaVersion": 1,
              "executionMode": "runner",
              "targetConnectionId": "",
              "runner": { "host": "127.0.0.1", "port": 28766 },
              "skipCompletedToday": true,
              "stopOnFailure": false,
              "autoViewOnly": true,
              "killGraceSeconds": 20,
              "completedDate": "",
              "completedTaskIds": [],
              "tasks": [
                { "id": "genshin", "name": "原神 (BetterGI)", "enabled": true, "toolType": "bettergi", "gameId": "genshin_cn", "workingDir": "D:\\Tools\\BetterGI",
                  "executable": "BetterGI.exe", "args": ["startOneDragon"], "completionMode": "process_exit", "timeoutMinutes": 90, "stopGameAfterRun": true,
                  "gameProcessNames": ["YuanShen.exe"], "cooldownSeconds": 30, "configPath": "User/config.json", "gameAccountId": "0a1b2c3d" },
                { "id": "genshin-2", "name": "原神 (BetterGI) 2", "enabled": true, "toolType": "bettergi", "gameId": "genshin_cn", "workingDir": "D:\\Tools\\BetterGI",
                  "executable": "BetterGI.exe", "args": ["startOneDragon"], "completionMode": "process_exit", "timeoutMinutes": 90, "stopGameAfterRun": true,
                  "gameProcessNames": ["YuanShen.exe"], "cooldownSeconds": 30, "configPath": "User/config.json", "gameAccountId": "" }
              ]
            }
            """;
        await File.WriteAllTextAsync(store.FilePath,old);
        var config=await store.LoadAsync();
        Assert.Null(store.LoadError);Assert.Null(store.CorruptBackup);
        Assert.Equal(TaskQueueStore.DefaultLogPaneHeight,config.LogPaneHeight);
        Assert.Equal(200,TaskQueueStore.DefaultLogPaneHeight);
        Assert.All(config.Tasks,t=>Assert.Equal(TaskCompletionMode.ProcessExit,t.CompletionMode));   // saved BetterGI tasks keep their own completion; the new template never rewrites them
        Assert.Equal(["User/config.json","User/config.json"],config.Tasks.Select(t=>t.ConfigPath));
        Assert.Equal("0a1b2c3d",config.Tasks[0].GameAccountId);
        config.LogPaneHeight=240;
        await store.SaveAsync(config);
        var again=await store.LoadAsync();
        Assert.Null(store.LoadError);Assert.Equal(240,again.LogPaneHeight);Assert.Equal("User/config.json",again.Tasks[0].ConfigPath);
        string json=await File.ReadAllTextAsync(store.FilePath);
        Assert.Contains("\"logPaneHeight\": 240",json);Assert.Contains("\"configPath\": \"User/config.json\"",json);
        Assert.Empty(Directory.GetFiles(directory,"*.bak"));
    }
    [Fact] public void LogPaneHeightMustStayWithinTheSplitterRange()
    {
        foreach(double ok in new[]{72d,160,480})TaskQueueStore.Validate(new TaskQueueConfiguration{LogPaneHeight=ok});
        foreach(double bad in new[]{71.9,480.1,0,-5,double.NaN,double.PositiveInfinity})
            Assert.Throws<InvalidDataException>(()=>TaskQueueStore.Validate(new TaskQueueConfiguration{LogPaneHeight=bad}));
    }
    /// <summary>Phase 6C: the editor's "unsaved changes" check ignores whitespace, id/process casing and empty list entries.</summary>
    [Fact] public void SameTaskIgnoresFormattingButNotRealEdits()
    {
        var saved=Valid() with {GameAccountId="0a1b2c3d",ConfigPath="User/config.json"};
        var loose=saved with {Name=" "+saved.Name+" ",WorkingDir=saved.WorkingDir+" ",GameAccountId="0A1B2C3D ",Args=["",..saved.Args.Select(a=>" "+a)," "],GameProcessNames=["yuanshen.exe","YuanShen.exe",""]};
        Assert.True(TaskQueueStore.SameTask(saved,loose));
        Assert.True(TaskQueueStore.SameTask(saved,saved.Copy()));
        Assert.False(TaskQueueStore.SameTask(saved,saved with {GameAccountId=""}));
        Assert.False(TaskQueueStore.SameTask(saved,saved with {TimeoutMinutes=91}));
        Assert.False(TaskQueueStore.SameTask(saved,saved with {Args=["other"]}));
        Assert.Equal(saved,TaskQueueStore.Comparable(saved) with {Name=saved.Name,Args=saved.Args,GameProcessNames=saved.GameProcessNames,GameAccountId=saved.GameAccountId});
    }
    [Fact] public async Task CorruptOrUnsupportedFileIsKeptAndBackedUp()
    {
        foreach(string text in new[]{"{ not json","{\"schemaVersion\":2,\"tasks\":[]}","{\"schemaVersion\":1,\"executionMode\":7}","{\"schemaVersion\":1,\"runner\":{\"host\":\"10.0.0.5\"}}"})
        {
            string directory=Temp();Directory.CreateDirectory(directory);var store=new TaskQueueStore(directory);
            await File.WriteAllTextAsync(store.FilePath,text);
            var config=await store.LoadAsync();
            Assert.NotNull(store.LoadError);Assert.Empty(config.Tasks);
            Assert.NotNull(store.CorruptBackup);Assert.Equal(text,await File.ReadAllTextAsync(store.CorruptBackup!));Assert.Equal(text,await File.ReadAllTextAsync(store.FilePath));
            Assert.Matches(@"tasks\.json\.corrupt-\d{8}-\d{6}-[0-9a-f]{32}\.bak$",store.CorruptBackup);
        }
    }
    [Fact] public void ValidationMirrorsTheOrchestrator()
    {
        TaskQueueStore.ValidateItem(Valid());
        var bad=new (string Why,TaskQueueItem Item)[]
        {
            ("id",Valid("Genshin")),("id",Valid("-x")),("id",Valid(new string('a',33))),
            ("name",Valid() with {Name=""}),("name",Valid() with {Name=new string('n',81)}),
            ("tool",Valid() with {ToolType="cheat"}),("game",Valid() with {GameId="wuwa"}),
            ("working dir",Valid() with {WorkingDir=" "}),("executable",Valid() with {Executable=""}),
            ("placeholder",Valid() with {Args=["{user}"]}),("braces",Valid() with {Args=["{oops"]}),
            ("pattern",Valid() with {CompletionMode=TaskCompletionMode.LogPattern,CompletionPattern=""}),
            ("regex",Valid() with {CompletionMode=TaskCompletionMode.LogPattern,CompletionPattern="(unclosed"}),
            ("timeout",Valid() with {TimeoutMinutes=0}),("timeout",Valid() with {TimeoutMinutes=1441}),("timeout",Valid() with {TimeoutMinutes=double.NaN}),
            ("process",Valid() with {GameProcessNames=["StarRail"]}),("process",Valid() with {GameProcessNames=[@"C:\x\a.exe"]}),
            ("stop game",Valid() with {GameProcessNames=[]}),
            ("cooldown",Valid() with {CooldownSeconds=-1}),("cooldown",Valid() with {CooldownSeconds=3601}),
            ("account",Valid() with {GameAccountId="bad id!"}),
        };
        foreach(var (why,item) in bad)Assert.True(Throws(()=>TaskQueueStore.ValidateItem(item)),why);
        TaskQueueStore.ValidateItem(Valid() with {Args=["{{literal}}","{working_dir}\\x","--date={date}"]});
        TaskQueueStore.ValidateItem(Valid() with {StopGameAfterRun=false,GameProcessNames=[]});
        var config=new TaskQueueConfiguration{Tasks=[Valid(),Valid()]};
        Assert.True(Throws(()=>TaskQueueStore.Validate(config)),"duplicate ids");
        config=new(){Tasks=Enumerable.Range(0,21).Select(i=>Valid($"t{i}")).ToList()};
        Assert.True(Throws(()=>TaskQueueStore.Validate(config)),"21 tasks");
        foreach(var mutate in new Action<TaskQueueConfiguration>[]{c=>c.KillGraceSeconds=301,c=>c.CompletedDate="13/12/2026",c=>c.Runner.Port=0,c=>c.Runner.Host="192.168.1.2",c=>c.Runner.Host="0.0.0.0",c=>c.Runner.EncryptedToken="not base64!"})
        {var c=new TaskQueueConfiguration();mutate(c);Assert.True(Throws(()=>TaskQueueStore.Validate(c)));}
        foreach(string host in new[]{"127.0.0.1","::1","localhost"})TaskQueueStore.ValidateRunnerHost(host);
    }
    static bool Throws(Action action){try{action();return false;}catch(InvalidDataException){return true;}}

    [Fact] public void TemplatesMatchTheSpecificationAndGetUniqueIds()
    {
        // Verified (read-only) against the installed tools and OK-Manager's queue definitions (hotfix 6A).
        var expected=new (string Tool,string Game,string Exe,string[] Args,string[] Processes,string Config,double Timeout,int Cooldown,bool Stop)[]
        {
            (TaskTemplates.BetterGi,"genshin_cn","BetterGI.exe",["startOneDragon"],["YuanShen.exe"],"User/config.json",90,30,true),
            (TaskTemplates.March7th,"hsr_cn","March7th Assistant.exe",["main","--non-interactive","--after-finish","Exit"],["StarRail.exe"],"userdata/config.yaml",90,30,true),
            (TaskTemplates.ZzzOneDragon,"zzz_os","OneDragon-RuntimeLauncher.exe",["--onedragon","--close-game"],["ZenlessZoneZero.exe"],"config/01/one_dragon/_group.yml",90,30,true),
            (TaskTemplates.MaaPetit,"petit_cn","MaaPetit.exe",["--autostart","--quit-after-run"],["PetitPlanet.exe"],"config/mxu-MaaPetit.json",90,30,true),
            (TaskTemplates.Custom,"","",[],[],"",60,10,false),
        };
        foreach(var e in expected)
        {
            var t=TaskTemplates.Create(e.Tool);
            var mode=e.Tool==TaskTemplates.BetterGi?TaskCompletionMode.LogPattern:TaskCompletionMode.ProcessExit;
            Assert.Equal((e.Tool,e.Game,e.Exe,e.Config,e.Timeout,e.Cooldown,e.Stop,mode),(t.ToolType,t.GameId,t.Executable,t.ConfigPath,t.TimeoutMinutes,t.CooldownSeconds,t.StopGameAfterRun,t.CompletionMode));
            Assert.Equal((e.Tool==TaskTemplates.BetterGi?"一条龙和配置组任务结束":"",""),(t.CompletionPattern,t.CompletionLogPath));
            Assert.Equal(e.Args,t.Args);Assert.Equal("",t.WorkingDir);
            Assert.Equal(e.Processes,t.GameProcessNames);Assert.Equal(TaskTemplates.DefaultName(e.Tool),t.Name);
            if(e.Exe.Length>0)TaskQueueStore.ValidateItem(t with {WorkingDir=@"C:\Tools"});
        }
        Assert.Equal("原神 (BetterGI)",TaskTemplates.Create(TaskTemplates.BetterGi).Name);
        Assert.Equal("Localized",TaskTemplates.Create(TaskTemplates.Custom,null,"Localized").Name);
        Assert.Equal("genshin-3",TaskTemplates.Create(TaskTemplates.BetterGi,["genshin","genshin-2"]).Id);
        Assert.Throws<ArgumentOutOfRangeException>(()=>TaskTemplates.Create("nope"));
    }
    [Fact] public void ApplyDefaultsRefreshesLaunchSettingsAndKeepsTheUsersOwn()
    {
        var old=TaskTemplates.Create(TaskTemplates.BetterGi) with
        {
            Id="genshin",Name="My Genshin",Enabled=false,WorkingDir=@"D:\Application\Game\BetterGI",Args=[],TimeoutMinutes=45,CooldownSeconds=5,
            GameAccountId="main",CompletionMode=TaskCompletionMode.LogPattern,CompletionPattern="x",GameProcessNames=["Other.exe"],StopGameAfterRun=false
        };
        var updated=TaskTemplates.ApplyDefaults(old);
        Assert.Equal(["startOneDragon"],updated.Args);Assert.Equal(["YuanShen.exe"],updated.GameProcessNames);
        Assert.Equal((TaskCompletionMode.LogPattern,TaskTemplates.BetterGiDonePattern,"",true,"BetterGI.exe"),(updated.CompletionMode,updated.CompletionPattern,updated.CompletionLogPath,updated.StopGameAfterRun,updated.Executable));
        Assert.Equal(("genshin","My Genshin",false,@"D:\Application\Game\BetterGI",45d,5,"main"),(updated.Id,updated.Name,updated.Enabled,updated.WorkingDir,updated.TimeoutMinutes,updated.CooldownSeconds,updated.GameAccountId));
        Assert.Empty(old.Args);   // the original is not modified
        TaskQueueStore.ValidateItem(updated);
        var custom=TaskTemplates.Create(TaskTemplates.Custom) with {Executable="run.ps1",Args=["a"]};
        Assert.Equal(custom,TaskTemplates.ApplyDefaults(custom) with {Args=custom.Args,GameProcessNames=custom.GameProcessNames});
        Assert.Equal(["a"],TaskTemplates.ApplyDefaults(custom).Args);
    }
    [Fact] public void DailyCompletionIsPerLocalDateAndOnlyManual()
    {
        var config=new TaskQueueConfiguration{Tasks=[Valid("a"),Valid("b"),Valid("c") with {Enabled=false}]};
        Assert.Equal(["a","b"],TaskQueueStore.Runnable(config,"2026-12-13").Select(t=>t.Id));
        TaskQueueStore.MarkCompleted(config,"a","2026-12-13");TaskQueueStore.MarkCompleted(config,"a","2026-12-13");
        Assert.Equal(["a"],config.CompletedTaskIds);Assert.True(TaskQueueStore.IsCompletedToday(config,"a","2026-12-13"));
        Assert.Equal(["b"],TaskQueueStore.Runnable(config,"2026-12-13").Select(t=>t.Id));
        Assert.False(TaskQueueStore.IsCompletedToday(config,"a","2026-12-14"));Assert.Equal(["a","b"],TaskQueueStore.Runnable(config,"2026-12-14").Select(t=>t.Id));
        config.SkipCompletedToday=false;Assert.Equal(["a","b"],TaskQueueStore.Runnable(config,"2026-12-13").Select(t=>t.Id));
        TaskQueueStore.MarkCompleted(config,"b","2026-12-14");Assert.Equal("2026-12-14",config.CompletedDate);Assert.Equal(["b"],config.CompletedTaskIds);
        TaskQueueStore.ResetToday(config);Assert.Equal("",config.CompletedDate);Assert.Empty(config.CompletedTaskIds);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}$",TaskQueueStore.Today(new DateTime(2026,1,2,23,59,0)));Assert.Equal("2026-01-02",TaskQueueStore.Today(new DateTime(2026,1,2,23,59,0)));
    }

    [Fact] public void TokenHashMatchesPythonOrchestratorVectorAndRules()
    {
        // Same vector as tools/daily-orchestrator tests (hashlib.sha256(b"minidesk-test-token-0001").hexdigest()).
        Assert.Equal("4f223cfa5407b13f8614f35468403f2d6497d3cef2c9945087358edea9bdaea2",TaskRunnerProtocol.TokenHash("minidesk-test-token-0001"));
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("ünï-token-xxxxxxxx"))),TaskRunnerProtocol.TokenHash("ünï-token-xxxxxxxx"));
        Assert.True(TaskRunnerProtocol.IsValidToken(new string('x',16)));
        foreach(string bad in new[]{"short",new string('x',257),"tab\there-token-xx","ünïcode-token-xxxx"})Assert.False(TaskRunnerProtocol.IsValidToken(bad));
        Assert.Matches(@"^[A-Za-z0-9_-]{1,64}$",TaskRunnerProtocol.NewRunId());
    }
    [Fact] public void StartQueueUsesTheOrchestratorConfigFormat()
    {
        var item=Valid() with {Args=["-a","{date}"],CompletionMode=TaskCompletionMode.LogPattern,CompletionPattern="DONE",CompletionLogPath="x.log",GameAccountId="acc"};
        var config=new TaskQueueConfiguration{KillGraceSeconds=7,StopOnFailure=true,Tasks=[item]};
        byte[] line=TaskRunnerProtocol.StartQueue("run-1",config,[item]);
        Assert.Equal((byte)'\n',line[^1]);Assert.DoesNotContain((byte)'\n',line[..^1]);
        var root=JsonNode.Parse(line)!;
        Assert.Equal(("start_queue","run-1"),((string)root["type"]!,(string)root["runId"]!));
        var c=root["config"]!;
        Assert.Equal((1,7,true),((int)c["schemaVersion"]!,(int)c["kill_grace_seconds"]!,(bool)c["stop_on_failure"]!));
        Assert.Null(c["log_dir"]);
        var s=c["steps"]![0]!;
        Assert.Equal(["id","name","enabled","working_dir","executable","args","timeout_minutes","game_process_names","stop_game_after_run","cooldown_seconds","completion_mode","completion_pattern","completion_log_path","tool_type","game_id","config_path","game_account_id"],s.AsObject().Select(p=>p.Key));
        Assert.Equal(("genshin","log_pattern","DONE","bettergi","acc"),((string)s["id"]!,(string)s["completion_mode"]!,(string)s["completion_pattern"]!,(string)s["tool_type"]!,(string)s["game_account_id"]!));
        var auth=JsonNode.Parse(TaskRunnerProtocol.Auth(new string('a',64)))!;
        Assert.Equal(("auth",1),((string)auth["type"]!,(int)auth["version"]!));
        Assert.Null(TaskRunnerProtocol.RunnerPathProblem(item));Assert.NotNull(TaskRunnerProtocol.RunnerPathProblem(item with {WorkingDir="relative"}));
        Assert.Null(TaskRunnerProtocol.RunnerPathProblem(item with {WorkingDir=@"%USERPROFILE%\Tools"}));
    }
    [Fact] public void RunnerEventsAreParsedAndBounded()
    {
        var log=TaskRunnerProtocol.ToEvent(TaskRunnerProtocol.Parse(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new{type="step_log",runId="r",stepId="a",stream="stdout",line=new string('x',5000)}))))!;
        Assert.Equal((TaskRunEvent.StepLog,"a",2048),(log.Type,log.StepId,log.Line!.Length));
        var done=TaskRunnerProtocol.ToEvent(TaskRunnerProtocol.Parse("{\"type\":\"step_finished\",\"runId\":\"r\",\"stepId\":\"a\",\"status\":\"TIMED_OUT\",\"exitCode\":3,\"durationSeconds\":1.5}"u8))!;
        Assert.Equal((TaskStepStatus.TimedOut,3,1.5),(done.Status,done.ExitCode,done.DurationSeconds));
        Assert.Equal(TaskStepStatus.Failed,TaskRunnerProtocol.ToEvent(TaskRunnerProtocol.Parse("{\"type\":\"step_finished\",\"status\":\"WEIRD\"}"u8))!.Status);
        Assert.Null(TaskRunnerProtocol.ToEvent(TaskRunnerProtocol.Parse("{\"type\":\"pong\"}"u8)));
        Assert.Throws<InvalidDataException>(()=>TaskRunnerProtocol.Parse("[1]"u8));
        Assert.Throws<InvalidDataException>(()=>TaskRunnerProtocol.Parse(new byte[TaskRunnerProtocol.MaxLineBytes+1]));
        foreach(var status in Enum.GetValues<TaskStepStatus>().Where(s=>s is not (TaskStepStatus.Pending or TaskStepStatus.Running)))Assert.Equal(status,TaskRunEvent.ParseStatus(TaskRunEvent.Wire(status)));
    }
    [Fact] public void DynamicTaskLocaleKeysExistAndMainWindowIsTopBarPlusTaskQueue()
    {
        var text=new MiniDesk.Core.Localization.Text();
        var keys=TaskTemplates.ToolTypes.SelectMany(t=>new[]{"TaskTool_"+t,"TaskTemplate_"+t})
            .Concat(TaskTemplates.GameIds.Select(g=>"TaskGame_"+(g.Length==0?"none":g)))
            .Concat(Enum.GetNames<TaskStepStatus>().Select(n=>"TaskStatus_"+n))
            .Concat(new[]{"PASS","FAILED","SKIPPED","CANCELLED","UNKNOWN"}.Select(o=>"TaskOverall_"+o));
        foreach(string language in new[]{"zh-CN","ja-JP","en-US"})foreach(string key in keys)Assert.True(text.Catalog(language).ContainsKey(key),$"Missing {language}/{key}");
        var directory=new DirectoryInfo(AppContext.BaseDirectory);
        while(directory!=null&&!File.Exists(Path.Combine(directory.FullName,"MiniDesk.sln")))directory=directory.Parent;
        string app=Path.Combine(directory!.FullName,"src","MiniDesk.App");
        string xaml=File.ReadAllText(Path.Combine(app,"MainWindow.xaml"));
        // Phase 6D: no sidebar or pages; a 48 px top bar above the task queue.
        foreach(string gone in new[]{"Sidebar","NavigationToggle","ListBoxItem","DesktopView","ConnectionsView","LogsView","SettingsView"})Assert.DoesNotContain(gone,xaml);
        Assert.Contains("<views:TasksView x:Name=\"TasksPage\" Margin=\"14,12,14,12\"/>",xaml);
        Assert.Matches(@"<Border x:Name=""TopBar"" DockPanel.Dock=""Top"" Height=""48"" Background=""\{DynamicResource NavigationBrush\}""",xaml);
        Assert.Contains("MinWidth=\"800\"",xaml);
        foreach(string name in new[]{"ConnectionPillButton","ConnectionSelectorButton","EditConnectionButton","MoreConnectionButton","NewConnectionButton","StartQueueButton","SkipButton","StopButton","SettingsButton","DisconnectMenuItem","DuplicateMenuItem","SetDefaultMenuItem","DeleteMenuItem"})
            Assert.Contains($"x:Name=\"{name}\"",xaml);
        foreach(string view in new[]{"DesktopView","ConnectionsView","LogsView","SettingsView"})Assert.False(File.Exists(Path.Combine(app,"Views",view+".xaml")),view+" should be deleted");
        Assert.DoesNotContain("ReturnButton",File.ReadAllText(Path.Combine(app,"Views","DesktopWindow.xaml")));
        // Tray: Settings opens the General tab, Logs the Logs & Diagnostics tab.
        Assert.Contains("()=>OpenSettings(SettingsWindow.GeneralTabIndex),()=>OpenSettings(SettingsWindow.LogsTabIndex),RequestExit",File.ReadAllText(Path.Combine(app,"MainWindow.xaml.cs")));
        Assert.Contains("GeneralTabIndex=0,LogsTabIndex=1,AboutTabIndex=2",File.ReadAllText(Path.Combine(app,"Views","SettingsWindow.xaml.cs")));
    }
    [Fact] public void DiagnosticsRedactRunnerTokenCiphertextAndHashes()
    {
        var redactor=new DiagnosticRedactor();
        string hash=TaskRunnerProtocol.TokenHash("minidesk-test-token-0001");
        var node=JsonNode.Parse($"{{\"runner\":{{\"host\":\"127.0.0.1\",\"encryptedToken\":\"QUJD\"}},\"encryptedRunnerToken\":\"QUJD\",\"tokenHash\":\"{hash}\",\"tasks\":3}}")!;
        string json=redactor.Sanitize(node)!.ToJsonString();
        Assert.DoesNotContain("QUJD",json);Assert.DoesNotContain(hash,json);Assert.Contains("\"tasks\":3",json);Assert.Contains("127.0.0.1",json);
        string text=redactor.Redact($"tokenHash={hash} encryptedRunnerToken: QUJDREVG tokenHash: \"abc\"");
        Assert.DoesNotContain(hash,text);Assert.DoesNotContain("QUJDREVG",text);Assert.DoesNotContain("abc",text);
    }

    // ---- several accounts of one game: one task per account, run in order, tracked per task id
    [Fact] public void DuplicateKeepsLaunchSettingsAndNumbersIdAndName()
    {
        var first=Valid() with {Name="原神 (BetterGI)",GameAccountId="0a1b2c3d",Args=["startOneDragon"],GameProcessNames=["YuanShen.exe"],TimeoutMinutes=75,CooldownSeconds=45,ConfigPath="User/OneDragon/大号.json"};
        var second=TaskTemplates.Duplicate(first,[first]);
        Assert.Equal(("genshin-2","原神 (BetterGI) 2",""),(second.Id,second.Name,second.GameAccountId));
        Assert.Equal((first.WorkingDir,first.Executable,first.ToolType,first.GameId,first.TimeoutMinutes,first.CooldownSeconds,first.ConfigPath,first.StopGameAfterRun),
            (second.WorkingDir,second.Executable,second.ToolType,second.GameId,second.TimeoutMinutes,second.CooldownSeconds,second.ConfigPath,second.StopGameAfterRun));
        Assert.Equal(first.Args,second.Args);Assert.Equal(first.GameProcessNames,second.GameProcessNames);
        Assert.NotSame(first.Args,second.Args);
        var third=TaskTemplates.Duplicate(second,[first,second]);
        Assert.Equal(("genshin-3","原神 (BetterGI) 3"),(third.Id,third.Name));   // never genshin-2-2 / "… 2 2"
        Assert.Equal("genshin-4",TaskTemplates.Duplicate(first,[first,second,third]).Id);
        Assert.Equal("0a1b2c3d",first.GameAccountId);
    }
    [Fact] public void UniqueNameStaysWithinTheLimit()
    {
        Assert.Equal("BetterGI",TaskTemplates.UniqueName("BetterGI",["Other"]));
        Assert.Equal("BetterGI 2",TaskTemplates.UniqueName("BetterGI",["bettergi"]));
        Assert.Equal("BetterGI 3",TaskTemplates.UniqueName("BetterGI 2",["BetterGI","BetterGI 2"]));
        string longName=new('名',80);
        string next=TaskTemplates.UniqueName(longName,[longName]);
        Assert.True(next.Length<=80);Assert.EndsWith(" 2",next);
        TaskQueueStore.ValidateItem(Valid() with {Name=next});
    }
    [Fact] public void SameGameTasksRunInOrderAndCompleteIndependently()
    {
        var main=Valid() with {Name="原神 大号",GameId="genshin_cn",GameAccountId="0a1b2c3d"};
        var alt=TaskTemplates.Duplicate(main,[main]) with {GameAccountId="0a1b2c3e"};
        var hsr=TaskTemplates.Create(TaskTemplates.March7th,[main.Id,alt.Id]) with {WorkingDir=@"C:\Tools\M7A"};
        var config=new TaskQueueConfiguration{Tasks=[main,alt,hsr]};
        TaskQueueStore.Validate(config);
        Assert.Equal(["genshin","genshin-2","hsr"],TaskQueueStore.Runnable(config,"2026-12-13").Select(t=>t.Id));
        TaskQueueStore.MarkCompleted(config,"genshin","2026-12-13");
        Assert.True(TaskQueueStore.IsCompletedToday(config,"genshin","2026-12-13"));
        Assert.False(TaskQueueStore.IsCompletedToday(config,"genshin-2","2026-12-13"));
        Assert.Equal(["genshin-2","hsr"],TaskQueueStore.Runnable(config,"2026-12-13").Select(t=>t.Id));
        TaskQueueStore.MarkCompleted(config,"genshin-2","2026-12-13");
        Assert.Equal(["hsr"],TaskQueueStore.Runnable(config,"2026-12-13").Select(t=>t.Id));
        Assert.Equal(["genshin","genshin-2","hsr"],TaskQueueStore.Runnable(config,"2026-12-14").Select(t=>t.Id));
        var json=TaskQueueStore.Deserialize(JsonSerializer.Serialize(config,ConnectionStore.Json));
        Assert.Equal(["0a1b2c3d","0a1b2c3e",""],json.Tasks.Select(t=>t.GameAccountId));
        Assert.Throws<InvalidDataException>(()=>TaskQueueStore.Validate(new TaskQueueConfiguration{Tasks=[main,main with {Name="dup"}]}));
    }
}
