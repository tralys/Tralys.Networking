using Tralys.Networking.Boundary;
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
    const long OpenEvery = 2 * Micros.Second;
    const double Plenty = 1.5;
    const long AsksOftenFor = 20 * Micros.Second;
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
    long lookingSince;
    long reportedAt = -Micros.Never;
    long reportsFrom;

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

    // The token of any other id counts for nothing: once one is retired, anybody can have its token.
    public override bool IsReset(Route from, ReadOnlySpan<byte> packet) =>
        Find(from.Socket) is { } path && StatelessReset.Is(packet, path.Id.ResetToken);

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
        if (phase == Phase.Settled)
        {
            lookingSince = now;
            // A search may begin before the ids of the one before are replaced, and the last is for the last seconds.
            reportsFrom = ids.Spare == 1 ? now + Spacing(now, atLeast: 0) : now;
        }
        openAt = Math.Max(now, openedAt + Micros.Second);
        // A date and not a wait, or a device that reports without end would put it off each time.
        if (!HasPlenty(now))
            openAt = Math.Max(openAt, reportsFrom);
        phase = Phase.Looking;
        opened = 0;
        if (openAt <= now)
            OpenNext(now);
    }

    public override void OnTime(long smoothed, long now)
    {
        if (phase == Phase.Won && now >= wonAt + WinWait(smoothed))
        {
            History?.Note(Decision.PathLost);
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
        var roundTrip = Math.Max(1, now - sentAt);
        History?.Note(
            active.IsV6 ? Decision.MovedToV6 : Decision.MovedToV4,
            (int)(roundTrip / Micros.Millisecond)
        );
        return new PathMove(KeepsEstimates: false, roundTrip);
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
            askAt = phase == Phase.Dialling ? NextDial() : now + AskPause(now);
            packet = Full(On(path.Socket), null, Ask(path, now));
            return true;
        }
        packet = default;
        return false;
    }

    // At a steady pace, a day of reports would end the session for the packets sent in it.
    long AskPause(long now) =>
        now - reportedAt < AsksOftenFor
            ? AskEvery
            : NetTiming.RepeatsAfter(AskEvery, now - lookingSince);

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
            History?.Note(path.IsV6 ? Decision.OpenedOnV6 : Decision.OpenedOnV4);
            searched.Add(path);
            asking = path;
            askAt = openedAt = now;
            if (opened == 0)
                (reportedAt, reportsFrom) = (now, now + Spacing(now, atLeast: 0));
            while (searched.Count > MostSearched)
            {
                Leave(searched[0]);
                searched.RemoveAt(0);
            }
        }
        else
        {
            History?.Note(ids.Spare == 0 ? Decision.NoIdLeft : Decision.NoNetwork);
        }
        opened++;
        openAt = now + Pause(now);
    }

    long Pause(long now) =>
        opened > QuickOpens ? Math.Max(Spacing(now, atLeast: 1), OpenEvery)
        : HasPlenty(now) ? Micros.Second
        : Math.Max(Spacing(now, atLeast: 1), Micros.Second);

    // One more now, and those left still last to the end.
    bool HasPlenty(long now) =>
        ids.Spare * OpenEvery >= Left(now)
        || (ids.Spare > 1 && Growth(now, ids.Spare - 1) <= Plenty);

    // The last id goes in the last seconds: a session without any ends, though there is a network again.
    long Spacing(long now, double atLeast)
    {
        if (ids.Spare == 0)
            return Micros.Never;
        var wait = Looked(now) * Math.Max(atLeast, Growth(now, ids.Spare) - 1);
        return Math.Min((long)wait, Left(now) - (ids.Spare * OpenEvery));
    }

    // How many times as long the search has lasted at each socket as at the one before, when so many are to last to its end.
    double Growth(long now, int sockets) =>
        Math.Pow((Looked(now) + Left(now)) / (double)Looked(now), 1.0 / sockets);

    // The server gives up before this end does, and nothing is found after that.
    long Left(long now) => silence.GivesUpAt - NetTiming.ClientWaitsLonger - now;

    long Looked(long now) => Math.Max(Micros.Second, now - lookingSince);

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
