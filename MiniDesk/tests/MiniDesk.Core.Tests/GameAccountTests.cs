using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MiniDesk.Core.Diagnostics;
using MiniDesk.Core.Localization;
using MiniDesk.Core.Tasks;
using MiniDesk.Windows.Security;
using MiniDesk.Windows.Tasks;
using Xunit;
namespace MiniDesk.Core.Tests;

/// <summary>Phase 6B: game account snapshots. Fakes and temp folders only: the real HKCU, real game processes and the
/// real tool folders are never touched (one test round-trips bytes through DPAPI in memory).</summary>
public sealed class GameAccountTests
{
    const string Genshin=@"Software\miHoYo\原神";
    const string Cn="MIHOYOSDK_ADL_PROD_CN_h3123967166";
    static readonly byte[] SecretA=Encoding.ASCII.GetBytes("\u0001SECRET-TOKEN-ACCOUNT-A\0SECRET-TOKEN-ACCOUNT-A");
    static readonly byte[] SecretB=Encoding.ASCII.GetBytes("\u0002SECRET-TOKEN-ACCOUNT-B\0SECRET-TOKEN-ACCOUNT-B");
    static readonly byte[] SecretA2=Encoding.ASCII.GetBytes("\u0003SECRET-TOKEN-ACCOUNT-A-ROTATED\0SECRET-TOKEN-ACCOUNT-A-ROTATED");   // A after the game rotated its token

    sealed class FakeRegistry : IGameRegistry
    {
        public readonly Dictionary<string,Dictionary<string,GameRegistryValue>> Keys=[];
        public int Writes;
        public void Set(string subkey,string name,int kind,byte[] data)
        {if(!Keys.TryGetValue(subkey,out var key))Keys[subkey]=key=[];key[name]=new(name,kind,data.ToArray());}
        public IReadOnlyList<GameRegistryValue>? Read(string subkey)=>Keys.TryGetValue(subkey,out var key)?key.Values.Select(v=>v with {Data=v.Data.ToArray()}).ToList():null;
        public void Write(string subkey,IReadOnlyList<GameRegistryValue> values,IEnumerable<string> remove)
        {
            Writes++;
            foreach(var v in values)Set(subkey,v.Name,v.Kind,v.Data);
            foreach(string name in remove)Keys[subkey].Remove(name);
        }
        public byte[] Value(string subkey,string name)=>Keys[subkey][name].Data;
    }
    static byte[] Xor(byte[] data)=>data.Select(b=>(byte)(b^0x5A)).ToArray();
    static string Temp(){string d=Path.Combine(Path.GetTempPath(),"MiniDesk.Tests",Guid.NewGuid().ToString("N"));Directory.CreateDirectory(d);return d;}
    static (LocalGameAccountService Service,FakeRegistry Registry,HashSet<string> Running,string Path) Accounts()
    {
        var registry=new FakeRegistry();var running=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string path=Path.Combine(Temp(),"game-accounts.json");
        return (new LocalGameAccountService(path,registry,running.Contains,b=>[..Encoding.ASCII.GetBytes("FAKE"),..Xor(b)],b=>Xor(b[4..])),registry,running,path);
    }
    static void SignIn(FakeRegistry registry,byte[] secret){registry.Keys[Genshin]=[];registry.Set(Genshin,"MIHOYOSDK_ADL_0",GameAccounts.RegBinary,"unrelated"u8.ToArray());registry.Set(Genshin,Cn,GameAccounts.RegBinary,secret);}

