using System.Collections.Concurrent;
using System.Net.Sockets;
using Tralys.Networking.Boundary;
using Tralys.Networking.Dialling;
using Tralys.Networking.Links;
using Tralys.Networking.Packets;
using Tralys.Networking.Paths;
using Tralys.Networking.Udp;

namespace Tralys.Networking.Endpoints;

// A client that has a link, and what is known of it. A simulated one brings random numbers of its own, or its draws would change its neighbours'.
internal readonly record struct Accepted(
    ILinkTransport Transport,
    Admission Admission,
    string? CertifiedName = null,
    bool OffersUdp = true,
    EntropySource? Entropy = null
);

internal sealed class ServerWorker : Worker<ServerSession>
{
    readonly NetServerOptions options;
    readonly LoopSide<Hardware> loop;
    readonly LoopThread thread;
    readonly IUdpPort? socket;
    readonly ConcurrentQueue<Accepted> accepted = new();
    readonly Dictionary<ulong, ServerSession> byId = [];
    readonly IdKey idKey;
    readonly ResetLimit? resets;
    readonly byte[] reset = new byte[StatelessReset.Largest];
    readonly long mostReceived;
    long numbered;
    CloseWord drain;
    bool isDrained;

    public ServerWorker(
        NetServerOptions options,
        LoopSide<Hardware> loop,
        LoopThread thread,
        Counters counters,
        int number,
        IUdpPort? socket
    )
        : base(loop.Lanes[number], options.Time, options.StoodStill)
    {
        (this.options, this.loop, this.thread, this.socket) = (options, loop, thread, socket);
        Counters = counters;
        PublishedPort = socket is null
            ? (ushort)0
            : options.PublishedUdpPorts?[number] ?? (ushort)socket.Port;
        idKey = MakeIdKey(options, socket?.Port ?? 0);
        resets = options.ResetKey.IsEmpty ? null : new ResetLimit(Clock.Now);
        mostReceived = options.ReceiveMemory / options.Workers / Block.Size;
        numbered = number;
    }

    // Without a key clients get tokens all the same, and they have to be such as nobody can guess.
    static IdKey MakeIdKey(NetServerOptions options, int port)
    {
        if (!options.ResetKey.IsEmpty)
            return new IdKey(options.ResetKey.Span, (ushort)port);
        Span<byte> unknown = stackalloc byte[PacketSecret.Size];
        options.Entropy(unknown);
        return new IdKey(unknown, (ushort)port);
    }

    public long SilenceLimit => options.SilenceLimitMicros;
    public NetLimits BeforeLogin => options.BeforeLogin;
    public NetLimits AfterLogin => options.AfterLogin;
    public EntropySource Entropy => options.Entropy;
    public Counters Counters { get; }

    // Where this worker's clients are told to send, or 0 when it has no UDP to offer.
    public ushort PublishedPort { get; private set; }

    public int IdCount => byId.Count;

    // Any thread.
    public int SessionCount => ServedCount + accepted.Count;

    protected override bool HasSockets => socket is not null;
    protected override bool HasPackets => socket?.Wait(0) == true;

    // Any thread.
    public void Accept(Accepted client)
    {
        accepted.Enqueue(client);
        Lane.Bell.Wake();
        // Whoever cleaned up may have done so just before.
        if (Lane.IsDisposed)
            LetGoAccepted();
    }

    public Refusal? Judge(Hello hello, NetAddress from)
    {
        if (
            hello.Version != Prologue.Version
            || !hello.Fingerprints.AsSpan().SequenceEqual(options.Fingerprints.ToArray())
        )
            return new Refusal(NetReason.Outdated, options.OutdatedText);
        var refusal = options.Judge?.Invoke(
            new ClientHello
            {
                BuildId = hello.BuildId,
                Fingerprints = hello.Fingerprints,
                Application = hello.Application,
                From = from,
            }
        );
        if (refusal is not null)
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(refusal.Reason, NetReason.First);
        return refusal;
    }

    public PathId IssueId(ServerSession session, long sequence)
    {
        while (true)
        {
            var id = idKey.Draw(Entropy);
            if (byId.TryAdd(id, session))
                return new PathId(sequence, id, idKey.TokenOf(id));
        }
    }

    public void RemoveId(ulong id) => byId.Remove(id);

    public void Send(ReadOnlySpan<byte> packets, NetAddress to)
    {
        var refused = socket?.Send(packets, to) ?? SocketError.Success;
        if (refused != SocketError.Success)
            Counters.Add(Counted.SendErrors, refused);
    }

