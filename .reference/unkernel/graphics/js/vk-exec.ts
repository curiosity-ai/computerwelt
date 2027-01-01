// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// kwvk: replay of a vkQueueSubmit command list on one GPUCommandEncoder.
// Data that Vulkan records into the command buffer (push constants,
// vkCmdUpdateBuffer, vkCmdFillBuffer patterns, blit parameters) goes into
// one upload buffer per submit, written while encoding and copied or bound
// from there, so it keeps its place in the command order (queue.writeBuffer
// would run before the whole submit). A command that cannot be encoded
// fails the whole submit (VkDeviceLost: the guest's device is lost) rather
// than being skipped.

import { BU, TU, DT, UNUSED, alignDown, alignUp, isWhole, dkey, feedbackUnsupported, subpassReadOnly, pipelineVariant, computeVariant, effectiveExt, noGpu, querySetOf, MAX_QUERIES, VkDeviceLost, linearCopy, type Conn, type LinearTexels } from "./vk-host.ts";
import { encodeClear, formatCaps, gpuBytes, hasDepth, hasStencil, srgbTwin, texFormatInfo } from "./vk-formats.ts";

const ALIGN = 256;

class Upload {
	buf: any;
	map: Uint8Array;
	off = 0;
	size: number;
	constructor(c: Conn, size: number) {
		this.size = Math.max(ALIGN * 2, (size + ALIGN * 2 + 255) & ~255);
		this.buf = c.dev.createBuffer({ size: this.size, usage: BU.COPY_SRC | BU.UNIFORM, mappedAtCreation: true, label: "kwvk upload" });
		this.map = new Uint8Array(this.buf.getMappedRange());
	}
	alloc(bytes: Uint8Array | number, align: number, reserve = 0): number {
		const off = (this.off + align - 1) & ~(align - 1);
		const n = typeof bytes === "number" ? bytes : bytes.length;
		if (off + Math.max(n, reserve) > this.size) throw new Error("upload buffer overflow");
		if (typeof bytes !== "number") this.map.set(bytes, off);
		this.off = off + Math.max(n, reserve);
		return off;
	}
}

const MAX_UPLOAD = 1 << 28;

/** A colour target of an attachmentless subpass (cached per size and sample count, on the connection). */
function scratchTarget(c: Conn, w: number, h: number, samples: number): any {
	// the renderer's, as its fan index buffer is: a handful of sizes
	const m: Map<string, any> = ((c as any).r.scratchTargets ||= new Map());
	const key = `${w}x${h}x${samples}`;
	let t = m.get(key);
	if (!t) {
		t = c.dev.createTexture({ label: `kwvk attachmentless target ${key}`, size: [Math.max(1, w), Math.max(1, h), 1], format: "r8unorm", sampleCount: samples, usage: TU.RENDER_ATTACHMENT });
		m.set(key, t);
	}
	return t.createView();
}

/**
 * An indirect draw's records: drawCount records `stride` bytes apart
 * (multiDrawIndirect), one WebGPU indirect draw each; stride is unused (may
 * be 0) at one. Only whole records inside the buffer are drawn (Vulkan's rule).
 */
function indirectRecords(k: any, size: number): { n: number; stride: number; rec: number } {
	const rec = k.c === "vkCmdDrawIndexedIndirect" ? 20 : 16;
	const stride = Math.max(4, k.stride || rec);
	const n = Math.max(0, Math.min(k.drawCount ?? 1, Math.floor((size - (k.offset || 0) - rec) / stride) + 1));
	return { n, stride, rec };
}

const DRAWS = new Set(["vkCmdDraw", "vkCmdDrawIndexed", "vkCmdDrawIndirect", "vkCmdDrawIndexedIndirect"]);

// commands that cannot change which pipeline variant a draw uses (the draw lookup memo survives them)
const NO_VARIANT_CHANGE = new Set([
	"vkCmdDraw", "vkCmdDrawIndexed", "vkCmdDrawIndirect", "vkCmdDrawIndexedIndirect", "vkCmdPushConstants",
	"vkCmdBindDescriptorSets", "vkCmdBindVertexBuffers", "vkCmdSetScissor", "vkCmdSetBlendConstants",
	"vkCmdSetStencilReference", "vkCmdSetLineWidth", "vkCmdSetDepthBounds", "vkCmdPipelineBarrier",
	"vkCmdBeginQuery", "vkCmdEndQuery",
]);

function scanSize(cmds: any[]): number {
	let n = 0;
	const len = (a: any) => (Array.isArray(a) ? a.length : 1);
	for (const k of cmds) {
		switch (k?.c) {
			case "vkCmdDraw":
			case "vkCmdDrawIndexed":
			case "vkCmdDrawIndirect":
			case "vkCmdDrawIndexedIndirect":
			case "vkCmdDispatch":
			case "vkCmdDispatchIndirect":
				n += ALIGN;
				break;
			case "vkCmdBlitImage":
				// layers per region are capped by the image's in blit()
				for (const r of Array.isArray(k.regions) ? k.regions : []) n += ALIGN * Math.min(2048, Math.max(1, r?.srcSubresource?.layerCount | 0));
				break;
			case "vkCmdClearAttachments": {
				// once per layer of a layered render pass (vk-layer.ts)
				let layers = 1;
				for (const r of Array.isArray(k.rects) ? k.rects : []) layers = Math.max(layers, Math.min(2048, r?.layerCount | 0));
				n += ALIGN * len(k.attachments) * layers;
				break;
			}
			case "vkCmdBeginRenderPass":
			case "vkCmdBeginRenderPass2":
			case "vkCmdBeginRendering":
			case "vkCmdNextSubpass":
			case "vkCmdNextSubpass2":
				n += ALIGN * 10; // partial render area clears
				break;
			case "vkCmdUpdateBuffer":
				n += ((len(k.data) | 0) + 7) & ~3;
				break;
			case "vkCmdFillBuffer":
				if (k.data && !isWhole(k.size) && k.size > 0) n += (Math.min(k.size, MAX_UPLOAD) + 7) & ~3;
				break;
			case "vkCmdCopyQueryPoolResults":
				n += 8;
				break;
			case "vkCmdCopyBuffer":
				n += ALIGN * len(k.regions);
				break;
		}
	}
	if (n > MAX_UPLOAD) throw new Error(`submit needs ${n} bytes of command data`);
	return n;
}

function clearColorOf(v: any, tex: string | null): any {
	const kind = tex ? texFormatInfo(tex)?.kind : "float";
	const c = v?.color ?? v;
	let arr: number[] | undefined;
	if (Array.isArray(c)) arr = c;
	else if (c) {
		if (kind === "uint") arr = c.uint32 ?? reinterpret(c.int32, "u") ?? c.float32;
		else if (kind === "sint") arr = c.int32 ?? reinterpret(c.uint32, "i") ?? c.float32;
		else arr = c.float32 ?? reinterpret(c.uint32 ?? c.int32, "f");
	}
	const a = arr || [0, 0, 0, 0];
	return { r: a[0] ?? 0, g: a[1] ?? 0, b: a[2] ?? 0, a: a[3] ?? 0 };
}

function reinterpret(v: number[] | undefined, to: string): number[] | undefined {
	if (!v) return undefined;
	const b = new ArrayBuffer(16);
	const src = new Uint32Array(b);
	const f = new Float32Array(b);
	const i = new Int32Array(b);
	// v holds integer words (uint32 or int32 members): keep the bits
	for (let k = 0; k < 4; k++) src[k] = (v[k] ?? 0) >>> 0;
	return to === "u" ? [...src] : to === "i" ? [...i] : [...f];
}

/** n texels rounded up to whole blocks of b texels (b = 1: unchanged) */
function blockAlign(n: number, b: number): number {
	return b > 1 ? Math.ceil(n / b) * b : n;
}

/** A mip level's width and height in texels of whole blocks (its physical size; WebGPU's bound for copies). */
function levelBlocks(img: any, mip: number): [number, number] {
	const info = img.info || {};
	return [blockAlign(Math.max(1, Math.floor(img.width / 2 ** mip)), info.bw || 1), blockAlign(Math.max(1, Math.floor(img.height / 2 ** mip)), info.bh || 1)];
}

function depthClearOf(v: any): { depth: number; stencil: number } {
	const d = v?.depthStencil ?? v ?? {};
	return { depth: d.depth ?? 1, stencil: d.stencil ?? 0 };
}

/** VkImageSubresourceLayers as a range (Exec.wrote). */
function subRange(s: any, layers?: number): any {
	return { baseMipLevel: s.mipLevel || 0, levelCount: 1, baseArrayLayer: s.baseArrayLayer || 0, layerCount: layers ?? s.layerCount ?? 1 };
}

interface Bound {
	pipe?: any;
	groups: string[];
	vbs: any[];
	ib?: string;
	push?: number;
}

class Exec {
	c: Conn;
	dev: any;
	enc: any;
	up: Upload;
	pushBG: any;
	pass: any = null;
	passKind = "";
	push = new Uint8Array(256);
	pushVer = 1;
	pushOff = -1;
	pushOffVer = 0;
	gfx: { pipeline?: any; sets: any[]; dyn: number[][] } = { sets: [], dyn: [] };
	comp: { pipeline?: any; sets: any[]; dyn: number[][] } = { sets: [], dyn: [] };
	vbs = new Map<number, { buf: any; offset: number }>();
	ib?: { buf: any; offset: number; format: string };
	viewport?: any;
	scissor?: any;
	blend?: number[];
	stencilRef = 0;
	bias?: [number, number, number];
	readMask?: number;
	writeMask?: number;
	/** layers: of a layered render pass (vk-layer.ts), drawn one layer at a time; layer: the one the WebGPU pass renders to */
	rp?: { pass: any; fb: any; subpass: number; clear: any[]; width: number; height: number; area?: any; layers: number; layer: number; noAttSamples?: number };
	/** extended dynamic state set in this command list */
	ext: Record<string, any> = {};
	bound: Bound = { groups: [], vbs: [] };
	index = 0;
	cmds: any[];
	stateVer = 0;
	drawMemo?: { key: string; v: any; refined: any; p: any };
	/** what the current subpass writes of images with views of another format (aliasSubpass) */
	aliasWrites?: Map<any, boolean>;
	/** textures to destroy once the submit is done */
	scratch: any[] = [];
	/** inside run()'s loop over a layered render pass's layers */
	inLayers = false;

	constructor(c: Conn, cmds: any[]) {
		this.c = c;
		this.cmds = cmds;
		this.dev = c.dev;
		this.enc = c.dev.createCommandEncoder({ label: "kwvk submit" });
		this.up = new Upload(c, scanSize(cmds));
		this.pushBG = c.dev.createBindGroup({ layout: c.pushBGL, entries: [{ binding: 0, resource: { buffer: this.up.buf, offset: 0, size: 256 } }] });
	}

	/** the query set of the render pass's occlusion queries, when they are all in one */
	occlusionSet?: any;
	/** the render pass counts its occlusion queries in parts (queryPart): a layered one, or one with queries of several sets */
	parted = false;

	endPass(): void {
		if (this.activeQuery !== undefined) {
			this.pass.endOcclusionQuery();
			this.activeQuery = undefined;
			this.partOf = undefined;
		}
		this.occlusionSet = undefined;
		this.parted = false;
		if (this.pass) this.pass.end();
		this.pass = null;
		this.passKind = "";
		this.bound = { groups: [], vbs: [] };
		for (const { p, q } of this.lateStamps.splice(0)) this.timestamp(p, q);
	}

	/** timestamps written inside the current render pass, taken when it ends */
	lateStamps: { p: any; q: number }[] = [];

	timestamp(p: any, q: number): void {
		// a pass of its own, written at its start (after the work before it), with one
		// no-op dispatch: backends that sample at stage boundaries may not sample an empty pass
		const tp = this.enc.beginComputePass({ label: "kwvk timestamp", timestampWrites: { querySet: querySetOf(this.c, p, q), beginningOfPassWriteIndex: q % MAX_QUERIES } });
		tp.setPipeline(nopPipeline(this.c));
		tp.dispatchWorkgroups(1);
		tp.end();
		this.touch(p, q);
	}

	buffer(id: number): any {
		return this.c.get(id, "buffer");
	}

	// --- views of another format than their image's (vk-host.ts aliasTexture) ---

	/** The levels and layers of a view, as [level, first layer or 0, layers or slices, index of the subresource]. */
	private viewSubs(img: any, r: any, f: (mip: number, layer: number, i: number) => void): void {
		const all = (n: number | undefined) => n === undefined || isWhole(n) || n === UNUSED;
		const m0 = r.baseMipLevel || 0;
		const l0 = img.is3D ? 0 : r.baseArrayLayer || 0;
		const m1 = Math.min(img.mipLevels, all(r.levelCount) ? Infinity : m0 + r.levelCount);
		const l1 = img.is3D ? 1 : Math.min(img.layers, all(r.layerCount) ? Infinity : l0 + r.layerCount);
		for (let m = m0; m < m1; m++) for (let l = l0; l < l1; l++) f(m, l, m * img.layers + l);
	}

	/** A command writes a subresource range of an image: its other textures are behind. */
	wrote(img: any, r: any = {}): void {
		if (img?.gens) this.viewSubs(img, r, (_m, _l, i) => (img.gens[i] = ++img.gen));
	}

	private aliasCopy(img: any, a: any, mip: number, layer: number, back: boolean): void {
		const w = Math.max(1, img.width >> mip), h = Math.max(1, img.height >> mip);
		const d = img.is3D ? Math.max(1, img.depth >> mip) : 1;
		const bytesPerRow = alignUp(w * img.info.bpb, 256);
		const size = bytesPerRow * h * d;
		if (!this.aliasBuf || this.aliasBuf.size < size) {
			this.aliasBuf = this.dev.createBuffer({ size, usage: BU.COPY_SRC | BU.COPY_DST, label: "kwvk view format copy" });
			this.scratch.push(this.aliasBuf);
		}
		const tex = (texture: any) => ({ texture, mipLevel: mip, origin: [0, 0, layer] });
		const buf = { buffer: this.aliasBuf, bytesPerRow, rowsPerImage: h };
		this.enc.copyTextureToBuffer(tex(back ? a.tex : img.tex), buf, [w, h, d]);
		this.enc.copyBufferToTexture(buf, tex(back ? img.tex : a.tex), [w, h, d]);
		this.c.stats.viewFormatCopies++;
	}
	aliasBuf?: any;

	/** Before work that uses a view: the subresources its own texture is behind in, copied from the image. */
	aliasIn(v: any): void {
		if (!v.alias) return;
		const img = v.image, a = this.c.aliasTexture(img, v.tex);
		this.viewSubs(img, v.range, (m, l, i) => {
			if (a.gens[i] === img.gens[i]) return;
			if (this.passKind === "compute") this.endPass();
			this.aliasCopy(img, a, m, l, false);
			a.gens[i] = img.gens[i];
		});
	}

	/** After work that wrote (or may have) through a view: back into the image, if the view has a texture of its own. */
	aliasOut(v: any, levels?: number): void {
		const img = v.image;
		if (!img?.gens) return;
		const r = levels ? { ...v.range, levelCount: levels } : v.range;
		if (!v.alias) return this.wrote(img, r);
		const a = this.c.aliasTexture(img, v.tex);
		if (this.passKind === "compute") this.endPass();
		this.viewSubs(img, r, (m, l, i) => {
			this.aliasCopy(img, a, m, l, true);
			a.gens[i] = img.gens[i] = ++img.gen;
		});
	}

	/** The image views a descriptor set holds, and whether as storage images (kept until the set is written). */
	setViews(set: any): [any, boolean][] {
		let l = set.cache.get("views");
		if (!l) {
			l = [];
			for (const d of set.desc.values()) {
				const v = d.imageView && this.c.objs.get(d.imageView);
				if (v?.t === "imageView") l.push([v, d.type === DT.STORAGE_IMAGE]);
			}
			set.cache.set("views", l);
		}
		return l;
	}

	/** Before a subpass's render passes: aliasIn of its attachments and of what its draws bind; what they write is noted for finishSubpass. */
	aliasSubpass(sp: any): void {
		const rp = this.rp!;
		const out = new Map<any, boolean>();
		const view = (a: number) => {
			if (a === undefined || a === UNUSED) return;
			const v = this.c.get(rp.fb.views[a], "imageView");
			if (!v.image.gens) return;
			this.aliasIn(v);
			out.set(v, true);
		};
		sp.colors.forEach(view);
		sp.resolves?.forEach(view);
		view(sp.depth);
		const seen = new Set<any>();
		const sets = [...this.gfx.sets];
		const use = () => {
			for (const set of sets) {
				if (!set || seen.has(set)) continue;
				seen.add(set);
				for (const [v, storage] of this.setViews(set)) {
					if (!v.image.gens) continue;
					this.aliasIn(v);
					if (storage) out.set(v, true);
				}
			}
		};
		for (let i = this.index + 1; i < this.cmds.length; i++) {
			const k = this.cmds[i];
			const kc = k?.c;
			if (typeof kc !== "string" || kc === "vkCmdEndRenderPass" || kc === "vkCmdEndRenderPass2" || kc === "vkCmdEndRendering" || kc === "vkCmdNextSubpass" || kc === "vkCmdNextSubpass2") break;
			if (kc === "vkCmdBindDescriptorSets" && k.pipelineBindPoint !== 1) (k.descriptorSets || []).forEach((id: number, j: number) => (sets[(k.firstSet || 0) + j] = id ? this.c.objs.get(id) : undefined));
			else if (DRAWS.has(kc)) use();
		}
		this.aliasWrites = out.size ? out : undefined;
	}

	/** At a subpass's end, outside its last render pass: its occlusion queries' sums and what it wrote through views of another format. */
	finishSubpass(): void {
		this.endPass();
		this.sumParts();
		if (this.aliasWrites) for (const v of this.aliasWrites.keys()) this.aliasOut(v, 1);
		this.aliasWrites = undefined;
	}

	// --- render passes ---------------------------------------------------

