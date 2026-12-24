namespace Tralys.Networking.Boundary;

internal struct Cell
{
    public long Value;
    public int Id;
}

internal struct RefCell<T>
    where T : class
{
    public T? Value;
    public int Id;
}

internal interface IShared
{
    int Id { get; set; }
}

internal sealed class Signal
{
    public Cell Posted;

    public SemaphoreSlim Semaphore { get; } = new(0);
}

internal sealed class Region(int size) : IShared
{
    public int Id { get; set; }

    public byte[] Bytes { get; } = new byte[size];
}
