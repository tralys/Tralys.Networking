using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using Tralys.Networking.Boundary;
using Tralys.Networking.Testing;

namespace Tralys.Networking.Tests.Boundary;

[NotInParallel]
public class StressTests
{
    const int Workers = 2;
    const int Header = 8;
    const uint LoopDrain = 1;

    static readonly TimeSpan duration = TimeSpan.FromSeconds(
        int.TryParse(Environment.GetEnvironmentVariable("TRALYS_STRESS_SECONDS"), out var seconds)
            ? seconds
            : 2
    );
    static readonly TimeSpan patience = TimeSpan.FromSeconds(30);

    static byte Pattern(int link, long position) =>
        (byte)((link * 31) + (position * 7) + (position >> 6));

    [Test]
    [DisplayName(
        "Stress: connections come and go, every other time under a budget that is always short, and every byte, message and Down is accounted for"
    )]
    public async Task Churn()
    {
        var failures = new ConcurrentQueue<string>();
        var (downs, evicted) = (0, 0);
        var started = Stopwatch.GetTimestamp();
        var seed = Seeds.Range(1, usuallyFrom: 1)[0];
        for (; Stopwatch.GetElapsedTime(started) < duration; seed++)
        {
            var session = new Session(seed, failures).Run();
            downs += session.Downs;
            evicted += session.Evicted;
            if (!failures.IsEmpty)
                break;
        }

        await Assert.That(failures).IsEmpty();
        await Assert.That(downs).IsGreaterThan(0);
        await Assert.That(evicted).IsGreaterThan(0);
    }

    [Test]
    [DisplayName(
        "Stress: timeouts by the thousand through rings of one slot, taken while more are marked, give exactly one Down each"
    )]
    public async Task ManyTimeouts()
    {
        const int each = 100_000;
        const int together = 10;
        const int mostAhead = 10_000;
        var loop = new LoopSide<Hardware>(Workers, 1, 32, new PoisoningPool<Hardware>());
        var taken = new int[Workers];
        var hasGivenUp = false;
        var threads = new Thread[Workers];
        for (var i = 0; i < Workers; i++)
        {
            var lane = loop.Lanes[i];
            threads[i] = Start(() =>
            {
                var links = new WorkerLink<Hardware>[together];
                for (var number = 0; number < each; number += together)
                {
                    // However busy the machine, most are then marked while the loop takes others.
                    while (number - Volatile.Read(ref taken[lane.Number]) >= mostAhead)
                    {
                        if (Volatile.Read(ref hasGivenUp))
                            return;
                        Thread.Yield();
                    }
                    for (var at = 0; at < together; at++)
                    {
                        links[at] = new(
                            new Link<Hardware>((lane.Number * each) + number + at, lane)
                        );
                        links[at].MarkUp();
                    }
                    foreach (var link in links)
                        link.MarkDown(CloseWord.Abort(0, DownCause.Timeout));
                }
                lane.EndPass();
            });
        }
        var events = new int[Workers * each];
        var (downs, isOrdered) = (0, true);
        var started = Stopwatch.GetTimestamp();
        // Never parked: it would be woken only once everything is marked.
        while (downs < events.Length && Stopwatch.GetElapsedTime(started) < patience)
        while (loop.TryReceive(out var arrival))
        {
            var isDown = arrival.Kind == ReceivedKind.Down;
            var number = arrival.Link?.Number ?? 0;
            isOrdered &= events[number]++ == (isDown ? 1 : 0);
            if (!isDown)
                continue;
            downs++;
            Volatile.Write(ref taken[number / each], taken[number / each] + 1);
        }
        Volatile.Write(ref hasGivenUp, true);
        foreach (var thread in threads)
            thread.Join();
        var isQuiet = !loop.TryReceive(out _);

        await Assert.That(downs).IsEqualTo(events.Length);
        await Assert.That(isOrdered && isQuiet).IsTrue();
    }

