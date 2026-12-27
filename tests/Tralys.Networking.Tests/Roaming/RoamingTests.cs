using TUnit.Assertions.Enums;

namespace Tralys.Networking.Tests.Roaming;

public class RoamingTests
{
    const long Ms = Micros.Millisecond;
    const long Second = Micros.Second;
    const int Seeds = 60;

    static readonly NetAddress attacker = new(((UInt128)0xFFFF << 32) | 0xC633_6401u, 666);

    static AccessNetwork Wifi(long roundTrip = 50 * Ms, int loss = 0) => new(1, roundTrip, loss);

    static AccessNetwork Mobile(
        long roundTrip,
        int loss = 0,
        bool hasV4 = true,
        bool hasV6 = true
    ) => new(2, roundTrip, loss, jitter: 5 * Ms, hasV4, hasV6);

    static async Task<List<long>> SettleTimes(
        Func<ulong, RoamingWorld> create,
        Action<RoamingWorld> trouble,
        long limit
    )
    {
        var times = new List<long>();
        for (var seed = 1UL; seed <= Seeds; seed++)
        {
            var world = create(seed);
            world.Clock.RunUntil((3 * Second) + ((long)seed * 17 * Ms));
            await Assert.That(world.IsSettled).IsTrue();
            var before = world.MessagesRead;
            trouble(world);
            var took = world.RunUntilSettled(limit);
            await Assert.That(took).IsNotNull().Because($"seed {seed} never settled");
            world.Clock.RunUntil(world.Clock.Now + (5 * Second));
            await Assert.That(world.MessagesRead).IsGreaterThan(before + 50);
            var until = world.Clock.Now + (3 * Second);
            while (
                world.Client.Link is not { IsSilent: false, IsBehind: false }
                && world.Clock.Now < until
            )
                world.Clock.RunUntil(world.Clock.Now + (10 * Ms));
            await Assert
                .That(world.Clock.Now)
                .IsLessThan(until)
                .Because($"seed {seed} stays behind");
            times.Add(took ?? 0);
        }
        times.Sort();
        return times;
    }

    [Test]
    [DisplayName(
        "M2: Wi-Fi to mobile at $roundTrip ms and $loss% loss works again within $slowest ms, 95 times in 100"
    )]
    [Arguments(10, 0, 2_200)]
    [Arguments(50, 0, 2_300)]
    [Arguments(50, 15, 3_300)]
    [Arguments(50, 30, 4_500)]
    [Arguments(200, 15, 3_800)]
    [Arguments(1_000, 0, 5_000)]
    [Arguments(3_000, 0, 10_500)]
    public async Task Roams(int roundTrip, int loss, int slowest)
    {
        var times = await SettleTimes(
            seed => new RoamingWorld(Wifi(), seed),
            world => world.Device = Mobile(roundTrip * Ms, loss),
            limit: 18 * Second
        );

        await Assert.That(times[Seeds * 95 / 100] / Ms).IsLessThanOrEqualTo(slowest);
    }

    [Test]
    [DisplayName(
        "M5: the least limit a server may set, 10 s, leaves a session time to find another network at a round trip of 1.3 s, at which it is silent as late as it can be"
    )]
    public async Task LeastLimit()
    {
        for (var seed = 1UL; seed <= Seeds; seed++)
        {
            var world = new RoamingWorld(Wifi(1_300 * Ms), seed, silenceLimit: 10 * Second);
            world.Clock.RunUntil((20 * Second) + ((long)seed * 17 * Ms));
            world.Device = Mobile(1_300 * Ms);

            await Assert.That(world.RunUntilSettled(18 * Second)).IsNotNull();
        }
    }

    [Test]
    [DisplayName("M2: a device that reports the change does not wait for silence")]
    public async Task Reported()
    {
        var times = await SettleTimes(
            seed => new RoamingWorld(Wifi(), seed),
            world =>
            {
                world.Device = Mobile(50 * Ms);
                world.Client.Core.OnNetworkChanged(world.Clock.Now);
            },
            limit: 5 * Second
        );

        await Assert.That(times[^1] / Ms).IsLessThanOrEqualTo(300);
    }

