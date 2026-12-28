using System.Buffers.Binary;
using Tralys.Networking.Boundary;
using Tralys.Networking.Packets;
using Tralys.Networking.Paths;
using Tralys.Networking.Testing;

namespace Tralys.Networking.Tests.Engine;

public class ClientMoveTests
{
    const long Ms = Micros.Millisecond;

    readonly CountedSockets sockets = new();
    readonly End end;
    readonly ScriptedPeer peer;

    public ClientMoveTests() =>
        (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: false) { Sockets = sockets });

    [Test]
    [DisplayName(
        "M1, M2, M8: a client that wins a path stays silent until something sent there is acknowledged, and fills its packets until one arrives. What it left behind never counts as lost"
    )]
    public async Task Moves()
    {
        end.Append(new byte[10]);
        var before = peer.Read(0).Single().Number;
        var (asked, question) = peer.RunUntil(packet => packet.To.Socket == 1);
        peer.From = new Route(default, 1);
        peer.Send($"1b {question.Frames[0].Values[0]:x16}", asked + (40 * Ms));
        var isMoved = end.Core.Active.Socket == 1;
        var guess = end.Core.Recovery.RoundTrip.Smoothed;
        var after = peer.Read(asked + (40 * Ms));
        peer.Ack(asked + (50 * Ms), (before, before));
        var isStillSilent = end.Core.IsSilent && !end.Core.Recovery.RoundTrip.IsMeasured;
        var isConfirmed = end.Unconfirmed == 0;
        var useful = after.Last(packet => packet.IsEliciting);
        peer.Ack(asked + (90 * Ms), (useful.Number, useful.Number));
        end.Append(new byte[10]);
        var settled = peer.Read(asked + (100 * Ms)).Last(packet => packet.Stream is not null);
        end.Core.WriteGauges();

        await Assert.That(isMoved).IsTrue();
        await Assert.That(end.Link.Gauges.Lost).IsEqualTo(0);
        await Assert.That(guess).IsEqualTo(40 * Ms);
        await Assert.That(isStillSilent).IsTrue();
        await Assert.That(isConfirmed).IsTrue();
        await Assert
            .That(
                after
                    .Where(packet => packet.IsEliciting)
                    .All(packet => packet.Size == ShortPacket.Datagram)
            )
            .IsTrue();
        await Assert.That(after.Exists(packet => packet.Has(FrameType.PathChallenge))).IsTrue();
        await Assert.That(end.Core.IsSilent).IsFalse();
        await Assert.That(end.Core.Recovery.RoundTrip.Latest).IsEqualTo(50 * Ms);
        await Assert.That(settled.Size).IsLessThan(200);
    }

    [Test]
    [DisplayName(
        "RFC 9000 §9: a client whose choice has not been answered looks for no other path, whatever its device reports and however long it hears nothing"
    )]
    public async Task NotBeforeOpen()
    {
        var (dialling, other) = ScriptedPeer.With(
            new EndSetup(IsServer: false) { Sockets = sockets, Dials = true }
        );
        other.Prove(0);
        dialling.Core.TryChoose(0);
        var asked = other.Read(0).Count(packet => packet.Has(FrameType.Ping));
        dialling.Core.OnNetworkChanged(0);
        other.Run(10 * Micros.Second);

        await Assert.That(asked).IsEqualTo(1);
        await Assert.That(sockets.Opened).IsEqualTo(0);
    }

    [Test]
    [DisplayName(
        "RFC 9000 §9.3.3: a client asked on the path in use answers with more than a probe"
    )]
    public async Task AnswersOnTheActivePath()
    {
        peer.Send("1a 0102030405060708", 0);
        var answer = peer.Read(0).First(packet => packet.Has(FrameType.PathResponse));

        await Assert.That(answer.Has(FrameType.Ping)).IsTrue();
        await Assert.That(answer.Size).IsEqualTo(ShortPacket.Datagram);
    }

    [Test]
    [DisplayName(
        "M5: acks of what went out before the network changed keep a client from giving up, though it stays silent"
    )]
    public async Task HeardOnlyFromBefore()
    {
        var before = new List<long>();
        for (var i = 0; i <= 25; i++)
        {
            end.Append(new byte[10]);
            before.Add(peer.Read(0).Single().Number);
        }
        end.Core.OnNetworkChanged(0);
        for (var second = 1; second <= 25; second++)
        {
            peer.Run(second * Micros.Second);
            peer.Ack(second * Micros.Second, (before[second], before[second]));
        }

        await Assert.That(end.Core.IsSilent).IsTrue();
        await Assert.That(end.Core.IsOver).IsFalse();
    }

    [Test]
    [DisplayName(
        "M2: once silent, another report opens a socket at once, a second after the last at the soonest, and older acks count no more"
    )]
    public async Task ReportedAgain()
    {
        end.Append(new byte[10]);
        var before = peer.Read(0).Single().Number;
        var (silentAt, _) = peer.RunUntil(packet => packet.To.Socket == 1);
        var reportedAt = silentAt + (300 * Ms);
        end.Core.OnNetworkChanged(reportedAt);
        peer.Ack(reportedAt, (before, before));
        var isStillSilent = end.Core.IsSilent;
        var (openedAt, _) = peer.RunUntil(packet => packet.To.Socket == 2);
        var lateReport = openedAt + (3_500 * Ms);
        peer.Run(lateReport);
        var known = sockets.Opened;
        end.Core.OnNetworkChanged(lateReport);
        var next = end.Core.Deadline(lateReport);
        end.Core.OnDeadline(lateReport);

        await Assert.That(isStillSilent).IsTrue();
        await Assert.That(openedAt - silentAt).IsEqualTo(Micros.Second);
        await Assert.That(next).IsLessThanOrEqualTo(lateReport);
        await Assert.That(sockets.Opened).IsEqualTo(known + 1);
    }

    [Test]
    [DisplayName(
        "RFC 9000 §5.1.1 and §5.1.2: ids retired by the frame that brings a new one do not count, and no searched path goes on using them"
    )]
    public async Task RetiredWhileSearching()
    {
        const string token = "00000000000000000000000000000000";
        end.Append(new byte[10]);
        peer.Read(0);
        var (now, _) = peer.RunUntil(packet => packet.To.Socket == 1);
        var used = new HashSet<ulong?>();
        for (var sequence = 21; sequence < 42; sequence++)
        {
            peer.Send($"18 {sequence:x2} 15 08 {0xA0 + sequence:x16} {token}", now);
            used.Add(end.IdOn(new Route(default, 1)));
            used.Add(end.ActiveId);
        }
        var closed = end.Core.ClosedWith;
        peer.RunUntil(packet => packet.To.Socket == 2);
        var idOnNext = end.IdOn(new Route(default, 2));

        await Assert.That(closed).IsNull();
        await Assert.That(End.FirstIds.Any(id => used.Contains(id))).IsFalse();
        await Assert.That(idOnNext).IsNotNull();
        await Assert.That(used.Contains(idOnNext)).IsFalse();
    }

    [Test]
    [DisplayName(
        "M2: a client short of ids that gets new ones tries the next path a second after the last, not as late as the shortage had it wait"
    )]
    public async Task NewIdsEndTheWait()
    {
        const int spent = 17;
        const int givenBack = 13;
        var sockets = new CountedSockets();
        var (end, peer) = ScriptedPeer.With(
            new EndSetup(IsServer: false) { Sockets = sockets, SilenceLimit = 60 * Micros.Second }
        );
        end.Append(new byte[10]);
        var before = peer.Read(0).Single().Number;
        var openedAt = -Micros.Second;
        while (sockets.Opened < spent && openedAt < 30 * Micros.Second)
        {
            openedAt += Micros.Second;
            end.Core.OnNetworkChanged(openedAt);
            peer.Read(openedAt);
        }
        var opened = sockets.Opened;
        peer.Ack(openedAt, (before, before));
        end.Core.OnNetworkChanged(openedAt);
        for (var sequence = 21; sequence < 21 + givenBack; sequence++)
            peer.Send(
                $"18 {sequence:x2} 00 08 {0xA0 + sequence:x16} 00000000000000000000000000000000",
                openedAt
            );
        end.Core.OnDeadline(openedAt + Micros.Second);

        await Assert.That(opened).IsEqualTo(spent);
        await Assert.That(end.Core.ClosedWith).IsNull();
        await Assert.That(sockets.Opened).IsEqualTo(spent + 1);
    }

    [Test]
    [DisplayName(
        "M2: a client that begins to look with one spare id keeps it for the last seconds before its server gives up"
    )]
    public async Task KeepsTheLastId()
    {
        var sockets = new CountedSockets();
        var (end, peer) = ScriptedPeer.With(
            new EndSetup(IsServer: false) { Sockets = sockets, FirstIds = End.FirstIds[..2] }
        );
        end.Append(new byte[10]);
        peer.Read(0);
        end.Core.OnNetworkChanged(0);
        var atOnce = sockets.Opened;
        var (openedAt, _) = peer.RunUntil(packet => packet.To.Socket == 1);

        await Assert.That(atOnce).IsEqualTo(0);
        await Assert.That(openedAt).IsBetween(12 * Micros.Second, 15 * Micros.Second);
    }

    [Test]
    [DisplayName("RFC 9000 §10.3.1: $what does not end a client that looks for a path")]
    [Arguments("the token of the id used on another socket", 0, 1, 0)]
    [Arguments("the token of an id not used yet", 9, 0, 0)]
    [Arguments("a token that is wrong in one bit", 0, 0, 1)]
    public async Task IsNoReset(string what, int id, int socket, int wrong)
    {
        end.Append(new byte[10]);
        peer.Read(0);
        var (now, _) = peer.RunUntil(packet => packet.To.Socket == 1);
        end.Core.OnPacket(Reset(id, wrong), new Route(default, socket), now);

        await Assert.That(end.Core.IsOver).IsFalse();
    }

    [Test]
    [DisplayName(
        "RFC 9000 §10.3.1: the token of the id used on a socket ends the session by that socket, the one in use or one being tried, whatever the packet looks like, and nothing is sent any more: $socket"
    )]
    [Arguments(0, 0x40)]
    [Arguments(1, 0xC0)]
    public async Task IsReset(int socket, int firstByte)
    {
        end.Append(new byte[10]);
        peer.Read(0);
        var (now, _) = peer.RunUntil(packet => packet.To.Socket == 1);
        var reset = Reset(id: socket);
        reset[0] = (byte)firstByte;
        end.Core.OnPacket(reset, new Route(default, socket), now);
        end.Receive(now);

        await Assert.That(end.DownWhy.Cause).IsEqualTo(DownCause.Forgotten);
        await Assert.That(peer.Run(Micros.Never)).IsEmpty();
        await Assert.That(end.Core.TakeClosed(now)).IsNull();
    }

    [Test]
    [DisplayName(
        "C3: a client that says goodbye to a server that no longer knows it has nothing left to say"
    )]
    public async Task GoodbyeToNobody()
    {
        end.Append(new byte[10]);
        end.Close(CloseWord.Abort(7));
        peer.Read(0);
        using var closed =
            end.Core.TakeClosed(0) ?? throw new InvalidOperationException("nothing left");
        var answer = closed.OnPacket(Reset(id: 0), default, new byte[ShortPacket.Datagram]);

        await Assert.That(answer).IsEqualTo(0);
        await Assert.That(closed.IsTelling).IsFalse();
        await Assert.That(closed.IsDone(0)).IsTrue();
    }

    static byte[] Reset(int id, int wrong = 0)
    {
        var packet = new byte[30];
        var token = End.Numbered(End.FirstIds)[id].ResetToken ^ (UInt128)wrong;
        StatelessReset.Write(packet, token, new SimRandom(1).Fill);
        return packet;
    }

    [Test]
    [DisplayName(
        "RFC 9000 §9.5, C3: a goodbye that answers on a path being tried carries that path's id, whoever closed: $isOurs"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task GoodbyeOnATriedPath(bool isOurs)
    {
        end.Append(new byte[10]);
        peer.Read(0);
        var (now, _) = peer.RunUntil(packet => packet.To.Socket == 1);
        var tried = new Route(default, 1);
        var target = new byte[ShortPacket.Datagram];
        var answered = tried;
        if (isOurs)
        {
            end.Close(CloseWord.Abort(7));
            peer.Read(now);
            using var closed =
                end.Core.TakeClosed(now) ?? throw new InvalidOperationException("nothing left");
            closed.OnPacket(peer.Seal([(byte)FrameType.Ping]), tried, target);
        }
        else
        {
            peer.From = tried;
            peer.Send("1d 07 00", now);
            end.Core.Write(target, now, out answered);
        }

        await Assert.That(answered).IsEqualTo(tried);
        await Assert
            .That(BinaryPrimitives.ReadUInt64BigEndian(target.AsSpan(1)))
            .IsEqualTo(end.IdOn(tried) ?? 0);
    }
}
