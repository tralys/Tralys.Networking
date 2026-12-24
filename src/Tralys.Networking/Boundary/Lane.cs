using System.Numerics;
using System.Runtime.InteropServices;

namespace Tralys.Networking.Boundary;

[FramePath]
internal sealed class Lane<TMemory>
    where TMemory : struct, IMemory
{
    const long Running = 1;
    const long Disposed = 2;

    readonly Doorbell<TMemory> loopBell;
    readonly Slot[] slots;
    readonly Region ring;
    TailLine fromWorker;
    HeadLine fromLoop;
    SlowLine slow;
    RefCell<Link<TMemory>> marks;

    readonly long[] slotEnds;
    long freeSeen;
    long bytesPushed;
    long bytesFreeSeen;
    long reserved;
    int reservedLength;
    bool isHungry;
    bool owesRing;

    long bytesTaken;
    Link<TMemory>? due;
    Link<TMemory>? lastDue;
    Link<TMemory>? ending;
    Link<TMemory>? lastEnding;

    public Lane(int number, int slotCount, int ringBytes, Doorbell<TMemory> loopBell)
    {
        if (!BitOperations.IsPow2(ringBytes))
            throw new ArgumentException("must be a power of two", nameof(ringBytes));
        Number = number;
        this.loopBell = loopBell;
        Bell = new Doorbell<TMemory>("workerBell", number);
        slots = new Slot[slotCount];
        slotEnds = new long[slotCount];
        ring = new Region(ringBytes);
        TMemory.Name(ref fromWorker.Pushed, "pushed", number);
        TMemory.Name(ref fromLoop.Freed, "freed", number);
        TMemory.Name(ref slow.Hungry, "hungry", number);
        TMemory.Name(ref slow.Drain, "drain", number);
        TMemory.Name(ref slow.Drained, "drained", number);
        TMemory.Name(ref slow.Life, "life", number);
        TMemory.Name(ref marks, "marks", number);
        for (var i = 0; i < slotCount; i++)
        {
            TMemory.NamePlain(ref slots[i].Link, "slotLink", i);
            TMemory.NamePlain(ref slots[i].Length, "slotLength", i);
            TMemory.NamePlain(ref slots[i].ArrivedAt, "slotArrivedAt", i);
        }
        TMemory.Name(ring, "ring", number);
    }

    public int Number { get; }
    public Doorbell<TMemory> Bell { get; }

    public long Pushed { get; private set; }
    public CloseWord DrainRequest => new(TMemory.Read(ref slow.Drain));
    public bool IsDisposed => TMemory.Read(ref slow.Life) == Disposed;

    public long Taken { get; private set; }
    public Link<TMemory>? Due => due;
    public Link<TMemory>? Ending => ending;

    public int LargestMessage => ring.Bytes.Length / 2;

    // True when the loop rang: any of the worker's links may have something new, and every message still waiting for a slot must be tried again.
    public bool BeginPass()
    {
        if (!Bell.Take())
            return false;
        if (isHungry)
        {
            isHungry = false;
            TMemory.Write(ref slow.Hungry, 0);
        }
        return true;
    }

    // False when the ring is full: the caller keeps the message, and the loop rings once a slot is free.
    public bool TryReserve(int length)
    {
        if (length > LargestMessage)
            throw new ArgumentOutOfRangeException(nameof(length), length, "no ring space fits it");
        if (!Fits(length))
        {
            SeeFreed();
            if (!Fits(length))
            {
                isHungry = true;
                TMemory.Write(ref slow.Hungry, 1);
                TMemory.Fence();
                SeeFreed();
                if (!Fits(length))
                    return false;
            }
        }
        reserved = Place(bytesPushed, length);
        reservedLength = length;
        return true;
    }

    public void Fill(int at, scoped ReadOnlySpan<byte> part) =>
        TMemory.Put(ring, (int)(reserved & (ring.Bytes.Length - 1)) + at, part);

    public void Push(Link<TMemory> link, long arrivedAt)
    {
        var index = (int)(Pushed % slots.Length);
        ref var slot = ref slots[index];
        TMemory.PlainSet(ref slot.Link, link);
        TMemory.PlainSet(ref slot.Length, reservedLength);
        TMemory.PlainSet(ref slot.ArrivedAt, arrivedAt);
        bytesPushed = slotEnds[index] = reserved + reservedLength;
        Pushed++;
        TMemory.Write(ref fromWorker.Pushed, Pushed);
        owesRing = true;
    }

    public void Mark(Link<TMemory> link)
    {
        owesRing = true;
        if (TMemory.Exchange(ref link.FromWorker.IsMarked, 1) != 0)
            return;
        var head = TMemory.Read(ref marks);
        while (true)
        {
            TMemory.PlainSet(ref link.NextMarked, head);
            var was = TMemory.CompareExchange(ref marks, link, head);
            if (was == head)
                return;
            head = was;
        }
    }

    public void EndPass()
    {
        if (!owesRing)
            return;
        owesRing = false;
        loopBell.Ring();
    }

    public void MarkDrained()
    {
        TMemory.Write(ref slow.Drained, 1);
        owesRing = true;
    }

    public bool TryEnter() => TMemory.CompareExchange(ref slow.Life, Running, 0) == 0;

    // True when the endpoint was disposed meanwhile: the last one out cleans up, and that is this worker.
    public bool Leave() => TMemory.CompareExchange(ref slow.Life, 0, Running) != Running;

    // True when no worker is inside, so the caller cleans up.
    public bool Dispose()
    {
        var wasIdle = TMemory.Exchange(ref slow.Life, Disposed) == 0;
        Bell.Ring();
        return wasIdle;
    }

    public void RequestDrain(CloseWord word)
    {
        TMemory.Write(ref slow.Drain, word.Value);
        Bell.Ring();
    }

    public long SeePushed() => TMemory.Read(ref fromWorker.Pushed);

    public bool IsEmptied =>
        TMemory.Read(ref slow.Drained) != 0
        && due is null
        && ending is null
        && TMemory.Read(ref marks) is null
        && SeePushed() == Taken;

    public void TakeMarks()
    {
        if (TMemory.Read(ref marks) is null)
            return;
        var link = TMemory.Take(ref marks);
        while (link is not null)
        {
            var next = TMemory.PlainGet(ref link.NextMarked);
            TMemory.PlainSet(ref link.NextMarked, null);
            TMemory.Swap(ref link.FromWorker.IsMarked, 0);
            if (!link.IsDue && link.Ending != LinkEnding.Down)
            {
                link.IsDue = true;
                Enqueue(link, ref due, ref lastDue);
            }
            link = next;
        }
    }

    public void DropDue()
    {
        if (Dequeue(ref due, ref lastDue) is { } link)
            link.IsDue = false;
    }

    public void MoveDueToEnding()
    {
        if (Dequeue(ref due, ref lastDue) is { } link)
            Enqueue(link, ref ending, ref lastEnding);
    }

    public void DropEnding() => Dequeue(ref ending, ref lastEnding);

    public Arrival<TMemory> Message()
    {
        ref var slot = ref slots[(int)(Taken % slots.Length)];
        var length = (int)TMemory.PlainGet(ref slot.Length);
        var start = Place(bytesTaken, length);
        bytesTaken = start + length;
        return new Arrival<TMemory>
        {
            Kind = ReceivedKind.Message,
            Link = TMemory.PlainGet(ref slot.Link),
            ArrivedAt = TMemory.PlainGet(ref slot.ArrivedAt),
            Ring = ring,
            Start = (int)(start & (ring.Bytes.Length - 1)),
            Length = length,
        };
    }

    public void FreeSlot()
    {
        // Left there, it would keep a connection that is over until the ring comes round.
        TMemory.PlainSet(ref slots[(int)(Taken % slots.Length)].Link, null);
        TMemory.Write(ref fromLoop.Freed, ++Taken);
        TMemory.Fence();
        if (TMemory.Read(ref slow.Hungry) != 0)
            Bell.Ring();
    }

    bool Fits(int length) =>
        Pushed - freeSeen < slots.Length
        && Place(bytesPushed, length) + length - bytesFreeSeen <= ring.Bytes.Length;

    void SeeFreed()
    {
        var freed = TMemory.Read(ref fromLoop.Freed);
        if (freed == freeSeen)
            return;
        freeSeen = freed;
        bytesFreeSeen = slotEnds[(int)((freed - 1) % slots.Length)];
    }

    // Both sides place a message by this rule, so its start is never handed over: one that would wrap starts over.
    long Place(long position, int length)
    {
        var at = position & (ring.Bytes.Length - 1);
        return at + length > ring.Bytes.Length ? position + ring.Bytes.Length - at : position;
    }

    static void Enqueue(Link<TMemory> link, ref Link<TMemory>? first, ref Link<TMemory>? last)
    {
        link.NextDue = null;
        if (last is null)
            first = link;
        else
            last.NextDue = link;
        last = link;
    }

    static Link<TMemory>? Dequeue(ref Link<TMemory>? first, ref Link<TMemory>? last)
    {
        if (first is not { } link)
            return null;
        first = link.NextDue;
        if (first is null)
            last = null;
        link.NextDue = null;
        return link;
    }

    struct Slot
    {
        public RefCell<Link<TMemory>> Link;
        public Cell Length;
        public Cell ArrivedAt;
    }

    [StructLayout(LayoutKind.Sequential, Size = 128)]
    struct TailLine
    {
        public Cell Pushed;
    }

    [StructLayout(LayoutKind.Sequential, Size = 128)]
    struct HeadLine
    {
        public Cell Freed;
    }

    [StructLayout(LayoutKind.Sequential, Size = 192)]
    struct SlowLine
    {
        public Cell Hungry;
        public Cell Drain;
        public Cell Drained;
        public Cell Life;
    }
}
