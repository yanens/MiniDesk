using System.Net.Sockets;
using System.Threading.Channels;
using MiniDesk.Core.Input;
namespace MiniDesk.Windows.Input;

public enum MouseBridgeFailure { Unreachable, Rejected, Timeout }

public sealed class MouseBridgeException(MouseBridgeFailure kind,string message,Exception? inner=null) : Exception(message,inner)
{
    public MouseBridgeFailure Kind {get;}=kind;
}

/// <summary>
/// TCP client for tools/mouse-receiver. Post() never blocks the UI thread: packets go into a bounded channel
/// (DropOldest) drained by one background writer that coalesces consecutive pure moves and keeps every
/// button/wheel event in order. Any socket error or EOF raises Disconnected exactly once (fail-open).
/// </summary>
public sealed class RelativeMouseClient : IAsyncDisposable, IDisposable
{
    public static readonly TimeSpan ConnectTimeout=TimeSpan.FromSeconds(3);
    public const int QueueCapacity=1024;
    /// <summary>Slots kept free for button/wheel events: under backpressure pure moves are dropped first.</summary>
    public const int ReservedForButtons=128;
    readonly Channel<MouseBridgePacket> queue=Channel.CreateBounded<MouseBridgePacket>(new BoundedChannelOptions(QueueCapacity)
        {SingleReader=true,SingleWriter=false,FullMode=BoundedChannelFullMode.DropOldest,AllowSynchronousContinuations=false});
    readonly CancellationTokenSource stop=new();
    TcpClient? tcp;
    NetworkStream? stream;
    Task? writer,monitor;
    int closed;
    long written,shed;
    RelativeMouseClient(){}
    /// <summary>Raised once, on a background thread, when the bridge stops for any reason other than Dispose.</summary>
    public event Action<string>? Disconnected;
    public bool IsConnected=>Volatile.Read(ref closed)==0&&stream!=null;
    /// <summary>Packets written to the socket after coalescing (diagnostics/tests).</summary>
    public long PacketsWritten=>Interlocked.Read(ref written);
    /// <summary>Pure moves discarded under backpressure (diagnostics/tests).</summary>
    public long MovesShed=>Interlocked.Read(ref shed);

