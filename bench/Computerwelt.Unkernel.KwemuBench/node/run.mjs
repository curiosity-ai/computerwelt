// node run.mjs HARNESS.wasm GUEST.elf [jit] -- args...  : runs a guest under kwemu's wasm harness, prints ms and output
import { readFileSync } from "node:fs";
const [harnessPath, elfPath, mode, ...args] = process.argv.slice(2);
const jitOn = mode === "jit";
const { createJitHost } = await import("/home/user/computerwelt/artifacts/unkernel/test/kwemu-jit-host.mjs");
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
const ms = Number(process.hrtime.bigint() - t0) / 1e6;
console.log(JSON.stringify({ engine: "node" + (jitOn ? "" : "-nojit"), args, status, ms: Math.round(ms), out: out.trim().slice(0, 120), compiles: jit.stats.compiles }));
