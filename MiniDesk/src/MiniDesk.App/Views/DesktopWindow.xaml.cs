using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using MiniDesk.App.Services;
using MiniDesk.App.ViewModels;
namespace MiniDesk.App.Views;

/// <summary>Standalone (unowned) window for exactly one connection. Its X asks the session to close: confirm when connected,
/// then disconnect only (never sign out). The window only really closes through CloseOwnedDisplay.</summary>
public partial class DesktopWindow : Window
{
    public event Action? CloseRequested;
    public event Action? FocusDesktopRequested;
    public Func<bool>? RemoteHasKeyboardFocus {get;set;}
    bool terminating;
    public DesktopWindow()
    {
        InitializeComponent();
        SourceInitialized+=(_,_)=>AppearanceService.ApplyTitleBar(this);
        Closing+=(_,e)=>{if(!terminating){e.Cancel=true;CloseRequested?.Invoke();}};
        Activated+=(_,_)=>Dispatcher.BeginInvoke(DispatcherPriority.Input,TryRestoreRemoteFocus);
        PreviewKeyDown+=(_,e)=>
        {
            if(RemoteHasKeyboardFocus?.Invoke()==true||Keyboard.Modifiers!=ModifierKeys.None||DataContext is not RdpSessionViewModel session)return;
            if(e.Key==Key.F11||(e.Key==Key.Escape&&session.IsFullscreen)){session.ToggleFullscreen();e.Handled=true;}
        };
    }
    public Grid Surface=>SurfaceHost;
    void TryRestoreRemoteFocus()
    {
        if(!IsActive||Mouse.LeftButton==MouseButtonState.Pressed||Mouse.RightButton==MouseButtonState.Pressed)return;
        if(Keyboard.FocusedElement is ButtonBase or ComboBox or TextBoxBase or MenuBase)return;
        FocusDesktopRequested?.Invoke();
    }
    public void FocusToolbar()=>ViewOnlyToggle.Focus();
    void Selector_DropDownClosed(object? sender,EventArgs e)=>Dispatcher.BeginInvoke(DispatcherPriority.Input,()=>FocusDesktopRequested?.Invoke());
    void RemoteKeys_Click(object sender,RoutedEventArgs e)=>RemoteKeysMenu.Open(sender);
    void RemoteKeysMenu_Closed(object sender,RoutedEventArgs e)=>Dispatcher.BeginInvoke(DispatcherPriority.Input,()=>FocusDesktopRequested?.Invoke());
    public void CloseOwnedDisplay(){terminating=true;Close();}
}
