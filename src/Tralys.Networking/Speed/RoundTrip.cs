namespace Tralys.Networking.Speed;

[FramePath]
internal sealed class RoundTrip
{
    public const long MaxAckDelay = 25 * Micros.Millisecond;
    public const long Initial = 333 * Micros.Millisecond;
    const int PausesUntilAnyCounts = 2;

    long trustedFrom;
    bool hasTrusted;
    int pauses;

    public bool IsMeasured => MeasuredAt < Micros.Never;
    public long MeasuredAt { get; private set; } = Micros.Never;
    public long Latest { get; private set; }
    public bool IsLatestFirst { get; private set; }

    // 0 until one is measured.
    public long Lowest { get; private set; }
    public long Known => IsMeasured ? Smoothed : 0;
    public long Smoothed { get; private set; } = Initial;
    public long Variation { get; private set; } = Initial / 2;

    // The latest sample less the delay its peer reported, for judging queues rather than setting timers.
    public long Adjusted { get; private set; }

    public long Timeout => Smoothed + Math.Max(4 * Variation, Micros.Millisecond) + MaxAckDelay;

    public long LossDelay => Math.Max(9 * Math.Max(Latest, Smoothed) / 8, Micros.Millisecond);

    public void Restart(long guess)
    {
        MeasuredAt = Micros.Never;
        Latest = Lowest = Adjusted = 0;
        Smoothed = guess > 0 ? guess : Initial;
        Variation = Smoothed / 2;
        hasTrusted = false;
        pauses = 0;
    }

    // The process was paused, and `next` is what goes out first after it. An answer to anything before may have waited, and the clock counted only a part of that.
    public void OnPaused(long next, bool runsRarely)
    {
        trustedFrom = next;
        pauses += runsRarely ? PausesUntilAnyCounts : 1;
        hasTrusted &= !runsRarely;
    }

    // False when the sample says nothing. `sentAs` is the place of what was answered among all that went out.
    public bool TryAdd(long sentAs, long sample, long ackDelay, long now)
    {
        var isTrusted = sentAs >= trustedFrom;
        // Whoever is paused between any two pumps gets nothing better.
        if (!isTrusted && (hasTrusted || pauses < PausesUntilAnyCounts))
            return false;
        if (isTrusted && !hasTrusted)
            Restart(Smoothed);
        hasTrusted |= isTrusted;
        Add(sample, Math.Min(ackDelay, MaxAckDelay), now);
        return true;
    }

    void Add(long sample, long ackDelay, long now)
    {
        Latest = sample;
        Adjusted = Math.Max(1, sample - ackDelay);
        IsLatestFirst = !IsMeasured;
        if (IsLatestFirst)
        {
            MeasuredAt = now;
            Lowest = Smoothed = sample;
            Variation = sample / 2;
            return;
        }
        Lowest = Math.Min(Lowest, sample);
        var adjusted = sample >= Lowest + ackDelay ? sample - ackDelay : sample;
        Variation = ((3 * Variation) + Math.Abs(Smoothed - adjusted)) / 4;
        Smoothed = ((7 * Smoothed) + adjusted) / 8;
    }
}
