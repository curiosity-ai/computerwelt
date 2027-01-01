// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// kwvk: the VkFormat -> WebGPU table (texture and vertex formats) and the
// capability bits the hello reply carries (graphics/kwvk/PROTOCOL.md, Hello). The
// ICD has no format table of its own: what is listed here is what the
// guest sees.

export const CAP_SAMPLED = 1;
export const CAP_FILTER = 2;
export const CAP_COLOR = 4;
export const CAP_BLEND = 8;
export const CAP_DEPTH = 16;
export const CAP_STORAGE = 32;
export const CAP_VERTEX = 64;
/** a linear-tiling image of the format (graphics/kwvk/PROTOCOL.md, Amendments, "Linear-tiling images") */
export const CAP_LINEAR = 128;
/** images of one sample only (graphics/kwvk/PROTOCOL.md, Amendments, "One sample only") */
export const CAP_ONE_SAMPLE = 256;

export interface VkFormatInfo {
	vk: number;
	/** GPUTextureFormat, if the format can be an image */
	tex?: string;
	/** GPUVertexFormat, if the format can be a vertex attribute */
	vtx?: string;
	/** bytes per texel block */
	bpb: number;
	/** block width and height (1 for uncompressed) */
	bw: number;
	bh: number;
	/** "float" | "uint" | "sint" | "depth" | "stencil" | "depth-stencil" */
	kind: string;
	/** texture caps before feature checks (CAP_*) */
	caps: number;
	/** GPUFeatureName the texture format needs */
	feature?: string;
	/**
	 * Set for a format whose texels are kept in a wider one (tex), as
	 * WebGPU has none of its own that filters: every copy between a buffer
	 * and such an image converts them (vk-exec.ts widenCopy). "srgb8": 1 or
	 * 2 channels of a byte kept as RGBA8, the missing ones 0, 0, 1;
	 * "unorm16": 1, 2 or 4 channels of 16 bits kept as 32-bit floats;
	 * "pack:R,G,B[,A]", each channel as first bit.bits: 16 bits kept as RGBA8
	 */
	widen?: "srgb8" | "unorm16" | `pack:${string}`;
	/**
	 * What a widened format's images made as an attachment or a storage
	 * image are instead (attachInfo): WebGPU's own format, which clamps and
	 * rounds what is written but samples without filtering and has no
	 * multisample resolve
	 */
	attach?: VkFormatInfo;
}

/** Bytes of a texel (or block) of the format's GPU texture, as copies lay it out: bpb, but for a widened format. */
export function gpuBytes(info: VkFormatInfo): number {
	return info.widen === "srgb8" || info.widen?.startsWith("pack:") ? 4 : info.widen === "unorm16" ? info.bpb * 2 : info.bpb;
}

/** The entry an image of this format and VkImageUsageFlags is made with. */
export function attachInfo(info: VkFormatInfo, usage: number): VkFormatInfo {
	return info.attach && usage & 0x18 ? info.attach : info;
}

const table = new Map<number, VkFormatInfo>();
const byTex = new Map<string, VkFormatInfo>();

// sampled+filter, +colour+blend, +storage shorthands
const SF = CAP_SAMPLED | CAP_FILTER;
const SFRB = SF | CAP_COLOR | CAP_BLEND;
const SR = CAP_SAMPLED | CAP_COLOR;

function def(vk: number, tex: string | undefined, vtx: string | undefined, bpb: number, caps: number, kind = "float", feature?: string, bw = 1, bh = 1): void {
	const info: VkFormatInfo = { vk, bpb, bw, bh, kind, caps };
	if (tex) info.tex = tex;
	if (vtx) info.vtx = vtx;
	if (feature) info.feature = feature;
	table.set(vk, info);
	if (tex && !byTex.has(tex)) byTex.set(tex, info);
}

