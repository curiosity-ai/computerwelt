// HTTP/2 on the guest side of interception (HttpInterceptionOptions.Http2), on
// the host: a .NET HttpClient forced to HTTP/2 playing the guest, raw frames for
// what a well-behaved client never sends (the known attacks on HTTP/2 servers),
// HPACK against RFC 7541's own examples, and a Kestrel origin on loopback for
// HTTP/2 upstream. The base image has no HTTP/2 client, so none of this runs in
// a guest.
using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Computerwelt.Unkernel.Network;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using H2 = Computerwelt.Unkernel.Network.Http2Session;

namespace Computerwelt.Unkernel.Tests;

/// <summary>A raw HTTP/2 client over an intercepted TLS connection.</summary>
internal sealed class H2Raw : IDisposable
{
    public readonly SslStream S;
    readonly HpackDecoder _dec = new(4096);
    readonly HpackFields _f = new();

    public H2Raw(InterceptRig rig, bool preface = true, string sni = "upstream.test")
    {
        S = rig.TlsOver(rig.Connect(443), sni, SslApplicationProtocol.Http2, SslApplicationProtocol.Http11);
        Assert.Equal(SslApplicationProtocol.Http2, S.NegotiatedApplicationProtocol);
        if (preface)
        {
            S.Write("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8);
            Frame(H2.Settings, 0, 0, []);
        }
    }

    public static byte[] Make(byte type, byte flags, int sid, ReadOnlySpan<byte> p)
    {
        var b = new byte[9 + p.Length];
        H2.FrameHeader(b, p.Length, type, flags, sid);
        p.CopyTo(b.AsSpan(9));
        return b;
    }

    public void Frame(byte type, byte flags, int sid, ReadOnlySpan<byte> p) => Write(Make(type, flags, sid, p));

    public void Write(byte[] b)
    {
        S.Write(b);
        S.Flush();
    }

    public static byte[] Block(params (string Name, string Value)[] fields)
    {
        var w = new ArrayBufferWriter<byte>();
        foreach ((string n, string v) in fields) HpackEncoder.WriteField(Encoding.ASCII.GetBytes(n), Encoding.Latin1.GetBytes(v), w);
        return w.WrittenSpan.ToArray();
    }

    public static (string, string)[] Get(string path, string authority = "upstream.test", string method = "GET", params (string, string)[] more) =>
        [(":method", method), (":scheme", "https"), (":path", path), (":authority", authority), .. more];

    public void Request(int sid, (string, string)[] fields, bool end = true) =>
        Frame(H2.Headers, (byte)(H2.EndHeaders | (end ? H2.EndStream : 0)), sid, Block(fields));

    public (byte Type, byte Flags, int Sid, byte[] P)? Next()
    {
        var h = new byte[9];
        int got = 0;
        while (got < 9)
        {
            int k;
            try
            {
                k = S.Read(h, got, 9 - got);
            }
            catch (IOException)
            {
                return null;
            }
            if (k == 0) return null;
            got += k;
        }
        int len = (h[0] << 16) | (h[1] << 8) | h[2];
        var p = new byte[len];
        S.ReadExactly(p);
        return (h[3], h[4], (int)(BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(5)) & 0x7FFFFFFF), p);
    }

    public sealed record Response(int Status, Dictionary<string, string> Fields, string Body, int Reset, int GoAway);

