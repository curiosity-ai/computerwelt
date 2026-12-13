// The explicit HTTP proxy (HttpInterceptionOptions.ExplicitProxy) on the host,
// without a guest: a test client plays the guest against the proxy entry of
// the policy backend, with echo servers on this host's loopback upstream.
using System.Net.Security;
using System.Text;
using Computerwelt.Unkernel.Network;

namespace Computerwelt.Unkernel.Tests;

public class HttpProxyTests
{
    const string Secret = "s3cret-7d2f";

    static void Send(Stream s, string raw)
    {
        s.Write(Encoding.Latin1.GetBytes(raw));
        s.Flush();
    }

    static HttpInterceptionOptions Proxy(params HttpRule[] rules) => new() { ExplicitProxy = true, Rules = rules };

    static HttpInterceptionOptions WithSecret() => Proxy(
        new HttpRule
        {
            Name = "api",
            Scheme = "https",
            Host = "upstream.test",
            Path = "/api/",
            SetHeaders = [new HttpHeaderValue("Authorization", HttpSecret.FromValue(Secret), "Bearer ")],
        },
        new HttpRule { Name = "tag", Scheme = "http", Host = "upstream.test", AddHeaders = [new HttpHeaderValue("X-Sandbox", "guest-1")] });

    [Fact]
    public void AbsoluteForm_IsDecidedPerRequest_WithAnUpstreamPerAuthority_AndTheProxyFieldsDropped()
    {
        using var rig = new InterceptRig(WithSecret());
        using Stream g = rig.ConnectProxy();
        Send(g, "GET http://upstream.test/a?q=1 HTTP/1.1\r\nHost: upstream.test\r\nProxy-Connection: keep-alive\r\nProxy-Authorization: Basic Zm9vOmJhcg==\r\nAccept: */*\r\n\r\n");
        string a = InterceptRig.ReadResponse(g);
        Assert.StartsWith("HTTP/1.1 200 OK", a, StringComparison.Ordinal);
        Assert.Contains("GET /a?q=1 HTTP/1.1\r\nHost: upstream.test\r\nAccept: */*\r\nX-Sandbox: guest-1\r\n\r\n", a, StringComparison.Ordinal);
        Send(g, "GET http://other.test/b HTTP/1.1\r\nHost: other.test\r\n\r\n");
        string b = InterceptRig.ReadResponse(g);
        Assert.Contains("GET /b HTTP/1.1\r\nHost: other.test\r\n\r\n", b, StringComparison.Ordinal);
        Send(g, "GET http://upstream.test/c HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        Assert.Contains("GET /c HTTP/1.1\r\n", InterceptRig.ReadResponse(g), StringComparison.Ordinal);
        Assert.Equal(3, rig.Plain.Accepted);
        lock (rig.Asked)
        {
            Assert.Equal(["upstream.test", "other.test", "upstream.test"], rig.Asked.Where(static i => i.ViaProxy).Select(static i => i.Name!));
            Assert.All(rig.Asked, static i => Assert.Equal(SniffProtocol.Http, i.Protocol));
        }
        Assert.Equal(3, rig.Stats.HttpRequests);
    }

    [Fact]
    public void AbsoluteForm_AHostThePolicyRefuses_Is403_AndReachesNothing()
    {
        using var rig = new InterceptRig(Proxy());
        using Stream g = rig.ConnectProxy();
        Send(g, "GET http://denied.test/ HTTP/1.1\r\nHost: denied.test\r\n\r\n");
        string r = InterceptRig.ReadResponse(g);
        Assert.StartsWith("HTTP/1.1 403 Forbidden", r, StringComparison.Ordinal);
        Assert.Contains("X-Sandbox-Policy: deny\r\n", r, StringComparison.Ordinal);
        Assert.Equal(0, rig.Plain.Accepted);
        Assert.Contains(rig.Audit, static a => a.Action == "deny" && a.Rule == "network" && a.Host == "denied.test");
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.1")]
    [InlineData("10.0.2.2")]
    [InlineData("10.0.2.15")]
    [InlineData("[::1]")]
    public void AnAddressTheGuestCannotReach_IsRefused_ThoughThePolicyAllowsEverything(string host)
    {
        using var rig = new InterceptRig(Proxy());
        using Stream g = rig.ConnectProxy();
        Send(g, $"GET http://{host}:{rig.Plain.Port}/ HTTP/1.1\r\nHost: {host}:{rig.Plain.Port}\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 403 Forbidden", InterceptRig.ReadResponse(g), StringComparison.Ordinal);
        using Stream c = rig.ConnectProxy();
        Send(c, $"CONNECT {host}:{rig.Tls.Port} HTTP/1.1\r\nHost: {host}:{rig.Tls.Port}\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 403 Forbidden", InterceptRig.ReadResponse(c), StringComparison.Ordinal);
        Assert.Equal(0, rig.Plain.Accepted);
        Assert.Equal(0, rig.Tls.Accepted);
    }

    [Theory]
    [InlineData("GET /x HTTP/1.1\r\nHost: upstream.test\r\n\r\n", 400, "a proxy request needs an absolute target")]
    [InlineData("GET http://upstream.test/x HTTP/1.1\r\nHost: other.test\r\n\r\n", 400, "request target authority differs from Host")]
    [InlineData("GET http://upstream.test/x HTTP/1.1\r\nHost: upstream.test\r\n\r\nCONNECT upstream.test:443 HTTP/1.1\r\nHost: upstream.test:443\r\n\r\n", 405, "CONNECT is accepted only as the first request")]
    public void WhatAProxyDoesNotAccept_IsAnswered(string raw, int status, string reason)
    {
        using var rig = new InterceptRig(Proxy());
        using Stream g = rig.ConnectProxy();
        Send(g, raw);
        string all = InterceptRig.ReadToEnd(g);
        Assert.Contains($"HTTP/1.1 {status} ", all, StringComparison.Ordinal);
        Assert.Contains(reason, all, StringComparison.Ordinal);
    }

    [Fact]
    public void Connect_ThenTls_IsIntercepted_AndTheSecretInjected()
    {
        using var rig = new InterceptRig(WithSecret());
        using Stream g = rig.ConnectProxy();
        Send(g, "CONNECT upstream.test:443 HTTP/1.1\r\nHost: upstream.test:443\r\nProxy-Connection: keep-alive\r\n\r\n");
        Assert.Equal("HTTP/1.1 200 Connection established\r\n\r\n", InterceptRig.ReadResponse(g));
        using SslStream t = rig.TlsOver(g, "upstream.test");
        Send(t, "GET /api/check HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        Assert.EndsWith("authorization=valid\n", InterceptRig.ReadResponse(t), StringComparison.Ordinal);
        // The same connection, another path: the rule does not apply.
        Send(t, "GET /other/check HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        Assert.EndsWith("authorization=absent\n", InterceptRig.ReadResponse(t), StringComparison.Ordinal);
        // Domain fronting inside the tunnel: 421, as on the transparent path.
        Send(t, "GET /api/check HTTP/1.1\r\nHost: other.test\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 421 ", InterceptRig.ReadResponse(t), StringComparison.Ordinal);
        lock (rig.Asked) Assert.Contains(rig.Asked, static i => i.ViaProxy && i.Name == "upstream.test" && i.Port == 443 && i.Protocol is null);
    }

    [Fact]
    public void AbsoluteFormHttps_AsBusyboxSendsIt_GoesUpstreamOverValidatedTls_WithTheSecret()
    {
        using var rig = new InterceptRig(WithSecret());
        using Stream g = rig.ConnectProxy();
        Send(g, "GET https://upstream.test/api/check HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        Assert.EndsWith("authorization=valid\n", InterceptRig.ReadResponse(g), StringComparison.Ordinal);
        // The same authority over http is another upstream, and the https-only rule does not apply.
        Send(g, "GET http://upstream.test/api/check HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        Assert.EndsWith("authorization=absent\n", InterceptRig.ReadResponse(g), StringComparison.Ordinal);
        Assert.Equal(1, rig.Tls.Accepted);
        Assert.Equal(1, rig.Plain.Accepted);
        Assert.Contains(rig.Audit, static a => a.Scheme == "https" && a.Rule == "api" && a.Port == 443);
    }

    [Fact]
    public void Connect_WithoutAHostField_AsOlderClientsSendIt_IsAccepted()
    {
        using var rig = new InterceptRig(WithSecret());
        using Stream g = rig.ConnectProxy();
        Send(g, "CONNECT upstream.test:443 HTTP/1.0\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200 ", InterceptRig.ReadResponse(g), StringComparison.Ordinal);
        using SslStream t = rig.TlsOver(g, "upstream.test");
        Send(t, "GET /api/check HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        Assert.EndsWith("authorization=valid\n", InterceptRig.ReadResponse(t), StringComparison.Ordinal);
    }

    [Fact]
    public void Connect_ToAHostThePolicyRefuses_IsRefusedAtOnce()
    {
        using var rig = new InterceptRig(Proxy());
        using Stream g = rig.ConnectProxy();
        Send(g, "CONNECT denied.test:443 HTTP/1.1\r\nHost: denied.test:443\r\n\r\n");
        string r = InterceptRig.ReadToEnd(g);
        Assert.StartsWith("HTTP/1.1 403 Forbidden", r, StringComparison.Ordinal);
        Assert.Contains("denied.test:443 is not allowed by the network policy", r, StringComparison.Ordinal);
        Assert.Contains(rig.Audit, static a => a.Action == "deny" && a.Method == "CONNECT" && a.Host == "denied.test");
        Assert.Equal(0, rig.Tls.Accepted);
    }

    [Fact]
    public void Connect_ARefusalWithAReason_CarriesIt_InTheBodyAndTheStatusLine()
    {
        using var rig = new InterceptRig(Proxy());
        using Stream g = rig.ConnectProxy();
        Send(g, "CONNECT explained.test:443 HTTP/1.1\r\nHost: explained.test:443\r\n\r\n");
        string r = InterceptRig.ReadToEnd(g);
        Assert.StartsWith("HTTP/1.1 403 Forbidden: " + InterceptRig.ExplainedReason + "\r\n", r, StringComparison.Ordinal);
        Assert.EndsWith("\r\n\r\n" + InterceptRig.ExplainedReason + "\n", r, StringComparison.Ordinal);
        Assert.Contains("X-Sandbox-Policy: deny\r\n", r, StringComparison.Ordinal);
        Assert.Contains(rig.Audit, static a => a.Action == "deny" && a.Method == "CONNECT" && a.Host == "explained.test" && a.Reason == InterceptRig.ExplainedReason);
        Assert.Equal(0, rig.Tls.Accepted);
    }

    [Fact]
    public void AbsoluteForm_ARefusalWithAReason_CarriesIt_InTheBodyAndTheStatusLine()
    {
        using var rig = new InterceptRig(Proxy());
        using Stream g = rig.ConnectProxy();
        Send(g, "GET http://explained.test/x HTTP/1.1\r\nHost: explained.test\r\n\r\n");
        string r = InterceptRig.ReadResponse(g);
        Assert.StartsWith("HTTP/1.1 403 Forbidden: " + InterceptRig.ExplainedReason + "\r\n", r, StringComparison.Ordinal);
        Assert.EndsWith(InterceptRig.ExplainedReason + "\n", r, StringComparison.Ordinal);
        Assert.Equal(0, rig.Plain.Accepted);
    }

    [Fact]
    public void ARefusalWithoutAReason_SaysWhatItAlwaysSaid()
    {
        using var rig = new InterceptRig(Proxy());
        using Stream g = rig.ConnectProxy();
        Send(g, "GET http://denied.test/ HTTP/1.1\r\nHost: denied.test\r\n\r\n");
        string r = InterceptRig.ReadResponse(g);
        Assert.StartsWith("HTTP/1.1 403 Forbidden: denied.test:80 is not allowed by the network policy\r\n", r, StringComparison.Ordinal);
        Assert.EndsWith("denied.test:80 is not allowed by the network policy\n", r, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("line one\r\nline two", "line one line two")]
    [InlineData("  tabs\tand   spaces  ", "tabs and spaces")]
    [InlineData("caf\u00e9 \u2603 ok", "caf ok")]
    [InlineData("\u0000\u001b[31mred", "[31mred")]
    [InlineData("", "")]
    public void TheStatusLine_CarriesOnlyPrintableAsciiOnOneLine(string reason, string phrase) =>
        Assert.Equal(phrase, HttpSession.PhraseOf(reason));

    [Fact]
    public void TheStatusLine_IsCut_ButTheBodyKeepsTheWholeReason()
    {
        string reason = new string('a', 500);
        string r = Encoding.UTF8.GetString(HttpSession.PolicyRefusal(reason));
        string status = r[..r.IndexOf("\r\n", StringComparison.Ordinal)];
        Assert.Equal("HTTP/1.1 403 Forbidden: " + new string('a', HttpSession.MaxPhraseReason), status);
        Assert.EndsWith("\r\n\r\n" + reason + "\n", r, StringComparison.Ordinal);
    }

    [Fact]
    public void ABodyThatIsNotAscii_IsSentAsUtf8_WithItsLengthInBytes()
    {
        string r = Encoding.UTF8.GetString(HttpSession.PolicyRefusal("caf\u00e9"));
        Assert.Contains("Content-Length: 6\r\n", r, StringComparison.Ordinal);
        Assert.EndsWith("caf\u00e9\n", r, StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 403 Forbidden: caf\r\n", r, StringComparison.Ordinal);
    }

    [Fact]
    public void Connect_ATlsServerNameOtherThanTheConnectHost_IsRefused()
    {
        using var rig = new InterceptRig(WithSecret());
        using Stream g = rig.ConnectProxy();
        Send(g, "CONNECT other.test:443 HTTP/1.1\r\nHost: other.test:443\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200 ", InterceptRig.ReadResponse(g), StringComparison.Ordinal);
        Assert.ThrowsAny<Exception>(() => rig.TlsOver(g, "upstream.test"));
        Assert.Contains(rig.Audit, static a => a.Action == "error" && a.Reason == "the TLS server name differs from the CONNECT target");
        Assert.Equal(0, rig.Tls.Accepted);
    }

    [Fact]
    public void Connect_ThenPlainHttp_IsParsedForThatHost()
    {
        using var rig = new InterceptRig(WithSecret());
        using Stream g = rig.ConnectProxy();
        // The first request rides in the same segment as the CONNECT.
        Send(g, "CONNECT upstream.test:80 HTTP/1.1\r\nHost: upstream.test:80\r\n\r\nGET /x HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200 Connection established", InterceptRig.ReadResponse(g), StringComparison.Ordinal);
        Assert.Contains("X-Sandbox: guest-1\r\n", InterceptRig.ReadResponse(g), StringComparison.Ordinal);
        Send(g, "GET /x HTTP/1.1\r\nHost: other.test\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 421 ", InterceptRig.ReadResponse(g), StringComparison.Ordinal);
        Assert.Single(rig.Plain.Heads);
    }

    [Fact]
    public void TheProxy_IsOff_UnlessAsked_AndCountsAgainstMaxConnections()
    {
        using (var off = new InterceptRig(new HttpInterceptionOptions()))
        {
            Assert.Null(off.Backend.AcceptProxy(new NullEvents()));
        }
        using var rig = new InterceptRig(new HttpInterceptionOptions { ExplicitProxy = true, MaxConnections = 1 });
        using Stream a = rig.ConnectProxy();
        Send(a, "GET http://upstream.test/ HTTP/1.1\r\nHost: upstream.test\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200", InterceptRig.ReadResponse(a), StringComparison.Ordinal);
        Assert.ThrowsAny<IOException>(() => rig.ConnectProxy());
        Assert.Contains(rig.Log, static l => l.Contains("more than 1 intercepted connections", StringComparison.Ordinal));
    }

    [Fact]
    public void ProxyOptions_AreValidated()
    {
        Assert.ThrowsAny<ArgumentException>(() => HttpInterceptionState.Of(new HttpInterceptionOptions { ExplicitProxyPort = 53 }));
        Assert.ThrowsAny<ArgumentException>(() => HttpInterceptionState.Of(new HttpInterceptionOptions { ExplicitProxyPort = 0 }));
        Assert.ThrowsAny<ArgumentException>(() => HttpInterceptionState.Of(new HttpInterceptionOptions { Http2MaxConcurrentStreams = 0 }));
    }

    [Fact]
    public void TheGuestEnvironment_PointsAtTheProxy()
    {
        Dictionary<string, string> env = LinuxSandbox.ProxyEnvironment(3128);
        Assert.Equal("http://10.0.2.3:3128", env["http_proxy"]);
        Assert.Equal("http://10.0.2.3:3128", env["HTTPS_PROXY"]);
        Assert.Equal("localhost,127.0.0.1,::1,10.0.2.2,10.0.2.3", env["NO_PROXY"]);
        // A host that names any proxy variable, in any case, gets none of these.
        Assert.True(LinuxSandbox.HostSetsAProxy(new Dictionary<string, string> { ["No_Proxy"] = "x" }));
        Assert.False(LinuxSandbox.HostSetsAProxy(new Dictionary<string, string> { ["PROXYISH"] = "x" }));
    }

    sealed class NullEvents : INetConnectionEvents
    {
        public void OnConnect() { }
        public void OnData(ReadOnlyMemory<byte> data) { }
        public void OnEnd() { }
        public void OnDrain() { }
        public void OnClose(Exception? error) { }
    }
}
