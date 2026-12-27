# Conformance

Every MUST, MUST NOT, SHALL and REQUIRED of the standards [protocol.md](protocol.md) builds on, with the tests that hold it, or why it is left out. A row covers every requirement of its section unless it says which. `ConformanceTests` fails when a test named here is gone.

## RFC 9000, held

| § | Requirement | Held by |
|---|---|---|
| 2.2 | Stream data arrives as an ordered byte stream | `StreamTests.EverySeed`, `EngineTests.EverySeed`, `JudgeTests.Talks` |
| 2.2 | The data at an offset never changes | `StreamTests.EverySeed`, `EngineTests.EverySeed` |
| 2.2, 4.1, 4.6, 19.9, 19.10 | Nothing is sent past the peer's limit for the stream | `StreamTests.BlockedSender`. The limits for all streams together and for their number are the same between any two ends (protocol.md §4.5 and §9.1), and nothing reaches them |
| 4.1, 19.9, 19.10 | Data past our limit closes with FLOW_CONTROL_ERROR | `EngineTests.Hostile`, `RecordTests.Hostile` on TLS |
| 4.1 | A limit that does not rise is ignored | `StreamTests.BlockedSender` |
| 4.2, 4.6 | Credit is given without waiting to be asked | `EngineTests.Credit` |
| 4.4 | Flow control state lasts as long as the direction | `EngineTests.CreditWhileDraining` |
| 4.6, 19.11 | A stream past the limit closes with STREAM_LIMIT_ERROR | `EngineTests.Hostile`, `EngineTests.HostileToClient` |
| 5.1 | An id tells an observer nothing and is issued once | Reviewed, not tested: 6 bytes are drawn from the system's generator, and one that is taken is drawn again. The other 2 are AES of those, and look as random to whoever has no key |
| 5.1 | An address without ids serves one connection | `ClientMoveTests.Moves`: each path opens a socket, and only its own connection holds it |
| 5.1.1 | Sequence numbers rise by 1 | `LimitTests.RetiredId` |
| 5.1.1 | An issued id is accepted until retired | `RoamingTests.Ids` |
| 5.1.1 | Never more ids than the peer's limit; more than ours closes with CONNECTION_ID_LIMIT_ERROR | `LimitTests.HostileIdsToClient`, `ClientMoveTests.RetiredWhileSearching` |
| 5.1.2, 19.15 | A raised Retire Prior To retires the older ids; one that does not rise is ignored | `LimitTests.RetirePriorTo`, `LimitTests.LowerRetirePriorTo` |
| 5.2 | A bad packet changes nothing or closes the connection | `EngineTests.Hostile` |
| 5.2.3, 21.11 | Nobody gets a reset for an id that may be in use | `ResetTests.NoOracle` for all ports of one server. That two servers do not share a key is the application's to see to, and `NetServerOptions.ResetKey` says so |
| 8, 8.2.2, 9.3, 9.3.1 | An unproven address gets at most 3 times what it sent | `ServerMoveTests.Amplification` |
| 8.2.1 | Challenge data is unpredictable | `LimitTests.DrawnChallenges` |
| 8.2.1, 8.2.2 | Challenges and responses are padded to 1,200 B unless the 3 times limit forbids it | `RoamingTests.SmallPath`, `ClientMoveTests.AnswersOnTheActivePath`, `ServerMoveTests.Amplification` |
| 8.2.1 | A small datagram with one is still read | `ClientMoveTests.AnswersOnTheActivePath` |
| 8.2.1, 8.2.3 | A path proven small is proven again at full size | `RoamingTests.SmallPath`, `RoamingTests.NewMappingOntoSmallPath` |
| 8.2.2, 19.17 | A challenge is answered at once, with its data, on the path it came by, once | `LimitTests.WriteRuns` for a server, `JudgeTests.Moves` for the path and the data at both ends. Of those that wait at once only eight: **our departure**, H3, `AbuseTests.Challenges` |
| 8.2.2 | The challenger does not insist on that path | `ServerMoveTests.AnswerFromElsewhere` |
| 9 | No move before the handshake is confirmed | `ClientMoveTests.NotBeforeOpen`: a client looks for another path only once open |
| 9 | A changed peer address is validated unless it was before | `ServerMoveTests.LatePacketFromBefore`, `ServerMoveTests.Asks` |
| 9 | A client drops packets from an unknown server address | `EndpointTests.BlockedUdp` |
| 9.3 | A permitted move is followed and validated. **We permit it only once the address has answered**, and challenge it meanwhile | `ServerMoveTests.LatePacketFromBefore`, `ServerMoveTests.AnswerFromElsewhere`, `RoamingTests.NewMapping` |
| 9.3.2 | A failed move goes back to the last proven address | `RoamingTests.CopiesFirst`: an address that does not answer never takes the session |
| 9.3.3 | The old path is challenged too | `ServerMoveTests.Asks` |
| 9.4 | The old path teaches the new one nothing, and speed and round trip start over | `ClientMoveTests.Moves`, `ServerMoveTests.AnswerFromElsewhere`, `CubicTests.StartsOver` |
| 9.4 | The validation timer is no more aggressive than a PTO | `ServerMoveTests.Asks`: the server's is 1 s at first. `ServerMoveTests.AsksNewPort`: one PTO where only the port is new, and to the address left the longer of the two. The client asks every 250 ms: **our departure**, M2 |
| 9.5 | An id is used on one path only | `RoamingTests.Ids`; `EndpointTests.OwnAddressOnly` for the socket |
| 9.7 | IPv6 flow labels do not link paths | Left to the operating system: a new socket gets a new label |
| 10.2.1 | A closing endpoint answers at most 3 times what it gets | `ClosingTests.ClosedSessionAnswers`: each answer is smaller than three of the packets it answers |
| 10.2.2 | A draining endpoint sends nothing, but one CONNECTION_CLOSE before it begins | `EngineTests.PeerCloses` |
| 10.2.3, 11.1 | A fatal error is told in CONNECTION_CLOSE | `EngineTests.Hostile` for the peer's, `EndpointTests.TellsItsFault` for our own |
| 10.3 | A reset has the form of a short-header packet, and is random but for its token | `ResetTests.Limits`, `JudgeTests.Resets` |
| 10.3 | A packet that ends in the token is a reset, whatever its header | `ClientMoveTests.IsReset` |
| 10.3, 10.3.3 | A reset is smaller than what it answers, and a packet too small to be one gets none | `ResetTests.Sizes` |
| 10.3.1 | Only the token of an id in use counts, and only where it is used | `ClientMoveTests.IsNoReset` |
| 10.3.1 | Comparing tells nothing of the token | Reviewed, not tested: it takes the same time whatever differs |
| 10.3.1 | After a reset nothing is sent | `ClientMoveTests.IsReset`, `ClientMoveTests.GoodbyeToNobody` |
| 10.3.2 | A token is hard to guess, is one id's alone, and is found again from the id and the key | `ResetTests.Restarts`, `ResetTests.LaterIds`. An id is not used again: reviewed, not tested. After a billion ids under one key a new one is an old one with a chance of 1 in 280,000 |
| 11 | No reset where a frame could still be sent | `SimTests.MissedGoodbye`: what is left of a closed session answers with its close |
| 12.3 | Packet numbers rise and are never reused | `EngineTests.EverySeed`, `PacketTests.NothingIsUsedTwice` |
| 12.3 | A number is processed once, judged after decryption | `PacketTests.Refuses` |
| 12.4 | An empty packet closes with PROTOCOL_VIOLATION | `EngineTests.Hostile` |
| 12.4 | An unknown frame closes with FRAME_ENCODING_ERROR | `EngineTests.Hostile` |
| 12.4 | Frame types use the shortest encoding | `EngineTests.Hostile` |
| 13.1 | Acknowledged only when everything was processed | `EngineTests.RefusedPacket` |
| 13.2.1 | Acknowledged once, within 25 ms | `EngineTests.Acknowledging`. Where §14.2 forbids a small packet the ack goes with the next full one: `EngineTests.SaysNothingSmall` |
| 13.2.1 | One ack-only packet per ack-needing packet, none for ack-only ones | `EngineTests.Acknowledging` |
| 13.2.3 | A range is kept until its packets can no longer be accepted | `PacketTests.Refuses`, `EngineTests.AckRangesKept` |
| 13.2.5 | Ack delay leaves out what we did not cause | `GateTests.Pauses`: of a pause of the process it counts 250 ms at most |
| 13.3 | HANDSHAKE_DONE is sent again until acknowledged | `DialTests.Cuts`; `ClosingTests.ClosesBehindLostHandshakeDone` where a close comes first |
| 13.3 | Outdated frames are accepted | `StreamTests.BlockedSender` |
| 13.3 | Loss brings a speed-control response | `CubicTests.SlowStart` |
| 14 | The path carries 1,200 B; no fragments; Don't Fragment set | `UdpSocketTests.NeverFragments` reads the option back, on macOS for IPv6 alone. `DialTests.Times` for the fall back to TLS |
| 14 | A datagram of the wrong size never closes a connection | `LimitTests.WrongSizes` |
| 14.2 | On a path under 1,200 B sending stops, but for full packets and closes | `RoamingTests.NewMappingOntoSmallPath`: a server does not move onto one. `EngineTests.NarrowedPath`, `EngineTests.SaysNothingSmall` and `RoamingTests.Narrows` where the path in use becomes one. A client goes on acknowledging there: **our departure**, M8 |
| 17.1 | The full number before any ack, then enough bytes, read right though others were lost or came first | `PacketTests.Numbers`, `PacketTests.NumbersSurviveLoss` |
| 17.3.1 | A zero fixed bit is dropped; reserved bits are 0, else PROTOCOL_VIOLATION | `EngineTests.HeaderBits`, `EngineTests.EverySeed` |
| 17.4 | A disabled spin bit is ignored | `EngineTests.HeaderBits` |
| 19.3 | Both ACK types are read | `JudgeTests.OddPackets` |
| 19.3.1 | A negative packet number closes with FRAME_ENCODING_ERROR | `EngineTests.Hostile` |
| 19.8 | Offsets stay under 2^62 | `EngineTests.Hostile` |
| 19.8, 19.10, 19.13 | A frame for a stream the peer may not name closes with STREAM_STATE_ERROR | `EngineTests.Hostile`, `JudgeTests.OddPackets` |
| 19.15 | Id lengths 1 to 20; Retire Prior To at most the sequence number | `LimitTests.HostileIdsToClient` |
| 19.15 | A repeated frame is no error; one below Retire Prior To is retired at once | `LimitTests.RetirePriorTo`, `LimitTests.LowerRetirePriorTo` |
| 19.15 | A sender using no id refuses NEW_CONNECTION_ID with PROTOCOL_VIOLATION | `LimitTests.HostileIdsToServer` |
| 19.16 | Retiring an id never issued, or the one the packet used, closes with PROTOCOL_VIOLATION | `LimitTests.HostileIdsToServer` |
| 19.16 | An end that issued no ids refuses RETIRE_CONNECTION_ID | `LimitTests.HostileIdsToClient` |
| 19.20 | HANDSHAKE_DONE comes from the server, after the handshake; from a client it closes | `LimitTests.TooEarly` |
| 21.4 | An ack for a number never sent closes (a SHOULD we take as a must) | `EngineTests.SkippedNumbers`, `EngineTests.Hostile` |

