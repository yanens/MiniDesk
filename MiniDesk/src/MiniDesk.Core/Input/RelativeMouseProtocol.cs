using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
namespace MiniDesk.Core.Input;

/// <summary>
/// Mouse event bits carried by the bridge. Values equal the Win32 MOUSEEVENTF_* bits so the receiver can pass them
/// straight to SendInput after masking. MOUSEEVENTF_ABSOLUTE (0x8000), VIRTUALDESK (0x4000), MOVE_NOCOALESCE
/// (0x2000) and the legacy 0x0200/0x0400 bits are deliberately not representable (see AllowedMask).
/// </summary>
[Flags]
public enum MouseBridgeFlags : uint
{
    None=0,
    Move=0x0001,
    LeftDown=0x0002,LeftUp=0x0004,
    RightDown=0x0008,RightUp=0x0010,
    MiddleDown=0x0020,MiddleUp=0x0040,
    XDown=0x0080,XUp=0x0100,
    Wheel=0x0800,HWheel=0x1000,
}

/// <summary>One relative mouse event. Deltas are raw device counts; MouseData is XBUTTON1/2 or a signed wheel delta.</summary>
public readonly record struct MouseBridgePacket(int DeltaX,int DeltaY,MouseBridgeFlags Flags,int MouseData=0)
{
    public static MouseBridgePacket MoveBy(int dx,int dy)=>new(dx,dy,MouseBridgeFlags.Move);
    public bool IsPureMove=>Flags==MouseBridgeFlags.Move&&MouseData==0;
}

/// <summary>
/// Wire format shared with tools/mouse-receiver/mouse_receiver.py. All integers are little-endian.
/// <para>Handshake (client → server, 36 bytes): ASCII "MDR1" (bytes 4D 44 52 31) + SHA-256(UTF-8(token)).
/// Server compares the digest in constant time and answers ASCII "MDOK" (4D 44 4F 4B) or closes the socket.</para>
/// <para>Packet (client → server, 20 bytes): uint32 magic 0x4D444D31 (bytes 31 4D 44 4D) · int32 dx · int32 dy ·
/// uint32 flags · int32 mouseData. Flags outside AllowedMask are stripped; contradictory or out-of-range packets
/// are rejected. There are no strings and no commands.</para>
/// </summary>
public static class RelativeMouseProtocol
{
    public const int HandshakeSize=36;
    public const int PacketSize=20;
    public const uint PacketMagic=0x4D444D31;
    public const uint AllowedMask=0x19FF;
    public const uint AbsoluteFlag=0x8000;
    public const int MaxDelta=32767;
    public const int MaxWheel=120*64;
    public const int DefaultPort=28765;
    public const int MinTokenLength=16;
    public const int MaxTokenLength=256;
    public static ReadOnlySpan<byte> HandshakeMagic=>"MDR1"u8;
    public static ReadOnlySpan<byte> HandshakeOk=>"MDOK"u8;
    const MouseBridgeFlags XFlags=MouseBridgeFlags.XDown|MouseBridgeFlags.XUp;
    const MouseBridgeFlags WheelFlags=MouseBridgeFlags.Wheel|MouseBridgeFlags.HWheel;