// 8-bit
def(9, "r8unorm", "unorm8", 1, SFRB);
def(10, "r8snorm", "snorm8", 1, SF);
def(13, "r8uint", "uint8", 1, SR, "uint");
def(14, "r8sint", "sint8", 1, SR, "sint");
def(16, "rg8unorm", "unorm8x2", 2, SFRB);
def(17, "rg8snorm", "snorm8x2", 2, SF);
def(20, "rg8uint", "uint8x2", 2, SR, "uint");
def(21, "rg8sint", "sint8x2", 2, SR, "sint");
// WebGPU has no r8unorm-srgb or rg8unorm-srgb (UE 5.0's greyscale sRGB
// textures): RGBA8's hardware decodes exactly the same, before filtering,
// which neither a decode in the shader nor r8unorm gives. Sampled only.
def(15, "rgba8unorm-srgb", undefined, 1, SF);
def(22, "rgba8unorm-srgb", undefined, 2, SF);
table.get(15)!.widen = table.get(22)!.widen = "srgb8";
def(37, "rgba8unorm", "unorm8x4", 4, SFRB | CAP_STORAGE);
def(38, "rgba8snorm", "snorm8x4", 4, SF | CAP_STORAGE);
def(41, "rgba8uint", "uint8x4", 4, SR | CAP_STORAGE, "uint");
def(42, "rgba8sint", "sint8x4", 4, SR | CAP_STORAGE, "sint");
def(43, "rgba8unorm-srgb", undefined, 4, SFRB);
byTex.set("rgba8unorm-srgb", table.get(43)!); // not the widened formats above
def(44, "bgra8unorm", "unorm8x4-bgra", 4, SFRB);
def(50, "bgra8unorm-srgb", undefined, 4, SFRB);
// A8B8G8R8_*_PACK32 is R8G8B8A8 in memory on little endian
def(51, "rgba8unorm", "unorm8x4", 4, SFRB | CAP_STORAGE);
def(52, "rgba8snorm", "snorm8x4", 4, SF | CAP_STORAGE);
def(55, "rgba8uint", "uint8x4", 4, SR | CAP_STORAGE, "uint");
def(56, "rgba8sint", "sint8x4", 4, SR | CAP_STORAGE, "sint");
def(57, "rgba8unorm-srgb", undefined, 4, SFRB);
// 16-bit packed, which WebGPU has none of (Direct3D 9's R5G6B5, A1R5G5B5 and
// A4R4G4B4): RGBA8, whose channels are the packed ones' to 1/510. What is
// drawn there keeps 8 bits until it is copied out, and B5G6R5's missing
// alpha reads 1 (vk-host.ts, vkCreateImageView).
for (const [vk, pack] of [
	[2, "12.4,8.4,4.4,0.4"], [3, "4.4,8.4,12.4,0.4"], // R4G4B4A4, B4G4R4A4
	[4, "11.5,5.6,0.5"], [5, "0.5,5.6,11.5"], // R5G6B5, B5G6R5
	[6, "11.5,6.5,1.5,0.1"], [7, "1.5,6.5,11.5,0.1"], [8, "10.5,5.5,0.5,15.1"], // R5G5B5A1, B5G5R5A1, A1R5G5B5
] as const) {
	def(vk, "rgba8unorm", undefined, 2, SFRB);
	table.get(vk)!.widen = `pack:${pack}`;
}
byTex.set("rgba8unorm", table.get(37)!); // not the widened formats above
// 10-bit packed
def(64, "rgb10a2unorm", "unorm10-10-10-2", 4, SFRB);
def(68, "rgb10a2uint", undefined, 4, SR, "uint");
// 16-bit
// 16-bit UNORM: WebGPU's r16unorm family (texture-formats-tier1) does not
// filter, and an app may fill a fallback with the wrong texels (UE 5.0
// uploads its UNORM pre-integrated BRDF table into the R16G16_SFLOAT it
// falls back to). A sampled image is kept as 32-bit floats, which round back
// to each of the 65536 values; one that is written as an attachment or a
// storage image is WebGPU's own (attach). Offered where both exist.
def(70, "r32float", "unorm16", 2, SF, "float", "float32-filterable");
def(71, undefined, "snorm16", 2, 0);
def(74, "r16uint", "uint16", 2, SR, "uint");
def(75, "r16sint", "sint16", 2, SR, "sint");
def(76, "r16float", "float16", 2, SFRB);
def(77, "rg32float", "unorm16x2", 4, SF, "float", "float32-filterable");
def(78, undefined, "snorm16x2", 4, 0);
def(81, "rg16uint", "uint16x2", 4, SR, "uint");
def(82, "rg16sint", "sint16x2", 4, SR, "sint");
def(83, "rg16float", "float16x2", 4, SFRB);
def(91, "rgba32float", "unorm16x4", 8, SF, "float", "float32-filterable");
for (const [vk, tex] of [[70, "r16unorm"], [77, "rg16unorm"], [91, "rgba16unorm"]] as const) {
	const info = table.get(vk)!;
	const attach: VkFormatInfo = { vk, bpb: info.bpb, bw: 1, bh: 1, kind: "float", caps: SR | CAP_BLEND | CAP_STORAGE | CAP_ONE_SAMPLE, tex, feature: "texture-formats-tier1" };
	info.widen = "unorm16";
	info.attach = attach;
	byTex.set(tex, attach);
}
def(92, undefined, "snorm16x4", 8, 0);
def(95, "rgba16uint", "uint16x4", 8, SR | CAP_STORAGE, "uint");
def(96, "rgba16sint", "sint16x4", 8, SR | CAP_STORAGE, "sint");
def(97, "rgba16float", "float16x4", 8, SFRB | CAP_STORAGE);
// 32-bit
def(98, "r32uint", "uint32", 4, SR | CAP_STORAGE, "uint");
def(99, "r32sint", "sint32", 4, SR | CAP_STORAGE, "sint");
def(100, "r32float", "float32", 4, SR | CAP_STORAGE);
def(101, "rg32uint", "uint32x2", 8, SR | CAP_STORAGE, "uint");
def(102, "rg32sint", "sint32x2", 8, SR | CAP_STORAGE, "sint");
def(103, "rg32float", "float32x2", 8, SR | CAP_STORAGE);
def(104, undefined, "uint32x3", 12, 0, "uint");
def(105, undefined, "sint32x3", 12, 0, "sint");
def(106, undefined, "float32x3", 12, 0);
def(107, "rgba32uint", "uint32x4", 16, SR | CAP_STORAGE, "uint");
def(108, "rgba32sint", "sint32x4", 16, SR | CAP_STORAGE, "sint");
def(109, "rgba32float", "float32x4", 16, SR | CAP_STORAGE);
for (const vk of [100, 103, 109]) byTex.set(table.get(vk)!.tex!, table.get(vk)!); // not the widened formats above
// packed floats
def(122, "rg11b10ufloat", undefined, 4, SF);
def(123, "rgb9e5ufloat", undefined, 4, SF);
// depth / stencil (depth formats sample as "depth": no linear filter caps)
def(124, "depth16unorm", undefined, 2, CAP_SAMPLED | CAP_DEPTH, "depth");
def(125, "depth24plus", undefined, 4, CAP_SAMPLED | CAP_DEPTH, "depth");
def(126, "depth32float", undefined, 4, CAP_SAMPLED | CAP_DEPTH, "depth");
def(127, "stencil8", undefined, 1, CAP_SAMPLED | CAP_DEPTH, "stencil");
def(128, "depth24plus-stencil8", undefined, 4, CAP_SAMPLED | CAP_DEPTH, "depth-stencil");
def(129, "depth24plus-stencil8", undefined, 4, CAP_SAMPLED | CAP_DEPTH, "depth-stencil");
def(130, "depth32float-stencil8", undefined, 5, CAP_SAMPLED | CAP_DEPTH, "depth-stencil", "depth32float-stencil8");
// BC
const bc: [number, string, number][] = [
	[131, "bc1-rgba-unorm", 8], [132, "bc1-rgba-unorm-srgb", 8], [133, "bc1-rgba-unorm", 8], [134, "bc1-rgba-unorm-srgb", 8],
	[135, "bc2-rgba-unorm", 16], [136, "bc2-rgba-unorm-srgb", 16], [137, "bc3-rgba-unorm", 16], [138, "bc3-rgba-unorm-srgb", 16],
	[139, "bc4-r-unorm", 8], [140, "bc4-r-snorm", 8], [141, "bc5-rg-unorm", 16], [142, "bc5-rg-snorm", 16],
	[143, "bc6h-rgb-ufloat", 16], [144, "bc6h-rgb-float", 16], [145, "bc7-rgba-unorm", 16], [146, "bc7-rgba-unorm-srgb", 16],
];
for (const [vk, tex, bpb] of bc) def(vk, tex, undefined, bpb, SF, "float", "texture-compression-bc", 4, 4);
// ETC2 / EAC
const etc: [number, string, number][] = [
	[147, "etc2-rgb8unorm", 8], [148, "etc2-rgb8unorm-srgb", 8], [149, "etc2-rgb8a1unorm", 8], [150, "etc2-rgb8a1unorm-srgb", 8],
	[151, "etc2-rgba8unorm", 16], [152, "etc2-rgba8unorm-srgb", 16], [153, "eac-r11unorm", 8], [154, "eac-r11snorm", 8],
	[155, "eac-rg11unorm", 16], [156, "eac-rg11snorm", 16],
];
for (const [vk, tex, bpb] of etc) def(vk, tex, undefined, bpb, SF, "float", "texture-compression-etc2", 4, 4);
// ASTC LDR
const astc: [number, number][] = [[4, 4], [5, 4], [5, 5], [6, 5], [6, 6], [8, 5], [8, 6], [8, 8], [10, 5], [10, 6], [10, 8], [10, 10], [12, 10], [12, 12]];
astc.forEach(([w, h], i) => {
	def(157 + 2 * i, `astc-${w}x${h}-unorm`, undefined, 16, SF, "float", "texture-compression-astc", w, h);
	def(158 + 2 * i, `astc-${w}x${h}-unorm-srgb`, undefined, 16, SF, "float", "texture-compression-astc", w, h);
});

