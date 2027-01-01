// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// The public createKernel() API on the bundled kernel (unkernel.wasm), inline
// and (where marked) also with `worker: true`, whose input and frames go
// through shared memory on Node unless `shared: false` (marked "worker,
// messages"). Most tests boot it without a distro, into the base
// shell (busybox and the kw tools); those marked "Alpine" boot the Alpine
// image and skip when it is not built.
//
//   node --test test/api.test.ts                       # from source (js/node.ts)
//   UNKERNEL_DIST=1 node --test test/api.test.ts       # the built package ("unkernel" -> dist/)
//   UNKERNEL_TEST_WISP=wss://... ...                  # also a Wisp server on the internet (sent Origin: http://localhost)
//   UNKERNEL_TEST_KERNEL=path ...                      # another bundle instead of the bundled kernel
//   UNKERNEL_TEST_DISTRO_DIR=dir ...                   # where alpine.erofs is (default vendor/build/distro)
//   UNKERNEL_MKFS_EROFS=path ...                       # mkfs.erofs for the erofs test (default vendor/toolchain/erofs-utils/bin/mkfs.erofs)
//   UNKERNEL_TEST_CPUS=n ...                           # CPUs for an SMP kernel under test (the bundle's SMP kernel for n > 1)
//   UNKERNEL_TEST_CONCURRENCY=n ...                    # tests at once (default: the number of cores; 1 = in order)
//
// The tests run concurrently, each kernel stopped by its own test's cleanup. A
// suite marked "one kernel" boots once and runs its tests in order on it.
import test, { after, before, describe } from "node:test";
import assert from "node:assert/strict";
import { existsSync, lstatSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, symlinkSync, writeFileSync } from "node:fs";
import { execFile } from "node:child_process";
import { createHash } from "node:crypto";
import { createServer } from "node:http";
import type { AddressInfo } from "node:net";
import { availableParallelism, tmpdir } from "node:os";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { promisify } from "node:util";
import { setFlagsFromString } from "node:v8";
import { runInNewContext } from "node:vm";
import { Worker } from "node:worker_threads";
import type { KernelHandle, PipeOptions, Subprocess } from "../js/node.ts";

const spec = process.env.UNKERNEL_DIST ? "unkernel" : "../js/node.ts";
const sdk: typeof import("../js/node.ts") = await import(spec);
const { createKernel, ConsoleRouter, NetStack, directBackend, wispBackend, FileDisk, bundledBoot, bundledKernelUrl, createImageFromKwsparse, MemoryFs, nodeFs, readGuestFile, writeGuestFile } = sdk;
type Instance = Awaited<ReturnType<typeof createKernel>>;
type CameraPixelFormat = import("../js/node.ts").CameraPixelFormat;
type CameraFormat = import("../js/node.ts").CameraFormat;
/** The kernel under test: UNKERNEL_TEST_KERNEL (a bundle, e.g. from a build of your own), else the bundled one. */
const testKernel = process.env.UNKERNEL_TEST_KERNEL ? path.resolve(process.env.UNKERNEL_TEST_KERNEL) : undefined;
const kernelFile = testKernel ?? fileURLToPath(bundledKernelUrl);
/** UNKERNEL_TEST_CPUS: CPUs to offer an SMP kernel under test. */
const testCpus = Number(process.env.UNKERNEL_TEST_CPUS) || undefined;
/** Kernel messages a restored machine must not show (a WARN, an RCU stall, an idle state out of balance, a hung task). */
const KERNEL_TROUBLE = "WARNING|BUG|INFO: rcu| stall|not watching|blocked for more|Oops|Call trace|NOHZ";
/** The kernel under test compiled once by the test (a Module skips the SMP patch, so this applies it for UNKERNEL_TEST_CPUS > 1). */
const compileTestKernel = () => sdk.loadKernelModule(readFileSync(kernelFile), { smp: (testCpus ?? 1) > 1 });

/** The shell prompts: the base shell's (guest/base/initramfs/etc/profile), Alpine's (guest/distro/alpine/rootfs). */
const PROMPT = /base\x1b\[0m \S* # |⇒/;
/**
 * A shell command that prints nproc once the guest has `n` CPUs online (at most 10 s): an SMP kernel
 * brings its other CPUs up after boot, so a console shell right at its prompt may still see fewer.
 */
const nprocAt = (n: number) => `i=0; while [ $(nproc) -lt ${n} ] && [ $i -lt 1000 ]; do usleep 10000; i=$((i+1)); done; nproc`;
const CONCURRENCY = Number(process.env.UNKERNEL_TEST_CONCURRENCY) || availableParallelism();

/** Does the kernel under test have kwvsock (net/vmw_vsock/kwvsock.c) and kwshm (drivers/misc/kwshm.c)? */
const kernelBytes = readFileSync(kernelFile);
/** The Alpine image for the tests that need a distro (erofs if the kernel has it, else ext4), or a reason to skip them. */
const distroDir = path.resolve(process.env.UNKERNEL_TEST_DISTRO_DIR ?? fileURLToPath(new URL("../vendor/build/distro/", import.meta.url)));
const alpine = (kernelBytes.includes("cannot find valid erofs superblock") ? ["erofs", "ext4"] : ["ext4", "erofs"])
	.map((f) => path.join(distroDir, `alpine.${f}`)).find((f) => existsSync(f));
const noAlpine = !alpine && `no ${path.join(distroDir, "alpine.erofs")} (kernel/build.sh distro alpine)`;
/** mkfs.erofs for the erofs compression test: the pinned build the distro images use (guest/tools/erofs-utils.sh). */
const mkfsErofs = process.env.UNKERNEL_MKFS_EROFS ?? fileURLToPath(new URL("../vendor/toolchain/erofs-utils/bin/mkfs.erofs", import.meta.url));
const kernelModule = await WebAssembly.compile(kernelBytes);
const kernelImports = WebAssembly.Module.imports(kernelModule);
/** 9p adds no import; its client's version string is in the kernel only with NET_9P (kw_defconfig). */
const kernelHas9p = kernelBytes.includes("9P2000.L");
const kernelHasVsock = kernelImports.some((i) => i.name === "wasm_driver_vsock_init");
const kernelHasShm = kernelImports.some((i) => i.name === "wasm_driver_shm_init");
/** Was kwemu built with its JIT tier (kw_host_jit_*)? kernel/build.sh builds it unless KWEMU_JIT=0 (.agents/a64/jit.md). */
const kernelHasJit = kernelImports.some((i) => i.name === "kw_host_jit_caps");
/** Does the bundle carry the SMP kernel (its patch; kernel.md, Two kernels)? */
const hasSmpPatch = WebAssembly.Module.customSections(kernelModule, "unkernel.kernel.smp.kwpatch").length > 0;
/** The capture tests' guest programs (guest/src/test/kwrec.c, kwcap.c), or a reason to skip them: a release bundle (KW_RELEASE=1, the release's package test) has them only in base-test.cpio. */
const bundleInitrd = Buffer.from(bundledBoot(kernelModule).initrd ?? []);
const noCaptureTools = !(bundleInitrd.includes("usr/bin/kwrec") && bundleInitrd.includes("usr/bin/kwcap")) && "the bundle's initramfs has no kwrec and kwcap (a release build)";

type BootOptions = NonNullable<Parameters<typeof createKernel>[0]>;
/**
 * With UNKERNEL_TEST_CPUS > 1, the SMP kernel boot() boots on more than one CPU unless a test gives a kernel: derived
 * from the bundle and compiled once here. Given the bundle, createKernel() derives it at every such boot on this
 * thread (about 0.2 s of patching), and the suite's boots at once held this thread, where the inline kernels and the
 * device sources run, for 3 s and more. sharedKernel() still boots the bundle.
 */
const smpTestKernel = (testCpus ?? 1) > 1 ? await compileTestKernel() : undefined;
// A failed assertion must not leave a kernel running (it would keep the test process alive).
// Each test stops its own kernels: a shared afterEach would stop the kernels of tests still running.
const boot = async (t: { after(fn: () => unknown): void }, opts: BootOptions) => {
	const kernel = smpTestKernel && (opts.cpus ?? testCpus ?? 1) > 1 ? smpTestKernel : testKernel;
	const vm = await createKernel({ kernel, cpus: testCpus, ...opts });
	t.after(() => vm.stop({ reason: "test cleanup" }));
	return vm;
};
/** One kernel for the tests of the calling suite, which then run in order on it; stopped when the suite ends. */
function sharedKernel(opts: () => BootOptions) {
	const k = {} as { vm: Instance } & ReturnType<typeof screen>;
	before(async () => {
		k.vm = await createKernel({ kernel: testKernel, cpus: testCpus, ...opts() });
		Object.assign(k, screen(k.vm));
	});
	after(async () => { await k.vm?.stop({ reason: "test cleanup" }); });
	return k;
}
const MODES = [{ worker: false, name: "inline" }, { worker: true, name: "worker" }] as const;
/** Also worker mode with messages for console and evdev input and frames (the transport of a browser page that is not cross-origin isolated). */
const TRANSPORTS = [
	{ worker: false, shared: undefined, name: "inline", transport: "inline" },
	{ worker: true, shared: undefined, name: "worker", transport: "shared" },
	{ worker: true, shared: false, name: "worker, messages", transport: "messages" },
] as const;

/** Collects console text and lets a test wait for a pattern. */
function screen(vm: Instance) {
	const dec = new TextDecoder();
	const s = { text: "" };
	let exit: string | undefined;
	void vm.exited.then((r) => { exit = r.reason; });
	const reader = vm.output.getReader();
	void (async () => {
		for (;;) {
			const { done, value } = await reader.read();
			if (done) break;
			s.text += dec.decode(value, { stream: true });
		}
	})();
	const waitFor = async (re: RegExp, from = 0, ms = 60000) => {
		const end = Date.now() + ms;
		while (!re.test(s.text.slice(from))) {
			if (Date.now() > end) throw new Error(`timeout waiting for ${re}; screen tail:\n${s.text.slice(-1500)}`);
			if (exit !== undefined) throw new Error(`kernel exited (${exit}) waiting for ${re}`);
			await new Promise((r) => setTimeout(r, 50));
		}
	};
	return { s, waitFor };
}
/**
 * The value of a guest's background counter, a loop of `echo $i > FILE`; `read` gives `cat FILE`'s output. The echo
 * truncates the file before it writes, so a read in between finds it empty: read again then (a fork per write instead,
 * an atomic rename, would load the guest, and inline this thread, much more).
 */
async function readCounter(read: () => Promise<string>): Promise<number> {
	for (let i = 0; ; i++) {
		const v = (await read()).trim();
		if (v || i >= 50) return Number(v);
	}
}
/** Waits until a device callback has recorded `ev` (anywhere in `events`: a slow host's later events do not hide it). */
async function waitEvent(events: string[], ev: string, ms = 60000) {
	const end = Date.now() + ms;
	while (!events.includes(ev)) {
		if (Date.now() > end) throw new Error(`timeout waiting for ${JSON.stringify(ev)}; events: ${JSON.stringify(events)}`);
		await new Promise((r) => setTimeout(r, 20));
	}
}

/**
 * Tests that `ownerThread()` defers to their own suite after the concurrent one, where they run alongside each other
 * only: worker-mode capture from a source on this thread (sound in's read(), the camera's read()). The worker records
 * silence or a black frame wherever this thread answers late, and with the whole suite at once it runs every inline
 * kernel: there a source on it fell 200 ms or more behind (2026-12-01).
 */
const ownerThreadTests: Array<() => void> = [];
/** Registers `register`'s test now, or with a source on this thread (`onThread`) after the concurrent suite. */
const ownerThread = (onThread: boolean, register: () => void) => (onThread ? void ownerThreadTests.push(register) : register());

describe("api", { concurrency: CONCURRENCY }, () => {
	for (const { worker, shared, name } of TRANSPORTS) test(`multipart HTTP disk specs reach the guest read-only (${name})`, async (t) => {
		const partSize = 32768;
		const image = Uint8Array.from({ length: 81920 }, (_, i) => (i * 7 + (i >> 9)) & 255);
		const server = createServer((req, res) => {
			const index = Number(req.url?.slice(1));
			const m = /^bytes=(\d+)-(\d+)$/.exec(req.headers.range ?? "");
			if (!Number.isInteger(index) || index < 0 || index > 2 || !m) { res.writeHead(404); res.end(); return; }
			const part = image.subarray(index * partSize, (index + 1) * partSize);
			const start = Number(m[1]), end = Math.min(Number(m[2]), part.length - 1);
			res.writeHead(206, { "content-range": `bytes ${start}-${end}/${part.length}`, "content-length": end - start + 1, etag: `"part-${index}"` });
			res.end(part.subarray(start, end + 1));
		});
		await new Promise<void>((r) => server.listen(0, "127.0.0.1", r));
		t.after(() => { server.closeAllConnections(); server.close(); });
		const base = `http://127.0.0.1:${(server.address() as AddressInfo).port}`;
		const vm = await boot(t, { worker, shared, memoryMiB: 512, log: () => {}, disks: [{ kind: "http", parts: [0, 1, 2].map((i) => `${base}/${i}`), partSize, chunkSize: 1024 }] });
		const result = await vm.exec("sh", ["-c", "sha256sum /dev/wda; cat /sys/block/wda/ro"]);
		assert.equal(result.exitCode, 0, result.stderr);
		assert.deepEqual(result.stdout.trim().split(/\s+/), [createHash("sha256").update(image).digest("hex"), "/dev/wda", "1"]);
	});

	test("multipart HTTP disk specs resolve each relative URL before crossing to a worker", { skip: !!process.env.UNKERNEL_DIST && "a platform from the sources" }, async (t) => {
		const image = new Uint8Array(4096).fill(0x5a);
		const server = createServer((req, res) => {
			const m = /^bytes=(\d+)-(\d+)$/.exec(req.headers.range ?? "")!;
			const start = Number(m[1]), end = Math.min(Number(m[2]), image.length - 1);
			res.writeHead(206, { "content-range": `bytes ${start}-${end}/${image.length}`, etag: '"part"' });
			res.end(image.subarray(start, end + 1));
		});
		await new Promise<void>((r) => server.listen(0, "127.0.0.1", r));
		t.after(() => { server.closeAllConnections(); server.close(); });
		const base = `http://127.0.0.1:${(server.address() as AddressInfo).port}/`;
		const [{ nodePlatform }, { createKernelOn }] = await Promise.all([import("../js/node/platform.ts"), import("../js/core/create-kernel.ts")]);
		const resolved: string[] = [], parts = ["image.0", "image.1"];
		const vm = await createKernelOn({ ...nodePlatform(pathToFileURL(kernelFile)), absoluteUrl: (src) => { resolved.push(src); return new URL(src, base).href; } }, {
			worker: true, kernel: kernelModule, memoryMiB: 512, log: () => {}, disks: [{ kind: "http", parts, partSize: image.length }, { kind: "http", url: "plain", parts: undefined }],
		});
		t.after(() => vm.stop({ reason: "test cleanup" }));
		const result = await vm.exec("sh", ["-c", "sha256sum /dev/wda"]);
		assert.equal(result.exitCode, 0, result.stderr);
		assert.equal(result.stdout.trim().split(/\s+/)[0], createHash("sha256").update(image).update(image).digest("hex"));
		assert.deepEqual(resolved, [...parts, "plain"], "`parts: undefined` is a plain url");
		assert.deepEqual(parts, ["image.0", "image.1"], "the caller's spec is not changed");
	});

	// Powering off with exit code 0 is checked by the display, data disk, jit and device tests.
	for (const { worker, shared, name, transport } of TRANSPORTS) describe(`createKernel() with no devices, one kernel (${spec}, ${name})`, { concurrency: 1 }, () => {
		const stages: string[] = [], kernelLines: string[] = [];
		let user = "", userspace = "";
		const router = new ConsoleRouter({
			onKernelLine: (line) => kernelLines.push(line),
			onUserOutput: (t) => { user += t; },
			onUserspace: (why) => { userspace = why; },
		});
		const k = sharedKernel(() => ({
			worker, shared, log: () => {}, onProgress: (p) => stages.push(p.stage),
			onOutput: (b) => router.write(b), consoleSize: { cols: 100, rows: 30 },
		}));

		test("boots the bundled kernel's base shell without a network and runs a command", async () => {
			const { vm, s, waitFor } = k;
			assert.equal(vm.transport, transport);
			assert.equal("kernel" in vm, !worker, "the low-level kernel only inline");
			assert.equal(vm instanceof sdk.WorkerKernel, worker);
			assert.equal(vm.memoryMiB, 2048);
			assert.equal(vm.memory64, false);
			assert.ok(stages.includes("compiled") && stages.includes("memory") && stages.at(-1) === "start", stages.join(","));
			assert.match(vm.cmdline, /rdinit=/);
			await waitFor(PROMPT);
			assert.match(s.text, /Linux version/, "the stream starts at the first byte");
			const at = s.text.length;
			// stats().cpus: the CPUs the kernel got, which the guest sees (UNKERNEL_TEST_CPUS on an SMP kernel).
			const cpus = vm.stats().cpus;
			assert.equal(cpus, testCpus ?? 1);
			vm.write(`uname -m; ${nprocAt(cpus)}; ls /sys/class/net | cat\n`);
			await waitFor(new RegExp(`aarch64[\\s\\S]*(?:${PROMPT.source})`), at);
			const out = s.text.slice(at);
			assert.match(out, new RegExp(`aarch64\\r?\\n${cpus}\\r?\\n`), "the guest's nproc is stats().cpus");
			assert.match(out, /\blo\b/);
			assert.doesNotMatch(out, /\beth0\b/, "no network device unless one is passed");
			assert.ok(vm.vsock, "a vsock device by default");
			assert.equal(vm.shm, undefined, "no shm device unless asked for");
		});

		test("ConsoleRouter splits kernel lines from user output; consoleSize, resize(), input stream", async () => {
			const { vm, s, waitFor } = k;
			let at = s.text.length;
			vm.write("stty size; echo marker-$((6*7))\n");
			await waitFor(/marker-42/, at);
			at = s.text.length;
			vm.resize(120, 40);
			const w = vm.input.getWriter();
			await w.write("stty size; echo resized-$((6*7))\n");
			w.releaseLock();
			await waitFor(/40 120[\s\S]*resized-42/, at);
			assert.ok(kernelLines.some((l) => /Linux version/.test(l)), "kernel log routed as kernel lines");
			assert.ok(!/Linux version/.test(user), "no kernel log in the user output");
			assert.match(user, /30 100/, "console size from consoleSize");
			assert.match(user, /marker-42/);
			assert.ok(userspace, "onUserspace fired");
		});

		// Four processes (spread over the CPUs of an SMP kernel at fork) print
		// 200 lines in turn, passing a token through FIFOs (each held open
		// read-write by its reader, so a token is never lost to a writer that
		// has not closed yet): the host must see them in that order (the
		// console ring, console-ring.ts).
		test("lines printed in turn by several processes arrive in order", async () => {
			const { vm, s, waitFor } = k;
			const at = s.text.length;
			vm.write("cd /tmp && mkfifo t0 t1 t2 t3 && for c in 0 1 2 3; do (exec 3<>t$c; i=$c; while [ $i -lt 200 ]; do read x <&3; echo ord-$i; i=$((i+4)); " +
				"[ $((i-3)) -lt 200 ] && echo > t$(((c+1)%4)); done) & done; echo > t0; wait; rm t0 t1 t2 t3; cd; echo ord-end-$((6*7))\n");
			await waitFor(/ord-end-42/, at);
			const got = [...s.text.slice(at).matchAll(/^ord-(\d+)\r?$/gm)].map((m) => Number(m[1]));
			assert.deepEqual(got, Array.from({ length: 200 }, (_, i) => i));
		});

		// The device not offered: the guest has no /dev/kwshm.
		if (!worker && kernelHasShm) test("shm: no /dev/kwshm without the option", async () => {
			const { vm, s, waitFor } = k;
			const at = s.text.length;
			vm.write("kwbox shm memfd 4096 < /dev/null; echo rc=$?\n");
			await waitFor(/rc=\d/, at);
			assert.match(s.text.slice(at), /kwshm: open \/dev\/kwshm: No such device[\s\S]*rc=1/);
		});

		test("stop() ends a running kernel", async () => {
			const { vm } = k;
			const res = await vm.stop({ reason: "test over" });
			assert.equal(res.kind, "stopped");
			assert.equal(res.reason, "test over");
			const st = vm.stats();
			assert.ok(st.switches > 0 && st.uptimeMs > 0 && st.compileMs > 0, JSON.stringify(st));
			assert.ok(st.jit.enabled, "JIT on by default");
			assert.equal(await vm.sync(), true, "sync() after the exit: nothing to flush");
		});
	});

	test("ConsoleRouter: a shell prompt as user space's first output marks user space (the base's # and the distros' ⇒)", () => {
		const first = (...chunks: string[]) => {
			let why = "";
			const r = new ConsoleRouter({ onUserspace: (w) => { why = w; } });
			for (const c of chunks) r.write(c);
			return why;
		};
		const k = "[    1.000000] Run /init as init process\r\n";
		// guest/base/initramfs/etc/profile and guest/distro/*/rootfs/etc/profile.d/kw-prompt.sh, as ash prints them.
		assert.equal(first(k, "\x1b[33mbase\x1b[0m / # "), "shell prompt");
		assert.equal(first(k, "\x1b[36m~ \x1b[35m⇒\x1b[0m "), "shell prompt");
		assert.equal(first(k, "\x1b[36m~ \x1b[35m⇒", "\x1b[0m "), "shell prompt", "a prompt split across writes");
		assert.equal(first(k, "Welcome\r\n", "\x1b[36m~ \x1b[35m⇒\x1b[0m "), "first output: Welcome", "a whole line comes first");
		assert.equal(first(k, "loading ⇒ done"), "", "not at the end: no prompt");
	});

	// V8 keeps a suspended JSPI stack as a garbage-collection root: a stopped kernel must unwind them all.
	test("a stopped inline kernel and its memory are garbage collected", async () => {
		setFlagsFromString("--expose-gc");
		const gc = runInNewContext("gc") as () => void;
		const memory = await (async () => {
			const vm = await createKernel({ kernel: testKernel, cpus: testCpus, log: () => {}, onProgress: () => {} });
			try {
				await screen(vm).waitFor(PROMPT);
				return new WeakRef(vm.kernel.memory);
			} finally {
				await vm.stop({ reason: "test over" });
			}
		})();
		for (let i = 0; i < 50 && memory.deref(); i++) {
			await new Promise((r) => setTimeout(r, 20));
			gc();
		}
		assert.equal(memory.deref(), undefined, "the stopped kernel's memory is still reachable");
	});

	// A page that suspends after every change takes a held snapshot each time: one that went on must leave nothing behind.
	test("snapshot({ commit, hold }) that goes on leaves its snapshot to the garbage collector while the kernel runs", async () => {
		setFlagsFromString("--expose-gc");
		const gc = runInNewContext("gc") as () => void;
		// No vsock: snapshot() would refuse while kwtty's packets are in flight.
		const vm = await createKernel({ kernel: testKernel, cpus: testCpus, vsock: false, log: () => {}, onProgress: () => {} });
		try {
			await screen(vm).waitFor(PROMPT);
			const held: Array<WeakRef<Uint8Array>> = [];
			await vm.snapshot({ commit: (s) => { held.push(new WeakRef(s.memory)); }, hold: () => "continue" });
			// A hold that waits for the user listens to its signal: that listener must not outlive the hold either.
			await vm.snapshot({
				commit: (s) => { held.push(new WeakRef(s.memory)); },
				hold: (s, signal) => {
					signal.addEventListener("abort", () => void s.memory.length, { once: true });
					return "continue";
				},
			});
			for (let i = 0; i < 50 && held.some((r) => r.deref()); i++) {
				await new Promise((r) => setTimeout(r, 20));
				gc();
			}
			assert.equal(held.filter((r) => r.deref()).length, 0, "a held snapshot's memory is still reachable");
		} finally {
			await vm.stop({ reason: "test over" });
		}
	});

	test("worker mode: exit codes (restart, panic)", async (t) => {
		await Promise.all([
			(async () => {
				const vm = await boot(t, { worker: true, log: () => {} });
				await screen(vm).waitFor(PROMPT);
				vm.write("reboot\n");
				assert.deepEqual(await vm.exited.then((r) => [r.code, r.kind]), [2, "halt"]);
			})(),
			// init exits at once: the kernel panics (253).
			(async () => {
				const vm = await boot(t, { worker: true, log: () => {}, cmdline: "console=hvc0 rdinit=/bin/true" });
				assert.equal(vm.cmdline, "console=hvc0 rdinit=/bin/true");
				assert.deepEqual(await vm.exited.then((r) => [r.code, r.kind]), [253, "panic"]);
			})(),
		]);
	});

	test("signal: aborted during the boot, createKernel() rejects; aborted after it resolved, the kernel runs on", async (t) => {
		await Promise.all(MODES.map(async ({ worker, name }) => {
			// Aborted as the kernel is set up, before it has started: rejected.
			const ac = new AbortController();
			const err = await createKernel({
				kernel: testKernel, cpus: testCpus, worker, log: () => {}, signal: ac.signal,
				onProgress: (p) => { if (p.stage === "instantiate" || p.stage === "start") ac.abort(); },
			}).then((vm) => { t.after(() => vm.stop({ reason: "test cleanup" })); }, (e: unknown) => e);
			assert.equal((err as Error)?.name, "BootError", `${name}: rejected with a BootError, got ${String(err)}`);
			assert.equal((err as Error).message, "aborted", name);
			// Aborted after the boot: no effect (to stop the kernel then, the caller calls stop() itself).
			const ac2 = new AbortController();
			const vm = await boot(t, { worker, log: () => {}, signal: ac2.signal });
			const { s, waitFor } = screen(vm);
			await waitFor(PROMPT);
			ac2.abort();
			const at = s.text.length;
			vm.write("echo after-abort-$((6*7))\n");
			await waitFor(/after-abort-42/, at);
			assert.equal(await Promise.race([vm.exited.then(() => "exited"), new Promise((r) => setTimeout(r, 200, "running"))]), "running", name);
		}));
	});

	// Workers inherit the flag, so the dist's inlined workers must not depend on Node detecting
	// ES module syntax (each is a data:text/javascript URL; build.config.ts). The child runs a
	// script file, not -e with --input-type=module: with that flag the workers get none of the
	// process's (js/node/exec-argv.ts), which would hide the failure. From source the workers are .ts files of a "type": "module" package.
	test("worker mode under node --no-experimental-detect-module: the kernel worker and its CPU workers start", async (t) => {
		const cpus = testCpus ?? (hasSmpPatch ? 2 : 1);
		const dir = mkdtempSync(path.join(tmpdir(), "unkernel-detect-"));
		t.after(() => rmSync(dir, { recursive: true, force: true }));
		const script = path.join(dir, "boot.mjs");
		writeFileSync(script, `const { createKernel } = await import(${JSON.stringify(import.meta.resolve(spec))});
const vm = await createKernel({ worker: true, kernel: process.env.KERNEL || undefined, cpus: ${cpus}, log: () => {} });
const { stdout } = await vm.exec("nproc");
await vm.stop();
console.log(stdout.trim());
`);
		// Not spawnSync: the other tests run on this event loop meanwhile. A failure rejects with the child's stderr.
		const { stdout } = await promisify(execFile)(process.execPath, ["--no-experimental-detect-module", script], {
			timeout: 120_000, env: { ...process.env, KERNEL: testKernel ?? "" },
		});
		assert.equal(stdout.trim(), String(cpus));
	});

	// Workers inherit --input-type too, and Node refuses to load one from a URL under it (js/node/exec-argv.ts).
	test("under node --input-type=module -e: the kernel worker, its CPU workers and a WASI program's worker start",
		{ skip: !kernelHasVsock && "the kernel under test has no vsock" }, async () => {
		const cpus = testCpus ?? (hasSmpPatch ? 2 : 1);
		// A module with a memory and an empty _start.
		const wasm = "\\0asm\\1\\0\\0\\0\\1\\4\\1\\140\\0\\0\\3\\2\\1\\0\\5\\3\\1\\0\\1\\7\\23\\2\\6memory\\2\\0\\6_start\\0\\0\\12\\4\\1\\2\\0\\13";
		const script = `const { createKernel, serveWasiPrograms } = await import(${JSON.stringify(import.meta.resolve(spec))});
const vm = await createKernel({ worker: true, kernel: process.env.KERNEL || undefined, cpus: ${cpus}, log: () => {} });
serveWasiPrograms(vm.vsock);
const r = await vm.exec("sh", ["-c", ${JSON.stringify(`nproc; printf '${wasm}' > /tmp/e.wasm; chmod +x /tmp/e.wasm; /tmp/e.wasm; echo "wasi $?"`)}], { user: "root" });
await vm.stop();
console.log(r.stdout + r.stderr);
`;
		const { stdout } = await promisify(execFile)(process.execPath, ["--input-type=module", "-e", script], {
			timeout: 120_000, env: { ...process.env, KERNEL: testKernel ?? "" },
		});
		assert.equal(stdout.trim(), `${cpus}\nwasi 0`);
	});

	test("CLI: a kernel worker that fails while the SMP kernel is still made from the bundle is a failed boot",
		{ skip: !hasSmpPatch && "the kernel under test carries no SMP kernel" }, async () => {
		const cli = fileURLToPath(new URL(process.env.UNKERNEL_DIST ? "../dist/cli.mjs" : "../js/cli.ts", import.meta.url));
		const fail = `import { isMainThread } from "node:worker_threads"; if (!isMainThread) throw new Error("no worker today");`;
		const r = await promisify(execFile)(process.execPath, ["--import", `data:text/javascript,${encodeURIComponent(fail)}`, cli,
			"--distro", "none", "--cpus", "2", "--timeout", "60", ...(testKernel ? ["--kernel", testKernel] : [])], { timeout: 90_000 })
			.then(() => ({ code: 0, stderr: "" }), (e: { code?: number; stderr?: string }) => ({ code: e.code, stderr: e.stderr ?? "" }));
		assert.equal(r.code, 1, r.stderr);
		assert.match(r.stderr, /\[host\] boot failed: [^\n]*no worker today/, r.stderr);
	});

	// The CLI's {suspend=FILE} stops the machine only once FILE is written, and replaces FILE
	// as a whole: a file it cannot write leaves the guest running and the input going on.
	test("CLI {suspend=FILE}: stops after the file is written, and runs on when it cannot be", async (t) => {
		const dir = mkdtempSync(path.join(tmpdir(), "unkernel-cli-suspend-"));
		t.after(() => rmSync(dir, { recursive: true, force: true }));
		const cli = fileURLToPath(new URL(process.env.UNKERNEL_DIST ? "../dist/cli.mjs" : "../js/cli.ts", import.meta.url));
		const run = (file: string) => promisify(execFile)(process.execPath, [cli, "--distro", "none", "--timeout", "120",
			...(testKernel ? ["--kernel", testKernel] : []),
			"--input", `echo one-$((1+1))\\n{8}{suspend=${file}}{2}echo two-$((2+2))\\n{2}poweroff -f\\n`],
		{ timeout: 150_000 }).then(({ stdout, stderr }) => ({ code: 0, stdout, stderr }),
			(e: { code?: number; stdout?: string; stderr?: string }) => ({ code: e.code, stdout: e.stdout ?? "", stderr: e.stderr ?? "" }));
		const file = path.join(dir, "vm.snap");
		writeFileSync(file, "an older snapshot");
		const [saved, unsaved] = await Promise.all([run(file), run(path.join(dir, "missing", "vm.snap"))]);
		assert.equal(saved.code, 0, saved.stderr);
		assert.match(saved.stderr, /kernel exited: stopped after a snapshot/, saved.stderr);
		assert.doesNotMatch(saved.stdout, /two-4/, "nothing runs after the suspend");
		assert.ok(sdk.decodeSnapshot(new Uint8Array(readFileSync(file))).memory.byteLength > 0, "the snapshot replaced the older file");
		assert.deepEqual(readdirSync(dir), ["vm.snap"], "no temporary file is left");
		assert.equal(unsaved.code, 0, unsaved.stderr);
		assert.match(unsaved.stderr, /snapshot failed: snapshot: not committed \(ENOENT[^\n]*the kernel runs on/, unsaved.stderr);
		assert.match(unsaved.stdout, /two-4/, "the guest runs on and the input goes on");
		assert.match(unsaved.stderr, /reboot: Power down|kernel exited: (halt|power off)/, unsaved.stderr);
	});

	test("worker mode: the kernel from a relative path, bytes or a Module; an initrd from bytes", async (t) => {
		const file = kernelFile;
		const bytes = new Uint8Array(readFileSync(file));
		const module = await WebAssembly.compile(bytes);
		const panics = { cmdline: "console=hvc0 rdinit=/bin/true", log: () => {} };
		await Promise.all([
			...[path.relative(process.cwd(), file), bytes, module].map(async (kernel) => {
				const vm = await boot(t, { worker: true, kernel, ...panics });
				assert.equal((await vm.exited).code, 253, `kernel from ${kernel.constructor.name}`);
			}),
			// compileInWorker: the worker loads and compiles it (its progress is forwarded).
			...[path.relative(process.cwd(), file), bytes].map(async (kernel) => {
				const stages: string[] = [];
				const vm = await boot(t, { worker: true, compileInWorker: true, kernel, ...panics, onProgress: (p) => stages.push(p.stage) });
				assert.equal((await vm.exited).code, 253, `compileInWorker, kernel from ${kernel.constructor.name}`);
				assert.ok(stages.indexOf("worker") < stages.indexOf("compiled") && vm.stats().compileMs > 0, stages.join(","));
			}),
			// The bundled root fs as an explicit initrd: same boot.
			(async () => {
				const initrd = bundledBoot(module).initrd!;
				const vm = await boot(t, { worker: true, kernel: module, initrd, cmdline: "console=hvc0 rdinit=/init", log: () => {} });
				await screen(vm).waitFor(PROMPT);
				vm.write("poweroff\n");
				assert.equal((await vm.exited).code, 0);
			})(),
			assert.rejects(createKernel({ worker: true, kernel: "/nonexistent/kernel.wasm", log: () => {} }),
				(e: Error) => e.name === "BootError" && (e as InstanceType<typeof sdk.BootError>).stage === "download" && /nonexistent/.test(e.message)),
		]);
		assert.equal(bytes.byteLength, readFileSync(file).byteLength, "the caller's bytes are not detached");
	});

	test("worker mode: an initrd Response starts reading before the kernel is compiled", async (t) => {
		const stages: string[] = [];
		const vm = await boot(t, {
			worker: true,
			kernel: new Uint8Array(kernelBytes),
			initrd: new Response(new Uint8Array(bundleInitrd)),
			log: () => {},
			onProgress: (p) => {
				if (p.stage === "download" && p.what === "initrd" && !p.loaded) stages.push("initrd");
				if (p.stage === "compiled") stages.push("compiled");
			},
		});
		assert.deepEqual(stages, ["initrd", "compiled"]);
		assert.equal((await vm.exec("/bin/busybox", ["echo", "worker-initrd"])).stdout.trim(), "worker-initrd");
	});

	test("worker mode: an invalid kernel cancels the pending initrd Response", { timeout: 5_000 }, async () => {
		const cancelled = Promise.withResolvers<void>();
		const initrd = new Response(new ReadableStream<Uint8Array>({
			cancel: () => cancelled.resolve(),
		}));
		await assert.rejects(createKernel({
			worker: true, kernel: Uint8Array.of(0), initrd, log: () => {},
		}), (e: unknown) => e instanceof sdk.BootError && e.stage === "compile");
		await cancelled.promise;
	});

	test("worker mode: aborting preparation cancels both input Responses", { timeout: 5_000 }, async () => {
		const controller = new AbortController();
		const pending = () => {
			const cancelled = Promise.withResolvers<void>();
			const response = new Response(new ReadableStream<Uint8Array>({
				cancel: () => cancelled.resolve(),
			}));
			return { response, cancelled: cancelled.promise };
		};
		const kernel = pending(), initrd = pending();
		await assert.rejects(createKernel({
			worker: true, kernel: kernel.response, initrd: initrd.response, log: () => {}, signal: controller.signal,
			onProgress: (p) => {
				if (p.stage === "download" && p.what === "initrd") controller.abort();
			},
		}), (e: unknown) => e instanceof sdk.BootError && e.stage === "download" && e.message === "aborted");
		await Promise.all([kernel.cancelled, initrd.cancelled]);
	});

	test("loadKernelModule() with an aborted signal does not compile kernel bytes", async () => {
		await assert.rejects(sdk.loadKernelModule(new Uint8Array(kernelBytes), { signal: AbortSignal.abort(), smp: true }),
			(e: unknown) => e instanceof sdk.BootError && e.stage === "download" && e.message === "aborted");
	});

	test("loadKernelModule() refuses an HTML page in place of the kernel (a dev server's fallback, Vite's dep optimizer) with an error that says so", async (t) => {
		const page = "﻿\n  <!doctype html><html><body></body></html>\n";
		const isPage = (hint: RegExp) => (e: unknown) => e instanceof sdk.BootError && e.stage === "download" && /an HTML page, not the kernel/.test(e.message) && hint.test(e.message);
		for (const smp of [false, true]) {
			await assert.rejects(sdk.loadKernelModule(new Response(page, { headers: { "content-type": "text/html" } }), { smp }), isPage(/file it does not have/));
			await assert.rejects(sdk.loadKernelModule(new TextEncoder().encode(page), { smp }), isPage(/^The kernel's bytes are/));
		}
		// What Vite's dev server before Vite 8 answers for the kernel next to its pre-bundled copy of the package.
		const http = createServer((_req, res) => res.writeHead(200, { "content-type": "text/html" }).end(page));
		await new Promise<void>((r) => http.listen(0, "127.0.0.1", r));
		t.after(() => http.close());
		const url = `http://127.0.0.1:${(http.address() as AddressInfo).port}/node_modules/.vite/deps/unkernel.wasm`;
		for (const smp of [false, true])
			await assert.rejects(sdk.loadKernelModule(url, { smp }), isPage(/^http:\S+\/\.vite\/deps\/unkernel\.wasm is an HTML page, not the kernel: .*optimizeDeps\.exclude/));
	});

	test("a kernel URL is revalidated by default and taken from the HTTP cache with fetch/kernelFetch { cache: \"default\" }, inline and fetched by a worker", async (t) => {
		// Node's fetch has no HTTP cache, but it sends the mode's request header: "cache-control: max-age=0" for "no-cache".
		const seen: string[] = [];
		const http = createServer((req, res) => {
			seen.push(`${req.url} ${req.headers["cache-control"] ?? "-"}`);
			res.writeHead(200, { "content-type": "application/wasm", "content-length": String(kernelBytes.length) });
			res.end(kernelBytes);
		});
		await new Promise<void>((r) => http.listen(0, "127.0.0.1", r));
		t.after(() => http.close());
		const base = `http://127.0.0.1:${(http.address() as AddressInfo).port}`;
		assert.ok(await sdk.loadKernelModule(`${base}/a.wasm`) instanceof WebAssembly.Module);
		assert.ok(await sdk.loadKernelModule(`${base}/b.wasm`, { fetch: { cache: "default" } }) instanceof WebAssembly.Module);
		const runs = [
			{ name: "c", worker: false },
			{ name: "d", worker: false, kernelFetch: { cache: "default" as const } },
			{ name: "e", worker: true, compileInWorker: true },
			{ name: "f", worker: true, compileInWorker: true, kernelFetch: { cache: "default" as const } },
		];
		await Promise.all(runs.map(({ name, ...o }) => boot(t, { ...o, kernel: `${base}/${name}.wasm`, cpus: 1, log: () => {} })));
		assert.deepEqual(seen.sort(), ["/a.wasm max-age=0", "/b.wasm -", "/c.wasm max-age=0", "/d.wasm -", "/e.wasm max-age=0", "/f.wasm -"]);
	});

	test("loadKernelModule() and loadBytes() read file: URLs and paths from disk; one Module boots several kernels, inline and in a worker, the SMP one on 2 CPUs", async (t) => {
		const url = testKernel ? pathToFileURL(testKernel) : bundledKernelUrl;
		const up = await sdk.loadKernelModule(url);
		assert.ok(up instanceof WebAssembly.Module);
		assert.ok(await sdk.loadKernelModule(String(url)) instanceof WebAssembly.Module, "a file: URL string");
		assert.equal(Buffer.compare(await sdk.loadBytes(url), kernelBytes), 0);
		assert.equal(Buffer.compare(await sdk.loadBytes(path.relative(process.cwd(), kernelFile)), kernelBytes), 0, "a relative path");
		await assert.rejects(sdk.loadKernelModule("/nonexistent/kernel.wasm"),
			(e: Error) => e instanceof sdk.BootError && e.stage === "download" && /cannot read \/nonexistent/.test(e.message));
		const smp = hasSmpPatch ? await sdk.loadKernelModule(url, { smp: true }) : undefined;
		const runs = [{ kernel: up, cpus: 1, worker: false }, { kernel: up, cpus: 1, worker: false }, { kernel: up, cpus: 1, worker: true },
			...(smp ? [{ kernel: smp, cpus: 2, worker: false }] : [])];
		await Promise.all(runs.map(async (o) => {
			const vm = await boot(t, { ...o, log: () => {} });
			const { stdout, exitCode } = await vm.exec("nproc");
			assert.equal(exitCode, 0);
			assert.equal(stdout.trim(), String(o.cpus), `${o.cpus} CPU(s)${o.worker ? " in a worker" : ""}`);
		}));
	});

	test("more disks than the kernel takes (16) is a BootError, inline and in a worker; 16 boot", async (t) => {
		const dir = mkdtempSync(path.join(tmpdir(), "kw-disks-"));
		t.after(() => rmSync(dir, { recursive: true, force: true }));
		const file = path.join(dir, "d.img");
		writeFileSync(file, new Uint8Array(1 << 16));
		const closed: number[] = [];
		const stub = (i: number) => ({ size: 1 << 16, readOnly: true, read: () => {}, close: () => { closed.push(i); } }) as unknown as import("../js/node.ts").BlockDevice;
		const tooMany = /disks: 17 disks, and the kernel takes at most 16/;
		await Promise.all([
			assert.rejects(createKernel({ kernel: testKernel, disks: Array.from({ length: 17 }, (_, i) => stub(i)), log: () => {} }),
				(e: Error) => e.name === "BootError" && tooMany.test(e.message)),
			assert.rejects(createKernel({ kernel: testKernel, worker: true, disks: Array.from({ length: 17 }, () => ({ kind: "file" as const, path: file, readOnly: true })), log: () => {} }),
				(e: Error) => e.name === "BootError" && tooMany.test(e.message)),
		]);
		assert.deepEqual(closed, [], "the caller's own disks are left open");
		const vm = await boot(t, { disks: Array.from({ length: 16 }, () => ({ kind: "file" as const, path: file, readOnly: true })), log: () => {} });
		const { stdout } = await vm.exec("sh", ["-c", "ls /sys/block | grep -c '^wd'"]);
		assert.equal(stdout.trim(), "16");
	});

	test("more disks than the kernel takes closes the disks built from specs, a store-backed one through its store", async () => {
		const [{ createKernelOn }, { nodePlatform }, { nodeDevices }, { extendDevices }] = await Promise.all([
			import("../js/core/create-kernel.ts"), import("../js/node/platform.ts"), import("../js/node/devices.ts"), import("../js/core/devices.ts")]);
		const closed: string[] = [];
		const disk = (name: string, own: "close" | "store") => ({ size: 1 << 16, readOnly: true, read: () => {},
			...(own === "close" ? { close: () => { closed.push(name); } } : { store: { close: async () => { closed.push(name); } } }) }) as unknown as import("../js/node.ts").BlockDevice;
		const devices = extendDevices(nodeDevices, { disks: { stub: (s: { name: string; own: "close" | "store" }) => disk(s.name, s.own) } });
		const platform = { ...nodePlatform(new URL(`file://${kernelFile}`)), devices };
		const specs = Array.from({ length: 17 }, (_, i) => ({ kind: "stub", name: `d${i}`, own: i % 2 ? "store" : "close" }) as unknown as import("../js/node.ts").DiskSpec);
		await assert.rejects(createKernelOn(platform, { kernel: testKernel, disks: specs, log: () => {} }),
			(e: Error) => e.name === "BootError" && /disks: 17 disks, and the kernel takes at most 16/.test(e.message));
		assert.deepEqual(closed.sort(), specs.map((_, i) => `d${i}`).sort());
	});

	test("worker mode rejects device objects (naming the spec instead)", async (t) => {
		const disk = { size: 1 << 20, read: () => {} } as unknown as import("../js/node.ts").BlockDevice;
		await assert.rejects(createKernel({ worker: true, disks: [{ kind: "file", path: "/nonexistent" }, disk] }), (e: Error) =>
			e.name === "BootError" && /disks\[1\] is a BlockDevice object, which cannot cross to the worker; pass a spec instead: \{ kind: "file", path \}/.test(e.message));
		await assert.rejects(createKernel({ worker: true, net: directBackend() }), (e: Error) =>
			e.name === "BootError" && /net is a NetDevice or NetBackend object.*\{ kind: "net", backend: \{ kind: "direct" \} \}/.test(e.message));
		// A spec of a kind nobody registered, and a spec that cannot be built.
		await assert.rejects(createKernel({ worker: true, disks: [{ kind: "nope" } as never], log: () => {} }), (e: Error) =>
			e.name === "BootError" && /disk kind "nope" is not available on this platform/.test(e.message));
		await assert.rejects(createKernel({ worker: true, disks: [{ kind: "file", path: "/nonexistent/disk.img" }], log: () => {} }), (e: Error) =>
			e.name === "BootError" && /disk 0 \(file\): .*ENOENT/.test(e.message));
		// Empty or off is fine (and the boot is real).
		const vm = await boot(t, { worker: true, disks: [], display: false, sound: false, cmdline: "console=hvc0 rdinit=/bin/true", log: () => {} });
		assert.equal((await vm.exited).code, 253);
	});

	for (const { worker, shared, name } of TRANSPORTS) for (const alpha of [false, true]) {
		test(`kwfb preserves ${alpha ? "straight alpha" : "opaque XRGB"} (${name})`, async (t) => {
			const vm = await boot(t, { worker, shared, disks: [], display: { width: 64, height: 64 },
				cmdline: "console=hvc0 rdinit=/init" + (alpha ? " kwfb.alpha=1" : ""), log: () => {} });
			const { s, waitFor } = screen(vm);
			await waitFor(PROMPT);
			const at = s.text.length;
			vm.write("exec 3>/dev/fb0; printf '\\003\\002\\001\\200\\000\\000\\000\\000' >&3; echo frame-''written\n");
			await waitFor(/frame-written/, at);
			const frame = await vm.readFrame();
			assert.ok(frame);
			assert.deepEqual([...frame.data.subarray(0, 8)], [1, 2, 3, alpha ? 128 : 255, 0, 0, 0, alpha ? 0 : 255]);
		});
	}

	for (const { worker, shared, name } of TRANSPORTS) test(`display, evdev and sound: glimmer --test draws a frame of the size offered, reads a key, plays PCM; mode changes reported (Alpine, ${name})`, { skip: noAlpine }, async (t) => {
		type Mode = { width: number; height: number; stride: number } | null;
		const modes: Mode[] = [], inputs: string[] = [], events: string[] = [];
		const chunks: Array<{ rate: number; channels: number; format: number; frames: number }> = [];
		let size = { width: 320, height: 240 };
		const vm = await boot(t, {
			worker, shared, log: () => {}, distro: alpine!, // glimmer comes with the distro images
			display: () => size,
			onDisplay: (m) => modes.push(m && { width: m.width, height: m.height, stride: m.stride }),
			onInput: (st) => inputs.push(`${+st.keyboard}${+st.mouse}${+st.tablet}`),
			sound: {
				rate: 48000,
				onState: (_st, ev) => events.push(ev),
				onChunk: (c) => { chunks.push({ rate: c.format.rate, channels: c.format.channels, format: c.format.format, frames: c.frames }); return 0; },
			},
		});
		const { s, waitFor } = screen(vm);
		await waitFor(PROMPT);
		// Nothing is open before a program opens a device: an in-kernel input handler that opens the
		// keyboard (sysrq did, before it became a passive observer) would send every key to evdev.
		assert.deepEqual(vm.evdev!.state, { keyboard: false, mouse: false, tablet: false }, inputs.join(","));
		assert.equal(inputs.length, 0, `no open reported at boot: ${inputs.join(",")}`);
		let at = s.text.length;
		vm.write("glimmer --test 2\n");
		await waitFor(/glimmer: test ready/, at);
		// Through shared memory the text can be here before the message with the mode.
		for (let i = 0; i < 100 && !modes.length; i++) await new Promise((r) => setTimeout(r, 10));
		assert.deepEqual(modes, [{ width: 320, height: 240, stride: 1280 }]);
		assert.deepEqual(vm.display?.mode && { w: vm.display.mode.width, h: vm.display.mode.height }, { w: 320, h: 240 });
		const f = await vm.readFrame();
		assert.ok(f, "a frame while glimmer holds the picture");
		assert.deepEqual([f.width, f.height, f.data.length], [320, 240, 320 * 240 * 4]);
		const px = (x: number, y: number) => [...f.data.subarray((y * 320 + x) * 4, (y * 320 + x) * 4 + 4)];
		assert.deepEqual([px(0, 0), px(4, 4), px(315, 4), px(4, 235)], [[255, 255, 255, 255], [255, 0, 0, 255], [0, 255, 0, 255], [0, 0, 255, 255]], "glimmer's test pattern, as RGBA");
		assert.deepEqual(vm.frame()?.data, f.data, "frame() has the same picture");
		// The keyboard is open once glimmer listed the devices: a key press and release reach it.
		const ev = vm.evdev!;
		assert.ok(ev.keyboardOpen && ev.tabletOpen && inputs.at(-1)?.startsWith("1"), inputs.join(","));
		assert.equal(ev.key(30, true), true);
		assert.equal(ev.key(30, false), true);
		assert.equal(ev.key(31, false), false, "a release of a key the guest never saw");
		await waitFor(/glimmer: event event\d+ EV_KEY 30 1[\s\S]*EV_KEY 30 0/, at);
		await waitFor(/glimmer: test sound done/, at, 30000);
		await waitFor(PROMPT, s.text.length - 200);
		await new Promise((r) => setTimeout(r, 300));
		assert.equal(modes.at(-1), null, "the close is reported");
		assert.deepEqual(ev.state, { keyboard: false, mouse: false, tablet: false }, inputs.join(","));
		assert.equal(ev.moveTo(0.5, 0.5), false, "no motion while nothing reads the tablet");
		assert.equal(ev.key(30, true), false, "no presses while nothing reads the keyboard");
		assert.deepEqual([...new Set(chunks.map((c) => `${c.rate}/${c.channels}/${c.format}`))], ["22050/2/2"], "the test signal: 22050 Hz, stereo, S16_LE");
		assert.equal(chunks.reduce((n, c) => n + c.frames, 0), 66150, "3 s of it");
		assert.deepEqual([events[0], events.at(-1)], ["open", "close"], events.join(","));
		assert.ok(events.includes("prepare") && events.includes("start"), events.join(","));
		assert.equal(vm.sound?.state.open, false);
		// Another size offered: the next program gets it (worker mode: sent ahead, the kernel cannot ask this thread).
		size = { width: 400, height: 300 };
		if (vm instanceof sdk.WorkerKernel) vm.updateDisplaySize();
		at = s.text.length;
		vm.write("glimmer --test 1 --no-sound\n");
		await waitFor(/glimmer: test done/, at);
		await waitFor(PROMPT, s.text.length - 200);
		await new Promise((r) => setTimeout(r, 300));
		assert.deepEqual(modes.slice(-2), [{ width: 400, height: 300, stride: 1600 }, null]);
		vm.write("poweroff\n");
		const res = await vm.exited;
		assert.deepEqual({ code: res.code, kind: res.kind }, { code: 0, kind: "halt" });
		const st = vm.stats();
		assert.ok(st.display && st.display.attaches === 2 && st.display.detaches === 2, JSON.stringify(st.display));
		assert.ok(st.evdev && st.evdev.delivered >= 4, JSON.stringify(st.evdev));
		assert.ok(st.sound && st.sound.frames === 66150, JSON.stringify(st.sound));
	});

	for (const shared of [true, false]) test(`worker mode with a busy guest (${shared ? "shared memory" : "messages"}): 150 KB of console input arrives whole and in order; readFrame() and keys while it runs (Alpine)`, { skip: noAlpine }, async (t) => {
		const vm = await boot(t, { worker: true, shared, log: () => {}, distro: alpine!, display: { width: 320, height: 240 } });
		assert.equal(vm.transport, shared ? "shared" : "messages");
		const { s, waitFor } = screen(vm);
		await waitFor(PROMPT);
		vm.write("(while :; do :; done) & stty -echo; cat > /tmp/paste; stty echo; echo got-$((6*7))\n");
		await new Promise((r) => setTimeout(r, 300));
		// More than the 64 KiB ring: the rest waits on this side and follows in order.
		let text = "";
		for (let i = 0; i < 1500; i++) text += `${String(i).padStart(5, "0")} ${"abcdefghijklmnopqrstuvwxyz0123456789".repeat(3)}${i % 7 ? "" : " ünïcödé"}\n`;
		const bytes = new TextEncoder().encode(text);
		assert.ok(bytes.length > 150000, String(bytes.length));
		for (let i = 0; i < bytes.length; i += 4000) vm.write(bytes.subarray(i, i + 4000));
		vm.write("\x04");
		await waitFor(/got-42/, 0, 120000);
		const { createHash } = await import("node:crypto");
		const at = s.text.length;
		vm.write("wc -c < /tmp/paste; md5sum /tmp/paste\n");
		await waitFor(/[0-9a-f]{32}/, at);
		assert.match(s.text.slice(at), new RegExp(`\\b${bytes.length}\\b`));
		assert.match(s.text.slice(at), new RegExp(createHash("md5").update(bytes).digest("hex")));
		// glimmer while the loop runs: a fresh frame and a key press.
		vm.write("glimmer --test 3 --no-sound\n");
		await waitFor(/glimmer: test ready/, at);
		const f = await vm.readFrame();
		assert.deepEqual(f && [f.width, f.height, [...f.data.subarray(0, 4)]], [320, 240, [255, 255, 255, 255]]);
		const k0 = s.text.length;
		assert.equal(vm.evdev!.key(30, true), true);
		assert.equal(vm.evdev!.key(30, false), true);
		await waitFor(/EV_KEY 30 1[\s\S]*EV_KEY 30 0/, k0);
		await waitFor(/glimmer: test done/, at);
		await vm.stop();
	});

	// Capture (kwsnd's capture substream, sound.ts SoundSource): kwrec (guest/src/test/kwrec.c) reads hw:0,0 with
	// ALSA's ioctls as arecord does, and dd reads /dev/dsp (OSS: 8 kHz U8 mono); od prints what they got.
	/** The test signal: sample k of a stream, as S16 (never 0, so the leading silence is told apart). */
	const capSample = (k: number) => ((k * 7919) % 60000) - 30000 || 1;
	const capU8 = (k: number) => Math.max(0, Math.min(255, Math.round(capSample(k) / 32768 * 128) + 128));
	/** The words of the od dump between "CAP<n>{" and "}CAP<n>" on the screen. */
	const capWords = (text: string, n: number): number[] => {
		const m = new RegExp(`\\nCAP${n}\\{\\r?\\n([\\s\\S]*?)\\}CAP${n}`).exec(text);
		assert.ok(m, `the dump CAP${n}`);
		return (m[1]!.match(/\b[0-9a-f]{2,4}\b/g) ?? []).map((h) => parseInt(h, 16));
	};
	/**
	 * Inline (`exact`), with a source pulled from inside the kernel's import: `got` is `want(0..)`, no silence.
	 * Otherwise the source's timing shows (a producer on its own clock, the owner's thread between the
	 * guest and a read() source): silence where the source was late, and samples dropped where it ran
	 * too far ahead. Then every stretch of `got` that is not silence must be a stretch of the signal,
	 * in order, and at least `min` samples of it must be there.
	 */
	const assertCaptured = (got: number[], want: (k: number) => number, silence: number, exact: boolean, min: number, what: string) => {
		if (exact) {
			const bad = got.findIndex((v, k) => v !== want(k));
			assert.equal(bad, -1, `${what}: sample ${bad} is ${got[bad]}, not ${want(bad)}`);
			return;
		}
		let k = 0, matched = 0, runs = 0;
		for (let i = 0; i < got.length;) {
			if (got[i] === silence) { i++; continue; }
			// Where in the signal this stretch starts: its first samples (up to 16, up to a silence) at k or later.
			let n = 1;
			while (n < 16 && i + n < got.length && got[i + n] !== silence) n++;
			let at = -1;
			for (let j = k; j < k + 200000 && at < 0; j++) {
				let ok = true;
				for (let q = 0; q < n && ok; q++) ok = got[i + q] === want(j + q);
				if (ok) at = j;
			}
			assert.ok(at >= 0, `${what}: the stretch at sample ${i} (${got.slice(i, i + 8).join(" ")}) is no stretch of the signal after ${k}`);
			runs++;
			while (i < got.length && got[i] === want(at)) { i++; at++; matched++; }
			k = at;
		}
		assert.ok(matched >= min, `${what}: ${matched} samples of the signal in ${runs} stretch(es), want ${min}`);
	};
	const captureRoundTrip = async (t: { after(fn: () => unknown): void }, opts: BootOptions, events: string[], inline: boolean, ready?: () => Promise<unknown>) => {
		const vm = await boot(t, { log: () => {}, disks: [], ...opts });
		const { s, waitFor } = screen(vm);
		await waitFor(PROMPT);
		await ready?.(); // a producer that has started
		assert.ok(vm.soundIn && !vm.soundIn.state.open && !vm.soundIn.capturing);
		// The markers are printf'd, so the echoed command line cannot pass for them.
		vm.write("ls /dev/snd; printf '\\nC%sP1{\\n' A; kwrec 48000 1 s16 12000 /tmp/c.raw && od -An -v -tx2 /tmp/c.raw; printf '\\n}C%sP1\\n' A\n");
		await waitFor(/\n\}CAP1/);
		assert.match(s.text, /pcmC0D0c/);
		assert.match(s.text, /kwrec: 12000 frames, 0 overrun\(s\)/);
		assertCaptured(capWords(s.text, 1), (k) => capSample(k) & 0xffff, 0, inline, 3000, "kwrec 48 kHz S16_LE");
		vm.write("printf '\\nC%sP2{\\n' A; dd if=/dev/dsp bs=4000 count=1 2>/dev/null | od -An -v -tx1; printf '\\n}C%sP2\\n' A\n");
		await waitFor(/\n\}CAP2/);
		assertCaptured(capWords(s.text, 2), capU8, 0x80, inline, 1000, "/dev/dsp 8 kHz U8");
		assert.deepEqual(events.slice(0, 3), ["open", "prepare", "start"], events.join(","));
		assert.equal(events.at(-1), "close", events.join(","));
		assert.equal(vm.soundIn.state.open, false);
		vm.write("poweroff\n");
		assert.equal((await vm.exited).code, 0);
		const st = vm.stats().soundIn; // in a worker: its last report, at the exit
		assert.ok(st && st.opens === 2 && st.starts === 2 && st.frames >= 12000 + 4000, JSON.stringify(st));
	};
	for (const { worker, shared, name } of TRANSPORTS) ownerThread(worker, () => test(`sound in: a guest records the source's samples through ALSA hw:0,0 and /dev/dsp (read(), ${name})`, { skip: noCaptureTools }, async (t) => {
		const events: string[] = [];
		let pos = 0;
		await captureRoundTrip(t, {
			worker, shared,
			soundIn: {
				onState: (_st, ev) => {
					events.push(ev);
					if (ev === "start") pos = 0; // each stream from sample 0
				},
				read: (out) => {
					for (let i = 0; i < out.length; i++) out[i] = capSample(pos++) / 32768;
					return out.length;
				},
			},
		}, events, !worker);
	}));
	for (const { worker, name } of MODES) test(`sound in: a producer on its own clock writes the capture ring (onRing, ${name})`, { skip: noCaptureTools }, async (t) => {
		const events: string[] = [];
		let producer: Worker | undefined, started: Promise<unknown> | undefined;
		// What a microphone's worklet does, on a thread of its own as an AudioWorklet is (so the load of this
		// thread, which runs the inline kernels, does not starve it): write as the clock goes, at the rate the
		// ring asks for, while it asks.
		const produce = (ring: SharedArrayBuffer) => new Worker(`
			const { workerData } = require("node:worker_threads");
			const capSample = ${capSample.toString()};
			import(workerData.sdk).then(({ SoundInRingWriter }) => {
				const writer = new SoundInRingWriter(workerData.ring);
				const chunk = new Float32Array(48000);
				let gen = -1, pos = 0, t0 = 0, sent = 0;
				setInterval(() => {
					const rate = writer.rate();
					if (!rate) return;
					if (writer.gen() !== gen) {
						gen = writer.gen();
						pos = 0;
						sent = 0;
						t0 = performance.now();
					}
					const n = Math.min(chunk.length, Math.floor((performance.now() - t0) * rate / 1000) - sent);
					for (let i = 0; i < n; i++) chunk[i] = capSample(pos++) / 32768;
					if (n > 0) writer.write(chunk, n);
					sent += Math.max(0, n);
				}, 5);
				require("node:worker_threads").parentPort.postMessage("ready");
			});`, { eval: true, workerData: { ring, sdk: import.meta.resolve(spec) } });
		t.after(() => producer?.terminate());
		await captureRoundTrip(t, {
			worker,
			soundIn: { onState: (_st, ev) => events.push(ev), onRing: (r) => {
				producer = produce(r);
				started = new Promise((ok, fail) => { producer!.once("message", ok); producer!.once("error", fail); });
			} },
		}, events, false, () => started ?? Promise.reject(new Error("onRing was not called")));
		assert.ok(producer, "onRing got the ring");
	});

	// The camera (kwcam, camera.ts): kwcap (guest/src/test/kwcap.c) streams /dev/video0 with V4L2's ioctls (MMAP, as
	// v4l2-ctl --stream-mmap) and prints each frame's sequence number, FNV-1a hash and timestamp.
	const fnv1a = (b: Uint8Array) => {
		let h = 2166136261;
		for (let i = 0; i < b.length; i++) h = Math.imul(h ^ b[i]!, 16777619) >>> 0;
		return h.toString(16).padStart(8, "0");
	};
	const kwcapFrames = (out: string) => [...out.matchAll(/^frame (\d+) seq (\d+) bytes (\d+) fnv ([0-9a-f]{8}) ms ([\d.]+)$/gm)]
		.map((m) => ({ seq: Number(m[2]), bytes: Number(m[3]), fnv: m[4]!, ms: Number(m[5]) }));
	const blackFnv = (f: CameraPixelFormat, w: number, h: number) => {
		const b = new Uint8Array(sdk.cameraFrameBytes(f, w, h));
		sdk.blackFrame(f, w, h, b);
		return fnv1a(b);
	};
	/**
	 * A stream of `count` frames: each one is a frame the source made, bit for bit (the pattern's
	 * frame number from its hash), or black (only before the first picture, and only where the
	 * owner's thread stands between the source and the guest); the pattern's numbers go up (inline:
	 * one by one; else a frame may come twice, as the owner's clock is not the kernel's), the sequence
	 * numbers go up, and frames come no faster than `fps`.
	 */
	const assertStream = (out: string, made: Map<string, number>, f: CameraPixelFormat, w: number, h: number, fps: number, count: number, exact: boolean) => {
		const frames = kwcapFrames(out);
		assert.equal(frames.length, count, out);
		assert.match(out, new RegExp(`kwcap: ${count} frames in [\\d.]+ s \\([\\d.]+ fps\\), format ${f === "I420" ? "YU12" : f} ${w}x${h}, ${fps} fps asked, expbuf ok`), out);
		const black = blackFnv(f, w, h);
		let last = -1, pictures = 0;
		frames.forEach((fr, i) => {
			assert.equal(fr.bytes, sdk.cameraFrameBytes(f, w, h));
			if (i) assert.ok(fr.seq > frames[i - 1]!.seq, `sequence numbers go up: ${fr.seq} after ${frames[i - 1]!.seq}`);
			if (fr.fnv === black && !exact && !pictures) return;
			const n = made.get(fr.fnv);
			assert.ok(n !== undefined, `frame ${i} (fnv ${fr.fnv}) is not a frame the source made`);
			assert.ok(exact ? last < 0 || n === last + 1 : n >= last, `frame ${i} is the pattern's frame ${n}, after ${last}`);
			last = n;
			pictures++;
		});
		assert.ok(pictures >= (exact ? count : count / 2), `${pictures} of ${count} frames are pictures`);
		// The kernel's timer delivers at most one frame per interval: its ticks keep the grid from STREAMON (late
		// ones skip, never rush), so only the first frame's lateness shortens the span, by less than an interval.
		assert.ok(frames.at(-1)!.ms >= (frames.at(-1)!.seq - frames[0]!.seq - 1) * 1000 / fps * 0.95, `${frames.at(-1)!.ms} ms for ${count} frames at ${fps} fps`);
	};
	for (const { worker, shared, name } of TRANSPORTS) ownerThread(worker, () => test(`camera: a guest captures the source's frames through V4L2 /dev/video0, I420, NV12 and YUYV (${name})`, { skip: noCaptureTools }, async (t) => {
		const made = new Map<string, number>();
		const streams: string[] = [];
		const src = sdk.patternSource((n, frame) => made.set(fnv1a(frame), n));
		const vm = await boot(t, {
			log: () => {}, disks: [], worker, shared,
			camera: { read: src.read, onStream: (f) => streams.push(f ? `${f.pixelFormat} ${f.width}x${f.height} ${f.fps}` : "stop") },
		});
		assert.deepEqual(vm.camera, { format: null });
		const run = async (cmd: string) => {
			const r = await vm.exec("sh", ["-c", cmd], { timeout: 120000 });
			assert.equal(r.exitCode, 0, r.stdout + r.stderr);
			return r.stdout + r.stderr;
		};
		assert.match(await run("v=$(cat /sys/class/video4linux/video0/name); echo \"$v\"; ls /dev/video0"), /kwcam\n\/dev\/video0/);
		assert.deepEqual(streams, [], "nothing told before a program streams");
		assertStream(await run("kwcap yuyv 320 240 30 12"), made, "YUYV", 320, 240, 30, 12, !worker);
		assertStream(await run("kwcap nv12 640 480 15 8"), made, "NV12", 640, 480, 15, 8, !worker);
		assertStream(await run("kwcap i420 640 480 30 8"), made, "I420", 640, 480, 30, 8, !worker);
		// A size between two is taken to the nearest one; read() gives whole frames too.
		const r = await run("kwcap yuyv 1000 700 30 3 '' read");
		assert.match(r, /format YUYV 1280x720, 30 fps asked, expbuf n\/a/);
		const rf = [...r.matchAll(/^frame \d+ seq - bytes (\d+) fnv ([0-9a-f]{8})/gm)];
		assert.equal(rf.length, 3);
		for (const m of rf) assert.ok(made.has(m[2]!) || (worker && m[2] === blackFnv("YUYV", 1280, 720)), `read() frame ${m[2]}`);
		assert.deepEqual(streams, ["YUYV 320x240 30", "stop", "NV12 640x480 15", "stop", "I420 640x480 30", "stop", "YUYV 1280x720 30", "stop"]);
		await new Promise((r) => setTimeout(r, 600)); // a worker's stats are at most 500 ms old
		const st = vm.stats().camera;
		assert.ok(st && st.starts === 4 && st.stops === 4 && st.frames >= 31 && (worker || st.blackFrames === 0), JSON.stringify(st));
		assert.deepEqual(vm.camera, { format: null });
	}));
	test("camera: without a picture the guest gets black frames at its rate; without the option no /dev/video0", { skip: noCaptureTools }, async (t) => {
		const vm = await boot(t, { log: () => {}, disks: [], camera: true });
		const r = await vm.exec("sh", ["-c", "kwcap nv12 320 240 10 5"], { timeout: 120000 });
		assert.equal(r.exitCode, 0, r.stdout + r.stderr);
		const r1 = await vm.exec("sh", ["-c", "kwcap h264 320 240 30 1; dmesg | grep kwcam"], { timeout: 60000 });
		assert.match(r1.stderr, /kwcap: \/dev\/video0 does not list H\.264/, "no H.264 without a source that makes it");
		assert.match(r1.stdout, /kwcam: video0, YUV420, NV12, YUYV up to 1280x720/);
		const frames = kwcapFrames(r.stdout);
		assert.equal(frames.length, 5);
		for (const f of frames) assert.equal(f.fnv, blackFnv("NV12", 320, 240));
		assert.ok(frames.at(-1)!.ms >= 3 * 100 * 0.95, r.stdout); // as assertStream()'s
		// kwcap took 5; the timer may have filled one of its buffers more before its STREAMOFF.
		const cs = vm.stats().camera;
		assert.ok(cs && cs.starts === 1 && cs.stops === 1 && cs.frames >= 5 && cs.frames <= 9 && cs.blackFrames === cs.frames, JSON.stringify(cs));
		const vm2 = await boot(t, { log: () => {}, disks: [] });
		const r2 = await vm2.exec("sh", ["-c", "ls /dev/video0; dmesg | grep kwcam"], { timeout: 60000 });
		assert.match(r2.stderr, /\/dev\/video0: No such file/);
		assert.match(r2.stdout, /kwcam: no host camera/);
		assert.equal(vm2.camera, undefined);
	});

	// H.264 (kwcam's compressed format): the source encodes (patternSource's h264: camera-h264.ts H264Pattern, frames by
	// its clock), the guest copies the stream; kwcap h264 prints each chunk with its key-frame flag.
	type Made = Map<string, { n: number; key: boolean; bytes: number }>;
	const kwcapChunks = (out: string) => [...out.matchAll(/^frame (\d+) seq (\d+) bytes (\d+) fnv ([0-9a-f]{8}) ms ([\d.]+) key ([01])$/gm)]
		.map((m) => ({ seq: Number(m[2]), bytes: Number(m[3]), fnv: m[4]!, ms: Number(m[5]), key: m[6] === "1" }));
	/** `asked`: for each key frame asked of the source, the number of the chunk it makes next (that key frame). */
	const h264Source = (made: Made, streams: string[], start = 0, asked: number[] = []): import("../js/node.ts").CameraSource => {
		let next = start;
		const src = sdk.patternSource(undefined, { h264: true, start, onChunk: (n, c, key) => { next = n + 1; made.set(fnv1a(c), { n, key, bytes: c.length }); } });
		return {
			...src,
			onStream: (f, sink) => {
				streams.push(f ? `${f.pixelFormat} ${f.width}x${f.height} ${f.fps}${f.bitrate ? ` ${f.bitrate} ${f.keyInterval}` : ""}` : "stop");
				src.onStream!(f, sink);
			},
			keyFrame: () => {
				asked.push(next);
				src.keyFrame!();
			},
		};
	};
	/**
	 * Each chunk is one the source made, bit for bit, with its size and key-frame flag; they come in the order made,
	 * each once; the first is a key frame, and a gap (chunks dropped) only ever ends at one; sequence numbers count
	 * the chunks and timestamps go up. Gives the source's numbers of the chunks and the gaps.
	 */
	const assertChunks = (out: string, made: Made, count: number) => {
		const cs = kwcapChunks(out);
		assert.equal(cs.length, count, out);
		let last = -1, gaps = 0;
		const ns: number[] = [];
		cs.forEach((c, i) => {
			const m = made.get(c.fnv);
			assert.ok(m, `chunk ${i} (fnv ${c.fnv}) is not one the source made`);
			assert.equal(c.bytes, m.bytes, `chunk ${i}'s size`);
			assert.equal(c.key, m.key, `chunk ${i}'s key-frame flag`);
			if (!i) assert.ok(c.key, "the first chunk is a key frame");
			else {
				assert.ok(m.n > last, `chunk ${i} is the source's ${m.n}, after its ${last}: in order and once`);
				if (m.n !== last + 1) {
					assert.ok(m.key, `a gap (${last} to ${m.n}) ends at a key frame`);
					gaps++;
				}
				assert.equal(c.seq, cs[i - 1]!.seq + 1, "sequence numbers count the chunks");
				assert.ok(c.ms > cs[i - 1]!.ms, `timestamps go up (${cs[i - 1]!.ms}, ${c.ms})`);
			}
			last = m.n;
			ns.push(m.n);
		});
		return { ns, gaps, keys: cs.flatMap((c, i) => (c.key ? [i] : [])), cs };
	};
	for (const { worker, shared, name } of TRANSPORTS) test(`camera: H.264 the source encodes reaches the guest chunk for chunk, in order and once, key frames where the controls say; a guest that stops taking it loses chunks only up to a key frame (${name})`, { skip: noCaptureTools }, async (t) => {
		const made: Made = new Map(), streams: string[] = [], asked: number[] = [];
		const vm = await boot(t, { log: () => {}, disks: [], worker, shared, camera: h264Source(made, streams, 0, asked) });
		const run = async (cmd: string) => {
			const r = await vm.exec("sh", ["-c", cmd], { timeout: 120000 });
			assert.equal(r.exitCode, 0, r.stdout + r.stderr);
			return r.stdout + r.stderr;
		};
		assert.match(await run("dmesg | grep kwcam"), /kwcam: video0, YUV420, NV12, YUYV and H\.264 \(the host's encoder\)/);
		const a = assertChunks(await run("kwcap h264 320 240 30 40 > /tmp/a.txt 2>&1; cat /tmp/a.txt"), made, 40);
		assert.equal(a.gaps, 0);
		assert.deepEqual(a.keys, [0, 30], "a key frame first and every second (the GOP size follows the rate)");
		assert.match(await run("tail -1 /tmp/a.txt"), /format H264 320x240, 30 fps asked, expbuf ok, compressed, sizeimage 115200, frameioc refused/);
		assert.ok(a.cs.at(-1)!.ms >= 39 * 1000 / 30 * 0.8, `${a.cs.at(-1)!.ms} ms for 40 chunks at 30 fps`);
		// the controls: a GOP of 12, a bitrate, a key frame forced after the 16th. The source makes the forced key frame
		// next, but the chunks it made before (the host's queue, the guest's filled buffers) come first: as many as
		// the guest lags behind the source's clock, so the stream is long enough for the queue's 32 and 4 buffers.
		const askedBefore = asked.length;
		const b = assertChunks(await run("kwcap h264 640 480 30 60 '' mmap '' gop=12 bitrate=300000 force=15"), made, 60);
		assert.equal(b.gaps, 0);
		assert.deepEqual(b.keys.slice(0, 2), [0, 12]);
		const forced = asked.slice(askedBefore).find((n) => n > b.ns[0]!);
		assert.ok(forced !== undefined && forced > b.ns[15]!, `a key frame asked for after the guest took the 16th chunk (${b.ns[15]}): ${asked.slice(askedBefore)}`);
		const fi = b.ns.indexOf(forced);
		assert.ok(fi > 15 && b.keys.includes(fi), `the guest got the forced key frame (the source's ${forced}) as one: chunk ${fi}, keys ${b.keys}`);
		assert.deepEqual(b.keys.filter((i) => i < fi), [0, 12, 24, 36, 48].filter((i) => i < fi), `only the GOP's key frames before it: ${b.keys}`);
		if (fi + 12 < 60) assert.equal(b.keys[b.keys.indexOf(fi) + 1], fi + 12, `the GOP counts from it: ${b.keys}`);
		t.diagnostic(`the forced key frame came as chunk ${fi} of 60`);
		// read(): one chunk a read
		const r = await run("kwcap h264 320 240 15 6 '' read");
		const rf = [...r.matchAll(/^frame \d+ seq - bytes (\d+) fnv ([0-9a-f]{8})/gm)];
		assert.equal(rf.length, 6, r);
		for (const m of rf) assert.equal(made.get(m[2]!)?.bytes, Number(m[1]), `read() chunk ${m[2]}`);
		// the guest stops taking buffers for 2.5 s: its four fill, 32 more wait at the host, the rest up to a key frame are dropped
		const c = assertChunks(await run("kwcap h264 320 240 30 75 '' mmap '' stall=5:2500"), made, 75);
		assert.ok(c.gaps >= 1, `a gap after the stall: ${c.ns.join(" ")}`);
		// (a control a program set stays set, as the format does: the later streams keep them)
		assert.deepEqual(streams, ["H264 320x240 30 230400 30", "stop", "H264 640x480 30 300000 12", "stop", "H264 320x240 15 300000 12", "stop", "H264 320x240 30 300000 12", "stop"]);
		await new Promise((r) => setTimeout(r, 600)); // a worker's stats are at most 500 ms old
		const st = vm.stats().camera!;
		assert.ok(st.chunks && st.chunks.dropped > 0 && st.chunks.delivered >= 161 && st.chunks.tooLarge === 0 && st.blackFrames === 0, JSON.stringify(st));
	});

	test("sound: worker mode delivers PCM via SharedArrayBuffer SoundSink.onRing without wake messages (Alpine)", { skip: noAlpine }, async (t) => {
		let reader: InstanceType<typeof sdk.SoundRingReader> | undefined;
		let totalFrames = 0;
		const formats = new Set<string>();
		const events: string[] = [];
		/** The ring's records in order: its state records, and "pcm" once per run of chunks. */
		const records: string[] = [];
		const fallbackChunks: number[] = [];
		const drain = (queued: number) => {
			for (let rec; (rec = reader?.readNext());) {
				if (rec.event) { records.push(rec.event); continue; }
				if (records.at(-1) !== "pcm") records.push("pcm");
				formats.add(`${rec.format.rate}/${rec.format.channels}/${rec.format.format}`);
				totalFrames += Math.floor(rec.data.length / rec.format.frameBytes);
				reader!.setQueuedFrames(queued);
			}
		};
		const vm = await boot(t, {
			worker: true, shared: true, log: () => {}, distro: alpine!,
			display: () => ({ width: 320, height: 240 }),
			sound: {
				rate: 48000,
				onRing: (ring) => {
					reader = new sdk.SoundRingReader(ring);
				},
				onState: (_st, ev) => {
					if (ev === "prepare" || ev === "drain" || ev === "stop" || ev === "close") drain(0);
					events.push(ev);
				},
				// Set alongside onRing to verify onRing takes priority over onChunk in shared worker mode.
				onChunk: (c) => { fallbackChunks.push(c.frames); return 0; },
			},
		});
		assert.ok(reader, "onRing received SharedArrayBuffer on boot");
		const poll = setInterval(() => drain(64), 20);
		try {
			const { s, waitFor } = screen(vm);
			await waitFor(PROMPT);
			const at = s.text.length;
			vm.write("glimmer --test 2\n");
			await waitFor(/glimmer: test sound done/, at, 30000);
			await waitFor(PROMPT, s.text.length - 200);
			await new Promise((r) => setTimeout(r, 150));
		} finally {
			clearInterval(poll);
		}
		assert.equal(fallbackChunks.length, 0, "onChunk stayed idle when onRing was attached");
		assert.deepEqual([...formats], ["22050/2/2"]);
		assert.equal(totalFrames, 66150);
		assert.deepEqual([events[0], events.at(-1)], ["open", "close"], events.join(","));
		drain(0);
		// The ring carries the state changes too, the PCM between its start and the stop or drain.
		assert.deepEqual(records.filter((r) => r !== "pcm"), events, records.join(","));
		const pcm = records.indexOf("pcm");
		assert.ok(pcm > 0 && records[pcm - 1] === "start" && /^(stop|drain)$/.test(records[pcm + 1]!), records.join(","));
		vm.write("poweroff\n");
		assert.equal((await vm.exited).code, 0);
	});

	test("WorkerKernel: sync() is a round trip, and a request the worker never answered resolves false with a persistent disk", async () => {
		// A stand-in worker: records what is posted, and lets the test answer.
		type Msg = { t: string; id?: number };
		const make = () => {
			const posted: Msg[] = [];
			let h!: { message(m: unknown): void; error(e: unknown): void; exit(): void };
			const endpoint = { post: (m: Msg) => posted.push(m), listen: (x: typeof h) => { h = x; }, terminate: () => {} };
			const vm = new sdk.WorkerKernel(endpoint as never, { onProgress: () => {}, log: () => {} });
			return { vm, posted, h: () => h };
		};
		const stats = { switches: 0, idles: 0, yields: 0, uptimeMs: 1, compileMs: 0, block: {}, jit: {} };
		const disk = (persistent: boolean) => ({ index: 0, kind: "file", size: 512, readOnly: false, persistent, flushSeq: 0, saving: false });
		for (const persistent of [true, false]) {
			const { vm, posted, h } = make();
			h().message({ t: "started", cmdline: "", memoryMiB: 1, memory64: false, stats, disks: [disk(persistent)], skipped: [] });
			await vm.started;
			const answered = vm.sync({ timeout: 50 });
			const sync = posted.find((m) => m.t === "sync")!;
			assert.equal((sync as { timeout?: number }).timeout, 50);
			h().message({ t: "synced", id: sync.id, ok: false });
			assert.equal(await answered, false, "the worker's answer is the result");
			const open = vm.sync();
			h().exit(); // the worker died with the request open
			assert.equal(await open, !persistent);
			assert.equal((await vm.exited).kind, "fatal");
			assert.equal(await vm.sync(), true, "after the exit: nothing can become dirty");
		}
	});

	for (const { worker, name } of MODES) test(`data disk from the bundled template: sync() saves what the guest has not written back (${name}${worker ? ", a file disk spec" : ""})`, async (t) => {
		const dir = mkdtempSync(path.join(tmpdir(), "unkernel-api-"));
		try {
			const module = await WebAssembly.compile(readFileSync(kernelFile));
			const tpl = bundledBoot(module).datadisk;
			assert.ok(tpl, "the bundle carries the data disk template (kernel/build.sh datadisk)");
			const file = path.join(dir, "data.img");
			await createImageFromKwsparse(file, tpl);
			// Inline: a FileDisk object (the caller closes it); worker: a spec, built and closed in the worker.
			let disk: InstanceType<typeof FileDisk> | undefined;
			const disks = () => (worker ? [{ kind: "file" as const, path: file }] : [disk = new FileDisk(file)]);
			let vm = await boot(t, { worker, kernel: module, disks: disks(), log: () => {} });
			let { s, waitFor } = screen(vm);
			await waitFor(PROMPT);
			let at = s.text.length;
			// Slow the guest's writeback and journal commits down: only the sync request gets the file out.
			vm.write("echo 360000 > /proc/sys/vm/dirty_expire_centisecs; echo 360000 > /proc/sys/vm/dirty_writeback_centisecs; " +
				"mount -o remount,commit=600 /data && echo kept-$((6*7)) > /data/kept.txt && echo written\n");
			await waitFor(/^written/m, at);
			assert.equal(await vm.sync({ timeout: 10000 }), true, "the kernel confirms the sync");
			if (vm instanceof sdk.KernelInstance) assert.ok(vm.kernel.syncs.flushedSeq > 0, "the kernel reported the end of its sync (wasm_sync_end)");
			if (vm instanceof sdk.WorkerKernel) {
				const d = vm.disks[0]!;
				assert.deepEqual({ index: d.index, kind: d.kind, persistent: d.persistent, readOnly: d.readOnly, size: d.size }, { index: 0, kind: "file", persistent: true, readOnly: false, size: 4 * 2 ** 30 });
			}
			assert.equal((await vm.stop({ reason: "no clean shutdown" })).kind, "stopped");
			disk?.close();

			vm = await boot(t, { worker, kernel: module, disks: disks(), log: () => {} });
			({ s, waitFor } = screen(vm));
			await waitFor(PROMPT);
			at = s.text.length;
			vm.write("cat /data/kept.txt\n");
			await waitFor(/kept-42/, at);
			vm.write("poweroff\n");
			assert.equal((await vm.exited).code, 0);
			disk?.close();
			if (vm instanceof sdk.WorkerKernel) assert.ok(vm.disks[0]!.flushSeq > 0 && vm.stats().block.flushes > 0, "the final snapshot has the flushes");
		} finally {
			rmSync(dir, { recursive: true, force: true });
		}
	});

	// lz4 decompresses a cluster into its output pages as one buffer, which erofs maps with vm_map_ram(); the flat
	// vmalloc (kernel.md, Memory model) cannot map scattered pages, so erofs bounces them through a contiguous buffer.
	test("erofs: lz4 and lz4hc images, also with big physical clusters, read back what mkfs.erofs packed",
		{ skip: !existsSync(mkfsErofs) && `no ${mkfsErofs} (guest/tools/erofs-utils.sh)` }, async (t) => {
		const dir = mkdtempSync(path.join(tmpdir(), "unkernel-api-erofs-"));
		t.after(() => rmSync(dir, { recursive: true, force: true }));
		const src = path.join(dir, "src");
		mkdirSync(src);
		// Text that lz4 shrinks several times (a cluster's output spans several pages), and bytes half of which it cannot.
		const text = Array.from({ length: 20000 }, (_, i) => `line ${i}: the quick brown fox ${(i * 7919) % 1000}\n`).join("");
		const mixed = new Uint8Array(1 << 20);
		for (let i = 0, x = 1; i < mixed.length; i++) x = (x * 1103515245 + 12345) >>> 0, mixed[i] = i & 64 ? x >>> 24 : (i >> 9) & 0xff;
		writeFileSync(path.join(src, "text.txt"), text);
		writeFileSync(path.join(src, "mixed.bin"), mixed);
		const want = [text, mixed].map((b) => createHash("md5").update(b).digest("hex"));
		const images = [["lz4"], ["lz4hc"], ["lz4hc", "-C65536"], ["lz4", "-C131072", "-Efragments"]];
		for (const [i, opts] of images.entries())
			await promisify(execFile)(mkfsErofs, [`-z${opts[0]}`, ...opts.slice(1), path.join(dir, `${i}.erofs`), src]);
		const disks = images.map((_, i) => new FileDisk(path.join(dir, `${i}.erofs`), { readOnly: true }));
		const vm = await boot(t, { log: () => {}, disks });
		t.after(() => { for (const d of disks) d.close(); }); // after boot()'s, which stops the kernel
		for (const [i, opts] of images.entries()) {
			const r = await vm.exec("sh", ["-c", `mkdir -p /mnt/e${i} && mount -t erofs -o ro /dev/wd${"abcd"[i]} /mnt/e${i} && cd /mnt/e${i} && md5sum text.txt mixed.bin`],
				{ timeout: 120000 });
			assert.equal(r.exitCode, 0, `-z${opts.join(" ")}: ${r.stderr}`);
			assert.deepEqual(r.stdout.trim().split("\n").map((l) => l.split(/\s+/)[0]), want, `-z${opts.join(" ")}`);
		}
		assert.doesNotMatch((await vm.exec("dmesg")).stdout, /erofs.*(failed|error)|vmap/);
	});

	test("jit option: kwemu's JIT tier compiles hot guest code when on (the default) and nothing when off", async (t) => {
		// sha256 over busybox (~1 MiB) runs well past the 2^17-instruction threshold.
		const run = async (jit: boolean | undefined) => {
			const logs: string[] = [];
			const vm = await boot(t, { log: (m) => logs.push(m), ...(jit === undefined ? {} : { jit }) });
			const { s, waitFor } = screen(vm);
			await waitFor(PROMPT);
			const at = s.text.length;
			vm.write("sha256sum /bin/busybox; echo jit-$((6*7))\n");
			await waitFor(/jit-42/, at);
			const sum = s.text.slice(at).match(/\b[0-9a-f]{64}\b/)?.[0];
			vm.write("poweroff\n");
			assert.equal((await vm.exited).code, 0);
			return { sum, st: vm.stats().jit, logs };
		};
		const [on, off] = await Promise.all([run(undefined), run(false)]);
		if (!kernelHasJit) {
			// A kernel without the tier never asks for it, whatever the option says.
			assert.ok(!on.st.requested && !off.st.requested && on.st.compiled === 0, JSON.stringify(on.st));
			assert.ok(on.sum && on.sum === off.sum, `same sha256 with and without the JIT option: ${on.sum} vs ${off.sum}`);
			t.diagnostic("this kernel has no JIT tier (kw_host_jit_*): checked the option only");
			return;
		}
		assert.ok(on.st.enabled && on.st.requested, JSON.stringify(on.st));
		assert.ok(on.st.compiled > 0 && on.st.compileMs > 0 && on.st.bytes > 0, JSON.stringify(on.st));
		assert.equal(on.st.failed, 0, on.logs.join("\n"));
		assert.equal(on.st.live, on.st.compiled - on.st.freed);
		assert.ok(on.st.maxLive >= on.st.live && on.st.maxLive <= 1024);
		assert.equal(on.st.refused, 0);
		assert.ok(on.st.collected >= 0 && on.st.retained === on.st.freed - on.st.collected, JSON.stringify(on.st));
		assert.deepEqual({ ...off.st, compileMs: 0 }, {
			enabled: false, requested: true, compiled: 0, live: 0, maxLive: 0, freed: 0, failed: 0, compileMs: 0, maxCompileMs: 0, bytes: 0,
			collected: 0, retained: 0, maxRetained: 0, gcNudges: 0, refused: 0,
		});
		assert.ok(on.sum && on.sum === off.sum, `same sha256 with and without the JIT: ${on.sum} vs ${off.sum}`);
	});

	test("JitHost: prompts a collection once freed modules pile up uncollected, refuses compiles at the limit", async () => {
		// A stand-in for the kernel: a memory holding one module in kwemu's shape
		// (imports env.memory, exports f: (i64, i64, i64, i64) -> i64) and a table of stubs.
		const T = [0x60, 4, 0x7e, 0x7e, 0x7e, 0x7e, 1, 0x7e];
		const mod = [0, 97, 115, 109, 1, 0, 0, 0, 1, 1 + T.length, 1, ...T, 2, 15, 1, 3, 101, 110, 118, 6, 109, 101, 109, 111, 114, 121, 2, 0, 0,
			3, 2, 1, 0, 7, 5, 1, 1, 102, 0, 0, 10, 6, 1, 4, 0, 0x20, 0, 0x0b];
		const memory = new WebAssembly.Memory({ initial: 1 });
		new Uint8Array(memory.buffer).set(mod, 64);
		const stub = new WebAssembly.Instance(new WebAssembly.Module(new Uint8Array(mod)), { env: { memory } }).exports.f;
		const table = new WebAssembly.Table({ element: "anyfunc", initial: 8 });
		for (let i = 1; i < 8; i++) table.set(i, stub);
		const logs: string[] = [];
		const host = new sdk.JitHost({ memory: () => memory, memory64: () => false, log: (m) => logs.push(m), retainedNudge: 2, retainedLimit: 4 });
		host.attach({ __indirect_function_table: table });
		// available, 32-bit memory, env.table, SIMD, fused multiply-adds, tail calls, module format v2 (KW_JIT_V2=1), chaining (KW_JIT_CHAIN=0: off), wide multiply
		const simd = sdk.jitSimd(), tail = sdk.jitTail();
		const v2 = process.env.KW_JIT_V2 === "1";
		const loop = !v2 && process.env.KW_JIT_TAIL === "loop";
		assert.equal(host.caps(), 3 | 16 | (simd ? 32 : 0) | (simd && sdk.jitFma() ? 64 : 0) | (tail ? 128 : 0) |
			(v2 ? 256 : 0) | ((tail || loop) && process.env.KW_JIT_CHAIN !== "0" ? 512 : 0) | (sdk.jitWideMul() ? 1024 : 0));
		// Finalizers never run inside one synchronous loop, so nothing is collected here.
		const results: number[] = [];
		for (let i = 0; i < 6; i++) {
			const r = host.compile(64, mod.length, 1 + (i % 7));
			results.push(r);
			if (r === 0) host.free(1 + (i % 7));
		}
		assert.deepEqual(results, [0, 0, 0, 0, -1, -1]);
		const st = host.stats;
		assert.deepEqual({ compiled: st.compiled, freed: st.freed, live: st.live, failed: st.failed, refused: st.refused, collected: st.collected, retained: st.retained, maxRetained: st.maxRetained },
			{ compiled: 4, freed: 4, live: 0, failed: 0, refused: 2, collected: 0, retained: 4, maxRetained: 4 });
		// Nudged on every compile (not on a free) with 2 or more uncollected: compiles 3-6.
		assert.equal(st.gcNudges, 4);
		assert.equal(table.get(1), stub);
		assert.equal(logs.length, 1, logs.join("\n"));
		// With a GC the modules are collected and compiling resumes.
		const gc = (globalThis as { gc?: () => void }).gc;
		if (gc) {
			for (let i = 0; i < 50 && host.stats.collected < 4; i++) {
				gc();
				await new Promise((r) => setTimeout(r, 20));
			}
			assert.equal(host.stats.collected, 4);
			assert.equal(host.stats.retained, 0);
			assert.equal(host.compile(64, mod.length, 1), 0);
			host.free(1);
		}
	});

	test("worker mode: Wisp from a net spec reaches a local Wisp server", async (t) => {
		const { withWisp } = await import("./net-helpers.ts");
		await withWisp(async (_b, seen, url) => {
			const vm = await boot(t, { worker: true, log: () => {}, net: { kind: "net", backend: { kind: "wisp", servers: [url] } } });
			const { s, waitFor } = screen(vm);
			await waitFor(PROMPT);
			const at = s.text.length;
			vm.write("/usr/lib/kw/net wait; wget -q -T 3 -O /dev/null http://echo.test/; echo wisp-tried\n"); // the prompt can come before the lease
			await waitFor(/^wisp-tried/m, at);
			assert.ok(seen.hosts.includes("echo.test:80"), JSON.stringify(seen));
			vm.write("poweroff\n");
			assert.equal((await vm.exited).code, 0);
		});
	});

	for (const { worker, name } of MODES) test(`Wisp networking through UNKERNEL_TEST_WISP (${name})`, { skip: !process.env.UNKERNEL_TEST_WISP && "set UNKERNEL_TEST_WISP=wss://... (needs internet)" }, async (t) => {
		const logs: string[] = [], servers = process.env.UNKERNEL_TEST_WISP!.split(",");
		const headers = { Origin: "http://localhost" };   // Node's WebSocket sends none, and some servers want one
		const vm = await boot(t, { worker, log: (m) => logs.push(m), net: worker ? { kind: "net", backend: { kind: "wisp", servers, headers } }
			: wispBackend(servers, { headers, log: (m) => logs.push(m) }) });
		const { s, waitFor } = screen(vm);
		await waitFor(PROMPT);
		const at = s.text.length;
		vm.write("/usr/lib/kw/net wait; wget -q -O - http://example.com/ | grep -o '<title>.*</title>'; echo wisp-done\n");
		await waitFor(/^wisp-done/m, at, 90000);
		assert.match(s.text.slice(at), /<title>Example Domain<\/title>/, logs.join("\n"));
		vm.write("poweroff\n");
		assert.equal((await vm.exited).code, 0);
	});

	// Linux sends at most its own buffer (256 KiB) ahead of the host's credit and never asks for more,
	// so a host that waited for half of a larger buffer to fill before granting credit stalled it for good.
	test("vsock: a host buffer larger than the guest's window does not stall the guest's sends (inline)",
		{ skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, async (t) => {
		const SIZE = 2 << 20;
		const vm = await boot(t, { log: () => {}, vsock: { bufferSize: 1 << 20 } });
		const { s, waitFor } = screen(vm);
		await waitFor(PROMPT);
		const l = vm.vsock!.listen(5000);
		const got = (async () => {
			const c = (await l.accept())!;
			let n = 0;
			for await (const chunk of c.readable) n += chunk.length;
			await c.writable.close();
			return n;
		})();
		const at = s.text.length;
		vm.write(`dd if=/dev/zero bs=65536 count=${SIZE / 65536} 2>/dev/null | kwbox vsock connect 5000; echo rc=$?\n`);
		await waitFor(/rc=0/, at, 30000);
		assert.equal(await got, SIZE);
		l.close();
		vm.write("poweroff\n");
		assert.equal((await vm.exited).code, 0);
	});

	// With kwshm, the device not offered is checked in the inline createKernel() suite.
	test("shm: the option on a kernel without kwshm", { skip: kernelHasShm && "the kernel under test has kwshm" }, async (t) => {
		// Requests fail at once with ENODEV.
		const vm = await boot(t, { log: () => {}, shm: true });
		assert.ok(vm.shm);
		await assert.rejects(vm.shm!.open("x"), (e: Error & { code?: string }) => e.code === "ENODEV");
		await assert.rejects(vm.shm!.openId(1), (e: Error & { code?: string }) => e.code === "ENOENT");
		await vm.stop();
	});

	/** FNV-1a 32, as guest/src/kwshm.c prints it. */
	const fnv32 = (b: Uint8Array) => {
		let h = 2166136261;
		for (let i = 0; i < b.length; i++) h = Math.imul(h ^ b[i]!, 16777619);
		return (h >>> 0).toString(16).padStart(8, "0");
	};
	/** kwshm.c's memfd pattern. */
	const shmPattern = (n: number, seed: number) => {
		const b = new Uint8Array(n);
		for (let i = 0, x = seed; i < n; i++) b[i] = (x = (Math.imul(x, 1103515245) + 12345) >>> 0) >>> 24;
		return b;
	};

	for (const { worker, name } of MODES) describe(`direct networking, vsock and shm, one kernel (${name})`, { concurrency: 1 }, () => {
		const net = worker ? { kind: "net" as const, backend: { kind: "direct" as const }, hostLoopback: true } : new NetStack({ backend: directBackend(), hostLoopback: true });
		const k = sharedKernel(() => ({
			worker, log: () => {}, net,
			// vsock: a small window (16 times smaller than the transfers) so the credit runs out over and over.
			...(kernelHasVsock && { vsock: { bufferSize: 64 * 1024 } }),
			...(kernelHasShm && { shm: true }),
		}));
		/** Shm handles the poweroff test checks. */
		const held: Array<import("../js/node.ts").ShmFile> = [];

		test(`direct networking: the guest fetches from a host HTTP server through the gateway${worker ? " (a net spec)" : ""}`, async () => {
			const http = createServer((_req, res) => res.end("hello from the host\n"));
			await new Promise<void>((r) => http.listen(0, "127.0.0.1", r));
			const port = (http.address() as AddressInfo).port;
			try {
				const { vm, s, waitFor } = k;
				await waitFor(PROMPT);
				const at = s.text.length;
				vm.write(`/usr/lib/kw/net wait; wget -q -O - http://10.0.2.2:${port}/ && echo fetch-ok\n`); // the prompt can come before the lease
				await waitFor(/hello from the host[\s\S]*fetch-ok/, at);
				if (net instanceof NetStack) assert.ok(net.stats.tcpOpened >= 1);
				else {
					await new Promise((r) => setTimeout(r, 700)); // the next stats snapshot
					assert.ok(vm.stats().net!.tcpOpened >= 1, JSON.stringify(vm.stats().net));
				}
			} finally {
				http.close();
			}
		});

		test("vsock: guest to a host listener and host to a guest listener, 4 MiB each way by checksum under credit flow control, half-close, refused and reset",
			{ skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, async (t) => {
			const { createHash } = await import("node:crypto");
			const sha = (b: Uint8Array) => createHash("sha256").update(b).digest("hex");
			const SIZE = 4 << 20;
			const { vm, s, waitFor } = k;
			const v = vm.vsock!;
			assert.ok(v, "vm.vsock with the vsock option");
			// Inline: the host refuses some of the guest's packets for now; the kernel must send them again, in order.
			const dev = vm instanceof sdk.KernelInstance ? vm.kernel.vsock : undefined;
			if (dev) {
				dev.refuse = () => Math.random() < 0.05;
				t.after(() => { dev.refuse = undefined; });
			}
			await waitFor(PROMPT);
			assert.equal(v.guestCid, 3);

			// 1. The guest connects to a host listener that echoes everything back; both directions at once.
			const echo = v.listen(5000);
			assert.throws(() => v.listen(5000), (e: Error & { code?: string }) => e.code === "EADDRINUSE");
			const echoed = (async () => {
				const c = await echo.accept();
				assert.ok(c && c.localPort === 5000 && c.remotePort > 0);
				const hash = createHash("sha256");
				let n = 0;
				await c.readable.pipeThrough(new TransformStream<Uint8Array, Uint8Array>({
					transform(chunk, ctl) { hash.update(chunk); n += chunk.length; ctl.enqueue(chunk); },
				})).pipeTo(c.writable); // ends with a half-close once the guest's EOF arrives
				return { n, sum: hash.digest("hex"), closed: await c.closed };
			})();
			let at = s.text.length;
			vm.write(`head -c ${SIZE} /dev/urandom > /tmp/blob; kwbox vsock connect 5000 < /tmp/blob > /tmp/back; echo rc=$?; sha256sum /tmp/blob /tmp/back\n`);
			await waitFor(/rc=\d+[\s\S]*\/tmp\/back/, at, 120000);
			const out1 = s.text.slice(at);
			assert.match(out1, /rc=0/, out1);
			const blob = out1.match(/([0-9a-f]{64})\s+\/tmp\/blob/)?.[1], back = out1.match(/([0-9a-f]{64})\s+\/tmp\/back/)?.[1];
			const e = await echoed;
			assert.equal(e.n, SIZE);
			assert.equal(e.sum, blob, "what the host received is what the guest sent");
			assert.equal(back, blob, "what the guest received back is what it sent");
			assert.equal(e.closed, "closed", "an orderly close");
			echo.close();

			// 2. The host connects to a guest listener and sends 4 MiB; the guest has already
			// sent its reply and shut down its side (a half-close), so the host reads it, then EOF.
			at = s.text.length;
			vm.write("echo reply-$((6*7)) > /tmp/reply; kwbox vsock listen 5001 < /tmp/reply > /tmp/in; echo rc=$?; sha256sum /tmp/in\n");
			await waitFor(/kwvsock: listening on port 5001/, at);
			const data = new Uint8Array(SIZE);
			for (let i = 0, x = 12345; i < SIZE; i++) data[i] = (x = (x * 1103515245 + 12345) >>> 0) >>> 24;
			const c = await v.connect(5001);
			assert.ok(c.localPort >= 49152 && c.remotePort === 5001);
			const replyP = (async () => {
				const chunks: Uint8Array[] = [];
				for await (const chunk of c.readable) chunks.push(chunk);
				return new TextDecoder().decode(Buffer.concat(chunks));
			})();
			const w = c.writable.getWriter();
			for (let i = 0; i < SIZE; i += 100000) await w.write(data.subarray(i, i + 100000));
			await w.close();
			assert.equal(await replyP, "reply-42\n");
			assert.equal(await c.closed, "closed");
			await waitFor(/rc=\d+[\s\S]*\/tmp\/in/, at, 120000);
			const out2 = s.text.slice(at);
			assert.match(out2, /rc=0/, out2);
			assert.equal(out2.match(/([0-9a-f]{64})\s+\/tmp\/in/)?.[1], sha(data), "the guest got exactly what the host sent");

			// 3. Refused both ways, and a reset by the host while the guest sends.
			await assert.rejects(v.connect(5999), (e: Error & { code?: string }) => e.name === "VsockError" && e.code === "ECONNREFUSED");
			at = s.text.length;
			vm.write("kwbox vsock connect 5002 < /dev/null; echo rc=$?\n");
			await waitFor(/rc=\d/, at);
			assert.match(s.text.slice(at), /kwvsock: connect: Connection reset by peer[\s\S]*rc=1/);
			let resetClosed: Promise<string> | undefined;
			const rst = v.listen(5003, (conn) => {
				resetClosed = conn.closed;
				void (async () => {
					const r = conn.readable.getReader();
					await r.read();
					conn.reset();
					await r.read().catch(() => {});
				})();
			});
			at = s.text.length;
			vm.write("yes | kwbox vsock connect 5003 > /dev/null; echo rc=$?\n");
			await waitFor(/rc=\d/, at);
			assert.match(s.text.slice(at), /kwvsock: send: Broken pipe[\s\S]*rc=1/);
			assert.equal(await resetClosed, "reset");
			rst.close();

			const st = v.stats;
			assert.ok(st.accepted >= 2 && st.connected >= 1 && st.refused >= 2 && st.resets >= 1 && st.violations === 0, JSON.stringify(st));
			assert.ok(st.bytesIn > SIZE && st.bytesOut === 2 * SIZE, JSON.stringify(st)); // in: the blob, the reply, some of yes; out: the echo and the data
			if (dev) assert.ok(dev.stats.refused > 0, "the refusal path ran");
			assert.equal(st.open, 0, "nothing left open");
			assert.deepEqual(vm.stats().vsock, st);
		});

		test("shm: guest shmem files read and written in place by name and by a guest export's id; sparse, resized, refused, released",
			{ skip: !kernelHasShm && "the kernel under test has no kwshm" }, async () => {
			const { createHash } = await import("node:crypto");
			const sha = (b: Uint8Array) => createHash("sha256").update(b).digest("hex");
			const { vm, s, waitFor } = k;
			const shm = vm.shm!;
			assert.ok(shm, "vm.shm with the shm option");
			await waitFor(PROMPT);
			let marks = 0;
			/** Run a shell line and wait for it to finish; returns its output. */
			const sh = async (cmd: string, ms = 60000) => {
				const m = `done-${++marks}`;
				const at = s.text.length;
				vm.write(`${cmd}; echo done-$((${marks}))\n`);
				await waitFor(new RegExp(`\\n${m}\\r?\\n`), at, ms);
				return s.text.slice(at);
			};
			const guestSha = async (file: string) => {
				const out = await sh(`sha256sum ${file}`);
				return out.match(new RegExp(`([0-9a-f]{64})\\s+${file.replace(/\//g, "\\/")}`))?.[1];
			};
			const rejects = (p: Promise<unknown>, code: string, what: string) =>
				assert.rejects(p, (e: Error & { code?: string }) => e.name === "ShmError" && e.code === code, what);

			// 1. A patterned 8 MiB file the guest wrote, read back by checksum.
			const BIG = 8 << 20;
			await sh(`dd if=/dev/urandom of=/dev/shm/big bs=65536 count=${BIG / 65536} 2>/dev/null`);
			const big = await shm.open("big");
			assert.deepEqual({ size: big.size, pages: big.pages, origin: big.origin, writable: big.writable, gen: big.generation, name: big.name },
				{ size: BIG, pages: BIG / 4096, origin: "host", writable: true, gen: 1, name: "big" });
			let content = await big.read();
			assert.equal(content.length, BIG);
			assert.equal(sha(content), await guestSha("/dev/shm/big"), "the host read what the guest wrote");
			assert.equal(sha(await big.read(4095, 10000)), sha(content.subarray(4095, 14095)), "an unaligned read across pages");
			if (!worker) {
				const views = (big as import("../js/node.ts").InlineShmFile).views(100, BIG - 200);
				assert.ok(views.length >= 1 && views.every((v) => v.buffer === (vm as import("../js/node.ts").KernelInstance).kernel.memory.buffer), "views of the kernel's memory");
				assert.equal(sha(Buffer.concat(views)), sha(content.subarray(100, BIG - 100)), "the views cover the range in order");
			} else if ((testCpus ?? 1) > 1) {
				// An SMP kernel (UNKERNEL_TEST_CPUS): the worker shares its memory with this thread, which reads in place.
				assert.equal(big.inPlace, true, "in place in worker mode with an SMP kernel");
				const views = big.views(100, BIG - 200);
				assert.ok(views.length >= 1 && views.every((v) => v.buffer instanceof SharedArrayBuffer), "views of the shared memory");
				assert.equal(sha(Buffer.concat(views)), sha(content.subarray(100, BIG - 100)), "the views cover the range in order");
			} else {
				assert.throws(() => big.views(), (e: Error & { code?: string }) => e.code === "EOPNOTSUPP", "no views in worker mode with the UP kernel");
			}

			// 2. The host writes into it (unaligned, across many pages); the guest sees the bytes.
			const patch = shmPattern(3 * 1048576 + 777, 99);
			await big.write(1048576 + 123, patch);
			content.set(patch, 1048576 + 123);
			assert.equal(await guestSha("/dev/shm/big"), sha(content), "the guest reads what the host wrote");
			await rejects(big.write(BIG - 10, new Uint8Array(11)), "EINVAL", "a write past the end");
			await rejects(big.read(BIG, 1), "EINVAL", "a read past the end");

			// 3. A file the host creates, for data to the guest.
			const CR = 5 * 1048576 + 100;
			const created = await shm.create("fromhost", CR, { mode: 0o644 });
			assert.equal(created.size, CR);
			assert.equal(sha(await created.read()), sha(new Uint8Array(CR)), "created as zeros");
			const fromHost = shmPattern(CR, 5);
			await created.write(0, fromHost);
			let out = await sh("stat -c '%s %a' /dev/shm/fromhost");
			assert.match(out, new RegExp(`\\n${CR} 644\\r?\\n`));
			assert.equal(await guestSha("/dev/shm/fromhost"), sha(fromHost), "the guest reads the host's file");
			await rejects(shm.create("fromhost", 10), "EEXIST", "create does not replace");

			// 4. A memfd the guest exports through /dev/kwshm; the host opens it by id.
			const MFD = 3000000;
			let at = s.text.length;
			vm.write(`kwbox shm memfd ${MFD} 7\n`);
			await waitFor(/kwshm: id=(\d+) size=(\d+) pages=(\d+) fnv=([0-9a-f]{8})/, at);
			const [, idS, sizeS, pagesS, fnvS] = s.text.slice(at).match(/kwshm: id=(\d+) size=(\d+) pages=(\d+) fnv=([0-9a-f]{8})/)!;
			assert.deepEqual([Number(sizeS), Number(pagesS)], [MFD, Math.ceil(MFD / 4096)]);
			const mfd = await shm.openId(Number(idS));
			assert.deepEqual({ size: mfd.size, origin: mfd.origin, writable: mfd.writable, name: mfd.name }, { size: MFD, origin: "guest", writable: true, name: undefined });
			const mfdData = await mfd.read();
			assert.equal(fnv32(mfdData), fnvS, "the guest's memfd as it wrote it");
			assert.equal(fnv32(mfdData), fnv32(shmPattern(MFD, 7)));
			const hello = new TextEncoder().encode("hello from the host");
			await mfd.write(5000, hello);
			mfdData.set(hello, 5000);
			at = s.text.length;
			vm.write("\n");
			await waitFor(/kwshm: fnv=([0-9a-f]{8}) size=/, at);
			assert.equal(s.text.slice(at).match(/kwshm: fnv=([0-9a-f]{8})/)![1], fnv32(mfdData), "the guest sees the host's write in its memfd");
			const second = await shm.openId(Number(idS));
			await second.close(); // a guest export: only this handle ends
			assert.equal(await second.closed, "closed");
			assert.equal(mfd.size, MFD, "the other handle still works");
			at = s.text.length;
			vm.write("q\n");
			assert.equal(await mfd.closed, "released", "the export dies with the guest's /dev/kwshm file");
			await waitFor(PROMPT, at);
			await rejects(mfd.read(0, 1), "EBADF", "a closed handle");
			await rejects(shm.openId(Number(idS)), "ENOENT", "the id is gone");
			// Released by ioctl, with the helper still running; an unlinked shm file, read-only for the host, a range.
			await sh("dd if=/dev/urandom of=/dev/shm/ranged bs=65536 count=4 2>/dev/null");
			const rangedSha = createHash("sha256");
			const rangedHost = await shm.open("ranged");
			rangedSha.update((await rangedHost.read()).subarray(8192, 8192 + 50000));
			await rangedHost.close();
			at = s.text.length;
			vm.write("kwbox shm export /dev/shm/ranged -u -r -o 8192 -l 50000\n");
			await waitFor(/kwshm: id=(\d+) size=50000 pages=13 /, at);
			const ranged = await shm.openId(Number(s.text.slice(at).match(/kwshm: id=(\d+) size=50000/)![1]));
			assert.deepEqual({ size: ranged.size, writable: ranged.writable }, { size: 50000, writable: false });
			assert.equal(sha(await ranged.read()), rangedSha.digest("hex"), "the range of an unlinked file");
			await rejects(ranged.write(0, new Uint8Array(1)), "EACCES", "a read-only export");
			at = s.text.length;
			vm.write("release\n");
			await waitFor(/kwshm: released/, at);
			assert.equal(await ranged.closed, "released");
			vm.write("q\n");
			await waitFor(PROMPT, at);

			// 5. A sparse file: the export allocates its holes.
			await sh("truncate -s 16M /dev/shm/sparse; printf X | dd of=/dev/shm/sparse bs=1 seek=8388608 conv=notrunc 2>/dev/null");
			out = await sh("du -k /dev/shm/sparse");
			assert.ok(Number(out.match(/\n(\d+)\s+\/dev\/shm\/sparse/)![1]) < 100, `holes before the export: ${out}`);
			const sparse = await shm.open("sparse");
			assert.deepEqual([sparse.size, sparse.pages], [16 << 20, 4096]);
			const sp = await sparse.read();
			assert.equal(sp[8388608], 0x58);
			sp[8388608] = 0;
			assert.ok(sp.every((b) => b === 0), "zeros elsewhere");
			out = await sh("du -k /dev/shm/sparse");
			assert.equal(Number(out.match(/\n(\d+)\s+\/dev\/shm\/sparse/)![1]), 16384, `all allocated after the export: ${out}`);
			await sparse.close();

			// 6. The guest truncates and grows the file while the host holds it.
			assert.equal(await big.isStale(), false);
			assert.equal(await big.refresh(), false, "nothing to refresh");
			await sh("truncate -s 4M /dev/shm/big");
			assert.equal(await big.isStale(), true, "a truncation makes the view stale");
			assert.equal(big.size, BIG, "until refreshed the view keeps its pages");
			assert.equal(sha(await big.read()), sha(content), "the held pages, stale but intact");
			assert.equal(await big.refresh(), true);
			assert.deepEqual([big.size, big.generation], [4 << 20, 2]);
			content = content.slice(0, 4 << 20);
			assert.equal(sha(await big.read()), sha(content));
			await sh("truncate -s 6M /dev/shm/big");
			assert.equal(await big.isStale(), true, "growth too");
			assert.equal(await big.refresh(), true);
			assert.deepEqual([big.size, big.generation], [6 << 20, 3]);
			const grown = new Uint8Array(6 << 20);
			grown.set(content);
			assert.equal(sha(await big.read()), sha(grown), "the old bytes, then zeros");
			assert.equal(await big.refresh({ force: true }), true, "force takes the pages again");
			assert.equal(big.generation, 4);
			assert.equal(await guestSha("/dev/shm/big"), sha(grown));

			// 7. Refused names and files.
			await sh("mkdir /dev/shm/dir; ln -s big /dev/shm/link; mkfifo /dev/shm/fifo; touch /dev/shm/pv; mount --bind /proc/version /dev/shm/pv; echo x > /tmp/notshm");
			await rejects(shm.open("../x"), "EINVAL", "a name escaping /dev/shm");
			await rejects(shm.open("../../tmp/notshm"), "EINVAL", "a path");
			await rejects(shm.open("dir/x"), "EINVAL", "a path into a directory");
			await rejects(shm.open(".."), "EINVAL", "..");
			await rejects(shm.open(""), "EINVAL", "an empty name");
			await rejects(shm.open("dir"), "EISDIR", "a directory");
			await rejects(shm.open("link"), "EINVAL", "a symlink is not followed");
			await rejects(shm.open("fifo"), "EINVAL", "a FIFO");
			await rejects(shm.open("pv"), "EOPNOTSUPP", "a regular file that is not shmem (a bind mount of /proc/version)");
			await rejects(shm.open("missing"), "ENOENT", "a missing file");
			await rejects(shm.open("x".repeat(256)), "ENAMETOOLONG", "a name too long");
			await rejects(shm.openId(987654), "ENOENT", "an unknown id");

			// 8. Release and open again.
			const big2 = await shm.open("big");
			assert.notEqual(big2.id, big.id, "each open is its own export");
			await big.close();
			assert.equal(await big.closed, "closed");
			await rejects(big.read(0, 1), "EBADF", "a closed handle");
			assert.equal(sha(await big2.read()), sha(grown), "the other export is untouched");
			await big2.close();
			const again = await shm.open("big");
			assert.equal(sha(await again.read()), sha(grown), "opened again");
			const st = shm.stats;
			assert.ok(st.open === 2 && st.reads > 10 && st.writes >= 3, JSON.stringify(st)); // again and created
			assert.deepEqual(vm.stats().shm, st);
			held.push(again, created);
		});

		test("poweroff: exit code 0; the vsock and shm handles end with the kernel", async () => {
			const { vm } = k;
			vm.write("poweroff\n");
			assert.equal((await vm.exited).code, 0);
			if (kernelHasVsock) await assert.rejects(vm.vsock!.connect(5001), (e: Error & { code?: string }) => e.code === "ECONNABORTED");
			for (const f of held) assert.equal(await f.closed, "exit");
			if (kernelHasShm) await assert.rejects(vm.shm!.open("big"), (e: Error & { code?: string }) => e.name === "ShmError" && e.code === "ECONNABORTED", "after the exit");
		});
	});

	// shm's read paths in worker mode (shm.ts, worker-shared.ts): in place on this thread where the
	// worker shares the kernel's memory (an SMP kernel, with the shared transport), else reads through
	// the shared transport's ring (the UP kernel), else messages (shared: false).
	const SHM_PATHS = [
		{ name: "SMP: in place", opts: { worker: true, cpus: 2 }, via: "in place", smp: true },
		{ name: "the shared transport's ring", opts: { worker: true, cpus: 1 }, via: "ring", smp: false },
		{ name: "messages", opts: { worker: true, cpus: 1, shared: false }, via: "messages", smp: false },
		{ name: "SMP, messages", opts: { worker: true, cpus: 2, shared: false }, via: "messages", smp: true },
	] as const;
	for (const { name, opts, via, smp } of SHM_PATHS) test(`shm in worker mode (${name}): read, readSync, views and write, in order; reads while the guest is busy; a refresh; a release while views are held; across a snapshot and restore`,
		{ skip: (!kernelHasShm && "the kernel under test has no kwshm") || (smp && !hasSmpPatch && "the kernel under test carries no SMP kernel") }, async (t) => {
		const logs: string[] = [];
		const base = { ...opts, shm: true, vsock: false, log: (m: string) => logs.push(m) };
		const vm = await boot(t, base);
		const a = screen(vm);
		const { s, waitFor } = a;
		await waitFor(PROMPT);
		const sh = shell(vm, a);
		const shm = vm.shm!;
		const inPlace = via === "in place";
		const code = (c: string) => (e: Error & { code?: string }) => e.name === "ShmError" && e.code === c;
		/** Start kwshm.c on a memfd of `size` bytes (pattern `seed`); its export's id. */
		const memfd = async (size: number, seed: number) => {
			const from = s.text.length;
			vm.write(`kwbox shm memfd ${size} ${seed}\n`);
			await waitFor(/kwshm: id=(\d+) size=/, from);
			return Number(s.text.slice(from).match(/kwshm: id=(\d+) size=/)![1]);
		};
		/** Type a line to kwshm.c and wait for `re`. */
		const helper = async (line: string, re: RegExp) => {
			const from = s.text.length;
			vm.write(`${line}\n`);
			await waitFor(re, from);
			return s.text.slice(from);
		};
		assert.equal(shm.inPlace, inPlace, "Shm.inPlace");

		// A file the host creates: written and read in place (or not), then grown by the guest and refreshed.
		const CR = 4 * 65536;
		const c = await shm.create("paths", CR);
		assert.equal(c.inPlace, inPlace);
		const data = shmPattern(CR, 3);
		await c.write(0, data);
		assert.equal(await sh("md5sum < /dev/shm/paths | cut -c1-32"), `${createHash("md5").update(data).digest("hex")}\n`, "the guest reads the host's write");
		if (inPlace) assert.deepEqual(c.readSync(), data);
		await sh(`truncate -s ${2 * CR} /dev/shm/paths`);
		assert.equal(await c.refresh(), true);
		assert.equal(c.size, 2 * CR);
		assert.equal(c.inPlace, inPlace, "in place again after the refresh's answer");
		const grown = new Uint8Array(2 * CR);
		grown.set(data);
		assert.deepEqual(inPlace ? c.readSync() : await c.read(), grown, "the new page list");
		await c.close();
		assert.equal(c.inPlace, false, "an ended handle");
		assert.throws(() => c.readSync(0, 1), code("EBADF"));

		// A guest export by id.
		const MFD = 3000000;
		const pattern = shmPattern(MFD, 7);
		const f = await shm.openId(await memfd(MFD, 7));
		assert.equal(f.inPlace, inPlace);
		assert.equal(fnv32(await f.read()), fnv32(pattern));
		if (inPlace) {
			assert.equal(fnv32(f.readSync()), fnv32(pattern));
			const out = new Uint8Array(10000);
			assert.equal(f.readSync(4095, 10000, out), out, "into the buffer given");
			assert.deepEqual(out, pattern.subarray(4095, 14095), "an unaligned read across pages");
			const views = f.views(100, MFD - 200);
			assert.ok(views.length >= 1 && views.every((v) => v.buffer instanceof SharedArrayBuffer), "views of the shared memory");
			assert.equal(fnv32(Buffer.concat(views)), fnv32(pattern.subarray(100, MFD - 100)), "the views cover the range in order");
			assert.throws(() => f.readSync(MFD, 1), code("EINVAL"));
		} else {
			assert.throws(() => f.readSync(), code("EOPNOTSUPP"));
			assert.throws(() => f.views(), code("EOPNOTSUPP"));
		}
		// A write and a read right behind it, not awaited: the read sees the write.
		const hello = new TextEncoder().encode("hello, in order");
		const w = f.write(5000, hello), r = f.read(5000, hello.length);
		await w;
		assert.deepEqual(await r, hello);
		const written = pattern.slice();
		written.set(hello, 5000);
		const out = await helper("", /kwshm: fnv=([0-9a-f]{8})/);
		assert.equal(out.match(/kwshm: fnv=([0-9a-f]{8})/)![1], fnv32(written), "the guest sees the host's write");
		await helper("q", PROMPT);
		assert.equal(await f.closed, "released");

		// Reads while the guest keeps every CPU busy: in place or through the ring they do not wait for the kernel's yield.
		await sh(`rm -f /tmp/spin; for i in $(seq ${opts.cpus}); do (while :; do :; done) & echo $! >> /tmp/spin; done`);
		const id2 = await memfd(MFD, 7);
		const g = await shm.openId(id2);
		// With each read, this thread's own longest delay meanwhile (zero timers, one after the other): with every
		// test of the suite at once (inline kernels run on this thread) it alone can exceed a yield, and the read's
		// answer waits for it too. The ring's reads are judged by those during which this thread stayed free.
		const reads: Array<{ ms: number; lag: number }> = [];
		for (let i = 0; i < 25; i++) {
			let reading = true, lag = 0;
			const sampler = (async () => {
				while (reading) {
					const t1 = performance.now();
					await new Promise((res) => setTimeout(res, 0));
					lag = Math.max(lag, performance.now() - t1);
				}
			})();
			const t0 = performance.now();
			const b = await g.read(i * 65536, 524288);
			const ms = performance.now() - t0;
			reading = false;
			await sampler;
			reads.push({ ms, lag });
			assert.equal(fnv32(b), fnv32(pattern.subarray(i * 65536, i * 65536 + 524288)));
		}
		const mid = (xs: number[]) => xs.sort((x, y) => x - y)[xs.length >> 1]!;
		const median = mid(reads.map((r) => r.ms)), free = reads.filter((r) => r.lag < 3).map((r) => r.ms);
		const freeMedian = free.length ? mid(free) : NaN;
		t.diagnostic(`${via}: reads of 512 KiB with the guest busy: median ${median.toFixed(2)} ms, longest ${Math.max(...reads.map((r) => r.ms)).toFixed(1)} ms; ` +
			`${free.length} with this thread free (timer delays under 3 ms): median ${freeMedian.toFixed(2)} ms`);
		if (via === "in place") assert.ok(median < 2, `in place: median ${median} ms`);
		if (via === "ring" && free.length >= 3) assert.ok(freeMedian < 8, `through the ring, this thread free: median ${freeMedian} ms of ${free.length} reads (a message waits for the kernel's 20 ms yield)`);
		assert.equal(shm.stats.inPlaceReads > 0, inPlace, JSON.stringify(shm.stats));

		if (inPlace) {
			// Released by the guest while this thread holds views: the kernel's detach waits until this
			// task's microtasks run (here past the worker's 1 s limit, which it then logs), and the views
			// keep the pages meanwhile.
			const v = g.views(0, MFD);
			const from = s.text.length;
			vm.write("release\n");
			const until = performance.now() + 1300;
			while (performance.now() < until) { /* hold the views */ }
			assert.equal(fnv32(Buffer.concat(v)), fnv32(pattern), "the views, still held");
			assert.equal(await g.closed, "released");
			await waitFor(/kwshm: released/, from);
			assert.throws(() => g.readSync(0, 1), code("EBADF"));
			assert.ok(logs.some((l) => l.includes(`export ${id2} retired while the owner still had it pinned`)), `the worker waited for the pin: ${logs.join("\n")}`);
			await helper("q", PROMPT);
			// A short hold: the release waits for it, and then goes on without a word.
			const id3 = await memfd(100000, 5);
			const h = await shm.openId(id3);
			const hv = h.views();
			vm.write("release\n");
			const short = performance.now() + 200;
			while (performance.now() < short) { /* hold the views */ }
			assert.equal(fnv32(Buffer.concat(hv)), fnv32(shmPattern(100000, 5)));
			assert.equal(await h.closed, "released");
			assert.ok(!logs.some((l) => l.includes(`export ${id3} retired`)), logs.join("\n"));
		} else {
			await helper("release", /kwshm: released/);
			assert.equal(await g.closed, "released");
		}
		await helper("q", PROMPT);
		await sh("kill $(cat /tmp/spin)");

		// Across a snapshot: a guest export held by a process, opened again in the restored machine.
		const id4 = await memfd(200000, 9);
		const k = await shm.openId(id4);
		const snap = await vm.snapshot({ stop: true });
		assert.equal(await k.closed, "exit");
		assert.equal(shm.inPlace, false, "not after the exit");
		assert.throws(() => k.readSync(), code("EBADF"));
		const vm2 = await boot(t, { ...base, restore: snap });
		const b2 = screen(vm2);
		assert.equal(vm2.shm!.inPlace, inPlace, "in place in the restored machine as before");
		const k2 = await vm2.shm!.openId(id4);
		assert.equal(k2.inPlace, inPlace);
		assert.equal(fnv32(inPlace ? k2.readSync() : await k2.read()), fnv32(shmPattern(200000, 9)), "the restored export's pages");
		if (inPlace) assert.equal(fnv32(Buffer.concat(k2.views())), fnv32(shmPattern(200000, 9)));
		const from = b2.s.text.length;
		vm2.write("release\n");
		await b2.waitFor(/kwshm: released/, from);
		assert.equal(await k2.closed, "released");
	});

	// Host file systems (js/core/9p.ts, mounts.ts; guest/src/kw9p.c): 9p over vsock, mounted through kwtty.
	for (const { worker, name } of MODES) describe(`host file systems over 9p, one kernel (${name})`,
		{ concurrency: 1, skip: (!kernelHasVsock && "the kernel under test has no kwvsock") || (!kernelHas9p && "the kernel under test has no 9p") }, () => {
		let reads = 0, bigReads = 0, closes = 0;
		const blob = new Uint8Array(3 << 20);
		for (let i = 0; i < blob.length; i++) blob[i] = (i * 2654435761) >>> 24;
		const easy = { "hello.txt": "hi from the host\n", dir: { "a.bin": blob, sub: { "deep.txt": "deep\n" } }, "now.txt": () => `read ${++reads}\n`,
			// Longer at each evaluation and larger than one 9p read: "N\n" repeated 50000 + N times.
			"big.txt": () => `${++bigReads}\n`.repeat(50000 + bigReads) };
		const rw = Object.assign(new MemoryFs({ "f.txt": "one\n" }), { close: () => { closes++; } });
		const scratch = mkdtempSync(path.join(tmpdir(), "unkernel-api-9p-"));
		after(() => rmSync(scratch, { recursive: true, force: true }));
		const k = sharedKernel(() => ({
			worker, log: () => {},
			mounts: { "/mnt/easy": easy, "/mnt/rw": rw, "/mnt/rw2": rw, "/mnt/ro": { fs: { "r.txt": "read only\n" }, readOnly: true } },
		}));
		const sh = async (cmd: string) => {
			const r = await k.vm.exec("sh", ["-c", cmd]);
			return { out: r.stdout.trim(), err: r.stderr.trim(), code: r.exitCode };
		};
		const sha = (b: Uint8Array) => createHash("sha256").update(b).digest("hex");
		/** Longer than kw9p's metatimeout (1000 ms): the guest asks the host again about anything it looked up before. */
		const pastWindow = () => new Promise((res) => setTimeout(res, 1200));
		/** Run `script` on pipes until its first line, with it then waiting on stdin: `release()` lets it go on and resolves the rest of its stdout. */
		const hold = async (script: string) => {
			const p = await k.vm.spawn("sh", ["-c", script], { pty: false });
			void new Response(p.stderr).text();
			const out = p.stdout.getReader(), dec = new TextDecoder();
			let text = "";
			while (!text.includes("\n")) {
				const r = await out.read();
				if (r.done) throw new Error(`${script}: ended before its first line`);
				text += dec.decode(r.value);
			}
			const release = async () => {
				const w = p.stdin.getWriter();
				await w.write("\n");
				await w.close();
				let rest = text.slice(text.indexOf("\n") + 1);
				for (let r = await out.read(); !r.done; r = await out.read()) rest += dec.decode(r.value);
				assert.deepEqual(await p.ended, { type: "exit", code: 0 });
				return rest;
			};
			return { first: text.slice(0, text.indexOf("\n")), release };
		};

		test("createKernel({ mounts }): an object tree, one MemoryFs at two paths, a read-only one; exec() waits for them", async () => {
			// exec() waits for createKernel's mounts by itself.
			const r = await sh("cat /mnt/easy/hello.txt /mnt/easy/dir/sub/deep.txt; cat /mnt/easy/now.txt; cat /mnt/easy/now.txt; cat /mnt/rw2/f.txt; grep ' 9p ' /proc/mounts");
			assert.equal(r.code, 0, r.err);
			assert.match(r.out, /^hi from the host\ndeep\nread \d+\nread \d+\none\n/, "a computed file is evaluated again at each open");
			const [n1, n2] = [...r.out.matchAll(/read (\d+)/g)].map((m) => Number(m[1]));
			assert.ok(n2! > n1!, r.out);
			assert.match(r.out, /^kw9p:fs\d+ \/mnt\/easy 9p rw,.*metatimeout=1000,.*cache=0x3\b/m, "cache=readahead plus CACHE_META from metatimeout");
			assert.match(r.out, /^kw9p:fs\d+ \/mnt\/ro 9p ro,/m);
			assert.deepEqual([...k.vm.mounts.keys()], ["/mnt/easy", "/mnt/rw", "/mnt/rw2", "/mnt/ro"]);
			assert.ok([...k.vm.mounts.values()].every((m) => m.mounted));
			assert.ok(k.vm.mounts.get("/mnt/easy")!.stats.requests > 5);
		});

		test("a computed file whose length changes at each evaluation: each cat gets one whole result, the next cat a fresh one", async () => {
			const r = await sh("for i in 1 2 3; do cat /mnt/easy/big.txt | uniq -c; done");
			assert.equal(r.code, 0, r.err);
			const runs = r.out.split("\n").map((l) => l.trim().split(/\s+/).map(Number));
			assert.equal(runs.length, 3, `one value per cat, untorn:\n${r.out.slice(0, 500)}`);
			for (const [count, n] of runs) assert.equal(count, 50000 + n!, `the whole result for ${n}`);
			assert.ok(runs[0]![1]! < runs[1]![1]! && runs[1]![1]! < runs[2]![1]!, r.out);
		});

		test("host changes show within metatimeout's 1 s: rewrite, grow, shrink, create, delete, rename of files the guest has looked up, also of a file another process holds open", async () => {
			assert.equal((await sh("cat /mnt/rw/f.txt; [ -e /mnt/rw/later.txt ] || echo missing")).out, "one\nmissing");
			rw.writeFile("/f.txt", "two, longer\n");
			rw.writeFile("/later.txt", "later\n");
			rw.writeFile("/doomed.txt", "doomed\n");
			await pastWindow();
			// The process holds f.txt open, so its inode and pages stay cached; they are revalidated all the same.
			const held = await hold("exec 3</mnt/rw/f.txt; echo $(cat - /mnt/rw/later.txt /mnt/rw/doomed.txt <&3) $(stat -c %s /mnt/rw/f.txt); read _; cat /mnt/rw/f.txt; [ -e /mnt/rw/later.txt ] || echo gone; cat /mnt/rw/moved.txt; [ -e /mnt/rw/doomed.txt ] || echo deleted");
			assert.equal(held.first, "two, longer later doomed 12");
			rw.writeFile("/f.txt", "3\n");
			rw.move("/later.txt", "/moved.txt");
			rw.rm("/doomed.txt");
			await pastWindow();
			assert.equal(await held.release(), "3\ngone\nlater\ndeleted\n");
			rw.rm("/moved.txt");
		});

		test("within metatimeout's 1 s a repeated stat costs no round trip; the guest's own writes show at once on both sides", async () => {
			const fs = new MemoryFs({ "f.txt": "one\n" });
			const m = await k.vm.mount("/meta", fs);
			await sh("cat /meta/f.txt");
			const q = m.stats.requests;
			await sh("i=0; while [ $i -lt 50 ]; do [ -e /meta/f.txt ]; i=$((i+1)); done");
			assert.ok(m.stats.requests - q <= 2, `${m.stats.requests - q} requests for 50 stats (one revalidation if the window passed)`);
			assert.equal((await sh("echo guest > /meta/f.txt; cat /meta/f.txt; stat -c %s /meta/f.txt")).out, "guest\n6");
			assert.equal(fs.readText("/f.txt"), "guest\n");
			await m.unmount();
		});

		test("guest writes reach the host at each write(2), with no close or sync; create, rename, unlink, mkdir, symlink; hard links fail", async () => {
			const changes: string[] = [];
			const off = rw.onChange((c) => changes.push(`${c.type} ${c.path}${c.to ? ` ${c.to}` : ""}`));
			const held = await hold("exec 3>/mnt/rw/open.txt; echo still-open >&3; echo written; read _");
			assert.equal(rw.readText("/open.txt"), "still-open\n", "on the host while the guest still holds it open");
			await held.release();
			const r = await sh("echo w > /mnt/rw/w.txt && mkdir /mnt/rw/d && mv /mnt/rw/w.txt /mnt/rw/d/w.txt && ln -s d/w.txt /mnt/rw/lnk && rm /mnt/rw/open.txt; ln /mnt/rw/d/w.txt /mnt/rw/hard");
			assert.match(r.err, /hard.*Operation not permitted/);
			off();
			assert.equal(rw.readText("/d/w.txt"), "w\n");
			assert.equal(rw.readlink("/lnk"), "d/w.txt");
			assert.deepEqual(changes.filter((c) => !c.startsWith("write")), ["create /open.txt", "create /w.txt", "mkdir /d", "rename /w.txt /d/w.txt", "symlink /lnk d/w.txt", "remove /open.txt"]);
			assert.equal((await sh("cat /mnt/rw2/lnk")).out, "w", "the same MemoryFs at another path");
		});

		test("a large file both ways, by sha256", async () => {
			const r = await sh("sha256sum /mnt/easy/dir/a.bin; dd if=/dev/urandom of=/tmp/up.bin bs=64k count=48 2>/dev/null; cp /tmp/up.bin /mnt/rw/up.bin; sha256sum /tmp/up.bin");
			const [down, up] = r.out.split("\n").map((l) => l.split(" ")[0]);
			assert.equal(down, sha(blob));
			assert.equal(sha(rw.readFile("/up.bin")), up);
		});

		test("errors: ENOENT, EROFS on the read-only mount, EACCES writing a computed file", async () => {
			const r = await sh("cat /mnt/easy/nope; echo x > /mnt/ro/x; touch /mnt/ro/r.txt; rm /mnt/ro/r.txt; echo x > /mnt/easy/now.txt; cat /mnt/ro/r.txt");
			assert.match(r.err, /can't open '\/mnt\/easy\/nope': No such file or directory/);
			assert.match(r.err, /can't create \/mnt\/ro\/x: Read-only file system/);
			assert.match(r.err, /touch: \/mnt\/ro\/r.txt: Read-only file system/);
			assert.match(r.err, /rm: can't remove '\/mnt\/ro\/r.txt': Read-only file system/);
			assert.match(r.err, /now.txt: Permission denied/);
			assert.equal(r.out, "read only");
		});

		test("hard links on nodeFs: ln in the guest makes a second name for the host file (one inode)", async (t) => {
			// Not below scratch: the next test lists all of it.
			const dir = mkdtempSync(path.join(tmpdir(), "unkernel-api-hard-"));
			writeFileSync(path.join(dir, "a.txt"), "same\n");
			const m = await k.vm.mount("/hard", nodeFs(dir));
			t.after(async () => {
				if (m.mounted) await m.unmount();
				rmSync(dir, { recursive: true, force: true });
			});
			const r = await sh("ln /hard/a.txt /hard/b.txt && stat -c %h /hard/b.txt && cat /hard/b.txt");
			assert.equal(r.code, 0, r.err);
			assert.deepEqual(r.out.split("\n").slice(0, 2), ["2", "same"], "the guest sees one file with two names");
			assert.equal(lstatSync(path.join(dir, "b.txt")).ino, lstatSync(path.join(dir, "a.txt")).ino, "one inode on the host");
		});

		test("vm.mount() and unmount() at runtime: nodeFs (symlinks stay links, ls -i matches stat, names that are not UTF-8 left out), busy paths", async () => {
			mkdirSync(path.join(scratch, "sub"));
			writeFileSync(path.join(scratch, "sub", "h.txt"), "host file\n");
			writeFileSync(Buffer.concat([Buffer.from(path.join(scratch, "bad-")), Buffer.from([0xff])]), "not utf-8\n");
			symlinkSync("/tmp/kw-link-target", path.join(scratch, "abs-link"));
			const m = await k.vm.mount("/work", nodeFs(scratch));
			await assert.rejects(k.vm.mount("/work", { a: "b" }), (e: Error & { code?: string }) => e.name === "MountError" && e.code === "EBUSY");
			await assert.rejects(k.vm.mount("/proc", { a: "b" }), (e: Error & { code?: string }) => e.code === "EBUSY" && /already a mount point/.test(e.message), "a guest mount point");
			await assert.rejects(k.vm.mount("/etc/passwd", { a: "b" }), (e: Error & { code?: string }) => e.code === "ENOTDIR");
			const r = await sh("echo guest-target > /tmp/kw-link-target; cat /work/sub/h.txt; readlink /work/abs-link; cat /work/abs-link; ls /work; echo made > /work/sub/g.txt; mkdir /work/nd; ln -s sub/g.txt /work/gl; mv /work/sub/g.txt /work/nd/g.txt; fsync /work/nd || echo fsync of a directory failed; ls -i /work/sub | awk '{print $1}'; stat -c %i /work/sub/h.txt");
			assert.equal(r.code, 0, r.err);
			const lines = r.out.split("\n");
			assert.deepEqual(lines.slice(0, 3), ["host file", "/tmp/kw-link-target", "guest-target"], "the guest resolves a symlink in its own tree");
			assert.deepEqual(lines.slice(3, 5), ["abs-link", "sub"], "the name that is not UTF-8 is left out");
			assert.equal(lines.at(-2), lines.at(-1), "ls -i shows stat's inode number");
			assert.equal(readFileSync(path.join(scratch, "nd", "g.txt"), "utf8"), "made\n");
			assert.ok(lstatSync(path.join(scratch, "gl")).isSymbolicLink());
			// A process with its cwd there keeps it busy.
			const holder = await hold("cd /work && echo in && read _");
			await assert.rejects(m.unmount(), (e: Error & { code?: string }) => e.code === "EBUSY");
			assert.equal(m.mounted, true);
			await holder.release();
			await m.unmount();
			assert.equal(m.mounted, false);
			assert.equal(k.vm.mounts.has("/work"), false);
			assert.equal((await sh("grep -c ' /work ' /proc/mounts")).out, "0");
		});

		test("a hung handler: killed readers die at once, a waiting one gets ETIMEDOUT (after up to three requestTimeouts: the guest retries)", async () => {
			const hang: import("../js/node.ts").Fs = {
				getattr: (p) => (p === "/" ? { type: "dir" } : { type: "file", size: 10 }),
				readdir: () => [{ name: "x", type: "file" }],
				open: () => ({ read: () => new Promise<Uint8Array>(() => {}) }),
			};
			await k.vm.mount("/hang", hang, { requestTimeout: 1000 });
			const t0 = performance.now();
			const killed = await sh("cat /hang/x & p=$!; sleep 0.3; kill -9 $p; wait $p; echo killed $?");
			assert.equal(killed.out, "killed 137");
			assert.ok(performance.now() - t0 < 900, "the killed reader did not wait for the timeout");
			const r = await sh("cat /hang/x; echo cat $?");
			assert.equal(r.out, "cat 1");
			assert.match(r.err, /Operation timed out/);
			assert.ok(performance.now() - t0 < 6000);
			// One left hanging into the poweroff below.
			void k.vm.exec("cat", ["/hang/x"]).catch(() => {});
		});

		test("poweroff completes with a reader of a hung handler; the mounts end with the kernel and the backend's close() ran once", async () => {
			await new Promise((res) => setTimeout(res, 300));
			k.vm.write("poweroff\n");
			assert.equal((await k.vm.exited).code, 0);
			assert.equal(k.vm.mounts.size, 0);
			assert.equal(closes, 1, "close() once for the MemoryFs mounted twice");
			await assert.rejects(k.vm.mount("/x", { a: "b" }), (e: Error & { code?: string }) => e.code === "ECONNABORTED");
		});
	});

	test("mounts: without vsock createKernel rejects ENODEV before booting; a failed boot mount rejects the exec() that waited, later ones run",
		{ skip: (!kernelHasVsock && "the kernel under test has no kwvsock") || (!kernelHas9p && "the kernel under test has no 9p") }, async (t) => {
		await assert.rejects(createKernel({ kernel: testKernel, vsock: false, mounts: { "/m": { a: "b" } } }), (e: Error & { code?: string }) => e.name === "MountError" && e.code === "ENODEV");
		const logs: string[] = [];
		const vm = await boot(t, { log: (m) => logs.push(m), mounts: { "/etc/passwd": { a: "b" }, "/good": { "g.txt": "good" } } });
		await assert.rejects(vm.exec("true"), (e: Error & { code?: string }) => e.name === "MountError" && e.code === "ENOTDIR");
		assert.ok(logs.some((l) => /mount \/etc\/passwd/.test(l)), "logged too");
		assert.equal((await vm.exec("cat", ["/good/g.txt"])).stdout, "good");
	});

	for (const { worker, name } of MODES) test(`mounts: ones inside another are reachable, in any order (${name})`,
		{ skip: (!kernelHasVsock && "the kernel under test has no kwvsock") || (!kernelHas9p && "the kernel under test has no 9p") }, async (t) => {
		const vm = await boot(t, { worker, log: () => {}, mounts: { "/a/b/c": { "c.txt": "c" }, "/a": { "a.txt": "a" }, "/a/b": { "b.txt": "b" } } });
		const r = await vm.exec("cat", ["/a/a.txt", "/a/b/b.txt", "/a/b/c/c.txt"]);
		assert.deepEqual([r.stdout, r.stderr], ["abc", ""]);
		assert.equal(vm.mounts.size, 3);
	});

	/** Collects a terminal session's output and lets a test wait for a pattern in it. */
	const termScreen = (sess: import("../js/node.ts").Pty) => {
		const dec = new TextDecoder();
		const st = { text: "" };
		const done = (async () => {
			for await (const chunk of sess.output) st.text += dec.decode(chunk, { stream: true });
		})();
		done.catch(() => {});
		const waitFor = async (re: RegExp, from = 0, ms = 60000) => {
			const end = Date.now() + ms;
			while (!re.test(st.text.slice(from))) {
				if (Date.now() > end) throw new Error(`timeout waiting for ${re} in the terminal; tail:\n${st.text.slice(-1500)}`);
				await new Promise((r) => setTimeout(r, 50));
			}
		};
		return { st, waitFor, done };
	};

	// kwtty (guest/src/kwtty.c, js/core/tty.ts): terminal sessions over vsock, each with its own pty.
	for (const { worker, name } of MODES) describe(`terminal sessions over vsock (kwtty), one kernel (${name})`,
		{ concurrency: 1, skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, () => {
		const k = sharedKernel(() => ({ worker, log: () => {} })); // vsock is on by default
		/** Run `cmd` on the hvc0 console and return what it printed after it, up to `done`. */
		const consoleRun = async (cmd: string, done: RegExp) => {
			const at = k.s.text.length;
			k.vm.write(`${cmd}\n`);
			await k.waitFor(done, at);
			return k.s.text.slice(at);
		};
		/** Poll the console until `echo "probe=<expr>"` prints `want` (up to about 10 s). */
		const consoleUntil = async (expr: string, want: RegExp) => {
			let out = "";
			for (let i = 0; i < 50; i++) {
				out = await consoleRun(`echo "probe=${expr}"`, /probe=[^\r\n$]*\r?\n/);
				if (want.test(out)) return out;
				await new Promise((r) => setTimeout(r, 200));
			}
			return out;
		};

		test("two sessions at once, each with its own pty and size; exit 0", async () => {
			await k.waitFor(PROMPT);
			const [a, b] = await Promise.all([k.vm.spawn(undefined, [], { rows: 30, cols: 100 }), k.vm.spawn(undefined, [], { rows: 40, cols: 120, term: "vt100" })]);
			assert.notEqual(a.pts, b.pts);
			assert.ok(a.pid > 1 && b.pid > 1 && a.pid !== b.pid);
			const sa = termScreen(a), sb = termScreen(b);
			await Promise.all([a.write("tty; stty size; echo $TERM; echo done-$((40+2))\n"), b.write("tty; stty size; echo $TERM; echo done-$((40+2))\n")]);
			await Promise.all([sa.waitFor(/done-42/), sb.waitFor(/done-42/)]);
			for (const [sess, sc, size, term] of [[a, sa, "30 100", "xterm-256color"], [b, sb, "40 120", "vt100"]] as const) {
				assert.match(sc.st.text, new RegExp(`^/dev/pts/${sess.pts}\\r?$`, "m"), sc.st.text);
				assert.match(sc.st.text, new RegExp(`^${size}\\r?$`, "m"), sc.st.text);
				assert.match(sc.st.text, new RegExp(`^${term}\\r?$`, "m"), sc.st.text);
			}
			await Promise.all([a.write("exit\n"), b.write("exit\n")]);
			assert.deepEqual(await a.ended, { type: "exit", code: 0 });
			assert.deepEqual(await b.ended, { type: "exit", code: 0 });
			await Promise.all([sa.done, sb.done]);
		});

		test("spawn(file, args, { cwd }): a program from PATH, its arguments, directory and exit code; exec and chdir failures", async () => {
			const s = await k.vm.spawn("sh", ["-c", 'pwd; tty; echo "[$0][$1]"; exit 5', "a b", ""], { cwd: "/tmp", cols: 100, rows: 30 });
			const sc = termScreen(s);
			assert.deepEqual(await s.ended, { type: "exit", code: 5 });
			await sc.done;
			assert.equal(s.exitCode, 5);
			assert.match(sc.st.text, /^\/tmp\r?$/m, sc.st.text);
			assert.match(sc.st.text, new RegExp(`^/dev/pts/${s.pts}\\r?$`, "m"), sc.st.text);
			assert.match(sc.st.text, /^\[a b\]\[\]\r?$/m, sc.st.text);
			const isRemote = (re: RegExp) => (e: Error & { code?: string }) => e.name === "PtyError" && e.code === "EREMOTE" && re.test(e.message);
			await assert.rejects(k.vm.spawn("/no/such/program"), isRemote(/exec \/no\/such\/program: No such file/));
			await assert.rejects(k.vm.spawn(undefined, [], { cwd: "/no/such/dir" }), isRemote(/chdir \/no\/such\/dir: No such file/));
		});

		test("exec() and spawn() of a program that cannot start: EREMOTE with stage and guestCode", async () => {
			const f = "/tmp/kwtty-noexec";
			assert.equal((await k.vm.exec("sh", ["-c", `echo x > ${f}; chmod 644 ${f}`])).exitCode, 0);
			const cases = [
				["/no/such/program", {}, "exec", "ENOENT", /^kwtty: exec \/no\/such\/program: No such file or directory$/],
				[f, {}, "exec", "EACCES", /^kwtty: exec \/tmp\/kwtty-noexec: Permission denied$/],
				["true", { cwd: "/no/such/dir" }, "chdir", "ENOENT", /^kwtty: chdir \/no\/such\/dir: No such file or directory$/],
				["true", { cwd: f }, "chdir", "ENOTDIR", /^kwtty: chdir \/tmp\/kwtty-noexec: Not a directory$/],
				["true", { user: "kwtty-nobody" }, "user", undefined, /^kwtty: no user kwtty-nobody$/],
			] as const;
			for (const [file, opts, stage, guestCode, message] of cases) {
				const want = (e: Error & { code?: string; stage?: string; guestCode?: string }) =>
					e.name === "PtyError" && e.code === "EREMOTE" && message.test(e.message) && e.stage === stage && e.guestCode === guestCode;
				await assert.rejects(k.vm.exec(file, [], opts), want, `exec ${file} ${JSON.stringify(opts)}`);
				await assert.rejects(k.vm.spawn(file, [], opts), want, `spawn ${file} ${JSON.stringify(opts)}`);
				await assert.rejects(k.vm.spawn(file, [], { ...opts, pty: false }), want, `spawn (pipes) ${file} ${JSON.stringify(opts)}`);
			}
		});

		test("kill(): TERM to the program, ended reports the signal", async () => {
			const s = await k.vm.spawn("sleep", ["100"]);
			const sc = termScreen(s);
			s.kill("SIGTERM");
			assert.deepEqual(await s.ended, { type: "signal", signal: 15, coreDumped: false });
			assert.equal(s.exitCode, null);
			await sc.done;
		});

		test("resize(), then stty size; exit 3", async () => {
			const s = await k.vm.spawn(undefined, [], { rows: 24, cols: 80 });
			const sc = termScreen(s);
			s.resize(132, 50);
			assert.deepEqual([s.cols, s.rows], [132, 50]);
			await s.write("stty size; echo r-$((1+1))\n");
			await sc.waitFor(/r-2/);
			assert.match(sc.st.text, /^50 132\r?$/m, sc.st.text);
			await s.write("exit 3\n");
			assert.deepEqual(await s.ended, { type: "exit", code: 3 });
		});

		test("seq 1 200000; exit: all of it arrives through a slow reader before ended settles", async () => {
			const N = 200000;
			const s = await k.vm.spawn(undefined, [], { rows: 24, cols: 80 });
			const dec = new TextDecoder();
			let text = "", chunks = 0, atEnd = -1, sinceNap = 0;
			// ended settles only when the reader asks past the last output, so by then it has all of it.
			void s.ended.then(() => { atEnd = text.length; }, () => {});
			await s.write(`seq 1 ${N}; exit\n`);
			// Slow: nothing read at first, so the guest fills the vsock window and blocks, then naps as it reads.
			await new Promise((r) => setTimeout(r, 1500));
			for await (const chunk of s.output) {
				assert.equal(atEnd, -1, "ended settled while output was still being read");
				text += dec.decode(chunk, { stream: true });
				chunks++;
				if ((sinceNap += chunk.length) >= 128 * 1024) {
					sinceNap = 0;
					await new Promise((r) => setTimeout(r, 20));
				}
			}
			assert.ok(chunks > 10, `${chunks} chunks`);
			assert.equal(atEnd, text.length, "ended settled after the last output was read");
			assert.deepEqual(await s.ended, { type: "exit", code: 0 });
			const nums = text.split(/\r?\n/).filter((l) => /^\d+$/.test(l)).map(Number);
			assert.equal(nums.length, N, `${nums.length} lines; tail: ${text.slice(-200)}`);
			assert.ok(nums.every((x, i) => x === i + 1), "every line, in order");
		});

		test("sleep 100 & exit: the session ends promptly although a background job holds the pty", async () => {
			const s = await k.vm.spawn(undefined, [], { rows: 24, cols: 80 });
			const sc = termScreen(s);
			const t0 = Date.now();
			await s.write("sleep 100 & exit\n");
			assert.deepEqual(await s.ended, { type: "exit", code: 0 });
			assert.ok(Date.now() - t0 < 5000, `${Date.now() - t0} ms`);
			await sc.done;
		});

		test("yes & exit: the session ends although a background job keeps printing, and the job is hung up", async () => {
			const s = await k.vm.spawn(undefined, [], { rows: 24, cols: 80 });
			const sc = termScreen(s);
			await s.write("yes kwtty-bg-test & exit\n");
			assert.deepEqual(await s.ended, { type: "exit", code: 0 });
			await sc.done;
			const out = await consoleUntil("$(ps | grep -c '[y]es kwtty-bg-test')", /probe=0\r?\n/);
			assert.match(out, /probe=0\r?\n/, `no leftover yes:\n${out}`);
		});

		test("close() during output: ended closed, the shell and its program are gone", async () => {
			const s = await k.vm.spawn(undefined, [], { rows: 24, cols: 80 });
			const sc = termScreen(s);
			await s.write("yes kwtty-close-test\n");
			await sc.waitFor(/(kwtty-close-test\r?\n){20}/);
			assert.match(await consoleUntil("$(ps | grep -c '[y]es kwtty-close-test')", /probe=1\r?\n/), /probe=1\r?\n/, "yes runs");
			await s.close();
			assert.deepEqual(await s.ended, { type: "closed" });
			await sc.done;
			const out = await consoleUntil(`$(ps | grep -c '[y]es kwtty-close-test')$([ -d /proc/${s.pid} ] && echo -shell-alive)`, /probe=0\r?\n/);
			assert.match(out, /probe=0\r?\n/, `no leftover yes or shell (pid ${s.pid}):\n${out}`);
		});

		// The trap is in a foreground job: the kernel signals the session leader (the login shell, which
		// then dies) and, as it exits, the foreground process group. A HUP trap in busybox ash's own
		// interactive login shell does not run once its tty is hung up (2026-11-14), so it is not used.
		test("close() hangs up: a foreground shell's HUP trap runs", async () => {
			await consoleRun("rm -f /tmp/kwtty-hup; echo rm-$((3+4))", /rm-7/);
			const s = await k.vm.spawn(undefined, [], { rows: 24, cols: 80 });
			const sc = termScreen(s);
			await s.write(`sh -c 'trap "echo hup > /tmp/kwtty-hup; exit" HUP; echo armed-$((2+3)); while :; do sleep 0.1; done'\n`);
			await sc.waitFor(/armed-5/);
			await s.close();
			assert.deepEqual(await s.ended, { type: "closed" });
			const out = await consoleUntil("$(cat /tmp/kwtty-hup 2>/dev/null)", /probe=hup\r?\n/);
			assert.match(out, /probe=hup\r?\n/, out);
		});

		// Pipes: spawn(file, args, { pty: false }) and exec().
		test("exec(): stdout and stderr apart, without a pty (no \\r, no TERM, not a tty); the exit code", async () => {
			const r = await k.vm.exec("sh", ["-c", 'echo out; echo err >&2; echo "TERM=${TERM-unset}"; [ -t 0 ] || [ -t 1 ] && echo tty || echo notty; exit 4']);
			assert.deepEqual(r, { stdout: "out\nTERM=unset\nnotty\n", stderr: "err\n", exitCode: 4, signal: null });
			const cwd = await k.vm.exec("pwd", [], { cwd: "/tmp", env: { X: "1" } });
			assert.equal(cwd.stdout, "/tmp\n");
			await assert.rejects(k.vm.exec("/no/such/program"), (e: Error & { code?: string }) => e.code === "EREMOTE" && /exec \/no\/such\/program/.test(e.message));
		});

		test("exec(): binary output byte for byte, input through stdin then EOF, 300 KB each way", async () => {
			const bin = await k.vm.exec("printf", ["\\000\\377\\r\\n\\200"], { encoding: "buffer" });
			assert.deepEqual([...bin.stdout], [0, 255, 13, 10, 128]);
			const input = new Uint8Array(300 * 1024);
			for (let i = 0; i < input.length; i++) input[i] = (i * 31 + (i >> 8)) & 0xff;
			const echo = await k.vm.exec("cat", [], { input, encoding: "buffer" });
			assert.equal(echo.exitCode, 0);
			assert.equal(echo.stdout.length, input.length);
			assert.ok(Buffer.from(echo.stdout).equals(Buffer.from(input)), "cat gives the input back unchanged");
			const wc = await k.vm.exec("wc", ["-c"], { input });
			assert.equal(wc.stdout.trim(), String(input.length));
			const seq = await k.vm.exec("seq", ["1", "100000"]);
			const lines = seq.stdout.split("\n");
			assert.equal(lines.length, 100001);
			assert.equal(lines[99999], "100000");
		});

		test("spawn(file, args, { pty: false }): stdin as a stream, EOF ends cat; kill() sends SIGTERM", async () => {
			const p = await k.vm.spawn("cat", [], { pty: false });
			const out = new Response(p.stdout).text();
			const err = new Response(p.stderr).text();
			const w = p.stdin.getWriter();
			await w.write("one\n");
			await w.write(new TextEncoder().encode("two\n"));
			await w.close();
			assert.deepEqual(await p.ended, { type: "exit", code: 0 });
			assert.equal(await out, "one\ntwo\n");
			assert.equal(await err, "");

			const sl = await k.vm.spawn("sleep", ["100"], { pty: false });
			const done = Promise.all([new Response(sl.stdout).arrayBuffer(), new Response(sl.stderr).arrayBuffer()]);
			sl.kill();
			assert.deepEqual(await sl.ended, { type: "signal", signal: 15, coreDumped: false });
			await done;
		});

		test("pipes cannot be detachable: spawn({ pty: false, detachable }) and exec({ detachable }) reject with a RangeError", async () => {
			// Not in PipeOptions or ExecOptions: what plain JavaScript may pass.
			const detachable = { detachable: true } as {};
			const isPtyOnly = (e: Error) => e instanceof RangeError && /only a session on a pty can be detachable/.test(e.message);
			await assert.rejects(k.vm.spawn("true", [], { pty: false, ...detachable }), isPtyOnly);
			await assert.rejects(k.vm.exec("true", [], detachable), isPtyOnly);
		});

		test("pipes: close() hangs up the program's process group (SIGHUP), its children included", async () => {
			const p = await k.vm.spawn("sh", ["-c", "sleep 1000 & echo $!; wait"], { pty: false });
			const reader = p.stdout.getReader();
			let text = "";
			while (!text.includes("\n")) text += new TextDecoder().decode((await reader.read()).value);
			const child = Number(text.trim());
			assert.ok(child > 1, text);
			await p.close();
			assert.deepEqual(await p.ended, { type: "closed" });
			let alive = "";
			for (let i = 0; i < 50; i++) {
				alive = (await k.vm.exec("sh", ["-c", `for p in ${p.pid} ${child}; do [ -d /proc/$p ] && echo $p; done; true`])).stdout;
				if (!alive) break;
				await new Promise((r) => setTimeout(r, 100));
			}
			assert.equal(alive, "", "the shell and its sleep are gone");
		});

		// CONNECT: vm.connect() to a TCP server on the guest's loopback, and vm.fetch() over it.
		/** A busybox nc server on the guest's 127.0.0.1:`port` running `prog` per connection; connect() once it listens. */
		const guestServer = async (port: number, prog: string[]) => {
			const srv = await k.vm.spawn("nc", ["-lk", "-s", "127.0.0.1", "-p", String(port), "-e", ...prog], { pty: false });
			void new Response(srv.stdout).arrayBuffer().catch(() => {});
			void new Response(srv.stderr).arrayBuffer().catch(() => {});
			const connect = async () => {
				for (let i = 0; ; i++) {
					try {
						return await k.vm.connect(port);
					} catch (e) {
						if ((e as { code?: string }).code !== "ECONNREFUSED" || i > 100) throw e;
						await new Promise((r) => setTimeout(r, 100));
					}
				}
			};
			return { srv, connect };
		};
		const relays = async () => (await k.vm.exec("sh", ["-c", "ps -o args | grep -c '[k]wbox tty serve'"])).stdout.trim();

		test("connect(): an echo server, half-close, 1 MiB each way under credit; a refused port is ECONNREFUSED; close() of an idle connection ends the guest's relay", async () => {
			const { srv, connect } = await guestServer(7000, ["cat"]);
			const before = await relays();
			const enc = new TextEncoder();
			// Half-close: cat reads EOF, exits, and the server's close ends readable.
			const s = await connect();
			assert.equal(s.port, 7000);
			const w = s.writable.getWriter();
			await w.write(enc.encode("hello, "));
			await w.write(enc.encode("guest\n"));
			await w.close();
			assert.equal(await new Response(s.readable).text(), "hello, guest\n");
			assert.equal(await s.closed, "closed");

			// 1 MiB each way at once: more than the vsock window (256 KiB) and the relay's buffers.
			const N = 1 << 20;
			const data = new Uint8Array(N);
			for (let i = 0; i < N; i++) data[i] = (i * 31 + (i >> 8)) & 0xff;
			const b = await connect();
			const sent = (async () => {
				const bw = b.writable.getWriter();
				for (let i = 0; i < N; i += 50000) await bw.write(data.subarray(i, i + 50000));
				await bw.close();
			})();
			const back = new Uint8Array(await new Response(b.readable).arrayBuffer());
			await sent;
			assert.equal(back.length, N);
			assert.ok(Buffer.from(back).equals(Buffer.from(data)), "the echo is byte for byte");
			assert.equal(await b.closed, "closed");

			await assert.rejects(k.vm.connect(7999), (e: Error & { code?: string }) =>
				e.name === "PtyError" && e.code === "ECONNREFUSED" && /127\.0\.0\.1:7999/.test(e.message));
			await assert.rejects(k.vm.connect(0), RangeError);

			// The host half-closes, the server never answers, then the host closes: the relay sees it (a probe each second) and exits.
			const idle = await guestServer(7001, ["sleep", "100"]);
			const c = await idle.connect();
			const cw = c.writable.getWriter();
			await cw.write(enc.encode("x"));
			await cw.close();
			await c.close();
			let now = "";
			for (let i = 0; i < 50; i++) {
				now = await relays();
				if (now === before) break;
				await new Promise((r) => setTimeout(r, 100));
			}
			// The idle server's own session (kwtty with PIPES) is one more.
			assert.equal(Number(now), Number(before) + 1, `kwtty processes: ${before} before, ${now} after`);
			await idle.srv.close();
			await srv.close();
		});

		test("fetch(): GET from a shell HTTP server in the guest: status, headers and body", async () => {
			const script = [
				"#!/bin/sh",
				"cr=$(printf '\\r')",
				"read -r line",
				'while IFS= read -r h; do [ "$h" = "$cr" ] || [ -z "$h" ] && break; done',
				'body="hello from the guest: ${line%$cr}"',
				`printf 'HTTP/1.1 201 Created\\r\\nContent-Type: text/plain\\r\\nX-Guest: yes\\r\\nContent-Length: %d\\r\\n\\r\\n%s' "\${#body}" "$body"`,
				"",
			].join("\n");
			await k.vm.exec("sh", ["-c", "cat > /tmp/kw-http.sh && chmod +x /tmp/kw-http.sh"], { input: script });
			const { srv, connect } = await guestServer(8000, ["/tmp/kw-http.sh"]);
			await (await connect()).close(); // listening now
			const res = await k.vm.fetch("http://guest.example:8000/some/path?q=1");
			assert.equal(res.status, 201);
			assert.equal(res.headers.get("x-guest"), "yes");
			assert.equal(res.headers.get("content-type"), "text/plain");
			assert.equal(await res.text(), "hello from the guest: GET /some/path?q=1 HTTP/1.1");
			await srv.close();
		});
	});

	// Guest file transfers (js/core/guest-files.ts): readGuestFile() and writeGuestFile() across all three transports.
	for (const { worker, shared, name } of TRANSPORTS) describe(`guest file transfers (readGuestFile / writeGuestFile), one kernel (${name})`,
		{ concurrency: 1, skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, () => {
		const k = sharedKernel(() => ({ worker, shared, log: () => {} }));
		const sh = async (script: string) => {
			const r = await k.vm.exec("sh", ["-c", script]);
			assert.equal(r.exitCode, 0, r.stderr);
			return r.stdout;
		};
		const sha256 = (b: Uint8Array) => createHash("sha256").update(b).digest("hex");

		before(async () => {
			await sh("mkdir /tmp/gf-dir && ln -s /tmp/gf-dir /tmp/gf-link && mkfifo /tmp/gf-dir/pipe && ln -s /tmp/gf-dir/nope /tmp/gf-dir/dangling");
		});

		test("empty and binary payloads, unusual filenames, symlink reads and permission-preserving replacement", async () => {
			// Empty file round trip.
			const emptyPath = "/tmp/gf-dir/empty.bin";
			await writeGuestFile(k.vm, emptyPath, new Uint8Array(0));
			const emptyOut = await readGuestFile(k.vm, emptyPath);
			assert.equal(emptyOut.byteLength, 0);
			assert.equal((await sh(`stat -c '%s %a' -- '${emptyPath}'`)).trim(), "0 644");

			// Multi-chunk binary payload with NUL, invalid UTF-8 and control bytes, under an unusual name through a directory symlink.
			const payload = new Uint8Array(128 * 1024 + 17);
			payload.set([0x00, 0x01, 0x0d, 0x0a, 0x7f, 0x80, 0xc0, 0xaf, 0xfe, 0xff], 0);
			for (let i = 10; i < payload.length; i++) payload[i] = (i * 37 + (i >> 7)) & 0xff;
			const weird = "/tmp/gf-link/-a café's.bin";
			await writeGuestFile(k.vm, weird, payload);

			const got = await readGuestFile(k.vm, weird);
			assert.equal(got.byteLength, payload.byteLength);
			assert.ok(Buffer.from(got).equals(Buffer.from(payload)), "binary payload matches byte for byte");
			const guestHash = (await k.vm.exec("sh", ["-c", 'sha256sum < "$1" | cut -d" " -f1', "sh", weird])).stdout.trim();
			assert.equal(guestHash, sha256(payload), "guest sha256 matches host sha256");
			assert.equal((await sh("find /tmp/gf-dir -name '.unkernel-write.*'")).trim(), "");

			// Symlink to regular file: readable, not writable.
			const link = "/tmp/gf-dir/file-link";
			assert.equal((await k.vm.exec("ln", ["-s", "--", weird, link])).exitCode, 0);
			const viaLink = await readGuestFile(k.vm, link);
			assert.ok(Buffer.from(viaLink).equals(Buffer.from(payload)), "readGuestFile follows symlink to regular file");

			// Keep the executable and access bits on replacement, leaving special bits on the old inode.
			const chmod = await k.vm.exec("chmod", ["--", "4751", weird]);
			assert.equal(chmod.exitCode, 0, chmod.stderr);
			const replacement = Uint8Array.of(0xff, 0x00, 0xfe, 0x42, 0x80);
			await writeGuestFile(k.vm, weird, replacement);
			const replaced = await readGuestFile(k.vm, weird);
			assert.ok(Buffer.from(replaced).equals(Buffer.from(replacement)), "replacement bytes match");
			const mode = await k.vm.exec("stat", ["-c", "%a", "--", weird]);
			assert.equal(mode.exitCode, 0, mode.stderr);
			assert.equal(mode.stdout.trim(), "751");
			assert.equal((await sh("find /tmp/gf-dir -name '.unkernel-write.*'")).trim(), "");
		});

		test("missing paths, non-regular files, final symlinks, small maxBuffer and pre-aborted calls", async () => {
			const target = "/tmp/gf-dir/target.bin";
			const before = Uint8Array.of(1, 2, 3);
			await writeGuestFile(k.vm, target, before);
			await sh("ln -s /tmp/gf-dir/target.bin /tmp/gf-dir/target-link");

			await assert.rejects(readGuestFile(k.vm, "/tmp/gf-dir/missing"), /readGuestFile \/tmp\/gf-dir\/missing:/);
			await assert.rejects(readGuestFile(k.vm, "/tmp/gf-dir/dangling"), /readGuestFile \/tmp\/gf-dir\/dangling:/);
			await assert.rejects(readGuestFile(k.vm, "/tmp/gf-dir"), /readGuestFile \/tmp\/gf-dir: not a regular file/);
			await assert.rejects(readGuestFile(k.vm, "/tmp/gf-dir/pipe"), /readGuestFile \/tmp\/gf-dir\/pipe: not a regular file/);

			await assert.rejects(writeGuestFile(k.vm, "/tmp/gf-dir", Uint8Array.of(1)), /writeGuestFile \/tmp\/gf-dir: destination is not a regular file/);
			await assert.rejects(writeGuestFile(k.vm, "/tmp/gf-dir/pipe", Uint8Array.of(1)), /writeGuestFile \/tmp\/gf-dir\/pipe: destination is not a regular file/);
			await assert.rejects(writeGuestFile(k.vm, "/tmp/gf-dir/target-link", Uint8Array.of(9, 9, 9)), /writeGuestFile \/tmp\/gf-dir\/target-link: destination is not a regular file/);
			await assert.rejects(writeGuestFile(k.vm, "/tmp/gf-dir/dangling", Uint8Array.of(1)), /writeGuestFile \/tmp\/gf-dir\/dangling: destination is not a regular file/);
			await assert.rejects(writeGuestFile(k.vm, "/tmp/gf-no-such-parent/file.bin", Uint8Array.of(1)), /writeGuestFile \/tmp\/gf-no-such-parent\/file\.bin: .*\/tmp\/gf-no-such-parent.*No such file or directory/);
			assert.ok(Buffer.from(await readGuestFile(k.vm, target)).equals(Buffer.from(before)), "rejected symlink write left target untouched");

			// Small maxBuffer cap rejects with PtyError ENOBUFS.
			const bigger = new Uint8Array(64).fill(0x55);
			await writeGuestFile(k.vm, "/tmp/gf-dir/capped.bin", bigger);
			await assert.rejects(
				readGuestFile(k.vm, "/tmp/gf-dir/capped.bin", { maxBuffer: 16 }),
				(e: unknown) => e instanceof sdk.PtyError && e.code === "ENOBUFS",
			);

			// Pre-aborted signal rejects with PtyError ABORTED and leaves existing target intact.
			const ac = new AbortController();
			ac.abort();
			const isAborted = (e: unknown) => e instanceof sdk.PtyError && e.code === "ABORTED";
			await assert.rejects(readGuestFile(k.vm, "/tmp/gf-dir/capped.bin", { signal: ac.signal }), isAborted);
			await assert.rejects(writeGuestFile(k.vm, "/tmp/gf-dir/capped.bin", Uint8Array.of(1, 2, 3), { signal: ac.signal }), isAborted);
			assert.ok(Buffer.from(await readGuestFile(k.vm, "/tmp/gf-dir/capped.bin")).equals(Buffer.from(bigger)));
		});

		test("failed write (ENOSPC), deterministic in-flight cancellation and concurrent writes preserve whole targets and clean up temporaries", async () => {
			// Failed guest publication (ENOSPC on a tiny tmpfs): preserves existing target and cleans up temp file.
			await sh("mkdir -p /tmp/gf-small && mount -t tmpfs -o size=64k tmpfs /tmp/gf-small");
			try {
				const keep = new TextEncoder().encode("preserve-enospc");
				await writeGuestFile(k.vm, "/tmp/gf-small/target.bin", keep);
				await assert.rejects(
					writeGuestFile(k.vm, "/tmp/gf-small/target.bin", new Uint8Array(128 * 1024).fill(0xaa)),
					/writeGuestFile \/tmp\/gf-small\/target\.bin:/,
				);
				assert.ok(Buffer.from(await readGuestFile(k.vm, "/tmp/gf-small/target.bin")).equals(Buffer.from(keep)));
				assert.equal((await sh("find /tmp/gf-small -name '.unkernel-write.*'")).trim(), "");
			} finally {
				await k.vm.exec("umount", ["/tmp/gf-small"]);
			}

			// Deterministic in-flight cancellation against the real guest: pause after chunk 1 once the guest's
			// sibling temp file has bytes on disk, then abort before chunk 2 or EOF.
			await sh("rm -rf /tmp/gf-cancel && mkdir /tmp/gf-cancel");
			const keepCancel = new TextEncoder().encode("preserve-cancel");
			await writeGuestFile(k.vm, "/tmp/gf-cancel/target.bin", keepCancel);
			const ac = new AbortController();
			let stdinClosed = false, stdinAborted = false;
			const wrappedVm = {
				exec: k.vm.exec.bind(k.vm),
				spawn: async (file: string | undefined, args: readonly string[] | undefined, opts: PipeOptions) => {
					const real = await k.vm.spawn(file, args, opts);
					const realWriter = real.stdin.getWriter();
					let writes = 0;
					const stdin = new WritableStream<Uint8Array | string>({
						async write(chunk) {
							writes++;
							await realWriter.write(chunk);
							if (writes === 1) {
								const deadline = Date.now() + 10000;
								for (;;) {
									const st = await k.vm.exec("sh", ["-c", "stat -c %s /tmp/gf-cancel/.unkernel-write.* 2>/dev/null || :"]);
									if (Number(st.stdout.trim()) > 0) break;
									assert.ok(Date.now() < deadline, "guest did not receive partial write before cancel");
									await new Promise((r) => setTimeout(r, 25));
								}
								ac.abort();
							}
						},
						close: () => {
							stdinClosed = true;
							return realWriter.close();
						},
						abort: (reason) => {
							stdinAborted = true;
							return realWriter.abort(reason);
						},
					});
					const proc: Subprocess = {
						pid: real.pid,
						get exitCode() { return real.exitCode; },
						version: real.version,
						features: real.features,
						stdin,
						stdout: real.stdout,
						stderr: real.stderr,
						ended: real.ended,
						kill: (sig?: string) => real.kill(sig),
						close: () => real.close(),
						[Symbol.asyncDispose]: () => real[Symbol.asyncDispose](),
					};
					return proc;
				},
			} as unknown as KernelHandle;
			await assert.rejects(
				writeGuestFile(wrappedVm, "/tmp/gf-cancel/target.bin", new Uint8Array(128 * 1024).fill(0xbb), { signal: ac.signal }),
				(e: unknown) => e instanceof sdk.PtyError && e.code === "ABORTED",
			);
			assert.equal(stdinClosed, false, "stdin was not closed on cancel");
			assert.equal(stdinAborted, false, "stdin was not aborted on cancel");
			assert.ok(Buffer.from(await readGuestFile(k.vm, "/tmp/gf-cancel/target.bin")).equals(Buffer.from(keepCancel)), "existing target preserved after cancel");
			assert.equal((await sh("find /tmp/gf-cancel -name '.unkernel-write.*'")).trim(), "", "sibling temporary file removed on cancel");

			// Concurrent writes to the same destination: final file matches one complete payload with no leftover temp files.
			const a = new Uint8Array(96 * 1024).fill(0x41);
			const b = new Uint8Array(96 * 1024).fill(0x42);
			await Promise.all([
				writeGuestFile(k.vm, "/tmp/gf-dir/race.bin", a),
				writeGuestFile(k.vm, "/tmp/gf-dir/race.bin", b),
			]);
			const finalBytes = await readGuestFile(k.vm, "/tmp/gf-dir/race.bin");
			assert.ok(
				Buffer.from(finalBytes).equals(Buffer.from(a)) || Buffer.from(finalBytes).equals(Buffer.from(b)),
				"concurrent write left one whole payload",
			);
			assert.equal((await sh("find /tmp/gf-dir -name '.unkernel-write.*'")).trim(), "");
		});
	});

	// Host commands (js/core/commands.ts; guest/src/kwcmd.c): guest processes that run functions of the host.
	for (const { worker, name } of MODES) describe(`host commands (kwcmd), one kernel (${name})`,
		{ concurrency: 1, skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, () => {
		const seen: Array<Record<string, unknown> | string> = [];
		const k = sharedKernel(() => ({
			worker, log: () => {},
			commands: {
				hello: (c) => {
					seen.push({ args: c.args, cwd: c.cwd, uid: c.uid, tty: c.isTTY, foo: c.env.FOO, pid: c.pid });
					return `hello ${c.args.join(",")}\n`;
				},
				upper: async (c) => {
					const dec = new TextDecoder();
					await c.stdin.pipeThrough(new TransformStream<Uint8Array, string>({ transform: (b, tc) => tc.enqueue(dec.decode(b, { stream: true }).toUpperCase()) })).pipeTo(c.stdout);
					return 3;
				},
				boom: () => { throw new Error("it broke"); },
				noawait: (c) => {
					const out = c.stdout.getWriter(), err = c.stderr.getWriter();
					for (let i = 0; i < 5; i++) void out.write(`line ${i}\n`);
					void err.write("err\n");
				},
				big: async (c) => {
					const w = c.stdout.getWriter();
					for (let i = 0; i < 4; i++) await w.write(new Uint8Array(1 << 20).fill(120));
				},
				first: async (c) => `first:${new TextDecoder().decode((await c.stdin.getReader().read()).value)}`,
				die: (c) => ({ signal: c.args[0] }),
				hang: (c) => new Promise<number>((r) => c.signal.addEventListener("abort", () => { seen.push("aborted"); r(0); })),
				ask: async (c) => {
					const w = c.stdout.getWriter();
					await w.write(`${c.cols}x${c.rows} ${c.isTTY.stdin} name? `);
					const { value } = await c.stdin.getReader().read();
					await w.write(`hi ${new TextDecoder().decode(value).trim()}\n`);
				},
			},
		}));
		const sh = (script: string) => k.vm.exec("sh", ["-c", script]);

		test("exec() waits for createKernel's commands: arguments, environment, cwd, stdout and the exit status; a link per command, first on PATH", async () => {
			const r = await sh("cd /tmp && FOO=bar hello a 'b c'; echo rc=$?; command -v hello; readlink /run/kw/bin/hello; ls /run/kw/bin | tr '\\n' ' '");
			assert.equal(r.stdout, "hello a,b c\nrc=0\n/run/kw/bin/hello\n/usr/bin/kwbox\nask big boom die first hang hello noawait upper ");
			const call = seen.pop() as Record<string, unknown>;
			assert.ok((call.pid as number) > 1);
			assert.deepEqual({ ...call, pid: 0 }, { args: ["a", "b c"], cwd: "/tmp", uid: 0, tty: { stdin: false, stdout: false, stderr: false }, foo: "bar", pid: 0 });
			assert.deepEqual([...k.vm.commands.keys()], ["hello", "upper", "boom", "noawait", "big", "first", "die", "hang", "ask"]);
		});

		test("stdin to the handler and back, a returned status, a throw (stderr, exit 1), writes not awaited, 4 MiB through a pipe, a reader that leaves early", async () => {
			assert.deepEqual(await sh("echo abc | upper; echo rc=$?"), { stdout: "ABC\nrc=3\n", stderr: "", exitCode: 0, signal: null });
			assert.deepEqual(await sh("boom; echo rc=$?"), { stdout: "rc=1\n", stderr: "boom: it broke\n", exitCode: 0, signal: null });
			assert.deepEqual(await sh("noawait; echo rc=$?"), { stdout: "line 0\nline 1\nline 2\nline 3\nline 4\nrc=0\n", stderr: "err\n", exitCode: 0, signal: null });
			assert.equal((await sh("big | wc -c; big | head -c 5; echo; echo rc=$?")).stdout, "4194304\nxxxxx\nrc=0\n");
		});

		test("stdin is read only as the handler reads it: one read takes one line of a slow pipe and the rest stays; { signal } ends the process by that signal", async () => {
			assert.equal((await sh("{ echo one; sleep 0.3; echo two; } | { first; cat; }")).stdout, "first:one\ntwo\n");
			assert.equal((await sh("first </dev/null; echo; die TERM; echo rc=$?; die SIGUSR1; echo rc=$?; die NOPE 2>&1; echo rc=$?")).stdout,
				'first:\nrc=143\nrc=138\ndie: unknown signal "NOPE"\nrc=1\n');
			assert.deepEqual(await k.vm.exec("die", ["KILL"]), { stdout: "", stderr: "", exitCode: null, signal: 9 });
		});

		test("a normal process: ps and /proc show it by its name and arguments; killing it aborts the handler's signal", async () => {
			const r = await sh("hang x y & sleep 0.3; cat /proc/$!/comm; tr '\\0' ' ' < /proc/$!/cmdline; echo; kill $!; wait $!; echo rc=$?");
			assert.equal(r.stdout, "hang\nhang x y \nrc=143\n");
			for (let i = 0; i < 100 && !seen.includes("aborted"); i++) await new Promise((done) => setTimeout(done, 20));
			assert.ok(seen.includes("aborted"));
		});

		test("on a terminal: its size, stdin read only when the handler reads it (typeahead stays), Ctrl-C ends the process", async () => {
			const p = await k.vm.spawn(undefined, [], { cols: 90, rows: 20 });
			const sc = termScreen(p);
			await p.write("hello; echo typeahead-$((1+1))\n");
			await sc.waitFor(/typeahead-2/);
			await p.write("ask\n");
			await sc.waitFor(/90x20 true name\? /);
			await p.write("bob\n");
			await sc.waitFor(/hi bob\r?\n[^]*# /); // the next prompt: busybox ash drops what is typed before it
			const at = sc.st.text.length;
			await p.write("ask\n");
			await sc.waitFor(/name\? /, at);
			await p.write("\x03");
			await p.write("echo rc=$?\n");
			await sc.waitFor(/^rc=130\r?$/m, at);
			await p.close();
		});

		test("a name the host does not have (127), kwbox cmd run, addCommand() and removeCommand(), bad names", async () => {
			const r = await sh("ln -s /usr/bin/kwbox /tmp/nope; /tmp/nope; echo rc=$?; kwbox cmd run hello via-run");
			assert.deepEqual(r, { stdout: "rc=127\nhello via-run\n", stderr: "nope: the host does not provide this command\n", exitCode: 0, signal: null });
			await k.vm.addCommand("late", () => 7);
			assert.equal((await sh("late; echo rc=$?")).stdout, "rc=7\n");
			await k.vm.addCommand("late", () => 8); // replaced: the link is there already
			assert.equal((await sh("late; echo rc=$?")).stdout, "rc=8\n");
			await k.vm.removeCommand("late");
			assert.equal((await sh("late 2>/dev/null; echo rc=$?; ls /run/kw/bin | wc -l")).stdout, "rc=127\n9\n");
			assert.ok(!k.vm.commands.has("late"));
			for (const bad of ["", "a/b", ".x", "-x", "kwcmd", "kwbox", "a b"])
				await assert.rejects(k.vm.addCommand(bad, () => 0), (e: Error) => e instanceof sdk.CommandError && e.code === "EINVAL", bad);
		});
	});

	test("host commands: the option without vsock is refused before boot", async () => {
		await assert.rejects(createKernel({ kernel: testKernel, vsock: false, commands: { x: () => 0 } }),
			(e: Error) => e instanceof sdk.CommandError && e.code === "ENODEV");
	});

	// Every snapshot parks the guest's tasks, which ends a vsock connect() with EINTR (guest/src/kwconnect.h).
	describe("a guest tool parked while it connects to the host connects again, one kernel", { concurrency: 1, skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, () => {
		let calls = 0;
		const k = sharedKernel(() => ({ log: () => {}, commands: { hello: () => { calls++; return "hi\n"; } } }));
		/**
		 * run() with the guest parked every 20 ms. The first REQUEST to `port` is held until the guest, interrupted, sends
		 * another; then the host gets both, first the one the guest gave up.
		 */
		const parked = async <T>(port: number, run: () => Promise<T>): Promise<T> => {
			assert.ok(k.vm instanceof sdk.KernelInstance);
			const dev = k.vm.kernel.vsock, onPacket = dev.onPacket!;
			const held: Uint8Array[] = [];
			dev.onPacket = (pkt) => {
				const h = sdk.decodeVsockHeader(pkt);
				if (h.op !== 1 /* REQUEST */ || h.dstPort !== port) return onPacket(pkt);
				if (held.push(pkt) < 2) return;
				dev.onPacket = onPacket;
				for (const p of held) onPacket(p);
			};
			const parks = k.vm.exec("sh", ["-c", "rm -f /tmp/enough; while [ ! -e /tmp/enough ]; do echo 1 > /proc/kwpark; usleep 20000; done"]);
			try {
				const r = await run();
				assert.equal(held.length, 2, "interrupted, then asked again");
				return r;
			} finally {
				dev.onPacket = onPacket;
				await k.vm.exec("touch", ["/tmp/enough"]);
				await parks;
			}
		};

		test("a host command: it runs, and once", async () => {
			assert.deepEqual(await parked(1020, () => k.vm.exec("hello")), { stdout: "hi\n", stderr: "", exitCode: 0, signal: null });
			assert.equal(calls, 1);
		});

		test("mount()", async () => {
			const m = await parked(564, () => k.vm.mount("/mnt/m", new MemoryFs({ "m.txt": "memory\n" })));
			assert.equal((await k.vm.exec("cat", ["/mnt/m/m.txt"])).stdout, "memory\n");
			await m.unmount();
		});

		test("kwbox vsock connect", async (t) => {
			const got: string[] = [];
			const l = k.vm.vsock!.listen(5000, async (c) => {
				got.push(await new Response(c.readable).text().catch((e: Error) => e.message));
				await c.writable.close().catch(() => {});
			});
			t.after(() => l.close());
			const r = await parked(5000, () => k.vm.exec("sh", ["-c", "echo over | kwbox vsock connect 5000"]));
			assert.deepEqual(r, { stdout: "", stderr: "", exitCode: 0, signal: null });
			assert.equal(got.at(-1), "over\n");
		});

		test("a WASI program", async (t) => {
			const server = sdk.serveWasiPrograms(k.vm.vsock!);
			t.after(() => server.close());
			// A module with a memory and an empty _start.
			await k.vm.exec("sh", ["-c", "printf '\\0asm\\1\\0\\0\\0\\1\\4\\1\\140\\0\\0\\3\\2\\1\\0\\5\\3\\1\\0\\1\\7\\23\\2\\6memory\\2\\0\\6_start\\0\\0\\12\\4\\1\\2\\0\\13' > /tmp/e.wasm; chmod +x /tmp/e.wasm"]);
			assert.deepEqual(await parked(1021, () => k.vm.exec("/tmp/e.wasm")), { stdout: "", stderr: "", exitCode: 0, signal: null });
			assert.equal(server.stats.started, 1);
		});
	});

	// A distro root (guest/distro/alpine, the kw layer of guest/base/rootfs on top): what only a full userland has.
	describe("Alpine, one kernel", { concurrency: 1, skip: noAlpine || (!kernelHasVsock && "the kernel under test has no kwvsock") }, () => {
		const alpLog: string[] = [];
		const alp = sharedKernel(() => ({ distro: alpine!, log: (m) => alpLog.push(m), commands: { whoru: (c) => `uid ${c.uid}\n` } }));

		test("boots the Alpine image under the overlay root, with the kw layer on top", async () => {
			const r = await alp.vm.exec("sh", ["-c", "cat /etc/alpine-release /usr/lib/kw-distro; apk --version; grep ' / ' /proc/self/mounts; command -v kwbox"]);
			assert.equal(r.exitCode, 0, r.stderr);
			assert.match(r.stdout, /^\d+\.\d+\.\d+\nalpine\napk-tools \S+/);
			assert.match(r.stdout, /^overlay \/ overlay .*lowerdir=\/kw\/layer:\/kw\/distro/m);
			assert.match(r.stdout, /\/usr\/bin\/kwbox$/m);
			assert.equal(alp.vm.distro?.label, "kwroot");
		});

		test("PATH: the host's commands, ~/.local/bin, then /etc/profile's, then the shims, for programs kwtty starts and for login shells (kwtty.c, kw-path.sh)", async () => {
			const want = "/run/kw/bin:/home/user/.local/bin:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin:/usr/lib/kw/bin\n";
			assert.equal((await alp.vm.exec("sh", ["-c", 'echo "$PATH"'])).stdout, want);
			assert.equal((await alp.vm.exec("sh", ["-lc", 'echo "$PATH"'])).stdout, want);
		});

		test("as the image's user (uid 1000): host commands linked by root and run by the user, a host mount the user can write", async () => {
			assert.equal((await alp.vm.exec("sh", ["-c", "id -u; ls -l /run/kw/bin/whoru | cut -c1; whoru"])).stdout, "1000\nl\nuid 1000\n");
			assert.deepEqual(alpLog.filter((m) => m.includes("no account")), []);
			const m = await alp.vm.mount("/mnt/host", new MemoryFs({ "a.txt": "host\n" }));
			const r = await alp.vm.exec("sh", ["-c", "stat -c '%U %u' /mnt/host /mnt/host/a.txt; echo guest > /mnt/host/b.txt; mkdir /mnt/host/d; cat /mnt/host/b.txt"]);
			assert.equal(r.stdout, "user 1000\nuser 1000\nguest\n", r.stderr);
			await m.unmount();
		});

		test("poweroff: exit code 0", async () => {
			alp.vm.write("poweroff\n");
			assert.equal((await alp.vm.exited).code, 0);
		});
	});

	// An image with an ext4 superblock labelled "nouser" stands in for an image without the account `user`:
	// the base initramfs does not mount it, and the base shell has root only.
	for (const { worker, name } of MODES) test(`a distro image without the account "user" (${name}): programs run as root, one warning per kernel, none for an explicit user`,
		{ skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, async (t) => {
		const dir = mkdtempSync(path.join(tmpdir(), "unkernel-nouser-"));
		t.after(() => rmSync(dir, { recursive: true, force: true }));
		const img = new Uint8Array(1 << 20);
		new DataView(img.buffer).setUint16(1024 + 0x38, 0xef53, true);
		img.set(new TextEncoder().encode("nouser"), 1024 + 0x78);
		writeFileSync(path.join(dir, "nouser.ext4"), img);
		const logs: string[] = [];
		const vm = await boot(t, { worker, distro: path.join(dir, "nouser.ext4"), log: (m) => logs.push(m) });
		const warnings = () => logs.filter((m) => m.includes('no account "user"'));
		assert.equal((await vm.exec("id", ["-u"], { user: "root" })).stdout, "0\n");
		assert.deepEqual(warnings(), []);
		const pty = await vm.spawn("id", ["-u"]);
		let out = "";
		for await (const c of pty.output) out += new TextDecoder().decode(c);
		assert.equal(out.trim(), "0");
		const [a, b] = await Promise.all([vm.exec("id", ["-u"]), vm.exec("id", ["-u"])]);
		assert.equal(a.stdout + b.stdout, "0\n0\n");
		assert.equal(warnings().length, 1, logs.join("\n"));
		assert.match(warnings()[0]!, /run programs as root; pass user: "root"/);
	});

	test("guest file transfers on Alpine with a persistent data disk: permissions, user-writable /data, overlay home persistence across clean reboot",
		{ skip: noAlpine || (!kernelHasVsock && "the kernel under test has no kwvsock") }, async (t) => {
		const dir = mkdtempSync(path.join(tmpdir(), "unkernel-gf-data-"));
		try {
			const tpl = bundledBoot(kernelModule).datadisk;
			assert.ok(tpl, "the bundle carries the data disk template (kernel/build.sh datadisk)");
			const file = path.join(dir, "data.img");
			await createImageFromKwsparse(file, tpl);
			const sha256 = (b: Uint8Array) => createHash("sha256").update(b).digest("hex");
			const homePayload = new Uint8Array(65536 + 13);
			for (let i = 0; i < homePayload.length; i++) homePayload[i] = (i * 29 + 7) & 0xff;
			const dataPayload = new Uint8Array(4096 + 9);
			for (let i = 0; i < dataPayload.length; i++) dataPayload[i] = (i * 53 + 11) & 0xff;
			const rootPayload = Uint8Array.of(0x00, 0xde, 0xad, 0xbe, 0xef, 0xff);

			// Boot 1 (inline): verify default user cannot write directly under /data, write as root and as default user, then poweroff cleanly.
			const disks = [{ kind: "file" as const, path: file }];
			let vm = await boot(t, { distro: alpine!, disks, log: () => {} });
			await assert.rejects(
				writeGuestFile(vm, "/data/denied.bin", dataPayload),
				/writeGuestFile \/data\/denied\.bin:.*Permission denied/i,
			);
			const mk = await vm.exec("sh", ["-c", "mkdir /data/user-files && chown 1000:1000 /data/user-files && touch /data/root-only.bin && chmod 600 /data/root-only.bin"], { user: "root" });
			assert.equal(mk.exitCode, 0, mk.stderr);
			await writeGuestFile(vm, "/data/root-only.bin", rootPayload, { user: "root" });

			const dataFile = "/data/user-files/a b's.bin";
			const homeFile = "/home/user/persist.bin";
			await writeGuestFile(vm, dataFile, dataPayload);
			await writeGuestFile(vm, homeFile, homePayload);

			const meta = await vm.exec("sh", ["-c", 'stat -c "%u:%g %a" -- /data/root-only.bin "$1" "$2"', "sh", dataFile, homeFile], { user: "root" });
			assert.equal(meta.exitCode, 0, meta.stderr);
			assert.equal(meta.stdout, "0:0 600\n1000:1000 644\n1000:1000 644\n");

			vm.write("\npoweroff\n");
			assert.equal((await vm.exited).code, 0);

			// Boot 2 (worker mode, same data disk): verify persistence and permissions across modes.
			vm = await boot(t, { worker: true, distro: alpine!, disks, log: () => {} });
			const gotHome = await readGuestFile(vm, homeFile);
			const gotData = await readGuestFile(vm, dataFile);
			assert.ok(Buffer.from(gotHome).equals(Buffer.from(homePayload)), "merged overlay home file survived reboot");
			assert.ok(Buffer.from(gotData).equals(Buffer.from(dataPayload)), "/data user file survived reboot");

			// Root-owned 0600 file is unreadable by default user, readable with user: "root".
			await assert.rejects(readGuestFile(vm, "/data/root-only.bin"), /readGuestFile \/data\/root-only\.bin:.*Permission denied/i);
			const gotRoot = await readGuestFile(vm, "/data/root-only.bin", { user: "root" });
			assert.ok(Buffer.from(gotRoot).equals(Buffer.from(rootPayload)), "root-owned /data file survived reboot");

			// Independent guest sha256 verification against host hashes.
			const sums = await vm.exec("sh", ["-c", 'sha256sum < "$1" | cut -d" " -f1; sha256sum < "$2" | cut -d" " -f1', "sh", homeFile, dataFile]);
			assert.equal(sums.exitCode, 0, sums.stderr);
			assert.equal(sums.stdout, `${sha256(homePayload)}\n${sha256(dataPayload)}\n`);

			vm.write("\npoweroff\n");
			assert.equal((await vm.exited).code, 0);
		} finally {
			rmSync(dir, { recursive: true, force: true });
		}
	});

	test("connect() and fetch() on an instance created with vsock: false: ENODEV", async (t) => {
		const vm = await boot(t, { vsock: false, log: () => {}, cmdline: "console=hvc0 rdinit=/bin/true" });
		const isNoDev = (e: Error & { code?: string }) => e.name === "PtyError" && e.code === "ENODEV";
		await assert.rejects(vm.connect(80), isNoDev);
		await assert.rejects(vm.fetch("http://guest/"), isNoDev);
		await assert.rejects(readGuestFile(vm, "/etc/hostname"), isNoDev);
		await assert.rejects(writeGuestFile(vm, "/tmp/x", new Uint8Array()), isNoDev);
		await vm.exited;
	});

	test("console input that no program reads leaves the kernel idle, and arrives once one does", async (t) => {
		const vm = await boot(t, { vsock: false, log: () => {} });
		assert.ok(vm instanceof sdk.KernelInstance);
		const a = screen(vm);
		await a.waitFor(PROMPT);
		vm.write("stty raw -echo; echo rea''dy; sleep 3; head -c 24000 | md5sum; stty sane; echo pas''ted\n");
		await a.waitFor(/ready/);
		// The first write fills the tty, which is then throttled: the rest waits in the host (on SMP, once the FIFO is full too).
		const data = "0123456789abcde\n".repeat(1500);
		for (const at of [0, 8000, 16000]) {
			vm.write(data.slice(at, at + 8000));
			await new Promise((r) => setTimeout(r, 100));
		}
		const { yields } = vm.kernel.stats;
		await new Promise((r) => setTimeout(r, 1000));
		assert.ok(vm.kernel.stats.yields - yields < 10, `${vm.kernel.stats.yields - yields} yields in 1 s of idle: the idle loop spins`);
		await a.waitFor(/pasted/);
		assert.ok(a.s.text.includes(createHash("md5").update(data).digest("hex")), a.s.text.slice(-300));
	});

	test("snapshot() of a running machine, resumed by createKernel({ restore }) in a new instance (console only)", async (t) => {
		const vm = await boot(t, { vsock: false, log: () => {} });
		assert.ok(vm instanceof sdk.KernelInstance);
		const a = screen(vm);
		await a.waitFor(PROMPT);
		vm.write("X=kept; echo $((6*7)) > /tmp/f; (while :; do usleep 50000; done) & echo saved-$X\n");
		await a.waitFor(/saved-kept/);
		const snap = sdk.decodeSnapshot(sdk.encodeSnapshot(await vm.snapshot()));
		assert.equal(snap.memory.byteLength, 2048 * 1048576);
		assert.match(snap.fingerprint, /^Linux version /);
		vm.write("echo still-$X\n");
		await a.waitFor(/still-kept/);
		await vm.stop({ reason: "snapshot taken" });

		const vm2 = await boot(t, { vsock: false, restore: snap, log: () => {} });
		const b = screen(vm2);
		vm2.write("jobs > /tmp/j; echo got-$X-$(cat /tmp/f)-$(grep -c Running /tmp/j)\n");
		await b.waitFor(/got-kept-42-1/);
		// The restored kernel has the drivers it had: the devices must be given as when it was saved.
		await assert.rejects(boot(t, { restore: snap, log: () => {} }), /snapshot: the snapshot has no vsock device, but this machine is given one/);
	});

	for (const { worker, name } of MODES) test(`codeCacheMiB: each CPU's caches start at 9 MiB and may grow to the size given, which a restore keeps; other sizes are refused (${name})`, async (t) => {
		for (const mib of [8, 25, 12.5]) await assert.rejects(boot(t, { worker, codeCacheMiB: mib, log: () => {} }), /codeCacheMiB: .* is not a whole number from 9 to 24/);
		const sizes = async (opts: BootOptions, set = "") => {
			const vm = await boot(t, { worker, vsock: false, memoryMiB: 256, ...opts, log: () => {} });
			const a = screen(vm);
			if (!opts.restore) await a.waitFor(PROMPT);
			vm.write(`${set}echo cache-$(grep 'kw cache' /proc/cpuinfo | sort -u | tr -dc 0-9a-z)-end\n`);
			await a.waitFor(/cache-\w+-end/);
			return { vm, line: a.s.text.match(/cache-(\w+)-end/)![1] };
		};
		assert.equal((await sizes({ codeCacheMiB: 9 })).line, "kwcache9of9i");
		const { vm, line } = await sizes({ codeCacheMiB: 16 });
		assert.equal(line, "kwcache9of16i");
		const snap = await vm.snapshot({ stop: true });
		assert.equal((await sizes({ restore: snap, codeCacheMiB: 9 })).line, line);
	});

	test("snapshot() asked for as soon as createKernel() resolves, while the kernel boots, settles; the guest and its restore boot on", async (t) => {
		const vm = await boot(t, { vsock: false, log: () => {} });
		const a = screen(vm);
		// The kernel took the request before its snapshot handler existed and never parked.
		let timer: ReturnType<typeof setTimeout> | undefined;
		const snap = await Promise.race([vm.snapshot(), new Promise<never>((_, reject) => {
			timer = setTimeout(() => reject(new Error("snapshot() during boot did not settle in 30 s")), 30000);
		})]).finally(() => clearTimeout(timer));
		await a.waitFor(PROMPT);
		vm.write("echo booted-$((6*7))\n");
		await a.waitFor(/booted-42/);
		await vm.stop({ reason: "snapshot taken" });

		const vm2 = await boot(t, { vsock: false, restore: sdk.decodeSnapshot(sdk.encodeSnapshot(snap)), log: () => {} });
		const b = screen(vm2);
		// The snapshot may come after the shell printed its prompt, and the restore then prints none: its answer shows it boots on.
		vm2.write("echo restored-$((6*7))\n");
		await b.waitFor(/restored-42/);
	});

	test("snapshot() asks again for a snapshot point that host queues keep busy: refused 3 times, it resolves; refused every time, it rejects and the guest goes on", async (t) => {
		const vm = await boot(t, { vsock: false, log: () => {} });
		assert.ok(vm instanceof sdk.KernelInstance);
		const a = screen(vm);
		await a.waitFor(PROMPT);
		// Only the snapshot point asks the vsock device; it answers as with packets waiting for the guest.
		const dev = vm.kernel.vsock;
		const blocker = dev.blocker.bind(dev);
		let asked = 0, busyFor = 3;
		dev.blocker = () => (++asked <= busyFor ? "vsock packets" : blocker());
		t.after(() => { dev.blocker = blocker; });
		const snap = await vm.snapshot();
		assert.equal(asked, 4, "three busy snapshot points, then the one taken");
		assert.equal(snap.memory.byteLength, 2048 * 1048576);
		vm.write("echo ran-$((6*7))\n");
		await a.waitFor(/ran-42/);
		asked = 0;
		busyFor = Infinity;
		await assert.rejects(vm.snapshot(), /^Error: snapshot: vsock packets in flight$/);
		assert.equal(asked, 11, "the first snapshot point and SNAPSHOT_BUSY_RETRIES (10) more");
		vm.write("echo still-$((6*7))\n");
		await a.waitFor(/still-42/);
	});

	test("snapshot() leaves out the free pages: after a memory-heavy workload the file stays small, and tmpfs and a running process survive", async (t) => {
		const vm = await boot(t, { vsock: false, log: () => {} });
		assert.ok(vm instanceof sdk.KernelInstance);
		const a = screen(vm);
		await a.waitFor(PROMPT);
		// 64 MiB of random data written and removed: free pages that are not zero.
		vm.write("dd if=/dev/urandom of=/tmp/big bs=1M count=64 2>/dev/null; head -c 4194304 /tmp/big > /tmp/keep; rm /tmp/big; " +
			"(while :; do usleep 50000; done) & echo sum-$(md5sum < /tmp/keep | cut -c1-32)-done\n");
		await a.waitFor(/sum-[0-9a-f]{32}-done/);
		const sum = a.s.text.match(/sum-([0-9a-f]{32})-done/)![1]!;
		const snap = await vm.snapshot({ stop: true });
		assert.ok((snap.freeBytes ?? 0) > 256 * 1048576, `free pages left out: ${snap.freeBytes}`);
		const bytes = sdk.encodeSnapshot(snap);
		assert.ok(bytes.length < 64 * 1048576, `snapshot of ${bytes.length} bytes, the freed 64 MiB must not be in it`);

		const vm2 = await boot(t, { vsock: false, restore: sdk.decodeSnapshot(bytes), log: () => {} });
		const b = screen(vm2);
		vm2.write("jobs > /tmp/j; echo got-$(md5sum < /tmp/keep | cut -c1-32)-$(grep -c Running /tmp/j)\n");
		await b.waitFor(new RegExp(`got-${sum}-1`));
	});

	test("snapshot() with display, evdev and sound: the restored glimmer keeps its picture, its open devices and its stream, and reads a key (Alpine)", { skip: noAlpine }, async (t) => {
		const opts = (events: string[], chunks: number[], modes: Array<string | null>, inputs: string[]) => ({
			log: () => {}, vsock: false, distro: alpine!, display: { width: 320, height: 240 },
			onDisplay: (m: { width: number; height: number } | null) => modes.push(m && `${m.width}x${m.height}`),
			onInput: (st: { keyboard: boolean; mouse: boolean; tablet: boolean }) => inputs.push(`${+st.keyboard}${+st.mouse}${+st.tablet}`),
			sound: { onState: (_s: unknown, ev: string) => events.push(ev), onChunk: (c: { frames: number }) => { chunks.push(c.frames); return 0; } },
		});
		const ev1: string[] = [], ch1: number[] = [], md1: Array<string | null> = [], in1: string[] = [];
		const vm = await boot(t, opts(ev1, ch1, md1, in1));
		assert.ok(vm instanceof sdk.KernelInstance);
		const a = screen(vm);
		await a.waitFor(PROMPT);
		vm.write("glimmer --test 6\n");
		await a.waitFor(/glimmer: test ready/);
		await new Promise((r) => setTimeout(r, 300)); // the stream runs
		const before = vm.frame()!;
		const snap = sdk.decodeSnapshot(sdk.encodeSnapshot(await vm.snapshot({ stop: true })));
		assert.ok(snap.devices.display?.mode && snap.devices.input && snap.devices.sound?.state.open, JSON.stringify(snap.devices));
		assert.equal(snap.devices.vsock, undefined);

		await assert.rejects(boot(t, { ...opts([], [], [], []), display: false, restore: snap }), /the snapshot has a display device/);
		const ev2: string[] = [], ch2: number[] = [], md2: Array<string | null> = [], in2: string[] = [];
		const vm2 = await boot(t, { ...opts(ev2, ch2, md2, in2), restore: snap });
		assert.ok(vm2 instanceof sdk.KernelInstance);
		const b = screen(vm2);
		assert.deepEqual(md2, ["320x240"], "the attachment is reported again");
		assert.deepEqual(vm2.frame()!.data, before.data, "the picture is the saved one");
		assert.ok(vm2.evdev!.keyboardOpen && in2.at(-1)?.startsWith("1"), in2.join(","));
		assert.deepEqual(ev2.slice(0, 2), ["open", "prepare"], ev2.join(","));
		assert.equal(vm2.evdev!.key(30, true), true);
		assert.equal(vm2.evdev!.key(30, false), true);
		await b.waitFor(/glimmer: event event\d+ EV_KEY 30 1[\s\S]*EV_KEY 30 0/);
		await b.waitFor(/glimmer: test sound done, \d+ frames/);
		await b.waitFor(/glimmer: test done/);
		assert.ok(ch2.reduce((n, f) => n + f, 0) > 0, "the stream went on after the restore");
		await new Promise((r) => setTimeout(r, 300));
		assert.equal(md2.at(-1), null, "glimmer's close is reported");
		assert.equal(ev2.at(-1), "close", ev2.join(","));
		vm2.write("poweroff\n");
		assert.equal((await vm2.exited).code, 0);
	});

	test("snapshot() while a guest records: the restored capture stream is replayed to the source and the recording goes on", { skip: noCaptureTools }, async (t) => {
		const opts = (events: string[]) => {
			let pos = 0;
			return {
				log: () => {}, vsock: false, disks: [],
				soundIn: {
					onState: (_s: unknown, ev: string) => { events.push(ev); if (ev === "start") pos = 0; },
					read: (out: Float32Array) => { for (let i = 0; i < out.length; i++) out[i] = capSample(pos++) / 32768; return out.length; },
				},
			};
		};
		const ev1: string[] = [];
		const vm = await boot(t, opts(ev1));
		const a = screen(vm);
		await a.waitFor(PROMPT);
		vm.write("kwrec 8000 1 s16 24000 /tmp/c.raw; echo recorded\n"); // 3 s
		await waitEvent(ev1, "start");
		await new Promise((r) => setTimeout(r, 300));
		const snap = sdk.decodeSnapshot(sdk.encodeSnapshot(await vm.snapshot({ stop: true })));
		assert.ok(snap.devices.soundIn?.state.playing && snap.devices.soundIn.state.format?.rate === 8000, JSON.stringify(snap.devices));
		await vm.exited;
		assert.equal(ev1.at(-1), "close", "the stopped machine's capture closed at its source (a page's microphone goes off)");
		assert.equal(snap.devices.sound, undefined, "soundIn alone: no playback state");
		await assert.rejects(boot(t, { ...opts([]), soundIn: false, restore: snap }), /the snapshot has a soundIn device/);
		const ev2: string[] = [];
		const vm2 = await boot(t, { ...opts(ev2), restore: snap });
		const b = screen(vm2);
		// The replay comes first, in boot(). The restored guest has what was left of its 3 s recording (a restore hides
		// the stop from its clock): where the snapshot landed late in it (a busy host), its own stop and close can
		// follow before boot() returns.
		assert.deepEqual(ev2.slice(0, 3), ["open", "prepare", "start"], "replayed to the new source");
		assert.deepEqual(ev2.slice(3), ["stop", "close"].slice(0, ev2.length - 3), ev2.join(","));
		assert.equal(vm2.soundIn?.capturing, ev2.length === 3);
		await b.waitFor(/kwrec: 24000 frames, \d+ overrun\(s\)[\s\S]*recorded/);
		assert.equal(ev2.at(-1), "close", ev2.join(","));
		vm2.write("poweroff\n");
		assert.equal((await vm2.exited).code, 0);
	});

	test("snapshot() while a guest streams the camera: the stream is replayed to the new source and the capture goes on", { skip: noCaptureTools }, async (t) => {
		const opts = (streams: string[], made: Map<string, number>) => {
			const src = sdk.patternSource((n, frame) => made.set(fnv1a(frame), n));
			return {
				log: () => {}, vsock: false, disks: [],
				camera: { read: src.read, onStream: (f: CameraFormat | null) => streams.push(f ? `${f.pixelFormat} ${f.width}x${f.height} ${f.fps}` : "stop") },
			};
		};
		const s1: string[] = [], m1 = new Map<string, number>();
		const vm = await boot(t, opts(s1, m1));
		const a = screen(vm);
		await a.waitFor(PROMPT);
		vm.write("kwcap yuyv 320 240 10 30 > /tmp/k.txt; tail -1 /tmp/k.txt; echo captured\n"); // 3 s
		await waitEvent(s1, "YUYV 320x240 10");
		await new Promise((r) => setTimeout(r, 500));
		const snap = sdk.decodeSnapshot(sdk.encodeSnapshot(await vm.snapshot({ stop: true })));
		assert.deepEqual(snap.devices.camera, { format: { pixelFormat: "YUYV", width: 320, height: 240, fps: 10, bytes: 153600 } });
		await vm.exited;
		assert.equal(s1.at(-1), "stop", "the stopped machine's stream stopped at its source");
		await assert.rejects(boot(t, { ...opts([], new Map()), camera: false, restore: snap }), /the snapshot has a camera device/);
		const s2: string[] = [], m2 = new Map<string, number>();
		const vm2 = await boot(t, { ...opts(s2, m2), restore: snap });
		const b = screen(vm2);
		assert.deepEqual(s2, ["YUYV 320x240 10"], "replayed to the new source");
		assert.deepEqual(vm2.camera, { format: { pixelFormat: "YUYV", width: 320, height: 240, fps: 10, bytes: 153600 } });
		await b.waitFor(/frame 29 seq \d+ bytes 153600 fnv ([0-9a-f]{8})[^\n]*\n[\s\S]*captured/);
		const last = /frame 29 seq \d+ bytes 153600 fnv ([0-9a-f]{8})/.exec(b.s.text)![1]!;
		assert.ok(m2.has(last), "the last frame is the new source's");
		assert.deepEqual(s2, ["YUYV 320x240 10", "stop"]);
		vm2.write("poweroff\n");
		assert.equal((await vm2.exited).code, 0);
	});

	for (const { worker, shared, name } of TRANSPORTS) test(`snapshot() while a guest streams H.264: the new source's stream goes on at a key frame (${name})`, { skip: noCaptureTools }, async (t) => {
		const opts = (made: Made, streams: string[], h264 = true, start = 0) => ({
			log: () => {}, vsock: false, disks: [], worker, shared,
			camera: h264 ? h264Source(made, streams, start) : { read: () => false },
		});
		const m1: Made = new Map(), s1: string[] = [];
		const vm = await boot(t, opts(m1, s1));
		const a = screen(vm);
		await a.waitFor(PROMPT);
		vm.write("kwcap h264 320 240 10 30 > /tmp/k.txt 2>&1; echo captured\n"); // 3 s
		await waitEvent(s1, "H264 320x240 10 76800 10");
		await new Promise((r) => setTimeout(r, 1200));
		const snap = sdk.decodeSnapshot(sdk.encodeSnapshot(await vm.snapshot({ stop: true })));
		assert.deepEqual(snap.devices.camera, { format: { pixelFormat: "H264", width: 320, height: 240, fps: 10, bytes: 115200, bitrate: 76800, keyInterval: 10 }, compressed: ["H264"] });
		await vm.exited;
		assert.equal(s1.at(-1), "stop", "the stopped machine's stream stopped at its source");
		await assert.rejects(boot(t, { ...opts(new Map(), [], false), restore: snap }), /offers H264, which this camera does not make/);
		const m2: Made = new Map(), s2: string[] = [];
		const vm2 = await boot(t, { ...opts(m2, s2, true, 1000), restore: snap });
		const b = screen(vm2);
		assert.deepEqual(s2, ["H264 320x240 10 76800 10"], "replayed to the new source");
		await b.waitFor(/captured/);
		vm2.write("cat /tmp/k.txt; echo listed\n");
		await b.waitFor(/kwcap: 30 frames[^\n]*\n[\s\S]*listed/);
		// (the new source numbers its frames from 1000: other pictures, other bytes)
		const c = assertChunks(b.s.text.replace(/\r/g, ""), new Map([...m1, ...m2]), 30);
		const at = c.ns.findIndex((n) => n >= 1000);
		assert.ok(at > 0 && c.ns.slice(at).every((n) => n >= 1000), `the old source's chunks, then the new one's: ${c.ns.join(" ")}`);
		assert.ok(c.cs[at]!.key, "the first after the restore is a key frame");
		assert.equal(c.ns[at], 1000, "the new source's first chunk");
		assert.deepEqual(s2, ["H264 320x240 10 76800 10", "stop"]);
		vm2.write("poweroff\n");
		assert.equal((await vm2.exited).code, 0);
	});

	test("snapshot() with network and vsock: the guest's old sessions end, new connections, exec() and fetch() work",
		{ skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, async (t) => {
		const http = createServer((_req, res) => res.end("hello after restore\n"));
		await new Promise<void>((r) => http.listen(0, "127.0.0.1", r));
		t.after(() => http.close());
		const port = (http.address() as AddressInfo).port;
		const net = () => new NetStack({ backend: directBackend(), hostLoopback: true });
		const vm = await boot(t, { log: () => {}, net: net() });
		assert.ok(vm instanceof sdk.KernelInstance);
		const a = screen(vm);
		await a.waitFor(PROMPT);
		// A kwtty session (a program on pipes) and a guest connection to a host listener, open at the snapshot.
		const sub = await vm.spawn("sleep", ["1001"], { pty: false });
		void new Response(sub.stdout).arrayBuffer().catch(() => {});
		void new Response(sub.stderr).arrayBuffer().catch(() => {});
		const l = vm.vsock!.listen(5005);
		vm.write("kwbox vsock connect 5005 </dev/null >/tmp/vs.out 2>&1 & echo vs-started\n");
		await a.waitFor(/vs-started/);
		const conn = (await l.accept())!;
		// snapshot() refuses while vsock packets are in flight (the accept's and kwtty's last ones may still be), and the guest goes on.
		const quiet = async () => {
			for (let i = 0; ; i++) {
				try {
					return await vm.snapshot({ stop: true });
				} catch (e) {
					if (i >= 40 || !/in flight/.test(String((e as Error)?.message))) throw e;
					await new Promise((done) => setTimeout(done, 50));
				}
			}
		};
		const snap = sdk.decodeSnapshot(sdk.encodeSnapshot(await quiet()));
		assert.deepEqual(snap.devices.network?.mac, [0x52, 0x54, 0x00, 0x12, 0x34, 0x56]);
		assert.ok(snap.devices.vsock?.guestCid === 3, JSON.stringify(snap.devices));
		void conn.closed;

		await assert.rejects(boot(t, { log: () => {}, restore: snap }), /the snapshot has a network device/);
		const vm2 = await boot(t, { log: () => {}, net: net(), restore: snap });
		assert.ok(vm2 instanceof sdk.KernelInstance);
		const b = screen(vm2);
		// The kernel reset the old vsock connections: kwtty's program and the kwvsock client end.
		const gone = async () => {
			for (let i = 0; ; i++) {
				const r: { stdout: string } = await vm2.exec("sh", ["-c", "pgrep -f '[s]leep 1001'; pgrep -f '[k]wvsock connect 5005'; true"]);
				if (!r.stdout.trim()) return;
				if (i > 50) assert.fail(`still running after the restore: ${r.stdout}`);
				await new Promise((done) => setTimeout(done, 200));
			}
		};
		await gone();
		const at = b.s.text.length;
		vm2.write(`wget -q -O - http://10.0.2.2:${port}/ && echo fetch-ok\n`);
		await b.waitFor(/hello after restore[\s\S]*fetch-ok/, at);
		assert.equal((await vm2.exec("echo", ["exec-ok"])).stdout, "exec-ok\n");
		const srv = await vm2.spawn("nc", ["-lk", "-s", "127.0.0.1", "-p", "8001", "-e", "sh", "-c", "printf 'HTTP/1.0 200 OK\\r\\n\\r\\nguest-ok'"], { pty: false });
		void new Response(srv.stdout).arrayBuffer().catch(() => {});
		void new Response(srv.stderr).arrayBuffer().catch(() => {});
		let res: Response | undefined;
		for (let i = 0; !res; i++) {
			try { res = await vm2.fetch("http://guest:8001/"); } catch (e) { if (i > 50) throw e; await new Promise((r) => setTimeout(r, 100)); }
		}
		assert.equal(await res.text(), "guest-ok");
		vm2.write("poweroff\n");
		assert.equal((await vm2.exited).code, 0);
	});

	// Detachable terminal sessions (kwtty's DETACH and ATTACH, tty.ts attachPty()): the restore's
	// reset of every vsock connection detaches them, and attach() takes them over.
	for (const { worker, name } of MODES) test(`snapshot() with detachable terminal sessions: attach() after the restore gets the same shell, jobs and pty (replay, resize, input, exit status); close(), the timeout and a plain session hang up; a snapshot without stop leaves them connected; restored twice (${name})`,
		{ skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, async (t) => {
		const vm = await boot(t, { worker, log: () => {} });
		const a = screen(vm);
		await a.waitFor(PROMPT);
		const isNoEnt = (re?: RegExp) => (e: Error & { code?: string }) => e.name === "PtyError" && e.code === "ENOENT" && (!re || re.test(e.message));
		const d = await vm.spawn(undefined, [], { cols: 80, rows: 24, detachable: true });
		if (d.sessionId === undefined) {
			// An image from before DETACH (UNKERNEL_TEST_KERNEL=an older bundle): ordinary sessions, and attach() is ENOENT.
			assert.equal(d.features & sdk.TTY_FEATURE_DETACH, 0);
			await assert.rejects(vm.attach("abc"), isNoEnt(/older than ATTACH/));
			return;
		}
		assert.match(d.sessionId, /^[0-9a-f]{32}$/);
		const alive = async (vmx: Instance, pid: number) => (await vmx.exec("sh", ["-c", `[ -d /proc/${pid} ] && echo yes || echo no`])).stdout.trim() === "yes";
		const until = async (what: string, ok: () => Promise<boolean>, ms = 15000) => {
			const end = Date.now() + ms;
			while (!(await ok())) {
				if (Date.now() > end) assert.fail(`timed out: ${what}`);
				await new Promise((r) => setTimeout(r, 200));
			}
		};
		// snapshot() refuses while vsock packets are in flight (kwtty's last output may still be); the guest goes on.
		const quiet = async (vmx: Instance, opts: NonNullable<Parameters<Instance["snapshot"]>[0]>) => {
			for (let i = 0; ; i++) {
				try {
					return await vmx.snapshot(opts);
				} catch (e) {
					if (i >= 40 || !/in flight/.test(String((e as Error)?.message))) throw e;
					await new Promise((done) => setTimeout(done, 50));
				}
			}
		};

		// A deliberate close() hangs up: the shell is gone and its id with it.
		const gone = await vm.spawn(undefined, [], { detachable: true });
		await gone.close();
		assert.deepEqual(await gone.ended, { type: "closed" });
		await until("the closed session's shell exits", async () => !(await alive(vm, gone.pid)));
		await assert.rejects(vm.attach(gone.sessionId!), isNoEnt(/no detachable session/));
		await assert.rejects(vm.attach("no-such-session"), isNoEnt(/no detachable session no-such-session/));

		const plain = await vm.spawn(undefined, [], { cols: 80, rows: 24 });
		const short = await vm.spawn(undefined, [], { detachable: true, detachTimeout: 1500 });
		// A full-screen program: the alternate screen, then more output than the 64 KiB kept for REPLAY.
		const alt = await vm.spawn("sh", ["-c", 'trap "echo winch-\\$(stty size)" WINCH; printf "\\033[?1049h"; seq 1 15000; echo alt-ready; while :; do sleep 0.1; done'], { cols: 80, rows: 24, detachable: true });
		assert.equal(plain.sessionId, undefined);
		const sd = termScreen(d), salt = termScreen(alt);
		void termScreen(plain).done;
		void termScreen(short).done;
		await d.write("X=kept; (i=0; while :; do i=$((i+1)); echo $i > /tmp/cnt; sleep 0.2; done) & echo ready-$((1+1))\n");
		await sd.waitFor(/ready-2/);
		await salt.waitFor(/alt-ready/);

		// Without stop: the snapshot lists the detachable sessions, and they stay connected.
		const live = await quiet(vm, {});
		assert.deepEqual(live.ttys?.map((s) => s.id).sort(), [d.sessionId, short.sessionId, alt.sessionId].sort());
		await d.write("echo still-$((3+3))\n");
		await sd.waitFor(/still-6/);

		// With a commit (the page's suspend), which already sees them.
		let committed: string[] | undefined;
		const snap = sdk.decodeSnapshot(sdk.encodeSnapshot(await quiet(vm, { commit: (s) => { committed = s.ttys?.map((x) => x.id); } })));
		assert.deepEqual(committed?.sort(), [d.sessionId, short.sessionId, alt.sessionId].sort());
		assert.deepEqual(snap.ttys?.find((s) => s.id === d.sessionId), { id: d.sessionId, pid: d.pid, pts: d.pts, cols: 80, rows: 24 });
		assert.deepEqual(await d.ended, { type: "lost" }, "the old host's Pty ends with the kernel");

		const vm2 = await boot(t, { worker, restore: snap, log: () => {} });
		// The same shell: its pid, variable and background job; the replay first; the size of the attach.
		const p = await vm2.attach(d.sessionId, { cols: 100, rows: 30 });
		assert.equal(p.pid, d.pid);
		assert.equal(p.pts, d.pts);
		assert.equal(p.sessionId, d.sessionId);
		const sp = termScreen(p);
		await sp.waitFor(/ready-2[\s\S]*still-6/);
		const count = () => readCounter(async () => (await vm2.exec("cat", ["/tmp/cnt"])).stdout);
		const n1 = await count();
		await p.write("echo got-$X-$$; stty size\n");
		await sp.waitFor(new RegExp(`got-kept-${d.pid}\\r?\\n30 100\\r?\\n`));
		await until("the background job counts on", async () => (await count()) > n1);
		p.resize(90, 20);
		await p.write("stty size; echo r-$((4+4))\n");
		await sp.waitFor(/\n20 90\r?\nr-8/);

		// The full-screen program: the replay starts with its modes (the alternate screen) at a line start, then it redraws (SIGWINCH).
		const q = await vm2.attach(snap.ttys!.find((s) => s.id === alt.sessionId)!);
		q.resize(80, 24); // the same size again (the page does this): the redraw's second step still comes
		const sq = termScreen(q);
		await sq.waitFor(/winch-24 80/);
		assert.match(sq.st.text, /^\x1b\[\?1049h\d+\r\n/, JSON.stringify(sq.st.text.slice(0, 40)));
		assert.ok(sq.st.text.length < 70000, `${sq.st.text.length} bytes replayed`);
		await q.close();

		// The plain session's shell was hung up; the short one's after its 1.5 s; unknown ids are ENOENT.
		await until("the plain session's shell exits", async () => !(await alive(vm2, plain.pid)));
		await until("the unattached session is hung up after its timeout", async () => !(await alive(vm2, short.pid)));
		await assert.rejects(vm2.attach(short.sessionId!), isNoEnt());
		await assert.rejects(vm2.attach("no-such-session"), isNoEnt());

		// A second attach takes the session over; the first connection ends.
		const p2 = await vm2.attach(d.sessionId, { cols: 90, rows: 20, replay: false });
		assert.deepEqual(await p.ended, { type: "lost" });
		const sp2 = termScreen(p2);
		await p2.write("exit 7\n");
		assert.deepEqual(await p2.ended, { type: "exit", code: 7 });
		await sp2.done;
		await assert.rejects(vm2.attach(d.sessionId), isNoEnt());

		// The same snapshot restored again: its sessions are there to attach again.
		const vm3 = await boot(t, { worker, restore: snap, log: () => {} });
		const r = await vm3.attach(d.sessionId, { replay: false });
		const sr = termScreen(r);
		await r.write("echo again-$X-$$\n");
		await sr.waitFor(new RegExp(`again-kept-${d.pid}`));
		await r.close();
		assert.deepEqual(await r.ended, { type: "closed" });
		await until("a closed attached session's shell exits", async () => !(await alive(vm3, d.pid)));
	});

	test("snapshot() with host file systems: the mounts and a process's open files on them survive; a file deleted on the host meanwhile answers ESTALE; refused without the mounts",
		{ skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, async (t) => {
		const dir = mkdtempSync(path.join(tmpdir(), "unkernel-api-"));
		t.after(() => rmSync(dir, { recursive: true, force: true }));
		writeFileSync(path.join(dir, "held.txt"), "");
		writeFileSync(path.join(dir, "r.txt"), "line one\nline two\n");
		writeFileSync(path.join(dir, "gone.txt"), "soon gone\n");
		const mem = new MemoryFs({ "m.txt": "memory\n" });
		const mounts = () => ({ "/mnt/h": nodeFs(dir), "/mnt/m": mem });
		const vm = await boot(t, { log: () => {}, mounts: mounts() });
		assert.ok(vm instanceof sdk.KernelInstance);
		const a = screen(vm);
		await a.waitFor(PROMPT);
		await vm.exec("true"); // createKernel's mounts are done
		// A process with three files open on the nodeFs mount, waiting across the snapshot.
		vm.write("echo guest > /mnt/m/g.txt; (exec 3<>/mnt/h/held.txt 4</mnt/h/r.txt 5<>/mnt/h/gone.txt; echo before >&3; " +
			"while [ ! -e /tmp/go ]; do usleep 20000; done; echo after >&3; read l <&4; echo \"$l\" > /tmp/r.out; " +
			"echo x >&5 2>/tmp/e.out || echo write-failed >> /tmp/e.out; echo done > /tmp/done) & echo held-ready\n");
		await a.waitFor(/held-ready/);
		for (let i = 0; readFileSync(path.join(dir, "held.txt"), "utf8") !== "before\n"; i++) {
			if (i > 200) assert.fail("the guest's first write did not arrive");
			await new Promise((r) => setTimeout(r, 25));
		}
		const snap = sdk.decodeSnapshot(sdk.encodeSnapshot(await vm.snapshot({ stop: true })));
		assert.deepEqual(snap.devices.vsock?.mounts?.mounts.map((m) => m.path).sort(), ["/mnt/h", "/mnt/m"]);
		rmSync(path.join(dir, "gone.txt"));

		await assert.rejects(boot(t, { log: () => {}, restore: snap }), /snapshot: the snapshot has a host file system at \/mnt\/[hm], which this machine is not given/);
		await assert.rejects(boot(t, { log: () => {}, restore: snap, mounts: { ...mounts(), "/mnt/m": { fs: mem, readOnly: true } } }), /\/mnt\/m is not read-only in the snapshot/);
		const vm2 = await boot(t, { log: () => {}, restore: snap, mounts: mounts() });
		assert.ok(vm2 instanceof sdk.KernelInstance);
		assert.deepEqual([...vm2.mounts.keys()].sort(), ["/mnt/h", "/mnt/m"]);
		assert.ok(vm2.mounts.get("/mnt/h")!.mounted);
		await vm2.exec("touch", ["/tmp/go"]);
		let out = "";
		for (let i = 0; !/done/.test(out); i++) {
			if (i > 100) assert.fail(`the process did not finish: ${out}`);
			await new Promise((r) => setTimeout(r, 50));
			out = (await vm2.exec("sh", ["-c", "cat /tmp/done 2>/dev/null; true"])).stdout;
		}
		assert.equal(readFileSync(path.join(dir, "held.txt"), "utf8"), "before\nafter\n", "a write through a file open across the restore, at its offset");
		assert.equal((await vm2.exec("cat", ["/tmp/r.out"])).stdout, "line one\n", "a read through a file open across the restore");
		assert.match((await vm2.exec("cat", ["/tmp/e.out"])).stdout, /Stale file handle[\s\S]*write-failed/, "the file deleted on the host while suspended");
		const r = await vm2.exec("sh", ["-c", "echo new > /mnt/h/new.txt && cat /mnt/m/g.txt /mnt/m/m.txt && ls /mnt/h"]);
		assert.equal(r.stdout, "guest\nmemory\nheld.txt\nnew.txt\nr.txt\n");
		assert.equal(readFileSync(path.join(dir, "new.txt"), "utf8"), "new\n");
		assert.equal(mem.readText("/g.txt"), "guest\n", "the MemoryFs passed again has the guest's write from before the snapshot");
		await vm2.mounts.get("/mnt/m")!.unmount();
		assert.equal(existsSync(path.join(dir, "new.txt")), true);
		vm2.write("poweroff\n");
		assert.equal((await vm2.exited).code, 0);
	});

	test("snapshot() restored with a host directory mount served from another directory: the mount's root and a shell's working directory there work",
		{ skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, async (t) => {
		const a = mkdtempSync(path.join(tmpdir(), "unkernel-api-")), b = mkdtempSync(path.join(tmpdir(), "unkernel-api-"));
		t.after(() => (rmSync(a, { recursive: true, force: true }), rmSync(b, { recursive: true, force: true })));
		writeFileSync(path.join(a, "a.txt"), "");
		writeFileSync(path.join(b, "b.txt"), "");
		const vm = await boot(t, { log: () => {}, mounts: { "/mnt/h": nodeFs(a) } });
		assert.ok(vm instanceof sdk.KernelInstance);
		const s = screen(vm);
		await s.waitFor(PROMPT);
		await vm.exec("true"); // createKernel's mounts are done
		assert.equal((await vm.exec("ls", ["/mnt/h"])).stdout, "a.txt\n");
		// The shell's working directory is the mount's root across the snapshot.
		vm.write("cd /mnt/h && while [ ! -e /tmp/go ]; do usleep 20000; done; ls >/tmp/cwd.out 2>&1; echo done >/tmp/done\n");
		await new Promise((r) => setTimeout(r, 300));
		const snap = sdk.decodeSnapshot(sdk.encodeSnapshot(await vm.snapshot({ stop: true })));
		const vm2 = await boot(t, { log: () => {}, restore: snap, mounts: { "/mnt/h": nodeFs(b) } });
		assert.ok(vm2 instanceof sdk.KernelInstance);
		await new Promise((r) => setTimeout(r, 1200)); // past the guest's 1 s attribute cache
		const r = await vm2.exec("sh", ["-c", "ls /mnt/h 2>&1 && cd /mnt/h 2>&1 && echo new > n.txt 2>&1 && ls 2>&1"]);
		assert.equal(r.stdout, "b.txt\nb.txt\nn.txt\n");
		assert.equal(readFileSync(path.join(b, "n.txt"), "utf8"), "new\n");
		await vm2.exec("touch", ["/tmp/go"]);
		let out = "";
		for (let i = 0; !/done/.test(out); i++) {
			if (i > 100) assert.fail(`the shell did not finish: ${out}`);
			await new Promise((r) => setTimeout(r, 50));
			out = (await vm2.exec("sh", ["-c", "cat /tmp/done 2>/dev/null; true"])).stdout;
		}
		assert.equal((await vm2.exec("cat", ["/tmp/cwd.out"])).stdout, "b.txt\nn.txt\n");
		vm2.write("poweroff\n");
		assert.equal((await vm2.exited).code, 0);
	});

	test("worker mode: snapshot({ commit }) keeps host file systems, and a process's open file on them, resumed in a worker",
		{ skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, async (t) => {
		const dir = mkdtempSync(path.join(tmpdir(), "unkernel-api-"));
		t.after(() => rmSync(dir, { recursive: true, force: true }));
		writeFileSync(path.join(dir, "held.txt"), "");
		const mem = new MemoryFs({ "m.txt": "memory\n" });
		const mounts = () => ({ "/mnt/h": nodeFs(dir), "/mnt/m": mem });
		const vm = await boot(t, { worker: true, log: () => {}, mounts: mounts() });
		assert.ok(vm instanceof sdk.WorkerKernel);
		const a = screen(vm);
		await a.waitFor(PROMPT);
		await vm.exec("true"); // createKernel's mounts are done
		vm.write("echo guest > /mnt/m/g.txt; (exec 3<>/mnt/h/held.txt; echo before >&3; " +
			"while [ ! -e /tmp/go ]; do usleep 20000; done; echo after >&3; echo done > /tmp/done) & echo held-ready\n");
		await a.waitFor(/held-ready/);
		for (let i = 0; readFileSync(path.join(dir, "held.txt"), "utf8") !== "before\n"; i++) {
			if (i > 200) assert.fail("the guest's first write did not arrive");
			await new Promise((r) => setTimeout(r, 25));
		}
		// A commit fails while a 9p request or a packet for the guest is on the way (the kernel goes on): try again.
		let snap: Awaited<ReturnType<typeof vm.snapshot>> | undefined;
		for (let i = 0; !snap; i++) {
			try {
				await vm.snapshot({ commit: (s) => { snap = sdk.decodeSnapshot(sdk.encodeSnapshot(s)); } });
			} catch (e) {
				if (!(e instanceof sdk.SnapshotCommitError) || i >= 20) throw e;
			}
		}
		assert.equal((await vm.exited).kind, "stopped");
		assert.deepEqual(snap.devices.vsock?.mounts?.mounts.map((m) => m.path).sort(), ["/mnt/h", "/mnt/m"]);

		const vm2 = await boot(t, { worker: true, log: () => {}, restore: snap, mounts: mounts() });
		assert.ok(vm2 instanceof sdk.WorkerKernel);
		assert.deepEqual([...vm2.mounts.keys()].sort(), ["/mnt/h", "/mnt/m"]);
		await vm2.exec("touch", ["/tmp/go"]);
		let out = "";
		for (let i = 0; !/done/.test(out); i++) {
			if (i > 100) assert.fail(`the process did not finish: ${out}`);
			await new Promise((r) => setTimeout(r, 50));
			out = (await vm2.exec("sh", ["-c", "cat /tmp/done 2>/dev/null; true"])).stdout;
		}
		assert.equal(readFileSync(path.join(dir, "held.txt"), "utf8"), "before\nafter\n", "a write through a file open across the restore, at its offset");
		assert.equal((await vm2.exec("cat", ["/mnt/m/g.txt", "/mnt/m/m.txt"])).stdout, "guest\nmemory\n");
		vm2.write("poweroff\n");
		assert.equal((await vm2.exited).code, 0);
	});

	test("worker mode: a plain snapshot({ stop }) keeps writable host file systems: an append file, a working directory and a file with data just written, a file deleted and one changed on the host meanwhile, a new file, two mounts; a mount not given fails the restore naming it",
		{ skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, async (t) => {
		const dir = mkdtempSync(path.join(tmpdir(), "unkernel-api-"));
		const dir2 = mkdtempSync(path.join(tmpdir(), "unkernel-api-"));
		t.after(() => { rmSync(dir, { recursive: true, force: true }); rmSync(dir2, { recursive: true, force: true }); });
		mkdirSync(path.join(dir, "d"));
		writeFileSync(path.join(dir, "d", "in-d.txt"), "in d\n");
		writeFileSync(path.join(dir, "log.txt"), "line 1\n");
		writeFileSync(path.join(dir, "gone.txt"), "soon gone\n");
		writeFileSync(path.join(dir, "edited.txt"), "before the edit\n");
		writeFileSync(path.join(dir2, "vol2.txt"), "volume two\n");
		const mounts = () => ({ "/mnt/h": nodeFs(dir), "/mnt/v": nodeFs(dir2) });
		const vm = await boot(t, { worker: true, log: () => {}, mounts: mounts() });
		assert.ok(vm instanceof sdk.WorkerKernel);
		const a = screen(vm);
		await a.waitFor(PROMPT);
		await vm.exec("true"); // createKernel's mounts are done
		// A process with an append file, a file it just wrote (no sync: the data is in nothing but what a write(2) left), a file that goes away,
		// and a working directory on the mount; it waits for /tmp/go.
		vm.write("(cd /mnt/h/d; exec 3>>/mnt/h/log.txt 4<>/mnt/h/gone.txt 5<>/mnt/v/vol2.txt; echo line 2 >&3; echo fresh > /mnt/h/fresh.txt; " +
			"while [ ! -e /tmp/go ]; do usleep 20000; done; echo line 3 >&3; echo more >&5; echo x >&4 2>/tmp/e.out || echo write-failed >> /tmp/e.out; " +
			"ls > /tmp/ls.out; cat /mnt/h/edited.txt > /tmp/edited.out; echo done > /tmp/done) & echo held-ready\n");
		await a.waitFor(/held-ready/);
		for (let i = 0; readFileSync(path.join(dir, "log.txt"), "utf8") !== "line 1\nline 2\n"; i++) {
			if (i > 200) assert.fail("the guest's first write did not arrive");
			await new Promise((r) => setTimeout(r, 25));
		}
		// Plain snapshot(): no commit, the mounts are mounted. A busy point (a request or vsock packets in flight) rejects: try again.
		let snap: Awaited<ReturnType<typeof vm.snapshot>> | undefined;
		for (let i = 0; !snap; i++) {
			try {
				snap = sdk.decodeSnapshot(sdk.encodeSnapshot(await vm.snapshot({ stop: true })));
			} catch (e) {
				if (i >= 20 || !/host file system|in flight/.test((e as Error).message)) throw e;
			}
		}
		assert.equal((await vm.exited).kind, "stopped");
		assert.deepEqual(snap.devices.vsock?.mounts?.mounts.map((m) => m.path).sort(), ["/mnt/h", "/mnt/v"]);
		assert.ok(snap.devices.vsock!.mounts!.mounts.every((m) => !m.readOnly));
		// Changed meanwhile, outside the machine.
		rmSync(path.join(dir, "gone.txt"));
		writeFileSync(path.join(dir, "edited.txt"), "after the edit, and longer\n");
		writeFileSync(path.join(dir, "outside.txt"), "made outside\n");

		await assert.rejects(boot(t, { worker: true, log: () => {}, restore: snap }), /snapshot: the snapshot has a host file system at \/mnt\/[hv], which this machine is not given/);
		await assert.rejects(boot(t, { worker: true, log: () => {}, restore: snap, mounts: { "/mnt/h": nodeFs(dir) } }), /snapshot: the snapshot has a host file system at \/mnt\/v, which this machine is not given/);
		const vm2 = await boot(t, { worker: true, log: () => {}, restore: snap, mounts: mounts() });
		assert.ok(vm2 instanceof sdk.WorkerKernel);
		assert.deepEqual([...vm2.mounts.keys()].sort(), ["/mnt/h", "/mnt/v"]);
		await vm2.exec("touch", ["/tmp/go"]);
		let out = "";
		for (let i = 0; !/done/.test(out); i++) {
			if (i > 100) assert.fail(`the process did not finish: ${out}`);
			await new Promise((r) => setTimeout(r, 50));
			out = (await vm2.exec("sh", ["-c", "cat /tmp/done 2>/dev/null; true"])).stdout;
		}
		assert.equal(readFileSync(path.join(dir, "log.txt"), "utf8"), "line 1\nline 2\nline 3\n", "the append file: the later write lands after the earlier ones");
		assert.equal(readFileSync(path.join(dir, "fresh.txt"), "utf8"), "fresh\n", "data written just before the snapshot is on the host");
		assert.equal(readFileSync(path.join(dir2, "vol2.txt"), "utf8"), "more\ne two\n", "the second mount's open file, written at offset 0");
		assert.match((await vm2.exec("cat", ["/tmp/e.out"])).stdout, /Stale file handle[\s\S]*write-failed/, "the file deleted outside: a clean error, not a hang or another file");
		assert.equal((await vm2.exec("cat", ["/tmp/ls.out"])).stdout, "in-d.txt\n", "the working directory on the mount lists");
		assert.equal((await vm2.exec("cat", ["/tmp/edited.out"])).stdout, "after the edit, and longer\n", "a read returns the current data");
		const r = await vm2.exec("sh", ["-c", "cat /mnt/h/outside.txt; echo new > /mnt/h/new.txt; ls /mnt/h /mnt/v"]);
		assert.match(r.stdout, /^made outside\n/);
		assert.match(r.stdout, /new\.txt/);
		assert.equal(readFileSync(path.join(dir, "new.txt"), "utf8"), "new\n");
		vm2.write("poweroff\n");
		assert.equal((await vm2.exited).code, 0);
	});

	test("worker mode: a plain snapshot() with host file systems leaves the machine running, and the snapshot restores; a 9p request in flight rejects it, and it works once the request is answered",
		{ skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, async (t) => {
		const dir = mkdtempSync(path.join(tmpdir(), "unkernel-api-"));
		t.after(() => rmSync(dir, { recursive: true, force: true }));
		writeFileSync(path.join(dir, "slow.txt"), "slow data\n");
		writeFileSync(path.join(dir, "log.txt"), "");
		// A file system whose reads of slow.txt wait until the test lets them go.
		const inner = nodeFs(dir);
		let release!: () => void;
		let gate: Promise<void> | undefined;
		let reading = false;
		const fs: typeof inner = new Proxy(inner, {
			get(target, prop, recv) {
				const v = Reflect.get(target, prop, recv);
				if (prop !== "open" || typeof v !== "function") return v;
				return async (p: string, flags: unknown) => {
					const f = await (v as Function).call(target, p, flags);
					if (p !== "/slow.txt") return f;
					return new Proxy(f, {
						get(ft, fp, fr) {
							const fv = Reflect.get(ft, fp, fr);
							if (fp !== "read" || typeof fv !== "function") return typeof fv === "function" ? fv.bind(ft) : fv;
							return async (...args: unknown[]) => {
								reading = true;
								await gate;
								return fv.apply(ft, args);
							};
						},
					});
				};
			},
		});
		const vm = await boot(t, { worker: true, log: () => {}, mounts: { "/mnt/h": fs } });
		assert.ok(vm instanceof sdk.WorkerKernel);
		const a = screen(vm);
		await a.waitFor(PROMPT);
		await vm.exec("true");
		// In flight: a guest process waits for a read the host holds back.
		gate = new Promise<void>((r) => (release = r));
		vm.write("(cat /mnt/h/slow.txt > /tmp/slow.out; echo slow-done > /tmp/slow.done) & echo bg-started\n");
		await a.waitFor(/bg-started/);
		for (let i = 0; !reading; i++) {
			if (i > 200) assert.fail("the read never reached the host");
			await new Promise((r) => setTimeout(r, 25));
		}
		// A busy snapshot point, as inline: a plain Error, not the SnapshotCommitError of a caller's commit.
		await assert.rejects(vm.snapshot(), (e: unknown) => e instanceof Error && !(e instanceof sdk.SnapshotCommitError)
			&& /^snapshot: (.*did not park|host file systems: )/.test(e.message));
		release();
		for (let i = 0; (await vm.exec("sh", ["-c", "cat /tmp/slow.done 2>/dev/null; true"])).stdout !== "slow-done\n"; i++) {
			if (i > 100) assert.fail("the held-back read did not finish");
			await new Promise((r) => setTimeout(r, 50));
		}
		// Not stopped: the machine runs on after the snapshot, on the same mount. The exec()s above may leave vsock packets in flight: try again.
		let snap: Awaited<ReturnType<typeof vm.snapshot>> | undefined;
		for (let i = 0; !snap; i++) {
			try {
				snap = sdk.decodeSnapshot(sdk.encodeSnapshot(await vm.snapshot()));
			} catch (e) {
				if (i >= 20 || !/host file system|in flight/.test((e as Error).message)) throw e;
			}
		}
		assert.equal(await Promise.race([vm.exited.then(() => "exited"), new Promise((r) => setTimeout(r, 100, "running"))]), "running", "the kernel runs on");
		assert.equal((await vm.exec("sh", ["-c", "echo on >> /mnt/h/log.txt; cat /tmp/slow.out"])).stdout, "slow data\n");
		assert.equal(readFileSync(path.join(dir, "log.txt"), "utf8"), "on\n");
		assert.deepEqual(snap.devices.vsock?.mounts?.mounts.map((m) => m.path), ["/mnt/h"]);
		await vm.stop({ reason: "test" });

		const vm2 = await boot(t, { worker: true, log: () => {}, restore: snap, mounts: { "/mnt/h": nodeFs(dir) } });
		assert.equal((await vm2.exec("sh", ["-c", "echo again >> /mnt/h/log.txt; cat /mnt/h/log.txt"])).stdout, "on\nagain\n");
		vm2.write("poweroff\n");
		assert.equal((await vm2.exited).code, 0);
	});

	const guest9p = async (vm: { exec: InstanceType<typeof sdk.KernelInstance>["exec"] }) => (await vm.exec("sh", ["-c", "grep ' 9p ' /proc/mounts | cut -d' ' -f2"])).stdout.trim();

	test("mount() during a snapshot whose point is busy waits for it; a second snapshot is refused meanwhile",
		{ skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, async (t) => {
		const vm = await boot(t, { log: () => {} });
		assert.ok(vm instanceof sdk.KernelInstance);
		await vm.exec("true");
		// Only the snapshot point asks the vsock device; busy, the guest runs on until the next try.
		const dev = vm.kernel.vsock;
		const blocker = dev.blocker.bind(dev);
		let asked = 0;
		dev.blocker = () => (++asked <= 5 ? "vsock packets" : blocker());
		t.after(() => { dev.blocker = blocker; });
		const saved = vm.snapshot();
		let settled = false;
		void saved.then(() => (settled = true), () => (settled = true));
		const fs = new MemoryFs({ "m.txt": "memory\n" });
		const getattr = fs.getattr.bind(fs);
		let early = false;
		fs.getattr = (...a) => { early ||= !settled; return getattr(...a); };
		const mounting = vm.mount("/mnt/m", fs);
		await assert.rejects(vm.mount("/mnt/m", fs), { code: "EBUSY" });
		await assert.rejects(vm.snapshot(), /^Error: snapshot: \/mnt\/m is being mounted$/);
		const snap = await saved;
		assert.ok(asked > 5, "the busy points were tried again");
		assert.equal(snap.devices.vsock?.mounts, undefined);
		await mounting;
		assert.equal(early, false, "the guest asked for the file system only after the snapshot");
		assert.equal((await vm.exec("cat", ["/mnt/m/m.txt"])).stdout, "memory\n");
		assert.deepEqual((await vm.snapshot()).devices.vsock?.mounts?.mounts.map((m) => m.path), ["/mnt/m"]);
	});

	test("worker mode: mount() during a plain snapshot() waits for it: the snapshot has no mount the guest would find dead",
		{ skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, async (t) => {
		const vm = await boot(t, { worker: true, log: () => {} });
		assert.ok(vm instanceof sdk.WorkerKernel);
		await vm.exec("true");
		const saved = vm.snapshot();
		const mounting = vm.mount("/mnt/m", new MemoryFs({ "m.txt": "memory\n" }));
		assert.equal(vm.mounts.size, 0, "not started: the worker takes this snapshot as one without mounts");
		const snap = await saved;
		assert.equal(snap.devices.vsock?.mounts, undefined);
		await mounting;
		assert.equal((await vm.exec("cat", ["/mnt/m/m.txt"])).stdout, "memory\n");
		await vm.stop({ reason: "test" });
		const vm2 = await boot(t, { worker: true, log: () => {}, restore: snap });
		assert.ok(vm2 instanceof sdk.WorkerKernel);
		assert.equal(await guest9p(vm2), "");
		await vm2.stop({ reason: "test" });
	});

	for (const worker of [false, true]) {
		test(`mount() during a snapshot that is held or stops the kernel (${worker ? "worker" : "inline"}): ETIMEDOUT, ECONNABORTED, and none is left half done`,
			{ skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, async (t) => {
			const vm = await boot(t, { worker, log: () => {} });
			assert.ok(vm instanceof sdk.KernelInstance || vm instanceof sdk.WorkerKernel);
			await vm.exec("true");
			const fs = () => new MemoryFs({ "m.txt": "memory\n" });
			let go!: () => void;
			const release = new Promise<void>((r) => (go = r));
			const held = vm.snapshot({ commit: () => {}, hold: async () => { await release; return "continue" as const; } });
			await assert.rejects(vm.mount("/mnt/m", fs(), { timeout: 100 }), { code: "ETIMEDOUT" });
			assert.equal(vm.mounts.size, 0);
			const later = vm.mount("/mnt/m", fs());
			go();
			await held;
			await later;
			assert.equal(await guest9p(vm), "/mnt/m");
			const stopped = vm.snapshot({ stop: true });
			await assert.rejects(vm.mount("/mnt/n", fs()), { code: "ECONNABORTED" });
			assert.deepEqual((await stopped).devices.vsock?.mounts?.mounts.map((m) => m.path), ["/mnt/m"]);
			assert.equal((await vm.exited).kind, "stopped");
		});
	}

	test("worker mode: snapshot({ commit }) with a host file system mounted is not failed by packets the host sends on other connections",
		{ skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, async (t) => {
		const mounts = () => ({ "/mnt/m": new MemoryFs({ "m.txt": "memory\n" }) });
		const vm = await boot(t, { worker: true, log: () => {}, mounts: mounts() });
		assert.ok(vm instanceof sdk.WorkerKernel);
		await vm.exec("true"); // createKernel's mounts are done
		// A steady stream to a program's stdin: packets for the guest on a connection the restore resets.
		const p = await vm.spawn("sh", ["-c", "cat > /dev/null"], { pty: false });
		const w = p.stdin.getWriter();
		let streaming = true;
		const stream = (async () => {
			while (streaming) {
				await w.write("x".repeat(64));
				await new Promise((r) => setImmediate(r));
			}
		})().catch(() => {});
		await new Promise((r) => setTimeout(r, 200));
		// The snapshot point itself is busy while a packet waits in the kernel's queue (as inline): try again.
		// The commit must not fail over the stream (it did on every try, "N vsock packets are on the way").
		let snap: Awaited<ReturnType<typeof vm.snapshot>> | undefined;
		for (let i = 0; !snap; i++) {
			try {
				await vm.snapshot({ commit: (s) => { snap = sdk.decodeSnapshot(sdk.encodeSnapshot(s)); } });
			} catch (e) {
				if (e instanceof sdk.SnapshotCommitError || !/vsock packets in flight/.test((e as Error).message) || i >= 50) throw e;
				await new Promise((r) => setTimeout(r, 10));
			}
		}
		streaming = false;
		assert.equal((await vm.exited).kind, "stopped");
		await stream;
		assert.deepEqual(snap.devices.vsock?.mounts?.mounts.map((m) => m.path), ["/mnt/m"]);

		const vm2 = await boot(t, { worker: true, log: () => {}, restore: snap, mounts: mounts() });
		assert.ok(vm2 instanceof sdk.WorkerKernel);
		assert.equal((await vm2.exec("cat", ["/mnt/m/m.txt"])).stdout, "memory\n");
		await vm2.stop({ reason: "test" });
	});

	test("snapshot() with a data disk: resumes with the saved and the unsaved writes; refused once the disk changed", async (t) => {
		const dir = mkdtempSync(path.join(tmpdir(), "unkernel-api-"));
		t.after(() => rmSync(dir, { recursive: true, force: true }));
		const module = await compileTestKernel();
		const file = path.join(dir, "data.img");
		await createImageFromKwsparse(file, bundledBoot(module).datadisk!);
		const open: Array<InstanceType<typeof FileDisk>> = [];
		t.after(() => { for (const d of open) try { d.close(); } catch {} });
		const disk = () => { const d = new FileDisk(file); open.push(d); return d; };

		const vm = await boot(t, { kernel: module, vsock: false, disks: [disk()], log: () => {} });
		assert.ok(vm instanceof sdk.KernelInstance);
		const a = screen(vm);
		await a.waitFor(PROMPT);
		await assert.rejects(vm.snapshot({ forkDisks: true, stop: true }), /disk wda: forkable snapshots require an in-memory CowDisk/);
		// /data/synced reaches the disk; /data/dirty stays in the page cache (writeback and commits slowed down).
		vm.write("echo 360000 > /proc/sys/vm/dirty_expire_centisecs; echo 360000 > /proc/sys/vm/dirty_writeback_centisecs; " +
			"echo synced-1 > /data/synced; sync; mount -o remount,commit=600 /data; echo dirty-2 > /data/dirty; echo ready-$((6*7))\n");
		await a.waitFor(/ready-42/);
		const snap = sdk.decodeSnapshot(sdk.encodeSnapshot(await vm.snapshot({ stop: true })));
		assert.equal((await vm.exited).kind, "stopped", "stop: true stops the kernel after the copy");
		assert.equal(snap.disks.length, 1);
		assert.equal(snap.disks[0]!.name, file);
		assert.ok(existsSync(`${file}.kwsnap`), "the generation sidecar");

		await assert.rejects(boot(t, { kernel: module, vsock: false, restore: snap, log: () => {} }), /disk wda \(.*\) is missing/);
		const vm2 = await boot(t, { kernel: module, vsock: false, restore: snap, disks: [disk()], log: () => {} });
		assert.ok(vm2 instanceof sdk.KernelInstance);
		const b = screen(vm2);
		vm2.write("echo got-$(cat /data/synced)-$(cat /data/dirty)\n");
		await b.waitFor(/got-synced-1-dirty-2/);
		// Saved while it runs on: the next write to the disk makes this snapshot unrestorable.
		const snap2 = await vm2.snapshot();
		vm2.write("sync; echo after > /data/after; sync; echo wrote-$((6*7))\n"); // not the typed line's echo
		await b.waitFor(/wrote-42/);
		await vm2.stop({ reason: "test" });
		await assert.rejects(boot(t, { kernel: module, vsock: false, restore: snap2, disks: [disk()], log: () => {} }),
			/snapshot: disk wda \(.*data\.img\) was written after the snapshot \(generation \d+, the snapshot has \d+\)/);
		await assert.rejects(boot(t, { kernel: module, vsock: false, restore: snap, disks: [disk()], log: () => {} }), /was written after the snapshot/);
	});

	for (const { worker, name } of MODES) test(`snapshot({ forkDisks }) restores three independent data disks (${name})`,
		{ skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, async (t) => {
		const dir = mkdtempSync(path.join(tmpdir(), "unkernel-fork-"));
		t.after(() => rmSync(dir, { recursive: true, force: true }));
		const kernel = await compileTestKernel();
		const file = path.join(dir, "data.img");
		await createImageFromKwsparse(file, bundledBoot(kernel).datadisk!);
		const options: BootOptions = { kernel, worker, memoryMiB: 256, disks: [{ kind: "file", path: file, snapshot: true }], log: () => {} };
		const source = await boot(t, options);
		const put = async (vm: Instance, marker: string) => {
			assert.equal((await vm.exec("sh", ["-c", "echo \"$1\" > /data/fork-marker && sync", "sh", marker])).exitCode, 0);
		};
		const get = async (vm: Instance) => (await vm.exec("cat", ["/data/fork-marker"])).stdout;
		await put(source, "template");
		let captured: Awaited<ReturnType<Instance["snapshot"]>>;
		for (let attempt = 0; ; attempt++) {
			try {
				captured = await source.snapshot({ forkDisks: true, dropCaches: true });
				break;
			} catch (e) {
				// The exec response can arrive before the last vsock packets drain.
				if (attempt >= 9 || !/vsock packets in flight/.test(String(e))) throw e;
				await new Promise((r) => setTimeout(r, 20));
			}
		}
		const snap = sdk.decodeSnapshot(sdk.encodeSnapshot(captured));
		await put(source, "source");
		const [first, second] = await Promise.all([
			boot(t, { ...options, restore: snap }), boot(t, { ...options, restore: snap }),
		]);
		assert.deepEqual(await Promise.all([get(first), get(second)]), ["template\n", "template\n"]);
		await Promise.all([put(first, "first"), put(second, "second")]);
		const third = await boot(t, { ...options, restore: snap });
		assert.deepEqual(await Promise.all([get(source), get(first), get(second), get(third)]), ["source\n", "first\n", "second\n", "template\n"]);
		if (worker) return;
		// A CowDisk the caller opened and passed in is the disk the restore writes to (not a copy).
		const own = await sdk.openDisk(file, { snapshot: true });
		assert.ok(own instanceof sdk.CowDisk);
		const overlay = snap.disks[0]!.overlay!;
		const fourth = await boot(t, { ...options, disks: [own], restore: snap });
		assert.equal(await get(fourth), "template\n");
		await put(fourth, "fourth");
		assert.ok([...own.mem].some(([b, v]) => v !== overlay.get(b)), "the guest's write reached the caller's disk");
	});

	test("worker mode: snapshot() in the worker, resumed inline and in a worker (a 2 GiB memory is shared, not detached; transferRestore drops the caller's view)", async (t) => {
		const vm = await boot(t, { worker: true, vsock: false, log: () => {} });
		assert.ok(vm instanceof sdk.WorkerKernel);
		const a = screen(vm);
		await a.waitFor(PROMPT);
		vm.write("X=w-kept; echo saved-$X\n");
		await a.waitFor(/saved-w-kept/);
		const snap = await vm.snapshot({ stop: true });
		assert.equal((await vm.exited).kind, "stopped");
		assert.equal(snap.memory.byteLength, 2048 * 1048576, "the memory came across");
		assert.ok(snap.memory.buffer instanceof SharedArrayBuffer, "a memory of 2 GiB is shared (Chrome posts no plain ArrayBuffer that large)");

		const vm2 = await boot(t, { vsock: false, restore: snap, log: () => {} });
		assert.ok(vm2 instanceof sdk.KernelInstance);
		const b = screen(vm2);
		vm2.write("echo inline-$X\n");
		await b.waitFor(/inline-w-kept/);
		await vm2.stop({ reason: "test" });

		const shared = snap.memory;
		const vm3 = await boot(t, { worker: true, vsock: false, restore: snap, transferRestore: true, log: () => {} });
		assert.equal(shared.byteLength, 2048 * 1048576, "a shared memory is posted as it is");
		assert.equal(snap.memory.byteLength, 0, "transferRestore gives up the caller's view of it, as of a transferred one");
		const c = screen(vm3);
		vm3.write("echo worker-$X\n");
		await c.waitFor(/worker-w-kept/);
		vm3.write("poweroff\n");
		assert.equal((await vm3.exited).code, 0);
		await assert.rejects(boot(t, { vsock: false, restore: snap, log: () => {} }), /snapshot: its memory is empty \(transferRestore gave it to an earlier restore\)/);
	});

	test("worker mode: transferRestore detaches a memory under 2 GiB", async (t) => {
		const vm = await boot(t, { worker: true, vsock: false, memoryMiB: 512, log: () => {} });
		await screen(vm).waitFor(PROMPT);
		const snap = await vm.snapshot({ stop: true });
		assert.ok(snap.memory.buffer instanceof ArrayBuffer && snap.memory.byteLength === 512 * 1048576, "a plain memory came across");
		const vm2 = await boot(t, { worker: true, vsock: false, restore: snap, transferRestore: true, log: () => {} });
		assert.equal(snap.memory.byteLength, 0, "transferRestore handed the buffer over");
		const b = screen(vm2);
		vm2.write("echo back-$((6*7))\n");
		await b.waitFor(/back-42/);
		vm2.write("poweroff\n");
		assert.equal((await vm2.exited).code, 0);
		await assert.rejects(boot(t, { worker: true, vsock: false, restore: snap, transferRestore: true, log: () => {} }), /snapshot: its memory is empty/);
	});

	// The restored kernel has its own copy (docs/1.sdk/14.snapshots.md): one the caller dropped must not stay held.
	test("a snapshot restored inline or in a worker is left to the garbage collector once createKernel() resolved", async (t) => {
		setFlagsFromString("--expose-gc");
		const gc = runInNewContext("gc") as () => void;
		const vm = await boot(t, { vsock: false, memoryMiB: 512, log: () => {} });
		await screen(vm).waitFor(PROMPT);
		const saved = sdk.encodeSnapshot(await vm.snapshot({ stop: true }));
		for (const worker of [false, true]) {
			const [vm2, memory] = await (async () => {
				const snap = sdk.decodeSnapshot(saved);
				return [await boot(t, { worker, vsock: false, restore: snap, log: () => {} }), new WeakRef(snap.memory)] as const;
			})();
			const b = screen(vm2);
			vm2.write("echo back-$((6*7))\n");
			await b.waitFor(/back-42/);
			for (let i = 0; i < 50 && memory.deref(); i++) {
				await new Promise((r) => setTimeout(r, 20));
				gc();
			}
			// (a boolean: a failure that carried the 512 MiB buffer would not survive its report)
			assert.ok(memory.deref() === undefined, `${worker ? "worker mode" : "inline"}: the restored snapshot's memory is still reachable`);
			await vm2.stop({ reason: "test over" });
		}
	});

	test("worker mode: snapshot() with a data disk, resumed in a worker and saved again, then inline; refused once the disk changed", async (t) => {
		const dir = mkdtempSync(path.join(tmpdir(), "unkernel-api-"));
		t.after(() => rmSync(dir, { recursive: true, force: true }));
		const module = await compileTestKernel();
		const file = path.join(dir, "data.img");
		await createImageFromKwsparse(file, bundledBoot(module).datadisk!);
		const spec = { kind: "file", path: file } as const;

		const vm = await boot(t, { worker: true, kernel: module, vsock: false, disks: [spec], log: () => {} });
		const a = screen(vm);
		await a.waitFor(PROMPT);
		vm.write("echo one > /data/one; echo ready-$((6*7))\n");
		await a.waitFor(/ready-42/);
		const snapA = await vm.snapshot({ stop: true });
		assert.equal((await vm.exited).kind, "stopped");
		assert.equal(snapA.disks[0]?.name, file);

		const vm2 = await boot(t, { worker: true, kernel: module, vsock: false, disks: [spec], restore: snapA, log: () => {} });
		assert.equal(snapA.memory.byteLength, 2048 * 1048576, "copied, not transferred, by default");
		const b = screen(vm2);
		vm2.write("echo two > /data/two; echo got-$(cat /data/one)\n");
		await b.waitFor(/got-one/);
		const snapB = await vm2.snapshot({ stop: true });
		await vm2.exited;

		const vm3 = await boot(t, { kernel: module, vsock: false, disks: [new FileDisk(file)], restore: snapB, log: () => {} });
		const c = screen(vm3);
		// vm2's write was still in the page cache (snapB): written back only now, which changes the disk.
		vm3.write("echo both-$(cat /data/one)-$(cat /data/two); sync; echo synced-$((6*7))\n");
		await c.waitFor(/both-one-two[\s\S]*synced-42/);
		await vm3.stop({ reason: "test" });
		await assert.rejects(boot(t, { worker: true, kernel: module, vsock: false, disks: [spec], restore: snapA, log: () => {} }),
			/snapshot: disk wda \(.*data\.img\) was written after the snapshot/);
	});

	/** A shell command's output on the console, between markers of its own. */
	const shell = (vm: Instance, a: ReturnType<typeof screen>) => {
		let n = 0;
		return async (cmd: string, ms?: number): Promise<string> => {
			const tag = `Q${++n}x${Math.floor(Math.random() * 1e6)}`;
			const from = a.s.text.length;
			vm.write(`echo ${tag}-B; ${cmd}; echo ${tag}-E\n`);
			const re = new RegExp(`\\n${tag}-B\\r?\\n([\\s\\S]*?)${tag}-E\\r?\\n`);
			await a.waitFor(re, from, ms);
			return re.exec(a.s.text.slice(from))![1]!.replace(/\r/g, "");
		};
	};

	for (const { worker, name } of MODES) test(`snapshot({ commit }) with a data disk (${name}): a rejected, a throwing and a timed-out commit leave the machine running (its tasks, clocks and disk); a committed one stops it, and it restores`, async (t) => {
		const dir = mkdtempSync(path.join(tmpdir(), "unkernel-api-"));
		t.after(() => rmSync(dir, { recursive: true, force: true }));
		const module = await compileTestKernel();
		const file = path.join(dir, "data.img");
		await createImageFromKwsparse(file, bundledBoot(module).datadisk!);
		const open: Array<InstanceType<typeof FileDisk>> = [];
		t.after(() => { for (const d of open) try { d.close(); } catch {} });
		const disk = () => {
			if (worker) return { kind: "file", path: file } as const;
			const d = new FileDisk(file);
			open.push(d);
			return d;
		};
		const vm = await boot(t, { worker, kernel: module, vsock: false, disks: [disk()], log: () => {} } as BootOptions);
		const a = screen(vm), sh = shell(vm, a);
		await a.waitFor(PROMPT);
		await sh("X=kept; (i=0; while :; do i=$((i+1)); echo $i > /tmp/n; usleep 20000; done) & echo one > /data/one; sync");
		const counter = () => readCounter(() => sh("cat /tmp/n"));
		const uptime = async () => Number((await sh("cut -d' ' -f1 /proc/uptime")).trim());
		const runsOn = async (what: string) => {
			const n = await counter();
			await new Promise((r) => setTimeout(r, 300));
			assert.ok(await counter() > n, `the background task counts on after ${what}`);
		};

		// Rejected: the commit got the whole snapshot while the kernel waited; a second snapshot is refused meanwhile.
		let held: import("../js/node.ts").KernelSnapshot | undefined;
		let second: Promise<unknown> | undefined;
		const e1 = await vm.snapshot({ commit: (s) => {
			held = s;
			second = vm.snapshot().then(() => "taken", (e: Error) => e.message);
			return new Promise((_, reject) => setTimeout(() => reject(new Error("no room")), 200));
		} }).catch((e: unknown) => e);
		assert.ok(e1 instanceof sdk.SnapshotCommitError && /no room/.test(e1.message) && /runs on/.test(e1.message) && !e1.timedOut, String(e1));
		assert.equal(held?.memory.byteLength, 2048 * 1048576, "the commit got the snapshot");
		assert.match(String(await second), /one is in progress/);
		await runsOn("a rejected commit");

		// Throwing at once.
		const e2 = await vm.snapshot({ commit: () => { throw new Error("thrown"); } }).catch((e: unknown) => e);
		assert.ok(e2 instanceof sdk.SnapshotCommitError && /thrown/.test(e2.message), String(e2));

		// Timed out: the signal aborts, the guest's monotonic clock jumped by the wait, its wall clock is the host's.
		let aborted = false;
		// The host's interval starts before the guest's first read: a late answer to it must not shorten the interval.
		const h1 = performance.now(), u1 = await uptime();
		const e3 = await vm.snapshot({ commitTimeoutMs: 1500, commit: (_s, signal) => new Promise(() => signal.addEventListener("abort", () => { aborted = true; })) })
			.catch((e: unknown) => e);
		const u2 = await uptime(), h2 = performance.now();
		assert.ok(e3 instanceof sdk.SnapshotCommitError && e3.timedOut && aborted, String(e3));
		assert.ok(u2 - u1 >= 1.4 && u2 - u1 <= (h2 - h1) / 1000 + 0.5, `guest uptime ${(u2 - u1).toFixed(2)} s over ${((h2 - h1) / 1000).toFixed(2)} s on the host, a 1.5 s wait in it`);
		const skew = Number((await sh("date +%s")).trim()) - Date.now() / 1000;
		assert.ok(Math.abs(skew) < 3, `guest wall clock off by ${skew.toFixed(1)} s`);
		await runsOn("a timed-out commit");
		assert.equal((await sh(`dmesg | grep -cE '${KERNEL_TROUBLE}'; true`)).trim(), "0", await sh("dmesg | tail -30"));

		// The disk after the failures: written on, so the held snapshot can no longer resume with it (below).
		await sh("echo two > /data/two; sync");
		let bytes: Uint8Array | undefined;
		const snap = await vm.snapshot({ commit: (s) => { bytes = sdk.encodeSnapshot(s); } });
		assert.equal((await vm.exited).kind, "stopped", "stopped once committed");
		assert.equal(snap.memory.byteLength, 2048 * 1048576);

		const vm2 = await boot(t, { worker, kernel: module, vsock: false, disks: [disk()], restore: sdk.decodeSnapshot(bytes!), log: () => {} } as BootOptions);
		const b = screen(vm2), sh2 = shell(vm2, b);
		assert.equal((await sh2("echo got-$X-$(cat /data/one)-$(cat /data/two)")).trim(), "got-kept-one-two");
		const counter2 = () => readCounter(() => sh2("cat /tmp/n"));
		const n = await counter2();
		await new Promise((r) => setTimeout(r, 300));
		assert.ok(await counter2() > n, "the background task counts on after the restore");
		await vm2.stop({ reason: "test" });
		await assert.rejects(boot(t, { worker, kernel: module, vsock: false, disks: [disk()], restore: held!, log: () => {} } as BootOptions), /was written after the snapshot/);
	});

	/**
	 * snapshot({ commit, hold }) (the page's suspend in the background): a
	 * machine with an ext4 data disk, a background counter, a detachable and a
	 * plain terminal session, its snapshot committed (encoded, as the page
	 * stores it) and the kernel held at its snapshot point. UNKERNEL_TEST_HOLD_MS
	 * sets how long the hold of the "continue" test lasts (default 3 s).
	 */
	const holdMs = Number(process.env.UNKERNEL_TEST_HOLD_MS) || 3000;
	const heldMachine = async (t: { after(fn: () => unknown): void }, worker: boolean) => {
		const dir = mkdtempSync(path.join(tmpdir(), "unkernel-api-"));
		t.after(() => rmSync(dir, { recursive: true, force: true }));
		const module = await compileTestKernel();
		const file = path.join(dir, "data.img");
		await createImageFromKwsparse(file, bundledBoot(module).datadisk!);
		const open: Array<InstanceType<typeof FileDisk>> = [];
		t.after(() => { for (const d of open) try { d.close(); } catch {} });
		const disk = () => {
			if (worker) return { kind: "file", path: file } as const;
			const d = new FileDisk(file);
			open.push(d);
			return d;
		};
		const vm = await boot(t, { worker, kernel: module, disks: [disk()], log: () => {} } as BootOptions);
		const a = screen(vm), sh = shell(vm, a);
		await a.waitFor(PROMPT);
		assert.match(await sh("grep ' /data ' /proc/mounts"), / ext4 /);
		await sh("X=kept; (i=0; while :; do i=$((i+1)); echo $i > /tmp/n; usleep 20000; done) & echo one > /data/one; sync");
		const d = await vm.spawn(undefined, [], { cols: 80, rows: 24, detachable: true });
		const p = await vm.spawn(undefined, [], { cols: 80, rows: 24 });
		const sd = termScreen(d), sp = termScreen(p);
		await d.write("Y=det; echo d-ready-$((2+2))\n");
		await p.write("Z=plain; echo p-ready-$((3+3))\n");
		await Promise.all([sd.waitFor(/d-ready-4/), sp.waitFor(/p-ready-6/)]);
		const counter = () => readCounter(() => sh("cat /tmp/n"));
		const alive = async (pid: number) => (await sh(`[ -d /proc/${pid} ] && echo yes || echo no`)).trim() === "yes";
		// snapshot() refuses while vsock packets are in flight (kwtty's last output may still be); the guest goes on.
		const quietly = async (opts: NonNullable<Parameters<Instance["snapshot"]>[0]>) => {
			for (let i = 0; ; i++) {
				try {
					return await vm.snapshot(opts);
				} catch (e) {
					if (i >= 40 || !/in flight/.test(String((e as Error)?.message))) throw e;
					await new Promise((done) => setTimeout(done, 50));
				}
			}
		};
		return { vm, module, disk, a, sh, d, p, sd, sp, counter, alive, quietly };
	};

	for (const { worker, name } of MODES) test(`snapshot({ commit, hold }) with a data disk, held, then continued (${name}): the same machine runs on (tasks, a detachable and a plain terminal session, input queued meanwhile), its clocks moved on as designed without kernel warnings, sync() and a second snapshot answer during the hold, the disk is written after it, and a later snapshot restores`,
		{ skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, async (t) => {
		const m = await heldMachine(t, worker);
		const { vm, sh, d, p, sd, sp } = m;
		// Inline: a wall clock of the test's own, which runs `lagMs` ahead while held (a device that slept for 6 h).
		const kernel = vm instanceof sdk.KernelInstance ? vm.kernel : undefined;
		const lagMs = kernel ? 6 * 3600e3 : 0;
		let wallAhead = 0;
		if (kernel) kernel.wallClock = () => Date.now() + wallAhead;
		await sh("echo kw-hold-mark > /dev/kmsg");
		// h0 and h2 are taken outside the guest's two reads (the upper bound), h1 and heldS's end between them (the lower one).
		const h0 = performance.now(), u1 = Number((await sh("cut -d' ' -f1 /proc/uptime")).trim()), h1 = performance.now();
		const n1 = await m.counter();
		let bytes: Uint8Array | undefined, during: { sync?: boolean; syncMs?: number; second?: string } = {};
		const snap = await m.quietly({
			commit: (s) => { bytes = sdk.encodeSnapshot(s); },
			hold: async (s, signal) => {
				assert.ok(s.ttys?.some((x) => x.id === d.sessionId), "the detachable session is in the snapshot");
				const t0 = performance.now();
				during.sync = await vm.sync();
				during.syncMs = performance.now() - t0;
				during.second = await vm.snapshot().then(() => "taken", (e: Error) => e.message);
				vm.write("echo typed-$((40+2))\n"); // queued until it runs on
				await d.write("echo det-typed-$((50+5))\n");
				await new Promise((r) => setTimeout(r, holdMs));
				wallAhead = lagMs;
				assert.equal(signal.aborted, false);
				return "continue" as const;
			},
		});
		const heldS = (performance.now() - h1) / 1000;
		assert.equal(snap.memory.byteLength, 2048 * 1048576, "resolved with the snapshot");
		// True, and not through the kernel (held, it would not flush: false after sync()'s 3 s).
		assert.ok(during.sync === true && during.syncMs! < 2500, `sync() during the hold: ${during.sync} after ${during.syncMs?.toFixed(0)} ms`);
		assert.match(String(during.second), /one is in progress/);
		await m.a.waitFor(/typed-42/);
		await sd.waitFor(/det-typed-55/);
		// The same machine: its tasks count on, both sessions are the same shells (no hangup), with their variables.
		const n2 = await m.counter();
		await new Promise((r) => setTimeout(r, 300));
		assert.ok(n2 >= n1 && await m.counter() > n2, "the background task counts on");
		assert.ok(await m.alive(d.pid) && await m.alive(p.pid), "both sessions' shells are alive");
		await d.write("echo det-$Y-$((1+1))\n");
		await p.write("echo plain-$Z-$((2+1))\n");
		await Promise.all([sd.waitFor(/det-det-2/), sp.waitFor(/plain-plain-3/)]);
		assert.equal((await sh("echo $X")).trim(), "kept");
		// Clocks: the monotonic clock moved on by the hold (and, inline, by the wall clock's lag); the wall clock is the host's.
		const u2 = Number((await sh("cut -d' ' -f1 /proc/uptime")).trim()), h2 = performance.now();
		const span = (h2 - h0) / 1000 + lagMs / 1000;
		assert.ok(u2 - u1 >= heldS - 1 + lagMs / 1000 && u2 - u1 <= span + 1, `guest uptime +${(u2 - u1).toFixed(1)} s over ${((h2 - h0) / 1000).toFixed(1)} s held ${heldS.toFixed(1)} s, lag ${lagMs / 1000} s`);
		const skew = Number((await sh("date +%s")).trim()) - (Date.now() + lagMs) / 1000;
		assert.ok(Math.abs(skew) < 3, `guest wall clock off by ${skew.toFixed(1)} s`);
		// Timers that expired meanwhile have fired; RCU, NOHZ and the rest said nothing (an SMP stall would come within 21 s).
		await new Promise((r) => setTimeout(r, testCpus && testCpus > 1 ? 25000 : 2000));
		assert.equal((await sh(`dmesg | sed -n '/kw-hold-mark/,$p' | grep -cE '${KERNEL_TROUBLE}|clocksource|watchdog|hung|rcu'; true`)).trim(), "0", await sh("dmesg | tail -30"));
		assert.ok(await m.counter() > n2);
		// The disk: written after the hold (a new generation), so the held snapshot no longer resumes with it.
		assert.equal((await sh("echo two > /data/two; sync; cat /data/one /data/two")).trim().replace(/\s+/g, " "), "one two");
		await assert.rejects(boot(t, { worker, kernel: m.module, disks: [m.disk()], restore: sdk.decodeSnapshot(bytes!), log: () => {} } as BootOptions), /was written after the snapshot/);
		// A later suspend (commit and stop) restores, the detachable session reattached.
		let later: Uint8Array | undefined;
		await m.quietly({ commit: (s) => { later = sdk.encodeSnapshot(s); } });
		assert.equal((await vm.exited).kind, "stopped");
		const vm2 = await boot(t, { worker, kernel: m.module, disks: [m.disk()], restore: sdk.decodeSnapshot(later!), log: () => {} } as BootOptions);
		const re = await vm2.attach(d.sessionId!);
		assert.equal(re.pid, d.pid);
		const sr = termScreen(re);
		await re.write("echo again-$Y-$(cat /data/two)\n");
		await sr.waitFor(/again-det-two/);
		await vm2.stop({ reason: "test" });
	});

	for (const { worker, name } of MODES) test(`snapshot({ commit, hold }): held, then stopped, restores from the committed snapshot; held, then the kernel ended (the page killed), the committed snapshot restores in a new kernel; a failed commit holds nothing (${name})`,
		{ skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, async (t) => {
		// Stopped: the hold's "stop" (the page's cap, or Suspend by hand during the hold).
		const m = await heldMachine(t, worker);
		let bytes: Uint8Array | undefined;
		const snap = await m.quietly({ commit: (s) => { bytes = sdk.encodeSnapshot(s); }, hold: () => new Promise((r) => setTimeout(() => r("stop"), 500)) });
		assert.equal(snap.memory.byteLength, 2048 * 1048576);
		assert.equal((await m.vm.exited).reason, "stopped after a snapshot");
		const vm2 = await boot(t, { worker, kernel: m.module, disks: [m.disk()], restore: sdk.decodeSnapshot(bytes!), log: () => {} } as BootOptions);
		const re = await vm2.attach(m.d.sessionId!);
		const sr = termScreen(re);
		await re.write("echo back-$Y-$(cat /data/one)\n");
		await sr.waitFor(/back-det-one/);

		// A failed commit: no hold is asked for, and the machine runs on.
		const b2 = screen(vm2), sh2 = shell(vm2, b2);
		let asked = false;
		const e = await vm2.snapshot({ commit: () => { throw new Error("no room"); }, hold: () => { asked = true; return "stop"; } }).catch((x: unknown) => x);
		assert.ok(e instanceof sdk.SnapshotCommitError && /no room/.test(e.message), String(e));
		assert.equal(asked, false, "nothing held after a failed save");
		assert.equal((await sh2("echo runs-on-$((7*6))")).trim(), "runs-on-42");

		// Ended while held (the browser killed the page or its worker): the snapshot was committed and resolves;
		// the hold's signal aborts; a new kernel restores it (nothing ran after it, so the disk is as sealed).
		let signal: AbortSignal | undefined, bytes2: Uint8Array | undefined;
		const snap2P = vm2.snapshot({ commit: (s) => { bytes2 = sdk.encodeSnapshot(s); }, hold: (_s, sig) => { signal = sig; return new Promise(() => {}); } });
		for (let i = 0; !signal && i < 200; i++) await new Promise((r) => setTimeout(r, 50));
		assert.ok(signal && !signal.aborted, "held");
		assert.equal(await vm2.sync(), true, "sync() during the hold");
		await vm2.stop({ reason: "the page went away" });
		const snap2 = await snap2P;
		assert.ok(snap2.memory.byteLength > 0 && signal.aborted, "resolved, the hold's signal aborted");
		const vm3 = await boot(t, { worker, kernel: m.module, disks: [m.disk()], restore: sdk.decodeSnapshot(bytes2!), log: () => {} } as BootOptions);
		const re3 = await vm3.attach(m.d.sessionId!);
		const s3 = termScreen(re3);
		await re3.write("echo third-$Y\n");
		await s3.waitFor(/third-det/);
		await vm3.stop({ reason: "test" });
	});

	/**
	 * A kernel worker on this thread (serveKernel() over a MessageChannel)
	 * with an extra disk kind: a file disk whose snapshot seal becomes
	 * durable only after `delayMs`, or fails.
	 */
	const inProcessWorker = async () => {
		const [{ serveKernel }, { createKernelOn }, { nodePlatform, nodeReadFile }, { nodeDevices }, { extendDevices }, { MessageChannel }] = await Promise.all([
			import("../js/core/worker-serve.ts"), import("../js/core/create-kernel.ts"), import("../js/node/platform.ts"),
			import("../js/node/devices.ts"), import("../js/core/devices.ts"), import("node:worker_threads")]);
		const devices = extendDevices(nodeDevices, { disks: { sealhook: (spec: { path: string; delayMs: number; fail?: boolean }) => {
			const d = new FileDisk(spec.path);
			const seal = d.snapshotSeal.bind(d);
			d.snapshotSeal = () => {
				const r = seal();
				return { state: r.state, done: r.done.then(() => new Promise<void>((ok, no) => setTimeout(() => (spec.fail ? no(new Error("the store went away")) : ok()), spec.delayMs))) };
			};
			return d;
		} } });
		const platform = { ...nodePlatform(new URL(`file://${kernelFile}`)), spawnWorker: () => {
			const { port1, port2 } = new MessageChannel();
			serveKernel({ post: (m, tr) => port2.postMessage(m, tr), listen: (h) => port2.on("message", h) }, { readFile: nodeReadFile(), devices });
			return {
				post: (m, tr) => port1.postMessage(m, tr),
				listen: (h) => port1.on("message", h.message),
				terminate: () => { port1.close(); port2.close(); },
			} satisfies import("../js/core/worker-protocol.ts").WorkerEndpoint;
		} };
		return (opts: BootOptions) => createKernelOn(platform, { ...opts, worker: true });
	};

	test("worker mode: a snapshot's result goes out before the exit its stop causes, also when a disk becomes durable only after the exit's 10 s wait for saves; with a commit, a disk that fails to become durable leaves the machine running",
		{ skip: !!process.env.UNKERNEL_DIST && "an in-process worker from the sources" }, async (t) => {
		const dir = mkdtempSync(path.join(tmpdir(), "unkernel-api-"));
		t.after(() => rmSync(dir, { recursive: true, force: true }));
		const module = await compileTestKernel();
		const create = await inProcessWorker();
		const image = async (name: string) => {
			const file = path.join(dir, name);
			await createImageFromKwsparse(file, bundledBoot(module).datadisk!);
			return file;
		};
		const slow = await image("slow.img"), failing = await image("failing.img");
		const vm = await create({ kernel: module, vsock: false, cpus: testCpus, disks: [{ kind: "sealhook", path: slow, delayMs: 11000 } as never], log: () => {} });
		t.after(() => vm.stop({ reason: "test cleanup" }));
		const vm2 = await create({ kernel: module, vsock: false, cpus: testCpus, disks: [{ kind: "sealhook", path: failing, delayMs: 100, fail: true } as never], log: () => {} });
		t.after(() => vm2.stop({ reason: "test cleanup" }));
		const a = screen(vm), b = screen(vm2), sh2 = shell(vm2, b);
		await Promise.all([a.waitFor(PROMPT), b.waitFor(PROMPT)]);

		const t0 = performance.now();
		const snap = await vm.snapshot({ stop: true });
		assert.ok(performance.now() - t0 >= 11000 && snap.memory.byteLength === 2048 * 1048576, "resolved once the disk was durable");
		assert.equal((await vm.exited).reason, "stopped after a snapshot");

		await sh2("echo before > /data/f; sync");
		const e = await vm2.snapshot({ commit: () => { throw new Error("must not be asked: the disk failed"); } }).catch((x: unknown) => x);
		assert.ok(e instanceof sdk.SnapshotCommitError && /saving a disk failed: the store went away/.test(e.message), String(e));
		assert.equal((await sh2("echo after > /data/g; sync; cat /data/f /data/g")).trim().replace(/\s+/g, " "), "before after");
	});

	test("awakeTimeout(): time a frozen thread spends asleep does not count", { skip: !!process.env.UNKERNEL_DIST && "an internal of the sources" }, async () => {
		const { awakeTimeout } = await import("../js/core/snapshot.ts");
		let fired = 0;
		const t0 = performance.now();
		awakeTimeout(() => { fired = performance.now() - t0; }, 200, 20);
		// Blocked (as a frozen page) for longer than the timeout: on waking, a plain timer would fire at once.
		Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 300);
		await new Promise((r) => setTimeout(r, 30));
		assert.equal(fired, 0, "not fired on waking");
		for (let i = 0; !fired && i < 100; i++) await new Promise((r) => setTimeout(r, 50)); // a busy test process delays the steps
		assert.ok(fired >= 400, `fired after ${fired.toFixed(0)} ms`);
	});

	test("SMP: snapshot() of a machine busy on every CPU (saved while running, repeatedly), restored with as many CPUs; every task continues, kwtest's SMP checks pass in it and across its own snapshot, restored again; another CPU count is refused",
		{ skip: !hasSmpPatch && "the kernel under test carries no SMP kernel" }, async (t) => {
		const cpus = testCpus && testCpus > 1 ? testCpus : 4;
		const vm = await boot(t, { cpus, vsock: false, log: () => {} });
		assert.equal(vm.stats().cpus, cpus);
		const a = screen(vm);
		await a.waitFor(PROMPT);
		const sh = shell(vm, a);
		// A counter per CPU and one more (busy in user mode), a pipe pair, and a reader blocked opening a fifo.
		// Each value replaces the file by a rename: a shell's read takes a byte at a time and could mix two values.
		await sh(`for i in $(seq 0 ${cpus}); do sh -c "n=0; while :; do n=\\$((n+1)); [ \\$((n % 50)) = 0 ] && echo \\$n > /tmp/c.$i.t && mv /tmp/c.$i.t /tmp/c.$i; done" & done; ` +
			"yes | sh -c 'n=0; while read l; do n=$((n+1)); [ $((n % 200)) = 0 ] && echo $n > /tmp/pipe.t && mv /tmp/pipe.t /tmp/pipe; done' & " +
			"mkfifo /tmp/ff; (read x < /tmp/ff; echo \"fifo-$x\" > /tmp/ffout) & sleep 0.5");
		// Wait until the counters' tasks have run on every CPU (field 39 of /proc/PID/stat).
		const onCpus = (s: (cmd: string) => Promise<string>) => s("for p in $(pgrep -f 'n % 50'); do cut -d' ' -f39 /proc/$p/stat; done | sort -un | tr '\\n' ' '")
			.then((o) => o.trim().split(/\s+/).filter(Boolean));
		const everyCpu = async (s: (cmd: string) => Promise<string>, label: string) => {
			for (let i = 0; ; i++) {
				const seen = await onCpus(s);
				if (seen.length >= cpus) return;
				if (i > 100) assert.fail(`${label}: the counters ran on CPUs ${seen.join(",")} only, of ${cpus} (online: ${(await s("cat /sys/devices/system/cpu/online")).trim()})`);
				await new Promise((r) => setTimeout(r, 100));
			}
		};
		await everyCpu(sh, "before");
		const counters = async (s: (cmd: string) => Promise<string>) => (await s(`for f in $(for i in $(seq 0 ${cpus}); do echo /tmp/c.$i; done) /tmp/pipe; do v=; while [ -z "$v" ]; do read v < $f; done; echo $v; done`)).trim().split(/\s+/).map(Number);
		const advanced = async (s: (cmd: string) => Promise<string>, label: string) => {
			const c0 = await counters(s);
			assert.equal(c0.length, cpus + 2, `${label}: ${c0}`);
			// A counter writes its file every 50 rounds (the pipe's every 200 lines): beside a loaded host one may
			// take longer than half a second.
			let c1 = c0;
			for (let i = 0; i < 20 && !c1.every((v, j) => v > c0[j]!); i++) {
				await new Promise((r) => setTimeout(r, 500));
				c1 = await counters(s);
			}
			assert.ok(c1.every((v, i) => v > c0[i]!), `${label}: every counter advances (${c0} -> ${c1})`);
		};
		await advanced(sh, "before");

		// Saved while running, three times: the machine goes on each time.
		for (let i = 0; i < 3; i++) {
			const s = await vm.snapshot();
			assert.equal(s.cpus, cpus);
			await advanced(sh, `after snapshot ${i + 1} without stop`);
		}
		// Across the last one also a sleeper (nanosleep).
		await sh("(u0=$(cut -d' ' -f1 /proc/uptime); sleep 3; echo \"$u0 $(cut -d' ' -f1 /proc/uptime)\" > /tmp/slept) & sleep 0.5");
		const snap = sdk.decodeSnapshot(sdk.encodeSnapshot(await vm.snapshot({ stop: true })));
		assert.equal(snap.cpus, cpus, "the encoding keeps the CPU count");
		assert.equal((await vm.exited).kind, "stopped");

		await assert.rejects(boot(t, { cpus: cpus - 1, vsock: false, restore: snap, log: () => {} }), new RegExp(`snapshot: the snapshot has ${cpus} CPUs, this machine has ${cpus - 1}`));
		// Without cpus a restore takes the snapshot's.
		const vm2 = await createKernel({ kernel: testKernel, vsock: false, restore: snap, log: () => {} });
		t.after(() => vm2.stop({ reason: "test cleanup" }));
		assert.equal(vm2.stats().cpus, cpus);
		const b = screen(vm2);
		const sh2 = shell(vm2, b);
		assert.equal((await sh2("nproc")).trim(), String(cpus));
		await advanced(sh2, "restored");
		await everyCpu(sh2, "restored");
		await sh2("echo hi > /tmp/ff");
		const done = async (s: (cmd: string, ms?: number) => Promise<string>, files: string, ok: (out: string) => boolean) => {
			for (let i = 0; ; i++) {
				const out = await s(`cat ${files} 2>/dev/null; true`, 30000);
				if (ok(out)) return out;
				if (i > 480) assert.fail(`not done after the restore: ${out}`);
				await new Promise((r) => setTimeout(r, 250));
			}
		};
		const slept = await done(sh2, "/tmp/ffout /tmp/slept", (o) => /fifo-hi/.test(o) && /^\d+\.\d+ \d+\.\d+$/m.test(o));
		const [u0, u1] = /^(\d+\.\d+) (\d+\.\d+)$/m.exec(slept)!.slice(1).map(Number) as [number, number];
		assert.ok(u1 - u0 >= 2.995 && u1 - u0 < 30, `the sleep across the snapshot took ${(u1 - u0).toFixed(2)} s of guest uptime`); // /proc/uptime has 2 decimals
		assert.equal((await sh2(`dmesg | grep -cE '${KERNEL_TROUBLE}'; true`)).trim(), "0", await sh2("dmesg | tail -30"));

		// kwtest's SMP checks in the restored machine (they need idle CPUs: the counters end), then across a
		// snapshot of it (threads on several CPUs: exclusives, futexes, moves; 5 s on 4 CPUs), restored again.
		// Where the threads ran and whether a woken or exec'd task moved race with the host's load (testing.md),
		// so those checks may fail under a busy test run, but only as placement misses (one CPU held none of the spread
		// threads at the midpoint; across the snapshot they may not run in their 2 s at all): no failed call (err 0),
		// every exec'd child exited with its CPU (abnormal 0), nothing read wrong (bad 0). Every count and every
		// other check must hold.
		const smpOk = (out: string) => out.split("\n").filter((l) => l.startsWith("FAIL")).every((l) =>
			new RegExp(`^FAIL move: spread: ${2 * cpus} threads started on CPU 0 ran on CPUs (0x)?[0-9a-f]+, [0-9/]+ per CPU after 1\\.2 s, \\d+ CPU changes in \\d+ fphot rounds \\(0 bad\\)$`).test(l) ||
			/^FAIL move: a thread woken in read\(\) on a CPU a busy thread keeps: .*\(\d+ away, 0 bad, err 0\)/.test(l) ||
			/^FAIL move: exec beside a busy thread on CPU 0: \d+ of \d+ new images started on another CPU \([0-9+]+; err 0, abnormal 0, bad 0\)$/.test(l) ||
			/^FAIL smp: .* atomic add (\d+), cas (\d+), mutex (\d+) \(want \1, \2, \3\)$/.test(l));
		await sh2("pkill -f 'n % 50'; pkill yes; sleep 0.5");
		// A release bundle (KW_RELEASE=1, the release's package test) has no kwtest: only base-test.cpio does.
		const hasKwtest = (await sh2("command -v kwtest >/dev/null && echo yes; true")).trim() === "yes";
		if (hasKwtest) {
			const smpRun = await sh2("kwtest smp 2>&1 | grep -v '^ok'", 240000);
			assert.ok(/kwtest: \d+ failure\(s\)/.test(smpRun) && smpOk(smpRun), smpRun);
			await sh2("(kwtest smp > /tmp/smp.log 2>&1; echo $? > /tmp/smp.rc) & sleep 1");
		} else t.diagnostic("the bundle's initramfs has no kwtest: snapshotted again without its SMP checks");
		const snap2 = await vm2.snapshot({ stop: true });
		assert.equal(snap2.cpus, cpus);
		const vm3 = await boot(t, { cpus, vsock: false, restore: snap2, log: () => {} });
		const c = screen(vm3);
		const sh3 = shell(vm3, c);
		if (hasKwtest) {
			const rc = await done(sh3, "/tmp/smp.rc", (o) => /^\d+$/m.test(o));
			const smpLog = await sh3("grep -v '^ok' /tmp/smp.log");
			assert.ok(/kwtest: \d+ failure\(s\)/.test(smpLog) && (rc.trim() === "0" || smpOk(smpLog)), `kwtest smp across the snapshot (exit ${rc.trim()}): ${smpLog}`);
		}
		// A park cycle after the restore (fields: requests R done D result X ...).
		assert.equal((await sh3("set -- $(cat /proc/kwpark); w=$(($2 + 1)); echo 1 > /proc/kwpark; " +
			"while set -- $(cat /proc/kwpark); [ $(($4 - w)) -lt 0 ]; do usleep 10000; done; echo $6", 30000)).trim(), "0", "a park cycle after the restore");
		assert.equal((await sh3(`dmesg | grep -cE '${KERNEL_TROUBLE}'; true`)).trim(), "0", await sh3("dmesg | tail -30"));
		vm3.write("poweroff -f\n");
		assert.equal((await vm3.exited).code, 0);
	});

	test("snapshots and the CPU count: a UP snapshot is refused with more CPUs and by the SMP kernel (another build), and an SMP one by the UP kernel",
		{ skip: !hasSmpPatch && "the kernel under test carries no SMP kernel" }, async (t) => {
		const up = await WebAssembly.compile(readFileSync(kernelFile));
		const smp = await sdk.loadKernelModule(readFileSync(kernelFile), { smp: true });
		// Saved once init is done starting the shell: a vfork child parked before its exec would keep init from parking.
		const settled = async (v: Instance) => {
			const a = screen(v);
			await a.waitFor(PROMPT);
			v.write("echo up-$((6*7))\n");
			await a.waitFor(/up-42/);
		};
		const vm = await boot(t, { kernel: up, cpus: 1, vsock: false, log: () => {} });
		await settled(vm);
		const snap = await vm.snapshot({ stop: true });
		assert.equal(snap.cpus, 1);
		await assert.rejects(boot(t, { kernel: up, cpus: 2, vsock: false, restore: snap, log: () => {} }), /the snapshot has 1 CPU, this machine has 2/);
		await assert.rejects(boot(t, { kernel: smp, cpus: 1, vsock: false, restore: snap, log: () => {} }), /saved by another kernel build/);
		// A header without a CPU count (a file from before SMP snapshots) is one CPU.
		const bytes = sdk.encodeSnapshot(snap), dv = new DataView(bytes.buffer, bytes.byteOffset);
		const hlen = dv.getUint32(8, true), header = JSON.parse(new TextDecoder().decode(bytes.subarray(12, 12 + hlen)));
		assert.equal(header.cpus, 1);
		delete header.cpus;
		const h2 = new TextEncoder().encode(JSON.stringify(header)), old = new Uint8Array(12 + h2.length + bytes.length - 12 - hlen);
		old.set(bytes.subarray(0, 8));
		new DataView(old.buffer).setUint32(8, h2.length, true);
		old.set(h2, 12);
		old.set(bytes.subarray(12 + hlen), 12 + h2.length);
		const oldSnap = sdk.decodeSnapshot(old);
		assert.equal(oldSnap.cpus, 1);
		const vmOld = await boot(t, { kernel: up, cpus: 1, vsock: false, restore: oldSnap, log: () => {} });
		const o = screen(vmOld);
		vmOld.write("echo old-file-$((6*7))\n");
		await o.waitFor(/old-file-42/);
		await vmOld.stop({ reason: "test" });
		const vmSmp = await boot(t, { kernel: smp, cpus: 2, vsock: false, log: () => {} });
		await settled(vmSmp);
		const snapSmp = await vmSmp.snapshot({ stop: true });
		assert.equal(snapSmp.cpus, 2);
		// The UP kernel runs on one CPU whatever it is offered, so it cannot resume two.
		await assert.rejects(boot(t, { kernel: up, cpus: 2, vsock: false, restore: snapSmp, log: () => {} }), /the snapshot has 2 CPUs, this machine has 1/);
	});

	for (const { worker, name } of MODES) test(`cpus: 2 on a kernel without SMP (${name}): it boots on one CPU, and stats().cpuLimit says why`,
		{ skip: !kernelHasVsock && "the kernel under test has no kwvsock" }, async (t) => {
		const up = await WebAssembly.compile(readFileSync(kernelFile));
		const logs: string[] = [];
		const vm = await boot(t, { worker, kernel: up, cpus: 2, memoryMiB: 512, log: (m) => logs.push(m) });
		assert.equal(vm.stats().cpus, 1);
		// A Module compiled from a bundle that carries the SMP kernel, as it is: the patch was not applied.
		assert.deepEqual(vm.stats().cpuLimit, { requested: 2, reason: hasSmpPatch ? "module-not-smp" : "kernel-not-smp" });
		assert.equal((await vm.exec("nproc")).stdout.trim(), "1");
		assert.ok(logs.some((l) => /this kernel is not SMP: 2 CPUs asked, it runs on one/.test(l)), logs.join("\n"));
	});

	test("SMP: boot() starts the other CPUs' threads before the kernel asks for them, but not those the command line keeps offline",
		{ skip: (!hasSmpPatch && "the kernel under test carries no SMP kernel") || (!!process.env.UNKERNEL_DIST && "a platform from the sources") }, async (t) => {
		const [{ createKernelOn }, { nodePlatform }] = await Promise.all([import("../js/core/create-kernel.ts"), import("../js/node/platform.ts")]);
		const smp = smpTestKernel ?? await sdk.loadKernelModule(readFileSync(kernelFile), { smp: true });
		const platform = nodePlatform(new URL(`file://${kernelFile}`));
		const ahead = (n: number) => Array.from({ length: n }, (_, i) => ({ cpu: i + 1, waits: true }));
		await Promise.all([
			{ args: "", nproc: 3 }, { args: " nosmp", nproc: 1 }, { args: " maxcpus=1", nproc: 1 },
			{ args: " maxcpus=2", nproc: 2 }, { args: " nr_cpus=2", nproc: 2 }, { args: " -- nosmp", nproc: 3 },
		].map(async ({ args, nproc }) => {
			const started: Array<{ cpu: number; waits: boolean }> = [];
			const vm = await createKernelOn({ ...platform, spawnCpu: (init) => {
				started.push({ cpu: init.cpu, waits: !!init.go });
				return platform.spawnCpu!(init);
			} }, { kernel: smp, cpus: 3, memoryMiB: 512, vsock: false, cmdline: bundledBoot(kernelModule).cmdline + args, log: () => {} });
			t.after(() => vm.stop({ reason: "test cleanup" }));
			assert.deepEqual(started, ahead(nproc - 1), `started by boot():${args}`);
			const a = screen(vm as Instance);
			await a.waitFor(PROMPT);
			assert.equal((await shell(vm as Instance, a)(nprocAt(nproc), 30000)).trim(), String(nproc), args);
			assert.deepEqual(started, ahead(nproc - 1), `started later:${args}`);
		}));
	});

	for (const { worker, name } of MODES) test(`stats().cpus is what the guest runs on (${name}): 2 as asked; more than MAX_CPUS gives MAX_CPUS (nproc), with stats().cpuLimit${worker ? "" : ", and a snapshot records and restores that many"}`,
		{ skip: (!hasSmpPatch && "the kernel under test carries no SMP kernel") || (!kernelHasVsock && "the kernel under test has no kwvsock") }, async (t) => {
		const smp = smpTestKernel ?? await sdk.loadKernelModule(readFileSync(kernelFile), { smp: true });
		const two = await boot(t, { worker, kernel: smp, cpus: 2, memoryMiB: 512, log: () => {} });
		assert.equal(two.stats().cpus, 2);
		assert.equal(two.stats().cpuLimit, undefined);
		assert.equal((await two.exec("nproc")).stdout.trim(), "2");
		await two.stop({ reason: "test" });

		const asked = sdk.MAX_CPUS + 1;
		const logs: string[] = [];
		const vm = await boot(t, { worker, kernel: smp, cpus: asked, memoryMiB: 1024, vsock: false, log: (m) => logs.push(m) });
		assert.equal(vm.stats().cpus, sdk.MAX_CPUS);
		assert.deepEqual(vm.stats().cpuLimit, { requested: asked, reason: "max" });
		assert.ok(logs.some((l) => l.includes(`${asked} CPUs asked: the SMP kernel runs on at most ${sdk.MAX_CPUS}`)), logs.join("\n"));
		const a = screen(vm);
		await a.waitFor(PROMPT);
		const sh = shell(vm, a);
		assert.equal((await sh(nprocAt(sdk.MAX_CPUS), 30000)).trim(), String(sdk.MAX_CPUS));
		if (worker) return;
		const snap = await vm.snapshot({ stop: true });
		assert.equal(snap.cpus, sdk.MAX_CPUS, "the snapshot records the CPUs the guest had");
		// Asked for as many as before: the same CPUs.
		const vm2 = await boot(t, { kernel: smp, cpus: asked, vsock: false, restore: snap, log: () => {} });
		assert.equal(vm2.stats().cpus, sdk.MAX_CPUS);
		assert.equal((await shell(vm2, screen(vm2))("nproc")).trim(), String(sdk.MAX_CPUS));
	});

});

describe("api: worker-mode capture from a source on this thread, after the concurrent suite", { concurrency: CONCURRENCY }, () => {
	for (const register of ownerThreadTests) register();
});

// Memory reclaim drops host files' dentries, whose fids it clunks: nothing in it may wait for a packet from the host.
// After the concurrent suite: a guest that drops and reads its files over and over keeps this thread busy for seconds.
for (const { worker, name } of MODES) describe(`host file systems in a guest short of memory (${name})`,
	{ skip: (!kernelHasVsock && "the kernel under test has no kwvsock") || (!kernelHas9p && "the kernel under test has no 9p") }, () => {
	/** `p`, or a rejection that names `what` after `ms`: a guest that lost its vsock answers nothing, an abort neither. */
	const within = async <T>(ms: number, what: string, p: Promise<T>): Promise<T> => {
		let timer: ReturnType<typeof setTimeout>;
		p.catch(() => {});
		return Promise.race([p, new Promise<never>((_, no) => { timer = setTimeout(() => no(new Error(`${what}: no answer in ${ms} ms`)), ms); })]).finally(() => clearTimeout(timer));
	};
	// kwtty is not for the OOM killer to take.
	const spareKwtty = "for p in $(pidof kwtty); do echo -1000 > /proc/$p/oom_score_adj; done";
	const echoes = async (vm: Instance) => assert.equal((await within(20000, "exec() afterwards", vm.exec("/bin/echo", ["ok"], { user: "root" }))).stdout, "ok\n");

	test("reads 64 MiB of files twice with a few MiB free", async (t) => {
		const fs = new MemoryFs();
		const sum = createHash("md5");
		fs.mkdir("/d", 0o755);
		for (let i = 0; i < 4000; i++) {
			const data = new Uint8Array(16384).fill(i);
			new DataView(data.buffer).setUint32(8192, i);
			fs.writeFile(`/d/${10000 + i}`, data);
			sum.update(data);
		}
		const vm = await boot(t, { worker, memoryMiB: 96, log: () => {}, mounts: { "/u": { fs, readOnly: true } } });
		const md5 = sum.digest("hex");
		// The directory is listed first: that takes a 128 KiB buffer, which need not be there later.
		const read = vm.exec("/bin/sh", ["-c", `${spareKwtty}; echo -1000 > /proc/$$/oom_score_adj; set -- /u/d/*; mount -t tmpfs -o size=100% t /mnt; f=$(awk '/MemAvailable/{print int($2/1024)}' /proc/meminfo); dd if=/dev/zero of=/mnt/z bs=1M count=$((f-8)) 2>/dev/null; cat "$@" | md5sum; cat "$@" | md5sum`], { user: "root" });
		assert.equal((await within(90000, "reading", read)).stdout, `${md5}  -\n`.repeat(2));
		await echoes(vm);
	});

	test("a program served over 9p that took all memory exits when it is killed, and the vsock goes on", async (t) => {
		const vm = await boot(t, { worker, memoryMiB: 96, log: () => {}, mounts: { "/u": { fs: { f: "x".repeat(54600) }, readOnly: true } } });
		await vm.exec("/bin/sh", ["-c", `cp /u/f /run/f; echo 4096 > /proc/sys/vm/min_free_kbytes; ${spareKwtty}`], { user: "root" });
		const dec = new TextDecoder();
		let printed = "";
		vm.onOutput((b) => { printed += dec.decode(b, { stream: true }); });
		const bin = new MemoryFs();
		bin.writeFile("/busybox", (await vm.exec("/bin/cat", ["/bin/busybox"], { user: "root", encoding: "buffer" })).stdout, { mode: 0o755 });
		await vm.mount("/bb", bin, { readOnly: true });
		// 4 KiB strings until memory is gone, its own program's pages too: to exit it may need them again.
		const grow = await vm.spawn("/bin/sh", ["-c", `echo 1000 > /proc/self/oom_score_adj; exec /bb/busybox awk 'BEGIN { s = "x"; for (i = 0; i < 12; i++) s = s s; while (1) a[n++] = s "" }'`], { pty: false, user: "root" });
		for (const s of [grow.stdout, grow.stderr]) void s.cancel();
		// The guest may sit out of memory without a kill: ask for one.
		const sysrq = setTimeout(() => vm.write("echo f > /proc/sysrq-trigger\n"), 1000);
		t.after(() => clearTimeout(sysrq));
		const ended = await within(30000, "the killed program's exit", grow.ended);
		assert.equal(ended.type === "signal" && ended.signal, 9);
		await echoes(vm);
		// The kernel takes the memory of a victim that has not exited after 2 s.
		assert.doesNotMatch(printed, /oom_reaper: reaped/, "its exit got the pages it read");
	});
});

// Not with the others: it replaces WebAssembly.Memory, which every boot uses.
test("SMP: the kernel's memory is allocated once, shared, at a boot and at a restore; memoryFallbackMiB applies where a shared memory cannot be had",
	{ skip: !hasSmpPatch && "the kernel under test carries no SMP kernel" }, async (t) => {
	const kernel = await sdk.loadKernelModule(readFileSync(kernelFile), { smp: true });
	const { Memory } = WebAssembly;
	const asked: string[] = [];
	let maxSharedMiB = Infinity;
	WebAssembly.Memory = new Proxy(Memory, {
		construct(target, args: [WebAssembly.MemoryDescriptor], newTarget) {
			const mib = Number(args[0].initial) / 16;
			if (mib >= 128) asked.push(`${mib} MiB${args[0].shared ? " shared" : ""}`);
			if (args[0].shared && mib > maxSharedMiB) throw new RangeError("could not allocate memory");
			return Reflect.construct(target, args, newTarget) as WebAssembly.Memory;
		},
	});
	try {
		const opts = { kernel, cpus: 1, worker: false, vsock: false, log: () => {} };
		const vm = await boot(t, { ...opts, memoryMiB: 512 });
		const a = screen(vm);
		await a.waitFor(PROMPT);
		// Saved once init is done starting the shell (as above).
		vm.write("echo up-$((6*7))\n");
		await a.waitFor(/up-42/);
		const snap = await vm.snapshot({ stop: true });
		assert.deepEqual(asked.splice(0), ["512 MiB shared"]);

		const vm2 = await boot(t, { ...opts, restore: snap });
		const b = screen(vm2);
		vm2.write("echo restored-$((6*7))\n");
		await b.waitFor(/restored-42/);
		await vm2.stop({ reason: "test" });
		assert.deepEqual(asked.splice(0), ["512 MiB shared"]);

		maxSharedMiB = 256;
		const vm3 = await boot(t, { ...opts, memoryMiB: 512, memoryFallbackMiB: [384, 256] });
		await screen(vm3).waitFor(PROMPT);
		assert.equal(vm3.memoryMiB, 256);
		assert.deepEqual(asked, ["512 MiB shared", "384 MiB shared", "256 MiB shared"]);
	} finally {
		WebAssembly.Memory = Memory;
	}
});

describe("SMP: a read-only file disk is read by the reading CPU's host (F_ANY_CPU)", { skip: !hasSmpPatch && "the kernel under test carries no SMP kernel" }, () => {
	for (const { worker, name } of MODES) test(`${name}: reads on every CPU are right and counted as direct; a writable disk still goes through CPU 0`, async (t) => {
		const kernel = await sdk.loadKernelModule(readFileSync(kernelFile), { smp: true });
		const dir = mkdtempSync(path.join(tmpdir(), "kw-anycpu-"));
		t.after(() => rmSync(dir, { recursive: true, force: true }));
		const MiB = 2 ** 20, JOBS = 4, PART = 2 * MiB;
		const data = Buffer.alloc(JOBS * PART);
		for (let i = 0; i < data.length; i += 32) createHash("sha256").update(`${i}`).digest().copy(data, i);
		const ro = path.join(dir, "ro.img"), rw = path.join(dir, "rw.img");
		writeFileSync(ro, data);
		writeFileSync(rw, Buffer.alloc(data.length));
		const md5 = (b: Buffer) => createHash("md5").update(b).digest("hex");
		const files = worker ? [] : [new FileDisk(ro, { readOnly: true }), new FileDisk(rw)];
		const closeFiles = () => { for (const d of files.splice(0)) d.close(); };
		if (!worker) {
			assert.ok(files[0]!.directRead(), "the read-only image is read off CPU 0");
			assert.equal(files[1]!.directRead(), undefined, "the writable one goes through CPU 0");
		}
		const disks = worker ? [{ kind: "file" as const, path: ro, readOnly: true }, { kind: "file" as const, path: rw }] : files;
		let vm: Instance;
		try {
			vm = await boot(t, { kernel, cpus: 2, worker, disks, log: () => {} });
		} catch (e) {
			closeFiles();
			throw e;
		}
		// After boot()'s vm.stop(): other CPUs read through the same descriptors until then.
		t.after(closeFiles);
		const sh = async (cmd: string) => {
			const r = await vm.exec("sh", ["-c", cmd], { timeout: 120000 });
			assert.equal(r.exitCode, 0, `${cmd}: ${r.stderr}`);
			return r.stdout;
		};
		assert.equal((await sh("nproc")).trim(), "2");
		// A worker's stats are at most 500 ms old.
		const blockStats = async () => { if (worker) await new Promise((r) => setTimeout(r, 600)); return vm.stats().block; };
		// Each job reads its own part (no page cache shared between them), in parallel:
		// fork places them on both CPUs. Repeat until one of these rounds read on CPU 1
		// (boot's own reads of wda may have already).
		const blocks = PART / 65536;
		const want = Array.from({ length: JOBS }, (_, j) => md5(data.subarray(j * PART, (j + 1) * PART))).join("\n");
		const s0 = await blockStats();
		let s = s0, rounds = 0;
		do {
			const out = await sh(`echo 3 > /proc/sys/vm/drop_caches; for j in $(seq 0 ${JOBS - 1}); do (dd if=/dev/wda bs=64k skip=$((j*${blocks})) count=${blocks} 2>/dev/null | md5sum > /tmp/r$j) & done; wait; for j in $(seq 0 ${JOBS - 1}); do cut -d' ' -f1 /tmp/r$j; done`);
			assert.equal(out.trim(), want);
			rounds++;
			s = await blockStats();
		} while (s.direct === s0.direct && rounds < 10);
		assert.ok(s.direct > s0.direct, `no read was served off CPU 0: ${JSON.stringify(s)}`);
		// Every round read all of wda from the disk, on either CPU: bytesRead includes the direct reads.
		assert.ok(s.bytesRead - s0.bytesRead >= rounds * data.length, JSON.stringify({ rounds, s0, s }));
		// Writes (and the writable disk's reads) still go through CPU 0; copy in parallel, read back.
		await sh(`for j in $(seq 0 ${JOBS - 1}); do (dd if=/dev/wda of=/dev/wdb bs=64k skip=$((j*${blocks})) seek=$((j*${blocks})) count=${blocks} conv=notrunc 2>/dev/null) & done; wait; sync`);
		assert.equal((await sh("echo 3 > /proc/sys/vm/drop_caches; dd if=/dev/wdb bs=64k 2>/dev/null | md5sum")).split(" ")[0], md5(data));
		assert.ok((await blockStats()).writes > 0);
		await vm.stop();
		closeFiles();
		assert.equal(md5(readFileSync(rw)), md5(data));
	});
});

// Not with the others: it changes globalThis.crossOriginIsolated, which every worker-mode boot reads.
test("worker mode: messages where SharedArrayBuffer cannot be used (a page that is not cross-origin isolated); shared: true then rejects", async (t) => {
	const g = globalThis as { crossOriginIsolated?: boolean };
	g.crossOriginIsolated = false;
	try {
		assert.equal(sdk.sharedMemoryAvailable(), false);
		await assert.rejects(createKernel({ worker: true, shared: true, log: () => {} }), (e: Error) =>
			e.name === "BootError" && (e as Error & { stage: string }).stage === "support" && /cross-origin isolated/.test(e.message));
		const vm = await boot(t, { worker: true, log: () => {}, cmdline: "console=hvc0 rdinit=/bin/true" });
		assert.equal(vm.transport, "messages");
		assert.equal((await vm.exited).code, 253);
	} finally {
		delete g.crossOriginIsolated;
	}
	assert.equal(sdk.sharedMemoryAvailable(), true);
});

test("sound ring: the owner delivers states and PCM in the kernel's order, whatever the messages' timing", async () => {
	const { SoundBridge } = await import("../js/core/worker-devices.ts");
	const { SoundRingWriter, createSoundRing } = await import("../js/core/sound-ring.ts");
	const fmt = (rate: number) => ({ rate, channels: 2, format: 2, frameBytes: 4 });
	const ring = createSoundRing(1024);
	const writer = new SoundRingWriter(ring);
	const seen: string[] = [];
	const logs: string[] = [];
	const bridge = new SoundBridge({
		onChunk: (c) => { seen.push(`pcm${c.format.rate}`); return 100; },
		onState: (_s, ev) => { seen.push(ev); },
	}, () => {}, (m) => logs.push(m), ring);
	const st = { open: true, playing: false, format: null };
	// The worker's side: a record per state, then its message (delivered late, in `msgs`).
	const msgs: Array<() => void> = [];
	let n = 0;
	const state = (ev: "open" | "prepare" | "start" | "stop" | "close") => {
		const k = ++n;
		writer.writeEvent(k, ev);
		msgs.push(() => bridge.onState(st, ev, k));
	};
	const pcm = (rate: number) => { if (writer.write(1, fmt(rate), new Uint8Array(64))) msgs.push(() => bridge.onWake()); };
	state("open"); state("prepare"); state("start"); pcm(48000);
	// The owner is behind: the next stream is in the ring before it has handled the first one's messages.
	state("stop"); state("prepare"); state("start"); pcm(8000);
	assert.equal(writer.queuedFrames(), 32, "frames in the ring count as delay");
	for (const m of msgs.splice(0)) m();
	assert.deepEqual(seen, ["open", "prepare", "start", "pcm48000", "stop", "prepare", "start", "pcm8000"]);
	assert.equal(writer.queuedFrames(), 100, "the sink's answer, nothing left in the ring");
	// A full ring: PCM is dropped and logged, the states still arrive, in order.
	seen.length = 0;
	for (let i = 0; i < 20; i++) pcm(8000);
	state("stop"); state("close");
	for (const m of msgs.splice(0)) m();
	assert.deepEqual(seen.slice(-2), ["stop", "close"]);
	assert.ok(seen.length < 22 && seen.slice(0, -2).every((x) => x === "pcm8000"), seen.join(","));
	assert.match(logs.join("\n"), /sound ring was full: \d+ bytes/);
});

test("yieldToEventLoop() resolves concurrently and across turns without setImmediate", async () => {
	const { yieldToEventLoop } = await import("../js/core/wasi.ts");
	const g = globalThis as { setImmediate?: typeof setImmediate };
	const orig = g.setImmediate;
	g.setImmediate = undefined;
	try {
		const order: number[] = [];
		await Promise.all([
			yieldToEventLoop().then(() => order.push(1)),
			yieldToEventLoop().then(() => order.push(2)),
			yieldToEventLoop().then(() => yieldToEventLoop()).then(() => order.push(3)),
		]);
		assert.deepEqual(order, [1, 2, 3]);
	} finally {
		g.setImmediate = orig;
	}
});
