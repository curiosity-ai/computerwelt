<!-- SPDX-License-Identifier: GPL-2.0-or-later -->
<!-- Copyright (C) 2026 Jeremy Su -->

# Native IA32 userspace

Checks of i386 (IA32) programs that the kernel runs as tasks of their own
(`CONFIG_WASM_X86` with `CONFIG_COMPAT`; .agents/x64.md), from the base
shell.

## What it checks

- `abi.c` (static musl, dynamic musl, dynamic glibc): pointer and long
  width, the IA32 getpid syscall number, uname and auxv, three concurrent
  TLS threads, old and RT signal returns, an alternate stack, FP control
  restoration, stat and file operations, the address ceiling
  (`0xffffe000`), the 68-byte ptrace register set, seccomp's entry-ABI
  selection, and fork/exec returning 37.
- `inspect.c` (linked into the same programs): the ELF32 vDSO, AT_SYSINFO,
  every exported clock/getcpu helper, both vDSO signal restorers with XMM
  restoration, legacy GET/SETREGS, FPREGS and FPXREGS, writable FP, XSAVE
  and TLS regsets, invalid MXCSR and XSAVE headers, and the x87/XMM/YMM
  values after the traced child resumes and exits 37.
- `mixed.c`: one PID execs all three architectures (aarch64, x86-64,
  i386) three times, checking each platform and COW isolation; the runner
  starts three such rings at once and checks every transition and status,
  and that Alpine's i386 BusyBox hashes a file as the host does.
- `matrix.mjs` runs that (`run.mjs`) and kwtest, abitest, kwtest-x86_64
  and abitest-x86_64 (which execs `abitest32`, guest/src/test/abitest32.c)
  from base-test.cpio on the UP and SMP kernels, 1 and 2 CPUs, JIT on and
  off; logs, arguments, statuses and kernel hashes go to
  `vendor/build/i386/matrix/` (`matrix-memory64/` with
  `I386_KERNEL_WIDTH=64`, the memory64 kernels).

## Run

After `kernel/build.sh kernel`, `kernel/build.sh smp` and
`kernel/build.sh base`, with Zig on PATH (or `ZIG`):

```sh
test/i386/prepare.sh             # the programs, and pinned i386 libc and BusyBox packages
node test/i386/matrix.mjs        # PASS/FAIL per case; exit 1 on a failure
I386_KERNEL_WIDTH=64 node test/i386/matrix.mjs
```

`node test/i386/run.mjs [CLI options]` boots one kernel with the checks
alone (`--pack-only` only writes `vendor/build/i386/test.cpio`).

In the page (Chromium, the dev server on port 8097, the base shell on one
CPU in a worker; it checks that the page served the given bundle):

```sh
node test/i386/run.mjs --pack-only
node kernel/tools/bundle.mjs vendor/build/kernel/vmlinux32.wasm \
  vendor/build/i386/test.cpio --no-gzip -o vendor/build/i386/browser.wasm
node test/i386/browser.mjs
```

`node test/i386/benchmark.mjs BEFORE.wasm AFTER.wasm [OUT]` times
`bench.c` (startup, an integer recurrence, dependent memory accesses,
getpid, fork/exec), dynamic libc startup and BusyBox's sha256sum of 4 MiB
on two kernels, alternating fresh boots (`I386_BENCH_ROUNDS`, default 3), one CPU, 2048 MiB.

## Limits

IA32 only: not the x32 ABI. The vDSO's syscall entry is int 0x80.
`modify_ldt` and `openat2` return ENOSYS. Not covered: TSO on an arm64
host, Wine, games.
