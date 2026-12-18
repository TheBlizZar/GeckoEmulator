using System.Buffers.Binary;

namespace GeckoEmulator.P2P;

public readonly record struct NglSync(uint Echo, uint Now, ushort Latency)
{
    public const int Size = 10;
}

public sealed record NetGameLinkFrame(byte Kind, byte[] Body, NglSync? Sync = null)
{
    public const byte SyncFlag = 0x40;
    public const byte KindSyncOnly = 0;
    public const byte KindLinkControl = 2;
    public const byte KindReliable = 6;
    public const byte KindUnreliable = 7;
    public const byte KindUnreliableFlag3 = 8;

    public const int MaxGmDataSize = 0x4AF;

    public bool IsUnreliable => Kind is KindUnreliable or KindUnreliableFlag3;

    public bool IsUserData => Kind is KindReliable or KindUnreliable;

    public int EncodedLength => Body.Length + (Sync is null ? 0 : NglSync.Size) + 1;

    public static NetGameLinkFrame SyncOnly(NglSync sync) => new(KindSyncOnly, [], sync);

    public static NetGameLinkFrame UserData(byte[] gmBody, bool reliable, NglSync? sync = null)
        => new(reliable ? KindReliable : KindUnreliable, gmBody, sync);

    public static bool TryParse(ReadOnlySpan<byte> data, out NetGameLinkFrame frame)
    {
        frame = null!;
        if (data.Length < 1) return false;
        var rawKind = data[^1];
        var body = data[..^1];
        NglSync? sync = null;
        if ((rawKind & SyncFlag) != 0)
        {
            if (body.Length < NglSync.Size) return false;
            var s = body[^NglSync.Size..];
            sync = new NglSync(
                BinaryPrimitives.ReadUInt32BigEndian(s),
                BinaryPrimitives.ReadUInt32BigEndian(s[4..]),
                BinaryPrimitives.ReadUInt16BigEndian(s[8..]));
            body = body[..^NglSync.Size];
        }
        frame = new NetGameLinkFrame((byte)(rawKind & ~SyncFlag), body.ToArray(), sync);
        return true;
    }

    public static NetGameLinkFrame Parse(ReadOnlySpan<byte> data)
        => TryParse(data, out var frame) ? frame : throw new GmFormatException($"Paquet NetGameLink invalide ({data.Length} octets).");

    public byte[] Encode()
    {
        var output = new byte[EncodedLength];
        Body.CopyTo(output, 0);
        var pos = Body.Length;
        if (Sync is { } s)
        {
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(pos), s.Echo);
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(pos + 4), s.Now);
            BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(pos + 8), s.Latency);
            pos += NglSync.Size;
        }
        output[pos] = (byte)(Kind | (Sync is null ? 0 : SyncFlag));
        return output;
    }

    public override string ToString()
        => $"NGL kind={Kind}{(Sync is { } s ? $"+sync(echo={s.Echo:x8} now={s.Now:x8} lat={s.Latency})" : "")} corps={Body.Length}o";
}

public readonly record struct CommUdpSubPacket(uint Seq, byte[] Data);

public static class CommUdpMultiPacket
{
    public const int HeaderSize = 8;
    public const uint FirstUnreliableSeq = 0x80;
    public const uint FirstReliableSeq = 0x100;
    public const uint MultiThreshold = 0x10000000;

    public static bool IsControl(uint seq) => seq < FirstUnreliableSeq;

    public static bool TryReadHeader(ReadOnlySpan<byte> payload, out uint seq, out uint ack)
    {
        seq = ack = 0;
        if (payload.Length < HeaderSize) return false;
        seq = BinaryPrimitives.ReadUInt32BigEndian(payload);
        ack = BinaryPrimitives.ReadUInt32BigEndian(payload[4..]);
        return true;
    }

    public static bool TrySplit(uint seq, ReadOnlySpan<byte> body, out List<CommUdpSubPacket> packets)
    {
        packets = new List<CommUdpSubPacket>();
        if (seq <= MultiThreshold)
        {
            packets.Add(new CommUdpSubPacket(seq, body.ToArray()));
            return true;
        }

        var count = (int)(seq >> 28);
        var current = (seq & 0x0FFFFFFF) - (uint)count;
        var end = body.Length;
        for (var remaining = count; remaining >= 0; remaining--)
        {
            int length;
            if (remaining > 0)
            {
                if (end < 1) return false;
                end--;
                length = body[end];
                if (length > end) return false;
            }
            else
            {
                length = end;
            }
            end -= length;
            packets.Add(new CommUdpSubPacket(current++, body.Slice(end, length).ToArray()));
        }
        return end == 0;
    }

    public static (uint Seq, byte[] Body) Join(IReadOnlyList<CommUdpSubPacket> oldestFirst)
    {
        if (oldestFirst.Count == 0) throw new ArgumentException("Aucun paquet.", nameof(oldestFirst));
        var count = oldestFirst.Count - 1;
        if (count > 15) throw new ArgumentException("15 copies empilées au plus.", nameof(oldestFirst));
        var head = oldestFirst[^1];
        if (count == 0) return (head.Seq, head.Data);

        var output = new List<byte>(head.Data);
        for (var i = count - 1; i >= 0; i--)
        {
            var copy = oldestFirst[i];
            if (copy.Data.Length > 0xFF) throw new ArgumentException("Copie empilée de plus de 255 octets.", nameof(oldestFirst));
            if (copy.Seq != head.Seq - (uint)(count - i)) throw new ArgumentException("Séquences non consécutives.", nameof(oldestFirst));
            output.AddRange(copy.Data);
            output.Add((byte)copy.Data.Length);
        }
        return (((uint)count << 28) | (head.Seq & 0x0FFFFFFF), output.ToArray());
    }

    public static byte[] Build(uint seq, uint ack, ReadOnlySpan<byte> body)
    {
        var output = new byte[HeaderSize + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(output, seq);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(4), ack);
        body.CopyTo(output.AsSpan(HeaderSize));
        return output;
    }
}
