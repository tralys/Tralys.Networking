using System.Net;
using System.Net.Sockets;
using Tralys.Networking.Boundary;
using Tralys.Networking.Dialling;
using Tralys.Networking.Engine;
using Tralys.Networking.Links;
using Tralys.Networking.Paths;
using Tralys.Networking.Records;
using Tralys.Networking.Speed;
using Tralys.Networking.Udp;

namespace Tralys.Networking.Endpoints;

internal sealed class ClientSession : Session<ClientSession>, IClientDialHost, IClientSockets
{
    const int SocketBuffer = 1 << 20;

    readonly ClientWorker worker;
    readonly Connection connection;
    readonly NetEndpoint endpoint;

    // Where the login's link reached the server, and what else the server's name stands for. UDP goes to the same hosts.
    readonly NetAddress server;
    readonly NetAddress? otherFamily;

    // The oldest first. None is ever numbered like one before it, or an answer for that one would count for it.
    readonly List<OpenSocket> sockets = [];
    int numbered;
    NetAddress reached;
    ushort udpPort;
    long silenceLimit;

    public ClientSession(ClientWorker worker, ClientDialling dialling, Dialled dialled, long now)
        : base(worker, dialled.Transport, dialling.Link)
    {
        (this.worker, connection, endpoint) = (worker, dialling.Connection, dialling.Server);
        (server, otherFamily) = (dialled.Server, dialled.OtherFamily);
        var left = Math.Max(1, NetTiming.LoginMicros - dialling.Spent);
        Dial = new ClientDial(this, Link, dialling.Hello, now, left);
        Reach(server);
    }

    protected override Dial Dial { get; }

    public bool HasSockets => sockets.Count > 0;

    // An address that came or went need not be the one this session leaves by.
    public void OnNetworkChanged(bool isCertain, long now)
    {
        if (Core is { } core && (isCertain || core.IsSilent || !HasRoute(core.Active.Socket)))
            core.OnNetworkChanged(now);
    }

    bool HasRoute(int socket) =>
        Find(socket) is { } open
        && open.Source.Equals(worker.Options.Network.SourceTo(open.Server));

    public void OnWelcome(Welcome welcome)
    {
        silenceLimit = welcome.SilenceLimit;
        connection.SilenceLimit = TimeSpan.FromMicroseconds(
            NetTiming.GivesUpAfter(isServer: false, silenceLimit)
        );
    }

    public QuicCore? CreateCore(Welcome welcome, UdpOffer offer, long now)
    {
        udpPort = offer.Port;
        if (!TryOpen(!server.IsV4, out var first))
            return null;
        var options = worker.Options;
        var silence = new SilenceMeter(now, NetTiming.GivesUpAfter(isServer: false, silenceLimit));
        var paths = new ClientPaths(
            this,
            new HeldIds(offer.Ids),
            silence,
            first,
            !server.IsV4,
            options.Entropy,
            now
        );
        return new QuicCore(
            new CoreSetup
            {
                IsServer = false,
                Sealer = offer.ClientSecret.Seal(),
                Opener = offer.ServerSecret.Open(canEncryptTwice: false),
                Paths = paths,
                Silence = silence,
                SilenceLimit = silenceLimit,
                Link = Link,
                Limits = options.Limits,
                AdmittedLimits = options.Limits,
                PeerWindow = welcome.Window,
                Pool = worker.ReceivePool,
                Speed = new Cubic(),
                Entropy = options.Entropy,
                Dials = true,
                Now = now,
            }
        );
    }

    public bool TryOpen(bool isV6, out int socket)
    {
        socket = numbered;
        var network = worker.Options.Network;
        var there = server.IsV4 != isV6 ? server : otherFamily;
        // On any address it would go on from the device's next network with the same id, and show both to be one player's.
        if (
            there is not { } host
            || network.SourceTo(host) is not { } source
            || network.OpenUdp(source, SocketBuffer) is not { } port
        )
            return false;
        sockets.Add(new OpenSocket(numbered++, port, source, host with { Port = udpPort }));
        return true;
    }

