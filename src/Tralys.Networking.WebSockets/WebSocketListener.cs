using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Tralys.Networking.Endpoints;
using Tralys.Networking.Links;

namespace Tralys.Networking.WebSockets;

/// <summary>Lets browsers into a <see cref="NetServer"/>. Their connections are like any other, but never on UDP. It works on the thread pool and needs no pumping of its own. Disposing the server does not close this port: dispose both.</summary>
public sealed class WebSocketListener : IDisposable
{
    static readonly TimeSpan openWithin = TimeSpan.FromSeconds(8);

    readonly Door door;
    readonly WebSocketListenerOptions options;
    readonly AcceptGate waiting;
    readonly Listener listener;

    /// <summary>Opens the port and starts to accept, until the server drains or this is disposed.</summary>
    /// <param name="server">Who gets the connections.</param>
    /// <param name="options">How to set it up.</param>
    /// <exception cref="ArgumentException">A setting cannot work, or the server asks its clients for certificates, which none can show here.</exception>
    /// <exception cref="SocketException">The port cannot be opened.</exception>
    public WebSocketListener(NetServer server, WebSocketListenerOptions options)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(options);
        (door, this.options) = (server.Door, options);
        ArgumentNullException.ThrowIfNull(options.Listen, nameof(options.Listen));
        ArgumentNullException.ThrowIfNull(options.Path, nameof(options.Path));
        ArgumentNullException.ThrowIfNull(options.AllowedOrigins, nameof(options.AllowedOrigins));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MostOpening, 1);
        Checks.That(
            IsPath(options.Path),
            nameof(options.Path),
            "must be as a request names it: from the slash on, escaped, and without a query"
        );
        foreach (var origin in options.AllowedOrigins)
            Checks.That(
                IsOrigin(origin),
                nameof(options.AllowedOrigins),
                $"holds {origin}, which no browser sends: it is a scheme, a host, and a port only where that is not the scheme's own"
            );
        if (door.AsksForCertificates)
            throw new ArgumentException(
                "asks its clients for certificates, and whoever comes over a WebSocket has none to show",
                nameof(server)
            );
        waiting = door.MakeWaitingRoom(options.MostOpening);
        // Last, since it takes clients from here on.
        listener = new Listener(options.Listen, door.Time, TakeIn, door.CountAcceptError);
    }

    static bool IsPath(string path) =>
        path.StartsWith('/')
        && !path.AsSpan().ContainsAnyExceptInRange('!', '~')
        && !path.AsSpan().ContainsAny('?', '#');

    // A page without a site of its own, such as a file, is `null` to a browser.
    static bool IsOrigin(string origin) =>
        origin == "null"
        || (
            Ascii.IsValid(origin)
            && Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            && origin.Equals(
                uri.GetLeftPart(UriPartial.Authority),
                StringComparison.OrdinalIgnoreCase
            )
        );

    /// <summary>Where it listens, with the port it was given when the options ask for port 0.</summary>
    public IPEndPoint LocalEndPoint => listener.LocalEndPoint;

    void TakeIn(Socket socket, CancellationToken stop)
    {
        if (door.IsOpen && socket.RemoteEndPoint is IPEndPoint remote)
        {
            var peer = NetAddress.From(remote);
            // Where the proxy names the client, its address is known only once it has asked.
            var place = options.TrustsForwardedFor
                ? waiting.TryEnter(default, socket.Dispose)
                : door.TryEnter(peer, socket.Dispose);
            if (place is not null)
            {
                _ = Open(socket, peer, place, stop);
                return;
            }
        }
        socket.Dispose();
    }

    async Task Open(Socket socket, NetAddress peer, Admission place, CancellationToken stop)
    {
        var isAccepted = false;
        try
        {
            socket.NoDelay = true;
            var stream = new HandshakeStream(
                new NetworkStream(socket, ownsSocket: true),
                () => place.Hear()
            );
            using var tooLate = new CancellationTokenSource(openWithin, door.Time);
            using var over = CancellationTokenSource.CreateLinkedTokenSource(stop, tooLate.Token);
            var opened = await WebSocketHandshake
                .Answer(stream, options, peer, TryEnter, door.TellWhy, over.Token)
                .ConfigureAwait(false);
            if (opened is null)
                return;
            stream.StopListening();
            var webSocket = WebSocket.CreateFromStream(
                opened,
                // Its own keep-alive can stop our reads. The engine pings.
                new WebSocketCreationOptions
                {
                    IsServer = true,
                    KeepAliveInterval = Timeout.InfiniteTimeSpan,
                }
            );
            var transport = new WebSocketTransport(webSocket);
            isAccepted = door.Accept(new Accepted(transport, place, OffersUdp: false));
        }
        catch (Exception) { }
        finally
        {
            if (!isAccepted)
            {
                place.Leave();
                socket.Dispose();
            }
        }

        bool TryEnter(NetAddress address)
        {
            if (!options.TrustsForwardedFor)
                return true;
            if (door.TryEnter(address, socket.Dispose, hasSpoken: true) is not { } admission)
                return false;
            place.Leave();
            place = admission;
            return true;
        }
    }

    /// <summary>Closes the port, without waiting. Connections already open stay, and those still asking to be let in are cut off.</summary>
    public void Dispose() => listener.Dispose();
}
