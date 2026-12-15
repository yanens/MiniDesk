using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using MiniDesk.Core.Input;
namespace MiniDesk.Windows.Input;

/// <summary>
/// Invisible 0×0 child control that captures relative mouse input for the bridge.
/// <list type="bullet">
/// <item>Only mouse Raw Input is registered, foreground-only (dwFlags = 0, hwndTarget = this control), and only
/// while capturing: no RIDEV_INPUTSINK, no global hooks. Keyboard Raw Input is never registered: registrations
/// are per process, so owning usage 0x01/0x06 would replace the RDP control's own keyboard registration and
/// break system-key redirection (Alt+Tab, Win) to the remote.</item>
/// <item>The configurable toggle hotkey (default Alt+F12) uses RegisterHotKey on this control, armed by the bridge
/// only while MiniDesk's host window is the active foreground window, and unregistered on deactivation, view-only,
/// disconnect and dispose. If another program owns the combination, arming fails soft (LastArmError keeps the
/// Win32 error) and the toolbar toggle still works.
/// Ctrl+Alt+Left/Right is the RDP control's own FocusReleased event.</item>
/// <item>While capturing, SetCapture routes every WM_MOUSE* message here, where it is swallowed, so the RDP
/// control receives no conflicting absolute mouse traffic. The cursor is hidden and confined by ClipCursor to a
/// 4×4 box in the middle of the RDP viewport.</item>
/// <item>StopCapture always calls ClipCursor(NULL) first, then ReleaseCapture, then removes the mouse
/// registration. It is safe to call repeatedly and from every fail-open path.</item>
/// </list>
/// Raw Input registrations are per process and per device class, so only one control owns each at a time;
/// registrations that existed before (e.g. another window's) are restored on release.
/// </summary>
public sealed class RawMouseCaptureControl : Control
{
    const int WM_INPUT=0x00FF,WM_SETCURSOR=0x0020,WM_CAPTURECHANGED=0x0215,WM_MOUSEFIRST=0x0200,WM_MOUSELAST=0x020E,WM_HOTKEY=0x0312;
    const uint MOD_NOREPEAT=0x4000;
    const int HotkeyId=0x4D47;   // 'MG'
    public static readonly TimeSpan HotkeyDebounce=TimeSpan.FromMilliseconds(350);
    static RawMouseCaptureControl? hotkeyOwner,mouseOwner;
    static RawInputDevice? previousMouse;
    long lastHotkey;
    bool stopping,armAttempted;
    HotkeyGesture? armedGesture,attemptedGesture;
    Rectangle clip;
    public RawMouseCaptureControl()
    {
        SetStyle(ControlStyles.Selectable,false);
        TabStop=false;Size=Size.Empty;Location=Point.Empty;
    }
    /// <summary>The toggle hotkey is registered for this control.</summary>
    public bool IsArmed=>ReferenceEquals(hotkeyOwner,this);
    /// <summary>The registered gesture (null when not armed).</summary>
    public HotkeyGesture? ArmedGesture=>IsArmed?armedGesture:null;
    /// <summary>Win32 error of the last failed RegisterHotKey (0 after success or Disarm).</summary>
    public int LastArmError {get;private set;}
    /// <summary>The last arm attempt failed because RegisterHotKey refused it (usually: another program owns the combination).</summary>
    public bool ArmFailed=>armAttempted&&!IsArmed&&LastArmError!=0;
    public bool IsCapturing=>ReferenceEquals(mouseOwner,this);
    public Rectangle ClipRectangle=>clip;
    /// <summary>Relative events from the physical mouse while capturing (UI thread).</summary>
    public event Action<MouseBridgePacket>? MouseInput;
    /// <summary>The toggle hotkey, debounced (UI thread).</summary>
    public event Action? ToggleRequested;
    /// <summary>Capture must end because mouse capture was lost (UI thread). Capture is already released.</summary>
    public event Action<string>? CaptureLost;

