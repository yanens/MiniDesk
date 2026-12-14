using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
namespace MiniDesk.Core.Tasks;

/// <summary>Where a HoYoverse PC client keeps its signed-in account (HKCU-relative keys, checked read-only on the target machine).
/// The first subkey that holds values with <see cref="Prefix"/> is used; the others are fallbacks for other installs.</summary>
public sealed record GameRegistrySpec(string GameId,IReadOnlyList<string> Subkeys,string Prefix,string Process)
{
    public static readonly IReadOnlyList<GameRegistrySpec> All=
    [
        new("genshin_cn",[@"Software\miHoYo\原神"],"MIHOYOSDK_ADL_PROD_CN_h","YuanShen.exe"),
        new("hsr_cn",[@"Software\miHoYo\崩坏：星穹铁道"],"MIHOYOSDK_ADL_PROD_CN_h","StarRail.exe"),
        new("zzz_os",[@"Software\miHoYo\ZenlessZoneZero",@"Software\Cognosphere\ZenlessZoneZero"],"MIHOYOSDK_ADL_PROD_OVERSEA_h","ZenlessZoneZero.exe"),
        new("petit_cn",[@"Software\miHoYo\星布谷地"],"MIHOYOSDK_ADL_PROD_CN_h","PetitPlanet.exe"),
    ];
    public static GameRegistrySpec? Find(string? gameId)=>All.FirstOrDefault(s=>s.GameId==gameId);
}

/// <summary>Safe metadata about a saved game sign-in. Never carries registry values, ciphertext or fingerprints.</summary>
public sealed record GameAccountInfo(string Id,string GameId,string Label,string? CreatedAt,string? UpdatedAt,bool IsActive);

/// <summary>accounts_list: saved accounts, the active one per game (by fingerprint) and whether any sign-in exists in HKCU.</summary>
public sealed record GameAccountList(IReadOnlyList<GameAccountInfo> Accounts,IReadOnlyDictionary<string,string?> Active,IReadOnlyDictionary<string,bool> Present)
{
    public static readonly GameAccountList Empty=new([],new Dictionary<string,string?>(),new Dictionary<string,bool>());
}

/// <summary>One registry value: name, REG_* type and canonical bytes (strings as UTF-8, DWORD/QWORD little-endian), as in game_accounts.py.</summary>
public sealed record GameRegistryValue(string Name,int Kind,byte[] Data);

/// <summary>Failure with a stable code shared with the runner: unknown_game, no_login, game_running, not_found, invalid_label,
/// too_many, store_error, unavailable (accounts) and bad_path, bad_extension, too_large, not_found, read_only, invalid, no_backup,
/// io_error (configs), plus queue_running.</summary>
public sealed class CompanionException(string code,string message) : Exception(message)
{
    public string Code {get;}=code;
}

/// <summary>%LOCALAPPDATA%\MiniDesk\game-accounts.json, the same format game_accounts.py writes (schema 1).</summary>
public sealed record GameAccountStoreFile
{
    public int SchemaVersion {get;set;}=1;
    public List<GameAccountRecord> Accounts {get;set;}=[];
}
public sealed record GameAccountRecord
{
    public string Id {get;set;}="";
    public string GameId {get;set;}="";
    public string Label {get;set;}="";
    public string Subkey {get;set;}="";
    /// <summary>SHA-256 of the values (see <see cref="GameAccounts.Fingerprint"/>); stays in the file, never sent or logged.</summary>
    public string Fingerprint {get;set;}="";
    /// <summary>Base64 DPAPI CurrentUser ciphertext (purpose MiniDesk/GameAccount/v1) of the values JSON.</summary>
    public string Payload {get;set;}="";
    public string? CreatedAt {get;set;}
    public string? UpdatedAt {get;set;}
    [JsonIgnore] public bool IsValid=>GameAccounts.IsAccountId(Id)&&GameRegistrySpec.Find(GameId) is {} spec&&spec.Subkeys.Contains(Subkey)
        &&!string.IsNullOrEmpty(Payload)&&!string.IsNullOrEmpty(Fingerprint);
    public GameAccountInfo ToInfo(bool active)=>new(Id,GameId,Label,CreatedAt,UpdatedAt,active);
}

public static class GameAccounts
{
    public const int MaxLabel=40,MaxAccounts=64;
    public const int RegNone=0,RegSz=1,RegExpandSz=2,RegBinary=3,RegDword=4,RegMultiSz=7,RegQword=11;
    public static readonly IReadOnlySet<int> SupportedKinds=new HashSet<int>{RegNone,RegSz,RegExpandSz,RegBinary,RegDword,RegMultiSz,RegQword};
    public static bool IsAccountId(string? id)=>id is {Length:>=8 and <=32}&&id.All(c=>c is >='0' and <='9' or >='a' and <='f');
    public static string NewId(IEnumerable<string> used)
    {
        var taken=used.ToHashSet(StringComparer.Ordinal);
        string id;do id=Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));while(taken.Contains(id));
        return id;
    }
    /// <summary>Trimmed label; 1..40 characters without control characters (same rule as the runner).</summary>
    public static string CleanLabel(string? label)
    {
        string text=(label??"").Trim();
        if(text.Length is <1 or >MaxLabel||text.Any(c=>c<32||c==127))throw new CompanionException("invalid_label",$"label must be 1..{MaxLabel} characters without control characters");
        return text;
    }
    /// <summary>SHA-256 over the values sorted by name (ordinal): UTF-8 name, type and data, each little-endian length-delimited.
    /// Identical to game_accounts.fingerprint().</summary>
    public static string Fingerprint(IEnumerable<GameRegistryValue> values)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> number=stackalloc byte[4];
        foreach(var v in values.OrderBy(v=>v.Name,StringComparer.Ordinal))
        {
            byte[] name=Encoding.UTF8.GetBytes(v.Name);
            BinaryPrimitives.WriteUInt32LittleEndian(number,(uint)name.Length);hash.AppendData(number);hash.AppendData(name);
            BinaryPrimitives.WriteUInt32LittleEndian(number,(uint)v.Kind);hash.AppendData(number);
            BinaryPrimitives.WriteUInt32LittleEndian(number,(uint)v.Data.Length);hash.AppendData(number);hash.AppendData(v.Data);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
    public static string Now()=>DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",System.Globalization.CultureInfo.InvariantCulture);
}
