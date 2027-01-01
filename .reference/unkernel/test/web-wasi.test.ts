// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// The Blob URL of a WASI program's Web Worker (js/web/wasi.ts), on stand-ins:
//
//   node --test test/web-wasi.test.ts
import { test, type TestContext } from "node:test";
import assert from "node:assert/strict";
import { inlineWasiUrl, spawnWebWasi } from "../js/web/wasi.ts";

/** Spawn an endpoint as the dist does, its worker's URL an inlined script's: the URLs made and revoked, and the worker. */
function spawn(t: TestContext) {
	const made: string[] = [], revoked: string[] = [];
	const create = URL.createObjectURL;
	t.mock.method(URL, "createObjectURL", (b: Blob) => {
		made.push(create(b));
		return made.at(-1)!;
	});
	t.mock.method(URL, "revokeObjectURL", (url: string) => void revoked.push(url));
	let worker: EventTarget | undefined;
	const g = globalThis as { Worker?: unknown };
	const had = g.Worker;
	t.after(() => { g.Worker = had; });
	g.Worker = class extends EventTarget {
		constructor() {
			super();
			worker = this;
			inlineWasiUrl(""); // the build puts this call in the constructor's arguments
		}
		postMessage() {}
		terminate() {}
	};
	const ep = spawnWebWasi();
	assert.equal(made.length, 1);
	return { ep, worker: worker!, made, revoked };
}

test("a WASI worker's Blob URL is revoked at its first message", (t) => {
	const { worker, made, revoked } = spawn(t);
	assert.deepEqual(revoked, []);
	worker.dispatchEvent(new MessageEvent("message", { data: { t: "log", msg: "" } }));
	assert.deepEqual(revoked, made);
});

test("a WASI worker's Blob URL is revoked when it is terminated before any message", (t) => {
	const { ep, made, revoked } = spawn(t);
	let exits = 0;
	ep.listen({ message() {}, error() {}, exit: () => exits++ });
	ep.terminate();
	assert.deepEqual(revoked, made);
	assert.equal(exits, 1);
});
