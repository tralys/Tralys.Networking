using Tralys.Networking.Boundary;
using Tralys.Networking.Endpoints;

namespace Tralys.Networking;

/// <summary>Names a connection for as long as its server or client lives.</summary>
/// <param name="Value">A number that server or client never gives twice. The two ends of a connection have different ones.</param>
public readonly record struct ConnectionId(long Value);

/// <summary>How to close a connection.</summary>
public enum CloseMode
{
    /// <summary>Everything appended is delivered first. What has not arrived ten seconds after the close is lost, or ten seconds after the login where that ends later.</summary>
    Drain,

    /// <summary>At once. What has not arrived yet is lost.</summary>
    Abort,
}

/// <summary>Why a connection ended.</summary>
public enum DownCause
{
    /// <summary>This side closed it, with the reason it gave.</summary>
    Local,

    /// <summary>The other side closed it, with the reason it gave.</summary>
    PeerReason,

    /// <summary>The other side was silent for too long, or a login took too long.</summary>
    Timeout,

    /// <summary>The link ended without a word.</summary>
    Lost,

    /// <summary>The server refused the login.</summary>
    Refused,

    /// <summary>More was waiting to be sent than the connection, or the whole server, may hold.</summary>
    Overflow,

    /// <summary>One side broke the protocol, or failed.</summary>
    Fault,

    /// <summary>The server no longer knows the connection: it restarted, or let go of it long ago. Nothing is wrong with the network, so logging in again may work at once. Only a client on UDP hears this, and only of a server with a <see cref="NetServerOptions.ResetKey"/>.</summary>
    Forgotten,
}

/// <summary>The library's own reasons for closing. An application's reasons stay below <see cref="First"/>.</summary>
public static class NetReason
{
    /// <summary>The first number an application may not use.</summary>
    public const uint First = 0xFFFF_0000;

    /// <summary>More was waiting to be sent than may wait.</summary>
    public const uint Overflow = 0xFFFF_0001;

    /// <summary>A message was over the receiver's limit, which at a server is <see cref="NetServerOptions.BeforeLogin"/>'s until it has admitted the client.</summary>
    public const uint MessageTooLarge = 0xFFFF_0002;

    /// <summary>The connection sent as many packets as its key may protect.</summary>
    public const uint NumbersExhausted = 0xFFFF_0003;

    /// <summary>One side failed while serving the connection, or broke the protocol. When it is this side that failed, the other hears so on UDP, and elsewhere <see cref="DownCause.Lost"/>.</summary>
    public const uint Fault = 0xFFFF_0004;

    /// <summary>Nothing was heard for too long.</summary>
    public const uint SilentTooLong = 0xFFFF_0005;

    /// <summary>The login ended before both sides agreed on how to go on.</summary>
    public const uint LoginEnded = 0xFFFF_0006;

    /// <summary>The client's version or fingerprints are not the server's.</summary>
    public const uint Outdated = 0xFFFF_0007;
}

/// <summary>How a connection is doing. It counts from the login on, and on UDP the packets that tried the way are among them.</summary>
public readonly record struct LinkStats
{
    /// <summary>The smoothed round trip, or zero before the first is known.</summary>
    public TimeSpan RoundTrip { get; init; }

    /// <summary>The shortest one on the path in use, or zero before the first is known. What <see cref="RoundTrip"/> is above it, packets spend waiting somewhere.</summary>
    public TimeSpan LowestRoundTrip { get; init; }

    /// <summary>How far round trips stray from <see cref="RoundTrip"/> on average, or zero before the first is known.</summary>
    public TimeSpan RoundTripVariation { get; init; }

    /// <summary>Bytes appended and not sent yet.</summary>
    public long Unsent { get; init; }

    /// <summary>Bytes appended and not known to have arrived, the unsent ones included.</summary>
    public long Unacknowledged { get; init; }

    /// <summary>Packets sent over UDP.</summary>
    public long PacketsSent { get; init; }

    /// <summary>How many of them count as lost. One that turns up late no longer does.</summary>
    public long PacketsLost { get; init; }

    /// <summary>Packets received over UDP.</summary>
    public long PacketsReceived { get; init; }

    /// <summary>How many more the other side sent that have not arrived, judging by the numbers that are missing. An estimate: it leaves some numbers out on purpose, about one in 256, and that share is taken off. So it says little before a thousand have been received.</summary>
    public long PacketsMissed { get; init; }

    /// <summary>Bytes sent: whole UDP packets, or off UDP what the link was given to carry.</summary>
    public long BytesSent { get; init; }

    /// <summary>Bytes received, counted the same way.</summary>
    public long BytesReceived { get; init; }

    /// <summary>The most bytes a second that it lets itself send now, judging by what the path has carried and lost. It rises only while more waits than may leave, up to 1 MiB. Zero off UDP, where the system decides.</summary>
    public long SendRate { get; init; }

    /// <summary>How often losses made it send more slowly. One where every packet turned up after all no longer counts.</summary>
    public long Slowdowns { get; init; }

    /// <summary>How long a message appended now waits before it is sent, at <see cref="SendRate"/>. Zero off UDP, where nobody can tell.</summary>
    public TimeSpan QueueTime =>
        SendRate > 0 ? TimeSpan.FromSeconds((double)Unsent / SendRate) : TimeSpan.Zero;

    /// <summary>Whether it runs over UDP rather than the link it logged in on.</summary>
    public bool IsOnUdp { get; init; }
}

