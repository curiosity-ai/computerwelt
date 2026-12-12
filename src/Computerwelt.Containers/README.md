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
| `WithEnvironmentVariable`, `WithWorkingDirectory`, `WithUser`, `WithHostname` | override the image's config |
| `WithVolume(path, fs, readOnly)` | any `IFileSystem` at a path in the container; writes reach it |
| `WithLayer(fs)` | an `IFileSystem` stacked read-only over the image (how `Computerwelt.Agents` installs) |
| `WithNetwork(options)` | none by default; with one, only the hosts it allows (`NetworkOptions`), optionally through an HTTP proxy |
| `WithTrustedCertificates(pem)` | added to the image's CA bundle, and `SSL_CERT_FILE` / `NODE_EXTRA_CA_CERTS` / `REQUESTS_CA_BUNDLE` pointed at it |
| `WithMemory`, `WithWritableLayerSize`, `WithLimits` | guest RAM (up to 16 GiB with the bundled wasm64 kernel; mapped, so untouched pages cost nothing), the tmpfs upper, the run's `ExecutionLimits` |
| `WithLog`, `ConfigureSandbox` | where host diagnostics go (default standard error); anything else for the `LinuxSandboxBuilder` underneath |
| `ExecAsync(script)`, `RunAsync(argv)`, `RunDefaultAsync()` | `/bin/sh -c`, an argv, or the image's `Entrypoint` + `Cmd` |
| `SpawnAsync`, `OpenTerminalAsync` | a streaming process, a pty |
| `CopyToAsync`, `CopyFromAsync`, `WriteFileAsync`, `ReadFileAsync` | files in and out of the container's root |
| `SignalAllAsync(signal)` | a signal to every process in the container, from inside its pid namespace (`docker stop`) |
| `SnapshotAsync()`, `FromSnapshot(snapshot)`, `ContainerSnapshot.Encode/Decode` | save the container (its machine: the writable layer and running processes) and resume it any number of times, given the same image, layers and volume paths |

## `docker` in the shell

`BashBuilder.WithDocker(host)` adds a `docker` command to a `Bash`. It runs over a `DockerHost`
that the host owns and configures with `DockerOptions`; disposing the host stops its containers:

```csharp
await using var docker = new DockerHost(new DockerOptions
{
    AllowedImages = ["alpine:*", "python:3.*"],    // glob on the name as typed, short or canonical; empty = none
    MaxContainers = 2,                             // machines at once; more is exit 125
    MemoryMiB = 1024,                              // per container; -m may lower it
    Network = null,                                // none; NetworkOptions to allow hosts (--network none narrows)
});
var bash = Bash.CreateBuilder().WithDocker(docker).Build();
await bash.ExecAsync("""
    mkdir -p /work && echo 'print(sum(range(10)))' > /work/main.py
    docker run --rm -v /work:/src -w /src python:3.13-alpine python3 main.py > /work/out.txt
    """);
```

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
- **Limits raise.**
  - A foreground container lives within what is left of the shell's timeout. When that runs
    out, it raises the shell's own timeout, as any command does. Its output counts against the
    shell's output limit.
  - A detached container lives up to `MaxLifetime`; it is then killed, with a note in its logs.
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
