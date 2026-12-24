using Tralys.Networking.Packets;
using Tralys.Networking.Speed;

namespace Tralys.Networking.Engine;

internal readonly record struct AckReport(long Serial, long UpTo);

[FramePath]
internal sealed class AckTracker
{
    const int MostRanges = 32;
    const int PacketsPerAck = 2;
    const int DelayExponent = 3;
    const int LateFollowed = 16;

    readonly IntervalSet received = new();

    // Those that came after a higher one, and how many acks were written before.
    readonly (long Number, long After)[] late = new (long, long)[LateFollowed];
    int lateCount;
    long acksWritten;
    bool hasGap;
    long largest = -1;
    long largestAt;
    long largestEliciting = -1;
    int unanswered;
    bool isDueNow;

    public long DueAt { get; private set; } = Micros.Never;
    public bool IsOwed => unanswered > 0;
    public bool HasAny => received.Count > 0;

    public bool IsDue(long now) => received.Count > 0 && (isDueNow || DueAt <= now);

    public void OnReceived(long number, bool isEliciting, long now)
    {
        received.Add(number, number + 1);
        if (received.Count > MostRanges)
            received.Remove(received[0].Start, received[0].End);
        if (number < largest)
            FollowLate(number);
        hasGap |= number > largest + 1 && largest >= 0;
        if (number > largest)
        {
            largest = number;
            largestAt = now;
        }
        if (!isEliciting)
            return;
        unanswered++;
        if (number < largestEliciting || hasGap || unanswered >= PacketsPerAck)
            isDueNow = true;
        else
            DueAt = Math.Min(DueAt, now + RoundTrip.MaxAckDelay);
        hasGap = false;
        largestEliciting = Math.Max(largestEliciting, number);
    }

    public void OnRefused() => isDueNow = true;

    // An ack that arrived says nothing of a lower number that came after it was written.
    public void OnReported(AckReport report)
    {
        var unreported = largest;
        var kept = 0;
        for (var i = 0; i < lateCount; i++)
        {
            if (late[i].After < report.Serial)
                continue;
            unreported = Math.Min(unreported, late[i].Number);
            late[kept++] = late[i];
        }
        lateCount = kept;
        received.Remove(0, Math.Min(report.UpTo + 1, unreported));
    }

    // The last place stands for all that find none.
    void FollowLate(long number)
    {
        if (lateCount < LateFollowed)
            late[lateCount++] = (number, acksWritten);
        else
            late[^1] = (Math.Min(late[^1].Number, number), acksWritten);
    }

    public AckReport Write(ref FrameWriter writer, long now)
    {
        var at = received.Count - 1;
        var range = received[at];
        writer.Put(FrameType.Ack);
        writer.Put(range.End - 1);
        writer.Put(Math.Max(0, now - largestAt) >> DelayExponent);
        writer.Put((long)at);
        writer.Put(range.Length - 1);
        while (--at >= 0)
        {
            writer.Put(range.Start - received[at].End - 1);
            range = received[at];
            writer.Put(range.Length - 1);
        }
        isDueNow = false;
        DueAt = Micros.Never;
        unanswered = 0;
        return new AckReport(++acksWritten, received[^1].End - 1);
    }

    public static long ReadDelay(long encoded) =>
        Math.Min(encoded, RoundTrip.MaxAckDelay) << DelayExponent;
}
