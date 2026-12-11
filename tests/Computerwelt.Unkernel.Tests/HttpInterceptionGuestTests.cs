// HTTP interception with a booted guest: header injection over HTTP and HTTPS,
// the CA the guest is given to trust, the secret absent from the guest, and
// snapshots. Every server is on this host's loopback.
using System.Security.Cryptography.X509Certificates;
using Computerwelt.Emulation.Bash;
using Computerwelt.Unkernel.Network;

namespace Computerwelt.Unkernel.Tests;

public sealed class InterceptedSandbox : IAsyncLifetime
{
    public const string Secret = "s3cret-7d2f";

    public EchoUpstream Plain { get; } = new();
    public EchoUpstream Tls { get; } = new(TestPki.Pair.Value.Server);

    /// <summary>Host-supplied, so a sandbox built from other options with it may restore this one's snapshots.</summary>
    public X509Certificate2 CA { get; } = HttpInterceptionOptions.CreateCertificateAuthority("interception guest test CA", TimeSpan.FromDays(30));

    public List<string> Log { get; } = [];
    public List<HttpAuditRecord> Audit { get; } = [];
    public NetworkOptions Network { get; private set; } = null!;
    public LinuxSandbox Linux { get; private set; } = null!;

    public NetworkOptions NetworkWith(X509Certificate2 ca)
    {
        int plain = Plain.Port, tls = Tls.Port;
        return new NetworkOptions
        {
            Hosts = new Dictionary<string, string> { ["upstream.test"] = "127.0.0.1", ["other.test"] = "127.0.0.1", ["open.test"] = "127.0.0.1" },
            // open.test is allowed, with no interception rule naming it.
            Policy = i => ValueTask.FromResult(i.Name is "upstream.test" or "other.test" or "open.test"
                ? i.Transport == NetTransport.Dns ? NetPolicyVerdict.Allow : NetPolicyVerdict.RouteTo(null, i.Port == 443 ? tls : plain)
                : NetPolicyVerdict.Refuse),
            HttpInterception = new HttpInterceptionOptions
            {
                CertificateAuthority = ca,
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
                        SetHeaders = [new HttpHeaderValue("Authorization", HttpSecret.FromProvider(() => Secret), "Bearer ")],
                    },
                    new HttpRule { Name = "tag", Scheme = "http", Host = "upstream.test", AddHeaders = [new HttpHeaderValue("X-Sandbox", "guest-1")] },
                    new HttpRule { Name = "no-admin", Action = HttpRuleAction.Deny, Host = "*.test", Path = "/admin" },
                ],
            },
        };
    }

    public async Task InitializeAsync()
    {
        Network = NetworkWith(CA);
        Linux = LinuxSandbox.CreateBuilder()
            .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(120), MaxOutputBytes = 1 << 20 })
            .WithLog(m => { lock (Log) Log.Add(m); })
            .WithNetwork(Network)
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

public class HttpInterceptionGuestTests(InterceptedSandbox fixture) : IClassFixture<InterceptedSandbox>
{
    const string Secret = InterceptedSandbox.Secret;
    LinuxSandbox Linux => fixture.Linux;

    // The base image's busybox wget does not validate certificates and refuses
    // https without this flag; the host-side tests validate the leaf against the CA.
    const string Wget = "wget -q --no-check-certificate -O -";

    async Task<string> Run(string script)
    {
        ExecResult r = await Linux.ExecAsync(script);
        return r.Stdout.ToString() + r.Stderr.ToString();
    }

