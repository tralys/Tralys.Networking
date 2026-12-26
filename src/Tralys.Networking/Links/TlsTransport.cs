using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;

namespace Tralys.Networking.Links;

internal sealed class TlsTransport(Socket socket, TlsStream stream) : ILinkTransport
{
    // Who the other side's certificate says it is, or null when it showed none.
    public string? CertifiedName =>
        stream.RemoteCertificate is X509Certificate2 certificate
            ? certificate.GetNameInfo(X509NameType.DnsName, forIssuer: false)
            : null;

    public ValueTask<int> ReadAsync(Memory<byte> target, bool isAside) =>
        isAside || stream.BringsMuchFraming ? ReadAsideAsync(target) : stream.ReadAsync(target);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    async ValueTask<int> ReadAsideAsync(Memory<byte> target)
    {
        await PacedStream.LeaveThread();
        return await stream.ReadAsync(target).ConfigureAwait(false);
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> bytes) => stream.WriteAsync(bytes);

    public async ValueTask EndWritingAsync()
    {
        // Apple's TLS reads nothing more once it has said that it writes nothing more.
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsIOS())
            await stream.ShutdownAsync().ConfigureAwait(false);
        socket.Shutdown(SocketShutdown.Send);
    }

    public void Dispose()
    {
        // The stream alone would wait for a write that never ends.
        socket.Dispose();
        stream.Dispose();
    }
}
