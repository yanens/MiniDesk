using MiniDesk.Core.Connections;
using MiniDesk.Core.Displays;
using MiniDesk.Core.Windows;
namespace MiniDesk.Core.Sessions;

/// <summary>
/// One open connection. Every entry owns its own state machine, backend (and therefore its own RDP control),
/// resolution tracking, resize debouncing and presentation state; nothing is shared between entries.
/// </summary>
public sealed class PooledSession<TBackend> where TBackend : ISessionBackend
{
    internal PooledSession(ConnectionProfile profile,TBackend backend,Action<string> log)
    {Profile=profile;Backend=backend;Manager=new(backend,log);}
    public string Id=>Profile.Id;
    /// <summary>Immutable snapshot taken when the session was opened.</summary>
    public ConnectionProfile Profile {get;}
    public TBackend Backend {get;}
    public SessionManager Manager {get;}
    public ResolutionTracker Resolution {get;}=new();
    public ResizeDebouncer Resize {get;}=new();
    public DesktopPresentationState Presentation {get;}=new();
    public bool ViewOnly {get;set;}
}
public sealed class SessionPool<TBackend> where TBackend : ISessionBackend, IDisposable
{
    public const int DefaultCapacity=16;
    readonly Func<ConnectionProfile,TBackend> factory;
    readonly Func<ConnectionProfile,Action<string>> logFactory;
    readonly List<PooledSession<TBackend>> sessions=[];
    public SessionPool(Func<ConnectionProfile,TBackend> factory,Func<ConnectionProfile,Action<string>>? logFactory=null,int capacity=DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity,1);
        this.factory=factory;this.logFactory=logFactory??(_=>_=>{});Capacity=capacity;
    }
    public int Capacity {get;}
    public IReadOnlyList<PooledSession<TBackend>> Sessions=>sessions;
    public int Count=>sessions.Count;
    public event Action<PooledSession<TBackend>>? Added;
    public event Action<PooledSession<TBackend>>? Removed;
    /// <summary>Returns the existing entry for this connection ID (Created=false) instead of opening a duplicate.</summary>
    public (PooledSession<TBackend> Session,bool Created) Open(ConnectionProfile profile)
    {
        ConnectionStore.ValidateProfile(profile);
        if(TryGet(profile.Id,out var existing))return (existing,false);
        if(sessions.Count>=Capacity)throw new InvalidOperationException($"At most {Capacity} connections can be open at the same time.");
        var snapshot=ConnectionStore.Snapshot(profile);
        var backend=factory(snapshot);
        var entry=new PooledSession<TBackend>(snapshot,backend,logFactory(snapshot)){ViewOnly=snapshot.StartViewOnly};
        sessions.Add(entry);Added?.Invoke(entry);return (entry,true);
    }
    public bool TryGet(string id,out PooledSession<TBackend> session)
    {
        session=sessions.FirstOrDefault(s=>s.Id==id)!;
        return session!=null;
    }
    /// <summary>Disconnects (never signs out) and releases one entry. Other entries are untouched.</summary>
    public async Task<SessionResult> CloseAsync(string id,CancellationToken token=default)
    {
        if(!TryGet(id,out var entry))return new(true,"Not open");
        var result=entry.Manager.State is SessionState.Connected or SessionState.Connecting?await entry.Manager.DisconnectAsync(token):new(true,"Not connected");
        Release(entry);return result;
    }
    /// <summary>Removes an entry without awaiting a disconnect (used after the caller already disconnected).</summary>
    public void Release(PooledSession<TBackend> entry)
    {
        if(!sessions.Remove(entry))return;
        try {entry.Backend.Dispose();}
        finally {Removed?.Invoke(entry);}
    }
    /// <summary>Disconnects every entry independently; one failure does not prevent the others from closing.</summary>
    public async Task DisconnectAllAsync(CancellationToken token=default)
    {
        foreach(var entry in sessions.ToArray())
        {
            try {await CloseAsync(entry.Id,token);}
            catch(Exception) when(!token.IsCancellationRequested){Release(entry);}
        }
    }
}
