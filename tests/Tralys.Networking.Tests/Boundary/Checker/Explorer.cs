using System.Runtime.Intrinsics;

namespace Tralys.Networking.Tests.Boundary.Checker;

sealed record Outcome(string? Error, IReadOnlyList<string> Trace, int States)
{
    public HashSet<string> Endings { get; } = [];

    public override string ToString() =>
        Error is null ? $"holds in {States:N0} states" : $"{Error}\n  {string.Join("\n  ", Trace)}";
}

sealed unsafe class Explorer
{
    const int MostStates = 40_000_000;
    const int LongestCall = 400;
    const int Drain = 255;

    readonly Scenario scenario;
    readonly Machine machine;
    readonly Weakening? weakening;
    readonly bool isDotNet;
    readonly int threads;
    readonly Replay replay;
    readonly List<Node> nodes = [];
    readonly Node[] roots;
    readonly Dictionary<UInt128, Node> checkpoints = [];
    readonly StateSet states = new();
    readonly ulong[] readerMasks = new ulong[State.MostPlains];
    readonly int[] readerBits = new int[State.MostPlains * 4];
    readonly Vector256<byte>[] ignored = new Vector256<byte>[4];
    int readers;
    int[] edgeFrom = new int[1 << 14];
    int[] edgeTo = new int[1 << 14];
    int edges;
    int atoms;
    int plains;
    string? broken;
    List<string>? log;

    Explorer(Scenario scenario, Machine machine, Weakening? weakening)
    {
        this.scenario = scenario;
        this.machine = machine;
        this.weakening = weakening;
        isDotNet = machine == Machine.DotNet;
        threads = scenario.Threads.Length;
        roots = new Node[threads];
        replay = new Replay(weakening);
        Array.Fill(readerBits, -1);
    }

    public static Outcome Run(Scenario scenario, Machine machine, Weakening? weakening = null)
    {
        // Which cells a thread touches is guessed from the plain interleavings; a thread that steps outside starts the search again.
        var guess = new Explorer(scenario, Machine.Interleaved, weakening);
        guess.Explore();
        var touched = guess.replay.Touched;
        var written = guess.replay.Written;
        while (true)
        {
            var run = new Explorer(scenario, machine, weakening);
            run.replay.Allow(touched, written);
            var outcome = run.Explore();
            if (!run.replay.HasEscaped)
                return outcome;
            touched = [.. touched.Zip(run.replay.Touched, (a, b) => a | b)];
            written |= run.replay.Written;
        }
    }

    void IgnoreUntouched()
    {
        for (var thread = 0; thread < threads; thread++)
        {
            var ignore = new View();
            for (var atom = 0; atom < atoms; atom++)
                if (!replay.MayTouch(thread, atom))
                    ignore[atom] = 255;
            ignored[thread] = ignore.Oldest;
        }
    }

