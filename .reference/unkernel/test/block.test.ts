// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// Unit tests for the CowDisk overlay logic (core/block.ts) with a fake store,
// the kwsparse format and its zero-block scan, FileDisk, Kernel.requestSync() and the disk side of
// machine snapshots (write generations, sealing, snapshotDiskMismatch), and
// HttpBase's read-ahead against a local Range server, and opening a VM's
// disks from specs (buildDisks, openDisks) all at once.
//
//   node --test test/block.test.ts
import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import http from "node:http";
import os from "node:os";
import path from "node:path";
import { Worker } from "node:worker_threads";
import { gzipSync } from "node:zlib";
import { BaseDisk, CowDisk, DirectBlocks, HttpBase, HttpPartsBase, SUBMIT_DEFER, SparseBase, ZeroBase, type BlockDevice, type DiskBase, type DiskSnapshotState, type OverlayStore, type StoreIndex } from "../js/core/block.ts";
import { webDevices } from "../js/web/devices.ts";
import { decodeSnapshot, encodeSnapshot, restoreSnapshotMemory, snapshotDiskMismatch } from "../js/core/snapshot.ts";
import { decodeKwsparse, encodeKwsparse, isZeroBlock, readKwsparse } from "../js/core/kwsparse.ts";
import { createKernel } from "../js/node.ts";
import { IRQ_SYNC, Kernel } from "../js/core/kernel.ts";
import { isZeroBytes } from "../js/core/zero-scan.ts";
import { FileBase, FileDisk, createImageFromKwsparse } from "../js/node/disk.ts";
import { buildDisks, coreDevices, type DeviceRegistry, type DiskSpec } from "../js/core/devices.ts";
import { openDisks } from "../js/core/distro.ts";
import { until } from "./net-helpers.ts";

const B = 4096;

test("http disk parts: a spec reads across part boundaries and stays read-only", async (t) => {
	const partSize = 2048;
	const img = Uint8Array.from({ length: 5120 }, (_, i) => (i * 7 + (i >> 8)) & 255);
	const urls = ["https://example.invalid/disk.0", "https://example.invalid/disk.1", "https://example.invalid/disk.2"];
	t.mock.method(globalThis, "fetch", async (url: string, init?: RequestInit) => {
		const i = urls.indexOf(url);
		assert.ok(i >= 0, `unexpected part ${url}`);
		const part = img.subarray(i * partSize, (i + 1) * partSize);
		const m = /^bytes=(\d+)-(\d+)$/.exec(new Headers(init?.headers).get("range") ?? "")!;
		const start = Number(m[1]), end = Math.min(Number(m[2]), part.length - 1);
		return new Response(part.slice(start, end + 1), { status: 206, headers: { "content-range": `bytes ${start}-${end}/${part.length}`, etag: `"part-${i}"` } });
	});
	const spec: DiskSpec = { kind: "http", parts: urls, partSize, chunkSize: 512 };
	const { disks } = await buildDisks([structuredClone(spec)], coreDevices, diskCtx());
	const disk = disks[0]!;
	assert.equal(disk.size, img.length);
	assert.equal(disk.readOnly, true);
	const views = [new Uint8Array(64), new Uint8Array(3000)];
	await disk.read(2000, views);
	assert.deepEqual(Buffer.concat(views), Buffer.from(img.subarray(2000, 5064)));
	assert.throws(() => disk.write(0, [new Uint8Array(512)]), /read-only/);
});

function deferred<T = void>() {
	let resolve!: (v: T) => void, reject!: (e: unknown) => void;
	const promise = new Promise<T>((r, j) => { resolve = r; reject = j; });
	return { promise, resolve, reject };
}

/**
 * The IdbStore interface in memory. Saves and reads can be held (hold* =
 * true) until the test releases them, and saves can be made to fail. Values
 * are copied when a save commits, the latest point a real store could read
 * them, so a buffer modified during a save would show up.
 */
class FakeStore implements OverlayStore {
	blocks: Map<number, Uint8Array>;
	holdSaves = false;
	holdReads = false;
	failNext = 0;
	saves: Array<() => void> = [];
	reads: Array<() => void> = [];
	log: Array<[string, ...number[][]]> = [];
	/** meta: the write generation (save()'s meta.gen) and the store's id. */
	gen = 0;
	uid = "fake-uid";

	constructor(blocks = new Map<number, Uint8Array>()) {
		this.blocks = blocks;
	}

	async open(): Promise<StoreIndex> {
		return { keys: new Set(this.blocks.keys()), initialized: true, gen: this.gen, uid: this.uid };
	}

	getBlocks(list: number[]): Promise<Map<number, Uint8Array>> {
		this.log.push(["get", list.slice()]);
		const run = () => new Map(list.filter((b) => this.blocks.has(b)).map((b) => [b, this.blocks.get(b)!.slice()]));
		if (!this.holdReads) return Promise.resolve(run());
		const d = deferred<Map<number, Uint8Array>>();
		this.reads.push(() => d.resolve(run()));
		return d.promise;
	}

	save(puts: Array<[number, Uint8Array]>, dels: number[], meta?: { gen: number }): Promise<void> {
		this.log.push(["save", puts.map(([b]) => b), dels.slice()]);
		const commit = () => {
			if (this.failNext) {
				this.failNext--;
				throw Object.assign(new Error("simulated failure"), { name: "QuotaExceededError" });
			}
			for (const [b, v] of puts) this.blocks.set(b, v.slice());
			for (const b of dels) this.blocks.delete(b);
			if (meta) this.gen = meta.gen;
		};
		if (!this.holdSaves) return Promise.resolve().then(commit);
		const d = deferred();
		this.saves.push(() => { try { commit(); d.resolve(); } catch (e) { d.reject(e); } });
		return d.promise;
	}

	async clear(): Promise<void> {
		this.blocks.clear();
	}

	releaseSave(): void { this.saves.shift()!(); }
	releaseRead(): void { this.reads.shift()!(); }
}

const fill = (v: number, n = B) => new Uint8Array(n).fill(v);
const tick = () => new Promise((r) => setTimeout(r, 0));

/** A restore's disk: a new CowDisk over `src`'s base, with the snapshot's overlay loaded in place. */
function forkOf(src: CowDisk, overlay: ReadonlyMap<number, Uint8Array>): CowDisk {
	const d = new CowDisk(src.base);
	d.loadSnapshotOverlay(d.checkSnapshotOverlay(overlay));
	return d;
}

async function rd(d: CowDisk, off: number, len: number): Promise<Uint8Array> {
	const v = new Uint8Array(len);
	await d.read(off, [v]);
	return v;
}
const wr = (d: CowDisk, off: number, data: Uint8Array) => d.write(off, [data]);

async function openDisk(stored: Record<number, Uint8Array> = {}, base: DiskBase = new ZeroBase(64 * B)) {
	const store = new FakeStore(new Map(Object.entries(stored).map(([b, v]) => [Number(b), v])));
	const d = await new CowDisk(base, { store, log: () => {} }).open();
	return { d, store };
}

test("a failed save puts the blocks back into the dirty set and fails the flush", async () => {
	const { d, store } = await openDisk();
	await wr(d, 2 * B, fill(7));
	store.failNext = 1;
	await assert.rejects(d.flush() as Promise<unknown>, /simulated/);
	assert.ok(d.dirty.has(2), "re-dirtied");
	assert.deepEqual(await rd(d, 2 * B, B), fill(7));
	assert.equal(store.blocks.size, 0);
	await d.flush();
	assert.deepEqual(store.blocks.get(2), fill(7));
	assert.equal(d.dirty.size, 0);
	assert.equal(d.mem.size, 0, "saved blocks leave memory");
	assert.deepEqual(await rd(d, 2 * B, B), fill(7), "read back from the store");
});

test("a full write during a pending read-modify-write fetch wins over the stale fetch", async () => {
	const { d, store } = await openDisk({ 5: fill(1) });
	store.holdReads = true;
	const p1 = wr(d, 5 * B, fill(2, 512)); // partial: needs block 5 from the store
	assert.ok(p1 instanceof Promise);
	const p2 = wr(d, 5 * B, fill(3)); // full write while the fetch is pending
	assert.ok(p2 instanceof Promise, "waits for the earlier write to the block");
	await tick();
	store.releaseRead();
	await Promise.all([p1, p2]);
	assert.deepEqual(await rd(d, 5 * B, B), fill(3));
	await d.flush();
	assert.deepEqual(store.blocks.get(5), fill(3));
});

test("partial write of a stored block that is not in memory (read-modify-write)", async () => {
	const { d, store } = await openDisk({ 9: fill(0xaa) });
	await wr(d, 9 * B + 100, fill(0x55, 200));
	const want = fill(0xaa);
	want.fill(0x55, 100, 300);
	assert.deepEqual(await rd(d, 9 * B, B), want);
	await d.flush();
	assert.deepEqual(store.blocks.get(9), want);
	// A partial write over the zero base needs no store read.
	const reads = store.log.filter((l) => l[0] === "get").length;
	await wr(d, 20 * B + 10, fill(9, 10));
	assert.equal(store.log.filter((l) => l[0] === "get").length, reads);
	const z = new Uint8Array(B);
	z.fill(9, 10, 20);
	assert.deepEqual(await rd(d, 20 * B, B), z);
});

test("reads combine memory, the store (one batched request) and the base", async () => {
	const base = new SparseBase(64 * B, new Map([[3, fill(0x33)], [4, fill(0x44)]]));
	const { d, store } = await openDisk({ 1: fill(0x11), 2: fill(0x22) }, base);
	await wr(d, 0, fill(0x10));
	const out = await rd(d, 0, 5 * B);
	for (const [i, v] of [0x10, 0x11, 0x22, 0x33, 0x44].entries()) assert.deepEqual(out.subarray(i * B, (i + 1) * B), fill(v));
	assert.deepEqual(store.log.filter((l) => l[0] === "get"), [["get", [1, 2]]]);
	// Unaligned read across blocks.
	assert.deepEqual(await rd(d, 2 * B + 4000, 200), Uint8Array.from({ length: 200 }, (_, i) => (i < 96 ? 0x22 : 0x33)));
});

test("readahead: a block-by-block scan of stored blocks takes a few store reads", async () => {
	const stored: Record<number, Uint8Array> = {};
	for (let b = 100; b < 356; b++) stored[b] = fill(b & 0xff);
	const { d, store } = await openDisk(stored, new ZeroBase(1024 * B));
	for (let b = 100; b < 356; b++) assert.deepEqual(await rd(d, b * B, B), fill(b & 0xff), `block ${b}`);
	const gets = store.log.filter((l) => l[0] === "get").length;
	assert.ok(gets <= 8, `${gets} store reads for 256 sequential blocks`);
	assert.equal(d.ahead.size, 0, "consumed by the reads");
	assert.equal(d.mem.size, 0, "readahead does not fill the write overlay");
});

test("readahead: a write drops a block fetched ahead (fetched, and in flight)", async () => {
	const stored: Record<number, Uint8Array> = {};
	for (let b = 0; b < 16; b++) stored[b] = fill(b + 1);
	const { d } = await openDisk(stored);
	await rd(d, 0, B); // fetches 1..8 ahead
	assert.ok(d.ahead.has(3));
	await wr(d, 3 * B, fill(0xee));
	await d.flush(); // block 3 leaves memory; the store has the new record
	assert.equal(d.mem.has(3), false);
	assert.deepEqual(await rd(d, 3 * B, B), fill(0xee));
	await wr(d, 4 * B + 8, fill(0xdd, 8)); // a partial write uses the fetched block
	const want = fill(5);
	want.fill(0xdd, 8, 16);
	assert.deepEqual(await rd(d, 4 * B, B), want);


	const { d: d2, store: s2 } = await openDisk(stored);
	s2.holdReads = true;
	const r = rd(d2, 9 * B, B); // fetches 10.. ahead, held
	await tick();
	assert.ok(d2.aheadPending.has(11));
	await wr(d2, 11 * B, fill(0xcc));
	await d2.flush();
	s2.releaseRead();
	assert.deepEqual(await r, fill(10));
	assert.equal(d2.ahead.has(11), false, "the stale fetch of block 11 is not kept");
	assert.ok(d2.ahead.has(12));
	s2.holdReads = false;
	assert.deepEqual(await rd(d2, 11 * B, B), fill(0xcc));
	assert.deepEqual(await rd(d2, 12 * B, B), fill(13));
});

test("discard deletes the records on a zero base", async () => {
	const { d, store } = await openDisk({ 1: fill(1), 2: fill(2), 3: fill(3), 4: fill(4) });
	await d.discard(1 * B, 2 * B); // blocks 1, 2
	await d.writeZeroes(3 * B + 100, B - 100); // tail of block 3: partial, stays a record
	assert.deepEqual(await rd(d, B, 2 * B), new Uint8Array(2 * B));
	await d.flush();
	assert.deepEqual([...store.blocks.keys()].sort(), [3, 4]);
	assert.deepEqual([...d.stored].sort(), [3, 4]);
	assert.equal(d.mem.size, 0);
	assert.deepEqual(await rd(d, B, 2 * B), new Uint8Array(2 * B));
	const b3 = fill(3);
	b3.fill(0, 100);
	assert.deepEqual(store.blocks.get(3), b3);
	// Discarding a block that was never written stores nothing.
	await d.discard(30 * B, 4 * B);
	assert.equal(d.dirty.size, 0);
});

test("discard over a non-zero base stores an empty (zeros) record", async () => {
	const base = new SparseBase(16 * B, new Map([[1, fill(9)]]));
	const { d, store } = await openDisk({}, base);
	await d.discard(B, B);
	await d.flush();
	assert.equal(store.blocks.get(1)!.length, 0);
	assert.deepEqual(await rd(d, B, B), new Uint8Array(B));
});

test("discard of a block whose save is in flight still deletes it", async () => {
	const { d, store } = await openDisk();
	await wr(d, 6 * B, fill(6));
	store.holdSaves = true;
	const f1 = d.flush();
	await tick();
	await d.discard(6 * B, B);
	const f2 = d.flush();
	store.releaseSave();
	await f1;
	await tick();
	store.releaseSave();
	await f2;
	assert.equal(store.blocks.has(6), false);
	assert.deepEqual(await rd(d, 6 * B, B), new Uint8Array(B));
});

test("flushes are chained: an empty flush waits for the save in flight", async () => {
	const { d, store } = await openDisk();
	await wr(d, 0, fill(1));
	store.holdSaves = true;
	let f1done = false, f2done = false;
	const f1 = (d.flush() as Promise<unknown>).then(() => { f1done = true; });
	await tick();
	const f2 = d.flush();
	assert.ok(f2 instanceof Promise, "not synchronous while a save is pending");
	void (f2 as Promise<unknown>).then(() => { f2done = true; });
	await tick();
	assert.equal(f2done, false);
	store.releaseSave();
	await f1;
	await f2;
	assert.ok(f1done && f2done);
});

