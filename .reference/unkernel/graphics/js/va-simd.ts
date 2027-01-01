// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// Lazy Wasm SIMD128 acceleration for va.ts (built from
// va-simd.zig). Instantiated on first call; returns false when Wasm SIMD
// is unavailable so callers fall back to pure JS. Universal.

const MEM_PAGES = 2;
const MEM_BYTES = MEM_PAGES * 65536;

/** @internal Base64-encoded va-simd.wasm (built from va-simd.zig with Zig 0.16.0). */
export const VA_SIMD_WASM_B64 =
	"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" +
	"CwsL";

interface VaSimdExports {
	interleave_uv(uOff: number, vOff: number, outOff: number, count: number): void;
	rgba_to_nv12_va(inOff: number, yOff: number, uvOff: number, width: number, rows: number, bt709: number): void;
	nv12_to_bgrx(yOff: number, uvOff: number, outOff: number, count: number, rows: number, cy: number, yBias: number, cbu: number, cgu: number, cgv: number, crv: number): void;
}

interface SimdState {
	fn: VaSimdExports;
	mem: Uint8Array;
}

let cached: SimdState | null | undefined;

function decodeBase64(b64: string): Uint8Array {
	const bin = atob(b64);
	const out = new Uint8Array(bin.length);
	for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
	return out;
}

function getSimd(): SimdState | null {
	if (cached !== undefined) return cached;
	try {
		const memory = new WebAssembly.Memory({ initial: MEM_PAGES, maximum: MEM_PAGES });
		const mod = new WebAssembly.Module(decodeBase64(VA_SIMD_WASM_B64) as Uint8Array<ArrayBuffer>);
		const inst = new WebAssembly.Instance(mod, { env: { memory } });
		cached = { fn: inst.exports as unknown as VaSimdExports, mem: new Uint8Array(memory.buffer) };
	} catch {
		cached = null;
	}
	return cached;
}

/** @internal True if the Wasm SIMD128 pixel module loaded on this engine. */
export function vaSimdAvailable(): boolean {
	return getSimd() !== null;
}

/** @internal Interleave planar U and V planes into NV12 UV plane; returns false if fallback is needed. */
export function interleaveUvSimd(
	srcU: Uint8Array, uOff0: number, uStride: number,
	srcV: Uint8Array, vOff0: number, vStride: number,
	dst: Uint8Array, dstOff0: number, dstStride: number,
	cw: number, ch: number,
): boolean {
	if (cw < 16 || ch < 1) return false;
	const simd = getSimd();
	if (!simd) return false;
	const { fn, mem } = simd;
	const chunkCap = 32768; // U [0..32K), V [32K..64K), UV [64K..128K)
	if (uStride === cw && vStride === cw && dstStride === cw * 2) {
		const total = cw * ch;
		for (let at = 0; at < total;) {
			const n = Math.min(chunkCap, total - at);
			mem.set(srcU.subarray(uOff0 + at, uOff0 + at + n), 0);
			mem.set(srcV.subarray(vOff0 + at, vOff0 + at + n), chunkCap);
			fn.interleave_uv(0, chunkCap, chunkCap * 2, n);
			dst.set(mem.subarray(chunkCap * 2, chunkCap * 2 + n * 2), dstOff0 + at * 2);
			at += n;
		}
		return true;
	}
	if (cw > chunkCap) return false;
	const maxRows = Math.floor(chunkCap / cw);
	for (let y = 0; y < ch;) {
		const rows = Math.min(maxRows, ch - y);
		for (let r = 0; r < rows; r++) {
			const u = uOff0 + (y + r) * uStride;
			const v = vOff0 + (y + r) * vStride;
			mem.set(srcU.subarray(u, u + cw), r * cw);
			mem.set(srcV.subarray(v, v + cw), chunkCap + r * cw);
		}
		fn.interleave_uv(0, chunkCap, chunkCap * 2, rows * cw);
		for (let r = 0; r < rows; r++) {
			const o = chunkCap * 2 + r * cw * 2;
			dst.set(mem.subarray(o, o + cw * 2), dstOff0 + (y + r) * dstStride);
		}
		y += rows;
	}
	return true;
}

/** @internal Accelerated VA-API RGBA -> NV12 (point-sampled chroma, BT.601 or BT.709); returns false if fallback is needed. */
export function rgbaToNv12VaSimd(
	rgba: Uint8Array, width: number, height: number,
	dst: Uint8Array, pitch: number, uvOff: number, bt709: boolean,
): boolean {
	if (width < 16 || height < 1 || rgba.length < width * height * 4) return false;
	const uvRowBytes = ((width + 1) >> 1) * 2;
	const ch = (height + 1) >> 1;
	if (pitch < width || pitch < uvRowBytes) return false;
	if ((height - 1) * pitch + width > dst.length || uvOff + (ch - 1) * pitch + uvRowBytes > dst.length) return false;
	const simd = getSimd();
	if (!simd) return false;
	// Scratch layout per 2 rows: RGBA (8*w) + Y (2*w) + UV (uvRowBytes)
	const pairBytes = width * 10 + uvRowBytes;
	if (pairBytes > MEM_BYTES) return false;
	const { fn, mem } = simd;
	const maxPairs = Math.floor(MEM_BYTES / pairBytes);
	const flag = bt709 ? 1 : 0;
	for (let y = 0; y < height;) {
		const rows = Math.min(maxPairs * 2, height - y);
		const uvRows = (rows + 1) >> 1;
		const inBytes = rows * width * 4;
		const yOff = inBytes;
		const cOff = yOff + rows * width;
		mem.set(rgba.subarray(y * width * 4, y * width * 4 + inBytes), 0);
		fn.rgba_to_nv12_va(0, yOff, cOff, width, rows, flag);
		if (pitch === width) {
			dst.set(mem.subarray(yOff, yOff + rows * width), y * pitch);
		} else {
			for (let r = 0; r < rows; r++) dst.set(mem.subarray(yOff + r * width, yOff + (r + 1) * width), (y + r) * pitch);
		}
		const cy0 = y >> 1;
		if (pitch === uvRowBytes) {
			dst.set(mem.subarray(cOff, cOff + uvRows * uvRowBytes), uvOff + cy0 * pitch);
		} else {
			for (let r = 0; r < uvRows; r++) dst.set(mem.subarray(cOff + r * uvRowBytes, cOff + (r + 1) * uvRowBytes), uvOff + (cy0 + r) * pitch);
		}
		y += rows;
	}
	return true;
}

