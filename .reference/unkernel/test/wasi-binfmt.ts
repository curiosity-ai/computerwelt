// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// Prototype check of WASI programs run by the guest on the host's wasm
// engine (guest/src/kwwasi.c, js/core/wasi-exec.ts), on Alpine. Builds
// kwwasi and the test programs in test/wasi/ with zig (aarch64-linux-musl
// and wasm32-wasi; threads.zig with zig build-exe), mounts them in the guest, copies kwwasi to /usr/lib/kw,
// registers it with the guest's binfmt_misc (the kw layer does that at
// boot), and runs the programs by path.
//
//   node test/wasi-binfmt.ts [--worker] [--messages]
//   --messages                      requests as messages and JSPI (the fallback),
//                                   not through a SharedArrayBuffer
//   UNKERNEL_TEST_KERNEL=path ...   another bundle instead of the bundled kernel
//   UNKERNEL_TEST_DISTRO_DIR=dir    where alpine.erofs is (default vendor/build/distro)
//   UNKERNEL_TEST_CPUS=n ...        CPUs for an SMP kernel (implies a worker)
//
// Exit 0 when every check passes. It checks argv[0], paths against the cwd
// and "/" (KWWASI_CWD), file-system calls (fd_readdir's cookies, errors,
// fd_allocate, fd_fdstat_set_flags, the umask), the clocks (the guest's
// realtime and monotonic, CPU time, unknown clocks), preview 0 calls, sockets (KWWASI_TCPLISTEN's and
// ones inherited from busybox nc), wasi-threads (file I/O in several
// threads, one blocked on stdin beside them, proc_exit and a trap in a
// thread, deep recursion, kills; on --messages a clean refusal), the POSIX module's processes (posix.c:
// identity, spawn, exec, wait, kill, sessions, signals, pipes, uids, inherited
// descriptors, limits, CPU times, what is refused;
// posix-threads.zig; preopen.zig: zig's own search for "/"; fork.c, fork-threads.zig and fork-callback.wat, which need Binaryen's wasm-opt), what two of its rules say together (posix-edge.c), its files (posix-fs.c: modes, owners, paths, the
// umask, file systems, FIFOs, open, names, locks; posix-fs-child.c: what children and signals do to those), its descriptors (posix-fd.c: poll, owners, what WASI's calls do with them), its ipc (posix-ipc.c, posix-ipc-threads.zig), its terminals (posix-tty.c, posix-tty-jobs.c, on
// pty.c's terminals, their own and a serial port, beside stty), its sockets (posix-socket.c), the Linux module (linux.c: sockets, the cwd, what is
// refused; linux-io.c: messages with descriptors, epoll, eventfd, timerfd,
// file locks, urgent data, listeners; linux-alone.c: without the POSIX module) and an embedder's import
// module (extra.c), names that every JavaScript object has (names.c), what the POSIX module says it has and what a program
// gets that imports more, or a POSIX module that is not there (has.c), and that a module is sent only
// when the host has not compiled it for that file (rewrites in the guest
// and on the host). Each program runs in a worker of its own:
// it checks that the guest and its console go on while one computes, the
// server's busy time (stats.busyMs: one thread computing, none waiting for
// its stdin, small requests while the guest computes as much as their worker uses the CPU), that a kill ends the worker at once, and two programs at a
// time. It prints the time of a compute loop as wasm on the host (cold, then with the compiled
// module cached) and as aarch64 in the guest, how fast a small program
// starts with and without idle workers, a 16 MiB copy through kwwasi and
// what one small request costs.
// With one CPU it also saves a snapshot with programs running (one
// computing, one waiting for its stdin, one blocked writing to a full pipe,
// and on the shared path one with two threads computing),
// stops, resumes it and checks that kwwasi tells them they are gone. A host
// that parks the guest while a program, a thread or a forked child connects sees it connect again. A host
// of its own on kwwasi's port, and guests of its own, check kwwasi's side of the protocol's ends.
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, renameSync, rmSync, statSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { createKernel, decodeVsockHeader, FakeSerialBackend, KernelInstance, nodeFs, serveWasiPrograms, type VsockConnection } from "../js/node.ts";
import { serveWasiProgramsWith } from "../js/core/wasi-exec.ts";
import { Enc, HOST_FUNCTIONS, HOST_NAMES, WASI_PROTOCOL_VERSION, wasiErrno, type WasiProgramEndpoint } from "../js/core/wasi-program.ts";
import { spawnNodeWasi } from "../js/node/wasi.ts";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const worker = process.argv.includes("--worker");
const messages = process.argv.includes("--messages");
const kernel = process.env.UNKERNEL_TEST_KERNEL ? path.resolve(process.env.UNKERNEL_TEST_KERNEL) : undefined;
const distro = path.join(path.resolve(process.env.UNKERNEL_TEST_DISTRO_DIR ?? path.join(root, "vendor/build/distro")), "alpine.erofs");
if (!existsSync(distro)) {
	console.log(`FAIL: no ${distro} (kernel/build.sh distro alpine)`);
	process.exit(1);
}
const cpus = Number(process.env.UNKERNEL_TEST_CPUS) || undefined;
const zig = process.env.ZIG ?? "zig";

const dir = mkdtempSync(path.join(tmpdir(), "kwwasi-"));
const cc = (target: string, src: string, out: string, flags: string[] = []) =>
	execFileSync(zig, ["cc", "-target", target, "-O2", "-s", ...(target.startsWith("aarch64") ? ["-mcpu=generic", "-static"] : []), ...flags, "-o", path.join(dir, out), src]);
cc("aarch64-linux-musl", path.join(root, "guest/src/kwwasi.c"), "kwwasi");
for (const t of ["hello", "cat", "ls", "loop", "trap", "calls", "put", "sock", "fs", "clock", "posix", "posix-more", "posix-edge", "posix-fs", "posix-fs-child", "posix-ipc", "posix-tty", "posix-tty-jobs", "posix-socket", "linux", "linux-io", "linux-alone", "extra", "has", "names"]) cc("wasm32-wasi", path.join(root, "test/wasi", `${t}.c`), `${t}.wasm`);
cc("wasm32-wasi", path.join(root, "test/wasi/posix-fd.c"), "posix-fd.wasm");
for (const [f, module] of [["no-wasi", "wasi_snapshot_preview1"], ["no-linux", "linux_v0"], ["no-module", "other_proc_v0"], ["no-version", "posix"], ["no-posix", "posix_none_v9"], ["no-section", "posix_proc_v0"]])
	cc("wasm32-wasi", path.join(root, "test/wasi/has.c"), `${f}.wasm`, [`-DOTHER="${module}"`]);
/** Modules that import `spawn` of posix_v0, and of one that nobody has, as a global. */
const str = (s: string) => [s.length, ...Buffer.from(s)], section = (id: number, ...b: number[]) => [id, b.length, ...b];
for (const [f, module] of [["no-global", "posix_v0"], ["no-global9", "posix_none_v9"]]) writeFileSync(path.join(dir, `${f}.wasm`), Uint8Array.from([0, 0x61, 0x73, 0x6d, 1, 0, 0, 0, ...section(1, 1, 0x60, 0, 0), ...section(2, 1, ...str(module!), ...str("spawn"), 3, 0x7f, 0),
	...section(3, 1, 0), ...section(7, 1, ...str("_start"), 0, 0), ...section(10, 1, 2, 0, 0x0b)]));
cc("wasm32-wasi", path.join(root, "test/wasi/posix-socket.c"), "posix-socket-linux.wasm", ["-DLINUX"]);
cc("wasm32-wasi", path.join(root, "test/wasi/p0.c"), "p0.wasm", ["-nostdlib", "-fno-builtin"]);
for (const [f, mod] of [["constructor", "constructor"], ["proto", "__proto__"], ["host", "test_host"], ["linux", "linux_v0"]] as const) cc("wasm32-wasi", path.join(root, "test/wasi/names.c"), `names-${f}.wasm`, [`-DMODULE="${mod}"`]);
for (const mod of ["wasi_unstable", "posix_v0", "posix_none_v9"]) cc("wasm32-wasi", path.join(root, "test/wasi/names.c"), `names-${mod}.wasm`, [`-DFROM="${mod}"`]);
// Two modules of the same size that print different things.
for (const v of ["A", "B"]) cc("wasm32-wasi", path.join(root, "test/wasi/ver.c"), `ver${v}.wasm`, [`-DVARIANT="${v}"`]);
assert.equal(statSync(path.join(dir, "verA.wasm")).size, statSync(path.join(dir, "verB.wasm")).size);
cc("aarch64-linux-musl", path.join(root, "test/wasi/loop.c"), "loop.a64");
cc("aarch64-linux-musl", path.join(root, "test/wasi/sockclient.c"), "sockclient");
cc("aarch64-linux-musl", path.join(root, "test/wasi/clock.c"), "clock.a64");
cc("aarch64-linux-musl", path.join(root, "test/wasi/pty.c"), "pty");
// wasi-threads: zig's wasi-libc has no pthreads (its thread stub), so this one is Zig (std.Thread).
for (const t of ["threads", "posix-threads", "posix-ipc-threads", "posix-more-threads"]) execFileSync(zig, ["build-exe", path.join(root, `test/wasi/${t}.zig`), "-target", "wasm32-wasi", "-mcpu=generic+atomics+bulk_memory",
	"-fno-single-threaded", "-O", "ReleaseSmall", "--import-memory", "--shared-memory", "--max-memory=67108864", "--export=wasi_thread_start",
	`-femit-bin=${path.join(dir, `${t}.wasm`)}`], { cwd: dir });

// posix-thread.c, without a C library: for one thread, and for wasi-threads.
{
	const flags = ["-nostdlib", "-fno-builtin", "-mcpu=generic+bulk_memory+exception_handling"], src = path.join(root, "test/wasi/posix-thread.c");
	cc("wasm32-wasi", src, "posix-alone.wasm", [...flags, "-DALONE"]);
	cc("wasm32-wasi", src, "posix-thread.wasm", [...flags, "-matomics", "-Wl,--import-memory,--shared-memory,--max-memory=67108864"]);
}
execFileSync(zig, ["build-exe", path.join(root, "test/wasi/preopen.zig"), "-target", "wasm32-wasi", "-O", "ReleaseSmall", `-femit-bin=${path.join(dir, "preopen.wasm")}`], { cwd: dir });

// Which programs import which of the host's modules: posix*'s checks need no Linux, linux-alone's no other.
for (const [f, want] of [["posix", "posix_v0"], ["posix-more", "posix_v0"], ["posix-more-threads", "posix_v0"], ["posix-fs", "posix_v0"], ["posix-fs-child", "posix_v0"], ["posix-ipc", "posix_v0"], ["posix-threads", "posix_v0"], ["posix-alone", "posix_v0"], ["posix-thread", "posix_v0"], ["posix-tty", "posix_v0"], ["posix-tty-jobs", "posix_v0"], ["posix-socket", "posix_v0"], ["posix-socket-linux", "linux_v0 posix_v0"], ["linux", "linux_v0 posix_v0"], ["linux-alone", "linux_v0"]] as const) {
	const mods = WebAssembly.Module.imports(new WebAssembly.Module(readFileSync(path.join(dir, `${f}.wasm`)))).map((i) => i.module);
	assert.equal([...new Set(mods)].filter((m) => /_v0$/.test(m)).sort().join(" "), want, `${f}.wasm's import modules`);
}

/**
 * What posix.h declares and this host does not have: functions and
 * constants, one to a line. These are not to come: they are what the guest's kernel lacks,
 * whose configuration (kw_defconfig) has no IPv6. Whoever adds one to
 * POSIX_SECTIONS (js/core/wasi-program.ts) deletes its line.
 */
const NOT_YET = `
// sockets
PS_AF_INET6
PS_IPPROTO_IPV6
PS_IPV6_UNICAST_HOPS
PS_IPV6_MULTICAST_IF
PS_IPV6_MULTICAST_HOPS
PS_IPV6_MULTICAST_LOOP
PS_IPV6_JOIN_GROUP
PS_IPV6_LEAVE_GROUP
PS_IPV6_V6ONLY
`.replace(/^\/\/.*$/gm, "").split("\n").filter(Boolean);

// Every function and constant of posix.h is either this host's (HOST_FUNCTIONS and HOST_NAMES, what `has` answers from) or in NOT_YET, and nothing else is.
{
	const text = readFileSync(path.join(root, "test/wasi/posix.h"), "utf8").replace(/\/\*[^]*?\*\//g, "");
	const functions = [...text.matchAll(/POSIX_IMPORT\("(\w+)"\)/g)].map((m) => m[1]!);
	const constants = [...text.replace(/"[^"]*"/g, "").matchAll(/\b(?:P[PFDTHIS]|POSIX)_[A-Z0-9_]+\b(?!\()/g)].map((m) => m[0]).filter((n) => n !== "POSIX_V0_H" && n !== "POSIX_IMPORT");
	const declared = new Set([...functions, ...constants]);
	const has = [...HOST_FUNCTIONS.get("posix_v0")!, ...[...HOST_NAMES.get("posix_v0")!].filter((n) => !n.includes("."))];
	const both = [...has, ...NOT_YET];
	assert.deepEqual(both.filter((n) => !declared.has(n)), [], "names that posix.h does not declare");
	assert.deepEqual([...declared].filter((n) => !both.includes(n)), [], "names of posix.h that are neither in POSIX_SECTIONS nor in NOT_YET");
	assert.deepEqual(both.filter((n, i) => both.indexOf(n) !== i), [], "names that are twice in POSIX_SECTIONS and NOT_YET");
}

// An embedder's import module (serveWasiPrograms' `imports`), for extra.c.
writeFileSync(path.join(dir, "host.mjs"), `export default (ctx) => ({
	add: (a, b) => a + b,
	name(buf, len) {
		const s = new TextEncoder().encode(ctx.name + " tid " + ctx.tid).subarray(0, len);
		new Uint8Array(ctx.memory.buffer).set(s, buf);
		return s.length;
	},
	call: (f) => f(),
});
`);
writeFileSync(path.join(dir, "none9.mjs"), "export default () => ({ no_such_function: (a) => a + 6 });\n");
writeFileSync(path.join(dir, "own.mjs"), "export default () => ({ toString: () => 42 });\n");
writeFileSync(path.join(dir, "class.mjs"), "export default () => new (class { call(f) { return f(); } })();\n");
writeFileSync(path.join(dir, "partial.mjs"), "export default () => ({ add: (a, b) => a + b });\n");

const mounts = () => ({ "/mnt/kw": { fs: nodeFs(dir), readOnly: true } });
const hostLogged: string[] = [];
const hostLog = (m: string) => {
	hostLogged.push(m);
	process.stderr.write(`${m}\n`);
};
/** The other end of the guest's /dev/ttyACM0, a terminal with a line and output that can be stopped (ttyChecks()). */
const line = new FakeSerialBackend({ loopback: false });
const vm = await createKernel({ kernel, distro, worker, cpus, log: () => {}, mounts: mounts(), serial: { ports: 1, attach: [line] } });
// serveWasiPrograms() of js/node.ts, which keeps the workers for their CPU time; with stackSizeMb, which core's has not, that one itself.
const programWorkers: WasiProgramEndpoint[] = [];
const spawn = () => {
	const ep = spawnNodeWasi();
	programWorkers.push(ep);
	return ep;
};
const serve = (v: typeof vm, opts: { idleWorkers?: number; imports?: Record<string, URL>; stackSizeMb?: number } = {}) => {
	const all = { log: hostLog, sharedMemory: !messages, ...opts };
	return opts.stackSizeMb === undefined ? serveWasiProgramsWith(v.vsock!, { ...all, spawn }) : serveWasiPrograms(v.vsock!, all);
};
let wasi = serve(vm);
assert.equal(wasi.shared, !messages);
console.log(`     requests ${wasi.shared ? "through a SharedArrayBuffer" : "as messages (JSPI)"}`);
// As root: the distro images' exec user is uid 1000 (`user`).
const sh = (cmd: string, input?: string) => vm.exec("sh", ["-c", cmd], { input, user: "root" });
const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));
/** Kill the program that /tmp/w/NAME.pid names, and it is gone: an orphan is once the guest's init has waited for it, which it does about once a second. */
const killed = (name: string) => `p=$(cat /tmp/w/${name}.pid); kill -9 $p && for i in $(seq 50); do kill -0 $p 2>/dev/null || exit 0; sleep 0.1; done; exit 1`;
/** Wait until `cond` holds (at most `ms`); the time it took, in ms. */
async function until(cond: () => boolean, ms: number, what: string): Promise<number> {
	const t = performance.now();
	while (!cond()) {
		if (performance.now() - t > ms) throw new Error(`timed out after ${ms} ms waiting for ${what} (stats ${JSON.stringify(wasi.stats)})`);
		await sleep(2);
	}
	return performance.now() - t;
}
/** Serve again, with other options: those of `serve`. */
async function reserve(opts: Parameters<typeof serve>[1] = {}) {
	wasi.close();
	await until(quiet, 2000, "the idle workers to end");
	wasi = serve(vm, opts);
}
/** No program or thread running, no worker but the idle ones, no shared channel served. */
const quiet = () => wasi.stats.running === 0 && wasi.stats.threads === 0 && wasi.stats.workers === wasi.stats.idle && wasi.stats.channels === 0;
let failed = 0;
async function check(name: string, cmd: string, want: { stdout?: string | RegExp; stderr?: RegExp; code: number }, input?: string) {
	const r = await sh(cmd, input);
	try {
		if (typeof want.stdout === "string") assert.equal(r.stdout, want.stdout);
		else if (want.stdout) assert.match(r.stdout, want.stdout);
		if (want.stderr) assert.match(r.stderr, want.stderr);
		assert.equal(r.exitCode, want.code);
		console.log(`ok   ${name}`);
	} catch (e) {
		failed++;
		console.log(`FAIL ${name}: ${(e as Error).message}\n  stdout: ${JSON.stringify(r.stdout)}\n  stderr: ${JSON.stringify(r.stderr)}\n  exit: ${r.exitCode}`);
	}
}

