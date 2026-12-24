using Tralys.Networking.Packets;

namespace Tralys.Networking.Speed;

// How low a loss may take the window: not below a floor, while the link shows neither a queue nor a policer.
[FramePath]
internal sealed class KeptWindow
{
    const int Least = 16 * ShortPacket.Datagram;
    const int Most = 64 * ShortPacket.Datagram;
    const long BytesPerSecond = 400_000;

    const int History = 100;
    const int MostLost = 5;
    const long LossCounts = Micros.Second;
    const long Fade = 100 * Micros.Millisecond;
    const long ShortestPause = 3 * Micros.Second;
    const int PauseRoundTrips = 75;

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

    public KeptWindow() => Reset(0);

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

    public void OnAcknowledged(ReadOnlySpan<SettledPacket> packets)
    {
        foreach (var packet in packets)
            Enter(packet, lostAt: null);
    }

    public void OnLost(ReadOnlySpan<SettledPacket> packets, long now)
    {
        foreach (var packet in packets)
            Enter(packet, lostAt: now);
        ref var newest = ref recent[(next - 1 + History) % History];
        if (IsPoliced(newest.SentAt))
            Pause(ref newest);
    }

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

    public long Floor(long now)
    {
        if (now <= pausedUntil || lowest.Value == Micros.Never)
            return 0;
        var allowed = Math.Max((lowest.Value * QueueShare) + QueueDelay, VariationGain * variation);
        if (latest.Value - lowest.Value > allowed)
            return 0;
        return Math.Clamp(BytesPerSecond * lowest.Value / Micros.Second, Least, Most);
    }

    // A policer keeps dropping and a fade does it once, so the worst moment is left out.
    bool IsPoliced(long at)
    {
        if (lost <= MostLost)
            return false;
        Span<long> times = stackalloc long[History];
        var count = 0;
        foreach (var fate in recent)
            if (fate.IsLost && fate.SentAt > at - LossCounts && fate.SentAt <= at)
                times[count++] = fate.SentAt;
        times = times[..count];
        times.Sort();
        var worst = 0;
        for (int from = 0, to = 0; to < count; to++)
        {
            while (times[to] - times[from] > Fade)
                from++;
            worst = Math.Max(worst, to - from + 1);
        }
        return count - worst > MostLost;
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
