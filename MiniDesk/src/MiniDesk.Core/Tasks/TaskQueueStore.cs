using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using MiniDesk.Core.Connections;
namespace MiniDesk.Core.Tasks;

/// <summary>%LOCALAPPDATA%\MiniDesk\tasks.json (v1): manual task queue. Written atomically; a corrupt file is kept and copied to .corrupt-*.bak.
/// Validation mirrors tools/daily-orchestrator parse_config so a saved queue is always accepted by the companion runner.</summary>
public sealed partial class TaskQueueStore(string directory)
{
    public const int SchemaVersion=1;
    public const int MaxTasks=20;
    public const string DefaultRunnerHost="127.0.0.1";
    public const int DefaultRunnerPort=28766;
    /// <summary>Tasks page log pane height in device-independent pixels (dragged with the splitter).</summary>
    public const double MinLogPaneHeight=72,MaxLogPaneHeight=480,DefaultLogPaneHeight=160;
    public const int MaxPatternLength=512,MaxPathLength=260,MaxArgs=64,MaxArgLength=1024;
    static readonly string[] Placeholders=["working_dir","date","log_dir","step_id"];
    public string FilePath=>Path.Combine(directory,"tasks.json");
    public string? LoadError {get;private set;}
    public string? CorruptBackup {get;private set;}

