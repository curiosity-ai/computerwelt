# SPDX-License-Identifier: GPL-2.0-or-later
# Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
# Sourced by the guest/ build scripts (bash). Sources tools/env.sh (root,
# vendor, build, zig, cc_guest, fetch_verified, need_zig, ...) and sets:
#   guest       this directory's parent (guest/)
#   dl          vendor/downloads
#   base_out    the base initramfs's outputs (base.cpio, base-test.cpio and
#               their staging trees): $KW_BASE_OUT if set, else
#               $build/initramfs
#   base_bundle the distroless bundle the base build ends in (kernel/build.sh
#               base): $KW_BASE_OUT/unkernel.wasm if set, else
#               $build/bundle/unkernel.wasm
. "$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)/tools/env.sh"
guest="$root/guest"
dl="$vendor/downloads"
if [ -n "${KW_BASE_OUT:-}" ]; then
	base_out="$(realpath -m "$KW_BASE_OUT")"
	base_bundle="$base_out/unkernel.wasm"
else
	base_out="$build/initramfs"
	base_bundle="$build/bundle/unkernel.wasm"
fi
