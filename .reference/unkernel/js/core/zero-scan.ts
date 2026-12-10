// SPDX-License-Identifier: MIT
// Copyright (C) 2026 mizchi

import { getSimd, SIMD_SCRATCH_BYTES } from "./simd.ts";

/** Whether the bytes in the given span are all zero. */
export function isZeroBytes(bytes: Uint8Array, offset: number, length: number): boolean {
	const end = offset + length;
	// The word view below would otherwise read past the view, into its buffer.
	if (!(Number.isInteger(offset) && Number.isInteger(length) && offset >= 0 && length >= 0 && end <= bytes.length))
		throw new RangeError(`isZeroBytes: span ${offset}+${length} outside ${bytes.length} bytes`);
	const start = bytes.byteOffset + offset;
	if ((start & 3) !== 0 || (length & 3) !== 0) {
		for (let i = offset; i < end; i++) if (bytes[i]) return false;
		return true;
	}
	const words = new Uint32Array(bytes.buffer, start, length / 4);
	let i = 0;
	if (length >= 4096 && length <= SIMD_SCRATCH_BYTES && (length & 63) === 0) {
		// Dense data usually needs just the prefix, without a Wasm call or copy.
		if (words[0]! | words[1]! | words[2]! | words[3]! | words[4]! | words[5]! | words[6]! | words[7]!) return false;
		const scan = getSimd();
		if (scan) {
			scan.scratch.set(offset === 0 && end === bytes.length ? bytes : bytes.subarray(offset, end));
			return scan.isZero(length) === 1;
		}
		i = 8;
	}
	for (; i + 8 <= words.length; i += 8) {
		if (words[i]! | words[i + 1]! | words[i + 2]! | words[i + 3]! | words[i + 4]! | words[i + 5]! | words[i + 6]! | words[i + 7]!) return false;
	}
	for (; i < words.length; i++) if (words[i]) return false;
	return true;
}
