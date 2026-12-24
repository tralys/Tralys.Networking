namespace Tralys.Networking.Tests.Roaming;

// One way through a network, for one address family.
sealed class Direction
{
    public long Delay { get; set; }
    public long Jitter { get; set; }
    public int LossPercent { get; set; }
    public bool IsDead { get; set; }
    public int LargestPacket { get; set; } = int.MaxValue;
}

// What a device is attached to: Wi-Fi, or a mobile network.
sealed class AccessNetwork
{
    readonly Direction[] up = new Direction[2];
    readonly Direction[] down = new Direction[2];

    public AccessNetwork(
        int number,
        long roundTrip,
        int lossPercent = 0,
        long jitter = 0,
        bool hasV4 = true,
        bool hasV6 = true
    )
    {
        Number = number;
        (HasV4, HasV6) = (hasV4, hasV6);
        for (var family = 0; family < 2; family++)
        {
            up[family] = Make();
            down[family] = Make();
        }

        Direction Make() =>
            new()
            {
                Delay = roundTrip / 2,
                Jitter = jitter,
                LossPercent = lossPercent,
            };
    }

    public int Number { get; }
    public bool HasV4 { get; }
    public bool HasV6 { get; }

    // Raised when a middlebox forgets its mappings, so that every socket behind it shows a new port.
    public int Mapping { get; set; }

    public Direction Up(bool isV6) => up[isV6 ? 1 : 0];

    public Direction Down(bool isV6) => down[isV6 ? 1 : 0];

    public bool Has(bool isV6) => isV6 ? HasV6 : HasV4;

    public void Kill(bool upward = true, bool downward = true)
    {
        foreach (var direction in up)
            direction.IsDead |= upward;
        foreach (var direction in down)
            direction.IsDead |= downward;
    }

    public void Revive()
    {
        foreach (var direction in up.Concat(down))
            direction.IsDead = false;
    }

    public NetAddress AddressOf(int socket, bool isV6)
    {
        var port = (ushort)(10_000 + (socket * 100) + Mapping);
        var host = isV6
            ? ((UInt128)0x2001_0DB8 << 96) | (uint)Number
            : ((UInt128)0xFFFF << 32) | 0x0A00_0000u | (uint)Number;
        return new NetAddress(host, port);
    }
}
