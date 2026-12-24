namespace Tralys.Networking.Testing;

sealed class SimTimer(
    Func<long> now,
    Action<long, Action> at,
    TimerCallback callback,
    object? state
) : ITimer
{
    long dueAt = -1;
    TimeSpan period;
    bool isDisposed;

    public bool Change(TimeSpan dueTime, TimeSpan period)
    {
        if (isDisposed)
            return false;
        this.period = period;
        dueAt = -1;
        if (dueTime < TimeSpan.Zero)
            return true;
        var due = dueAt = now() + dueTime.Ticks;
        at(due, () => GoOff(due));
        return true;
    }

    void GoOff(long due)
    {
        if (due != dueAt)
            return;
        dueAt = -1;
        if (period > TimeSpan.Zero)
            Change(period, period);
        callback(state);
    }

    public void Dispose() => (isDisposed, dueAt) = (true, -1);

    public ValueTask DisposeAsync()
    {
        Dispose();
        return default;
    }
}
