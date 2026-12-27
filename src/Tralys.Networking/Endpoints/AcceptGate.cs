using Tralys.Networking.Paths;

namespace Tralys.Networking.Endpoints;

// One client's place at the gate, from its first byte until its link is gone. While it is logged in it takes nobody else's.
internal sealed class Admission(AcceptGate gate, NetAddress address, long enteredAt)
{
    public enum Stage
    {
        Entered,
        Seated,
        Greeted,
        LoggedIn,

        // Still one of those that have not said hello.
        OverUngreeted,
        Over,
        Gone,
    }

    long heardAt;
    RunningClock? clock;
    volatile Stage at = Stage.Gone;

    public NetAddress Address { get; } = address;
    public long EnteredAt { get; } = enteredAt;
    public bool HasSpoken => Volatile.Read(ref heardAt) != 0;

    // By its worker's clock, or what waits unread after a pause of ours would count as silence.
    public TimeSpan Waits =>
        clock is null
            ? gate.Since(Volatile.Read(ref heardAt))
            : TimeSpan.FromMicroseconds(clock.Now - Volatile.Read(ref heardAt));

    // Only the gate changes it, under its lock. Any thread may ask.
    public Stage At
    {
        get => at;
        set => at = value;
    }

    public bool HasLeft => at == Stage.Gone;

    // From EndedAt on it holds the place only while its goodbye is on the way.
    public bool IsOver => at is Stage.OverUngreeted or Stage.Over;
    public long EndedAt { get; set; }

    // Its hello has not been read in full.
    public bool IsHandshaking => at is Stage.Entered or Stage.Seated or Stage.OverUngreeted;

    // It counts as one of the server's connections.
    public bool IsSeated => at is Stage.Seated or Stage.Greeted or Stage.LoggedIn;

    public bool HasPlace => at is not (Stage.LoggedIn or Stage.Gone);

    // Ends whatever holds the place. Called on another client's thread, and touched under the gate's lock alone.
    public Action? Evict { get; set; }

    // 0 stands for "nothing heard yet".
    public void Hear() => Volatile.Write(ref heardAt, Math.Max(1, clock?.Now ?? gate.Now));

    // From now on `evict` ends whatever holds the place. False when a newcomer already has it: then `evict` is not called.
    public bool TryHandOver(Action evict, RunningClock? clock = null) =>
        gate.TryHandOver(this, evict, clock);

    // Under the gate's lock.
    public void HandOver(Action evict, RunningClock? clock)
    {
        Evict = evict;
        if (clock is null)
            return;
        this.clock = clock;
        Hear();
    }

    public void EndHandshake() => gate.EndHandshake(this);

    public void Admit() => gate.Admit(this);

    public void EndSession() => gate.EndSession(this);

    public void Leave() => gate.Leave(this);

    // Leaves, and is counted among those turned away.
    public void TurnAway() => gate.TurnAway(this);
}

