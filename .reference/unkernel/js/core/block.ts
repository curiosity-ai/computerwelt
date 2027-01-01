// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// kwblk host side: block devices for the unkernel kernel (drivers/block/kwblk.c).
//
// The kernel describes each request in memory (struct kwblk_req) and calls
// wasm_driver_block_submit(), which must not suspend. A disk backend either
// finishes the request synchronously (return value <= 0 is the status) or
// returns a promise; then the submit returns 1, and when the promise
// settles the status is written into the request, the request is queued for
// wasm_driver_block_reap() and WASM_IRQ_BLOCK is raised. The host only
// touches kernel memory while the kernel is suspended (any JSPI import), and
// the request's pages stay pinned until the kernel reaps it. On an SMP
// kernel requests come through CPU 0 (kwblk hands other CPUs' requests to
// it), so this runs in CPU 0's thread while the other CPUs may run on, as
// beside a DMA engine; except reads of a disk whose directRead() says how
// any thread of the process can read it (a read-only file on Node): the
// disk gets F_ANY_CPU, and another CPU's host reads it itself
// (DirectBlocks, in core/cpu.ts), with no hop through CPU 0.
//
// Backends (all share one interface, BlockDevice):
//   * FileDisk (node/disk.ts): a disk image file, pread/pwrite (Node).
//   * OpfsDisk (opfs-disk.ts): a disk in a directory of extent files with
//     synchronous handles (OPFS in a dedicated worker, web/opfs.ts), no
//     write cache, as FileDisk.
//   * CowDisk: copy-on-write overlay (4 KiB blocks) over a read-only base.
//     Without a store the overlay lives in memory. With a store (IdbStore
//     in web/disk.ts keeps it in IndexedDB) it is persisted and loaded
//     lazily: memory holds only the blocks written since the last committed
//     flush, plus the set of block numbers that have a record in the store.
//   * HttpBase: read-only base fetched lazily with HTTP Range requests, in
//     chunks, with an in-memory chunk cache; the start of the image can be
//     fetched ahead in one streaming request (a distro image's header says
//     how much, see distro.ts).
//   * ZeroBase / SparseBase: an all-zero base (the data disk), or one made
//     of a few non-zero blocks (a kwsparse image, see kwsparse.ts).
//   * BaseDisk: a base read directly, read-only (a distro image over HTTP;
//     distro.ts).
//
// Memory is never grown (initial == maximum), so views of it stay valid
// across the asynchronous part of a request.
//
// Persistent disks (CowDisk with a store, FileDisk) count their flushes, so
// Kernel.requestSync() can wait for their newest flush, or for one issued
// after its request (flushSeq, whenFlushed).
//
// Machine snapshots (Kernel.snapshot()) do not copy disks. A disk that can
// be part of one says which disk it is and keeps a write generation
// (snapshotState): the generation changes before the first write after the
// disk is opened and after each snapshot, and persistent disks store it
// with their data. A restore refuses a disk whose identity or generation
// differs, since the restored kernel's caches would not match it.

import type { Kernel } from "./kernel.ts";
import { isZeroBlock, kwsparseHeader, type KwsparseImage } from "./kwsparse.ts";

export const IRQ_BLOCK = 3;

const OP_READ = 0, OP_WRITE = 1, OP_FLUSH = 2, OP_DISCARD = 3, OP_WRITE_ZEROES = 4;
export const F_RO = 1, F_FLUSH = 2, F_DISCARD = 4, F_WRITE_ZEROES = 8;
/** Reads may be submitted on any CPU (BlockDevice.directRead; kwblk.c, KWBLK_F_ANY_CPU). */
export const F_ANY_CPU = 16;
/** A CPU other than 0 cannot serve the request here: kwblk hands it to CPU 0 (KWBLK_SUBMIT_DEFER). */
export const SUBMIT_DEFER = 2;
const EIO = 5, EROFS = 30, ENODEV = 19, EOPNOTSUPP = 95;
/** The most disks the kernel takes (KWBLK_MAX_DEVS): /dev/wda to /dev/wdp. */
export const MAX_DEVS = 16;

// struct kwblk_req (packed): dev u32 @0, op u32 @4, sector u64 @8, bytes u64 @16,
// nr_segs u32 @24, status s32 @28, segs[] {addr u64, len u64} @32.
const REQ_STATUS = 28, REQ_SEGS = 32;

/** A result that is either ready now or arrives later. */
export type MaybePromise<T> = T | Promise<T>;

/**
 * A kwblk disk (/dev/wda, wdb, ... in the order given). Byte offsets and
 * sizes; `views` are subarrays of the kernel's memory to fill (read) or
 * take the data from (write). A method either completes synchronously or
 * returns a promise. It must not touch the views after that promise
 * settles.
 */
export interface BlockDevice {
	/** Size in bytes (a multiple of 512). */
	size: number;
	/** F_FLUSH | F_DISCARD | F_WRITE_ZEROES | F_RO. */
	flags?: number;
	readOnly?: boolean;
	/** Logical block size, default 512. */
	blockSize?: number;
	read(off: number, views: Uint8Array[]): MaybePromise<void>;
	write(off: number, views: Uint8Array[]): MaybePromise<unknown>;
	flush?(): MaybePromise<unknown>;
	discard?(off: number, len: number): MaybePromise<unknown>;
	writeZeroes?(off: number, len: number): MaybePromise<unknown>;
	/**
	 * Flushes reach storage that outlives the host process or page (a file,
	 * IndexedDB, OPFS). Kernel.requestSync() waits only for such disks, which must
	 * also provide flushSeq and whenFlushed.
	 */
	readonly persistent?: boolean;
	/** Number of flushes issued so far (see FlushTracker). */
	readonly flushSeq?: number;
	/** Resolves once a flush issued after the `after`-th one has completed successfully. */
	whenFlushed?(after: number): Promise<void>;
	/** A save in flight, if any (CowDisk): requestSync() waits for it when the kernel is not running. */
	readonly saving?: Promise<void> | null;
	/**
	 * How another thread of this process can read the disk synchronously
	 * (structured-cloneable), or undefined. Only for content that nothing
	 * changes while the kernel runs. On an SMP kernel the other CPUs' hosts
	 * then read it themselves, if their platform can open it
	 * (CpuHooks.openDirectRead; Node: a read-only FileDisk's descriptor).
	 * Those reads bypass read().
	 */
	directRead?(): DirectReadSpec | undefined;
	/**
	 * Snapshot support: which disk this is and its write generation now.
	 * Throws if the disk cannot be part of a snapshot (its writes live only
	 * in this process's memory). A disk without it cannot be in a snapshot.
	 */
	snapshotState?(): DiskSnapshotState;
	/**
	 * At a snapshot's consistent point (the kernel parked, no request in
	 * flight; synchronous): make the current content durable and return
	 * its state. `done` settles when it is durable (a failure fails the
	 * snapshot). The next write starts a new generation.
	 */
	snapshotSeal?(): { state: DiskSnapshotState; done: Promise<void> };
}

/** What a snapshot records about a disk (BlockDevice.snapshotState). */
export interface DiskSnapshotState {
	/** For messages: a path or a store name. */
	name: string;
	/** Which disk: stays the same across processes for the same content source. */
	identity: string;
	/** Write generation for disks whose contents are checked on restore. */
	gen: number;
	/** What changes when another program writes the disk (a file's size and mtime), if known. */
	stamp?: string;
	/**
	 * A forkable CowDisk's changed blocks (forkDisks): block index ->
	 * Uint8Array(4096), or an empty array for a block that reads as zeros.
	 * The buffers are shared with the disk and its forks and never written
	 * (a write copies its block first); posting the snapshot or
	 * encodeSnapshot() copies them.
	 */
	overlay?: Map<number, Uint8Array>;
}

export function isReadOnlyDisk(disk: BlockDevice): boolean {
	return !!disk.readOnly || !!((disk.flags ?? 0) & F_RO);
}

/**
 * Block I/O counters of one kernel: stats().block, BlockHost.allStats().
 * BlockHost.stats alone counts only what CPU 0's host served (its direct is
 * always 0).
 */
export interface BlockStats {
	reads: number;
	writes: number;
	flushes: number;
	discards: number;
	async: number;
	bytesRead: number;
	bytesWritten: number;
	/** Of the reads, those another CPU's host served itself (F_ANY_CPU). */
	direct: number;
}

/** BlockDevice.directRead(): how another thread opens the disk (Node: "fd", a file descriptor of this process). */
export type DirectReadSpec = { kind: "fd"; fd: number };

/** A disk another CPU's host may read itself (CpuInit.blocks). */
export interface DirectDisk {
	dev: number;
	size: number;
	spec: DirectReadSpec;
}

/** Fill `views` from byte offset `off`, synchronously. */
export type DirectReader = (off: number, views: Uint8Array[]) => void;

/** Words of a CPU's direct-read counters (DirectBlocks.counters): reads, bytes. */
export const DIRECT_COUNTER_WORDS = 2;

/**
 * wasm_driver_block_submit on a CPU other than 0: reads of the disks in
 * CpuInit.blocks that this platform can open, synchronously; anything else
 * is SUBMIT_DEFER, which kwblk hands to CPU 0. Counts into `counters`
 * (a SharedArrayBuffer that CPU 0's BlockHost sums).
 */
export class DirectBlocks {
	readers = new Map<number, { size: number; read: DirectReader }>();
	counters?: Float64Array;

	constructor(disks: DirectDisk[] = [], open?: (spec: DirectReadSpec) => DirectReader | undefined, counters?: Float64Array) {
		this.counters = counters;
		if (!open) return;
		for (const d of disks) {
			const read = open(d.spec);
			if (read) this.readers.set(d.dev, { size: d.size, read });
		}
	}

	submit(dv: DataView, u8: Uint8Array, reqPtr: bigint, log: (msg: string) => void): number {
		const p = Number(reqPtr);
		const dev = dv.getUint32(p, true);
		const r = this.readers.get(dev);
		if (!r || dv.getUint32(p + 4, true) !== OP_READ) return SUBMIT_DEFER;
		const off = Number(dv.getBigUint64(p + 8, true)) * 512;
		const bytes = Number(dv.getBigUint64(p + 16, true));
		if (off + bytes > r.size) return -EIO;
		const nseg = dv.getUint32(p + 24, true);
		const views: Uint8Array[] = [];
		for (let i = 0; i < nseg; i++) {
			const a = Number(dv.getBigUint64(p + REQ_SEGS + 16 * i, true));
			const l = Number(dv.getBigUint64(p + REQ_SEGS + 16 * i + 8, true));
			views.push(u8.subarray(a, a + l));
		}
		// Counted before the read, as BlockHost counts its own: failed reads too.
		if (this.counters) {
			this.counters[0]!++;
			this.counters[1]! += bytes;
		}
		try {
			r.read(off, views);
		} catch (e) {
			log(`[host] block: wd${String.fromCharCode(97 + dev)} read @${off}+${bytes}: ${(e as Error)?.message ?? e}`);
			return -EIO;
		}
		return 0;
	}
}

/** Copy a contiguous buffer into a list of memory views (scatter). */
export function scatter(views: Uint8Array[], src: Uint8Array): void {
	let o = 0;
	for (const v of views) {
		v.set(src.subarray(o, o + v.length));
		o += v.length;
	}
}

/** Concatenate memory views into one new buffer (gather). */
export function gather(views: Uint8Array[]): Uint8Array {
	if (views.length === 1) return views[0]!.slice();
	let n = 0;
	for (const v of views) n += v.length;
	const out = new Uint8Array(n);
	let o = 0;
	for (const v of views) {
		out.set(v, o);
		o += v.length;
	}
	return out;
}

export class BlockHost {
	k: Kernel;
	disks: BlockDevice[];
	/** Completed async requests (BigInt pointers). */
	done: bigint[];
	inflight: number;
	stats: BlockStats;
	/** The other CPUs' direct-read counters (DirectBlocks), in the order they started. */
	directCounters: Float64Array[] = [];

