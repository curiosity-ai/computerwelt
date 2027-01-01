# Computerwelt.Unkernel

A real Linux machine inside the Computerwelt sandbox, in pure managed code.

[unkernel](https://github.com/pithings/unkernel) is Linux 7.4 compiled to
one WebAssembly module, with aarch64 user space run by kwemu inside the
kernel. This package hosts that module on `Computerwelt.WebAssembly` (a
managed wasm interpreter plus an IL compiler): no browser, no Node, no native
library, no process. The kernel is embedded in the assembly.

```csharp
await using var linux = LinuxSandbox.CreateBuilder()
    .WithMemory(256)
    .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(30) })
    .Build();

ExecResult r = await linux.ExecAsync("uname -a; echo $((6 * 7))");
Console.Write(r.Stdout);          // Linux unkernel 7.4.0+ ... aarch64 Linux / 42
```

## Shape

It follows `Bash`: a builder, then `ExecAsync(script)` returning the same
`ExecResult` under the same `ExecutionLimits` (`Timeout`, `MaxOutputBytes`,
`MaxInputBytes`; output past the limit is cut and flagged, a timeout is exit
code 124, a missing program 127).

| | |
|---|---|
| `LinuxSandbox.ExecAsync(script[, stdin])` | `/bin/sh -c script` in the guest |
| `LinuxSandbox.RunAsync(file, args, stdin, cwd)` | a program, no shell |
| `ImportAsync(IFileSystem, from, to)` / `ExportAsync(from, IFileSystem, to)` | copy trees between a Computerwelt file system and the guest |
| `WriteFileAsync` / `ReadFileAsync` | one file |
| `BashBuilder.WithLinux(sandbox)` | a `linux CMD ARGS...` command in a Bash session: `echo hi \| linux tr a-z A-Z` |
| `LinuxSandboxBuilder.WithDisk(IBlockDevice)` | `/dev/wda`, `/dev/wdb`, ...: `MemoryDisk`, `FileDisk`, `CowDisk` |
| `LinuxSandboxBuilder.WithDistro(path, sha256)` | a distro image (`kwroot`, erofs or ext4) booted instead of the base shell: always `/dev/wda`, read-only, the root's changes in memory; `DistroImages.FetchAsync(DistroImages.Debian, cacheDir)` downloads and checks the release's Debian 13 or Alpine image |
| `new SystemMonitor(sandbox).SampleAsync()` | a system monitor's reading: CPU (busy, per CPU, load, tasks, switches), memory, disks (bytes read and written, df), network bytes and connections, the emulator (JIT blocks, task switches, idle time) and the busiest processes; rates against the previous sample |
| `new SystemMonitor(sandbox, new SystemMonitorOptions { Root, NamespaceHolderPid })` | the same, scoped to a root and the mount namespace that holds it (a container): file systems under the root as seen from it, the rest dropped; processes from the `/proc` mounted at `Root/proc` in that namespace (its pid namespace, its own numbering), read through `nsenter -m` in the same shell; CPU, memory and host counters stay the machine's. `Container.CreateSystemMonitor()` builds one |
| `OpenTerminalAsync(file, args, GuestPtyOptions)` | a program (default a login shell) on a pty of its own: `GuestPty` |
| `AttachTerminalAsync(sessionId)` | take over a detachable terminal |
| `SpawnAsync(file, args, GuestSpawnOptions)` | a program on pipes, streaming: `GuestSubprocess` |
| `SnapshotAsync(SnapshotOptions)` | save the running machine: `KernelSnapshot` |
| `LinuxSandboxBuilder.FromSnapshot(snapshot)`, `Fork(snapshot, n)`, `ForkAsync(n)` | resume a saved machine, or several |
| `LinuxSandboxBuilder.WithNetwork(NetworkOptions)` | eth0 for the guest, reaching only the hosts it allows |
| `LinuxSandboxBuilder.WithMount(path, IFileSystem, readOnly)`, `MountAsync(...)` | a Computerwelt file system mounted in the guest, live: `Mount` |
| `LinuxSandboxBuilder.WithDisplay(DisplayOptions)`, `WithInput()` | `/dev/fb0` read by the host, and `/dev/input/event0..2` fed by it: `Kernel.Display`, `Kernel.Input` |
| `LinuxSandboxBuilder.WithGpu(GpuOptions)`, `WithGl(GlOptions)`, `WithVulkan(VulkanOptions)` | a virtio-gpu (`/dev/dri/card0`, KMS, shown on `Kernel.Display`), and guest GL / Vulkan links to renderers the host supplies: `Kernel.Gpu`, `Kernel.Gl`, `Kernel.Vulkan` |
| `LinuxSandboxBuilder.WithCpus(n)` | several CPUs: the SMP kernel, a host thread per CPU (below) |
| `LinuxSandboxBuilder.WithCodeCache(mib)` | how large each CPU's caches of decoded and compiled guest code may grow, 9 to 24 MiB of guest memory (`kw.cache=`); left out, the kernel picks 24 where memory is plenty, else 9 |
| `LinuxSandboxBuilder.WithMemoryAccess(GuestMemoryAccess.Wrapped)` | opt-in: the guest's compiled code reaches its memory without bounds checks, wrapping inside its own reservation (below, "Guest memory") |
| `Kernel` | the low level: console, vsock (`Kernel.Vsock`: connect, listen), exit status, stats |

## Terminals and streaming programs

```csharp
await using GuestPty sh = await linux.OpenTerminalAsync(options: new GuestPtyOptions { Columns = 120, Rows = 40 });
_ = sh.Output.CopyToAsync(Console.OpenStandardOutput());   // keep reading: the program waits while nobody does
await sh.WriteAsync("cat /etc/os-release; exit\n");
TtyEnd end = await sh.WaitForExitAsync();                  // Exited 0

await using GuestSubprocess gz = await linux.SpawnAsync("gzip", ["-c"]);
gz.DiscardStandardError();                                 // read both outputs, or discard one
Task copy = gz.StandardOutput.CopyToAsync(zipped);
await using (Stream stdin = gz.StandardInput) await stdin.WriteAsync(data);  // then EOF
await copy;
```

kwtty's sessions (`js/core/tty.ts` spawn() and attach(), in `TtySessions.cs`). A
`GuestPty` is a program on a pseudo-terminal: `Output` (a duplex `Stream`: reads are
what it prints, writes are typed in), `ReadAsync`, `ReadAllAsync` (chunks as they
come), `WriteAsync`, `Resize` (SIGWINCH), `Kill(signal)` (default SIGHUP; Ctrl-C is
`"\u0003"` typed into it, as on any terminal), `CloseAsync` (a hangup) and
`WaitForExitAsync` (`TtyEnd`: exited with a code, killed by a signal, closed by the
host, or lost). A `GuestSubprocess` is a program on pipes: `StandardInput` (disposing
it, or `CloseStandardInput`, is EOF), `StandardOutput` and `StandardError` streamed
apart while it runs, `Kill` (default SIGTERM). Output is a pull: vsock credit follows
what is read, so a program nobody reads blocks, and `WaitForExitAsync` reads (and
holds) output while it waits.

The sandbox's limits apply as to an exec: `ExecutionLimits.Timeout` over the session's
life and `MaxOutputBytes` per output (options may lower them, not raise them); past
either the program gets SIGKILL and the session fails with `GuestProcessException`
`ETIMEDOUT` or `ENOBUFS`, after the bytes up to the limit. The `CancellationToken`
given to `OpenTerminalAsync` or `SpawnAsync` kills the program (`ABORTED`) for the
session's whole life (upstream's `signal` only aborts the opening). A program that
cannot start is `EREMOTE` with `Stage` (`exec`, `chdir`, `user`) and `GuestCode`
(`ENOENT`, ...).

With `GuestPtyOptions.Detachable` the guest keeps the session (program and pty) when
its connection is reset under it, for `DetachTimeout` (default 60 s), and
`AttachTerminalAsync(pty.SessionId)` takes it over: the same pid and pty, with the
last 64 KiB of output replayed first; a connection that still had it ends `Lost`. Only
a snapshot restore resets a connection that way (a host close hangs the session up), so
a detachable terminal is what survives a restore: the snapshot lists it
(`KernelSnapshot.Ttys`), and `AttachTerminalAsync(snapshot.Ttys[0])` takes it over in
the restored machine.

