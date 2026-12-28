namespace Tralys.Networking.Boundary;

// Who closed a connection, how and why, in the one number the loop and its worker share.
internal readonly record struct CloseWord(long Value)
{
    const long Requested = 1L << 32;
    const long AbortBit = 1L << 33;
    const long TransportBit = 1L << 34;
    const long PeersFaultBit = 1L << 35;
    const long MadeRoomBit = 1L << 36;
    const int CauseShift = 40;

    public static readonly CloseWord MadeRoom = new(
        Abort(NetReason.LoginEnded, DownCause.Timeout).Value | MadeRoomBit
    );

    // False for the 0 that stands there until somebody closes.
    public bool IsSet => Value != 0;
    public bool IsAbort => (Value & AbortBit) != 0;
    public uint Reason => (uint)Value;
    public DownCause Cause => (DownCause)(Value >> CauseShift);

    public bool IsPeersFault => (Value & PeersFaultBit) != 0;
    public bool HasMadeRoom => (Value & MadeRoomBit) != 0;

    public CloseCode Code => new(Reason, (Value & TransportBit) != 0);

    public static CloseWord Drain(uint reason) => new(Requested | reason);

    public static CloseWord Abort(uint reason, DownCause cause = DownCause.Local) =>
        Abort(new CloseCode(reason, false), cause);

    public static CloseWord Abort(CloseCode code, DownCause cause) =>
        new(
            Requested
                | AbortBit
                | (code.IsTransport ? TransportBit : 0)
                | ((long)cause << CauseShift)
                | (uint)code.Value
        );

    // A peer may name any number, and the loop is told no larger one than fits.
    public static CloseWord FromPeer(CloseCode said)
    {
        var code = said with { Value = Math.Min(said.Value, uint.MaxValue) };
        return code.IsTransport
            ? new(Abort(code, DownCause.Fault).Value | PeersFaultBit)
            : Abort(code, DownCause.PeerReason);
    }

    public CloseWord Escalate() => new(Value | AbortBit);
}
