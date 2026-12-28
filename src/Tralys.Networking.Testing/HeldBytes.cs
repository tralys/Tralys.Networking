using System.Runtime.ExceptionServices;

namespace Tralys.Networking.Testing;

// One way over a link: everything arrives, in order, and late.
sealed class HeldBytes(BadLine line, SimLine way)
{
    readonly Queue<byte[]> arrived = new();
    int taken;
    long lastArrival;
    bool hasEnded;
    Exception? endedBy;
    TaskCompletionSource? reader;

    // Over once there is room for more, long before the bytes arrive, or a far link would take one write a round trip.
    public async ValueTask PutAsync(ReadOnlyMemory<byte> bytes)
    {
        using (line.Take())
        {
            for (var left = bytes; !left.IsEmpty; )
            {
                var segment = left[..Math.Min(left.Length, SimNetwork.FullSegment)].ToArray();
                left = left[segment.Length..];
                Pass(segment.Length, () => arrived.Enqueue(segment));
            }
        }
        while (UntilRoom() is { } room)
            await room.ConfigureAwait(false);
    }

    Task? UntilRoom()
    {
        using var turn = line.Take();
        if (way.HasRoom(0))
            return null;
        var waiting = new TaskCompletionSource();
        way.AwaitRoom(() => line.Wake(waiting));
        return waiting.Task;
    }

    public void End(Exception? failure = null)
    {
        using var turn = line.Take();
        Pass(0, () => (hasEnded, endedBy) = (true, failure));
    }

    void Pass(int bytes, Action arrive) =>
        way.Enter(
            bytes,
            through =>
            {
                lastArrival = Math.Max(lastArrival, through + line.DrawDelay());
                line.At(
                    lastArrival,
                    () =>
                    {
                        arrive();
                        if (reader is not null)
                            line.Wake(reader);
                        reader = null;
                    }
                );
            }
        );

    // 0 once the other side has ended.
    public async ValueTask<int> TakeAsync(Memory<byte> target)
    {
        while (true)
        {
            Task arrival;
            using (line.Take())
            {
                // Asked once: whoever sets the path is not inside.
                var isUp = line.Path.IsUp;
                if (isUp && TryTake(target.Span, out var length))
                    return length;
                reader = new TaskCompletionSource();
                if (!isUp)
                    line.WakeOnceUp(reader);
                arrival = reader.Task;
            }
            await arrival.ConfigureAwait(false);
        }
    }

    bool TryTake(Span<byte> target, out int length)
    {
        length = 0;
        while (length < target.Length && arrived.TryPeek(out var first))
        {
            var part = first.AsSpan(taken);
            part = part[..Math.Min(part.Length, target.Length - length)];
            part.CopyTo(target[length..]);
            length += part.Length;
            taken += part.Length;
            if (taken < first.Length)
                break;
            arrived.Dequeue();
            taken = 0;
        }
        if (length == 0 && endedBy is not null)
            ExceptionDispatchInfo.Throw(endedBy);
        return length > 0 || hasEnded;
    }
}
