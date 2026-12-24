using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Tralys.Networking.Tests.Endpoints;

// An empty answer hangs up on whoever comes, and null leaves them waiting.
sealed class Site : IDisposable
{
    public const string NotFound = "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n";

    readonly TcpListener listener;
    readonly string? answer;
    int visits;

    public Site(IPAddress address, string? answer, int port = 0, int mostVisits = int.MaxValue)
    {
        this.answer = answer;
        listener = new TcpListener(address, port > 0 ? port : BothFamilies.FreePort());
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = TakeAll(mostVisits);
    }

    public int Port { get; }
    public int Visits => Volatile.Read(ref visits);

    async Task TakeAll(int left)
    {
        try
        {
            while (left-- > 0)
            {
                var visitor = await listener.AcceptTcpClientAsync();
                if (left == 0)
                    listener.Stop();
                Interlocked.Increment(ref visits);
                _ = Answer(visitor);
            }
        }
        catch (Exception over) when (over is SocketException or ObjectDisposedException) { }
    }

    async Task Answer(TcpClient visitor)
    {
        using var leaving = visitor;
        if (answer is "")
            return;
        try
        {
            var stream = visitor.GetStream();
            if (answer is null)
            {
                await stream.CopyToAsync(Stream.Null);
                return;
            }
            await stream.ReadAtLeastAsync(new byte[4_000], 1);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(answer));
        }
        catch (IOException) { }
    }

    public void Dispose() => listener.Dispose();
}
