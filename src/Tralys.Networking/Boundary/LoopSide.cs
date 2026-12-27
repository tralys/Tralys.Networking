using System.Numerics;

namespace Tralys.Networking.Boundary;

[FramePath]
internal sealed class LoopSide<TMemory>
    where TMemory : struct, IMemory
{
    public const int MostLanes = 64;

    // The one a queue writes to, and one that is still on its way. These are everybody's own, and what is more is shared.
    public const int BlocksForAnybody = 2;
    const int SweptAtOnce = 4;

    readonly Lane<TMemory>[] lanes;
    readonly BlockPool<TMemory> pool;
    readonly int budgetBlocks;
    readonly long sharedBlocks;
    readonly long queueBlocks;
    readonly SwapList<Link<TMemory>, OpenPlace> open = new();
    readonly SwapList<Link<TMemory>, DirtyPlace> dirty = new();
    Lane<TMemory>? held;
    int turn;
    int condemned;
    int shared;
    int swept;
    CloseWord drainWord;

    public LoopSide(
        int laneCount,
        int slots,
        int ringBytes,
        BlockPool<TMemory> pool,
        int budgetBlocks = int.MaxValue,
        int seats = 0,
        int largestQueue = int.MaxValue
    )
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(laneCount, MostLanes);
        this.pool = pool;
        this.budgetBlocks = budgetBlocks;
        // Seats without end leave nothing to share, so then nothing is set aside.
        var rest = budgetBlocks - ((long)seats * BlocksForAnybody);
        sharedBlocks = rest > 0 ? rest : budgetBlocks;
        queueBlocks = largestQueue / TMemory.BlockSize;
        Bell = new Doorbell<TMemory>("loopBell", 0);
        lanes = new Lane<TMemory>[laneCount];
        for (var i = 0; i < laneCount; i++)
            lanes[i] = new Lane<TMemory>(i, slots, ringBytes, Bell);
    }

    public Doorbell<TMemory> Bell { get; }
    public ReadOnlySpan<Lane<TMemory>> Lanes => lanes;
    public int OpenCount => open.Count;
    public int Evicted { get; private set; }
    public int BlocksCounted => pool.Rented - condemned;
    public int BlocksRented => pool.Rented;
    public bool IsDraining => drainWord.IsSet;
    public bool IsCutOff => drainWord.IsAbort;

    public bool IsDrained
    {
        get
        {
            if (!IsDraining)
                return false;
            foreach (var lane in lanes)
                if (!lane.IsEmptied)
                    return false;
            return open.Count == 0;
        }
    }

    public void Open(Link<TMemory> link) => open.Add(link);

    public bool AppendMessage(Link<TMemory> link, scoped ReadOnlySpan<byte> message)
    {
        Span<byte> prefix = stackalloc byte[Varint.MaxSize];
        return Append(link, prefix[..Varint.Write(prefix, message.Length)], message);
    }

    // Room for all of it is settled before the first byte is copied, so a refused append leaves nothing behind.
    public bool Append(
        Link<TMemory> link,
        scoped ReadOnlySpan<byte> prefix,
        scoped ReadOnlySpan<byte> body
    )
    {
        if (link.Ending != LinkEnding.Open)
            return false;
        if (HeardClose(link))
            return false;
        var length = prefix.Length + body.Length;
        if (IsPastCap(link, length))
        {
            Reclaim(link);
            if (IsPastCap(link, length))
            {
                Overflow(link);
                return false;
            }
        }
        if (!SettleBlocks(link, length))
            return false;
        dirty.Add(link);
        Copy(link, prefix);
        Copy(link, body);
        return true;
    }

    // An append of this length would then close nobody. The less is left of what is shared, the less of it any one may hold, so whoever takes nothing is refused long before the others are.
    public bool Fits(Link<TMemory> link, int message)
    {
        if (link.Ending != LinkEnding.Open || HeardClose(link))
            return false;
        var length = (long)Varint.Size(message) + message;
        var wanted = BlocksFor(link, length);
        if (wanted > 0 || IsPastCap(link, length))
            Reclaim(link);
        if (IsPastCap(link, length))
            return false;
        if (wanted == 0 || HasShare(link, wanted))
            return true;
        ReclaimSome();
        return HasShare(link, wanted);
    }

    public void Flush()
    {
        var rings = 0UL;
        foreach (var link in dirty)
            rings |= Publish(link);
        dirty.Clear();
        Ring(rings);
    }

    // Nobody is woken until `Ring` is given the answer, so that many flushed together cost one ring.
    public ulong Flush(Link<TMemory> link)
    {
        var rings = Publish(link);
        dirty.Remove(link);
        return rings;
    }

    // On the loop a drain covers everything appended, so it publishes before it asks.
    public void Close(Link<TMemory> link, CloseWord word)
    {
        MoveOn(link, word.IsAbort ? LinkEnding.Doomed : LinkEnding.Shut);
        if (!word.IsAbort)
            Publish(link);
        link.RequestClose(word);
    }

    public bool TryReceive(out Arrival<TMemory> arrival)
    {
        if (held is { } emptied)
        {
            held = null;
            emptied.FreeSlot();
        }
        if (TryLanes(out arrival))
            return true;
        if (!Bell.Take() || !TryLanes(out arrival))
            return false;
        // There may be more, and the owner may sleep before it looks again.
        Bell.Ring();
        return true;
    }

    bool TryLanes(out Arrival<TMemory> arrival)
    {
        for (var i = 0; i < lanes.Length; i++)
        {
            var lane = lanes[(turn + i) % lanes.Length];
            if (!TryReceive(lane, out arrival))
                continue;
            if (arrival.Kind == ReceivedKind.Message)
                turn = lane.Number + 1;
            return true;
        }
        arrival = default;
        return false;
    }

    public void BeginDrain(uint reason)
    {
        drainWord = CloseWord.Drain(reason);
        foreach (var link in open)
            Close(link, drainWord);
        foreach (var lane in lanes)
            lane.RequestDrain(drainWord);
        // Another thread may sleep on it, and knows nothing yet of the time a drain may take.
        Bell.Ring();
    }

    // Whoever is still saying goodbye is cut off, those included whose end the loop has heard of already.
    public void AbortAll()
    {
        if (IsCutOff)
            return;
        drainWord = drainWord.Escalate();
        foreach (var link in open)
            Close(link, drainWord);
        foreach (var lane in lanes)
            lane.RequestDrain(drainWord);
    }

    // The block that ends exactly at the released position stays: the worker has yet to read its Next.
    public void Reclaim(Link<TMemory> link)
    {
        if (link.Ending == LinkEnding.Down)
            return;
        var released = TMemory.Read(ref link.FromWorker.Released);
        link.ReleasedSeen = released;
        while (link.HeadEnd < released && link.Head is { OwnNext: { } next } head)
        {
            link.Head = next;
            link.HeadEnd += TMemory.BlockSize;
            GiveBack(link, head);
        }
    }

    // The tail is read before the marks: the other way round, a Down could overtake a message pushed before it.
    bool TryReceive(Lane<TMemory> lane, out Arrival<TMemory> arrival)
    {
        var pushed = lane.SeePushed();
        lane.TakeMarks();
        while (lane.Due is { } link)
            if (TryReport(lane, link, out arrival))
                return true;
        if (lane.Ending is { } ended && lane.Taken >= ended.DownPosition)
        {
            lane.DropEnding();
            TakeBack(ended);
            arrival = Report(ReceivedKind.Down, ended);
            arrival.Why = new CloseWord(TMemory.PlainGet(ref ended.FromWorker.DownWhy));
            arrival.History = TMemory.PlainGet(ref ended.History);
            return true;
        }
        if (lane.Taken >= pushed)
        {
            arrival = default;
            return false;
        }
        arrival = lane.Message();
        held = lane;
        return true;
    }

    bool TryReport(Lane<TMemory> lane, Link<TMemory> link, out Arrival<TMemory> arrival)
    {
        // Down is read first: seen before the Up it follows, it would swallow it.
        arrival = default;
        var downAfter = TMemory.Read(ref link.FromWorker.DownAfter);
        var health = TMemory.Read(ref link.FromWorker.Health);
        if (!link.IsUp && (health & WorkerLink<TMemory>.UpBit) != 0)
        {
            Open(link);
            link.IsUp = true;
            link.AddressSeen = TMemory.Read(ref link.Address);
            arrival = Report(ReceivedKind.Up, link);
            return true;
        }
        if (downAfter != 0)
        {
            link.DownPosition = downAfter - 1;
            lane.MoveDueToEnding();
            return false;
        }
        if (!link.IsUp)
        {
            lane.DropDue();
            return false;
        }
        var isSilent = (health & WorkerLink<TMemory>.SilentBit) != 0;
        if (isSilent != link.IsSilent)
        {
            link.IsSilent = isSilent;
            arrival = Report(isSilent ? ReceivedKind.Silent : ReceivedKind.Heard, link);
            return true;
        }
        var isBehind = (health & WorkerLink<TMemory>.BehindBit) != 0;
        if (isBehind != link.IsBehind)
        {
            link.IsBehind = isBehind;
            arrival = Report(isBehind ? ReceivedKind.Behind : ReceivedKind.CaughtUp, link);
            return true;
        }
        var address = TMemory.Read(ref link.Address);
        if (address != link.AddressSeen)
        {
            link.AddressSeen = address;
            arrival = Report(ReceivedKind.AddressChanged, link);
            return true;
        }
        lane.DropDue();
        return false;
    }

    static Arrival<TMemory> Report(ReceivedKind kind, Link<TMemory> link) =>
        new() { Kind = kind, Link = link };

    void TakeBack(Link<TMemory> link)
    {
        MoveOn(link, LinkEnding.Down);
        while (link.Head is { } head)
        {
            link.Head = head.OwnNext;
            GiveBack(link, head);
        }
        link.Tail = null;
        dirty.Remove(link);
        open.Remove(link);
    }

    static bool IsPastCap(Link<TMemory> link, long length) =>
        link.Appended + length - link.ReleasedSeen > link.Cap;

    static long BlocksFor(Link<TMemory> link, long length)
    {
        var free = link.Tail is null ? 0 : TMemory.BlockSize - link.TailUsed;
        return length <= free ? 0 : (length - free + TMemory.BlockSize - 1) / TMemory.BlockSize;
    }

    // While half is left, that is the longest queue there may be.
    bool HasShare(Link<TMemory> link, long wanted)
    {
        if (BlocksCounted + wanted > budgetBlocks)
            return false;
        var left = sharedBlocks - shared;
        var held = Shared(link.Held + wanted);
        // Whoever appends without asking may have taken more than there was to share.
        if (held == 0)
            return true;
        return held - Shared(link.Held) <= left && held * sharedBlocks <= 2 * left * queueBlocks;
    }

    static long Shared(long held) => Math.Max(0, held - BlocksForAnybody);

    // Whoever has gone quiet still holds what arrived long ago. Only a few at a time, as thousands may be refused in a row.
    void ReclaimSome()
    {
        for (var i = Math.Min(SweptAtOnce, open.Count); i > 0; i--)
        {
            swept = (swept + 1) % open.Count;
            HeardClose(open[swept]);
            Reclaim(open[swept]);
        }
    }

    void Overflow(Link<TMemory> link) =>
        Close(link, CloseWord.Abort(CloseCode.Overflow, DownCause.Overflow));

    bool SettleBlocks(Link<TMemory> link, int length)
    {
        var wanted = (int)BlocksFor(link, length);
        if (wanted == 0)
            return true;
        Reclaim(link);
        if (BlocksCounted + wanted <= budgetBlocks)
            return true;
        var saved = 0;
        foreach (var other in open)
        {
            HeardClose(other);
            Reclaim(other);
            if (IsWorse(other, link, wanted))
                saved += other.Held;
        }
        // Closed from another thread since the append began, it takes no more, and evicting it would free nothing.
        if (link.Ending != LinkEnding.Open)
            return false;
        // When all that may go before this one is not enough, it is the one to go, and the rest stay.
        if (BlocksCounted - saved + wanted > budgetBlocks)
        {
            Evict(link);
            return false;
        }
        while (BlocksCounted + wanted > budgetBlocks)
            Evict(FindWorst(link, wanted));
        return true;
    }

    void Evict(Link<TMemory> link)
    {
        Evicted++;
        Overflow(link);
    }

    Link<TMemory> FindWorst(Link<TMemory> appender, int wanted)
    {
        var worst = appender;
        var added = wanted;
        foreach (var link in open)
            if (IsWorse(link, worst, added))
                (worst, added) = (link, 0);
        return worst;
    }

    // Who goes first: one already saying goodbye, then one not logged in, then whoever holds the most.
    static bool IsWorse(Link<TMemory> link, Link<TMemory> than, int added)
    {
        if (link == than || link.Ending >= LinkEnding.Doomed || link.Held == 0)
            return false;
        var isOpen = link.Ending == LinkEnding.Open;
        if (isOpen != (than.Ending == LinkEnding.Open))
            return !isOpen;
        if (link.IsAdmitted != than.IsAdmitted)
            return !link.IsAdmitted;
        return link.Held > than.Held + added;
    }

    // Another thread may have closed it.
    bool HeardClose(Link<TMemory> link)
    {
        var word = new CloseWord(TMemory.Read(ref link.FromAnyone.Close));
        if (!word.IsSet)
            return false;
        MoveOn(link, word.IsAbort ? LinkEnding.Doomed : LinkEnding.Shut);
        return true;
    }

    // An aborted queue is as good as gone, and stops counting at once: or one over the limit would take healthy ones with it.
    void MoveOn(Link<TMemory> link, LinkEnding to)
    {
        if (link.Ending >= to)
            return;
        if (link.Ending < LinkEnding.Doomed && to >= LinkEnding.Doomed)
        {
            condemned += link.Held;
            shared -= (int)Shared(link.Held);
        }
        link.Ending = to;
    }

    void Copy(Link<TMemory> link, scoped ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            var block =
                link.Tail is { } tail && link.TailUsed < TMemory.BlockSize ? tail : AddBlock(link);
            var length = Math.Min(data.Length, TMemory.BlockSize - link.TailUsed);
            TMemory.Put(block, link.TailUsed, data[..length]);
            data = data[length..];
            link.TailUsed += length;
            link.Appended += length;
        }
    }

    Block AddBlock(Link<TMemory> link)
    {
        var block = pool.Rent();
        TMemory.PlainSet(ref block.Next, null);
        if (++link.Held > BlocksForAnybody)
            shared++;
        if (link.Tail is { } tail)
        {
            tail.OwnNext = block;
            TMemory.PlainSet(ref tail.Next, block);
        }
        else
        {
            link.Head = block;
            link.HeadEnd = TMemory.BlockSize;
            TMemory.PlainSet(ref link.First, block);
        }
        link.Tail = block;
        link.TailUsed = 0;
        return block;
    }

    void GiveBack(Link<TMemory> link, Block block)
    {
        if (link.Ending < LinkEnding.Doomed && link.Held > BlocksForAnybody)
            shared--;
        link.Held--;
        if (link.Ending >= LinkEnding.Doomed)
            condemned--;
        pool.Return(block);
    }

    static ulong Publish(Link<TMemory> link)
    {
        if (link.Flushed == link.Appended)
            return 0;
        link.Flushed = link.Appended;
        TMemory.Write(ref link.FromLoop.Published, link.Appended);
        return 1UL << link.Lane.Number;
    }

    public void Ring(ulong rings)
    {
        for (; rings != 0; rings &= rings - 1)
            lanes[BitOperations.TrailingZeroCount(rings)].Bell.Ring();
    }

    readonly struct OpenPlace : IPlace<Link<TMemory>>
    {
        public static ref int Of(Link<TMemory> link) => ref link.OpenIndex;
    }

    readonly struct DirtyPlace : IPlace<Link<TMemory>>
    {
        public static ref int Of(Link<TMemory> link) => ref link.DirtyIndex;
    }
}