	/**
	 * Begins the WebGPU render pass of the current subpass; `resume`: again
	 * after a framebuffer-fetch copy or a change of layer split it
	 * (feedbackCopies, toLayer), every attachment loaded; `cont`: an
	 * occlusion query goes on in it. Of a layered render pass, layer
	 * rp.layer: beginning at 0, the other layers are cleared first
	 * (otherLayers, which calls this for each).
	 */
	beginSubpass(resume = false, cont = false): void {
		const rp = this.rp!;
		const pass = rp.pass;
		const sp = pass.subpasses[rp.subpass];
		if (!sp) throw new Error(`no subpass ${rp.subpass}`);
		if (!resume) this.fbCopies.clear();
		if (!resume && !rp.layer && this.c.aliased) this.aliasSubpass(sp);
		const view = (a: number) => this.c.viewFor(this.c.get(rp.fb.views[a], "imageView"), "att", undefined, undefined, rp.layer);
		const first = (a: number) => pass.first.get(a) === rp.subpass;
		const last = (a: number) => pass.last.get(a) === rp.subpass;
		// a render area smaller than the attachments: load, then clear only the area with a draw
		const ar = rp.area;
		const partial = !!ar && ((ar.offset?.x || 0) > 0 || (ar.offset?.y || 0) > 0 || (ar.offset?.x || 0) + ar.extent.width < rp.width || (ar.offset?.y || 0) + ar.extent.height < rp.height);
		const clears: any[] = [];
		const load = (a: number, op: number) => (resume || !first(a) || op === 0 || partial ? "load" : "clear");
		// a subpass that may be split (feedbackCopies) keeps what its first part drew
		const split = sp.feedback?.size > 0;
		// a layered pass is drawn one layer at a time: every part keeps what it drew
		const layered = rp.layers > 1;
		const store = (a: number, op: number) => (split || layered || !last(a) || op !== 1 || partial ? "store" : "discard");
		if (layered && !resume && !rp.layer) this.otherLayers(sp);
		const colorAttachments = sp.colors.map((a: number, j: number) => {
			if (a === UNUSED) return null;
			const att = pass.atts[a];
			const ca: any = { view: view(a), loadOp: load(a, att.loadOp), storeOp: store(a, att.storeOp), clearValue: clearColorOf(rp.clear[a], att.tex) };
			const slice = this.attachmentSlice(rp.fb.views[a]);
			if (slice !== undefined) ca.depthSlice = slice + rp.layer;
			if (!resume && partial && first(a) && att.loadOp === 1) clears.push({ aspectMask: 1, colorAttachment: j, clearValue: rp.clear[a] });
			const r = sp.resolves[j];
			if (r !== undefined && r !== UNUSED) ca.resolveTarget = view(r);
			return ca;
		});
		const desc: any = { colorAttachments, label: "kwvk render pass" };
		// no attachments (Vulkan allows draws that only write storage): a
		// scratch colour target of the render area's size and the sample
		// count of the subpass's pipelines, never stored (vk-host.ts attachmentless)
		rp.noAttSamples = undefined;
		if (sp.depth === UNUSED && sp.colors.every((a: number) => a === UNUSED)) {
			const n = this.subpassSamples();
			rp.noAttSamples = n;
			desc.colorAttachments = [{ view: scratchTarget(this.c, rp.width, rp.height, n), loadOp: "clear", storeOp: "discard", clearValue: { r: 0, g: 0, b: 0, a: 0 } }];
		}
		if (sp.depth !== UNUSED) {
			const a = sp.depth;
			const att = pass.atts[a];
			const dc = depthClearOf(rp.clear[a]);
			const ds: any = { view: view(a) };
			let mask = 0;
			// a read-only aspect (subpassReadOnly) has no load or store op: one
			// the render pass clears at its first use is cleared by a pass of its own first
			let pre = 0;
			if (hasDepth(att.tex)) {
				if (sp.depthRO) {
					ds.depthReadOnly = true;
					if (!resume && first(a) && att.loadOp === 1) pre |= 2;
				} else {
					Object.assign(ds, { depthLoadOp: load(a, att.loadOp), depthStoreOp: store(a, att.storeOp), depthClearValue: dc.depth });
					if (att.loadOp === 1) mask |= 2;
				}
			}
			if (hasStencil(att.tex)) {
				if (sp.stencilRO) {
					ds.stencilReadOnly = true;
					if (!resume && first(a) && att.stencilLoadOp === 1) pre |= 4;
				} else {
					Object.assign(ds, { stencilLoadOp: load(a, att.stencilLoadOp), stencilStoreOp: store(a, att.stencilStoreOp), stencilClearValue: dc.stencil });
					if (att.stencilLoadOp === 1) mask |= 4;
				}
			}
			if (pre) {
				if (partial) throw new Error(`subpass ${rp.subpass}: a depth/stencil attachment in a read-only layout cleared over a partial render area is unsupported`);
				const pd: any = { view: view(a) };
				if (hasDepth(att.tex)) Object.assign(pd, { depthLoadOp: pre & 2 ? "clear" : "load", depthStoreOp: "store", depthClearValue: dc.depth });
				if (hasStencil(att.tex)) Object.assign(pd, { stencilLoadOp: pre & 4 ? "clear" : "load", stencilStoreOp: "store", stencilClearValue: dc.stencil });
				this.enc.beginRenderPass({ colorAttachments: [], depthStencilAttachment: pd, label: "kwvk read-only depth clear" }).end();
			}
			if (!resume && partial && first(a) && mask) clears.push({ aspectMask: mask, colorAttachment: 0, clearValue: rp.clear[a] });
			desc.depthStencilAttachment = ds;
		}
		// occlusion queries inside this pass: WebGPU wants their query set at the pass's start
		let queries = 0;
		const sets = new Set<any>();
		for (let i = this.index + 1; i < this.cmds.length; i++) {
			const k = this.cmds[i];
			const kc = k?.c;
			if (kc === "vkCmdEndRenderPass" || kc === "vkCmdEndRenderPass2" || kc === "vkCmdEndRendering" || kc === "vkCmdNextSubpass" || kc === "vkCmdNextSubpass2") break;
			if (kc === "vkCmdBeginQuery") {
				const p = this.c.objs.get(k.queryPool);
				if (p?.t !== "queryPool" || p.type !== 0) continue;
				queries++;
				if (!layered) sets.add(querySetOf(this.c, p, k.query | 0));
			}
		}
		this.parted = layered || sets.size > 1;
		if (sets.size === 1) desc.occlusionQuerySet = this.occlusionSet = [...sets][0];
		// a layered pass counts them in parts (queryPart): the one toLayer goes on with, and those that begin
		if (this.parted && (resume || !rp.layer) && queries + (cont ? 1 : 0)) desc.occlusionQuerySet = this.querySet(queries + (cont ? 1 : 0));
		// and so does a query begun outside the render pass: a part per WebGPU pass
		if (this.openQuery) desc.occlusionQuerySet = this.querySet(1);
		if (!resume && !rp.layer) {
			this.prepareFans();
			this.argsAside();
		}
		this.pass = this.enc.beginRenderPass(desc);
		this.passKind = "render";
		this.bound = { groups: [], vbs: [] };
		if (clears.length) this.clearAttachments({ attachments: clears, rects: [{ rect: ar }] }, !rp.layer);
		else this.applyDynamic();
		if (this.openQuery) this.queryPart(this.openQuery);
	}

	/** vkCmdBeginRendering (dynamic rendering): a one-subpass render pass made from the attachments. */
	beginRendering(k: any): void {
		const atts: any[] = [];
		const views: number[] = [];
		const clear: any[] = [];
		let width = 0;
		let height = 0;
		const add = (viewId: number, att: any, cv: any) => {
			const v = this.c.get(viewId, "imageView");
			const mip = v.range.baseMipLevel || 0;
			width = width || Math.max(1, v.image.width >> mip);
			height = height || Math.max(1, v.image.height >> mip);
			atts.push({ ...att, tex: v.tex, samples: v.image.samples });
			views.push(viewId);
			clear.push(cv);
			return atts.length - 1;
		};
		const colors: number[] = [];
		const resolves: number[] = [];
		for (const ca of k.colorAttachments || []) {
			if (!ca?.imageView) {
				colors.push(UNUSED);
				resolves.push(UNUSED);
				continue;
			}
			colors.push(add(ca.imageView, { loadOp: ca.loadOp ?? 0, storeOp: ca.storeOp ?? 0 }, ca.clearValue));
			resolves.push(ca.resolveMode && ca.resolveImageView ? add(ca.resolveImageView, { loadOp: 2, storeOp: 0 }, undefined) : UNUSED);
		}
		const da = k.depthAttachment?.imageView ? k.depthAttachment : undefined;
		const sa = k.stencilAttachment?.imageView ? k.stencilAttachment : undefined;
		let depth = UNUSED;
		if (da || sa) {
			const dv = { depthStencil: { depth: da?.clearValue?.depthStencil?.depth ?? 1, stencil: sa?.clearValue?.depthStencil?.stencil ?? 0 } };
			depth = add((da || sa).imageView, { loadOp: da ? da.loadOp ?? 0 : 0, storeOp: da ? da.storeOp ?? 0 : 0, stencilLoadOp: sa ? sa.loadOp ?? 0 : 0, stencilStoreOp: sa ? sa.storeOp ?? 0 : 0 }, dv);
		}
		if (k.viewMask) this.c.log("kwvk: vkCmdBeginRendering: multiview rendering is unsupported (layer 0 only)");
		// no attachments: the render area's size
		const ra = k.renderArea;
		if (!width && ra?.extent) width = Math.max(1, (ra.offset?.x || 0) + ra.extent.width);
		if (!height && ra?.extent) height = Math.max(1, (ra.offset?.y || 0) + ra.extent.height);
		const colorFormats = colors.map((a) => (a === UNUSED ? null : atts[a].tex));
		const depthFormat = depth === UNUSED ? null : atts[depth].tex;
		let samples = 1;
		for (const a of [...colors, depth]) if (a !== UNUSED) samples = atts[a].samples || 1;
		const sp: any = { colors, resolves, depth, colorFormats, depthFormat, samples };
		subpassReadOnly(sp, (da || sa)?.imageLayout);
		const all = new Map(atts.map((_, i) => [i, 0]));
		const pass = { atts, subpasses: [sp], first: all, last: all };
		const rp = { pass, fb: { views, width, height }, subpass: 0, clear, width, height, area: k.renderArea, layers: 1, layer: 0 };
		rp.layers = this.passLayers(views, k.viewMask ? 1 : k.layerCount || 1);
		this.rp = rp;
		this.beginSubpass();
	}

	applyDynamic(): void {
		if (this.passKind !== "render") return;
		const rp = this.rp!;
		if (this.viewport) {
			const v = this.viewport;
			let y = v.y;
			let h = v.height;
			if (h < 0) {
				// VK_KHR_maintenance1: the draw uses the vertex stage without the y flip (flushDraw)
				y += h;
				h = -h;
			}
			let mn = Math.min(1, Math.max(0, v.minDepth ?? 0));
			let mx = Math.min(1, Math.max(0, v.maxDepth ?? 1));
			if (mn > mx) [mn, mx] = [mx, mn];
			if (v.width > 0 && h > 0) this.pass.setViewport(v.x, y, v.width, h, mn, mx);
		}
		if (this.scissor) {
			const s = this.scissor;
			const x = Math.min(Math.max(0, s.offset?.x || 0), rp.width);
			const y = Math.min(Math.max(0, s.offset?.y || 0), rp.height);
			const w = Math.max(0, Math.min((s.offset?.x || 0) + s.extent.width, rp.width) - x);
			const h = Math.max(0, Math.min((s.offset?.y || 0) + s.extent.height, rp.height) - y);
			this.pass.setScissorRect(x, y, w, h);
		}
		if (this.blend) this.pass.setBlendConstant({ r: this.blend[0], g: this.blend[1], b: this.blend[2], a: this.blend[3] });
		this.pass.setStencilReference(this.stencilRef);
	}

	// --- draw-time state ---------------------------------------------------

	bindSets(pass: any, layout: any, st: { sets: any[]; dyn: number[][] }, over?: Map<number, Map<number, any>>): void {
		layout.sets.forEach((slot: any, s: number) => {
			const o = over?.get(s);
			const bg = st.sets[s] || !slot.entries.length ? this.c.bindGroup(st.sets[s], slot, o) : this.c.placeholderBindGroup(s, slot);
			const vk = st.dyn[s] || [];
			const offs = slot.dynIdx.map((i: number) => vk[i] ?? 0);
			const key = o ? `alias${this.nextId++}` : `${this.bgId(bg)}:${offs.join(",")}`;
			if (this.bound.groups[s] === key) return;
			this.bound.groups[s] = key;
			pass.setBindGroup(s, bg, offs);
		});
		if (layout.pushGroup >= 0) {
			if (this.pushOffVer !== this.pushVer) {
				this.pushOff = this.up.alloc(this.push, ALIGN);
				this.pushOffVer = this.pushVer;
			}
			if (this.bound.push !== this.pushOff || this.bound.groups[layout.pushGroup] !== "push") {
				pass.setBindGroup(layout.pushGroup, this.pushBG, [this.pushOff]);
				this.bound.push = this.pushOff;
				this.bound.groups[layout.pushGroup] = "push";
			}
		}
	}

	ids = new WeakMap<object, number>();
	nextId = 1;
	bgId(o: object): number {
		let id = this.ids.get(o);
		if (!id) this.ids.set(o, (id = this.nextId++));
		return id;
	}

	/** The draw's BaseVertex and BaseInstance (and DrawIndex, 0) for a shader that reads them: after the push constants (graphics/kwvk/naga/src/spirv.rs, draw_parameters). */
	drawParams(vertex: number, instance: number): void {
		const p = this.gfx.pipeline;
		if (!p?.usesBase) return;
		if (p.layout.pushGroup < 0 && (vertex || instance)) this.c.log("kwvk: draw: the shader reads BaseVertex/BaseInstance, which read 0: no bind group is left for them");
		const v = new DataView(this.push.buffer);
		if (v.getInt32(240, true) === vertex && v.getUint32(244, true) === instance) return;
		v.setInt32(240, vertex, true);
		v.setUint32(244, instance, true);
		this.pushVer++;
	}

	fan(): boolean {
		const p = this.gfx.pipeline;
		return !!p && (effectiveExt(p, this.ext).topology ?? p.topology) === 5;
	}

	/**
	 * The topology of triangles drawn as their edges (VK_POLYGON_MODE_LINE;
	 * WebGPU has none, the pipeline draws a line list: pipelineVariant):
	 * their vertices are indexed in pairs. 0: not so.
	 */
	wire(p = this.gfx.pipeline, ext = this.ext): number {
		if (p?.msg?.rasterizationState?.polygonMode !== 1) return 0;
		const topo = effectiveExt(p, ext).topology ?? p.topology;
		return topo >= 3 && topo <= 5 ? topo : 0;
	}

	activeQuery?: number;

	/**
	 * Copy `size` bytes at any byte offsets so that no byte outside the
	 * destination range changes: the source words go to a scratch buffer,
	 * then a compute pass rebuilds each destination word from them, keeping
	 * the bytes outside the range.
	 */
	byteScratch?: any;

	/**
	 * A helper pass's uniform parameters: in the upload buffer when the
	 * submit's scan counted them (scanSize: vkCmdCopyBuffer's byte copies),
	 * else in a buffer of their own (helpers the scan cannot foresee:
	 * misaligned bindings, fans), so they never take room a later command
	 * was counted for.
	 */
	params(words: Uint32Array, counted: boolean): { buf: any; offset: number; size: number } {
		const bytes = new Uint8Array(words.buffer, words.byteOffset, words.byteLength);
		if (counted) return { buf: this.up.buf, offset: this.up.alloc(bytes, ALIGN), size: bytes.length };
		const buf = this.dev.createBuffer({ size: alignUp(bytes.length, 16), usage: BU.UNIFORM, mappedAtCreation: true, label: "kwvk helper parameters" });
		new Uint8Array(buf.getMappedRange()).set(bytes);
		buf.unmap();
		this.scratch.push(buf);
		return { buf, offset: 0, size: bytes.length };
	}

	byteCopy(src: any, so: number, dst: any, dO: number, size: number, counted = true): void {
		if (!size) return;
		const a0 = alignDown(so, 4);
		const a1 = Math.min(alignUp(so + size, 4), src.size);
		// one scratch per submit, reused: the encoder runs the copies and passes in order
		const need = Math.max(256, alignUp(a1 - a0, 4));
		if (!this.byteScratch || this.byteScratch.size < need) {
			this.byteScratch = this.dev.createBuffer({ size: need, usage: BU.STORAGE | BU.COPY_DST, label: "kwvk byte copy" });
			this.scratch.push(this.byteScratch);
		}
		const scratch = this.byteScratch;
		this.enc.copyBufferToBuffer(src, a0, scratch, 0, a1 - a0);
		const h = byteCopyPipeline(this.c);
		const pb = this.params(new Uint32Array([so - a0, dO, size, 0]), counted);
		const bg = this.dev.createBindGroup({
			layout: h.bgl,
			entries: [
				{ binding: 0, resource: { buffer: scratch } },
				{ binding: 1, resource: { buffer: dst } },
				{ binding: 2, resource: { buffer: pb.buf, offset: pb.offset, size: pb.size } },
			],
		});
		const words = Math.ceil((dO + size) / 4) - Math.floor(dO / 4);
		const pass = this.enc.beginComputePass({ label: "kwvk byte copy" });
		pass.setPipeline(h.pipeline);
		pass.setBindGroup(0, bg);
		pass.dispatchWorkgroups(Math.ceil(words / 64));
		pass.end();
	}

	/** A query that reads as zero: its result is cleared and it counts as available. */
	touchAvail(p: any, q: number): void {
		p.avail[q] = 1;
	}

	/** A query the query set holds a value of (resolved when it is read: resolveQueries); seq is the order of writes. */
	touch(p: any, q: number): void {
		p.written[q] = 1;
		p.seq[q] = ++p.clock;
		p.avail[q] = 1;
	}

	queryPool(k: any): { p: any; q: number } {
		const p = this.c.get(k.queryPool, "queryPool");
		const q = k.query | 0;
		if (q < 0 || q >= p.count) throw new Error(`query ${k.query} out of range`);
		return { p, q };
	}

	/** this pass's indexed triangle fans rewritten as lists (prepareFans), by command index */
	fanLists = new Map<number, { ib: any; buf: any; offset: number; count: number }>();

	/**
	 * Indexed triangle fans, which WebGPU has not, drawn as the lists they
	 * describe. Before a render pass begins (a compute pass cannot run inside
	 * one), its indexed fan draws are found by replaying the pass's pipeline,
	 * topology and index buffer binds, and a compute pass rewrites each
	 * draw's indices as (fan's first, previous, current) triples, a
	 * primitive restart (when the pipeline enables it) starting a new fan
	 * and the triangles it saves left degenerate. The draw then reads those
	 * (vkCmdDrawIndexed); the index data is what the draw sees, as no
	 * transfer runs inside a render pass. Indexed triangles drawn as lines
	 * (wire) become a list of their edges the same way (wirePipeline).
	 */
	/** indirect draws of the current subpass whose records are read from copies (argsAside), by command index */
	drawArgs = new Map<number, { buf: any; off: number }>();

