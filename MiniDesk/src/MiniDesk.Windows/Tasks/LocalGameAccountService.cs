using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using MiniDesk.Core.Tasks;
using MiniDesk.Windows.Security;
namespace MiniDesk.Windows.Tasks;

/// <summary>HKCU access used for game sign-in snapshots (abstracted so tests never touch the real registry).</summary>
public interface IGameRegistry
{
    /// <summary>All values of the key, or null if the key does not exist.</summary>
    IReadOnlyList<GameRegistryValue>? Read(string subkey);
    void Write(string subkey,IReadOnlyList<GameRegistryValue> values,IEnumerable<string> remove);
}

/// <summary>Microsoft.Win32.Registry on HKEY_CURRENT_USER of MiniDesk's own account (managed API only).</summary>
public sealed class CurrentUserGameRegistry : IGameRegistry
{
    public IReadOnlyList<GameRegistryValue>? Read(string subkey)
    {
        using var key=Registry.CurrentUser.OpenSubKey(subkey,false);
        if(key==null)return null;
        var values=new List<GameRegistryValue>();
        foreach(string name in key.GetValueNames())
        {
            var kind=key.GetValueKind(name);
            object? data=key.GetValue(name,null,RegistryValueOptions.DoNotExpandEnvironmentNames);
            if(ToBytes(kind,data) is {} bytes)values.Add(new(name,(int)kind,bytes));
        }
        return values;
    }
    public void Write(string subkey,IReadOnlyList<GameRegistryValue> values,IEnumerable<string> remove)
    {
        using var key=Registry.CurrentUser.CreateSubKey(subkey,true);
        foreach(var v in values)key.SetValue(v.Name,FromBytes((RegistryValueKind)v.Kind,v.Data),(RegistryValueKind)v.Kind);
        foreach(string name in remove)key.DeleteValue(name,false);
    }
    static byte[]? ToBytes(RegistryValueKind kind,object? data)=>kind switch
    {
        RegistryValueKind.Binary or RegistryValueKind.None=>data as byte[]??[],
        RegistryValueKind.String or RegistryValueKind.ExpandString=>Encoding.UTF8.GetBytes(data as string??""),
        RegistryValueKind.MultiString=>Encoding.UTF8.GetBytes(string.Join('\0',data as string[]??[])),
        RegistryValueKind.DWord=>BitConverter.GetBytes(unchecked((uint)Convert.ToInt32(data))),
        RegistryValueKind.QWord=>BitConverter.GetBytes(unchecked((ulong)Convert.ToInt64(data))),
        _=>null
    };
    static object FromBytes(RegistryValueKind kind,byte[] data)=>kind switch
    {
        RegistryValueKind.String or RegistryValueKind.ExpandString=>Encoding.UTF8.GetString(data),
        RegistryValueKind.MultiString=>data.Length==0?Array.Empty<string>():Encoding.UTF8.GetString(data).Split('\0'),
        RegistryValueKind.DWord=>unchecked((int)BinaryPrimitives.ReadUInt32LittleEndian(data)),
        RegistryValueKind.QWord=>unchecked((long)BinaryPrimitives.ReadUInt64LittleEndian(data)),
        _=>data
    };
}