    /// <summary>Token rule shared with the receiver: 16..256 printable ASCII characters, no whitespace.</summary>
    public static bool IsValidToken(ReadOnlySpan<char> token)
    {
        if(token.Length is <MinTokenLength or >MaxTokenLength)return false;
        foreach(char c in token)if(c is <'!' or >'~')return false;
        return true;
    }
    public static byte[] TokenDigest(ReadOnlySpan<char> token)
    {
        if(!IsValidToken(token))throw new ArgumentException($"Bridge token must be {MinTokenLength}..{MaxTokenLength} printable ASCII characters without spaces.",nameof(token));
        byte[] utf8=new byte[Encoding.UTF8.GetByteCount(token)];
        try {Encoding.UTF8.GetBytes(token,utf8);return SHA256.HashData(utf8);}
        finally {CryptographicOperations.ZeroMemory(utf8);}
    }
    public static byte[] BuildHandshake(ReadOnlySpan<byte> tokenDigest)
    {
        if(tokenDigest.Length!=32)throw new ArgumentException("SHA-256 digest required",nameof(tokenDigest));
        var frame=new byte[HandshakeSize];
        HandshakeMagic.CopyTo(frame);tokenDigest.CopyTo(frame.AsSpan(4));
        return frame;
    }
    /// <summary>Server-side check (used by tests and mirrored in Python): magic + constant-time digest comparison.</summary>
    public static bool VerifyHandshake(ReadOnlySpan<byte> frame,ReadOnlySpan<byte> expectedDigest)
    {
        if(frame.Length!=HandshakeSize||expectedDigest.Length!=32)return false;
        bool magic=frame[..4].SequenceEqual(HandshakeMagic);
        bool digest=CryptographicOperations.FixedTimeEquals(frame[4..],expectedDigest);
        return magic&digest;
    }
    /// <summary>Masks flags and validates ranges. Returns null for packets that must not be sent at all.</summary>
    public static MouseBridgePacket? Sanitize(MouseBridgePacket packet)
    {
        var flags=(MouseBridgeFlags)((uint)packet.Flags&AllowedMask);
        if(flags==MouseBridgeFlags.None)return null;
        int dx=packet.DeltaX,dy=packet.DeltaY,data=packet.MouseData;
        if((flags&MouseBridgeFlags.Move)==0){dx=0;dy=0;}
        else if(Math.Abs((long)dx)>MaxDelta||Math.Abs((long)dy)>MaxDelta)return null;
        bool x=(flags&XFlags)!=0,wheel=(flags&WheelFlags)!=0;
        // mouseData has one meaning per event: X button id or wheel delta, never both.
        if(x&&wheel)return null;
        if((flags&WheelFlags)==WheelFlags)return null;
        if((flags&MouseBridgeFlags.XDown)!=0&&(flags&MouseBridgeFlags.XUp)!=0)return null;
        if(x&&data is not (1 or 2))return null;
        if(wheel&&(data==0||Math.Abs((long)data)>MaxWheel))return null;
        if(!x&&!wheel)data=0;
        return new(dx,dy,flags,data);
    }
    public static void Encode(MouseBridgePacket packet,Span<byte> destination)
    {
        if(destination.Length<PacketSize)throw new ArgumentException("20-byte buffer required",nameof(destination));
        var clean=Sanitize(packet)??throw new ArgumentException("Packet is not valid for the bridge",nameof(packet));
        BinaryPrimitives.WriteUInt32LittleEndian(destination,PacketMagic);
        BinaryPrimitives.WriteInt32LittleEndian(destination[4..],clean.DeltaX);
        BinaryPrimitives.WriteInt32LittleEndian(destination[8..],clean.DeltaY);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..],(uint)clean.Flags);
        BinaryPrimitives.WriteInt32LittleEndian(destination[16..],clean.MouseData);
    }
    public static byte[] Encode(MouseBridgePacket packet){var buffer=new byte[PacketSize];Encode(packet,buffer);return buffer;}
    /// <summary>Strict decode: exact length, magic, then Sanitize (unknown bits and ABSOLUTE stripped).</summary>
    public static bool TryDecode(ReadOnlySpan<byte> frame,out MouseBridgePacket packet)
    {
        packet=default;
        if(frame.Length!=PacketSize||BinaryPrimitives.ReadUInt32LittleEndian(frame)!=PacketMagic)return false;
        var raw=new MouseBridgePacket(BinaryPrimitives.ReadInt32LittleEndian(frame[4..]),BinaryPrimitives.ReadInt32LittleEndian(frame[8..]),
            (MouseBridgeFlags)BinaryPrimitives.ReadUInt32LittleEndian(frame[12..]),BinaryPrimitives.ReadInt32LittleEndian(frame[16..]));
        if(Sanitize(raw) is not {} clean)return false;
        packet=clean;return true;
    }
    /// <summary>
    /// Merges runs of consecutive pure moves into one move (saturating at MaxDelta, splitting if needed) while keeping
    /// every button/wheel event, and its position relative to the moves, exactly in order.
    /// </summary>
    public static List<MouseBridgePacket> Coalesce(IEnumerable<MouseBridgePacket> packets)
    {
        var result=new List<MouseBridgePacket>();
        long dx=0,dy=0;bool pending=false;
        void Flush()
        {
            while(pending)
            {
                int sx=(int)Math.Clamp(dx,-MaxDelta,MaxDelta),sy=(int)Math.Clamp(dy,-MaxDelta,MaxDelta);
                if(sx!=0||sy!=0)result.Add(MouseBridgePacket.MoveBy(sx,sy));
                dx-=sx;dy-=sy;pending=dx!=0||dy!=0;
            }
        }
        foreach(var packet in packets)
        {
            if(packet.IsPureMove){dx+=packet.DeltaX;dy+=packet.DeltaY;pending=true;continue;}
            Flush();result.Add(packet);
        }
        Flush();
        return result;
    }
    /// <summary>The release events for the given held buttons (used on every fail-open path).</summary>
    public static IEnumerable<MouseBridgePacket> ReleaseAll(MouseButtonState held)
    {
        if(held.Left)yield return new(0,0,MouseBridgeFlags.LeftUp);
        if(held.Right)yield return new(0,0,MouseBridgeFlags.RightUp);
        if(held.Middle)yield return new(0,0,MouseBridgeFlags.MiddleUp);
        if(held.X1)yield return new(0,0,MouseBridgeFlags.XUp,1);
        if(held.X2)yield return new(0,0,MouseBridgeFlags.XUp,2);
    }
}

