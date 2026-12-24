using Tralys.Networking.Boundary;

namespace Tralys.Networking.Streams;

internal enum Delivered
{
    Everything,
    RingIsFull,
    TooLarge,
}

[FramePath]
internal static class Delivery
{
    // Hands whole messages to the loop. What its ring has no room for waits here and holds back the peer's credit.
    public static Delivered Hand(
        ReceiveBuffer receiving,
        WorkerLink<Hardware> link,
        long now,
        out int messages
    )
    {
        messages = 0;
        var lane = link.Link.Lane;
        while (true)
        {
            switch (receiving.Peek(out var length))
            {
                case NextMessage.None:
                    return Delivered.Everything;
                case NextMessage.TooLarge:
                    return Delivered.TooLarge;
            }
            if (!lane.TryReserve(length))
            {
                receiving.MarkWaiting(now);
                return Delivered.RingIsFull;
            }
            for (var at = 0; at < length; )
            {
                var part = receiving.Part(at);
                lane.Fill(at, part);
                at += part.Length;
            }
            lane.Push(link.Link, receiving.ArrivedAt(now));
            receiving.Drop();
            messages++;
        }
    }
}