try {
	const setup = await sh(`set -e
		install -m 755 /mnt/kw/kwwasi /usr/lib/kw/kwwasi
		d=/proc/sys/fs/binfmt_misc
		[ -e $d/wasi ] || printf '%s\\n' ':wasi:M::\\x00asm\\x01\\x00\\x00\\x00::/usr/lib/kw/kwwasi:P' > $d/register || :
		mkdir -p /root/work/sub /tmp/w /root/bin
		cp /mnt/kw/*.wasm /mnt/kw/loop.a64 /mnt/kw/sockclient /mnt/kw/clock.a64 /mnt/kw/pty /root/work/ && chmod 755 /root/work/*.wasm /root/work/*.a64 /root/work/sockclient /root/work/pty
		cp /root/work/hello.wasm /root/bin/ && ln -s /root/work/hello.wasm /root/bin/hello-link
		echo "file in work dir" > /root/work/sub/data.txt
		cat /proc/sys/fs/binfmt_misc/wasi`);
	assert.match(setup.stdout, /interpreter \/usr\/lib\/kw\/kwwasi/, setup.stderr);

	await check("argv, env, exit status", "cd /root/work && KW_GREETING=hola ./hello.wasm one 'two words'",
		{ stdout: "argv[0]=./hello.wasm\nargv[1]=one\nargv[2]=two words\nKW_GREETING=hola\ngetcwd=/\n", code: 43 });
	// argv[0] as given, except a name found through $PATH: then the path exec ran (a symlink's own name).
	await check("argv[0] by ./, absolute path, $PATH and a $PATH symlink",
		"cd /root/work && { ./hello.wasm; /root/work/hello.wasm; PATH=/root/bin:$PATH hello.wasm; PATH=/root/bin:$PATH hello-link; cd /root/bin && ./hello-link; } | grep '^argv'",
		{ stdout: "argv[0]=./hello.wasm\nargv[0]=/root/work/hello.wasm\nargv[0]=/root/bin/hello.wasm\nargv[0]=/root/bin/hello-link\nargv[0]=./hello-link\n", code: 0 });
	// Any other one is the parent's own, as given.
	await check("argv[0] that a parent chose", "cd /root/work && { (exec -a other ./hello.wasm); (exec -a -hello.wasm ./hello.wasm); (exec -a x/hello.wasm ./hello.wasm); } | grep '^argv'",
		{ stdout: "argv[0]=other\nargv[0]=-hello.wasm\nargv[0]=x/hello.wasm\n", code: 0 });
	await check("stdin from a pipe", "cd /root/work && echo hi | ./cat.wasm", { stdout: "hi\n", code: 0 });
	await check("stdin from the host", "/root/work/cat.wasm", { stdout: "from the host\n", code: 0 }, "from the host\n");
	await check("stdout redirected to a file", "cd /root/work && ./cat.wasm /etc/alpine-release > /tmp/w/out && cat /tmp/w/out",
		{ stdout: /^\d+\.\d+\.\d+\n$/, code: 0 });
	await check("absolute path in a non-root cwd", "cd /root/work/sub && ../cat.wasm /etc/hostname", { stdout: /\S/, code: 0 });
	await check("relative path in a non-root cwd", "cd /root/work && ./cat.wasm sub/data.txt", { stdout: "file in work dir\n", code: 0 });
	await check("relative path, cwd one deeper", "cd /root/work/sub && ../cat.wasm data.txt", { stdout: "file in work dir\n", code: 0 });
	await check("relative path in /", "cd / && /root/work/cat.wasm root/work/sub/data.txt", { stdout: "file in work dir\n", code: 0 });
	await check("missing file", "cd /root/work && ./cat.wasm nope", { stderr: /nope: No such file or directory/, code: 1 });
	await check("readdir and stat", "cd /root/work/sub && ../ls.wasm", { stdout: /^\. dir \d+\n\.\. dir \d+\ndata\.txt file 17\n$/, code: 0 });
	await check("pipeline of two programs", "/root/work/cat.wasm /etc/os-release | /root/work/cat.wasm | cmp - /etc/os-release", { code: 0 });
	await check("the caller's credentials", "cp /root/work/cat.wasm /tmp/w/ && su nobody -s /bin/sh -c '/tmp/w/cat.wasm /etc/shadow'",
		{ stderr: /\/etc\/shadow: Permission denied/, code: 1 });
	await check("a cwd the caller may not search",
		"mkdir -p /tmp/w/priv/sub && echo x > /tmp/w/priv/sub/f && chmod 700 /tmp/w/priv && cd /tmp/w/priv && su nobody -s /bin/sh -c '/tmp/w/cat.wasm sub/f'",
		{ stderr: /sub\/f: Permission denied/, code: 1 });
	await cwdChecks();
	await parkedConnect("a program parked while it connects to the host connects again", 0, "/root/work/names.wasm", { stdout: "52 52 52 52\n", stderr: /^$/, code: 0 });
	await fsChecks();
	await moduleChecks();
	await clockChecks();
	await check("preview 0 (wasi_unstable): fd_seek's whence, filestat, poll_oneoff", "cd / && /root/work/p0.wasm", { stdout: "p0 ok\n", code: 0 });
	await check("WASI functions no host has, named as Object.prototype's: ENOSYS", "/root/work/names.wasm", { stdout: "52 52 52 52\n", code: 0 });
	for (const mod of ["wasi_unstable", "posix_v0", "posix_none_v9"]) await check(`... of ${mod}`, `/root/work/names-${mod}.wasm`, { stdout: "52 52 52 52\n", code: 0 });
	await check("... of the Linux module: exit 126", "/root/work/names-linux.wasm", { stdout: "", stderr: /: imports linux_v0\.toString; only /, code: 126 });
	await socketChecks();
	await threadChecks();
	await posixChecks();
	await forkChecks();
	await posixThreadChecks();
	await posixMoreChecks();
	await posixFsChecks();
	await posixFdChecks();
	await posixIpcChecks();
	await ttyChecks();
	await posixSocketChecks();
	await linuxChecks();
	await hasChecks();
	await importChecks();
	await check("trap", "/root/work/trap.wasm", { stdout: "before trap\n", stderr: /wasm trap: unreachable/, code: 134 });
	await check("not a module", "printf '\\0asm\\1\\0\\0\\0xx' > /tmp/w/bad.wasm && chmod +x /tmp/w/bad.wasm && /tmp/w/bad.wasm",
		{ stderr: /not a valid WebAssembly module/, code: 126 });
	// A module with a 64-bit memory of its own and an empty _start.
	await check("a wasm64 module is refused", "printf '\\0asm\\1\\0\\0\\0\\1\\4\\1\\140\\0\\0\\3\\2\\1\\0\\5\\3\\1\\4\\1\\7\\12\\1\\6_start\\0\\0\\12\\4\\1\\2\\0\\13' > /tmp/w/m64.wasm && " +
		"chmod +x /tmp/w/m64.wasm && /tmp/w/m64.wasm", { stdout: "", stderr: /a wasm64 module \(64-bit memory\)/, code: 126 });
	await check("killed while waiting for stdin", "(sleep 2; echo) | timeout -s INT 0.5 /root/work/cat.wasm", { code: 130 });
	await check("SIGKILL while waiting for stdin",
		"mkfifo /tmp/w/in && { sleep 3 > /tmp/w/in & } && timeout -s KILL 0.5 /root/work/cat.wasm < /tmp/w/in; rc=$?; kill $! 2>/dev/null; rm /tmp/w/in; exit $rc",
		{ code: 137 });
	console.log(`ok   its worker gone ${(await until(quiet, 2000, "the killed program's worker to end")).toFixed(0)} ms after the guest saw it exit`);
	await check("many small requests", "/root/work/calls.wasm write 1000 | wc -c", { stdout: "1000\n", code: 0 });
	await check("small preads and stats", "/root/work/calls.wasm pread 100 /etc/hostname && /root/work/calls.wasm stat 100 /etc/hostname", { code: 0 });
	await check("large reads and writes", "head -c 3000000 /dev/urandom > /tmp/w/big && /root/work/calls.wasm copy 4000000 < /tmp/w/big | cmp - /tmp/w/big", { code: 0 });
	await check("large reads and writes of regular files",
		"/root/work/calls.wasm copy 4000000 < /tmp/w/big > /tmp/w/big.out && cmp /tmp/w/big /tmp/w/big.out && rm /tmp/w/big /tmp/w/big.out", { code: 0 });
	await check("small reads of a regular file, each after a seek", "/root/work/calls.wasm reread 200 /etc/hostname", { code: 0 });
	await check("nonblocking stdin, an empty pipe: EAGAIN", "sleep 0.3 | /root/work/calls.wasm nbread", { stdout: "EAGAIN\n", code: 0 });
	await check("nonblocking stdin, a pipe with data", "printf hi | { sleep 0.3; /root/work/calls.wasm nbread; }", { stdout: "read 2\n", code: 0 });
	await check("nonblocking stdin, a tty: EAGAIN", "/root/work/calls.wasm nbread < /dev/console", { stdout: "EAGAIN\n", code: 0 });
	await check("kwwasi's own descriptors are EBADF in every call", "cd / && timeout -s KILL 10 /root/work/calls.wasm own", { stdout: "own ok\n", code: 0 });
	await check("SIGPIPE", "/root/work/cat.wasm /dev/zero | head -c 100000 | wc -c", { stdout: "100000\n", code: 0 });
	await until(quiet, 2000, "no program and no busy worker");
	console.log(`ok   instances dropped (stats ${JSON.stringify(wasi.stats)})`);
	await fakeHostChecks();
	await fakeGuestChecks();

	const secs = async (cmd: string, code = 0) => {
		const t = performance.now();
		const r = await sh(cmd);
		assert.equal(r.exitCode, code, r.stderr);
		return (performance.now() - t) / 1000;
	};
	// While a program computes (no WASI calls), the guest and its console go on.
	const console0 = { text: "" };
	const unsubscribe = vm.onOutput((b) => (console0.text += new TextDecoder().decode(b)));
	const marker = async (n: number) => {
		const t = performance.now();
		await sh(`echo kw-marker-${n} > /dev/console`);
		await until(() => console0.text.includes(`kw-marker-${n}`), 20000, `console marker ${n}`);
		return (performance.now() - t) / 1000;
	};
	const idleSleep = await secs("sleep 0.5"), idleMarker = await marker(1);
	await check("a program computing in the background", "/root/work/loop.wasm 100000000000 >/dev/null 2>&1 & echo $! > /tmp/w/bg.pid", { code: 0 });
	await until(() => wasi.stats.running === 1, 5000, "the background program");
	await sleep(300); // well into the loop
	const busySleep = await secs("sleep 0.5"), busyMarker = await marker(2);
	unsubscribe();
	console.log(`     sleep 0.5 took ${idleSleep.toFixed(2)} s idle, ${busySleep.toFixed(2)} s next to the loop; console marker ${(idleMarker * 1000).toFixed(0)} ms idle, ${(busyMarker * 1000).toFixed(0)} ms next to the loop`);
	if (busySleep < idleSleep + 0.3 && busyMarker < idleMarker + 0.3) console.log("ok   the guest and its console go on while a program computes");
	else {
		failed++;
		console.log("FAIL the guest or its console stalled while a program computed");
	}
	// stats.busyMs (the page's CPU figure counts it: the guest's /proc/stat sees kwwasi asleep): a computing program
	// is one thread running, one waiting for its stdin none, one making small requests what its worker uses, and nothing runs once they are gone.
	const busyRate = async (ms: number) => {
		const t = performance.now(), b = wasi.stats.busyMs; // this order, and the reverse after: a stall between the reads cannot inflate the rate
		await sleep(ms);
		const b1 = wasi.stats.busyMs;
		return (b1 - b) / (performance.now() - t);
	};
	const busyChecks: [string, number, (r: number) => boolean][] = [["computing", await busyRate(1000), (r) => r > 0.9 && r < 1.05]];
	await check("kill -9 of a computing program", killed("bg"), { code: 0 });
	console.log(`ok   its worker gone ${(await until(quiet, 2000, "the killed program's worker to end")).toFixed(0)} ms after the guest saw it die`);
	busyChecks.push(["none running", await busyRate(300), (r) => r === 0]);
	// Measured once it made its first request: before, its worker starts (a new one: the kill ended the idle ones), which counts.
	const asked = wasi.stats.requests;
	await sh("{ sleep 4 | /root/work/cat.wasm; } >/dev/null 2>&1 &");
	await until(() => wasi.stats.running === 1 && wasi.stats.requests > asked, 5000, "the program reading its stdin");
	await sleep(200);
	busyChecks.push(["waiting for its stdin", await busyRate(1000), (r) => r < 0.05]);
	await until(quiet, 5000, "the stdin reader to end");
	// One that only makes small requests while the guest keeps its CPU (inline, also the owner's thread) busy: its
	// requests take long, and it waits through them (its worker counts its waits; this side sees each request late).
	// What it does not wait is the spin before each wait (SPIN_MS, 0.2 ms), which burns the CPU: next to nothing inline
	// (a reply takes 40 ms), but most of the time in worker mode, where a reply comes at the guest's next slice end,
	// after about 0.22 ms. So the measure is the CPU time its worker used meanwhile (0 without worker.cpuUsage(), Node before 24.6).
	const workersCpu = async () => { // ms, of those alive
		const us = await Promise.all(programWorkers.map((ep) => ep.cpuUsage?.().catch(() => 0) ?? 0));
		return us.reduce((a, b) => a + b, 0) / 1000;
	};
	await sh("{ while :; do :; done; } >/dev/null 2>&1 & echo $! > /tmp/w/spin.pid");
	const asked2 = wasi.stats.requests;
	await sh("/root/work/calls.wasm write 100000000 >/dev/null 2>&1 & echo $! > /tmp/w/calls.pid");
	await until(() => wasi.stats.running === 1 && wasi.stats.requests > asked2 + 5, 10000, "the program making requests");
	const cpuT = performance.now(), cpu0 = await workersCpu();
	const requesting = await busyRate(3000);
	const cpu = (await workersCpu() - cpu0) / (performance.now() - cpuT);
	busyChecks.push([`small requests while the guest computes (its worker's CPU time: ${cpu.toFixed(3)})`, requesting, (r) => r > cpu - 0.1 && r < cpu + 0.15]);
	await sh("kill $(cat /tmp/w/calls.pid) $(cat /tmp/w/spin.pid)");
	await until(quiet, 5000, "the requesting program to end");
	for (const [what, r, ok] of busyChecks) {
		if (ok(r)) console.log(`ok   busyMs, ${what}: ${r.toFixed(3)} of a thread`);
		else {
			failed++;
			console.log(`FAIL busyMs, ${what}: ${r.toFixed(3)} of a thread`);
		}
	}

	// Killed in the middle of a computation: the status, and the worker ends at once.
	for (const [sig, code] of [["INT", 130], ["KILL", 137]] as const) {
		await check(`SIG${sig} mid-compute`, `timeout -s ${sig} 1 /root/work/loop.wasm 100000000000; exit $?`, { code });
		console.log(`ok   its worker gone ${(await until(quiet, 2000, "the killed program's worker to end")).toFixed(0)} ms after the guest saw it exit`);
	}

	// Two at a time: each in its own worker, same answers as one alone.
	const one = await sh("/root/work/loop.wasm 300000000");
	let most = 0;
	const watch = setInterval(() => (most = Math.max(most, wasi.stats.running)), 5);
	const t2 = performance.now();
	await check("two programs at a time", "/root/work/loop.wasm 300000000 > /tmp/w/a & /root/work/loop.wasm 300000000 > /tmp/w/b & wait; cat /tmp/w/a /tmp/w/b",
		{ stdout: one.stdout + one.stdout, code: 0 });
	const both = (performance.now() - t2) / 1000;
	clearInterval(watch);
	console.log(`     3e8 rounds: ${(await secs("/root/work/loop.wasm 300000000 >/dev/null")).toFixed(2)} s alone, two at a time ${both.toFixed(2)} s (most running at once: ${most})`);
	await until(quiet, 2000, "no busy worker");

	const time = async (cmd: string) => (await secs(cmd)).toFixed(2);
	// loop.wasm with an empty custom section added: another module, not compiled yet, so its first run is cold.
	await sh("cp /root/work/loop.wasm /tmp/w/loop2.wasm && printf '\\000\\004\\003kwx' >> /tmp/w/loop2.wasm");
	console.log(`loop 1e9: wasm cold ${await time("/tmp/w/loop2.wasm 1000000000")} s, wasm cached ${await time("/tmp/w/loop2.wasm 1000000000")} s, aarch64 ${await time("/root/work/loop.a64 1000000000")} s`);
	const hellos = "for i in $(seq 20); do /root/work/hello.wasm >/dev/null; done; true";
	const hello = await time(hellos);
	await sh("head -c 16777216 /dev/urandom > /tmp/w/z16");
	const req0 = wasi.stats.requests;
	const copy = await time("/root/work/cat.wasm /tmp/w/z16 > /tmp/w/z16.out");
	const reqs = wasi.stats.requests - req0;
	await check("16 MiB copied intact", "cmp /tmp/w/z16 /tmp/w/z16.out && rm /tmp/w/z16.out", { code: 0 });
	console.log(`16 MiB cat.wasm copy: ${copy} s (${reqs} requests to kwwasi; exec() of true takes ${((await secs("true")) * 1000).toFixed(1)} ms)`);
	const small = await secs("/root/work/calls.wasm pread 10000 /etc/hostname");
	console.log(`10000 16-byte preads: ${small.toFixed(2)} s (${(small * 100).toFixed(0)} us per request)`);
	// The same without idle workers: a new worker for every program.
	wasi.close();
	await until(quiet, 2000, "the idle workers to end");
	wasi = serve(vm, { idleWorkers: 0 });
	console.log(`20 x hello.wasm: ${hello} s with idle workers, ${await time(hellos)} s with a new worker each`);
	await until(quiet, 2000, "every worker to end");
	console.log(`ok   no worker left (stats ${JSON.stringify(wasi.stats)})`);

	if (!cpus) await snapshotCheck();
	else console.log("skip snapshot (an SMP kernel has none: KW_PARK needs !SMP)");
} finally {
	await vm.stop();
	rmSync(dir, { recursive: true, force: true });
}

/**
 * check() with the guest parked every 20 ms, as each snapshot does once, which ends a connect() with EINTR (guest/src/kwconnect.h):
 * kwwasi's connection after the first `skip` is held until it asks for another, and then the host gets both.
 */
async function parkedConnect(name: string, skip: number, cmd: string, want: Parameters<typeof check>[2]) {
	if (!(vm instanceof KernelInstance)) return console.log(`skip ${name}: the kernel is in a worker`);
	const dev = vm.kernel.vsock, onPacket = dev.onPacket!, held: Uint8Array[] = [];
	let seen = 0;
	dev.onPacket = (pkt) => {
		const h = decodeVsockHeader(pkt);
		if (h.op !== 1 /* REQUEST */ || h.dstPort !== 1021 || seen++ < skip) return onPacket(pkt);
		if (held.push(pkt) < 2) return;
		dev.onPacket = onPacket;
		for (const p of held) onPacket(p);
	};
	const parks = sh("rm -f /tmp/enough; while [ ! -e /tmp/enough ]; do echo 1 > /proc/kwpark; usleep 20000; done");
	try {
		await check(name, cmd, want);
		assert.equal(held.length, 2, "interrupted, then asked again");
	} finally {
		dev.onPacket = onPacket;
		await sh("touch /tmp/enough");
		await parks;
	}
}

/**
 * A WASI program has no cwd (wasi-libc's is "/"), so "/etc/x" and "etc/x"
 * reach kwwasi alike; it resolves each by what exists (kwwasi.c, resolve()).
 */
async function cwdChecks() {
	const host = (await sh("cat /etc/hostname")).stdout;
	await sh(`mkdir -p /tmp/w/col/etc /tmp/w/col/lib /tmp/w/half/etc && echo fake-hostname > /tmp/w/col/etc/hostname
		echo mine > /tmp/w/col/lib/x && echo other > /tmp/w/half/etc/other && cat /etc/hostname /etc/hostname > /tmp/w/hh`);
	const warning = (p: string, used: string) =>
		new RegExp(`^kwwasi: warning: "${p}" may mean \\./${p} or /${p} \\(a WASI program cannot say which\\); used ${used}\\. KWWASI_CWD=auto, root, cwd or off chooses and silences this\n`);
	await check("cwd and / both have the file: the cwd's, one warning", "cd /tmp/w/col && /root/work/cat.wasm /etc/hostname etc/hostname",
		{ stdout: "fake-hostname\nfake-hostname\n", stderr: new RegExp(`${warning("etc/hostname", "\\./etc/hostname").source}$`), code: 0 });
	await check("KWWASI_CWD=auto: the same, no warning", "cd /tmp/w/col && KWWASI_CWD=auto /root/work/cat.wasm /etc/hostname",
		{ stdout: "fake-hostname\n", stderr: /^$/, code: 0 });
	await check("KWWASI_CWD=root: such a collision goes to /", "cd /tmp/w/col && KWWASI_CWD=root /root/work/cat.wasm /etc/hostname",
		{ stdout: host, stderr: /^$/, code: 0 });
	await check("KWWASI_CWD=cwd: no guessing, every path the cwd's", "cd /tmp/w/half && KWWASI_CWD=cwd /root/work/cat.wasm etc/other && " +
		"! KWWASI_CWD=cwd /root/work/cat.wasm etc/hostname 2>/dev/null && cd /tmp/w/col && KWWASI_CWD=cwd /root/work/cat.wasm etc/hostname",
		{ stdout: "other\nfake-hostname\n", stderr: /^$/, code: 0 });
	await check("KWWASI_CWD=off: every path from /", "cd /tmp/w/col && KWWASI_CWD=off /root/work/cat.wasm /etc/hostname etc/hostname | cmp - /tmp/w/hh",
		{ stderr: /^$/, code: 0 });
	await check("cwd and / both have the first component: where the file is", "cd /tmp/w/half && /root/work/cat.wasm etc/other /etc/hostname",
		{ stdout: `other\n${host}`, stderr: warning("etc/other", "\\./etc/other"), code: 0 });
	await check("relative under a name / has too", "cd /tmp/w/col && /root/work/cat.wasm lib/x", { stdout: "mine\n", stderr: warning("lib/x", "\\./lib/x"), code: 0 });
	await check("./ from a program without chdir(): the cwd's", "cd /tmp/w/col && /root/work/cat.wasm ./etc/hostname", { stdout: "fake-hostname\n", stderr: /^$/, code: 0 });
	await check("new files and directories go to the cwd",
		"cd /tmp/w/col && /root/work/put.wasm newf hi && /root/work/put.wasm -d out && /root/work/put.wasm out/f there && cat newf out/f",
		{ stdout: "hi\nthere\n", stderr: /^$/, code: 0 });
	await check("a new entry named like one in /: that one, and a warning", "cd /tmp/w/col && /root/work/put.wasm -d tmp",
		{ stderr: new RegExp(`${warning("tmp", "/tmp").source}put\\.wasm: mkdir tmp: File exists\n$`), code: 1 });
	await check("the cwd is /", "cd / && /root/work/cat.wasm etc/hostname /etc/hostname | cmp - /tmp/w/hh", { stderr: /^$/, code: 0 });
	await check("absolute paths from a cwd the caller may not search", "cd /tmp/w/priv && su nobody -s /bin/sh -c '/tmp/w/cat.wasm /etc/hostname'",
		{ stdout: host, stderr: /^$/, code: 0 });
}

