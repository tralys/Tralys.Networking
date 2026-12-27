using Tralys.Networking.Boundary;

namespace Tralys.Networking.Endpoints;

[FramePath]
internal static class Arrivals
{
    public static Received Read(Arrival<Hardware> arrival, RunningClock clock)
    {
        var connection =
            arrival.Link?.Owner as Connection
            ?? throw new InvalidOperationException("an arrival belongs to no connection");
        return new Received
        {
            Kind = arrival.Kind,
            Connection = connection,
            Bytes = arrival.Kind switch
            {
                ReceivedKind.Message => arrival.Bytes,
                ReceivedKind.Up => connection.Hello,
                _ => default,
            },
            ArrivedAt =
                arrival.Kind == ReceivedKind.Message ? clock.ToTimestamp(arrival.ArrivedAt) : 0,
            Cause = arrival.Why.Cause,
            // The standard's own numbers would read as an application's.
            Reason = arrival.Why.Code.IsTransport ? NetReason.Fault : arrival.Why.Reason,
            Text = connection.RefusalText,
            Why = arrival.Why,
            History = arrival.History,
        };
    }
}
