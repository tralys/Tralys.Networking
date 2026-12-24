using Tralys.Networking.Endpoints;

namespace Tralys.Networking;

/// <summary>A thread's turn at a server's or client's loop. It ends when this is disposed, once and on the same thread, so write <c>using</c>.</summary>
public readonly ref struct LoopTurn : IDisposable
{
    readonly LoopThread? thread;

    internal LoopTurn(LoopThread thread)
    {
        this.thread = thread;
        thread.Take();
    }

    /// <summary>Leaves the loop to whoever takes it next.</summary>
    public void Dispose() => thread?.Leave();
}