/**
 * File-system calls: fd_readdir's cookies on a large directory (tmpfs and
 * the overlay root), Linux errors as WASI's, fd_allocate,
 * fd_fdstat_set_flags with the sync flags, and created files' modes
 * against the umask.
 */
async function fsChecks() {
	const readdir = new RegExp("^3002 entries in \\d+ calls of 128 bytes, each once\nresumed from entry 1501's cookie: the same entries\n" +
		"cookie 0 again: from the first entry\nshort buffers filled\nentries removed and added meanwhile: the others each once\n$");
	await check("fd_readdir: 3000 files on tmpfs, small buffers, a mid cookie, cookie 0, changes between calls",
		"mkdir /tmp/w/many && /root/work/fs.wasm readdir /tmp/w/many 3000 && rm -r /tmp/w/many", { stdout: readdir, code: 0 });
	await check("fd_readdir: the same on the overlay root", "mkdir /root/many && /root/work/fs.wasm readdir /root/many 3000 && rm -r /root/many",
		{ stdout: readdir, code: 0 });
	await check("Linux errors as WASI's", `set -e; e=/tmp/w/e; mkdir -p $e/full $e/other $e/small $e/ro
		touch $e/full/x && echo data > $e/file && ln -s loop $e/loop
		mount -t tmpfs -o size=64k none $e/small && mount -t tmpfs -o ro none $e/ro && mount -t tmpfs none $e/other
		cp /bin/busybox $e/busy && ln -s busy $e/sleep && { $e/sleep 10 & }; sleep 0.3
		cd / && (ulimit -f 4096 && trap '' XFSZ && /root/work/fs.wasm errno $e); kill $!; umount $e/small $e/ro $e/other`,
	{
		stdout: "open a symlink loop: ELOOP\nrmdir a directory with a file: ENOTEMPTY\nrename to another file system: EXDEV\n" +
			"open a directory for writing: EISDIR\na file as a directory: ENOTDIR\nwrite a full file system: ENOSPC\n" +
			"create on a read-only file system: EROFS\nwrite beyond the file size limit: EFBIG\nopen a running program for writing: ETXTBSY\n" +
			"a 299-byte name: ENAMETOOLONG\n",
		code: 0,
	});
	// The table itself, for those the guest cannot easily make (EMLINK) and the socket ones.
	const want: Array<[string, number, number]> = [["ELOOP", 40, 32], ["ENOTEMPTY", 39, 55], ["EXDEV", 18, 75], ["EISDIR", 21, 31], ["ENOTDIR", 20, 54],
		["EMLINK", 31, 34], ["ENOSPC", 28, 51], ["EROFS", 30, 69], ["EFBIG", 27, 22], ["ETXTBSY", 26, 74], ["ENAMETOOLONG", 36, 37],
		["ECONNABORTED", 103, 13], ["EADDRINUSE", 98, 3], ["EHOSTUNREACH", 113, 23], ["EMSGSIZE", 90, 35], ["ENOBUFS", 105, 42],
		["EINPROGRESS", 115, 26], ["ENOTBLK, none: EIO", 15, 29]];
	const wrong = want.filter(([, l, w]) => wasiErrno(l) !== w);
	if (!wrong.length) console.log(`ok   errno table: ${want.map(([n]) => n).join(", ")}`);
	else {
		failed++;
		console.log(`FAIL errno table: ${wrong.map(([n, l, w]) => `${n} (${l}) is ${wasiErrno(l)}, want ${w}`).join("; ")}`);
	}
	await check("fd_allocate (posix_fallocate)", "/root/work/fs.wasm alloc /tmp/w/alloc /etc/hostname && rm /tmp/w/alloc", {
		stdout: "allocate 1 MiB: no error, size 1048576\nallocate 4 KiB at 4 MiB: no error, size 4198400\nallocate a negative length: EINVAL\n" +
			"allocate in a file opened read-only: EBADF\n",
		code: 0,
	});
	await check("fd_fdstat_set_flags: the sync flags only as they are", "echo x > /tmp/w/setfl && /root/work/fs.wasm setfl /tmp/w/setfl", {
		stdout: "O_SYNC file: F_GETFL has O_SYNC yes, O_DSYNC yes\nO_SYNC file: F_SETFL F_GETFL's | O_NONBLOCK: no error\n... O_NONBLOCK now set\n" +
			"O_SYNC file: F_SETFL O_NONBLOCK alone (O_SYNC cleared): ENOTSUP\nplain file: F_SETFL | O_APPEND: no error\n... O_APPEND now set\n" +
			"plain file: F_SETFL | O_DSYNC: ENOTSUP\nplain file: F_SETFL | O_SYNC: ENOTSUP\n",
		code: 0,
	});
	await check("created files and directories: the umask applies",
		"mkdir /tmp/w/um && cd /tmp/w/um && umask 027 && /root/work/put.wasm f x && /root/work/put.wasm -d d && umask 0 && " +
			"/root/work/put.wasm g x && /root/work/put.wasm -d e && stat -c '%n %a' f d g e",
		{ stdout: "f 640\nd 750\ng 666\ne 777\n", stderr: /^$/, code: 0 });
}

/**
 * Clocks: realtime and monotonic are the guest's (also after its date was
 * set), how far behind they are, CPU time, unknown clocks, absolute sleeps.
 */
async function clockChecks() {
	const ns = (s: string) => s.trim().split("\n").map((l) => BigInt(l));
	/** Native, wasm, native readings: the wasm one between (at most `slack` ms before the first: it lags the guest by its START's delivery). */
	const between = async (name: string, cmd: string) => {
		const r = await sh(`${cmd} && /root/work/clock.a64 now && /root/work/clock.wasm now && /root/work/clock.a64 now`);
		const v = r.exitCode === 0 ? ns(r.stdout) : [];
		const slack = 20_000_000n;
		const bad = v.length !== 6 ? "no readings" : [0, 1].map((i) => v[i]! - slack <= v[i + 2]! && v[i + 2]! <= v[i + 4]! ? "" : `clock ${i}: ${v[i]} ${v[i + 2]} ${v[i + 4]}`).filter(Boolean).join("; ");
		if (!bad) console.log(`ok   ${name}`);
		else {
			failed++;
			console.log(`FAIL ${name}: ${bad}\n  stdout: ${JSON.stringify(r.stdout)}\n  stderr: ${JSON.stringify(r.stderr)}`);
		}
	};
	await between("clocks: realtime and monotonic are the guest's", "true");
	// A day of 400 later (and back): the guest's realtime, not the host's.
	await between("clocks: realtime follows the guest's date", "date -s @$(( $(date +%s) + 400 * 86400 )) >/dev/null");
	await sh("date -s @$(( $(date +%s) - 400 * 86400 )) >/dev/null");
	await check("clocks: resolutions, unknown clocks EINVAL (time, res, poll_oneoff)", "/root/work/clock.wasm ids", {
		stdout: "clock 0: res under 1 ms\nclock 1: res under 1 ms\nclock 2: res under 1 ms\nclock 3: res under 1 ms\n" +
			"clock 4: time EINVAL, res EINVAL, poll EINVAL\nclock 999: time EINVAL, res EINVAL, poll EINVAL\n",
		code: 0,
	});
	const cpu = await sh("/root/work/clock.wasm cpu");
	const c = /^start (\d+) (\d+)\ncompute (\d+) (\d+) in (\d+)\nsleep (\d+) (\d+)\n$/.exec(cpu.stdout)?.slice(1).map(Number);
	// One thread's CPU time cannot outgrow the wall time (plus the step it is counted in).
	if (c && c[0]! < 50 && c[1]! < 50 && c[2]! >= 200 && c[3]! >= 200 && c[2]! <= c[4]! + 20 && c[3]! <= c[4]! + 20 && c[5]! < 30 && c[6]! < 30)
		console.log(`ok   clocks: CPU time (process, thread ms): ${c[0]}, ${c[1]} at the start, ${c[2]}, ${c[3]} over ${c[4]} ms computing, ${c[5]}, ${c[6]} over a 300 ms sleep`);
	else {
		failed++;
		console.log(`FAIL clocks: CPU time: ${JSON.stringify(cpu.stdout)} ${JSON.stringify(cpu.stderr)}`);
	}
	const abs = await sh("/root/work/clock.wasm abs 100");
	const a = /^realtime ok (\d+)\nmonotonic ok (\d+)\n$/.exec(abs.stdout)?.slice(1).map(Number);
	if (a && a.every((ms) => ms >= 99 && ms < 250)) console.log(`ok   clocks: poll_oneoff until an absolute time: ${a[0]} ms (realtime), ${a[1]} ms (monotonic) for 100`);
	else {
		failed++;
		console.log(`FAIL clocks: absolute sleeps: ${JSON.stringify(abs.stdout)} ${JSON.stringify(abs.stderr)}`);
	}
	// How far the program's monotonic clock is behind the guest's: for the first of a series of starts, and after 20 (the host keeps the best).
	for (const [what, cmd] of [["a first start", "true"], ["after 20 starts", "for i in $(seq 20); do /root/work/clock.wasm now >/dev/null; done"]]) {
		if (what === "a first start") await sleep(10_500); // the host's best offset expires (CLOCK_BEST_NS)
		const lag = await sh(`${cmd}; /root/work/clock.wasm lag 100`);
		const m = /^lag between (-?\d+) and (-?\d+) us/.exec(lag.stdout);
		if (m && Number(m[2]) >= 0) console.log(`ok   clocks: the program's monotonic clock behind the guest's, ${what}: ${m[1]}-${m[2]} us`);
		else {
			failed++;
			console.log(`FAIL clocks: lag ${what}: ${JSON.stringify(lag.stdout)} ${JSON.stringify(lag.stderr)}`);
		}
	}
}

/**
 * Sockets: one from KWWASI_TCPLISTEN, a connection and a UDP socket
 * inherited from busybox nc -l -e, against sockclient in the guest.
 */
async function socketChecks() {
	await check("sockets: KWWASI_TCPLISTEN's listener: accept nonblocking, poll, accept, peek, recv WAITALL, read, send, write, shutdown",
		`rm -f /tmp/w/sock.ready; cd / && { KWWASI_TCPLISTEN=127.0.0.1:7001 /root/work/sock.wasm serve /tmp/w/sock.ready > /tmp/w/serve.out & }
		for i in $(seq 200); do [ -e /tmp/w/sock.ready ] && break; sleep 0.05; done
		/root/work/sockclient 7001 send 'hello world'; wait $!; echo "server exit $?"; cat /tmp/w/serve.out`,
		{
			stdout: "echo: hello world\nbye\nserver exit 0\nlistener: socket_stream\naccept, nonblocking listener: EAGAIN\npoll: 0\npoll: listener readable\n" +
				"accepted: socket_stream, nonblocking\npeeked 5: hello\nreceived 11: hello world\nread to the end: 11 bytes in all\nrecv after the client's end: 0\ndone\n",
			code: 0,
		});
	await check("sockets: KWWASI_TCPLISTEN with two listeners: descriptors 4 and 5",
		"cd / && KWWASI_TCPLISTEN=127.0.0.1:7005,:7006 /root/work/sock.wasm types 3 4 5 6",
		{ stdout: "3: not a socket\n4: socket_stream\n5: socket_stream\n6: error\n", code: 0 });
	await check("sockets: KWWASI_TCPLISTEN with descriptor 4 inherited", "KWWASI_TCPLISTEN=127.0.0.1:7007 /root/work/hello.wasm 4</dev/null",
		{ stdout: "", stderr: /^kwwasi: KWWASI_TCPLISTEN 127\.0\.0\.1:7007: descriptor 4 is already open \(inherited\)\n$/, code: 126 });
	await check("sockets: KWWASI_TCPLISTEN that is not ADDR:PORT", "KWWASI_TCPLISTEN=localhost /root/work/hello.wasm",
		{ stdout: "", stderr: /^kwwasi: KWWASI_TCPLISTEN localhost: not ADDR:PORT/, code: 126 });
	await check("sockets: an inherited connection on 0 and 1 (nc -l -e): nonblocking recv, poll, recv WAITALL, write, shutdown",
		`nc -l -p 7002 -e /root/work/sock.wasm inherited 2>/tmp/w/inh.err & /root/work/sockclient 7002 go ping; wait $!; echo "nc exit $?"; cat /tmp/w/inh.err`,
		{ stdout: "pong\nnc exit 0\nfd 0: socket_stream, fd 1: socket_stream\nnonblocking recv: EAGAIN\nreceived 4: ping\n", code: 0 });
	await check("sockets: an inherited UDP socket (nc -u -l -e): socket_dgram, a datagram cut short",
		`nc -u -l -p 7003 -e /root/work/sock.wasm udp 2>/tmp/w/udp.err & /root/work/sockclient 7003 udp datagram-payload; wait $!; echo "nc exit $?"; cat /tmp/w/udp.err`,
		{ stdout: "ok\nnc exit 0\nfd 0: socket_dgram\ndatagram: 4 bytes, truncated\n", code: 0 });
}

/**
 * wasi-threads (threads.zig): threads computing and doing file I/O at
 * once, one blocked on its stdin while others go on, proc_exit and a trap
 * in a thread, kills while threads run. On the message path a threads
 * module fails at its start.
 */
async function threadChecks() {
	if (messages) {
		await check("wasi-threads on the message path: exit 126 at the start", "/root/work/threads.wasm files 2",
			{ stdout: "", stderr: /^kwwasi: \/root\/work\/threads\.wasm: a wasi-threads module needs SharedArrayBuffer .* passes requests as messages\n$/, code: 126 });
		return;
	}
	await check("threads: eight computing and doing file I/O at once, positive unique tids", "cd / && /root/work/threads.wasm files 8 && echo \"files left: $(ls /tmp/w | grep -c thr-)\"",
		{ stdout: /^(thread \d: sum \d+\n){8}tids positive and unique\nfiles left: 0\n$/, code: 0 });
	await threadCpuChecks();
	await check("threads: 500 that return at once, each joined", "timeout -s KILL 60 /root/work/threads.wasm short 500", { stdout: "500 short threads joined\n", code: 0 });
	await parkedConnect("threads: one parked while it connects to the host connects again", 1, "timeout -s KILL 60 /root/work/threads.wasm short 1", { stdout: "1 short threads joined\n", code: 0 });
	// This host's, not wasi-threads': a thread starts late enough for Zig's std, whose join() waits forever for one that ended before its spawn() had returned (threads.zig).
	await check("... without the program's care for zig's race", "timeout -s KILL 60 /root/work/threads.wasm bare 200", { stdout: "200 short threads joined\n", code: 0 });
	await check("threads: one blocked reading stdin while four do file calls", "cd / && (sleep 2; echo late) | /root/work/threads.wasm stdin 4",
		{ stdout: "4 threads did their file calls; the stdin reader still waited\nstdin: late\n", code: 0 });
	await check("threads: proc_exit in a thread ends the program", "/root/work/threads.wasm exit", { stdout: "", code: 7 });
	await check("threads: a trap in a thread ends the program", "/root/work/threads.wasm trap", { stderr: /wasm trap: unreachable \(in thread \d+\)/, code: 134 });
	// Node's own 4 MiB of stack end before 50000 calls of this one, in main or a thread.
	await check("threads: deep recursion in main and in a thread", "/root/work/threads.wasm deep 200000", { stdout: /^main nested 200000 calls \((\w+)\)\na thread nested 200000 calls \(\1\)\n$/, code: 0 });
	await check("... without an end", "/root/work/threads.wasm deep 100000000", { stdout: "", stderr: /Maximum call stack size exceeded/, code: 134 });
	await reserve({ stackSizeMb: 4 });
	await check("... with a stack of 4 MiB (stackSizeMb)", "/root/work/threads.wasm deep 200000", { stdout: "", stderr: /Maximum call stack size exceeded/, code: 134 });
	await reserve();
	assert.throws(() => serve(vm, { stackSizeMb: 0 }), RangeError);
	await until(quiet, 2000, "no program and no thread");
	await check("threads: three computing in the background", "/root/work/threads.wasm spin 3 >/dev/null 2>&1 & echo $! > /tmp/w/spin.pid", { code: 0 });
	await until(() => wasi.stats.threads === 3, 10000, "three threads running");
	await check("... kwwasi has a pthread for each", "ls /proc/$(cat /tmp/w/spin.pid)/task | wc -l", { stdout: "4\n", code: 0 });
	await check("kill -9 while threads run", killed("spin"), { code: 0 });
	console.log(`ok   its four workers gone ${(await until(quiet, 2000, "the killed program's workers to end")).toFixed(0)} ms after the guest saw it die`);
	await check("SIGINT while threads run", "timeout -s INT 1 /root/work/threads.wasm spin 2 >/dev/null; exit $?", { code: 130 });
	console.log(`ok   its three workers gone ${(await until(quiet, 2000, "the killed program's workers to end")).toFixed(0)} ms after the guest saw it exit`);
}

/**
 * A threaded program's process CPU clock (clock 2; threads.zig's cpu
 * modes): read right after joining threads that computed without calls at
 * their end, read by main while threads compute without calls, with
 * threads waiting (in memory.atomic.wait32, in poll_oneoff) counted as
 * idle, and in a program on workers another one used before. Tolerances
 * for a loaded host.
 */
