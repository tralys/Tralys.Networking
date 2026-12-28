using Tralys.Networking.Boundary;
using Tralys.Networking.Engine;
using Tralys.Networking.Paths;

namespace Tralys.Networking.Dialling;

internal interface IClientDialHost
{
    void OnWelcome(Welcome welcome);

    // Null when this device has no UDP to try.
    QuicCore? CreateCore(Welcome welcome, UdpOffer offer, long now);

    void OnRefused(Refusal refusal);

    // It is about to end for no reason that anybody gave.
    void OnFailed(DownCause cause);

    // It is to be TLS, and no UDP port is needed any more.
    void CloseUdp();
}

internal sealed class ClientDial : Dial
{
    readonly IClientDialHost host;
    long choosesTlsAt;

    public ClientDial(
        IClientDialHost host,
        WorkerLink<Hardware> link,
        Hello hello,
        long now,
        long budget
    )
        : base(link, Stage.AwaitsWelcome, now + budget)
    {
        this.host = host;
        Outgoing.Enqueue(Prologue.Write(hello));
    }

    public override long Deadline =>
        At == Stage.Proving ? Math.Min(base.Deadline, choosesTlsAt) : base.Deadline;

    protected override void OnMessage(PrologueKind kind, Span<byte> body, long now)
    {
        switch (At, kind)
        {
            case (Stage.AwaitsWelcome, PrologueKind.Welcome)
                when Prologue.ReadWelcome(body) is { } welcome:
                OnWelcome(welcome, now);
                break;
            case (Stage.AwaitsWelcome, PrologueKind.Refuse)
                when Prologue.ReadRefusal(body) is { } refusal:
                host.OnRefused(refusal);
                End(CloseWord.Abort(refusal.Reason, DownCause.Refused));
                break;
            case (Stage.AwaitsStarted, PrologueKind.Started):
                At = Stage.OnTls;
                break;
            default:
                End(DownCause.Fault);
                break;
        }
    }

    protected override void OnGivenUp(CloseWord close) => End(close.Escalate());

    protected override void End(DownCause cause)
    {
        if (Core is not { EndedWith: { } ended })
            host.OnFailed(cause);
        else if (ended.Cause == DownCause.Fault)
            host.OnFailed(ended.IsPeersFault ? DownCause.Lost : DownCause.Fault);
        else if (
            ended.Cause == DownCause.Forgotten
            || (ended.Reason == NetReason.LoginEnded && ended.Cause != DownCause.Local)
        )
            host.OnFailed(ended.Cause);
        base.End(cause);
    }

    protected override void OnWaiting(long now)
    {
        if (At == Stage.Proving)
            Choose(now);
        if (At == Stage.ChoseUdp && Core is { IsOpen: true })
            At = Stage.OnUdp;
    }

    void OnWelcome(Welcome welcome, long now)
    {
        host.OnWelcome(welcome);
        if (welcome.Udp is not { } offer)
        {
            History.Note(Decision.NoUdpOffered);
            At = Stage.AwaitsStarted;
            return;
        }
        History.Note(Decision.UdpOffered);
        Core = host.CreateCore(welcome, offer, now);
        if (Core is null)
        {
            offer.Dispose();
            ChooseTls(Decision.NoUdpSocket);
            return;
        }
        choosesTlsAt = now + ClientPaths.DialsFor;
        At = Stage.Proving;
    }

    void Choose(long now)
    {
        if (Core?.TryChoose(now) == true)
        {
            Outgoing.Enqueue(Prologue.WriteChoice(isUdp: true));
            At = Stage.ChoseUdp;
            return;
        }
        if (now < choosesTlsAt)
            return;
        var isAnswered = Core?.IsPathProven == true;
        Core?.Dispose();
        Core = null;
        ChooseTls(isAnswered ? Decision.UdpHalfAnswered : Decision.UdpUnanswered);
    }

    void ChooseTls(Decision why)
    {
        History.Note(why);
        host.CloseUdp();
        Outgoing.Enqueue(Prologue.WriteChoice(isUdp: false));
        At = Stage.AwaitsStarted;
    }
}
