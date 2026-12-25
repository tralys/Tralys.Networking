using System.Threading.Tasks.Sources;
using Tralys.Networking.Links;

namespace Tralys.Networking.Tests.Links;

public class LinkStreamTests
{
    // An operation that ends when the test says so, and counts who asked how it went.
    sealed class Pending : IValueTaskSource<int>, IValueTaskSource
    {
        ManualResetValueTaskSourceCore<int> core;

        public int Asked { get; private set; }
        public short Version => core.Version;

        public void Fail() => core.SetException(new IOException("gone"));

        int IValueTaskSource<int>.GetResult(short token)
        {
            Asked++;
            return core.GetResult(token);
        }

        void IValueTaskSource.GetResult(short token)
        {
            Asked++;
            core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags
        ) => core.OnCompleted(continuation, state, token, flags);
    }

    sealed class Slow(bool failsWhenLetGo) : ILinkTransport
    {
        public Pending Reading { get; } = new();
        public Pending Writing { get; } = new();

        public ValueTask<int> ReadAsync(Memory<byte> target, bool isAside) =>
            new(Reading, Reading.Version);

        public ValueTask WriteAsync(ReadOnlyMemory<byte> bytes) => default;

        public ValueTask EndWritingAsync() => new(Writing, Writing.Version);

        public void Fail()
        {
            Reading.Fail();
            Writing.Fail();
        }

        public void Dispose()
        {
            if (failsWhenLetGo)
                Fail();
        }
    }

    [Test]
    [DisplayName(
        "What a link did last before it was let go is asked how it went, once, or the application hears of an exception nobody took: it failed $when"
    )]
    [Arguments("before")]
    [Arguments("by it")]
    [Arguments("after")]
    public async Task LetGo(string when)
    {
        var slow = new Slow(failsWhenLetGo: when == "by it");
        var link = new LinkStream(slow, () => { });
        link.TryRead(out _);
        link.EndWriting();
        if (when == "before")
            slow.Fail();
        link.Dispose();
        if (when == "after")
            slow.Fail();

        await Assert.That(slow.Reading.Asked).IsEqualTo(1);
        await Assert.That(slow.Writing.Asked).IsEqualTo(1);
    }

    sealed class NeverRuns : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) { }
    }

    [Test]
    [DisplayName(
        "What a link has read is told at once, though its worker's thread has a context that is waiting for it"
    )]
    public async Task PastTheContext()
    {
        var slow = new Slow(failsWhenLetGo: false);
        var told = 0;
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new NeverRuns());
        new LinkStream(slow, () => told++).TryRead(out _);
        SynchronizationContext.SetSynchronizationContext(before);
        slow.Reading.Fail();

        await Assert.That(told).IsEqualTo(1);
    }
}