    /// <summary>
    /// Registers <paramref name="gesture"/> for this control. Call only while the host window is the active foreground window.
    /// null (shortcut disabled) disarms and returns false. Re-arming the same gesture is a no-op; a different gesture
    /// replaces the previous registration (capture is kept). Fail-soft: returns false (and does not retry the same
    /// gesture until <see cref="Disarm"/>) when the combination is taken; <see cref="LastArmError"/> holds the Win32 error.
    /// </summary>
    public bool Arm(HotkeyGesture? gesture)
    {
        if(IsDisposed)return false;
        if(gesture==null){Disarm();LastArmError=0;return false;}
        CreateControl();
        if(IsArmed&&armedGesture==gesture)return true;
        if(IsArmed)Unregister();                                        // gesture changed: drop the old one, keep capture
        if(armAttempted&&attemptedGesture==gesture)return false;        // failed before with this gesture: no retry loop
        armAttempted=true;attemptedGesture=gesture;
        if(hotkeyOwner is {} other&&!other.IsDisposed)other.Disarm();
        if(!Native.RegisterHotKey(Handle,HotkeyId,gesture.Modifiers|MOD_NOREPEAT,gesture.VirtualKey))
        {
            LastArmError=Marshal.GetLastWin32Error();
            if(LastArmError==0)LastArmError=-1;   // refused without an error code: still a failure
            return false;
        }
        hotkeyOwner=this;armedGesture=gesture;LastArmError=0;return true;
    }
    void Unregister()
    {
        if(!IsArmed)return;
        hotkeyOwner=null;armedGesture=null;
        if(IsHandleCreated)_ = Native.UnregisterHotKey(Handle,HotkeyId);
    }
    /// <summary>Unregisters the hotkey only (capture, if any, continues): used when the shortcut is disabled or changed while capturing.</summary>
    public void ReleaseHotkey(){armAttempted=false;attemptedGesture=null;LastArmError=0;Unregister();}
    /// <summary>Ends capture and unregisters the hotkey. Idempotent.</summary>
    public void Disarm()
    {
        StopCapture();
        armAttempted=false;attemptedGesture=null;LastArmError=0;
        Unregister();
    }
    /// <summary>Begins capture. The caller must already have given keyboard focus to the RDP input window.</summary>
    public bool StartCapture(Rectangle viewportOnScreen)
    {
        if(IsDisposed||viewportOnScreen.Width<8||viewportOnScreen.Height<8)return false;
        CreateControl();
        if(IsCapturing){UpdateClip(viewportOnScreen);return true;}
        if(mouseOwner is {} other&&!other.IsDisposed)other.StopCapture();
        previousMouse??=RawInput.Current(RawInput.UsageMouse);
        if(previousMouse is {} prior&&prior.Target==Handle)previousMouse=null;
        if(!RawInput.Register(RawInput.UsageMouse,Handle))return false;
        mouseOwner=this;
        _ = Native.SetCapture(Handle);
        UpdateClip(viewportOnScreen);
        _ = Native.SetCursor(0);
        if(Native.GetCapture()!=Handle){StopCapture();return false;}
        return true;
    }
    public void UpdateClip(Rectangle viewportOnScreen)
    {
        if(!IsCapturing)return;
        var center=new Point(viewportOnScreen.Left+viewportOnScreen.Width/2,viewportOnScreen.Top+viewportOnScreen.Height/2);
        var box=new Rectangle(center.X-2,center.Y-2,4,4);
        if(box==clip)return;
        clip=box;
        var rect=new Native.RECT{Left=box.Left,Top=box.Top,Right=box.Right,Bottom=box.Bottom};
        _ = Native.ClipCursor(ref rect);
    }
    /// <summary>Fail-open release. Order matters: ClipCursor(NULL) first so the cursor is free even if a later step throws.</summary>
    public void StopCapture()
    {
        if(stopping)return;
        stopping=true;
        try
        {
            _ = Native.ClipCursor(0);
            clip=Rectangle.Empty;
            if(IsHandleCreated&&Native.GetCapture()==Handle)_ = Native.ReleaseCapture();
            if(IsCapturing){mouseOwner=null;RawInput.Release(RawInput.UsageMouse,ref previousMouse);}
            _ = Native.SetCursor(Native.LoadCursor(0,32512));  // IDC_ARROW; the next WM_SETCURSOR restores the real one
        }
        finally {stopping=false;}
    }
    protected override void WndProc(ref Message m)
    {
        switch(m.Msg)
        {
            case WM_HOTKEY when m.WParam==HotkeyId:
                long now=Environment.TickCount64;
                if(now-lastHotkey>=HotkeyDebounce.TotalMilliseconds){lastHotkey=now;ToggleRequested?.Invoke();}
                return;
            case WM_INPUT:
                OnRawInput(m.LParam);
                base.WndProc(ref m);   // DefWindowProc performs the required cleanup
                return;
            case WM_CAPTURECHANGED:
                if(IsCapturing&&!stopping&&m.LParam!=Handle){StopCapture();CaptureLost?.Invoke("mouse capture lost");}
                return;
            case WM_SETCURSOR when IsCapturing:
                _ = Native.SetCursor(0);m.Result=1;return;
            case >=WM_MOUSEFIRST and <=WM_MOUSELAST when IsCapturing:
                _ = Native.SetCursor(0);m.Result=0;return;   // swallowed: the RDP control must not see absolute mouse traffic
        }
        base.WndProc(ref m);
    }
    void OnRawInput(nint handle)
    {
        Span<byte> buffer=stackalloc byte[64];
        if(!RawInput.TryRead(handle,buffer,out uint type,out var data))return;
        if(type==RawInput.TypeMouse&&IsCapturing)
        {
            ushort flags=BitConverter.ToUInt16(data[..2]);
            ushort buttons=BitConverter.ToUInt16(data.Slice(4,2));
            short wheel=BitConverter.ToInt16(data.Slice(6,2));
            int x=BitConverter.ToInt32(data.Slice(12,4)),y=BitConverter.ToInt32(data.Slice(16,4));
            foreach(var packet in RawMouseTranslator.Translate(flags,buttons,wheel,x,y))MouseInput?.Invoke(packet);
        }
    }
    protected override void OnHandleDestroyed(EventArgs e){Disarm();base.OnHandleDestroyed(e);}
    protected override void Dispose(bool disposing){if(disposing)Disarm();base.Dispose(disposing);}

