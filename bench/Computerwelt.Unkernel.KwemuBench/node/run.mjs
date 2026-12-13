// node run.mjs HARNESS.wasm GUEST.elf [jit] -- args...  : runs a guest under kwemu's wasm harness, prints ms and output
// The JS JIT host is the kernel work tree's test/kwemu-jit-host.mjs, found from the harness's
// path (WORKTREE/zig-out/bin/HARNESS.wasm) unless KWEMU_JIT_HOST names it.
// BENCH_WINDOW_LOG=FILE appends the run's start and end, CLOCK_MONOTONIC ns (bench/codegen-compare).
import { appendFileSync, readFileSync } from "node:fs";
import path from "node:path";
import { pathToFileURL } from "node:url";
const [harnessPath, elfPath, mode, ...args] = process.argv.slice(2);
const jitOn = mode === "jit";
const jitHostPath = process.env.KWEMU_JIT_HOST ?? path.resolve(path.dirname(harnessPath), "../../test/kwemu-jit-host.mjs");
const { createJitHost } = await import(pathToFileURL(jitHostPath).href);
const jit = createJitHost({ available: jitOn });
let mem, out = "";
const imports = {
  env: {
    host_write: (fd, ptr, len) => { out += Buffer.from(new Uint8Array(mem.buffer, Number(ptr), Number(len))).toString(); },
    host_now_ns: () => Number(process.hrtime.bigint()),
  },
  unkernel: jit.imports,
};
const { instance } = await WebAssembly.instantiate(readFileSync(harnessPath), imports);
mem = instance.exports.memory; jit.attach(instance.exports);
const elf = readFileSync(elfPath);
const argBytes = Buffer.from(["kbench", ...args].join("\0") + "\0");
const buf = instance.exports.kwh_buf(BigInt(elf.length + argBytes.length));
new Uint8Array(mem.buffer, Number(buf), elf.length).set(elf);
new Uint8Array(mem.buffer, Number(buf) + elf.length, argBytes.length).set(argBytes);
const t0 = process.hrtime.bigint();
const status = instance.exports.kwh_run(BigInt(elf.length), BigInt(argBytes.length), 0);
const t1 = process.hrtime.bigint();
const ms = Number(t1 - t0) / 1e6;
if (process.env.BENCH_WINDOW_LOG) appendFileSync(process.env.BENCH_WINDOW_LOG, `${args.join(" ")}\t1\t${t0}\t${t1}\n`);
console.log(JSON.stringify({ engine: "node" + (jitOn ? "" : "-nojit"), args, status, ms: Math.round(ms), out: out.trim().slice(0, 120), compiles: jit.stats.compiles }));
