// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// Copyright (C) 2026 mizchi

import { getSimd } from "./simd.ts";

function simdSum16(bytes: Uint8Array, off: number, length: number): number | undefined {
	if (length < 128 || length > 65535 || off < 0 || off + length > bytes.length) return;
	const host = getSimd();
	if (!host) return;
	host.scratch.set(off === 0 && length === bytes.length ? bytes : bytes.subarray(off, off + length));
	return host.sum16(length) >>> 0;
}

/** Add the big-endian words of an Internet checksum. Pad an odd last byte with zero. */
export function sum16(bytes: Uint8Array, off: number, len: number, sum = 0): number {
	const vectorSum = simdSum16(bytes, off, len);
	if (vectorSum !== undefined) return sum + vectorSum;
	const end = off + len;
	let i = off;
	let hi = 0;
	let lo = 0;
	const end8 = end - 7;
	for (; i < end8; i += 8) {
		hi += bytes[i]! + bytes[i + 2]! + bytes[i + 4]! + bytes[i + 6]!;
		lo += bytes[i + 1]! + bytes[i + 3]! + bytes[i + 5]! + bytes[i + 7]!;
	}
	for (; i + 1 < end; i += 2) {
		hi += bytes[i]!;
		lo += bytes[i + 1]!;
	}
	if (i < end) hi += bytes[i]!;
	return sum + hi * 256 + lo;
}

export function fold(sum: number): number {
	if (sum > 0xffffffff) {
		while (sum > 0xffff) sum = (sum & 0xffff) + Math.floor(sum / 65536);
		return ~sum & 0xffff;
	}
	sum = (sum & 0xffff) + (sum >>> 16);
	sum = (sum & 0xffff) + (sum >>> 16);
	return ~sum & 0xffff;
}
