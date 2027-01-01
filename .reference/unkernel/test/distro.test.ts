// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// createKernel({ distro }): the distroless bundle (kernel + base initramfs)
// with a read-only distro image, for each of Alpine and Debian.
//
//   node --test test/distro.test.ts
//   UNKERNEL_TEST_BASE_KERNEL=path ...      # another distroless bundle (default vendor/build/bundle/unkernel.wasm)
//   UNKERNEL_TEST_DISTRO_FORMAT=ext4 ...    # the .ext4 images (default: .erofs if the kernel has erofs, else .ext4)
//   UNKERNEL_TEST_DISTRO_DIR=dir ...        # where the images are (default vendor/build/distro; KW_DISTRO_OUT of a build)
//
// Skips what is not built (kernel/build.sh base, kernel/build.sh distro).
// The images are copied to a temporary directory first, so a rebuild while
// the tests run does not matter, and checked byte for byte at the end.
import test, { after, describe } from "node:test";
import assert from "node:assert/strict";
import http from "node:http";
import { copyFileSync, existsSync, mkdtempSync, readFileSync, rmSync, utimesSync, writeFileSync } from "node:fs";
import { createHash } from "node:crypto";
import { tmpdir } from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { createKernel, createImageFromKwsparse, bundledBoot, decodeSnapshot, encodeSnapshot, openDistroDisk, snapshotDiskMismatch } from "../js/node.ts";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const kernelFile = path.resolve(process.env.UNKERNEL_TEST_BASE_KERNEL ?? path.join(root, "vendor/build/bundle/unkernel.wasm"));
const kernelBytes = existsSync(kernelFile) ? readFileSync(kernelFile) : undefined;
/** A message of the kernel's erofs driver (fs/erofs/super.c). */
const hasErofs = !!kernelBytes?.includes("cannot find valid erofs superblock");
const format = process.env.UNKERNEL_TEST_DISTRO_FORMAT ?? (hasErofs ? "erofs" : "ext4");
const module = kernelBytes && await WebAssembly.compile(kernelBytes);
const bundled = module && bundledBoot(module);
const shown = kernelFile.startsWith(root + path.sep) ? path.relative(root, kernelFile) : kernelFile;
const noKernel = !kernelBytes ? `no ${shown} (kernel/build.sh base)` : !bundled?.initrd ? `${shown} has no bundled base initramfs` : false;

const tmp = mkdtempSync(path.join(tmpdir(), "unkernel-distro-"));
after(() => rmSync(tmp, { recursive: true, force: true }));
const sha = (f: string) => createHash("sha256").update(readFileSync(f)).digest("hex");
const MEM = 512, EXEC = { timeout: 120000 };
const distroDir = path.resolve(process.env.UNKERNEL_TEST_DISTRO_DIR ?? path.join(root, "vendor/build/distro"));

/** The test's copy of a distro image, and its hash at copy time; undefined if it is not built. */
function image(name: string): { file: string; sha: string } | undefined {
	const src = path.join(distroDir, `${name}.${format}`);
	if (!existsSync(src)) return undefined;
	const file = path.join(tmp, `${name}.${format}`);
	if (!existsSync(file)) copyFileSync(src, file);
	return { file, sha: sha(file) };
}

/** A new data disk image (sparse) from the bundle's template. */
async function dataDisk(name: string): Promise<string> {
	const file = path.join(tmp, `${name}-data.img`);
	rmSync(file, { force: true });
	const tpl = bundled?.datadisk ?? readFileSync(path.join(root, "vendor/build/disk/kwdata.kwsparse.gz"));
	await createImageFromKwsparse(file, tpl);
	return file;
}

/**
 * A minimal static x86 executable (x86-64 or i386, ET_EXEC at `base`) that writes `msg` to
 * stdout and exits with `status`; with `interp` it names that loader (PT_INTERP), which the
 * kernel then runs first.
 */
function x86Elf(bits: 64 | 32, msg: string, status: number, opts: { interp?: string; base?: number } = {}): Buffer {
	const wide = bits === 64, ehsize = wide ? 64 : 52, phentsize = wide ? 56 : 32;
	const base = opts.base ?? (wide ? 0x400000 : 0x8048000);
	const nph = opts.interp ? 2 : 1, codeOff = ehsize + nph * phentsize, codeLen = wide ? 36 : 34;
	const msgOff = codeOff + codeLen, interpOff = msgOff + msg.length;
	const size = interpOff + (opts.interp ? opts.interp.length + 1 : 0);
	const b = Buffer.alloc(size);
	b.set([0x7f, 0x45, 0x4c, 0x46, wide ? 2 : 1, 1, 1]);
	b.writeUInt16LE(2, 16); // ET_EXEC
	b.writeUInt16LE(wide ? 0x3e : 3, 18);
	b.writeUInt32LE(1, 20);
	const u = (off: number, v: number) => wide ? b.writeBigUInt64LE(BigInt(v), off) : b.writeUInt32LE(v, off);
	u(24, base + codeOff); // e_entry
	u(wide ? 32 : 28, ehsize); // e_phoff
	b.writeUInt16LE(ehsize, wide ? 52 : 40);
	b.writeUInt16LE(phentsize, wide ? 54 : 42);
	b.writeUInt16LE(nph, wide ? 56 : 44);
	const ph = (i: number, type: number, flags: number, off: number, len: number, align: number) => {
		const o = ehsize + i * phentsize;
		b.writeUInt32LE(type, o);
		if (wide) {
			b.writeUInt32LE(flags, o + 4);
			[off, base + off, base + off, len, len, align].forEach((v, j) => u(o + 8 + 8 * j, v));
		} else {
			[off, base + off, base + off, len, len, flags, align].forEach((v, j) => b.writeUInt32LE(v, o + 4 + 4 * j));
		}
	};
	if (opts.interp) ph(0, 3, 4, interpOff, opts.interp.length + 1, 1); // PT_INTERP first
	ph(nph - 1, 1, 5, 0, size, 0x1000); // PT_LOAD, R+X, the whole file
	const le = (v: number) => [v & 0xff, (v >> 8) & 0xff, (v >> 16) & 0xff, (v >>> 24) & 0xff];
	b.set(wide
		? [0xb8, ...le(1), 0xbf, ...le(1), 0x48, 0x8d, 0x35, ...le(msgOff - (codeOff + 17)), 0xba, ...le(msg.length),
			0x0f, 0x05, 0xb8, ...le(231), 0xbf, ...le(status), 0x0f, 0x05] // write(1, msg, len), exit_group(status)
		: [0xb8, ...le(4), 0xbb, ...le(1), 0xb9, ...le(base + msgOff), 0xba, ...le(msg.length),
			0xcd, 0x80, 0xb8, ...le(1), 0xbb, ...le(status), 0xcd, 0x80], codeOff);
	b.write(msg, msgOff, "latin1");
	if (opts.interp) b.write(opts.interp, interpOff, "latin1");
	return b;
}

