namespace Tralys.Networking.Endpoints;

// A worker's time, which all but stands still while the process does (M6). A session must not end, nor a delay be reported, for a pause of ours.
[FramePath]
internal sealed class RunningClock
{
    const long Noticed = 250 * Micros.Millisecond;
    const int PacketsPerMillisecond = 64;
    const int MostPackets = 8_192;
    const long Shortly = 50 * Micros.Millisecond;
    const int PausesInARow = 8;

    readonly TimeProvider time;

    // All pauses so far together, or null for a clock that does not tell and leaves us to guess.
    readonly Func<TimeSpan>? stoodStill;
    readonly long started;
    long knownPauses;
    long skipped;
    long seen;
    long resumedAt;
    long now;
    int pausesInARow;

    // What a moment of this clock is by the time provider's. Any thread; right but for a pause noticed since.
    public long ToTimestamp(long at) =>
        started
        + (long)(
            (at + Volatile.Read(ref skipped)) * (time.TimestampFrequency / (double)Micros.Second)
        );

    public RunningClock(TimeProvider time, Func<TimeSpan>? stoodStill)
    {
        (this.time, this.stoodStill) = (time, stoodStill);
        started = time.GetTimestamp();
        knownPauses = StoodStill;
    }

    long StoodStill => (stoodStill?.Invoke().Ticks ?? 0) / TimeSpan.TicksPerMicrosecond;

    // As of the last pass. Any thread may ask.
    public long Now
    {
        get => Volatile.Read(ref now);
        private set => Volatile.Write(ref now, value);
    }

    // It has been paused again and again with next to nothing between, so no answer will come without a pause.
    public bool RunsRarely => pausesInARow >= PausesInARow;

    public long LastPause { get; private set; }
    public bool HasPaused { get; private set; }

    // How many a pass reads from a socket: all that may wait since the last one, or a timer would be judged beside an ack still unread (M6).
    public int PacketsPerPass { get; private set; } = PacketsPerMillisecond;

    // What a watch shows, pauses included.
    public long Raw => time.GetElapsedTime(started).Ticks / TimeSpan.TicksPerMicrosecond;

    // The date and time, which goes on through every pause, but may be set.
    public long Calendar => time.GetUtcNow().Ticks / TimeSpan.TicksPerMicrosecond;

    // How long until this clock shows that, unless there is a pause.
    public long Until(long at) => Math.Max(0, at - Now - (Raw - seen));

    // True when more time went by than the wait the worker had planned explains.
    public bool Advance(long planned)
    {
        var raw = Raw;
        var excess = raw - seen - planned;
        if (stoodStill is not null)
        {
            var pauses = StoodStill;
            (excess, knownPauses) = (pauses - knownPauses, pauses);
        }
        seen = raw;
        HasPaused = excess > Noticed;
        // What a pass may always take counts, or a client pumped once a second would never notice anything.
        if (HasPaused)
        {
            LastPause = excess;
            Volatile.Write(ref skipped, skipped + excess - Noticed);
        }
        var before = Now;
        Now = Math.Max(Now, raw - skipped);
        if (HasPaused)
        {
            pausesInARow = before - resumedAt < Shortly ? pausesInARow + 1 : 0;
            resumedAt = Now;
        }
        PacketsPerPass = (int)
            Math.Clamp(
                (Now - before) / Micros.Millisecond * PacketsPerMillisecond,
                PacketsPerMillisecond,
                MostPackets
            );
        return HasPaused;
    }
}
