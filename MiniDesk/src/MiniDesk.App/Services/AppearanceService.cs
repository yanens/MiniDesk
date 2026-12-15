using System.Windows;
using System.Windows.Media;
using System.Windows.Interop;
using Microsoft.Win32;
using MiniDesk.Windows.Native;
namespace MiniDesk.App.Services;
public sealed class AppearanceService : IDisposable
{
    string mode="system";
    ResourceDictionary? palette;
    /// <summary>Effective palette after resolving "system"; used for native (DWM) title bars.</summary>
    public static bool IsDark {get;private set;}
    public AppearanceService(){SystemEvents.UserPreferenceChanged+=OnPreference;}
    void OnPreference(object sender,UserPreferenceChangedEventArgs e)=>System.Windows.Application.Current.Dispatcher.BeginInvoke(()=>Apply(mode));
    public void Apply(string theme)
    {
        mode=theme;bool dark=theme=="dark";
        if(theme=="system"){using var key=Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");dark=key?.GetValue("AppsUseLightTheme") is int value && value==0;}
        var resources=System.Windows.Application.Current.Resources;
        if(palette!=null)resources.MergedDictionaries.Remove(palette);
        palette=new(){Source=new Uri($"pack://application:,,,/MiniDesk.App;component/Themes/Colors.{(dark?"Dark":"Light")}.xaml",UriKind.Absolute)};
        if(SystemParameters.HighContrast)
        {
            foreach(string name in new[]{"AppBackground","NavigationBrush","SurfaceBrush","SecondarySurfaceBrush","SuccessBadgeBrush","AccentBadgeBrush","ErrorBadgeBrush","NeutralBadgeBrush"})palette[name]=SystemColors.WindowBrush;
            foreach(string name in new[]{"TextBrush","MutedBrush","BorderBrush","SuccessBrush","ErrorBrush"})palette[name]=SystemColors.WindowTextBrush;
            palette["AccentBrush"]=SystemColors.HighlightBrush;palette["AccentHoverBrush"]=SystemColors.HighlightBrush;palette["AccentTextBrush"]=SystemColors.HighlightTextBrush;palette["SelectionBrush"]=SystemColors.ControlBrush;
        }
        resources.MergedDictionaries.Add(palette);
        IsDark=dark&&!SystemParameters.HighContrast;
        foreach(Window window in System.Windows.Application.Current.Windows)ApplyTitleBar(window);
    }
    /// <summary>DWMWA_USE_IMMERSIVE_DARK_MODE (20) for this window; call from SourceInitialized and on theme change.</summary>
    public static void ApplyTitleBar(Window window)
    {
        nint handle=new WindowInteropHelper(window).Handle;
        if(handle!=0)_ = DwmTitleBar.Apply(handle,IsDark);
    }
    public void Dispose()=>SystemEvents.UserPreferenceChanged-=OnPreference;
}
