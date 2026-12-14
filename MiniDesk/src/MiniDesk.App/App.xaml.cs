using System.IO;
using System.Windows;
using MiniDesk.App.Services;
using MiniDesk.Core;
using MiniDesk.Core.Localization;
using MiniDesk.Core.Settings;
using MiniDesk.Windows.Shell;
namespace MiniDesk.App;
public partial class App : System.Windows.Application
{
    SingleInstanceGate? instance;FileLog? log;AppearanceService? appearance;
    public static bool IsSystemEnding {get;private set;}
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);log=new();
        DispatcherUnhandledException+=(_,error)=>{log.Write("Error","Unhandled",error.Exception.ToString(),error.Exception.HResult);error.Handled=true;System.Windows.MessageBox.Show(Text.Error(error.Exception),"MiniDesk");Shutdown(1);};
        try
        {
            instance=new();
            if(!instance.IsPrimary){if(!await instance.ActivateExistingAsync())System.Windows.MessageBox.Show(Text.T("AlreadyRunning"),"MiniDesk");Shutdown();return;}
            var store=new ProductSettingsStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MiniDesk"));
            var settings=await Task.Run(()=>store.LoadAsync());
            try {settings.Startup.LaunchAtLogin=await Task.Run(()=>StartupRegistration.CurrentCommand()==$"\"{Environment.ProcessPath}\" --startup");}catch(Exception error){log.Write("Warning","StartupRegistration",error.Message,error.HResult);}
            Text.Current.Change(settings.Appearance.Language);log.MinimumLevel=settings.Diagnostics.LogLevel;log.MaxLogFiles=settings.Diagnostics.MaxLogFiles;
            if(store.LoadError!=null)log.Write("Warning","Settings",store.LoadError);
            appearance=new();appearance.Apply(settings.Appearance.Theme);
            // Route WPF's message loop through WinForms pre-processing so each AxHost (mstscax) gets its
            // IOleInPlaceActiveObject::TranslateAccelerator and keyboard activation like in a WinForms app.
            System.Windows.Forms.Integration.WindowsFormsHost.EnableWindowsFormsInterop();
            var window=new MainWindow(settings,store,appearance,log);MainWindow=window;
            instance.Listen(()=>Dispatcher.BeginInvoke(window.ShowMain),log.Write);window.Show();
        }
        catch(Exception error){log.Write("Error","Startup",error.ToString(),error.HResult);System.Windows.MessageBox.Show(Text.Error(error),"MiniDesk");Shutdown(1);}
    }
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e){IsSystemEnding=true;log?.Write("Info","Shutdown",$"Windows session ending: {e.ReasonSessionEnding}");if(MainWindow is MainWindow window)window.PrepareSystemShutdown();e.Cancel=false;base.OnSessionEnding(e);}
    protected override void OnExit(ExitEventArgs e){appearance?.Dispose();instance?.Dispose();if(log!=null){try{log.DisposeAsync().AsTask().Wait(500);}catch(Exception){}}base.OnExit(e);}
}
