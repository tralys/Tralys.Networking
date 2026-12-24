namespace Tralys.Networking.Endpoints;

// The one thread an endpoint's loop runs on: whichever has its turn, or for good whichever used it without one.
[FramePath]
internal sealed class LoopThread
{
    readonly Lock turn = new();

    // Written only under the lock, so whoever waits for a turn finds it.
    int keeper;

    public bool IsHere =>
        keeper == Environment.CurrentManagedThreadId || turn.IsHeldByCurrentThread;

    public void Check()
    {
        if (IsHere || TryKeep())
            return;
        throw new InvalidOperationException("only the loop's own thread may do this");
    }

    public void Take()
    {
        if (turn.IsHeldByCurrentThread)
            throw new InvalidOperationException("this thread has its turn already");
        turn.Enter();
        if (keeper == 0)
            return;
        turn.Exit();
        throw new InvalidOperationException("a thread uses the loop without taking turns");
    }

    public void Leave() => turn.Exit();

    bool TryKeep()
    {
        if (!turn.TryEnter())
            return false;
        if (keeper == 0)
            keeper = Environment.CurrentManagedThreadId;
        turn.Exit();
        return IsHere;
    }
}
