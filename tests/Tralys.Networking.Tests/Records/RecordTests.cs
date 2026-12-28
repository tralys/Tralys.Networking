using Tralys.Networking.Boundary;
using Tralys.Networking.Testing;
using Tralys.Networking.Tests.Engine;

namespace Tralys.Networking.Tests.Records;

public class RecordTests
{
    const long Ms = Micros.Millisecond;
    const long Second = Micros.Second;

    // QX_TRANSPORT_PARAMETERS with a window of 1,000 for the stream either end may send on.
    const string Parameters = "ff5153300d0a0d0a 08 05 02 43e8 06 02 43e8";
    const string Ask = "f48c67529ef8c7bd";
    const string Answer = "f48c67529ef8c7be";

    static byte[] Record(string frames)
    {
        var bytes = ScriptedPeer.Hex(frames);
        var size = new byte[8];
        return [.. size[..Varint.Write(size, bytes.Length)], .. bytes];
    }

    static RecordEnd Told(bool isServer, params string[] records) =>
        Told(new RecordEnd(isServer), records);

    static RecordEnd Told(RecordEnd end, params string[] records)
    {
        foreach (var record in records)
            end.Core.OnBytes(Record(record), 0);
        end.Receive(0);
        return end;
    }

    static (RecordWorld World, RecordEnd Client, RecordEnd Server) Linked(
        ulong seed = 1,
        Pipe? up = null,
        Pipe? down = null,
        NetLimits? limits = null,
        int slots = 64
    )
    {
        var (client, server) = (
            new RecordEnd(isServer: false, limits, slots),
            new RecordEnd(isServer: true, limits, slots)
        );
        return (new RecordWorld(seed, up ?? new(), down ?? new(), client, server), client, server);
    }

    // Appends every so often for as long as the session is there.
    static void Talk(RecordWorld world, int from, long every, int bytes) =>
        world.Clock.After(
            every,
            () =>
            {
                if (world.Ends[from].Core.IsEnding)
                    return;
                world.Ends[from].Append(new byte[bytes]);
                world.Serve(from);
                Talk(world, from, every, bytes);
            }
        );

    [Test]
    [Category(Seeds.Category)]
    [DisplayName("B, F: every message arrives once and in order, wherever the link cuts the bytes")]
    public async Task Arrives()
    {
        var wrong = new List<string>();
        foreach (var seed in Seeds.Scaled(300, usuallyFrom: 1))
        {
            var rng = new SimRandom(seed);
            NetLimits? limits = rng.Chance(50) ? null : new NetLimits(8_192, 4_000, 60_000);
            var pipe = new Func<Pipe>(() =>
                new Pipe
                {
                    Delay = rng.Below(100) * Ms,
                    BytesPerSecond = rng.Between(50_000, 5_000_000),
                }
            );
            var (world, client, server) = Linked(seed, pipe(), pipe(), limits, rng.Between(1, 8));
            RecordEnd[] ends = [client, server];
            Queue<byte[]>[] sent = [new(), new()];
            for (var i = 0; i < 80; i++)
            {
                var from = rng.Below(2);
                var message = new byte[rng.Below(limits is null ? 20_000 : 4_000)];
                rng.Fill(message);
                world.Clock.At(
                    rng.Below(3_000) * Ms,
                    () =>
                    {
                        if (ends[from].Unproven + message.Length + 4 > 60_000)
                            return;
                        ends[from].Append(message);
                        sent[from].Enqueue(message);
                        world.Serve(from);
                    }
                );
            }
            world.Clock.RunUntil(60 * Second);
            for (var to = 0; to < 2; to++)
            {
                var isSame = ends[to].Received.Count == sent[1 - to].Count;
                foreach (var (got, meant) in ends[to].Received.Zip(sent[1 - to]))
                    isSame &= got.AsSpan().SequenceEqual(meant);
                if (!isSame || ends[to].Unproven > 0 || ends[to].Core.IsEnding)
                    wrong.Add(
                        $"seed {seed}: end {to} got {ends[to].Received.Count} of {sent[1 - to].Count}, {ends[to].Unproven} B unproven"
                    );
            }
            foreach (var end in ends)
                if (end.BlocksLeft() is not (0, <= 1))
                    wrong.Add($"seed {seed}: blocks were not given back");
        }

        await Assert.That(wrong).IsEmpty();
    }

