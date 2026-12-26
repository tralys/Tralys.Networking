# Threat model

Who can attack a session, from where, and what stops them. Rule names are those of [protocol.md](protocol.md), and numbers of places are the defaults of `NetServerOptions`.

Nobody outside the project has reviewed any of this. Tests hold most of the rules it names. Among what was only read, not tested: that a client wipes the keys from what it has read (S9), that no timing shows a packet's number (H1), and that the tag computed for a forged packet never leaves. TLS key updates without end (H3) were measured once and have no test, since .NET cannot send one.

## What is worth attacking

1. **A player's session:** acting as them, reading their chat, or cutting them off.
2. **The server's availability** for everybody else.
3. **Strangers on the internet,** who could be flooded through our server.
4. **Links between servers,** which carry authority over players.

## Trust

- The server process and its memory are trusted. So is the system's random generator and its TLS and AES code.
- A client is never trusted. It holds valid keys for its own session and can send anything under them.
- The network is not trusted. Someone on it can read, drop, delay, copy, change and invent packets.
- **Game rules are the application's business.** The library delivers what a cheating client says.

## Attackers

### 1. A stranger who cannot see the traffic

| Attack | What stops it |
|---|---|
| Send packets into a session | The tag: a forgery succeeds with probability below 2^-57 over a session's life (RFC 9001 B.1.2). An unknown id is dropped before any decryption |
| Guess a connection id to cost us work | 8 random bytes. A right guess costs one failed decryption |
| Use the server to flood someone | An address gets nothing before a packet from it verified, and then at most 3 times what it sent (M4) |
| Fill the server with half-open logins, or with refused or ended ones whose link stays open | Half of the places at most from one address or network, and eviction of those that are over or say nothing (H4) |
| Keep out the players behind one's own address | A flood of 5,000 connections a second leaves each of them 90 ms to speak (H4). **Many times that is not stopped** |
| Fill it with TLS handshakes | 1,024 unfinished at once, 8 s each, and at most a quarter of the cores computing |
| Fill its log by failing in every way there is, or write lines into it | Four reasons a minute at most, each once, and nothing a client sent is quoted |
| Make the server ask an address named in a certificate, and wait for it | Nothing a certificate names is ever fetched (H6) |
| Send without end, to keep a worker from everybody else | Each session gets a few reads, then the others have their turn (H4) |
| Break the UDP socket with packets that are too long, or with forged ICMP messages | An error such a packet or message can cause costs one failed read, and never ends the socket |
| Send only what TLS or a WebSocket deals with by itself, such as pings or key updates, so that a read never ends | It is unpacked beside the worker's thread, at 128 KiB a second (H3, H4). **Hundreds of such links still cost processor time** |
| Flood the UDP port | **Not stopped here.** Unverified packets are cheap to drop, but bandwidth is the host's to defend |

### 2. Someone on the path who can read and change traffic

| Attack | What stops it |
|---|---|
| Read a session | AES-128-GCM on UDP, TLS on TCP. **Behind a proxy that ends TLS, WebSocket traffic is plain** from the proxy to the server |
| Learn the UDP keys | They travel only inside TLS (S8) |
| Pose as the server | The certificate chain to a root the client names (H6), with no way around it but a loopback address in the configuration (H7) |
| Change or invent packets | The tag. Failures are counted, and at 2^52 of them the session closes (RFC 9001 §6.6) |
| Send a copy of a packet again | The replay window (H1) |
| Copy a packet from another address to steal the session | The server moves only to an address that has answered a challenge (M3) |
| Relay both sides' challenges, so the address seems proven, then drop everything | The original of a copied packet arrives from the old address too, which sends the server back for good (M3). Whoever can stop the original too is dropping traffic, below |
| Win every race with copies while a player really changes network | **Holds the player off for as long as it lasts,** as dropping would |
| Force the session onto TLS by dropping UDP | **Allowed.** TLS is as secure, only slower to recover from loss |
| Drop everything | **Not stoppable.** The session ends by M5 |
| Link a player across two networks | A new id for each path, and none towards the client (§4.1). **Traffic timing and size still can** |
| Read a recorded session later, with the server's certificate key | TLS 1.3 and the 1.2 suites with ephemeral keys keep it closed. A test sees that static-RSA suites are refused. **On Windows and Android the system decides that** (H6) |

### 3. A player with a modified client

| Attack | What stops it |
|---|---|
| Acknowledge what it never received, to be sent more | Skipped numbers (H2) close the session |
| Never read, so the server's memory fills | Flow control, the cap of C4, and the shared limit (H5) |
| Send tiny packets at a high rate, or tiny messages on any carrier | 4,000 packets a second, 64 messages counting as one (H3) |
| Send more messages than the server's loop takes | Whoever else has something to say gets the next room (H4) |
| Fill packets with hundreds of frames, challenges or empty messages, or with ACKs that name many ranges or have us look through all we remember | Each counts towards the packet limit by what it costs (H3), and 32 ranges are kept (§7) |
| Retire connection ids without end | An id can be retired only once it was sent, and sending waits for acknowledgements |
| Acknowledge nothing, or late, so that what we remember of sent packets grows | The session ends after 8,192 unanswered packets (M5), and a lost one is remembered for at most 4,096 more |
| Send many small gaps to fill the receive buffer | The gap limit (§6) |
| Claim it moved to a victim's address, or move all the time to cost challenges | The 3 times limit (M4), the challenge a victim does not answer, and three moves a second (M9) |
| Open many sessions | Half of the places before login, 16 per address once those are taken (H4), then the application's own limit |
| Open a session with someone else's login | The application's to stop. A login ticket in the first message is encrypted (S7), and should be good for one use |

### 4. Someone who stole something

| Stolen | What it gives | What limits it |
|---|---|---|
| The server's certificate key | Posing as the server to a client whose traffic the thief can redirect, until the certificate ends | Short certificate lives, or a new root. **Clients do not check revocation (H6),** so nothing ends it sooner |
| The root key | Posing as any server | Keep it offline. A client can trust two roots, so that the next release can drop the stolen one |
| One session's keys | That session, both ways | They work nowhere else and end with it |
| A dump of the server's memory | Every live session | The secrets of S9 are wiped, but the keys made from them stay while the session lives |
| The certificate key of a server that logs in to others | Posing as it to them, wherever `ClientRoots` lets it in | Issue those certificates from a root that players' clients do not trust |

## Mistakes that would break everything

| Mistake | Consequence | Guard |
|---|---|---|
| One key sealing two packets with the same number | The authentication key leaks and anyone can forge | One sender per secret (S9), and one that throws unless its numbers rise |
| A tag computed for a forged packet leaves the process | That forgery is now valid | The computed tag is wiped and never logged |
| Unverified plaintext reaches the application | Forged messages | The buffer is cleared when a check fails |
| Test randomness in a shipped build | Predictable keys | The generator is replaceable only through the testing package (H8) |

## What is not defended

Beside what the tables say is not stopped: a compromised server, client machine or operating system, and learning that someone plays, and when.

## For the reviewer to look at first

1. Handing the UDP keys over TLS (§3), and S9's claim that a secret builds one sender.
2. Zero-length ids towards the client (§4.1), with M2's several open sockets.
3. M3: moving only after an answer, and going back on a copied packet. RFC 9000 §9.3.3 leaves this to us.
4. After one forged packet, a server verifies by encrypting twice instead of decrypting, to avoid the cost of an exception. It must be constant-time and must never let the computed tag out.
5. Accepting certificates without revocation.
