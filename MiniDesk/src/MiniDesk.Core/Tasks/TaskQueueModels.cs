using System.Text.Json;
using System.Text.Json.Serialization;
namespace MiniDesk.Core.Tasks;

/// <summary>runner: the companion orchestrator (--serve) inside the target account; local: MiniDesk's own account.</summary>
[JsonConverter(typeof(TaskExecutionModeConverter))]
public enum TaskExecutionMode{Runner,Local}
[JsonConverter(typeof(TaskCompletionModeConverter))]
public enum TaskCompletionMode{ProcessExit,LogPattern}
public enum TaskStepStatus{Pending,Running,Pass,Failed,TimedOut,Skipped,Cancelled}
/// <summary>"runner" / "local" and "process_exit" / "log_pattern" on disk; integers are rejected.</summary>
public sealed class TaskExecutionModeConverter() : JsonStringEnumConverter<TaskExecutionMode>(JsonNamingPolicy.SnakeCaseLower,false);
public sealed class TaskCompletionModeConverter() : JsonStringEnumConverter<TaskCompletionMode>(JsonNamingPolicy.SnakeCaseLower,false);

/// <summary>Companion runner endpoint. The token is DPAPI CurrentUser ciphertext (Base64, purpose MiniDesk/TaskRunnerToken/v1); never plaintext.</summary>
public sealed record TaskRunnerSettings
{
    public string Host {get;set;}=TaskQueueStore.DefaultRunnerHost;
    public int Port {get;set;}=TaskQueueStore.DefaultRunnerPort;
    public string? EncryptedToken {get;set;}
    [JsonIgnore] public bool HasToken=>!string.IsNullOrEmpty(EncryptedToken);
}

/// <summary>One manually started tool run. No schedule: it runs only from Start queue / Run step.</summary>
public sealed record TaskQueueItem
{
    public string Id {get;set;}="task";
    public string Name {get;set;}="Task";
    public bool Enabled {get;set;}=true;
    public string ToolType {get;set;}=TaskTemplates.Custom;
    public string GameId {get;set;}="";
    public string WorkingDir {get;set;}="";
    public string Executable {get;set;}="";
    public List<string> Args {get;set;}=[];
    public TaskCompletionMode CompletionMode {get;set;}=TaskCompletionMode.ProcessExit;
    public string CompletionPattern {get;set;}="";
    public string CompletionLogPath {get;set;}="";
    public double TimeoutMinutes {get;set;}=90;
    public bool StopGameAfterRun {get;set;}=true;
    public List<string> GameProcessNames {get;set;}=[];
    public int CooldownSeconds {get;set;}=30;
    /// <summary>Optional metadata kept from older versions (no longer edited in MiniDesk); loaded and saved unchanged, not used to run.</summary>
    public string ConfigPath {get;set;}="";
    public string GameAccountId {get;set;}="";
    public TaskQueueItem Copy()=>this with {Args=[..Args],GameProcessNames=[..GameProcessNames]};
}

public sealed record TaskQueueConfiguration
{
    public int SchemaVersion {get;set;}=TaskQueueStore.SchemaVersion;
    public TaskExecutionMode ExecutionMode {get;set;}=TaskExecutionMode.Runner;
    /// <summary>Connection whose open session is set view-only while the queue runs (AutoViewOnly). Empty: none.</summary>
    public string TargetConnectionId {get;set;}="";
    public TaskRunnerSettings Runner {get;set;}=new();
    public bool SkipCompletedToday {get;set;}=true;
    public bool StopOnFailure {get;set;}
    public bool AutoViewOnly {get;set;}=true;
    public int KillGraceSeconds {get;set;}=20;
    /// <summary>Height of the Tasks page log pane (72..480); files without it get the default.</summary>
    public double LogPaneHeight {get;set;}=TaskQueueStore.DefaultLogPaneHeight;
    /// <summary>Local date (yyyy-MM-dd) that CompletedTaskIds belong to; a different date means nothing is completed yet.</summary>
    public string CompletedDate {get;set;}="";
    public List<string> CompletedTaskIds {get;set;}=[];
    public List<TaskQueueItem> Tasks {get;set;}=[];
}

