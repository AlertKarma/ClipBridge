using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ClipBridge.Pairing;

public sealed class PairingCertificate : IDisposable
{
    private readonly ECDsa _key;
    public X509Certificate2 Certificate { get; }
    public string Sha256Fingerprint { get; }

    public PairingCertificate()
    {
        _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=ClipBridge Pairing", _key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        using var selfSigned = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        var der = selfSigned.Export(X509ContentType.Cert);
        Sha256Fingerprint = Convert.ToHexString(SHA256.HashData(der)).ToLowerInvariant();
        Certificate = new X509Certificate2(selfSigned.Export(X509ContentType.Pfx), (string?)null,
            X509KeyStorageFlags.Exportable);
    }

    public void Dispose()
    {
        Certificate.Dispose();
        _key.Dispose();
    }
}