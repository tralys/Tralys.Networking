namespace Tralys.Networking;

/// <summary>What a client says of itself before anything else. None of it is proven.</summary>
public sealed record ClientHello
{
    /// <summary>The client's <see cref="NetClientOptions.BuildId"/>.</summary>
    public string BuildId { get; init; } = "";

    /// <summary>The client's <see cref="NetClientOptions.Fingerprints"/>.</summary>
    public IReadOnlyList<ulong> Fingerprints { get; init; } = [];

    /// <summary>What the client passed to <see cref="NetClient.Connect"/>. The server finds it again with <see cref="ReceivedKind.Up"/>.</summary>
    public ReadOnlyMemory<byte> Application { get; init; }

    /// <summary>Where it connects from.</summary>
    public NetAddress From { get; init; }
}

/// <summary>Why a client is not let in.</summary>
/// <param name="Reason">A number the client's program understands, below <see cref="NetReason.First"/>.</param>
/// <param name="Text">What a person reads. Cut off after 512 bytes of UTF-8.</param>
public sealed record Refusal(uint Reason, string Text);