	/**
	 * @param kernel  the Kernel (needs dv(), u8(), irqAddr, wake(), log)
	 * @param disks  backends; index i becomes /dev/wd('a'+i)
	 */
	constructor(kernel: Kernel, disks: BlockDevice[] = []) {
		this.k = kernel;
		this.disks = disks.slice(0, MAX_DEVS);
		this.done = [];
		this.inflight = 0;
		this.stats = { reads: 0, writes: 0, flushes: 0, discards: 0, async: 0, bytesRead: 0, bytesWritten: 0, direct: 0 };
	}

	/** The disks other CPUs may read themselves (CpuInit.blocks). */
	directDisks(): DirectDisk[] {
		const out: DirectDisk[] = [];
		this.disks.forEach((d, dev) => {
			const spec = d.directRead?.();
			if (spec) out.push({ dev, size: d.size, spec });
		});
		return out;
	}

	/** stats with the other CPUs' direct reads added. */
	allStats(): BlockStats {
		const s = { ...this.stats };
		for (const c of this.directCounters) {
			s.direct += c[0]!;
			s.reads += c[0]!;
			s.bytesRead += c[1]!;
		}
		return s;
	}

	imports(): Record<string, unknown> {
		const h = this;
		return {
			wasm_driver_block_info(dev: number, info: bigint): number {
				const d = h.disks[dev];
				if (!d) return -ENODEV;
				const dv = h.k.dv();
				const p = Number(info);
				let flags = d.flags ?? 0;
				if (d.readOnly) flags |= F_RO;
				if (d.directRead?.()) flags |= F_ANY_CPU;
				dv.setBigUint64(p, BigInt(d.size), true);
				dv.setUint32(p + 8, flags, true);
				dv.setUint32(p + 12, d.blockSize ?? 512, true);
				return 0;
			},
			wasm_driver_block_submit: (req: bigint) => h.submit(req),
			wasm_driver_block_reap: () => (h.done.length ? h.done.shift()! : 0n),
		};
	}

	submit(reqPtr: bigint): number {
		const dv = this.k.dv();
		const p = Number(reqPtr);
		const dev = dv.getUint32(p, true);
		const op = dv.getUint32(p + 4, true);
		const off = Number(dv.getBigUint64(p + 8, true)) * 512;
		const bytes = Number(dv.getBigUint64(p + 16, true));
		const nseg = dv.getUint32(p + 24, true);
		const d = this.disks[dev];
		if (!d) return -ENODEV;
		if (op !== OP_FLUSH && off + bytes > d.size) return -EIO;

		const views: Uint8Array[] = [];
		if (op === OP_READ || op === OP_WRITE) {
			const u8 = this.k.u8();
			for (let i = 0; i < nseg; i++) {
				const a = Number(dv.getBigUint64(p + REQ_SEGS + 16 * i, true));
				const l = Number(dv.getBigUint64(p + REQ_SEGS + 16 * i + 8, true));
				views.push(u8.subarray(a, a + l));
			}
		}

		let r: unknown;
		try {
			switch (op) {
			case OP_READ:
				this.stats.reads++;
				this.stats.bytesRead += bytes;
				r = d.read(off, views);
				break;
			case OP_WRITE:
				if (d.readOnly) return -EROFS;
				this.stats.writes++;
				this.stats.bytesWritten += bytes;
				r = d.write(off, views);
				break;
			case OP_FLUSH:
				this.stats.flushes++;
				r = d.flush?.();
				break;
			case OP_DISCARD:
				this.stats.discards++;
				if (!d.discard) return -EOPNOTSUPP;
				r = d.discard(off, bytes);
				break;
			case OP_WRITE_ZEROES:
				if (!d.writeZeroes) return -EOPNOTSUPP;
				r = d.writeZeroes(off, bytes);
				break;
			default:
				return -EOPNOTSUPP;
			}
		} catch (e) {
			this.k.log(`[host] block: wd${String.fromCharCode(97 + dev)} op ${op} @${off}+${bytes}: ${(e as Error)?.message ?? e}`);
			return -EIO;
		}
		if (!(r instanceof Promise)) return 0;

		this.stats.async++;
		this.inflight++;
		r.then(() => 0, (e) => {
			this.k.log(`[host] block: wd${String.fromCharCode(97 + dev)} op ${op} @${off}+${bytes}: ${e?.message ?? e}`);
			return -EIO;
		}).then((status) => {
			this.inflight--;
			this.k.dv().setInt32(p + REQ_STATUS, status, true);
			this.done.push(BigInt(p));
			this.raise();
		});
		return 1;
	}

	raise(): void {
		const k = this.k;
		if (k.irqAddr === undefined) return;
		// Atomically on a shared memory: other CPUs set bits there too.
		k.setIrqBits(1 << IRQ_BLOCK);
		k.wake();
	}
}

// ---------------------------------------------------------------------------
// Flush accounting for Kernel.requestSync().

/**
 * Counts flushes: flushSeq is the number of flushes issued, and
 * whenFlushed(n) resolves once a flush issued after the n-th one has
 * completed successfully. Flushes of one disk complete in order. The
 * kernel's syncs are counted the same way (Kernel.syncs).
 */
export class FlushTracker {
	flushSeq = 0;
	flushedSeq = 0;
	waiters: Array<{ after: number; resolve: () => void }> = [];

	/** A flush starts: its sequence number. */
	begin(): number {
		return ++this.flushSeq;
	}

	/** Flush `seq` completed successfully. */
	done(seq: number): void {
		if (seq <= this.flushedSeq) return;
		this.flushedSeq = seq;
		this.waiters = this.waiters.filter((w) => (w.after < seq ? (w.resolve(), false) : true));
	}

	whenFlushed(after: number): Promise<void> {
		if (this.flushedSeq > after) return Promise.resolve();
		return new Promise((resolve) => this.waiters.push({ after, resolve }));
	}
}

// ---------------------------------------------------------------------------
// Copy-on-write overlay over a read-only base.

const BLOCK = 4096;
/** Overlay value of a block that reads as zeros (stored as an empty record). */
export const ZERO_BLOCK: Uint8Array = new Uint8Array(0);
const ZERO = ZERO_BLOCK;
/**
 * Overlay buffers shared with a forkable snapshot (CowDisk.forkSnapshotSeal).
 * They are never written again: a write to their block copies it first.
 */
const SHARED: WeakSet<Uint8Array> = new WeakSet();

/**
 * A snapshot overlay as bytes (encodeSnapshot): the block count, then each
 * block index shifted left by one, with bit 0 set for a block that reads as
 * zeros (no data bytes), followed by its 4096 bytes otherwise. Little-endian.
 */
export function encodeOverlay(overlay: ReadonlyMap<number, Uint8Array>): Uint8Array {
	const blocks = [...overlay].sort(([a], [b]) => a - b).map(([b, v]): [number, Uint8Array] => [b, !v.length || isZeroBlock(v) ? ZERO : v]);
	const out = new Uint8Array(blocks.reduce((n, [, v]) => n + 8 + v.length, 4));
	const view = new DataView(out.buffer);
	view.setUint32(0, blocks.length, true);
	let off = 4;
	for (const [b, v] of blocks) {
		view.setBigUint64(off, (BigInt(b) << 1n) | (v === ZERO ? 1n : 0n), true);
		out.set(v, off + 8);
		off += 8 + v.length;
	}
	return out;
}

/** Parse encodeOverlay() bytes; the blocks are views of one copy of `bytes`. */
export function decodeOverlay(bytes: Uint8Array): Map<number, Uint8Array> {
	if (bytes.length < 4) throw new Error("invalid snapshot disk overlay");
	const buf = new Uint8Array(bytes); // a copy with its own buffer, also from a Buffer view
	const view = new DataView(buf.buffer);
	const count = view.getUint32(0, true);
	const out = new Map<number, Uint8Array>();
	let off = 4, prev = -1;
	for (let i = 0; i < count; i++) {
		if (off + 8 > buf.length) throw new Error("truncated snapshot disk overlay");
		const record = view.getBigUint64(off, true);
		const b = Number(record >> 1n);
		const end = off + 8 + (record & 1n ? 0 : BLOCK);
		if (!Number.isSafeInteger(b) || b <= prev || end > buf.length) throw new Error("invalid block in snapshot disk overlay");
		out.set(b, end === off + 8 ? ZERO : buf.subarray(off + 8, end));
		prev = b;
		off = end;
	}
	if (off !== buf.length) throw new Error("invalid snapshot disk overlay length");
	return out;
}

/** A read-only disk image: the base of a CowDisk. */
export interface DiskBase {
	size: number;
	/** Identifies the image's content (e.g. URL + size + ETag); a store refuses or drops an overlay saved for another one. */
	identity?: string;
	/** Check the base is still unchanged before capturing or restoring a forkable snapshot. */
	snapshotIdentity?(): string;
	/** The base reads as all zeros (ZeroBase): discarding a block deletes its record instead of storing zeros. */
	zero?: boolean;
	/** Block indices with content, ascending (SparseBase; used by exportParts). */
	keys?(): number[];
	read(off: number, len: number): MaybePromise<Uint8Array>;
	/**
	 * Optional direct read into caller-provided views (avoids intermediate allocations and copies).
	 * It must give the same bytes as read(). Not used on a subclass that overrides only read().
	 */
	readInto?(off: number, views: Uint8Array[]): MaybePromise<void>;
}

/**
 * Read a base into views, with its readInto() unless a read() that overrides
 * it is nearer on the prototype chain (a subclass that changes only read()).
 */
function readBase(base: DiskBase, off: number, len: number, views: Uint8Array[]): MaybePromise<void> {
	if (base.readInto) {
		for (let o: object | null = base; o; o = Object.getPrototypeOf(o)) {
			if (Object.hasOwn(o, "readInto")) return base.readInto(off, views);
			if (Object.hasOwn(o, "read")) break;
		}
	}
	const r = base.read(off, len);
	return r instanceof Promise ? r.then((buf) => scatter(views, buf)) : scatter(views, r);
}

/** What OverlayStore.open() found. */
export interface StoreIndex {
	/** Block numbers that have a record. */
	keys: Set<number>;
	/** The store was seeded (a data disk, see web/disk.ts). */
	initialized: boolean;
	/** The store belongs to this other identity and was left alone ("refuse", or a read-only open). */
	mismatch?: string;
	/** The store belonged to this other identity and was cleared ("clear"). */
	cleared?: string;
	/** The write generation saved with the blocks (save()'s `meta`), if the store keeps one. */
	gen?: number;
	/** A random id the store chose when it was created, seeded or cleared, if it keeps one. */
	uid?: string;
}

/**
 * Persistence for a CowDisk overlay: records of 4 KiB blocks by index, an
 * empty record for a block that reads as zeros. IdbStore (web/disk.ts) is
 * the IndexedDB one. Every save must be atomic (one transaction), so the
 * stored state is always the state after some complete flush.
 */
export interface OverlayStore {
	/** e.g. "kwdisk:alpine", for messages. */
	readonly name?: string;
	/** Read the index (block numbers, not data). onMismatch: what to do with a store of another identity (default "refuse"). */
	open(identity: string, opts?: { onMismatch?: "clear" | "refuse"; write?: boolean }): Promise<StoreIndex>;
	/** The records of these blocks (absent ones are missing from the map). */
	getBlocks(blocks: number[]): Promise<Map<number, Uint8Array>>;
	/** One atomic transaction: put these records, delete those, and record `meta.gen` (the disk's write generation) if given. */
	save(puts: Array<[number, Uint8Array]>, dels: number[], meta?: { gen: number }): Promise<void>;
	/** Delete everything. */
	clear(): Promise<void>;
	close?(): Promise<void>;
}

/** A base that reads as zeros (the data disk: its content is all in the store). */
export class ZeroBase implements DiskBase {
	size: number;
	readonly zero = true;
	identity = "";

	constructor(size: number) {
		this.size = size;
	}

	read(_off: number, len: number): Uint8Array {
		return new Uint8Array(len);
	}

