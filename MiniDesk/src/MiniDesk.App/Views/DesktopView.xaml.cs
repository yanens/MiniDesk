namespace MiniDesk.App.Views;
public partial class DesktopView : System.Windows.Controls.UserControl
{
    public static readonly System.Windows.DependencyProperty NarrowProperty=System.Windows.DependencyProperty.Register(nameof(Narrow),typeof(bool),typeof(DesktopView),new System.Windows.PropertyMetadata(false));
    public bool Narrow {get=>(bool)GetValue(NarrowProperty);set=>SetValue(NarrowProperty,value);}
    public DesktopView(){InitializeComponent();SizeChanged+=(_,_)=>Narrow=ActualWidth<760;}
    /// <summary>Parent grid for embedded per-connection display hosts.</summary>
    public System.Windows.Controls.Grid Surface=>SessionHost;
    public event Action? FocusDesktopRequested;
    public void FocusToolbar()=>Tabs.Focus();
    void AddConnection_Click(object sender,System.Windows.RoutedEventArgs e){AddMenu.PlacementTarget=AddConnection;AddMenu.IsOpen=true;}
    void Selector_DropDownClosed(object? sender,EventArgs e)=>FocusDesktopRequested?.Invoke();
    void RemoteKeys_Click(object sender,System.Windows.RoutedEventArgs e)=>RemoteKeysMenu.Open(sender);
    void RemoteKeysMenu_Closed(object sender,System.Windows.RoutedEventArgs e)=>FocusDesktopRequested?.Invoke();
}
