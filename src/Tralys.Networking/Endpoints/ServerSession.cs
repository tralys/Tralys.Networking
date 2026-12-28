using Tralys.Networking.Boundary;
using Tralys.Networking.Dialling;
using Tralys.Networking.Engine;
using Tralys.Networking.Paths;
using Tralys.Networking.Records;
using Tralys.Networking.Speed;

namespace Tralys.Networking.Endpoints;

internal sealed class ServerSession : Session<ServerSession>, IServerDialHost, IIdRegistry
{
    readonly ServerWorker worker;
    readonly Connection connection;
    readonly Admission admission;
    readonly ushort udpPort;
    readonly EntropySource entropy;
    long forged;

    public ServerSession(ServerWorker worker, Accepted client, Connection connection, long now)
        : base(worker, client.Transport, new WorkerLink<Hardware>(connection.Link, worker.Clock))
    {
        (this.worker, this.connection, admission) = (worker, connection, client.Admission);
        udpPort = client.OffersUdp ? worker.PublishedPort : (ushort)0;
        entropy = client.Entropy ?? worker.Entropy;
        Dial = new ServerDial(this, Link, now);
        Link.SetAddress(new PeerAddress(admission.Address));
        if (!admission.TryHandOver(Evict, worker.Clock))
            Evict();
    }

    protected override Dial Dial { get; }
    protected override bool IsCutOff => admission.HasLeft;
    protected override bool IsStranger => !Link.IsAdmitted;

    // Any thread: a newcomer has its place.
    void Evict()
    {
        connection.Link.RequestClose(CloseWord.MadeRoom);
        Queue();
    }

    public Refusal? Judge(Hello hello)
    {
        admission.EndHandshake();
        var refusal = worker.Judge(hello, admission.Address);
        if (refusal is null)
            connection.Hello = hello.Application;
        else
            worker.Counters.Add(Counted.Refused);
        return refusal;
    }

    public (byte[] Message, QuicCore? Core) Welcome(Hello hello, long now)
    {
        connection.OfferedUdpPort = udpPort;
        var ids = new PathId[udpPort == 0 ? 0 : HeldIds.Limit];
        for (var i = 0; i < ids.Length; i++)
            ids[i] = Issue(i);
        var message = Prologue.Write(
            Prologue.Version,
            (uint)worker.BeforeLogin.Window,
            worker.SilenceLimit,
            udpPort,
            ids,
            entropy,
            out var offer
        );
        if (offer is null)
            return (message, null);
        var core = new QuicCore(
            new CoreSetup
            {
                IsServer = true,
                Sealer = offer.ServerSecret.Seal(),
                Opener = offer.ClientSecret.Open(canEncryptTwice: true),
                Paths = new ServerPaths(null, new IssuedIds(ids, this), entropy),
                Silence = new SilenceMeter(
                    now,
                    NetTiming.GivesUpAfter(isServer: true, worker.SilenceLimit)
                ),
                SilenceLimit = worker.SilenceLimit,
                Link = Link,
                Limits = worker.BeforeLogin,
                AdmittedLimits = worker.AfterLogin,
                PeerWindow = hello.Window,
                Pool = worker.ReceivePool,
                Speed = new Cubic(),
                Entropy = entropy,
                Dials = true,
                Now = now,
            }
        );
        return (message, core);
    }

    public PathId Issue(long sequence) => worker.IssueId(this, sequence);

    public void Remove(ulong id) => worker.RemoveId(id);

    public void OnPacket(Span<byte> packet, NetAddress from, long now)
    {
        if (IsClosed)
        {
            OnLatePacket(packet, new Route(from, 0));
            return;
        }
        Core?.OnPacket(packet, new Route(from, 0), now);
        admission.Hear();
    }

    // The dial is told at once, or a hello that waits on the link would still get in.
    public void Stop(CloseWord word, long now)
    {
        Link.Link.RequestClose(word);
        Dial.OnTime(now);
    }

    protected override RecordCore? CreateRecords(long now) =>
        Dial.At != Dial.Stage.OnTls
            ? null
            : new RecordCore(
                new SessionSetup
                {
                    IsServer = true,
                    Link = Link,
                    Limits = worker.BeforeLogin,
                    AdmittedLimits = worker.AfterLogin,
                    Pool = worker.ReceivePool,
                    SilenceLimit = worker.SilenceLimit,
                    Now = now,
                }
            );

    protected override void Send(ReadOnlySpan<byte> packets, Route to) =>
        worker.Send(packets, to.Remote);

    protected override void OnHeard() => admission.Hear();

    protected override void OnDown()
    {
        // It may be the one that has to make room for what it leaves behind.
        var wasCutOff = IsCutOff;
        admission.EndSession();
        switch (Link.Why.Cause)
        {
            case DownCause.Timeout when !wasCutOff:
                worker.Counters.Add(Counted.TimedOut);
                break;
            case DownCause.Overflow:
                worker.Counters.Add(Counted.Overflowed);
                break;
        }
    }

    protected override void Report()
    {
        base.Report();
        if (Core is not { } core)
            return;
        worker.Counters.Add(Counted.Forged, core.Forgeries - forged);
        forged = core.Forgeries;
    }

    public override void Dispose()
    {
        admission.Leave();
        base.Dispose();
    }
}
