using Tralys.Networking.Boundary;
using Tralys.Networking.Engine;

namespace Tralys.Networking.Dialling;

internal interface IServerDialHost
{
    // Null lets the client in.
    Refusal? Judge(Hello hello);

    // The welcome's bytes, and an engine for UDP when it offers one.
    (byte[] Message, QuicCore? Core) Welcome(Hello hello, long now);
}

internal sealed class ServerDial(IServerDialHost host, WorkerLink<Hardware> link, long now)
    : Dial(link, Stage.AwaitsHello, now + HelloWithin)
{
    const long HelloWithin = 8 * Micros.Second;

    // A message behind the choice ends the session (S5).
    protected override bool ReadsLink => base.ReadsLink || At == Stage.OnUdp;

    protected override void OnMessage(PrologueKind kind, Span<byte> body, long now)
    {
        switch (At, kind)
        {
            case (Stage.AwaitsHello, PrologueKind.Hello) when Prologue.ReadHello(body) is { } hello:
                OnHello(hello, now);
                break;
            case (Stage.AwaitsChoice, PrologueKind.Choice)
                when Prologue.TryReadChoice(body, out var isUdp):
                OnChoice(isUdp);
                break;
            default:
                End(DownCause.Fault);
                break;
        }
    }

    protected override void OnGivenUp(CloseWord close) => End(DownCause.Local);

    void OnHello(Hello hello, long now)
    {
        if (host.Judge(hello) is { } refusal)
        {
            Outgoing.Enqueue(Prologue.Write(refusal));
            End(DownCause.Refused);
            return;
        }
        (var message, Core) = host.Welcome(hello, now);
        Outgoing.Enqueue(message);
        History.Note(Core is null ? Decision.NoUdpOffered : Decision.UdpOffered);
        if (Core is null)
        {
            Start();
            return;
        }
        At = Stage.AwaitsChoice;
        EndsAt = now + NetTiming.LoginMicros;
    }

    void OnChoice(bool isUdp)
    {
        if (Core is { IsOver: true })
        {
            End(DownCause.Lost);
            return;
        }
        if (!isUdp)
        {
            var hasAnswered = Core?.IsPathProven == true;
            History.Note(hasAnswered ? Decision.ClientChoseTlsAnyway : Decision.ClientChoseTls);
            Core?.Dispose();
            Core = null;
            Start();
            return;
        }
        // An honest client chooses UDP only once we have had its answer, and nobody else may name an address for us to fill.
        if (Core is not { IsPathProven: true } core)
        {
            End(DownCause.Fault);
            return;
        }
        core.Open();
        At = Stage.OnUdp;
    }

    void Start()
    {
        Outgoing.Enqueue(Prologue.WriteStarted());
        At = Stage.OnTls;
    }
}
