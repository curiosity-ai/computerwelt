// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// node --test test/wasi-cache.test.ts (uses the bundled kernel, or UNKERNEL_TEST_KERNEL).
// Machines served on one thread share a compiled WASI module while one of
// them keeps it, and a stopped machine keeps none: once every machine that
// had it stopped (and a GC ran), the next one compiles it again. Machines with
// different `sharedMemory` do not share: the module is not the same for both.
import assert from "node:assert/strict";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";
import test from "node:test";
import { setFlagsFromString } from "node:v8";
import { runInNewContext } from "node:vm";
import { bundledKernelUrl, createKernel, loadKernelModule, nodeFs, serveWasiPrograms } from "../js/node.ts";

// (module (import "env" "memory" (memory 1 2)) (func (export "_start")))
const command = Uint8Array.of(
	0, 97, 115, 109, 1, 0, 0, 0,
	1, 4, 1, 0x60, 0, 0,
	2, 16, 1, 3, 101, 110, 118, 6, 109, 101, 109, 111, 114, 121, 2, 1, 1, 2,
	3, 2, 1, 0,
	7, 10, 1, 6, 95, 115, 116, 97, 114, 116, 0, 0,
	10, 4, 1, 2, 0, 11,
);

setFlagsFromString("--expose-gc");
const gc = runInNewContext("gc") as () => void;
const tick = () => new Promise((r) => setTimeout(r, 50));

test("machines share a compiled module while one keeps it", { timeout: 60_000 }, async (t) => {
	const dir = mkdtempSync(path.join(tmpdir(), "unkernel-wasi-cache-"));
	t.after(() => rmSync(dir, { recursive: true, force: true }));
	writeFileSync(path.join(dir, "prog"), command, { mode: 0o755 });
	const kernel = await loadKernelModule(readFileSync(process.env.UNKERNEL_TEST_KERNEL ?? bundledKernelUrl));
	const compile = t.mock.method(WebAssembly, "compile");
	const compiles = () => compile.mock.calls.filter((c) => (c.arguments[0] as Uint8Array).byteLength === command.length).length;
	const boot = async () => {
		const vm = await createKernel({ kernel, mounts: { "/mnt/wasi": { fs: nodeFs(dir), readOnly: true } } });
		t.after(() => vm.stop());
		assert.ok(vm.vsock);
		return { vm, wasi: serveWasiPrograms(vm.vsock) };
	};
	type Machine = Awaited<ReturnType<typeof boot>>;
	const run = async (m: Machine) => {
		const r = await m.vm.exec("/mnt/wasi/prog", [], { user: "root" });
		assert.equal(r.exitCode, 0, r.stderr);
	};
	const stop = async (m: Machine) => {
		m.vm.stop();
		for (let i = 0; i < 100 && m.wasi.stats.cached; i++) await tick();
		assert.equal(m.wasi.stats.cached, 0, "a stopped machine keeps no module");
	};

	// Two machines at once: each is sent the module, one compiles it.
	const [a, b] = await Promise.all([boot(), boot()]);
	await Promise.all([run(a), run(b)]);
	assert.equal(compiles(), 1);
	assert.equal(a.wasi.stats.received, 1);
	assert.equal(b.wasi.stats.received, 1);
	assert.equal(a.wasi.stats.cached, 1);
	assert.equal(b.wasi.stats.cached, 1);

	// A third one, after the first stopped, gets it from the second.
	await stop(a);
	const c = await boot();
	await run(c);
	assert.equal(compiles(), 1);

	// Once no machine keeps it, it is freed: the next machine compiles again.
	await stop(b);
	await stop(c);
	await tick();
	gc();
	await tick();
	const d = await boot();
	await run(d);
	assert.equal(compiles(), 2);
});

/** _start: proc_exit(sigword(16)), with a memory of its own, which is made a shared one where requests are not messages. */
const str = (s: string) => [s.length, ...Buffer.from(s)], section = (id: number, ...b: number[]) => [id, b.length, ...b];
const sigword = Uint8Array.of(
	0, 97, 115, 109, 1, 0, 0, 0,
	...section(1, 3, 0x60, 1, 0x7f, 1, 0x7f, 0x60, 1, 0x7f, 0, 0x60, 0, 0),
	...section(2, 2, ...str("posix_v0"), ...str("sigword"), 0, 0, ...str("wasi_snapshot_preview1"), ...str("proc_exit"), 0, 1),
	...section(3, 1, 2),
	...section(5, 1, 1, 1, 2),
	...section(7, 2, ...str("memory"), 2, 0, ...str("_start"), 0, 2),
	...section(10, 1, 8, 0, 0x41, 16, 0x10, 0, 0x10, 1, 0x0b),
);

test("machines with and without shared memory do not share a module", { timeout: 60_000 }, async (t) => {
	const dir = mkdtempSync(path.join(tmpdir(), "unkernel-wasi-cache-"));
	t.after(() => rmSync(dir, { recursive: true, force: true }));
	writeFileSync(path.join(dir, "prog"), sigword, { mode: 0o755 });
	const kernel = await loadKernelModule(readFileSync(process.env.UNKERNEL_TEST_KERNEL ?? bundledKernelUrl));
	// The first machine still runs when the second is sent the module.
	for (const [sharedMemory, code] of [[false, 52 /* ENOSYS */], [true, 0]] as const) {
		const vm = await createKernel({ kernel, mounts: { "/mnt/wasi": { fs: nodeFs(dir), readOnly: true } } });
		t.after(() => vm.stop());
		assert.ok(vm.vsock);
		serveWasiPrograms(vm.vsock, { sharedMemory });
		const r = await vm.exec("/mnt/wasi/prog", [], { user: "root" });
		assert.equal(r.exitCode, code, `sharedMemory ${sharedMemory}: ${r.stderr}`);
	}
});
