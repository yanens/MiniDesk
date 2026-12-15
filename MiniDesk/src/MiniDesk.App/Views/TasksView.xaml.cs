using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
namespace MiniDesk.App.Views;
public partial class TasksView : UserControl
{
    /// <summary>DetailTabs order: 0 Execution log (default), 1 Task settings, 2 Game accounts.</summary>
    public const int LogTabIndex=0,SettingsTabIndex=1,AccountsTabIndex=2;
    INotifyCollectionChanged? lines;
    public TasksView()
    {
        InitializeComponent();
        DependencyPropertyDescriptor.FromProperty(ItemsControl.ItemsSourceProperty,typeof(ListBox)).AddValueChanged(LogList,(_,_)=>Watch());
        DetailTabs.SelectionChanged+=(_,e)=>{if(ReferenceEquals(e.OriginalSource,DetailTabs)&&DetailTabs.SelectedIndex==LogTabIndex)Dispatcher.BeginInvoke(DispatcherPriority.Loaded,ScrollToNewest);};
        Watch();
    }
    void Watch()
    {
        if(lines!=null)lines.CollectionChanged-=OnLines;
        lines=LogList.ItemsSource as INotifyCollectionChanged;
        if(lines!=null)lines.CollectionChanged+=OnLines;
    }
    /// <summary>Keeps the newest log line in view while the queue runs (and when the Execution log tab is shown again).</summary>
    void OnLines(object? sender,NotifyCollectionChangedEventArgs e)
    {
        if(e.Action==NotifyCollectionChangedAction.Add&&LogList.IsVisible)ScrollToNewest();
    }
    void ScrollToNewest(){if(LogList.Items.Count>0)LogList.ScrollIntoView(LogList.Items[^1]);}
    void AddTask_Click(object sender,RoutedEventArgs e)
    {
        if(sender is not Button button||button.ContextMenu is not {} menu)return;
        menu.DataContext=button.DataContext;menu.PlacementTarget=button;menu.Placement=System.Windows.Controls.Primitives.PlacementMode.Top;menu.IsOpen=true;
    }
}
