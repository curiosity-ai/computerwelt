# The kernel

`unkernel.wasm` is the unkernel Linux kernel `Computerwelt.Unkernel` embeds, built from source by
`build/build-kernel.sh` at commit d54f9fc. SHA-256
`ece6683c61dfefe4bbe1b2455f4b497aef18c4dfe7300519306f646dfe89177c`, pinned as `UnkernelSha256` in
`src/Computerwelt.Unkernel/Computerwelt.Unkernel.csproj`.

It is a bundle of the wasm64 kernel (`vmlinux`: memory64 and table64), made by upstream's own
`kernel/tools/bundle.mjs` exactly as upstream's `kernel/build.sh base` bundles the 32-bit one:

| section | bytes |
|---|---|
| the kernel (`vmlinux` as linked) | 11,283,895 |
| `unkernel.initrd`: the base initramfs (cpio, not gzipped) | 1,399,332 |
| `unkernel.cmdline`: `console=hvc0 rdinit=/init` | 25 |
| `unkernel.datadisk`: the data disk template (gzipped kwsparse) | 17,542 |
| `unkernel.kernel.smp.kwpatch`: the patch to `vmlinux64-smp.wasm` (kwdiff `--remap`) | 3,881,312 |

16,582,200 bytes in all. Upstream's release bundles `vmlinux32.wasm` instead, the same kernel
with its memory and table lowered to 32 bits by `wasm-opt` (13,127,135 bytes, the bundle this
file was until it was measured: the wasm64 kernel runs as fast here and takes more than 4 GiB
of guest memory; `src/Computerwelt.Unkernel/README.md`, "The kernel in the package"). A 32-bit
kernel still runs when given as `KernelOptions.Module`; `build/build-kernel.sh` leaves upstream's
bundle in `artifacts/kernel/unkernel32.wasm`.

Sources:
- unkernel (curiosity-ai/unkernel) at 8d0d14abd98ff033ee5b5d74e2fbb756d41b3ffd (kernel patches under `kernel/patches/linux`). The vendored tree, `.reference/unkernel`, has since moved to 60e46a0ea1a9971d8fed50cc9666614ad649a1ab (upstream PR #1); this file was not rebuilt from it.
- Linux at 5c986616994475d0e5f56f22dfddd2fadcd2c07b (git.kernel.org, stable).
- busybox-static 1.37.0-r32 from Alpine 3.24.

Built with clang/lld 22, Zig 0.16 and Node 24, `KW_SMP=1 KW_RELEASE=1 KW_VK=0 KW_VA=0`. Differences from the npm release 0.3.0-261208-e33fa0c: the wasm64 kernel rather than the lowered one, no guest Vulkan ICD or VA-API driver (the browser SDK's options, which this host does not offer), and busybox r32 instead of r31.

The kernel and its patches are GPL-2.0; kwemu, the SDK and the tools are MIT.

To ship a new kernel: run `build/build-kernel.sh`, copy `artifacts/kernel/unkernel.wasm` here,
update `UnkernelSha256`, this file and the SMP kernel's hash pinned in
`tests/Computerwelt.Unkernel.Tests/SmpTests.cs` (what `js/core/kpatch.ts` `smpKernelFromBundle`
makes of the bundle), rebuild the code images (`build/build-image.sh`) and run the Unkernel suite.
