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

    // No SemaphoreSlim: it yields some 65 times before it sleeps, and each may take 10 ms while every core is busy.
    readonly object gate = new();
    bool isPosted;

    public void Wait(int milliseconds)
    {
        lock (gate)
        {
            if (!isPosted && milliseconds != 0)
                Monitor.Wait(gate, milliseconds);
            isPosted = false;
        }
    }

    public void Post()
    {
        lock (gate)
        {
            isPosted = true;
            Monitor.Pulse(gate);
        }
    }
}

internal sealed class Region(int size) : IShared
{
    public int Id { get; set; }

    public byte[] Bytes { get; } = new byte[size];
}
