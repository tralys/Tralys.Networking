# Protocol

How two Tralys.Networking endpoints talk, version 2. [threat-model.md](threat-model.md) says what it defends against, and [conformance.md](conformance.md) lists every requirement of the standards used here, with the test that holds it or the reason it is left out.

## 1. What it is

One connection carries one reliable, ordered stream of messages each way. The stream uses QUIC's frames on every carrier:

| Carrier | Used for | Packets | Encryption |
|---|---|---|---|
| UDP | Clients, once they have logged in | QUIC v1 short-header packets (RFC 9000) | AES-128-GCM, keys handed over by TLS (RFC 9001 §5) |
| TLS over TCP | Every login, and clients whose network blocks UDP | QMux records ([draft-ietf-quic-qmux-02](https://www.ietf.org/archive/id/draft-ietf-quic-qmux-02.txt)) | TLS 1.2 or 1.3 |
| WebSocket | Browsers, behind a proxy that ends TLS | QMux records in binary messages | The proxy's TLS |

The carrier is chosen once, at the start, and never changes.

Every MUST of these standards that applies is met, with five departures:

1. the window kept, and at times doubled for a moment, through a loss (§8.3);
2. how often a client asks a new path whether it works (M2);
3. the PING that leaves though the window is full (M1);
4. the small acks a client goes on sending on a path that no longer carries its full packets (M8);
5. the challenges left unanswered when more than eight wait at once (H3).

Rules named S, M, T, C and H are ours, and cover what the standards leave open.

### What leaving out the QUIC handshake costs

TLS over TCP hands both ends their UDP keys, because .NET cannot run QUIC's own handshake in managed code and a TCP link is needed anyway where UDP is blocked. In exchange:

- Public QUIC test suites cannot run against us. Independent implementations, one started with our keys and one for §9, take their place.
- A login takes four round trips after those of TCP and TLS.
- The keys pass through application memory (§3.3).

## 2. Terms

- **i** is a QUIC variable-length integer (RFC 9000 §16). **u8, u16, u32, u64** are fixed-size and big-endian.
- **The stream** is QUIC stream 0, bidirectional, opened by the client. No other stream exists.
- **A message** is what the application appended in one call.
- **A probing packet** carries only PATH_CHALLENGE, PATH_RESPONSE, NEW_CONNECTION_ID and PADDING (RFC 9000 §9.1).
- **PTO** is the probe timeout of RFC 9002 §6.2.

## 3. Starting a session

### 3.1 The prologue

Every TLS and WebSocket link opens with the prologue. **Its header, and the bodies of Hello and Refuse up to the last field named here, never change,** so a client of any age can read why it was refused.

```
Prologue message
  0  4  magic      54 52 4C 59 ("TRLY")
  4  1  format     1, for ever
  5  1  kind       1 Hello, 2 Welcome, 3 Refuse, 4 Choice, 5 Started
  6  2  length     u16, bytes in the body
  8  n  body
```

A receiver closes the link without an answer when the magic, format or kind is unknown, when a message is out of order, or when a body is longer than its limit. It ignores bytes after the fields it knows.

| Message | From | Body limit | Fields in order |
|---|---|---|---|
| Hello | Client | 4,096 B | version `u16` · receive window `u32` · build id: length `u16`, UTF-8, at most 64 B · fingerprint count `u8`, at most 8, each `u64` · application bytes: length `u16`, bytes |
| Welcome | Server | 1,024 B | version `u16` · receive window `u32` · silence limit `u32`, in milliseconds · UDP port `u16` · only when the port is not 0: 21 times a connection id of 8 B and its reset token of 16 B · client secret 32 B · server secret 32 B |
| Refuse | Server | 1,024 B | reason `u32` · text: length `u16`, UTF-8, at most 512 B |
| Choice | Client | 1 B | 1 UDP, 2 TLS |
| Started | Server | 0 B | |

- **Version and fingerprints** have to equal the server's, the fingerprints in the same order, or it refuses with `Outdated`. Fingerprints are the application's schema hashes.
- **Receive windows** are each side's own, and apply on UDP. On TLS and WebSocket the QMux transport parameters state them (§9.1). A server's is the one before login. Once the application admits the client, MAX_STREAM_DATA raises it.
- **The silence limit** is the server's (M5). A client closes the link when it is less than 10 s or more than 24 h.
- **The client secret** protects packets the client sends, **the server secret** those the server sends.
- Over WebSocket the UDP port is always 0.

### 3.2 Choosing the carrier

- **S1.** The client sends Hello, the server Welcome or Refuse. Port 0 means there is nothing to choose: Started follows Welcome at once.
- **S2.** With a port, the client proves the UDP path. It sends a PATH_CHALLENGE at 0, 100, 300 and 700 ms, then every 500 ms until 3 s, to the address its TLS link reached. The server answers each and sends a challenge of its own.
- **S3.** The client sends Choice UDP once its challenge is answered and its own PATH_RESPONSE is acknowledged. The path is then proven both ways at 1,200 bytes. After 3 s it sends Choice TLS instead, and at once where it can open no UDP port.
- **S4.** The server replies HANDSHAKE_DONE on UDP, or Started on TLS, and sends no stream bytes before it. The client is up then, or on UDP at the first stream bytes, since the reply may be lost. Stream bytes or HANDSHAKE_DONE before the choice close with PROTOCOL_VIOLATION.
- **S5.** After choosing UDP the client ignores the TLS link and sends a PING on UDP at once. The server ends its side of TLS as soon as it has read the choice, and drops the link once the client has ended its own, or after 10 s. A prologue message behind the choice ends the session.
- **S6.** The server ends the session when no Hello comes within 8 s of the TLS handshake, when TLS dies before the choice is read, when no choice comes within 15 s of Hello, or when the client chooses UDP without having answered a challenge of 1,200 bytes.
- **S7.** At the client one dial has one deadline, 15 s from when the application asks for it. A login ticket goes in the first message, never in Hello, so a failed dial does not use it up.

### 3.3 Secrets

- **S8.** Both secrets are 32 bytes from the system generator, fresh for every Welcome, and never stored or logged.
- **S9.** At each end a secret builds one sender or one receiver, then its memory is wiped, and so are the bytes of the Welcome, whether or not they were ever written out. A second attempt throws: another sender would repeat nonces, and one repeated nonce gives away AES-GCM's authentication key. A retry of the dial gets a new Welcome.

## 4. UDP packets

### 4.1 Layout

RFC 9000 §17.3.1, one QUIC packet per datagram.

```
Short header packet
  1  flags      0 1 S R R K P P
                S spin bit: sent 0, ignored on receipt
                R reserved: 0 before protection
                K key phase: always 0
                P length of the packet number, minus 1
  8  destination connection id    client to server only; absent from server to client
  1-4  packet number              truncated as in RFC 9000 §17.1
  n  frames
 16  AES-128-GCM tag
```

- A client opens a socket of its own for every path, so the socket says which connection a packet from the server is for. It needs no id (zero length, RFC 9000 §5.1), and a player seen on two networks has none to be linked by.
- Every datagram is at most 1,200 bytes of UDP payload, with Don't Fragment set. A longer one is dropped. There is no search for a larger size.

### 4.2 Keys

From each direction's secret, with HKDF-Expand-Label (RFC 8446 §7.1), SHA-256 and an empty context, as RFC 9001 §5.1 says:

| Value | Label | Bytes |
|---|---|---|
| Packet key | `quic key` | 16 |
| IV | `quic iv` | 12 |
| Header key | `quic hp` | 16 |

- **Nonce:** the IV with the full packet number XORed into its last 8 bytes (RFC 9001 §5.3).
- **Associated data:** the header, before header protection.
- **Header protection:** RFC 9001 §5.4.3, AES-128-ECB over the 16 bytes that begin 4 bytes after the start of the packet number.
- **No key update.** A sender ends its session at packet 2^28 - 65,536. That is within the 2^28 of RFC 9001 B.1.1 and leaves numbers to close with.

### 4.3 Packet numbers

- Each direction starts at 0 and adds 1 per packet.
- **H2.** Now and then a number is skipped and remembered. After each skip the next one is drawn from the 512 numbers that follow, so that nobody can tell where none will be. An ACK that covers a number never sent closes with PROTOCOL_VIOLATION (RFC 9000 §21.4). A skipped number does not count as a later packet when judging losses.

### 4.4 Frames

| Frame | Type | Sent by |
|---|---|---|
| PADDING, PING | 0x00, 0x01 | Both |
| ACK | 0x02 | Both. 0x03 is read and its ECN counts ignored |
| STREAM | 0x08-0x0f read; 0x0e sent | Both, stream 0 only. FIN closes with PROTOCOL_VIOLATION |
| MAX_STREAM_DATA, STREAM_DATA_BLOCKED | 0x11, 0x15 | Both |
| MAX_DATA, DATA_BLOCKED | 0x10, 0x14 | Neither. Read and ignored, since that limit never binds |
| NEW_CONNECTION_ID | 0x18 | Server |
| RETIRE_CONNECTION_ID | 0x19 | Client |
| PATH_CHALLENGE, PATH_RESPONSE | 0x1a, 0x1b | Both |
| CONNECTION_CLOSE | 0x1c, 0x1d | Both |
| HANDSHAKE_DONE | 0x1e | Server |

A frame from the wrong side closes with PROTOCOL_VIOLATION. So does any other type that QUIC v1 knows. One it does not know closes with FRAME_ENCODING_ERROR.

### 4.5 Settings in place of transport parameters

Nothing negotiates these on UDP, so both ends fix them:

| QUIC parameter | Value |
|---|---|
| `initial_max_data` | 2^62 - 1. Only the stream's limit ever binds |
| `initial_max_stream_data_bidi_*` | The receive window in Hello or Welcome |
| `initial_max_streams_bidi`, `_uni` | 1, 0 |
| `max_udp_payload_size` | 1,200 |
| `ack_delay_exponent`, `max_ack_delay` | 3, 25 ms |
| `active_connection_id_limit` | 21 |
| `max_idle_timeout` | None. M5 replaces it |
| `stateless_reset_token` | In Welcome, one with each id (§4.7) |
| `disable_active_migration` | Not set |

### 4.6 Connection ids

- Ids are 8 bytes, unique among the live connections of one UDP port: 6 from the system generator, and 2 by which only the server can tell its own from made-up ones (§4.7). A client takes them as they are. The 21 in Welcome have sequence numbers 0 to 20.
- A client uses a new id for each new path (RFC 9000 §9.5) and retires the old one once the move is settled. Each socket is bound to the address the device had when it was opened: left open to any, it would go on from the next network under the same id.
- The server replaces each retired id with a NEW_CONNECTION_ID, so 21 stay available. A silent client gets no replacements. The 20 beside the one in use last 20 s at the one socket a second that M2 allows, and longer as M2 spaces them.

### 4.7 Stateless reset

A server that restarted knows none of its clients' ids. With a key that outlived it, it tells them so at once (RFC 9000 §10.3), where otherwise they would wait out M5.

```
Reset, from server to client
  1  flags      0 1, then 6 random bits
  n  random     at least 11 bytes
 16  token      of the id in the packet it answers
```

- **The id key** of a UDP port is HKDF-SHA-256 (RFC 5869) of the application's reset key, 32 bytes or more, without salt, with the info `tralys reset` and the port as `u16`.
- **The proof** in an id is its last 2 bytes: those of AES-128-ECB under the id key of a block that holds the 6 random bytes, 9 zero bytes and a 1. Whoever makes ids up is right once in 65,536 times.
- **The token** of an id is AES-128-ECB under the id key of the id and 8 zero bytes.
  - No two ids have the same token.
  - Each port has a key of its own, since no worker knows the ids of another. One that told their tokens would let whoever sees a client's id end its session (RFC 9000 §21.11). A second server with the same key and port does just that, so **each server needs a key of its own.** The library cannot see that it has one.
  - Without a reset key the id key comes from bytes that are drawn at the start and never told, and no reset is ever sent.
- **A server answers** a short-header packet of 29 to 1,200 bytes whose id has the proof and yet nobody there has it: not a session, nor what is left of a closed one (C3). The reset is one byte shorter than that packet, and 42 bytes at most. H9 limits how many are sent.
- **A client compares** the last 16 bytes of every packet from its server with the token of the id it uses on that socket, in constant time and before it tries to decrypt. The tokens of other ids count for nothing: once an id is retired, anybody can have its token. When they are equal the session is over. Its application hears `Forgotten`, and nothing is sent any more.
- **It ends whatever the client is doing:** a login after Welcome, a Drain, or the goodbyes of C3. On TLS and WebSocket the link's own end says the same.

## 5. Silence and moving

- **M1. Silence** is the time since the peer last acknowledged a packet that was not probing and was sent on the path in use, counted from the first ack-needing packet sent after it. The limit is 6 smoothed round trips, at least 2 s and at most 8 s.
  - A PING goes out one second after the last such ack, and every 250 ms from then until the next, or after an 80th of the time the silence has lasted where that is longer: from 20 s on. While other packets are in flight it does not restart the PTO. An idle connection sends 1 to 4 small packets a second each way.
  - The PING leaves though the window is full, which RFC 9002 §7 allows only on a timeout: without it a sender with a full window could not tell a slow link from a dead one.
- **M2. The client looks for a path** once silent, or at once when the device reports a network change. After such a report, an ack of anything sent before it does not end the silence.
  - The system's own word counts as a report: that it took the socket in use away, as iOS does with a suspended app's, or that it will not send from there for want of a route or of the address. No packet or ICMP message sent to the socket can bring either.
  - It opens a new socket and sends a PATH_CHALLENGE as often as M1 sends a PING. RFC 9000 §9.4 wants these no closer than a PTO, which is a second on a new path. We depart from that: the packets are few, go only to our own server, and find a way sooner under loss.
  - Without an answer it opens another after 1 s, 1 s, then every 2 s. Once the spare ids would not last at that pace until the server gives up, it waits for as long as it has looked already, or longer where not even that would do.
  - A further report opens one at once, though never two within a second, if the ids left after it still last: one every 2 s, or one each time the search has lasted half as long again. Otherwise it waits from the last socket that a report was given, by the factor that makes them last. The last id is kept for the last seconds. So a device that reports without end does not run out, and finds a network that is back before it has looked for half as long again, or for twice as long at a limit of a day.
  - After a socket for a report the PATH_CHALLENGEs go out every 250 ms for 20 s, however long the silence has lasted.
  - Sockets alternate between IPv4 and IPv6, skipping one the server has no address in or the device no route for. The last four stay readable.
  - The first path that answers wins. The client moves there by sending a packet that is not probing: a PING that also carries a PATH_CHALLENGE, repeated every 250 ms until silence ends. How long the winning challenge took is the new path's first round-trip estimate (RFC 9002 §6.2.2 allows it).
  - When silence has not ended 4 round trips after the win, at least 2 s and at most 8 s, it starts looking again.
  - A device may report only that some address or route has come or gone, which IPv6 addresses do all day on an IPv4 session. That is a network change only if the session is silent, or the device would send to the server from another address than the socket in use is bound to.
  - A login under way and a session on TLS have no other path, and take no notice of reports.
- **M3. The server moves only to an address that has answered.**
  - A non-probing packet with the highest number so far, from an address that has not, makes the server challenge that address: at once, after 1 s, then doubling, for 3 PTOs or 3 s if that is longer. Where only the port is new the round trip is known, and the first wait is one PTO. It keeps replying to the one in use.
  - A server that is silent has nobody at the address in use. It challenges the one the newest packet came from again, at once and then as before, and does not give up while it is silent: a client with nothing to send says nothing more from there by itself.
  - Once the new address answers a challenge of 1,200 bytes, however late, the server moves there and challenges the address it left, again after 1 s or a PTO, whichever is longer. A client that never moved answers from there with a newer packet, and is followed back. What was in flight is queued again at once, and a server that had fallen silent sends a PING. Speed control and round trip start over, unless only the port changed. When they do, the first round-trip estimate is how long the answer took, at most 333 ms: an answer that was held up says little of the path.
  - The server remembers eight addresses. For a ninth it lets go of the one heard longest ago, never of the one in use, the newest or the one where the current id was first accepted.
  - **A copy gives an attacker away.** A client uses each id on one path only. When a second copy of the highest-numbered packet arrives from the address where its id was first accepted, and that one is proven, the server goes back and accepts no other address for that id. A copy from anywhere else, or one that comes late, changes nothing.
- **M4.** An address that has not answered a challenge is sent at most 3 times the bytes received from it. This overrides every other rule, closing included.
- **M5.** The server ends a session once silence has lasted for its limit, 15 s unless the application sets another. The client learns the limit in Welcome and gives up 5 s later, so that the server has let go before the client logs in again. An ack of a packet that had none yet and was not probing, on whichever path it was sent, starts both again, and so does a move to an address that has answered. A session also ends with 8,192 packets sent since the newest one acknowledged.
  - **The least is 10 s.** A session is silent after 8 s at the latest, at a round trip of 1.3 s, and to move from there takes one and a half of those. Simulated, all find another network at 1.3 s, and at 1.4 s none does.
  - **The most is 24 h,** for a debugger that holds one side over lunch or overnight. A silence of a day takes a client 1,600 packets and a server half of that, so the 8,192 do not cut it short.
- **M6. A pause of the process is not silence.** After one, the socket is read before a timer is judged, and only its first 250 ms count. The answer to something sent before a pause gives no round-trip sample, except at an end that is paused so often that it gets nothing better. Nor does the answer to anything sent before a silence of 2 s or more was over, since it may have waited for as long as the other side was held, unless three silences in a row have brought nothing better.
  - **A client that slept goes by the calendar,** on every carrier, since its own clock may have stood still while the server let go by M5. Before each read it reckons by the calendar how long ago the newest thing the server has answered was sent. When that is over the server's limit, and over 1 s more than its own clock counted, the server has 3 s to answer something sent from then on: with an ack, or the answer to a challenge or a QX_PING. Without one the session ends as in M5 as soon as it is silent. Any leap of the calendar by over 1 s is a pause too, so what was sent before it gives no round-trip sample. A calendar that somebody has set looks the same, and ends no session whose server answers.
- **M7.** IPv4 and IPv6 are equal. An IPv4 player on an IPv6 socket is reported by the plain IPv4 address. A client drops what comes from another address than it sent to. A server socket bound to every address cannot promise the right one where the host has several of one family, so such a server names the one it uses, at most one of each family. It then has a socket for each family, on the same port.
- **M8.** After a move, every ack-needing packet is padded to 1,200 bytes until one of that size is acknowledged. The same holds once packets have been lost for M1's limit, or 3 round trips if that is longer, with none as large as the largest of them acknowledged. A path that carries only smaller ones is then silent by M1. While packets have to be full, a PING waits for room in the window as data does, until the session is silent.
  - A server that is silent while its packets have to be full sends no small ones either, as RFC 9000 §14.2 demands: its acks go along with the next full PING. Only a client can look for another path (M2), and one that went on being acknowledged in small packets never would.
  - A client in that state looks for a path by itself, and goes on acknowledging in small packets. We depart from §14.2 there: what the server sends would stop coming too, for as long as the client finds no other path.
- **M9.** A server follows at most three moves a second. A packet from elsewhere beyond that changes nothing, and the next one is judged anew.

## 6. The stream

- **A message** is its length as **i**, then its bytes. A length of 0 is a message. One over the receiver's limit closes the connection with `MessageTooLarge` as soon as the length is read.
- **Sent data is remembered as byte ranges** and resent as data, never as whole packets. The bytes at an offset never change.
- **Flow control** (RFC 9000 §4): the stream limit rises whenever a quarter of the window has been handed to the application's queue. A limit frame always carries the newest value and is sent again when its packet is lost.
- **Gaps:** a receiver keeps at most window ÷ 1,200 + 2 separate stretches. A packet that would add one more is not acknowledged. One that extends the unbroken data is never refused.

## 7. Acknowledging

- An ACK goes out at once on every second ack-needing packet, on one that arrives out of order or after a gap, and when a packet was not kept; otherwise within 25 ms. M8 has a silent server wait longer.
- A packet is acknowledged only when everything in it was kept.
- At most 32 ranges are remembered. Ranges an acknowledged ACK reported are dropped.

## 8. Losses and speed

### 8.1 Finding losses

RFC 9002 §6. A packet is lost when one sent three or more later was acknowledged, or after 9/8 of the larger of the latest and smoothed round trip. Ack-only packets count as "later".

### 8.2 Probing for an answer

- A PTO sends two packets. The first holds the lowest unacknowledged bytes, and the second goes on where it ended, or repeats them when nothing else is left to send. The PTO doubles each time.
- Persistent congestion is declared after 3 PTOs without backoff (RFC 9002 §7.6), and brings the window to its minimum. A trial that runs then (§8.3) ends and says nothing. A packet sent before that and found lost only later does not cut again: slow start would end at 2 packets.

### 8.3 Speed

CUBIC (RFC 9438) in bytes. It starts at 10 packets and never goes below 2. It is paced at 1.25 times the window per round trip, 2 times during slow start, with a burst allowance of 10 packets and a cap of 1 MiB/s. Where that cap is what holds the sender back, the window stops a quarter above what it needs. Only stream data waits for the pace. PINGs, probes and control frames count towards it, for one packet at most, and every packet that needs an ack counts as at least 256 bytes.

**The departure: the kept window.** CUBIC cuts its window by 30% on every loss. Here a loss does not take it below

> max(16 packets, 400,000 B/s × lowest round trip), at most 64 packets

while both of these hold:

1. **No queue shows.** The lowest round trip of the last two round trips is above the lowest of the last 10 s by no more than the larger of 10% + 5 ms and 4 × *variation*. Samples here have the peer's reported ack delay taken off. *Variation* is the moving average, weight 1/16, of the difference between neighbouring samples. A queue lifts all samples together; varying delay makes neighbours differ.
2. **No policer shows.** A policer shows when a loss leaves more than 5 of the last 100 packets lost, counting only those sent in the second before it and not the 100 ms that lost most: a policer keeps dropping, a short fade does it once. The window is then not kept for 75 round trips, at least 3 s, from the last such loss, unless a trial shows a lossy link. A packet declared lost and acknowledged after all counts as arrived, and ends a wait that would not have begun without it, or packets out of order would pass for a policer.

**A lossy link** loses packets whatever the speed, and would pass for a policer. The difference is what comes of going faster, so while the window is not kept, the sender tries it:

- A trial begins at a loss, once the window holds the sender back, no queue shows, and 1 s or 5 round trips have gone by since the first loss that showed a policer. At least 2 packets and 1 in 80 have to be lost of those sent meanwhile: a policer that a slower sender keeps under drops next to nothing.
- 32 packets go with the window doubled. Those after them wait for the outcome with the window from before. Nothing a trial loses cuts the window until it has ended.
- The link is lossy when at most 3 packets are lost beyond 1.5 times the share lost since that first loss, or beyond 15% if that is less, and no queue shows. A policer drops about half. After a trial that fails the wait for the next one starts over at twice the length, up to 64 times. One in which fewer than 16 packets left within 1 s and a round trip says nothing.
- On a lossy link the window is kept again, not below max(10 packets, 300,000 B/s × lowest round trip), at most 64 packets and at most what a trial has passed with. While that is less, the next loss begins another trial, and so does the first after 10 s. The 10% are left out of what may show a queue, and 1.5 times the lost share, 15% at most, are added to the 5 packets that show a policer.
- That ends when a trial loses too many or a policer shows, which counts as a trial that failed, when the session moves, or once no more than 5 of the last 100 packets have been lost for 30 s.

But for a trial and its outcome, the kept window never raises the window. Persistent congestion ignores all of this. A cut is undone when every packet it was made for turns out to have arrived (RFC 9438 §4.9).

RFC 9002 §7 allows another controller that meets RFC 8085 §3.1. Measured once on 12 simulated links that count their buffer in bytes, beside our own CUBIC with packets as large, it took 1.0 to 1.2 times that one's share, and up to 1.5 times where the delay varied by 0-30 ms each way. **Beside Linux's CUBIC, where a router counts bytes and not packets, it took up to 2.1 times** at a round trip of 40 ms and up to 1.7 times at 60 and 100 ms, partly because its 1,200 bytes find room where 1,500 do not. The kept window is not the reason: on two such links it took 1.7 and 1.6 times, and our CUBIC without it 1.6 and 1.8. On links that drop the excess it lost at most 2.6 times what CUBIC loses in the first half minute, when most trials fall, and later about as many as without them. **Where a router drops early to keep its queue short, it took up to 2.5 times** the share of a CUBIC flow, on a link of 250 KB/s: losses that other traffic causes there pass for the link's own. [conformance.md](conformance.md#rfc-9002) names the bounds the tests hold it to.

## 9. TLS and WebSocket

### 9.1 Records

QMux draft-02 is pinned. After Started, each side's first frame is QX_TRANSPORT_PARAMETERS with:

- `initial_max_data` 2^62 - 1;
- its window, as `initial_max_stream_data_bidi_local` from the client and `_remote` from the server;
- from the server, `initial_max_streams_bidi` 1.

The first and the last never differ, so what the other side says there is checked for its form and not looked at.

`max_record_size` is left at its default, so a record holds at most 16,382 bytes of frames. On a WebSocket all of this, the prologue included, travels in binary messages. Where one ends means nothing to the receiver.

Frames sent here are STREAM, MAX_STREAM_DATA, STREAM_DATA_BLOCKED, CONNECTION_CLOSE, QX_TRANSPORT_PARAMETERS and QX_PING. PADDING, MAX_DATA and DATA_BLOCKED are read and change nothing. RESET_STREAM, STOP_SENDING and the stream-count frames close with PROTOCOL_VIOLATION, as in §4.4. A frame QMux prohibits, such as PING or ACK, closes with FRAME_ENCODING_ERROR.

The prologue stands in for ALPN, as QMux §8.1 permits.

### 9.2 Our rules

- **T1.** A write holds at most 16 KiB, in whole records. One write is in progress at a time.
- **T2.** A QX_PING goes out with stream bytes when none is unanswered, after every 16 KiB handed over, and at least every second. In a silence that second becomes an 80th of the time it has lasted, where that is longer, but never more than 30 s: many a proxy closes a link that has been quiet for a minute. Its answer proves that everything before it arrived. At most 128 KiB may be unproven. A receiver must answer the newest ping, and only that one: QMux permits an answer, requiring it is ours.
- **T3. Silence** starts when nothing has arrived for 1 s. The limit is the larger of 2 s and 4 lowest round trips, at most 8 s. M5's limits count from the same start.
- **T4.** A failed write stops writing only. The read side decides how the session ended. A stream that ends without CONNECTION_CLOSE is reported as lost.
- **T5.** The closer half-closes after its last write completes. On macOS and iOS it ends TCP alone, without TLS's close_notify, after which their TLS would read nothing. By T4 nobody takes that for a goodbye. It then reads until the peer ends, until 10 s pass without a byte, counted from the close at the earliest, or 30 s in all.

## 10. Closing

- **C1.** *Abort* sends CONNECTION_CLOSE at once. *Drain* first sends everything appended and closes when it is acknowledged, or written out on TLS and WebSocket. There the closer is Down only once the other side has ended the link too, or what it still carries would be lost. A Drain becomes an Abort after 10 s, counted from the end of the login when that comes later. A client that drains before its login is through goes on logging in when it has appended something, and ends at once when it has not.
- **C2.** The first reason wins. Receiving a close stops one's own Drain.
- **C3. A goodbye is confirmed.** On UDP whoever receives a CONNECTION_CLOSE answers it once with one of its own, where it came from, 0x1c with NO_ERROR, as RFC 9000 §10.2.2 permits, and is done. The closer keeps a small record with only the keys, the packet counter and the close frame. It says the same again after a PTO without an answer, four times in all, and to late packets for 10 s, one for each of the 1st, 2nd, 4th, 8th that verifies, within M4. A server's record answers for as long as its limit in M5 and 10 s more: a client that was cut off looks for it for 5 s more than that limit, counted from a packet of its own. Such a record takes 27 KB and holds one of H4's places, so there are 4,096 at most, 16 from one address, and the oldest makes room for whoever comes. The answer ends the record at once, and so does a reset. Nobody is told on a path that never answered. A session that ended in silence tells only a client that comes back within 10 s.
- **C4.** A session whose unacknowledged and unsent bytes pass its cap is aborted with `Overflow`.

An application's reason travels in CONNECTION_CLOSE 0x1d as its error code. The library's own reasons use 0x1c with RFC 9000 §20.1's codes, or these in 0x1d:

| Code | Name |
|---|---|
| 0xFFFF0001 | `Overflow`: C4, or the memory limits of H5 |
| 0xFFFF0002 | `MessageTooLarge` |
| 0xFFFF0003 | `NumbersExhausted`: packet 2^28 - 65,536 is reached |
| 0xFFFF0004 | `Fault`: one side failed while serving the connection, or broke the protocol. Never sent: it stands for every code of 0x1c when an application is told. Of a failure the other side is told INTERNAL_ERROR once on UDP, if what failed can still send it, and elsewhere the link ends |
| 0xFFFF0005 | `SilentTooLong`: M5 ended the session. On UDP see C3 |
| 0xFFFF0006 | `LoginEnded`: the login ended before both sides agreed on a carrier (S6) |
| 0xFFFF0007 | `Outdated`: the client's version or fingerprints are not the server's. Sent in Refuse |

An application may not use a code from 0xFFFF0000 up.

## 11. Limits against hostile traffic

An address means one IPv4 address or one IPv6 /64. A network means a /24 or a /48.

- **H1.** For each packet: parse, find the id, verify, then check the replay window of 8,192 numbers and move it. Checking the number first would tell an observer, by its speed, whether it had been seen (RFC 9001 §9.5). A packet that does not verify is never answered, not even by what is left of a closed session, and costs its sender no budget. One for an unknown id gets a reset at most (H9), and for a made-up one not even that.
- **H2** is in §4.3.
- **H3.** A connection may send 4,000 packets a second, burst 8,000. What goes beyond is dropped.
  - Every 16 frames in a packet count as another one. A PATH_CHALLENGE counts as 512 frames, and 4 messages, 8 ranges that an ACK names, or 16 of our packets that it has us look through as one each. Of the challenges that wait at the same time eight are answered, where RFC 9000 §8.2.2 wants an answer to each: an answer is 1,200 bytes long.
  - TLS and a WebSocket can drop nothing, so a link that is past the limit is not read until it is back within it. Messages count there as above.
  - What such a link carries beside our bytes has a limit of its own: the headers of records and frames, a WebSocket's pings, TLS messages such as key updates. After the first 32 KiB, a TLS record that is still incomplete among them, it is read at 128 KiB a second, however many bytes of ours come between: on TLS that is some 5,000 records, or flushes, a second. That only slows a link down and never ends it.
- **H4.** Everybody not logged in shares one pool of places, 4,096 by default, of which 1,024 may be held by those who have not said Hello.
  - Its first half is open to whoever comes, and sessions that are over take nothing of it. Once that is taken, an address and a network have limits of their own, 16 and 256 by default, and 16 and 128 before Hello. Whoever is past one makes room for the newcomer, one for one.
  - Room is made, at once, by the first of these there is: one that is over and only lingers (T5, C3), the one that ended first; one that has sent nothing, oldest first; the one kept waiting longest for its next byte, or once through TLS for its next whole record, if over 4 s, which is more than a client that tries UDP takes to choose (S3). That is counted by the clock of the worker that reads it, up to when it last looked: a pause of the process is no waiting (M6). Without any the newcomer is refused. A server with no connection to spare does the same. Whoever goes is told once, if it has proven to be there, and nobody waits for that to arrive.
  - A session that had logged in takes a place again once it is over.
  - A WebSocket behind a proxy that names the client counts from its request. Until then it has one of a fixed number of places, given out by the same rule.
  - A session on TLS gets at most 8 reads before the others have had their turn. One read may have to unpack any amount before it finds bytes of ours, so it is done beside the worker's thread for whoever has not logged in, and for anybody else once what comes beside our bytes is 17 KiB ahead of 16 KiB a second, on a WebSocket 1 KiB. A client has no others to hold up, and goes by 128 KiB a second.
  - When the loop's ring has no room for all, the next to be served are those behind whoever got the last of it.
- **H5.** Past the limit on memory for sending, goodbyes still being delivered are cut short first, then sessions not logged in close, then whoever holds the most. An append that would not fit even then closes its own connection and no other. An application can ask first whether an append fits, and then nobody is closed for it: two blocks of 4 KiB are each connection's own at any time, and the rest is shared. While half of that is free a connection may hold its whole cap, and below that less and less. Received bytes the application has not read have a limit of their own, shared out among the workers; past it, whoever has sent the most is closed, those not logged in first, and those whose client is gone already lose what they had still to say.
- **H6.** TLS 1.2 and 1.3 only, with ephemeral key exchange, without resumption or renegotiation.
  - Windows and Android choose the suites of TLS 1.2 by their own policy, so there ephemeral keys are the system's to promise: a server on Windows with an RSA certificate has to have the static-RSA suites switched off.
  - A certificate has to lead to one of the client's roots and name the host it dialled. Revocation is not checked, and nothing a certificate names is fetched. A client that names no roots trusts the system's over a WebSocket, and nobody otherwise.
- **H7.** A server certificate is not checked only when the configured server is itself `localhost` or a loopback address. A name that resolves there is checked, and so is a proxy in front of WebSockets wherever it is.
- **H8.** All randomness comes from the system generator outside tests.
- **H9.** A worker sends at most 10,000 resets a second, 1,000 at once, and none for an id that had one in the last 250 ms. That is kept in 16,384 slots, for whichever ids fall into them, so that a few ids sent again and again take a few slots and no more. A made-up id has no proof (§4.7) and takes nothing of either. Looking at it costs a third more than dropping it unseen, and all the resets together some 5% of a core.
  - Simulated, all 8,000 players of a worker that was away for up to 10 s hear within 1.8 s, though a stranger sends 10,000 made-up ids a second.
  - Somebody whose address a stranger forges gets fewer bytes than the stranger sends.

## 12. Guarantees

| | Always true | Carriers |
|---|---|---|
| **A** | No key and nonce pair seals two packets | UDP |
| **B** | Delivered bytes are a prefix of appended bytes, each once | All |
| **C** | Every unacknowledged byte is in flight or queued | UDP |
| **D** | If the newest address works both ways, and the client has ids to spare, the server ends up there. An unproven address never gets more than 3 times what it sent | UDP |
| **E** | Every connect and every Up ends in exactly one Down | All |
| **F** | While the application keeps reading, the sender eventually gets credit | All |
| **G** | A healthy idle link is never silent or behind | All |

D takes time. Simulated at a round trip of 50 ms, a move that the device reports takes up to 0.3 s. Of those it does not report, 95 in 100 take up to 2.3 s, or 4.5 s with 30% loss.

G has a limit: at 15% loss an idle hour sees up to 2 false silences on average.
