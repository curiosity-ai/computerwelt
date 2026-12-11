// The HTTP interception stage of the guest's network: what gvx's
// HttpProxyEngine (src/Gvx.Netbackend/HttpProxy/HttpProxyEngine.cs, the same
// organisation's sandbox) does for its NAT forwarder, here for the policy
// backend (NetPolicyBackend).
//
// The policy decides a sniffed connection first (443 as TLS, 80 as HTTP);
// one it allows comes here instead of going straight to the inner backend.
// This end accepts it, terminates the guest's TLS with a leaf for the name
// the guest sent (its SNI), and runs a session (HttpSession) on two threads
// of its own; the session's upstream is a new connection through the same
// inner backend to where the policy said (so Hosts, HttpRoutes, a host
// backend and DirectBackend's refusal to connect a name to loopback all
// apply), and for HTTPS a new TLS connection to the guest's name, validated
// against the host's roots. The guest's only way out is this stack, so it
// cannot go around the stage.
//
// The explicit proxy (HttpInterceptionOptions.ExplicitProxy) is gvx's: a
// listener on the DNS address, absolute-form requests decided per request
// with a new upstream per authority, or one CONNECT per connection, refused
// at once when the network's policy would refuse a connection there, then
// TLS (its server name must be the CONNECT host) or HTTP for that host.
// Every endpoint a proxy request names is put to the same policy, with the
// stack's address rules (NetPolicyBackend.ProxyTarget).
//
// Not taken from gvx: classification of other ports and UDP (the network's
// policy decides those), bandwidth shaping, and its JSON policy and audit
// sink (HttpInterceptionOptions is the surface).
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;

namespace Computerwelt.Unkernel.Network;

internal sealed class HttpInterceptor
{
    readonly HttpInterceptionOptions _options;
    readonly HttpInterceptionState _state;
    readonly NetLoop _loop;
    readonly Action<string> _log;
    readonly NetStats _stats;
    int _active;

    public HttpInterceptor(HttpInterceptionOptions options, NetLoop loop, Action<string> log, NetStats stats)
    {
        _options = options;
        _state = HttpInterceptionState.Of(options);
        _loop = loop;
        _log = log;
        _stats = stats;
    }

    /// <summary>The authority whose leaves the guest is shown.</summary>
    public ProxyCertificateAuthority Authority => _state.Authority;

    /// <summary>Whether the explicit proxy is served.</summary>
    public bool ExplicitProxy => _options.ExplicitProxy;

    /// <summary>Intercepted connections open now.</summary>
    public int Active => Volatile.Read(ref _active);

    /// <summary>
    /// Takes over an allowed connection (on the loop): the guest's end, already accepted, or
    /// null with the connection refused (a reset) and the reason logged.
    /// </summary>
    public INetConnection? Open(NetPolicyInfo info, SniffProtocol expected, NetEndpoint target, INetBackend inner, INetConnectionEvents ev)
    {
        string? refusal = info.Protocol != expected ? $"not {(expected == SniffProtocol.Tls ? "TLS" : "HTTP")} on an intercepted port"
            : info.Name is null ? (expected == SniffProtocol.Tls ? "a TLS client that sent no server name" : "no Host in the first request head")
            : null;
        if (refusal is null && Interlocked.Increment(ref _active) > _options.MaxConnections)
        {
            Interlocked.Decrement(ref _active);
            refusal = $"more than {_options.MaxConnections} intercepted connections (HttpInterception.MaxConnections)";
        }
        if (refusal is not null)
        {
            Interlocked.Increment(ref _stats.Refused);
            _log($"[net] http proxy refused tcp {info.Host}:{info.Port}{(info.Name is { } n ? " (" + n + ")" : "")}: {refusal}");
            Record(new HttpAuditRecord("error", expected == SniffProtocol.Tls ? "https" : "http", "", info.Name ?? info.Host, info.Port, "", "", 0, refusal));
            return null;
        }
        Interlocked.Increment(ref _stats.HttpConnections);
        var pipe = new GuestPipe(ev);
        ev.OnConnect();
        string name = info.Name!;
        bool tls = expected == SniffProtocol.Tls;
        var t = new Thread(() => Serve(pipe, name, info.Port, tls, target, inner), 256 << 10) { IsBackground = true, Name = "net-http-req" };
        t.UnsafeStart();
        return pipe;
    }