async function threadCpuChecks() {
	const judge = async (name: string, cmd: string, re: RegExp, ok: (v: number[]) => boolean) => {
		const r = await sh(cmd);
		const v = r.exitCode === 0 ? re.exec(r.stdout)?.slice(1).map(Number) : undefined;
		if (v && ok(v)) console.log(`ok   ${name}: ${r.stdout.trim()}`);
		else {
			failed++;
			console.log(`FAIL ${name}\n  stdout: ${JSON.stringify(r.stdout)}\n  stderr: ${JSON.stringify(r.stderr)}\n  exit: ${r.exitCode}`);
		}
	};
	await judge("threads: waiting threads are not counted", "/root/work/threads.wasm cpuidle",
		/^process cpu grew (\d+) ms in 400 ms/, ([ms]) => ms! < 40);
	await judge("threads: the process CPU clock counts every thread's (waiting after computing without calls, then joined)", "/root/work/threads.wasm cpu 3",
		/^process cpu grew (\d+) ms while they waited, (\d+)% of .*; (\d+) ms after the joins, (\d+)%/,
		([, mid, , end]) => mid! >= 75 && mid! <= 125 && end! >= 75 && end! <= 125);
	await judge("threads: the process CPU clock while two threads compute without calls", "/root/work/threads.wasm cpulive 2",
		/^process cpu grew (\d+) ms in (\d+) ms of wall time, ([\d.]+) x, (\d+) of 10/, ([, , rate, steps]) => rate! >= 1.2 && rate! <= 2.3 && steps! >= 9);
	// The workers of programs that ended (idle now, each having computed for 300 ms or more) run the next: its clocks start from its own start.
	await until(() => wasi.stats.idle >= 2, 2000, "two idle workers");
	await judge("threads: a program on reused workers starts from 0", "/root/work/threads.wasm cpustart",
		/^process (\d+) ms, main (\d+) ms at the start; the thread (\d+) ms at its start; process (\d+) ms after the join/,
		([p0, m0, t0, p1]) => p0! < 50 && m0! < 50 && t0! < 50 && p1! < 100);
}

/** A frame of kwwasi's protocol, its payload u32 words. */
function frame(op: number, ...words: number[]) {
	const b = new Uint8Array(8 + words.length * 4), dv = new DataView(b.buffer);
	dv.setUint32(0, op, true);
	dv.setUint32(4, words.length * 4, true);
	words.forEach((w, i) => dv.setUint32(8 + i * 4, w, true));
	return b;
}
function concat(...parts: Uint8Array[]) {
	const out = new Uint8Array(parts.reduce((n, p) => n + p.length, 0));
	let at = 0;
	for (const p of parts) {
		out.set(p, at);
		at += p.length;
	}
	return out;
}
/** The frames kwwasi sends on conn, one at a time. */
function frames(conn: VsockConnection) {
	const reader = conn.readable.getReader();
	let have = new Uint8Array(0);
	return async () => {
		for (;;) {
			const dv = new DataView(have.buffer, have.byteOffset, have.byteLength);
			if (have.length >= 8 && have.length >= 8 + dv.getUint32(4, true)) {
				const op = dv.getUint32(0, true), payload = have.slice(8, 8 + dv.getUint32(4, true));
				have = have.slice(8 + dv.getUint32(4, true));
				return { op, payload };
			}
			const { value, done } = await reader.read();
			if (done) throw new Error("kwwasi closed the connection");
			have = concat(have, value);
		}
	};
}

/**
 * kwwasi against a host of this test's own on its port (the server closed
 * meanwhile): the host's EXIT while a request is in flight (as when the
 * program's worker fails), and a reset in the middle of regular-file reads.
 */
async function fakeHostChecks() {
	wasi.close();
	await until(quiet, 2000, "the idle workers to end");
	const exitFrame = (code: number, msg: string) => {
		const m = new TextEncoder().encode(msg), b = new Uint8Array(12 + m.length), dv = new DataView(b.buffer);
		dv.setUint32(0, 3, true);
		dv.setUint32(4, 4 + m.length, true);
		dv.setUint32(8, code, true);
		b.set(m, 12);
		return b;
	};
	const MODULE0 = frame(4, 0), R_READ = 16, R_FSTAT = 22;
	const listener = vm.vsock!.listen(1021);
	try {
		for (const [what, req] of [["a read of a regular file", frame(R_READ, 0, 16)], ["an fstat", frame(R_FSTAT, 0)]] as const) {
			const run = sh("/root/work/hello.wasm < /etc/hostname");
			const conn = (await listener.accept())!;
			assert.equal((await frames(conn)()).op, 1); // START
			// MODULE 0, the request and EXIT at once, then the connection closed both ways.
			void conn.writable.getWriter().write(concat(MODULE0, req, exitFrame(77, "kwwasi: the fake host ended it"))).catch(() => {});
			conn.close();
			const r = await run;
			if (r.exitCode === 77 && /the fake host ended it/.test(r.stderr)) console.log(`ok   the host's EXIT during ${what}: kwwasi exits as it says`);
			else {
				failed++;
				console.log(`FAIL the host's EXIT during ${what}: exit ${r.exitCode}, ${JSON.stringify(r.stderr)}`);
			}
		}
		// Replies read back for 50 reads of a regular stdin, then a 51st and a reset.
		const run = sh("/root/work/hello.wasm < /etc/hostname");
		const conn = (await listener.accept())!;
		const w = conn.writable.getWriter();
		const next = frames(conn);
		assert.equal((await next()).op, 1); // START
		void w.write(MODULE0);
		for (let i = 0; i < 50; i++) {
			void w.write(frame(R_READ, 0, 16));
			assert.equal((await next()).op, 2); // REPLY
		}
		void w.write(frame(R_READ, 0, 16)).catch(() => {});
		conn.reset();
		const r = await run;
		if (r.exitCode === 126 && /^kwwasi: (lost the connection to the host|the host closed the connection)/.test(r.stderr))
			console.log("ok   a reset in the middle of regular-file reads: kwwasi exits 126");
		else {
			failed++;
			console.log(`FAIL a reset in the middle of regular-file reads: exit ${r.exitCode}, ${JSON.stringify(r.stderr)}`);
		}
	} finally {
		listener.close();
		wasi = serve(vm);
	}
}

/**
 * The server against a guest of this test's own, whose connection ends (kwwasi
 * was killed) right after a reply: some microtasks later, another number for
 * each program, so that the end comes at every point of the server's way from
 * that reply to the wait for the next request. Nothing of a program may stay.
 */
async function fakeGuestChecks() {
	const module = readFileSync(path.join(dir, "calls.wasm")), text = new TextEncoder(), programs = 60;
	let connect!: (conn: VsockConnection) => void;
	const vsock = { listen: (_port: number, f: typeof connect) => ((connect = f), { accept: () => new Promise<null>(() => {}), close() {} }) };
	const server = serveWasiPrograms(vsock as unknown as Parameters<typeof serveWasiPrograms>[0], { sharedMemory: !messages });
	const start = new Enc().u32(WASI_PROTOCOL_VERSION).u32(3).u32(0).u32(1);
	const identity = () => new Enc().u64(BigInt(module.length)).u64(1n).u64(1n).u64(1n).u64(1n).u64(0n).frame(0).slice(8);
	start.bytes(identity()).u64(0n).u64(0n);
	for (let i = 0; i < 6; i++) start.u32(0);
	for (const a of ["calls.wasm", "write", "100000000"]) start.str(text.encode(a));
	const first = start.u32(3).str(text.encode("/")).str(text.encode("/")).str(text.encode("/calls.wasm")).u32(3).frame(1).slice();
	const run = (ticks: number) => new Promise<void>((resolve) => {
		let up!: ReadableStreamDefaultController<Uint8Array>, gone!: (how: "reset") => void, requests = 0, have = new Uint8Array(0);
		const readable = new ReadableStream<Uint8Array>({ start: (c) => void (up = c) }), closed = new Promise<"reset">((r) => (gone = r));
		const end = () => {
			try { up.error(new Error("reset")); } catch {} // cancelled already
			gone("reset");
			resolve();
		};
		const writable = new WritableStream<Uint8Array | string>({
			write(b) {
				have = concat(have, b as Uint8Array);
				for (let dv; have.length >= 8 && have.length >= 8 + (dv = new DataView(have.buffer)).getUint32(4, true); have = have.slice(8 + dv.getUint32(4, true))) {
					const op = dv.getUint32(0, true);
					if (op === 4) { // MODULE: DATA in pieces and END, if asked
						if (!dv.getUint32(8, true)) continue;
						for (let at = 0; at < module.length; at += 256 << 10) up.enqueue(new Enc().bytes(module.subarray(at, at + (256 << 10))).frame(5).slice());
						up.enqueue(new Enc().bytes(identity()).frame(6).slice());
					} else if (op === 18) { // R_WRITE: its u32 count
						up.enqueue(frame(2, 0, dv.getUint32(4, true) - 4));
						if (++requests < 3) continue;
						let left = ticks;
						const tick = () => (left-- > 0 ? queueMicrotask(tick) : end());
						tick();
					} else up.enqueue(frame(2, 8)); // EBADF
				}
			},
		});
		connect({ localPort: 1021, remotePort: 1, readable, writable, close: () => {}, reset: end, closed });
		up.enqueue(first.slice());
	});
	for (let i = 0; i < programs; i += 6) await Promise.all(Array.from({ length: 6 }, (_, k) => run(i + k)));
	const s = server.stats;
	for (let i = 0; i < 1000 && (s.running || s.workers > s.idle || s.channels); i++) await sleep(5);
	server.close();
	if (s.started === programs && !s.running && !s.channels && s.workers === s.idle) console.log(`ok   ${programs} programs whose connection ended after a reply: nothing of them stays`);
	else {
		failed++;
		console.log(`FAIL programs whose connection ended after a reply: ${JSON.stringify(s)}`);
	}
}

/** Runs `cmd` until it says "ready" and sends it SIGUSR1: it must end with "MODE ok". */
async function signalled(name: string, prog: string, mode: string) {
	await check(name,
		`${prog} ${mode} > /tmp/w/s.out & p=$!; for i in $(seq 200); do grep -q ready /tmp/w/s.out && break; sleep 0.05; done; sleep 0.3; kill -USR1 $p; wait $p; rc=$?; sed 1d /tmp/w/s.out; exit $rc`,
		{ stdout: `${mode} ok\n`, code: 0 });
}

/**
 * The processes and descriptors of test/wasi/posix.h (posix.c, which imports nothing
 * else but WASI): identity, spawn, wait, kill, signals, pipes and dup.
 */
async function posixChecks() {
	const posix = "/root/work/posix.wasm";
	// The subshell is its parent; exec makes the program that shell's child itself.
	await check("posix: pid, ppid, uid, gid and cwd are the guest's",
		`cd /usr/lib && ${posix} info > /tmp/w/info & p=$!; wait $p && [ "$(cat /tmp/w/info)" = "$p $$ 0 0 /usr/lib" ] && cd /tmp/w && cp ${posix} /tmp/w/ && su nobody -s /bin/sh -c "/tmp/w/posix.wasm info" | cut -d' ' -f3-`,
		{ stdout: /^(\d+) \1 \/tmp\/w\n$/, code: 0 });
	const host = (await sh("cat /etc/hostname")).stdout;
	await check("posix: uname -m through a pipe; env, cwd, descriptors, file actions, a session, a group, a WASI child, failures",
		`rm -f /tmp/w/spawn.out; cd / && KW_INHERITED=yes ${posix} spawn`, {
			stdout: `aarch64\n1,two words,\n/usr/lib\nyes\n0 1 2 3\nthrough cat\nto a file\nmore\n${host}0027\n640\naarch64\naarch64\nown session\nown group\nargv[0]=/root/work/hello.wasm\nargv[1]=child\nKW_GREETING=(unset)\ngetcwd=/\nspawn ok\n`,
			code: 0,
		});
	await check("posix: what wait tells of a child: running, stopped, continued, killed, its exit code", `${posix} waits`, { stdout: "waits ok\n", code: 0 });
	await check("posix: wait by kinds, without an end to it; SIGCHLD's flags and what it says of the child", `timeout -s KILL 30 ${posix} children`, { stdout: "children ok\n", code: 0 });
	await check("posix: a child's directory by actions, structs of other sizes", `cd /tmp && ${posix} dirs`, { stdout: `/usr/lib\n/usr\n${host}dirs ok\n`, code: 0 });
	await check("posix: a descriptor's own flags, and what a child gets by them", `${posix} getfd`, { stdout: "getfd ok\n", stderr: /./, code: 0 });
	await check("posix: the guest's processes, processors and memory", `${posix} host > /tmp/w/host; echo $?; { cat /proc/sys/kernel/pid_max; nproc; awk '$1 == "MemTotal:" { printf "%d\\n", $2 * 1024 }' /proc/meminfo; echo host ok; } | diff /tmp/w/host -`, { stdout: "0\n", code: 0 });
	await check("posix: pipe, dup, dup2, and what a child gets of them", `${posix} fds`, { stdout: "by the child\nfds ok\n", code: 0 });
	// In a cwd that has an etc/hostname of its own, where any other program guesses (cwdChecks()).
	await check("posix: paths are from / whatever KWWASI_CWD says, no guess and no warning; a child's cwd",
		`cd /tmp/w/col && for m in "" cwd; do KWWASI_CWD=$m ${posix} cwd || exit 1; done`, {
			stdout: `/etc/hostname: ${host}etc/hostname: ${host}/etc/hostname: ${host}etc/hostname: fake-hostname\n/tmp/w/col\n/tmp/w/col/etc\ncwd ok\n`.repeat(2),
			stderr: /^$/, code: 0,
		});
	for (const mode of ["compute", "read", "sleep", "wait"])
		await signalled(`posix: a signal from another process, ${mode === "compute" ? "seen while it computes" : `ends a blocked ${mode} with EINTR`}`, posix, mode);
	await check("posix: an uncaught signal still kills it", `timeout -s TERM 0.5 ${posix} waitany; echo $?`, { stdout: "143\n", code: 0 });
	await check("posix: SIGKILL while it waits for a child", `timeout -s KILL 0.5 ${posix} waitany; echo $?`, { stdout: "137\n", code: 0 });
	console.log(`ok   its worker gone ${(await until(quiet, 2000, "the killed program's worker to end")).toFixed(0)} ms after the guest saw it exit`);
	for (const [mode, what] of [
		["blocked", "wait in a program that started with SIGCHLD blocked"],
		["longsleep", "a sleep of more than 2^32 ms"],
		["sigfd", "a descriptor that is readable while a caught signal is not taken"],
		["refused", "pointers and flags that do not fit, and nothing lost to them"],
	]) await check(`posix: ${what}`, `timeout -s KILL 15 ${posix} ${mode}`, { stdout: `${mode} ok\n`, code: 0 });
	await check("posix: a child's uid, gid and groups, set by root",
		`cp /bin/busybox /tmp/w/rootonly && chmod 700 /tmp/w/rootonly && ${posix} ids root`,
		{ stdout: /^1000 1001 1001 100 200\n1000 1001 1001\n0 1001 .*\nas nobody\nids ok\n$/, code: 0 });
	await check("posix: ... refused to another user", `su nobody -s /bin/sh -c "/tmp/w/posix.wasm ids user"`,
		{ stdout: /^65534 .*\nids ok\n$/, code: 0 });
	await check("posix: its own session and process group", `${posix} session; echo $?`, { stdout: "session ok\n0\n", code: 0 });
	await check("posix: supplementary groups", `${posix} setgroups`, { stdout: "groups ok\ngroups ok\nsetgroups ok\n", code: 0 });
	await check("posix: its own uid, gid and groups, set by root", `${posix} setids root`, { stdout: "Gid:\t1001\t1001\t1001\t1001\nGroups:\t100 200 \nsetids ok\n", code: 0 });
	await check("posix: ... refused to another user", `su nobody -s /bin/sh -c "/tmp/w/posix.wasm setids user"`, { stdout: "setids ok\n", code: 0 });
	// By a path, relative ones, a symlink's own name, from $PATH.
	await check("posix: the program's own file", `mkdir -p /tmp/w/bin && ln -sf ${posix} /tmp/w/bin/link.wasm && cd /tmp && ${posix} exe && w/posix.wasm exe && cd w && ./posix.wasm exe && .//bin/../posix.wasm exe && PATH=/tmp/w/bin link.wasm exe && cd / && tmp/w/posix.wasm exe`,
		{ stdout: `${posix}\n/tmp/w/posix.wasm\n/tmp/w/posix.wasm\n/tmp/w/bin/../posix.wasm\n/tmp/w/bin/link.wasm\n/tmp/w/posix.wasm\n`, code: 0 });
	await check("posix: descriptors inherited at 3 and 4 stay, \"/\" comes after them", `echo three > /tmp/w/three; echo four > /tmp/w/four; cd / && ${posix} inherit 3< /tmp/w/three 4< /tmp/w/four`, { stdout: "four\ninherit ok\n", code: 0 });
	for (const [fds, at] of [["", 3], ["3< /tmp/w/three", 4], ["3< /tmp/w/three 4< /tmp/w/four", 5]] as const)
		await check(`... and zig's std finds it at ${at}`, `cd / && /root/work/preopen.wasm etc/hostname ${fds}`, { stdout: "", stderr: new RegExp(`^${host}${at}\n$`), code: 0 });
	// What it passed: a name that is no path, and the file's own, which only a program without the module sees as its path.
	const exe = "/root/work/posix.wasm";
	await check("posix: argv[0] is what the parent passed, by spawn, exec, a shell and $PATH", `cd /root/work && (exec -a other ./posix.wasm argv0) && PATH=/root/work posix.wasm argv0 child && ./posix.wasm argv0 child`, {
		stdout: ["other", "other", "posix.wasm", "-sh", "a/b", "", "by exec", "posix.wasm", "./posix.wasm"].map((n) => `${n}: ${exe}\n`).join(""), code: 0 });
	await check("... and for a program without these modules, \"/\" takes 3", `cd / && /root/work/cat.wasm /etc/hostname 3< /tmp/w/three`, { stdout: host, code: 0 });
	await check("posix: signals blocked and ignored at the start, and its own mask", `timeout -s KILL 15 ${posix} sigmask`, { stdout: "started ok\nsigmask ok\n", code: 0 });
	await check("posix: SIGCHLD ignored: children end by themselves", `timeout -s KILL 30 ${posix} nochld`, { stdout: "started ok\nnochld ok\n", code: 0 });
	await check("posix: uname", `${posix} uname > /tmp/w/uname && uname -snrvm | cmp - /tmp/w/uname`, { stdout: "", code: 0 });
	await check("posix: spawn and exec look in envp's $PATH",
		`mkdir -p /tmp/w/bin /tmp/w/bin2 && printf '#!/bin/sh\necho tool $A; exit 9\n' > /tmp/w/bin/kw-tool && cp /tmp/w/bin/kw-tool /tmp/w/bin2/kw-mine && printf 'echo "$0 $# $2"; exit 5\n' > /tmp/w/bin/kw-plain &&
		chmod 755 /tmp/w/bin /tmp/w/bin/kw-* /tmp/w/bin2/kw-mine && PATH=$PATH:/tmp/w/bin2 ${posix} search`,
		{ stdout: "tool 1\ntool 1\ntool\ntool\n/tmp/w/bin/kw-plain 2 two words\n/tmp/w/bin/kw-plain 0 \n/tmp/w/bin/kw-plain 2 two words\ntool\ntool 1\nsearch ok\ntool 1\n", code: 9 });
	await check("posix: a child's CPU time, and structs of older and newer programs", `timeout -s KILL 60 ${posix} status`, { stdout: "status ok\n", code: 0 });
	await check("posix: its own CPU time and nice value, and the host's limits", `timeout -s KILL 30 ${posix} usage root`, { stdout: "usage ok\n", code: 0 });
	await check("posix: ... of another user", `su nobody -s /bin/sh -c "ulimit -e 0; /tmp/w/posix.wasm usage user"`, { stdout: "usage ok\n", code: 0 });
	await check("posix: the working directory: chdir, fchdir, getcwd, a child's, exec's", `cd /tmp/w && ${posix} chdir`, { stdout: "/usr/lib\n/usr/bin\nchdir ok\n/usr/lib\n", code: 0 });
	const ulimit = "0\n1000\n262144\n200\n64\n1024\n524288\n100\n2000\n";
	await check("posix: limits: a child's, its own, a failed exec's, exec's; raised by root", `${posix} limits root`, { stdout: `${ulimit}80\n600000\nlimits ok\n80\n`, code: 4 });
	await check("posix: ... by another user", `su nobody -s /bin/sh -c "/tmp/w/posix.wasm limits user"`, { stdout: `${ulimit}limits ok\n64\n`, code: 4 });
	await check("posix: signals with their sender and number, queued, waited for", `timeout -s KILL 60 ${posix} queue`, { stdout: "queue ok\n", code: 0 });
	await check("posix: a limit's SIGXFSZ and a pipe's SIGPIPE are the system's, those of kill its own", `timeout -s KILL 30 ${posix} raised`, { stdout: "raised ok\n", code: 0 });
	await check("posix: an alarm: once, at an interval, not a child's", `timeout -s KILL 30 ${posix} alarm`, { stdout: "alarm ok\n", code: 0 });
	await check("posix: ... through an exec, where it ends the program", `${posix} alarm exec; echo $?`, { stdout: "142\n", code: 0 });
	await execChecks(posix);
	if (!messages) {
		const logged = hostLogged.length;
		await check("posix: with threads: files and a terminal asked for at once, one waiting for a child, the main one for a signal, then a thread for one; exec in a thread", "echo five > /tmp/w/five; /root/work/posix-threads.wasm < /dev/console", { stdout: "posix threads ok\n", code: 3 });
		await execQuiet("a threaded program", logged);
	}
}