## RFC 9000, left out

| § | Why |
|---|---|
| 2.1, 3.2, 3.3, 3.5, 4.5, 4.6 and 19.11 on MAX_STREAMS, 11.2, 19.4, 19.5, 19.14 | One stream that never ends and is never reset. RESET_STREAM, STOP_SENDING and the stream-count frames close with PROTOCOL_VIOLATION |
| 5.2.1, 5.2.2, 6.1, 6.2 | One version. The prologue carries ours; long headers are dropped |
| 7, 7.2, 7.3, 7.4, 7.4.1, 7.4.2, 7.5, 18.2, 19.6 | No QUIC handshake. protocol.md §3 and §4.5 fix the values. QMux brings 7.4 back on TLS, below |
| 8.1, 8.1.1, 8.1.2, 8.1.3, 8.1.4, 19.7 | No Retry and no tokens: the address is proven by PATH_CHALLENGE |
| 9.6.1, 9.6.2, 9.6.3, 21.5.3 | No preferred address |
| 10.1 | No negotiated idle timeout. M5 replaces it. Its usual 15 s is over three PTOs up to a 1.5 s round trip, and the least it can be set to, 10 s, up to 1 s |
| 10.2.3, conversion to 0x1c | Applies to Initial and Handshake packets, which do not exist here |
| 12.2 | Coalescing is for long headers. A short-header packet fills its datagram |
| 12.5, 13.2.6 | One packet number space |
| 13.4.1, 13.4.2.1, 13.4.2.2 | ECN is not used, and .NET does not show received marks |
| 14.1 | Applies to Initial packets |
| 14.2.1 | ICMP messages are ignored altogether |
| 17.2, 17.2.1, 17.2.2, 17.2.3, 17.2.4, 17.2.5, 17.2.5.1, 17.2.5.2, 17.2.5.3 | No long headers |
| 19.21 | No extension frames on UDP |
| 21.5, 21.12, 22.1.2, 22.1.3, 22.1.4, 22.2, 22.3, 22.4, 22.5 | Rules for future versions and registries |
| 9, `disable_active_migration` | Never set, so nothing depends on it |
| 12.3, number 2^62 - 1 | A session closes at 2^28 - 65,536 |
| 1.2 | Defines the words themselves |

