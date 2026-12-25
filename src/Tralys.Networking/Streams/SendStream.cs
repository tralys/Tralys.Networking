using Tralys.Networking.Boundary;

namespace Tralys.Networking.Streams;

[FramePath]
internal sealed class SendStream(WorkerLink<Hardware> link, long limit)
{
    readonly IntervalSet confirmed = new();
    readonly IntervalSet lost = new();
    long published;
    long blockedAt = -1;

    public LagMeter Lag { get; } = new();
    public long Sent { get; private set; }
    public long Confirmed { get; private set; }
    public long Limit { get; private set; } = limit;

    public void Look(long now)
    {
        link.Look();
        if (link.Published == published)
            return;
        published = link.Published;
        Lag.OnPublished(published, now);
    }

    public long Queued => lost.Total + Math.Max(0, Math.Min(published, Limit) - Sent);

    public bool TryPeek(out Interval next)
    {
        next = lost.Count > 0 ? lost[0] : new Interval(Sent, Math.Min(published, Limit));
        return next.Length > 0;
    }

    public bool TryPeekUnconfirmed(long from, out Interval next) =>
        confirmed.TryFirstGap(Math.Max(from, Confirmed), Sent, out next);

    public void CopyTo(Interval part, Span<byte> target) => link.CopyTo(part.Start, target);

    public void MarkSent(Interval part)
    {
        if (part.Start < Sent)
            lost.Remove(part.Start, part.End);
        else
            Sent = part.End;
    }

    public void OnConfirmed(Interval part)
    {
        if (part.End <= Confirmed)
            return;
        lost.Remove(part.Start, part.End);
        confirmed.Add(Math.Max(part.Start, Confirmed), part.End);
        var lowest = confirmed[0];
        if (lowest.Start > Confirmed)
            return;
        confirmed.Remove(lowest.Start, lowest.End);
        Confirmed = lowest.End;
        link.Release(Confirmed);
        Lag.OnConfirmed(Confirmed);
    }

    public void OnLost(Interval part)
    {
        var start = Math.Max(part.Start, Confirmed);
        while (start < part.End && confirmed.TryFirstGap(start, part.End, out var gap))
        {
            lost.Add(gap.Start, gap.End);
            start = gap.End;
        }
    }

    public void OnLimit(long raised) => Limit = Math.Max(Limit, raised);

    public bool IsBlockedUntold => Sent == Limit && published > Limit && blockedAt != Limit;

    public bool TryTakeBlocked(out long at)
    {
        at = Limit;
        if (!IsBlockedUntold)
            return false;
        blockedAt = Limit;
        return true;
    }

    public void OnBlockedLost(long at)
    {
        if (at == blockedAt)
            blockedAt = -1;
    }
}
