using System.Net.Sockets;

namespace Tralys.Networking.Endpoints;

internal enum Counted
{
    Refused,
    TurnedAway,
    TimedOut,
    UnknownIds,
    Forged,
    Overflowed,
    Faults,
    AcceptErrors,
    SendErrors,
}

// What strangers and bad luck do. Counted always, told at most once a minute each.
internal sealed class Counters(Action<string>? log, TimeProvider time)
{
    static readonly TimeSpan between = TimeSpan.FromMinutes(1);
    static readonly Counted[] kinds = Enum.GetValues<Counted>();

    readonly long[] counts = new long[kinds.Length];
    readonly long[] told = new long[kinds.Length];
    readonly int[] errors = new int[kinds.Length];
    readonly long started = time.GetTimestamp();
    long tellAt;

    public long this[Counted what] => Interlocked.Read(ref counts[(int)what]);

    public void Add(Counted what, long count = 1)
    {
        if (count > 0)
            Interlocked.Add(ref counts[(int)what], count);
    }

    public void Add(Counted what, SocketError error)
    {
        Volatile.Write(ref errors[(int)what], (int)error);
        Add(what);
    }

    // Any thread, as often as it likes.
    public void Tell()
    {
        if (log is null)
            return;
        var due = Interlocked.Read(ref tellAt);
        var now = time.GetElapsedTime(started).Ticks;
        if (now < due || Interlocked.CompareExchange(ref tellAt, now + between.Ticks, due) != due)
            return;
        foreach (var what in kinds)
        {
            var count = this[what];
            var before = Interlocked.Exchange(ref told[(int)what], count);
            var error = (SocketError)Volatile.Read(ref errors[(int)what]);
            var last = error == SocketError.Success ? "" : $", the last for {error}";
            if (count > before)
                log($"{what}: {count - before} since last told, {count} in all{last}");
        }
    }
}