## RFC 9001

| § | Requirement | Held by |
|---|---|---|
| 5.1 | HKDF-Expand-Label with the QUIC labels | `PacketTests.WorkedPacket` |
| 5.3 | The key is retired before its limit | `EngineTests.NumbersRunOut` |
| 5.4.2 | A packet too short for a header sample is dropped | `LimitTests.WrongSizes` |
| 5.5 | A later packet that does not verify is dropped | `PacketTests.Refuses`, `EngineTests.EverySeed` |
| 5.7 | No packet is read before the handshake | `LimitTests.TooEarly`: stream bytes before the choice close. TLS has authenticated the server by then, so probes, pings and ACKs are read |
| 6.6 | Sent packets are counted per key | `RoamingTests.Ids`: a count that started over would make the sealer throw |
| 6.6 | Failed verifications are counted, and the limit closes with AEAD_LIMIT_REACHED | `LimitTests.ForgeryLimit` |
| 9.5 | Unmasking, number recovery and decryption are one step without a timing signal | `EngineTests.EverySeed` for the outcome. That nothing shows in the timing is reviewed, not tested |
| 9.5 | Building a packet does not reveal its number | Reviewed, not tested: no branch depends on the number but its length |

Left out:

| § | Why |
|---|---|
| 2, 4, 4.1.2, 4.1.3, 4.2, 4.4, 4.6.1, 4.6.2, 4.8, 4.9, 4.9.1, 4.9.2, 4.9.3, 5.2, 8.1, 8.2, 8.3, 8.4, 9.3 | The QUIC handshake |
| 5.3 on cipher suites, 5.4.1, 6.6 on defining limits, 9.4 | One fixed cipher suite, nothing negotiated |
| 5.6, 9.2 | No 0-RTT |
| 6, 6.1, 6.2, 6.3, 6.4 | No key update. A packet with key phase 1 does not verify and is dropped |
| 6.6 on stateless reset | At the limit the close frame is repeated until it is answered, and to a peer that still sends (C3). Resets come only once nothing is left of the session |

