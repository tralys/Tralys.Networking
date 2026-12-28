using Tralys.Networking.Boundary;
using Tralys.Networking.Packets;
using Tralys.Networking.Speed;
using TUnit.Assertions.Enums;

namespace Tralys.Networking.Tests.Engine;

public class EngineTests
{
    const long Ms = Micros.Millisecond;
    const string Ping = "01";

    // Beyond the first thousand, and each has shown a fault that those did not.
    static readonly ulong[] onceWrong = [4_014, 4_043, 4_157, 5_466];

    [Test]
    [Category(Seeds.Category)]
    [DisplayName(
        "RFC 9000 §2.2: Every message arrives once and in order through loss, delay, copies, damage and blackouts"
    )]
    public async Task EverySeed()
    {
        var seeds = Seeds.Range(Seeds.Count);
        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var (lost, wronglyLost) = (0L, 0L);
        Parallel.For(
            0,
            seeds.Length,
            new ParallelOptions { MaxDegreeOfParallelism = 4 },
            index =>
            {
                var seed =
                    Seeds.AreUsual && index < onceWrong.Length ? onceWrong[index] : seeds[index];
                var pair = new LossyPair(seed);
                try
                {
                    pair.Run();
                }
                catch (Exception thrown)
                {
                    failures.Enqueue($"seed {seed} at {pair.Now / Ms} ms: {thrown.Message}");
                }
                Interlocked.Add(ref lost, pair.Lost);
                Interlocked.Add(ref wronglyLost, pair.WronglyLost);
            }
        );

        await Assert.That(failures).IsEmpty();
        await Assert.That(lost).IsGreaterThan(seeds.Length);
        await Assert.That(wronglyLost).IsGreaterThan(0);
    }

    [Test]
    [DisplayName("$rule: [$frames] to a server closes with $code")]
    [Arguments("§12.4 no frames", "", 0x0A)]
    [Arguments("§12.4 unknown type", "1f", 0x07)]
    [Arguments("§12.4 unknown two-byte type", "4040", 0x07)]
    [Arguments("§12.4 PING spelled long", "4001", 0x0A)]
    [Arguments("§4.4 CRYPTO is not used", "06000100", 0x0A)]
    [Arguments("§19.8 offset past 2^62", "0e00ffffffffffffffff0100", 0x07)]
    [Arguments("§19.8 cut short", "0a000501", 0x07)]
    [Arguments("§4.1 one byte past the limit", "0e00800400000100", 0x03)]
    [Arguments("§4.6 a fourth stream", "0a0400", 0x04)]
    [Arguments("§19.8 our own stream", "0a0100", 0x05)]
    [Arguments("§19.10 limit for a stream unknown", "110100", 0x05)]
    [Arguments("§19.10 limit for a stream that only receives", "110200", 0x05)]
    [Arguments("§4.4 FIN", "0b0000", 0x0A)]
    [Arguments("§4.4 RESET_STREAM", "04000000", 0x0A)]
    [Arguments("§4.4 STOP_SENDING", "050000", 0x0A)]
    [Arguments("§4.4 MAX_STREAMS", "1205", 0x0A)]
    [Arguments("§19.3.1 a number below 0", "0200000001", 0x07)]
    [Arguments("§19.3.1 a second range below 0", "02000001000000", 0x07)]
    [Arguments("§21.4 an ack for nothing sent", "0205000000", 0x0A)]
    [Arguments("§5.2 the last frame is bad", "0a00020161 1f", 0x07)]
    [Arguments("§6 a message over the limit", "0a0004 80010001", 0xFFFF_0002L)]
    public async Task Hostile(string rule, string frames, long code)
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        peer.Send(frames, 0);
        end.Receive(0);
        var said = peer.Read(0);
        peer.Send(Ping, 1);
        var later = peer.Read(Micros.Second);

