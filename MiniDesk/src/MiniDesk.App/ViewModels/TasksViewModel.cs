using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using MiniDesk.App.Services;
using MiniDesk.Core;
using MiniDesk.Core.Localization;
using MiniDesk.Core.Tasks;
using MiniDesk.Windows.Security;
using MiniDesk.Windows.Tasks;
namespace MiniDesk.App.ViewModels;

/// <summary>One row of the queue: the saved task plus live status of the current/last run.</summary>
public sealed class TaskItemViewModel(TaskQueueItem item) : ObservableObject
{
    TaskStepStatus status=TaskStepStatus.Pending;string detail="";bool completedToday,hasRun;
    long startedAt;TimeSpan? duration;
    public TaskQueueItem Item {get;private set;}=item;
    public string Id=>Item.Id;
    public string Name=>Item.Name;
    public string ToolLabel=>Text.T("TaskTool_"+Item.ToolType);
    string accountLabel="";
    /// <summary>Label of the bound game account (its id until the accounts are loaded), or empty when the task does not switch.</summary>
    public string AccountLabel {get=>accountLabel;set{if(accountLabel==(value??""))return;accountLabel=value??"";Raise();Raise(nameof(Subtitle));}}
    /// <summary>"BetterGI · 大号", or just the tool when no account is bound.</summary>
    public string Subtitle=>accountLabel.Length==0?ToolLabel:$"{ToolLabel} · {accountLabel}";
    public bool Enabled {get=>Item.Enabled;set{if(Item.Enabled==value)return;Item.Enabled=value;Raise();EnabledChanged?.Invoke(this);}}
    public event Action<TaskItemViewModel>? EnabledChanged;
    public TaskStepStatus Status {get=>status;set{if(!Set(ref status,value))return;Raise(nameof(StatusText));Raise(nameof(StatusKind));}}
    public bool HasRun {get=>hasRun;set{Set(ref hasRun,value);Raise(nameof(StatusText));Raise(nameof(StatusKind));}}
    public bool CompletedToday {get=>completedToday;set{Set(ref completedToday,value);Raise(nameof(StatusText));Raise(nameof(StatusKind));}}
    public string Detail {get=>detail;set=>Set(ref detail,value);}
    /// <summary>Badge text: live status during/after a run, otherwise "done today" or "ready".</summary>
    public string StatusText=>hasRun||status==TaskStepStatus.Running?Text.T("TaskStatus_"+status):completedToday?Text.T("TaskCompletedToday"):Text.T("TaskStatus_Pending");
    /// <summary>connected / working / failed / idle (same values as the session status dots).</summary>
    public string StatusKind=>(hasRun||status==TaskStepStatus.Running?status:completedToday?TaskStepStatus.Pass:TaskStepStatus.Pending) switch
    {TaskStepStatus.Pass=>"connected",TaskStepStatus.Running=>"working",TaskStepStatus.Failed or TaskStepStatus.TimedOut or TaskStepStatus.Cancelled=>"failed",_=>"idle"};
    public string Elapsed=>status==TaskStepStatus.Running&&startedAt!=0?Format(Stopwatch.GetElapsedTime(startedAt)):duration is {} d?Format(d):"";
    public void Start(){startedAt=Stopwatch.GetTimestamp();duration=null;Status=TaskStepStatus.Running;HasRun=true;Detail="";Raise(nameof(Elapsed));}
    public void Finish(TaskStepStatus value,string? text,double? seconds){duration=seconds is {} s?TimeSpan.FromSeconds(s):startedAt!=0?Stopwatch.GetElapsedTime(startedAt):null;startedAt=0;Status=value;HasRun=true;Detail=text??"";Raise(nameof(Elapsed));}
    public void ResetRun(){startedAt=0;duration=null;hasRun=false;Status=TaskStepStatus.Pending;Detail="";Raise(nameof(HasRun));Raise(nameof(StatusText));Raise(nameof(StatusKind));Raise(nameof(Elapsed));}
    public void Tick(){if(status==TaskStepStatus.Running)Raise(nameof(Elapsed));}
    public void Replace(TaskQueueItem value){Item=value;foreach(string n in new[]{nameof(Id),nameof(Name),nameof(ToolLabel),nameof(Subtitle),nameof(Enabled)})Raise(n);}
    public void OnLanguage(){Raise(nameof(ToolLabel));Raise(nameof(Subtitle));Raise(nameof(StatusText));}
    static string Format(TimeSpan t)=>t.TotalHours>=1?t.ToString(@"h\:mm\:ss"):t.ToString(@"m\:ss");
    new bool Set<T>(ref T field,T value,[System.Runtime.CompilerServices.CallerMemberName]string? name=null){if(EqualityComparer<T>.Default.Equals(field,value))return false;base.Set(ref field,value,name);return true;}
}

public sealed record TaskTemplateOption(string Id,string Key) {public string Name=>Text.T(Key);}
public sealed record TaskTargetOption(string Id,string Name);
/// <summary>Account picker entry. The id never changes; the label is updated in place (placeholder → real label, language change),
/// so the ComboBox never loses its selected item.</summary>
public sealed class AccountOption(string id,string name) : ObservableObject
{
    string name=name;
    public string Id {get;}=id;
    public string Name {get=>name;set=>Set(ref name,value??"");}
    public override string ToString()=>Name;
}

