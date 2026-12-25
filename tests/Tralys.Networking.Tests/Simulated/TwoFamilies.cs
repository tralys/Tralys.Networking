using System.Net;
using System.Net.Sockets;
using Tralys.Networking.Endpoints;
using Tralys.Networking.Links;
using Tralys.Networking.Udp;

namespace Tralys.Networking.Tests.Simulated;

// A simulated network on which the server also has an IPv6 address, and a client that is on one of the two at a time.
sealed class TwoFamilies : IClientNetwork
{
    static readonly NetAddress v6 = NetAddress.From(
        new IPEndPoint(IPAddress.Parse("2001:db8::1"), 1)
    );

    IClientNetwork inner = SystemNetwork.Instance;
    NetAddress server;

    public bool HasV4 { get; set; } = true;
    public bool HasV6 { get; set; }
    public bool NeverDials { get; init; }

    // Packets for a family the client has no network for.
    public int Wasted { get; private set; }
    public int Opened { get; private set; }

    // What the system says from now on to whoever uses the socket opened last.
    public SocketError Refuses
    {
        set => newest?.Refuses = value;
    }

    Port? newest;

    public NetClientOptions Under(NetClientOptions options)
    {
        inner = options.Network;
        return options with { Network = this };
    }

    public IUdpPort? OpenUdp(IPAddress source, int bufferBytes)
    {
        Opened++;
        return newest = inner.OpenUdp(source, bufferBytes) is { } port
            ? new Port(this, port)
            : null;
    }

    public IPAddress? SourceTo(NetAddress to) =>
        (to.IsV4 ? HasV4 : HasV6) ? IPAddress.IPv6Any : null;

    public async Task<Dialled> Dial(
        NetEndpoint to,
        NetClientOptions options,
        CancellationToken stop
    )
    {
        if (NeverDials)
            return await new TaskCompletionSource<Dialled>().Task;
        var dialled = await inner.Dial(to, options, stop).ConfigureAwait(false);
        server = dialled.Server;
        return dialled with { OtherFamily = v6 with { Port = server.Port } };
    }

    sealed class Port(TwoFamilies network, IUdpPort port) : IUdpPort
    {
        bool isV6;

        public SocketError Refuses { get; set; }
        public bool IsDead { get; private set; }

        int IUdpPort.Port => port.Port;

        public bool Wait(int microseconds) =>
            !IsDead && (Refuses == SocketError.NotConnected || port.Wait(microseconds));

        public bool TryReceive(Span<byte> target, out int length, out NetAddress sender)
        {
            IsDead = Refuses == SocketError.NotConnected;
            var hasOne = port.TryReceive(target, out length, out sender);
            if (hasOne && isV6)
                sender = v6 with { Port = sender.Port };
            return hasOne;
        }

        public SocketError Send(ReadOnlySpan<byte> run, NetAddress target)
        {
            isV6 = !target.IsV4;
            if (Refuses != SocketError.Success)
                return Refuses;
            if (network.SourceTo(target) is not null)
                port.Send(run, network.server with { Port = target.Port });
            // The socket in use when the network went away is not opened for it.
            else if (isV6)
                network.Wasted++;
            return SocketError.Success;
        }

        public void Dispose() => port.Dispose();
    }
}
