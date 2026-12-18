using System.Buffers.Binary;

namespace GeckoEmulator.P2P;

public enum TunnelDecodeResult
{
    Ok,
    Stale,
    Invalid,
}

public sealed class TunnelCipherState
{
    private readonly byte[] _key;
    private Rc4Stream _rc4;

    public TunnelCipherState(byte[] key)
    {
        _key = key;
        _rc4 = new Rc4Stream(key);
    }

    public long Word { get; private set; }

    public ushort N => unchecked((ushort)Word);

    public void Reset()
    {
        _rc4 = new Rc4Stream(_key);
        Word = 0;
    }

    public byte[] Encode(IReadOnlyList<TunnelSubpacket> subpackets, out int encryptedLength)
    {
        var headersLength = 2 * subpackets.Count;
        var encryptedPayload = 0;
        var clearPayload = 0;
        foreach (var sub in subpackets)
        {
            if (sub.Payload.Length > 0xFFF) throw new ArgumentException("Sous-paquet trop long (12 bits max).");
            if (TunnelCodec.IsEncrypted(sub.PortIndex)) encryptedPayload += sub.Payload.Length;
            else clearPayload += sub.Payload.Length;
        }

        encryptedLength = headersLength + encryptedPayload;
        var datagram = new byte[2 + encryptedLength + clearPayload];
        BinaryPrimitives.WriteUInt16BigEndian(datagram, N);

        var header = 2;
        var encryptedPos = 2 + headersLength;
        var clearPos = 2 + encryptedLength;
        foreach (var sub in subpackets)
        {
            BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(header), (ushort)((sub.Payload.Length << 4) | (sub.PortIndex & 0xF)));
            header += 2;
            if (TunnelCodec.IsEncrypted(sub.PortIndex))
            {
                sub.Payload.CopyTo(datagram, encryptedPos);
                encryptedPos += sub.Payload.Length;
            }
            else
            {
                sub.Payload.CopyTo(datagram, clearPos);
                clearPos += sub.Payload.Length;
            }
        }

        _rc4.SeekTo(4 * Word);
        _rc4.Apply(datagram.AsSpan(2, encryptedLength));
        Word += TunnelCodec.KeystreamWords(encryptedLength);
        _rc4.SeekTo(4 * Word);
        return datagram;
    }

    public TunnelDecodeResult TryDecode(ReadOnlySpan<byte> datagram, out List<TunnelSubpacket> subpackets, out ushort n)
    {
        subpackets = new List<TunnelSubpacket>();
        n = 0;
        if (datagram.Length < 4) return TunnelDecodeResult.Invalid;

        n = BinaryPrimitives.ReadUInt16BigEndian(datagram);
        var delta = unchecked((ushort)(n - N));
        if ((short)delta < 0) return TunnelDecodeResult.Stale;

        var stream = _rc4.Clone();
        stream.SeekTo(4 * (Word + delta));
        if (!TryParse(datagram, stream, subpackets, out var encryptedLength)) return TunnelDecodeResult.Invalid;

        Word += delta + TunnelCodec.KeystreamWords(encryptedLength);
        stream.SeekTo(4 * Word);
        _rc4 = stream;
        return TunnelDecodeResult.Ok;
    }

    public static bool TryDecodeFresh(ReadOnlySpan<byte> datagram, byte[] key, out List<TunnelSubpacket> subpackets,
        out ushort n, out long wordAfter)
    {
        subpackets = new List<TunnelSubpacket>();
        n = 0;
        wordAfter = 0;
        if (datagram.Length < 4) return false;
        n = BinaryPrimitives.ReadUInt16BigEndian(datagram);
        var stream = new Rc4Stream(key);
        stream.SeekTo(4L * n);
        if (!TryParse(datagram, stream, subpackets, out var encryptedLength)) return false;
        wordAfter = n + TunnelCodec.KeystreamWords(encryptedLength);
        return true;
    }

    public void ResyncTo(long word)
    {
        _rc4 = new Rc4Stream(_key);
        Word = word;
        _rc4.SeekTo(4 * word);
    }

    private static bool TryParse(ReadOnlySpan<byte> datagram, Rc4Stream stream, List<TunnelSubpacket> subpackets, out int encryptedLength)
    {
        encryptedLength = 0;
        subpackets.Clear();
        var rest = datagram[2..].ToArray();
        var headers = new List<(int Port, int Length)>();

        var pos = 0;
        var total = 0;
        while (total < rest.Length)
        {
            if (pos + 2 > rest.Length) return false;
            stream.Apply(rest.AsSpan(pos, 2));
            var sh = BinaryPrimitives.ReadUInt16BigEndian(rest.AsSpan(pos));
            headers.Add((sh & 0xF, sh >> 4));
            pos += 2;
            total += 2 + (sh >> 4);
        }
        if (total != rest.Length) return false;

        var encryptedPayload = 0;
        foreach (var (port, length) in headers)
            if (TunnelCodec.IsEncrypted(port)) encryptedPayload += length;
        stream.Apply(rest.AsSpan(pos, encryptedPayload));
        encryptedLength = pos + encryptedPayload;

        var encryptedPos = pos;
        var clearPos = pos + encryptedPayload;
        foreach (var (port, length) in headers)
        {
            if (TunnelCodec.IsEncrypted(port))
            {
                subpackets.Add(new TunnelSubpacket(port, rest.AsSpan(encryptedPos, length).ToArray()));
                encryptedPos += length;
            }
            else
            {
                subpackets.Add(new TunnelSubpacket(port, rest.AsSpan(clearPos, length).ToArray()));
                clearPos += length;
            }
        }
        return true;
    }
}

