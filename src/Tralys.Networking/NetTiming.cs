namespace Tralys.Networking;

/// <summary>How long the library waits where nobody can set it. What a server sets is <see cref="NetServerOptions.SilenceLimit"/>.</summary>
public static class NetTiming
{
    internal const long LoginMicros = 15 * Micros.Second;

    // Silent only after the longest there is, a session still has the one and a half round trips a move takes, of 1.3 s each.
    const long LeastSilenceLimit = LongestSilence + (2 * Micros.Second);
    const long MostSilenceLimit = 24 * 3_600 * Micros.Second;
    internal const long ClientWaitsLonger = 5 * Micros.Second;
    internal const long ShortestSilence = 2 * Micros.Second;
    const long LongestSilence = 8 * Micros.Second;
    const int SilentRoundTrips = 6;
    const int RepeatsPerSilence = 80;

    internal static bool IsSilenceLimit(long limit) =>
        limit is >= LeastSilenceLimit and <= MostSilenceLimit;

    internal static long GivesUpAfter(bool isServer, long silenceLimit) =>
        isServer ? silenceLimit : silenceLimit + ClientWaitsLonger;

    // At a steady pace a silence of hours would end for the packets sent in it, long before its limit.
    internal static long RepeatsAfter(long shortest, long lasted) =>
        Math.Max(shortest, lasted / RepeatsPerSilence);

    internal static long SilentAfter(long roundTrip, int roundTrips = SilentRoundTrips) =>
        Math.Clamp(roundTrips * roundTrip, ShortestSilence, LongestSilence);

    /// <summary>The longest a client's login takes. By then its connection is Up or Down.</summary>
    public static TimeSpan Login { get; } = TimeSpan.FromMicroseconds(LoginMicros);

    /// <summary>How long something sent over UDP goes unacknowledged before <see cref="Connection.IsSilent"/> says so: six round trips, at least two seconds and at most eight.</summary>
    /// <param name="roundTrip">The smoothed round trip, as in <see cref="LinkStats.RoundTrip"/>.</param>
    public static TimeSpan SilentAfter(TimeSpan roundTrip) =>
        TimeSpan.FromMicroseconds(SilentAfter(roundTrip.Ticks / TimeSpan.TicksPerMicrosecond));
}
