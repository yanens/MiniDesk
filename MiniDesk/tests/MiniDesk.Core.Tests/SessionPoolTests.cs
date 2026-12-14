using MiniDesk.Core.Connections;
using MiniDesk.Core.Displays;
using MiniDesk.Core.Sessions;
using MiniDesk.Core.Windows;
using Xunit;
namespace MiniDesk.Core.Tests;
public class SessionPoolTests
{
    sealed class FakeBackend(ConnectionProfile profile) : ISessionBackend, IDisposable
    {
        public ConnectionProfile Profile {get;}=profile;
        public event Action<string>? ConnectionLost;
        public Func<CancellationToken,Task> Connect=_=>Task.CompletedTask;
        public int Connects,Disconnects,Logoffs;public bool Disposed;
        public Task CheckAsync(CancellationToken t)=>Task.CompletedTask;
        public Task InitializeAsync(CancellationToken t)=>Task.CompletedTask;
        public Task ConnectAsync(CancellationToken t){Connects++;return Connect(t);}
        public Task DisconnectAsync(CancellationToken t){Disconnects++;return Task.CompletedTask;}
        public Task LogoffAsync(CancellationToken t){Logoffs++;return Task.CompletedTask;}
        public void Drop()=>ConnectionLost?.Invoke("network drop");
        public void Dispose()=>Disposed=true;
    }
    static ConnectionProfile Profile(string id)=>new(){Id=id,Name=id,Host="127.0.0.2",Username=id};
    static SessionPool<FakeBackend> Pool(int capacity=SessionPool<FakeBackend>.DefaultCapacity)=>new(p=>new FakeBackend(p),capacity:capacity);
    [Fact] public async Task MultipleConnectionsConnectConcurrentlyWithIndependentState()
    {
        var pool=Pool();
        var gateA=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var a=pool.Open(Profile("a")).Session;var b=pool.Open(Profile("b")).Session;var c=pool.Open(Profile("c")).Session;
        a.Backend.Connect=_=>gateA.Task;
        var connectingA=a.Manager.ConnectAsync(default);
        // While A is still logging in, B and C connect fully and independently.
        Assert.True((await b.Manager.ConnectAsync(default)).Success);Assert.True((await c.Manager.ConnectAsync(default)).Success);
        Assert.Equal(SessionState.Connecting,a.Manager.State);Assert.Equal(SessionState.Connected,b.Manager.State);Assert.Equal(SessionState.Connected,c.Manager.State);
        gateA.SetResult();Assert.True((await connectingA).Success);
        Assert.All(pool.Sessions,s=>Assert.Equal(SessionState.Connected,s.Manager.State));
        Assert.Equal(3,pool.Sessions.Select(s=>s.Manager).Distinct().Count());
        Assert.Equal(3,pool.Sessions.Select(s=>s.Backend).Distinct().Count());
        Assert.Equal(3,pool.Sessions.Select(s=>s.Resolution).Distinct().Count());
        Assert.Equal(3,pool.Sessions.Select(s=>s.Resize).Distinct().Count());
        Assert.Equal(3,pool.Sessions.Select(s=>s.Presentation).Distinct().Count());
    }
    [Fact] public void OpeningTheSameConnectionReturnsTheExistingEntry()
    {
        var pool=Pool();int added=0;pool.Added+=_=>added++;
        var first=pool.Open(Profile("a"));var again=pool.Open(Profile("a") with {Name="renamed"});
        Assert.True(first.Created);Assert.False(again.Created);Assert.Same(first.Session,again.Session);
        Assert.Equal(1,pool.Count);Assert.Equal(1,added);Assert.Equal("a",again.Session.Profile.Name);
    }
    [Fact] public async Task DropDisconnectAndCloseAffectOnlyTheirOwnEntry()
    {
        var pool=Pool();var a=pool.Open(Profile("a")).Session;var b=pool.Open(Profile("b")).Session;
        await a.Manager.ConnectAsync(default);await b.Manager.ConnectAsync(default);
        a.Backend.Drop();
        Assert.Equal(SessionState.Disconnected,a.Manager.State);Assert.Equal(SessionState.Connected,b.Manager.State);
        await a.Manager.ConnectAsync(default);
        Assert.True((await pool.CloseAsync("a")).Success);
        Assert.True(a.Backend.Disposed);Assert.Equal(1,a.Backend.Disconnects);Assert.Equal(0,a.Backend.Logoffs);
        Assert.False(b.Backend.Disposed);Assert.Equal(0,b.Backend.Disconnects);Assert.Equal(SessionState.Connected,b.Manager.State);
        Assert.False(pool.TryGet("a",out _));Assert.True(pool.TryGet("b",out _));
    }
    [Fact] public async Task ViewOnlyResolutionAndPresentationStateDoNotLeakBetweenEntries()
    {
        var pool=Pool();var a=pool.Open(Profile("a") with {StartViewOnly=true}).Session;var b=pool.Open(Profile("b")).Session;
        Assert.True(a.ViewOnly);Assert.False(b.ViewOnly);
        a.ViewOnly=false;b.ViewOnly=true;Assert.False(a.ViewOnly);Assert.True(b.ViewOnly);
        Assert.True(a.Presentation.Begin(DesktopLocation.Detached));a.Presentation.Commit(DesktopLocation.Detached);
        Assert.Equal(DesktopLocation.Detached,a.Presentation.Location);Assert.Equal(DesktopLocation.Embedded,b.Presentation.Location);
        a.Resolution.Confirm(new PixelSize(1920,1080));Assert.NotNull(a.Resolution.Actual);Assert.Null(b.Resolution.Actual);
        a.Resize.Submit(new(1280,720),TimeSpan.Zero);Assert.False(b.Resize.TryTake(TimeSpan.FromSeconds(1),out _));Assert.True(a.Resize.TryTake(TimeSpan.FromSeconds(1),out _));
        await Task.CompletedTask;
    }
    [Fact] public void ProfileIsSnapshottedAtOpen()
    {
        var pool=Pool();var source=Profile("a");var entry=pool.Open(source).Session;
        source.Host="10.0.0.9";source.Resolution.Width=3000;
        Assert.Equal("127.0.0.2",entry.Profile.Host);Assert.Equal(1920,entry.Profile.Resolution.Width);Assert.Equal("127.0.0.2",entry.Backend.Profile.Host);
    }
    [Fact] public void CapacityAndInvalidProfilesAreEnforced()
    {
        var pool=Pool(capacity:2);pool.Open(Profile("a"));pool.Open(Profile("b"));
        Assert.Throws<InvalidOperationException>(()=>pool.Open(Profile("c")));
        Assert.Same(pool.Sessions[0],pool.Open(Profile("a")).Session);
        Assert.Throws<InvalidDataException>(()=>Pool().Open(Profile("x") with {Host="bad host"}));
    }
    [Fact] public async Task DisconnectAllClosesEveryEntryWithoutSigningOut()
    {
        var pool=Pool();var removed=new List<string>();pool.Removed+=s=>removed.Add(s.Id);
        var entries=new[]{"a","b","c"}.Select(id=>pool.Open(Profile(id)).Session).ToArray();
        foreach(var e in entries.Take(2))await e.Manager.ConnectAsync(default);
        await pool.DisconnectAllAsync();
        Assert.Equal(0,pool.Count);Assert.Equal(new[]{"a","b","c"},removed);
        Assert.All(entries,e=>{Assert.True(e.Backend.Disposed);Assert.Equal(0,e.Backend.Logoffs);});
        Assert.Equal(1,entries[0].Backend.Disconnects);Assert.Equal(0,entries[2].Backend.Disconnects);
    }
}
