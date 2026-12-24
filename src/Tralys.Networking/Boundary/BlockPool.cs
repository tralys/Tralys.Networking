namespace Tralys.Networking.Boundary;

[FramePath]
internal class BlockPool<TMemory>
    where TMemory : struct, IMemory
{
    Block? free;

    public BlockPool(int ready = 0)
    {
        for (; ready > 0; ready--)
            Keep(Allocate());
    }

    public int Allocated { get; private set; }
    public int Rented { get; private set; }

    public Block Rent()
    {
        Rented++;
        if (free is not { } block)
            return Allocate();
        free = block.OwnNext;
        block.OwnNext = null;
        return block;
    }

    public virtual void Return(Block block)
    {
        Rented--;
        Keep(block);
    }

    void Keep(Block block)
    {
        block.OwnNext = free;
        free = block;
    }

    Block Allocate()
    {
        var block = new Block();
        TMemory.Name(block, Allocated++);
        return block;
    }
}
