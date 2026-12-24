# Third-party notices

The packages contain no code of another project, and depend on none. The library was written from the standards. The source of Valve's GameNetworkingSockets was never read.

## In the tests

Building the tests on Linux fetches two libraries at fixed commits and compiles them as the other end of a connection. Neither is in this repository or in a package.

| Project | What of it | License |
|---|---|---|
| [ngtcp2](https://github.com/ngtcp2/ngtcp2) 1.27.0 | The other end on UDP. `judge_new` in `tests/Tralys.Networking.Judge.Tests/Native/judge.c` follows two functions of ngtcp2's own tests, and carries its notice | MIT |
| [dwnx](https://github.com/ngtcp2/dwnx), commit a1424a6 | The other end on TLS, through its public API only | MIT |

## Ideas and where they come from

| Idea | From |
|---|---|
| Packets, keys, loss recovery, flow control, moving between addresses | RFC 9000, 9001 and 9002 |
| Speed control | RFC 9438 (CUBIC). Keeping the window through random loss is ours |
| Records on TLS and WebSocket | draft-ietf-quic-qmux-02 |
| The WebSocket listener's handshake | RFC 6455 |
| Asking the next address 250 ms after the last | RFC 8305 (Happy Eyeballs) |
| Timers on a wheel | Varghese and Lauck, *Hashed and Hierarchical Timing Wheels*, 1987 |
| The random numbers of the simulated network | SplitMix64, by Steele, Lea and Flood, 2014 |
| Tests for known weaknesses | The published security advisories of quic-go, quinn, quicly and quiche. Their code was not used |