	/**
	 * A render pass is one usage scope in WebGPU: a buffer that holds
	 * indirect draw records and is bound writable to any draw of the pass
	 * is refused, where Vulkan allows it. The records of every indirect
	 * draw of the subpass whose buffer has storage usage are copied before
	 * the pass begins (records the pass itself writes are not seen, as a
	 * Vulkan pass without a barrier inside it may not see them either).
	 */
	argsAside(): void {
		this.drawArgs.clear();
		this.drawBases.clear();
		// the push constants and pipeline as the subpass's commands set them, for the records' bases (drawBases)
		let p = this.gfx.pipeline;
		const push = this.push.slice();
		const bases: { i: number; group: number; at: number[]; push: Uint8Array }[] = [];
		const jobs: { i: number; buf: any; off: number; size: number }[] = [];
		for (let i = this.index + 1; i < this.cmds.length; i++) {
			const k = this.cmds[i];
			const kc = k?.c;
			if (typeof kc !== "string" || kc === "vkCmdEndRenderPass" || kc === "vkCmdEndRenderPass2" || kc === "vkCmdEndRendering" || kc === "vkCmdNextSubpass" || kc === "vkCmdNextSubpass2") break;
			if (kc === "vkCmdBindPipeline") {
				const o = this.c.objs.get(k.pipeline);
				if (o?.t === "pipeline" && o.kind !== "compute") p = o;
			} else if (kc === "vkCmdPushConstants" && (k.offset || 0) + (k.values?.length || 0) <= 256) push.set(k.values || [], k.offset || 0);
			if (kc !== "vkCmdDrawIndirect" && kc !== "vkCmdDrawIndexedIndirect") continue;
			const b = this.c.objs.get(k.buffer);
			if (b?.t !== "buffer" || !b.buf || !(b.buf.usage & BU.STORAGE)) continue;
			const r = indirectRecords(k, b.size);
			if (!r.n || (k.offset || 0) % 4) continue;
			const size = alignUp((r.n - 1) * r.stride + r.rec, 4);
			// BaseVertex (firstVertex) and BaseInstance: the record's last two words but DrawIndex
			if (p?.usesBase && p.layout.pushGroup >= 0) bases.push({ i, group: jobs.length, at: Array.from({ length: r.n }, (_, j) => j * r.stride + r.rec - 8), push: push.slice() });
			jobs.push({ i, buf: b.buf, off: k.offset || 0, size });
		}
		if (!jobs.length) return;
		let total = 0;
		const at = jobs.map((j) => {
			const o = total;
			total += alignUp(j.size, 4);
			return o;
		});
		const out = this.dev.createBuffer({ size: Math.max(16, total), usage: BU.INDIRECT | BU.COPY_SRC | BU.COPY_DST, label: "kwvk indirect records" });
		this.scratch.push(out);
		jobs.forEach((j, n) => {
			this.enc.copyBufferToBuffer(j.buf, j.off, out, at[n]!, j.size);
			this.drawArgs.set(j.i, { buf: out, off: at[n]! });
		});
		this.c.stats.indirectCopies += jobs.length;
		const n = bases.reduce((s, x) => s + x.at.length, 0);
		if (!n) return;
		// a push constant block per record, the two words copied into it from the records' copy
		const buf = this.dev.createBuffer({ size: n * ALIGN, usage: BU.UNIFORM | BU.COPY_DST, mappedAtCreation: true, label: "kwvk indirect draw parameters" });
		this.scratch.push(buf);
		const map = new Uint8Array(buf.getMappedRange());
		let o = 0;
		const copies: [number, number][] = [];
		const bg = this.dev.createBindGroup({ layout: this.c.pushBGL, entries: [{ binding: 0, resource: { buffer: buf, offset: 0, size: 256 } }] });
		for (const x of bases) {
			this.drawBases.set(x.i, { bg, off: o });
			x.at.forEach((r, j) => {
				map.set(x.push, o);
				new DataView(map.buffer, map.byteOffset).setUint32(o + 248, j, true);
				copies.push([at[x.group]! + r, o + 240]);
				o += ALIGN;
			});
		}
		buf.unmap();
		for (const [from, to] of copies) this.enc.copyBufferToBuffer(out, from, buf, to, 8);
	}
	/** indirect draws of the subpass whose shaders read BaseVertex or BaseInstance: their records' push constant blocks (argsAside), by command index */
	drawBases = new Map<number, { bg: any; off: number }>();

	prepareFans(): void {
		this.fanLists.clear();
		let p = this.gfx.pipeline;
		let ext = this.ext;
		let ib = this.ib;
		const jobs: { i: number; ib: any; first: number; count: number; restart: boolean; wire: number; out: number }[] = [];
		for (let i = this.index + 1; i < this.cmds.length; i++) {
			const k = this.cmds[i];
			const kc = k?.c;
			if (typeof kc !== "string" || kc === "vkCmdEndRenderPass" || kc === "vkCmdEndRenderPass2" || kc === "vkCmdEndRendering" || kc === "vkCmdNextSubpass" || kc === "vkCmdNextSubpass2") break;
			if (kc === "vkCmdBindPipeline") {
				const o = this.c.objs.get(k.pipeline);
				if (o?.t === "pipeline" && o.kind !== "compute") p = o;
			} else if (kc === "vkCmdSetPrimitiveTopology") ext = { ...ext, topology: k.primitiveTopology };
			else if (kc === "vkCmdBindIndexBuffer") {
				const b = this.c.objs.get(k.buffer);
				ib = b?.t === "buffer" && (k.indexType === 0 || k.indexType === 1) ? { buf: b.buf, offset: k.offset || 0, format: k.indexType === 0 ? "uint16" : "uint32" } : undefined;
			} else if (kc === "vkCmdDrawIndexed" && p && ib && ((effectiveExt(p, ext).topology ?? p.topology) === 5 || this.wire(p, ext))) {
				const wire = this.wire(p, ext);
				const count = k.indexCount;
				const first = k.firstIndex || 0;
				if (!(Number.isInteger(count) && count >= 3 && count <= 1 << 24 && Number.isInteger(first) && first >= 0)) continue;
				jobs.push({ i, ib, first, count, restart: !!p.msg?.inputAssemblyState?.primitiveRestartEnable, wire, out: wire ? 6 * triangles(wire, count) : 3 * (count - 2) });
			}
		}
		if (!jobs.length) return;
		let total = 0;
		const at = jobs.map((j) => {
			const o = total;
			total += alignUp(j.out * 4, ALIGN);
			return o;
		});
		const out = this.dev.createBuffer({ size: total, usage: BU.INDEX | BU.STORAGE, label: "kwvk fan lists" });
		this.scratch.push(out);
		const pass = this.enc.beginComputePass({ label: "kwvk fan lists" });
		jobs.forEach((j, n) => {
			const h = j.wire ? wirePipeline(this.c) : fanPipeline(this.c);
			pass.setPipeline(h.pipeline);
			const isz = j.ib.format === "uint16" ? 2 : 4;
			const start = j.ib.offset + j.first * isz;
			// the indices as a storage binding at a 256-byte aligned offset, clamped to the buffer (indices past it read 0)
			const base = alignDown(start, ALIGN);
			const size = Math.min(alignUp(start - base + j.count * isz, 4), j.ib.buf.size - base);
			if (!(size > 0)) return;
			const pb = this.params(new Uint32Array([start - base, j.count, isz, j.restart ? 1 : 0, size >> 2, j.wire, j.out / 6, 0]), false);
			const bg = this.dev.createBindGroup({
				layout: h.bgl,
				entries: [
					{ binding: 0, resource: { buffer: j.ib.buf, offset: base, size } },
					{ binding: 1, resource: { buffer: out, offset: at[n], size: j.out * 4 } },
					{ binding: 2, resource: { buffer: pb.buf, offset: pb.offset, size: pb.size } },
				],
			});
			pass.setBindGroup(0, bg);
			const groups = j.wire ? Math.ceil(j.out / 6 / 64) : 1;
			pass.dispatchWorkgroups(Math.min(groups, 1024), Math.ceil(groups / 1024));
			this.fanLists.set(j.i, { ib: j.ib, buf: out, offset: at[n]!, count: j.out });
		});
		pass.end();
	}

	/** A list index buffer for a fan of n vertices (relative indices; the draw's base vertex is the fan's first). */
	fanIndices(n: number): { buf: any; offset: number; format: string } {
		const c = this.c;
		const tris = Math.max(0, n - 2);
		if (!c.fanIndex || c.fanIndex.count < tris) {
			const count = Math.max(1024, 1 << Math.ceil(Math.log2(tris || 1)));
			const buf = this.dev.createBuffer({ size: count * 12, usage: BU.INDEX, mappedAtCreation: true, label: "kwvk fan indices" });
			const a = new Uint32Array(buf.getMappedRange());
			for (let i = 0; i < count; i++) a.set([0, i + 1, i + 2], i * 3);
			buf.unmap();
			c.fanIndex = { buf, count };
		}
		return { buf: c.fanIndex.buf, offset: 0, format: "uint32" };
	}

	/** An index buffer of the edges of n vertices' triangles, for the topology `wire`. */
	wireIndices(wire: number, n: number): { buf: any; offset: number; format: string } {
		const m: Map<number, { buf: any; count: number }> = (this.c.r.wireIndex ||= new Map());
		const tris = triangles(wire, n);
		let h = m.get(wire);
		if (!h || h.count < tris) {
			const count = Math.max(1024, 1 << Math.ceil(Math.log2(tris || 1)));
			const buf = this.dev.createBuffer({ size: count * 24, usage: BU.INDEX, mappedAtCreation: true, label: "kwvk wireframe indices" });
			const a = new Uint32Array(buf.getMappedRange());
			for (let i = 0; i < count; i++) {
				const [x, y, z] = wire === 3 ? [3 * i, 3 * i + 1, 3 * i + 2] : wire === 4 ? [i, i + 1, i + 2] : [0, i + 1, i + 2];
				a.set([x!, y!, y!, z!, z!, x!], 6 * i);
			}
			buf.unmap();
			m.set(wire, (h = { buf, count }));
		}
		return { buf: h.buf, offset: 0, format: "uint32" };
	}

	/** How many elements of a vertex binding its buffer holds (Infinity: a stride of 0, or no attributes). */
	elements(b: any): number {
		const vb = this.vbs.get(b.binding);
		if (!vb || !b.last) return Infinity;
		const stride = (this.gfx.pipeline.dynamic.has(1000267005) ? this.ext.strides?.[b.binding] : undefined) ?? b.desc.arrayStride;
		const room = vb.buf.size - vb.offset - b.last;
		return room < 0 ? 0 : stride ? Math.floor(room / stride) + 1 : Infinity;
	}

	/**
	 * Whether a draw of n vertices from `first` reads past the end of a vertex
	 * buffer: robustBufferAccess, which D3D11 programs count on, reads zeros
	 * there, but WebGPU refuses the draw. It has no such check on an indexed
	 * draw's vertices, whose reads the device bounds: drawn as one.
	 */
	shortVertices(n: number, first: number): boolean {
		for (const b of this.gfx.pipeline?.buffers || []) if (b.desc.stepMode === "vertex" && first + n > this.elements(b)) return true;
		return false;
	}

	/** A draw's instance count, without the instances past the end of an instance buffer (WebGPU refuses such a draw). */
	instances(k: any): number {
		let n = k.instanceCount ?? 1;
		for (const b of this.gfx.pipeline?.buffers || []) {
			if (b.desc.stepMode !== "instance") continue;
			const have = Math.max(0, this.elements(b) - (k.firstInstance || 0));
			if (n <= have) continue;
			this.c.log(`kwvk: ${k.c}: more instances than an instance buffer holds: only those are drawn (logged once)`);
			n = have;
		}
		return n;
	}

	/** An indexed draw's index count, without the indices past the end of the buffer (index 0 for robustBufferAccess; WebGPU refuses the draw). */
	indices(k: any): number {
		const ib = this.ib!;
		const have = Math.max(0, Math.floor((ib.buf.size - ib.offset) / (ib.format === "uint16" ? 2 : 4)) - (k.firstIndex || 0));
		if (k.indexCount <= have) return k.indexCount;
		this.c.log(`kwvk: ${k.c}: more indices than the index buffer holds: only those are drawn (logged once)`);
		return have;
	}

	/** An index buffer of 0, 1, 2, ... n - 1 at least. */
	plainIndices(n: number): { buf: any; offset: number; format: string } {
		const c = this.c;
		if (!c.plainIndex || c.plainIndex.count < n) {
			const count = Math.max(1024, 1 << Math.ceil(Math.log2(n || 1)));
			const buf = this.dev.createBuffer({ size: count * 4, usage: BU.INDEX, mappedAtCreation: true, label: "kwvk plain indices" });
			const a = new Uint32Array(buf.getMappedRange());
			for (let i = 0; i < count; i++) a[i] = i;
			buf.unmap();
			c.plainIndex = { buf, count };
		}
		return { buf: c.plainIndex.buf, offset: 0, format: "uint32" };
	}

	/** An indexed or indirect draw of points: not as quads (drawPoints), so one pixel each. */
	pointsPixels(): void {
		const p = this.gfx.pipeline;
		if (p?.pointSize && (effectiveExt(p, this.ext).topology ?? p.topology) === 0) this.c.log("kwvk: an indexed or indirect draw of points: one pixel each, whatever gl_PointSize is (logged once)");
	}

	/** the draw flushDraw sets up is of points as quads: the viewport's size, and which instance it draws */
	pointDraw?: { size: [number, number]; instance: number };

	/**
	 * A draw of points whose vertex stage writes their size, as quads
	 * (vk-points.ts): each point an instance of a strip of four vertices,
	 * the vertex buffers stepped per instance, the draw's own instances one
	 * draw each with the per-instance buffers at that instance's element.
	 * False: not such a draw.
	 */
	drawPoints(k: any): boolean {
		const p = this.gfx.pipeline;
		if (!p?.pointSize || (effectiveExt(p, this.ext).topology ?? p.topology) !== 0) return false;
		const vp = this.viewport;
		const size: [number, number] = [Math.max(1, Math.abs(vp?.width ?? this.rp!.width)), Math.max(1, Math.abs(vp?.height ?? this.rp!.height))];
		const first = k.firstVertex || 0;
		let n = k.vertexCount;
		for (const b of p.buffers) if (b.desc.stepMode === "vertex") n = Math.min(n, this.elements(b) - first);
		if (n < k.vertexCount) this.c.log(`kwvk: ${k.c}: more points than a vertex buffer holds: only those are drawn (logged once)`);
		if (n <= 0) return true;
		const instances = this.instances(k);
		for (let i = 0; i < instances; i++) {
			const instance = (k.firstInstance || 0) + i;
			this.pointDraw = { size, instance };
			try {
				if (this.flushDraw(false)) this.pass.draw(4, n, 4 * instance, first);
			} finally {
				this.pointDraw = undefined;
			}
		}
		return true;
	}

	flushDraw(indexed: boolean, ibOverride?: { buf: any; offset: number; format: string }): boolean {
		if (this.passKind !== "render") throw new Error("draw outside a render pass");
		const p0 = this.gfx.pipeline;
		if (!p0) throw new Error("no graphics pipeline bound");
		this.c.stats.draws++;
		const nas = this.rp?.noAttSamples;
		if (nas && (p0.msg.multisampleState?.rasterizationSamples || 1) !== nas) throw new Error(`subpass ${this.rp!.subpass} has no attachments and pipelines of ${nas} and ${p0.msg.multisampleState?.rasterizationSamples || 1} samples draw in it: unsupported`);
		const ib = ibOverride || this.ib;
		// back-to-back draws with no other command between them reuse the last variant lookup
		const memo = `${this.stateVer}|${indexed}|${!!ibOverride}|${this.pointDraw?.size}`;
		let v: any;
		let refined: any;
		let p = p0;
		if (this.drawMemo?.key === memo) ({ v, refined, p } = this.drawMemo);
		else {
			const sp = this.rp!.pass.subpasses[this.rp!.subpass];
			const dyn: any = {};
			if (this.bias) dyn.bias = this.bias;
			if (this.readMask !== undefined) dyn.readMask = this.readMask;
			if (this.writeMask !== undefined) dyn.writeMask = this.writeMask;
			if (this.viewport && this.viewport.height < 0) dyn.noFlip = true;
			dyn.ext = this.ext;
			if (this.rp!.layer) dyn.layer = this.rp!.layer;
			if (this.pointDraw) dyn.points = this.pointDraw.size;
			p = this.c.storageVariant(p0, this.gfx.sets);
			refined = this.c.refine(p.layout, this.gfx.sets);
			v = pipelineVariant(this.c, p, sp, dyn, indexed ? ib?.format : undefined, refined);
			this.drawMemo = { key: memo, v, refined, p };
		}
		const sp = this.rp!.pass.subpasses[this.rp!.subpass];
		// may end the pass, copy and begin it again: before anything is set on it
		const over = sp.feedback?.size ? this.feedbackCopies(sp, refined || p.layout) : undefined;
		if (this.bound.pipe !== v) {
			this.pass.setPipeline(v);
			this.bound.pipe = v;
			this.bound.groups = [];
			this.bound.push = undefined;
		}
		this.bindSets(this.pass, refined || p.layout, this.gfx, over);
		// a vertex or index buffer the draw also binds writable: one usage scope in WebGPU, which a render pass cannot copy aside
		if ((refined || p.layout).writable !== false) {
			const lay = refined || p.layout;
			lay.writable ??= lay.sets.some((slot: any) => slot.entries.some((e: any) => e.buffer?.type === "storage"));
			if (lay.writable) {
				for (const b of p.buffers) {
					const vb = this.vbs.get(b.binding);
					if (vb && this.bindsWritable(lay, this.gfx, vb.buf)) throw new Error(`a draw reads vertex binding ${b.binding} from a buffer it also binds as writable storage: unsupported`);
				}
				const ib0 = ibOverride || this.ib;
				if (indexed && ib0 && this.bindsWritable(lay, this.gfx, ib0.buf)) throw new Error("a draw reads its indices from a buffer it also binds as writable storage: unsupported");
			}
		}
		// the draw may write what a later draw reads
		if (sp.feedback?.size) for (const f of this.fbCopies.values()) f.dirty = true;
		p.buffers.forEach((b: any, slot: number) => {
			const vb = this.vbs.get(b.binding);
			if (!vb) throw new Error(`vertex binding ${b.binding} not bound`);
			if (this.pointDraw && b.desc.stepMode === "instance") {
				const stride = (p.dynamic.has(1000267005) ? this.ext.strides?.[b.binding] : undefined) ?? b.desc.arrayStride;
				this.bound.vbs[slot] = undefined;
				this.pass.setVertexBuffer(slot, vb.buf, vb.offset + this.pointDraw.instance * stride);
				return;
			}
			if (this.bound.vbs[slot] === vb) return;
			this.bound.vbs[slot] = vb;
			this.pass.setVertexBuffer(slot, vb.buf, vb.offset);
		});
		if (indexed) {
			if (!ib) throw new Error("no index buffer bound");
			const key = `${this.bgId(ib.buf)}:${ib.offset}:${ib.format}`;
			if (this.bound.ib !== key) {
				this.pass.setIndexBuffer(ib.buf, ib.format, ib.offset);
				this.bound.ib = key;
			}
		}
		return true;
	}