/// <summary>Tasks page: a manual queue of tool runs. Nothing runs without Start queue / Run step: no timers, no schedule.</summary>
public sealed class TasksViewModel : ObservableObject,IAsyncDisposable,ITaskCompanionHost
{
    public const int MaxLogLines=1000;
    readonly TaskQueueStore store;readonly FileLog log;readonly UserDialogs dialogs;
    readonly Func<string,RdpSessionViewModel?> findSession;readonly Func<IEnumerable<(string Id,string Name)>> connections;
    readonly Dispatcher dispatcher=Dispatcher.CurrentDispatcher;
    readonly DispatcherTimer clock=new(){Interval=TimeSpan.FromSeconds(1)};
    readonly SemaphoreSlim saveGate=new(1,1);
    readonly CancellationTokenSource lifetime=new();
    readonly string logRoot;
    TaskQueueConfiguration config=new();
    TaskItemViewModel? selected;TaskQueueItem draft=TaskTemplates.Create(TaskTemplates.Custom);
    ITaskQueueRunner? runner;Task? runTask;LocalTaskQueueRunner? localCompanion;
    int selectedTab,suppressDraftWrites;bool accountsTried,queueSettingsExpanded;
    bool running,disposed,isNew,editorFeedbackIsError;string status="",runnerState="",argsText="",processesText="",editorFeedback="";
    readonly List<AsyncCommand> commands=[];readonly List<RelayCommand> relays=[];

    public TasksViewModel(TaskQueueStore store,FileLog log,UserDialogs dialogs,Func<string,RdpSessionViewModel?> findSession,Func<IEnumerable<(string Id,string Name)>> connections,string logRoot)
    {
        this.store=store;this.log=log;this.dialogs=dialogs;this.findSession=findSession;this.connections=connections;this.logRoot=logRoot;
        clock.Tick+=(_,_)=>{foreach(var item in Items)item.Tick();};
        AddTemplateCommand=Relay(p=>{if(p is string tool)AddTemplate(tool);return Task.CompletedTask;},_=>!running&&Items.Count<TaskQueueStore.MaxTasks);
        SaveTaskCommand=Command(SaveTaskAsync,()=>!running&&(selected!=null||isNew));
        RevertTaskCommand=Command(()=>{LoadDraft(selected?.Item);return Task.CompletedTask;},()=>!running&&(selected!=null||isNew));
        ApplyTemplateCommand=Command(ApplyTemplate,()=>!running&&(selected!=null||isNew)&&draft.ToolType!=TaskTemplates.Custom&&TaskTemplates.ToolTypes.Contains(draft.ToolType));
        DeleteTaskCommand=Command(DeleteAsync,()=>!running&&selected!=null);
        DuplicateTaskCommand=Command(DuplicateAsync,()=>!running&&selected!=null&&Items.Count<TaskQueueStore.MaxTasks);
        MoveUpCommand=Command(()=>MoveAsync(-1),()=>!running&&selected!=null&&Items.IndexOf(selected)>0);
        MoveDownCommand=Command(()=>MoveAsync(1),()=>!running&&selected!=null&&Items.IndexOf(selected)<Items.Count-1);
        BrowseWorkingDirCommand=Command(()=>{if(dialogs.BrowseFolder(Text.T("TaskWorkingDir"),draft.WorkingDir) is {} dir){draft.WorkingDir=dir;Raise(nameof(Draft));}return Task.CompletedTask;},()=>!running);
        BrowseExecutableCommand=Command(BrowseExecutable,()=>!running);
        BrowseLogCommand=Command(()=>{if(dialogs.BrowseFile(Text.T("TaskCompletionLogPath"),Text.T("TaskLogFilter")+"|*.log;*.txt|*.*|*.*",draft.WorkingDir) is {} file){draft.CompletionLogPath=file;Raise(nameof(Draft));}return Task.CompletedTask;},()=>!running);
        SetTokenCommand=Command(SetTokenAsync,()=>!running);
        ClearTokenCommand=Command(async()=>{config.Runner.EncryptedToken=null;await PersistAsync();RaiseSettings();Status=Text.T("TaskTokenCleared");},()=>!running&&config.Runner.HasToken);
        TestConnectionCommand=Command(TestConnectionAsync,()=>!running);
        StartQueueCommand=Command(()=>StartAsync(null),()=>!running&&Items.Any(i=>i.Enabled));
        RunStepCommand=Command(()=>StartAsync(selected),()=>!running&&selected!=null);
        StopCommand=Command(()=>Control(r=>r.StopAsync(),"TaskStopRequested"),()=>running);
        SkipCommand=Command(()=>Control(r=>r.SkipCurrentAsync(),"TaskSkipRequested"),()=>running);
        ResetTodayCommand=Command(async()=>{TaskQueueStore.ResetToday(config);await PersistAsync();RefreshCompleted();Status=Text.T("TaskTodayReset");},()=>!running);
        ClearLogCommand=Command(()=>{LogLines.Clear();return Task.CompletedTask;});
        CopyLogCommand=Command(()=>{CopyLog();return Task.CompletedTask;});
        GameAccounts=new GameAccountsViewModel(this,dialogs);
        GameAccounts.AccountsChanged+=()=>{RaiseAccounts();RefreshAccountLabels();};
    }

