namespace MiniDesk.Core.Input;

/// <summary>System shortcuts the toolbar can send to the remote session through IMsRdpClientNonScriptable::SendKeys.</summary>
public enum RemoteKeyCombo
{
    /// <summary>Start menu.</summary>
    Win,
    /// <summary>Task View.</summary>
    WinTab,
    /// <summary>Switch to the previous window.</summary>
    AltTab,
    /// <summary>Show or restore the desktop.</summary>
    WinD,
    /// <summary>Task Manager.</summary>
    CtrlShiftEsc,
    /// <summary>Windows Security screen (the RDP equivalent of Ctrl+Alt+Del).</summary>
    CtrlAltEnd,
}

/// <summary>A key by its set-1 scan code; <see cref="Extended"/> is the E0 prefix.</summary>
public readonly record struct RemoteKey(byte ScanCode,bool Extended,string Name)
{
    public static readonly RemoteKey LeftCtrl=new(0x1D,false,"Ctrl");
    public static readonly RemoteKey LeftShift=new(0x2A,false,"Shift");
    public static readonly RemoteKey LeftAlt=new(0x38,false,"Alt");
    public static readonly RemoteKey LeftWin=new(0x5B,true,"Win");
    public static readonly RemoteKey Tab=new(0x0F,false,"Tab");
    public static readonly RemoteKey D=new(0x20,false,"D");
    public static readonly RemoteKey Escape=new(0x01,false,"Esc");
    public static readonly RemoteKey End=new(0x4F,true,"End");
}

/// <summary>One SendKeys element: <see cref="KeyData"/> goes to plKeyData, <see cref="Up"/> to pbArrayKeyUp.</summary>
public readonly record struct RemoteKeyEvent(RemoteKey Key,bool Up,int KeyData);

/// <summary>
/// Pure builder for SendKeys input; no COM. Per the IMsRdpClientNonScriptable::SendKeys reference, each plKeyData
/// entry is the WM_KEYDOWN lParam of the keystroke (not a bare scan code):
/// bits 0..15 repeat count (1), 16..23 scan code, 24 extended key, 29 context code (Alt held),
/// 30 previous key state and 31 transition state (both 1 for a key-up). At most 20 keys per call.
/// </summary>
public static class RemoteKeySequence
{
    public const int MaxEvents=20;
    public static readonly RemoteKeyCombo[] All=Enum.GetValues<RemoteKeyCombo>();
    /// <summary>Keys in press order; release happens in reverse order.</summary>
    public static IReadOnlyList<RemoteKey> Keys(RemoteKeyCombo combo)=>combo switch
    {
        RemoteKeyCombo.Win=>[RemoteKey.LeftWin],
        RemoteKeyCombo.WinTab=>[RemoteKey.LeftWin,RemoteKey.Tab],
        RemoteKeyCombo.AltTab=>[RemoteKey.LeftAlt,RemoteKey.Tab],
        RemoteKeyCombo.WinD=>[RemoteKey.LeftWin,RemoteKey.D],
        RemoteKeyCombo.CtrlShiftEsc=>[RemoteKey.LeftCtrl,RemoteKey.LeftShift,RemoteKey.Escape],
        RemoteKeyCombo.CtrlAltEnd=>[RemoteKey.LeftCtrl,RemoteKey.LeftAlt,RemoteKey.End],
        _=>throw new ArgumentOutOfRangeException(nameof(combo)),
    };
    /// <summary>"Win + Tab" style label (key names are not localized; they match the physical keycaps).</summary>
    public static string Display(RemoteKeyCombo combo)=>string.Join(" + ",Keys(combo).Select(k=>k.Name));
    /// <summary>Balanced sequence: every key down in order, then every key up in reverse order.</summary>
    public static RemoteKeyEvent[] Build(RemoteKeyCombo combo)
    {
        var keys=Keys(combo);
        var events=new List<RemoteKeyEvent>(keys.Count*2);
        bool alt=false;
        foreach(var key in keys)
        {
            if(key==RemoteKey.LeftAlt)alt=true;
            events.Add(new(key,false,Encode(key,up:false,altHeld:alt)));
        }
        for(int i=keys.Count-1;i>=0;i--)
        {
            var key=keys[i];
            if(key==RemoteKey.LeftAlt)alt=false;
            events.Add(new(key,true,Encode(key,up:true,altHeld:alt)));
        }
        if(events.Count>MaxEvents)throw new InvalidOperationException("SendKeys accepts at most 20 keys per call.");
        return [..events];
    }
    /// <summary>WM_KEYDOWN/WM_KEYUP-style lParam for one keystroke.</summary>
    public static int Encode(RemoteKey key,bool up,bool altHeld)
    {
        uint data=1u|(uint)key.ScanCode<<16;
        if(key.Extended)data|=1u<<24;
        if(altHeld)data|=1u<<29;
        if(up)data|=1u<<30|1u<<31;
        return unchecked((int)data);
    }
}
