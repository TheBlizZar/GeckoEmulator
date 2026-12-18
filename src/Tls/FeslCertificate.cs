using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Operators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using Org.BouncyCastle.Utilities;
using Org.BouncyCastle.X509;

namespace GeckoEmulator.Tls;

public static class FeslCertificate
{
    private static readonly byte[] Sha1SigOid = [0x2a, 0x86, 0x48, 0x86, 0xf7, 0x0d, 0x01, 0x01, 0x05];
    private const string Sha1SigAlgorithm = "SHA1WITHRSA";

    private const string IssuerDn =
        "CN=OTG3 Certificate Authority, C=US, ST=California, L=Redwood City, " +
        "O=\"Electronic Arts, Inc.\", OU=Online Technology Group, emailAddress=dirtysock-contact@ea.com";
    private const string SubjectDn =
        "C=US, ST=California, O=\"Electronic Arts, Inc.\", OU=Online Technology Group, " +
        "CN=fesl.ea.com, emailAddress=fesl@ea.com";

    public static (AsymmetricKeyParameter PrivateKey, Certificate Certificate) Generate(BcTlsCrypto crypto)
    {
        var caKeyGen = new RsaKeyPairGenerator();
        caKeyGen.Init(new KeyGenerationParameters(crypto.SecureRandom, 1024));
        var caKeyPair = caKeyGen.GenerateKeyPair();
        var caCert = GenerateX509(IssuerDn, caKeyPair, caKeyPair.Private);

        var leafKeyPair = ConstructRsaKeyPair();
        var leafCert = GenerateX509(SubjectDn, leafKeyPair, caKeyPair.Private, caCert);
        leafCert = PatchSignaturePattern(leafCert);

        var chain = new TlsCertificate[] { new BcTlsCertificate(crypto, leafCert.GetEncoded()) };
        return (leafKeyPair.Private, new Certificate(chain));
    }

    private static AsymmetricCipherKeyPair ConstructRsaKeyPair()
    {
        var p = new BigInteger("111453461317074268353761995724716395361446805418267262156522133799013175060193");
        var q = new BigInteger("114726748596358283670400355329452217110158824439119423212154846632671665145039");
        var e = new BigInteger("3");

        var n = p.Multiply(q);
        var phi = p.Subtract(BigInteger.One).Multiply(q.Subtract(BigInteger.One));
        var d = e.ModInverse(phi);
        var dP = d.Remainder(p.Subtract(BigInteger.One));
        var dQ = d.Remainder(q.Subtract(BigInteger.One));
        var qInv = q.ModInverse(p);

        var pub = new RsaKeyParameters(false, n, e);
        var priv = new RsaPrivateCrtKeyParameters(n, e, d, p, q, dP, dQ, qInv);
        return new AsymmetricCipherKeyPair(pub, priv);
    }

    private static X509Certificate GenerateX509(string subjectName, AsymmetricCipherKeyPair subjectKeyPair,
        AsymmetricKeyParameter issuerPrivKey, X509Certificate? issuerCert = null)
    {
        var issuerDn = issuerCert == null ? new X509Name(subjectName) : issuerCert.SubjectDN;
        var gen = new X509V3CertificateGenerator();
        var serial = BigIntegers.CreateRandomInRange(BigInteger.One, BigInteger.ValueOf(long.MaxValue), new SecureRandom());
        gen.SetSerialNumber(serial);
        gen.SetIssuerDN(issuerDn);
        gen.SetNotBefore(DateTime.UtcNow.Date);
        gen.SetNotAfter(DateTime.UtcNow.Date.AddYears(10));
        gen.SetSubjectDN(new X509Name(subjectName));
        gen.SetPublicKey(subjectKeyPair.Public);
        var sigFactory = new Asn1SignatureFactory(Sha1SigAlgorithm, issuerPrivKey);
        return gen.Generate(sigFactory);
    }

    private static X509Certificate PatchSignaturePattern(X509Certificate cert)
    {
        var der = cert.GetEncoded();

        var first = FindPattern(der, Sha1SigOid, 0);
        var second = FindPattern(der, Sha1SigOid, first + Sha1SigOid.Length);
        if (first == -1 || second == -1)
            throw new Exception("Impossible de localiser la signature à modifier.");

        der[second + 8] = 0x01;
        return new X509Certificate(der);
    }

    private static int FindPattern(byte[] buffer, byte[] pattern, int offset)
    {
        var end = buffer.Length - pattern.Length + 1;
        for (var i = offset; i < end; i++)
        {
            var match = true;
            for (var j = 0; j < pattern.Length; j++)
            {
                if (buffer[i + j] != pattern[j]) { match = false; break; }
            }
            if (match) return i;
        }
        return -1;
    }
}
