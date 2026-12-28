using Tralys.Networking.Boundary;
using Tralys.Networking.Tests.Boundary.Checker;

namespace Tralys.Networking.Tests.Boundary;

sealed class LoopResult
{
    public int Ups;
    public int Downs;
    public int Messages;
    public CloseWord Why;
    public long Accepted;
    public long FlushedBeforeClose;
    public int Rented;
    public bool IsBehind;
    public bool IsSilent;
    public PeerAddress? Address;
}

sealed class WorkerResult
{
    public long Sent;
    public int Accepted;
    public bool IsBehind;
    public bool IsSilent;
    public PeerAddress? Address;
    public bool HasCleanedUp;
}

sealed class Carrier(Link<Model> link)
{
    public WorkerLink<Model> Link { get; } = new(link);
    public long Sent { get; private set; }
    public long Acknowledged { get; private set; }
    public int Received { get; private set; }

    public bool IsAllSent => Link.End == Sent;
    public bool IsAllAcknowledged => Link.End == Acknowledged;

    public bool SendAll()
    {
        var length = (int)(Link.Published - Sent);
        if (length == 0)
            return false;
        Span<byte> bytes = stackalloc byte[length];
        Link.CopyTo(Sent, bytes);
        for (var i = 0; i < length; i++)
            Violation.Unless(
                bytes[i] == BoundaryScenario.Pattern(link.Number, Sent + i),
                "wrong byte sent: a returned or unwritten block was read"
            );
        Sent += length;
        Link.MarkSent(Sent);
        return true;
    }

    public bool Acknowledge(int choices = 1, bool resends = false)
    {
        if (Acknowledged == Sent)
            return false;
        var upTo = Model.Choose(choices) == 0 ? Sent : Acknowledged + 1;
        if (resends)
        {
            Span<byte> again = stackalloc byte[1];
            Link.CopyTo(Acknowledged, again);
            Violation.Unless(
                again[0] == BoundaryScenario.Pattern(link.Number, Acknowledged),
                "wrong byte sent again: a returned block was read"
            );
        }
        Acknowledged = upTo;
        Link.Release(upTo);
        return true;
    }

    public bool Push()
    {
        var lane = link.Lane;
        if (!lane.TryReserve(1))
            return false;
        lane.Fill(0, [BoundaryScenario.Pattern(link.Number, Received)]);
        lane.Push(link, arrivedAt: 0);
        Received++;
        return true;
    }
}

abstract class BoundaryScenario : Scenario
{
    readonly int[] seen = new int[4];

    PoisoningPool<Model>? pool;
    LoopSide<Model>? loop;

    protected PoisoningPool<Model> Pool =>
        pool ?? throw new InvalidOperationException("no body runs");
    protected LoopSide<Model> Loop => loop ?? throw new InvalidOperationException("no body runs");
    protected Lane<Model> Lane => Loop.Lanes[0];
    protected Link<Model>[] Links { get; private set; } = [];
    protected Carrier[] Carriers { get; private set; } = [];

    public override string[] Threads => ["loop", "worker"];

    protected virtual int LinkCount => 1;
    protected virtual int Slots => 1;
    protected virtual int RingBytes => 2;
    protected virtual int Blocks => 4;
    protected virtual int BudgetBlocks => int.MaxValue;

    protected virtual bool AreKnown => true;
    protected virtual bool AreAdmitted => true;

    public static byte Pattern(int link, long position) =>
        (byte)(1 + (link * 40) + (position % 40));

    public sealed override object? Body(int thread)
    {
        pool = new PoisoningPool<Model>(Blocks);
        loop = new LoopSide<Model>(1, Slots, RingBytes, pool, BudgetBlocks);
        Links = new Link<Model>[LinkCount];
        for (var i = 0; i < LinkCount; i++)
        {
            Links[i] = new Link<Model>(i, Lane);
            Links[i].IsAdmitted = AreAdmitted;
            seen[i] = AreKnown ? 1 : 0;
            if (!AreKnown)
                continue;
            Links[i].IsUp = true;
            Loop.Open(Links[i]);
        }
        Carriers = [.. Links.Select(link => new Carrier(link))];
        AddCells();
        return Run(thread);
    }

    protected abstract object? Run(int thread);

    protected virtual void AddCells() { }

    protected void Checkpoint(int place, params object?[] state) =>
        Replay.Current.Checkpoint(place, [Loop, Links, Carriers, Pool, seen, .. state]);

    protected int MessagesFrom(int link) => seen[link] >> 4;

    protected bool Append(Link<Model> link, int length)
    {
        Span<byte> bytes = stackalloc byte[length];
        for (var i = 0; i < length; i++)
            bytes[i] = Pattern(link.Number, link.Appended + i);
        var before = link.Appended;
        var isAccepted = Loop.Append(link, [], bytes);
        Violation.Unless(
            link.Appended == before + (isAccepted ? length : 0),
            "a refused append left something behind, or an accepted one did not store it all"
        );
        return isAccepted;
    }

    protected void Handle(in Arrival<Model> arrival, LoopResult result)
    {
        if (arrival.Link is not { } link)
            throw new Violation("an arrival names no link");
        ref var known = ref seen[link.Number];
        var isUp = (known & 1) != 0;
        var isDown = (known & 2) != 0;
        Violation.Unless(!isDown, $"{arrival.Kind} after Down");
        Violation.Unless(
            isUp == (arrival.Kind != ReceivedKind.Up),
            isUp ? "a second Up" : $"{arrival.Kind} before Up"
        );
        switch (arrival.Kind)
        {
            case ReceivedKind.Up:
                known |= 1;
                result.Ups++;
                result.Address = link.AddressSeen;
                break;
            case ReceivedKind.Down:
                known |= 2;
                result.Downs++;
                result.Why = arrival.Why;
                Violation.Unless(
                    arrival.History == Carriers[link.Number].Link.History,
                    "Down without its history"
                );
                if (arrival.History is { } history)
                    Model.PlainGet(ref history.EndedAt);
                break;
            case ReceivedKind.Message:
                Span<byte> payload = stackalloc byte[1];
                arrival.Read(payload);
                Violation.Unless(
                    arrival.Length == 1
                        && payload[0] == Pattern(link.Number, MessagesFrom(link.Number)),
                    "a message was lost, repeated, overwritten or out of order"
                );
                known += 16;
                result.Messages++;
                break;
            default:
                result.IsBehind = link.IsBehind;
                result.IsSilent = link.IsSilent;
                result.Address = link.AddressSeen;
                break;
        }
    }

    protected LoopResult ReceiveUntil(Func<bool> isDone, LoopResult result)
    {
        while (true)
        {
            Checkpoint(100, result);
            while (Loop.TryReceive(out var arrival))
            {
                Handle(arrival, result);
                Checkpoint(101, result);
            }
            if (isDone())
            {
                result.Rented = Pool.Rented;
                return result;
            }
            Loop.Bell.Park(-1);
        }
    }
}