public sealed class CommUdpTunnelStats
{
    public long DatagramsIn { get; internal set; }
    public long DatagramsOut { get; internal set; }
    public long BytesIn { get; internal set; }
    public long BytesOut { get; internal set; }
    public long Stale { get; internal set; }
    public long Invalid { get; internal set; }
    public long Resyncs { get; internal set; }
    public long ControlIn { get; internal set; }
    public long ControlOut { get; internal set; }
    public long ControlMismatch { get; internal set; }

    public override string ToString() =>
        $"datagrammes in {DatagramsIn} ({BytesIn} o), out {DatagramsOut} ({BytesOut} o) ; en retard {Stale}, " +
        $"invalides {Invalid}, resynchros {Resyncs} ; contrôle in {ControlIn}/out {ControlOut} (clientId faux {ControlMismatch})";
}

public sealed class CommUdpTunnel
{
    public const int MaxDatagram = 0x4F0;

    public const int MaxSubpacketLength = 0x4EB;

    public const int MaxDataSubpackets = 8;

    private const int ControlSize = 2 + 6;

    private readonly byte[] _key;
    private readonly TunnelCipherState _tx, _rx;
    private readonly Action<byte[]> _sendDatagram;
    private readonly List<TunnelSubpacket> _pending = new();
    private int _pendingBytes;

    public CommUdpTunnel(string ekey, uint localClientId, Action<byte[]> sendDatagram, uint? expectedRemoteClientId = null)
    {
        _key = TunnelCodec.KeyFromEkey(ekey);
        _tx = new TunnelCipherState(_key);
        _rx = new TunnelCipherState(_key);
        _sendDatagram = sendDatagram ?? throw new ArgumentNullException(nameof(sendDatagram));
        LocalClientId = localClientId;
        ExpectedRemoteClientId = expectedRemoteClientId;
    }

    public uint LocalClientId { get; }

    public uint? ExpectedRemoteClientId { get; }

    public uint? RemoteClientId { get; private set; }

    public bool SendingControl { get; private set; } = true;

    public bool RemoteSeen { get; private set; }

    public bool AllowResync { get; set; } = true;

    public Action? Restarted { get; set; }

    public CommUdpTunnelStats Stats { get; } = new();

    public long SendWord => _tx.Word;
    public long ReceiveWord => _rx.Word;
    public ushort NextSendN => _tx.N;
    public int PendingSubpackets => _pending.Count;

