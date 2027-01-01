// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// kwvk: points larger than a pixel. WebGPU's points are one pixel and have
// no size or coordinate, so a draw of points whose vertex stage writes
// gl_PointSize becomes one of quads (vk-exec.ts drawPoints): four strip
// vertices per point, the point an instance, its vertex buffers stepped per
// instance. The vertex stage runs at each corner and moves its position
// there; a fragment stage's gl_PointCoord is an input at a location no
// varying takes.

import { callArgs } from "./vk-host.ts";

/** Whether a shader module (SPIR-V, vk-host.ts) decorates a variable or member BuiltIn `b` (gl_PointSize 1, gl_PointCoord 16); kept on the module. */
export function hasBuiltin(mod: { code: Uint8Array; builtins?: Map<number, boolean> }, b: number): boolean {
	const kept = (mod.builtins ||= new Map());
	let has = kept.get(b);
	if (has === undefined) kept.set(b, (has = decorated(mod.code, b)));
	return has;
}

function decorated(code: Uint8Array, b: number): boolean {
	if (code.length < 20 || code.length & 3) return false;
	const w = new Uint32Array(code.buffer.slice(code.byteOffset, code.byteOffset + code.length));
	for (let i = 5; i < w.length; i += w[i]! >>> 16 || 1) {
		const op = w[i]! & 0xffff;
		if (op === 71 && w[i + 2] === 11 && w[i + 3] === b) return true;
		if (op === 72 && w[i + 3] === 11 && w[i + 4] === b) return true;
		if (op === 54) break; // OpFunction: past the annotations
	}
	return false;
}

/** The lowest location no varying of a vertex stage takes, of `max`; undefined: none. */
export function freeLocation(varyings: { location: number }[] | undefined, max: number): number | undefined {
	const used = new Set((varyings || []).map((v) => v.location));
	for (let l = 0; l < max; l++) if (!used.has(l)) return l;
	return undefined;
}

/**
 * A vertex stage's WGSL, translated with opts pointSize = `at` (the size a
 * plain output there), with an entry point `kwvk_points` that draws the
 * point as a quad: vertex_index is 4 times the point's instance plus the
 * corner, instance_index its vertex. The size and position leave as the
 * corner's position, and gl_PointCoord at location `at`; the overrides
 * kwvk_point_w and kwvk_point_h are the viewport's size in pixels.
 */
export function expandPoints(wgsl: string, at: number): { wgsl: string; entryPoint: string } {
	const no = (why: string) => new Error(`points drawn as quads: ${why}`);
	const m = /@vertex\s*fn\s+(\w+)\s*\(/.exec(wgsl);
	if (!m) throw no("no vertex entry point");
	const from = m.index + m[0].length;
	const params = callArgs(wgsl, from).filter(Boolean);
	const open = wgsl.indexOf("{", from);
	const ret = /->\s*(\w+)\s*$/.exec(wgsl.slice(from, open));
	const s = ret && new RegExp(`struct\\s+${ret[1]}\\s*\\{([^}]*)\\}`).exec(wgsl);
	if (!ret || !s) throw no("the vertex stage's result is no structure");
	const args: string[] = [];
	const inner: string[] = [];
	const outer: string[] = [];
	for (const p of params) {
		const d = /^((?:@\w+(?:\([^)]*\))?\s*)+)(\w+)\s*:\s*([^]+)$/.exec(p);
		if (!d) throw no(`the vertex stage's input ${p}`);
		inner.push(`${d[2]}: ${d[3]}`);
		if (/vertex_index/.test(d[1]!)) args.push("kwvk_ii");
		else if (/instance_index/.test(d[1]!)) args.push("kwvk_vi >> 2u");
		else {
			outer.push(p);
			args.push(d[2]!);
		}
	}
	let position = "";
	let size = "";
	const members: string[] = [];
	const values: string[] = [];
	for (const p of callArgs(`${s[1]})`, 0).filter(Boolean)) {
		const d = /^((?:@\w+(?:\([^)]*\))?\s*)+)(\w+)\s*:\s*([^]+)$/.exec(p);
		if (!d) throw no(`the vertex stage's output ${p}`);
		if (new RegExp(`@location\\(${at}\\)`).test(d[1]!)) {
			size = d[2]!;
			continue;
		}
		if (/builtin\(position\)/.test(d[1]!)) position = d[2]!;
		members.push(`	${p},\n`);
		values.push(/builtin\(position\)/.test(d[1]!) ? "kwvk_p" : `kwvk_o.${d[2]}`);
	}
	if (!position || !size) throw no("the vertex stage has no position or no point size");
	const head = wgsl.slice(0, m.index);
	const out = `${head}fn ${m[1]}(${inner.join(", ")}) -> ${ret[1]} ${wgsl.slice(open)}
override kwvk_point_w: f32 = 1f;
override kwvk_point_h: f32 = 1f;
struct KwvkPoint {
${members.join("")}	@location(${at}) kwvk_point_coord: vec2<f32>,
}
@vertex
fn kwvk_points(${[...outer, "@builtin(vertex_index) kwvk_vi: u32", "@builtin(instance_index) kwvk_ii: u32"].join(", ")}) -> KwvkPoint {
	let kwvk_o = ${m[1]}(${args.join(", ")});
	let kwvk_c = vec2<f32>(f32(kwvk_vi & 1u), f32((kwvk_vi >> 1u) & 1u));
	let kwvk_s = clamp(kwvk_o.${size}, 1f, ${MAX_POINT_SIZE}f) * kwvk_o.${position}.w;
	let kwvk_p = kwvk_o.${position} + vec4<f32>((2f * kwvk_c.x - 1f) * kwvk_s / kwvk_point_w, (1f - 2f * kwvk_c.y) * kwvk_s / kwvk_point_h, 0f, 0f);
	return KwvkPoint(${values.join(", ")}, kwvk_c);
}
`;
	return { wgsl: out, entryPoint: "kwvk_points" };
}

/** VkPhysicalDeviceLimits.pointSizeRange's end (graphics/kwvk/icd/icd.c). */
export const MAX_POINT_SIZE = 8192;
