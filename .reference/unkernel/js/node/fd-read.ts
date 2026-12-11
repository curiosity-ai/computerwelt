// SPDX-License-Identifier: MIT
// Copyright (C) 2026 hELLO,tHIS'S jOSHUA <40054262+joshuawm@users.noreply.github.com>
// Synchronous reads of a file descriptor into kernel memory views: FileDisk
// on CPU 0's thread, and the other CPUs' hosts (cpu-entry.ts) for a disk
// whose directRead() names its descriptor (worker threads share them).

import fs from "node:fs";

/** Fill `views` from byte offset `off` of `fd` (pread); past the end reads as zeros. */
export function readFd(fd: number, off: number, views: Uint8Array[]): void {
	for (const v of views) {
		let done = 0;
		while (done < v.length) {
			const n = fs.readSync(fd, v, done, v.length - done, off + done);
			if (n <= 0) { v.fill(0, done); break; }
			done += n;
		}
		off += v.length;
	}
}
