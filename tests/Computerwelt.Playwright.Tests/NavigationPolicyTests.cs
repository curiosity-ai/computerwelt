using Xunit;

namespace Computerwelt.Playwright.Tests;

/// <summary>
/// What the browser may reach, decided without a browser.
/// </summary>
/// <remarks>
/// The policy is the security boundary of this package, so it is tested on its own rather
/// than only through a page: these cases run in microseconds and cover the shapes that a
/// scenario test would never think to type.
/// </remarks>
public sealed class NavigationPolicyTests
{
    private static NavigationPolicy Policy(params string[] hosts) =>
        new(new PlaywrightOptions { AllowedHosts = hosts });

    [Fact]
    public void Nothing_is_reachable_by_default()
    {
        var policy = Policy();

        Assert.True(policy.IsClosed);
        Assert.False(policy.IsAllowed("https://example.com/"));
        Assert.Contains("AllowedHosts", policy.Refusal("https://example.com/"), StringComparison.Ordinal);
    }

    [Fact]
    public void An_allowed_host_is_reachable_over_http_and_https()
    {
        var policy = Policy("example.com");

        Assert.True(policy.IsAllowed("https://example.com/page"));
        Assert.True(policy.IsAllowed("http://example.com/page"));
        Assert.False(policy.IsAllowed("https://evil.com/page"));
    }

    [Fact]
    public void A_host_does_not_allow_its_subdomains()
    {
        var policy = Policy("example.com");

        // The bare name is exact. `a.example.com` is a different server and often a
        // different owner, so it has to be asked for.
        Assert.False(policy.IsAllowed("https://a.example.com/"));
    }

    [Fact]
    public void A_wildcard_allows_the_domain_and_its_subdomains()
    {
        var policy = Policy("*.example.com");

        Assert.True(policy.IsAllowed("https://a.example.com/"));
        Assert.True(policy.IsAllowed("https://deep.a.example.com/"));
        Assert.True(policy.IsAllowed("https://example.com/"));
        Assert.False(policy.IsAllowed("https://notexample.com/"));
    }

    [Fact]
    public void A_suffix_that_is_not_a_label_boundary_does_not_match()
    {
        var policy = Policy("*.example.com");

        // `evil-example.com` ends with the same letters and is not a subdomain of anything.
        Assert.False(policy.IsAllowed("https://evilexample.com/"));
    }

    [Fact]
    public void A_port_in_the_pattern_pins_the_port()
    {
        var policy = Policy("localhost:8080");

        Assert.True(policy.IsAllowed("http://localhost:8080/app"));
        Assert.False(policy.IsAllowed("http://localhost:9090/app"));
    }

    [Fact]
    public void A_pattern_without_a_port_allows_any_port()
    {
        var policy = Policy("localhost");

        Assert.True(policy.IsAllowed("http://localhost:8080/"));
        Assert.True(policy.IsAllowed("http://localhost/"));
    }

    [Fact]
    public void A_star_allows_every_host()
    {
        var policy = Policy("*");

        Assert.False(policy.IsClosed);
        Assert.True(policy.IsAllowed("https://anything.example/"));
    }

    [Fact]
    public void The_file_scheme_is_refused_even_with_a_star()
    {
        var policy = Policy("*");

        // The one that matters: `file:` would hand the browser the host's disk, which
        // nothing else in this sandbox can reach.
        Assert.False(policy.IsAllowed("file:///etc/passwd"));
        Assert.False(policy.IsAllowed("file://localhost/etc/passwd"));
    }

    [Fact]
    public void Schemes_outside_the_list_are_refused()
    {
        var policy = Policy("*");

        Assert.False(policy.IsAllowed("ftp://example.com/x"));
        Assert.False(policy.IsAllowed("chrome://settings"));
        Assert.False(policy.IsAllowed("javascript:alert(1)"));
    }

    [Fact]
    public void Content_bearing_urls_need_no_host()
    {
        var policy = Policy();

        // `data:` and `about:blank` name no server, so a closed policy still allows them —
        // which is what makes `set_content` and a blank page usable with no allowlist.
        Assert.True(policy.IsAllowed("about:blank"));
        Assert.True(policy.IsAllowed("data:text/html,<p>hi</p>"));
    }

    [Fact]
    public void Something_that_will_not_parse_is_refused()
    {
        var policy = Policy("*");

        Assert.False(policy.IsAllowed("not a url"));
        Assert.False(policy.IsAllowed(string.Empty));
        Assert.False(policy.IsAllowed(null));
    }

    [Fact]
    public void Matching_ignores_case_in_the_host()
    {
        var policy = Policy("Example.COM");

        Assert.True(policy.IsAllowed("https://EXAMPLE.com/"));
    }

