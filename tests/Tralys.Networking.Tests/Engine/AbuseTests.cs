using Tralys.Networking.Engine;
using Tralys.Networking.Packets;
using Tralys.Networking.Paths;

namespace Tralys.Networking.Tests.Engine;

// What a peer with valid keys may cost us. Each has brought down another QUIC library.
public class AbuseTests
{
    const long Ms = Micros.Millisecond;

    readonly End server;
    readonly ScriptedPeer peer;

    public AbuseTests() => (server, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));

    [Test]
    [DisplayName("A server that retires ids faster than its client can say so is closed")]
    public async Task RetiredWithoutEnd()
    {
        var (client, toClient) = ScriptedPeer.With(new EndSetup(IsServer: false));
        var sent = HeldIds.Limit;
        for (; sent < 200 && client.Core.ClosedWith is null; sent++)
            toClient.Send($"18 {0x4000 + sent:x4} {0x4000 + sent:x4} 08 {sent:x16} {0:x32}", 0);

        await Assert.That(client.Core.ClosedWith).IsEqualTo(CloseCode.ConnectionIdLimit);
        await Assert.That(sent).IsBetween(2 * HeldIds.Limit, 3 * HeldIds.Limit);
    }

    [Test]
    [DisplayName("A server that numbers its ids with a gap before each is closed")]
    public async Task NumberedWithGaps()
    {
        var (client, toClient) = ScriptedPeer.With(new EndSetup(IsServer: false));
        for (var i = 0; i < 200 && client.Core.ClosedWith is null; i++)
        {
            var sequence = 0x4000 + HeldIds.Limit + 2 + (i * 2);
            toClient.Send($"18 {sequence:x4} {sequence:x4} 08 {i:x16} {0:x32}", i * Ms);
            toClient.Read(i * Ms);
        }

        await Assert.That(client.Core.ClosedWith).IsEqualTo(CloseCode.ConnectionIdLimit);
    }

    [Test]
    [DisplayName("RFC 9000 §8.2.2: of 100 challenges waiting at once 8 are answered")]
    public async Task Challenges()
    {
        var challenge = ScriptedPeer.Hex("1a 0102030405060708");
        peer.Send([.. Enumerable.Repeat(challenge, 100).SelectMany(frame => frame)], 0);
        var answers = peer.Read(0).Count(packet => packet.Has(FrameType.PathResponse));

        await Assert.That(answers).IsEqualTo(8);
    }

    [Test]
    [DisplayName("H3: a packet of 160 frames counts as eleven, and one of padding as one")]
    public async Task ManyFrames()
    {
        byte[] pings = [.. Enumerable.Repeat(FrameType.Ping, 160)];
        for (var i = 0; i < 700; i++)
            peer.Send(pings, 0);
        for (var i = 0; i < 500; i++)
            peer.Send([FrameType.Ping, .. new byte[1_000]], 0);

        await Assert.That(peer.Read(0).Single().Ack?.Values[2] ?? 0).IsBetween(995, 1_005);
    }

    [Test]
    [DisplayName("M5: a peer that keeps us sending and acknowledges nothing is given up on")]
    public async Task Unanswered()
    {
        var sent = 0;
        var now = 0L;
        for (; !server.Core.IsOver; now += Ms / 2)
        {
            peer.Send([FrameType.Ping], now);
            peer.Send([FrameType.Ping], now);
            sent += peer.Read(now).Count;
        }

        await Assert.That(sent).IsBetween(8_000, 8_192);
        await Assert.That(now).IsLessThan(6 * Micros.Second);
    }

    [Test]
    [DisplayName("A lost packet is remembered for 4,096 more at most, however slow the peer seems")]
    public async Task Remembered()
    {
        const long roundTrip = 2 * Micros.Second;
        server.Append(new byte[10]);
        var first = peer.Read(0)[^1].Number;
        peer.Ack(roundTrip, (first, first));
        for (var i = 0; i < 5; i++)
            server.Append(new byte[1_100]);
        var last = peer.Read(roundTrip)[^1].Number;
        peer.Ack(2 * roundTrip, (last, last));
        var most = 0L;
        for (var i = 0; i < 10_000; i++)
        {
            var now = (2 * roundTrip) + (i * Ms / 2);
            peer.Send([FrameType.Ping], now);
            peer.Send([FrameType.Ping], now);
            last = peer.Read(now).LastOrDefault()?.Number ?? last;
            if (i % 100 == 0)
                peer.Ack(now, (last, last));
            most = Math.Max(most, server.Core.Recovery.Remembered);
        }

        await Assert.That(server.Core.IsOver).IsFalse();
        await Assert.That(most).IsBetween(1_000, 4_300);
    }

    static byte[] Repeated(string frames, int times) =>
        [.. Enumerable.Repeat(ScriptedPeer.Hex(frames), times).SelectMany(frame => frame)];

    [Test]
    [DisplayName(
        "A peer that acknowledges around one packet of data cannot make us remember all that follows"
    )]
    public async Task AckedAround()
    {
        server.Append(new byte[10]);
        peer.Read(0);
        var (newest, ackOnly, probing) = (-1L, -1L, -1L);
        var sent = 0;
        for (var now = 0L; now < 5 * Micros.Second && !server.Core.IsOver; now += Ms)
        {
            // Asked rarely: each answer costs as much of the budget as 32 packets.
            if (now % (100 * Ms) == 0)
                peer.Send(Repeated("1a 0102030405060708", 2), now);
            peer.Send([FrameType.Ping], now);
            peer.Send([FrameType.Ping], now);
            foreach (var packet in peer.Read(now))
            {
                sent++;
                if (packet.Has(FrameType.PathResponse))
                    (ackOnly, probing) = (newest, packet.Number);
                else if (!packet.IsEliciting)
                    newest = packet.Number;
            }
            if (ackOnly >= 0 && probing > ackOnly + 1)
                peer.Ack(now, (probing, probing), (ackOnly, ackOnly));
        }

        await Assert.That(sent).IsGreaterThan(5_000);
        await Assert.That(server.Core.Recovery.Remembered).IsLessThan(4_200);
        await Assert.That(server.Core.Recovery.Lost).IsGreaterThan(0);
    }

    [Test]
    [DisplayName("H3: an ack counts by the ranges it names, remembered or not")]
    public async Task ManyRanges()
    {
        const int ranges = 500;
        var (end, asking) = ScriptedPeer.With(
            new EndSetup(IsServer: true) { FirstNumber = 100_000 }
        );
        var frame = new byte[1_100];
        var writer = new FrameWriter(frame);
        writer.Put(FrameType.Ack);
        writer.Put(99_000L);
        writer.Put((byte)0);
        writer.Put(ranges - 1L);
        for (var i = 0; i < (2 * ranges) - 1; i++)
            writer.Put((byte)0);
        for (var i = 0; i < 4_000; i++)
            asking.Send(frame[..writer.At], 0);
        asking.Send("01", 0);
        asking.Send("01", 0);
        var answered = asking.Read(0);

        await Assert.That(end.Core.ClosedWith).IsNull();
        await Assert.That(answered).IsEmpty();
    }

    [Test]
    [DisplayName(
        "H3: what acks make us look through counts, and so do answers to challenges and empty messages"
    )]
    public async Task HiddenCosts()
    {
        const long roundTrip = 2 * Micros.Second;
        server.Append(new byte[10]);
        var first = peer.Read(0)[^1].Number;
        peer.Ack(roundTrip, (first, first));
        for (var i = 0; i < 5; i++)
            server.Append(new byte[1_100]);
        var last = peer.Read(roundTrip)[^1].Number;
        peer.Ack(2 * roundTrip, (last, last));
        var now = 2 * roundTrip;
        // Numbers the server skipped must not be named, so what was read is told in stretches.
        var stretches = new List<(long Low, long High)>();
        for (var i = 0; i < 3_000; i++, now += Ms)
        {
            peer.Send("01", now);
            peer.Send("01", now);
            foreach (var number in peer.Read(now).Select(packet => packet.Number))
                if (stretches.Count > 0 && stretches[^1].High == number - 1)
                    stretches[^1] = (stretches[^1].Low, number);
                else
                    stretches.Add((number, number));
        }
        stretches.Reverse();
        var before = server.Core.Recovery.Walked;
        for (var i = 0; i < 4_000; i++)
            peer.Ack(now, [.. stretches]);
        var walked = server.Core.Recovery.Walked - before;

        var (_, asking) = ScriptedPeer.With(new EndSetup(IsServer: true));
        var answers = 0;
        for (var at = 0L; at < Micros.Second; at += Ms / 4)
        {
            asking.Send(Repeated("1a 0102030405060708", 8), at);
            answers += asking.Read(at).Count(packet => packet.Has(FrameType.PathResponse));
        }

        var (filled, filling) = ScriptedPeer.With(new EndSetup(IsServer: true));
        for (var i = 0; i < 4_000; i++)
        {
            var frame = new byte[1_110];
            var writer = new FrameWriter(frame);
            writer.Put((byte)0x0e);
            writer.Put(0L);
            writer.Put(i * 1_000L);
            writer.Put(1_000L);
            filling.Send(frame[..(writer.At + 1_000)], 0);
            filled.Discard(0);
            filling.Read(0);
        }

        await Assert.That(server.Core.ClosedWith).IsNull();
        await Assert.That(walked).IsBetween(1_000_000, 8_000L * 16 * 16);
        await Assert.That(answers).IsBetween(200, 500);
        await Assert.That(filled.Discarded).IsBetween(300_000, 1_000_000);
    }

    [Test]
    [DisplayName(
        "H3: what we look through for losses counts, though each ack names a single packet"
    )]
    public async Task HiddenLosses()
    {
        const long roundTrip = 2 * Micros.Second;
        server.Append(new byte[10]);
        var first = peer.Read(0)[^1].Number;
        peer.Ack(roundTrip, (first, first));
        for (var i = 0; i < 5; i++)
            server.Append(new byte[1_100]);
        var last = peer.Read(roundTrip)[^1].Number;
        peer.Ack(2 * roundTrip, (last, last));
        var answers = 0;
        for (var i = 0; i < 4_000; i++)
        {
            peer.Send([FrameType.Ping], 2 * roundTrip);
            peer.Send([FrameType.Ping], 2 * roundTrip);
            foreach (var packet in peer.Read(2 * roundTrip))
            {
                answers++;
                peer.Ack(2 * roundTrip, (packet.Number, packet.Number));
            }
        }

        await Assert.That(server.Core.ClosedWith).IsNull();
        await Assert.That(answers).IsBetween(1_000, 2_000);
    }

    [Test]
    [DisplayName(
        "H3: messages a slow loop takes one at a time cost as much as the same ones taken together"
    )]
    public async Task FewAtATime()
    {
        const int many = 640_000;
        var (together, apart) = (new PacketBudget(0), new PacketBudget(0));
        together.ChargeMessages(many, 0);
        for (var i = 0; i < many; i++)
            apart.ChargeMessages(1, 0);

        await Assert.That(together.RestsUntil(0)).IsEqualTo((Micros.Second / 2) + 1);
        await Assert.That(apart.RestsUntil(0)).IsEqualTo(together.RestsUntil(0));
    }
}
