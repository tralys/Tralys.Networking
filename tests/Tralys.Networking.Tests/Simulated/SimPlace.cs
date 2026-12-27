using System.Net;
using Tralys.Networking.Testing;
using Tralys.Networking.Tests.Endpoints;

namespace Tralys.Networking.Tests.Simulated;

sealed record SimGuest(SimDevice Device, NetClient Client, List<Heard> Heard, Connection Connection)
    : Guest(Client, Heard, Connection);

sealed class SimPlace : Place<SimGuest>
{
    static readonly TimeSpan step = TimeSpan.FromMilliseconds(5);

    readonly NetServerOptions options;

    // A server that guesses its pauses can be held while everybody else goes on.
    public SimPlace(
        ulong seed,
        Func<NetServerOptions, NetServerOptions>? change = null,
        bool guessesPauses = false
    )
        : this(seed, new SimTime(), Changed(change), guessesPauses) { }

    SimPlace(ulong seed, SimTime time, NetServerOptions options, bool guessesPauses)
        : this(new SimNetwork(seed, time), time, options, guessesPauses) { }

    SimPlace(SimNetwork network, SimTime time, NetServerOptions options, bool guessesPauses)
        : base(
            network.Attach(options, "sim") is var attached && guessesPauses
                ? attached with
                {
                    StoodStill = null,
                }
                : attached
        ) => (Network, Time, this.options) = (network, time, options);

    static NetServerOptions Changed(Func<NetServerOptions, NetServerOptions>? change)
    {
        var options = new NetServerOptions
        {
            Listen = new IPEndPoint(IPAddress.Any, 0),
            UdpPorts = [0],
        };
        return change?.Invoke(options) ?? options;
    }

    public SimTime Time { get; }
    public SimNetwork Network { get; }

    public override TimeSpan Now => Time.GetElapsedTime(0);

    protected override TimeSpan Patience => TimeSpan.FromSeconds(30);

    public SimGuest Connect(
        SimPath? path = null,
        Func<NetClientOptions, NetClientOptions>? change = null,
        string host = "sim",
        bool guessesPauses = false
    )
    {
        var device = Network.AddDevice(path);
        var options = Network.Attach(new NetClientOptions(), device, guessesPauses);
        var client = new NetClient(change?.Invoke(options) ?? options);
        var connection = client.Connect(new NetEndpoint(host, Server.LocalEndPoint.Port), "hi"u8);
        Clients.Add(new SimGuest(device, client, [], connection));
        return Clients[^1];
    }

    public void Restart(
        TimeSpan away = default,
        Func<NetServerOptions, NetServerOptions>? change = null
    )
    {
        var listen = Server.LocalEndPoint;
        Server.Dispose();
        Pass(away);
        var next = change?.Invoke(options) ?? options;
        Server = new NetServer(Network.Attach(next with { Listen = listen }, "sim"));
    }

    public void Remove(SimGuest client)
    {
        client.Client.Dispose();
        Clients.Remove(client);
    }

    public void Settle()
    {
        while (Network.Deliver() | Turn()) { }
    }

    public void Pass(TimeSpan time)
    {
        var end = Now + time;
        while (Now < end)
        {
            Settle();
            var next = Network.UntilNext is { } soon && soon < step ? soon : step;
            next = next < end - Now ? next : end - Now;
            Time.Advance(next > TimeSpan.Zero ? next : TimeSpan.FromTicks(1));
        }
        Settle();
    }

    public override void Step() => Pass(step);
}
