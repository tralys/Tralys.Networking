using Tralys.Networking.Packets;
using Tralys.Networking.Paths;
using Tralys.Networking.Speed;

namespace Tralys.Networking.Engine;

internal sealed record CoreSetup : SessionSetup
{
    public required PacketSealer Sealer { get; init; }
    public required PacketOpener Opener { get; init; }
    public required PathRules Paths { get; init; }
    public required SilenceMeter Silence { get; init; }
    public required long PeerWindow { get; init; }
    public required SpeedControl Speed { get; init; }
    public required EntropySource Entropy { get; init; }

    // Set while the login still chooses its carrier: nothing but probes leaves until then.
    public bool Dials { get; init; }

    public long FirstNumber { get; init; }
}
