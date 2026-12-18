namespace GeckoEmulator.P2P;

public sealed class Rc4Stream
{
    private readonly byte[] _key;
    private readonly byte[] _s = new byte[256];
    private int _i, _j;

    public long Position { get; private set; }

    public Rc4Stream(byte[] key)
    {
        if (key.Length == 0) throw new ArgumentException("Clé RC4 vide.", nameof(key));
        _key = key;
        Reset();
    }

    private Rc4Stream(Rc4Stream other)
    {
        _key = other._key;
        Array.Copy(other._s, _s, 256);
        _i = other._i;
        _j = other._j;
        Position = other.Position;
    }

    public Rc4Stream Clone() => new(this);

    private void Reset()
    {
        for (var k = 0; k < 256; k++) _s[k] = (byte)k;
        var j = 0;
        for (var k = 0; k < 256; k++)
        {
            j = (j + _s[k] + _key[k % _key.Length]) & 0xFF;
            (_s[k], _s[j]) = (_s[j], _s[k]);
        }
        _i = _j = 0;
        Position = 0;
    }

    private byte Next()
    {
        _i = (_i + 1) & 0xFF;
        _j = (_j + _s[_i]) & 0xFF;
        (_s[_i], _s[_j]) = (_s[_j], _s[_i]);
        Position++;
        return _s[(_s[_i] + _s[_j]) & 0xFF];
    }

    public void SeekTo(long position)
    {
        if (position < Position) Reset();
        while (Position < position) Next();
    }

    public void Apply(Span<byte> data)
    {
        for (var k = 0; k < data.Length; k++) data[k] ^= Next();
    }
}
