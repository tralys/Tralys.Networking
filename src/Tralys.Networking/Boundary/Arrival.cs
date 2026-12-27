namespace Tralys.Networking.Boundary;

internal struct Arrival<TMemory>
    where TMemory : struct, IMemory
{
    public ReceivedKind Kind;
    public Link<TMemory>? Link;
    public Region? Ring;
    public int Start;
    public int Length;
    public long ArrivedAt;
    public CloseWord Why;
    public History? History;

    // A message never wraps around the ring.
    public readonly ReadOnlySpan<byte> Bytes =>
        Ring is { } ring ? ring.Bytes.AsSpan(Start, Length) : default;

    public readonly void Read(scoped Span<byte> target)
    {
        if (Ring is { } ring)
            TMemory.Get(ring, Start, target);
    }
}
