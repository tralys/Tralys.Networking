using Tralys.Networking.Spikes.Engine;

namespace Tralys.Networking.Spikes.SpeedControl;

// A policer keeps dropping and a fade does it once, so the worst moment is left out of the count.
// A queue lifts every round trip together; varying delay makes neighbours differ, so only that widens the limit.
class JitterAware(
    int lossLimit,
    long fade,
    double gain,
    int recentSlots,
    long holdOff,
    int holdRoundTrips,
    long lossCounts,
    int least,
    bool hearsFound,
    bool countsSettled
) : KeptWindow
{
    const int LowSlots = 10;
    protected readonly SlidingLowest low = new(LowSlots);
    protected readonly SlidingLowest recent = new(recentSlots);
    long previous;
    double variation;
    protected long fullUntil;
    protected long policedAt;
    protected long smoothed;

    protected override bool CountsOnlySettled => countsSettled;
    protected override int Least => least * SpikeEngine.Datagram;

    public override void OnFound(long order)
    {
        if (!hearsFound)
            return;
        base.OnFound(order);
        if (SentAt(order) > policedAt)
            return;
        fullUntil = -1;
        foreach (var (sentAt, lostAt) in Losses())
        {
            if (sentAt > policedAt || !IsPoliced(sentAt))
                continue;
            Pause(sentAt, lostAt);
            return;
        }
    }

    public override void OnLost(ReadOnlySpan<Settled> lost, long now)
    {
        base.OnLost(lost, now);
        var newest = lost[^1].Time;
        if (!IsPoliced(newest))
            return;
        BeforePause(now);
        Pause(newest, now);
    }

    protected virtual void BeforePause(long now) { }

    protected virtual double LostAnyway(int packets) => 0;

    protected void Pause(long sentAt, long now)
    {
        policedAt = sentAt;
        fullUntil = now + Math.Max(holdOff, holdRoundTrips * smoothed);
    }

    bool IsPoliced(long at) =>
        LostOfLast > lossLimit
        && LostOutside(fade, at - lossCounts, at, out var sent) > lossLimit + LostAnyway(sent);

    public override void Reset(long now)
    {
        base.Reset(now);
        low.Reset(now);
        recent.Reset(now);
        previous = 0;
        variation = 0;
        smoothed = 0;
        fullUntil = -1;
    }

    public override void OnRoundTrip(long sample, long smoothed, long now)
    {
        this.smoothed = smoothed;
        if (previous > 0)
            variation += (Math.Abs(sample - previous) - variation) / 16;
        previous = sample;
        low.Add(sample, Clock.Second, now);
        recent.Add(sample, smoothed, now);
    }

    public override long Floor(long now)
    {
        return now <= fullUntil || low.Value == Clock.Never || HasQueue ? 0 : FloorFor(low.Value);
    }

    protected bool HasQueue =>
        recent.Value - low.Value
        > Math.Max((low.Value * QueueShare) + (5 * Clock.Millisecond), gain * variation);

    protected virtual double QueueShare => 0.1;
}

sealed class SlidingLowest(int slots)
{
    readonly long[] lowest = new long[slots];
    int current;
    long began;

    public long Value { get; private set; } = Clock.Never;

    public void Reset(long now)
    {
        Array.Fill(lowest, Clock.Never);
        Value = Clock.Never;
        began = now;
    }

    public void Add(long sample, long slot, long now)
    {
        if (now - began >= slot)
        {
            current = (current + 1) % lowest.Length;
            lowest[current] = sample;
            began = now;
            Value = Clock.Never;
            foreach (var value in lowest)
                Value = Math.Min(Value, value);
            return;
        }
        lowest[current] = Math.Min(lowest[current], sample);
        Value = Math.Min(Value, sample);
    }
}
