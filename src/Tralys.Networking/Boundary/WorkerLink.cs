using Tralys.Networking.Endpoints;

namespace Tralys.Networking.Boundary;

[FramePath]
internal sealed class WorkerLink<TMemory>
    where TMemory : struct, IMemory
{
    public const long BehindBit = 1;
    public const long SilentBit = 2;
    public const long UpBit = 4;

    Cursor oldest;
    Cursor newest;
    long health;

    public WorkerLink(Link<TMemory> link, RunningClock? clock = null)
    {
        Link = link;
        History = new History(clock);
        TMemory.Register(History);
        TMemory.NamePlain(ref History.EndedAt, "endedAt", link.Number);
    }

    public Link<TMemory> Link { get; }
    public History History { get; }
    public long Published { get; private set; }
    public CloseWord Close { get; private set; }
    public long? End { get; private set; }
    public bool IsDown { get; private set; }
    public CloseWord Why { get; private set; }

    public bool IsAdmitted => TMemory.Read(ref Link.FromAnyone.Admitted) != 0;

    // Closed, and nothing was appended that a drain would still have to deliver.
    public bool IsGivenUp => Close.IsSet && (Close.IsAbort || End == 0);

    // The close is read before the published position, and the first look that sees one fixes the end.
    public void Look()
    {
        Close = new CloseWord(TMemory.Read(ref Link.FromAnyone.Close));
        if (End is not null)
            return;
        Published = TMemory.Read(ref Link.FromLoop.Published);
        if (Close.IsSet)
            End = Published;
    }

    public void CopyTo(long offset, scoped Span<byte> target)
    {
        if (target.Length == 0)
            return;
        if (oldest.Block is null)
            oldest = newest = new Cursor(TMemory.PlainGet(ref Link.First));
        var isForward = offset >= newest.Start;
        var at = isForward ? newest : oldest;
        while (target.Length > 0)
        {
            var block = at.Seek(offset);
            var skip = (int)(offset - at.Start);
            var length = Math.Min(target.Length, TMemory.BlockSize - skip);
            TMemory.Get(block, skip, target[..length]);
            target = target[length..];
            offset += length;
        }
        if (isForward)
            newest = at;
    }

    public void MarkSent(long upTo) => TMemory.Write(ref Link.FromWorker.Sent, upTo);

    public void Release(long upTo)
    {
        if (oldest.Block is not null)
            oldest.Leave(upTo);
        TMemory.Write(ref Link.FromWorker.Released, upTo);
    }

    public void MarkUp() => SetHealth(UpBit, true);

    public void SetBehind(bool isBehind)
    {
        if (SetHealth(BehindBit, isBehind))
            History.Note(isBehind ? Decision.Behind : Decision.CaughtUp);
    }

    public void SetSilent(bool isSilent)
    {
        if (SetHealth(SilentBit, isSilent))
            History.Note(isSilent ? Decision.Silent : Decision.Heard);
    }

    public void SetAddress(PeerAddress address)
    {
        TMemory.Write(ref Link.Address, address);
        Link.Lane.Mark(Link);
    }

    public void MarkDown(CloseWord why)
    {
        if (IsDown)
            return;
        IsDown = true;
        Why = why;
        History.End<TMemory>();
        TMemory.PlainSet(ref Link.History, History);
        TMemory.PlainSet(ref Link.FromWorker.DownWhy, why.Value);
        TMemory.Write(ref Link.FromWorker.DownAfter, Link.Lane.Pushed + 1);
        Link.Lane.Mark(Link);
    }

    bool SetHealth(long bit, bool isOn)
    {
        var changed = isOn ? health | bit : health & ~bit;
        if (changed == health)
            return false;
        health = changed;
        TMemory.Write(ref Link.FromWorker.Health, health);
        Link.Lane.Mark(Link);
        return true;
    }

    // Next is read only once a byte past the block is wanted: before that the loop may still be writing it.
    struct Cursor(Block? block)
    {
        public Block? Block { get; private set; } = block;
        public long Start { get; private set; }

        public Block Seek(long offset)
        {
            while (offset - Start >= TMemory.BlockSize)
                Step();
            return Block ?? throw new InvalidOperationException("read past the published bytes");
        }

        public void Leave(long upTo)
        {
            while (upTo - Start > TMemory.BlockSize)
                Step();
        }

        void Step()
        {
            Block = Block is { } block ? TMemory.PlainGet(ref block.Next) : null;
            Start += TMemory.BlockSize;
        }
    }
}
