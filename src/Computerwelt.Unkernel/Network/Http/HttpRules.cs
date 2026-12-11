// Adapted from gvx src/Gvx.Netbackend/HttpProxy/HttpPolicy.cs (the same
// organisation's sandbox): the compiled rule set and its matching. gvx parses
// a JSON document; here the rules are HttpInterceptionOptions' records,
// validated with gvx's checks and messages. Not taken: gvx's ports, explicit
// proxy port, other_tcp/other_udp and no_sni settings (the network's policy
// and Sniff decide those here), its JSON and its secret sources (env, file):
// a secret is a host value or provider (HttpSecret). There is no default
// action: a request no rule matches is forwarded unchanged, because the
// connection it came on was allowed already.
using System.Runtime.CompilerServices;
using System.Text;

namespace Computerwelt.Unkernel.Network;

/// <summary>How a rule matches the path.</summary>
internal enum HttpPathKind : byte
{
    Any,
    Prefix,
    Exact,
    Glob,
}

/// <summary>Size limits of request parsing.</summary>
internal readonly record struct HttpLimits(int MaxRequestLine, int MaxHeaderBytes, int MaxHeaders, int HeaderTimeoutSeconds)
{
    /// <summary>The defaults: 8 KiB request lines, 64 KiB header blocks, 128 fields, 30 s.</summary>
    public static readonly HttpLimits Default = new(8 << 10, 64 << 10, 128, 30);
}

/// <summary>A compiled header condition.</summary>
internal sealed class HttpHeaderMatch
{
    public byte[] Name = [];
    public byte[]? Value;
    public byte[]? Prefix;
    public bool Absent;

    public bool Matches(in HttpHeaderView headers)
    {
        int i = headers.IndexOf(Name);
        if (Absent) return i < 0;
        for (; i >= 0; i = headers.IndexOf(Name, i + 1))
        {
            ReadOnlySpan<byte> v = headers.Value(i);
            if (Value is not null ? v.SequenceEqual(Value) : Prefix is null || v.StartsWith(Prefix)) return true;
        }
        return false;
    }
}

/// <summary>A header that a rule sets or adds: a complete line, or a secret resolved per request.</summary>
internal sealed class HttpHeaderEdit
{
    /// <summary>The field name, as configured.</summary>
    public byte[] Name = [];

    /// <summary>"Name: value\r\n" for a literal; null for a secret.</summary>
    public byte[]? Line;

    /// <summary>The secret, or null.</summary>
    public HttpSecret? Secret;

    /// <summary>"Name: prefix" of a secret's line.</summary>
    public byte[] Lead = [];
}

/// <summary>One compiled rule.</summary>
internal sealed class CompiledHttpRule
{
    public string Name = "";
    public HttpRuleAction Action;
    public HttpScheme Scheme;
    public int Port = -1;
    public bool AnyHost = true;
    public byte[]? Host;
    public byte[]? HostSuffix;
    public byte[][]? Methods;
    public HttpPathKind PathKind;
    public byte[] Path = [];
    public HttpGlob? Glob;
    public HttpHeaderMatch[] Headers = [];
    public HttpHeaderEdit[] Set = [];
    public HttpHeaderEdit[] Add = [];
    public byte[][] Remove = [];
    public byte[] DenyKeepAlive = [];
    public byte[] DenyClose = [];
    /// <summary>A deny rule's body (HTTP/2 answers carry it in a DATA frame).</summary>
    public byte[] DenyBody = [];
    public int Status;

    public bool Edits => Set.Length != 0 || Add.Length != 0 || Remove.Length != 0;

    public bool HasSecrets
    {
        get
        {
            foreach (HttpHeaderEdit e in Set)
            {
                if (e.Secret is not null) return true;
            }
            foreach (HttpHeaderEdit e in Add)
            {
                if (e.Secret is not null) return true;
            }
            return false;
        }
    }