Keystroke echo (the pty's line discipline) round-trips in about 0.13 ms, a line
through `cat` in 0.2 – 0.4 ms (median, steady state).

## Save and restore a machine

```csharp
await using GuestPty sh = await linux.OpenTerminalAsync(options: new GuestPtyOptions { Detachable = true });
KernelSnapshot snap = await linux.SnapshotAsync(new SnapshotOptions
{
    Commit = (s, ct) => File.WriteAllBytesAsync("vm.snap", s.Encode(), ct),   // stored, then stopped
});

KernelSnapshot saved = KernelSnapshot.Decode(await File.ReadAllBytesAsync("vm.snap"));
await using LinuxSandbox restored = LinuxSandbox.CreateBuilder().FromSnapshot(saved).Build();
await using GuestPty again = await restored.AttachTerminalAsync(saved.Ttys[0]);

LinuxSandbox[] forks = await linux.ForkAsync(4);   // four machines from this point; this one runs on
```

`js/core/snapshot.ts` and the snapshot half of `kernel.ts` (`Snapshot.cs`,
`KernelSnapshots.cs`). The kernel parks every task (`arch/wasm/kernel/park.c`), so a
snapshot is the guest's memory, without its free pages and (when it stops) its clean
file cache, plus a few host values: the idle base shell in a 256 MiB guest is 17 MiB,
taken in about 50 ms with `Stop` (which drops the caches first). `SnapshotAsync()` alone lets the machine run on, `Stop`
stops it, and `Commit` stops it only once the commit has stored the snapshot, so a
failed save (`SnapshotCommitException`, also after `CommitTimeout`) never loses the
machine; `Hold` then decides whether it stops or goes on. A restore needs the same
kernel build, the same devices and CPU count and the same disks, unwritten since, or
it is refused with the reason (`SnapshotException`). The guest's monotonic clock goes
on from the snapshot; vsock connections are reset (an exec in progress fails), except
that the guest keeps detachable terminals for an attach.

`Encode` writes upstream's format (`KWSNAP1`), byte for byte: a snapshot the Node
host saved restores here, and one saved here restores there, with the same kernel.
One addition, which upstream's decoder skips: the modules kwemu's JIT had compiled into
each table slot, after the memory (`jitBytes` in the header; `KernelSnapshot.JitModules`).
A restore asked to (`FromSnapshot(snapshot, restoreCompiledCode: true)`,
`KernelOptions.RestoreCompiledCode`) installs them again (compiled on background threads,
all cores but one) and tells kwemu so (caps bit 11,
`build/kernel-patches/kwemu-keep-jit-across-restore.patch`), which then keeps its compiled
and decoded code instead of starting over: a hot loop compiled 21 blocks after a restore
instead of 97. It is off by default: for a `dotnet build` the compiles it does at once
made a resume slower (more so with more CPUs) and the builds after it no faster. A kernel
without the patch ignores the bit and starts over, as upstream.

Disks are not in the encoding, as upstream: the snapshot records each disk's identity
and write generation (`ISnapshotDisk`). In this process it also keeps a read-only view
of each disk's content at the snapshot point, which upstream does not need: a
`MemoryDisk` or a `CowDisk` freezes its content at a seal (a block written later is
copied first), so `ForkDisks()` gives each fork a `CowDisk` of its own over the
snapshot's disks, and a fork's disk becomes a disk of its own at its first write.
A decoded snapshot has none: restore it with its machine's own disks. A read-only
`FileDisk` takes part (identified by its size and mtime); a writable one is refused.
Guest memory is a mapped region (below), and a restore maps it copy-on-write over the
snapshot's: the first restore writes the snapshot into a region that is never written
again, and every restore and fork of that snapshot is a private view of it, which copies a
page only when its guest writes it. Forks share the pages they only read.

Decoding the 17 MiB and restoring to the first exec takes 125 – 170 ms, against
320 – 475 ms for a boot to the first exec in the same process (with the code image,
three runs under the bench lock, 2026-12-10); a snapshot of a running machine and 3
forks of it to their first exec take 340 – 400 ms.

## Add a network

```csharp
await using var linux = LinuxSandbox.CreateBuilder()
    .WithNetwork(new NetworkOptions
    {
        AllowedHosts = ["example.org", "*.npmjs.org:443", "db.test", "api.test"],
        Hosts = new Dictionary<string, string> { ["db.test"] = "127.0.0.1" },     // a name mapped by the host
        HttpRoutes = new Dictionary<string, HttpMessageHandler> { ["api.test"] = myHandler },   // plain HTTP, answered here
    })
    .Build();
await linux.ExecAsync("wget -q -O - https://example.org/");
```

`js/core/net.ts`, `net-policy.ts`, `net-fetch.ts` and `js/node/net.ts` (`Network/`).
The guest's kwnet device hands Ethernet frames to a user-mode stack in this process
(`NetStack`): ARP, DHCP, a DNS server, ICMP echo for the gateway, TCP terminated here with
flow control and half-close, and UDP as flows, at upstream's addresses (10.0.2.15 for the
guest, 10.0.2.2 the gateway, 10.0.2.3 DNS). Each connection is carried by a backend
(`INetBackend`: `Connect`, `Udp`, `LookupAsync`); the default, `DirectBackend`, uses this
host's sockets and resolver, and is the only code here that reaches the network.

Without `WithNetwork` the guest has no network interface at all. With it, nothing is
reachable until the host says so: every TCP connection, UDP flow and name lookup goes
through the policy before the backend sees it. `AllowedHosts` (empty by default) takes
`host`, `host:port`, `*.domain` and `*`, as `PlaywrightOptions.AllowedHosts` does;
what it does not allow goes to `Policy` (allow, refuse, or `RouteTo` elsewhere), and
without one is refused. A refused TCP connection is reset, a UDP flow gets ICMP port
unreachable, a name is NXDOMAIN without the host's resolver being asked.

On ports 443 and 80 the stack reads the name from the guest's TLS ClientHello (SNI) or
HTTP `Host` before deciding, and connects to that name (`ConnectByName`), not to the
address the guest dialled: allowing `example.org` lets the guest reach `example.org`
and nothing that merely shares its address. Elsewhere the address is checked, or the name
the guest looked up through this stack that resolved to it. A sniffed port is accepted
before the policy decides, so a refusal there is a reset after the connect, as upstream.
`HostLoopback` sends the gateway to this host's 127.0.0.1 (the policy sees `127.0.0.1`).

Addresses have one set of rules (`AddressPolicy`), applied to what the guest dials or writes
in a `Host` or SNI and to every address `DirectBackend` resolves a name to. This host
(0.0.0.0/8, 127/8), link-local addresses (169.254/16, where clouds serve instance metadata),
multicast and reserved space are never reached through a name, nor dialled by the guest; a
name with no other address is refused. `*` means the public internet: a private address
(10/8, 172.16/12, 192.168/16, 100.64/10), and the gateway's loopback with `HostLoopback`,
needs an entry that names it (the address, or a name or `*.domain` resolving to it) or the
`Policy`, and a name allowed only by `*` that resolves to a private address is refused at
connect (`NetEndpoint.PublicOnly`). A `Policy` whose own rules have a wildcard answers
`NetPolicyVerdict.AllowPublic` for what only that wildcard allows, and gets exactly that reach;
`Allow` is the policy naming the host. A `Hosts` target or a `RouteTo` the host chose is
connected as given.

Without HTTP interception, a name binds only a connection's first bytes (the first SNI, the
first request's `Host`); the rest is carried as it is, so a kept-alive HTTP/1.1 connection
can ask for another host, and an allowed SNI can front another `Host` inside TLS on a server
that answers for many names (a CDN). Where that matters, turn on `HttpInterception` (below),
which refuses a request for any host but the one the connection was allowed for.

What the guest can make the host hold is bounded: 1024 TCP connections, 128 of them still
opening (each may hold a host socket that is connecting: a SYN past either cap is reset),
the receive window per connection (256 KiB; bytes past its edge are dropped, and a backend
found holding twice that resets the connection), 256 UDP flows, 32 lookups in flight
(SERVFAIL past it), and on a sniffed port the first 32 KiB, read once as they arrive.

A snapshot keeps the network device (its MAC), as upstream: a restore needs a network with
the same MAC, or none if the snapshot had none, and the restored guest keeps its address;
its connections are gone (their segments get a reset) and new ones go through the new
machine's policy.

Measured (32 MiB through the gateway to a loopback server, `nc` in the guest, under the
bench lock, 2026-12-10): download 31.6 MB/s here, 38.4 MB/s on Node; upload from a pipe
21.7 MB/s here, 32.1 MB/s on Node (an upload from a file reached 160 MB/s here).

## Inject credentials into HTTP

