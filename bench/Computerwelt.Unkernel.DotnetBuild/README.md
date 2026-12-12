# Compiling C# inside the Linux sandbox

`dotnet build` of a console project, run in the .NET SDK image as a container on
`Computerwelt.Unkernel`, measured step by step and against upstream unkernel on Node.
The findings are in `todo.md`, "Compiling C# in a container".

```bash
dotnet build -c Release bench/Computerwelt.Unkernel.DotnetBuild   # after build/build-image.sh
B=bench/Computerwelt.Unkernel.DotnetBuild/bin/Release/net11.0/Computerwelt.Unkernel.DotnetBuild.dll

# 1. Pull mcr.microsoft.com/dotnet/sdk:11.0 (linux/arm64), create /src/hello, restore, build,
#    warm the MSBuild and compiler servers, and save the container: artifacts/dotnet-build.snap
dotnet $B prepare [--memory 8192] [--cpus N] [--no-aslr] [--cmd NAME=SCRIPT]...

# 2. Resume it and time builds: one JSON line per command with the guest's /proc/stat and
#    /proc/vmstat deltas, the 9p requests by type, kwemu's JIT counters, this process's CPU,
#    allocations and GC pauses, and its CPU per thread name (the kernel's threads, the
#    background compilers, the runtime's tiering). A NAME starting raw: runs the script
#    alone, as prepare's steps do. --profile DIR: each command's allocations, by type and
#    call stack (Memory.Introspect), as DIR/rROUND-NAME.txt and .nettrace.
dotnet $B run [--rounds N] [--9p] [--profile DIR] [--wrap] [--cmd NAME=SCRIPT]...  # --wrap: GuestMemoryAccess.Wrapped

# 3. The same steps on a bare LinuxSandbox and on upstream's SDK, over one host directory
#    holding the image's files (steps.json is what both run).
dotnet $B linux /path/to/rootfs --memory 3072 [--kernel k.wasm] [--cpus N]
UNKERNEL_PKG=/path/to/unkernel/package node node/dotnet-build.mjs /path/to/rootfs [--kernel k.wasm]
```

Upstream's package needs Node 24.20 or later. The root directory is the image's layers
unpacked in order (whiteouts applied); keep its links relative, so nothing in it points
outside it on the host.

`prepare --cmd` runs the commands in the machine that took the snapshot too, after it and
(round -1) before it, to set against a resumed machine. `--no-aslr` turns off address
randomization in the guest before anything starts.

Run-to-run noise is large: the same no-op build from the same snapshot took 33 to 41 s.
Compare medians of several processes, not single runs.

To see where the host's time goes, `perf record -g -p PID` with
`DOTNET_PerfMapEnabled=1 DOTNET_EnableWriteXorExecute=0`, attached once `resume` is printed.
Kernel functions appear as `wasm-function[N]`; their names are in the kernel's `name` section
(`artifacts/kernel/vmlinux64.wasm`). Not EventPipe's sample profiler: it suspends the runtime
~100 times a second, and the kernel's compiled code runs long stretches between safe points,
so the guest all but stops (a 36 s build had not finished after 20 minutes); `--profile`
records allocations only, for that reason.
