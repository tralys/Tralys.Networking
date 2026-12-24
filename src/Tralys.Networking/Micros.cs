namespace Tralys.Networking;

internal static class Micros
{
    public const long Millisecond = 1_000;
    public const long Second = 1_000_000;
    public const long Never = long.MaxValue / 4;

    public static int ToMilliseconds(TimeSpan span) =>
        span == Timeout.InfiniteTimeSpan
            ? int.MaxValue
            : (int)Math.Clamp(Math.Ceiling(span.TotalMilliseconds), 0, int.MaxValue);
}
