using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;

namespace GeckoEmulator.Tls;

public sealed class Rc4TlsCrypto : BcTlsCrypto
{
    public Rc4TlsCrypto() : base(new SecureRandom()) { }

    public override TlsCipher CreateCipher(TlsCryptoParameters cryptoParams, int encryptionAlgorithm, int macAlgorithm)
    {
        return encryptionAlgorithm switch
        {
            EncryptionAlgorithm.RC4_128 => CreateRc4(cryptoParams, 16, macAlgorithm),
            EncryptionAlgorithm.RC4_40 => CreateRc4(cryptoParams, 5, macAlgorithm),
            _ => base.CreateCipher(cryptoParams, encryptionAlgorithm, macAlgorithm),
        };
    }

    public override bool HasEncryptionAlgorithm(int encryptionAlgorithm)
    {
        return encryptionAlgorithm switch
        {
            EncryptionAlgorithm.RC4_128 or EncryptionAlgorithm.RC4_40 => true,
            _ => base.HasEncryptionAlgorithm(encryptionAlgorithm),
        };
    }

    private Rc4TlsCipher CreateRc4(TlsCryptoParameters cryptoParams, int cipherKeySize, int macAlgorithm)
        => new(cryptoParams, cipherKeySize,
               CreateMac(cryptoParams, macAlgorithm),
               CreateMac(cryptoParams, macAlgorithm));
}