        await Assert.That(end.Received).IsEmpty();
        await Assert.That(said).Count().IsEqualTo(1);
        await Assert
            .That(said[0].Frames[^1].Values)
            .IsEquivalentTo([code], CollectionOrdering.Matching);
        await Assert.That(said[0].Has(FrameType.CloseTransport)).IsEqualTo(code < 0xFFFF_0000);
        await Assert.That(later).IsEmpty();
    }

    [Test]
    [DisplayName("§19.8: the same stream ids mean the opposite to a client")]
    public async Task HostileToClient()
    {
        var (own, toOwn) = ScriptedPeer.With(new EndSetup(IsServer: false));
        var (opened, toOpened) = ScriptedPeer.With(new EndSetup(IsServer: false));
        toOwn.Send("0a0400", 0);
        toOpened.Send("0a0100", 0);

        await Assert.That(own.Core.ClosedWith).IsEqualTo(CloseCode.StreamState);
        await Assert.That(opened.Core.ClosedWith).IsEqualTo(CloseCode.StreamLimit);
    }

    [Test]
    [DisplayName(
        "RFC 9000 §17.3.1: either reserved bit closes once the packet has verified, either spin value is read alike, and a zero fixed bit is dropped"
    )]
    public async Task HeaderBits()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        peer.Send(Ping, 0, flags: 0x20);
        peer.Send(Ping, 0, flags: HeaderFlags.Short);
        var spun = end.Core.ClosedWith;
        var ack = peer.Read(25 * Ms).Single().Ack;
        peer.Send(Ping, 0, flags: 0x08);
        var (another, toAnother) = ScriptedPeer.With(new EndSetup(IsServer: true));
        toAnother.Send(Ping, 0, flags: 0x10);

        await Assert.That(spun).IsNull();
        await Assert.That(ack?.Values[2]).IsEqualTo(0);
        await Assert.That(end.Core.ClosedWith).IsEqualTo(CloseCode.ProtocolViolation);
        await Assert.That(another.Core.ClosedWith).IsEqualTo(CloseCode.ProtocolViolation);
    }

    [Test]
    [DisplayName(
        "RFC 9000 §10.2.2: a received close, [$frame], is answered with one that names no error, and then nothing is sent"
    )]
    [Arguments("1d 05 00", 5U, DownCause.PeerReason)]
    [Arguments("1c 0a 00 00", 0x0AU, DownCause.Fault)]
    [Arguments("1d c000000100000005 00", uint.MaxValue, DownCause.PeerReason)]
    public async Task PeerCloses(string frame, uint reason, DownCause cause)
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        end.Append(new byte[100]);
        peer.Send(frame, 0);

        await Assert
            .That((end.Core.EndedWith?.Reason, end.Core.EndedWith?.Cause))
            .IsEqualTo((reason, cause));
        var said = peer.Read(0).Single().Frames.Single();
        await Assert.That((said.Type, said.Values[0])).IsEqualTo((FrameType.CloseTransport, 0L));
        await Assert.That(peer.Read(0)).IsEmpty();
        await Assert.That(end.Core.Deadline(0)).IsEqualTo(Micros.Never);
    }

    [Test]
    [DisplayName("Room: what has left over UDP counts as sent before any of it is acknowledged")]
    public async Task SentMakesRoom()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        end.Append(new byte[10_000]);
        var before = end.Link.Room;
        peer.Read(0);

        await Assert.That(before).IsLessThan(16_384);
        await Assert.That(end.Link.Room).IsEqualTo(int.MaxValue);
    }

    [Test]
    [DisplayName(
        "§7: one packet is acknowledged after 25 ms, a second or a late one at once, and an ack never"
    )]
    public async Task Acknowledging()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        peer.Send(Ping, 0, number: 10);
        var early = peer.Read((25 * Ms) - 1);
        var deadline = end.Core.Deadline(0);
        var onTime = peer.Read(25 * Ms);
        peer.Send(Ping, 30 * Ms);
        peer.Send(Ping, 30 * Ms);
        var second = peer.Read(30 * Ms);
        var held = peer.Seal([FrameType.Ping]);
        peer.Send(Ping, 40 * Ms, number: 15);
        var gap = peer.Read(40 * Ms);
        peer.Deliver(held, 41 * Ms);
        var late = peer.Read(41 * Ms);
        peer.Ack(50 * Ms, (0, 0));
        var forAnAck = peer.Read(Micros.Second);

        await Assert.That(early).IsEmpty();
        await Assert.That(deadline).IsEqualTo(25 * Ms);
        await Assert
            .That(onTime.Single().Ack?.Values)
            .IsEquivalentTo([25 * Ms >> 3, 10L, 10L], CollectionOrdering.Matching);
        await Assert
            .That(second.Single().Ack?.Values)
            .IsEquivalentTo([0L, 10L, 12L], CollectionOrdering.Matching);
        await Assert
            .That(gap.Single().Ack?.Values)
            .IsEquivalentTo([0L, 15L, 15L, 10L, 12L], CollectionOrdering.Matching);
        await Assert
            .That(onTime.Concat(second).Concat(gap).Any(packet => packet.IsEliciting))
            .IsFalse();
        await Assert.That(late.Single().Ack?.Values[0]).IsEqualTo(Ms >> 3);
        await Assert.That(forAnAck).IsEmpty();
    }

    [Test]
    [DisplayName("§7: an ack that is not due yet goes along with data")]
    public async Task RidesWithData()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        peer.Send(Ping, 0);
        end.Append(new byte[10]);
        var sent = peer.Read(0);
        var later = peer.Read(25 * Ms);

        await Assert.That(sent.Single().Stream).IsNotNull();
        await Assert.That(sent[0].Ack).IsNotNull();
        await Assert.That(later).IsEmpty();
    }

    [Test]
    [DisplayName(
        "RFC 9000 §13.1: a packet refused for lack of room is not acknowledged, and is asked for at once"
    )]
    public async Task RefusedPacket()
    {
        var limits = new NetLimits(2_400, 1_000, 100_000);
        var (_, peer) = ScriptedPeer.With(new EndSetup(IsServer: true) { Limits = limits });
        for (var i = 0; i < limits.GapLimit; i++)
            peer.Send($"0e 00 {10 * (i + 1):x2} 01 00", 0);
        peer.Read(0);
        // What comes behind it in the packet finds room.
        var refused = peer.Send("0e 00 39 01 00 0e 00 0a 01 00", Ms);
        var answer = peer.Read(Ms);

        await Assert.That(answer.Single().Ack?.Values[2]).IsEqualTo(refused - 1);
    }

    [Test]
    [DisplayName(
        "RFC 9002 §6.2 and §7.5: probes go out after 1, 2, 4 and 8 timeouts, two at a time past a full window, count as in flight, and mark nothing lost"
    )]
    public async Task ProbeTimeouts()
    {
        const long timeout = (333 + (4 * 333 / 2) + 25) * Ms;
        var (end, peer) = ScriptedPeer.With(
            new EndSetup(IsServer: false) { Speed = new FixedWindow(2 * ShortPacket.Datagram) }
        );
        end.Append(new byte[10_000]);
        var first = peer.Read(0);
        var sent = peer.Run(16 * timeout);
        var probes = sent.Where(one => one.Packet.Stream is not null).ToList();
        var unanswered = first
            .Concat(sent.Select(one => one.Packet))
            .Where(packet => packet.IsEliciting);

        await Assert.That(first).Count().IsEqualTo(2);
        await Assert
            .That(probes.Select(probe => probe.At / timeout))
            .IsEquivalentTo([1L, 1L, 3L, 3L, 7L, 7L, 15L, 15L], CollectionOrdering.Matching);
        await Assert
            .That(end.Core.Recovery.InFlight)
            .IsEqualTo(unanswered.Sum(packet => packet.Size));
        await Assert.That(end.Core.Recovery.Lost).IsEqualTo(0);
    }

    [Test]
    [DisplayName(
        "RFC 9002 §6.2.4: each timeout probes the lowest bytes first and then goes on, or repeats them where nothing is left: $bytes B behind a window of $packets"
    )]
    [Arguments(10_000, 2, false)]
    [Arguments(10_000, 1, false)]
    [Arguments(10, 2, true)]
    public async Task ProbesGoOn(int bytes, int packets, bool repeats)
    {
        var (end, peer) = ScriptedPeer.With(
            new EndSetup(IsServer: false)
            {
                Speed = new FixedWindow(packets * ShortPacket.Datagram),
            }
        );
        end.Append(new byte[bytes]);
        peer.Read(0);
        var probes = peer.Run(4 * Micros.Second)
            .Select(one => one.Packet.Stream)
            .OfType<SeenFrame>()
            .ToList();
        var second = repeats ? 0 : probes[0].Data.Length;

        await Assert
            .That(probes.Select(probe => probe.Values[0]))
            .IsEquivalentTo([0L, second, 0L, second], CollectionOrdering.Matching);
    }

    [Test]
    [DisplayName(
        "RFC 9002 §6.2.1: an idle session never probes while every ping is acknowledged, $roundTrip ms away"
    )]
    [Arguments(50)]
    [Arguments(300)]
    [Arguments(900)]
    public async Task IdlePings(int roundTrip)
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: false));
        var acks = new PriorityQueue<long, long>();
        var probes = 0;
        end.Append(new byte[10]);
        for (var now = 0L; now < 60 * Micros.Second; now += Ms)
        {
            while (acks.TryPeek(out var number, out var due) && due <= now)
            {
                acks.Dequeue();
                peer.Ack(now, (number, number));
            }
            if (end.Core.Deadline(now) <= now)
                end.Core.OnDeadline(now);
            probes += now > 5 * Micros.Second ? end.Core.Recovery.ProbesDue : 0;
            foreach (var packet in peer.Read(now).Where(packet => packet.IsEliciting))
                acks.Enqueue(packet.Number, now + (roundTrip * Ms));
        }

        await Assert.That(probes).IsEqualTo(0);
        await Assert.That(end.Core.ClosedWith).IsNull();
    }

    [Test]
    [DisplayName(
        "RFC 9000 §14.2: a path that stops carrying full packets counts as silent, though small ones still arrive"
    )]
    public async Task NarrowedPath()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: false));
        end.Append(new byte[3_000]);
        var acks = new PriorityQueue<long, long>();
        var silentAt = 0L;
        for (var now = 0L; now < 20 * Micros.Second && silentAt == 0; now += Ms)
        {
            while (acks.TryPeek(out var number, out var due) && due <= now)
            {
                acks.Dequeue();
                peer.Ack(now, (number, number));
            }
            if (now % (100 * Ms) == 0)
                end.Append(new byte[3_000]);
            if (end.Core.Deadline(now) <= now)
                end.Core.OnDeadline(now);
            foreach (var packet in peer.Read(now).Where(packet => packet.IsEliciting))
                if (now < Micros.Second || packet.Size < 1_100)
                    acks.Enqueue(packet.Number, now + (40 * Ms));
            silentAt = end.Core.IsSilent ? now : 0;
        }

        await Assert.That(silentAt).IsBetween(5 * Micros.Second, 5_100 * Ms);
    }

    [Test]
    [DisplayName(
        "RFC 9000 §14.2, M8: once a path has stopped carrying full packets a server sends no small ones there either, or its client would not look for another, while a client goes on acknowledging: server $isServer"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SaysNothingSmall(bool isServer)
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(isServer));
        end.Append(new byte[3_000]);
        var acks = new PriorityQueue<long, long>();
        var small = 0;
        for (var now = 0L; now < 10 * Micros.Second; now += Ms)
        {
            while (acks.TryPeek(out var number, out var due) && due <= now)
            {
                acks.Dequeue();
                peer.Ack(now, (number, number));
            }
            if (now % (100 * Ms) == 0)
                peer.Send(Ping, now);
            if (end.Core.Deadline(now) <= now)
                end.Core.OnDeadline(now);
            foreach (var packet in peer.Read(now))
            {
                if (end.Core.IsSilent && packet.Size < ShortPacket.Datagram)
                    small++;
                if (packet.IsEliciting && packet.Size < 1_100)
                    acks.Enqueue(packet.Number, now + (40 * Ms));
            }
        }

        await Assert.That(end.Core.IsSilent).IsTrue();
        await Assert.That(small == 0).IsEqualTo(isServer);
    }

    [Test]
    [DisplayName(
        "RFC 9002 §6.1: a packet is lost once three later ones are acknowledged, or 9/8 of a round trip after it was sent, and counts as lost until it turns up"
    )]
    public async Task LossThresholds()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        var sent = new List<long>();
        for (var i = 0; i < 5; i++)
        {
            end.Append(new byte[10]);
            sent.Add(peer.Read(0).Single().Number);
        }
        peer.Ack(80 * Ms, (sent[3], sent[3]));
        var afterThree = end.Core.Recovery.Lost;
        var again = peer.Read(80 * Ms);
        var deadline = end.Core.Deadline(80 * Ms);
        end.Core.OnDeadline(deadline);
        var afterDelay = end.Core.Recovery.Lost;
        peer.Ack(deadline, (sent[0], sent[0]));
        end.Core.WriteGauges();

        await Assert.That(afterThree).IsEqualTo(1);
        await Assert
            .That(again.First(packet => packet.Stream is not null).Stream?.Values)
            .IsEquivalentTo([0L], CollectionOrdering.Matching);
        await Assert.That(deadline).IsEqualTo(90 * Ms);
        await Assert.That(afterDelay).IsEqualTo(3);
        await Assert.That(end.Link.Gauges.Lost).IsEqualTo(2);
    }

    [Test]
    [DisplayName("§8.1: an ack-only packet counts as sent later, a skipped number does not")]
    public async Task WhatCountsAsLater()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        end.Append(new byte[10]);
        var data = peer.Read(0).Single().Number;
        var ackOnly = new List<long>();
        for (var i = 0; i < 3; i++)
        {
            peer.Send(Ping, i);
            peer.Send(Ping, i);
            ackOnly.Add(peer.Read(i).Single().Number);
        }
        peer.Ack(10 * Ms, (ackOnly[1], ackOnly[1]));
        var afterTwo = end.Core.Recovery.Lost;
        peer.Ack(10 * Ms, (ackOnly[2], ackOnly[2]));

        await Assert.That(ackOnly[0]).IsGreaterThan(data);
        await Assert.That(afterTwo).IsEqualTo(0);
        await Assert.That(end.Core.Recovery.Lost).IsEqualTo(1);
        await Assert.That(end.Core.Recovery.RoundTrip.IsMeasured).IsFalse();
    }

    [Test]
    [DisplayName(
        "H2: a number is skipped now and then, the last one says nothing of when, reordering across it loses nothing, and an ack of it closes"
    )]
    public async Task SkippedNumbers()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true) { Seed = 6 });
        var sent = new List<long>();
        var now = 0L;
        while (sent.Count < 1_024)
        {
            sent.Add(SendOne());
            if (sent.Count < 3)
                continue;
            if (sent[^1] - sent[^3] == 3)
                peer.Ack(now, (sent[^1], sent[^1]));
            peer.Ack(now, (sent[^3], sent[^3]));
        }
        var skips = sent.Zip(sent.Skip(1))
            .Where(pair => pair.Second - pair.First == 2)
            .Select(pair => pair.First + 1)
            .ToList();
        var lost = end.Core.Recovery.Lost;
        peer.Ack(now, (sent[^1], sent[^1]));
        peer.Ack(now, (sent[^2], sent[^2]));
        var (before, after) = (sent[^1], SendOne());
        while (after - before == 1)
        {
            peer.Ack(now, (after, after));
            (before, after) = (after, SendOne());
        }
        SendOne();
        var stillOpen = end.Core.ClosedWith is null;
        peer.Ack(now, (before, after));

        await Assert.That(skips.Count).IsBetween(3, 7);
        await Assert.That(skips.DistinctBy(one => one / 256).Count()).IsLessThan(skips.Count);
        await Assert.That(lost).IsEqualTo(0);
        await Assert.That(stillOpen).IsTrue();
        await Assert.That(end.Core.ClosedWith).IsEqualTo(CloseCode.ProtocolViolation);

        long SendOne()
        {
            end.Append(new byte[1]);
            return peer.Read(now += 10).Single(packet => packet.IsEliciting).Number;
        }
    }

    [Test]
    [DisplayName(
        "RFC 9002 §5.3 and §6.2.1: a sample moves the smoothed round trip by an eighth and its variation by a quarter, less what the peer says it waited, and the timeout is the first, four of the second and 25 ms"
    )]
    public async Task Timeout()
    {
        var roundTrip = new RoundTrip();
        roundTrip.TryAdd(0, 100 * Ms, 0, 0);
        roundTrip.TryAdd(0, 140 * Ms, 0, Ms);

        await Assert.That(roundTrip.Smoothed).IsEqualTo(105 * Ms);
        await Assert.That(roundTrip.Variation).IsEqualTo(47_500);
        await Assert.That(roundTrip.Timeout).IsEqualTo((105 + 190 + 25) * Ms);
        await Assert.That(roundTrip.LossDelay).IsEqualTo(140 * Ms * 9 / 8);

        roundTrip.TryAdd(0, 125 * Ms, ackDelay: 20 * Ms, 2 * Ms);

        await Assert.That(roundTrip.Smoothed).IsEqualTo(105 * Ms);
        await Assert.That(roundTrip.Variation).IsEqualTo(47_500 * 3 / 4);
    }

    [Test]
    [DisplayName(
        "RFC 9002 §5.1: an ack that only fills a hole below a number acknowledged before gives no round trip"
    )]
    public async Task FilledHole()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        end.Append(new byte[10]);
        var first = peer.Read(0).Single().Number;
        end.Append(new byte[10]);
        var second = peer.Read(0).Single().Number;
        peer.Ack(40 * Ms, (second, second));
        peer.Ack(44 * Ms, (first, second));

        await Assert.That(end.Core.Recovery.InFlight).IsEqualTo(0);
        await Assert.That(end.Core.Recovery.RoundTrip.Latest).IsEqualTo(40 * Ms);
    }

    [Test]
    [DisplayName("RFC 9002 §5.3: a peer claiming an ack delay of $eighths x 8 µs is not believed")]
    [Arguments(Micros.Second >> 3)]
    [Arguments(1L << 60)]
    public async Task ClaimedAckDelay(long eighths)
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        var now = 0L;
        Exchange(rounds: 5, roundTrip: 100 * Ms);
        var steady = end.Core.Recovery.RoundTrip.Smoothed;
        Exchange(rounds: 60, roundTrip: 400 * Ms);

        await Assert.That(steady).IsEqualTo(100 * Ms);
        await Assert.That(end.Core.Recovery.RoundTrip.Smoothed).IsBetween(370 * Ms, 376 * Ms);

        void Exchange(int rounds, long roundTrip)
        {
            for (; rounds > 0; rounds--)
            {
                end.Append(new byte[10]);
                var number = peer.Read(now).Single().Number;
                now += roundTrip;
                var claim = new byte[Varint.MaxSize];
                var size = Varint.Write(claim, eighths);
                peer.Send([FrameType.Ack, 0x40, (byte)number, .. claim[..size], 0, 0], now);
            }
        }
    }

    [Test]
    [DisplayName(
        "RFC 9000 §4.2: credit rises with what was read and with Admit, and is sent again when lost"
    )]
    public async Task Credit()
    {
        var small = new NetLimits(16_384, 8_192, 131_072);
        var (end, peer) = ScriptedPeer.With(
            new EndSetup(IsServer: true)
            {
                Limits = small,
                Admitted = new NetLimits(262_144, 65_536, 2_097_152),
            }
        );
        peer.Read(0);
        end.Admit();
        var raised = peer.Read(Ms).Single();
        end.Core.OnDeadline(end.Core.Deadline(Ms));
        var probes = peer.Read(2 * Micros.Second);
        peer.Ack(2 * Micros.Second, (probes[^1].Number, probes[^1].Number));
        var again = peer.Read(2 * Micros.Second);

        await Assert
            .That(raised.Frames.Single().Values)
            .IsEquivalentTo([262_144L], CollectionOrdering.Matching);
        await Assert
            .That(again.Single().Frames.Single().Values)
            .IsEquivalentTo([262_144L], CollectionOrdering.Matching);
    }

    [Test]
    [DisplayName("§7: at most 32 ranges are kept, and those a confirmed ack reported are dropped")]
    public async Task AckRangesKept()
    {
        var (_, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        for (var i = 0; i < 40; i++)
            peer.Send(Ping, 0, number: i * 2);
        var full = peer.Read(Ms)[^1];
        peer.Send(Ping, Ms);
        peer.Send(Ping, Ms);
        peer.Read(Ms);
        peer.Ack(2 * Ms, (full.Number, full.Number));
        peer.Send(Ping, 3 * Ms);
        peer.Send(Ping, 3 * Ms);
        var trimmed = peer.Read(3 * Ms)[^1];

        await Assert.That(full.Ack?.Values.Length).IsEqualTo(1 + (2 * 32));
        await Assert.That(trimmed.Ack?.Values.Length).IsEqualTo(1 + 2);
    }

    [Test]
    [DisplayName(
        "§8.1: an ack whose newest packet is only a probe still shows what was lost below it"
    )]
    public async Task ProbeOnTop()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        var sent = new List<long>();
        for (var i = 0; i < 5; i++)
        {
            end.Append(new byte[10]);
            sent.Add(peer.Read(0).Single().Number);
        }
        peer.Send("1a 0102030405060708", 0);
        var probe = peer.Read(0).Single(packet => packet.Has(FrameType.PathResponse)).Number;
        peer.Ack(80 * Ms, (sent[3], probe));

        await Assert.That(end.Core.Recovery.Lost).IsEqualTo(2);
        await Assert.That(end.Core.Recovery.RoundTrip.IsMeasured).IsFalse();
    }

    [Test]
    [DisplayName("RFC 9002 §6.1.2: an older ack that comes late does not call off a loss timer")]
    public async Task OvertakenAck()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        var sent = new List<long>();
        for (var i = 0; i < 4; i++)
        {
            end.Append(new byte[10]);
            sent.Add(peer.Read(0).Single().Number);
        }
        peer.Ack(80 * Ms, (sent[3], sent[3]));
        peer.Ack(81 * Ms, (sent[0], sent[0]));

        await Assert.That(end.Core.Recovery.Deadline).IsLessThan(100 * Ms);
    }

    [Test]
    [DisplayName("RFC 9000 §4.4: credit still rises once this end has asked to close")]
    public async Task CreditWhileDraining()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        end.Append(new byte[10]);
        end.Close(CloseWord.Drain(1));
        peer.Read(0);
        var offset = 0;
        var limit = 0L;
        for (var i = 0; i < 80; i++, offset += 1_000)
        {
            peer.Send(StreamOfEmpties(offset, 1_000), i * Ms);
            end.Discard(i * Ms);
            foreach (var packet in peer.Read(i * Ms))
                limit =
                    packet.Frames.Find(frame => frame.Type == FrameType.MaxStreamData)?.Values[0]
                    ?? limit;
        }

        await Assert.That(limit).IsGreaterThan(262_144);
    }

    static byte[] StreamOfEmpties(long offset, int length)
    {
        var frame = new byte[length + 12];
        var writer = new FrameWriter(frame);
        writer.Put((byte)0x0e);
        writer.Put(0L);
        writer.Put(offset);
        writer.Put((long)length);
        return frame[..(writer.At + length)];
    }

    [Test]
    [DisplayName(
        "RFC 9002 §5.2 and §6.2.1: the lowest round trip falls, and while a loss is being timed no probe is"
    )]
    public async Task LossTimerAlone()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        var now = 0L;
        for (var i = 0; i < 30; i++)
        {
            end.Append(new byte[10]);
            var number = peer.Read(now).Last(packet => packet.IsEliciting).Number;
            now += Micros.Second + (i == 0 ? 100 * Ms : 0);
            peer.Ack(now, (number, number));
        }
        end.Append(new byte[10]);
        var first = peer.Read(now).Last(packet => packet.IsEliciting).Number;
        end.Append(new byte[10]);
        var second = peer.Read(now).Last(packet => packet.IsEliciting).Number;
        peer.Ack(now + Micros.Second, (second, second));

        await Assert.That(end.Core.Recovery.RoundTrip.Lowest).IsEqualTo(Micros.Second);
        await Assert.That(end.Core.Recovery.Deadline - now).IsGreaterThan(1_100 * Ms);
        await Assert.That(first).IsLessThan(second);
    }

    [Test]
    [DisplayName("What is still owed after a run ended early is due at once")]
    public async Task ControlIsDue()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: false));
        peer.Send($"18 15 15 08 1122334455667788 {0:x32}", 0);
        end.Core.WriteRun(new byte[16 * ShortPacket.Datagram], 0, out _);

        await Assert.That(end.Core.Deadline(0)).IsEqualTo(0);
    }

    [Test]
    [DisplayName(
        "RFC 9002 §7.6: losing everything for three timeouts is persistent congestion, unless $between"
    )]
    [Arguments("nothing between arrived", 4, true)]
    [Arguments("it lasted for two and a half", 2.5, false)]
    [Arguments("a packet between arrived", 4, false)]
    [Arguments("an ack-only packet between arrived", 4, false)]
    [Arguments("no round trip was known then", 4, false)]
    public async Task PersistentCongestion(string between, double timeouts, bool isPersistent)
    {
        var speed = new RecordingWindow(64 * ShortPacket.Datagram);
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true) { Speed = speed });
        var first = SendOne(100 * Ms);
        if (!between.StartsWith("no round trip", StringComparison.Ordinal))
            peer.Ack(120 * Ms, (first, first));
        var start = 200 * Ms;
        var span = (long)(timeouts * end.Core.Recovery.RoundTrip.Timeout);
        SendOne(start);
        var middle = between.StartsWith("an ack-only", StringComparison.Ordinal)
            ? AnswerTwo(start + (span / 2))
            : SendOne(start + (span / 2));
        SendOne(start + span);
        var arrived = SendOne(start + span + (500 * Ms));
        if (between.StartsWith('a'))
            peer.Ack(start + span + (520 * Ms), (arrived, arrived), (middle, middle));
        else
            peer.Ack(start + span + (520 * Ms), (arrived, arrived));

        await Assert.That(speed.Losses).IsEquivalentTo([isPersistent], CollectionOrdering.Matching);

        long SendOne(long now)
        {
            end.Append(new byte[1]);
            return peer.Read(now).Single(packet => packet.IsEliciting).Number;
        }

        long AnswerTwo(long now)
        {
            peer.Send(Ping, now);
            peer.Send(Ping, now);
            return peer.Read(now).Single().Number;
        }
    }

    [Test]
    [DisplayName(
        "§8.2: a packet from before persistent congestion that is found lost only afterwards does not cut the window again"
    )]
    public async Task LostBeforeCollapse()
    {
        const long roundTrip = 100 * Ms;
        var speed = new Cubic();
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true) { Speed = speed });
        var now = 0L;
        var first = SendOne();
        now += roundTrip;
        peer.Ack(now, (first, first));
        for (var i = 0; i < 3; i++)
        {
            now += Micros.Second;
            SendOne();
        }
        var arrived = SendOne();
        now += roundTrip;
        peer.Ack(now, (arrived, arrived));
        var (least, lostAtOnce) = (speed.Window, end.Core.Recovery.Lost);
        now += roundTrip / 5;
        end.Core.OnDeadline(now);
        var lostLater = end.Core.Recovery.Lost - lostAtOnce;
        end.Append(new byte[60_000]);
        for (var round = 0; round < 3; round++)
        {
            var sent = peer.Read(now).Where(packet => packet.IsEliciting).ToList();
            now += roundTrip;
            foreach (var packet in sent)
                peer.Ack(now, (packet.Number, packet.Number));
        }

        await Assert.That(least).IsEqualTo(2 * ShortPacket.Datagram);
        await Assert.That(lostLater).IsEqualTo(1);
        await Assert.That(speed.Window).IsGreaterThanOrEqualTo(10 * ShortPacket.Datagram);

        long SendOne()
        {
            end.Append(new byte[1]);
            return peer.Read(now).Single(packet => packet.IsEliciting).Number;
        }
    }

    [Test]
    [DisplayName(
        "RFC 9000 §13.2.1: an ack still goes out after a confirmed one beside a refused packet, late: $isLate, with data to send: $hasData"
    )]
    [Arguments(true, true)]
    [Arguments(true, false)]
    [Arguments(false, false)]
    public async Task LateBesideAConfirmedAck(bool isLate, bool hasData)
    {
        var limits = new NetLimits(16_384, 8_192, 131_072);
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true) { Limits = limits });
        var late = peer.Seal([FrameType.Ping]);
        for (var i = 0; i < limits.GapLimit; i++)
            peer.Send($"0e 00 {0x4000 + (10 * (i + 1)):x4} 01 00", 0);
        var acked = peer.Read(0)[^1].Number;
        if (isLate)
            peer.Deliver(late, Ms);
        peer.Send(
            [FrameType.Ack, (byte)acked, 0, 0, 0, .. ScriptedPeer.Hex("0e 00 5000 01 00")],
            Ms
        );
        if (hasData)
            end.Append(new byte[10]);
        var answer = peer.Read(Ms);

        await Assert.That(end.Core.ClosedWith).IsNull();
        await Assert.That(answer[0].Ack?.Values[^2] == 0).IsEqualTo(isLate);
        await Assert.That(answer[0].Ack).IsNotNull();
        await Assert.That(end.Core.Deadline(Ms)).IsGreaterThan(Ms);
    }

    [Test]
    [DisplayName("§7: an ack-only packet does not hide a gap from the next packet")]
    public async Task GapBehindAnAck()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        end.Append(new byte[10]);
        peer.Read(0);
        peer.Send(Ping, 0, number: 5);
        peer.Read(25 * Ms);
        peer.Send("02 00 00 00 00", 30 * Ms, number: 7);
        peer.Send(Ping, 30 * Ms);

        await Assert.That(peer.Read(30 * Ms).Single().Ack?.Values[2]).IsEqualTo(8);
    }

    [Test]
    [DisplayName("RFC 9002 §6.2.1: an ack of nothing but acks ends the doubling")]
    public async Task AckOnlyEndsBackoff()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        end.Append(new byte[10]);
        peer.Read(0);
        var now = 8 * Micros.Second;
        peer.Run(now + 1);
        peer.Read(now);
        peer.Send(Ping, now);
        peer.Send(Ping, now);
        var ackOnly = peer.Read(now).Single().Number;
        peer.Ack(now, (ackOnly, ackOnly));
        // Until all that went before it is given up as lost, a loss is timed and no timeout shows.
        now += end.Core.Recovery.RoundTrip.LossDelay;
        end.Core.OnDeadline(now);
        peer.Read(now);

        await Assert
            .That(end.Core.Recovery.Deadline - now)
            .IsLessThanOrEqualTo(end.Core.Recovery.RoundTrip.Timeout);
    }

    [Test]
    [DisplayName("RFC 9000 §4.1: a blocked sender says so, and says it again when that is lost")]
    public async Task Blocked()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true) { PeerWindow = 100 });
        end.Append(new byte[500]);
        peer.Read(0);
        var told = peer.Read(Ms).Concat(peer.Read(Ms)).ToList();
        end.Core.OnDeadline(end.Core.Deadline(Ms));
        var probes = peer.Read(2 * Micros.Second);
        peer.Ack(2 * Micros.Second, (probes[^1].Number, probes[^1].Number));
        var again = peer.Read(2 * Micros.Second);

        await Assert.That(told).IsEmpty();
        await Assert.That(again.Exists(packet => packet.Has(FrameType.StreamDataBlocked))).IsTrue();
    }

    [Test]
    [DisplayName(
        "RFC 9002 §7.7: after an idle minute no more than 10 packets leave at once, though the window has room for them"
    )]
    public async Task Bursts()
    {
        const int bytesPerSecond = 1 << 20;
        var speed = new Cubic();
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true) { Speed = speed });
        for (var i = 0; i < 3; i++)
            end.Append(new byte[60_000]);
        var acks = new Queue<(long Due, long Number)>();
        for (var at = 0L; at < Micros.Second; at += Ms)
        {
            while (acks.TryPeek(out var ack) && ack.Due <= at)
            {
                acks.Dequeue();
                peer.Ack(at, (ack.Number, ack.Number));
            }
            foreach (var packet in peer.Read(at).Where(packet => packet.IsEliciting))
                acks.Enqueue((at + (50 * Ms), packet.Number));
        }
        var room = (speed.Window - end.Core.Recovery.InFlight) / ShortPacket.Datagram;
        var now = 60 * Micros.Second;
        end.Append(new byte[60_000]);
        var afterIdle = peer.Read(now).Count;
        var tenLater = peer.Read(now + (10 * Ms)).Count;
        var secondLater = peer.Read(now + Micros.Second).Count;

        await Assert.That(room).IsGreaterThan(30);
        await Assert.That(afterIdle).IsEqualTo(10);
        await Assert.That(tenLater).IsEqualTo(bytesPerSecond / 100 / ShortPacket.Datagram);
        await Assert.That(secondLater).IsEqualTo(10);
    }

    [Test]
    [DisplayName(
        "RFC 9002 §7.8: the window counts as used when more waits than it has room for, though only the pace holds it back, and not when all of it will fit"
    )]
    public async Task FullWindow()
    {
        var speed = new RecordingWindow(20 * ShortPacket.Datagram, bytesPerSecond: 1_000);
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: false) { Speed = speed });
        end.Append(new byte[15_000]);
        peer.Read(0);
        var whenItFits = speed.TimesHeldBack;
        end.Append(new byte[15_000]);
        peer.Read(0);

        await Assert.That(whenItFits).IsEqualTo(0);
        await Assert.That(speed.TimesHeldBack).IsGreaterThan(0);
        await Assert.That(end.Core.Recovery.InFlight).IsEqualTo(10 * ShortPacket.Datagram);
    }

    [Test]
    [DisplayName("RFC 9002 §7: a full window does not hold back an ack")]
    public async Task PastAFullWindow()
    {
        var (end, peer) = ScriptedPeer.With(
            new EndSetup(IsServer: true) { Speed = new FixedWindow(2 * ShortPacket.Datagram) }
        );
        end.Append(new byte[10_000]);
        var filled = peer.Read(0).Count;
        peer.Send(Ping, Ms);
        peer.Send(Ping, Ms);

        await Assert.That(filled).IsEqualTo(2);
        await Assert.That(peer.Read(Ms).Single().Ack).IsNotNull();
    }

    [Test]
    [DisplayName("Behind: the loop hears when the peer stops acknowledging and when it catches up")]
    public async Task Lag()
    {
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        end.Append(new byte[10]);
        var first = peer.Read(0).Single().Number;
        peer.Ack(40 * Ms, (first, first));
        end.Append(new byte[10]);
        var second = peer.Read(50 * Ms).Single().Number;
        peer.Run(700 * Ms);
        end.Receive(700 * Ms);
        var isBehind = end.Link.IsBehind;
        peer.Ack(710 * Ms, (second, second));
        end.Receive(710 * Ms);

        await Assert.That(isBehind).IsTrue();
        await Assert.That(end.Link.IsBehind).IsFalse();
    }

    [Test]
    [DisplayName("§4.2: a session closes at packet 2^28 - 65,536 and still tells its reason")]
    public async Task NumbersRunOut()
    {
        const long last = (1L << 28) - 65_536;
        var (end, peer) = ScriptedPeer.With(
            new EndSetup(IsServer: true) { FirstNumber = last - 3 }
        );
        var seen = new List<SeenPacket>();
        while (seen.Count < 10 && !end.Core.IsOver)
        {
            end.Append(new byte[10]);
            seen.AddRange(peer.Read(0));
        }

        await Assert.That(end.Core.ClosedWith).IsEqualTo(CloseCode.NumbersExhausted);
        await Assert
            .That(seen[^1].Frames.Single().Values)
            .IsEquivalentTo([0xFFFF_0003L], CollectionOrdering.Matching);
        await Assert.That(seen[^1].Number).IsEqualTo(last);
    }

    [Test]
    [Category(Seeds.Category)]
    [DisplayName(
        "Damaged packets, random frames under valid keys, late packets and acks of any kind never throw or spin, at a server or a client, logged in or not"
    )]
    public async Task Fuzz()
    {
        var seeds = Seeds.Scaled(10_000);
        var failures = new List<string>();
        var (survived, moved, forged) = (0, 0, 0L);
        var (dialled, loggedIn) = (new int[2], new int[2]);
        foreach (var seed in seeds)
        {
            var one = new FuzzedEnd(seed);
            try
            {
                one.Run();
            }
            catch (Exception thrown)
            {
                failures.Add($"seed {seed}: {thrown}");
            }
            survived += one.End.Core.IsOver ? 0 : 1;
            moved += one.HasMoved ? 1 : 0;
            forged += one.End.Core.Forgeries;
            var side = one.End.IsServer ? 1 : 0;
            dialled[side] += one.Dials ? 1 : 0;
            loggedIn[side] += one.HasLoggedIn ? 1 : 0;
        }

        await Assert.That(failures).IsEmpty();
        await Assert.That(survived).IsBetween(seeds.Length / 2, seeds.Length * 19 / 20);
        await Assert.That(loggedIn[0]).IsGreaterThan(dialled[0] / 10);
        await Assert.That(loggedIn[1]).IsGreaterThan(dialled[1] / 10);
        await Assert.That(moved).IsGreaterThan(seeds.Length / 20);
        await Assert.That(forged).IsGreaterThan(seeds.Length);
    }

    [Test]
    [DisplayName("A packet each way allocates nothing once warm, losses included")]
    public async Task AllocatesNothing()
    {
        var client = new End(new EndSetup(IsServer: false));
        var server = new End(new EndSetup(IsServer: true) { Seed = 2 });
        var message = new byte[900];
        var buffer = new byte[16 * ShortPacket.Datagram];
        var now = 0L;
        var written = 0;

        var perCall = Allocations.PerCall(() =>
        {
            now += 10 * Ms;
            server.Append(message);
            server.Append(message);
            for (var turn = 0; turn < 3; turn++)
            {
                Cross(server, client);
                Cross(client, server);
            }
            client.Discard(now);
        });

        await Assert.That(perCall).IsEqualTo(0);
        await Assert.That(server.Core.Recovery.Lost).IsGreaterThan(10);
        await Assert.That(client.Discarded).IsGreaterThan(500);
        await Assert.That(server.Core.ClosedWith ?? client.Core.ClosedWith).IsNull();

        void Cross(End from, End to)
        {
            if (from.Core.Deadline(now) <= now)
                from.Core.OnDeadline(now);
            var total = from.Core.WriteRun(buffer, now, out _);
            for (var at = 0; at < total; at += ShortPacket.Datagram)
                if (++written % 20 != 0)
                    to.Core.OnPacket(
                        buffer.AsSpan(at, Math.Min(ShortPacket.Datagram, total - at)),
                        default,
                        now
                    );
        }
    }
}