    public bool MatchesEndpoint(HttpScheme scheme, ReadOnlySpan<byte> host, int port)
    {
        if (Scheme != HttpScheme.Any && Scheme != scheme) return false;
        if (Port >= 0 && Port != port) return false;
        if (AnyHost) return true;
        if (Host is not null) return host.SequenceEqual(Host);
        return host.Length > HostSuffix!.Length && host.EndsWith(HostSuffix);
    }

    public bool Matches(in HttpRequestView req)
    {
        if (!MatchesEndpoint(req.Scheme, req.Host, req.Port)) return false;
        if (Methods is not null)
        {
            bool found = false;
            foreach (byte[] m in Methods)
            {
                if (req.Method.SequenceEqual(m))
                {
                    found = true;
                    break;
                }
            }
            if (!found) return false;
        }
        switch (PathKind)
        {
            case HttpPathKind.Prefix when !req.Path.StartsWith(Path):
            case HttpPathKind.Exact when !req.Path.SequenceEqual(Path):
            case HttpPathKind.Glob when !Glob!.Match(req.Path):
                return false;
        }
        foreach (HttpHeaderMatch c in Headers)
        {
            if (!c.Matches(req.Headers)) return false;
        }
        return true;
    }
}

/// <summary>The rules of one <see cref="HttpInterceptionOptions"/>, validated and compiled.</summary>
internal sealed class CompiledHttpRules
{
    public const int MaxRules = 1024;
    const int MaxBodyBytes = 4 << 10;
    const int MaxListItems = 64;
    const string DefaultBody = "blocked by the sandbox HTTP policy\n";

    public CompiledHttpRule[] Rules = [];
    public HttpLimits Limits = HttpLimits.Default;

    /// <summary>The first rule that matches, or null (forward unchanged).</summary>
    public CompiledHttpRule? Decide(in HttpRequestView req)
    {
        foreach (CompiledHttpRule r in Rules)
        {
            if (r.Matches(req)) return r;
        }
        return null;
    }

    sealed class RuleError(string message) : ArgumentException(message);

    static void Fail(string path, string message) => throw new RuleError("HttpInterception: " + path + ": " + message);

    /// <summary>Validates and compiles; throws <see cref="ArgumentException"/> naming the first problem.</summary>
    public static CompiledHttpRules Compile(HttpInterceptionOptions o)
    {
        ArgumentNullException.ThrowIfNull(o);
        var p = new CompiledHttpRules();
        HttpRequestLimits l = o.Limits ?? new HttpRequestLimits();
        Range(l.MaxRequestLine, 256, 64 << 10, "Limits.MaxRequestLine");
        Range(l.MaxHeaderBytes, 1 << 10, 1 << 20, "Limits.MaxHeaderBytes");
        Range(l.MaxHeaders, 8, 1024, "Limits.MaxHeaders");
        Range((int)Math.Ceiling(l.HeaderTimeout.TotalSeconds), 1, 3600, "Limits.HeaderTimeout");
        if (l.MaxRequestLine > l.MaxHeaderBytes) Fail("Limits", "MaxRequestLine must not exceed MaxHeaderBytes");
        Range(o.MaxConnections, 1, 65536, "MaxConnections");
        if (o.UpstreamTimeout <= TimeSpan.Zero) Fail("UpstreamTimeout", "must be positive");
        Range(o.ExplicitProxyPort, 1, 65535, "ExplicitProxyPort");
        if (o.ExplicitProxyPort == 53) Fail("ExplicitProxyPort", "53 is the stack's DNS");
        Range(o.Http2MaxConcurrentStreams, 1, 1000, "Http2MaxConcurrentStreams");
        p.Limits = new HttpLimits(l.MaxRequestLine, l.MaxHeaderBytes, l.MaxHeaders, (int)Math.Ceiling(l.HeaderTimeout.TotalSeconds));
        if (o.Rules.Count > MaxRules) Fail("Rules", $"more than {MaxRules} rules");
        var list = new CompiledHttpRule[o.Rules.Count];
        for (int i = 0; i < list.Length; i++) list[i] = CompileRule(o.Rules[i] ?? throw new RuleError($"HttpInterception: Rules[{i}]: null"), $"Rules[{i}]", i);
        p.Rules = list;
        return p;
    }

