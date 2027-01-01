// SPDX-License-Identifier: MIT
// Copyright 2026 the unkernel contributors
// The owner's kick of CPU 0 in worker mode (worker-shared.ts, SharedOwner #ring()),
// and readFrame() around a "frame-buffer" message on its way (worker-devices.ts, FrameClient):
//
//   node --test test/worker-shared.test.ts
import test from "node:test";
import assert from "node:assert/strict";
import { FOURCC_XRGB8888, type DisplayMode } from "../js/core/display.ts";
import type { Kernel } from "../js/core/kernel.ts";
import { FrameClient } from "../js/core/worker-devices.ts";
import { newSharedControl, SharedOwner, SharedServer } from "../js/core/worker-shared.ts";
import type { FromWorker, ToWorker } from "../js/core/worker-protocol.ts";

const IDLE = 1; // the control block's word (worker-shared.ts)
const IPI_KICK = 1 << 27;
const IRQ_WORD = 8; // byte offset of CPU 0's pending word in the fake kernel memory

function owner(): { owner: SharedOwner; control: Int32Array; irq: Int32Array; posted: ToWorker[] } {
	const buffer = newSharedControl();
	const posted: ToWorker[] = [];
	const o = new SharedOwner(buffer, (msg) => posted.push(msg));
	const memory = new SharedArrayBuffer(64);
	o.kickThrough(memory, IRQ_WORD);
	return { owner: o, control: new Int32Array(buffer), irq: new Int32Array(memory, IRQ_WORD, 1), posted };
}

test("the kick bit is set only while the kernel runs, and kept with other bits", () => {
	const { owner: o, control, irq, posted } = owner();
	irq[0] = 1 << 24;
	o.resize(80, 24);
	assert.equal(irq[0], (1 << 24) | IPI_KICK);
	assert.deepEqual(posted, []);
	irq[0] = 0;
	Atomics.store(control, IDLE, 1); // waiting idle: a "kick" message instead
	o.resize(81, 24);
	assert.equal(irq[0], 0);
	assert.deepEqual(posted, [{ t: "kick" }]);
});

test("no kick bit after close(), and a late irq-share is ignored", () => {
	const { owner: o, irq } = owner();
	o.close();
	o.resize(80, 24);
	assert.equal(irq[0], 0);
	// Too short for a view at IRQ_WORD: taken, it would throw.
	assert.doesNotThrow(() => o.kickThrough(new SharedArrayBuffer(4), IRQ_WORD));
});

/** A FrameClient and the worker's SharedServer on a fake display; the worker's messages wait in `toOwner` until deliver(). */
function frames() {
	const buffer = newSharedControl();
	const toOwner: FromWorker[] = [], wants: number[] = [];
	const post = (msg: ToWorker) => { if (msg.t === "frame-want") wants.push(msg.id); };
	const client = new FrameClient(post, new SharedOwner(buffer, post));
	const server = new SharedServer(buffer, (msg) => toOwner.push(msg), () => {});
	const display = { mode: null as DisplayMode | null, stats: { attaches: 0, detaches: 0 }, pixels: () => pixels() };
	const pixels = () => new Uint8Array(display.mode!.stride * display.mode!.height).fill(display.mode!.width);
	server.attach({ kernel: { display, stats: { idles: 0, yields: 0, switches: 0 } } as unknown as Kernel, write() {}, resize() {}, evdev: undefined });
	return {
		client, server,
		/** The guest opens the display (null: closes it), as worker-serve.ts reports it. */
		setMode(width: number | null) {
			display.mode = width === null ? null : { width, height: 2, stride: width * 4, format: FOURCC_XRGB8888 };
			display.stats[display.mode ? "attaches" : "detaches"]++;
			server.onMode(display.mode);
			toOwner.push({ t: "display", mode: display.mode });
		},
		/** The worker answers "frame-want" messages, as worker-serve.ts does. */
		serveWants() {
			for (const id of wants.splice(0)) toOwner.push({ t: "frame", id, mode: display.mode, data: display.mode && pixels() });
		},
		/** The messages reach the owner, as in worker-host.ts. */
		deliver() {
			for (const m of toOwner.splice(0)) {
				if (m.t === "frame-buffer") client.adoptBuffer(m.buffer, m.cap);
				else if (m.t === "display") client.setMode(m.mode);
				else if (m.t === "frame") client.receive(m.id, m.mode, m.data);
				else if (m.t === "frame-ready") client.ready(m.id);
			}
		},
	};
}

/** What a read gave: "pending" if it was not answered. */
const settled = async (p: Promise<{ width: number; height: number; data: Uint8ClampedArray } | null>) => {
	const f = await Promise.race([p, new Promise<"pending">((r) => setImmediate(r, "pending"))]);
	return f && f !== "pending" ? [f.width, f.height, f.data[0]] : f;
};

test("readFrame() before the display's frame buffer arrived gives the frame, not null", async () => {
	const f = frames();
	f.setMode(4); // on its way: the owner asks by message
	const read = f.client.read();
	f.serveWants();
	f.deliver();
	f.server.poll();
	f.deliver();
	assert.deepEqual(await settled(read), [4, 2, 4]);
});

test("a later readFrame() answered through shared memory first does not end the earlier one with null", async () => {
	const f = frames();
	f.setMode(4);
	const first = f.client.read();
	f.deliver();
	const second = f.client.read();
	f.server.poll(); // before the worker's event loop takes the first one's message
	f.deliver();
	f.server.poll();
	f.deliver();
	assert.deepEqual([await settled(first), await settled(second)], [[4, 2, 4], [4, 2, 4]]);
});

test("readFrame() gives the frame when a larger display got no shared buffer meanwhile", async (t) => {
	const f = frames();
	f.setMode(4);
	f.deliver();
	const Shared = globalThis.SharedArrayBuffer;
	t.after(() => { globalThis.SharedArrayBuffer = Shared; });
	globalThis.SharedArrayBuffer = class { constructor() { throw new RangeError("no memory"); } } as never;
	f.setMode(8);
	globalThis.SharedArrayBuffer = Shared;
	const read = f.client.read();
	f.server.poll();
	f.deliver();
	f.serveWants();
	f.deliver();
	assert.deepEqual(await settled(read), [8, 2, 8]);
});

test("readFrame() gives null when no display is open, it closed meanwhile, or the kernel exited", async () => {
	const none = frames();
	const a = none.client.read();
	none.serveWants();
	none.deliver();
	assert.equal(await settled(a), null);

	const closed = frames();
	closed.setMode(4);
	const b = closed.client.read();
	closed.setMode(null);
	closed.serveWants();
	closed.deliver();
	closed.server.poll();
	closed.deliver();
	assert.equal(await settled(b), null);

	const exited = frames();
	exited.setMode(4);
	const c = exited.client.read();
	exited.serveWants();
	exited.deliver(); // asked again, through shared memory
	exited.client.close();
	assert.equal(await settled(c), null);
});
