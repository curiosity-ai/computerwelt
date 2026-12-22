using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Computerwelt.Playwright.Tests;

/// <summary>Answers every request with the same bytes, and hangs up afterwards unless told to hold on.</summary>
internal sealed class RawServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly List<TcpClient> _held = [];

    public RawServer(string head, byte[] body, bool hold = false, string reason = "OK")
    {
        _listener.Start();

        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;

                try
                {
                    client = await _listener.AcceptTcpClientAsync();
                }
                catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
                {
                    return;
                }

                var stream = client.GetStream();
                var request = string.Empty;
                var buffer = new byte[4096];

                while (!request.Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    var read = await stream.ReadAsync(buffer);
                    if (read == 0) break;
                    request += Encoding.ASCII.GetString(buffer, 0, read);
                }

                var bare = request.StartsWith("HEAD ", StringComparison.Ordinal);

                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 {reason}\r\nContent-Type: text/html\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n{head}\r\n\r\n"));
                await stream.WriteAsync(bare ? [] : body);

                if (hold)
                {
                    lock (_held) _held.Add(client);
                }
                else
                {
                    client.Dispose();
                }
            }
        });
    }

    public string Host => $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    public string Url => $"http://{Host}/";

    public void Dispose()
    {
        _listener.Stop();

        lock (_held)
        {
            foreach (var client in _held) client.Dispose();
        }
    }
}
