using System.Net;
using System.Net.Sockets;

namespace Tralys.Networking.Udp;

// One port at an address of each family.
[FramePath]
internal sealed class UdpPair : IUdpPort
{
    const int MostInARow = 16;
    const int MostTries = 100;

    readonly UdpSocket v4;
    readonly UdpSocket v6;
    UdpSocket reading;
    int left = MostInARow;

    UdpPair(UdpSocket v4, UdpSocket v6) => (this.v4, this.v6, reading) = (v4, v6, v4);

    public static UdpPair Open(IPEndPoint v4, IPEndPoint v6, int bufferBytes)
    {
        for (var tries = 1; ; tries++)
        {
            var first = new UdpSocket(v6, bufferBytes, AddressFamily.InterNetworkV6);
            try
            {
                var second = new IPEndPoint(v4.Address, first.Port);
                return new UdpPair(
                    new UdpSocket(second, bufferBytes, AddressFamily.InterNetwork),
                    first
                );
            }
            // The system chose a port that is free in one family, and need not be in the other.
            catch (SocketException taken)
                when (v6.Port == 0
                    && tries < MostTries
                    && taken.SocketErrorCode
                        is SocketError.AddressAlreadyInUse
                            or SocketError.AccessDenied
                )
            {
                first.Dispose();
            }
            catch
            {
                first.Dispose();
                throw;
            }
        }
    }

    public int Port => v4.Port;
    public bool IsDead => v4.IsDead || v6.IsDead;
    public int BufferBytes => Math.Min(v4.BufferBytes, v6.BufferBytes);

    public bool Wait(int microseconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(microseconds, 0);
        return v4.Wait(0) || v6.Wait(0);
    }

    public bool TryReceive(Span<byte> target, out int length, out NetAddress sender)
    {
        // Or a flood on one family would keep the other from being read.
        if (left-- == 0)
            TakeTurns();
        if (reading.TryReceive(target, out length, out sender))
            return true;
        TakeTurns();
        return reading.TryReceive(target, out length, out sender);
    }

    void TakeTurns() => (reading, left) = (reading == v4 ? v6 : v4, MostInARow);

    public SocketError Send(ReadOnlySpan<byte> run, NetAddress target) =>
        (target.IsV4 ? v4 : v6).Send(run, target);

    public void Dispose()
    {
        v4.Dispose();
        v6.Dispose();
    }
}
