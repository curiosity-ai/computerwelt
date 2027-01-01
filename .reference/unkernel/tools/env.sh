# SPDX-License-Identifier: GPL-2.0-or-later
# Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
# Sourced by setup.sh and the kernel/, guest/ (through guest/lib/env.sh) and
# graphics/ build scripts (bash). Sets:
#   root, vendor        repository root and its vendor/ directory
#   build               where the build outputs go: $KW_BUILD (an absolute
#                       path), default vendor/build; sources, downloads and
#                       the toolchain stay in vendor/
#   zig                 the zig binary: $ZIG, else the pinned Zig in
#                       vendor/toolchain/zig, else a Zig $ZIG_VERSION on PATH,
#                       else vendor/toolchain/zig/zig, which need_zig fetches
#   cc_guest            zig cc for the guest programs: static aarch64 musl for
#                       the generic CPU (ARMv8.0, what kwemu runs), with no
#                       build directory in the output
#   cc_guest_x86        the same for x86-64 programs (x86-64-v3, what kwemu's
#                       x86 front end runs): the kernel tests' x86 builds
# and provides real_bin, use_real_host_tools, fetch_verified and need_zig.
#
# The guest's pins are next to their builders (guest/*/pins.sh,
# guest/tools/pins.sh), the kernel's and the toolchain's in kernel/build.sh.

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
vendor="$root/vendor"
build="$(realpath -m "${KW_BUILD:-$vendor/build}")"

# real_bin NAME: the first NAME on PATH that is an ELF executable, else the
# first NAME on PATH at all (empty if none). Some hosts put wrapper scripts
# (for example auto-installing shims) ahead of the real tools; a wrapper that
# does not pass stdin through breaks steps that pipe into a tool
# (flex -> m4, `echo $HZ | bc` in the kernel build, `cc -x c -` probes).
real_bin() {
	local p magic
	while IFS= read -r p; do
		magic="$(head -c 4 "$p" 2>/dev/null | od -An -tx1 | tr -d ' \n')"
		if [ "$magic" = 7f454c46 ]; then
			echo "$p"
			return
		fi
	done < <(type -aP "$1")
	type -P "$1" || true
}

# use_real_host_tools: put symlinks to the real binaries of the host tools the
# builds run (see real_bin) first on PATH, in vendor/toolchain/host-bin. On a
# host without wrappers this changes nothing.
use_real_host_tools() {
	local dir="$vendor/toolchain/host-bin" t p
	mkdir -p "$dir"
	for t in m4 bc flex bison gcc g++ cc c++ clang clang++ ld.lld cmake ninja make perl python3; do
		p="$(real_bin "$t")"
		if [ -n "$p" ] && [ "$p" != "$dir/$t" ]; then
			ln -sfn "$p" "$dir/$t"
		fi
	done
	case ":$PATH:" in *":$dir:"*) ;; *) export PATH="$dir:$PATH" ;; esac
	export M4="${M4:-$dir/m4}"
}

# fetch_verified URL FILE SHA256: download URL to FILE unless FILE already
# exists with that checksum; fails if the download does not match.
fetch_verified() {
	local url="$1" file="$2" sum="$3"
	if [ -f "$file" ] && echo "$sum  $file" | sha256sum -c --status; then
		return 0
	fi
	mkdir -p "$(dirname "$file")"
	# The progress meter only in a terminal: in a log it is a wall of \r.
	local quiet=()
	[ -t 2 ] || quiet=(--no-progress-meter)
	curl -fL --retry 3 "${quiet[@]}" -o "$file.part" "$url"
	if ! echo "$sum  $file.part" | sha256sum -c --status; then
		echo "checksum mismatch for $url (expected $sum, got $(sha256sum "$file.part" | cut -d' ' -f1))" >&2
		rm -f "$file.part"
		return 1
	fi
	mv "$file.part" "$file"
}

