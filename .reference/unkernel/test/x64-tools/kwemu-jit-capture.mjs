// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Jeremy Su
// Diagnostic preload for synchronous Wasm JIT compilation failures:
// KWEMU_JIT_CAPTURE_DIR=vendor/build/jit-failures node --import \
//   ./test/x64-tools/kwemu-jit-capture.mjs test/x64-tools/x86-kernel-bench.mjs SPEC OUTPUT
// Keep diagnostic timings separate from performance acceptance runs.
import { mkdirSync, writeFileSync } from "node:fs";
import { join } from "node:path";

const output = process.env.KWEMU_JIT_CAPTURE_DIR ?? "vendor/build/jit-failures";
mkdirSync(output, { recursive: true });
const stamp = `${Date.now()}-${process.pid}`;
let sequence = 0;
const Module = WebAssembly.Module;
// A proxy retains the original prototype and instanceof behavior for modules
// also produced by WebAssembly.compile. Successful construction is unchanged.
WebAssembly.Module = new Proxy(Module, {
	construct(target, args, newTarget) {
		try { return Reflect.construct(target, args, newTarget); }
		catch (error) {
			const name = join(output, `${stamp}-${sequence++}`);
			try {
				const source = args[0];
				const bytes = ArrayBuffer.isView(source)
					? Buffer.from(source.buffer, source.byteOffset, source.byteLength) : Buffer.from(source);
				writeFileSync(name + ".wasm", bytes, { flag: "wx" });
				writeFileSync(name + ".txt", String(error) + "\n", { flag: "wx" });
			} catch (captureError) {
				process.stderr.write(`Wasm failure capture: ${captureError}\n`);
			}
			throw error;
		}
	},
});
