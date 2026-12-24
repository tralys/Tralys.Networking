namespace Tralys.Networking.Tests.Boundary.Checker;

enum OpKind : byte
{
    Load,
    Store,
    Exchange,
    Swap,
    CompareExchange,
    Fence,
    PlainLoad,
    PlainStore,
    Wait,
    TimedWait,
    Post,
    Choose,
    Done,
}

enum Order : byte
{
    Relaxed,
    AcquireRelease,
    Full,
}

enum Machine
{
    Interleaved,
    X64,
    DotNet,
}

readonly record struct Op(OpKind Kind, Order Order, short Location, long A, long B)
{
    public bool IsPlain => Kind is OpKind.PlainLoad or OpKind.PlainStore;
}

sealed record Weakening(OpKind Kind, string Cell = "");

sealed class Violation(string what) : Exception(what)
{
    public static void Unless(bool holds, string otherwise)
    {
        if (!holds)
            throw new Violation(otherwise);
    }
}

sealed class Unanswered : Exception
{
    public static readonly Unanswered Instance = new();
}