    [Test]
    [DisplayName("$rule: [$frames] to a server with a window of 8 bytes closes with $code")]
    [Arguments("QMux §4.2 a STREAM frame first", "0a000161", 0x0A, false)]
    [Arguments("QMux §4.2 parameters a second time", Parameters, 0x0A, true)]
    [Arguments("QMux §4 PING", "01", 0x07, true)]
    [Arguments("QMux §4 ACK", "0200000000", 0x07, true)]
    [Arguments("QMux §4 CRYPTO", "06000100", 0x07, true)]
    [Arguments("QMux §4 NEW_CONNECTION_ID", "18", 0x07, true)]
    [Arguments("QMux §4 PATH_CHALLENGE", "1a0102030405060708", 0x07, true)]
    [Arguments("QMux §4 HANDSHAKE_DONE", "1e", 0x07, true)]
    [Arguments("QMux §3.2 a frame cut short", "0a000561", 0x07, true)]
    [Arguments("QMux §4.1 an offset one byte ahead", "0e00010161", 0x0A, true)]
    [Arguments("QMux §4.1 bytes sent again", "0e0000020161 0e00010161", 0x0A, true)]
    [Arguments("QMux §4.3 a ping number that does not rise", Ask + "05" + Ask + "05", 0x0A, true)]
    [Arguments("QMux §4.3 an answer to no ping of ours", Answer + "05", 0x0A, true)]
    [Arguments("RFC 9000 §4.1 past the window", "0a0008 40ff010203040506 0e00080107", 0x03, true)]
    [Arguments("RFC 9000 §4.6 a second stream", "0a0400", 0x04, true)]
    [Arguments("§4.4 RESET_STREAM", "04000000", 0x0A, true)]
    [Arguments("RFC 9000 §12.4 PADDING spelled long", "4000", 0x0A, true)]
    [Arguments("§6 a message over the limit", "0a0004 80010001", 0xFFFF_0002L, true)]
    [Arguments(
        "QMux §5.1 a parameter of a packet's",
        "ff5153300d0a0d0a 04 03 02 44b0",
        0x08,
        false
    )]
    [Arguments("RFC 9000 §7.4 a parameter twice", "ff5153300d0a0d0a 06 040101 040101", 0x08, false)]
    [Arguments(
        "QMux §5.2 records under 16,382",
        "ff5153300d0a0d0a 0b c571c59429cd0845 02 7ffd",
        0x08,
        false
    )]
    public async Task Hostile(string rule, string frames, long code, bool isIntroduced)
    {
        var limits = RecordEnd.Limits with { Window = 8 };
        var end = Told(
            new RecordEnd(isServer: true, limits),
            isIntroduced ? [Parameters, frames] : [frames]
        );
        var said = Convert.ToHexStringLower(end.Write(0) ?? []);
        var close = new byte[8];
        var expected = Convert.ToHexStringLower(close[..Varint.Write(close, code)]);

        await Assert.That(end.Received).IsEmpty();
        await Assert.That(end.DownWhy.Reason).IsEqualTo((uint)code);
        await Assert.That(said).EndsWith(code < 0x100 ? $"1c{expected}0000" : $"1d{expected}00");
        await Assert.That(end.Core.HasSaidAll).IsFalse();
    }

