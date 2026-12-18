using System.Buffers.Binary;
using System.Text;

namespace GeckoEmulator.Protocol;

public sealed class PacketStream
{
    private const int ReadBufferSize = 8192;
    private const int MultiPacketSendThreshold = 8064;
    private const int MultiPacketChunkSize = 6000;

    private readonly Stream _stream;
    private readonly string _scope;
    private readonly byte[] _readBuffer = new byte[ReadBufferSize];
    private readonly MemoryStream _multiBuffer = new(ReadBufferSize);

    public PacketStream(Stream stream, string scope, string remoteAddress = "")
    {
        _stream = stream;
        _scope = scope;
        RemoteAddress = remoteAddress;
    }

    public bool CanWrite => _stream.CanWrite;

    public string RemoteAddress { get; }

    public async IAsyncEnumerable<Packet> ReceiveAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var buffered = 0;

        uint? currentMultiId = null;
        uint requestedMultiSize = 0;
        long bufferedMultiSize = 0;

        while (!ct.IsCancellationRequested && _stream.CanRead)
        {
            int read;
            try
            {
                read = await _stream.ReadAtLeastAsync(
                    _readBuffer.AsMemory(buffered), 1, throwOnEndOfStream: true, ct);
            }
            catch (Exception e) when (e is EndOfStreamException or OperationCanceledException or IOException or ObjectDisposedException)
            {
                break;
            }

            if (read == 0) continue;
            buffered += read;

            var processed = 0;
            while (buffered - processed >= Packet.HeaderSize && !ct.IsCancellationRequested)
            {
                var length = (int)BinaryPrimitives.ReadUInt32BigEndian(
                    _readBuffer.AsSpan(processed + 8));

                if (length <= Packet.HeaderSize || length > _readBuffer.Length)
                {
                    Log.Error(_scope, $"Longueur de paquet aberrante ({length}), fermeture.");
                    yield break;
                }

                if (buffered - processed < length) break;

                var packet = Packet.Parse(_readBuffer.AsSpan(processed, length));
                processed += length;

                if (packet.TransmissionType is TransmissionType.MultiPacketRequest
                    or TransmissionType.MultiPacketResponse)
                {
                    var encoded = packet["data"].Replace("%3d", "=");
                    var partBytes = Convert.FromBase64String(encoded);
                    var size = uint.Parse(packet["size"]);

                    if (currentMultiId != packet.Id)
                    {
                        currentMultiId = packet.Id;
                        requestedMultiSize = size;
                        _multiBuffer.SetLength(0);
                        bufferedMultiSize = 0;
                    }

                    await _multiBuffer.WriteAsync(partBytes, ct);
                    bufferedMultiSize += encoded.Length;

                    if (bufferedMultiSize >= requestedMultiSize)
                    {
                        currentMultiId = null;
                        var combined = Packet.Parse(BuildFakeFrame(packet, _multiBuffer.ToArray()));
                        Log.Trace(_scope, Log.FormatPacket("<=(multi)", combined));
                        yield return combined;
                    }
                    continue;
                }

                Log.Trace(_scope, Log.FormatPacket("<=", packet));
                yield return packet;
            }

            if (processed > 0)
            {
                _readBuffer.AsSpan(processed, buffered - processed).CopyTo(_readBuffer);
                buffered -= processed;
            }
        }
    }

    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public async Task<bool> SendAsync(Packet packet)
    {
        await _writeLock.WaitAsync();
        try { return SendCore(packet); }
        finally { _writeLock.Release(); }
    }

    private bool SendCore(Packet packet)
    {
        if (!_stream.CanWrite) return false;

        Log.Trace(_scope, Log.FormatPacket("=>", packet));
        var buffer = packet.Serialize();

        if (buffer.Length > MultiPacketSendThreshold)
            return SendMulti(packet, buffer);

        try
        {
            _stream.Write(buffer);
            _stream.Flush();
            return true;
        }
        catch (Exception e)
        {
            Log.Debug(_scope, $"Échec d'écriture: {e.Message}");
            return false;
        }
    }

    private bool SendMulti(Packet original, byte[] fullBuffer)
    {
        var dataPortion = fullBuffer[Packet.HeaderSize..];

        var base64Chunks = new List<string>();
        uint totalBase64 = 0;
        for (var i = 0; i < dataPortion.Length; i += MultiPacketChunkSize)
        {
            var len = Math.Min(MultiPacketChunkSize, dataPortion.Length - i);
            var chunk = Convert.ToBase64String(dataPortion, i, len).Replace("=", "%3d");
            base64Chunks.Add(chunk);
            totalBase64 += (uint)chunk.Length;
        }

        foreach (var chunk in base64Chunks)
        {
            var part = new Packet(original.Type, TransmissionType.MultiPacketResponse, original.Id, new()
            {
                ["data"] = chunk,
                ["size"] = totalBase64.ToString(),
                ["decodedSize"] = dataPortion.Length.ToString(),
            });

            try
            {
                var bytes = part.Serialize();
                _stream.Write(bytes);
                _stream.Flush();
            }
            catch (Exception e)
            {
                Log.Debug(_scope, $"Échec d'écriture (multi): {e.Message}");
                return false;
            }
        }
        return true;
    }

    private static byte[] BuildFakeFrame(Packet template, byte[] payload)
    {
        var frame = new byte[Packet.HeaderSize + payload.Length];
        Encoding.ASCII.GetBytes(template.Type.PadRight(4).AsSpan(0, 4), frame.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4, 4),
            (TransmissionType.SinglePacketRequest) | (template.Id & 0x00ffffff));
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(8, 4), (uint)frame.Length);
        payload.CopyTo(frame.AsSpan(Packet.HeaderSize));
        return frame;
    }
}
