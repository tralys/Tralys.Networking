using System.Buffers.Binary;

namespace Tralys.Networking.Spikes.Engine;

static class Wire
{
    public static int Size(long value) =>
        value < 1 << 6 ? 1
        : value < 1 << 14 ? 2
        : value < 1 << 30 ? 4
        : 8;

    public static int Put(Span<byte> target, int at, long value)
    {
        switch (Size(value))
        {
            case 1:
                target[at] = (byte)value;
                return at + 1;
            case 2:
                PutShort(target, at, (int)value);
                return at + 2;
            case 4:
                BinaryPrimitives.WriteUInt32BigEndian(target[at..], (uint)value | 0x8000_0000);
                return at + 4;
            default:
                BinaryPrimitives.WriteUInt64BigEndian(
                    target[at..],
                    (ulong)value | 0xC000_0000_0000_0000
                );
                return at + 8;
        }
    }

    public static void PutShort(Span<byte> target, int at, int value) =>
        BinaryPrimitives.WriteUInt16BigEndian(target[at..], (ushort)(value | 0x4000));

    public static long Get(ReadOnlySpan<byte> source, ref int at)
    {
        var first = source[at];
        switch (first >> 6)
        {
            case 0:
                at++;
                return first;
            case 1:
                at += 2;
                return BinaryPrimitives.ReadUInt16BigEndian(source[(at - 2)..]) & 0x3FFF;
            case 2:
                at += 4;
                return BinaryPrimitives.ReadUInt32BigEndian(source[(at - 4)..]) & 0x3FFF_FFFF;
            default:
                at += 8;
                return (long)(
                    BinaryPrimitives.ReadUInt64BigEndian(source[(at - 8)..]) & 0x3FFF_FFFF_FFFF_FFFF
                );
        }
    }
}