test("flush waits for in-flight async writes (steady generation, new generation, chaining)", async () => {
	// Steady generation (gen === storedGen): partial write to stored block + flush.
	{
		const { d, store } = await openDisk({ 5: fill(0xaa) });
		await wr(d, 0, fill(0x11));
		await d.flush();
		assert.equal(d.gen, d.storedGen);
		store.holdReads = true;
		const w = wr(d, 5 * B, fill(0x55, 512));
		assert.ok(w instanceof Promise);
		const mark = d.flushSeq;
		let synced = false;
		void d.whenFlushed(mark).then(() => { synced = true; });
		const f = d.flush();
		assert.ok(f instanceof Promise, "flush waits for the in-flight RMW");
		await tick();
		assert.equal(synced, false, "whenFlushed does not fire before the RMW finishes");
		store.releaseRead();
		await Promise.all([w, f]);
		await tick();
		assert.equal(synced, true);
		const want = fill(0xaa);
		want.fill(0x55, 0, 512);
		assert.deepEqual(store.blocks.get(5), want);
		assert.equal(d.dirty.has(5), false);
	}

	// First write of a new generation: one save carries both the block and meta.gen = 1.
	{
		const { d, store } = await openDisk({ 5: fill(0xaa) });
		store.holdReads = true;
		const w = wr(d, 5 * B, fill(0x77, 512));
		const f = d.flush();
		assert.ok(f instanceof Promise);
		await tick();
		assert.equal(store.log.filter(([op]) => op === "save").length, 0, "no empty save before RMW finishes");
		store.releaseRead();
		await Promise.all([w, f]);
		assert.deepEqual(store.log.filter(([op]) => op === "save"), [["save", [5], []]]);
		assert.equal(store.gen, 1);
		const want = fill(0xaa);
		want.fill(0x77, 0, 512);
		assert.deepEqual(store.blocks.get(5), want);
		assert.equal(d.dirty.has(5), false);
	}

	// A second flush issued while the first waits on busy still completes after the first.
	{
		const { d, store } = await openDisk({ 5: fill(0xaa) });
		store.holdReads = true;
		const w = wr(d, 5 * B, fill(0x33, 512));
		const order: number[] = [];
		const f1 = (d.flush() as Promise<unknown>).then(() => { order.push(1); });
		const f2 = d.flush();
		assert.ok(f2 instanceof Promise);
		const f2p = f2.then(() => { order.push(2); });
		await tick();
		assert.deepEqual(order, []);
		store.releaseRead();
		await Promise.all([w, f1, f2p]);
		assert.deepEqual(order, [1, 2]);
	}
});

test("flush waits for in-flight partial writeZeroes/discard and recovers after RMW read failure", async () => {
	// Partial writeZeroes and discard triggering async RMW.
	{
		const { d, store } = await openDisk({ 2: fill(0xaa), 3: fill(0xbb) });
		await wr(d, 0, fill(1));
		await d.flush();
		store.holdReads = true;
		const z = d.writeZeroes(2 * B + 512, 512);
		const disc = d.discard(3 * B, 512);
		assert.ok(z instanceof Promise && disc instanceof Promise);
		const f = d.flush();
		assert.ok(f instanceof Promise);
		await tick();
		assert.equal(store.blocks.get(2)![512], 0xaa);
		store.releaseRead();
		store.releaseRead();
		await Promise.all([z, disc, f]);
		const want2 = fill(0xaa);
		want2.fill(0, 512, 1024);
		const want3 = fill(0xbb);
		want3.fill(0, 0, 512);
		assert.deepEqual(store.blocks.get(2), want2);
		assert.deepEqual(store.blocks.get(3), want3);
		assert.equal(d.dirty.size, 0);
	}

	// Failed RMW read: flush does not hang, and later writes/flushes work normally.
	{
		const { d, store } = await openDisk({ 5: fill(0xaa) });
		await wr(d, 0, fill(1));
		await d.flush();
		const origGet = store.getBlocks.bind(store);
		const failRead = deferred<Map<number, Uint8Array>>();
		store.getBlocks = () => {
			store.getBlocks = origGet;
			return failRead.promise;
		};
		const w = wr(d, 5 * B, fill(0x44, 512));
		const f = d.flush();
		assert.ok(w instanceof Promise && f instanceof Promise);
		failRead.reject(new Error("read failed"));
		await assert.rejects(w, /read failed/);
		await f;
		assert.deepEqual(store.blocks.get(5), fill(0xaa));
		await wr(d, 5 * B, fill(0x66, 512));
		await d.flush();
		const want = fill(0xaa);
		want.fill(0x66, 0, 512);
		assert.deepEqual(store.blocks.get(5), want);
		assert.equal(d.dirty.has(5), false);
	}
});

test("discard survives replacement of a block during its first save", async () => {
	const { d, store } = await openDisk();
	await wr(d, 0, fill(1));
	store.holdSaves = true;
	const seal = d.snapshotSeal(); // takes the block synchronously
	await wr(d, 0, fill(2));
	await d.discard(0, B);
	store.holdSaves = false;
	store.releaseSave();
	await seal.done;
	assert.equal((await rd(d, 0, B))[0], 0);
	await d.flush();
	const reopened = await new CowDisk(d.base, { store }).open();
	assert.deepEqual(await rd(reopened, 0, B), fill(0));
});

test("a block written during its save keeps the newer data (frozen buffers)", async () => {
	const { d, store } = await openDisk();
	await wr(d, 0, fill(1));
	store.holdSaves = true;
	const f1 = d.flush();
	await tick();
	await wr(d, 10, fill(2, 10)); // partial write into the block being saved
	store.releaseSave();
	await f1;
	assert.deepEqual(store.blocks.get(0), fill(1), "the save got the old content");
	assert.ok(d.mem.has(0) && d.dirty.has(0), "the newer content stays in memory, dirty");
	const want = fill(1);
	want.fill(2, 10, 20);
	assert.deepEqual(await rd(d, 0, B), want);
	store.holdSaves = false;
	await d.flush();
	assert.deepEqual(store.blocks.get(0), want);
	assert.equal(d.mem.size, 0);
});

test("whenFlushed resolves only for a flush issued after the mark", async () => {
	const { d, store } = await openDisk();
	await wr(d, 0, fill(1));
	store.holdSaves = true;
	const f1 = d.flush();
	const mark = d.flushSeq;
	let synced = false;
	d.whenFlushed(mark).then(() => { synced = true; });
	await tick();
	store.releaseSave();
	await f1;
	await tick();
	assert.equal(synced, false, "the flush in flight at the mark does not count");
	const f2 = d.flush();
	await f2;
	await tick();
	assert.equal(synced, true);
});

test("without a store the overlay stays in memory", async () => {
	const d = new CowDisk(new ZeroBase(8 * B));
	await wr(d, B, fill(4));
	assert.equal(d.flush(), undefined);
	assert.deepEqual(await rd(d, B, B), fill(4));
	await d.discard(B, B);
	assert.equal(d.mem.size, 0);
	assert.equal(d.persistent, false);
});

test("export: the disk content as kwsparse", async () => {
	const { d, store } = await openDisk({ 1: fill(1), 2: fill(2) });
	await wr(d, 3 * B, fill(3));
	await d.discard(2 * B, B);
	const { parts, blocks } = await d.exportParts();
	assert.equal(blocks, 2);
	const bytes = new Uint8Array(await new Blob(parts).arrayBuffer());
	const img = decodeKwsparse(bytes);
	assert.deepEqual(img.indices, [1, 3]);
	assert.deepEqual(img.block(0), fill(1));
	assert.deepEqual(img.block(1), fill(3));
	assert.equal(store.blocks.size, 2, "export does not save");
});

test("zero blocks: aligned and unaligned views only examine their own bytes", () => {
	for (const [length, offset] of [[31, 1], [512, 4], [4096, 4], [65536, 4]] as const) {
		const buffer = new SharedArrayBuffer(length + offset + 4);
		const b = new Uint8Array(buffer, offset, length);
		new Uint8Array(buffer)[offset + length] = 0xff;
		assert.equal(isZeroBlock(b), true);
		for (const index of [0, Math.floor(length / 2), length - 1]) {
			b[index] = 0x80;
			assert.equal(isZeroBlock(b), false);
			b[index] = 0;
		}
		assert.equal(isZeroBlock(b), true);
	}
});

test("zero blocks: a span outside the view is refused", () => {
	const b = new Uint8Array(new ArrayBuffer(8192), 0, 4096);
	assert.equal(isZeroBytes(b, 0, 4096), true);
	for (const [offset, length] of [[0, 4100], [4, 4096], [-4, 4096], [0, -4], [0.5, 64]])
		assert.throws(() => isZeroBytes(b, offset!, length!), RangeError);
});

test("restoreSnapshotMemory copies nonzero chunks and clears stale destination bytes", () => {
	const chunk = 65536;
	const src = new Uint8Array(new ArrayBuffer(3 * chunk + 4), 4);
	const dst = new Uint8Array(src.length).fill(7);
	src[2 * chunk - 1] = 0x80;
	restoreSnapshotMemory(dst, src);
	assert.deepEqual(dst, src);
});

test("kwsparse round trip (zero blocks dropped, gzip, validation)", async () => {
	const rnd = (seed: number) => Uint8Array.from({ length: B }, (_, i) => (i * 31 + seed * 7) & 255);
	const blocks: Array<[number, Uint8Array]> = [[7, rnd(7)], [0, rnd(0)], [1000, rnd(3)], [5, new Uint8Array(B)]];
	const raw = encodeKwsparse({ size: 4096 * B, blocks });
	assert.equal(new TextDecoder().decode(raw.subarray(0, 8)), "KWSPARS1");
	const img = decodeKwsparse(raw);
	assert.equal(img.size, 4096 * B);
	assert.equal(img.blockSize, B);
	assert.deepEqual(img.indices, [0, 7, 1000]);
	assert.deepEqual(img.block(2), rnd(3));
	const img2 = await readKwsparse(gzipSync(raw));
	assert.deepEqual(img2.indices, img.indices);
	assert.deepEqual(img2.data, img.data);
	const bad = raw.slice();
	bad[0] = 0;
	assert.throws(() => decodeKwsparse(bad), /magic/);
	assert.throws(() => decodeKwsparse(raw.subarray(0, raw.length - 1)), /expected/);
	const oversized = raw.slice();
	new DataView(oversized.buffer).setBigUint64(8, (1n << 53n) + 1n, true);
	assert.throws(() => decodeKwsparse(oversized), /image size/);
	assert.throws(() => encodeKwsparse({ size: -1, blocks: [] }), /image size/);
	assert.throws(() => encodeKwsparse({ size: B, blockSize: 2 ** 32 + B, blocks: [] }), /block size/);
	assert.throws(() => encodeKwsparse({ size: 2 * B, blocks: [[5, rnd(1)]] }), /bad block index/);
	const base = SparseBase.fromKwsparse(img);
	assert.deepEqual(base.read(7 * B, B), rnd(7));
	assert.deepEqual(base.read(6 * B, B), new Uint8Array(B));
});

/** A module that only imports `unkernel` functions of type () -> (): the constructor reads its imports (which drivers the kernel has). */
function kernelModule(...names: string[]): WebAssembly.Module {
	const str = (s: string) => [s.length, ...new TextEncoder().encode(s)];
	const section = (id: number, body: number[]) => [id, body.length, ...body];
	const imports = names.flatMap((n) => [...str("unkernel"), ...str(n), 0, 0]);
	return new WebAssembly.Module(new Uint8Array([
		0, 0x61, 0x73, 0x6d, 1, 0, 0, 0,
		...section(1, [1, 0x60, 0, 0]),
		...section(2, [names.length, ...imports]),
	]));
}

function fakeKernel(disks: ConstructorParameters<typeof Kernel>[0]["disks"], module = kernelModule()) {
	const k = new Kernel({ module, disks, write: () => {}, log: () => {} });
	k.memory = new WebAssembly.Memory({ initial: 1 });
	k.irqAddr = 64;
	return k;
}
const irqBits = (k: Kernel) => k.dv().getUint32(k.irqAddr!, true);

const syncKernel = (disks: ConstructorParameters<typeof Kernel>[0]["disks"]) => fakeKernel(disks, kernelModule("wasm_sync_begin", "wasm_sync_end"));

test("requestSync: a flush before the kernel's sync ends does not count", async () => {
	const { d } = await openDisk();
	const k = syncKernel([d]);
	await wr(d, 0, fill(1));
	let result: boolean | undefined;
	const p = k.requestSync({ timeout: 2000 }).then((r) => (result = r));
	assert.equal(irqBits(k) & (1 << IRQ_SYNC), 1 << IRQ_SYNC);
	k.dv().setUint32(k.irqAddr!, irqBits(k) & ~(1 << IRQ_SYNC), true);
	await d.flush(); // the guest flushes for something else before its sync writes back
	await tick();
	assert.equal(result, undefined, "a flush is not the end of the sync");
	k.syncBegan();
	await wr(d, B, fill(2));
	await d.flush(); // the sync's writeback and flush
	k.syncEnded();
	assert.equal(await p, true);
});

test("requestSync: a sync that began before the request does not count", async () => {
	const { d } = await openDisk();
	const k = syncKernel([d]);
	k.syncBegan();
	let result: boolean | undefined;
	const p = k.requestSync({ timeout: 2000 }).then((r) => (result = r));
	k.syncEnded();
	await tick();
	assert.equal(result, undefined, "that sync may have passed the data before the request");
	k.syncBegan();
	k.syncEnded();
	assert.equal(await p, true);
});

test("requestSync starts no save of its own: a snapshot may seal the disks at any time", async () => {
	const { d, store } = await openDisk();
	const k = syncKernel([d]);
	const p = k.requestSync({ timeout: 2000 });
	k.syncBegan();
	await d.flush(); // the sync's flush
	await wr(d, B, fill(2)); // written after it, for the guest's next flush
	const saves = store.log.filter(([op]) => op === "save").length;
	k.syncEnded();
	assert.equal(await p, true);
	assert.equal(store.log.filter(([op]) => op === "save").length, saves);
	assert.equal(d.saving, null);
});

test("requestSync: false when the last flush before the sync ended failed", async () => {
	const { d, store } = await openDisk();
	const k = syncKernel([d]);
	await wr(d, 0, fill(1));
	store.failNext = 1;
	const p = k.requestSync({ timeout: 100 });
	k.syncBegan();
	await assert.rejects(d.flush() as Promise<unknown>, /simulated/); // the sync's flush
	k.syncEnded();
	assert.equal(await p, false);
});

test("requestSync with a kernel that does not report its sync: true after a later flush of every persistent disk", async () => {
	const { d } = await openDisk();
	const mem = new CowDisk(new ZeroBase(8 * B)); // not persistent: ignored
	const k = fakeKernel([d, mem]);
	await wr(d, 0, fill(1));
	const p = k.requestSync({ timeout: 2000 });
	assert.equal(irqBits(k) & (1 << IRQ_SYNC), 1 << IRQ_SYNC);
	// The kernel takes the request: clears the bit and syncs.
	k.dv().setUint32(k.irqAddr!, irqBits(k) & ~(1 << IRQ_SYNC), true);
	await d.flush();
	assert.equal(await p, true);
});