```csharp
await using var linux = LinuxSandbox.CreateBuilder()
    .WithNetwork(new NetworkOptions
    {
        AllowedHosts = ["api.github.com", "pypi.org"],
        HttpInterception = new HttpInterceptionOptions
        {
            Rules =
            [
                new HttpRule
                {
                    Scheme = "https",
                    Host = "api.github.com",
                    SetHeaders = [new HttpHeaderValue("Authorization", HttpSecret.FromProvider(ct => vault.GetTokenAsync(ct)), "Bearer ")],
                },
                new HttpRule { Action = HttpRuleAction.Deny, Host = "api.github.com", Methods = ["DELETE"] },
            ],
        },
    })
    .Build();
await linux.ExecAsync("curl -s https://api.github.com/user");   // carries the token; the guest never had it
```

`Network/Http/`, adapted from gvx's HTTP proxy (`src/Gvx.Netbackend/HttpProxy/`, the same
organisation's sandbox). With `NetworkOptions.HttpInterception` set, every connection the
policy allows on the sniffed ports (443 and 80) is terminated in this process instead of
being relayed as bytes: TLS is answered with a leaf for the name the guest sent (SNI),
signed by a per-sandbox CA, and each HTTP/1.1 request is parsed, matched against `Rules`
and forwarded on a new upstream connection. Without it (the default) nothing changes.

- **Rules** are tried in order; the first that matches decides, and a request no rule
  matches is forwarded unchanged. A rule matches on scheme, host (exact or `*.domain`),
  port, methods, path (prefix, exact or glob) and headers; an allow rule edits the request
  (`SetHeaders`, `AddHeaders`, `RemoveHeaders`), a deny rule answers it here (403 by
  default, `X-Sandbox-Policy: deny`). Interception decides *what a request carries*, not
  *where it may go*: the request must first be allowed by `AllowedHosts` / `Policy`.
- **Secrets** (`HttpSecret.FromValue`, or a provider asked per request, bounded by
  `UpstreamTimeout`) are host values: they are written into the upstream request and
  nowhere else, never into the guest, a log line, an audit record or the stats. A rule that
  injects one must say `Scheme = "https"` and name one host exactly, so a secret never
  travels in clear text or to a name the guest chose. A provider that fails, or a value
  that is not a valid header value, is a `502` and nothing is sent.
