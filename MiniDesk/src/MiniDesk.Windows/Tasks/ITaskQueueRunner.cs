using MiniDesk.Core.Tasks;
namespace MiniDesk.Windows.Tasks;

public enum TaskRunnerFailure{NoToken,Unreachable,Rejected,Timeout,Busy,Refused,Protocol}
public sealed class TaskRunnerException(TaskRunnerFailure kind,string message,Exception? inner=null) : Exception(message,inner)
{
    public TaskRunnerFailure Kind {get;}=kind;
}
/// <summary>State the runner reports (ping / auth_ok). SessionId and Admin describe the runner's own process.</summary>
public sealed record TaskRunnerStatus(bool Running,string? ActiveRunId,int? SessionId,bool Admin);
/// <summary>Overall: PASS / FAILED / SKIPPED / CANCELLED, or UNKNOWN if the end of the run was not observed.</summary>
public sealed record TaskRunResult(string RunId,string Overall,string? Detail=null);

/// <summary>Runs a manually started queue, one task at a time. Events arrive on background threads (marshal before touching UI).
/// Only one run per runner; SkipCurrent/Stop are safe to call from any thread while RunAsync is pending.</summary>
public interface ITaskQueueRunner : IAsyncDisposable
{
    Task<TaskRunnerStatus> PingAsync(CancellationToken token=default);
    /// <summary>Completes when the run ends. Cancelling the token stops the queue (best effort) and throws OperationCanceledException.</summary>
    Task<TaskRunResult> RunAsync(string runId,TaskQueueConfiguration config,IReadOnlyList<TaskQueueItem> tasks,Action<TaskRunEvent> onEvent,CancellationToken token=default);
    Task SkipCurrentAsync();
    Task StopAsync();
}

/// <summary>Game accounts in the account that runs the games (companion runner or local mode).
/// Only metadata crosses this boundary: never registry values, ciphertext or fingerprints. Failures throw
/// <see cref="CompanionException"/> (code shared with the runner) or <see cref="TaskRunnerException"/> (connection).</summary>
public interface IRunnerCompanionApi
{
    Task<GameAccountList> ListAccountsAsync(string? gameId,CancellationToken token=default);
    Task<GameAccountInfo> CaptureAccountAsync(string gameId,string label,CancellationToken token=default);
    Task<GameAccountInfo> SwitchAccountAsync(string accountId,CancellationToken token=default);
    /// <summary>Overwrites the saved snapshot with the game's current sign-in in place (same id and label).
    /// CompanionException codes: no_login, duplicate_login, not_found, queue_running, runner_outdated (older runner).</summary>
    Task<GameAccountInfo> RefreshAccountAsync(string accountId,CancellationToken token=default);
    Task<GameAccountInfo> RenameAccountAsync(string accountId,string label,CancellationToken token=default);
    Task DeleteAccountAsync(string accountId,CancellationToken token=default);
}
