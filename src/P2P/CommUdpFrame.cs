using System.Buffers.Binary;
using System.Text;

namespace GeckoEmulator.P2P;

public enum CommUdpKind
{
    Unknown = 0,
    Init = 1,
    Conn = 2,
    Disc = 3,
    Nak = 4,
    Poke = 5,
    Unreliable = 6,
    Reliable = 7,
    Ack = 8,
}

public readonly record struct CommUdpMessage(uint Seq, byte[] Body);

public sealed class CommUdpFrame
{
    public const int HeaderSize = 8;

    public const uint SeqInit = 1;
    public const uint SeqConn = 2;
    public const uint SeqDisc = 3;
    public const uint SeqNak = 4;
    public const uint SeqPoke = 5;
    public const uint SeqUnreliableFirst = 0x80;
    public const uint SeqReliableFirst = 0x100;

    public const int MultiShift = 28;
    public const uint MultiMask = 0xF0000000;
    public const uint SeqMask = 0x0FFFFFFF;

    public const int MaxPackedLength = 250;

    public uint RawSeq { get; }

    public uint Ack { get; }

    public byte[] Body { get; }

    public CommUdpFrame(uint rawSeq, uint ack, byte[] body)
    {
        RawSeq = rawSeq;
        Ack = ack;
        Body = body ?? [];
    }

    public int MultiCount => IsMulti(RawSeq) ? (int)(RawSeq >> MultiShift) : 0;

    public uint Seq => IsMulti(RawSeq) ? RawSeq & SeqMask : RawSeq;

    public CommUdpKind Kind => Classify(RawSeq, Body.Length);

    public static bool IsMulti(uint rawSeq) => rawSeq > 0x10000000;

    public static CommUdpKind Classify(uint rawSeq, int bodyLength)
    {
        var seq = IsMulti(rawSeq) ? rawSeq & SeqMask : rawSeq;
        if (!IsMulti(rawSeq))
        {
            switch (rawSeq)
            {
                case SeqInit: return CommUdpKind.Init;
                case SeqConn: return CommUdpKind.Conn;
                case SeqDisc: return CommUdpKind.Disc;
                case SeqNak: return CommUdpKind.Nak;
                case SeqPoke: return CommUdpKind.Poke;
            }
        }
        if (seq < SeqUnreliableFirst) return CommUdpKind.Unknown;
        if (seq < SeqReliableFirst) return CommUdpKind.Unreliable;
        return bodyLength == 0 ? CommUdpKind.Ack : CommUdpKind.Reliable;
    }

    public static bool TryParse(ReadOnlySpan<byte> data, out CommUdpFrame frame)
    {
        frame = null!;
        if (data.Length < HeaderSize) return false;
        frame = new CommUdpFrame(
            BinaryPrimitives.ReadUInt32BigEndian(data),
            BinaryPrimitives.ReadUInt32BigEndian(data[4..]),
            data[HeaderSize..].ToArray());
        return true;
    }

    public byte[] Encode() => Encode(RawSeq, Ack, Body);

    public static byte[] Encode(uint rawSeq, uint ack, ReadOnlySpan<byte> body)
    {
        var data = new byte[HeaderSize + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(data, rawSeq);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4), ack);
        body.CopyTo(data.AsSpan(HeaderSize));
        return data;
    }

    public bool TryUnpack(out List<CommUdpMessage> messages)
    {
        messages = new List<CommUdpMessage>();
        var k = MultiCount;
        if (k == 0)
        {
            messages.Add(new CommUdpMessage(Seq, Body));
            return true;
        }

        var end = Body.Length;
        var seq = Seq - (uint)k;
        for (var i = 0; i < k; i++)
        {
            if (end < 1) { messages.Clear(); return false; }
            var len = Body[end - 1];
            end--;
            if (len > end) { messages.Clear(); return false; }
            end -= len;
            messages.Add(new CommUdpMessage(seq++, Body.AsSpan(end, len).ToArray()));
        }
        messages.Add(new CommUdpMessage(seq, Body.AsSpan(0, end).ToArray()));
        return true;
    }

    public static CommUdpFrame BuildPacked(uint headSeq, uint ack, IReadOnlyList<byte[]> newestFirst)
    {
        if (newestFirst.Count == 0 || newestFirst.Count > 16)
            throw new ArgumentException("Entre 1 et 16 messages par trame.", nameof(newestFirst));
        if ((headSeq & MultiMask) != 0)
            throw new ArgumentException("Seq de tête trop grand.", nameof(headSeq));

        var size = newestFirst[0].Length;
        for (var i = 1; i < newestFirst.Count; i++)
        {
            if (newestFirst[i].Length > MaxPackedLength)
                throw new ArgumentException($"Message empaqueté de {newestFirst[i].Length} o (max {MaxPackedLength}).");
            size += newestFirst[i].Length + 1;
        }

        var body = new byte[size];
        newestFirst[0].CopyTo(body, 0);
        var pos = newestFirst[0].Length;
        for (var i = 1; i < newestFirst.Count; i++)
        {
            newestFirst[i].CopyTo(body, pos);
            pos += newestFirst[i].Length;
            body[pos++] = (byte)newestFirst[i].Length;
        }
        var raw = headSeq | ((uint)(newestFirst.Count - 1) << MultiShift);
        return new CommUdpFrame(raw, ack, body);
    }

    public static CommUdpFrame Init(uint ident, uint clientIdent = 0) => new(SeqInit, ident, U32(clientIdent));

    public static CommUdpFrame Conn(uint ident) => new(SeqConn, ident, []);

    public static CommUdpFrame Disc(uint ident) => new(SeqDisc, ident, []);

    public static CommUdpFrame Nak(uint expectedSeq) => new(SeqNak, expectedSeq, []);

    public static CommUdpFrame Poke(uint ident, uint clientIdent = 0) => new(SeqPoke, ident, U32(clientIdent));

    public static CommUdpFrame AckOnly(uint seq, uint ack) => new(seq, ack, []);

    private static byte[] U32(uint v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        return b;
    }

    public static uint Hash(string text)
    {
        var h = 0;
        foreach (var c in text)
            h = (h << 5) ^ (h >> 27) ^ c;
        return unchecked((uint)h);
    }

    public static uint ComputeIdent(long lid, long gid, long pid) => Hash($"{lid:x}{gid:x}{pid:x}");

    public override string ToString()
    {
        var sb = new StringBuilder();
        sb.Append(Kind switch
        {
            CommUdpKind.Init => "INIT",
            CommUdpKind.Conn => "CONN",
            CommUdpKind.Disc => "DISC",
            CommUdpKind.Nak => "NAK",
            CommUdpKind.Poke => "POKE",
            CommUdpKind.Unreliable => "U",
            CommUdpKind.Reliable => "R",
            CommUdpKind.Ack => "ACK",
            _ => "?",
        });
        sb.Append(" seq=0x").Append(Seq.ToString("x"));
        if (MultiCount > 0) sb.Append("(+").Append(MultiCount).Append(')');
        sb.Append(" ack=0x").Append(Ack.ToString("x")).Append(' ').Append(Body.Length).Append('o');
        return sb.ToString();
    }
}
