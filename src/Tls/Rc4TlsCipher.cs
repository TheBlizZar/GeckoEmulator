using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl;

namespace GeckoEmulator.Tls;

public sealed class Rc4TlsCipher : TlsCipher
{
    private readonly TlsSuiteHmac _readMac, _writeMac;
    private readonly RC4Engine _encryptCipher;
    private readonly RC4Engine _decryptCipher;

    public Rc4TlsCipher(TlsCryptoParameters cryptoParams, int cipherKeySize, TlsHmac clientMac, TlsHmac serverMac)
    {
        if (cipherKeySize < 1 || cipherKeySize > 256)
            throw new TlsFatalAlert(AlertDescription.internal_error);

        _encryptCipher = new RC4Engine();
        _decryptCipher = new RC4Engine();

        RC4Engine clientCipher, serverCipher;
        if (cryptoParams.IsServer)
        {
            clientCipher = _decryptCipher;
            serverCipher = _encryptCipher;
        }
        else
        {
            clientCipher = _encryptCipher;
            serverCipher = _decryptCipher;
        }

        var keyBlockSize = (2 * cipherKeySize) + clientMac.MacLength + serverMac.MacLength;
        Span<byte> keyBlock = keyBlockSize <= 512 ? stackalloc byte[keyBlockSize] : new byte[keyBlockSize];
        TlsImplUtilities.CalculateKeyBlock(cryptoParams, keyBlock);

        clientMac.SetKey(keyBlock[..clientMac.MacLength]); keyBlock = keyBlock[clientMac.MacLength..];
        serverMac.SetKey(keyBlock[..serverMac.MacLength]); keyBlock = keyBlock[serverMac.MacLength..];
        clientCipher.Init(true, new KeyParameter(keyBlock[..cipherKeySize])); keyBlock = keyBlock[cipherKeySize..];
        serverCipher.Init(false, new KeyParameter(keyBlock[..cipherKeySize])); keyBlock = keyBlock[cipherKeySize..];

        if (!keyBlock.IsEmpty)
            throw new TlsFatalAlert(AlertDescription.internal_error);

        if (cryptoParams.IsServer)
        {
            _writeMac = new TlsSuiteHmac(cryptoParams, serverMac);
            _readMac = new TlsSuiteHmac(cryptoParams, clientMac);
        }
        else
        {
            _writeMac = new TlsSuiteHmac(cryptoParams, clientMac);
            _readMac = new TlsSuiteHmac(cryptoParams, serverMac);
        }
    }

    public int GetCiphertextDecodeLimit(int plaintextLimit) => plaintextLimit + _readMac.Size;

    public int GetCiphertextEncodeLimit(int plaintextLength, int plaintextLimit) => plaintextLength + _writeMac.Size;

    public int GetPlaintextLimit(int ciphertextLimit) => ciphertextLimit - _writeMac.Size;

    public TlsEncodeResult EncodePlaintext(long seqNo, short contentType, ProtocolVersion recordVersion,
        int headerAllocation, byte[] plaintext, int offset, int len)
        => throw new NotImplementedException();

    public TlsEncodeResult EncodePlaintext(long seqNo, short contentType, ProtocolVersion recordVersion,
        int headerAllocation, ReadOnlySpan<byte> plaintext)
    {
        var mac = _writeMac.CalculateMac(seqNo, contentType, plaintext);
        var ciphertext = new byte[headerAllocation + plaintext.Length + mac.Length];
        var encrypted = ciphertext.AsSpan(headerAllocation);
        _encryptCipher.ProcessBytes(plaintext, encrypted);
        _encryptCipher.ProcessBytes(mac, encrypted[plaintext.Length..]);
        return new TlsEncodeResult(ciphertext, 0, ciphertext.Length, contentType);
    }

    public TlsDecodeResult DecodeCiphertext(long seqNo, short recordType, ProtocolVersion recordVersion,
        byte[] ciphertext, int offset, int len)
    {
        var macSize = _readMac.Size;
        if (len < macSize)
            throw new TlsFatalAlert(AlertDescription.decode_error);

        var macInputLen = len - macSize;
        var plaintext = new byte[len];
        _decryptCipher.ProcessBytes(ciphertext.AsSpan(offset, len), plaintext);

        var expectedMac = _readMac.CalculateMac(seqNo, recordType, plaintext.AsSpan(0, macInputLen));
        var badMac = !TlsUtilities.ConstantTimeAreEqual(macSize, expectedMac, 0, plaintext, macInputLen);
        if (badMac)
            throw new TlsFatalAlert(AlertDescription.bad_record_mac);

        return new TlsDecodeResult(plaintext, 0, macInputLen, recordType);
    }

    public void RekeyDecoder() => throw new NotImplementedException();
    public void RekeyEncoder() => throw new NotImplementedException();
    public bool UsesOpaqueRecordType => false;
}
