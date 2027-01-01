// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// kwblk backends that need Node (see core/block.ts for the protocol).
import { randomBytes } from "node:crypto";
import fs from "node:fs";
import { BaseDisk, CowDisk, F_FLUSH, FlushTracker, HttpBase, type BlockDevice, type DirectReadSpec, type DiskBase, type DiskSnapshotState } from "../core/block.ts";
import { DistroDisk } from "../core/distro.ts";
import { readKwsparse } from "../core/kwsparse.ts";
import { readFd } from "./fd-read.ts";

/** Size rounded down to whole sectors (not `& ~511`: that is 32-bit and breaks at 2 GiB and above). */
const sectors = (n: number) => Math.floor(n / 512) * 512;

/** Fill a view from the file, returning the byte count if EOF comes first. */
export function readAt(fd: number, view: Uint8Array, off: number): number {
	let done = 0;
	while (done < view.length) {
		const n = fs.readSync(fd, view, done, view.length - done, off + done);
		if (!n) break;
		done += n;
	}
	return done;
}

function writeAt(fd: number, view: Uint8Array, off: number): void {
	let done = 0;
	while (done < view.length) {
		const n = fs.writeSync(fd, view, done, view.length - done, off + done);
		if (!n) throw new Error(`disk write made no progress at ${off + done}`);
		done += n;
	}
}

/** Size and modification time (ns) of an open file: changes when anything writes it. */
function fileStamp(fd: number): string {
	const st = fs.fstatSync(fd, { bigint: true });
	return `size=${st.size} mtime=${st.mtimeNs}`;
}

/** How long a FileDisk waits for one holder of the sidecar's lock before it takes it for a dead process. */
const SIDECAR_LOCK_MS = 5000;

/** Which lock file is there now (a new one at the same path differs); undefined without one. */
function lockId(lock: string): string | undefined {
	const st = fs.statSync(lock, { bigint: true, throwIfNoEntry: false });
	return st && `${st.ino} ${st.mtimeNs}`;
}

/**
 * Create a lock file, waiting for its holder; returns what releases it. A
 * lock that stays the same file for SIDECAR_LOCK_MS is stale. It is removed
 * only under a lock of its own (`<lock>.lock`, taken in the same way) and if
 * it is still that file, so a waiter never removes the lock of another
 * waiter that took the stale one over first.
 */
function takeLock(lock: string): () => void {
	let seen: string | undefined;
	for (let t0 = performance.now(); ;) {
		try {
			fs.closeSync(fs.openSync(lock, "wx"));
			const own = lockId(lock);
			return () => {
				if (lockId(lock) === own) fs.rmSync(lock, { force: true });
			};
		} catch (e) {
			if ((e as NodeJS.ErrnoException).code !== "EEXIST") throw e;
		}
		const id = lockId(lock);
		if (id !== seen) {
			seen = id;
			t0 = performance.now();
		} else if (id !== undefined && performance.now() - t0 > SIDECAR_LOCK_MS) {
			const release = takeLock(`${lock}.lock`);
			try {
				if (lockId(lock) === id) fs.rmSync(lock, { force: true });
			} finally {
				release();
			}
			continue;
		}
		Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 1);
	}
}

/**
 * A disk image file, read and written in place (synchronous pread/pwrite).
 *
 * Snapshots: a writable image's write generation lives in a sidecar file,
 * `<image>.kwsnap` ({"uid", "gen"}), created by the first snapshot that
 * includes the image. Once it exists, the first write after opening the
 * image or after a snapshot stores the next generation there (synced)
 * before the data is written, in every process that opens the image. The
 * image's size and mtime (the stamp) catch writes by other programs.
 *
 * Two machines restored from one snapshot at the same time both find the
 * image unwritten. The first to write it stores the next generation; from
 * then on the other's writes and snapshots fail, since the sidecar no
 * longer has the generation it knows. The same goes for an object that is
 * kept open while another FileDisk of the image writes, even if that one is
 * closed by then: it is refused for good, so open a new one.
 *
 * Storing a generation takes a lock file next to the sidecar, so the image's
 * directory must be writable, even when the sidecar exists already.
 */
export class FileDisk implements BlockDevice {
	path: string;
	readOnly: boolean;
	fd: number;
	size: number;
	flags: number;
	/** Writable: flushes reach the file (Kernel.requestSync waits for them). */
	readonly persistent: boolean;
	flushes: FlushTracker = new FlushTracker();
	/** Write generation (snapshotState), and the sidecar's id once a snapshot created it. */
	gen = 0;
	uid?: string;
	#sealed = true;

