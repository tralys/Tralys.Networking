# Changelog

All notable changes to this project are documented here.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project
adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added

- `Connection.Fits`: whether a message can be appended without closing anybody. A server that asks first loses no player to
  `DownCause.Overflow` when a crowd's network stalls: those who take nothing are refused first, and the others go on.
- `LinkStats` tells of both directions: `BytesSent`, `BytesReceived`, `PacketsReceived` and `PacketsMissed`, which is what
  the other side sent and never arrived. It also has `SendRate`, `QueueTime` and `Slowdowns` for what holds a connection
  back, and `LowestRoundTrip` and `RoundTripVariation`.
- `Connection.OfferedUdpPort`: at a server, the UDP port a client was told to try. With `Stats.IsOnUdp` it shows a port that
  nobody gets through to.

### Changed

- `LinkStats.PacketsSent` counts packets. It counted their numbers, of which one in 256 is left out on purpose.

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
