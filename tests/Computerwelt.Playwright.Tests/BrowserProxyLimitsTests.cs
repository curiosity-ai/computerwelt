using System.Net;
using System.Net.Sockets;
using System.Text;
using Computerwelt.Playwright.Interop;
using Xunit;

namespace Computerwelt.Playwright.Tests;

/// <summary>
/// How many connections the proxy holds for one context and for all of them, and how long it holds
/// one nothing travels over. Driven without a browser.
/// </summary>
public sealed class BrowserProxyLimitsTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private readonly TcpListener _server = new(IPAddress.Loopback, 0);

    public BrowserProxyLimitsTests() => _server.Start();

    public void Dispose() => _server.Stop();

    private string Authority => $"127.0.0.1:{((IPEndPoint)_server.LocalEndpoint).Port}";

    private BrowserProxy.Registration Register(BrowserProxy proxy) =>
        proxy.Register(new NavigationPolicy(new PlaywrightOptions { AllowedHosts = [Authority] }));

    // Asks for a tunnel and hands back what the proxy answered: its status line, or "" when it hung up.
    private async Task<(TcpClient Client, string Answer)> TunnelAsync(BrowserProxy proxy, BrowserProxy.Registration registration)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);

        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{registration.Username}:{registration.Password}"));
        var request = $"CONNECT {Authority} HTTP/1.1\r\nHost: {Authority}\r\nProxy-Authorization: Basic {credentials}\r\n\r\n";

        try
        {
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(request));

            var buffer = new byte[1024];
            var read = await client.GetStream().ReadAsync(buffer).AsTask().WaitAsync(Patience);

            return (client, Encoding.ASCII.GetString(buffer, 0, read).Split("\r\n")[0]);
        }
        catch (IOException)
        {
            return (client, string.Empty);
        }
    }

    [Fact]
    public async Task A_context_at_its_cap_is_refused_and_another_is_not()
    {
        await using var proxy = BrowserProxy.Start(limits: new PlaywrightOptions { MaxConnectionsPerContext = 1 });
        using var first = Register(proxy);
        using var second = Register(proxy);

        var (held, opened) = await TunnelAsync(proxy, first);
        var (extra, refused) = await TunnelAsync(proxy, first);
        var (other, unaffected) = await TunnelAsync(proxy, second);

        using (extra)
        using (other)
        {
            Assert.StartsWith("HTTP/1.1 200", opened, StringComparison.Ordinal);
            Assert.StartsWith("HTTP/1.1 503", refused, StringComparison.Ordinal);
            Assert.StartsWith("HTTP/1.1 200", unaffected, StringComparison.Ordinal);
        }

        // Closing the one it held gives the place back.
        held.Dispose();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        string again;

        do
        {
            (var client, again) = await TunnelAsync(proxy, first);
            client.Dispose();
        }
        while (!again.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) && clock.Elapsed < Patience);

        Assert.StartsWith("HTTP/1.1 200", again, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_connection_past_the_sessions_cap_is_closed_as_it_arrives()
    {
        await using var proxy = BrowserProxy.Start(limits: new PlaywrightOptions { MaxConnections = 1 });
        using var first = Register(proxy);
        using var second = Register(proxy);

        var (held, opened) = await TunnelAsync(proxy, first);
        var (extra, refused) = await TunnelAsync(proxy, second);

        using (held)
        using (extra)
        {
            Assert.StartsWith("HTTP/1.1 200", opened, StringComparison.Ordinal);
            Assert.Equal(string.Empty, refused);
        }
    }

    [Fact]
    public async Task A_tunnel_nothing_travels_over_is_closed()
    {
        await using var proxy = BrowserProxy.Start(limits: new PlaywrightOptions { ConnectionIdleTimeout = 200 });
        using var registration = Register(proxy);

        var (client, opened) = await TunnelAsync(proxy, registration);

        using (client)
        {
            Assert.StartsWith("HTTP/1.1 200", opened, StringComparison.Ordinal);
            Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(Patience));
        }
    }

    [Fact]
    public async Task Traffic_one_way_keeps_a_tunnel_open_both_ways()
    {
        await using var proxy = BrowserProxy.Start(limits: new PlaywrightOptions { ConnectionIdleTimeout = 2_000 });
        using var registration = Register(proxy);

        var (client, _) = await TunnelAsync(proxy, registration);

        using (client)
        using (var server = await _server.AcceptTcpClientAsync().WaitAsync(Patience))
        {
            // Longer than the idle timeout in all, never as long between two bytes.
            for (var i = 0; i < 15; i++)
            {
                await client.GetStream().WriteAsync(new byte[1]);
                await Task.Delay(200);
            }

            await server.GetStream().WriteAsync("x"u8.ToArray());

            Assert.Equal(1, await client.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(Patience));
        }
    }
}
