using Tralys.Networking.Packets;

namespace Tralys.Networking.Paths;

internal interface IClientSockets
{
    // False when the device has no network for that family.
    bool TryOpen(bool isV6, out int socket);

    void Close(int socket);
}

// Where a client sends. While it dials it asks through its first socket until the path is proven both ways. Once silent it opens socket after socket, asks through each, and moves to the first that answers.
[FramePath]
internal sealed class ClientPaths : PathRules
{
    const int MostSearched = 4;
    const long AskEvery = 250 * Micros.Millisecond;
    const int WinWaitRoundTrips = 4;
    const int QuickOpens = 2;
    const int FewIds = 4;
    const long DialEvery = 500 * Micros.Millisecond;
    public const long DialsFor = 3 * Micros.Second;

    readonly IClientSockets sockets;
    readonly HeldIds ids;
    readonly SilenceMeter silence;
    readonly List<Path> searched = [];
    Path active;
    Path? asking;
    Phase phase;
    readonly long dialsFrom;
    int dialed;
    bool isAnswered;
    bool isAnswerHeard;
    long askAt = Micros.Never;
    long openAt = Micros.Never;
    long wonAt;
    int opened;
    long openedAt = -Micros.Never;

    enum Phase
    {
        Settled,
        Dialling,
        Looking,
        Won,
    }

    readonly record struct Path(int Socket, bool IsV6, PathId Id);

    public ClientPaths(
        IClientSockets sockets,
        HeldIds ids,
        SilenceMeter silence,
        int socket,
        bool isV6,
        EntropySource entropy,
        long? dialsFrom = null
    )
        : base(entropy)
    {
        this.sockets = sockets;
        this.ids = ids;
        this.silence = silence;
        active = ids.TryTake(out var id)
            ? new Path(socket, isV6, id)
            : throw new ArgumentException("the server issued no connection id", nameof(ids));
        if (dialsFrom is not { } began)
            return;
        this.dialsFrom = askAt = began;
        phase = Phase.Dialling;
        asking = active;
    }

    static ReadOnlySpan<int> FirstAsks => [0, 100, 300, 700];

    public override bool TryEndDial()
    {
        if (!isAnswered || !isAnswerHeard)
            return false;
        phase = Phase.Settled;
        asking = null;
        askAt = Micros.Never;
        return true;
    }

    public override Route Active => On(active.Socket);
    public override bool IsProven => phase != Phase.Dialling || isAnswered;
    public override bool OwesId => ids.OwesRetirement;

    public override ulong? IdFor(Route route) => Find(route.Socket)?.Id.Value;

    public override long Deadline(long smoothed) =>
        phase switch
        {
            Phase.Dialling => askAt,
            Phase.Looking => Math.Min(askAt, openAt),
            Phase.Won => wonAt + WinWait(smoothed),
            _ => Micros.Never,
        };

    public override bool OwesProbe(long now) =>
        Responses.Count > 0 || (asking is not null && now >= askAt);

    // A device that flaps opens one socket a second at most.
    public override void OnSilent(long now)
    {
        phase = Phase.Looking;
        opened = 0;
        openAt = Math.Max(now, openedAt + Pause(now));
        if (openAt == now)
            OpenNext(now);
    }

    public override void OnTime(long smoothed, long now)
    {
        if (phase == Phase.Won && now >= wonAt + WinWait(smoothed))
        {
            phase = Phase.Looking;
            OpenNext(now);
        }
        else if (phase == Phase.Looking && now >= openAt)
        {
            OpenNext(now);
        }
    }

    public override void OnAnswerHeard() => isAnswerHeard = true;

    public override long? AskWithPing(long now) => phase == Phase.Won ? Ask(active, now) : null;

    long Ask(Path path, long now) => Challenges.Add(On(path.Socket), isFull: true, now);

    public override PathMove? OnAnswer(long data, long timeout, long now)
    {
        if (!Challenges.TryAnswer(data, out var asked, out var sentAt, out _))
            return null;
        if (phase == Phase.Dialling && !isAnswered)
        {
            isAnswered = true;
            return new PathMove(false, Math.Max(1, now - sentAt), IsFirst: true);
        }
        var index = IndexOf(asked.Socket);
        if (phase != Phase.Looking || index < 0)
            return null;
        (active, searched[index]) = (searched[index], active);
        phase = Phase.Won;
        wonAt = now;
        asking = null;
        askAt = openAt = Micros.Never;
        return new PathMove(KeepsEstimates: false, FirstRoundTrip: Math.Max(1, now - sentAt));
    }

    // Something sent on the path in use was acknowledged, so the others and their ids are done with.
    public override void OnHeard()
    {
        if (phase is Phase.Settled or Phase.Dialling)
            return;
        phase = Phase.Settled;
        asking = null;
        askAt = openAt = Micros.Never;
        foreach (var path in searched)
            Leave(path);
        searched.Clear();
    }