	readInto(_off: number, views: Uint8Array[]): void {
		for (const v of views) v.fill(0);
	}
}

/** Copy `n` bytes from `src[srcOff..srcOff+n)` into `views` at byte offset `dstOff`; zeros past the end of `src`. */
function writeViewsAt(views: Uint8Array[], dstOff: number, src: Uint8Array, srcOff: number, n: number, cur: { vi: number; vStart: number }): void {
	const have = Math.max(0, src.length - srcOff);
	if (have < n) {
		if (have) writeViewsAt(views, dstOff, src, srcOff, have, cur);
		return zeroViewsAt(views, dstOff + have, n - have, cur);
	}
	let { vi, vStart } = cur;
	while (vi < views.length && vStart + views[vi]!.length <= dstOff) {
		vStart += views[vi]!.length;
		vi++;
	}
	cur.vi = vi;
	cur.vStart = vStart;
	let rem = n, so = srcOff, d = dstOff;
	while (rem > 0) {
		const v = views[vi]!;
		const vo = d - vStart;
		const k = Math.min(rem, v.length - vo);
		if (vo === 0 && k === v.length && so === 0 && k === src.length) v.set(src);
		else v.set(src.subarray(so, so + k), vo);
		so += k;
		d += k;
		rem -= k;
		if (vo + k === v.length) {
			vStart += v.length;
			vi++;
		}
	}
	cur.vi = vi;
	cur.vStart = vStart;
}

/** Zero `n` bytes of `views` starting at byte offset `dstOff`. */
function zeroViewsAt(views: Uint8Array[], dstOff: number, n: number, cur: { vi: number; vStart: number }): void {
	let { vi, vStart } = cur;
	while (vi < views.length && vStart + views[vi]!.length <= dstOff) {
		vStart += views[vi]!.length;
		vi++;
	}
	cur.vi = vi;
	cur.vStart = vStart;
	let rem = n, d = dstOff;
	while (rem > 0) {
		const v = views[vi]!;
		const vo = d - vStart;
		const k = Math.min(rem, v.length - vo);
		if (vo === 0 && k === v.length) v.fill(0);
		else v.fill(0, vo, vo + k);
		d += k;
		rem -= k;
		if (vo + k === v.length) {
			vStart += v.length;
			vi++;
		}
	}
	cur.vi = vi;
	cur.vStart = vStart;
}

/** Copy `n` bytes from `views` starting at byte offset `srcOff` into `dst[dstOff..dstOff+n)`. */
function readViewsAt(views: Uint8Array[], srcOff: number, dst: Uint8Array, dstOff: number, n: number, cur: { vi: number; vStart: number }): void {
	let { vi, vStart } = cur;
	while (vi < views.length && vStart + views[vi]!.length <= srcOff) {
		vStart += views[vi]!.length;
		vi++;
	}
	cur.vi = vi;
	cur.vStart = vStart;
	let rem = n, s = srcOff, doff = dstOff;
	while (rem > 0) {
		const v = views[vi]!;
		const vo = s - vStart;
		const k = Math.min(rem, v.length - vo);
		if (vo === 0 && k === v.length) dst.set(v, doff);
		else dst.set(v.subarray(vo, vo + k), doff);
		s += k;
		doff += k;
		rem -= k;
		if (vo + k === v.length) {
			vStart += v.length;
			vi++;
		}
	}
	cur.vi = vi;
	cur.vStart = vStart;
}

/** Copy the part [s, e) of disk block b (absolute byte offsets) into views, which start at off. */
function copyPartToViews(views: Uint8Array[], off: number, blk: Uint8Array, b: number, s: number, e: number, cur: { vi: number; vStart: number }): void {
	if (blk === ZERO || !blk.length) zeroViewsAt(views, s - off, e - s, cur);
	else writeViewsAt(views, s - off, blk, s - b * BLOCK, e - s, cur);
}

/** A base made of a few non-zero 4 KiB blocks (a decoded kwsparse image, or a Map). */
export class SparseBase implements DiskBase {
	size: number;
	blocks: Map<number, Uint8Array>;
	identity = "";

	constructor(size: number, blocks: Map<number, Uint8Array>) {
		this.size = size;
		this.blocks = blocks;
	}

	static fromKwsparse(img: KwsparseImage): SparseBase {
		if (img.blockSize !== BLOCK) throw new Error(`kwsparse block size ${img.blockSize}, need ${BLOCK}`);
		return new SparseBase(img.size, img.map());
	}

	read(off: number, len: number): Uint8Array {
		const out = new Uint8Array(len);
		const b0 = Math.floor(off / BLOCK), b1 = Math.floor((off + len - 1) / BLOCK);
		for (let b = b0; b <= b1; b++) {
			const blk = this.blocks.get(b);
			if (!blk || !blk.length) continue; // absent, or an empty (zeros) record
			const s = Math.max(off, b * BLOCK), e = Math.min(off + len, (b + 1) * BLOCK);
			out.set(blk.subarray(s - b * BLOCK, e - b * BLOCK), s - off);
		}
		return out;
	}

	readInto(off: number, views: Uint8Array[]): void {
		let len = 0;
		for (const v of views) len += v.length;
		if (!len) return;
		const b0 = Math.floor(off / BLOCK), b1 = Math.floor((off + len - 1) / BLOCK);
		const cur = { vi: 0, vStart: 0 };
		for (let b = b0; b <= b1; b++) {
			const blk = this.blocks.get(b);
			const s = Math.max(off, b * BLOCK), e = Math.min(off + len, (b + 1) * BLOCK);
			if (!blk || !blk.length) zeroViewsAt(views, s - off, e - s, cur);
			else writeViewsAt(views, s - off, blk, s - b * BLOCK, e - s, cur);
		}
	}

	keys(): number[] {
		return [...this.blocks.keys()].sort((a, b) => a - b);
	}
}

export interface CowDiskOptions {
	/** Persistence for the overlay (loaded lazily after open()). */
	store?: OverlayStore | null;
	/** Host diagnostics; default console.warn. */
	log?: (msg: string) => void;
	/** A save failed (e.g. QuotaExceededError); the flush fails with EIO too. */
	onError?: (err: unknown) => void;
}

export interface CowDiskStats {
	/** Store read requests and the blocks they asked for (readahead included). */
	storeReads: number;
	storeBlocksRead: number;
	/** Blocks fetched ahead of a read, and reads served from them. */
	aheadBlocks: number;
	aheadHits: number;
	/** Committed saves, blocks put and records deleted by them. */
	saves: number;
	blocksSaved: number;
	blocksDeleted: number;
	/** Partial writes of blocks not in memory (read-modify-write). */
	rmw: number;
	saveErrors: number;
}

/**
 * Copy-on-write overlay over a read-only base, optionally persisted.
 *
 * Invariants, per block b:
 *   mem.has(b)     the newest content is in memory (always so without a
 *                  store; with one: written since the last committed save of b)
 *   stored.has(b)  the store has a record for b (used when !mem.has(b))
 *   otherwise      the base has the content.
 * A buffer handed to an in-flight save is frozen: a write copies it first,
 * so the save sees exactly what it was given. A block leaves memory only
 * when the save transaction that contains it has committed and it was not
 * written again meanwhile.
 */
export class CowDisk implements BlockDevice {
	base: DiskBase;
	size: number;
	flags: number;
	store: OverlayStore | null;
	log: (msg: string) => void;
	onError: ((err: unknown) => void) | null;
	/** Block -> Uint8Array(4096) | ZERO_BLOCK. */
	mem: Map<number, Uint8Array> = new Map();
	/** Blocks with a record in the store. */
	stored: Set<number> = new Set();
	/** Blocks in mem not yet handed to a save. */
	dirty: Set<number> = new Set();
	/** Buffers an in-flight save holds. */
	frozen: WeakSet<Uint8Array> = new WeakSet();
	/** Block -> store read in flight. */
	loading: Map<number, Promise<Uint8Array>> = new Map();
	/**
	 * Readahead: store records fetched with a read that missed, for the
	 * blocks after it. A read of one consumes it, a write drops it (so it
	 * always equals the store's record). Each store read is one transaction,
	 * and the guest often reads metadata one block at a time (ext4 reads its
	 * orphan file, 256 blocks, that way at every mount); in WebKit every
	 * IndexedDB transaction is a round trip to another process.
	 */
	ahead: Map<number, Uint8Array> = new Map();
	/** Blocks being fetched ahead; a write removes them, so a stale fetch is not kept. */
	aheadPending: Set<number> = new Set();
	#raEnd = -2;
	#raSize = 0;
	/** Block -> tail of the asynchronous writes on it. */
	busy: Map<number, Promise<void>> = new Map();
	/** The last flush in flight (flushes are chained). */
	saving: Promise<void> | null = null;
	/** detach(): flushes no longer reach the store. */
	saveDisabled = false;
	flushes: FlushTracker = new FlushTracker();
	stats: CowDiskStats = { storeReads: 0, storeBlocksRead: 0, aheadBlocks: 0, aheadHits: 0, saves: 0, blocksSaved: 0, blocksDeleted: 0, rmw: 0, saveErrors: 0 };
	/** Set by openDataDisk: why this disk is not the persistent one (another tab, a format mismatch). */
	notice?: string;
	/** Set by openDataDisk: the store was created from the template in this session. */
	seeded = false;
	/** Set by openDataDisk: the store's identity. */
	identity?: string;
	/** Write generation (snapshotState): bumped by the first write after open() and after each snapshotSeal(). */
	gen = 0;
	/** The generation the store has (StoreIndex.gen, then each committed save). */
	storedGen = 0;
	/** From the store: its id (StoreIndex.uid) and identity. */
	storeUid?: string;
	storeIdentity?: string;
	/** The next write starts a new generation. */
	#sealed = true;

	constructor(base: DiskBase, { store = null, log, onError }: CowDiskOptions = {}) {
		this.base = base;
		this.size = base.size;
		this.flags = F_FLUSH | F_DISCARD | F_WRITE_ZEROES;
		this.store = store;
		this.log = log ?? ((m) => console.warn(m));
		this.onError = onError ?? null;
	}

	/**
	 * Load the store's index (block numbers only, not the data). A store
	 * saved for another base identity is cleared with onMismatch "clear"
	 * (the store logs it), or makes this throw a StoreMismatchError.
	 */
	async open({ onMismatch = "clear" }: { onMismatch?: "clear" | "refuse" } = {}): Promise<this> {
		if (!this.store) return this;
		const st = await this.store.open(this.base.identity ?? "", { onMismatch });
		if (st.mismatch !== undefined) {
			const e = new Error(`saved data belongs to "${st.mismatch}", expected "${this.base.identity ?? ""}"`);
			e.name = "StoreMismatchError";
			throw e;
		}
		this.adoptStore(st, this.base.identity ?? "");
		return this;
	}

	/** Take what the store's open() found (openDataDisk opens the store itself). */
	adoptStore(st: StoreIndex, identity: string): void {
		this.stored = st.keys;
		this.gen = this.storedGen = st.gen ?? 0;
		this.storeUid = st.uid;
		this.storeIdentity = identity;
	}

	/** Is every flush saved somewhere that outlives the page (a store that is attached)? */
	get persistent(): boolean {
		return !!this.store && !this.saveDisabled;
	}

	get flushSeq(): number {
		return this.flushes.flushSeq;
	}

	whenFlushed(after: number): Promise<void> {
		return this.flushes.whenFlushed(after);
	}

	/** Number of blocks that differ from the base (stored or in memory). */
	get overlayBlocks(): number {
		let n = this.stored.size;
		for (const b of this.mem.keys()) if (!this.stored.has(b)) n++;
		return n;
	}

	/** Bytes of block data held in memory. */
	get memBytes(): number {
		let n = 0;
		for (const v of this.mem.values()) n += v.length;
		return n;
	}

	// --- reads ---------------------------------------------------------------

