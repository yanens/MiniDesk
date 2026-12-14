namespace MiniDesk.App.Views;
public partial class SettingsView : System.Windows.Controls.UserControl
{
    public SettingsView()=>InitializeComponent();
    void Connections_Click(object sender,System.Windows.RoutedEventArgs e)
    {if(System.Windows.Application.Current.MainWindow is MainWindow main)main.NavigateToConnections();}
}
