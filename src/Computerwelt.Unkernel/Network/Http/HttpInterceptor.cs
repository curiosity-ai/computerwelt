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
// Not taken from gvx: its explicit proxy (CONNECT), classification of other
// ports and UDP (the network's policy decides those), bandwidth shaping, and
// its JSON policy and audit sink (HttpInterceptionOptions is the surface).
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
        SslStream? ssl = null;
        Exception? failure = null;
        try
        {
            Stream guest = pipe;
            CompiledHttpRules rules = _state.Rules;
            if (tls)
            {
                ssl = new SslStream(pipe, leaveInnerStreamOpen: true);
                pipe.ReadDeadline = DateTime.UtcNow.AddSeconds(rules.Limits.HeaderTimeoutSeconds);
                try
                {
                    ssl.AuthenticateAsServer(new SslServerAuthenticationOptions
                    {
                        ServerCertificateContext = _state.Authority.Leaf(name),
                        // HTTP/2 is not offered: the session speaks HTTP/1.1.
                        ApplicationProtocols = [SslApplicationProtocol.Http11],
                        ClientCertificateRequired = false,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
                    });
                }
                catch (Exception ex) when (ex is AuthenticationException or IOException)
                {
                    Record(new HttpAuditRecord("error", "https", "", name, port, "", "", 0, "guest TLS handshake failed: " + ex.Message));
                    failure = ex;
                    return;
                }
                pipe.ReadDeadline = default;
                guest = ssl;
            }
            SslStream? s = ssl;
            var session = new HttpSession(guest, new SessionOptions
            {
                Rules = rules,
                Scheme = tls ? HttpScheme.Https : HttpScheme.Http,
                Host = Encoding.ASCII.GetBytes(name),
                Port = port,
                Connect = (out string reason) => ConnectUpstream(inner, target, name, tls, out reason),
                Record = Record,
                Log = _log,
                SecretTimeout = _options.UpstreamTimeout,
                SetReadDeadline = d => pipe.ReadDeadline = d,
                CloseGuestWrite = () =>
                {
                    s?.ShutdownAsync().Wait(TimeSpan.FromSeconds(5));
                    pipe.EndWrite();
                },
            });
            session.Run();
        }
        catch (Exception e)
        {
            // A failure ends this connection only.
            failure = e;
            if (e is not (IOException or ObjectDisposedException or AuthenticationException)) _log($"[net] http proxy: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            try
            {
                ssl?.Dispose();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
            {
            }
            pipe.Close(failure is null ? null : new IOException(failure.Message));
            Interlocked.Decrement(ref _active);
        }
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
