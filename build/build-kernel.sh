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
#   kernel      Linux v7.4 + kernel/patches/linux, kwemu: vmlinux (wasm64), and
#               vmlinux32.wasm, the same lowered to a 32-bit memory
#   datadisk    the empty ext4 data disk template the bundle carries
#   base        the base initramfs, and upstream's bundle of vmlinux32.wasm
#               (vendor/build/bundle/unkernel.wasm)
#
# Computerwelt embeds the wasm64 kernel, not upstream's 32-bit one: here it runs
# as fast (src/Computerwelt.Unkernel/README.md, "The kernel in the package") and
# takes more than 4 GiB of guest memory. So the last step bundles vmlinux with
# upstream's own bundler, exactly as `base` bundles vmlinux32.wasm (the base
# initramfs, its command line, the data disk template, and the UP->SMP patch made
# against the wasm64 SMP kernel), as vendor/build/bundle/unkernel64.wasm. That is
# copied to artifacts/kernel/unkernel.wasm, where the Computerwelt.Unkernel build
# looks first; upstream's 32-bit bundle to artifacts/kernel/unkernel32.wasm, for
# comparison (KernelOptions.Module). The SMP kernel is built too, as upstream's
# release does (KW_SMP=0 leaves it and the patch out); the bare wasm64 kernels are
# copied to artifacts/kernel/vmlinux64.wasm and vmlinux64-smp.wasm.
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

# Computerwelt's own changes to the source, in the work copy only (build/kernel-patches;
# each says what it changes and why).
for p in "$repo"/build/kernel-patches/*.patch; do
	[ -e "$p" ] || continue
	patch -d "$work" -p1 --quiet < "$p"
done

cd "$work"
if [ "${1:-}" = "--check" ]; then
	exec ./setup.sh --check
fi

# KW_VK/KW_VA: the guest Vulkan ICDs and the VA-API driver serve the browser SDK's
# vk and va options, which this host does not offer (and whose graphics/kwvk and
# graphics/kwva trees are not vendored), so graphics/guest/build.sh leaves them
# out of the base layer.
export KW_SMP="${KW_SMP:-1}" KW_RELEASE=1 KW_VK="${KW_VK:-0}" KW_VA="${KW_VA:-0}"
kernel/build.sh toolchain

# Upstream's kernel/build.sh applies kernel/patches/linux to the Linux tree only when it
# makes the tree's branch. A tree from another base or series (a stamp of both, written
# when the branch was made here) has its branch renamed, so that it is made again.
ksrc=vendor/src/linux-wasm-kernel
base=$(sed -n 's/^LINUX_BASE=\(.*\)$/\1/p' kernel/build.sh | tr -d '"' | head -1)
series=$({ echo "$base"; cat kernel/patches/linux/series; (cd kernel/patches/linux && xargs cat <series); } | sha256sum | cut -d' ' -f1)
if [ -e "$ksrc/.git" ] && [ "$(cat "$ksrc/.git/kw-series" 2>/dev/null)" != "$series" ]; then
	if git -C "$ksrc" rev-parse -q --verify kw-arm64-user >/dev/null; then
		git -C "$ksrc" branch -m kw-arm64-user "old-$(date +%s)"
	fi
	git -C "$ksrc" cat-file -e "$base^{commit}" 2>/dev/null || git -C "$ksrc" fetch --depth 1 origin "$base"
	git -C "$ksrc" checkout -q -f --detach "$base"
fi
if [ "$KW_SMP" != 0 ]; then
	# The SMP kernel is relinked every time, after the UP one: the kernels' banners carry a
	# stamp of the source tree (kwemu and the patches included), and bundle --smp refuses
	# two kernels with different stamps, which the UP build's own bundle step would meet
	# if the last SMP kernel were still there. Its make does not see a changed kwemu
	# library either. KW_SMP=2: the UP build's bundle step goes without the SMP patch.
	rm -f vendor/build/kernel-smp/vmlinux vendor/build/kernel-smp/up.kwpatch vendor/build/kernel-smp/up64.kwpatch vendor/build/kernel-smp/vmlinux32.wasm
	KW_SMP=2 kernel/build.sh kernel
	echo "$series" >"$ksrc/.git/kw-series"
	kernel/build.sh smp
else
	kernel/build.sh kernel
	echo "$series" >"$ksrc/.git/kw-series"
fi
kernel/build.sh datadisk
kernel/build.sh base

# The wasm64 bundle: bundle_base's command (kernel/build.sh) on vmlinux instead of
# vmlinux32.wasm. bundle.mjs refuses an SMP kernel that is not the SMP build of the
# same tree with the same memory type; the patch is cached in up64.kwpatch.
smp=()
if [ "$KW_SMP" != 0 ]; then
	[ -f vendor/build/kernel-smp/vmlinux ] || { echo "build-kernel: no vendor/build/kernel-smp/vmlinux" >&2; exit 1; }
	smp=(--smp vendor/build/kernel-smp/vmlinux --smp-patch vendor/build/kernel-smp/up64.kwpatch)
fi
node kernel/tools/bundle.mjs vendor/build/kernel/vmlinux vendor/build/initramfs/base.cpio \
	-o vendor/build/bundle/unkernel64.wasm --cmdline "console=hvc0 rdinit=/init" --no-gzip \
	--datadisk vendor/build/disk/kwdata.kwsparse.gz "${smp[@]}"

cp vendor/build/bundle/unkernel64.wasm "$out/unkernel.wasm"
cp vendor/build/bundle/unkernel.wasm "$out/unkernel32.wasm"
cp vendor/build/kernel/vmlinux "$out/vmlinux64.wasm"
if [ "$KW_SMP" != 0 ]; then
	cp vendor/build/kernel-smp/vmlinux "$out/vmlinux64-smp.wasm"
fi
ls -l "$out/unkernel.wasm"
sha256sum "$out/unkernel.wasm"
