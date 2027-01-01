// SPDX-License-Identifier: MIT
// Copyright (C) 2026 hELLO,tHIS'S jOSHUA <40054262+joshuawm@users.noreply.github.com>
// Synchronous reads of a file descriptor into kernel memory views: FileDisk
// on CPU 0's thread, and the other CPUs' hosts (cpu-entry.ts) for a disk
// whose directRead() names its descriptor (worker threads share them).

import fs from "node:fs";

/** Fill `views` from byte offset `off` of `fd` (pread); past the end reads as zeros. */
export function readFd(fd: number, off: number, views: Uint8Array[]): void {
	// kwblk's views cover consecutive disk bytes, even if guest RAM is fragmented.
	let covered = views.length > 1 ? fs.readvSync(fd, views, off) : 0;
	let eof = views.length > 1 && covered === 0;
	for (const v of views) {
		let done = Math.min(covered, v.length);
		covered -= done;
		while (!eof && done < v.length) {
			const n = fs.readSync(fd, v, done, v.length - done, off + done);
			if (n <= 0) { eof = true; break; }
			done += n;
		}
		if (done < v.length) v.fill(0, done);
		off += v.length;
	}
}
