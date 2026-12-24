namespace Tralys.Networking.Tests.Endpoints;

// A clock that moves when the test says so.
sealed class Hands : TimeProvider
{
    long at = TimeSpan.TicksPerDay;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => at;

    public void Pass(double seconds) => at += (long)(seconds * TimeSpan.TicksPerSecond);
}
