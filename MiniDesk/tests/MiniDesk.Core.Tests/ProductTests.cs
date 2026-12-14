using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MiniDesk.Core.Diagnostics;
using MiniDesk.Core.Localization;
using MiniDesk.Core.Settings;
using MiniDesk.Core.Updates;
using Xunit;
namespace MiniDesk.Core.Tests;
public class ProductTests
{
    static string Temp()=>Path.Combine(Path.GetTempPath(),"MiniDesk.Tests",Guid.NewGuid().ToString("N"));
    [Theory][InlineData("hide",false,false,WindowCloseAction.Hide)][InlineData("hide",true,false,WindowCloseAction.Exit)][InlineData("hide",false,true,WindowCloseAction.Exit)][InlineData("confirm",false,false,WindowCloseAction.ConfirmExit)][InlineData("exit",false,false,WindowCloseAction.Exit)]
    public void CloseHideAndSystemShutdownRemainDistinct(string mode,bool quit,bool os,WindowCloseAction expected)=>Assert.Equal(expected,WindowPolicy.Close(mode,quit,os));
    [Fact] public async Task SettingsV3RoundTripDoesNotTouchProfiles()
    {
        string directory=Temp();Directory.CreateDirectory(directory);string profile=Path.Combine(directory,"profiles.json");await File.WriteAllTextAsync(profile,"user-custom-profile");
        var store=new ProductSettingsStore(directory);var value=new ProductSettings();value.Appearance.Language="ja-JP";value.Appearance.Theme="dark";await store.SaveAsync(value);
        var read=await store.LoadAsync();Assert.Equal(3,read.SchemaVersion);Assert.Equal("ja-JP",read.Appearance.Language);Assert.Equal("user-custom-profile",await File.ReadAllTextAsync(profile));Assert.Empty(Directory.GetFiles(directory,"*.tmp"));
    }
    [Fact] public async Task LegacyRuntimeSettingsMigrateWithoutOverwritingProfiles()
    {
        string directory=Temp();Directory.CreateDirectory(directory);string json="{\"schemaVersion\":1,\"closeBehavior\":\"confirm\",\"samplingSeconds\":4,\"defaultProfileId\":\"mine\",\"profiles\":[{\"id\":\"mine\",\"autoConnect\":true}]}";
        await File.WriteAllTextAsync(Path.Combine(directory,"profiles.json"),json);var result=await new ProductSettingsStore(directory).LoadAsync();Assert.Equal("confirm",result.Window.CloseBehavior);Assert.True(result.Startup.AutoConnect);Assert.Equal(4,result.Diagnostics.SamplingSeconds);Assert.Equal(json,await File.ReadAllTextAsync(Path.Combine(directory,"profiles.json")));
    }
    [Theory][InlineData("{")][InlineData("{\"schemaVersion\":99}")][InlineData("{\"schemaVersion\":3,\"appearance\":null}")]
    public async Task CorruptSettingsBackedUpAndSafeDefaultsUsed(string content)
    {
        string directory=Temp();Directory.CreateDirectory(directory);var store=new ProductSettingsStore(directory);await File.WriteAllTextAsync(store.FilePath,content);
        var settings=await store.LoadAsync();Assert.NotNull(store.LoadError);Assert.NotNull(store.CorruptBackup);Assert.Equal(content,await File.ReadAllTextAsync(store.CorruptBackup));Assert.False(settings.Startup.AutoConnect);Assert.False(settings.Startup.LaunchAtLogin);
    }
    [Fact] public async Task V1AppearanceMigratesToV3()
    {string directory=Temp();Directory.CreateDirectory(directory);var store=new ProductSettingsStore(directory);await File.WriteAllTextAsync(store.FilePath,"{\"schemaVersion\":1,\"language\":\"en-US\",\"theme\":\"dark\"}");var result=await store.LoadAsync();Assert.Equal("en-US",result.Appearance.Language);Assert.Equal("dark",result.Appearance.Theme);Assert.Equal(3,result.SchemaVersion);}
    [Fact] public void AllLocalesHaveMatchingKeysAndFormatParameters()
    {
        var text=new Text();var english=text.Catalog("en-US");
        foreach(string language in new[]{"zh-CN","ja-JP"})
        {
            var entries=text.Catalog(language);Assert.Equal(english.Keys.OrderBy(k=>k),entries.Keys.OrderBy(k=>k));
            foreach(var (key,value) in entries){Assert.False(string.IsNullOrWhiteSpace(value));for(int i=0;i<4;i++)Assert.Equal(english[key].Contains("{"+i),value.Contains("{"+i));}
        }
    }
    [Fact] public void UnknownLanguageFallsBackAndRuntimeChangeRaisesNotifications()
    {
        var original=CultureInfo.CurrentCulture;var originalUi=CultureInfo.CurrentUICulture;var defaultCulture=CultureInfo.DefaultThreadCurrentCulture;var defaultUi=CultureInfo.DefaultThreadCurrentUICulture;
        try {var text=new Text();var names=new List<string?>();text.PropertyChanged+=(_,e)=>names.Add(e.PropertyName);text.Change("ja-JP");Assert.Equal("接続済み",text["StateConnected"]);text.Change("missing");Assert.Equal("en-US",text.Language);Assert.Equal("missing-key",text["missing-key"]);Assert.Contains("Item[]",names);}
        finally {CultureInfo.CurrentCulture=original;CultureInfo.CurrentUICulture=originalUi;CultureInfo.DefaultThreadCurrentCulture=defaultCulture;CultureInfo.DefaultThreadCurrentUICulture=defaultUi;}
    }
    static byte[] Release(string tag="v0.4.0",string page="https://github.com/owner/repo/releases/tag/v0.4.0",bool preview=false)=>JsonSerializer.SerializeToUtf8Bytes(new{tag_name=tag,html_url=page,prerelease=preview,draft=false,body="release notes"});
    [Fact] public void StableReleaseComparedAndPreviewUpgradeRecognized()
    {Assert.True(UpdateChecker.Parse(Release(),"owner/repo","0.3.0").IsNewer);Assert.True(UpdateChecker.Parse(Release("v0.3.0"),"owner/repo","0.3.0-preview.1").IsNewer);}
    [Theory][InlineData("https://evil.example/release")][InlineData("http://github.com/owner/repo/releases/tag/x")][InlineData("https://github.com/other/repo/releases/tag/x")][InlineData("https://github.com:8443/owner/repo/releases/tag/x")][InlineData("https://user@github.com/owner/repo/releases/tag/x")]
    public void UnexpectedReleaseLocationsRejected(string url)=>Assert.Throws<InvalidDataException>(()=>UpdateChecker.Parse(Release(page:url),"owner/repo","0.3.0"));
    [Fact] public async Task InvalidLegacyRuntimeSettingsCannotBlockStartup()
    {
        string directory=Temp();Directory.CreateDirectory(directory);string legacy="{\"logLevel\":\"unexpected\",\"samplingSeconds\":-1}";
        await File.WriteAllTextAsync(Path.Combine(directory,"profiles.json"),legacy);
        var store=new ProductSettingsStore(directory);var settings=await store.LoadAsync();Assert.NotNull(store.LoadError);Assert.Equal("Info",settings.Diagnostics.LogLevel);Assert.False(settings.Startup.AutoConnect);Assert.Equal(legacy,await File.ReadAllTextAsync(Path.Combine(directory,"profiles.json")));
    }
    [Fact] public void XamlTranslationReferencesExistInEveryLocale()
    {
        var directory=new DirectoryInfo(AppContext.BaseDirectory);
        while(directory!=null && !File.Exists(Path.Combine(directory.FullName,"MiniDesk.sln")))directory=directory.Parent;
        Assert.NotNull(directory);var text=new Text();
        foreach(string path in Directory.EnumerateFiles(Path.Combine(directory.FullName,"src","MiniDesk.App"),"*.xaml",SearchOption.AllDirectories).Where(p=>!p.Contains(Path.DirectorySeparatorChar+"obj"+Path.DirectorySeparatorChar)))
            foreach(System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(path),@"\{l:Tr\s+([A-Za-z0-9]+)\}"))
                foreach(string language in new[]{"zh-CN","ja-JP","en-US"})Assert.True(text.Catalog(language).ContainsKey(match.Groups[1].Value),$"Missing {language}/{match.Groups[1].Value} in {Path.GetFileName(path)}");
    }
    [Fact] public void PreviewAndInvalidRepositoryRejected()
    {Assert.Throws<InvalidDataException>(()=>UpdateChecker.Parse(Release(preview:true),"owner/repo","0.3.0"));Assert.Throws<ArgumentException>(()=>UpdateChecker.ValidateRepository("owner/repo/../../payload"));}
    [Fact] public async Task HashVerificationDoesNotExecuteFile()
    {string dir=Temp();Directory.CreateDirectory(dir);string path=Path.Combine(dir,"test.exe");await File.WriteAllTextAsync(path,"not an executable");string hash=Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path)));Assert.True(await UpdateChecker.VerifySha256Async(path,hash));Assert.False(await UpdateChecker.VerifySha256Async(path,new string('0',64)));}
    [Fact] public async Task DiagnosticZipIsLocalRedactedAndValidJson()
    {
        string root=Temp(),logs=Path.Combine(root,"Logs");Directory.CreateDirectory(logs);string secret=new('A',64);
        await File.WriteAllTextAsync(Path.Combine(logs,"2026-11-19.log"),$"User=private-user Host=private-host C:\\Users\\private-user\\file.txt\nAuthToken={secret}\nSID=S-1-5-21-1-2-3-4");
        string zip=await DiagnosticExporter.ExportAsync(root,logs,new{Username="private-user",Path=@"C:\Users\private-user\data",AuthToken="unusual-secret"},new{Version="0.3.0"},new{State="Idle"},new DiagnosticRedactor(["private-user","private-host"]));
        using var archive=ZipFile.OpenRead(zip);Assert.Equal(5,archive.Entries.Count);
        foreach(var entry in archive.Entries){using var reader=new StreamReader(entry.Open());string text=await reader.ReadToEndAsync();Assert.DoesNotContain("private-user",text);Assert.DoesNotContain("private-host",text);Assert.DoesNotContain(secret,text);Assert.DoesNotContain("unusual-secret",text);if(entry.Name.EndsWith(".json")){using var doc=JsonDocument.Parse(text);Assert.Equal(JsonValueKind.Object,doc.RootElement.ValueKind);}}
    }
    [Fact] public async Task AsyncLoggerFlushesAndBoundsDateRetention()
    {
        string directory=Temp();Directory.CreateDirectory(directory);for(int i=1;i<=5;i++)await File.WriteAllTextAsync(Path.Combine(directory,$"2020-01-{i:D2}.log"),"old");
        await using var log=new FileLog(directory){MaxLogFiles=2};log.Write("Info","Test","real log",5);await log.FlushAsync();Assert.Equal(2,Directory.GetFiles(directory,"*.log").Length);Assert.Contains("real log",await File.ReadAllTextAsync(Directory.GetFiles(directory,"*.log").OrderByDescending(Path.GetFileName).First()));
    }
    [Fact] public void ShortAccountNamesAndQuotedSecretsAreRedacted()
    {
        string redacted=new DiagnosticRedactor(["xy"]).Redact("User=xy {\"AuthToken\":\"a-non-hex-secret\"}");
        Assert.DoesNotContain("xy",redacted);Assert.DoesNotContain("a-non-hex-secret",redacted);
    }
}
