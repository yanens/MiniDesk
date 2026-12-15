using System.Text.Json;
using MiniDesk.Core.Input;
namespace MiniDesk.Core.Settings;
public sealed record AppearanceSettings {public string Theme {get;set;}="system";public string Language {get;set;}="zh-CN";/* unused since 6D (no sidebar); kept so settings.json v3 round-trips */ public bool NavigationExpanded {get;set;}=true;}
public sealed record WindowSettings {public bool MinimizeToTray {get;set;}=true;public string CloseBehavior {get;set;}="hide";public bool RestoreLastPosition {get;set;}=true;public double Left {get;set;}=double.NaN;public double Top {get;set;}=double.NaN;public double Width {get;set;}=1100;public double Height {get;set;}=720;}
public sealed record StartupSettings {public bool LaunchAtLogin {get;set;}public bool StartMinimized {get;set;}public bool AutoConnect {get;set;}}
public sealed record UpdateSettings {public bool CheckAutomatically {get;set;}=true;public string Channel {get;set;}="stable";public string Repository {get;set;}="";}
/// <summary>Global shortcuts (added in 6F without a schema bump: v3 files without "shortcuts" get the defaults). "" = disabled.</summary>
public sealed record ShortcutSettings {public string MouseBridgeToggle {get;set;}=HotkeyGesture.DefaultMouseBridge;}
public sealed record DiagnosticSettings {public string LogLevel {get;set;}="Info";public int MaxLogFiles {get;set;}=10;public int SamplingSeconds {get;set;}=3;}
public sealed record ProductSettings
{
    public int SchemaVersion {get;set;}=3;
    public AppearanceSettings Appearance {get;set;}=new();public WindowSettings Window {get;set;}=new();public StartupSettings Startup {get;set;}=new();public UpdateSettings Updates {get;set;}=new();public DiagnosticSettings Diagnostics {get;set;}=new();public ShortcutSettings Shortcuts {get;set;}=new();
}
public enum WindowCloseAction { Hide,Exit,ConfirmExit }
public static class WindowPolicy
{
    public static WindowCloseAction Close(string preference,bool explicitExit,bool systemEnding)=>explicitExit||systemEnding?WindowCloseAction.Exit:preference=="hide"?WindowCloseAction.Hide:preference=="confirm"?WindowCloseAction.ConfirmExit:WindowCloseAction.Exit;
}
public sealed class ProductSettingsStore(string directory)
{
    public string FilePath=>Path.Combine(directory,"settings.json");public string? LoadError {get;private set;}public string? CorruptBackup {get;private set;}
    public static readonly JsonSerializerOptions Json=new() {PropertyNamingPolicy=JsonNamingPolicy.CamelCase,PropertyNameCaseInsensitive=true,WriteIndented=true,NumberHandling=System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals};
    public async Task<ProductSettings> LoadAsync(CancellationToken token=default)
    {
        LoadError=null;
        if(!File.Exists(FilePath))
        {
            var migrated=new ProductSettings();string oldPath=Path.Combine(directory,"profiles.json");
            if(File.Exists(oldPath))try
            {
                using var old=JsonDocument.Parse(await File.ReadAllTextAsync(oldPath,token));
                if(old.RootElement.TryGetProperty("closeBehavior",out var close))migrated.Window.CloseBehavior=close.GetString()=="confirm"?"confirm":"exit";
                if(old.RootElement.TryGetProperty("logLevel",out var level))migrated.Diagnostics.LogLevel=level.GetString()??"Info";
                if(old.RootElement.TryGetProperty("samplingSeconds",out var sampling))migrated.Diagnostics.SamplingSeconds=sampling.GetInt32();
                if(old.RootElement.TryGetProperty("defaultProfileId",out var id) && old.RootElement.TryGetProperty("profiles",out var profiles))
                    foreach(var p in profiles.EnumerateArray())if(p.GetProperty("id").GetString()==id.GetString() && p.TryGetProperty("autoConnect",out var automatic))migrated.Startup.AutoConnect=automatic.GetBoolean();
            }catch(Exception e) when(e is JsonException or IOException or InvalidOperationException){LoadError=e.Message;}
            try {Validate(migrated);return migrated;}catch(InvalidDataException e){LoadError=e.Message;return new();}
        }
        try
        {
            var text=await File.ReadAllTextAsync(FilePath,token);using var doc=JsonDocument.Parse(text);
            int version=doc.RootElement.TryGetProperty("schemaVersion",out var v)?v.GetInt32():1;
            if(version is <1 or >3)throw new InvalidDataException("Unsupported settings version");
            var settings=JsonSerializer.Deserialize<ProductSettings>(text,Json)??throw new InvalidDataException("Empty settings");settings.SchemaVersion=3;
            if(version<3 && doc.RootElement.TryGetProperty("language",out var language))settings.Appearance.Language=language.GetString()??"zh-CN";
            if(version<3 && doc.RootElement.TryGetProperty("theme",out var theme))settings.Appearance.Theme=theme.GetString()??"system";
            Validate(settings);return settings;
        }
        catch(Exception e) when(e is JsonException or IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or FormatException or OverflowException)
        {
            LoadError=e.Message;
            try {CorruptBackup=FilePath+".corrupt-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N")+".bak";File.Copy(FilePath,CorruptBackup,false);}catch(IOException){CorruptBackup=null;}catch(UnauthorizedAccessException){CorruptBackup=null;}
            return new();
        }
    }
    public static void Validate(ProductSettings s)
    {
        if(s.SchemaVersion!=3 || s.Appearance==null || s.Window==null || s.Startup==null || s.Updates==null || s.Diagnostics==null || s.Shortcuts==null || s.Shortcuts.MouseBridgeToggle==null)throw new InvalidDataException("Invalid settings structure");
        if(s.Appearance.Theme is not ("system" or "light" or "dark") || s.Appearance.Language is not ("zh-CN" or "ja-JP" or "en-US") || s.Window.CloseBehavior is not ("hide" or "exit" or "confirm"))throw new InvalidDataException("Invalid appearance/window settings");
        if(s.Window.Width is <800 or >10000 || !double.IsFinite(s.Window.Width) || s.Window.Height is <520 or >10000 || !double.IsFinite(s.Window.Height))throw new InvalidDataException("Invalid window bounds");
        if(!HotkeyGesture.TryParse(s.Shortcuts.MouseBridgeToggle,out var hotkey,out _))throw new InvalidDataException("Invalid shortcut settings");
        s.Shortcuts.MouseBridgeToggle=hotkey?.Display??"";   // canonical form ("alt + f12" → "Alt+F12", "  " → "")
        if(s.Updates.Channel!="stable" || s.Updates.Repository==null || s.Updates.Repository.Length>200 || s.Diagnostics.MaxLogFiles is <1 or >100 || s.Diagnostics.SamplingSeconds is <2 or >5 || s.Diagnostics.LogLevel is not ("Debug" or "Info" or "Warning" or "Error"))throw new InvalidDataException("Invalid update/log settings");
    }
    public async Task SaveAsync(ProductSettings settings,CancellationToken token=default)
    {
        Validate(settings);Directory.CreateDirectory(directory);string temp=FilePath+"."+Guid.NewGuid().ToString("N")+".tmp";
        try {byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(settings,Json);await using(var f=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.Asynchronous|FileOptions.WriteThrough)){await f.WriteAsync(bytes,token);await f.FlushAsync(token);f.Flush(true);}token.ThrowIfCancellationRequested();File.Move(temp,FilePath,true);}
        finally {if(File.Exists(temp))File.Delete(temp);}
    }
}
