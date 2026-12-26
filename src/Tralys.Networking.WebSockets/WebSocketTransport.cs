using System.Net.WebSockets;
using Tralys.Networking.Links;

namespace Tralys.Networking.WebSockets;

// A WebSocket as a stream of bytes. Each write is one binary message, and where messages end means nothing to who reads. A browser does not show what is below.
sealed class WebSocketTransport(WebSocket socket, PacedStream? below) : ILinkTransport
{
    // An empty fragment moves nothing on, so nobody may send them without end.
    const int MostEmpty = 64;

    const int MostInPlace = 1_024;

    public static WebSocketTransport Serve(Stream opened, TimeProvider time)
    {
        var below = new PacedStream(opened, time, MostInPlace);
        var socket = WebSocket.CreateFromStream(
            below,
            // Its own keep-alive can stop our reads. The engine pings.
            new WebSocketCreationOptions
            {
                IsServer = true,
                KeepAliveInterval = Timeout.InfiniteTimeSpan,
            }
        );
        return new WebSocketTransport(socket, below);
    }

    public async ValueTask<int> ReadAsync(Memory<byte> target, bool isAside)
    {
        if (below is not null && (isAside || below.BringsMuchFraming))
            await PacedStream.LeaveThread();
        for (var left = MostEmpty; left > 0; left--)
        {
            var read = await socket
                .ReceiveAsync(target, CancellationToken.None)
                .ConfigureAwait(false);
            if (read.MessageType == WebSocketMessageType.Close)
                return 0;
            if (read.MessageType == WebSocketMessageType.Text)
                throw new IOException("text where only bytes belong");
            if (read.Count == 0)
                continue;
            below?.Delivered(read.Count);
            return read.Count;
        }
        throw new IOException("too many empty messages");
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> bytes) =>
        socket.SendAsync(bytes, WebSocketMessageType.Binary, true, CancellationToken.None);

    public ValueTask EndWritingAsync() =>
        new(
            socket.CloseOutputAsync(
                WebSocketCloseStatus.NormalClosure,
                null,
                CancellationToken.None
            )
        );

    public void Dispose()
    {
        // Disposing alone would wait for a write that never ends.
        socket.Abort();
        socket.Dispose();
    }
}