    // ------------------------------------------------------------------ accounts
    [Fact] public void FingerprintMatchesTheRunnerVector()
    {
        var values=new GameRegistryValue[]{new("MIHOYOSDK_ADL_PROD_CN_h3123967166",3,Enumerable.Range(0,16).Select(i=>(byte)i).ToArray()),new("MIHOYOSDK_ADL_PROD_CN_hX",1,Encoding.UTF8.GetBytes("张三"))};
        Assert.Equal("3ddb33c27163512f022ee859dfce277c6e53af3a6735c544b50b2090e5ec5ef2",GameAccounts.Fingerprint(values));
        Assert.Equal(GameAccounts.Fingerprint(values),GameAccounts.Fingerprint(values.Reverse()));
    }
    [Fact] public void GameSpecsMatchTheVerifiedRegistry()
    {
        Assert.Equal(["genshin_cn","hsr_cn","zzz_os","petit_cn"],GameRegistrySpec.All.Select(g=>g.GameId));
        Assert.Equal([@"Software\miHoYo\星布谷地"],GameRegistrySpec.Find("petit_cn")!.Subkeys);
        Assert.Equal(@"Software\miHoYo\ZenlessZoneZero",GameRegistrySpec.Find("zzz_os")!.Subkeys[0]);
        Assert.Equal("MIHOYOSDK_ADL_PROD_OVERSEA_h",GameRegistrySpec.Find("zzz_os")!.Prefix);
        Assert.Equal(TaskTemplates.GameIds.Where(g=>g.Length>0),GameRegistrySpec.All.Select(g=>g.GameId));
        Assert.Equal("MiniDesk/GameAccount/v1",CredentialVault.GameAccountPurpose);
    }
    [Fact] public void CaptureListSwitchRenameDelete()
    {
        var (service,registry,_,path)=Accounts();
        Assert.Equal("no_login",Assert.Throws<CompanionException>(()=>service.Capture("genshin_cn","Main")).Code);
        Assert.Equal("unknown_game",Assert.Throws<CompanionException>(()=>service.Capture("genshin_os","Main")).Code);
        SignIn(registry,SecretA);
        var a=service.Capture("genshin_cn","  主号  ");
        Assert.Equal(("genshin_cn","主号",true),(a.GameId,a.Label,a.IsActive));
        SignIn(registry,SecretB);registry.Set(Genshin,"MIHOYOSDK_ADL_PROD_CN_hEXTRA",1,Encoding.UTF8.GetBytes("张三"));
        var b=service.Capture("genshin_cn","小号");
        var list=service.List("genshin_cn");
        Assert.Equal(b.Id,list.Active["genshin_cn"]);Assert.True(list.Present["genshin_cn"]);
        Assert.Equal(new[]{(a.Id,false),(b.Id,true)}.OrderBy(x=>x.Item1),list.Accounts.Select(x=>(x.Id,x.IsActive)).OrderBy(x=>x.Item1));

        Assert.Equal("主号",service.Switch(a.Id).Label);
        Assert.Equal(SecretA,registry.Value(Genshin,Cn));
        Assert.False(registry.Keys[Genshin].ContainsKey("MIHOYOSDK_ADL_PROD_CN_hEXTRA"),"stale login value left behind");
        Assert.Equal("unrelated"u8.ToArray(),registry.Value(Genshin,"MIHOYOSDK_ADL_0"));
        Assert.Equal(a.Id,service.List().Active["genshin_cn"]);

        Assert.Equal("Main",service.Rename(a.Id,"Main").Label);
        Assert.Equal("invalid_label",Assert.Throws<CompanionException>(()=>service.Rename(a.Id,"bad\nname")).Code);
        service.Delete(b.Id);
        Assert.Equal(["Main"],service.List("genshin_cn").Accounts.Select(x=>x.Label));
        Assert.Equal("not_found",Assert.Throws<CompanionException>(()=>service.Switch(b.Id)).Code);

        string raw=File.ReadAllText(path);
        Assert.DoesNotContain("SECRET-TOKEN",raw);
        Assert.DoesNotContain(Convert.ToBase64String(SecretA),raw);
        Assert.Contains("\"schemaVersion\": 1",raw);
    }
    [Fact] public void SwitchIsRefusedWhileTheGameRuns()
    {
        var (service,registry,running,_)=Accounts();
        SignIn(registry,SecretA);var a=service.Capture("genshin_cn","A");
        SignIn(registry,SecretB);running.Add("YuanShen.exe");
        int writes=registry.Writes;
        var error=Assert.Throws<CompanionException>(()=>service.Switch(a.Id));
        Assert.Equal("game_running",error.Code);Assert.Contains("Close the game before switching accounts",error.Message);
        Assert.Equal(writes,registry.Writes);Assert.Equal(SecretB,registry.Value(Genshin,Cn));
    }
    [Fact] public void RecapturingRefreshesAndZzzFallsBackToCognosphere()
    {
        var (service,registry,_,_)=Accounts();
        SignIn(registry,SecretA);
        Assert.Equal(service.Capture("genshin_cn","A").Id,service.Capture("genshin_cn","A2").Id);
        Assert.Equal(["A2"],service.List("genshin_cn").Accounts.Select(x=>x.Label));
        const string oversea="MIHOYOSDK_ADL_PROD_OVERSEA_h1158948810",cognosphere=@"Software\Cognosphere\ZenlessZoneZero";
        registry.Set(cognosphere,oversea,3,SecretA);
        var z=service.Capture("zzz_os","Global");
        registry.Set(cognosphere,oversea,3,SecretB);
        service.Switch(z.Id);
        Assert.Equal(SecretA,registry.Value(cognosphere,oversea));
        Assert.False(registry.Keys.ContainsKey(@"Software\miHoYo\ZenlessZoneZero"));
    }
    [Fact] public void StoreWrittenByTheRunnerIsReadAndCorruptStoresAreSetAside()
    {
        var (service,registry,_,path)=Accounts();
        SignIn(registry,SecretA);
        byte[] plain=Encoding.UTF8.GetBytes($"{{\"values\":[{{\"name\":\"{Cn}\",\"type\":3,\"data\":\"{Convert.ToBase64String(SecretA)}\"}}]}}");
        string fingerprint=GameAccounts.Fingerprint([new(Cn,3,SecretA)]);
        File.WriteAllText(path,$$"""{"schemaVersion": 1, "accounts": [{"id": "0a1b2c3d", "gameId": "genshin_cn", "label": "从运行器", "subkey": "{{Genshin.Replace(@"\",@"\\")}}", "fingerprint": "{{fingerprint}}", "payload": "{{Convert.ToBase64String([..Encoding.ASCII.GetBytes("FAKE"),..Xor(plain)])}}", "createdAt": "2026-12-13T08:00:00Z", "updatedAt": "2026-12-13T08:00:00Z"}]}""");
        var list=service.List("genshin_cn");
        Assert.Equal("0a1b2c3d",Assert.Single(list.Accounts).Id);Assert.Equal("0a1b2c3d",list.Active["genshin_cn"]);
        SignIn(registry,SecretB);service.Switch("0a1b2c3d");
        Assert.Equal(SecretA,registry.Value(Genshin,Cn));

        File.WriteAllText(path,"{not json");
        Assert.Empty(service.List().Accounts);
        Assert.False(File.Exists(path));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!,"game-accounts.json.corrupt-*.bak"));
    }
    [Fact] public void RealDpapiRoundTripStaysInMemoryAndIsPurposeBound()
    {
        byte[] cipher=CredentialVault.ProtectBytes(SecretA,CredentialVault.GameAccountPurpose);
        Assert.False(cipher.AsSpan().IndexOf("SECRET-TOKEN"u8)>=0);
        Assert.Equal(SecretA,CredentialVault.UnprotectBytes(cipher,CredentialVault.GameAccountPurpose));
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(()=>CredentialVault.UnprotectBytes(cipher,CredentialVault.TaskRunnerTokenPurpose));
    }

    // ------------------------------------------------------------------ local pre-step switch
    static TaskQueueItem SwitchTask(string dir,string accountId,bool stopGame)
    {
        File.WriteAllText(Path.Combine(dir,"tool.cmd"),"@echo off\r\necho tool ran\r\n");
        return TaskTemplates.Create(TaskTemplates.Custom) with {Id="genshin",Name="genshin",WorkingDir=dir,Executable="tool.cmd",TimeoutMinutes=1,CooldownSeconds=0,
            GameId="genshin_cn",GameAccountId=accountId,StopGameAfterRun=stopGame,GameProcessNames=[]};
    }
    static async Task<(TaskRunResult Result,List<TaskRunEvent> Events)> RunLocal(LocalTaskQueueRunner runner,TaskQueueItem task)
    {
        var events=new List<TaskRunEvent>();
        var result=await runner.RunAsync("r1",new(){KillGraceSeconds=1},[task],e=>{lock(events)events.Add(e);}).WaitAsync(TimeSpan.FromSeconds(60));
        return (result,events);
    }
    [Fact] public async Task LocalRunnerSwitchesTheAccountBeforeTheToolStarts()
    {
        var (service,registry,running,_)=Accounts();
        SignIn(registry,SecretA);var a=service.Capture("genshin_cn","Main");SignIn(registry,SecretB);
        string dir=Temp();
        var runner=new LocalTaskQueueRunner(Path.Combine(dir,"logs"),service,running.Contains){PollInterval=TimeSpan.FromMilliseconds(20)};
        var (result,events)=await RunLocal(runner,SwitchTask(dir,a.Id,stopGame:false));
        Assert.Equal("PASS",result.Overall);
        var lines=events.Where(e=>e.Type==TaskRunEvent.StepLog).Select(e=>e.Line!).ToList();
        int switched=lines.IndexOf("Switched genshin_cn account to 'Main'");
        Assert.True(switched>=0&&switched<lines.FindIndex(l=>l.Contains("tool ran")),"account must be switched before the tool starts");
        Assert.Equal(SecretA,registry.Value(Genshin,Cn));
        Assert.DoesNotContain(lines,l=>l.Contains("SECRET"));
    }
    [Fact] public async Task LocalRunnerFailsTheStepWhenTheGameRunsOrTheAccountIsUnknown()
    {
        var (service,registry,running,_)=Accounts();
        SignIn(registry,SecretA);var a=service.Capture("genshin_cn","Main");SignIn(registry,SecretB);
        running.Add("YuanShen.exe");   // fake: StopGameAfterRun=false, so nothing real is ever closed
        string dir=Temp();
        var runner=new LocalTaskQueueRunner(Path.Combine(dir,"logs"),service,running.Contains){PollInterval=TimeSpan.FromMilliseconds(20)};
        var (result,events)=await RunLocal(runner,SwitchTask(dir,a.Id,stopGame:false));
        Assert.Equal("FAILED",result.Overall);
        Assert.Contains("close the game before switching accounts",events.Single(e=>e.Type==TaskRunEvent.StepFinished).Detail);
        Assert.DoesNotContain(events,e=>e.Line?.Contains("tool ran")==true);
        Assert.Equal(SecretB,registry.Value(Genshin,Cn));
        running.Clear();
        (result,events)=await RunLocal(runner,SwitchTask(dir,"deadbeef",stopGame:false));
        Assert.Equal("FAILED",result.Overall);
        Assert.StartsWith("account switch failed",events.Single(e=>e.Type==TaskRunEvent.StepFinished).Detail);
        await Assert.ThrowsAsync<CompanionException>(async()=>
        {
            var busy=new LocalTaskQueueRunner(Path.Combine(dir,"logs"),service,running.Contains);
            var slow=TaskTemplates.Create(TaskTemplates.Custom) with {Id="slow",Name="slow",WorkingDir=dir,Executable="slow.cmd",TimeoutMinutes=1,CooldownSeconds=0};
            File.WriteAllText(Path.Combine(dir,"slow.cmd"),"@echo off\r\nping -n 4 127.0.0.1 >nul\r\n");
            var run=busy.RunAsync("r2",new(),[slow],_=>{});
            await Task.Delay(300);
            try {await busy.SwitchAccountAsync(a.Id);}
            finally {await busy.StopAsync();await run.WaitAsync(TimeSpan.FromSeconds(30));}
        });
    }

    // ------------------------------------------------------------------ Phase 7A: in-place snapshot refresh
    static JsonObject Record(string path,string id)=>JsonNode.Parse(File.ReadAllText(path))!["accounts"]!.AsArray().Select(a=>a!.AsObject()).Single(a=>(string?)a["id"]==id);
    [Fact] public void RefreshOverwritesInPlaceAndGuardsAgainstOtherAccounts()
    {
        var (service,registry,_,path)=Accounts();
        SignIn(registry,SecretA);var a=service.Capture("genshin_cn","Main");
        var before=Record(path,a.Id);
        SignIn(registry,SecretA2);
        var refreshed=service.Refresh(a.Id);
        Assert.Equal((a.Id,"genshin_cn","Main",true,a.CreatedAt),(refreshed.Id,refreshed.GameId,refreshed.Label,refreshed.IsActive,refreshed.CreatedAt));
        var after=Record(path,a.Id);
        Assert.Equal(((string?)before["createdAt"],(string?)before["subkey"]),((string?)after["createdAt"],(string?)after["subkey"]));
        Assert.Equal(GameAccounts.Fingerprint([new(Cn,GameAccounts.RegBinary,SecretA2)]),(string?)after["fingerprint"]);
        Assert.NotEqual((string?)before["payload"],(string?)after["payload"]);
        Assert.Single(service.List("genshin_cn").Accounts);
        Assert.Equal(1,(int?)JsonNode.Parse(File.ReadAllText(path))!["schemaVersion"]);
        Assert.DoesNotContain("SECRET",File.ReadAllText(path));
        SignIn(registry,SecretB);service.Switch(a.Id);Assert.Equal(SecretA2,registry.Value(Genshin,Cn));   // switching back writes the rotated token

        SignIn(registry,SecretB);var b=service.Capture("genshin_cn","Alt");
        var duplicate=Assert.Throws<CompanionException>(()=>service.Refresh(a.Id));
        Assert.Equal("duplicate_login",duplicate.Code);Assert.Contains("'Alt'",duplicate.Message);
        Assert.Equal(GameAccounts.Fingerprint([new(Cn,GameAccounts.RegBinary,SecretA2)]),(string?)Record(path,a.Id)["fingerprint"]);
        Assert.Equal("not_found",Assert.Throws<CompanionException>(()=>service.Refresh("deadbeef")).Code);
        Assert.Equal("not_found",Assert.Throws<CompanionException>(()=>service.Refresh(b.Id,"hsr_cn")).Code);
        registry.Keys.Clear();
        Assert.Equal("no_login",Assert.Throws<CompanionException>(()=>service.Refresh(b.Id)).Code);
    }
    [Fact] public void RefreshIfChangedOnlyTakesARotatedClosedUnclaimedLogin()
    {
        var (service,registry,running,path)=Accounts();
        SignIn(registry,SecretA);var a=service.Capture("genshin_cn","A");
        string unchanged=File.ReadAllText(path);
        Assert.Equal((false,"A"),service.RefreshIfChanged(a.Id,"genshin_cn"));Assert.Equal(unchanged,File.ReadAllText(path));
        SignIn(registry,SecretA2);running.Add("YuanShen.exe");
        Assert.Equal((false,"A"),service.RefreshIfChanged(a.Id));Assert.Equal(unchanged,File.ReadAllText(path));   // game still running
        running.Clear();registry.Keys.Clear();
        Assert.Equal((false,"A"),service.RefreshIfChanged(a.Id));                                                  // signed out
        SignIn(registry,SecretA2);
        Assert.Equal((true,"A"),service.RefreshIfChanged(a.Id,"genshin_cn"));
        Assert.Equal(GameAccounts.Fingerprint([new(Cn,GameAccounts.RegBinary,SecretA2)]),(string?)Record(path,a.Id)["fingerprint"]);
        Assert.Equal("A",(string?)Record(path,a.Id)["label"]);
        SignIn(registry,SecretB);service.Capture("genshin_cn","B");
        string withB=File.ReadAllText(path);
        Assert.Equal((false,"A"),service.RefreshIfChanged(a.Id));Assert.Equal(withB,File.ReadAllText(path));      // live login is B's
        Assert.Throws<CompanionException>(()=>service.RefreshIfChanged(a.Id,"zzz_os"));
    }
    static TaskQueueItem RotatingTask(string dir,string accountId,bool fail)
    {
        // The tool "is the game": it rewrites the login value file the fake registry reads (the token rotated while it ran).
        File.WriteAllText(Path.Combine(dir,"rotate.cmd"),"@echo off\r\necho rotated>\"%~dp0rotated.flag\"\r\necho tool ran\r\n"+(fail?"exit /b 3\r\n":"exit /b 0\r\n"));
        return TaskTemplates.Create(TaskTemplates.Custom) with {Id="genshin",Name="genshin",WorkingDir=dir,Executable="rotate.cmd",TimeoutMinutes=1,CooldownSeconds=0,
            GameId="genshin_cn",GameAccountId=accountId,StopGameAfterRun=false,GameProcessNames=[]};
    }
    /// <summary>Registry whose account-A login value rotates once the fake tool has run (flag file).</summary>
    sealed class RotatingRegistry(FakeRegistry inner,string flag) : IGameRegistry
    {
        public IReadOnlyList<GameRegistryValue>? Read(string subkey)
        {
            if(File.Exists(flag)&&inner.Keys.TryGetValue(Genshin,out var key)&&key.TryGetValue(Cn,out var v)&&v.Data.SequenceEqual(SecretA))inner.Set(Genshin,Cn,GameAccounts.RegBinary,SecretA2);
            return inner.Read(subkey);
        }
        public void Write(string subkey,IReadOnlyList<GameRegistryValue> values,IEnumerable<string> remove)=>inner.Write(subkey,values,remove);
    }
    [Fact] public async Task LocalRunnerRefreshesTheSnapshotAfterPassOnly()
    {
        foreach(bool fail in new[]{false,true})
        {
            string dir=Temp();string path=Path.Combine(dir,"game-accounts.json");
            var inner=new FakeRegistry();var registry=new RotatingRegistry(inner,Path.Combine(dir,"rotated.flag"));
            var running=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var service=new LocalGameAccountService(path,registry,running.Contains,b=>[..Encoding.ASCII.GetBytes("FAKE"),..Xor(b)],b=>Xor(b[4..]));
            SignIn(inner,SecretA);var a=service.Capture("genshin_cn","Main");SignIn(inner,SecretB);
            var runner=new LocalTaskQueueRunner(Path.Combine(dir,"logs"),service,running.Contains){PollInterval=TimeSpan.FromMilliseconds(20)};
            var (result,events)=await RunLocal(runner,RotatingTask(dir,a.Id,fail));
            Assert.Equal(fail?"FAILED":"PASS",result.Overall);
            Assert.Equal(SecretA2,registry.Read(Genshin)!.Single(v=>v.Name==Cn).Data);   // the "game" rotated A's token either way
            var lines=events.Where(e=>e.Type==TaskRunEvent.StepLog).Select(e=>e.Line!).ToList();
            var record=Record(path,a.Id);
            Assert.Equal((a.Id,"Main"),((string?)record["id"],(string?)record["label"]));
            string expected=GameAccounts.Fingerprint([new(Cn,GameAccounts.RegBinary,fail?SecretA:SecretA2)]);
            Assert.Equal(expected,(string?)record["fingerprint"]);
            Assert.Equal(!fail,lines.Contains("Refreshed saved account snapshot 'Main'"));
            Assert.Single(JsonNode.Parse(File.ReadAllText(path))!["accounts"]!.AsArray());
            string all=string.Join("\n",events.Select(e=>e.Line+e.Detail));
            Assert.DoesNotContain("SECRET",all);Assert.DoesNotContain(expected,all);Assert.DoesNotContain((string)record["payload"]!,all);
            if(!fail)Assert.True(lines.IndexOf("Refreshed saved account snapshot 'Main'")>lines.FindIndex(l=>l.Contains("tool ran")));
        }
    }

    // ------------------------------------------------------------------ error texts
    [Fact] public void EveryCompanionErrorCodeIsLocalized()
    {
        var text=new Text();
        string[] codes=["unknown_game","no_login","game_running","not_found","invalid_label","too_many","store_error","unavailable","io_error","queue_running","refused","duplicate_login","runner_outdated"];
        foreach(string language in new[]{"en-US","zh-CN","ja-JP"})
        {
            var catalog=text.Catalog(language);
            foreach(string code in codes)Assert.True(catalog.ContainsKey("CompanionError_"+code),$"{language}: CompanionError_{code}");
            Assert.DoesNotContain(catalog.Keys,k=>k.StartsWith("ToolConfig",StringComparison.Ordinal)||k.StartsWith("ToolField",StringComparison.Ordinal));
        }
    }

    // ------------------------------------------------------------------ protocol + redaction
    [Fact] public void ProtocolBuildersAndParsersCarryMetadataOnly()
    {
        Assert.Equal(1024*1024,TaskRunnerProtocol.MaxLineBytes);
        var auth=JsonNode.Parse(TaskRunnerProtocol.AuthRpc("ab"))!;
        Assert.Equal(("auth","rpc",1),((string?)auth["type"],(string?)auth["role"],(int?)auth["version"]));
        var message=TaskRunnerProtocol.Parse(Encoding.UTF8.GetBytes("""{"type":"accounts","accounts":[{"id":"0a1b2c3d","gameId":"hsr_cn","label":"主号","isActive":true,"payload":"x","fingerprint":"y"},{"id":"NOT-HEX!","gameId":"hsr_cn","label":"bad"},{"id":"0a1b2c3e","gameId":"other","label":"bad"}],"active":{"hsr_cn":"0a1b2c3d","genshin_cn":null},"present":{"hsr_cn":true}}"""))!;
        var list=TaskRunnerProtocol.ToAccounts(message);
        var only=Assert.Single(list.Accounts);
        Assert.Equal(new GameAccountInfo("0a1b2c3d","hsr_cn","主号",null,null,true),only);
        Assert.Equal("0a1b2c3d",list.Active["hsr_cn"]);Assert.Null(list.Active["genshin_cn"]);Assert.True(list.Present["hsr_cn"]);
        var error=TaskRunnerProtocol.ToError(TaskRunnerProtocol.Parse("""{"type":"error","code":"game_running","message":"Close the game before switching accounts"}"""u8)!);
        Assert.Equal("game_running",error.Code);
    }
    [Fact] public void RedactorHidesFingerprintsPayloadsAndLoginValueNames()
    {
        var redactor=new DiagnosticRedactor();
        string text=redactor.Redact("fingerprint=abc payload: QUJD MIHOYOSDK_ADL_PROD_CN_h3123967166=deadbeef");
        Assert.DoesNotContain("abc",text);Assert.DoesNotContain("QUJD",text);Assert.DoesNotContain("deadbeef",text);
        var node=redactor.Sanitize(JsonNode.Parse("""{"accounts":[{"id":"0a1b2c3d","fingerprint":"f","payload":"p"}]}"""))!;
        Assert.Equal("<SECRET>",(string?)node["accounts"]![0]!["fingerprint"]);Assert.Equal("<SECRET>",(string?)node["accounts"]![0]!["payload"]);
        Assert.Equal("0a1b2c3d",(string?)node["accounts"]![0]!["id"]);
    }
}
