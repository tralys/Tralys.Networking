using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using Tralys.Networking.Boundary;
using Tralys.Networking.Dialling;
using Tralys.Networking.Endpoints;
using Tralys.Networking.Links;
using Tralys.Networking.Testing;
using TUnit.Assertions.Enums;

namespace Tralys.Networking.Tests.Endpoints;

[ParallelGroup(RealTime.Group)]
public class GateTests
{
    readonly Hands time = new();
    readonly Counters counters;

    public GateTests() => counters = new Counters(null, time);

    static NetAddress V4(int last, int third = 0) =>
        NetAddress.From(new IPEndPoint(new IPAddress([10, 0, (byte)third, (byte)last]), 1));

    static NetAddress V6(int site, int subscriber, int host = 1) =>
        NetAddress.From(
            new IPEndPoint(IPAddress.Parse($"2001:db8:{site:x}:{subscriber:x}::{host:x}"), 1)
        );

    AcceptGate Gate(
        int inAll = 100,
        int perNetwork = 100,
        int perSubscriber = 100,
        int handshaking = 1_000
    ) =>
        Gate(
            new GateLimits(handshaking, handshaking, handshaking),
            new GateLimits(inAll, perNetwork, perSubscriber)
        );

    AcceptGate Gate(GateLimits handshaking, GateLimits waiting, int seats = 1_000) =>
        new(handshaking, waiting, seats, counters, time);

    static Admission Enter(AcceptGate gate, NetAddress address, bool hasSpoken = true)
    {
        var admission = gate.TryEnter(address) ?? throw new InvalidOperationException("no place");
        if (hasSpoken)
            admission.Hear();
        return admission;
    }

