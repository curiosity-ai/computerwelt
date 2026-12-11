# The kernel

`unkernel.wasm` is the unkernel Linux kernel `Computerwelt.Unkernel` embeds, built from source by
`build/build-kernel.sh` at commit d54f9fc. SHA-256
`c53880a7fc3eadf475055788b9dd200cf07875b2e2a78d564f73a0ec79e20fc5`, pinned as `UnkernelSha256` in
`src/Computerwelt.Unkernel/Computerwelt.Unkernel.csproj`.

It is a bundle: the 32-bit kernel, the base initramfs, the data disk template and the SMP patch.
The wasm64 kernels the same build makes (`vmlinux64.wasm`, `vmlinux64-smp.wasm`) are not
committed: nothing in the package uses them.

Sources:
- unkernel (curiosity-ai/unkernel) at 8d0d14abd98ff033ee5b5d74e2fbb756d41b3ffd, vendored in this repository at `.reference/unkernel` (kernel patches under `kernel/patches/linux`).
- Linux at 5c986616994475d0e5f56f22dfddd2fadcd2c07b (git.kernel.org, stable).
- busybox-static 1.37.0-r32 from Alpine 3.24.

Built with clang/lld 22, Zig 0.16 and Node 24, `KW_SMP=1 KW_RELEASE=1 KW_VK=0 KW_VA=0`. Differences from the npm release 0.3.0-261208-e33fa0c: no guest Vulkan ICD or VA-API driver (the browser SDK's options, which this host does not offer), and busybox r32 instead of r31.

The kernel and its patches are GPL-2.0; kwemu, the SDK and the tools are MIT.

To ship a new kernel: run `build/build-kernel.sh`, copy `artifacts/kernel/unkernel.wasm` here,
update `UnkernelSha256` and this file, rebuild the code images (`build/build-image.sh`) and run
the Unkernel suite.