test("requestSync: false on a timeout, and the bit is cleared", async () => {
	const { d } = await openDisk();
	const k = fakeKernel([d]);
	const t0 = performance.now();
	assert.equal(await k.requestSync({ timeout: 50 }), false);
	assert.ok(performance.now() - t0 >= 45);
	assert.equal(irqBits(k) & (1 << IRQ_SYNC), 0);
	assert.equal(await fakeKernel([]).requestSync(), true, "no persistent disk: nothing to wait for");
});

test("FileDisk: sizes of 4 GiB and more, flush counting; createImageFromKwsparse", async () => {
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "kwblk-test-"));
	try {
		const size = 4 * 1024 * 1024 * 1024 + 8192; // above 2^32: `& ~511` would give 8192
		const blocks: Array<[number, Uint8Array]> = [[0, fill(1)], [size / B - 1, fill(2)]];
		const tpl = gzipSync(encodeKwsparse({ size, blocks }));
		const file = path.join(dir, "data.img");
		assert.deepEqual(await createImageFromKwsparse(file, tpl), { size, blocks: 2 });
		await assert.rejects(createImageFromKwsparse(file, tpl), /EEXIST/, "never replaces an existing image");
		assert.ok(fs.statSync(file).blocks * 512 < 1048576, "written sparse");
		const d = new FileDisk(file);
		try {
			assert.equal(d.size, size);
			assert.equal(d.persistent, true);
			const v = new Uint8Array(B);
			d.read(size - B, [v]);
			assert.deepEqual(v, fill(2));
			d.write(B, [fill(3)]);
			const mark = d.flushSeq;
			const synced = d.whenFlushed(mark);
			d.flush();
			await synced;
			assert.equal(d.flushSeq, mark + 1);
		} finally {
			d.close();
		}
		assert.equal(new FileDisk(file, { readOnly: true }).persistent, false);
	} finally {
		fs.rmSync(dir, { recursive: true, force: true });
	}
});

test("sparse image import and file-backed reads finish short transfers", async (t) => {
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "kwblk-short-"));
	t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
	const file = path.join(dir, "disk.img");
	const data = fill(5);
	const tpl = encodeKwsparse({ size: 2 * B, blocks: [[1, data]] });
	const write = fs.writeSync;
	t.mock.method(fs, "writeSync", (fd: number, buf: Uint8Array, at: number, len: number, pos: number) =>
		write(fd, buf, at, Math.min(509, len), pos));
	await createImageFromKwsparse(file, tpl);
	assert.deepEqual(fs.readFileSync(file).subarray(B), Buffer.from(data));
	const read = fs.readSync;
	t.mock.method(fs, "readSync", (fd: number, buf: Uint8Array, at: number, len: number, pos: number) =>
		read(fd, buf, at, Math.min(509, len), pos));
	const base = new FileBase(file);
	try {
		assert.deepEqual(base.read(B, B), data);
	} finally {
		base.close();
	}
	t.mock.method(fs, "writeSync", () => 0);
	const stalled = path.join(dir, "stalled.img");
	await assert.rejects(createImageFromKwsparse(stalled, tpl), /no progress/);
	assert.equal(fs.existsSync(stalled), false);
});

test("FileDisk gathers writes and scatters reads with one vectored call, including short transfers", (t) => {
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "kwblk-vector-"));
	const file = path.join(dir, "img");
	fs.writeFileSync(file, new Uint8Array(2 * B));
	const disk = new FileDisk(file);
	t.after(() => { disk.close(); fs.rmSync(dir, { recursive: true, force: true }); });
	const readv = fs.readvSync, writev = fs.writevSync;
	const read = t.mock.method(fs, "readvSync", (fd: number, buf: Uint8Array[], pos: number) =>
		readv(fd, [buf[0]!, buf[1]!.subarray(0, 511)], pos));
	const write = t.mock.method(fs, "writevSync", (fd: number, buf: Uint8Array[], pos: number) =>
		writev(fd, [buf[0]!, buf[1]!.subarray(0, 509)], pos));
	disk.write(0, [fill(1), fill(2)]);
	const a = fill(9), b = fill(9), c = fill(9);
	disk.read(0, [a, b, c]);
	assert.equal(write.mock.callCount(), 1);
	assert.equal(read.mock.callCount(), 1);
	assert.deepEqual(a, fill(1));
	assert.deepEqual(b, fill(2));
	assert.deepEqual(c, fill(0));
});

test("FileDisk.directRead: only a read-only image read through FileDisk's own read() names its descriptor; DirectBlocks counts failed reads too", () => {
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "kwblk-test-"));
	const open: Array<InstanceType<typeof FileDisk>> = [];
	try {
		const file = path.join(dir, "img");
		fs.writeFileSync(file, new Uint8Array(4 * B));
		const disk = <T extends InstanceType<typeof FileDisk>>(d: T) => (open.push(d), d);
		const ro = disk(new FileDisk(file, { readOnly: true }));
		assert.deepEqual(ro.directRead(), { kind: "fd", fd: ro.fd });
		assert.equal(disk(new FileDisk(file)).directRead(), undefined, "writable: through CPU 0");
		// Other CPUs would read the file directly, past the subclass's read().
		class Shifted extends FileDisk {
			override read(off: number, views: Uint8Array[]): void {
				super.read(off + B, views);
			}
		}
		assert.equal(disk(new Shifted(file, { readOnly: true })).directRead(), undefined, "read() overridden");

		// A request in "kernel memory" (kwblk_req, block.ts): dev, op, sector, bytes, one segment.
		const u8 = new Uint8Array(4096), dv = new DataView(u8.buffer);
		const req = (dev: number, op: number, sector: number, bytes: number) => {
			dv.setUint32(0, dev, true);
			dv.setUint32(4, op, true);
			dv.setBigUint64(8, BigInt(sector), true);
			dv.setBigUint64(16, BigInt(bytes), true);
			dv.setUint32(24, 1, true);
			dv.setBigUint64(32, 1024n, true);
			dv.setBigUint64(40, BigInt(bytes), true);
			return 0n;
		};
		const counters = new Float64Array(2), logs: string[] = [];
		const blocks = new DirectBlocks([{ dev: 0, size: 4 * B, spec: { kind: "fd", fd: -1 } }], () => () => { throw new Error("EIO"); }, counters);
		const submit = (r: bigint) => blocks.submit(dv, u8, r, (m) => logs.push(m));
		assert.equal(submit(req(1, 0, 0, B)), SUBMIT_DEFER, "a disk this CPU cannot read");
		assert.equal(submit(req(0, 1, 0, B)), SUBMIT_DEFER, "a write");
		assert.equal(submit(req(0, 0, 4 * B / 512, B)), -5, "past the end: -EIO");
		assert.deepEqual([...counters], [0, 0]);
		assert.equal(submit(req(0, 0, 0, B)), -5, "the read fails: -EIO");
		assert.deepEqual([...counters], [1, B], "counted as CPU 0's host counts its own");
		assert.equal(logs.length, 1);
	} finally {
		for (const d of open) d.close();
		fs.rmSync(dir, { recursive: true, force: true });
	}
});

test("CowDisk and BaseDisk: untouched ranges read directly through DiskBase.readInto; overlay writes fall back cleanly", async (t) => {
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "kwblk-direct-"));
	t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
	const file = path.join(dir, "base.img");
	const img = new Uint8Array(4 * B);
	for (let b = 0; b < 4; b++) img.set(fill(b + 1), b * B);
	fs.writeFileSync(file, img);

	const fileBase = new FileBase(file);
	t.after(() => fileBase.close());
	let readCalls = 0, readIntoCalls = 0;
	const spyBase: DiskBase = {
		size: fileBase.size,
		read(off, len) {
			readCalls++;
			return fileBase.read(off, len);
		},
		readInto(off, views) {
			readIntoCalls++;
			return fileBase.readInto(off, views);
		},
	};
	const cow = new CowDisk(spyBase);

	// Untouched multi-view read uses readInto directly without calling read().
	const v0 = new Uint8Array(B), v1 = new Uint8Array(B);
	await cow.read(0, [v0, v1]);
	assert.equal(readIntoCalls, 1);
	assert.equal(readCalls, 0);
	assert.deepEqual(v0, fill(1));
	assert.deepEqual(v1, fill(2));

	// Write block 1 to overlay; untouched blocks 2..3 still take readInto.
	await wr(cow, B, fill(0x99));
	const v2 = new Uint8Array(B), v3 = new Uint8Array(B);
	await cow.read(2 * B, [v2, v3]);
	assert.equal(readIntoCalls, 2);
	assert.equal(readCalls, 0);
	assert.deepEqual(v2, fill(3));
	assert.deepEqual(v3, fill(4));

	// Spanning written block 1 falls back and merges base + overlay.
	const mixed = await rd(cow, 0, 3 * B);
	assert.equal(readIntoCalls, 2);
	assert.equal(readCalls, 1);
	assert.deepEqual(mixed.subarray(0, B), fill(1));
	assert.deepEqual(mixed.subarray(B, 2 * B), fill(0x99));
	assert.deepEqual(mixed.subarray(2 * B, 3 * B), fill(3));

	// BaseDisk also forwards directly to readInto.
	const bd = new BaseDisk(spyBase);
	const bv0 = new Uint8Array(B), bv1 = new Uint8Array(B);
	await bd.read(B, [bv0, bv1]);
	assert.equal(readIntoCalls, 3);
	assert.equal(readCalls, 1);
	assert.deepEqual(bv0, fill(2));
	assert.deepEqual(bv1, fill(3));

	// ZeroBase.readInto zeroes views directly.
	const zcow = new CowDisk(new ZeroBase(2 * B));
	const zv = new Uint8Array(B).fill(0x5a);
	await zcow.read(0, [zv]);
	assert.deepEqual(zv, new Uint8Array(B));
});

test("CowDisk and BaseDisk: a base subclass that overrides only read() is not bypassed by the inherited readInto", async (t) => {
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "kwblk-override-"));
	t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
	const file = path.join(dir, "base.img");
	fs.writeFileSync(file, fill(1));

	class XorBase extends FileBase {
		override read(off: number, len: number): Uint8Array {
			return super.read(off, len).map((x) => x ^ 0xff);
		}
	}
	class OnesBase extends ZeroBase {
		override read(_off: number, len: number): Uint8Array {
			return new Uint8Array(len).fill(1);
		}
	}
	// Overriding both keeps the direct path.
	class BothBase extends OnesBase {
		override readInto(_off: number, views: Uint8Array[]): void {
			for (const v of views) v.fill(2);
		}
	}
	const xor = new XorBase(file);
	t.after(() => xor.close());
	const cases: Array<[DiskBase, Uint8Array]> = [
		[xor, fill(1).map((x) => x ^ 0xff)],
		[new OnesBase(B), new Uint8Array(B).fill(1)],
		[new BothBase(B), new Uint8Array(B).fill(2)],
	];
	for (const [base, want] of cases) {
		for (const disk of [new CowDisk(base), new BaseDisk(base)]) {
			const a = new Uint8Array(512), b = new Uint8Array(B - 512);
			await disk.read(0, [a, b]);
			assert.deepEqual(a, want.subarray(0, 512));
			assert.deepEqual(b, want.subarray(512));
		}
	}
});

// ---------------------------------------------------------------------------
// Machine snapshots: the disk side.

test("snapshots: a CowDisk's write generation starts with the first write after open and after each seal, and is saved with the blocks", async () => {
	const store = new FakeStore();
	store.gen = 4;
	const d = await new CowDisk(new ZeroBase(64 * B), { store, log: () => {} }).open();
	assert.equal(d.snapshotState().gen, 4, "the stored generation");
	assert.match(d.snapshotState().identity, /uid=fake-uid/);
	await wr(d, 0, fill(1));
	await wr(d, B, fill(2));
	assert.equal(d.snapshotState().gen, 5, "one new generation per session, not per write");
	assert.equal(store.gen, 4, "not saved before a flush");
	await d.flush();
	assert.equal(store.gen, 5, "saved in the same transaction as the blocks");
	const { state, done } = d.snapshotSeal();
	await done;
	assert.equal(state.gen, 5);
	await wr(d, 0, fill(3));
	assert.equal(d.snapshotState().gen, 6, "the first write after a seal");
	await d.flush();
	assert.equal(store.gen, 6);

	// A new session over the same store: the saved generation, until it writes.
	const d2 = await new CowDisk(new ZeroBase(64 * B), { store, log: () => {} }).open();
	assert.equal(snapshotDiskMismatch([d.snapshotState()], [d2]), null);
	await wr(d2, 0, fill(4));
	assert.match(snapshotDiskMismatch([d.snapshotState()], [d2]) ?? "", /written after the snapshot \(generation 7, the snapshot has 6\)/);
});

test("snapshots: a seal saves exactly the blocks written before it, even while the guest writes on", async () => {
	const { d, store } = await openDisk();
	await wr(d, 1 * B, fill(0xa1));
	store.holdSaves = true;
	const { state, done } = d.snapshotSeal();
	assert.equal(state.gen, 1);
	// The guest runs on while the seal's save is held.
	await wr(d, 1 * B, fill(0xb1));
	await wr(d, 2 * B, fill(0xb2));
	const fl = d.flush(); // chained after the seal's save
	await tick();
	assert.equal(store.saves.length, 1, "the flush waits for the seal");
	store.releaseSave();
	await done;
	assert.deepEqual(store.blocks.get(1), fill(0xa1), "the seal's content, not the later write");
	assert.equal(store.blocks.has(2), false);
	assert.equal(store.gen, 1);
	await tick();
	store.releaseSave();
	await fl;
	assert.deepEqual(store.blocks.get(1), fill(0xb1));
	assert.deepEqual(store.blocks.get(2), fill(0xb2));
	assert.equal(store.gen, 2);
	assert.deepEqual(await rd(d, 1 * B, B), fill(0xb1));
});

test("snapshots: a failed seal fails, and its blocks are saved by the next flush", async () => {
	const { d, store } = await openDisk();
	await wr(d, 3 * B, fill(9));
	store.failNext = 1;
	await assert.rejects(d.snapshotSeal().done, /simulated failure/);
	await d.flush();
	assert.deepEqual(store.blocks.get(3), fill(9));
});

test("snapshots: a CowDisk without a store can be in one only while unwritten, over a base with an identity", async () => {
	const base = Object.assign(new ZeroBase(8 * B), { identity: "img v1" });
	const d = new CowDisk(base);
	assert.deepEqual(d.snapshotState(), { name: "img v1", identity: "base img v1", gen: 0 });
	assert.equal(snapshotDiskMismatch([d.snapshotState()], [new CowDisk(base)]), null);
	await wr(d, 0, fill(1));
	assert.throws(() => d.snapshotState(), /keeps its writes in memory only/);
	assert.throws(() => d.snapshotSeal(), /keeps its writes in memory only/);
	assert.throws(() => new CowDisk(new ZeroBase(8 * B)).snapshotState(), /no identity/);
});

