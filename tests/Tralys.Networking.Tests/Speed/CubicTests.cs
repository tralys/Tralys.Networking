using Tralys.Networking.Boundary;
using Tralys.Networking.Packets;
using Tralys.Networking.Speed;
using TUnit.Assertions.Enums;

namespace Tralys.Networking.Tests.Speed;

public class CubicTests
{
    const long Ms = Micros.Millisecond;
    const int Datagram = ShortPacket.Datagram;
    const long RoundTripTime = 100 * Ms;

    readonly Cubic cubic = new(1L << 40, kept: null);
    readonly RoundTrip roundTrip = new();
    long now = Micros.Second;
    long number;

    // One round trip in which a full window is sent and acknowledged, packet by packet.
    void FillOnce(bool isFull = true)
    {
        var packets = (int)(cubic.Window / Datagram);
        var sent = new List<SettledPacket>();
        for (var i = 1; i <= packets; i++)
        {
            cubic.OnSent(Datagram, i * (long)Datagram, now);
            if (isFull)
                cubic.OnHeldBack(now);
            sent.Add(Packet());
        }
        for (var i = 0; i < packets; i++)
        {
            now += RoundTripTime / packets;
            roundTrip.TryAdd(0, RoundTripTime, 0, now);
            cubic.OnAcknowledged([sent[i]], roundTrip, true, now);
        }
    }

    void Lose(bool isPersistent = false) => cubic.OnLost([Packet()], isPersistent, now);

    void Pass(long duration) => now += duration;

    SettledPacket Packet() => new(number++, now, Datagram);

    [Test]
    [DisplayName(
        "RFC 9438 §4.10 and §4.6: a session doubles each round trip until a loss cuts it to 70%"
    )]
    public async Task SlowStart()
    {
        FillOnce();
        FillOnce();
        var doubled = cubic.Window / Datagram;
        var beforeCut = Packet();
        Pass(Ms);
        Lose();
        var cut = cubic.Window;
        Lose();
        cubic.OnAcknowledged([beforeCut], roundTrip, true, now);
        var sameEvent = cubic.Window;
        FillOnce();

        await Assert.That(doubled).IsEqualTo(40);
        await Assert.That(cut).IsEqualTo(28 * Datagram);
        await Assert.That(sameEvent).IsEqualTo(cut);
        await Assert.That(cubic.Window).IsLessThan(cut * 11 / 10);
    }

    [Test]
    [DisplayName(
        "§8.3: a session is paced at twice its window a round trip in slow start and at 1.25 times after a loss, and at 1 MiB/s at most"
    )]
    public async Task Pace()
    {
        FillOnce();
        var (doubling, inSlowStart) = (cubic.BytesPerSecond, cubic.Window);
        Pass(Ms);
        Lose();
        var (after, cut) = (cubic.BytesPerSecond, cubic.Window);
        var shipped = new Cubic();
        var near = new RoundTrip();
        near.TryAdd(0, Ms, 0, now);
        shipped.OnAcknowledged([Packet()], near, true, now);

        await Assert.That(doubling).IsEqualTo(inSlowStart * 2 * Micros.Second / RoundTripTime);
        await Assert.That(after).IsEqualTo(cut * 5 / 4 * Micros.Second / RoundTripTime);
        await Assert.That(shipped.BytesPerSecond).IsEqualTo(1 << 20);
    }

    [Test]
    [DisplayName(
        "RFC 9000 §9.4: after a move it goes on like a new one, whatever the network was that it left"
    )]
    public async Task StartsOver()
    {
        var moved = new Cubic();
        Travel(moved, 60 * Ms, 2 * Datagram, rounds: 40);
        Pass(10 * Micros.Second);
        moved.Reset(new RoundTrip(), now);

        await Assert
            .That(Travel(moved, RoundTripTime, Datagram, rounds: 60))
            .IsEquivalentTo(
                Travel(new Cubic(), RoundTripTime, Datagram, rounds: 60),
                CollectionOrdering.Matching
            );

        // The first loss cuts the window, and at the second the kept window holds it.
        List<(long Window, long Pace)> Travel(Cubic speed, long time, int size, int rounds)
        {
            var measured = new RoundTrip();
            var seen = new List<(long, long)> { (speed.Window, speed.BytesPerSecond) };
            for (var i = 1; i <= rounds; i++)
            {
                var sent = now + (i * time);
                var packet = new SettledPacket(i, sent, size);
                speed.OnSent(size, 100_000, sent);
                speed.OnHeldBack(sent);
                measured.TryAdd(0, time, 0, sent + time);
                if (i is 40 or 50)
                    speed.OnLost([packet], false, sent + time);
                else
                    speed.OnAcknowledged([packet], measured, true, sent + time);
                seen.Add((speed.Window, speed.BytesPerSecond));
            }
            return seen;
        }
    }