    /// <summary>Reads until stream <paramref name="sid"/> ends (or is reset, or the connection goes away).</summary>
    public Response Read(int sid)
    {
        int status = 0;
        var fields = new Dictionary<string, string>();
        var body = new StringBuilder();
        while (Next() is var (type, flags, id, p))
        {
            if (type == H2.Settings && (flags & H2.Ack) == 0) Frame(H2.Settings, H2.Ack, 0, []);
            if (type == H2.GoAway) return new Response(status, fields, body.ToString(), -1, (int)BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(4)));
            if (id != sid) continue;
            if (type == H2.RstStream) return new Response(status, fields, body.ToString(), (int)BinaryPrimitives.ReadUInt32BigEndian(p), -1);
            if (type == H2.Headers)
            {
                _dec.Decode(p, _f, 1000, 1 << 20);
                for (int i = 0; i < _f.Count; i++)
                {
                    string n = Encoding.ASCII.GetString(_f.Name(i)), v = Encoding.Latin1.GetString(_f.Value(i));
                    if (n == ":status") status = int.Parse(v, System.Globalization.CultureInfo.InvariantCulture);
                    else fields[n] = v;
                }
            }
            if (type == H2.Data && p.Length > 0)
            {
                body.Append(Encoding.Latin1.GetString(p));
                var inc = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(inc, (uint)p.Length);
                Write([.. Make(H2.WindowUpdate, 0, 0, inc), .. Make(H2.WindowUpdate, 0, sid, inc)]);
            }
            if ((type == H2.Data || type == H2.Headers) && (flags & H2.EndStream) != 0) return new Response(status, fields, body.ToString(), -1, -1);
        }
        return new Response(status, fields, body.ToString(), -1, -2);
    }

    /// <summary>The GOAWAY's error code; -1 when the connection ended without one.</summary>
    public int ExpectGoAway()
    {
        while (Next() is var (type, _, _, p))
        {
            if (type == H2.GoAway) return (int)BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(4));
        }
        return -1;
    }

    public void Dispose()
    {
        _f.Dispose();
        S.Dispose();
    }
}

public sealed class Http2InterceptionTests
{
    const string Secret = "s3cret-7d2f";

    static HttpInterceptionOptions H2Options(int maxStreams = 100) => new()
    {
        Http2 = true,
        Http2MaxConcurrentStreams = maxStreams,
        ExplicitProxy = true,
        Rules =
        [
            new HttpRule { Name = "no-admin", Action = HttpRuleAction.Deny, Host = "upstream.test", Path = "/admin", Status = 451, Body = "no admin here" },
            new HttpRule
            {
                Name = "api",
                Scheme = "https",
                Host = "upstream.test",
                Path = "/api/",
                SetHeaders = [new HttpHeaderValue("Authorization", HttpSecret.FromValue(Secret), "Bearer ")],
                AddHeaders = [new HttpHeaderValue("X-Sandbox", "guest-1")],
            },
            new HttpRule { Name = "tag", Host = "upstream.test", AddHeaders = [new HttpHeaderValue("X-Sandbox", "guest-1")], RemoveHeaders = ["X-Drop"] },
        ],
    };

    static RemoteCertificateValidationCallback TrustOnly(X509Certificate2 root) => (_, cert, _, errors) =>
    {
        if (cert is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0) return false;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        return chain.Build(cert as X509Certificate2 ?? X509CertificateLoader.LoadCertificate(cert.GetRawCertData()));
    };

