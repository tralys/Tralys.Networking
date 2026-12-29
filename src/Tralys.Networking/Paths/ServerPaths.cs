using System.Buffers.Binary;
using Tralys.Networking.Boundary;
using Tralys.Networking.Packets;
using Tralys.Networking.Speed;

namespace Tralys.Networking.Paths;

// Where a server sends. It moves only to an address that has answered at full size, and back when a copy gives an attacker away.
[FramePath]
internal sealed class ServerPaths : PathRules
{
    const int MostPaths = 8;
    const int Amplification = 3;
    const int SmallestProbe = 64;
    const long FirstRetry = Micros.Second;
    const int MostDoublings = 8;
    const int TimeoutsUntilGivenUp = 3;
    const int MovesPerSecond = 3;

    readonly List<Path> paths = [];
    readonly IssuedIds ids;
    readonly long[] movedAt = [-Micros.Never, -Micros.Never, -Micros.Never];
    Route active;
    Route newest;
    bool isProven;
    long newestId = -1;

    // Where the id in use was first accepted. A copy can only ever be proven from there.
    Route home;
    long homeId = -1;
    bool isHeldHome;
    bool isSilent;
    int moves;
    long packets;

    sealed class Path(Route route)
    {
        public Route Route { get; } = route;
        public bool IsProven;
        public bool IsLimited = true;
        public long Credit;
        public long ChallengeAt = Micros.Never;
        public long GivesUpAt = Micros.Never;
        public long FirstWait;
        public int Tries;
        public long RoundTrip;
        public long HeardLast;
    }

    // Without a first route the first packet names it, and answering from there proves it.
    public ServerPaths(Route? first, IssuedIds ids, EntropySource entropy)
        : base(entropy)
    {
        this.ids = ids;
        if (first is not { } known)
            return;
        active = newest = known;
        isProven = true;
        paths.Add(new Path(known) { IsProven = true, IsLimited = false });
    }

    public override bool IsProven => isProven;

    public override Route Active => active;

    public override bool OwesId => ids.OwesIds;

    public override long Deadline(long smoothed)
    {
        var at = Micros.Never;
        foreach (var path in paths)
            if (CanSend(path, SmallestProbe))
                at = Math.Min(at, Math.Min(path.ChallengeAt, path.GivesUpAt));
        return at;
    }

    public override bool OwesProbe(long now)
    {
        if (Responses.Count > 0)
            return true;
        foreach (var path in paths)
            if (now >= path.ChallengeAt && CanSend(path, SmallestProbe))
                return true;
        return false;
    }

    public override void OnPacket(Route from, int bytes)
    {
        var path = FindOrAdd(from);
        path.HeardLast = ++packets;
        if (path.IsLimited)
            path.Credit += Amplification * bytes;
    }

    public override PathMove? OnNewest(Route from, long id, long timeout, long now)
    {
        if (isHeldHome && id == homeId && from != home)
        {
            History?.Note(Decision.CopyRefused);
            return null;
        }
        (newest, newestId) = (from, id);
        if (from == active)
        {
            Settle(from, id);
            return null;
        }
        var path = FindOrAdd(from);
        if (path.IsProven)
            return TryMove(from, timeout, now);
        if (path.GivesUpAt == Micros.Never || now >= path.GivesUpAt)
            Ask(path, timeout, now);
        return null;
    }

    public override PathMove? OnAnswer(long data, long timeout, long now)
    {
        if (!Challenges.TryAnswer(data, out var route, out var sentAt, out var isFull))
            return null;
        var path = FindOrAdd(route);
        path.IsLimited = false;
        if (!isFull)
        {
            Ask(path, timeout, now);
            return null;
        }
        path.IsProven = true;
        path.RoundTrip = Math.Max(1, now - sentAt);
        path.ChallengeAt = path.GivesUpAt = Micros.Never;
        if (!isProven)
        {
            isProven = true;
            active = route;
            return new PathMove(false, path.RoundTrip, IsFirst: true);
        }
        // The answer may arrive after the newest packet, and the next one may be seconds away.
        return route == newest && route != active ? TryMove(route, timeout, now) : null;
    }

    // A second copy of the newest packet, from where its id was first used: the first copy came from someone else.
    public override PathMove? OnCopyOfNewest(Route from, long id, long timeout, long now)
    {
        if (id != homeId || from != home || from == active || !FindOrAdd(from).IsProven)
            return null;
        isHeldHome = true;
        newest = home;
        History?.Note(Decision.CopyFound);
        return Move(home, timeout, now);
    }

    // The client may have nothing to send, and then only an answer tells that it has moved.
    public override void OnSilent(long now)
    {
        isSilent = true;
        if (Find(newest) is not { ChallengeAt: Micros.Never } path || !IsLastHope(path))
            return;
        path.Tries = 0;
        path.ChallengeAt = now;
    }

    public override void OnHeard() => isSilent = false;

