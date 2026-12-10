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
| `OpenTerminalAsync(file, args, GuestPtyOptions)` | a program (default a login shell) on a pty of its own: `GuestPty` |
| `AttachTerminalAsync(sessionId)` | take over a detachable terminal |
| `SpawnAsync(file, args, GuestSpawnOptions)` | a program on pipes, streaming: `GuestSubprocess` |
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
a snapshot restore resets a connection that way (a host close hangs the session up),
so until snapshots are ported an attach is a takeover of a live session.
`TtySessionSnapshot` is what a snapshot records of one (`Kwtty.DetachableSessions`).

Keystroke echo (the pty's line discipline) round-trips in about 0.13 ms, a line
through `cat` in 0.2 – 0.4 ms (median, steady state).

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
| `js/core/tty.ts` | `Kwtty` (exec), `GuestPty`, `GuestSubprocess` |
| `js/core/block.ts` | `BlockHost`, `IBlockDevice` |
| V8 (Liftoff, TurboFan) | the WACS interpreter and the Liftoff IL compiler |

kwemu's JIT tier is the host's (`JitHost`, js/core/jit.ts): kwemu hands over a
wasm module per hot aarch64 block, which this engine compiles (on a background
thread; kwemu interprets the block until its code is installed) and installs in
the kernel's function table. `KernelOptions.Jit` turns it off; `Kernel.Jit`
counts what it did.

Not ported (yet): SMP, snapshots, 9p mounts, the network, CONNECT (`connectGuest`),
display, sound and the other devices.

## Speed

Against unkernel's own Node SDK on the same machine
(`bench/Computerwelt.Unkernel.Benchmarks/compare.sh`): guest code runs 1.4 – 3.7× slower
than on V8, with kwemu's JIT and without. The first kernel in a process boots in about
0.75 s with the code image (below) against V8's 0.2 s, and later kernels in about 0.4 s;
starting a process in the guest (exec, fork) is still 7 – 10× V8's. `todo.md` has the
table and where the rest of the gap is.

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
- It is 44 MB of the package (24 MB compressed, with the kernel).

## The kernel in the package

`build/build-kernel.sh` builds `unkernel.wasm` from `.reference/unkernel`
with upstream's own `kernel/build.sh`; the release pipeline runs it and
embeds the result. A local build without that toolchain embeds the pinned
release from npm instead, checked against its SHA-256. `KernelModules.Bundled`
is the embedded kernel; `KernelOptions.Module` (or
`LinuxSandboxBuilder.WithKernel`) takes another.

Licences: this package is MIT; the kernel it carries is GPL-2.0 (Linux and
its patches), with kwemu and the tools MIT.
