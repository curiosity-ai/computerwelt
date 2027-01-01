# SPDX-License-Identifier: GPL-2.0-or-later
# Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
# Sourced by the guest/ build scripts (bash, after env.sh): putting files
# into a staged root file system.
#
#   distro_unpack NAME VAR   the upstream tarball ($VAR_TARBALL, else the
#                            pinned $VAR_URL, fetched) extracted into
#                            $stage ($distro_out/NAME-root, image.sh), with
#                            /usr/lib/kw-distro (NAME)
#   install_tree SRC DEST    the files of the mirror tree SRC (initramfs/,
#                            rootfs/) into DEST at the same paths
#                            (tools/install-tree.sh)
#   install_common DEST      what every distro image has and the base's kw
#                            layer (RAM-resident) leaves out: the game and
#                            display self-test, /usr/bin/glimmer
#   install_x86_ld DEST ARCH:PATH...
#                            the stand-in loaders /usr/lib/kw/x86/ld-x86_64
#                            and ld-i386 (src/kw-x86-ld.c), and each PATH a
#                            link to ARCH's (x86_64 or i386); the image's
#                            /usr/lib/kw/x86/install does the rest
#   install_user DEST SHELL GROUP...
#                            the image's user (kwtty's default): "user",
#                            uid and gid 1000, home /home/user (mode 700,
#                            /etc/skel's files), in the GROUPs
#   install_readme DEST DISTRO KEY=VALUE...
#                            /home/user/README from guest/common/README for
#                            DISTRO (after install_user)
# The user's home goes into the image owned by 1000:1000: pass
# "${user_owner[@]}" to distro_images (mktree.py --owner).

. "$root/tools/install-tree.sh"

# distro_unpack NAME VAR: sets $VAR_TARBALL and $stage. Owners, exact modes
# and hard links come from the tarball later (mktree.py), so the extraction
# needs no root; neither tarball has device nodes or xattrs.
distro_unpack() {
	local name=$1 t="$2_TARBALL" n="$2_TARBALL_NAME" u="$2_URL" s="$2_SHA256"
	if [ -z "${!t:-}" ]; then
		printf -v "$t" '%s' "$dl/${!n}"
		fetch_verified "${!u}" "${!t}" "${!s}"
	fi
	echo "$name: ${!t}"
	stage="$distro_out/$name-root"
	rm -rf "$stage"
	mkdir -p "$stage"
	tar -xzf "${!t}" -C "$stage" --no-same-owner
	chmod -R u+rwX "$stage"
	echo "$name" > "$stage/usr/lib/kw-distro"
}

# install_common DEST
install_common() {
	"${cc_guest[@]}" -o "$1/usr/bin/glimmer" "$guest/src/glimmer.c"
	chmod 755 "$1/usr/bin/glimmer"
}

