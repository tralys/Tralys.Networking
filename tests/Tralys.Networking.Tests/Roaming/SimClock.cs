namespace Tralys.Networking.Tests.Roaming;

sealed class SimClock
{
    readonly PriorityQueue<Action, (long At, long Order)> queue = new();
    long order;

    public long Now { get; private set; }

    public void At(long when, Action action) =>
        queue.Enqueue(action, (Math.Max(when, Now), order++));

    public void After(long delay, Action action) => At(Now + delay, action);

    public void RunUntil(long end, Func<bool>? isDone = null)
    {
        while (queue.TryPeek(out _, out var next) && next.At <= end)
        {
            if (isDone?.Invoke() == true)
                return;
            var action = queue.Dequeue();
            Now = next.At;
            action();
        }
        Now = Math.Max(Now, end);
    }

    public sealed class Alarm(SimClock clock, Action ring)
    {
        long at = Micros.Never;

        public void Set(long when)
        {
            if (when >= Micros.Never || when == at)
                return;
            at = when;
            clock.At(when, () => Ring(when));
        }

        void Ring(long when)
        {
            if (when != at)
                return;
            at = Micros.Never;
            ring();
        }
    }
}