/// <summary>Local mode game accounts: the same rules and file format as game_accounts.py, in MiniDesk's own account
/// (%LOCALAPPDATA%\MiniDesk\game-accounts.json, DPAPI purpose <see cref="CredentialVault.GameAccountPurpose"/>).
/// Managed code only (Microsoft.Win32.Registry, ProtectedData, System.Diagnostics.Process). Thread-safe.</summary>
public sealed class LocalGameAccountService
{
    static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web){WriteIndented=true};
    readonly string path;readonly IGameRegistry registry;readonly Func<string,bool> isRunning;
    readonly Func<byte[],byte[]> protect,unprotect;
    readonly object gate=new();

    public LocalGameAccountService(string? path=null,IGameRegistry? registry=null,Func<string,bool>? isRunning=null,
        Func<byte[],byte[]>? protect=null,Func<byte[],byte[]>? unprotect=null)
    {
        this.path=path??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MiniDesk","game-accounts.json");
        this.registry=registry??new CurrentUserGameRegistry();
        this.isRunning=isRunning??IsRunningInThisSession;
        this.protect=protect??(b=>CredentialVault.ProtectBytes(b,CredentialVault.GameAccountPurpose));
        this.unprotect=unprotect??(b=>CredentialVault.UnprotectBytes(b,CredentialVault.GameAccountPurpose));
    }

    /// <summary>Is a process with this image name running in MiniDesk's own logon session?</summary>
    public static bool IsRunningInThisSession(string imageName)
    {
        int session;using(var self=Process.GetCurrentProcess())session=self.SessionId;
        var found=Process.GetProcessesByName(Path.GetFileNameWithoutExtension(imageName));
        try {return found.Any(p=>{try{return p.SessionId==session;}catch(InvalidOperationException){return false;}});}
        finally {foreach(var p in found)p.Dispose();}
    }

    static GameRegistrySpec Spec(string? gameId)=>GameRegistrySpec.Find(gameId)??throw new CompanionException("unknown_game",$"unsupported game '{gameId}'");

    List<GameAccountRecord> Load()
    {
        if(!File.Exists(path))return [];
        try
        {
            var file=JsonSerializer.Deserialize<GameAccountStoreFile>(File.ReadAllText(path,Encoding.UTF8),Json);
            if(file==null||file.SchemaVersion!=1)throw new JsonException("unsupported store");
            return file.Accounts.Where(a=>a.IsValid).ToList();
        }
        catch(JsonException)
        {
            try {File.Move(path,$"{path}.corrupt-{DateTime.Now:yyyyMMddHHmmss}.bak",true);}catch(IOException){}
            return [];
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){throw new CompanionException("store_error","cannot read the account store: "+e.Message);}
    }
    void Save(List<GameAccountRecord> accounts)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp=$"{path}.{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}.tmp";
            File.WriteAllText(temp,JsonSerializer.Serialize(new GameAccountStoreFile{Accounts=accounts},Json),new UTF8Encoding(false));
            File.Move(temp,path,true);
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){throw new CompanionException("store_error","cannot save the account store: "+e.Message);}
    }
    (string? Subkey,List<GameRegistryValue> Values) Live(GameRegistrySpec spec)
    {
        foreach(string subkey in spec.Subkeys)
        {
            var matching=(registry.Read(subkey)??[]).Where(v=>v.Name.StartsWith(spec.Prefix,StringComparison.Ordinal)).ToList();
            if(matching.Count>0)return (subkey,matching);
        }
        return (null,[]);
    }
    GameAccountRecord Find(List<GameAccountRecord> accounts,string id)=>accounts.FirstOrDefault(a=>a.Id==id)??throw new CompanionException("not_found",$"no saved account '{id}'");
    GameAccountRecord FindFor(List<GameAccountRecord> accounts,string id,string? gameId)
    {
        var record=Find(accounts,id);
        if(gameId!=null&&record.GameId!=gameId)throw new CompanionException("not_found",$"account '{id}' belongs to {record.GameId}, not {gameId}");
        return record;
    }
    string Encrypt(List<GameRegistryValue> live)
    {
        byte[] plain=Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new{values=live.Select(v=>new{name=v.Name,type=v.Kind,data=Convert.ToBase64String(v.Data)})}));
        try {return Convert.ToBase64String(protect(plain));}
        catch(CryptographicException e){throw new CompanionException("store_error","DPAPI failed: "+e.Message);}
        finally {CryptographicOperations.ZeroMemory(plain);}
    }
    /// <summary>Another saved account of the same game whose snapshot is exactly this sign-in.</summary>
    static GameAccountRecord? Owner(List<GameAccountRecord> accounts,GameAccountRecord record,string print)=>
        accounts.FirstOrDefault(a=>a.Id!=record.Id&&a.GameId==record.GameId&&a.Fingerprint==print);
    /// <summary>In place: Id, GameId, Label and CreatedAt stay; only the snapshot and UpdatedAt change.</summary>
    static void Overwrite(GameAccountRecord record,string subkey,string print,string cipher){record.Subkey=subkey;record.Fingerprint=print;record.Payload=cipher;record.UpdatedAt=GameAccounts.Now();}

    /// <summary>Explicit "Update snapshot" (same rules as game_accounts.refresh): overwrite the saved account with the current
    /// sign-in, keeping id and label. duplicate_login when that sign-in is already saved as a different account.</summary>
    public GameAccountInfo Refresh(string accountId,string? gameId=null)
    {
        lock(gate)
        {
            var accounts=Load();var record=FindFor(accounts,accountId,gameId);
            var (subkey,live)=Live(Spec(record.GameId));
            if(subkey==null)throw new CompanionException("no_login",$"No sign-in found for {record.GameId}: start the game and sign in to this account, then update");
            string print=GameAccounts.Fingerprint(live);
            if(Owner(accounts,record,print) is {} other)throw new CompanionException("duplicate_login",$"Current sign-in already belongs to another saved account '{other.Label}'");
            Overwrite(record,subkey,print,Encrypt(live));
            Save(accounts);
            return record.ToInfo(true);
        }
    }
    /// <summary>Post-step rolling write-back (same rules as game_accounts.refresh_if_changed): only when the game is closed,
    /// signed in, the values changed and they do not belong to another saved account. Returns (updated, label).</summary>
    public (bool Updated,string Label) RefreshIfChanged(string accountId,string? gameId=null)
    {
        lock(gate)
        {
            var accounts=Load();var record=FindFor(accounts,accountId,gameId);
            var spec=Spec(record.GameId);
            if(isRunning(spec.Process))return (false,record.Label);
            var (subkey,live)=Live(spec);
            if(subkey==null)return (false,record.Label);
            string print=GameAccounts.Fingerprint(live);
            if(print==record.Fingerprint||Owner(accounts,record,print)!=null)return (false,record.Label);
            Overwrite(record,subkey,print,Encrypt(live));
            Save(accounts);
            return (true,record.Label);
        }
    }

    public GameAccountList List(string? gameId=null)
    {
        lock(gate)
        {
            var accounts=Load();
            var games=string.IsNullOrEmpty(gameId)?GameRegistrySpec.All:[Spec(gameId)];
            var active=new Dictionary<string,string?>();var present=new Dictionary<string,bool>();
            foreach(var spec in games)
            {
                var (_,live)=Live(spec);
                present[spec.GameId]=live.Count>0;
                string? current=live.Count>0?GameAccounts.Fingerprint(live):null;
                active[spec.GameId]=accounts.FirstOrDefault(a=>a.GameId==spec.GameId&&a.Fingerprint==current)?.Id;
            }
            var items=accounts.Where(a=>active.ContainsKey(a.GameId)).Select(a=>a.ToInfo(active[a.GameId]==a.Id)).ToList();
            return new(items,active,present);
        }
    }
    public GameAccountInfo Capture(string gameId,string label)
    {
        var spec=Spec(gameId);string text=GameAccounts.CleanLabel(label);
        lock(gate)
        {
            var (subkey,live)=Live(spec);
            if(subkey==null)throw new CompanionException("no_login",$"No saved sign-in found for {gameId}: start the game and sign in once, then capture");
            var accounts=Load();
            string print=GameAccounts.Fingerprint(live);
            string cipher=Encrypt(live);
            string now=GameAccounts.Now();
            var record=accounts.FirstOrDefault(a=>a.GameId==gameId&&a.Fingerprint==print);
            if(record!=null){record.Label=text;record.Payload=cipher;record.Subkey=subkey;record.UpdatedAt=now;}
            else
            {
                if(accounts.Count>=GameAccounts.MaxAccounts)throw new CompanionException("too_many",$"at most {GameAccounts.MaxAccounts} saved accounts");
                record=new(){Id=GameAccounts.NewId(accounts.Select(a=>a.Id)),GameId=gameId,Label=text,Subkey=subkey,Fingerprint=print,Payload=cipher,CreatedAt=now,UpdatedAt=now};
                accounts.Add(record);
            }
            Save(accounts);
            return record.ToInfo(true);
        }
    }
    /// <summary>Writes the saved sign-in back. Refused while the game runs in this session.</summary>
    public GameAccountInfo Switch(string accountId,string? gameId=null)
    {
        lock(gate)
        {
            var accounts=Load();var record=FindFor(accounts,accountId,gameId);
            var spec=Spec(record.GameId);
            if(isRunning(spec.Process))throw new CompanionException("game_running",$"Close the game before switching accounts ({spec.Process} is running)");
            byte[] plain;
            try {plain=unprotect(Convert.FromBase64String(record.Payload));}
            catch(Exception e) when(e is CryptographicException or FormatException){throw new CompanionException("store_error","saved account cannot be read by this Windows account");}
            List<GameRegistryValue> values;
            try
            {
                using var doc=JsonDocument.Parse(plain);
                values=doc.RootElement.GetProperty("values").EnumerateArray()
                    .Select(v=>new GameRegistryValue(v.GetProperty("name").GetString()!,v.GetProperty("type").GetInt32(),Convert.FromBase64String(v.GetProperty("data").GetString()!))).ToList();
            }
            catch(Exception e) when(e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException){throw new CompanionException("store_error","saved account cannot be read");}
            finally {CryptographicOperations.ZeroMemory(plain);}
            if(values.Count==0||values.Any(v=>!v.Name.StartsWith(spec.Prefix,StringComparison.Ordinal)||!GameAccounts.SupportedKinds.Contains(v.Kind)))
                throw new CompanionException("store_error","saved account has unexpected values");
            var keep=values.Select(v=>v.Name).ToHashSet(StringComparer.Ordinal);
            var stale=(registry.Read(record.Subkey)??[]).Where(v=>v.Name.StartsWith(spec.Prefix,StringComparison.Ordinal)&&!keep.Contains(v.Name)).Select(v=>v.Name).ToList();
            try {registry.Write(record.Subkey,values,stale);}
            catch(Exception e) when(e is IOException or UnauthorizedAccessException or System.Security.SecurityException){throw new CompanionException("store_error","cannot write the sign-in: "+e.Message);}
            finally {foreach(var v in values)CryptographicOperations.ZeroMemory(v.Data);}
            return record.ToInfo(true);
        }
    }
    public GameAccountInfo Rename(string accountId,string label)
    {
        string text=GameAccounts.CleanLabel(label);
        lock(gate){var accounts=Load();var r=Find(accounts,accountId);r.Label=text;r.UpdatedAt=GameAccounts.Now();Save(accounts);return r.ToInfo(false);}
    }
    public void Delete(string accountId){lock(gate){var accounts=Load();accounts.Remove(Find(accounts,accountId));Save(accounts);}}
    public string Label(string accountId){lock(gate)return Find(Load(),accountId).Label;}
}