test("snapshots: a fork preserves discarded blocks and partial writes while each overlay can change", async () => {
	const base = Object.assign(new SparseBase(2 * B + 512, new Map([[0, fill(1)], [2, fill(2)]])), { identity: "base v1" });
	const original = new CowDisk(base);
	await original.discard(0, B);
	await wr(original, 2 * B + 511, Uint8Array.of(3));
	const { state } = original.forkSnapshotSeal();
	const encoded = encodeSnapshot({ version: 1, fingerprint: "test", memory64: false, memory: new Uint8Array(65536),
		monotonicMs: 0, consoleSize: 0, input: new Uint8Array(), disks: [state], devices: {} });
	assert.throws(() => decodeSnapshot(encoded.subarray(0, -1)), /invalid disk overlay length/);
	const saved = decodeSnapshot(encoded).disks[0]!;
	await wr(original, 0, fill(4));
	assert.equal(snapshotDiskMismatch([saved], [original]), null);
	assert.match(snapshotDiskMismatch([saved], [new CowDisk(Object.assign(new ZeroBase(base.size), { identity: "base v2" }))])!, /is not the disk/);
	const first = forkOf(original, saved.overlay!);
	const second = forkOf(original, saved.overlay!);
	await wr(first, 2 * B + 510, Uint8Array.of(5));
	assert.deepEqual(await rd(first, 2 * B + 510, 2), Uint8Array.of(5, 3));
	assert.deepEqual(await rd(second, 2 * B + 510, 2), Uint8Array.of(2, 3));
	assert.deepEqual(await rd(second, 0, B), fill(0));
	assert.deepEqual(await rd(original, 0, B), fill(4));
	const third = forkOf(original, saved.overlay!);
	assert.deepEqual(await rd(third, 2 * B + 510, 2), Uint8Array.of(2, 3));
});

test("snapshots: a fork shares the frozen blocks; a write copies only its block, in the source and in each fork", async () => {
	const base = Object.assign(new SparseBase(4 * B, new Map([[1, fill(1)]])), { identity: "base v1" });
	const source = new CowDisk(base);
	await wr(source, 0, fill(7));
	await wr(source, B + 10, Uint8Array.of(9));
	const { state } = source.forkSnapshotSeal();
	const overlay = state.overlay!;
	assert.deepEqual([...overlay.keys()], [0, 1]);
	// No data was copied: the snapshot holds the source's own buffers.
	assert.equal(overlay.get(0), source.mem.get(0));
	// The source writes on; the snapshot keeps the content at the seal.
	await wr(source, 10, Uint8Array.of(42));
	assert.notEqual(source.mem.get(0), overlay.get(0));
	assert.equal(overlay.get(0)![10], 7);
	const first = forkOf(source, overlay), second = forkOf(source, overlay);
	assert.equal(first.mem.get(1), overlay.get(1));
	assert.equal(second.mem.get(1), overlay.get(1));
	await wr(first, B + 10, Uint8Array.of(5));
	assert.notEqual(first.mem.get(1), overlay.get(1));
	assert.equal(second.mem.get(1), overlay.get(1));
	assert.deepEqual(await rd(first, B + 9, 3), Uint8Array.of(1, 5, 1));
	assert.deepEqual(await rd(second, B + 9, 3), Uint8Array.of(1, 9, 1));
	assert.deepEqual(await rd(second, 10, 1), Uint8Array.of(7));
	assert.deepEqual(await rd(source, 10, 1), Uint8Array.of(42));
	// A posted snapshot (structured clone) has its own buffers and forks the same way.
	const cloned = forkOf(source, structuredClone(overlay));
	assert.notEqual(cloned.mem.get(1), overlay.get(1));
	await wr(cloned, B + 10, Uint8Array.of(6));
	assert.deepEqual(await rd(cloned, B + 9, 3), Uint8Array.of(1, 6, 1));
	assert.deepEqual(await rd(second, B + 9, 3), Uint8Array.of(1, 9, 1));
	assert.throws(() => source.checkSnapshotOverlay(new Map([[4, fill(1)]])), /invalid block/);
	assert.throws(() => source.checkSnapshotOverlay(new Map([[0, new Uint8Array(5)]])), /invalid block/);
});

test("snapshots: a restore loads the overlay into the given disk in place, dropping its own writes, and leaves the snapshot reusable", async () => {
	const logs: string[] = [];
	const disk = new CowDisk(Object.assign(new ZeroBase(4 * B), { identity: "zero v1" }), { log: (m) => logs.push(m) });
	await wr(disk, 0, fill(5));
	const { state } = disk.forkSnapshotSeal();
	const overlay = state.overlay!;
	await wr(disk, 0, fill(6));
	await wr(disk, 2 * B, fill(8));
	const mem = disk.mem, log = disk.log;
	disk.loadSnapshotOverlay(disk.checkSnapshotOverlay(overlay));
	assert.equal(disk.mem, mem, "the same block map, so handles to the disk stay current");
	assert.equal(disk.log, log, "its options are kept");
	assert.equal(disk.mem.get(0), overlay.get(0), "the blocks are shared, not copied");
	assert.deepEqual(await rd(disk, 0, B), fill(5));
	assert.deepEqual(await rd(disk, 2 * B, B), fill(0), "a write made after the snapshot is dropped");
	await wr(disk, 3, Uint8Array.of(9));
	assert.deepEqual(overlay.get(0), fill(5), "a write after the restore copies its block");
	disk.loadSnapshotOverlay(disk.checkSnapshotOverlay(overlay));
	assert.deepEqual(await rd(disk, 0, B), fill(5), "the snapshot restores again");
	// A bad overlay is refused before the disk changes.
	await wr(disk, 0, fill(7));
	assert.throws(() => disk.checkSnapshotOverlay(new Map([[0, fill(1)], [9, fill(1)]])), /invalid block/);
	assert.deepEqual(await rd(disk, 0, B), fill(7));
	// An empty overlay leaves the disk as unwritten as a new one, so a plain snapshot works again.
	const empty = new CowDisk(disk.base).forkSnapshotSeal().state.overlay!;
	disk.loadSnapshotOverlay(disk.checkSnapshotOverlay(empty));
	assert.equal(disk.gen, 0);
	assert.doesNotThrow(() => disk.snapshotSeal());
});

/** A wasm module with just the exports a restore checks, to reach the disk part of Kernel.boot() without a kernel build. */
function stubKernelModule(): WebAssembly.Module {
	const str = (t: string) => [t.length, ...Buffer.from(t)];
	const section = (id: number, bytes: number[]) => [id, bytes.length, ...bytes];
	return new WebAssembly.Module(Uint8Array.from([
		0, 97, 115, 109, 1, 0, 0, 0,
		...section(1, [1, 0x60, 0, 0]),
		...section(2, [1, ...str("env"), ...str("memory"), 2, 0, 1]),
		...section(3, [1, 0]),
		...section(6, [1, 0x7f, 0, 0x41, 0, 0x0b]),
		...section(7, [3, ...str("wasm_host_irqs"), 3, 0, ...str("ret_from_fork"), 0, 0, ...str("kw_resume"), 0, 0]),
		...section(10, [1, 2, 0, 0x0b]),
	]));
}

test("snapshots: a refused restore leaves the caller's CowDisks as they were, and one disk object cannot take two overlays", async () => {
	const base = Object.assign(new ZeroBase(2 * B), { identity: "zero v1" });
	const sealed = async (byte: number) => { const d = new CowDisk(base); await wr(d, 0, fill(byte)); return d.forkSnapshotSeal().state; };
	const [a, b] = [await sealed(5), await sealed(7)];
	const restore = (disks: CowDisk[], states: DiskSnapshotState[], fingerprint: string, more: object = {}) => createKernel({
		kernel: stubKernelModule(), disks, vsock: false, log: () => {}, ...more,
		restore: { version: 1, cpus: 1, devices: {}, memory: new Uint8Array(65536), memory64: false, fingerprint, disks: states, input: new Uint8Array(0), monotonicMs: 0, consoleSize: null } as never,
	});
	const own = new CowDisk(base);
	await wr(own, B, fill(9));
	await assert.rejects(restore([own], [a], "another kernel"), /saved by another kernel build/);
	assert.deepEqual(await rd(own, B, B), fill(9), "the disk keeps its writes");
	assert.equal(own.mem.get(0), undefined);
	// Aborted while instantiating, before the guest starts.
	const ac = new AbortController();
	await assert.rejects(restore([own], [a], "", { signal: ac.signal, onProgress: (p: { stage: string }) => { if (p.stage === "instantiate") ac.abort(); } }), /aborted/);
	assert.deepEqual(await rd(own, B, B), fill(9), "an aborted restore leaves the disk as it was");
	const twice = new CowDisk(base);
	await assert.rejects(restore([twice, twice], [a, b], ""), /wdb: the same CowDisk is given for another disk/);
	assert.equal(twice.mem.size, 0);
});

test("snapshots: decodeSnapshot refuses an overlay whose records do not match its length", () => {
	const disk = new CowDisk(Object.assign(new ZeroBase(4 * B), { identity: "zero v1" }));
	disk.mem.set(0, fill(3));
	const { state } = disk.forkSnapshotSeal();
	const snap = { version: 1 as const, fingerprint: "test", memory64: false, memory: new Uint8Array(65536),
		monotonicMs: 0, consoleSize: 0, input: new Uint8Array(), disks: [state], devices: {} };
	const bytes = encodeSnapshot(snap);
	const at = bytes.length - (4 + 8 + B);
	assert.equal(new DataView(bytes.buffer).getUint32(at, true), 1);
	const bad = bytes.slice();
	new DataView(bad.buffer).setUint32(at, 2, true);
	assert.throws(() => decodeSnapshot(bad), /truncated snapshot disk overlay/);
	assert.deepEqual(decodeSnapshot(bytes).disks[0]!.overlay!.get(0), fill(3));
});

test("snapshots: a fork overlay read from a Node Buffer decodes, and a fork write never reaches the shared Buffer", async () => {
	const disk = new CowDisk(Object.assign(new ZeroBase(4 * B), { identity: "zero v1" }));
	disk.mem.set(1, fill(7));
	const { state } = disk.forkSnapshotSeal();
	const bytes = encodeSnapshot({ version: 1, fingerprint: "test", memory64: false, memory: new Uint8Array(65536),
		monotonicMs: 0, consoleSize: 0, input: new Uint8Array(), disks: [state], devices: {} });
	// readFile() gives a Buffer, often a view into a larger pool.
	const file = Buffer.concat([Buffer.alloc(24), Buffer.from(bytes)]).subarray(24);
	assert.deepEqual(decodeSnapshot(file).disks[0]!.overlay!.get(1), fill(7));
	const shared = Buffer.from(fill(7));
	const overlay = new Map([[1, shared as Uint8Array]]);
	const first = forkOf(disk, overlay), second = forkOf(disk, overlay);
	await wr(first, B + 3, Uint8Array.of(42));
	assert.equal(shared[3], 7);
	assert.deepEqual(await rd(second, B + 3, 1), Uint8Array.of(7));
	assert.deepEqual(await rd(first, B + 3, 1), Uint8Array.of(42));
});

test("snapshots: snapshotDiskMismatch names the disk that is missing, extra, another one, or written since", () => {
	const disk = (identity: string, gen: number): BlockDevice => ({
		size: B, read: () => {}, write: () => {},
		snapshotState: (): DiskSnapshotState => ({ name: identity, identity, gen }),
	});
	const saved = [disk("a", 1).snapshotState!(), disk("b", 2).snapshotState!()];
	assert.equal(snapshotDiskMismatch(saved, [disk("a", 1), disk("b", 2)]), null);
	assert.match(snapshotDiskMismatch(saved, [disk("a", 1)])!, /^disk wdb \(b\) is missing/);
	assert.match(snapshotDiskMismatch(saved, [disk("a", 1), disk("b", 2), disk("c", 0)])!, /^disk wdc was not in the snapshot/);
	assert.match(snapshotDiskMismatch(saved, [disk("a", 1), disk("x", 2)])!, /^disk wdb \(x\) is not the disk of the snapshot \(b\)$/);
	const stamped = (stamp: string): BlockDevice => ({ ...disk("a", 1), snapshotState: () => ({ name: "a", identity: "a", gen: 1, stamp }) });
	assert.match(snapshotDiskMismatch([stamped("t1").snapshotState!()], [stamped("t2")])!, /^disk wda \(a\) was changed by another program/);
	assert.match(snapshotDiskMismatch(saved, [disk("a", 2), disk("b", 2)])!, /^disk wda \(a\) was written after the snapshot/);
	assert.match(snapshotDiskMismatch(saved, [{ size: B, read: () => {}, write: () => {} }, disk("b", 2)])!, /^disk wda cannot be checked/);
});

test("snapshots: FileDisk keeps its write generation in a sidecar file once a snapshot included it", () => {
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "kwblk-snap-"));
	try {
		const file = path.join(dir, "disk.img");
		fs.writeFileSync(file, new Uint8Array(16 * B));
		const d = new FileDisk(file);
		d.write(0, [fill(1)]);
		assert.equal(d.gen, 1);
		assert.equal(fs.existsSync(`${file}.kwsnap`), false, "no sidecar before a snapshot");
		const s1 = d.snapshotSeal().state;
		const side = () => JSON.parse(fs.readFileSync(`${file}.kwsnap`, "utf8")) as { uid: string; gen: number };
		assert.deepEqual(side(), { uid: d.uid, gen: 1 });
		// Fail the metadata write twice, then let the same write succeed.
		fs.renameSync(d.sidecar, d.sidecar + ".saved");
		fs.mkdirSync(d.sidecar);
		try {
			const other = new FileDisk(file); // an unreadable sidecar: no identity, as before
			assert.equal(other.uid, undefined);
			other.close();
			for (let i = 0; i < 2; i++) {
				assert.throws(() => d.write(B, [fill(2)]), /EISDIR/);
				assert.equal(d.snapshotState().gen, s1.gen);
				assert.equal(fs.readFileSync(file)[B], 0);
			}
		} finally {
			fs.rmdirSync(d.sidecar);
			fs.renameSync(d.sidecar + ".saved", d.sidecar);
		}
		d.write(B, [fill(2)]);
		assert.equal(side().gen, 2, "stored before the data, on the first write after the seal");
		d.write(2 * B, [fill(3)]);
		assert.equal(side().gen, 2);
		d.close();

		const d2 = new FileDisk(file);
		assert.equal(d2.gen, 2);
		assert.match(snapshotDiskMismatch([s1], [d2])!, /written after the snapshot \(generation 2, the snapshot has 1\)/);
		const s2 = d2.snapshotSeal().state;
		d2.close();
		const d3 = new FileDisk(file);
		assert.equal(snapshotDiskMismatch([s2], [d3]), null, "unchanged since the seal");
		d3.close();

		// Another program writes the image: the identity (size, mtime) changes.
		const fd = fs.openSync(file, "r+");
		fs.writeSync(fd, fill(7), 0, B, 5 * B);
		fs.futimesSync(fd, new Date(Date.now() + 5000), new Date(Date.now() + 5000));
		fs.closeSync(fd);
		const d4 = new FileDisk(file);
		assert.match(snapshotDiskMismatch([s2], [d4])!, /was changed by another program after the snapshot/);
		d4.close();

		const ro = new FileDisk(file, { readOnly: true });
		const r1 = ro.snapshotSeal().state;
		ro.close();
		const ro2 = new FileDisk(file, { readOnly: true });
		assert.equal(snapshotDiskMismatch([r1], [ro2]), null);
		ro2.close();
	} finally {
		fs.rmSync(dir, { recursive: true, force: true });
	}
});