    static void Range(int v, int min, int max, string path)
    {
        if (v < min || v > max) Fail(path, $"must be in [{min}, {max}]");
    }

    internal static (byte[] KeepAlive, byte[] Close) DenyResponses(int status, string body)
    {
        byte[] b = Encoding.UTF8.GetBytes(body);
        string head = $"HTTP/1.1 {status} {HttpSyntax.Reason(status)}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {b.Length}\r\nX-Sandbox-Policy: deny\r\n";
        return ([.. Encoding.ASCII.GetBytes(head + "Connection: keep-alive\r\n\r\n"), .. b], [.. Encoding.ASCII.GetBytes(head + "Connection: close\r\n\r\n"), .. b]);
    }

    static CompiledHttpRule CompileRule(HttpRule r, string path, int index)
    {
        var rule = new CompiledHttpRule { Name = r.Name ?? $"rule-{index + 1}", Action = r.Action };
        if (rule.Name.Length == 0 || rule.Name.Length > 128 || !HttpSyntax.IsToken(Encoding.UTF8.GetBytes(rule.Name)))
            Fail(path + ".Name", "rule names must be tokens of at most 128 bytes");
        if (r.Action is not (HttpRuleAction.Allow or HttpRuleAction.Deny)) Fail(path + ".Action", "must be Allow or Deny");
        rule.Scheme = r.Scheme switch
        {
            null => HttpScheme.Any,
            "http" => HttpScheme.Http,
            "https" => HttpScheme.Https,
            _ => throw new RuleError($"HttpInterception: {path}.Scheme: must be \"http\", \"https\" or null"),
        };
        CompileHost(r.Host ?? "*", path + ".Host", rule);
        if (r.Port is { } port)
        {
            Range(port, 1, 65535, path + ".Port");
            rule.Port = port;
        }
        if (r.Methods is { } methods)
        {
            if (methods.Count > MaxListItems) Fail(path + ".Methods", $"more than {MaxListItems} items");
            var ms = new byte[methods.Count][];
            for (int i = 0; i < ms.Length; i++)
            {
                ms[i] = Encoding.UTF8.GetBytes(methods[i] ?? "");
                if (!HttpSyntax.IsToken(ms[i])) Fail(path + ".Methods", "methods must be tokens");
            }
            rule.Methods = ms;
        }
        int pathFields = (r.Path is null ? 0 : 1) + (r.PathExact is null ? 0 : 1) + (r.PathGlob is null ? 0 : 1);
        if (pathFields > 1) Fail(path, "at most one of Path, PathExact and PathGlob");
        if (r.Path is { } prefix)
        {
            rule.PathKind = HttpPathKind.Prefix;
            rule.Path = PathBytes(prefix, path + ".Path");
        }
        else if (r.PathExact is { } exact)
        {
            rule.PathKind = HttpPathKind.Exact;
            rule.Path = PathBytes(exact, path + ".PathExact");
        }
        else if (r.PathGlob is { } glob)
        {
            rule.PathKind = HttpPathKind.Glob;
            if (HttpGlob.TryCompile(Encoding.UTF8.GetBytes(glob), out HttpGlob? g) is { } gerr) Fail(path + ".PathGlob", gerr);
            rule.Glob = g;
        }
        if (r.Headers.Count > MaxListItems) Fail(path + ".Headers", $"more than {MaxListItems} items");
        var conds = new HttpHeaderMatch[r.Headers.Count];
        for (int i = 0; i < conds.Length; i++) conds[i] = CompileCondition(r.Headers[i], $"{path}.Headers[{i}]");
        rule.Headers = conds;
        rule.Set = Edits(r.SetHeaders, path + ".SetHeaders");
        rule.Add = Edits(r.AddHeaders, path + ".AddHeaders");
        if (r.RemoveHeaders.Count > MaxListItems) Fail(path + ".RemoveHeaders", $"more than {MaxListItems} items");
        var names = new byte[r.RemoveHeaders.Count][];
        for (int i = 0; i < names.Length; i++) names[i] = FieldName(r.RemoveHeaders[i] ?? "", $"{path}.RemoveHeaders[{i}]");
        rule.Remove = names;
        if (rule.Set.Length > 64) Fail(path + ".SetHeaders", "more than 64 items");
        if (rule.Action == HttpRuleAction.Deny)
        {
            if (rule.Edits) Fail(path, "a deny rule cannot edit headers");
            if (r.Status is { } st) Range(st, 400, 599, path + ".Status");
            if (r.Body is { } body && Encoding.UTF8.GetByteCount(body) > MaxBodyBytes) Fail(path + ".Body", $"longer than {MaxBodyBytes} bytes");
            rule.Status = r.Status ?? 403;
            (rule.DenyKeepAlive, rule.DenyClose) = DenyResponses(rule.Status, r.Body ?? DefaultBody);
            rule.DenyBody = Encoding.UTF8.GetBytes(r.Body ?? DefaultBody);
        }
        else if (r.Status is not null || r.Body is not null)
        {
            Fail(path, "Status and Body apply only to deny rules");
        }
        if (rule.HasSecrets)
        {
            // A secret travels only inside TLS that was validated against the name, and only to that one name.
            if (rule.Scheme != HttpScheme.Https) Fail(path, "a rule that injects a secret must set Scheme \"https\"");
            if (rule.Host is null) Fail(path, "a rule that injects a secret must name one host exactly (no wildcard)");
        }
        return rule;
    }

