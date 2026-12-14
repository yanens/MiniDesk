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

public sealed class MainViewModel : ObservableObject,IAsyncDisposable
{
    readonly FileLog log;readonly UserDialogs dialogs;readonly WorkbenchContext context;
    readonly Dispatcher dispatcher=Dispatcher.CurrentDispatcher;
    readonly CancellationTokenSource lifetime=new();
    readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromSeconds(5)};
    readonly ProcessSampler sampler=new();
    readonly SessionPool<RdpSessionController> pool;
    RdpSessionViewModel? selectedSession;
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
        Product=new(settings,settingsStore,appearance,log,dialogs,SystemSnapshot,SessionSnapshot);Product.Changed+=Refresh;Text.Current.LanguageChanged+=OnLanguage;
        LauncherView=new ListCollectionView(Connections.Connections);LauncherView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ConnectionProfile.Group)));
        LogView=CollectionViewSource.GetDefaultView(Logs);LogView.Filter=o=>o is LogEntry row&&(LogFilter=="All"||row.Level==LogFilter)&&(string.IsNullOrWhiteSpace(LogSearch)||$"{row.Module} {row.Message} {row.ErrorCode}".Contains(LogSearch,StringComparison.CurrentCultureIgnoreCase));log.EntryWritten+=OnLog;
        OpenCommand=new(p=>Open(p as ConnectionProfile));
        EditCommand=new(p=>{if(p is ConnectionProfile profile){Connections.SelectedConnection=Connections.Connections.FirstOrDefault(c=>c.Id==profile.Id);NavigateRequested?.Invoke(1);}return Task.CompletedTask;});
        NewConnectionCommand=new(_=>{NavigateRequested?.Invoke(1);if(Connections.NewCommand.CanExecute(null))Connections.NewCommand.Execute(null);return Task.CompletedTask;});
        ConnectSelectedCommand=new(_=>Open(Connections.SelectedConnection));
        CheckCommand=new(_=>{RefreshSystemInfo();return Task.CompletedTask;});
        ClearLogsCommand=new(_=>{Logs.Clear();return Task.CompletedTask;});
        OpenLogsCommand=new(_=>{Process.Start(new ProcessStartInfo("explorer.exe"){UseShellExecute=true,ArgumentList={log.DirectoryPath}});return Task.CompletedTask;});
        CopyLogCommand=new(_=>{System.Windows.Clipboard.SetText(SelectedLogDetails);return Task.CompletedTask;},_=>SelectedLog!=null);
        DisconnectAllCommand=new(_=>{foreach(var s in Sessions.ToArray())if(s.DisconnectCommand.CanExecute(null))s.DisconnectCommand.Execute(null);return Task.CompletedTask;},_=>Sessions.Any(s=>s.IsConnected));
        Sessions.CollectionChanged+=(_,_)=>{Raise(nameof(HasSessions));Raise(nameof(ShowLauncher));Refresh();};
        Connections.ConnectionsChanged+=()=>{LauncherView.Refresh();Raise(nameof(DefaultConnectionName));Tasks.RefreshConnections();};
        context.MainFullscreen.Changed+=()=>Raise(nameof(IsImmersive));
        timer.Tick+=async(_,_)=>await Tick();
    }
    Func<ConnectionProfile,Action<string>> SessionLog=>profile=>message=>log.Write(message.Contains("failed",StringComparison.OrdinalIgnoreCase)||message.Contains("Exception",StringComparison.OrdinalIgnoreCase)?"Error":"Info",$"RDP/{profile.Name}",message);
    public ProductViewModel Product {get;}
    public ConnectionsViewModel Connections {get;}
    /// <summary>Tasks page: manual tool queue (companion runner or local). Never starts on its own.</summary>
    public TasksViewModel Tasks {get;}
    public ListCollectionView LauncherView {get;}
    public ObservableCollection<RdpSessionViewModel> Sessions {get;}=[];
    public RdpSessionViewModel? SelectedSession
    {
        get=>selectedSession;
        set
        {
            if(ReferenceEquals(selectedSession,value))return;
            if(selectedSession!=null)selectedSession.IsSelected=false;
            selectedSession=value;if(value!=null)value.IsSelected=true;
            Raise();Raise(nameof(SessionStatus));
        }
    }
    public bool HasSessions=>Sessions.Count>0;
    public bool ShowLauncher=>Sessions.Count==0;
    public bool IsImmersive=>context.MainFullscreen.IsFullscreen;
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
    public string SessionStatus=>Sessions.Count==0?Text.T("NoOpenConnections"):Text.F("ConnectionSummary",Sessions.Count,Sessions.Count(s=>s.IsConnected))+(SelectedSession is {} s?$" · {s.Name}: {s.StateLabel}":"");
    public RelayCommand OpenCommand {get;}public RelayCommand EditCommand {get;}public RelayCommand NewConnectionCommand {get;}public RelayCommand ConnectSelectedCommand {get;}
    public RelayCommand CheckCommand {get;}public RelayCommand ClearLogsCommand {get;}public RelayCommand OpenLogsCommand {get;}public RelayCommand CopyLogCommand {get;}public RelayCommand DisconnectAllCommand {get;}
    public event Action<int>? NavigateRequested;
    public event Action<RdpSessionViewModel>? SessionFocusReleased;
    public async Task InitializeAsync()
    {
        await Connections.LoadAsync(lifetime.Token);Raise(nameof(DefaultConnectionName));
        SamplingSeconds=Product.Settings.Diagnostics.SamplingSeconds;RefreshSystemInfo();
        if(Connections.LoadError!=null)Details=Text.F("ConnectionsLoadFailed",Connections.LoadError);
        await Tasks.LoadAsync(lifetime.Token);
        timer.Start();
        if(Product.Settings.Startup.AutoConnect&&Connections.DefaultConnection is {} profile)await Open(profile);
        if(Product.Settings.Updates.CheckAutomatically&&!string.IsNullOrWhiteSpace(Product.Settings.Updates.Repository))await Product.CheckOnStartupAsync();
    }
    /// <summary>Opens a connection in a new tab, or re-activates its existing tab/window (no duplicates per connection ID).</summary>
    public async Task Open(ConnectionProfile? profile)
    {
        if(profile==null||lifetime.IsCancellationRequested)return;
        try
        {
            var current=Connections.Connections.FirstOrDefault(c=>c.Id==profile.Id)??profile;
            var (entry,created)=pool.Open(current);
            var existing=Sessions.FirstOrDefault(s=>s.Id==entry.Id);
            if(!created&&existing!=null){Activate(existing);if(!existing.IsConnected&&!existing.IsWorking)await existing.StartAsync();return;}
            NavigateRequested?.Invoke(0);
            var session=new RdpSessionViewModel(entry,context){ProfileLookup=id=>Connections.Connections.FirstOrDefault(c=>c.Id==id)};
            session.CloseRequested+=OnCloseRequested;session.ActivationRequested+=Activate;session.StatusChanged+=OnSessionStatus;session.PlacementChanged+=OnPlacement;session.FocusReleased+=OnFocusReleased;
            Sessions.Add(session);SelectedSession=session;
            if(ConnectionStore.NeedsLoopbackHint(current.Host))log.Write("Warning",$"RDP/{current.Name}","localhost/127.0.0.1 is refused by the standard RDP client; use 127.0.0.2 for local multi-account sessions");
            await session.StartAsync();
        }
        catch(Exception e){Details=Text.Error(e);log.Write("Error","Workbench",e.Message,e.HResult);}
    }
    void Activate(RdpSessionViewModel session)
    {
        if(session.IsDetached){session.ShowDetachedWindow();return;}
        NavigateRequested?.Invoke(0);SelectedSession=session;session.ScheduleFocus();
    }
    async void OnCloseRequested(RdpSessionViewModel session)
    {
        if(session.IsConnected&&!dialogs.Confirm(Text.F("ConfirmCloseConnection",session.Name)))return;
        int index=Sessions.IndexOf(session);
        await CloseSessionAsync(session);
        if(Sessions.Count>0)SelectedSession=Sessions[Math.Clamp(index-1,0,Sessions.Count-1)];
    }
    async Task CloseSessionAsync(RdpSessionViewModel session)
    {
        session.CloseRequested-=OnCloseRequested;session.ActivationRequested-=Activate;session.StatusChanged-=OnSessionStatus;session.PlacementChanged-=OnPlacement;session.FocusReleased-=OnFocusReleased;
        if(ReferenceEquals(SelectedSession,session))SelectedSession=null;
        Sessions.Remove(session);
        var result=await session.ShutdownAsync(pool);
        if(!result.Success)Details=Text.F("OperationFailed",result.Message);
    }
    void OnSessionStatus(RdpSessionViewModel session){Raise(nameof(SessionStatus));Raise(nameof(AggregateState));DisconnectAllCommand.Refresh();StatusChanged?.Invoke();}
    public event Action? StatusChanged;
    async void OnPlacement(RdpSessionViewModel session,DesktopWindowPlacement placement)=>await Connections.UpdatePlacementAsync(session.Id,placement);
    void OnFocusReleased(RdpSessionViewModel session)=>SessionFocusReleased?.Invoke(session);
    void RefreshSystemInfo()
    {
        string client;
        try {var path=Path.Combine(Environment.SystemDirectory,"mstscax.dll");client=File.Exists(path)?FileVersionInfo.GetVersionInfo(path).FileVersion??"?":Text.T("Unavailable");}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){client=Text.T("Unavailable");}
        SystemInfo=Text.F("SystemSummary",Environment.OSVersion.VersionString,Environment.Is64BitProcess,RuntimeInformation.FrameworkDescription,client);
    }
    object SystemSnapshot()=>new{Windows=Environment.OSVersion.Version.ToString(),Build=Environment.OSVersion.Version.Build,Architecture=RuntimeInformation.OSArchitecture.ToString(),Runtime=RuntimeInformation.FrameworkDescription,RdpClient=SystemInfo};
    object SessionSnapshot()=>new{Open=Sessions.Count,Sessions=Sessions.Select((s,i)=>new{Index=i,State=s.State.ToString(),s.IsViewOnly,s.IsDetached,s.ScaleMode}).ToArray(),Tasks=Tasks.DiagnosticSummary()};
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
    void Refresh(){Raise(nameof(SessionStatus));Raise(nameof(AggregateState));DisconnectAllCommand.Refresh();StatusChanged?.Invoke();}
    void OnLanguage()
    {
        foreach(var option in ModeOptions.Concat(LogLevels).Concat(MinimumLogLevels))option.Refresh();
        foreach(var option in RdpSessionViewModel.SharedRemoteKeyOptions)option.Refresh();
        foreach(var session in Sessions)session.OnLanguage();
        Connections.OnLanguage();Tasks.OnLanguage();RefreshSystemInfo();Refresh();Details=Text.T("Ready");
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
        log.EntryWritten-=OnLog;Text.Current.LanguageChanged-=OnLanguage;Product.Changed-=Refresh;
        foreach(var session in Sessions.ToArray())
        {
            try {await CloseSessionAsync(session);}
            catch(Exception e){log.Write("Warning","Shutdown",e.Message,e.HResult);}
        }
        await pool.DisconnectAllAsync(CancellationToken.None);
        Product.Dispose();lifetime.Dispose();
    }
}
