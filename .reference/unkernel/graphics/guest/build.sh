#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-2.0-or-later
# Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
# Builds the graphics layer's guest side and stages it for the base's kw
# layer, on top of every distro's root. guest/base/build.sh copies it there
# without knowing what is in it; the distro images carry none of it.
#
#   graphics/guest/build.sh [OUT]   OUT (default $build/graphics-guest) gets,
#                                   made anew:
#
#   OUT/root/    files at their guest paths, with their modes:
#     /etc/profile.d/kw-gl.sh, /etc/X11/kw-kms.conf   rootfs/ here (a mirror
#                           tree, guest/README.md, Conventions)
#     /usr/lib/kw/libvulkan_kw.so, /usr/share/vulkan/icd.d/kw_icd.json
#                           guest Vulkan's ICD (graphics/kwvk/icd, graphics/.agents/vk.md):
#                           the Vulkan loader's driver for the SDK's `vk`
#                           option. Its manifest is in the loader's default
#                           search path, so a distro's loader (Debian:
#                           libvulkan1) finds it with no environment
#                           variables
#     /usr/lib/aarch64-linux-gnu/dri/kw_drv_video.so
#                           guest VA-API's driver (graphics/kwva, graphics/.agents/va.md):
#                           libva's driver for the SDK's `va` option. libva
#                           names the driver after the DRM device's kernel
#                           driver (virtio_gpu), so virtio_gpu_drv_video.so
#                           links to it: Debian's libva2 loads it with no
#                           environment variables (LIBVA_DRIVER_NAME=kw
#                           names it directly). The link shadows
#                           mesa-va-drivers' file of that name, which the
#                           image does not carry; an installed
#                           mesa-va-drivers replaces it
#     /usr/lib/kw/x86_64/, i386/   the ICD for x86-64 and i386 glibc
#                           (.agents/x64.md; 32-bit Wine), for multiarch's
#                           libvulkan1 of their architecture, which cannot
#                           load the aarch64 one. The manifest is
#                           not in the loader's search path (an arm64
#                           program's loader would try the library): a
#                           program names it with VK_DRIVER_FILES (the
#                           page's x86vk.sh does). Under box64 the arm64
#                           loader and ICD serve x86-64 programs
#   OUT/kwbox/   the tools kwbox carries for the graphics layer
#                (kwbox-tools.h here), as tools.h and one *.o each, for the
#                guest programs' target (cc_guest)
#
# All of it is in the base, not in the distro images, because its link
# protocols belong to the SDK shipped with the kernel. KW_VK=0 leaves
# the ICDs out, KW_VA=0 the VA-API driver. The headers the drivers need are
# pinned (graphics/kwvk/pins.sh, graphics/kwva/pins.sh).
set -euo pipefail

. "$(cd "$(dirname "$0")/../.." && pwd)/tools/env.sh"   # root, build, zig, cc_guest, need_zig
. "$root/tools/install-tree.sh"                       # install_tree
need_zig
umask 022
gx="$root/graphics"
out="$(realpath -m "${1:-$build/graphics-guest}")"
rm -rf "${out:?}/root" "${out:?}/kwbox"
mkdir -p "$out/root"

# install_icd MODE LIBDIR MANIFESTDIR: graphics/kwvk/icd/build.sh's MODE, its output
# in $build/vk/ (guest) or $build/vk/MODE/.
install_icd() {
	local from="$build/vk"
	[ "$1" = guest ] || from="$from/$1"
	"$gx/kwvk/icd/build.sh" "$1" >/dev/null
	install -D -m 755 "$from/libvulkan_kw.so" "$out/root$2/libvulkan_kw.so"
	install -D -m 644 "$from/kw_icd.json" "$out/root$3/kw_icd.json"
}

install_tree "$gx/guest/rootfs" "$out/root"
if [ "${KW_VK:-1}" != 0 ]; then
	install_icd guest /usr/lib/kw /usr/share/vulkan/icd.d
	for a in x86_64 i386; do install_icd "$a" "/usr/lib/kw/$a" "/usr/lib/kw/$a"; done
fi
if [ "${KW_VA:-1}" != 0 ]; then
	"$gx/kwva/build.sh" guest >/dev/null
	dri="$out/root/usr/lib/aarch64-linux-gnu/dri"
	install -D -m 755 "$build/va/kw_drv_video.so" "$dri/kw_drv_video.so"
	ln -s kw_drv_video.so "$dri/virtio_gpu_drv_video.so"
fi
mkdir -p "$out/kwbox"
install -m 644 "$gx/guest/kwbox-tools.h" "$out/kwbox/tools.h"
"${cc_guest[@]}" -c -DVTEST_BRIDGE_STREAM_ONLY -Dmain=vtest_bridge_main -o "$out/kwbox/vtest-bridge.o" "$gx/virgl/bridge/vtest-bridge.c"