	constructor(path: string, { readOnly = false }: { readOnly?: boolean } = {}) {
		this.path = path;
		this.readOnly = readOnly;
		this.fd = fs.openSync(path, readOnly ? "r" : "r+");
		this.size = sectors(fs.fstatSync(this.fd).size);
		this.flags = F_FLUSH;
		this.persistent = !readOnly;
		if (!readOnly) {
			const j = this.#readSidecar(); // none: a new uid at the next snapshot
			if (j) {
				this.uid = j.uid;
				this.gen = j.gen;
			}
		}
	}

	/** The sidecar file with the write generation. */
	get sidecar(): string {
		return `${this.path}.kwsnap`;
	}

	/** What the sidecar has; undefined without one (never in a snapshot), or if it is unreadable. */
	#readSidecar(): { uid: string; gen: number } | undefined {
		try {
			const j = JSON.parse(fs.readFileSync(this.sidecar, "utf8")) as { uid?: unknown; gen?: unknown };
			if (typeof j?.uid === "string" && Number.isSafeInteger(j.gen)) return { uid: j.uid, gen: j.gen as number };
		} catch {}
		return undefined;
	}

	/** Store a generation. Throws if another FileDisk of the image (another machine's) stored one that this one does not know. */
	#writeSidecar(gen: number): void {
		// Held for the check and the write, so that of two machines at one generation only one gets the next.
		const release = takeLock(`${this.sidecar}.lock`);
		try {
			const now = this.#readSidecar();
			if (now && (now.uid !== this.uid || now.gen !== this.gen))
				throw new Error(`${this.path}: another machine has written this image or taken a snapshot of it since this one opened it`);
			const fd = fs.openSync(this.sidecar, "w");
			try {
				fs.writeFileSync(fd, JSON.stringify({ uid: this.uid, gen }) + "\n");
				this.gen = gen; // the sidecar has it, even if the sync fails: a retry must know it
				fs.fdatasyncSync(fd);
			} finally {
				fs.closeSync(fd);
			}
		} finally {
			release();
		}
	}

	snapshotState(): DiskSnapshotState {
		const stamp = fileStamp(this.fd);
		if (this.readOnly) return { name: this.path, identity: `file-ro size=${this.size}`, gen: 0, stamp };
		return { name: this.path, identity: `file uid=${this.uid ?? "-"} size=${this.size}`, gen: this.gen, stamp };
	}

	/** Sync the image, store the generation in the sidecar (created now if needed). */
	snapshotSeal(): { state: DiskSnapshotState; done: Promise<void> } {
		if (!this.readOnly) {
			this.flush();
			this.uid ??= randomBytes(16).toString("hex");
			this.#writeSidecar(this.gen);
			this.#sealed = true;
		}
		return { state: this.snapshotState(), done: Promise.resolve() };
	}

	get flushSeq(): number {
		return this.flushes.flushSeq;
	}

	whenFlushed(after: number): Promise<void> {
		return this.flushes.whenFlushed(after);
	}

	/**
	 * A read-only image: other CPUs' hosts read it through the same
	 * descriptor (worker threads share them), bypassing read(). So a subclass
	 * that overrides read() gets no spec unless it overrides this too.
	 */
	directRead(): DirectReadSpec | undefined {
		if (!this.readOnly || this.read !== FileDisk.prototype.read) return undefined;
		return { kind: "fd", fd: this.fd };
	}

	read(off: number, views: Uint8Array[]): void {
		readFd(this.fd, off, views);
	}

	write(off: number, views: Uint8Array[]): void {
		if (this.#sealed) {
			// A new generation, durable before the data it covers.
			if (this.uid !== undefined) this.#writeSidecar(this.gen + 1);
			else this.gen++;
			this.#sealed = false;
		}
		let covered = views.length > 1 ? fs.writevSync(this.fd, views, off) : 0;
		for (const v of views) {
			const done = Math.min(covered, v.length);
			covered -= done;
			if (done < v.length) writeAt(this.fd, done ? v.subarray(done) : v, off + done);
			off += v.length;
		}
	}

	flush(): void {
		const seq = this.flushes.begin();
		fs.fdatasyncSync(this.fd);
		this.flushes.done(seq);
	}

	close(): void {
		fs.closeSync(this.fd);
	}
}

