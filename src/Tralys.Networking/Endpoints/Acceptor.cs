using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using Tralys.Networking.Links;

namespace Tralys.Networking.Endpoints;

// Takes TCP clients, sees them through TLS and hands them on. Everything here runs on the thread pool.
internal sealed class Acceptor : IAcceptor
{
    static readonly TimeSpan handshakeWithin = TimeSpan.FromSeconds(8);

    readonly Door door;
    readonly SslServerAuthenticationOptions tls;
    readonly SemaphoreSlim computing;
    readonly Listener listener;

    public Acceptor(NetServerOptions options, Door door)
    {
        this.door = door;
        tls = TlsSettings.ForServer(ServerCertificate.Load(options), options.ClientRoots);
        computing = new SemaphoreSlim(options.ComputingHandshakes);
        // Last, since it takes clients from here on.
        listener = new Listener(options.Listen, door.Time, TakeIn, door.CountAcceptError);
    }

    public IPEndPoint LocalEndPoint => listener.LocalEndPoint;

    void TakeIn(Socket socket, CancellationToken stop)
    {
        if (
            socket.RemoteEndPoint is IPEndPoint remote
            && door.TryEnter(NetAddress.From(remote), () => Reset(socket)) is { } admission
        )
            _ = Handshake(socket, admission, stop);
        else
            Reset(socket);
    }

    async Task Handshake(Socket socket, Admission admission, CancellationToken stop)
    {
        TlsStream? stream = null;
        HandshakeStream? heard = null;
        var isToldWhy = false;
        try
        {
            socket.NoDelay = true;
            heard = new HandshakeStream(
                new NetworkStream(socket, ownsSocket: true),
                admission.Hear
            );
            var opened = stream = new TlsStream(heard, door.Time, InPlace.ServedTls);
            using var tooLate = new CancellationTokenSource(handshakeWithin, door.Time);
            using var over = CancellationTokenSource.CreateLinkedTokenSource(stop, tooLate.Token);
            await heard
                .ComputeAsync(
                    computing,
                    () => opened.AuthenticateAsServerAsync(tls, over.Token),
                    over.Token
                )
                .ConfigureAwait(false);
            heard.StopListening();
            var transport = new TlsTransport(socket, opened);
            if (door.Accept(new Accepted(transport, admission, transport.CertifiedName)))
                return;
        }
        catch (Exception failed)
        {
            admission.TurnAway();
            isToldWhy = failed is AuthenticationException && heard is { HasAnswered: true };
            if (isToldWhy)
                door.TellWhy($"TLS with a client failed: {Reason.Of(failed)}");
        }
        admission.Leave();
        // First, or the stream closes the socket the polite way. That is for a client TLS has just told why: a reset may overtake it.
        if (!isToldWhy)
            Reset(socket);
        stream?.Dispose();
    }

    // No waiting for a stranger to acknowledge the end.
    static void Reset(Socket socket)
    {
        try
        {
            socket.LingerState = new LingerOption(enable: true, seconds: 0);
        }
        catch (Exception gone) when (gone is SocketException or ObjectDisposedException) { }
        socket.Dispose();
    }

    public void Dispose() => listener.Dispose();
}
