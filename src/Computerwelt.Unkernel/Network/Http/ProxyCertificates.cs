// Adapted from gvx src/Gvx.Netbackend/HttpProxy/ProxyCertificates.cs (the
// same organisation's sandbox): the certificate authority that signs the
// leaves the guest is shown, and the trust the proxy validates upstream
// servers with.
//
// The CA key lives in host memory only: the guest receives the certificate,
// never the key. It is the host's (HttpInterceptionOptions.CertificateAuthority)
// or made here (ECDSA P-256). Every leaf shares one P-256 key, so minting a
// leaf costs one signature; leaves are cached per name in an LRU.
//
// Upstream validation differs from gvx: gvx reads the host's roots into memory
// before its seccomp lockdown and trusts only those. Here the platform's root
// store is used as it is (UseSystemRoots), and the extra roots are a second
// chance for a chain the platform does not trust; the name is checked by
// SslStream either way.
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Computerwelt.Unkernel.Network;

/// <summary>The certificate authority of interception, and the leaves it mints.</summary>
internal sealed class ProxyCertificateAuthority
{
    /// <summary>Leaves cached at most.</summary>
    public const int LeafCacheSize = 1024;

    /// <summary>How long a leaf is valid at most (within the CA's own validity).</summary>
    static readonly TimeSpan LeafValidity = TimeSpan.FromDays(365);

    readonly X509Certificate2 _ca;           // with its private key
    readonly X509SignatureGenerator _signer;
    readonly ECDsa _leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    readonly X509AuthorityKeyIdentifierExtension _aki;
    readonly object _mu = new();
    readonly Dictionary<string, LinkedListNode<(string Host, SslStreamCertificateContext Ctx)>> _cache = new(StringComparer.Ordinal);
    readonly LinkedList<(string Host, SslStreamCertificateContext Ctx)> _lru = new();
    readonly int _capacity;

    ProxyCertificateAuthority(X509Certificate2 ca, int capacity)
    {
        if (!ca.HasPrivateKey) throw new ArgumentException("HttpInterception.CertificateAuthority: the certificate has no private key", nameof(ca));
        if (ca.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault() is not { CertificateAuthority: true })
            throw new ArgumentException("HttpInterception.CertificateAuthority: the certificate is not a CA (basic constraints)", nameof(ca));
        _capacity = capacity;
        _ca = ca;
        _signer = ca.GetECDsaPrivateKey() is { } ec ? X509SignatureGenerator.CreateForECDsa(ec)
            : ca.GetRSAPrivateKey() is { } rsa ? X509SignatureGenerator.CreateForRSA(rsa, RSASignaturePadding.Pkcs1)
            : throw new ArgumentException("HttpInterception.CertificateAuthority: the key is neither ECDSA nor RSA", nameof(ca));
        Certificate = X509CertificateLoader.LoadCertificate(ca.RawData);
        X509SubjectKeyIdentifierExtension ski = Certificate.Extensions.OfType<X509SubjectKeyIdentifierExtension>().FirstOrDefault()
            ?? new X509SubjectKeyIdentifierExtension(Certificate.PublicKey, false);
        _aki = X509AuthorityKeyIdentifierExtension.CreateFromSubjectKeyIdentifier(ski);
        Pem = Certificate.ExportCertificatePem() + "\n";
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(Certificate.RawData));
    }

    /// <summary>A new ECDSA P-256 authority.</summary>
    public static ProxyCertificateAuthority Create(string name, int capacity = LeafCacheSize) =>
        new(HttpInterceptionOptions.CreateCertificateAuthority(name), Math.Max(capacity, 1));

    /// <summary>The host's authority (a certificate with its private key).</summary>
    public static ProxyCertificateAuthority FromCertificate(X509Certificate2 ca, int capacity = LeafCacheSize) => new(ca, Math.Max(capacity, 1));

    /// <summary>The certificate without its key.</summary>
    public X509Certificate2 Certificate { get; }

    /// <summary>DER.</summary>
    public byte[] Der => Certificate.RawData;

    /// <summary>PEM, ending in a newline.</summary>
    public string Pem { get; }

    /// <summary>SHA-256 of the DER, lower-case hex: what a snapshot records.</summary>
    public string Sha256 { get; }

    /// <summary>The number of cached leaves.</summary>
    public int CachedLeaves
    {
        get
        {
            lock (_mu) return _cache.Count;
        }
    }

    /// <summary>The certificate context for <paramref name="host"/> (lower case), minted and cached on first use.</summary>
    public SslStreamCertificateContext Leaf(string host)
    {
        lock (_mu)
        {
            if (_cache.TryGetValue(host, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                return node.Value.Ctx;
            }
        }
        SslStreamCertificateContext ctx = SslStreamCertificateContext.Create(MintLeaf(host), [Certificate], offline: true);
        lock (_mu)
        {
            if (_cache.TryGetValue(host, out var node)) return node.Value.Ctx;
            if (_cache.Count >= _capacity)
            {
                LinkedListNode<(string Host, SslStreamCertificateContext Ctx)> last = _lru.Last!;
                _lru.RemoveLast();
                _cache.Remove(last.Value.Host);
            }
            _cache[host] = _lru.AddFirst((host, ctx));
            return ctx;
        }
    }

    /// <summary>Mints a leaf certificate with its private key for <paramref name="host"/>.</summary>
    public X509Certificate2 MintLeaf(string host)
    {
        var dn = new X500DistinguishedNameBuilder();
        dn.AddCommonName(host.Length <= 64 ? host : host[..64]);
        var req = new CertificateRequest(dn.Build(), _leafKey, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(host, out IPAddress? ip)) san.AddIpAddress(ip);
        else san.AddDnsName(host);
        req.CertificateExtensions.Add(san.Build(true));
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        req.CertificateExtensions.Add(_aki);
        byte[] serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        serial[0] |= 0x01;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset notBefore = Max(now.AddHours(-1), _ca.NotBefore.ToUniversalTime());
        DateTimeOffset notAfter = Min(now + LeafValidity, _ca.NotAfter.ToUniversalTime());
        using X509Certificate2 pub = req.Create(_ca.SubjectName, _signer, notBefore, notAfter, serial);
        X509Certificate2 leaf = pub.CopyWithPrivateKey(_leafKey);
        if (OperatingSystem.IsWindows())
        {
            // SChannel needs a key that a key storage provider holds.
            using (leaf) return X509CertificateLoader.LoadPkcs12(leaf.Export(X509ContentType.Pkcs12), null);
        }
        return leaf;
    }

    static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
}