    [Fact]
    public async Task Http_ToTheNamedHost_GetsTheHeader()
    {
        ExecResult r = await Linux.ExecAsync("wget -q -O - http://upstream.test/echo");
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("X-Sandbox: guest-1\r\n", r.Stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Https_ToTheNamedHost_GetsTheSecret_TheGuestSeesOnlyTheVerdict()
    {
        ExecResult r = await Linux.ExecAsync($"{Wget} https://upstream.test/api/check");
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("headers=host,user-agent,accept,connection,authorization\nauthorization=valid\n", r.Stdout.ToString());
        Assert.Contains(fixture.Audit, static a => a.Rule == "token" && a.Scheme == "https" && a.Action == "allow");
    }

    [Fact]
    public async Task Https_AnUpstreamThatEchoes_HandsTheSecretBack()
    {
        // The documented caveat: an origin that reflects request headers shows the guest the secret.
        string o = await Run($"{Wget} https://upstream.test/api/echo");
        Assert.Contains("Authorization: Bearer " + Secret, o, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnotherHost_OrAnotherPath_GetsNoHeader()
    {
        string o = await Run($"{Wget} https://open.test/api/check; {Wget} https://upstream.test/other/check; wget -q -O - http://open.test/echo");
        Assert.Equal(2, o.Split("authorization=absent").Length - 1);
        Assert.DoesNotContain("X-Sandbox", o, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHostThatIsNotTheSni_Is421_AndReachesNoUpstream()
    {
        int before = fixture.Tls.Heads.Count;
        string o = await Run($"{Wget.Replace("-q ", "", StringComparison.Ordinal)} --header 'Host: upstream.test' https://other.test/api/check; echo rc=$?");
        Assert.Contains("421", o, StringComparison.Ordinal);
        Assert.Contains("rc=1", o, StringComparison.Ordinal);
        Assert.Equal(before, fixture.Tls.Heads.Count);
    }

    [Fact]
    public async Task ADenyRule_AnswersInTheGuest()
    {
        string o = await Run("wget -O - http://open.test/admin/x 2>&1; echo rc=$?; printf 'GET /admin/x HTTP/1.1\\r\\nHost: open.test\\r\\nConnection: close\\r\\n\\r\\n' | nc open.test 80");
        Assert.Contains("403 Forbidden", o, StringComparison.Ordinal);
        Assert.Contains("X-Sandbox-Policy: deny\r\n", o, StringComparison.Ordinal);
        Assert.Contains("blocked by the sandbox HTTP policy", o, StringComparison.Ordinal);
        Assert.Contains("rc=1", o, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheGuest_TrustsTheCa_AndNeverHoldsTheSecret_OrTheKey()
    {
        string pem = HttpInterceptionState.Of(fixture.Network.HttpInterception!).Authority.Pem;
        ExecResult r = await Linux.ExecAsync("cat /etc/ssl/certs/ca-certificates.crt");
        Assert.Equal(pem.Trim(), r.Stdout.ToString().Trim());
        r = await Linux.ExecAsync("env | grep -E '^(SSL_CERT_FILE|REQUESTS_CA_BUNDLE|CURL_CA_BUNDLE|NODE_EXTRA_CA_CERTS)=' | sort");
        Assert.Equal("CURL_CA_BUNDLE=/etc/ssl/certs/ca-certificates.crt\nNODE_EXTRA_CA_CERTS=/etc/computerwelt/http-proxy-ca.pem\n"
            + "REQUESTS_CA_BUNDLE=/etc/ssl/certs/ca-certificates.crt\nSSL_CERT_FILE=/etc/ssl/certs/ca-certificates.crt\n", r.Stdout.ToString());

        // After a request that carried it: nowhere in the environment or the file system.
        await Linux.ExecAsync($"{Wget} https://upstream.test/api/check >/dev/null");
        r = await Linux.ExecAsync($"env | grep -c {Secret}; grep -rIl -e {Secret} -e 'PRIVATE KEY' / --exclude-dir=proc --exclude-dir=sys 2>/dev/null; echo done");
        Assert.Equal("0\ndone\n", r.Stdout.ToString());
    }

    [Fact]
    public async Task ASnapshot_KeepsTheCa_AFork_InterceptsAgain_AndAnotherCa_IsRefused()
    {
        KernelSnapshot snap = await Linux.SnapshotAsync();
        Assert.Equal(HttpInterceptionState.Of(fixture.Network.HttpInterception!).Authority.Sha256, snap.Devices["network"]!["httpCa"]!.GetValue<string>());

        // Other options (as another process would build them) with the same CA: the restore goes on.
        await using (LinuxSandbox restored = LinuxSandbox.CreateBuilder()
            .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(120) })
            .WithNetwork(fixture.NetworkWith(fixture.CA))
            .FromSnapshot(snap)
            .Build())
        {
            ExecResult r = await restored.ExecAsync($"{Wget} https://upstream.test/api/check; echo $SSL_CERT_FILE; grep -c BEGIN /etc/ssl/certs/ca-certificates.crt");
            Assert.Equal("headers=host,user-agent,accept,connection,authorization\nauthorization=valid\n/etc/ssl/certs/ca-certificates.crt\n1\n", r.Stdout.ToString());
        }

        using X509Certificate2 other = HttpInterceptionOptions.CreateCertificateAuthority("another CA", TimeSpan.FromDays(1));
        using var k = new Kernel(new KernelOptions { Network = fixture.NetworkWith(other), Restore = snap, Log = _ => { } });
        SnapshotException e = Assert.Throws<SnapshotException>(() => { _ = k.BootAsync(); });
        Assert.Equal("snapshot: the snapshot's guest trusts another HTTP interception CA than this machine's (HttpInterceptionOptions.CertificateAuthority)", e.Message);
    }
}