// Who may still come in while places are few (H4). A full one is given to the newcomer only when somebody in it shows no sign of being a client.
internal sealed class AcceptGate(
    GateLimits handshaking,
    GateLimits waiting,
    int mostSeats,
    Counters counters,
    TimeProvider time
)
{
    // Longer than a client is quiet while it tries UDP, and a round trip.
    static readonly TimeSpan longWait = TimeSpan.FromMicroseconds(
        ClientPaths.DialsFor + Micros.Second
    );

    readonly Lock gate = new();
    readonly HashSet<Admission> all = [];
    int shaking;
    int seated;
    int over;
    readonly Dictionary<NetAddress, HashSet<Admission>> bySubscriber = [];
    readonly Dictionary<NetAddress, HashSet<Admission>> byNetwork = [];

    public long Now => time.GetTimestamp();

    public TimeSpan Since(long then) => time.GetElapsedTime(then);

    // Those that are over are not counted: they make room for whoever comes.
    public int Count
    {
        get
        {
            lock (gate)
                return all.Count - over;
        }
    }

    public int Held
    {
        get
        {
            lock (gate)
                return all.Count;
        }
    }

    public int Seated
    {
        get
        {
            lock (gate)
                return seated;
        }
    }

    // `evict` ends whoever enters, from the moment it has. One that has said something already is no longer silent.
    public Admission? TryEnter(NetAddress address, Action? evict = null, bool hasSpoken = false)
    {
        var admission = new Admission(this, address, Now) { Evict = evict };
        if (hasSpoken)
            admission.Hear();
        var hasEntered = Change(
            evicted => TryMakeRoom(address, evicted),
            () => Move(admission, Admission.Stage.Entered)
        );
        if (hasEntered)
            return admission;
        counters.Add(Counted.TurnedAway);
        return null;
    }

    // Counts `newcomer` among the connections. With none to spare, one that shows no sign of being a client goes first.
    public bool TrySeat(Admission newcomer)
    {
        var isSeated = Change(
            evicted =>
                !newcomer.HasLeft
                && (seated < mostSeats || TryFind(all.Where(static one => one.IsSeated), evicted)),
            () => Move(newcomer, Admission.Stage.Seated)
        );
        if (!isSeated)
            newcomer.TurnAway();
        return isSeated;
    }

    public bool TryHandOver(Admission admission, Action evict, RunningClock? clock)
    {
        lock (gate)
        {
            if (admission.HasLeft)
                return false;
            admission.HandOver(evict, clock);
            return true;
        }
    }

    public void EndHandshake(Admission admission)
    {
        lock (gate)
            if (admission.At < Admission.Stage.Greeted)
                Move(admission, Admission.Stage.Greeted);
    }

    public void Admit(Admission admission)
    {
        lock (gate)
            if (admission.At < Admission.Stage.LoggedIn)
                Move(admission, Admission.Stage.LoggedIn);
    }

    // What it leaves behind takes a place again, but nobody's who is still there. Of those that are over an address keeps no more than its share, and the one that ended first goes.
    public void EndSession(Admission admission) =>
        Change(evicted =>
        {
            if (admission.IsOver || admission.HasLeft)
                return true;
            admission.EndedAt = Now;
            Move(
                admission,
                admission.IsHandshaking ? Admission.Stage.OverUngreeted : Admission.Stage.Over
            );
            var subscriber = bySubscriber[admission.Address.ToSubscriber()];
            var network = byNetwork[admission.Address.ToNetwork()];
            if (subscriber.Count(static one => one.IsOver) > waiting.PerSubscriber)
                TryFind(subscriber, evicted);
            else if (network.Count(static one => one.IsOver) > waiting.PerNetwork)
                TryFind(network, evicted);
            else if (all.Count > waiting.InAll)
                TryFind(all, evicted);
            return true;
        });

    public void Leave(Admission admission)
    {
        lock (gate)
            Move(admission, Admission.Stage.Gone);
    }

    public void TurnAway(Admission admission)
    {
        lock (gate)
            PutOut(admission);
    }

    // `decide` names whoever has to go, and `then` comes once they have. When it answers false, nobody goes.
    bool Change(Func<List<Admission>, bool> decide, Action? then = null)
    {
        var evicted = new List<Admission>();
        List<Action?> evictions;
        lock (gate)
        {
            if (!decide(evicted))
                return false;
            evicted.ForEach(PutOut);
            then?.Invoke();
            // Taken while the lock is held: whoever a place is handed over to after that finds it gone.
            evictions = evicted.ConvertAll(static one => one.Evict);
        }
        evictions.ForEach(static evict => evict?.Invoke());
        return true;
    }

    void PutOut(Admission admission)
    {
        if (!(admission.IsOver || admission.HasLeft))
            counters.Add(Counted.TurnedAway);
        Move(admission, Admission.Stage.Gone);
    }

    void Move(Admission admission, Admission.Stage to)
    {
        var (wasShaking, wasSeated, wasOver, hadPlace) = (
            admission.IsHandshaking,
            admission.IsSeated,
            admission.IsOver,
            admission.HasPlace
        );
        admission.At = to;
        shaking += (admission.IsHandshaking ? 1 : 0) - (wasShaking ? 1 : 0);
        seated += (admission.IsSeated ? 1 : 0) - (wasSeated ? 1 : 0);
        over += (admission.IsOver ? 1 : 0) - (wasOver ? 1 : 0);
        if (admission.HasPlace == hadPlace)
            return;
        if (hadPlace)
        {
            all.Remove(admission);
            Part(bySubscriber, admission.Address.ToSubscriber(), admission);
            Part(byNetwork, admission.Address.ToNetwork(), admission);
        }
        else
        {
            all.Add(admission);
            Join(bySubscriber, admission.Address.ToSubscriber(), admission);
            Join(byNetwork, admission.Address.ToNetwork(), admission);
        }
    }

    bool TryMakeRoom(NetAddress address, List<Admission> evicted)
    {
        var subscriber = bySubscriber.GetValueOrDefault(address.ToSubscriber());
        var network = byNetwork.GetValueOrDefault(address.ToNetwork());
        // Half of all places go to whoever comes. A flood then holds many, and somebody at its address has time to speak before the oldest silent one is let go of.
        var isShaken = shaking >= handshaking.InAll / 2;
        // Those that are over may be kept for a day, and give way at once.
        var isShort = all.Count - over >= waiting.InAll / 2;
        return TryFindRoom(
                subscriber,
                isShaken ? handshaking.PerSubscriber : int.MaxValue,
                isShort ? waiting.PerSubscriber : int.MaxValue,
                evicted
            )
            && TryFindRoom(
                network,
                isShaken ? handshaking.PerNetwork : int.MaxValue,
                isShort ? waiting.PerNetwork : int.MaxValue,
                evicted
            )
            && TryFindRoom(all, handshaking.InAll, waiting.InAll, evicted);
    }

    // One for one: whoever holds more than its share since there was room for it is not emptied at once. Each group lies within the next, so whoever goes from one makes way in the others too.
    static bool TryFindRoom(
        HashSet<Admission>? members,
        int mostHandshaking,
        int most,
        List<Admission> evicted
    )
    {
        if (members is null || members.Count < Math.Min(most, mostHandshaking))
            return true;
        if (
            members.Count(static one => one.IsHandshaking) >= mostHandshaking
            && !evicted.Exists(static one => one.IsHandshaking)
            && !TryFind(members.Where(static one => one.IsHandshaking), evicted)
        )
            return false;
        return members.Count < most || evicted.Count > 0 || TryFind(members, evicted);
    }

    static bool TryFind(IEnumerable<Admission> from, List<Admission> evicted)
    {
        Admission? over = null;
        Admission? silent = null;
        Admission? slow = null;
        var longest = longWait;
        foreach (var one in from)
            if (one.IsOver)
                over = over is null || one.EndedAt < over.EndedAt ? one : over;
            else if (!one.HasSpoken)
                silent = silent is null || one.EnteredAt < silent.EnteredAt ? one : silent;
            else if (one.Waits is var waits && waits > longest)
                (slow, longest) = (one, waits);
        if ((over ?? silent ?? slow) is not { } worst)
            return false;
        evicted.Add(worst);
        return true;
    }

    static void Join(
        Dictionary<NetAddress, HashSet<Admission>> groups,
        NetAddress key,
        Admission admission
    )
    {
        if (!groups.TryGetValue(key, out var members))
            groups[key] = members = [];
        members.Add(admission);
    }

    static void Part(
        Dictionary<NetAddress, HashSet<Admission>> groups,
        NetAddress key,
        Admission admission
    )
    {
        if (
            groups.TryGetValue(key, out var members)
            && members.Remove(admission)
            && members.Count == 0
        )
            groups.Remove(key);
    }
}