    [Test]
    [DisplayName("M2: no network at all for $seconds s, and the session is still there")]
    [Arguments(5)]
    [Arguments(9)]
    [Arguments(12)]
    public async Task NoNetwork(int seconds)
    {
        var times = await SettleTimes(
            seed => new RoamingWorld(Wifi(), seed),
            world =>
            {
                world.Device = null;
                world.Clock.After(seconds * Second, () => world.Device = Mobile(50 * Ms));
            },
            limit: 18 * Second
        );

        await Assert.That(times[^1] / Ms).IsLessThanOrEqualTo((seconds * 1_000) + 2_600);
    }

    [Test]
    [DisplayName(
        "M2: a device that reports a change every second, and has no way out for 20 s, tries a new socket each time"
    )]
    public async Task ReportsEverySecond()
    {
        var world = new RoamingWorld(Wifi(), seed: 5);
        world.Clock.RunUntil(3 * Second);
        world.Device = Mobile(50 * Ms);
        world.Device.Kill();
        var asked = new HashSet<NetAddress>();
        world.OnUp = (_, from, _) => asked.Add(from);
        var tried = new List<int>();
        for (var second = 0; second < 20; second++)
        {
            world.Client.Core.OnNetworkChanged(world.Clock.Now);
            world.Clock.RunUntil(((4 + second) * Second) - Ms);
            tried.Add(asked.Count);
            world.Clock.RunUntil((4 + second) * Second);
        }

        await Assert
            .That(tried)
            .IsEquivalentTo(Enumerable.Range(1, 20), CollectionOrdering.Matching);
    }

    [Test]
    [DisplayName("M2: a network with $family only is found")]
    [Arguments("IPv4")]
    [Arguments("IPv6")]
    public async Task OneFamily(string family)
    {
        var isV6 = family == "IPv6";
        var times = await SettleTimes(
            seed => new RoamingWorld(Wifi(), seed),
            world => world.Device = Mobile(50 * Ms, hasV4: !isV6, hasV6: isV6),
            limit: 6 * Second
        );

        await Assert.That(times[^1] / Ms).IsLessThanOrEqualTo(2_300);
    }

    [Test]
    [DisplayName("RFC 9000 §8.2.1: a path that drops full-size packets is not used")]
    public async Task SmallPath()
    {
        var times = await SettleTimes(
            seed => new RoamingWorld(Wifi(), seed),
            world =>
            {
                var mobile = Mobile(50 * Ms);
                mobile.Up(isV6: false).LargestPacket = 600;
                world.Device = mobile;
            },
            limit: 8 * Second
        );

        await Assert.That(times[^1] / Ms).IsLessThanOrEqualTo(3_500);
    }

    [Test]
    [DisplayName("M3: a router that forgets its mapping is followed")]
    [Arguments(50, 0)]
    [Arguments(50, 15)]
    [Arguments(0, 0)]
    public async Task NewMapping(int serverEvery, int loss)
    {
        var worlds = new List<RoamingWorld>();
        var times = await SettleTimes(
            seed =>
            {
                worlds.Add(new RoamingWorld(Wifi(loss: loss), seed, serverEvery * Ms));
                return worlds[^1];
            },
            world => (world.Device ?? throw new InvalidOperationException()).Mapping++,
            limit: 8 * Second
        );

        await Assert.That(times[Seeds * 95 / 100] / Ms).IsLessThanOrEqualTo(1_000);
        await Assert.That(worlds.TrueForAll(world => world.Opened == 1 || loss > 0)).IsTrue();
    }

    [Test]
    [DisplayName("M3: a server does not follow onto a path that carries only small packets")]
    public async Task NewMappingOntoSmallPath()
    {
        var times = await SettleTimes(
            seed => new RoamingWorld(Wifi(), seed),
            world =>
            {
                var wifi = world.Device ?? throw new InvalidOperationException();
                wifi.Mapping++;
                wifi.Down(isV6: false).LargestPacket = 600;
            },
            limit: 10 * Second
        );

        await Assert.That(times[^1] / Ms).IsLessThanOrEqualTo(4_500);
    }

