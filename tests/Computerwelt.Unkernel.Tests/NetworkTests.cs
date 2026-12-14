using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Computerwelt.Emulation.Bash;
using Computerwelt.Unkernel.Network;

namespace Computerwelt.Unkernel.Tests;

/// <summary>
/// A booted machine with a network, and the host's servers it may (or may not) reach, all
/// on this host's loopback: nothing here leaves the machine.
/// </summary>
public sealed class NetworkedSandbox : IAsyncLifetime
{
    public const int DownloadBytes = 8 << 20;

    readonly List<TcpListener> _listeners = [];
    UdpClient? _udp;
    readonly CancellationTokenSource _stop = new();

    public byte[] Download { get; } = new byte[DownloadBytes];

    /// <summary>Sends <see cref="Download"/>, then half-closes.</summary>
    public int DownloadPort { get; private set; }

    /// <summary>Reads to end of file, then answers "BYTES SHA256".</summary>
    public int UploadPort { get; private set; }

    /// <summary>A plain HTTP/1.0 server answering "hello from host".</summary>
    public int HttpPort { get; private set; }

    /// <summary>A server no policy allows: it counts the connections that reach it.</summary>
    public int ForbiddenPort { get; private set; }

    public int ForbiddenAccepts;

    /// <summary>A UDP echo: "pong:" and the datagram.</summary>
    public int UdpPort { get; private set; }

    public LinuxSandbox Linux { get; private set; } = null!;

    public List<string> Log { get; } = [];

    int Listen(Func<TcpClient, Task> serve)
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        _listeners.Add(l);
        _ = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient c;
                try
                {
                    c = await l.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception)
                {
                    return;
                }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using (c) await serve(c);
                    }
                    catch (IOException)
                    {
                    }
                    catch (SocketException)
                    {
                    }
                });
            }
        });
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    public async Task InitializeAsync()
    {
        new Random(11).NextBytes(Download);
        DownloadPort = Listen(async c =>
        {
            NetworkStream s = c.GetStream();
            await s.WriteAsync(Download);
            c.Client.Shutdown(SocketShutdown.Send);
            _ = await s.ReadAsync(new byte[1]);
        });
        UploadPort = Listen(async c =>
        {
            NetworkStream s = c.GetStream();
            using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long n = 0;
            var buf = new byte[1 << 16];
            int k;
            while ((k = await s.ReadAsync(buf)) > 0)
            {
                h.AppendData(buf, 0, k);
                n += k;
            }
            await s.WriteAsync(Encoding.ASCII.GetBytes($"{n} {Convert.ToHexStringLower(h.GetHashAndReset())}\n"));
        });
        HttpPort = Listen(async c =>
        {
            NetworkStream s = c.GetStream();
            _ = await s.ReadAsync(new byte[8192]);
            byte[] body = Encoding.ASCII.GetBytes("hello from host\n");
            await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.0 200 OK\r\nContent-Length: {body.Length}\r\n\r\n"));
            await s.WriteAsync(body);
        });
        ForbiddenPort = Listen(c =>
        {
            Interlocked.Increment(ref ForbiddenAccepts);
            return Task.CompletedTask;
        });
        _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        UdpPort = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        _ = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    UdpReceiveResult m = await _udp.ReceiveAsync(_stop.Token);
                    await _udp.SendAsync(Encoding.ASCII.GetBytes("pong:" + Encoding.ASCII.GetString(m.Buffer)), m.RemoteEndPoint);
                }
                catch (Exception)
                {
                    return;
                }
            }
        });

        int httpPort = HttpPort;
        Linux = LinuxSandbox.CreateBuilder()
            .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(120), MaxOutputBytes = 1 << 20 })
            .WithLog(m => { lock (Log) Log.Add(m); })
            .WithNetwork(new NetworkOptions
            {
                AllowedHosts = ["db.test", $"127.0.0.1:{UdpPort}"],
                HostLoopback = true,
                Hosts = new Dictionary<string, string>
                {
                    ["db.test"] = "127.0.0.1",
                    ["web.test"] = "127.0.0.1",
                    ["plain.test"] = "127.0.0.1",
                    ["blocked.test"] = "127.0.0.1",
                },
                HttpRoutes = new Dictionary<string, HttpMessageHandler> { ["api.test"] = new EchoHandler() },
                // web.test: resolves, and its HTTP goes to the host's server (by the sniffed Host).
                // plain.test: resolves, and nothing more. api.test: the handler above.
                Policy = i => ValueTask.FromResult(i.Name switch
                {
                    "web.test" => i.Transport == NetTransport.Dns ? NetPolicyVerdict.Allow : NetPolicyVerdict.RouteTo(null, httpPort),
                    "plain.test" => i.Transport == NetTransport.Dns,
                    "api.test" => true,
                    _ => NetPolicyVerdict.Refuse,
                }),
            })
            .Build();
        await Linux.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await Linux.DisposeAsync();
        _stop.Cancel();
        foreach (TcpListener l in _listeners) l.Stop();
        _udp?.Dispose();
    }

    sealed class EchoHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(request.RequestUri!.AbsolutePath == "/missing" ? HttpStatusCode.NotFound : HttpStatusCode.OK)
            {
                Content = new StringContent($"{request.Method} {request.RequestUri}\n"),
            });
    }
}

