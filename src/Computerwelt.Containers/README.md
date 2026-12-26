# Computerwelt.Containers

Docker images run as containers on `Computerwelt.Unkernel`: a Linux kernel compiled to
WebAssembly, in this process, with no daemon, no Docker and no process started on the host.

```csharp
await using Container c = await Container.Create("python:3.14-slim")
    .WithEnvironmentVariable("MODE", "test")
    .WithVolume("/work", new InMemoryFileSystem())
    .StartAsync();

ExecResult r = await c.ExecAsync("python3 -c 'import sys; print(sys.version)'");
```

## What it does

| Step | Where | How |
|---|---|---|
| Pull | host | the OCI distribution API (`RegistryClient`): bearer or basic auth from the registry's challenge, an index resolved to `linux/arm64`, every manifest and blob checked against its digest |
| Cache | host | `ImageStore`: blobs content-addressed under `blobs/sha256/`, tags under `refs/`; `COMPUTERWELT_IMAGE_CACHE`, else `$XDG_CACHE_HOME/computerwelt/images` |
| Flatten | host | `LayerArchive`: the layers applied in order (gzip or zstd; whiteouts and opaque directories as overlayfs has them) into one read-only `IFileSystem`, built once per store |
| Root | guest | the image (and any `WithLayer`) mounted over 9p, read-only, as the lower layers of an overlayfs whose upper is a tmpfs: writes go to the container and vanish with it. Their files show as owned by the container's user (root for most images), since an `IFileSystem` keeps no owners |
| Isolation | guest | `unshare` of pid, mount, uts and ipc namespaces; a fresh `/proc`; `/dev` and a read-only `/sys`; `resolv.conf`, `hosts` and `hostname` written in |
| Run | guest | `nsenter` into the namespaces, `chroot` into the root, the image's `User`, `WorkingDir` and `Env` (each overridable per call) |

The guest is aarch64, so images are pulled for `linux/arm64`. A registry that has none for an
image says so (`ImagePullException`); there is no emulation of other architectures.

## Surface

| Member | |
|---|---|
| `Container.Create(image)` | a `ContainerBuilder` for `alpine`, `ghcr.io/o/r:tag`, `name@sha256:…` |
| `WithPullPolicy` | `IfNotPresent` (default), `Always`, `Never` |
| `WithRegistryCredentials(f)`, `WithRegistryClient(client)` | this pull's own credentials or client instead of the store's (a cached image is then re-resolved at the registry first: see below) |
| `WithCachedImageVerification(bool)` | override that: `false` trusts the cache, `true` verifies even with the store's client |
| `WithEnvironmentVariable`, `WithWorkingDirectory`, `WithUser`, `WithHostname` | override the image's config |
| `WithSecretEnvironmentVariable` | the same for a key: a snapshot names it without its value |
| `WithVolume(path, fs, readOnly)` | any `IFileSystem` at a path in the container; writes reach it |
| `WithLayer(fs)` | an `IFileSystem` stacked read-only over the image (how `Computerwelt.Agents` installs) |
| `WithNetwork(options)` | none by default; with one, only the hosts it allows (`NetworkOptions`), optionally through an HTTP proxy |
| `WithTrustedCertificates(pem)` | added to the image's CA bundle, and `SSL_CERT_FILE` / `NODE_EXTRA_CA_CERTS` / `REQUESTS_CA_BUNDLE` pointed at it |
| `WithMemory`, `WithWritableLayerSize`, `WithLimits` | guest RAM (up to 16 GiB with the bundled wasm64 kernel; mapped, so untouched pages cost nothing), the tmpfs upper, the run's `ExecutionLimits` |
| `WithHugePages(bool)` | Linux only (elsewhere no effect); off by default; on: guest RAM in anonymous memory with transparent huge pages (a cold `csc` 6-7 % faster); off, it stays a file the OS can page out without swap, with copy-on-write restores whose forks share the pages they read |
| `WithLog`, `ConfigureSandbox` | where host diagnostics go (default standard error); anything else for the `LinuxSandboxBuilder` underneath |
| `ExecAsync(script)`, `RunAsync(argv)`, `RunDefaultAsync()` | `/bin/sh -c`, an argv, or the image's `Entrypoint` + `Cmd` |
| `SpawnAsync`, `OpenTerminalAsync` | a streaming process, a pty |
| `CopyToAsync`, `CopyFromAsync`, `WriteFileAsync`, `ReadFileAsync` | files in and out of the container's root, inside which links are followed |
| `CreateSystemMonitor()` | a `SystemMonitor` of the container: its file systems as it sees them (`/`, its volumes), its processes (its pid namespace, its numbering); CPU, memory, disk and network bytes and the emulator are the machine's, which is the container's alone |
| `SignalAllAsync(signal)` | a signal to every process in the container, from inside its pid namespace (`docker stop`) |
| `SnapshotAsync()`, `FromSnapshot(snapshot)`, `ContainerSnapshot.Encode/Decode` | save the container (its machine: the writable layer and running processes) and resume it any number of times, given the same image, layers and volume paths. **An encoded snapshot is a secret**: it holds the machine's memory, and the container's environment variables in the clear, except the values of secret ones (`SecretVariables`), which `FromSnapshot` must be given again. A program that ran with a secret still has it in memory; a key added by the network (`HttpInterceptionOptions`) never enters the machine |

