using System.Collections.Concurrent;
using Tralys.Networking.Packets;
using Tralys.Networking.Records;
using Tralys.Networking.Testing;
using Tralys.Networking.Tests;
using Tralys.Networking.Tests.Records;

namespace Tralys.Networking.Judge.Tests;

public class QmuxTests
{
    const int Window = 150;
    const long Granted = 1_000;

    static readonly ParallelOptions fourAtOnce = new() { MaxDegreeOfParallelism = 4 };
    static readonly byte[][] letters = [.. Enumerable.Range(0, 100).Select(i => new[] { (byte)i })];
    static readonly byte[] stream = [.. letters.SelectMany(letter => new byte[] { 1, letter[0] })];

    // Prohibited by QMux §4, or known to no standard we follow.
    static readonly long[] unknownFrames =
    [
        .. (long[])[0x01, 0x02, 0x03, 0x06, 0x07, 0x18, 0x19, 0x1a, 0x1b, 0x1e, 0x1f, 0x20],
        .. (long[])[0x40, 0x4000, 0x348C_6752_9EF8_C7BC, (1L << 62) - 1],
    ];

    static readonly long[] prohibitedParameters =
    [
        0x00,
        0x02,
        0x03,
        0x0a,
        0x0b,
        0x0c,
        0x0d,
        0x0e,
        0x0f,
        0x10,
    ];

    static readonly Lazy<(double MeanDelay, ConcurrentQueue<string> Failures)> yardstick = new(() =>
    {
        var failures = new ConcurrentQueue<string>();
        return (MeanDelay(new Pairing(false, false), failures), failures);
    });

    static double MeanDelay(Pairing pairing, ConcurrentQueue<string> failures)
    {
        var seeds = Seeds.Scaled(500);
        var delays = new double[seeds.Length];
        Parallel.For(
            0,
            seeds.Length,
            fourAtOnce,
            index =>
            {
                try
                {
                    delays[index] = new RecordLink(seeds[index], pairing).Run();
                }
                catch (Exception thrown)
                {
                    failures.Enqueue($"{pairing} seed {seeds[index]}: {thrown.Message}");
                }
            }
        );
        return delays.Average();
    }

