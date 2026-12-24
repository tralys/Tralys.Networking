using System.Buffers.Binary;

namespace Tralys.Networking.Paths;

internal readonly record struct PathId(long Sequence, ulong Value);

// The ids a client holds: one in use on each path, the rest spare. No two paths share one.
[FramePath]
internal sealed class HeldIds
{
    // One in use, and one for each second a client looks for a way before it gives up.
    public const int Limit = 21;
    const int MostPending = 2 * Limit;

    readonly List<PathId> spare = [];
    readonly List<PathId> used = [];
    readonly Queue<long> toRetire = new();
    readonly IntervalSet seen = new();

    public HeldIds(ReadOnlySpan<ulong> issued)
    {
        for (var i = 0; i < issued.Length; i++)
            spare.Add(new PathId(i, issued[i]));
        seen.Add(0, issued.Length);
    }

    public int Spare => spare.Count;
    public bool OwesRetirement => toRetire.Count > 0;
    public long RetiredBelow { get; private set; }

    public bool TryTake(out PathId id)
    {
        id = default;
        if (spare.Count == 0)
            return false;
        id = spare[0];
        spare.RemoveAt(0);
        used.Add(id);
        return true;
    }

    public void Retire(PathId id)
    {
        if (used.Remove(id))
            toRetire.Enqueue(id.Sequence);
    }

    public bool TryTakeRetired(out long sequence) => toRetire.TryDequeue(out sequence);

    public void OnRetirementLost(long sequence) => toRetire.Enqueue(sequence);

    // One taken for lost may have arrived all the same, and is owed no more.
    public void OnRetired(long sequence)
    {
        for (var left = toRetire.Count; left > 0; left--)
            if (toRetire.Dequeue() is var one && one != sequence)
                toRetire.Enqueue(one);
    }

    public CloseCode? Add(PathId id, long retirePriorTo)
    {
        if (retirePriorTo > id.Sequence)
            return CloseCode.FrameEncoding;
        if (!seen.TryFirstGap(id.Sequence, id.Sequence + 1, out _))
            return Contradicts(spare, id) || Contradicts(used, id)
                ? CloseCode.ProtocolViolation
                : null;
        seen.Add(id.Sequence, id.Sequence + 1);
        if (toRetire.Count > MostPending || seen.Count > MostPending)
            return CloseCode.ConnectionIdLimit;
        if (retirePriorTo > RetiredBelow)
        {
            RetiredBelow = retirePriorTo;
            for (var i = spare.Count - 1; i >= 0; i--)
                if (spare[i].Sequence < RetiredBelow)
                {
                    toRetire.Enqueue(spare[i].Sequence);
                    spare.RemoveAt(i);
                }
        }
        if (id.Sequence < RetiredBelow)
        {
            toRetire.Enqueue(id.Sequence);
            return null;
        }
        spare.Add(id);
        return spare.Count + CountUsed() > Limit ? CloseCode.ConnectionIdLimit : null;
    }

    // Those the peer has just retired are given up right after this, and count no more.
    int CountUsed()
    {
        var count = 0;
        foreach (var id in used)
            count += id.Sequence >= RetiredBelow ? 1 : 0;
        return count;
    }

    static bool Contradicts(List<PathId> known, PathId id)
    {
        foreach (var one in known)
            if (one.Sequence == id.Sequence && one != id)
                return true;
        return false;
    }
}

internal readonly record struct IssuedId(long Sequence, ulong Value, UInt128 Token);

// The ids a server accepts for one client. Each one retired is replaced, so that as many stay usable.
[FramePath]
internal sealed class IssuedIds(
    ReadOnlySpan<ulong> first,
    IIdRegistry registry,
    EntropySource entropy
)
{
    readonly List<IssuedId> live = Number(first);
    readonly Queue<long> toSend = new();
    long next = first.Length;
    long sent = first.Length;

    public bool OwesIds => toSend.Count > 0;

    public long SequenceOf(ulong value)
    {
        foreach (var id in live)
            if (id.Value == value)
                return id.Sequence;
        return -1;
    }

    public CloseCode? Retire(long sequence, long usedByThisPacket)
    {
        if (sequence >= sent || sequence == usedByThisPacket)
            return CloseCode.ProtocolViolation;
        for (var i = 0; i < live.Count; i++)
        {
            if (live[i].Sequence != sequence)
                continue;
            registry.Remove(live[i].Value);
            var value = registry.Issue();
            Span<byte> token = stackalloc byte[16];
            entropy(token);
            toSend.Enqueue(next);
            live[i] = new IssuedId(next++, value, BinaryPrimitives.ReadUInt128BigEndian(token));
            break;
        }
        return null;
    }

    // An id sent again carries the token it had: another one would make it a different id to the peer.
    public bool TryTakeNew(out IssuedId id)
    {
        while (toSend.TryDequeue(out var sequence))
        {
            if (!TryFind(sequence, out id))
                continue;
            sent = Math.Max(sent, sequence + 1);
            return true;
        }
        id = default;
        return false;
    }

    public void OnNewLost(long sequence)
    {
        if (TryFind(sequence, out _))
            toSend.Enqueue(sequence);
    }

    bool TryFind(long sequence, out IssuedId id)
    {
        foreach (var one in live)
            if (one.Sequence == sequence)
            {
                id = one;
                return true;
            }
        id = default;
        return false;
    }

    public void RemoveAll()
    {
        foreach (var id in live)
            registry.Remove(id.Value);
        live.Clear();
    }

    static List<IssuedId> Number(ReadOnlySpan<ulong> values)
    {
        var numbered = new List<IssuedId>(values.Length);
        foreach (var value in values)
            numbered.Add(new IssuedId(numbered.Count, value, Token: 0));
        return numbered;
    }
}

internal interface IIdRegistry
{
    ulong Issue();

    void Remove(ulong id);
}