    Outcome Explore()
    {
        for (var thread = 0; thread < threads; thread++)
        {
            replay.IsRecording = thread == 0;
            roots[thread] = NewNode(thread, null, 0);
            replay.IsRecording = false;
            if (thread == 0)
                (atoms, plains) = (replay.Atoms, replay.Plains);
        }
        if ((isDotNet && atoms > State.MostAtoms) || plains > State.MostPlains)
            throw new InvalidOperationException($"too many cells: {atoms} atoms, {plains} plain");
        if (isDotNet)
            IgnoreUntouched();

        var now = new State(threads);
        var next = new State(threads);
        var packed = stackalloc byte[State.MostPacked];
        var item = stackalloc byte[State.MostPacked];
        var queue = new StateQueue();
        var endings = new List<int>();
        var seenEndings = new HashSet<string>();

        Begin(now);
        if (ErrorIn(now) is { } early)
            return new Outcome(early, [], 0);
        if (isDotNet)
            Forget(now);
        var length = now.Pack(packed, atoms, plains, isDotNet);
        states.Add(packed, length, -1, 0, out _);
        queue.Push(packed, length);

        for (var current = 0; queue.TryPop(item); current++)
        {
            now.Unpack(item, nodes, atoms, plains, isDotNet);
            var chooser = Array.FindIndex(now.Threads, node => node.Next.Kind == OpKind.Choose);
            var hasMoved = false;
            for (var thread = 0; thread < threads; thread++)
            {
                if (chooser >= 0 && thread != chooser)
                    continue;
                for (var choice = 0; ; choice++)
                {
                    next.CopyFrom(now, atoms, plains, isDotNet);
                    if (!TryStep(next, thread, choice))
                        break;
                    hasMoved = true;
                    if (Reach(next, current, (thread << 8) | choice) is { } failure)
                        return failure;
                }
                if (machine != Machine.X64 || chooser >= 0)
                    continue;
                next.CopyFrom(now, atoms, plains, isDotNet);
                if (!TryDrain(next, thread))
                    continue;
                hasMoved = true;
                if (Reach(next, current, (thread << 8) | Drain) is { } stuck)
                    return stuck;
            }
            if (!hasMoved)
            {
                if (ErrorAtEnd(now) is { } error)
                    return Failure(error, current, null);
                endings.Add(current);
                if (scenario.KeepsEndings)
                    seenEndings.Add(string.Join(",", now.Threads.Select(node => node.Value)));
            }
            if (states.Count > MostStates)
                throw new InvalidOperationException("too many states");
        }
        if (FindTrapped(endings) is { } trapped)
            return Failure("LIVELOCK: no run finishes from here", trapped, null);
        var outcome = new Outcome(null, [], states.Count);
        outcome.Endings.UnionWith(seenEndings);
        return outcome;

        Outcome? Reach(State reached, int from, int step)
        {
            if (ErrorIn(reached) is { } error)
                return Failure(error, from, step);
            if (isDotNet)
                Forget(reached);
            var size = reached.Pack(packed, atoms, plains, isDotNet);
            var index = states.Add(packed, size, from, step, out var isNew);
            if (isNew)
                queue.Push(packed, size);
            if (edges == edgeFrom.Length)
            {
                Array.Resize(ref edgeFrom, edges * 2);
                Array.Resize(ref edgeTo, edges * 2);
            }
            edgeFrom[edges] = from;
            edgeTo[edges++] = index;
            return null;
        }
    }

    Outcome Failure(string error, int at, int? lastStep)
    {
        var path = new List<int>();
        if (lastStep is { } last)
            path.Add(last);
        for (; states[at].Parent >= 0; at = states[at].Parent)
            path.Add(states[at].Step);
        path.Reverse();
        broken = null;
        log = [];
        var state = new State(threads);
        Begin(state);
        foreach (var step in path)
        {
            if (isDotNet)
                Forget(state);
            if ((step & 255) == Drain)
                TryDrain(state, step >> 8);
            else
                TryStep(state, step >> 8, step & 255);
        }
        return new Outcome(error, log, states.Count);
    }

    void Evaluate(int thread, Node node)
    {
        Replay.Current = replay;
        replay.Thread = thread;
        replay.Length = node.Depth;
        if (node.Depth >= replay.Feed.Length)
            throw new InvalidOperationException($"{scenario.Threads[thread]} runs too long");
        for (var at = node; at.Parent is { } parent; at = parent)
            replay.Feed[at.Depth - 1] = at.Result;
        replay.Restart();
        try
        {
            node.Value = scenario.Body(thread);
            node.Next = new Op { Kind = OpKind.Done };
        }
        catch (Unanswered)
        {
            node.Next = replay.Pending;
        }
        catch (Exception thrown)
        {
            node.Error =
                thrown is Violation
                    ? $"{scenario.Threads[thread]}: {thrown.Message}"
                    : $"{scenario.Threads[thread]} threw {thrown}";
            node.Next = new Op { Kind = OpKind.Done };
        }
    }

    Node NewNode(int thread, Node? parent, long result)
    {
        var node = new Node
        {
            Parent = parent,
            Result = result,
            Depth = parent is null ? 0 : parent.Depth + 1,
            Number = nodes.Count,
        };
        Evaluate(thread, node);
        node.SinceCheckpoint = replay.HasKey || parent is null ? 0 : parent.SinceCheckpoint + 1;
        if (node.SinceCheckpoint > LongestCall)
            node.Error = NeverReturns(thread);
        if (replay.HasKey && node.Error is null)
        {
            if (checkpoints.TryGetValue(replay.Key, out var known))
                return known.Next == node.Next
                    ? known
                    : throw new InvalidOperationException(
                        $"a checkpoint in {scenario.Threads[thread]} leaves out some of its state"
                    );
            checkpoints[replay.Key] = node;
        }
        nodes.Add(node);
        return node;
    }