export function vkFormat(vk: number): VkFormatInfo | undefined {
	return table.get(vk);
}

export function texFormatInfo(tex: string): VkFormatInfo | undefined {
	return byTex.get(tex);
}

// formats texture-formats-tier1 gives read-only and write-only storage (a
// stage that reads and writes one needs tier2: refused by the translator)
const TIER1_STORAGE = new Set(["r8unorm", "r8snorm", "r8uint", "r8sint", "rg8unorm", "rg8snorm", "rg8uint", "rg8sint", "r16uint", "r16sint", "r16float", "rg16uint", "rg16sint", "rg16float", "rgb10a2uint", "rgb10a2unorm", "rg11b10ufloat"]);

/** The texture caps of a format on a device with these features. */
export function formatCaps(info: VkFormatInfo, features: { has(name: string): boolean }): number {
	let caps = 0;
	if (info.tex && (!info.feature || features.has(info.feature)) && (!info.attach || features.has(info.attach.feature!))) {
		caps = info.caps | (info.attach?.caps ?? 0);
		const t = info.tex;
		if (features.has("float32-filterable") && /^r(g|gba)?32float$/.test(t)) caps |= CAP_FILTER;
		if (features.has("float32-blendable") && /^r(g|gba)?32float$/.test(t)) caps |= CAP_BLEND;
		if (features.has("rg11b10ufloat-renderable") && t === "rg11b10ufloat") caps |= CAP_COLOR | CAP_BLEND;
		if (features.has("bgra8unorm-storage") && t === "bgra8unorm") caps |= CAP_STORAGE;
		if (features.has("texture-formats-tier1") && TIER1_STORAGE.has(t)) caps |= CAP_STORAGE;
		if (linearFormat(info) && caps & CAP_SAMPLED) caps |= CAP_LINEAR;
	}
	if (info.vtx) caps |= CAP_VERTEX;
	return caps;
}

