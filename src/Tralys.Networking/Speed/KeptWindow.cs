using Tralys.Networking.Packets;

namespace Tralys.Networking.Speed;

// How low a loss may take the window: not below a floor, while the link shows neither a queue nor a policer.
[FramePath]
internal sealed class KeptWindow
{
    const int Least = 16 * ShortPacket.Datagram;
    const int Most = 64 * ShortPacket.Datagram;
    const long BytesPerSecond = 400_000;

    // Of a link that loses packets at any speed. Losses hold a sender back less there, so it has to ask for less, or other traffic gets too little.
    const int LeastLossy = 10 * ShortPacket.Datagram;
    const long LossyBytesPerSecond = 300_000;

    const int History = 100;
    const int MostLost = 5;
    const long LossCounts = Micros.Second;
    const long Fade = 100 * Micros.Millisecond;
    const long ShortestPause = 3 * Micros.Second;
    const int PauseRoundTrips = 75;
    const long LossyFor = 30 * Micros.Second;
    const long ProvenFor = 10 * Micros.Second;

    const double QueueShare = 0.1;
    const long QueueDelay = 5 * Micros.Millisecond;
    const double VariationGain = 4;
    const double VariationWeight = 1.0 / 16;

    static readonly Fate none = new()
    {
        Number = -1,
        SentAt = -Micros.Never,
        LostAt = -Micros.Never,
    };

    readonly Fate[] recent = new Fate[History];

    // The last that began a wait and is no longer among the recent.
    Fate earlier = none;
    SlidingLowest lowest = new(10);
    SlidingLowest latest = new(2);
    int next;
    int lost;
    long previous;
    long smoothed;
    double variation;
    long policedAt;
    long pausedUntil;
    SpeedTrial trial = new();

    // How large a window has been tried on a link that loses packets at any speed. 0 for other links.
    double lossyUpTo;
    double tried;
    long lossyUntil;
    long provesAgainAt;

    public KeptWindow() => Reset(0);

    public bool IsTrying => trial.IsRunning;
    public TrialResult Outcome { get; private set; }

    public void Reset(long now)
    {
        Array.Fill(recent, none);
        earlier = none;
        lowest.Reset(now);
        latest.Reset(now);
        lost = 0;
        previous = 0;
        smoothed = 0;
        variation = 0;
        pausedUntil = -Micros.Never;
        trial = new SpeedTrial();
        lossyUpTo = 0;
    }

    public void OnRoundTrip(RoundTrip roundTrip, long now)
    {
        var sample = roundTrip.Adjusted;
        smoothed = roundTrip.Smoothed;
        if (previous > 0)
            variation += (Math.Abs(sample - previous) - variation) * VariationWeight;
        previous = sample;
        lowest.Add(sample, Micros.Second, now);
        latest.Add(sample, smoothed, now);
    }

    public void OnAcknowledged(ReadOnlySpan<SettledPacket> packets, long now)
    {
        foreach (var packet in packets)
        {
            Enter(packet, lostAt: null);
            Count(packet, isLost: false, now);
        }
    }

    public void OnLost(ReadOnlySpan<SettledPacket> packets, long now)
    {
        foreach (var packet in packets)
        {
            Enter(packet, lostAt: now);
            Count(packet, isLost: true, now);
        }
        if (lost > MostLost)
            lossyUntil = now + LossyFor;
        else if (lossyUpTo > 0 && now > lossyUntil)
            (lossyUpTo, trial) = (0, new SpeedTrial());
        ref var newest = ref Newest;
        if (!IsPoliced(newest.SentAt))
            return;
        if (lossyUpTo > 0)
        {
            trial.Fail(smoothed, now);
            Outcome = TrialResult.Policed;
        }
        else if (now > pausedUntil && !trial.IsRunning)
        {
            trial.Await(smoothed, now);
        }
        lossyUpTo = 0;
        Pause(ref newest);
    }

    // Asked at a loss, while the window holds the sender back. A policer has just dropped a packet, so it has nothing saved up that would let a trial pass.
    public bool TryFaster(double window, long now)
    {
        var isWanted =
            lossyUpTo > 0
                ? lossyUpTo < Kept || now >= provesAgainAt
                : now <= pausedUntil && window < Kept && trial.MayBegin(now);
        if (!isWanted || trial.IsRunning || HasQueue)
            return false;
        trial.Begin(now);
        Outcome = TrialResult.Nothing;
        tried = 2 * window;
        provesAgainAt = now + ProvenFor;
        return true;
    }

    public void StopTrying()
    {
        if (!trial.IsRunning)
            return;
        trial.Stop();
        Outcome = TrialResult.Nothing;
    }

    // True once all that a trial takes is under way.
    public bool OnSent(long now) => trial.OnSent(smoothed, now);

