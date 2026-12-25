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
        var ends = options.UdpEndPoints(worker);
        if (worker == 0 && options.Log is { } log)
            WarnOfAddresses(ends, log);
        IUdpPort port;
        int granted;
        if (ends is [var v4, var v6])
        {
            var pair = UdpPair.Open(v4, v6, options.SocketBuffer);
            (port, granted) = (pair, pair.BufferBytes);
        }
        else
        {
            var socket = new UdpSocket(ends[0], options.SocketBuffer);
            (port, granted) = (socket, socket.BufferBytes);
        }
        if (granted < options.SocketBuffer)
            options.Log?.Invoke(
                $"UDP port {port.Port} got a buffer of {granted:N0} bytes, not {options.SocketBuffer:N0}: raise the system's limit"
            );
        return port;
    }

    // The system picks where an answer leaves from, and a client drops one from elsewhere than it asked (M7).
    static void WarnOfAddresses(IPEndPoint[] ends, Action<string> log)
    {
        var unnamed = ends.Select(end => end.Address)
            .Where(one => one.Equals(IPAddress.Any) || one.Equals(IPAddress.IPv6Any))
            .Select(one => one.AddressFamily)
            .ToHashSet();
        if (unnamed.Count == 0)
            return;
        if (ends.Length == 1)
            unnamed.Add(AddressFamily.InterNetwork);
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
            if (count > 1 && unnamed.Contains(family))
                log(
                    $"this machine has {count} {family} addresses, and UDP answers from one of them: name it in {nameof(NetServerOptions.UdpAddresses)}, or whoever dials another stays on TLS. Where a router or a container host translates the address, there is nothing to do"
                );
    }
}