    [Test]
    [DisplayName(
        "H4: a full place goes to the newcomer from whoever has said nothing, oldest first, then from who has kept us waiting longest"
    )]
    public async Task WhoGoes()
    {
        var gate = Gate(inAll: 4);
        var gone = new List<int>();
        var admissions = new List<Admission>();
        for (var i = 0; i < 4; i++)
        {
            var admission = Enter(gate, V4(i), hasSpoken: i is 0 or 3);
            var number = i;
            admission.TryHandOver(() => gone.Add(number));
            admissions.Add(admission);
            time.Pass(0.1);
        }
        time.Pass(4.1);
        Enter(gate, V4(10)).TryHandOver(() => gone.Add(10));
        Enter(gate, V4(11)).TryHandOver(() => gone.Add(11));
        foreach (var admission in new[] { admissions[3], admissions[0] })
        {
            admission.Hear();
            time.Pass(0.1);
        }
        var isRefused = gate.TryEnter(V4(12)) is null;
        time.Pass(3.95);
        Enter(gate, V4(13));

        await Assert
            .That(gone[..2])
            .IsEquivalentTo([1, 2], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(isRefused).IsTrue();
        await Assert.That(gone[2..]).IsEquivalentTo([10]);
        await Assert.That(gate.Count).IsEqualTo(4);
    }

    [Test]
    [DisplayName("H4: an address is an IPv4 one or an IPv6 /64, and a network a /24 or a /48")]
    public async Task WhoCountsAsOne()
    {
        var gate = Gate(inAll: 20, perSubscriber: 2, perNetwork: 3);
        for (var i = 0; i < 10; i++)
            Enter(gate, V6(100 + i, 1));
        Enter(gate, V6(1, 1, host: 1));
        Enter(gate, V6(1, 1, host: 2));
        var sameSubscriber = gate.TryEnter(V6(1, 1, host: 3));
        Enter(gate, V6(1, 2));
        var sameNetwork = gate.TryEnter(V6(1, 3));
        var otherNetwork = gate.TryEnter(V6(2, 1));
        for (var i = 1; i <= 3; i++)
            Enter(gate, V4(i));

        await Assert.That(sameSubscriber).IsNull();
        await Assert.That(sameNetwork).IsNull();
        await Assert.That(otherNetwork).IsNotNull();
        await Assert.That(gate.TryEnter(V4(4))).IsNull();
        await Assert.That(gate.TryEnter(V4(4, third: 1))).IsNotNull();
    }

    [Test]
    [DisplayName(
        "H4: those who have said hello no longer count as shaking hands, and those who leave count no more"
    )]
    public async Task Leaving()
    {
        var gate = Gate(inAll: 3, handshaking: 1);
        var first = Enter(gate, V4(1));
        var whileShaking = gate.TryEnter(V4(2));
        first.EndHandshake();
        var second = Enter(gate, V4(2));
        second.EndHandshake();
        Enter(gate, V4(3)).EndHandshake();
        var whenFull = gate.TryEnter(V4(4));
        first.Leave();
        first.Leave();

        await Assert.That(whileShaking).IsNull();
        await Assert.That(whenFull).IsNull();
        await Assert.That(gate.TryEnter(V4(4))).IsNotNull();
        await Assert.That(gate.Count).IsEqualTo(3);
    }

    [Test]
    [DisplayName(
        "H4: however many have come and gone, an address may pass its share while half of the places are free: they said hello $saysHello"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ComeAndGone(bool saysHello)
    {
        var gate = Gate(new(20, 4, 4), new GateLimits(1_000, 1_000, 1_000));
        for (var i = 0; i < 40; i++)
        {
            var one = Enter(gate, V4(i, third: 1));
            if (saysHello)
                one.EndHandshake();
            one.Leave();
        }
        var together = Enumerable
            .Range(0, 8)
            .Count(_ => gate.TryEnter(V4(1), hasSpoken: true) is not null);

        await Assert.That(together).IsEqualTo(8);
    }

    [Test]
    [DisplayName(
        "H4: a newcomer that gets in costs one place at most, and one that does not costs none"
    )]
    public async Task OneForOne()
    {
        var gone = new List<string>();
        var crowded = Gate(inAll: 40, perNetwork: 6, perSubscriber: 4);
        for (var i = 0; i < 19; i++)
            Enter(crowded, V4(i < 16 ? 10 + i : 1));
        Enter(crowded, V4(1), hasSpoken: false).TryHandOver(() => gone.Add("silent"));
        var isIn = crowded.TryEnter(V4(1)) is not null;

        var shaken = Gate(new(6, 3, 3), new GateLimits(10, 10, 2));
        for (var i = 0; i < 2; i++)
        {
            var over = Enter(shaken, V4(1));
            over.EndHandshake();
            over.EndSession();
            over.TryHandOver(() => gone.Add("over"));
        }
        for (var i = 0; i < 3; i++)
            Enter(shaken, V4(10 + i));
        var isRefused = shaken.TryEnter(V4(1)) is null;

        await Assert.That(isIn && isRefused).IsTrue();
        await Assert.That(gone).IsEquivalentTo(["silent"]);
        await Assert.That(shaken.Held).IsEqualTo(5);
    }

    [Test]
    [DisplayName(
        "H4: with no connection to spare nobody goes who has none, being over or not in yet"
    )]
    public async Task NoSeatToGive()
    {
        var all = new GateLimits(100, 100, 100);
        var gate = Gate(all, all, seats: 1);
        var gone = new List<int>();
        for (var i = 1; i <= 2; i++)
        {
            var number = i;
            var one = Enter(gate, V4(i), hasSpoken: false);
            one.TryHandOver(() => gone.Add(number));
            if (i > 1)
                continue;
            gate.TrySeat(one);
            one.EndSession();
        }
        var player = Enter(gate, V4(3));
        var isPlayerSeated = gate.TrySeat(player);
        player.Admit();
        var isSeated = gate.TrySeat(Enter(gate, V4(4)));

        await Assert.That(isPlayerSeated).IsTrue();
        await Assert.That(isSeated).IsFalse();
        await Assert.That(gone).IsEmpty();
    }

    [Test]
    [DisplayName(
        "H4: whoever lost its place while it still shook hands gets no connection, and is counted as turned away once"
    )]
    public async Task EvictedUnseated()
    {
        var gate = Gate(inAll: 1);
        var evicted = Enter(gate, V4(1), hasSpoken: false);
        var newcomer = Enter(gate, V4(2));
        var isSeated = gate.TrySeat(evicted);
        evicted.TurnAway();

        await Assert.That(isSeated).IsFalse();
        await Assert.That(newcomer.HasLeft).IsFalse();
        await Assert.That((gate.Held, gate.Seated)).IsEqualTo((1, 0));
        await Assert.That(counters[Counted.TurnedAway]).IsEqualTo(1);
    }

    [Test]
    [DisplayName(
        "H4: whoever is over and never said hello counts among those shaking hands, and is the first of them to go"
    )]
    public async Task OverWithoutHello()
    {
        var gate = Gate(handshaking: 2);
        var over = Enter(gate, V4(1));
        over.EndSession();
        Enter(gate, V4(2));
        Enter(gate, V4(3));

        await Assert.That(over.HasLeft).IsTrue();
        await Assert.That(gate.Held).IsEqualTo(2);
        await Assert.That(counters[Counted.TurnedAway]).IsEqualTo(0);
    }

    [Test]
    [DisplayName(
        "H4: however many are over, an address may pass its share while those still there leave half of the places free, and no longer"
    )]
    public async Task OverMakesNothingShort()
    {
        var gate = Gate(new GateLimits(1_000, 1_000, 1_000), new GateLimits(200, 200, 16));
        for (var i = 0; i < 150; i++)
            Enter(gate, V4(i), hasSpoken: true).EndSession();
        var players = Enumerable.Range(0, 130).Count(_ => TryEnter(gate));

        await Assert.That(gate.Held).IsLessThanOrEqualTo(200);
        await Assert.That(players).IsEqualTo(100);

        static bool TryEnter(AcceptGate gate)
        {
            var player = gate.TryEnter(V4(1, third: 9), hasSpoken: true);
            player?.EndHandshake();
            return player is not null;
        }
    }

    [Test]
    [DisplayName(
        "H4: whoever is over holds a place only until somebody wants it, the one that ended first before all others, and is not counted meanwhile"
    )]
    public async Task OverGoesFirst()
    {
        var gate = Gate(inAll: 4);
        var gone = new List<int>();
        var all = Enumerable
            .Range(1, 4)
            .Select(i =>
            {
                var one = Enter(gate, V4(i), hasSpoken: i > 1);
                one.TryHandOver(() => gone.Add(i));
                return one;
            })
            .ToList();
        time.Pass(3);
        all[3].EndSession();
        time.Pass(1);
        all[2].EndSession();
        var counted = gate.Count;
        var held = gate.Held;
        Enter(gate, V4(5));
        Enter(gate, V4(6));

        await Assert.That(counted).IsEqualTo(2);
        await Assert.That(held).IsEqualTo(4);
        await Assert.That(gone).IsEquivalentTo([4, 3], CollectionOrdering.Matching);
    }

    [Test]
    [DisplayName(
        "H4: 5,000 silent connections a second leave somebody at their address 90 ms to speak, and everybody else half of the places"
    )]
    public async Task FloodedAddress()
    {
        var defaults = new NetServerOptions { Listen = new IPEndPoint(IPAddress.Any, 0) };
        var gate = Gate(defaults.Handshaking, defaults.NotLoggedIn);
        var gone = 0;
        Flood(5_000);
        for (var i = 0; i < 10; i++)
        {
            var player = Enter(gate, V4(1), hasSpoken: false);
            player.TryHandOver(() => gone++);
            Flood(450);
            player.Hear();
            player.EndHandshake();
            Flood(100);
        }
        var held = gate.Count;
        for (var i = 0; i < 400; i++)
            Enter(gate, V4(1, third: i % 200));

        await Assert.That(gone).IsEqualTo(0);
        await Assert.That(held).IsLessThanOrEqualTo(522);

        void Flood(int many)
        {
            for (; many > 0; many--, time.Pass(0.000_2))
                gate.TryEnter(V4(1));
        }
    }

    [Test]
    [DisplayName(
        "H4: strangers at one address who keep talking take no more than half of the places"
    )]
    public async Task TalkersAtOneAddress()
    {
        var gate = Gate(inAll: 40, perNetwork: 6, perSubscriber: 4);
        var many = 0;
        for (; many < 100 && gate.TryEnter(V4(1)) is { } talker; many++)
        {
            talker.Hear();
            talker.EndHandshake();
        }
        for (var i = 0; i < 20; i++)
            Enter(gate, V4(1, third: 1 + i)).EndHandshake();

        await Assert.That(many).IsEqualTo(20);
        await Assert.That(gate.TryEnter(V4(1, third: 30))).IsNull();
    }

    [Test]
    [DisplayName(
        "H4: whoever has logged in takes no place until it is over, and then the one that ended first makes room, never one still there, nor is it let off for being admitted late"
    )]
    public async Task AdmittedThenOver()
    {
        var gate = Gate(inAll: 3);
        var gone = new List<int>();
        var admitted = Enumerable
            .Range(1, 4)
            .Select(i =>
            {
                var one = Enter(gate, V4(i));
                one.TryHandOver(() => gone.Add(i));
                one.Admit();
                return one;
            })
            .ToList();
        var whileIn = gate.Held;
        Enter(gate, V4(9)).TryHandOver(() => gone.Add(9));
        foreach (var i in (int[])[2, 0, 3, 1])
        {
            time.Pass(1);
            admitted[i].EndSession();
            admitted[i].Admit();
        }
        var held = gate.Held;
        foreach (var one in admitted)
            one.Leave();

        await Assert.That(whileIn).IsEqualTo(0);
        await Assert.That(gone).IsEquivalentTo([3, 1], CollectionOrdering.Matching);
        await Assert.That(held).IsEqualTo(3);
        await Assert.That(gate.Held).IsEqualTo(1);
    }

    [Test]
    [DisplayName(
        "H4: strangers that log in, break the rules and keep their links open hold no more than the places of their address"
    )]
    public async Task AdmittedStrangers()
    {
        using var place = new RealPlace(options =>
            options with
            {
                UdpPorts = [],
                NotLoggedIn = new GateLimits(100, 100, 4),
            }
        );
        place.OnServer = one =>
        {
            if (one.Kind == ReceivedKind.Up)
                one.Connection.Admit();
        };
        var strangers = new List<SslStream>();
        for (var i = 0; i < 12; i++)
        {
            var socket = new TcpClient(AddressFamily.InterNetworkV6);
            socket.Connect(IPAddress.IPv6Loopback, place.Server.LocalEndPoint.Port);
            var stream = new SslStream(socket.GetStream());
            stream.AuthenticateAsClient(TlsSettings.ForClient("localhost", []));
            stream.Write(Prologue.Write(new Hello(Prologue.Version, 262_144, "stranger", [], [])));
            strangers.Add(stream);
            var up = i + 1;
            place.Until(() => place.AtServer.Count(ReceivedKind.Up) == up);
            stream.Write([0]);
            place.Until(() => place.AtServer.Count(ReceivedKind.Down) == up);
        }
        // Whoever is put out is gone once its worker has looked.
        place.Step();
        var held = place.Server.Held.Sessions;
        foreach (var stream in strangers)
            stream.Dispose();

        await Assert.That(held).IsLessThanOrEqualTo(4);
    }

    [Test]
    [DisplayName(
        "H4: strangers that are refused and keep their links open hold no more than the places of their address"
    )]
    public async Task RefusedStrangers()
    {
        using var place = new RealPlace(options =>
            options with
            {
                NotLoggedIn = new GateLimits(100, 100, 4),
            }
        );
        var strangers = new List<SslStream>();
        for (var i = 0; i < 12; i++)
        {
            var socket = new TcpClient(AddressFamily.InterNetworkV6);
            socket.Connect(IPAddress.IPv6Loopback, place.Server.LocalEndPoint.Port);
            var stream = new SslStream(socket.GetStream());
            stream.AuthenticateAsClient(TlsSettings.ForClient("localhost", []));
            stream.Write(Prologue.Write(new Hello(99, 262_144, "old", [], [])));
            strangers.Add(stream);
            var refused = i + 1L;
            place.Until(() => place.Server.Stats.Refused == refused);
        }
        place.Step();
        var held = place.Server.Held.Sessions;
        var (_, heard, _) = place.Connect();
        place.Until(() => heard.Has(ReceivedKind.Up));
        foreach (var stream in strangers)
            stream.Dispose();

        await Assert.That(held).IsLessThanOrEqualTo(4);
    }

    [Test]
    [DisplayName("M6: a pause from before an endpoint was made is none of its business")]
    public async Task EarlierPauses()
    {
        var sim = new SimTime();
        sim.Pause(TimeSpan.FromSeconds(60));
        var clock = new RunningClock(sim, () => sim.StoodStill);
        sim.Advance(TimeSpan.FromSeconds(1));
        clock.Advance(0);

        await Assert.That(clock.Now).IsEqualTo(Micros.Second);
    }

    [Test]
    [DisplayName("M6: of a pause of the process 250 ms count, and a wait that was planned does")]
    public async Task Pauses()
    {
        var clock = new RunningClock(time, stoodStill: null);
        time.Pass(0.2);
        var isPause = clock.Advance(0);
        var atFirst = clock.Now;
        time.Pass(3);
        var isLong = clock.Advance(planned: 100 * Micros.Millisecond);
        var afterPause = clock.Now;
        time.Pass(2);
        var isPlanned = clock.Advance(planned: 2 * Micros.Second);

        await Assert.That(isPause || isPlanned).IsFalse();
        await Assert.That(isLong).IsTrue();
        await Assert.That(atFirst).IsEqualTo(200 * Micros.Millisecond);
        await Assert.That(afterPause).IsEqualTo(550 * Micros.Millisecond);
        await Assert.That(clock.Now).IsEqualTo(2_550 * Micros.Millisecond);
        await Assert.That(clock.ToTimestamp(clock.Now)).IsEqualTo(time.GetTimestamp());
    }

    [Test]
    [DisplayName("A worker's timer is nearer by whatever went by since its last pass")]
    public async Task WorkInBetween()
    {
        var clock = new RunningClock(time, stoodStill: null);
        clock.Advance(0);
        time.Pass(0.4);
        var untilDue = clock.Until(Micros.Second);
        time.Pass(3);

        await Assert.That(untilDue).IsEqualTo(600 * Micros.Millisecond);
        await Assert.That(clock.Until(Micros.Second)).IsEqualTo(0);
    }

    [Test]
    [DisplayName(
        "M6: a worker's planned sleep counts in full, and one it was woken from explains no pause after it"
    )]
    public async Task Sleeps()
    {
        var sleeper = Worker(TimeProvider.System, out _);
        sleeper.Pump();
        sleeper.Park(TimeSpan.FromMilliseconds(300));
        sleeper.Pump();
        var woken = Worker(time, out var lane);
        lane.Bell.Wake();
        woken.Park(TimeSpan.FromSeconds(10));
        time.Pass(3);
        woken.Pump();

        await Assert.That(sleeper.Clock.Now).IsGreaterThan(270 * Micros.Millisecond);
        await Assert.That(woken.Clock.Now).IsEqualTo(250 * Micros.Millisecond);

        static ServerWorker Worker(TimeProvider time, out Lane<Hardware> lane)
        {
            var loop = new LoopSide<Hardware>(1, 4, 1 << 17, new BlockPool<Hardware>());
            lane = loop.Lanes[0];
            var options = new NetServerOptions
            {
                Listen = new IPEndPoint(IPAddress.Loopback, 0),
                Time = time,
            };
            return new ServerWorker(
                options,
                loop,
                new LoopThread(),
                new Counters(null, time),
                0,
                null
            );
        }
    }

    [Test]
    [DisplayName(
        "M6: a server that stands still for 17 s keeps its connections, over UDP and over TLS: $offersUdp"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task StandsStill(bool offersUdp)
    {
        using var place = new RealPlace(options =>
            options with
            {
                UdpPorts = offersUdp ? [0] : [],
                Time = time,
            }
        );
        var (_, heard, connection) = place.Connect(options => options with { Time = time });
        place.Until(() =>
        {
            time.Pass(0.001);
            return heard.Has(ReceivedKind.Up) && place.AtServer.Has(ReceivedKind.Up);
        });
        // What still waited in a socket would be read first, and end the silence.
        for (var i = 0; i < 50; i++)
            place.Step();
        place.AtServer[0].Connection.Append([1]);
        place.Server.Flush();
        time.Pass(17);
        for (var i = 0; i < 500; i++)
        {
            place.Step();
            time.Pass(0.001);
        }
        connection.Append([1]);
        for (var i = 0; i < 500 && !place.AtServer.Has(ReceivedKind.Message); i++)
        {
            place.Step();
            time.Pass(0.001);
        }

        await Assert.That(heard.Has(ReceivedKind.Down) || heard.Has(ReceivedKind.Silent)).IsFalse();
        await Assert.That(place.AtServer.Has(ReceivedKind.Down)).IsFalse();
        await Assert.That(place.AtServer.Has(ReceivedKind.Message)).IsTrue();
    }

    [Test]
    [DisplayName(
        "H4: a client logs in while a stranger on its own address holds every place with connections that say nothing"
    )]
    public async Task CrowdedByStrangers()
    {
        using var place = new RealPlace(options =>
            options with
            {
                Handshaking = new GateLimits(20, 20, 20),
            }
        );
        var strangers = new List<Socket>();
        for (var i = 0; i < 60; i++)
        {
            var socket = new Socket(
                AddressFamily.InterNetworkV6,
                SocketType.Stream,
                ProtocolType.Tcp
            );
            await socket.ConnectAsync(
                new IPEndPoint(IPAddress.IPv6Loopback, place.Server.LocalEndPoint.Port)
            );
            strangers.Add(socket);
        }
        var (_, heard, _) = place.Connect();
        var took = place.Until(() => heard.Has(ReceivedKind.Up));
        foreach (var socket in strangers)
            socket.Dispose();

        await Assert.That(took.TotalSeconds).IsLessThan(7);
        await Assert.That(place.Server.Stats.NotLoggedIn).IsLessThanOrEqualTo(21);
    }
}
