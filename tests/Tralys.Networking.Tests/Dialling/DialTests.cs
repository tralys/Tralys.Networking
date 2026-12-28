using System.Collections.Concurrent;
using System.Numerics;
using Tralys.Networking.Boundary;
using Tralys.Networking.Dialling;
using Tralys.Networking.Engine;
using Tralys.Networking.Packets;
using Tralys.Networking.Paths;
using Tralys.Networking.Testing;

namespace Tralys.Networking.Tests.Dialling;

public class DialTests
{
    const long Ms = Micros.Millisecond;

    static DialWorld Run(DialSetup setup, long until = 40 * Micros.Second)
    {
        var world = new DialWorld(setup);
        world.Clock.RunUntil(until);
        return world;
    }

    static string? Judge(DialWorld world)
    {
        var (client, server) = (world.Client.Events, world.Server.Events);
        int Count(List<ReceivedKind> events, ReceivedKind kind) => events.Count(one => one == kind);
        var ends =
            $"client {world.ClientDial.At} [{string.Join(' ', client)}], server {world.ServerDial.At} [{string.Join(' ', server)}]";
        if (Count(client, ReceivedKind.Up) > 1 || Count(server, ReceivedKind.Up) > 1)
            return $"up twice: {ends}";
        if (Count(client, ReceivedKind.Down) > 1 || Count(server, ReceivedKind.Down) > 1)
            return $"down twice: {ends}";
        var isServerGone =
            world.ServerDial.At == ServerDial.Stage.Over
            || server.Contains(ReceivedKind.Down)
            || (world.ServerDial.At == ServerDial.Stage.OnTls && world.IsCut);
        return (world.ClientDial.At, world.ServerDial.At) switch
        {
            (ClientDial.Stage.OnUdp, ServerDial.Stage.OnUdp)
                when !client.Contains(ReceivedKind.Down) => server.Contains(ReceivedKind.Down)
            || world.Server.Messages.Count != 1
                ? $"the server left or misses the ticket: {ends}"
                : null,
            (ClientDial.Stage.OnTls, ServerDial.Stage.OnTls) => Hardware.Read(
                ref world.Server.Link.Address
            )
                is null
                ? null
                : $"the server sees a client on TLS at its UDP address: {ends}",
            _ when client.Contains(ReceivedKind.Down) && isServerGone => null,
            _ => $"they disagree: {ends}",
        };
    }

    [Test]
    [DisplayName(
        "S1-S7, E: whenever the TLS link is cut, both ends reach the same carrier or both end: UDP up $passesUp, down $passesDown, $loss% lost"
    )]
    [Arguments(true, true, 0)]
    [Arguments(true, true, 30)]
    [Arguments(true, false, 0)]
    [Arguments(false, true, 0)]
    public async Task Cuts(bool passesUp, bool passesDown, int loss)
    {
        var wrong = new ConcurrentQueue<string>();
        var reached = new ConcurrentDictionary<ClientDial.Stage, int>();
        Parallel.For(
            0,
            450,
            new ParallelOptions { MaxDegreeOfParallelism = 4 },
            step =>
            {
                var world = Run(
                    new DialSetup((ulong)step + 1)
                    {
                        PassesUp = passesUp,
                        PassesDown = passesDown,
                        LossPercent = loss,
                        CutAt = step * 10 * Ms,
                    }
                );
                reached.AddOrUpdate(world.ClientDial.At, 1, (_, count) => count + 1);
                if (Judge(world) is { } what)
                    wrong.Enqueue($"cut at {step * 10} ms: {what}");
            }
        );

        await Assert.That(wrong).IsEmpty();
        await Assert.That(reached.Count).IsGreaterThan(1);
        if (passesUp && passesDown)
            await Assert
                .That(reached[ClientDial.Stage.OnUdp])
                .IsGreaterThanOrEqualTo(loss == 0 ? 430 : 320);
    }

    [Test]
    [DisplayName(
        "S2-S4: whichever of its first eight UDP packets are lost, both ends of a login agree, and each costs the client no more than the wait for its next challenge"
    )]
    public async Task LostPackets()
    {
        const long unhindered = 300;
        long[] asksAt = [0, 100, 300, 700, 1_200, 1_700, 2_200, 2_700];
        var wrong = new List<string>();
        for (var lost = 0U; lost < 1 << asksAt.Length; lost++)
        {
            var world = Run(new DialSetup(lost + 1) { Lost = lost });
            var count = BitOperations.PopCount(lost);
            var latest = count < asksAt.Length ? asksAt[count] + unhindered : Micros.Never;
            if (Judge(world) is { } what)
                wrong.Add($"without packets {lost:b8}: {what}");
            else if (world.ReadyAt / Ms > latest)
                wrong.Add($"without packets {lost:b8}: up after {world.ReadyAt / Ms} ms");
        }

        await Assert.That(wrong).IsEmpty();
    }

