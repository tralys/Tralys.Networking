using System.Collections.Concurrent;
using Tralys.Networking.Speed;
using Tralys.Networking.Testing;
using Tralys.Networking.Tests.Roaming;

namespace Tralys.Networking.Tests.Speed;

public class SpeedTests
{
    const long Ms = Micros.Millisecond;
    const long Second = Micros.Second;
    const int Steady = 28_000;
    const int Fight = 154_000;

    static Cubic Tcp() => new(1L << 40, kept: null);

    static int PerFlush(double bytesPerSecond) =>
        (int)(bytesPerSecond * Stream.FlushEvery / Micros.Second);

    static List<T> Each<T>(int seeds, Func<ulong, T> run)
    {
        var results = new ConcurrentBag<T>();
        Parallel.For(
            1,
            seeds + 1,
            new ParallelOptions { MaxDegreeOfParallelism = 4 },
            seed => results.Add(run((ulong)seed))
        );
        return [.. results];
    }

    // The slowest 1% of messages in a fight that starts after ten quiet seconds.
    static long SlowestInFight(
        Travel travel,
        int seconds,
        int seeds,
        Func<SimRandom, ILink?>? link = null
    )
    {
        const long at = 10 * Second;
        var ends = at + (seconds * Second);
        var waits = Each(
                seeds,
                seed =>
                {
                    var clock = new SimClock();
                    var stream = new Stream(
                        clock,
                        new Cubic(),
                        travel,
                        link?.Invoke(new SimRandom(seed + 90_000)),
                        seed,
                        (now, _) => PerFlush(now >= at && now < ends ? Fight : Steady)
                    );
                    clock.RunUntil(ends + (4 * Second));
                    return stream.WaitsBetween(at, ends);
                }
            )
            .SelectMany(wait => wait)
            .Order()
            .ToList();
        return waits[waits.Count * 99 / 100] / Ms;
    }

    [Test]
    [DisplayName(
        "§8.3: ten packets leave at once, and what pings owe on a slow link is one packet, paid at the speed of now"
    )]
    public async Task Paces()
    {
        const int packet = 1_200;
        const long burst = 10 * packet;
        var (pacer, now, atOnce) = (new Pacer(), Second, 0);
        for (; pacer.OpensAt(packet) <= now; atOnce++)
            pacer.OnSent(packet, packet, burst, now);
        var waits = pacer.OpensAt(packet) - now;
        for (var i = 0; i < 40; i++, now += Second / 4)
            pacer.OnSent(packet, bytesPerSecond: 300, burst, now);

        await Assert.That(atOnce).IsEqualTo(10);
        await Assert.That(waits).IsEqualTo(Second);
        await Assert.That(pacer.OpensAt(300) - now).IsLessThanOrEqualTo(4 * Second);
        await Assert.That(pacer.OpensAt(120_000) - now).IsLessThanOrEqualTo(10 * Ms);
    }

    [Test]
    [DisplayName(
        "§8.3: a fight at $roundTrip ms with 0-$jitter ms of jitter and 1% loss stays playable"
    )]
    [Arguments(50, 0, 120)]
    [Arguments(50, 30, 200)]
    [Arguments(100, 0, 200)]
    [Arguments(100, 30, 310)]
    public async Task Fights(int roundTrip, int jitter, int limit) =>
        await Assert
            .That(SlowestInFight(new Travel(roundTrip * Ms, 1, jitter * Ms), seconds: 1, seeds: 80))
            .IsLessThanOrEqualTo(limit);

    [Test]
    [DisplayName(
        "§8.3: packets out of order do not pass for a policer: $latePercent% late, order kept: $keepsOrder"
    )]
    [Arguments(3, 0, true)]
    [Arguments(0, 1, false)]
    public async Task OutOfOrder(int latePercent, int jitter, bool keepsOrder) =>
        await Assert
            .That(
                SlowestInFight(
                    new Travel(100 * Ms, 1, jitter * Ms, latePercent, keepsOrder),
                    seconds: 1,
                    seeds: 80
                )
            )
            .IsLessThanOrEqualTo(260);

