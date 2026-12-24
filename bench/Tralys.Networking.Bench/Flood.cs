using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using Tralys.Networking.Endpoints;
using Tralys.Networking.Links;
using Tralys.Networking.Udp;

namespace Tralys.Networking.Bench;

sealed record FloodOptions
{
    // Connections a second that say nothing, and from how many networks. One is the players' own address.
    public int PerSecond { get; init; } = 5_000;
    public int Networks { get; init; } = 1;
    public int LoginsPerSecond { get; init; } = 20;
    public int Seconds { get; init; } = 15;

    // From a player's TCP connection to its first bytes. A client that has just started takes that long to make them.
    public int HelloAfterMs { get; init; } = 10;
}

// Players log in while strangers open connections and say nothing.
sealed class Flood(FloodOptions options)
{
    static readonly TimeSpan strangersStay = TimeSpan.FromSeconds(3);

    readonly List<double> logins = [];
    readonly List<string> failures = [];
    int lostTries;
    long tried;
    long connected;
    volatile bool isOver;
    volatile bool isStopping;

    public void Run()
    {
        using var server = new NetServer(
            new NetServerOptions { Listen = new IPEndPoint(IPAddress.IPv6Any, 0), UdpPorts = [0] }
        );
        var port = server.LocalEndPoint.Port;
        var players = new Thread(() => Players(port));
        var threads = new List<Thread>
        {
            new(() =>
            {
                while (!isStopping)
                    if (!server.PumpWorker(0))
                        server.ParkWorker(0, TimeSpan.FromMilliseconds(50));
            }),
            new(() => Strangers(port)),
            players,
        };
        foreach (var thread in threads)
            thread.Start();
        var (began, most, before) = (Stopwatch.GetTimestamp(), 0, GC.GetTotalMemory(true));
        while (!isOver || players.IsAlive)
        {
            isOver = Stopwatch.GetElapsedTime(began).TotalSeconds >= options.Seconds;
            while (server.TryReceive(out var received))
                if (received.Kind == ReceivedKind.Up)
                    received.Connection.Admit();
            server.Flush();
            most = Math.Max(most, server.Stats.NotLoggedIn);
            server.Park(TimeSpan.FromMilliseconds(5));
        }
        isStopping = true;
        var took = Stopwatch.GetElapsedTime(began).TotalSeconds;
        foreach (var thread in threads)
            thread.Join();
        logins.Sort();
        Console.WriteLine(
            $"{connected / took:N0} silent connections a second from {options.Networks:N0} networks, {tried - connected:N0} of {tried:N0} never got through"
        );
        Console.WriteLine(
            $"players         {logins.Count - failures.Count} of {logins.Count} logged in, half {Within(0.5)}, 99% {Within(0.99)}"
        );
        Console.WriteLine(
            $"                {lostTries} tries came to nothing and were made again, first bytes {options.HelloAfterMs} ms after the connection"
        );
        foreach (var why in failures.GroupBy(why => why))
            Console.WriteLine($"                {why.Count()} failed: {why.Key}");
        Console.WriteLine(
            $"not logged in   {most:N0} at most; {(GC.GetTotalMemory(true) - before) >> 10:N0} KiB more held at the end; {server.Stats}"
        );
    }

    string Within(double part) =>
        logins.Count == 0 ? "of nobody"
        : logins[(int)((logins.Count - 1) * part)] is var took && double.IsFinite(took)
            ? $"within {took:0} ms"
        : "never";

    void Strangers(int port)
    {
        var open = new Queue<(long At, Socket Socket)>();
        var server = new IPEndPoint(IPAddress.Loopback, port);
        var began = Stopwatch.GetTimestamp();
        for (var number = 0L; !isStopping; )
        {
            var due = (long)(Stopwatch.GetElapsedTime(began).TotalSeconds * options.PerSecond);
            for (; number < due; number++)
            {
                var socket = new Socket(
                    AddressFamily.InterNetwork,
                    SocketType.Stream,
                    ProtocolType.Tcp
                )
                {
                    Blocking = false,
                    LingerState = new LingerOption(enable: true, seconds: 0),
                };
                tried++;
                try
                {
                    var network = (int)(number % options.Networks);
                    socket.Bind(
                        new IPEndPoint(
                            new IPAddress([127, (byte)(network >> 8), (byte)network, 1]),
                            0
                        )
                    );
                    socket.Connect(server);
                }
                catch (SocketException error) when (error.SocketErrorCode == SocketError.WouldBlock)
                { }
                catch (SocketException)
                {
                    socket.Dispose();
                    continue;
                }
                open.Enqueue((Stopwatch.GetTimestamp(), socket));
            }
            while (
                open.TryPeek(out var oldest) && Stopwatch.GetElapsedTime(oldest.At) > strangersStay
            )
                LetGo(open.Dequeue().Socket);
            Thread.Sleep(1);
        }
        foreach (var (_, socket) in open)
            LetGo(socket);
    }

    // A server whose queue of new connections is full says nothing, and the connection stays half made.
    void LetGo(Socket socket)
    {
        if (socket.Poll(0, SelectMode.SelectWrite))
            connected++;
        socket.Dispose();
    }

    void Players(int port)
    {
        var clients = new List<(NetClient Client, long At)>();
        var settings = new NetClientOptions
        {
            Log = _ => Interlocked.Increment(ref lostTries),
            Network = new SlowHello(TimeSpan.FromMilliseconds(options.HelloAfterMs)),
        };
        var next = Stopwatch.GetTimestamp();
        while (!isOver || clients.Count > 0)
        {
            if (!isOver && Stopwatch.GetTimestamp() >= next)
            {
                next += Stopwatch.Frequency / options.LoginsPerSecond;
                var client = new NetClient(settings);
                client.Connect(new NetEndpoint("127.0.0.1", port), []);
                clients.Add((client, Stopwatch.GetTimestamp()));
            }
            for (var i = clients.Count - 1; i >= 0; i--)
            {
                var (client, at) = clients[i];
                client.Pump();
                if (!client.TryReceive(out var received))
                    continue;
                var isUp = received.Kind == ReceivedKind.Up;
                logins.Add(
                    isUp ? Stopwatch.GetElapsedTime(at).TotalMilliseconds : double.PositiveInfinity
                );
                if (!isUp)
                    failures.Add($"{received.Cause} {received.Text}");
                client.Dispose();
                clients.RemoveAt(i);
            }
            Thread.Sleep(1);
        }
    }

    sealed class SlowHello(TimeSpan after) : IClientNetwork
    {
        public IUdpPort? OpenUdp(IPAddress source, int bufferBytes) =>
            SystemNetwork.Instance.OpenUdp(source, bufferBytes);

        public IPAddress? SourceTo(NetAddress to) => SystemNetwork.Instance.SourceTo(to);

        public Task<Dialled> Dial(
            NetEndpoint server,
            NetClientOptions options,
            CancellationToken stop
        )
        {
            var tls = TlsSettings.ForClient(server.Host, options.Roots, options.Certificate);
            tls.LocalCertificateSelectionCallback = [return: MaybeNull]
            (_, _, _, _, _) =>
            {
                Thread.Sleep(after);
                return null;
            };
            return Task.Run(() => Dialler.Dial(server, tls, options, stop));
        }
    }
}
