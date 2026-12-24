using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Tralys.Networking;

/// <summary>An address and port. An IPv4 one is held as its mapped IPv6 form, so both families compare alike.</summary>
/// <param name="Host">The 128 bits of the address.</param>
/// <param name="Port">The port.</param>
/// <param name="Scope">The scope of a link-local IPv6 address, else 0.</param>
public readonly record struct NetAddress(UInt128 Host, ushort Port, uint Scope = 0)
{
    // A sockaddr_in6, whose fields sit at the same places on every system.
    const int PortAt = 2;
    const int HostAt = 8;
    const int ScopeAt = 24;

    // And of a sockaddr_in, on a system without IPv6.
    const int V4HostAt = 4;

    static readonly UInt128 mappedPrefix = (UInt128)0xFFFF << 32;

    /// <summary>Whether this is an IPv4 address.</summary>
    public bool IsV4 => Host >> 32 == mappedPrefix >> 32;

    /// <summary>What limits count by: the IPv4 address, or the IPv6 /64 a subscriber is given.</summary>
    public NetAddress ToSubscriber() => Masked(IsV4 ? 128 : 64);

    // An IPv4 /24 or an IPv6 /48.
    internal NetAddress ToNetwork() => Masked(IsV4 ? 120 : 48);

    NetAddress Masked(int bits) => new(bits == 128 ? Host : Host & ~(UInt128.MaxValue >> bits), 0);

    internal bool IsSameHost(NetAddress other) => Host == other.Host && Scope == other.Scope;

    /// <summary>Reads a .NET endpoint.</summary>
    public static NetAddress From(IPEndPoint endPoint)
    {
        ArgumentNullException.ThrowIfNull(endPoint);
        var address = endPoint.Address;
        Span<byte> bytes = stackalloc byte[16];
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            address.TryWriteBytes(bytes, out _);
            var v4 = BinaryPrimitives.ReadUInt32BigEndian(bytes);
            return new NetAddress(mappedPrefix | v4, (ushort)endPoint.Port);
        }
        address.TryWriteBytes(bytes, out _);
        var host = BinaryPrimitives.ReadUInt128BigEndian(bytes);
        var result = new NetAddress(host, (ushort)endPoint.Port);
        return result.IsV4 ? result : result with { Scope = (uint)address.ScopeId };
    }

    // In the IPv6 family an IPv4 one is written as mapped.
    internal static NetAddress From(SocketAddress address)
    {
        var bytes = address.Buffer.Span;
        if (address.Family == AddressFamily.InterNetwork)
            return new NetAddress(
                mappedPrefix | BinaryPrimitives.ReadUInt32BigEndian(bytes[V4HostAt..]),
                BinaryPrimitives.ReadUInt16BigEndian(bytes[PortAt..])
            );
        var result = new NetAddress(
            BinaryPrimitives.ReadUInt128BigEndian(bytes[HostAt..]),
            BinaryPrimitives.ReadUInt16BigEndian(bytes[PortAt..])
        );
        return result.IsV4
            ? result
            : result with
            {
                Scope = MemoryMarshal.Read<uint>(bytes[ScopeAt..]),
            };
    }

    internal void CopyTo(SocketAddress address)
    {
        var bytes = address.Buffer.Span;
        BinaryPrimitives.WriteUInt16BigEndian(bytes[PortAt..], Port);
        if (address.Family == AddressFamily.InterNetwork)
        {
            BinaryPrimitives.WriteUInt32BigEndian(bytes[V4HostAt..], (uint)Host);
            return;
        }
        BinaryPrimitives.WriteUInt128BigEndian(bytes[HostAt..], Host);
        MemoryMarshal.Write(bytes[ScopeAt..], Scope);
    }

    /// <summary>The same as a .NET endpoint, plain IPv4 where it is one.</summary>
    public IPEndPoint ToEndPoint()
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(bytes, Host);
        var address = IsV4 ? new IPAddress(bytes[12..]) : new IPAddress(bytes, Scope);
        return new IPEndPoint(address, Port);
    }

    /// <inheritdoc/>
    public override string ToString() => ToEndPoint().ToString();
}
