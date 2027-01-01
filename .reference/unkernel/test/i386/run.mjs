// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Jeremy Su
import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import { lstat, readdir, readFile, writeFile } from "node:fs/promises";
import { join, resolve } from "node:path";

const root = resolve(import.meta.dirname, "../..");
const dir = join(root, "vendor/build/i386");
function entry(name, data, mode) {
	const path = Buffer.from(name + "\0");
	const fields = [1, mode, 0, 0, 1, 0, data.length, 0, 0, 0, 0, path.length, 0];
	const hdr = Buffer.from("070701" + fields.map((n) => n.toString(16).padStart(8, "0")).join(""));
	return Buffer.concat([
		hdr,
		path,
		Buffer.alloc((4 - ((hdr.length + path.length) % 4)) % 4),
		data,
		Buffer.alloc((4 - (data.length % 4)) % 4),
	]);
}
const files = [await readFile(join(root, "vendor/build/initramfs/base-test.cpio"))];
for (const name of [
	"abi-static",
	"abi-musl",
	"abi-glibc",
	"mixed-a64",
	"mixed-x64",
	"mixed-i386",
	"busybox-i386",
	"bench-a64",
	"bench-x64",
	"bench-i386",
	"bench-musl",
	"bench-glibc",
	"driver",
])
	files.push(entry("usr/bin/" + name, await readFile(join(dir, name)), 0o100755));
async function addTree(host, guest) {
	for (const name of await readdir(host)) {
		const src = join(host, name),
			dst = guest + "/" + name,
			st = await lstat(src);
		if (st.isDirectory()) {
			files.push(entry(dst, Buffer.alloc(0), 0o40755));
			await addTree(src, dst);
		} else if (st.isFile()) files.push(entry(dst, await readFile(src), 0o100755));
	}
}
files.push(entry("lib", Buffer.alloc(0), 0o40755));
await addTree(join(dir, "libs"), "lib");
files.push(entry("TRAILER!!!", Buffer.alloc(0), 0));
const initrd = join(dir, "test.cpio");
await writeFile(initrd, Buffer.concat(files));
if (process.argv.includes("--pack-only")) process.exit(0);
// Keep each concurrent ring's output separate so the complete transition
// sequence remains verifiable even when different ISAs run on two CPUs.
const parallel =
	"/usr/bin/mixed-a64 8 >/tmp/mixed-1 & p1=$!; " +
	"/usr/bin/mixed-a64 8 >/tmp/mixed-2 & p2=$!; " +
	"/usr/bin/mixed-a64 8 >/tmp/mixed-3 & p3=$!; " +
	"rc=0; wait $p1 || rc=1; wait $p2 || rc=1; wait $p3 || rc=1; " +
	"cat /tmp/mixed-1 /tmp/mixed-2 /tmp/mixed-3; echo PARALLEL:$rc; ";
const commands =
	"uname -a; /usr/bin/mixed-a64 8; echo MIXED:$?; " +
	parallel +
	"/usr/bin/busybox-i386 sha256sum /usr/bin/abi-static; echo BUSYBOX:$?; /usr/bin/abi-static; echo STATIC:$?; /usr/bin/abi-musl; echo MUSL:$?; /usr/bin/abi-glibc; echo GLIBC:$?; poweroff\n";
const args = [
	"js/cli.ts",
	"--kernel",
	process.env.I386_KERNEL ?? "vendor/build/kernel/vmlinux32.wasm",
	"--initrd",
	initrd,
	"--distro",
	"none",
	"--timeout",
	"120",
	"--input",
	"{2}" + commands,
	...process.argv.slice(2),
];
const result = spawnSync(process.execPath, args, { cwd: root, encoding: "utf8", timeout: 150000 });
const output = (result.stdout ?? "") + (result.stderr ?? "");
process.stdout.write(output);
const expectedHash = createHash("sha256")
	.update(await readFile(join(dir, "abi-static")))
	.digest("hex");
const mixed = [...output.matchAll(/mixed3: (a64|x64|i386) pointer=(4|8) left=(\d)/g)];
const mixedOK =
	mixed.length === 36 && mixed.every((m, i) => m[1] === ["a64", "x64", "i386"][i % 3] && +m[2] === (i % 3 === 2 ? 4 : 8) && +m[3] === 8 - (i % 9));
process.exit(
	result.status === 0 &&
		mixedOK &&
		output.includes(expectedHash + "  /usr/bin/abi-static") &&
		["STATIC:0", "MUSL:0", "GLIBC:0", "MIXED:0", "PARALLEL:0", "BUSYBOX:0"].every((x) => output.replace(/\r/g, "").split("\n").includes(x)) &&
		(output.match(/i386-inspect: vdso=1 ptrace-fp=1 failures=0/g) ?? []).length === 3 &&
		(output.match(/i386-abi: pointer=4 syscall=20 signals=2 failures=0/g) ?? []).length === 3
		? 0
		: 1,
);
