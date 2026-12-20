using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
                    foreach(FrameworkElement control in new FrameworkElement[]{new Button{Content="Template regression"},new TextBox{Text="Input"},new ComboBox{ItemsSource=new[]{"One","Two"},SelectedIndex=0},new FullscreenBar{IsImmersive=true},new TasksView()})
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
                    AssertThemeTokens(app,theme);
                    AssertConnectionEditor(app);
                    AssertSettingsWindow(app,appearance);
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
        // 6E: Execution log (0, default) · Task settings (1) · Game accounts (2).
        Assert.Equal(["ExecutionLogTab","TaskSettingsTab","GameAccountsTab"],tabs.Items.Cast<TabItem>().Select(t=>t.Name));
        Assert.Equal((0,1,2),(TasksView.LogTabIndex,TasksView.SettingsTabIndex,TasksView.AccountsTabIndex));
        Assert.Equal((0,1,2),(MiniDesk.App.ViewModels.TasksViewModel.LogTab,MiniDesk.App.ViewModels.TasksViewModel.SettingsTab,MiniDesk.App.ViewModels.TasksViewModel.AccountsTab));
        Assert.Equal("SelectedTab",System.Windows.Data.BindingOperations.GetBinding(tabs,Selector.SelectedIndexProperty)?.Path.Path);
        Assert.True(((TabItem)tabs.Items[0]).Content is Border {Name:"LogCard"});
        foreach(TabItem tab in tabs.Items)
        {
            tabs.SelectedItem=tab;
            view.Measure(new Size(1100,720));view.Arrange(new Rect(0,0,1100,720));view.UpdateLayout();
            Assert.True(tab.ApplyTemplate()||tab.Template!=null);
            Assert.True(tab.IsSelected);
        }
        foreach(string name in new[]{"AccountPicker","GamePicker","AccountList","DuplicateTaskButton","EditorFeedbackText","EditorActionBar","QueueSettingsExpander","LogCard","CopyLogButton","LogList","EditorStack"})Assert.NotNull(view.FindName(name));
        // 7A: "Update snapshot" beside Capture / Switch / Rename / Delete in the Game accounts tab.
        var update=Assert.IsType<Button>(view.FindName("UpdateAccountButton"));
        Assert.Equal("UpdateCommand",System.Windows.Data.BindingOperations.GetBinding(update,Button.CommandProperty)?.Path.Path);
        DependencyObject? owner=update;while(owner!=null&&owner is not TabItem)owner=LogicalTreeHelper.GetParent(owner);
        Assert.Equal("GameAccountsTab",Assert.IsType<TabItem>(owner).Name);
        // 6D: Start / Skip / Stop moved to the main window top bar.
        foreach(string gone in new[]{"ToolConfigTab","ConfigEditor","ConfigSearch","ConfigFilePicker","StartQueueButton","LogRow","LogSplitter","LogToggleButton"})Assert.Null(view.FindName(gone));
        Assert.Equal("CopyLogCommand",System.Windows.Data.BindingOperations.GetBinding((Button)view.FindName("CopyLogButton"),Button.CommandProperty)?.Path.Path);
        foreach(string style in new[]{"StatusBadge","BadgeText"})Assert.IsType<Style>(view.FindResource(style));
        var listSplitter=Assert.IsType<GridSplitter>(view.FindName("ListSplitter"));
        Assert.Equal((GridResizeDirection.Columns,GridResizeBehavior.PreviousAndNext),(listSplitter.ResizeDirection,listSplitter.ResizeBehavior));
        var list=Assert.IsType<ColumnDefinition>(view.FindName("ListColumn"));
        Assert.Equal((220d,460d),(list.MinWidth,list.MaxWidth));
        Assert.Equal(290d,list.Width.Value);
        Assert.Empty(Assert.IsType<Grid>(view.FindName("Page")).RowDefinitions);   // one full-height row: no bottom log pane
        var logList=Assert.IsType<ListBox>(view.FindName("LogList"));
        Assert.Equal(("Consolas",12d,true,VirtualizationMode.Recycling),(logList.FontFamily.Source,logList.FontSize,VirtualizingPanel.GetIsVirtualizing(logList),VirtualizingPanel.GetVirtualizationMode(logList)));
        var editor=Assert.IsType<StackPanel>(view.FindName("EditorStack"));
        Assert.True(double.IsPositiveInfinity(editor.MaxWidth));Assert.Equal(HorizontalAlignment.Stretch,editor.HorizontalAlignment);   // no floating centered form
        foreach(string icon in new[]{"IconCopy","IconChevronUp","IconChevronDown"})Assert.IsAssignableFrom<System.Windows.Media.Geometry>(app.FindResource(icon));
        TaskDraftDirtyRegression.Run(view);
    }
    /// <summary>DesktopWindow test DataContext: fullscreen flag plus the 6F 3D mouse toggle texts with the default shortcut.</summary>
    public sealed record WindowState(bool IsFullscreen)
    {
        public bool IsMouseBridgeAvailable=>true;
        public string MouseBridgeButtonText=>MiniDesk.App.ViewModels.RdpSessionViewModel.MouseBridgeButtonLabel(MiniDesk.Core.Input.HotkeyGesture.Default);
        public string MouseBridgeTooltipText=>MiniDesk.App.ViewModels.RdpSessionViewModel.MouseBridgeTooltip(MiniDesk.Core.Input.HotkeyGesture.Default,false);
    }
    public sealed record ProductHost(MiniDesk.App.ViewModels.ProductViewModel Product) : MiniDesk.App.ViewModels.IProductHost;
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
    /// <summary>The root's own remote-keys button; the FullscreenBar nested in DesktopWindow is checked separately.</summary>
    static Button RemoteKeysButton(DependencyObject root)=>Assert.Single(Logical(root).OfType<Button>(),
        b=>b.ContextMenu is {} menu&&System.Windows.Data.BindingOperations.GetBinding(menu,ItemsControl.ItemsSourceProperty)?.Path.Path=="RemoteKeyOptions"
            &&(root is FullscreenBar||!Logical(root).OfType<FullscreenBar>().Any(bar=>Logical(bar).Contains(b))));
    /// <summary>The keyboard dropdown exists in the standalone RDP window toolbar and its fullscreen bar, gated by CanSendRemoteKeys.</summary>
    static void AssertRemoteKeysMenus(Application app)
    {
        Assert.IsAssignableFrom<System.Windows.Media.Geometry>(app.FindResource("IconKeyboard"));
        var window=new DesktopWindow();
        foreach(DependencyObject root in new DependencyObject[]{window,new FullscreenBar()})
        {
            var button=RemoteKeysButton(root);
            Assert.Equal("CanSendRemoteKeys",System.Windows.Data.BindingOperations.GetBinding(button,UIElement.IsEnabledProperty)?.Path.Path);
            var item=Assert.IsType<Style>(button.ContextMenu!.ItemContainerStyle);
            Assert.Contains(item.Setters.OfType<Setter>(),setter=>setter.Property==MenuItem.CommandProperty&&setter.Value is System.Windows.Data.Binding {Path.Path:"DataContext.SendRemoteKeysCommand"});
        }
        window.CloseOwnedDisplay();
    }
    /// <summary>Standalone RDP window (Phase 6D: the only display): narrow 6 px + 1 px frame in windowed mode, none in fullscreen,
    /// never a rounded clip; the Plan-B "return to tab" button is gone.</summary>
    static void AssertViewportFrames(Application app)
    {
        Assert.Equal(new Thickness(6),app.FindResource("ViewportFrameMargin"));
        Assert.Equal(new Thickness(1),app.FindResource("ViewportFrameThickness"));
        foreach(bool fullscreen in new[]{false,true})
        {
            var window=new DesktopWindow{DataContext=new WindowState(fullscreen)};
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);   // let deferred bindings of an unshown window settle
            window.Measure(new Size(1100,720));window.Arrange(new Rect(0,0,1100,720));window.UpdateLayout();
            var windowFrame=Frame(window.Surface);
            Assert.Equal(fullscreen?new Thickness(0):new Thickness(6),windowFrame.Margin);
            Assert.Equal(fullscreen?new Thickness(0):new Thickness(1),windowFrame.BorderThickness);
            Assert.True(windowFrame.SnapsToDevicePixels);
            Assert.Equal(System.Windows.Media.Brushes.Black,window.Surface.Background);
            Assert.Null(window.FindName("ReturnButton"));
            Assert.Null(window.Owner);
            // 6F: the 3D mouse toggle shows the configured shortcut (default Alt+F12) in its label and tooltip.
            if(!fullscreen)
            {
                var toggle=Assert.IsType<System.Windows.Controls.Primitives.ToggleButton>(window.FindName("MouseBridgeToggleButton"));
                Assert.Equal(Visibility.Visible,toggle.Visibility);
                var label=Assert.IsType<TextBlock>(window.FindName("MouseBridgeButtonLabel"));
                Assert.Equal("MouseBridgeButtonText",System.Windows.Data.BindingOperations.GetBinding(label,TextBlock.TextProperty)?.Path.Path);
                Assert.Contains("Alt+F12",label.Text);
                Assert.Equal("MouseBridgeTooltipText",System.Windows.Data.BindingOperations.GetBinding(toggle,FrameworkElement.ToolTipProperty)?.Path.Path);
                Assert.Contains("Alt+F12",(string)toggle.ToolTip);
                Assert.Equal(MiniDesk.Core.Localization.Text.T("MouseBridgeToggle"),System.Windows.Automation.AutomationProperties.GetName(toggle));
                Assert.Equal(MiniDesk.Core.Localization.Text.T("MouseBridgeToggle"),MiniDesk.App.ViewModels.RdpSessionViewModel.MouseBridgeButtonLabel(null));   // disabled: no key hint
                Assert.Contains(MiniDesk.Core.Localization.Text.F("MouseBridgeHotkeyConflict","Alt+F12"),MiniDesk.App.ViewModels.RdpSessionViewModel.MouseBridgeTooltip(MiniDesk.Core.Input.HotkeyGesture.Default,true));
                // The top bar still fits at MinWidth 800 with "3D … (Alt+F12)" in every language (room left for the connection name).
                Assert.Equal(800d,window.MinWidth);
                var bar=Assert.IsType<StackPanel>(toggle.Parent);
                string language=MiniDesk.Core.Localization.Text.Current.Language;
                try
                {
                    foreach(string culture in new[]{"zh-CN","ja-JP","en-US"})
                    {
                        MiniDesk.Core.Localization.Text.Current.Change(culture);window.DataContext=new WindowState(false);
                        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                        window.Measure(new Size(800,600));window.Arrange(new Rect(0,0,800,600));window.UpdateLayout();
                        Assert.Contains("(Alt+F12)",label.Text);
                        Assert.True(bar.DesiredSize.Width<=800-16-120,$"{culture}: toolbar needs {bar.DesiredSize.Width:0} px of 800");
                    }
                }
                finally {MiniDesk.Core.Localization.Text.Current.Change(language);}
            }
            window.CloseOwnedDisplay();
        }
    }
    /// <summary>6D palette: badge brushes in both themes, the new dark palette, 6 px corners, 32 px controls and 28 px toolbar styles.</summary>
    static void AssertThemeTokens(Application app,string theme)
    {
        foreach(string key in new[]{"SuccessBadgeBrush","AccentBadgeBrush","ErrorBadgeBrush","NeutralBadgeBrush","AppBackground","NavigationBrush","SurfaceBrush","SecondarySurfaceBrush","BorderBrush","TextBrush","MutedBrush","AccentBrush","AccentHoverBrush","AccentTextBrush","SelectionBrush","SuccessBrush","ErrorBrush"})
            Assert.IsType<System.Windows.Media.SolidColorBrush>(app.FindResource(key));
        if(theme=="dark"&&!SystemParameters.HighContrast)
            foreach(var (key,color) in new[]{("AppBackground","#FF0F1117"),("NavigationBrush","#FF161922"),("SurfaceBrush","#FF1C202B"),("SecondarySurfaceBrush","#FF242938"),("BorderBrush","#FF2E3545")})
                Assert.Equal(color,((System.Windows.Media.SolidColorBrush)app.FindResource(key)).Color.ToString());
        Assert.Equal(new CornerRadius(6),app.FindResource("RadiusSmall"));
        Assert.Equal(32d,app.FindResource("ControlNormal"));
        foreach(string key in new[]{"ToolbarButton","ToolbarPrimaryButton","ToolbarDestructiveButton","ToolbarIconButton","ConnectionPill","PrimaryButton","SubtleButton","IconButton","DestructiveButton","NavigationItem","WorkbenchTab","SettingsGroup","HorizontalSplitter","VerticalSplitter","SettingsExpander"})
            Assert.IsType<Style>(app.FindResource(key));
        Assert.Contains(((Style)app.FindResource("ToolbarIconButton")).Setters.OfType<Setter>(),x=>x.Property==FrameworkElement.HeightProperty&&Equals(x.Value,28d));
        foreach(string icon in new[]{"IconEdit","IconMore","IconPlus","IconSettings","IconPlay","IconChevronDown"})Assert.IsAssignableFrom<System.Windows.Media.Geometry>(app.FindResource(icon));
    }
    /// <summary>Owned connection editor: size, sticky footer and the six cards render (no profile is saved: no DataContext).</summary>
    static void AssertConnectionEditor(Application app)
    {
        var editor=new ConnectionEditorWindow();
        Assert.Equal((640d,660d,540d,500d,ResizeMode.CanResize),(editor.Width,editor.Height,editor.MinWidth,editor.MinHeight,editor.ResizeMode));
        Assert.Equal(WindowStartupLocation.CenterOwner,editor.WindowStartupLocation);
        foreach(string name in new[]{"Footer","SaveButton","CancelButton","StatusText","EditorScroll","GeneralCard","CredentialsCard","DisplayCard","InputCard","BridgeCard","SecurityCard","NameBox"})Assert.NotNull(editor.FindName(name));
        Assert.Equal(Dock.Bottom,DockPanel.GetDock((UIElement)editor.FindName("Footer")));
        editor.Measure(new Size(640,660));editor.Arrange(new Rect(0,0,640,660));editor.UpdateLayout();
        editor.Close();
    }
    /// <summary>Owned single-instance Settings window: three tabs, tab switching, sticky footer bound to Product.Save/Status.</summary>
    static void AssertSettingsWindow(Application app,AppearanceService appearance)
    {
        var settings=new SettingsWindow();
        AssertHotkeyRecorder(settings,appearance);
        Assert.Equal((780d,660d,640d,520d),(settings.Width,settings.Height,settings.MinWidth,settings.MinHeight));
        var tabs=Assert.IsType<TabControl>(settings.FindName("SettingsTabs"));
        Assert.Equal(["GeneralTab","LogsTab","AboutTab"],tabs.Items.Cast<TabItem>().Select(t=>t.Name));
        foreach(int index in new[]{SettingsWindow.LogsTabIndex,SettingsWindow.AboutTabIndex,SettingsWindow.GeneralTabIndex})
        {
            settings.SelectTab(index);Assert.Equal(index,tabs.SelectedIndex);
            settings.Measure(new Size(780,660));settings.Arrange(new Rect(0,0,780,660));settings.UpdateLayout();
        }
        settings.SelectTab(9);Assert.Equal(SettingsWindow.AboutTabIndex,tabs.SelectedIndex);
        Assert.Equal("Product.SaveCommand",System.Windows.Data.BindingOperations.GetBinding((Button)settings.FindName("SaveButton"),Button.CommandProperty)?.Path.Path);
        Assert.Equal("Product.Status",System.Windows.Data.BindingOperations.GetBinding((TextBlock)settings.FindName("StatusText"),TextBlock.TextProperty)?.Path.Path);
        foreach(string name in new[]{"LogGrid","LogLevelFilter","LogSearchBox","LogDetails","CloseButton"})Assert.NotNull(settings.FindName(name));
        settings.Close();
    }
    /// <summary>6F: Settings › General › Shortcuts recorder (MouseBridgeHotkeyBox inside GeneralTab) and its key handling.</summary>
    static void AssertHotkeyRecorder(SettingsWindow settings,AppearanceService appearance)
    {
        string root=Path.Combine(Path.GetTempPath(),"MiniDeskTests",Guid.NewGuid().ToString("N"));
        var log=new MiniDesk.Core.FileLog(Path.Combine(root,"logs"));
        using var product=new MiniDesk.App.ViewModels.ProductViewModel(new MiniDesk.Core.Settings.ProductSettings(),new MiniDesk.Core.Settings.ProductSettingsStore(root),appearance,log,new UserDialogs(),()=>new{},()=>new{});
        settings.DataContext=new ProductHost(product);
        var box=Assert.IsType<TextBox>(settings.FindName("MouseBridgeHotkeyBox"));
        DependencyObject? node=box;while(node!=null&&node is not TabItem)node=LogicalTreeHelper.GetParent(node);
        Assert.Equal("GeneralTab",Assert.IsType<TabItem>(node).Name);
        Assert.True(box.IsReadOnly);Assert.Equal(System.Windows.Input.Cursors.Hand,box.Cursor);
        foreach(string name in new[]{"ShortcutsCard","ResetHotkeyButton","ClearHotkeyButton","HotkeyErrorText"})Assert.NotNull(settings.FindName(name));
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);   // let bindings of the unshown window settle
        settings.SelectTab(SettingsWindow.GeneralTabIndex);settings.Measure(new Size(780,660));settings.Arrange(new Rect(0,0,780,660));settings.UpdateLayout();
        Assert.Equal("Alt+F12",box.Text);Assert.Equal(MiniDesk.Core.Input.HotkeyGesture.Default,product.SavedMouseBridgeHotkey);
        product.IsRecordingHotkey=true;Assert.Equal(MiniDesk.Core.Localization.Text.T("HotkeyRecordPrompt"),box.Text);
        // Modifier-only presses wait; refused combinations keep the old shortcut and explain why.
        Assert.Equal(SettingsWindow.RecordResult.Waiting,SettingsWindow.Record(product,System.Windows.Input.Key.LeftAlt,false,true,false));
        foreach(var (key,ctrl,alt,shift,error) in new[]{(System.Windows.Input.Key.F12,false,false,false,"HotkeyErrorReserved"),(System.Windows.Input.Key.F4,false,true,false,"HotkeyErrorReserved"),(System.Windows.Input.Key.F11,false,false,false,"HotkeyErrorReserved"),(System.Windows.Input.Key.G,false,false,false,"HotkeyErrorNeedsCtrlOrAlt"),(System.Windows.Input.Key.Tab,false,true,false,"HotkeyErrorUnsupportedKey")})
        {
            Assert.Equal(SettingsWindow.RecordResult.Rejected,SettingsWindow.Record(product,key,ctrl,alt,shift));
            Assert.Equal(error,product.HotkeyErrorKey);Assert.True(product.HasHotkeyError);Assert.Equal("Alt+F12",product.MouseBridgeHotkey);
        }
        Assert.Equal(SettingsWindow.RecordResult.Rejected,SettingsWindow.Record(product,System.Windows.Input.Key.G,false,false,false,win:true));Assert.Equal("HotkeyErrorReserved",product.HotkeyErrorKey);
        Assert.Equal(SettingsWindow.RecordResult.Done,SettingsWindow.Record(product,System.Windows.Input.Key.G,true,true,false));
        Assert.Equal("Ctrl+Alt+G",product.MouseBridgeHotkey);Assert.False(product.HasHotkeyError);
        Assert.Equal(SettingsWindow.RecordResult.Done,SettingsWindow.Record(product,System.Windows.Input.Key.Escape,false,false,false));Assert.Equal("Ctrl+Alt+G",product.MouseBridgeHotkey);   // Esc cancels
        Assert.Equal(SettingsWindow.RecordResult.Done,SettingsWindow.Record(product,System.Windows.Input.Key.Back,false,false,false));Assert.Equal("",product.MouseBridgeHotkey);       // Backspace clears
        product.IsRecordingHotkey=false;System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);Assert.Equal(MiniDesk.Core.Localization.Text.T("HotkeyDisabled"),box.Text);
        product.ResetMouseBridgeHotkeyCommand.Execute(null);Assert.Equal("Alt+F12",product.Settings.Shortcuts.MouseBridgeToggle);
        product.ClearMouseBridgeHotkeyCommand.Execute(null);Assert.Equal("",product.Settings.Shortcuts.MouseBridgeToggle);
        product.MouseBridgeHotkey="F12";Assert.Equal("",product.MouseBridgeHotkey);   // invalid text is ignored
        Assert.Equal(MiniDesk.Core.Input.HotkeyGesture.Default,product.SavedMouseBridgeHotkey);   // unsaved edits never reach open RDP windows
        settings.DataContext=null;
        try {Directory.Delete(root,true);}catch(IOException){}catch(UnauthorizedAccessException){}
    }
}
