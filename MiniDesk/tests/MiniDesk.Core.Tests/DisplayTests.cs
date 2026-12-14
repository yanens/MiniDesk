using MiniDesk.Core.Displays;
using MiniDesk.Core.Windows;
using Xunit;
namespace MiniDesk.Core.Tests;
public class DisplayTests
{
    [Theory][InlineData(1920,1080,800,600,800,450)][InlineData(1280,720,1920,1080,1920,1080)][InlineData(2560,1440,900,900,900,506)]
    public void FitIsUniformWithLetterbox(int rw,int rh,int vw,int vh,int w,int h)
    {var r=DisplayGeometry.Arrange(new(rw,rh),new(vw,vh),DisplayMode.Fit);Assert.Equal(w,r.Width);Assert.Equal(h,r.Height);Assert.True(r.X>=0&&r.Y>=0);Assert.InRange(Math.Abs((double)r.Width/r.Height-(double)rw/rh),0,0.005);}
    [Fact] public void FillCropsUniformlyInNativeViewport()
    {var r=DisplayGeometry.Arrange(new(1920,1080),new(800,600),DisplayMode.Fill);Assert.Equal(600,r.Height);Assert.True(r.X<0);Assert.Equal(0,r.Y);Assert.InRange(r.Width,1066,1067);}
    [Fact] public void ActualRetainsPixelDimensions()
    {var r=DisplayGeometry.Arrange(new(1920,1080),new(800,600),DisplayMode.Actual);Assert.Equal(1920,r.Width);Assert.Equal(1080,r.Height);Assert.Equal(1,r.Scale);}
    [Theory][InlineData(1,800,600)][InlineData(1.25,1000,750)][InlineData(1.5,1200,900)][InlineData(2,1600,1200)]
    public void DipConvertsExactlyOnce(double dpi,int width,int height)=>Assert.Equal(new PixelSize(width,height),DisplayGeometry.FromDip(800,600,dpi,dpi));
    [Fact] public void NonFiniteDipRejected()=>Assert.Throws<ArgumentOutOfRangeException>(()=>DisplayGeometry.FromDip(double.NaN,600,1,1));
    [Theory][InlineData(799,600)][InlineData(800,599)][InlineData(3841,2160)][InlineData(1280,3000)]
    public void UnsupportedInputRejected(int width,int height)=>Assert.Throws<InvalidDataException>(()=>DisplayGeometry.ValidateResolution(new(width,height)));
    [Fact] public void FourKAndCustomConservativelyValidated()
    {DisplayGeometry.ValidateResolution(new(2560,1440));DisplayGeometry.ValidateResolution(new(1366,768));DisplayGeometry.ValidateResolution(new(3840,2160));Assert.Equal(new PixelSize(3840,600),DisplayGeometry.Normalize(new(8000,200)));}
    [Fact] public void DebounceEmitsLastSizeOnceAfterQuietPeriod()
    {
        var d=new ResizeDebouncer();d.Submit(new(800,600),TimeSpan.Zero);d.Submit(new(1000,800),TimeSpan.FromMilliseconds(200));
        Assert.False(d.TryTake(TimeSpan.FromMilliseconds(350),out _));Assert.True(d.TryTake(TimeSpan.FromMilliseconds(550),out var value));Assert.Equal(new PixelSize(1000,800),value);Assert.False(d.TryTake(TimeSpan.FromSeconds(2),out _));
    }
    [Fact] public void ResizeRequestIsNotActualUntilConfirmed()
    {
        var r=new ResolutionTracker();Assert.True(r.Begin(new(1920,1080),TimeSpan.Zero));Assert.Null(r.Actual);Assert.NotNull(r.Pending);
        Assert.False(r.Begin(new(1280,720),TimeSpan.Zero));r.Confirm(new(1920,1080));Assert.Null(r.Pending);Assert.Equal(new PixelSize(1920,1080),r.Actual);Assert.False(r.Begin(new(1928,1088),TimeSpan.Zero));
    }
    [Fact] public void TimeoutRetainsLastActualAndStopsAutomaticRetry()
    {
        var r=new ResolutionTracker();r.Confirm(new(1280,720));Assert.True(r.Begin(new(1920,1080),TimeSpan.Zero));Assert.True(r.Expire(TimeSpan.FromSeconds(4)));Assert.True(r.ReconnectRequired);Assert.Equal(new PixelSize(1280,720),r.Actual);Assert.False(r.Begin(new(1920,1080),TimeSpan.FromSeconds(5)));r.Retry();Assert.True(r.Begin(new(1920,1080),TimeSpan.FromSeconds(6)));
    }
    [Fact] public void RejectedOrConstrainedRemoteSizeIsNotFalseSuccess()
    {var r=new ResolutionTracker();r.Begin(new(1920,1080),TimeSpan.Zero);r.Confirm(new(1600,900));Assert.True(r.ReconnectRequired);Assert.Equal(new PixelSize(1600,900),r.Actual);}
    [Fact] public void DisplayOpenClosePolicyDoesNotCreateSessions()
    {
        var p=new DesktopPresentationState();Assert.True(p.Begin(DesktopLocation.Detached));Assert.False(p.Begin(DesktopLocation.Detached));p.Commit(DesktopLocation.Detached);Assert.Equal(DesktopLocation.Embedded,p.CloseTarget);Assert.True(p.Begin(p.CloseTarget));p.Commit(DesktopLocation.Embedded);Assert.False(p.Moving);Assert.False(p.Begin(DesktopLocation.Embedded));
    }
    [Fact] public void FailedDisplayMoveCanRetry()
    {var p=new DesktopPresentationState();p.Begin(DesktopLocation.Detached);p.Abort();Assert.Equal(DesktopLocation.Embedded,p.Location);Assert.True(p.Begin(DesktopLocation.Detached));}
    [Fact] public void UpscalingUsesSupportedIntegerPercentageAndConservativeCap()
    {
        var fit=DisplayGeometry.Arrange(new(1920,1080),new(3416,1252),DisplayMode.Fit);Assert.Equal(1.15,fit.Scale);Assert.True(fit.Width<=3416&&fit.Height<=1252);
        var fill=DisplayGeometry.Arrange(new(1920,1080),new(3416,1252),DisplayMode.Fill);Assert.Equal(1.78,fill.Scale);Assert.True(fill.Width>=3416&&fill.Height>=1252);
        Assert.Equal(3,DisplayGeometry.Arrange(new(800,600),new(7680,4320),DisplayMode.Fill).Scale);
    }
}
