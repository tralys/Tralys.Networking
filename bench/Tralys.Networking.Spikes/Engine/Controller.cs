namespace Tralys.Networking.Spikes.Engine;

readonly record struct Settled(long Number, long Order, long Time, int Size);

abstract class Controller
{
    public abstract long Window { get; }

    public abstract long Rate { get; }

    public abstract long Burst { get; }

    public abstract void Reset(long now);

    public abstract void OnSent(SpikeEngine engine, long order, long now);

    public abstract void OnAck(
        SpikeEngine engine,
        ReadOnlySpan<Settled> acked,
        long roundTrip,
        long now
    );

    // A packet declared lost has been acknowledged after all.
    public virtual void OnFound(long order) { }

    public abstract void OnLost(
        SpikeEngine engine,
        ReadOnlySpan<Settled> lost,
        bool persistent,
        long now
    );
}
