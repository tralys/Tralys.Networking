using Tralys.Networking.Boundary;
using Tralys.Networking.Packets;
using Tralys.Networking.Speed;
using Tralys.Networking.Testing;

namespace Tralys.Networking.Tests.Engine;

// Two engines over a seeded link that delays, loses, repeats, reorders and corrupts, with moments when nothing passes.
sealed class LossyPair
{
    const long Ms = Micros.Millisecond;
    const long TimeLimit = 120 * Micros.Second;
    const int LargestPing = 300;
    const long PingEvery = 250 * Micros.Millisecond;

    readonly SimRandom rng;
    readonly End[] ends = new End[2];
    readonly Queue<byte[]>[] expected = [new(), new()];
    readonly PriorityQueue<(int To, byte[] Packet), (long At, long Order)> onTheWay = new();
    readonly SpeedControl[] speeds = new SpeedControl[2];
    readonly long[] pingedAt = [-Micros.Never, -Micros.Never];
    readonly long delay;
    readonly long jitter;
    readonly int lossPercent;
    readonly int corruptPercent;
    readonly long darkFrom;
    readonly long darkUntil;
    readonly int darkTowards;
    readonly int largestMessage;
    int messagesLeft;
    long appendAt;
    long order;

    public LossyPair(ulong seed)
    {
        rng = new SimRandom(seed);
        delay = rng.Between(0, 150) * Ms;
        jitter = rng.Chance(50) ? 0 : rng.Between(1, 60) * Ms;
        lossPercent = rng.Chance(20) ? 0 : rng.Below(30);
        corruptPercent = rng.Chance(70) ? 0 : 5;
        darkFrom = rng.Chance(50) ? Micros.Never : rng.Between(100, 2_000) * Ms;
        darkUntil = darkFrom + (rng.Between(100, 3_000) * Ms);
        darkTowards = rng.Below(3);
        largestMessage =
            rng.Chance(20) ? 60
            : rng.Chance(50) ? 200
            : 20_000;
        messagesLeft = rng.Between(10, 120);
        var limits = Limits();
        for (var i = 0; i < 2; i++)
        {
            speeds[i] =
                seed % 4 == 0
                    ? new Cubic()
                    : new FixedWindow(
                        rng.Between(2, 60) * ShortPacket.Datagram,
                        rng.Between(100_000, 5_000_000)
                    );
            ends[i] = new End(
                new EndSetup(IsServer: i == 1)
                {
                    Limits = limits,
                    PeerWindow = limits.Window,
                    Speed = speeds[i],
                    Seed = (seed * 2) + (ulong)i,
                    FirstNumber = rng.Chance(50) ? 0 : (1L << rng.Between(6, 26)) - rng.Below(60),
                    Slots = rng.Between(1, 8),
                }
            );
        }
    }

    public long Now { get; private set; }
    public long Lost => ends[0].Core.Recovery.Lost + ends[1].Core.Recovery.Lost;
    public long WronglyLost =>
        ends[0].Core.Recovery.WronglyLost + ends[1].Core.Recovery.WronglyLost;

    const int MostTurnsAtOnce = 1_000;

    NetLimits Limits()
    {
        var framed = largestMessage + Varint.Size(largestMessage);
        var limits = new NetLimits(
            Math.Max((framed * 4 / 3) + 4, largestMessage < 100 ? rng.Between(600, 2_400) : 0),
            largestMessage,
            framed + (2 * Block.Size)
        );
        limits.Validate(nameof(limits));
        return limits;
    }