/**
 * pp_fork() (fork.c, fork-threads.zig, fork-callback.wat), for programs that
 * Binaryen's Asyncify was run on: with $WASM_OPT, the repository's own, or
 * $PATH's. Without one only what a program is told that it is not for.
 */
async function forkChecks() {
	const plain = "/tmp/w/plain/fork.wasm", fork = "/tmp/w/fork/fork.wasm", threads = "/tmp/w/fork/threads.wasm", back = "/tmp/w/fork/callback.wasm";
	const src = (f: string) => path.join(root, "test/wasi", f), at = (f: string) => path.join(dir, f);
	mkdirSync(at("plain"));
	mkdirSync(at("fork"));
	cc("wasm32-wasi", src("fork.c"), "plain/fork.wasm", ["-Wl,--export=__stack_pointer", "-Wl,--export=counter"]);
	await sh("mkdir -p /tmp/w/plain /tmp/w/fork && install -m 755 /mnt/kw/plain/*.wasm /tmp/w/plain/");
	await check("posix: fork, for a program that it is not for", `${plain} refused`, { stdout: "no fork, refused ok\n", stderr: /^$/, code: 0 });
	const wasmOpt = [process.env.WASM_OPT, path.join(root, "vendor/toolchain/binaryen/bin/wasm-opt"), ...(process.env.PATH ?? "").split(path.delimiter).map((d) => path.join(d, "wasm-opt"))].find((f) => f && existsSync(f));
	if (!wasmOpt) return console.log("skip posix: the other checks of fork: no wasm-opt ($WASM_OPT, vendor/toolchain/binaryen, $PATH) to run Asyncify with");
	console.log(`     Asyncify by ${wasmOpt}`);
	const asyncify = (from: string, to: string) => execFileSync(wasmOpt, [
		...["threads", "bulk-memory", "bulk-memory-opt", "mutable-globals", "sign-ext", "nontrapping-float-to-int", "reference-types", "multivalue", "extended-const"].map((f) => `--enable-${f}`),
		"--asyncify", "--pass-arg=asyncify-imports@posix_v0.fork", "-O1", from, "-o", at(to)]);
	execFileSync(zig, ["build-exe", src("fork-threads.zig"), "-target", "wasm32-wasi", "-mcpu=generic+atomics+bulk_memory", "-fno-single-threaded", "-O", "ReleaseSmall", "--import-memory", "--shared-memory",
		"--max-memory=67108864", "--export=wasi_thread_start", "--export=__stack_pointer", "--export=__tls_base", `-femit-bin=${at("plain/threads.wasm")}`], { cwd: dir });
	asyncify(at("plain/fork.wasm"), "fork/fork.wasm");
	// Apart, as a program with a word for signals has a shared memory of its own.
	cc("wasm32-wasi", src("fork.c"), "plain/word.wasm", ["-DWORD", "-Wl,--export=__stack_pointer", "-Wl,--export=counter"]);
	asyncify(at("plain/word.wasm"), "fork/word.wasm");
	asyncify(at("plain/threads.wasm"), "fork/threads.wasm");
	cc("wasm32-wasi", src("posix-thread.c"), "plain/thread.wasm", ["-nostdlib", "-fno-builtin", "-mcpu=generic+bulk_memory", "-matomics", "-DFORK", "-Wl,--import-memory,--shared-memory,--max-memory=67108864,--export=__stack_pointer"]);
	asyncify(at("plain/thread.wasm"), "fork/thread.wasm");
	asyncify(src("fork-callback.wat"), "fork/callback.wasm");
	await sh("install -m 755 /mnt/kw/fork/*.wasm /tmp/w/fork/");
	const run = (name: string, mode: string) => check(`posix: fork: ${name}`, `timeout -s KILL 60 ${fork} ${mode}`, { stdout: `${mode} ok\n`, stderr: /^$/, code: 0 });
	await run("both go on, each with its own memory and globals", "copy");
	await run("PP_FORK_SHARED, which is a copy too", "shared");
	await run("from far down the stack, and children of children", "deep");
	await run("descriptors, and those that are close-on-fork", "descriptors");
	await run("signals, masks, alarms, locks", "state");
	await run("semaphores, queues, and what is asked of one or to be undone", "ipc");
	await run("sockets: a pair, a listener, a descriptor in a message", "sockets");
	await run("timers", "timers");
	await run("two that wait for one listener's connections", "accepts");
	await run("the wall clock, set before", "clocks");
	await check("posix: fork: a high descriptor that is close-on-fork", `ulimit -n 100000 && timeout -s KILL 60 ${fork} high`, { stdout: "high ok\n", stderr: /^$/, code: 0 });
	if (!messages) for (const mode of ["word", "copy", "shared"]) await check(`posix: fork: a program with a word for signals: ${mode}`, `timeout -s KILL 60 /tmp/w/fork/word.wasm ${mode}`, { stdout: `${mode} ok\n`, stderr: /^$/, code: 0 });
	await check("posix: fork: children that exec, trap, are killed, or outlive their parent", `timeout -s KILL 60 ${fork} ends > /tmp/w/fork.out; for i in $(seq 100); do grep -q orphan /tmp/w/fork.out && break; sleep 0.1; done; sort /tmp/w/fork.out`,
		{ stdout: "ends ok\norphan ok\n", stderr: /^kwwasi: [^\n]*wasm trap: unreachable\n$/, code: 0 });
	await parkedConnect("posix: fork: a child parked while it connects to the host connects again", 1, `timeout -s KILL 60 ${fork} shared`, { stdout: "shared ok\n", stderr: /^$/, code: 0 });
	await run("arguments that do not fit", "refused");
	await check("posix: fork: too little room for the stack is a trap", `${fork} small`, { stdout: "", stderr: /wasm trap: unreachable/, code: 134 });
	await check("posix: fork: beyond the limit of processes", `chmod 755 /tmp/w /tmp/w/fork; su nobody -s /bin/sh -c 'ulimit -u 1; exec ${fork} limit'`, { stdout: "limit ok\n", stderr: /^$/, code: 0 });
	if (!messages) await check("posix: fork: from a thread, while others run", `sleep 60 | timeout -s KILL 50 ${threads} & p=$!; wait $p`, { stdout: `has fork 1\n${"child 7, true\n".repeat(3)}child 8\n`, stderr: /^$/, code: 0 });
	if (!messages) await check("posix: fork: from a thread when the first is over: numbers, signals, words, schedules, locks and ends of the child's threads", "timeout -s KILL 60 /tmp/w/fork/thread.wasm forks", { stdout: "the child's last\nforks ok\n", stderr: /^$/, code: 0 });
	await reserve({ imports: { test_host: new URL(`file://${at("host.mjs")}`) } });
	await check("posix: fork: under a frame of the embedder's", back, { stdout: "", stderr: /^$/, code: 58 });
	await reserve({ imports: { test_host: new URL(`file://${at("class.mjs")}`) } });
	await check("... whose module is an object of a class", back, { stdout: "", stderr: /^$/, code: 58 });
	await reserve();
	await until(quiet, 5000, "the forked programs' workers to end");
}

/** posix.h's threads (posix-thread.c): what a program without one is told, on both ways, and those of a program that has them. */
async function posixThreadChecks() {
	const one = "timeout -s KILL 60 /root/work/posix-alone.wasm", many = "timeout -s KILL 60 /root/work/posix-thread.wasm";
	await check("posix: a program of one thread: signals to it, thread_interrupt, a word, its clocks, its end from the middle", `${one} alone`, { stdout: "alone ok\n", code: 0 });
	await check("posix: ... how it is scheduled, as root", `${one} schedule`, { stdout: "schedule ok\n", code: 0 });
	await check("posix: ... and without the privilege", `cp /root/work/posix-alone.wasm /tmp/w/ && su nobody -s /bin/sh -c "/tmp/w/posix-alone.wasm schedule"`, { stdout: "schedule ok\n", code: 0 });
	if (messages) return;
	const { failed: failures } = wasi.stats, logged = hostLogged.length;
	await check("posix: threads: signals for one, its mask, what ends its calls", `${many} signals`, { stdout: "signals ok\n", code: 0 });
	await check("posix: threads: a signal's default for one ends all", `${many} term; echo $?`, { stdout: "143\n", code: 0 });
	await check("posix: threads: waiting for a word, in turn and in a crowd", `${many} words`, { stdout: "words ok\n", code: 0 });
	await check("posix: threads: 64 that end below 100 calls, and no handler runs", `${many} deep`, { stdout: "deep ok\n", code: 0 });
	await check("posix: threads: the first one ends, the last one returns", `${many} lastreturns`, { stdout: "the first\nthe last returns\n", code: 0 });
	await check("posix: threads: ... or leaves", `${many} lastleaves`, { stdout: "the first\nthe last leaves\n", code: 0 });
	await check("posix: threads: ... or exits with a status", `${many} exit`, { stdout: "", code: 7 });
	await check("posix: threads: the locks of one that ends, however it does", `${many} robust && ${many} odd`, { stdout: "robust ok\nlists ok\n", code: 0 });
	await check("posix: threads: the first one's locks, signals once it is over, and an exec then",
		`/root/work/posix-thread.wasm first & echo $! > /tmp/w/first.pid; wait $!`, { stdout: "first ok\n", code: 4 });
	await check("posix: threads: calls of the ipc's and of sockets, and pd_poll with a mask, which a signal for one ends, or thread_interrupt", `${many} ipc`, { stdout: "ipc ok\n", code: 0 });
	await check("posix: threads: signals that one holds back, its word for them, timers by its clock", `${many} noted`, { stdout: "owns ok\n", code: 0 });
	await check("posix: threads: the clock of each", `${many} clocks`, { stdout: "clocks ok\n", code: 0 });
	await check("posix: threads: how each is scheduled, and who is woken first", `${many} plan`, { stdout: "scheduled ok\n", code: 0 });
	await until(quiet, 2000, "no program and no thread");
	assert.equal(wasi.stats.failed, failures, "a thread that ends by itself is no failure");
	assert.deepEqual(hostLogged.slice(logged).filter((m) => !/kwwasi went away/.test(m)), [], "the host's log");
	console.log("ok   ... and nothing is left of them");
}

/** The workers of a program that made an exec are gone, without a word in the host's log since `logged`. */
async function execQuiet(what: string, logged: number) {
	await until(quiet, 2000, "the worker of a program that execed to end");
	assert.deepEqual(hostLogged.slice(logged), [], `the host's log after an exec by ${what}`);
	console.log(`ok   ... and the host ended ${what} that made an exec without a complaint`);
}

/** pp_exec(): what the new program is and has, seen from outside. */
async function execChecks(posix: string) {
	const logged = hostLogged.length, { failed: failures } = wasi.stats;
	const host = (await sh("cat /etc/hostname")).stdout;
	await check("posix: exec that fails leaves the program as it was", `cd /usr/lib && ${posix} noexec`, { stdout: "/usr/lib\n/usr/lib\n0022\nnoexec ok\n", code: 0 });
	await check("posix: exec with actions, a umask, signals and as another user", `rm -f /tmp/w/execed; umask 022; ${posix} execall; rc=$?; rm -f /tmp/w/execed; exit $rc`, {
		stdout: new RegExp(`^${host}x\n0027\n/etc\n0 1 2 3 5 6 \n65534 1001 1001 100 200\n640 0\nUid:(\t65534){4}\nSigBlk:\t0{12}4000\nSigIgn:\t0{13}200\n$`), code: 8,
	});
	// $! is the process that the shell started; an inherited descriptor (5) stays, those opened (a file, pipes, "/") do not.
	await check("posix: exec of a native program: its pid, exit code, stdin, descriptors, environment",
		`cd /usr/lib && KW_X=kept ${posix} exec sh -c 'echo "pid $$ $KW_X"; cat; pwd; cd /proc/self/fd && echo *; exit 7' 5< /etc/hostname > /tmp/w/x & p=$!; wait $p; rc=$?; sed "s/pid $p/pid P/" /tmp/w/x; exit $rc`,
		{ stdout: "pid P\npid P kept\nby exec\n/usr/lib\n0 1 2 3 5\n", code: 7 });
	await check("posix: exec with a cwd, a path from there", `cd / && cp /bin/busybox /tmp/w/bin/pwd && ${posix} execin /tmp/w/bin ./pwd | sed 1d`, { stdout: "/tmp/w/bin\n", code: 0 });
	await check("posix: exec: ignored signals stay so, caught ones do not", `${posix} exec grep -E 'Sig(Blk|Ign|Cgt)' /proc/self/status | sed 1d`,
		{ stdout: /^SigBlk:\t0{16}\nSigIgn:\t0{13}8[0-9a-f]{2}\nSigCgt:\t0{16}\n$/, code: 0 });
	await check("posix: exec of another WASI program, a child's exec, blocked signals and children kept", `cd / && ${posix} execchild`,
		{ stdout: /^pid \d+\nargv\[0\]=\/root\/work\/hello\.wasm\nargv\[1\]=one\nKW_GREETING=\(unset\)\ngetcwd=\/\npid \d+\nSigBlk:\t0{11}10200\nexecchild ok\n$/, code: 0 });
	// The program's worker ends with the exec, not with the process.
	const { started } = wasi.stats; // it may run for less than a poll of `running`
	let ended = false;
	const t = performance.now(), run = sh(`${posix} exec sleep 3`).finally(() => (ended = true));
	await until(() => wasi.stats.started > started, 2000, "the program to start");
	await until(quiet, 2000, "the worker of a program that execed to end");
	assert.ok(!ended, "the new program runs on without a worker");
	const r = await run, ms = performance.now() - t;
	assert.ok(r.exitCode === 0 && ms >= 2900, `exec sleep 3: exit ${r.exitCode} after ${ms} ms`);
	await check("posix: a signal kills the new program", `timeout -s TERM 1 ${posix} exec sleep 30; echo $?`, { stdout: /^pid \d+\n143\n$/, code: 0 });
	await execQuiet("a program", logged);
	assert.equal(wasi.stats.failed, failures, "an exec is no failure");
}

/** The ipc of test/wasi/posix.h (posix-ipc.c), against the guest's own limits, its mqueue file system and glibc's layout of a semaphore. */
async function posixIpcChecks() {
	const ipc = "/root/work/posix-ipc.wasm", user = "/tmp/w/posix-ipc.wasm";
	await check("posix-ipc: the limits are the guest's", `${ipc} limits > /tmp/w/ipc.got && cd /proc/sys; set -- $(cat kernel/sem); msl=$1 opm=$3; a=$(cat kernel/msgmax) b=$(cat fs/mqueue/msgsize_max) c=$(cat kernel/msgmnb)
		echo "32768 32767 255 $((a < b ? a : b)) $((c < 65536 ? c : 65536)) $((msl < opm ? msl : opm))" | diff - /tmp/w/ipc.got && echo same`, { stdout: "same\n", stderr: /^$/, code: 0 });
	for (const [mode, what] of [["refused", "pointers, names, flags, modes and sizes that do not fit, in their order"], ["mq", "queues by name"], ["notify", "a signal for a message"], ["sem", "semaphores by name"],
		["msg", "queues by key"], ["set", "sets of semaphores"], ["two", "two processes: waiting, who is counted, removals, what an end undoes"], ["signal", "a caught signal ends the calls that wait"],
		["exec", "what an exec leaves"]]) await check(`posix-ipc: ${what}`, `cd / && umask 022; timeout -s KILL 90 ${ipc} ${mode}`, { stdout: `${mode} ok\n`, code: 0 });
	if (!messages) await check("posix-ipc: threads that wait at once, and one that waits at the program's end", "timeout -s KILL 60 /root/work/posix-ipc-threads.wasm", { stdout: "ipc threads ok\n", code: 0 });
	await check("posix-ipc: the umask, and another user's rights",
		`cp ${ipc} ${user} && (umask 027; ${ipc} make) && su nobody -s /bin/sh -c 'umask 0; timeout -s KILL 60 ${user} user'; ${ipc} gone`, { stdout: "make ok\nuser ok\ngone ok\n", code: 0 });
	await check("posix-ipc: the guest's own programs see them: a queue in its mqueue file system, a semaphore as glibc has it",
		`umask 022; mkdir -p /tmp/w/mq && mount -t mqueue none /tmp/w/mq && ${ipc} host /natives /natives && sed 's/ .*//' /tmp/w/mq/natives && stat -c '%a %s' /tmp/w/mq/natives /dev/shm/sem.natives | cut -d' ' -f1
		od -An -v -tu4 -N 12 /dev/shm/sem.natives; stat -c %s /dev/shm/sem.natives; ${ipc} host /natives /natives; od -An -v -tu4 -N 4 /dev/shm/sem.natives
		umount /tmp/w/mq; rm /dev/shm/sem.natives; ls /dev/shm; ipcs -q 2>/dev/null | grep -c 0x`, { stdout: /^host ok\nQSIZE:5\n640\n600\n +6 +0 +128\n32\nhost ok\n +7\n0\n$/, code: 1 });
}