/// <summary>One reliable, ordered stream of messages each way. Only the loop's thread may use it, but for <see cref="Close"/>, <see cref="IsOpen"/> and <see cref="Stats"/>, which any thread may.</summary>
public sealed class Connection
{
    readonly LoopSide<Hardware> loop;
    readonly LoopThread thread;
    readonly long admittedCap;
    readonly Admission? admission;

    internal Connection(
        ConnectionId id,
        Link<Hardware> link,
        LoopSide<Hardware> loop,
        LoopThread thread,
        long admittedCap,
        Admission? admission
    )
    {
        (Id, Link, this.loop, this.thread) = (id, link, loop, thread);
        (this.admittedCap, this.admission) = (admittedCap, admission);
        link.Owner = this;
    }

    internal Link<Hardware> Link { get; }

    internal bool IsOf(LoopSide<Hardware> endpoint) => loop == endpoint;

    // What the client said in its hello, handed out with Up.
    internal byte[] Hello { get; set; } = [];
    internal string RefusalText { get; set; } = "";

    /// <summary>At a server that asks for certificates, the DNS name in the client's. Otherwise null.</summary>
    public string? CertifiedName { get; internal init; }

    /// <summary>Tells it from every other connection of the same server or client.</summary>
    public ConnectionId Id { get; }

    /// <summary>How long nothing may be heard before the connection is Down: at a server its <see cref="NetServerOptions.SilenceLimit"/>, at its client five seconds more, so that the server has let go by the time the client logs in again. A client whose machine slept for longer than the server waits is Down within seconds of waking, unless the server still answers. A client learns it from its server during the login, and it is zero until then.</summary>
    public TimeSpan SilenceLimit { get; internal set; }

    /// <summary>At a server, the UDP port its client was told to try, or 0 when it was offered none. The client is on UDP only if <see cref="LinkStats.IsOnUdp"/> says so: a port that none of those offered it get through to is closed somewhere on the way. At a client always 0.</summary>
    public ushort OfferedUdpPort { get; internal set; }

    /// <summary>For the application's own use. The library never looks at it.</summary>
    public object? Tag { get; set; }

    /// <summary>Where the other side is, as of the last event received for this connection. Nothing at a client that came over a WebSocket.</summary>
    public NetAddress RemoteAddress => Link.AddressSeen?.Address ?? default;

    /// <summary>Whether what is sent waits to be acknowledged for longer than the way there and back explains, by over half a second and over three round trips. Changes only as <see cref="ReceivedKind.Behind"/> or <see cref="ReceivedKind.CaughtUp"/> is received.</summary>
    public bool IsBehind => Link.IsBehind;

    /// <summary>Whether nothing has been heard from the other side for a while, see <see cref="NetTiming.SilentAfter(TimeSpan)"/>. Changes only as <see cref="ReceivedKind.Silent"/> or <see cref="ReceivedKind.Heard"/> is received.</summary>
    public bool IsSilent => Link.IsSilent;