	read(off: number, views: Uint8Array[]): MaybePromise<void> {
		let len = 0;
		for (const v of views) len += v.length;
		if (!len) return;
		const b0 = Math.floor(off / BLOCK), b1 = Math.floor((off + len - 1) / BLOCK);
		let allBase = true;
		if (this.mem.size || this.ahead.size || this.stored.size) {
			for (let b = b0; b <= b1; b++) {
				if (this.mem.has(b) || this.ahead.has(b) || this.stored.has(b)) {
					allBase = false;
					break;
				}
			}
		}
		if (allBase) return readBase(this.base, off, len, views);
		const fromStore: number[] = [], fromBase: number[] = [];
		const baseZero = !!this.base.zero;
		const sparseBlocks = !baseZero && this.base instanceof SparseBase && Object.getPrototypeOf(this.base) === SparseBase.prototype && this.base.read === SparseBase.prototype.read
			? this.base.blocks : null;
		const cur = { vi: 0, vStart: 0 };
		// Blocks in memory are copied directly into views now: by the time a store
		// or base read returns, a save may have committed and dropped them.
		for (let b = b0; b <= b1; b++) {
			const blk = this.mem.get(b) ?? this.#takeAhead(b);
			const s = Math.max(off, b * BLOCK), e = Math.min(off + len, (b + 1) * BLOCK);
			if (blk) {
				copyPartToViews(views, off, blk, b, s, e, cur);
			} else if (this.stored.has(b)) {
				fromStore.push(b);
			} else if (baseZero) {
				zeroViewsAt(views, s - off, e - s, cur);
			} else if (sparseBlocks) {
				const sb = sparseBlocks.get(b);
				if (!sb || !sb.length) zeroViewsAt(views, s - off, e - s, cur);
				else writeViewsAt(views, s - off, sb, s - b * BLOCK, e - s, cur);
			} else {
				fromBase.push(b);
			}
		}
		const stored = fromStore.length ? this.#loadAhead(fromStore) : undefined;
		let based: Promise<Uint8Array> | undefined;
		// One base read covering the base blocks (contiguous for HttpBase's coalescing).
		const lo = fromBase.length ? Math.max(off, fromBase[0]! * BLOCK) : 0;
		const putBase = (buf: Uint8Array) => {
			const bc = { vi: 0, vStart: 0 };
			for (const b of fromBase) {
				const s = Math.max(off, b * BLOCK), e = Math.min(off + len, (b + 1) * BLOCK);
				writeViewsAt(views, s - off, buf, s - lo, e - s, bc);
			}
		};
		if (fromBase.length) {
			const r = this.base.read(lo, Math.min(off + len, (fromBase.at(-1)! + 1) * BLOCK) - lo);
			if (r instanceof Promise) based = r;
			else putBase(r);
		}
		if (!stored && !based) return;
		// Copy only once both have arrived: if one fails, the request ends, and
		// the other must not write to the guest's pages after that.
		return Promise.all([stored, based]).then(([m, buf]) => {
			if (m) {
				const sc = { vi: 0, vStart: 0 };
				for (const b of fromStore) {
					const s = Math.max(off, b * BLOCK), e = Math.min(off + len, (b + 1) * BLOCK);
					copyPartToViews(views, off, m.get(b)!, b, s, e, sc);
				}
			}
			if (buf) putBase(buf);
		});
	}

