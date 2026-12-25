using System.Net.Sockets;

namespace Tralys.Networking.Udp;

// Options .NET has no name for, by each system's own numbers.
internal static class SocketOptions
{
    const int Ip = 0;
    const int IpV6 = 41;
    const int UdpLevel = 17;

    public static void NeverFragment(Socket socket, bool servesV4, bool isV6)
    {
        if (OperatingSystem.IsWindows())
        {
            const int dontFragment = 14;
            if (servesV4)
                Set(socket, Ip, dontFragment, 1);
            if (isV6)
                Set(socket, IpV6, dontFragment, 1);
        }
        else if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS())
        {
            if (isV6)
                Set(socket, IpV6, 62, 1);
            else
                Set(socket, Ip, 28, 1);
        }
        else
        {
            // "Probe" sets the bit and ignores what the network says about sizes: a forged report must not be able to stop us sending.
            const int probe = 3;
            if (servesV4)
                Set(socket, Ip, 10, probe);
            if (isV6)
                Set(socket, IpV6, 23, probe);
        }
    }

    // Windows would fail the next receive because an earlier packet reached nobody, or was on its way for too long.
    public static void IgnoreErrorReports(Socket socket)
    {
        const int udpConnectionReset = -1744830452;
        const int udpNetworkReset = -1744830449;
        if (!OperatingSystem.IsWindows())
            return;
        socket.IOControl(udpConnectionReset, [0, 0, 0, 0], null);
        // A system that refuses this one can do without.
        try
        {
            socket.IOControl(udpNetworkReset, [0, 0, 0, 0], null);
        }
        catch (SocketException) { }
    }

    public static bool TrySegment(Socket socket, int size)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid())
            return false;
        try
        {
            Set(socket, UdpLevel, 103, size);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    static void Set(Socket socket, int level, int option, int value) =>
        socket.SetRawSocketOption(level, option, BitConverter.GetBytes(value));
}
