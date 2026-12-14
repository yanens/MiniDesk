using System.Runtime.InteropServices;
namespace MiniDesk.Windows.Native;
public static class WindowScope
{
    delegate bool EnumChildProc(nint hwnd,nint lParam);
    [DllImport("user32.dll",ExactSpelling=true)]
    static extern nint GetFocus();
    [DllImport("user32.dll",ExactSpelling=true)]
    static extern nint SetFocus(nint hwnd);
    [DllImport("user32.dll",ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool IsChild(nint parent,nint child);
    [DllImport("user32.dll",ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll",ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll",ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int GetClassNameW(nint hwnd,char[] buffer,int maxCount);
    [DllImport("user32.dll",ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool EnumChildWindows(nint parent,EnumChildProc callback,nint lParam);
    [DllImport("user32.dll",ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool EnableWindow(nint hwnd,[MarshalAs(UnmanagedType.Bool)] bool enable);
    [StructLayout(LayoutKind.Sequential)]
    struct RAWINPUTDEVICE {public ushort usUsagePage;public ushort usUsage;public uint dwFlags;public nint hwndTarget;}
    [DllImport("user32.dll",ExactSpelling=true,SetLastError=true)]
    static extern uint GetRegisteredRawInputDevices([Out] RAWINPUTDEVICE[]? devices,ref uint count,uint size);
    public static nint FocusedWindow=>GetFocus();
    /// <summary>Window class name ("" when the handle is null or gone).</summary>
    public static string ClassName(nint hwnd)
    {
        if(hwnd==0||!IsWindow(hwnd))return "";
        char[] buffer=new char[128];
        int length=GetClassNameW(hwnd,buffer,buffer.Length);
        return length>0?new string(buffer,0,length):"";
    }
    /// <summary>Class of this thread's keyboard-focus window, or "none".</summary>
    public static string FocusedClassName=>GetFocus() is var focus&&focus!=0?ClassName(focus):"none";
    /// <summary>
    /// This process's keyboard Raw Input registration (usage page 0x01, usage 0x06), read-only, for diagnostics:
    /// "none", or "&lt;target class&gt;:0x&lt;flags&gt;". Registrations are per process, so MiniDesk must never own this one
    /// while the RDP control relies on its own.
    /// </summary>
    public static string DescribeKeyboardRawInput()
    {
        uint size=(uint)Marshal.SizeOf<RAWINPUTDEVICE>(),count=0;
        _ = GetRegisteredRawInputDevices(null,ref count,size);
        if(count==0)return "none";
        var devices=new RAWINPUTDEVICE[count];
        uint read=GetRegisteredRawInputDevices(devices,ref count,size);
        if(read==uint.MaxValue)return "unknown";
        foreach(var device in devices.AsSpan(0,(int)Math.Min(read,(uint)devices.Length)))
            if(device.usUsagePage==0x01&&device.usUsage==0x06)
                return $"{(device.hwndTarget==0?"focus":ClassName(device.hwndTarget) is {Length:>0} cls?cls:"gone")}:0x{device.dwFlags:X}";
        return "none";
    }
    /// <summary>Enables/disables input for one of this process's own windows (view-only lock). Not a hook and not cross-process.</summary>
    public static bool SetEnabled(nint hwnd,bool enabled)
    {
        if(hwnd==0||!IsWindow(hwnd))return false;
        _ = EnableWindow(hwnd,enabled);
        return IsWindowEnabled(hwnd)==enabled;
    }
    /// <summary>Re-enables every disabled descendant of one of this process's own windows. Returns how many were re-enabled.</summary>
    public static int EnableDisabledDescendants(nint root)
    {
        if(root==0||!IsWindow(root))return 0;
        var disabled=new List<nint>();
        EnumChildWindows(root,(hwnd,_)=>{if(!IsWindowEnabled(hwnd))disabled.Add(hwnd);return true;},0);
        foreach(nint hwnd in disabled)_ = EnableWindow(hwnd,true);
        return disabled.Count;
    }
    public static bool IsEnabled(nint hwnd)=>hwnd!=0&&IsWindow(hwnd)&&IsWindowEnabled(hwnd);
    public static bool Contains(nint parent,nint child)=>parent!=0&&child!=0&&(parent==child||IsChild(parent,child));
    public static nint FindInputTarget(nint root,bool includeDisabled=false)
    {
        if(root==0||!IsWindow(root))return 0;
        nint inputHandler=0,container=0,deepest=0;
        char[] buffer=new char[128];
        EnumChildWindows(root,(hwnd,_)=>
        {
            if(!IsWindowVisible(hwnd)||(!includeDisabled&&!IsWindowEnabled(hwnd)))return true;
            deepest=hwnd;
            int length=GetClassNameW(hwnd,buffer,buffer.Length);
            if(length>0)
            {
                var name=buffer.AsSpan(0,length);
                if(name.Equals("IHWindowClass",StringComparison.OrdinalIgnoreCase)){inputHandler=hwnd;return false;}
                if(name.Equals("UIContainerClass",StringComparison.OrdinalIgnoreCase)||name.Equals("UIMainClass",StringComparison.OrdinalIgnoreCase))container=hwnd;
            }
            return true;
        },0);
        return inputHandler!=0?inputHandler:container!=0?container:deepest!=0?deepest:root;
    }
    /// <summary>
    /// Puts Win32 keyboard focus on the deepest input window inside root (IHWindowClass for the RDP control).
    /// Focus on root itself only counts when root has no better input child: the RDP control forwards keys to the
    /// remote only from its input window.
    /// </summary>
    public static bool TryFocus(nint root,ref nint cachedTarget)
    {
        if(root==0||!IsWindow(root))return false;
        nint focused=GetFocus();
        if(focused!=root&&Contains(root,focused))return true;
        nint target=cachedTarget;
        if(target==0||!IsWindow(target)||!IsWindowVisible(target)||!IsWindowEnabled(target)||!Contains(root,target))
        {
            target=FindInputTarget(root);
            cachedTarget=target!=root?target:0;
        }
        if(target==0)return false;
        _ = SetFocus(target);
        if(Contains(root,GetFocus()))return true;
        if(target!=root)
        {
            cachedTarget=0;
            _ = SetFocus(root);
            return Contains(root,GetFocus());
        }
        return false;
    }
}
