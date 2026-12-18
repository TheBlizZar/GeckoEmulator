using System.Buffers.Binary;
using System.Text;

namespace GeckoEmulator.Protocol;

public static class TransmissionType
{
    public const uint Ping = 0x00000000;
    public const uint SinglePacketResponse = 0x80000000;
    public const uint MultiPacketResponse = 0xb0000000;
    public const uint SinglePacketRequest = 0xc0000000;
    public const uint MultiPacketRequest = 0xf0000000;
}

public static class TheaterTransmissionType
{
    public const uint Request = 0x40000000;
    public const uint OkResponse = 0x00000000;
}

public sealed class Packet
{
    public const int HeaderSize = 12;

    public string Type { get; init; } = "";
    public uint Id { get; init; }
    public uint TransmissionType { get; init; }
    public Dictionary<string, string> Data { get; init; } = new();

    public string Txn => Data.GetValueOrDefault("TXN") ?? "";

    public string this[string key] => Data.GetValueOrDefault(key) ?? "";

    public Packet() { }

    public Packet(string type, uint transmissionType, uint id, Dictionary<string, string>? data = null)
    {
        Type = type;
        TransmissionType = transmissionType;
        Id = id;
        Data = data ?? new();
    }

    public static Packet Parse(ReadOnlySpan<byte> buffer)
    {
        var type = Encoding.ASCII.GetString(buffer[..4]);
        var idAndType = BinaryPrimitives.ReadUInt32BigEndian(buffer[4..8]);
        var length = (int)BinaryPrimitives.ReadUInt32BigEndian(buffer[8..12]);

        var transmissionType = idAndType & 0xff000000;
        var id = idAndType & 0x00ffffff;

        var payload = buffer[HeaderSize..length];
        return new Packet
        {
            Type = type,
            Id = id,
            TransmissionType = transmissionType,
            Data = ParsePayload(payload),
        };
    }

    public byte[] Serialize()
    {
        var payload = BuildPayload(Data);
        var payloadBytes = Encoding.ASCII.GetBytes(payload);

        var buffer = new byte[HeaderSize + payloadBytes.Length];
        Encoding.ASCII.GetBytes(Type.PadRight(4).AsSpan(0, 4), buffer.AsSpan(0, 4));

        var maskedType = TransmissionType & 0xff000000;
        var maskedId = Id & 0x00ffffff;
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(4, 4), maskedType | maskedId);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(8, 4), (uint)buffer.Length);

        payloadBytes.CopyTo(buffer.AsSpan(HeaderSize));
        return buffer;
    }

    private static Dictionary<string, string> ParsePayload(ReadOnlySpan<byte> data)
    {
        var text = Encoding.ASCII.GetString(data);
        var dict = new Dictionary<string, string>();

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Replace("\0", string.Empty);
            if (string.IsNullOrWhiteSpace(line)) continue;

            var eq = line.IndexOf('=');
            string key, value;
            if (eq < 0) { key = line.Trim(); value = string.Empty; }
            else
            {
                key = line[..eq].Trim();
                value = line[(eq + 1)..].Trim().Replace("\\", string.Empty);
                if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                    value = value[1..^1];
            }
            dict.TryAdd(key, value);
        }
        return dict;
    }

    private static string BuildPayload(Dictionary<string, string> data)
    {
        var sb = new StringBuilder();
        foreach (var kv in data)
        {
            sb.Append(kv.Key).Append('=');
            if (kv.Value.Contains(' '))
                sb.Append('"').Append(kv.Value).Append('"');
            else
                sb.Append(kv.Value);
            sb.Append('\n');
        }
        if (sb.Length > 0) sb.Remove(sb.Length - 1, 1);
        sb.Append('\0');
        return sb.ToString();
    }
}
