# Tralys.Networking

A network transport for games, in managed C#. A server and its clients exchange messages that arrive reliably, in order and encrypted. They travel over UDP in QUIC's packets, or over TLS where UDP is blocked. There is no native code, and once warm a packet on UDP costs no allocation.

| Package | For |
|---|---|
| `Tralys.Networking` | Servers and clients |
| `Tralys.Networking.WebSockets` | .NET clients in a browser, behind a proxy that ends TLS |
| `Tralys.Networking.Testing` | Whole servers and clients in one test, on a simulated network and clock, and a bad network for real clients |

Targets `net11.0`. Works trimmed and with NativeAOT.

## Does it fit?

It fits a game whose clients talk to a server, and which wants every message to arrive. It does not do:

- **Unreliable or unordered messages.** A connection is one stream, so a lost packet holds up what was sent after it until it is sent again.
- **Peer to peer.** There is no relay and no way through a NAT. Clients dial a server with an open TCP port.
- **Bulk transfer.** Over UDP each side of a connection sends at most 1 MiB/s.
- **Other QUIC stacks.** The login is not QUIC's, so both ends have to use this library.
- **Accounts, reconnecting, serialization.** These are the application's.

## Status

**New: no players have used it, and nobody outside the project has reviewed its protocol or code for security.** [The threat model](https://github.com/tralys/Tralys.Networking/blob/master/docs/threat-model.md) says what it is meant to stop. The API and the protocol may change in any 0.x version.

A release is tested on Linux (x64, ARM64), Windows (x64) and macOS (ARM64) before it is published. Android, iOS and the browser are untested.

## Install

```sh
dotnet add package Tralys.Networking
```

## Use

A server that sends back whatever it receives:

```csharp
using System.Net;
using Tralys.Networking;

using var server = new NetServer(new NetServerOptions
{
    Listen = new IPEndPoint(IPAddress.IPv6Any, 5816), // TCP, where clients log in
    UdpPorts = [5816],                                // one for each worker
    Log = Console.WriteLine,
});

new Thread(() =>
{
    while (!server.IsDisposed)
        if (!server.PumpWorker(0))
            server.ParkWorker(0, TimeSpan.FromMilliseconds(50));
}).Start();

var isStopping = false;
Console.CancelKeyPress += (_, key) => key.Cancel = isStopping = true;

while (!server.IsDrained)
{
    if (isStopping && server.IsAccepting)
        server.BeginDrain(reason: 0, atMost: TimeSpan.FromSeconds(5));
    while (server.TryReceive(out var received))
        switch (received.Kind)
        {
            case ReceivedKind.Up:
                received.Connection.Admit();
                break;
            case ReceivedKind.Message:
                received.Connection.Append(received.Bytes);
                break;
        }
    server.Flush();
    server.Park(TimeSpan.FromMilliseconds(50));
}
```

A client that says hello, waits for the answer and leaves:

```csharp
using System.Text;
using Tralys.Networking;

using var client = new NetClient(new NetClientOptions { Log = Console.WriteLine });
var connection = client.Connect(new NetEndpoint("localhost", 5816), hello: []);
connection.Append("hello"u8);

while (!client.IsDrained)
{
    client.Flush();
    client.Pump();
    while (client.TryReceive(out var received))
        switch (received.Kind)
        {
            case ReceivedKind.Message:
                Console.WriteLine($"{Encoding.UTF8.GetString(received.Bytes)}, on UDP: {connection.Stats.IsOnUdp}");
                connection.Close(reason: 0, CloseMode.Drain);
                break;
            case ReceivedKind.Down:
                Console.WriteLine($"over: {received.Cause} {received.Text}");
                break;
        }
    client.Park(TimeSpan.FromMilliseconds(16));
}
```

In a game, call `Flush` and `TryReceive` every frame, and leave out `Park` there. `Pump` can go into the frame too, but only where no frame ever takes seconds: a client that is not pumped answers nobody, and after its server's `SilenceLimit`, 15 seconds unless set, it is let go. A game that may stall for that long, as when it loads, gives `Pump` a thread of its own:

```csharp
new Thread(() =>
{
    while (!isQuitting) // set it before the client is disposed
        if (!client.Pump())
            client.Park(TimeSpan.FromMilliseconds(50));
}) { IsBackground = true }.Start();
```

- `Append` copies the message into a queue and never waits. A connection whose queue overflows, at 2 MiB unless set and at 128 KiB while a server has yet to `Admit` it, is closed with `DownCause.Overflow`, and so are those that hold the most once all of them together pass `SendMemory`.
- `Fits` says beforehand whether a message can be appended without closing anybody. A game that would rather leave out an update than lose a player asks it before each `Append`. When a whole network stalls and `SendMemory` runs low, those who take nothing are refused first, and the others play on.
- `Admit` says that the application knows the client. Until then it may send messages of up to 8 KiB, then 64 KiB, a full server may drop it for a newcomer, and off UDP each `PumpWorker` takes no more than one read from it. A real server reads a login ticket from the first message before it admits. The client cannot tell when that was, so it sends nothing larger until the server has answered.
- `Received.Bytes` are valid until the next `TryReceive`.
- To stop a server, call `BeginDrain` on the loop's thread, go on as before until `IsDrained`, then dispose it. Its workers pump until then, and their threads end on `IsDisposed`, as a thread that pumps a client does on the client's.

## Threads

The library starts none, though logins run on .NET's thread pool. The application calls it from its own:

| Thread | Calls |
|---|---|
| The loop, one | `TryReceive`, `Park`, `Flush`, `BeginDrain`, `Connect`, and everything on `Connection` |
| One for each of `Workers` at a server | `PumpWorker` and `ParkWorker` with its own number |
| At a client, one of its own, or the loop if that never stalls for seconds | `Pump` and `Park` |
| Any | `Connection.Close`, `IsOpen` and `Stats`, `NetServer.Stats`, `NetClient.OnNetworkChanged` and `OnAddressesChanged`, and `IsDisposed` and `Dispose` on both |

The first thread to use the loop keeps it, and any other gets an `InvalidOperationException`. So does a second thread that pumps or parks a worker, or a client, while the first is inside. Where one thread receives and another appends, each holds `using (server.TakeLoop())` meanwhile. The callbacks in the options may come on any thread, and must not wait.

## Certificates

On one machine none is needed: the server makes its own, and a client accepts any from `localhost` or a loopback address. Everywhere else the server's certificate has to name the host that clients dial and come from one of the client's `Roots`. A root of your own will do. With OpenSSL 3:

```sh
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -noenc -days 3650 -subj "/CN=My game" -keyout root.key -out root.pem
openssl req -newkey ec -pkeyopt ec_paramgen_curve:P-256 -noenc -subj "/CN=game.example.com" -addext "subjectAltName=DNS:game.example.com" -keyout server.key -out server.csr
openssl x509 -req -in server.csr -CA root.pem -CAkey root.key -days 90 -copy_extensions copy -out server.pem
openssl pkcs12 -export -inkey server.key -in server.pem -passout pass: -out server.pfx
```

```csharp
// NetServerOptions
Certificate = X509CertificateLoader.LoadPkcs12FromFile("server.pfx", password: ""),
// NetClientOptions
Roots = [X509CertificateLoader.LoadCertificateFromFile("root.pem")],
```

Keep `root.key` offline. Revocation is not checked, so give certificates short lives, and ship clients with a second root to change over to. For servers that log in to each other, `ClientRoots` asks clients for a certificate too, and `Connection.CertifiedName` says whose it is.

## UDP, TLS and WebSockets

Every login goes over TLS to `Listen`. Then the client tries the UDP port, and after 3 seconds without an answer it stays on TLS. The application does nothing different, and `Connection.Stats.IsOnUdp` says which it is. Open both the TCP and the UDP port in the firewall. At a server `Connection.OfferedUdpPort` says which port a client was told to try: when nobody who was told a port is on UDP, something on the way blocks it.

- Without `UdpPorts` everyone stays on TLS.
- A machine with several IPv4 or several IPv6 addresses names the one clients dial in `UdpAddresses`, one of each family at most.
- Where a router or container publishes other ports than the server opens, name them in `PublishedUdpPorts`.

A browser has only WebSockets. The listener speaks plain HTTP, so put a proxy that ends TLS in front of it:

```csharp
using var listener = new WebSocketListener(server, new WebSocketListenerOptions
{
    Listen = new IPEndPoint(IPAddress.Loopback, 5817),
    Path = "/game",
    AllowedOrigins = ["https://example.com"],
    TrustsForwardedFor = true, // only where nobody but the proxy reaches the port
});

// The client
var options = WebSocketClient.Over(new NetClientOptions(), new Uri("wss://example.com/game"));
```

## When the network drops

1. After some seconds without an answer, on UDP 2 to 8 depending on the round trip, `TryReceive` gives `Silent`. A client on UDP looks for another way by itself, also through another network. What is appended waits.
2. `Heard` follows once the other side answers. Nothing is lost or repeated. If the client is somewhere else by then, the server gets `AddressChanged`.
3. Otherwise `Down` with `DownCause.Timeout` follows: at the server after its `SilenceLimit`, 15 seconds unless set, and at the client five seconds later, so that the server has let go before the client logs in again. `Connection.SilenceLimit` says how long that is on either side. What had not arrived is lost. The library does not reconnect: call `Connect` and log in again.

A client that is told of changes moves at once instead of waiting for silence:

```csharp
NetworkChange.NetworkAddressChanged += (_, _) => client.OnAddressesChanged();
```

A connection on TLS or a WebSocket survives an outage, but not a new address.

`SilenceLimit` goes from 10 seconds to 24 hours. A short one frees the place of a player who vanished sooner. A long one is for development: with an hour, a breakpoint on either side ends no session. What the other side appends meanwhile still waits in its queue, and may overflow it.

## When the server restarts

A new server process knows nothing of the old one's connections. Clients on TLS or a WebSocket are `Down` with `DownCause.Lost` as soon as the old process ends. Clients on UDP hear nothing, and wait until silence ends the connection, unless both processes have the same `ResetKey` and the same `UdpPorts`. Then a client is `Down` with `DownCause.Forgotten` about a second after the new process runs, or sooner when it has something to say, and can log in again at once. That goes for thousands of them, so have each wait a random moment first, or they all log in together.

```sh
openssl rand -out reset.key 32
```

```csharp
// NetServerOptions
UdpPorts = [5816],
ResetKey = File.ReadAllBytes("reset.key"),
```

**Each server needs a key of its own.** What a server tells a client it does not know ends the connection of whoever has that id. With the key of the first, a second server tells it to anybody who sends it an id seen on the network, and so lets them end the first one's connections (RFC 9000 §10.3.2 and §21.11). Keep the key as secret as the certificate's, and make it anew when it leaks: whoever has it can end connections, though not read or change them.

A client also hears `Forgotten` when it comes back to a server that let go of it long ago.

## Why does it lag?

`Connection.Stats` can tell, at either end and from any thread. What it counts is counted from the login on, so read it once a second and take the difference. That can be below zero: a packet that turns up late is no longer lost, and a slowdown for nothing is taken back.

| Look at | It says |
|---|---|
| `PacketsLost` of `PacketsSent`, `PacketsMissed` of `PacketsReceived` | The network loses packets, on the way out or on the way in. The second is an estimate and needs a thousand packets to mean much |
| `RoundTrip` far above `LowestRoundTrip`, or a high `RoundTripVariation` | Packets wait in the network: somebody shares the line, or the Wi-Fi is bad |
| `QueueTime`, `Slowdowns` | Messages wait here, because losses made the connection send more slowly |
| None of these | It is not the network. Look at how often the loop and the workers run |

## Why was a player thrown out?

Every connection notes what it decides, at either end and on every carrier. Ask for it once the connection is over:

```csharp
case ReceivedKind.Down:
    if (received.Cause is DownCause.Timeout or DownCause.Lost or DownCause.Fault)
        Log(received.DescribeHistory());
    break;
```

This client lost its network, and no other path answered:

```
   -21.120 s  UDP was offered
   -21.000 s  up on UDP
   -19.450 s  behind
   -18.000 s  silent
   -18.000 s  opened a socket on IPv4 to look for another path, 10 times until -2.000 s
     0.000 s  over: nothing was heard for too long, SilentTooLong (0xFFFF0005)
```

Had one answered, a line would say that it moved there, and the server's history would say that it followed, or why it refused. Others say why a client stayed on TLS, whether losses were taken for a policer's, how long the process stood still, and which code of the protocol ended the connection, where `Received.Reason` says only `NetReason.Fault`.

The text holds no address and nothing that was sent, so it may go into a log or a crash report. It is written only when asked for. Until then a history takes less than 1 KB: 32 lines, of which those of the login are never given up. What repeats shares a line.

## Testing

`Tralys.Networking.Testing` runs the same servers and clients in memory, on a clock that moves only when told to. The same seed and the same calls give the same run. TLS is left out. A server that is disposed, and another made at the ports it had, play a restart.

```csharp
using System.Net;
using Tralys.Networking;
using Tralys.Networking.Testing;

var time = new SimTime();
var network = new SimNetwork(seed: 1, time);
using var server = new NetServer(network.Attach(
    new NetServerOptions { Listen = new IPEndPoint(IPAddress.Any, 5816), UdpPorts = [5816] },
    "game.test"));

var phone = network.AddDevice(new SimPath { Delay = TimeSpan.FromMilliseconds(40), LossPercent = 5 });
using var client = new NetClient(network.Attach(new NetClientOptions(), phone));
var connection = client.Connect(new NetEndpoint("game.test", 5816), hello: []);

Run(TimeSpan.FromSeconds(1));
phone.Roam();
Run(TimeSpan.FromSeconds(10));
Console.WriteLine(connection.IsOpen); // True: it moved to the phone's new address

void Run(TimeSpan duration)
{
    for (var end = time.GetElapsedTime(0) + duration; time.GetElapsedTime(0) < end; )
    {
        time.Advance(TimeSpan.FromMilliseconds(5));
        while (network.Deliver() | server.PumpWorker(0) | client.Pump()) { }
        while (server.TryReceive(out _)) { }
        while (client.TryReceive(out _)) { }
        server.Flush();
        client.Flush();
    }
}
```

A `SimPath` with `BytesPerSecond` is a slow line. What comes faster waits for its turn, up to `QueueBytes`, and what finds no room is lost. That is how to have a connection fall `Behind`.

`BadNetwork` puts such a path before a real client, on its real sockets and the real clock, to feel in the game what a player on a bad line does, or to have a load test's bots play over one. The server needs nothing:

```csharp
var bad = new BadNetwork(new SimPath
{
    Delay = TimeSpan.FromMilliseconds(75), // one way: 150 ms there and back
    LossPercent = 2,
    BytesPerSecond = 100_000,
});
using var client = new NetClient(bad.Attach(new NetClientOptions()));

bad.Path = bad.Path with { IsUp = false }; // at any time, from any thread
```

- One serves thousands of clients without a thread for any. Call `Attach` for each: every call gives a line of its own, with the whole rate.
- Attach it last. `WebSocketClient.Over` after it takes its place.
- UDP packets move on when the client is pumped, so one that is pumped once a frame gets them up to a frame late.
- On TLS and WebSockets it delays, keeps to the rate and passes nothing while it is down, but it loses nothing, and does not play how loss slows TCP.
- It does not play a change of address. `SimDevice.Roam` does.

## More

- [Protocol](https://github.com/tralys/Tralys.Networking/blob/master/docs/protocol.md): the specification. Packets, encryption, loss recovery and flow control are those of QUIC version 1.
- [Conformance](https://github.com/tralys/Tralys.Networking/blob/master/docs/conformance.md): every requirement of the standards, and the test that holds it.
- [Security](https://github.com/tralys/Tralys.Networking/blob/master/SECURITY.md): how to report a weakness.
- [Contributing](https://github.com/tralys/Tralys.Networking/blob/master/CLAUDE.md): how to build and test.

## License

MIT. The packages contain no code of another project. [THIRD-PARTY-NOTICES.md](https://github.com/tralys/Tralys.Networking/blob/master/THIRD-PARTY-NOTICES.md) lists what the tests use and where ideas come from.
