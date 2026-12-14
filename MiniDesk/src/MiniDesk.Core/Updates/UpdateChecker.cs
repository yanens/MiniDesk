using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace MiniDesk.Core.Updates;
public record UpdateResult(string Version,bool IsNewer,string ReleaseNotes,Uri Page);
public sealed class UpdateChecker(HttpClient client)
{
    public static string ValidateRepository(string repository)
    {if(!Regex.IsMatch(repository,@"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z") || repository.Contains("..",StringComparison.Ordinal))throw new ArgumentException("Use owner/repository");return repository;}
    public static Version ParseVersion(string value)
    {string normalized=value.TrimStart('v','V').Split('-','+')[0];return Version.TryParse(normalized,out var version)?version:throw new InvalidDataException("Invalid release version");}
    public async Task<UpdateResult> CheckAsync(string repository,string current,CancellationToken token)
    {
        ValidateRepository(repository);
        using var request=new HttpRequestMessage(HttpMethod.Get,$"https://api.github.com/repos/{repository}/releases/latest");request.Headers.UserAgent.ParseAdd("MiniDesk/0.4.1");request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token);response.EnsureSuccessStatusCode();
        if(response.Content.Headers.ContentLength>1048576)throw new InvalidDataException("Update response too large");
        await using var stream=await response.Content.ReadAsStreamAsync(token);using var memory=new MemoryStream();byte[] buffer=new byte[8192];int count;
        while((count=await stream.ReadAsync(buffer,token))>0){if(memory.Length+count>1048576)throw new InvalidDataException("Update response too large");memory.Write(buffer,0,count);}
        return Parse(memory.ToArray(),repository,current);
    }
    public static UpdateResult Parse(byte[] bytes,string repository,string current)
    {
        ValidateRepository(repository);using var doc=JsonDocument.Parse(bytes);var root=doc.RootElement;
        if(root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean())throw new InvalidDataException("Not a stable release");
        string tag=root.GetProperty("tag_name").GetString()??"";
        if(tag.Contains('-'))throw new InvalidDataException("Preview release excluded");
        var page=new Uri(root.GetProperty("html_url").GetString()??"");
        if(page.Scheme!="https" || page.Host!="github.com" || !page.IsDefaultPort || page.UserInfo.Length!=0 || !page.AbsolutePath.StartsWith('/'+repository+"/releases/",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Unexpected release URL");
        string notes=root.TryGetProperty("body",out var body)?body.GetString()??"":"";
        var version=ParseVersion(tag);var installed=ParseVersion(current);
        return new(tag,version>installed || (version==installed&&current.Contains('-')),notes.Length>20000?notes[..20000]:notes,page);
    }
    public static async Task<bool> VerifySha256Async(string path,string trustedDigest,CancellationToken token=default)
    {if(!Regex.IsMatch(trustedDigest,@"\A[0-9a-fA-F]{64}\z"))return false;await using var stream=File.OpenRead(path);byte[] actual=await SHA256.HashDataAsync(stream,token);return CryptographicOperations.FixedTimeEquals(actual,Convert.FromHexString(trustedDigest));}
}
