using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MiniDesk.App.Services;
using MiniDesk.App.ViewModels;
using MiniDesk.App.Views;
using MiniDesk.Core;
using MiniDesk.Core.Tasks;
using Xunit;
namespace MiniDesk.Integration.Tests;

/// <summary>Phase 6C regression: selecting a saved task bound to a game account must not look edited. Before the fix the account
/// picker's list was rebuilt on every refresh, WPF reset its SelectedValue to null and that cleared the draft's account, so every
/// selection asked "discard unsaved changes?". Runs on the WPF test thread against the real TasksView; uses a temp tasks.json and
/// runner mode without a token, so no runner, game, registry or real tasks.json is touched.</summary>
static class TaskDraftDirtyRegression
{
    sealed record Host(TasksViewModel Tasks);

    public static void Run(TasksView view)
    {
        var previous=SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        string root=Path.Combine(Path.GetTempPath(),"MiniDesk.Tests",Guid.NewGuid().ToString("N"));
        var log=new FileLog(Path.Combine(root,"logs"));
        try
        {
            var store=new TaskQueueStore(root);
            TaskQueueItem Task(string id,string account)=>TaskTemplates.Create(TaskTemplates.BetterGi) with {Id=id,Name=id,WorkingDir=@"C:\Tools\BetterGI",GameAccountId=account,ConfigPath="User/config.json"};
            Wait(store.SaveAsync(new TaskQueueConfiguration{Tasks=[Task("genshin","0a1b2c3d"),Task("genshin-2","0a1b2c3e"),Task("genshin-3","")]}));
            var vm=new TasksViewModel(store,log,new UserDialogs(),_=>null,()=>[],Path.Combine(root,"runs"));
            Wait(vm.LoadAsync());
            WaitFor(()=>vm.GameAccounts.Status.Length>0);   // background account list fails fast: runner mode without a token
            view.DataContext=new Host(vm);Layout(view);
            var picker=Assert.IsType<ComboBox>(view.FindName("AccountPicker"));
            for(int round=0;round<2;round++)
                foreach(var (row,account) in new[]{(0,"0a1b2c3d"),(1,"0a1b2c3e"),(2,""),(0,"0a1b2c3d")})
                {
                    Assert.False(vm.IsDraftDirty,$"dirty before selecting row {row}");   // a dirty draft would open a confirmation dialog
                    vm.SelectedItem=vm.Items[row];Layout(view);
                    Assert.Same(vm.Items[row],vm.SelectedItem);
                    Assert.Equal(account,vm.DraftGameAccountId);Assert.Equal(account,picker.SelectedValue as string);
                    Assert.False(vm.IsDraftDirty,$"selecting row {row} made the draft dirty");
                    vm.GameAccounts.Reset();Layout(view);   // raises AccountsChanged: the options are synced in place
                    Assert.Equal(account,vm.DraftGameAccountId);Assert.Equal(account,picker.SelectedValue as string);
                    Assert.False(vm.IsDraftDirty,$"AccountsChanged made row {row} dirty");
                    vm.SelectedTab=1;Layout(view);vm.SelectedTab=0;Layout(view);
                    Assert.False(vm.IsDraftDirty,$"switching tabs made row {row} dirty");
                }
            Assert.Equal("0a1b2c3d",vm.Items[0].Item.GameAccountId);
            // A real edit is still noticed.
            vm.DraftGameAccountId="";Assert.True(vm.IsDraftDirty);
            vm.RevertTaskCommand.Execute(null);Pump();Assert.False(vm.IsDraftDirty);Assert.Equal("0a1b2c3d",vm.DraftGameAccountId);

            // Log pane: collapse to the header, expand back to the saved height, and keep a dragged height in tasks.json.
            var logRow=Assert.IsType<RowDefinition>(view.FindName("LogRow"));
            var logList=Assert.IsType<ListBox>(view.FindName("LogList"));
            Assert.Equal(TaskQueueStore.DefaultLogPaneHeight,logRow.Height.Value);
            vm.ToggleLogCommand.Execute(null);Layout(view);
            Assert.True(vm.LogCollapsed);Assert.True(logRow.Height.IsAuto);Assert.Equal(Visibility.Collapsed,logList.Visibility);
            Assert.Equal(Visibility.Collapsed,((UIElement)view.FindName("LogSplitter")).Visibility);
            vm.ToggleLogCommand.Execute(null);Layout(view);
            Assert.False(vm.LogCollapsed);Assert.Equal(TaskQueueStore.DefaultLogPaneHeight,logRow.Height.Value);Assert.Equal(Visibility.Visible,logList.Visibility);
            vm.LogPaneHeight=900;Assert.Equal(TaskQueueStore.MaxLogPaneHeight,vm.LogPaneHeight);
            vm.LogPaneHeight=300.4;Layout(view);Assert.Equal(300,logRow.Height.Value);
            WaitFor(()=>Read(store.FilePath).Contains("\"logPaneHeight\": 300"));   // saved atomically to tasks.json
            Wait(vm.DisposeAsync().AsTask());
            view.DataContext=null;
        }
        finally
        {
            Wait(log.DisposeAsync().AsTask());
            SynchronizationContext.SetSynchronizationContext(previous);
            try {Directory.Delete(root,true);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }
    static void Layout(FrameworkElement view){Pump();view.Measure(new Size(1100,720));view.Arrange(new Rect(0,0,1100,720));view.UpdateLayout();Pump();}
    /// <summary>Runs queued dispatcher work (async continuations) on this thread.</summary>
    static void Pump()
    {
        var frame=new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,new Action(()=>frame.Continue=false));
        Dispatcher.PushFrame(frame);
    }
    static string Read(string path){try{return File.ReadAllText(path);}catch(IOException){return "";}}
    static void Wait(Task task){WaitFor(()=>task.IsCompleted);task.GetAwaiter().GetResult();}
    static void WaitFor(Func<bool> done)
    {
        var deadline=DateTime.UtcNow+TimeSpan.FromSeconds(10);
        while(!done())
        {
            if(DateTime.UtcNow>deadline)throw new TimeoutException("Tasks page regression did not settle");
            Pump();Thread.Sleep(5);
        }
    }
}
