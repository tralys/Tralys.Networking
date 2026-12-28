using System.Globalization;
using System.Text;
using Tralys.Networking.Boundary;

namespace Tralys.Networking.Endpoints;

internal static class HistoryText
{
    public static string Of(History history, CloseWord why)
    {
        var text = new StringBuilder();
        for (var i = 0; i < history.Count; i++)
        {
            if (i == history.Login && history.LeftOut > 0)
                Add($"{"", 12}  ({history.LeftOut} left out)\n");
            var entry = history[i];
            Add($"{Before(entry.At), 10:0.000} s  {Say(entry)}");
            if (entry.Times > 1)
                Add($", {entry.Times} times until {Before(entry.LastAt):0.000} s");
            text.Append('\n');
        }
        Add($"{0, 10:0.000} s  over: {Say(why)}");
        return text.ToString();

        double Before(long at) =>
            (at - Hardware.PlainGet(ref history.EndedAt)) / (double)Micros.Second;

        void Add(FormattableString part) =>
            text.Append(part.ToString(CultureInfo.InvariantCulture));
    }

    static string Say(History.Entry entry) =>
        entry.What switch
        {
            Decision.UdpOffered => "UDP was offered",
            Decision.NoUdpOffered => "no UDP was offered",
            Decision.NoUdpSocket => "this device opened no UDP socket, so it stays on TLS",
            Decision.UdpUnanswered => "nothing answered on UDP, so it stays on TLS",
            Decision.UdpHalfAnswered =>
                "the server answered on UDP but never said that it hears this device, so it stays on TLS",
            Decision.ClientChoseTls => "the client chose TLS, and never answered on UDP",
            Decision.ClientChoseTlsAnyway => "the client chose TLS, though it answered on UDP",
            Decision.UpOnUdp => "up on UDP",
            Decision.UpOnLink => "up on TLS or a WebSocket",
            Decision.Silent => "silent",
            Decision.Heard => "heard again",
            Decision.Behind => "behind",
            Decision.CaughtUp => "caught up",
            Decision.Blocked => "blocked: the other side has no room until its application reads",
            Decision.StoodStill => $"this process stood still for {entry.Number} ms",
            Decision.Slept => "this device slept for longer than the server waits",
            Decision.NetworkReported => "a change of network was reported",
            Decision.SocketTaken => "the system took the socket in use away",
            Decision.SocketRefused => "the system no longer sends from the socket in use",
            Decision.OpenedOnV4 => "opened a socket on IPv4 to look for another path",
            Decision.OpenedOnV6 => "opened a socket on IPv6 to look for another path",
            Decision.NoNetwork => "found no network to open a socket on",
            Decision.NoIdLeft => "had no connection id left for another socket",
            Decision.MovedToV4 => $"moved to a socket on IPv4, answered after {entry.Number} ms",
            Decision.MovedToV6 => $"moved to a socket on IPv6, answered after {entry.Number} ms",
            Decision.PathLost => "nothing was acknowledged after the move, so it looked on",
            Decision.SeenElsewhere => "the client was heard from another address or port",
            Decision.FollowedToPort => "followed the client to another port of its address",
            Decision.FollowedToV4 => "followed the client to another address, on IPv4",
            Decision.FollowedToV6 => "followed the client to another address, on IPv6",
            Decision.NeverAnswered => "refused to follow to an address that never answered",
            Decision.MovesTooOften => "refused to follow a client that moves too often",
            Decision.CopyFound =>
                "went back to the address before: what came from the new one was a copy",
            Decision.CopyRefused => "refused to follow: somebody copies the client's packets",
            Decision.CutForLoss => $"a loss cut the window to {entry.Number} packets",
            Decision.CutForQueue =>
                $"a loss cut the window to {entry.Number} packets, as packets queue on the way",
            Decision.CutForPolicer =>
                $"a loss cut the window to {entry.Number} packets, as a policer seems to drop them",
            Decision.Collapsed =>
                $"nothing got through for long, which cut the window to {entry.Number} packets",
            Decision.CutUndone => "took a cut back: what seemed lost had arrived",
            Decision.TrialBegan => "tried twice the speed, to tell a lossy link from a policer",
            Decision.TrialLossy => "the trial said: a link that loses packets at any speed",
            Decision.TrialPoliced => "the trial said: a policer",
            Decision.TrialVoid => "the trial said nothing",
            _ => entry.What.ToString(),
        };

    static string Say(CloseWord why) =>
        why.Cause switch
        {
            DownCause.Local => $"this side closed it, {Say(why.Code)}",
            DownCause.PeerReason => $"the other side closed it, {Say(why.Code)}",
            DownCause.Timeout when why.Reason == NetReason.SilentTooLong =>
                $"nothing was heard for too long, {Say(why.Code)}",
            DownCause.Timeout when why.HasMadeRoom =>
                $"it was not admitted yet and made room for a newcomer, {Say(why.Code)}",
            DownCause.Timeout => $"the login took too long, {Say(why.Code)}",
            DownCause.Lost => "the link ended without a word",
            DownCause.Refused => $"the server refused the login, {Say(why.Code)}",
            DownCause.Overflow => $"this side closed it, {Say(why.Code)}",
            DownCause.Forgotten => "the server no longer knows it",
            _ =>
                $"{(why.IsPeersFault ? "the other" : "this")} side closed it for a fault, {Say(why.Code)}",
        };

    static string Say(CloseCode code)
    {
        var name = code.IsTransport ? NameOfTransport(code.Value) : NameOfReason(code.Value);
        return name is null
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{(code.IsTransport ? "code" : "reason")} {code.Value}"
            )
            : string.Create(CultureInfo.InvariantCulture, $"{name} (0x{code.Value:X2})");
    }

    static string? NameOfTransport(long code) =>
        code switch
        {
            0x00 => "NO_ERROR",
            0x01 => "INTERNAL_ERROR",
            0x03 => "FLOW_CONTROL_ERROR",
            0x04 => "STREAM_LIMIT_ERROR",
            0x05 => "STREAM_STATE_ERROR",
            0x07 => "FRAME_ENCODING_ERROR",
            0x08 => "TRANSPORT_PARAMETER_ERROR",
            0x09 => "CONNECTION_ID_LIMIT_ERROR",
            0x0A => "PROTOCOL_VIOLATION",
            0x0F => "AEAD_LIMIT_REACHED",
            _ => null,
        };

    static string? NameOfReason(long reason) =>
        reason switch
        {
            NetReason.Overflow => nameof(NetReason.Overflow),
            NetReason.MessageTooLarge => nameof(NetReason.MessageTooLarge),
            NetReason.NumbersExhausted => nameof(NetReason.NumbersExhausted),
            NetReason.Fault => nameof(NetReason.Fault),
            NetReason.SilentTooLong => nameof(NetReason.SilentTooLong),
            NetReason.LoginEnded => nameof(NetReason.LoginEnded),
            NetReason.Outdated => nameof(NetReason.Outdated),
            _ => null,
        };
}