## RFC 9002

| § | Requirement | Held by |
|---|---|---|
| 5.1 | A sample needs a newly acknowledged ack-needing packet | `EngineTests.FilledHole`, `EngineTests.WhatCountsAsLater` |
| 5.2 | The lowest round trip is the first sample, then the least | `EngineTests.LossTimerAlone` |
| 5.3 | Ack delay is capped at 25 ms and never takes a sample below the lowest | `EngineTests.ClaimedAckDelay` |
| 6.1.2, 6.2.1 | Timers are at least 1 ms | `EngineTests.SkippedNumbers`, `LimitTests.Steady` |
| 6.2 | A PTO marks nothing lost | `EngineTests.ProbeTimeouts` |
| 6.2.1 | The PTO doubles and is not set beside a loss timer | `EngineTests.ProbeTimeouts`, `EngineTests.LossTimerAlone` |
| 6.2.1 | An acknowledgement restarts the PTO | `EngineTests.IdlePings`, `LimitTests.AckEndsBackoff` |
| 6.2.2.1 | No PTO while the 3 times limit blocks sending | `DialTests.UnprovenChoice`: until its first address has answered a server sends nothing but probes |
| 6.2.4, 7.5, 7.6.2 | A PTO sends ack-needing packets, unblocked and counted | `EngineTests.ProbeTimeouts`, `EngineTests.ProbesGoOn`, `LimitTests.ProbesAsk` |
| 7 | The controller meets RFC 8085 §3.1 | `SpeedTests.Shares`: at most 1.5 times the share of one competing CUBIC flow, and `SpeedTests.SharesWhereDroppedEarly` 2.6 times on a narrow link whose router drops early to keep its queue short. `SpeedTests.Policed`: at most 2.5 times what CUBIC loses on a link that drops the excess. All simulated. A drop in bandwidth is simulated in `bench/` only |
| 7 | The window holds, except for probes | `EngineTests.EverySeed`. A PING passes it too, a full one only once silent or beside the answer to a challenge: **our departure**, M1 and M8, held by `ServerMoveTests.PingsOnceSilent` |
| 7.3.1 | Loss ends slow start | `CubicTests.SlowStart` |
| 7.4 | A loss after the first acknowledged packet counts | `EngineTests.PersistentCongestion` |
| 7.6.2 | Persistent congestion brings the minimum window | `CubicTests.Persistent`, `CubicTests.Kept`. A packet from before it that is found lost later does not cut again, unlike in the pseudocode of B.8: `EngineTests.LostBeforeCollapse` |
| 7.7 | Bursts are paced or limited | `EngineTests.Bursts` |