    public bool TryReceive(ReadOnlySpan<byte> datagram, out List<TunnelSubpacket> subpackets)
    {
        var result = _rx.TryDecode(datagram, out subpackets, out _);
        if (result != TunnelDecodeResult.Ok)
        {
            if (result == TunnelDecodeResult.Invalid && AllowResync && TryResync(datagram, out subpackets))
            {
            }
            else
            {
                if (result == TunnelDecodeResult.Stale) Stats.Stale++;
                else Stats.Invalid++;
                return false;
            }
        }

        Stats.DatagramsIn++;
        Stats.BytesIn += datagram.Length;
        RemoteSeen = true;

        var sawControl = false;
        foreach (var sub in subpackets)
        {
            if (!TunnelCodec.TryReadControl(sub, out var clientId, out var ack)) continue;
            sawControl = true;
            Stats.ControlIn++;
            RemoteClientId = clientId;
            if (ExpectedRemoteClientId is uint expected && clientId != expected)
            {
                Stats.ControlMismatch++;
                Log.Warn("tunnel", $"clientId 0x{clientId:x8} reçu, 0x{expected:x8} attendu");
            }
            if (ack) SendingControl = false;
        }
        if (!sawControl) SendingControl = false;
        return true;
    }

    private bool TryResync(ReadOnlySpan<byte> datagram, out List<TunnelSubpacket> subpackets)
    {
        if (!TunnelCipherState.TryDecodeFresh(datagram, _key, out subpackets, out var n, out var wordAfter))
            return false;

        var controlOk = false;
        foreach (var sub in subpackets)
        {
            if (TunnelCodec.TryReadControl(sub, out var clientId, out _) &&
                (ExpectedRemoteClientId is not uint expected || clientId == expected))
                controlOk = true;
        }
        if (!controlOk) return false;

        _rx.ResyncTo(wordAfter);
        Stats.Resyncs++;
        Log.Info("tunnel", $"Pair 0x{(ExpectedRemoteClientId ?? 0):x8} : tunnel recréé (N={n}), réception resynchronisée");
        Restarted?.Invoke();
        return true;
    }

    public void Reset()
    {
        _tx.Reset();
        _rx.Reset();
        _pending.Clear();
        _pendingBytes = 0;
        SendingControl = true;
        RemoteSeen = false;
        RemoteClientId = null;
    }

    public void EnqueueFrame(byte[] frame) => Enqueue(TunnelCodec.GamePortIndex, frame);

    public void Enqueue(int portIndex, byte[] payload)
    {
        if (portIndex is < 0 or > 15 || portIndex == TunnelCodec.ControlPortIndex)
            throw new ArgumentOutOfRangeException(nameof(portIndex));
        if (payload.Length == 0 || payload.Length > MaxSubpacketLength)
            throw new ArgumentException($"Sous-paquet de {payload.Length} o (1..{MaxSubpacketLength}).", nameof(payload));

        var control = SendingControl ? ControlSize : 0;
        if (_pending.Count >= MaxDataSubpackets || 2 + control + _pendingBytes + 2 + payload.Length > MaxDatagram)
            Flush();
        _pending.Add(new TunnelSubpacket(portIndex, payload));
        _pendingBytes += 2 + payload.Length;
    }

    public void Flush()
    {
        if (_pending.Count == 0) return;

        var subpackets = new List<TunnelSubpacket>(_pending.Count + 1);
        if (SendingControl)
        {
            subpackets.Add(TunnelCodec.Control(LocalClientId, RemoteSeen));
            Stats.ControlOut++;
        }
        foreach (var sub in _pending)
            if (TunnelCodec.IsEncrypted(sub.PortIndex)) subpackets.Add(sub);
        foreach (var sub in _pending)
            if (!TunnelCodec.IsEncrypted(sub.PortIndex)) subpackets.Add(sub);
        _pending.Clear();
        _pendingBytes = 0;

        var datagram = _tx.Encode(subpackets, out _);
        Stats.DatagramsOut++;
        Stats.BytesOut += datagram.Length;
        _sendDatagram(datagram);
    }
}
