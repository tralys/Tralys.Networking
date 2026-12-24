using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Tralys.Networking.Links;

// How both ends set TLS up (H6 and H7).
internal static class TlsSettings
{
    const SslProtocols Versions = SslProtocols.Tls12 | SslProtocols.Tls13;

    // The suites of TLS 1.2 whose keys are gone after the session. All of 1.3's are like that.
    static readonly TlsCipherSuite[] suites =
    [
        TlsCipherSuite.TLS_AES_128_GCM_SHA256,
        TlsCipherSuite.TLS_AES_256_GCM_SHA384,
        TlsCipherSuite.TLS_CHACHA20_POLY1305_SHA256,
        TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256,
        TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384,
        TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256,
        TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384,
        TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_CHACHA20_POLY1305_SHA256,
        TlsCipherSuite.TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256,
    ];

    public static SslServerAuthenticationOptions ForServer(
        SslStreamCertificateContext certificate,
        X509Certificate2Collection? clientRoots = null
    ) =>
        new()
        {
            ServerCertificateContext = certificate,
            EnabledSslProtocols = Versions,
            CipherSuitesPolicy = Suites(),
            AllowRenegotiation = false,
            AllowTlsResume = false,
            EncryptionPolicy = EncryptionPolicy.RequireEncryption,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            // With no callback to say otherwise, a client that shows none is refused.
            ClientCertificateRequired = clientRoots is not null,
            CertificateChainPolicy = clientRoots is null ? null : Trusting(clientRoots),
        };

    // `host` is what the configuration names, never what it resolves to.
    [SuppressMessage(
        "Security",
        "CA5359",
        Justification = "Only where the configuration itself names this machine."
    )]
    public static SslClientAuthenticationOptions ForClient(
        string host,
        X509Certificate2Collection roots,
        X509Certificate2? certificate = null
    )
    {
        var options = Client(certificate);
        options.TargetHost = host;
        if (IsThisMachine(host))
        {
            options.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
            return options;
        }
        options.CertificateChainPolicy = Trusting(roots);
        return options;
    }

    // For a proxy that ends TLS. It may be certified by anybody the system trusts when we name no roots, and is checked wherever it is.
    public static SslClientAuthenticationOptions ForProxy(
        X509Certificate2Collection roots,
        X509Certificate2? certificate
    )
    {
        var options = Client(certificate);
        options.CertificateChainPolicy =
            roots.Count > 0 ? Trusting(roots) : Policy(X509ChainTrustMode.System);
        return options;
    }

    static SslClientAuthenticationOptions Client(X509Certificate2? certificate) =>
        new()
        {
            EnabledSslProtocols = Versions,
            CipherSuitesPolicy = Suites(),
            AllowRenegotiation = false,
            AllowTlsResume = false,
            EncryptionPolicy = EncryptionPolicy.RequireEncryption,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            ClientCertificateContext = certificate is null
                ? null
                : SslStreamCertificateContext.Create(certificate, null, offline: true),
        };

    static X509ChainPolicy Trusting(X509Certificate2Collection roots)
    {
        var policy = Policy(X509ChainTrustMode.CustomRootTrust);
        policy.CustomTrustStore.AddRange(roots);
        return policy;
    }

    static X509ChainPolicy Policy(X509ChainTrustMode trust) =>
        new()
        {
            TrustMode = trust,
            RevocationMode = X509RevocationMode.NoCheck,
            // Or a stranger's certificate could name an address for us to ask, and to wait for.
            DisableCertificateDownloads = true,
        };

    public static bool IsThisMachine(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address));

    // Windows chooses by its own policy, and offers no way to say it here.
    static CipherSuitesPolicy? Suites() =>
        OperatingSystem.IsWindows() || OperatingSystem.IsAndroid()
            ? null
            : new CipherSuitesPolicy(suites);
}