    public void Close(int socket)
    {
        if (Find(socket) is not { } open)
            return;
        open.Port.Dispose();
        sockets.Remove(open);
    }

    public bool HasPackets
    {
        get
        {
            foreach (var open in sockets)
                if (open.Port.Wait(0))
                    return true;
            return false;
        }
    }

    // What another address sends to these sockets is not the server's, and is dropped. A packet may close any of them.
    public void ReadPackets(long now)
    {
        var incoming = worker.Incoming;
        for (var number = -1; Next(number) is { } next; )
        {
            number = next.Number;
            if (next.Port.IsDead)
                continue;
            for (
                var left = worker.Clock.PacketsPerPass;
                left > 0 && Find(number) is { } open;
                left--
            )
            {
                if (!open.Port.TryReceive(incoming, out var length, out var from))
                    break;
                if (from != open.Server)
                    continue;
                if (IsClosed)
                    OnLatePacket(incoming.AsSpan(0, length), new Route(default, number));
                else
                    Core?.OnPacket(incoming.AsSpan(0, length), new Route(default, number), now);
            }
            if (next.Port.IsDead && Core is { } core && core.Active.Socket == number)
                core.OnNetworkChanged(now, Decision.SocketTaken);
        }
    }

    OpenSocket? Next(int after)
    {
        foreach (var open in sockets)
            if (open.Number > after)
                return open;
        return null;
    }

    OpenSocket? Find(int number) =>
        Next(number - 1) is { } open && open.Number == number ? open : null;

    // Before Down is, or the loop may hear of that without the text.
    public void OnRefused(Refusal refusal) => connection.RefusalText = refusal.Text;

    public void OnFailed(DownCause cause) =>
        ClientDialling.SayWhy(
            connection,
            endpoint,
            worker.Options,
            cause switch
            {
                DownCause.Timeout => Reason.NoAnswer,
                DownCause.Fault => Reason.NotOurs,
                DownCause.Forgotten => Reason.Forgotten,
                _ when LinkFailure is { } failed => Reason.Of(failed),
                _ => Reason.HungUp,
            }
        );

    protected override RecordCore? CreateRecords(long now) =>
        Dial.At != Dial.Stage.OnTls
            ? null
            : new RecordCore(
                new SessionSetup
                {
                    IsServer = false,
                    Link = Link,
                    Limits = worker.Options.Limits,
                    AdmittedLimits = worker.Options.Limits,
                    Pool = worker.ReceivePool,
                    SilenceLimit = silenceLimit,
                    Now = now,
                }
            );

    protected override void Send(ReadOnlySpan<byte> packets, Route to)
    {
        if (Find(to.Socket) is not { } open)
            return;
        var refused = open.Port.Send(packets, open.Server);
        if (refused == SocketError.Success)
            return;
        worker.Counters.Add(Counted.SendErrors, refused);
        if (
            refused is SocketError.NetworkUnreachable or SocketError.AddressNotAvailable
            && Core is { IsSilent: false } core
            && core.Active.Socket == to.Socket
        )
            core.OnNetworkChanged(worker.Clock.Now, Decision.SocketRefused);
    }

    protected override void Report()
    {
        base.Report();
        if (
            Core is { IsOpen: true } core
            && Find(core.Active.Socket) is { } open
            && !open.Server.IsSameHost(reached)
        )
            Reach(open.Server with { Port = server.Port });
    }

    void Reach(NetAddress address)
    {
        reached = address;
        Link.SetAddress(new PeerAddress(address));
    }

    public void CloseUdp()
    {
        foreach (var open in sockets)
            open.Port.Dispose();
        sockets.Clear();
    }

    public override void Dispose()
    {
        CloseUdp();
        base.Dispose();
    }

    readonly record struct OpenSocket(
        int Number,
        IUdpPort Port,
        IPAddress Source,
        NetAddress Server
    );
}
