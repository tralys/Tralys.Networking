using System.Net.Sockets;

namespace Tralys.Networking.Udp;

// A UDP port that never waits.
internal interface IUdpPort : IDisposable
{
    int Port { get; }

    // It hears nobody any more, or not everybody it was opened for, and never will again.
    bool IsDead { get; }

    bool Wait(int microseconds);

    // False when nothing is there. An empty packet stands for a report that means nothing.
    bool TryReceive(Span<byte> target, out int length, out NetAddress sender);

    // `run` holds packets of full size for one address, and only the last may be shorter. Says why the system refused any of them, and those are lost.
    SocketError Send(ReadOnlySpan<byte> run, NetAddress target);
}