/** Read-only file as the base of a CowDisk (`--snapshot`). */
export class FileBase implements DiskBase {
	fd: number;
	size: number;
	/** The path, size and mtime: a snapshot of an unwritten CowDisk over it checks them. */
	identity: string;
	#stamp: string;

	constructor(path: string) {
		this.fd = fs.openSync(path, "r");
		this.size = sectors(fs.fstatSync(this.fd).size);
		this.#stamp = fileStamp(this.fd);
		this.identity = `${path} ${this.#stamp}`;
	}

	snapshotIdentity(): string {
		if (fileStamp(this.fd) !== this.#stamp) throw new Error(`${this.identity}: the base image changed after it was opened`);
		return this.identity;
	}

	read(off: number, len: number): Uint8Array {
		const buf = new Uint8Array(len);
		readAt(this.fd, buf, off);
		return buf;
	}

	readInto(off: number, views: Uint8Array[]): void {
		readFd(this.fd, off, views);
	}

	close(): void {
		fs.closeSync(this.fd);
	}
}

/** A file-backed overlay owns the read-only file it opened. */
export class FileCowDisk extends CowDisk {
	constructor(path: string, log?: (msg: string) => void) {
		super(new FileBase(path), { log });
	}

	close(): void {
		(this.base as FileBase).close();
	}
}

export interface OpenDiskOptions {
	/** Writes go to an in-memory overlay and are lost at exit. */
	snapshot?: boolean;
	/** The guest's writes fail (EROFS); takes precedence over snapshot. */
	readOnly?: boolean;
}

/**
 * Open a disk: a file path, or an http(s) URL served with Range support
 * (lazily fetched, overlay in memory; read-only: no overlay).
 */
export async function openDisk(spec: string, { snapshot = false, readOnly = false }: OpenDiskOptions = {}): Promise<BlockDevice> {
	if (/^https?:\/\//.test(spec)) return readOnly ? new BaseDisk(await HttpBase.open(spec, { strict: true })) : new CowDisk(await HttpBase.open(spec));
	if (snapshot && !readOnly) return new FileCowDisk(spec);
	return new FileDisk(spec, { readOnly });
}

/**
 * A distro image (a path, or an http(s) URL served with Range support,
 * prefetched as its distro header or `prefetch` says, its ranges checked as
 * `ignoreValidator` says; a file ignores both) as
 * the read-only disk createKernel({ distro }) takes, for a caller that
 * needs the disk before booting (snapshotDiskMismatch(); the distro is the
 * snapshot's first disk). createKernel({ distro: path }) opens it the same way.
 * `sha256` (the image's, hex) is the stamp a snapshot records (distro.ts).
 */
export async function openDistroDisk(src: string, { prefetch, ignoreValidator, log, sha256 }: { prefetch?: number | false; ignoreValidator?: boolean; log?: (msg: string) => void; sha256?: string } = {}): Promise<DistroDisk> {
	const dev = /^https?:\/\//.test(src) ? new BaseDisk(await HttpBase.open(src, { strict: true, prefetch, ignoreValidator, log })) : new FileDisk(src, { readOnly: true });
	try {
		return await DistroDisk.open(dev, { name: src, log, sha256 });
	} catch (e) {
		if (dev instanceof FileDisk) dev.close();
		throw e;
	}
}

/**
 * Create a disk image file from a kwsparse image (gzipped or not), sparse:
 * only the stored blocks are written. Fails if `path` exists, so it never
 * replaces a data disk.
 */
export async function createImageFromKwsparse(path: string, bytes: Uint8Array | ArrayBuffer): Promise<{ size: number; blocks: number }> {
	const img = await readKwsparse(bytes);
	const tmp = `${path}.tmp-${process.pid}`;
	const fd = fs.openSync(tmp, "wx");
	try {
		fs.ftruncateSync(fd, img.size);
		img.indices.forEach((b, i) => writeAt(fd, img.block(i), b * img.blockSize));
		fs.fsyncSync(fd);
		fs.closeSync(fd);
	} catch (e) {
		try { fs.closeSync(fd); } catch {}
		fs.rmSync(tmp, { force: true });
		throw e;
	}
	try {
		fs.linkSync(tmp, path); // fails if path exists
	} finally {
		fs.rmSync(tmp, { force: true });
	}
	return { size: img.size, blocks: img.indices.length };
}
