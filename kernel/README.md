# The kernel

`unkernel.wasm` is the unkernel Linux kernel `Computerwelt.Unkernel` embeds, built from source by
`build/build-kernel.sh`. SHA-256
`7e20e42c683ac8833aa6e704ac9fcc181ecb2683d9550f86b64e8aac3bd40759`, pinned as `UnkernelSha256` in
`src/Computerwelt.Unkernel/Computerwelt.Unkernel.csproj`.

It is a bundle of the wasm64 kernel (`vmlinux`: memory64 and table64), made by upstream's own
`kernel/tools/bundle.mjs` exactly as upstream's `kernel/build.sh base` bundles the 32-bit one:

| section | bytes |
|---|---|
| the kernel (`vmlinux` as linked) | 13,874,700 |
| `unkernel.initrd`: the base initramfs (cpio, not gzipped) | 1,467,296 |
| `unkernel.cmdline`: `console=hvc0 rdinit=/init` | 25 |
| `unkernel.datadisk`: the data disk template (gzipped kwsparse) | 17,542 |
| `unkernel.kernel.smp.kwpatch`: the patch to `vmlinux64-smp.wasm` (kwdiff `--remap`) | 4,247,004 |

19,606,567 bytes in all (section sizes are payloads; the kernel row is the rest of the file). Upstream's release bundles `vmlinux32.wasm` instead, the same kernel
with its memory and table lowered to 32 bits by `wasm-opt` (15,949,339 bytes; the bundle this
file once was, until it was measured: the wasm64 kernel runs as fast here and takes more than 4 GiB
of guest memory; `src/Computerwelt.Unkernel/README.md`, "The kernel in the package"). A 32-bit
kernel still runs when given as `KernelOptions.Module`; `build/build-kernel.sh` leaves upstream's
bundle in `artifacts/kernel/unkernel32.wasm`.

Sources:
- unkernel (pithings/unkernel) at 9734344e4bd04ca715993e2d0a0f693e220c8297, the vendored tree `.reference/unkernel` (kernel patches under `kernel/patches/linux`), with this repository's four patches applied by `build/build-kernel.sh` (`build/kernel-patches/`, each with its reasons):
  - `kwemu-host-cost-shift.patch`: `max_cost_shift` 4 instead of 1, so a host whose compiles are slow may raise the JIT's compile threshold up to 2^4 times the built-in one (`JitHost.SlowCost`).
  - `kwemu-keep-jit-across-restore.patch`: caps bit 2048; a restored kwemu keeps its compiled and decoded blocks when the host has put back the snapshot's modules.
  - `kwemu-xtlb-kept-across-switches.patch`: `kw_set_pgd` takes the address space's TLB generation (ABI 11), and kwemu keeps the exec TLB of an address space it switches away from (8 copies). It adds `wasm-give-each-mm-a-TLB-generation-so-kwemu-keeps-it.patch` to the Linux series.
  - `kwvsock-stamp-the-connecting-process.patch`: adds `wasm-kwvsock-stamp-a-connection-request-with-the-connecting-process.patch` to the Linux series, so the host knows which process holds a connection (`VsockConnection.PeerPid`).

  Three earlier patches are gone because upstream now does the same or better: the larger op arena and the wider block table (its code caches grow to 24 MiB a CPU, with a 4-way block table), and multiply-adds in vector registers.
- Linux v7.4 at 87b69755cfd30f028f8f8822a7f1ea88036f7d88.
- busybox-static 1.37.0-r35 from Alpine 3.24, as upstream pins it.

Built with clang/lld 22, Zig 0.16 and Node 24, `KW_SMP=1 KW_RELEASE=1 KW_VK=0 KW_VA=0`. Differences from an upstream release bundle: the wasm64 kernel rather than the lowered one, no guest Vulkan ICD or VA-API driver (the browser SDK's options, which this host does not offer), and the four patches above.

The kernel and its patches are GPL-2.0; kwemu, the SDK and the tools are MIT.

To ship a new kernel: run `build/build-kernel.sh`, copy `artifacts/kernel/unkernel.wasm` here,
update `UnkernelSha256`, this file and the SMP kernel's hash pinned in
`tests/Computerwelt.Unkernel.Tests/SmpTests.cs` (what `js/core/kpatch.ts` `smpKernelFromBundle`
makes of the bundle), rebuild the code images (`build/build-image.sh`) and run the Unkernel suite.
