namespace Tralys.Networking.Streams;

[FramePath]
internal static class StreamRules
{
    const long OpenedByServer = 1;
    const long OneWay = 2;

    // The low bit of an id names who opens it: the peer may open none but 0, and this end never opens another.
    public static CloseCode Unknown(long stream, bool isServer, bool isLimit) =>
        (stream & OpenedByServer) == 0 == isServer && !(isLimit && (stream & OneWay) != 0)
            ? CloseCode.StreamLimit
            : CloseCode.StreamState;
}
