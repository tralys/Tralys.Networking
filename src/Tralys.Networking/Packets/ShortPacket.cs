using System.Buffers.Binary;

namespace Tralys.Networking.Packets;

// The parts every packet shares: flags, the id of a packet to a server, the number, and the seal around it all.
[FramePath]
internal readonly struct ShortPacket(ulong? destination, long number, int numberSize)
{
    public const int IdSize = 8;
    public const int Datagram = 1200;
    public const int LargestReceived = 2_048;

    const int IdAt = 1;

    public static int NumberAt(bool hasId) => IdAt + (hasId ? IdSize : 0);

    // Of a packet to a server. False when it is too short to hold one.
    public static bool TryReadId(ReadOnlySpan<byte> packet, out ulong id)
    {
        id = 0;
        return packet.Length > IdAt
            && BinaryPrimitives.TryReadUInt64BigEndian(packet[IdAt..], out id);
    }

    public FrameWriter Begin(Span<byte> target, int size = Datagram)
    {
        var writer = new FrameWriter(target[..(size - PacketKey.TagSize)]);
        writer.Put((byte)(HeaderFlags.Short | (numberSize - 1)));
        if (destination is { } id)
            writer.PutFixed((long)id);
        PacketNumber.Write(writer.Take(numberSize), number);
        return writer;
    }

    public int Seal(Span<byte> target, ref FrameWriter writer, PacketSealer sealer)
    {
        var numberAt = NumberAt(destination is not null);
        while (writer.At < numberAt + PacketNumber.MaxSize)
            writer.Put(FrameType.Padding);
        var size = writer.At + PacketKey.TagSize;
        sealer.Seal(target[..size], numberAt, numberSize, number);
        return size;
    }

    public int WriteClose(Span<byte> target, PacketSealer sealer, CloseCode reason)
    {
        var writer = Begin(target);
        writer.PutClose(reason);
        return Seal(target, ref writer, sealer);
    }
}
