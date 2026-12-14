using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using MiniDesk.App.ViewModels;
using MiniDesk.Core.Tasks;
namespace MiniDesk.App.Views;
public partial class TasksView : UserControl
{
    INotifyCollectionChanged? lines;
    TasksViewModel? model;
    public TasksView()
    {
        InitializeComponent();
        DependencyPropertyDescriptor.FromProperty(ItemsControl.ItemsSourceProperty,typeof(ListBox)).AddValueChanged(LogList,(_,_)=>Watch());
        Page.DataContextChanged+=(_,_)=>Attach(Page.DataContext as TasksViewModel);
        LogSplitter.LostKeyboardFocus+=(_,_)=>SaveLogHeight();   // arrow-key resizing has no DragCompleted
        Unloaded+=(_,_)=>Attach(null);
        Loaded+=(_,_)=>Attach(Page.DataContext as TasksViewModel);
        Watch();
        Attach(Page.DataContext as TasksViewModel);
    }
    void Watch()
    {
        if(lines!=null)lines.CollectionChanged-=OnLines;
        lines=LogList.ItemsSource as INotifyCollectionChanged;
        if(lines!=null)lines.CollectionChanged+=OnLines;
    }
    /// <summary>Keeps the newest log line in view while the queue runs.</summary>
    void OnLines(object? sender,NotifyCollectionChangedEventArgs e)
    {
        if(e.Action==NotifyCollectionChangedAction.Add&&LogList.IsVisible&&LogList.Items.Count>0)LogList.ScrollIntoView(LogList.Items[^1]);
    }
    void Attach(TasksViewModel? value)
    {
        if(ReferenceEquals(model,value))return;
        if(model!=null)model.PropertyChanged-=OnModelChanged;
        model=value;
        if(model!=null)model.PropertyChanged+=OnModelChanged;
        ApplyLogLayout();
    }
    void OnModelChanged(object? sender,PropertyChangedEventArgs e)
    {
        if(e.PropertyName is nameof(TasksViewModel.LogCollapsed) or nameof(TasksViewModel.LogPaneHeight))ApplyLogLayout();
    }
    /// <summary>Expanded: a fixed-height row (72..480) the splitter can drag. Collapsed: the header row only, no splitter.</summary>
    void ApplyLogLayout()
    {
        bool collapsed=model?.LogCollapsed==true;
        LogList.Visibility=collapsed?Visibility.Collapsed:Visibility.Visible;
        LogSplitter.Visibility=collapsed?Visibility.Collapsed:Visibility.Visible;
        if(collapsed){LogRow.MinHeight=36;LogRow.MaxHeight=double.PositiveInfinity;LogRow.Height=GridLength.Auto;return;}
        LogRow.MinHeight=TaskQueueStore.MinLogPaneHeight;LogRow.MaxHeight=TaskQueueStore.MaxLogPaneHeight;
        LogRow.Height=new GridLength(model?.LogPaneHeight??TaskQueueStore.DefaultLogPaneHeight);
        if(LogList.Items.Count>0)LogList.ScrollIntoView(LogList.Items[^1]);
    }
    /// <summary>Saves the dragged height (clamped by the view model) to tasks.json.</summary>
    void LogSplitter_DragCompleted(object sender,System.Windows.Controls.Primitives.DragCompletedEventArgs e)=>SaveLogHeight();
    void SaveLogHeight()
    {
        if(model==null||model.LogCollapsed)return;
        model.LogPaneHeight=LogRow.ActualHeight;
        LogRow.Height=new GridLength(model.LogPaneHeight);
    }
    void AddTask_Click(object sender,RoutedEventArgs e)
    {
        if(sender is not Button button||button.ContextMenu is not {} menu)return;
        menu.DataContext=button.DataContext;menu.PlacementTarget=button;menu.Placement=System.Windows.Controls.Primitives.PlacementMode.Top;menu.IsOpen=true;
    }
}