/// <summary>Live progress from a runner (companion or local), already parsed and bounded.</summary>
public sealed record TaskRunEvent
{
    public required string Type {get;init;}
    public string RunId {get;init;}="";
    public string? StepId {get;init;}
    public string? Name {get;init;}
    public TaskStepStatus? Status {get;init;}
    public string? Detail {get;init;}
    public string? Stream {get;init;}
    public string? Line {get;init;}
    public int? ExitCode {get;init;}
    public double? DurationSeconds {get;init;}
    public string? Overall {get;init;}
    public const string StepStarted="step_started",StepLog="step_log",StepFinished="step_finished",RunFinished="run_finished";
    public static TaskStepStatus? ParseStatus(string? value)=>value switch
    {
        "PASS"=>TaskStepStatus.Pass,"FAILED"=>TaskStepStatus.Failed,"TIMED_OUT"=>TaskStepStatus.TimedOut,
        "SKIPPED"=>TaskStepStatus.Skipped,"CANCELLED"=>TaskStepStatus.Cancelled,_=>null
    };
    public static string Wire(TaskStepStatus status)=>status switch
    {
        TaskStepStatus.Pass=>"PASS",TaskStepStatus.Failed=>"FAILED",TaskStepStatus.TimedOut=>"TIMED_OUT",
        TaskStepStatus.Skipped=>"SKIPPED",TaskStepStatus.Cancelled=>"CANCELLED",TaskStepStatus.Running=>"RUNNING",_=>"PENDING"
    };
}

