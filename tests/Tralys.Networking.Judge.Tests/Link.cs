using Tralys.Networking.Packets;
using Tralys.Networking.Testing;

namespace Tralys.Networking.Judge.Tests;

readonly record struct Pairing(bool IsClientOurs, bool IsServerOurs);

// How long messages took from append to read, on average, and how many packets it cost.
readonly record struct Outcome(double MeanDelay, int Packets, long Took);

// One seeded link and one seeded conversation, the same whichever engines sit at the ends.
sealed class Link
{
    const long Ms = Micros.Millisecond;
    const long TimeLimit = 120 * Micros.Second;

    // ngtcp2 repeats its side of a move so rarely that a few losses in a row end the session.
    const int MostLostOnMoves = 8;

    readonly SimRandom rng;
    readonly long delay;
    readonly int jitter;
    readonly int lossPercent;
    readonly int corruptPercent;
    readonly long darkFrom;
    readonly long darkUntil;
    readonly int darkTowards;
    readonly byte[][][] messages = new byte[2][][];
    readonly long[][] appendAt = new long[2][];
    readonly IPeer[] ends = new IPeer[2];
    readonly PriorityQueue<(int To, int Path, byte[] Packet), (long At, long Order)> onTheWay =
        new();
    readonly long moveAt;
    readonly long oldPathLasts;
    long oldPathUntil = Micros.Never;
    int alive;
    long order;
    int packets;

    public Link(ulong seed, Pairing pairing, bool moves = false)
    {
        rng = new SimRandom(seed);
        delay = rng.Between(1, 150) * Ms;
        jitter = rng.Chance(50) ? 0 : rng.Between(1, 40) * (int)Ms;
        lossPercent = rng.Chance(25) ? 0 : rng.Below(moves ? MostLostOnMoves : 25);
        corruptPercent = rng.Chance(75) ? 0 : 3;
        darkFrom = moves || rng.Chance(70) ? Micros.Never : rng.Between(500, 3_000) * Ms;
        darkUntil = darkFrom + (rng.Between(100, 2_000) * Ms);
        darkTowards = rng.Below(3);
        moveAt = moves ? rng.Between(1_000, 3_000) * Ms : Micros.Never;
        oldPathLasts = rng.Chance(50) ? 0 : rng.Between(100, 3_000) * Ms;
        var limits = rng.Chance(50)
            ? new NetLimits(262_144, 65_536, 2_097_152)
            : new NetLimits(16_384, 8_192, 2_097_152);
        for (var i = 0; i < 2; i++)
            Plan(i);
        for (var i = 0; i < 2; i++)
        {
            var isServer = i == 1;
            var isOurs = isServer ? pairing.IsServerOurs : pairing.IsClientOurs;
            var ownSeed = (seed * 2) + (ulong)i;
            // Our server sends all its ids with the keys, ngtcp2 one and the rest in frames.
            var holdsOneId = !pairing.IsServerOurs;
            ends[i] = isOurs
                ? new OurEnd(isServer, messages[i], messages[1 - i], limits, ownSeed, holdsOneId)
                : new JudgeEnd(
                    isServer,
                    messages[i],
                    messages[1 - i],
                    limits.Window,
                    ownSeed,
                    holdsOneId
                );
        }
    }

    // A login's worth at once, then the small messages of play.
    void Plan(int from)
    {
        var atOnce = rng.Below(30);
        var later = rng.Between(20, 100);
        messages[from] = new byte[atOnce + later][];
        appendAt[from] = new long[atOnce + later];
        var at = 0L;
        for (var i = 0; i < messages[from].Length; i++)
        {
            messages[from][i] = new byte[rng.Below(i < atOnce ? 6_000 : 300)];
            rng.Fill(messages[from][i]);
            if (i >= atOnce)
                at += rng.Between(5, 100) * Ms;
            appendAt[from][i] = at;
        }
    }

    public Outcome Run()
    {
        var now = 0L;
        var appended = new int[2];
        var read = new int[2];
        var waited = 0L;
        while (read[0] < messages[1].Length || read[1] < messages[0].Length)
        {
            now = Math.Max(now, NextTime(now, appended));
            if (now > TimeLimit)
                throw new TimeoutException(
                    $"{read[1]} of {messages[0].Length} up, {read[0]} of {messages[1].Length} down"
                );
            if (now >= moveAt && alive == 0 && ends[0].CanMove)
            {
                alive = 1;
                oldPathUntil = now + oldPathLasts;
                ends[0].Move(alive, now);
            }
            while (onTheWay.TryPeek(out var arriving, out var due) && due.At <= now)
            {
                onTheWay.Dequeue();
                if (IsAlive(arriving.Path, now))
                    ends[arriving.To].Read(arriving.Packet, arriving.Path, now);
            }
            for (var i = 0; i < 2; i++)
            {
                for (
                    ;
                    appended[i] < messages[i].Length && appendAt[i][appended[i]] <= now;
                    appended[i]++
                )
                    ends[i].AppendNext();
                if (ends[i].Deadline(now) <= now)
                    ends[i].OnDeadline(now);
                Send(i, now);
                for (; read[i] < ends[i].MessagesRead; read[i]++)
                    waited += now - appendAt[1 - i][read[i]];
            }
        }
        foreach (var end in ends)
            end.Dispose();
        return new Outcome(
            (double)waited / (messages[0].Length + messages[1].Length) / Ms,
            packets,
            now / Ms
        );
    }

    long NextTime(long now, int[] appended)
    {
        var next = alive == 0 && now < moveAt ? moveAt : Micros.Never;
        if (onTheWay.TryPeek(out _, out var due))
            next = Math.Min(next, due.At);
        for (var i = 0; i < 2; i++)
        {
            next = Math.Min(next, ends[i].Deadline(now));
            if (appended[i] < messages[i].Length)
                next = Math.Min(next, appendAt[i][appended[i]]);
        }
        return next;
    }

    bool IsAlive(int path, long now) => path >= alive || now < oldPathUntil;

    void Send(int from, long now)
    {
        var buffer = new byte[ShortPacket.Datagram];
        while (ends[from].Write(buffer, now, out var path) is > 0 and var size)
        {
            packets++;
            var isDark = now >= darkFrom && now < darkUntil && darkTowards != from;
            if (isDark || !IsAlive(path, now) || rng.Chance(lossPercent))
                continue;
            for (var copies = rng.Chance(3) ? 2 : 1; copies > 0; copies--)
            {
                var copy = buffer[..size];
                if (rng.Chance(corruptPercent))
                    copy[rng.Below(size)] ^= (byte)(1 << rng.Below(8));
                onTheWay.Enqueue(
                    (1 - from, path, copy),
                    (now + delay + rng.Below(jitter + 1), order++)
                );
            }
        }
    }
}
