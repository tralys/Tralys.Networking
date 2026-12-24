using System.Security.Cryptography.X509Certificates;
using Tralys.Networking.Dialling;

namespace Tralys.Networking;

internal static class Checks
{
    const int MostReceivedMessages = 1 << 20;

    public static void That(bool holds, string name, string otherwise)
    {
        if (!holds)
            throw new ArgumentException($"{name} {otherwise}", name);
    }

    public static void Received(int messages, int bytes, int largestMessage)
    {
        const string name = nameof(NetServerOptions.ReceivedMessages);
        ArgumentOutOfRangeException.ThrowIfLessThan(messages, 1, name);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(messages, MostReceivedMessages, name);
        That(
            int.IsPow2(bytes) && bytes / 2 >= largestMessage,
            nameof(NetServerOptions.ReceivedBytes),
            "must be a power of two and hold two of the largest messages"
        );
    }

    public static void Fingerprints(IReadOnlyList<ulong> fingerprints) =>
        That(
            fingerprints.Count <= Prologue.MostFingerprints,
            nameof(NetServerOptions.Fingerprints),
            $"holds more than {Prologue.MostFingerprints}"
        );

    public static void Certificate(X509Certificate2? certificate) =>
        That(
            certificate is not { HasPrivateKey: false },
            nameof(NetServerOptions.Certificate),
            "has no private key"
        );
}
