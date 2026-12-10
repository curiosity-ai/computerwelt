// SPDX-License-Identifier: MIT
// Copyright 2026 the unkernel contributors
// The host keeps control while a task loops inside the kernel.
// On the UP kernel without shared memory (worker mode with messages: a page
// that is not cross-origin isolated, the CLI's --worker=messages), console
// input, vsock and block reads reach the guest only when the kernel yields
// to the host's event loop: when idle, after 20 ms of user code, at a
// snapshot. A task that never leaves the kernel never yields: here an
// allocation in erofs's zstd decompression (GFP_NOFS, z_erofs_stream_switch_bufs)
// retries in direct reclaim for good, because the OOM killer does not run
// for an allocation that may not enter a file system. cond_resched() polls
// the timer and interrupts (kw_cond_resched_poll) but does not yield, so the
// host's input waits as long as the stall does, and nothing in the guest
// can start the OOM killer.
//
// The guest: Debian in 192 MiB; after dropping boot page cache, perl opens
// large compressed files under /usr with POSIX_FADV_RANDOM (so each 4 KiB
// read allocates a single __GFP_FS page-cache page while zstd pcluster
// decompression allocates its bounce pages with GFP_NOFS), then alternates
// 64 random-offset 4 KiB reads with a small anonymous allocation.
// The kernel's "page allocation stall for 10 secs" (mode GFP_NOFS) shows
// the stall; then the console must echo a key within a few seconds, and a
// command from the host (vm.exec, over vsock) must get through: its fork
// allocates with GFP_KERNEL, so the OOM killer ends perl (status 137).
// The same with shared memory is the control: the guest stalls the same
// way, but input arrives while the kernel runs (an echo in about 11 ms, the
// OOM kill about 10 ms after the command; 2026-12-07). On the SMP kernel
// with messages, CPU 0 takes the host's messages: perl pinned there stalls
// them too (pinned to CPU 1 they arrive), which a fix for the UP kernel
// alone leaves.
//
// If a GFP_KERNEL allocation kills perl before the GFP_NOFS stall, the
// test retries up to TRIES times.
//
//   node --test test/host-yield.test.ts
//   UNKERNEL_TEST_KERNEL=path ...         # another bundle instead of the bundled kernel
//   UNKERNEL_TEST_DISTRO_DIR=dir ...      # where debian.erofs is (default vendor/build/distro)
import test from "node:test";
import assert from "node:assert/strict";
import { existsSync, readFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { bundledKernelUrl, createKernel } from "../js/node.ts";

const kernel = process.env.UNKERNEL_TEST_KERNEL ? path.resolve(process.env.UNKERNEL_TEST_KERNEL) : undefined;
/** Does the bundle carry the SMP kernel (its patch; kernel.md, Two kernels)? */
const hasSmpPatch = WebAssembly.Module.customSections(await WebAssembly.compile(readFileSync(kernel ?? fileURLToPath(bundledKernelUrl))), "unkernel.kernel.smp.kwpatch").length > 0;
const distroDir = path.resolve(process.env.UNKERNEL_TEST_DISTRO_DIR ?? fileURLToPath(new URL("../vendor/build/distro/", import.meta.url)));
const debian = path.join(distroDir, "debian.erofs");
const noDebian = !existsSync(debian) && `no ${debian} (kernel/build.sh distro debian)`;

/** Debian's prompt (guest/distro: the "⇒" of the shared prompt). */
const PROMPT = /⇒/;
/** Little enough that the guest runs out within seconds. */
const MEMORY_MIB = 192;
/** How long the console may take to echo a key in a stall: about 20 ms when the kernel yields. */
const ECHO_DEADLINE_MS = 5000;
/** From the host's command to the OOM killer's kill. */
const OOM_DEADLINE_MS = 20000;
/** Safety-net retries if a GFP_KERNEL allocation happens to hit OOM before erofs's GFP_NOFS path. */
const TRIES = 5;
/**
 * How long one try may take to reach the stall or the end. On 2 CPUs (no
 * pre-fill) perl filled 192 MiB in 70-80 s on a loaded x86-64 host
 * (2026-12-08), progressing all along.
 */
const TRY_MS = 180000;
/**
 * Drive the guest reliably into erofs's GFP_NOFS zstd decompression stall:
 * 1. Open large compressed files under /usr with POSIX_FADV_RANDOM (arm64
 *    fadvise64 = 223, advice = 1) so each 4 KiB sysread allocates only a
 *    single __GFP_FS page-cache page while z_erofs_stream_switch_bufs()
 *    allocates the rest of the zstd pcluster with GFP_NOFS.
 * 2. On UP, disable watermark boosting (which can trigger an early OOM
 *    kill) and fill memory to within 400 KiB of zone Normal's min watermark.
 *    Alternate 64 random-offset 4 KiB reads with a 1 KiB allocation on UP,
 *    or a 4 KiB allocation on SMP (no pre-fill).
 */
const hog = (up: boolean) =>
	String.raw`perl -e '` +
	String.raw`@f = map { open my $h, "<", $_ ? do { syscall(223, fileno($h), 0, 0, 1); $h } : () } ` +
	String.raw`grep { -f $_ && -s $_ > 262144 } ("/usr/bin/dpkg", glob("/usr/lib/aarch64-linux-gnu/*.so*")); ` +
	String.raw`$b = "y" x 4096; ` +
	(up
		? String.raw`sub zi { open my $z, "<", "/proc/zoneinfo"; local $/; my ($n) = grep { /^Normal\b/ } split /^Node\s+\d+,\s+zone\s+/m, <$z>; ` +
			String.raw`my ($fr) = $n =~ /^\s+pages free\s+(\d+)/m; my ($mn) = $n =~ /^\s+min\s+(\d+)/m; ($fr,$mn) } ` +
			String.raw`while (1) { my ($fr,$mn) = zi(); last if $fr <= $mn + 1500; push @a, "x" x 1048576; } ` +
			String.raw`while (1) { my ($fr,$mn) = zi(); last if $fr <= $mn + 100; push @a, "x" x 65536; } `
		: "") +
	String.raw`my ($fi, $off) = (0, 0); ` +
	String.raw`for (;;) { for (1..64) { my $h = $f[$fi % @f]; seek $h, $off, 0; ` +
	String.raw`if (!sysread($h, $b, 4096)) { $fi++; $off = 0; } else { $off += 131072; } } push @a, "x" x ${up ? 1024 : 4096}; }` +
	String.raw`'; echo hog-status=$?`;

const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));

