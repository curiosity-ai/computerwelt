<!-- SPDX-License-Identifier: GPL-2.0-or-later -->
<!-- Copyright (C) 2026 Jeremy Su -->

# Native x86 ISA conformance audit

What checks the native x86 front end (src/x64; .agents/x64.md) against
real x86: x86-64-v3 and i386 user mode, with the features and CPUID bits
it advertises. Execution is always kwemu's; the physical CPU is the
reference, and Intel XED supplies an offline encoding inventory only. These
are differential checks on chosen inputs, not a proof of every input or
state.

References: the [Intel SDM](https://www.intel.com/content/www/us/en/developer/articles/technical/intel-sdm.html)
(and its note on [x87 transcendental accuracy](https://www.intel.com/content/www/us/en/developer/articles/technical/the-difference-between-x87-instructions-and-mathematical-functions.html)),
the [x86-64 psABI feature levels](https://gitlab.com/x86-psABIs/x86-64-ABI/-/blob/master/x86-64-ABI/low-level-sys-info.tex),
[RFC 8032's known answers](https://www.rfc-editor.org/rfc/rfc8032.html#section-7.1),
Intel XED revision `0bcb6237345c5066726dcc08b3d87928df3b5b26`.

The x86 contract is part of `include/kw_emu.h` (ABI 10: `struct
kw_x64_regs`, the x86 state in `struct kw_cpu`, segment caches, the
interrupt shadow and the entropy completion event). The A64 register
layout and its semantics are the same as without the x86 front end. The
x86 objects bundle compiler-rt (128-bit and x87 arithmetic); the import
checks require that kwemu's objects import no functions but the JIT host's.

## Coverage

`test/x64-test.mjs` (`zig build test-x64`) runs each guest ELF directly on
the physical CPU and on eight kwemu paths: native decoded, wasm64
interpreted, eager wasm64 JIT, threshold JIT, lowered wasm32 JIT, wasm64
JIT without host SIMD or without a function table, and decoded/reference lockstep. Stdout and exit
status must equal the CPU's, and a JIT run must retire as many
instructions as the interpreter. Agreement between two kwemu paths alone
proves nothing.

| Corpus | Coverage |
| --- | --- |
| `isa-audit.c` | 3,182 named forms and 76,368 operand cases per guest mode |
| `fp-audit.c` | 629 forms and 120,768 operand/state cases per mode: all 32 AVX predicates, four rounding modes, DAZ/FTZ, NaNs, infinities, zeros, denormals, FMA, ROUND, F16C; PCMPxSTRx with all 128 meaningful controls, SSE/VEX, register/memory |
| `integer-audit.c` | 2,359,296 exhaustive byte ALU cases per mode; 442,368 wider ALU and 225,792 shift cases in x64; 294,912 and 150,528 in i386 |
| `x87-audit.c` | aliases, tiny log1p inputs, 1,330 binary80 bounds across 12 precision/rounding settings (15,960 cases per mode), remainder/quotient flags, multi-step large-exponent reductions |
| `x87-fp-audit.c` | all 65,536 control words plus precision, rounding, masks, stack, NaN, denormal, environment, conversion, BCD and range boundaries |
| `xstate-audit.c` | XSAVEC and XRSTOR round trips in loops: all 64 pairs of component masks, areas at every 64-byte offset across a page end; the restored x87, vector and MXCSR state |
| `ed25519test.zig` | three RFC 8032 vectors, strict and cofactored verification, rejection of corrupted input, 32 generated key/message cases, a SHA-512 digest |
| `string-audit.c` | MOVS and STOS in every size, with and without REP, REPNE and a 32-bit address size, both directions, overlaps from 0 to 4099 bytes on either side, page ends, counts from 0 to 700: 41,600 calls in x64, 29,120 in i386 |
| fault, control, descriptor, RNG audits | signal frames and vectors, permissions and page boundaries, precise state, privilege, mode transitions, descriptors and TLS, entropy properties |

Exact finite results and MXCSR are compared. Where the SDM leaves a result
to the implementation (DPPS/DPPD NaN priority) it is normalized;
reciprocal approximations and x87 transcendentals are checked against their
architectural error bounds (the SDM's 1.5 ulp for directed rounding, under
1 ulp for nearest; `test/x64-transcend-vectors.py` makes the 160-digit
bounds in `test/guest/x64/x87-transcend-vectors.h`), not one CPU's bits.

Two encoding inventories (test/x64-tools/README.md):

- `x64-isa-inventory.py` probes 62,914,560 patterns with feature-controlled
  XED decoding and keeps 194,147 representatives; of 3,308 target decoder
  templates 3,222 have one, and the 86 others are listed in its summary.
  UD0 templates are not probed (its `0F FF /r` form is tested apart). It requires no decoder error, length mismatch or
  unclassified illegal candidate; it is not an ISA completeness percentage.
- `x64-vex-encoding-audit.py` runs 99 VEX forms with every vvvv, both L, W
  and B values, register and memory operands, in both modes, on the CPU:
  50,688 combinations, 42,792 of them #UD. The masks are checked in as
  `src/x64/jit/vex_encoding_cases.zig` and drive the reference, decoded and
  JIT unit tests, including no state, memory or retirement change on #UD.

Kernel side: `node test/x64-kernel-audit.mjs` boots kwtest-x86_64,
abitest-x86_64, fault-audit, fault-audit32 (i386), rng-audit, an SMP atomic audit (`x86-atomic.c`)
and mixed arm64/x86-64 exec (`x86-mixed.c`) on UP (memory32 and memory64,
JIT on and off) and SMP (2 and 4 CPUs) kernels, plus each ISA's kwtest SMP
subset 5 times on 2 and 4 CPUs (`KWEMU_KERNEL_REPEATS`), comparing the
fault and RNG audits' output with the CPU's. `test/x64-stack-audit.py`
lowers `vmlinux` without `-O2` (which inlines the stack-switch entry
points) and instruments it so that every ordinary
`__stack_pointer` assignment is checked against the live task's 16 KiB
stack, or inside `kw_x64_run_on()` against its CPU's 64 KiB x86 executor
stack (stack-switch entry points excepted): a test guard, beside the
executor stack's own guard area, not a production one.
`test/x86-userland-root.py` and `test/x86-userland.mjs` boot an amd64 Alpine
root (a public-key OpenSSH login between amd64 client and server, and
Python outputs against the host's) on 1 and 2 CPUs, JIT on and off.

## Reproduction

On a physical x86-64 host (cases the host's CPU cannot run are skipped,
.agents/testing.md):

```sh
zig build test-x64
zig build test-x64 -Dkwemu-atomics=true
zig build test
python3 test/x64-tools/x64-vex-encoding-audit.py --zig "$(command -v zig)" \
  --out vendor/build/x64-audit/vex --runner zig-out/bin/kwemu-x64-isa-audit
kernel/build.sh kernel && kernel/build.sh smp && kernel/build.sh base
zig build install-x64
node test/x64-kernel-audit.mjs                  # logs and summary.json in vendor/build/x64-audit/kernel
python3 test/x64-stack-audit.py --cpus 1        # and --no-jit, and both with --cpus 2
python3 test/x86-userland-root.py /tmp/amd64-root
node test/x86-userland.mjs /tmp/amd64-root vendor/build/x64-audit/userland
```

`x64-kernel-audit.mjs` takes `KW_BUILD`, `KWEMU_GUEST_PREFIX` (default
`zig-out`), `KWEMU_KERNEL_JOBS` (guest CPUs at once, default the host's),
`KWEMU_KERNEL_FILTER`, `KWEMU_KERNEL_REPEATS` and `ZIG` (default `zig` on
PATH). A test program that exits as PID 1 panics the kernel (exit 253):
the audit accepts that only with a zero exit code in the panic message and
the expected output.

## Limits

- Inputs, invalid prefix combinations, feature-mask combinations,
  segmentation and memory-restart states are not exhaustive, and
  non-default descriptor configurations are covered less. One physical
  Intel CPU does not establish identical approximations or undocumented
  behaviour on every Intel or AMD CPU.
- RCPPS, RCPSS, RSQRTPS and RSQRTSS (and their VEX forms) return 1/x and
  1/sqrt(x) computed with IEEE single-precision division and square root,
  not the 12-bit table approximation of Intel or AMD CPUs: within the
  SDM's bound, but a program that hashes their bits (a `-ffast-math`
  checksum) differs from the physical CPU's.
- Kernel runs have shown intermittent SMP wakeup-placement and
  migration-sampling failures whose cause is unresolved (no register, FP,
  TLS, atomic or coherence corruption was seen with them); passing runs do
  not establish that scheduler or placement issues are gone.
- On an AMD host `edgetest`, `control-audit` and `x87-fp-audit` leave out
  the few cases where AMD CPUs differ from Intel's, which kwemu follows
  (a near call with a 66 prefix, m16:64 far pointers, VEX.W1 VPEXTRD in
  32-bit code, x87 pointers without a pending exception), and so does
  `fault-audit` in `x64-kernel-audit.mjs` (#AC for misaligned
  unaligned-form SSE and AVX accesses, SYSEXIT in long mode, UD0 without
  a ModRM byte) and `fault-audit32` (SYSCALL, SYSRET and SYSEXIT).
- PUSHA and POPA fault as the measured AMD CPU does: the slots before the
  faulting one stay pushed or loaded, ESP unchanged. Not checked on Intel's.
- The checks run on an x86 host: x86's TSO on an arm64 host (with the SMP
  kernel) and all unaligned atomic interactions are not established.
- Browsers: only `test/i386/browser.mjs` (Chromium, i386 checks); no
  distro, network or data-disk matrix covers x86 programs.