    static void CompileHost(string host, string path, CompiledHttpRule rule)
    {
        if (host == "*") return;
        rule.AnyHost = false;
        if (host.StartsWith("*.", StringComparison.Ordinal))
        {
            byte[] suffix = Encoding.UTF8.GetBytes(host[1..].ToLowerInvariant());
            Span<byte> tmp = stackalloc byte[256];
            if (!HttpSyntax.TryParseAuthority(suffix.AsSpan(1), tmp, out _, out int sp) || sp >= 0 || suffix.AsSpan(1).IndexOf((byte)'*') >= 0)
                Fail(path, "invalid wildcard host");
            rule.HostSuffix = suffix;
            return;
        }
        string h = host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('[') ? "[" + host + "]" : host;
        byte[] raw = Encoding.UTF8.GetBytes(h);
        Span<byte> outb = stackalloc byte[256];
        if (!HttpSyntax.TryParseAuthority(raw, outb, out int n, out int port) || port >= 0) Fail(path, "invalid host (use Port for the port)");
        rule.Host = outb[..n].ToArray();
    }

    static byte[] PathBytes(string s, string path)
    {
        byte[] b = Encoding.UTF8.GetBytes(s);
        if (b.Length == 0 || b[0] != (byte)'/' || b.Length > HttpGlob.MaxLength || !HttpSyntax.IsTarget(b) || b.AsSpan().IndexOf((byte)'?') >= 0)
            Fail(path, "must be an absolute path of visible ASCII without a query");
        return b;
    }

    static byte[] FieldName(string s, string path)
    {
        byte[] b = Encoding.UTF8.GetBytes(s);
        if (!HttpSyntax.IsToken(b) || b.Length > 256) Fail(path, "invalid header name");
        if (Ascii.EqualsIgnoreCase(b, "host"u8) || Ascii.EqualsIgnoreCase(b, "content-length"u8) || Ascii.EqualsIgnoreCase(b, "transfer-encoding"u8) ||
            Ascii.EqualsIgnoreCase(b, "connection"u8) || Ascii.EqualsIgnoreCase(b, "upgrade"u8) || Ascii.EqualsIgnoreCase(b, "te"u8) ||
            Ascii.EqualsIgnoreCase(b, "trailer"u8) || Ascii.EqualsIgnoreCase(b, "expect"u8))
            Fail(path, $"the proxy owns header \"{s}\"; rules cannot edit it");
        return b;
    }