    [Test]
    [DisplayName(
        "§8.3: a fade of $fade ms every 2 s or so at $roundTrip ms does not end the kept window"
    )]
    [Arguments(50, 50, 180)]
    [Arguments(100, 20, 300)]
    public async Task Fades(int roundTrip, int fade, int limit) =>
        await Assert
            .That(
                SlowestInFight(
                    new Travel(roundTrip * Ms, 1),
                    seconds: 10,
                    seeds: 30,
                    rng => new FadingLink(fade * Ms, rng)
                )
            )
            .IsLessThanOrEqualTo(limit);

    [Test]
    [DisplayName(
        "§8.3: on a link that drops what is over $rate KB/s, at most 2.5 times what CUBIC loses at $roundTrip ms"
    )]
    [Arguments(250, 100, 3, 80)]
    [Arguments(125, 100, 1, 154)]
    [Arguments(125, 300, 1, 154)]
    [Arguments(32, 100, 1, 64)]
    public async Task Policed(int rate, int roundTrip, int players, int load)
    {
        var plain = Lost(Tcp);
        var ours = Lost(() => new Cubic());

        await Assert.That(ours / plain).IsLessThanOrEqualTo(2.5);

        double Lost(Func<SpeedControl> create) =>
            Each(
                    24,
                    seed =>
                    {
                        var clock = new SimClock();
                        var link = new PolicedLink(rate * 1_000, 16_000);
                        for (var i = 0; i < players; i++)
                            _ = new Stream(
                                clock,
                                create(),
                                new Travel(roundTrip * Ms),
                                link,
                                (seed * 100) + (ulong)i,
                                (_, unconfirmed) =>
                                    unconfirmed > 1_000_000 ? 0 : PerFlush(load * 1_000)
                            );
                        clock.RunUntil(8 * Second);
                        link.Forget();
                        clock.RunUntil(34 * Second);
                        return link.Dropped / (double)link.Offered;
                    }
                )
                .Average();
    }

    [Test]
    [DisplayName(
        "§8.3: a link that loses $loss% at any speed carries $load KB/s at 100 ms and 0-$jitter ms of jitter"
    )]
    [Arguments(10, 28, 0, 500)]
    [Arguments(5, 150, 30, 1_000)]
    public async Task LosesAtAnySpeed(int loss, int load, int jitter, int limit)
    {
        var slowest = Each(
                16,
                seed =>
                {
                    var clock = new SimClock();
                    var stream = new Stream(
                        clock,
                        new Cubic(),
                        new Travel(100 * Ms, loss, jitter * Ms),
                        link: null,
                        seed,
                        (_, _) => PerFlush(load * 1_000)
                    );
                    clock.RunUntil(44 * Second);
                    var waits = stream.WaitsBetween(5 * Second, 40 * Second).Order().ToList();
                    return waits[waits.Count * 99 / 100];
                }
            )
            .Order()
            .ToList();

        // One unlucky run is seconds slower than the rest, so the middle one is asked.
        await Assert.That(slowest[slowest.Count / 2] / Ms).IsLessThanOrEqualTo(limit);
    }

    [Test]
    [DisplayName(
        "Behind: with 300 ms of someone else's queue on a 40 ms link and then 1.2 s of nothing, caught up within 6 s"
    )]
    public async Task CatchesUp()
    {
        const long dark = 12 * Second;
        const long light = dark + (1_200 * Ms);
        var took = Each(
            40,
            seed =>
            {
                var clock = new SimClock();
                var stream = new Stream(
                    clock,
                    new Cubic(),
                    new Travel(40 * Ms),
                    new TroubledLink(10 * Second, 300 * Ms, dark, light),
                    seed,
                    (_, _) => PerFlush(Steady)
                );
                clock.RunUntil(40 * Second);
                return (stream.TimesBehind, Took: (stream.CaughtUpAt - light) / Ms);
            }
        );

        await Assert.That(took.Min(one => one.TimesBehind)).IsGreaterThan(0);
        await Assert.That(took.Min(one => one.Took)).IsGreaterThan(0);
        await Assert.That(took.Max(one => one.Took)).IsLessThan(6_000);
    }

