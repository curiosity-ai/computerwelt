# This engine's machine code against V8's, block by block

`codegen_compare.py` profiles one kbench workload twice, on this engine and on V8 (Node), with
`perf`, pairs the code both engines generated for the same WebAssembly, and writes a report: per
paired unit (a kwemu block, or a function of the module both ran) the time each side spent in it,
its instruction counts on the sampled path, a histogram of instruction kinds and how they differ,
and both disassemblies annotated with where the samples landed. Units are ranked by how far
behind ours is.

Two workloads, the ones `bench/Computerwelt.Unkernel.KwemuBench` and
`bench/Computerwelt.Unkernel.Benchmarks --workloads kbench.json` run:

| `--workload` | ours | V8 |
|---|---|---|
| `harness` | `Computerwelt.Unkernel.KwemuBench`: kwemu's wasm harness alone, no kernel | `KwemuBench/node/run.mjs` |
| `kernel` | `Computerwelt.Unkernel.Benchmarks`: kbench inside the bundled kernel, with its code image | `Benchmarks/node/bench.mjs --kernel` on upstream's npm SDK, given **the same kernel file** |

## Running it

```bash
export PATH=/root/.dotnet:$PATH
dotnet build -c Release bench/Computerwelt.Unkernel.KwemuBench
dotnet build -c Release bench/Computerwelt.Unkernel.Benchmarks
build/build-image.sh --no-build        # kernel workload: the image must match this engine build (see below)
cp artifacts/image/*.dll bench/Computerwelt.Unkernel.Benchmarks/bin/Release/net11.0/   # if the bench was built before the image

bench/codegen-compare/codegen_compare.py run --workload harness --bench fp:30 --bench mem:15 --out /tmp/cc
UNKERNEL_PKG=/path/to/unkernel/package \
bench/codegen-compare/codegen_compare.py run --workload kernel --bench fp:60 --bench mem:120 --out /tmp/cc

bench/codegen-compare/codegen_compare.py report /tmp/cc          # again, from the recordings (--top N, --full)
bench/codegen-compare/codegen_compare.py record --side v8 ...    # one side only
```

Needs `perf` (run as root, or with a `perf_event_paranoid` that lets you profile your own
processes), `objdump` (binutils), Python 3, and Node (`--node`, `NODE`; default
`/opt/node24/bin/node` where it exists; `NODE_FLAGS` passes flags). The harness, the guest and
the JS JIT host come from the kernel's work tree (`artifacts/unkernel`: `zig-out/bin/kwemu-harness-jit.wasm`,
`zig-out/guest/a64/kbench.elf`, `test/kwemu-jit-host.mjs`; `--harness`, `--elf`). Each bench
writes `OUT/WORKLOAD-NAME-N/`:

```
report.md                 the summary and the rankings
units/*.md                a page per unit: counts, kinds, both disassemblies
ours/, v8/                perf.data, the jitdump, run.log, meta.json, windows.tsv,
                          modules/ (modules.tsv and each block's .wasm)
```

Keep sizes short (a second or two): the machine is shared, and a sample every 250 µs gives
thousands of samples a second. `--period` changes it.

## How the two sides are paired

Both sides log every module they compile by the SHA-256 of its bytes, opt-in, off by default:

