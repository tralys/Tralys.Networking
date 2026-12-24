using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Tralys.Networking.Links;
using Tralys.Networking.Udp;

namespace Tralys.Networking.Endpoints;

internal sealed class SystemNetwork : IClientNetwork, IServerNetwork
{
    public static SystemNetwork Instance { get; } = new();

    public Task<Dialled> Dial(NetEndpoint server, NetClientOptions options, CancellationToken stop)
    {
        server.Validate();
        var tls = TlsSettings.ForClient(server.Host, options.Roots, options.Certificate);
        return Task.Run(() => Dialler.Dial(server, tls, options, stop));
    }

    public IPAddress? SourceTo(NetAddress to) => UdpSocket.SourceTo(to);

    public IUdpPort? OpenUdp(IPAddress source, int bufferBytes)
    {
        try
        {
            return new UdpSocket(new IPEndPoint(source, 0), bufferBytes);
        }
        catch (SocketException)
        {
            return null;
        }
    }

    public IAcceptor Listen(NetServerOptions options, Door door) => new Acceptor(options, door);

    public IUdpPort OpenUdp(NetServerOptions options, int worker)
    {
        var local = options.UdpEndPoint(worker);
        if (worker == 0 && options.Log is { } log)
            WarnOfAddresses(local.Address, log);
        var port = new UdpSocket(local, options.SocketBuffer);
        if (port.BufferBytes < options.SocketBuffer)
            options.Log?.Invoke(
                $"UDP port {port.Port} got a buffer of {port.BufferBytes:N0} bytes, not {options.SocketBuffer:N0}: raise the system's limit"
            );
        return port;
    }

    // The system picks where an answer leaves from, and a client drops one from elsewhere than it asked (M7).
    static void WarnOfAddresses(IPAddress address, Action<string> log)
    {
        if (!(address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)))
            return;
        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        // A service may be forbidden to ask, and is no worse a server for it.
        catch (NetworkInformationException)
        {
            return;
        }
        var own = interfaces
            .Where(one => one.OperationalStatus == OperationalStatus.Up)
            .SelectMany(one => one.GetIPProperties().UnicastAddresses)
            .Select(one => one.Address)
            .Where(one => !IPAddress.IsLoopback(one) && !one.IsIPv6LinkLocal)
            .CountBy(one => one.AddressFamily);
        foreach (var (family, count) in own)
            if (count > 1)
                log(
                    $"this machine has {count} {family} addresses, and UDP answers from one of them: name it in {nameof(NetServerOptions.UdpAddress)}, or whoever dials another stays on TLS. Where a router or a container host translates the address, there is nothing to do"
                );
    }
}