    public static async Task<RelativeMouseClient> ConnectAsync(string host,int port,byte[] tokenDigest,CancellationToken token=default)
    {
        if(tokenDigest is not {Length:32})throw new ArgumentException("SHA-256 digest required",nameof(tokenDigest));
        var client=new RelativeMouseClient();
        try {await client.OpenAsync(host,port,tokenDigest,token).ConfigureAwait(false);return client;}
        catch {client.Dispose();throw;}
    }
    async Task OpenAsync(string host,int port,byte[] digest,CancellationToken token)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ConnectTimeout);
        tcp=new TcpClient{NoDelay=true};
        try {await tcp.ConnectAsync(host,port,timeout.Token).ConfigureAwait(false);}
        catch(OperationCanceledException) when(!token.IsCancellationRequested)
        {throw new MouseBridgeException(MouseBridgeFailure.Timeout,$"Connecting to the mouse receiver at {host}:{port} timed out after {ConnectTimeout.TotalSeconds:0} s.");}
        catch(SocketException error)
        {throw new MouseBridgeException(MouseBridgeFailure.Unreachable,$"The mouse receiver at {host}:{port} is not reachable ({error.SocketErrorCode}).",error);}
        stream=tcp.GetStream();
        byte[] handshake=RelativeMouseProtocol.BuildHandshake(digest);
        try
        {
            await stream.WriteAsync(handshake,timeout.Token).ConfigureAwait(false);
            byte[] reply=new byte[4];int read=0;
            while(read<reply.Length)
            {
                int n=await stream.ReadAsync(reply.AsMemory(read),timeout.Token).ConfigureAwait(false);
                if(n==0)throw new MouseBridgeException(MouseBridgeFailure.Rejected,"The mouse receiver closed the connection during the handshake (token mismatch?).");
                read+=n;
            }
            if(!reply.AsSpan().SequenceEqual(RelativeMouseProtocol.HandshakeOk))throw new MouseBridgeException(MouseBridgeFailure.Rejected,"The mouse receiver sent an unexpected handshake reply.");
        }
        catch(OperationCanceledException) when(!token.IsCancellationRequested)
        {throw new MouseBridgeException(MouseBridgeFailure.Timeout,"The mouse receiver did not answer the handshake within 3 s.");}
        catch(IOException error)
        {throw new MouseBridgeException(MouseBridgeFailure.Rejected,"The mouse receiver closed the connection during the handshake (token mismatch?).",error);}
        finally {Array.Clear(handshake);}
        writer=Task.Run(WriteLoopAsync);
        monitor=Task.Run(MonitorLoopAsync);
    }
    /// <summary>Queues one event. Never blocks; returns false if the bridge is closed or the packet is invalid.</summary>
    public bool Post(MouseBridgePacket packet)
    {
        if(!IsConnected||RelativeMouseProtocol.Sanitize(packet) is not {} clean)return false;
        // A stalled socket must never cost a button release: shed movement before DropOldest could reach a button event.
        if(clean.IsPureMove&&queue.Reader.Count>=QueueCapacity-ReservedForButtons){Interlocked.Increment(ref shed);return true;}
        return queue.Writer.TryWrite(clean);
    }
    async Task WriteLoopAsync()
    {
        var batch=new List<MouseBridgePacket>(256);
        byte[] buffer=new byte[RelativeMouseProtocol.PacketSize*256];
        try
        {
            while(await queue.Reader.WaitToReadAsync(stop.Token).ConfigureAwait(false))
            {
                batch.Clear();
                while(batch.Count<4096&&queue.Reader.TryRead(out var packet))batch.Add(packet);
                var coalesced=RelativeMouseProtocol.Coalesce(batch);
                int size=coalesced.Count*RelativeMouseProtocol.PacketSize;
                if(buffer.Length<size)buffer=new byte[size];
                for(int i=0;i<coalesced.Count;i++)RelativeMouseProtocol.Encode(coalesced[i],buffer.AsSpan(i*RelativeMouseProtocol.PacketSize));
                await stream!.WriteAsync(buffer.AsMemory(0,size),stop.Token).ConfigureAwait(false);
                Interlocked.Add(ref written,coalesced.Count);
            }
        }
        catch(OperationCanceledException) when(stop.IsCancellationRequested){}
        catch(Exception error) when(error is IOException or SocketException or ObjectDisposedException){Fail($"mouse bridge write failed: {error.Message}");}
    }
    async Task MonitorLoopAsync()
    {
        // The receiver never sends data after "MDOK"; a completed read means EOF or a protocol violation.
        byte[] probe=new byte[1];
        try
        {
            int n=await stream!.ReadAsync(probe,stop.Token).ConfigureAwait(false);
            Fail(n==0?"mouse receiver closed the connection":"mouse receiver sent unexpected data");
        }
        catch(OperationCanceledException) when(stop.IsCancellationRequested){}
        catch(Exception error) when(error is IOException or SocketException or ObjectDisposedException){Fail($"mouse bridge connection lost: {error.Message}");}
    }
    void Fail(string reason)
    {
        if(Interlocked.Exchange(ref closed,1)!=0)return;
        Shutdown();
        Disconnected?.Invoke(reason);
    }
    void Shutdown()
    {
        queue.Writer.TryComplete();
        try {stop.Cancel();} catch(ObjectDisposedException){}
        try {tcp?.Client.Shutdown(SocketShutdown.Both);} catch(Exception error) when(error is SocketException or ObjectDisposedException){}
        tcp?.Dispose();
    }
    /// <summary>Graceful close: flushes queued events (e.g. button releases) for up to 500 ms, then closes. No Disconnected event.</summary>
    public async ValueTask DisposeAsync()
    {
        if(Interlocked.Exchange(ref closed,1)!=0)return;
        queue.Writer.TryComplete();
        if(writer!=null){try {await writer.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);} catch(TimeoutException){}}
        Shutdown();
        if(monitor!=null){try {await monitor.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);} catch(TimeoutException){}}
        stop.Dispose();
    }
    /// <summary>Immediate close without flushing. No Disconnected event.</summary>
    public void Dispose()
    {
        if(Interlocked.Exchange(ref closed,1)!=0)return;
        Shutdown();
    }
}