    [Test]
    [DisplayName("§8.3: a fight goes smoothly again 3 s after 2 s of 30% loss")]
    public async Task Recovers()
    {
        const long over = 12 * Second;
        var waits = Each(
                80,
                seed =>
                {
                    var clock = new SimClock();
                    var stream = new Stream(
                        clock,
                        new Cubic(),
                        new Travel(100 * Ms),
                        new LossyMoment(10 * Second, over, 30, new SimRandom(seed + 90_000)),
                        seed,
                        (now, _) => PerFlush(now >= over ? Fight : Steady)
                    );
                    clock.RunUntil(17 * Second);
                    return stream.WaitsBetween(over + (3 * Second), over + (4 * Second));
                }
            )
            .SelectMany(wait => wait)
            .Order()
            .ToList();

        await Assert.That(waits[waits.Count * 99 / 100] / Ms).IsLessThanOrEqualTo(300);
    }

    static double ShareBeside(int seeds, int roundTrip, int jitter, Func<ulong, ILink> create)
    {
        var shares = Each(
            seeds,
            seed =>
            {
                var clock = new SimClock();
                var link = create(seed);
                var ours = Join(new Cubic(), seed);
                var tcp = Join(Tcp(), seed + 5_000);
                clock.RunUntil(8 * Second);
                var before = (Ours: ours.Delivered, Tcp: tcp.Delivered);
                clock.RunUntil(60 * Second);
                return (Ours: ours.Delivered - before.Ours, Tcp: tcp.Delivered - before.Tcp);

                Stream Join(SpeedControl speed, ulong own) =>
                    new(
                        clock,
                        speed,
                        new Travel(roundTrip * Ms, Jitter: jitter * Ms),
                        link,
                        own,
                        (_, unconfirmed) => (int)Math.Max(0, 250_000 - unconfirmed)
                    );
            }
        );
        return shares.Sum(share => share.Ours) / (double)shares.Sum(share => share.Tcp);
    }

    [Test]
    [DisplayName(
        "RFC 9002 §7: beside one TCP flow at $rate KB/s and $roundTrip ms, 0-$jitter ms of jitter, it takes at least 0.8 times its share and at most 1.5 times"
    )]
    [Arguments(250, 40, 0.5, 0)]
    [Arguments(250, 100, 1, 0)]
    [Arguments(625, 100, 4, 0)]
    [Arguments(625, 40, 0.5, 30)]
    [Arguments(250, 100, 0.5, 30)]
    public async Task Shares(int rate, int roundTrip, double buffer, int jitter)
    {
        var bytesPerSecond = rate * 1_000L;
        var depth = Math.Max((long)(bytesPerSecond * roundTrip * buffer / 1_000), 7_200);

        await Assert
            .That(
                ShareBeside(
                    jitter == 0 ? 8 : 24,
                    roundTrip,
                    jitter,
                    _ => new QueuedLink(bytesPerSecond, depth)
                )
            )
            .IsBetween(0.8, 1.5);
    }

    [Test]
    [DisplayName(
        "§8.3: what a router drops early to keep its queue short does not pass for a link's own loss: beside one TCP flow at 250 KB/s and 100 ms it takes at most 2.6 times its share"
    )]
    public async Task SharesWhereDroppedEarly() =>
        await Assert
            .That(
                ShareBeside(
                    12,
                    roundTrip: 100,
                    jitter: 0,
                    seed => new EarlyDroppingLink(250_000, 15 * Ms, new SimRandom(seed + 77))
                )
            )
            .IsLessThanOrEqualTo(2.6);
}
