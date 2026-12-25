using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Tralys.Networking.Dialling;
using Tralys.Networking.Endpoints;

namespace Tralys.Networking;

/// <summary>Where to connect.</summary>
/// <param name="Host">A name or address. The certificate must be for exactly this, unless it is this machine.</param>
/// <param name="Port">The TCP port of <see cref="NetServerOptions.Listen"/>. The server names its UDP port itself.</param>
public readonly record struct NetEndpoint(string Host, int Port)
{
    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrEmpty(Host);
        ArgumentOutOfRangeException.ThrowIfLessThan(Port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Port, ushort.MaxValue);
    }
}

/// <summary>How a <see cref="NetClient"/> is set up.</summary>
public sealed record NetClientOptions
{
    /// <summary>The root certificates a server's must come from. Name two, and one can be replaced while clients still know the other. The system's own roots do not count, so without any only a server on this machine is accepted. Over a WebSocket it is whomever the system trusts then.</summary>
    public X509Certificate2Collection Roots { get; init; } = [];

    /// <summary>This side's certificate with its private key, for servers that ask for one. The application disposes it, after the client.</summary>
    public X509Certificate2? Certificate { get; init; }

    /// <summary>Tells the server's <see cref="NetServerOptions.Judge"/> which build this is, in at most 64 bytes of UTF-8.</summary>
    public string BuildId { get; init; } = "";

    /// <summary>Hashes of whatever both sides must agree on, such as the application's messages. At most eight. A server with others, or in another order, refuses the login with <see cref="NetReason.Outdated"/>.</summary>
    public IReadOnlyList<ulong> Fingerprints { get; init; } = [];

    /// <summary>What each connection may hold. Unless set, a window of 2 MiB, messages of up to 1 MiB, and a queue of 2 MiB.</summary>
    public NetLimits Limits { get; init; } = new(2 << 20, 1 << 20, 2 << 20);

    /// <summary>How many messages may wait for <see cref="NetClient.TryReceive"/>, 8,192 unless set. The rest wait in the connections' windows.</summary>
    public int ReceivedMessages { get; init; } = 8_192;

    /// <summary>How many bytes of them, 4 MiB unless set. A power of two that holds two of the largest messages. Taken from memory as the client is made.</summary>
    public int ReceivedBytes { get; init; } = 4 << 20;

    /// <summary>The clock. Its date and time show how long the machine slept, which its timestamps may not.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Told what somebody looking into a failed login, or packets the system refuses to send, should know. Called on any thread, and must not wait or throw.</summary>
    public Action<string>? Log { get; init; }

    internal Func<TimeSpan>? StoodStill { get; init; }
    internal EntropySource Entropy { get; init; } = RandomNumberGenerator.Fill;
    internal Func<string, CancellationToken, Task<IPAddress[]>> Lookup { get; init; } =
        Dns.GetHostAddressesAsync;

    // Told after each round of a dial why nobody was reached, or null while somebody may still answer.
    internal Action<Exception?>? Failing { get; init; }
    internal IClientNetwork Network { get; init; } = SystemNetwork.Instance;

    /// <summary>Throws when a setting cannot work, as <see cref="NetClient"/>'s constructor does.</summary>
    /// <exception cref="ArgumentException">It names the setting.</exception>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Roots);
        ArgumentNullException.ThrowIfNull(BuildId);
        ArgumentNullException.ThrowIfNull(Fingerprints);
        ArgumentNullException.ThrowIfNull(Time);
        Limits.Validate(nameof(Limits));
        Checks.Received(ReceivedMessages, ReceivedBytes, Limits.LargestMessage);
        Checks.That(
            Encoding.UTF8.GetByteCount(BuildId) <= Prologue.MostBuildIdBytes,
            nameof(BuildId),
            $"is over {Prologue.MostBuildIdBytes} bytes"
        );
        Checks.Fingerprints(Fingerprints);
        Checks.Certificate(Certificate);
    }
}