    [Test]
    [DisplayName(
        "S2-S4: a login is on UDP after four round trips, and on TLS after 3 s where UDP is blocked"
    )]
    public async Task Times()
    {
        var ready = Enumerable
            .Range(1, 100)
            .Select(seed => Run(new DialSetup((ulong)seed), until: Micros.Second).ReadyAt / Ms)
            .Max();
        var known =
            Run(new DialSetup(1), until: 140 * Ms).ServerDial.Core?.Recovery.RoundTrip.Smoothed
            ?? 0;
        var blocked = Run(new DialSetup(1) { PassesUp = false }, until: 2_900 * Ms);
        var before = blocked.ClientDial.At;
        blocked.Clock.RunUntil(3_200 * Ms);

        await Assert.That(ready).IsLessThan(240);
        await Assert.That(known).IsLessThan(70 * Ms);
        await Assert.That(before).IsEqualTo(ClientDial.Stage.Proving);
        await Assert.That(blocked.ClientDial.At).IsEqualTo(ClientDial.Stage.OnTls);
        await Assert.That(blocked.ServerDial.At).IsEqualTo(ServerDial.Stage.OnTls);
    }

    [Test]
    [DisplayName("S1: a refused client is told why, and one without UDP on offer starts at once")]
    public async Task RefusedOrTls()
    {
        var refused = Run(new DialSetup(1) { Refusal = new Refusal(9, "too old") });
        var direct = Run(new DialSetup(1) { OffersUdp = false }, until: 100 * Ms);

        await Assert.That(refused.Refused).IsEqualTo(new Refusal(9, "too old"));
        await Assert.That(refused.Client.Events).IsEquivalentTo([ReceivedKind.Down]);
        await Assert.That(refused.ServerDial.At).IsEqualTo(ServerDial.Stage.Over);
        await Assert.That(direct.ClientDial.At).IsEqualTo(ClientDial.Stage.OnTls);
        await Assert.That(direct.ServerDial.At).IsEqualTo(ServerDial.Stage.OnTls);
    }

    [Test]
    [DisplayName(
        "S6: a client that says goodbye over UDP and chooses TLS in the same moment is over, not on TLS"
    )]
    public async Task ChoosesAfterGoodbye()
    {
        var world = new DialWorld(new DialSetup(1));
        while (world.ServerDial.Core is not { IsPathProven: true })
            world.Clock.RunUntil(world.Clock.Now + Ms);
        var packet = new byte[ShortPacket.Datagram];
        world.ClientDial.Core?.Close(CloseWord.Abort(5));
        var size = world.ClientDial.Core?.Write(packet, world.Clock.Now, out _) ?? 0;
        var core = world.ServerDial.Core;
        core.OnPacket(packet.AsSpan(0, size), core.Active, world.Clock.Now);
        Choose();

        await Assert.That(core.IsOver).IsTrue();
        await Assert.That(world.ServerDial.At).IsEqualTo(ServerDial.Stage.Over);

        void Choose()
        {
            ReadOnlySpan<byte> choice = Prologue.WriteChoice(isUdp: false);
            world.ServerDial.OnBytes(ref choice, world.Clock.Now);
        }
    }

    [Test]
    [DisplayName(
        "S6, C3: a client that names UDP before its address has answered is ended, and nobody is told there"
    )]
    public async Task UnprovenChoice()
    {
        var world = new DialWorld(new DialSetup(1) { PassesDown = false });
        world.Clock.RunUntil(500 * Ms);
        var before = world.BytesToClient;
        ReadOnlySpan<byte> choice = Prologue.WriteChoice(isUdp: true);
        world.ServerDial.OnBytes(ref choice, world.Clock.Now);
        world.Clock.RunUntil(20 * Micros.Second);

        await Assert.That(world.ServerDial.At).IsEqualTo(ServerDial.Stage.Over);
        await Assert.That(world.Server.Events).IsEmpty();
        await Assert.That(world.BytesToClient).IsEqualTo(before);
    }

    sealed class WithoutUdp : IClientDialHost
    {
        public UdpOffer? Offered { get; private set; }

        public QuicCore? CreateCore(Welcome welcome, UdpOffer offer, long now)
        {
            Offered = offer;
            return null;
        }