/** More of the processes of test/wasi/posix.h (posix-more.c): signals held back, a word for them, timers, clocks, scheduling. */
async function posixMoreChecks() {
	const more = "/root/work/posix-more.wasm", user = (args: string) => `cp ${more} /tmp/w/ && su nobody -s /bin/sh -c "/tmp/w/posix-more.wasm ${args}"`;
	await check("posix-more: signals that are held back: which, taken from there, waited for, dropped", `timeout -s KILL 60 ${more} held`, { stdout: "SigBlk:\tfffffffc7ffbfeff\nheld ok\n", code: 0 });
	await check("posix-more: timers: once, at an interval, by a moment, what they count, their end", `timeout -s KILL 60 ${more} timers`, { stdout: "timers ok\n", code: 0 });
	await check("posix-more: as many timers as there can be; none for a child or after an exec, all after a failed one", `timeout -s KILL 60 ${more} many`, { stdout: "none ok\nmany ok\n", code: 0 });
	await check("posix-more: timers by CPU time, and what the clocks of it say", `timeout -s KILL 60 ${more} cputimers`, { stdout: "cputimers ok\n", code: 0 });
	await check("posix-more: policy and priority: its own, a child's, exec's, set by root", `timeout -s KILL 60 ${more} sched root`, { stdout: "sched ok\n", code: 205 });
	await check("posix-more: ... by another user", user("sched user"), { stdout: "sched ok\n", code: 0 });
	await check("posix-more: the wall clock set, by another user", user("setclock user"), { stdout: "setclock ok\n", code: 0 });
	await check("posix-more: ... by root: a program that waits for a moment of it, one that starts then", `${more} wall > /tmp/w/wall & p=$!; for i in $(seq 200); do grep -q ready /tmp/w/wall && break; sleep 0.05; done; sleep 0.3; timeout -s KILL 60 ${more} setclock root; rc=$?
		( sleep 20; kill -9 $p 2>/dev/null ) & k=$!; wait $p; echo $? $rc; kill $k; cat /tmp/w/wall`, { stdout: "setclock ok\n0 0\nready\nwall ok\n", code: 0 });
	if (!messages) await check("posix-more: timers by a thread's CPU time, the word in a program with threads", "timeout -s KILL 60 /root/work/posix-more-threads.wasm", { stdout: "posix more threads ok\n", code: 0 });
	if (!messages) await check("posix-more: threads with no descriptors left for them", "(ulimit -n 700; timeout -s KILL 60 /root/work/posix-more-threads.wasm few)", { stdout: "few ok\n", code: 0 });
	const edge = "/root/work/posix-edge.wasm";
	for (const [mode, what] of [
		["wait", "a wait for a child that leaves nothing, whose signal is caught"],
		["overrun", "what a timer's dropped signal stood for"],
		["whole", "reads and writes of more than one request, and where they end"],
		["refused", "failed calls change nothing"],
	] as const) await check(`posix-edge: ${what}`, `timeout -s KILL 60 ${edge} ${mode}`, { stdout: `${mode} ok\n`, stderr: /^$/, code: 0 });
	await check("posix-edge: a program whose file has no name any more", `cp ${edge} /tmp/w/nameless.wasm && timeout -s KILL 60 /tmp/w/nameless.wasm nameless`, { stdout: "again: a b\nnameless ok\n", stderr: /^$/, code: 0 });
	if (messages) await check("posix-more: no word that a signal sets", `${more} word`, { stdout: "word ok\n", code: 0 });
	else await check("posix-more: a word that a signal sets while the program computes", `${more} word shared > /tmp/w/word & p=$!; for l in ready 0 1; do for i in $(seq 200); do grep -q "^$l" /tmp/w/word && break; sleep 0.05; done; sleep 0.1; kill -USR1 $p; done; wait $p; rc=$?; cat /tmp/w/word; exit $rc`, { stdout: "ready\n0\n1\nword ok\n", code: 0 });
}

/**
 * The files of test/wasi/posix.h (posix-fs.c, which imports nothing of its
 * other sections): against the guest's own `stat`, and as another user.
 */
async function posixFsChecks() {
	const fs = "/root/work/posix-fs.wasm", d = "/tmp/w/pf";
	await check("posix-fs: stat is what the guest's stat prints: files, a link, devices, a FIFO, a socket, modes, a 9p mount, proc", `set -e
		mkdir ${d} && cd ${d} && echo data > f && chown 12:34 f && ln f hard && ln -s f l && mkfifo p && /root/work/sockclient sock unix - && mkdir s && chmod 1777 s && cp f g && chmod 6711 g
		touch -d '2001-02-03 04:05:06' old
		set -- f hard l p sock s g old / /etc/alpine-release /bin/busybox /dev/null /dev/console /proc/version /mnt/kw /mnt/kw/hello.wasm
		stat -c '%n %d %i %f %h %u %g %t %T %s %b %o %X %Y %Z' "$@" > ../pf.want; ${fs} stat "$@" > ../pf.got
		diff ../pf.want ../pf.got; wc -l < ../pf.got; cd /; rm -r ${d}`, { stdout: "16\n", stderr: /^$/, code: 0 });
	await check("posix-fs: when a file was made, where its file system knows it (tmpfs, the overlay root, devtmpfs), else 0 (proc, devpts, 9p, erofs)",
		`touch /tmp/w/born /root/born; ${fs} birth /tmp/w/born /root/born /dev/null /proc/version /dev/pts /mnt/kw/hello.wasm /etc/alpine-release | sed 's/ [1-9][0-9]*$/ known/'; rm /tmp/w/born /root/born`,
		{ stdout: "/tmp/w/born known\n/root/born known\n/dev/null known\n/proc/version 0\n/dev/pts 0\n/mnt/kw/hello.wasm 0\n/etc/alpine-release 0\n", stderr: /^$/, code: 0 });
	await check("posix-fs: paths from a descriptor, the preopen, the working directory and /; links", `set -e
		mkdir -p ${d}/sub && cd ${d}/sub && echo x > f && ln -s f link && ln -s nowhere broken && ln -s loop loop && ln -s sub ../dirlink
		KWWASI_CWD=cwd ${fs} paths; cd /; rm -r ${d}`, { stdout: "paths ok\n", stderr: /^$/, code: 0 });
	await check("posix-fs: umask, chmod, chown, mkfifo, mkdir, times, a device, a pipe",
		`mkdir ${d} && touch -d @-100 ${d}/old && touch -d @10000000000 ${d}/late && umask 022 && echo | ${fs} modes; rc=$?; stat -c '%n %a %u %g %F' ${d}/f ${d}/l ${d}/p; rm -r ${d}; exit $rc`,
		{ stdout: `modes ok\n${d}/f 0 4000000000 5 regular file\n${d}/l 777 7 8 symbolic link\n${d}/p 640 0 0 fifo\n`, code: 0 });
	await check("posix-fs: another user's rights", `set -e
		mkdir -p ${d}/priv /tmp/w/pfu && chown nobody:nobody /tmp/w/pfu && touch ${d}/priv/x ${d}/f ${d}/open && chmod 700 ${d}/priv && chmod 600 ${d}/f && chmod 644 ${d}/open
		cp ${fs} /tmp/w/ && su nobody -s /bin/sh -c "/tmp/w/posix-fs.wasm user"; rm -r ${d} /tmp/w/pfu`, { stdout: "user ok\n", code: 0 });
	await check("posix-fs: access for the real user, or the effective one",
		`touch /tmp/w/rootfile && chmod 600 /tmp/w/rootfile && /root/work/sockclient /tmp/w/posix-fs.wasm realuid /tmp/w/rootfile`, { stdout: "real ok\n", code: 0 });
	await check("posix-fs: statvfs is what stat -f prints; read-only, nosuid", `set -e
		mkdir -p ${d}/m && mount -t tmpfs -o ro,nosuid,size=64k none ${d}/m
		for p in / ${d}/m /mnt/kw; do ${fs} statvfs $p > ../pf.got || { cat ../pf.got; exit 1; }; cut -d' ' -f1-7 ../pf.got > ../pf.a; cut -d' ' -f8- -s ../pf.got
			stat -f -c '%s %S %b %f %a %c %l' $p > ../pf.b; diff ../pf.a ../pf.b; done; umount ${d}/m; rm -r ${d} ../pf.*`.replaceAll("../pf", "/tmp/w/pf"),
	{ stdout: /^\n?ro nosuid\nro\n$/, code: 0 });
	await check("posix-fs: pointers, flags, modes and descriptors that do not fit", `umask 022; cd / && timeout -s KILL 30 ${fs} refused`, { stdout: "refused ok\n", code: 0 });
	// The last mount on each path; devtmpfs is a tmpfs, and the base's rootfs a ramfs or tmpfs. A FAT one is made here.
	await check("posix-fs: the names of the file systems that /proc/mounts has", `set -e
		mkdir -p ${d}/fat ${d}/ram && truncate -s 1M ${d}/img && mkdosfs ${d}/img > /dev/null && mount -t vfat -o loop ${d}/img ${d}/fat && mount -t ramfs none ${d}/ram
		awk '$3 != "rootfs" { t[$2] = $3 == "devtmpfs" ? "tmpfs" : $3 } END { for (p in t) print p, t[p] }' /proc/mounts > /tmp/w/mounts
		for t in 9p binfmt_misc cgroup2 devpts erofs overlay proc ramfs sysfs tmpfs vfat; do grep -q " $t$" /tmp/w/mounts || echo "no $t"; done
		${fs} types < /tmp/w/mounts; umount ${d}/fat ${d}/ram; rm -r ${d} /tmp/w/mounts`, { stdout: "types ok\n", stderr: /^$/, code: 0 });
	await check("posix-fs: open: modes, flags, a FIFO, and its descriptor in WASI's calls", `umask 022; mkdir ${d} && timeout -s KILL 30 ${fs} open; rc=$?; rm -r ${d}; exit $rc`, { stdout: "open ok\n", code: 0 });
	const searched = `umask 022; mkdir -p ${d}/dir ${d}/closed && cd ${d} && echo x > plain && echo x > dir/f && cp plain run && chmod 755 run . && ln -s run l && mkfifo -m 777 p && chmod 0 closed`;
	await check("posix-fs: files opened to be run and directories to start from; the names of pathconf", `${searched}; ${fs} search root; rc=$?; su nobody -s /bin/sh -c "/tmp/w/posix-fs.wasm search user" || rc=1; cd /; rm -r ${d}; exit $rc`, { stdout: "search ok\n".repeat(2), code: 0 });
	await check("posix-fs: names from the working directory, a descriptor and /: links, renames, removals, times, sizes",
		`umask 022; mkdir -p ${d}/sub && cd ${d}/sub && timeout -s KILL 30 ${fs} names; rc=$?; cd /; rm -r ${d}; exit $rc`, { stdout: "names ok\n", stderr: /^$/, code: 0 });
	// NAME_MAX as stat -f has it; the FAT of the last check but one is gone, its number of links is not asked for again.
	await check("posix-fs: limits", `mkdir ${d} && truncate -s 1M ${d}/img && mkdosfs ${d}/img > /dev/null && mkdir ${d}/fat && mount -t vfat -o loop ${d}/img ${d}/fat && ${fs} limits / ${d} ${d}/fat; rc=$?
		stat -f -c %l / ${d} ${d}/fat; umount ${d}/fat; rm -r ${d}; exit $rc`,
	{ stdout: new RegExp(`^/ (\\d+) 4096 -1 4096 1\n${d} (\\d+) 4096 -1 4096 1\n${d}/fat (\\d+) 4096 1 4096 1\n\\1\n\\2\n\\3\n$`), stderr: /^$/, code: 0 });
	await check("posix-fs: structs of other sizes", `mkdir ${d} && timeout -s KILL 30 ${fs} grow; rc=$?; rm -r ${d}; exit $rc`, { stdout: "grow ok\n", code: 0 });
	await check("posix-fs: an open file's locks", `mkdir ${d} && timeout -s KILL 30 ${fs} ofd; rc=$?; rm -r ${d}; exit $rc`, { stdout: "ofd ok\n", code: 0 });
	// Where cwdChecks()'s cat.wasm gets the cwd's, and a warning.
	const host = (await sh("cat /etc/hostname")).stdout;
	await check("posix-fs: WASI's paths are from /, whatever the cwd has and KWWASI_CWD says", `cd /tmp/w/col && for m in "" cwd; do KWWASI_CWD=$m ${fs} cat /etc/hostname etc/hostname lib/x ./etc/hostname 3< /tmp/w/col/lib/x; done`,
		{ stdout: `${host}${host}No such file or directory\nfake-hostname\n`.repeat(2), stderr: /^$/, code: 0 });
	await check("posix-fs: record locks between two programs: ranges, whose, a wait, a close, an exit",
		`mkdir ${d} && cd ${d} && : > f && mkfifo go held && { ${fs} hold > out & p=$!; timeout -s KILL 60 ${fs} locks $p; rc=$?; wait $p; echo "$? $(cat out)"; }; cd /; rm -r ${d}; exit $rc`,
		{ stdout: "locks ok\n0 \n", code: 0 });
	const child = "/root/work/posix-fs-child.wasm";
	await check("posix-fs: a child gets neither pf_open's descriptor nor a lock, but an open file's lock with its descriptor", `timeout -s KILL 30 ${child} child ${fs}`, { stdout: "child ok\n", code: 0 });
	await check("posix-fs: exec ends the locks, but not one through stdin", `${child} exec ${fs}; ${child} exec0 ${fs}`, { stdout: "locked\nResource temporarily unavailable\n", code: 0 });
	await check("posix-fs: a program run by its descriptor: native, a script, a wasm one, by exec", `mkdir ${d} && printf '#!/bin/sh\necho script $1\n' > ${d}/script && chmod 755 ${d}/script; ${child} fexec; rc=$?; rm -r ${d}; exit $rc`,
		{ stdout: "native\nscript one\nwasm: wasm\nexec: exec\n", code: 0 });
	// FAT's files end at 4 GiB less a byte, tmpfs's and the overlay root's with it at no length that there is. 153: SIGXFSZ.
	await check("posix-fs: a file made longer than the size limit or its file system has: EFBIG, and SIGXFSZ for the first",
		`mkdir -p ${d}/fat /root/lim && truncate -s 1M ${d}/img && mkdosfs ${d}/img > /dev/null && mount -t vfat -o loop ${d}/img ${d}/fat
		for a in "${d} 9223372036854775807" "/root/lim 9223372036854775807" "${d}/fat 4294967295"; do timeout -s KILL 30 ${child} limit $a 2>/dev/null; echo $?; done; umount ${d}/fat; rm -r ${d} /root/lim`,
		{ stdout: "limit ok\n153\n".repeat(3), code: 0 });
	await signalled("posix-fs: a signal ends a wait for a record lock with EINTR, the holder's end the next", child, "wait");
}

/**
 * The descriptors of test/wasi/posix.h beside pipe, dup and their flags (posix-fd.c, which imports nothing
 * else but WASI): poll, owners, and what preview 1's calls do with them.
 */
async function posixFdChecks() {
	const mods = WebAssembly.Module.imports(new WebAssembly.Module(readFileSync(path.join(dir, "posix-fd.wasm")))).map((i) => i.module);
	assert.deepEqual([...new Set(mods)].sort(), ["posix_v0", "wasi_snapshot_preview1"]);
	const fd = "/root/work/posix-fd.wasm";
	for (const [mode, what] of [
		["poll", "what poll tells of pipes, files, terminals and what is not open; times; as many as there may be"],
		["mask", "poll's signal mask: one held back that it lets through, what is ready first, the mask after it"],
		["refused", "the order of errors"],
		["owner", "who is told of urgent data: a process, a group, nobody, one that has ended"],
		["wasi", "in WASI's calls: the open file's flags, rights to seek, appending, renumbering, PF_EXEC and PF_SEARCH"],
		["locks", "record locks end with fd_close and with both of fd_renumber's files"],
		["interrupted", "a signal in the middle of a write that waits for room"],
	]) await check(`posix-fd: ${what}`, `mkdir /tmp/w/pfd && cd /tmp/w/pfd && timeout -s KILL 30 ${fd} ${mode}; rc=$?; rm -r /tmp/w/pfd; exit $rc`, { stdout: `${mode} ok\n`, code: 0 });
	await signalled("posix-fd: a signal ends a poll with EINTR, once; sigfd's descriptor in a list", fd, "signal");
}

/**
 * The terminals of test/wasi/posix.h (posix-tty.c, which imports nothing of
 * its other sections; posix-tty-jobs.c with its processes), on a
 * pseudoterminal of test/wasi/pty.c, beside the guest's own stty.
 */
async function ttyChecks() {
	const tty = "/root/work/posix-tty.wasm", jobs = "/root/work/posix-tty-jobs.wasm";
	const pty = (cmd: string) => `timeout -s KILL 30 /root/work/pty '${cmd}'`;
	// Everything the program shows of a terminal, stty -a shows too.
	const shown = async (what: string, cmd: string, more: string[]) => {
		const r = await sh(pty(`${cmd}; stty -a > /tmp/w/stty.out; ${tty} show > /tmp/w/show.out`) + "; echo \"=== $?\"; cat /tmp/w/show.out; echo ---; cat /tmp/w/stty.out");
		const [show = "", stty = ""] = r.stdout.split("=== ").pop()!.split("---\n"), [code, ...lines] = show.trim().split("\n");
		const has = (l: string) => ` ${stty.replace(/\s+/g, " ")} `.includes(` ${l} `);
		const bad = [...lines, ...more].filter((l) => !has(l));
		if (code === "0" && lines.length > 40 && !bad.length) console.log(`ok   tty: ${what}`);
		else {
			failed++;
			console.log(`FAIL tty: ${what}: exit ${code}, ${lines.length} settings, stty does not show ${JSON.stringify(bad)}\n  stdout: ${JSON.stringify(r.stdout)}\n  stderr: ${JSON.stringify(r.stderr)}`);
		}
	};
	await shown("a new terminal's settings are those stty shows", "true", ["speed 38400 baud;", "icanon", "intr = ^C;"]);
	await shown("... after stty changed them", "stty 9600 -brkint ignbrk istrip inlcr igncr -icrnl ixany ixoff ocrnl onlret cstopb parodd hupcl clocal echonl noflsh tostop -echoe -iexten tab3 intr ^A eol x susp undef",
		["speed 9600 baud;", "-icrnl", "eol = x;", "susp = <undef>;"]);
	await shown("... in raw mode", "stty raw -echo min 0 time 7", ["min = 0;", "time = 7;", "-icanon"]);
	await shown("stty shows what the program set", `${tty} set 19200 igncr -icrnl ixoff -opost cstopb -echo noflsh`,
		["speed 19200 baud;", "igncr", "-icrnl", "ixoff", "-opost", "cstopb", "-echo", "noflsh"]);
	// Settings that POSIX does not have (stty's iutf8, echoctl, echoke, imaxbel, crtscts, werase, lnext) stay.
	const own = "iutf8 imaxbel -echoctl echoprt -echoke crtscts werase ^A lnext ^B rprnt undef";
	await shown("settings that are not POSIX's stay", `stty ${own}; ${tty} set noflsh 9600 && ${tty} raw`,
		["iutf8", "imaxbel", "-echoctl", "echoprt", "-echoke", "crtscts", "werase = ^A;", "lnext = ^B;", "rprnt = <undef>;", "noflsh", "speed 9600 baud;"]);
	for (const [mode, what] of [
		["settings", "every flag, character and speed there and back"],
		["raw", "raw mode, VMIN and back"],
		["flush", "what drops input that was not read; drain, sendbreak"],
		["refused", "pointers and values that do not fit"],
		["grow", "structs of other sizes"],
	]) await check(`tty: ${what}`, `${pty(`${tty} ${mode}`)} | tail -n 1`, { stdout: `${mode} ok\n`, code: 0 });
	await check("tty: a read with VTIME alone ends by itself", pty(`${tty} vtime`), { stdout: /^read ended after (2[5-9]\d|[3-9]\d\d|1\d\d\d) ms\nvtime ok\n$/, code: 0 });
	await check("tty: the console", `${tty} line < /dev/console`, { stdout: "line ok\n", code: 0 });
	// Speeds without a name: pt_getattr() gives PT_SPEED_OTHER, and what is set around them leaves them.
	const other = "/root/work/pty baud";
	await check("tty: a speed that has no name stays", pty(`for s in "12345 0" "12345 777"; do ${other} $s; ${tty} show | head -n 1; ${tty} set noflsh && ${other}; ${tty} set o9600 && ${other}; done`),
		{ stdout: `speed ${0xffffffff} baud;\n12345 12345\n9600 12345\nspeed ${0xffffffff} baud;\n12345 777\n9600 777\n`, code: 0 });
	// In a subshell, which is no session's leader: the port does not become a controlling terminal, hung up at its end.
	await check("tty: a serial port: sizes of a byte, parity, stop bits; as stty has them",
		`( ${tty} uart && ${tty} set cs7 parenb parodd cstopb && stty -a; ${tty} set cs5 -parodd -cstopb && stty -a; stty cs6 parodd; ${tty} show; ${tty} set cs7 cstopb; sleep 1 ) <> /dev/ttyACM0 2>/dev/null | grep -E 'parenb|parodd|^cs'`,
		{ stdout: /^parenb parodd .*cs7 .* cstopb .*\nparenb -parodd .*cs5 .* -cstopb .*\nparenb\nparodd\ncs6\n$/, code: 0 });
	const got = line.callsOf("open").at(-1)?.config;
	if (got?.dataBits === 7 && got.parity === "odd" && got.stopBits === 2) console.log("ok   tty: ... and the other end of the line");
	else {
		failed++;
		console.log(`FAIL tty: the other end of the line has ${JSON.stringify(got)}`);
	}
	await check("tty: what waits until the output is sent: it does, past a child's end; a caught signal", `( stty raw -echo; timeout -s KILL 60 ${jobs} drain ) <> /dev/ttyACM0`, { stdout: "drain ok\n", code: 0 });
	await check("tty: no terminal is ENOTTY, no descriptor EBADF", `cd / && true | ${tty} notty | tail -n 1`, { stdout: "notty ok\n", code: 0 });
	await check("tty: the window's size, as stty has it", pty(`${tty} size; stty rows 33 cols 99; ${tty} size; ${tty} size 50 132 800 600; stty size; ${tty} size`),
		{ stdout: "24 80 0 0\n33 99 0 0\n50 132 800 600\n50 132\n50 132 800 600\n", code: 0 });
	// pty's sh is the session's leader, and its group is in the foreground.
	await check("tty: the foreground group and the session", pty(`echo $$; ${tty} pgrp; true`), { stdout: /^(\d+)\n\1 \1\n$/, code: 0 });
	await check("tty: its name, as tty(1) has it", `${pty(`${tty} name; tty; ${tty} name < /dev/tty`)}; ${tty} name < /dev/console`, { stdout: /^(\/dev\/pts\/\d+)\n\1\n\/dev\/tty\n\/dev\/console\n$/, code: 0 });
	await check("tty: ... not one that another file has, or none", `mkdir /tmp/w/pts && mount -t devpts -o newinstance,ptmxmode=666 none /tmp/w/pts && ${pty(`${tty} name; mount --bind /tmp/w/pts /dev/pts; ${tty} name; umount /dev/pts; ${tty} name`)}; umount /tmp/w/pts; rmdir /tmp/w/pts`,
		{ stdout: /^(\/dev\/pts\/\d+)\nNo such device\n\1\n$/, code: 0 });
	await check("tty: ... of another session's terminal: ENOTTY", pty(`setsid ${tty} other > /tmp/w/other.out; cat /tmp/w/other.out`), { stdout: "other ok\n", code: 0 });
	// Not the shell's own process (`rc`): a session's leader without a terminal would get this one as it opens it.
	await check("tty: a pseudoterminal of its own: both ends, their size and settings, stopped output", `cd /tmp/w/col && { timeout -s KILL 30 ${tty} openpt; rc=$?; exit $rc; }`, { stdout: "openpt ok\n", stderr: /^$/, code: 0 });
	await check("tty: ... none left: EAGAIN", `n=$(cat /proc/sys/kernel/pty/max); echo 0 > /proc/sys/kernel/pty/max; ${tty} openpt | head -n 1; echo $n > /proc/sys/kernel/pty/max`, { stdout: "openpt: 6, want 0\n", code: 0 });
	await check("tty: a session takes its controlling terminal", pty(`${jobs} ctty; true`), { stdout: "ctty ok\n", code: 0 });
	await check("tty: a shell on a pseudoterminal of the program's", `timeout -s KILL 30 ${jobs} emulate`, { stdout: "emulate ok\n", code: 0 });
	await check("tty: a child's controlling terminal, by a flag of the spawn", pty(`${jobs} spawnctty; true`), { stdout: "spawnctty ok\n", code: 0 });
	await check("tty: a job in the foreground from its start, also from the background, not one that fails", pty(`set -m; ${jobs} spawnfg; true`), { stdout: "spawnfg ok\n", code: 0 });
	// By the same rules as cat.wasm in cwdChecks(): the terminals alone change nothing of its paths.
	const both = (cmd: string) => `cd /tmp/w/col && for p in "/root/work/cat.wasm" "${tty} cat"; do ${cmd}; done`;
	const host = (await sh("cat /etc/hostname")).stdout;
	await check("tty: WASI's paths are as without a module: the cwd's, one warning; / after an inherited descriptor 3", both("$p /etc/hostname lib/x 3< /tmp/w/hh"),
		{ stdout: "fake-hostname\nmine\n".repeat(2), stderr: /^(kwwasi: warning: "etc\/hostname" may mean .*\n)\1$/, code: 0 });
	await check("tty: ... with KWWASI_CWD", both("for m in root cwd off; do KWWASI_CWD=$m $p etc/hostname; done"), { stdout: `${host}fake-hostname\n${host}`.repeat(2), stderr: /^$/, code: 0 });
	await check("tty: SIGWINCH for a size that this and another program sets", pty(`${jobs} winch`), { stdout: "winch ok\n", code: 0 });
	await check("tty: job control: a job stopped, the terminal given and taken back", pty(`set -m; ${jobs} jobs; true`), { stdout: "jobs ok\n", code: 0 });
	await check("tty: SIGTTIN caught ends a read from the background, SIGTTOU a write with tostop", `${pty(`set -m; ${jobs} background; true`)} | tail -n 1`, { stdout: "background ok\n", code: 0 });
}

