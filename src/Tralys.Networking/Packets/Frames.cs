using System.Buffers.Binary;

namespace Tralys.Networking.Packets;

internal static class FrameType
{
    public const byte Padding = 0x00;
    public const byte Ping = 0x01;
    public const byte Ack = 0x02;
    public const byte AckWithEcn = 0x03;
    public const byte Stream = 0x08;
    public const byte StreamFin = 0x01;
    public const byte StreamHasLength = 0x02;
    public const byte StreamHasOffset = 0x04;
    public const byte MaxData = 0x10;
    public const byte MaxStreamData = 0x11;
    public const byte DataBlocked = 0x14;
    public const byte StreamDataBlocked = 0x15;
    public const byte NewConnectionId = 0x18;
    public const byte RetireConnectionId = 0x19;
    public const byte PathChallenge = 0x1A;
    public const byte PathResponse = 0x1B;
    public const byte CloseTransport = 0x1C;
    public const byte CloseApplication = 0x1D;
    public const byte HandshakeDone = 0x1E;
}

[FramePath]
internal ref struct FrameReader(ReadOnlySpan<byte> payload)
{
    const long LargestOffset = (1L << 62) - 1;

    ReadOnlySpan<byte> rest = payload;

    public readonly int Left => rest.Length;

    public bool TryRead(out long value)
    {
        if (!Varint.TryRead(rest, out value, out var size))
            return false;
        rest = rest[size..];
        return true;
    }

    public void SkipPadding()
    {
        var next = rest.IndexOfAnyExcept(FrameType.Padding);
        rest = next < 0 ? [] : rest[next..];
    }

    public bool TryReadFixed(out long value)
    {
        value = 0;
        if (!TryRead(sizeof(long), out var bytes))
            return false;
        value = BinaryPrimitives.ReadInt64BigEndian(bytes);
        return true;
    }

    public bool TryReadStream(
        long type,
        out long stream,
        out long offset,
        out ReadOnlySpan<byte> data
    )
    {
        offset = 0;
        data = default;
        if (
            !TryRead(out stream)
            || ((type & FrameType.StreamHasOffset) != 0 && !TryRead(out offset))
        )
            return false;
        long length = rest.Length;
        return ((type & FrameType.StreamHasLength) == 0 || TryRead(out length))
            && TryRead(length, out data)
            && offset + length <= LargestOffset;
    }

    public bool TryReadClose(bool isTransport, out CloseCode said)
    {
        said = default;
        if (
            !TryRead(out var code)
            || (isTransport && !TryRead(out _))
            || !TryRead(out var length)
            || !TryRead(length, out _)
        )
            return false;
        said = new CloseCode(code, isTransport);
        return true;
    }

    public bool TryRead(long length, out ReadOnlySpan<byte> bytes)
    {
        bytes = default;
        if (length > rest.Length)
            return false;
        bytes = rest[..(int)length];
        rest = rest[(int)length..];
        return true;
    }
}

[FramePath]
internal ref struct FrameWriter(Span<byte> target)
{
    readonly Span<byte> target = target;

    public int At { get; private set; }

    public readonly int Room => target.Length - At;

    public void Put(byte value) => target[At++] = value;

    public void Put(long value) => At += Varint.Write(target[At..], value);

    public void PutFixed(long value) =>
        BinaryPrimitives.WriteInt64BigEndian(Take(sizeof(long)), value);

    public void PutClose(CloseCode reason)
    {
        Put(reason.IsTransport ? FrameType.CloseTransport : FrameType.CloseApplication);
        Put(reason.Value);
        if (reason.IsTransport)
            Put((byte)0);
        Put((byte)0);
    }

    public Span<byte> Take(int length)
    {
        var part = target.Slice(At, length);
        At += length;
        return part;
    }
}

// The ranges of one ACK frame, newest first. A copy starts over, so they can be checked before any is used.
[FramePath]
internal ref struct AckRanges(FrameReader reader, long largest, long more, long first)
{
    FrameReader reader = reader;
    long more = more;
    long high = largest;
    long length = first;

    public static bool TryRead(ref FrameReader reader, out AckRanges ranges, out long delay)
    {
        ranges = default;
        if (
            !reader.TryRead(out var largest)
            || !reader.TryRead(out delay)
            || !reader.TryRead(out var more)
            || !reader.TryRead(out var first)
        )
        {
            delay = 0;
            return false;
        }
        ranges = new AckRanges(reader, largest, more, first);
        var check = ranges;
        while (check.TryNext(out var range))
            if (range.Start < 0)
                return false;
        return reader.TryRead(reader.Left - check.reader.Left, out _);
    }

    public readonly long Largest => high;

    public readonly long Count => more + 1;

    public bool TryNext(out Interval range)
    {
        range = new Interval(high - length, high + 1);
        if (more < 0)
            return false;
        if (more-- == 0)
            return true;
        if (!reader.TryRead(out var gap) || !reader.TryRead(out length))
        {
            more = 0;
            range = new Interval(-1, 0);
            return true;
        }
        high = range.Start - gap - 2;
        return true;
    }
}
