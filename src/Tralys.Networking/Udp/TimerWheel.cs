namespace Tralys.Networking.Udp;

// Who has to be looked at when, to the millisecond. Adding, moving and taking one costs the same however many there are.
[FramePath]
internal sealed class TimerWheel<T>
    where T : class
{
    const int Slots = 2_048;

    readonly Timer?[] heads = new Timer?[Slots];
    long at;

    public TimerWheel(long now) => at = now / Micros.Millisecond;

    public sealed class Timer(T owner)
    {
        public T Owner { get; } = owner;
        public long DueAt { get; internal set; } = Micros.Never;
        internal Timer? Next;
        internal Timer? Previous;
        internal int Slot = -1;
    }

    // Never early. What lies further off than one turn of the wheel is passed over until its turn has come.
    public void Set(Timer timer, long dueAt)
    {
        timer.DueAt = dueAt;
        var slot =
            dueAt >= Micros.Never
                ? -1
                : (int)(
                    Math.Clamp(
                        (dueAt + Micros.Millisecond - 1) / Micros.Millisecond,
                        at + 1,
                        at + Slots - 1
                    ) % Slots
                );
        if (slot == timer.Slot)
            return;
        Unlink(timer);
        if (slot < 0)
            return;
        timer.Slot = slot;
        timer.Next = heads[slot];
        if (heads[slot] is { } head)
            head.Previous = timer;
        heads[slot] = timer;
    }

    // One whose time has come, or null.
    public T? TakeDue(long now)
    {
        for (var today = now / Micros.Millisecond; ; at++)
        {
            while (heads[at % Slots] is { } timer)
            {
                Unlink(timer);
                if (timer.DueAt <= now)
                    return timer.Owner;
                Set(timer, timer.DueAt);
            }
            if (at >= today)
                return null;
        }
    }

    // When somebody may be due, never too late but perhaps a turn of the wheel too early.
    public long NextAt()
    {
        for (var tick = at; tick < at + Slots; tick++)
            if (heads[tick % Slots] is not null)
                return tick * Micros.Millisecond;
        return Micros.Never;
    }

    void Unlink(Timer timer)
    {
        if (timer.Slot < 0)
            return;
        if (timer.Previous is { } previous)
            previous.Next = timer.Next;
        else
            heads[timer.Slot] = timer.Next;
        if (timer.Next is { } next)
            next.Previous = timer.Previous;
        timer.Next = timer.Previous = null;
        timer.Slot = -1;
    }
}
