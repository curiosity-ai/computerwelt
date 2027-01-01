#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-2.0-or-later
# Copyright (C) 2026 Jeremy Su
set -euo pipefail
cd "$(dirname "$0")/../.."
. tools/env.sh
need_zig
out="$build/i386"
mkdir -p "$out/libs" "$out/glibc" "$out/musl-root" "$out/busybox-root"
fetch_verified https://deb.debian.org/debian/pool/main/g/glibc/libc6_2.41-12+deb13u5_i386.deb "$out/libc6.deb" 8b29b5d68814a9dd4cbc37e2ddbae7cef608e54083a369e6545d7fcca76e813b
fetch_verified https://dl-cdn.alpinelinux.org/alpine/v3.24/main/x86/musl-1.2.6-r3.apk "$out/musl.apk" 9e875b4ad655f8314019075560c88f6b4eb05b7f5eb30f4ed038d4fc56f70da3
fetch_verified https://dl-cdn.alpinelinux.org/alpine/v3.24/main/x86/busybox-1.37.0-r32.apk "$out/busybox.apk" 143688b876d604b89c289e852c28e4151a055c99dbfe0edde23f4102d36588b9
ar p "$out/libc6.deb" data.tar.xz | tar xJ -C "$out/glibc"
# APK v2 archives have signed concatenated gzip members; GNU tar warns about
# the APK metadata keys but still extracts the payload successfully.
tar xzf "$out/musl.apk" -C "$out/musl-root" 2>/dev/null
tar xzf "$out/busybox.apk" -C "$out/busybox-root" 2>/dev/null
cp "$out/musl-root/lib/ld-musl-i386.so.1" "$out/libs/"
cp "$out/glibc/usr/lib/i386-linux-gnu/"{libc.so.6,ld-linux.so.2} "$out/libs/"
cp "$out/busybox-root/bin/busybox" "$out/busybox-i386"
for spec in static:x86-linux-musl:-static musl:x86-linux-musl:-dynamic glibc:x86-linux-gnu:-dynamic; do
 IFS=: read -r name target linkage <<< "$spec"
 "$zig" cc -target "$target" "$linkage" -O2 -pthread test/i386/abi.c test/i386/inspect.c -o "$out/abi-$name"
 "$zig" cc -target "$target" "$linkage" -O2 -fno-vectorize test/i386/bench.c -o "$out/bench-$name"
done
for spec in a64:aarch64-linux-musl x64:x86_64-linux-musl i386:x86-linux-musl; do
 IFS=: read -r name target <<< "$spec"
 "$zig" cc -target "$target" -static -O2 -pthread test/i386/mixed.c -o "$out/mixed-$name"
 "$zig" cc -target "$target" -static -O2 -fno-vectorize test/i386/bench.c -o "$out/bench-$name"
done

"$zig" cc -target aarch64-linux-musl -static -O2 test/i386/driver.c -o "$out/driver"
