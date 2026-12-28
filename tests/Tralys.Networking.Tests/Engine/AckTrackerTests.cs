using Tralys.Networking.Engine;
using Tralys.Networking.Packets;

namespace Tralys.Networking.Tests.Engine;

public class AckTrackerTests
{
    readonly AckTracker acks = new();

    (AckReport Report, long[] Told) Write()
    {
        var bytes = new byte[200];
        var writer = new FrameWriter(bytes);
        var report = acks.Write(ref writer, 0);
        var reader = new FrameReader(bytes.AsSpan(1));
        AckRanges.TryRead(ref reader, out var ranges, out _);
        var told = new List<long>();
        while (ranges.TryNext(out var range))
            for (var number = range.Start; number < range.End; number++)
                told.Add(number);
        return (report, [.. told]);
    }

    [Test]
    [DisplayName(
        "§7: ranges an acknowledged ACK reported are dropped, however many ACKs are on their way at once"
    )]
    public async Task ManyOnTheirWay()
    {
        var onTheWay = new Queue<AckReport>();
        for (var number = 0; number < 400; number += 2)
        {
            acks.OnReceived(number, isEliciting: true, 0);
            onTheWay.Enqueue(Write().Report);
            if (onTheWay.Count > 25)
                acks.OnReported(onTheWay.Dequeue());
        }

        await Assert.That(Write().Told.Length).IsLessThanOrEqualTo(27);
    }

    [Test]
    [DisplayName(
        "§7: a packet that came late, after an ACK was written, is reported on when that ACK arrives, even past 20 others as late"
    )]
    public async Task LateOnes()
    {
        acks.OnReceived(100, isEliciting: true, 0);
        var (report, _) = Write();
        for (var i = 0; i < 20; i++)
        {
            // The lowest is not the latest.
            if (i == 17)
                acks.OnReceived(50, isEliciting: true, 0);
            acks.OnReceived(90 - i, isEliciting: true, 0);
        }
        acks.OnReported(report);

        await Assert.That(Write().Told).Contains(50);
    }
}
