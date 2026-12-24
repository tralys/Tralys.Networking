using Tralys.Networking.Boundary;
using Tralys.Networking.Packets;

namespace Tralys.Networking;

/// <summary>What one connection may hold.</summary>
/// <param name="Window">How many bytes the other side may send ahead of what has been read here. It holds the largest message, its length and a quarter of itself.</param>
/// <param name="LargestMessage">The largest message taken from the other side, in bytes. A larger one closes the connection with <see cref="NetReason.MessageTooLarge"/>.</param>
/// <param name="Queue">How many bytes appended here may wait to be sent and acknowledged. One more closes the connection with <see cref="NetReason.Overflow"/>.</param>
public readonly record struct NetLimits(int Window, int LargestMessage, int Queue)
{
    internal int GapLimit => (Window / ShortPacket.Datagram) + 2;

    internal int LimitStep => Math.Max(1, Window / 4);

    internal void Validate(string name)
    {
        if (LargestMessage < 0)
            throw new ArgumentException(
                $"{name}: {nameof(LargestMessage)} {LargestMessage} is below zero",
                name
            );
        var framed = (long)LargestMessage + Varint.Size(LargestMessage);
        if (Window < framed + LimitStep)
            throw new ArgumentException(
                $"{name}: {nameof(Window)} {Window} cannot hold the largest message, its length and a quarter of itself",
                name
            );
        if (Queue < framed + (2 * Block.Size))
            throw new ArgumentException(
                $"{name}: {nameof(Queue)} {Queue} cannot hold the largest message, its length and two blocks",
                name
            );
    }
}

/// <summary>How many may be connected without having logged in.</summary>
/// <param name="InAll">Everywhere together.</param>
/// <param name="PerNetwork">From one IPv4 /24 or IPv6 /48, once half of <paramref name="InAll"/> are taken.</param>
/// <param name="PerSubscriber">From one IPv4 address or IPv6 /64, once half of <paramref name="InAll"/> are taken.</param>
public readonly record struct GateLimits(int InAll, int PerNetwork, int PerSubscriber);
