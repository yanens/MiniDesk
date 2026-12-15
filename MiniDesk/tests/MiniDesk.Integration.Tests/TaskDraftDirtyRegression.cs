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

/// <summary>Phase 6C regression (extended in 6D: the first task is selected on load, still clean; 6E: the account list arriving
/// after load renames the picker's placeholder in place, and the three detail tabs): selecting a saved task bound to a game account must not look edited. Before the fix the account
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
            // 6D: LoadAsync selects task 0 and its draft is not an edit.
            Assert.Same(vm.Items[0],vm.SelectedItem);Assert.True(vm.HasSelection);Assert.False(vm.IsDraftDirty,"auto-selected task 0 is dirty after load");
            view.DataContext=new Host(vm);Layout(view);
            var picker=Assert.IsType<ComboBox>(view.FindName("AccountPicker"));
            Assert.Same(vm.Items[0],vm.SelectedItem);Assert.Equal("0a1b2c3d",picker.SelectedValue as string);
            Assert.False(vm.IsDraftDirty,"auto-selected task 0 became dirty once the editor bound to it");
            // Copy log with an empty log only reports it (the clipboard is not touched).
            vm.CopyLogCommand.Execute(null);Pump();Assert.Equal(MiniDesk.Core.Localization.Text.T("TaskLogEmpty"),vm.Status);
            // 6E: Execution log is the default tab.
            var tabs=Assert.IsType<TabControl>(view.FindName("DetailTabs"));
            Assert.Equal(TasksViewModel.LogTab,vm.SelectedTab);Assert.Equal(0,tabs.SelectedIndex);
            Assert.Equal("ExecutionLogTab",((TabItem)tabs.SelectedItem).Name);

            // 6E live race: the saved account id shows a placeholder until the account list arrives, then must show its label.
            var placeholder=Assert.IsType<AccountOption>(picker.SelectedItem);
            Assert.Equal("0a1b2c3d",placeholder.Id);
            vm.GameAccounts.Apply(new GameAccountList(
                [new("0a1b2c3e","genshin_cn","bob",null,null,false),new("0a1b2c3d","genshin_cn","yan",null,null,true)],
                new Dictionary<string,string?>{["genshin_cn"]="0a1b2c3d"},new Dictionary<string,bool>{["genshin_cn"]=true}));
            Layout(view);
            var resolved=Assert.IsType<AccountOption>(picker.SelectedItem);
            Assert.Same(placeholder,resolved);   // renamed and moved in place, never removed and recreated
            Assert.Equal(("0a1b2c3d","yan"),(resolved.Id,resolved.Name));
            Assert.Equal(["","0a1b2c3e","0a1b2c3d"],vm.AccountOptions.Select(o=>o.Id));
            Assert.Equal("0a1b2c3d",vm.DraftGameAccountId);
            Assert.False(vm.IsDraftDirty,"the arriving account list made the auto-selected task dirty");
            // A language refresh relabels in place too ("Don't switch" and the accounts).
            var none=vm.AccountOptions[0];
            vm.OnLanguage();Layout(view);
            Assert.Same(none,vm.AccountOptions[0]);Assert.Same(resolved,picker.SelectedItem);Assert.False(vm.IsDraftDirty,"OnLanguage made the draft dirty");
            for(int round=0;round<2;round++)
                foreach(var (row,account) in new[]{(0,"0a1b2c3d"),(1,"0a1b2c3e"),(2,""),(0,"0a1b2c3d")})
                {
                    Assert.False(vm.IsDraftDirty,$"dirty before selecting row {row}");   // a dirty draft would open a confirmation dialog
                    int tab=row%2==0?TasksViewModel.LogTab:TasksViewModel.SettingsTab;vm.SelectedTab=tab;Layout(view);
                    vm.SelectedItem=vm.Items[row];Layout(view);
                    Assert.Same(vm.Items[row],vm.SelectedItem);
                    Assert.Equal(tab,vm.SelectedTab);Assert.Equal(tab,tabs.SelectedIndex);   // selecting a task never switches tabs
                    Assert.Equal(account,vm.DraftGameAccountId);Assert.Equal(account,picker.SelectedValue as string);
                    Assert.False(vm.IsDraftDirty,$"selecting row {row} made the draft dirty");
                    vm.GameAccounts.Reset();Layout(view);   // raises AccountsChanged: the options are synced in place
                    Assert.Equal(account,vm.DraftGameAccountId);Assert.Equal(account,picker.SelectedValue as string);
                    Assert.False(vm.IsDraftDirty,$"AccountsChanged made row {row} dirty");
                    vm.SelectedTab=TasksViewModel.AccountsTab;Layout(view);vm.SelectedTab=TasksViewModel.SettingsTab;Layout(view);
                    Assert.False(vm.IsDraftDirty,$"switching tabs made row {row} dirty");
                    Assert.Equal(TasksViewModel.SettingsTab,vm.SelectedTab);
                }
            Assert.Equal("0a1b2c3d",vm.Items[0].Item.GameAccountId);
            // A real edit is still noticed.
            vm.DraftGameAccountId="";Assert.True(vm.IsDraftDirty);
            vm.RevertTaskCommand.Execute(null);Pump();Assert.False(vm.IsDraftDirty);Assert.Equal("0a1b2c3d",vm.DraftGameAccountId);

            // Duplicate and + Add open Task settings (from the Execution log tab).
            vm.SelectedTab=TasksViewModel.LogTab;Layout(view);
            vm.DuplicateTaskCommand.Execute(null);WaitFor(()=>vm.Items.Count==4);Layout(view);
            Assert.Equal(TasksViewModel.SettingsTab,vm.SelectedTab);Assert.Equal(1,tabs.SelectedIndex);Assert.False(vm.IsDraftDirty);
            vm.SelectedTab=TasksViewModel.LogTab;Layout(view);
            vm.AddTemplateCommand.Execute(TaskTemplates.Custom);Layout(view);
            Assert.Equal(TasksViewModel.SettingsTab,vm.SelectedTab);Assert.Equal("TaskSettingsTab",((TabItem)tabs.SelectedItem).Name);
            // The log pane is a tab now: no row, splitter or toggle; logPaneHeight stays in tasks.json untouched.
            foreach(string gone in new[]{"LogRow","LogSplitter","LogToggleButton"})Assert.Null(view.FindName(gone));
            Assert.Contains("\"logPaneHeight\": 200",Read(store.FilePath));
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
