using Tralys.Networking.Streams;

namespace Tralys.Networking.Tests.Streams;

public class LagTests
{
    const long Ms = Micros.Millisecond;

    readonly Sender end = new(cap: 1 << 20, limit: 1 << 20);
    readonly SendStream sender;
    long now;

    public LagTests() => sender = end.Stream;

    [Test]
    [DisplayName("Behind: 64 KiB at a 400 ms round trip is not")]
    public async Task LongRoundTrip()
    {
        Measure(400 * Ms);
        Send(64 * 1024);
        var wasBehind = Wait(400 * Ms);
        Confirm(12_000);
        wasBehind |= Wait(400 * Ms);
        Confirm(36_000);
        wasBehind |= Wait(400 * Ms);
        Confirm(sender.Sent);

        await Assert.That(wasBehind).IsFalse();
    }

    [Test]
    [DisplayName("Behind: a 600 ms stall before a flush is not")]
    public async Task StallBeforeFlush()
    {
        Measure(40 * Ms);
        end.Append(new byte[100]);
        var wasBehind = Wait(600 * Ms);
        Flush();
        wasBehind |= Wait(50 * Ms);

        await Assert.That(wasBehind).IsFalse();
    }

    [Test]
    [DisplayName(
        "Behind: starts 500 ms past the lowest round trip, on its deadline, and ends under 100 ms"
    )]
    public async Task StartsAndEnds()
    {
        Measure(40 * Ms);
        Send(998);
        var deadline = sender.Lag.Deadline;
        Wait(300 * Ms);
        Send(998);
        var before = IsBehindAt(deadline - 1);
        var after = IsBehindAt(deadline);
        Send(998);
        Pass(11 * Ms);
        Send(998);
        Pass((40 + 100 - 11) * Ms);
        Confirm(2_000);
        var waiting100 = sender.Lag.IsBehind;
        Pass((11 - 1) * Ms);
        Confirm(3_000);
        var waiting99 = sender.Lag.IsBehind;

        await Assert.That(deadline).IsEqualTo((540 * Ms) + 1);
        await Assert.That(before).IsFalse();
        await Assert.That(after).IsTrue();
        await Assert.That(waiting100).IsTrue();
        await Assert.That(waiting99).IsFalse();
    }

    [Test]
    [DisplayName("Behind: ends on a link whose delay has risen for good, however often it rises")]
    public async Task DelayRises()
    {
        Measure(40 * Ms);
        Send(1_000);
        Wait(600 * Ms);
        var fell = sender.Lag.IsBehind;
        Talk(roundTrip: 400 * Ms, duration: 600 * Ms);
        Talk(roundTrip: 700 * Ms, duration: 5_000 * Ms);

        await Assert.That(fell).IsTrue();
        await Assert.That(sender.Lag.IsBehind).IsFalse();
    }

    [Test]
    [DisplayName("Behind: a move forgets the round trips of the path it left")]
    public async Task MovesWhileBehind()
    {
        Measure(40 * Ms);
        Send(1_000);
        Wait(600 * Ms);
        sender.OnConfirmed(new Interval(0, 1_002));
        Measure(300 * Ms);
        Pass(100 * Ms);
        Measure(300 * Ms);
        sender.Lag.StartOver();
        Send(100);
        Pass(700 * Ms);
        Measure(700 * Ms);
        Judge();

        await Assert.That(sender.Lag.IsBehind).IsFalse();
    }

    [Test]
    [DisplayName("Behind: a silent link is, before any round trip is known too")]
    public async Task Silence()
    {
        Send(1_000);
        var unmeasured = Wait(5_000 * Ms);
        sender.Lag.Judge(now, isSilent: true);
        var silent = sender.Lag.IsBehind;

        await Assert.That(unmeasured).IsFalse();
        await Assert.That(silent).IsTrue();
    }

    void Measure(long roundTrip) => sender.Lag.OnRoundTrip(roundTrip, roundTrip, now);

    void Send(int bytes)
    {
        end.Append(new byte[bytes]);
        Flush();
        while (sender.TryPeek(out var next))
            sender.MarkSent(next);
    }

    void Flush() => end.Flush(now);

    void Pass(long duration) => now += duration;

    void Confirm(long upTo)
    {
        sender.OnConfirmed(new Interval(sender.Confirmed, upTo));
        Judge();
    }

    void Talk(long roundTrip, long duration)
    {
        var answers = new Queue<(long UpTo, long At)>();
        for (var until = now + duration; now < until; now += 20 * Ms)
        {
            Send(100);
            answers.Enqueue((sender.Sent, now + roundTrip));
            while (answers.TryPeek(out var answer) && answer.At <= now)
            {
                answers.Dequeue();
                sender.OnConfirmed(new Interval(sender.Confirmed, answer.UpTo));
                Measure(roundTrip);
                Judge();
            }
        }
    }

    bool Wait(long duration)
    {
        var wasBehind = false;
        for (var until = now + duration; now < until; now += Ms)
        {
            sender.Look(now);
            Judge();
            wasBehind |= sender.Lag.IsBehind;
        }
        return wasBehind;
    }

    bool IsBehindAt(long at)
    {
        now = at;
        Judge();
        return sender.Lag.IsBehind;
    }

    void Judge() => sender.Lag.Judge(now, isSilent: false);
}
