using System.Buffers.Binary;
using System.Text;

namespace GeckoEmulator.P2P;

public sealed class GmFormatException(string message) : Exception(message);

public sealed class GmWriter
{
    private byte[] _buffer;

    public GmWriter(int capacity = 256) => _buffer = new byte[Math.Max(16, capacity)];

    public int Length { get; private set; }

    public byte[] ToArray() => _buffer.AsSpan(0, Length).ToArray();

    private Span<byte> Grow(int count)
    {
        if (Length + count > _buffer.Length)
            Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, Length + count));
        var span = _buffer.AsSpan(Length, count);
        Length += count;
        return span;
    }

    public GmWriter U8(byte value) { Grow(1)[0] = value; return this; }
    public GmWriter I8(sbyte value) { Grow(1)[0] = (byte)(value + 0x80); return this; }
    public GmWriter Bool(bool value) => U8(value ? (byte)1 : (byte)0);
    public GmWriter U16(ushort value) { BinaryPrimitives.WriteUInt16BigEndian(Grow(2), value); return this; }
    public GmWriter I16(short value) { BinaryPrimitives.WriteUInt16BigEndian(Grow(2), (ushort)(value + 0x8000)); return this; }
    public GmWriter U32(uint value) { BinaryPrimitives.WriteUInt32BigEndian(Grow(4), value); return this; }
    public GmWriter I32(int value) { BinaryPrimitives.WriteUInt32BigEndian(Grow(4), unchecked((uint)value + 0x80000000u)); return this; }
    public GmWriter U64(ulong value) { BinaryPrimitives.WriteUInt64BigEndian(Grow(8), value); return this; }
    public GmWriter I64(long value) { BinaryPrimitives.WriteUInt64BigEndian(Grow(8), unchecked((ulong)value + 0x8000000000000000ul)); return this; }

    public GmWriter Bytes(ReadOnlySpan<byte> data) { data.CopyTo(Grow(data.Length)); return this; }

    public GmWriter String(string value)
    {
        var bytes = Encoding.Latin1.GetBytes(value);
        I32(bytes.Length);
        return Bytes(bytes);
    }

    public GmWriter Blob(ReadOnlySpan<byte> data)
    {
        I32(data.Length);
        return Bytes(data);
    }
}

public ref struct GmReader
{
    private readonly ReadOnlySpan<byte> _data;

    public GmReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        Position = 0;
    }

    public int Position { get; private set; }
    public int Remaining => _data.Length - Position;
    public bool AtEnd => Position >= _data.Length;

    private ReadOnlySpan<byte> Take(int count)
    {
        if (count < 0 || Remaining < count)
            throw new GmFormatException($"Message tronqué : {count} octet(s) attendu(s) à la position {Position}, {Remaining} restant(s).");
        var span = _data.Slice(Position, count);
        Position += count;
        return span;
    }

    public byte U8() => Take(1)[0];
    public sbyte I8() => (sbyte)(Take(1)[0] - 0x80);

    public bool Bool()
    {
        var b = U8();
        return b switch
        {
            0 => false,
            1 => true,
            _ => throw new GmFormatException($"Booléen invalide 0x{b:x2} à la position {Position - 1}."),
        };
    }

    public ushort U16() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
    public short I16() => (short)(BinaryPrimitives.ReadUInt16BigEndian(Take(2)) - 0x8000);
    public uint U32() => BinaryPrimitives.ReadUInt32BigEndian(Take(4));
    public int I32() => unchecked((int)(BinaryPrimitives.ReadUInt32BigEndian(Take(4)) - 0x80000000u));
    public ulong U64() => BinaryPrimitives.ReadUInt64BigEndian(Take(8));
    public long I64() => unchecked((long)(BinaryPrimitives.ReadUInt64BigEndian(Take(8)) - 0x8000000000000000ul));

    public byte[] Bytes(int count) => Take(count).ToArray();

    public byte[] Rest() => Take(Remaining).ToArray();

    public string String()
    {
        var length = I32();
        if (length < 0) throw new GmFormatException($"Longueur de chaîne négative ({length}) à la position {Position - 4}.");
        return Encoding.Latin1.GetString(Take(length));
    }

    public byte[] Blob()
    {
        var length = I32();
        if (length < 0) throw new GmFormatException($"Longueur de bloc négative ({length}) à la position {Position - 4}.");
        return Take(length).ToArray();
    }

    public void ExpectEnd(string what)
    {
        if (!AtEnd) throw new GmFormatException($"{what} : {Remaining} octet(s) en trop à la position {Position}.");
    }
}