/**
 * Whether a linear-tiling image of the format can keep its texels in a
 * buffer with the bytes Vulkan gives them: an uncompressed colour format
 * whose WebGPU texel has the Vulkan texel's bytes (every such entry of the
 * table; depth and stencil formats are not copied as their Vulkan bytes).
 */
export function linearFormat(info: VkFormatInfo): boolean {
	return !!info.tex && !info.widen && info.bw === 1 && info.bh === 1 && (info.kind === "float" || info.kind === "uint" || info.kind === "sint");
}

/** The hello reply's "formats" object. */
export function formatTable(features: { has(name: string): boolean }): Record<string, number> {
	const out: Record<string, number> = {};
	for (const [vk, info] of table) {
		const caps = formatCaps(info, features);
		if (caps) out[vk] = caps;
	}
	return out;
}

// Texel buffer view formats (graphics/kwvk/PROTOCOL.md, Amendments, "Texel buffers"):
// the translator decodes and encodes them by VkFormat number
// (graphics/kwvk/naga/src/texel.rs, the same list); B10G11R11 is not stored, atomics
// are on R32.
export const TEXEL_UNIFORM = 1;
export const TEXEL_STORAGE = 2;
export const TEXEL_ATOMIC = 4;
const texel = new Map<number, number>();
texel.set(122, TEXEL_UNIFORM);
for (const vk of [9, 10, 13, 14, 16, 17, 20, 21, 37, 38, 41, 42, 44, 51, 52, 55, 56, 64, 68, 70, 71, 74, 75, 76, 77, 78, 81, 82, 83, 91, 92, 95, 96, 97, 100, 101, 102, 103, 104, 105, 106, 107, 108, 109])
	texel.set(vk, TEXEL_UNIFORM | TEXEL_STORAGE);
