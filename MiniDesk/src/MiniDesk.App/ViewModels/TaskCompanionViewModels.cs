using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using MiniDesk.App.Services;
using MiniDesk.Core.Localization;
using MiniDesk.Core.Tasks;
using MiniDesk.Windows.Tasks;
namespace MiniDesk.App.ViewModels;

/// <summary>Shared plumbing for the Game Accounts tab: where calls go (runner or local) and how failures read.</summary>
public interface ITaskCompanionHost
{
    /// <summary>The companion for the current execution mode; throws TaskRunnerException when the runner is not configured.</summary>
    IRunnerCompanionApi Companion();
    bool QueueRunning {get;}
    bool IsLocalMode {get;}
    CancellationToken Lifetime {get;}
}

public static class CompanionText
{
    /// <summary>Localized reason for a companion failure; never contains secrets (the runner and services only send codes and short messages).</summary>
    public static string Explain(Exception e)=>e switch
    {
        CompanionException c=>Text.T("CompanionError_"+c.Code)!="CompanionError_"+c.Code?Text.F("CompanionError_"+c.Code,c.Message):Text.F("TaskRunnerError",c.Message),
        TaskRunnerException r=>r.Kind switch
        {
            TaskRunnerFailure.NoToken=>Text.F("TaskRunnerNoToken",r.Message),TaskRunnerFailure.Unreachable or TaskRunnerFailure.Timeout=>Text.F("TaskRunnerUnreachable",r.Message),
            TaskRunnerFailure.Rejected=>Text.T("TaskRunnerRejected"),TaskRunnerFailure.Busy=>Text.T("CompanionError_queue_running"),_=>Text.F("TaskRunnerError",r.Message)
        },
        OperationCanceledException=>Text.F("Cancelled",""),
        _=>Text.F("TaskRunnerError",e.Message)
    };
    public static bool IsExpected(Exception e)=>e is CompanionException or TaskRunnerException or OperationCanceledException or IOException
        or InvalidDataException or System.Net.Sockets.SocketException or UnauthorizedAccessException or System.Text.Json.JsonException;
    public static string Time(string? utc)=>DateTime.TryParse(utc,CultureInfo.InvariantCulture,DateTimeStyles.AdjustToUniversal|DateTimeStyles.AssumeUniversal,out var t)
        ?t.ToLocalTime().ToString("g",CultureInfo.CurrentCulture):"";
}

/// <summary>One saved sign-in in the Game Accounts tab (metadata only).</summary>
public sealed class GameAccountRowViewModel(GameAccountInfo info) : ObservableObject
{
    public GameAccountInfo Info {get;}=info;
    public string Id=>Info.Id;
    public string Label=>Info.Label;
    public bool IsActive=>Info.IsActive;
    public string Updated=>Text.F("GameAccountUpdated",CompanionText.Time(Info.UpdatedAt));
    public void OnLanguage()=>Raise(nameof(Updated));
}

/// <summary>Game Accounts tab: capture / switch / rename / delete saved sign-ins in the account that runs the games.</summary>
public sealed class GameAccountsViewModel : ObservableObject
{
    readonly ITaskCompanionHost host;readonly UserDialogs dialogs;
    readonly List<AsyncCommand> commands=[];
    GameAccountList all=GameAccountList.Empty;
    string game=GameRegistrySpec.All[0].GameId,status="";bool busy,loaded;GameAccountRowViewModel? selected;
    public GameAccountsViewModel(ITaskCompanionHost host,UserDialogs dialogs)
    {
        this.host=host;this.dialogs=dialogs;
        RefreshCommand=Command(()=>LoadAsync(),()=>!busy);
        CaptureCommand=Command(CaptureAsync,()=>!busy&&!host.QueueRunning);
        SwitchCommand=Command(SwitchAsync,()=>!busy&&!host.QueueRunning&&selected is {IsActive:false});
        UpdateCommand=Command(UpdateAsync,()=>!busy&&!host.QueueRunning&&selected!=null);
        RenameCommand=Command(RenameAsync,()=>!busy&&!host.QueueRunning&&selected!=null);
        DeleteCommand=Command(DeleteAsync,()=>!busy&&!host.QueueRunning&&selected!=null);
    }
    AsyncCommand Command(Func<Task> run,Func<bool> enabled){var c=new AsyncCommand(run,enabled);commands.Add(c);return c;}
    public AsyncCommand RefreshCommand {get;}public AsyncCommand CaptureCommand {get;}public AsyncCommand SwitchCommand {get;}public AsyncCommand UpdateCommand {get;}public AsyncCommand RenameCommand {get;}public AsyncCommand DeleteCommand {get;}
    public LocalizedOption[] Games {get;}=GameRegistrySpec.All.Select(g=>new LocalizedOption(g.GameId,"TaskGame_"+g.GameId)).ToArray();
    public ObservableCollection<GameAccountRowViewModel> Accounts {get;}=[];
    public string SelectedGame {get=>game;set{if(value==null||game==value)return;game=value;Raise();Fill();}}
    public GameAccountRowViewModel? SelectedAccount {get=>selected;set{selected=value;Raise();Refresh();}}
    public string Status {get=>status;set=>Set(ref status,value);}
    public bool IsBusy {get=>busy;private set{busy=value;Raise();Refresh();}}
    public bool IsLoaded=>loaded;
    public string EmptyText=>!loaded||Accounts.Count>0?"":all.Present.GetValueOrDefault(game)?Text.T("GameAccountEmpty"):Text.T("GameAccountNoSignIn");
    public string ModeText=>Text.T(host.IsLocalMode?"GameAccountWhereLocal":"GameAccountWhereRunner");
    /// <summary>Saved accounts of every game (for the Task Settings account picker).</summary>
    public IReadOnlyList<GameAccountInfo> AllAccounts=>all.Accounts;
    public event Action? AccountsChanged;

