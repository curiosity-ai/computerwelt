#!/usr/bin/env bash
# Builds unkernel.wasm, the kernel Computerwelt.Unkernel embeds, from the
# vendored source in .reference/unkernel (read-only; see VENDORED.md there).
#
#   build/build-kernel.sh [--check]
#
# The source is copied to a work tree ($UNKERNEL_WORK, default
# artifacts/unkernel), whose vendor/ holds every download and every
# intermediate (the patched wasm-ld, the Linux tree, the kernel build), so a
# second run is incremental. The steps are upstream's own (kernel/build.sh,
# as .github/workflows/release.yml runs them) for the UP kernel only:
#
#   toolchain   LLVM 22.1.8's wasm-ld with kernel/patches/llvm (about an hour, once)
#   kernel      Linux v7.3.8 + kernel/patches/linux, kwemu, lowered to a 32-bit memory
#   datadisk    the empty ext4 data disk template the bundle carries
#   base        the base initramfs, and the bundle vendor/build/bundle/unkernel.wasm
#
# The result is copied to artifacts/kernel/unkernel.wasm, where the
# Computerwelt.Unkernel build looks first. KW_SMP=0: no SMP kernel and no
# UP->SMP patch, which this host does not use (it runs one CPU).
#
# Prerequisites (setup.sh --check lists them): clang-22, lld-22, llvm-22,
# cmake, ninja, flex, bison, bc, m4, e2fsprogs, patch, meson, pkg-config,
# Zig 0.16 and Node >= 24.
set -euo pipefail

repo="$(cd "$(dirname "$0")/.." && pwd)"
src="$repo/.reference/unkernel"
work="$(realpath -m "${UNKERNEL_WORK:-$repo/artifacts/unkernel}")"
out="$repo/artifacts/kernel"

mkdir -p "$work" "$out"
# Mirror the source, leaving the work tree's vendor/ (downloads, caches) alone.
find "$work" -mindepth 1 -maxdepth 1 ! -name vendor ! -name zig-out ! -name .zig-cache -exec rm -rf {} +
cp -a "$src/." "$work/"

cd "$work"
if [ "${1:-}" = "--check" ]; then
	exec ./setup.sh --check
fi

export KW_SMP=0 KW_RELEASE=1
kernel/build.sh toolchain
kernel/build.sh kernel
kernel/build.sh datadisk
kernel/build.sh base

cp vendor/build/bundle/unkernel.wasm "$out/unkernel.wasm"
ls -l "$out/unkernel.wasm"
sha256sum "$out/unkernel.wasm"