    [Test]
    [DisplayName(
        "QMux §5.1 and §5.2: unknown parameters are ignored, and a record over 16,382 bytes closes"
    )]
    public async Task Tolerant()
    {
        var unknown = Told(isServer: true, "ff5153300d0a0d0a 06 1b 00 7fff 01 00");
        var large = new RecordEnd(isServer: true);
        large.Core.OnBytes([0x7f, 0xff], 0);
        var empty = new RecordEnd(isServer: true);
        empty.Core.OnBytes([0], 0);

        await Assert.That(unknown.Core.IsEnding).IsFalse();
        await Assert.That(large.Core.IsEnding && empty.Core.IsEnding).IsTrue();
    }

    [Test]
    [DisplayName("QMux §4.2: parameters go first, and no stream bytes before the peer's have come")]
    public async Task ParametersFirst()
    {
        var end = new RecordEnd(isServer: false);
        end.Append(new byte[2_000]);
        var first = Convert.ToHexStringLower(end.Write(0) ?? []);
        end.Core.OnWritten();
        var before = end.Write(0);
        end.Core.OnBytes(Record(Parameters), 0);
        var after = Convert.ToHexStringLower(end.Write(0) ?? []);

        await Assert.That(first[4..]).StartsWith("ff5153300d0a0d0a");
        await Assert.That(first[4..]).Contains("0504" + "80040000");
        await Assert.That(before).IsNull();
        await Assert.That(after[4..]).StartsWith("0e000043e8" + "47d0");
    }

    [Test]
    [DisplayName("T2: at most 128 KiB is out without proof, and only the newest ping is answered")]
    public async Task Proof()
    {
        var end = Told(
            isServer: true,
            Parameters.Replace("05 02 43e8", "05 04 80200000").Replace(" 08 ", " 0a ")
        );
        end.Append(new byte[60_000]);
        end.Append(new byte[60_000]);
        end.Append(new byte[60_000]);
        var sent = 0;
        for (; end.Write(0) is { } record; end.Core.OnWritten())
            sent += record.Length;
        var asked = Told(isServer: true, Parameters, Ask + "01", Ask + "02" + Ask + "07");
        var answer = Convert.ToHexStringLower(asked.Write(0) ?? []);

        await Assert.That(sent).IsBetween(128 * 1_024, (128 * 1_024) + 500);
        await Assert.That(answer).Contains(Answer + "07");
        await Assert.That(answer).DoesNotContain(Answer + "02");
    }

    [Test]
    [DisplayName(
        "T2: in a long silence pings come ever more seldom, though never over 30 s apart, and the answer to the newest proves all that was sent before"
    )]
    public async Task PingsInSilence()
    {
        var end = Told(new RecordEnd(isServer: true, silenceLimit: 4 * 3_600 * Second), Parameters);
        end.Append(new byte[10]);
        var pinged = new List<long>();
        var now = 0L;
        for (; now < 4 * 3_600 * Second; now = end.Core.Deadline(now))
        {
            end.Core.OnDeadline(now);
            for (; end.Write(now) is not null; end.Core.OnWritten())
                pinged.Add(now);
        }
        var longest = pinged.Zip(pinged.Skip(1), (one, next) => next - one).Max();
        var newest = new byte[Varint.MaxSize];
        var size = Varint.Write(newest, pinged.Count - 1);
        end.Core.OnBytes(Record(Answer + Convert.ToHexString(newest.AsSpan(0, size))), now);

        await Assert.That(longest).IsEqualTo(30 * Second);
        await Assert.That(pinged.Count).IsLessThan(1_000);
        await Assert.That(end.Unproven).IsEqualTo(0);
    }

    [Test]
    [DisplayName(
        "M6: a held peer that answers its pings one by one gives no round trip until it answers one sent since"
    )]
    public async Task HeldAnswers()
    {
        var end = Told(isServer: true, Parameters);
        end.Write(0);
        end.Core.OnWritten();
        end.Core.OnBytes(Record(Answer + "00"), 40 * Ms);
        var pings = 1;
        for (var now = Second; now < 11 * Second; now = end.Core.Deadline(now))
        {
            end.Core.OnDeadline(now);
            for (; end.Write(now) is not null; end.Core.OnWritten())
                pings++;
        }
        end.Core.OnBytes(Record(Answer + "01"), 11 * Second);
        end.Core.OnBytes(Record($"{Answer}{pings - 1:x2}"), (11 * Second) + Ms);
        var after = end.Core.RoundTrip.Latest;
        end.Write(12 * Second);
        end.Core.OnBytes(Record($"{Answer}{pings:x2}"), (12 * Second) + (60 * Ms));

        await Assert.That(after).IsEqualTo(40 * Ms);
        await Assert.That(end.Core.RoundTrip.Latest).IsEqualTo(60 * Ms);
    }

