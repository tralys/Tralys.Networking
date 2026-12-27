using Tralys.Networking.Boundary;
using Tralys.Networking.Dialling;

namespace Tralys.Networking.Endpoints;

[Flags]
internal enum NetworkReport
{
    None = 0,
    SomeAddress = 1,
    OtherNetwork = 2,
}

internal sealed class ClientWorker(NetClientOptions options, Lane<Hardware> lane)
    : Worker<ClientSession>(lane, options.Time, options.StoodStill)
{
    readonly List<ClientDialling> dialling = [];
    readonly Lock gate = new();
    readonly List<ClientDialling> begun = [];
    NetworkReport reported;
    int isQuiet = 1;

    public NetClientOptions Options => options;
    public Counters Counters { get; } = new(options.Log, options.Time);

    // Any thread.
    public bool IsDisposed => Lane.IsDisposed;

    // Any thread.
    public bool IsQuiet => Volatile.Read(ref isQuiet) != 0;

    protected override bool HasSockets
    {
        get
        {
            foreach (var session in Sessions)
                if (session.HasSockets)
                    return true;
            return false;
        }
    }

    protected override bool HasPackets
    {
        get
        {
            foreach (var session in Sessions)
                if (session.HasPackets)
                    return true;
            return false;
        }
    }

    // Any thread. False once it is disposed.
    public bool TryDial(Connection connection, Hello hello, NetEndpoint server)
    {
        lock (gate)
        {
            // Asked in here, or whoever lets go of what has begun could miss this one.
            if (IsDisposed)
                return false;
            begun.Add(
                new ClientDialling(connection, hello, server, options, Clock, Lane.Bell.Wake)
            );
            Volatile.Write(ref isQuiet, 0);
        }
        Lane.Bell.Wake();
        return true;
    }

    // Any thread.
    public void OnNetworkChanged(NetworkReport report)
    {
        Interlocked.Or(ref reported, report);
        Lane.Bell.Wake();
    }

    protected override void TakeIn(long now)
    {
        var calendar = Clock.Calendar;
        foreach (var session in Sessions)
            if (session.LookAtCalendar(calendar, now))
                Touch(session);
        lock (gate)
        {
            dialling.AddRange(begun);
            begun.Clear();
        }
        for (var i = dialling.Count - 1; i >= 0; i--)
            if (dialling[i].TryFinish(out var dialled))
            {
                if (dialled is not null)
                    Add(new ClientSession(this, dialling[i], dialled, now));
                dialling.RemoveAt(i);
            }
        ReadPackets(Interlocked.Exchange(ref reported, NetworkReport.None), now);
    }

    void ReadPackets(NetworkReport report, long now)
    {
        // From the last to the first: one that fails is removed, and the last takes its place.
        for (var i = Sessions.Count - 1; i >= 0; i--)
        {
            var session = Sessions[i];
            if (report == NetworkReport.None && !session.HasPackets)
                continue;
            Touch(session);
            try
            {
                session.ReadPackets(now);
                if (report != NetworkReport.None)
                    session.OnNetworkChanged(report.HasFlag(NetworkReport.OtherNetwork), now);
            }
            catch (Exception fault)
            {
                End(session, fault);
            }
        }
    }

    protected override void EndPass(long now)
    {
        var isTold = dialling.Count == 0;
        foreach (var session in Sessions)
            isTold &= session is { Link.IsDown: true, MayStillTell: false };
        lock (gate)
            Volatile.Write(ref isQuiet, isTold && begun.Count == 0 ? 1 : 0);
        base.EndPass(now);
        Counters.Tell();
    }

    protected override void OnFault(Exception fault) =>
        options.Log?.Invoke($"a connection failed: {fault}");

    protected override void LetGo()
    {
        lock (gate)
            dialling.AddRange(begun);
        foreach (var dial in dialling)
        {
            dial.Connection.Link.RequestClose(ClientSession.CutOff);
            dial.End();
        }
        Volatile.Write(ref isQuiet, 1);
    }
}
