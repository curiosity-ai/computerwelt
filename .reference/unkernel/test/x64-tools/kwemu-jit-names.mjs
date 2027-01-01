// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Jeremy Su
// Diagnostic preload: attach names to generated modules without changing code.
// KWEMU_PROFILE_MODULES=vendor/build/jit-modules node --import \
//   ./test/x64-tools/kwemu-jit-names.mjs test/x64-tools/x64-bench.mjs SPEC OUTPUT
// Set SPEC.diagnostic to a reason; all timings must be excluded.
import { createHash } from "node:crypto";
import { mkdirSync, readdirSync, writeFileSync } from "node:fs";
import { join } from "node:path";
const directory = process.env.KWEMU_PROFILE_MODULES;
if (!directory) throw new Error("KWEMU_PROFILE_MODULES is required");
mkdirSync(directory, { recursive: true });
if (readdirSync(directory).length) throw new Error("KWEMU_PROFILE_MODULES must be empty");
const modules = new Map();
const original = WebAssembly.Module;
const leb = (value) => {
  const out = [];
  do {
    const byte = value % 128;
    value = Math.floor(value / 128);
    out.push(byte | (value ? 128 : 0));
  } while (value);
  return out;
};
const str = (value) => {
  const bytes = Buffer.from(value);
  return [...leb(bytes.length), ...bytes];
};
WebAssembly.Module = new Proxy(original, {
  construct(target, args, newTarget) {
    const source = args[0];
    const raw = Buffer.from(ArrayBuffer.isView(source)
      ? Buffer.from(source.buffer, source.byteOffset, source.byteLength) : Buffer.from(source));
    let at = 8, count = 0, entry = false;
    const read = () => {
      let value = 0, scale = 1, byte;
      do {
        byte = raw[at++];
        if (byte === undefined) throw new Error("truncated section");
        value += (byte & 127) * scale;
        scale *= 128;
      } while (byte & 128);
      return value;
    };
    while (at < raw.length) {
      const id = raw[at++], size = read(), end = at + size;
      if (end > raw.length) throw new Error("truncated section payload");
      if (id === 3) count = read();
      if (id === 7 && read() === 1) {
        const length = read(), nameEnd = at + length;
        if (nameEnd >= end) throw new Error("truncated export name");
        const name = raw.toString("utf8", at, nameEnd);
        at = nameEnd;
        entry = name === "f" && raw[at] === 0;
      }
      at = end;
    }
    // The emitter exports only function f. Leave other modules alone:
    // Node's TypeScript loader also constructs a Wasm module synchronously.
    if (!count || !entry) return Reflect.construct(target, args, newTarget);
    const sha256 = createHash("sha256").update(raw).digest("hex");
    const names = [...leb(count)];
    for (let i = 0; i < count; i++) names.push(...leb(i), ...str(`kwjit_${sha256}_${i}`));
    const section = [...str("name"), 1, ...leb(names.length), ...names];
    const named = Buffer.concat([raw, Buffer.from([0, ...leb(section.length), ...section])]);
    const result = Reflect.construct(target, [named, ...args.slice(1)], newTarget);
    if (original.imports(result).some((entry) => entry.kind === "function"))
      throw new Error("unexpected function imports in generated JIT module");
    if (!modules.has(sha256)) {
      writeFileSync(join(directory, sha256 + ".wasm"), raw, { flag: "wx" });
      modules.set(sha256, { sha256, functions: count, originalBytes: raw.length, namedBytes: named.length });
    }
    return result;
  },
});
process.on("exit", () => writeFileSync(join(directory, "manifest.json"),
  JSON.stringify({ diagnostic: true, codeUnmodified: true, modules: [...modules.values()] }, null, 2) + "\n"));