    [Test]
    [DisplayName("G: a healthy link is never silent or behind, idle or talking, at $roundTrip ms")]
    [Arguments(10, 0)]
    [Arguments(300, 0)]
    [Arguments(10, 50)]
    [Arguments(300, 50)]
    public async Task Healthy(int roundTrip, int every)
    {
        var delay = roundTrip / 2 * Ms;
        var (world, client, server) = Linked(
            1,
            new Pipe { Delay = delay },
            new Pipe { Delay = delay }
        );
        if (every > 0)
            Talk(world, 1, every * Ms, 1_500);
        world.Clock.RunUntil(120 * Second);

        await Assert.That(server.Events.Select(one => one.Kind)).IsEquivalentTo([ReceivedKind.Up]);
        await Assert.That(client.Events.Select(one => one.Kind)).IsEquivalentTo([ReceivedKind.Up]);
    }

    [Test]
    [DisplayName(
        "T5: a session its peer has closed waits for the application to receive, however long that takes, and then is down"
    )]
    public async Task WaitsForTheLoop()
    {
        var end = new RecordEnd(isServer: false, slots: 2);
        end.Core.OnBytes(Record(Parameters), 0);
        end.Core.OnBytes(Record("0e 00 00 08 01aa01aa01aa01aa"), 0);
        end.Core.OnBytes(Record("1d 07 00"), 0);
        var late = 11 * Second;
        end.Core.Deliver(late);
        var next = end.Core.Deadline(late);
        end.Receive(late);

        await Assert.That(next).IsGreaterThan(late);
        await Assert.That(end.Received.Count).IsEqualTo(4);
        await Assert.That(end.Has(ReceivedKind.Down)).IsTrue();
    }

    [Test]
    [DisplayName(
        "T2: a player at 40 KB/s behind a relay that buffers a megabyte is behind within 2 s and never silent, and one the link keeps up with has room, near or far"
    )]
    public async Task SlowReader()
    {
        var (world, _, server) = Linked(
            1,
            down: new Pipe { BytesPerSecond = 40_000, Buffer = 1 << 20 }
        );
        Talk(world, 1, 50 * Ms, 6_000);
        world.Clock.RunUntil(Second);
        var soon = server.Link.Room;
        world.Clock.RunUntil(10 * Second);
        var room = server.Link.Room;
        var (healthy, _, quick) = Linked(2);
        Talk(healthy, 1, 50 * Ms, 6_000);
        healthy.Clock.RunUntil(10 * Second);
        var (far, _, distant) = Linked(3, new() { Delay = 100 * Ms }, new() { Delay = 100 * Ms });
        Talk(far, 1, 50 * Ms, 20_000);
        far.Clock.RunUntil(10 * Second);

        await Assert.That((soon, room)).IsEqualTo((0, 0));
        await Assert.That(quick.Link.Room).IsEqualTo(int.MaxValue);
        await Assert.That(distant.Link.Room).IsGreaterThan(0);
        await Assert.That(server.Events[1].Kind).IsEqualTo(ReceivedKind.Behind);
        await Assert.That(server.Events[1].At).IsLessThan(2 * Second);
        await Assert.That(server.Has(ReceivedKind.Silent)).IsFalse();
    }