/**
 * The UP kernel with messages (the bug), and with shared memory (the control). On the SMP kernel with messages, CPU 0
 * takes the host's messages (js/core/cpu.ts): perl pinned there stalls them the same way (on CPU 1 they arrive).
 */
const CASES = [
	{ name: "UP kernel, worker mode with messages", shared: false, cpus: 1, pin: "" },
	{ name: "UP kernel, worker mode with shared memory (control)", shared: true, cpus: 1, pin: "" },
	{ name: "SMP kernel on 2 CPUs with messages, perl on CPU 0", shared: false, cpus: 2, pin: "taskset -c 0 " },
] as const;

for (const { name, shared, cpus, pin } of CASES) test(`${name}: in a GFP_NOFS allocation stall the console echoes and a host command ends it through the OOM killer (Debian)`, { skip: noDebian || (cpus > 1 && !hasSmpPatch && "the bundle has no SMP kernel"), timeout: 900000 }, async (t) => {
	const vm = await createKernel({ kernel, worker: true, shared, cpus, distro: debian, memoryMiB: MEMORY_MIB, log: () => {} });
	// A stuck kernel must not keep the test process alive.
	t.after(() => Promise.race([vm.stop({ reason: "test cleanup" }), sleep(10000)]));
	assert.equal(vm.transport, shared ? "shared" : "messages");
	const dec = new TextDecoder();
	let text = "";
	void (async () => {
		const reader = vm.output.getReader();
		for (;;) {
			const { done, value } = await reader.read();
			if (done) break;
			text += dec.decode(value, { stream: true });
		}
	})();
	const until = async (re: RegExp, from: number, ms: number) => {
		const end = Date.now() + ms;
		for (;;) {
			const m = re.exec(text.slice(from));
			if (m) return m;
			if (Date.now() > end) return undefined;
			await sleep(10);
		}
	};
	/** The console's last lines, without the host's stack traces of the kernel's reports. */
	const tail = () => text.split("\n").filter((l) => !/^\s*(\[[ \d.]+\]\s+)?at /.test(l)).slice(-25).join("\n");
	assert.ok(await until(PROMPT, 0, 120000), `no prompt; console tail:\n${tail()}`);

	// Drop boot page cache; on UP keep decompression from raising the min watermark.
	const dropCaches = "echo 3 > /proc/sys/vm/drop_caches";
	await vm.exec("sh", ["-c", cpus === 1 ? `echo 0 > /proc/sys/vm/watermark_boost_factor && ${dropCaches}` : dropCaches], { user: "root", timeout: 10000 });

	// Into the stall: the kernel's report of it, else perl killed before it (try again).
	let at = 0;
	for (let i = 0; ; i++) {
		at = text.length;
		vm.write(pin + hog(cpus === 1) + "\n");
		const m = await until(/page allocation stall for \d+ secs: order:\d+, mode:\S+|hog-status=(\d+)/, at, TRY_MS);
		assert.ok(m, `neither a stall nor an end in ${TRY_MS / 1000} s; console tail:\n${tail()}`);
		if (!m[0].startsWith("hog-status")) {
			t.diagnostic(`try ${i + 1}: ${m[0]}`);
			assert.match(m[0], /GFP_NOFS/);
			break;
		}
		t.diagnostic(`try ${i + 1}: perl ended (${m[0]}) before a stall`);
		assert.ok(i + 1 < TRIES, `no stall in ${TRIES} tries`);
		await until(PROMPT, at + m.index + m[0].length, 10000);
	}

	// Both checks run either way, so that a failure tells which of them failed.
	const failures: string[] = [];
	// (a) Console input reaches the guest: the tty echoes it (the kernel's n_tty, no allocation).
	const mark = text.length;
	const sent = Date.now();
	vm.write("ping-host-yield");
	const echoed = await until(/ping-host-yield/, mark, ECHO_DEADLINE_MS);
	t.diagnostic(echoed ? `echo after ${Date.now() - sent} ms` : `no echo in ${Date.now() - sent} ms`);
	if (!echoed) failures.push(`the console did not echo a key within ${ECHO_DEADLINE_MS} ms of a GFP_NOFS allocation stall: the kernel never yielded to the host`);
	vm.write("\x15"); // ^U: the shell must not run it later

	// (b) A command from the host gets through and its allocations start the OOM killer.
	const ran = Date.now();
	const exec = vm.exec("true", [], { user: "root", timeout: OOM_DEADLINE_MS }).catch((e: unknown) => e);
	const killed = await until(/Out of memory: Killed process \d+ \(perl\)/, at, OOM_DEADLINE_MS);
	t.diagnostic(killed ? `OOM kill ${Date.now() - ran} ms after the command` : `no OOM kill in ${Date.now() - ran} ms`);
	if (!killed) failures.push(`no OOM kill within ${OOM_DEADLINE_MS} ms of a host command in the stall`);
	assert.deepEqual(failures, [], `console tail:\n${tail()}`);
	assert.ok(await until(/hog-status=137/, at, 10000), `perl did not end with SIGKILL; console tail:\n${tail()}`);
	const r = await exec;
	assert.ok(!(r instanceof Error), `the host's command failed: ${r}`);
	assert.equal((r as { exitCode: number }).exitCode, 0);
	// The guest goes on.
	const after = text.length;
	vm.write("echo still-$((6*7))\n");
	assert.ok(await until(/still-42/, after, 10000), `no shell after the kill; console tail:\n${tail()}`);
});

