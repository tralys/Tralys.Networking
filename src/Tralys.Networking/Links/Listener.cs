using System.Net;
using System.Net.Sockets;

namespace Tralys.Networking.Links;

internal sealed class Listener : IDisposable
{
    const int Backlog = 4_096;
    static readonly TimeSpan retryAfter = TimeSpan.FromMilliseconds(100);

    readonly Socket listener;
    readonly TimeProvider time;
    readonly Action<Socket, CancellationToken> take;
    readonly Action onError;
    readonly CancellationTokenSource stopping = new();

    public Listener(
        IPEndPoint local,
        TimeProvider time,
        Action<Socket, CancellationToken> take,
        Action onError
    )
    {
        (this.time, this.take, this.onError) = (time, take, onError);
        listener = Open(local);
        LocalEndPoint =
            listener.LocalEndPoint as IPEndPoint
            ?? throw new InvalidOperationException("the listener has no address");
        _ = AcceptAll();
    }

    public IPEndPoint LocalEndPoint { get; }

    // IPv6's any address means every one of both families, or of IPv4 alone on a system without IPv6.
    static Socket Open(IPEndPoint local)
    {
        var isAny = local.Address.Equals(IPAddress.IPv6Any);
        if (isAny && !Socket.OSSupportsIPv6)
            local = new IPEndPoint(IPAddress.Any, local.Port);
        var listener = new Socket(local.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            if (local.AddressFamily == AddressFamily.InterNetworkV6)
                listener.DualMode = isAny;
            listener.Bind(local);
            listener.Listen(Backlog);
            return listener;
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }

    async Task AcceptAll()
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                take(
                    await listener.AcceptAsync(stopping.Token).ConfigureAwait(false),
                    stopping.Token
                );
            }
            catch (Exception) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception failed)
            {
                onError();
                if (!IsAboutOneClient(failed))
                    await Task.Delay(retryAfter, time).ConfigureAwait(false);
            }
        }
    }

    // A client that left before it was taken, or its network, says nothing about the next one: a pause would let strangers hold up everybody. Anything else, such as no handles left, needs time.
    static bool IsAboutOneClient(Exception failed) =>
        failed
            is SocketException
            {
                SocketErrorCode: SocketError.ConnectionAborted
                    or SocketError.ConnectionReset
                    or SocketError.HostDown
                    or SocketError.HostUnreachable
                    or SocketError.NetworkUnreachable
            };

    public void Dispose()
    {
        stopping.Cancel();
        listener.Dispose();
    }
}
