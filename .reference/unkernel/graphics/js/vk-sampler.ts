// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// kwvk: what a VkSampler can do and a GPUSampler cannot, done in the WGSL
// that samples with it (graphics/.agents/vk.md): border colours, unnormalized
// coordinates and a level of detail bias. A pipeline whose bound samplers
// have any is drawn with a variant whose stages went through patchSamplers
// (vk-host.ts, Conn.samplerVariant).

/** What a sampler wants of the shader (undefined: nothing). */
export interface SamplerPatch {
	/** the axes (U, V, W) that take the border colour outside [0, 1]; the GPUSampler clamps them to the edge */
	border?: [boolean, boolean, boolean];
	color?: [number, number, number, number];
	/** the comparison of a comparison sampler: the border takes part in it */
	compare?: string;
	/** a linear filter blends the edge texels with the border */
	linear?: boolean;
	unnormalized?: boolean;
	bias?: number;
}

/** The patch a VkSamplerCreateInfo needs. */
export function samplerPatch(msg: any, linear: boolean, compare: string | undefined): SamplerPatch | undefined {
	const p: SamplerPatch = {};
	const border = [msg.addressModeU, msg.addressModeV, msg.addressModeW].map((m) => m === 3) as [boolean, boolean, boolean];
	if (border.some(Boolean)) {
		p.border = border;
		// VkBorderColor: transparent black, opaque black, opaque white (float, int each), custom
		const k = msg.borderColor | 0;
		const custom = Array.isArray(msg.customBorderColor) && msg.customBorderColor.length === 4 ? msg.customBorderColor.map((v: any) => (Number.isFinite(v) ? v : 0)) : undefined;
		p.color = custom ?? (k < 2 ? [0, 0, 0, 0] : k < 4 ? [0, 0, 0, 1] : [1, 1, 1, 1]);
		p.linear = linear;
		if (compare) p.compare = compare;
	}
	if (msg.unnormalizedCoordinates) p.unnormalized = true;
	const bias = Number(msg.mipLodBias) || 0;
	if (Math.abs(bias) >= 0.01 && !compare) p.bias = Math.max(-16, Math.min(15.99, bias));
	return Object.keys(p).length ? p : undefined;
}

const COMPARE_OP: Record<string, string> = { less: "<", equal: "==", "less-equal": "<=", greater: ">", "not-equal": "!=", "greater-equal": ">=" };
const f = (v: number) => {
	const s = String(Math.fround(v));
	return /[.e]/.test(s) ? `${s}f` : `${s}.0f`;
};

/** WGSL: the reference value `d` compared with the border's depth. */
const borderCompare = (p: SamplerPatch) => (COMPARE_OP[p.compare!] ? `select(0.0f, 1.0f, d ${COMPARE_OP[p.compare!]} ${f(p.color![0])})` : p.compare === "always" ? "1.0f" : "0.0f");

/**
 * Rewrite the texture builtins that sample with a patched sampler.
 * `patches`: by the sampler's "group:binding" in the WGSL. `args` splits a
 * call's arguments (vk-host.ts callArgs). Samplers that reach a call through
 * a function's parameter are left alone: `missed` is called.
 */