# install_x86_ld DEST ARCH:PATH...: a dynamically linked x86 program whose
# loader is missing fails to exec with ENOENT; a stand-in at the loader's
# path installs the ISA's libraries on first use and runs the program again
# (kw-x86-ld.c). Freestanding ET_DYN, about 3 KB each, without relocations
# (nothing processes them for a PT_INTERP), which this checks.
install_x86_ld() {
	local dest=$1 t f arg
	shift
	mkdir -p "$dest/usr/lib/kw/x86"
	for t in x86_64:x86_64 x86:i386; do
		f="$dest/usr/lib/kw/x86/ld-${t#*:}"
		"$zig" cc -target "${t%%:*}-linux-musl" -Os -fPIC -ffreestanding -fno-builtin \
			-fno-stack-protector -fno-asynchronous-unwind-tables -fvisibility=hidden \
			-nostdlib -shared -Wl,-e,_start -Wl,-z,defs -Wl,-z,norelro -Wl,--build-id=none \
			-s "-ffile-prefix-map=$root/=" -o "$f" "$guest/src/kw-x86-ld.c"
		python3 -I -c '
import struct, sys
f = sys.argv[1]
d = open(f, "rb").read()
w = d[4] == 2
u = "<Q" if w else "<I"
ph, n = struct.unpack_from(u, d, 32 if w else 28)[0], struct.unpack_from("<H", d, 56 if w else 44)[0]
for i in range(n):
    o = ph + i * (56 if w else 32)
    t = struct.unpack_from("<I", d, o)[0]
    off = struct.unpack_from(u, d, o + (8 if w else 4))[0]
    size = struct.unpack_from(u, d, o + (32 if w else 16))[0]
    if t == 3:
        sys.exit(f + ": has a PT_INTERP")
    for j in range(0, size if t == 2 else 0, 16 if w else 8):
        tag, val = struct.unpack_from("<qQ" if w else "<iI", d, off + j)
        if tag in (8, 18, 2, 35) and val:  # RELASZ, RELSZ, PLTRELSZ, RELRSZ
            sys.exit(f + ": has relocations")
' "$f"
		chmod 755 "$f"
	done
	for arg; do
		f=${arg#*:}
		mkdir -p "$dest$(dirname "$f")"
		ln -sfn "/usr/lib/kw/x86/ld-${arg%%:*}" "$dest$f"
	done
}

# install_user DEST SHELL GROUP...: passwd, group, shadow (and gshadow,
# subuid, subgid where the image has them) get "user" (uid and gid 1000,
# SHELL, no password: "*", so only root, sudo or kwtty start its
# sessions), a member of each GROUP. Lines are appended as adduser would,
# with root's password-change day (a fixed date, so the build is
# reproducible). Fails if the name, uid or gid is taken or a GROUP is
# missing. The home is /home/user (mode 700) with /etc/skel's files.
user_owner=(--owner home/user=1000:1000)
install_user() {
	local dest=$1 shell=$2 g lastchg
	shift 2
	if grep -q '^user:' "$dest/etc/passwd" "$dest/etc/group" ||
		awk -F: '$3 == 1000 { f = 1 } END { exit !f }' "$dest/etc/passwd" "$dest/etc/group"; then
		echo "install_user: the name user or the id 1000 is taken in $dest" >&2
		return 1
	fi
	echo "user:x:1000:1000::/home/user:$shell" >> "$dest/etc/passwd"
	echo "user:x:1000:" >> "$dest/etc/group"
	lastchg=$(awk -F: '$1 == "root" { print $3 }' "$dest/etc/shadow")
	echo "user:*:$lastchg:0:99999:7:::" >> "$dest/etc/shadow"
	[ ! -f "$dest/etc/gshadow" ] || echo "user:!::" >> "$dest/etc/gshadow"
	for g in subuid subgid; do
		[ ! -f "$dest/etc/$g" ] || echo "user:100000:65536" >> "$dest/etc/$g"
	done
	for g; do
		grep -q "^$g:" "$dest/etc/group" || { echo "install_user: no group $g in $dest" >&2; return 1; }
		for f in group gshadow; do
			[ -f "$dest/etc/$f" ] || continue
			awk -F: -v OFS=: -v g="$g" '$1 == g { $4 = $4 == "" ? "user" : $4 ",user" } { print }' \
				"$dest/etc/$f" > "$dest/etc/$f.kw"
			cat "$dest/etc/$f.kw" > "$dest/etc/$f"
			rm "$dest/etc/$f.kw"
		done
	done
	mkdir -p "$dest/home/user"
	[ ! -d "$dest/etc/skel" ] || cp -a "$dest/etc/skel/." "$dest/home/user/"
	chmod 700 "$dest/home/user"
}

# install_readme DEST DISTRO KEY=VALUE...: /home/user/README (mode 644)
# from the one text of every distro, guest/common/README: @KEY@ becomes
# VALUE, and the lines between "@if NAME" and "@end" stay only for DISTRO
# NAME. Fails on a KEY the text has and the call does not give.
install_readme() {
	local dest=$1 distro=$2 out
	shift 2
	out="$dest/home/user/README"
	awk -v distro="$distro" '
		BEGIN { for (i = 2; i < ARGC; i++) { k = ARGV[i]; sub(/=.*/, "", k); v = substr(ARGV[i], length(k) + 2); val["@" k "@"] = v; ARGV[i] = "" } }
		/^@if / { skip = $2 != distro; next }
		/^@end$/ { skip = 0; next }
		skip { next }
		{
			for (k in val) while ((i = index($0, k))) $0 = substr($0, 1, i - 1) val[k] substr($0, i + length(k))
			if ($0 ~ /@[A-Z_]+@/) { print "install_readme: no value for " $0 > "/dev/stderr"; bad = 1 }
			print
		}
		END { exit bad }' "$guest/common/README" "$@" > "$out"
	chmod 644 "$out"
}
