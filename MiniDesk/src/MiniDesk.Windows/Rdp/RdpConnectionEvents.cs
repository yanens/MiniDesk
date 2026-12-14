using System.Runtime.InteropServices;
namespace MiniDesk.Windows.Rdp;
[ComVisible(true), Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IRdpEvents
{
    [DispId(1)] void Connecting();
    [DispId(2)] void Connected();
    [DispId(3)] void LoginComplete();
    [DispId(4)] void Disconnected(int reason);
    [DispId(10)] void FatalError(int code);
    [DispId(12)] void DesktopSizeChanged(int width,int height);
    [DispId(23)] void OnFocusReleased(int direction);
    [DispId(26)] void OnMouseInputModeChanged(bool isRelativeMouseMode);
}
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class RdpConnectionEvents(
    Action<string,int> callback,
    Action<int,int>? resized=null,
    Action<int>? focusReleased=null,
    Action<bool>? mouseInputModeChanged=null) : IRdpEvents
{
    public void Connecting()=>callback("Connecting",0);
    public void Connected()=>callback("TransportConnected",0);
    public void LoginComplete()=>callback("LoginComplete",0);
    public void Disconnected(int reason)=>callback("Disconnected",reason);
    public void FatalError(int code)=>callback("FatalError",code);
    public void DesktopSizeChanged(int width,int height)=>resized?.Invoke(width,height);
    public void OnFocusReleased(int direction)=>focusReleased?.Invoke(direction);
    public void OnMouseInputModeChanged(bool isRelativeMouseMode)=>mouseInputModeChanged?.Invoke(isRelativeMouseMode);
}
