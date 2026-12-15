using System.IO;
using MiniDesk.Core.Input;
using MiniDesk.Core.Settings;
using Xunit;
namespace MiniDesk.Core.Tests;

/// <summary>Phase 6F: the configurable 3D mouse toggle (default Alt+F12) and its settings.json persistence.</summary>
public class HotkeyGestureTests
{
    static HotkeyGesture Parse(string text){Assert.True(HotkeyGesture.TryParse(text,out var g,out var error),$"{text}: {error}");return Assert.IsType<HotkeyGesture>(g);}
    static string Reject(string text){Assert.False(HotkeyGesture.TryParse(text,out var g,out var error),text);Assert.Null(g);return Assert.IsType<string>(error);}

    [Fact] public void DefaultIsAltF12()
    {
        Assert.Equal("Alt+F12",HotkeyGesture.DefaultMouseBridge);
        var g=Parse(HotkeyGesture.DefaultMouseBridge);
        Assert.Equal((0x0001u,0x7Bu,"Alt+F12"),(g.Modifiers,g.VirtualKey,g.Display));
        Assert.Equal(g,HotkeyGesture.Default);
        Assert.Equal("Alt+F12",new ShortcutSettings().MouseBridgeToggle);
        Assert.Equal("Alt+F12",new ProductSettings().Shortcuts.MouseBridgeToggle);
    }
    [Theory]
    [InlineData("F8","F8",0x0000u,0x77u)]
    [InlineData("Ctrl+Alt+G","Ctrl+Alt+G",0x0003u,0x47u)]
    [InlineData("Ctrl+Shift+M","Ctrl+Shift+M",0x0006u,0x4Du)]
    [InlineData("Alt+`","Alt+`",0x0001u,0xC0u)]
    [InlineData("shift + alt + ctrl + f9","Ctrl+Alt+Shift+F9",0x0007u,0x78u)]   // canonical order, case-insensitive
    [InlineData("alt+f12","Alt+F12",0x0001u,0x7Bu)]
    [InlineData("Ctrl+F11","Ctrl+F11",0x0002u,0x7Au)]
    [InlineData("Shift+F12","Shift+F12",0x0004u,0x7Bu)]
    [InlineData("Ctrl+F4","Ctrl+F4",0x0002u,0x73u)]
    [InlineData("Alt+7","Alt+7",0x0001u,0x37u)]
    [InlineData("Control+]","Ctrl+]",0x0002u,0xDDu)]
    public void AcceptedGesturesAreCanonical(string text,string display,uint modifiers,uint key)
    {
        var g=Parse(text);
        Assert.Equal((display,modifiers,key),(g.Display,g.Modifiers,g.VirtualKey));
        Assert.Equal(g,Parse(g.Display));   // round-trips
        Assert.Equal(display,HotkeyGesture.Normalize(text));
    }
    [Theory]
    [InlineData("F12",HotkeyGesture.ErrorReserved)]          // kernel debugger
    [InlineData("F11",HotkeyGesture.ErrorReserved)]          // MiniDesk fullscreen
    [InlineData("Alt+F4",HotkeyGesture.ErrorReserved)]       // closes the window
    [InlineData("G",HotkeyGesture.ErrorNeedsCtrlOrAlt)]
    [InlineData("Shift+G",HotkeyGesture.ErrorNeedsCtrlOrAlt)]
    [InlineData("5",HotkeyGesture.ErrorNeedsCtrlOrAlt)]
    [InlineData("Win+G",HotkeyGesture.ErrorReserved)]
    [InlineData("Esc",HotkeyGesture.ErrorUnsupportedKey)]
    [InlineData("Alt+Tab",HotkeyGesture.ErrorUnsupportedKey)]
    [InlineData("Ctrl+Esc",HotkeyGesture.ErrorUnsupportedKey)]
    [InlineData("Alt+Space",HotkeyGesture.ErrorUnsupportedKey)]
    [InlineData("Ctrl+Alt+Delete",HotkeyGesture.ErrorUnsupportedKey)]
    [InlineData("Ctrl+Alt",HotkeyGesture.ErrorUnsupportedKey)]  // modifier only
    [InlineData("Ctrl+F13",HotkeyGesture.ErrorUnsupportedKey)]
    [InlineData("Ctrl+Ctrl+G",HotkeyGesture.ErrorInvalid)]
    [InlineData("Hyper+G",HotkeyGesture.ErrorInvalid)]
    [InlineData("Ctrl++",HotkeyGesture.ErrorInvalid)]
    public void UnsafeOrInvalidGesturesAreRejected(string text,string error)
    {
        Assert.Equal(error,Reject(text));
        Assert.Throws<FormatException>(()=>HotkeyGesture.Normalize(text));
    }
    [Theory][InlineData("")][InlineData("   ")][InlineData(null)]
    public void EmptyMeansDisabled(string? text)
    {
        Assert.True(HotkeyGesture.TryParse(text,out var g,out var error));
        Assert.Null(g);Assert.Null(error);
        Assert.Equal("",HotkeyGesture.Normalize(text));
    }
    [Fact] public void RecordedKeysUseTheSameRules()
    {
        Assert.True(HotkeyGesture.TryCreate(false,true,false,0x7B,out var g,out _));Assert.Equal(HotkeyGesture.Default,g);
        Assert.True(HotkeyGesture.TryCreate(false,false,false,0x77,out g,out _));Assert.Equal("F8",g!.Display);
        Assert.True(HotkeyGesture.TryCreate(false,true,false,0x7A,out g,out _));Assert.Equal("Alt+F11",g!.Display);
        foreach(var (ctrl,alt,shift,vk,error) in new[]{(false,false,false,0x7Bu,HotkeyGesture.ErrorReserved),(false,true,false,0x73u,HotkeyGesture.ErrorReserved),(false,false,false,0x7Au,HotkeyGesture.ErrorReserved),
            (false,false,true,0x47u,HotkeyGesture.ErrorNeedsCtrlOrAlt),(false,true,false,0x1Bu,HotkeyGesture.ErrorUnsupportedKey),(true,false,false,0x0Du,HotkeyGesture.ErrorUnsupportedKey),(false,true,false,0x09u,HotkeyGesture.ErrorUnsupportedKey),(true,true,false,0x2Eu,HotkeyGesture.ErrorUnsupportedKey),(false,false,false,0x2Cu,HotkeyGesture.ErrorUnsupportedKey)})
        {
            Assert.False(HotkeyGesture.TryCreate(ctrl,alt,shift,vk,out g,out var e));Assert.Null(g);Assert.Equal(error,e);
        }
        Assert.Equal(0u,HotkeyGesture.Default.Modifiers&0x0008u);   // never MOD_WIN
    }