    [Test]
    [DisplayName(
        "RFC 9438 §4.6: where the most we send at all holds the sender back, the window stops a quarter above what that needs"
    )]
    public async Task PastTheCap()
    {
        const long most = 1 << 20;
        var capped = new Cubic(most, kept: null);
        var needed = most * RoundTripTime / Micros.Second;
        for (var i = 1; i <= 1_000; i++, now += Ms)
        {
            var packet = Packet();
            capped.OnSent(Datagram, needed / 2, now);
            capped.OnHeldBack(now);
            roundTrip.TryAdd(0, RoundTripTime, 0, now);
            capped.OnAcknowledged([packet], roundTrip, true, now);
        }

        await Assert.That(capped.Window).IsBetween(needed * 12 / 10, needed * 14 / 10);
    }

    [Test]
    [DisplayName(
        "RFC 9438 §4.9: a cut is undone once all it was made for has arrived, and not before"
    )]
    public async Task FalseCut()
    {
        FillOnce();
        FillOnce();
        var before = cubic.Window;
        Pass(Ms);
        Lose();
        Lose();
        cubic.OnFound(number - 1);
        cubic.OnFound(number - 3);
        var (half, slowdowns) = (cubic.Window, cubic.Slowdowns);
        cubic.OnFound(number - 2);
        var undone = cubic.Window;
        Pass(Ms);
        FillOnce();

        await Assert.That(half).IsLessThan(before);
        await Assert.That(undone).IsEqualTo(before);
        await Assert.That((slowdowns, cubic.Slowdowns)).IsEqualTo((1L, 0L));
        await Assert.That(cubic.Window).IsEqualTo(2 * before);
    }

    [Test]
    [DisplayName(
        "RFC 9438 §4.9: a real loss from before an undone cut still cuts, and false ones do not slow growth"
    )]
    public async Task FalseThenReal()
    {
        FillOnce();
        var early = Packet();
        Pass(Ms);
        Lose();
        cubic.OnFound(number - 1);
        var before = cubic.Window;
        cubic.OnLost([early], false, now + Ms);
        var cut = cubic.Window;
        double With(bool hasFalseCuts)
        {
            var one = new CubicTests();
            for (var i = 0; i < 4; i++)
                one.FillOnce();
            one.Pass(Ms);
            one.Lose();
            for (var i = 0; i < 200; i++)
            {
                one.FillOnce();
                if (!hasFalseCuts || i % 10 > 0)
                    continue;
                one.Pass(Ms);
                one.Lose();
                one.cubic.OnFound(one.number - 1);
            }
            return one.cubic.Window;
        }

        await Assert.That(cut).IsLessThan(before);
        await Assert.That(With(hasFalseCuts: true)).IsGreaterThan(0.9 * With(hasFalseCuts: false));
    }

    [Test]
    [DisplayName(
        "§8.3: a false loss does not end slow start, though the floor kept it from cutting"
    )]
    public async Task FalseUnderTheFloor()
    {
        var kept = new Cubic();
        roundTrip.TryAdd(0, RoundTripTime, 0, now);
        for (var i = 0; i < 5; i++)
        {
            kept.OnSent(Datagram, 100_000, now);
            kept.OnHeldBack(now);
            kept.OnAcknowledged([Packet()], roundTrip, true, now);
        }
        var before = kept.Window;
        Pass(Ms);
        kept.OnLost([Packet()], false, now);
        kept.OnFound(number - 1);
        Pass(Ms);
        kept.OnSent(Datagram, 100_000, now);
        kept.OnHeldBack(now);
        kept.OnAcknowledged([Packet()], roundTrip, true, now);

        await Assert.That(kept.Window).IsEqualTo(before + Datagram);
    }

