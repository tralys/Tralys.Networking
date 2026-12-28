using Tralys.Networking.Boundary;
using Tralys.Networking.Dialling;
using Tralys.Networking.Engine;
using Tralys.Networking.Packets;
using Tralys.Networking.Paths;
using Tralys.Networking.Speed;
using Tralys.Networking.Testing;
using Tralys.Networking.Tests.Boundary;
using Tralys.Networking.Tests.Roaming;

namespace Tralys.Networking.Tests.Dialling;

sealed record DialSetup(ulong Seed)
{
    public long Delay { get; init; } = 25 * Micros.Millisecond;
    public bool PassesUp { get; init; } = true;
    public bool PassesDown { get; init; } = true;
    public int LossPercent { get; init; }

    // A bit for each UDP packet, whichever way it goes, from the lowest on: those set are lost.
    public uint Lost { get; init; }
    public long CutAt { get; init; } = Micros.Never;
    public bool OffersUdp { get; init; } = true;
    public Refusal? Refusal { get; init; }
}

// One login between a client and a server: a TLS link that delivers in pieces and may be cut, and UDP beside it.
sealed class DialWorld : IServerDialHost, IClientDialHost
{
    const long Ms = Micros.Millisecond;
    const long silenceLimit = 15 * Micros.Second;
    static readonly NetLimits limits = new(262_144, 65_536, 2_097_152);
    static readonly Route client = new(new NetAddress(7, 7), 0);

    readonly DialSetup setup;
    readonly SimRandom rng;
    readonly Side[] sides = [new(), new()];
    readonly SimClock.Alarm[] alarms;
    readonly PathId[] ids = Tests.Engine.End.Numbered(Tests.Engine.End.FirstIds);
    uint lost;

    // Everything one end has: its loop, the link's two sides and where its TLS bytes are.
    public sealed class Side
    {
        public LoopSide<Hardware> Loop { get; } =
            new(1, 64, 1 << 18, new PoisoningPool<Hardware>());
        public Link<Hardware> Link { get; }
        public WorkerLink<Hardware> Worker { get; }
        public List<ReceivedKind> Events { get; } = [];
        public List<byte[]> Messages { get; } = [];
        public ClosedSession? Closed { get; set; }
        public long LastArrival { get; set; }
        public bool HasEnded { get; set; }
        public bool KnowsEnd { get; set; }

        public Side()
        {
            Link = new Link<Hardware>(0, Loop.Lanes[0], limits.Queue);
            Worker = new WorkerLink<Hardware>(Link);
        }
    }

    public DialWorld(DialSetup setup)
    {
        this.setup = setup;
        lost = setup.Lost;
        rng = new SimRandom(setup.Seed);
        ServerDial = new ServerDial(this, Server.Worker, 0);
        ClientDial = new ClientDial(
            this,
            Client.Worker,
            new Hello(1, 262_144, "test", [1], []),
            0,
            NetTiming.LoginMicros
        );
        alarms =
        [
            new(Clock, () => Serve(isServer: false)),
            new(Clock, () => Serve(isServer: true)),
        ];
        Clock.At(0, () => Serve(isServer: false));
        Clock.At(0, () => Serve(isServer: true));
        Clock.At(setup.CutAt, Cut);
    }

    public SimClock Clock { get; } = new();
    public ServerDial ServerDial { get; }
    public ClientDial ClientDial { get; }
    public Side Client => sides[0];
    public Side Server => sides[1];
    public Refusal? Refused { get; private set; }
    public (DownCause Cause, bool WasDown)? Failed { get; private set; }
    public bool IsCut { get; private set; }
    public long BytesToClient { get; private set; }
    public long ReadyAt { get; private set; } = Micros.Never;

    public Refusal? Judge(Hello hello) => setup.Refusal;

    public (byte[] Message, QuicCore? Core) Welcome(Hello hello, long now)
    {
        var port = (ushort)(setup.OffersUdp ? 5_000 : 0);
        var message = Prologue.Write(1, 262_144, silenceLimit, port, ids, rng.Fill, out var offer);
        if (offer is null)
            return (message, null);
        var core = new QuicCore(
            Common(
                isServer: true,
                offer.ServerSecret.Seal(),
                offer.ClientSecret.Open(canEncryptTwice: true),
                new ServerPaths(
                    null,
                    new IssuedIds(offer.Ids, new Tests.Engine.CountingIds()),
                    rng.Fill
                ),
                new SilenceMeter(now, NetTiming.GivesUpAfter(isServer: true, silenceLimit)),
                now
            )
        );
        return (message, core);
    }

    public void OnRefused(Refusal refusal) => Refused = refusal;

    public void OnFailed(DownCause cause) => Failed = (cause, Client.Worker.IsDown);

    public void OnWelcome(Welcome welcome) { }

    public void CloseUdp() { }

    public QuicCore? CreateCore(Welcome welcome, UdpOffer offer, long now)
    {
        var silence = new SilenceMeter(
            now,
            NetTiming.GivesUpAfter(isServer: false, welcome.SilenceLimit)
        );
        var paths = new ClientPaths(
            new Tests.Engine.CountedSockets(opens: false),
            new HeldIds(offer.Ids),
            silence,
            0,
            false,
            rng.Fill,
            now
        );
        return new QuicCore(
            Common(
                isServer: false,
                offer.ClientSecret.Seal(),
                offer.ServerSecret.Open(canEncryptTwice: false),
                paths,
                silence,
                now
            )
        );
    }