    /// <summary>An HttpClient that speaks HTTP/2 only, over connections <paramref name="connect"/> opens, trusting the sandbox CA.</summary>
    static HttpClient Client(InterceptRig rig, Func<Stream> connect) => new(new SocketsHttpHandler
    {
        ConnectCallback = (_, ct) => new ValueTask<Stream>(Task.Run(connect, ct)),
        SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = TrustOnly(rig.CA.Certificate) },
        UseProxy = false,
    })
    {
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        Timeout = TimeSpan.FromSeconds(30),
    };

    [Fact]
    public async Task HttpClient_OverHttp2_GetsTheSecretInjected_TheDenyRule_AndBodies()
    {
        using var rig = new InterceptRig(H2Options());
        using HttpClient c = Client(rig, () => rig.Connect(443));

        using HttpResponseMessage api = await c.GetAsync(new Uri("https://upstream.test/api/check"));
        Assert.Equal(HttpVersion.Version20, api.Version);
        Assert.Equal(HttpStatusCode.OK, api.StatusCode);
        string check = await api.Content.ReadAsStringAsync();
        Assert.Contains("authorization=valid", check, StringComparison.Ordinal);
        Assert.Contains("x-sandbox", check, StringComparison.Ordinal);

        var req = new HttpRequestMessage(HttpMethod.Get, new Uri("https://upstream.test/echo"));
        req.Headers.Add("X-Drop", "gone");
        req.Headers.Add("Cookie", "a=1");
        using HttpResponseMessage echo = await c.SendAsync(req);
        string head = await echo.Content.ReadAsStringAsync();
        Assert.Contains("X-Sandbox: guest-1\r\n", head, StringComparison.Ordinal);
        Assert.DoesNotContain("X-Drop", head, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Authorization", head, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Secret, head, StringComparison.Ordinal);
        Assert.Contains("Host: upstream.test\r\n", head, StringComparison.Ordinal);

        int before = rig.Tls.Heads.Count;
        using HttpResponseMessage admin = await c.GetAsync(new Uri("https://upstream.test/admin/users"));
        Assert.Equal((HttpStatusCode)451, admin.StatusCode);
        Assert.Equal("no admin here", await admin.Content.ReadAsStringAsync());
        Assert.Equal("deny", admin.Headers.GetValues("x-sandbox-policy").Single());
        Assert.Equal(before, rig.Tls.Heads.Count);

        using HttpResponseMessage post = await c.PostAsync(new Uri("https://upstream.test/echo"), new StringContent("hello, upstream"));
        Assert.Equal("15", post.Headers.GetValues("X-Body-Length").Single());
        lock (rig.Tls.Heads) Assert.Equal("hello, upstream", rig.Tls.Bodies[^1]);

        // A body larger than every window, both ways.
        byte[] big = new byte[3 << 20];
        new Random(7).NextBytes(big);
        using HttpResponseMessage up = await c.PostAsync(new Uri("https://upstream.test/echo"), new ByteArrayContent(big));
        Assert.Equal((3 << 20).ToString(System.Globalization.CultureInfo.InvariantCulture), up.Headers.GetValues("X-Body-Length").Single());
        byte[] down = await c.GetByteArrayAsync(new Uri("https://upstream.test/big?n=5000000"));
        Assert.Equal(5000000, down.Length);

        // Streams at once on the one connection.
        var all = new Task<HttpResponseMessage>[40];
        for (int i = 0; i < all.Length; i++) all[i] = c.GetAsync(new Uri($"https://upstream.test/api/check?i={i}"));
        foreach (HttpResponseMessage m in await Task.WhenAll(all))
        {
            using (m)
            {
                string s = await m.Content.ReadAsStringAsync();
                Assert.True(m.StatusCode == HttpStatusCode.OK, s + string.Join("\n", rig.Log));
                Assert.Contains("authorization=valid", s, StringComparison.Ordinal);
            }
        }

        lock (rig.Audit)
        {
            Assert.Contains(rig.Audit, r => r is { Action: "allow", Scheme: "https", Rule: "api", Path: "/api/check" });
            Assert.Contains(rig.Audit, r => r is { Action: "deny", Rule: "no-admin", Status: 451, Path: "/admin/users" });
        }
    }

    [Fact]
    public async Task HttpClient_OverHttp2_InsideAConnectTunnel()
    {
        using var rig = new InterceptRig(H2Options());
        using HttpClient c = Client(rig, () =>
        {
            Stream g = rig.ConnectProxy();
            g.Write("CONNECT upstream.test:443 HTTP/1.1\r\nHost: upstream.test:443\r\n\r\n"u8);
            g.Flush();
            Assert.StartsWith("HTTP/1.1 200 ", InterceptRig.ReadResponse(g), StringComparison.Ordinal);
            return g;
        });
        using HttpResponseMessage r = await c.GetAsync(new Uri("https://upstream.test/api/check"));
        Assert.Equal(HttpVersion.Version20, r.Version);
        Assert.Contains("authorization=valid", await r.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using HttpResponseMessage admin = await c.GetAsync(new Uri("https://upstream.test/admin"));
        Assert.Equal((HttpStatusCode)451, admin.StatusCode);
    }

    [Fact]
    public async Task Http2Upstream_WhenTheOriginOffersIt()
    {
        WebApplicationBuilder b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l =>
        {
            l.Protocols = HttpProtocols.Http1AndHttp2;
            l.UseHttps(TestPki.Pair.Value.Server);
        }));
        await using WebApplication app = b.Build();
        app.Run(ctx => ctx.Response.WriteAsync(
            $"protocol={ctx.Request.Protocol}\nauthorization={(ctx.Request.Headers.Authorization == "Bearer " + Secret ? "valid" : "invalid")}\nhost={ctx.Request.Host}\nsandbox={ctx.Request.Headers["X-Sandbox"]}\n"));
        await app.StartAsync();
        int port = new Uri(app.Urls.First()).Port;

        using var rig = new InterceptRig(H2Options(), tlsPort: port);
        using HttpClient c = Client(rig, () => rig.Connect(443));
        string body = await c.GetStringAsync(new Uri("https://upstream.test/api/x"));
        Assert.Contains("protocol=HTTP/2\n", body, StringComparison.Ordinal);
        Assert.Contains("authorization=valid\n", body, StringComparison.Ordinal);
        Assert.Contains("host=upstream.test\n", body, StringComparison.Ordinal);
        Assert.Contains("sandbox=guest-1\n", body, StringComparison.Ordinal);

        // An HTTP/1.1 guest goes upstream as HTTP/1.1, as before.
        using SslStream g = rig.TlsOver(rig.Connect(443), "upstream.test");
        Assert.Equal(SslApplicationProtocol.Http11, g.NegotiatedApplicationProtocol);
        g.Write("GET /api/y HTTP/1.1\r\nHost: upstream.test\r\nConnection: close\r\n\r\n"u8);
        g.Flush();
        string r = InterceptRig.ReadResponse(g);
        Assert.Contains("protocol=HTTP/1.1\n", r, StringComparison.Ordinal);
        Assert.Contains("authorization=valid\n", r, StringComparison.Ordinal);
    }

    [Fact]
    public void TraceUnderASecretRule_Is405_AndAPathWithAnEncodedSlashIs400()
    {
        using var rig = new InterceptRig(H2Options());
        using var h = new H2Raw(rig);
        h.Request(1, H2Raw.Get("/api/echo", method: "TRACE"));
        H2Raw.Response r = h.Read(1);
        Assert.Equal(405, r.Status);
        Assert.DoesNotContain(Secret, r.Body, StringComparison.Ordinal);
        h.Request(3, H2Raw.Get("/x%2Fadmin"));
        Assert.Equal(400, h.Read(3).Status);
        h.Request(5, H2Raw.Get("/x/..;/admin"));
        Assert.Equal(400, h.Read(5).Status);
        Assert.Empty(rig.Tls.Heads);
    }

    [Fact]
    public void Http2_IsOffered_OnlyWhenAsked()
    {
        using var rig = new InterceptRig(new HttpInterceptionOptions());
        using SslStream g = rig.ConnectTls("upstream.test");
        Assert.Equal(SslApplicationProtocol.Http11, g.NegotiatedApplicationProtocol);
    }

    [Fact]
    public void TheServersSettings_AdvertiseItsLimits()
    {
        using var rig = new InterceptRig(H2Options(maxStreams: 7));
        using var h = new H2Raw(rig);
        var (type, _, _, p) = h.Next()!.Value;
        Assert.Equal(H2.Settings, type);
        var s = new Dictionary<int, uint>();
        for (int i = 0; i < p.Length; i += 6) s[BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(i))] = BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(i + 2));
        Assert.Equal(4096u, s[1]);
        Assert.Equal(0u, s[2]);
        Assert.Equal(7u, s[3]);
        Assert.Equal((uint)H2.StreamWindow, s[4]);
        Assert.Equal(64u << 10, s[6]);
        var (wtype, _, wsid, wp) = h.Next()!.Value;
        Assert.Equal(H2.WindowUpdate, wtype);
        Assert.Equal(0, wsid);
        Assert.Equal((uint)(H2.ConnectionWindow - 65535), BinaryPrimitives.ReadUInt32BigEndian(wp));
    }

    [Theory]
    [InlineData("other.test", 421)]
    [InlineData("upstream.test:8443", 421)]
    [InlineData("upstream.test:443", 200)]
    [InlineData("UPSTREAM.test", 200)]
    public void AnAuthorityOtherThanTheServerName_Is421_OnThatStreamOnly(string authority, int status)
    {
        using var rig = new InterceptRig(H2Options());
        using var h = new H2Raw(rig);
        h.Request(1, H2Raw.Get("/x", authority));
        H2Raw.Response r = h.Read(1);
        Assert.Equal(status, r.Status);
        h.Request(3, H2Raw.Get("/y"));
        Assert.Equal(200, h.Read(3).Status);
        if (status == 421)
        {
            lock (rig.Tls.Heads) Assert.DoesNotContain(rig.Tls.Heads, x => x.StartsWith("GET /x ", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void AHostFieldDisagreeingWithTheAuthority_Is400()
    {
        using var rig = new InterceptRig(H2Options());
        using var h = new H2Raw(rig);
        h.Request(1, H2Raw.Get("/x", "upstream.test", "GET", ("host", "other.test")));
        Assert.Equal(400, h.Read(1).Status);
        // Host alone stands for the authority, as HTTP/1.1 does.
        h.Request(3, [(":method", "GET"), (":scheme", "https"), (":path", "/h"), ("host", "upstream.test")]);
        Assert.Equal(200, h.Read(3).Status);
        // A deny rule sees the path of an HTTP/2 request as it sees HTTP/1.1's.
        h.Request(5, H2Raw.Get("/admin"));
        H2Raw.Response d = h.Read(5);
        Assert.Equal(451, d.Status);
        Assert.Equal("deny", d.Fields["x-sandbox-policy"]);
    }

    [Theory]
    [InlineData("X-Upper", "v")]
    [InlineData("connection", "close")]
    [InlineData("transfer-encoding", "chunked")]
    [InlineData("te", "gzip")]
    [InlineData("x-bad", "a\r\nb")]
    [InlineData(":unknown", "v")]
    public void AMalformedRequest_ResetsItsStream_AndTheConnectionGoesOn(string name, string value)
    {
        using var rig = new InterceptRig(H2Options());
        using var h = new H2Raw(rig);
        (string, string)[] f = name.StartsWith(':') ? [(name, value), .. H2Raw.Get("/m")] : H2Raw.Get("/m", "upstream.test", "GET", (name, value));
        h.Request(1, f);
        Assert.Equal(H2.ProtocolError, h.Read(1).Reset);
        h.Request(3, H2Raw.Get("/ok"));
        Assert.Equal(200, h.Read(3).Status);
    }

    [Theory]
    [InlineData("CONNECT", 405)]
    [InlineData("GET http", 400)]
    [InlineData("GET /a/../b", 400)]
    public void RequestsServedOnlyOverHttp11_AreRefusedPerStream(string what, int status)
    {
        using var rig = new InterceptRig(H2Options());
        using var h = new H2Raw(rig);
        (string, string)[] f = what switch
        {
            "CONNECT" => [(":method", "CONNECT"), (":authority", "upstream.test:443")],
            "GET http" => [(":method", "GET"), (":scheme", "http"), (":path", "/"), (":authority", "upstream.test")],
            _ => H2Raw.Get("/a/../b"),
        };
        h.Request(1, f);
        Assert.Equal(status, h.Read(1).Status);
    }

    [Fact]
    public void AnHpackBomb_DecodesToAHeaderListTooLarge_431_AndTheTableStaysInStep()
    {
        using var rig = new InterceptRig(H2Options());
        using var h = new H2Raw(rig);
        // One 4 KB entry in the dynamic table, then referenced a hundred times: 300 bytes that decode to 400 KB.
        var w = new ArrayBufferWriter<byte>();
        w.Write(H2Raw.Block(H2Raw.Get("/bomb")));
        HpackEncoder.WriteInt(0, 6, 0x40, w);
        HpackEncoder.WriteInt(6, 7, 0, w);
        w.Write("x-bomb"u8);
        HpackEncoder.WriteInt(4000, 7, 0, w);
        w.Write(new byte[4000].Select(_ => (byte)'a').ToArray());
        for (int i = 0; i < 100; i++) w.Write<byte>([0x80 | 62]);
        h.Frame(H2.Headers, H2.EndHeaders | H2.EndStream, 1, w.WrittenSpan);
        Assert.Equal(431, h.Read(1).Status);
        // The entry is in the table: a reference to it now decodes (and passes).
        h.Frame(H2.Headers, H2.EndHeaders | H2.EndStream, 3, [.. H2Raw.Block(H2Raw.Get("/after")), 0x80 | 62]);
        Assert.Equal(200, h.Read(3).Status);
        lock (rig.Tls.Heads) Assert.Contains(rig.Tls.Heads, x => x.StartsWith("GET /after ", StringComparison.Ordinal) && x.Contains("x-bomb: aaaa", StringComparison.OrdinalIgnoreCase));
    }

    public static TheoryData<string> ConnectionErrors => new()
    {
        "bad preface", "frame too large", "even stream id", "push promise", "data on idle stream",
        "window overflow", "zero window update", "huffman padding", "table size above advertised", "index past table",
        "frame inside header block", "headers on stream 0",
    };

    [Theory]
    [MemberData(nameof(ConnectionErrors))]
    public void ProtocolViolations_AreConnectionErrors(string what)
    {
        using var rig = new InterceptRig(H2Options());
        using var h = new H2Raw(rig, preface: what != "bad preface");
        var inc = new byte[4];
        int expected = H2.ProtocolError;
        switch (what)
        {
            case "bad preface":
                h.Write("GET / HTTP/1.1\r\nHost: upstream.test\r\n\r\n"u8.ToArray());
                break;
            case "frame too large":
                h.Frame(H2.Data, 0, 1, new byte[H2.MaxFrame + 1]);
                expected = H2.FrameSizeError;
                break;
            case "even stream id":
                h.Request(2, H2Raw.Get("/"));
                break;
            case "push promise":
                h.Frame(H2.PushPromise, H2.EndHeaders, 1, [0, 0, 0, 2]);
                break;
            case "data on idle stream":
                h.Frame(H2.Data, H2.EndStream, 5, "x"u8);
                break;
            case "window overflow":
                BinaryPrimitives.WriteUInt32BigEndian(inc, 0x7FFFFFFF);
                h.Frame(H2.WindowUpdate, 0, 0, inc);
                expected = H2.FlowControlError;
                break;
            case "zero window update":
                h.Frame(H2.WindowUpdate, 0, 0, inc);
                break;
            case "huffman padding":
                // :path, Huffman-coded, one byte of zero bits: padding must be the EOS prefix (all ones).
                h.Frame(H2.Headers, H2.EndHeaders | H2.EndStream, 1, [.. H2Raw.Block((":method", "GET"), (":scheme", "https"), (":authority", "upstream.test")), 0x04, 0x81, 0x00]);
                expected = H2.CompressionError;
                break;
            case "table size above advertised":
            {
                var w = new ArrayBufferWriter<byte>();
                HpackEncoder.WriteInt(8192, 5, 0x20, w);
                h.Frame(H2.Headers, H2.EndHeaders | H2.EndStream, 1, [.. w.WrittenSpan, .. H2Raw.Block(H2Raw.Get("/"))]);
                expected = H2.CompressionError;
                break;
            }
            case "index past table":
                h.Frame(H2.Headers, H2.EndHeaders | H2.EndStream, 1, [.. H2Raw.Block(H2Raw.Get("/")), 0x80 | 70]);
                expected = H2.CompressionError;
                break;
            case "frame inside header block":
                h.Frame(H2.Headers, 0, 1, H2Raw.Block(H2Raw.Get("/")));
                h.Frame(H2.Ping, 0, 0, new byte[8]);
                break;
            case "headers on stream 0":
                h.Request(0, H2Raw.Get("/"));
                break;
        }
        Assert.Equal(expected, h.ExpectGoAway());
    }

    [Theory]
    [InlineData("ping flood")]          // CVE-2019-9512
    [InlineData("settings flood")]      // CVE-2019-9515
    [InlineData("empty data flood")]    // CVE-2019-9518
    [InlineData("rapid reset")]         // CVE-2023-44487
    [InlineData("continuation flood")]  // CVE-2024-27316
    [InlineData("huge header block")]
    [InlineData("priority flood")]
    public void KnownAttacks_EndInGoAwayEnhanceYourCalm(string attack)
    {
        using var rig = new InterceptRig(H2Options());
        using var h = new H2Raw(rig);
        var all = new MemoryStream();
        void Add(byte[] f) => all.Write(f);
        switch (attack)
        {
            case "ping flood":
                for (int i = 0; i < 1500; i++) Add(H2Raw.Make(H2.Ping, 0, 0, new byte[8]));
                break;
            case "settings flood":
                for (int i = 0; i < 1500; i++) Add(H2Raw.Make(H2.Settings, 0, 0, []));
                break;
            case "empty data flood":
                Add(H2Raw.Make(H2.Headers, H2.EndHeaders, 1, H2Raw.Block(H2Raw.Get("/echo", "upstream.test", "POST"))));
                for (int i = 0; i < 1500; i++) Add(H2Raw.Make(H2.Data, 0, 1, []));
                break;
            case "rapid reset":
                byte[] cancel = [0, 0, 0, H2.Cancel];
                for (int i = 0; i < 1500; i++)
                {
                    Add(H2Raw.Make(H2.Headers, H2.EndHeaders | H2.EndStream, 2 * i + 1, H2Raw.Block(H2Raw.Get("/r"))));
                    Add(H2Raw.Make(H2.RstStream, 0, 2 * i + 1, cancel));
                }
                break;
            case "continuation flood":
                Add(H2Raw.Make(H2.Headers, 0, 1, H2Raw.Block(H2Raw.Get("/"))));
                for (int i = 0; i < 1000; i++) Add(H2Raw.Make(H2.Continuation, 0, 1, "a"u8));
                break;
            case "huge header block":
                Add(H2Raw.Make(H2.Headers, 0, 1, H2Raw.Block(H2Raw.Get("/"))));
                for (int i = 0; i < 12; i++) Add(H2Raw.Make(H2.Continuation, 0, 1, new byte[H2.MaxFrame]));
                break;
            case "priority flood":
                for (int i = 0; i < 1500; i++) Add(H2Raw.Make(H2.Priority, 0, 2 * i + 1, [0, 0, 0, 0, 16]));
                break;
        }
        try
        {
            h.Write(all.ToArray());
        }
        catch (IOException)
        {
            // The server may close before the whole attack is written.
        }
        Assert.Equal(H2.EnhanceYourCalm, h.ExpectGoAway());
        if (attack == "rapid reset")
        {
            // Reset streams kept their slots: far fewer requests went upstream than were opened.
            lock (rig.Tls.Heads) Assert.True(rig.Tls.Heads.Count < 1100, $"{rig.Tls.Heads.Count} requests went upstream");
        }
    }

    [Fact]
    public void StreamsPastTheLimit_AreRefused_AndResetStreamsHoldTheirSlotUntilTheyEnd()
    {
        using var rig = new InterceptRig(H2Options(maxStreams: 2));
        using var h = new H2Raw(rig);
        // Two requests whose bodies never end hold both slots.
        h.Request(1, H2Raw.Get("/hold", "upstream.test", "POST"), end: false);
        h.Request(3, H2Raw.Get("/hold", "upstream.test", "POST"), end: false);
        h.Request(5, H2Raw.Get("/third"));
        Assert.Equal(H2.RefusedStream, h.Read(5).Reset);
        // Ending one body frees its slot once its response is done.
        h.Frame(H2.Data, H2.EndStream, 1, "done"u8);
        Assert.Equal(200, h.Read(1).Status);
        // The slot frees just after the response's last frame is queued.
        H2Raw.Response r = new(0, [], "", H2.RefusedStream, -1);
        for (int sid = 7; sid < 207 && r.Reset == H2.RefusedStream; sid += 2)
        {
            h.Request(sid, H2Raw.Get("/fourth"));
            r = h.Read(sid);
            if (r.Reset == H2.RefusedStream) Thread.Sleep(10);
        }
        Assert.Equal(200, r.Status);
    }

    [Fact]
    public void ABodyLongerThanItsContentLength_ResetsTheStream()
    {
        using var rig = new InterceptRig(H2Options());
        using var h = new H2Raw(rig);
        h.Request(1, H2Raw.Get("/echo", "upstream.test", "POST", ("content-length", "3")), end: false);
        h.Frame(H2.Data, H2.EndStream, 1, "toolong"u8);
        Assert.Equal(H2.ProtocolError, h.Read(1).Reset);
        h.Request(3, H2Raw.Get("/ok"));
        Assert.Equal(200, h.Read(3).Status);
    }

    // --- HPACK ------------------------------------------------------------------

    static byte[] Hex(string s) => Convert.FromHexString(s.Replace(" ", "", StringComparison.Ordinal));

    static string[] Decode(HpackDecoder d, string hex)
    {
        using var f = new HpackFields();
        d.Decode(Hex(hex), f, 100, 1 << 16);
        var r = new string[f.Count];
        for (int i = 0; i < f.Count; i++) r[i] = Encoding.ASCII.GetString(f.Name(i)) + ": " + Encoding.ASCII.GetString(f.Value(i));
        return r;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Hpack_DecodesRfc7541sRequestExamples(bool huffman)
    {
        // RFC 7541 C.3 (literals) and C.4 (Huffman): three requests on one connection.
        string[] blocks = huffman
            ? ["8286 8441 8cf1 e3c2 e5f2 3a6b a0ab 90f4 ff", "8286 84be 5886 a8eb 1064 9cbf", "8287 85bf 4088 25a8 49e9 5ba9 7d7f 8925 a849 e95b b8e8 b4bf"]
            : ["8286 8441 0f77 7777 2e65 7861 6d70 6c65 2e63 6f6d", "8286 84be 5808 6e6f 2d63 6163 6865", "8287 85bf 400a 6375 7374 6f6d 2d6b 6579 0c63 7573 746f 6d2d 7661 6c75 65"];
        var d = new HpackDecoder(4096);
        Assert.Equal([":method: GET", ":scheme: http", ":path: /", ":authority: www.example.com"], Decode(d, blocks[0]));
        Assert.Equal(57, d.TableSize);
        Assert.Equal([":method: GET", ":scheme: http", ":path: /", ":authority: www.example.com", "cache-control: no-cache"], Decode(d, blocks[1]));
        Assert.Equal(110, d.TableSize);
        Assert.Equal([":method: GET", ":scheme: https", ":path: /index.html", ":authority: www.example.com", "custom-key: custom-value"], Decode(d, blocks[2]));
        Assert.Equal(164, d.TableSize);
    }

    [Fact]
    public void Hpack_EvictsToItsCapacity_AndASizeUpdateComesFirstOnly()
    {
        var d = new HpackDecoder(4096);
        Decode(d, "8286 8441 0f77 7777 2e65 7861 6d70 6c65 2e63 6f6d");
        Assert.Equal(57, d.TableSize);
        Decode(d, "20 82");                       // size 0: the table empties
        Assert.Equal(0, d.TableSize);
        Assert.Throws<HpackException>(() => Decode(d, "82 20"));
        Assert.Throws<HpackException>(() => Decode(d, "3f e1 3f"));  // 31 + 97 + 63*128 > 4096
        Assert.Throws<HpackException>(() => Decode(d, "80"));        // index 0
        Assert.Throws<HpackException>(() => Decode(d, "ff ff ff ff ff 0f"));  // an integer past 2^24
        Assert.Throws<HpackException>(() => Decode(d, "04 85 61"));  // a string past its block
    }

    [Fact]
    public void Hpack_TheListLimitsMarkOverflow_WithoutKeepingTheFields()
    {
        var d = new HpackDecoder(4096);
        using var f = new HpackFields();
        d.Decode(Hex("8286 8441 0f77 7777 2e65 7861 6d70 6c65 2e63 6f6d"), f, 3, 1 << 16);
        Assert.True(f.Overflow);
        Assert.Equal(3, f.Count);
        d.Decode(Hex("8286"), f, 100, 40);
        Assert.True(f.Overflow);
        d.Decode(Hex("82"), f, 100, 1 << 16);
        Assert.False(f.Overflow);
        Assert.Equal(1, f.Count);
    }

    [Fact]
    public void Huffman_RoundTrips_AndRefusesBadPaddingAndEos()
    {
        var rnd = new Random(3);
        for (int n = 0; n < 300; n++)
        {
            byte[] s = new byte[rnd.Next(0, 64)];
            rnd.NextBytes(s);
            byte[] code = Huffman.Encode(s);
            byte[] back = new byte[code.Length * 8 / 5 + 1];
            int k = Huffman.Decode(code, back);
            Assert.Equal(s, back[..k]);
        }
        byte[] dst = new byte[64];
        Assert.Throws<HpackException>(() => Huffman.Decode([0x00], dst));               // padding not all ones
        Assert.Throws<HpackException>(() => Huffman.Decode([0x1F, 0xFF], dst));         // 'a' then more than 7 bits of padding
        Assert.Throws<HpackException>(() => Huffman.Decode([0xFF, 0xFF, 0xFF, 0xFF], dst)); // the EOS symbol
        Assert.Equal(1, Huffman.Decode([0x1F], dst));                                    // 'a' (00011) and 3 bits of padding
    }
}
