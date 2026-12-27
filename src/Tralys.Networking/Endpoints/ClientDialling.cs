using System.Security.Authentication;
using Tralys.Networking.Boundary;
using Tralys.Networking.Dialling;
using Tralys.Networking.Links;

namespace Tralys.Networking.Endpoints;

// A connection that has no link yet: its server's name is looked up, and TLS set up, on the thread pool.
internal sealed class ClientDialling : IDisposable
{
    readonly CancellationTokenSource stopping;
    readonly TimeProvider time;
    readonly long began;
    readonly Task<Dialled> task;
    readonly NetClientOptions options;
    Exception? lastFailure;

    public ClientDialling(
        Connection connection,
        Hello hello,
        NetEndpoint server,
        NetClientOptions options,
        RunningClock clock,
        Action ready
    )
    {
        (Connection, Hello, Server) = (connection, hello, server);
        (this.options, time) = (options, options.Time);
        Link = new WorkerLink<Hardware>(connection.Link, clock);
        began = time.GetTimestamp();
        stopping = new CancellationTokenSource(NetTiming.Login, options.Time);
        task = options.Network.Dial(
            server,
            options with
            {
                Failing = failed => Volatile.Write(ref lastFailure, failed),
            },
            stopping.Token
        );
        // Not every system lets go of a lookup that is called off, and the caller is not to wait for it.
        stopping.Token.Register(ready);
        // Rung once it is over for all to see, not a moment before.
        _ = task.ContinueWith(
            _ => ready(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    public Connection Connection { get; }
    public WorkerLink<Hardware> Link { get; }
    public Hello Hello { get; }
    public NetEndpoint Server { get; }
    public long Spent => time.GetElapsedTime(began).Ticks / TimeSpan.TicksPerMicrosecond;

    public bool TryFinish(out Dialled? dialled)
    {
        dialled = null;
        Link.Look();
        if (Link.IsGivenUp)
        {
            End();
            return true;
        }
        if (!task.IsCompleted && !stopping.IsCancellationRequested)
            return false;
        if (task.IsCompletedSuccessfully)
        {
            dialled = task.Result;
            stopping.Dispose();
            return true;
        }
        var failure = task.IsCompleted ? task.Exception?.InnerException : null;
        var cause = failure switch
        {
            null => DownCause.Timeout,
            AuthenticationException => DownCause.Fault,
            _ => DownCause.Lost,
        };
        failure ??= Volatile.Read(ref lastFailure);
        SayWhy(Connection, Server, options, failure is null ? Reason.NoAnswer : Reason.Of(failure));
        Link.MarkDown(CloseWord.Abort(NetReason.LoginEnded, cause));
        Dispose();
        return true;
    }

    // Before it is marked Down, or the loop could read the text too soon.
    public static void SayWhy(
        Connection connection,
        NetEndpoint server,
        NetClientOptions options,
        string why
    )
    {
        connection.RefusalText = why;
        options.Log?.Invoke($"the login at {options.Network.NameOf(server)} failed: {why}");
    }

    public void End()
    {
        Dispose();
        Link.Look();
        Link.MarkDown(Link.Close.Escalate());
    }

    public void Dispose()
    {
        stopping.Cancel();
        _ = task.ContinueWith(
            static done =>
            {
                if (done.IsCompletedSuccessfully)
                    done.Result.Transport.Dispose();
                else
                    _ = done.Exception;
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }
}
