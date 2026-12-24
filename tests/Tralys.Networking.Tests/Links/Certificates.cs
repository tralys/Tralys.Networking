using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Tralys.Networking.Tests.Links;

// A root of our own and what it signs, made afresh for each test.
sealed class Certificates : IDisposable
{
    readonly ECDsa rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public Certificates(string name = "Test root")
    {
        var request = new CertificateRequest($"CN={name}", rootKey, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(
            new X509SubjectKeyIdentifierExtension(request.PublicKey, false)
        );
        Root = request.CreateSelfSigned(Now.AddDays(-30), Now.AddYears(1));
    }

    static DateTimeOffset Now => DateTimeOffset.UtcNow;

    public X509Certificate2 Root { get; }

    public X509Certificate2 Issue(
        string name,
        int validForDays = 30,
        string? issuerAt = null,
        bool isRsa = false
    )
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var rsa = RSA.Create();
        var request = isRsa
            ? new CertificateRequest(
                $"CN={name}",
                rsa,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1
            )
            : new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(name, out var address))
            names.AddIpAddress(address);
        else
            names.AddDnsName(name);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                [new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")],
                false
            )
        );
        if (issuerAt is not null)
            request.CertificateExtensions.Add(
                new X509AuthorityInformationAccessExtension([], [issuerAt])
            );
        using var signed = request.Create(
            Root.SubjectName,
            X509SignatureGenerator.CreateForECDsa(rootKey),
            Now.AddDays(-20),
            Now.AddDays(validForDays),
            RandomNumberGenerator.GetBytes(8)
        );
        using var withKey = isRsa ? signed.CopyWithPrivateKey(rsa) : signed.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
    }

    public void Dispose()
    {
        Root.Dispose();
        rootKey.Dispose();
    }
}
