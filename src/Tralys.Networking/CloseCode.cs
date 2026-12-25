namespace Tralys.Networking;

internal readonly record struct CloseCode(long Value, bool IsTransport)
{
    public static readonly CloseCode NoError = new(0x00, true);
    public static readonly CloseCode InternalError = new(0x01, true);
    public static readonly CloseCode FlowControl = new(0x03, true);
    public static readonly CloseCode StreamLimit = new(0x04, true);
    public static readonly CloseCode StreamState = new(0x05, true);
    public static readonly CloseCode FrameEncoding = new(0x07, true);
    public static readonly CloseCode TransportParameter = new(0x08, true);
    public static readonly CloseCode ConnectionIdLimit = new(0x09, true);
    public static readonly CloseCode ProtocolViolation = new(0x0A, true);
    public static readonly CloseCode AeadLimitReached = new(0x0F, true);

    public static readonly CloseCode Overflow = new(NetReason.Overflow, false);
    public static readonly CloseCode MessageTooLarge = new(NetReason.MessageTooLarge, false);
    public static readonly CloseCode NumbersExhausted = new(NetReason.NumbersExhausted, false);
    public static readonly CloseCode SilentTooLong = new(NetReason.SilentTooLong, false);
    public static readonly CloseCode LoginEnded = new(NetReason.LoginEnded, false);
}
