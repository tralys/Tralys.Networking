using System.Numerics;
using Tralys.Networking.Boundary;

namespace Tralys.Networking.Streams;

internal enum Receipt
{
    Kept,
    Refused,
    PastLimit,
}

internal enum NextMessage
{
    None,
    Ready,
    TooLarge,
}

[FramePath]
internal sealed class ReceiveBuffer
{
    const int MostWaiting = 64;

    readonly BlockPool<Hardware> pool;
    readonly Block?[] blocks;
    readonly IntervalSet ahead = new();
    NetLimits limits;
    (long UpTo, long At)[] marks = [];
    int firstMark;
    int markCount;
    bool isLimitLost;
    long bodyStart;
    int bodyLength = -1;

    public ReceiveBuffer(BlockPool<Hardware> pool, NetLimits limits, int largestWindow)
    {
        this.pool = pool;
        this.limits = limits;
        Granted = limits.Window;
        blocks = new Block?[
            BitOperations.RoundUpToPowerOf2((uint)(largestWindow / Block.Size) + 2)
        ];
    }

    // Blocks filled with what the loop has not taken yet.
    public int Held { get; private set; }

    public long Consumed { get; private set; }
    public long Received { get; private set; }
    public long Granted { get; private set; }

    // What has arrived by now waits for room with the loop, which must not make it look late in coming.
    public void MarkWaiting(long now)
    {
        if (marks.Length == 0)
            marks = new (long, long)[MostWaiting];
        if (markCount > 0 && Mark(markCount - 1).UpTo >= Received)
            return;
        // Once there are too many marks, the last one stands for everything after it too.
        if (markCount == MostWaiting)
            Mark(markCount - 1).UpTo = Received;
        else
            Mark(markCount++) = (Received, now);
    }

    ref (long UpTo, long At) Mark(int index) => ref marks[(firstMark + index) % MostWaiting];

    // When the message just peeked was there in full.
    public long ArrivedAt(long now)
    {
        var end = bodyStart + bodyLength;
        for (; markCount > 0; firstMark = (firstMark + 1) % MostWaiting, markCount--)
            if (end <= Mark(0).UpTo)
                return Mark(0).At;
        return now;
    }

    public void Admit(NetLimits admitted) => limits = admitted;

    public Receipt Write(long offset, scoped ReadOnlySpan<byte> data)
    {
        var end = offset + data.Length;
        if (end > Granted)
            return Receipt.PastLimit;
        if (end <= Received)
            return Receipt.Kept;
        if (offset < Received)
        {
            data = data[(int)(Received - offset)..];
            offset = Received;
        }
        if (offset > Received && ahead.Count >= limits.GapLimit && !ahead.Touches(offset, end))
            return Receipt.Refused;
        Store(offset, data);
        ahead.Add(offset, end);
        if (offset == Received)
        {
            Received = ahead[0].End;
            ahead.Remove(offset, Received);
        }
        return Receipt.Kept;
    }

    public NextMessage Peek(out int length)
    {
        length = 0;
        var available = Received - Consumed;
        if (available == 0)
            return NextMessage.None;
        Span<byte> prefix = stackalloc byte[Varint.MaxSize];
        prefix = prefix[..(int)Math.Min(prefix.Length, available)];
        CopyTo(Consumed, prefix);
        if (!Varint.TryRead(prefix, out var value, out var size))
            return NextMessage.None;
        if (value > limits.LargestMessage)
            return NextMessage.TooLarge;
        if (available - size < value)
            return NextMessage.None;
        bodyStart = Consumed + size;
        length = bodyLength = (int)value;
        return NextMessage.Ready;
    }

    public ReadOnlySpan<byte> Part(int at)
    {
        var offset = bodyStart + at;
        var skip = (int)(offset & (Block.Size - 1));
        return At(offset).Bytes.Slice(skip, Math.Min(bodyLength - at, Block.Size - skip));
    }

    public void Drop()
    {
        if (bodyLength < 0)
            throw new InvalidOperationException("no message was peeked");
        Consume(bodyStart + bodyLength);
        bodyLength = -1;
    }

    public bool IsLimitDue => isLimitLost || Consumed + limits.Window - Granted >= limits.LimitStep;

    public bool TryTakeLimit(out long limit)
    {
        limit = Math.Max(Granted, Consumed + limits.Window);
        if (!IsLimitDue)
            return false;
        isLimitLost = false;
        Granted = limit;
        return true;
    }

    public void OnLimitLost(long limit) => isLimitLost |= limit == Granted;

    public void ReturnAll()
    {
        foreach (ref var slot in blocks.AsSpan())
            Free(ref slot);
    }

    void Store(long offset, scoped ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            var block = Slot(offset) ??= Rent();
            var skip = (int)(offset & (Block.Size - 1));
            var length = Math.Min(data.Length, Block.Size - skip);
            data[..length].CopyTo(block.Bytes[skip..]);
            data = data[length..];
            offset += length;
        }
    }

    Block Rent()
    {
        Held++;
        return pool.Rent();
    }

    void CopyTo(long offset, scoped Span<byte> target)
    {
        while (target.Length > 0)
        {
            var skip = (int)(offset & (Block.Size - 1));
            var length = Math.Min(target.Length, Block.Size - skip);
            At(offset).Bytes.Slice(skip, length).CopyTo(target);
            target = target[length..];
            offset += length;
        }
    }

    Block At(long offset) =>
        Slot(offset) ?? throw new InvalidOperationException("read past the received bytes");

    void Consume(long upTo)
    {
        for (var start = Consumed & -Block.Size; start + Block.Size <= upTo; start += Block.Size)
            Free(ref Slot(start));
        Consumed = upTo;
    }

    ref Block? Slot(long offset) => ref blocks[(int)(offset >> Block.Shift) & (blocks.Length - 1)];

    void Free(ref Block? slot)
    {
        if (slot is not { } block)
            return;
        Held--;
        pool.Return(block);
        slot = null;
    }
}
