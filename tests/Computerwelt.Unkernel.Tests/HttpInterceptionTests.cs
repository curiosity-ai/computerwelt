// HTTP interception on the host, without a guest: the parser's smuggling
// corpus and the rule checks (adapted from gvx tests/Gvx.Tests/HttpProxyTests.cs
// and HttpPolicyTests.cs, the same organisation's sandbox), the certificate
// authority, and whole sessions through the policy backend, a test client
// playing the guest against echo servers on this host's loopback.
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Computerwelt.Unkernel.Network;

namespace Computerwelt.Unkernel.Tests;

/// <summary>An HTTP(S) server on loopback that answers each request with what it received.</summary>
/// <remarks>
/// <c>/check</c> answers the header names, and whether <c>Authorization</c> held <see cref="ExpectedAuth"/>,
/// never the value: what an origin that does not echo looks like. Any other path echoes the request
/// head as the body, headers included: an origin that echoes hands an injected secret to the guest.
/// <c>/big?n=BYTES</c> sends that many bytes.
/// </remarks>
public sealed class EchoUpstream : IDisposable
{
    readonly TcpListener _ln;
    readonly X509Certificate2? _cert;
    volatile bool _closed;

    public readonly List<string> Heads = [];
    public readonly List<string> Bodies = [];
    public string ExpectedAuth = "Bearer s3cret-7d2f";

    public EchoUpstream(X509Certificate2? cert = null)
    {
        _cert = cert;
        _ln = new TcpListener(IPAddress.Loopback, 0);
        _ln.Start();
        new Thread(Accept) { IsBackground = true }.Start();
    }

    public int Port => ((IPEndPoint)_ln.LocalEndpoint).Port;

    public int Accepted;

    void Accept()
    {
        while (!_closed)
        {
            TcpClient c;
            try
            {
                c = _ln.AcceptTcpClient();
            }
            // Stopped: during the accept, or between two, where the listener says it is not listening.
            catch (Exception e) when (e is SocketException || (_closed && e is InvalidOperationException))
            {
                return;
            }
            Interlocked.Increment(ref Accepted);
            c.NoDelay = true;
            new Thread(() => Serve(c)) { IsBackground = true }.Start();
        }
    }

    static string? ReadLine(Stream s)
    {
        var sb = new StringBuilder();
        while (true)
        {
            int b = s.ReadByte();
            if (b < 0) return null;
            sb.Append((char)b);
            if (b == '\n') return sb.ToString();
        }
    }