    [Test]
    [DisplayName(
        "M8: a client is told nothing on a path that no longer brings it full packets, and leaves it for another"
    )]
    public async Task Narrows()
    {
        var times = await SettleTimes(
            seed => new RoamingWorld(Wifi(), seed),
            world =>
            {
                var wifi = world.Device ?? throw new InvalidOperationException();
                wifi.Down(isV6: false).LargestPacket = 1_100;
                world.Say(world.Server, 1_120);
            },
            limit: 12 * Second
        );

        await Assert.That(times[^1] / Ms).IsLessThanOrEqualTo(8_000);
    }

    [Test]
    [DisplayName("M1: a path that works only $way is left")]
    [Arguments("up")]
    [Arguments("down")]
    public async Task OneWay(string way)
    {
        var times = await SettleTimes(
            seed => new RoamingWorld(Wifi(), seed),
            world =>
            {
                var wifi = world.Device ?? throw new InvalidOperationException();
                wifi.Up(false).IsDead = way == "down";
                wifi.Down(false).IsDead = way == "up";
            },
            limit: 8 * Second
        );

        await Assert.That(times[^1] / Ms).IsLessThanOrEqualTo(4_500);
    }

    [Test]
    [DisplayName("M2: a path that wins and then dies is given up for another")]
    public async Task WinnerDies()
    {
        var times = await SettleTimes(
            seed => new RoamingWorld(Wifi(), seed),
            world =>
            {
                var mobile = Mobile(50 * Ms);
                world.Device = mobile;
                Watch();

                void Watch()
                {
                    if (world.Client.Core.Active.Socket == 0)
                    {
                        world.Clock.After(Ms, Watch);
                        return;
                    }
                    mobile.Up(false).IsDead = mobile.Down(false).IsDead = true;
                }
            },
            limit: 12 * Second
        );

        await Assert.That(times[^1] / Ms).IsLessThanOrEqualTo(7_500);
    }

    [Test]
    [DisplayName("M3: copies that arrive first from a stranger's address never take the session")]
    public async Task CopiesFirst()
    {
        for (var seed = 1UL; seed <= Seeds; seed++)
        {
            var world = new RoamingWorld(Wifi(), seed);
            world.Clock.RunUntil(3 * Second);
            world.OnUp = (packet, _, delay) =>
                world.ToServer(packet, attacker, Math.Max(0, delay - (10 * Ms)));
            var strayed = false;
            for (var i = 0; i < 1_000; i++)
            {
                world.Clock.RunUntil(world.Clock.Now + (10 * Ms));
                strayed |= world.Server.Core.Active.Remote == attacker;
            }

            await Assert.That(strayed).IsFalse();
            await Assert.That(world.IsSettled).IsTrue();
        }
    }

    [Test]
    [DisplayName(
        "M3: a stranger who relays the check, so that its address answers, and then drops everything does not keep the session, whether its copies come early or late, and the player has moved before or not"
    )]
    public async Task RelayThenDrop()
    {
        var kept = 0;
        var strayed = 0;
        for (var seed = 1UL; seed <= Seeds; seed++)
        {
            var world = new RoamingWorld(Wifi(), seed);
            world.Clock.RunUntil(3 * Second);
            if (seed % 2 == 0)
            {
                world.Device = Mobile(50 * Ms);
                await Assert.That(world.RunUntilSettled(10 * Second)).IsNotNull();
            }
            var late = world.Clock.Now + (5 * Second);
            var socket = world.Client.Core.Active.Socket;
            world.OnUp = (packet, _, delay) =>
                world.ToServer(
                    packet,
                    attacker,
                    Math.Max(0, delay + (world.Clock.Now < late ? -10 : 10) * Ms)
                );
            world.OnStray = (packet, _) =>
            {
                if (world.Server.Core.Active.Remote != attacker)
                    world.ToClient(packet, socket, 5 * Ms);
            };
            for (var i = 0; i < 2_000; i++)
            {
                world.Clock.RunUntil(world.Clock.Now + (10 * Ms));
                strayed += world.Server.Core.Active.Remote == attacker ? 1 : 0;
            }
            kept += world.Server.Core.IsOver || world.Client.Core.IsOver ? 0 : 1;
            world.OnUp = null;
            world.OnStray = null;
            await Assert.That(world.RunUntilSettled(10 * Second)).IsNotNull();
        }

        await Assert.That(kept).IsEqualTo(Seeds);
        await Assert.That(strayed / Seeds / 100.0).IsLessThan(0.1);
    }