	/** Store records of the given blocks: Map block -> Uint8Array(BLOCK) | ZERO_BLOCK. */
	#load(blocks: number[]): Promise<Map<number, Uint8Array>> {
		const want = blocks.filter((b) => !this.loading.has(b));
		if (want.length) {
			this.stats.storeReads++;
			this.stats.storeBlocksRead += want.length;
			const p = this.store!.getBlocks(want);
			for (const b of want) {
				const one = p.then((m) => {
					const v = m.get(b);
					if (v === undefined) throw new Error(`block ${b} is missing from the store`);
					return v.length ? v : ZERO;
				});
				one.catch(() => {});
				this.loading.set(b, one);
				const clear = () => { if (this.loading.get(b) === one) this.loading.delete(b); };
				one.then(clear, clear);
			}
		}
		return Promise.all(blocks.map((b) => this.loading.get(b)!)).then((vals) => new Map(blocks.map((b, i) => [b, vals[i]!])));
	}

	static readonly RA_MIN = 8;
	static readonly RA_MAX = 128;
	/** Most blocks kept ahead (4 MiB); the oldest go first. */
	static readonly AHEAD_MAX = 1024;

	/** A block fetched ahead, removed from the readahead buffer. */
	#takeAhead(b: number): Uint8Array | undefined {
		const v = this.ahead.get(b);
		if (v === undefined) return undefined;
		this.ahead.delete(b);
		this.stats.aheadHits++;
		return v;
	}

	/** Drop block b from the readahead buffer (it is being written). */
	#dropAhead(b: number): void {
		this.ahead.delete(b);
		this.aheadPending.delete(b);
	}

	/**
	 * #load(blocks) plus, in the same store request, the stored blocks after
	 * them that are not in memory: RA_MIN of them, doubling up to RA_MAX
	 * while the misses stay sequential (each starts within the last window).
	 */
	#loadAhead(blocks: number[]): Promise<Map<number, Uint8Array>> {
		const first = blocks[0]!, last = blocks.at(-1)!;
		const seq = first > this.#raEnd - this.#raSize && first <= this.#raEnd + 1;
		this.#raSize = seq ? Math.min(this.#raSize * 2, CowDisk.RA_MAX) : CowDisk.RA_MIN;
		this.#raEnd = Math.min(last + this.#raSize, Math.ceil(this.size / BLOCK) - 1);
		const extra: number[] = [];
		for (let b = last + 1; b <= this.#raEnd; b++) {
			if (this.stored.has(b) && !this.mem.has(b) && !this.ahead.has(b) && !this.aheadPending.has(b) && !this.loading.has(b)) extra.push(b);
		}
		if (!extra.length) return this.#load(blocks);
		for (const b of extra) this.aheadPending.add(b);
		this.stats.aheadBlocks += extra.length;
		const all = this.#load([...blocks, ...extra]);
		void all.then((m) => {
			for (const b of extra) {
				if (!this.aheadPending.delete(b)) continue; // written meanwhile
				this.ahead.set(b, m.get(b)!);
			}
			for (const b of this.ahead.keys()) {
				if (this.ahead.size <= CowDisk.AHEAD_MAX) break;
				this.ahead.delete(b);
			}
		}, () => { for (const b of extra) this.aheadPending.delete(b); });
		return all;
	}

	// --- writes --------------------------------------------------------------

	/**
	 * Run fn for blocks [b0, b1] after every pending asynchronous write on
	 * them (a read-modify-write of a block that is not in memory). If fn ends
	 * up asynchronous itself, later writes to those blocks wait for it, so
	 * writes to a block are applied in submission order and a stale fetch
	 * never overwrites a newer write.
	 */
	#serial(b0: number, b1: number, fn: () => MaybePromise<unknown>): MaybePromise<unknown> {
		const waits: Promise<void>[] = [];
		for (let b = b0; b <= b1; b++) {
			const p = this.busy.get(b);
			if (p && waits.at(-1) !== p) waits.push(p);
		}
		const r = waits.length ? Promise.all(waits).then(fn) : fn();
		if (r instanceof Promise) {
			const tail = r.then(() => {}, () => {});
			for (let b = b0; b <= b1; b++) this.busy.set(b, tail);
			void tail.then(() => {
				for (let b = b0; b <= b1; b++) if (this.busy.get(b) === tail) this.busy.delete(b);
			});
		}
		return r;
	}

	/** A write is submitted: the first one after open() or a seal starts a new generation. */
	#touch(): void {
		if (!this.#sealed) return;
		this.#sealed = false;
		this.gen++;
	}

	write(off: number, views: Uint8Array[]): MaybePromise<unknown> {
		this.#touch();
		let len = 0;
		for (const v of views) len += v.length;
		if (!len) return;
		const b0 = Math.floor(off / BLOCK), b1 = Math.floor((off + len - 1) / BLOCK);
		if (this.busy.size) {
			for (let b = b0; b <= b1; b++) {
				if (this.busy.has(b)) {
					const data = gather(views);
					return this.#serial(b0, b1, () => this.#writeNow(off, data));
				}
			}
		}
		const r = this.#writeViews(off, len, views, b0, b1);
		if (r instanceof Promise) {
			const tail = r.then(() => {}, () => {});
			for (let b = b0; b <= b1; b++) this.busy.set(b, tail);
			void tail.then(() => {
				for (let b = b0; b <= b1; b++) if (this.busy.get(b) === tail) this.busy.delete(b);
			});
		}
		return r;
	}

	#writeViews(off: number, len: number, views: Uint8Array[], b0: number, b1: number): MaybePromise<unknown> {
		const partial: Array<[number, number, Uint8Array]> = [];
		const cur = { vi: 0, vStart: 0 };
		for (let b = b0; b <= b1; b++) {
			const s = Math.max(off, b * BLOCK), e = Math.min(off + len, (b + 1) * BLOCK);
			const n = e - s;
			const at = s - b * BLOCK;
			if (n === BLOCK || this.mem.has(b)) {
				let blk = this.mem.get(b);
				if (n === BLOCK) {
					if (!blk || blk === ZERO || this.frozen.has(blk) || SHARED.has(blk)) blk = new Uint8Array(BLOCK);
				} else if (blk === ZERO) {
					blk = new Uint8Array(BLOCK);
				} else if (this.frozen.has(blk!) || SHARED.has(blk!)) {
					blk = new Uint8Array(blk!);
				}
				readViewsAt(views, s - off, blk!, at, n, cur);
				this.mem.set(b, blk!);
				this.dirty.add(b);
				this.loading.delete(b);
				this.#dropAhead(b);
			} else {
				const slice = new Uint8Array(n);
				readViewsAt(views, s - off, slice, 0, n, cur);
				partial.push([b, at, slice]);
			}
		}
		if (!partial.length) return;
		this.stats.rmw += partial.length;
		const pending: Promise<void>[] = [];
		for (const [b, at, slice] of partial) {
			const apply = (curBlk: Uint8Array) => {
				if (!this.mem.has(b)) this.mem.set(b, curBlk);
				this.#put(b, slice, at);
			};
			const r = this.#current(b);
			if (r instanceof Promise) pending.push(r.then(apply));
			else apply(r);
		}
		if (pending.length) return Promise.all(pending);
	}

	#writeNow(off: number, data: Uint8Array): MaybePromise<unknown> {
		const len = data.length;
		const b0 = Math.floor(off / BLOCK), b1 = Math.floor((off + len - 1) / BLOCK);
		const partial: Array<[number, number, number]> = [];
		for (let b = b0; b <= b1; b++) {
			const s = Math.max(off, b * BLOCK), e = Math.min(off + len, (b + 1) * BLOCK);
			if (e - s === BLOCK || this.mem.has(b)) this.#put(b, data.subarray(s - off, e - off), s - b * BLOCK);
			else partial.push([b, s, e]);
		}
		if (!partial.length) return;
		// Read-modify-write of blocks that are not in memory: their current
		// content comes from the store or the base.
		this.stats.rmw += partial.length;
		const pending: Promise<void>[] = [];
		for (const [b, s, e] of partial) {
			const apply = (cur: Uint8Array) => {
				// Writes to b are serialized (#serial), so nothing put b in memory
				// meanwhile; check anyway rather than lose data.
				if (!this.mem.has(b)) this.mem.set(b, cur);
				this.#put(b, data.subarray(s - off, e - off), s - b * BLOCK);
			};
			const r = this.#current(b);
			if (r instanceof Promise) pending.push(r.then(apply));
			else apply(r);
		}
		if (pending.length) return Promise.all(pending);
	}

	/** A fresh, modifiable copy of block b's current content (from the store or the base). */
	#current(b: number): MaybePromise<Uint8Array> {
		const fresh = (src: Uint8Array) => {
			const blk = new Uint8Array(BLOCK);
			if (src !== ZERO) blk.set(src);
			return blk;
		};
		const ahead = this.#takeAhead(b);
		if (ahead) return fresh(ahead);
		if (this.stored.has(b)) return this.#load([b]).then((m) => fresh(m.get(b)!));
		const r = this.base.read(b * BLOCK, Math.min(BLOCK, this.size - b * BLOCK));
		return r instanceof Promise ? r.then(fresh) : fresh(r);
	}

	/** Put src at byte `at` of block b. A partial put needs b in memory. */
	#put(b: number, src: Uint8Array, at: number): void {
		let blk = this.mem.get(b);
		if (src.length === BLOCK) {
			if (!blk || blk === ZERO || this.frozen.has(blk) || SHARED.has(blk)) blk = new Uint8Array(BLOCK);
		} else if (blk === undefined) {
			throw new Error("internal: partial put of a block not in memory");
		} else if (blk === ZERO) {
			blk = new Uint8Array(BLOCK);
		} else if (this.frozen.has(blk) || SHARED.has(blk)) {
			blk = new Uint8Array(blk); // an in-flight save or a snapshot holds the old buffer (a copy, also for a Buffer)
		}
		blk.set(src, at);
		this.mem.set(b, blk);
		this.dirty.add(b);
		this.loading.delete(b);
		this.#dropAhead(b);
	}

	/** Block b becomes all zeros. */
	#zero(b: number): void {
		this.#dropAhead(b);
		// An earlier version of a resident block may still be on its way to the store.
		if (this.base.zero && !this.stored.has(b) && !(this.saving && this.mem.has(b))) {
			// Already zeros in the base and not being saved: nothing to store or delete.
			this.mem.delete(b);
			this.dirty.delete(b);
			return;
		}
		this.mem.set(b, ZERO);
		this.dirty.add(b);
		this.loading.delete(b);
	}

	discard(off: number, len: number): MaybePromise<unknown> {
		return this.writeZeroes(off, len);
	}

	writeZeroes(off: number, len: number): MaybePromise<unknown> {
		this.#touch();
		const b0 = Math.floor(off / BLOCK), b1 = Math.floor((off + len - 1) / BLOCK);
		return this.#serial(b0, b1, () => {
			const f0 = Math.ceil(off / BLOCK), f1 = Math.floor((off + len) / BLOCK); // full blocks [f0, f1)
			if (f0 >= f1) return this.#writeNow(off, new Uint8Array(len));
			for (let b = f0; b < f1; b++) this.#zero(b);
			const ps: unknown[] = [];
			if (off < f0 * BLOCK) ps.push(this.#writeNow(off, new Uint8Array(f0 * BLOCK - off)));
			if (off + len > f1 * BLOCK) ps.push(this.#writeNow(f1 * BLOCK, new Uint8Array(off + len - f1 * BLOCK)));
			const p = ps.filter((x) => x instanceof Promise);
			if (p.length) return Promise.all(p);
		});
	}

	// --- flush ---------------------------------------------------------------

	/**
	 * Save every block written so far in one store transaction; the flush
	 * completes when it has committed. Flushes are chained: one issued while
	 * a save is in flight waits for it (even with nothing new to save). On a
	 * failed save the blocks are dirty again (the next flush retries them)
	 * and the flush fails (EIO in the guest).
	 */
	flush(): MaybePromise<unknown> {
		const seq = this.flushes.begin();
		const busy = this.busy.size ? [...new Set(this.busy.values())] : null;
		if (!this.store || this.saveDisabled || (!busy && !this.saving && !this.#pending())) {
			this.flushes.done(seq);
			return;
		}
		return this.#chain(busy
			? async () => {
				await Promise.all(busy);
				await this.#commit(this.#take());
			}
			: () => this.#commit(this.#take()),
		).then(() => this.flushes.done(seq));
	}

	/** Something to save: dirty blocks, or a generation the store does not have yet. */
	#pending(): boolean {
		return this.dirty.size > 0 || this.gen !== this.storedGen;
	}

	/** Run fn after the save in flight (failed or not); it becomes the save in flight. */
	#chain(fn: () => Promise<void>): Promise<void> {
		const p = (this.saving ?? Promise.resolve()).catch(() => {}).then(fn);
		this.saving = p;
		const clear = () => { if (this.saving === p) this.saving = null; };
		p.then(clear, clear);
		return p;
	}

	/** Take the dirty blocks (and the generation they belong to) for one save. */
	#take(): { entries: Array<[number, Uint8Array]>; gen: number } {
		const entries: Array<[number, Uint8Array]> = [];
		for (const b of this.dirty) {
			const v = this.mem.get(b)!;
			entries.push([b, v]);
			if (v !== ZERO) this.frozen.add(v);
		}
		this.dirty.clear();
		return { entries, gen: this.gen };
	}

	/** Save taken blocks in one store transaction, with their generation. */
	async #commit({ entries, gen }: { entries: Array<[number, Uint8Array]>; gen: number }): Promise<void> {
		if (!this.store || this.saveDisabled || (!entries.length && gen === this.storedGen)) return;
		const puts: Array<[number, Uint8Array]> = [], dels: number[] = [];
		for (const [b, v] of entries) {
			if (v === ZERO && this.base.zero) dels.push(b); // zeros = no record
			else puts.push([b, v]);                         // (ZERO on another base: an empty record)
		}
		try {
			await this.store.save(puts, dels, gen !== this.storedGen ? { gen } : undefined);
		} catch (e) {
			this.stats.saveErrors++;
			for (const [b, v] of entries) {
				// Written again meanwhile? Then the newer content is dirty already.
				if (this.mem.get(b) === v) this.dirty.add(b);
				if (v !== ZERO) this.frozen.delete(v);
			}
			const err = e as Error;
			this.log(`[host] block: saving ${entries.length} blocks failed: ${err?.name ?? ""} ${err?.message ?? e}`);
			try { this.onError?.(e); } catch {}
			throw e;
		}
		if (gen > this.storedGen) this.storedGen = gen;
		this.stats.saves++;
		this.stats.blocksSaved += puts.length;
		this.stats.blocksDeleted += dels.length;
		for (const [b, v] of entries) {
			if (v === ZERO && this.base.zero) this.stored.delete(b);
			else this.stored.add(b);
			if (v !== ZERO) this.frozen.delete(v);
			this.loading.delete(b); // a later store read must see this record
			// Written again since? Then it stays (and is dirty).
			if (!this.dirty.has(b) && this.mem.get(b) === v) this.mem.delete(b);
		}
	}

	// --- snapshots -----------------------------------------------------------

	/** Identity of the base needed by a forkable snapshot. The overlay carries the writes. */
	forkSnapshotState(): DiskSnapshotState {
		if (this.store) throw new Error("forkable snapshots require an in-memory CowDisk without a store");
		if (this.base instanceof HttpBase && !this.base.validator) throw new Error("forkable snapshots need an HTTP base opened in strict mode with a validator");
		const name = this.base.snapshotIdentity?.() ?? this.base.identity;
		if (!name) throw new Error("its base image has no identity to check on restore");
		return { name, identity: `fork base ${name} size=${this.size}`, gen: 0 };
	}

	/**
	 * At the kernel's consistent point: share the overlay's blocks with the
	 * snapshot instead of copying them. Only the block map is copied; each
	 * buffer is marked shared, so the next write to its block, here or in a
	 * fork, copies that one block first.
	 */
	forkSnapshotSeal(): { state: DiskSnapshotState; done: Promise<void> } {
		const state = this.forkSnapshotState();
		const overlay = new Map(this.mem);
		for (const v of overlay.values()) if (v !== ZERO) SHARED.add(v);
		return { state: { ...state, overlay }, done: Promise.resolve() };
	}

	/**
	 * Check a snapshot's overlay against this disk without changing it: the
	 * blocks to load with loadSnapshotOverlay(). A Buffer (Node) is copied
	 * once, since its slice() would not copy. Throws on an invalid overlay.
	 */
	checkSnapshotOverlay(overlay: ReadonlyMap<number, Uint8Array>): Map<number, Uint8Array> {
		if (!(overlay instanceof Map)) throw new Error("invalid snapshot disk overlay");
		if (this.store) throw new Error("forkable snapshots require an in-memory CowDisk without a store");
		if (this.busy.size) throw new Error("a write to the disk is in flight");
		const blocks = new Map<number, Uint8Array>();
		for (const [b, v] of overlay) {
			if (!Number.isSafeInteger(b) || b < 0 || b * BLOCK >= this.size || !(v instanceof Uint8Array) || (v.length !== BLOCK && v.length !== 0))
				throw new Error("invalid block in snapshot disk overlay");
			blocks.set(b, !v.length ? ZERO : Object.getPrototypeOf(v) === Uint8Array.prototype ? v : new Uint8Array(v));
		}
		return blocks;
	}

	/**
	 * Restore a snapshot's overlay into this disk, in place: its blocks become
	 * the snapshot's, and writes it had before are dropped. The disk keeps its
	 * options and stays the caller's object. It shares the buffers with the
	 * snapshot until it writes their blocks, so the snapshot can be restored
	 * again. `blocks` comes from checkSnapshotOverlay().
	 */
	loadSnapshotOverlay(blocks: ReadonlyMap<number, Uint8Array>): void {
		this.mem.clear();
		// As a fresh disk with these blocks: unwritten since the snapshot (a plain snapshot then sees only the blocks).
		this.gen = 0;
		this.#sealed = true;
		for (const [b, blk] of blocks) {
			if (blk !== ZERO) SHARED.add(blk);
			this.mem.set(b, blk);
		}
	}

	snapshotState(): DiskSnapshotState {
		if (this.persistent) {
			const name = this.store!.name ?? "store";
			return { name, identity: `store ${name} ${this.storeIdentity ?? ""} uid=${this.storeUid ?? "-"}`, gen: this.gen };
		}
		// The overlay lives in this process only: fine while there is none.
		const name = this.base.identity || "an in-memory disk";
		if (this.gen || this.mem.size) throw new Error(`${name} keeps its writes in memory only, and a snapshot does not save them`);
		if (!this.base.identity) throw new Error("its base image has no identity to check on restore");
		return { name, identity: `base ${this.base.identity}`, gen: 0 };
	}

	/**
	 * Take the dirty blocks now (no request is in flight, so no flush is
	 * queued) and save them with the current generation; later writes go
	 * to the next generation and later saves.
	 */
	snapshotSeal(): { state: DiskSnapshotState; done: Promise<void> } {
		const state = this.snapshotState();
		if (!this.persistent) return { state, done: Promise.resolve() };
		if (this.saving) throw new Error(`${state.name}: a save is in flight`);
		const taken = this.#take();
		this.#sealed = true;
		return { state, done: this.#chain(() => this.#commit(taken)) };
	}

	/** Stop saving to the store (before replacing or clearing it); the running kernel's further writes stay in memory. */
	detach(): void {
		this.saveDisabled = true;
	}

	/** Drop all local changes (memory and persisted). Only while the kernel is not running. */
	async reset(): Promise<void> {
		this.mem.clear();
		this.dirty.clear();
		this.stored.clear();
		this.ahead.clear();
		this.aheadPending.clear();
		if (this.store) await this.store.clear();
	}

	// --- export --------------------------------------------------------------

	/**
	 * The disk's current content as a kwsparse image (uncompressed), in
	 * parts (Blobs, so a browser can keep large exports out of the JS heap;
	 * gzipBlob() compresses them). Reads the store in batches. The base must
	 * be a ZeroBase or a SparseBase.
	 */
	async exportParts({ batch = 256 }: { batch?: number } = {}): Promise<{ size: number; blocks: number; parts: BlobPart[] }> {
		if (!this.base.zero && !this.base.keys) throw new Error("export needs a zero or sparse base");
		const keys = new Set([...(this.base.keys?.() ?? []), ...this.stored, ...this.mem.keys()]);
		const sorted = [...keys].sort((a, b) => a - b);
		const indices: number[] = [], parts: BlobPart[] = [];
		for (let i = 0; i < sorted.length; i += batch) {
			const part = sorted.slice(i, i + batch);
			const vals = new Map<number, Uint8Array>();
			const fromStore: number[] = [];
			for (const b of part) {
				const m = this.mem.get(b);
				if (m) vals.set(b, m === ZERO ? m : m.slice());
				else if (this.stored.has(b)) fromStore.push(b);
				else vals.set(b, this.base.read(b * BLOCK, BLOCK) as Uint8Array); // zero or sparse: synchronous
			}
			if (fromStore.length) for (const [b, v] of await this.#load(fromStore)) vals.set(b, v);
			const list: Uint8Array<ArrayBuffer>[] = [];
			for (const b of part) {
				const v = vals.get(b);
				if (!v || v === ZERO || !v.length || isZeroBlock(v)) continue;
				indices.push(b);
				list.push(v as Uint8Array<ArrayBuffer>);
			}
			if (list.length) parts.push(new Blob(list));
		}
		const head = kwsparseHeader(this.size, BLOCK, indices) as Uint8Array<ArrayBuffer>;
		return { size: this.size, blocks: indices.length, parts: [head, ...parts] };
	}
}

// ---------------------------------------------------------------------------
// Read-only base fetched lazily with HTTP Range requests.

/** The distro header in the first bytes of an image (format: distro.ts). */
export interface DistroHeader {
	/** The image's size when it was built (a header of another size is ignored). */
	size: number;
	/** Bytes from the start of the image that a boot reads (= size: the whole image; 0: no hint). */
	prefetch: number;
	/** The end of the warm set, [prefetch, background), fetched in the background once the guest first reads in it (0: none). */
	background: number;
	/** The distro's name (/usr/lib/kw-distro) and image id (/usr/lib/kw-image). */
	distro: string;
	image: string;
}

const HEADER_MAGIC = "KWDISTRO";

/**
 * The total size in a 206 response to a Range request for [start, end),
 * after checking that its Content-Range is that interval (cut at the end of
 * the image), so that no other part of the image is kept as this one.
 */
function rangeSize(r: Response, start: number, end: number, url: string): number {
	const header = r.headers.get("content-range");
	const m = /^bytes (\d+)-(\d+)\/(\d+)$/i.exec(header ?? "");
	const size = Number(m?.[3]);
	if (r.status === 206 && m && Number.isSafeInteger(size) && size > start &&
		Number(m[1]) === start && Number(m[2]) === Math.min(end, size) - 1) return size;
	void r.body?.cancel().catch(() => {});
	throw new Error(`${url}: range ${start}-${end - 1}: HTTP ${r.status}, Content-Range ${header ?? "missing"}`);
}

/** The distro header at offset 0 of an image, or null (none, another version, or another size than `size`). */
export function readDistroHeader(head: Uint8Array, size?: number): DistroHeader | null {
	if (head.length < 128) return null;
	for (let i = 0; i < 8; i++) if (head[i] !== HEADER_MAGIC.charCodeAt(i)) return null;
	const dv = new DataView(head.buffer, head.byteOffset, 128);
	const hlen = dv.getUint32(12, true);
	if (dv.getUint32(8, true) !== 1 || hlen < 128) return null;
	const n = Number(dv.getBigUint64(16, true)), prefetch = Math.min(Number(dv.getBigUint64(24, true)), n);
	if (size !== undefined && n !== size) return null;
	// A longer header (136) adds `background` at 128; one that names no more than the prefetch means none.
	const bg = hlen >= 136 && head.length >= 136 ? Math.min(Number(new DataView(head.buffer, head.byteOffset, 136).getBigUint64(128, true)), n) : 0;
	const str = (b: Uint8Array) => new TextDecoder().decode(b.subarray(0, b.indexOf(0) < 0 ? b.length : b.indexOf(0)));
	return { size: n, prefetch, background: bg > prefetch ? bg : 0, distro: str(head.subarray(32, 64)), image: str(head.subarray(64, 128)) };
}

export interface HttpBaseOptions {
	/** Fetch granularity (power of two), default 256 KiB. */
	chunkSize?: number;
	/**
	 * Largest Range request after the prefetch, default 4 MiB. With
	 * `cacheTurns` it is also the size of the aligned blocks that each have
	 * a URL of their own (a block is floor(maxRequest / chunkSize) chunks):
	 * a lazy run, a read-ahead window and a background piece each stay in
	 * one block (the prefetch keeps the image's URL and can span several).
	 */
	maxRequest?: number;
	/**
	 * Read-ahead for sequential readers: a read that misses right after
	 * chunks already here (or on their way) also fetches the chunks after
	 * it, in a separate request, four chunks at first and doubling while the
	 * reader keeps up, up to this many bytes; the next window is asked for
	 * once the reader is halfway into the last one (with `cacheTurns`, a
	 * window stops at the end of its block, and one right after the read's
	 * own range, in its block, comes in that range's request). Chunks
	 * arrive streamed, so a read waits only for its own bytes, and a failed
	 * read-ahead only leaves its chunks to lazy reads. Default 4 MiB; 0 or
	 * false: off.
	 */
	readAhead?: number | false;
	/**
	 * Every range must come from the image open() saw: the same total size
	 * and, when open() got one, the same ETag (or Last-Modified). A range of
	 * a changed image then fails (EIO in the guest) instead of mixing two
	 * images' blocks. Default false.
	 */
	strict?: boolean;
	/**
	 * Hold ranges to the image's size only, never to the ETag or
	 * Last-Modified open() saw, also with `strict` (which then checks the
	 * size alone), and use the HTTP cache in its default mode (`no-store`
	 * for a request that goes around it, `cacheTurns`). For hosts
	 * whose edge nodes give one file different validators: GitHub Pages'
	 * ETag is its unpack time, which can differ by a second between nodes,
	 * so a range from another node failed although its bytes were the same.
	 * A changed image of the same size then goes unnoticed (safe when the
	 * URL names one build, such as a content hash in the file name), and the
	 * image's identity (snapshots, saved overlays) leaves the validator out.
	 * Default false.
	 */
	ignoreValidator?: boolean;
	/**
	 * Fetch the first `prefetch` bytes right after open(), in one streaming
	 * request (the image's size: one plain GET of the whole image, which
	 * HTTP caches keep). Reads inside it wait for its bytes instead of
	 * making their own requests; reads after it are lazy ranges, and so is
	 * everything if it fails. Default: what the image's distro header says
	 * (distro.ts), else nothing; false: nothing.
	 */
	prefetch?: number | false;
	/**
	 * Then fetch [prefetch, background) in the background (the warm set:
	 * the files of a command a user may run next, Debian's apt): once the
	 * prefetch has settled and the guest has first read in that range (it
	 * runs one of them; a guest that never does fetches none of it),
	 * in sequential streamed pieces of `maxRequest` bytes, one at a time, so
	 * a read waits at most for its own bytes of the piece in flight and
	 * fetches chunks of a later piece (or of one waiting for its turn,
	 * `cacheTurns`) itself. Not with the browser's Save-Data
	 * set. Default: what the image's distro header says, unless `prefetch`
	 * is false; false: nothing.
	 */
	background?: number | false;
	/**
	 * Browsers: take turns on the HTTP cache. Chrome lets one request at a
	 * time use a URL's cache entry: the others wait for its response
	 * headers, and a range that joins an entry while another is written into
	 * it can make Chrome drop the entry. With this, one request at a time
	 * uses it: a lazy or read-ahead range asked meanwhile skips the cache
	 * (`cache: "no-store"`, still checked like any other), and the prefetch
	 * and background pieces wait for their turn. And each aligned block of
	 * `maxRequest` bytes goes to the image's URL with `?kwb=<block>` (a
	 * fragment stays last), an entry of its own, so that ranges in
	 * different blocks are fetched and cached at once; the opening request
	 * and the prefetch keep the image's URL. Not for a URL with a query of
	 * its own (a signed one, fetched as it is) or one that is not http(s)
	 * (blob:, data:): one entry then. So the server, and a cache in front of
	 * it keyed on the whole URL, must answer `?kwb=<n>` as the file itself.
	 * Default false: every request uses the cache and the image's URL, as on
	 * Node (which has no HTTP cache); js/web's HTTP disks turn it on.
	 */
	cacheTurns?: boolean;
	/** Host diagnostics (a failed prefetch); default console.warn. */
	log?: (msg: string) => void;
}

/** What an HttpBase fetched (HttpBase.stats). */
export interface HttpBaseStats {
	/** Requests (open()'s probe included) and the bytes they brought. */
	requests: number;
	bytes: number;
	/** Range requests made for reads (not the probe, the prefetch or read-ahead; one that also brings a read-ahead window counts here and in aheadRequests). */
	lazyRequests: number;
	/** The prefetch: its size (0: none), the bytes it brought, and how it went. */
	prefetch: number;
	prefetchBytes: number;
	prefetchState: "none" | "running" | "done" | "failed";
	/** The background tier [prefetch, background), fetched once the guest reads in it: its end (0: none), the bytes it brought, and how it went (waiting: for that read). */
	background: number;
	backgroundBytes: number;
	backgroundState: "none" | "waiting" | "running" | "done" | "failed" | "skipped";
	/** Read-ahead (HttpBaseOptions.readAhead): range requests made ahead of a sequential reader, and the bytes they brought. */
	aheadRequests: number;
	aheadBytes: number;
}

export class HttpBase implements DiskBase {
	url = "";
	size = 0;
	identity = "";
	chunkSize = 0;
	maxChunks = 0;
	/** Chunk index -> data. */
	chunks: Map<number, Uint8Array> = new Map();
	/** Chunk index -> fetch in flight (a prefetched chunk: until its bytes arrived). */
	pending: Map<number, Promise<void>> = new Map();
	/** The background tier's chunks [c0, c1) and what starts it, until the first read in them (HttpBaseOptions.background). */
	#warm: { c0: number; c1: number; go: () => void } | null = null;
	stats: HttpBaseStats = {
		requests: 0, bytes: 0, lazyRequests: 0, prefetch: 0, prefetchBytes: 0, prefetchState: "none",
		background: 0, backgroundBytes: 0, backgroundState: "none", aheadRequests: 0, aheadBytes: 0,
	};
	/** strict: the ETag or Last-Modified open() saw ("" if none), which every range must carry. */
	validator: string | null = null;
	/** The distro header of the image, if it has one. */
	header: DistroHeader | null = null;
	log: (msg: string) => void = (m) => console.warn(m);

	/**
	 * Open the image: one Range request for its first chunk, which tells the
	 * size, the validator and the distro header (and is kept). Then the
	 * prefetch, if any, starts (see HttpBaseOptions.prefetch), and the
	 * background tier waits for its turn (HttpBaseOptions.background).
	 */
	static async open(url: string, { chunkSize = 256 * 1024, maxRequest = 4 * 1024 * 1024, readAhead = 4 * 1024 * 1024, strict = false, ignoreValidator = false, prefetch, background, cacheTurns = false, log }: HttpBaseOptions = {}): Promise<HttpBase> {
		// The one request that asks the server (a cached copy is revalidated):
		// its validator is what every later, cached response is held to.
		const r = await fetch(url, { headers: { range: `bytes=0-${chunkSize - 1}` }, cache: "no-cache" });
		if (!r.ok) throw new Error(`${url}: HTTP ${r.status}`);
		if (r.status !== 206) {
			void r.body?.cancel().catch(() => {});
			throw new Error(`${url}: server does not support Range requests`);
		}
		const size = rangeSize(r, 0, chunkSize, url);
		const head = new Uint8Array(await r.arrayBuffer());
		const b = new HttpBase();
		b.url = url;
		b.size = size;
		if (log) b.log = log;
		const validator = ignoreValidator ? "" : r.headers.get("etag") ?? r.headers.get("last-modified") ?? "";
		b.identity = `${url} ${b.size} ${validator}`;
		if (strict) b.validator = validator;
		b.#seen = validator;
		b.#cacheTurns = cacheTurns;
		b.chunkSize = chunkSize;
		b.maxChunks = Math.max(1, Math.floor(maxRequest / chunkSize));
		// Block URLs (cacheTurns): http(s) or relative, without a query of its own.
		const path = url.split("#", 1)[0]!;
		if (cacheTurns && !path.includes("?") && (/^https?:/i.test(path) || !/^[a-z][a-z\d+.-]*:/i.test(path))) {
			b.#block = b.maxChunks;
			b.#urlParts = [path, url.slice(path.length)];
		}
		b.#aheadMax = readAhead ? Math.max(1, Math.floor(readAhead / chunkSize)) : 0;
		b.stats.requests++;
		b.stats.bytes += head.length;
		// A body of another length than its Content-Range is not kept (read again lazily).
		if (head.length === Math.min(chunkSize, b.size)) b.#put(0, head);
		b.header = readDistroHeader(head, b.size);
		const n = prefetch === false ? 0 : Math.min(b.size, Math.max(0, prefetch ?? b.header?.prefetch ?? 0));
		const boot = n > 0 ? b.#prefetch(n, validator) : Promise.resolve();
		const bg = background === false || (prefetch === false && background === undefined) ? 0
			: Math.min(b.size, Math.max(0, background ?? b.header?.background ?? 0));
		if (bg > n) void b.#background(n, bg, validator, boot);
		return b;
	}

	read(off: number, len: number): MaybePromise<Uint8Array> {
		const cs = this.chunkSize;
		const c0 = Math.floor(off / cs), c1 = Math.floor((off + len - 1) / cs);
		const w = this.#warm;
		if (w && c1 >= w.c0 && c0 < w.c1) {
			this.#warm = null;
			w.go();
		}
		const waits: Promise<void>[] = [];
		const runs: [number, number][] = [];
		let runStart = -1, miss = -1;
		const flushRun = (end: number) => {
			if (runStart >= 0) runs.push([runStart, end]);
			runStart = -1;
		};
		for (let c = c0; c <= c1; c++) {
			if (this.chunks.has(c)) { flushRun(c); continue; }
			const p = this.pending.get(c);
			if (p) { flushRun(c); waits.push(p); continue; }
			if (runStart < 0) runStart = c;
			if (miss < 0) miss = c;
			if (c - runStart + 1 >= this.maxChunks || (c + 1) % this.#block === 0) flushRun(c + 1);
		}
		flushRun(c1 + 1);
		const ahead = this.#aheadMax ? this.#readAhead(miss, c1) : null;
		// cacheTurns: a window right after the last run, in its block, comes in its request (one turn, not two).
		const last = runs.at(-1);
		const fold = !!(this.#cacheTurns && ahead && last && ahead[0] === last[1]
			&& ahead[1] <= Math.min(last[0] + this.maxChunks, this.#blockEnd(last[0])));
		for (const [a, e] of runs) {
			this.#fetchRun(a, fold && e === last![1] ? ahead![1] : e, e);
			for (let c = a; c < e; c++) waits.push(this.pending.get(c)!);
		}
		if (ahead && !fold) this.#fetchRun(ahead[0], ahead[1], ahead[0]);
		const assemble = () => {
			if (c0 === c1) {
				const s = off - c0 * cs;
				return this.chunks.get(c0)!.subarray(s, s + len);
			}
			const out = new Uint8Array(len);
			for (let c = c0; c <= c1; c++) {
				const s = Math.max(off, c * cs), e = Math.min(off + len, (c + 1) * cs);
				out.set(this.chunks.get(c)!.subarray(s - c * cs, e - c * cs), s - off);
			}
			return out;
		};
		if (!waits.length) return assemble();
		// A failed prefetch settles its chunks without data: read them again (lazily).
		return Promise.all(waits).then(() => {
			for (let c = c0; c <= c1; c++) if (!this.chunks.has(c)) return this.read(off, len);
			return assemble();
		});
	}

	/** Check a response against the image open() saw: its size (`total`, if known) and, if given, its validator. */
	#check(r: Response, total: number | undefined, what: string, validator: string | null = this.validator): void {
		const v = r.headers.get("etag") ?? r.headers.get("last-modified") ?? "";
		if ((total === undefined || total === this.size) && !(validator && v && v !== validator)) return;
		void r.body?.cancel().catch(() => {});
		throw new Error(`${this.url}: ${what}: the image changed since it was opened (size ${total ?? "?"}, ${v || "no validator"}; opened as ${this.size}, ${validator || "no validator"})`);
	}

	/** The validator open() saw ("" if the server sends none). */
	#seen = "";

	/**
	 * Fetch a part of the image at `url`. With `cached` (the request has its
	 * turn, #tryTurn), from the browser's HTTP cache if it has it, without
	 * asking the server again: open() already did, and `ok` holds the
	 * response to that validator (#check). A cached copy that fails (it is of
	 * another build of the image) is fetched again from the server. Without
	 * a validator nothing could tell a stale copy, so the cache mode is the
	 * browser's default. Without `cached`: around the cache (`no-store`).
	 */
	async #get(url: string, headers: Record<string, string> | undefined, ok: (r: Response) => void, cached: boolean): Promise<Response> {
		const init: RequestInit = headers ? { headers } : {};
		if (!cached || !this.#seen) {
			const r = await fetch(url, cached ? init : { ...init, cache: "no-store" });
			ok(r);
			return r;
		}
		const c = await fetch(url, { ...init, cache: "force-cache" });
		try {
			ok(c);
			return c;
		} catch {}
		const r = await fetch(url, { ...init, cache: "reload" });
		ok(r);
		return r;
	}

	/**
	 * A turn on `url`'s HTTP cache entry (HttpBaseOptions.cacheTurns): the
	 * function that ends it, to call once the body is read or cancelled, or
	 * null while another request has it (go around the cache). Without
	 * cacheTurns every request has one.
	 */
	#tryTurn(url: string): (() => void) | null {
		if (!this.#cacheTurns) return () => {};
		if (this.#busy.has(url)) return null;
		this.#busy.set(url, []);
		return this.#holdTurn(url);
	}

	/** The turn on `url` once the requests before have ended theirs (#tryTurn returned null). */
	#waitTurn(url: string): Promise<() => void> {
		return new Promise((go) => this.#busy.get(url)!.push(() => go(this.#holdTurn(url))));
	}

	/** The end of a turn on `url` just taken: hands it to the next waiter, or frees it. Ends once. */
	#holdTurn(url: string): () => void {
		let held = true;
		return () => {
			if (!held) return;
			held = false;
			const next = this.#busy.get(url)!.shift();
			if (next) next();
			else this.#busy.delete(url);
		};
	}

	/** cacheTurns: the URLs a request has the turn on (#tryTurn), each with the streams waiting for it. */
	#cacheTurns = false;
	#busy = new Map<string, (() => void)[]>();

	/** cacheTurns: chunks per block with a URL of its own (Infinity: none), and the image's URL without and with its fragment. */
	#block = Infinity;
	#urlParts = ["", ""];

	/** The URL of the block chunk `c` is in: the image's with `?kwb=<block>` (before a fragment), or the image's. */
	#blockUrl(c: number): string {
		return this.#block === Infinity ? this.url : `${this.#urlParts[0]}?kwb=${Math.floor(c / this.#block)}${this.#urlParts[1]}`;
	}

	/** The chunk after the block chunk `c` is in (Infinity: no blocks). */
	#blockEnd(c: number): number {
		return (Math.floor(c / this.#block) + 1) * this.#block;
	}

	/**
	 * Read-ahead (HttpBaseOptions.readAhead): the largest window in chunks
	 * (0: off), the chunk after the last window (-1: none), the size it was
	 * asked with (the next one doubles it) and the size it got (cut at a
	 * chunk here or the end of its block; the halfway mark).
	 */
	#aheadMax = 0;
	#aheadEnd = -1;
	#aheadWin = 0;
	#aheadLen = 0;

	/**
	 * After a read of chunks up to `last` that fetched from chunk `miss` on
	 * (-1: it fetched nothing): a miss right after chunks here or on their
	 * way starts a window after the read (or, when the reader caught up with
	 * the last window, a window twice its size); a read halfway into the last
	 * window asks for the next one, twice its size. A window stops before a
	 * chunk that is here or on its way, at the end of its block (cacheTurns)
	 * and at the end of the image. Returns the window [from, to) to fetch
	 * (read() asks for it), or null.
	 */
	#readAhead(miss: number, last: number): [number, number] | null {
		const max = this.#aheadMax;
		let from: number, win: number;
		if (miss > 0 && (this.chunks.has(miss - 1) || this.pending.has(miss - 1))) {
			win = Math.min(max, miss === this.#aheadEnd ? this.#aheadWin * 2 : 4);
			from = last + 1;
		} else if (miss < 0 && last < this.#aheadEnd && last >= this.#aheadEnd - Math.ceil(this.#aheadLen / 2)) {
			win = Math.min(max, this.#aheadWin * 2);
			from = this.#aheadEnd;
		} else return null;
		const n = Math.min(Math.ceil(this.size / this.chunkSize), this.#blockEnd(from));
		let to = from;
		while (to < n && to - from < win && !this.chunks.has(to) && !this.pending.has(to)) to++;
		if (to === from) return null;
		this.#aheadEnd = to;
		this.#aheadWin = win;
		this.#aheadLen = to - from;
		return [from, to];
	}

	/**
	 * Fetch chunks [c0, c1) in one Range request, streamed: each chunk is
	 * kept, and its readers resume, as soon as its bytes are in (a reader
	 * waits on its chunks in `pending`). Chunks from `aheadFrom` on are
	 * read-ahead. If the request fails, a read's chunks reject (the guest
	 * gets EIO), while read-ahead chunks settle without data, so that their
	 * reads fetch them lazily.
	 */
	#fetchRun(c0: number, c1: number, aheadFrom: number): void {
		const cs = this.chunkSize;
		const start = c0 * cs, end = Math.min(this.size, c1 * cs), aheadAt = Math.min(end, aheadFrom * cs);
		const settle = new Map<number, { p: Promise<void>; ok: () => void; fail: (e: unknown) => void }>();
		for (let c = c0; c < c1; c++) {
			let ok!: () => void, fail!: (e: unknown) => void;
			const p = new Promise<void>((res, rej) => { ok = res; fail = rej; });
			p.catch(() => {});   // a chunk nobody waits for may reject
			settle.set(c, { p, ok, fail });
			this.pending.set(c, p);
		}
		const done = (c: number, err?: unknown) => {
			const s = settle.get(c);
			if (!s) return;
			settle.delete(c);
			if (this.pending.get(c) === s.p) this.pending.delete(c);
			if (err === undefined || c >= aheadFrom) s.ok();
			else s.fail(err);
		};
		const what = `${aheadFrom === c0 ? "read-ahead" : "range"} ${start}-${end - 1}`;
		const url = this.#blockUrl(c0), turn = this.#tryTurn(url);
		let reader: ReadableStreamDefaultReader<Uint8Array> | undefined;
		this.stats.requests++;
		if (aheadFrom > c0) this.stats.lazyRequests++;
		if (aheadFrom < c1) this.stats.aheadRequests++;
		void (async () => {
			const r = await this.#get(url, { range: `bytes=${start}-${end - 1}` }, (r) => {
				this.#check(r, rangeSize(r, start, end, this.url), what, this.validator ?? this.#seen);
			}, turn !== null);
			if (!r.body) throw new Error(`${this.url}: ${what}: no response body`);
			reader = r.body.getReader();
			let pos = start, c = c0, cur = new Uint8Array(cs), fill = 0;
			for (;;) {
				const { done: eof, value } = await reader.read();
				if (eof) break;
				if (pos + value.length > end) throw new Error(`${this.url}: ${what}: longer than asked`);
				let o = 0;
				while (o < value.length) {
					const k = Math.min(cs - fill, value.length - o);
					cur.set(value.subarray(o, o + k), fill);
					fill += k;
					o += k;
					if (fill === cs || pos + o === end) {
						this.#put(c, fill === cs ? cur : cur.subarray(0, fill));
						// Holding a turn, the last chunk settles once it has ended (below): its reader may ask next.
						if (pos + o < end || !(this.#cacheTurns && turn)) done(c);
						c++;
						cur = new Uint8Array(cs);
						fill = 0;
					}
				}
				this.stats.aheadBytes += Math.max(0, pos + value.length - Math.max(pos, aheadAt));
				pos += value.length;
				this.stats.bytes += value.length;
			}
			if (pos !== end) throw new Error(`${this.url}: ${what}: short range read`);
			turn?.();
			done(c1 - 1);
		})().catch((e: unknown) => {
			void reader?.cancel().catch(() => {});
			turn?.();
			const err = e ?? new Error(`${this.url}: ${what} failed`);
			const left = [...settle.keys()];
			for (const c of left) done(c, err);
			if (left.some((c) => c >= aheadFrom)) this.log(`[host] ${this.url}: ${what} failed (${(e as Error)?.message ?? e}); reading ${aheadFrom > c0 ? "its read-ahead part " : ""}lazily`);
		});
	}

	/** Keep chunk c (the last one padded, so block reads are uniform). */
	#put(c: number, data: Uint8Array): void {
		if (data.length < this.chunkSize) {
			const full = new Uint8Array(this.chunkSize);
			full.set(data);
			data = full;
		}
		this.chunks.set(c, data);
	}

	/**
	 * The boot prefetch: [0, n) in one streamed request (#stream; n = size: a
	 * plain GET of the whole image). A failure leaves its chunks to lazy
	 * reads. The promise settles when it is over, and never rejects.
	 */
	#prefetch(n: number, validator: string): Promise<void> {
		const whole = n >= this.size;
		this.stats.prefetch = whole ? this.size : Math.min(this.size, Math.ceil(n / this.chunkSize) * this.chunkSize);
		this.stats.prefetchState = "running";
		return this.#stream(this.url, 0, n, validator, "prefetch", (k) => { this.stats.prefetchBytes += k; }).then(() => {
			this.stats.prefetchState = "done";
		}, (e: unknown) => {
			this.stats.prefetchState = "failed";
			this.log(`[host] ${this.url}: prefetch failed (${(e as Error)?.message ?? e}); reading lazily`);
		});
	}

	/**
	 * The background tier (HttpBaseOptions.background): [from, to) once
	 * `boot` (the prefetch) has settled and a read() has asked for a chunk
	 * of it, in pieces of maxChunks chunks (cacheTurns: ending at block
	 * ends), one after the other, from `from`. A failed piece ends it (what
	 * is left is read lazily).
	 */
	async #background(from: number, to: number, validator: string, boot: Promise<void>): Promise<void> {
		this.stats.background = to;
		this.stats.backgroundState = "waiting";
		if ((globalThis as { navigator?: { connection?: { saveData?: boolean } } }).navigator?.connection?.saveData) {
			this.stats.backgroundState = "skipped";
			return;
		}
		const cs = this.chunkSize;
		await new Promise<void>((go) => { this.#warm = { c0: Math.floor(from / cs), c1: Math.ceil(to / cs), go }; });
		await boot;
		this.stats.backgroundState = "running";
		const piece = this.maxChunks * this.chunkSize;
		try {
			for (let a = from; a < to;) {
				const e = Math.min(to, a + piece, this.#blockEnd(Math.floor(a / cs)) * cs);
				await this.#stream(this.#blockUrl(Math.floor(a / cs)), a, e, validator, "background", (k) => { this.stats.backgroundBytes += k; });
				a = e;
			}
			this.stats.backgroundState = "done";
		} catch (e) {
			this.stats.backgroundState = "failed";
			this.log(`[host] ${this.url}: background fetch failed (${(e as Error)?.message ?? e}); reading lazily`);
		}
	}

	/**
	 * Fetch [start, end) in one request to `url`, streamed: each chunk is
	 * kept as soon as its bytes are in, and reads of a chunk not in yet wait
	 * for it. With cacheTurns it first waits for its turn on the cache
	 * (#waitTurn), and reads meanwhile fetch their own chunks. The request then
	 * starts at the first chunk not here and ends after the last one
	 * (nothing missing: no request); chunks in between that are here or on
	 * their way are left as they are. [0, size): a plain GET (no Range header). Every response is
	 * checked like a lazy range (size, and the validator whether strict or
	 * not: a cached copy of another image must not mix in). A failure
	 * rejects and settles the chunks that did not arrive without data, so
	 * their reads fall back to lazy ranges.
	 */
	async #stream(url: string, start: number, end: number, validator: string, what: string, count: (n: number) => void): Promise<void> {
		const cs = this.chunkSize, whole = start === 0 && end >= this.size;
		// Free: taken at once, so that the prefetch's chunks are pending when open() returns.
		const release = this.#tryTurn(url) ?? await this.#waitTurn(url);
		const settle = new Map<number, () => void>();
		const done = (c: number) => {
			const s = settle.get(c);
			if (!s) return;
			settle.delete(c);
			this.pending.delete(c);
			s();
		};
		let reader: ReadableStreamDefaultReader<Uint8Array> | undefined;
		try {
			let c0 = Math.floor(start / cs), c1 = Math.ceil(Math.min(end, this.size) / cs);
			if (!whole) {
				while (c0 < c1 && (this.chunks.has(c0) || this.pending.has(c0))) c0++;
				while (c1 > c0 && (this.chunks.has(c1 - 1) || this.pending.has(c1 - 1))) c1--;
			}
			if (c0 >= c1) return;
			for (let c = c0; c < c1; c++) {
				if (this.chunks.has(c) || this.pending.has(c)) continue;
				const p = new Promise<void>((resolve) => settle.set(c, resolve));
				this.pending.set(c, p);
			}
			const from = whole ? 0 : c0 * cs, to = whole ? this.size : Math.min(this.size, c1 * cs);
			this.stats.requests++;
			const r = await this.#get(url, whole ? undefined : { range: `bytes=${from}-${to - 1}` }, (r) => {
				if (whole) {
					if (r.status !== 200) throw new Error(`HTTP ${r.status}`);
					const len = r.headers.get("content-encoding") ? null : r.headers.get("content-length");
					this.#check(r, len === null ? undefined : Number(len), "GET", validator);
				} else {
					this.#check(r, rangeSize(r, from, to, this.url), `${what} ${from}-${to - 1}`, validator);
				}
			}, true);
			if (!r.body) throw new Error("no response body");
			reader = r.body.getReader();
			let pos = from, cur = new Uint8Array(cs), fill = 0;
			for (;;) {
				const { done: eof, value } = await reader.read();
				if (eof) break;
				let o = 0;
				while (o < value.length) {
					if (pos + o >= to) throw new Error("longer than expected");
					const k = Math.min(cs - fill, value.length - o, to - pos - o);
					cur.set(value.subarray(o, o + k), fill);
					fill += k;
					o += k;
					const at = pos + o;
					if (fill === cs || at === to) {
						const c = Math.floor((at - 1) / cs);
						if (!this.chunks.has(c)) this.#put(c, fill === cs ? cur : cur.subarray(0, fill));
						if (at < to || !this.#cacheTurns) done(c);   // with a turn, the last one once it has ended (finally)
						cur = new Uint8Array(cs);
						fill = 0;
					}
				}
				pos += value.length;
				this.stats.bytes += value.length;
				count(value.length);
			}
			if (pos !== to) throw new Error(`ended at ${pos} of ${to}`);
		} catch (e) {
			void reader?.cancel().catch(() => {});
			throw e;
		} finally {
			release();
			for (const c of [...settle.keys()]) done(c);
		}
	}
}

