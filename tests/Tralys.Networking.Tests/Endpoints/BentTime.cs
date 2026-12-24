namespace Tralys.Networking.Tests.Endpoints;

sealed class BentTime(Func<TimeSpan, TimeSpan>? bend = null) : TimeProvider
{
    long passed;

    public static BentTime Without(TimeSpan wait) =>
        new(asked => asked == wait ? TimeSpan.Zero : asked);

    public void Pass(int seconds) => Interlocked.Add(ref passed, seconds * TimestampFrequency);

    public override long GetTimestamp() => base.GetTimestamp() + Interlocked.Read(ref passed);

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period
    ) => base.CreateTimer(callback, state, bend?.Invoke(dueTime) ?? dueTime, period);
}