    protected override void TakeIn(long now)
    {
        // Read before the queue is emptied, or all could be said to be gone while one still waits in it.
        var asked = Lane.DrainRequest;
        while (accepted.TryDequeue(out var client))
            Open(client, now);
        ReadPackets(now);
        if (asked == drain)
            return;
        drain = asked;
        foreach (var session in Sessions)
            session.Stop(drain, now);
    }

    protected override void EndPass(long now)
    {
        if (ReceivePool.Rented > mostReceived)
            EndHoarder(now);
        if (drain.IsSet && !isDrained && IsEmptied())
        {
            isDrained = true;
            Lane.MarkDrained();
        }
        base.EndPass(now);
        Counters.Tell();
    }

    // Once the time to say goodbye is over, nobody waits for those still saying it.
    bool IsEmptied()
    {
        foreach (var session in Sessions)
            if (!session.Link.IsDown || (session.MayStillTell && !drain.IsAbort))
                return false;
        return true;
    }

    void Open(Accepted client, long now)
    {
        var link = new Link<Hardware>(Sessions.Count, Lane, BeforeLogin.Queue);
        var connection = new Connection(
            new ConnectionId(numbered += options.Workers),
            link,
            loop,
            thread,
            AfterLogin.Queue,
            client.Admission
        )
        {
            CertifiedName = client.CertifiedName,
            SilenceLimit = options.SilenceLimit,
        };
        var session = new ServerSession(this, client, connection, now);
        Add(session);
        if (Lane.DrainRequest is { IsSet: true } asked)
            session.Stop(asked, now);
    }

    void ReadPackets(long now)
    {
        if (socket is null)
            return;
        for (var left = Clock.PacketsPerPass; left > 0; left--)
        {
            if (!socket.TryReceive(Incoming, out var length, out var from))
                break;
            if (!ShortPacket.TryReadId(Incoming.AsSpan(0, length), out var id))
                continue;
            if (!byId.TryGetValue(id, out var session))
            {
                Counters.Add(Counted.UnknownIds);
                TellForgotten(Incoming.AsSpan(0, length), id, from, now);
                continue;
            }
            try
            {
                session.OnPacket(Incoming.AsSpan(0, length), from, now);
                Touch(session);
            }
            catch (Exception fault)
            {
                End(session, fault);
            }
        }
        if (!socket.IsDead || PublishedPort == 0)
            return;
        PublishedPort = 0;
        options.Log?.Invoke(
            $"the system took the socket of UDP port {socket.Port} away: its players are lost, and whoever comes stays on TLS until there is a new server"
        );
    }

    // Never for an id that somebody here still has: its token would end that session.
    void TellForgotten(ReadOnlySpan<byte> packet, ulong id, NetAddress from, long now)
    {
        if (
            resets is null
            || StatelessReset.SizeFor(packet) is not (> 0 and var size)
            || !idKey.HasDrawn(id)
            || !resets.TrySpend(id, now)
        )
            return;
        var told = reset.AsSpan(0, size);
        StatelessReset.Write(told, idKey.TokenOf(id), Entropy);
        Send(told, from);
    }

    // Too much waits for the loop: whoever has sent most of it goes, those not logged in first.
    void EndHoarder(long now)
    {
        ServerSession? worst = null;
        foreach (var session in Sessions)
            if (
                session is { Link.IsDown: false, ReceivedBlocks: > 0 }
                && (worst is null || IsWorse(session, worst))
            )
                worst = session;
        if (worst is null)
            return;
        worst.Stop(CloseWord.Abort(NetReason.Overflow, DownCause.Overflow), now);
        Serve(worst, now);
    }

    static bool IsWorse(ServerSession session, ServerSession than) =>
        session.Link.IsAdmitted == than.Link.IsAdmitted
            ? session.ReceivedBlocks > than.ReceivedBlocks
            : !session.Link.IsAdmitted;

    protected override void OnFault(Exception fault)
    {
        Counters.Add(Counted.Faults);
        options.Faulted?.Invoke(fault);
    }

    protected override void LetGo()
    {
        LetGoAccepted();
        socket?.Dispose();
        idKey.Dispose();
        // Even without a drain: the loop may be asleep, and nobody else is left to wake it.
        Lane.MarkDrained();
    }

    void LetGoAccepted()
    {
        while (accepted.TryDequeue(out var client))
        {
            client.Admission.Leave();
            client.Transport.Dispose();
        }
    }
}
