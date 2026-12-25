using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Tralys.Networking.Links;

namespace Tralys.Networking.WebSockets;

// The opening handshake of RFC 6455, which is plain HTTP. All after it belongs to System.Net.WebSockets.
static class WebSocketHandshake
{
    const int FirstRequestBytes = 4 * 1_024;
    const int MostRequestBytes = 64 * 1_024;
    const int NonceBytes = 16;
    const int NonceChars = 24;

    static ReadOnlySpan<byte> Salt => "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"u8;
    static ReadOnlySpan<byte> End => "\r\n\r\n"u8;

    // Null when the client was refused, and told so. Bytes behind the request are its first message, so the stream handed back is not always the one handed in.
    public static async Task<Stream?> Answer(
        Stream stream,
        WebSocketListenerOptions options,
        NetAddress peer,
        Func<NetAddress, bool> tryEnter,
        Action<string> tellWhy,
        CancellationToken stop
    )
    {
        var (buffer, length, headEnd) = await ReadHead(stream, stop).ConfigureAwait(false);
        var request = headEnd < 0 ? default : Parse(buffer.AsSpan(0, headEnd), options.Path);
        var refusal = request switch
        {
            _ when headEnd < 0 => "431 Request Header Fields Too Large",
            { IsWebSocket: false } => "400 Bad Request",
            { IsPathRight: false } => "404 Not Found",
            { IsVersion13: false } => "426 Upgrade Required\r\nSec-WebSocket-Version: 13",
            _ when !IsAllowed(request.Origin, options.AllowedOrigins) => "403 Forbidden",
            _ => null,
        };
        var address = peer;
        if (refusal is null && !TryFindClient(options, request.ForwardedFor, ref address))
            refusal = "400 Bad Request";
        if (refusal is null && !tryEnter(address))
            refusal = "429 Too Many Requests";
        var answer = refusal is null
            ? $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {request.Accept}\r\n\r\n"
            : $"HTTP/1.1 {refusal}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(answer), stop).ConfigureAwait(false);
        if (refusal is not null)
        {
            tellWhy($"a WebSocket was refused: {refusal.Split('\r')[0]}");
            return null;
        }
        var rest = buffer[headEnd..length];
        return rest.Length == 0 ? stream : new Rest(stream, rest);
    }

    // The end is negative when the head is longer than anybody's should be.
    static async Task<(byte[] Buffer, int Length, int HeadEnd)> ReadHead(
        Stream stream,
        CancellationToken stop
    )
    {
        var buffer = new byte[FirstRequestBytes];
        for (var length = 0; ; )
        {
            if (length == MostRequestBytes)
                return (buffer, length, -1);
            if (length == buffer.Length)
                Array.Resize(ref buffer, buffer.Length * 2);
            var count = await stream.ReadAsync(buffer.AsMemory(length), stop).ConfigureAwait(false);
            if (count == 0)
                throw new IOException("the client left before it had asked");
            // From a little before the new bytes, or an end split between two reads would be missed.
            var from = Math.Max(0, length - End.Length + 1);
            length += count;
            var at = buffer.AsSpan(from, length - from).IndexOf(End);
            if (at >= 0)
                return (buffer, length, from + at + End.Length);
        }
    }

    readonly record struct Request(
        bool IsWebSocket,
        bool IsPathRight,
        bool IsVersion13,
        string Accept,
        string? Origin,
        string? ForwardedFor
    );