    // ---- Game Accounts tab (loaded when shown, or once in the background when a task is bound to an account) ----
    public GameAccountsViewModel GameAccounts {get;}
    public const int LogTab=0,SettingsTab=1,AccountsTab=2;
    /// <summary>0 Execution log (default), 1 Task settings, 2 Game accounts. Selecting a task never changes it.</summary>
    public int SelectedTab
    {
        get=>selectedTab;
        set
        {
            if(selectedTab==value||value<0)return;
            selectedTab=value;Raise();
            if(value==AccountsTab){GameAccounts.SelectGame(draft.GameId);_=GameAccounts.EnsureLoadedAsync();}
        }
    }
    public IRunnerCompanionApi Companion()
    {
        if(config.ExecutionMode==TaskExecutionMode.Local)return runner as LocalTaskQueueRunner??(localCompanion??=new LocalTaskQueueRunner(logRoot));
        return TaskRunnerClient.FromSettings(config.Runner);   // one short-lived connection per call
    }
    bool ITaskCompanionHost.QueueRunning=>running;
    public bool IsLocalMode=>config.ExecutionMode==TaskExecutionMode.Local;
    CancellationToken ITaskCompanionHost.Lifetime=>lifetime.Token;
    /// <summary>Game for the account picker; changing it clears an account of another game.</summary>
    public string DraftGameId
    {
        get=>draft.GameId;
        set
        {
            if(suppressDraftWrites>0||value==null||draft.GameId==value)return;   // null: the ComboBox lost its item, never a user choice
            draft.GameId=value;
            if(GameAccounts.AllAccounts.FirstOrDefault(a=>a.Id==draft.GameAccountId) is {} a&&a.GameId!=draft.GameId)draft.GameAccountId="";
            Raise();RaiseAccounts();LoadAccountsOnce();
        }
    }
    /// <summary>Writes from the picker are ignored while the editor reloads: WPF sets SelectedValue to null when its item is replaced,
    /// which must never clear the saved account (and make an untouched task look edited).</summary>
    public string DraftGameAccountId {get=>draft.GameAccountId;set{if(suppressDraftWrites>0||value==null||draft.GameAccountId==value)return;draft.GameAccountId=value;Raise();}}
    /// <summary>"Don't switch" plus the saved accounts of the task's game; an id that is not (yet) known stays selectable.
    /// One collection, updated in place, so the ComboBox keeps its selection.</summary>
    public ObservableCollection<AccountOption> AccountOptions {get;}=[];
    /// <summary>Matches entries by id (ordinal): an existing entry is renamed and moved in place, never removed and recreated,
    /// so the picker keeps the selected account when the async account list arrives (placeholder "Unknown (id)" → "yan").</summary>
    void SyncAccountOptions()
    {
        var want=new List<(string Id,string Name)>{("",Text.T("TaskAccountNone"))};
        want.AddRange(GameAccounts.AllAccounts.Where(a=>a.GameId==draft.GameId).Select(a=>(a.Id,a.Label)));
        if(draft.GameAccountId.Length>0&&want.All(o=>!string.Equals(o.Id,draft.GameAccountId,StringComparison.Ordinal)))want.Add((draft.GameAccountId,Text.F("TaskAccountUnknown",draft.GameAccountId)));
        suppressDraftWrites++;
        try
        {
            for(int i=0;i<want.Count;i++)
            {
                int at=-1;
                for(int k=i;k<AccountOptions.Count;k++)if(string.Equals(AccountOptions[k].Id,want[i].Id,StringComparison.Ordinal)){at=k;break;}
                if(at<0){AccountOptions.Insert(i,new AccountOption(want[i].Id,want[i].Name));continue;}
                if(at!=i)AccountOptions.Move(at,i);
                AccountOptions[i].Name=want[i].Name;
            }
            while(AccountOptions.Count>want.Count)AccountOptions.RemoveAt(AccountOptions.Count-1);
            Raise(nameof(DraftGameAccountId));   // re-select after the list changed
        }
        finally {suppressDraftWrites--;}
    }
    public string AccountHint=>GameRegistrySpec.Find(draft.GameId)==null?Text.T("TaskAccountNeedGame")
        :GameAccounts.AllAccounts.Any(a=>a.GameId==draft.GameId)?Text.T("TaskAccountHelp"):Text.T("TaskAccountEmptyHint");
    void RaiseAccounts(){SyncAccountOptions();Raise(nameof(AccountHint));}
    /// <summary>The account picker needs the list: fetch it once per mode/runner settings (in the background, errors only in the tab).</summary>
    void LoadAccountsOnce()
    {
        if(accountsTried||GameAccounts.IsLoaded||GameRegistrySpec.Find(draft.GameId)==null)return;
        accountsTried=true;_=GameAccounts.EnsureLoadedAsync();
    }
    void CompanionTargetChanged(){accountsTried=false;GameAccounts.Reset();}
    AsyncCommand Command(Func<Task> run,Func<bool>? enabled=null){var c=new AsyncCommand(run,enabled);commands.Add(c);return c;}
    RelayCommand Relay(Func<object?,Task> run,Func<object?,bool>? enabled=null){var c=new RelayCommand(run,enabled);relays.Add(c);return c;}

    public ObservableCollection<TaskItemViewModel> Items {get;}=[];
    public ObservableCollection<string> LogLines {get;}=[];
    public TaskTemplateOption[] Templates {get;}=TaskTemplates.ToolTypes.Select(t=>new TaskTemplateOption(t,"TaskTemplate_"+t)).ToArray();
    public LocalizedOption[] ExecutionModes {get;}=[new("runner","TaskModeRunner"),new("local","TaskModeLocal")];
    public LocalizedOption[] CompletionModes {get;}=[new("process_exit","TaskCompletionProcessExit"),new("log_pattern","TaskCompletionLogPattern")];
    public LocalizedOption[] ToolTypes {get;}=TaskTemplates.ToolTypes.Select(t=>new LocalizedOption(t,"TaskTool_"+t)).ToArray();
    public LocalizedOption[] GameIds {get;}=TaskTemplates.GameIds.Select(g=>new LocalizedOption(g,"TaskGame_"+(g.Length==0?"none":g))).ToArray();
    public IReadOnlyList<TaskTargetOption> TargetConnections=>[new("",Text.T("TaskTargetNone")),..connections().Select(c=>new TaskTargetOption(c.Id,c.Name))];
    public string? LoadError=>store.LoadError;

