using Tralys.Networking.Packets;
using Tralys.Networking.Paths;
using Tralys.Networking.Speed;
using Tralys.Networking.Testing;
using TUnit.Assertions.Enums;

namespace Tralys.Networking.Tests.Engine;

public class ServerMoveTests
{
    const long Ms = Micros.Millisecond;

    static Route At(int host, int port = 1) => new(new NetAddress((UInt128)host, (ushort)port), 0);

    static long ChallengeTo(ScriptedPeer peer, Route to, long now) =>
        peer.Read(now)
            .Single(packet => packet.To == to)
            .Frames.Single(frame => frame.Type == FrameType.PathChallenge)
            .Values[0];

    static void DoubleWindow(End end, ScriptedPeer peer)
    {
        end.Append(new byte[60_000]);
        foreach (var packet in peer.Read(0))
            peer.Ack(40 * Ms, (packet.Number, packet.Number));
    }

    [Test]
    [DisplayName(
        "RFC 9000 §8.2.2 and §9.4: an answer proves the address asked, whichever it comes from, and a move starts speed control over"
    )]
    public async Task AnswerFromElsewhere()
    {
        var speed = new Cubic();
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true) { Speed = speed });
        DoubleWindow(end, peer);
        var before = speed.Window;
        peer.From = At(1);
        peer.Send([FrameType.Ping, .. new byte[1_100]], 50 * Ms);
        var challenge = ChallengeTo(peer, At(1), 50 * Ms);
        peer.From = default;
        peer.Send($"1b {challenge:x16}", 51 * Ms);

        await Assert.That(end.Core.Active).IsEqualTo(At(1));
        await Assert.That(before).IsEqualTo(20 * ShortPacket.Datagram);
        await Assert.That(speed.Window).IsEqualTo(10 * ShortPacket.Datagram);
    }

    [Test]
    [DisplayName(
        "M5: a server that follows a client to an address that has answered waits for it 15 s from then"
    )]
    public async Task WaitsAfterAMove()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        end.Append(new byte[10]);
        Pass(0, 14_800);
        peer.From = At(1);
        peer.Send([FrameType.Ping, .. new byte[1_100]], 14_800 * Ms);
        peer.Send($"1b {ChallengeTo(peer, At(1), 14_800 * Ms):x16}", 14_900 * Ms);
        var moved = end.Core.Active;
        Pass(14_900, 29_800);
        var isStillThere = !end.Core.IsOver;
        Pass(29_800, 30_000);

        await Assert.That(moved).IsEqualTo(At(1));
        await Assert.That(isStillThere).IsTrue();
        await Assert.That(end.Core.IsOver).IsTrue();

        void Pass(int from, int to)
        {
            for (var now = from * Ms; now <= to * Ms; now += 10 * Ms)
            {
                if (end.Core.Deadline(now) <= now)
                    end.Core.OnDeadline(now);
                peer.Read(now);
            }
        }
    }

    [Test]
    [DisplayName(
        "M3: an old packet copied from where the client was does not take the session back there"
    )]
    public async Task OldCopyFromHome()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true) { First = At(1) });
        peer.From = At(1);
        var old = peer.Seal([FrameType.Ping]);
        peer.Deliver(old.ToArray(), 0);
        peer.From = At(1, port: 2);
        peer.Send([FrameType.Ping, .. new byte[1_100]], Ms);
        peer.Send($"1b {ChallengeTo(peer, peer.From, Ms):x16} 01", 2 * Ms);
        var moved = end.Core.Active;
        peer.From = At(1);
        peer.Deliver(old.ToArray(), 3 * Ms);

        await Assert.That(moved).IsEqualTo(At(1, port: 2));
        await Assert.That(end.Core.Active).IsEqualTo(moved);
    }

    [Test]
    [DisplayName(
        "RFC 9000 §9.4: a move to another port of the same host keeps the round trip and the speed"
    )]
    public async Task PortOnlyMove()
    {
        var speed = new Cubic();
        var (end, peer) = ScriptedPeer.With(
            new EndSetup(IsServer: true) { Speed = speed, First = At(1) }
        );
        peer.From = At(1);
        DoubleWindow(end, peer);
        peer.From = At(1, port: 2);
        peer.Send([FrameType.Ping, .. new byte[1_100]], 50 * Ms);
        peer.Send($"1b {ChallengeTo(peer, peer.From, 50 * Ms):x16}", 60 * Ms);

        await Assert.That(end.Core.Active).IsEqualTo(peer.From);
        await Assert.That(end.Core.Recovery.RoundTrip.Smoothed).IsEqualTo(40 * Ms);
        await Assert.That(speed.Window).IsEqualTo(20 * ShortPacket.Datagram);
    }

    [Test]
    [DisplayName(
        "M3: after a move to another host the first round trip is what the answer took, $took ms, and at most the usual 333 ms"
    )]
    [Arguments(60, 60)]
    [Arguments(2_000, 333)]
    public async Task MeasuredByTheAnswer(int took, int expected)
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        peer.From = At(1);
        peer.Send([FrameType.Ping, .. new byte[1_100]], 0);
        peer.Send($"1b {ChallengeTo(peer, At(1), 0):x16}", took * Ms);

        await Assert.That(end.Core.Active).IsEqualTo(At(1));
        await Assert.That(end.Core.Recovery.RoundTrip.Smoothed).IsEqualTo(expected * Ms);
    }

    static ServerPaths ProvenAt(Route first)
    {
        var entropy = new EntropySource(new SimRandom(1).Fill);
        return new(first, new IssuedIds(End.Numbered(End.FirstIds), new CountingIds()), entropy);
    }

    static PathMove? Prove(ServerPaths paths, Route route, long now, int timeout = 100, long id = 0)
    {
        paths.OnPacket(route, ShortPacket.Datagram);
        paths.OnNewest(route, id, timeout * Ms, now);
        while (paths.TryTake(timeout * Ms, now, out var probe))
            if (probe.Route == route && probe.Challenge is { } challenge)
                return paths.OnAnswer(challenge, timeout * Ms, now);
        return null;
    }

    [Test]
    [DisplayName("M9: a server follows three moves a second, and the next one after that")]
    public async Task MovesPerSecond()
    {
        var paths = ProvenAt(At(0));
        var moves = Prove(paths, At(1), 0) is null ? 0 : 1;
        for (var i = 1; i <= 20; i++)
            moves += paths.OnNewest(At(i % 2), 0, 100 * Ms, i * 49 * Ms) is null ? 0 : 1;
        var next = At(paths.Active == At(0) ? 1 : 0);
        var later = paths.OnNewest(next, 0, 100 * Ms, Micros.Second);

        await Assert.That(moves).IsEqualTo(3);
        await Assert.That(later).IsNotNull();
    }

    // The client is at 0 with id 0, and strangers at 1 and 2 have had a check relayed, so both are proven.
    static ServerPaths Besieged()
    {
        var paths = ProvenAt(At(0));
        paths.OnNewest(At(0), 0, 100 * Ms, 0);
        for (var stranger = 1; stranger <= 2; stranger++)
        {
            Prove(paths, At(stranger), stranger * 10 * Micros.Second);
            paths.OnNewest(At(0), 0, 100 * Ms, stranger * 10 * Micros.Second);
        }
        return paths;
    }

    [Test]
    [DisplayName(
        "M3: a late copy of the newest packet from an address the session once strayed to does not take it back there"
    )]
    public async Task LateCopy()
    {
        var paths = Besieged();
        paths.OnCopyOfNewest(At(1), 0, 100 * Ms, 30 * Micros.Second);
        var afterCopy = paths.Active;
        paths.OnNewest(At(5), 1, 100 * Ms, 40 * Micros.Second);
        Prove(paths, At(5), 40 * Micros.Second);
        var moved = paths.Active;
        paths.OnCopyOfNewest(At(0), 1, 100 * Ms, 50 * Micros.Second);

        await Assert.That(afterCopy).IsEqualTo(At(0));
        await Assert.That(moved).IsEqualTo(At(5));
        await Assert.That(paths.Active).IsEqualTo(At(5));
    }

    [Test]
    [DisplayName(
        "M3: a stranger whose copy of the first packet after a move came first is shut out by the original"
    )]
    public async Task CopiedAfterAMove()
    {
        var paths = Besieged();
        Prove(paths, At(5), 30 * Micros.Second, id: 1);
        paths.OnNewest(At(1), 1, 100 * Ms, 31 * Micros.Second);
        var strayed = paths.Active;
        paths.OnCopyOfNewest(At(5), 1, 100 * Ms, 32 * Micros.Second);

        await Assert.That(strayed).IsEqualTo(At(1));
        await Assert.That(paths.Active).IsEqualTo(At(5));
    }

    [Test]
    [DisplayName(
        "M3: a stranger's copy from a third address does not send the session back to a port its client has left"
    )]
    public async Task CopyFromAThirdAddress()
    {
        var paths = Besieged();
        Prove(paths, At(0, port: 2), 30 * Micros.Second);
        paths.OnCopyOfNewest(At(2), 0, 100 * Ms, 31 * Micros.Second);

        await Assert.That(paths.Active).IsEqualTo(At(0, port: 2));
    }

    [Test]
    [DisplayName(
        "M3: however many addresses a stranger sends from, the one where the id in use was first accepted is not forgotten"
    )]
    public async Task HomeIsKept()
    {
        var paths = Besieged();
        paths.OnNewest(At(1), 0, 100 * Ms, 30 * Micros.Second);
        for (var other = 10; other < 20; other++)
            paths.OnPacket(At(other), 100);
        paths.OnCopyOfNewest(At(0), 0, 100 * Ms, 31 * Micros.Second);

        await Assert.That(paths.Active).IsEqualTo(At(0));
    }

    [Test]
    [DisplayName(
        "M3: for a ninth address the one heard longest ago goes, not the one known longest"
    )]
    public async Task HeardLongestAgo()
    {
        var paths = Besieged();
        for (var other = 10; other < 15; other++)
            paths.OnPacket(At(other), 100);
        paths.OnPacket(At(1), 100);
        paths.OnPacket(At(20), 100);
        paths.OnNewest(At(1), 0, 100 * Ms, 30 * Micros.Second);

        await Assert.That(paths.Active).IsEqualTo(At(1));
    }

    [Test]
    [DisplayName(
        "RFC 9000 §8.2.1: a new address is asked at once and after a second, however many packets come from it"
    )]
    public async Task AsksBySeconds()
    {
        var paths = ProvenAt(At(0));
        paths.OnPacket(At(1), 100 * ShortPacket.Datagram);
        var asked = new List<long>();
        for (var now = 0L; now < 2 * Micros.Second; now += 100 * Ms)
        {
            paths.OnNewest(At(1), 0, 100 * Ms, now);
            while (paths.TryTake(100 * Ms, now, out _))
                asked.Add(now / Ms);
        }

        await Assert.That(asked).IsEquivalentTo([0L, 1_000L], CollectionOrdering.Matching);
    }

    [Test]
    [DisplayName(
        "RFC 9000 §9.4: the timeout is not doubled on a new path for what went unanswered on the old"
    )]
    public async Task TimeoutStartsOver()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        end.Append(new byte[10]);
        peer.Read(0);
        var now = 8 * Micros.Second;
        peer.Run(now);
        peer.From = At(1);
        peer.Send([FrameType.Ping, .. new byte[1_100]], now);
        peer.Send($"1b {ChallengeTo(peer, At(1), now):x16}", now);
        peer.Read(now);

        await Assert.That(end.Core.Active).IsEqualTo(At(1));
        await Assert
            .That(end.Core.Recovery.Deadline - now)
            .IsEqualTo(end.Core.Recovery.RoundTrip.Timeout);
    }

    [Test]
    [DisplayName(
        "M3: two strangers taking turns are both shut out by the first original, until the client uses a new id"
    )]
    public async Task TwoStrangers()
    {
        var paths = Besieged();
        var now = 30 * Micros.Second;
        paths.OnNewest(At(1), 0, 100 * Ms, now);
        paths.OnNewest(At(2), 0, 100 * Ms, now + Ms);
        var strayed = paths.Active;
        paths.OnCopyOfNewest(At(0), 0, 100 * Ms, now + (2 * Ms));
        var isBack = paths.Active == At(0);
        var question = default(ProbingPacket);
        while (question.Route != At(2) && paths.TryTake(100 * Ms, now + (2 * Ms), out question)) { }
        paths.OnNewest(At(1), 0, 100 * Ms, now + (3 * Ms));
        paths.OnNewest(At(2), 0, 100 * Ms, now + (4 * Ms));
        paths.OnAnswer(question.Challenge ?? 0, 100 * Ms, now + (400 * Ms));
        var isHeld = paths.Active == At(0);
        paths.OnNewest(At(1), 1, 100 * Ms, now + (2 * Micros.Second));
        var withNewId = paths.Active;
        paths.OnNewest(At(2), 1, 100 * Ms, now + (4 * Micros.Second));

        await Assert.That(question.Challenge).IsNotNull();
        await Assert.That(strayed).IsEqualTo(At(2));
        await Assert.That(isBack && isHeld).IsTrue();
        await Assert.That(withNewId).IsEqualTo(At(1));
        await Assert.That(paths.Active).IsEqualTo(At(2));
    }

    [Test]
    [DisplayName(
        "M3, M4: a client heard from two new addresses at once is answered at both, however many it has had"
    )]
    public async Task TwoAtOnce()
    {
        var (_, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        var now = 0L;
        for (var i = 1; i <= 9; i++, now += Micros.Second)
        {
            peer.From = At(i);
            peer.Send("01", now);
            var asked = peer.Read(now)
                .SelectMany(packet => packet.Frames)
                .First(frame => frame.Type == FrameType.PathChallenge);
            peer.Send($"1b {asked.Values[0]:x16}", now);
            peer.Read(now);
        }
        peer.From = At(20);
        peer.Send($"1a 0102030405060708 {new string('0', 2_200)}", now);
        peer.From = At(21);
        peer.Send($"01 {new string('0', 2_200)}", now);
        var said = peer.Read(now);

        await Assert
            .That(said.Exists(one => one.To == At(20) && one.Has(FrameType.PathResponse)))
            .IsTrue();
        await Assert
            .That(said.Exists(one => one.To == At(21) && one.Has(FrameType.PathChallenge)))
            .IsTrue();

        static Route At(int port) =>
            new(NetAddress.From(new System.Net.IPEndPoint(0x0100_000A, port)), 0);
    }

    [Test]
    [DisplayName("M4: an address that has not answered gets at most 3 times what it sent")]
    public async Task Amplification()
    {
        var paths = ProvenAt(At(0));
        var sent = 0;
        paths.OnPacket(At(1), 100);
        paths.OnNewest(At(1), 0, 100 * Ms, 0);
        for (var now = 0L; now < 20 * Micros.Second; now += 100 * Ms)
        {
            paths.OnChallenge(At(1), now);
            paths.OnNewest(At(1), 0, 100 * Ms, now);
            while (paths.TryTake(100 * Ms, now, out var probe))
                sent += probe.Size;
        }

        await Assert.That(sent).IsBetween(200, 300);
    }

    [Test]
    [DisplayName(
        "RFC 9000 §8.2.4 and §9.3.3: a new address is asked at 0 and 1 s and given up at 3 s, and the one left is asked too"
    )]
    public async Task Asks()
    {
        var paths = ProvenAt(At(0));
        paths.OnPacket(At(1), 5_000);
        paths.OnNewest(At(1), 0, 100 * Ms, 0);
        var asked = new List<long>();
        for (var now = 0L; now < 20 * Micros.Second; now += 100 * Ms)
            while (paths.TryTake(100 * Ms, now, out _))
                asked.Add(now / Ms);
        var move = Prove(paths, At(1), 30 * Micros.Second);
        paths.TryTake(100 * Ms, 30 * Micros.Second, out var toOld);
        var portOnly = Prove(paths, At(1, port: 2), 31 * Micros.Second);
        paths.OnPacket(At(9), 5_000);
        paths.OnNewest(At(9), 0, 100 * Ms, 40 * Micros.Second);
        var askedAgain = 0;
        foreach (var at in new[] { 40, 50 })
        {
            paths.OnNewest(At(9), 0, 100 * Ms, at * Micros.Second);
            while (paths.TryTake(100 * Ms, at * Micros.Second, out var again))
                askedAgain += again.Route == At(9) ? 1 : 0;
        }

        await Assert.That(asked).IsEquivalentTo([0L, 1_000L], CollectionOrdering.Matching);
        await Assert.That(move?.KeepsEstimates).IsFalse();
        await Assert.That(toOld.Route).IsEqualTo(At(0));
        await Assert.That(toOld.Challenge).IsNotNull();
        await Assert.That(portOnly?.KeepsEstimates).IsTrue();
        await Assert.That(askedAgain).IsEqualTo(2);
    }

    [Test]
    [DisplayName(
        "M3: a server that falls silent asks the newest address again, and goes on until it hears its client"
    )]
    public async Task AsksWhileSilent()
    {
        var paths = ProvenAt(At(0));
        paths.OnPacket(At(1), 100 * ShortPacket.Datagram);
        paths.OnNewest(At(1), 0, 100 * Ms, 0);
        var asked = new List<long>();
        for (var now = 0L; now < 60 * Micros.Second; now += 100 * Ms)
        {
            if (now == 5 * Micros.Second)
                paths.OnSilent(now);
            if (now == 25 * Micros.Second)
                paths.OnHeard();
            while (paths.TryTake(100 * Ms, now, out _))
                asked.Add(now / Micros.Second);
        }

        await Assert
            .That(asked)
            .IsEquivalentTo([0L, 1, 5, 6, 8, 12, 20], CollectionOrdering.Matching);
    }

    [Test]
    [DisplayName(
        "M3: where only the port is new a challenge is sent again after 1, 2, 4 and 8 timeouts of $timeout ms, and to the address left no sooner than after a second or a timeout"
    )]
    [Arguments(100, new long[] { 0, 100, 300, 700, 1_500 }, new long[] { 0, 1_000 })]
    [Arguments(1_500, new long[] { 0, 1_500 }, new long[] { 0, 1_500 })]
    public async Task AsksNewPort(int timeout, long[] expected, long[] expectedOld)
    {
        var paths = ProvenAt(At(1));
        var next = At(1, port: 2);
        paths.OnPacket(next, 5_000);
        paths.OnNewest(next, 0, timeout * Ms, 0);
        var asked = Asked(0);
        Prove(paths, next, 10 * Micros.Second, timeout);
        var askedOld = Asked(10 * Micros.Second);

        await Assert.That(asked).IsEquivalentTo(expected, CollectionOrdering.Matching);
        await Assert.That(askedOld).IsEquivalentTo(expectedOld, CollectionOrdering.Matching);

        List<long> Asked(long from)
        {
            var times = new List<long>();
            for (var now = from; now < from + (5 * Micros.Second); now += 100 * Ms)
                while (paths.TryTake(timeout * Ms, now, out _))
                    times.Add((now - from) / Ms);
            return times;
        }
    }

    [Test]
    [DisplayName(
        "M3: a server that had fallen silent says at once on the way it moves to that it hears the client"
    )]
    public async Task AnswersOnceMoved()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        var (at, _) = peer.RunUntil(_ => end.Core.IsSilent);
        peer.From = At(1);
        peer.Send([FrameType.Ping, .. new byte[1_100]], at);
        peer.Send($"1b {ChallengeTo(peer, At(1), at):x16} 01", at + (40 * Ms));
        var said = peer.Read(at + (40 * Ms));

        await Assert.That(end.Core.Active).IsEqualTo(At(1));
        await Assert.That(said.Exists(packet => packet.To == At(1) && packet.Ack != null)).IsTrue();
    }

    [Test]
    [DisplayName(
        "RFC 9000 §8.2.4: M3: a new address that acknowledges a challenge and does not answer it is asked again, given up after 3 PTOs or 3 s, and asked anew once it is heard again"
    )]
    public async Task AcknowledgedChallenge()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        var givenUpAt = 3 * Math.Max(end.Core.Recovery.RoundTrip.Timeout, Micros.Second);
        var heardAgainAt = 2 * givenUpAt;
        peer.From = At(1);
        peer.Send([FrameType.Ping, .. new byte[1_100]], 0);
        var asked = new List<long>();
        for (var now = 0L; now <= heardAgainAt; now += 10 * Ms)
        {
            if (end.Core.Deadline(now) <= now)
                end.Core.OnDeadline(now);
            if (now + (10 * Ms) > heardAgainAt)
                peer.Send([FrameType.Ping, .. new byte[1_100]], now);
            foreach (var packet in peer.Read(now))
            {
                if (packet.To != At(1) || !packet.Has(FrameType.PathChallenge))
                    continue;
                if (asked.Count == 0)
                    peer.Ack(now, (packet.Number, packet.Number));
                asked.Add(now);
            }
        }

        await Assert.That(asked.Count(at => at < givenUpAt)).IsGreaterThan(1);
        await Assert.That(asked.Exists(at => at > givenUpAt && at < asked[^1])).IsFalse();
        await Assert.That(asked[^1]).IsGreaterThan(heardAgainAt - (10 * Ms));
        await Assert.That(end.Core.Active).IsEqualTo(default(Route));
    }

    [Test]
    [DisplayName(
        "RFC 9000 §9.3: M8: a server that moved fills its packets until one arrives, and an older packet from before does not take it back"
    )]
    public async Task LatePacketFromBefore()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        var late = peer.Seal([FrameType.Ping]);
        peer.From = At(1);
        peer.Send([FrameType.Ping, .. new byte[1_100]], 0);
        peer.Send($"1b {ChallengeTo(peer, At(1), 0):x16} 01", Ms);
        var moved = end.Core.Active;
        end.Append(new byte[10]);
        var padded = peer.Read(Ms).Single(packet => packet.Stream is not null);
        peer.Ack(Ms, (padded.Number, padded.Number));
        end.Append(new byte[10]);
        var small = peer.Read(Ms).Single(packet => packet.Stream is not null);
        end.Receive(Ms);
        peer.From = default;
        peer.Deliver(late, 2 * Ms);

        await Assert.That(moved).IsEqualTo(At(1));
        await Assert.That(padded.Size).IsEqualTo(ShortPacket.Datagram);
        await Assert.That(small.Size).IsLessThan(200);
        await Assert.That(end.Link.AddressSeen?.Address).IsEqualTo(At(1).Remote);
        await Assert.That(end.Core.Active).IsEqualTo(At(1));
    }

    [Test]
    [DisplayName(
        "M1, M8: after a move a ping waits for room in the window, and once silent leaves every 250 ms at full size all the same"
    )]
    public async Task PingsOnceSilent()
    {
        var (end, peer) = ScriptedPeer.With(
            new EndSetup(IsServer: true) { Speed = new FixedWindow(2 * ShortPacket.Datagram) }
        );
        peer.From = At(1);
        peer.Send([FrameType.Ping, .. new byte[1_100]], 0);
        peer.Send($"1b {ChallengeTo(peer, At(1), 0):x16} 01", 0);
        end.Append(new byte[10_000]);
        peer.Read(0);
        var pings = peer.Run(4 * Micros.Second)
            .Where(one => one.Packet.Has(FrameType.Ping))
            .Select(one => (one.At / Ms, one.Packet.Size));

        await Assert
            .That(pings)
            .IsEquivalentTo(
                Enumerable.Range(0, 8).Select(i => (2_000L + (250 * i), ShortPacket.Datagram)),
                CollectionOrdering.Matching
            );
    }
}