    Node Child(int thread, Node node, long result)
    {
        if (node.Child(result) is { } known)
            return known;
        var child = NewNode(thread, node, result);
        node.AddChild(result, child);
        return child;
    }

    void Begin(State state)
    {
        for (var atom = 0; atom < atoms; atom++)
        {
            state.Memory[atom] = replay.AtomValues[atom];
            if (!isDotNet)
                continue;
            state.Counts[atom] = 1;
            state.Values[atom * State.MostValues] = replay.AtomValues[atom];
        }
        for (var thread = 0; thread < threads; thread++)
        {
            state.Views[thread] = View.Everything;
            state.Threads[thread] = roots[thread];
        }
        for (var thread = 0; thread < threads; thread++)
            RunLocal(state, thread);
    }

    void Advance(State state, int thread, long result, string note = "")
    {
        Log(thread, state.Threads[thread].Next, result, note);
        state.Threads[thread] = Child(thread, state.Threads[thread], result);
        RunLocal(state, thread);
    }

    // Steps no other thread can tell the order of are taken at once: plain accesses, whose races are found by their views, and x64 stores, which only enter the thread's own buffer.
    void RunLocal(State state, int thread)
    {
        for (var steps = 0; state.Threads[thread].Error is null; steps++)
        {
            var op = state.Threads[thread].Next;
            var result = 0L;
            if (op.Kind == OpKind.Load && !replay.MayChange(op.Location))
                result = replay.AtomValues[op.Location];
            else if (isDotNet)
            {
                if (op.Kind == OpKind.PlainLoad)
                    result = LoadPlain(state, thread, op.Location);
                else if (op.Kind == OpKind.PlainStore)
                    StorePlain(state, thread, op.Location, op.A);
                else
                    return;
            }
            else
            {
                if (machine != Machine.X64 || op.Kind is not (OpKind.PlainStore or OpKind.Store))
                    return;
                var used = state.BufferedCount[thread]++;
                if (used == State.MostBuffered)
                    throw new InvalidOperationException("a store buffer is too long");
                state.Buffered[(thread * State.MostBuffered) + used] = ((short)MemoryOf(op), op.A);
            }
            if (steps > LongestCall)
                broken = NeverReturns(thread);
            Log(thread, op, result, broken ?? "");
            if (broken is not null)
                return;
            state.Threads[thread] = Child(thread, state.Threads[thread], result);
        }
    }

    string NeverReturns(int thread) => $"{scenario.Threads[thread]}: one call never returns";

    static int MemoryOf(in Op op) => op.IsPlain ? State.MostCells + op.Location : op.Location;

    long LoadPlain(State state, int thread, int location)
    {
        if ((state.Views[thread].Writes >> location & 1) == 0)
            broken =
                $"RACE: {scenario.Threads[thread]} reads {replay.PlainNames[location]} without being ordered after its last write";
        var bit = ReaderBit(location, thread);
        for (var other = 0; other < threads; other++)
            if (other != thread)
                state.Views[other].Reads &= ~bit;
        for (var atom = 0; atom < atoms; atom++)
            foreach (ref var carried in CarriedBy(state, atom))
                carried.Reads &= ~bit;
        state.Views[thread].Reads |= bit;
        return state.Memory[State.MostCells + location];
    }

    void StorePlain(State state, int thread, int location, long value)
    {
        var mask = readerMasks[location];
        if ((state.Views[thread].Writes >> location & 1) == 0)
            broken =
                $"RACE: {scenario.Threads[thread]} writes {replay.PlainNames[location]} without being ordered after its last write";
        else if ((~state.Views[thread].Reads & mask) != 0)
            broken =
                $"RACE: {scenario.Threads[thread]} overwrites {replay.PlainNames[location]} while another thread may still read it";
        var bit = 1UL << location;
        for (var other = 0; other < threads; other++)
        {
            if (other != thread)
                state.Views[other].Writes &= ~bit;
            state.Views[other].Reads |= mask;
        }
        for (var atom = 0; atom < atoms; atom++)
            foreach (ref var carried in CarriedBy(state, atom))
                carried.Writes &= ~bit;
        state.Views[thread].Writes |= bit;
        state.Memory[State.MostCells + location] = value;
    }

    static Span<View> CarriedBy(State state, int atom) =>
        state.Carried.AsSpan(atom * State.MostValues, state.Counts[atom]);