test("snapshots: of two FileDisks of one image at one generation, only the first to write it goes on", () => {
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "kwblk-snap-"));
	try {
		const file = path.join(dir, "disk.img");
		fs.writeFileSync(file, new Uint8Array(16 * B));
		const d = new FileDisk(file);
		const snap = d.snapshotSeal().state;
		d.close();
		// Two machines restored from the snapshot: both find the disk as it was.
		const a = new FileDisk(file), b = new FileDisk(file);
		assert.equal(snapshotDiskMismatch([snap], [a]), null);
		assert.equal(snapshotDiskMismatch([snap], [b]), null);
		a.write(0, [fill(1)]);
		const taken = /another machine has written this image or taken a snapshot of it/;
		for (let i = 0; i < 2; i++) assert.throws(() => b.write(0, [fill(2)]), taken);
		assert.throws(() => b.snapshotSeal(), taken);
		assert.equal(fs.readFileSync(file)[0], 1, "the first one's data");
		// The first goes on, through a snapshot of its own too.
		a.write(B, [fill(1)]);
		const s2 = a.snapshotSeal().state;
		a.write(2 * B, [fill(1)]);
		assert.equal(a.gen, s2.gen + 1);
		assert.deepEqual(JSON.parse(fs.readFileSync(a.sidecar, "utf8")), { uid: a.uid, gen: a.gen });
		a.close();
		b.close();
		assert.deepEqual(fs.readdirSync(dir).sort(), ["disk.img", "disk.img.kwsnap"], "no lock left");
	} finally {
		fs.rmSync(dir, { recursive: true, force: true });
	}
});

test("snapshots: a FileDisk takes over the sidecar lock of a process that died with it", (t) => {
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "kwblk-snap-"));
	try {
		const file = path.join(dir, "disk.img");
		fs.writeFileSync(file, new Uint8Array(16 * B));
		const d = new FileDisk(file);
		d.snapshotSeal();
		fs.writeFileSync(`${d.sidecar}.lock`, "");
		// A clock that goes 100 ms on each time it is read, so the wait is short.
		let clock = 0;
		const now = t.mock.method(performance, "now", () => (clock += 100));
		d.write(0, [fill(1)]);
		now.mock.restore();
		assert.ok(clock > 5000, "not before the lock has been there for a while");
		assert.equal(d.gen, 1);
		assert.equal(fs.existsSync(`${d.sidecar}.lock`), false);
		d.close();
	} finally {
		fs.rmSync(dir, { recursive: true, force: true });
	}
});

test("snapshots: a FileDisk whose sidecar was written but not synced can write again", (t) => {
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "kwblk-snap-"));
	try {
		const file = path.join(dir, "disk.img");
		fs.writeFileSync(file, new Uint8Array(16 * B));
		const d = new FileDisk(file);
		const snap = d.snapshotSeal().state;
		const other = new FileDisk(file);
		const sync = t.mock.method(fs, "fdatasyncSync", () => { throw new Error("sync failed"); });
		for (let i = 0; i < 2; i++) assert.throws(() => d.write(0, [fill(1)]), /sync failed/);
		assert.equal(fs.readFileSync(file)[0], 0, "no data before its generation is durable");
		sync.mock.restore();
		d.write(0, [fill(1)]);
		assert.equal(fs.readFileSync(file)[0], 1);
		assert.ok(d.gen > snap.gen);
		assert.deepEqual(JSON.parse(fs.readFileSync(d.sidecar, "utf8")), { uid: d.uid, gen: d.gen });
		assert.throws(() => other.write(0, [fill(2)]), /another machine has written this image/);
		d.close();
		other.close();
	} finally {
		fs.rmSync(dir, { recursive: true, force: true });
	}
});

test("snapshots: of two FileDisks that wait for one stale sidecar lock, only one writes", async () => {
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "kwblk-snap-"));
	try {
		const file = path.join(dir, "disk.img");
		fs.writeFileSync(file, new Uint8Array(16 * B));
		const d = new FileDisk(file);
		d.snapshotSeal();
		d.close();
		const lock = `${d.sidecar}.lock`;
		fs.writeFileSync(lock, "");
		// Worker 0 stops right before it removes the stale lock, until worker 1
		// has passed the generation check; worker 1 stops there until worker 0
		// is done. Each goes on after a while if the other cannot get there.
		// Once both have found the stale lock, their clocks jump past the wait
		// for it; any later lock is waited for in real time.
		const flags = new Int32Array(new SharedArrayBuffer(12)); // worker 1 checked, worker 0 done, workers at the stale lock
		const code = `
			const { parentPort, workerData: { url, file, sidecar, lock, flags, id } } = require("node:worker_threads");
			const fs = require("node:fs");
			const set = (i) => { Atomics.store(flags, i, 1); Atomics.notify(flags, i); };
			const { rmSync, openSync } = fs;
			let stopped = false;
			if (id === 0) fs.rmSync = (p, o) => {
				if (p === lock && !stopped) { stopped = true; Atomics.wait(flags, 0, 0, 2000); }
				return rmSync(p, o);
			};
			else fs.openSync = (p, ...a) => {
				if (p === sidecar && a[0] === "w") { set(0); Atomics.wait(flags, 1, 0, 2000); }
				return openSync(p, ...a);
			};
			import(url).then(({ FileDisk }) => {
				const disk = new FileDisk(file);
				const now = performance.now.bind(performance);
				let reads = 0; // the first is before the lock is tried, the second after it was found
				performance.now = () => {
					if (++reads === 2) {
						if (Atomics.add(flags, 2, 1) === 0) Atomics.wait(flags, 2, 1);
						else Atomics.notify(flags, 2);
					}
					return now() + (reads > 2 ? 5001 : 0);
				};
				let error = null;
				try { disk.write(0, [new Uint8Array(512).fill(id + 1)]); } catch (e) { error = e.message; }
				if (id === 0) set(1);
				disk.close();
				parentPort.postMessage(error);
			});`;
		const url = new URL("../js/node/disk.ts", import.meta.url).href;
		const errors = await Promise.all([0, 1].map((id) => new Promise<string | null>((resolve, reject) => {
			const w = new Worker(code, { eval: true, workerData: { url, file, sidecar: d.sidecar, lock, flags, id } });
			w.once("message", resolve);
			w.once("error", reject);
		})));
		const refused = errors.filter((e) => e !== null);
		assert.equal(refused.length, 1, "exactly one is refused");
		assert.match(refused[0]!, /another machine has written this image/);
		assert.equal(fs.readFileSync(file)[0], errors.indexOf(null) + 1, "the other one's data");
		assert.deepEqual(fs.readdirSync(dir).sort(), ["disk.img", "disk.img.kwsnap"], "no lock left");
	} finally {
		fs.rmSync(dir, { recursive: true, force: true });
	}
});

test("HttpBase keeps a range only if its Content-Range is the interval it asked for", async (t) => {
	// A 10-byte image (byte i is i + 1) in chunks of 4. `lie` makes the server
	// answer with another interval of the same length and the right total size.
	const img = Uint8Array.from({ length: 10 }, (_, i) => i + 1);
	let lie: string | undefined, short = false, etag: string | undefined = '"disk"';
	const asked: string[] = [];
	t.mock.method(globalThis, "fetch", async (_url: string, init?: RequestInit) => {
		const range = new Headers(init?.headers).get("range")!;
		asked.push(range);
		const [s, e] = /bytes=(\d+)-(\d+)/.exec(range)!.slice(1).map(Number) as [number, number];
		const cr = lie ?? `bytes ${s}-${Math.min(e, img.length - 1)}/${img.length}`;
		const [rs, re] = /(\d+)-(\d+)/.exec(cr)!.slice(1).map(Number) as [number, number];
		const body = img.slice(rs, re + 1 - (short ? 1 : 0));
		return new Response(body, { status: 206, headers: { "content-range": cr, ...(etag && { etag }) } });
	});
	const url = "https://example.invalid/disk";
	const open = (o: Parameters<typeof HttpBase.open>[1] = {}) => HttpBase.open(url, { chunkSize: 4, readAhead: false, log: () => {}, ...o });

	lie = "bytes 4-7/10"; // asked for chunk 0
	await assert.rejects(open({ strict: true }), /range 0-3: HTTP 206, Content-Range bytes 4-7\/10/);
	lie = undefined;

	// A body shorter than its Content-Range opens, but chunk 0 is read again.
	short = true;
	const s = await open({ strict: true });
	short = false;
	assert.equal(s.chunks.has(0), false);
	assert.deepEqual(await s.read(0, 4), img.subarray(0, 4));

	// Lazy reads: chunk 0 given for chunk 1 fails the read and is not kept.
	lie = "bytes 0-3/10";
	await assert.rejects(async () => s.read(4, 4), /range 4-7/);
	assert.equal(s.chunks.has(1), false);
	lie = undefined;
	assert.deepEqual(await s.read(4, 4), img.subarray(4, 8));
	// A response without the validator is still taken, as before; the last chunk ends at EOF.
	etag = undefined;
	assert.deepEqual(await s.read(8, 2), img.subarray(8, 10));
	assert.equal(asked.at(-1), "bytes=8-9");

	// Also without strict or a validator (no check at all before).
	const n = await open();
	lie = "bytes 0-3/10";
	await assert.rejects(async () => n.read(4, 4), /range 4-7/);
	lie = undefined;
	assert.deepEqual(await n.read(4, 4), img.subarray(4, 8));

	// The prefetch: a misplaced range is dropped, and the read goes lazily.
	etag = '"disk"';
	lie = "bytes 0-3/10"; // right for open()'s chunk 0, wrong for the prefetch's 4-7
	const p = await open({ prefetch: 8 });
	await settled(p);
	lie = undefined;
	assert.equal(p.stats.prefetchState, "failed");
	assert.equal(p.chunks.has(1), false);
	assert.deepEqual(await p.read(4, 4), img.subarray(4, 8));
});

// HttpBase read-ahead (HttpBaseOptions.readAhead), against a local server
// that answers single Range requests from a pattern image and records them.
const KiB = 1024, CS = 256 * KiB;

async function rangeServer(size: number, { fail, hold, holdEnd, cut, etag = () => '"img"', total = () => size }: { fail?: (start: number, end: number) => boolean; hold?: (start: number, end: number) => Promise<void> | undefined; holdEnd?: (start: number, end: number) => Promise<void> | undefined; cut?: (start: number, end: number) => boolean; etag?: () => string; total?: () => number } = {}) {
	const img = new Uint8Array(size);
	for (let i = 0; i < size; i++) img[i] = (i * 7 + (i >> 12)) & 255;
	const ranges: Array<[number, number]> = [];
	const server = http.createServer(async (req, res) => {
		const m = /^bytes=(\d+)-(\d+)$/.exec(req.headers.range ?? "");
		if (!m) { res.writeHead(200, { "content-length": size, etag: etag() }); res.end(img); return; }
		const start = Number(m[1]), end = Math.min(size - 1, Number(m[2]));
		ranges.push([start, end + 1]);
		if (fail?.(start, end + 1)) { res.writeHead(500); res.end(); return; }
		const tail = holdEnd?.(start, end + 1);
		if (tail) {
			// Every byte, then the chunked body's end only later.
			res.writeHead(206, { "content-range": `bytes ${start}-${end}/${total()}`, etag: etag() });
			res.write(img.subarray(start, end + 1));
			await tail;
			res.end();
			return;
		}
		res.writeHead(206, { "content-range": `bytes ${start}-${end}/${total()}`, "content-length": end - start + 1, etag: etag() });
		const wait = hold?.(start, end + 1);
		if (cut?.(start, end + 1)) {
			// The first chunk, then the connection drops: a body cut mid-stream.
			res.write(img.subarray(start, start + CS), () => res.destroy());
		} else if (wait) {
			res.write(img.subarray(start, start + CS));
			await wait;
			res.end(img.subarray(start + CS, end + 1));
		} else res.end(img.subarray(start, end + 1));
	});
	await new Promise<void>((r) => server.listen(0, "127.0.0.1", r));
	const url = `http://127.0.0.1:${(server.address() as { port: number }).port}/img`;
	return { img, ranges, url, close: () => new Promise<void>((r) => { server.closeAllConnections(); server.close(() => r()); }) };
}

/** Until no fetch is in flight (a read-ahead may still run after the reads). */
async function settled(b: HttpBase) {
	while (b.pending.size) await Promise.allSettled([...b.pending.values()]);
}

/** Read [from, to) in `step` pieces, one after the other, checking the bytes. */
async function readSeq(b: HttpBase, img: Uint8Array, from: number, to: number, step = 128 * KiB) {
	for (let off = from; off < to; off += step) {
		const got = await b.read(off, Math.min(step, to - off));
		assert.deepEqual(got, img.subarray(off, Math.min(off + step, to)), `bytes at ${off}`);
	}
}

test("HttpBase read-ahead: a sequential reader gets growing windows ahead of it, and the bytes are right", async () => {
	const s = await rangeServer(16 * 1024 * KiB);
	try {
		const b = await HttpBase.open(s.url, { prefetch: false, strict: true });
		await readSeq(b, s.img, CS, 12 * 1024 * KiB);
		await settled(b);
		// 11.75 MiB: 47 chunks. Without read-ahead every chunk is a request of its own.
		assert.ok(b.stats.aheadRequests >= 3, `read-ahead requests: ${b.stats.aheadRequests}`);
		assert.ok(b.stats.lazyRequests <= 3, `lazy requests: ${b.stats.lazyRequests}`);
		const sizes = s.ranges.slice(1).map(([a, e]) => (e - a) / CS);
		assert.equal(Math.max(...sizes), 16, `request sizes in chunks: ${sizes}`);
		// Never more than the window past what was read.
		assert.ok(Math.max(...s.ranges.map(([, e]) => e)) <= 16 * 1024 * KiB);
		assert.equal(b.stats.bytes, s.ranges.reduce((n, [a, e]) => n + e - a, 0));
	} finally {
		await s.close();
	}
});

test("HttpBase read-ahead: scattered reads fetch only their own chunks; readAhead: false turns it off", async () => {
	const s = await rangeServer(16 * 1024 * KiB);
	try {
		const b = await HttpBase.open(s.url, { prefetch: false });
		for (const c of [9, 3, 30, 17, 50]) assert.deepEqual(await b.read(c * CS + 100, 4096), s.img.subarray(c * CS + 100, c * CS + 4196));
		assert.equal(b.stats.aheadRequests, 0);
		assert.equal(b.stats.lazyRequests, 5);
		const off = await HttpBase.open(s.url, { prefetch: false, readAhead: false });
		await readSeq(off, s.img, 0, 2 * 1024 * KiB);
		await settled(off);
		assert.equal(off.stats.aheadRequests, 0);
		assert.equal(off.stats.lazyRequests, 7);   // chunk 0 came with open()
	} finally {
		await s.close();
	}
});

