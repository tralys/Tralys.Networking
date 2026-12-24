using System.Buffers.Binary;

namespace Tralys.Networking;

internal delegate void EntropySource(Span<byte> destination);

internal static class EntropySourceExtensions
{
    // From half to one and a half of a pause, so that clients cut off together do not all come back together.
    public static TimeSpan Spread(this EntropySource entropy, TimeSpan pause)
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        entropy(bytes);
        var part = BinaryPrimitives.ReadUInt32LittleEndian(bytes) / (double)(1L << 32);
        return pause * (0.5 + part);
    }
}
