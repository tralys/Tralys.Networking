using Tralys.Networking.Boundary;

namespace Tralys.Networking.Tests.Boundary.Checker;

sealed class Replay(Weakening? weakening)
{
    [ThreadStatic]
    static Replay? current;

    readonly List<(IShared Shared, int Base)> objects = [];

    readonly List<int> cellOf = [];
    int named;
    ulong numbered = ulong.MaxValue;
    ulong[]? allowed;
    ulong writesAllowed = ulong.MaxValue;

    public static Replay Current
    {
        get => current ?? throw new InvalidOperationException("no exploration runs on this thread");
        set => current = value;
    }

    public long[] Feed { get; } = new long[2048];
    public int Length { get; set; }
    public int Position { get; private set; }
    public int Thread { get; set; }
    public Op Pending { get; private set; }
    public object? Live { get; set; }

    public bool IsRecording { get; set; }
    public int Atoms { get; private set; }
    public int Plains { get; private set; }
    public List<string> AtomNames { get; } = [];
    public List<string> PlainNames { get; } = [];
    public List<long> AtomValues { get; } = [];

    // Which cells each thread ever touches: a thread that never touches one cannot keep its old values alive.
    public ulong[] Touched { get; } = new ulong[4];

    // Which cells any thread ever writes: reading one nobody writes is no step the others could notice.
    public ulong Written { get; private set; }
    public bool HasEscaped { get; private set; }

    public UInt128 Key { get; private set; }
    public bool HasKey { get; private set; }

    // Only a cell that some thread touches is an atom.
    public void Allow(ulong[] touched, ulong written)
    {
        (allowed, writesAllowed) = (touched, written);
        numbered = touched.Aggregate((all, one) => all | one);
    }

    public bool MayTouch(int thread, int atom) =>
        allowed is null || (allowed[thread] >> cellOf[atom] & 1) != 0;

    public bool MayChange(int atom) => (writesAllowed >> cellOf[atom] & 1) != 0;

    public void Restart()
    {
        Position = 0;
        HasKey = false;
        Atoms = Plains = named = 0;
        Live = null;
        objects.Clear();
    }

    public int NewAtom(string name, int owner, long value)
    {
        var cell = named++;
        if (cell == State.MostCells)
            throw new InvalidOperationException("too many cells");
        if ((numbered >> cell & 1) == 0)
            return ~cell;
        if (IsRecording)
        {
            AtomNames.Add($"{name}{owner}");
            AtomValues.Add(value);
            cellOf.Add(cell);
        }
        return Atoms++;
    }

    public int NewPlains(string name, int owner, int count)
    {
        if (IsRecording)
            for (var i = 0; i < count; i++)
                PlainNames.Add(count == 1 ? $"{name}{owner}" : $"{name}{owner}[{i}]");
        var first = Plains;
        Plains += count;
        return first;
    }

    public void Register(IShared shared, int firstCell = -1)
    {
        objects.Add((shared, firstCell));
        shared.Id = objects.Count;
    }

    public int BaseOf(IShared shared) => objects[shared.Id - 1].Base;

    public T? Object<T>(long id)
        where T : class => id == 0 ? null : (T)objects[(int)id - 1].Shared;

    public long Do(OpKind kind, int location, Order order, long a = 0, long b = 0)
    {
        if (location < 0)
        {
            Note(kind, ~location);
            // Ends this run. In the next it is an atom.
            throw new Violation("a cell that is no atom was touched");
        }
        if (weakening is { } weak && weak.Kind == kind)
        {
            if (kind == OpKind.Fence)
                return 0;
            if (AtomNames[location] == weak.Cell)
                order = Order.Relaxed;
        }
        if (Position < Length)
            return Feed[Position++];
        if (kind is not (OpKind.PlainLoad or OpKind.PlainStore or OpKind.Fence or OpKind.Choose))
            Note(kind, cellOf[location]);
        Pending = new Op(kind, order, (short)location, a, b);
        throw Unanswered.Instance;
    }

    void Note(OpKind kind, int cell)
    {
        var bit = 1UL << cell;
        Touched[Thread] |= bit;
        HasEscaped |= allowed is not null && (allowed[Thread] & bit) == 0;
        if (kind == OpKind.Load)
            return;
        Written |= bit;
        HasEscaped |= (writesAllowed & bit) == 0;
    }

    public void Checkpoint(int place, params object?[] state)
    {
        if (Position != Length)
            return;
        Key = Digest.Of(place, Thread, state);
        HasKey = true;
    }
}
