using Tralys.Networking.Packets;
using Tralys.Networking.Paths;
using Tralys.Networking.Testing;

namespace Tralys.Networking.Tests.Engine;

sealed class FuzzedEnd
{
    const long Ms = Micros.Millisecond;

    static readonly byte[][] common =
    [
        .. new[]
        {
            "00",
            "01",
            "10 80100000",
            "11 00 80100000",
            "14 05",
            "15 00 05",
            "1a 0102030405060708",
            "1b 0102030405060708",
        }.Select(ScriptedPeer.Hex),
    ];

    static readonly byte[][] stream =
    [
        .. new[] { "0e 00 00 05 0412345678", "0e 00 40 80 02 0101", "0a 00 01 00" }.Select(
            ScriptedPeer.Hex
        ),
    ];

    static readonly byte[][] closes =
    [
        ScriptedPeer.Hex("1c 0a 00 00"),
        ScriptedPeer.Hex("1d 05 00"),
        ScriptedPeer.Hex("02 7fff 00 00 00"),
    ];

    readonly SimRandom rng;
    readonly CountedSockets sockets = new();
    readonly bool dials;
    readonly List<byte[]> held = [];
    readonly List<long> seen = [];
    readonly List<long> asked = [];
    readonly ScriptedPeer peer;
    bool hasChosen;
    long now;

    public FuzzedEnd(ulong seed)
    {
        rng = new SimRandom(seed);
        var isServer = rng.Chance(50);
        dials = rng.Chance(30);
        (End, peer) = ScriptedPeer.With(
            new EndSetup(isServer)
            {
                Limits = new NetLimits(2_400, 1_000, 100_000),
                Slots = 2,
                Sockets = sockets,
                Dials = dials,
                First = dials && isServer ? null : new Route(default, 0),
            }
        );
    }

    public End End { get; }
    public bool HasMoved => End.Core.Active != new Route(default, 0);
    public bool HasLoggedIn => dials && End.Core.IsOpen;
    public bool Dials => dials;

    public void Run()
    {
        for (var step = 0; step < 40; step++)
        {
            now += rng.Below(rng.Chance(5) ? 3_000 : 40) * Ms;
            if (rng.Chance(10))
                peer.From = End.IsServer
                    ? new Route(new NetAddress((UInt128)rng.Below(3), 0), 0)
                    : new Route(default, sockets.Open[rng.Below(sockets.Open.Count)]);
            Act();
            if (rng.Chance(50))
                Settle();
        }
    }

    void Act()
    {
        switch (rng.Below(7))
        {
            case 0:
                End.Append(new byte[rng.Below(900)]);
                break;
            case 1 when seen.Count > 0:
                var newest = seen[rng.Below(seen.Count)];
                peer.Ack(now, (newest, newest));
                break;
            case 2:
                var odd = Frames();
                if (rng.Chance(3))
                    odd[rng.Below(odd.Length)] = (byte)rng.Next();
                held.Add(peer.Seal(odd));
                break;
            case 3 when held.Count > 0:
                Deliver(held[rng.Below(held.Count)].ToArray());
                break;
            case 4:
                Deliver(peer.Seal(Frames()));
                break;
            case 5 when dials && !hasChosen:
                hasChosen = End.IsServer ? End.Core.IsPathProven : End.Core.TryChoose(now);
                if (hasChosen && End.IsServer)
                    End.Core.Open();
                break;
            case 5 when !End.IsServer:
                End.Core.OnNetworkChanged(now);
                break;
            default:
                var damaged = peer.Seal(Frames());
                damaged[rng.Below(damaged.Length)] ^= (byte)(1 << rng.Below(8));
                Deliver(damaged);
                break;
        }
    }

    // A client reads nothing more from a socket it has closed.
    void Deliver(byte[] packet)
    {
        if (End.IsServer || sockets.Open.Contains(peer.From.Socket))
            peer.Deliver(packet, now);
    }

    void Settle()
    {
        for (var rounds = 0; ; rounds++)
        {
            foreach (var packet in peer.Read(now))
            {
                seen.Add(packet.Number);
                asked.AddRange(
                    packet
                        .Frames.Where(frame => frame.Type == FrameType.PathChallenge)
                        .Select(frame => frame.Values[0])
                );
            }
            if (End.Core.Deadline(now) > now)
                return;
            if (rounds == 5)
                throw new InvalidOperationException("it spins");
            End.Core.OnDeadline(now);
        }
    }

    byte[] Frames() => [.. Enumerable.Range(0, rng.Between(1, 4)).SelectMany(_ => Frame())];

    byte[] Frame()
    {
        if (rng.Chance(1))
            return closes[rng.Below(closes.Length)];
        if (rng.Chance(40) && (!dials || hasChosen || rng.Chance(2)))
            return rng.Chance(80)
                ? ScriptedPeer.Hex($"0e 00 {0x4000 + rng.Below(2_300):x4} 01 00")
                : stream[rng.Below(stream.Length)];
        if (rng.Chance(20) && seen.Contains(0))
            return ScriptedPeer.Hex(
                seen.Contains(1) ? "03 01 00 00 01 00 00 00" : "02 00 00 00 00"
            );
        if (rng.Chance(20) && asked.Count > 0)
            return ScriptedPeer.Hex($"1b {asked[rng.Below(asked.Count)]:x16}");
        if (rng.Chance(15))
            return End.IsServer ? ScriptedPeer.Hex("19 03")
                : hasChosen && rng.Chance(30) ? [FrameType.HandshakeDone]
                : NewId();
        return common[rng.Below(common.Length)];
    }

    // Never more than the limit at once, or most sessions would end here.
    byte[] NewId()
    {
        var sequence = HeldIds.Limit + rng.Below(30);
        var retired = sequence - rng.Below(HeldIds.Limit);
        return ScriptedPeer.Hex(
            $"18 {0x4000 + sequence:x4} {0x4000 + retired:x4} 08 {sequence:x16} {0:x32}"
        );
    }
}
