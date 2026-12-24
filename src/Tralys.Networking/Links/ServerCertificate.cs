using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Tralys.Networking.Links;

internal static class ServerCertificate
{
    static readonly TimeSpan warnBefore = TimeSpan.FromDays(30);

    public static SslStreamCertificateContext Load(NetServerOptions options)
    {
        if (options.Certificate is not { } certificate)
        {
            options.Log?.Invoke(
                "no certificate is configured, so only clients on this machine can log in"
            );
            certificate = MakeOwn(options.Time.GetUtcNow());
        }
        else if (certificate.NotAfter - warnBefore < options.Time.GetLocalNow())
        {
            options.Log?.Invoke(
                $"the certificate ends on {certificate.NotAfter.ToUniversalTime():u}"
            );
        }
        return SslStreamCertificateContext.Create(
            certificate,
            options.Intermediates,
            offline: true
        );
    }

    static X509Certificate2 MakeOwn(DateTimeOffset now)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        using var made = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(1));
        // Windows cannot serve with a key that only lives in memory.
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
    }
}