    [Test]
    [DisplayName(
        "On TLS everything arrives once and in order before the close, as soon as between two dwnx ends: client ours $isClientOurs, server ours $isServerOurs"
    )]
    [Arguments(true, true)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task Talks(bool isClientOurs, bool isServerOurs)
    {
        var failures = new ConcurrentQueue<string>();
        var ours = MeanDelay(new Pairing(isClientOurs, isServerOurs), failures);

        await Assert.That(failures).IsEmpty();
        await Assert.That(yardstick.Value.Failures).IsEmpty();
        await Assert.That(ours).IsLessThan(yardstick.Value.MeanDelay * 1.1);
    }

    [Test]
    [DisplayName(
        "Odd and hostile records get the same ending, the same ping answers and the same messages from dwnx"
    )]
    public async Task OddRecords()
    {
        var seeds = Seeds.Scaled(20_000);
        var differences = new ConcurrentQueue<string>();
        var ended = 0;
        Parallel.ForEach(
            seeds,
            fourAtOnce,
            seed =>
            {
                var talk = new OddTalk(seed);
                var (ours, theirs) = talk.Run();
                if (ours.Contains("close", StringComparison.Ordinal))
                    Interlocked.Increment(ref ended);
                if (ours != theirs)
                    differences.Enqueue($"seed {seed}: [{talk.Sent}] ours {ours}, theirs {theirs}");
            }
        );

        await Assert.That(differences).IsEmpty();
        await Assert.That(ended).IsBetween(seeds.Length / 4, seeds.Length * 3 / 4);
    }

    // What the two are allowed to judge differently is left out: limits that do not rise, a longer frame type than needed, a parameter twice, an empty record, and streams that end.
    sealed class OddTalk(ulong seed)
    {
        readonly SimRandom rng = new(seed);
        readonly List<string> sent = [];
        readonly byte[] buffer = new byte[2_000];
        long given;
        long asked;
        long granted = Granted;
        long total = Granted;
        bool isCut;

        public string Sent => string.Join(", ", sent);

        public (string Ours, string Theirs) Run()
        {
            var isServer = rng.Chance(50);
            var end = new RecordEnd(isServer, new NetLimits(Window, 100, 60_000));
            using var judge = new QmuxEnd(isServer, [], letters, Window);
            for (var left = rng.Between(2, 7); left > 0 && !isCut; left--)
            {
                var record = Record(isFirst: sent.Count == 0);
                string? theirs = null;
                for (var at = 0; at < record.Length; )
                {
                    var next = Math.Min(record.Length, at + rng.Between(1, 60));
                    theirs ??= judge.EndingFor(record.AsSpan(at..next), 0);
                    end.Core.OnBytes(record.AsSpan(at..next), 0);
                    at = next;
                }
                end.Receive(0);
                var ours = EndingOf(end);
                if (ours is not null || theirs is not null)
                    return (ours ?? "goes on", theirs ?? "goes on");
            }
            return (
                $"answers {Answered(end.Write(0))}, read {end.Received.Count}",
                $"answers {Answered(judge.Write(0))}, read {judge.MessagesRead}"
            );
        }

        static string? EndingOf(RecordEnd end) =>
            !end.Has(ReceivedKind.Down) ? null
            : end.Core.HasSaidAll ? "was closed"
            : $"closes {end.DownWhy.Reason:x}";

        static long? Answered(byte[]? record)
        {
            Span<byte> type = stackalloc byte[Varint.MaxSize];
            type = type[..Varint.Write(type, QmuxFrameType.PingAnswer)];
            var at = record.AsSpan().IndexOf(type);
            return at >= 0 && Varint.TryRead(record.AsSpan(at + type.Length), out var number, out _)
                ? number
                : null;
        }

        byte[] Record(bool isFirst)
        {
            var writer = new FrameWriter(buffer);
            if (isFirst && !rng.Chance(2))
                PutParameters(ref writer);
            for (var left = rng.Below(4); left > 0 || writer.At == 0; left--)
                if (!TryPutFrame(ref writer))
                    break;
            var frames = buffer[..writer.At];
            isCut = rng.Chance(4);
            if (isCut)
                frames = frames[..rng.Between(1, frames.Length)];
            sent.Add(Convert.ToHexStringLower(frames));
            var size = new byte[Varint.MaxSize];
            var length = rng.Chance(1)
                ? TransportParameters.LeastRecord + rng.Between(1, 100_000)
                : frames.Length;
            return [.. size.AsSpan(0, Varint.Write(size, length)), .. frames];
        }

        void PutParameters(ref FrameWriter writer)
        {
            Span<byte> bytes = stackalloc byte[400];
            var parameters = new FrameWriter(bytes);
            Put(ref parameters, 0x04, Granted);
            Put(ref parameters, 0x05, Granted);
            Put(ref parameters, 0x06, Granted);
            Put(ref parameters, 0x08, rng.Chance(95) ? 1 : Math.Max(1, Any()));
            if (rng.Chance(40))
                PutOddParameter(ref parameters);
            writer.Put(QmuxFrameType.TransportParameters);
            writer.Put((long)parameters.At);
            bytes[..parameters.At].CopyTo(writer.Take(parameters.At));
        }

        void PutOddParameter(ref FrameWriter parameters)
        {
            switch (rng.Below(5))
            {
                case 0:
                    Put(ref parameters, rng.Chance(50) ? 0x01 : 0x07, Any());
                    break;
                case 1:
                    Put(ref parameters, 0x09, Any());
                    break;
                case 2:
                    Put(ref parameters, 0x0571_C594_29CD_0845, rng.Between(16_375, 16_390));
                    break;
                case 3:
                    // Its length disagrees with it.
                    parameters.Put(0x07L);
                    parameters.Put((long)rng.Between(0, 3));
                    parameters.Put((long)rng.Below(70));
                    break;
                default:
                    parameters.Put(
                        rng.Chance(80)
                            ? rng.Between(0x40, 0x4000)
                            : prohibitedParameters[rng.Below(prohibitedParameters.Length)]
                    );
                    var length = rng.Below(12);
                    parameters.Put((long)length);
                    rng.Fill(parameters.Take(length));
                    break;
            }
        }

        static void Put(ref FrameWriter writer, long id, long value)
        {
            writer.Put(id);
            writer.Put((long)Varint.Size(value));
            writer.Put(value);
        }

        // False once a frame runs to the end of the record, since nothing can follow it.
        bool TryPutFrame(ref FrameWriter writer)
        {
            switch (rng.Below(12))
            {
                case 0:
                    writer.Take(rng.Between(1, 5)).Clear();
                    return true;
                case 1 or 2:
                    writer.Put(QmuxFrameType.Ping);
                    writer.Put(rng.Chance(95) ? asked += rng.Between(1, 100) : rng.Below(50));
                    return true;
                case 3:
                    writer.Put(FrameType.MaxData);
                    writer.Put(total += rng.Between(1, 100_000));
                    return true;
                case 4:
                    writer.Put(FrameType.DataBlocked);
                    writer.Put(Any());
                    return true;
                case 5:
                    PutStreamLimit(ref writer);
                    return true;
                case 6 when rng.Chance(25):
                    PutRare(ref writer);
                    return true;
                default:
                    return TryPutStream(ref writer);
            }
        }

        void PutStreamLimit(ref FrameWriter writer)
        {
            var id = StreamId();
            var isLimit = rng.Chance(50);
            writer.Put(isLimit ? FrameType.MaxStreamData : FrameType.StreamDataBlocked);
            writer.Put(id);
            writer.Put(
                id != 0 ? Any()
                : isLimit ? granted += rng.Between(1, 100_000)
                : given
            );
        }

        void PutRare(ref FrameWriter writer)
        {
            switch (rng.Below(4))
            {
                case 0:
                    writer.Put(unknownFrames[rng.Below(unknownFrames.Length)]);
                    break;
                case 1:
                    writer.Put(QmuxFrameType.PingAnswer);
                    writer.Put(Any());
                    break;
                case 2:
                    PutParameters(ref writer);
                    break;
                default:
                    var isTransport = rng.Chance(50);
                    writer.Put(isTransport ? FrameType.CloseTransport : FrameType.CloseApplication);
                    writer.Put(Any());
                    if (isTransport)
                        writer.Put(Any());
                    var length = rng.Below(20);
                    writer.Put((long)length);
                    rng.Fill(writer.Take(length));
                    break;
            }
        }

        bool TryPutStream(ref FrameWriter writer)
        {
            var id = StreamId();
            var offset = rng.Chance(97) ? given : rng.Below(200);
            var length = Math.Min(rng.Below(40), stream.Length - (int)offset);
            var hasOffset = offset != 0 || rng.Chance(50);
            var hasLength = rng.Chance(80);
            writer.Put(
                (long)FrameType.Stream
                    | (hasOffset ? FrameType.StreamHasOffset : 0L)
                    | (hasLength ? FrameType.StreamHasLength : 0L)
            );
            writer.Put(id);
            if (hasOffset)
                writer.Put(offset);
            if (hasLength)
                writer.Put((long)length);
            stream.AsSpan((int)offset, length).CopyTo(writer.Take(length));
            if (id == 0 && offset == given)
                given += length;
            return hasLength;
        }

        long StreamId() => rng.Chance(97) ? 0 : rng.Below(12);

        long Any() =>
            rng.Below(4) switch
            {
                0 => rng.Below(4),
                1 => rng.Below(70),
                2 => rng.Below(20_000),
                _ => (long)(rng.Next() >> 2),
            };
    }
}