    ulong ReaderBit(int location, int thread)
    {
        ref var bit = ref readerBits[(location * 4) + thread];
        if (bit < 0)
        {
            bit =
                readers < 64 ? readers++ : throw new InvalidOperationException("too many readers");
            readerMasks[location] |= 1UL << bit;
        }
        return 1UL << bit;
    }

    bool TryStep(State state, int thread, int choice)
    {
        var op = state.Threads[thread].Next;
        if (op.Kind == OpKind.Done)
            return false;
        if (op.Kind != OpKind.Choose)
            return isDotNet
                ? TryStepDotNet(state, thread, op, choice)
                : TryStepInOrder(state, thread, op, choice);
        if (choice >= op.A)
            return false;
        Advance(state, thread, choice);
        return true;
    }

    bool TryStepInOrder(State state, int thread, in Op op, int choice)
    {
        ref var memory = ref state.Memory[MemoryOf(op)];
        var value = memory;
        var isDrained = state.BufferedCount[thread] == 0;
        var isWaiting = op.Kind is OpKind.Wait or OpKind.TimedWait;
        var isLoad = op.Kind is OpKind.Load or OpKind.PlainLoad;
        if (!isLoad && !isDrained)
            return false;
        if (op.Kind == OpKind.TimedWait && choice-- == 0)
        {
            Advance(state, thread, 0, "timed out");
            return true;
        }
        if (choice > 0 || (isWaiting && value == 0))
            return false;
        var result = 0L;
        switch (op.Kind)
        {
            case OpKind.Load or OpKind.PlainLoad:
                result = Buffered(state, thread, MemoryOf(op)) ?? value;
                break;
            case OpKind.Store or OpKind.PlainStore or OpKind.Swap:
                memory = op.A;
                break;
            case OpKind.Exchange:
                memory = op.A;
                result = value;
                break;
            case OpKind.CompareExchange:
                if (value == op.B)
                    memory = op.A;
                result = value;
                break;
            case OpKind.Post:
                memory = 1;
                break;
            case OpKind.Wait or OpKind.TimedWait:
                memory = 0;
                result = 1;
                break;
        }
        Advance(state, thread, result);
        return true;
    }

    static long? Buffered(State state, int thread, int location)
    {
        for (var i = state.BufferedCount[thread] - 1; i >= 0; i--)
        {
            var (at, value) = state.Buffered[(thread * State.MostBuffered) + i];
            if (at == location)
                return value;
        }
        return null;
    }

    bool TryDrain(State state, int thread)
    {
        var count = state.BufferedCount[thread];
        if (count == 0)
            return false;
        var buffer = state.Buffered.AsSpan(thread * State.MostBuffered, count);
        var (location, value) = buffer[0];
        buffer[1..].CopyTo(buffer);
        state.BufferedCount[thread]--;
        state.Memory[location] = value;
        log?.Add($"{scenario.Threads[thread], -8} drains {NameOf(location)} = {value}");
        return true;
    }

    // An atom keeps its values in the order they took effect. A thread may read any from its view's oldest on, and may slip a store in before newer ones it has not seen.
    bool TryStepDotNet(State state, int thread, in Op op, int choice)
    {
        ref var view = ref state.Views[thread];
        var first = op.Location * State.MostValues;
        var count = state.Counts[op.Location];
        switch (op.Kind)
        {
            case OpKind.Fence:
                if (choice > 0)
                    return false;
                view.JoinOldest(state.Fences);
                state.Fences.Oldest = view.Oldest;
                Advance(state, thread, 0);
                return true;

            case OpKind.Load:
            {
                var at = count - 1 - choice;
                if (at < view[op.Location])
                    return false;
                view[op.Location] = (byte)at;
                if (op.Order != Order.Relaxed)
                    view.Join(state.Carried[first + at]);
                Advance(state, thread, state.Values[first + at], choice > 0 ? "an old value" : "");
                return true;
            }

            case OpKind.Store:
            {
                var at = (int)count;
                for (var left = choice; ; at--)
                {
                    if (at <= view[op.Location])
                        return false;
                    if ((at == count || !state.IsAttached[first + at]) && left-- == 0)
                        break;
                }
                Insert(state, op.Location, at, op.A, isAttached: false);
                view[op.Location] = (byte)at;
                if (op.Order != Order.Relaxed)
                    state.Carried[first + at] = view;
                else
                    state.Carried[first + at][op.Location] = (byte)at;
                Advance(state, thread, 0, at < count ? "slipped in before a newer value" : "");
                return true;
            }

            default:
                return TryExchangeDotNet(state, thread, op, choice);
        }
    }