    [Fact]
    public void A_denied_host_is_refused_even_when_everything_is_allowed()
    {
        var policy = new NavigationPolicy(new PlaywrightOptions { AllowedHosts = ["*"], DeniedHosts = ["*.secret.example", "blocked.test:8443"] });

        Assert.False(policy.IsAllowed("https://secret.example/"));
        Assert.False(policy.IsAllowed("https://api.secret.example/v1"));
        Assert.False(policy.IsAllowed("https://blocked.test:8443/"));
        Assert.True(policy.IsAllowed("https://blocked.test/"));
        Assert.True(policy.IsAllowed("https://example.com/"));
        Assert.True(policy.IsAllowed("data:text/plain,hi"));
        Assert.Contains("DeniedHosts", policy.Refusal("https://api.secret.example/"), StringComparison.Ordinal);
        Assert.Contains("AllowedHosts", new NavigationPolicy(new PlaywrightOptions { AllowedHosts = ["a.test"] }).Refusal("https://b.test/"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_denied_host_wins_over_an_exact_allow()
    {
        var policy = new NavigationPolicy(new PlaywrightOptions { AllowedHosts = ["secret.example"], DeniedHosts = ["secret.example"] });

        Assert.False(policy.IsAllowed("https://secret.example/"));
    }

    private static NavigationPolicy Policy(string[] allowed, string[] denied) =>
        new(new PlaywrightOptions { AllowedHosts = allowed, DeniedHosts = denied });

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://169.254.169.254./latest/meta-data/")]
    [InlineData("http://[::ffff:169.254.169.254]/")]
    [InlineData("http://[::ffff:a9fe:a9fe]/")]
    [InlineData("http://2852039166/")]
    [InlineData("http://0xa9.0xfe.0xa9.0xfe/")]
    public void A_denied_address_is_refused_however_it_is_spelled(string url)
    {
        var policy = Policy(["*"], ["169.254.169.254"]);

        Assert.False(policy.IsAllowed(url));
        Assert.Contains("DeniedHosts", policy.Refusal(url), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://0/")]
    [InlineData("http://0.0.0.0/")]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://2130706433/")]
    [InlineData("http://127.1/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://[::]/")]
    [InlineData("http://[::ffff:127.0.0.1]/")]
    [InlineData("http://169.254.169.254/")]
    [InlineData("http://[fe80::1]/")]
    [InlineData("http://224.0.0.1/")]
    [InlineData("http://localhost/")]
    [InlineData("http://api.localhost/")]
    [InlineData("http://localhost./")]
    [InlineData("http://10.0.0.1/")]
    [InlineData("http://192.168.1.1/")]
    [InlineData("http://172.16.0.1/")]
    [InlineData("http://[fd00::1]/")]
    public void A_star_means_the_public_internet_and_not_this_machine_or_its_network(string url)
    {
        var policy = Policy("*");

        Assert.False(policy.IsAllowed(url));
        Assert.Contains("wildcard", policy.Refusal(url), StringComparison.Ordinal);
    }

    [Fact]
    public void A_star_still_allows_public_addresses_and_names()
    {
        var policy = Policy("*");

        Assert.True(policy.IsAllowed("http://93.184.215.14/"));
        Assert.True(policy.IsAllowed("http://[2606:2800:21f:cb07:6820:80da:af6b:8b2c]/"));
        Assert.True(policy.IsAllowed("https://example.com./"));
    }

    [Fact]
    public void An_internal_address_is_reachable_when_the_host_names_it()
    {
        Assert.True(Policy("127.0.0.1:8080").IsAllowed("http://127.0.0.1:8080/"));
        Assert.True(Policy("127.0.0.1").IsAllowed("http://2130706433/"));
        Assert.True(Policy("[::1]:8080").IsAllowed("http://[::1]:8080/"));
        Assert.True(Policy("::1").IsAllowed("http://[::1]:9000/"));
        Assert.True(Policy("10.0.0.1").IsAllowed("http://10.0.0.1/"));
        Assert.True(Policy("localhost").IsAllowed("http://localhost./"));
        Assert.False(Policy("[::1]:8080").IsAllowed("http://[::1]:9090/"));
    }

    [Fact]
    public void A_suffix_wildcard_never_names_an_address_range()
    {
        Assert.False(Policy("*.254.169.254").IsAllowed("http://169.254.169.254/"));
        Assert.False(Policy("*.0.0.1").IsAllowed("http://127.0.0.1/"));
    }

    [Fact]
    public void Every_address_a_name_resolves_to_is_held_to_the_rules()
    {
        var url = "https://metadata.attacker.example/";
        var metadata = System.Net.IPAddress.Parse("169.254.169.254");
        var loopback = System.Net.IPAddress.Loopback;
        var mapped = System.Net.IPAddress.Parse("::ffff:169.254.169.254");
        var internalAddress = System.Net.IPAddress.Parse("10.1.2.3");
        var publicAddress = System.Net.IPAddress.Parse("93.184.215.14");

        // "*" is the public internet: a name pointing inside is refused, whatever its spelling.
        Assert.True(Policy("*").AllowsConnection(url, publicAddress));
        Assert.False(Policy("*").AllowsConnection(url, metadata));
        Assert.False(Policy("*").AllowsConnection(url, mapped));
        Assert.False(Policy("*").AllowsConnection(url, loopback));
        Assert.False(Policy("*").AllowsConnection(url, internalAddress));

        // A name the host listed may lead to its private network; never to this machine or to
        // link-local, which the name's owner and not the host decides.
        Assert.True(Policy("*.attacker.example").AllowsConnection(url, internalAddress));
        Assert.True(Policy("metadata.attacker.example").AllowsConnection(url, internalAddress));
        Assert.False(Policy("metadata.attacker.example").AllowsConnection(url, metadata));
        Assert.False(Policy("*.attacker.example").AllowsConnection(url, loopback));

        // localhost by name, and an address written out, are the host's own choice.
        Assert.True(Policy("localhost").AllowsConnection("http://localhost:8080/", loopback));
        Assert.True(Policy("localhost").AllowsConnection("http://localhost:8080/", System.Net.IPAddress.IPv6Loopback));
        Assert.True(Policy("127.0.0.1").AllowsConnection("http://127.0.0.1/", loopback));

        // A denied address is denied by the address too, not only by the name it was reached by.
        Assert.False(Policy(["*.example.com"], ["10.0.0.5"]).AllowsConnection("https://a.example.com/", System.Net.IPAddress.Parse("10.0.0.5")));
        Assert.True(Policy(["*.example.com"], ["10.0.0.5"]).AllowsConnection("https://a.example.com/", System.Net.IPAddress.Parse("10.0.0.6")));
    }
}