    public RelayCommand AddTemplateCommand {get;}
    public AsyncCommand SaveTaskCommand {get;}public AsyncCommand RevertTaskCommand {get;}public AsyncCommand ApplyTemplateCommand {get;}public AsyncCommand DeleteTaskCommand {get;}public AsyncCommand DuplicateTaskCommand {get;}
    public AsyncCommand MoveUpCommand {get;}public AsyncCommand MoveDownCommand {get;}
    public AsyncCommand BrowseWorkingDirCommand {get;}public AsyncCommand BrowseExecutableCommand {get;}public AsyncCommand BrowseLogCommand {get;}
    public AsyncCommand SetTokenCommand {get;}public AsyncCommand ClearTokenCommand {get;}public AsyncCommand TestConnectionCommand {get;}
    public AsyncCommand StartQueueCommand {get;}public AsyncCommand RunStepCommand {get;}public AsyncCommand StopCommand {get;}public AsyncCommand SkipCommand {get;}
    public AsyncCommand ResetTodayCommand {get;}public AsyncCommand ClearLogCommand {get;}
    /// <summary>Copies every task log line (oldest first) to the clipboard.</summary>
    public AsyncCommand CopyLogCommand {get;}
    void CopyLog()
    {
        if(LogLines.Count==0){Status=Text.T("TaskLogEmpty");return;}
        try {System.Windows.Clipboard.SetText(string.Join(Environment.NewLine,LogLines));Status=Text.F("TaskLogCopied",LogLines.Count);}
        catch(System.Runtime.InteropServices.ExternalException e){Status=Text.F("TaskRunnerError",e.Message);}
    }
    /// <summary>After the runner answered (test or a runner-mode run), fetch the account labels once in the background.</summary>
    void AutoLoadAccounts(){if(!disposed&&!GameAccounts.IsLoaded&&!GameAccounts.IsBusy)_=GameAccounts.EnsureLoadedAsync();}

    public bool IsRunning {get=>running;private set{if(running==value)return;running=value;Raise();Raise(nameof(CanEdit));RefreshCommands();if(value)clock.Start();else clock.Stop();GameAccounts.OnRunningChanged();}}
    public bool CanEdit=>!running;
    public string Status {get=>status;set=>Set(ref status,value);}
    /// <summary>Shown right under the editor's Save button so a validation error cannot be missed.</summary>
    public string EditorFeedback {get=>editorFeedback;private set{Set(ref editorFeedback,value);Raise(nameof(HasEditorFeedback));}}
    public bool EditorFeedbackIsError {get=>editorFeedbackIsError;private set=>Set(ref editorFeedbackIsError,value);}
    public bool HasEditorFeedback=>editorFeedback.Length>0;
    void Feedback(string text,bool error){EditorFeedbackIsError=error;EditorFeedback=text;}
    public string RunnerState {get=>runnerState;set=>Set(ref runnerState,value);}
    /// <summary>Queue and companion runner settings; opened automatically while the runner still needs a token.</summary>
    public bool QueueSettingsExpanded {get=>queueSettingsExpanded;set=>Set(ref queueSettingsExpanded,value);}
    public bool NeedsRunnerSetup=>IsRunnerMode&&!config.Runner.HasToken;
    public bool HasSelection=>selected!=null||isNew;
    public bool NoSelection=>!HasSelection;

    // ---- queue settings (saved as they change; locked while running) ----
    public string ExecutionMode {get=>config.ExecutionMode==TaskExecutionMode.Local?"local":"runner";set{if(running)return;var mode=value=="local"?TaskExecutionMode.Local:TaskExecutionMode.Runner;if(config.ExecutionMode==mode)return;config.ExecutionMode=mode;SaveSettings();CompanionTargetChanged();}}
    public bool IsRunnerMode=>config.ExecutionMode==TaskExecutionMode.Runner;
    public string RunnerHost {get=>config.Runner.Host;set{if(running||value==config.Runner.Host)return;try{TaskQueueStore.ValidateRunnerHost(value?.Trim());}catch(InvalidDataException){Status=Text.T("TaskRunnerHostInvalid");Raise();return;}config.Runner.Host=value!.Trim();SaveSettings();CompanionTargetChanged();}}
    public int RunnerPort {get=>config.Runner.Port;set{if(running||value==config.Runner.Port)return;if(value is <1 or >65535){Status=Text.T("TaskRunnerPortInvalid");Raise();return;}config.Runner.Port=value;SaveSettings();CompanionTargetChanged();}}
    public string TargetConnectionId {get=>config.TargetConnectionId;set{if(running||value==config.TargetConnectionId)return;config.TargetConnectionId=value??"";SaveSettings();}}
    public bool SkipCompletedToday {get=>config.SkipCompletedToday;set{if(running||value==config.SkipCompletedToday)return;config.SkipCompletedToday=value;SaveSettings();}}
    public bool StopOnFailure {get=>config.StopOnFailure;set{if(running||value==config.StopOnFailure)return;config.StopOnFailure=value;SaveSettings();}}
    public bool AutoViewOnly {get=>config.AutoViewOnly;set{if(running||value==config.AutoViewOnly)return;config.AutoViewOnly=value;SaveSettings();}}
    public int KillGraceSeconds {get=>config.KillGraceSeconds;set{if(running||value==config.KillGraceSeconds)return;if(value is <0 or >300){Status=Text.T("TaskKillGraceInvalid");Raise();return;}config.KillGraceSeconds=value;SaveSettings();}}
    public string TokenState=>Text.T(config.Runner.HasToken?"TaskTokenSaved":"TaskTokenMissing");
    void SaveSettings(){RaiseSettings();_=PersistAsync();}
    void RaiseSettings(){foreach(string n in new[]{nameof(ExecutionMode),nameof(IsRunnerMode),nameof(RunnerHost),nameof(RunnerPort),nameof(TargetConnectionId),nameof(SkipCompletedToday),nameof(StopOnFailure),nameof(AutoViewOnly),nameof(KillGraceSeconds),nameof(TokenState),nameof(NeedsRunnerSetup)})Raise(n);
        if(NeedsRunnerSetup)QueueSettingsExpanded=true;
        RefreshCommands();}