	/** copies of attachments the current subpass reads while writing them, by attachment */
	fbCopies = new Map<number, { tex: any; dirty: boolean; img: any; mip: number; layer: number; w: number; h: number; views: Map<number, any> }>();

	/**
	 * Framebuffer fetch: an input attachment that the subpass also writes
	 * (a colour attachment, or a depth/stencil aspect not in a read-only
	 * layout) is a feedback loop WebGPU refuses. A draw whose pipeline reads
	 * one through an input attachment descriptor reads a copy instead: when
	 * the attachment may have changed since the last copy (a draw or clear
	 * since), the render pass ends, the attachment's subresource is copied
	 * to a texture of the subpass's own, and the pass begins again loading
	 * every attachment. Returns the bind group overrides (set, WGSL binding)
	 * for the draw, or undefined when the pipeline reads none of them.
	 */
	feedbackCopies(sp: any, layout: any): Map<number, Map<number, any>> | undefined {
		const rp = this.rp!;
		let over: Map<number, Map<number, any>> | undefined;
		let split = false;
		layout.sets.forEach((slot: any, s: number) => {
			const set = this.gfx.sets[s];
			if (!set) return;
			for (const e of slot.entries) {
				if (!e.texture) continue;
				const [vkb, el] = slot.src?.get(e.binding) || [e.binding >> 1, 0];
				const d = set.desc.get(dkey(vkb, el));
				if (d?.type !== DT.INPUT_ATTACHMENT || !d.imageView) continue;
				const v = this.c.objs.get(d.imageView);
				if (v?.t !== "imageView") continue;
				const mip = v.range.baseMipLevel || 0;
				const layer = v.range.baseArrayLayer || 0;
				for (const a of sp.feedback) {
					if (rp.layers > 1) throw new Error(`subpass ${rp.subpass}: a draw reads attachment ${a} as an input attachment while the subpass writes it, in a layered render pass: unsupported`);
					const av = this.c.get(rp.fb.views[a], "imageView");
					if (av.image !== v.image || (av.range.baseMipLevel || 0) !== mip || (av.range.baseArrayLayer || 0) !== layer) continue;
					let f = this.fbCopies.get(a);
					if (!f) {
						const img = v.image;
						const why = av.alias || v.alias ? "a view of another format than the image's is used" : img.is3D ? "it is a 3D image" : feedbackUnsupported(img.format, img.samples);
						if (why) throw new Error(`subpass ${rp.subpass}: a draw reads attachment ${a} as an input attachment while the subpass writes it, and ${why}: unsupported`);
						const w = Math.max(1, img.width >> mip);
						const h = Math.max(1, img.height >> mip);
						const twin = srgbTwin(img.format);
						const tex = this.dev.createTexture({ label: `kwvk framebuffer fetch copy ${a}`, size: [w, h, 1], format: img.format, usage: TU.TEXTURE_BINDING | TU.COPY_DST, ...(twin ? { viewFormats: [twin] } : {}) });
						this.scratch.push(tex);
						f = { tex, dirty: true, img, mip, layer, w, h, views: new Map() };
						this.fbCopies.set(a, f);
					}
					if (f.dirty) {
						if (this.activeQuery !== undefined && !this.openQuery) throw new Error(`subpass ${rp.subpass}: a draw reads attachment ${a} as an input attachment while the subpass writes it, inside an occlusion query: unsupported`);
						if (this.passKind === "render") this.endPass();
						this.enc.copyTextureToTexture({ texture: f.img.tex, mipLevel: f.mip, origin: { x: 0, y: 0, z: f.layer } }, { texture: f.tex }, [f.w, f.h, 1]);
						f.dirty = false;
						split = true;
						this.c.stats.feedbackCopies++;
					}
					// the descriptor's view (format, aspect) over the copy
					let cv = f.views.get(d.imageView);
					if (!cv) {
						const fake = { ...v, image: { ...f.img, tex: f.tex, mipLevels: 1, layers: 1, is3D: false }, range: { ...v.range, baseMipLevel: 0, baseArrayLayer: 0, levelCount: 1, layerCount: 1 }, cache: new Map() };
						cv = this.c.viewFor(fake, "bind", e.texture.sampleType, e.texture.viewDimension);
						f.views.set(d.imageView, cv);
					}
					if (!over) over = new Map();
					let m = over.get(s);
					if (!m) over.set(s, (m = new Map()));
					m.set(e.binding, { view: cv });
				}
			}
		});
		if (split) this.beginSubpass(true);
		return over;
	}

	computePass(): any {
		if (this.passKind === "compute") return this.pass;
		if (this.passKind === "render") throw new Error("dispatch inside a render pass");
		this.pass = this.enc.beginComputePass({ label: "kwvk compute" });
		this.passKind = "compute";
		this.bound = { groups: [], vbs: [] };
		return this.pass;
	}

	/** the indirect arguments of the dispatch flushDispatch set up: the app's, or their copy (argsAside) */
	indirect?: { buf: any; off: number };
	indirectScratch?: any;

	flushDispatch(ind?: { buf: any; off: number }): any {
		let p = this.comp.pipeline;
		if (!p) throw new Error("no compute pipeline bound");
		this.c.stats.dispatches++;
		p = this.c.storageVariant(p, this.comp.sets);
		const refined = this.c.refine(p.layout, this.comp.sets);
		if (this.c.aliased)
			for (const set of this.comp.sets)
				if (set) for (const [v] of this.setViews(set)) if (v.image.gens) this.aliasIn(v);
		// copies aside (outside the pass) before the pass and pipeline are set
		this.imageWordsIn(refined || p.layout, this.comp);
		const over = this.aliasFix(refined || p.layout, this.comp);
		// WebGPU refuses a buffer used for the indirect arguments and bound
		// writable in one dispatch (Vulkan allows it: UE 5.0 reads the
		// arguments its pass also writes elsewhere in the buffer): the
		// arguments are read from a copy made just before
		if (ind) {
			this.indirect = ind;
			if (this.bindsWritable(refined || p.layout, this.comp, ind.buf)) {
				if (this.passKind === "compute") this.endPass();
				if (!this.indirectScratch) {
					this.indirectScratch = this.dev.createBuffer({ size: 16, usage: BU.INDIRECT | BU.COPY_DST, label: "kwvk indirect arguments" });
					this.scratch.push(this.indirectScratch);
				}
				this.enc.copyBufferToBuffer(ind.buf, ind.off, this.indirectScratch, 0, 12);
				this.indirect = { buf: this.indirectScratch, off: 0 };
				this.c.stats.indirectCopies++;
			}
		}
		const pass = this.computePass();
		const gpu = computeVariant(this.c, p, refined);
		if (this.bound.pipe !== gpu) {
			pass.setPipeline(gpu);
			this.bound.pipe = gpu;
			this.bound.groups = [];
			this.bound.push = undefined;
		}
		this.bindSets(pass, refined || p.layout, this.comp, over);
		return pass;
	}

	/** Whether the sets bound for `layout` bind GPU buffer `buf` as writable storage (a storage or storage texel buffer). */
	bindsWritable(layout: any, st: { sets: any[]; dyn: number[][] }, buf: any): boolean {
		return layout.sets.some((slot: any, s: number) => {
			const set = st.sets[s];
			if (!set) return false;
			return slot.entries.some((e: any) => {
				if (e.buffer?.type !== "storage" || e.kwTexel === "params" || e.kwImg) return false;
				const [vkb, el] = slot.src?.get(e.binding) || [e.binding >> 1, 0];
				const d = set.desc.get(dkey(vkb, el));
				return !!d?.buffer && this.c.objs.get(d.buffer)?.buf === buf;
			});
		});
	}

	/** alias copies of this submit by index within a dispatch (destroyed with the submit's scratch) */
	aliasScratch: any[] = [];
	/** scratch copies of writable bindings to copy back after the dispatch (copyBack) */
	backs: { sc: any; buf: any; off: number; size: number }[] = [];
	/**
	 * WebGPU refuses a buffer range bound writable twice (or read-only and
	 * writable) in one dispatch; Vulkan allows it (ggml-vulkan's in-place
	 * ops bind src and dst to one range). A binding that is read-only in the
	 * app's shader and overlaps another binding of the same buffer is read
	 * from a scratch copy made just before the dispatch. So is a binding a
	 * pipeline keeps "read-only-storage" (vk-host.ts readOnlyRetry) whose
	 * buffer the dispatch also binds writable anywhere (one usage scope).
	 * A binding at an offset that is not a multiple of the device's
	 * min{Storage,Uniform}BufferOffsetAlignment (ggml-vulkan's matmul binds
	 * a tensor view where it lies, 4480, with 256 reported: invalid in
	 * Vulkan, but drivers that report less take it) is bound as a scratch
	 * copy at offset 0 too, and copied back after the dispatch when the
	 * shader may write it (copyBack).
	 */
	aliasFix(layout: any, st: { sets: any[]; dyn: number[][] }): Map<number, Map<number, any>> | undefined {
		const ents: any[] = [];
		const lim = this.dev.limits || {};
		layout.sets.forEach((slot: any, s: number) => {
			const set = st.sets[s];
			if (!set) return;
			for (const e of slot.entries) {
				// a texel buffer's parameters are the host's own buffer, never the app's
				if (!e.buffer || e.kwTexel === "params") continue;
				const uniform = e.buffer.type === "uniform";
				const [vkb, el] = slot.src.get(e.binding) || [e.binding >> 1, 0];
				const d = set.desc.get(dkey(vkb, el));
				if (!d) continue;
				const b = this.c.objs.get(d.buffer);
				if (!b?.buf) continue;
				// dynamic offsets: only as the writable buffer a kept read-only binding meets
				if (e.buffer.hasDynamicOffset) {
					if (e.buffer.type === "storage") ents.push({ s, binding: e.binding, dyn: true, w: true, buf: b.buf });
					continue;
				}
				const mis = d.offset % ((uniform ? lim.minUniformBufferOffsetAlignment : lim.minStorageBufferOffsetAlignment) || 256) !== 0;
				if (uniform && !mis) continue;
				const range = Math.min(isWhole(d.range) ? b.size - d.offset : d.range, b.size - d.offset);
				const size = Math.min(alignUp(range, uniform ? 16 : 4), b.buf.size - d.offset);
				ents.push({ s, binding: e.binding, ro: !!e.kwRO, kept: e.buffer.type === "read-only-storage", w: e.buffer.type === "storage", mis, uniform, buf: b.buf, off: d.offset, size, range });
			}
		});
		let over: Map<number, Map<number, any>> | undefined;
		let n = 0;
		for (const a of ents) {
			if (!a.ro && !a.kept && !a.mis) continue;
			const clash =
				a.mis ||
				(a.kept
					? ents.some((x) => x.w && x.buf === a.buf)
					: ents.some((x) => x !== a && !x.dyn && x.buf === a.buf && x.off < a.off + a.size && a.off < x.off + x.size));
			if (!clash) continue;
			if (!(a.size > 0)) throw new Error(`buffer binding at offset ${a.off} past the end of its buffer`);
			if (this.passKind === "compute") this.endPass();
			// the binding's size in whole words (16 bytes for a uniform)
			const bsize = alignUp(a.size, a.uniform ? 16 : 4);
			let sc = this.aliasScratch[n];
			if (!sc || sc.size < bsize) {
				sc = this.dev.createBuffer({ size: Math.max(bsize, 256), usage: BU.STORAGE | BU.UNIFORM | BU.COPY_SRC | BU.COPY_DST, label: "kwvk alias scratch" });
				this.aliasScratch[n] = sc;
				this.scratch.push(sc); // destroyed when the submit is done
			}
			n++;
			// a binding off a word boundary (only a misaligned one can be) goes by bytes
			if (a.off % 4) this.byteCopy(a.buf, a.off, sc, 0, a.size, false);
			else this.enc.copyBufferToBuffer(a.buf, a.off, sc, 0, a.size);
			// back: the app's range exactly
			if (a.mis && a.w && a.range > 0) this.backs.push({ sc, buf: a.buf, off: a.off, size: a.range });
			((over ||= new Map()).get(a.s) || over.set(a.s, new Map()).get(a.s)!).set(a.binding, { buf: sc, size: bsize });
		}
		if (over) this.bound.groups = [];
		return over;
	}

	/** image atomics' words to copy back into their images after the dispatch (imageWordsIn) */
	imageBacks: any[] = [];
	/**
	 * Image atomics (graphics/kwvk/naga/src/imgatom.rs): a compute pipeline's storage
	 * image the shader uses with atomics is bound as the words of the view's
	 * subresource (vk-host.ts imageWords), copied from the image just before
	 * the dispatch and back into it after (copyBack), indirect dispatches
	 * too. Another binding of the dispatch may read the image (sampled or
	 * read-only storage: it sees the image as it was before the dispatch);
	 * one that may write it would lose its writes to the copy back, and two
	 * different subresource ranges of the image overlapping would not see
	 * each other: both refused, named (the submit fails).
	 */
	imageWordsIn(layout: any, st: { sets: any[]; dyn: number[][] }): void {
		const words: any[] = [];
		const views: { v: any; write: boolean; words?: any }[] = [];
		layout.sets.forEach((slot: any, s: number) => {
			const set = st.sets[s];
			if (!set) return;
			for (const e of slot.entries) {
				if (e.kwImg !== "data" && !e.storageTexture && !e.texture) continue;
				const [vkb, el] = slot.src.get(e.binding) || [e.binding >> 1, 0];
				const d = set.desc.get(dkey(vkb, el));
				if (!d?.imageView) continue;
				const v = this.c.get(d.imageView, "imageView");
				if (e.kwImg === "data") {
					const w = this.c.imageWords(v);
					views.push({ v, write: true, words: w });
					if (!words.includes(w)) words.push(w);
				} else views.push({ v, write: !!e.storageTexture && e.storageTexture.access !== "read-only" });
			}
		});
		if (!words.length) return;
		const range = (x: { v: any; words?: any }) => {
			const r = x.v.range, img = x.v.image;
			if (x.words) return { mip: x.words.mip, z0: img.is3D ? 0 : x.words.z, z1: img.is3D ? 1 << 30 : x.words.z + x.words.d };
			const layers = isWhole(r.layerCount) || r.layerCount === UNUSED ? img.layers - r.baseArrayLayer : r.layerCount;
			return { mip: r.baseMipLevel, z0: img.is3D ? 0 : r.baseArrayLayer, z1: img.is3D ? 1 << 30 : r.baseArrayLayer + layers };
		};
		for (const a of views) {
			if (!a.words) continue;
			const ra = range(a);
			for (const b of views) {
				if (b === a || b.v.image !== a.v.image || b.words === a.words || !(b.write || b.words)) continue;
				const rb = range(b);
				// a sampled view of several levels may cover the level too: only writes count here
				if (rb.mip !== ra.mip || rb.z1 <= ra.z0 || ra.z1 <= rb.z0) continue;
				throw new Error(`a dispatch binds a storage image it uses with atomics (as its words) and ${b.words ? "another range of it with atomics" : "the same image writable"} at once: not supported`);
			}
		}
		if (this.passKind === "compute") this.endPass();
		for (const w of words) {
			this.enc.copyTextureToBuffer({ texture: w.tex, mipLevel: w.mip, origin: { x: 0, y: 0, z: w.z } }, { buffer: w.buf, bytesPerRow: w.pitch * 4, rowsPerImage: w.h }, [w.w, w.h, w.d]);
			this.imageBacks.push(w);
		}
		this.c.stats.imageWordCopies += words.length;
	}

	/** After a dispatch: the writable misaligned bindings' scratch copies back where the app bound them (aliasFix), and image atomics' words into their images (imageWordsIn). */
	copyBack(): void {
		if (this.c.aliased)
			for (const set of this.comp.sets)
				if (set) for (const [v, storage] of this.setViews(set)) if (storage && v.image.gens) this.aliasOut(v, 1);
		if (!this.backs.length && !this.imageBacks.length) return;
		this.endPass();
		for (const k of this.backs.splice(0)) {
			if (k.off % 4 || k.size % 4) this.byteCopy(k.sc, 0, k.buf, k.off, k.size, false);
			else this.enc.copyBufferToBuffer(k.sc, 0, k.buf, k.off, k.size);
		}
		for (const w of this.imageBacks.splice(0)) {
			this.enc.copyBufferToTexture({ buffer: w.buf, bytesPerRow: w.pitch * 4, rowsPerImage: w.h }, { texture: w.tex, mipLevel: w.mip, origin: { x: 0, y: 0, z: w.z } }, [w.w, w.h, w.d]);
			this.wrote(w.img, { baseMipLevel: w.mip, levelCount: 1, baseArrayLayer: w.z, layerCount: w.d });
		}
	}

	outside(): void {
		if (this.passKind === "compute") this.endPass();
		else if (this.passKind === "render") throw new Error("transfer command inside a render pass");
	}

	// --- transfers ---------------------------------------------------------