    public void Run()
    {
        var turns = 0;
        while (!IsDone())
        {
            Require(Now < TimeLimit, $"stalled: {this}");
            var before = Now;
            Now = Math.Max(Now, NextTime());
            turns = Now > before ? 0 : turns + 1;
            Require(turns < MostTurnsAtOnce, $"it spins: {this}");
            Require(Now < Micros.Never, $"nothing is left to happen: {this}");
            if (messagesLeft > 0 && appendAt <= Now)
                Append();
            while (onTheWay.TryPeek(out var arrival, out var due) && due.At <= Now)
            {
                onTheWay.Dequeue();
                ends[arrival.To].Core.OnPacket(arrival.Packet, default, Now);
            }
            for (var i = 0; i < 2; i++)
            {
                if (ends[i].Core.Deadline(Now) <= Now)
                    ends[i].Core.OnDeadline(Now);
                if (rng.Chance(80) || messagesLeft == 0)
                    Receive(i);
                Send(i);
                Require(ends[i].Core.ClosedWith is null, $"closed with {ends[i].Core.ClosedWith}");
            }
        }
        foreach (var end in ends)
        {
            var (receiving, sending) = end.BlocksLeft();
            Require(receiving == 0 && sending <= 1, "blocks were not given back");
        }
    }

    long NextTime()
    {
        var next = messagesLeft > 0 ? appendAt : Micros.Never;
        if (onTheWay.TryPeek(out _, out var due))
            next = Math.Min(next, due.At);
        foreach (var end in ends)
            next = Math.Min(next, end.Core.Deadline(Now));
        return next;
    }

    bool IsDone() =>
        messagesLeft == 0
        && expected[0].Count + expected[1].Count == 0
        && ends[0].Unconfirmed + ends[1].Unconfirmed == 0;

    void Append()
    {
        var from = rng.Below(2);
        var message = new byte[rng.Below(largestMessage + 1)];
        rng.Fill(message);
        appendAt = Now + (rng.Below(80) * Ms);
        if (ends[from].Unconfirmed + message.Length + 4 > ends[from].Link.Cap)
            return;
        Require(ends[from].Append(message), "an append was refused");
        expected[1 - from].Enqueue(message);
        messagesLeft--;
    }

    void Receive(int at)
    {
        ends[at].Receive(Now);
        while (ends[at].Received.TryDequeue(out var message))
            Require(
                expected[at].TryDequeue(out var sent) && message.AsSpan().SequenceEqual(sent),
                "a message was lost, repeated, changed or out of order"
            );
    }

    void Send(int from)
    {
        var recovery = ends[from].Core.Recovery;
        while (true)
        {
            var before = recovery.InFlight;
            var isAllowed =
                before + ShortPacket.Datagram <= speeds[from].Window || recovery.ProbesDue > 0;
            if (ends[from].Write(Now) is not { } packet)
                return;
            // What a silence took fills the window, so its pings pass it, full ones too.
            var isLatePing =
                ends[from].Core.IsSilent
                && !recovery.HasFullSizeArrived
                && Now - pingedAt[from] >= PingEvery;
            if (!isAllowed && isLatePing)
                pingedAt[from] = Now;
            Require(
                isAllowed || isLatePing || recovery.InFlight - before < LargestPing,
                "a packet that was no probe went past the window"
            );
            var to = 1 - from;
            var isDark = Now >= darkFrom && Now < darkUntil && darkTowards != from;
            if (isDark || rng.Chance(lossPercent))
                continue;
            for (var copies = rng.Chance(3) ? 2 : 1; copies > 0; copies--)
            {
                var copy = packet.ToArray();
                if (rng.Chance(corruptPercent))
                    copy[rng.Below(copy.Length)] ^= (byte)(1 << rng.Below(8));
                onTheWay.Enqueue((to, copy), (Now + delay + rng.Below((int)jitter + 1), order++));
            }
        }
    }

    public override string ToString() =>
        string.Join(
            "; ",
            ends.Select(
                (end, i) =>
                    $"end {i} still expects {expected[i].Count}, has {end.Unconfirmed} B unconfirmed, {end.Core.Recovery.InFlight} B in flight"
            )
        );

    static void Require(bool holds, string otherwise)
    {
        if (!holds)
            throw new InvalidOperationException(otherwise);
    }
}
