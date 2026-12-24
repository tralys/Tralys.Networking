using Tralys.Networking.Packets;

namespace Tralys.Networking.Speed;

// Counts what was sent too early in bytes: in time it would be paid back at the speed of then, however much faster the link is by now.
[FramePath]
internal struct Pacer()
{
    const int LeastCharge = 256;
    const int MostOwed = ShortPacket.Datagram;

    // Below zero for what may still leave in one burst.
    double owed = double.NegativeInfinity;
    long sentAt;

    public readonly long OpensAt(long bytesPerSecond) =>
        double.IsInfinity(owed)
            ? -Micros.Never
            : sentAt + (long)Math.Ceiling(owed * Micros.Second / bytesPerSecond);

    // Pings and probes do not wait for it, and could owe more and more on a slow link.
    public void OnSent(int bytes, long bytesPerSecond, long burst, long now)
    {
        var charge = Math.Max(bytes, LeastCharge);
        var paid = (double)(now - sentAt) * bytesPerSecond / Micros.Second;
        owed = Math.Min(Math.Max(owed - paid, charge - burst) + charge, MostOwed);
        sentAt = now;
    }
}
