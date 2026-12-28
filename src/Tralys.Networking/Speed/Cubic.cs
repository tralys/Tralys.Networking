using Tralys.Networking.Boundary;
using Tralys.Networking.Packets;

namespace Tralys.Networking.Speed;

// CUBIC (RFC 9438) in bytes. Its names: `peak` is W_max, `untilPeak` K, `renoWindow` W_est and `beforeCut` cwnd_prior.
[FramePath]
internal sealed class Cubic(long mostBytesPerSecond, KeptWindow? kept) : SpeedControl
{
    const double C = 0.4;
    const double Beta = 0.7;
    const double RenoGain = 3 * (1 - Beta) / (1 + Beta);
    const int Datagram = ShortPacket.Datagram;
    const int FirstWindow = 10 * Datagram;
    const int LeastWindow = 2 * Datagram;
    const double SlowStartGain = 2;
    const double Gain = 1.25;

    double window = FirstWindow;
    double threshold = double.PositiveInfinity;
    double peak;
    double untilPeak;
    double renoWindow;
    double beforeCut;
    Before undone;
    int stillLost;
    long firstLost;
    RoundTrip roundTrip = new();
    long growingSince = -1;
    long grewAt;
    long filledAt = -Micros.Never;
    long cutAt = -1;
    long collapsedAt = -1;
    double beforeTrial;

    // What RFC 9438 §4.9.2 has a false cut give back.
    readonly record struct Before(
        double Window,
        double Threshold,
        double Peak,
        double UntilPeak,
        double RenoWindow,
        double BeforeCut,
        long GrowingSince,
        long CutAt,
        long Slowdowns
    );

    public Cubic()
        : this(1 << 20, new KeptWindow()) { }

    public override long Window => (long)window;

    public override long BytesPerSecond =>
        (long)
            Math.Clamp(
                (window < threshold ? SlowStartGain : Gain)
                    * window
                    * Micros.Second
                    / Math.Max(roundTrip.Smoothed, Micros.Millisecond),
                1,
                mostBytesPerSecond
            );

    protected override long Burst => 10 * Datagram;

    public override void Reset(RoundTrip measured, long now)
    {
        base.Reset(measured, now);
        roundTrip = measured;
        window = FirstWindow;
        threshold = double.PositiveInfinity;
        peak = untilPeak = renoWindow = beforeCut = 0;
        growingSince = cutAt = collapsedAt = -1;
        stillLost = 0;
        filledAt = -Micros.Never;
        kept?.Reset(now);
    }

    public override void OnSent(int size, long inFlight, long now)
    {
        base.OnSent(size, inFlight, now);
        if (kept?.OnSent(now) == true)
            window = Math.Min(window, beforeTrial);
        if (inFlight == size)
            SkipIdle(now);
    }

    public override void OnHeldBack(long now) => filledAt = now;

    // Where the most we send at all is what holds the sender back, a window that went on growing would let far too much out once the path slows down.
    bool HoldsBack => window * Micros.Second / roundTrip.Smoothed < Gain * mostBytesPerSecond;

    public override void OnAcknowledged(
        ReadOnlySpan<SettledPacket> packets,
        RoundTrip measured,
        bool isSampled,
        long now
    )
    {
        roundTrip = measured;
        var wasTrying = IsOnTrial;
        kept?.OnAcknowledged(packets, now);
        if (isSampled)
            kept?.OnRoundTrip(measured, now);
        if (wasTrying && !IsOnTrial)
            EndTrial(now);
        if (IsOnTrial || !IsHeldBack(now) || !HoldsBack)
        {
            SkipIdle(now);
            return;
        }
        foreach (var packet in packets)
        {
            if (packet.SentAt <= cutAt)
                continue;
            if (window < threshold)
                window += packet.Size;
            else
                Grow(packet.Size, now);
            grewAt = now;
        }
    }