	copyBufImg(toImage: boolean, bufId: number, imgId: number, r: any): void {
		const b = this.buffer(bufId);
		const img = this.c.get(imgId, "image");
		const info = img.info;
		const sub = r.imageSubresource || {};
		const ext = r.imageExtent || { width: img.width, height: img.height, depth: 1 };
		const off = r.imageOffset || { x: 0, y: 0, z: 0 };
		// Vulkan lets a copy of a block-compressed image end mid-block at the
		// mip level's edge (a 2x2 level of a BC texture); WebGPU wants whole
		// blocks, the level's physical size: the extent in whole blocks (the
		// buffer's footprint is in blocks either way)
		const w = blockAlign(ext.width, info.bw);
		const h = blockAlign(ext.height, info.bh);
		const d = img.is3D ? ext.depth || 1 : sub.layerCount || 1;
		const z0 = img.is3D ? off.z || 0 : sub.baseArrayLayer || 0;
		const rowLen = r.bufferRowLength || w;
		const imgH = r.bufferImageHeight || h;
		const [lw, lh] = levelBlocks(img, sub.mipLevel || 0);
		if (!(w >= 1 && h >= 1 && d >= 1 && w <= lw && h <= lh && d <= Math.max(img.layers, img.depth))) throw new Error(`copy extent ${w}x${h}x${d} out of range`);
		let aspect = "all";
		if (hasDepth(img.format) || hasStencil(img.format)) aspect = sub.aspectMask & 4 ? (hasDepth(img.format) ? "stencil-only" : "all") : hasStencil(img.format) ? "depth-only" : "all";
		// one aspect of a depth-stencil format is packed in the buffer as Vulkan
		// lays it out: stencil one byte a texel, depth32float's four
		const bpb = aspect === "stencil-only" ? 1 : aspect === "depth-only" ? 4 : info.bpb;
		const bytesPerRow = Math.ceil(rowLen / info.bw) * bpb;
		const rowsPerImage = Math.ceil(imgH / info.bh);
		const base = r.bufferOffset || 0;
		if (toImage) this.wrote(img, subRange(sub));
		if (info.widen) {
			this.widenCopy(toImage, b.buf, base, bytesPerRow, rowsPerImage, img, sub.mipLevel || 0, [off.x || 0, off.y || 0, z0], w, h, d);
			return;
		}
		const copy = (offset: number, bpr: number | undefined, rows: number | undefined, x: number, y: number, z: number, cw: number, ch: number, cd: number) => {
			const layout: any = { buffer: b.buf, offset };
			if (bpr !== undefined) layout.bytesPerRow = bpr;
			if (rows !== undefined) layout.rowsPerImage = rows;
			const tex = { texture: img.tex, mipLevel: sub.mipLevel || 0, origin: [x, y, z], aspect };
			if (toImage) this.enc.copyBufferToTexture(layout, tex, [cw, ch, cd]);
			else this.enc.copyTextureToBuffer(tex, layout, [cw, ch, cd]);
		};
		if (bytesPerRow % 256 === 0) {
			copy(base, bytesPerRow, rowsPerImage, off.x || 0, off.y || 0, z0, w, h, d);
			return;
		}
		// WebGPU wants bytesPerRow % 256 == 0: one copy per block row
		const blocksH = Math.ceil(h / info.bh);
		for (let k = 0; k < d; k++) {
			for (let row = 0; row < blocksH; row++) {
				const y = row * info.bh;
				copy(base + (k * rowsPerImage + row) * bytesPerRow, undefined, undefined, off.x || 0, (off.y || 0) + y, z0 + k, w, Math.min(info.bh, h - y), 1);
			}
		}
	}

	/**
	 * A copy between a buffer and an image of a widened format (vk-formats.ts
	 * widen: R8_SRGB and R8G8_SRGB kept as RGBA8, 16-bit UNORM as 32-bit
	 * floats, 16-bit packed ones as RGBA8): the texels go through a scratch buffer of the wider rows, a
	 * compute pass converting between it and a copy of the app's range (bytes between the rows keep their value).
	 */
	widenCopy(toImage: boolean, buf: any, base: number, bytesPerRow: number, rowsPerImage: number, img: any, mip: number, origin: number[], w: number, h: number, d: number): void {
		const { bpb, widen } = img.info;
		const a0 = alignDown(base, 4);
		const end = base + ((d - 1) * rowsPerImage + h - 1) * bytesPerRow + w * bpb;
		if (end > buf.size) throw new Error(`copy of ${end} bytes past the end of its buffer (${buf.size})`);
		const bytes = alignUp(end, 4) - a0;
		const pitch = alignUp(w * gpuBytes(img.info), 256);
		// more than a storage binding holds: in halves, by layers or slices, then by rows
		const max = Math.min(this.dev.limits?.maxStorageBufferBindingSize ?? 2 ** 27, this.dev.limits?.maxBufferSize ?? 2 ** 28);
		if (Math.max(bytes, pitch * h * d) > max && (d > 1 || h > 1)) {
			const [x, y, z] = origin as [number, number, number];
			if (d > 1) {
				const n = d >> 1;
				this.widenCopy(toImage, buf, base, bytesPerRow, rowsPerImage, img, mip, origin, w, h, n);
				this.widenCopy(toImage, buf, base + n * rowsPerImage * bytesPerRow, bytesPerRow, rowsPerImage, img, mip, [x, y, z + n], w, h, d - n);
			} else {
				const n = h >> 1;
				this.widenCopy(toImage, buf, base, bytesPerRow, rowsPerImage, img, mip, origin, w, n, 1);
				this.widenCopy(toImage, buf, base + n * bytesPerRow, bytesPerRow, rowsPerImage, img, mip, [x, y + n, z], w, h - n, 1);
			}
			return;
		}
		const app = this.dev.createBuffer({ size: Math.max(16, bytes), usage: BU.STORAGE | BU.COPY_SRC | BU.COPY_DST, label: "kwvk widen: bytes" });
		const wide = this.dev.createBuffer({ size: pitch * h * d, usage: BU.STORAGE | BU.COPY_SRC | BU.COPY_DST, label: "kwvk widen: texels" });
		this.scratch.push(app, wide);
		const layout = { buffer: wide, offset: 0, bytesPerRow: pitch, rowsPerImage: h };
		const tex = { texture: img.tex, mipLevel: mip, origin };
		this.enc.copyBufferToBuffer(buf, a0, app, 0, bytes);
		if (!toImage) this.enc.copyTextureToBuffer(tex, layout, [w, h, d]);
		const p = widenPipeline(this.c, toImage, widen);
		const pb = this.params(new Uint32Array([base - a0, bytesPerRow, rowsPerImage, bpb, w, h, d, pitch / 4]), false);
		const bg = this.dev.createBindGroup({
			layout: p.bgl,
			entries: [
				{ binding: 0, resource: { buffer: app } },
				{ binding: 1, resource: { buffer: wide } },
				{ binding: 2, resource: { buffer: pb.buf, offset: pb.offset, size: pb.size } },
			],
		});
		const pass = this.enc.beginComputePass({ label: "kwvk widen" });
		pass.setPipeline(p.pipeline);
		pass.setBindGroup(0, bg);
		// to the image: an invocation per texel; back: one per word of the app's bytes, in rows of 65536
		if (toImage) pass.dispatchWorkgroups(Math.ceil(w / 64), h, d);
		else pass.dispatchWorkgroups(Math.min(1024, Math.ceil(bytes / 256)), Math.ceil(bytes / 262144));
		pass.end();
		if (toImage) this.enc.copyBufferToTexture(layout, tex, [w, h, d]);
		else this.enc.copyBufferToBuffer(app, 0, buf, a0, bytes);
	}

	/**
	 * One region of vkCmdCopyImage. The extent is in the source's texels and
	 * covers the same blocks of both images; a compressed side's extent is
	 * in whole blocks (it may end mid-block at a level's edge in Vulkan, not
	 * in WebGPU). Formats WebGPU copies between (equal, or sRGB twins) copy
	 * directly; other size-compatible ones (BC1 and R32G32_UINT, R32_UINT
	 * and RGBA8) through a scratch buffer, the same bytes per block.
	 */
	copyImg(s: any, d: any, r: any): void {
		const ss = r.srcSubresource || {};
		const ds = r.dstSubresource || {};
		const e = r.extent || {};
		const si = s.info;
		const di = d.info;
		this.wrote(d, subRange(ds, s.is3D && !d.is3D ? e.depth : undefined));
		const bx = Math.ceil((e.width ?? 0) / si.bw);
		const by = Math.ceil((e.height ?? 0) / si.bh);
		const n = s.is3D ? e.depth || 1 : ss.layerCount || 1;
		const src = { texture: s.tex, mipLevel: ss.mipLevel || 0, origin: [r.srcOffset?.x || 0, r.srcOffset?.y || 0, s.is3D ? r.srcOffset?.z || 0 : ss.baseArrayLayer || 0] };
		const dst = { texture: d.tex, mipLevel: ds.mipLevel || 0, origin: [r.dstOffset?.x || 0, r.dstOffset?.y || 0, d.is3D ? r.dstOffset?.z || 0 : ds.baseArrayLayer || 0] };
		const sSize = [bx * si.bw, by * si.bh, n];
		if (si.widen !== di.widen || (si.widen && si.bpb !== di.bpb)) {
			// a widened image and one of its Vulkan texel size (R8_SRGB and R8_UNORM): through the packed bytes
			if (si.bpb !== di.bpb || s.samples > 1) throw new Error(`vkCmdCopyImage from VkFormat ${si.vk} to ${di.vk} is unsupported (not size-compatible)`);
			const bytesPerRow = alignUp(bx * si.bpb, 256);
			const tmp = this.dev.createBuffer({ size: bytesPerRow * by * n, usage: BU.COPY_SRC | BU.COPY_DST, label: "kwvk image copy" });
			this.scratch.push(tmp);
			const layout = { buffer: tmp, offset: 0, bytesPerRow, rowsPerImage: by };
			if (si.widen) this.widenCopy(false, tmp, 0, bytesPerRow, by, s, src.mipLevel, src.origin, bx, by, n);
			else this.enc.copyTextureToBuffer(src, layout, sSize);
			if (di.widen) this.widenCopy(true, tmp, 0, bytesPerRow, by, d, dst.mipLevel, dst.origin, bx, by, n);
			else this.enc.copyBufferToTexture(layout, dst, [bx * di.bw, by * di.bh, n]);
			return;
		}
		if (s.format === d.format || srgbTwin(s.format) === d.format) {
			this.enc.copyTextureToTexture(src, dst, sSize);
			return;
		}
		const ds2 = hasDepth(s.format) || hasStencil(s.format) || hasDepth(d.format) || hasStencil(d.format);
		if (ds2 || si.bpb !== di.bpb || s.samples > 1) throw new Error(`vkCmdCopyImage from ${s.format} to ${d.format} is unsupported (not size-compatible, or depth/stencil or multisampled)`);
		const bytesPerRow = alignUp(bx * si.bpb, 256);
		const tmp = this.dev.createBuffer({ size: Math.max(4, bytesPerRow * by * n), usage: BU.COPY_SRC | BU.COPY_DST, label: "kwvk image copy" });
		this.scratch.push(tmp);
		const layout = { buffer: tmp, offset: 0, bytesPerRow, rowsPerImage: by };
		this.enc.copyTextureToBuffer(src, layout, sSize);
		this.enc.copyBufferToTexture(layout, dst, [bx * di.bw, by * di.bh, n]);
	}

	/** The depth slice a framebuffer attachment's view selects of a 3D image (a 2D view's base layer), else undefined. */
	attachmentSlice(viewId: number): number | undefined {
		const v = this.c.get(viewId, "imageView");
		return v.image?.is3D ? v.range?.baseArrayLayer || 0 : undefined;
	}

	/** The sample count of the first graphics pipeline the current subpass draws with (rasterizationSamples; 1 without any): an attachmentless subpass's. */
	subpassSamples(): number {
		let p = this.gfx.pipeline;
		for (let i = this.index + 1; i < this.cmds.length; i++) {
			const k = this.cmds[i];
			const kc = k?.c;
			if (kc === "vkCmdEndRenderPass" || kc === "vkCmdEndRenderPass2" || kc === "vkCmdEndRendering" || kc === "vkCmdNextSubpass" || kc === "vkCmdNextSubpass2") break;
			if (kc === "vkCmdBindPipeline") {
				const q = this.c.objs.get(k.pipeline);
				if (q?.t === "pipeline" && q.kind === "graphics") {
					p = q;
					break;
				}
			}
		}
		return p?.msg?.multisampleState?.rasterizationSamples || 1;
	}

	/** The layers a render pass draws: the framebuffer's, at most as many as each attachment's view has (a 3D view: its slices). */
	passLayers(views: number[], layers: number): number {
		let n = Math.max(1, layers | 0);
		if (n === 1) return 1;
		for (const id of views) {
			const v = this.c.get(id, "imageView");
			const img = v.image;
			const r = v.range || {};
			const mip = r.baseMipLevel || 0;
			const avail = img.is3D && v.viewType === 2 ? Math.max(1, (img.depth || 1) >> mip) : isWhole(r.layerCount) || r.layerCount === UNUSED ? (img.is3D ? Math.max(1, (img.depth || 1) >> mip) : img.layers) - (r.baseArrayLayer || 0) : r.layerCount ?? 1;
			n = Math.min(n, Math.max(1, avail));
		}
		return n;
	}

	/** Renders the rest of the subpass to layer l of a layered render pass (a new WebGPU pass loading every attachment). */
	toLayer(l: number): void {
		const rp = this.rp!;
		if (rp.layer === l && this.passKind === "render") return;
		// an active occlusion query goes on in the new pass
		const q = this.partOf;
		this.endPass();
		rp.layer = l;
		this.stateVer++;
		this.beginSubpass(true, !!q);
		if (q && !this.openQuery) this.queryPart(q);
	}

	/** the occlusion query begun outside a render pass and not ended yet, which counts in every pass begun meanwhile (beginSubpass) */
	openQuery?: { p: any; q: number };
	/** the query the active occlusion query of a layered render pass, or of one begun in openQuery, is a part of */
	partOf?: { p: any; q: number };
	/** the scratch query set those parts are counted in, and how many it has taken */
	partSet?: { set: any; used: number };
	/** the subpass's or openQuery's parts, to add up at its end (sumParts) */
	parts: { set: any; i: number; p: any; q: number }[] = [];

	/**
	 * The scratch query set of a WebGPU pass of a layered render pass that
	 * begins at most n queries, or of one inside openQuery: a query may count
	 * over several passes (one per layer drawn), where a WebGPU query holds
	 * the last pass's count only.
	 */
	querySet(n: number): any {
		const max = MAX_QUERIES;
		if (n > max) throw new Error(`subpass ${this.rp!.subpass}: ${n} occlusion queries in a layered render pass (${max} supported)`);
		if (!this.partSet || this.partSet.used + n > max) {
			this.partSet = { set: this.dev.createQuerySet({ type: "occlusion", count: max, label: "kwvk layered queries" }), used: 0 };
			this.scratch.push(this.partSet.set);
		}
		return this.partSet.set;
	}

	/** Begins the next part of a query in the current pass (of a layered render pass, or inside openQuery). */
	queryPart(of: { p: any; q: number }): void {
		const s = this.partSet!;
		this.parts.push({ set: s.set, i: s.used, ...of });
		this.pass.beginOcclusionQuery(s.used++);
		this.activeQuery = of.q;
		this.partOf = of;
	}

	/** At the end of a layered subpass or of openQuery: each query's result, the sum of its parts. */
	sumParts(): void {
		if (this.openQuery) return;
		const parts = this.parts.splice(0);
		if (!parts.length) return;
		const slots = new Map<any, Map<number, number>>(); // pool -> query -> slot of `sums`
		let n = 0;
		const slot = (p: any, q: number): number => {
			let m = slots.get(p);
			if (!m) slots.set(p, (m = new Map()));
			if (!m.has(q)) m.set(q, n++);
			return m.get(q)!;
		};
		const to = parts.map((x) => slot(x.p, x.q));
		const sums = this.dev.createBuffer({ size: n * 8, usage: BU.STORAGE | BU.COPY_SRC, label: "kwvk query sums" });
		this.scratch.push(sums);
		const h = sumPipeline(this.c);
		// a run of parts per query set, its indices consecutive
		for (let a = 0, b = 0; a < parts.length; a = b) {
			while (b < parts.length && parts[b]!.set === parts[a]!.set) b++;
			const counts = this.dev.createBuffer({ size: (b - a) * 8, usage: BU.QUERY_RESOLVE | BU.STORAGE, label: "kwvk query parts" });
			const map = this.dev.createBuffer({ size: (b - a) * 4, usage: BU.STORAGE, mappedAtCreation: true, label: "kwvk query part slots" });
			new Uint32Array(map.getMappedRange()).set(to.slice(a, b));
			map.unmap();
			this.scratch.push(counts, map);
			this.enc.resolveQuerySet(parts[a]!.set, parts[a]!.i, b - a, counts, 0);
			const pass = this.enc.beginComputePass({ label: "kwvk query sums" });
			pass.setPipeline(h.pipeline);
			pass.setBindGroup(0, this.dev.createBindGroup({ layout: h.bgl, entries: [counts, map, sums].map((buffer, binding) => ({ binding, resource: { buffer } })) }));
			pass.dispatchWorkgroups(1);
			pass.end();
		}
		for (const [p, m] of slots) for (const [q, s] of m) this.enc.copyBufferToBuffer(sums, s * 8, p.results, q * 8, 8);
	}

	/**
	 * Layers 1 and up of a layered render pass, as a subpass begins, by a
	 * pass of their own each before layer 0's, when it clears an attachment
	 * (first used here). Nothing to resolve: WebGPU has no multisampled
	 * array textures, so no layered pass is multisampled.
	 */
	otherLayers(sp: any): void {
		const rp = this.rp!;
		const { atts, first } = rp.pass;
		if (![...sp.colors, sp.depth].some((a: number) => a !== UNUSED && first.get(a) === rp.subpass && (atts[a].loadOp === 1 || atts[a].stencilLoadOp === 1))) return;
		for (let l = 1; l < rp.layers; l++) {
			rp.layer = l;
			this.beginSubpass();
			this.endPass();
		}
		rp.layer = 0;
	}

	renderableView(img: any, mip: number, layer: number): any {
		return img.tex.createView({ dimension: "2d", baseMipLevel: mip, mipLevelCount: 1, baseArrayLayer: layer, arrayLayerCount: 1 });
	}