- **ours**: `COMPUTERWELT_WASM_MODULE_LOG=DIR` (`src/Computerwelt.WebAssembly/Compiler/ModuleLog.cs`):
  one line per attached module (hash, size, the store address of each function) in
  `DIR/modules.tsv`, and each module of 64 KiB or less as `DIR/HASH.wasm`. The compiler names its
  methods `wasm-function[N]@ADDR` and an outlined region `wasm-function[N]-region[K]@ADDR`
  (ADDR: the function's store address), so the jitdump's name of every piece of a block's code
  leads to its module's hash. Functions of the code image are
  `Computerwelt.WebAssembly.Image.F<i>::wasm-function[N]` (and `-region[K]`).
- **V8**: `v8-names.mjs`, preloaded with `node --import`, gives each module of 64 KiB or less a
  `name` section naming its functions `kwblk_<hash16>_<index>` before V8 compiles it (a custom
  section: no code changes), so V8's jitdump calls a block's code `JS:kwblk_<hash16>_0-0-turbofan`.
  `CODEGEN_COMPARE_V8_LOG=DIR` logs the modules as ours does. Functions of a large module keep
  their names, `JS:<name>-<index>-<tier>`.

A **block** pairs by hash. Inside the kernel a block's bytes can differ in a few places from run
to run (constants derived from where the guest's pages landed), so a block with no identical
twin pairs with one of the same length differing in a few bytes (at most 16, or 1 %) ("near" in the
report). A **function** of the harness or the kernel pairs by its index, which is why V8 must run
the same kernel file: upstream's npm package bundles an older kernel whose indices differ
(`--kernel`, default the one Computerwelt.Unkernel embeds: `artifacts/kernel/unkernel.wasm` if
there is one, else `kernel/unkernel.wasm`; the report says whether the hashes agree).
Names come from the kernel's name section.

The kwemu capabilities are set so both sides receive the same modules: under the harness
`KwemuBench --fma --floor` (`--floor` changes only our codegen) and `KWEMU_JIT_CHAIN=1` for the JS
host; in the kernel `KW_JIT_WIDE_MUL=0` for ours (Node 24's V8 has no wide arithmetic, so
upstream's host does not offer it). Fused multiply-adds are offered on both where their probes find them.

Samples are attributed to the code that was at their address at their time (both jitdumps carry
load times; addresses are reused once code is freed), and only samples inside the measured run
count: `BENCH_WINDOW_LOG=FILE` makes the four bench programs write each workload's start and end
in CLOCK_MONOTONIC nanoseconds, the clock `perf record -k 1` and both jitdumps use. Staging the
ELF and booting are outside it.

## Reading the report

| column | meaning |
|---|---|
| ours ms, V8 ms | samples in the unit × the period: CPU time, all threads. Both sides ran the same guest work, so they compare directly |
| excess ms | ours − V8: what the ranking sorts by |
| ratio | ours / V8 |
| hot ours/V8 | instructions in the unit's *hot* basic blocks, those with at least one sample: the sampled path's size |
| static ours/V8 | every instruction of every code object of the unit. Ours: the function and its outlined regions (and an image function's Tier1 rejit if one was made); V8: every tier it compiled (Liftoff and TurboFan) |
| kinds | the instruction kinds whose hot count differs most, ours − V8 |

Instruction kinds (objdump's Intel syntax): `load-stack`/`store-stack` are moves to or from
`[rbp±n]`/`[rsp±n]`, spills or locals not kept in a register (`vec-` the same for vector
registers); `load`/`store` other memory; `mov-reg`, `mov-imm` (including `movabs`), `vec-mov`;
`vec<->gpr` moves between a vector and a general register (`movq xmm, r64`, `pextrq`, `pinsrq`...);
`lea`; `alu`, `shift`, `mul/div`, `bitops`, `cmp/test`, `setcc/cmov`; `jcc`, `jmp`,
`jmp-indirect`, `call`, `call-indirect`, `ret`, `push/pop`; `fp-scalar`, `cvt`, `simd`;
`other`. The summary adds the samples that landed on each kind.

A unit's page lists each code object (most samples first) as basic blocks; a block that took no
sample and is longer than six instructions is folded to one line (`--full` lists everything). The
first two columns are the share of the unit's samples on that side and the count.

"Elsewhere" lists where the rest of each process's samples went: the runtime (`libcoreclr`,
`libclrjit` is RyuJIT compiling, `node` is V8's compilers and builtins), the OS, and jitted code
that is not compiled wasm (entry stubs, the engine's own managed code). The thread breakdown in
the summary tells a compile thread from the guest's.

## Caveats

- **Sampled, not counted.** The VM exposes no hardware counters, so this is `cpu-clock`
  sampling: instruction counts on the hot path are static counts over sampled basic blocks, not
  executed instructions, and a short or rarely-taken block may take no sample. Skid puts a sample
  on the instruction after the one that stalled. Use a second or more of guest work, and read
  small differences (a few samples) as noise.
- **The code image must match the engine.** Inside the kernel, ours runs the kernel's functions
  from `Computerwelt.Unkernel.Image.dll` (ReadyToRun), which `KernelImage` accepts only from the
  `Computerwelt.WebAssembly` build it was made against. Any rebuild of the engine after
  `build/build-image.sh` makes it stale, and the kernel's functions are then compiled on the
  kernel's thread: the boot line in `run.log` says `image N functions` when it was used. Image
  code is `[PreJIT]` in the jitdump; the runtime's tiered compilation may later replace a hot one
  with an `[OptimizedTier1]` rejit, and both appear in the unit.
- **perf's symbol quirks.** `perf script`'s own symbols are not used for jitted code: the tool
  reads the jitdumps itself (`DOTNET_PerfMapEnabled=1`, `DOTNET_PerfMapJitDumpPath`; `node
  --perf-prof`), so `perf inject --jit` is not needed. `DOTNET_EnableWriteXorExecute=0` is set:
  with W^X the code runs from `memfd:doublemapper` and the runtime's records do not match. V8
  can emit several code objects per function (Liftoff, then TurboFan); all of them are in the
  unit. Calls through an indirection cell (`call [rip+X]`) or a register (`movabs rdx, X; call
  rdx`) are not resolved; direct calls into other jitted code are annotated with its name.
- **Store addresses are per runtime.** A host that makes a second runtime (the FMA probe) logs
  modules whose addresses repeat the kernel's first ones; the tool only takes an address as a
  block's when the method's function index agrees with the module's.
- **Both sides compile while measured.** Under the harness every block is compiled synchronously
  inside the run (the harness re-initializes kwemu per run), so short runs on our side are
  mostly RyuJIT (`libclrjit`); in the kernel, blocks compile on background threads. Compile time
  is in "elsewhere", never in a unit.
- The tool needs a recent `perf` (the `--ns` field formats of 6.x) and x86-64.
