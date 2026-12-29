# Changelog

All notable changes to this project are documented here.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project
adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.2.0] - 2026-12-29

### Breaking

- The protocol is version 2. A client of 0.1.0 is refused by a server of this version, and the other way round, with
  `NetReason.Outdated`: update both together.
- `NetTiming.ServerSilence` and `NetTiming.ClientSilence` are gone, since a server now sets how long it waits. Read
  `Connection.SilenceLimit` instead, which says at either end how long that end waits.
- `DownCause` has a new value, `Forgotten`. A client that handles each cause by itself should log in again on it.

### Added

- `NetServerOptions.SilenceLimit`: how long a client may be silent before its connection is Down, from 10 seconds to 24
  hours and 15 seconds unless set. Clients learn it as they log in, and wait five seconds longer. With a long one a
  breakpoint ends no session, on any carrier.
- `NetServerOptions.ResetKey`: with it, clients on UDP learn that their server restarted about a second after it runs
  again, where they waited 20 seconds. Their connection is Down with `DownCause.Forgotten`. Each server needs a key of its
  own, and the same one after each start.
- `Connection.Fits`: whether a message can be appended without closing anybody. A server that asks first loses no player to
  `DownCause.Overflow` when a crowd's network stalls: those who take nothing are refused first, and the others go on.
- `LinkStats` tells of both directions: `BytesSent`, `BytesReceived`, `PacketsReceived` and `PacketsMissed`, which is what
  the other side sent and never arrived. It also has `SendRate`, `QueueTime` and `Slowdowns` for what holds a connection
  back, and `LowestRoundTrip` and `RoundTripVariation`.
- `Connection.OfferedUdpPort`: at a server, the UDP port a client was told to try. With `Stats.IsOnUdp` it shows a port that
  nobody gets through to.
- `Received.DescribeHistory`: with `Down`, what the connection decided while it lasted, as text for a log. It says why a
  client stayed on TLS, when it fell silent, whether it looked for another path and any answered, whether the server
  refused to follow, why it sent more slowly, and which side ended it with which code of the protocol.
- `BadNetwork`, in `Tralys.Networking.Testing`: delay, jitter, loss, a slow line or none at all for real clients, on their
  real sockets and clock. It can change while they play, and one serves thousands of clients without a thread for any.
- `SimPath.BytesPerSecond` and `SimPath.QueueBytes`: a line that passes only so much, and how much may wait for it. With
  them a simulated connection falls `Behind`. Runs without a rate are the same as before.

### Changed

- `LinkStats.PacketsSent` counts packets. It counted their numbers, of which one in 256 is left out on purpose.
- A server goes on telling a client that missed its goodbye for as long as that client may look for it, not for 10 seconds.
- After 20 seconds of silence both ends ask less and less often whether the other is there. A network change that is
  reported is still acted on at once.
- What was sent into a silence no longer counts as a round trip when it is answered.
- On a `SimNetwork` what a client sends while its server is away reaches one that has the port by the time it arrives.

### Fixed

- A client whose device slept for a few seconds no longer takes what waited meanwhile for a round trip of next to nothing.
  Its statistics stayed wrong for as long as it was on that network, and on a slow one it reported `Behind` for nothing.
- A login over UDP that ends right at its time limit is `Up` and stays so. It was `Up` and then `Down` at once.
- `Received.Text` says what went wrong when a login over UDP ends because the server broke the protocol. It was empty.
- `ServerStats.TimedOut` counts a client that falls silent while all places for logins are taken.
- `Stats.IsOnUdp` is right as soon as `Up` is received.
- A server whose client has moved to another network asks there again once it hears nothing on the old one. It gave up after
  three seconds, and dropped a client whose answers had been lost and that had nothing to send.
- A login that ends before its Welcome is written out leaves no keys behind in memory.
- A connection on TLS that its peer has closed no longer keeps its worker busy while the application receives nothing.

## [0.1.0] - 2026-12-25

The first release. No players have used it yet, and nobody outside the project has reviewed it for security.

### Added

- `Tralys.Networking`: `NetServer` and `NetClient`, which exchange reliable, ordered, encrypted messages. A client logs in
  over TLS and goes on over UDP in QUIC's packets, or stays on TLS where UDP does not get through.
- On UDP a connection outlives a change of network, such as from Wi-Fi to mobile data. On any carrier it outlives an
  outage of up to about 15 seconds, and says when the other side falls silent and when it is back.
- A server limits what strangers and its own clients can make it hold: how many may be logging in, from one address and
  from one network, and how much may wait to be sent or read.
- `Tralys.Networking.WebSockets`: `WebSocketListener` lets .NET clients in browsers into the same server, behind a proxy
  that ends TLS, and `WebSocketClient` connects to it.
- `Tralys.Networking.Testing`: `SimNetwork` and `SimTime` run whole servers and clients in one test, with delay, loss and
  changes of network, on a clock the test moves. The same seed gives the same run.
