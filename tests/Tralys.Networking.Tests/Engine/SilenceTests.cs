using Tralys.Networking.Packets;

namespace Tralys.Networking.Tests.Engine;

public class SilenceTests
{
    const long Second = Micros.Second;
    const long Day = 24 * 3_600 * Second;

    [Test]
    [DisplayName(
        "M1, M2, M5: a silence of a day is over when the day is, not for the packets it took, and a client tries another path before it has lasted twice as long: server $isServer"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task LastsADay(bool isServer)
    {
        var (end, peer) = ScriptedPeer.With(
            new EndSetup(isServer) { SilenceLimit = Day, Sockets = new CountedSockets() }
        );
        end.Append(new byte[10]);
        peer.Read(0);
        var over = isServer ? Day : Day + (5 * Second);
        var sent = peer.Run(over);
        var isEarly = end.Core.IsOver;
        end.Core.OnDeadline(over);
        var opened = sent.GroupBy(one => one.Packet.To.Socket)
            .Select(socket => socket.Min(one => one.At))
            .Order()
            .ToList();
        var late = opened
            .Zip(opened.Skip(1).Append(over))
            .Where(one => one.Second > (2 * one.First) + (3 * Second));

        await Assert.That(isEarly).IsFalse();
        await Assert.That(end.Core.EndedWith?.Reason).IsEqualTo(NetReason.SilentTooLong);
        await Assert.That(sent.Count).IsLessThan(4_000);
        await Assert.That(opened.Count).IsEqualTo(isServer ? 1 : End.FirstIds.Length);
        if (!isServer)
            await Assert.That(late).IsEmpty();
    }

    [Test]
    [DisplayName(
        "M2, M5: a device that reports a change every $every s through a silence of $limit s has a socket opened before it has looked for twice as long, up to the last seconds in which its server is there, and does not end for the packets"
    )]
    [Arguments(1, 60)]
    [Arguments(10, 600)]
    [Arguments(10, 86_400)]
    public async Task ReportsWithoutEnd(int every, int limit)
    {
        var (end, peer) = ScriptedPeer.With(
            new EndSetup(IsServer: false)
            {
                SilenceLimit = limit * Second,
                Sockets = new CountedSockets(),
            }
        );
        end.Append(new byte[10]);
        peer.Read(0);
        var sent = new List<(long At, SeenPacket Packet)>();
        for (var next = 0L; next < limit * Second; next += every * Second)
        {
            end.Core.OnNetworkChanged(next);
            sent.AddRange(peer.Run(next + (every * Second)));
        }
        var opened = sent.GroupBy(one => one.Packet.To.Socket)
            .Select(socket => socket.Min(one => one.At))
            .Order()
            .ToList();
        var late = opened
            .Zip(opened.Skip(1))
            .Where(one => one.Second > (2 * one.First) + (every * Second));

        await Assert.That(late).IsEmpty();
        await Assert.That(opened[^1]).IsGreaterThanOrEqualTo((limit - 3) * Second);
        await Assert.That(sent.Count).IsLessThan(4_000);
    }

    [Test]
    [DisplayName(
        "M6: acks that come one by one after the other side was held for 11 s give no round trip until one is for what was sent since"
    )]
    public async Task HeldAcks()
    {
        const long ms = Micros.Millisecond;
        var (end, peer) = ScriptedPeer.With(new EndSetup(IsServer: true));
        end.Append(new byte[10]);
        var first = peer.Read(0).Single().Number;
        peer.Ack(40 * ms, (first, first));
        end.Append(new byte[10]);
        var held = peer.Read(50 * ms).Single().Number;
        peer.Run(11 * Second);
        peer.Ack(11 * Second, (held, held));
        var after = end.Core.Recovery.RoundTrip.Latest;
        end.Append(new byte[10]);
        var next = peer.Read(11 * Second)[^1].Number;
        peer.Ack((11 * Second) + (60 * ms), (next, next));

        await Assert.That(after).IsEqualTo(40 * ms);
        await Assert.That(end.Core.Recovery.RoundTrip.Latest).IsEqualTo(60 * ms);
    }

    [Test]
    [DisplayName(
        "M1, M2: in the 20 s a client usually waits it pings and asks every 250 ms from beginning to end"
    )]
    public async Task UsualSilence()
    {
        var (end, peer) = ScriptedPeer.With(
            new EndSetup(IsServer: false) { Sockets = new CountedSockets() }
        );
        end.Append(new byte[10]);
        var last = peer.Run(Micros.Never).Where(one => one.At >= 15 * Second).ToList();

        await Assert
            .That(last.Count(one => one.Packet.Has(FrameType.PathChallenge)))
            .IsBetween(19, 26);
        await Assert.That(last.Count(one => one.Packet.Has(FrameType.Ping))).IsBetween(19, 26);
    }
}
