using System.Runtime.CompilerServices;

namespace Tralys.Networking.Boundary;

internal sealed class Block : IShared
{
    public const int Shift = 12;
    public const int Size = 1 << Shift;

    // Next is what the worker follows; its owner keeps a copy of its own, so that it never reads Next.
    public RefCell<Block> Next;
    Storage storage;

    public int Id { get; set; }

    public Block? OwnNext { get; set; }

    public Span<byte> Bytes => storage;

    [InlineArray(Size)]
    struct Storage
    {
        byte first;
    }
}
