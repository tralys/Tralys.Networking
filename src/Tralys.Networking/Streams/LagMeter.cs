namespace Tralys.Networking.Streams;

[FramePath]
internal sealed class LagMeter
{
    const long BehindAfter = 500 * Micros.Millisecond;
    const int BehindRoundTrips = 3;
    const long CaughtUpUnder = 100 * Micros.Millisecond;
    const long MarkSpacing = 10 * Micros.Millisecond;

    Mark[] marks = new Mark[16];
    int first;
    int count;

    long published;
    long confirmed;
    long lowestRoundTrip = Micros.Never;

    long backlogEnd;
    long drainedAt = Micros.Never;
    long lowestSinceDrained = Micros.Never;

    public bool IsBehind { get; private set; }

    public long Deadline =>
        IsBehind || count == 0 || !IsMeasured
            ? Micros.Never
            : marks[first].At + lowestRoundTrip + Allowed + 1;

    bool IsMeasured => lowestRoundTrip < Micros.Never;

    long Allowed => Math.Max(BehindAfter, BehindRoundTrips * lowestRoundTrip);

    public void OnPublished(long upTo, long now)
    {
        published = upTo;
        if (count > 0)
        {
            ref var last = ref marks[(first + count - 1) & (marks.Length - 1)];
            if (now - last.At < MarkSpacing)
            {
                last.End = upTo;
                return;
            }
        }
        if (count == marks.Length)
            Grow();
        marks[(first + count++) & (marks.Length - 1)] = new Mark { End = upTo, At = now };
    }

    public void OnConfirmed(long upTo)
    {
        confirmed = upTo;
        while (count > 0 && marks[first].End <= upTo)
        {
            first = (first + 1) & (marks.Length - 1);
            count--;
        }
    }

    public void OnRoundTrip(long sample, long smoothed, long now)
    {
        lowestRoundTrip = Math.Min(lowestRoundTrip, sample);
        if (!IsBehind || confirmed < backlogEnd)
            return;
        if (drainedAt == Micros.Never)
        {
            drainedAt = now;
            return;
        }
        lowestSinceDrained = Math.Min(lowestSinceDrained, sample);
        if (now - drainedAt < smoothed)
            return;
        lowestRoundTrip = lowestSinceDrained;
        AwaitBacklog();
    }

    public void StartOver()
    {
        lowestRoundTrip = Micros.Never;
        AwaitBacklog();
    }

    public bool Judge(long now, bool isSilent)
    {
        if (!isSilent && !IsMeasured)
            return false;
        var waited = count == 0 ? 0 : now - marks[first].At - lowestRoundTrip;
        var isBehind = isSilent || (IsBehind ? waited >= CaughtUpUnder : waited > Allowed);
        if (isBehind == IsBehind)
            return false;
        IsBehind = isBehind;
        if (isBehind)
            AwaitBacklog();
        return true;
    }

    void AwaitBacklog()
    {
        backlogEnd = published;
        drainedAt = lowestSinceDrained = Micros.Never;
    }

    void Grow()
    {
        var grown = new Mark[marks.Length * 2];
        for (var i = 0; i < count; i++)
            grown[i] = marks[(first + i) & (marks.Length - 1)];
        marks = grown;
        first = 0;
    }

    struct Mark
    {
        public long End;
        public long At;
    }
}