- **One host per connection.** Every request's `Host` must be the name the connection was
  allowed for (the SNI for TLS, the first request's `Host` for HTTP), with the port the
  guest dialled, or it is answered `421 Misdirected Request`: a guest cannot open a
  connection to an allowed name and then ask it for the host that gets the token (domain
  fronting). TLS without SNI, and bytes that are not the expected protocol, are reset.
- **Upstream** is a new connection through the same backends (so `Hosts`, `HttpRoutes`,
  `RouteTo` and the loopback rule of `DirectBackend` still apply) and, for HTTPS, a fully
  validated TLS client to the SNI name: this host's roots (`UseSystemRoots`) plus
  `UpstreamRoots`. A failed validation is a `502`, never a fallback to plain bytes.
- **Parsing** is strict HTTP/1.1, as gvx's: conflicting or duplicate framing
  (`Content-Length` with `Transfer-Encoding`, two lengths), bare LF, obs-fold, control
  bytes, dot segments (`..;` included) and encoded slashes in the path, and an absolute target naming
  another host are refused (`400`, `501`, `505`) and the connection is closed, so a
  request the proxy did not see can never be smuggled behind one it did. `Limits` bounds
  the request line (`414`), the header block and field count (`431`) and the time to a head
  (`408`). Other escapes in a path are forwarded as written (apt sends `~` as `%7e`), and path rules compare
  it as written: `/%61dmin` does not match a rule for `/admin`. Responses are relayed with their framing checked. ALPN offers `http/1.1` only
  unless `Http2` is set (below); a WebSocket upgrade is decided like any request, then
  relayed raw. A sniffed `Host` or SNI that is itself an address (`127.0.0.1`, `127.1`,
  `2130706433`) is held to the stack's address rules, so a name never reaches what the
  address could not. Errors carry `X-Sandbox-Policy: error`, are logged (method, host, path and reason,
  never a header value), counted (`Kernel.Network.Stats`: `HttpConnections`,
  `HttpRequests`, `HttpDenied`, `HttpErrors`) and reported to `Audit`.
- **Trust.** At boot (and after a restore) the CA certificate, never its key, is installed
  in the guest as root: appended to each system bundle that exists
  (`/etc/ssl/certs/ca-certificates.crt`, `/etc/pki/tls/certs/ca-bundle.crt`, ...), created
  at `/etc/ssl/certs/ca-certificates.crt` when there is none, kept alone at
  `/etc/computerwelt/http-proxy-ca.pem`, and copied to `/usr/local/share/ca-certificates`
  and `/etc/pki/ca-trust/source/anchors` when they exist, so an `update-ca-certificates`
  keeps it. Programs the sandbox starts get `REQUESTS_CA_BUNDLE`, `CURL_CA_BUNDLE`,
  `NODE_EXTRA_CA_CERTS`, and `SSL_CERT_FILE` where the bundle is the one created (the host's
  own environment wins). Not covered: certifi's bundled roots without `REQUESTS_CA_BUNDLE`,
  Java key stores, NSS databases, roots compiled into a binary, and clients that pin. The
  bundled base image has no validating HTTPS client at all: its busybox `wget` refuses
  `https://` without `--no-check-certificate` ("TLS certificate validation not
  implemented"), and has no curl or openssl; with a distro image (`WithDistro`) the bundle
  is what curl, Python and Node read. `InstallCertificate = false` leaves the guest alone.
- **The CA** is made when the options are first used (ECDSA P-256, a year) and shared by
  every sandbox and fork built from that options instance; its key stays in this
  process. To restore a snapshot elsewhere, give the same `CertificateAuthority` (an
  `X509Certificate2` with its key; `HttpInterceptionOptions.CreateCertificateAuthority`
  makes one to keep). A snapshot records the CA's SHA-256, and a restore whose
  interception uses another CA is refused ("the snapshot's guest trusts another HTTP
  interception CA ..."); a restore without interception is allowed.

### An explicit proxy

`ExplicitProxy = true` adds a proxy for programs that are told to use one, alongside the
transparent interception (which keeps working for the rest). It listens on the DNS
server's address, `10.0.2.3:3128` (`ExplicitProxyPort`), because nothing else answers TCP
there: the gateway `10.0.2.2` is the host's loopback when `HostLoopback` is on, and a
proxy port there would shadow a host service. Programs the sandbox starts get
`http_proxy`, `https_proxy`, `HTTP_PROXY`, `HTTPS_PROXY` (`http://10.0.2.3:3128`) and
`no_proxy` / `NO_PROXY` (`localhost,127.0.0.1,::1,10.0.2.2,10.0.2.3`), unless the host's
environment sets any proxy variable itself.

- **Absolute form** (`GET http://host/path`) is decided per request, as gvx does: each
  request asks `AllowedHosts` / `Policy` (`NetPolicyInfo.ViaProxy`, `Protocol` Http) for
  its own authority, then the rules, and gets an upstream per authority. `https://`
  absolute form, which busybox `wget` sends for HTTPS through a proxy, is answered with an
  upstream TLS connection validated as above, so the guest does no TLS at all.
  `Proxy-Connection` and `Proxy-Authorization` are dropped; an origin-form target is `400`.
- **`CONNECT host:port`** is the first request of its connection or nothing (`405`). The
  target is put to the policy *before* the tunnel opens, and one it refuses, an address
  the stack would not route (loopback, the subnet, IPv6) included, is `403` at once with
  an audit record; nothing reaches the network. Inside the tunnel, TLS is intercepted as
  for a transparent connection, with one more check: the SNI must be the CONNECT host,
  else the handshake is refused (a tunnel opened for one name cannot carry another);
  plain HTTP inside is parsed with the CONNECT host as the connection's host.
- Every request through it still meets `MaxConnections`, the rules, `421` for another
  host, and the parser's limits; a refused one is `403` with `X-Sandbox-Policy: deny`.

### HTTP/2

`Http2 = true` offers `h2` in ALPN on intercepted TLS (transparent or in a CONNECT
tunnel); off by default, as HTTP/1.1 alone is the smaller attack surface. The server is
this package's own (`Http2Session`, `Hpack`; RFC 9113 and 7541, no new dependency), and
applies the same rules per stream to the HPACK-decoded fields: a deny is answered on its
stream, a secret is set on the upstream request, and an `:authority` (or `host`) other
than the SNI, or another port, is `421` on that stream while the connection goes on.
Upstream, each guest connection gets a `SocketsHttpHandler` whose every connection is
opened through the same backends to the policy's target and validated against the same
roots: HTTP/2 when the origin offers it in ALPN, HTTP/1.1 when it does not (then up to
`Http2MaxConcurrentStreams` upstream connections for one guest connection). `h2c`
(cleartext upgrade) is still stripped, and server push, extended CONNECT (WebSocket over
HTTP/2) and request trailers are not served (a client falls back, or the stream is reset).

Its limits, and the attacks they answer: `Http2MaxConcurrentStreams` (100) counts a stream
until its upstream request has ended, even after the guest reset it, and a stream past it
is refused (rapid reset, CVE-2023-44487); PING, SETTINGS, PRIORITY, RST_STREAM, empty
DATA and CONTINUATION frames, unknown frame types and refused streams spend a token
bucket (1000, refilled at 200 a second), and an empty bucket is `GOAWAY
ENHANCE_YOUR_CALM` (CVE-2019-9512, 9515, 9518); a header block is at most 256 frames and
twice `Limits.MaxHeaderBytes` compressed (CONTINUATION flood, CVE-2024-27316); the HPACK
table is 4096 bytes and the decoded list is held to `MaxHeaderBytes` and `MaxHeaders`
(`431`; the HPACK bomb); receive windows are 256 KiB a stream and 1 MiB the connection,
given back as the upstream reads; response data waits for the guest's windows and for at
most 1 MiB queued (CVE-2019-9517); frames over 16 KiB, rising-id and frame-order
violations, and windows past 2^31-1 are connection errors.

The caveat that no proxy can remove: an upstream that reflects request headers (an echo
service, a debug endpoint, an error page quoting the request) hands the secret to the
guest. Scope secret rules to the paths that need them, and to hosts that do not echo.
`TRACE`, whose answer is the request itself, is refused (`405`) under a rule that injects a
secret. Responses wait to be read: an HTTP/1.1 connection queues at most 64 answers (deny
rules included) before it stops reading the guest's requests, and HTTP/2 response headers
count against the same 1 MiB as its data.
Interception adds two host threads per open connection (bounded by `MaxConnections`, 128);
an HTTP/2 connection's streams run as tasks on the thread pool.

Measured host-side (bench lock, 2026-12-11, second of two rounds; a .NET `HttpClient` as
the guest against loopback HTTP/1.1 echo servers through the policy backend, so no guest
cost is in it): a small HTTPS request p50 59 µs direct, 143 µs intercepted over HTTP/1.1
and 172 µs over HTTP/2; 16 requests at a time 57k req/s direct, 20.0k intercepted over
HTTP/1.1 (16 connections) and 21.1k over HTTP/2 (one connection); a 32 MiB HTTPS download
842 MiB/s over HTTP/1.1 and 832 MiB/s over HTTP/2. The explicit proxy costs nothing
measurable over transparent interception: plain HTTP p50 142 µs through it against
139 µs, 23.2k req/s against 20.4k; HTTPS through `CONNECT` 156 µs (HTTP/1.1) and
176 µs (HTTP/2).

Measured (bench lock, 2026-12-10, a loopback upstream, busybox `wget` in the guest, each
in the warm second position): a 32 MiB HTTPS download takes 7.2 s intercepted and 7.15 s
direct, both limited by TLS in the guest; a small HTTPS request 75 ms against 65 ms. Plain
HTTP, where the guest does no crypto, shows the proxy's own cost: 32 MiB in 0.18 s against
0.08 s, a small request 9 ms against 2 ms.

## Host commands

```csharp
await using var linux = LinuxSandbox.CreateBuilder()
    .WithMount("/mnt/work", bash.FileSystem)
    .WithBuiltin(new JqBuiltin())                                       // a command of the Bash half
    .WithExtension(new TicketsExtension())                              // an IShellExtension, as one unit
    .WithBuiltin("greet", ctx => ExecResult.Ok($"hi {ctx.Arguments[0]}\n"))  // a DelegateBuiltin
    .WithCommand("upper", async c =>                                    // the low-level form
    {
        var buf = new byte[4096];
        for (int n; (n = await c.Stdin.ReadAsync(buf, c.CancellationToken)) > 0;)
            await c.Stdout.WriteAsync(Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(buf, 0, n).ToUpperInvariant()), c.CancellationToken);
        return 0;                                                       // or HostCommandResult.Killed("TERM")
    })
    .Build();

await linux.ExecAsync("cd /mnt/work && jq -r .name data.json | upper; greet you");
await linux.AddBuiltinAsync(new DelegateBuiltin("late", ctx => ExecResult.Ok("late\n")));  // RemoveCommandAsync too
```

`js/core/commands.ts` (`Commands.cs`, `Kernel.Commands.cs`): the reverse of exec. Each
name becomes `/run/kw/bin/NAME`, a link to the guest's `kwbox`, first on `PATH`, made by
`kwbox cmd sync NAME...` run as root through kwtty whenever the set changes. A guest
process that runs it is a real process (`kwcmd` under that name) that connects to vsock
port 1020 here and relays: its arguments, environment, working directory, pid, uid, gid
and terminal flags and size arrive first, stdin is read only as the host reads it (a
pull per read, so a command leaves alone what it does not read), stdout and stderr are
written back as they come, and the handler's result ends the process: an exit status,
or a signal it dies by. A throw prints `NAME: message` on its stderr and exits 1; when
the guest process is killed the connection ends and the handler's `CancellationToken`
fires. Builder commands are linked at boot and execs wait for them; `Kernel.AddCommandAsync`
/ `RemoveCommandAsync` (and the sandbox's) change the set at run time. Errors are
`HostCommandException` with upstream's codes (`EINVAL` for a name that is not a file
name, or `kwbox`/`kwcmd`; `ENODEV` without vsock; `ENOENT` without kwbox in the guest;
`ETIMEDOUT`). A trivial command costs 1.2 – 2 ms per call from a guest shell loop on
the guest's own root (100 calls, against 0.5 – 1 ms for `/bin/true`), and 2.4 – 3.9 ms on
a host root (where `/bin/true` is loaded over 9p too), under the bench lock with the code
image.

`WithBuiltin` and `WithExtension` take the Bash half's own types, so the commands a
host registers with `BashBuilder` register here unchanged (`HostCommands.FromBuiltin`
is the adapter). The same shared instance runs for every guest process, with a
`BuiltinContext` of its own: the guest's name and arguments; a fresh `ShellState` whose
working directory is the guest's and whose exported variables are the guest's
environment; its stdin read to the end before it runs (a Bash builtin takes its input
whole), or none when stdin is a terminal, as in Bash with nothing piped; no shell hooks
(there is no shell to call back into: `xargs` or `find -exec` fail, saying so); and the
sandbox's `ExecutionLimits`: the timeout (exit 124, cancelled also when the guest
process dies), and `MaxOutputBytes` on stdin, stdout and stderr each, past which the
command fails with a message rather than passing on a silent prefix. Its `ExecResult`
goes back as bytes. `WithoutBuiltin` withholds a name after every registration, as in
Bash. There is no `WithCommandResolver`: the guest needs every name as a link before
it can run it, so names must be enumerable.

The builtin sees the file system the guest process sees, with no path translation: its
`FileSystem` is the guest's whole tree as that process sees it, and its working
directory is the process's cwd, unchanged, as a Bash builtin gets the session's one
`IFileSystem` and the shell's cwd. So `cd /root && jq . data.json`, `jq . /root/data.json`
and `jq . ../root/data.json` from /tmp read the same bytes the guest's `cat` reads,
mounts included, read-only where the mount is. There are two ways to get there, and the
default keeps the guest as it is without commands.

**The guest's own files (default).** The root stays the initramfs in guest memory, and
the command's file system is served by the guest itself (`GuestFileSystem.cs`): on the
command's first file access the host starts a file server in the guest *as the process
that ran the command*, and every `IFileSystem` call becomes system calls there. The
server is kwwasi, the base's runner for WASI programs (guest/src/kwwasi.c, host side
js/core/wasi-exec.ts): a guest process that connects to vsock port 1021 and performs
every file operation the host asks for (openat, read, write, getdents, fstatat, mkdirat,
unlinkat, renameat, symlinkat, readlinkat, ftruncate, utimensat) with its own
descriptors and credentials. Here the host is the "program": it answers kwwasi's START
with "the host has the module" and sends the requests itself; no wasm is involved.
Before one starts, a root control server (one per kernel, also kwwasi) reads the
process from the guest kernel: `/proc/PID/exe` must be kwbox (a host command's process,
not any process), and its file-system uid and gid, umask, root directory and mount
namespace are read there (the uid and gid kwcmd sent are not used). The server is
then `nsenter -t PID -m -r -F -S UID -G GID kwwasi` with that umask, started through
kwtty, and the control server checks it runs as meant (ids, no supplementary groups,
root, namespace). Its connection is matched by a random token in its environment.

What follows from it: permissions are the guest kernel's for that process (alice's
command cannot read root's 0600 file, and what it writes is alice's, under her umask);
a chrooted process's command sees the chroot (and gets no server when kwwasi is not in
it); a path means what it means to the process; and nothing is cached on the host, so
a write the command made is what the guest reads next and a guest write is what the
command reads next, with no caches to drop. Less than the process has, never more:
supplementary groups are not carried (a file reachable only through one is refused),
nor capabilities beyond the uid, nor a user namespace. Not in the protocol: owners in
`stat` (`Uid`/`Gid` read 0) and `statfs` (`GetUsage` is zero); `chmod`, which WASI
lacks, runs as `chmod` under the same `nsenter`, one guest process per call. A server
outlives its command: it goes back to an idle set kept by identity (up to 4 per
identity, 16 in all; they are kwwasi processes in the guest's `ps`), so the next
command of the same user starts nothing. One whose call was cancelled, or whose
process was killed, is ended instead.

The pid in kwcmd's START is still a claim, so two defences sit on it: a server is
refused while more than one live command connection claims the pid, and a running one
is revoked when another connection claims its pid. A genuine kwcmd connects right after
its exec, and the server starts milliseconds after that exec was seen, so a forged claim
of another process's pid shows as two claims. What is left is a forged claim that no
procfs file can disprove (the guest's vsock source port per socket is not exposed): it
matters only between guest users who distrust each other, which is outside what this
sandbox is for (one agent per sandbox), so it is accepted rather than closed.

Measured warm (not the first sandbox in the process), under the bench lock, with the
code image, against the host root below (two runs each): boot 155 – 300 ms against
285 – 400 ms; a command with no file access 1.2 – 1.4 ms against 2.4 – 2.9 ms; one
that reads a small file 2.1 – 4.1 ms against 2.3 ms; one that writes one 2.9 – 3.2 ms
against 12 – 13 ms (the cache drop); 16 MiB read and written by a builtin 54 – 68 ms
(470 – 600 MB/s) against 23 – 26 ms; 100 small files written, listed, read and removed
by a builtin 123 ms against 10 – 19 ms (each operation is a round trip into the guest).
The guest itself runs as without commands: 16 MiB written to /tmp at 1.4 – 1.8 GB/s
against 134 – 375 MB/s, 100 small files 17 ms against 240 – 360 ms, 100 execs
51 – 117 ms against 164 – 193 ms.

**The root on a host file system (opt-in, `WithRootFileSystem`, below).** Every file of
the guest but /dev, /proc, /sys and /run is a file of an `IFileSystem` this process holds,
and the command's file system is that one with each `WithMount` file system at its guest
path inside it (`GuestMountView.cs`): reads and writes happen on the host with no guest
process in between, which is what a host that owns the files wants, and what bulk work
from the host side is fastest on. /dev, /proc, /sys and /run are the kernel's views and
runtime state, not files: the builtin sees them as the empty directories they are in the
root file system, and its access is the host's (no guest permissions). Coherence: a guest
`write(2)` reaches the file system before it returns, so a builtin reads what a guest
process just wrote; the other way the guest keeps names, attributes and pages it looked
up for up to 1 s (kw9p's fixed `metatimeout=1000`), so when a command changed anything
through its file system the host drops the guest's caches (`echo 2 > /proc/sys/vm/drop_caches`,
as root through kwtty) before it sends the process its exit status. That costs 7 – 10 ms,
once per command that wrote, and is global; a file a guest process holds open keeps its
cache. `Kernel.DropGuestCachesAsync` does the same for any other host change.

The low-level form's `HostCommandContext.FileSystem` is the same in either mode.

The authority stays the host's: the guest runs only names the host registered (a link
the guest makes itself, `kwbox cmd sync evil`, or `kwbox cmd run evil` reaches the host
and is answered "the host does not provide this command", exit 127), a handler is code
the host wrote, and nothing in the guest can add one. Everything the guest sends (name,
arguments, environment, cwd) is a claim any guest process can make by connecting to port
1020, so treat it as input, never as identity. The pid and, on demand, the user
(`HostCommandContext.GetUserAsync`) are the guest kernel's word about the process that opened
the connection; the uid and gid the request carries are not given to a handler. A low-level `WithCommand` handler runs
under no limit of the sandbox's: it is host code and enforces what it needs.

Commands are host state, as upstream: a snapshot keeps the guest's links but not the
handlers. A restore built with `FromSnapshot(...).WithBuiltin(...)` links its own set
(`kwbox cmd sync` replaces the snapshot's links), so a name the restored machine no
longer has disappears from `PATH`; `LinuxSandbox.Fork` gives each fork the sandbox's
commands as they are at the fork. The root's files are host state too; see below for
how a snapshot carries them; with the root in guest memory the files are the snapshot's
memory and nothing more is needed. A command running at the snapshot point has its
connection reset in the restored machine (the guest process exits 126), and so has each
kwwasi file server (they exit; the restored machine starts its own).

## The root on a host file system

```csharp
var root = new InMemoryFileSystem(new FsLimits { MaxTotalBytes = 256L << 20 });
await using var linux = LinuxSandbox.CreateBuilder()
    .WithRootFileSystem(root)                 // or none: a fresh one
    .Build();
await linux.ExecAsync("echo hi > /root/note");
byte[] note = await root.ReadFileAsync("/root/note");     // the guest's file, in place
```

No upstream counterpart (`GuestRoot.cs`): the base shell runs on its initramfs, in guest
memory, which the host reads only through the guest (a command's `FileSystem`, above,
or `ReadFileAsync`/`ExportAsync`). Opt-in, for a host that wants to own the guest's files.
With a host root, once kwtty answers, the host seeds
the `IFileSystem` with the initramfs it booted (the same cpio the guest unpacked;
skipped when it already holds a root, an `/init`), serves it over 9p with every file
owned by root, and runs what the base's `/init` does for a distro: kw9p mounts it, /dev,
/proc, /sys and /run move into it, `pivot_root` makes it the root of every process
(busybox init and the kwtty server included), the old root is detached and its /tmp
dropped. Builder mounts are then mounted inside it, and execs wait for all of it. What
stays guest-only is what is a kernel view or runtime state on any Linux: /dev (devtmpfs,
devpts, /dev/shm), /proc, /sys and /run (where the host commands' links live).

The costs, against the initramfs root (the same machine, under the bench lock, the
quiet run of each pair, with the code image): boot to the first exec 150 ms becomes
290 – 350 ms; a program start 0.5 ms becomes 1.3 – 1.4 ms (each is loaded over 9p);
16 MiB written to /tmp 1.6 GB/s becomes 125 – 270 MB/s, read back 4.6 – 4.9 GB/s becomes
1.1 – 3.0 GB/s; 100 small files created, read and removed 18 ms becomes 200 – 245 ms
(each create is several 9p round trips). Under load (the same test running beside the
rest of the suite) every figure is 2 – 4 times worse, and the gap keeps its shape. The guest's memory no longer holds the root's files; this
process does, capped (by default) at half the guest memory as the guest's own root was.
Owners are root's (an `IFileSystem` keeps none), hard links, device nodes, FIFOs and
sockets cannot be made in it (/dev, /run and /dev/shm can), and the coherence window is
the mounts' (1 s, or `DropGuestCachesAsync`).

Snapshots: the root is a mount like the others and survives a snapshot with its open
files. Its files are not in the KWSNAP1 encoding, so a snapshot taken in this process
also carries a copy of them taken at the snapshot point (`KernelSnapshot.HasRootFileSystem`),
and a machine resumed from it without a root of its own (`FromSnapshot`, `Fork`) gets a
fresh copy, so forks never share one. A decoded snapshot has no copy: give the root
(`WithRootFileSystem`) or the restore is refused. A snapshot of a machine whose root was
in guest memory cannot be resumed onto a host root (the builder refuses it with
`WithRootFileSystem`).

## Mount host files

```csharp
var bash = Bash.CreateBuilder().Build();                     // its file system, shared below
await using var linux = LinuxSandbox.CreateBuilder()
    .WithMount("/mnt/work", bash.FileSystem)                 // read-write, mounted as it boots
    .WithMount("/mnt/src", new RealFileSystem("/home/me/src"), readOnly: true)
    .Build();

await linux.ExecAsync("make -C /mnt/src O=/mnt/work");      // the guest's writes land in bash's VFS
Mount m = await linux.MountAsync("/mnt/scratch", new InMemoryFileSystem());
m.Changed += c => Console.WriteLine($"{c.Kind} {c.Path}");   // what the guest changed
await m.UnmountAsync();
```

`js/core/9p.ts` and `mounts.ts` (`NineP/`, `Mounts.cs`, `MountSnapshots.cs`): a
9P2000.L server on vsock port 564 whose backend is any `IFileSystem`, and the guest's
`kwbox 9p NAME PATH [ro]`, run as root through kwtty, which mounts it with upstream's
options (`cache=readahead,metatimeout=1000`, msize 128 KiB). Nothing is copied: the
guest reads and writes the file system itself, so Bash, Python and Linux can share one
VFS. The guest reuses names and attributes for up to 1 s, so a change the host makes
shows within that; each guest `write(2)` reaches the file system before it returns.

Mounts given to the builder are mounted at boot, before the first exec runs (an exec
fails with the mount's error when one fails); `MountAsync` mounts at run time, and
`UnmountAsync` (or `umount` in the guest) ends it. Errors are `MountException` with
upstream's codes (`EBUSY` for a path mounted twice or busy at unmount, `EINVAL` for a
bad path, `ENOTDIR`, `ENODEV` without vsock, `ETIMEDOUT`).

The containment is the `IFileSystem`'s: the server resolves every request to a path
inside it, refuses `..` past the root, and never follows a symlink itself (the guest
resolves links, within the mount). A read-only mount answers every change with
`EROFS` in the server, whatever flags the guest remounts it with. The file system's
`FsLimits` reach the guest as errors: past `MaxFileBytes` `EFBIG`, past
`MaxTotalBytes` or `MaxFiles` `ENOSPC`, a name or path too long or too deep
`ENAMETOOLONG`; never a short write. `RealFileSystem(root, mode)` is the one way to
put host files in front of the guest: it resolves every name itself, one component at
a time, so a link on the host that points outside the folder resolves inside it, and
it refuses to create a link that could lead out.

Owners are not kept (an `IFileSystem` has none): files show as uid/gid 1000 (or
`MountOptions.Owner`, which a restore must be given again) and `chown` is accepted and
ignored, as upstream's Node backend. Hard links answer `EPERM`,
extended attributes and device nodes `EOPNOTSUPP`. An open file is a path: it follows
the guest's renames, but once the guest unlinks or replaces its name its reads and
writes answer `ESTALE` (upstream's in-memory backend keeps the orphaned node).

A mount survives a snapshot with its open files, as upstream: the snapshot carries each
mount's path, whether it is read-only, and its 9p session (fids, and the vsock
connection's counters) in upstream's JSON (`devices.vsock.mounts`), and a restore must
be given a file system at each saved path, read-only as it was, or it is refused. The
files themselves are not in the snapshot: the restore serves whatever the given file
system holds, and opens the open files again by path (one that is gone answers
`ESTALE`). Builder mounts that were not in the snapshot are mounted as at boot.

Inode numbers are the hash of each path (an `IFileSystem` has none), which upstream
offers as the opt-in `inodes: "path"` and this host always is; each saved mount says so
in the JSON. So a restore may be given a copy of the tree rather than the same file
system (another `InMemoryFileSystem` with the same files, a folder deleted and created
again under a `RealFileSystem`, a copy on another host): the restored guest's current
directories and open files go on wherever the same path holds the same kind of file,
where upstream's default (the backend's own inode numbers) answers `ESTALE`. The cost is
upstream's for that option: a rename gives the file, or everything below a renamed
directory, new numbers, so once the guest's 1 s attribute cache expires a process whose
current directory was renamed gets `ESTALE` for `.` until it changes directory by path.

Reading a 16 MB file through the mount runs at 130 – 210 MB/s, writing one at
75 – 180 MB/s (an `InMemoryFileSystem`, two runs under the bench lock, 2026-12-10).

## Display and input

```csharp
using Computerwelt.Unkernel.Devices;

await using var linux = LinuxSandbox.CreateBuilder()
    .WithDisplay(new DisplayOptions
    {
        Size = new DisplaySize(800, 600, Dpi: 96),          // offered at each first open of /dev/fb0
        OnChange = mode => Console.WriteLine(mode),         // a program opened it (its mode) or closed it (null)
    })
    .Build();
await linux.StartAsync();

Display display = linux.Kernel!.Display!;
DisplayFrame? frame = display.ReadFrame();                  // the guest's pixels, or null while nothing draws
byte[]? ppm = frame?.ToPpm();                               // or ToRgba(), frame[x, y], ReadRgba(out mode, reuse)
await foreach (DisplayFrame f in display.FramesAsync(TimeSpan.FromMilliseconds(33), ct)) Show(f);

InputDevices input = linux.Kernel!.Input!;
if (input.KeyboardOpen) input.Tap(LinuxKeys.FromName("a")!.Value);   // else send keys to the console
input.Move(5, -3); input.Button(InputCodes.BtnLeft, true);           // the relative mouse
input.MoveTo(0.5, 0.25);                                              // the tablet: 0..1 across the picture
```

`js/core/display.ts` and `input.ts` (`Devices/`). Both are off by default: without
`WithDisplay` the guest has no `/dev/fb0`, and without a display or `WithInput` no
`/dev/input`. kwfb's pixels exist only while a program has `/dev/fb0` open, and one
program at a time (a second open is `EBUSY`); the kernel picks the mode at the first
open from the size offered (64 to 4096 a side, at most 1M pixels; XRGB8888, or
ARGB8888 with `kwfb.alpha=1`) and the host reads the pixels in place, from any thread.
There is no flush or vsync, so a frame read while a program draws is torn, as
upstream's. A display brings the keyboard, the relative mouse and the tablet
(kwinput, Linux key codes; `LinuxKeys` maps DOM `KeyboardEvent.code` names, as
upstream's `domCodeToLinux`, and short aliases like `"enter"` or `"up"`). Presses and
motion reach the guest only while a program has the device open (`KeyboardOpen`,
`StateChanged`); keys still held when it closes are released.

A snapshot keeps both as upstream's `devices.display` and `devices.input` (the
attachment, the size offered, the open mask, held keys and unread events), so a
restored program keeps its picture and its open devices; a restore needs a display,
or none, as the snapshot had (and here input alone too, which upstream cannot give).

Copying a 1280x720 frame takes 0.26 ms, converting it to RGBA 0.9 ms; a key reaches the
kernel's buffer in 0.04 ms (median; the bench lock, 2026-12-11).

Sound (kwsnd) and the camera
(kwcam) are not ported yet: the bundled kernel has both drivers, and their probes
answer that there is no device.

## GPU: virtio-gpu, guest GL, guest Vulkan

```csharp
LinuxSandbox linux = LinuxSandbox.CreateBuilder()
    .WithDisplay(new DisplayOptions { Size = new DisplaySize(1280, 720, 96) })
    .WithGpu()                                                // /dev/dri/card0 + renderD128, 2D KMS
    .WithGl(new GlOptions { Renderer = myVtestRenderer })    // vsock 1019: Mesa virpipe over vtest
    .WithVulkan(new VulkanOptions { Renderer = myVkRenderer })// vsock 1018: the kw ICD's streams
    .Build();
DisplayFrame? f = linux.Kernel!.Display!.ReadFrame();        // the KMS scanout while a client shows one
```

Three upstream pieces, each off by default:

- **virtio-gpu** (`js/core/virtio.ts`, `graphics/js/virtio-gpu.ts`: `Devices/Virtio.cs`, `VirtioGpu.cs`). kwvirtio
  is a virtio transport whose registers are host imports (`wasm_driver_virtio_*`, IRQ 10), with
  split rings the host reads in guest memory; the bundled kernel has it and the stock
  `virtio_gpu` DRM driver (`CONFIG_DRM_VIRTIO_GPU=y`), so `WithGpu` gives the guest
  `/dev/dri/card0` and `renderD128`. The device is upstream's 2D model: display info and an
  EDID of the display's size (`VirtioGpu.FitSize`, `MakeEdid`; `Display.SetSize` is a
  hotplug), 2D resources with scattered backing, `SET_SCANOUT`, `TRANSFER_TO_HOST_2D` into a host
  copy (converted to XRGB8888), `RESOURCE_FLUSH` (`GpuOptions.OnFlush`), and the cursor queue.
  While a KMS client (Xorg's modesetting, Weston, SDL kmsdrm, Mesa's llvmpipe on dumb buffers)
  shows a framebuffer, `Kernel.Display` shows that picture instead of kwfb's; without
  `WithDisplay` the display has no `/dev/fb0`. Everything 3D goes to an `IGpuBackend` if the host
  gives one (`GpuOptions.Backend`: features, capsets, commands with the guest memory they may
  touch, answered now or later; fenced answers in order, an unfenced one holds the queue), else
  `ERR_UNSPEC`, and Mesa renders in software. A snapshot keeps the transport (`devices.gpu`, the
  rings and status), and is refused while a program holds resources (`virtio-gpu resources`),
  as upstream's.
- **Guest GL** (`graphics/js/gl.ts`, `gl-stream.ts`: `Devices/Gl.cs`). The guest's forwarder
  (`kwbox vtest`, vtest-bridge.c, in the base) carries Mesa's virpipe clients
  (`/tmp/.virgl_test`) over one vsock stream to port 1019; `VtestStreamHost` demultiplexes it
  (u32 length, u32 client, u8 OPEN/DATA/CLOSE/READY/LOG) to an `IVtestRenderer`, with upstream's
  back pressure (a busy renderer stops the reads). `LinuxSandbox` starts the forwarder after the
  boot and adds `kw.gl=1` (the guest's profile then points Mesa at virpipe when there is no render
  node). Renderer state is not in a snapshot; the forwarder relinks by itself after a restore.
- **Guest Vulkan** (`graphics/js/vk.ts`: `Devices/Vulkan.cs`). Port 1018, a renderer connection per
  guest stream (`IVulkanRenderer`). The guest side is the ICD `libvulkan_kw.so`, which the
  embedded kernel's base does not carry (built with `KW_VK=0`).

Upstream's renderers are browser ones: virglrenderer compiled to wasm on WebGL2 (`virgl.wasm`,
`gl-gpu.ts`), and a WebGPU replay of the Vulkan subset with a SPIR-V to WGSL translator
(`vk-host.ts`, `vk-exec.ts`, `kwvk-naga.wasm`). None of them is ported: this host has no WebGL2
or WebGPU, so the renderer is the host's to supply, behind the interfaces above. The optional
package `Computerwelt.Unkernel.Gpu` (Silk.NET) gives a host the native ground for one: a headless
OpenGL ES 3.2 context (EGL surfaceless, Mesa llvmpipe with no GPU) and a WebGPU adapter
(wgpu-native over Vulkan/lavapipe); its README has the evaluation. Video (`va*.ts`, kw VA-API
on WebCodecs) is not ported either.

## What the guest can reach

Only what the kernel imports: its own memory (a mapped region of this process), the disks it
was given, the console, and vsock to this host, where the only servers are the
host's own kwtty client, the 9p server of the file systems it was given
(`WithMount`, and the root when it is a host file system), each confined to its
`IFileSystem`, the host commands it was given (above), which answer only the
names the host registered, and the kwwasi file servers the host starts for them, which
the guest runs and the host only sends requests to; and the network only when the host
adds one (above), and then only the hosts it allows; HTTP interception changes what an
allowed request carries, never what is allowed. A display and input add nothing the guest
reaches: the host reads the guest's pixels and queues events for it. A virtio-gpu adds the
device's queues, which the host reads in guest memory; its 3D commands, and the guest GL and
Vulkan links, reach exactly the renderer the host registered, which sees the guest memory a
command names and nothing else. No other host file system and no
host process. Two sandboxes share nothing mutable; compiled code is shared
between kernels of one module, and holds no state of either.

## How it runs

| unkernel (JavaScript) | here |
|---|---|
| `js/core/kernel.ts` | `Kernel` |
| JSPI: a wasm stack per kernel task, suspended on `wasm_switch_to` | a thread per kernel task, exactly one running per CPU (`KernelStack`) |
| `js/core/cpu.ts`: a worker per CPU, each another instance of the module | a runtime and instance per CPU on the one memory (`KernelCpu`, `Kernel.Smp.cs`) |
| `js/core/kpatch.ts`, `kremap.ts`: the SMP kernel as a patch in the bundle | `KernelPatch`, `KernelModule.Smp` |
| a `WebAssembly.Memory` (an `ArrayBuffer` or `SharedArrayBuffer`) | `MappedMemory`: a mapped region (below) |
| `js/core/wasi.ts` | `WasiHost` |
| `js/core/vsock.ts` | `VsockDevice`, `VsockHost`, `VsockConnection` |
| `js/core/tty.ts` | `Kwtty` (exec), `GuestPty`, `GuestSubprocess` |
| `js/core/block.ts` | `BlockHost`, `IBlockDevice` |
| `js/core/net.ts`, `net-policy.ts`, `net-fetch.ts`, `js/node/net.ts` | `NetStack`, `NetPolicyBackend`, `NetRoutes`, `DirectBackend` (`Network/`) |
| the event loop under net.ts | `NetLoop`: a serial executor drained by whichever thread posts first |
| `js/core/9p.ts`, `mounts.ts` | `P9Server` (`NineP/`), `MountTable`, `Mount` |
| `js/core/commands.ts` | `HostCommandTable`, `HostCommand`, `HostCommandContext`; `HostCommands.FromBuiltin` for the Bash half's `IBuiltin` |
| `js/core/display.ts`, `input.ts` | `Display`, `InputDevices`, `LinuxKeys` (`Devices/`) |
| `js/core/virtio.ts`, `graphics/js/virtio-gpu.ts` | `VirtioHost`, `Virtqueue`, `VirtioGpu`, `IGpuBackend` (`Devices/`) |
| `graphics/js/gl.ts`, `gl-stream.ts`, `vk.ts` | `GlHost`, `VtestStreamHost`, `IVtestRenderer`; `VulkanHost`, `IVulkanRenderer` (`Devices/`) |
| V8 (Liftoff, TurboFan) | the WACS interpreter and the Liftoff IL compiler |

kwemu's JIT tier is the host's (`JitHost`, js/core/jit.ts): kwemu hands over a
wasm module per hot aarch64 block, which this engine compiles (on a background
thread; kwemu interprets the block until its code is installed) and installs in
the kernel's function table. `KernelOptions.Jit` turns it off; `Kernel.Jit`
counts what it did.

Not ported (yet): the network's Tailscale tunnel and Wisp backend, CONNECT (`connectGuest`),
sound, the camera and the other devices but the display and input.

## Several CPUs

`WithCpus(n)` (`KernelOptions.Cpus`) boots the SMP kernel, which the bundle carries as a
patch to its UP kernel (upstream's `loadKernelModule(source, { smp: true })`):
`KernelModule.Smp` applies it once and keeps the result, byte for byte what upstream
derives. Each CPU is another instance of the module on the same shared memory, as
upstream, in a `WasmRuntime` of its own (its globals, such as the kernel stack pointer,
are its own); its tasks are threads, exactly one of them running per CPU, so up to n
kernel threads run at once. CPU 0 serves every device; another CPU serves only what
upstream's `cpu.ts` does (switches, clocks, randomness, the console, panic text, exit, and
kwemu's JIT into its own instance's table) and ends the session on anything else.

- The kernel brings its other CPUs up after it boots (`wasm_cpu_start`); the first one
  it asks for is instantiated at once, the later ones in the background meanwhile.
- A secondary CPU idles in `memory.atomic.wait32` on its word of pending interrupts;
  an IPI sets bits there and notifies (`KernelWaits`, one per kernel). CPU 0 idles in
  `poll_oneoff`, which an IPI to it ends.
- Upstream ends a session by terminating the CPU threads. Here the exit drops every
  parked stack, wakes every wait, and interrupts running code at its next loop header
  (the IL tier's stack check), so every thread unwinds; for that reason several CPUs
  need the IL tier (`KernelOptions.Compile`).
- `Kernel.Stats.Cpus` is the count the kernel got, and `Stats.CpuLimit` why it is fewer
  than asked for, as upstream: `max` (more than 16 asked: 16), `kernel-not-smp` (no SMP
  kernel: one CPU), `unsupported` (the interpreter: one CPU). `module-not-smp`,
  `not-isolated` and `not-worker` cannot happen here.
- A snapshot records the CPUs, and a restore needs as many (`the snapshot has 4 CPUs, this
  machine has 2`); `ForkAsync` and `FromSnapshot` take the snapshot's count.
- `Kernel.Jit` sums every CPU's JIT; `Kernel.JitPerCpu` has each.
- Differences from upstream: console output from every CPU goes out directly under a
  lock, where upstream's CPUs share a console ring that CPU 0 empties; and every kwblk
  request goes to CPU 0, where upstream's other CPUs read some disks themselves.
- The SMP kernel is another module, so it has a code image of its own
  (`Computerwelt.Unkernel.Image.Smp.dll`, below).

Measured with `bench/Computerwelt.Unkernel.Benchmarks` (`--cpus N`; `node/bench.mjs --cpus N`
for upstream), last of three rounds, ms, on a 4-core machine shared with other work (load
about 2), so the 4-CPU rows had fewer than four free cores:

| | 1 CPU | 2 CPUs | 4 CPUs | Node 1 | Node 2 | Node 4 |
|---|---|---|---|---|---|---|
| first boot to first exec | 505 | 1304 | 841 | 195 | 620 | 408 |
| later boot | 161 | 985 | 978 | 145 | 343 | 346 |
| sha256 20 MB | 963 | 584 | 639 | 764 | 509 | 544 |
| 4x sha256 20 MB, in parallel | 3839 | 2107 | 1439 | 2946 | 2508 | 964 |
| shell loop 20k | 2177 | 2338 | 2765 | 874 | – | – |
| fork+exec 50x | 47 | 41 | 50 | 16 | 24 | 27 |

Four jobs on four CPUs run 2.7x faster than on one (upstream 3.1x). Single-threaded work
on the SMP kernel costs up to a quarter more (the shell loop on four CPUs), and bringing
the other CPUs up makes a boot slower. Upstream's SDK with several CPUs stalled on
the `stdout 16 MB` workload here, so its other rows were not taken.

## Guest memory

Guest memory is a mapped region (`MappedMemory`): anonymous shared memory
(`MemoryMappedFile.CreateNew` with no name: an unlinked shm object on Linux and macOS, a
section of the paging file on Windows; no file on disk), mapped once at the memory's size.
It never moves, so the CPUs of an SMP kernel share it and atomics on it are the
processor's; pages are committed as the guest touches them; and it may be larger than a
managed array: up to 16384 MiB with the bundled kernel, the wasm64 one, and 4096 MiB with a
32-bit one (`WithMemory`; the default stays 256). Every wasm access is still bounds-checked against the memory's length,
so a trap stays a trap. The one piece of unsafe code is the ref to the region's first
byte (`MappedMemory.Base`). `COMPUTERWELT_UNKERNEL_MEMORY=array` keeps the managed array
(2047 MiB at most, no copy-on-write forks), for comparison. Against it, the mapped memory
costs nothing measurable (the same benchmark, one CPU: boot 161 / 221 ms, shell loop
2177 / 2274, seq|sort|md5sum 3730 / 3773, stdin 16 MB 514 / 506, mapped / array), and
three forks of a snapshot run to their first exec in 108 ms against 143, the process at
867 MiB against 1444 (the forks share the snapshot's pages until they write them).

The bundled kernel is the wasm64 one (`vmlinux`, memory64 and table64), so a guest may have
more than 4 GiB, on one CPU or several. A 32-bit kernel (upstream's `vmlinux32.wasm`, the same
kernel lowered to a 32-bit memory) still runs when given as `KernelOptions.Module`, up to
4 GiB; a snapshot of one restores only on a kernel of the same kind.

`WithMemoryAccess(GuestMemoryAccess.Wrapped)` (`KernelOptions.MemoryAccess`; `ContainerBuilder`
has it too) is an opt-in for speed. kwemu's compiled blocks then reach the guest's memory with
no bounds check and no branch: an address is masked into the next power of two of the memory's
size, and an offset of up to 1 MiB added (`WasmSharedCode.WrapMask`). The mapping is reserved
that large (the power of two plus 1 MiB, address space only, committed where touched), and the
engine refuses the code for a memory whose mapping is smaller, so every address the masking can
make is inside this guest's own region: the sandbox is exactly as contained. What changes is
the answer to an access past the end of the memory, which only a bug in the kernel or kwemu
makes: another byte of the guest's own memory, or of the unused reservation beyond it, instead
of a trap that stops the machine. The kernel's memory never grows, so nothing written beyond its
end ever becomes part of it. The kernel's own code (the image) stays checked either way, and
code compiled to wrap is cached apart from code compiled checked. kwemu's guest accesses go
through its software TLB, three wasm accesses each, and those checks were all of its memory
benchmark's gap to V8, which checks none (its guard regions): kbench mem in the kernel
1041-1081 ms checked, 868-971 wrapped, V8 815-838 (`todo.md`).

## Speed

Against unkernel's own Node SDK on the same machine
(`bench/Computerwelt.Unkernel.Benchmarks/compare.sh`): guest code runs 1.4 – 3.7× slower
than on V8, with kwemu's JIT and without. The first kernel in a process boots in about
0.75 s with the code image (below) against V8's 0.2 s, and later kernels in about 0.4 s;
starting a process in the guest (exec, fork) is still 7 – 10× V8's. `todo.md` has the
table and where the rest of the gap is. Those were taken with the 32-bit kernel on both
sides; Node still runs the npm release's 32-bit kernel, and this host now embeds the wasm64
one, which runs as fast here (below, "The kernel in the package").

## The code image

A kernel compiles its functions as it calls them: without help, the first kernel in a
process spent about 4.8 s on that (the IL compiler over the ~3,800 functions a boot runs,
then RyuJIT over their IL). `KernelImage.BuildAsync` boots the kernel, runs a training
workload (`KernelImage.DefaultTraining`), and writes every function it compiled as an
assembly of its own, `Computerwelt.Unkernel.Image.dll` (`WasmCodeImage`);
`build/build-image.sh` then compiles it to machine code with crossgen2 (ReadyToRun), and
the package carries it next to `Computerwelt.Unkernel.dll`. A kernel of the module the
image was made from takes those functions instead of compiling them; one the training did
not reach is compiled when first called, as before. `KernelModule.CodeImage` says whether
an image is in use.

- An image applies to one kernel (the SHA-256 of its wire bytes) and one build of
  `Computerwelt.WebAssembly` (its module version id): any other pairing is refused, and
  the kernel compiles as it would without one. `COMPUTERWELT_UNKERNEL_IMAGE=0` turns it
  off; `=path` loads another.
- The machine code is for the build machine's platform (linux-x64 in the pipeline). On
  another platform the runtime compiles the image's IL instead, which still saves the IL
  compiler's work.
- The package sets the application's `System.Runtime.TieredPGO` to false
  (`buildTransitive/`; `ComputerweltUnkernelTieredPGO=true` keeps the runtime's default).
  With it, a hot ReadyToRun method is recompiled first with instrumentation, and a kernel
  function that loops for long from one call stays in that slower code (gzip 4 MB settled
  at 1.55 s against 0.9 s).
- It is 40 MB of the package.
- The SMP kernel (`WithCpus`) is another module, so it has its own image,
  `Computerwelt.Unkernel.Image.Smp.dll`, trained on two CPUs; `build/build-image.sh` makes
  both and the package carries both (48 MB more).

## The kernel in the package

`build/build-kernel.sh` builds `unkernel.wasm` from `.reference/unkernel`
with upstream's own `kernel/build.sh` (about 45 minutes on 4 cores, most of it
building LLVM's linker), and a local build embeds what it built. What the release
embeds is that build committed to the repository, `kernel/unkernel.wasm`, checked
against the SHA-256 the csproj pins; `kernel/README.md` records its sources and how
to replace it. `KernelModules.Bundled`
is the embedded kernel; `KernelOptions.Module` (or
`LinuxSandboxBuilder.WithKernel`) takes another.

The kernel is the wasm64 build, not the 32-bit one upstream's release bundles (the same
kernel, lowered by `wasm-opt`): here it runs as fast, and it takes more than 4 GiB of guest
memory. Measured with `bench/Computerwelt.Unkernel.Benchmarks` before the switch, bench lock,
one CPU, kwemu's JIT, code images, the median of three processes of the last of three rounds,
ms:

| | 32-bit | wasm64 | wasm64, no code image |
|---|---|---|---|
| first boot to first exec | 482 | 466 | 3955 |
| later boot (median of 22) | 166 | 166 | |
| exec true | 2.1 | 2.0 | |
| shell loop 20k | 2051 | 2074 | |
| fork+exec 50x | 42 | 40 | |
| seq\|sort\|md5sum 100k | 3560 | 3623 | |
| gzip 4 MB | 330 | 347 | |
| stdout 16 MB | 715 | 698 | |
| stdin 16 MB | 512 | 538 | |
| sha256 20 MB | 976 | 1045 | |
| 4x sha256, 2 CPUs | 2183 | 2168 | |

It took two changes to the engine: memory64 accesses were checked by a runtime call and none
was elided (the wasm64 kernel ran 2 to 4.3 times slower), and a module without a data count
section had every function body decoded when loaded. The bundle is 15.8 MiB against 12.5
(`kernel/README.md` lists its sections); its code images are smaller (40 and 48 MB against 44
and 52).

Licences: this package is MIT; the kernel it carries is GPL-2.0 (Linux and
its patches), with kwemu and the tools MIT.
