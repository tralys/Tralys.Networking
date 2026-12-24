using Tralys.Networking.Boundary;
using Tralys.Networking.Streams;
using Tralys.Networking.Tests.Boundary;

namespace Tralys.Networking.Tests.Streams;

sealed class Sender
{
    readonly LoopSide<Hardware> loop;
    readonly Link<Hardware> link;
    readonly WorkerLink<Hardware> worker;

    public Sender(int cap, long limit)
    {
        loop = new LoopSide<Hardware>(1, slots: 1, ringBytes: 2, Pool);
        link = new Link<Hardware>(0, loop.Lanes[0], cap);
        link.IsUp = true;
        loop.Open(link);
        worker = new WorkerLink<Hardware>(link);
        Stream = new SendStream(worker, limit);
    }

    public PoisoningPool<Hardware> Pool { get; } = new();
    public SendStream Stream { get; }
    public int Room => link.Room;
    public long Held => link.Appended - Hardware.Read(ref link.FromWorker.Released);

    public uint? ClosedWith =>
        new CloseWord(Hardware.Read(ref link.FromAnyone.Close)) is { IsSet: true } word
            ? word.Reason
            : null;

    public bool Append(ReadOnlySpan<byte> message) => loop.AppendMessage(link, message);

    public void Flush(long now)
    {
        loop.Flush();
        Stream.Look(now);
    }

    public void CopyTo(long offset, Span<byte> target) => worker.CopyTo(offset, target);

    public void MarkSent(Interval part)
    {
        Stream.MarkSent(part);
        worker.MarkSent(Stream.Sent);
    }

    public void Reclaim() => loop.Reclaim(link);

    public void End()
    {
        worker.MarkDown(CloseWord.Abort(0));
        while (loop.TryReceive(out _)) { }
    }
}

static class Receiver
{
    // `target` is as long as the message just peeked.
    public static void Take(this ReceiveBuffer receiver, Span<byte> target)
    {
        for (var at = 0; at < target.Length; )
        {
            var part = receiver.Part(at);
            part.CopyTo(target[at..]);
            at += part.Length;
        }
        receiver.Drop();
    }
}
