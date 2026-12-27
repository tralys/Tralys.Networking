using Tralys.Networking.Boundary;
using Tralys.Networking.Endpoints;

namespace Tralys.Networking;

/// <summary>What was received.</summary>
public enum ReceivedKind
{
    /// <summary>The connection is ready. A server finds the hello's application bytes with it, and calls <see cref="Connection.Admit"/> once it knows the client.</summary>
    Up,

    /// <summary>A message.</summary>
    Message,

    /// <summary>Nothing has been heard for a while. The connection looks for another way, and may still end.</summary>
    Silent,

    /// <summary>The other side is heard again.</summary>
    Heard,

    /// <summary>The other side takes what it is sent too late, see <see cref="Connection.IsBehind"/>. An application may send less.</summary>
    Behind,

    /// <summary>It has caught up.</summary>
    CaughtUp,

    /// <summary>The other side is reached at another address now, <see cref="Connection.RemoteAddress"/>.</summary>
    AddressChanged,

    /// <summary>The connection is over. Nothing more comes for it.</summary>
    Down,
}

/// <summary>One thing received. Its bytes are valid until the next is asked for.</summary>
public readonly ref struct Received
{
    /// <summary>What it is.</summary>
    public ReceivedKind Kind { get; internal init; }

    /// <summary>The connection it came on.</summary>
    public Connection Connection { get; internal init; }

    /// <summary>The message, or the hello's application bytes with <see cref="ReceivedKind.Up"/> at a server.</summary>
    public ReadOnlySpan<byte> Bytes { get; internal init; }

    /// <summary>With <see cref="ReceivedKind.Message"/>: when it was complete, as a timestamp of the options' time provider.</summary>
    public long ArrivedAt { get; internal init; }

    /// <summary>With <see cref="ReceivedKind.Down"/>: what ended the connection.</summary>
    public DownCause Cause { get; internal init; }

    /// <summary>With <see cref="ReceivedKind.Down"/>: the reason given, an application's or one of <see cref="NetReason"/>.</summary>
    public uint Reason { get; internal init; }

    /// <summary>With <see cref="ReceivedKind.Down"/> at a client whose login failed: what the server said when it refused, or what went wrong on the way there. Otherwise empty. For a person to read.</summary>
    public string Text { get; internal init; }

    internal CloseWord Why { get; init; }
    internal History? History { get; init; }

    /// <summary>With <see cref="ReceivedKind.Down"/>: what the connection decided while it lasted, for a person to read: why it stayed on TLS, when it fell silent, where it looked for another path, why it sent more slowly, and what ended it, with the protocol's own code. One line each, the oldest first, with the seconds left until the end. While this process stood still they do not count. What repeats shares a line, and of a long life only the login and the latest lines are kept. It holds no address and nothing that was sent, so it may be logged. Otherwise empty.</summary>
    /// <returns>The text, written anew by each call.</returns>
    public string DescribeHistory() => History is null ? "" : HistoryText.Of(History, Why);
}