        public void OnRefused(Refusal refusal) { }

        public void OnFailed(DownCause cause) { }

        public void CloseUdp() { }

        public void OnWelcome(Welcome welcome) { }
    }

    [Test]
    [DisplayName("S9: a client that has no UDP to try keeps none of the keys it was offered")]
    public async Task UnusedKeys()
    {
        var host = new WithoutUdp();
        var dial = new ClientDial(
            host,
            new DialWorld.Side().Worker,
            new Hello(1, 1, "", [], []),
            0,
            NetTiming.LoginMicros
        );
        ReadOnlySpan<byte> welcome = Prologue.Write(
            1,
            1,
            15 * Micros.Second,
            5_000,
            new PathId[HeldIds.Limit],
            new SimRandom(1).Fill,
            out _
        );
        dial.OnBytes(ref welcome, 0);

        await Assert.That(dial.At).IsEqualTo(ClientDial.Stage.AwaitsStarted);
        await Assert
            .That(() => host.Offered?.ClientSecret.Seal())
            .Throws<InvalidOperationException>();
        await Assert
            .That(() => host.Offered?.ServerSecret.Open(false))
            .Throws<InvalidOperationException>();
    }

    [Test]
    [DisplayName(
        "S4: a client whose server breaks the protocol on UDP says so before it is down, and not that the server hung up"
    )]
    public async Task ServerAtFault()
    {
        var world = new DialWorld(new DialSetup(1));
        world.Clock.RunUntil(110 * Ms);
        world.ServerDial.Core?.Open();
        world.Clock.RunUntil(Micros.Second);

        await Assert.That(world.Failed).IsEqualTo((DownCause.Fault, false));
        await Assert.That(world.Client.Events).IsEquivalentTo([ReceivedKind.Down]);
    }

    [Test]
    [DisplayName("Whoever hears that a login has ended on UDP can read there that it has")]
    public async Task SaysItIsOnUdp()
    {
        var world = Run(new DialSetup(1));

        await Assert.That(world.Client.Link.Gauges.IsOnUdp).IsTrue();
        await Assert.That(world.Server.Link.Gauges.IsOnUdp).IsTrue();
    }

    [Test]
    [DisplayName("S5: a second choice behind the first ends the session")]
    public async Task SecondChoice()
    {
        var world = new DialWorld(new DialSetup(1));
        world.Clock.RunUntil(140 * Ms);
        var isProven = world.ServerDial.Core?.IsPathProven;
        ReadOnlySpan<byte> twice =
        [
            .. Prologue.WriteChoice(isUdp: true),
            .. Prologue.WriteChoice(isUdp: true),
        ];
        world.ServerDial.OnBytes(ref twice, world.Clock.Now);
        world.Clock.RunUntil(40 * Micros.Second);

        await Assert.That(isProven).IsTrue();
        await Assert.That(world.ServerDial.At).IsEqualTo(ServerDial.Stage.Over);
        await Assert.That(world.Server.Events).IsEquivalentTo([ReceivedKind.Up, ReceivedKind.Down]);
        await Assert.That(world.Client.Events).IsEquivalentTo([ReceivedKind.Down]);
    }

    [Test]
    [DisplayName(
        "S6, S7: silence before Hello ends after 8 s, before a choice and for a client after 15 s"
    )]
    public async Task Deadlines()
    {
        var world = new DialWorld(new DialSetup(1));
        var silent = new ServerDial(world, world.Server.Worker, 0);
        var undecided = new ServerDial(world, new DialWorld.Side().Worker, 0);
        ReadOnlySpan<byte> hello = Prologue.Write(new Hello(1, 1, "", [], []));
        undecided.OnBytes(ref hello, Micros.Second);
        var unanswered = world.ClientDial;
        var deadlines = (silent.Deadline, undecided.Deadline, unanswered.Deadline);
        silent.OnTime(silent.Deadline);
        undecided.OnTime(undecided.Deadline);
        unanswered.OnTime(unanswered.Deadline);

        await Assert
            .That(deadlines)
            .IsEqualTo((8 * Micros.Second, 16 * Micros.Second, 15 * Micros.Second));
        await Assert.That(silent.At).IsEqualTo(ServerDial.Stage.Over);
        await Assert.That(undecided.At).IsEqualTo(ServerDial.Stage.Over);
        await Assert.That(unanswered.At).IsEqualTo(ClientDial.Stage.Over);
        await Assert.That(world.Client.Worker.IsDown).IsTrue();
    }
}