    [Test]
    [DisplayName(
        "Stress: with every wait unbounded, the loop and its workers never stall while this runs"
    )]
    public async Task NoLostWakeUp()
    {
        const int answers = 2;
        var loop = new LoopSide<Hardware>(Workers, 1, 32, new PoisoningPool<Hardware>());
        var links = new Link<Hardware>[Workers];
        var rounds = 0L;
        for (var i = 0; i < Workers; i++)
        {
            links[i] = new Link<Hardware>(i, loop.Lanes[i]);
            links[i].IsUp = true;
            loop.Open(links[i]);
            var link = links[i];
            Start(() => Echo(new WorkerLink<Hardware>(link), answers));
        }
        var stop = false;
        var loopThread = Start(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                foreach (var link in links)
                    loop.Append(link, [], [1, 2, 3]);
                loop.Flush();
                for (var waiting = Workers * answers; waiting > 0; )
                {
                    while (loop.TryReceive(out var arrival))
                        waiting -= arrival.Kind == ReceivedKind.Message ? 1 : 0;
                    if (waiting > 0)
                        loop.Bell.Park(-1);
                }
                Interlocked.Increment(ref rounds);
            }
            foreach (var link in links)
                loop.Close(link, CloseWord.Abort(0));
        });
        await Task.Delay(duration);
        Volatile.Write(ref stop, true);
        var hasEnded = loopThread.Join(patience);

        await Assert.That(hasEnded).IsTrue().Because($"a wake-up was lost after {rounds} rounds");
        await Assert.That(rounds).IsGreaterThan(0);
    }

    [Test]
    [DisplayName("A park of a millisecond takes no longer than a sleep though every core is busy")]
    public async Task ParksBriefly()
    {
        var bell = new Doorbell<Hardware>("bell", 0);
        var isOver = false;
        var busy = Enumerable
            .Range(0, 2 * Environment.ProcessorCount)
            .Select(_ =>
                Start(() =>
                {
                    while (!Volatile.Read(ref isOver))
                        Thread.SpinWait(1_000);
                })
            )
            .ToList();
        var parked = new List<double>();
        var slept = new List<double>();
        for (var i = 0; i < 15; i++)
        {
            parked.Add(Took(() => bell.Park(1)));
            slept.Add(Took(() => Thread.Sleep(1)));
        }
        Volatile.Write(ref isOver, true);
        busy.ForEach(one => one.Join());

        await Assert.That(parked.Order().ElementAt(7)).IsLessThan(slept.Order().ElementAt(7) + 50);

        static double Took(Action wait)
        {
            var began = Stopwatch.GetTimestamp();
            wait();
            return Stopwatch.GetElapsedTime(began).TotalMilliseconds;
        }
    }

    static Thread Start(ThreadStart body)
    {
        var thread = new Thread(body) { IsBackground = true };
        thread.Start();
        return thread;
    }

    static void Echo(WorkerLink<Hardware> link, int answers)
    {
        var lane = link.Link.Lane;
        var sent = 0L;
        var owed = 0;
        while (true)
        {
            lane.BeginPass();
            link.Look();
            if (link.Close.IsSet)
                return;
            var hasMoved = link.Published > sent;
            if (hasMoved)
            {
                sent = link.Published;
                link.MarkSent(sent);
                link.Release(sent);
                owed += answers;
            }
            for (; owed > 0 && lane.TryReserve(1); owed--)
            {
                lane.Fill(0, [1]);
                lane.Push(link.Link, 0);
                hasMoved = true;
            }
            lane.EndPass();
            if (!hasMoved)
                lane.Bell.Park(-1);
        }
    }

    sealed class Session(ulong seed, ConcurrentQueue<string> failures)
    {
        const int MostLinks = 40;

        const int AmpleBudget = 150;
        const int ShortBudget = MostLinks;
        const int LargestAppend = 6_000;

        readonly PoisoningPool<Hardware> pool = new();
        readonly ConcurrentQueue<Link<Hardware>> toClose = new();
        readonly Dictionary<int, int> nextMessage = [];
        readonly ConcurrentDictionary<int, int> pushed = [];
        readonly List<Link<Hardware>> live = [];
        int accepted;
        int downs;
        bool isOver;

        public (int Downs, int Evicted) Run()
        {
            // A short one cuts nearly every goodbye off, and those are to be checked as well.
            var budget = seed % 2 == 0 ? AmpleBudget : ShortBudget;
            var loop = new LoopSide<Hardware>(Workers, 8, 1 << 10, pool, budget);
            var threads = new List<Thread>();
            for (var i = 0; i < Workers; i++)
            {
                var lane = loop.Lanes[i];
                threads.Add(
                    Start(() =>
                        Guard(() => Work(lane, new SimRandom((seed * 10) + (ulong)lane.Number)))
                    )
                );
            }
            threads.Add(Start(() => Guard(CloseSome)));
            // Not here: one that never ends would hang every test instead of failing with its seed.
            var hasEnded = Start(() => Guard(() => Loop(loop, new SimRandom(seed))))
                .Join(2 * patience);
            Require(hasEnded, "the loop never ended");
            Volatile.Write(ref isOver, true);
            foreach (var lane in loop.Lanes)
                lane.Dispose();
            foreach (var thread in threads)
                Require(thread.Join(patience), "a thread never stopped");
            Require(downs == accepted, $"{accepted} accepted, {downs} Downs");
            Require(pool.Rented == 0, $"{pool.Rented} blocks still rented");
            Require(loop.BlocksCounted == 0, $"{loop.BlocksCounted} blocks still counted");
            return (downs, loop.Evicted);
        }

        void Require(bool holds, string otherwise)
        {
            if (!holds)
                failures.Enqueue($"seed {seed}: {otherwise}");
        }

        void Guard(Action body)
        {
            try
            {
                body();
            }
            catch (Exception thrown)
            {
                failures.Enqueue($"seed {seed}: {thrown}");
            }
        }

        void CloseSome()
        {
            var isAbort = false;
            while (!Volatile.Read(ref isOver))
            {
                if (toClose.TryDequeue(out var link))
                    link.RequestClose(
                        (isAbort = !isAbort) ? CloseWord.Abort(2) : CloseWord.Drain(3)
                    );
                else
                    Thread.Yield();
            }
        }

        void Loop(LoopSide<Hardware> loop, SimRandom rng)
        {
            var bytes = new byte[LargestAppend];
            var started = Stopwatch.GetTimestamp();
            while (
                Stopwatch.GetElapsedTime(started) < TimeSpan.FromMilliseconds(200)
                && failures.IsEmpty
            )
            {
                Receive(loop);
                for (var i = 0; i < 40 && live.Count > 0; i++)
                {
                    var link = live[rng.Below(live.Count)];
                    var length = rng.Between(1, rng.Chance(5) ? LargestAppend : 100);
                    for (var at = 0; at < length; at++)
                        bytes[at] = Pattern(link.Number, link.Appended + at);
                    var evicted = loop.Fits(link, length) ? loop.Evicted : -1;
                    loop.Append(link, [], bytes.AsSpan(0, length));
                    Require(
                        evicted < 0 || evicted == loop.Evicted,
                        "an append that was to fit closed somebody"
                    );
                    if (rng.Below(300) == 0)
                    {
                        loop.Close(
                            link,
                            rng.Chance(70) ? CloseWord.Drain(LoopDrain) : CloseWord.Abort(4)
                        );
                        Require(
                            !loop.Append(link, [], [1]),
                            "an append after the loop's own close"
                        );
                    }
                    if (rng.Below(300) == 0)
                        toClose.Enqueue(link);
                    if (rng.Chance(3))
                        loop.Ring(loop.Flush(link) | loop.Flush(live[0]));
                }
                if (rng.Chance(70))
                    loop.Flush();
            }
            loop.BeginDrain(5);
            started = Stopwatch.GetTimestamp();
            while (!loop.IsDrained && failures.IsEmpty)
            {
                Receive(loop);
                loop.Bell.Park(100);
                Require(Stopwatch.GetElapsedTime(started) < patience, "the drain never ended");
            }
            Receive(loop);
        }

        void Receive(LoopSide<Hardware> loop)
        {
            while (loop.TryReceive(out var arrival))
            {
                if (arrival.Link is not { } link)
                    continue;
                switch (arrival.Kind)
                {
                    case ReceivedKind.Up:
                        Require(nextMessage.TryAdd(link.Number, 0), "a second Up");
                        live.Add(link);
                        link.Cap = 60_000;
                        break;
                    case ReceivedKind.Down:
                        Require(live.Remove(link), "Down without Up, or twice");
                        nextMessage.Remove(link.Number, out var received);
                        Require(
                            received == pushed.GetValueOrDefault(link.Number),
                            $"connection {link.Number} went down {pushed.GetValueOrDefault(link.Number) - received} messages early"
                        );
                        downs++;
                        var sent = Hardware.Read(ref link.FromWorker.Sent);
                        Require(
                            arrival.Why != CloseWord.Drain(LoopDrain) || sent == link.Appended,
                            "the loop's own drain left bytes unsent"
                        );
                        break;
                    case ReceivedKind.Message:
                        var bytes = new byte[arrival.Length];
                        arrival.Read(bytes);
                        var isWhole =
                            nextMessage.TryGetValue(link.Number, out var next)
                            && BinaryPrimitives.ReadInt32LittleEndian(bytes) == link.Number
                            && BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)) == next;
                        nextMessage[link.Number] = next + 1;
                        for (var at = Header; at < bytes.Length; at++)
                            isWhole &= bytes[at] == Pattern(link.Number, at);
                        Require(
                            isWhole,
                            "a message was lost, repeated, overwritten or out of order"
                        );
                        break;
                }
            }
        }

        void Work(Lane<Hardware> lane, SimRandom rng)
        {
            var own = new List<Peer>();
            while (lane.TryEnter())
            {
                lane.BeginPass();
                var drain = lane.DrainRequest;
                if (!drain.IsSet && own.Count < MostLinks)
                {
                    var number = Interlocked.Increment(ref accepted);
                    var peer = new Peer(new WorkerLink<Hardware>(new Link<Hardware>(number, lane)));
                    own.Add(peer);
                    peer.Link.MarkUp();
                }
                foreach (var peer in own)
                {
                    try
                    {
                        if (drain.IsSet)
                            peer.Link.Link.RequestClose(drain);
                        Serve(peer, lane, rng);
                    }
                    catch (OperationCanceledException)
                    {
                        peer.Link.MarkDown(CloseWord.Abort(0, DownCause.Fault));
                    }
                }
                own.RemoveAll(peer => peer.Link.IsDown);
                if (drain.IsSet && own.Count == 0)
                    lane.MarkDrained();
                lane.EndPass();
                if (rng.Chance(10) || own.Count == 0)
                    lane.Bell.Park(1);
                if (lane.Leave())
                    return;
            }
        }

        void Serve(Peer peer, Lane<Hardware> lane, SimRandom rng)
        {
            var link = peer.Link;
            var number = link.Link.Number;
            link.Look();
            if (link.Close.IsAbort)
            {
                link.MarkDown(link.Close);
                return;
            }
            if (rng.Below(20_000) == 0)
                throw new OperationCanceledException();
            var length = (int)Math.Min(link.Published - peer.Sent, rng.Between(1, 9_000));
            Check(peer.Sent, length);
            peer.Sent += length;
            link.MarkSent(peer.Sent);
            if (peer.Acknowledged < peer.Sent && rng.Chance(60))
            {
                Check(peer.Acknowledged, (int)Math.Min(peer.Sent - peer.Acknowledged, 100));
                peer.Acknowledged += 1 + rng.Below((int)(peer.Sent - peer.Acknowledged));
                link.Release(peer.Acknowledged);
            }
            if (rng.Chance(5))
                link.SetBehind(peer.IsBehind = !peer.IsBehind);
            if (rng.Chance(25) && link.End is null)
            {
                var message = new byte[rng.Between(Header, 400)];
                BinaryPrimitives.WriteInt32LittleEndian(message, number);
                BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(4), peer.Messages);
                for (var at = Header; at < message.Length; at++)
                    message[at] = Pattern(number, at);
                if (lane.TryReserve(message.Length))
                {
                    lane.Fill(0, message.AsSpan(0, Header));
                    lane.Fill(Header, message.AsSpan(Header));
                    lane.Push(link.Link, 0);
                    pushed[number] = ++peer.Messages;
                }
            }
            if (link.End == peer.Acknowledged)
                link.MarkDown(link.Close);

            void Check(long from, int count)
            {
                var bytes = new byte[count];
                link.CopyTo(from, bytes);
                for (var at = 0; at < count; at++)
                    if (bytes[at] != Pattern(number, from + at))
                    {
                        Require(false, $"byte {from + at} of connection {number} is wrong");
                        return;
                    }
            }
        }

        sealed class Peer(WorkerLink<Hardware> link)
        {
            public WorkerLink<Hardware> Link { get; } = link;
            public long Sent { get; set; }
            public long Acknowledged { get; set; }
            public int Messages { get; set; }
            public bool IsBehind { get; set; }
        }
    }
}
