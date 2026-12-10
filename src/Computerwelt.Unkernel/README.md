# Computerwelt.Unkernel

A real Linux machine inside the Computerwelt sandbox, in pure managed code.

[unkernel](https://github.com/curiosity-ai/unkernel) is Linux 7.3 compiled to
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
Console.Write(r.Stdout);          // Linux unkernel 7.3.8+ ... aarch64 Linux / 42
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
| `Kernel` | the low level: console, vsock (`Kernel.Vsock`: connect, listen), exit status, stats |

## What the guest can reach

Only what the kernel imports: its own memory (a managed array), the disks it
was given, the console, and vsock to this host, where the only server is the
host's own kwtty client. There is no network device, no host file system and
no host process. Two sandboxes share nothing mutable; compiled code is shared
between kernels of one module, and holds no state of either.

## How it runs

| unkernel (JavaScript) | here |
|---|---|
| `js/core/kernel.ts` | `Kernel` |
| JSPI: a wasm stack per kernel task, suspended on `wasm_switch_to` | a thread per kernel task, exactly one running (`KernelStack`) |
| `js/core/wasi.ts` | `WasiHost` |
| `js/core/vsock.ts` | `VsockDevice`, `VsockHost`, `VsockConnection` |
| `js/core/tty.ts` (pipes) | `Kwtty` |
| `js/core/block.ts` | `BlockHost`, `IBlockDevice` |
| V8 (Liftoff, TurboFan) | the WACS interpreter and the Liftoff IL compiler |

Not ported (yet): kwemu's JIT tier (`kw_host_jit_*`: the kernel then
interprets aarch64), SMP, snapshots, 9p mounts, the network, pty sessions,
display, sound and the other devices.

## Speed

Against unkernel's own Node SDK on the same machine
(`bench/Computerwelt.Unkernel.Benchmarks/compare.sh`): guest code runs 2.3 – 3.6× slower
than on V8 without kwemu's JIT (this host does not have that JIT yet). The first kernel in
a process boots in about 4.5 s, because it compiles every function it calls; later kernels
share the decoded module and that code and boot in about 0.4 s. `todo.md` has the table and what is left to cache.

## The kernel in the package

`build/build-kernel.sh` builds `unkernel.wasm` from `.reference/unkernel`
with upstream's own `kernel/build.sh`; the release pipeline runs it and
embeds the result. A local build without that toolchain embeds the pinned
release from npm instead, checked against its SHA-256. `KernelModules.Bundled`
is the embedded kernel; `KernelOptions.Module` (or
`LinuxSandboxBuilder.WithKernel`) takes another.

Licences: this package is MIT; the kernel it carries is GPL-2.0 (Linux and
its patches), with kwemu and the tools MIT.
