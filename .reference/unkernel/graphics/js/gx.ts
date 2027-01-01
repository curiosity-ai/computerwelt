// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// Guest graphics of one machine, on its owner's thread: Gx makes what each
// option asks for and connects it. The embedder does the rest through it
// without knowing which graphics APIs there are (host.ts has what gx needs
// of the embedder):
//
//   new Gx(options, context)   before the boot: what can be had here
//   gx.devices                 the virtio devices, for a kernel on this thread, or
//   gx.workerSpec, connect()   for one on another thread (worker.ts GxWorker there)
//   gx.start(guest)            once the kernel runs: the hosts (gl, vk, va)
//   gx.frame()                 the display's picture while only the renderer has it
//   gx.shutdown()              the kernel exited

import { inlineGpuLink, VirglGpuBackend } from "./gl-gpu.ts";
import { prepareGl, startGl, type GlHost, type GlModuleSource, type GlOption, type GlPrep } from "./gl.ts";
import type { GxHosts } from "./handle.ts";
import type { GxChannel, GxDeviceFactory, GxFrame, GxGuest, GxLog } from "./host.ts";
import { prepareVa, startVa, type VaHost, type VaOption, type VaPrep } from "./va.ts";
import { virtioGpu, type VirtioGpuStats } from "./virtio-gpu.ts";
import { prepareVk, startVk, type VkHost, type VkOption, type VkPlatform, type VkPrep } from "./vk.ts";
import { connectOwner, type GxWorkerSpec } from "./worker.ts";

/** The graphics options of a machine (createKernel()'s). */
export interface GxOptions {
	/**
	 * A virtio-gpu device (kwvirtio, virtio-gpu.ts): the guest gets
	 * /dev/dri/card0 and renderD128 (driver virtio_gpu), and while a client
	 * has a framebuffer on its scanout, frame() and `display` show that
	 * instead of /dev/fb0's pixels. With `gl` too, where WebGL2 is (a
	 * browser), the device has 3D: the guest's Mesa renders through its
	 * virtio_gpu (virgl) driver on gl's renderer, and a GL client's scanout
	 * is presented from its texture (`gl.gpu.drawFrame()`; gl-gpu.ts).
	 * Otherwise it is 2D: KMS with dumb buffers. Implies `display` (whose
	 * size the scanout offers) when that is not given. Default false: no
	 * virtio device.
	 */
	gpu?: boolean;
	/**
	 * Guest GL (gl.ts, graphics/.agents/gl.md): the guest's Mesa renders through
	 * virglrenderer compiled to wasm on one WebGL2 context of this thread
	 * (an OffscreenCanvas; frames come back to the guest by readback). The
	 * module (virgl.mjs and virgl.wasm next to the web entry) is fetched only
	 * with `gl`, and only on the guest's first GL use (`gl.eager`: before the
	 * boot); the host listens on vsock port 1019 and starts the guest's
	 * forwarder (`kwbox vtest`) through kwtty, after which GL
	 * programs run with GALLIUM_DRIVER=virpipe LIBGL_ALWAYS_SOFTWARE=1
	 * (Debian: Mesa from apt). true, or options. Needs vsock and WebGL2:
	 * where there is none (Node) it is ignored with a log line, unless
	 * `renderer` gives one. With `gpu` the same renderer gives the virtio-gpu
	 * device 3D (see gpu). Default false.
	 */
	gl?: GlOption;
	/**
	 * Guest Vulkan (vk.ts, graphics/kwvk/PROTOCOL.md): the guest's ICD
	 * (/usr/lib/kw/libvulkan_kw.so, found by the Vulkan loader through
	 * /usr/share/vulkan/icd.d/kw_icd.json) sends Vulkan over vsock port 1018
	 * to a renderer on this thread's WebGPU device; SPIR-V is translated to
	 * WGSL by kwvk-naga.wasm (next to the web entry). The device, the
	 * renderer and the translator load only on the guest's first Vulkan
	 * instance. true, or options. Needs vsock and WebGPU: where there is no
	 * navigator.gpu (Node) it is ignored with a log line, unless `vk.device`
	 * gives a device. Default false.
	 */
	vk?: VkOption;
	/**
	 * Guest VA-API (va.ts, graphics/kwva/PROTOCOL.md): the guest's libva driver
	 * (kw_drv_video.so, which libva loads for the virtio-gpu device as
	 * virtio_gpu_drv_video.so) sends each picture over vsock port 1024 to a
	 * WebCodecs VideoDecoder on this thread and reads it back as NV12
	 * (VP9 profile 0, H.264, AV1 Main and HEVC Main where WebCodecs decodes
	 * them; decode only). Nothing is asked of WebCodecs before the
	 * guest's first connection. true, or options. Needs vsock and
	 * VideoDecoder: where there is none (Node) it is ignored with a log
	 * line. Default false.
	 */
	va?: VaOption;
}