texel.set(98, TEXEL_UNIFORM | TEXEL_STORAGE | TEXEL_ATOMIC);
texel.set(99, TEXEL_UNIFORM | TEXEL_STORAGE | TEXEL_ATOMIC);

/** A texel buffer format's caps (TEXEL_*) and texel size in bytes, or undefined. */
export function texelFormat(vk: number): { caps: number; size: number } | undefined {
	const caps = texel.get(vk);
	return caps ? { caps, size: table.get(vk)!.bpb } : undefined;
}

/** The hello reply's "texelBuffers" object: formats and the most elements a view may have. */
export function texelTable(maxStorageBufferBindingSize: number): { formats: Record<string, number>; maxElements: number } {
	const formats: Record<string, number> = {};
	for (const [vk, caps] of texel) formats[vk] = caps;
	// any format's view (16-byte texels at most) plus the alignment slack of its binding fits a storage binding
	const maxElements = Math.max(65536, Math.floor((Math.min(maxStorageBufferBindingSize, 2 ** 32) - 256) / 16));
	return { formats, maxElements };
}

/** f32 to IEEE half bits, round to nearest even (overflow to infinity). */
function half(v: number): number {
	const f = new Float32Array([v]);
	const x = new Uint32Array(f.buffer)[0]!;
	const sign = (x >>> 16) & 0x8000;
	const e = (x >>> 23) & 0xff;
	let m = x & 0x7fffff;
	if (e === 0xff) return sign | 0x7c00 | (m ? 0x200 : 0);
	let he = e - 127 + 15;
	if (he >= 0x1f) return sign | 0x7c00;
	if (he <= 0) {
		if (he < -10) return sign;
		m |= 0x800000;
		const shift = 14 - he;
		let h = m >>> shift;
		const rem = m & ((1 << shift) - 1);
		const halfway = 1 << (shift - 1);
		if (rem > halfway || (rem === halfway && h & 1)) h++;
		return sign | h;
	}
	let h = (he << 10) | (m >>> 13);
	const rem = m & 0x1fff;
	if (rem > 0x1000 || (rem === 0x1000 && h & 1)) h++;
	return sign | h;
}

/** An unsigned float of `mb` mantissa bits and a 5-bit exponent (bias 15): B10G11R11's channels. */
function ufloat(v: number, mb: number): number {
	if (!(v > 0)) return 0; // negatives and NaN
	const h = half(v); // the same exponent; the mantissa rounded again to mb bits
	if ((h & 0x7c00) === 0x7c00) return 0x1f << mb;
	const r = (h & 0x7fff) + (1 << (10 - mb - 1)) - 1 + ((h >> (10 - mb)) & 1);
	return Math.min(r >> (10 - mb), (0x1f << mb) - 1);
}

/** E5B9G9R9 (rgb9e5ufloat) as the Vulkan spec's shared-exponent conversion. */
function rgb9e5(r: number, g: number, b: number): number {
	const max = 65408; // (2^9 - 1) / 2^9 * 2^16
	const c = [r, g, b].map((v) => (v > 0 ? Math.min(v, max) : 0));
	const m = Math.max(...c);
	let e = Math.max(-16, Math.floor(Math.log2(m || 2 ** -17))) + 16;
	let ms = Math.floor(m / 2 ** (e - 24) + 0.5);
	if (ms === 512) e++;
	const [sr, sg, sb] = c.map((v) => Math.floor(v / 2 ** (e - 24) + 0.5)) as [number, number, number];
	return (sr | (sg << 9) | (sb << 18) | (e << 27)) >>> 0;
}

