# kwemu on the engine alone

kwemu's micro-benchmarks (`test/guest/kbench.c` upstream: `fib`, `sha`, `interp`, `mem`, `fp`)
under kwemu's own wasm64 test harness (`src/emu/harness_wasm.zig`): a few hundred lines of
"kernel" that load a static aarch64 ELF and serve its system calls, with kwemu linked in. No
Linux, no boot, no scheduling: what a guest instruction costs on this engine, interpreted
(kwemu's decoded-op tier) and compiled (its JIT tier, whose modules this host compiles), and the
same module on V8 (`node/run.mjs`) for comparison.

```bash
# The harness and the guest, from the kernel's work tree (build/build-kernel.sh leaves it, patched):
(cd artifacts/unkernel && zig build)
U=artifacts/unkernel/zig-out
B=bench/Computerwelt.Unkernel.KwemuBench/bin/Release/net11.0
dotnet build -c Release bench/Computerwelt.Unkernel.KwemuBench
dotnet $B/Computerwelt.Unkernel.KwemuBench.dll $U/bin/kwemu-harness-jit.wasm $U/guest/a64/kbench.elf \
    --fma --floor --rounds 2 fib 34 sha 60 interp 20 mem 30 fp 60      # --nojit: the interpreter alone
node bench/Computerwelt.Unkernel.KwemuBench/node/run.mjs $U/bin/kwemu-harness-jit.wasm $U/guest/a64/kbench.elf jit fp 60
```

One JSON line per round; each workload prints a checksum, the same on both engines. A run
compiles its blocks synchronously (the harness re-initializes kwemu, which forgets them, at every
run), about 50 ms each with RyuJIT, so short runs measure compiling: use sizes that run a second
or more. `--fma` offers kwemu fused multiply-adds (the kernel's JitHost does when its probe passes),
`--floor` lets each block's code take the memory's size for granted (the kernel's JitCodeCache
does with the kernel's declared minimum). The same workloads run inside the kernel through
`bench/Computerwelt.Unkernel.Benchmarks --workloads kbench.json` (`KWEMU_KBENCH` names the ELF).

`node/run.mjs` finds the JS JIT host (`test/kwemu-jit-host.mjs`) in the work tree the harness was
built in, or where `KWEMU_JIT_HOST` says. `bench/codegen-compare` profiles these runs on both
engines and compares the machine code block by block (`BENCH_WINDOW_LOG=FILE`: both programs
write each run's start and end there).
