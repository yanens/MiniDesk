using System.Windows;
namespace MiniDesk.App.Services;

/// <summary>Borderless, maximized fullscreen for one WPF window; restores the exact previous bounds and state.</summary>
public sealed class WindowFullscreen(Window window)
{
    (WindowState State,Rect Bounds)? saved;
    public Window Window {get;}=window;
    public bool IsFullscreen=>saved!=null;
    public event Action? Changed;
    public void Toggle(){if(IsFullscreen)Exit();else Enter();}
    public void Enter()
    {
        if(IsFullscreen)return;
        saved=(Window.WindowState,Window.WindowState==WindowState.Normal?new Rect(Window.Left,Window.Top,Window.Width,Window.Height):Window.RestoreBounds);
        Window.WindowState=WindowState.Normal;Window.WindowStyle=WindowStyle.None;Window.ResizeMode=ResizeMode.NoResize;Window.WindowState=WindowState.Maximized;
        Changed?.Invoke();
    }
    public void Exit()
    {
        if(saved is not {} previous)return;
        saved=null;
        Window.WindowState=WindowState.Normal;Window.WindowStyle=WindowStyle.SingleBorderWindow;Window.ResizeMode=ResizeMode.CanResize;
        if(!previous.Bounds.IsEmpty){Window.Left=previous.Bounds.Left;Window.Top=previous.Bounds.Top;Window.Width=previous.Bounds.Width;Window.Height=previous.Bounds.Height;}
        Window.WindowState=previous.State==WindowState.Minimized?WindowState.Normal:previous.State;
        Changed?.Invoke();
    }
    /// <summary>Bounds to persist: the pre-fullscreen bounds while fullscreen, otherwise the normal bounds.</summary>
    public Rect RestorableBounds=>saved is {} s?s.Bounds:Window.WindowState==WindowState.Normal&&Window.WindowStyle!=WindowStyle.None?new Rect(Window.Left,Window.Top,Window.Width,Window.Height):Window.RestoreBounds;
}
