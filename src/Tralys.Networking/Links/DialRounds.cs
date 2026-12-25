using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;

namespace Tralys.Networking.Links;

internal sealed record Reached(Socket Socket, NetAddress Server, NetAddress? OtherFamily);

internal delegate Task<Reached> Reach(NetEndpoint host, CancellationToken stop);

// A SocketException or IOException says that the server hung up, anything else that this is not the server.
internal delegate Task<Dialled> OpenLink(Reach reach, CancellationToken stop);

internal sealed class DialRounds
{
    static readonly TimeSpan longestPause = TimeSpan.FromSeconds(2);
    static readonly TimeSpan between = TimeSpan.FromMilliseconds(250);

    // The system leaves 8 s between two tries of its own, and never asks again where it was refused.
    static readonly TimeSpan askAgainAfter = TimeSpan.FromSeconds(2);

    static readonly TimeSpan speaksUpAfter = NetTiming.Login / 2;

    public static TimeSpan SilentAfter { get; } = TimeSpan.FromSeconds(4);

    // Enough for a connect whose first packet is lost.
    public static TimeSpan FirstPatience { get; } = TimeSpan.FromSeconds(3);

    readonly string server;
    readonly NetClientOptions options;
    readonly OpenLink open;
    readonly long began;
    readonly ConcurrentDictionary<IPAddress, Standing> standings = [];
    readonly ConcurrentDictionary<string, List<IPAddress>> found = [];
    readonly TaskCompletionSource<Dialled> late = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    TimeSpan pause = TimeSpan.FromMilliseconds(200);
    TimeSpan patience = FirstPatience;
    TimeSpan waited;

    ExceptionDispatchInfo? verdict;
    Exception? failure;

    enum Standing
    {
        Fresh,
        Silent,
        WaitsForNextRound,
        HungUp,
        Stranger,
    }

    DialRounds(string server, NetClientOptions options, OpenLink open)
    {
        (this.server, this.options, this.open) = (server, options, open);
        began = options.Time.GetTimestamp();
    }

