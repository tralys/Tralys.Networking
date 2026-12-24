using Tralys.Networking.Testing;
using Tralys.Networking.Tests.Roaming;

namespace Tralys.Networking.Tests.Records;

// One way through a TLS link: so many bytes a second, a buffer that takes writes at once, and a time when it stands still.
sealed class Pipe
{
    public long Delay { get; set; } = 25 * Micros.Millisecond;
    public long BytesPerSecond { get; set; } = 10_000_000;
    public long Buffer { get; init; } = 65_536;
    public long StuckFrom { get; set; } = Micros.Never;
    public long FreeAt { get; set; }
    public bool HasEnded { get; set; }
}

sealed class RecordWorld
{
    readonly SimRandom rng;
    readonly Pipe[] pipes;
    readonly SimClock.Alarm[] alarms;
    readonly long[] lastArrival = new long[2];
    readonly bool[] isWriting = new bool[2];

    public RecordWorld(ulong seed, Pipe up, Pipe down, RecordEnd client, RecordEnd server)
    {
        rng = new SimRandom(seed);
        pipes = [up, down];
        Ends = [client, server];
        alarms = [new(Clock, () => Wake(0)), new(Clock, () => Wake(1))];
        Clock.At(0, () => Serve(0));
        Clock.At(0, () => Serve(1));
    }

    public SimClock Clock { get; } = new();
    public RecordEnd[] Ends { get; }

    public void Serve(int at)
    {
        var (end, now) = (Ends[at], Clock.Now);
        while (true)
        {
            end.Receive(now);
            while (end.Write(now) is { } record)
                Carry(at, record);
            if (end.Core.HasSaidAll && !pipes[at].HasEnded)
            {
                pipes[at].HasEnded = true;
                Arrive(at, now, () => Ends[1 - at].Core.OnPeerEnded(Clock.Now));
            }
            end.Receive(now);
            var next = end.Core.Deadline(now);
            if (next > now || end.Core.IsEnding)
            {
                if (next > now)
                    alarms[at].Set(next);
                return;
            }
            end.Core.OnDeadline(now);
        }
    }

    void Wake(int at)
    {
        Ends[at].Core.OnDeadline(Clock.Now);
        Serve(at);
    }

    // The write is done once the buffer has taken it, which says nothing of whether it arrived.
    void Carry(int from, byte[] record)
    {
        var (pipe, now) = (pipes[from], Clock.Now);
        if (isWriting[from])
            throw new InvalidOperationException("a second write began before the first was done");
        isWriting[from] = true;
        if (now >= pipe.StuckFrom)
            return;
        var leaves = Math.Max(pipe.FreeAt, now);
        for (var at = 0; at < record.Length; )
        {
            var piece = record[at..Math.Min(record.Length, at + rng.Between(1, 3_000))];
            at += piece.Length;
            leaves += piece.Length * Micros.Second / pipe.BytesPerSecond;
            var arrives = leaves;
            Arrive(
                from,
                arrives,
                () =>
                {
                    if (arrives < pipe.StuckFrom)
                        Ends[1 - from].Core.OnBytes(piece, Clock.Now);
                }
            );
        }
        pipe.FreeAt = leaves;
        var takenAt = leaves - (pipe.Buffer * Micros.Second / pipe.BytesPerSecond);
        Clock.At(
            Math.Max(now, takenAt),
            () =>
            {
                isWriting[from] = false;
                Ends[from].Core.OnWritten();
                Serve(from);
            }
        );
    }

    void Arrive(int from, long leaves, Action action)
    {
        lastArrival[from] = Math.Max(lastArrival[from], leaves + pipes[from].Delay);
        Clock.At(
            lastArrival[from],
            () =>
            {
                action();
                Serve(1 - from);
            }
        );
    }
}
