using Microsoft.Win32;
namespace MiniDesk.Windows.Shell;
public static class StartupRegistration
{
    const string Key=@"Software\Microsoft\Windows\CurrentVersion\Run";
    public static void SetEnabled(bool enabled,string executable)
    {
        if(!Path.IsPathFullyQualified(executable) || !File.Exists(executable) || executable.Contains('"'))throw new ArgumentException("Invalid application path");
        using var key=Registry.CurrentUser.CreateSubKey(Key,true);
        if(enabled)key.SetValue("MiniDesk",$"\"{executable}\" --startup",RegistryValueKind.String);
        else key.DeleteValue("MiniDesk",false);
    }
    public static string? CurrentCommand(){using var key=Registry.CurrentUser.OpenSubKey(Key,false);return key?.GetValue("MiniDesk") as string;}
}
