using Tralys.Networking.Engine;
using Tralys.Networking.Packets;
using Tralys.Networking.Paths;
using Tralys.Networking.Speed;
using Tralys.Networking.Testing;
using TUnit.Assertions.Enums;

namespace Tralys.Networking.Tests.Engine;

public class LimitTests
{
    const long Ms = Micros.Millisecond;
    const string Id = "1122334455667788";
    const string Token = "00000000000000000000000000000000";

    [Test]
    [DisplayName("H3: 8,000 packets at once are read, then 4,000 a second")]
    public async Task PacketBudget()
    {
        var budget = new PacketBudget(0);
        var atOnce = Spend(0);
        var secondLater = Spend(Micros.Second);
        var hourLater = Spend(3_600 * Micros.Second);

        await Assert.That((atOnce, secondLater, hourLater)).IsEqualTo((8_000, 4_000, 8_000));

        int Spend(long now)
        {
            var spent = 0;
            while (budget.TrySpend(now))
                spent++;
            return spent;
        }
    }

    [Test]
    [DisplayName("$rule: [$frames] closes a client with $code")]
    [Arguments("§19.15 an empty id", "18 15 00 00 " + Token, 0x07)]
    [Arguments("§19.15 an id of 21 bytes", "18 15 00 15 " + Id + Id + "0102030405" + Token, 0x07)]
    [Arguments("§19.15 retiring past itself", "18 15 16 08 " + Id + Token, 0x07)]
    [Arguments("§19.15 another id under a known number", "18 03 00 08 " + Id + Token, 0x0A)]
    [Arguments("§5.1.1 a twenty-second id", "18 15 00 08 " + Id + Token, 0x09)]
    [Arguments("§19.16 retiring what was never issued by it", "19 00", 0x0A)]
    public async Task HostileIdsToClient(string rule, string frames, long code)
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: false));
        peer.Send(frames, 0);

        await Assert.That(end.Core.ClosedWith?.Value).IsEqualTo(code);
    }

    [Test]
    [DisplayName("$rule: [$frames] closes a server with $code")]
    [Arguments("§19.16 a number never issued", "19 4063", 0x0A)]
    [Arguments("§19.16 the id this packet used", "19 00", 0x0A)]
    [Arguments("§19.16 an id not sent yet", "19 05 19 15", 0x0A)]
    [Arguments("§19.15 an id for a peer that uses none", "18 00 00 08 " + Id + Token, 0x0A)]
    public async Task HostileIdsToServer(string rule, string frames, long code)
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        peer.Send(frames, 0);

        await Assert.That(end.Core.ClosedWith?.Value).IsEqualTo(code);
    }

    [Test]
    [DisplayName("$rule: [$frames] closes, server: $isServer, still dialling: $dials")]
    [Arguments("§19.20 HANDSHAKE_DONE from a client", "1e", true, false)]
    [Arguments("S4 HANDSHAKE_DONE before the choice", "1e", false, true)]
    [Arguments("S4 stream bytes before the choice", "0a00020161", true, true)]
    [Arguments("S4 stream bytes before the choice", "0a00020161", false, true)]
    public async Task TooEarly(string rule, string frames, bool isServer, bool dials)
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(isServer) { Dials = dials });
        peer.Send(frames, 0);

        await Assert.That(end.Core.ClosedWith).IsEqualTo(CloseCode.ProtocolViolation);
    }

    [Test]
    [DisplayName(
        "RFC 9000 §5.1.1: a retired id is replaced once, sent again if lost, and no longer opens the session; its successor does, and can be retired"
    )]
    public async Task RetiredId()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        peer.Send("19 03", 0);
        peer.Send("19 03", 0);
        var issued = peer.Read(0).Single(packet => packet.Has(FrameType.NewConnectionId));
        end.Core.OnDeadline(end.Core.Recovery.Deadline);
        var probe = peer.Read(2 * Micros.Second)[^1].Number;
        peer.Ack(2 * Micros.Second, (probe, probe));
        var again = peer.Read(2 * Micros.Second)
            .Single(packet => packet.Has(FrameType.NewConnectionId));
        peer.UseId = End.FirstIds[3];
        peer.Send("1d 05 00", 3 * Micros.Second);
        var isOpen = !end.Core.IsOver;
        peer.UseId = (ulong)issued.Frames.Single(IsNewId).Values[1];
        peer.Send("01", 3 * Micros.Second);
        peer.UseId = End.FirstIds[0];
        peer.Send("19 15", 3 * Micros.Second);
        var next = peer.Read(3 * Micros.Second)
            .Single(packet => packet.Has(FrameType.NewConnectionId));

        await Assert.That(issued.Frames[^1].Values[0]).IsEqualTo(21);
        await Assert
            .That(again.Frames.Single(IsNewId).Values)
            .IsEquivalentTo(issued.Frames.Single(IsNewId).Values, CollectionOrdering.Matching);
        await Assert.That(next.Frames.Single(IsNewId).Values[0]).IsEqualTo(22);
        await Assert.That(next.Ack?.Values[1]).IsEqualTo(4);
        await Assert.That(isOpen && end.Core.ClosedWith is null).IsTrue();
    }

    [Test]
    [DisplayName(
        "RFC 9000 §19.15: Retire Prior To gives up the older ids, the one in use included"
    )]
    public async Task RetirePriorTo()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: false));
        var before = end.ActiveId;
        peer.Send("18 15 15 08 " + Id + Token, 0);
        peer.Send("18 15 15 08 " + Id + Token, 0);
        var retired = new List<long>();
        for (var now = 0L; now < 20 * Ms; now += Ms)
            retired.AddRange(
                peer.Read(now)
                    .SelectMany(packet => packet.Frames)
                    .Where(frame => frame.Type == FrameType.RetireConnectionId)
                    .Select(frame => frame.Values[0])
            );

        await Assert.That(before).IsEqualTo(End.FirstIds[0]);
        await Assert.That(end.ActiveId).IsEqualTo(0x1122_3344_5566_7788UL);
        await Assert
            .That(retired.Order())
            .IsEquivalentTo(
                Enumerable.Range(0, HeldIds.Limit).Select(i => (long)i),
                CollectionOrdering.Matching
            );
        await Assert.That(end.Core.ClosedWith).IsNull();
    }

    [Test]
    [DisplayName(
        "RFC 9000 §5.1.2 and §19.15: a lower Retire Prior To does not lower it, and an id below it is retired as it arrives"
    )]
    public async Task LowerRetirePriorTo()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: false));
        peer.Send("18 17 17 08 " + Id + Token, 0);
        peer.Send("18 18 00 08 1122334455667789" + Token, 0);
        peer.Send("18 16 00 08 1122334455667790" + Token, 0);
        var full = ScriptedPeer.With(new EndSetup(IsServer: false));
        full.Peer.Send("18 15 01 08 " + Id + Token, 0);
        var retired = new List<long>();
        for (var now = 0L; now < 20 * Ms; now += Ms)
            retired.AddRange(
                peer.Read(now)
                    .SelectMany(packet => packet.Frames)
                    .Where(frame => frame.Type == FrameType.RetireConnectionId)
                    .Select(frame => frame.Values[0])
            );

        await Assert.That(retired).Contains(22);
        await Assert.That(retired).DoesNotContain(24);
        await Assert.That(full.End.Core.ClosedWith).IsNull();
        await Assert.That(end.Core.ClosedWith).IsNull();
    }

    [Test]
    [DisplayName("RFC 9000 §8.2.1: challenges are drawn from the generator")]
    public async Task DrawnChallenges()
    {
        var book = new ChallengeBook(new SimRandom(5).Fill);
        var expected = new byte[16];
        new SimRandom(5).Fill(expected);
        long[] drawn = [book.Add(default, true, 0), book.Add(default, true, 0)];

        await Assert
            .That(drawn)
            .IsEquivalentTo(
                [BitConverter.ToInt64(expected), BitConverter.ToInt64(expected, 8)],
                CollectionOrdering.Matching
            );
    }

    [Test]
    [DisplayName(
        "RFC 9000 §8.2.3: a challenge is answered once, and zeros answer none though nothing else was asked"
    )]
    public async Task AnswersToNothing()
    {
        var book = new ChallengeBook(new SimRandom(5).Fill);
        var asked = book.Add(default, true, 0);
        var answers = new[] { 0, asked, asked }.Select(data =>
            book.TryAnswer(data, out _, out _, out _)
        );

        await Assert
            .That(answers)
            .IsEquivalentTo([false, true, false], CollectionOrdering.Matching);
    }

    [Test]
    [DisplayName(
        "RFC 9000 §14 and RFC 9001 §5.4.2: a datagram of a wrong size is dropped, and closes nothing"
    )]
    public async Task WrongSizes()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        var small = peer.Seal([FrameType.Ping]);
        for (var length = 0; length < small.Length; length++)
            peer.Deliver(small[..length], 0);
        peer.Deliver(peer.Seal([FrameType.Ping, .. new byte[ShortPacket.Datagram]]), 0);
        peer.Send("01", 0);
        var ack = peer.Read(25 * Ms).Single().Ack;

        await Assert.That(end.Core.ClosedWith).IsNull();
        await Assert.That(ack?.Values[1..]).IsEquivalentTo([2L, 2L], CollectionOrdering.Matching);
    }

    [Test]
    [DisplayName("RFC 9001 §6.6: the last forgery the key may bear closes with AEAD_LIMIT_REACHED")]
    public async Task ForgeryLimit()
    {
        var (end, peer) = ScriptedPeer.With(
            new EndSetup(IsServer: true) { Failures = (1L << 52) - 2 }
        );
        var forged = peer.Seal([FrameType.Ping]);
        forged[^1] ^= 1;
        peer.Deliver(forged.ToArray(), 0);
        var before = end.Core.ClosedWith;
        peer.Deliver(forged.ToArray(), 0);

        await Assert.That(before).IsNull();
        await Assert.That(end.Core.ClosedWith).IsEqualTo(CloseCode.AeadLimitReached);
    }

    [Test]
    [DisplayName("H3: a packet past the limit is not acknowledged")]
    public async Task PastTheBudget()
    {
        var (_, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        for (var i = 0; i < 8_001; i++)
            peer.Send("01", 0);

        await Assert.That(peer.Read(0).Single().Ack?.Values[2]).IsEqualTo(7_999);
    }

    static bool IsNewId(SeenFrame frame) => frame.Type == FrameType.NewConnectionId;

    [Test]
    [DisplayName(
        "A run of packets goes to one address, and a short one ends it with the next due at once"
    )]
    public async Task WriteRuns()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        var elsewhere = new Route(new NetAddress(5, 5), 0);
        end.Append(new byte[5_000]);
        peer.Send("1a 0102030405060708", 0);
        peer.From = elsewhere;
        peer.Send("1a 0102030405060708", 0);
        var buffer = new byte[16 * ShortPacket.Datagram];
        var runs = new List<(Route To, int Size)>();
        while (end.Core.WriteRun(buffer, 0, out var to) is > 0 and var size)
            runs.Add((to, size));
        var (small, toSmall) = ScriptedPeer.With(new EndSetup(IsServer: true));
        small.Append(new byte[10]);
        toSmall.Read(0);
        var at = small.Core.Recovery.Deadline;
        small.Core.OnDeadline(at);
        small.Core.WriteRun(buffer, at, out _);

        await Assert
            .That(runs.Select(run => run.To))
            .IsEquivalentTo([default, elsewhere, default(Route)], CollectionOrdering.Matching);
        await Assert.That(runs[0].Size).IsEqualTo(ShortPacket.Datagram);
        await Assert.That(runs[2].Size).IsGreaterThan(4 * ShortPacket.Datagram);
        await Assert.That(small.Core.Deadline(at)).IsEqualTo(at);
    }

    [Test]
    [DisplayName(
        "M1: with a round trip of $roundTrip ms an application hears of silence after $limit s"
    )]
    [Arguments(20, 2)]
    [Arguments(500, 3)]
    [Arguments(4_000, 8)]
    public async Task SilentAfter(int roundTrip, int limit) =>
        await Assert
            .That(NetTiming.SilentAfter(TimeSpan.FromMilliseconds(roundTrip)))
            .IsEqualTo(TimeSpan.FromSeconds(limit));

    [Test]
    [DisplayName("M6: an ack that waited out a pause is no round trip")]
    public async Task AfterAPause()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        end.Append(new byte[10]);
        var number = peer.Read(0).Single().Number;
        end.Core.OnResumed(runsRarely: false);
        peer.Ack(5 * Ms, (number, number));
        var isMeasured = end.Core.Recovery.RoundTrip.IsMeasured;
        end.Append(new byte[10]);
        number = peer.Read(6 * Ms).Single().Number;
        peer.Ack(50 * Ms, (number, number));

        await Assert.That(isMeasured).IsFalse();
        await Assert.That(end.Core.Recovery.RoundTrip.Latest).IsEqualTo(44 * Ms);
    }

    [Test]
    [DisplayName(
        "M6: an answer that waited out a pause counts only for an end that has had nothing better on this path, or is paused all the time"
    )]
    public async Task DoubtfulSamples()
    {
        var (steady, rare) = (new RoundTrip(), new RoundTrip());
        var sent = 0L;
        var atFirst = (Doubtful(steady), Doubtful(steady));
        steady.TryAdd(sent, 40 * Ms, 0, 0);
        var known = steady.Smoothed;
        var onceKnown = (Doubtful(steady), Doubtful(steady));
        steady.Restart(0);
        var onAnotherPath = (Doubtful(steady), Doubtful(steady));
        var whenRare = Doubtful(rare, runsRarely: true);

        await Assert.That(atFirst).IsEqualTo((false, true));
        await Assert.That(known).IsEqualTo(40 * Ms);
        await Assert.That(onceKnown).IsEqualTo((false, false));
        await Assert.That(onAnotherPath).IsEqualTo((false, true));
        await Assert.That(whenRare).IsTrue();

        bool Doubtful(RoundTrip roundTrip, bool runsRarely = false)
        {
            roundTrip.OnPaused(++sent, runsRarely);
            return roundTrip.TryAdd(sent - 1, 900 * Ms, 0, 0);
        }
    }

    [Test]
    [DisplayName(
        "M6: an answer to what was sent into a silence is no round trip, unless three silences in a row have brought nothing better"
    )]
    public async Task IntoSilence()
    {
        var roundTrip = new RoundTrip();
        var sent = 0L;
        roundTrip.TryAdd(sent, 40 * Ms, 0, 0);
        var first = AfterSilences(4);
        var better = roundTrip.TryAdd(sent, 40 * Ms, 0, 0);
        var second = AfterSilences(1);

        await Assert
            .That(first)
            .IsEquivalentTo([false, false, true, true], CollectionOrdering.Matching);
        await Assert.That(better).IsTrue();
        await Assert.That(second.Single()).IsFalse();

        List<bool> AfterSilences(int count)
        {
            var taken = new List<bool>();
            for (var i = 0; i < count; i++)
            {
                roundTrip.OnSilenceOver(++sent);
                taken.Add(roundTrip.TryAdd(sent - 1, 9_000 * Ms, 0, 0));
            }
            return taken;
        }
    }

    [Test]
    [DisplayName("RFC 9002 §6.2.1: an ack of data ends the doubling")]
    public async Task AckEndsBackoff()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: false));
        end.Append(new byte[10]);
        peer.Read(0);
        var now = 0L;
        var last = 0L;
        for (var i = 0; i < 3; i++)
        {
            now = end.Core.Recovery.Deadline;
            end.Core.OnDeadline(now);
            last = peer.Read(now)[^1].Number;
        }
        now += 40 * Ms;
        peer.Ack(now, (last - 1, last));
        end.Append(new byte[10]);
        peer.Read(now);

        await Assert
            .That(end.Core.Recovery.Deadline - now)
            .IsEqualTo(end.Core.Recovery.RoundTrip.Timeout);
    }

    [Test]
    [DisplayName("M8: one lost packet does not make every later one full")]
    public async Task LossDoesNotFill()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: false));
        var acks = new PriorityQueue<long, long>();
        var (hasLost, largest) = (false, 0);
        for (var now = 0L; now < 12 * Micros.Second; now += Ms)
        {
            while (acks.TryPeek(out var number, out var due) && due <= now)
            {
                acks.Dequeue();
                peer.Ack(now, (number, number));
            }
            if (now % (100 * Ms) == 0)
                end.Append(new byte[20]);
            if (end.Core.Deadline(now) <= now)
                end.Core.OnDeadline(now);
            foreach (var packet in peer.Read(now).Where(packet => packet.IsEliciting))
            {
                if (now > 3 * Micros.Second)
                    largest = Math.Max(largest, packet.Size);
                if (!hasLost && now >= Micros.Second)
                    hasLost = true;
                else
                    acks.Enqueue(packet.Number, now + (40 * Ms));
            }
        }

        await Assert.That(end.Core.Recovery.Lost).IsEqualTo(1);
        await Assert.That(largest).IsLessThan(200);
    }

    [Test]
    [DisplayName(
        "M8: a small packet lost long after a full one arrived again does not make later ones full"
    )]
    public async Task SmallLossAfterAFullOne()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: false));
        var acks = new PriorityQueue<long, long>();
        var (lostFull, lostSmall, largest) = (false, false, 0);
        for (var now = 0L; now < 14 * Micros.Second; now += Ms)
        {
            while (acks.TryPeek(out var number, out var due) && due <= now)
            {
                acks.Dequeue();
                peer.Ack(now, (number, number));
            }
            if (now % (100 * Ms) == 0)
                end.Append(new byte[now == Micros.Second ? 3_000 : 20]);
            if (end.Core.Deadline(now) <= now)
                end.Core.OnDeadline(now);
            foreach (var packet in peer.Read(now).Where(packet => packet.IsEliciting))
            {
                if (now > 5 * Micros.Second)
                    largest = Math.Max(largest, packet.Size);
                if (!lostFull && packet.Size == ShortPacket.Datagram)
                    lostFull = true;
                else if (!lostSmall && now >= 4 * Micros.Second)
                    lostSmall = true;
                else
                    acks.Enqueue(packet.Number, now + (40 * Ms));
            }
        }

        await Assert.That(lostFull && lostSmall).IsTrue();
        await Assert.That(largest).IsLessThan(200);
    }

    [Test]
    [DisplayName(
        "RFC 9002 §6.2.1: on a link whose round trip never varies the timeout keeps a millisecond's distance"
    )]
    public async Task Steady()
    {
        var roundTrip = new RoundTrip();
        for (var i = 0; i < 200; i++)
            roundTrip.TryAdd(0, 40 * Ms, 0, i * Ms);

        await Assert.That(roundTrip.Timeout).IsEqualTo((40 + 1 + 25) * Ms);
    }

    [Test]
    [DisplayName("§7: a gap is told at once, and after it again only every second packet is")]
    public async Task AfterAGap()
    {
        var (_, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        peer.Send("01", 0, number: 0);
        peer.Send("01", 0, number: 2);
        var gap = peer.Read(0).Count;
        peer.Send("01", Ms);
        var first = peer.Read(Ms).Count;
        peer.Send("01", 2 * Ms);
        var second = peer.Read(2 * Ms).Count;

        await Assert.That((gap, first, second)).IsEqualTo((1, 0, 1));
    }

    [Test]
    [DisplayName("M4: only the answer goes to another address, and not what is sent after it")]
    public async Task RunsPartAtAnAnswer()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        var elsewhere = new Route(new NetAddress(5, 5), 0);
        end.Append(new byte[5_000]);
        peer.From = elsewhere;
        peer.Send($"1a 0102030405060708 {new string('0', 2_200)}", 0);
        var buffer = new byte[16 * ShortPacket.Datagram];
        var strayed = 0;
        while (end.Core.WriteRun(buffer, 0, out var to) is > 0 and var size)
            strayed += to == elsewhere ? size : 0;

        await Assert.That(strayed).IsEqualTo(ShortPacket.Datagram);
    }

    [Test]
    [DisplayName(
        "RFC 9002 §6.2.4: a probe asks for an ack also when there is nothing to send again"
    )]
    public async Task ProbesAsk()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: false));
        var probed = peer.Run(3 * Micros.Second)
            .Count(one => one.Packet.IsProbe && one.Packet.IsEliciting);

        await Assert.That(probed).IsGreaterThanOrEqualTo(2);
    }

    [Test]
    [DisplayName("RFC 9000 §13.3: a HANDSHAKE_DONE that is lost is sent again")]
    public async Task AgreesAgain()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true) { Dials = true });
        end.Core.Open();
        var first = peer.Read(0).Single(packet => packet.Has(FrameType.HandshakeDone)).Number;
        var last = first;
        for (var i = 1; i <= 4; i++)
        {
            end.Append(new byte[10]);
            last = peer.Read(i * Ms).Last(packet => packet.IsEliciting).Number;
        }
        peer.Ack(40 * Ms, (first + 1, last));
        var again = peer.Read(40 * Ms);

        await Assert.That(again.Exists(packet => packet.Has(FrameType.HandshakeDone))).IsTrue();
    }

    [Test]
    [DisplayName("RFC 9000 §13.3: a RETIRE_CONNECTION_ID that is lost is sent again")]
    public async Task RetiresAgain()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: false));
        peer.Send($"18 15 01 08 1122334455667788 {0:x32}", 0);
        var first = peer.Read(0).Single(packet => packet.Has(FrameType.RetireConnectionId)).Number;
        var last = first;
        for (var i = 1; i <= 4; i++)
        {
            end.Append(new byte[10]);
            last = peer.Read(i * Ms).Last(packet => packet.IsEliciting).Number;
        }
        peer.Ack(40 * Ms, (first + 1, last));
        var again = peer.Read(40 * Ms);

        await Assert
            .That(again.Exists(packet => packet.Has(FrameType.RetireConnectionId)))
            .IsTrue();
    }
}