test("HttpBase read-ahead: a failed read-ahead leaves its chunks to lazy reads, which still fail loudly", async () => {
	let failAll = false;
	const s = await rangeServer(8 * 1024 * KiB, { fail: (a, e) => failAll || e - a > 2 * CS });   // every read-ahead (4+ chunks) fails
	try {
		const logs: string[] = [];
		const b = await HttpBase.open(s.url, { prefetch: false, log: (m) => logs.push(m) });
		await readSeq(b, s.img, 0, 4 * 1024 * KiB);
		await settled(b);
		assert.ok(b.stats.aheadRequests >= 1);
		assert.ok(logs.some((m) => /read-ahead .* failed/.test(m)), logs.join("\n"));
		failAll = true;
		await assert.rejects(async () => b.read(30 * CS, 4096), /HTTP 500/);
	} finally {
		await s.close();
	}
});

test("HttpBase read-ahead: chunks arrive streamed, so a read waits only for its own bytes", async () => {
	const gate = deferred();
	const s = await rangeServer(8 * 1024 * KiB, { hold: (a, e) => (e - a > CS ? gate.promise : undefined) });
	try {
		const b = await HttpBase.open(s.url, { prefetch: false });
		await b.read(4 * CS, 4096);   // chunk 4: lazy (chunk 3 is not here)
		await b.read(5 * CS, 4096);   // chunk 5: lazy, after chunk 4: read-ahead of chunks 6-9, held after chunk 6
		await until(() => s.ranges.at(-1)?.[0] === 6 * CS);   // read() does not wait for the read-ahead request
		assert.deepEqual(s.ranges.at(-1), [6 * CS, 10 * CS]);
		const r6 = await Promise.race([Promise.resolve(b.read(6 * CS, 4096)), new Promise((r) => setTimeout(() => r("timeout"), 2000))]);
		assert.deepEqual(r6, s.img.subarray(6 * CS, 6 * CS + 4096));
		const r7 = b.read(7 * CS, 4096);
		assert.ok(r7 instanceof Promise);
		gate.resolve();
		assert.deepEqual(await r7, s.img.subarray(7 * CS, 7 * CS + 4096));
		await settled(b);
	} finally {
		gate.resolve();
		await s.close();
	}
});

test("HttpBase: without cacheTurns a chunk's readers resume when its bytes are in, not at the end of the response", async () => {
	const MiB = 1024 * KiB;
	const gate = deferred();
	const s = await rangeServer(8 * MiB, { holdEnd: (a, e) => (e - a > CS ? gate.promise : undefined) });
	const late = (p: unknown) => Promise.race([Promise.resolve(p), new Promise((r) => setTimeout(() => r("timeout"), 2000))]);
	try {
		// The prefetch [256 KiB, 1 MiB): a read of its last chunk.
		const b = await HttpBase.open(s.url, { prefetch: MiB });
		assert.deepEqual(await late(b.read(MiB - 4096, 4096)), s.img.subarray(MiB - 4096, MiB));
		// Chunk 4, right after the prefetch, and its read-ahead window, chunks 5-8: a read of its last chunk.
		await b.read(4 * CS, 4096);
		while (!s.ranges.some(([a, e]) => a === 5 * CS && e === 9 * CS)) await new Promise((r) => setTimeout(r, 5));
		assert.deepEqual(await late(b.read(8 * CS, 4096)), s.img.subarray(8 * CS, 8 * CS + 4096));
		gate.resolve();
		await settled(b);
	} finally {
		gate.resolve();
		await s.close();
	}
});

// HttpBaseOptions.ignoreValidator (#239): a host whose edge nodes give one
// file different ETags (GitHub Pages). The server answers open()'s request
// with one ETag and every later one with another, like a sibling node.
test("HttpBase ignoreValidator: ranges with another node's ETag read, strict or not; without it they fail; a changed size still fails", async () => {
	const MiB = 1024 * KiB;
	let first = true, size = 2 * MiB;
	const s = await rangeServer(2 * MiB, { etag: () => (first ? ((first = false), '"6b0c9dc8-200000"') : '"6b0c9dc7-200000"'), total: () => size });
	try {
		for (const strict of [false, true]) {
			first = true;
			const b = await HttpBase.open(s.url, { prefetch: false, readAhead: false, strict });
			await assert.rejects(async () => b.read(3 * CS, 4096), /changed since it was opened/, `strict ${strict}`);
		}
		for (const strict of [false, true]) {
			first = true;
			const b = await HttpBase.open(s.url, { prefetch: MiB, readAhead: false, strict, ignoreValidator: true });
			await readSeq(b, s.img, 0, 2 * MiB);
			await settled(b);
			assert.equal(b.stats.prefetchState, "done", `strict ${strict}`);
			assert.equal(b.identity, `${s.url} ${2 * MiB} `);
		}
		first = true;
		const b = await HttpBase.open(s.url, { prefetch: false, readAhead: false, strict: true, ignoreValidator: true });
		size = 3 * MiB;
		await assert.rejects(async () => b.read(3 * CS, 4096), /changed since it was opened/);
	} finally {
		await s.close();
	}
});

// The distro header's background field and HttpBase's background tier
// (HttpBaseOptions.background).
test("readDistroHeader: a 136-byte header adds background; the 128-byte one has none", async () => {
	const { readDistroHeader } = await import("../js/core/block.ts");
	const head = (len: number, size: number, prefetch: number, background?: number) => {
		const b = new Uint8Array(256), dv = new DataView(b.buffer);
		b.set(new TextEncoder().encode("KWDISTRO"));
		dv.setUint32(8, 1, true);
		dv.setUint32(12, len, true);
		dv.setBigUint64(16, BigInt(size), true);
		dv.setBigUint64(24, BigInt(prefetch), true);
		b.set(new TextEncoder().encode("debian"), 32);
		b.set(new TextEncoder().encode("debian-13-x"), 64);
		if (background !== undefined) dv.setBigUint64(128, BigInt(background), true);
		return b;
	};
	const MiB = 1024 * KiB;
	assert.deepEqual(readDistroHeader(head(128, 72 * MiB, 3 * MiB, 20 * MiB), 72 * MiB),
		{ size: 72 * MiB, prefetch: 3 * MiB, background: 0, distro: "debian", image: "debian-13-x" });
	assert.equal(readDistroHeader(head(136, 72 * MiB, 3 * MiB, 20 * MiB), 72 * MiB)?.background, 20 * MiB);
	assert.equal(readDistroHeader(head(136, 72 * MiB, 3 * MiB, 99 * MiB))?.background, 72 * MiB);   // capped at the size
	assert.equal(readDistroHeader(head(136, 72 * MiB, 3 * MiB, 2 * MiB))?.background, 0);   // not past the prefetch: none
	assert.equal(readDistroHeader(head(136, 72 * MiB, 3 * MiB, 20 * MiB).subarray(0, 128))?.background, 0);
});

test("HttpBase background: only once the guest reads in it, [prefetch, background) comes in sequential pieces; reads in it need no request", async () => {
	const MiB = 1024 * KiB;
	const s = await rangeServer(8 * MiB);
	try {
		const b = await HttpBase.open(s.url, { prefetch: MiB, background: 6 * MiB, maxRequest: 2 * MiB, readAhead: false });
		assert.equal(b.stats.background, 6 * MiB);
		// Not for reads in the prefetch or past the warm set (a boot, other files), however long it waits.
		await b.read(4096, 4096);
		await b.read(7 * MiB, 4096);
		await new Promise((r) => setTimeout(r, 1600));
		assert.equal(b.stats.backgroundState as string, "waiting");
		assert.deepEqual(s.ranges, [[0, CS], [CS, MiB], [7 * MiB, 7 * MiB + CS]]);
		// A read in it starts it right away: its own chunk comes lazily, the tier skips that one.
		await b.read(MiB + 4096, 4096);
		const t0 = Date.now();
		while (b.stats.backgroundState !== "done") {
			assert.ok(!["failed", "skipped"].includes(b.stats.backgroundState), b.stats.backgroundState);
			assert.ok(Date.now() - t0 < 10000, `background: ${b.stats.backgroundState}`);
			await new Promise((r) => setTimeout(r, 50));
		}
		assert.deepEqual(s.ranges.slice(3).sort((x, y) => x[0] - y[0]),
			[[MiB, MiB + CS], [MiB + CS, 3 * MiB], [3 * MiB, 5 * MiB], [5 * MiB, 6 * MiB]]);
		assert.equal(b.stats.backgroundBytes, 5 * MiB - CS);
		const n = s.ranges.length;
		for (const off of [MiB, 3 * MiB - 100, 6 * MiB - 4096]) {
			const got = b.read(off, 4096);
			assert.ok(!(got instanceof Promise), `read at ${off} is cached`);
			assert.deepEqual(got, s.img.subarray(off, off + 4096));
		}
		assert.equal(s.ranges.length, n);
		// background: false, or prefetch: false without a background option: none.
		for (const opts of [{ prefetch: MiB, background: false as const }, { prefetch: false as const }]) {
			const off = await HttpBase.open(s.url, { ...opts, readAhead: false });
			assert.equal(off.stats.backgroundState, "none");
		}
	} finally {
		await s.close();
	}
});

test("HttpBase background: a read in it before the prefetch settled starts it after the prefetch, and the tier skips chunks reads fetched", async () => {
	const MiB = 1024 * KiB;
	let release!: () => void;
	const gate = new Promise<void>((r) => (release = r));
	const s = await rangeServer(8 * MiB, { hold: (start) => (start === CS ? gate : undefined) });
	try {
		const b = await HttpBase.open(s.url, { prefetch: MiB, background: 4 * MiB, maxRequest: 4 * MiB, readAhead: false });
		for (let i = 0; i < 4; i++) await b.read(MiB + i * CS, 4096);
		await new Promise((r) => setTimeout(r, 300));
		assert.equal(b.stats.backgroundState as string, "waiting");
		release();
		const t0 = Date.now();
		while (b.stats.backgroundState !== "done") {
			assert.ok(Date.now() - t0 < 10000, `background: ${b.stats.backgroundState}`);
			await new Promise((r) => setTimeout(r, 50));
		}
		// Chunks 4-7 came lazily: the tier asks only for chunks 8-15.
		assert.deepEqual(s.ranges.at(-1), [MiB + 4 * CS, 4 * MiB]);
		assert.deepEqual(b.read(4 * MiB - 4096, 4096), s.img.subarray(4 * MiB - 4096, 4 * MiB));
	} finally {
		release();
		await s.close();
	}
});

// The browser's HTTP cache (HttpBase #get, cacheTurns): Chrome lets one request
// at a time use a URL's cache entry. Node has no HTTP cache: this pins the URLs
// and the cache modes.
test("HttpBase cacheTurns: each maxRequest block has a URL of its own; one request at a time uses each, another skips the cache, a stream waits; the ETag check stays", async (t) => {
	const MiB = 1024 * KiB;
	let gate = deferred(), etag = '"img"';
	const holds = new Set([MiB, 6 * MiB]);
	const s = await rangeServer(8 * MiB, { hold: (a) => (holds.has(a) ? gate.promise : undefined), etag: () => etag });
	const real = globalThis.fetch;
	const asked: string[] = [];
	t.mock.method(globalThis, "fetch", (url: string, init?: RequestInit) => {
		asked.push(`${url.slice(s.url.length) || "-"} ${new Headers(init?.headers).get("range")} ${init?.cache}`);
		return real(url, init);
	});
	const range = (a: number, e: number) => `bytes=${a}-${e - 1}`;
	try {
		// Blocks of 2 MiB: the prefetch [0, 1 MiB) is the image's URL, then ?kwb=0 to ?kwb=3.
		const b = await HttpBase.open(s.url, { prefetch: MiB, background: 4 * MiB, maxRequest: 2 * MiB, readAhead: false, strict: true, cacheTurns: true });
		while (b.stats.prefetchState === "running") await new Promise((r) => setTimeout(r, 20));
		// A range held in block 3 keeps its entry: block 2 uses its own, block 3 skips the
		// cache; a held read in block 0 starts the background tier, whose piece there waits.
		const held = b.read(6 * MiB, 2 * CS);
		assert.deepEqual(await b.read(4 * MiB, 4096), s.img.subarray(4 * MiB, 4 * MiB + 4096));
		assert.deepEqual(await b.read(7 * MiB, 4096), s.img.subarray(7 * MiB, 7 * MiB + 4096));
		const trigger = b.read(MiB, 2 * CS);
		await new Promise((r) => setTimeout(r, 200));
		assert.equal(b.stats.backgroundState, "running");
		assert.deepEqual(asked, [`- ${range(0, CS)} no-cache`, `- ${range(CS, MiB)} force-cache`, `?kwb=3 ${range(6 * MiB, 6 * MiB + 2 * CS)} force-cache`,
			`?kwb=2 ${range(4 * MiB, 4 * MiB + CS)} force-cache`, `?kwb=3 ${range(7 * MiB, 7 * MiB + CS)} no-store`, `?kwb=0 ${range(MiB, MiB + 2 * CS)} force-cache`]);
		gate.resolve();
		assert.deepEqual(await held, s.img.subarray(6 * MiB, 6 * MiB + 2 * CS));
		assert.deepEqual(await trigger, s.img.subarray(MiB, MiB + 2 * CS));
		while (b.stats.backgroundState === "running") await new Promise((r) => setTimeout(r, 20));
		assert.equal(b.stats.backgroundState, "done");
		// The pieces end at block ends.
		assert.deepEqual(asked.slice(6), [`?kwb=0 ${range(MiB + 2 * CS, 2 * MiB)} force-cache`, `?kwb=1 ${range(2 * MiB, 4 * MiB)} force-cache`]);
		// A range that skips the cache is still held to the ETag open() saw.
		holds.add(7 * MiB + CS);
		gate = deferred();
		const held2 = b.read(7 * MiB + CS, 2 * CS);
		while (!s.ranges.some(([a]) => a === 7 * MiB + CS)) await new Promise((r) => setTimeout(r, 5));
		etag = '"another build"';
		await assert.rejects(async () => b.read(7 * MiB + 3 * CS, 4096), /changed since it was opened/);
		assert.equal(asked.at(-1), `?kwb=3 ${range(7 * MiB + 3 * CS, 8 * MiB)} no-store`);
		gate.resolve();
		assert.deepEqual(await held2, s.img.subarray(7 * MiB + CS, 7 * MiB + 3 * CS));
		// A URL with a query of its own (a signed one) is fetched as it is: one entry, one request at a time.
		etag = '"img"';
		gate = deferred();
		const q = await HttpBase.open(`${s.url}?sig=1`, { prefetch: false, maxRequest: 2 * MiB, readAhead: false, cacheTurns: true });
		asked.length = 0;
		const held3 = q.read(6 * MiB, 2 * CS);
		await q.read(2 * MiB, 4096);
		assert.deepEqual(asked, [`?sig=1 ${range(6 * MiB, 6 * MiB + 2 * CS)} force-cache`, `?sig=1 ${range(2 * MiB, 2 * MiB + CS)} no-store`]);
		gate.resolve();
		await held3;
		// A fragment stays after the query.
		const f = await HttpBase.open(`${s.url}#disk`, { prefetch: false, maxRequest: 2 * MiB, readAhead: false, cacheTurns: true });
		asked.length = 0;
		await f.read(2 * MiB, 4096);
		assert.deepEqual(asked, [`?kwb=1#disk ${range(2 * MiB, 2 * MiB + CS)} force-cache`]);
		// Without cacheTurns (the default, Node): the image's URL, every request through the cache, as many at once as asked.
		gate = deferred();
		const off = await HttpBase.open(s.url, { prefetch: false, maxRequest: 2 * MiB, readAhead: false });
		asked.length = 0;
		const held4 = off.read(6 * MiB, 2 * CS);
		await off.read(7 * MiB, 4096);
		assert.deepEqual(asked, [`- ${range(6 * MiB, 6 * MiB + 2 * CS)} force-cache`, `- ${range(7 * MiB, 7 * MiB + CS)} force-cache`]);
		gate.resolve();
		await held4;
	} finally {
		gate.resolve();
		await s.close();
	}
});

