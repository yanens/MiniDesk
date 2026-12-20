using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace MiniDesk.Core.Tasks;

/// <summary>Companion runner protocol v1 (tools/daily-orchestrator --serve): one UTF-8 JSON object per line over loopback TCP.
/// The raw token never leaves MiniDesk: the first line carries its lowercase hex SHA-256 only.</summary>
public static class TaskRunnerProtocol
{
    public const int Version=1;
    /// <summary>1 MiB per JSON line (same limit as the runner).</summary>
    public const int MaxLineBytes=1024*1024;
    public const int MaxLogLine=2048;
    public const int MaxDetail=1024;
    public const int MinToken=16,MaxToken=256;

    /// <summary>Lowercase hex SHA-256 of the UTF-8 token; identical to orchestrator.token_hash(). Intermediate bytes are zeroed.</summary>
    public static string TokenHash(ReadOnlySpan<char> token)
    {
        int length=Encoding.UTF8.GetMaxByteCount(token.Length);
        byte[] buffer=ArrayPool<byte>.Shared.Rent(length);
        Span<byte> digest=stackalloc byte[32];
        try
        {
            int written=Encoding.UTF8.GetBytes(token,buffer);
            SHA256.HashData(buffer.AsSpan(0,written),digest);
            return Convert.ToHexStringLower(digest);
        }
        finally {CryptographicOperations.ZeroMemory(buffer.AsSpan(0,length));ArrayPool<byte>.Shared.Return(buffer);CryptographicOperations.ZeroMemory(digest);}
    }
    /// <summary>16..256 printable ASCII characters, the same rule as the runner.</summary>
    public static bool IsValidToken(ReadOnlySpan<char> token)
    {
        if(token.Length is <MinToken or >MaxToken)return false;
        foreach(char c in token)if(c is <(char)32 or >(char)126)return false;
        return true;
    }
    public static string NewRunId()=>DateTime.Now.ToString("yyyyMMdd-HHmmss",System.Globalization.CultureInfo.InvariantCulture)+"-"+Guid.NewGuid().ToString("N")[..8];

    public static byte[] Auth(string tokenHash)=>Line(w=>{w.WriteString("type","auth");w.WriteNumber("version",Version);w.WriteString("tokenHash",tokenHash);});
    /// <summary>Request/reply client: never takes over the event stream of a running queue.</summary>
    public static byte[] AuthRpc(string tokenHash)=>Line(w=>{w.WriteString("type","auth");w.WriteNumber("version",Version);w.WriteString("tokenHash",tokenHash);w.WriteString("role","rpc");});

    // ---- accounts_* (Phase 6B). Requests carry ids, labels and paths only; replies carry metadata only.
    public static byte[] AccountsList(string? gameId)=>Line(w=>{w.WriteString("type","accounts_list");if(!string.IsNullOrEmpty(gameId))w.WriteString("gameId",gameId);});
    public static byte[] AccountsCapture(string gameId,string label)=>Line(w=>{w.WriteString("type","accounts_capture");w.WriteString("gameId",gameId);w.WriteString("label",label);});
    public static byte[] AccountsSwitch(string accountId)=>Line(w=>{w.WriteString("type","accounts_switch");w.WriteString("accountId",accountId);});
    /// <summary>Phase 7A "Update snapshot": overwrite the saved account with the current sign-in, keeping id and label.</summary>
    public static byte[] AccountsRefresh(string accountId)=>Line(w=>{w.WriteString("type","accounts_refresh");w.WriteString("accountId",accountId);});
    public static byte[] AccountsRename(string accountId,string label)=>Line(w=>{w.WriteString("type","accounts_rename");w.WriteString("accountId",accountId);w.WriteString("label",label);});
    public static byte[] AccountsDelete(string accountId)=>Line(w=>{w.WriteString("type","accounts_delete");w.WriteString("accountId",accountId);});
    public static GameAccountInfo? ToAccount(JsonElement e)
    {
        if(e.ValueKind!=JsonValueKind.Object)return null;
        string? S(string n,int max)=>e.TryGetProperty(n,out var v)&&v.ValueKind==JsonValueKind.String?Cut(v.GetString()!,max):null;
        string? id=S("id",32),game=S("gameId",16),label=S("label",GameAccounts.MaxLabel);
        if(!GameAccounts.IsAccountId(id)||GameRegistrySpec.Find(game)==null||string.IsNullOrEmpty(label))return null;
        return new(id!,game!,label,S("createdAt",40),S("updatedAt",40),e.TryGetProperty("isActive",out var a)&&a.ValueKind==JsonValueKind.True);
    }
    public static GameAccountList ToAccounts(Message m)
    {
        var accounts=new List<GameAccountInfo>();
        if(m.Root.TryGetProperty("accounts",out var list)&&list.ValueKind==JsonValueKind.Array)
            foreach(var e in list.EnumerateArray().Take(GameAccounts.MaxAccounts))if(ToAccount(e) is {} a)accounts.Add(a);
        var active=new Dictionary<string,string?>();var present=new Dictionary<string,bool>();
        foreach(var spec in GameRegistrySpec.All)
        {
            if(m.Root.TryGetProperty("active",out var act)&&act.ValueKind==JsonValueKind.Object&&act.TryGetProperty(spec.GameId,out var id))
                active[spec.GameId]=id.ValueKind==JsonValueKind.String&&GameAccounts.IsAccountId(id.GetString())?id.GetString():null;
            if(m.Root.TryGetProperty("present",out var pre)&&pre.ValueKind==JsonValueKind.Object&&pre.TryGetProperty(spec.GameId,out var p))
                present[spec.GameId]=p.ValueKind==JsonValueKind.True;
        }
        return new(accounts,active,present);
    }
    /// <summary>A runner error reply as a typed exception (code from the runner, or "refused").</summary>
    public static CompanionException ToError(Message m)=>new(m.Str("code",32)??"refused",m.Str("message")??"refused");
    public static byte[] Command(string type)=>Line(w=>w.WriteString("type",type));
    /// <summary>start_queue with the tasks in the orchestrator's own config format (snake_case). log_dir is decided by the runner.</summary>
    public static byte[] StartQueue(string runId,TaskQueueConfiguration config,IReadOnlyList<TaskQueueItem> tasks)=>Line(w=>
    {
        w.WriteString("type","start_queue");w.WriteString("runId",runId);
        w.WritePropertyName("config");WriteQueue(w,config,tasks);
    });
    public static void WriteQueue(Utf8JsonWriter w,TaskQueueConfiguration config,IReadOnlyList<TaskQueueItem> tasks)
    {
        w.WriteStartObject();
        w.WriteNumber("schemaVersion",TaskQueueStore.SchemaVersion);
        w.WriteNumber("kill_grace_seconds",config.KillGraceSeconds);
        w.WriteBoolean("stop_on_failure",config.StopOnFailure);
        w.WriteStartArray("steps");
        foreach(var t in tasks)
        {
            w.WriteStartObject();
            w.WriteString("id",t.Id);w.WriteString("name",t.Name);w.WriteBoolean("enabled",true);
            w.WriteString("working_dir",t.WorkingDir);w.WriteString("executable",t.Executable);
            w.WriteStartArray("args");foreach(string a in t.Args)w.WriteStringValue(a);w.WriteEndArray();
            w.WriteNumber("timeout_minutes",t.TimeoutMinutes);
            w.WriteStartArray("game_process_names");foreach(string n in t.GameProcessNames)w.WriteStringValue(n);w.WriteEndArray();
            w.WriteBoolean("stop_game_after_run",t.StopGameAfterRun);
            w.WriteNumber("cooldown_seconds",t.CooldownSeconds);
            if(t.CompletionMode==TaskCompletionMode.LogPattern)
            {
                w.WriteString("completion_mode","log_pattern");w.WriteString("completion_pattern",t.CompletionPattern);
                if(!string.IsNullOrWhiteSpace(t.CompletionLogPath))w.WriteString("completion_log_path",t.CompletionLogPath);
            }
            else w.WriteString("completion_mode","process_exit");
            w.WriteString("tool_type",t.ToolType);w.WriteString("game_id",t.GameId);
            w.WriteString("config_path",t.ConfigPath);w.WriteString("game_account_id",t.GameAccountId);
            w.WriteEndObject();
        }
        w.WriteEndArray();w.WriteEndObject();
    }
    /// <summary>The runner resolves paths in its own account, so relative working folders are refused up front (as the runner does).</summary>
    public static string? RunnerPathProblem(TaskQueueItem t)=>
        t.WorkingDir.StartsWith('%')||Path.IsPathFullyQualified(t.WorkingDir)?null:$"'{t.Name}': the working folder must be an absolute path for the companion runner";

