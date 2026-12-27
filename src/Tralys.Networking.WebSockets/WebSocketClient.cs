using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.ExceptionServices;
using System.Security.Authentication;
using Tralys.Networking.Endpoints;
using Tralys.Networking.Links;
using Tralys.Networking.Udp;

namespace Tralys.Networking.WebSockets;

/// <summary>Has a <see cref="NetClient"/> reach its server over a WebSocket, as a browser must.</summary>
public static class WebSocketClient
{
    /// <summary>Makes options with which a client connects to <paramref name="server"/> whatever endpoint it is given. In a browser it is the browser that judges the server's certificate, and <see cref="NetClientOptions.Roots"/> and <see cref="NetClientOptions.Certificate"/> count for nothing.</summary>
    /// <param name="options">The client's other options.</param>
    /// <param name="server">Where the listener is reached, such as <c>wss://example.com/game</c>.</param>
    /// <exception cref="ArgumentException"><paramref name="server"/> does not begin with <c>ws://</c> or <c>wss://</c>.</exception>
    public static NetClientOptions Over(NetClientOptions options, Uri server)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(server);
        Checks.That(
            server.IsAbsoluteUri
                && (server.Scheme == Uri.UriSchemeWs || server.Scheme == Uri.UriSchemeWss),
            nameof(server),
            "must begin with ws:// or wss://"
        );
        return options with { Network = new WebSocketNetwork(server) };
    }

    // What asking again will not change: an answer that is no WebSocket's, unless it says to come back. Proxies have numbers of their own for a server they do not reach. A browser does not say.
    static bool IsFinal(ClientWebSocket socket) =>
        !OperatingSystem.IsBrowser()
        && (int)socket.HttpStatusCode
            is not (0 or 101 or 408 or 425 or 429 or >= 500)
                or 501
                or 505;

    sealed class WebSocketNetwork(Uri uri) : IClientNetwork
    {
        public IUdpPort? OpenUdp(IPAddress source, int bufferBytes) => null;

        public void Check(NetEndpoint server) { }

        // Its query may hold a ticket, and what stands before the host a password.
        public string NameOf(NetEndpoint server) =>
            uri.GetComponents(
                UriComponents.SchemeAndServer | UriComponents.Path,
                UriFormat.UriEscaped
            );

        public IPAddress? SourceTo(NetAddress to) => SystemNetwork.Instance.SourceTo(to);

        public Task<Dialled> Dial(
            NetEndpoint server,
            NetClientOptions options,
            CancellationToken stop
        ) =>
            DialRounds.Run(
                NameOf(server),
                options,
                (reach, stop) => Open(options, reach, stop),
                stop
            );

        async Task<Dialled> Open(NetClientOptions options, Reach reach, CancellationToken stop)
        {
            var socket = new ClientWebSocket();
            PacedStream? below = null;
            try
            {
                if (OperatingSystem.IsBrowser())
                {
                    await socket.ConnectAsync(uri, stop).ConfigureAwait(false);
                }
                else
                {
                    socket.Options.KeepAliveInterval = Timeout.InfiniteTimeSpan;
                    socket.Options.CollectHttpResponseDetails = true;
                    using var invoker = Invoker(
                        options,
                        async (to, stop) =>
                        {
                            var host = new NetEndpoint(to.DnsEndPoint.Host, to.DnsEndPoint.Port);
                            var reached = await reach(host, stop).ConfigureAwait(false);
                            return below = new PacedStream(
                                new NetworkStream(reached.Socket, ownsSocket: true),
                                options.Time,
                                InPlace.Dialled
                            );
                        }
                    );
                    await socket.ConnectAsync(uri, invoker, stop).ConfigureAwait(false);
                }
                return new Dialled(new WebSocketTransport(socket, below), default, null);
            }
            catch (Exception failed)
            {
                var isFinal = IsFinal(socket);
                socket.Dispose();
                if (isFinal || failed is not WebSocketException)
                    throw;
                if (Untrusted(failed) is { } untrusted)
                    ExceptionDispatchInfo.Throw(untrusted);
                throw new IOException(failed.Message, failed);
            }
        }

        static HttpMessageInvoker Invoker(
            NetClientOptions options,
            Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> connect
        ) =>
            new(
                new SocketsHttpHandler
                {
                    SslOptions = TlsSettings.ForProxy(options.Roots, options.Certificate),
                    ConnectCallback = connect,
                }
            );

        // Not always the innermost: the system's own word on what went wrong may be below it.
        static AuthenticationException? Untrusted(Exception? failed)
        {
            while (failed is not (null or AuthenticationException))
                failed = failed.InnerException;
            return failed as AuthenticationException;
        }
    }
}
