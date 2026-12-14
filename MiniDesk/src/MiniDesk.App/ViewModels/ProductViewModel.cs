using System.Diagnostics;
using System.IO;
using System.Net.Http;
using MiniDesk.App.Services;
using MiniDesk.Core;
using MiniDesk.Core.Diagnostics;
using MiniDesk.Core.Localization;
using MiniDesk.Core.Settings;
using MiniDesk.Core.Updates;
using MiniDesk.Windows.Shell;
namespace MiniDesk.App.ViewModels;
public sealed class LocalizedOption(string id,string key) : ObservableObject
{public string Id {get;}=id;public string Name=>Text.T(key);public void Refresh()=>Raise(nameof(Name));}
/// <summary>Localized choice with a typed value (int or string) for SelectedValue bindings.</summary>
public sealed class LocalizedValue(object id,string key) : ObservableObject
{public object Id {get;}=id;public string Name=>Text.T(key);public void Refresh()=>Raise(nameof(Name));}
public sealed class ProductViewModel : ObservableObject,IDisposable
{
    readonly ProductSettingsStore store;readonly AppearanceService appearance;readonly FileLog log;readonly UserDialogs dialogs;readonly Func<object> systemSnapshot,sessionSnapshot;
    readonly HttpClient http=new(new HttpClientHandler {AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(12)};
    bool initialStartup,busy;UpdateResult? latest;string status="";
    public ProductSettings Settings {get;}
    public const string Version="0.5.0-preview.1";
    public string VersionText=>Text.F("VersionLabel",Version);
    public LocalizedOption[] ThemeOptions {get;}=[new("system","System"),new("light","Light"),new("dark","Dark")];
    public LocalizedOption[] CloseOptions {get;}=[new("hide","Hide"),new("exit","Exit"),new("confirm","ConfirmExit")];
    public string[] Languages {get;}=["zh-CN","ja-JP","en-US"];
    public string Theme {get=>Settings.Appearance.Theme;set {if(value is not ("system" or "dark" or "light"))return;Settings.Appearance.Theme=value;appearance.Apply(value);Raise();}}
    public string Language {get=>Settings.Appearance.Language;set {Settings.Appearance.Language=value;Text.Current.Change(value);foreach(System.Windows.Window window in System.Windows.Application.Current.Windows)window.Language=System.Windows.Markup.XmlLanguage.GetLanguage(value);Raise();}}
    public string Status {get=>status;set=>Set(ref status,value);}
    public event Action? Changed;
    public AsyncCommand SaveCommand {get;}public AsyncCommand CheckUpdatesCommand {get;}public AsyncCommand OpenReleaseCommand {get;}public AsyncCommand ExportCommand {get;}
    public ProductViewModel(ProductSettings settings,ProductSettingsStore store,AppearanceService appearance,FileLog log,UserDialogs dialogs,Func<object> systemSnapshot,Func<object> sessionSnapshot)
    {
        Settings=settings;this.store=store;this.appearance=appearance;this.log=log;this.dialogs=dialogs;this.systemSnapshot=systemSnapshot;this.sessionSnapshot=sessionSnapshot;initialStartup=settings.Startup.LaunchAtLogin;
        SaveCommand=new(()=>Run(SaveAsync),()=>!busy);CheckUpdatesCommand=new(()=>Run(CheckAsync),()=>!busy);OpenReleaseCommand=new(()=>Run(()=> {if(latest!=null)Process.Start(new ProcessStartInfo(latest.Page.AbsoluteUri){UseShellExecute=true});return Task.CompletedTask;}),()=>!busy && latest!=null);
        ExportCommand=new(()=>Run(ExportAsync),()=>!busy);Text.Current.LanguageChanged+=OnLanguage;
    }
    void OnLanguage(){foreach(var option in ThemeOptions.Concat(CloseOptions))option.Refresh();Raise(nameof(VersionText));}
    async Task Run(Func<Task> action){if(busy)return;busy=true;Refresh();try {await action();}catch(Exception e){Status=Text.Error(e);log.Write("Error","Product",e.Message,e.HResult);}finally{busy=false;Refresh();}}
    void Refresh(){SaveCommand.Refresh();CheckUpdatesCommand.Refresh();OpenReleaseCommand.Refresh();ExportCommand.Refresh();}
    public async Task SaveAsync()
    {
        if(initialStartup!=Settings.Startup.LaunchAtLogin)
        {await Task.Run(()=>StartupRegistration.SetEnabled(Settings.Startup.LaunchAtLogin,Environment.ProcessPath!));initialStartup=Settings.Startup.LaunchAtLogin;}
        log.MinimumLevel=Settings.Diagnostics.LogLevel;log.MaxLogFiles=Settings.Diagnostics.MaxLogFiles;
        await store.SaveAsync(Settings);Status=Text.T("Saved");Changed?.Invoke();
    }
    public async Task CheckAsync()
    {
        if(string.IsNullOrWhiteSpace(Settings.Updates.Repository)){Status=Text.T("UpdateNotConfigured");return;}
        latest=await new UpdateChecker(http).CheckAsync(Settings.Updates.Repository,Version,CancellationToken.None);
        Status=latest.IsNewer?Text.F("UpdateAvailable",latest.Version,latest.ReleaseNotes):Text.F("UpToDate",latest.Version);Refresh();
    }
    public Task CheckOnStartupAsync()=>Run(CheckAsync);
    async Task ExportAsync()
    {
        if(!dialogs.Confirm(Text.T("PrivacyPrompt")))return;
        await log.FlushAsync();
        var system=systemSnapshot();
        var application=new{Version,SelfContained=File.Exists(Path.Combine(AppContext.BaseDirectory,"coreclr.dll")),Language=Settings.Appearance.Language,Theme=Settings.Appearance.Theme};
        // Connection states only: no host names, user names, passwords or ciphertext are exported.
        var session=sessionSnapshot();
        string destination=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MiniDesk","Diagnostics");
        var redactor=new DiagnosticRedactor();
        string path=await Task.Run(()=>DiagnosticExporter.ExportAsync(destination,log.DirectoryPath,system,application,session,redactor));
        Status=Text.F("DiagnosticSaved",path);
    }
    public async Task SaveWindowAsync()=>await store.SaveAsync(Settings);
    public void Dispose(){Text.Current.LanguageChanged-=OnLanguage;http.Dispose();}
}
