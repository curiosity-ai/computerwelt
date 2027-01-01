// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// A kernel on another thread than the renderer (the embedder's worker mode).
// The virtio-gpu device runs next to the kernel, its 3D side
// (VirglGpuBackend) there too, and the renderer (GpuRenderer) on the
// owner's thread. GxWorker is the kernel's half, connectOwner() the owner's
// (Gx.connect()); between them GxToOwner and GxToKernel, which the embedder
// carries as they are (GxChannel), in order.

import { VirglGpuBackend, type GpuInit, type GpuLink, type GpuRenderer, type GpuReply, type GpuRequest } from "./gl-gpu.ts";
import type { GxChannel, GxDeviceFactory } from "./host.ts";
import { virtioGpu } from "./virtio-gpu.ts";

/** What the owner tells the kernel's thread at the boot (Gx.workerSpec). */
export interface GxWorkerSpec {
	/** Offer the virtio-gpu device: 2D, or with 3D, whose renderer is on the owner. */
	gpu: false | "2d" | "virgl";
}

type GxToOwner =
	/** A command for the renderer (data transferred), answered by "reply" when it has a rid. */
	| { t: "call"; req: GpuRequest; rid?: number }
	/** The guest's first 3D use: load the renderer if it is not loaded or loading ("init" follows). */
	| { t: "start" }
	/** The driver reset the device. */
	| { t: "reset" };

type GxToKernel =
	/** The renderer's capsets and formats once it is up, or why there is none. */
	| { t: "init"; init?: GpuInit; error?: string }
	/** The answer to the "call" with that rid (a readback's bytes transferred). */
	| { t: "reply"; rid: number; reply: GpuReply };

const transferOf = (m: { data?: Uint8Array }) => (m.data ? [m.data.buffer as ArrayBuffer] : undefined);

/** @internal The owner's half: serves the renderer to the kernel's thread. Returns the receiver of its messages. */
export function connectOwner(gpu: GpuRenderer | undefined, channel: GxChannel): (data: unknown) => void {
	if (!gpu) return () => {};
	const post = (m: GxToKernel, transfer?: ArrayBuffer[]) => channel.post(m, transfer);
	gpu.init.then((init) => post({ t: "init", init }), (e: unknown) => post({ t: "init", error: (e as Error)?.message ?? String(e) }));
	return (data) => {
		const m = data as GxToOwner;
		switch (m.t) {
		case "call": {
			const { req, rid } = m;
			if (rid === undefined) gpu.post(req);
			else void Promise.resolve(gpu.call(req)).then((reply) => post({ t: "reply", rid, reply }, transferOf(reply)));
			break;
		}
		case "start":
			gpu.start();
			break;
		case "reset":
			gpu.reset();
			break;
		}
	};
}

/**
 * The half on the kernel's thread. Made before the boot, as the owner's
 * messages may come before its spec does. Commands go out from inside the
 * kernel's notify import.
 */
export class GxWorker {
	#link: GpuLink;
	#init!: { resolve: (init: GpuInit) => void; reject: (e: Error) => void };
	#replies = new Map<number, (r: GpuReply) => void>();
	#rid = 0;

	constructor(channel: GxChannel) {
		const post = (m: GxToOwner, transfer?: ArrayBuffer[]) => channel.post(m, transfer);
		const init = new Promise<GpuInit>((resolve, reject) => (this.#init = { resolve, reject }));
		init.catch(() => {});
		this.#link = {
			init,
			call: (req) => new Promise<GpuReply>((resolve) => {
				const rid = ++this.#rid;
				this.#replies.set(rid, resolve);
				post({ t: "call", req, rid }, transferOf(req));
			}),
			post: (req) => post({ t: "call", req }, transferOf(req)),
			start: () => post({ t: "start" }),
			reset: () => post({ t: "reset" }),
		};
	}

	/** A message of the owner's half. */
	receive(data: unknown): void {
		const m = data as GxToKernel;
		switch (m.t) {
		case "init":
			if (m.init) this.#init.resolve(m.init);
			else this.#init.reject(new Error(m.error ?? "no renderer"));
			break;
		case "reply": {
			const done = this.#replies.get(m.rid);
			this.#replies.delete(m.rid);
			done?.(m.reply);
			break;
		}
		}
	}

	/** The devices for the kernel here, from what the owner sent (Gx.workerSpec). */
	devices(spec: unknown): GxDeviceFactory[] {
		const s = spec as GxWorkerSpec | undefined;
		if (!s?.gpu) return [];
		return [virtioGpu(s.gpu === "virgl" ? (log) => new VirglGpuBackend(this.#link, log) : undefined)];
	}
}
