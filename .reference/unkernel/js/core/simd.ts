// SPDX-License-Identifier: MIT
// Copyright (C) 2026 mizchi
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>

// The SDK's Wasm SIMD helpers: one small module for the zero-block scan
// (zero-scan.ts), XRGB8888/ARGB8888 to RGBA conversion (display.ts) and checksum
// sums (net-checksum.ts). Generated from simd.zig with Zig 0.16.0, from the
// repository root:
// zig build-exe js/core/simd.zig -target wasm32-freestanding -mcpu=mvp+simd128 \
//   -O ReleaseFast -fno-entry -fstrip -rdynamic --stack 0 --global-base=16 \
//   --initial-memory=131072 --max-memory=131072 -femit-bin=/tmp/simd.wasm
// Embed the resulting bytes so the SDK can run directly from source;
// test/simd.test.ts runs this command when Zig 0.16 is on PATH and compares.
/** @internal The module's bytes (exported for that test). */
export const simdWasm = new Uint8Array([
	0, 97, 115, 109, 1, 0, 0, 0, 1, 15, 3, 96, 1, 127, 1, 127, 96, 2, 127, 127,
	0, 96, 0, 1, 127, 3, 5, 4, 0, 1, 0, 2, 4, 5, 1, 112, 1, 1, 1, 5,
	4, 1, 1, 2, 2, 6, 8, 1, 127, 1, 65, 144, 128, 4, 11, 7, 50, 5, 6, 109,
	101, 109, 111, 114, 121, 2, 0, 5, 115, 117, 109, 49, 54, 0, 0, 4, 114, 103, 98, 97,
	0, 1, 6, 105, 115, 90, 101, 114, 111, 0, 2, 13, 115, 99, 114, 97, 116, 99, 104, 79,
	102, 102, 115, 101, 116, 0, 3, 10, 193, 4, 4, 207, 2, 5, 1, 127, 1, 123, 1, 127,
	2, 123, 2, 127, 65, 0, 33, 1, 2, 64, 32, 0, 65, 255, 255, 3, 75, 13, 0, 253,
	12, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 33, 2, 2,
	64, 2, 64, 32, 0, 65, 16, 79, 13, 0, 65, 0, 33, 3, 32, 2, 33, 4, 12, 1,
	11, 65, 0, 33, 1, 32, 2, 33, 4, 3, 64, 32, 4, 32, 1, 65, 144, 128, 128, 128,
	0, 106, 253, 0, 4, 0, 32, 2, 253, 13, 1, 0, 3, 2, 5, 4, 7, 6, 9, 8,
	11, 10, 13, 12, 15, 14, 34, 5, 253, 170, 1, 253, 174, 1, 33, 4, 32, 2, 32, 5,
	253, 169, 1, 253, 174, 1, 33, 2, 32, 1, 65, 32, 106, 33, 6, 32, 1, 65, 16, 106,
	34, 3, 33, 1, 32, 6, 32, 0, 77, 13, 0, 11, 11, 32, 2, 32, 4, 253, 174, 1,
	34, 2, 32, 2, 32, 2, 253, 13, 8, 9, 10, 11, 12, 13, 14, 15, 0, 1, 2, 3,
	0, 1, 2, 3, 253, 174, 1, 34, 2, 32, 2, 32, 2, 253, 13, 4, 5, 6, 7, 0,
	1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3, 253, 174, 1, 253, 27, 0, 33, 1, 2,
	64, 2, 64, 32, 3, 65, 1, 114, 32, 0, 73, 13, 0, 32, 3, 33, 7, 12, 1, 11,
	3, 64, 32, 3, 65, 144, 128, 128, 128, 0, 106, 45, 0, 0, 65, 8, 116, 32, 3, 65,
	145, 128, 128, 128, 0, 106, 45, 0, 0, 114, 32, 1, 106, 33, 1, 32, 3, 65, 3, 106,
	33, 6, 32, 3, 65, 2, 106, 34, 7, 33, 3, 32, 6, 32, 0, 73, 13, 0, 11, 11,
	32, 7, 32, 0, 79, 13, 0, 32, 7, 45, 0, 144, 128, 128, 128, 0, 65, 8, 116, 32,
	1, 106, 33, 1, 11, 32, 1, 11, 98, 2, 1, 123, 1, 127, 2, 64, 32, 0, 65, 127,
	106, 65, 255, 255, 3, 75, 13, 0, 32, 0, 65, 15, 113, 13, 0, 32, 1, 253, 17, 33,
	2, 65, 0, 33, 1, 3, 64, 32, 1, 65, 144, 128, 128, 128, 0, 106, 34, 3, 32, 3,
	253, 0, 4, 0, 32, 2, 253, 13, 2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11,
	14, 13, 12, 15, 32, 2, 253, 80, 253, 11, 4, 0, 32, 1, 65, 16, 106, 34, 1, 32,
	0, 73, 13, 0, 11, 11, 11, 129, 1, 1, 2, 127, 65, 0, 33, 1, 2, 64, 32, 0,
	65, 128, 128, 4, 75, 13, 0, 32, 0, 65, 63, 113, 13, 0, 65, 1, 33, 1, 32, 0,
	69, 13, 0, 65, 0, 33, 2, 2, 64, 3, 64, 32, 2, 65, 160, 128, 128, 128, 0, 106,
	253, 0, 4, 0, 32, 2, 65, 144, 128, 128, 128, 0, 106, 253, 0, 4, 0, 253, 80, 32,
	2, 65, 176, 128, 128, 128, 0, 106, 253, 0, 4, 0, 253, 80, 32, 2, 65, 192, 128, 128,
	128, 0, 106, 253, 0, 4, 0, 253, 80, 253, 83, 13, 1, 32, 2, 65, 192, 0, 106, 34,
	2, 32, 0, 79, 13, 2, 12, 0, 11, 11, 65, 0, 33, 1, 11, 32, 1, 11, 8, 0,
	65, 144, 128, 128, 128, 0, 11,
]);

/** The bytes callers can stage in `scratch` for one call. */
export const SIMD_SCRATCH_BYTES = 65536;

export interface Simd {
	/** Input for the next call, and `rgba()`'s output. */
	scratch: Uint8Array;
	/** 1 when the first `length` bytes are zero; `length` is whole 64-byte groups. */
	isZero(length: number): number;
	/** Convert whole 16-byte vectors to RGBA, preserving alpha with a zero mask. */
	rgba(length: number, opaque: number): void;
	/** The unfolded Internet checksum sum of up to 65535 bytes. */
	sum16(length: number): number;
}

let simd: Simd | null | undefined;

/**
 * The SIMD module, instantiated once per thread on first use, or null where
 * it does not compile (no Wasm SIMD, or a CSP without wasm-unsafe-eval):
 * callers then keep their JavaScript loops. Calls are synchronous, so one
 * scratch area serves every caller on the thread.
 */
export function getSimd(): Simd | null {
	if (simd !== undefined) return simd;
	try {
		const { memory, scratchOffset, isZero, rgba, sum16 } = new WebAssembly.Instance(new WebAssembly.Module(simdWasm)).exports as {
			memory: WebAssembly.Memory;
			scratchOffset(): number;
			isZero(length: number): number;
			rgba(length: number, opaque: number): void;
			sum16(length: number): number;
		};
		simd = { scratch: new Uint8Array(memory.buffer, scratchOffset(), SIMD_SCRATCH_BYTES), isZero, rgba, sum16 };
	} catch {
		simd = null;
	}
	return simd;
}

/** Whether the SIMD module loaded in this thread. */
export function hasSimd(): boolean {
	return getSimd() !== null;
}
