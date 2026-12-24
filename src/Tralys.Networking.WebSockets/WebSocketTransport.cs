using System.Net.WebSockets;
using Tralys.Networking.Links;

namespace Tralys.Networking.WebSockets;

// A WebSocket as a stream of bytes. Each write is one binary message, and where messages end means nothing to who reads.
sealed class WebSocketTransport(WebSocket socket) : ILinkTransport
{
    // An empty fragment moves nothing on, so nobody may send them without end.
    const int MostEmpty = 64;

    public async ValueTask<int> ReadAsync(Memory<byte> target)
    {
        for (var left = MostEmpty; left > 0; left--)
        {
            var read = await socket
                .ReceiveAsync(target, CancellationToken.None)
                .ConfigureAwait(false);
            if (read.MessageType == WebSocketMessageType.Close)
                return 0;
            if (read.MessageType == WebSocketMessageType.Text)
                throw new IOException("text where only bytes belong");
            if (read.Count > 0)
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
