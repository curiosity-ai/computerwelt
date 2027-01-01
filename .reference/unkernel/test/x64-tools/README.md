<!-- SPDX-License-Identifier: GPL-2.0-or-later -->
<!-- Copyright (C) 2026 Jeremy Su -->

# x86 measurement and audit tools

Manual tools for the native x86 front end (src/x64; .agents/x64.md). None
runs in `zig build test-x64` or release CI, except the test of the JIT
names preload, which `pnpm test:jit` runs. Run them on a physical x86-64
host; timed runs alone on the machine (a64/performance.md's rules).

## Speed

- `x64-bench.mjs SPEC.json OUT.json`: the CPU harness (`zig build
  install-x64`) on x86 guests, interleaved rounds of several variants
  (`decoded`, `jit`, `eager`, `reference`, with the JIT host's `chain`,
  `v2`, `tail`, `simd`), each output checked against the physical CPU
  (or qemu-aarch64 with `"isa": "a64"`). `x64-bench.example.json` is a
  small specification.
- `x86-kernel-bench.mjs SPEC.json OUT.json`: programs in a booted kernel
  (RAM files only, no data disk), several kernels and engines (the native
  front end, optionally under a prefix command, or the roots of either
  ISA), first and later runs per boot, checked against the host's output.
  `x86-kernel-bench.example.json` is the native specification
  `x86-perf-prepare.sh` copies.
- Inputs for it: `x86-perf-prepare.sh AARCH64_DEBIAN_ROOT [OUT]` (kbench
  and CoreMark builds; an arm64 dash, `kw-arm-sh`, with its libraries and
  lscpu, which the workloads' chroots run), `x86-perf-image.py IMAGE OUT [--arch amd64|arm64]` (an official
  Docker Hub image unpacked by digest, no daemon), then
  `x86-perf-workloads.py OUT PYTHON_ROOT NODE_ROOT KERNEL [AFTER_KERNEL]`
  (Python, Node, gzip, sort and sha256sum workloads on the amd64 roots).
  `isa-perf-workloads.py BASE OUT --python-arm64 ... --node-arm64 ...
  --coremark-source ...` turns that specification into x86-64 against
  aarch64 builds of the same programs.
- `perf-compare.py REPORT [--json OUT]`: checks that a one-kernel report
  of `x86-kernel-bench.mjs` is complete and valid, and prints its medians:
  the native front end's, or x86-64 against aarch64 (by the engines'
  names).
- Diagnostic preloads, never for timed runs: `kwemu-jit-names.mjs`
  (`KWEMU_PROFILE_MODULES=DIR node --import ./test/x64-tools/kwemu-jit-names.mjs
  ...`: names generated wasm modules so that CPU profiles show guest
  blocks) and `kwemu-jit-capture.mjs` (`KWEMU_JIT_CAPTURE_DIR=DIR`: saves a
  module whose synchronous compile fails).

## ISA encoding audit (Intel XED)

XED (Apache-2.0) is used offline only, never linked into kwemu or the
kernel.

- `x64-isa-inventory.py --xed XED_BUILD --out DIR`: builds
  `x64-xed-inventory.c` against a built XED, probes the encoding space
  with the features kwemu advertises, and keeps one representative per
  decoder template (`DIR/encodings.tsv`); `zig build isa-audit --
  DIR/encodings.tsv` (src/x64_isa_audit.zig) runs them through kwemu's
  decoder.
- `x64-vex-encoding-audit.py --zig ZIG --out DIR [--runner
  zig-out/bin/kwemu-x64-isa-audit] [--update-fixture]`: runs
  `x64-vex-encoding-probe.c` on the physical CPU (every vvvv, L, W, B and
  operand form of the VEX encodings it lists, both modes) and compares
  the #UD masks with `src/x64/jit/vex_encoding_cases.zig`, the fixture of
  the JIT unit tests (`--update-fixture` rewrites it).