/** The statistics of gx's virtio devices, by GxVirtioDevice.name. */
export interface GxDeviceStats {
	/** virtio-gpu (gpu option): commands, transfers, flushes. */
	gpu?: VirtioGpuStats;
}

/** The files the renderers load, where the embedder has them; each is loaded on the guest's first use. */
export interface GxAssets {
	/** The wasm GL renderer (virgl.mjs and its virgl.wasm, the `gl` option); without it `gl` needs a module or a renderer. */
	gl?: GlModuleSource;
	/** The Vulkan renderer's translator (kwvk-naga.wasm, the `vk` option); without it `vk` is ignored. */
	vk?: VkPlatform;
}

/** What the embedder tells before the boot. */
export interface GxContext {
	/** The guest will have a vsock that this thread serves (GxGuest.vsock). */
	vsock: boolean;
	/** The machine resumes a snapshot instead of booting. */
	restoring: boolean;
	assets?: GxAssets;
	log: GxLog;
}

export class Gx implements GxHosts {
	/** The virtio devices of a kernel on this thread. */
	readonly devices: readonly GxDeviceFactory[];
	/** The guest scans out through a device of gx, so the machine needs a display. */
	readonly needsDisplay: boolean;
	/** For a kernel on another thread: what GxWorker.devices() takes there (structured-cloneable). */
	readonly workerSpec: unknown;
	#log: GxLog;
	#glPrep: GlPrep | undefined;
	#vkPrep: VkPrep | undefined;
	#vaPrep: VaPrep | undefined;
	#gl: GlHost | undefined;
	#vk: VkHost | undefined;
	#va: VaHost | undefined;
	#down = false;

	/** Offers virgl before the guest probes the device; the renderers load on first use unless gl.eager is set. */
	constructor(opts: GxOptions, ctx: GxContext) {
		const { log, vsock, assets } = ctx;
		this.#log = log;
		this.#glPrep = prepareGl(opts.gl, !!opts.gpu, vsock, assets?.gl, log, ctx.restoring);
		this.#vkPrep = prepareVk(opts.vk, vsock, assets?.vk, log);
		this.#vaPrep = prepareVa(opts.va, vsock, log);
		const gpu = this.#glPrep?.gpu;
		this.needsDisplay = !!opts.gpu;
		this.devices = opts.gpu ? [virtioGpu(gpu && ((l) => new VirglGpuBackend(inlineGpuLink(gpu), l)))] : [];
		this.workerSpec = { gpu: gpu ? "virgl" : opts.gpu ? "2d" : false } satisfies GxWorkerSpec;
	}

	/** The video encoder can take the camera's frames by id: the embedder keeps them (GxGuest.camera) where it has a camera. */
	get wantsCameraFrames(): boolean {
		return !!this.#vaPrep && this.#vaPrep.opts.camera !== false;
	}

	/** For a kernel on another thread: `channel` carries to its GxWorker; returns the receiver of what that one posts. */
	connect(channel: GxChannel): (data: unknown) => void {
		return connectOwner(this.#glPrep?.gpu, channel);
	}

	/** The kernel runs: serve its guest. */
	start(guest: GxGuest): void {
		this.#gl = startGl(this.#glPrep, guest, this.#log);
		this.#vk = startVk(this.#vkPrep, guest.vsock, this.#log);
		this.#va = startVa(this.#vaPrep, guest.vsock, this.#log, this.#glPrep?.gpu, guest.camera);
		if (this.#down) this.shutdown(); // it exited meanwhile
	}

	get gl(): GlHost | undefined {
		return this.#gl;
	}

	get vk(): VkHost | undefined {
		return this.#vk;
	}

	get va(): VaHost | undefined {
		return this.#va;
	}

	/**
	 * The scanout as RGBA, read back from the renderer, while its picture is
	 * a texture there (null: it cannot be read now); undefined while the
	 * display has the picture itself, or none. `out` is reused when it fits.
	 */
	frame(out?: Uint8ClampedArray): GxFrame | null | undefined {
		const gpu = this.#glPrep?.gpu;
		return gpu?.scanout ? gpu.frame(out) : undefined;
	}

	/** The kernel exited. */
	shutdown(): void {
		this.#down = true;
		this.#gl?.shutdown();
		this.#vk?.shutdown();
		this.#va?.shutdown();
	}
}
