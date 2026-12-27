using Tralys.Networking.Boundary;

namespace Tralys.Networking.Speed;

internal readonly record struct SettledPacket(long Number, long SentAt, int Size);

internal abstract class SpeedControl
{
    Pacer pacer = new();

    public History? History { get; set; }

    public abstract long Window { get; }
    public abstract long BytesPerSecond { get; }
    protected abstract long Burst { get; }

    public long OpensAt => pacer.OpensAt(BytesPerSecond);

    // How often losses cut it, but for those that were none.
    public long Slowdowns { get; protected set; }

    // Pacing leaves room above what the window lets through.
    public long RateOver(long roundTrip) =>
        (long)
            Math.Min(
                BytesPerSecond,
                (double)Window * Micros.Second / Math.Max(roundTrip, Micros.Millisecond)
            );

    // The session goes on over another path, and `roundTrip` says what is known of that one.
    public virtual void Reset(RoundTrip roundTrip, long now) => pacer = new Pacer();

    // `inFlight` includes this packet.
    public virtual void OnSent(int size, long inFlight, long now) =>
        pacer.OnSent(size, BytesPerSecond, Burst, now);

    public abstract void OnAcknowledged(
        ReadOnlySpan<SettledPacket> packets,
        RoundTrip roundTrip,
        bool isSampled,
        long now
    );

    public abstract void OnLost(ReadOnlySpan<SettledPacket> packets, bool isPersistent, long now);

    // A packet declared lost was acknowledged after all.
    public virtual void OnFound(long number) { }

    // More data waits than the window has room for.
    public virtual void OnHeldBack(long now) { }
}