// A URL that is not http(s) (blob:, data:) has one entry: no block URLs.
test("HttpBase cacheTurns: a blob: URL is fetched as it is", async (t) => {
	const MiB = 1024 * KiB;
	const s = await rangeServer(8 * MiB);
	const real = globalThis.fetch;
	const asked: string[] = [];
	t.mock.method(globalThis, "fetch", (url: string, init?: RequestInit) => {
		asked.push(url);
		return real(s.url, init);
	});
	try {
		const url = "blob:http://127.0.0.1/0b5c6c3e-4f9a-4c43-9d7e-1f0c1c3a8f00";
		const b = await HttpBase.open(url, { prefetch: false, cacheTurns: true });
		await readSeq(b, s.img, 0, 6 * MiB, 512 * KiB);
		await settled(b);
		assert.ok(asked.length > 2 && asked.every((u) => u === url), asked.join("\n"));
	} finally {
		await s.close();
	}
});

// cacheTurns' blocks: a read-ahead window cut at the end of its block is a
// short one, so the next window is asked for halfway into what it got.
test("HttpBase cacheTurns: read-ahead windows stop at block ends, and the next one comes halfway into the cut one", async (t) => {
	const MiB = 1024 * KiB;
	const s = await rangeServer(16 * MiB);
	const real = globalThis.fetch;
	let at = 0;
	const asked: string[] = [];
	t.mock.method(globalThis, "fetch", (url: string, init?: RequestInit) => {
		const m = /bytes=(\d+)-(\d+)/.exec(new Headers(init?.headers).get("range") ?? "");
		if (m) asked.push(`${url.slice(s.url.length) || "-"} [${Number(m[1]) / CS}, ${(Number(m[2]) + 1) / CS}) at ${at}`);
		return real(url, init);
	});
	try {
		const b = await HttpBase.open(s.url, { prefetch: false, cacheTurns: true });
		for (let off = 0; off < 12 * MiB; off += 64 * KiB) {
			at = Math.floor(off / CS);
			assert.deepEqual(await b.read(off, 64 * KiB), s.img.subarray(off, off + 64 * KiB));
		}
		await settled(b);
		// Chunk 1 with the first window; [14, 16) is cut at the block's end, so [16, 32) waits for chunk 15.
		assert.deepEqual(asked, ["- [0, 1) at 0", "?kwb=0 [1, 6) at 1", "?kwb=0 [6, 14) at 4", "?kwb=0 [14, 16) at 10",
			"?kwb=1 [16, 32) at 15", "?kwb=2 [32, 48) at 24", "?kwb=3 [48, 64) at 40"]);
	} finally {
		await s.close();
	}
});

test("HttpBase cacheTurns: a read across two blocks gets the right bytes from both URLs", async (t) => {
	const MiB = 1024 * KiB;
	const s = await rangeServer(8 * MiB);
	const real = globalThis.fetch;
	const asked: string[] = [];
	t.mock.method(globalThis, "fetch", (url: string, init?: RequestInit) => {
		asked.push(`${url.slice(s.url.length) || "-"} ${new Headers(init?.headers).get("range")}`);
		return real(url, init);
	});
	try {
		const b = await HttpBase.open(s.url, { prefetch: false, readAhead: false, cacheTurns: true });
		assert.deepEqual(await b.read(4 * MiB - CS - 100, 2 * CS), s.img.subarray(4 * MiB - CS - 100, 4 * MiB + CS - 100));
		assert.deepEqual(asked.slice(1).sort(), [`?kwb=0 bytes=${4 * MiB - 2 * CS}-${4 * MiB - 1}`, `?kwb=1 bytes=${4 * MiB}-${4 * MiB + CS - 1}`]);
	} finally {
		await s.close();
	}
});

// A failed range ends its turn: the block's background piece still runs.
test("HttpBase cacheTurns: after a failed range in a block (an error, a cut body, a stale cached copy), the background piece there runs", async (t) => {
	const MiB = 1024 * KiB;
	let kind = "";
	const bad = (a: number) => a === 2 * MiB;
	const s = await rangeServer(8 * MiB, { fail: (a) => kind === "500" && bad(a), cut: (a) => kind === "cut" && bad(a) });
	const real = globalThis.fetch;
	const asked: string[] = [];
	t.mock.method(globalThis, "fetch", (url: string, init?: RequestInit) => {
		const m = /bytes=(\d+)-(\d+)/.exec(new Headers(init?.headers).get("range") ?? "");
		asked.push(`${m?.[1]} ${init?.cache}`);
		if (kind === "stale" && m && bad(Number(m[1])) && init?.cache === "force-cache") {
			const a = Number(m[1]), e = Number(m[2]) + 1;
			return Promise.resolve(new Response(s.img.slice(a, e), { status: 206, headers: { "content-range": `bytes ${a}-${e - 1}/${8 * MiB}`, etag: '"an older build"' } }));
		}
		return real(url, init);
	});
	try {
		for (kind of ["500", "cut", "stale"]) {
			const b = await HttpBase.open(s.url, { prefetch: MiB, background: 4 * MiB, readAhead: false, strict: true, cacheTurns: true });
			while (b.stats.prefetchState === "running") await new Promise((r) => setTimeout(r, 20));
			asked.length = 0;
			// The read in block 0 starts the tier; its piece there waits for the read's turn.
			const r = Promise.resolve(b.read(2 * MiB, 2 * CS));
			if (kind === "stale") assert.deepEqual(await r, s.img.subarray(2 * MiB, 2 * MiB + 2 * CS));
			else await assert.rejects(r, kind === "500" ? /HTTP 500/ : /short range read|terminated|fetch failed/);
			const t0 = Date.now();
			while (b.stats.backgroundState !== "done") {
				assert.ok(b.stats.backgroundState === "running" && Date.now() - t0 < 5000, `${kind}: background ${b.stats.backgroundState}`);
				await new Promise((r) => setTimeout(r, 20));
			}
			assert.deepEqual(b.read(2 * MiB, 2 * CS), s.img.subarray(2 * MiB, 2 * MiB + 2 * CS));
			if (kind === "stale") assert.deepEqual(asked.slice(0, 2), [`${2 * MiB} force-cache`, `${2 * MiB} reload`]);
		}
	} finally {
		await s.close();
	}
});

// cacheTurns: a stream (prefetch, background piece) takes its turn before it
// marks its chunks pending, so a read meanwhile never waits for another
// request's body, however long that takes.
test("HttpBase cacheTurns: a background piece waiting for its turn leaves reads in it to their own requests, then asks only for what is missing", async (t) => {
	const MiB = 1024 * KiB;
	const gate = deferred();
	const s = await rangeServer(8 * MiB, { hold: (a) => (a === MiB ? gate.promise : undefined) });
	const real = globalThis.fetch;
	const asked: string[] = [];
	t.mock.method(globalThis, "fetch", (url: string, init?: RequestInit) => {
		asked.push(`${new Headers(init?.headers).get("range")} ${init?.cache}`);
		return real(url, init);
	});
	const range = (a: number, e: number) => `bytes=${a}-${e - 1}`;
	try {
		const b = await HttpBase.open(s.url, { prefetch: MiB, background: 4 * MiB, readAhead: false, cacheTurns: true });
		while (b.stats.prefetchState === "running") await new Promise((r) => setTimeout(r, 20));
		// A lazy range whose body stalls after its first chunk holds the turn; the read starts the tier.
		const held = b.read(MiB, 2 * CS);
		await new Promise((r) => setTimeout(r, 100));
		assert.equal(b.stats.backgroundState, "running");
		const r = await Promise.race([Promise.resolve(b.read(3 * MiB, 4096)), new Promise((r) => setTimeout(() => r("timeout"), 2000))]);
		assert.deepEqual(r, s.img.subarray(3 * MiB, 3 * MiB + 4096));
		assert.deepEqual(asked.slice(2), [`${range(MiB, MiB + 2 * CS)} force-cache`, `${range(3 * MiB, 3 * MiB + CS)} no-store`]);
		gate.resolve();
		assert.deepEqual(await held, s.img.subarray(MiB, MiB + 2 * CS));
		while (b.stats.backgroundState === "running") await new Promise((r) => setTimeout(r, 20));
		assert.equal(b.stats.backgroundState, "done");
		// From the first chunk still missing to the last; chunk 12 in between is left as it is.
		assert.deepEqual(asked.slice(4), [`${range(MiB + 2 * CS, 4 * MiB)} force-cache`]);
	} finally {
		gate.resolve();
		await s.close();
	}
});

// cacheTurns: the first read-ahead window right after a lazy run comes in the
// run's request, so it does not go around the cache while the run has the turn.
test("HttpBase cacheTurns: a read-ahead window right after a read comes in its request; the read waits only for its own chunks", async () => {
	const gate = deferred();
	const s = await rangeServer(8 * 1024 * KiB, { hold: (a) => (a === 5 * CS ? gate.promise : undefined) });
	try {
		const b = await HttpBase.open(s.url, { prefetch: false, cacheTurns: true });
		await b.read(4 * CS, 4096);   // chunk 4: lazy (chunk 3 is not here)
		// Chunk 5, after chunk 4: the window of chunks 6-9 comes in the same request, held after chunk 5.
		const r5 = await Promise.race([Promise.resolve(b.read(5 * CS, 4096)), new Promise((r) => setTimeout(() => r("timeout"), 2000))]);
		assert.deepEqual(r5, s.img.subarray(5 * CS, 5 * CS + 4096));
		assert.deepEqual(s.ranges, [[0, CS], [4 * CS, 5 * CS], [5 * CS, 10 * CS]]);
		assert.equal(b.stats.lazyRequests, 2);
		assert.equal(b.stats.aheadRequests, 1);
		const r7 = b.read(7 * CS, 4096);
		assert.ok(r7 instanceof Promise);
		gate.resolve();
		assert.deepEqual(await r7, s.img.subarray(7 * CS, 7 * CS + 4096));
		await settled(b);
		assert.equal(b.stats.aheadBytes, 4 * CS);
	} finally {
		gate.resolve();
		await s.close();
	}
});

test("HttpBase cacheTurns: a folded request that fails fails the read's own chunks and leaves the window's to lazy reads", async () => {
	const s = await rangeServer(8 * 1024 * KiB, { cut: (a) => a === 5 * CS || a === 20 * CS });
	try {
		const logs: string[] = [];
		const b = await HttpBase.open(s.url, { prefetch: false, cacheTurns: true, log: (m) => logs.push(m) });
		await b.read(4 * CS, 4096);
		// Chunks 6-9 ride with chunk 5; the body stops after chunk 5: the read has its bytes.
		assert.deepEqual(await b.read(5 * CS, 4096), s.img.subarray(5 * CS, 5 * CS + 4096));
		assert.deepEqual(s.ranges.at(-1), [5 * CS, 10 * CS]);
		await settled(b);
		assert.ok(logs.some((m) => /range 1310720-2621439 failed .* reading its read-ahead part lazily/.test(m)), logs.join("\n"));
		assert.ok(!b.chunks.has(6));
		assert.deepEqual(await b.read(6 * CS + 100, 4096), s.img.subarray(6 * CS + 100, 6 * CS + 4196));
		assert.deepEqual(s.ranges.at(-1)?.[0], 6 * CS);
		// A read of two chunks, 20 and 21, with its window: cut after chunk 20, so the read fails.
		await b.read(19 * CS, 4096);
		await assert.rejects(async () => b.read(20 * CS, 2 * CS), /short range read|terminated|fetch failed/);
		assert.deepEqual(s.ranges.at(-1), [20 * CS, 26 * CS]);
	} finally {
		await s.close();
	}
});

// Opening a VM's disks (buildDisks, openDisks): every open starts at once,
// the disks come back in the given order.
const diskCtx = () => ({ module: new WebAssembly.Module(Uint8Array.of(0, 0x61, 0x73, 0x6d, 1, 0, 0, 0)), log: () => {}, onDiskError: () => {} });

/** An image of `size` bytes filled with `fill`; with `distro`, an ext4 superblock labelled kwroot at 1 KiB. */
function diskImage(size: number, fill: number, distro = false) {
	const img = new Uint8Array(size).fill(fill);
	if (distro) {
		img.fill(0, 1024, 2048);
		new DataView(img.buffer).setUint16(1024 + 0x38, 0xef53, true);
		img.set(new TextEncoder().encode("kwroot"), 1024 + 0x78);
	}
	return img;
}

test("HttpPartsBase: local ranges, strict validators, stable identities and part sizes", async (t) => {
	const urls = ["https://example.invalid/0", "https://example.invalid/1", "https://example.invalid/2"];
	const images = [Uint8Array.of(1, 2, 3, 4, 5, 6, 7, 8), Uint8Array.of(9, 10, 11, 12, 13, 14, 15, 16), Uint8Array.of(17, 18, 19)];
	const etags = ['"a"', '"b"', '"c"'];
	const asked: Array<[number, string]> = [];
	t.mock.method(globalThis, "fetch", async (url: string, init?: RequestInit) => {
		const i = urls.indexOf(url), image = images[i]!;
		assert.ok(image);
		const range = new Headers(init?.headers).get("range")!;
		asked.push([i, range]);
		const m = /bytes=(\d+)-(\d+)/.exec(range)!;
		const start = Number(m[1]), end = Math.min(Number(m[2]), image.length - 1);
		return new Response(image.slice(start, end + 1), { status: 206, headers: { "content-range": `bytes ${start}-${end}/${image.length}`, etag: etags[i]! } });
	});
	const open = (extra = {}) => HttpPartsBase.open(urls, 8, { chunkSize: 4, readAhead: false, ...extra });
	const base = await open();
	assert.equal(base.size, 19);
	assert.equal(asked.length, urls.length, "opening probes one chunk per part");
	assert.equal(base.identity, (await open()).identity);
	assert.notEqual(base.identity, (await HttpPartsBase.open([urls[1]!, urls[0]!, urls[2]!], 8, { chunkSize: 4 })).identity);
	assert.deepEqual(await base.read(6, 12), Uint8Array.from({ length: 12 }, (_, i) => i + 7));
	assert.ok(asked.some(([i, range]) => i === 0 && range === "bytes=4-7"));
	assert.deepEqual(await base.read(19, 0), new Uint8Array());
	for (const [off, len] of [[-1, 1], [18, 2], [0, -1], [0.5, 1]])
		await assert.rejects(() => base.read(off!, len!), /outside the image/);
	const fresh = await open();
	etags[1] = '"changed"';
	await assert.rejects(() => fresh.read(12, 4));
	assert.notEqual(base.identity, (await open()).identity);
	const ignoring = await open({ ignoreValidator: true });
	etags[1] = '"changed-again"';
	assert.deepEqual(await ignoring.read(12, 4), images[1]!.subarray(4));
	const resized = await open({ ignoreValidator: true });
	for (const partSize of [0, -1, 0.5, Number.MAX_SAFE_INTEGER])
		await assert.rejects(() => HttpPartsBase.open(urls, partSize), /partSize/);
	await assert.rejects(() => HttpPartsBase.open([], 8), /non-empty/);
	images[1] = images[1]!.subarray(0, 7);
	await assert.rejects(() => resized.read(12, 3), /size|range/i, "size checks still apply with ignoreValidator");
	await assert.rejects(open, /part 1 has 7 bytes/);
});