// The same without memory pressure, on every run: a read() of 512 MiB from
// /dev/urandom stays in the kernel for seconds (get_random_bytes_user()
// calls cond_resched() every page), and the console must echo keys typed
// meanwhile within LONG_READ_ECHO_MS. Without the yield in
// kw_cond_resched_poll() the first key waited for dd to end: 13.1 s on the
// UP kernel with messages, 10.7 s on CPU 0 of 2, and inline (the kernel on
// this thread) this test's own timers stopped for 10.3 s; with it, the
// longest echo was 38 ms (2026-12-08, a loaded x86-64 host). The base shell
// has no taskset, so the SMP case runs on Debian.
/** The longest echo while the read runs: about 20 ms when the kernel yields. */
const LONG_READ_ECHO_MS = 1000;
const LONG_READ_CASES = [
	{ name: "UP kernel, worker mode with messages", worker: true, cpus: 1 },
	{ name: "UP kernel, inline", worker: false, cpus: 1 },
	{ name: "SMP kernel on 2 CPUs with messages, dd on CPU 0 (Debian)", worker: true, cpus: 2 },
] as const;

for (const { name, worker, cpus } of LONG_READ_CASES) test(`${name}: the console echoes keys typed during one long read() in the kernel`, { skip: (cpus > 1 && (noDebian || (!hasSmpPatch && "the bundle has no SMP kernel"))) || undefined, timeout: 300000 }, async (t) => {
	const vm = await createKernel({ kernel, cpus, memoryMiB: 1024, log: () => {}, ...(worker && { worker: true, shared: false }), ...(cpus > 1 && { distro: debian }) });
	t.after(() => Promise.race([vm.stop({ reason: "test cleanup" }), sleep(10000)]));
	if (worker) assert.equal(vm.transport, "messages");
	const dec = new TextDecoder();
	let text = "";
	void (async () => {
		const reader = vm.output.getReader();
		for (;;) {
			const { done, value } = await reader.read();
			if (done) break;
			text += dec.decode(value, { stream: true });
		}
	})();
	await vm.exec("true", [], { user: "root", timeout: 120000 });
	let ended = false;
	const dd = vm.exec(cpus > 1 ? "taskset" : "dd", [...(cpus > 1 ? ["-c", "0", "dd"] : []), "if=/dev/urandom", "of=/dev/null", "bs=512M", "count=3"], { user: "root", timeout: 240000 }).finally(() => (ended = true));
	// Inline, this thread's timers wait for the kernel as the console does.
	let last = Date.now(), gap = 0;
	const timer = setInterval(() => {
		gap = Math.max(gap, Date.now() - last);
		last = Date.now();
	}, 10);
	await sleep(1000);
	const lat: number[] = [];
	for (let i = 0; i < 8 && !ended; i++) {
		const key = `key${i}q`;
		const from = text.length;
		const sent = Date.now();
		vm.write(key);
		while (!text.includes(key, from) && Date.now() - sent < 30000) await sleep(1);
		lat.push(Date.now() - sent);
		await sleep(97);
	}
	const busy = !ended;
	vm.write("\x15");
	assert.equal((await dd).exitCode, 0);
	clearInterval(timer);
	t.diagnostic(`echo ms: ${lat.join(" ")}; longest gap between 10 ms timers: ${gap} ms`);
	assert.ok(gap <= LONG_READ_ECHO_MS, `this thread's timers waited ${gap} ms: the kernel did not yield during the read`);
	assert.ok(Math.max(...lat) <= LONG_READ_ECHO_MS, `an echo took ${Math.max(...lat)} ms (${lat.join(" ")}): the kernel did not yield during the read`);
	assert.ok(busy && lat.length === 8, `dd ended before the keys were echoed (${lat.length} of 8): the read was too short to tell`);
});