	clearImage(imgId: number, ranges: any[], color: any, ds: any): void {
		const img = this.c.get(imgId, "image");
		if (img.gens) for (const r of ranges || [{}]) this.wrote(img, r);
		// an image WebGPU cannot render to (a format without RENDER_ATTACHMENT on
		// this device): the value encoded and copied in
		if (!ds && img.info.widen) {
			// what the narrow format would hold (vk-formats.ts widen): the
			// channels it lacks stay 0, 0, 1, a 16-bit one is clamped and rounded
			const v = clearColorOf(color, img.format);
			const q = (x: number) => Math.round(Math.min(1, Math.max(0, x)) * 65535) / 65535;
			if (!img.info.widen.startsWith("pack:")) color = { float32: img.info.widen === "srgb8" ? [v.r, img.info.bpb > 1 ? v.g : 0, 0, 1] : [q(v.r), q(v.g), q(v.b), q(v.a)] };
		}
		if (!ds && !(img.tex.usage & TU.RENDER_ATTACHMENT)) return this.clearByCopy(img, ranges, color);
		for (const r of ranges || [{}]) {
			const levels = Math.min(isWhole(r.levelCount) || r.levelCount === UNUSED ? img.mipLevels - (r.baseMipLevel || 0) : r.levelCount ?? 1, img.mipLevels);
			const layers = Math.min(isWhole(r.layerCount) || r.layerCount === UNUSED ? img.layers - (r.baseArrayLayer || 0) : r.layerCount ?? 1, img.layers);
			for (let m = 0; m < levels; m++) {
				const mip = (r.baseMipLevel || 0) + m;
				// a 3D image: every depth slice of the level, through a 3D view
				const slices = img.is3D ? Math.max(1, img.depth >> mip) : layers;
				for (let l = 0; l < slices; l++) {
					const view = img.is3D ? img.tex.createView({ dimension: "3d", baseMipLevel: mip, mipLevelCount: 1 }) : this.renderableView(img, mip, (r.baseArrayLayer || 0) + l);
					const desc: any = { colorAttachments: [] };
					if (ds) {
						const a: any = { view };
						const mask = r.aspectMask ?? 6;
						if (hasDepth(img.format)) Object.assign(a, mask & 2 ? { depthLoadOp: "clear", depthClearValue: ds.depth ?? 1 } : { depthLoadOp: "load" }, { depthStoreOp: "store" });
						if (hasStencil(img.format)) Object.assign(a, mask & 4 ? { stencilLoadOp: "clear", stencilClearValue: ds.stencil ?? 0 } : { stencilLoadOp: "load" }, { stencilStoreOp: "store" });
						desc.depthStencilAttachment = a;
					} else {
						desc.colorAttachments.push({ view, loadOp: "clear", storeOp: "store", clearValue: clearColorOf(color, img.format), ...(img.is3D ? { depthSlice: l } : {}) });
					}
					this.enc.beginRenderPass(desc).end();
				}
			}
		}
	}

	/**
	 * vkCmdClearColorImage of an image that cannot be a render target: one
	 * texel of the value in the image's format (encodeClear), repeated over
	 * a scratch buffer as large as the biggest level cleared, copied into
	 * every level, layer and 3D slice of the ranges.
	 */
	clearByCopy(img: any, ranges: any[], color: any): void {
		const texel = encodeClear(img.format, clearColorOf(color, img.format));
		if (!texel || texel.length !== gpuBytes(img.info) || img.info.bw > 1) throw new Error(`vkCmdClearColorImage: image of format ${img.format} cannot be cleared (block-compressed, or no texel encoding)`);
		if (img.samples > 1) throw new Error(`vkCmdClearColorImage: multisampled image of format ${img.format} that cannot be a render target`);
		const subs: [number, number, number, number, number][] = []; // mip, first layer or slice, count, width, height
		let rowBytes = 0;
		let rows = 0;
		for (const r of ranges || [{}]) {
			const levels = Math.min(isWhole(r.levelCount) || r.levelCount === UNUSED ? img.mipLevels - (r.baseMipLevel || 0) : r.levelCount ?? 1, img.mipLevels);
			const layers = Math.min(isWhole(r.layerCount) || r.layerCount === UNUSED ? img.layers - (r.baseArrayLayer || 0) : r.layerCount ?? 1, img.layers);
			for (let m = 0; m < levels; m++) {
				const mip = (r.baseMipLevel || 0) + m;
				if (mip >= img.mipLevels) break;
				const w = Math.max(1, img.width >> mip);
				const h = Math.max(1, img.height >> mip);
				subs.push(img.is3D ? [mip, 0, Math.max(1, img.depth >> mip), w, h] : [mip, r.baseArrayLayer || 0, layers, w, h]);
				rowBytes = Math.max(rowBytes, alignUp(w * texel.length, 256));
				rows = Math.max(rows, h);
			}
		}
		if (!subs.length) return;
		const buf = this.dev.createBuffer({ size: rowBytes * rows, usage: BU.COPY_SRC, mappedAtCreation: true, label: "kwvk clear by copy" });
		const map = new Uint8Array(buf.getMappedRange());
		for (let i = 0; i < map.length; i += texel.length) map.set(texel, i);
		buf.unmap();
		this.scratch.push(buf);
		for (const [mip, z0, n, w, h] of subs) {
			// a slice or layer at a time: the buffer holds one level's image
			for (let z = 0; z < n; z++) this.enc.copyBufferToTexture({ buffer: buf, offset: 0, bytesPerRow: rowBytes, rowsPerImage: h }, { texture: img.tex, mipLevel: mip, origin: [0, 0, z0 + z] }, [w, h, 1]);
		}
	}

	blit(k: any): void {
		const src = this.c.get(k.srcImage, "image");
		const dst = this.c.get(k.dstImage, "image");
		for (const r of k.regions || []) {
			this.wrote(dst, subRange(r.dstSubresource || {}));
			const so = r.srcOffsets;
			const dO = r.dstOffsets;
			const ss = r.srcSubresource || {};
			const dsub = r.dstSubresource || {};
			const sw = so[1].x - so[0].x;
			const sh = so[1].y - so[0].y;
			const dw = dO[1].x - dO[0].x;
			const dh = dO[1].y - dO[0].y;
			const layers = Math.min(ss.layerCount || 1, src.layers, dst.layers);
			if (sw === dw && sh === dh && sw > 0 && sh > 0 && src.format === dst.format && src.info.widen === dst.info.widen && src.info.bpb === dst.info.bpb && so[1].z - so[0].z <= 1) {
				this.enc.copyTextureToTexture(
					{ texture: src.tex, mipLevel: ss.mipLevel || 0, origin: [so[0].x, so[0].y, src.is3D ? so[0].z : ss.baseArrayLayer || 0] },
					{ texture: dst.tex, mipLevel: dsub.mipLevel || 0, origin: [dO[0].x, dO[0].y, dst.is3D ? dO[0].z : dsub.baseArrayLayer || 0] },
					[sw, sh, layers],
				);
				continue;
			}
			if (hasDepth(dst.format) || hasStencil(dst.format) || texFormatInfo(dst.format)?.kind !== "float") {
				throw new Error(`scaled blit of ${dst.format} is unsupported`);
			}
			const linear = k.filter === 1 && (formatCaps(src.info, this.dev.features ?? new Set()) & 2) !== 0;
			const h = blitPipeline(this.c, dst.format, linear, dst.info.widen && `${dst.info.widen}:${dst.info.bpb}`);
			const smw = Math.max(1, src.width >> (ss.mipLevel || 0));
			const smh = Math.max(1, src.height >> (ss.mipLevel || 0));
			for (let l = 0; l < layers; l++) {
				const u = new Float32Array([so[0].x / smw, so[0].y / smh, so[1].x / smw, so[1].y / smh]);
				let x0 = dO[0].x;
				let y0 = dO[0].y;
				let x1 = dO[1].x;
				let y1 = dO[1].y;
				if (x1 < x0) {
					[x0, x1] = [x1, x0];
					[u[0], u[2]] = [u[2]!, u[0]!];
				}
				if (y1 < y0) {
					[y0, y1] = [y1, y0];
					[u[1], u[3]] = [u[3]!, u[1]!];
				}
				if (x1 === x0 || y1 === y0) continue;
				const off = this.up.alloc(new Uint8Array(u.buffer), ALIGN);
				const bg = this.dev.createBindGroup({
					layout: h.bgl,
					entries: [
						{ binding: 0, resource: this.renderableView(src, ss.mipLevel || 0, (ss.baseArrayLayer || 0) + l) },
						{ binding: 1, resource: h.sampler },
						{ binding: 2, resource: { buffer: this.up.buf, offset: off, size: 16 } },
					],
				});
				const pass = this.enc.beginRenderPass({
					colorAttachments: [{ view: this.renderableView(dst, dsub.mipLevel || 0, (dsub.baseArrayLayer || 0) + l), loadOp: "load", storeOp: "store" }],
				});
				pass.setPipeline(h.pipeline);
				pass.setBindGroup(0, bg);
				pass.setViewport(x0, y0, x1 - x0, y1 - y0, 0, 1);
				pass.draw(4);
				pass.end();
			}
		}
	}

	resolve(k: any): void {
		const src = this.c.get(k.srcImage, "image");
		const dst = this.c.get(k.dstImage, "image");
		for (const r of k.regions || []) {
			const e = r.extent || {};
			const ss = r.srcSubresource || {};
			const ds = r.dstSubresource || {};
			this.wrote(dst, subRange(ds));
			const sw = Math.max(1, src.width >> (ss.mipLevel || 0));
			const sh = Math.max(1, src.height >> (ss.mipLevel || 0));
			const dw = Math.max(1, dst.width >> (ds.mipLevel || 0));
			const dh = Math.max(1, dst.height >> (ds.mipLevel || 0));
			const so = r.srcOffset || {};
			const dO = r.dstOffset || {};
			const whole = !so.x && !so.y && !dO.x && !dO.y && e.width === dw && e.height === dh && sw === dw && sh === dh;
			let target = this.renderableView(dst, ds.mipLevel || 0, ds.baseArrayLayer || 0);
			let tmp: any;
			if (!whole) {
				// resolve all of it into a scratch texture, then copy the region
				tmp = this.dev.createTexture({ size: [sw, sh, 1], format: dst.format, usage: TU.RENDER_ATTACHMENT | TU.COPY_SRC, label: "kwvk resolve" });
				target = tmp.createView();
			}
			const pass = this.enc.beginRenderPass({
				colorAttachments: [{ view: this.renderableView(src, ss.mipLevel || 0, ss.baseArrayLayer || 0), resolveTarget: target, loadOp: "load", storeOp: "store" }],
			});
			pass.end();
			if (tmp) {
				this.enc.copyTextureToTexture(
					{ texture: tmp, origin: [so.x || 0, so.y || 0, 0] },
					{ texture: dst.tex, mipLevel: ds.mipLevel || 0, origin: [dO.x || 0, dO.y || 0, ds.baseArrayLayer || 0] },
					[e.width, e.height, 1],
				);
				this.scratch.push(tmp);
			}
		}
	}

	/** vkCmdClearAttachments, or a partial render area's clears; `counted`: scanSize made room for its parameters. */
	clearAttachments(k: any, counted = true): void {
		if (this.passKind !== "render") throw new Error("vkCmdClearAttachments outside a render pass");
		const rp = this.rp!;
		const sp = rp.pass.subpasses[rp.subpass];
		for (const f of this.fbCopies.values()) f.dirty = true;
		for (const a0 of k.attachments || []) {
			let a = a0;
			// a read-only depth or stencil aspect is not cleared (Vulkan: not in such a layout)
			if (!(a.aspectMask & 1) && (sp.depthRO || sp.stencilRO)) {
				const mask = a.aspectMask & ~(sp.depthRO ? 2 : 0) & ~(sp.stencilRO ? 4 : 0);
				if (mask !== a.aspectMask) this.c.log("kwvk: vkCmdClearAttachments: a depth/stencil aspect in a read-only layout is not cleared");
				if (!mask) continue;
				a = { ...a, aspectMask: mask };
			}
			const isColor = (a.aspectMask & 1) !== 0;
			const target = isColor ? a.colorAttachment : -1;
			const fmt = isColor ? sp.colorFormats[target] : sp.depthFormat;
			if (!fmt) continue;
			const h = clearPipeline(this.c, sp, target, a.aspectMask);
			const kind = texFormatInfo(fmt)?.kind;
			const data = new ArrayBuffer(32);
			if (isColor) {
				const cc = clearColorOf(a.clearValue, fmt);
				if (kind === "uint") new Uint32Array(data, 0, 4).set([cc.r, cc.g, cc.b, cc.a]);
				else if (kind === "sint") new Int32Array(data, 0, 4).set([cc.r, cc.g, cc.b, cc.a]);
				else new Float32Array(data, 0, 4).set([cc.r, cc.g, cc.b, cc.a]);
			}
			const dc = depthClearOf(a.clearValue);
			new Float32Array(data, 16, 1)[0] = dc.depth;
			const pb = this.params(new Uint32Array(data), counted);
			const bg = this.dev.createBindGroup({ layout: h.bgl, entries: [{ binding: 0, resource: { buffer: pb.buf, offset: pb.offset, size: 32 } }] });
			this.pass.setPipeline(h.pipeline);
			this.pass.setBindGroup(0, bg);
			if (a.aspectMask & 4) this.pass.setStencilReference(dc.stencil);
			for (const r of k.rects || []) {
				const x = Math.max(0, r.rect.offset.x);
				const y = Math.max(0, r.rect.offset.y);
				const w = Math.min(r.rect.extent.width, rp.width - x);
				const hh = Math.min(r.rect.extent.height, rp.height - y);
				if (w <= 0 || hh <= 0) continue;
				this.pass.setScissorRect(x, y, w, hh);
				this.pass.draw(4);
			}
		}
		this.bound = { groups: [], vbs: [] };
		this.pass.setViewport(0, 0, rp.width, rp.height, 0, 1);
		this.pass.setScissorRect(0, 0, rp.width, rp.height);
		this.applyDynamic();
	}

	// --- commands ------------------------------------------------------------

