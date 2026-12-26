using Tralys.Networking.Boundary;
using Tralys.Networking.Engine;
using Tralys.Networking.Packets;
using Tralys.Networking.Paths;
using TUnit.Assertions.Enums;

namespace Tralys.Networking.Tests.Engine;

public class ClosingTests
{
    const long Ms = Micros.Millisecond;
    const uint Reason = 7;

    readonly End end;
    readonly ScriptedPeer peer;

    public ClosingTests() =>
        (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true) { Slots = 2 });

    [Test]
    [DisplayName("C1: a drain says goodbye once everything appended is acknowledged")]
    public async Task Drains()
    {
        end.Append(new byte[100]);
        end.Close(CloseWord.Drain(Reason));
        var data = peer.Read(0);
        var early = peer.Read(10 * Ms);
        peer.Ack(20 * Ms, (data[0].Number, data[0].Number));
        var goodbye = peer.Read(20 * Ms);
        end.Receive(20 * Ms);

        await Assert.That(data.Single().Stream?.Data.Length).IsEqualTo(102);
        await Assert.That(early).IsEmpty();
        await Assert.That(goodbye.Single().Frames.Single().Values).IsEquivalentTo([(long)Reason]);
        await Assert.That(end.DownWhy).IsEqualTo(CloseWord.Drain(Reason));
    }

    [Test]
    [DisplayName("C1: a drain nobody acknowledges becomes an abort after 10 s")]
    public async Task DrainGivesUp()
    {
        peer.Send("01", 0);
        end.Append(new byte[100]);
        end.Close(CloseWord.Drain(Reason));
        peer.Read(0);
        var closedAt = peer.Run(Micros.Never)[^1].At;
        end.Receive(closedAt);

        await Assert.That(closedAt).IsEqualTo(10 * Micros.Second);
        await Assert.That(end.DownWhy).IsEqualTo(CloseWord.Abort(Reason));
    }

    [Test]
    [DisplayName("C1: an abort goes out at once, and nothing appended before it does")]
    public async Task Aborts()
    {
        end.Append(new byte[100]);
        end.Close(CloseWord.Abort(Reason));
        var sent = peer.Read(0);

        await Assert.That(sent.Single().Frames.Single().Type).IsEqualTo(FrameType.CloseApplication);
    }

    [Test]
    [DisplayName("C4: crossing the cap tells the peer Overflow")]
    public async Task Overflows()
    {
        var (small, other) = ScriptedPeer.With(
            new EndSetup(IsServer: true) { Limits = new NetLimits(16_384, 8_192, 20_000) }
        );
        while (small.Append(new byte[8_000])) { }
        var said = other.Read(0);
        small.Receive(0);

        await Assert.That(said.Single().Frames.Single().Values).IsEquivalentTo([0xFFFF_0001L]);
        await Assert.That(small.DownWhy.Cause).IsEqualTo(DownCause.Overflow);
    }

    [Test]
    [DisplayName(
        "C3: Down waits for messages the peer sent before its close, however full the ring"
    )]
    public async Task PeerClosesBehindMessages()
    {
        peer.Send("0e 00 00 08 01aa 01bb 01cc 01dd 1d 05 00", 0);
        var isOver = end.Core.IsOver;
        var isDownEarly =
            end.Link.Ending == LinkEnding.Down
            || Hardware.Read(ref end.Link.FromWorker.DownAfter) != 0;
        end.Receive(0);

        await Assert.That(isOver).IsTrue();
        await Assert.That(isDownEarly).IsFalse();
        await Assert
            .That(end.Received.Select(message => message[0]))
            .IsEquivalentTo(
                [(byte)0xaa, (byte)0xbb, (byte)0xcc, (byte)0xdd],
                CollectionOrdering.Matching
            );
        await Assert.That(end.DownWhy).IsEqualTo(CloseWord.Abort(5, DownCause.PeerReason));
        await Assert.That(end.Core.TakeClosed(0)).IsNull();
    }

    // What is left of the session once this end has said goodbye.
    ClosedSession Closed(long now = 0)
    {
        end.Close(CloseWord.Abort(Reason));
        peer.Read(now);
        var closed =
            end.Core.TakeClosed(now) ?? throw new InvalidOperationException("nothing left");
        end.Core.Dispose();
        return closed;
    }

    [Test]
    [DisplayName(
        "S4: a client whose HANDSHAKE_DONE is lost is up with the first stream bytes, and gets them though a close follows"
    )]
    public async Task ClosesBehindLostHandshakeDone()
    {
        var (client, server) = ScriptedPeer.With(new EndSetup(IsServer: false) { Dials = true });
        client.Link.IsUp = false;
        server.Prove(0);
        client.Core.TryChoose(0);
        server.Send("0a 00 02 01 61", 0);
        server.Send("1d 07 00", 0);
        client.Receive(0);

        await Assert
            .That(client.Events)
            .IsEquivalentTo([ReceivedKind.Up, ReceivedKind.Down], CollectionOrdering.Matching);
        await Assert.That(client.Received.Single()).IsEquivalentTo("a"u8.ToArray());
    }

    [Test]
    [DisplayName(
        "C3: a closed session answers the 1st, 2nd, 4th and 8th packet it can open, each with less than three times its bytes and under a number never used before"
    )]
    public async Task ClosedSessionAnswers()
    {
        var closed = Closed();
        var answers = new List<(int Packet, long Number, bool IsSmall)>();
        for (var i = 1; i <= 10; i++)
        {
            var target = new byte[ShortPacket.Datagram];
            var late = peer.Seal([(byte)FrameType.Ping]);
            var isForgeryAnswered =
                closed.OnPacket((byte[])[.. late[..^1], (byte)~late[^1]], default, target) > 0;
            var size = closed.OnPacket(late, default, target);
            if (size > 0)
                answers.Add((i, peer.Open(target[..size]).Number, size < 3 * late.Length));
            await Assert.That(isForgeryAnswered).IsFalse();
        }

        await Assert
            .That(answers.Select(answer => answer.Packet))
            .IsEquivalentTo([1, 2, 4, 8], CollectionOrdering.Matching);
        await Assert.That(answers.TrueForAll(answer => answer.IsSmall)).IsTrue();
        await Assert.That(answers.Select(answer => answer.Number).Distinct().Count()).IsEqualTo(4);
        await Assert.That(answers[0].Number).IsGreaterThan(0);
        await Assert.That(closed.IsDone((10 * Micros.Second) - 1)).IsFalse();
        await Assert.That(closed.IsDone(10 * Micros.Second)).IsTrue();
    }

    [Test]
    [DisplayName(
        "C3: a goodbye is said $repeats times more once $what has come back, and that gets no answer"
    )]
    [Arguments("nothing", "", 3)]
    [Arguments("the answer", "1c 00 00 00", 0)]
    [Arguments("the other side's own goodbye, said at the same time", "1d 05 00", 0)]
    public async Task RepeatsGoodbye(string what, string frames, int repeats)
    {
        var closed = Closed();
        var target = new byte[ShortPacket.Datagram];
        var saidBack =
            frames.Length > 0
                ? closed.OnPacket(peer.Seal(ScriptedPeer.Hex(frames)), default, target)
                : 0;
        var said = 0;
        for (; closed.IsTelling; said += closed.Tell(target, closed.Deadline) > 0 ? 1 : 0) { }

        await Assert.That(saidBack).IsEqualTo(0);
        await Assert.That(said).IsEqualTo(repeats);
        await Assert.That(closed.IsDone(9 * Micros.Second)).IsEqualTo(repeats == 0);
    }

    [Test]
    [DisplayName("C1: a drain asked for during the login has its ten seconds from the end of it")]
    public async Task DrainsFromUp()
    {
        var (dialled, other) = ScriptedPeer.With(new EndSetup(IsServer: true) { Dials = true });
        dialled.Append(new byte[100]);
        dialled.Close(CloseWord.Drain(Reason));
        other.Read(0);
        dialled.Core.Open();
        other.Send("01", 6 * Micros.Second);
        other.Read(6 * Micros.Second);
        var closedAt = other.Run(Micros.Never)[^1].At;

        await Assert.That(closedAt).IsEqualTo(16 * Micros.Second);
    }

    [Test]
    [DisplayName("M5: a session that ended in silence tells a client that comes back")]
    public async Task ComesBackTooLate()
    {
        peer.Run(Micros.Never);
        var target = new byte[ShortPacket.Datagram];
        var closed = end.Core.TakeClosed(16 * Micros.Second);
        var isTelling = closed?.IsTelling;
        var size = closed?.OnPacket(peer.Seal([(byte)FrameType.Ping]), default, target) ?? 0;

        await Assert
            .That(peer.Open(target[..size]).Frames[0].Values)
            .IsEquivalentTo([0xFFFF_0005L]);
        await Assert.That(isTelling).IsFalse();
    }

    [Test]
    [DisplayName(
        "C2: silence that runs out in the same moment does not replace the reason already owed"
    )]
    public async Task FirstReasonStays()
    {
        end.Append(new byte[10]);
        peer.Read(0);
        var over = 15 * Micros.Second;
        peer.Run(over);
        peer.Send("1f", over);
        end.Core.OnDeadline(over);
        var said = peer.Read(over);

        await Assert.That(said.Single().Frames.Single().Values).IsEquivalentTo([0x07L]);
    }

    [Test]
    [DisplayName("C3: a goodbye on a path that has not answered yet is not answered")]
    public async Task ClosedWhileAsking()
    {
        var (client, server) = ScriptedPeer.With(new EndSetup(IsServer: false) { Dials = true });
        server.Send("1c 0a 00 00", 0);

        await Assert.That(client.Core.IsOver).IsTrue();
        await Assert.That(server.Read(0)).IsEmpty();
    }

    [Test]
    [DisplayName("C3: a closed session keeps its ids until it stops answering")]
    public async Task KeepsIds()
    {
        var closed = Closed();
        var kept = end.Ids.Removed.Count;
        closed.Dispose();

        await Assert.That(kept).IsEqualTo(0);
        await Assert.That(end.Ids.Removed.Count).IsEqualTo(HeldIds.Limit);
    }

    [Test]
    [DisplayName("C3: a goodbye is said again a timeout after the last one, not at once")]
    public async Task SpacesGoodbyes()
    {
        end.Close(CloseWord.Abort(7));
        peer.Read(0);
        var every = end.Core.Recovery.RoundTrip.Timeout;
        using var closed =
            end.Core.TakeClosed(0) ?? throw new InvalidOperationException("nothing left");
        var target = new byte[ShortPacket.Datagram];
        var said = new List<long>();
        while (closed.IsTelling)
        {
            var now = closed.Deadline;
            if (closed.Tell(target, now) > 0)
                said.Add(now);
        }

        await Assert
            .That(said)
            .IsEquivalentTo([every, 2 * every, 3 * every], CollectionOrdering.Matching);
    }
}