    // ---- editor ----
    public TaskItemViewModel? SelectedItem
    {
        get=>selected;
        set
        {
            if(selected==value)return;
            if(running||(value!=null&&!ConfirmDiscardDraft())){dispatcher.BeginInvoke(()=>Raise(nameof(SelectedItem)));return;}   // deferred: the ListBox re-reads the kept row
            selected=value;isNew=false;LoadDraft(value?.Item);Raise();Raise(nameof(HasSelection));Raise(nameof(NoSelection));RefreshCommands();
        }
    }
    public TaskQueueItem Draft=>draft;
    public string DraftToolType {get=>draft.ToolType;set{if(suppressDraftWrites>0||value==null||draft.ToolType==value)return;draft.ToolType=value;Raise();RefreshCommands();}}
    public string CompletionMode {get=>draft.CompletionMode==TaskCompletionMode.LogPattern?"log_pattern":"process_exit";set{if(suppressDraftWrites>0||value==null)return;draft.CompletionMode=value=="log_pattern"?TaskCompletionMode.LogPattern:TaskCompletionMode.ProcessExit;Raise();Raise(nameof(IsLogPattern));}}
    public bool IsLogPattern=>draft.CompletionMode==TaskCompletionMode.LogPattern;
    /// <summary>One argument per line (passed verbatim; no shell).</summary>
    public string ArgsText {get=>argsText;set=>Set(ref argsText,value??"");}
    /// <summary>Comma- or line-separated image names, e.g. StarRail.exe.</summary>
    public string ProcessesText {get=>processesText;set=>Set(ref processesText,value??"");}
    /// <summary>A new draft that was never saved, or edits that differ from the saved task.</summary>
    public bool IsDraftDirty
    {
        get
        {
            if(isNew)return true;
            return selected!=null&&!TaskQueueStore.SameTask(BuildItem(),selected.Item);
        }
    }
    /// <summary>True when there is nothing to lose or the user agreed to drop the unsaved draft/edits.</summary>
    bool ConfirmDiscardDraft()=>!IsDraftDirty||dialogs.Confirm(Text.T("TaskDiscardDraft"));
    /// <summary>The editor's current content as a task (same normalization as Save).</summary>
    TaskQueueItem BuildItem()
    {
        var item=draft.Copy();
        item.Name=item.Name.Trim();item.WorkingDir=item.WorkingDir.Trim();item.Executable=item.Executable.Trim();
        item.Args=argsText.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries).Select(a=>a.Trim()).Where(a=>a.Length>0).ToList();
        item.GameProcessNames=processesText.Split([',',';','\r','\n'],StringSplitOptions.RemoveEmptyEntries).Select(n=>n.Trim()).Where(n=>n.Length>0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return item;
    }
    void LoadDraft(TaskQueueItem? item)
    {
        EditorFeedback="";
        suppressDraftWrites++;   // bindings re-read the new draft; nothing they write back during this is an edit
        try
        {
            draft=item?.Copy()??TaskTemplates.Create(TaskTemplates.Custom);
            argsText=string.Join(Environment.NewLine,draft.Args);processesText=string.Join(", ",draft.GameProcessNames);
            foreach(string n in new[]{nameof(Draft),nameof(DraftToolType),nameof(ArgsText),nameof(ProcessesText),nameof(CompletionMode),nameof(IsLogPattern),nameof(DraftGameId)})Raise(n);
            RaiseAccounts();
        }
        finally {suppressDraftWrites--;}
        if(item!=null||isNew)LoadAccountsOnce();
    }
    void AddTemplate(string tool)
    {
        if(!ConfirmDiscardDraft())return;
        var item=TaskTemplates.Create(tool,config.Tasks.Select(t=>t.Id),Text.T("TaskTemplate_"+tool));
        item.Name=TaskTemplates.UniqueName(item.Name,config.Tasks.Select(t=>t.Name));
        // Second task for the same tool (another game account): start from the folder that already works.
        var sibling=config.Tasks.FirstOrDefault(t=>t.ToolType==tool&&!string.IsNullOrWhiteSpace(t.WorkingDir));
        if(sibling!=null)item.WorkingDir=sibling.WorkingDir;
        selected=null;isNew=true;Raise(nameof(SelectedItem));LoadDraft(item);Raise(nameof(HasSelection));Raise(nameof(NoSelection));RefreshCommands();
        SelectedTab=SettingsTab;
        Status=Text.T(sibling!=null?"TaskNewDraftPrefilled":"TaskNewDraft");
    }
    /// <summary>Saved copy of the selected task right below it, for another account of the same game (account left empty on purpose).</summary>
    async Task DuplicateAsync()
    {
        if(selected==null||!ConfirmDiscardDraft())return;
        int index=config.Tasks.FindIndex(t=>t.Id==selected.Id);
        if(index<0)return;
        var copy=TaskTemplates.Duplicate(config.Tasks[index],config.Tasks);
        var next=config with {Tasks=[..config.Tasks]};
        next.Tasks.Insert(index+1,copy);
        try {TaskQueueStore.Validate(next);}
        catch(InvalidDataException e){Status=Text.F("TaskInvalid",e.Message);Feedback(Status,true);return;}
        var previous=config.Tasks;
        config.Tasks=next.Tasks;
        if(!await PersistAsync()){config.Tasks=previous;return;}
        int row=Items.IndexOf(selected);
        var item=Track(new TaskItemViewModel(copy));
        Items.Insert(row<0?Items.Count:row+1,item);
        selected=item;isNew=false;Raise(nameof(SelectedItem));Raise(nameof(HasSelection));Raise(nameof(NoSelection));LoadDraft(copy);
        RefreshAccountLabels();RefreshCompleted();RefreshCommands();
        SelectedTab=SettingsTab;
        Status=Text.F("TaskDuplicated",copy.Name);Feedback(Status,false);
    }
    /// <summary>Puts the tool template's launch settings into the editor (folder, name, timeout and account are kept). Nothing is saved until Save.</summary>
    Task ApplyTemplate()
    {
        LoadDraft(TaskTemplates.ApplyDefaults(draft));
        Status=Text.T("TaskTemplateApplied");return Task.CompletedTask;
    }
    async Task SaveTaskAsync()
    {
        var item=BuildItem();
        try {TaskQueueStore.ValidateItem(item);}
        catch(InvalidDataException e){Status=Text.F("TaskInvalid",e.Message);Feedback(Status,true);return;}
        var next=config with {Tasks=[..config.Tasks]};
        int index=selected==null?-1:next.Tasks.FindIndex(t=>t.Id==selected.Id);
        if(index>=0)next.Tasks[index]=item;else next.Tasks.Add(item);
        try {TaskQueueStore.Validate(next);}
        catch(InvalidDataException e){Status=Text.F("TaskInvalid",e.Message);Feedback(Status,true);return;}
        config.Tasks=next.Tasks;
        if(!await PersistAsync()){Feedback(Status,true);return;}
        if(selected!=null&&index>=0)selected.Replace(item);
        else {var row=Track(new TaskItemViewModel(item));Items.Add(row);selected=row;isNew=false;Raise(nameof(SelectedItem));}
        LoadDraft(item);RefreshCompleted();RefreshAccountLabels();RefreshCommands();Status=Text.F("TaskSaved",item.Name);
    }
    async Task DeleteAsync()
    {
        if(selected==null||!dialogs.Confirm(Text.F("TaskConfirmDelete",selected.Name)))return;
        config.Tasks.RemoveAll(t=>t.Id==selected.Id);config.CompletedTaskIds.Remove(selected.Id);
        Items.Remove(selected);selected=null;isNew=false;Raise(nameof(SelectedItem));Raise(nameof(HasSelection));Raise(nameof(NoSelection));LoadDraft(null);
        await PersistAsync();RefreshCommands();
    }
    async Task MoveAsync(int delta)
    {
        if(selected==null)return;
        int from=Items.IndexOf(selected),to=from+delta;if(to<0||to>=Items.Count)return;
        Items.Move(from,to);var item=config.Tasks[from];config.Tasks.RemoveAt(from);config.Tasks.Insert(to,item);
        await PersistAsync();RefreshCommands();
    }
    Task BrowseExecutable()
    {
        if(dialogs.BrowseFile(Text.T("TaskExecutable"),Text.T("TaskExecutableFilter")+"|*.exe;*.bat;*.cmd;*.ps1;*.py",draft.WorkingDir) is not {} file)return Task.CompletedTask;
        string? dir=Path.GetDirectoryName(file);
        if(string.IsNullOrWhiteSpace(draft.WorkingDir)&&dir!=null)draft.WorkingDir=dir;
        draft.Executable=dir!=null&&string.Equals(Path.GetFullPath(dir).TrimEnd('\\'),SafeFull(draft.WorkingDir),StringComparison.OrdinalIgnoreCase)?Path.GetFileName(file):file;
        Raise(nameof(Draft));return Task.CompletedTask;
    }
    static string SafeFull(string path){try{return Path.GetFullPath(path).TrimEnd('\\');}catch(Exception e) when(e is ArgumentException or NotSupportedException or PathTooLongException){return path;}}
    TaskItemViewModel Track(TaskItemViewModel row){row.EnabledChanged+=OnEnabledChanged;return row;}
    void OnEnabledChanged(TaskItemViewModel row)
    {
        if(running){row.Replace(row.Item with {Enabled=!row.Item.Enabled});return;}
        var saved=config.Tasks.FirstOrDefault(t=>t.Id==row.Id);if(saved!=null)saved.Enabled=row.Item.Enabled;
        if(selected==row){draft.Enabled=row.Item.Enabled;Raise(nameof(Draft));}
        _=PersistAsync();RefreshCommands();
    }