    internal readonly record struct RawInputDevice(ushort Page,ushort Usage,uint Flags,nint Target);
    internal static class RawInput
    {
        public const ushort UsageMouse=0x02,UsageKeyboard=0x06;
        public const uint TypeMouse=0,TypeKeyboard=1;
        const uint RIDEV_REMOVE=0x00000001,RID_INPUT=0x10000003;
        [StructLayout(LayoutKind.Sequential)]
        struct RAWINPUTDEVICE {public ushort usUsagePage;public ushort usUsage;public uint dwFlags;public nint hwndTarget;}
        [StructLayout(LayoutKind.Sequential)]
        struct RAWINPUTHEADER {public uint dwType;public uint dwSize;public nint hDevice;public nint wParam;}
        [DllImport("user32.dll",SetLastError=true)]
        [return:MarshalAs(UnmanagedType.Bool)]
        static extern bool RegisterRawInputDevices([In] RAWINPUTDEVICE[] devices,uint count,uint size);
        [DllImport("user32.dll",SetLastError=true)]
        static extern uint GetRegisteredRawInputDevices([Out] RAWINPUTDEVICE[]? devices,ref uint count,uint size);
        [DllImport("user32.dll")]
        static extern unsafe uint GetRawInputData(nint rawInput,uint command,byte* data,ref uint size,uint headerSize);
        static readonly uint DeviceSize=(uint)Marshal.SizeOf<RAWINPUTDEVICE>();
        static readonly uint HeaderSize=(uint)Marshal.SizeOf<RAWINPUTHEADER>();
        /// <summary>Foreground-only mouse registration: dwFlags = 0 (never RIDEV_INPUTSINK / RIDEV_NOLEGACY). Never the keyboard.</summary>
        public static bool Register(ushort usage,nint target)=>usage==UsageMouse&&RegisterRawInputDevices([new RAWINPUTDEVICE{usUsagePage=0x01,usUsage=usage,dwFlags=0,hwndTarget=target}],1,DeviceSize);
        public static RawInputDevice? Current(ushort usage)
        {
            uint count=0;
            _ = GetRegisteredRawInputDevices(null,ref count,DeviceSize);
            if(count==0)return null;
            var devices=new RAWINPUTDEVICE[count];
            if(GetRegisteredRawInputDevices(devices,ref count,DeviceSize)==uint.MaxValue)return null;
            foreach(var d in devices.AsSpan(0,(int)Math.Min(count,(uint)devices.Length)))
                if(d.usUsagePage==0x01&&d.usUsage==usage)return new(d.usUsagePage,d.usUsage,d.dwFlags,d.hwndTarget);
            return null;
        }
        /// <summary>Removes this process's registration, then restores the one that existed before MiniDesk's (if its window still exists).</summary>
        public static void Release(ushort usage,ref RawInputDevice? previous)
        {
            _ = RegisterRawInputDevices([new RAWINPUTDEVICE{usUsagePage=0x01,usUsage=usage,dwFlags=RIDEV_REMOVE,hwndTarget=0}],1,DeviceSize);
            if(previous is {} prior&&(prior.Target==0||Native.IsWindow(prior.Target)))
                _ = RegisterRawInputDevices([new RAWINPUTDEVICE{usUsagePage=prior.Page,usUsage=prior.Usage,dwFlags=prior.Flags,hwndTarget=prior.Target}],1,DeviceSize);
            previous=null;
        }
        /// <summary>Reads one WM_INPUT record; data is the RAWMOUSE / RAWKEYBOARD payload after the header.</summary>
        public static unsafe bool TryRead(nint handle,Span<byte> buffer,out uint type,out Span<byte> data)
        {
            type=0;data=default;
            uint size=(uint)buffer.Length;
            uint read;
            fixed(byte* pointer=buffer)read=GetRawInputData(handle,RID_INPUT,pointer,ref size,HeaderSize);
            if(read==uint.MaxValue||read<HeaderSize+16)return false;
            type=BitConverter.ToUInt32(buffer[..4]);
            data=buffer.Slice((int)HeaderSize,(int)(read-HeaderSize));
            return type==TypeMouse;
        }
    }
    internal static class Native
    {
        [StructLayout(LayoutKind.Sequential)] public struct RECT {public int Left,Top,Right,Bottom;}
        [DllImport("user32.dll")] public static extern nint SetCapture(nint hwnd);
        [DllImport("user32.dll")] public static extern nint GetCapture();
        [DllImport("user32.dll")][return:MarshalAs(UnmanagedType.Bool)] public static extern bool ReleaseCapture();
        [DllImport("user32.dll")][return:MarshalAs(UnmanagedType.Bool)] public static extern bool ClipCursor(ref RECT rect);
        [DllImport("user32.dll")][return:MarshalAs(UnmanagedType.Bool)] public static extern bool ClipCursor(nint rect);
        [DllImport("user32.dll")] public static extern nint SetCursor(nint cursor);
        [DllImport("user32.dll")] public static extern nint LoadCursor(nint instance,nint name);
        [DllImport("user32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)] public static extern bool RegisterHotKey(nint hwnd,int id,uint modifiers,uint key);
        [DllImport("user32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)] public static extern bool UnregisterHotKey(nint hwnd,int id);
        [DllImport("user32.dll")][return:MarshalAs(UnmanagedType.Bool)] public static extern bool IsWindow(nint hwnd);
        [DllImport("user32.dll")] public static extern nint GetForegroundWindow();
        [DllImport("user32.dll")][return:MarshalAs(UnmanagedType.Bool)] public static extern bool GetClipCursor(out RECT rect);
    }
    /// <summary>Top-level window that currently has the foreground (watchdog).</summary>
    public static nint ForegroundWindow=>Native.GetForegroundWindow();
    /// <summary>Current system cursor clip (tests/diagnostics).</summary>
    public static Rectangle CurrentClip=>Native.GetClipCursor(out var r)?Rectangle.FromLTRB(r.Left,r.Top,r.Right,r.Bottom):Rectangle.Empty;
}
