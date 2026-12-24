namespace Tralys.Networking.Boundary;

internal interface IMemory
{
    static abstract int BlockSize { get; }

    static abstract void Name(ref Cell cell, string name, int owner, long value = 0);
    static abstract void NamePlain(ref Cell cell, string name, int owner);
    static abstract void Name<T>(ref RefCell<T> cell, string name, int owner)
        where T : class, IShared;
    static abstract void NamePlain<T>(ref RefCell<T> cell, string name, int owner)
        where T : class, IShared;
    static abstract void Name(Signal signal, string name, int owner);
    static abstract void Name(Region region, string name, int owner);
    static abstract void Name(Block block, int number);
    static abstract void Register(IShared shared);

    static abstract long Read(ref Cell cell);
    static abstract void Write(ref Cell cell, long value);
    static abstract long Exchange(ref Cell cell, long value);
    static abstract void Swap(ref Cell cell, long value);
    static abstract long CompareExchange(ref Cell cell, long value, long expected);
    static abstract void Fence();

    static abstract T? Read<T>(ref RefCell<T> cell)
        where T : class, IShared;
    static abstract void Write<T>(ref RefCell<T> cell, T value)
        where T : class, IShared;
    static abstract T? Take<T>(ref RefCell<T> cell)
        where T : class, IShared;
    static abstract T? CompareExchange<T>(ref RefCell<T> cell, T value, T? expected)
        where T : class, IShared;

    static abstract long PlainGet(ref Cell cell);
    static abstract void PlainSet(ref Cell cell, long value);
    static abstract T? PlainGet<T>(ref RefCell<T> cell)
        where T : class, IShared;
    static abstract void PlainSet<T>(ref RefCell<T> cell, T? value)
        where T : class, IShared;
    static abstract void Put(Block block, int at, scoped ReadOnlySpan<byte> source);
    static abstract void Get(Block block, int at, scoped Span<byte> target);
    static abstract void Put(Region region, int at, scoped ReadOnlySpan<byte> source);
    static abstract void Get(Region region, int at, scoped Span<byte> target);

    static abstract void Wait(Signal signal, int milliseconds);
    static abstract void Post(Signal signal);
}