/// <summary>Which buttons the remote side currently believes are pressed.</summary>
public sealed class MouseButtonState
{
    public bool Left {get;private set;}
    public bool Right {get;private set;}
    public bool Middle {get;private set;}
    public bool X1 {get;private set;}
    public bool X2 {get;private set;}
    public bool Any=>Left||Right||Middle||X1||X2;
    public void Track(MouseBridgePacket p)
    {
        var f=p.Flags;
        if((f&MouseBridgeFlags.LeftDown)!=0)Left=true; if((f&MouseBridgeFlags.LeftUp)!=0)Left=false;
        if((f&MouseBridgeFlags.RightDown)!=0)Right=true; if((f&MouseBridgeFlags.RightUp)!=0)Right=false;
        if((f&MouseBridgeFlags.MiddleDown)!=0)Middle=true; if((f&MouseBridgeFlags.MiddleUp)!=0)Middle=false;
        if((f&MouseBridgeFlags.XDown)!=0){if(p.MouseData==1)X1=true;else if(p.MouseData==2)X2=true;}
        if((f&MouseBridgeFlags.XUp)!=0){if(p.MouseData==1)X1=false;else if(p.MouseData==2)X2=false;}
    }
    public void Clear(){Left=Right=Middle=X1=X2=false;}
}

/// <summary>
/// Converts one RAWMOUSE record (foreground Raw Input) into bridge packets. Absolute devices (MOUSE_MOVE_ABSOLUTE,
/// e.g. tablets or a host that is itself a remote/virtual session) carry no relative deltas and are ignored.
/// </summary>
public static class RawMouseTranslator
{
    public const ushort MouseMoveAbsolute=0x0001;
    const ushort LeftDown=0x0001,LeftUp=0x0002,RightDown=0x0004,RightUp=0x0008,MiddleDown=0x0010,MiddleUp=0x0020,
        X1Down=0x0040,X1Up=0x0080,X2Down=0x0100,X2Up=0x0200,WheelBit=0x0400,HWheelBit=0x0800;
    public static List<MouseBridgePacket> Translate(ushort usFlags,ushort buttonFlags,short buttonData,int lastX,int lastY)
    {
        var packets=new List<MouseBridgePacket>(2);
        bool relative=(usFlags&MouseMoveAbsolute)==0;
        if(relative&&(lastX!=0||lastY!=0))
            packets.Add(MouseBridgePacket.MoveBy(Math.Clamp(lastX,-RelativeMouseProtocol.MaxDelta,RelativeMouseProtocol.MaxDelta),Math.Clamp(lastY,-RelativeMouseProtocol.MaxDelta,RelativeMouseProtocol.MaxDelta)));
        MouseBridgeFlags buttons=MouseBridgeFlags.None;
        if((buttonFlags&LeftDown)!=0)buttons|=MouseBridgeFlags.LeftDown;
        if((buttonFlags&LeftUp)!=0)buttons|=MouseBridgeFlags.LeftUp;
        if((buttonFlags&RightDown)!=0)buttons|=MouseBridgeFlags.RightDown;
        if((buttonFlags&RightUp)!=0)buttons|=MouseBridgeFlags.RightUp;
        if((buttonFlags&MiddleDown)!=0)buttons|=MouseBridgeFlags.MiddleDown;
        if((buttonFlags&MiddleUp)!=0)buttons|=MouseBridgeFlags.MiddleUp;
        if(buttons!=MouseBridgeFlags.None)packets.Add(new(0,0,buttons));
        // X buttons and wheels each need their own mouseData, so they are separate packets.
        if((buttonFlags&X1Down)!=0)packets.Add(new(0,0,MouseBridgeFlags.XDown,1));
        if((buttonFlags&X1Up)!=0)packets.Add(new(0,0,MouseBridgeFlags.XUp,1));
        if((buttonFlags&X2Down)!=0)packets.Add(new(0,0,MouseBridgeFlags.XDown,2));
        if((buttonFlags&X2Up)!=0)packets.Add(new(0,0,MouseBridgeFlags.XUp,2));
        if((buttonFlags&WheelBit)!=0&&buttonData!=0)packets.Add(new(0,0,MouseBridgeFlags.Wheel,Math.Clamp((int)buttonData,-RelativeMouseProtocol.MaxWheel,RelativeMouseProtocol.MaxWheel)));
        if((buttonFlags&HWheelBit)!=0&&buttonData!=0)packets.Add(new(0,0,MouseBridgeFlags.HWheel,Math.Clamp((int)buttonData,-RelativeMouseProtocol.MaxWheel,RelativeMouseProtocol.MaxWheel)));
        return packets;
    }
}