    [Test]
    [DisplayName(
        "T3, M5: a link of $roundTrip ms that stands still is silent after $silentAfter s, and Down after 16 s at the server and 21 s at the client"
    )]
    [Arguments(50, 3)]
    [Arguments(1_000, 5)]
    public async Task StandsStill(int roundTrip, int silentAfter)
    {
        var delay = roundTrip / 2 * Ms;
        var (up, down) = (new Pipe { Delay = delay }, new Pipe { Delay = delay });
        var (world, client, server) = Linked(1, up, down);
        Talk(world, 1, 50 * Ms, 1_500);
        world.Clock.RunUntil(5 * Second);
        up.StuckFrom = down.StuckFrom = 5 * Second;
        world.Clock.RunUntil(40 * Second);
        long After(RecordEnd end, ReceivedKind kind) =>
            (end.Events.Find(one => one.Kind == kind).At - (5 * Second) - delay) / Ms;

        await Assert
            .That(After(server, ReceivedKind.Silent))
            .IsBetween((silentAfter * 1_000) - 1_000, (silentAfter * 1_000) + 100);
        await Assert.That(After(server, ReceivedKind.Down)).IsBetween(15_000, 16_100);
        await Assert.That(After(client, ReceivedKind.Down)).IsBetween(20_000, 21_100);
        await Assert.That(server.DownWhy.Cause).IsEqualTo(DownCause.Timeout);
    }

    [Test]
    [DisplayName(
        "T3: a link that goes on after standing still is neither silent nor behind any more"
    )]
    public async Task GoesOn()
    {
        var (up, down) = (new Pipe(), new Pipe());
        var (world, _, server) = Linked(1, up, down);
        Talk(world, 1, 50 * Ms, 1_500);
        world.Clock.RunUntil(5 * Second);
        up.Delay = down.Delay = 5 * Second;
        world.Clock.RunUntil(9 * Second);
        var (wasSilent, wasBehind) = (
            server.Has(ReceivedKind.Silent),
            server.Has(ReceivedKind.Behind)
        );
        up.Delay = down.Delay = 25 * Ms;
        world.Clock.RunUntil(20 * Second);
        var last = server.Events.TakeLast(2).Select(one => one.Kind);

        await Assert.That(wasSilent && wasBehind).IsTrue();
        await Assert.That(last).IsEquivalentTo([ReceivedKind.Heard, ReceivedKind.CaughtUp]);
    }

    [Test]
    [DisplayName("C1, T5: a drain delivers everything and then its reason, and both links end")]
    public async Task Drains()
    {
        var (world, client, server) = Linked(1, slots: 2);
        world.Clock.RunUntil(Second);
        for (var i = 0; i < 40; i++)
            server.Append(new byte[10_000]);
        server.Close(CloseWord.Drain(7));
        world.Serve(1);
        world.Clock.RunUntil(5 * Second);

        await Assert.That(client.Received.Count).IsEqualTo(40);
        await Assert.That(client.DownWhy).IsEqualTo(CloseWord.Abort(7, DownCause.PeerReason));
        await Assert.That(server.DownWhy).IsEqualTo(CloseWord.Drain(7));
        // Whoever hears Down may let go of the link, and with it of what it still carries.
        await Assert.That(server.Events[^1].At).IsGreaterThan(client.Events[^1].At);
        await Assert.That(server.Core.IsFinished(world.Clock.Now)).IsTrue();
        await Assert.That(client.Core.IsFinished(world.Clock.Now)).IsTrue();
    }

    [Test]
    [DisplayName(
        "C1, E: a drain ends in Down after ten seconds, though the peer never ends its side of the link"
    )]
    public async Task DrainsToNobody()
    {
        var end = Told(isServer: true, Parameters);
        end.Append([1]);
        end.Close(CloseWord.Drain(7));
        while (end.Write(0) is not null)
            end.Core.OnWritten();
        end.Receive((10 * Second) - 1);
        var isEarly = end.Has(ReceivedKind.Down);
        var next = end.Core.Deadline((10 * Second) - 1);
        end.Receive(10 * Second);

        await Assert.That(isEarly).IsFalse();
        await Assert.That(next).IsEqualTo(10 * Second);
        await Assert.That(end.DownWhy).IsEqualTo(CloseWord.Drain(7));
    }

