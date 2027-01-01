// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// Runs the kwemu unit tests built as wasm64 with the JIT tier
// (src/tests_a64_wasm.zig + src/test_runner_wasm.zig, run by `zig build
// test`) against an eager JS JIT host, and checks the host's slot bookkeeping:
// every compile goes into a free slot, every free into an installed one,
// no module fails to compile, some modules carry branch hints (the data-TLB
// miss arms), and nothing is left installed at the end
// (each test's Machine.deinit resets the block cache).
// usage: node test/kwemu-unit-wasm.mjs <unit-test.wasm> [--name NAME]
//   --name: the label in the output (default a64)
// KWEMU_X64_JIT_FUZZ=N, KWEMU_X64_JIT_FUZZ_SEED=S: programs of the x86 JIT
//   fuzz (src/x64/jit/fuzz.zig) and the first one's seed (default 1)
import { readFile } from "node:fs/promises";
import { createJitHost } from "./kwemu-jit-host.mjs";

const dec = new TextDecoder();
const name = process.argv.includes("--name") ? process.argv[process.argv.indexOf("--name") + 1] : "a64";
const programs = Number(process.env.KWEMU_X64_JIT_FUZZ || 0);
const wasm = await WebAssembly.compile(await readFile(process.argv[2]));

/** An instance with its JIT host; `quiet` drops what it prints. */
async function boot(first, count, quiet = false) {
  const host = { jit: createJitHost({ eager: true, strict: true }), out: "", quiet };
  const { exports } = await WebAssembly.instantiate(wasm, {
    env: {
      host_write: (fd, ptr, len) => {
        const s = dec.decode(new Uint8Array(exports.memory.buffer, Number(ptr), Number(len)));
        if (fd !== 2) host.out += s;
        else if (!host.quiet) process.stderr.write(s);
      },
    },
    unkernel: host.jit.imports,
  });
  host.exports = exports;
  host.jit.attach(exports);
  exports.kwemu_test_fuzz?.(BigInt(count), BigInt(first));
  return host;
}

/** A program of the x86 JIT fuzz trapped: leave out instructions while it still does, and print it. */
async function reduceTrap(seed, count) {
  const nops = new Uint8Array(count);
  const trial = async () => {
    const host = await boot(seed, 1, true);
    new Uint8Array(host.exports.memory.buffer, Number(host.exports.kwemu_test_fuzz_nops()), count).set(nops);
    try {
      host.exports.run_tests();
    } catch {
      return host;
    }
  };
  for (let len = Math.max(1, count >> 1); len; len >>= 1) {
    for (let at = 0; at < count - 1; at += len) {
      const was = nops.slice();
      nops.fill(1, at, Math.min(at + len, count - 1));
      if (!(await trial())) nops.set(was);
    }
  }
  const host = await trial();
  if (!host) return;
  host.quiet = false;
  host.exports.kwemu_test_fuzz_print();
}

const host = await boot(process.env.KWEMU_X64_JIT_FUZZ_SEED || 1, programs);
const { jit } = host;
let failed;
try {
  failed = host.exports.run_tests();
} catch (e) {
  const last = host.out.split("\n").pop().split("\t")[0];
  const seed = last.includes("jit fuzz") ? host.exports.kwemu_test_fuzz_seed() : undefined;
  console.log(`FAIL ${name} unit (wasm64+jit): trapped in "${last}"${seed === undefined ? "" : ` (seed ${seed})`}: ${e.message}`);
  if (seed !== undefined) {
    console.log(e.stack);
    await reduceTrap(seed, host.exports.kwemu_test_fuzz_insns());
  }
  process.exit(1);
}
const { out } = host;
const lines = out.trim().split("\n").map((l) => l.split("\t"));
for (const [test, st] of lines) console.log(`${(st.startsWith("FAIL") ? st : st.padEnd(4))} wasm64+jit ${test}`);
const n = (p) => lines.filter(([, st]) => st?.startsWith(p)).length;
const s = jit.stats;
console.log(`${name} unit (wasm64+jit): ${n("ok")} passed, ${n("skip")} skipped, ${failed} failed; ` +
  `host: ${s.compiles} compiles, ${s.frees} frees, ${s.failures} compile failures, ${jit.installed()} left installed, ` +
  `${(Number(s.compileNs) / 1e6).toFixed(0)} ms compiling ${(s.bytes / 1024).toFixed(0)} KiB with ${s.hints} branch hints`);
for (const e of s.errors) console.log(`FAIL jit host: ${e}`);
if (jit.installed()) console.log("FAIL jit host: slots left installed");
// (A few programs of the fuzz alone may have none.)
const idle = !programs && (s.compiles === 0 || s.hints === 0);
if (idle) console.log("FAIL jit host: no module has branch hints");
if (failed || s.errors.length || jit.installed() || idle) process.exit(1);
