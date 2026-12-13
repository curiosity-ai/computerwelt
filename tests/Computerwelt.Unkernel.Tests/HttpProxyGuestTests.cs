// The explicit HTTP proxy with a booted guest: the variables programs get,
// busybox wget through http_proxy and https_proxy (CONNECT), the policy and
// rules applied to proxied requests. Every server is on this host's loopback.
// The base image has no HTTP/2 client; HTTP/2 is exercised host-side
// (Http2InterceptionTests).
using Computerwelt.Emulation.Bash;
using Computerwelt.Unkernel.Network;

namespace Computerwelt.Unkernel.Tests;

public sealed class ProxiedSandbox : IAsyncLifetime
{
    public const string Secret = "s3cret-7d2f";
    public const string ExplainedReason = "explained.test is not allowed in this sandbox; ask with: stage request-network explained.test";

    public EchoUpstream Plain { get; } = new();
    public EchoUpstream Tls { get; } = new(TestPki.Pair.Value.Server);
    public List<string> Log { get; } = [];
    public List<HttpAuditRecord> Audit { get; } = [];
    public List<NetPolicyInfo> Asked { get; } = [];
    public LinuxSandbox Linux { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        int plain = Plain.Port, tls = Tls.Port;
        var network = new NetworkOptions
        {
            Hosts = new Dictionary<string, string> { ["upstream.test"] = "127.0.0.1", ["other.test"] = "127.0.0.1" },
            Policy = i =>
            {
                lock (Asked) Asked.Add(i);
                return ValueTask.FromResult(i.Name is "upstream.test" or "other.test"
                    ? i.Transport == NetTransport.Dns ? NetPolicyVerdict.Allow : NetPolicyVerdict.RouteTo(null, i.Port == 443 ? tls : plain)
                    : i.Name == "explained.test" ? NetPolicyVerdict.RefuseBecause(ExplainedReason)
                    : NetPolicyVerdict.Refuse);
            },
            HttpInterception = new HttpInterceptionOptions
            {
                ExplicitProxy = true,
                Http2 = true,
                UpstreamRoots = [TestPki.Pair.Value.Root],
                Audit = r =>
                {
                    lock (Audit) Audit.Add(r);
                },
                Rules =
                [
                    new HttpRule
                    {
                        Name = "token",
                        Scheme = "https",
                        Host = "upstream.test",
                        Path = "/api/",
                        SetHeaders = [new HttpHeaderValue("Authorization", HttpSecret.FromValue(Secret), "Bearer ")],
                    },
                    new HttpRule { Name = "tag", Scheme = "http", Host = "upstream.test", AddHeaders = [new HttpHeaderValue("X-Sandbox", "guest-1")] },
                    new HttpRule { Name = "no-admin", Action = HttpRuleAction.Deny, Host = "*.test", Path = "/admin" },
                ],
            },
        };
        Linux = LinuxSandbox.CreateBuilder()
            .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(120), MaxOutputBytes = 1 << 20 })
            .WithLog(m => { lock (Log) Log.Add(m); })
            .WithNetwork(network)
            .Build();
        await Linux.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await Linux.DisposeAsync();
        Plain.Dispose();
        Tls.Dispose();
    }
}

public class HttpProxyGuestTests(ProxiedSandbox fixture) : IClassFixture<ProxiedSandbox>
{
    LinuxSandbox Linux => fixture.Linux;

    async Task<string> Run(string script)
    {
        ExecResult r = await Linux.ExecAsync(script);
        return r.Stdout.ToString() + r.Stderr.ToString();
    }

    [Fact]
    public async Task Programs_GetTheProxyVariables()
    {
        ExecResult r = await Linux.ExecAsync("env | grep -i _proxy= | sort");
        Assert.Equal("HTTPS_PROXY=http://10.0.2.3:3128\nHTTP_PROXY=http://10.0.2.3:3128\nNO_PROXY=localhost,127.0.0.1,::1,10.0.2.2,10.0.2.3\n"
            + "http_proxy=http://10.0.2.3:3128\nhttps_proxy=http://10.0.2.3:3128\nno_proxy=localhost,127.0.0.1,::1,10.0.2.2,10.0.2.3\n", r.Stdout.ToString());
    }

    [Fact]
    public async Task Wget_ThroughHttpProxy_IsDecidedAndEdited()
    {
        string o = await Run("wget -q -O - http://upstream.test/echo");
        Assert.StartsWith("GET /echo HTTP/1.1\r\n", o, StringComparison.Ordinal);
        Assert.Contains("X-Sandbox: guest-1\r\n", o, StringComparison.Ordinal);
        Assert.DoesNotContain("Proxy-", o, StringComparison.OrdinalIgnoreCase);
        lock (fixture.Asked) Assert.Contains(fixture.Asked, static i => i.ViaProxy && i.Name == "upstream.test" && i.Port == 80);
    }

    [Fact]
    public async Task Wget_ThroughHttpsProxy_GetsTheSecret()
    {
        ExecResult r = await Linux.ExecAsync("wget -q --no-check-certificate -O - https://upstream.test/api/check");
        Assert.Equal(0, r.ExitCode);
        Assert.EndsWith("authorization=valid\n", r.Stdout.ToString(), StringComparison.Ordinal);
        // busybox sends https:// in absolute form to a proxy (no CONNECT): TLS upstream is the proxy's.
        lock (fixture.Asked) Assert.Contains(fixture.Asked, static i => i.ViaProxy && i.Name == "upstream.test" && i.Port == 443 && i.Protocol == SniffProtocol.Tls);
    }

    [Fact]
    public async Task AHostThePolicyRefuses_Is403_ThroughTheProxy()
    {
        string o = await Run("wget -O - http://refused.test/ 2>&1; echo rc=$?; wget --no-check-certificate -O - https://refused.test/ 2>&1; echo rc=$?");
        Assert.Equal(2, o.Split("403").Length - 1);
        Assert.Equal(2, o.Split("rc=1").Length - 1);
    }

    [Fact]
    public async Task ARefusalWithAReason_ReachesTheProgram_ThroughTheProxy()
    {
        // busybox wget prints the status line it was refused with, for http (absolute form) and https (CONNECT).
        string o = await Run("wget -O - http://explained.test/ 2>&1; echo rc=$?; wget --no-check-certificate -O - https://explained.test/ 2>&1; echo rc=$?");
        Assert.Equal(2, o.Split(ProxiedSandbox.ExplainedReason).Length - 1);
        Assert.Equal(2, o.Split("rc=1").Length - 1);
    }

    [Fact]
    public async Task ADenyRule_AnswersThroughTheProxy_AndDirectConnectionsStillWork()
    {
        string o = await Run("wget -O - http://other.test/admin/x 2>&1; echo rc=$?; env -u http_proxy -u HTTP_PROXY wget -q -O - http://upstream.test/echo");
        Assert.Contains("403 Forbidden", o, StringComparison.Ordinal);
        Assert.Contains("rc=1", o, StringComparison.Ordinal);
        Assert.Contains("X-Sandbox: guest-1\r\n", o, StringComparison.Ordinal);
    }
}
