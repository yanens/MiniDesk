using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using MiniDesk.Core.Input;
using Xunit;
using F=MiniDesk.Core.Input.MouseBridgeFlags;
namespace MiniDesk.Core.Tests;

public class RelativeMouseProtocolTests
{
    const string Token="minidesk-test-token-0001";
    // Shared with tools/mouse-receiver/tests/test_mouse_receiver.py
    const string VectorPacketHex="314d444d05000000fdffffff0300000000000000";
    const string VectorDigestHex="4f223cfa5407b13f8614f35468403f2d6497d3cef2c9945087358edea9bdaea2";
    static byte[] Frame(uint magic,int dx,int dy,uint flags,int data)
    {
        var b=new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(b,magic);BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4),dx);BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8),dy);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(12),flags);BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(16),data);return b;
    }
    [Fact] public void PacketIsTwentyBytesLittleEndianAndMatchesPythonVector()
    {
        byte[] frame=RelativeMouseProtocol.Encode(new(5,-3,F.Move|F.LeftDown));
        Assert.Equal(20,frame.Length);
        Assert.Equal(VectorPacketHex,Convert.ToHexStringLower(frame));
        Assert.Equal("1MDM",Encoding.ASCII.GetString(frame,0,4));   // 0x4D444D31 written little-endian
        Assert.True(RelativeMouseProtocol.TryDecode(frame,out var packet));
        Assert.Equal(new MouseBridgePacket(5,-3,F.Move|F.LeftDown),packet);
    }
    [Theory]
    [InlineData(1,2,(uint)F.Move,0)]
    [InlineData(0,0,(uint)(F.RightDown|F.RightUp),0)]
    [InlineData(0,0,(uint)F.XDown,2)]
    [InlineData(0,0,(uint)F.XUp,1)]
    [InlineData(0,0,(uint)F.Wheel,-240)]
    [InlineData(0,0,(uint)F.HWheel,120)]
    [InlineData(-32767,32767,(uint)(F.Move|F.MiddleDown),0)]
    public void RoundTripsEveryEventKind(int dx,int dy,uint flags,int data)
    {
        var packet=new MouseBridgePacket(dx,dy,(F)flags,data);
        Assert.True(RelativeMouseProtocol.TryDecode(RelativeMouseProtocol.Encode(packet),out var decoded));
        Assert.Equal(packet,decoded);
    }
    [Fact] public void AbsoluteAndUnknownBitsAreStripped()
    {
        Assert.Equal(0x19FFu,RelativeMouseProtocol.AllowedMask);
        Assert.Equal(0u,RelativeMouseProtocol.AllowedMask&RelativeMouseProtocol.AbsoluteFlag);
        foreach(F flag in Enum.GetValues<F>())Assert.Equal((uint)flag,(uint)flag&RelativeMouseProtocol.AllowedMask);
        Assert.True(RelativeMouseProtocol.TryDecode(Frame(RelativeMouseProtocol.PacketMagic,9,9,0x8000|0x4000|0x2000|0x0400|0x0200|0xFFFF0000|(uint)F.Move,0),out var packet));
        Assert.Equal(F.Move,packet.Flags);
        Assert.False(RelativeMouseProtocol.TryDecode(Frame(RelativeMouseProtocol.PacketMagic,9,9,0x8000,0),out _),"ABSOLUTE alone leaves nothing to send");
        // Encoding also strips: a caller cannot put ABSOLUTE on the wire.
        byte[] wire=RelativeMouseProtocol.Encode(new(1,1,F.Move|(F)0x8000));
        Assert.Equal((uint)F.Move,BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(12)));
    }
    public static TheoryData<string,byte[]> InvalidFrames()
    {
        byte[] good=RelativeMouseProtocol.Encode(MouseBridgePacket.MoveBy(1,1));
        uint m=RelativeMouseProtocol.PacketMagic;
        return new()
        {
            {"short",good[..19]},{"long",[..good,0]},{"empty",[]},{"magic",Frame(0x3152444D,1,1,1,0)},
            {"x+wheel",Frame(m,0,0,(uint)(F.XDown|F.Wheel),1)},{"both wheels",Frame(m,0,0,(uint)(F.Wheel|F.HWheel),120)},
            {"x id 0",Frame(m,0,0,(uint)F.XDown,0)},{"x id 3",Frame(m,0,0,(uint)F.XUp,3)},{"x down+up",Frame(m,0,0,(uint)(F.XDown|F.XUp),1)},
            {"zero wheel",Frame(m,0,0,(uint)F.Wheel,0)},{"huge wheel",Frame(m,0,0,(uint)F.Wheel,120*65)},
            {"huge dx",Frame(m,40000,0,(uint)F.Move,0)},{"min dy",Frame(m,0,int.MinValue,(uint)F.Move,0)},{"no flags",Frame(m,3,3,0,0)},
        };
    }
    [Theory,MemberData(nameof(InvalidFrames))]
    public void InvalidFramesAreRejected(string name,byte[] frame)=>Assert.False(RelativeMouseProtocol.TryDecode(frame,out _),name);
    [Fact] public void DeltasWithoutMoveAndStrayMouseDataAreZeroed()
    {
        Assert.True(RelativeMouseProtocol.TryDecode(Frame(RelativeMouseProtocol.PacketMagic,50,60,(uint)F.LeftDown,77),out var p));
        Assert.Equal(new MouseBridgePacket(0,0,F.LeftDown,0),p);
    }
    [Fact] public void HandshakeIsMagicPlusSha256AndVerifiedInConstantTime()
    {
        byte[] digest=RelativeMouseProtocol.TokenDigest(Token);
        Assert.Equal(VectorDigestHex,Convert.ToHexStringLower(digest));
        Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(Token)),digest);
        byte[] frame=RelativeMouseProtocol.BuildHandshake(digest);
        Assert.Equal(36,frame.Length);
        Assert.Equal("MDR1",Encoding.ASCII.GetString(frame,0,4));
        Assert.True(RelativeMouseProtocol.VerifyHandshake(frame,digest));
        byte[] badMagic=(byte[])frame.Clone();badMagic[3]=(byte)'2';
        Assert.False(RelativeMouseProtocol.VerifyHandshake(badMagic,digest));
        Assert.False(RelativeMouseProtocol.VerifyHandshake(RelativeMouseProtocol.BuildHandshake(RelativeMouseProtocol.TokenDigest(Token+"x")),digest));
        Assert.False(RelativeMouseProtocol.VerifyHandshake(frame[..35],digest));
        Assert.Equal("MDOK",Encoding.ASCII.GetString(RelativeMouseProtocol.HandshakeOk));
    }
    [Theory][InlineData("short")][InlineData("has space in the token")][InlineData("tab\tin-token-xxxxx")][InlineData("ünicode-token-abcdef")]
    public void InvalidTokensAreRefused(string token)
    {
        Assert.False(RelativeMouseProtocol.IsValidToken(token));
        Assert.Throws<ArgumentException>(()=>RelativeMouseProtocol.TokenDigest(token));
    }
    [Fact] public void TokenLengthBoundaries()
    {
        Assert.True(RelativeMouseProtocol.IsValidToken(new string('x',16)));Assert.True(RelativeMouseProtocol.IsValidToken(new string('x',256)));
        Assert.False(RelativeMouseProtocol.IsValidToken(new string('x',15)));Assert.False(RelativeMouseProtocol.IsValidToken(new string('x',257)));
    }
    [Fact] public void CoalesceMergesMoveRunsAndKeepsButtonOrder()
    {
        var input=new[]
        {
            MouseBridgePacket.MoveBy(1,1),MouseBridgePacket.MoveBy(2,-1),new(0,0,F.LeftDown),MouseBridgePacket.MoveBy(3,3),MouseBridgePacket.MoveBy(4,4),
            new(0,0,F.Wheel,120),new(0,0,F.LeftUp),MouseBridgePacket.MoveBy(-5,0),MouseBridgePacket.MoveBy(5,0),
        };
        var output=RelativeMouseProtocol.Coalesce(input);
        Assert.Equal([MouseBridgePacket.MoveBy(3,0),new(0,0,F.LeftDown),MouseBridgePacket.MoveBy(7,7),new(0,0,F.Wheel,120),new(0,0,F.LeftUp)],output);
        Assert.Equal(input.Sum(p=>p.DeltaX),output.Sum(p=>p.DeltaX));Assert.Equal(input.Sum(p=>p.DeltaY),output.Sum(p=>p.DeltaY));
    }
    [Fact] public void CoalesceSplitsInsteadOfOverflowing()
    {
        var output=RelativeMouseProtocol.Coalesce(Enumerable.Repeat(MouseBridgePacket.MoveBy(30000,-30000),3));
        Assert.All(output,p=>{Assert.InRange(p.DeltaX,-32767,32767);Assert.InRange(p.DeltaY,-32767,32767);Assert.NotNull(RelativeMouseProtocol.Sanitize(p));});
        Assert.Equal(90000,output.Sum(p=>p.DeltaX));Assert.Equal(-90000,output.Sum(p=>p.DeltaY));
    }
    [Fact] public void RawMouseTranslationSeparatesMoveButtonsXAndWheel()
    {
        // LEFT_DOWN | X1_DOWN | WHEEL with a relative move
        var packets=RawMouseTranslator.Translate(0,0x0001|0x0040|0x0400,-120,7,-2);
        Assert.Equal([MouseBridgePacket.MoveBy(7,-2),new(0,0,F.LeftDown),new(0,0,F.XDown,1),new(0,0,F.Wheel,-120)],packets);
        Assert.All(packets,p=>Assert.NotNull(RelativeMouseProtocol.Sanitize(p)));
        Assert.Empty(RawMouseTranslator.Translate(RawMouseTranslator.MouseMoveAbsolute,0,0,30000,30000));   // absolute devices ignored
        Assert.Equal([new MouseBridgePacket(0,0,F.RightUp|F.MiddleDown)],RawMouseTranslator.Translate(0,0x0008|0x0010,0,0,0));
        Assert.Equal([new MouseBridgePacket(0,0,F.XUp,2),new(0,0,F.HWheel,240)],RawMouseTranslator.Translate(0,0x0200|0x0800,240,0,0));
    }
    [Fact] public void HeldButtonsAreTrackedAndReleased()
    {
        var state=new MouseButtonState();
        foreach(var p in new MouseBridgePacket[]{new(0,0,F.LeftDown),new(0,0,F.RightDown),new(0,0,F.RightUp),new(0,0,F.XDown,2),new(0,0,F.MiddleDown)})state.Track(p);
        Assert.True(state.Any);
        Assert.Equal([new MouseBridgePacket(0,0,F.LeftUp),new(0,0,F.MiddleUp),new(0,0,F.XUp,2)],RelativeMouseProtocol.ReleaseAll(state).ToArray());
        state.Clear();Assert.False(state.Any);Assert.Empty(RelativeMouseProtocol.ReleaseAll(state));
    }
}
