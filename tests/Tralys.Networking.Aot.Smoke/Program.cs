using System.Diagnostics;
using System.Net;
using Tralys.Networking;
using Tralys.Networking.WebSockets;

const uint Goodbye = 7;
var message = new byte[50_000];
new Random(1).NextBytes(message);

foreach (var carrier in (string[])["udp", "tls", "websocket"])
{
    if (Failure(carrier) is not { } failure)
        continue;
    Console.Error.WriteLine($"FAIL: {carrier}: {failure}");
    return 1;
}
Console.WriteLine("OK");
return 0;

// One session: a login, a message there and back, and a goodbye.
string? Failure(string carrier)
{
    var log = new List<string>();
    using var server = new NetServer(
        new NetServerOptions
        {
            Listen = new IPEndPoint(IPAddress.IPv6Any, 0),
            UdpPorts = carrier == "udp" ? [0] : [],
            Log = log.Add,
            Faulted = fault => log.Add(fault.ToString()),
        }
    );
    using var listener = new WebSocketListener(
        server,
        new WebSocketListenerOptions { Listen = new IPEndPoint(IPAddress.Loopback, 0), Path = "/" }
    );
    var options = new NetClientOptions { Log = log.Add };
    if (carrier == "websocket")
        options = WebSocketClient.Over(
            options,
            new Uri($"ws://127.0.0.1:{listener.LocalEndPoint.Port}/")
        );
    using var client = new NetClient(options);
    var connection = client.Connect(new NetEndpoint("localhost", server.LocalEndPoint.Port), []);
    var hasReturned = false;
    for (var started = Stopwatch.GetTimestamp(); ; )
    {
        if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(20))
            return $"timed out; {string.Join("; ", log)}";
        var hasMoved = server.PumpWorker(0) | client.Pump();
        while (server.TryReceive(out var received))
            if (received.Kind == ReceivedKind.Up)
                received.Connection.Admit();
            else if (received.Kind == ReceivedKind.Message)
                received.Connection.Append(received.Bytes);
            else if (received.Kind == ReceivedKind.Down)
                return hasReturned && received is { Cause: DownCause.PeerReason, Reason: Goodbye }
                    ? null
                    : $"the server lost it: {received.Cause}, {received.Text}";
        while (client.TryReceive(out var received))
            if (received.Kind == ReceivedKind.Up)
                connection.Append(message);
            else if (received is { Kind: ReceivedKind.Down, Cause: not DownCause.Local })
                return $"the client lost it: {received.Cause}, {received.Text}";
            else if (received.Kind == ReceivedKind.Message)
            {
                if (!received.Bytes.SequenceEqual(message))
                    return "the message changed on the way";
                if (connection.Stats.IsOnUdp != (carrier == "udp"))
                    return "it is not on the carrier it should be on";
                hasReturned = true;
                connection.Close(Goodbye, CloseMode.Drain);
            }
        server.Flush();
        client.Flush();
        if (!hasMoved)
            server.ParkWorker(0, TimeSpan.FromMilliseconds(1));
    }
}