    CoreSetup Common(
        bool isServer,
        PacketSealer sealer,
        PacketOpener opener,
        PathRules paths,
        SilenceMeter silence,
        long now
    ) =>
        new()
        {
            IsServer = isServer,
            Sealer = sealer,
            Opener = opener,
            Paths = paths,
            Silence = silence,
            SilenceLimit = silenceLimit,
            Link = sides[isServer ? 1 : 0].Worker,
            Limits = limits,
            AdmittedLimits = limits,
            PeerWindow = limits.Window,
            Pool = new PoisoningPool<Hardware>(),
            Speed = new Cubic(),
            Entropy = rng.Fill,
            Dials = true,
            Now = now,
        };

    void Cut()
    {
        IsCut = true;
        foreach (var side in sides)
            Clock.After(rng.Below(2_000) * Ms, () => EndLink(side));
    }

    void EndLink(Side side)
    {
        if (side.KnowsEnd)
            return;
        side.KnowsEnd = true;
        if (side == Server)
            ServerDial.OnLinkEnded();
        else
            ClientDial.OnLinkEnded();
        Serve(side == Server);
    }

    void Serve(bool isServer)
    {
        var (side, now) = (sides[isServer ? 1 : 0], Clock.Now);
        while (true)
        {
            var core = isServer ? ServerDial.Core : ClientDial.Core;
            if (isServer)
                ServerDial.OnTime(now);
            else
                ClientDial.OnTime(now);
            core?.Deliver(now);
            SendLink(side, isServer);
            Receive(side, isServer);
            var buffer = new byte[ShortPacket.Datagram];
            while (core?.Write(buffer, now, out var route) is > 0 and var size)
            {
                if (isServer && route != client)
                    throw new InvalidOperationException("the server wrote to nobody");
                SendPacket(buffer[..size], isServer);
            }
            side.Closed ??= core?.TakeClosed(now);
            if (side.Closed?.Tell(buffer, now) is > 0 and var said)
                SendPacket(buffer[..said], isServer);
            var dialAt = isServer ? ServerDial.Deadline : ClientDial.Deadline;
            var next = Math.Min(dialAt, core?.Deadline(now) ?? Micros.Never);
            if (side.Closed?.IsDone(now) == false)
                next = Math.Min(next, side.Closed.Deadline);
            if (next > now)
            {
                alarms[isServer ? 1 : 0].Set(next);
                return;
            }
            core?.OnDeadline(now);
        }
    }

    void SendLink(Side side, bool isServer)
    {
        var (outgoing, isDone) = isServer
            ? (ServerDial.Outgoing, ServerDial.IsLinkDone)
            : (ClientDial.Outgoing, ClientDial.IsLinkDone);
        var other = sides[isServer ? 0 : 1];
        while (outgoing.TryDequeue(out var message))
            for (var at = 0; at < message.Length; )
            {
                var piece = message[at..Math.Min(message.Length, at + rng.Between(1, 200))];
                at += piece.Length;
                Deliver(() => Hear(piece, !isServer));
            }
        if (!isDone || side.HasEnded)
            return;
        side.HasEnded = true;
        Deliver(() => EndLink(other));

        void Deliver(Action action)
        {
            if (IsCut)
                return;
            other.LastArrival = Math.Max(
                other.LastArrival,
                Clock.Now + setup.Delay + rng.Below((int)(5 * Ms))
            );
            Clock.At(
                other.LastArrival,
                () =>
                {
                    if (!IsCut)
                        action();
                }
            );
        }
    }

    void Hear(byte[] piece, bool isServer)
    {
        ReadOnlySpan<byte> bytes = piece;
        if (isServer)
            ServerDial.OnBytes(ref bytes, Clock.Now);
        else
            ClientDial.OnBytes(ref bytes, Clock.Now);
        Serve(isServer);
    }

    void SendPacket(byte[] packet, bool isServer)
    {
        BytesToClient += isServer ? packet.Length : 0;
        var isLost = (lost & 1) != 0;
        lost >>= 1;
        if (isLost)
            return;
        if (!(isServer ? setup.PassesDown : setup.PassesUp) || rng.Chance(setup.LossPercent))
            return;
        Clock.After(setup.Delay + rng.Below((int)(3 * Ms)), () => HearPacket(packet, !isServer));
    }

    void HearPacket(byte[] packet, bool isServer)
    {
        var side = sides[isServer ? 1 : 0];
        var core = isServer ? ServerDial.Core : ClientDial.Core;
        var answer = new byte[ShortPacket.Datagram];
        if (side.Closed is null)
            core?.OnPacket(packet, isServer ? client : default, Clock.Now);
        else if (
            side.Closed.OnPacket(packet, isServer ? client : default, answer) is > 0 and var size
        )
            SendPacket(answer[..size], isServer);
        Serve(isServer);
    }

    // A client's first message goes out the moment it is up, as a login ticket does.
    void Receive(Side side, bool isServer)
    {
        while (side.Loop.TryReceive(out var arrival))
        {
            if (arrival.Kind == ReceivedKind.Message)
            {
                var message = new byte[arrival.Length];
                arrival.Read(message);
                side.Messages.Add(message);
                continue;
            }
            // A login that never got up is nobody's business at the server.
            if (!isServer || side.Link.IsUp)
                side.Events.Add(arrival.Kind);
            if (arrival.Kind != ReceivedKind.Up || isServer)
                continue;
            ReadyAt = Clock.Now;
            side.Loop.AppendMessage(side.Link, "ticket"u8);
            side.Loop.Flush();
        }
    }
}
