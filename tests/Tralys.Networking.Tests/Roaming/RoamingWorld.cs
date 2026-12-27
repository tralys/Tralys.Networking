using System.Buffers.Binary;
using Tralys.Networking.Paths;
using Tralys.Networking.Testing;
using Tralys.Networking.Tests.Engine;

namespace Tralys.Networking.Tests.Roaming;

// A client on a device that changes networks, and a server, both talking all the while.
sealed class RoamingWorld : IClientSockets
{
    const long Ms = Micros.Millisecond;

    readonly SimRandom rng;
    readonly List<(AccessNetwork? Network, bool IsV6, bool IsOpen)> sockets = [];
    readonly SimClock.Alarm[] alarms;
    readonly int[] sentMessages = new int[2];
    readonly int[] readMessages = new int[2];

    public RoamingWorld(
        AccessNetwork start,
        ulong seed,
        long serverEvery = 50 * Ms,
        long clientEvery = 100 * Ms,
        long silenceLimit = 15 * Micros.Second
    )
    {
        rng = new SimRandom(seed);
        Device = start;
        TryOpen(false, out _);
        Client = new End(
            new EndSetup(IsServer: false)
            {
                Seed = (seed * 2) + 1,
                Sockets = this,
                SilenceLimit = silenceLimit,
            }
        );
        Server = new End(
            new EndSetup(IsServer: true)
            {
                Seed = seed * 2,
                First = new Route(start.AddressOf(0, false), 0),
                SilenceLimit = silenceLimit,
            }
        );
        alarms = [new(Clock, () => Wake(Client)), new(Clock, () => Wake(Server))];
        Clock.At(0, () => Serve(Client));
        Clock.At(0, () => Serve(Server));
        Talk(Server, serverEvery, 150);
        Talk(Client, clientEvery, 20);
    }

    public SimClock Clock { get; } = new();
    public End Client { get; }
    public End Server { get; }

    // The network the device is on now. A socket stays with the one it was opened on.
    public AccessNetwork? Device { get; set; }
    public int Opened => sockets.Count;
    public int StillOpen => sockets.Count(socket => socket.IsOpen);
    public int PacketsSent { get; private set; }

    // Sees each packet a client sends, with where it is from and how long it takes to arrive.
    public Action<byte[], NetAddress, long>? OnUp { get; set; }

    // Gets what the server sends to an address that is not the client's.
    public Action<byte[], NetAddress>? OnStray { get; set; }

    public bool IsSettled =>
        !Client.Core.IsOver
        && !Server.Core.IsOver
        && !Client.Core.IsSilent
        && !Server.Core.IsSilent
        && AddressOf(Client.Core.Active.Socket) == Server.Core.Active.Remote
        && IsAlive(sockets[Client.Core.Active.Socket]);

    // Without this a session looks settled until it notices that its network is gone.
    bool IsAlive((AccessNetwork? Network, bool IsV6, bool IsOpen) socket) =>
        socket.Network is { } network
        && network == Device
        && network.Up(socket.IsV6) is { IsDead: false, LargestPacket: >= 1200 }
        && network.Down(socket.IsV6) is { IsDead: false, LargestPacket: >= 1200 };

    public long? RunUntilSettled(long limit)
    {
        var from = Clock.Now;
        long? since = null;
        while (Clock.Now < from + limit)
        {
            Clock.RunUntil(Clock.Now + (10 * Ms));
            if (!IsSettled)
                since = null;
            else if (Clock.Now - (since ??= Clock.Now) >= 500 * Ms)
                return since - from;
        }
        return null;
    }

    public bool TryOpen(bool isV6, out int socket)
    {
        socket = sockets.Count;
        if (Device?.Has(isV6) != true)
            return false;
        sockets.Add((Device, isV6, true));
        return true;
    }

    public void Close(int socket) => sockets[socket] = sockets[socket] with { IsOpen = false };

    public void ToServer(byte[] packet, NetAddress from, long delay) =>
        Clock.After(
            delay,
            () =>
            {
                Server.Core.OnPacket(packet.ToArray(), new Route(from, 0), Clock.Now);
                Serve(Server);
            }
        );

    public void ToClient(byte[] packet, int socket, long delay) =>
        Clock.After(
            delay,
            () =>
            {
                if (!sockets[socket].IsOpen)
                    return;
                Client.Core.OnPacket(packet.ToArray(), new Route(default, socket), Clock.Now);
                Serve(Client);
            }
        );

    public int MessagesRead => readMessages[0] + readMessages[1];

    NetAddress? AddressOf(int socket)
    {
        var (network, isV6, _) = sockets[socket];
        return network?.AddressOf(socket, isV6);
    }

    void Talk(End end, long every, int bytes)
    {
        if (every == 0)
            return;
        Clock.After(
            every,
            () =>
            {
                if (end.Core.IsOver)
                    return;
                Say(end, bytes);
                Talk(end, every, bytes);
            }
        );
    }

    public void Say(End end, int bytes)
    {
        var message = new byte[bytes];
        BinaryPrimitives.WriteInt32LittleEndian(message, sentMessages[IndexOf(end)]++);
        end.Append(message);
        Serve(end);
    }

    int IndexOf(End end) => end == Client ? 0 : 1;

    void Serve(End end)
    {
        var now = Clock.Now;
        end.Receive(now);
        while (end.Received.TryDequeue(out var message))
        {
            var number = BinaryPrimitives.ReadInt32LittleEndian(message);
            if (number != readMessages[IndexOf(end)]++)
                throw new InvalidOperationException($"message {number} is out of place");
        }
        for (var rounds = 0; ; rounds++)
        {
            while (end.Write(now, out var route) is { } packet)
                Carry(end, packet, route);
            var next = end.Core.Deadline(now);
            if (next > now)
            {
                alarms[IndexOf(end)].Set(next);
                return;
            }
            if (rounds == 20)
                throw new InvalidOperationException("an end spins");
            end.Core.OnDeadline(now);
        }
    }

    void Wake(End end)
    {
        end.Core.OnDeadline(Clock.Now);
        Serve(end);
    }

    void Carry(End from, byte[] packet, Route route)
    {
        PacketsSent++;
        if (from == Client)
        {
            var (network, isV6, _) = sockets[route.Socket];
            if (network is null || network != Device)
                return;
            var delay = Delay(network.Up(isV6), packet);
            var address = network.AddressOf(route.Socket, isV6);
            OnUp?.Invoke(packet, address, delay ?? 0);
            if (delay is { } on)
                ToServer(packet, address, on);
            return;
        }
        var socket = -1;
        for (var i = 0; i < sockets.Count; i++)
            if (sockets[i].IsOpen && AddressOf(i) == route.Remote)
                socket = i;
        if (socket < 0)
        {
            OnStray?.Invoke(packet, route.Remote);
            return;
        }
        var (at, v6, _) = sockets[socket];
        if (at is not null && at == Device && Delay(at.Down(v6), packet) is { } later)
            ToClient(packet, socket, later);
    }

    long? Delay(Direction direction, byte[] packet) =>
        direction.IsDead
        || packet.Length > direction.LargestPacket
        || rng.Chance(direction.LossPercent)
            ? null
            : direction.Delay + rng.Below((int)direction.Jitter + 1);
}
