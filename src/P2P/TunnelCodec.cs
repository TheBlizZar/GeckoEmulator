using System.Buffers.Binary;
using System.Text;

namespace GeckoEmulator.P2P;

public sealed record TunnelSubpacket(int PortIndex, byte[] Payload);

public static class TunnelCodec
{
    public const int ControlPortIndex = 7;
    public const int GamePortIndex = 1;

    public static bool IsEncrypted(int portIndex) => portIndex is 1 or 2 or ControlPortIndex;

    private static bool IsKnownPort(int portIndex) => portIndex is >= 0 and <= 3 or ControlPortIndex;

    public static byte[] KeyFromEkey(string ekey) => Encoding.ASCII.GetBytes(ekey.Length > 16 ? ekey[..16] : ekey);

    public static uint ClientId(ulong uid)
    {
        var h = 0;
        foreach (var c in uid.ToString())
            h = (h << 5) ^ (h >> 27) ^ c;
        return unchecked((uint)h);
    }

    public static int KeystreamWords(int encryptedLength) => (encryptedLength + 3) / 4;

    public static bool TryDecode(ReadOnlySpan<byte> datagram, Rc4Stream rc4, out ushort n, out List<TunnelSubpacket> subpackets)
    {
        subpackets = new List<TunnelSubpacket>();
        n = 0;
        if (datagram.Length < 4) return false;

        n = BinaryPrimitives.ReadUInt16BigEndian(datagram);
        var rest = datagram[2..];

        var stream = rc4.Clone();
        stream.SeekTo(4L * n);
        var decrypted = rest.ToArray();
        stream.Apply(decrypted);

        for (var k = 1; k <= 16 && 2 * k <= decrypted.Length; k++)
        {
            var headers = new (int Port, int Length)[k];
            var valid = true;
            var total = 2 * k;
            var encryptedTotal = 2 * k;
            for (var i = 0; i < k; i++)
            {
                var sh = BinaryPrimitives.ReadUInt16BigEndian(decrypted.AsSpan(2 * i));
                headers[i] = (sh & 0xF, sh >> 4);
                if (!IsKnownPort(headers[i].Port)) { valid = false; break; }
                total += headers[i].Length;
                if (IsEncrypted(headers[i].Port)) encryptedTotal += headers[i].Length;
            }
            if (!valid || total != rest.Length) continue;

            var encryptedPos = 2 * k;
            var clearPos = encryptedTotal;
            foreach (var (port, length) in headers)
            {
                if (IsEncrypted(port))
                {
                    subpackets.Add(new TunnelSubpacket(port, decrypted.AsSpan(encryptedPos, length).ToArray()));
                    encryptedPos += length;
                }
                else
                {
                    subpackets.Add(new TunnelSubpacket(port, rest.Slice(clearPos, length).ToArray()));
                    clearPos += length;
                }
            }
            return true;
        }

        subpackets.Clear();
        return false;
    }

    public static byte[] Encode(ushort n, IReadOnlyList<TunnelSubpacket> subpackets, Rc4Stream rc4, out int encryptedLength)
    {
        var encrypted = new List<byte>();
        var clear = new List<byte>();
        Span<byte> header = stackalloc byte[2];
        foreach (var sub in subpackets)
        {
            if (sub.Payload.Length > 0xFFF) throw new ArgumentException("Sous-paquet trop long (12 bits max).");
            BinaryPrimitives.WriteUInt16BigEndian(header, (ushort)((sub.Payload.Length << 4) | sub.PortIndex));
            encrypted.AddRange(header.ToArray());
        }
        foreach (var sub in subpackets)
        {
            if (IsEncrypted(sub.PortIndex)) encrypted.AddRange(sub.Payload);
            else clear.AddRange(sub.Payload);
        }

        var encryptedBytes = encrypted.ToArray();
        rc4.SeekTo(4L * n);
        rc4.Apply(encryptedBytes);
        encryptedLength = encryptedBytes.Length;

        var datagram = new byte[2 + encryptedBytes.Length + clear.Count];
        BinaryPrimitives.WriteUInt16BigEndian(datagram, n);
        encryptedBytes.CopyTo(datagram, 2);
        clear.CopyTo(datagram, 2 + encryptedBytes.Length);
        return datagram;
    }

    public static TunnelSubpacket Control(uint clientId, bool ack)
    {
        var payload = new byte[6];
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(1), clientId);
        payload[5] = ack ? (byte)1 : (byte)0;
        return new TunnelSubpacket(ControlPortIndex, payload);
    }

    public static bool TryReadControl(TunnelSubpacket sub, out uint clientId, out bool ack)
    {
        clientId = 0;
        ack = false;
        if (sub.PortIndex != ControlPortIndex || sub.Payload.Length < 6) return false;
        clientId = BinaryPrimitives.ReadUInt32BigEndian(sub.Payload.AsSpan(1));
        ack = sub.Payload[5] != 0;
        return true;
    }
}
