using System.Net;
using System.Net.Sockets;
using System.Text;
using Computerwelt.Unkernel.Network;

namespace Computerwelt.Unkernel.Tests;

/// <summary><see cref="NetworkOptions.HttpProxy"/>: the direct backend tunnels through HTTP CONNECT.</summary>
public class HttpProxyTunnelTests
{
    sealed class Events : INetConnectionEvents
    {
        public readonly TaskCompletionSource Connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<Exception?> Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly MemoryStream _data = new();
        public readonly SemaphoreSlim Arrived = new(0);

        public string Data { get { lock (_data) return Encoding.ASCII.GetString(_data.ToArray()); } }
        public void OnConnect() => Connected.TrySetResult();
        public void OnData(ReadOnlyMemory<byte> data) { lock (_data) _data.Write(data.Span); Arrived.Release(); }
        public void OnEnd() { }
        public void OnDrain() { }
        public void OnClose(Exception? error) => Closed.TrySetResult(error);
    }

    // A proxy that answers one CONNECT with `status`, then echoes what it is sent.
    static async Task<(Uri Proxy, Task<string> Request)> ProxyAsync(string status, string early)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var uri = new Uri($"http://user:secret@127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
        var request = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            listener.Stop();
            NetworkStream s = client.GetStream();
            var head = new StringBuilder();
            byte[] one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await s.ReadAsync(one) == 1) head.Append((char)one[0]);
            await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\n\r\n{early}"));
            if (status.StartsWith("200", StringComparison.Ordinal))
            {
                byte[] buf = new byte[256];
                try
                {
                    for (int n; (n = await s.ReadAsync(buf)) > 0;) await s.WriteAsync(buf.AsMemory(0, n));
                }
                catch (IOException)
                {
                    // Destroy resets the connection: the end of the tunnel, not a failure of it.
                }
            }
            return head.ToString();
        });
        await Task.Yield();
        return (uri, request);
    }

    [Fact]
    public async Task Connects_through_the_proxy_and_relays_both_ways()
    {
        (Uri proxy, Task<string> request) = await ProxyAsync("200 Connection established", "early");
        var backend = new DirectBackend(proxy);
        var events = new Events();
        INetConnection c = backend.Connect(new NetEndpoint("10.255.255.1", 443), events);
        await events.Connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await events.Arrived.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("early", events.Data);

        c.Write("ping"u8.ToArray());
        while (events.Data != "earlyping") Assert.True(await events.Arrived.WaitAsync(TimeSpan.FromSeconds(10)));
        c.Destroy();

        string head = await request.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.StartsWith("CONNECT 10.255.255.1:443 HTTP/1.1\r\n", head, StringComparison.Ordinal);
        Assert.Contains("Proxy-Authorization: Basic " + Convert.ToBase64String("user:secret"u8), head, StringComparison.Ordinal);
        backend.Close();
    }

    [Fact]
    public async Task A_refusal_from_the_proxy_closes_the_connection_with_an_error()
    {
        (Uri proxy, Task<string> request) = await ProxyAsync("403 Forbidden", "");
        var backend = new DirectBackend(proxy);
        var events = new Events();
        backend.Connect(new NetEndpoint("10.255.255.1", 443), events);
        Exception? error = await events.Closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(error);
        Assert.False(events.Connected.Task.IsCompleted);
        await request;
        backend.Close();
    }

    [Fact]
    public void Only_an_http_proxy_is_accepted() =>
        Assert.Throws<ArgumentException>(() => new DirectBackend(new Uri("https://proxy.example.com:3128")));
}
