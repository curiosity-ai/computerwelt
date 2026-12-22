# Computerwelt — a sandboxed shell and Python runtime for .NET

## What this repository is

A ground-up **C# / .NET 10 port of two Rust projects**, delivered as one library:

| Upstream | Vendored at | What it gives us |
|---|---|---|
| [Bashkit](https://github.com/everruns/bashkit) | `.reference/bashkit/` | in-process sandboxed **bash** with a virtual filesystem |
| [Monty](https://github.com/pydantic/monty) (Pydantic) | `.reference/monty/` | a minimal, secure **Python** interpreter for running LLM-written code |

They fit together the way they do upstream: Bashkit already exposes Monty as its
`python` builtin, so porting both means `python script.py` works inside the same sandbox,
against the same virtual filesystem, under the same resource limits — with no CPython, no
container and no process.

Both vendored trees are read-only and have their CI/CD workflows, their build and
release automation and their generated blobs stripped — a `justfile`, a `Makefile` or a
cargo-deny config specifies how to build a Rust crate this repository does not build, and
the only pipeline here is the one under `.devops/`.
They are the *specification*: when behaviour is ambiguous, the Rust source is the answer.

Both upstreams are MIT licensed, as is this repository. `LICENSE` / `NOTICE` files are
preserved under each vendored tree for attribution.

## Non-negotiable properties (these define "correct")

Bashkit's value is its security posture. The port must preserve all of it:

1. **No process spawning.** Never `Process.Start`, never `fork`/`exec`. Every command is a
   managed implementation. A "builtin" that shells out is a bug, not a shortcut.
   The one exception is the optional `Computerwelt.Playwright` package, and it is an
   exception to *where* the rule applies rather than to the rule: the **host** launches a
   browser, in host code, before any script runs, and `p.chromium.launch()` inside the
   sandbox hands back a handle to it. A script still cannot start a process, and a launch
   option a script passes is refused by name rather than honoured. Nothing outside that
   package may start anything.
2. **No ambient filesystem access.** All file I/O goes through `IFileSystem`. Never call
   `System.IO.File` / `Directory` outside the `RealFileSystem` backend. A failure crossing
   into Python is translated at the boundary: a `ShellException` reaching a sandboxed
   program is a host exception leaving the sandbox, not an error the program can catch.
3. **No ambient network access.** HTTP is denied unless an allowlist is configured. A
   browser widens that surface rather than changing the rule, because a page fetches on its
   own behalf: `PlaywrightOptions.AllowedHosts` is empty by default and enforced as a
   request filter on every browser context, not only on the navigation a script typed.
4. **Deterministic resource limits.** Command count, loop iterations, function depth,
   output size, filesystem size, directory depth, parser fuel, wall-clock timeout. Limits
   are enforced, not advisory — and never silently: a cap that is reached raises, because
   a traversal that quietly stopped part-way reports a subset as though it were the whole.
   Depth is capped where paths are *created* (`FsLimits.MaxDepth`) as well as where they
   are *walked* (`ExecutionLimits.MaxDirectoryDepth`); the first is the containment, the
   second is the backstop for a host-supplied filesystem this sandbox did not build.
   Depth is counted where an entry lands, not as its path is spelled, and directories and
   links count against the limits as files do (`FsLimits.MaxDirectories`, `MaxFiles`).
   Memory is a limit too (`ExecutionLimits.MaxMemory`, on both halves): an estimate, so the
   process can peak above it, but one that ends the run.
5. **Multi-tenant isolation.** Two `Bash` instances share no mutable state.
6. **POSIX path semantics everywhere.** Virtual paths are POSIX even when the host is
   Windows. This is why `VPath` exists and why `System.IO.Path` must not be used for
   virtual paths — `Path.Combine("/a", "C:\\b")` and friends are host-dependent and would
   punch a hole straight through the sandbox.

## Architecture

Mirrors upstream module-for-module so the trees can be diffed by eye. The two halves ship
as `Computerwelt.Emulation.Bash` and `Computerwelt.Emulation.Python`; each project's root
namespace is its assembly name, so a file's namespace names the package it lands in.

### Shell — `src/Computerwelt.Emulation.Bash/`

| Upstream (`crates/bashkit/src/`) | Port (`src/Computerwelt.Emulation.Bash/`) | Purpose |
|---|---|---|
| `parser/`                        | `Parsing/`                | Lexer, AST, recursive-descent parser, parse budget |
| `interpreter/`                   | `Interpreter/`            | Evaluation, expansion, arithmetic, globbing, redirection, shell state |
| `fs/`                            | `FileSystems/`            | `IFileSystem` + InMemory / ReadOnly / Real backends (upstream's Overlay and Mountable are not ported) |
| `builtins/`                      | `Builtins/`               | ~160 command implementations |
| `limits.rs`                      | `Limits/`                 | Execution + session + memory budgets |
| `analysis.rs` | — | not ported yet: static script analysis for permission prompts |
| `snapshot/` | — | not ported yet: serialize/restore shell + VFS state |
| `network/` | — | not ported yet: the shell has no HTTP command and no network code |
| `tool.rs`, `tool_def.rs` | — | not ported yet: the `BashTool` LLM tool contract |
| `builtins/extension.rs`, `command_resolver` | `Extensibility/` | Host commands: `IShellExtension`, `ICommandResolver`, `DelegateBuiltin`, `CommandTable` |
| `lib.rs`                         | `Bash.cs`, `BashBuilder.cs` | Public facade |

### Browser — `src/Computerwelt.Playwright/` (optional package)

No upstream to mirror: this maps [playwright-python](https://github.com/microsoft/playwright-python)'s
`sync_api` — the specification, in the same sense the Rust trees are — onto Microsoft's .NET
`Microsoft.Playwright` driver.

| Part | Purpose |
|---|---|
| `PlaywrightOptions`, `NavigationPolicy` | what the host decides: browsers, caps, timeouts, the hosts a page may reach |
| `PlaywrightSession` | the host-owned browser backend; the only thing here that starts a process |
| `PlaywrightBrowsers` | `playwright install`, wrapped as a method so a host need not shell out |
| `PlaywrightLibrary`, `PlaywrightExtensions` | the `playwright` / `playwright.sync_api` modules, and `WithPlaywright` at each configuration point |
| `Interop/` | the async→sync bridge, the keyword-argument reader, value conversion, error translation |
| `Api/` | one wrapper per Python class, answering attributes by name |

Two rules shape the whole package. Every path a script names is a **virtual** path — bytes
make the round trip through this process rather than the driver being handed a host path —
and every driver call is **translated**, so no .NET exception reaches a program.
`src/Computerwelt.Playwright/README.md` is the full mapping and the list of what is
deliberately absent.

### Linux — `src/Computerwelt.Unkernel/` (optional package, .NET 11)

Upstream is [unkernel](https://github.com/curiosity-ai/unkernel) (vendored at
`.reference/unkernel/`): Linux compiled to one WebAssembly module, aarch64 user space run by
kwemu inside it. Its `js/core/` is the specification for the host, as the Rust trees are
for the other halves; `src/Computerwelt.WebAssembly/` is the engine (WACS and V8Sharp's
Liftoff IL compiler, vendored from the V8Sharp port).

| Upstream (`js/core/`) | Port | Purpose |
|---|---|---|
| `kernel.ts` | `Kernel.cs` | instantiate, imports, task switching (a thread per kernel stack where JS uses JSPI), exit |
| `cpu.ts`, `kpatch.ts`, `kremap.ts` | `Kernel.Smp.cs`, `KernelWaits.cs`, `KernelPatch.cs` | SMP: the SMP kernel from the bundle's patch, an instance and runtime per CPU on one shared memory, IPIs and idle waits |
| a `WebAssembly.Memory` | `MappedMemory.cs` (engine), `GuestMemory.cs` | guest memory in a mapped region: never moves, shared by the CPUs, past 2 GiB and (the bundled wasm64 kernel) past 4, copy-on-write forks |
| `wasi.ts` | `WasiHost.cs` | the WASI subset the kernel imports: clock, poll, console, the initramfs |
| `block.ts` | `Block.cs` | kwblk disks |
| `vsock.ts` | `Vsock.cs` | kwvsock: connections, credit flow control |
| `tty.ts` | `Tty.cs`, `TtySessions.cs` | kwtty: run a program and collect its output; pty sessions, attach, streaming subprocesses |
| `net.ts`, `net-policy.ts`, `net-fetch.ts`, `js/node/net.ts` | `Network/` | kwnet and the user-mode TCP/IP stack; the direct backend over host sockets, always behind the allowlist / policy (`NetworkOptions`) |
| — | `Network/Http/` | HTTP interception (`HttpInterceptionOptions`): a TLS-terminating proxy stage behind the policy, per-host header rules and secrets the guest never sees, a per-sandbox CA installed in the guest (adapted from gvx's HttpProxy); an opt-in explicit proxy on 10.0.2.3:3128 (absolute form, `CONNECT`), and opt-in HTTP/2 to the guest (`Http2Session`, `Hpack`) |
| `display.ts`, `input.ts` | `Devices/` | kwfb and kwinput, off by default: `/dev/fb0` read by the host (`Display`: frames, RGBA, PPM), keyboard, mouse and tablet fed by it (`InputDevices`, `LinuxKeys`); through snapshots |
| `jit.ts` | `JitHost.cs` | kwemu's JIT tier: a wasm module per hot aarch64 block, compiled and installed in the kernel's table |
| `9p.ts`, `mounts.ts` | `NineP/`, `Mounts.cs`, `Kernel.Mounts.cs`, `MountSnapshots.cs` | host file systems in the guest: a 9P2000.L server over any `IFileSystem`, `WithMount`/`MountAsync`, through snapshots |
| `commands.ts` | `Commands.cs`, `Kernel.Commands.cs`, `BuiltinCommands.cs` | host commands: guest programs (`/run/kw/bin/NAME`, kwcmd on vsock 1020) answered by host code; the Bash half's `IBuiltin`s run for them against the guest's own file system |
| `wasi-exec.ts` (protocol) | `GuestFileSystem.cs` | what a command sees by default: the guest's own files through a kwwasi file server (vsock 1021) the guest runs as the invoking process, idle servers kept by identity |
| — | `GuestRoot.cs`, `GuestMountView.cs` | opt-in: the guest's root on a host `IFileSystem` (seeded from the initramfs, served over 9p, pivoted into); then what a command sees |
| — | `LinuxSandbox.cs`, `LinuxSandbox.Sessions.cs` | the facade, in `Bash`'s shape: `ExecResult`, `ExecutionLimits`, `IFileSystem` import/export, `WithLinux` |
| `snapshot.ts` | `Snapshot.cs`, `KernelSnapshots.cs`, `LinuxSandbox.Snapshots.cs` | save, restore and fork a machine: the park handshake, upstream's KWSNAP1 encoding, the restore's checks |
| — | `KernelImage.cs` | the kernel's code compiled ahead of time: an assembly the package carries, ReadyToRun |

The sandbox rules hold here by construction: the guest reaches only what the kernel
imports — its memory, the disks it was given, the console and vsock to this host, and a
network only when the host adds one, reaching only the hosts it allows — and the
kernel is a module in this process, not a process. A mount widens that by exactly one
`IFileSystem`: the 9p server answers within it, and `RealFileSystem` is the only route to
host files; a host root (`WithRootFileSystem`) moves the guest's own files into one, so
the guest still reaches nothing more. A host command widens it by exactly the code the
host registered: the guest can run only those names, and a builtin run for it sees only
what the guest process that ran it sees, through a file server the guest runs with that
process's credentials and root, never more.
`build/build-kernel.sh` builds the kernel from `.reference/unkernel` on a developer machine, and the result is
committed as `kernel/unkernel.wasm` (SHA-256 pinned in the csproj; `kernel/README.md` is its provenance):
one file, the wasm64 kernel (memory64, so more than 4 GiB of guest memory) bundled with the base
initramfs, its command line, the data disk template and the patch to the SMP kernel. Upstream's
release bundles the 32-bit lowering of the same kernel instead; it was measured no faster here, and
still runs when given as `KernelOptions.Module`. `build/build-image.sh` then
compiles the functions a training run of it calls into `Computerwelt.Unkernel.Image.dll`
(and the SMP kernel's into `Computerwelt.Unkernel.Image.Smp.dll`)
(`KernelImage`), which the package carries: without it the first kernel in a process spends
seconds compiling. An image is refused by any other build of `Computerwelt.WebAssembly`, so
it is made from the binaries that are packed.

### Containers and agents — `src/Computerwelt.Containers/`, `src/Computerwelt.Agents/` (optional packages, .NET 11)

Two layers on the Linux sandbox, with no upstream: the OCI image and distribution specs are
the specification for the first, and each CLI's own installer script for the second.

| Part | Purpose |
|---|---|
| `Containers/ImageReference`, `RegistryClient` | an image name, and the distribution API: auth from the challenge, `linux/arm64` picked from an index, every blob checked against its digest |
| `Containers/ImageStore`, `LayerArchive`, `TarHeaderStream` | the content-addressed cache; the layers flattened (whiteouts, opaque directories) into one read-only `IFileSystem` |
| `Containers/Container`, `ContainerBuilder` | `docker run`: the image as a 9p lower under an overlayfs, a tmpfs upper, pid/mount/uts/ipc namespaces, `nsenter` + `chroot` per exec; volumes are `IFileSystem`s |
| `Containers/Docker/` | the `docker` command for a `Bash` (`WithDocker`): `DockerHost` holds one session's containers under `DockerOptions` (image allowlist, machines at once, memory, network); a volume is a `SubtreeFileSystem`, a directory of the shell's own files |
| `Agents/AgentPackageCache`, `PackageArchive` | the publishers' files fetched once, verified while written, and the layers built from them |
| `Agents/AgentCli`, `Clis/` | one class per CLI: where its installer gets it, its fluent configuration (variables and files), its prompt command |
| `Agents/AgentEnvironment` | the fluent setup: an image, the CLIs as layers over it, a workspace, a network reaching only their API hosts |

Neither adds authority. A container is a guest program; pulling and downloading happen in
host code before it exists, and every byte that reaches a layer was checked against a hash
its publisher gave. The one install that needs the guest (Mistral Vibe, whose wheels must
match the image's Python) runs pip's resolver in a throwaway container that reaches only PyPI;
the host downloads and unpacks what it chose.

### Python — `src/Computerwelt.Emulation.Python/`

Monty is a compiler plus a bytecode VM, not a tree walker, and the port keeps that shape:
the speed and the snapshot-at-a-call-boundary feature both depend on it.

| Upstream (`crates/monty/src/`) | Port (`src/Computerwelt.Emulation.Python/`) | Purpose |
|---|---|---|
| `parse.rs`, `fstring.rs`, `expressions.rs` | `Parsing/` | Python source → AST |
| `bytecode/` | `Compilation/` | AST → bytecode, scope and name resolution |
| `run.rs`, `function.rs`, `heap/` | `Runtime/` | the VM, frames, the object heap and its GC |
| `types/` | `Types/` | `int`, `str`, `list`, `dict`, `set`, `tuple`, `bytes`, … |
| `builtins/` | `Builtins/` | `len`, `range`, `print`, `sorted`, … |
| `modules/` | `Modules/` | the permitted stdlib subset |
| `crates/monty-types/` | `Interop/` | host-facing object model and external functions |
| — | `Extensibility/` | host libraries: `PythonLibrary`, built per run, written in C# or in Python |
| — | `PythonSession.cs`, `Modules/DisplayModule.cs` | notebook sessions: cells over one namespace, ordered MIME-bundle outputs, cancellation |
| — | `Modules/Numpy/`, `Modules/Pandas/` | managed subsets of numpy and pandas, built on first import; host operators via `IPyOperand` |
| `crates/monty-fs/` | `Computerwelt/ShellFileSystem` | `os`, `os.path` and `open` over this repo's `IFileSystem`, so both sandboxes share one VFS |
| `crates/monty-type-checking/` | — | out of scope: wraps `ty`, an external type checker |

### Naming

Identifiers carry this product's names, not the upstreams': `ShellException`, `PythonRunner`,
`Computerwelt.Emulation.Bash`. Three strings are the exception, because they are behaviour
the acceptance corpora pin rather than branding — `bash --version`'s banner, `sys.platform`
(`monty`) and `sys.version` (`3.14.0 (Monty)`). Prose may still name an upstream when it is
citing it as the specification.

### Rust → C# idiom map

| Rust | C# |
|------|-----|
| `async fn` + tokio | `ValueTask<T>` / `Task<T>`, `CancellationToken` threaded explicitly |
| `Arc<dyn Trait>` | `interface` + DI by constructor; instances must be thread-safe |
| `enum` with payloads | `abstract record` + `sealed record` cases, matched with `switch` patterns |
| `Result<T, E>` | Exceptions for *fatal* errors (`ShellException`); `ExecResult` carries ordinary non-zero exits |
| `Option<T>` | Nullable reference types (`#nullable enable` is on and warnings are errors) |
| `&[u8]` / `Vec<u8>` | `ReadOnlySpan<byte>` / `byte[]`, wrapped by `StreamData` |
| `PathBuf` | `VPath` (POSIX-only readonly struct) |
| `clap` derive | Hand-written `ArgCursor` POSIX/GNU option parser (no external dep) |
| `#[cfg(feature = "x")]` | Optional assemblies / registration-time opt-in, not `#if` |

### Key invariants in the port

- **Bytes, not strings, are the unit of shell data.** `StreamData` holds bytes; UTF-8
  decoding is lossy and happens only at the edges. Do not round-trip binary through
  `string`.
- **Exit code 127** = command not found, **126** = not executable, **2** = parse/usage
  error. These leak into scripts; keep them exact.
- **`ExecResult` is a value**, produced and returned; builtins never write to a global
  stdout.
- Every builtin is **stateless and thread-safe** (`IBuiltin` implementations are shared
  singletons across executions); per-execution data lives in `BuiltinContext`.

## Layout

```
Computerwelt.slnx
Directory.Build.props        shared TFM / analyzers / warnings-as-errors
Directory.Packages.props     central package versions
.devops/build-nuget.yml      the pipeline that builds, packs and publishes (no tests: run them locally)
src/
  Computerwelt.Emulation.Bash/          the shell library
  Computerwelt.Emulation.Python/        the Python library
  Computerwelt.Playwright/              optional: playwright's python sync_api over the .NET driver
  Computerwelt/                         the two joined: `python` as a shell command over one VFS
  Computerwelt.Cli/                     a REPL / script runner over the whole product
  Computerwelt.Emulation.Python.Cli/    a Python-only runner, for isolating that half
  Computerwelt.WebAssembly/             a managed WebAssembly engine (interpreter + IL compiler)
  Computerwelt.Unkernel/                optional: a Linux kernel (unkernel) on that engine
  Computerwelt.Unkernel.Gpu/            optional: host GPU pieces for its guest GL/Vulkan links (Silk.NET; native libraries the host installs)
  Computerwelt.Containers/              optional: Docker images run as containers on it
  Computerwelt.Agents/                  optional: coding-agent CLIs installed in a container, fluently
tests/
  Computerwelt.Emulation.Bash.Tests/        shell unit tests
  Computerwelt.Emulation.Bash.SpecTests/    shell conformance over `tests/spec/**/*.test.sh`
  Computerwelt.Emulation.Python.Tests/      python unit tests
  Computerwelt.Emulation.Python.SpecTests/  python conformance over `tests/monty-spec/*.py`
  Computerwelt.Tests/                       integration: both interpreters over one filesystem
  Computerwelt.AgentTests/                  the operations a caller performs, end to end
  Computerwelt.Playwright.Tests/            the navigation policy, and browser scenarios written as Python
  Computerwelt.Unkernel.Tests/              wire formats, and scenarios on a booted kernel
  Computerwelt.Containers.Tests/            references, layers; containers from a registry (opt-in)
  Computerwelt.Agents.Tests/                configuration, the cache; each CLI installed and run (opt-in)
  spec/                                     shell acceptance corpus (from bashkit)
  monty-spec/                               python acceptance corpus (from monty)
  monty-extensions/                         fixtures for what this port adds beyond monty
bench/
  Computerwelt.Benchmarks/                  upstream's benchmark corpus, and micro-benchmarks
  Computerwelt.Unkernel.Benchmarks/         the Linux sandbox against unkernel's own Node SDK
  Computerwelt.Unkernel.DotnetBuild/        `dotnet build` in the SDK image as a container, snapshotted; against Node
  Computerwelt.Unkernel.KwemuBench/         kwemu's micro-benchmarks under its own wasm harness, on the engine alone; against Node
  codegen-compare/                          perf profiles of one kbench run on both engines: our machine code against V8's, block by block
samples/
  Computerwelt.Sample.Extensibility/        a runnable tour of every extension point
.reference/bashkit/          vendored bashkit source (read-only)
.reference/monty/            vendored monty source (read-only)
.reference/unkernel/         vendored unkernel source: the kernel build and the JS host (read-only)
kernel/unkernel.wasm         the kernel the package embeds, built by build/build-kernel.sh and committed
build/build-kernel.sh        builds unkernel.wasm from it (needs clang 22, Zig 0.16, Node; about 45 min)
build/build-image.sh         compiles the kernel's code ahead of time (Computerwelt.Unkernel.ImageBuilder, crossgen2)
```

## The spec suites are the acceptance criteria

Both upstreams ship golden corpora that transfer to the port unchanged, and each is the
definition of "correct" for its half.

### Shell — `tests/spec/`

Bashkit ships **2,521 runnable cases** in a language-agnostic format:

```
### test_name
# optional description
<script lines>
### expect
<expected stdout>
### end
```

Directives: `### exit_code: N`, `### skip: reason`, `### bash_diff: reason`,
`### paused_time`.

`Computerwelt.Emulation.Bash.SpecTests` parses these and runs them. Because the port is incomplete, the runner
is **ratchet-based**: `tests/spec/baseline.json` records the pass count per file. A run
fails if any file regresses below its baseline. Raise the baseline when you make things
pass — never lower it to make a build green.

### Python — `tests/monty-spec/`

Monty ships **568 `.py` fixtures**, copied verbatim. They need no harness format at all:
each is ordinary Python whose body is `assert` statements, so a case passes when the file
runs to completion without raising.

```python
# === Simple interpolation ===
x = 'world'
assert f'hello {x}' == 'hello world'
```

Some fixtures instead pin an expected traceback in a trailing docstring
(`TRACEBACK:` …) or an expected exception on a comment (`# Raise=TypeError(...)`), which
makes them error-message conformance tests. `# xfail=monty` marks a case upstream itself
does not pass.

`Computerwelt.Emulation.Python.SpecTests` will run these under the same ratchet discipline.

### Python extensions — `tests/monty-extensions/`

Same fixture format, opposite purpose: every file here exercises something upstream Monty
does **not** have, so running one against upstream fails — usually at the import. Keeping
them in their own folder is what lets a reader tell a port decision from a specification,
and `COMPUTERWELT_SKIP_EXTENSIONS=1` switches the folder off so you can check the port
still stands on upstream's corpus alone. The suite is absolute, not ratcheted.

Nothing here may contradict `tests/monty-spec/`. Where the two would disagree, upstream
wins and the behaviour is recorded as a limitation in `todo.md` instead.

```bash
dotnet test                                   # everything
dotnet test tests/Computerwelt.Emulation.Bash.SpecTests           # shell conformance only
dotnet test tests/Computerwelt.Emulation.Python.SpecTests             # python conformance only
```

### Joined — `tests/Computerwelt.AgentTests/`

A third suite, and the one that catches what the other two structurally cannot. Both
corpora test features; this tests *operations* — the shapes a caller actually types, taken
from real sessions rather than invented: read a file, search a tree, patch a source file
with a heredoc Python program, check the result, keep going. Composing correct builtins is
where the interesting failures live, and every defect it has found so far was in code both
corpora already covered.

It also carries upstream's `python` command corpus (`spec/python.test.sh`), which the
shell suite cannot run — that command exists only once both halves are joined. Unlike the
two ratcheted suites it is absolute: every case must pass.

When adding to it, keep the discipline: an operation goes in because someone performed it,
not because it would round out a matrix.

## Measuring it

`bench/Computerwelt.Benchmarks/` carries bashkit's own benchmark corpus —
`crates/bashkit-bench/src/cases.rs`, all 96 cases, case for case — plus micro-benchmarks
for session construction, parsing, the filesystem and the Python half. Two ways in:

```bash
dotnet run -c Release --project bench/Computerwelt.Benchmarks -- --report   # stopwatch, seconds
dotnet run -c Release --project bench/Computerwelt.Benchmarks -- --filter '*Session*'  # BenchmarkDotNet
```

`--report` is for the edit loop: µs/op and bytes/op per case, and it checks each case
against the output upstream recorded, because a case that stopped producing the right
answer is not a faster case. BenchmarkDotNet is for before you believe a number. Nothing
here is a ratchet — these are measurements, not acceptance criteria, and `todo.md` records
what the last round of them changed and what they still point at.

## Building and publishing

```bash
dotnet build
dotnet test
```

Both work with no arguments from the repository root, and keeping it that way is the point:
`Computerwelt.slnx` is the only solution, every project in it builds from a clean clone, and
the suites are xunit on the standard test SDK, so nothing needs a runner selection or a
`global.json`. The whole suite is a couple of minutes, most of it in the two conformance
corpora. The scenarios that need the internet — pulling images, installing each agent CLI —
run only when asked: `COMPUTERWELT_CONTAINER_TESTS=1`, `COMPUTERWELT_AGENT_TESTS=1`
(`COMPUTERWELT_TEST_CA` names a PEM an intercepting proxy needs trusted). The solution needs the .NET 11 SDK, because `Computerwelt.WebAssembly`,
`Computerwelt.Unkernel`, `Computerwelt.Containers` and `Computerwelt.Agents` target net11.0 (every other project stays on net10.0). Building
`Computerwelt.Unkernel` embeds the kernel: `artifacts/kernel/unkernel.wasm` when
`build/build-kernel.sh` made one, otherwise the committed `kernel/unkernel.wasm`, checked
against its pinned SHA-256. It also copies and packs
`artifacts/image/Computerwelt.Unkernel.Image.dll` when `build/build-image.sh` made one.

`.devops/build-nuget.yml` is an Azure DevOps pipeline on a push to `main`, and it is what
publishes the libraries, and it is the only build definition: the kernel is committed, not
built there. It restores, builds, packs and pushes the three library
packages (`Computerwelt`, `Computerwelt.Emulation.Bash`, `Computerwelt.Emulation.Python`)
plus the optional `Computerwelt.Playwright`, `Computerwelt.WebAssembly`, `Computerwelt.Unkernel`
(the kernel and its code image inside), `Computerwelt.Unkernel.Gpu`, `Computerwelt.Containers` and `Computerwelt.Agents`; the two CLIs, the image builder and the ten test
projects opt out with `IsPackable`.

The version is CalVer computed in the pipeline — `yy.M.<build id mod 65536>`, the scheme the
other packages from this organisation use — so no release version is committed anywhere and
a local build simply gets the SDK's default; the pipeline's `/p:Version` overrides it. The
push goes through the `nuget-curiosity-org` service connection, so no API key lives in this
repository.

The pipelines run no tests. The suites are run locally, `dotnet test` from the root, before a
change reaches `main`, and that is where both ratchets carry their weight:
`tests/spec/baseline.json` fails the run if any spec file regresses, and
`Computerwelt.AgentTests` is absolute. Run them before merging: a push to `main` publishes,
and a package pushed to NuGet cannot be un-published.

## Extending the sandbox

A host adds vocabulary; it never adds authority. Everything registered runs under the same
limits, against the same virtual filesystem, with no route to the host that the sandbox did
not already have.

| Point | Shape | Notes |
|---|---|---|
| `BashBuilder.WithBuiltin` | `IBuiltin`, or a delegate | replaces a default of the same name |
| `BashBuilder.WithExtension` | `IShellExtension` | a set of commands granted as one unit |
| `BashBuilder.WithCommandResolver` | `ICommandResolver` | consulted **last**, so it can never shadow a function, a command or a script; its names are not enumerable |
| `BashBuilder.WithoutBuiltin` | a name | applied after every registration, so it loses to nothing; the name is absent, not refusing |
| `LinuxSandboxBuilder.WithBuiltin` / `WithExtension` / `WithoutBuiltin` / `WithCommand` | `IBuiltin`, a delegate, an `IShellExtension`, or a low-level `HostCommand` | the same commands as a guest program on `PATH`; a builtin sees exactly the guest process's files (served by the guest as that process; or the opt-in host root) and cwd, under the sandbox's limits; the guest can run only registered names |
| `PythonRunner.Libraries` / `PythonOptions.Libraries` | `PythonLibrary` | built **per run**, on first import; written in C# (`FromFactory`, `FromFunctions`) or in Python (`FromSource`) |
| `PythonRunner.HostFunctions` / `PythonOptions.HostFunctions` | `Func<PythonHostContext, PyObject[], PyObject>` | a C# function in the program's globals, handed the run's environment |
| `PythonRunner.ExternalFunctions` | `Func<PyObject[], PyObject>` | the same, for host code that needs no environment |
| `PythonRunner.Modules` | a `PyObject` | one object shared by every run — for a module with no state |
| `BashBuilder.WithPlaywright` / `PythonOptions.WithPlaywright` | a `PlaywrightSession` | the optional browser package: registers `playwright` and `playwright.sync_api` over a host-launched browser |
| `BashBuilder.WithDocker` | a `DockerHost` | the optional containers package: `docker run/exec/ps/…` over containers on the Linux sandbox; images by allowlist, volumes only from the shell's own files, a cap on machines, foreground runs inside the shell's timeout; one host per session, disposed by the host |
| `VirtualMachine.WhenRunCompleted` | an `Action` | work for the end of the run, however it ends — for a library holding something that has to be handed back |

Host code written in C# is handed the environment rather than reaching for one:
`BuiltinContext` on the shell side, `PythonHostContext` on the Python side. Both carry the
virtual filesystem, the working directory, the environment and the run's limits and clock,
and both read them live — a `cd` the script performed is where host code finds itself. The
Python context translates the absence of storage into a Python `OSError`
(`RequireFileSystem`), because a host exception reaching a sandboxed program is the sandbox
leaking, not an error the program can handle.

There is deliberately no way to *compile* C# from inside a script. Host code is registered
by the host, in the host's own assembly, before the session is built — which is what keeps
the reachable surface a list somebody wrote.

Two invariants show up here, and both are load-bearing:

- A builtin instance is shared by every execution of every session it was registered with,
  so it must be stateless and thread-safe. Per-invocation data arrives in `BuiltinContext`.
- A library is a recipe, not a module. `PythonRunner.Modules` hands one object to every run,
  which is fine for a constant table and wrong for anything a program can mutate: that would
  be one tenant's state becoming another's. `Libraries` builds a fresh module per run, and a
  library written in Python has module-level state by construction — which is why it is the
  route those get added by.
- A library holding something that must be handed back registers it with
  `VirtualMachine.WhenRunCompleted`, not with the program's good manners. The callback runs
  however the run ended — cleanly, on an uncaught exception, or on a limit reached with no
  program left to run anything — so a resource is not leaked by a script that forgot.

## Working rules

- **Read the Rust before writing the C#.** Upstream files carry the edge cases in
  comments and inline `#[cfg(test)]` blocks; those tests are free specification.
  `.reference/monty/limitations/` additionally documents, per feature, exactly which
  Python semantics Monty does and does not implement — port the documented subset, not
  CPython.
- **Port behaviour, not structure-for-its-own-sake.** Idiomatic C# is preferred where it
  does not change observable behaviour. Where it would, match Rust exactly.
- **Every builtin lands with spec coverage.** If upstream has no spec case for a
  behaviour, add a unit test in `Computerwelt.Emulation.Bash.Tests` or `Computerwelt.Emulation.Python.Tests`.
- **Never weaken a limit or a check to make a test pass.**
- Keep `todo.md` current — it is the port's progress ledger.
