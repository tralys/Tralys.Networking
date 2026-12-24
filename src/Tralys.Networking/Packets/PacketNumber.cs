using System.Numerics;

namespace Tralys.Networking.Packets;

[FramePath]
internal static class PacketNumber
{
    public const int MaxSize = 4;

    // The first number a session may no longer use for data; what is left up to 2^28 is for closing.
    public const long Last = (1L << 28) - 65_536;

    public static int Size(long number, long largestAcknowledged)
    {
        var bits = BitOperations.Log2((ulong)(number - largestAcknowledged)) + 2;
        return Math.Min(MaxSize, (bits + 7) / 8);
    }

    public static void Write(Span<byte> target, long number)
    {
        for (var i = target.Length - 1; i >= 0; i--, number >>= 8)
            target[i] = (byte)number;
    }

    public static long Read(ReadOnlySpan<byte> truncated, long largestReceived)
    {
        var value = 0L;
        foreach (var part in truncated)
            value = (value << 8) | part;
        var window = 1L << (8 * truncated.Length);
        var expected = largestReceived + 1;
        var candidate = (expected & -window) | value;
        if (candidate <= expected - (window / 2))
            return candidate + window;
        return candidate > expected + (window / 2) && candidate >= window
            ? candidate - window
            : candidate;
    }
}