/** @internal Accelerated VA-API NV12 -> BGRX (Q20 fixed point, all BT.601/BT.709 limited/full modes); returns false if fallback is needed. */
export function nv12ToBgrxSimd(
	nv12: Uint8Array, w: number, h: number, pitch: number, uvOff: number,
	dst: Uint8Array, dw: number, dh: number,
	bt601: boolean, inFull: boolean, outFull: boolean,
): boolean {
	const cw = Math.min(w, dw), chRows = Math.min(h, dh);
	if (cw < 16 || chRows < 1) return false;
	const uvRowBytes = ((cw + 1) & ~1);
	const ch = (chRows + 1) >> 1;
	if (pitch < cw || pitch < uvRowBytes || uvOff < 0) return false;
	if ((chRows - 1) * pitch + cw > nv12.length || uvOff + (ch - 1) * pitch + uvRowBytes > nv12.length) return false;
	if (dh * dw * 4 > dst.length) return false;
	const simd = getSimd();
	if (!simd) return false;
	// Scratch layout per 2 rows: Y0 (cw) + Y1 (cw) + UV (uvRowBytes) + BGRX0 (4*cw) + BGRX1 (4*cw)
	const pairBytes = cw * 10 + uvRowBytes;
	if (pairBytes > MEM_BYTES) return false;
	const { fn, mem } = simd;

	const [kr, kb] = bt601 ? [0.299, 0.114] : [0.2126, 0.0722], kg = 1 - kr - kb;
	const ys = inFull ? 1 : 255 / 219, yo = inFull ? 0 : 16, cs = inFull ? 1 : 255 / 224;
	const os = outFull ? 1 : 219 / 255;
	const scale = 1048576; // Q20
	const cy = Math.round(ys * os * scale);
	const yBias = Math.round(((outFull ? 0 : 16) - yo * ys * os) * scale) + (scale >> 1);
	const cbu = Math.round(cs * os * 2 * (1 - kb) * scale);
	const cgu = Math.round((cs * os * 2 * (1 - kb) * kb / kg) * scale);
	const cgv = Math.round((cs * os * 2 * (1 - kr) * kr / kg) * scale);
	const crv = Math.round(cs * os * 2 * (1 - kr) * scale);

	const blackRaw = ((inFull ? 0 : 16) * cy + yBias) >> 20;
	const black = blackRaw < 0 ? 0 : blackRaw > 255 ? 255 : blackRaw;
	const maxPairs = Math.floor(MEM_BYTES / pairBytes);
	const dstRowBytes = dw * 4, outRowBytes = cw * 4;
	const packedDst = cw === dw;

	for (let y = 0; y < chRows;) {
		const rows = Math.min(maxPairs * 2, chRows - y);
		const pairs = (rows + 1) >> 1;
		const yBase = 0;
		const uvBase = rows * cw;
		const outBase = uvBase + pairs * uvRowBytes;
		if (pitch === cw) {
			mem.set(nv12.subarray(y * pitch, (y + rows) * pitch), yBase);
		} else {
			for (let r = 0; r < rows; r++) {
				const yl = (y + r) * pitch;
				mem.set(nv12.subarray(yl, yl + cw), yBase + r * cw);
			}
		}
		if (pitch === uvRowBytes) {
			mem.set(nv12.subarray(uvOff + (y >> 1) * pitch, uvOff + ((y >> 1) + pairs) * pitch), uvBase);
		} else {
			for (let p = 0; p < pairs; p++) {
				const cl = uvOff + ((y >> 1) + p) * pitch;
				mem.set(nv12.subarray(cl, cl + uvRowBytes), uvBase + p * uvRowBytes);
			}
		}
		fn.nv12_to_bgrx(yBase, uvBase, outBase, cw, rows, cy, yBias, cbu, cgu, cgv, crv);
		if (packedDst) {
			dst.set(mem.subarray(outBase, outBase + rows * outRowBytes), y * dstRowBytes);
		} else {
			for (let r = 0; r < rows; r++) {
				const dOff = (y + r) * dstRowBytes;
				dst.set(mem.subarray(outBase + r * outRowBytes, outBase + (r + 1) * outRowBytes), dOff);
				for (let o = dOff + outRowBytes, end = dOff + dstRowBytes; o < end; o += 4) {
					dst[o] = dst[o + 1] = dst[o + 2] = black;
					dst[o + 3] = 255;
				}
			}
		}
		y += rows;
	}
	if (chRows < dh) {
		const blackPx = (255 << 24) | (black << 16) | (black << 8) | black;
		const start = chRows * dstRowBytes;
		if ((dst.byteOffset + start) % 4 === 0) {
			new Uint32Array(dst.buffer, dst.byteOffset + start, (dh - chRows) * dw).fill(blackPx);
		} else {
			for (let o = start; o < dh * dstRowBytes; o += 4) {
				dst[o] = dst[o + 1] = dst[o + 2] = black;
				dst[o + 3] = 255;
			}
		}
	}
	return true;
}
