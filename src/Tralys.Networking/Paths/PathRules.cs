using System.Buffers.Binary;
using Tralys.Networking.Boundary;
using Tralys.Networking.Packets;

namespace Tralys.Networking.Paths;

// Where a packet goes or came from: the far address, and which of our own sockets carries it.
internal readonly record struct Route(NetAddress Remote, int Socket);

internal readonly record struct PathMove(
    bool KeepsEstimates,
    long FirstRoundTrip,
    bool IsFirst = false
);

internal readonly record struct ProbingPacket(
    Route Route,
    long? Response,
    long? Challenge,
    int Size
);

[FramePath]
internal abstract class PathRules(EntropySource entropy)
{
    const int MostResponses = 8;

    public History? History { get; set; }

    protected ChallengeBook Challenges { get; } = new(entropy);
    protected Queue<(Route To, long Data)> Responses { get; } = new();

    public abstract Route Active { get; }

    // False while nobody has answered from there yet: until then only probes may leave.
    public virtual bool IsProven => true;

    public virtual bool TryEndDial() => false;

    public virtual ulong? IdFor(Route route) => null;

    public virtual bool IsReset(Route from, ReadOnlySpan<byte> packet) => false;

    public abstract long Deadline(long smoothed);

    public abstract bool OwesProbe(long now);

    public abstract bool TryTake(long timeout, long now, out ProbingPacket packet);

    public virtual void OnTime(long smoothed, long now) { }

    public virtual void OnPacket(Route from, int bytes) { }

    public void OnChallenge(Route from, long data)
    {
        if (Responses.Count < MostResponses)
            Responses.Enqueue((from, data));
    }

    // The peer has our answer to its challenge.
    public virtual void OnAnswerHeard() { }

    public abstract PathMove? OnAnswer(long data, long timeout, long now);

    // The highest-numbered packet so far that was more than a probe.
    public virtual PathMove? OnNewest(Route from, long id, long timeout, long now) => null;

    public virtual PathMove? OnCopyOfNewest(Route from, long id, long timeout, long now) => null;

    // Also when the device says that its network changed, which it may say again before anything is heard.
    public virtual void OnSilent(long now) { }

    public virtual void OnHeard() { }

    // While a new path has answered but nothing sent on it is acknowledged, each ping also asks again.
    public virtual long? AskWithPing(long now) => null;

    // -1 for an id this end never gave out, or takes no more.
    public virtual long SequenceOf(ulong id) => -1;

    // Whether the peer is still to be told of an id: a server's new one, or one a client has done with.
    public abstract bool OwesId { get; }

    public abstract bool TryPutId(ref FrameWriter writer, out long sequence);

    public virtual void OnIdAcknowledged(long sequence) { }

    public abstract void OnIdLost(long sequence);

    public CloseCode? ReadNewId(ref FrameReader reader, long now)
    {
        if (
            !reader.TryRead(out var sequence)
            || !reader.TryRead(out var retirePriorTo)
            || !reader.TryRead(1, out var length)
            || length[0] is 0 or > 20
            || !reader.TryRead(length[0], out var value)
            || !reader.TryRead(StatelessReset.TokenSize, out var token)
        )
            return CloseCode.FrameEncoding;
        if (value.Length != ShortPacket.IdSize)
            return CloseCode.ProtocolViolation;
        var id = new PathId(
            sequence,
            BinaryPrimitives.ReadUInt64BigEndian(value),
            BinaryPrimitives.ReadUInt128BigEndian(token)
        );
        return OnNewId(id, retirePriorTo, now);
    }

    public CloseCode? ReadRetired(ref FrameReader reader, long usedByThisPacket) =>
        reader.TryRead(out var sequence)
            ? OnRetired(sequence, usedByThisPacket)
            : CloseCode.FrameEncoding;

    // A server gives ids out and takes none, and a client the other way round.
    protected virtual CloseCode? OnNewId(PathId id, long retirePriorTo, long now) =>
        CloseCode.ProtocolViolation;

    protected virtual CloseCode? OnRetired(long sequence, long usedByThisPacket) =>
        CloseCode.ProtocolViolation;

    // Packets under these ids find no session any more.
    public virtual void ReleaseIds() { }
}
