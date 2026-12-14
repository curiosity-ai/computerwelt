using System.Net;
using Computerwelt.Playwright.Interop;
using Xunit;

namespace Computerwelt.Playwright.Tests;

/// <summary>
/// The proxy every page's traffic goes through, driven without a browser: who may use it, and
/// what it lets them reach.
/// </summary>
public sealed class BrowserProxyTests
{
    private static HttpClient ClientThrough(BrowserProxy proxy, NetworkCredential? credentials) =>
        new(new HttpClientHandler
        {
            Proxy    = new WebProxy(proxy.Server) { Credentials = credentials, BypassProxyOnLocal = false },
            UseProxy = true,
        });

    private static NavigationPolicy Policy(params string[] hosts) =>
        new(new PlaywrightOptions { AllowedHosts = hosts });

    [Fact]
    public async Task A_connection_without_credentials_reaches_nothing()
    {
        using var page = LocalPage.Start("proxied");
        await using var proxy = BrowserProxy.Start();

        using var client = ClientThrough(proxy, credentials: null);
        using var response = await client.GetAsync(page.Url);

        Assert.Equal(HttpStatusCode.ProxyAuthenticationRequired, response.StatusCode);
    }

    [Fact]
    public async Task A_registered_context_reaches_an_allowed_host()
    {
        using var page = LocalPage.Start("proxied");
        await using var proxy = BrowserProxy.Start();
        using var registration = proxy.Register(Policy($"127.0.0.1:{page.Port}"));

        using var client = ClientThrough(proxy, new NetworkCredential(registration.Username, registration.Password));
        var body = await client.GetStringAsync(page.Url);

        Assert.Contains("proxied", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_registered_context_is_refused_a_host_its_policy_does_not_allow()
    {
        using var page = LocalPage.Start("proxied");
        await using var proxy = BrowserProxy.Start();
        using var registration = proxy.Register(Policy("example.com"));

        using var client = ClientThrough(proxy, new NetworkCredential(registration.Username, registration.Password));

        // Reset rather than answered, so a browser reports a network error instead of a page.
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(page.Url));
    }

    [Fact]
    public async Task A_port_outside_the_sandboxs_tcp_ports_is_refused_even_for_an_allowed_host()
    {
        using var page = LocalPage.Start("proxied");
        await using var proxy = BrowserProxy.Start(allowedPorts: [1]);
        using var registration = proxy.Register(Policy($"127.0.0.1:{page.Port}"));

        using var client = ClientThrough(proxy, new NetworkCredential(registration.Username, registration.Password));

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(page.Url));
    }

    [Fact]
    public async Task Each_context_is_held_to_its_own_policy()
    {
        using var page = LocalPage.Start("proxied");
        await using var proxy = BrowserProxy.Start();
        using var allowed = proxy.Register(Policy($"127.0.0.1:{page.Port}"));
        using var refused = proxy.Register(Policy("example.com"));

        using var first  = ClientThrough(proxy, new NetworkCredential(allowed.Username, allowed.Password));
        using var second = ClientThrough(proxy, new NetworkCredential(refused.Username, refused.Password));

        Assert.Equal(HttpStatusCode.OK, (await first.GetAsync(page.Url)).StatusCode);
        await Assert.ThrowsAsync<HttpRequestException>(() => second.GetAsync(page.Url));
    }

    [Fact]
    public async Task Withdrawn_credentials_reach_nothing()
    {
        using var page = LocalPage.Start("proxied");
        await using var proxy = BrowserProxy.Start();
        var registration = proxy.Register(Policy($"127.0.0.1:{page.Port}"));

        registration.Dispose();

        using var client = ClientThrough(proxy, new NetworkCredential(registration.Username, registration.Password));
        using var response = await client.GetAsync(page.Url);

        Assert.Equal(HttpStatusCode.ProxyAuthenticationRequired, response.StatusCode);
    }

    [Fact]
    public async Task A_wrong_password_reaches_nothing()
    {
        using var page = LocalPage.Start("proxied");
        await using var proxy = BrowserProxy.Start();
        using var registration = proxy.Register(Policy($"127.0.0.1:{page.Port}"));

        using var client = ClientThrough(proxy, new NetworkCredential(registration.Username, "not-the-password"));
        using var response = await client.GetAsync(page.Url);

        Assert.Equal(HttpStatusCode.ProxyAuthenticationRequired, response.StatusCode);
    }

    [Fact]
    public async Task A_star_does_not_reach_this_machine()
    {
        using var page = LocalPage.Start("proxied");
        await using var proxy = BrowserProxy.Start();
        using var registration = proxy.Register(Policy("*"));

        using var client = ClientThrough(proxy, new NetworkCredential(registration.Username, registration.Password));

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(page.Url));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync($"http://2130706433:{page.Port}/"));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync($"http://[::ffff:127.0.0.1]:{page.Port}/"));
    }

    [Fact]
    public async Task Localhost_listed_by_name_is_resolved_and_reached_at_the_address_checked()
    {
        using var page = LocalPage.Start("by name");
        await using var proxy = BrowserProxy.Start();
        using var registration = proxy.Register(Policy($"localhost:{page.Port}"));

        using var client = ClientThrough(proxy, new NetworkCredential(registration.Username, registration.Password));
        using var response = await client.GetAsync($"http://localhost:{page.Port}/");

        // The page's own server answered: the listener is bound to the prefix 127.0.0.1, so it
        // turns away the Host header `localhost` with its 404 - the proxy neither refused (a reset)
        // nor failed to connect (502).
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("Microsoft-NetCore", string.Join(",", response.Headers.Server), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_name_resolving_to_this_machine_under_a_wildcard_is_refused()
    {
        await using var proxy = BrowserProxy.Start();

        Assert.Null(await proxy.ResolveAsync("localhost", "http://localhost/", Policy("*.localhost")));
        Assert.NotNull(await proxy.ResolveAsync("localhost", "http://localhost/", Policy("localhost")));
        Assert.Null(await proxy.ResolveAsync("169.254.169.254.", "http://169.254.169.254./", Policy("*")));
    }

    [Theory]
    [InlineData("169.254.169.254:80")]
    [InlineData("169.254.169.254.:80")]
    [InlineData("[::ffff:169.254.169.254]:80")]
    [InlineData("[::ffff:a9fe:a9fe]:443")]
    [InlineData("0:80")]
    public async Task A_tunnel_to_a_denied_address_is_refused_however_it_is_spelled(string authority)
    {
        await using var proxy = BrowserProxy.Start();
        using var registration = proxy.Register(new NavigationPolicy(new PlaywrightOptions
        {
            AllowedHosts = ["*"],
            DeniedHosts = ["169.254.169.254"],
        }));

        using var socket = new System.Net.Sockets.TcpClient();
        await socket.ConnectAsync(IPAddress.Loopback, proxy.Port);

        var stream = socket.GetStream();
        var credentials = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{registration.Username}:{registration.Password}"));
        var request = $"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\nProxy-Authorization: Basic {credentials}\r\n\r\n";

        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(request));

        var buffer = new byte[512];
        var read = await stream.ReadAsync(buffer);
        var answer = System.Text.Encoding.ASCII.GetString(buffer, 0, read);

        Assert.StartsWith("HTTP/1.1 403", answer, StringComparison.Ordinal);
    }
}