    static Request Parse(ReadOnlySpan<byte> head, string path)
    {
        if (!TryNextLine(ref head, out var first) || !TryReadTarget(first, out var target))
            return default;
        string? accept = null;
        string? origin = null;
        string? forwardedFor = null;
        var (hasHost, isUpgrade, isConnectionUpgrade, isVersion13) = (false, false, false, false);
        while (TryNextLine(ref head, out var line))
        {
            // A proxy may read such a line in another way than we would, and then it is not the proxy we believe.
            var colon = line.IndexOf((byte)':');
            if (
                colon <= 0
                || line[0] is (byte)' ' or (byte)'\t'
                || line[colon - 1] is (byte)' ' or (byte)'\t'
            )
                return default;
            var name = line[..colon];
            var value = line[(colon + 1)..].Trim(" \t"u8);
            if (Ascii.EqualsIgnoreCase(name, "Sec-WebSocket-Key"u8))
                accept = AcceptOf(value);
            else if (Ascii.EqualsIgnoreCase(name, "Upgrade"u8))
                isUpgrade |= HasToken(value, "websocket"u8);
            else if (Ascii.EqualsIgnoreCase(name, "Connection"u8))
                isConnectionUpgrade |= HasToken(value, "upgrade"u8);
            else if (Ascii.EqualsIgnoreCase(name, "Sec-WebSocket-Version"u8))
                isVersion13 = value.SequenceEqual("13"u8);
            else if (Ascii.EqualsIgnoreCase(name, "Host"u8))
                hasHost = !value.IsEmpty;
            else if (Ascii.EqualsIgnoreCase(name, "Origin"u8))
                origin = Encoding.ASCII.GetString(value);
            else if (Ascii.EqualsIgnoreCase(name, "X-Forwarded-For"u8))
                forwardedFor = Encoding.ASCII.GetString(value);
        }
        return new Request(
            hasHost && isUpgrade && isConnectionUpgrade && accept is not null,
            Ascii.Equals(target, path),
            isVersion13,
            accept ?? "",
            origin,
            forwardedFor
        );
    }

    static bool TryReadTarget(ReadOnlySpan<byte> line, out ReadOnlySpan<byte> target)
    {
        target = default;
        if (!line.StartsWith("GET "u8))
            return false;
        target = line["GET ".Length..];
        if (!target.EndsWith(" HTTP/1.1"u8))
            return false;
        target = target[..^" HTTP/1.1".Length];
        var query = target.IndexOf((byte)'?');
        if (query >= 0)
            target = target[..query];
        return true;
    }

    // Null when the key is not 16 bytes in Base64.
    [SuppressMessage("Security", "CA5350", Justification = "RFC 6455 asks for SHA-1.")]
    static string? AcceptOf(ReadOnlySpan<byte> key)
    {
        Span<byte> nonce = stackalloc byte[NonceBytes + 2];
        if (
            key.Length != NonceChars
            || Base64.DecodeFromUtf8(key, nonce, out _, out var written) != OperationStatus.Done
            || written != NonceBytes
        )
            return null;
        Span<byte> salted = stackalloc byte[NonceChars + Salt.Length];
        key.CopyTo(salted);
        Salt.CopyTo(salted[NonceChars..]);
        Span<byte> hash = stackalloc byte[SHA1.HashSizeInBytes];
        SHA1.HashData(salted, hash);
        return Convert.ToBase64String(hash);
    }

    // The last hop is the one our own proxy added. Anything before it is what the client says of itself.
    static bool TryFindClient(
        WebSocketListenerOptions options,
        string? forwardedFor,
        ref NetAddress address
    )
    {
        if (!options.TrustsForwardedFor || forwardedFor is null)
            return true;
        var last = forwardedFor.AsSpan()[(forwardedFor.LastIndexOf(',') + 1)..].Trim();
        // Some proxies add the port.
        if (!IPEndPoint.TryParse(last, out var parsed))
            return false;
        address = NetAddress.From(new IPEndPoint(parsed.Address, 0));
        return true;
    }

    // Only a browser names an origin, and only a browser can be led into connecting for somebody else.
    static bool IsAllowed(string? origin, IReadOnlyCollection<string> allowed) =>
        origin is null || allowed.Contains(origin, StringComparer.OrdinalIgnoreCase);

    // False at the blank line that ends the head.
    static bool TryNextLine(ref ReadOnlySpan<byte> head, out ReadOnlySpan<byte> line)
    {
        var at = head.IndexOf("\r\n"u8);
        line = at < 0 ? head : head[..at];
        head = at < 0 ? default : head[(at + 2)..];
        return !line.IsEmpty;
    }

    static bool HasToken(ReadOnlySpan<byte> value, ReadOnlySpan<byte> token)
    {
        foreach (var part in value.Split((byte)','))
            if (Ascii.EqualsIgnoreCase(value[part].Trim(" \t"u8), token))
                return true;
        return false;
    }

    // What came behind the request, and then the rest of the stream.
    sealed class Rest(Stream inner, byte[] rest) : LinkedStream(inner)
    {
        int taken;

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            var length = Math.Min(rest.Length - taken, buffer.Length);
            if (length == 0)
                return Inner.ReadAsync(buffer, cancellationToken);
            rest.AsMemory(taken, length).CopyTo(buffer);
            taken += length;
            return new ValueTask<int>(length);
        }
    }
}