    // ---- token / connection ----
    Task SetTokenAsync()
    {
        char[]? secret=dialogs.Password(Text.T("TaskSetToken"),Text.T("TaskTokenPrompt"));
        if(secret==null)return Task.CompletedTask;
        try
        {
            if(!TaskRunnerProtocol.IsValidToken(secret)){Status=Text.T("TaskTokenInvalid");return Task.CompletedTask;}
            config.Runner.EncryptedToken=CredentialVault.Protect(secret,CredentialVault.TaskRunnerTokenPurpose);
        }
        finally {Array.Clear(secret);}
        RaiseSettings();Status=Text.T("TaskTokenStored");CompanionTargetChanged();
        return PersistAsync();
    }
    async Task TestConnectionAsync()
    {
        RunnerState=Text.T("TaskTesting");
        try
        {
            await using var probe=CreateRunner();
            var state=await Task.Run(()=>probe.PingAsync(lifetime.Token));
            RunnerState=Text.F("TaskRunnerOk",state.SessionId?.ToString()??"?",Text.T(state.Admin?"Yes":"No"),Text.T(state.Running?"TaskRunnerBusy":"TaskRunnerIdle"));
            AutoLoadAccounts();
        }
        catch(TaskRunnerException e){RunnerState=Describe(e);}
        catch(OperationCanceledException){}
    }
    ITaskQueueRunner CreateRunner()=>config.ExecutionMode==TaskExecutionMode.Local?new LocalTaskQueueRunner(logRoot):TaskRunnerClient.FromSettings(config.Runner);
    static string Describe(TaskRunnerException e)=>e.Kind switch
    {
        TaskRunnerFailure.NoToken=>Text.F("TaskRunnerNoToken",e.Message),TaskRunnerFailure.Unreachable or TaskRunnerFailure.Timeout=>Text.F("TaskRunnerUnreachable",e.Message),
        TaskRunnerFailure.Rejected=>Text.T("TaskRunnerRejected"),TaskRunnerFailure.Busy=>Text.T("TaskRunnerAlreadyRunning"),_=>Text.F("TaskRunnerError",e.Message)
    };

