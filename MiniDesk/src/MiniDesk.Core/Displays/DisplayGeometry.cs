namespace MiniDesk.Core.Displays;

public enum DisplayMode { Fit, Actual, Fill, Dynamic }
public readonly record struct PixelSize(int Width,int Height);
public readonly record struct DisplayRect(int X,int Y,int Width,int Height,double Scale);
public static class DisplayGeometry
{
    public static void ValidateResolution(PixelSize value)
    {
        // Conservative envelope retained from the verified native connection path.
        if(value.Width is <800 or >3840 || value.Height is <600 or >2160)throw new InvalidDataException("Resolution must be 800..3840 × 600..2160; the server may impose further limits.");
    }
    public static PixelSize Normalize(PixelSize value)=>new(Math.Clamp(value.Width,800,3840),Math.Clamp(value.Height,600,2160));
    public static PixelSize FromDip(double width,double height,double dpiX,double dpiY)
    {
        if(!double.IsFinite(width)||!double.IsFinite(height)||!double.IsFinite(dpiX)||!double.IsFinite(dpiY)||width<0||height<0||dpiX<=0||dpiY<=0||width*dpiX>100000||height*dpiY>100000)throw new ArgumentOutOfRangeException(nameof(width));
        return new((int)Math.Round(width*dpiX),(int)Math.Round(height*dpiY));
    }
    public static DisplayRect Arrange(PixelSize remote,PixelSize viewport,DisplayMode mode)
    {
        if(remote.Width<=0||remote.Height<=0||viewport.Width<=0||viewport.Height<=0)return default;
        double scale=mode==DisplayMode.Actual?1:mode==DisplayMode.Fill?Math.Max((double)viewport.Width/remote.Width,(double)viewport.Height/remote.Height):Math.Min((double)viewport.Width/remote.Width,(double)viewport.Height/remote.Height);
        // ActiveX visual zoom uses integer percentages. A conservative 300% cap
        // is a client policy; dynamic resolution is preferable beyond this range.
        if(scale>1)scale=Math.Min(3,(mode==DisplayMode.Fill?Math.Ceiling(scale*100):Math.Floor(scale*100))/100);
        int w=Math.Max(1,(int)Math.Round(remote.Width*scale)),h=Math.Max(1,(int)Math.Round(remote.Height*scale));
        return new((viewport.Width-w)/2,(viewport.Height-h)/2,w,h,scale);
    }
}

// Clock values are supplied by the caller: deterministic and independent of DispatcherTimer.
public sealed class ResizeDebouncer
{
    public static readonly TimeSpan Delay=TimeSpan.FromMilliseconds(350);
    PixelSize? value;TimeSpan due;
    public void Submit(PixelSize size,TimeSpan now){value=size;due=now+Delay;}
    public void Clear()=>value=null;
    public bool TryTake(TimeSpan now,out PixelSize size)
    {size=default;if(value is not {} pending || now<due)return false;size=pending;value=null;return true;}
}
public sealed class ResolutionTracker
{
    public PixelSize? Actual {get;private set;}
    public PixelSize? Pending {get;private set;}
    public bool ReconnectRequired {get;private set;}
    TimeSpan deadline;
    public void Reset(){Actual=null;Pending=null;ReconnectRequired=false;}
    public void Retry(){Pending=null;ReconnectRequired=false;}
    public bool Begin(PixelSize requested,TimeSpan now)
    {
        DisplayGeometry.ValidateResolution(requested);
        if(Pending!=null||ReconnectRequired)return false;
        if(Actual is {} actual && Math.Abs(requested.Width-actual.Width)<16 && Math.Abs(requested.Height-actual.Height)<16)return false;
        Pending=requested;deadline=now+TimeSpan.FromSeconds(4);return true;
    }
    public void Confirm(PixelSize actual)
    {
        if(actual.Width<=0||actual.Height<=0)return;
        Actual=actual;
        if(Pending is {} requested){Pending=null;ReconnectRequired=actual!=requested;}
    }
    public void Fail(){Pending=null;ReconnectRequired=true;}
    public bool Expire(TimeSpan now){if(Pending!=null&&now>=deadline){Fail();return true;}return false;}
}
