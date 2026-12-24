using Tralys.Networking.Packets;

namespace Tralys.Networking.Records;

// What each side of a TLS or WebSocket link says of itself first (QMux §4.2 and §5).
[FramePath]
internal static class TransportParameters
{
    public const int LeastRecord = 16_382;
    const long MaxRecordSize = 0x0571_C594_29CD_0845;

    const long MaxIdleTimeout = 0x01;
    const long InitialMaxData = 0x04;
    const long BidiLocal = 0x05;
    const long BidiRemote = 0x06;
    const long MaxStreamsBidi = 0x08;
    const long MaxStreamsUni = 0x09;
    const long LargestOfQuic = 0x10;
    const long MostStreams = 1L << 60;

    // The client opens the one stream, so its window is for a stream of its own, and the server's for one of the peer's.
    public static void Write(ref FrameWriter writer, bool isServer, long window)
    {
        Span<byte> bytes = stackalloc byte[64];
        var parameters = new FrameWriter(bytes);
        Put(ref parameters, InitialMaxData, (1L << 62) - 1);
        Put(ref parameters, isServer ? BidiRemote : BidiLocal, window);
        if (isServer)
            Put(ref parameters, MaxStreamsBidi, 1);
        writer.Put(QmuxFrameType.TransportParameters);
        writer.Put((long)parameters.At);
        bytes[..parameters.At].CopyTo(writer.Take(parameters.At));
    }

    static void Put(ref FrameWriter writer, long id, long value)
    {
        writer.Put(id);
        writer.Put((long)Varint.Size(value));
        writer.Put(value);
    }

    // `window` is what the peer grants our stream, and 0 when it does not say.
    public static CloseCode? Read(ref FrameReader reader, bool isServer, out long window)
    {
        window = 0;
        if (!reader.TryRead(out var length) || !reader.TryRead(length, out var bytes))
            return CloseCode.FrameEncoding;
        var parameters = new FrameReader(bytes);
        var seen = 0u;
        while (parameters.Left > 0)
        {
            if (
                !parameters.TryRead(out var id)
                || !parameters.TryRead(out var size)
                || !parameters.TryRead(size, out var raw)
            )
                return CloseCode.TransportParameter;
            var isRecordSize = id == MaxRecordSize;
            if (id > LargestOfQuic && !isRecordSize)
                continue;
            var bit = 1u << (isRecordSize ? 31 : (int)id);
            var value = new FrameReader(raw);
            if (
                (seen & bit) != 0
                || !(
                    isRecordSize || id is MaxIdleTimeout or (>= InitialMaxData and <= MaxStreamsUni)
                )
                || !value.TryRead(out var number)
                || value.Left > 0
                || (isRecordSize && number < LeastRecord)
                || (id is MaxStreamsBidi or MaxStreamsUni && number > MostStreams)
            )
                return CloseCode.TransportParameter;
            seen |= bit;
            if (id == (isServer ? BidiLocal : BidiRemote))
                window = number;
        }
        return null;
    }
}

internal static class QmuxFrameType
{
    public const long TransportParameters = 0x3F51_5330_0D0A_0D0A;
    public const long Ping = 0x348C_6752_9EF8_C7BD;
    public const long PingAnswer = 0x348C_6752_9EF8_C7BE;
}
