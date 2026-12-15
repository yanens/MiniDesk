using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Data;
using System.Windows.Threading;
using MiniDesk.App.Services;
using MiniDesk.Core;
using MiniDesk.Core.Connections;
using MiniDesk.Core.Localization;
using MiniDesk.Core.Monitoring;
using MiniDesk.Core.Sessions;
using MiniDesk.Core.Settings;
using MiniDesk.Core.Tasks;
using MiniDesk.Windows.Rdp;
namespace MiniDesk.App.ViewModels;

public sealed class MainViewModel : ObservableObject,IAsyncDisposable,IProductHost
{
    readonly FileLog log;readonly UserDialogs dialogs;readonly WorkbenchContext context;
    readonly Dispatcher dispatcher=Dispatcher.CurrentDispatcher;
    readonly CancellationTokenSource lifetime=new();
    readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromSeconds(5)};
    readonly ProcessSampler sampler=new();
    readonly SessionPool<RdpSessionController> pool;
    ConnectionProfile? current;
    bool monitoring,visible=true,disposed;
    string details=Text.T("Ready"),systemInfo=Text.T("NotChecked"),hostResources="--",filter="All",logSearch="";
    LogEntry? selectedLog;
    public MainViewModel(FileLog log,UserDialogs dialogs,ProductSettings settings,ProductSettingsStore settingsStore,AppearanceService appearance,WorkbenchContext context)
    {
        this.log=log;this.dialogs=dialogs;this.context=context;
        string data=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MiniDesk");
        Connections=new(new ConnectionStore(data),log,dialogs);
        pool=new(profile=>new RdpSessionController(profile,SessionLog(profile)),SessionLog);
        Tasks=new(new TaskQueueStore(data),log,dialogs,id=>Sessions.FirstOrDefault(s=>s.Profile.Id==id),()=>Connections.Connections.Select(c=>(c.Id,c.Name)).ToArray(),Path.Combine(data,"task-logs"));
        Product=new(settings,settingsStore,appearance,log,dialogs,SystemSnapshot,SessionSnapshot);Product.Changed+=Refresh;Product.Changed+=OnProductSaved;Text.Current.LanguageChanged+=OnLanguage;
        LogView=CollectionViewSource.GetDefaultView(Logs);LogView.Filter=o=>o is LogEntry row&&(LogFilter=="All"||row.Level==LogFilter)&&(string.IsNullOrWhiteSpace(LogSearch)||$"{row.Module} {row.Message} {row.ErrorCode}".Contains(LogSearch,StringComparison.CurrentCultureIgnoreCase));log.EntryWritten+=OnLog;
        OpenCommand=new(p=>Open(p as ConnectionProfile));
        // Quick connection strip (top bar): acts on CurrentConnection.
        ConnectCurrentCommand=new(_=>Open(CurrentConnection),_=>CurrentConnection!=null);
        SelectConnectionCommand=new(p=>{if(p is ConnectionProfile profile)CurrentConnection=profile;return Task.CompletedTask;});
        DisconnectCurrentCommand=new(_=>{if(CurrentSession is {} s&&s.DisconnectCommand.CanExecute(null))s.DisconnectCommand.Execute(null);return Task.CompletedTask;},_=>CurrentSession?.IsConnected==true);
        EditCurrentCommand=new(_=>{if(CurrentConnection is {} p)EditorRequested?.Invoke(p);return Task.CompletedTask;},_=>CurrentConnection!=null);
        NewConnectionCommand=new(_=>{EditorRequested?.Invoke(null);return Task.CompletedTask;},_=>Connections.CanAdd);
        DuplicateCurrentCommand=new(async _=>{if(CurrentConnection is {} p&&await Connections.DuplicateAsync(p) is {} copy)CurrentConnection=copy;},_=>CurrentConnection!=null&&Connections.CanAdd);
        SetDefaultCurrentCommand=new(async _=>{if(CurrentConnection is {} p)await Connections.SetDefaultAsync(p);RaiseCurrent();},_=>CurrentConnection!=null&&!IsCurrentDefault);
        DeleteCurrentCommand=new(async _=>{if(CurrentConnection is {} p&&await Connections.DeleteAsync(p)!=null)CurrentConnection=Connections.DefaultConnection??Connections.Connections.FirstOrDefault();},_=>CurrentConnection!=null&&Connections.Connections.Count>1);
        OpenSettingsCommand=new(p=>{SettingsRequested?.Invoke(p is int i?i:p is string text&&int.TryParse(text,out int n)?n:0);return Task.CompletedTask;});
        CheckCommand=new(_=>{RefreshSystemInfo();return Task.CompletedTask;});
        ClearLogsCommand=new(_=>{Logs.Clear();return Task.CompletedTask;});
        OpenLogsCommand=new(_=>{Process.Start(new ProcessStartInfo("explorer.exe"){UseShellExecute=true,ArgumentList={log.DirectoryPath}});return Task.CompletedTask;});
        CopyLogCommand=new(_=>{System.Windows.Clipboard.SetText(SelectedLogDetails);return Task.CompletedTask;},_=>SelectedLog!=null);
        DisconnectAllCommand=new(_=>{foreach(var s in Sessions.ToArray())if(s.DisconnectCommand.CanExecute(null))s.DisconnectCommand.Execute(null);return Task.CompletedTask;},_=>Sessions.Any(s=>s.IsConnected));
        Sessions.CollectionChanged+=(_,_)=>{Raise(nameof(HasSessions));RaiseCurrent();Refresh();};
        Connections.ConnectionsChanged+=OnConnectionsChanged;
        timer.Tick+=async(_,_)=>await Tick();
    }
    Func<ConnectionProfile,Action<string>> SessionLog=>profile=>message=>log.Write(message.Contains("failed",StringComparison.OrdinalIgnoreCase)||message.Contains("Exception",StringComparison.OrdinalIgnoreCase)?"Error":"Info",$"RDP/{profile.Name}",message);
    public ProductViewModel Product {get;}
    public ConnectionsViewModel Connections {get;}
    /// <summary>Tasks page: manual tool queue (companion runner or local). Never starts on its own.</summary>
    public TasksViewModel Tasks {get;}
    public ObservableCollection<RdpSessionViewModel> Sessions {get;}=[];
    public bool HasSessions=>Sessions.Count>0;
    /// <summary>Connection shown in the top-bar strip (pill, selector, Edit/More). Starts at the default connection.</summary>
    public ConnectionProfile? CurrentConnection
    {
        get=>current;
        set
        {
            var resolved=value==null?null:Connections.Connections.FirstOrDefault(c=>c.Id==value.Id)??value;
            if(ReferenceEquals(current,resolved))return;
            current=resolved;RaiseCurrent();
        }
    }
    /// <summary>The open standalone window of the strip's connection, if any.</summary>
    public RdpSessionViewModel? CurrentSession=>current==null?null:Sessions.FirstOrDefault(s=>s.Id==current.Id);
    /// <summary>connected | working | failed | idle for the strip's status dot.</summary>
    public string CurrentStatusKind=>CurrentSession?.StatusKind??"idle";
    public string CurrentStatusText=>CurrentSession?.StateLabel??Text.T("StateIdle");
    public string CurrentConnectionName=>current?.Name??"";
    public bool IsCurrentDefault=>current!=null&&current.Id==Connections.DefaultConnection?.Id;
    public bool HasMultipleConnections=>Connections.Connections.Count>1;
    void RaiseCurrent()
    {
        foreach(string name in new[]{nameof(CurrentConnection),nameof(CurrentSession),nameof(CurrentStatusKind),nameof(CurrentStatusText),nameof(CurrentConnectionName),nameof(IsCurrentDefault),nameof(HasMultipleConnections)})Raise(name);
        foreach(var command in new[]{ConnectCurrentCommand,DisconnectCurrentCommand,EditCurrentCommand,NewConnectionCommand,DuplicateCurrentCommand,SetDefaultCurrentCommand,DeleteCurrentCommand})command.Refresh();
    }
    void OnConnectionsChanged()
    {
        Raise(nameof(DefaultConnectionName));Tasks.RefreshConnections();
        // Saved profiles are replaced by new instances: follow the strip's connection by id, else fall back to the default.
        var next=current==null?null:Connections.Connections.FirstOrDefault(c=>c.Id==current.Id);
        current=next??Connections.DefaultConnection??Connections.Connections.FirstOrDefault();
        RaiseCurrent();
    }
    public string DefaultConnectionName=>Connections.DefaultConnectionName;
    public ObservableCollection<LogEntry> Logs {get;}=[];
    public ICollectionView LogView {get;}
    public LocalizedOption[] LogLevels {get;}=[new("All","AllLevels"),new("Debug","DebugLevel"),new("Info","InfoLevel"),new("Warning","WarningLevel"),new("Error","ErrorLevel")];
    public LocalizedOption[] MinimumLogLevels {get;}=[new("Debug","DebugLevel"),new("Info","InfoLevel"),new("Warning","WarningLevel"),new("Error","ErrorLevel")];
    public LocalizedOption[] ModeOptions=>RdpSessionViewModel.SharedModeOptions;
    public string LogSearch {get=>logSearch;set{Set(ref logSearch,value);LogView.Refresh();}}
    public string LogFilter {get=>filter;set{if(value==null)return;Set(ref filter,value);LogView.Refresh();}}
    public LogEntry? SelectedLog {get=>selectedLog;set{Set(ref selectedLog,value);Raise(nameof(SelectedLogDetails));CopyLogCommand.Refresh();}}
    public string SelectedLogDetails=>SelectedLog is {} row?$"{row.Time:O} [{row.Level}] [{row.Module}] {row.Message}"+(row.ErrorCode is {} code?$"\nError={code} (0x{code:X8})":""):Text.T("SelectLogDetails");
    public string Details {get=>details;private set=>Set(ref details,value);}
    public string SystemInfo {get=>systemInfo;private set=>Set(ref systemInfo,value);}
    public string HostResources {get=>hostResources;private set=>Set(ref hostResources,value);}
    public int SamplingSeconds {get=>Product.Settings.Diagnostics.SamplingSeconds;set{Product.Settings.Diagnostics.SamplingSeconds=Math.Clamp(value,2,5);timer.Interval=TimeSpan.FromSeconds(visible?value:5);Raise();}}
    /// <summary>Aggregate state for tray icon: any connected → connected, else any working, else any failed, else idle.</summary>
    public SessionState AggregateState=>Sessions.Any(s=>s.IsConnected)?SessionState.Connected:Sessions.FirstOrDefault(s=>s.IsWorking)?.State??(Sessions.Any(s=>s.State==SessionState.Failed)?SessionState.Failed:SessionState.Idle);
    public string SessionStatus=>Sessions.Count==0?Text.T("NoOpenConnections"):Text.F("ConnectionSummary",Sessions.Count,Sessions.Count(s=>s.IsConnected))+(CurrentSession is {} s?$" · {s.Name}: {s.StateLabel}":"");
    public RelayCommand OpenCommand {get;}public RelayCommand ConnectCurrentCommand {get;}public RelayCommand DisconnectCurrentCommand {get;}public RelayCommand EditCurrentCommand {get;}
    public RelayCommand NewConnectionCommand {get;}public RelayCommand DuplicateCurrentCommand {get;}public RelayCommand SetDefaultCurrentCommand {get;}public RelayCommand DeleteCurrentCommand {get;}
    public RelayCommand OpenSettingsCommand {get;}public RelayCommand SelectConnectionCommand {get;}
    public RelayCommand CheckCommand {get;}public RelayCommand ClearLogsCommand {get;}public RelayCommand OpenLogsCommand {get;}public RelayCommand CopyLogCommand {get;}public RelayCommand DisconnectAllCommand {get;}
    /// <summary>Open the connection editor: a profile to edit, or null for a new connection.</summary>
    public event Action<ConnectionProfile?>? EditorRequested;
    /// <summary>Open (or activate) the Settings window on the given tab: 0 General, 1 Logs &amp; Diagnostics, 2 Updates &amp; About.</summary>
    public event Action<int>? SettingsRequested;
    public async Task InitializeAsync()
    {
        await Connections.LoadAsync(lifetime.Token);Raise(nameof(DefaultConnectionName));
        CurrentConnection=Connections.DefaultConnection??Connections.Connections.FirstOrDefault();
        SamplingSeconds=Product.Settings.Diagnostics.SamplingSeconds;RefreshSystemInfo();
        if(Connections.LoadError!=null)Details=Text.F("ConnectionsLoadFailed",Connections.LoadError);
        await Tasks.LoadAsync(lifetime.Token);
        timer.Start();
        if(Product.Settings.Startup.AutoConnect&&Connections.DefaultConnection is {} profile)await Open(profile);
        if(Product.Settings.Updates.CheckAutomatically&&!string.IsNullOrWhiteSpace(Product.Settings.Updates.Repository))await Product.CheckOnStartupAsync();
    }
    /// <summary>Opens a connection in its own standalone window, or re-activates its existing window (no duplicates per connection ID).</summary>
    public async Task Open(ConnectionProfile? profile)
    {
        if(profile==null||lifetime.IsCancellationRequested)return;
        try
        {
            var current=Connections.Connections.FirstOrDefault(c=>c.Id==profile.Id)??profile;
            var (entry,created)=pool.Open(current);
            var existing=Sessions.FirstOrDefault(s=>s.Id==entry.Id);
            if(!created&&existing!=null){existing.ShowWindow();if(!existing.IsConnected&&!existing.IsWorking)await existing.StartAsync();return;}
            var session=new RdpSessionViewModel(entry,context){ProfileLookup=id=>Connections.Connections.FirstOrDefault(c=>c.Id==id),HotkeyLookup=()=>Product.SavedMouseBridgeHotkey};
            session.CloseRequested+=OnCloseRequested;session.StatusChanged+=OnSessionStatus;session.PlacementChanged+=OnPlacement;
            Sessions.Add(session);
            if(ConnectionStore.NeedsLoopbackHint(current.Host))log.Write("Warning",$"RDP/{current.Name}","localhost/127.0.0.1 is refused by the standard RDP client; use 127.0.0.2 for local multi-account sessions");
            await session.StartAsync();
        }
        catch(Exception e){Details=Text.Error(e);log.Write("Error","Connections",e.Message,e.HResult);}
    }
    /// <summary>The standalone window's X. Connected: Minimize (keep running; the session keeps rendering for background tasks),
    /// Disconnect (never signs out) or Cancel. Not connected: close at once.</summary>
    async void OnCloseRequested(RdpSessionViewModel session)
    {
        if(session.IsConnected)
        {
            switch(dialogs.ConfirmCloseConnected(session.Name))
            {
                case CloseSessionChoice.Minimize:session.MinimizeWindow();return;
                case CloseSessionChoice.Cancel:return;
            }
            if(!Sessions.Contains(session))return;   // closed meanwhile
        }
        try {await CloseSessionAsync(session);}
        catch(Exception e){Details=Text.Error(e);log.Write("Error","Connections",e.Message,e.HResult);}
    }
    async Task CloseSessionAsync(RdpSessionViewModel session)
    {
        session.CloseRequested-=OnCloseRequested;session.StatusChanged-=OnSessionStatus;session.PlacementChanged-=OnPlacement;
        if(!Sessions.Remove(session))return;
        var result=await session.ShutdownAsync(pool);
        if(!result.Success)Details=Text.F("OperationFailed",result.Message);
    }
    void OnSessionStatus(RdpSessionViewModel session){Raise(nameof(SessionStatus));Raise(nameof(AggregateState));DisconnectAllCommand.Refresh();RaiseCurrent();StatusChanged?.Invoke();}
    public event Action? StatusChanged;
    async void OnPlacement(RdpSessionViewModel session,DesktopWindowPlacement placement)=>await Connections.UpdatePlacementAsync(session.Id,placement);
    void RefreshSystemInfo()
    {
        string client;
        try {var path=Path.Combine(Environment.SystemDirectory,"mstscax.dll");client=File.Exists(path)?FileVersionInfo.GetVersionInfo(path).FileVersion??"?":Text.T("Unavailable");}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){client=Text.T("Unavailable");}
        SystemInfo=Text.F("SystemSummary",Environment.OSVersion.VersionString,Environment.Is64BitProcess,RuntimeInformation.FrameworkDescription,client);
    }
    object SystemSnapshot()=>new{Windows=Environment.OSVersion.Version.ToString(),Build=Environment.OSVersion.Version.Build,Architecture=RuntimeInformation.OSArchitecture.ToString(),Runtime=RuntimeInformation.FrameworkDescription,RdpClient=SystemInfo};
    object SessionSnapshot()=>new{Open=Sessions.Count,Sessions=Sessions.Select((s,i)=>new{Index=i,State=s.State.ToString(),s.IsViewOnly,s.ScaleMode}).ToArray(),Tasks=Tasks.DiagnosticSummary()};
    async Task Tick()
    {
        if(monitoring||lifetime.IsCancellationRequested)return;monitoring=true;
        try
        {
            foreach(var session in Sessions)session.Refresh();
            Raise(nameof(SessionStatus));
            if(visible)HostResources=await Task.Run(()=>{using var p=Process.GetCurrentProcess();return Text.F("HostMetrics",p.Id,sampler.Sample(p.Id,p.StartTime.ToUniversalTime().Ticks,p.TotalProcessorTime,Stopwatch.GetTimestamp()),p.WorkingSet64/1048576d);},lifetime.Token);
        }
        catch(OperationCanceledException){}
        catch(Exception e){log.Write("Warning","Monitor",e.Message,e.HResult);}
        finally{monitoring=false;}
    }
    void OnLog(LogEntry entry){if(!visible)return;dispatcher.BeginInvoke(()=>{Logs.Add(entry);while(Logs.Count>600)Logs.RemoveAt(0);});}
    /// <summary>Settings saved: open RDP windows switch to the new 3D mouse shortcut at once.</summary>
    void OnProductSaved(){foreach(var session in Sessions.ToArray())session.RefreshHotkey();}
    void Refresh(){Raise(nameof(SessionStatus));Raise(nameof(AggregateState));DisconnectAllCommand.Refresh();StatusChanged?.Invoke();}
    void OnLanguage()
    {
        foreach(var option in ModeOptions.Concat(LogLevels).Concat(MinimumLogLevels))option.Refresh();
        foreach(var option in RdpSessionViewModel.SharedRemoteKeyOptions)option.Refresh();
        foreach(var session in Sessions)session.OnLanguage();
        Connections.OnLanguage();Tasks.OnLanguage();RefreshSystemInfo();Refresh();RaiseCurrent();Details=Text.T("Ready");
    }
    public void SetVisible(bool value){visible=value;timer.Interval=TimeSpan.FromSeconds(value?SamplingSeconds:5);}
    public void OnResume(){Details=Text.T("WakeDetected");foreach(var session in Sessions)session.Refresh();}
    public void SignalExit()=>lifetime.Cancel();
    /// <summary>Disconnects every open connection (never signs out remote accounts) and releases resources.</summary>
    public async ValueTask DisposeAsync()
    {
        if(disposed)return;disposed=true;timer.Stop();
        try {await Tasks.DisposeAsync();}   // stop a running queue first, while sessions (and view-only restore) still exist
        catch(Exception e){log.Write("Warning","Shutdown",e.Message,e.HResult);}
        lifetime.Cancel();
        log.EntryWritten-=OnLog;Text.Current.LanguageChanged-=OnLanguage;Product.Changed-=Refresh;Product.Changed-=OnProductSaved;
        foreach(var session in Sessions.ToArray())
        {
            try {await CloseSessionAsync(session);}
            catch(Exception e){log.Write("Warning","Shutdown",e.Message,e.HResult);}
        }
        await pool.DisconnectAllAsync(CancellationToken.None);
        Product.Dispose();lifetime.Dispose();
    }
}
