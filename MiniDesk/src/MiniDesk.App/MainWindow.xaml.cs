using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using MiniDesk.App.Services;
using MiniDesk.App.ViewModels;
using MiniDesk.Core;
using MiniDesk.Core.Localization;
using MiniDesk.Core.Settings;
namespace MiniDesk.App;
public partial class MainWindow : Window
{
    readonly MainViewModel model;readonly FileLog log;readonly TrayService tray;readonly WindowFullscreen fullscreen;readonly UserDialogs dialogs=new();
    bool closing,explicitExit,userCollapsed,hadSessions;
    public MainWindow(ProductSettings settings,ProductSettingsStore store,AppearanceService appearance,FileLog log)
    {
        InitializeComponent();this.log=log;Language=System.Windows.Markup.XmlLanguage.GetLanguage(settings.Appearance.Language);
        log.Write("Info","Application",$"P5 {ProductViewModel.Version} startup OS={Environment.OSVersion} x64={Environment.Is64BitProcess}");
        fullscreen=new(this);
        model=new(log,dialogs,settings,store,appearance,new WorkbenchContext(this,Desktop.Surface,fullscreen,log,dialogs));DataContext=model;
        userCollapsed=!settings.Appearance.NavigationExpanded;NavigationToggle.IsChecked=!userCollapsed;
        model.NavigateRequested+=index=>Sidebar.SelectedIndex=index;
        model.SessionFocusReleased+=_=>Dispatcher.BeginInvoke(Desktop.FocusToolbar);
        model.StatusChanged+=()=>tray?.Update();
        model.Sessions.CollectionChanged+=(_,_)=>OnSessionsChanged();
        Desktop.FocusDesktopRequested+=ScheduleDesktopFocus;
        if(settings.Window.RestoreLastPosition)
        {
            Width=Math.Clamp(settings.Window.Width,MinWidth,Math.Max(MinWidth,SystemParameters.VirtualScreenWidth));Height=Math.Clamp(settings.Window.Height,MinHeight,Math.Max(MinHeight,SystemParameters.VirtualScreenHeight));
            if(double.IsFinite(settings.Window.Left)&&double.IsFinite(settings.Window.Top)){Left=Math.Clamp(settings.Window.Left,SystemParameters.VirtualScreenLeft,SystemParameters.VirtualScreenLeft+SystemParameters.VirtualScreenWidth-150);Top=Math.Clamp(settings.Window.Top,SystemParameters.VirtualScreenTop,SystemParameters.VirtualScreenTop+SystemParameters.VirtualScreenHeight-100);}
        }
        tray=new(()=>model.AggregateState,()=>model.SessionStatus,()=>model.Connections.DefaultConnection!=null,()=>model.DisconnectAllCommand.CanExecute(null),ShowMain,()=>_ = model.Open(model.Connections.DefaultConnection),()=>model.DisconnectAllCommand.Execute(null),()=>Navigate(4),()=>Navigate(3),RequestExit);
        SourceInitialized+=(_,_)=>AppearanceService.ApplyTitleBar(this);
        PreviewKeyDown+=OnKey;SizeChanged+=OnSize;
        Sidebar.SelectionChanged+=(_,_)=>
        {
            if(Sidebar.SelectedIndex==0)ScheduleDesktopFocus();
            else foreach(var session in model.Sessions)if(!session.IsDetached)session.ReleaseMouseBridge("sidebar page switch");
        };
        Activated+=(_,_)=>Dispatcher.BeginInvoke(DispatcherPriority.Input,TryRestoreEmbeddedFocus);
        fullscreen.Changed+=()=>{if(fullscreen.IsFullscreen)Sidebar.SelectedIndex=0;};
        StateChanged+=(_,_)=>{if(WindowState==WindowState.Minimized&&settings.Window.MinimizeToTray)Hide();};IsVisibleChanged+=(_,_)=>model.SetVisible(IsVisible||model.Sessions.Any(s=>s.IsDetached));
        SystemEvents.PowerModeChanged+=OnPower;
        Loaded+=async(_,_)=>{try{if(settings.Startup.StartMinimized)Hide();await model.InitializeAsync();}catch(Exception error){log.Write("Error","Initialization",error.Message,error.HResult);System.Windows.MessageBox.Show(this,Text.Error(error),"MiniDesk");}};
        Closing+=OnClosing;
    }
    void OnSessionsChanged()
    {
        // Give the remote desktop room when the first connection opens; restore the user's choice when all close.
        bool has=model.HasSessions;
        if(has&&!hadSessions)NavigationToggle.IsChecked=false;
        else if(!has&&hadSessions){NavigationToggle.IsChecked=!userCollapsed&&ActualWidth>=980;fullscreen.Exit();}
        hadSessions=has;tray.Update();
    }
    void ScheduleDesktopFocus(){if(Sidebar.SelectedIndex==0)Dispatcher.BeginInvoke(DispatcherPriority.Input,()=>{if(IsActive&&Sidebar.SelectedIndex==0)model.SelectedSession?.FocusDesktop();});}
    void TryRestoreEmbeddedFocus()
    {
        if(!IsActive||Sidebar.SelectedIndex!=0||model.SelectedSession is not {IsConnected:true,IsDetached:false}||Mouse.LeftButton==MouseButtonState.Pressed||Mouse.RightButton==MouseButtonState.Pressed)return;
        if(Keyboard.FocusedElement is ButtonBase or ComboBox or TextBoxBase or MenuBase)return;
        model.SelectedSession.FocusDesktop();
    }
    void OnKey(object sender,KeyEventArgs e)
    {
        if(model.SelectedSession is not {IsDetached:false} session||session.DesktopHasKeyboardFocus||Keyboard.Modifiers!=ModifierKeys.None||Sidebar.SelectedIndex!=0)return;
        if(e.Key==Key.F11||(e.Key==Key.Escape&&fullscreen.IsFullscreen)){session.ToggleFullscreen();e.Handled=true;}
    }
    void OnSize(object sender,SizeChangedEventArgs e){if(ActualWidth<980)NavigationToggle.IsChecked=false;else if(!model.HasSessions)NavigationToggle.IsChecked=!userCollapsed;}
    void OnPower(object sender,PowerModeChangedEventArgs e){if(e.Mode==PowerModes.Resume)Dispatcher.BeginInvoke(()=>{log.Write("Info","Power","System resumed; connection states refreshed, no automatic reconnect loop");model.OnResume();});}
    public void ShowMain(){Show();if(WindowState==WindowState.Minimized)WindowState=WindowState.Normal;Activate();if(Sidebar.SelectedIndex==0)ScheduleDesktopFocus();else Focus();}
    void Navigate(int index){Sidebar.SelectedIndex=index;ShowMain();}
    public void NavigateToConnections()=>Navigate(1);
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
            fullscreen.Exit();
            if(WindowState==WindowState.Normal){var w=model.Product.Settings.Window;w.Left=Left;w.Top=Top;w.Width=ActualWidth;w.Height=ActualHeight;}
            try{await model.Product.SaveWindowAsync();}catch(Exception error){log.Write("Error","Settings",error.Message,error.HResult);}
            // Disconnect every connection (never sign out remote accounts), then release native hosts.
            await model.DisposeAsync();using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(1));await log.FlushAsync(timeout.Token);
        }
        catch(Exception error){log.Write("Error","Shutdown",error.Message,error.HResult);}
        finally{System.Windows.Application.Current.Shutdown();}
    }
    void ToggleSidebar_Click(object sender,RoutedEventArgs e){userCollapsed=NavigationToggle.IsChecked!=true;model.Product.Settings.Appearance.NavigationExpanded=!userCollapsed;}
}