/// <summary>Upstream TLS: full chain and name validation, against the host's roots and any extra ones.</summary>
internal sealed class UpstreamTrust
{
    readonly bool _system;
    readonly X509Certificate2Collection _extra = [];

    public UpstreamTrust(bool useSystemRoots, IReadOnlyList<X509Certificate2> extraRoots)
    {
        _system = useSystemRoots;
        foreach (X509Certificate2 c in extraRoots) _extra.Add(X509CertificateLoader.LoadCertificate(c.RawData));
        if (!_system && _extra.Count == 0) throw new ArgumentException("HttpInterception: with UseSystemRoots off, UpstreamRoots must hold a root", nameof(extraRoots));
    }

    /// <summary>The client options for <paramref name="host"/>: http/1.1, no revocation check, no fetching of intermediates.</summary>
    public SslClientAuthenticationOptions ClientOptions(string host) => new()
    {
        TargetHost = host,
        ApplicationProtocols = [SslApplicationProtocol.Http11],
        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
        RemoteCertificateValidationCallback = Validate,
    };

    internal bool Validate(object sender, X509Certificate? cert, X509Chain? chain, SslPolicyErrors errors)
    {
        if (cert is null || (errors & (SslPolicyErrors.RemoteCertificateNotAvailable | SslPolicyErrors.RemoteCertificateNameMismatch)) != 0) return false;
        if (errors == SslPolicyErrors.None && _system) return true;
        if (_extra.Count == 0) return false;
        // The platform did not trust the chain (or is not to be asked): build it again on the extra roots alone.
        using var c = new X509Chain();
        c.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        c.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        c.ChainPolicy.DisableCertificateDownloads = true;
        c.ChainPolicy.CustomTrustStore.AddRange(_extra);
        if (chain is not null)
        {
            foreach (X509ChainElement e in chain.ChainElements) c.ChainPolicy.ExtraStore.Add(e.Certificate);
        }
        c.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        using X509Certificate2 leaf = X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
        return c.Build(leaf);
    }
}
