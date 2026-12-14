using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
namespace MiniDesk.Core.Diagnostics;
public sealed class DiagnosticRedactor(IEnumerable<string>? identities=null)
{
    readonly string[] privateValues=(identities??[]).Concat(new[]{Environment.UserName,Environment.MachineName,Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)}).Where(s=>!string.IsNullOrWhiteSpace(s) && s!=".").Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(s=>s.Length).ToArray();
    public string Redact(string value)
    {
        value=Regex.Replace(value,@"(?i)\b(?:auth\w*|tokenhash|encryptedrunnertoken|fingerprint|payload|mihoyosdk_adl\w*|\w*token|\w*password|\w*secret|\w*credential|cookie|api[_-]?key)[""']?\s*[:=]\s*(?:""[^""]*""|[^\s;,]+)","<SECRET>");
        value=Regex.Replace(value,@"(?i)\bBearer\s+\S+","Bearer <SECRET>");
        value=Regex.Replace(value,@"(?i)\b(?:[0-9a-f]{64}|S-1-\d+(?:-\d+)+)\b","<REDACTED-ID>");
        foreach(string item in privateValues)value=value.Replace(item,"<PRIVATE>",StringComparison.OrdinalIgnoreCase);
        value=Regex.Replace(value,@"(?i)\b[A-Z]:[\\/][^\r\n""<>|]*","<PATH>");
        value=Regex.Replace(value,@"\\\\[^\s\r\n]+","<NETWORK-PATH>");
        return value;
    }
    public JsonNode? Sanitize(JsonNode? node)
    {
        // Containers are sanitized in place; only leaf values are replaced (re-parenting a child node throws).
        if(node is JsonObject obj)
        {
            foreach(string key in obj.Select(p=>p.Key).ToArray())
            {
                if(Regex.IsMatch(key,@"(?i)(password|encryptedpassword|encryptedrunnertoken|tokenhash|token|secret|credential|authorization|cookie|apikey|fingerprint|payload|mihoyosdk)"))obj[key]=JsonValue.Create("<SECRET>");
                else if(obj[key] is JsonObject or JsonArray)Sanitize(obj[key]);
                else obj[key]=Sanitize(obj[key]);
            }
            return obj;
        }
        if(node is JsonArray array)
        {
            for(int i=0;i<array.Count;i++)
            {
                if(array[i] is JsonObject or JsonArray)Sanitize(array[i]);
                else array[i]=Sanitize(array[i]);
            }
            return array;
        }
        if(node is JsonValue value && value.TryGetValue<string>(out var text))return JsonValue.Create(Redact(text));
        return node?.DeepClone();
    }
}
public static class DiagnosticExporter
{
    public static async Task<string> ExportAsync(string root,string logs,object system,object application,object session,DiagnosticRedactor redactor,CancellationToken token=default)
    {
        Directory.CreateDirectory(root);string file=Path.Combine(root,$"MiniDesk-Diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.zip");
        string temp=file+".tmp";
        try
        {
            await using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,8192,FileOptions.Asynchronous))
            using(var archive=new ZipArchive(output,ZipArchiveMode.Create,true))
            {
                async Task Add(string name,string text,bool redact=true)
                {var entry=archive.CreateEntry("Diagnostics/"+name);await using var target=entry.Open();byte[] bytes=Encoding.UTF8.GetBytes(redact?redactor.Redact(text):text);await target.WriteAsync(bytes,token);}
                var json=new JsonSerializerOptions {WriteIndented=true};
                async Task AddJson(string name,object value)=>await Add(name,redactor.Sanitize(JsonSerializer.SerializeToNode(value,json))!.ToJsonString(json),false);
                await AddJson("system.json",system);await AddJson("application.json",application);await AddJson("session.json",session);
                if(Directory.Exists(logs))foreach(var path in Directory.EnumerateFiles(logs,"*.log",SearchOption.TopDirectoryOnly).OrderByDescending(File.GetLastWriteTimeUtc).Take(3))
                {
                    await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite,8192,FileOptions.Asynchronous);if(stream.Length>524288)stream.Seek(-524288,SeekOrigin.End);
                    using var reader=new StreamReader(stream,Encoding.UTF8);await Add("recent-logs/"+Path.GetFileName(path),await reader.ReadToEndAsync(token));
                }
                await Add("README.txt","Local diagnostic export. Usernames, hostnames, SIDs, absolute paths and recognized secrets are redacted. No environment-variable dump, connection files, passwords, encrypted passwords or authentication secrets are included. Logs can contain user text: review before sharing. Nothing was uploaded.");
            }
            File.Move(temp,file);return file;
        }
        finally {if(File.Exists(temp))File.Delete(temp);}
    }
}