/** The POSIX module's sockets (posix-socket.c). */
async function posixSocketChecks() {
	const dir = "/tmp/w/psock", prog = "/root/work/posix-socket.wasm";
	await sh(`mkdir -p ${dir} && cp ${prog} /tmp/w/`);
	const mode = (what: string, name: string, cmd = `${prog} ${name}`) => check(`socket: ${what}`, `cd ${dir} && timeout -s KILL 60 ${cmd}`, { stdout: `${name} ok\n`, stderr: /^$/, code: 0 });
	for (const [name, what] of [
		["make", "their making, pairs, limits, what is refused, and what is no socket"],
		["addresses", "addresses: cut, too short, of other families, files and names"],
		["local", "local streams and datagrams, a full backlog"],
		["tcp", "TCP with another process, by WASI's own calls too, ends and resets"],
		["connects", "connect without a wait, refused, again, timed out and after a signal"],
		["udp", "UDP, connected and not, to a broadcast address, and to who is gone"],
		["messages", "messages with descriptors, control data that is cut or wrong, the errors' order"],
		["options", "options, their values and lengths, multicast"],
		["urgent", "urgent data and its mark"],
		["waits", "what ends a wait: signals, timeouts, the least and all that is to come; more than fits"],
		["pipes", "SIGPIPE, for whom and from whom"],
		["processes", "a listener that two children share, connections passed back"],
		["interfaces", "the network interfaces"],
	] as const) await mode(what, name);
	await mode("one set of descriptors with the Linux module, whose credentials are left out", "both", "/root/work/posix-socket-linux.wasm both");
	await check("socket: another user's: EACCES", `rm -f ${dir}/root && umask 022 && cd ${dir} && ${prog} root && su nobody -s /bin/sh -c "/tmp/w/posix-socket.wasm denied ${dir}/root"`,
		{ stdout: "root ok\ndenied ok\n", stderr: /^$/, code: 0 });
	await check("socket: ... and no file is left", `ls ${dir}`, { stdout: "root\n", code: 0 });
}

/**
 * The Linux module (test/wasi/linux.h, linux.c, linux-io.c, with the
 * POSIX module's children and signals; linux-alone.c without): sockets, the
 * cwd and what is refused.
 */
async function linuxChecks() {
	const linux = "/root/work/linux.wasm";
	const host = (await sh("cat /etc/hostname")).stdout;
	// Its child is the shell's that exec makes it.
	await check("linux: without the POSIX module: a child, a pipe, a message, paths from /",
		"cd /tmp/w/col && sh -c '(sleep 0.3; exit 7) & exec /root/work/linux-alone.wasm'", { stdout: `${host}fake-hostname\nalone ok\n`, stderr: /^$/, code: 0 });
	await check("linux: one process, set of descriptors and state of signals with the POSIX module", `cd /usr/lib && ${linux} both`, { stdout: "both ok\nboth ok\n", code: 0 });
	await check("linux: another user's program has that user's rights", `cp ${linux} /tmp/w/ && su nobody -s /bin/sh -c "/tmp/w/linux.wasm cred"`, { stdout: "cred ok\n", code: 0 });
	await check("linux: a listener of its own, which a guest process connects to",
		`rm -f /tmp/w/l.ready; ${linux} serve /tmp/w/l.ready 7011 > /tmp/w/l.out & p=$!; for i in $(seq 200); do [ -e /tmp/w/l.ready ] && break; sleep 0.05; done
		echo hello | nc 127.0.0.1 7011; wait $p; echo "exit $?"; cat /tmp/w/l.out`,
		{ stdout: "from wasm: hello\nexit 0\ngot hello\n\nserve ok\n", code: 0 });
	await check("linux: connect to a guest's listener, a receive timeout, a refused connect",
		`{ echo hi; sleep 1; } | nc -l -p 7012 & sleep 0.3; ${linux} client 7012; rc=$?; wait; exit $rc`, { stdout: "got hi\n\nclient ok\n", code: 0 });
	await check("linux: fstat tells a FIFO, a file and a device on stdin", `echo x | ${linux} fstat; ${linux} fstat < /etc/hostname; ${linux} fstat < /dev/null`,
		{ stdout: ["fifo", "file", "chr"].map((t) => `stdin: ${t}\n`).join(""), code: 0 });
	await check("linux: chdir moves AT_FDCWD and a child's cwd, not WASI's paths", `cd /tmp/w/col && ${linux} cwd`, { stdout: `etc/hostname: ${host}/tmp/w/half\ncwd ok\n`, code: 0 });
	for (const [mode, what] of [
		["reconnect", "connect again on the same socket, after a refusal and after a signal"],
		["unixfull", "Unix sockets with a full queue: timeouts, a signal, room again"],
		["atonce", "accept and recvfrom calls that do not wait"],
	]) await check(`linux: ${what}`, `timeout -s KILL 15 ${linux} ${mode}`, { stdout: `${mode} ok\n`, code: 0 });
	await check("linux: socket options that would reach beyond the call's buffers", `/root/work/sockclient ${linux} filter sockopts`, { stdout: "sockopts ok\n", code: 0 });
	await check("linux: a child does not get KWWASI_TCPLISTEN's listener", `KWWASI_TCPLISTEN=127.0.0.1:7013 ${linux} tcplisten`, { stdout: "tcplisten ok\n", code: 0 });
	await check("linux: calls that are not done, arguments that do not fit, kwwasi's own descriptors", `${linux} refused`, { stdout: "refused ok\n", code: 0 });
	await linuxIoChecks();
	const bench = await sh(`${linux} bench 3000`);
	console.log(`     per call: ${bench.stdout.trim().replace("\n", ", ")}`);
	await kwwasiLinuxChecks();
}

/** `has`, and functions that a program imports and this host does not have (has.c). */
async function hasChecks() {
	const logged = hostLogged.length;
	await check("what the POSIX module has; functions that it has not are ENOSYS", "/root/work/has.wasm", { stdout: "has ok\n", stderr: /^$/, code: 0 });
	assert.deepEqual(hostLogged.slice(logged).map((l) => /called (\S+),/.exec(l)?.[1]).sort(),
		["posix_v0.no_such_function", "posix_v0.nor_that", "posix_v0.nor_this", "posix_v0.toString"], "the host's log of those that were called: once each");
	await check("... of the Linux module: exit 126", "/root/work/no-linux.wasm", { stdout: "", stderr: /: imports linux_v0\.no_such_function; only /, code: 126 });
	await check("... of a module that nobody provides: exit 126", "/root/work/no-module.wasm", { stdout: "", stderr: /: imports other_proc_v0\.no_such_function; only /, code: 126 });
	await check("... of one that has a POSIX module's name but for the version: exit 126", "/root/work/no-version.wasm", { stdout: "", stderr: /: imports posix\.no_such_function; only /, code: 126 });
	// Only where threads can be had: threadChecks().
	await check("`has` of wasi-threads' module, and of one that nobody provides", "/root/work/has.wasm wasi && /root/work/has.wasm test_host", { stdout: `${messages ? "0 0" : "0 1"}\n0 0\n`, code: 0 });
	const logged9 = hostLogged.length;
	// It is a program without a module for the rest: "/" takes 3, whatever was there.
	await check("... of a POSIX module that this host does not have: ENOSYS, and no more", "/root/work/no-posix.wasm 3< /etc/hostname", { stdout: "52, 3 is /\n", stderr: /^$/, code: 0 });
	assert.deepEqual(hostLogged.slice(logged9), ["[wasi] /root/work/no-posix.wasm: called posix_none_v9.no_such_function, which this host does not have (ENOSYS)"]);
	await check("... of one for a single section, by another name", "/root/work/no-section.wasm 3< /etc/hostname", { stdout: "52, 3 is /\n", stderr: /^$/, code: 0 });
	await check("... of WASI: ENOSYS, as ever", "/root/work/no-wasi.wasm", { stdout: "52, 3 is /\n", stderr: /^$/, code: 0 });
	await check("the POSIX module's name for something that is no function: exit 126", "/root/work/no-global.wasm", { stdout: "", stderr: /: imports posix_v0\.spawn; only /, code: 126 });
	await check("... of one that this host does not have", "/root/work/no-global9.wasm", { stdout: "", stderr: /: imports posix_none_v9\.spawn; only /, code: 126 });
}

