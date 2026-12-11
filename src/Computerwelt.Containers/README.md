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
| Root | guest | the image (and any `WithLayer`) mounted over 9p, read-only, as the lower layers of an overlayfs whose upper is a tmpfs: writes go to the container and vanish with it |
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

## What the sandbox rules become

The container is a guest program like any other: it reaches the kernel's imports and nothing
else. A volume widens that by exactly the `IFileSystem` given; a network by exactly the hosts
allowed. Pulling is host code, before the container exists, and is the only part that talks
to a registry; the guest never sees registry credentials.

## Not here

Building images (`docker build`), a daemon or its socket, port publishing, cgroup resource
controls beyond the kernel's own memory, and seccomp profiles. One container is one kernel; a
compose file is several `Container`s.