    [Test]
    [DisplayName(
        "M5: with the network gone for good the server ends 15 s and the client 20 s after silence began, each with one Down"
    )]
    public async Task GoneForGood()
    {
        var world = new RoamingWorld(Wifi(), seed: 5);
        world.Clock.RunUntil(3 * Second);
        world.Device = null;
        var (serverEnded, clientEnded) = (0L, 0L);
        while (world.Clock.Now < 30 * Second)
        {
            world.Clock.RunUntil(world.Clock.Now + (10 * Ms));
            serverEnded =
                serverEnded == 0 && world.Server.Core.IsOver ? world.Clock.Now : serverEnded;
            clientEnded =
                clientEnded == 0 && world.Client.Core.IsOver ? world.Clock.Now : clientEnded;
        }
        world.Server.Receive(world.Clock.Now);
        world.Client.Receive(world.Clock.Now);

        await Assert.That((serverEnded / Ms) - 3_000).IsBetween(14_800, 15_200);
        await Assert.That((clientEnded / Ms) - 3_000).IsBetween(19_800, 20_200);
        await Assert.That(world.Server.DownWhy.Cause).IsEqualTo(DownCause.Timeout);
        await Assert.That(world.Client.DownWhy.Cause).IsEqualTo(DownCause.Timeout);
        await Assert
            .That(world.Server.Events.Count(kind => kind == ReceivedKind.Down))
            .IsEqualTo(1);
        await Assert
            .That(world.Client.Events)
            .IsEquivalentTo([ReceivedKind.Silent, ReceivedKind.Behind, ReceivedKind.Down]);
    }

    [Test]
    [DisplayName(
        "G: an idle hour at $loss% loss and $roundTrip ms is almost never silent, for 2 to 5 packets a second each way"
    )]
    [Arguments(0, 50)]
    [Arguments(15, 50)]
    [Arguments(15, 300)]
    [Arguments(15, 1_000)]
    public async Task IdleHour(int loss, int roundTrip)
    {
        const int hours = 4;
        var silences = 0;
        var packets = 0;
        for (var seed = 1UL; seed <= hours; seed++)
        {
            var world = new RoamingWorld(Wifi(roundTrip * Ms, loss), seed, 0, 0);
            world.Clock.RunUntil(3_600 * Second);
            world.Client.Receive(world.Clock.Now);
            world.Server.Receive(world.Clock.Now);
            silences += world.Client.Events.Count(kind => kind == ReceivedKind.Silent);
            silences += world.Server.Events.Count(kind => kind == ReceivedKind.Silent);
            packets += world.PacketsSent;
        }

        await Assert.That(silences / (2.0 * hours)).IsLessThanOrEqualTo(2);
        await Assert.That(packets / (2.0 * hours * 3_600)).IsLessThanOrEqualTo(5.5);
    }

    [Test]
    [DisplayName(
        "RFC 9000 §9.5: every path has an id of its own, and each one retired is replaced"
    )]
    public async Task Ids()
    {
        var world = new RoamingWorld(Wifi(), seed: 9);
        world.Clock.RunUntil(3 * Second);
        var active = new List<ulong?>();
        for (var i = 0; i < 20; i++)
        {
            world.Device = i % 2 == 0 ? Mobile(50 * Ms) : Wifi();
            await Assert.That(world.RunUntilSettled(6 * Second)).IsNotNull();
            world.Clock.RunUntil(world.Clock.Now + Second);
            active.Add(world.Client.ActiveId);
        }

        await Assert.That(active.Distinct().Count()).IsEqualTo(20);
        await Assert.That(world.StillOpen).IsEqualTo(1);
        await Assert.That(world.Server.Ids.Removed.Count).IsGreaterThanOrEqualTo(20);
    }
}
