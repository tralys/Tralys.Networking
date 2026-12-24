namespace Tralys.Networking.Tests.Boundary.Checker;

abstract class Scenario
{
    public abstract string[] Threads { get; }

    public virtual bool MayRest => false;

    public virtual bool KeepsEndings => false;

    public abstract object? Body(int thread);

    public virtual string? Final(object?[] results, Func<string, long> memory) => null;

    public virtual string? Rest(object?[] live, bool[] isDone) => null;
}