	run(k: any): void {
		if (!NO_VARIANT_CHANGE.has(k.c)) this.stateVer++;
		// a layered render pass: a draw whose pipeline chose the layer (vk-layer.ts)
		// runs once per layer, others on layer 0 (Vulkan's layer when no stage writes one)
		if (DRAWS.has(k.c) && this.rp && this.rp.layers > 1 && !this.inLayers) {
			const n = this.gfx.pipeline?.layerOut ? Math.min(this.rp.layers, this.gfx.pipeline.drawLayers) : 1;
			this.inLayers = true;
			try {
				for (let l = 0; l < n; l++) {
					this.toLayer(l);
					this.run(k);
				}
			} finally {
				this.inLayers = false;
			}
			return;
		}
		switch (k.c) {
			case "vkCmdBeginRenderPass2":
			case "vkCmdBeginRenderPass": {
				this.outside();
				const pass = this.c.get(k.renderPass, "renderPass");
				const fb = this.c.get(k.framebuffer, "framebuffer");
				this.rp = { pass, fb, subpass: 0, clear: k.clearValues || [], width: fb.width, height: fb.height, area: k.renderArea, layers: this.passLayers(fb.views, fb.layers || 1), layer: 0 };
				this.beginSubpass();
				break;
			}
			case "vkCmdBeginRendering":
				this.outside();
				this.beginRendering(k);
				break;
			case "vkCmdEndRendering":
				this.finishSubpass();
				this.rp = undefined;
				break;
			case "vkCmdSetCullMode":
				this.ext.cullMode = k.cullMode;
				break;
			case "vkCmdSetFrontFace":
				this.ext.frontFace = k.frontFace;
				break;
			case "vkCmdSetPrimitiveTopology":
				this.ext.topology = k.primitiveTopology;
				break;
			case "vkCmdSetDepthTestEnable":
				this.ext.depthTestEnable = k.depthTestEnable;
				break;
			case "vkCmdSetDepthWriteEnable":
				this.ext.depthWriteEnable = k.depthWriteEnable;
				break;
			case "vkCmdSetDepthCompareOp":
				this.ext.depthCompareOp = k.depthCompareOp;
				break;
			case "vkCmdSetStencilTestEnable":
				this.ext.stencilTestEnable = k.stencilTestEnable;
				break;
			case "vkCmdSetDepthBiasEnable":
				this.ext.depthBiasEnable = k.depthBiasEnable;
				break;
			case "vkCmdSetStencilOp": {
				const face = { failOp: k.failOp, passOp: k.passOp, depthFailOp: k.depthFailOp, compareOp: k.compareOp };
				const so = { ...(this.ext.stencilOp || {}) };
				if (k.faceMask & 1) so.front = face;
				if (k.faceMask & 2) so.back = face;
				this.ext.stencilOp = so;
				break;
			}
			case "vkCmdSetPrimitiveRestartEnable":
			case "vkCmdSetDepthBoundsTestEnable":
				break;
			case "vkCmdSetRasterizerDiscardEnable":
				if (k.rasterizerDiscardEnable) this.c.log("kwvk: vkCmdSetRasterizerDiscardEnable: unsupported");
				break;
			case "vkCmdNextSubpass2":
			case "vkCmdNextSubpass":
				this.finishSubpass();
				this.rp!.subpass++;
				this.rp!.layer = 0;
				this.beginSubpass();
				break;
			case "vkCmdEndRenderPass2":
			case "vkCmdEndRenderPass":
				this.finishSubpass();
				this.rp = undefined;
				break;
			case "vkCmdBindPipeline": {
				const p = this.c.get(k.pipeline, "pipeline");
				if (p.failed) throw new Error(`pipeline ${k.pipeline} cannot run: ${p.failed}`);
				if (p.kind === "compute") this.comp.pipeline = p;
				else {
					this.gfx.pipeline = p;
					// static state the pipeline carries
					const m = p.msg;
					if (!p.dynamic.has(0) && m.viewportState?.viewports?.[0]) this.viewport = m.viewportState.viewports[0];
					if (!p.dynamic.has(1) && m.viewportState?.scissors?.[0]) this.scissor = m.viewportState.scissors[0];
					if (!p.dynamic.has(4) && m.colorBlendState?.blendConstants) this.blend = m.colorBlendState.blendConstants;
					if (!p.dynamic.has(8) && m.depthStencilState?.front) this.stencilRef = m.depthStencilState.front.reference || 0;
					this.applyDynamic();
				}
				break;
			}
			case "vkCmdBindDescriptorSets": {
				const st = k.pipelineBindPoint === 1 ? this.comp : this.gfx;
				const offs: number[] = k.dynamicOffsets || [];
				let di = 0;
				(k.descriptorSets || []).forEach((id: number, i: number) => {
					const set = id ? this.c.get(id, "set") : undefined;
					const s = (k.firstSet || 0) + i;
					// other sets can change the refined layout (vk-host.ts refine); new offsets cannot
					if (st.sets[s] !== set) this.stateVer++;
					st.sets[s] = set;
					const n = set ? set.layout.dynamic.length : 0;
					st.dyn[s] = offs.slice(di, di + n);
					di += n;
				});
				break;
			}
			case "vkCmdBindVertexBuffers":
			case "vkCmdBindVertexBuffers2": {
				(k.buffers || []).forEach((id: number, i: number) => {
					const binding = (k.firstBinding || 0) + i;
					if (!id) return;
					this.vbs.set(binding, { buf: this.buffer(id).buf, offset: k.offsets?.[i] || 0 });
					if (k.strides?.length) this.ext.strides = { ...(this.ext.strides || {}), [binding]: k.strides[i] };
				});
				break;
			}
			case "vkCmdBindIndexBuffer": {
				if (k.indexType !== 0 && k.indexType !== 1) throw new Error(`index type ${k.indexType} is unsupported`);
				this.ib = { buf: this.buffer(k.buffer).buf, offset: k.offset || 0, format: k.indexType === 0 ? "uint16" : "uint32" };
				break;
			}
			case "vkCmdSetViewportWithCount":
			case "vkCmdSetViewport":
				if ((k.firstViewport || 0) === 0 && k.viewports?.[0]) this.viewport = k.viewports[0];
				this.applyDynamic();
				break;
			case "vkCmdSetScissorWithCount":
			case "vkCmdSetScissor":
				if ((k.firstScissor || 0) === 0 && k.scissors?.[0]) this.scissor = k.scissors[0];
				this.applyDynamic();
				break;
			case "vkCmdSetBlendConstants":
				this.blend = k.blendConstants;
				if (this.passKind === "render") this.pass.setBlendConstant({ r: this.blend![0], g: this.blend![1], b: this.blend![2], a: this.blend![3] });
				break;
			case "vkCmdSetStencilReference":
				this.stencilRef = k.reference || 0;
				if (this.passKind === "render") this.pass.setStencilReference(this.stencilRef);
				break;
			case "vkCmdSetStencilCompareMask":
				this.readMask = k.compareMask;
				break;
			case "vkCmdSetStencilWriteMask":
				this.writeMask = k.writeMask;
				break;
			case "vkCmdSetDepthBias":
				this.bias = [k.depthBiasConstantFactor || 0, k.depthBiasClamp || 0, k.depthBiasSlopeFactor || 0];
				break;
			case "vkCmdSetLineWidth":
			case "vkCmdSetDepthBounds":
			case "vkCmdPipelineBarrier":
			case "vkCmdSetEvent":
			case "vkCmdResetEvent":
			case "vkCmdWaitEvents":
			case "vkCmdPipelineBarrier2":
			case "vkCmdSetEvent2":
			case "vkCmdResetEvent2":
			case "vkCmdWaitEvents2":
			case "vkCmdWriteTimestamp2":
				break;
			case "vkCmdResetQueryPool": {
				this.outside();
				const p = this.c.get(k.queryPool, "queryPool");
				const first = k.firstQuery | 0;
				const n = Math.min(k.queryCount | 0, p.count - first);
				if (first >= 0 && n > 0) {
					this.enc.clearBuffer(p.results, first * 8, n * 8);
					p.avail.fill(0, first, first + n);
					p.written.fill(0, first, first + n);
				}
				break;
			}
			case "vkCmdBeginQuery": {
				const { p, q } = this.queryPool(k);
				if (p.type !== 0) {
					this.c.log("kwvk: vkCmdBeginQuery: pipeline statistics queries read as zeros");
					this.touchAvail(p, q);
					break;
				}
				if (k.flags & 1) (p.precise ||= new Uint8Array(p.count))[q] = 1;
				else if (p.precise) p.precise[q] = 0;
				if (this.passKind === "render" && this.parted) {
					if (this.activeQuery !== undefined) this.pass.endOcclusionQuery();
					// its result is made at the subpass's end (sumParts), not in the pool's query set
					this.touchAvail(p, q);
					p.written[q] = 0;
					this.queryPart({ p, q });
					break;
				}
				if (this.passKind !== "render") {
					// vkd3d (D3D12 queries know no render pass): counted in parts as well
					this.outside();
					this.touchAvail(p, q);
					p.written[q] = 0;
					this.openQuery = { p, q };
					break;
				}
				if (this.occlusionSet !== querySetOf(this.c, p, q)) throw new Error("an occlusion query of a pool the render pass was not begun with");
				if (this.activeQuery !== undefined) this.pass.endOcclusionQuery();
				this.pass.beginOcclusionQuery(q % MAX_QUERIES);
				this.activeQuery = q;
				this.touch(p, q);
				break;
			}
			case "vkCmdEndQuery":
				if (this.openQuery) {
					this.outside();
					this.openQuery = undefined;
					this.sumParts();
				} else if (this.activeQuery !== undefined && this.passKind === "render") {
					this.pass.endOcclusionQuery();
					this.activeQuery = undefined;
					this.partOf = undefined;
				}
				break;
			case "vkCmdWriteTimestamp":
			case "vkCmdWriteTimestamp2": {
				const { p, q } = this.queryPool(k);
				if (!p.kind || p.type !== 2) {
					this.touchAvail(p, q);
					break;
				}
				if (this.passKind === "render") {
					// WebGPU has timestamps at a pass's boundaries only: the end of this one's
					this.lateStamps.push({ p, q });
					break;
				}
				if (this.passKind === "compute") this.endPass();
				this.timestamp(p, q);
				break;
			}
			case "vkCmdCopyQueryPoolResults": {
				this.outside();
				const p = this.c.get(k.queryPool, "queryPool");
				const d = this.buffer(k.dstBuffer).buf;
				const first = k.firstQuery | 0;
				const n = Math.min(k.queryCount | 0, p.count - first);
				const wide = (k.flags & 1) !== 0;
				const avail = (k.flags & 4) !== 0;
				const w = wide ? 8 : 4;
				const stride = k.stride || w * (avail ? 2 : 1);
				if (stride & 3 || (k.dstOffset || 0) & 3) throw new Error("unaligned query copy");
				resolveQueries(this.c, this.enc, p, first, n, this.scratch);
				const one = this.up.alloc(new Uint8Array([1, 0, 0, 0, 0, 0, 0, 0]), 4);
				for (let i = 0; i < n; i++) {
					const at = (k.dstOffset || 0) + i * stride;
					if (at + w * (avail ? 2 : 1) > d.size) throw new Error("query copy past the buffer");
					this.enc.copyBufferToBuffer(p.results, (first + i) * 8, d, at, w);
					if (avail) {
						if (p.avail[first + i]) this.enc.copyBufferToBuffer(this.up.buf, one, d, at + w, w);
						else this.enc.clearBuffer(d, at + w, w);
					}
				}
				break;
			}
			case "vkCmdPushConstants": {
				const v: number[] = k.values || [];
				const off = k.offset || 0;
				if (off + v.length > 256) throw new Error("push constants past 256 bytes");
				this.push.set(v, off);
				this.pushVer++;
				break;
			}
			case "vkCmdDraw":
				this.drawParams(k.firstVertex || 0, k.firstInstance || 0);
				if (this.drawPoints(k)) break;
				if (this.wire()) {
					if (!(k.vertexCount >= 0 && k.vertexCount <= 1 << 22)) throw new Error("wireframe vertex count out of range");
					if (this.flushDraw(true, this.wireIndices(this.wire(), k.vertexCount))) this.pass.drawIndexed(6 * triangles(this.wire(), k.vertexCount), this.instances(k), 0, k.firstVertex || 0, k.firstInstance || 0);
				} else if (this.fan()) {
					if (!(k.vertexCount >= 0 && k.vertexCount <= 1 << 22)) throw new Error("fan vertex count out of range");
					if (this.flushDraw(true, this.fanIndices(k.vertexCount))) {
						this.pass.drawIndexed(3 * Math.max(0, k.vertexCount - 2), this.instances(k), 0, k.firstVertex || 0, k.firstInstance || 0);
					}
				} else if (this.shortVertices(k.vertexCount, k.firstVertex || 0)) {
					const n = k.vertexCount;
					if (!(n >= 0 && n <= 1 << 24)) throw new Error(`vertex count ${n} past the end of a vertex buffer: out of range`);
					if (this.flushDraw(true, this.plainIndices(n))) this.pass.drawIndexed(n, this.instances(k), 0, k.firstVertex || 0, k.firstInstance || 0);
				} else if (this.flushDraw(false)) this.pass.draw(k.vertexCount, this.instances(k), k.firstVertex || 0, k.firstInstance || 0);
				break;
			case "vkCmdDrawIndexed":
				this.drawParams(k.vertexOffset || 0, k.firstInstance || 0);
				this.pointsPixels();
				if (this.fan() || this.wire()) {
					// rewritten as a list before the pass (prepareFans), for the index buffer bound now
					const f = this.fanLists.get(this.index);
					const ib = this.ib;
					if (f && ib && f.ib.buf === ib.buf && f.ib.offset === ib.offset && f.ib.format === ib.format) {
						if (this.flushDraw(true, { buf: f.buf, offset: f.offset, format: "uint32" })) this.pass.drawIndexed(f.count, this.instances(k), 0, k.vertexOffset || 0, k.firstInstance || 0);
						break;
					}
					if (k.indexCount >= 3) this.c.log("kwvk: vkCmdDrawIndexed: an indexed triangle fan or wireframe not rewritten before its render pass (drawn as a list)");
				}
				if (this.flushDraw(true)) this.pass.drawIndexed(this.indices(k), this.instances(k), k.firstIndex || 0, k.vertexOffset || 0, k.firstInstance || 0);
				break;
			case "vkCmdDrawIndirect":
			case "vkCmdDrawIndexedIndirect": {
				const indexed = k.c === "vkCmdDrawIndexedIndirect";
				this.drawParams(0, 0);
				this.pointsPixels();
				const bases = this.drawBases.get(this.index);
				if (this.gfx.pipeline?.usesBase && !bases) this.c.log("kwvk: indirect draw: the shader reads BaseVertex/BaseInstance/DrawIndex, which read 0 there");
				this.flushDraw(indexed);
				const ab = this.buffer(k.buffer);
				const { n, stride } = indirectRecords(k, ab.size);
				// the records' copy made before the pass (argsAside), else the app's buffer
				const aside = this.drawArgs.get(this.index);
				const b = aside ? aside.buf : ab.buf;
				const base = aside ? aside.off : k.offset || 0;
				if (this.fan()) this.c.log("kwvk: indirect draws of triangle fans are unsupported (drawn as lists)");
				if (this.wire()) this.c.log("kwvk: indirect draws of wireframes are unsupported (drawn as lines between pairs of vertices)");
				for (let i = 0; i < n; i++) {
					if (bases) {
						this.pass.setBindGroup(this.gfx.pipeline.layout.pushGroup, bases.bg, [bases.off + i * ALIGN]);
						this.bound.push = undefined;
					}
					if (indexed) this.pass.drawIndexedIndirect(b, base + i * stride);
					else this.pass.drawIndirect(b, base + i * stride);
				}
				break;
			}
			case "vkCmdDispatch": {
				// a workgroup shrunk to the device's limits runs more groups (vk-shader.ts dispatchScale)
				const ds = this.comp.pipeline?.stage?.res?.dispatchScale || [1, 1, 1];
				const pass = this.flushDispatch();
				if (!noGpu()) pass.dispatchWorkgroups((k.groupCountX ?? 1) * ds[0], (k.groupCountY ?? 1) * ds[1], (k.groupCountZ ?? 1) * ds[2]);
				this.copyBack();
				break;
			}
			case "vkCmdDispatchIndirect":
				// the group counts live in GPU memory and cannot be scaled: 1/k of the work would run
				if (this.comp.pipeline?.stage?.res?.dispatchScale) throw new Error("vkCmdDispatchIndirect of a pipeline whose workgroup was split to fit the device (dispatchScale) is unsupported");
				{
					const b = this.buffer(k.buffer);
					if (!((k.offset || 0) % 4 === 0 && (k.offset || 0) + 12 <= b.size)) throw new Error(`vkCmdDispatchIndirect: offset ${k.offset} out of range`);
					const pass = this.flushDispatch({ buf: b.buf, off: k.offset || 0 });
					pass.dispatchWorkgroupsIndirect(this.indirect!.buf, this.indirect!.off);
				}
				this.copyBack();
				break;
			case "vkCmdCopyBuffer": {
				this.outside();
				const sb = this.buffer(k.srcBuffer);
				const db = this.buffer(k.dstBuffer);
				const s = sb.buf;
				const d = db.buf;
				for (const r of k.regions || []) {
					const so = r.srcOffset || 0;
					const dO = r.dstOffset || 0;
					const size = r.size;
					if (!(so >= 0 && dO >= 0 && size >= 0 && so + size <= sb.size && dO + size <= db.size)) throw new Error("buffer copy out of range");
					if (!(so % 4) && !(dO % 4)) {
						// WebGPU copies whole words: the aligned part directly, an unaligned tail exactly (byteCopy)
						const head = alignDown(size, 4);
						if (head) this.enc.copyBufferToBuffer(s, so, d, dO, head);
						if (size % 4) this.byteCopy(s, so + head, d, dO + head, size % 4);
					} else this.byteCopy(s, so, d, dO, size);
				}
				break;
			}
			case "vkCmdCopyBufferToImage":
				this.outside();
				for (const r of k.regions || []) this.copyBufImg(true, k.srcBuffer, k.dstImage, r);
				break;
			case "vkCmdCopyImageToBuffer":
				this.outside();
				for (const r of k.regions || []) this.copyBufImg(false, k.dstBuffer, k.srcImage, r);
				break;
			case "vkCmdCopyImage": {
				this.outside();
				const s = this.c.get(k.srcImage, "image");
				const d = this.c.get(k.dstImage, "image");
				for (const r of k.regions || []) this.copyImg(s, d, r);
				break;
			}
			case "vkCmdBlitImage":
				this.outside();
				this.blit(k);
				break;
			case "vkCmdResolveImage":
				this.outside();
				this.resolve(k);
				break;
			case "vkCmdClearColorImage":
				this.outside();
				this.clearImage(k.image, k.ranges, k.color, undefined);
				break;
			case "vkCmdClearDepthStencilImage":
				this.outside();
				this.clearImage(k.image, k.ranges, undefined, k.depthStencil || {});
				break;
			case "vkCmdClearAttachments":
				if (this.rp && this.rp.layers > 1) {
					// each layer of the rects' range, one at a time
					const rects = k.rects || [];
					const top = Math.min(this.rp.layers, Math.max(0, ...rects.map((r: any) => (r.baseArrayLayer || 0) + (r.layerCount ?? 1))));
					for (let l = 0; l < top; l++) {
						const rs = rects.filter((r: any) => l >= (r.baseArrayLayer || 0) && l < (r.baseArrayLayer || 0) + (r.layerCount ?? 1));
						if (!rs.length) continue;
						this.toLayer(l);
						this.clearAttachments({ ...k, rects: rs });
					}
				} else this.clearAttachments(k);
				break;
			case "vkCmdUpdateBuffer": {
				this.outside();
				const data = Uint8Array.from(k.data || []);
				const size = (data.length + 3) & ~3;
				const padded = new Uint8Array(size);
				padded.set(data);
				const off = this.up.alloc(padded, 4);
				this.enc.copyBufferToBuffer(this.up.buf, off, this.buffer(k.dstBuffer).buf, k.dstOffset || 0, size);
				break;
			}
			case "vkCmdFillBuffer": {
				this.outside();
				const b = this.buffer(k.dstBuffer);
				const off = k.dstOffset || 0;
				const size = isWhole(k.size) ? alignDown(b.size - off, 4) : k.size;
				if (!(off >= 0 && size >= 0 && off + size <= b.buf.size)) throw new Error("fill out of range");
				if (!k.data) this.enc.clearBuffer(b.buf, off, size);
				else {
					const words = new Uint32Array(size >> 2).fill(k.data >>> 0);
					const src = this.up.alloc(new Uint8Array(words.buffer), 4);
					this.enc.copyBufferToBuffer(this.up.buf, src, b.buf, off, size);
				}
				break;
			}
			default:
				throw new Error("unsupported command");
		}
	}
}

/**
 * Replay a submit; resolves when the GPU has finished it. A command that
 * cannot be encoded throws VkDeviceLost naming it (the submit is dropped).
 */
export function runSubmit(c: Conn, cmds: any[]): Promise<void> {
	if (!Array.isArray(cmds)) throw new VkDeviceLost("cmds is not an array");
	const t0 = performance.now();
	const ex = new Exec(c, cmds);
	const abandon = (what: string, e: unknown) => {
		try {
			if (ex.pass) ex.pass.end();
		} catch {}
		try {
			ex.up.buf.unmap();
			ex.up.buf.destroy();
		} catch {}
		for (const t of ex.scratch) {
			try {
				t.destroy();
			} catch {}
		}
		c.stats.encodeMs += performance.now() - t0;
		return new VkDeviceLost(`${what}: ${(e as Error)?.message ?? e}`);
	};
	for (let i = 0; i < cmds.length; i++) {
		const k = cmds[i];
		ex.index = i;
		try {
			if (!k || typeof k !== "object" || typeof k.c !== "string") throw new Error("bad command");
			ex.run(k);
		} catch (e) {
			throw abandon(`command ${i} (${typeof k?.c === "string" ? k.c.slice(0, 64) : "?"})`, e);
		}
	}
	try {
		if (ex.pass) ex.endPass();
		// linear-tiling images the commands wrote: their texels into the
		// buffer the guest reads back (graphics/kwvk/PROTOCOL.md, Amendments, "Linear-tiling images")
		const lin = new Set<LinearTexels>();
		for (const k of cmds) {
			for (const id of [k?.dstImage, k?.c === "vkCmdClearColorImage" ? k.image : undefined]) {
				const o = id ? c.objs.get(id) : undefined;
				if (o?.t === "image" && o.linear) lin.add(o.linear);
			}
		}
		for (const l of lin) linearCopy(ex.enc, l, false);
		c.stats.linearCopies += lin.size;
	} catch (e) {
		throw abandon("the end of the command list", e);
	}
	ex.up.buf.unmap();
	c.dev.queue.submit([ex.enc.finish()]);
	ex.up.buf.destroy();
	c.stats.encodeMs += performance.now() - t0;
	const done = c.dev.queue.onSubmittedWorkDone();
	if (ex.scratch.length) done.then(() => ex.scratch.forEach((t) => t.destroy()));
	return done;
}

/**
 * Resolve the queries of pool p in [first, first + n) that the query set
 * holds values of into p.results, with a resolveQuerySet per set. Queries are
 * resolved when they are read (getQueryPoolResults, vkCmdCopyQueryPoolResults),
 * not by the submits that wrote them: WebGPU converts timestamps to
 * nanoseconds at the resolve, and a backend's conversion may change between
 * resolves (Dawn on Metal refines its tick period while it runs), so the
 * timestamps of one read, whichever submits wrote them, take one conversion.
 * The resolve buffer goes to `scratch` (destroyed by the caller).
 */
