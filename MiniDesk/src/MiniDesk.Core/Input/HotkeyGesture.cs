namespace MiniDesk.Core.Input;

/// <summary>
/// A RegisterHotKey combination: Win32 modifiers (MOD_ALT / MOD_CONTROL / MOD_SHIFT only, never MOD_WIN) plus a
/// virtual key. <see cref="Display"/> is canonical (Ctrl+Alt+Shift+Key). Only a safe subset is accepted:
/// F1–F12 (not Alt+F4, bare F11 = fullscreen, bare F12 = reserved for the kernel debugger), and letters, digits
/// and ` - = [ ] with Ctrl or Alt, so plain typing and game keys are never taken.
/// An empty setting string means "no shortcut" (valid, gesture = null).
/// </summary>
public sealed record HotkeyGesture
{
    public const string DefaultMouseBridge="Alt+F12";
    public const uint ModAlt=0x0001,ModControl=0x0002,ModShift=0x0004;
    const uint VkF1=0x70,VkF4=0x73,VkF11=0x7A,VkF12=0x7B;
    /// <summary>Error keys (localization): reasons a combination is refused.</summary>
    public const string ErrorUnsupportedKey="HotkeyErrorUnsupportedKey",ErrorNeedsCtrlOrAlt="HotkeyErrorNeedsCtrlOrAlt",ErrorReserved="HotkeyErrorReserved",ErrorInvalid="HotkeyErrorInvalid";
    static readonly Dictionary<uint,string> Punctuation=new(){[0xC0]="`",[0xBD]="-",[0xBB]="=",[0xDB]="[",[0xDD]="]"};
    HotkeyGesture(uint modifiers,uint virtualKey,string display){Modifiers=modifiers;VirtualKey=virtualKey;Display=display;}
    public uint Modifiers {get;}
    public uint VirtualKey {get;}
    public string Display {get;}
    public bool Ctrl=>(Modifiers&ModControl)!=0;
    public bool Alt=>(Modifiers&ModAlt)!=0;
    public bool Shift=>(Modifiers&ModShift)!=0;
    public static HotkeyGesture Default {get;}=Parse(DefaultMouseBridge);
    public override string ToString()=>Display;
    static HotkeyGesture Parse(string text)=>TryParse(text,out var g,out _)&&g!=null?g:throw new FormatException(text);

    /// <summary>Key name for a supported virtual key ("F12", "G", "7", "`"), else null.</summary>
    public static string? KeyName(uint virtualKey)=>virtualKey switch
    {
        >=VkF1 and <=VkF12=>"F"+(virtualKey-VkF1+1),
        >=0x41 and <=0x5A=>((char)virtualKey).ToString(),
        >=0x30 and <=0x39=>((char)virtualKey).ToString(),
        _=>Punctuation.GetValueOrDefault(virtualKey),
    };
    static uint? KeyFromName(string name)
    {
        if(name.Length>=2&&(name[0] is 'F' or 'f')&&int.TryParse(name.AsSpan(1),System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out int f)&&f is >=1 and <=24)
            return f<=12?VkF1+(uint)f-1:0x87;   // F13–F24: a real key, refused as unsupported
        if(name.Length==1)
        {
            char c=char.ToUpperInvariant(name[0]);
            if(c is >='A' and <='Z' or >='0' and <='9')return c;
            foreach(var (vk,text) in Punctuation)if(text==name)return vk;
        }
        return null;
    }

    /// <summary>Validates a recorded key press. <paramref name="virtualKey"/> is the Win32 VK of the main key.</summary>
    public static bool TryCreate(bool ctrl,bool alt,bool shift,uint virtualKey,out HotkeyGesture? gesture,out string? errorKey)
    {
        gesture=null;
        if(KeyName(virtualKey) is not {} name){errorKey=ErrorUnsupportedKey;return false;}
        bool function=virtualKey is >=VkF1 and <=VkF12;
        if(function)
        {
            bool bare=!ctrl&&!alt&&!shift;
            if((alt&&!ctrl&&!shift&&virtualKey==VkF4)||(bare&&virtualKey is VkF11 or VkF12)){errorKey=ErrorReserved;return false;}
        }
        else if(!ctrl&&!alt){errorKey=ErrorNeedsCtrlOrAlt;return false;}
        uint modifiers=(ctrl?ModControl:0)|(alt?ModAlt:0)|(shift?ModShift:0);
        string display=(ctrl?"Ctrl+":"")+(alt?"Alt+":"")+(shift?"Shift+":"")+name;
        gesture=new(modifiers,virtualKey,display);errorKey=null;return true;
    }

    /// <summary>Parses a setting ("Alt+F12", "ctrl + alt + g"). Empty/whitespace = disabled: true with gesture = null.</summary>
    public static bool TryParse(string? text,out HotkeyGesture? gesture,out string? errorKey)
    {
        gesture=null;errorKey=null;
        if(string.IsNullOrWhiteSpace(text))return true;
        if(text.Length>40){errorKey=ErrorInvalid;return false;}
        string[] parts=text.Split('+',StringSplitOptions.TrimEntries);
        // "Ctrl++" style is not supported; every part must be non-empty.
        if(parts.Any(p=>p.Length==0)){errorKey=ErrorInvalid;return false;}
        bool ctrl=false,alt=false,shift=false;
        for(int i=0;i<parts.Length-1;i++)
        {
            switch(parts[i].ToUpperInvariant())
            {
                case "CTRL" or "CONTROL" when !ctrl:ctrl=true;break;
                case "ALT" when !alt:alt=true;break;
                case "SHIFT" when !shift:shift=true;break;
                case "WIN" or "WINDOWS" or "META" or "SUPER":errorKey=ErrorReserved;return false;
                default:errorKey=ErrorInvalid;return false;
            }
        }
        string key=parts[^1];
        if(key.ToUpperInvariant() is "WIN" or "WINDOWS"){errorKey=ErrorReserved;return false;}
        if(KeyFromName(key) is not {} vk){errorKey=key.ToUpperInvariant() is "CTRL" or "CONTROL" or "ALT" or "SHIFT" or "ESC" or "ESCAPE" or "TAB" or "ENTER" or "RETURN" or "SPACE" or "DELETE" or "DEL" or "BACKSPACE" or "INSERT" or "HOME" or "END" or "PAUSE" or "PRINTSCREEN" or "PRTSC"?ErrorUnsupportedKey:ErrorInvalid;return false;}
        return TryCreate(ctrl,alt,shift,vk,out gesture,out errorKey);
    }

    /// <summary>Canonical setting text ("" for disabled); throws FormatException for an invalid value.</summary>
    public static string Normalize(string? text)=>TryParse(text,out var g,out var error)?g?.Display??"":throw new FormatException(error);
}
