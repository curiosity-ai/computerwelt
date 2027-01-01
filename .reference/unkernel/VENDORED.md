# unkernel (vendored)

Source: https://github.com/pithings/unkernel at commit
`9734344e4bd04ca715993e2d0a0f693e220c8297` (2026-12-31). Until `60e46a0` this was
vendored from https://github.com/curiosity-ai/unkernel, a fork that is now behind it.

Only what building the kernel bundle (`unkernel.wasm`) needs is kept:
`kernel/`, `guest/`, `src/`, `include/`, `build.zig*` (kwemu), `js/` (the
bundle tools import its `.ts` modules; it is also the specification the C#
host ports), `test/` (referenced by `build.zig`), `tools/`, `setup.sh` and the
licences. From `graphics/`: `graphics/guest/` and
`graphics/virgl/bridge/vtest-bridge.c`, which the base initramfs is built from, and
`graphics/js/` (virtio-gpu and the GL and Vulkan links, the specification of `Devices/`).
Left out: the browser page (`web/`), the Vulkan, VA-API, virglrenderer and Direct3D
builds of `graphics/`, Wine (`guest/wine`, `test/wine`) and `test/wland`, the CI workflows,
the docs (`docs/`, `.agents/`), the lockfile, and the distro images' `bin` directories
(download shims, which the base does not carry).

Read-only, as the other trees under `.reference/`. `build/build-kernel.sh`
copies it to `artifacts/unkernel` and builds there.

Licences: the kernel and its patches are GPL-2.0 (`LICENSE`); the SDK, kwemu
and the tools are MIT (`LICENSE-MIT`); `THIRD-PARTY.md` lists the rest.