export function resolveQueries(c: Conn, enc: any, p: any, first: number, n: number, scratch: any[]): void {
	if (!p.kind || first < 0) return;
	// a resolve per query set (querySetOf)
	for (let from = first; from < first + n; ) {
		const end = Math.min(first + n, (Math.floor(from / MAX_QUERIES) + 1) * MAX_QUERIES);
		let lo = -1, hi = -1;
		for (let i = from; i < end; i++) {
			if (!p.written[i]) continue;
			if (lo < 0) lo = i;
			hi = i;
		}
		from = end;
		if (lo < 0) continue;
		const buf = c.dev.createBuffer({ size: (hi - lo + 1) * 8, usage: BU.QUERY_RESOLVE | BU.COPY_SRC, label: "kwvk query resolve" });
		scratch.push(buf);
		enc.resolveQuerySet(querySetOf(c, p, lo), lo % MAX_QUERIES, hi - lo + 1, buf, 0);
		// only the written runs: the others between them may hold values from before a reset
		for (let i = lo; i <= hi; ) {
			if (!p.written[i]) {
				i++;
				continue;
			}
			let j = i;
			while (j + 1 <= hi && p.written[j + 1]) j++;
			enc.copyBufferToBuffer(buf, (i - lo) * 8, p.results, i * 8, (j - i + 1) * 8);
			i = j + 1;
		}
	}
}

// --- helper pipelines --------------------------------------------------------

/** A compute pipeline that does nothing (the dispatch that keeps a timestamp's pass from being empty). */
function nopPipeline(c: Conn): any {
	let h = c.r.helpers.get("nop");
	if (h) return h;
	const module = c.dev.createShaderModule({ code: "@compute @workgroup_size(1) fn main() {}" });
	h = c.dev.createComputePipeline({ layout: c.dev.createPipelineLayout({ bindGroupLayouts: [] }), compute: { module, entryPoint: "main" } });
	c.r.helpers.set("nop", h);
	return h;
}

/**
 * prepareFans' rewrite: one invocation walks a fan draw's indices (u16 or
 * u32 words of `src` from byte `start`) and writes (first, previous,
 * current) for each vertex past a fan's second; a restart index (with
 * restart on) starts a new fan; the slots left over are degenerate.
 */
function fanPipeline(c: Conn): any {
	let h = c.r.helpers.get("fanlists");
	if (h) return h;
	const dev = c.dev;
	const module = dev.createShaderModule({
		code: `
struct P { start: u32, count: u32, isz: u32, restart: u32, words: u32, pad0: u32, pad1: u32, pad2: u32 }
@group(0) @binding(0) var<storage, read> src: array<u32>;
@group(0) @binding(1) var<storage, read_write> dst: array<u32>;
@group(0) @binding(2) var<uniform> p: P;
fn index(k: u32) -> u32 {
	let b = p.start + k * p.isz;
	let w = b >> 2u;
	if (w >= p.words) { return 0u; }
	if (p.isz == 2u) { return (src[w] >> ((b & 2u) * 8u)) & 0xffffu; }
	return src[w];
}
@compute @workgroup_size(1) fn main() {
	let rv = select(0xffffffffu, 0xffffu, p.isz == 2u);
	var o = 0u;
	var have = 0u;
	var first = 0u;
	var prev = 0u;
	for (var k = 0u; k < p.count; k++) {
		let v = index(k);
		if (p.restart != 0u && v == rv) { have = 0u; continue; }
		if (have == 0u) { first = v; }
		if (have >= 2u) {
			dst[o] = first;
			dst[o + 1u] = prev;
			dst[o + 2u] = v;
			o += 3u;
		}
		prev = v;
		have += 1u;
	}
	for (; o < 3u * (p.count - 2u); o++) { dst[o] = first; }
}`,
		label: "kwvk fan lists",
	});
	const bgl = dev.createBindGroupLayout({
		entries: [
			{ binding: 0, visibility: 4, buffer: { type: "read-only-storage" } },
			{ binding: 1, visibility: 4, buffer: { type: "storage" } },
			{ binding: 2, visibility: 4, buffer: { type: "uniform" } },
		],
	});
	const pipeline = dev.createComputePipeline({ layout: dev.createPipelineLayout({ bindGroupLayouts: [bgl] }), compute: { module, entryPoint: "main" } });
	h = { pipeline, bgl };
	c.r.helpers.set("fanlists", h);
	return h;
}

/** The triangles n vertices or indices make: a list (3), a strip (4) or a fan (5). */
function triangles(topology: number, n: number): number {
	return topology === 3 ? Math.floor(n / 3) : Math.max(0, n - 2);
}

/** The compute pass that writes the edges of indexed triangles as a line list (Exec.prepareFans); a restart index leaves the triangles it is in degenerate. */
function wirePipeline(c: Conn): any {
	let h = c.r.helpers.get("wire");
	if (h) return h;
	const bgl = fanPipeline(c).bgl;
	const module = c.dev.createShaderModule({
		code: `
struct P { start: u32, count: u32, isz: u32, restart: u32, words: u32, topology: u32, tris: u32, pad: u32 }
@group(0) @binding(0) var<storage, read> src: array<u32>;
@group(0) @binding(1) var<storage, read_write> dst: array<u32>;
@group(0) @binding(2) var<uniform> p: P;
fn index(k: u32) -> u32 {
	let b = p.start + k * p.isz;
	let w = b >> 2u;
	if (w >= p.words) { return 0u; }
	if (p.isz == 2u) { return (src[w] >> ((b & 2u) * 8u)) & 0xffffu; }
	return src[w];
}
@compute @workgroup_size(64) fn main(@builtin(global_invocation_id) id: vec3u) {
	let t = id.y * 65536u + id.x;
	if (t >= p.tris) { return; }
	let at = select(t, 3u * t, p.topology == 3u);
	var a = index(select(at, 0u, p.topology == 5u));
	var b = index(at + 1u);
	var c = index(at + 2u);
	let rv = select(0xffffffffu, 0xffffu, p.isz == 2u);
	if (p.restart != 0u && (a == rv || b == rv || c == rv)) { a = 0u; b = 0u; c = 0u; }
	let o = 6u * t;
	dst[o] = a;
	dst[o + 1u] = b;
	dst[o + 2u] = b;
	dst[o + 3u] = c;
	dst[o + 4u] = c;
	dst[o + 5u] = a;
}`,
		label: "kwvk wireframe",
	});
	h = { bgl, pipeline: c.dev.createComputePipeline({ layout: c.dev.createPipelineLayout({ bindGroupLayouts: [bgl] }), compute: { module, entryPoint: "main" } }) };
	c.r.helpers.set("wire", h);
	return h;
}

function byteCopyPipeline(c: Conn): any {
	let h = c.r.helpers.get("bytecopy");
	if (h) return h;
	const dev = c.dev;
	const module = dev.createShaderModule({
		code: `
struct P { srcOff: u32, dstOff: u32, size: u32, pad: u32 }
@group(0) @binding(0) var<storage, read> src: array<u32>;
@group(0) @binding(1) var<storage, read_write> dst: array<u32>;
@group(0) @binding(2) var<uniform> p: P;
fn srcByte(i: u32) -> u32 { let b = p.srcOff + i; return (src[b >> 2u] >> ((b & 3u) * 8u)) & 0xffu; }
@compute @workgroup_size(64) fn main(@builtin(global_invocation_id) id: vec3u) {
	let w = (p.dstOff >> 2u) + id.x;
	if (w * 4u >= p.dstOff + p.size) { return; }
	var v = dst[w];
	for (var k = 0u; k < 4u; k++) {
		let b = w * 4u + k;
		if (b >= p.dstOff && b < p.dstOff + p.size) {
			v = (v & ~(0xffu << (k * 8u))) | (srcByte(b - p.dstOff) << (k * 8u));
		}
	}
	dst[w] = v;
}
`,
	});
	const bgl = dev.createBindGroupLayout({
		entries: [
			{ binding: 0, visibility: 4, buffer: { type: "read-only-storage" } },
			{ binding: 1, visibility: 4, buffer: { type: "storage" } },
			{ binding: 2, visibility: 4, buffer: { type: "uniform" } },
		],
	});
	const pipeline = dev.createComputePipeline({ layout: dev.createPipelineLayout({ bindGroupLayouts: [bgl] }), compute: { module, entryPoint: "main" } });
	h = { pipeline, bgl };
	c.r.helpers.set("bytecopy", h);
	return h;
}

/** sumParts' addition: each count (64 bits) onto its slot's sum. */
function sumPipeline(c: Conn): any {
	let h = c.r.helpers.get("querysums");
	if (h) return h;
	const dev = c.dev;
	const module = dev.createShaderModule({
		code: `
@group(0) @binding(0) var<storage, read> counts: array<vec2u>;
@group(0) @binding(1) var<storage, read> slots: array<u32>;
@group(0) @binding(2) var<storage, read_write> sums: array<vec2u>;
@compute @workgroup_size(1) fn main() {
	for (var i = 0u; i < arrayLength(&slots); i++) {
		let a = sums[slots[i]];
		let lo = a.x + counts[i].x;
		sums[slots[i]] = vec2u(lo, a.y + counts[i].y + select(0u, 1u, lo < a.x));
	}
}`,
		label: "kwvk query sums",
	});
	const bgl = dev.createBindGroupLayout({ entries: [0, 1, 2].map((binding) => ({ binding, visibility: 4, buffer: { type: binding < 2 ? "read-only-storage" : "storage" } })) });
	const pipeline = dev.createComputePipeline({ layout: dev.createPipelineLayout({ bindGroupLayouts: [bgl] }), compute: { module, entryPoint: "main" } });
	h = { pipeline, bgl };
	c.r.helpers.set("querysums", h);
	return h;
}

/** widenCopy's conversion: packed bytes (app) to the wider texels (wide), or back. */
function widenPipeline(c: Conn, toImage: boolean, widen: string): any {
	const key = `widen:${toImage}:${widen}`;
	let h = c.r.helpers.get(key);
	if (h) return h;
	const dev = c.dev;
	const srgb8 = widen === "srgb8";
	// "pack:": [first bit, bits] of each channel
	const pack = widen.startsWith("pack:") ? widen.slice(5).split(",").map((f) => f.split(".").map(Number) as [number, number]) : undefined;
	// the wide texel from the packed one at byte b, and the packed byte k of the texel at word i
	const store = pack ? `let v = byte(b) | (byte(b + 1u) << 8u);
	wide[row + id.x] = pack4x8unorm(vec4f(${pack.map(([at, n]) => `f32((v >> ${at}u) & ${2 ** n - 1}u) / ${2 ** n - 1}.0`).join(", ")}${pack.length < 4 ? ", 1.0" : ""}));` : srgb8 ? `var v = 0xff000000u | byte(b);
	if (p.n > 1u) { v |= byte(b + 1u) << 8u; }
	wide[row + id.x] = v;` : `for (var k = 0u; k < p.n / 2u; k++) {
		let v = byte(b + k * 2u) | (byte(b + k * 2u + 1u) << 8u);
		wide[row + id.x * (p.n / 2u) + k] = bitcast<u32>(f32(v) / 65535.0);
	}`;
	const load = pack ? `(${pack.map(([at, n], i) => `(u32(round(unpack4x8unorm(wide[row + x])[${i}] * ${2 ** n - 1}.0)) << ${at}u)`).join(" | ")}) >> (k * 8u)` : srgb8 ? "wide[row + x] >> (k * 8u)" : "u32(round(clamp(bitcast<f32>(wide[row + x * (p.n / 2u) + k / 2u]), 0.0, 1.0) * 65535.0)) >> ((k & 1u) * 8u)";
	const module = dev.createShaderModule({
		code: `
struct P { off: u32, bpr: u32, rows: u32, n: u32, w: u32, h: u32, d: u32, pitch: u32 }
@group(0) @binding(0) var<storage, read_write> app: array<u32>;
@group(0) @binding(1) var<storage, read_write> wide: array<u32>;
@group(0) @binding(2) var<uniform> p: P;
${toImage ? `fn byte(b: u32) -> u32 { return (app[b >> 2u] >> ((b & 3u) * 8u)) & 0xffu; }
@compute @workgroup_size(64) fn main(@builtin(global_invocation_id) id: vec3u) {
	if (id.x >= p.w) { return; }
	let b = p.off + (id.z * p.rows + id.y) * p.bpr + id.x * p.n;
	let row = (id.z * p.h + id.y) * p.pitch;
	${store}
}` : `fn narrow(row: u32, x: u32, k: u32) -> u32 { return ${load}; }
@compute @workgroup_size(64) fn main(@builtin(global_invocation_id) id: vec3u) {
	let i = id.y * 65536u + id.x;
	if (i >= arrayLength(&app)) { return; }
	var v = app[i];
	for (var k = 0u; k < 4u; k++) {
		if (i * 4u + k < p.off) { continue; }
		let b = i * 4u + k - p.off;
		let row = b / p.bpr;
		let x = (b % p.bpr) / p.n;
		let y = row % p.rows;
		let z = row / p.rows;
		if (x >= p.w || y >= p.h || z >= p.d) { continue; }
		let t = narrow((z * p.h + y) * p.pitch, x, (b % p.bpr) % p.n);
		v = (v & ~(0xffu << (k * 8u))) | ((t & 0xffu) << (k * 8u));
	}
	app[i] = v;
}`}
`,
	});
	const bgl = dev.createBindGroupLayout({
		entries: [
			{ binding: 0, visibility: 4, buffer: { type: "storage" } },
			{ binding: 1, visibility: 4, buffer: { type: "storage" } },
			{ binding: 2, visibility: 4, buffer: { type: "uniform" } },
		],
	});
	const pipeline = dev.createComputePipeline({ layout: dev.createPipelineLayout({ bindGroupLayouts: [bgl] }), compute: { module, entryPoint: "main" } });
	h = { pipeline, bgl };
	c.r.helpers.set(key, h);
	return h;
}

/** `widen`: of a widened destination (vk-formats.ts), its kind and texel size: the texels take the values the narrow format would hold. */
function blitPipeline(c: Conn, format: string, linear: boolean, widen?: string): any {
	const key = `blit:${format}:${linear}:${widen}`;
	let h = c.r.helpers.get(key);
	if (h) return h;
	const dev = c.dev;
	const store = !widen ? "c" : widen.startsWith("pack:") ? (widen.split(",").length < 4 ? "vec4f(c.rgb, 1.0)" : "c") : widen.startsWith("unorm16") ? "round(clamp(c, vec4f(0.0), vec4f(1.0)) * 65535.0) / 65535.0" : `vec4f(c.r, ${widen === "srgb8:1" ? "0.0" : "c.g"}, 0.0, 1.0)`;
	const module = dev.createShaderModule({
		code: `
@group(0) @binding(0) var t: texture_2d<f32>;
@group(0) @binding(1) var s: sampler;
@group(0) @binding(2) var<uniform> u: vec4f;
struct VO { @builtin(position) p: vec4f, @location(0) uv: vec2f }
@vertex fn vs(@builtin(vertex_index) i: u32) -> VO {
	let c = vec2f(f32(i & 1u), f32(i >> 1u));
	var o: VO;
	o.p = vec4f(c.x * 2.0 - 1.0, 1.0 - c.y * 2.0, 0.0, 1.0);
	o.uv = mix(u.xy, u.zw, c);
	return o;
}
@fragment fn fs(v: VO) -> @location(0) vec4f { let c = textureSampleLevel(t, s, v.uv, 0.0); return ${store}; }
`,
	});
	const bgl = dev.createBindGroupLayout({
		entries: [
			{ binding: 0, visibility: 2, texture: { sampleType: linear ? "float" : "unfilterable-float" } },
			{ binding: 1, visibility: 2, sampler: { type: linear ? "filtering" : "non-filtering" } },
			{ binding: 2, visibility: 1, buffer: { type: "uniform" } },
		],
	});
	const pipeline = dev.createRenderPipeline({
		layout: dev.createPipelineLayout({ bindGroupLayouts: [bgl] }),
		vertex: { module, entryPoint: "vs" },
		fragment: { module, entryPoint: "fs", targets: [{ format }] },
		primitive: { topology: "triangle-strip" },
	});
	const sampler = dev.createSampler({ magFilter: linear ? "linear" : "nearest", minFilter: linear ? "linear" : "nearest" });
	h = { pipeline, bgl, sampler };
	c.r.helpers.set(key, h);
	return h;
}

function clearPipeline(c: Conn, sp: any, target: number, aspect: number): any {
	const key = `clear:${sp.key}:${target}:${aspect}`;
	let h = c.r.helpers.get(key);
	if (h) return h;
	const dev = c.dev;
	const outs: string[] = [];
	const sets: string[] = [];
	sp.colorFormats.forEach((f: string | null, i: number) => {
		if (!f) return;
		const kind = texFormatInfo(f)?.kind;
		const ty = kind === "uint" ? "vec4u" : kind === "sint" ? "vec4i" : "vec4f";
		outs.push(`@location(${i}) o${i}: ${ty}`);
		sets.push(`o.o${i} = bitcast<${ty}>(u.c);`);
	});
	const depth = !!sp.depthFormat && hasDepth(sp.depthFormat);
	if (depth) {
		outs.push("@builtin(frag_depth) d: f32");
		sets.push("o.d = u.d.x;");
	}
	const code = `
struct U { c: vec4u, d: vec4f }
@group(0) @binding(0) var<uniform> u: U;
@vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f {
	let c = vec2f(f32(i & 1u), f32(i >> 1u));
	return vec4f(c.x * 2.0 - 1.0, 1.0 - c.y * 2.0, 0.0, 1.0);
}
${outs.length ? `struct FO { ${outs.join(", ")} }
@fragment fn fs() -> FO { var o: FO; ${sets.join(" ")} return o; }` : "@fragment fn fs() {}"}
`;
	const module = dev.createShaderModule({ code });
	const bgl = dev.createBindGroupLayout({ entries: [{ binding: 0, visibility: 3, buffer: { type: "uniform" } }] });
	const desc: any = {
		layout: dev.createPipelineLayout({ bindGroupLayouts: [bgl] }),
		vertex: { module, entryPoint: "vs" },
		fragment: { module, entryPoint: "fs", targets: sp.colorFormats.map((f: string | null, i: number) => (f ? { format: f, writeMask: i === target ? 15 : 0 } : null)) },
		primitive: { topology: "triangle-strip" },
		multisample: { count: sp.samples },
	};
	if (sp.depthFormat) {
		const stencil = hasStencil(sp.depthFormat) && aspect & 4;
		const face = { compare: "always", passOp: stencil ? "replace" : "keep", failOp: "keep", depthFailOp: "keep" };
		desc.depthStencil = {
			format: sp.depthFormat,
			depthWriteEnabled: depth && !!(aspect & 2),
			depthCompare: "always",
			stencilFront: face,
			stencilBack: face,
			stencilWriteMask: stencil ? 0xff : 0,
		};
		if (!hasStencil(sp.depthFormat)) {
			delete desc.depthStencil.stencilFront;
			delete desc.depthStencil.stencilBack;
			delete desc.depthStencil.stencilWriteMask;
		}
	}
	h = { pipeline: dev.createRenderPipeline(desc), bgl };
	c.r.helpers.set(key, h);
	return h;
}
