using Tralys.Networking.Packets;
using Tralys.Networking.Speed;

namespace Tralys.Networking.Tests.Speed;

public class KeptWindowTests
{
    const long Ms = Micros.Millisecond;
    const long RoundTripTime = 100 * Ms;

    readonly KeptWindow kept = new();
    long now = Micros.Second;
    long number;

    public KeptWindowTests() => Hear(new RoundTrip(), RoundTripTime);

    void Hear(RoundTrip roundTrip, long sample)
    {
        roundTrip.TryAdd(0, sample, 0, now);
        kept.OnRoundTrip(roundTrip, now);
    }

    SettledPacket Packet() => new(number++, now, ShortPacket.Datagram);

    void Lose(int count, long every)
    {
        for (var i = 0; i < count; i++)
        {
            now += every;
            kept.OnLost([Packet()], now);
        }
    }

    void Acknowledge(int count, long every)
    {
        for (var i = 0; i < count; i++)
        {
            now += every;
            kept.OnAcknowledged([Packet()], now);
        }
    }

    [Test]
    [DisplayName(
        "§8.3: how long a policer is waited for after a move has nothing to do with the round trip of the network it left"
    )]
    public async Task PolicedAfterMoving()
    {
        var roundTrip = new RoundTrip();
        Hear(roundTrip, 2 * Micros.Second);
        kept.Reset(now);
        Lose(10, 90 * Ms);
        var isPoliced = kept.SeesPolicer(now);
        roundTrip.Restart(0);
        now += 10 * Micros.Second;
        Hear(roundTrip, RoundTripTime);

        await Assert.That(isPoliced).IsTrue();
        await Assert.That(kept.Floor(now)).IsEqualTo(40_000);
    }

    [Test]
    [DisplayName(
        "§8.3: the floor is back as soon as what looked like a policer turns up, though one of $count is really lost: $lost"
    )]
    [Arguments(9, -1)]
    [Arguments(20, 9)]
    public async Task KeptAgain(int count, int lost)
    {
        Lose(count, 50 * Ms);
        var policed = kept.Floor(now);
        for (var i = 0; i < count; i++)
            if (i != lost)
                kept.OnFound(number - count + i);

        await Assert.That(policed).IsEqualTo(0);
        await Assert.That(kept.Floor(now)).IsEqualTo(40_000);
    }

    [Test]
    [DisplayName(
        "§8.3: a packet out of order after a policer's losses does not end the wait, whether it was taken for one more of them or not: $isOneMore"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task StaysPoliced(bool isOneMore)
    {
        Lose(7, 110 * Ms);
        Acknowledge(isOneMore ? 30 : 100, 13 * Ms);
        kept.OnLost([Packet()], now);
        kept.OnFound(number - 1);

        await Assert.That(kept.Floor(now)).IsEqualTo(0);
    }

    [Test]
    [DisplayName(
        "§8.3: a policer's wait outlasts packets out of order that pass for another policer, though its losses are no longer among the last 100"
    )]
    public async Task StaysPolicedByTheEarlier()
    {
        Lose(7, 110 * Ms);
        Acknowledge(100, 13 * Ms);
        Lose(7, 110 * Ms);
        for (var late = number - 7; late < number; late++)
            kept.OnFound(late);
        var policed = kept.Floor(now);
        now += 6 * Micros.Second;

        await Assert.That(policed).IsEqualTo(0);
        await Assert.That(kept.Floor(now)).IsEqualTo(40_000);
    }

    [Test]
    [DisplayName(
        "§8.3: the kept window is 16 packets at least and 64 at most: $packets at $roundTrip ms"
    )]
    [Arguments(10, 16)]
    [Arguments(1_000, 64)]
    public async Task Bounds(int roundTrip, int packets)
    {
        kept.Reset(now);
        Hear(new RoundTrip(), roundTrip * Ms);

        await Assert.That(kept.Floor(now)).IsEqualTo(packets * ShortPacket.Datagram);
    }

    [Test]
    [DisplayName(
        "§8.3: a loss counts towards a policer for a second, however few packets followed"
    )]
    public async Task Forgets()
    {
        // Six in a second, and the seventh right after it.
        Lose(20, 167 * Ms);

        await Assert.That(kept.Floor(now)).IsEqualTo(40_000);
    }

    [Test]
    [DisplayName(
        "§8.3: a route that gets longer for good passes for a queue for 10 s, and then has the floor of its own round trip"
    )]
    public async Task LongerRoute()
    {
        var roundTrip = new RoundTrip();
        var floors = new List<long>();
        for (var second = 0; second < 12; second++)
        {
            for (var i = 0; i < 10; i++, now += 100 * Ms)
                Hear(roundTrip, 2 * RoundTripTime);
            floors.Add(kept.Floor(now));
        }

        await Assert.That(floors[..8].TrueForAll(floor => floor == 0)).IsTrue();
        await Assert.That(floors[^1]).IsEqualTo(64 * ShortPacket.Datagram);
    }

    [Test]
    [DisplayName(
        "§8.3: a policer that drops a trial is waited for anew, though the last wait has run out meanwhile"
    )]
    public async Task PolicedWhileTrying()
    {
        Lose(10, 90 * Ms);
        while (kept.Floor(now + (50 * Ms)) == 0)
            now += 50 * Ms;
        var isTried = kept.TryFaster(12_000, now);
        var sent = Enumerable.Range(0, 32).Select(_ => Packet()).ToList();
        sent.ForEach(_ => kept.OnSent(now));
        now += RoundTripTime;
        sent[..16].ForEach(packet => kept.OnLost([packet], now));

        await Assert.That(isTried).IsTrue();
        await Assert.That(kept.IsTrying).IsFalse();
        await Assert.That(kept.Floor(now)).IsEqualTo(0);
    }

    [Test]
    [DisplayName(
        "§8.3: a link shown to lose packets at any speed counts as another once it has lost few for 30 s, or the session has moved: $moves"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task LossyNoMore(bool moves)
    {
        LoseTenth();
        LoseTenth();
        Lose(1, Ms);
        var isTried = kept.TryFaster(12_000, now);
        for (var i = 0; i < 32; i++)
            kept.OnSent(now);
        Acknowledge(32, every: 0);
        LoseTenth();
        var lossy = kept.Floor(now);
        if (moves)
        {
            kept.Reset(now);
            Hear(new RoundTrip(), RoundTripTime);
        }
        else
        {
            Acknowledge(100, 400 * Ms);
            Lose(1, Ms);
        }
        LoseTenth();

        await Assert.That(isTried).IsTrue();
        await Assert.That(lossy).IsEqualTo(24_000);
        await Assert.That(kept.Floor(now)).IsEqualTo(0);

        void LoseTenth()
        {
            for (var i = 0; i < 9; i++)
            {
                Acknowledge(9, 12 * Ms);
                Lose(1, 12 * Ms);
            }
        }
    }
}
