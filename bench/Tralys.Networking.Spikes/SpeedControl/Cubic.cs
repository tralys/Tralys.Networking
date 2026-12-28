using Tralys.Networking.Spikes.Engine;

namespace Tralys.Networking.Spikes.SpeedControl;

sealed class Cubic(long rateCap, KeptWindow? kept = null) : Controller
{
    const double C = 0.4;
    const double Beta = 0.7;
    const int Datagram = SpikeEngine.Datagram;

    double window;
    double threshold;
    long roundTrip;
    long blockedAt;
    long recoveryFrom;
    double highest;
    double prior;
    double estimate;
    double toHighest;
    long epoch;
    long idleFrom;
    Before before;
    long firstLost;
    int unfound;
    double beforeTrial;

    readonly record struct Before(
        double Window,
        double Threshold,
        double Highest,
        double ToHighest,
        double Estimate,
        double Prior,
        long Epoch,
        long RecoveryFrom
    );

    public override long Window => (long)window;

    public override long Rate
    {
        get
        {
            var gain = window < threshold ? 2.0 : 1.25;
            var rate = gain * window * Clock.Second / Math.Max(roundTrip, Clock.Millisecond);
            return Math.Max(1, (long)(rateCap > 0 ? Math.Min(rate, rateCap) : rate));
        }
    }

    public override long Burst => 10 * Datagram;

    public override void Reset(long now)
    {
        window = 10 * Datagram;
        threshold = double.PositiveInfinity;
        roundTrip = 333 * Clock.Millisecond;
        blockedAt = -Clock.Never;
        recoveryFrom = -1;
        highest = prior = estimate = toHighest = 0;
        epoch = idleFrom = -1;
        kept?.Reset(now);
    }

    public override void OnSent(SpikeEngine engine, long order, long now)
    {
        if (
            engine.HasData
            && engine.InFlight + Datagram + engine.Unsent + engine.QueuedAgain > window
        )
            blockedAt = now;
        kept?.OnSent(order);
        if (kept?.HasSentTrial(now) == true)
            window = Math.Min(window, beforeTrial);
    }

    public override void OnAck(
        SpikeEngine engine,
        ReadOnlySpan<Settled> acked,
        long sample,
        long now
    )
    {
        roundTrip = engine.SmoothedRoundTrip;
        var wasTrying = IsOnTrial;
        kept?.OnAck(acked, now);
        if (sample > 0)
            kept?.OnRoundTrip(engine.AdjustedRoundTrip, roundTrip, now);
        if (wasTrying && !IsOnTrial)
            EndTrial(now);
        var limited = !IsOnTrial && IsHeldBack(now);
        foreach (var packet in acked)
        {
            if (packet.Time <= recoveryFrom)
                continue;
            if (!limited)
            {
                if (idleFrom < 0)
                    idleFrom = now;
                continue;
            }
            if (idleFrom >= 0)
            {
                if (epoch >= 0)
                    epoch += now - idleFrom;
                idleFrom = -1;
            }
            if (window < threshold)
                window += packet.Size;
            else
                Grow(packet.Size, now);
        }
    }

    bool IsOnTrial => kept is { IsTrying: true };

    bool IsHeldBack(long now) => now - blockedAt <= roundTrip + (25 * Clock.Millisecond);

    bool GoesOnTrial(bool wasTrying, long now)
    {
        if (IsOnTrial)
            return true;
        if (wasTrying)
            EndTrial(now);
        else if (IsHeldBack(now) && kept?.TryFaster(window, now) == true)
        {
            beforeTrial = window;
            window *= 2;
            recoveryFrom = now;
            epoch = idleFrom = -1;
            unfound = 0;
            return true;
        }
        return false;
    }

    void EndTrial(long now)
    {
        window = Math.Max(Math.Min(window, beforeTrial), kept?.Floor(now) ?? 0);
        threshold = window;
        epoch = -1;
    }

    public override void OnFound(long order)
    {
        kept?.OnFound(order);
        if (unfound == 0 || order < firstLost || --unfound > 0 || window > before.Window)
            return;
        (window, threshold, highest, toHighest, estimate, prior, epoch, recoveryFrom) = before;
    }

    void Grow(int size, long now)
    {
        if (epoch < 0)
        {
            epoch = now;
            toHighest = window < highest ? Math.Cbrt((highest - window) / Datagram / C) : 0;
            highest = Math.Max(highest, window);
            estimate = window;
        }
        var t = (now - epoch) / (double)Clock.Second;
        estimate +=
            (estimate >= prior ? 1 : 3 * (1 - Beta) / (1 + Beta)) * Datagram * size / window;
        if ((C * Math.Pow(t - toHighest, 3) * Datagram) + highest < estimate)
        {
            window = Math.Max(window, estimate);
            return;
        }
        var ahead = t + (roundTrip / (double)Clock.Second) - toHighest;
        var target = (C * ahead * ahead * ahead * Datagram) + highest;
        window += (Math.Min(Math.Max(target, window), 1.5 * window) - window) * size / window;
    }

    public override void OnLost(
        SpikeEngine engine,
        ReadOnlySpan<Settled> lost,
        bool persistent,
        long now
    )
    {
        var wasTrying = IsOnTrial;
        kept?.OnLost(lost, now);
        if (!persistent && GoesOnTrial(wasTrying, now))
            return;
        if (lost[^1].Time > recoveryFrom)
        {
            before = new Before(
                window,
                threshold,
                highest,
                toHighest,
                estimate,
                prior,
                epoch,
                recoveryFrom
            );
            firstLost = lost[0].Order;
            unfound = 0;
            recoveryFrom = now;
            prior = window;
            highest = window < highest ? window * (1 + Beta) / 2 : window;
            var floor = kept is null ? 0 : Math.Min(kept.Floor(now), window);
            window = Math.Max(Math.Max(window * Beta, 2 * Datagram), floor);
            threshold = window;
            epoch = idleFrom = -1;
        }
        unfound += lost.Length;
        if (persistent)
        {
            unfound = 0;
            window = 2 * Datagram;
            recoveryFrom = -1;
            epoch = -1;
        }
    }
}

sealed class Unlimited : Controller
{
    public override long Window => 10 << 20;
    public override long Rate => 0;
    public override long Burst => 0;

    public override void Reset(long now) { }

    public override void OnSent(SpikeEngine engine, long order, long now) { }

    public override void OnAck(
        SpikeEngine engine,
        ReadOnlySpan<Settled> acked,
        long sample,
        long now
    ) { }

    public override void OnLost(
        SpikeEngine engine,
        ReadOnlySpan<Settled> lost,
        bool persistent,
        long now
    ) { }
}
