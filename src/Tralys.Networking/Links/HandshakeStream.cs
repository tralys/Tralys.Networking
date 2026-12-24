namespace Tralys.Networking.Links;

// What a handshake reads from: it tells who has said anything, and gives up a computing slot while it waits.
internal sealed class HandshakeStream(Stream inner, Action onHeard) : LinkedStream(inner)
{
    SemaphoreSlim? slots;
    Action? onHeard = onHeard;

    // Only as many logins compute at once as there are slots, however many wait for their client.
    public async Task ComputeAsync(
        SemaphoreSlim computing,
        Func<Task> compute,
        CancellationToken stop
    )
    {
        await computing.WaitAsync(stop).ConfigureAwait(false);
        slots = computing;
        try
        {
            await compute().ConfigureAwait(false);
        }
        finally
        {
            if (slots is not null)
                computing.Release();
            slots = null;
        }
    }

    // Once the handshake is over, or every read would allocate.
    public void StopListening() => onHeard = null;

    // Only a client that speaks TLS is answered.
    public bool HasAnswered { get; private set; }

    public override ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        HasAnswered = true;
        return Inner.WriteAsync(buffer, cancellationToken);
    }

    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default
    ) =>
        onHeard is null && slots is null
            ? Inner.ReadAsync(buffer, cancellationToken)
            : ReadHeardAsync(buffer, cancellationToken);

    async ValueTask<int> ReadHeardAsync(Memory<byte> buffer, CancellationToken stop)
    {
        var computing = slots;
        if (computing is not null)
        {
            slots = null;
            computing.Release();
        }
        var length = await Inner.ReadAsync(buffer, stop).ConfigureAwait(false);
        if (length > 0)
            onHeard?.Invoke();
        if (computing is not null)
        {
            await computing.WaitAsync(stop).ConfigureAwait(false);
            slots = computing;
        }
        return length;
    }
}
