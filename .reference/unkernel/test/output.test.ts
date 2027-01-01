// SPDX-License-Identifier: MIT
// Copyright (C) 2026 ibisrat
// The console output backlog (js/core/output.ts) without a kernel.
//
//   node --test test/output.test.ts
import assert from "node:assert/strict";
import { test } from "node:test";
import { ConsoleOutput } from "../js/core/output.ts";

test("the backlog keeps the last MiB of output in order, and copies small chunks into blocks", async () => {
	const out = new ConsoleOutput();
	let heard = 0;
	out.listen(() => heard++);
	// 2 MiB in small chunks (the console's are mostly a byte or two), with a larger one now and then.
	const all = new Uint8Array(2 << 20);
	for (let i = 0; i < all.length; i++) all[i] = i * 7 + (i >> 8);
	let emitted = 0;
	for (let at = 0; at < all.length; emitted++) {
		const n = emitted % 1000 === 999 ? 1500 : 1 + emitted % 127;
		out.emit(all.slice(at, at + n));
		at += n;
	}
	assert.equal(heard, emitted, "listeners get every chunk");
	const stream = out.stream;
	out.close();
	const chunks: Uint8Array[] = [];
	for await (const c of stream) chunks.push(c);
	const kept = new Uint8Array(chunks.reduce((n, c) => n + c.length, 0));
	chunks.reduce((at, c) => (kept.set(c, at), at + c.length), 0);
	assert.ok(kept.length > (1 << 20) - 4096 && kept.length <= 1 << 20, `${kept.length} bytes kept`);
	assert.deepEqual(kept, all.subarray(all.length - kept.length), "the end of the output, in order");
	// A chunk costs some 230 bytes of heap besides its bytes, and a first read of many is slow.
	assert.ok(chunks.length < 1000, `${chunks.length} chunks for ${kept.length} bytes`);
});

test("a cancelled stream takes no more output; listeners still get it", async () => {
	const out = new ConsoleOutput();
	let heard = 0;
	out.listen(() => heard++);
	out.emit(Uint8Array.of(1));
	await out.stream.cancel();
	out.emit(Uint8Array.of(2));
	assert.equal(heard, 2);
	out.close();
});
