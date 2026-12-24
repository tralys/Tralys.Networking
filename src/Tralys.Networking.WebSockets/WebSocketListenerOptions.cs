using System.Net;

namespace Tralys.Networking.WebSockets;

/// <summary>How a <see cref="WebSocketListener"/> is set up. It speaks plain HTTP: the proxy in front of it ends TLS.</summary>
public sealed record WebSocketListenerOptions
{
    /// <summary>Where the proxy finds it. Port 0 takes any free one.</summary>
    public required IPEndPoint Listen { get; init; }

    /// <summary>The one path it answers on, as a request names it: from the slash on, escaped, and in the same case. A query behind it is ignored.</summary>
    public required string Path { get; init; }

    /// <summary>The sites whose pages may connect, each as a browser names it, such as <c>https://example.com</c>: no slash at the end, and a port only where it is not the scheme's own. Empty unless set, and then no browser gets in. A request that names no site does not come from a page, and always may.</summary>
    public IReadOnlyCollection<string> AllowedOrigins { get; init; } = [];

    /// <summary>Whether the last entry of <c>X-Forwarded-For</c> is the client's address. Only where nobody but the proxy can reach the port. False unless set, and then everybody behind one proxy counts as one address towards <see cref="NetServerOptions.Handshaking"/> and <see cref="NetServerOptions.NotLoggedIn"/>.</summary>
    public bool TrustsForwardedFor { get; init; }

    /// <summary>With <see cref="TrustsForwardedFor"/>: how many connections may be waiting at once for the request that names their client, 1,024 unless set. Without it a connection counts from the start as one of the server's <see cref="NetServerOptions.Handshaking"/>.</summary>
    public int MostOpening { get; init; } = 1_024;
}