/** An embedder's import module (WasiExecOptions.imports). */
async function importChecks() {
	await check("an import module nobody provides: exit 126", "/root/work/extra.wasm",
		{ stdout: "", stderr: /^kwwasi: \/root\/work\/extra\.wasm: imports test_host\.\w+; only .* are provided\n$/, code: 126 });
	for (const [f, mod] of [["constructor", "constructor"], ["proto", "__proto__"]] as const) await check(`... named ${mod}`, `/root/work/names-${f}.wasm`,
		{ stdout: "", stderr: new RegExp(`names-${f}\\.wasm: imports ${mod}\\.toString; only .* are provided\\n$`), code: 126 });
	const url = (f: string) => new URL(`file://${path.join(dir, f)}`);
	await reserve({ imports: { test_host: url("host.mjs") } });
	await check("... with the embedder's module (imports)", "/root/work/extra.wasm && /root/work/extra.wasm",
		{ stdout: "add 42, name /root/work/extra.wasm tid 0\n".repeat(2), code: 0 });
	await check("... which `has` knows then", "/root/work/has.wasm test_host", { stdout: "0 1\n", code: 0 });
	await check("... Object.prototype's functions are not its own", "/root/work/names-host.wasm", { stdout: "", stderr: /imports test_host\.toString, which the host's import module does not have/, code: 126 });
	await reserve({ imports: { test_host: url("own.mjs"), ["__proto__"]: url("own.mjs") } });
	await check("... but those that it has are, also when it is named __proto__, which `has` knows then",
		"/root/work/names-host.wasm && /root/work/names-proto.wasm && /root/work/has.wasm __proto__ && /root/work/has.wasm constructor", { stdout: "42\n42\n0 1\n0 0\n", stderr: /^$/, code: 0 });
	await reserve({ imports: { ["__proto__"]: url("host.mjs") } });
	await check("... nor when it is named __proto__", "/root/work/names-proto.wasm", { stdout: "", stderr: /imports __proto__\.toString, which the host's import module does not have/, code: 126 });
	await reserve({ imports: { test_host: url("partial.mjs") } });
	await check("... one without a function that the program imports", "/root/work/extra.wasm", { stdout: "", stderr: /imports test_host\.name, which the host's import module does not have/, code: 126 });
	await reserve({ imports: { test_host: url("missing.mjs") } });
	await check("... one that does not load", "/root/work/extra.wasm", { stdout: "", stderr: /missing\.mjs/, code: 126 });
	await reserve({ imports: { posix_none_v9: url("none9.mjs") } });
	await check("... one with a POSIX module's name, which `has` knows then", "/root/work/no-posix.wasm && /root/work/has.wasm posix_none_v9", { stdout: "7, 3 is /\n0 1\n", code: 0 });
	await reserve();
	assert.throws(() => serve(vm, { imports: { wasi_snapshot_preview1: url("host.mjs") } }), /the host's own/);
	for (const m of ["posix_v0", "linux_v0"]) assert.throws(() => serve(vm, { imports: { [m]: url("host.mjs") } }), /the host's own/);
}

/** The Linux module's descriptor calls (linux-io.c), by the module's own checks. */
async function linuxIoChecks() {
	const io = "/root/work/linux-io.wasm";
	const host = (await sh("cat /etc/hostname")).stdout;
	await check("linux: sendmsg and recvmsg: descriptors, credentials, names, truncation, what is refused", `${io} msg`, { stdout: "msg ok\n", code: 0 });
	await check("linux: a descriptor passed to another WASI program", `${io} pass`, { stdout: `${host}pass ok\n`, code: 0 });
	await check("linux: epoll", `${io} epoll-calls`, { stdout: "epoll ok\n", code: 0 });
	await check("linux: eventfd and timerfd", `${io} timer`, { stdout: "timer ok\n", code: 0 });
	await check("linux: the POSIX module's sigfd in epoll", `${io} sigfd`, { stdout: "sigfd ok\n", code: 0 });
	await check("linux: flock, F_OFD_ and F_SETLK locks", `${io} locks`, { stdout: "locks ok\n", code: 0 });
	await check("linux: urgent data: its mark, poll, SIGURG to the owner; no SIGPIPE from a socket", `timeout -s KILL 30 ${io} urgent`, { stdout: "urgent ok\n", code: 0 });
	await check("linux: listeners, whoever's", `nc -l -p 7014 & p=$!; for i in $(seq 100); do grep -q ':1B66 .* 0A ' /proc/net/tcp && break; sleep 0.05; done; timeout -s KILL 30 ${io} listeners && ${io} listening 7014; kill $p; wait`, { stdout: "listeners ok\n1\n", code: 0 });
	await check("linux: an interface's name, sched_setaffinity, SO_RCVTIMEO_NEW and SO_SNDTIMEO_NEW", `timeout -s KILL 30 ${io} net`, { stdout: "net ok\n", code: 0 });
	for (const mode of ["ppoll", "recvmsg", "sendmsg", "sendmsg-dgram", "epoll", "timerfd", "flock", "ofd", "sock_accept", "sock_recv", "sock_send", "fd_write"]) {
		await signalled(`linux: a signal ends a blocked ${mode} with EINTR`, io, mode);
	}
}

/**
 * kwwasi's own checks of both modules' requests, from a host of this
 * test's own that makes none: refused before OP_EXTEND, oversized, cut short,
 * a length its bytes do not have; and it goes on serving.
 */
async function kwwasiLinuxChecks() {
	wasi.close();
	await until(quiet, 2000, "the idle workers to end");
	const listener = vm.vsock!.listen(1021);
	const bad: string[] = [];
	try {
		const run = sh("/root/work/hello.wasm");
		const conn = (await listener.accept())!;
		const w = conn.writable.getWriter(), next = frames(conn);
		assert.equal((await next()).op, 1); // START
		const ask = async (what: string, f: Uint8Array, errno: number) => {
			void w.write(f);
			const r = await next();
			const got = new DataView(r.payload.buffer).getInt32(0, true);
			if (r.op !== 2 || got !== errno || (errno && r.payload.length !== 4)) bad.push(`${what}: op ${r.op}, errno ${got}, ${r.payload.length} bytes, want ${errno}`);
		};
		const SYSCALL = 45, SPAWN = 46, HAS = 50, IN = 1, OUT = 2, getcwd = 17, getpid = 172, chdir = 49;
		void w.write(frame(4, 0)); // MODULE: have it
		await ask("a syscall before OP_EXTEND", frame(SYSCALL, getpid, 0), 38);
		await ask("a spawn before OP_EXTEND", frame(SPAWN, 0, 0), 38);
		void w.write(frame(8, 1)); // OP_EXTEND, EXTEND_PATHS
		await ask("getpid", frame(SYSCALL, getpid, 0), 0);
		await ask("is getpid done", frame(HAS, getpid, 0), 0);
		await ask("is execve", frame(HAS, 221, 0), 38);
		await ask("is what is not said", frame(HAS, getpid), 22);
		await ask("an output of 4 GiB", frame(SYSCALL, getcwd, 2, OUT, 0xffffffff, 0, 0, 0, 0, 0xffffffff, 0), 7);
		await ask("two outputs whose sum wraps", frame(SYSCALL, 199, 4, OUT, 0x80000000, 0, 0, OUT, 0x80000000, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), 7);
		await ask("an input whose bytes are not there", frame(SYSCALL, chdir, 1, IN, 4096, 0, 0, 0x706d742f), 22);
		await ask("arguments cut short", frame(SYSCALL, getcwd, 2, OUT, 16), 22);
		await ask("a million arguments", frame(SYSCALL, getcwd, 1000000), 22);
		await ask("an unknown kind", frame(SYSCALL, chdir, 1, 7, 4, 0, 0, 0), 22);
		await ask("an empty spawn", frame(SPAWN), 22);
		await ask("a spawn with a string beyond its end", frame(SPAWN, 0, 0, 0, 0, 0, 0, 0, 0xffffffff), 22);
		await ask("a spawn with 2^32-1 arguments", frame(SPAWN, 0, 0, 0, 0, 0, 0, 0, 1, 0, 1, 0, 0xffffffff), 22);
		// Messages: a control message's length is 64 bits, and own descriptors (512, the connection) are nobody's to send.
		const INOUT = 3, sendmsg = 211, recvmsg = 212;
		const send = (...control: number[]) => frame(SYSCALL, sendmsg, 5, 0, 0, 1, 0, 0, 0, 0, 0, IN, 4, 0, 0, IN, control.length * 4, 0, 0, 0, 0, 0, 0, 0x61616161, ...control);
		await ask("a control message with a length of 2^64-1", send(0xffffffff, 0xffffffff, 1, 1, 1), 22);
		await ask("... of 0", send(0, 0, 1, 1), 22);
		await ask("... longer than its bytes", send(24, 0, 1, 1, 1), 22);
		await ask("... cut in its header", send(16, 0, 1), 22);
		await ask("kwwasi's connection as SCM_RIGHTS", send(20, 0, 1, 1, 512), 9);
		await ask("... after one that is the program's", send(24, 0, 1, 1, 1, 512), 9);
		await ask("... in a second message", send(20, 0, 1, 1, 1, 0, 20, 0, 1, 1, 512), 9);
		await ask("a recvmsg of 4 GiB of control", frame(SYSCALL, recvmsg, 6, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, OUT, 0xffffffff, 0, 0, OUT, 12, 0, 0, 0, 0, 0, 0), 7);
		await ask("a recvmsg into an input", frame(SYSCALL, recvmsg, 6, 0, 0, 1, 0, 0, 0, 0, 0, IN, 4, 0, 0, 0, 0, 0, 0, OUT, 12, 0, 0, 0, 0, 0, 0, 0), 22);
		await ask("a recvmsg without a result", frame(SYSCALL, recvmsg, 6, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), 14);
		await ask("epoll_pwait for 2^31-1 events", frame(SYSCALL, 22, 6, 0, 0, 1, 0, OUT, 16, 0, 0, 0, 0, 0x7fffffff, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 8, 0), 14);
		await ask("epoll_ctl on kwwasi's connection", frame(SYSCALL, 21, 4, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 512, 0, IN, 16, 0, 0, 1, 0, 0, 0), 9);
		await ask("an F_OFD_SETLK of 16 bytes", frame(SYSCALL, 25, 3, 0, 0, 1, 0, 0, 0, 37, 0, IN, 16, 0, 0, 0, 0, 0, 0), 14);
		await ask("an F_OFD_GETLK whose bytes are not there", frame(SYSCALL, 25, 3, 0, 0, 1, 0, 0, 0, 36, 0, INOUT, 32, 0, 0, 0), 22);
		// A spawn of "x" as others: flags, pgroup, umask, mask, defaults, path, cwd, no argv, no envp, no actions, then uid, gid, n, groups.
		const spawnAs = (flags: number, ...ids: number[]) => {
			const f = frame(SPAWN, flags, 0, 0, 0, 0, 0, 0, 4, 0x0078782f, 1, 0, 0, 0, 0, ...ids); // path "/xx", cwd "" (its NUL below)
			const at = 8 + 10 * 4 + 1; // the cwd's one byte: the words after it move up
			const b = new Uint8Array(f.length - 3);
			b.set(f.subarray(0, at));
			b.set(f.subarray(at + 3), at);
			new DataView(b.buffer).setUint32(4, b.length - 8, true);
			return b;
		};
		await ask("a spawn with no ids where its flags promise them", spawnAs(32), 22);
		await ask("a spawn with 2^30 groups and none there", spawnAs(32, 0, 0, 0x40000000), 22);
		await ask("a spawn with more groups than its bytes", spawnAs(32, 0, 0, 3, 1, 2), 22);
		await ask("a spawn with an unknown flag", spawnAs(4096, 0, 0, 0), 22);
		await ask("a spawn with a terminal and no session", spawnAs(256, 0), 22);
		await ask("a spawn with no terminal where its flags promise one", spawnAs(512), 22);
		await ask("a spawn with kwwasi's connection as its terminal", spawnAs(512, 512), 9);
		await ask("an exec with nothing but its flags", frame(51, 1), 22);
		await ask("an exec with more arguments than its bytes", frame(51, 0, 0, 0, 0, 0, 0, 0, 1, 0x00000100, 0x00000000, 9), 22);
		await ask("a spawn as another, of no program", spawnAs(56, 1, 1, 1, 1), 2);
		await ask("an exec with a session", (() => {
			const f = spawnAs(2);
			f[0] = 51;
			return f;
		})(), 22);
		await ask("setids of nothing", frame(52), 22);
		await ask("setgroups with more than its bytes", frame(52, 4, 3, 1, 2), 22);
		await ask("... of 2^30", frame(52, 4, 0x40000000), 22);
		await ask("an id that is none", frame(52, 5, 0, 0, 0), 22);
		const WAIT = 58, OPEN = 59, FDFLAGS = 60, LIMIT = 61;
		await ask("a sigaction without its flags", frame(47, 10, 2), 22);
		await ask("a wait cut short", frame(WAIT, 0, 0), 22);
		await ask("a wait for nothing", frame(WAIT, 0, 0, 1), 22);
		await ask("a wait for a pidfd", frame(WAIT, 3, 1, 9), 22);
		await ask("a wait without a child", frame(WAIT, 0, 0, 9), 10);
		await ask("an open without a path", frame(OPEN, 0, 0, 0), 22);
		await ask("an open with a path without an end", frame(OPEN, 0, 0, 0, 0x706d742f), 22);
		await ask("an open at kwwasi's connection", frame(OPEN, 512, 0, 0, 0x2e), 9);
		await ask("the flags of kwwasi's connection", frame(FDFLAGS, 512, 0, 0), 9);
		await ask("... to set", frame(FDFLAGS, 512, 1, 0), 9);
		await ask("flags that are none", frame(FDFLAGS, 1, 1, 4), 22);
		await ask("a limit that is the host's to tell", frame(LIMIT, 5), 22);
		await ask("a signal mask cut short", frame(53, 0, 1), 22);
		// The sockets' requests: 96 on.
		const ADDR = 96, ACCEPT = 97, SEND = 98, RECV = 99, MARK = 100;
		await ask("a bind without an address", frame(ADDR, 0, 1), 22);
		await ask("... with one longer than any", frame(ADDR, 0, 1, ...Array(33).fill(1)), 22);
		await ask("... of kwwasi's connection", frame(ADDR, 0, 512, 1), 9);
		await ask("an accept cut short", frame(ACCEPT, 1), 22);
		await ask("... at kwwasi's connection", frame(ACCEPT, 512, 0), 9);
		await ask("a send cut short", frame(SEND, 1, 0, 0, 0), 22);
		await ask("a send with a name longer than any", frame(SEND, 1, 0, 0, 0, 132, 0, ...Array(40).fill(1)), 22);
		await ask("... than its bytes", frame(SEND, 1, 0, 0, 0, 16, 0, 1), 22);
		await ask("a send with 2^30 descriptors", frame(SEND, 1, 0, 0, 0, 0, 0x40000000), 22);
		await ask("... with more than its bytes", frame(SEND, 1, 0, 0, 0, 0, 2, 1), 22);
		await ask("a send to kwwasi's connection", frame(SEND, 512, 0, 0, 0, 0, 0, 1), 9);
		await ask("a receive cut short", frame(RECV, 1, 0, 0), 22);
		await ask("... of 4 GiB", frame(RECV, 1, 0, 0, 0xffffffff, 0), 22);
		await ask("... from kwwasi's connection", frame(RECV, 512, 0, 0, 4, 0), 9);
		await ask("a mark of nothing", frame(MARK), 22);
		await ask("... of kwwasi's connection", frame(MARK, 512), 9);
		await ask("getpid after them", frame(SYSCALL, getpid, 0), 0);
		void w.write(frame(3, 5)); // EXIT
		const r = await run;
		if (r.exitCode !== 5) bad.push(`exit ${r.exitCode}, ${JSON.stringify(r.stderr)}`);
		// A blocked call ends with the connection: an epoll_pwait for ever on an empty set, a lock that this open file description's sibling holds.
		const blocked: Array<[string, Uint8Array[], Uint8Array]> = [
			["epoll_pwait", [frame(SYSCALL, 20, 1, 0, 0, 0, 0)], frame(SYSCALL, 22, 6, 0, 0, 4, 0, OUT, 16, 0, 0, 0, 0, 1, 0, 0, 0, 0xffffffff, 0xffffffff, 0, 0, 0, 0, 0, 0, 8, 0)],
			["recvmsg", [frame(SYSCALL, 199, 4, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, OUT, 8, 0, 0)],
				frame(SYSCALL, recvmsg, 6, 0, 0, 4, 0, 0, 0, 0, 0, OUT, 4, 0, 0, 0, 0, 0, 0, OUT, 12, 0, 0, 0, 0, 0, 0)],
			["the POSIX module's recvfrom", [frame(SYSCALL, 199, 4, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, OUT, 8, 0, 0)], frame(RECV, 4, 0, 0, 16, 0xffffffff)],
			["flock", [frame(SYSCALL, 32, 2, 0, 0, 0, 0, 0, 0, 2, 0)], frame(SYSCALL, 32, 2, 0, 0, 1, 0, 0, 0, 2, 0)],
		];
		for (const [what, setup, call] of blocked) {
			for (const how of ["reset", "exit"]) {
				const run = sh("touch /tmp/w/lock3; /root/work/hello.wasm < /tmp/w/lock3 3>&- > /tmp/w/lock3");
				const conn = (await listener.accept())!;
				const w = conn.writable.getWriter(), next = frames(conn);
				await next(); // START
				void w.write(concat(frame(4, 0), frame(8)));
				for (const f of setup) {
					void w.write(f);
					const r = await next(), errno = new DataView(r.payload.buffer).getInt32(0, true);
					if (errno) bad.push(`${what}'s setup: errno ${errno}`);
				}
				void w.write(call).catch(() => {});
				if (await Promise.race([next().then(() => true, () => true), sleep(300)])) bad.push(`${what} did not block`);
				if (how === "reset") conn.reset();
				else void w.write(frame(3, 9));
				const r = await Promise.race([run, sleep(5000).then(() => undefined)]);
				if (!r) bad.push(`${what} went on after the host's ${how}`);
				else if (r.exitCode !== (how === "reset" ? 126 : 9)) bad.push(`${what}, ${how}: exit ${r.exitCode}, ${JSON.stringify(r.stderr)}`);
			}
		}
	} finally {
		listener.close();
		wasi = serve(vm);
	}
	if (!bad.length) console.log("ok   kwwasi's own checks of requests from a host that makes none");
	else {
		failed++;
		console.log(`FAIL kwwasi's own checks: ${bad.join("; ")}`);
	}
}

/**
 * kwwasi sends the module's identity and the bytes only when the host has
 * not compiled them for that identity, and never for a file changed less
 * than 2 s ago (kwwasi.c, UNSETTLED).
 */
async function moduleChecks() {
	const runs = async (name: string, cmd: string, stdout: string, sent: number) => {
		const r0 = wasi.stats.received;
		const r = await sh(cmd);
		const got = wasi.stats.received - r0;
		if (r.stdout === stdout && r.exitCode === 0 && got === sent) console.log(`ok   ${name}`);
		else {
			failed++;
			console.log(`FAIL ${name}: ${JSON.stringify(r.stdout)} ${JSON.stringify(r.stderr)} exit ${r.exitCode}, ${got} modules sent, want ${JSON.stringify(stdout)} and ${sent}`);
		}
	};
	// Until kwwasi takes the file as settled: by the guest's clock, which may be 0.1 s behind the host's (whole seconds, so 3 for over 2 s).
	const settle = async (file: string) => {
		const r = await sh(`for i in $(seq 100); do [ $(($(date +%s) - $(stat -c %Z ${file}))) -ge 3 ] && exit; sleep 0.1; done; exit 1`);
		assert.equal(r.exitCode, 0, `${file} is not 2 s old after 10 s: ${r.stderr}`);
	};
	const A = "variant A\n", B = "variant B\n";
	const v = "/tmp/w/v.wasm";
	await sh(`cp /root/work/verA.wasm ${v} && chmod +x ${v}`);
	await runs("a module changed just now is sent each time", `${v} && ${v}`, A + A, 2);
	await settle(v);
	await runs("one that has not changed for 2 s is sent once", `${v} && ${v} && ${v}`, A + A + A, 1);
	await runs("rewritten in place three times in a row, same size: sent each time",
		`cat /root/work/verB.wasm > ${v} && ${v} && cat /root/work/verA.wasm > ${v} && ${v} && cat /root/work/verB.wasm > ${v} && ${v}`, B + A + B, 3);
	await runs("replaced by a rename", `cp /root/work/verA.wasm /tmp/w/n.wasm && chmod +x /tmp/w/n.wasm && mv /tmp/w/n.wasm ${v} && ${v}`, A, 1);
	const cached = wasi.stats.cached;
	await runs("another file with the same bytes", `cp ${v} /tmp/w/w.wasm && /tmp/w/w.wasm`, A, 1);
	if (wasi.stats.cached === cached) console.log(`ok   ... shares the compiled module (${cached} kept)`);
	else {
		failed++;
		console.log(`FAIL a copy compiled again: ${cached} modules kept before, ${wasi.stats.cached} after`);
	}
	// A host file system: the host's edits show once the mount's attribute cache (1 s) expires.
	const hv = path.join(dir, "v9.wasm"), g = "/mnt/kw/v9.wasm";
	copyFileSync(path.join(dir, "verA.wasm"), hv);
	await settle(g);
	await runs("on a 9p mount: sent once", `${g} && ${g}`, A + A, 1);
	writeFileSync(hv, readFileSync(path.join(dir, "verB.wasm")));
	await sleep(1100);
	await runs("rewritten in place by the host", g, B, 1);
	copyFileSync(path.join(dir, "verA.wasm"), path.join(dir, "n9.wasm"));
	renameSync(path.join(dir, "n9.wasm"), hv);
	await sleep(1100);
	await runs("replaced by a rename on the host", g, A, 1);
}

/**
 * Snapshots with a program computing, one waiting for its stdin, one
 * blocked writing to a full pipe and (shared path) one with two threads
 * computing: they are not blocked, one without stop
 * leaves the three running, the programs' workers end when the machine
 * stops, and in the resumed machine kwwasi
 * finds its connection reset and exits 126.
 */
async function snapshotCheck() {
	const names = messages ? ["l", "c", "p"] : ["l", "c", "p", "t"], n = names.length;
	await sh(`rm -f /tmp/w/*.rc
		(/root/work/loop.wasm 100000000000 >/tmp/w/l.out 2>/tmp/w/l.err; echo $? > /tmp/w/l.rc) >/dev/null 2>&1 &
		sleep 100000 | (/root/work/cat.wasm >/tmp/w/c.out 2>/tmp/w/c.err; echo $? > /tmp/w/c.rc) >/dev/null 2>&1 &
		(/root/work/calls.wasm copy 4096 </dev/zero 2>/tmp/w/p.err; echo $? > /tmp/w/p.rc) | sleep 100000 >/dev/null 2>&1 &
		${messages ? "" : "(/root/work/threads.wasm spin 2 >/dev/null 2>/tmp/w/t.err; echo $? > /tmp/w/t.rc) >/dev/null 2>&1 &"}`);
	await until(() => wasi.stats.running === n && wasi.stats.threads === 2 * (n - 3), 10000, `${n} programs running`);
	await sleep(300);
	// In a worker only a snapshot with commit may have host file systems, and these have none.
	if (worker) await vm.mounts.get("/mnt/kw")!.unmount();
	const old = wasi;
	// One without stop: the guest and the programs go on.
	await vm.snapshot();
	await sleep(200);
	if (old.stats.running === n && old.stats.workers - old.stats.idle === n + 2 * (n - 3)) console.log(`ok   a snapshot without stop leaves the ${n} programs running`);
	else {
		failed++;
		console.log(`FAIL a snapshot without stop: ${JSON.stringify(old.stats)}`);
	}
	const t = performance.now();
	const snap = await vm.snapshot({ stop: true });
	console.log(`ok   snapshot with ${n} programs running, in ${((performance.now() - t) / 1000).toFixed(2)} s`);
	await until(() => old.stats.running === 0 && old.stats.workers === 0 && old.stats.channels === 0, 2000, "the stopped machine's program workers to end");
	console.log(`ok   the stopped machine's program workers ended (stats ${JSON.stringify(old.stats)})`);
	const vm2 = await createKernel({ kernel, distro, worker, log: () => {}, ...(worker ? {} : { mounts: mounts() }), restore: snap });
	try {
		wasi = serve(vm2);
		for (let i = 0; ; i++) {
			const r = await vm2.exec("sh", ["-c", `cd /tmp/w && cat ${names.map((x) => `${x}.rc`).join(" ")} 2>/dev/null`], { user: "root" });
			if (r.stdout.split("\n").filter(Boolean).length === n) break;
			if (i > 100) {
				const ps = await vm2.exec("sh", ["-c", "ps; cat /tmp/w/*.err"], { user: "root" });
				throw new Error(`kwwasi still running after the restore: ${r.stdout}\n${ps.stdout}`);
			}
			await sleep(100);
		}
		const r = await vm2.exec("sh", ["-c", `cd /tmp/w && cat ${names.map((x) => `${x}.rc`).join(" ")} ${names.map((x) => `${x}.err`).join(" ")}`], { user: "root" });
		try {
			const lost = "kwwasi: lost the connection to the host \\([^)]+\\): [^\\n]*snapshot[^\\n]*\\n";
			assert.match(r.stdout, new RegExp(`^${"126\\n".repeat(n)}${lost.repeat(n)}$`));
			console.log(`ok   after the restore the ${n} kwwasi exit 126 (computing, waiting for stdin, blocked writing to a full pipe${n > 3 ? ", with threads" : ""}): ${JSON.stringify(r.stdout.split("\n")[n])}`);
		} catch (e) {
			failed++;
			console.log(`FAIL after the restore: ${(e as Error).message}`);
		}
		const h = await vm2.exec("sh", ["-c", "/root/work/hello.wasm"], { user: "root" });
		if (h.exitCode === 41) console.log("ok   a program runs in the resumed machine");
		else {
			failed++;
			console.log(`FAIL a program in the resumed machine: exit ${h.exitCode}, ${JSON.stringify(h.stderr)}`);
		}
	} finally {
		await vm2.stop();
	}
	// That program's worker was idle (kept for the next one); the machine's stop ends it, without close().
	await until(() => wasi.stats.workers === 0, 2000, "the resumed machine's idle worker to end at its stop");
	console.log(`ok   stopping the resumed machine ended its idle worker (stats ${JSON.stringify(wasi.stats)})`);
}
console.log(failed ? `${failed} failure(s)` : "all passed");
process.exit(failed ? 1 : 0);