    public override bool TryTake(long timeout, long now, out ProbingPacket packet)
    {
        while (Responses.TryDequeue(out var response))
        {
            if (Find(response.To) is not { } path || !CanSend(path, SmallestProbe))
                continue;
            var asks = !path.IsProven;
            packet = Spend(path, response.Data, asks, timeout, now);
            return true;
        }
        foreach (var path in paths)
        {
            if (now >= path.GivesUpAt)
            {
                path.GivesUpAt = Micros.Never;
                if (path.Route == newest && !path.IsProven)
                    History?.Note(Decision.NeverAnswered);
            }
            if (path.GivesUpAt == Micros.Never && !IsLastHope(path))
                path.ChallengeAt = Micros.Never;
            if (now < path.ChallengeAt || !CanSend(path, SmallestProbe))
                continue;
            packet = Spend(path, null, asks: true, timeout, now);
            return true;
        }
        packet = default;
        return false;
    }

    public override long SequenceOf(ulong id) => ids.SequenceOf(id);

    public override bool TryPutId(ref FrameWriter writer, out long sequence)
    {
        sequence = -1;
        if (!ids.TryTakeNew(out var id))
            return false;
        sequence = id.Sequence;
        writer.Put(FrameType.NewConnectionId);
        writer.Put(id.Sequence);
        writer.Put((byte)0);
        writer.Put((byte)ShortPacket.IdSize);
        writer.PutFixed((long)id.Value);
        BinaryPrimitives.WriteUInt128BigEndian(
            writer.Take(StatelessReset.TokenSize),
            id.ResetToken
        );
        return true;
    }

    public override void OnIdLost(long sequence) => ids.OnNewLost(sequence);

    protected override CloseCode? OnRetired(long sequence, long usedByThisPacket) =>
        ids.Retire(sequence, usedByThisPacket);

    public override void ReleaseIds() => ids.RemoveAll();

    ProbingPacket Spend(Path path, long? response, bool asks, long timeout, long now)
    {
        var size = ShortPacket.Datagram;
        if (path.IsLimited)
        {
            size = (int)Math.Min(size, path.Credit);
            path.Credit -= size;
        }
        long? challenge = null;
        if (asks)
        {
            if (path.ChallengeAt == Micros.Never)
                Ask(path, timeout, now);
            challenge = Challenges.Add(path.Route, size == ShortPacket.Datagram, now);
            path.ChallengeAt = now + NextWait(path);
        }
        return new ProbingPacket(path.Route, response, challenge, size);
    }

    static long NextWait(Path path) => path.FirstWait << Math.Min(path.Tries++, MostDoublings);

    // `timeout` is that of the path in use until now, and nothing is known yet of one to another host.
    long WaitFor(Path path, long timeout) =>
        path.IsProven ? Math.Max(timeout, FirstRetry)
        : path.Route.Remote.IsSameHost(active.Remote) ? timeout
        : FirstRetry;

    // Nobody is heard at the address in use, and the newest packet came from this one.
    bool IsLastHope(Path path) => isSilent && !path.IsProven && path.Route == newest;

    static bool CanSend(Path path, int bytes) => !path.IsLimited || path.Credit >= bytes;

    void Ask(Path path, long timeout, long now)
    {
        path.Tries = 0;
        path.FirstWait = WaitFor(path, timeout);
        path.ChallengeAt = now;
        path.GivesUpAt = now + (TimeoutsUntilGivenUp * Math.Max(timeout, FirstRetry));
    }

    PathMove? TryMove(Route to, long timeout, long now)
    {
        ref var oldest = ref movedAt[moves % MovesPerSecond];
        if (now - oldest < Micros.Second)
        {
            History?.Note(Decision.MovesTooOften);
            return null;
        }
        oldest = now;
        History?.Note(
            to.Remote.IsSameHost(active.Remote) ? Decision.FollowedToPort
            : to.Remote.IsV4 ? Decision.FollowedToV4
            : Decision.FollowedToV6
        );
        moves++;
        Settle(to, newestId);
        return Move(to, timeout, now);
    }

    // A client uses a new id on each new path, so an id seen elsewhere later is a copy, or a router that changed its mapping.
    void Settle(Route at, long id)
    {
        if (id == homeId)
            return;
        (home, homeId) = (at, id);
        isHeldHome = false;
    }

    // The old address is asked too: a client that never moved answers from there with a newer packet, and is followed back.
    PathMove Move(Route to, long timeout, long now)
    {
        var left = active;
        active = to;
        Ask(FindOrAdd(left), timeout, now);
        // An answer that was held up says little of the path, and would put off the first timeout there.
        return new PathMove(
            KeepsEstimates: left.Remote.IsSameHost(to.Remote),
            FirstRoundTrip: Math.Min(FindOrAdd(to).RoundTrip, RoundTrip.Initial)
        );
    }

    Path? Find(Route route)
    {
        foreach (var path in paths)
            if (path.Route == route)
                return path;
        return null;
    }

    Path FindOrAdd(Route route)
    {
        if (Find(route) is { } known)
            return known;
        if (paths.Count == MostPaths)
            paths.RemoveAt(FindSpare());
        if (isProven)
            History?.Note(Decision.SeenElsewhere);
        var added = new Path(route);
        paths.Add(added);
        return added;
    }

    // The one heard longest ago. While a client looks for a way it is heard from two addresses at once, and one must not push out the other.
    int FindSpare()
    {
        var spare = -1;
        for (var i = 0; i < paths.Count; i++)
        {
            var route = paths[i].Route;
            if (route == active || route == home || route == newest)
                continue;
            if (spare < 0 || paths[i].HeardLast < paths[spare].HeardLast)
                spare = i;
        }
        return spare;
    }
}