type Vm = Awaited<ReturnType<typeof createKernel>>;
/** A command in a session of the default user (the image's), or of `user`. */
const sh = async (vm: Vm, cmd: string, user?: string) => {
	const r = await vm.exec("sh", ["-c", cmd], { ...EXEC, user });
	assert.equal(r.exitCode, 0, `${cmd}: exit ${r.exitCode}, ${r.stderr}`);
	return r.stdout.trim();
};
const asRoot = (vm: Vm, cmd: string) => sh(vm, cmd, "root");
/** The user's home on the image, and in an upper layer. */
const HOME = "/home/user";
/** Power off cleanly (the data disk's file systems are written back) and wait for the exit. */
const poweroff = async (vm: Vm) => {
	vm.write("\npoweroff\n");
	const res = await vm.exited;
	assert.equal(res.code, 0, res.reason);
};

for (const name of ["alpine", "debian"]) {
	const img = noKernel ? undefined : image(name);
	const skip = noKernel || (!img && `no ${path.join(distroDir, `${name}.${format}`)} (kernel/build.sh distro ${name})`);
	describe(`distro ${name} (${format})`, { skip, concurrency: 1 }, () => {
		const boot = async (t: { after(fn: () => unknown): void }, opts: NonNullable<Parameters<typeof createKernel>[0]>) => {
			const vm = await createKernel({ kernel: module, memoryMiB: MEM, log: () => {}, ...opts });
			t.after(() => vm.stop({ reason: "test cleanup" }));
			return vm;
		};

		test("boots through the SDK: exec() (the base's kwtty), /usr/lib/kw-distro, an overlay root, a read-only /dev/wda", async (t) => {
			const vm = await boot(t, { distro: img!.file });
			assert.equal(vm.distro?.fs, format);
			assert.equal(vm.distro?.label, "kwroot");
			assert.equal(await sh(vm, "cat /usr/lib/kw-distro"), name);
			assert.match(await sh(vm, "grep ' / ' /proc/self/mounts"), /^overlay \/ overlay .*lowerdir=\/kw\/layer:\/kw\/distro/m);
			assert.match(await sh(vm, "ls /usr/bin/kwbox"), /kwbox/);
			assert.equal(await sh(vm, "cat /sys/block/wda/ro"), "1");
			const w = await vm.exec("sh", ["-c", "echo x > /dev/wda"], EXEC);
			assert.notEqual(w.exitCode, 0, "a write to the distro's disk fails");
			await poweroff(vm);
		});

		test("the kw layer's shims: fx, claude, opencode, node, npm, npx, bun, bunx, uv and uvx last on PATH; without a network the first call exits 127 and installs nothing (Debian's docker shim too)", async (t) => {
			const vm = await boot(t, { distro: img!.file });
			const tools = ["fx", "claude", "opencode", "node", "npm", "npx", "bun", "bunx", "uv", "uvx"];
			const which = `for n in ${tools.join(" ")}; do command -v $n; done`;
			const want = tools.map((n) => `/usr/lib/kw/bin/${n}`).join("\n");
			assert.equal(await sh(vm, which), want, "kwtty's PATH");
			const l = await vm.exec("sh", ["-lc", which], EXEC);
			assert.equal(l.stdout.trim(), want, `a login shell's PATH: ${l.stderr}`);
			const r = await vm.exec("fx", ["--version"], EXEC);
			assert.equal(r.exitCode, 127);
			assert.match(r.stderr, /^fx: not installed yet, and installing it needs a network/);
			assert.equal(await sh(vm, "[ -e ~/.local/bin ] && echo yes || echo no"), "no");
			// Anything else of the name wins: a program in ~/.local/bin (where an install goes).
			await sh(vm, "mkdir -p ~/.local/bin && ln -s /bin/true ~/.local/bin/fx");
			assert.equal(await sh(vm, "command -v fx"), `${HOME}/.local/bin/fx`);
			if (name === "debian") {
				// The image's docker shim, ahead of /usr/bin; offline it sets up nothing.
				assert.equal(await sh(vm, "command -v docker"), "/usr/local/bin/docker");
				const d = await vm.exec("docker", ["ps"], EXEC);
				assert.equal(d.exitCode, 127, d.stderr);
				assert.match(d.stderr, /^docker: not installed yet, and installing it needs a network/);
				assert.equal(await sh(vm, "[ -e /etc/docker ] && echo yes || echo no"), "no");
			}
			await poweroff(vm);
		});

		test("a data disk keeps the root's changes across two boots, in /data/distros/<name>/upper", async (t) => {
			const data = await dataDisk(name);
			const token = `kw-${Math.random().toString(36).slice(2)}`;
			const vm1 = await boot(t, { distro: img!.file, disks: [{ kind: "file", path: data }] });
			await sh(vm1, `echo ${token} > ~/persist && sync`);
			await poweroff(vm1);
			const vm2 = await boot(t, { distro: img!.file, disks: [{ kind: "file", path: data }] });
			assert.equal(await sh(vm2, "cat ~/persist"), token);
			assert.equal(await sh(vm2, `cat /data/distros/${name}/upper${HOME}/persist`), token);
			await poweroff(vm2);
		});

		test("the console's shell history survives a reboot (written as each command runs, not at the shell's exit)", async (t) => {
			const data = await dataDisk(`${name}-history`);
			const hist = `${HOME}/${name === "alpine" ? ".ash_history" : ".bash_history"}`;
			const tok = Math.random().toString(36).slice(2, 10);
			const cmd = `echo kw-hist-${tok}-$((6*7))`;
			const dec = new TextDecoder();
			let out = "";
			const vm1 = await boot(t, { distro: img!.file, disks: [{ kind: "file", path: data }] });
			vm1.onOutput((b) => { out += dec.decode(b, { stream: true }); });
			await sh(vm1, "true");
			vm1.write(`\n${cmd}\n`);
			for (let i = 0; i < 600 && !out.includes(`kw-hist-${tok}-42`); i++) await new Promise((r) => setTimeout(r, 100));
			assert.ok(out.includes(`kw-hist-${tok}-42`), `the console ran ${cmd}; output:\n${out.slice(-1000)}`);
			// The shell exits only with the machine (poweroff here, a closed page on the web): the line must be in the file before.
			let saved = "";
			for (let i = 0; i < 50 && !saved.includes(cmd); i++) {
				saved = await sh(vm1, `cat ${hist} 2>/dev/null || true`);
				if (!saved.includes(cmd)) await new Promise((r) => setTimeout(r, 200));
			}
			assert.ok(saved.includes(cmd), `${hist} has the command while the shell runs: ${JSON.stringify(saved)}`);
			await poweroff(vm1);
			const vm2 = await boot(t, { distro: img!.file, disks: [{ kind: "file", path: data }] });
			out = "";
			vm2.onOutput((b) => { out += dec.decode(b, { stream: true }); });
			await sh(vm2, "true");
			vm2.write("\nhistory\n");
			for (let i = 0; i < 600 && !out.includes(cmd); i++) await new Promise((r) => setTimeout(r, 100));
			assert.ok(out.includes(cmd), `the next boot's console shell has it in its history; output:\n${out.slice(-1000)}`);
			await poweroff(vm2);
		});

		/** Boot with a data disk; the console's text so far is out(). */
		const bootData = async (t: { after(fn: () => unknown): void }, data: string, cmdline?: string) => {
			const vm = await boot(t, { distro: img!.file, disks: [{ kind: "file", path: data }], ...(cmdline ? { cmdline: `${bundled!.cmdline} ${cmdline}` } : {}) });
			let text = "";
			const dec = new TextDecoder();
			vm.onOutput((b) => { text += dec.decode(b, { stream: true }); });
			await sh(vm, "true");   // kwtty runs: the distro's init has printed the welcome and the base's messages
			return { vm, out: () => text };
		};
		const st = `/data/distros/${name}`;

		test("an init in the data disk's upper layer that runs /usr/bin/kwtty (from before kwbox) gives safe mode with the image's own init", async (t) => {
			const data = await dataDisk(`${name}-oldinit`);
			const b1 = await bootData(t, data);
			const init = name === "alpine" ? "/etc/inittab" : "/usr/local/sbin/kw-init";
			const line = name === "alpine" ? "::once:/usr/bin/kwtty serve" : "/usr/bin/kwtty serve";
			await asRoot(b1.vm, `echo '${line}' >> ${init} && sync`);
			await poweroff(b1.vm);
			const b2 = await bootData(t, data);
			assert.match(b2.out(), /kw-overlay: SAFE MODE: its init runs \/usr\/bin\/kwtty, from before kwbox/);
			assert.match(await sh(b2.vm, "cat /run/kw-base"), /^upper=tmpfs$/m);
			await poweroff(b2.vm);
		});

		test("a root on the data disk that cannot boot (/bin/sh deleted) falls back to safe mode, and the next boot checks again", async (t) => {
			const data = await dataDisk(`${name}-safe`);
			const b1 = await bootData(t, data);
			await sh(b1.vm, "echo kept > ~/kept");
			const r = await b1.vm.exec("rm", ["/bin/sh"], { ...EXEC, user: "root" });
			assert.equal(r.exitCode, 0, r.stderr);
			await b1.vm.exec("sync", [], EXEC);
			b1.vm.stop({ reason: "test: /bin/sh is gone, so no clean poweroff" });
			const b2 = await bootData(t, data);
			assert.match(b2.out(), /kw-overlay: SAFE MODE: \/bin\/sh is missing/);
			assert.match(await sh(b2.vm, "cat /run/kw-base"), /^upper=tmpfs$/m);
			assert.equal(await sh(b2.vm, "cat ~/kept 2>/dev/null || echo gone"), "gone");
			assert.equal(await sh(b2.vm, `cat ${st}/upper${HOME}/kept`), "kept");
			assert.match(await sh(b2.vm, "kw-overlay status"), /SAFE MODE/);
			// The repair: remove the whiteout of /bin/sh (on Debian /bin is usr/bin).
			await asRoot(b2.vm, `rm -f ${st}/upper/bin/sh ${st}/upper/usr/bin/sh`);
			await poweroff(b2.vm);
			const b3 = await bootData(t, data);
			assert.doesNotMatch(b3.out(), /SAFE MODE/);
			assert.match(await sh(b3.vm, "cat /run/kw-base"), /^upper=data$/m);
			assert.equal(await sh(b3.vm, "cat ~/kept"), "kept");
			await poweroff(b3.vm);
		});

		test("kw.root=initramfs boots the plain image on a tmpfs upper, the data upper unmounted", async (t) => {
			const data = await dataDisk(`${name}-initramfs`);
			const b1 = await bootData(t, data);
			await sh(b1.vm, "echo kept > ~/kept");
			await poweroff(b1.vm);
			const b2 = await bootData(t, data, "kw.root=initramfs");
			assert.match(b2.out(), /kw-overlay: kw\.root=initramfs: the plain image this time/);
			assert.match(await sh(b2.vm, "cat /run/kw-base"), /^upper=tmpfs$/m);
			assert.equal(await sh(b2.vm, "cat ~/kept 2>/dev/null || echo gone"), "gone");
			assert.equal(await sh(b2.vm, `cat ${st}/upper${HOME}/kept`), "kept");
			await poweroff(b2.vm);
		});

		test("kw-overlay discard: at the next boot on the data upper, at once when it is not mounted", async (t) => {
			const data = await dataDisk(`${name}-discard`);
			const b1 = await bootData(t, data);
			await sh(b1.vm, "echo one > ~/one");
			assert.match(await sh(b1.vm, "sudo -n kw-overlay discard"), /at the next boot/);
			assert.equal(await sh(b1.vm, "cat ~/one"), "one", "still there this boot");
			await poweroff(b1.vm);
			const b2 = await bootData(t, data);
			assert.match(b2.out(), /kw-overlay: starting over from the image; the previous changes are in \/data\/distros\/\w+\/discarded-/);
			assert.equal(await sh(b2.vm, "cat ~/one 2>/dev/null || echo gone"), "gone");
			assert.equal(await sh(b2.vm, `cat ${st}/discarded-*/upper${HOME}/one`), "one");
			await sh(b2.vm, "echo two > ~/two");
			await poweroff(b2.vm);
			const b3 = await bootData(t, data, "kw.root=initramfs");
			assert.match(await sh(b3.vm, "sudo -n kw-overlay discard"), /your changes are now in/);
			assert.equal(await sh(b3.vm, `ls ${st}/upper 2>/dev/null | wc -l; ls -d ${st}/discarded-* | wc -l`), "0\n2");
			await poweroff(b3.vm);
			const b4 = await bootData(t, data);
			assert.equal(await sh(b4.vm, "cat ~/two 2>/dev/null || echo gone"), "gone");
			await poweroff(b4.vm);
		});

		test("an image id change under the changes prints one line and goes into the history", async (t) => {
			const data = await dataDisk(`${name}-update`);
			const b1 = await bootData(t, data);
			const id = await sh(b1.vm, "cat /usr/lib/kw-image");
			assert.equal(await sh(b1.vm, `cat ${st}/lower`), id);
			await asRoot(b1.vm, `echo ${name}-0-older > ${st}/lower`);
			await poweroff(b1.vm);
			const b2 = await bootData(t, data);
			const lines = b2.out().split(/\r?\n/).filter((l) => l.includes("image updated"));
			assert.equal(lines.length, 1, b2.out());
			assert.match(lines[0]!, new RegExp(`${name} image updated: ${id}`));
			assert.match(await sh(b2.vm, `cat ${st}/history`), new RegExp(` ${name}-0-older -> ${id}$`));
			assert.equal(await sh(b2.vm, `cat ${st}/lower`), id);
			await poweroff(b2.vm);
			const b3 = await bootData(t, data);
			assert.doesNotMatch(b3.out(), /image updated/);
			await poweroff(b3.vm);
		});

		test("both distros keep their own changes on one data disk", { skip: name !== "debian" && "once, from the Debian suite" }, async (t) => {
			const other = image("alpine");
			if (!other) return t.skip("no alpine image");
			const data = await dataDisk("shared");
			const vm1 = await boot(t, { distro: other.file, disks: [{ kind: "file", path: data }] });
			await sh(vm1, "echo alpine > ~/who");
			await poweroff(vm1);
			const vm2 = await boot(t, { distro: img!.file, disks: [{ kind: "file", path: data }] });
			assert.equal(await sh(vm2, "cat ~/who 2>/dev/null || echo none"), "none");
			await sh(vm2, "echo debian > ~/who");
			assert.equal(await sh(vm2, `cat /data/distros/alpine/upper${HOME}/who`), "alpine");
			await poweroff(vm2);
			const vm3 = await boot(t, { distro: other.file, disks: [{ kind: "file", path: data }] });
			assert.equal(await sh(vm3, "cat ~/who"), "alpine");
			await poweroff(vm3);
		});

		test("worker mode boots, with the distro as a spec", async (t) => {
			const vm = await boot(t, { worker: true, distro: img!.file });
			assert.equal(vm.distro?.fs, format);
			assert.equal(await sh(vm, "cat /usr/lib/kw-distro"), name);
			await poweroff(vm);
		});

		test("a snapshot is refused with another distro image, and resumes with its own", async (t) => {
			const other = image(name === "alpine" ? "debian" : "alpine");
			const vm = await boot(t, { distro: img!.file, vsock: false });
			const dec = new TextDecoder();
			let out = "";
			vm.onOutput((b) => { out += dec.decode(b, { stream: true }); });
			const until = async (re: RegExp) => { for (let i = 0; i < 1200 && !re.test(out); i++) await new Promise((r) => setTimeout(r, 100)); assert.match(out, re); };
			vm.write("\necho ready-$((6*7))\n");
			await until(/ready-42/);
			const snap = decodeSnapshot(encodeSnapshot(await vm.snapshot({ stop: true })));
			assert.equal(snap.disks.length, 1);
			assert.match(snap.disks[0]!.identity, new RegExp(`^distro ${format} `));
			assert.equal(snapshotDiskMismatch(snap.disks, [await openDistroDisk(img!.file)]), null);
			await assert.rejects(boot(t, { restore: snap, vsock: false }), /disk wda .* is missing/);
			if (other) await assert.rejects(boot(t, { restore: snap, vsock: false, distro: other.file }), /is not the disk of the snapshot/);
			const vm2 = await boot(t, { restore: snap, vsock: false, distro: img!.file });
			out = "";
			vm2.onOutput((b) => { out += dec.decode(b, { stream: true }); });
			vm2.write("echo resumed-$((6*8))\n");
			await until(/resumed-48/);
			await poweroff(vm2);
		});

		const pm = name === "alpine" ? "apk add" : "apt install";
		const userShell = name === "alpine" ? "/bin/sh" : "/bin/bash";

		test("the image's user: sessions and the console run as user (uid 1000, its groups, in /home/user), sudo -n works without a tty, root on request", async (t) => {
			const vm = await boot(t, { distro: img!.file });
			let out = "";
			const dec = new TextDecoder();
			vm.onOutput((b) => { out += dec.decode(b, { stream: true }); });
			const [uid, gid, groups, cwd, env, p] = (await sh(vm, 'id -u; id -g; id -Gn; pwd; echo "$HOME $USER $LOGNAME $SHELL"; echo "$PATH"')).split("\n");
			assert.deepEqual([uid, gid, cwd, env], ["1000", "1000", HOME, `${HOME} user user ${userShell}`]);
			for (const g of ["audio", "video", "input", name === "alpine" ? "wheel" : "sudo"]) assert.ok(groups!.split(" ").includes(g), `${g} in ${groups}`);
			assert.match(p!, new RegExp(`^/run/kw/bin:${HOME}/\\.local/bin:.*:/usr/sbin:.*:/usr/lib/kw/bin$`));
			assert.equal(await sh(vm, "sudo -n true && sudo -n id -u && sudo -n sh -c 'echo $(id -u) $HOME' </dev/null"), "0\n0 /root");
			assert.equal(await sh(vm, "id -u; pwd; echo $HOME", "root"), "0\n/root\n/root");
			assert.equal(await sh(vm, "sudo -n id -u", "root"), "0", "sudo in a root session too");
			assert.equal((await vm.exec("id", ["-un"], { ...EXEC, user: 0 })).stdout.trim(), "root");
			assert.equal((await vm.exec("id", ["-un"], { ...EXEC, user: "user" })).stdout.trim(), "user");
			await assert.rejects(vm.exec("true", [], { ...EXEC, user: "nosuchuser" }), /no user nosuchuser/);
			// Readable as the user: the boot's description, the README (owned by the user, naming this distro's package manager).
			assert.match(await sh(vm, "cat /run/kw-base"), /^name=/m);
			assert.equal(await sh(vm, "stat -c '%U:%G %a' ~/README /home/user"), "user:user 644\nuser:user 700");
			assert.match(await sh(vm, "cat ~/README"), new RegExp(`\\n  ${pm} htop\\n.*\\n.*runs through sudo`));
			assert.equal(await sh(vm, "ls -a /root 2>/dev/null | grep -c README || true"), "0");
			vm.write("\necho \"con-$(id -un)-$(pwd)-$((6*7))\"\n");
			for (let i = 0; i < 600 && !/con-\w+-\S+-42/.test(out); i++) await new Promise((r) => setTimeout(r, 100));
			assert.match(out, new RegExp(`con-user-${HOME}-42`));
			vm.write("\ngrep SigIgn /proc/self/status\n");
			for (let i = 0; i < 600 && !/SigIgn:\s+\w{16}/.test(out); i++) await new Promise((r) => setTimeout(r, 100));
			assert.match(out, /SigIgn:\s+0{16}/, "the console's programs do not ignore ^C");
			await poweroff(vm);   // as the user: poweroff goes through sudo
			const vm2 = await boot(t, { distro: img!.file, cmdline: `${bundled!.cmdline} kw.user=root` });
			out = "";
			vm2.onOutput((b) => { out += dec.decode(b, { stream: true }); });
			vm2.write("\necho \"con-$(id -un)-$(pwd)-$((6*7))\"\n");
			for (let i = 0; i < 600 && !/con-\w+-\S+-42/.test(out); i++) await new Promise((r) => setTimeout(r, 100));
			assert.match(out, /con-root-\/root-42/, "kw.user=root: a root console");
			await poweroff(vm2);
		});

		test("every interactive shell gets the kw profile (prompt, command not found, PATH): the login shell, a nested shell, sudo -s, sudo -i", async (t) => {
			const vm = await boot(t, { distro: img!.file });
			const pty = await vm.spawn(undefined, [], { cols: 200, rows: 50 });
			let out = "";
			const dec = new TextDecoder();
			void (async () => { for await (const b of pty.output) out += dec.decode(b, { stream: true }); })().catch(() => {});
			let n = 0;
			// Sent again every 5 s: a sudo that is ending may have taken the line (its relay reads what is typed).
			const probe = async () => {
				const m = `M${++n}`;
				const at = out.length;
				const re = new RegExp(`${m} (\\d+) <([^>\\n]*)> (\\S*) :(\\S*):`);
				for (let i = 0; i < 600 && !re.test(out.slice(at)); i++) {
					if (i % 50 === 0) await pty.write(`echo "${m} $(id -u) <$PS1> $(command -v command_not_found_handle) :$PATH:"\n`);
					await new Promise((r) => setTimeout(r, 100));
				}
				const r = re.exec(out.slice(at));
				assert.ok(r, `${m}: no answer; output:\n${out.slice(-2000)}`);
				return { uid: r[1]!, ps1: r[2]!, handler: r[3]!, path: r[4]!.split(":") };
			};
			const check = (r: Awaited<ReturnType<typeof probe>>, uid: string, home: string, what: string) => {
				assert.equal(r.uid, uid, what);
				assert.match(r.ps1, /⇒/, `${what}: the kw prompt`);
				assert.equal(r.handler, "command_not_found_handle", `${what}: the command not found handler`);
				for (const d of ["/run/kw/bin", `${home}/.local/bin`, "/usr/sbin", "/usr/lib/kw/bin"]) assert.ok(r.path.includes(d), `${what}: ${d} on PATH ${r.path.join(":")}`);
			};
			check(await probe(), "1000", HOME, "the login shell");
			await pty.write(`${name === "alpine" ? "sh" : "bash"}\n`);
			check(await probe(), "1000", HOME, "a nested shell");
			// One step at a time: an exiting sudo's relay may take what is typed behind its shell's exit.
			for (const [cmd, uid, home, what] of [["exit", "1000", HOME, "back in the login shell"], ["sudo -s", "0", "/root", "sudo -s"],
				["exit", "1000", HOME, "back in the login shell"], ["sudo -i", "0", "/root", "sudo -i"], ["exit", "1000", HOME, "back in the login shell"]]) {
				await pty.write(`${cmd}\n`);
				check(await probe(), uid!, home!, what!);
			}
			await pty.close();
			await poweroff(vm);
		});

		test(`${name === "alpine" ? "apk" : "apt and apt-get"} typed in an interactive shell run through sudo for the user; \\${name === "alpine" ? "apk" : "apt"} is the real one`, async (t) => {
			const vm = await boot(t, { distro: img!.file });
			// A package to install offline: Debian's from a .deb the user builds, Alpine's a virtual one.
			const install = name === "alpine" ? "apk add --no-network -t kw-test busybox" : "apt install -y -q /tmp/kw-test.deb";
			if (name === "debian") await sh(vm, "mkdir -p /tmp/kwt/DEBIAN && printf 'Package: kw-test\\nVersion: 1\\nArchitecture: all\\nMaintainer: t <t@t>\\nDescription: t\\n' > /tmp/kwt/DEBIAN/control && dpkg-deb --root-owner-group -b /tmp/kwt /tmp/kw-test.deb >/dev/null");
			const real = name === "alpine" ? "\\apk add --no-network -t kw-test2 busybox" : "\\apt-get install -y -q /tmp/kw-test.deb";
			const pty = await vm.spawn(undefined, [], { cols: 200, rows: 50 });
			let out = "";
			const dec = new TextDecoder();
			void (async () => { for await (const b of pty.output) out += dec.decode(b, { stream: true }); })().catch(() => {});
			const run = async (line: string, m: string) => {
				await pty.write(`${line}; echo "${m} $?"\n`);
				const re = new RegExp(`${m} (\\d+)`);
				for (let i = 0; i < 1800 && !re.test(out); i++) await new Promise((r) => setTimeout(r, 100));
				return re.exec(out)?.[1];
			};
			assert.equal(await run(install, "R1"), "0", out.slice(-2000));
			assert.notEqual(await run(real, "R2"), "0", "the real command, without sudo, cannot install");
			assert.equal(await run("sudo -n true", "R3"), "0");
			await pty.close();
			assert.equal(await sh(vm, name === "alpine" ? "apk info -e kw-test" : "dpkg-query -W -f '${Status}' kw-test"), name === "alpine" ? "kw-test" : "install ok installed");
			// Scripts have no alias.
			assert.notEqual((await vm.exec("sh", ["-c", name === "alpine" ? "apk add --no-network -t kw-test3 busybox" : "apt-get install -y -q /tmp/kw-test.deb"], EXEC)).exitCode, 0);
			await poweroff(vm);
		});

		test("command not found and the shims install packages as the user, through sudo (offline: they get as far as the package manager)", async (t) => {
			const vm = await boot(t, { distro: img!.file });
			// A default route, so that the tools see "a network" and go on to install; a name server
			// that does not answer, with the shortest timeout and one attempt (musl ignores the port
			// unreachable and would wait 5 s a lookup), so that their downloads fail fast.
			await asRoot(vm, "ip route add default dev lo && printf 'nameserver 127.0.0.1\\noptions timeout:1 attempts:1\\n' > /etc/resolv.conf");
			// Debian: apt-get is a stub that logs its uid and arguments and fails at once. A real
			// apt-get takes ~8 s a run on the emulator, and offline the shims run three each
			// (install, update, which exits 0, and the install again): ~100 s.
			if (name === "debian") await asRoot(vm, `printf '%s\\n' '#!/bin/sh' 'echo "$(id -u) $*" >>/tmp/kw-apt.log' 'exit 100' >/usr/bin/apt-get`);
			const cnf = name === "alpine" ? "/etc/kw-apk-install" : "/usr/local/sbin/kw-apt-install";
			// rg: in neither image (Debian's has htop).
			const r = await vm.exec(cnf, ["rg"], EXEC);
			assert.equal(r.exitCode, 127, r.stderr);
			// As root (through sudo): Alpine fetches its index first, Debian runs apt-get.
			assert.match(r.stderr, name === "alpine" ? /rg: not found, fetching the apk index/ : /rg: not found, sudo apt-get install ripgrep/);
			// A name that differs from a command in PATH only by its case is a typo (a phone's
			// keyboard capitalises the line), not a package: named at once, the package manager
			// not asked, so the prompt returns.
			const typo = await vm.exec(cnf, ["Ls"], EXEC);
			assert.equal(typo.exitCode, 127, typo.stderr);
			assert.match(typo.stderr, name === "alpine" ? /^sh: Ls: not found \(ls: only the case differs\)\n$/ : /^bash: Ls: command not found \(ls: only the case differs\)\n$/);
			if (name === "alpine") {
				// A fixed version, so that the shim goes on to the library before any download.
				const s = await vm.exec("node", ["--version"], { ...EXEC, env: { KW_NODE_VERSION: "24.0.0" } });
				assert.equal(s.exitCode, 127);
				assert.match(s.stderr, /node: sudo apk add libgcc \(node needs libgcc_s\.so\.1\)/);
			} else {
				// A failed install fetches the lists; the update fails too, so no second install.
				assert.match(r.stderr, /fetching the package lists/);
				// HEAD is a package's command (libwww-perl): installed, not reported as a typo of head.
				const head = await vm.exec(cnf, ["HEAD"], EXEC);
				assert.equal(head.exitCode, 127, head.stderr);
				assert.match(head.stderr, /HEAD: not found, sudo apt-get install libwww-perl/);
				const d = await vm.exec("docker", ["ps"], EXEC);
				assert.equal(d.exitCode, 127, d.stderr);
				assert.match(d.stderr, /docker: sudo apt-get install docker\.io docker-cli crun/);
				assert.match(d.stderr, /docker: installing docker\.io, docker-cli and crun failed/);
				const dockerConfig = JSON.parse(await asRoot(vm, "cat /etc/docker/daemon.json"));
				assert.equal(dockerConfig.ip6tables, false);
				assert.equal(Object.hasOwn(dockerConfig, "bridge"), false);
				assert.equal(Object.hasOwn(dockerConfig, "iptables"), false);
				// Both ran apt-get as root.
				assert.equal(await sh(vm, "cat /tmp/kw-apt.log"), [
					"0 install -y -q --no-install-recommends ripgrep",
					"0 update -q",
					"0 install -y -q --no-install-recommends libwww-perl",
					"0 update -q",
					"0 install -y -q --no-install-recommends docker.io docker-cli crun",
					"0 update -q",
				].join("\n"));
			}
			await poweroff(vm);
		});

		test("x86 programs run on the kernel's x86 front end, with no binfmt_misc entry; a dynamic one's stand-in loader says offline what it needs (exit 126), refuses to loop, and reruns the program once the loader is replaced", async (t) => {
			const vm = await boot(t, { distro: img!.file });
			const put = (file: string, bytes: Buffer) => asRoot(vm, `echo ${bytes.toString("base64")} | base64 -d > ${file} && chmod 755 ${file}`);
			await put("/tmp/s64", x86Elf(64, "x86-64 ok\n", 7));
			await put("/tmp/s32", x86Elf(32, "i386 ok\n", 7));
			await put("/tmp/d64", x86Elf(64, "never\n", 1, { interp: "/lib64/ld-linux-x86-64.so.2" }));
			await put("/tmp/d32", x86Elf(32, "never\n", 1, { interp: "/lib/ld-linux.so.2" }));
			await put("/tmp/fake-ld", x86Elf(64, "fake loader\n", 3, { base: 0x10000000 }));
			assert.equal(await sh(vm, "ls /proc/sys/fs/binfmt_misc"), name === "alpine" ? "arm\nregister\nriscv64\nstatus\nwasi" : "register\nstatus\nwasi");
			for (const [prog, out] of [["/tmp/s64", "x86-64 ok\n"], ["/tmp/s32", "i386 ok\n"]]) {
				const r = await vm.exec(prog!, [], EXEC);
				assert.deepEqual([r.exitCode, r.stdout], [7, out], r.stderr);
			}
			// No network: as the user (through sudo) and as root, the message and nothing installed.
			for (const [prog, arch, user] of [["/tmp/d64", "x86_64", undefined], ["/tmp/d32", "i386", "root"]]) {
				const r = await vm.exec(prog!, [], { ...EXEC, user });
				assert.equal(r.exitCode, 126, r.stderr);
				assert.match(r.stderr, new RegExp(`^${prog}: ${arch} program, needs the .* with a network\\n$`));
			}
			assert.equal(await sh(vm, name === "alpine" ? "ls -d /usr/lib/kw-x86_64 /usr/lib/kw-i386 2>/dev/null | wc -l" : "dpkg --print-foreign-architectures | wc -l"), "0");
			// An install that leaves the stand-in in place: no rerun, so no loop.
			const script = "/usr/lib/kw/x86/install";
			await asRoot(vm, `cp ${script} /tmp/install.orig && printf '%s\\n' '#!/bin/sh' 'echo "$(id -u) $*" >>/tmp/x86.log' 'exit 0' > ${script}`);
			const loop = await vm.exec("/tmp/d64", [], EXEC);
			assert.equal(loop.exitCode, 126);
			assert.match(loop.stderr, /^\/tmp\/d64: kw-x86-ld: the install left the stand-in loader in place: \/lib64\/ld-linux-x86-64\.so\.2\n$/);
			// One that replaces the loader (as root: the script runs with the caller's ids): the
			// program runs again, through the new one.
			await asRoot(vm, `printf '%s\\n' '#!/bin/sh' 'echo "$(id -u) $*" >>/tmp/x86.log' 'ln -sfn /tmp/fake-ld /lib64/ld-linux-x86-64.so.2' > ${script}`);
			const rerun = await vm.exec("/tmp/d64", [], { ...EXEC, user: "root" });
			assert.deepEqual([rerun.exitCode, rerun.stdout, rerun.stderr], [3, "fake loader\n", ""]);
			assert.equal(await sh(vm, "cat /tmp/x86.log"), "1000 x86_64 /tmp/d64\n0 x86_64 /tmp/d64");
			await asRoot(vm, `cat /tmp/install.orig > ${script} && ln -sfn /usr/lib/kw/x86/ld-x86_64 /lib64/ld-linux-x86-64.so.2`);
			await poweroff(vm);
		});

		test("the image file is unchanged", () => {
			assert.equal(sha(img!.file), img!.sha);
			assert.ok(!existsSync(`${img!.file}.kwsnap`), "no snapshot sidecar for a read-only image");
		});
	});
}