Left out:

| § | Why |
|---|---|
| 2 | Defines the words themselves |
| 6.2.1 on packet number spaces, 6.2.2, 6.4 | One space, and keys are never dropped in mid-session |
| 6.2.2.1 on Handshake and Initial packets | No QUIC handshake |
| 7.3.2, 7.3.3 | NewReno's own cut and growth. CUBIC and the kept window replace them, as §7 allows |

## RFC 9438

| § | Requirement | Held by |
|---|---|---|
| 4.2 | Time limited by the application does not count | `CubicTests.Idle` |
| 4.4, 4.5 | Growth follows the formula in both regions, within 2% over 20 s | `CubicTests.Formula` |
| 4.6 | Loss cuts the window and the threshold at once | `CubicTests.SlowStart`: a loss cuts to 70%, unless the kept window holds or a trial runs: **our departure**, `CubicTests.Kept`, `CubicTests.Tries` |
| 4.6 | The window does not grow while it is not used | `CubicTests.Idle`, `CubicTests.PastTheCap` |
| 4.8 | After a timeout growth starts afresh from the window it left | `CubicTests.Persistent` |
| 4.10 | Slow start below the threshold | `CubicTests.SlowStart` |

Left out: §2 defines the words. §4.6 on ECN: ECN is not used. §4.10 on HyStart++: a SHOULD we skip, since the rate cap ends slow start early.

## QMux draft-02

| § | Requirement | Held by |
|---|---|---|
| 3.2 | A frame fits one record; a cut frame closes with FRAME_ENCODING_ERROR | `RecordTests.Hostile`, `QmuxTests.Talks`, `QmuxTests.OddRecords` |
| 4 | Prohibited frames are not sent and close with FRAME_ENCODING_ERROR | `RecordTests.Hostile`, `QmuxTests.Talks` |
| 4.1 | Stream data is sent in order; a jump closes with PROTOCOL_VIOLATION | `RecordTests.Hostile`, `QmuxTests.Talks` |
| 4.2 | QX_TRANSPORT_PARAMETERS is sent at once, first and once; otherwise PROTOCOL_VIOLATION | `RecordTests.ParametersFirst`, `RecordTests.Hostile` |
| 4.2 | Nothing that needs the peer's parameters is sent before they arrive | `RecordTests.ParametersFirst` |
| 4.3 | Ping numbers rise and answers echo them; a wrong one closes with PROTOCOL_VIOLATION | `RecordTests.Hostile`, `QmuxTests.Talks` |
| 5.1 | Prohibited parameters close with TRANSPORT_PARAMETER_ERROR; unknown ones are ignored | `RecordTests.Hostile`, `RecordTests.Tolerant` |
| 5.2 | Record sizes keep to the limit; a limit under 16,382 closes | `RecordTests.Hostile`, `RecordTests.Tolerant` |
| 6 | Reading never waits for the application | `RecordTests.Arrives`, whose ring is often full |
| RFC 9000 7.4 | A bad parameter, or one of the standard's that comes twice, closes with TRANSPORT_PARAMETER_ERROR | `RecordTests.Hostile` |
| RFC 9000 4.6 | A stream count above 2^60 closes with TRANSPORT_PARAMETER_ERROR | `QmuxTests.OddRecords` |

Left out:

| § | Why |
|---|---|
| 8.1 | The prologue agrees on the protocol, which the section permits |
| 8.2 | No 0-RTT |
| 9.1, 9.2 | Neither extension is used |
| 2 | Defines the words themselves |