    static byte[] Line(Action<Utf8JsonWriter> body)
    {
        var buffer=new ArrayBufferWriter<byte>(256);
        using(var w=new Utf8JsonWriter(buffer)){w.WriteStartObject();body(w);w.WriteEndObject();}
        var bytes=new byte[buffer.WrittenCount+1];buffer.WrittenSpan.CopyTo(bytes);bytes[^1]=(byte)'\n';return bytes;
    }

    /// <summary>Server reply or event, bounded: strings are cut to protocol limits; unknown fields are ignored.</summary>
    public sealed record Message(string Type,JsonElement Root);
    public static Message Parse(ReadOnlySpan<byte> line)
    {
        if(line.Length>MaxLineBytes)throw new InvalidDataException("Runner message too large");
        using var document=JsonDocument.Parse(line.ToArray());
        var root=document.RootElement.Clone();
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("type",out var type)||type.ValueKind!=JsonValueKind.String)throw new InvalidDataException("Runner message has no type");
        return new(type.GetString()!,root);
    }
    public static string? Str(this Message m,string name,int max=MaxDetail)=>
        m.Root.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.String?Cut(v.GetString()!,max):null;
    public static bool Bool(this Message m,string name)=>m.Root.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.True;
    public static int? Int(this Message m,string name)=>m.Root.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetInt32(out int i)?i:null;
    public static double? Num(this Message m,string name)=>m.Root.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetDouble(out double d)&&double.IsFinite(d)?d:null;
    /// <summary>step_started / step_log / step_finished / run_finished → TaskRunEvent; anything else → null.</summary>
    public static TaskRunEvent? ToEvent(Message m)=>m.Type switch
    {
        TaskRunEvent.StepStarted=>new(){Type=m.Type,RunId=m.Str("runId",64)??"",StepId=m.Str("stepId",32),Name=m.Str("name",80)},
        TaskRunEvent.StepLog=>new(){Type=m.Type,RunId=m.Str("runId",64)??"",StepId=m.Str("stepId",32),Stream=m.Str("stream",16),Line=m.Str("line",MaxLogLine)},
        TaskRunEvent.StepFinished=>new(){Type=m.Type,RunId=m.Str("runId",64)??"",StepId=m.Str("stepId",32),Status=TaskRunEvent.ParseStatus(m.Str("status",16))??TaskStepStatus.Failed,
            Detail=m.Str("detail"),ExitCode=m.Int("exitCode"),DurationSeconds=m.Num("durationSeconds")},
        TaskRunEvent.RunFinished=>new(){Type=m.Type,RunId=m.Str("runId",64)??"",Overall=m.Str("overall",16),Detail=m.Str("detail")},
        _=>null
    };
    public static string Cut(string value,int max)=>value.Length<=max?value:value[..max];
}