    void Count(SettledPacket packet, bool isLost, long now)
    {
        var result = trial.Count(packet, isLost);
        if (result == TrialResult.None)
            return;
        var isPoliced = result == TrialResult.Policed;
        if (isPoliced || (HasQueue && lossyUpTo == 0))
            trial.Fail(smoothed, now);
        else
            trial.Stop();
        Outcome = result == TrialResult.Lossy && HasQueue ? TrialResult.Nothing : result;
        if (isPoliced)
        {
            lossyUpTo = 0;
            Pause(ref Newest);
        }
        else if (result == TrialResult.Lossy && !HasQueue)
        {
            BeginLossy(now);
        }
    }

    void BeginLossy(long now)
    {
        lossyUpTo = Math.Max(lossyUpTo, tried);
        lossyUntil = now + LossyFor;
        // Nothing found later may bring back the wait for the losses that began it.
        pausedUntil = policedAt = -Micros.Never;
        earlier = none;
        foreach (ref var fate in recent.AsSpan())
            fate.HasPaused = false;
    }

    ref Fate Newest => ref recent[(next - 1 + History) % History];

    // Packets out of order are first taken for lost, and would pass for a policer if they went on counting.
    public void OnFound(long number)
    {
        foreach (ref var fate in recent.AsSpan())
        {
            if (fate.Number != number || !fate.IsLost)
                continue;
            fate.IsLost = false;
            lost--;
            // Sent later, it says nothing about the losses that began the pause.
            if (fate.SentAt <= policedAt)
                JudgeAgain(fate.SentAt);
            return;
        }
    }

    // Only a wait that the found packet counted towards may end, and the losses left may still be a policer's.
    void JudgeAgain(long found)
    {
        var newest = -1;
        for (var back = 1; back <= History; back++)
        {
            var at = (next - back + History) % History;
            ref var fate = ref recent[at];
            if (!fate.IsLost || fate.SentAt > policedAt)
                continue;
            var isTouched = found <= fate.SentAt && found > fate.SentAt - LossCounts;
            if (fate.HasPaused ? isTouched : newest < 0)
                fate.HasPaused = IsPoliced(fate.SentAt);
            if (fate.HasPaused && newest < 0)
                newest = at;
        }
        Pause(ref newest < 0 ? ref earlier : ref recent[newest]);
    }

    void Pause(ref Fate loss)
    {
        loss.HasPaused = true;
        policedAt = loss.SentAt;
        pausedUntil = loss.LostAt + Math.Max(ShortestPause, PauseRoundTrips * smoothed);
    }

    public bool SeesPolicer(long now) => now <= pausedUntil;

    public long Floor(long now)
    {
        if (SeesPolicer(now) || HasQueue)
            return 0;
        return lossyUpTo > 0 ? (long)Math.Min(Kept, lossyUpTo) : Kept;
    }

    long Kept =>
        lowest.Value == Micros.Never ? 0
        : lossyUpTo > 0 ? For(LossyBytesPerSecond, LeastLossy)
        : For(BytesPerSecond, Least);

    long For(long bytesPerSecond, int least) =>
        Math.Clamp(bytesPerSecond * lowest.Value / Micros.Second, least, Most);

    // Less passes where losses tell little of other traffic, and delay has to.
    public bool HasQueue =>
        latest.Value - lowest.Value
        > Math.Max(
            QueueDelay + (lossyUpTo > 0 ? 0 : lowest.Value * QueueShare),
            VariationGain * variation
        );

    // A policer keeps dropping and a fade does it once, so the worst moment is left out.
    bool IsPoliced(long at)
    {
        if (lost <= MostLost)
            return false;
        Span<long> times = stackalloc long[History];
        var (count, sent) = (0, 0);
        foreach (var fate in recent)
        {
            if (fate.SentAt <= at - LossCounts || fate.SentAt > at)
                continue;
            sent++;
            if (fate.IsLost)
                times[count++] = fate.SentAt;
        }
        times = times[..count];
        times.Sort();
        var worst = 0;
        for (int from = 0, to = 0; to < count; to++)
        {
            while (times[to] - times[from] > Fade)
                from++;
            worst = Math.Max(worst, to - from + 1);
        }
        return count - worst > MostLost + (lossyUpTo > 0 ? trial.MostLostOf(sent) : 0);
    }

    void Enter(SettledPacket packet, long? lostAt)
    {
        ref var fate = ref recent[next];
        if (fate.IsLost && fate.HasPaused)
            earlier = fate;
        lost += (lostAt is null ? 0 : 1) - (fate.IsLost ? 1 : 0);
        fate = new Fate
        {
            Number = packet.Number,
            SentAt = packet.SentAt,
            IsLost = lostAt is not null,
            LostAt = lostAt ?? 0,
        };
        next = (next + 1) % History;
    }

    struct Fate
    {
        public long Number;
        public long SentAt;
        public long LostAt;
        public bool IsLost;
        public bool HasPaused;
    }
}