    bool TryExchangeDotNet(State state, int thread, in Op op, int choice)
    {
        if (op.Kind == OpKind.TimedWait && choice-- == 0)
        {
            Advance(state, thread, 0, "timed out");
            return true;
        }
        ref var view = ref state.Views[thread];
        var before = view;
        // A semaphore promises only what a lock does: acquire and release, no fence.
        var isFence = op.Kind is not (OpKind.Post or OpKind.Wait or OpKind.TimedWait);
        if (isFence)
            view.JoinOldest(state.Fences);
        var first = op.Location * State.MostValues;
        var count = state.Counts[op.Location];
        var newestSeen = view[op.Location];
        var oldest = op.Kind == OpKind.CompareExchange ? before[op.Location] : newestSeen;
        for (var at = count - 1; at >= oldest; at--)
        {
            var value = state.Values[first + at];
            var writes = op.Kind switch
            {
                OpKind.CompareExchange => value == op.B,
                OpKind.Wait or OpKind.TimedWait => value != 0,
                _ => true,
            };
            if (!writes)
            {
                if (op.Kind != OpKind.CompareExchange || choice-- > 0)
                    continue;
                // One that loses is only an acquiring read: arm64's instruction gives no more.
                view = before;
                view[op.Location] = (byte)at;
                view.Join(state.Carried[first + at]);
                Advance(state, thread, value, "lost");
                return true;
            }
            var isTaken = at + 1 < count && state.IsAttached[first + at + 1];
            if (at < newestSeen || isTaken || choice-- > 0)
                continue;
            var carried = state.Carried[first + at];
            view.Join(carried);
            var stored = op.Kind switch
            {
                OpKind.Post => 1,
                OpKind.Wait or OpKind.TimedWait => 0,
                _ => op.A,
            };
            Insert(state, op.Location, at + 1, stored, isAttached: true);
            view[op.Location] = (byte)(at + 1);
            carried.Join(view);
            state.Carried[first + at + 1] = carried;
            if (isFence)
            {
                view.JoinOldest(state.Fences);
                state.Fences.Oldest = view.Oldest;
            }
            Advance(
                state,
                thread,
                op.Kind switch
                {
                    OpKind.Exchange or OpKind.CompareExchange => value,
                    OpKind.Wait or OpKind.TimedWait => 1,
                    _ => 0,
                }
            );
            return true;
        }
        view = before;
        return false;
    }

    void Insert(State state, int atom, int at, long value, bool isAttached)
    {
        var first = atom * State.MostValues;
        var count = state.Counts[atom]++;
        if (count == State.MostValues)
            throw new InvalidOperationException($"too many values of {replay.AtomNames[atom]}");
        for (var i = count; i > at; i--)
        {
            state.Values[first + i] = state.Values[first + i - 1];
            state.Carried[first + i] = state.Carried[first + i - 1];
            state.IsAttached[first + i] = state.IsAttached[first + i - 1];
        }
        state.Values[first + at] = value;
        state.Carried[first + at] = default;
        state.IsAttached[first + at] = isAttached;
        if (at == count)
            return;
        foreach (ref var view in state.Views.AsSpan())
            Shift(ref view);
        Shift(ref state.Fences);
        for (var other = 0; other < atoms; other++)
            foreach (ref var carried in CarriedBy(state, other))
                Shift(ref carried);

        void Shift(ref View view)
        {
            if (view[atom] >= at)
                view[atom]++;
        }
    }