    [Test]
    [DisplayName(
        "C1: a drain that its link does not take becomes an abort after ten seconds, though nothing comes to wake it"
    )]
    public async Task DrainsIntoAStuckLink()
    {
        var end = Told(isServer: true, Parameters);
        end.Append(new byte[2_000]);
        end.Close(CloseWord.Drain(7));
        end.Write(0);
        var now = 0L;
        while (!end.Core.IsEnding)
        {
            now = end.Core.Deadline(now);
            end.Core.OnDeadline(now);
        }

        await Assert.That(now).IsEqualTo(10 * Second);
        await Assert.That(end.Core.EndedWith).IsEqualTo(CloseWord.Abort(7));
    }

    [Test]
    [DisplayName("A message says when it came, however long it waited for the loop to have room")]
    public async Task ArrivalTimes()
    {
        var end = new RecordEnd(isServer: true, slots: 1);
        end.Core.OnBytes(Record(Parameters + "0a0004 0161 0162"), Second);
        end.Core.OnBytes(Record("0e000402 0163"), 2 * Second);
        for (var now = 5 * Second; now < 9 * Second; now += Second)
            end.Receive(now);

        await Assert
            .That(end.ArrivedAt)
            .IsEquivalentTo(
                [Second, Second, 2 * Second],
                TUnit.Assertions.Enums.CollectionOrdering.Matching
            );
    }

    [Test]
    [DisplayName(
        "T4: a failed write waits for what the peer still says, and an end without a reason is Lost"
    )]
    public async Task Endings()
    {
        var told = Told(isServer: true, Parameters);
        told.Core.OnWriteFailed();
        var isEnding = told.Core.IsEnding;
        told.Core.OnBytes(Record("1d 07 00"), Second);
        told.Receive(Second);
        var lost = Told(isServer: true, Parameters, "0a00020161");
        lost.Core.OnPeerEnded(Second);
        lost.Receive(Second);

        await Assert.That(isEnding).IsFalse();
        await Assert.That(told.DownWhy).IsEqualTo(CloseWord.Abort(7, DownCause.PeerReason));
        await Assert.That(lost.Received.Count).IsEqualTo(1);
        await Assert.That(lost.DownWhy.Cause).IsEqualTo(DownCause.Lost);
    }

    [Test]
    [DisplayName("E: a message past the limit with a close right behind it still ends in Down")]
    public async Task TooLargeBeforeAClose()
    {
        var end = Told(isServer: true, Parameters, "0a000480020000 1d0700");

        await Assert.That(end.Has(ReceivedKind.Down)).IsTrue();
    }

    [Test]
    [DisplayName(
        "T5: a closer whose peer never ends stops waiting after 10 quiet seconds, or 30 in all"
    )]
    public async Task Lingers()
    {
        var quiet = Told(isServer: true, Parameters);
        quiet.Close(CloseWord.Abort(1));
        quiet.Write(0);
        var talking = Told(isServer: true, Parameters);
        talking.Close(CloseWord.Abort(1));
        talking.Write(0);
        for (var now = 0L; now < 29 * Second; now += Second)
            talking.Core.OnBytes([1, 0], now);
        var stalled = Told(isServer: true, Parameters);
        stalled.Close(CloseWord.Abort(1));
        stalled.Core.Look(8 * Second);

        await Assert.That(stalled.Core.IsFinished((18 * Second) - 1)).IsFalse();
        await Assert.That(stalled.Core.IsFinished(18 * Second)).IsTrue();
        await Assert.That(quiet.Core.IsFinished((10 * Second) - 1)).IsFalse();
        await Assert.That(quiet.Core.IsFinished(10 * Second)).IsTrue();
        await Assert.That(talking.Core.IsFinished(29 * Second)).IsFalse();
        await Assert.That(talking.Core.IsFinished(30 * Second)).IsTrue();
    }
}
