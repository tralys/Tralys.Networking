using System.Net.Security;
using System.Net.Sockets;

namespace Tralys.Networking.Links;

internal sealed record Dialled(
    ILinkTransport Transport,
    NetAddress Server,
    NetAddress? OtherFamily
);

internal static class Dialler
{
    public static Task<Dialled> Dial(
        NetEndpoint server,
        SslClientAuthenticationOptions tls,
        NetClientOptions options,
        CancellationToken stop
    ) =>
        DialRounds.Run(
            $"{server.Host}:{server.Port}",
            options,
            (reach, stop) => SetUpTls(server, tls, options.Time, reach, stop),
            stop
        );

    static async Task<Dialled> SetUpTls(
        NetEndpoint server,
        SslClientAuthenticationOptions tls,
        TimeProvider time,
        Reach reach,
        CancellationToken stop
    )
    {
        var (socket, address, otherFamily) = await reach(server, stop).ConfigureAwait(false);
        var stream = new TlsStream(
            new NetworkStream(socket, ownsSocket: true),
            time,
            InPlace.Dialled
        );
        try
        {
            await stream.AuthenticateAsClientAsync(tls, stop).ConfigureAwait(false);
            return new Dialled(new TlsTransport(socket, stream), address, otherFamily);
        }
        catch
        {
            socket.Dispose();
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
