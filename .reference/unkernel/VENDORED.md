# unkernel (vendored)

Source: https://github.com/curiosity-ai/unkernel at commit
`8d0d14abd98ff033ee5b5d74e2fbb756d41b3ffd` (2026-12-10).

Only what building the kernel bundle (`unkernel.wasm`) needs is kept:
`kernel/`, `guest/`, `src/`, `include/`, `build.zig*` (kwemu), `js/` (the
bundle tools import its `.ts` modules; it is also the specification the C#
host ports), `test/` (referenced by `build.zig`), `setup.sh` and the
licences. From `gl/` only `gl/bridge/vtest-bridge.c` is kept, because the base
initramfs links it into `kwbox`. The browser page (`web/`), the GL and Vulkan renderers, the CI
workflows and the docs are left out.

Read-only, as the other trees under `.reference/`. `build/build-kernel.sh`
copies it to `artifacts/unkernel` and builds there.

Licences: the kernel and its patches are GPL-2.0 (`LICENSE`); the SDK, kwemu
and the tools are MIT (`LICENSE-MIT`); `THIRD-PARTY.md` lists the rest.
