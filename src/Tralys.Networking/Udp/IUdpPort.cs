namespace Tralys.Networking.Udp;

// A UDP port that never waits.
internal interface IUdpPort : IDisposable
{
    int Port { get; }

    bool Wait(int microseconds);

    // False when nothing is there. An empty packet stands for a report that means nothing.
    bool TryReceive(Span<byte> target, out int length, out NetAddress sender);

    // `run` holds packets of full size for one address, and only the last may be shorter.
    void Send(ReadOnlySpan<byte> run, NetAddress target);
}
