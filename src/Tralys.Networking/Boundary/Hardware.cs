namespace Tralys.Networking.Boundary;

internal readonly struct Hardware : IMemory
{
    public static int BlockSize => Block.Size;

    public static void Name(ref Cell cell, string name, int owner, long value) =>
        cell.Value = value;

    public static void NamePlain(ref Cell cell, string name, int owner) { }

    public static void Name<T>(ref RefCell<T> cell, string name, int owner)
        where T : class, IShared { }

    public static void NamePlain<T>(ref RefCell<T> cell, string name, int owner)
        where T : class, IShared { }

    public static void Name(Signal signal, string name, int owner) { }

    public static void Name(Region region, string name, int owner) { }

    public static void Name(Block block, int number) { }

    public static void Register(IShared shared) { }

    public static long Read(ref Cell cell) => Volatile.Read(ref cell.Value);

    public static void Write(ref Cell cell, long value) => Volatile.Write(ref cell.Value, value);

    public static long Exchange(ref Cell cell, long value) =>
        Interlocked.Exchange(ref cell.Value, value);

    public static void Swap(ref Cell cell, long value) =>
        Interlocked.Exchange(ref cell.Value, value);

    public static long CompareExchange(ref Cell cell, long value, long expected) =>
        Interlocked.CompareExchange(ref cell.Value, value, expected);

    public static void Fence() => Interlocked.MemoryBarrier();

    public static T? Read<T>(ref RefCell<T> cell)
        where T : class, IShared => Volatile.Read(ref cell.Value);

    public static void Write<T>(ref RefCell<T> cell, T value)
        where T : class, IShared => Volatile.Write(ref cell.Value, value);

    public static T? Take<T>(ref RefCell<T> cell)
        where T : class, IShared => Interlocked.Exchange(ref cell.Value, null);

    public static T? CompareExchange<T>(ref RefCell<T> cell, T value, T? expected)
        where T : class, IShared => Interlocked.CompareExchange(ref cell.Value, value, expected);

    public static long PlainGet(ref Cell cell) => cell.Value;

    public static void PlainSet(ref Cell cell, long value) => cell.Value = value;

    public static T? PlainGet<T>(ref RefCell<T> cell)
        where T : class, IShared => cell.Value;

    public static void PlainSet<T>(ref RefCell<T> cell, T? value)
        where T : class, IShared => cell.Value = value;

    public static void Put(Block block, int at, scoped ReadOnlySpan<byte> source) =>
        source.CopyTo(block.Bytes[at..]);

    public static void Get(Block block, int at, scoped Span<byte> target) =>
        block.Bytes.Slice(at, target.Length).CopyTo(target);

    public static void Put(Region region, int at, scoped ReadOnlySpan<byte> source) =>
        source.CopyTo(region.Bytes.AsSpan(at));

    public static void Get(Region region, int at, scoped Span<byte> target) =>
        region.Bytes.AsSpan(at, target.Length).CopyTo(target);

    public static void Wait(Signal signal, int milliseconds) => signal.Semaphore.Wait(milliseconds);

    public static void Post(Signal signal) => signal.Semaphore.Release();
}
