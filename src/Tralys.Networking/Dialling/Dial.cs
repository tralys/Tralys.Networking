using Tralys.Networking.Boundary;
using Tralys.Networking.Engine;

namespace Tralys.Networking.Dialling;

internal abstract class Dial(WorkerLink<Hardware> link, Dial.Stage first, long deadline)
    : IDisposable
{
    readonly PrologueReader reader = new();
    bool hasLinkEnded;

    public enum Stage
    {
        AwaitsHello,
        AwaitsChoice,
        AwaitsWelcome,
        Proving,
        ChoseUdp,
        AwaitsStarted,
        OnUdp,
        OnTls,
        Over,
    }

    public Stage At { get; protected set; } = first;
    public QuicCore? Core { get; protected set; }
    public Queue<byte[]> Outgoing { get; } = new();

    public bool IsLinkDone => hasLinkEnded || At is Stage.ChoseUdp or Stage.OnUdp or Stage.Over;

    public virtual long Deadline => HasEnded ? Micros.Never : EndsAt;

    protected long EndsAt { get; set; } = deadline;
    protected History History => link.History;

    protected virtual bool ReadsLink => NeedsLink;

    bool HasEnded => At is Stage.OnUdp or Stage.OnTls or Stage.Over;

    bool NeedsLink => !HasEnded && At != Stage.ChoseUdp;

    public void OnBytes(ref ReadOnlySpan<byte> bytes, long now)
    {
        while (bytes.Length > 0 && ReadsLink)
        {
            var reading = reader.Read(ref bytes);
            if (reading == Reading.NeedsMore)
                return;
            if (reading == Reading.Broken)
                End(DownCause.Fault);
            else
                OnMessage(reader.Kind, reader.Body, now);
        }
    }

    public void OnLinkEnded()
    {
        if (NeedsLink)
            End(DownCause.Lost);
        hasLinkEnded = true;
    }

    public void OnTime(long now)
    {
        if (HasEnded)
            return;
        link.Look();
        if (Core is { IsEnding: true })
            End(DownCause.Lost);
        else if (NeedsLink && link.IsGivenUp)
            OnGivenUp(link.Close);
        else if (now >= EndsAt && Core is not { IsOpen: true })
            End(DownCause.Timeout);
        else
            OnWaiting(now);
    }

    protected abstract void OnMessage(PrologueKind kind, Span<byte> body, long now);

    protected abstract void OnGivenUp(CloseWord close);

    protected virtual void OnWaiting(long now) { }

    protected virtual void End(DownCause cause) =>
        End(CloseWord.Abort(CloseCode.LoginEnded, cause));

    // An engine that is over already keeps its own reason (C2).
    protected void End(CloseWord word)
    {
        At = Stage.Over;
        if (Core is { } core)
            core.Close(word);
        else
            link.MarkDown(word);
    }

    public void Dispose()
    {
        reader.Dispose();
        Core?.Dispose();
    }
}
