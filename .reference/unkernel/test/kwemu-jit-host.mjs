// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// Host side of kwemu's optional JIT imports (src/emu/jitcore.zig), for the
// tests and benchmarks: compiles each module synchronously against the
// instance's memory and installs its "f" into the requested slot of the
// exported __indirect_function_table (table64: BigInt indices), saving the
// stub that was there; kw_host_jit_free puts the stub back.
//
//   const jit = createJitHost({ eager, mem32, strict });
//   instantiate(..., { unkernel: jit.imports, ... }); jit.attach(instance.exports);
//
// available: caps bit 0 (false: kwemu never compiles, the interpreter alone
// runs); eager: caps bit 2 (compile on first entry); mem32: caps bit 1 (the module
// was lowered with wasm-opt --memory64-lowering); table: caps bit 4 (each
// module gets the instance's table as env.table; default true); simd: caps bit 5
// (kwemu may emit v128 code; default true, `KWEMU_JIT_SIMD=0` in the
// environment turns it off); fma: caps bit 6 with bit 5, if `fusedFma()`
// finds the engine's relaxed multiply-adds fused (kwemu may emit them;
// default true, `KWEMU_JIT_FMA=0` turns it off); tail: caps bit 7 (tail calls are cheap; default true,
// `KWEMU_JIT_TAIL=0` turns it off); v2: caps bit 8 (regions in module format v2,
// one function per cluster of members; `KWEMU_JIT_V2=1`); chain: caps bit 9 (modules
// enter the next module themselves; `KWEMU_JIT_CHAIN=1`); bit 10: the engine
// validates both wide multiply instructions; strict: a compile into a
// slot that is already installed is an error (it is legal after a second
// kw_cpu_init, which forgets its slots). Errors are collected in stats.errors.
// Every compile also calls the new f with cpu = 0, which must return 0 at
// once (what js/core/jit.ts does to have V8 compile it inside the call), and
// then the export kwemu_test_compile_hook, if the instance has one (the unit
// tests' stand-in for another CPU acting during a compile).
// KWEMU_JIT_DUMP=DIR keeps every module as DIR/NNNN.wasm (for wasm-dis).
import { writeFileSync } from "node:fs";
export function createJitHost({ available = true, eager = false, mem32 = false, strict = false, table: table_ = true, simd = process.env.KWEMU_JIT_SIMD !== "0", fma = process.env.KWEMU_JIT_FMA !== "0", tail = process.env.KWEMU_JIT_TAIL !== "0", v2 = process.env.KWEMU_JIT_V2 === "1", chain = process.env.KWEMU_JIT_CHAIN === "1" } = {}) {
  const fused = simd && fma && fusedFma();
  const wideMul = available && WebAssembly.validate(WIDE_MUL_PROBE);
  let mem, table, hook, big = true;
  const saved = new Map();
  const stats = { compiles: 0, frees: 0, failures: 0, bytes: 0, compileNs: 0n, errors: [] };
  const idx = (slot) => (big ? BigInt(slot) : slot);
  const imports = {
    kw_host_jit_caps: () => (available ? 1 : 0) | (mem32 ? 2 : 0) | (eager ? 4 : 0) | (table_ ? 16 : 0) | (simd ? 32 : 0) | (fused ? 64 : 0) | (tail ? 128 : 0) | (v2 ? 256 : 0) | (chain ? 512 : 0) | (wideMul ? 1024 : 0),
    kw_host_jit_compile(ptr, len, slot, flags) {
      const t0 = process.hrtime.bigint();
      try {
        if (!table) throw new Error("the module does not export __indirect_function_table");
        const bytes = new Uint8Array(mem.buffer, Number(ptr), Number(len)).slice();
        if (process.env.KWEMU_JIT_DUMP) writeFileSync(`${process.env.KWEMU_JIT_DUMP}/${String(stats.compiles).padStart(4, "0")}.wasm`, bytes);
        const inst = new WebAssembly.Instance(new WebAssembly.Module(bytes), { env: { memory: mem, table } });
        if (saved.has(slot)) {
          if (strict) stats.errors.push(`compile into installed slot ${slot}`);
        } else saved.set(slot, table.get(idx(slot)));
        table.set(idx(slot), inst.exports.f);
        // flags bit 0: f(cpu = 0) returns 0 at once (kw_emu.h), which a
        // kernel host calls to make a lazy engine compile f here. Every
        // module must have it.
        if (!(flags & 1)) stats.errors.push(`compile without flags bit 0 (slot ${slot})`);
        else if (inst.exports.f(0n, 0n, 0n, 0n) !== 0n) stats.errors.push(`f(0, 0, 0, 0) did not return 0 (slot ${slot})`);
        stats.compiles++;
        stats.bytes += Number(len);
        // The unit tests' stand-in for another CPU acting during the compile.
        hook?.();
        return 0;
      } catch (e) {
        stats.failures++;
        if (stats.errors.length < 20) stats.errors.push(`compile failed (slot ${slot}, ${Number(len)} bytes): ${e.message}`);
        return -1;
      } finally {
        stats.compileNs += process.hrtime.bigint() - t0;
      }
    },
    kw_host_jit_free(slot) {
      if (!saved.has(slot)) {
        stats.errors.push(`free of slot ${slot} that is not installed`);
        return;
      }
      table.set(idx(slot), saved.get(slot));
      saved.delete(slot);
      stats.frees++;
    },
  };
  return {
    imports,
    stats,
    installed: () => saved.size,
    attach(exports) {
      mem = exports.memory;
      table = exports.__indirect_function_table; // needed once kwemu compiles
      big = typeof table?.length === "bigint";
      hook = exports.kwemu_test_compile_hook;
    },
  };
}

