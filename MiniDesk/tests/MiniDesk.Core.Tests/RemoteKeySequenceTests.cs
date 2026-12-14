using MiniDesk.Core.Input;
using Xunit;
namespace MiniDesk.Core.Tests;

public class RemoteKeySequenceTests
{
    public static TheoryData<RemoteKeyCombo> Combos=>[..RemoteKeySequence.All];
    [Fact] public void AllSixShortcutsAreOffered()=>Assert.Equal(
        [RemoteKeyCombo.Win,RemoteKeyCombo.WinTab,RemoteKeyCombo.AltTab,RemoteKeyCombo.WinD,RemoteKeyCombo.CtrlShiftEsc,RemoteKeyCombo.CtrlAltEnd],RemoteKeySequence.All);
    [Theory,MemberData(nameof(Combos))]
    public void EverySequenceIsBalancedAndReleasesInReverseOrder(RemoteKeyCombo combo)
    {
        var keys=RemoteKeySequence.Keys(combo);
        var events=RemoteKeySequence.Build(combo);
        Assert.InRange(events.Length,2,RemoteKeySequence.MaxEvents);
        Assert.Equal(keys.Count*2,events.Length);
        Assert.Equal(keys,events.Take(keys.Count).Select(e=>e.Key));
        Assert.All(events.Take(keys.Count),e=>Assert.False(e.Up));
        Assert.Equal(keys.Reverse(),events.Skip(keys.Count).Select(e=>e.Key));
        Assert.All(events.Skip(keys.Count),e=>Assert.True(e.Up));
        // Never more held than pressed at any point, and nothing held at the end.
        var held=new HashSet<RemoteKey>();
        foreach(var e in events){if(e.Up)Assert.True(held.Remove(e.Key));else Assert.True(held.Add(e.Key));}
        Assert.Empty(held);
    }
    [Fact] public void KeyDataIsTheWmKeyDownLParamDocumentedForSendKeys()
    {
        // Tab down: repeat 1, scan 0x0F in bits 16..23.
        Assert.Equal(0x000F0001,RemoteKeySequence.Encode(RemoteKey.Tab,up:false,altHeld:false));
        // Tab up: plus previous-state (bit 30) and transition (bit 31).
        Assert.Equal(unchecked((int)0xC00F0001),RemoteKeySequence.Encode(RemoteKey.Tab,up:true,altHeld:false));
        // Left Win is an E0 key: extended flag in bit 24.
        Assert.Equal(0x015B0001,RemoteKeySequence.Encode(RemoteKey.LeftWin,up:false,altHeld:false));
        Assert.Equal(0x014F0001,RemoteKeySequence.Encode(RemoteKey.End,up:false,altHeld:false));
        // Keys pressed while Alt is held carry the context code (bit 29).
        Assert.Equal(0x200F0001,RemoteKeySequence.Encode(RemoteKey.Tab,up:false,altHeld:true));
    }
    [Fact] public void AltTabSequenceExactValues()
    {
        var events=RemoteKeySequence.Build(RemoteKeyCombo.AltTab);
        Assert.Equal([0x20380001,0x200F0001,unchecked((int)0xE00F0001),unchecked((int)0xC0380001)],events.Select(e=>e.KeyData).ToArray());
        Assert.Equal([false,false,true,true],events.Select(e=>e.Up).ToArray());
    }
    [Fact] public void CtrlAltEndUsesExtendedEndAndNeverCtrlAltDel()
    {
        var events=RemoteKeySequence.Build(RemoteKeyCombo.CtrlAltEnd);
        Assert.Equal([0x1D,0x38,0x4F,0x4F,0x38,0x1D],events.Select(e=>(int)e.Key.ScanCode).ToArray());
        Assert.DoesNotContain(events,e=>e.Key.ScanCode==0x53);   // Delete
        Assert.True(events[2].Key.Extended);
    }
    [Theory]
    [InlineData(RemoteKeyCombo.Win,"Win")]
    [InlineData(RemoteKeyCombo.WinTab,"Win + Tab")]
    [InlineData(RemoteKeyCombo.AltTab,"Alt + Tab")]
    [InlineData(RemoteKeyCombo.WinD,"Win + D")]
    [InlineData(RemoteKeyCombo.CtrlShiftEsc,"Ctrl + Shift + Esc")]
    [InlineData(RemoteKeyCombo.CtrlAltEnd,"Ctrl + Alt + End")]
    public void DisplayMatchesKeycaps(RemoteKeyCombo combo,string expected)=>Assert.Equal(expected,RemoteKeySequence.Display(combo));
    [Fact] public void UnknownComboIsRejected()=>Assert.Throws<ArgumentOutOfRangeException>(()=>RemoteKeySequence.Build((RemoteKeyCombo)99));
}
