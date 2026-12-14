using System.Net;
using System.Net.Sockets;
using MiniDesk.Core.Input;
using MiniDesk.Windows.Input;
using Xunit;
using F=MiniDesk.Core.Input.MouseBridgeFlags;
namespace MiniDesk.Core.Tests;

/// <summary>Live loopback TCP against an in-process mock receiver; no real input is injected anywhere.</summary>
public class RelativeMouseClientTests
{
    const string Token="minidesk-client-test-token";
    sealed class MockReceiver : IAsyncDisposable
    {
        readonly TcpListener listener=new(IPAddress.Loopback,0);
        readonly byte[] digest;
        readonly bool replyOk;
        public readonly List<MouseBridgePacket> Packets=[];
        public readonly TaskCompletionSource<bool> Handshake=new(TaskCreationOptions.RunContinuationsAsynchronously);
        TcpClient? accepted;
        readonly Task loop;
        public MockReceiver(string token,bool replyOk=true)
        {
            digest=RelativeMouseProtocol.TokenDigest(token);this.replyOk=replyOk;
            listener.Start();loop=Task.Run(RunAsync);
        }
        public int Port=>((IPEndPoint)listener.LocalEndpoint).Port;
        async Task RunAsync()
        {
            try
            {
                accepted=await listener.AcceptTcpClientAsync();
                var stream=accepted.GetStream();
                byte[] hello=new byte[36];await stream.ReadExactlyAsync(hello);
                bool ok=RelativeMouseProtocol.VerifyHandshake(hello,digest);
                Handshake.TrySetResult(ok);
                if(!ok||!replyOk){accepted.Close();return;}
                await stream.WriteAsync(RelativeMouseProtocol.HandshakeOk.ToArray());
                byte[] frame=new byte[20];
                while(true)
                {
                    await stream.ReadExactlyAsync(frame);
                    Assert.True(RelativeMouseProtocol.TryDecode(frame,out var packet));
                    lock(Packets)Packets.Add(packet);
                }
            }
            catch(Exception error) when(error is IOException or SocketException or ObjectDisposedException or EndOfStreamException){}
        }
        public MouseBridgePacket[] Snapshot(){lock(Packets)return [..Packets];}
        public void Drop()=>accepted?.Client.Close();
        public async ValueTask DisposeAsync(){listener.Stop();accepted?.Dispose();try{await loop.WaitAsync(TimeSpan.FromSeconds(3));}catch(Exception error) when(error is TimeoutException){} }
    }
    static async Task Until(Func<bool> condition)
    {
        var deadline=DateTime.UtcNow.AddSeconds(5);
        while(!condition()&&DateTime.UtcNow<deadline)await Task.Delay(10);
        Assert.True(condition(),"condition not reached in 5 s");
    }
    [Fact] public async Task ValidHandshakeStreamsCoalescedMovesWithExactButtonOrder()
    {
        await using var receiver=new MockReceiver(Token);
        await using var client=await RelativeMouseClient.ConnectAsync("127.0.0.1",receiver.Port,RelativeMouseProtocol.TokenDigest(Token));
        Assert.True(await receiver.Handshake.Task);Assert.True(client.IsConnected);
        // 800 small moves around a click-drag and a wheel notch, posted without awaiting (UI-thread pattern).
        for(int i=0;i<400;i++)Assert.True(client.Post(MouseBridgePacket.MoveBy(1,-1)));
        Assert.True(client.Post(new(0,0,F.LeftDown)));
        for(int i=0;i<200;i++)client.Post(MouseBridgePacket.MoveBy(2,0));
        Assert.True(client.Post(new(0,0,F.Wheel,-120)));
        Assert.True(client.Post(new(0,0,F.LeftUp)));
        for(int i=0;i<200;i++)client.Post(MouseBridgePacket.MoveBy(0,3));
        Assert.False(client.Post(new(0,0,(F)0x8000)),"ABSOLUTE-only packets are refused locally");
        await Until(()=>receiver.Snapshot().Sum(p=>p.DeltaY)==-400+600);
        var packets=receiver.Snapshot();
        Assert.Equal(0,client.MovesShed);
        Assert.Equal(400+400,packets.Sum(p=>p.DeltaX));
        Assert.Equal([F.LeftDown,F.Wheel,F.LeftUp],packets.Where(p=>!p.IsPureMove).Select(p=>p.Flags).ToArray());
        int down=Array.FindIndex(packets,p=>p.Flags==F.LeftDown),up=Array.FindIndex(packets,p=>p.Flags==F.LeftUp);
        Assert.Equal(400,packets[..down].Sum(p=>p.DeltaX));         // every move before the click arrived before it
        Assert.Equal(400,packets[down..up].Sum(p=>p.DeltaX));        // and the drag moves stayed between down and up
        Assert.True(packets.Length<803,$"moves were coalesced ({packets.Length} packets on the wire)");
        Assert.Equal(packets.Length,client.PacketsWritten);
    }
    [Fact] public async Task BackpressureShedsMovesButNeverButtonEvents()
    {
        await using var receiver=new MockReceiver(Token);
        await using var client=await RelativeMouseClient.ConnectAsync("127.0.0.1",receiver.Port,RelativeMouseProtocol.TokenDigest(Token));
        Assert.True(client.Post(new(0,0,F.RightDown)));
        for(int i=0;i<20000;i++)client.Post(MouseBridgePacket.MoveBy(1,0));
        Assert.True(client.Post(new(0,0,F.RightUp)));
        await Until(()=>receiver.Snapshot().Any(p=>p.Flags==F.RightUp));
        var packets=receiver.Snapshot();
        Assert.Equal([F.RightDown,F.RightUp],packets.Where(p=>!p.IsPureMove).Select(p=>p.Flags).ToArray());
        Assert.Equal(20000-client.MovesShed,packets.Sum(p=>(long)p.DeltaX));
    }
    [Fact] public async Task WrongTokenIsRejected()
    {
        await using var receiver=new MockReceiver(Token);
        var error=await Assert.ThrowsAsync<MouseBridgeException>(()=>RelativeMouseClient.ConnectAsync("127.0.0.1",receiver.Port,RelativeMouseProtocol.TokenDigest(Token+"-wrong")));
        Assert.Equal(MouseBridgeFailure.Rejected,error.Kind);
        Assert.False(await receiver.Handshake.Task);
    }
    [Fact] public async Task MissingReceiverIsUnreachable()
    {
        var probe=new TcpListener(IPAddress.Loopback,0);probe.Start();int port=((IPEndPoint)probe.LocalEndpoint).Port;probe.Stop();
        var error=await Assert.ThrowsAsync<MouseBridgeException>(()=>RelativeMouseClient.ConnectAsync("127.0.0.1",port,RelativeMouseProtocol.TokenDigest(Token)));
        Assert.Equal(MouseBridgeFailure.Unreachable,error.Kind);
    }
    [Fact] public async Task SilentReceiverTimesOutWithinThreeSeconds()
    {
        var silent=new TcpListener(IPAddress.Loopback,0);silent.Start();
        try
        {
            var started=DateTime.UtcNow;
            var error=await Assert.ThrowsAsync<MouseBridgeException>(()=>RelativeMouseClient.ConnectAsync("127.0.0.1",((IPEndPoint)silent.LocalEndpoint).Port,RelativeMouseProtocol.TokenDigest(Token)));
            Assert.Equal(MouseBridgeFailure.Timeout,error.Kind);
            Assert.InRange((DateTime.UtcNow-started).TotalSeconds,2,6);
        }
        finally {silent.Stop();}
    }
    [Fact] public async Task ReceiverDropRaisesDisconnectedOnceAndRefusesFurtherPackets()
    {
        await using var receiver=new MockReceiver(Token);
        var client=await RelativeMouseClient.ConnectAsync("127.0.0.1",receiver.Port,RelativeMouseProtocol.TokenDigest(Token));
        int events=0;var lost=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected+=reason=>{Interlocked.Increment(ref events);lost.TrySetResult(reason);};
        receiver.Drop();
        string reason=await lost.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(string.IsNullOrWhiteSpace(reason));
        Assert.False(client.IsConnected);Assert.False(client.Post(MouseBridgePacket.MoveBy(1,1)));
        await client.DisposeAsync();await Task.Delay(100);
        Assert.Equal(1,events);
    }
    [Fact] public async Task GracefulDisposeFlushesQueuedReleasesWithoutDisconnectedEvent()
    {
        await using var receiver=new MockReceiver(Token);
        var client=await RelativeMouseClient.ConnectAsync("127.0.0.1",receiver.Port,RelativeMouseProtocol.TokenDigest(Token));
        bool raised=false;client.Disconnected+=_=>raised=true;
        var held=new MouseButtonState();held.Track(new(0,0,F.RightDown));held.Track(new(0,0,F.XDown,1));
        client.Post(new(0,0,F.RightDown));client.Post(new(0,0,F.XDown,1));
        foreach(var release in RelativeMouseProtocol.ReleaseAll(held))client.Post(release);
        await client.DisposeAsync();
        await Until(()=>receiver.Snapshot().Length==4);
        Assert.Equal([new MouseBridgePacket(0,0,F.RightDown),new(0,0,F.XDown,1),new(0,0,F.RightUp),new(0,0,F.XUp,1)],receiver.Snapshot());
        Assert.False(raised);
    }
}
