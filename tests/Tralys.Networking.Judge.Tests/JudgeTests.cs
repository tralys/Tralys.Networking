using System.Collections.Concurrent;
using Tralys.Networking.Packets;
using Tralys.Networking.Speed;
using Tralys.Networking.Testing;
using Tralys.Networking.Tests;
using Tralys.Networking.Tests.Engine;

namespace Tralys.Networking.Judge.Tests;

public class JudgeTests
{
    const int Limit = 262_144;
    const int Acks = 3;

    static readonly ParallelOptions fourAtOnce = new() { MaxDegreeOfParallelism = 4 };

    // Messages of one byte, so that where a stream was cut shows in how many were read.
    static readonly byte[][] letters = [.. Enumerable.Range(0, 100).Select(i => new[] { (byte)i })];
    static readonly byte[] stream = [.. letters.SelectMany(letter => new byte[] { 1, letter[0] })];

    readonly record struct Means(double Delay, double Packets);

    static readonly Lazy<(Means Means, ConcurrentQueue<string> Failures)> yardstick = new(() =>
    {
        var failures = new ConcurrentQueue<string>();
        return (Run(new Pairing(false, false), moves: false, failures), failures);
    });

    static Means Run(Pairing pairing, bool moves, ConcurrentQueue<string> failures)
    {
        var seeds = Seeds.Scaled(500);
        var outcomes = new Outcome[seeds.Length];
        Parallel.For(
            0,
            seeds.Length,
            fourAtOnce,
            index =>
            {
                try
                {
                    outcomes[index] = new Link(seeds[index], pairing, moves).Run();
                }
                catch (Exception thrown)
                {
                    failures.Enqueue($"{pairing} seed {seeds[index]}: {thrown.Message}");
                }
            }
        );
        return new Means(
            outcomes.Average(outcome => outcome.MeanDelay),
            outcomes.Average(outcome => outcome.Packets)
        );
    }