test("openDistroDisk({ sha256 }): the hash is the snapshot's stamp, so the same image at another path restores and another image does not", async () => {
	// The first 64 KiB are all DistroDisk.open() reads: an erofs superblock labelled kwroot.
	const img = new Uint8Array(65536);
	new DataView(img.buffer).setUint32(1024, 0xe0f5e1e2, true);
	img.set(new TextEncoder().encode("kwroot"), 1024 + 64);
	const [a, b, c] = ["a", "b", "c"].map((n) => path.join(tmp, `sha-${n}.erofs`)) as [string, string, string];
	writeFileSync(a, img);
	writeFileSync(b, img);
	utimesSync(b, 1, 1); // another mtime: without the hash, another stamp
	img[1024 + 48] = 1; // another uuid: another image
	writeFileSync(c, img);
	const saved = await openDistroDisk(a, { sha256: sha(a) });
	const state = [saved.snapshotState()];
	assert.equal(state[0]!.stamp, `sha256=${sha(a)}`);
	const disks = [await openDistroDisk(b, { sha256: sha(b) }), await openDistroDisk(b), await openDistroDisk(c, { sha256: sha(c) })];
	try {
		assert.equal(snapshotDiskMismatch(state, [disks[0]!]), null);
		assert.match(snapshotDiskMismatch(state, [disks[1]!]) ?? "", /the snapshot knows this image by its SHA-256 \(\w{64}\): give that as the distro's sha256/);
		assert.match(snapshotDiskMismatch(state, [disks[2]!]) ?? "", /is not the disk of the snapshot/);
		await assert.rejects(openDistroDisk(b, { sha256: sha(b).toUpperCase() }), /sha256 must be 64 lowercase hex digits/);
	} finally {
		for (const d of [saved, ...disks]) d.close();
	}
});

test("a distro snapshot taken on a file restores over HTTP when both sides give the image's sha256 (issue #125)", async () => {
	const img = new Uint8Array(65536);
	new DataView(img.buffer).setUint32(1024, 0xe0f5e1e2, true);
	img.set(new TextEncoder().encode("kwroot"), 1024 + 64);
	img[1024 + 48] = 2;
	const file = path.join(tmp, "sha-http.erofs");
	writeFileSync(file, img);
	const hash = sha(file);
	// A Range server with an ETag of its own, as a CDN serves the image.
	const server = http.createServer((req, res) => {
		const m = /^bytes=(\d+)-(\d+)$/.exec(req.headers.range ?? "");
		const head = { "accept-ranges": "bytes", etag: '"cdn-1"' };
		if (!m) { res.writeHead(200, { ...head, "content-length": img.length }); res.end(img); return; }
		const start = Number(m[1]), end = Math.min(img.length - 1, Number(m[2]));
		res.writeHead(206, { ...head, "content-range": `bytes ${start}-${end}/${img.length}`, "content-length": end - start + 1 });
		res.end(img.subarray(start, end + 1));
	});
	await new Promise<void>((r) => server.listen(0, "127.0.0.1", r));
	const url = `http://127.0.0.1:${(server.address() as { port: number }).port}/sha-http.erofs`;
	const disks: { close(): void }[] = [];
	try {
		const plain = await openDistroDisk(file), hashed = await openDistroDisk(file, { sha256: hash });
		disks.push(plain, hashed);
		const overHttp = await openDistroDisk(url, { prefetch: false }), overHttpHashed = await openDistroDisk(url, { prefetch: false, sha256: hash });
		disks.push(overHttp, overHttpHashed);
		// Without the hash the stamps are the file's and the URL's: refused, with a message that says why.
		assert.match(snapshotDiskMismatch([plain.snapshotState()], [overHttp]) ?? "",
			/was changed by another program after the snapshot .*, or it is the same image from another file or URL/);
		assert.equal(snapshotDiskMismatch([hashed.snapshotState()], [overHttpHashed]), null);
		assert.match(snapshotDiskMismatch([plain.snapshotState()], [overHttpHashed]) ?? "", /was given a SHA-256, but the snapshot knows this image by its source/);
		const other = await openDistroDisk(url, { prefetch: false, sha256: "0".repeat(64) });
		disks.push(other);
		assert.match(snapshotDiskMismatch([hashed.snapshotState()], [other]) ?? "", new RegExp(`was given the SHA-256 0{64}, the snapshot's image has ${hash}`));
	} finally {
		for (const d of disks) d.close();
		server.closeAllConnections();
		await new Promise<void>((r) => server.close(() => r()));
	}
});
