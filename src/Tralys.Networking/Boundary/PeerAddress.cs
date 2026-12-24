namespace Tralys.Networking.Boundary;

internal sealed class PeerAddress(NetAddress address) : IShared
{
    public int Id { get; set; }

    public NetAddress Address { get; } = address;
}
