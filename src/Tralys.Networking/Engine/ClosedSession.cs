using System.Numerics;
using Tralys.Networking.Packets;
using Tralys.Networking.Paths;

namespace Tralys.Networking.Engine;

internal sealed record ClosedSetup
{
    public required PacketSealer Sealer { get; init; }
    public required PacketOpener Opener { get; init; }
    public required PathRules Paths { get; init; }
    public required CloseCode Reason { get; init; }
    public required long NextNumber { get; init; }
    public required bool IsServer { get; init; }
    public required long Now { get; init; }

    // How long an answer takes, or never when nobody seems to be there to answer.
    public required long TellsEvery { get; init; }

    public required long KeptFor { get; init; }
}

// What is left of a session this end closed. It says so again until the other side has answered, and to packets still coming in, less and less often.
internal sealed class ClosedSession(ClosedSetup setup) : IDisposable
{
    const int MostTold = 4;

    readonly long expiresAt = setup.Now + setup.KeptFor;
    long number = setup.NextNumber;
    long tellsAt = setup.TellsEvery == Micros.Never ? Micros.Never : setup.Now + setup.TellsEvery;
    int told = 1;
    int heard;
    bool isAnswered;

    public Route Route => setup.Paths.Active;

    public bool IsTelling => tellsAt != Micros.Never;

    public long Deadline => Math.Min(tellsAt, expiresAt);

    public bool IsDone(long now) => isAnswered || now >= expiresAt;

    public int Tell(Span<byte> target, long now)
    {
        if (now < tellsAt)
            return 0;
        if (told == MostTold)
        {
            tellsAt = Micros.Never;
            return 0;
        }
        told++;
        tellsAt = now + setup.TellsEvery;
        return Write(target, Route);
    }

    // Opens the packet in place. An answer is smaller than three of the packets it answers, so no address needs proving first.
    public int OnPacket(Span<byte> packet, Route from, Span<byte> target)
    {
        if (setup.Paths.IsReset(from, packet))
        {
            OnAnswered();
            return 0;
        }
        var numberAt = ShortPacket.NumberAt(hasId: setup.IsServer);
        if (
            packet.Length < numberAt
            || setup.Opener.Open(packet, numberAt, out _, out var bodyAt) != Opening.Genuine
        )
            return 0;
        var frames = new FrameReader(packet[bodyAt..^PacketKey.TagSize]);
        if (
            frames.TryRead(out var type)
            && type is FrameType.CloseTransport or FrameType.CloseApplication
        )
        {
            OnAnswered();
            return 0;
        }
        return BitOperations.IsPow2(++heard) ? Write(target, from) : 0;
    }

    void OnAnswered()
    {
        isAnswered = true;
        tellsAt = Micros.Never;
    }

    int Write(Span<byte> target, Route to) =>
        new ShortPacket(setup.Paths.IdFor(to), number++, PacketNumber.MaxSize).WriteClose(
            target,
            setup.Sealer,
            setup.Reason
        );

    // Until then late packets still find their way here.
    public void Dispose()
    {
        setup.Paths.ReleaseIds();
        setup.Sealer.Dispose();
        setup.Opener.Dispose();
    }
}
