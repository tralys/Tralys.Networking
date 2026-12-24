namespace Tralys.Networking.Boundary;

// Readings for the application. Nothing here is decided by them, so a stale one does no harm.
[FramePath]
internal sealed class LinkGauges
{
    long roundTrip;
    long sent;
    long lost;
    bool isOnUdp;

    public long RoundTrip => Volatile.Read(ref roundTrip);
    public long Sent => Volatile.Read(ref sent);
    public long Lost => Volatile.Read(ref lost);
    public bool IsOnUdp => Volatile.Read(ref isOnUdp);

    public void Set(long measured, long packets, long lostPackets, bool isUdp)
    {
        Volatile.Write(ref roundTrip, measured);
        Volatile.Write(ref sent, packets);
        Volatile.Write(ref lost, lostPackets);
        Volatile.Write(ref isOnUdp, isUdp);
    }
}