export function patchSamplers(wgsl: string, patches: Map<string, SamplerPatch>, args: (t: string, at: number) => string[], missed: () => void): string {
	const textures = new Map<string, string>();
	const ints = new Map<string, string>(); // the integer ones' texel type
	const samplers = new Map<string, SamplerPatch>();
	for (const m of wgsl.matchAll(/@group\((\d+)\)\s*@binding\((\d+)\)\s*var\s+(\w+)\s*:\s*(texture_\w+|sampler\w*)(?:<([iu]32))?/g)) {
		if (m[4]!.startsWith("texture")) textures.set(m[3]!, m[4]!), m[5] && ints.set(m[3]!, m[5]);
		else {
			const p = patches.get(`${m[1]}:${m[2]}`);
			if (p) samplers.set(m[3]!, p);
		}
	}
	if (!samplers.size) return wgsl;
	const fns: string[] = [];
	const helper = (sig: string, ret: string, body: string): string => {
		const name = `kwvk_sampler_${fns.length}`;
		fns.push(`fn ${name}(${sig}) -> ${ret} { ${body} }`);
		return name;
	};
	const known = new Map<string, string>();
	const memo = (key: string, make: () => string): string => {
		let n = known.get(key);
		if (!n) known.set(key, (n = make()));
		return n;
	};
	// a gather: the texels past the edge are the border's (or it compared), each by its own position
	const patchGather = (fn: string, a: string[]): string | undefined => {
		const first = /^\d/.test(a[0]!) ? 1 : 0; // the component
		const [tex, smp, coord] = a.slice(first) as [string, string, string];
		const p = samplers.get(smp);
		if (!p) return undefined;
		const type = textures.get(tex);
		if (!type) return missed(), undefined;
		if (!p.border || type.includes("cube")) return undefined;
		const compare = fn === "textureGatherCompare";
		const at = first + 3 + (type.includes("array") ? 1 : 0);
		const scalar = ints.get(tex) ?? "f32";
		const offset = a[at + (compare ? 1 : 0)];
		const k = first ? Number.parseInt(a[0]!) : 0;
		const value = compare ? borderCompare(p) : scalar === "f32" ? f(p.color![k]!) : `${scalar}(${Math.trunc(p.color![k]!)})`;
		const sig = [`s: vec4<${scalar}>`, "c: vec2<f32>"];
		const pass = [`${fn}(${a.join(", ")})`, coord];
		if (compare) sig.push("d: f32"), pass.push(a[at]!);
		if (offset) sig.push("o: vec2<i32>"), pass.push(offset);
		const name = memo(["g", tex, smp, compare, !!offset, k].join(), () => {
			let body = `let n = vec2<f32>(textureDimensions(${tex})); let t = floor(c * n - 0.5f)${offset ? " + vec2<f32>(o)" : ""}; var w = vec4<bool>(true);`;
			if (p.border![0]) body += " let x = t.x + vec4<f32>(0.0f, 1.0f, 1.0f, 0.0f); w = w & (x >= vec4<f32>(0.0f)) & (x < vec4<f32>(n.x));";
			if (p.border![1]) body += " let y = t.y + vec4<f32>(1.0f, 1.0f, 0.0f, 0.0f); w = w & (y >= vec4<f32>(0.0f)) & (y < vec4<f32>(n.y));";
			return helper(sig.join(", "), `vec4<${scalar}>`, `${body} return select(vec4<${scalar}>(${value}), s, w);`);
		});
		return `${name}(${pass.join(", ")})`;
	};
	const patchCall = (fn: string, a: string[]): string | undefined => {
		if (fn.startsWith("textureGather")) return patchGather(fn, a);
		const p = samplers.get(a[1]!);
		if (!p) return undefined;
		const tex = a[0]!;
		const type = textures.get(tex);
		if (!type) return missed(), undefined;
		const cube = type.includes("cube");
		const axes = type.includes("3d") ? 3 : type.includes("1d") ? 1 : 2;
		const depth = type.includes("depth");
		const at = 2 + (type.includes("array") ? 1 : 0) + 1; // after the coordinates and the array index
		const vec = axes === 1 ? "f32" : `vec${axes}<f32>`;
		const compare = fn === "textureSampleCompare" || fn === "textureSampleCompareLevel";
		const own = fn === "textureSample" ? 0 : fn === "textureSampleGrad" ? 2 : 1; // its own arguments before the offset
		let call = fn;
		const out = [...a];
		if (p.unnormalized && !cube) {
			const n = memo(`u${tex}`, () => helper(`c: ${vec}`, vec, `return c / ${vec}(textureDimensions(${tex}));`));
			out[2] = `${n}(${a[2]})`;
		}
		const coord = out[2]!;
		if (p.bias && !depth) {
			if (fn === "textureSample") {
				call = "textureSampleBias";
				out.splice(at, 0, f(p.bias));
			} else if (fn === "textureSampleBias") out[at] = `clamp(${a[at]} + ${f(p.bias)}, -16.0f, 15.99f)`;
			else if (fn === "textureSampleLevel") out[at] = `(${a[at]} + ${f(p.bias)})`;
			else if (fn === "textureSampleGrad") for (const k of [at, at + 1]) out[k] = `(${a[k]} * ${f(2 ** p.bias)})`;
		}
		const text = `${call}(${out.join(", ")})`;
		if (!p.border || cube) return text;
		const offset = a.length > at + own && axes > 1 ? a[at + own] : undefined;
		const level = fn === "textureSampleLevel" ? out[at] : undefined;
		const ret = depth ? "f32" : "vec4<f32>";
		const sig = [`s: ${ret}`, `c: ${vec}`];
		const pass = [text, coord];
		if (compare) sig.push("d: f32"), pass.push(a[at]!);
		if (offset) sig.push(`o: vec${axes}<i32>`), pass.push(offset);
		if (level) sig.push("l: f32"), pass.push(depth ? `f32(${level})` : level);
		const border = !depth ? `vec4<f32>(${p.color!.map(f).join(", ")})` : compare ? borderCompare(p) : f(p.color![0]);
		const name = memo(["b", tex, a[1], compare, !!offset, !!level].join(), () => {
			const get = (v: string, k: number) => (axes === 1 ? v : `${v}.${"xyz"[k]}`);
			let body = `let n = ${vec}(textureDimensions(${tex}${level ? ", u32(max(l, 0.0f))" : ""})); let t = c * n${offset ? ` + ${vec}(o)` : ""}; var w = 1.0f;`;
			for (let k = 0; k < axes; k++) {
				if (!p.border![k]) continue;
				const [x, m] = [get("t", k), get("n", k)];
				// a linear filter's weight of the texels inside: clamped to the edge, they are what it blends the border with
				body += p.linear ? ` w *= clamp(${x} + 0.5f, 0.0f, 1.0f) * clamp(${m} - ${x} + 0.5f, 0.0f, 1.0f);` : ` w *= select(0.0f, 1.0f, ${x} >= 0.0f && ${x} < ${m});`;
			}
			return helper(sig.join(", "), ret, `${body} return mix(${border}, s, w);`);
		});
		return `${name}(${pass.join(", ")})`;
	};
	let out = "";
	let from = 0;
	for (const m of wgsl.matchAll(/\btexture(?:Sample(?:Bias|Level|Grad|Compare|CompareLevel)?|Gather(?:Compare)?)\s*\(/g)) {
		if (m.index < from) continue;
		const open = m.index + m[0].length;
		const a = args(wgsl, open);
		const r = patchCall(m[0].replace(/\s*\($/, ""), a);
		if (r === undefined) continue;
		// the call's end: past its arguments, as callArgs read them
		let depth = 1;
		let end = open;
		for (; depth && end < wgsl.length; end++) depth += wgsl[end] === "(" ? 1 : wgsl[end] === ")" ? -1 : 0;
		out += wgsl.slice(from, m.index) + r;
		from = end;
	}
	return `${out}${wgsl.slice(from)}\n${fns.join("\n")}\n`;
}
