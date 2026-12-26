using Tralys.Networking.Spikes.Engine;

namespace Tralys.Networking.Spikes.SpeedControl;

// What looks like a policer may be a link that loses packets at any speed. A trial at twice the speed tells, and there the window is kept, though lower.
sealed class LossAware()
    : JitterAware(
        MostLost,
        100 * Clock.Millisecond,
        gain: 4,
        recentSlots: 2,
        3 * Clock.Second,
        holdRoundTrips: 75,
        Clock.Second,
        least: 16,
        hearsFound: true,
        countsSettled: true
    )
{
    const int MostLost = 5;
    const long LossyFor = 30 * Clock.Second;
    const long ProvenFor = 10 * Clock.Second;

    SpeedTrial trial = new();
    double lossyUpTo;
    double tried;
    long lossyUntil;
    long provesAgainAt;

    long Kept =>
        low.Value == Clock.Never ? 0
        : lossyUpTo == 0 ? FloorFor(low.Value)
        : Math.Clamp(
            300_000 * low.Value / Clock.Second,
            10 * SpikeEngine.Datagram,
            64 * SpikeEngine.Datagram
        );

    public override bool IsTrying => trial.IsRunning;

    protected override double QueueShare => lossyUpTo > 0 ? 0 : base.QueueShare;

    public override void Reset(long now)
    {
        base.Reset(now);
        trial = new SpeedTrial();
        lossyUpTo = 0;
    }

    public override void OnAck(ReadOnlySpan<Settled> acked, long now)
    {
        base.OnAck(acked, now);
        foreach (var packet in acked)
            Count(packet, isLost: false, now);
    }

    public override void OnLost(ReadOnlySpan<Settled> lost, long now)
    {
        foreach (var packet in lost)
            Count(packet, isLost: true, now);
        if (LostOfLast > MostLost)
            lossyUntil = now + LossyFor;
        else if (lossyUpTo > 0 && now > lossyUntil)
            (lossyUpTo, trial) = (0, new SpeedTrial());
        base.OnLost(lost, now);
    }

    protected override void BeforePause(long now)
    {
        if (lossyUpTo > 0)
            trial.Fail(smoothed, now);
        else if (now > fullUntil && !trial.IsRunning)
            trial.Await(smoothed, now);
        lossyUpTo = 0;
    }

    protected override double LostAnyway(int packets) =>
        lossyUpTo > 0 ? trial.MostLostOf(packets) : 0;

    public override bool TryFaster(double window, long now)
    {
        var isWanted =
            lossyUpTo > 0
                ? lossyUpTo < Kept || now >= provesAgainAt
                : now <= fullUntil && window < Kept && trial.MayBegin(now);
        if (!isWanted || trial.IsRunning || HasQueue)
            return false;
        trial.Begin(now);
        tried = 2 * window;
        provesAgainAt = now + ProvenFor;
        return true;
    }

    public override bool HasSentTrial(long now) => trial.OnSent(smoothed, now);

    void Count(Settled packet, bool isLost, long now)
    {
        var result = trial.Count(packet, isLost);
        if (result == TrialResult.None)
            return;
        var isPoliced = result == TrialResult.Policed;
        if (isPoliced || (HasQueue && lossyUpTo == 0))
            trial.Fail(smoothed, now);
        else
            trial.Stop();
        if (isPoliced && lossyUpTo > 0)
        {
            lossyUpTo = 0;
            Pause(packet.Time, now);
        }
        else if (result == TrialResult.Lossy && !HasQueue)
        {
            lossyUpTo = Math.Max(lossyUpTo, tried);
            lossyUntil = now + LossyFor;
            fullUntil = policedAt = -1;
        }
    }

    public override long Floor(long now) =>
        now <= fullUntil || HasQueue ? 0
        : lossyUpTo > 0 ? (long)Math.Min(Kept, lossyUpTo)
        : Kept;
}