    [Test]
    [DisplayName("RFC 9438 §4.4 and §4.5: 20 s of growth match the formula within 2%")]
    public async Task Formula()
    {
        for (var i = 0; i < 5; i++)
            FillOnce();
        Pass(Ms);
        Lose();
        var peak = 320.0;
        var untilPeak = Math.Cbrt(peak * 0.3 / 0.4);
        FillOnce();
        var began = now - RoundTripTime;
        var worst = 0.0;
        while (now - began < 20 * Micros.Second)
        {
            FillOnce();
            var since = (now - began) / (double)Micros.Second;
            var expected = (0.4 * Math.Pow(since - untilPeak, 3)) + peak;
            worst = Math.Max(
                worst,
                Math.Abs((cubic.Window / (double)Datagram) - expected) / expected
            );
        }

        await Assert.That(worst).IsLessThan(0.02);
    }

    [Test]
    [DisplayName(
        "RFC 9438 §4.2: neither a minute of silence nor a minute of light use makes the window jump"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Idle(bool isSilent)
    {
        for (var i = 0; i < 3; i++)
            FillOnce();
        Pass(Ms);
        Lose();
        for (var i = 0; i < 30; i++)
            FillOnce();
        var before = cubic.Window;
        if (isSilent)
            Pass(60 * Micros.Second);
        else
            for (var i = 0; i < 600; i++)
                FillOnce(isFull: false);
        var after = cubic.Window;
        FillOnce();
        FillOnce();

        await Assert.That(after - before).IsLessThan(Datagram);
        await Assert.That(cubic.Window - before).IsLessThan(4 * Datagram);
    }

    [Test]
    [DisplayName(
        "RFC 9002 §7.6.2 and RFC 9438 §4.8: persistent congestion leaves 2 packets and no memory of the peak"
    )]
    public async Task Persistent()
    {
        for (var i = 0; i < 4; i++)
            FillOnce();
        Pass(Ms);
        Lose(isPersistent: true);
        var least = cubic.Window;
        for (var i = 0; i < 26; i++)
            FillOnce();

        await Assert.That(least).IsEqualTo(2 * Datagram);
        await Assert.That(cubic.Window / Datagram).IsBetween(110, 140);
    }

    [Test]
    [DisplayName(
        "§8.2: a packet from before persistent congestion that turns up after all does not give the old window back"
    )]
    public async Task FoundAfterCollapse()
    {
        FillOnce();
        var (early, late) = (Packet(), Packet());
        Pass(Ms);
        cubic.OnLost([early], isPersistent: true, now);
        Pass(Ms);
        cubic.OnLost([late], isPersistent: false, now);
        cubic.OnFound(late.Number);

        await Assert.That(cubic.Window).IsEqualTo(2 * Datagram);
    }

    [Test]
    [DisplayName(
        "RFC 9438 §4.6: packets lost together cut again when one of them left after the last cut"
    )]
    public async Task LostOnBothSidesOfACut()
    {
        FillOnce();
        FillOnce();
        var before = Packet();
        Pass(Ms);
        Lose();
        var once = cubic.Window;
        Pass(Ms);
        cubic.OnLost([before, Packet()], false, now);

        await Assert.That(cubic.Window).IsLessThan(once);
    }

    [Test]
    [DisplayName(
        "RFC 9438 §4.9.2: a window that has outgrown the one before a false cut is not taken back to it"
    )]
    public async Task FalseCutOutgrown()
    {
        FillOnce();
        Pass(Ms);
        Lose();
        var lost = number - 1;
        for (var i = 0; i < 200; i++)
            FillOnce();
        var grown = cubic.Window;
        cubic.OnFound(lost);

        await Assert.That(cubic.Window).IsEqualTo(grown);
    }

    [Test]
    [DisplayName("§8.3: the kept window holds 40 KB at 100 ms, except in persistent congestion")]
    public async Task Kept()
    {
        var kept = new Cubic();
        for (var i = 0; i < 40; i++)
        {
            Pass(RoundTripTime);
            roundTrip.TryAdd(0, RoundTripTime, 0, now);
            kept.OnSent(Datagram, 100_000, now);
            kept.OnHeldBack(now);
            kept.OnAcknowledged(
                [new SettledPacket(number++, now, Datagram * 2)],
                roundTrip,
                true,
                now
            );
        }
        for (var i = 0; i < 5; i++)
        {
            Pass(RoundTripTime);
            kept.OnLost([Packet()], false, now);
        }
        var held = kept.Window;
        Pass(RoundTripTime);
        kept.OnLost([Packet()], true, now);

        await Assert.That(held).IsEqualTo(40_000);
        await Assert.That(kept.Window).IsEqualTo(2 * Datagram);
    }

    [Test]
    [DisplayName(
        "§8.3: 32 packets go at twice the speed to see whether a policer drops them: $isPoliced. What follows them waits for the answer at the old one"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Tries(bool isPoliced)
    {
        var history = new History(clock: null);
        var (tries, before) = BeginTrial(history);
        var tried = tries.Window;
        var sent = new List<SettledPacket>();
        var meanwhile = new List<long>();
        for (var i = 0; i < 32; i++)
        {
            sent.Add(Packet());
            tries.OnSent(Datagram, 100_000, now);
            meanwhile.Add(tries.Window);
        }
        Pass(RoundTripTime);
        foreach (var packet in sent)
            if (isPoliced)
                tries.OnLost([packet], false, now);
            else
                tries.OnAcknowledged([packet], roundTrip, true, now);

        await Assert.That(before).IsGreaterThan(4 * Datagram);
        await Assert.That(tried).IsEqualTo(2 * before);
        await Assert.That(meanwhile[^2]).IsEqualTo(tried);
        await Assert.That(meanwhile[^1]).IsEqualTo(before);
        await Assert.That(tries.Window).IsEqualTo(isPoliced ? before : tried);
        await Assert
            .That(history[^1].What)
            .IsEqualTo(isPoliced ? Decision.TrialPoliced : Decision.TrialLossy);
    }

    [Test]
    [DisplayName(
        "§8.3: a trial that a policer ends before all of it has left leaves the window as it was"
    )]
    public async Task FailsEarly()
    {
        var (tries, before) = BeginTrial(new History(clock: null));
        var sent = Enumerable.Range(0, 10).Select(_ => Packet()).ToList();
        sent.ForEach(_ => tries.OnSent(Datagram, 100_000, now));
        Pass(RoundTripTime);
        sent.ForEach(packet => tries.OnLost([packet], false, now));

        await Assert.That(tries.Window).IsEqualTo(before);
    }

    [Test]
    [DisplayName(
        "§8.2: a session that collapses while it tries a higher speed starts slowly from there, not at the pace after a loss"
    )]
    public async Task CollapsesOnTrial()
    {
        var history = new History(clock: null);
        var (tries, _) = BeginTrial(history);
        var lost = Packet();
        tries.OnSent(Datagram, 100_000, now);
        Pass(10 * RoundTripTime);
        tries.OnLost([lost], isPersistent: true, now);
        var collapsed = tries.Window;
        for (var i = 0; i < 4; i++)
            Settle(tries, isLost: false);

        await Assert.That(collapsed).IsEqualTo(2 * Datagram);
        await Assert.That(tries.Window).IsEqualTo(6 * Datagram);
        await Assert
            .That((history[^2].What, history[^1].What))
            .IsEqualTo((Decision.TrialVoid, Decision.Collapsed));
    }

    [Test]
    [DisplayName(
        "§8.3: a loss that the kept window holds against is no slowdown, nor is one taken back when the packet turns up"
    )]
    public async Task LosesNothing()
    {
        var history = new History(clock: null);
        var light = new Cubic { History = history };
        Settle(light, isLost: false);
        var before = light.Window;
        var lost = Packet();
        Pass(RoundTripTime);
        light.OnLost([lost], false, now);
        var (after, counted) = (light.Window, light.Slowdowns);
        light.OnFound(lost.Number);

        await Assert.That(after).IsEqualTo(before);
        await Assert.That((counted, light.Slowdowns)).IsEqualTo((0L, 0L));
        await Assert.That(history.Count).IsEqualTo(0);
    }

    (Cubic Tries, long Before) BeginTrial(History history)
    {
        var tries = new Cubic { History = history };
        Settle(tries, isLost: false);
        for (var i = 0; i < 12; i++)
            Settle(tries, isLost: true);
        for (var i = 0; i < 40; i++)
            Settle(tries, isLost: false);
        var before = tries.Window;
        Settle(tries, isLost: true);
        return (tries, before);
    }

    void Settle(Cubic speed, bool isLost)
    {
        Pass(RoundTripTime);
        roundTrip.TryAdd(0, RoundTripTime, 0, now);
        speed.OnSent(Datagram, 100_000, now);
        speed.OnHeldBack(now);
        if (isLost)
            speed.OnLost([Packet()], false, now);
        else
            speed.OnAcknowledged([Packet()], roundTrip, true, now);
    }
}