public class NetworkTests(NetworkedSandbox fixture) : IClassFixture<NetworkedSandbox>
{
    LinuxSandbox Linux => fixture.Linux;

    static string Sha256(byte[] b) => Convert.ToHexStringLower(SHA256.HashData(b));

    [Fact]
    public async Task TheGuest_HasAnInterface_AnAddress_AndARoute()
    {
        ExecResult r = await Linux.ExecAsync("ip -4 -o addr show eth0; ip route; cat /etc/resolv.conf");
        Assert.Equal(0, r.ExitCode);
        string o = r.Stdout.ToString();
        Assert.Contains("inet 10.0.2.15/24", o, StringComparison.Ordinal);
        Assert.Contains("default via 10.0.2.2 dev eth0", o, StringComparison.Ordinal);
        Assert.Contains("nameserver 10.0.2.3", o, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheGateway_AnswersPing()
    {
        ExecResult r = await Linux.ExecAsync("ping -c 1 -W 5 10.0.2.2");
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("1 packets received", r.Stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dns_ResolvesAnAllowedName_AndNotAnotherOne()
    {
        ExecResult r = await Linux.ExecAsync("nslookup db.test");
        Assert.Equal(0, r.ExitCode);
        Assert.Matches(@"Address:\s+198\.51\.100\.\d+", r.Stdout.ToString());

        long refused = Linux.Kernel!.Network!.Stats.Refused;
        r = await Linux.ExecAsync("nslookup blocked.test; nslookup example.org");
        Assert.DoesNotMatch(@"Address:\s+198\.51\.100", r.Stdout.ToString());
        Assert.DoesNotContain("Name:", r.Stdout.ToString(), StringComparison.Ordinal);
        Assert.True(Linux.Kernel.Network.Stats.Refused >= refused + 2);
    }

    [Fact]
    public async Task Tcp_ToAnAllowedName_CarriesMegabytesBothWays()
    {
        ExecResult r = await Linux.ExecAsync($"nc db.test {fixture.DownloadPort} | sha256sum");
        Assert.Equal(0, r.ExitCode);
        Assert.Equal(Sha256(fixture.Download), r.Stdout.ToString().Split(' ')[0]);

        // The guest half-closes after its data; the server answers only then.
        r = await Linux.ExecAsync($"head -c 5000000 /dev/urandom > /tmp/up && sha256sum < /tmp/up && nc db.test {fixture.UploadPort} < /tmp/up");
        Assert.Equal(0, r.ExitCode);
        string[] lines = r.Stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Equal("5000000 " + lines[0].Split(' ')[0], lines[1]);
    }

    [Fact]
    public async Task Tcp_ToAHostNotAllowed_IsRefused_AndNeverReachesIt()
    {
        int before = fixture.ForbiddenAccepts;
        // An address no lookup gave, the gateway's loopback on a port not allowed, and the internet.
        ExecResult r = await Linux.ExecAsync(
            $"nc 198.51.100.1 {fixture.ForbiddenPort} </dev/null; echo $?; nc 10.0.2.2 {fixture.ForbiddenPort} </dev/null; echo $?; nc -w 5 192.0.2.1 81 </dev/null; echo $?");
        Assert.Equal("1\n1\n1\n", r.Stdout.ToString());
        Assert.Equal(before, fixture.ForbiddenAccepts);
    }

    [Fact]
    public async Task Http_IsDecidedByTheSniffedHost_AndGoesWhereThePolicySays()
    {
        ExecResult r = await Linux.ExecAsync("wget -q -O - http://web.test/");
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("hello from host\n", r.Stdout.ToString());
    }

    [Fact]
    public async Task Http_ToANameThePolicyRefuses_IsReset()
    {
        // plain.test resolves, but its connections are refused: accepted (port 80 is sniffed), then reset.
        ExecResult r = await Linux.ExecAsync("wget -q -O - http://plain.test/; echo rc=$?");
        Assert.Contains("rc=1", r.Stdout.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("hello", r.Stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HttpRoutes_AnswerFromTheHostsHandler()
    {
        ExecResult r = await Linux.ExecAsync("wget -q -O - 'http://api.test/a/b?c=d'");
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("GET http://api.test/a/b?c=d\n", r.Stdout.ToString());

        r = await Linux.ExecAsync("wget -q -O - http://api.test/missing; echo rc=$?");
        Assert.Contains("rc=1", r.Stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASnapshot_KeepsTheNetwork_AndAForkConnectsAfresh()
    {
        KernelSnapshot snap = await Linux.SnapshotAsync();
        Assert.Equal("{\"mac\":[82,84,0,18,52,86]}", snap.Devices["network"]!.ToJsonString());
        LinuxSandbox[] forks = Linux.Fork(snap, 1);
        await using LinuxSandbox fork = forks[0];
        ExecResult r = await fork.ExecAsync($"ip -4 -o addr show eth0; nc db.test {fixture.DownloadPort} | sha256sum");
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("inet 10.0.2.15/24", r.Stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains(Convert.ToHexStringLower(SHA256.HashData(fixture.Download)), r.Stdout.ToString(), StringComparison.Ordinal);

        Assert.Equal("snapshot: the snapshot has a network device, which this machine is not given", Refusal(snap, new KernelOptions()));
        Assert.Equal("snapshot: the network device has another MAC than in the snapshot",
            Refusal(snap, new KernelOptions { Network = new NetworkOptions { Mac = "52:54:00:12:34:57" } }));
    }

    static string Refusal(KernelSnapshot snap, KernelOptions options)
    {
        using var k = new Kernel(options with { Restore = snap, Log = _ => { } });
        try
        {
            _ = k.BootAsync();
        }
        catch (SnapshotException e)
        {
            return e.Message;
        }
        throw new Xunit.Sdk.XunitException("the restore was not refused");
    }

    [Fact]
    public async Task Udp_RoundTrips_ToAnAllowedPort()
    {
        ExecResult r = await Linux.ExecAsync($"echo hi | nc -u -w 3 10.0.2.2 {fixture.UdpPort}");
        Assert.Equal("pong:hi\n", r.Stdout.ToString());
    }
}

public class NetworkPolicyUnitTests
{
    [Theory]
    [InlineData("example.org", "example.org", 443, true)]
    [InlineData("example.org", "www.example.org", 443, false)]
    [InlineData("*.example.org", "www.example.org", 443, true)]
    [InlineData("*.example.org", "example.org", 80, true)]
    [InlineData("*.example.org", "badexample.org", 80, false)]
    [InlineData("example.org:443", "example.org", 443, true)]
    [InlineData("example.org:443", "example.org", 80, false)]
    [InlineData("Example.ORG.", "example.org", 80, true)]
    [InlineData("127.0.0.1:8080", "127.0.0.1", 8080, true)]
    [InlineData("127.0.0.1:8080", "127.0.0.1", 22, false)]
    [InlineData("*", "anything", 1, true)]
    public void AllowedHosts_Match(string pattern, string host, int port, bool expected) =>
        Assert.Equal(expected, new HostAllowList([pattern]).Matches(host, port));

    [Fact]
    public void AllowedHosts_Empty_AllowsNothing()
    {
        var list = new HostAllowList([]);
        Assert.True(list.IsEmpty);
        Assert.False(list.Allows(new NetPolicyInfo { Transport = NetTransport.Dns, Host = "example.org", Name = "example.org" }, true));
        Assert.False(list.Allows(new NetPolicyInfo { Transport = NetTransport.Tcp, Host = "1.2.3.4", Port = 443 }, true));
    }

    [Fact]
    public void ASniffedName_IsTheOnlyNameThatCounts_WhenConnectingByName()
    {
        var list = new HostAllowList(["allowed.org"]);
        // Looked up allowed.org, but the ClientHello names another host: that host is where the connection would go.
        var fronted = new NetPolicyInfo { Transport = NetTransport.Tcp, Host = "1.2.3.4", Port = 443, DnsName = "allowed.org", Name = "evil.org" };
        Assert.False(list.Allows(fronted, byName: true));
        Assert.True(list.Allows(fronted with { Name = "allowed.org" }, byName: true));
        // No name sniffed: the address goes, so the name it was looked up as counts.
        Assert.True(list.Allows(fronted with { Name = null }, byName: true));
    }

    /// <summary>Records where the policy sends connections, and refuses each.</summary>
    sealed class Recorder : INetBackend
    {
        public readonly List<NetEndpoint> Connects = [];

        public INetConnection Connect(NetEndpoint remote, INetConnectionEvents events)
        {
            lock (Connects) Connects.Add(remote);
            events.OnClose(NetPolicyBackend.RefusedError());
            return new Nothing();
        }

        public INetDatagramSocket? Udp(NetEndpoint remote, INetDatagramEvents events) => null;
        public Task<IReadOnlyList<string>> LookupAsync(string name, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>([]);
        public void Close() { }

        sealed class Nothing : INetConnection
        {
            public void Write(ReadOnlyMemory<byte> data) { }
            public void End() { }
            public void Destroy() { }
            public void Pause() { }
            public void Resume() { }
            public long Buffered => 0;
        }
    }

    sealed class Events : INetConnectionEvents
    {
        public readonly TaskCompletionSource<Exception?> Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void OnConnect() { }
        public void OnData(ReadOnlyMemory<byte> data) { }
        public void OnEnd() { }
        public void OnDrain() { }
        public void OnClose(Exception? error) => Closed.TrySetResult(error);
    }

    [Theory]
    [InlineData("127.0.0.1", false, null)]
    [InlineData("127.1", false, null)]
    [InlineData("2130706433", false, null)]
    [InlineData("0x7f000001", false, null)]
    [InlineData("10.0.2.2", false, null)]
    // "*" is the public internet: the gateway's loopback needs an entry naming it (AddressPolicyTests).
    [InlineData("10.0.2.2", true, null)]
    [InlineData("169.254.169.254", false, null)]
    [InlineData("192.168.0.1", false, null)]
    [InlineData("10.0.2.15", false, null)]
    [InlineData("0.0.0.0", false, null)]
    [InlineData("224.0.0.1", false, null)]
    [InlineData("93.184.215.14", false, "93.184.215.14")]
    [InlineData("example.org", false, "example.org")]
    public async Task ASniffedNameThatIsAnAddress_GetsTheStacksAddressRules(string name, bool hostLoopback, string? expected)
    {
        // With everything allowed, a Host header that is an address must not reach this host's loopback.
        var log = new List<string>();
        var loop = new NetLoop(m => { lock (log) log.Add(m); });
        var inner = new Recorder();
        var o = new NetworkOptions { AllowedHosts = ["*"], HostLoopback = hostLoopback };
        var b = new NetPolicyBackend(inner, o, loop, m => { lock (log) log.Add(m); }, new NetStats());
        var ev = new Events();
        loop.Post(() =>
        {
            INetConnection c = b.Connect(new NetEndpoint("203.0.113.9", 80), ev);
            c.Write(System.Text.Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: {name}\r\n\r\n"));
        });
        Exception? closed = await ev.Closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsType<SocketException>(closed);
        lock (inner.Connects)
        {
            if (expected is null) Assert.Empty(inner.Connects);
            else Assert.Equal([new NetEndpoint(expected, 80) { PublicOnly = true }], inner.Connects);
        }
    }

    [Fact]
    public void SniffHttp_FindsTheHost()
    {
        Assert.Null(NetPolicyBackend.SniffHttp("GET / HT"u8));
        Assert.Null(NetPolicyBackend.SniffHttp("GET / HTTP/1.1\r\nAccept: */*\r\n"u8));
        Assert.Equal(new Sniffed(SniffProtocol.Http, "example.org"), NetPolicyBackend.SniffHttp("GET / HTTP/1.1\r\nHost: Example.ORG:8080\r\n\r\n"u8));
        Assert.Equal(new Sniffed(SniffProtocol.Http), NetPolicyBackend.SniffHttp("GET / HTTP/1.0\r\n\r\n"u8));
        Assert.Equal(new Sniffed(), NetPolicyBackend.SniffHttp("SSH-2.0-OpenSSH\r\n"u8));
    }

    [Fact]
    public async Task SniffTls_FindsTheSni_OfARealClientHello()
    {
        // The first bytes .NET's TLS client sends, caught by a listener that never answers.
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)l.LocalEndpoint).Port);
            using TcpClient server = await l.AcceptTcpClientAsync();
            using var tls = new SslStream(client.GetStream());
            using var cts = new CancellationTokenSource();
            Task hello = tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "Secure.Example.org" }, cts.Token);
            var buf = new byte[16384];
            int n = 0;
            Sniffed? s = null;
            while (s is null)
            {
                int k = await server.GetStream().ReadAsync(buf.AsMemory(n));
                Assert.NotEqual(0, k);
                n += k;
                s = NetPolicyBackend.SniffTls(buf.AsSpan(0, n));
            }
            Assert.Equal(new Sniffed(SniffProtocol.Tls, "secure.example.org"), s);
            // Any prefix of it asks for more.
            Assert.Null(NetPolicyBackend.SniffTls(buf.AsSpan(0, n - 1)));
            cts.Cancel();
            server.Close();
            await Assert.ThrowsAnyAsync<Exception>(() => hello);
        }
        finally
        {
            l.Stop();
        }
    }
}
