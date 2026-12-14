using System.Text.Json;
using System.Text.Json.Serialization;
using MiniDesk.Core.Displays;
namespace MiniDesk.Core.Connections;

public sealed record ConnectionResolution
{
    public int Width {get;set;}=1920;
    public int Height {get;set;}=1080;
}
public sealed record DesktopWindowPlacement
{
    public double? Left {get;set;}
    public double? Top {get;set;}
    public double Width {get;set;}=1100;
    public double Height {get;set;}=720;
}
/// <summary>One standard RDP endpoint. Never contains plaintext secrets: a saved password is DPAPI ciphertext (Base64).</summary>
public sealed record ConnectionProfile
{
    public string Id {get;set;}=Guid.NewGuid().ToString("N");
    public string Name {get;set;}="RDP";
    public string Group {get;set;}="";
    public string Host {get;set;}=ConnectionStore.LocalMultiSessionHost;
    public int Port {get;set;}=3389;
    public string Username {get;set;}="";
    public string Domain {get;set;}="";
    public string CredentialMode {get;set;}=ConnectionStore.PromptCredentials;
    public string? EncryptedPassword {get;set;}
    public ConnectionResolution Resolution {get;set;}=new();
    public string ScaleMode {get;set;}="Fit";
    public bool PreferFullscreen {get;set;}
    public bool RelativeMouseMode {get;set;}
    public int KeyboardHookMode {get;set;}=1;
    public bool EnableWindowsKey {get;set;}=true;
    public string AudioMode {get;set;}="mute";
    public bool ClipboardEnabled {get;set;}
    public int AuthenticationLevel {get;set;}=2;
    public bool StartViewOnly {get;set;}
    public DesktopWindowPlacement Window {get;set;}=new();
    /// <summary>3D relative mouse bridge (optional; absent in older v1 files, defaults keep it off).</summary>
    public bool RelativeBridgeEnabled {get;set;}
    public string RelativeBridgeHost {get;set;}=ConnectionStore.DefaultBridgeHost;
    public int RelativeBridgePort {get;set;}=ConnectionStore.DefaultBridgePort;
    /// <summary>DPAPI CurrentUser ciphertext (Base64, purpose "MiniDesk/RelativeMouseToken/v1"); never plaintext.</summary>
    public string? EncryptedBridgeToken {get;set;}
    [JsonIgnore] public bool HasBridgeToken=>!string.IsNullOrEmpty(EncryptedBridgeToken);
    [JsonIgnore] public bool HasSavedPassword=>CredentialMode==ConnectionStore.SavedCredentials&&!string.IsNullOrEmpty(EncryptedPassword);
    [JsonIgnore] public string Endpoint=>Port==3389?Host:$"{Host}:{Port}";
    [JsonIgnore] public DisplayMode DisplayMode=>Enum.TryParse<DisplayMode>(ScaleMode,out var mode)&&Enum.IsDefined(mode)?mode:DisplayMode.Fit;
}
public sealed record ConnectionConfiguration
{
    public int SchemaVersion {get;set;}=ConnectionStore.SchemaVersion;
    public string DefaultConnectionId {get;set;}="default";
    public List<ConnectionProfile> Connections {get;set;}=[ConnectionStore.CreateSample()];
}
/// <summary>%LOCALAPPDATA%\MiniDesk\connections.json (v1). Independent of the legacy profiles.json, which is never read, written or deleted here.</summary>
public sealed class ConnectionStore(string directory)
{
    public const int SchemaVersion=1;
    public const int MaxConnections=50;
    public const string LocalMultiSessionHost="127.0.0.2";
    public const string PromptCredentials="prompt";
    public const string SavedCredentials="saved";
    public const string DefaultBridgeHost="127.0.0.1";
    public const int DefaultBridgePort=28765;
    public static readonly string[] AudioModes=["local","remote","mute"];
    public static readonly JsonSerializerOptions Json=new() {PropertyNamingPolicy=JsonNamingPolicy.CamelCase,PropertyNameCaseInsensitive=true,WriteIndented=true};
    public string FilePath=>Path.Combine(directory,"connections.json");
    public string? LoadError {get;private set;}
    public string? CorruptBackup {get;private set;}
    public static ConnectionProfile CreateSample()=>new() {Id="default",Name="127.0.0.2",Host=LocalMultiSessionHost};
    public async Task<ConnectionConfiguration> LoadAsync(CancellationToken token=default)
    {
        LoadError=null;CorruptBackup=null;
        if(!File.Exists(FilePath))return new();
        try
        {
            var config=Deserialize(await File.ReadAllTextAsync(FilePath,token));Validate(config);return config;
        }
        catch(Exception e) when(e is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException or FormatException or OverflowException)
        {
            // Keep the original untouched and leave a recoverable copy; never reuse a partially parsed file.
            LoadError=e.Message;
            try {CorruptBackup=FilePath+".corrupt-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N")+".bak";File.Copy(FilePath,CorruptBackup,false);}
            catch(Exception copy) when(copy is IOException or UnauthorizedAccessException){CorruptBackup=null;}
            return new();
        }
    }
    public static ConnectionConfiguration Deserialize(string text)
    {
        using var document=JsonDocument.Parse(text);
        if(document.RootElement.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("connections.json root must be an object");
        if(!document.RootElement.TryGetProperty("schemaVersion",out var version)||version.ValueKind!=JsonValueKind.Number||version.GetInt32()!=SchemaVersion)
            throw new InvalidDataException("Unsupported connections.json schemaVersion");
        return JsonSerializer.Deserialize<ConnectionConfiguration>(text,Json)??throw new InvalidDataException("Empty connections.json");
    }
    public async Task SaveAsync(ConnectionConfiguration config,CancellationToken token=default)
    {
        Validate(config);Directory.CreateDirectory(directory);
        string temporary=FilePath+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(config,Json);
            await using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.Asynchronous|FileOptions.WriteThrough))
            {await stream.WriteAsync(bytes,token);await stream.FlushAsync(token);stream.Flush(true);}
            token.ThrowIfCancellationRequested();File.Move(temporary,FilePath,true);
        }
        finally {if(File.Exists(temporary))File.Delete(temporary);}
    }
    public static void Validate(ConnectionConfiguration config)
    {
        if(config is null||config.SchemaVersion!=SchemaVersion||config.Connections is null||config.Connections.Count is <1 or >MaxConnections)
            throw new InvalidDataException($"connections.json requires schemaVersion {SchemaVersion} and 1..{MaxConnections} connections");
        foreach(var profile in config.Connections)ValidateProfile(profile);
        if(config.Connections.Select(p=>p.Id).Distinct(StringComparer.Ordinal).Count()!=config.Connections.Count)throw new InvalidDataException("Connection IDs must be unique");
        if(!config.Connections.Any(p=>p.Id==config.DefaultConnectionId))throw new InvalidDataException("Default connection does not exist");
    }
    public static void ValidateProfile(ConnectionProfile? p)
    {
        if(p is null)throw new InvalidDataException("Connection is null");
        if(string.IsNullOrWhiteSpace(p.Id)||p.Id.Length>64||!p.Id.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_'))throw new InvalidDataException("Invalid connection ID");
        if(string.IsNullOrWhiteSpace(p.Name)||p.Name.Length>80||HasControl(p.Name))throw new InvalidDataException("Connection name must be 1..80 printable characters");
        if(p.Group is null||p.Group.Length>80||HasControl(p.Group))throw new InvalidDataException("Group must be at most 80 printable characters");
        ValidateHost(p.Host);
        if(p.Port is <1 or >65535)throw new InvalidDataException("Port must be 1..65535");
        if(p.Username is null||p.Username.Length>256||HasControl(p.Username)||p.Domain is null||p.Domain.Length>256||HasControl(p.Domain))throw new InvalidDataException("Invalid user name or domain");
        if(p.CredentialMode==PromptCredentials){if(p.EncryptedPassword!=null)throw new InvalidDataException("Prompt mode must not store a password");}
        else if(p.CredentialMode==SavedCredentials){if(string.IsNullOrEmpty(p.EncryptedPassword)||p.EncryptedPassword.Length>8192||!IsBase64(p.EncryptedPassword))throw new InvalidDataException("Saved mode requires DPAPI ciphertext");}
        else throw new InvalidDataException("credentialMode must be prompt or saved");
        if(p.Resolution is null)throw new InvalidDataException("Resolution is required");
        DisplayGeometry.ValidateResolution(new(p.Resolution.Width,p.Resolution.Height));
        if(!Enum.TryParse<DisplayMode>(p.ScaleMode,false,out var mode)||!Enum.IsDefined(mode)||mode.ToString()!=p.ScaleMode)throw new InvalidDataException("scaleMode must be Fit, Actual, Fill or Dynamic");
        if(p.KeyboardHookMode is <0 or >2)throw new InvalidDataException("keyboardHookMode must be 0, 1 or 2");
        if(p.AuthenticationLevel is <0 or >2)throw new InvalidDataException("authenticationLevel must be 0, 1 or 2");
        if(!AudioModes.Contains(p.AudioMode))throw new InvalidDataException("audioMode must be local, remote or mute");
        if(p.Window is null||!double.IsFinite(p.Window.Width)||!double.IsFinite(p.Window.Height)||p.Window.Width is <800 or >10000||p.Window.Height is <520 or >10000
            ||p.Window.Left is {} left&&!double.IsFinite(left)||p.Window.Top is {} top&&!double.IsFinite(top))throw new InvalidDataException("Invalid window placement");
        try {ValidateHost(p.RelativeBridgeHost);}
        catch(InvalidDataException){throw new InvalidDataException("relativeBridgeHost must be 1..255 characters without whitespace or control characters");}
        if(p.RelativeBridgePort is <1 or >65535)throw new InvalidDataException("relativeBridgePort must be 1..65535");
        if(p.EncryptedBridgeToken!=null&&(p.EncryptedBridgeToken.Length is 0 or >8192||!IsBase64(p.EncryptedBridgeToken)))throw new InvalidDataException("encryptedBridgeToken must be DPAPI ciphertext");
    }
    public static void ValidateHost(string? host)
    {
        if(string.IsNullOrEmpty(host)||host.Length>255||host.Any(c=>char.IsWhiteSpace(c)||char.IsControl(c)))
            throw new InvalidDataException("Host must be 1..255 characters without whitespace or control characters");
    }
    /// <summary>The standard RDP client refuses a loopback connection to localhost/127.0.0.1; local multi-account sessions use 127.0.0.2. Advisory only.</summary>
    public static bool NeedsLoopbackHint(string? host)=>host is not null&&(host.Equals("localhost",StringComparison.OrdinalIgnoreCase)||host=="127.0.0.1"||host=="::1"||host=="[::1]");
    /// <summary>Copies a profile for "duplicate": new ID, independent window placement, and never a copy of the saved credential.</summary>
    public static ConnectionProfile Duplicate(ConnectionProfile source,string name)=>source with {Id=Guid.NewGuid().ToString("N"),Name=name,CredentialMode=PromptCredentials,EncryptedPassword=null,EncryptedBridgeToken=null,Resolution=source.Resolution with {},Window=source.Window with {}};
    /// <summary>Snapshot used by an active session so later edits do not mutate a live connection.</summary>
    public static ConnectionProfile Snapshot(ConnectionProfile source)=>source with {Resolution=source.Resolution with {},Window=source.Window with {}};
    static bool HasControl(string value)=>value.Any(char.IsControl);
    static bool IsBase64(string value){Span<byte> buffer=new byte[value.Length];return Convert.TryFromBase64String(value,buffer,out _);}
}
