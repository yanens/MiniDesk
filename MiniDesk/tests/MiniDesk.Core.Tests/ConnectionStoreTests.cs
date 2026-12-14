using System.Diagnostics;
using MiniDesk.Core.Connections;
using MiniDesk.Core.Monitoring;
using Xunit;
namespace MiniDesk.Core.Tests;
public class ConnectionStoreTests
{
    static string Temp()=>Path.Combine(Path.GetTempPath(),"MiniDesk.Tests",Guid.NewGuid().ToString("N"));
    static ConnectionProfile Valid(string id="a")=>new(){Id=id,Name="Bot "+id,Host="127.0.0.2",Username="GameBot1"};
    [Fact] public async Task MissingFileYieldsLocalMultiSessionSampleWithSafeDefaults()
    {
        var store=new ConnectionStore(Temp());var config=await store.LoadAsync();
        Assert.Null(store.LoadError);Assert.Equal(1,config.SchemaVersion);var p=Assert.Single(config.Connections);
        Assert.Equal("127.0.0.2",p.Host);Assert.Equal(3389,p.Port);Assert.Equal("prompt",p.CredentialMode);Assert.Null(p.EncryptedPassword);
        Assert.Equal("mute",p.AudioMode);Assert.Equal(1,p.KeyboardHookMode);Assert.Equal(2,p.AuthenticationLevel);Assert.False(p.RelativeMouseMode);Assert.False(p.ClipboardEnabled);Assert.True(p.EnableWindowsKey);Assert.False(p.StartViewOnly);
        ConnectionStore.Validate(config);
    }
    [Fact] public async Task AtomicRoundTripPreservesEveryFieldAndLeavesNoTemporaryFiles()
    {
        string directory=Temp();var store=new ConnectionStore(directory);
        var profile=Valid("bot-2") with {Group="Local",Port=13389,Domain="WORKGROUP",CredentialMode="saved",EncryptedPassword=Convert.ToBase64String(new byte[]{1,2,3,4}),Resolution=new(){Width=2560,Height=1440},ScaleMode="Dynamic",PreferFullscreen=true,RelativeMouseMode=true,KeyboardHookMode=2,EnableWindowsKey=false,AudioMode="remote",ClipboardEnabled=true,AuthenticationLevel=0,StartViewOnly=true,Window=new(){Left=-1200,Top=40,Width=1600,Height=900}};
        var config=new ConnectionConfiguration{DefaultConnectionId="bot-2",Connections=[Valid(),profile]};
        await store.SaveAsync(config);
        var loaded=await store.LoadAsync();
        Assert.Null(store.LoadError);Assert.Equal("bot-2",loaded.DefaultConnectionId);Assert.Equal(profile,loaded.Connections[1]);
        Assert.Empty(Directory.GetFiles(directory,"*.tmp"));
        string json=await File.ReadAllTextAsync(store.FilePath);
        Assert.Contains("\"schemaVersion\": 1",json);Assert.Contains("\"encryptedPassword\"",json);Assert.DoesNotContain("\"password\"",json,StringComparison.OrdinalIgnoreCase);
    }
    [Fact] public async Task SavingNeverTouchesLegacyProfilesJson()
    {
        string directory=Temp();Directory.CreateDirectory(directory);string legacy=Path.Combine(directory,"profiles.json");await File.WriteAllTextAsync(legacy,"legacy-user-content");
        var store=new ConnectionStore(directory);await store.SaveAsync(await store.LoadAsync());
        Assert.Equal("legacy-user-content",await File.ReadAllTextAsync(legacy));Assert.True(File.Exists(store.FilePath));
    }
    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{\"schemaVersion\":2,\"connections\":[]}")]
    [InlineData("{\"connections\":[]}")]
    [InlineData("{\"schemaVersion\":1,\"defaultConnectionId\":\"x\",\"connections\":[]}")]
    [InlineData("{\"schemaVersion\":1,\"defaultConnectionId\":\"a\",\"connections\":[{\"id\":\"a\",\"name\":\"n\",\"host\":\"bad host\"}]}")]
    public async Task CorruptFileIsBackedUpAndOriginalPreserved(string content)
    {
        string directory=Temp();Directory.CreateDirectory(directory);var store=new ConnectionStore(directory);await File.WriteAllTextAsync(store.FilePath,content);
        var config=await store.LoadAsync();
        Assert.NotNull(store.LoadError);Assert.NotNull(store.CorruptBackup);
        Assert.Matches(@"connections\.json\.corrupt-\d{8}-\d{6}-[0-9a-f]{32}\.bak$",store.CorruptBackup);
        Assert.Equal(content,await File.ReadAllTextAsync(store.CorruptBackup!));Assert.Equal(content,await File.ReadAllTextAsync(store.FilePath));
        Assert.Equal("127.0.0.2",Assert.Single(config.Connections).Host);
    }
    public static TheoryData<Func<ConnectionProfile,ConnectionProfile>> InvalidProfiles=>new()
    {
        p=>p with {Host=""},p=>p with {Host="has space"},p=>p with {Host="tab\there"},p=>p with {Host=new string('h',256)},p=>p with {Host="ctl\u0001"},
        p=>p with {Port=0},p=>p with {Port=65536},
        p=>p with {Name=""},p=>p with {Name=new string('n',81)},p=>p with {Id="bad id"},
        p=>p with {CredentialMode="always"},p=>p with {CredentialMode="saved",EncryptedPassword=null},p=>p with {CredentialMode="saved",EncryptedPassword="not base64!"},p=>p with {CredentialMode="prompt",EncryptedPassword="AQID"},
        p=>p with {Resolution=new(){Width=799,Height=600}},p=>p with {Resolution=new(){Width=3841,Height=600}},p=>p with {Resolution=new(){Width=800,Height=599}},p=>p with {Resolution=new(){Width=800,Height=2161}},
        p=>p with {ScaleMode="Zoom"},p=>p with {ScaleMode="fit"},p=>p with {KeyboardHookMode=3},p=>p with {KeyboardHookMode=-1},p=>p with {AudioMode="loud"},p=>p with {AuthenticationLevel=3},
        p=>p with {Window=new(){Width=799,Height=600}},p=>p with {Window=new(){Width=1000,Height=600,Left=double.NaN}},p=>p with {Username="a\nb"},
    };
    [Theory,MemberData(nameof(InvalidProfiles))]
    public void InvalidFieldsAreRejected(Func<ConnectionProfile,ConnectionProfile> mutate)=>Assert.Throws<InvalidDataException>(()=>ConnectionStore.ValidateProfile(mutate(Valid())));
    [Theory][InlineData("127.0.0.2")][InlineData("192.168.1.20")][InlineData("vm-01.lan")][InlineData("fe80::1")]
    public void ValidHostsAccepted(string host)=>ConnectionStore.ValidateProfile(Valid() with {Host=host});
    [Fact] public void BoundaryValuesAccepted()
    {
        ConnectionStore.ValidateProfile(Valid() with {Port=1,Resolution=new(){Width=800,Height=600}});
        ConnectionStore.ValidateProfile(Valid() with {Port=65535,Resolution=new(){Width=3840,Height=2160},Host=new string('h',255)});
    }
    [Fact] public void ConfigurationIdentityAndCountValidated()
    {
        Assert.Throws<InvalidDataException>(()=>ConnectionStore.Validate(new(){DefaultConnectionId="a",Connections=[Valid(),Valid()]}));
        Assert.Throws<InvalidDataException>(()=>ConnectionStore.Validate(new(){DefaultConnectionId="missing",Connections=[Valid()]}));
        Assert.Throws<InvalidDataException>(()=>ConnectionStore.Validate(new(){DefaultConnectionId="a",Connections=[]}));
        Assert.Throws<InvalidDataException>(()=>ConnectionStore.Validate(new(){DefaultConnectionId="c0",Connections=Enumerable.Range(0,51).Select(i=>Valid("c"+i)).ToList()}));
        ConnectionStore.Validate(new(){DefaultConnectionId="c0",Connections=Enumerable.Range(0,50).Select(i=>Valid("c"+i)).ToList()});
    }
    [Theory][InlineData("localhost",true)][InlineData("LOCALHOST",true)][InlineData("127.0.0.1",true)][InlineData("::1",true)][InlineData("127.0.0.2",false)][InlineData("10.0.0.5",false)]
    public void LoopbackHintOnlyForRefusedLoopbackNames(string host,bool expected)=>Assert.Equal(expected,ConnectionStore.NeedsLoopbackHint(host));
    [Fact] public void DuplicateNeverCopiesCredentialsOrSharesNestedState()
    {
        var source=Valid() with {CredentialMode="saved",EncryptedPassword="AQID"};
        var copy=ConnectionStore.Duplicate(source,"copy");
        Assert.NotEqual(source.Id,copy.Id);Assert.Equal("prompt",copy.CredentialMode);Assert.Null(copy.EncryptedPassword);
        copy.Window.Width=1500;copy.Resolution.Width=2560;Assert.NotEqual(1500,source.Window.Width);Assert.NotEqual(2560,source.Resolution.Width);
        ConnectionStore.ValidateProfile(copy);
    }
    [Fact] public async Task V1FileWithoutBridgeFieldsLoadsWithSafeDefaults()
    {
        string directory=Temp();Directory.CreateDirectory(directory);var store=new ConnectionStore(directory);
        // Exactly what 0.5.0-preview.1 wrote before the bridge existed.
        await File.WriteAllTextAsync(store.FilePath,"""
        {"schemaVersion":1,"defaultConnectionId":"a","connections":[{"id":"a","name":"Bot A","group":"","host":"127.0.0.2","port":3389,"username":"GameBot1","domain":"",
         "credentialMode":"prompt","encryptedPassword":null,"resolution":{"width":1920,"height":1080},"scaleMode":"Fit","preferFullscreen":false,"relativeMouseMode":false,
         "keyboardHookMode":1,"enableWindowsKey":true,"audioMode":"mute","clipboardEnabled":false,"authenticationLevel":2,"startViewOnly":false,"window":{"left":null,"top":null,"width":1100,"height":720}}]}
        """);
        var config=await store.LoadAsync();
        Assert.Null(store.LoadError);Assert.Null(store.CorruptBackup);
        var p=Assert.Single(config.Connections);
        Assert.False(p.RelativeBridgeEnabled);Assert.Equal("127.0.0.1",p.RelativeBridgeHost);Assert.Equal(28765,p.RelativeBridgePort);Assert.Null(p.EncryptedBridgeToken);Assert.False(p.HasBridgeToken);
        await store.SaveAsync(config);
        string json=await File.ReadAllTextAsync(store.FilePath);
        Assert.Contains("\"relativeBridgeEnabled\": false",json);Assert.Contains("\"relativeBridgePort\": 28765",json);
    }
    [Fact] public async Task BridgeFieldsRoundTripAsCiphertextOnly()
    {
        string directory=Temp();var store=new ConnectionStore(directory);
        string cipher=Convert.ToBase64String(new byte[]{9,8,7,6,5});
        var profile=Valid() with {RelativeBridgeEnabled=true,RelativeBridgeHost="192.168.56.10",RelativeBridgePort=40000,EncryptedBridgeToken=cipher};
        await store.SaveAsync(new(){DefaultConnectionId="a",Connections=[profile]});
        var loaded=Assert.Single((await store.LoadAsync()).Connections);
        Assert.Equal(profile,loaded);Assert.True(loaded.HasBridgeToken);
        string json=await File.ReadAllTextAsync(store.FilePath);
        Assert.Contains("\"encryptedBridgeToken\"",json);Assert.DoesNotContain("\"bridgeToken\"",json);
    }
    public static TheoryData<Func<ConnectionProfile,ConnectionProfile>> InvalidBridge=>new()
    {
        p=>p with {RelativeBridgeHost=""},p=>p with {RelativeBridgeHost="bad host"},p=>p with {RelativeBridgeHost=null!},p=>p with {RelativeBridgeHost=new string('h',256)},
        p=>p with {RelativeBridgePort=0},p=>p with {RelativeBridgePort=65536},p=>p with {RelativeBridgePort=-1},
        p=>p with {EncryptedBridgeToken=""},p=>p with {EncryptedBridgeToken="plain text token!"},p=>p with {EncryptedBridgeToken=new string('A',8196)},
    };
    [Theory,MemberData(nameof(InvalidBridge))]
    public void InvalidBridgeFieldsAreRejected(Func<ConnectionProfile,ConnectionProfile> mutate)=>Assert.Throws<InvalidDataException>(()=>ConnectionStore.ValidateProfile(mutate(Valid())));
    [Fact] public void BridgeBoundariesAccepted()
    {
        ConnectionStore.ValidateProfile(Valid() with {RelativeBridgeEnabled=true,RelativeBridgePort=1});
        ConnectionStore.ValidateProfile(Valid() with {RelativeBridgeEnabled=true,RelativeBridgePort=65535,RelativeBridgeHost="::1"});
        ConnectionStore.ValidateProfile(Valid() with {RelativeBridgeEnabled=true});   // enabled without token is valid; connecting asks for one
    }
    [Fact] public void DuplicateDropsBridgeTokenButKeepsBridgeSettings()
    {
        var copy=ConnectionStore.Duplicate(Valid() with {RelativeBridgeEnabled=true,RelativeBridgePort=30000,EncryptedBridgeToken="AQID"},"copy");
        Assert.Null(copy.EncryptedBridgeToken);Assert.True(copy.RelativeBridgeEnabled);Assert.Equal(30000,copy.RelativeBridgePort);
    }
    [Fact] public void BridgeTokenCiphertextIsRedactedFromDiagnostics()
    {
        string cipher=MiniDesk.Windows.Security.CredentialVault.Protect("bridge-token-for-redaction".AsSpan(),MiniDesk.Windows.Security.CredentialVault.RelativeMouseTokenPurpose);
        var redactor=new MiniDesk.Core.Diagnostics.DiagnosticRedactor();
        var node=System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(new ConnectionConfiguration{DefaultConnectionId="a",Connections=[Valid() with {EncryptedBridgeToken=cipher}]},ConnectionStore.Json));
        var sanitized=redactor.Sanitize(node)!;
        Assert.Equal("<SECRET>",(string?)sanitized["connections"]![0]!["encryptedBridgeToken"]);
        Assert.DoesNotContain(cipher,sanitized.ToJsonString());
        string text=redactor.Redact($"bridge encryptedBridgeToken={cipher} token: abc123 MINIDESK_MOUSE_TOKEN=xyz");
        Assert.DoesNotContain(cipher,text);Assert.DoesNotContain("abc123",text);Assert.DoesNotContain("xyz",text);
        // Wrong purpose cannot decrypt the bridge token (distinct DPAPI entropy from the RDP password).
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(()=>MiniDesk.Windows.Security.CredentialVault.Unprotect(cipher,MiniDesk.Windows.Security.CredentialVault.RdpPasswordPurpose));
        char[] plain=MiniDesk.Windows.Security.CredentialVault.Unprotect(cipher,MiniDesk.Windows.Security.CredentialVault.RelativeMouseTokenPurpose);
        try {Assert.Equal("bridge-token-for-redaction",new string(plain));} finally {Array.Clear(plain);}
    }
    [Fact] public void SnapshotIsIndependentOfLaterEdits()
    {
        var source=Valid();var snapshot=ConnectionStore.Snapshot(source);
        source.Resolution.Width=3000;source.Window.Height=999;source.Host="10.0.0.9";
        Assert.Equal(1920,snapshot.Resolution.Width);Assert.Equal(720,snapshot.Window.Height);Assert.Equal("127.0.0.2",snapshot.Host);
    }
    [Fact] public void CpuUsesElapsedTimeAndPidIdentity()
    {
        var sampler=new ProcessSampler();Assert.Equal(0,sampler.Sample(1,10,TimeSpan.FromSeconds(2),Stopwatch.Frequency));
        Assert.Equal(100d/Environment.ProcessorCount,sampler.Sample(1,10,TimeSpan.FromSeconds(3),Stopwatch.Frequency*2),6);
        Assert.Equal(0,sampler.Sample(1,20,TimeSpan.FromSeconds(10),Stopwatch.Frequency*3));
    }
}
