namespace Tralys.Networking.Packets;

[FramePath]
internal sealed class PacketSealer(PacketKey key, long firstNumber) : IDisposable
{
    long next = firstNumber;

    // `packet` ends with room for the tag, and its number is written at `numberAt`.
    public void Seal(Span<byte> packet, int numberAt, int numberSize, long number)
    {
        if (number < next)
            throw new InvalidOperationException($"packet number {number} was already used");
        next = number + 1;
        var body = packet[(numberAt + numberSize)..^PacketKey.TagSize];
        key.Encrypt(
            number,
            packet[..(numberAt + numberSize)],
            body,
            body,
            packet[^PacketKey.TagSize..]
        );
        Span<byte> mask = stackalloc byte[PacketKey.SampleSize];
        key.Mask(packet.Slice(numberAt + PacketNumber.MaxSize, PacketKey.SampleSize), mask);
        packet[0] ^= (byte)(mask[0] & HeaderFlags.Protected);
        for (var i = 0; i < numberSize; i++)
            packet[numberAt + i] ^= mask[i + 1];
    }

    public void Dispose() => key.Dispose();
}

internal static class HeaderFlags
{
    public const byte Form = 0xC0;
    public const byte Short = 0x40;
    public const byte Protected = 0x1F;
    public const byte Reserved = 0x18;
    public const byte KeyPhase = 0x04;
    public const byte NumberSize = 0x03;
}
