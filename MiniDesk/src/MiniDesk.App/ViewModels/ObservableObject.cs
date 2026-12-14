using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
namespace MiniDesk.App.ViewModels;
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Set<T>(ref T field,T value,[CallerMemberName]string? name=null) { if(EqualityComparer<T>.Default.Equals(field,value)) return; field=value; Raise(name); }
    protected void Raise([CallerMemberName]string? name=null)=>PropertyChanged?.Invoke(this,new(name));
}
public sealed class AsyncCommand(Func<Task> run,Func<bool>? enabled=null) : ICommand
{
    bool running;
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? p)=>!running && (enabled?.Invoke()??true);
    public async void Execute(object? p) { if(!CanExecute(p)) return; running=true; Refresh(); try { await run(); } finally { running=false; Refresh(); } }
    public void Refresh()=>CanExecuteChanged?.Invoke(this,EventArgs.Empty);
}
/// <summary>Async command with a parameter (launcher cards, tab buttons).</summary>
public sealed class RelayCommand(Func<object?,Task> run,Func<object?,bool>? enabled=null) : ICommand
{
    bool running;
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? p)=>!running && (enabled?.Invoke(p)??true);
    public async void Execute(object? p) { if(!CanExecute(p)) return; running=true; Refresh(); try { await run(p); } finally { running=false; Refresh(); } }
    public void Refresh()=>CanExecuteChanged?.Invoke(this,EventArgs.Empty);
}
