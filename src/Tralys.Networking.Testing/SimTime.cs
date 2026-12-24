namespace Tralys.Networking.Testing;

/// <summary>A clock that starts on 1 January 2030, moves only when told to, and sets off its timers as it passes them, on the thread that moves it. One thread at a time uses it.</summary>
public sealed class SimTime : TimeProvider
{
    static readonly DateTimeOffset began = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    readonly PriorityQueue<Action, (long At, long Order)> timers = new();
    long now;
    long order;

    /// <inheritdoc/>
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <inheritdoc/>
    public override long GetTimestamp() => now;

    /// <inheritdoc/>
    public override DateTimeOffset GetUtcNow() => began.AddTicks(now);

    internal TimeSpan StoodStill { get; private set; }

    /// <summary>Moves the clock on as if every process had stood still meanwhile, as one does in a debugger or on a laptop that sleeps. Servers and clients do not take that for silence.</summary>
    /// <param name="time">By how much.</param>
    public void Pause(TimeSpan time)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(time, TimeSpan.Zero);
        StoodStill += time;
        Advance(time);
    }

    /// <summary>Moves the clock on. However far it goes, that is time everybody had.</summary>
    /// <param name="time">By how much.</param>
    public void Advance(TimeSpan time)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(time, TimeSpan.Zero);
        var end = now + time.Ticks;
        while (timers.TryPeek(out var goOff, out var due) && due.At <= end)
        {
            timers.Dequeue();
            now = Math.Max(now, due.At);
            goOff();
        }
        // What goes off may have moved it further already.
        now = Math.Max(now, end);
    }

    /// <inheritdoc/>
    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period
    )
    {
        var timer = new SimTimer(
            () => now,
            (at, goOff) => timers.Enqueue(goOff, (at, order++)),
            callback,
            state
        );
        timer.Change(dueTime, period);
        return timer;
    }
}