/** A read-only HTTP image split into fixed-size files, with a possibly shorter last file. */
export class HttpPartsBase implements DiskBase {
	readonly size: number;
	readonly identity: string;
	readonly parts: readonly HttpBase[];
	readonly partSize: number;

	private constructor(parts: HttpBase[], partSize: number) {
		this.parts = parts;
		this.partSize = partSize;
		this.size = (parts.length - 1) * partSize + parts.at(-1)!.size;
		this.identity = JSON.stringify(["http-parts", partSize, parts.map((p) => p.identity)]);
	}

	/** Probe each part once, retaining its first chunk and checking its own validator on later reads. */
	static async open(urls: readonly string[], partSize: number, opts: HttpBaseOptions = {}): Promise<HttpPartsBase> {
		if (!urls.length || urls.some((u) => typeof u !== "string" || !u.length))
			throw new Error("HTTP disk parts must be a non-empty list of URLs");
		if (!Number.isSafeInteger(partSize) || partSize <= 0 || !Number.isSafeInteger(urls.length * partSize))
			throw new Error("HTTP disk partSize must be a positive safe integer, with a safe total size");
		// A distro header describes the whole image, not any one part. Do not
		// interpret its prefetch/background hints against a part's local size.
		const opened = await Promise.allSettled(urls.map((url) => HttpBase.open(url, { ...opts, strict: true, prefetch: false, background: false })));
		const parts = opened.map((r) => { if (r.status === "rejected") throw r.reason; return r.value; });
		for (let i = 0; i < parts.length; i++) {
			const size = parts[i]!.size;
			if (size <= 0 || size > partSize || (i < parts.length - 1 && size !== partSize))
				throw new Error(`HTTP disk part ${i} has ${size} bytes; expected ${i === parts.length - 1 ? `1..${partSize}` : partSize}`);
		}
		return new HttpPartsBase(parts, partSize);
	}

