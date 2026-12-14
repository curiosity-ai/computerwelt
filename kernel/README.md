# The kernel

`unkernel.wasm` is the unkernel Linux kernel `Computerwelt.Unkernel` embeds, built from source by
`build/build-kernel.sh`. SHA-256
`5b95c1cdba6d4f1bed90e3cd2a46d1f15e1fa176bd48685c75527670b5c5668f`, pinned as `UnkernelSha256` in
`src/Computerwelt.Unkernel/Computerwelt.Unkernel.csproj`.

It is a bundle of the wasm64 kernel (`vmlinux`: memory64 and table64), made by upstream's own
`kernel/tools/bundle.mjs` exactly as upstream's `kernel/build.sh base` bundles the 32-bit one:

| section | bytes |
|---|---|
| the kernel (`vmlinux` as linked) | 11,297,737 |
| `unkernel.initrd`: the base initramfs (cpio, not gzipped) | 1,383,256 |
| `unkernel.cmdline`: `console=hvc0 rdinit=/init` | 25 |
| `unkernel.datadisk`: the data disk template (gzipped kwsparse) | 17,542 |
| `unkernel.kernel.smp.kwpatch`: the patch to `vmlinux64-smp.wasm` (kwdiff `--remap`) | 3,879,674 |

16,578,234 bytes in all (section sizes are payloads; the kernel row is the rest of the file). Upstream's release bundles `vmlinux32.wasm` instead, the same kernel
with its memory and table lowered to 32 bits by `wasm-opt` (13,119,138 bytes, the bundle this
file was until it was measured: the wasm64 kernel runs as fast here and takes more than 4 GiB
of guest memory; `src/Computerwelt.Unkernel/README.md`, "The kernel in the package"). A 32-bit
kernel still runs when given as `KernelOptions.Module`; `build/build-kernel.sh` leaves upstream's
bundle in `artifacts/kernel/unkernel32.wasm`.

Sources:
- unkernel (curiosity-ai/unkernel) at 60e46a0ea1a9971d8fed50cc9666614ad649a1ab, the vendored tree `.reference/unkernel` (kernel patches under `kernel/patches/linux`), with this repository's seven patches applied by `build/build-kernel.sh` (`build/kernel-patches/`):
  - `kwemu-keep-jit-across-restore.patch`: caps bit 2048; a restored kwemu keeps its compiled and decoded blocks when the host has put back the snapshot's modules.
  - `kwemu-larger-op-arena.patch`: the op arena 2.3 M ops (512 K tenured) and the CPU block 40 MiB, so the guest re-decodes far less of a large program (`todo.md`, "Compiling C# in a container"); its tier test of arena resets fills the larger arena.
  - `kwemu-wider-block-table.patch`: the decoded-block table 128 K blocks (65536 sets of two) instead of 32 K, region members widened to u32, the CPU block 48 MiB: a `dotnet build` decodes a quarter as many blocks and keeps their compile countdowns.
  - `kwemu-xtlb-kept-across-switches.patch`: `kw_set_pgd` takes the address space's TLB generation (ABI 8), and kwemu keeps the exec TLB of an address space it switches away from (8 copies), putting it back when that space returns with the same generation, instead of checking every block again; the exec TLB grows to 2048 sets of two, with a log of the sets filled since the switch so a switch saves, restores and clears only those. It adds `wasm-give-each-mm-a-TLB-generation-so-kwemu-keeps-it.patch` to the Linux series (each mm a generation from one counter, taken anew at every flush of it, loaded or not), which `build/build-kernel.sh` also applies to an existing kernel tree. From a review: an arena reset drops the saved copies too (they name blocks the reset freed), a generation bump is a full barrier, and switching to an mm while this CPU's TLB is marked stale flushes it rather than only clearing the mark.
  - `kwemu-host-cost-shift.patch`: `max_cost_shift` 4 instead of 1, so a host whose compiles are slow may raise the JIT's compile threshold up to 2^4 times the built-in 2^17; `Computerwelt.Unkernel` asks for 2^20 (`JitHost.SlowCost`), where a `dotnet build` in the guest ran 15 % faster than at upstream's 2^18 (`todo.md`, the fourteenth round).
  - `kwvsock-stamp-the-connecting-process.patch`: adds `wasm-kwvsock-stamp-a-connection-request-with-the-connecting-process.patch` to the Linux series: kwvsock puts the tgid of the process that called `connect()` in a connection request's unused flags, so the host knows which process holds a connection (`VsockConnection.PeerPid`) and believes a host command's pid only when it is that one.
  - `kwemu-fma-in-vector-registers.patch`: the JIT's fused multiply-adds take the V registers as they are and write the destination from the result vector, instead of moving each operand and the result through an i64 (kbench fp in the kernel 5-7 % faster here, 8-20 % on V8).
- Linux at 5c986616994475d0e5f56f22dfddd2fadcd2c07b (git.kernel.org, stable).
- busybox-static 1.37.0-r32 from Alpine 3.24.

Built with clang/lld 22, Zig 0.16 and Node 24, `KW_SMP=1 KW_RELEASE=1 KW_VK=0 KW_VA=0`. Differences from the npm release 0.3.0-261208-e33fa0c: the wasm64 kernel rather than the lowered one, no guest Vulkan ICD or VA-API driver (the browser SDK's options, which this host does not offer), and busybox r32 instead of r31.

The kernel and its patches are GPL-2.0; kwemu, the SDK and the tools are MIT.

To ship a new kernel: run `build/build-kernel.sh`, copy `artifacts/kernel/unkernel.wasm` here,
update `UnkernelSha256`, this file and the SMP kernel's hash pinned in
`tests/Computerwelt.Unkernel.Tests/SmpTests.cs` (what `js/core/kpatch.ts` `smpKernelFromBundle`
makes of the bundle), rebuild the code images (`build/build-image.sh`) and run the Unkernel suite.