    void Serve(TcpClient c)
    {
        try
        {
            using (c)
            {
                Stream s = c.GetStream();
                if (_cert is not null)
                {
                    var ssl = new SslStream(s);
                    ssl.AuthenticateAsServer(new SslServerAuthenticationOptions { ServerCertificate = _cert, ApplicationProtocols = [SslApplicationProtocol.Http11] });
                    s = ssl;
                }
                while (true)
                {
                    var head = new StringBuilder();
                    string? line;
                    long cl = 0;
                    bool chunked = false, expect = false, ws = false, close = false;
                    string? auth = null;
                    var names = new List<string>();
                    while ((line = ReadLine(s)) is not null)
                    {
                        head.Append(line);
                        if (line == "\r\n") break;
                        string l = line.ToLowerInvariant();
                        if (head.Length != line.Length && line.IndexOf(':', StringComparison.Ordinal) is var colon and > 0) names.Add(line[..colon]);
                        if (l.StartsWith("content-length:", StringComparison.Ordinal)) cl = long.Parse(l[15..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
                        if (l.StartsWith("authorization:", StringComparison.Ordinal)) auth = line[14..].Trim();
                        chunked |= l.StartsWith("transfer-encoding:", StringComparison.Ordinal);
                        expect |= l.StartsWith("expect:", StringComparison.Ordinal);
                        ws |= l.StartsWith("upgrade: websocket", StringComparison.Ordinal);
                        close |= l.StartsWith("connection: close", StringComparison.Ordinal);
                    }
                    if (line is null) return;
                    lock (Heads) Heads.Add(head.ToString());
                    if (expect) s.Write("HTTP/1.1 100 Continue\r\n\r\n"u8);
                    if (ws)
                    {
                        s.Write("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\n"u8);
                        var buf = new byte[4096];
                        int n;
                        while ((n = s.Read(buf)) > 0) s.Write(buf.AsSpan(0, n));
                        return;
                    }
                    var body = new StringBuilder();
                    if (chunked)
                    {
                        while (true)
                        {
                            string size = ReadLine(s)!;
                            int n = Convert.ToInt32(size.Split(';')[0].Trim(), 16);
                            if (n == 0)
                            {
                                while (ReadLine(s) is { } t && t != "\r\n")
                                {
                                }
                                break;
                            }
                            var b = new byte[n];
                            s.ReadExactly(b);
                            body.Append(Encoding.Latin1.GetString(b));
                            ReadLine(s);
                        }
                    }
                    else if (cl > 0)
                    {
                        var b = new byte[cl];
                        s.ReadExactly(b);
                        body.Append(Encoding.Latin1.GetString(b));
                    }
                    lock (Heads) Bodies.Add(body.ToString());
                    string first = head.ToString().Split("\r\n")[0];
                    string target = first.Split(' ')[1];
                    string conn = close ? "Connection: close\r\n" : "";
                    if (target.StartsWith("/big?n=", StringComparison.Ordinal))
                    {
                        long n = long.Parse(target[7..], System.Globalization.CultureInfo.InvariantCulture);
                        s.Write(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {n}\r\n{conn}\r\n"));
                        var chunk = new byte[64 << 10];
                        new Random(5).NextBytes(chunk);
                        for (long left = n; left > 0; left -= chunk.Length) s.Write(chunk, 0, (int)Math.Min(left, chunk.Length));
                    }
                    else
                    {
                        byte[] resp = target.Contains("/check", StringComparison.Ordinal)
                            ? Encoding.ASCII.GetBytes($"headers={string.Join(",", names).ToLowerInvariant()}\nauthorization={(auth is null ? "absent" : auth == ExpectedAuth ? "valid" : "invalid")}\n")
                            : Encoding.Latin1.GetBytes(head.ToString());
                        if (target.StartsWith("/chunked", StringComparison.Ordinal))
                        {
                            s.Write(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n{conn}\r\n{resp.Length:x}\r\n"));
                            s.Write(resp);
                            s.Write("\r\n0\r\n\r\n"u8);
                        }
                        else
                        {
                            s.Write(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {resp.Length}\r\nX-Body-Length: {body.Length}\r\n{conn}\r\n"));
                            s.Write(resp);
                        }
                    }
                    s.Flush();
                    if (close) return;
                }
            }
        }
        catch (Exception)
        {
        }
    }

    public void Dispose()
    {
        _closed = true;
        _ln.Stop();
    }
}

/// <summary>A test root and a server certificate signed by it for the test names.</summary>
public static class TestPki
{
    public static readonly Lazy<(X509Certificate2 Root, X509Certificate2 Server)> Pair = new(() =>
    {
        using ECDsa rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var rreq = new CertificateRequest("CN=interception test root", rootKey, HashAlgorithmName.SHA256);
        rreq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rreq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        X509Certificate2 root = rreq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var sreq = new CertificateRequest("CN=upstream.test", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        foreach (string n in (string[])["upstream.test", "other.test", "secure.test", "open.test"]) san.AddDnsName(n);
        sreq.CertificateExtensions.Add(san.Build());
        sreq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        X509Certificate2 server = sreq.Create(root, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(29), [1, 2, 3, 4]).CopyWithPrivateKey(key);
        return (root, server);
    });
}

/// <summary>The policy backend with interception, over the host's sockets, the test names mapped to loopback.</summary>
internal sealed class InterceptRig : IDisposable
{
    public readonly EchoUpstream Plain = new();
    public readonly EchoUpstream Tls = new(TestPki.Pair.Value.Server);
    public readonly NetLoop Loop;
    public readonly NetStats Stats = new();
    public readonly List<HttpAuditRecord> Audit = [];
    public readonly List<string> Log = [];
    public readonly NetPolicyBackend Backend;
    public readonly HttpInterceptionOptions Options;
    /// <summary>What the policy was asked (denied.test is refused).</summary>
    public readonly List<NetPolicyInfo> Asked = [];

    /// <summary>What the policy says when it refuses <c>explained.test</c>.</summary>
    public const string ExplainedReason = "explained.test is not allowed in this sandbox; ask with: stage request-network explained.test \"why\"";

    /// <param name="tlsPort">Where port 443 goes: the TLS echo server unless given.</param>
    public InterceptRig(HttpInterceptionOptions http, bool extraRoots = true, int? tlsPort = null)
    {
        Action<string> log = m =>
        {
            lock (Log) Log.Add(m);
        };
        Options = http with
        {
            UpstreamRoots = extraRoots ? [TestPki.Pair.Value.Root] : [],
            Audit = r =>
            {
                lock (Audit) Audit.Add(r);
            },
        };
        int plain = Plain.Port, tls = tlsPort ?? Tls.Port;
        var o = new NetworkOptions
        {
            Hosts = new Dictionary<string, string> { ["upstream.test"] = "127.0.0.1", ["other.test"] = "127.0.0.1", ["evil.test"] = "127.0.0.1" },
            Policy = i =>
            {
                lock (Asked) Asked.Add(i);
                return ValueTask.FromResult(i.Name == "denied.test" ? NetPolicyVerdict.Refuse
                    : i.Name == "explained.test" ? NetPolicyVerdict.RefuseBecause(ExplainedReason)
                    : i.Transport == NetTransport.Dns ? NetPolicyVerdict.Allow : NetPolicyVerdict.RouteTo(null, i.Port == 443 ? tls : plain));
            },
            HttpInterception = Options,
        };
        Loop = new NetLoop(log);
        Backend = new NetPolicyBackend(new NetRoutes(new DirectBackend(), o, Loop, log), o, Loop, log, Stats);
    }

    public ProxyCertificateAuthority CA => HttpInterceptionState.Of(Options).Authority;

    /// <summary>A guest connection to an address on <paramref name="port"/>, as the stack would open it.</summary>
    public Stream Connect(int port)
    {
        UpstreamPipe p = UpstreamPipe.Open(Backend, Loop, new NetEndpoint("203.0.113.9", port), TimeSpan.FromSeconds(10));
        return new Deadline(p);
    }

    /// <summary>A guest connection to the explicit proxy, as the stack would open it.</summary>
    public Stream ConnectProxy()
    {
        UpstreamPipe p = UpstreamPipe.Open(new ProxyEntry(Backend), Loop, new NetEndpoint("10.0.2.3", 3128), TimeSpan.FromSeconds(10));
        return new Deadline(p);
    }

    sealed class ProxyEntry(NetPolicyBackend b) : INetBackend
    {
        public INetConnection Connect(NetEndpoint remote, INetConnectionEvents events)
        {
            if (b.AcceptProxy(events) is { } c) return c;
            events.OnClose(NetPolicyBackend.RefusedError());
            return new GuestPipe(events);
        }

        public INetDatagramSocket? Udp(NetEndpoint remote, INetDatagramEvents events) => null;
        public Task<IReadOnlyList<string>> LookupAsync(string name, CancellationToken cancellationToken) => throw new NotSupportedException();
        public void Close() { }
    }

    /// <summary>TLS over <paramref name="s"/> with SNI <paramref name="sni"/>, trusting only the sandbox CA.</summary>
    public SslStream TlsOver(Stream s, string sni, params SslApplicationProtocol[] alpn)
    {
        var ssl = new SslStream(s, false);
        var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
        policy.CustomTrustStore.Add(CA.Certificate);
        ssl.AuthenticateAsClient(new SslClientAuthenticationOptions
        {
            TargetHost = sni,
            CertificateChainPolicy = policy,
            ApplicationProtocols = alpn.Length == 0 ? [SslApplicationProtocol.Http11] : [.. alpn],
        });
        return ssl;
    }

    /// <summary>A TLS guest connection with SNI <paramref name="sni"/>, trusting only the sandbox CA.</summary>
    public SslStream ConnectTls(string sni)
    {
        var ssl = new SslStream(Connect(443), false);
        var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
        policy.CustomTrustStore.Add(CA.Certificate);
        ssl.AuthenticateAsClient(new SslClientAuthenticationOptions
        {
            TargetHost = sni,
            CertificateChainPolicy = policy,
            ApplicationProtocols = [SslApplicationProtocol.Http2, SslApplicationProtocol.Http11],
        });
        return ssl;
    }

    public void Dispose()
    {
        Loop.Post(Backend.Close);
        Plain.Dispose();
        Tls.Dispose();
    }

    /// <summary>Reads fail after 15 s rather than hang a test.</summary>
    sealed class Deadline(UpstreamPipe p) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get; set; }
        public override void Flush() => p.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            p.ReadDeadline = DateTime.UtcNow.AddSeconds(15);
            return p.Read(buffer, offset, count);
        }

        // Async callers (HttpClient) bring their own timeouts; Stream's defaults would serialize a read and a write.
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            p.ReadDeadline = default;
            return p.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => p.WriteAsync(buffer, cancellationToken);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            p.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) => p.Write(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (disposing) p.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>Reads one response (Content-Length or chunked framing) and returns it whole.</summary>
    public static string ReadResponse(Stream s)
    {
        var head = new StringBuilder();
        long cl = -1;
        bool chunked = false;
        while (true)
        {
            string? line = ReadLine(s);
            if (line is null) return head.ToString();
            head.Append(line);
            if (line == "\r\n")
            {
                if (head.ToString().StartsWith("HTTP/1.1 100 ", StringComparison.Ordinal))
                {
                    head.Clear();
                    continue;
                }
                break;
            }
            string l = line.ToLowerInvariant();
            if (l.StartsWith("content-length:", StringComparison.Ordinal)) cl = long.Parse(l[15..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
            chunked |= l.StartsWith("transfer-encoding: chunked", StringComparison.Ordinal);
        }
        if (chunked)
        {
            while (true)
            {
                string size = ReadLine(s)!;
                head.Append(size);
                int n = Convert.ToInt32(size.Trim(), 16);
                if (n == 0)
                {
                    head.Append(ReadLine(s));
                    break;
                }
                var b = new byte[n + 2];
                s.ReadExactly(b);
                head.Append(Encoding.Latin1.GetString(b));
            }
        }
        else if (cl > 0)
        {
            var b = new byte[cl];
            s.ReadExactly(b);
            head.Append(Encoding.Latin1.GetString(b));
        }
        return head.ToString();
    }

    static string? ReadLine(Stream s)
    {
        var sb = new StringBuilder();
        while (true)
        {
            int b;
            try
            {
                b = s.ReadByte();
            }
            catch (IOException)
            {
                b = -1;
            }
            if (b < 0) return sb.Length == 0 ? null : sb.ToString();
            sb.Append((char)b);
            if (b == '\n') return sb.ToString();
        }
    }

    public static string ReadToEnd(Stream s)
    {
        var ms = new MemoryStream();
        try
        {
            s.CopyTo(ms);
        }
        catch (IOException)
        {
        }
        return Encoding.Latin1.GetString(ms.ToArray());
    }
}

public class HttpInterceptionTests
{
    const string Secret = "s3cret-7d2f";

    static readonly HttpInterceptionOptions Plain = new();

    static void Send(Stream s, string raw)
    {
        s.Write(Encoding.Latin1.GetBytes(raw));
        s.Flush();
    }

    static HttpInterceptionOptions WithSecret(HttpSecret? secret = null) => new()
    {
        Rules =
        [
            new HttpRule
            {
                Name = "api",
                Scheme = "https",
                Host = "upstream.test",
                Path = "/api/",
                SetHeaders = [new HttpHeaderValue("Authorization", secret ?? HttpSecret.FromValue(Secret), "Bearer ")],
            },
            new HttpRule { Name = "only-api", Action = HttpRuleAction.Deny, Host = "upstream.test", Scheme = "https", Status = 404, Body = "no\n" },
        ],
    };

    // --- the parser (gvx's corpus) ---

    [Theory]
    // Framing ambiguities (request smuggling).
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nContent-Length: 3\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nContent-Length: 3\r\nContent-Length: 4\r\n\r\nabcd", 400)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nContent-Length: 3\r\nContent-Length: 3\r\n\r\nabc", 400)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nContent-Length: 3, 3\r\n\r\nabc", 400)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nContent-Length: +3\r\n\r\nabc", 400)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nContent-Length: 0x3\r\n\r\nabc", 400)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nContent-Length: 99999999999999999999\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: gzip, chunked\r\n\r\n", 501)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\nTransfer-Encoding: chunked\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nTransfer-Encoding : chunked\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: xchunked\r\n\r\n", 501)]
    [InlineData("POST / HTTP/1.0\r\nHost: a\r\nTransfer-Encoding: chunked\r\n\r\n", 400)]
    // Line syntax.
    [InlineData("GET / HTTP/1.1\nHost: a\n\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: a\nX: b\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\nX: b\rc\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\nX: b\0c\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\nX: b\r\n c\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\n\tX: b\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\nX Y: b\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\n: b\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\nX(: b\r\n\r\n", 400)]
    [InlineData("GET  / HTTP/1.1\r\nHost: a\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1 \r\nHost: a\r\n\r\n", 400)]
    [InlineData("GET /\0 HTTP/1.1\r\nHost: a\r\n\r\n", 400)]
    [InlineData("G\0T / HTTP/1.1\r\nHost: a\r\n\r\n", 400)]
    [InlineData("GET / HTTP/2.0\r\nHost: a\r\n\r\n", 505)]
    [InlineData("GET / HTTP/1.1\r\r\nHost: a\r\n\r\n", 400)]
    [InlineData("GET /\x80 HTTP/1.1\r\nHost: a\r\n\r\n", 400)]
    // Host.
    [InlineData("GET / HTTP/1.1\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\nHost: b\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: user@a\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: a:0\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: a:99999\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: a.\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: a/b\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: [::1\r\n\r\n", 400)]
    // Targets.
    [InlineData("GET http://b/ HTTP/1.1\r\nHost: a\r\n\r\n", 400)]
    [InlineData("GET http://a@b/ HTTP/1.1\r\nHost: b\r\n\r\n", 400)]
    [InlineData("GET /a/../b HTTP/1.1\r\nHost: a\r\n\r\n", 400)]
    [InlineData("GET /a/./b HTTP/1.1\r\nHost: a\r\n\r\n", 400)]
    [InlineData("GET /a/.. HTTP/1.1\r\nHost: a\r\n\r\n", 400)]
    [InlineData("GET /a%2Fb HTTP/1.1\r\nHost: a\r\n\r\n", 400)]
    // ..; is .. at an origin that strips path parameters.
    [InlineData("GET /a/..;/b HTTP/1.1\r\nHost: a\r\n\r\n", 400)]
    [InlineData("GET /a%5cb HTTP/1.1\r\nHost: a\r\n\r\n", 400)]
    [InlineData("GET /a%00 HTTP/1.1\r\nHost: a\r\n\r\n", 400)]
    [InlineData("GET /a%zz HTTP/1.1\r\nHost: a\r\n\r\n", 400)]
    [InlineData("GET /a\\b HTTP/1.1\r\nHost: a\r\n\r\n", 400)]
    [InlineData("GET //a HTTP/1.1\r\nHost: a\r\n\r\n", 400)]
    [InlineData("GET /a#f HTTP/1.1\r\nHost: a\r\n\r\n", 400)]
    [InlineData("GET * HTTP/1.1\r\nHost: a\r\n\r\n", 400)]
    [InlineData("GET a HTTP/1.1\r\nHost: a\r\n\r\n", 400)]
    // Expect and Upgrade.
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\nExpect: 200-ok\r\n\r\n", 417)]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\nUpgrade: foo\r\nConnection: upgrade\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\nUpgrade: websocket\r\n\r\n", 400)]
    [InlineData("\r\n\r\n\r\nGET / HTTP/1.1\r\nHost: a\r\n\r\n", 400)]
    public void ParserRejects(string raw, int status)
    {
        using var r = new HttpReader(new MemoryStream(Encoding.Latin1.GetBytes(raw)), 1 << 16);
        HeadError e = HeadParser.ParseRequest(r, new RequestHead(128), HttpLimits.Default);
        Assert.True(e.IsError, "accepted: " + raw);
        Assert.Equal(status, e.Status);
    }

    [Theory]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\n\r\n")]
    [InlineData("\r\nGET / HTTP/1.1\r\nHost: a\r\n\r\n")]
    [InlineData("GET /a/b.c/%20?x=../y HTTP/1.1\r\nHost: A.Example:8080\r\nX-Empty:\r\nX:  v  \r\n\r\n")]
    // apt asks for a package whose version has a ~ like this.
    [InlineData("GET /pool/o/openssl_3.5.10-1%7edeb13u1_arm64.deb HTTP/1.1\r\nHost: a\r\n\r\n")]
    [InlineData("GET /a/%2e%2e/%41 HTTP/1.1\r\nHost: a\r\n\r\n")]
    [InlineData("OPTIONS * HTTP/1.1\r\nHost: a\r\n\r\n")]
    [InlineData("GET http://a:80/x HTTP/1.1\r\nHost: a\r\n\r\n")]
    [InlineData("GET / HTTP/1.0\r\nHost: [::1]:8080\r\n\r\n")]
    [InlineData("CONNECT a:443 HTTP/1.1\r\nHost: a:443\r\n\r\n")]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: CHUNKED\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\nUpgrade: websocket\r\nConnection: keep-alive, Upgrade\r\n\r\n")]
    public void ParserAccepts(string raw)
    {
        using var r = new HttpReader(new MemoryStream(Encoding.Latin1.GetBytes(raw)), 1 << 16);
        var h = new RequestHead(128);
        HeadError e = HeadParser.ParseRequest(r, h, HttpLimits.Default);
        Assert.False(e.IsError, e.Reason);
        Assert.Equal(raw.Length, h.HeadLength);
    }

    [Fact]
    public void ParserLimits()
    {
        var limits = new HttpLimits(256, 1024, 8, 30);
        HeadError Parse(string raw)
        {
            using var r = new HttpReader(new MemoryStream(Encoding.Latin1.GetBytes(raw)), 4096);
            return HeadParser.ParseRequest(r, new RequestHead(128), limits);
        }
        Assert.Equal(414, Parse("GET /" + new string('a', 300) + " HTTP/1.1\r\nHost: a\r\n\r\n").Status);
        Assert.Equal(431, Parse("GET / HTTP/1.1\r\nHost: a\r\nX: " + new string('a', 1100) + "\r\n\r\n").Status);
        Assert.Equal(431, Parse("GET / HTTP/1.1\r\nHost: a\r\n" + string.Concat(Enumerable.Repeat("X: 1\r\n", 8)) + "\r\n").Status);
        Assert.Equal(400, Parse("GET / HTTP/1.1\r\nHost: a\r\n").Status);
    }

    [Theory]
    [InlineData("1a", 26, true)]
    [InlineData("1a;ext=1", 26, true)]
    [InlineData("1a ;ext", 26, true)]
    [InlineData("", 0, false)]
    [InlineData("-1", 0, false)]
    [InlineData("1a x", 0, false)]
    [InlineData("10000000000000000", 0, false)]
    [InlineData("1a;\0", 0, false)]
    public void ChunkSizes(string line, long want, bool ok)
    {
        Assert.Equal(ok, HeadParser.TryParseChunkSize(Encoding.Latin1.GetBytes(line), out long size));
        if (ok) Assert.Equal(want, size);
    }

    // --- rules ---

    static string Invalid(HttpRule rule) =>
        Assert.ThrowsAny<ArgumentException>(() => CompiledHttpRules.Compile(new HttpInterceptionOptions { Rules = [rule] })).Message;

    [Fact]
    public void ASecret_TravelsOnlyInHttps_ToOneNamedHost()
    {
        HttpHeaderValue tok = new("Authorization", HttpSecret.FromValue("x"), "Bearer ");
        Assert.Contains("must set Scheme \"https\"", Invalid(new HttpRule { Host = "api.test", SetHeaders = [tok] }), StringComparison.Ordinal);
        Assert.Contains("must set Scheme \"https\"", Invalid(new HttpRule { Host = "api.test", Scheme = "http", AddHeaders = [tok] }), StringComparison.Ordinal);
        Assert.Contains("name one host exactly", Invalid(new HttpRule { Scheme = "https", SetHeaders = [tok] }), StringComparison.Ordinal);
        Assert.Contains("name one host exactly", Invalid(new HttpRule { Scheme = "https", Host = "*.api.test", SetHeaders = [tok] }), StringComparison.Ordinal);
        Assert.NotNull(CompiledHttpRules.Compile(new HttpInterceptionOptions { Rules = [new HttpRule { Scheme = "https", Host = "api.test", SetHeaders = [tok] }] }));
        // A literal value is no secret: any scheme, any host.
        Assert.NotNull(CompiledHttpRules.Compile(new HttpInterceptionOptions { Rules = [new HttpRule { AddHeaders = [new HttpHeaderValue("X-Sandbox", "1")] }] }));
    }

    [Fact]
    public void Rules_AreValidated()
    {
        Assert.Contains("the proxy owns header \"Host\"", Invalid(new HttpRule { SetHeaders = [new HttpHeaderValue("Host", "x")] }), StringComparison.Ordinal);
        Assert.Contains("the proxy owns header", Invalid(new HttpRule { RemoveHeaders = ["Content-Length"] }), StringComparison.Ordinal);
        Assert.Contains("a deny rule cannot edit headers", Invalid(new HttpRule { Action = HttpRuleAction.Deny, RemoveHeaders = ["Cookie"] }), StringComparison.Ordinal);
        Assert.Contains("at most one of Path, PathExact and PathGlob", Invalid(new HttpRule { Path = "/a", PathGlob = "/b/*" }), StringComparison.Ordinal);
        Assert.Contains("Status and Body apply only to deny rules", Invalid(new HttpRule { Status = 404 }), StringComparison.Ordinal);
        Assert.Contains("invalid header value", Invalid(new HttpRule { AddHeaders = [new HttpHeaderValue("X", "a\r\nInjected: 1")] }), StringComparison.Ordinal);
        Assert.Contains("invalid host", Invalid(new HttpRule { Host = "api.test:443" }), StringComparison.Ordinal);
        Assert.Contains("must be an absolute path", Invalid(new HttpRule { Path = "api" }), StringComparison.Ordinal);
        Assert.Contains("more than 16 stars", Invalid(new HttpRule { PathGlob = "/" + string.Concat(Enumerable.Repeat("*/", 17)) }), StringComparison.Ordinal);
        Assert.Contains("must be in [400, 599]", Invalid(new HttpRule { Action = HttpRuleAction.Deny, Status = 200 }), StringComparison.Ordinal);
        Assert.ThrowsAny<ArgumentException>(() => CompiledHttpRules.Compile(new HttpInterceptionOptions { Limits = new HttpRequestLimits { MaxHeaders = 2 } }));
        Assert.ThrowsAny<ArgumentException>(() => CompiledHttpRules.Compile(new HttpInterceptionOptions { MaxConnections = 0 }));
        // At configuration, not at boot.
        Assert.ThrowsAny<ArgumentException>(() => LinuxSandbox.CreateBuilder().WithNetwork(new NetworkOptions
        {
            HttpInterception = new HttpInterceptionOptions { Rules = [new HttpRule { SetHeaders = [new HttpHeaderValue("Authorization", HttpSecret.FromValue("x"))] }] },
        }));
    }

    static bool Matches(HttpRule rule, string scheme, string method, string host, int port, string path, string headers = "")
    {
        CompiledHttpRules rules = CompiledHttpRules.Compile(new HttpInterceptionOptions { Rules = [rule] });
        string raw = $"{method} {path} HTTP/1.1\r\nHost: {host}\r\n{headers}\r\n";
        using var r = new HttpReader(new MemoryStream(Encoding.Latin1.GetBytes(raw)), 1 << 16);
        var h = new RequestHead(128);
        Assert.False(HeadParser.ParseRequest(r, h, HttpLimits.Default).IsError);
        var view = new HttpRequestView(scheme == "https" ? HttpScheme.Https : HttpScheme.Http, h.Method(r.Buffer), h.HostSpan, port, h.Path(r.Buffer),
            new HttpHeaderView(r.Buffer, h.Headers.AsSpan(0, h.HeaderCount)));
        return rules.Decide(view) is not null;
    }

    [Fact]
    public void Rules_Match()
    {
        Assert.True(Matches(new HttpRule { Host = "API.test" }, "http", "GET", "api.test", 80, "/"));
        Assert.False(Matches(new HttpRule { Host = "api.test" }, "http", "GET", "www.api.test", 80, "/"));
        Assert.True(Matches(new HttpRule { Host = "*.api.test" }, "http", "GET", "www.api.test", 80, "/"));
        Assert.False(Matches(new HttpRule { Host = "*.api.test" }, "http", "GET", "api.test", 80, "/"));
        Assert.False(Matches(new HttpRule { Host = "*.api.test" }, "http", "GET", "badapi.test", 80, "/"));
        Assert.False(Matches(new HttpRule { Scheme = "https" }, "http", "GET", "a", 80, "/"));
        Assert.False(Matches(new HttpRule { Port = 443 }, "http", "GET", "a", 80, "/"));
        Assert.False(Matches(new HttpRule { Methods = ["POST"] }, "http", "GET", "a", 80, "/"));
        Assert.False(Matches(new HttpRule { Methods = ["get"] }, "http", "GET", "a", 80, "/"));
        Assert.True(Matches(new HttpRule { Path = "/api/" }, "http", "GET", "a", 80, "/api/v1?x=/no"));
        Assert.False(Matches(new HttpRule { Path = "/api/" }, "http", "GET", "a", 80, "/apix"));
        Assert.True(Matches(new HttpRule { PathExact = "/x" }, "http", "GET", "a", 80, "/x?q"));
        Assert.True(Matches(new HttpRule { PathGlob = "/repos/*/issues/**" }, "http", "GET", "a", 80, "/repos/me/issues/1/comments"));
        Assert.False(Matches(new HttpRule { PathGlob = "/repos/*/issues/**" }, "http", "GET", "a", 80, "/repos/me/you/issues/1"));
        Assert.True(Matches(new HttpRule { Headers = [new HttpHeaderCondition("accept") { Prefix = "application/json" }] }, "http", "GET", "a", 80, "/", "Accept: application/json; q=1\r\n"));
        Assert.False(Matches(new HttpRule { Headers = [new HttpHeaderCondition("X-Debug") { Absent = true }] }, "http", "GET", "a", 80, "/", "x-debug: 1\r\n"));
        Assert.True(Matches(new HttpRule { Headers = [new HttpHeaderCondition("X-A") { Value = "2" }] }, "http", "GET", "a", 80, "/", "X-A: 1\r\nX-A: 2\r\n"));
    }

    [Fact]
    public void AGlob_IsLinear_WhereABacktrackingMatcherIsNot()
    {
        Assert.Null(HttpGlob.TryCompile("/*a*a*a*a*a*a*a*a*a*a*a*a*b"u8, out HttpGlob? g));
        byte[] path = Encoding.ASCII.GetBytes("/" + new string('a', 1000));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(g!.Match(path));
        Assert.True(sw.ElapsedMilliseconds < 1000);
    }

    // --- the certificate authority ---

    [Fact]
    public void Leaves_ChainToTheAuthority_AndTheCacheIsBounded()
    {
        ProxyCertificateAuthority ca = ProxyCertificateAuthority.Create("t", 2);
        SslStreamCertificateContext a = ca.Leaf("a.test");
        Assert.Same(a, ca.Leaf("a.test"));
        ca.Leaf("b.test");
        ca.Leaf("c.test");
        Assert.Equal(2, ca.CachedLeaves);
        Assert.NotSame(a, ca.Leaf("a.test"));
        foreach (string host in (string[])["a.test", "10.0.0.1"])
        {
            using X509Certificate2 leaf = ca.MintLeaf(host);
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.CustomTrustStore.Add(ca.Certificate);
            Assert.True(chain.Build(leaf), host);
            Assert.True(leaf.MatchesHostname(host));
        }
        Assert.True(ca.Certificate.Extensions.OfType<X509BasicConstraintsExtension>().Single().CertificateAuthority);
        Assert.False(ca.Certificate.HasPrivateKey);
        Assert.StartsWith("-----BEGIN CERTIFICATE-----", ca.Pem, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE KEY", ca.Pem, StringComparison.Ordinal);
    }

    [Fact]
    public void AHostAuthority_IsUsed_RsaToo_AndANonAuthorityIsRefused()
    {
        using RSA rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=host rsa ca", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        using X509Certificate2 root = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10));
        var opts = new HttpInterceptionOptions { CertificateAuthority = root };
        using X509Certificate2 pub = opts.GetCertificate();
        Assert.Equal(root.Thumbprint, pub.Thumbprint);
        Assert.False(pub.HasPrivateKey);
        using X509Certificate2 leaf = HttpInterceptionState.Of(opts).Authority.MintLeaf("x.test");
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.CustomTrustStore.Add(pub);
        Assert.True(chain.Build(leaf));
        Assert.True(leaf.NotAfter <= root.NotAfter);

        X509Certificate2 notCa = TestPki.Pair.Value.Server; // shared by other tests: not disposed here
        Assert.ThrowsAny<ArgumentException>(() => HttpInterceptionState.Of(new HttpInterceptionOptions { CertificateAuthority = X509CertificateLoader.LoadCertificate(notCa.RawData) }));
        // Options made once resolve once: forks of a sandbox trust one authority.
        Assert.Same(HttpInterceptionState.Of(opts).Authority, HttpInterceptionState.Of(opts).Authority);
    }

    // --- whole sessions, through the policy backend ---

    [Fact]
    public void Http_KeepAlive_RelaysHeadsUnchanged_AndCounts()
    {
        using var rig = new InterceptRig(Plain);
        using Stream g = rig.Connect(80);
        string req1 = "GET /one%7e1 HTTP/1.1\r\nhOsT: Upstream.Test\r\nX-Case:   MiXeD\r\nx-dup: 1\r\nX-Dup: 2\r\n\r\n";
        Send(g, req1);
        string resp = InterceptRig.ReadResponse(g);
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", resp, StringComparison.Ordinal);
        Assert.EndsWith(req1, resp, StringComparison.Ordinal);
        Send(g, "POST /two HTTP/1.1\r\nHost: upstream.test\r\nContent-Length: 5\r\n\r\nhello");
        Assert.Contains("X-Body-Length: 5", InterceptRig.ReadResponse(g), StringComparison.Ordinal);
        Assert.Equal("hello", rig.Plain.Bodies[1]);
        Assert.Equal(1, rig.Plain.Accepted);
        Assert.Equal(1, rig.Stats.HttpConnections);
        Assert.Equal(2, rig.Stats.HttpRequests);
    }

    [Fact]
    public void Http_HeaderEdits_SetAddRemove()
    {
        using var rig = new InterceptRig(new HttpInterceptionOptions
        {
            Rules = [new HttpRule
            {
                Host = "upstream.test",
                SetHeaders = [new HttpHeaderValue("User-Agent", "sandbox")],
                AddHeaders = [new HttpHeaderValue("X-Added", "1")],
                RemoveHeaders = ["Cookie"],
            }],
        });
        using Stream g = rig.Connect(80);
        Send(g, "GET / HTTP/1.1\r\nCookie: a=1\r\nHost: upstream.test\r\nuser-agent: curl\r\nAccept: */*\r\nUser-Agent: again\r\ncookie: b\r\n\r\n");
        Assert.EndsWith("GET / HTTP/1.1\r\nHost: upstream.test\r\nUser-Agent: sandbox\r\nAccept: */*\r\nX-Added: 1\r\n\r\n", InterceptRig.ReadResponse(g), StringComparison.Ordinal);
    }

    [Fact]
    public void Http_ADenyRule_AnswersHere_AndKeepsTheConnectionForBodylessRequests()
    {
        using var rig = new InterceptRig(new HttpInterceptionOptions { Rules = [new HttpRule { Name = "no-admin", Action = HttpRuleAction.Deny, Path = "/admin" }] });
        using Stream g = rig.Connect(80);
        Send(g, "GET /admin/x HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        string resp = InterceptRig.ReadResponse(g);
        Assert.StartsWith("HTTP/1.1 403 Forbidden\r\n", resp, StringComparison.Ordinal);
        Assert.Contains("Connection: keep-alive", resp, StringComparison.Ordinal);
        Send(g, "GET /ok HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200 OK", InterceptRig.ReadResponse(g), StringComparison.Ordinal);
        Assert.Single(rig.Plain.Heads);
        HttpAuditRecord deny = rig.Audit.First(static r => r.Action == "deny");
        Assert.Equal(("GET", "upstream.test", 80, "/admin/x", "no-admin", 403), (deny.Method, deny.Host, deny.Port, deny.Path, deny.Rule, deny.Status));
        Assert.Equal(1, rig.Stats.HttpDenied);
    }

    [Fact]
    public void Http_Smuggling_NeverReachesUpstream()
    {
        using var rig = new InterceptRig(Plain);
        using Stream g = rig.Connect(80);
        Send(g, "POST / HTTP/1.1\r\nHost: upstream.test\r\nContent-Length: 6\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\nGET /admin HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 400 Bad Request\r\n", InterceptRig.ReadToEnd(g), StringComparison.Ordinal);
        Assert.Empty(rig.Plain.Heads);
        Assert.Contains(rig.Audit, static r => r.Action == "error" && r.Status == 400);
        Assert.Equal(1, rig.Stats.HttpErrors);
    }

    [Fact]
    public void Http_ARequestForAnotherHost_Is421()
    {
        using var rig = new InterceptRig(Plain);
        using Stream g = rig.Connect(80);
        Send(g, "GET /a HTTP/1.1\r\nHost: upstream.test\r\n\r\nGET /b HTTP/1.1\r\nHost: other.test\r\n\r\n");
        Assert.EndsWith("GET /a HTTP/1.1\r\nHost: upstream.test\r\n\r\n", InterceptRig.ReadResponse(g), StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 421 Misdirected Request", InterceptRig.ReadResponse(g), StringComparison.Ordinal);
        Assert.Single(rig.Plain.Heads);

        using Stream g2 = rig.Connect(80);
        Send(g2, "GET / HTTP/1.1\r\nHost: upstream.test:8080\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 421 Misdirected Request\r\n", InterceptRig.ReadToEnd(g2), StringComparison.Ordinal);
    }

    [Fact]
    public void Http_ChunkedBothWays_AndWebSocketRelaysRaw()
    {
        using var rig = new InterceptRig(Plain);
        using Stream g = rig.Connect(80);
        Send(g, "POST /chunked HTTP/1.1\r\nHost: upstream.test\r\nTransfer-Encoding: chunked\r\n\r\n3;x=y\r\nabc\r\n2\r\nde\r\n0\r\nTrailer-A: 1\r\n\r\n");
        Assert.EndsWith("0\r\n\r\n", InterceptRig.ReadResponse(g), StringComparison.Ordinal);
        Assert.Equal("abcde", rig.Plain.Bodies[0]);

        using Stream w = rig.Connect(80);
        Send(w, "GET /ws HTTP/1.1\r\nHost: upstream.test\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 101 Switching Protocols", InterceptRig.ReadResponse(w), StringComparison.Ordinal);
        Send(w, "GARBAGE \0\r\n");
        var more = new byte[11];
        w.ReadExactly(more);
        Assert.Equal("GARBAGE \0\r\n", Encoding.Latin1.GetString(more));
    }

    [Fact]
    public void Https_InjectsTheSecret_TheGuestSeesALeafOfTheSandboxCa()
    {
        using var rig = new InterceptRig(WithSecret());
        using SslStream g = rig.ConnectTls("upstream.test");
        Assert.Equal(SslApplicationProtocol.Http11, g.NegotiatedApplicationProtocol);
        using (var leaf = new X509Certificate2(g.RemoteCertificate!))
        {
            Assert.Equal(rig.CA.Certificate.Subject, leaf.Issuer);
            Assert.True(leaf.MatchesHostname("upstream.test"));
        }
        Send(g, "GET /api/check HTTP/1.1\r\nHost: upstream.test\r\nAuthorization: guest-value\r\n\r\n");
        string resp = InterceptRig.ReadResponse(g);
        Assert.EndsWith("headers=host,authorization\nauthorization=valid\n", resp, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, resp, StringComparison.Ordinal);
        // The rule after it denies the rest of the host.
        Send(g, "GET /other HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 404", InterceptRig.ReadResponse(g), StringComparison.Ordinal);
        Assert.Single(rig.Tls.Heads);
        // The secret is in no audit record and no log line.
        Assert.DoesNotContain(rig.Audit, static r => r.ToString().Contains(Secret, StringComparison.Ordinal));
        Assert.DoesNotContain(rig.Log, static l => l.Contains(Secret, StringComparison.Ordinal));
        Assert.Contains(rig.Audit, static r => r.Action == "allow" && r.Scheme == "https" && r.Rule == "api");
    }

    [Fact]
    public void Https_AnUpstreamThatEchoes_HandsTheSecretToTheGuest()
    {
        // The documented caveat: the proxy cannot keep a secret from an origin that sends it back.
        using var rig = new InterceptRig(WithSecret());
        using SslStream g = rig.ConnectTls("upstream.test");
        Send(g, "GET /api/echo HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        Assert.Contains("Authorization: Bearer " + Secret, InterceptRig.ReadResponse(g), StringComparison.Ordinal);
    }

    [Fact]
    public void Https_TraceUnderASecretRule_IsRefused_SoTheEchoCannotCarryTheSecret()
    {
        using var rig = new InterceptRig(WithSecret());
        using SslStream g = rig.ConnectTls("upstream.test");
        Send(g, "TRACE /api/echo HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        string resp = InterceptRig.ReadResponse(g);
        Assert.StartsWith("HTTP/1.1 405", resp, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, resp, StringComparison.Ordinal);
        Assert.Empty(rig.Tls.Heads);
    }

    [Fact]
    public void Http_PipelinedDeniedRequests_WaitWhileTheGuestReadsNothing()
    {
        using var rig = new InterceptRig(new HttpInterceptionOptions { Rules = [new HttpRule { Name = "no-admin", Action = HttpRuleAction.Deny, Path = "/admin" }] });
        Stream g = rig.Connect(80);
        const int n = 20000;
        byte[] one = Encoding.ASCII.GetBytes("GET /admin HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        byte[] all = new byte[one.Length * n];
        for (int i = 0; i < n; i++) one.CopyTo(all, i * one.Length);
        // The guest sends them all and never reads an answer.
        Task send = Task.Run(() =>
        {
            try
            {
                g.Write(all);
            }
            catch (IOException)
            {
            }
        });
        Thread.Sleep(3000);
        int denied;
        lock (rig.Audit) denied = rig.Audit.Count(static r => r.Action == "deny");
        g.Dispose();
        // Answered: what the guest's side buffers (about 1 MiB of 403s), and a queue's worth more.
        Assert.InRange(denied, 1, n / 2);
    }

    [Fact]
    public void Https_ASecretProvider_IsAskedPerRequest_AndAFailureIs502WithNothingSent()
    {
        int calls = 0;
        string? value = "rotating-1";
        using var rig = new InterceptRig(WithSecret(HttpSecret.FromProvider(() =>
        {
            Interlocked.Increment(ref calls);
            return value ?? throw new InvalidOperationException("vault down " + Secret);
        })));
        rig.Tls.ExpectedAuth = "Bearer rotating-1";
        using SslStream g = rig.ConnectTls("upstream.test");
        Send(g, "GET /api/check HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        Assert.EndsWith("authorization=valid\n", InterceptRig.ReadResponse(g), StringComparison.Ordinal);
        value = null;
        Send(g, "GET /api/check HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        string resp = InterceptRig.ReadToEnd(g);
        Assert.StartsWith("HTTP/1.1 502 Bad Gateway", resp, StringComparison.Ordinal);
        Assert.Contains("the secret for header Authorization (rule api) is unavailable", resp, StringComparison.Ordinal);
        Assert.Equal(2, calls);
        Assert.Single(rig.Tls.Heads);
        Assert.DoesNotContain(rig.Log, static l => l.Contains(Secret, StringComparison.Ordinal));

        // A value that would split the head is refused the same way.
        value = "x\r\nX-Evil: 1";
        using SslStream g2 = rig.ConnectTls("upstream.test");
        Send(g2, "GET /api/check HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 502", InterceptRig.ReadToEnd(g2), StringComparison.Ordinal);
        Assert.Single(rig.Tls.Heads);
    }

    [Fact]
    public void Https_TheHostMustMatchTheSni()
    {
        using var rig = new InterceptRig(WithSecret());
        using SslStream g = rig.ConnectTls("other.test");
        // Domain fronting: a connection allowed for other.test asking for the host that gets the secret.
        Send(g, "GET /api/check HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 421 Misdirected Request", InterceptRig.ReadResponse(g), StringComparison.Ordinal);
        Assert.Empty(rig.Tls.Heads);
    }

    [Fact]
    public void Https_ANameTheRuleDoesNotName_GetsNoHeader()
    {
        using var rig = new InterceptRig(WithSecret());
        using SslStream g = rig.ConnectTls("other.test");
        Send(g, "GET /api/check HTTP/1.1\r\nHost: other.test\r\n\r\n");
        Assert.EndsWith("authorization=absent\n", InterceptRig.ReadResponse(g), StringComparison.Ordinal);
    }

    [Fact]
    public void Https_AnUpstreamThatFailsValidation_Is502()
    {
        // The upstream's certificate does not name evil.test.
        using var rig = new InterceptRig(Plain);
        using SslStream g = rig.ConnectTls("evil.test");
        Send(g, "GET / HTTP/1.1\r\nHost: evil.test\r\n\r\n");
        string resp = InterceptRig.ReadResponse(g);
        Assert.StartsWith("HTTP/1.1 502 Bad Gateway", resp, StringComparison.Ordinal);
        Assert.Contains("upstream TLS to evil.test:", resp, StringComparison.Ordinal);

        // Nor does the host's root store trust the test root: without the extra root the upstream is refused.
        using var strict = new InterceptRig(Plain, extraRoots: false);
        using SslStream g2 = strict.ConnectTls("upstream.test");
        Send(g2, "GET / HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 502 Bad Gateway", InterceptRig.ReadResponse(g2), StringComparison.Ordinal);
        Assert.Empty(strict.Tls.Heads);
    }

    [Fact]
    public void Https_WithoutSni_IsRefused()
    {
        using var rig = new InterceptRig(Plain);
        var ssl = new SslStream(rig.Connect(443), false, (_, _, _, _) => true);
        Assert.ThrowsAny<Exception>(() => ssl.AuthenticateAsClient(new SslClientAuthenticationOptions { TargetHost = "" }));
        Assert.Contains(rig.Log, static l => l.Contains("a TLS client that sent no server name", StringComparison.Ordinal));
        Assert.Equal(0, rig.Tls.Accepted);
    }

    [Fact]
    public void Connections_AreCapped_AndTheNextOneIsRefused()
    {
        using var rig = new InterceptRig(new HttpInterceptionOptions { MaxConnections = 1 });
        using Stream a = rig.Connect(80);
        Send(a, "GET / HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200", InterceptRig.ReadResponse(a), StringComparison.Ordinal);
        using Stream b = rig.Connect(80);
        Send(b, "GET / HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        Assert.Equal("", InterceptRig.ReadToEnd(b));
        Assert.Contains(rig.Log, static l => l.Contains("more than 1 intercepted connections", StringComparison.Ordinal));
        Assert.Equal(1, rig.Stats.Refused);
    }
}
