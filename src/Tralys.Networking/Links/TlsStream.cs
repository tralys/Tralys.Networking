using System.Net.Security;
using System.Runtime.CompilerServices;

namespace Tralys.Networking.Links;

// .NET does not lock a TLS stream's shutdown against a read, and both at once corrupt the memory of the process.
internal sealed class TlsStream : SslStream
{
    readonly Turns turns;

    public TlsStream(Stream inner)
        : this(new Turns(inner)) { }

    TlsStream(Turns turns)
        : base(turns) => this.turns = turns;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        await turns.TakeAsync().ConfigureAwait(false);
        turns.IsReading = true;
        try
        {
            return await base.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            turns.IsReading = false;
            turns.Give();
        }
    }

    public override async Task ShutdownAsync()
    {
        await turns.TakeAsync().ConfigureAwait(false);
        Task sending;
        try
        {
            sending = base.ShutdownAsync();
        }
        finally
        {
            turns.Give();
        }
        await sending.ConfigureAwait(false);
    }

    sealed class Turns(Stream inner) : LinkedStream(inner)
    {
        readonly SemaphoreSlim turn = new(1);

        // The login reads by itself, before anybody could shut the stream down.
        public bool IsReading { get; set; }

        public Task TakeAsync() => turn.WaitAsync();

        public void Give() => turn.Release();

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            var reading = Inner.ReadAsync(buffer, cancellationToken);
            return !IsReading || reading.IsCompleted ? reading : WaitAsync(reading);
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        async ValueTask<int> WaitAsync(ValueTask<int> reading)
        {
            Give();
            try
            {
                return await reading.ConfigureAwait(false);
            }
            finally
            {
                await TakeAsync().ConfigureAwait(false);
            }
        }
    }
}
