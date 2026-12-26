using System.Net.Security;
using System.Runtime.CompilerServices;

namespace Tralys.Networking.Links;

// .NET does not lock a TLS stream's shutdown against a read, and both at once corrupt the memory of the process.
internal sealed class TlsStream : SslStream
{
    readonly Turns turns;

    public TlsStream(Stream inner, TimeProvider time, InPlace allowed)
        : this(new Turns(inner, time, allowed)) { }

    TlsStream(Turns turns)
        : base(turns) => this.turns = turns;

    public bool BringsMuchFraming => turns.BringsMuchFraming;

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
            var length = await base.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            turns.Delivered(length);
            return length;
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

    sealed class Turns(Stream inner, TimeProvider time, InPlace allowed)
        : PacedStream(inner, time, allowed)
    {
        readonly SemaphoreSlim turn = new(1);

        // The login reads by itself, before anybody could shut the stream down.
        public bool IsReading { get; set; }

        public Task TakeAsync() => turn.WaitAsync();

        public void Give() => turn.Release();

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        ) =>
            IsReading
                ? base.ReadAsync(buffer, cancellationToken)
                : Inner.ReadAsync(buffer, cancellationToken);

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        protected override async ValueTask<int> CountAsync(ValueTask<int> reading)
        {
            Give();
            try
            {
                return Count(await reading.ConfigureAwait(false));
            }
            finally
            {
                await TakeAsync().ConfigureAwait(false);
            }
        }
    }
}
