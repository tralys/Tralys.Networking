namespace Tralys.Networking;

/// <summary>How long the library waits before it gives up. Not settings, since each side relies on the other's.</summary>
public static class NetTiming
{
    internal const long LoginMicros = 15 * Micros.Second;
    internal const long ClientSilenceMicros = 20 * Micros.Second;
    internal const long ServerSilenceMicros = 15 * Micros.Second;
    const long ShortestSilence = 2 * Micros.Second;
    const long LongestSilence = 8 * Micros.Second;
    const int SilentRoundTrips = 6;

    internal static long SilenceOf(bool isServer) =>
        isServer ? ServerSilenceMicros : ClientSilenceMicros;

    internal static long SilentAfter(long roundTrip, int roundTrips = SilentRoundTrips) =>
        Math.Clamp(roundTrips * roundTrip, ShortestSilence, LongestSilence);

    /// <summary>The longest a client's login takes. By then its connection is Up or Down.</summary>
    public static TimeSpan Login { get; } = TimeSpan.FromMicroseconds(LoginMicros);

    /// <summary>How long a client hears nothing before its connection is Down. Longer than a server waits, so that the server has let go by the time the client logs in again. A client whose machine slept for longer than <see cref="ServerSilence"/> is Down within seconds of waking, unless the server still answers.</summary>
    public static TimeSpan ClientSilence { get; } = TimeSpan.FromMicroseconds(ClientSilenceMicros);

    /// <summary>How long a server hears nothing before its connection is Down.</summary>
    public static TimeSpan ServerSilence { get; } = TimeSpan.FromMicroseconds(ServerSilenceMicros);

    /// <summary>How long something sent over UDP goes unacknowledged before <see cref="Connection.IsSilent"/> says so: six round trips, at least two seconds and at most eight.</summary>
    /// <param name="roundTrip">The smoothed round trip, as in <see cref="LinkStats.RoundTrip"/>.</param>
    public static TimeSpan SilentAfter(TimeSpan roundTrip) =>
        TimeSpan.FromMicroseconds(SilentAfter(roundTrip.Ticks / TimeSpan.TicksPerMicrosecond));
}
