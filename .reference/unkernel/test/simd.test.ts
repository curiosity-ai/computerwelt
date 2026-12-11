// SPDX-License-Identifier: MIT
// Copyright (C) 2026 mizchi
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// The SDK's Wasm SIMD module (js/core/simd.ts): it loads, each export agrees
// with a plain loop, and the embedded bytes are the build of simd.zig. The
// callers' own paths are covered by test:block, test:net and test:display.
//
//   node --test test/simd.test.ts
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { getSimd, SIMD_SCRATCH_BYTES } from "../js/core/simd.ts";

const root = fileURLToPath(new URL("..", import.meta.url));

test("the SIMD module loads and its exports agree with plain loops", () => {
	const simd = getSimd();
	assert.ok(simd, "the SIMD module did not load");
	assert.equal(simd.scratch.length, SIMD_SCRATCH_BYTES);
	assert.equal(simd.scratch.byteOffset % 16, 0);
	assert.notEqual(simd.scratch.byteOffset, 0);

	simd.scratch.fill(0);
	assert.equal(simd.isZero(SIMD_SCRATCH_BYTES), 1);
	simd.scratch[SIMD_SCRATCH_BYTES - 1] = 1;
	assert.equal(simd.isZero(SIMD_SCRATCH_BYTES), 0);
	assert.equal(simd.isZero(SIMD_SCRATCH_BYTES - 64), 1);
	assert.equal(simd.isZero(100), 0, "a length not in 64-byte groups is refused");

	const bytes = Uint8Array.from({ length: SIMD_SCRATCH_BYTES }, (_, i) => (i * 73 + (i >>> 8)) & 255);
	for (const len of [0, 1, 15, 16, 17, 1500, 65535]) {
		simd.scratch.set(bytes);
		let sum = 0, i = 0;
		for (; i + 1 < len; i += 2) sum += (bytes[i]! << 8) | bytes[i + 1]!;
		if (i < len) sum += bytes[i]! << 8;
		assert.equal(simd.sum16(len) >>> 0, sum, `sum16(${len})`);
	}

	for (const opaque of [0, 0xff000000]) {
		simd.scratch.set(bytes);
		simd.rgba(SIMD_SCRATCH_BYTES, opaque);
		for (let i = 0; i < SIMD_SCRATCH_BYTES; i += 4) {
			const want = [bytes[i + 2], bytes[i + 1], bytes[i], opaque ? 255 : bytes[i + 3]];
			if (simd.scratch[i] !== want[0] || simd.scratch[i + 1] !== want[1] || simd.scratch[i + 2] !== want[2] || simd.scratch[i + 3] !== want[3])
				assert.fail(`rgba: pixel ${i / 4} is ${[...simd.scratch.subarray(i, i + 4)]}, not ${want}`);
		}
	}
});

const zig = process.env.ZIG ?? "zig";
const zigVersion = spawnSync(zig, ["version"], { encoding: "utf8" });
const noZig = zigVersion.status !== 0 ? `no ${zig} on PATH` :
	!zigVersion.stdout.startsWith("0.16.") ? `zig ${zigVersion.stdout.trim()}, not 0.16` : false;

test("the embedded module is what the build command in simd.ts makes of simd.zig", { skip: noZig }, () => {
	const source = readFileSync(path.join(root, "js/core/simd.ts"), "utf8");
	const command = source.match(/^\/\/ (zig build-exe (?:.*\\\n\/\/ )*.*)$/m)![1]!.replace(/\\\n\/\/ /g, " ").trim().split(/\s+/);
	const embedded = Uint8Array.from(source.match(/new Uint8Array\(\[([^\]]*)\]\)/)![1]!.split(",").filter((s) => s.trim()).map(Number));
	const dir = mkdtempSync(path.join(tmpdir(), "kw-simd-"));
	try {
		const out = path.join(dir, "simd.wasm");
		const args = command.slice(1).map((a) => (a.startsWith("-femit-bin=") ? `-femit-bin=${out}` : a));
		const r = spawnSync(zig, args, { cwd: root, encoding: "utf8" });
		assert.equal(r.status, 0, r.stderr);
		assert.deepEqual(new Uint8Array(readFileSync(out)), embedded);
	} finally {
		rmSync(dir, { recursive: true, force: true });
	}
});