    public async Task<TaskQueueConfiguration> LoadAsync(CancellationToken token=default)
    {
        LoadError=null;CorruptBackup=null;
        if(!File.Exists(FilePath))return new();
        try {var config=Deserialize(await File.ReadAllTextAsync(FilePath,token));Validate(config);return config;}
        catch(Exception e) when(e is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException or FormatException or OverflowException or NotSupportedException)
        {
            LoadError=e.Message;
            try {CorruptBackup=FilePath+".corrupt-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss",CultureInfo.InvariantCulture)+"-"+Guid.NewGuid().ToString("N")+".bak";File.Copy(FilePath,CorruptBackup,false);}
            catch(Exception copy) when(copy is IOException or UnauthorizedAccessException){CorruptBackup=null;}
            return new();
        }
    }
    public static TaskQueueConfiguration Deserialize(string text)
    {
        using var document=JsonDocument.Parse(text);
        if(document.RootElement.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("tasks.json root must be an object");
        if(!document.RootElement.TryGetProperty("schemaVersion",out var version)||version.ValueKind!=JsonValueKind.Number||version.GetInt32()!=SchemaVersion)
            throw new InvalidDataException("Unsupported tasks.json schemaVersion");
        return JsonSerializer.Deserialize<TaskQueueConfiguration>(text,ConnectionStore.Json)??throw new InvalidDataException("Empty tasks.json");
    }
    public async Task SaveAsync(TaskQueueConfiguration config,CancellationToken token=default)
    {
        Validate(config);Directory.CreateDirectory(directory);
        string temporary=FilePath+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(config,ConnectionStore.Json);
            await using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.Asynchronous|FileOptions.WriteThrough))
            {await stream.WriteAsync(bytes,token);await stream.FlushAsync(token);stream.Flush(true);}
            token.ThrowIfCancellationRequested();File.Move(temporary,FilePath,true);
        }
        finally {if(File.Exists(temporary))File.Delete(temporary);}
    }

    public static void Validate(TaskQueueConfiguration config)
    {
        if(config is null||config.SchemaVersion!=SchemaVersion)throw new InvalidDataException($"tasks.json requires schemaVersion {SchemaVersion}");
        if(!Enum.IsDefined(config.ExecutionMode))throw new InvalidDataException("Invalid execution mode");
        if(config.TargetConnectionId is null||config.TargetConnectionId.Length>64||HasControl(config.TargetConnectionId))throw new InvalidDataException("Invalid target connection");
        if(config.Runner is null)throw new InvalidDataException("Runner settings are required");
        ValidateRunnerHost(config.Runner.Host);
        if(config.Runner.Port is <1 or >65535)throw new InvalidDataException("Runner port must be 1..65535");
        if(config.Runner.EncryptedToken is {} cipher&&(cipher.Length>8192||!IsBase64(cipher)))throw new InvalidDataException("Runner token must be DPAPI ciphertext (Base64)");
        if(config.KillGraceSeconds is <0 or >300)throw new InvalidDataException("Kill grace must be 0..300 seconds");
        if(!(config.LogPaneHeight is >=MinLogPaneHeight and <=MaxLogPaneHeight))throw new InvalidDataException($"Log pane height must be {MinLogPaneHeight}..{MaxLogPaneHeight}");
        if(config.CompletedDate is null||(config.CompletedDate.Length>0&&!DateOnly.TryParseExact(config.CompletedDate,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out _)))
            throw new InvalidDataException("CompletedDate must be yyyy-MM-dd or empty");
        if(config.CompletedTaskIds is null||config.CompletedTaskIds.Count>MaxTasks*4||config.CompletedTaskIds.Any(id=>id is null||!IdPattern().IsMatch(id)))throw new InvalidDataException("Invalid completed task IDs");
        if(config.Tasks is null||config.Tasks.Count>MaxTasks)throw new InvalidDataException($"tasks.json allows 0..{MaxTasks} tasks");
        foreach(var item in config.Tasks)ValidateItem(item);
        if(config.Tasks.Select(t=>t.Id).Distinct(StringComparer.Ordinal).Count()!=config.Tasks.Count)throw new InvalidDataException("Task IDs must be unique");
    }
    /// <summary>A task in a form for "has it changed?" checks only: strings trimmed, ids and process names in lower case,
    /// empty list entries dropped, process names de-duplicated. Never saved.</summary>
    public static TaskQueueItem Comparable(TaskQueueItem item)
    {
        static string T(string? s)=>(s??"").Trim();
        static string L(string? s)=>T(s).ToLowerInvariant();
        var copy=item.Copy();
        copy.Id=T(copy.Id);copy.Name=T(copy.Name);copy.ToolType=L(copy.ToolType);copy.GameId=L(copy.GameId);copy.GameAccountId=L(copy.GameAccountId);
        copy.WorkingDir=T(copy.WorkingDir);copy.Executable=T(copy.Executable);copy.ConfigPath=T(copy.ConfigPath);
        copy.CompletionPattern=T(copy.CompletionPattern);copy.CompletionLogPath=T(copy.CompletionLogPath);
        copy.Args=(item.Args??[]).Select(T).Where(a=>a.Length>0).ToList();
        copy.GameProcessNames=(item.GameProcessNames??[]).Select(L).Where(n=>n.Length>0).Distinct().ToList();
        return copy;
    }
    /// <summary>True when two tasks differ only in whitespace, id/process-name casing or empty list entries.</summary>
    public static bool SameTask(TaskQueueItem a,TaskQueueItem b)=>JsonSerializer.Serialize(Comparable(a),ConnectionStore.Json)==JsonSerializer.Serialize(Comparable(b),ConnectionStore.Json);
    public static void ValidateItem(TaskQueueItem? t)
    {
        if(t is null)throw new InvalidDataException("Task is null");
        if(t.Id is null||!IdPattern().IsMatch(t.Id))throw new InvalidDataException("Task ID must match [a-z0-9][a-z0-9_-]{0,31}");
        if(string.IsNullOrWhiteSpace(t.Name)||t.Name.Length>80||HasControl(t.Name))throw new InvalidDataException("Task name must be 1..80 printable characters");
        if(!TaskTemplates.ToolTypes.Contains(t.ToolType))throw new InvalidDataException("Unknown tool type");
        if(t.GameId is null||!TaskTemplates.GameIds.Contains(t.GameId))throw new InvalidDataException("Unknown game");
        if(!IsPath(t.WorkingDir,false)||!IsPath(t.Executable,false))throw new InvalidDataException("Working folder and executable are required");
        if(t.Args is null||t.Args.Count>MaxArgs||t.Args.Any(a=>a is null||a.Length>MaxArgLength||HasControl(a)))throw new InvalidDataException("Invalid arguments");
        foreach(string arg in t.Args)
            foreach(Match m in PlaceholderPattern().Matches(arg.Replace("{{","").Replace("}}","")))
                if(!Placeholders.Contains(m.Groups[1].Value))throw new InvalidDataException($"Unknown argument placeholder {{{m.Groups[1].Value}}}; allowed: {{working_dir}} {{date}} {{log_dir}} {{step_id}}");
        foreach(string arg in t.Args)if(arg.Replace("{{","").Replace("}}","").Count(c=>c is '{' or '}')%2!=0)throw new InvalidDataException("Unbalanced braces in arguments (use {{ and }} for literal braces)");
        if(!Enum.IsDefined(t.CompletionMode))throw new InvalidDataException("Invalid completion mode");
        if(t.CompletionPattern is null||t.CompletionLogPath is null)throw new InvalidDataException("Completion fields are required");
        if(t.CompletionMode==TaskCompletionMode.LogPattern)
        {
            if(string.IsNullOrWhiteSpace(t.CompletionPattern)||t.CompletionPattern.Length>MaxPatternLength)throw new InvalidDataException($"Completion pattern must be 1..{MaxPatternLength} characters");
            try {_=new Regex(t.CompletionPattern,RegexOptions.None,TimeSpan.FromSeconds(1));}
            catch(ArgumentException e){throw new InvalidDataException("Completion pattern is not a valid regular expression: "+e.Message);}
            if(!IsPath(t.CompletionLogPath,true))throw new InvalidDataException("Invalid completion log path");
        }
        if(!double.IsFinite(t.TimeoutMinutes)||t.TimeoutMinutes<=0||t.TimeoutMinutes>1440)throw new InvalidDataException("Timeout must be greater than 0 and at most 1440 minutes");
        if(t.GameProcessNames is null||t.GameProcessNames.Count>16||t.GameProcessNames.Any(n=>n is null||!ProcessNamePattern().IsMatch(n)))throw new InvalidDataException("Game processes must be image names such as Game.exe");
        if(t.StopGameAfterRun&&t.GameProcessNames.Count==0)throw new InvalidDataException("Stopping the game requires at least one game process name");
        if(t.CooldownSeconds is <0 or >3600)throw new InvalidDataException("Cooldown must be 0..3600 seconds");
        if(!IsPath(t.ConfigPath,true))throw new InvalidDataException("Invalid config path");
        if(t.GameAccountId is null||!AccountPattern().IsMatch(t.GameAccountId))throw new InvalidDataException("Game account ID must be up to 64 letters, digits or _ . @ -");
    }
    /// <summary>The companion runner is loopback-only (it accepts 127.0.0.1, ::1, localhost); anything else is refused here too.</summary>
    public static void ValidateRunnerHost(string? host)
    {
        if(host is not ("127.0.0.1" or "::1" or "localhost"))throw new InvalidDataException("Runner host must be a loopback address (127.0.0.1, ::1 or localhost)");
    }

    // ---- daily completion (local date; the App never runs anything automatically) ----
    public static string Today(DateTime? now=null)=>(now??DateTime.Now).ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
    public static bool IsCompletedToday(TaskQueueConfiguration config,string id,string today)=>config.CompletedDate==today&&config.CompletedTaskIds.Contains(id,StringComparer.Ordinal);
    public static void MarkCompleted(TaskQueueConfiguration config,string id,string today)
    {
        if(config.CompletedDate!=today){config.CompletedDate=today;config.CompletedTaskIds=[];}
        if(!config.CompletedTaskIds.Contains(id,StringComparer.Ordinal))config.CompletedTaskIds.Add(id);
        config.CompletedTaskIds.RemoveAll(c=>config.Tasks.All(t=>t.Id!=c));
    }
    public static void ResetToday(TaskQueueConfiguration config){config.CompletedDate="";config.CompletedTaskIds=[];}
    /// <summary>Enabled tasks in order, minus those already completed today when SkipCompletedToday is on.</summary>
    public static IReadOnlyList<TaskQueueItem> Runnable(TaskQueueConfiguration config,string today)=>
        config.Tasks.Where(t=>t.Enabled&&!(config.SkipCompletedToday&&IsCompletedToday(config,t.Id,today))).ToArray();

    static bool IsPath(string? value,bool allowEmpty)=>value is not null&&(allowEmpty||!string.IsNullOrWhiteSpace(value))&&value.Length<=MaxPathLength&&!HasControl(value)&&value.IndexOfAny(['<','>','|','"','?','*'])<0;
    static bool HasControl(string value)=>value.Any(char.IsControl);
    static bool IsBase64(string value){Span<byte> buffer=new byte[value.Length];return Convert.TryFromBase64String(value,buffer,out _);}
    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,31}$")] internal static partial Regex IdPattern();
    [GeneratedRegex(@"^[^\\/:*?""<>|\s][^\\/:*?""<>|]{0,126}\.exe$",RegexOptions.IgnoreCase)] internal static partial Regex ProcessNamePattern();
    [GeneratedRegex(@"^[A-Za-z0-9_.@-]{0,64}$")] internal static partial Regex AccountPattern();
    [GeneratedRegex(@"\{([^{}]*)\}")] private static partial Regex PlaceholderPattern();
}