	get stats(): HttpBaseStats {
		const sum = (key: "requests" | "bytes" | "lazyRequests" | "aheadRequests" | "aheadBytes") => this.parts.reduce((n, p) => n + p.stats[key], 0);
		return { requests: sum("requests"), bytes: sum("bytes"), lazyRequests: sum("lazyRequests"),
			prefetch: 0, prefetchBytes: 0, prefetchState: "none", background: 0, backgroundBytes: 0, backgroundState: "none",
			aheadRequests: sum("aheadRequests"), aheadBytes: sum("aheadBytes") };
	}

	async read(off: number, len: number): Promise<Uint8Array> {
		if (!Number.isSafeInteger(off) || !Number.isSafeInteger(len) || off < 0 || len < 0 || off > this.size - len)
			throw new Error("HTTP disk parts: read outside the image");
		const out = new Uint8Array(len);
		for (let done = 0; done < len;) {
			const at = off + done, index = Math.floor(at / this.partSize), local = at % this.partSize;
			const n = Math.min(len - done, this.parts[index]!.size - local);
			out.set(await this.parts[index]!.read(local, n), done);
			done += n;
		}
		return out;
	}
}

// ---------------------------------------------------------------------------
// A read-only disk straight from a base (no overlay): a distro image.

/**
 * A read-only BlockDevice that reads a DiskBase (e.g. an HttpBase) with no
 * overlay: the guest's writes fail with EROFS. In a snapshot it is the
 * base's identity.
 */
export class BaseDisk implements BlockDevice {
	base: DiskBase;
	size: number;
	readonly readOnly = true;
	readonly flags = F_RO;

	constructor(base: DiskBase) {
		this.base = base;
		this.size = Math.floor(base.size / 512) * 512;
	}

	/** The base's fetch counters (an HttpBase's, see HttpBaseStats), if it keeps any. */
	get stats(): HttpBaseStats | undefined {
		return (this.base as { stats?: HttpBaseStats }).stats;
	}

	read(off: number, views: Uint8Array[]): MaybePromise<void> {
		return readBase(this.base, off, views.reduce((n, v) => n + v.length, 0), views);
	}

	write(): never {
		throw new Error("read-only disk");
	}

	snapshotState(): DiskSnapshotState {
		if (!this.base.identity) throw new Error("its base image has no identity to check on restore");
		return { name: this.base.identity, identity: `base ${this.base.identity}`, gen: 0 };
	}

	snapshotSeal(): { state: DiskSnapshotState; done: Promise<void> } {
		return { state: this.snapshotState(), done: Promise.resolve() };
	}
}