    [Test]
    [DisplayName(
        "Everything arrives once and in order, as soon as between two ngtcp2 ends and in no more packets: client ours $isClientOurs, server ours $isServerOurs"
    )]
    [Arguments(true, true)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task Talks(bool isClientOurs, bool isServerOurs)
    {
        var failures = new ConcurrentQueue<string>();
        var ours = Run(new Pairing(isClientOurs, isServerOurs), moves: false, failures);
        var theirs = yardstick.Value.Means;

        await Assert.That(failures).IsEmpty();
        await Assert.That(yardstick.Value.Failures).IsEmpty();
        await Assert.That(ours.Delay).IsLessThan(theirs.Delay * 1.1);
        await Assert.That(ours.Packets).IsLessThan(theirs.Packets);
    }

    [Test]
    [DisplayName(
        "RFC 9000 §8.2.2 and §9: a session survives a new address, and a challenge is answered where it was asked: client ours $isClientOurs, server ours $isServerOurs"
    )]
    [Arguments(true, true)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task Moves(bool isClientOurs, bool isServerOurs)
    {
        var failures = new ConcurrentQueue<string>();
        Run(new Pairing(isClientOurs, isServerOurs), moves: true, failures);

        await Assert.That(failures).IsEmpty();
    }

    [Test]
    [DisplayName(
        "Odd and hostile packets get the same close code, the same acks and the same messages from ngtcp2"
    )]
    public async Task OddPackets()
    {
        var differences = new ConcurrentQueue<string>();
        var closed = 0;
        var seeds = Seeds.Scaled(10_000);
        Parallel.ForEach(
            seeds,
            fourAtOnce,
            seed =>
            {
                var (ours, theirs, sent) = Answers(new SimRandom(seed));
                if (ours.StartsWith("closes", StringComparison.Ordinal))
                    Interlocked.Increment(ref closed);
                if (ours != theirs)
                    differences.Enqueue($"seed {seed}: [{sent}] ours {ours}, theirs {theirs}");
            }
        );

        await Assert.That(differences).IsEmpty();
        await Assert.That(closed).IsBetween(seeds.Length / 4, seeds.Length * 3 / 4);
    }

    [Test]
    [DisplayName(
        "RFC 9000 §10.3: our reset ends an ngtcp2 client and ngtcp2's ends ours, of any size a server sends, and one for another id ends neither"
    )]
    public async Task Resets()
    {
        var ids = End.Numbered(End.FirstIds);
        var wrong = new List<string>();
        for (var length = 28; length <= StatelessReset.Largest; length++)
            foreach (var id in (int[])[0, 9])
            {
                var rng = new SimRandom((ulong)length);
                var ours = new byte[length];
                StatelessReset.Write(ours, ids[id].ResetToken, rng.Fill);
                var theirs = JudgeEnd.WriteReset(length, ids[id].ResetToken, rng);
                var end = new End(new EndSetup(IsServer: false));
                using var judge = new JudgeEnd(false, [], [], Limit, 1, holdsOneId: true);
                end.Core.OnPacket(theirs, default, 0);
                if (end.Core.IsOver != (id == 0) || judge.IsEndedBy(ours, 0) != (id == 0))
                    wrong.Add($"id {id}, {length} bytes");
            }

        await Assert.That(wrong).IsEmpty();
    }

    static (string Ours, string Theirs, string Sent) Answers(SimRandom rng)
    {
        var isServer = rng.Chance(50);
        var (end, peer) = ScriptedPeer.With(new EndSetup(isServer));
        using var judge = new JudgeEnd(isServer, [], letters, Limit, 1, holdsOneId: false);
        var sent = new List<string>();
        var now = 0L;
        var buffer = new byte[ShortPacket.Datagram];
        // The last ping gets no ack: we go on naming the highest number we have, and ngtcp2 does not.
        for (var i = 0; i <= Acks; i++)
        {
            var ping = peer.Seal([FrameType.Ping]);
            judge.Read(ping, 0, now);
            end.Core.OnPacket(ping, default, now);
            now += RoundTrip.MaxAckDelay;
            if (i < Acks && (end.Write(now) is null || judge.Write(buffer, now, out _) == 0))
                throw new InvalidOperationException("a ping got no ack");
        }
        for (var left = rng.Between(1, 6); left > 0; left--, now += Micros.Millisecond)
        {
            var packet = peer.Seal(OddFrames(rng, sent));
            if (rng.Chance(10))
                continue;
            var theirs = judge.CloseCodeFor(packet, now);
            end.Core.OnPacket(packet, default, now);
            end.Receive(now);
            var ours = end.Core.ClosedWith?.Value;
            if (ours is not null || theirs is not null)
                return ($"closes {ours:x}", $"closes {theirs:x}", string.Join(", ", sent));
        }
        now += RoundTrip.MaxAckDelay;
        return (
            $"acks {AcksIn(() => end.Write(now))}, read {end.Received.Count}",
            $"acks {AcksIn(() => judge.Write(buffer, now, out _) is > 0 and var size ? buffer[..size] : null)}, read {judge.MessagesRead}",
            string.Join(", ", sent)
        );

        string AcksIn(Func<byte[]?> write)
        {
            var reader = new ScriptedPeer(end);
            var acks = "";
            while (write() is { } packet)
                if (reader.Open(packet).Ack is { } ack)
                    acks = string.Join(" ", ack.Values);
            return acks;
        }
    }

    static byte[] OddFrames(SimRandom rng, List<string> sent)
    {
        var buffer = new byte[600];
        var writer = new FrameWriter(buffer);
        // ngtcp2 reads only the first ACK in a packet.
        var ackAt = rng.Below(10);
        for (var (i, count) = (0, rng.Between(1, 3)); i < count; i++)
            if (i == ackAt)
                PutOddAck(ref writer, rng);
            else
                PutOddFrame(ref writer, rng);
        var frames = buffer[..writer.At];
        if (rng.Chance(8))
            frames = frames[..rng.Below(frames.Length)];
        sent.Add(Convert.ToHexStringLower(frames));
        return frames;
    }

    static void PutOddFrame(ref FrameWriter writer, SimRandom rng)
    {
        switch (rng.Below(9))
        {
            case 0:
                writer.Put(rng.Chance(50) ? FrameType.Padding : FrameType.Ping);
                break;
            case 1:
                writer.Put(rng.Chance(50) ? FrameType.PathChallenge : FrameType.PathResponse);
                writer.PutFixed((long)rng.Next());
                break;
            case 2:
                writer.Put(rng.Chance(50) ? FrameType.MaxData : FrameType.DataBlocked);
                writer.Put(Any(rng));
                break;
            case 3:
                writer.Put(FrameType.MaxStreamData);
                writer.Put(StreamId(rng));
                writer.Put(Any(rng));
                break;
            case 4:
                // Past the limit ngtcp2 closes, which the standard does not ask for.
                writer.Put(FrameType.StreamDataBlocked);
                writer.Put(StreamId(rng));
                writer.Put((long)rng.Below(Limit));
                break;
            case 5 when rng.Chance(10):
                writer.Put((byte)0x0e);
                writer.Put(0L);
                writer.Put((long)rng.Between(Limit - 2, Limit));
                writer.Put(1L);
                writer.Put((byte)0);
                break;
            default:
                var at = rng.Below(100);
                var length = rng.Below(40);
                writer.Put((byte)0x0e);
                writer.Put(StreamId(rng));
                writer.Put((long)at);
                writer.Put((long)length);
                stream.AsSpan(at, length).CopyTo(writer.Take(length));
                break;
        }
    }

    static void PutOddAck(ref FrameWriter writer, SimRandom rng)
    {
        var hasEcn = rng.Chance(20);
        var more = rng.Chance(70) ? 0 : rng.Below(4);
        writer.Put(hasEcn ? FrameType.AckWithEcn : FrameType.Ack);
        writer.Put(rng.Chance(80) ? rng.Below(Acks) : Any(rng));
        writer.Put(Any(rng));
        writer.Put((long)more);
        for (var i = 0; i < 1 + (2 * more); i++)
            writer.Put(rng.Chance(80) ? 0 : Any(rng));
        for (var i = 0; i < 3 && hasEcn; i++)
            writer.Put(Any(rng));
    }

    static long StreamId(SimRandom rng) => rng.Chance(93) ? 0 : rng.Below(12);

    static long Any(SimRandom rng) =>
        rng.Below(4) switch
        {
            0 => rng.Below(4),
            1 => rng.Below(70),
            2 => rng.Below(20_000),
            _ => (long)(rng.Next() >> 2),
        };
}
