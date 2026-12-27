namespace Tralys.Networking.Paths;

// Silence runs from the first packet that needed an ack since one on the path in use was last given.
[FramePath]
internal sealed class SilenceMeter(long now, long givesUpAfter)
{
    const long PingAfter = Micros.Second;
    const long PingEvery = 250 * Micros.Millisecond;

    long heardAt = now;
    long heardElsewhereAt = -Micros.Never;
    long pingedAt = -Micros.Never;
    long since = Micros.Never;

    public bool IsSilent { get; private set; }

    // Counted anew when the peer was heard all the same, by an ack for an earlier path or an answer on a new one.
    long CountedFrom => Math.Max(since, heardElsewhereAt);

    public long GivesUpAt => since == Micros.Never ? Micros.Never : CountedFrom + givesUpAfter;

    public long PingAt =>
        Math.Max(
            heardAt + PingAfter,
            pingedAt + NetTiming.RepeatsAfter(PingEvery, pingedAt - CountedFrom)
        );

    // Not right after a move, when the peer has just answered.
    public bool IsLong(long now) => IsSilent && now - CountedFrom >= NetTiming.ShortestSilence;

    public long Deadline(long smoothed) =>
        IsSilent || since == Micros.Never ? Micros.Never : since + NetTiming.SilentAfter(smoothed);

    public void OnSent(long now) => since = Math.Min(since, now);

    public void OnPinged(long now) => pingedAt = now;

    public void PingNow(long now)
    {
        heardAt = Math.Min(heardAt, now - PingAfter);
        pingedAt = -Micros.Never;
    }

    public void OnHeard(long now)
    {
        heardAt = now;
        since = Micros.Never;
        IsSilent = false;
    }

    public void OnHeardElsewhere(long now) => heardElsewhereAt = now;

    public bool Judge(long now, long smoothed)
    {
        if (now < Deadline(smoothed))
            return false;
        IsSilent = true;
        return true;
    }

    public void Declare(long now)
    {
        since = Math.Min(since, now);
        IsSilent = true;
    }
}
