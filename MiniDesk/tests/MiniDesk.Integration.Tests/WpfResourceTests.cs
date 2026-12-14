using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using MiniDesk.App.Services;
using MiniDesk.App.Views;
using Xunit;
namespace MiniDesk.Integration.Tests;

public class WpfResourceTests
{
    [Fact]
    public void RealWpfTemplatesInstantiateInBothThemesWithoutStartingSessions()
    {
        Exception? failure=null;
        var thread=new Thread(()=>
        {
            MiniDesk.App.App? app=null;
            try
            {
                app=new MiniDesk.App.App();app.InitializeComponent();
                using var appearance=new AppearanceService();
                foreach(string theme in new[]{"light","dark"})
                {
                    appearance.Apply(theme);
                    Assert.IsType<CornerRadius>(app.FindResource("RadiusSmall"));
                    foreach(FrameworkElement control in new FrameworkElement[]{new Button{Content="Template regression"},new TextBox{Text="Input"},new ComboBox{ItemsSource=new[]{"One","Two"},SelectedIndex=0},new DesktopView(),new ConnectionsView(),new FullscreenBar{IsImmersive=true},new LogsView(),new SettingsView(),new TasksView()})
                    {
                        control.Measure(new Size(1100,720));control.Arrange(new Rect(0,0,1100,720));control.UpdateLayout();
                        Assert.True(control.DesiredSize.Width>=0);
                    }
                    var menu=new ContextMenu();menu.Items.Add(new MenuItem{Header="Menu"});menu.ApplyTemplate();
                    var detached=new DesktopWindow();Assert.NotNull(detached.Icon);Assert.NotNull(detached.Surface);
                    detached.Measure(new Size(1100,720));detached.Arrange(new Rect(0,0,1100,720));detached.UpdateLayout();
                    detached.CloseOwnedDisplay();
                    AssertTaskTabs(app);
                    AssertViewportFrames(app);
                    AssertRemoteKeysMenus(app);
                    foreach(string icon in new[]{"IconListChecks","IconStop","IconSkipForward","IconArrowUp","IconArrowDown"})Assert.IsAssignableFrom<System.Windows.Media.Geometry>(app.FindResource(icon));
                    using var stream=Application.GetResourceStream(new Uri("pack://application:,,,/MiniDesk.App;component/Assets/Icons/minidesk.ico")).Stream;
                    Assert.True(stream.Length>100);
                }
            }
            catch(Exception error){failure=error;}
            finally{app?.Shutdown();}
        }){IsBackground=true};
        thread.SetApartmentState(ApartmentState.STA);thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(45)),"WPF resource regression timed out");
        if(failure!=null)ExceptionDispatchInfo.Capture(failure).Throw();
    }
    /// <summary>Tasks page: Task Settings / Game Accounts tabs, both splitters and the log toggle render in the current theme (no runner is contacted).</summary>
    static void AssertTaskTabs(MiniDesk.App.App app)
    {
        Assert.IsType<Style>(app.FindResource(typeof(TabControl)));Assert.IsType<Style>(app.FindResource(typeof(TabItem)));
        foreach(string key in new[]{"HorizontalSplitter","VerticalSplitter","SettingsExpander"})Assert.IsType<Style>(app.FindResource(key));
        var view=new TasksView();
        var tabs=Assert.IsType<TabControl>(view.FindName("DetailTabs"));
        Assert.Equal(["TaskSettingsTab","GameAccountsTab"],tabs.Items.Cast<TabItem>().Select(t=>t.Name));
        foreach(TabItem tab in tabs.Items)
        {
            tabs.SelectedItem=tab;
            view.Measure(new Size(1100,720));view.Arrange(new Rect(0,0,1100,720));view.UpdateLayout();
            Assert.True(tab.ApplyTemplate()||tab.Template!=null);
            Assert.True(tab.IsSelected);
        }
        foreach(string name in new[]{"AccountPicker","GamePicker","AccountList","DuplicateTaskButton","EditorFeedbackText","EditorActionBar","QueueSettingsExpander","LogToggleButton","LogCard"})Assert.NotNull(view.FindName(name));
        foreach(string gone in new[]{"ToolConfigTab","ConfigEditor","ConfigSearch","ConfigFilePicker"})Assert.Null(view.FindName(gone));
        var logSplitter=Assert.IsType<GridSplitter>(view.FindName("LogSplitter"));
        Assert.Equal((GridResizeDirection.Rows,GridResizeBehavior.PreviousAndNext),(logSplitter.ResizeDirection,logSplitter.ResizeBehavior));
        var listSplitter=Assert.IsType<GridSplitter>(view.FindName("ListSplitter"));
        Assert.Equal((GridResizeDirection.Columns,GridResizeBehavior.PreviousAndNext),(listSplitter.ResizeDirection,listSplitter.ResizeBehavior));
        var list=Assert.IsType<ColumnDefinition>(view.FindName("ListColumn"));
        Assert.Equal((220d,460d),(list.MinWidth,list.MaxWidth));
        var log=Assert.IsType<RowDefinition>(view.FindName("LogRow"));
        Assert.Equal((72d,480d,160d),(log.MinHeight,log.MaxHeight,log.Height.Value));
        foreach(string icon in new[]{"IconCopy","IconChevronUp","IconChevronDown"})Assert.IsAssignableFrom<System.Windows.Media.Geometry>(app.FindResource(icon));
        TaskDraftDirtyRegression.Run(view);
    }
    public sealed record ViewState(bool IsImmersive,bool HasSessions=true,bool ShowLauncher=false);
    public sealed record WindowState(bool IsFullscreen);
    static Border Frame(FrameworkElement surface)
    {
        var frame=Assert.IsType<Border>(surface.Parent as Border??(surface.Parent as FrameworkElement)?.Parent);
        Assert.Equal(new CornerRadius(0),frame.CornerRadius);   // never round-clip a Win32 child HWND
        return frame;
    }
    static IEnumerable<DependencyObject> Logical(DependencyObject root)
    {
        yield return root;
        foreach(object child in LogicalTreeHelper.GetChildren(root))
            if(child is DependencyObject node)foreach(var item in Logical(node))yield return item;
    }
    /// <summary>The root's own remote-keys button; a nested FullscreenBar (inside DesktopView) is checked separately.</summary>
    static Button RemoteKeysButton(DependencyObject root)=>Assert.Single(Logical(root).OfType<Button>(),
        b=>b.ContextMenu is {} menu&&System.Windows.Data.BindingOperations.GetBinding(menu,ItemsControl.ItemsSourceProperty)?.Path.Path=="RemoteKeyOptions"
            &&(root is FullscreenBar||!Logical(root).OfType<FullscreenBar>().Any(bar=>Logical(bar).Contains(b))));
    /// <summary>The keyboard dropdown exists in the tab toolbar, detached window and fullscreen bar, gated by CanSendRemoteKeys.</summary>
    static void AssertRemoteKeysMenus(Application app)
    {
        Assert.IsAssignableFrom<System.Windows.Media.Geometry>(app.FindResource("IconKeyboard"));
        var window=new DesktopWindow();
        foreach(DependencyObject root in new DependencyObject[]{new DesktopView(),window,new FullscreenBar()})
        {
            var button=RemoteKeysButton(root);
            Assert.Equal("CanSendRemoteKeys",System.Windows.Data.BindingOperations.GetBinding(button,UIElement.IsEnabledProperty)?.Path.Path);
            var item=Assert.IsType<Style>(button.ContextMenu!.ItemContainerStyle);
            Assert.Contains(item.Setters.OfType<Setter>(),setter=>setter.Property==MenuItem.CommandProperty&&setter.Value is System.Windows.Data.Binding {Path.Path:"DataContext.SendRemoteKeysCommand"});
        }
        window.CloseOwnedDisplay();
    }
    /// <summary>Narrow 6 px + 1 px frame in windowed mode, none when immersive/fullscreen, never a rounded clip.</summary>
    static void AssertViewportFrames(Application app)
    {
        Assert.Equal(new Thickness(6),app.FindResource("ViewportFrameMargin"));
        foreach(bool immersive in new[]{false,true})
        {
            var view=new DesktopView{DataContext=new ViewState(immersive)};
            view.Measure(new Size(1100,720));view.Arrange(new Rect(0,0,1100,720));view.UpdateLayout();
            var frame=Frame(view.Surface);
            Assert.Equal(immersive?new Thickness(0):new Thickness(6),frame.Margin);
            Assert.Equal(immersive?new Thickness(0):new Thickness(1),frame.BorderThickness);
            Assert.Equal(immersive?1100:1100-2*6-2*1,view.Surface.ActualWidth,0.5);   // host tracks the framed size
            Assert.Equal(System.Windows.Media.Brushes.Black,view.Surface.Background);

            var window=new DesktopWindow{DataContext=new WindowState(immersive)};
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);   // let deferred bindings of an unshown window settle
            window.Measure(new Size(1100,720));window.Arrange(new Rect(0,0,1100,720));window.UpdateLayout();
            var windowFrame=Frame(window.Surface);
            Assert.Equal(immersive?new Thickness(0):new Thickness(6),windowFrame.Margin);
            Assert.Equal(immersive?new Thickness(0):new Thickness(1),windowFrame.BorderThickness);
            window.CloseOwnedDisplay();
        }
    }
}
