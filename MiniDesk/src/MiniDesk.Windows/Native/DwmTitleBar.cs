using System.Runtime.InteropServices;
namespace MiniDesk.Windows.Native;

/// <summary>Native title bar colouring only (DWMWA_USE_IMMERSIVE_DARK_MODE). No system-wide state is changed.</summary>
public static class DwmTitleBar
{
    const int ImmersiveDarkMode=20;
    [DllImport("dwmapi.dll",ExactSpelling=true)]
    static extern int DwmSetWindowAttribute(nint hwnd,int attribute,ref int value,int size);
    /// <summary>Returns the HRESULT; failure (older Windows) simply leaves the default caption.</summary>
    public static int Apply(nint hwnd,bool dark)
    {
        if(hwnd==0)return unchecked((int)0x80070578);
        int value=dark?1:0;
        return DwmSetWindowAttribute(hwnd,ImmersiveDarkMode,ref value,sizeof(int));
    }
}