    void Record(HttpAuditRecord r)
    {
        switch (r.Action)
        {
            case "allow":
                Interlocked.Increment(ref _stats.HttpRequests);
                break;
            case "deny":
                Interlocked.Increment(ref _stats.HttpDenied);
                _log($"[net] http deny {r.Method} {r.Scheme}://{r.Host}:{r.Port}{r.Path} (rule {r.Rule}, {r.Status})");
                break;
            default:
                Interlocked.Increment(ref _stats.HttpErrors);
                _log($"[net] http error {r.Scheme}://{r.Host}:{r.Port}{r.Path}: {(r.Status != 0 ? r.Status + " " : "")}{r.Reason}");
                break;
        }
        if (_options.Audit is { } audit)
        {
            try
            {
                audit(r);
            }
            catch (Exception e)
            {
                _log("[net] http proxy: the audit callback failed: " + e.Message);
            }
        }
    }

    void Serve(GuestPipe pipe, string name, int port, bool tls, NetEndpoint target, INetBackend inner)
    {
        Exception? failure = null;
        try
        {
            if (tls) ServeTls(pipe, pipe, name, null, port, target, inner);
            else ServeHttp(pipe, pipe, null, null, name, port, HttpScheme.Http, (string _, int _, bool _, out int st, out string reason) => Connect(inner, target, name, false, out st, out reason), false);
        }
        catch (Exception e)
        {
            // A failure ends this connection only.
            failure = e;
            if (e is not (IOException or ObjectDisposedException or AuthenticationException)) _log($"[net] http proxy: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            pipe.Close(failure is null ? null : new IOException(failure.Message));
            Interlocked.Decrement(ref _active);
        }
    }

    /// <summary>
    /// Takes over a guest connection to the explicit proxy (on the loop): its end, or null with
    /// the connection refused when <see cref="HttpInterceptionOptions.MaxConnections"/> are open.
    /// </summary>
    public INetConnection? OpenProxy(NetPolicyBackend policy, INetBackend inner, INetConnectionEvents ev)
    {
        if (Interlocked.Increment(ref _active) > _options.MaxConnections)
        {
            Interlocked.Decrement(ref _active);
            Interlocked.Increment(ref _stats.Refused);
            string refusal = $"more than {_options.MaxConnections} intercepted connections (HttpInterception.MaxConnections)";
            _log($"[net] http proxy refused a proxy connection: {refusal}");
            Record(new HttpAuditRecord("error", "http", "", "", _options.ExplicitProxyPort, "", "", 0, refusal));
            return null;
        }
        Interlocked.Increment(ref _stats.HttpConnections);
        var pipe = new GuestPipe(ev);
        ev.OnConnect();
        var t = new Thread(() => ServeProxy(pipe, policy, inner), 256 << 10) { IsBackground = true, Name = "net-http-proxy" };
        t.UnsafeStart();
        return pipe;
    }

    // The explicit proxy: absolute-form requests (a session in explicit mode), or one CONNECT
    // and then TLS or HTTP for its authority (gvx's ServeExplicit).
    void ServeProxy(GuestPipe pipe, NetPolicyBackend policy, INetBackend inner)
    {
        Exception? failure = null;
        CompiledHttpRules rules = _state.Rules;
        var reader = new HttpReader(pipe, rules.Limits.MaxHeaderBytes + rules.Limits.MaxRequestLine + 16);
        bool handed = false;
        try
        {
            var head = new RequestHead(rules.Limits.MaxHeaders);
            pipe.ReadDeadline = DateTime.UtcNow.AddSeconds(rules.Limits.HeaderTimeoutSeconds);
            HeadError e = HeadParser.ParseRequest(reader, head, rules.Limits);
            pipe.ReadDeadline = default;
            if (e.IsError)
            {
                Record(new HttpAuditRecord("error", "http", "", "", _options.ExplicitProxyPort, "", "", e.Status, e.Reason));
                pipe.Write(HttpSession.ErrorResponse(e.Status, e.Reason));
                return;
            }
            if (head.HeadLength == 0) return;
            if (head.Form != TargetForm.Authority)
            {
                // Absolute-form requests: the session parses this head again, and decides each request.
                handed = true;
                ServeHttp(pipe, pipe, null, reader, "", -1, HttpScheme.Http, (string host, int port, bool tls, out int st, out string reason) =>
                {
                    if (policy.ProxyTarget(host, port, tls ? SniffProtocol.Tls : SniffProtocol.Http, out reason) is not { } t)
                    {
                        st = 403;
                        return null;
                    }
                    return Connect(inner, t, host, tls, out st, out reason);
                }, true);
                return;
            }
            string name = Encoding.ASCII.GetString(head.HostSpan);
            int cport = head.Port;
            if (policy.ProxyTarget(name, cport, null, out string why) is not { } target)
            {
                Record(new HttpAuditRecord("deny", "http", "CONNECT", name, cport, "", "network", 403, why));
                pipe.Write(HttpSession.ErrorResponse(403, why, "deny"));
                return;
            }
            reader.Start = head.HeadLength;
            pipe.Write("HTTP/1.1 200 Connection established\r\n\r\n"u8);
            pipe.ReadDeadline = DateTime.UtcNow.AddSeconds(rules.Limits.HeaderTimeoutSeconds);
            if (reader.Count == 0 && !reader.Fill()) return;
            if (reader.Buffer[reader.Start] == 22)
            {
                // TLS: the bytes read so far go first.
                var replay = new ReplayStream(reader.Buffered.ToArray(), pipe);
                ServeTls(pipe, replay, null, name, cport, target, inner);
                return;
            }
            pipe.ReadDeadline = default;
            handed = true;
            ServeHttp(pipe, pipe, null, reader, name, cport, HttpScheme.Http, (string _, int _, bool _, out int st, out string reason) => Connect(inner, target, name, false, out st, out reason), false);
        }
        catch (Exception e)
        {
            failure = e;
            if (e is not (IOException or ObjectDisposedException or AuthenticationException)) _log($"[net] http proxy: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            // A session disposes the reader it was handed.
            if (!handed) reader.Dispose();
            pipe.Close(failure is null ? null : new IOException(failure.Message));
            Interlocked.Decrement(ref _active);
        }
    }

    /// <summary>
    /// Terminates the guest's TLS read from <paramref name="raw"/> with a leaf for its server name,
    /// then serves its requests: <paramref name="sni"/> is the name sniffed already (transparent),
    /// or <paramref name="connectHost"/> the CONNECT target, which the server name must equal.
    /// </summary>
    void ServeTls(GuestPipe pipe, Stream raw, string? sni, string? connectHost, int port, NetEndpoint target, INetBackend inner)
    {
        CompiledHttpRules rules = _state.Rules;
        string name = sni ?? connectHost!;
        var ssl = new SslStream(raw, leaveInnerStreamOpen: true);
        try
        {
            pipe.ReadDeadline = DateTime.UtcNow.AddSeconds(rules.Limits.HeaderTimeoutSeconds);
            string? refusal = null;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(rules.Limits.HeaderTimeoutSeconds));
                ssl.AuthenticateAsServerAsync((_, hello, _, _) =>
                {
                    if (connectHost is not null && !string.IsNullOrEmpty(hello.ServerName) && NetPolicyBackend.NormHost(hello.ServerName) != connectHost)
                    {
                        refusal = "the TLS server name differs from the CONNECT target";
                        throw new AuthenticationException(refusal);
                    }
                    return ValueTask.FromResult(new SslServerAuthenticationOptions
                    {
                        ServerCertificateContext = _state.Authority.Leaf(name),
                        ApplicationProtocols = _options.Http2 ? [SslApplicationProtocol.Http2, SslApplicationProtocol.Http11] : [SslApplicationProtocol.Http11],
                        ClientCertificateRequired = false,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
                    });
                }, null, cts.Token).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is AuthenticationException or IOException or OperationCanceledException)
            {
                Record(new HttpAuditRecord("error", "https", "", name, port, "", "", 0, refusal ?? "guest TLS handshake failed: " + ex.Message));
                throw new IOException(refusal ?? ex.Message, ex);
            }
            pipe.ReadDeadline = default;
            UpstreamConnector connect = (string _, int _, bool _, out int st, out string reason) => Connect(inner, target, name, true, out st, out reason);
            if (ssl.NegotiatedApplicationProtocol == SslApplicationProtocol.Http2)
            {
                ServeHttp2(pipe, ssl, name, port, target, inner);
                return;
            }
            ServeHttp(pipe, ssl, ssl, null, name, port, HttpScheme.Https, connect, false);
        }
        finally
        {
            try
            {
                ssl.Dispose();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
            {
            }
        }
    }

    void ServeHttp(GuestPipe pipe, Stream guest, SslStream? ssl, HttpReader? reader, string name, int port, HttpScheme scheme, UpstreamConnector connect, bool explicitMode)
    {
        var session = new HttpSession(guest, new SessionOptions
        {
            Rules = _state.Rules,
            Scheme = scheme,
            Host = Encoding.ASCII.GetBytes(name),
            Port = port,
            Explicit = explicitMode,
            Reader = reader,
            Connect = connect,
            Record = Record,
            Log = _log,
            SecretTimeout = _options.UpstreamTimeout,
            SetReadDeadline = d => pipe.ReadDeadline = d,
            CloseGuestWrite = () =>
            {
                ssl?.ShutdownAsync().Wait(TimeSpan.FromSeconds(5));
                pipe.EndWrite();
            },
        });
        session.Run();
    }

    // HTTP/2 to the guest; upstream through a handler whose every connection is opened through
    // the inner backend to the policy's target, HTTP/2 when the origin offers it, else HTTP/1.1.
    void ServeHttp2(GuestPipe pipe, SslStream ssl, string name, int port, NetEndpoint target, INetBackend inner)
    {
        CompiledHttpRules rules = _state.Rules;
        UpstreamTrust trust = _state.Trust;
        using var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, ct) => await UpstreamPipe.OpenAsync(inner, _loop, target, _options.UpstreamTimeout, ct).ConfigureAwait(false),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = trust.Validate,
                CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
            },
            ConnectTimeout = _options.UpstreamTimeout,
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = _options.Http2MaxConcurrentStreams,
            MaxResponseHeadersLength = Math.Max(1, rules.Limits.MaxHeaderBytes >> 10),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            ActivityHeadersPropagator = System.Diagnostics.DistributedContextPropagator.CreateNoOutputPropagator(),
            // Header bytes go out and come back as they are.
            RequestHeaderEncodingSelector = static (_, _) => Encoding.Latin1,
            ResponseHeaderEncodingSelector = static (_, _) => Encoding.Latin1,
        };
        using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
        new Http2Session(ssl, new Http2Options
        {
            Rules = rules,
            Host = name,
            Port = port,
            MaxStreams = _options.Http2MaxConcurrentStreams,
            Upstream = invoker,
            Record = Record,
            Log = _log,
            SecretTimeout = _options.UpstreamTimeout,
            SetReadDeadline = d => pipe.ReadDeadline = d,
            CloseGuestWrite = () =>
            {
                ssl.ShutdownAsync().Wait(TimeSpan.FromSeconds(5));
                pipe.EndWrite();
            },
        }).Run();
    }

    Upstream? Connect(INetBackend inner, NetEndpoint target, string name, bool tls, out int status, out string reason)
    {
        status = 502;
        return ConnectUpstream(inner, target, name, tls, out reason);
    }

    Upstream? ConnectUpstream(INetBackend inner, NetEndpoint target, string name, bool tls, out string reason)
    {
        UpstreamPipe up;
        try
        {
            up = UpstreamPipe.Open(inner, _loop, target, _options.UpstreamTimeout);
        }
        catch (IOException e)
        {
            reason = e.Message;
            return null;
        }
        int cap = _state.Rules.Limits.MaxHeaderBytes + 4096;
        reason = "";
        if (!tls) return new Upstream { Stream = up, Reader = new HttpReader(up, cap), CloseWrite = up.EndWrite };
        var ssl = new SslStream(up, false);
        try
        {
            using var cts = new CancellationTokenSource(_options.UpstreamTimeout);
            ssl.AuthenticateAsClientAsync(_state.Trust.ClientOptions(name), cts.Token).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is AuthenticationException or IOException or OperationCanceledException)
        {
            ssl.Dispose();
            reason = $"upstream TLS to {name}:{target.Port} failed: {e.Message}";
            return null;
        }
        return new Upstream
        {
            Stream = ssl,
            Reader = new HttpReader(ssl, cap),
            CloseWrite = () =>
            {
                ssl.ShutdownAsync().Wait(TimeSpan.FromSeconds(5));
                up.EndWrite();
            },
        };
    }
}