// A function that uses both wide multiplies and drops both results of each.
const WIDE_MUL_PROBE = new Uint8Array([
  0, 97, 115, 109, 1, 0, 0, 0,
  1, 4, 1, 96, 0, 0,
  3, 2, 1, 0,
  10, 20, 1, 18, 0,
  66, 0, 66, 0, 0xfc, 0x15, 26, 26,
  66, 0, 66, 0, 0xfc, 0x16, 26, 26, 11,
]);

// f64x2/f32x4 relaxed_madd and relaxed_nmadd of three scalars splatted, lane
// 0 out: exports a (f64 madd), b (f64 nmadd), c (f32 madd), d (f32 nmadd).
// The same probe as js/core/jit.ts's jitFma.
function fmaBody(t, op) {
  const splat = t === 0x7c ? 0x14 : 0x13, lane = t === 0x7c ? 0x21 : 0x1f;
  const b = [0, 0x20, 0, 0xfd, splat, 0x20, 1, 0xfd, splat, 0x20, 2, 0xfd, splat, 0xfd, op, 2, 0xfd, lane, 0, 0x0b];
  return [b.length, ...b];
}
const FMA_PROBE = new Uint8Array([0, 97, 115, 109, 1, 0, 0, 0, 1, 15, 2, 0x60, 3, 0x7c, 0x7c, 0x7c, 1, 0x7c, 0x60, 3, 0x7d, 0x7d, 0x7d, 1, 0x7d,
  3, 5, 4, 0, 0, 1, 1, 7, 17, 4, 1, 97, 0, 0, 1, 98, 0, 1, 1, 99, 0, 2, 1, 100, 0, 3,
  10, 85, 4, ...fmaBody(0x7c, 0x87), ...fmaBody(0x7c, 0x88), ...fmaBody(0x7d, 0x85), ...fmaBody(0x7d, 0x86)]);

/** Whether the engine compiles relaxed SIMD with fused multiply-adds (x * x - y is 2^-54 and 2^-24 fused, 0 unfused). */
export function fusedFma() {
  try {
    const { a, b, c, d } = new WebAssembly.Instance(new WebAssembly.Module(FMA_PROBE)).exports;
    const x = 1 + 2 ** -27, y = 1 + 2 ** -26, fx = 1 + 2 ** -12, fy = 1 + 2 ** -11;
    return a(x, x, -y) === 2 ** -54 && b(x, x, y) === -(2 ** -54) && c(fx, fx, -fy) === 2 ** -24 && d(fx, fx, fy) === -(2 ** -24);
  } catch {
    return false;
  }
}
