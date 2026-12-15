using System.Drawing;
using MiniDesk.Core.Input;
using MiniDesk.Windows.Input;
using Xunit;
namespace MiniDesk.Core.Tests;

/// <summary>
/// Fail-open behaviour of the foreground-only capture control on a real STA window. The cursor clip is applied for
/// a few milliseconds at most and always released in finally blocks.
/// </summary>
public class RawMouseCaptureTests
{
    static async Task RunSta(Action body)
    {
        var completion=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>{try{body();completion.SetResult();}catch(Exception error){completion.SetException(error);}}){IsBackground=true};
        thread.SetApartmentState(ApartmentState.STA);thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }
    [Fact,Trait("Category","WindowsInteractive")]
    public async Task ArmCaptureAndReleaseAreForegroundOnlyAndAlwaysFailOpen()=>await RunSta(()=>
    {
        using var form=new System.Windows.Forms.Form{ShowInTaskbar=false,StartPosition=System.Windows.Forms.FormStartPosition.Manual,Location=new(-32000,-32000),Width=400,Height=300};
        using var other=new System.Windows.Forms.Panel();
        using var capture=new RawMouseCaptureControl();
        form.Controls.Add(capture);form.Controls.Add(other);form.Show();
        var lost=new List<string>();capture.CaptureLost+=lost.Add;
        try
        {
            Assert.Equal(Size.Empty,capture.Size);Assert.False(capture.TabStop);
            // The toggle (default Alt+F12) is a RegisterHotKey; it may be owned by another program on this machine (fail-soft).
            bool armed=capture.Arm(HotkeyGesture.Default);
            Assert.Equal(armed,capture.IsArmed);
            Assert.Equal(armed,capture.Arm(HotkeyGesture.Default));  // idempotent; no retry loop after a failure
            AssertNoKeyboardRawInput();                              // never replaces the RDP control's keyboard registration
            Assert.False(RawMouseCaptureControl.RawInput.Register(RawMouseCaptureControl.RawInput.UsageKeyboard,capture.Handle));
            AssertNoKeyboardRawInput();

            var viewport=new Rectangle(100,100,800,600);
            Assert.False(capture.StartCapture(new Rectangle(0,0,4,4)),"degenerate viewport refused");
            if(capture.StartCapture(viewport))
            {
                var mouse=RawMouseCaptureControl.RawInput.Current(RawMouseCaptureControl.RawInput.UsageMouse);
                Assert.NotNull(mouse);Assert.Equal(0u,mouse.Value.Flags);Assert.Equal(capture.Handle,mouse.Value.Target);
                Assert.Equal(new Rectangle(498,398,4,4),capture.ClipRectangle);
                AssertNoKeyboardRawInput();                          // capturing the mouse never touches the keyboard
                capture.UpdateClip(new Rectangle(0,0,1000,800));
                Assert.Equal(new Rectangle(498,398,4,4),capture.ClipRectangle);
                // Another window taking capture (WM_CAPTURECHANGED) must release everything immediately.
                other.Capture=true;
                Assert.Single(lost);
                Assert.False(capture.IsCapturing);Assert.Equal(Rectangle.Empty,capture.ClipRectangle);
                Assert.NotEqual(4,RawMouseCaptureControl.CurrentClip.Width);
                Assert.Null(RawMouseCaptureControl.RawInput.Current(RawMouseCaptureControl.RawInput.UsageMouse));
                other.Capture=false;
                // Explicit stop is idempotent and also frees the cursor.
                Assert.True(capture.StartCapture(viewport));
                capture.StopCapture();capture.StopCapture();
                Assert.False(capture.IsCapturing);Assert.NotEqual(4,RawMouseCaptureControl.CurrentClip.Width);
            }
            capture.Disarm();
            Assert.False(capture.IsArmed);
            AssertNoKeyboardRawInput();
        }
        finally {capture.StopCapture();capture.Disarm();form.Hide();}
        Assert.NotEqual(4,RawMouseCaptureControl.CurrentClip.Width);
    });
    static void AssertNoKeyboardRawInput()
        =>Assert.Null(RawMouseCaptureControl.RawInput.Current(RawMouseCaptureControl.RawInput.UsageKeyboard));
    [Fact,Trait("Category","WindowsInteractive")]
    public async Task HotkeyOwnershipMovesBetweenControlsAndDisarmUnregisters()=>await RunSta(()=>
    {
        using var form=new System.Windows.Forms.Form{ShowInTaskbar=false,StartPosition=System.Windows.Forms.FormStartPosition.Manual,Location=new(-32000,-32000)};
        using var first=new RawMouseCaptureControl();using var second=new RawMouseCaptureControl();
        form.Controls.Add(first);form.Controls.Add(second);form.Show();
        try
        {
            if(!first.Arm(HotkeyGesture.Default))return;   // Alt+F12 owned elsewhere on this machine: nothing to transfer
            Assert.True(second.Arm(HotkeyGesture.Default));  // takes over the single registration (first unregisters)
            Assert.False(first.IsArmed);Assert.True(second.IsArmed);
            second.Disarm();Assert.False(second.IsArmed);
            Assert.True(first.Arm(HotkeyGesture.Default));   // free again after Disarm
            AssertNoKeyboardRawInput();
        }
        finally {first.Disarm();second.Disarm();form.Hide();}
    });
    static HotkeyGesture Gesture(string text)=>HotkeyGesture.TryParse(text,out var g,out _)&&g!=null?g:throw new ArgumentException(text);
    /// <summary>The registration really belongs to nobody: a plain window can take it (then gives it back).</summary>
    static bool IsFree(nint probe,HotkeyGesture gesture)
    {
        if(!RawMouseCaptureControl.Native.RegisterHotKey(probe,0x7001,gesture.Modifiers|0x4000,gesture.VirtualKey))return false;
        Assert.True(RawMouseCaptureControl.Native.UnregisterHotKey(probe,0x7001));return true;
    }
    [Fact,Trait("Category","WindowsInteractive")]
    public async Task ArmSwitchesGesturesWithoutLeakingAndNullDisarms()=>await RunSta(()=>
    {
        using var form=new System.Windows.Forms.Form{ShowInTaskbar=false,StartPosition=System.Windows.Forms.FormStartPosition.Manual,Location=new(-32000,-32000)};
        using var capture=new RawMouseCaptureControl();using var probe=new System.Windows.Forms.Panel();
        form.Controls.Add(capture);form.Controls.Add(probe);form.Show();
        HotkeyGesture first=HotkeyGesture.Default,next=Gesture("Ctrl+Alt+Shift+F9");
        try
        {
            if(!capture.Arm(first))return;                      // Alt+F12 owned elsewhere on this machine
            Assert.Equal(first,capture.ArmedGesture);Assert.Equal(0,capture.LastArmError);Assert.False(capture.ArmFailed);
            if(capture.Arm(next))
            {
                Assert.Equal(next,capture.ArmedGesture);
                Assert.True(IsFree(probe.Handle,first),"the previous gesture stayed registered after switching");
            }
            Assert.False(capture.Arm(null));                    // disabled: unregisters, no error
            Assert.False(capture.IsArmed);Assert.Null(capture.ArmedGesture);Assert.Equal(0,capture.LastArmError);Assert.False(capture.ArmFailed);
            Assert.True(IsFree(probe.Handle,first));Assert.True(IsFree(probe.Handle,next));

            // Conflict: another window owns the combination → fail-soft with the Win32 error, no retry of the same gesture.
            Assert.True(RawMouseCaptureControl.Native.RegisterHotKey(probe.Handle,0x7002,first.Modifiers|0x4000,first.VirtualKey));
            try
            {
                Assert.False(capture.Arm(first));
                Assert.True(capture.ArmFailed);Assert.NotEqual(0,capture.LastArmError);
                Assert.False(capture.Arm(first));Assert.True(capture.ArmFailed);
                if(capture.Arm(next)){Assert.False(capture.ArmFailed);Assert.Equal(0,capture.LastArmError);}   // a different gesture is tried at once
                capture.Disarm();Assert.Equal(0,capture.LastArmError);Assert.False(capture.ArmFailed);
            }
            finally {RawMouseCaptureControl.Native.UnregisterHotKey(probe.Handle,0x7002);}
            AssertNoKeyboardRawInput();
        }
        finally {capture.Disarm();form.Hide();}
    });
}
