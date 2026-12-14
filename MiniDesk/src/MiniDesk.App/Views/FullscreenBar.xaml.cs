using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
namespace MiniDesk.App.Views;

/// <summary>Auto-hiding top-center exit bar for immersive fullscreen (connection name, view-only toggle, exit).</summary>
public partial class FullscreenBar : System.Windows.Controls.UserControl
{
    public static readonly DependencyProperty IsImmersiveProperty=DependencyProperty.Register(nameof(IsImmersive),typeof(bool),typeof(FullscreenBar),new PropertyMetadata(false,(d,e)=>((FullscreenBar)d).OnImmersiveChanged((bool)e.NewValue)));
    public bool IsImmersive {get=>(bool)GetValue(IsImmersiveProperty);set=>SetValue(IsImmersiveProperty,value);}
    readonly DispatcherTimer hide=new(){Interval=TimeSpan.FromSeconds(2.5)};
    public FullscreenBar()
    {
        InitializeComponent();
        hide.Tick+=(_,_)=>{hide.Stop();if(!BarBody.IsMouseOver)Bar.IsOpen=false;};
        Bar.Opened+=(_,_)=>Center();
        SizeChanged+=(_,_)=>Center();
        Unloaded+=(_,_)=>{hide.Stop();Bar.IsOpen=false;};
    }
    void OnImmersiveChanged(bool immersive)
    {
        Visibility=immersive?Visibility.Visible:Visibility.Collapsed;
        // Briefly show the bar on entry so the way out is visible, then let it hide.
        if(immersive)Dispatcher.BeginInvoke(DispatcherPriority.Loaded,Reveal);else{hide.Stop();Bar.IsOpen=false;}
    }
    void Reveal(){if(!IsImmersive||!IsLoaded)return;Bar.IsOpen=true;hide.Stop();hide.Start();}
    void Center()
    {
        if(!Bar.IsOpen)return;
        BarBody.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
        Bar.HorizontalOffset=Math.Max(0,(HotStrip.ActualWidth-BarBody.DesiredSize.Width)/2);
    }
    void RemoteKeys_Click(object sender,RoutedEventArgs e){hide.Stop();RemoteKeysMenu.Open(sender);}
    /// <summary>The session command returns focus to the remote after sending; on dismiss, focus it here.</summary>
    void RemoteKeysMenu_Closed(object sender,RoutedEventArgs e)
    {
        hide.Stop();hide.Start();
        if(DataContext is MiniDesk.App.ViewModels.RdpSessionViewModel session)Dispatcher.BeginInvoke(DispatcherPriority.Input,()=>session.ScheduleFocus());
    }
    void HotStrip_MouseEnter(object sender,MouseEventArgs e)=>Reveal();
    void Bar_MouseEnter(object sender,MouseEventArgs e)=>hide.Stop();
    void Bar_MouseLeave(object sender,MouseEventArgs e){hide.Stop();hide.Start();}
}
