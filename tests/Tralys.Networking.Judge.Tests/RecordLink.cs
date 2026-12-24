using Tralys.Networking.Testing;

namespace Tralys.Networking.Judge.Tests;

// One seeded link that keeps every byte in order, and one seeded conversation that one end closes.
sealed class RecordLink
{
    const long Ms = Micros.Millisecond;
    const long TimeLimit = 120 * Micros.Second;

    readonly SimRandom rng;
    readonly byte[][][] messages = new byte[2][][];
    readonly long[][] appendAt = new long[2][];
    readonly IRecordPeer[] ends = new IRecordPeer[2];
    readonly Way[] ways = new Way[2];
    readonly int closer;

    sealed class Way(long delay, long bytesPerSecond, long buffer)
    {
        readonly Queue<(long At, byte[] Bytes)> onTheWay = new();
        long freeAt;

        long TakesAgainAt => freeAt - (buffer * Micros.Second / bytesPerSecond);

        public bool IsFull(long now) => TakesAgainAt > now;

        public long NextTime(long now) =>
            Math.Min(
                IsFull(now) ? TakesAgainAt : Micros.Never,
                onTheWay.TryPeek(out var next) ? next.At : Micros.Never
            );

        public void Carry(byte[] record, SimRandom rng, long now)
        {
            freeAt = Math.Max(freeAt, now);
            for (var at = 0; at < record.Length; )
            {
                var piece = record[at..Math.Min(record.Length, at + rng.Between(1, 3_000))];
                at += piece.Length;
                freeAt += piece.Length * Micros.Second / bytesPerSecond;
                onTheWay.Enqueue((freeAt + delay, piece));
            }
        }

        public bool TryArrive(long now, out byte[] bytes)
        {
            bytes = [];
            if (!onTheWay.TryPeek(out var next) || next.At > now)
                return false;
            bytes = onTheWay.Dequeue().Bytes;
            return true;
        }
    }

    public RecordLink(ulong seed, Pairing pairing)
    {
        rng = new SimRandom(seed);
        var limits = rng.Chance(50)
            ? new NetLimits(262_144, 20_000, 2_097_152)
            : new NetLimits(8_192, 4_000, 2_097_152);
        for (var i = 0; i < 2; i++)
        {
            ways[i] = new Way(
                rng.Between(1, 150) * Ms,
                rng.Between(100_000, 5_000_000),
                rng.Between(4_096, 65_536)
            );
            Plan(i, limits.LargestMessage);
        }
        for (var i = 0; i < 2; i++)
            ends[i] =
                (i == 0 ? pairing.IsClientOurs : pairing.IsServerOurs)
                    ? new OurRecordEnd(i == 1, messages[i], messages[1 - i], limits)
                    : new QmuxEnd(i == 1, messages[i], messages[1 - i], limits.Window);
        closer = rng.Below(2);
    }

    // A login's worth at once, then the small messages of play. A dwnx server waits for the client's first.
    void Plan(int from, int largest)
    {
        var atOnce = rng.Between(1, 20);
        var later = rng.Between(20, 100);
        messages[from] = new byte[atOnce + later][];
        appendAt[from] = new long[atOnce + later];
        var at = 0L;
        for (var i = 0; i < messages[from].Length; i++)
        {
            messages[from][i] = new byte[rng.Below(i < atOnce ? largest : 300)];
            rng.Fill(messages[from][i]);
            if (i >= atOnce)
                at += rng.Between(5, 100) * Ms;
            appendAt[from][i] = at;
        }
    }

    long NextTime(long now, int[] appended)
    {
        var next = Math.Min(ways[0].NextTime(now), ways[1].NextTime(now));
        for (var i = 0; i < 2; i++)
        {
            next = Math.Min(next, ends[i].Deadline(now));
            if (appended[i] < messages[i].Length)
                next = Math.Min(next, appendAt[i][appended[i]]);
        }
        return Math.Max(now + 1, next);
    }

    // How long messages took from append to read, on average.
    public double Run()
    {
        var appended = new int[2];
        var read = new int[2];
        var waited = 0L;
        var isClosed = false;
        for (var now = 0L; !ends[1 - closer].HasHeardClose; now = NextTime(now, appended))
        {
            if (now > TimeLimit)
                throw new TimeoutException(
                    $"{read[1]} of {messages[0].Length} up, {read[0]} of {messages[1].Length} down"
                );
            for (var i = 0; i < 2; i++)
            {
                for (
                    ;
                    appended[i] < messages[i].Length && appendAt[i][appended[i]] <= now;
                    appended[i]++
                )
                    ends[i].AppendNext();
                while (ways[1 - i].TryArrive(now, out var bytes))
                    ends[i].Read(bytes, now);
                if (ends[i].Deadline(now) <= now)
                    ends[i].OnDeadline(now);
                for (; read[i] < ends[i].MessagesRead; read[i]++)
                    waited += now - appendAt[1 - i][read[i]];
                if (
                    i == closer
                    && !isClosed
                    && appended[i] == messages[i].Length
                    && read[i] == messages[1 - i].Length
                )
                {
                    isClosed = true;
                    ends[i].Close();
                }
                while (!ways[i].IsFull(now))
                {
                    ends[i].OnWritten();
                    if (ends[i].Write(now) is not { } record)
                        break;
                    ways[i].Carry(record, rng, now);
                }
            }
        }
        if (read[1 - closer] != messages[closer].Length)
            throw new InvalidOperationException("the close overtook a message");
        foreach (var end in ends)
            end.Dispose();
        return (double)waited / (messages[0].Length + messages[1].Length) / Ms;
    }
}
