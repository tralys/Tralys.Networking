namespace Tralys.Networking.Tests.Endpoints;

sealed record Heard(
    ReceivedKind Kind,
    Connection Connection,
    byte[] Bytes,
    DownCause Cause,
    uint Reason,
    string Text,
    string History
)
{
    public static Heard Of(Received received) =>
        new(
            received.Kind,
            received.Connection,
            received.Bytes.ToArray(),
            received.Cause,
            received.Reason,
            received.Text,
            received.DescribeHistory()
        );
}

static class HeardExtensions
{
    public static bool Has(this List<Heard> heard, ReceivedKind kind) =>
        heard.Exists(one => one.Kind == kind);

    public static int Count(this List<Heard> heard, ReceivedKind kind) =>
        heard.Count(one => one.Kind == kind);
}

record Guest(NetClient Client, List<Heard> Heard, Connection Connection)
{
    public bool IsUp => Heard.Has(ReceivedKind.Up);
    public bool IsDown => Heard.Has(ReceivedKind.Down);
}

abstract class Place<TGuest> : IDisposable
    where TGuest : Guest
{
    protected Place(NetServerOptions options)
    {
        Workers = options.Workers;
        Server = new NetServer(options);
    }

    public NetServer Server { get; protected set; }
    public int Workers { get; }
    public List<TGuest> Clients { get; } = [];
    public List<Heard> AtServer { get; } = [];
    public Action<Heard>? OnServer { get; set; }
    public bool KeepsHeard { get; set; } = true;
    public bool Receives { get; set; } = true;
    public bool ServerRuns { get; set; } = true;
    public bool FlushesAll { get; set; } = true;

    public abstract TimeSpan Now { get; }

    protected abstract TimeSpan Patience { get; }

    public abstract void Step();

    protected bool Turn()
    {
        var hasMoved = false;
        for (var i = 0; ServerRuns && i < Workers; i++)
            hasMoved |= Server.PumpWorker(i);
        while (Receives && Server.TryReceive(out var received))
        {
            var heard = Heard.Of(received);
            if (KeepsHeard)
                AtServer.Add(heard);
            OnServer?.Invoke(heard);
        }
        if (FlushesAll)
            Server.Flush();
        foreach (var (client, heard, _) in Clients)
        {
            hasMoved |= client.Pump();
            while (client.TryReceive(out var received))
                heard.Add(Heard.Of(received));
            client.Flush();
        }
        return hasMoved;
    }

    public TimeSpan Until(Func<bool> isDone, double? seconds = null)
    {
        var atMost = seconds is { } given ? TimeSpan.FromSeconds(given) : Patience;
        var began = Now;
        while (!isDone())
        {
            if (Now - began > atMost)
                throw new TimeoutException(
                    $"after {atMost}: server heard {string.Join(' ', AtServer.TakeLast(10).Select(one => one.Kind))}; clients {string.Join(" | ", Clients.Take(5).Select(one => string.Join(' ', one.Heard.TakeLast(5).Select(each => $"{each.Kind} {each.Cause} {each.Text}"))))}; {Server.Stats}"
                );
            Step();
        }
        return Now - began;
    }

    // Only right after Connect: an Up the server has heard already is not waited for again.
    public Connection LogIn(TGuest client)
    {
        var before = AtServer.Count(ReceivedKind.Up);
        Until(() => client.IsUp && AtServer.Count(ReceivedKind.Up) > before);
        return AtServer.Last(one => one.Kind == ReceivedKind.Up).Connection;
    }

    public void Dispose()
    {
        foreach (var client in Clients)
            client.Client.Dispose();
        Server.Dispose();
    }
}
