// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// Copyright (C) 2026 mizchi

import { getSimd } from "./simd.ts";

function simdSum16(bytes: Uint8Array, off: number, length: number): number | undefined {
	if (length < 512 || length > 65535 || off < 0 || off + length > bytes.length) return;
	const host = getSimd();
	if (!host) return;
	host.scratch.set(bytes.subarray(off, off + length));
	return host.sum16(length) >>> 0;
}

/** Add the big-endian words of an Internet checksum. Pad an odd last byte with zero. */
export function sum16(bytes: Uint8Array, off: number, len: number, sum = 0): number {
	const vectorSum = simdSum16(bytes, off, len);
	if (vectorSum !== undefined) return sum + vectorSum;
	const end = off + len;
	let i = off;
	for (; i + 1 < end; i += 2) sum += (bytes[i]! << 8) | bytes[i + 1]!;
	if (i < end) sum += bytes[i]! << 8;
	return sum;
}

export function fold(sum: number): number {
	while (sum > 0xffff) sum = (sum & 0xffff) + Math.floor(sum / 65536);
	return ~sum & 0xffff;
}
