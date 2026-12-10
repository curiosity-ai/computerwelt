// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// The JIT host's capabilities (js/core/jit.ts), without a kernel.
//
//   node --test test/jit.test.ts
import test from "node:test";
import assert from "node:assert/strict";
import { JitHost } from "../js/core/jit.ts";

const CAP_SHARED = 8;

function capsOf(memory: WebAssembly.Memory): number {
	const jit = new JitHost({ memory: () => memory, memory64: () => false });
	jit.attach({ __indirect_function_table: new WebAssembly.Table({ element: "anyfunc", initial: 1 }) });
	return jit.caps();
}

test("caps: a shared memory is shared also where the page hides SharedArrayBuffer (not cross-origin isolated)", () => {
	const g = globalThis as { SharedArrayBuffer?: SharedArrayBufferConstructor };
	const sab = g.SharedArrayBuffer;
	const shared = new WebAssembly.Memory({ initial: 1, maximum: 1, shared: true });
	const plain = new WebAssembly.Memory({ initial: 1, maximum: 1 });
	assert.equal(capsOf(shared) & CAP_SHARED, CAP_SHARED);
	assert.equal(capsOf(plain) & CAP_SHARED, 0);
	delete g.SharedArrayBuffer;
	try {
		assert.equal(capsOf(shared) & CAP_SHARED, CAP_SHARED, "JIT modules must import the memory as shared");
		assert.equal(capsOf(plain) & CAP_SHARED, 0);
	} finally {
		g.SharedArrayBuffer = sab;
	}
});

test("nudges: detached at once, except in SpiderMonkey (Firefox), whose collection would keep a detached one", () => {
	const g = globalThis as { ArrayBuffer: unknown };
	const RealArrayBuffer = ArrayBuffer;
	const nav = Object.getOwnPropertyDescriptor(globalThis, "navigator");
	const made: number[] = [];
	let detached = 0;
	// Record the prompts instead of allocating them.
	g.ArrayBuffer = class {
		constructor(n: number) {
			made.push(n);
		}
		transfer(): void {
			detached++;
		}
	};
	// Not attached: every compile prompts (retainedNudge 0) and then fails.
	const prompt = (): void => {
		const jit = new JitHost({ memory: () => new WebAssembly.Memory({ initial: 1 }), memory64: () => false, retainedNudge: 0 });
		jit.compile(0, 0, 1);
		jit.compile(0, 0, 1);
		assert.equal(jit.stats.gcNudges, 2);
	};
	try {
		prompt();
		assert.deepEqual([made.length, detached], [2, 2], "detached here");
		Object.defineProperty(globalThis, "navigator", {
			value: { userAgent: "Mozilla/5.0 (X11; Linux x86_64; rv:164.0) Gecko/20100101 Firefox/164.0" },
			configurable: true,
		});
		prompt();
		assert.deepEqual([made.length, detached], [4, 2], "not detached in Firefox");
		assert.deepEqual(made, Array(4).fill(64 * 2 ** 20));
	} finally {
		g.ArrayBuffer = RealArrayBuffer;
		if (nav) Object.defineProperty(globalThis, "navigator", nav);
		else delete (globalThis as { navigator?: unknown }).navigator;
	}
});