    static HttpHeaderMatch CompileCondition(HttpHeaderCondition? c, string path)
    {
        if (c is null) throw new RuleError($"HttpInterception: {path}: null");
        var m = new HttpHeaderMatch { Name = Encoding.UTF8.GetBytes(c.Name ?? "") };
        if (!HttpSyntax.IsToken(m.Name)) Fail(path + ".Name", "invalid header name");
        int kinds = (c.Value is null ? 0 : 1) + (c.Prefix is null ? 0 : 1) + (c.Absent ? 1 : 0);
        if (kinds > 1) Fail(path, "at most one of Value, Prefix and Absent");
        if (c.Value is { } v) m.Value = FieldValue(v, path + ".Value");
        if (c.Prefix is { } p)
        {
            if (p.Length == 0) Fail(path + ".Prefix", "must not be empty");
            m.Prefix = FieldValue(p, path + ".Prefix");
        }
        m.Absent = c.Absent;
        return m;
    }

    internal static byte[] FieldValue(string s, string path)
    {
        byte[] b = Encoding.UTF8.GetBytes(s);
        if (b.Length > 8 << 10 || !HttpSyntax.IsFieldValue(b)) Fail(path, "invalid header value");
        return b;
    }

    static HttpHeaderEdit[] Edits(IReadOnlyList<HttpHeaderValue> values, string path)
    {
        if (values.Count > MaxListItems) Fail(path, $"more than {MaxListItems} items");
        var edits = new HttpHeaderEdit[values.Count];
        for (int i = 0; i < edits.Length; i++)
        {
            string ep = $"{path}[{i}]";
            HttpHeaderValue v = values[i] ?? throw new RuleError($"HttpInterception: {ep}: null");
            byte[] nb = FieldName(v.Name ?? "", ep + ".Name");
            if ((v.Value is null) == (v.Secret is null)) Fail(ep, "needs exactly one of Value and Secret");
            if (v.Secret is not null)
            {
                // The prefix must be a valid start of a field value (a trailing space is fine before the secret).
                byte[] pre = (v.Prefix ?? "").Length == 0 ? [] : FieldValue(v.Prefix + "x", ep + ".Prefix")[..^1];
                edits[i] = new HttpHeaderEdit { Name = nb, Secret = v.Secret, Lead = [.. nb, (byte)':', (byte)' ', .. pre] };
            }
            else
            {
                if (v.Prefix is { Length: > 0 }) Fail(ep, "Prefix applies only with Secret");
                edits[i] = new HttpHeaderEdit { Name = nb, Line = [.. nb, (byte)':', (byte)' ', .. FieldValue(v.Value!, ep + ".Value"), (byte)'\r', (byte)'\n'] };
            }
        }
        return edits;
    }
}

/// <summary>
/// What one <see cref="HttpInterceptionOptions"/> instance resolves to, made once and kept
/// with it: the compiled rules, the certificate authority (the host's, or one made here),
/// and the upstream trust. Sandboxes built from the same options, and their forks, share it.
/// </summary>
internal sealed class HttpInterceptionState
{
    static readonly ConditionalWeakTable<HttpInterceptionOptions, HttpInterceptionState> s_states = new();

    HttpInterceptionState(HttpInterceptionOptions o)
    {
        Rules = CompiledHttpRules.Compile(o);
        Authority = o.CertificateAuthority is { } ca ? ProxyCertificateAuthority.FromCertificate(ca) : ProxyCertificateAuthority.Create("Computerwelt sandbox HTTP interception");
        Trust = new UpstreamTrust(o.UseSystemRoots, o.UpstreamRoots);
    }

    public CompiledHttpRules Rules { get; }

    public ProxyCertificateAuthority Authority { get; }

    public UpstreamTrust Trust { get; }

    /// <summary>The state of <paramref name="o"/>, made on first use; throws <see cref="ArgumentException"/> for invalid options.</summary>
    public static HttpInterceptionState Of(HttpInterceptionOptions o) => s_states.GetValue(o, static x => new HttpInterceptionState(x));
}