    public override bool TryPutId(ref FrameWriter writer, out long sequence)
    {
        if (!ids.TryTakeRetired(out sequence))
            return false;
        writer.Put(FrameType.RetireConnectionId);
        writer.Put(sequence);
        return true;
    }

    public override void OnIdAcknowledged(long sequence) => ids.OnRetired(sequence);

    public override void OnIdLost(long sequence) => ids.OnRetirementLost(sequence);

    protected override CloseCode? OnNewId(PathId id, long retirePriorTo, long now)
    {
        var error = ids.Add(id, retirePriorTo);
        if (retirePriorTo > 0)
            LeaveRetired();
        // With more ids the next socket need not wait as long.
        if (phase == Phase.Looking)
            openAt = Math.Min(openAt, Math.Max(now, openedAt + Pause(now)));
        return error;
    }

    void LeaveRetired()
    {
        if (TryRenew(active, out var renewed))
            active = renewed;
        for (var i = searched.Count - 1; i >= 0; i--)
        {
            if (searched[i].Id.Sequence >= ids.RetiredBelow)
                continue;
            if (TryRenew(searched[i], out renewed))
            {
                searched[i] = renewed;
                continue;
            }
            Leave(searched[i]);
            searched.RemoveAt(i);
        }
        if (asking is { } path && (asking = Find(path.Socket)) is null)
            askAt = Micros.Never;
    }

    bool TryRenew(Path path, out Path renewed)
    {
        renewed = path;
        if (path.Id.Sequence >= ids.RetiredBelow || !ids.TryTake(out var id))
            return false;
        ids.Retire(path.Id);
        renewed = path with { Id = id };
        return true;
    }

    public override bool TryTake(long timeout, long now, out ProbingPacket packet)
    {
        while (Responses.TryDequeue(out var response))
        {
            if (Find(response.To.Socket) is null)
                continue;
            packet = Full(response.To, response.Data, null);
            return true;
        }
        if (asking is { } path && now >= askAt)
        {
            askAt = phase == Phase.Dialling ? NextDial() : now + AskEvery;
            packet = Full(On(path.Socket), null, Ask(path, now));
            return true;
        }
        packet = default;
        return false;
    }

    long NextDial()
    {
        dialed++;
        var after =
            dialed < FirstAsks.Length
                ? FirstAsks[dialed] * Micros.Millisecond
                : (FirstAsks[^1] * Micros.Millisecond)
                    + ((dialed - FirstAsks.Length + 1) * DialEvery);
        return after < DialsFor ? dialsFrom + after : Micros.Never;
    }

    // Each socket talks to one address only.
    static Route On(int socket) => new(default, socket);

    static ProbingPacket Full(Route route, long? response, long? challenge) =>
        new(route, response, challenge, ShortPacket.Datagram);

    static long WinWait(long smoothed) => NetTiming.SilentAfter(smoothed, WinWaitRoundTrips);

    void OpenNext(long now)
    {
        var last = asking ?? active;
        var isV6 = opened == 0 ? last.IsV6 : !last.IsV6;
        if (TryOpen(isV6, out var path) || TryOpen(!isV6, out path))
        {
            searched.Add(path);
            asking = path;
            askAt = openedAt = now;
            while (searched.Count > MostSearched)
            {
                Leave(searched[0]);
                searched.RemoveAt(0);
            }
        }
        opened++;
        openAt = now + Pause(now);
    }

    long Pause(long now) => Math.Max(Spacing(now), (opened <= QuickOpens ? 1 : 2) * Micros.Second);

    // The last few ids last until the session is given up, or a device that flaps may have none for the network it settles on. Without any it only waits for more.
    long Spacing(long now) =>
        ids.Spare is 0 or >= FewIds
            ? Micros.Second
            : Math.Max(Micros.Second, (silence.GivesUpAt - now) / (ids.Spare + 1));

    bool TryOpen(bool isV6, out Path path)
    {
        path = default;
        if (!sockets.TryOpen(isV6, out var socket))
            return false;
        if (!ids.TryTake(out var id))
        {
            sockets.Close(socket);
            return false;
        }
        path = new Path(socket, isV6, id);
        return true;
    }

    void Leave(Path path)
    {
        sockets.Close(path.Socket);
        ids.Retire(path.Id);
    }

    Path? Find(int socket)
    {
        if (socket == active.Socket)
            return active;
        var index = IndexOf(socket);
        return index < 0 ? null : searched[index];
    }

    int IndexOf(int socket)
    {
        for (var i = 0; i < searched.Count; i++)
            if (searched[i].Socket == socket)
                return i;
        return -1;
    }
}
