using Tralys.Networking.Boundary;

namespace Tralys.Networking.Tests.Boundary.Checker;

readonly struct Model : IMemory
{
    static Replay Now => Replay.Current;

    public static int BlockSize => 2;

    public static void Name(ref Cell cell, string name, int owner, long value) =>
        cell.Id = Now.NewAtom(name, owner, value);

    public static void NamePlain(ref Cell cell, string name, int owner) =>
        cell.Id = Now.NewPlains(name, owner, 1);

    public static void Name<T>(ref RefCell<T> cell, string name, int owner)
        where T : class, IShared => cell.Id = Now.NewAtom(name, owner, 0);

    public static void NamePlain<T>(ref RefCell<T> cell, string name, int owner)
        where T : class, IShared => cell.Id = Now.NewPlains(name, owner, 1);

    public static void Name(Signal signal, string name, int owner) =>
        signal.Posted.Id = Now.NewAtom(name + "Signal", owner, 0);

    public static void Name(Region region, string name, int owner) =>
        Now.Register(region, Now.NewPlains(name, owner, region.Bytes.Length));

    public static void Name(Block block, int number)
    {
        Now.Register(block, Now.NewPlains("block", number, BlockSize));
        NamePlain(ref block.Next, "blockNext", number);
    }

    public static void Register(IShared shared) => Now.Register(shared);

    public static long Read(ref Cell cell) => Now.Do(OpKind.Load, cell.Id, Order.AcquireRelease);

    public static void Write(ref Cell cell, long value) =>
        Now.Do(OpKind.Store, cell.Id, Order.AcquireRelease, value);

    public static long Exchange(ref Cell cell, long value) =>
        Now.Do(OpKind.Exchange, cell.Id, Order.Full, value);

    public static void Swap(ref Cell cell, long value) =>
        Now.Do(OpKind.Swap, cell.Id, Order.Full, value);

    public static long CompareExchange(ref Cell cell, long value, long expected) =>
        Now.Do(OpKind.CompareExchange, cell.Id, Order.Full, value, expected);

    public static void Fence() => Now.Do(OpKind.Fence, 0, Order.Full);

    public static T? Read<T>(ref RefCell<T> cell)
        where T : class, IShared =>
        Now.Object<T>(Now.Do(OpKind.Load, cell.Id, Order.AcquireRelease));

    public static void Write<T>(ref RefCell<T> cell, T value)
        where T : class, IShared => Now.Do(OpKind.Store, cell.Id, Order.AcquireRelease, value.Id);

    public static T? Take<T>(ref RefCell<T> cell)
        where T : class, IShared => Now.Object<T>(Now.Do(OpKind.Exchange, cell.Id, Order.Full));

    public static T? CompareExchange<T>(ref RefCell<T> cell, T value, T? expected)
        where T : class, IShared =>
        Now.Object<T>(
            Now.Do(OpKind.CompareExchange, cell.Id, Order.Full, value.Id, expected?.Id ?? 0)
        );

    public static long PlainGet(ref Cell cell) => Now.Do(OpKind.PlainLoad, cell.Id, Order.Relaxed);

    public static void PlainSet(ref Cell cell, long value) =>
        Now.Do(OpKind.PlainStore, cell.Id, Order.Relaxed, value);

    public static T? PlainGet<T>(ref RefCell<T> cell)
        where T : class, IShared => Now.Object<T>(Now.Do(OpKind.PlainLoad, cell.Id, Order.Relaxed));

    public static void PlainSet<T>(ref RefCell<T> cell, T? value)
        where T : class, IShared =>
        Now.Do(OpKind.PlainStore, cell.Id, Order.Relaxed, value?.Id ?? 0);

    public static void Put(Block block, int at, scoped ReadOnlySpan<byte> source) =>
        PutAt(Now.BaseOf(block) + at, source);

    public static void Get(Block block, int at, scoped Span<byte> target) =>
        GetAt(Now.BaseOf(block) + at, target);

    public static void Put(Region region, int at, scoped ReadOnlySpan<byte> source) =>
        PutAt(Now.BaseOf(region) + at, source);

    public static void Get(Region region, int at, scoped Span<byte> target) =>
        GetAt(Now.BaseOf(region) + at, target);

    public static void Wait(Signal signal, int milliseconds) => TryWait(signal, milliseconds);

    public static bool TryWait(Signal signal, int milliseconds)
    {
        Violation.Unless(milliseconds >= Timeout.Infinite, "waits for a time already past");
        var kind = milliseconds == Timeout.Infinite ? OpKind.Wait : OpKind.TimedWait;
        return Now.Do(kind, signal.Posted.Id, Order.Full) != 0;
    }

    public static void Post(Signal signal) => Now.Do(OpKind.Post, signal.Posted.Id, Order.Full);

    public static int Choose(int outcomes) =>
        outcomes <= 1 ? 0 : (int)Now.Do(OpKind.Choose, 0, Order.Relaxed, outcomes);

    static void PutAt(int first, scoped ReadOnlySpan<byte> source)
    {
        for (var i = 0; i < source.Length; i++)
            Now.Do(OpKind.PlainStore, first + i, Order.Relaxed, source[i]);
    }

    static void GetAt(int first, scoped Span<byte> target)
    {
        for (var i = 0; i < target.Length; i++)
            target[i] = (byte)Now.Do(OpKind.PlainLoad, first + i, Order.Relaxed);
    }
}
