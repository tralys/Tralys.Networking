using Tralys.Networking.Boundary;

namespace Tralys.Networking.Tests.Boundary;

sealed class PoisoningPool<TMemory>(int ready = 0) : BlockPool<TMemory>(ready)
    where TMemory : struct, IMemory
{
    public override void Return(Block block)
    {
        Span<byte> poison = stackalloc byte[TMemory.BlockSize];
        poison.Fill(0xDD);
        TMemory.Put(block, 0, poison);
        base.Return(block);
    }
}