    public static async Task<Dialled> Run(
        string server,
        NetClientOptions options,
        OpenLink open,
        CancellationToken stop
    )
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var rounds = new DialRounds(server, options, open);
        var asking = rounds.AskOn(over.Token);
        await Task.WhenAny(asking, rounds.late.Task).ConfigureAwait(false);
        // CancelAsync would go on on another thread, and a simulated network has only one.
        over.Cancel();
        if (rounds.late.TrySetCanceled(CancellationToken.None))
            return await asking.ConfigureAwait(false);
        _ = DisposeLate(asking);
        return await rounds.late.Task.ConfigureAwait(false);
    }

    async Task<Dialled> AskOn(CancellationToken stop)
    {
        while (true)
        {
            verdict = null;
            waited = default;
            found.Clear();
            foreach (var (address, standing) in standings)
                if (standing != Standing.Silent)
                    standings.TryRemove(address, out _);
            if (await AskAll(stop).ConfigureAwait(false) is { } dialled)
                return dialled;
            if (!stop.IsCancellationRequested)
                options.Failing?.Invoke(HasAny(Standing.Silent) ? null : failure);
            if (!HasAny(Standing.Silent) && options.Time.GetElapsedTime(began) >= speaksUpAfter)
                verdict?.Throw();
            await Task.Delay(options.Entropy.Spread(pause), options.Time, stop)
                .ConfigureAwait(false);
            pause = TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, longestPause.Ticks));
        }
    }

    async Task<Dialled?> AskAll(CancellationToken stop)
    {
        while (true)
        {
            var attempt = new Attempt(this);
            var opening = open(attempt.Reach, stop);
            await Task.WhenAny(opening, attempt.Taken).ConfigureAwait(false);
            if (!attempt.Taken.IsCompletedSuccessfully)
                try
                {
                    return await opening.ConfigureAwait(false);
                }
                catch (Exception failed) when (failed is SocketException or IOException)
                {
                    OnFailed(server, failed);
                    return null;
                }
            var (address, all) = await attempt.Taken.ConfigureAwait(false);
            if (all.Count == 1 || await Answers(address, opening, stop).ConfigureAwait(false))
                try
                {
                    return await opening.ConfigureAwait(false);
                }
                catch (Exception failed)
                {
                    var isStranger = failed is not (SocketException or IOException);
                    Judge(address, isStranger ? failed : null);
                    if (isStranger && (all.TrueForAll(IsStranger) || stop.IsCancellationRequested))
                        throw;
                    OnFailed(address, failed);
                }
            if (!all.Exists(IsFresh))
                return null;
        }
    }

    void OnFailed(object who, Exception failed)
    {
        failure = failed;
        options.Log?.Invoke($"{who}: {Reason.Of(failed)}");
    }

    // While one that hung up may be the server, nobody else's word ends the dial.
    void Judge(IPAddress address, Exception? stranger)
    {
        standings[address] = stranger is null ? Standing.HungUp : Standing.Stranger;
        verdict =
            stranger is null || HasAny(Standing.HungUp)
                ? null
                : ExceptionDispatchInfo.Capture(stranger);
    }

    async Task<bool> Answers(IPAddress address, Task<Dialled> opening, CancellationToken stop)
    {
        await ((Task)opening)
            .WaitAsync(SilentAfter, options.Time, stop)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (opening.IsCompleted)
            return true;
        options.Log?.Invoke($"{address}: took the connection and says nothing");
        standings[address] = Standing.Silent;
        _ = AwaitSilent(address, opening);
        return false;
    }

    async Task AwaitSilent(IPAddress address, Task<Dialled> opening)
    {
        try
        {
            var dialled = await opening.ConfigureAwait(false);
            if (!late.TrySetResult(dialled))
                dialled.Transport.Dispose();
        }
        catch (Exception)
        {
            standings[address] = Standing.WaitsForNextRound;
        }
    }

    bool HasAny(Standing standing) => standings.Values.Contains(standing);

    bool IsFresh(IPAddress address) => Has(address, Standing.Fresh);

    bool IsStranger(IPAddress address) => Has(address, Standing.Stranger);

    bool HasHungUp(IPAddress address) => Has(address, Standing.HungUp);

    bool Has(IPAddress address, Standing standing) =>
        standings.GetValueOrDefault(address) == standing;

    async Task<List<IPAddress>> Find(string host, CancellationToken stop)
    {
        if (found.TryGetValue(host, out var known))
            return known;
        var addresses = await options.Lookup(host, stop).ConfigureAwait(false);
        var v6 = addresses.Where(one => one.AddressFamily == AddressFamily.InterNetworkV6);
        var v4 = addresses.Where(one => one.AddressFamily == AddressFamily.InterNetwork).ToList();
        var ordered = new List<IPAddress>();
        foreach (var address in v6)
        {
            ordered.Add(address);
            if (v4.Count == 0)
                continue;
            ordered.Add(v4[0]);
            v4.RemoveAt(0);
        }
        ordered.AddRange(v4);
        found[host] = ordered;
        return ordered;
    }

    List<IPAddress> Routed(List<IPAddress> addresses, int port)
    {
        var routed = addresses.FindAll(one =>
            options.Network.SourceTo(NetAddress.From(new IPEndPoint(one, port))) is not null
        );
        return routed.Count > 0 ? routed : addresses;
    }

    async Task<(Socket Socket, IPAddress Address)> ConnectFirst(
        List<IPAddress> fresh,
        List<IPAddress> hungUp,
        int port,
        bool isPatient,
        CancellationToken stop
    )
    {
        List<IPAddress> addresses = [.. hungUp, .. fresh];
        var time = options.Time;
        var askedAt = time.GetTimestamp();
        using var won = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var tries = new Dictionary<Task, int>();
        // Those that hung up have only just been asked, and wait for the second turn.
        var refused = Enumerable.Range(0, hungUp.Count).ToHashSet();
        var left = patience > waited ? patience - waited : TimeSpan.Zero;
        var tooLong = Task.Delay(isPatient ? Timeout.InfiniteTimeSpan : left, time, won.Token);
        var untilNext = Task.CompletedTask;
        var next = hungUp.Count;
        var isDue = true;
        try
        {
            while (true)
            {
                if (isDue)
                {
                    tries.Add(Connect(addresses[next], port, won.Token), next);
                    next = (next + 1) % addresses.Count;
                    untilNext = Task.Delay(next == 0 ? askAgainAfter : between, time, won.Token);
                }
                var first = await Task.WhenAny([.. tries.Keys, tooLong, untilNext])
                    .ConfigureAwait(false);
                if (!tries.Remove(first, out var asked))
                {
                    stop.ThrowIfCancellationRequested();
                    if (first == tooLong)
                    {
                        patience *= 2;
                        throw new SocketException((int)SocketError.TimedOut);
                    }
                    isDue = true;
                    continue;
                }
                try
                {
                    return await ((Task<(Socket, IPAddress)>)first).ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    refused.Add(asked);
                    if (refused.Count == addresses.Count)
                        throw;
                    isDue = next != 0;
                }
            }
        }
        finally
        {
            if (!isPatient)
                waited += time.GetElapsedTime(askedAt);
            await won.CancelAsync().ConfigureAwait(false);
            foreach (var other in tries.Keys)
                _ = DisposeLate((Task<(Socket, IPAddress)>)other);
        }
    }

    static async Task<(Socket Socket, IPAddress Address)> Connect(
        IPAddress address,
        int port,
        CancellationToken stop
    )
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
        };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), stop).ConfigureAwait(false);
            return (socket, address);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    static async Task DisposeLate(Task<(Socket Socket, IPAddress Address)> late)
    {
        try
        {
            (await late.ConfigureAwait(false)).Socket.Dispose();
        }
        catch (Exception failed) when (failed is SocketException or OperationCanceledException) { }
    }

    static async Task DisposeLate(Task<Dialled> asking)
    {
        try
        {
            (await asking.ConfigureAwait(false)).Transport.Dispose();
        }
        catch (Exception) { }
    }

    sealed class Attempt(DialRounds dial)
    {
        readonly TaskCompletionSource<(IPAddress Address, List<IPAddress> All)> taken = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        (NetEndpoint Host, IPAddress Address, Reached Reached)? last;

        public Task<(IPAddress Address, List<IPAddress> All)> Taken => taken.Task;

        // A carrier asks again when a server hangs up, and that must not go to another address.
        public async Task<Reached> Reach(NetEndpoint host, CancellationToken stop)
        {
            if (last is { } before && before.Host == host)
            {
                var again = await dial.ConnectFirst(
                        [before.Address],
                        [],
                        host.Port,
                        isPatient: true,
                        stop
                    )
                    .ConfigureAwait(false);
                return before.Reached with { Socket = again.Socket };
            }
            var found = await dial.Find(host.Host, stop).ConfigureAwait(false);
            var all = dial.Routed(found, host.Port);
            var fresh = all.FindAll(dial.IsFresh);
            if (fresh.Count == 0)
                throw new IOException("no address is left to ask");
            var (socket, address) = await dial.ConnectFirst(
                    fresh,
                    all.FindAll(dial.HasHungUp),
                    host.Port,
                    isPatient: all.Count == 1,
                    stop
                )
                .ConfigureAwait(false);
            var other = found.Find(one =>
                one.AddressFamily != address.AddressFamily && dial.IsFresh(one)
            );
            var reached = new Reached(
                socket,
                NetAddress.From(new IPEndPoint(address, host.Port)),
                other is null ? null : NetAddress.From(new IPEndPoint(other, host.Port))
            );
            last = (host, address, reached);
            taken.TrySetResult((address, all));
            return reached;
        }
    }
}