    public override void OnLost(ReadOnlySpan<SettledPacket> packets, bool isPersistent, long now)
    {
        var wasTrying = IsOnTrial;
        kept?.OnLost(packets, now);
        // Found late, it neither cuts again nor lets an undo bring back the window from before.
        if (packets[^1].SentAt <= collapsedAt)
            return;
        if (isPersistent && wasTrying)
        {
            kept?.StopTrying();
            EndTrial(now);
        }
        else if (!isPersistent && GoesOnTrial(wasTrying, now))
        {
            return;
        }
        var isCut = packets[^1].SentAt > cutAt;
        var windowBefore = window;
        var slowdownsBefore = Slowdowns;
        if (isCut)
        {
            undone = new Before(
                window,
                threshold,
                peak,
                untilPeak,
                renoWindow,
                beforeCut,
                growingSince,
                cutAt,
                slowdownsBefore
            );
            stillLost = 0;
            firstLost = packets[0].Number;
            cutAt = now;
            beforeCut = window;
            peak = window < peak ? window * (1 + Beta) / 2 : window;
            var floor = Math.Min(kept?.Floor(now) ?? 0, window);
            window = Math.Max(Math.Max(window * Beta, LeastWindow), floor);
            threshold = window;
            growingSince = -1;
            // The kept window may have held it where it was.
            if (!isPersistent && window < windowBefore)
            {
                Slowdowns++;
                NoteCut(now);
            }
        }
        stillLost += packets.Length;
        if (!isPersistent)
            return;
        stillLost = 0;
        window = LeastWindow;
        if (window < windowBefore)
            Slowdowns++;
        peak = beforeCut = 0;
        cutAt = growingSince = -1;
        collapsedAt = now;
        History?.Note(Decision.Collapsed, Packets);
    }

    int Packets => (int)(window / Datagram);

    void NoteCut(long now) =>
        History?.Note(
            kept?.SeesPolicer(now) == true ? Decision.CutForPolicer
                : kept?.HasQueue == true ? Decision.CutForQueue
                : Decision.CutForLoss,
            Packets
        );

    bool IsOnTrial => kept is { IsTrying: true };

    bool IsHeldBack(long now) => now - filledAt <= roundTrip.Smoothed + RoundTrip.MaxAckDelay;

    // What a trial loses is what it asks about, and cuts nothing until it has ended.
    bool GoesOnTrial(bool wasTrying, long now)
    {
        if (IsOnTrial)
            return true;
        if (wasTrying)
            EndTrial(now);
        else if (IsHeldBack(now) && kept?.TryFaster(window, now) == true)
        {
            History?.Note(Decision.TrialBegan);
            beforeTrial = window;
            window *= 2;
            cutAt = now;
            growingSince = -1;
            stillLost = 0;
            return true;
        }
        return false;
    }

    void EndTrial(long now)
    {
        History?.Note(
            kept?.Outcome switch
            {
                TrialResult.Lossy => Decision.TrialLossy,
                TrialResult.Policed => Decision.TrialPoliced,
                _ => Decision.TrialVoid,
            }
        );
        window = Math.Max(Math.Min(window, beforeTrial), kept?.Floor(now) ?? 0);
        threshold = window;
        growingSince = -1;
    }

    // Once every packet the last cut was for has turned up, the cut was for nothing.
    public override void OnFound(long number)
    {
        kept?.OnFound(number);
        if (stillLost == 0 || number < firstLost || --stillLost > 0 || window > undone.Window)
            return;
        var wasSlower = Slowdowns > undone.Slowdowns;
        (
            window,
            threshold,
            peak,
            untilPeak,
            renoWindow,
            beforeCut,
            growingSince,
            cutAt,
            Slowdowns
        ) = undone;
        if (wasSlower)
            History?.Note(Decision.CutUndone);
    }

    // Time in which the window was not needed is no time it could have grown in.
    void SkipIdle(long now)
    {
        if (growingSince >= 0)
            growingSince += now - grewAt;
        grewAt = now;
    }

    void Grow(int size, long now)
    {
        if (growingSince < 0)
        {
            growingSince = now;
            untilPeak = window < peak ? Math.Cbrt((peak - window) / Datagram / C) : 0;
            peak = Math.Max(peak, window);
            renoWindow = window;
        }
        var since = Seconds(now - growingSince);
        renoWindow += (renoWindow >= beforeCut ? 1 : RenoGain) * Datagram * size / window;
        if (At(since) < renoWindow)
        {
            window = Math.Max(window, renoWindow);
            return;
        }
        var target = Math.Clamp(At(since + Seconds(roundTrip.Smoothed)), window, 1.5 * window);
        window += (target - window) * size / window;
    }

    double At(double since)
    {
        var fromPeak = since - untilPeak;
        return (C * fromPeak * fromPeak * fromPeak * Datagram) + peak;
    }

    static double Seconds(long duration) => duration / (double)Micros.Second;
}
