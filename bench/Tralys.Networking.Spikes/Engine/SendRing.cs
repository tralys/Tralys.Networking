namespace Tralys.Networking.Spikes.Engine;

sealed class SendRing(int capacity)
{
    readonly byte[] bytes = new byte[capacity];
    readonly int mask = int.IsPow2(capacity)
        ? capacity - 1
        : throw new ArgumentException("must be a power of two", nameof(capacity));
    long tail;
    long published;
    long released;

    public long Tail => tail;
    public long Published => Volatile.Read(ref published);

    public bool Append(ReadOnlySpan<byte> data)
    {
        if (tail + data.Length - Volatile.Read(ref released) > bytes.Length)
            return false;
        var at = (int)tail & mask;
        var first = Math.Min(data.Length, bytes.Length - at);
        data[..first].CopyTo(bytes.AsSpan(at));
        data[first..].CopyTo(bytes);
        tail += data.Length;
        return true;
    }

    public void Publish() => Volatile.Write(ref published, tail);

    public void CopyTo(long offset, Span<byte> target)
    {
        var at = (int)offset & mask;
        var first = Math.Min(target.Length, bytes.Length - at);
        bytes.AsSpan(at, first).CopyTo(target);
        bytes.AsSpan(0, target.Length - first).CopyTo(target[first..]);
    }

    public void Release(long upTo) => Volatile.Write(ref released, upTo);
}