    // Drops what no live thread can still tell apart, so that states equal from here on are one state.
    void Forget(State state)
    {
        var oldest = Vector256<byte>.AllBitsSet;
        var writes = ulong.MaxValue;
        var reads = ulong.MaxValue;
        for (var thread = 0; thread < threads; thread++)
        {
            if (state.Threads[thread].IsDone)
                continue;
            oldest = Vector256.Min(oldest, state.Views[thread].Oldest | ignored[thread]);
            writes &= state.Views[thread].Writes;
            reads &= state.Views[thread].Reads;
        }
        var shared = new View { Oldest = oldest };
        for (var atom = 0; atom < State.MostAtoms; atom++)
            shared[atom] =
                atom < atoms ? Math.Min(shared[atom], (byte)(state.Counts[atom] - 1)) : (byte)0;
        for (var thread = 0; thread < threads; thread++)
            if (state.Threads[thread].IsDone)
                state.Views[thread] = default;
            else
                Lower(ref state.Views[thread]);
        Lower(ref state.Fences);
        for (var atom = 0; atom < atoms; atom++)
        {
            var dropped = shared[atom];
            var first = atom * State.MostValues;
            var count = state.Counts[atom] - dropped;
            if (dropped > 0)
            {
                state.Values.AsSpan(first + dropped, count).CopyTo(state.Values.AsSpan(first));
                state.Carried.AsSpan(first + dropped, count).CopyTo(state.Carried.AsSpan(first));
                state
                    .IsAttached.AsSpan(first + dropped, count)
                    .CopyTo(state.IsAttached.AsSpan(first));
            }
            state.Counts[atom] = (byte)count;
            state.IsAttached[first] = false;
            foreach (ref var carried in CarriedBy(state, atom))
            {
                Lower(ref carried);
                carried.Writes &= ~writes;
                carried.Reads &= ~reads;
            }
        }

        void Lower(ref View view) =>
            view.Oldest = Vector256.SubtractSaturate(view.Oldest, shared.Oldest);
    }

    string? ErrorIn(State state)
    {
        if (broken is not null)
            return broken;
        foreach (var node in state.Threads)
            if (node.Error is not null)
                return node.Error;
        return null;
    }

    string? ErrorAtEnd(State state)
    {
        if (Array.TrueForAll(state.Threads, node => node.IsDone))
            return scenario.Final([.. state.Threads.Select(node => node.Value)], ValueOf);
        if (!scenario.MayRest)
            return "STUCK: "
                + string.Join(
                    "; ",
                    state.Threads.Select(
                        (node, thread) =>
                            scenario.Threads[thread]
                            + (
                                node.IsDone
                                    ? " finished"
                                    : $" waits for {NameOf(MemoryOf(node.Next))}"
                            )
                    )
                );
        var live = new object?[threads];
        var isDone = new bool[threads];
        for (var thread = 0; thread < threads; thread++)
        {
            Evaluate(thread, state.Threads[thread]);
            live[thread] = replay.Live;
            isDone[thread] = state.Threads[thread].IsDone;
        }
        return scenario.Rest(live, isDone);

        long ValueOf(string name)
        {
            var atom = replay.AtomNames.IndexOf(name);
            var plain = replay.PlainNames.IndexOf(name);
            if (atom < 0 && plain < 0)
                throw new InvalidOperationException($"no cell is named {name}");
            if (atom < 0)
                return state.Memory[State.MostCells + plain];
            return isDotNet
                ? state.Values[(atom * State.MostValues) + state.Counts[atom] - 1]
                : state.Memory[atom];
        }
    }

    int? FindTrapped(List<int> endings)
    {
        var count = states.Count;
        var starts = new int[count + 1];
        for (var i = 0; i < edges; i++)
            starts[edgeTo[i] + 1]++;
        for (var i = 0; i < count; i++)
            starts[i + 1] += starts[i];
        var fill = starts.AsSpan(0, count).ToArray();
        var sources = new int[edges];
        for (var i = 0; i < edges; i++)
            sources[fill[edgeTo[i]]++] = edgeFrom[i];
        var canEnd = new bool[count];
        var pending = new Stack<int>(endings);
        foreach (var ending in endings)
            canEnd[ending] = true;
        while (pending.TryPop(out var state))
            for (var i = starts[state]; i < starts[state + 1]; i++)
                if (!canEnd[sources[i]])
                {
                    canEnd[sources[i]] = true;
                    pending.Push(sources[i]);
                }
        var trapped = Array.IndexOf(canEnd, false);
        return trapped < 0 ? null : trapped;
    }

    string NameOf(int memory) =>
        memory >= State.MostCells
            ? replay.PlainNames[memory - State.MostCells]
            : replay.AtomNames[memory];

    void Log(int thread, in Op op, long result, string note)
    {
        if (log is null)
            return;
        var cell = op.Kind is OpKind.Fence or OpKind.Choose ? "" : NameOf(MemoryOf(op));
        var written = op.Kind is OpKind.CompareExchange ? $" {op.B} -> {op.A}" : $" {op.A}";
        var tail = note.Length > 0 ? $"  ({note})" : "";
        log.Add($"{scenario.Threads[thread], -8} {op.Kind} {cell}{written} gave {result}{tail}");
    }
}