test("http disk parts: core and web registries open a multipart distro image", async (t) => {
	const partSize = 32 * KiB, img = diskImage(80 * KiB, 0x5a, true);
	const parts = ["https://example.invalid/distro.0", "https://example.invalid/distro.1", "https://example.invalid/distro.2"];
	t.mock.method(globalThis, "fetch", async (url: string, init?: RequestInit) => {
		const i = parts.indexOf(url);
		assert.ok(i >= 0);
		const image = img.subarray(i * partSize, (i + 1) * partSize);
		const m = /bytes=(\d+)-(\d+)/.exec(new Headers(init?.headers).get("range")!)!;
		const start = Number(m[1]), end = Math.min(Number(m[2]), image.length - 1);
		return new Response(image.slice(start, end + 1), { status: 206, headers: { "content-range": `bytes ${start}-${end}/${image.length}`, etag: `"${i}"` } });
	});
	for (const registry of [coreDevices, webDevices]) {
		const spec: DiskSpec = { kind: "http", parts, partSize, chunkSize: partSize, prefetch: false };
		const { distro } = await openDisks(structuredClone(spec), [], registry, diskCtx());
		assert.equal(distro!.disk.info.fs, "ext4");
		assert.equal(distro!.disk.info.label, "kwroot");
		assert.equal(distro!.disk.size, img.length);
		assert.equal(distro!.disk.info.name, "https://example.invalid/distro.0 (3 parts)");
		assert.equal(distro!.disk.snapshotState().name, "https://example.invalid/distro.0 (3 parts)");
		const tail = new Uint8Array(1024);
		await distro!.disk.read(img.length - tail.length, [tail]);
		assert.deepEqual(tail, img.subarray(img.length - tail.length));
		distro!.disk.close();
	}
	img.fill(0);
	await assert.rejects(openDisks({ kind: "http", parts, partSize, chunkSize: partSize }, [], coreDevices, diskCtx()),
		{ message: "distro: https://example.invalid/distro.0 (3 parts) is neither an erofs nor an ext4 image" });
});

test("http disk parts: options that need an overlay are refused, and `parts: undefined` is a plain url", async (t) => {
	const image = new Uint8Array(4096).fill(0x5a), url = "https://example.invalid/disk";
	let asked = 0;
	t.mock.method(globalThis, "fetch", async (_: string, init?: RequestInit) => {
		asked++;
		const m = /bytes=(\d+)-(\d+)/.exec(new Headers(init?.headers).get("range")!)!;
		const start = Number(m[1]), end = Math.min(Number(m[2]), image.length - 1);
		return new Response(image.slice(start, end + 1), { status: 206, headers: { "content-range": `bytes ${start}-${end}/${image.length}`, etag: '"x"' } });
	});
	for (const registry of [coreDevices, webDevices]) {
		const build = (spec: object) => buildDisks([{ kind: "http", ...spec } as DiskSpec], registry, diskCtx());
		asked = 0;
		await assert.rejects(build({ parts: [url], partSize: 4096, readOnly: false }), /disk 0 \(http\): .*always read-only.*`readOnly: false`/);
		await assert.rejects(build({ parts: [url], partSize: 4096, persist: "x" }), /always read-only.*`persist`/);
		assert.equal(asked, 0, "refused before any request");
		assert.equal((await build({ parts: [url], partSize: 4096, readOnly: true })).disks[0]!.readOnly, true);
		const plain = (await build({ url, parts: undefined })).disks[0]!;
		assert.ok(plain instanceof CowDisk);
		assert.equal(plain.size, image.length);
	}
});

test("openDisks: a distro and two http disks behind a slow server open in about one round trip, in their given order", async () => {
	const DELAY = 400, size = 1024 * KiB;
	const images: Record<string, Uint8Array> = { "/distro": diskImage(size, 0, true), "/a": diskImage(size, 0xaa), "/b": diskImage(size, 0xbb) };
	const server = http.createServer((req, res) => {
		const img = images[req.url ?? ""];
		const m = /^bytes=(\d+)-(\d+)$/.exec(req.headers.range ?? "");
		setTimeout(() => {
			if (!img || !m) { res.writeHead(404); res.end(); return; }
			const start = Number(m[1]), end = Math.min(size - 1, Number(m[2]));
			res.writeHead(206, { "content-range": `bytes ${start}-${end}/${size}`, "content-length": end - start + 1, etag: '"img"' });
			res.end(img.subarray(start, end + 1));
		}, DELAY);
	});
	await new Promise<void>((r) => server.listen(0, "127.0.0.1", r));
	const base = `http://127.0.0.1:${(server.address() as { port: number }).port}`;
	const spec = (p: string, extra = {}) => ({ kind: "http", url: base + p, readOnly: true, prefetch: false, ...extra }) as DiskSpec;
	try {
		const t0 = performance.now();
		const { distro, disks, skipped } = await openDisks(spec("/distro"), [spec("/a"), spec("/missing", { optional: true }), spec("/b")], coreDevices, diskCtx());
		const ms = performance.now() - t0;
		// One after the other, the four opens took at least 4 * DELAY (1.7 s here); at once, one DELAY and some.
		assert.ok(ms >= DELAY && ms < 3 * DELAY, `opened in ${ms.toFixed(0)} ms (one round trip: ${DELAY} ms)`);
		assert.equal(distro?.disk.info.fs, "ext4");
		assert.equal(distro?.owned, true);
		assert.deepEqual(skipped.map((s) => s.index), [1]);
		const first = await Promise.all(disks.map(async (d) => { const v = new Uint8Array(1); await d.read(0, [v]); return v[0]; }));
		assert.deepEqual(first, [0xaa, 0xbb], "disk 0 is /a, disk 2 is /b");
	} finally {
		server.closeAllConnections();
		await new Promise<void>((r) => server.close(() => r()));
	}
});

/**
 * A registry with one disk kind, "gated": each open waits until the test
 * opens or fails it, and the disks record their close. Its disks hold an
 * ext4 head labelled kwroot, so one can be the distro.
 */
function gatedDisks() {
	const head = diskImage(64 * KiB, 0, true);
	const started: string[] = [], closed: string[] = [];
	const gates = new Map<string, { open: () => void; fail: (e: Error) => void }>();
	const registry: DeviceRegistry = {
		disks: {
			gated: (spec: { name: string }) => new Promise<BlockDevice>((resolve, reject) => {
				started.push(spec.name);
				gates.set(spec.name, {
					open: () => resolve({
						size: head.length,
						read: (off: number, views: Uint8Array[]) => { for (const v of views) { v.set(head.subarray(off, off + v.length)); off += v.length; } },
						write: () => {},
						close: () => closed.push(spec.name),
					} as unknown as BlockDevice),
					fail: reject,
				});
			}),
		},
		backends: {},
	};
	const spec = (name: string, optional?: boolean) => ({ kind: "gated", name, optional }) as unknown as DiskSpec;
	const tick = () => new Promise((r) => setTimeout(r, 10));
	return { registry, spec, started, closed, gates, tick };
}

test("buildDisks: all opens start at once; the result keeps the given order; the first required failure in order wins and the others' disks are closed", async () => {
	const passed = { size: 512, read: () => {}, write: () => {}, close: () => assert.fail("a caller's disk was closed") } as unknown as BlockDevice;
	{
		const g = gatedDisks();
		const p = buildDisks([g.spec("a"), passed, g.spec("b"), g.spec("c", true)], g.registry, diskCtx());
		await g.tick();
		assert.deepEqual(g.started, ["a", "b", "c"], "every open started before any finished");
		g.gates.get("c")!.fail(new Error("c is gone"));
		g.gates.get("b")!.open();
		g.gates.get("a")!.open();
		const { disks, skipped } = await p;
		assert.equal(disks.length, 3);
		assert.equal(disks[1], passed);
		assert.deepEqual(skipped, [{ index: 3, kind: "gated", reason: "c is gone" }]);
		for (const d of [disks[0], disks[2]]) (d as unknown as { close(): void }).close();
		assert.deepEqual(g.closed, ["a", "b"], "a is the first disk, b the third");
	}
	{
		// d fails first, but b comes first in the given order: b's error is the one reported, after a and c settled.
		const g = gatedDisks();
		const p = buildDisks([g.spec("a"), passed, g.spec("b"), g.spec("c"), g.spec("d")], g.registry, diskCtx());
		let settled = false;
		void p.catch(() => {}).finally(() => (settled = true));
		await g.tick();
		g.gates.get("d")!.fail(new Error("d is gone"));
		g.gates.get("b")!.fail(new Error("b is gone"));
		g.gates.get("c")!.open();
		await g.tick();
		assert.equal(settled, false, "waits for a, still opening, so that it can close it");
		g.gates.get("a")!.open();
		await assert.rejects(p, (e: Error) => e.name === "BootError" && e.message === "disk 2 (gated): b is gone");
		assert.deepEqual(g.closed.sort(), ["a", "c"]);
	}
});

test("openDisks: the distro opens with the disks and comes first; a failure of either closes what the other opened, the distro's error first", async () => {
	{
		const g = gatedDisks();
		const p = openDisks(g.spec("distro"), [g.spec("a")], g.registry, diskCtx());
		await g.tick();
		assert.deepEqual(g.started.sort(), ["a", "distro"]);
		g.gates.get("a")!.open();
		g.gates.get("distro")!.open();
		const { distro, disks, skipped } = await p;
		assert.equal(distro?.owned, true);
		assert.equal(distro?.disk.info.label, "kwroot");
		assert.equal(disks.length, 1);
		assert.deepEqual(skipped, []);
		assert.deepEqual(g.closed, []);
	}
	{
		const g = gatedDisks();
		const p = openDisks(g.spec("distro"), [g.spec("a"), g.spec("b")], g.registry, diskCtx());
		await g.tick();
		g.gates.get("a")!.fail(new Error("a is gone"));
		g.gates.get("distro")!.fail(new Error("no such image"));
		g.gates.get("b")!.open();
		await assert.rejects(p, /distro: no such image/);
		assert.deepEqual(g.closed, ["b"]);
	}
	{
		const g = gatedDisks();
		const p = openDisks(g.spec("distro"), [g.spec("a")], g.registry, diskCtx());
		await g.tick();
		g.gates.get("a")!.fail(new Error("a is gone"));
		g.gates.get("distro")!.open();
		await assert.rejects(p, /disk 0 \(gated\): a is gone/);
		assert.deepEqual(g.closed, ["distro"]);
	}
	const none = await openDisks(undefined, [], gatedDisks().registry, diskCtx());
	assert.deepEqual([none.distro, none.disks, none.skipped], [undefined, [], []]);
});

test("CowDisk direct read/write and SparseBase.readInto handle unaligned multi-view spans and mixed sources", async () => {
	const sparse = new SparseBase(6 * B, new Map([[0, fill(0x11)], [2, fill(0x22)], [4, fill(0x44)]]));
	const d = new CowDisk(sparse);
	// All-base SparseBase.readInto across unaligned views (stale dst bytes must be zeroed for absent blocks)
	const a = new Uint8Array(1500).fill(0xff), b = new Uint8Array(5000).fill(0xff), c = new Uint8Array(2500).fill(0xff);
	await d.read(500, [a, b, c]);
	const joined = new Uint8Array(9000);
	joined.set(a, 0); joined.set(b, 1500); joined.set(c, 6500);
	assert.deepEqual(joined, sparse.read(500, 9000));

	// Unaligned multi-view direct write spanning partial + full + partial blocks
	const payload = Uint8Array.from({ length: 2 * B + 1000 }, (_, i) => (i * 37 + 13) & 255);
	const wViews = [payload.subarray(0, 700), payload.subarray(700, B + 300), payload.subarray(B + 300)];
	await d.write(B + 500, wViews);
	// Mixed read across untouched SparseBase block 0, partially/fully written blocks 1-3, SparseBase block 4, absent block 5
	const r0 = new Uint8Array(1234).fill(0xee), r1 = new Uint8Array(4096).fill(0xee), r2 = new Uint8Array(4 * B - 1234).fill(0xee);
	await d.read(0, [r0, r1, r2]);
	const got = new Uint8Array(5 * B);
	got.set(r0, 0); got.set(r1, 1234); got.set(r2, 1234 + 4096);
	const expected = new Uint8Array(5 * B);
	expected.set(sparse.read(0, 5 * B));
	expected.set(payload, B + 500);
	assert.deepEqual(got, expected);
});

test("CowDisk.read: when the store or the base fails, the other's late reply does not touch the views", async () => {
	for (const fails of ["store", "base"]) {
		const store = deferred<Map<number, Uint8Array>>(), base = deferred<Uint8Array>();
		const { d, store: fake } = await openDisk({ 0: fill(1) }, { size: 4 * B, read: () => base.promise });
		fake.getBlocks = () => store.promise;
		const v = new Uint8Array(2 * B);
		const p = d.read(0, [v]);
		(fails === "store" ? store : base).reject(new Error("simulated"));
		await assert.rejects(p as Promise<void>, /simulated/);
		v.fill(0x77); // the guest has reused the pages
		store.resolve(new Map([[0, fill(1)]]));
		base.resolve(fill(2));
		await tick();
		assert.deepEqual(v, fill(0x77, 2 * B), `${fails} failed`);
	}
});

test("CowDisk.read: a short block or base reply reads as zeros past its end", async () => {
	const want = new Uint8Array(2 * B);
	want.fill(1, 0, 100);
	want.fill(3, B);
	const sparse = new SparseBase(2 * B, new Map([[0, fill(1, 100)]]));
	for (const base of [sparse, { size: 2 * B, read: async () => fill(1, 100) }]) {
		const d = new CowDisk(base);
		await wr(d, B, fill(3));
		const v = fill(0xee, 2 * B);
		await d.read(0, [v.subarray(0, 50), v.subarray(50, 700), v.subarray(700)]);
		assert.deepEqual(v, want);
	}
	const v = fill(0xee);
	sparse.readInto(0, [v]);
	assert.deepEqual(v, sparse.read(0, B));
});
