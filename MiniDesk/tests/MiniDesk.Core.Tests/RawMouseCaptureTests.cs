using System.Drawing;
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
            // Ctrl+Alt+G is a RegisterHotKey; it may be owned by another program on this machine (fail-soft).
            bool armed=capture.Arm();
            Assert.Equal(armed,capture.IsArmed);
            Assert.Equal(armed,capture.Arm());                       // idempotent; no retry loop after a failure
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
            if(!first.Arm())return;                    // Ctrl+Alt+G owned elsewhere on this machine: nothing to transfer
            Assert.True(second.Arm());                 // takes over the single registration (first unregisters)
            Assert.False(first.IsArmed);Assert.True(second.IsArmed);
            second.Disarm();Assert.False(second.IsArmed);
            Assert.True(first.Arm());                  // free again after Disarm
            AssertNoKeyboardRawInput();
        }
        finally {first.Disarm();second.Disarm();form.Hide();}
    });
}
