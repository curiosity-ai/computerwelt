// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Jeremy Su
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { spawnSync } from "node:child_process";
import { fileURLToPath, pathToFileURL } from "node:url";
import { test } from "node:test";

test("JIT names preserve TypeScript loading, unrelated imports and original code", async () => {
  const dir = await mkdtemp(join(tmpdir(), "kwemu-jit-names-"));
  try {
    const fixture = join(dir, "fixture.ts"), capture = join(dir, "modules");
    await writeFile(fixture, "export const value: number = 7;\n");
    const header = [0, 97, 115, 109, 1, 0, 0, 0];
    const type = [1, 9, 1, 96, 4, 126, 126, 126, 126, 1, 126];
    const functions = [3, 2, 1, 0];
    const body = [10, 6, 1, 4, 0, 32, 0, 11];
    const raw = [...header, ...type,
      2, 15, 1, 3, 101, 110, 118, 6, 109, 101, 109, 111, 114, 121, 2, 0, 0,
      ...functions, 7, 5, 1, 1, 102, 0, 0, ...body];
    const imported = [...header, ...type,
      2, 12, 1, 3, 101, 110, 118, 4, 104, 111, 115, 116, 0, 0,
      ...functions, 7, 5, 1, 1, 103, 0, 0, ...body];
    const script = `
      import assert from "node:assert/strict";
      assert.equal((await import(${JSON.stringify(pathToFileURL(fixture).href)})).value, 7);
      const other = new WebAssembly.Module(Uint8Array.from(${JSON.stringify(imported)}));
      assert.deepEqual(WebAssembly.Module.exports(other), [{ name: "g", kind: "function" }]);
      assert.equal(WebAssembly.Module.customSections(other, "name").length, 0);
      assert.equal(new WebAssembly.Instance(other, { env: { host: () => 99n } }).exports.g(0n, 0n, 0n, 0n), 99n);
      const bytes = Uint8Array.from(${JSON.stringify(raw)});
      const module = new WebAssembly.Module(bytes);
      const memory = new WebAssembly.Memory({ initial: 1 });
      assert.equal(new WebAssembly.Instance(module, { env: { memory } }).exports.f(7n, 0n, 0n, 0n), 7n);
      assert.equal(WebAssembly.Module.customSections(module, "name").length, 1);
      const bad = Uint8Array.from(${JSON.stringify(imported)});
      bad[bad.length - ${body.length} - 3] = 102; // Reserve f for generated entries.
      assert.throws(() => new WebAssembly.Module(bad), /unexpected function imports/);
    `;
    const result = spawnSync(process.execPath, ["--import", fileURLToPath(new URL("kwemu-jit-names.mjs", import.meta.url)),
      "--input-type=module", "--eval", script], { encoding: "utf8", env: { ...process.env, KWEMU_PROFILE_MODULES: capture } });
    assert.equal(result.signal, null, result.stderr);
    assert.equal(result.status, 0, result.stderr);
    const manifest = JSON.parse(await readFile(join(capture, "manifest.json"), "utf8"));
    assert.equal(manifest.codeUnmodified, true);
    assert.equal(manifest.modules.length, 1);
    const hash = createHash("sha256").update(Uint8Array.from(raw)).digest("hex");
    assert.equal(manifest.modules[0].sha256, hash);
    assert.deepEqual(await readFile(join(capture, hash + ".wasm")), Buffer.from(raw));
  } finally { await rm(dir, { recursive: true, force: true }); }
});