    static string Temp(){string d=Path.Combine(Path.GetTempPath(),"MiniDeskTests",Guid.NewGuid().ToString("N"));Directory.CreateDirectory(d);return d;}
    [Fact] public async Task V3SettingsWithoutShortcutsLoadTheDefault()
    {
        var store=new ProductSettingsStore(Temp());
        // A settings.json written before 6F: schema 3, no "shortcuts" property.
        await File.WriteAllTextAsync(store.FilePath,"{\"schemaVersion\":3,\"appearance\":{\"theme\":\"dark\",\"language\":\"en-US\",\"navigationExpanded\":true},\"window\":{\"minimizeToTray\":true,\"closeBehavior\":\"hide\",\"restoreLastPosition\":true,\"left\":\"NaN\",\"top\":\"NaN\",\"width\":1100,\"height\":720},\"startup\":{},\"updates\":{\"checkAutomatically\":true,\"channel\":\"stable\",\"repository\":\"\"},\"diagnostics\":{\"logLevel\":\"Info\",\"maxLogFiles\":10,\"samplingSeconds\":3}}");
        var settings=await store.LoadAsync();
        Assert.Null(store.LoadError);Assert.Null(store.CorruptBackup);
        Assert.Equal(("dark","en-US",3),(settings.Appearance.Theme,settings.Appearance.Language,settings.SchemaVersion));
        Assert.Equal("Alt+F12",settings.Shortcuts.MouseBridgeToggle);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(store.FilePath)!,"*.bak"));
    }
    [Theory][InlineData("Ctrl+Alt+G","Ctrl+Alt+G")][InlineData("","")][InlineData("alt + f9","Alt+F9")][InlineData("F8","F8")]
    public async Task CustomAndDisabledShortcutsRoundTrip(string saved,string loaded)
    {
        var store=new ProductSettingsStore(Temp());
        var value=new ProductSettings();value.Shortcuts.MouseBridgeToggle=saved;
        await store.SaveAsync(value);
        Assert.Equal(loaded,value.Shortcuts.MouseBridgeToggle);   // normalized on save
        Assert.Contains("\"shortcuts\"",await File.ReadAllTextAsync(store.FilePath));
        var result=await store.LoadAsync();
        Assert.Null(store.LoadError);Assert.Equal(loaded,result.Shortcuts.MouseBridgeToggle);Assert.Equal(3,result.SchemaVersion);
    }
    [Theory][InlineData("F12")][InlineData("Alt+F4")][InlineData("G")][InlineData("Win+G")][InlineData("nonsense")]
    public async Task InvalidShortcutFailsValidation(string bad)
    {
        var value=new ProductSettings();value.Shortcuts.MouseBridgeToggle=bad;
        Assert.Throws<InvalidDataException>(()=>ProductSettingsStore.Validate(value));
        var store=new ProductSettingsStore(Temp());
        await Assert.ThrowsAsync<InvalidDataException>(()=>store.SaveAsync(value));
        await File.WriteAllTextAsync(store.FilePath,"{\"schemaVersion\":3,\"shortcuts\":{\"mouseBridgeToggle\":\""+bad+"\"}}");
        var loaded=await store.LoadAsync();
        Assert.NotNull(store.LoadError);Assert.Equal("Alt+F12",loaded.Shortcuts.MouseBridgeToggle);
        var nullShortcuts=new ProductSettings{Shortcuts=null!};
        Assert.Throws<InvalidDataException>(()=>ProductSettingsStore.Validate(nullShortcuts));
    }
}
