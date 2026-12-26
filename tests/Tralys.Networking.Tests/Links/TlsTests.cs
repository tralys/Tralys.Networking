using System.Buffers;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Tralys.Networking.Links;

namespace Tralys.Networking.Tests.Links;

[ParallelGroup(RealTime.Group)]
public class TlsTests
{
    static async Task<(TlsTransport Client, TlsTransport Server)> Connect(
        SslServerAuthenticationOptions server,
        SslClientAuthenticationOptions client
    )
    {
        using var listener = new Socket(
            AddressFamily.InterNetwork,
            SocketType.Stream,
            ProtocolType.Tcp
        );
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen();
        var near = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
        };
        await near.ConnectAsync(listener.LocalEndPoint ?? throw new InvalidOperationException());
        var far = await listener.AcceptAsync();
        far.NoDelay = true;
        var (nearTls, farTls) = (
            new TlsStream(new NetworkStream(near), TimeProvider.System, InPlace.Dialled),
            new TlsStream(new NetworkStream(far), TimeProvider.System, InPlace.ServedTls)
        );
        var both = new[]
        {
            nearTls.AuthenticateAsClientAsync(client),
            farTls.AuthenticateAsServerAsync(server),
        };
        try
        {
            await both[0];
            await both[1];
        }
        catch
        {
            near.Dispose();
            far.Dispose();
            await Task.WhenAll(both).ContinueWith(done => done.Exception, TaskScheduler.Default);
            throw;
        }
        return (new TlsTransport(near, nearTls), new TlsTransport(far, farTls));
    }

    static SslServerAuthenticationOptions Serving(X509Certificate2 certificate) =>
        TlsSettings.ForServer(SslStreamCertificateContext.Create(certificate, null, offline: true));

    // Memory whose reader waits in it until the test lets it go on.
    sealed class Held : MemoryManager<byte>
    {
        readonly byte[] bytes = new byte[1_024];
        readonly ManualResetEventSlim entered = new();
        readonly ManualResetEventSlim released = new();

        public override Memory<byte> Memory => CreateMemory(bytes.Length);

        public void WaitForReader() => entered.Wait();

        public void Release() => released.Set();

        public override Span<byte> GetSpan()
        {
            entered.Set();
            released.Wait();
            return bytes;
        }

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

        public override void Unpin() { }

        protected override void Dispose(bool disposing) { }
    }

    [Test]
    [ExcludeOn(TUnit.Core.Enums.OS.MacOs)]
    [DisplayName(
        "T5: a link is not half-closed while a read is inside its TLS: used by both at once it corrupts the memory of the whole process"
    )]
    public async Task ClosesBetweenReads()
    {
        using var certificates = new Certificates();
        using var certificate = certificates.Issue("localhost");
        var (near, far) = await Connect(
            Serving(certificate),
            TlsSettings.ForClient("localhost", [])
        );
        var held = new Held();
        var reading = far.ReadAsync(held.Memory, isAside: false);
        await near.WriteAsync(new byte[100]);
        held.WaitForReader();
        var ending = far.EndWritingAsync();
        var hasOverlapped = ending.IsCompleted;
        held.Release();

        await Assert.That(await reading).IsEqualTo(100);
        await ending;
        await Assert.That(await near.ReadAsync(new byte[1], isAside: false)).IsEqualTo(0);
        await Assert.That(hasOverlapped).IsFalse();
        near.Dispose();
        far.Dispose();
    }

    [Test]
    [DisplayName("H6: the server our root signed is accepted, and $what is refused")]
    [Arguments("another name", "other.test", 30, true)]
    [Arguments("an expired certificate", "game.test", -1, true)]
    [Arguments("another root", "game.test", 30, false)]
    public async Task Trust(string what, string issuedTo, int validForDays, bool isOurRoot)
    {
        using var ours = new Certificates();
        using var theirs = new Certificates();
        var client = TlsSettings.ForClient("game.test", [ours.Root]);
        using var good = ours.Issue("game.test");
        var (near, far) = await Connect(Serving(good), client);
        near.Dispose();
        far.Dispose();
        using var bad = (isOurRoot ? ours : theirs).Issue(issuedTo, validForDays);

        await Assert.That(() => Connect(Serving(bad), client)).Throws<AuthenticationException>();
    }

    [Test]
    [DisplayName("H6: an address named in a stranger's certificate is never asked for anything")]
    public async Task AsksNobody()
    {
        using var trap = new Socket(
            AddressFamily.InterNetwork,
            SocketType.Stream,
            ProtocolType.Tcp
        );
        trap.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        trap.Listen();
        using var ours = new Certificates();
        using var theirs = new Certificates("Another root");
        using var bad = theirs.Issue("game.test", issuerAt: $"http://{trap.LocalEndPoint}/ca.crt");
        var client = TlsSettings.ForClient("game.test", [ours.Root]);

        await Assert.That(() => Connect(Serving(bad), client)).Throws<AuthenticationException>();
        await Assert.That(trap.Poll(0, SelectMode.SelectRead)).IsFalse();
    }

    [Test]
    [DisplayName(
        "H7: only localhost and loopback addresses are exempt, by the name in the configuration"
    )]
    [Arguments("localhost", true)]
    [Arguments("127.0.0.1", true)]
    [Arguments("::1", true)]
    [Arguments("localhost.example", false)]
    [Arguments("game.test", false)]
    [Arguments("10.0.0.1", false)]
    public async Task Exempt(string host, bool isExempt)
    {
        var options = TlsSettings.ForClient(host, []);

        await Assert
            .That(options.RemoteCertificateValidationCallback is not null)
            .IsEqualTo(isExempt);
    }

    [Test]
    [DisplayName("H6: TLS 1.2 and 1.3 only, without resumption or renegotiation, at either end")]
    public async Task Settings()
    {
        using var certificates = new Certificates();
        using var certificate = certificates.Issue("game.test");
        var server = Serving(certificate);
        SslClientAuthenticationOptions[] clients =
        [
            TlsSettings.ForClient("game.test", []),
            TlsSettings.ForProxy([], null),
        ];

        await Assert.That(server.AllowTlsResume || server.AllowRenegotiation).IsFalse();
        await Assert
            .That(server.EnabledSslProtocols)
            .IsEqualTo(SslProtocols.Tls12 | SslProtocols.Tls13);
        foreach (var client in clients)
        {
            await Assert.That(client.AllowTlsResume || client.AllowRenegotiation).IsFalse();
            await Assert.That(client.EnabledSslProtocols).IsEqualTo(server.EnabledSslProtocols);
        }
    }

    // Windows chooses by its own policy, and the client here could not be told to ask for one either.
    [Test]
    [ExcludeOn(TUnit.Core.Enums.OS.Windows)]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    [DisplayName("H6: a client that offers only suites without ephemeral keys is refused")]
    public async Task OldClients()
    {
        using var certificates = new Certificates();
        using var certificate = certificates.Issue("localhost", isRsa: true);
        var staticRsa = TlsSettings.ForClient("localhost", []);
        staticRsa.EnabledSslProtocols = SslProtocols.Tls12;
        staticRsa.CipherSuitesPolicy = new CipherSuitesPolicy([
            TlsCipherSuite.TLS_RSA_WITH_AES_128_GCM_SHA256,
        ]);

        await Assert.That(() => Connect(Serving(certificate), staticRsa)).Throws<Exception>();
    }

    [Test]
    [DisplayName(
        "T4, T5: a worker reads, writes and half-closes without waiting, and sees a dead link as its end"
    )]
    public async Task Links()
    {
        using var certificates = new Certificates();
        using var certificate = certificates.Issue("localhost");
        var (near, far) = await Connect(
            Serving(certificate),
            TlsSettings.ForClient("localhost", [])
        );
        // Never disposed: a read that was under way still rings once its link is let go of.
        var rang = new SemaphoreSlim(0);
        using var client = new LinkStream(near, () => rang.Release());
        using var server = new LinkStream(far, () => rang.Release());
        var got = new List<byte>();
        client.Write(new byte[] { 1, 2, 3 });
        await Until(() => client.FinishedWriting());
        client.EndWriting();
        await Until(() => client.FinishedWriting());
        await Until(() => Drain(server, got) == LinkRead.Ended);
        server.Write(new byte[] { 4 });
        await Until(() => server.FinishedWriting());
        var answer = new List<byte>();
        await Until(() => Drain(client, answer) == LinkRead.Nothing && answer.Count > 0);
        var before = Drain(client, answer);
        far.Dispose();
        await Until(() => Drain(client, answer) == LinkRead.Ended);

        await Assert.That(got).IsEquivalentTo(new byte[] { 1, 2, 3 });
        await Assert.That(answer).IsEquivalentTo(new byte[] { 4 });
        await Assert.That(before).IsEqualTo(LinkRead.Nothing);

        async Task Until(Func<bool> isDone)
        {
            for (var left = 50; !isDone(); left--)
            {
                if (left == 0)
                    throw new TimeoutException();
                await rang.WaitAsync(100);
            }
        }
    }

    static LinkRead Drain(LinkStream stream, List<byte> into)
    {
        LinkRead read;
        while ((read = stream.TryRead(out var bytes)) == LinkRead.Bytes)
            into.AddRange(bytes);
        return read;
    }
}