/** Linear to sRGB, as a colour attachment of an sRGB format stores it. */
function srgbEncode(v: number): number {
	v = Math.min(1, Math.max(0, v));
	return v <= 0.0031308 ? v * 12.92 : 1.055 * v ** (1 / 2.4) - 0.055;
}

/**
 * One texel of a colour clear value in an uncompressed texture format, as
 * a render pass clear would store it (Vulkan's clear conversions: floats
 * rounded to the format, linear values encoded for sRGB, integers cast to
 * the narrower type); undefined for block-compressed and depth/stencil
 * formats. `v` holds floats, or integers for integer formats.
 */
export function encodeClear(tex: string, v: { r: number; g: number; b: number; a: number }): Uint8Array | undefined {
	const c = [v.r, v.g, v.b, v.a];
	const m = /^(r|rg|rgba|bgra)(8|16|32)(unorm|snorm|uint|sint|float)(-srgb)?$/.exec(tex);
	if (m) {
		const n = m[1]!.length;
		const bits = Number(m[2]);
		const out = new DataView(new ArrayBuffer((n * bits) / 8));
		const ch = m[1] === "bgra" ? [2, 1, 0, 3] : [0, 1, 2, 3];
		for (let i = 0; i < n; i++) {
			let x = c[ch[i]!] ?? 0;
			const at = (i * bits) / 8;
			switch (m[3]) {
				case "unorm":
					if (m[4] && i < 3) x = srgbEncode(x);
					if (bits === 16) out.setUint16(at, Math.round(Math.min(1, Math.max(0, x)) * 65535), true);
					else out.setUint8(at, Math.round(Math.min(1, Math.max(0, x)) * 255));
					break;
				case "snorm":
					out.setInt8(at, Math.round(Math.min(1, Math.max(-1, x)) * 127));
					break;
				case "uint":
				case "sint":
					// the low bits: a narrower type's cast (both signs alike)
					if (bits === 8) out.setUint8(at, x & 0xff);
					else if (bits === 16) out.setUint16(at, x & 0xffff, true);
					else out.setUint32(at, x >>> 0, true);
					break;
				case "float":
					if (bits === 16) out.setUint16(at, half(x), true);
					else out.setFloat32(at, x, true);
					break;
			}
		}
		return new Uint8Array(out.buffer);
	}
	const word = (w: number) => new Uint8Array(new Uint32Array([w >>> 0]).buffer);
	const un = (x: number, max: number) => Math.round(Math.min(1, Math.max(0, x)) * max);
	switch (tex) {
		case "rgb10a2unorm":
			return word(un(v.r, 1023) | (un(v.g, 1023) << 10) | (un(v.b, 1023) << 20) | (un(v.a, 3) << 30));
		case "rgb10a2uint":
			return word((v.r & 1023) | ((v.g & 1023) << 10) | ((v.b & 1023) << 20) | ((v.a & 3) << 30));
		case "rg11b10ufloat":
			return word(ufloat(v.r, 6) | (ufloat(v.g, 6) << 11) | (ufloat(v.b, 5) << 22));
		case "rgb9e5ufloat":
			return word(rgb9e5(v.r, v.g, v.b));
	}
	return undefined;
}

export function hasDepth(tex: string): boolean {
	return tex.startsWith("depth");
}

export function hasStencil(tex: string): boolean {
	return tex.includes("stencil");
}

/** The srgb/linear twin a texture may be viewed as (Vulkan's MUTABLE_FORMAT, approximated). */
export function srgbTwin(tex: string): string | undefined {
	if (tex.endsWith("-srgb")) return tex.slice(0, -5);
	if (tex === "rgba8unorm" || tex === "bgra8unorm" || /^(bc[1237]|etc2|astc)/.test(tex)) return tex + "-srgb";
	return undefined;
}
