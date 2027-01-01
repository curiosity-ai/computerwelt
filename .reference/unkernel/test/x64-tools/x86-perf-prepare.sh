#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-2.0-or-later
# Copyright (C) 2026 Jeremy Su
# Prepare disposable benchmark inputs, never a persistent guest disk.
# Usage: test/x64-tools/x86-perf-prepare.sh AARCH64_DEBIAN_ROOT [OUTPUT_DIRECTORY]
set -euo pipefail
. "$(dirname "$0")/../../tools/env.sh"
debroot="$(realpath "${1:?an extracted aarch64 Debian root is required}")"
out="$(realpath -m "${2:-$build/x86-perf}")"
need_zig
mkdir -p "$out/assets/bench" "$out/assets/lib/aarch64-linux-gnu" "$out/assets/usr/bin" "$vendor/downloads"
cp -a "$debroot/usr/lib/aarch64-linux-gnu/." "$out/assets/lib/aarch64-linux-gnu/"
cp -L "$debroot/usr/lib/aarch64-linux-gnu/ld-linux-aarch64.so.1" "$out/assets/lib/ld-linux-aarch64.so.1"
cp -L "$debroot/usr/bin/lscpu" "$out/assets/usr/bin/lscpu"
cp -L "$debroot/usr/bin/dash" "$out/assets/usr/bin/kw-arm-sh"

# CoreMark remains an independent guest, not linked into kwemu or Linux.
revision=1f483d5b8316753a742cbf5590caf5bd0a4e4777
source_dir="$vendor/src/coremark-perf"
if [ ! -d "$source_dir" ]; then
	git init -q "$source_dir"
	git -C "$source_dir" fetch --depth 1 https://github.com/eembc/coremark.git "$revision"
	git -C "$source_dir" checkout -q --detach FETCH_HEAD
fi
[ "$(git -C "$source_dir" rev-parse HEAD)" = "$revision" ] || { echo "unexpected CoreMark revision" >&2; exit 1; }
[ -z "$(git -C "$source_dir" status --porcelain)" ] || { echo "CoreMark source has local changes" >&2; exit 1; }
for mode in x64 i386; do
	if [ "$mode" = x64 ]; then target=x86_64-linux-musl; cpu=x86_64; else target=x86-linux-musl; cpu=i686; fi
	"$zig" cc -target "$target" "-mcpu=$cpu" -O2 -fno-vectorize -fno-slp-vectorize -static \
		"$root/test/guest/kbench.c" -lm -o "$out/assets/bench/kbench-$mode"
done
"$zig" cc -target x86_64-linux-musl -mcpu=x86_64 -O2 -static \
	-DITERATIONS=3000 -DPERFORMANCE_RUN=1 -DVALIDATION_RUN=0 -DMULTITHREAD=1 \
	-DUSE_PTHREAD=0 -DUSE_FORK=0 -DUSE_SOCKET=0 '-DFLAGS_STR="-O2"' \
	"-I$source_dir" "-I$source_dir/posix" \
	"$source_dir/core_main.c" "$source_dir/core_list_join.c" "$source_dir/core_matrix.c" \
	"$source_dir/core_state.c" "$source_dir/core_util.c" "$source_dir/posix/core_portme.c" \
	-o "$out/assets/bench/coremark-x64"
(
	cd "$out"
	find assets -type f -print0 | sort -z | xargs -0 sha256sum > inputs.sha256
)
cp "$root/test/x64-tools/x86-kernel-bench.example.json" "$out/kernel.json"
echo "Inputs prepared in $out; adjust the paths in $out/kernel.json if using a custom output directory."
