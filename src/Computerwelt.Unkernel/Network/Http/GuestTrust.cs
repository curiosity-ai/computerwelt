// Makes the guest trust the interception CA (its certificate, never its key),
// after gvx's ProxyTrust (src/Gvx.Runsc/Hostcerts/ProxyTrust.cs, the same
// organisation's sandbox). gvx edits the root before init runs; here the
// guest is a running machine reached only through kwtty, so one shell script
// runs as root once the guest takes commands, with the certificate on stdin.
//
// It appends the CA to every system PEM bundle that exists (once: a bundle
// that already holds it is left alone, which also covers Alpine's
// /etc/ssl/cert.pem link to the Debian path), creates
// /etc/ssl/certs/ca-certificates.crt when the image has none (the base
// image; a bundle holding only the CA is taken for that one on a
// restore), keeps the CA alone at /etc/computerwelt/http-proxy-ca.pem, and
// drops a copy where update-ca-certificates and update-ca-trust look, so a
// rebuild of the bundle in the guest keeps it. The trust variables then go to
// every program the sandbox starts.
//
// Not covered (as gvx documents): certifi's own bundles (REQUESTS_CA_BUNDLE
// points requests at the system one), Java key stores, NSS databases,
// OpenSSL hashed directories without a bundle, roots compiled into a binary,
// and pinning clients. The base image's busybox wget cannot validate
// certificates at all (it needs --no-check-certificate).
namespace Computerwelt.Unkernel.Network;

internal static class GuestTrust
{
    /// <summary>The file that holds the CA alone.</summary>
    public const string CaPath = "/etc/computerwelt/http-proxy-ca.pem";

    const string Script = """
        ca=/etc/computerwelt/http-proxy-ca.pem
        mkdir -p /etc/computerwelt && cat > "$ca" || exit 1
        first=
        for b in /etc/ssl/certs/ca-certificates.crt /etc/ssl/cert.pem /etc/pki/tls/certs/ca-bundle.crt /etc/pki/tls/cert.pem \
                 /etc/pki/ca-trust/extracted/pem/tls-ca-bundle.pem /etc/pki/ca-trust/extracted/openssl/ca-bundle.trust.crt \
                 /etc/ssl/ca-bundle.pem /var/lib/ca-certificates/ca-bundle.pem /etc/pki/tls/cacert.pem; do
          [ -f "$b" ] || continue
          [ -n "$first" ] || first=$b
          grep -qxF "$1" "$b" && continue
          [ -z "$(tail -c 1 "$b")" ] || echo >> "$b"
          cat "$ca" >> "$b" || echo "computerwelt: could not add the CA to $b" >&2
        done
        created=
        if [ -z "$first" ]; then
          mkdir -p /etc/ssl/certs && cp "$ca" /etc/ssl/certs/ca-certificates.crt || exit 1
          first=/etc/ssl/certs/ca-certificates.crt
          created=1
        elif cmp -s "$first" "$ca"; then
          created=1
        fi
        for d in /usr/local/share/ca-certificates /etc/pki/ca-trust/source/anchors; do
          if [ -d "$d" ]; then cp "$ca" "$d/computerwelt-http-proxy.crt"; fi
        done
        echo "$first $created"
        """;

    /// <summary>
    /// Installs <paramref name="ca"/> in the guest through <paramref name="exec"/> (a root
    /// <c>/bin/sh -c</c> with stdin), and returns the trust variables for its programs.
    /// </summary>
    public static async Task<Dictionary<string, string>> InstallAsync(Func<string, IReadOnlyList<string>, ReadOnlyMemory<byte>, Task<(int Status, string Stdout, string Stderr)>> exec,
        ProxyCertificateAuthority ca)
    {
        // One whole PEM line of the certificate: present in a bundle exactly when the CA is.
        string[] lines = ca.Pem.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        string key = lines.Length > 3 ? lines[2] : lines[1];
        (int status, string stdout, string stderr) = await exec(Script, ["sh", key], System.Text.Encoding.ASCII.GetBytes(ca.Pem)).ConfigureAwait(false);
        string[] result = stdout.Trim().Split(' ');
        if (status != 0 || result.Length == 0 || result[0].Length == 0)
            throw new InvalidOperationException($"linux: installing the HTTP interception CA in the guest failed ({status}): {stderr.Trim()}");
        string bundle = result[0];
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["REQUESTS_CA_BUNDLE"] = bundle,
            ["CURL_CA_BUNDLE"] = bundle,
            ["NODE_EXTRA_CA_CERTS"] = CaPath,
        };
        // Only where the image had no bundle of its own: SSL_CERT_FILE replaces OpenSSL's default.
        if (result.Length > 1 && result[1] == "1") env["SSL_CERT_FILE"] = bundle;
        return env;
    }
}
