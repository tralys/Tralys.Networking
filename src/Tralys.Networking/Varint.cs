using System.Buffers.Binary;

namespace Tralys.Networking;

[FramePath]
internal static class Varint
{
    public const int MaxSize = 8;
    public const int TwoBytes = 2;

    public static int Size(long value) =>
        value < 1L << 6 ? 1
        : value < 1L << 14 ? 2
        : value < 1L << 30 ? 4
        : 8;

    public static int SizeFromFirst(byte first) => 1 << (first >> 6);

    public static int Write(Span<byte> target, long value)
    {
        var size = Size(value);
        switch (size)
        {
            case 1:
                target[0] = (byte)value;
                break;
            case TwoBytes:
                WriteTwoBytes(target, (int)value);
                break;
            case 4:
                BinaryPrimitives.WriteUInt32BigEndian(target, (uint)value | 0x8000_0000);
                break;
            default:
                BinaryPrimitives.WriteUInt64BigEndian(target, (ulong)value | 0xC000_0000_0000_0000);
                break;
        }
        return size;
    }

    public static void WriteTwoBytes(Span<byte> target, int value) =>
        BinaryPrimitives.WriteUInt16BigEndian(target, (ushort)(value | 0x4000));

    public static bool TryRead(ReadOnlySpan<byte> source, out long value, out int size)
    {
        value = 0;
        size = source.Length == 0 ? 1 : SizeFromFirst(source[0]);
        if (source.Length < size)
            return false;
        value = size switch
        {
            1 => source[0],
            2 => BinaryPrimitives.ReadUInt16BigEndian(source) & 0x3FFF,
            4 => BinaryPrimitives.ReadUInt32BigEndian(source) & 0x3FFF_FFFF,
            _ => (long)(BinaryPrimitives.ReadUInt64BigEndian(source) & 0x3FFF_FFFF_FFFF_FFFF),
        };
        return true;
    }
}
