using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using MiniDesk.App.Services;
using MiniDesk.App.ViewModels;
using MiniDesk.App.Views;
using MiniDesk.Core;
using MiniDesk.Core.Connections;
using MiniDesk.Core.Localization;
using MiniDesk.Core.Settings;
namespace MiniDesk.App;

/// <summary>
/// Phase 6D shell: a 48 px top bar (brand, quick connection strip, queue controls, settings) above the task queue.
/// Remote desktops open in their own standalone windows; settings, logs and the connection editor are owned dialogs.
/// </summary>
public partial class MainWindow : Window
{
    readonly MainViewModel model;readonly FileLog log;readonly TrayService tray;readonly UserDialogs dialogs=new();
    SettingsWindow? settingsWindow;ConnectionEditorWindow? editorWindow;
    bool closing,explicitExit;
    public MainWindow(ProductSettings settings,ProductSettingsStore store,AppearanceService appearance,FileLog log)
    {
        InitializeComponent();this.log=log;Language=System.Windows.Markup.XmlLanguage.GetLanguage(settings.Appearance.Language);
        log.Write("Info","Application",$"P5 {ProductViewModel.Version} startup OS={Environment.OSVersion} x64={Environment.Is64BitProcess}");
        model=new(log,dialogs,settings,store,appearance,new WorkbenchContext(this,log,dialogs));DataContext=model;
        model.StatusChanged+=()=>tray?.Update();
        model.Sessions.CollectionChanged+=(_,_)=>{tray?.Update();model.SetVisible(IsVisible||model.HasSessions);};
        model.EditorRequested+=OpenEditor;
        model.SettingsRequested+=OpenSettings;
        if(settings.Window.RestoreLastPosition)
        {
            Width=Math.Clamp(settings.Window.Width,MinWidth,Math.Max(MinWidth,SystemParameters.VirtualScreenWidth));Height=Math.Clamp(settings.Window.Height,MinHeight,Math.Max(MinHeight,SystemParameters.VirtualScreenHeight));
            if(double.IsFinite(settings.Window.Left)&&double.IsFinite(settings.Window.Top)){Left=Math.Clamp(settings.Window.Left,SystemParameters.VirtualScreenLeft,SystemParameters.VirtualScreenLeft+SystemParameters.VirtualScreenWidth-150);Top=Math.Clamp(settings.Window.Top,SystemParameters.VirtualScreenTop,SystemParameters.VirtualScreenTop+SystemParameters.VirtualScreenHeight-100);}
        }
        // Tray: Show · Connect default (its own standalone window) · Disconnect all · Settings (General) · Logs (Logs & Diagnostics) · Exit
        tray=new(()=>model.AggregateState,()=>model.SessionStatus,()=>model.Connections.DefaultConnection!=null,()=>model.DisconnectAllCommand.CanExecute(null),ShowMain,()=>_ = model.Open(model.Connections.DefaultConnection),()=>model.DisconnectAllCommand.Execute(null),()=>OpenSettings(SettingsWindow.GeneralTabIndex),()=>OpenSettings(SettingsWindow.LogsTabIndex),RequestExit);
        SourceInitialized+=(_,_)=>AppearanceService.ApplyTitleBar(this);
        StateChanged+=(_,_)=>{if(WindowState==WindowState.Minimized&&settings.Window.MinimizeToTray)Hide();};IsVisibleChanged+=(_,_)=>model.SetVisible(IsVisible||model.HasSessions);
        SystemEvents.PowerModeChanged+=OnPower;
        Loaded+=async(_,_)=>{try{if(settings.Startup.StartMinimized)Hide();await model.InitializeAsync();}catch(Exception error){log.Write("Error","Initialization",error.Message,error.HResult);System.Windows.MessageBox.Show(this,Text.Error(error),"MiniDesk");}};
        Closing+=OnClosing;
    }
    /// <summary>Opens the Selector / More menus of the connection strip below their button.</summary>
    void Menu_Click(object sender,RoutedEventArgs e)=>RemoteKeysMenu.Open(sender);
    void OnPower(object sender,PowerModeChangedEventArgs e){if(e.Mode==PowerModes.Resume)Dispatcher.BeginInvoke(()=>{log.Write("Info","Power","System resumed; connection states refreshed, no automatic reconnect loop");model.OnResume();});}
    public void ShowMain(){Show();if(WindowState==WindowState.Minimized)WindowState=WindowState.Normal;Activate();Focus();}
    /// <summary>Single Settings window: activates it (creating it on first use) and switches to the given tab.</summary>
    public void OpenSettings(int tabIndex=SettingsWindow.GeneralTabIndex)
    {
        if(closing)return;
        if(!IsVisible)ShowMain();
        if(settingsWindow==null)
        {
            settingsWindow=new SettingsWindow{DataContext=model,Owner=this,Language=Language};
            settingsWindow.Closed+=(_,_)=>settingsWindow=null;
            settingsWindow.SelectTab(tabIndex);settingsWindow.Show();
        }
        else
        {
            settingsWindow.SelectTab(tabIndex);
            if(settingsWindow.WindowState==WindowState.Minimized)settingsWindow.WindowState=WindowState.Normal;
        }
        settingsWindow.Activate();
    }
    /// <summary>Connection editor (modal): a profile to edit, or null to create one. Closes only after a valid save.</summary>
    void OpenEditor(ConnectionProfile? profile)
    {
        if(closing||editorWindow!=null){editorWindow?.Activate();return;}
        if(profile==null){if(!model.Connections.BeginNew())return;}
        else model.Connections.BeginEdit(profile);
        if(!IsVisible)ShowMain();
        editorWindow=new ConnectionEditorWindow{DataContext=model.Connections,Owner=this,Language=Language};
        try
        {
            if(editorWindow.ShowDialog()==true&&model.Connections.SelectedConnection is {} saved)model.CurrentConnection=saved;
        }
        finally {editorWindow=null;}
    }
    void RequestExit(){explicitExit=true;Close();}
    /// <summary>Windows is ending the session: release synchronously what we can; RDP connections close with the process (no sign-out).</summary>
    public void PrepareSystemShutdown(){explicitExit=true;SystemEvents.PowerModeChanged-=OnPower;model.SignalExit();tray.Dispose();_ = model.DisposeAsync().AsTask();}
    async void OnClosing(object? sender,System.ComponentModel.CancelEventArgs e)
    {
        if(closing||App.IsSystemEnding)return;
        var action=WindowPolicy.Close(model.Product.Settings.Window.CloseBehavior,explicitExit,false);e.Cancel=true;
        if(action==WindowCloseAction.Hide){Hide();return;}
        if(action==WindowCloseAction.ConfirmExit&&!dialogs.Confirm(Text.T("ConfirmClose")))return;
        closing=true;IsEnabled=false;SystemEvents.PowerModeChanged-=OnPower;tray.Dispose();model.SignalExit();
        try
        {
            settingsWindow?.Close();
            if(WindowState==WindowState.Normal){var w=model.Product.Settings.Window;w.Left=Left;w.Top=Top;w.Width=ActualWidth;w.Height=ActualHeight;}
            try{await model.Product.SaveWindowAsync();}catch(Exception error){log.Write("Error","Settings",error.Message,error.HResult);}
            // Disconnect every connection (never sign out remote accounts), then release native hosts and their windows.
            await model.DisposeAsync();using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(1));await log.FlushAsync(timeout.Token);
        }
        catch(Exception error){log.Write("Error","Shutdown",error.Message,error.HResult);}
        finally{System.Windows.Application.Current.Shutdown();}
    }
}