## Registries

`RegistryClient` takes `RegistryOptions`; every setting is off by default, and none falls back to another.

```csharp
var registries = new RegistryClient(new RegistryOptions
{
    Credentials = host => host switch
    {
        "artifactory.example.com" => new RegistryCredentials("ci", password),
        "ghcr.io" => RegistryCredentials.FromBearerToken(token),   // sent as it is, with every request
        _ => null,
    },
    Mirrors = new Dictionary<string, RegistryMirror>
    {
        ["docker.io"] = new("artifactory.example.com", "docker-remote"),  // /v2/docker-remote/library/redis/...
    },
    InsecureRegistries = ["localhost:5000"],                               // plain HTTP, this host and port only
    TrustedCertificateAuthorities = new Dictionary<string, string> { ["registry.internal"] = caPem },
});
using var store = new ImageStore(client: registries);
```

| Option | |
|---|---|
| `Credentials` | asked with the host a request goes to: the registry's name (`docker.io`, `ghcr.io`), or for a mirrored registry the mirror's host, so a mirror's credentials never reach the registry it mirrors. A user name and password answer the registry's challenge (Basic, or its token service); `RegistryCredentials.FromBearerToken` is sent from the first request, and a refusal is an error |
| `Mirrors` | a registry's requests all go to the mirror, under an optional path prefix (Artifactory, Nexus); the registry itself is never contacted, and a mirror that fails is a failed pull |
| `InsecureRegistries` | hosts (with port) asked over HTTP, token services on them included. A host not listed is asked over HTTPS only, whatever happens there |
| `TrustedCertificateAuthorities` | PEM per host name: a certificate that chains to it, for server authentication, and names the host is accepted for that host and no other. Enforced by the handler `RegistryClient.CreateHttpHandler(options)` builds (the client's own when it is given no `HttpClient`) |

`ForgetAuthentication(host)`, `ForgetAuthentication(host, repository)` and `ForgetAuthentication()`
drop the Basic headers and tokens a client cached (a static token is asked for again too: how a
rotated one is picked up). `WithCredentials(f)` makes a client with the same settings and
connections and a token cache of its own.

### One cache, several tenants

The blob cache is shared; a registry's authorization is not. A pull that brings its own
credentials (`ImagePullOptions.Credentials`, `ImagePullOptions.Client`, or the builder's
`WithRegistryCredentials` / `WithRegistryClient`) is served a cached image only after the registry
has resolved the reference again with them: `IfNotPresent` behaves as `Always`. The registry is asked
first with a `HEAD` (no body; Docker Hub does not count it as a pull): when the digest it names is the
one the cache took for that reference, the cached image is served, and otherwise (or when the answer
names no digest) the manifest is fetched and checked; the blobs already cached are not downloaded again.
A registry that refuses the credentials refuses the `HEAD` as it would the manifest. An image Alice's
credentials pulled therefore reaches Bob only if the registry shows Bob the same manifest, and his
pull never carries her tokens (each pull's client caches its own). The cached blobs are content
addressed, and a registry that serves a manifest serves the blobs it lists to the same reader,
so reusing them grants nothing the registry did not. `ImagePullOptions.VerifyCachedImage = false`
opts out; `Never` cannot verify and is refused with per-pull credentials.

A tag's entry under `refs/` is kept by the source a pull asked: the registry's API host, or the mirror
and its path for a mirrored registry (`RegistryOptions.Mirrors`). What a mirror resolved
`docker.io/library/postgres:17` to is the mirror's answer, so a pull of that name from Docker Hub itself
never finds it, even one that trusts the cache.

The other way round, a pull with the store's own client, and `docker` in the shell (`run`, `images`),
are not served what only a pull with credentials of its own fetched: `docker run` pulls such an image
with the store's client, and with `PullPolicy.Never` answers `No such image`. A host whose `docker`
sessions run private images gives the store's `RegistryClient` the credentials (a store per tenant
where they differ). `TryGet` and `List` are the host's own view of the cache, and show everything.

### What a pull and a build may cost

A manifest is at most 4 MiB and 128 layers, and its layers together at most
`ImageStore.RootFileSystemLimits.MaxTotalBytes` (16 GiB), checked before any blob is fetched and again
as they come. Building the image counts every entry and every unpacked byte of all its layers, those
skipped, replaced or removed included, against the same limits. A build that no caller waits for any
more is cancelled.

A cache folder the store creates is its owner's alone (mode 0700); one that exists keeps the mode it has.

## `docker` in the shell

`BashBuilder.WithDocker(host)` adds a `docker` command to a `Bash`. It runs over a `DockerHost`
that the host owns and configures with `DockerOptions`; disposing the host stops its containers:

```csharp
await using var docker = new DockerHost(new DockerOptions
{
    AllowedImages = ["alpine:*", "python:3.*"],    // patterns; empty = none (see below)
    MaxContainers = 2,                             // machines at once; more is exit 125
    MemoryMiB = 1024,                              // per container; -m may lower it
    Network = null,                                // none; NetworkOptions to allow hosts (--network none narrows)
    MaxExitedContainers = 64,                      // records (and logs) kept; the oldest go first
});
var bash = Bash.CreateBuilder().WithDocker(docker).Build();
await bash.ExecAsync("""
    mkdir -p /work && echo 'print(sum(range(10)))' > /work/main.py
    docker run --rm -v /work:/src -w /src python:3.13-alpine python3 main.py > /work/out.txt
    """);
```

A pattern in `AllowedImages` is read as a reference is, `[registry/]repository[:tag][@digest]`, and
`*` stays within its part:

| Pattern | Allows |
|---|---|
| `alpine:*`, `python:3.*` | those tags of the Docker Hub image, however a script spells it (`docker.io/library/alpine:3.22`) |
| `acme/*` | every repository and tag of `acme` on Docker Hub, and of no other registry |
| `ghcr.io/acme/*`, `*.example.com/app:*` | another registry's images: its host has to be in the pattern |
| `alpine` | `alpine:latest` |
| `alpine@sha256:…` | that image. A pattern open to every tag (`alpine:*`) also allows any digest; `alpine:3.*` allows none, since a digest names any image of the repository |
| `*` | any image of any registry |

| Command | |
|---|---|
| `run [-d] [--rm] [-i] [--name] [-e] [--env-file] [-w] [-u] [-v DIR:PATH[:ro]] [-h] [-m] [--network none\|default] [--pull] [--entrypoint] IMAGE [CMD…]` | foreground: the output and exit code are the command's; detached: prints the id |
| `exec [-d] [-i] [-e] [-w] [-u] CONTAINER CMD…` | in a running container |
| `ps [-a] [-q] [-l] [--no-trunc]`, `logs [-n N]`, `wait` | the session's containers; logs kept up to `MaxLogBytes` a stream |
| `stop [-t N]`, `kill [-s SIG]`, `rm [-f]` | signals reach the container's processes (`SignalAllAsync`), not a wrapper |
| `cp CONTAINER:PATH DIR`, `cp PATH CONTAINER:PATH` | between the shell's file system and a running container |
| `pull`, `images [-q]` | the host's store, filtered to the images this host allows |

`container ls/run/…` and `image ls/pull` are accepted as the same commands. Exit codes are
Docker's: 125 for its own failure on `run` and for usage errors, 1 for the other commands'
errors, and the program's own otherwise (126/127 when it cannot run).

What stays the host's:

- **A volume is a directory of the shell's own file system** (`SubtreeFileSystem`). The path is
  resolved from the shell's working directory and created when missing. `..` and every symlink
  resolve inside it, so a container reaches that directory and nothing beside it. Host paths,
  named volumes, `--mount` and file binds are refused.
- **Refused by name**, each because it would widen what a container reaches:
  - the options `--privileged`, `-p`/`--publish`, `--cap-add`, `--device`, `--pid`/`--ipc`/`--userns`
    and the other namespace options, `--add-host`/`--dns`, and `-H`/`--host` (there is no socket);
  - the commands `build`, `push`, `login`, `network`, `volume`, and `rmi`/`tag`/`load`/`save`
    (the image cache is the host's).
- **`ConfigureContainer` has the last word.** It is applied after the script's options, so a user, a
  variable or a working directory it sets wins over `-u`, `-e` and `-w`. A network it gives is not given
  to a container run with `--network none`.
- **Volumes are counted.** A run takes at most 32. The anonymous ones (`-v /path`) of a container share
  the limits of one in-memory file system (100 MB).
- **Limits raise.**
  - A foreground container lives within what is left of the shell's timeout. When that runs
    out, it raises the shell's own timeout, as any command does. Its output counts against the
    shell's output limit.
  - A detached container lives up to `MaxLifetime`; it is then killed, with a note in its logs. Until
    `docker run -d` returns, the shell's timeout bounds it too.
    It is also stopped when the host is disposed.
- **One session per host.** The first shell file system that runs `docker` binds the host, and
  any other session is refused, so tenants never see or stop each other's containers.

An exited container keeps its record and output, not its machine, so `docker start` and
`docker cp` from it are not offered.

## What the sandbox rules become

The container is a guest program like any other: it reaches the kernel's imports and nothing
else. A volume widens that by exactly the `IFileSystem` given; a network by exactly the hosts
allowed. Pulling is host code, before the container exists, and is the only part that talks
to a registry; the guest never sees registry credentials.

## Not here

Building images (`docker build`), a daemon or its socket, port publishing, `docker start` of an
exited container, `logs -f`, `inspect`, cgroup resource
controls beyond the kernel's own memory, and seccomp profiles. One container is one kernel; a
compose file is several `Container`s.