    // ---- running ----
    async Task StartAsync(TaskItemViewModel? only)
    {
        if(running||disposed)return;
        string today=TaskQueueStore.Today();
        IReadOnlyList<TaskQueueItem> tasks=only!=null?[only.Item.Copy()]:TaskQueueStore.Runnable(config,today).Select(t=>t.Copy()).ToArray();
        if(tasks.Count==0){Status=Text.T(config.Tasks.Any(t=>t.Enabled)?"TaskAllDoneToday":"TaskNothingEnabled");return;}
        ITaskQueueRunner active;
        try {active=CreateRunner();}
        catch(TaskRunnerException e){Status=Describe(e);return;}
        string runId=TaskRunnerProtocol.NewRunId();
        var snapshot=config with {Runner=config.Runner with {},Tasks=[..tasks]};
        foreach(var row in Items)if(tasks.Any(t=>t.Id==row.Id))row.ResetRun();
        runner=active;IsRunning=true;SelectedTab=LogTab;
        // View-only for the bound session while tools run; restored only if this queue set it.
        RdpSessionViewModel? session=config.AutoViewOnly&&config.TargetConnectionId.Length>0?findSession(config.TargetConnectionId):null;
        bool lockedByQueue=session!=null&&!session.IsViewOnly;
        if(lockedByQueue)session!.IsViewOnly=true;
        Append($"▶ {Text.F("TaskRunStarted",tasks.Count,Text.T(config.ExecutionMode==TaskExecutionMode.Local?"TaskModeLocal":"TaskModeRunner"))}");
        log.Write("Info","Tasks",$"run {runId} started: {tasks.Count} task(s), mode {ExecutionMode}");
        Status=Text.T("TaskRunning");
        bool runnerMode=config.ExecutionMode==TaskExecutionMode.Runner;
        if(runnerMode)AutoLoadAccounts();
        try
        {
            runTask=Task.Run(()=>active.RunAsync(runId,snapshot,tasks,e=>dispatcher.BeginInvoke(()=>OnEvent(e,today)),lifetime.Token));
            var result=await (Task<TaskRunResult>)runTask;
            await dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background);   // drain queued events first
            Status=Text.F("TaskRunFinished",Text.T("TaskOverall_"+result.Overall));
            Append($"■ {Status}"+(result.Detail is {Length:>0} d?$" ({d})":""));
            log.Write(result.Overall is "PASS" or "SKIPPED"?"Info":"Warning","Tasks",$"run {runId} finished: {result.Overall}");
        }
        catch(TaskRunnerException e){Status=Describe(e);Append("✕ "+Status);log.Write("Warning","Tasks",$"run {runId} not started: {e.Kind}");}
        catch(OperationCanceledException){Status=Text.T("TaskStopRequested");}
        catch(Exception e) when(e is IOException or InvalidDataException or System.Net.Sockets.SocketException){Status=Text.F("TaskRunnerError",e.Message);Append("✕ "+Status);log.Write("Error","Tasks",$"run {runId} failed: {e.Message}",e.HResult);}
        finally
        {
            if(lockedByQueue&&session!=null&&session.IsViewOnly)session.IsViewOnly=false;
            foreach(var row in Items)if(row.Status==TaskStepStatus.Running)row.Finish(TaskStepStatus.Cancelled,Text.T("TaskRunEndedUnexpectedly"),null);
            runner=null;runTask=null;
            try {await active.DisposeAsync();}catch(Exception e) when(e is IOException or ObjectDisposedException){}
            if(!disposed){IsRunning=false;await PersistAsync();RefreshCompleted();if(runnerMode)AutoLoadAccounts();}
        }
    }
    void OnEvent(TaskRunEvent e,string today)
    {
        if(disposed)return;
        var row=e.StepId==null?null:Items.FirstOrDefault(i=>i.Id==e.StepId);
        switch(e.Type)
        {
            case TaskRunEvent.StepStarted:row?.Start();Append($"[{row?.Name??e.StepId}] {Text.T("TaskStatus_Running")}");break;
            case TaskRunEvent.StepLog:if(e.Line!=null)Append($"[{row?.Name??e.StepId}] {e.Line}");break;
            case TaskRunEvent.StepFinished:
                var value=e.Status??TaskStepStatus.Failed;
                row?.Finish(value,e.Detail,e.DurationSeconds);
                if(value==TaskStepStatus.Pass&&e.StepId!=null&&config.Tasks.Any(t=>t.Id==e.StepId)){TaskQueueStore.MarkCompleted(config,e.StepId,today);_=PersistAsync();}
                Append($"[{row?.Name??e.StepId}] {Text.T("TaskStatus_"+value)}"+(e.Detail is {Length:>0} d?$" — {d}":""));
                break;
        }
    }
    async Task Control(Func<ITaskQueueRunner,Task> action,string key)
    {
        if(runner is not {} active)return;
        Status=Text.T(key);Append("… "+Status);
        try {await Task.Run(()=>action(active));}
        catch(TaskRunnerException e){Status=Describe(e);}
        catch(Exception e) when(e is IOException or ObjectDisposedException or System.Net.Sockets.SocketException){Status=Text.F("TaskRunnerError",e.Message);}
    }
    void Append(string line)
    {
        LogLines.Add(TaskRunnerProtocol.Cut($"{DateTime.Now:HH:mm:ss} {line}",TaskRunnerProtocol.MaxLogLine+32));
        while(LogLines.Count>MaxLogLines)LogLines.RemoveAt(0);
    }
    void RefreshAccountLabels()
    {
        foreach(var row in Items)
        {
            string id=row.Item.GameAccountId;
            row.AccountLabel=id.Length==0?"":GameAccounts.AllAccounts.FirstOrDefault(a=>a.Id==id)?.Label??id;
        }
    }
    void RefreshCompleted(){string today=TaskQueueStore.Today();foreach(var row in Items)row.CompletedToday=TaskQueueStore.IsCompletedToday(config,row.Id,today);}
    void RefreshCommands(){foreach(var c in commands)c.Refresh();foreach(var r in relays)r.Refresh();}

    // ---- persistence / lifecycle ----
    public async Task LoadAsync(CancellationToken token=default)
    {
        config=await store.LoadAsync(token);
        if(store.LoadError!=null){Status=Text.F("TaskLoadFailed",store.LoadError);log.Write("Warning","Tasks","tasks.json could not be loaded; a backup copy was kept");}
        Items.Clear();foreach(var item in config.Tasks)Items.Add(Track(new TaskItemViewModel(item)));
        // Phase 6D: the first task is selected on load (a clean draft: IsDraftDirty stays false).
        selected=Items.FirstOrDefault();isNew=false;LoadDraft(selected?.Item);Raise(nameof(SelectedItem));Raise(nameof(HasSelection));Raise(nameof(NoSelection));RaiseSettings();RefreshCompleted();Raise(nameof(TargetConnections));RefreshCommands();
        RefreshAccountLabels();
        // Bound accounts: fetch their labels once in the background (an offline runner only leaves a note in the Game accounts tab).
        if(config.Tasks.Any(t=>t.GameAccountId.Length>0)&&!accountsTried){accountsTried=true;_=GameAccounts.EnsureLoadedAsync();}
    }
    async Task<bool> PersistAsync()
    {
        if(disposed)return false;
        await saveGate.WaitAsync();
        try {await store.SaveAsync(config);return true;}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidDataException)
        {Status=Text.F("TaskSaveFailed",e.Message);log.Write("Warning","Tasks","tasks.json save failed: "+e.Message,e.HResult);return false;}
        finally {saveGate.Release();}
    }
    public void RefreshConnections()=>Raise(nameof(TargetConnections));
    public void OnLanguage()
    {
        foreach(var o in ExecutionModes.Concat(CompletionModes).Concat(ToolTypes).Concat(GameIds))o.Refresh();
        foreach(var row in Items)row.OnLanguage();
        Raise(nameof(Templates));Raise(nameof(TargetConnections));Raise(nameof(TokenState));
        GameAccounts.OnLanguage();RaiseAccounts();
    }
    /// <summary>Sanitized summary for diagnostics: counts and modes only; no paths, names, tokens or ciphertext.</summary>
    public object DiagnosticSummary()=>new{Mode=ExecutionMode,Tasks=config.Tasks.Count,Enabled=config.Tasks.Count(t=>t.Enabled),Tools=config.Tasks.Select(t=>t.ToolType).ToArray(),
        CompletionModes=config.Tasks.Select(t=>CompletionText(t.CompletionMode)).ToArray(),RunnerLoopback=true,RunnerPort=config.Runner.Port,RunnerTokenSet=config.Runner.HasToken,
        Running=running,LastStatuses=Items.Where(i=>i.HasRun).Select(i=>TaskRunEvent.Wire(i.Status)).ToArray(),CompletedToday=config.CompletedDate==TaskQueueStore.Today()?config.CompletedTaskIds.Count:0};
    static string CompletionText(TaskCompletionMode m)=>m==TaskCompletionMode.LogPattern?"log_pattern":"process_exit";
    /// <summary>Stops a running queue (process trees are closed by the runner) and waits briefly for it to end.</summary>
    public async ValueTask DisposeAsync()
    {
        if(disposed)return;
        clock.Stop();
        if(runner is {} active)
        {
            try {await Task.Run(()=>active.StopAsync()).WaitAsync(TimeSpan.FromSeconds(5));}
            catch(Exception e) when(e is TimeoutException or TaskRunnerException or IOException or ObjectDisposedException or System.Net.Sockets.SocketException){}
            lifetime.Cancel();
            if(runTask is {} pending)
                try {await pending.WaitAsync(TimeSpan.FromSeconds(Math.Clamp(config.KillGraceSeconds+10,10,60)));}
                catch(Exception e) when(e is TimeoutException or OperationCanceledException or TaskRunnerException or IOException or System.Net.Sockets.SocketException or InvalidDataException){}
        }
        disposed=true;lifetime.Cancel();
        await saveGate.WaitAsync();saveGate.Release();
        lifetime.Dispose();
    }
}
