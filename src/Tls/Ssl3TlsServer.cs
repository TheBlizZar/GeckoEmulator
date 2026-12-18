using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;

namespace GeckoEmulator.Tls;

public sealed class Ssl3TlsServer : DefaultTlsServer
{
    private readonly Certificate _serverCertificate;
    private readonly AsymmetricKeyParameter _serverPrivateKey;
    private readonly BcTlsCrypto _crypto;

    private static readonly int[] CipherSuites =
    [
        CipherSuite.TLS_RSA_WITH_RC4_128_SHA,
        CipherSuite.TLS_RSA_WITH_RC4_128_MD5,
    ];

    private static readonly ProtocolVersion[] SupportedVersions = [ProtocolVersion.SSLv3];

    public Ssl3TlsServer(BcTlsCrypto crypto, Certificate serverCertificate, AsymmetricKeyParameter serverPrivateKey)
        : base(crypto)
    {
        _crypto = crypto;
        _serverCertificate = serverCertificate;
        _serverPrivateKey = serverPrivateKey;
    }

    public override ProtocolVersion GetServerVersion() => SupportedVersions[0];
    protected override ProtocolVersion[] GetSupportedVersions() => SupportedVersions;
    public override int[] GetCipherSuites() => CipherSuites;
    protected override int[] GetSupportedCipherSuites() => CipherSuites;

    public override void NotifySecureRenegotiation(bool secureRenegotiation)
    {
        base.NotifySecureRenegotiation(true);
    }

    protected override TlsCredentialedDecryptor GetRsaEncryptionCredentials()
        => new BcDefaultTlsCredentialedDecryptor(_crypto, _serverCertificate, _serverPrivateKey);
}
