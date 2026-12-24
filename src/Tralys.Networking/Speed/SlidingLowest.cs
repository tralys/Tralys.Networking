namespace Tralys.Networking.Speed;

// The lowest value of the last few stretches of time, each `stretch` long when it begins.
[FramePath]
internal struct SlidingLowest(int stretches)
{
    readonly long[] lowest = new long[stretches];
    int current;
    long beganAt;

    public long Value { get; private set; } = Micros.Never;

    public void Reset(long now)
    {
        Array.Fill(lowest, Micros.Never);
        Value = Micros.Never;
        beganAt = now;
    }

    public void Add(long value, long stretch, long now)
    {
        if (now - beganAt < stretch)
        {
            lowest[current] = Math.Min(lowest[current], value);
            Value = Math.Min(Value, value);
            return;
        }
        current = (current + 1) % lowest.Length;
        lowest[current] = value;
        beganAt = now;
        Value = Micros.Never;
        foreach (var one in lowest)
            Value = Math.Min(Value, one);
    }
}