    /// <summary>True from when <see cref="ReceivedKind.Up"/> is received until this side closes it or <see cref="ReceivedKind.Down"/> is received.</summary>
    public bool IsOpen =>
        Link is { IsUp: true, Ending: LinkEnding.Open }
        && Hardware.Read(ref Link.FromAnyone.Close) == 0;

    /// <summary>How many bytes may be added without lengthening the queue, for work that can wait. <see cref="int.MaxValue"/> when one item of any size may go.</summary>
    public int Room => Link.Room;

    /// <summary>How it is doing.</summary>
    public LinkStats Stats
    {
        get
        {
            var gauges = Link.Gauges;
            // In this order, or another thread could see more sent than was appended.
            var released = Hardware.Read(ref Link.FromWorker.Released);
            var sent = Hardware.Read(ref Link.FromWorker.Sent);
            var appended = Link.Appended;
            return new LinkStats
            {
                RoundTrip = TimeSpan.FromMicroseconds(gauges.RoundTrip),
                LowestRoundTrip = TimeSpan.FromMicroseconds(gauges.LowestRoundTrip),
                RoundTripVariation = TimeSpan.FromMicroseconds(gauges.Variation),
                Unsent = appended - sent,
                Unacknowledged = appended - released,
                PacketsSent = gauges.Sent,
                PacketsLost = gauges.Lost,
                PacketsReceived = gauges.Received,
                PacketsMissed = gauges.Missed,
                BytesSent = gauges.BytesSent,
                BytesReceived = gauges.BytesReceived,
                SendRate = gauges.SendRate,
                Slowdowns = gauges.Slowdowns,
                IsOnUdp = gauges.IsOnUdp,
            };
        }
    }

    /// <summary>Says that the application knows this client. Until then it has <see cref="NetServerOptions.BeforeLogin"/>'s limits and one of <see cref="NetServerOptions.NotLoggedIn"/>'s places, which it may lose to a newcomer. At a client this does nothing.</summary>
    /// <exception cref="InvalidOperationException">The loop is another thread's.</exception>
    public void Admit()
    {
        thread.Check();
        Link.Admit(admittedCap);
        admission?.Admit();
    }

    /// <summary>Whether a message can be appended now without any connection being closed for it. An application that asks before each <see cref="Append"/>, and leaves out or keeps back what does not fit, loses nobody to <see cref="DownCause.Overflow"/>. The less is left of <see cref="NetServerOptions.SendMemory"/>, the less of it one connection may hold: those that take nothing are refused first, and the others go on.</summary>
    /// <param name="length">How long the message is, in bytes.</param>
    /// <returns>False also when the connection is closed.</returns>
    /// <exception cref="InvalidOperationException">The loop is another thread's.</exception>
    public bool Fits(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        thread.Check();
        return loop.Fits(Link, length);
    }

    /// <summary>Copies a message into the queue. It leaves with the next flush. Never waits.</summary>
    /// <param name="message">At most the other side's <see cref="NetLimits.LargestMessage"/>, or that side closes the connection. A client that has not heard from the server's application yet may not be admitted, and keeps to <see cref="NetServerOptions.BeforeLogin"/>'s.</param>
    /// <returns>False when the connection is closed, or is closed now because <see cref="NetLimits.Queue"/> or <see cref="NetServerOptions.SendMemory"/> has no room for the message, which <see cref="Fits"/> says beforehand.</returns>
    /// <exception cref="InvalidOperationException">The loop is another thread's.</exception>
    public bool Append(scoped ReadOnlySpan<byte> message)
    {
        thread.Check();
        return loop.AppendMessage(Link, message);
    }

    /// <summary>Closes it, from any thread. From the loop's thread a drain covers everything appended, from another only what was flushed. What the other side sent before may still be received, and <see cref="ReceivedKind.Down"/> comes last. Closing again keeps the first reason, and an abort cuts a drain short.</summary>
    /// <param name="reason">A number for the other side, below <see cref="NetReason.First"/>.</param>
    /// <param name="mode">Whether to deliver what is queued first.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="reason"/> is one of the library's own.</exception>
    public void Close(uint reason, CloseMode mode)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(reason, NetReason.First);
        var word = mode == CloseMode.Drain ? CloseWord.Drain(reason) : CloseWord.Abort(reason);
        if (thread.IsHere)
            loop.Close(Link, word);
        else
            Link.RequestClose(word);
    }
}
