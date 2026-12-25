using System.Net;
using System.Net.Sockets;
using Tralys.Networking.Endpoints;
using Tralys.Networking.Links;
using Tralys.Networking.Packets;
using Tralys.Networking.Udp;

namespace Tralys.Networking.Bench;

sealed class FarNetwork(long roundTrip, double loss, int seed) : IClientNetwork
{
    const int LargestPacket = 2_048;

    readonly long oneWay = roundTrip / 2;
    readonly double loss = loss;
    readonly Random random = new(seed);
    readonly Stack<byte[]> buffers = new();

    public IUdpPort? OpenUdp(IPAddress source, int bufferBytes) =>
        SystemNetwork.Instance.OpenUdp(source, bufferBytes) is { } port
            ? new FarPort(this, port)
            : null;

    public IPAddress? SourceTo(NetAddress to) => SystemNetwork.Instance.SourceTo(to);

    public Task<Dialled> Dial(
        NetEndpoint server,
        NetClientOptions options,
        CancellationToken stop
    ) => SystemNetwork.Instance.Dial(server, options, stop);

    bool Loses => random.NextDouble() < loss;

    byte[] Rent() => buffers.TryPop(out var bytes) ? bytes : new byte[LargestPacket];

    sealed class FarPort(FarNetwork network, IUdpPort port) : IUdpPort
    {
        readonly Queue<(long At, byte[] Bytes, int Length, NetAddress Sender)> coming = new();
        readonly Queue<(long At, byte[] Bytes, int Length, NetAddress Target)> going = new();

        public int Port => port.Port;
        public bool IsDead => port.IsDead;

        public bool Wait(int microseconds)
        {
            Move();
            return coming.TryPeek(out var next) && next.At <= Clock.Now;
        }

        public bool TryReceive(Span<byte> target, out int length, out NetAddress sender)
        {
            Move();
            (length, sender) = (0, default);
            if (!coming.TryPeek(out var next) || next.At > Clock.Now)
                return false;
            coming.Dequeue();
            next.Bytes.AsSpan(0, next.Length).CopyTo(target);
            network.buffers.Push(next.Bytes);
            (length, sender) = (next.Length, next.Sender);
            return true;
        }

        public SocketError Send(ReadOnlySpan<byte> run, NetAddress target)
        {
            while (!run.IsEmpty)
            {
                var length = Math.Min(run.Length, ShortPacket.Datagram);
                if (!network.Loses)
                {
                    var bytes = network.Rent();
                    run[..length].CopyTo(bytes);
                    going.Enqueue((Clock.Now + network.oneWay, bytes, length, target));
                }
                run = run[length..];
            }
            return SocketError.Success;
        }

        void Move()
        {
            while (going.TryPeek(out var next) && next.At <= Clock.Now)
            {
                going.Dequeue();
                port.Send(next.Bytes.AsSpan(0, next.Length), next.Target);
                network.buffers.Push(next.Bytes);
            }
            while (true)
            {
                var bytes = network.Rent();
                if (port.TryReceive(bytes, out var length, out var sender) && !network.Loses)
                {
                    coming.Enqueue((Clock.Now + network.oneWay, bytes, length, sender));
                    continue;
                }
                network.buffers.Push(bytes);
                if (length == 0)
                    return;
            }
        }

        public void Dispose() => port.Dispose();
    }
}
