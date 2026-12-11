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
# Computerwelt.Unkernel build looks first. The SMP kernel is built too and the
# bundle carries it as the UP->SMP patch, as upstream's release does (KW_SMP=0
# leaves both out). The wasm64 kernel, before its lowering to a 32-bit memory, is
# copied to artifacts/kernel/vmlinux64.wasm (and the SMP one to vmlinux64-smp.wasm).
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

# Upstream pins busybox-static 1.37.0-r31 from Alpine 3.24, which Alpine's CDN no
# longer serves (it keeps only the latest revision of a branch). Pin the revision
# it serves now, in the work copy only; .reference stays as upstream wrote it.
# Override with BUSYBOX_STATIC_APK / BUSYBOX_STATIC_SHA256 when that moves again.
bb_apk="${BUSYBOX_STATIC_APK:-busybox-static-1.37.0-r32.apk}"
bb_sha="${BUSYBOX_STATIC_SHA256:-677be92640c267bb276d96701dbda9c771fcfea7a08a8b7b43d3b2c67e520834}"
sed -i -e "s/^BUSYBOX_STATIC_APK=.*/BUSYBOX_STATIC_APK=\"$bb_apk\"/" \
	-e "s/^BUSYBOX_STATIC_SHA256=.*/BUSYBOX_STATIC_SHA256=$bb_sha/" "$work/guest/base/pins.sh"

cd "$work"
if [ "${1:-}" = "--check" ]; then
	exec ./setup.sh --check
fi

# KW_VK/KW_VA: the guest Vulkan ICD and VA-API driver serve the browser SDK's
# vk and va options, which this host does not offer (and whose vk/, va/ trees
# are not vendored), so the base layer leaves them out.
export KW_SMP="${KW_SMP:-1}" KW_RELEASE=1 KW_VK="${KW_VK:-0}" KW_VA="${KW_VA:-0}"
kernel/build.sh toolchain
kernel/build.sh kernel
if [ "$KW_SMP" != 0 ]; then
	kernel/build.sh smp
fi
kernel/build.sh datadisk
kernel/build.sh base

cp vendor/build/bundle/unkernel.wasm "$out/unkernel.wasm"
cp vendor/build/kernel/vmlinux "$out/vmlinux64.wasm"
if [ "$KW_SMP" != 0 ] && [ -f vendor/build/kernel-smp/vmlinux ]; then
	cp vendor/build/kernel-smp/vmlinux "$out/vmlinux64-smp.wasm"
fi
ls -l "$out/unkernel.wasm"
sha256sum "$out/unkernel.wasm"