/// <summary>Starting points for well-known tools. Paths are left for the user to browse; nothing is downloaded or bundled.
/// Executable / args / game process / config path are relative to the tool folder and were checked against the installed
/// tools (BetterGI 0.68, March7thAssistant 2026.12.12, ZZZ-OneDragon 2.6.2, MaaPetit 0.2.6) and their OK-Manager queue definitions.</summary>
public static class TaskTemplates
{
    public const string BetterGi="bettergi",March7th="march7th",ZzzOneDragon="zzz_onedragon",MaaPetit="maapetit",Custom="custom";
    public static readonly string[] ToolTypes=[BetterGi,March7th,ZzzOneDragon,MaaPetit,Custom];
    public static readonly string[] GameIds=["genshin_cn","hsr_cn","zzz_os","petit_cn",""];
    /// <summary>Default (Chinese) display names; the App passes localized names.</summary>
    public static string DefaultName(string tool)=>tool switch
    {
        BetterGi=>"原神 (BetterGI)",March7th=>"崩坏：星穹铁道 (三月七小助手)",ZzzOneDragon=>"绝区零 (一条龙 · 国际服)",MaaPetit=>"星布谷地 (maapetit)",_=>"自定义脚本"
    };
    /// <summary>Line BetterGI prints when the One-Dragon run (all configuration groups) has finished.</summary>
    public const string BetterGiDonePattern="一条龙和配置组任务结束";
    /// <summary>Launch defaults only (no id, name, folder or account). March7th, ZZZ One-Dragon and maapetit end their own
    /// process when the daily run is done (process_exit); BetterGI is followed by its end line (log_pattern). The game is then
    /// closed by StopGameAfterRun.</summary>
    public static TaskQueueItem Defaults(string tool)=>tool switch
    {
        // startOneDragon runs the active One-Dragon profile. BetterGI exits only if that profile's "完成后操作" says so, so the
        // step ends when its output prints the One-Dragon end line (stdout/stderr; no log file needed).
        BetterGi=>new TaskQueueItem{ToolType=BetterGi,GameId="genshin_cn",Executable="BetterGI.exe",Args=["startOneDragon"],CompletionMode=TaskCompletionMode.LogPattern,CompletionPattern=BetterGiDonePattern,CompletionLogPath="",
            GameProcessNames=["YuanShen.exe"],ConfigPath="User/config.json",TimeoutMinutes=90,CooldownSeconds=30,StopGameAfterRun=true},
        March7th=>new TaskQueueItem{ToolType=March7th,GameId="hsr_cn",Executable="March7th Assistant.exe",Args=["main","--non-interactive","--after-finish","Exit"],GameProcessNames=["StarRail.exe"],ConfigPath="userdata/config.yaml",TimeoutMinutes=90,CooldownSeconds=30,StopGameAfterRun=true},
        // The runtime launcher starts the bundled Python tool and exits; the companion runner follows the tool in its Job Object.
        ZzzOneDragon=>new TaskQueueItem{ToolType=ZzzOneDragon,GameId="zzz_os",Executable="OneDragon-RuntimeLauncher.exe",Args=["--onedragon","--close-game"],GameProcessNames=["ZenlessZoneZero.exe"],ConfigPath="config/01/one_dragon/_group.yml",TimeoutMinutes=90,CooldownSeconds=30,StopGameAfterRun=true},
        MaaPetit=>new TaskQueueItem{ToolType=MaaPetit,GameId="petit_cn",Executable="MaaPetit.exe",Args=["--autostart","--quit-after-run"],GameProcessNames=["PetitPlanet.exe"],ConfigPath="config/mxu-MaaPetit.json",TimeoutMinutes=90,CooldownSeconds=30,StopGameAfterRun=true},
        Custom=>new TaskQueueItem{ToolType=Custom,GameId="",Executable="",TimeoutMinutes=60,CooldownSeconds=10,StopGameAfterRun=false},
        _=>throw new ArgumentOutOfRangeException(nameof(tool),tool,"Unknown tool type")
    };
    public static TaskQueueItem Create(string tool,IEnumerable<string>? existingIds=null,string? name=null)
    {
        var item=Defaults(tool);
        item.Name=string.IsNullOrWhiteSpace(name)?DefaultName(tool):name.Trim();
        item.Id=UniqueId(tool switch{BetterGi=>"genshin",March7th=>"hsr",ZzzOneDragon=>"zzz",MaaPetit=>"petit",_=>"custom"},existingIds??[]);
        return item;
    }
    /// <summary>Non-destructive refresh of an existing task: the template's launch settings (executable, args, completion,
    /// game processes, stop-game, config path) replace the task's; id, name, enabled, folder, timeout, cooldown and account
    /// are kept. Custom tasks are returned unchanged.</summary>
    public static TaskQueueItem ApplyDefaults(TaskQueueItem task)
    {
        ArgumentNullException.ThrowIfNull(task);
        if(task.ToolType==Custom||!ToolTypes.Contains(task.ToolType))return task.Copy();
        var d=Defaults(task.ToolType);
        return task.Copy() with
        {
            GameId=d.GameId,Executable=d.Executable,Args=[..d.Args],CompletionMode=d.CompletionMode,CompletionPattern=d.CompletionPattern,
            CompletionLogPath=d.CompletionLogPath,GameProcessNames=[..d.GameProcessNames],StopGameAfterRun=d.StopGameAfterRun,ConfigPath=d.ConfigPath
        };
    }
    public static string UniqueId(string stem,IEnumerable<string> existing)
    {
        var used=new HashSet<string>(existing,StringComparer.Ordinal);
        if(!used.Contains(stem))return stem;
        for(int i=2;;i++)if(!used.Contains($"{stem}-{i}"))return $"{stem}-{i}";
    }
    /// <summary>"name", else "name 2", "name 3"… (an existing " n" suffix is replaced, never stacked), within the 80-character limit.</summary>
    public static string UniqueName(string name,IEnumerable<string> existing)
    {
        var used=new HashSet<string>(existing.Select(n=>n.Trim()),StringComparer.CurrentCultureIgnoreCase);
        string text=name.Trim();
        if(text.Length>0&&!used.Contains(text))return text;
        string stem=System.Text.RegularExpressions.Regex.Replace(text,@" \d+$","");
        if(stem.Length==0)stem="Task";
        for(int i=2;;i++)
        {
            string suffix=$" {i}";
            string candidate=(stem.Length+suffix.Length>80?stem[..(80-suffix.Length)].TrimEnd():stem)+suffix;
            if(!used.Contains(candidate))return candidate;
        }
    }
    /// <summary>Copy of a saved task for another game account: same folder, executable, args, processes, timeouts and config path;
    /// a new id from the same stem (genshin-2 → genshin-3, never genshin-2-2), a numbered name and no account (picked explicitly).</summary>
    public static TaskQueueItem Duplicate(TaskQueueItem source,IEnumerable<TaskQueueItem> existing)
    {
        ArgumentNullException.ThrowIfNull(source);
        var others=existing.ToList();
        var copy=source.Copy();
        string stem=System.Text.RegularExpressions.Regex.Replace(source.Id,@"-\d+$","");
        copy.Id=UniqueId(stem.Length>0?stem:"task",others.Select(t=>t.Id));
        copy.Name=UniqueName(source.Name,others.Select(t=>t.Name));
        copy.GameAccountId="";
        return copy;
    }
}
