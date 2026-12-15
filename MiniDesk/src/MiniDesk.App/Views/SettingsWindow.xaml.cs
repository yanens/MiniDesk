using System.Windows;
using System.Windows.Input;
using MiniDesk.App.Services;
namespace MiniDesk.App.Views;

/// <summary>
/// Owned, single-instance Settings window (DataContext = MainViewModel): General, Logs &amp; Diagnostics, Updates &amp; About.
/// MainWindow.OpenSettings(tab) activates it and switches tab; Esc closes it unless a dropdown is open.
/// </summary>
public partial class SettingsWindow : Window
{
    public const int GeneralTabIndex=0,LogsTabIndex=1,AboutTabIndex=2;
    public SettingsWindow()
    {
        InitializeComponent();
        SourceInitialized+=(_,_)=>AppearanceService.ApplyTitleBar(this);
        // Esc closes the window, except while the shortcut recorder has focus (there Esc cancels recording).
        PreviewKeyDown+=(_,e)=>{if(e.Key==Key.Escape&&!MouseBridgeHotkeyBox.IsKeyboardFocusWithin&&!DialogKeys.IsDropDownOpen(this)){e.Handled=true;Close();}};
    }
    public void SelectTab(int index)=>SettingsTabs.SelectedIndex=Math.Clamp(index,GeneralTabIndex,AboutTabIndex);
    void Close_Click(object sender,RoutedEventArgs e)=>Close();
    ViewModels.ProductViewModel? Product=>(DataContext as ViewModels.IProductHost)?.Product;
    void HotkeyBox_GotKeyboardFocus(object sender,KeyboardFocusChangedEventArgs e){if(Product is {} p)p.IsRecordingHotkey=true;}
    void HotkeyBox_LostKeyboardFocus(object sender,KeyboardFocusChangedEventArgs e){if(Product is {} p)p.IsRecordingHotkey=false;}
    void HotkeyBox_PreviewMouseLeftButtonDown(object sender,MouseButtonEventArgs e){if(!MouseBridgeHotkeyBox.IsKeyboardFocused){MouseBridgeHotkeyBox.Focus();e.Handled=true;}}
    /// <summary>Recorder: Alt combinations arrive as Key.System (the real key is e.SystemKey). Esc cancels, Backspace/Delete clears,
    /// modifier-only presses keep waiting, anything else is validated by HotkeyGesture.TryCreate.</summary>
    void HotkeyBox_PreviewKeyDown(object sender,KeyEventArgs e)
    {
        e.Handled=true;   // the box never types, and Alt never opens a menu while recording
        Key key=e.Key switch {Key.System=>e.SystemKey,Key.ImeProcessed=>e.ImeProcessedKey,Key.DeadCharProcessed=>e.DeadCharProcessedKey,_=>e.Key};
        var modifiers=Keyboard.Modifiers;
        bool ctrl=modifiers.HasFlag(ModifierKeys.Control),alt=modifiers.HasFlag(ModifierKeys.Alt),shift=modifiers.HasFlag(ModifierKeys.Shift);
        if(Product is not {} product)return;
        RecordResult result=Record(product,key,ctrl,alt,shift,modifiers.HasFlag(ModifierKeys.Windows));
        if(result==RecordResult.Done)FinishRecording();
    }
    public enum RecordResult {Waiting,Done,Rejected}
    /// <summary>Recorder logic (also used by tests): applies one key press to <paramref name="product"/>.</summary>
    public static RecordResult Record(ViewModels.ProductViewModel product,Key key,bool ctrl,bool alt,bool shift,bool win=false)
    {
        if(key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.None)return RecordResult.Waiting;
        bool bare=!ctrl&&!alt&&!shift&&!win;
        if(bare&&key==Key.Escape)return RecordResult.Done;
        if(bare&&key is Key.Back or Key.Delete){product.MouseBridgeHotkey="";return RecordResult.Done;}
        if(win){product.RejectMouseBridgeHotkey(MiniDesk.Core.Input.HotkeyGesture.ErrorReserved);return RecordResult.Rejected;}
        return product.TryRecordMouseBridgeHotkey(ctrl,alt,shift,(uint)KeyInterop.VirtualKeyFromKey(key))?RecordResult.Done:RecordResult.Rejected;
    }
    void FinishRecording()
    {
        if(Product is {} p)p.IsRecordingHotkey=false;
        // Move focus out of the box (to the Default button) so the next key press is not recorded.
        ResetHotkeyButton.Focus();
    }
}