    public void SelectGame(string? gameId){if(GameRegistrySpec.Find(gameId)!=null)SelectedGame=gameId!;}
    public Task EnsureLoadedAsync()=>loaded?Task.CompletedTask:LoadAsync();
    /// <summary>Loads every game's list (one call). Failures stay in the status line; nothing blocks when the runner is offline.</summary>
    public async Task LoadAsync()
    {
        IsBusy=true;
        GameAccountList? list=null;
        try {list=await Task.Run(()=>host.Companion().ListAccountsAsync(null,host.Lifetime));}
        catch(Exception e) when(CompanionText.IsExpected(e)){Status=CompanionText.Explain(e);}
        finally
        {
            IsBusy=false;
            if(list!=null)Apply(list);else{Fill();AccountsChanged?.Invoke();}
        }
    }
    /// <summary>Shows a freshly loaded list (every game) and tells the task editor (AccountsChanged → picker labels updated in place).</summary>
    public void Apply(GameAccountList list)
    {
        ArgumentNullException.ThrowIfNull(list);
        all=list;loaded=true;Status="";Fill();AccountsChanged?.Invoke();
    }
    void Fill()
    {
        string? keep=selected?.Id;
        Accounts.Clear();
        foreach(var a in all.Accounts.Where(a=>a.GameId==game).OrderByDescending(a=>a.IsActive).ThenBy(a=>a.Label,StringComparer.CurrentCulture))Accounts.Add(new(a));
        selected=Accounts.FirstOrDefault(a=>a.Id==keep);Raise(nameof(SelectedAccount));
        Raise(nameof(EmptyText));Raise(nameof(IsLoaded));Raise(nameof(ModeText));Refresh();
    }
    async Task CaptureAsync()
    {
        if(dialogs.Text(Text.T("GameAccountCapturePrompt"),"") is not {} label||label.Trim().Length==0)return;
        string gameId=game;
        await Act(()=>host.Companion().CaptureAccountAsync(gameId,label.Trim(),host.Lifetime),a=>Text.F("GameAccountCaptured",a.Label));
    }
    async Task SwitchAsync()
    {
        if(selected is not {} row)return;
        await Act(()=>host.Companion().SwitchAccountAsync(row.Id,host.Lifetime),a=>Text.F("GameAccountSwitched",a.Label));
    }
    /// <summary>"Update snapshot": overwrite the selected account with the game's current sign-in, keeping its id and label,
    /// so every task bound to it keeps working (after a manual re-login when the saved token expired).</summary>
    async Task UpdateAsync()
    {
        if(selected is not {} row||!dialogs.Confirm(Text.F("GameAccountConfirmUpdate",row.Label)))return;
        await Act(()=>host.Companion().RefreshAccountAsync(row.Id,host.Lifetime),a=>Text.F("GameAccountUpdatedSnapshot",a.Label));
    }
    async Task RenameAsync()
    {
        if(selected is not {} row||dialogs.Text(Text.T("GameAccountRenamePrompt"),row.Label) is not {} label||label.Trim().Length==0||label.Trim()==row.Label)return;
        await Act(()=>host.Companion().RenameAccountAsync(row.Id,label.Trim(),host.Lifetime),a=>Text.F("GameAccountRenamed",a.Label));
    }
    async Task DeleteAsync()
    {
        if(selected is not {} row||!dialogs.Confirm(Text.F("GameAccountConfirmDelete",row.Label)))return;
        await Act(async()=>{await host.Companion().DeleteAccountAsync(row.Id,host.Lifetime);return row.Info;},a=>Text.F("GameAccountDeleted",a.Label));
    }
    async Task Act(Func<Task<GameAccountInfo>> call,Func<GameAccountInfo,string> done)
    {
        IsBusy=true;string? message=null;
        try {var result=await Task.Run(call);message=done(result);}
        catch(Exception e) when(CompanionText.IsExpected(e)){Status=CompanionText.Explain(e);}
        finally {IsBusy=false;}
        if(message!=null){await LoadAsync();Status=message;}
    }
    public void OnRunningChanged()=>Refresh();
    void Refresh(){foreach(var c in commands)c.Refresh();}
    /// <summary>Execution mode or runner settings changed: forget the list (reloaded on demand).</summary>
    public void Reset(){all=GameAccountList.Empty;loaded=false;Status="";Fill();AccountsChanged?.Invoke();}
    public void OnLanguage(){foreach(var g in Games)g.Refresh();foreach(var a in Accounts)a.OnLanguage();Raise(nameof(EmptyText));Raise(nameof(ModeText));}
}