# Zig: the version the build needs, and the release fetched into
# vendor/toolchain when the host has no such Zig.
ZIG_VERSION=0.16.0
ZIG_SHA256_x86_64_linux=70e49664a74374b48b51e6f3fdfbf437f6395d42509050588bd49abe52ba3d00
ZIG_SHA256_aarch64_linux=ea4b09bfb22ec6f6c6ceac57ab63efb6b46e17ab08d21f69f3a48b38e1534f17
ZIG_SHA256_x86_64_macos=0387557ed1877bc6a2e1802c8391953baddba76081876301c522f52977b52ba7
ZIG_SHA256_aarch64_macos=b23d70deaa879b5c2d486ed3316f7eaa53e84acf6fc9cc747de152450d401489

# zig_ok BIN: BIN is an ELF or Mach-O executable of Zig ${ZIG_VERSION%.*}.x.
# Only real binaries are run, so a first-run installer stub is never started.
zig_ok() {
	local magic
	[ -x "$1" ] || return 1
	magic="$(head -c 4 "$1" 2>/dev/null | od -An -tx1 | tr -d ' \n')"
	case "$magic" in 7f454c46 | cffaedfe | cefaedfe) ;; *) return 1 ;; esac
	case "$("$1" version 2>/dev/null)" in "${ZIG_VERSION%.*}".*) return 0 ;; esac
	return 1
}

find_zig() {
	local p
	if [ -n "${ZIG:-}" ]; then
		echo "$ZIG"
		return
	fi
	if zig_ok "$vendor/toolchain/zig/zig"; then
		echo "$vendor/toolchain/zig/zig"
		return
	fi
	while IFS= read -r p; do
		if zig_ok "$p"; then
			echo "$p"
			return
		fi
	done < <(type -aP zig)
	echo "$vendor/toolchain/zig/zig"
}
zig="$(find_zig)"
cc_guest=("$zig" cc -target aarch64-linux-musl -mcpu=generic -static -O2 -s "-ffile-prefix-map=$root/=")
cc_guest_x86=("$zig" cc -target x86_64-linux-musl -mcpu=x86_64_v3 -static -O2 -s "-ffile-prefix-map=$root/=")

# fetch_zig: the pinned Zig release into vendor/toolchain/zig.
fetch_zig() {
	local arch os
	case "$(uname -m)" in
	x86_64 | amd64) arch=x86_64 ;;
	aarch64 | arm64) arch=aarch64 ;;
	*) arch="" ;;
	esac
	case "$(uname -s)" in
	Linux) os=linux ;;
	Darwin) os=macos ;;
	*) os="" ;;
	esac
	local sum_var="ZIG_SHA256_${arch}_${os}"
	if [ -z "$arch" ] || [ -z "$os" ] || [ -z "${!sum_var:-}" ]; then
		echo "no pinned Zig release for $(uname -sm); install Zig $ZIG_VERSION and set ZIG=/path/to/zig" >&2
		return 1
	fi
	local name="zig-$arch-$os-$ZIG_VERSION"
	echo "fetching Zig $ZIG_VERSION ($arch-$os) into vendor/toolchain/zig" >&2
	fetch_verified "https://ziglang.org/download/$ZIG_VERSION/$name.tar.xz" "$vendor/downloads/$name.tar.xz" "${!sum_var}" || return 1
	mkdir -p "$vendor/toolchain"
	rm -rf "$vendor/toolchain/$name"
	tar xJf "$vendor/downloads/$name.tar.xz" -C "$vendor/toolchain" || return 1
	ln -sfn "$name" "$vendor/toolchain/zig"
}

# need_zig: make $zig a usable Zig $ZIG_VERSION, fetching the pinned release
# when neither $ZIG nor PATH has one. A $ZIG of another version is an error.
need_zig() {
	if [ -n "${ZIG:-}" ]; then
		if ! zig_ok "$ZIG"; then
			echo "ZIG=$ZIG is not Zig ${ZIG_VERSION%.*}.x ($("$ZIG" version 2>/dev/null || echo "not runnable")); unset ZIG to use the pinned $ZIG_VERSION" >&2
			exit 1
		fi
		return 0
	fi
	if ! zig_ok "$zig"; then
		fetch_zig || exit 1
		zig="$vendor/toolchain/zig/zig"
		zig_ok "$zig" || { echo "the fetched Zig at $zig does not run" >&2; exit 1; }
	fi
}
