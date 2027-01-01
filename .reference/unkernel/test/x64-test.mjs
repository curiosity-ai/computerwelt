// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Jeremy Su
// zig build test-x64: the x86-64 and i386 guests (zig-out/guest/{x64,i386})
// run on this machine's CPU, the reference, and under kwemu's runners; stdout
// and status must match. Cases the host cannot run are skipped (SKIP lines):
// all of them on a host that is not Linux on x86-64 or lacks x86-64-v3, and
// those needing SHA-NI, RDRAND or similar on a CPU without them. Exit status:
// 0 when nothing failed (skips included), 1 otherwise. Environment:
// KWEMU_X64_TEST_JOBS (parallel runs), KWEMU_X64_TEST_FILTER (a substring of
// the guest names), KWEMU_X64_TEST_TIMEOUT (seconds for one process run,
// default 120 times the host's load per CPU when above 1; lockstep runs get
// four times as long), WASM_OPT (Binaryen's wasm-opt for wasm32+jit).
import { readFile, mkdtemp, rm } from "node:fs/promises";
import { existsSync, readFileSync } from "node:fs";
import { spawnSync } from "node:child_process";
import { availableParallelism, loadavg } from "node:os";
import { join, resolve } from "node:path";
import { tmpdir } from "node:os";
import { fileURLToPath } from "node:url";
import { Worker, isMainThread, parentPort, workerData } from "node:worker_threads";
import { createJitHost } from "./kwemu-jit-host.mjs";

const dec = new TextDecoder();
const env = { HOME: "/", PATH: "/bin", TERM: "dumb" };

/** Milliseconds for one process run (the main thread passes it to the workers). */
function runTimeout() {
  if (process.env.KWEMU_X64_TEST_TIMEOUT) {
    const s = Number(process.env.KWEMU_X64_TEST_TIMEOUT);
    if (!(s > 0)) throw new Error("KWEMU_X64_TEST_TIMEOUT must be a positive number of seconds");
    return s * 1000;
  }
  return 1000 * Math.round(120 * Math.max(1, loadavg()[0] / availableParallelism()));
}
const timeout = isMainThread ? runTimeout() : workerData.timeout;
const lockstepTimeout = 4 * timeout;

function spawnRun(file, args, opts, ms) {
  const p = spawnSync(file, args, { encoding: "utf8", timeout: ms, maxBuffer: 64 << 20, ...opts });
  let err = p.stderr ?? "";
  if (p.error?.code === "ETIMEDOUT") err += `\ntimed out after ${ms / 1000} s (KWEMU_X64_TEST_TIMEOUT)\n`;
  else if (p.error) err += `\n${p.error.message}\n`;
  return { status: p.status, out: p.stdout ?? "", err };
}

function runHost(elf, args) {
  return spawnRun(elf, args, { env }, timeout);
}

function runNative(prefix, elf, args) {
  return spawnRun(join(prefix, "bin", "kwemu-x64-harness"), ["--stats", elf, ...args], {}, timeout);
}

function runLockstep(prefix, elf, args) {
  return spawnRun(join(prefix, "bin", "kwemu-x64-harness"), ["--stats", "--lockstep", "1", elf, ...args], {}, lockstepTimeout);
}

// /proc/cpuinfo flag names. Every guest is built for x86-64-v3; the cases
// below also need these to give the reference output on the host.
const v3Flags = ["avx", "avx2", "bmi1", "bmi2", "fma", "f16c", "abm", "movbe", "xsave"];
const caseFlags = {
  cryptotest: ["sha_ni", "aes", "pclmulqdq"],
  // It prints whether CPUID reports x86-64-v3 with the crypto extensions
  // kwemu advertises (check_cpuid_v3).
  edgetest: ["sha_ni", "aes", "pclmulqdq", "rdrand", "rdseed", "fsgsbase"],
  "rng-audit": ["rdrand", "rdseed"],
};

// Guests that leave out, given the argument "amd", what an AMD CPU does
// otherwise than Intel's, which kwemu follows.
const amdGuests = new Set(["edgetest", "control-audit", "x87-fp-audit"]);

/** Why this host cannot be the reference at all, or null. */
function hostUnsupported() {
  if (process.platform !== "linux" || process.arch !== "x64")
    return `the host is ${process.platform}/${process.arch}: the physical CPU reference needs Linux on x86-64`;
  return null;
}

function hostFlags() {
  try {
    const line = readFileSync("/proc/cpuinfo", "utf8").split("\n").find((l) => l.startsWith("flags"));
    return line ? new Set(line.slice(line.indexOf(":") + 1).trim().split(/\s+/)) : null;
  } catch {
    return null;
  }
}

function hostIsAmd() {
  try {
    return /^vendor_id\s*:\s*(AuthenticAMD|HygonGenuine)$/m.test(readFileSync("/proc/cpuinfo", "utf8"));
  } catch {
    return false;
  }
}

async function runWasm(elf, args, module, jit = null, eagerRequired = false) {
  let out = "", err = "", mem;
  if (!jit && WebAssembly.Module.imports(module).some((i) => i.module === "unkernel")) jit = createJitHost({ available: false });
  const imports = {
    env: {
      host_write: (fd, ptr, len) => {
        const s = dec.decode(new Uint8Array(mem.buffer, Number(ptr), Number(len)));
        if (fd === 2) err += s; else out += s;
      },
      host_now_ns: () => Number(process.hrtime.bigint()),
      host_entropy: (ptr, len) => {
        crypto.getRandomValues(new Uint8Array(mem.buffer, Number(ptr), Number(len)));
        return 1;
      },
    },
  };
  if (jit) imports.unkernel = jit.imports;
  const inst = await WebAssembly.instantiate(module, imports);
  const ex = inst.exports;
  mem = ex.memory;
  jit?.attach(ex);
  const image = await readFile(elf);
  const argBytes = new TextEncoder().encode([elf, ...args].join("\0") + "\0");
  const total = image.length + argBytes.length;
  const ptr = Number(ex.kwh_buf(BigInt(total)));
  if (!ptr) throw new Error("image too large");
  new Uint8Array(mem.buffer, ptr, total).set(image);
  new Uint8Array(mem.buffer, ptr + image.length, argBytes.length).set(argBytes);
  const status = ex.kwh_run(BigInt(image.length), BigInt(argBytes.length), 1);
  if (jit) {
    const s = jit.stats;
    if (s.errors.length || s.failures > 0 || (eagerRequired && s.compiles === 0)) {
      if (s.failures > 0) err += `jit host: failures=${s.failures}\n`;
      if (eagerRequired && s.compiles === 0) err += `jit host: zero compiles in eager mode\n`;
      err += s.errors.map((e) => `jit host: ${e}\n`).join("");
      return { status: -1, out, err };
    }
    if (s.compiles) return { status, out, err, jit: `${s.compiles} compiled, ${(s.bytes / 1024).toFixed(0)} KiB, ${(Number(s.compileNs) / 1e6).toFixed(0)} ms` };
  }
  return { status, out, err };
}

if (!isMainThread) {
  const { prefix } = workerData;
  const wasmModule = workerData.wasmModule ?? await WebAssembly.compile(workerData.wasmBytes);
  const jitModule = workerData.jitModule ?? await WebAssembly.compile(workerData.jitBytes);
  const jit32Module = workerData.jit32Module ?? (workerData.jit32Bytes ? await WebAssembly.compile(workerData.jit32Bytes) : null);

  async function runMode(modeName, elf, args) {
    switch (modeName) {
      case "native": return runNative(prefix, elf, args);
      case "wasm64": return runWasm(elf, args, wasmModule);
      case "wasm64+jit": return runWasm(elf, args, jitModule, createJitHost({ eager: true, strict: true }), true);
      case "wasm64+jit/thr": return runWasm(elf, args, jitModule, createJitHost({ strict: true }), false);
      case "wasm32+jit": return runWasm(elf, args, jit32Module, createJitHost({ eager: true, mem32: true, strict: true }), true);
      case "wasm64+jit/nosimd": return runWasm(elf, args, jitModule, createJitHost({ eager: true, strict: true, simd: false }), true);
      case "wasm64+jit/notable": return runWasm(elf, args, jitModule, createJitHost({ eager: true, strict: true, table: false }), true);
      case "lockstep": return runLockstep(prefix, elf, args);
      default: throw new Error(`unknown mode: ${modeName}`);
    }
  }

  parentPort.on("message", async (msg) => {
    try {
      const result = msg.kind === "host"
        ? runHost(msg.elf, msg.args)
        : await runMode(msg.modeName, msg.elf, msg.args);
      parentPort.postMessage({ id: msg.id, result });
    } catch (error) {
      parentPort.postMessage({ id: msg.id, error: error?.stack ?? String(error) });
    }
  });
} else {
  const prefix = resolve(process.argv[2] ?? "zig-out");
  let ok = 0, skipped = 0;
  const jobs = Number(process.env.KWEMU_X64_TEST_JOBS ?? availableParallelism());
  if (!Number.isInteger(jobs) || jobs < 1) throw new Error("KWEMU_X64_TEST_JOBS must be a positive integer");

  const cases = [
    { dir: "x64", guest: "hello", args: ["x", "y z"], status: 42 },
    { dir: "x64", guest: "inttest", args: [], status: 0 },
    { dir: "x64", guest: "x87test", args: [], status: 0 },
    { dir: "x64", guest: "ssetest", args: [], status: 0 },
    { dir: "x64", guest: "avxtest", args: [], status: 0 },
    { dir: "x64", guest: "cryptotest", args: [], status: 0 },
    { dir: "x64", guest: "atomictest", args: [], status: 0 },
    { dir: "x64", guest: "edgetest", args: [], status: 0 },
    { dir: "x64", guest: "isa-audit", args: [], status: 0 },
    { dir: "x64", guest: "integer-audit", args: [], status: 0 },
    { dir: "x64", guest: "fp-audit", args: [], status: 0 },
    { dir: "x64", guest: "ed25519test", args: [], status: 0 },
    { dir: "x64", guest: "rng-audit", args: [], status: 0 },
    { dir: "x64", guest: "descriptor-audit", args: [], status: 0 },
    { dir: "x64", guest: "control-audit", args: [], status: 0 },
    { dir: "x64", guest: "x87-audit", args: [], status: 0 },
    { dir: "x64", guest: "x87-fp-audit", args: [], status: 0 },
    { dir: "x64", guest: "fpscalar", args: ["60"], status: 0 },
    { dir: "x64", guest: "intmem", args: ["40"], status: 0 },
    { dir: "x64", guest: "xstate-audit", args: [], status: 0 },
    { dir: "x64", guest: "string-audit", args: [], status: 0 },
    { dir: "i386", guest: "hello32", args: ["a", "b c"], status: 7 },
    { dir: "i386", guest: "ia32test", args: [], status: 0 },
    { dir: "i386", guest: "isa-audit", args: [], status: 0 },
    { dir: "i386", guest: "integer-audit", args: [], status: 0 },
    { dir: "i386", guest: "string-audit", args: [], status: 0 },
    { dir: "i386", guest: "fp-audit", args: [], status: 0 },
    { dir: "i386", guest: "fpscalar", args: ["60"], status: 0 },
    { dir: "i386", guest: "ed25519test", args: [], status: 0 },
    { dir: "i386", guest: "rng-audit", args: [], status: 0 },
    { dir: "i386", guest: "descriptor-audit", args: [], status: 0 },
    { dir: "i386", guest: "control-audit", args: [], status: 0 },
    { dir: "i386", guest: "x87-audit", args: [], status: 0 },
    { dir: "i386", guest: "x87-fp-audit", args: [], status: 0 },
    { dir: "i386", guest: "xstate-audit", args: [], status: 0 },
  ].filter((c) => !process.env.KWEMU_X64_TEST_FILTER || c.guest.includes(process.env.KWEMU_X64_TEST_FILTER));
  if (!cases.length) throw new Error("KWEMU_X64_TEST_FILTER selected no guests");

  let failed = 0;
  // Skip what this host cannot run as the reference.
  const unsupported = hostUnsupported();
  const flags = unsupported ? null : hostFlags();
  const amd = hostIsAmd();
  for (const c of cases) {
    if (amd && amdGuests.has(c.guest)) c.args = ["amd"];
    if (unsupported) c.skip = unsupported;
    else if (flags) {
      const missing = [...v3Flags, ...(caseFlags[c.guest] ?? [])].filter((f) => !flags.has(f));
      if (missing.length) c.skip = `the host CPU lacks ${missing.join(", ")} (the physical CPU reference needs ${v3Flags.some((f) => missing.includes(f)) ? "x86-64-v3" : "them"})`;
    }
  }

  for (const name of ["kwemu.o", "kwemu-jit.o"]) {
    const obj = await WebAssembly.compile(await readFile(join(prefix, "lib", name)));
    const bad = WebAssembly.Module.imports(obj).filter((i) => i.kind === "function" && !i.name.startsWith("kw_host_jit_"));
    if (bad.length) {
      failed++;
      console.log(`FAIL x64 ${name} imports functions: ${bad.map((i) => i.name).join(", ")}`);
    } else {
      ok++;
      console.log(`ok   x64 ${name} imports no functions`);
    }
  }

  const wasmBytes = await readFile(join(prefix, "bin", "kwemu-x64-harness.wasm"));
  const jitPath = join(prefix, "bin", "kwemu-x64-harness-jit.wasm");
  const jitBytes = await readFile(jitPath);
  const wasmModule = await WebAssembly.compile(wasmBytes);
  const jitModule = await WebAssembly.compile(jitBytes);

  let jit32Bytes = null, jit32Module = null, jit32Note = "";
  {
    const wasmOpt = process.env.WASM_OPT ?? fileURLToPath(new URL("../vendor/toolchain/binaryen/bin/wasm-opt", import.meta.url));
    if (!existsSync(wasmOpt)) jit32Note = `SKIP x64 wasm32+jit: ${wasmOpt} not found (set WASM_OPT)`;
    else {
      const dir = await mkdtemp(join(tmpdir(), "kwemu-x64-jit32-"));
      const out = join(dir, "kwemu-harness-jit32.wasm");
      const p = spawnSync(wasmOpt, ["-g", "--enable-memory64", "--enable-bulk-memory", "--enable-sign-ext", "--enable-nontrapping-float-to-int", "--enable-mutable-globals", "--enable-threads", "--memory64-lowering", "--table64-lowering", jitPath, "-o", out], { encoding: "utf8" });
      if (p.status !== 0) jit32Note = `FAIL x64 wasm-opt lowering: ${p.stderr}`;
      else {
        jit32Bytes = await readFile(out);
        jit32Module = await WebAssembly.compile(jit32Bytes);
      }
      await rm(dir, { recursive: true, force: true });
    }
  }

  function firstDiff(a, b) {
    const x = a.split("\n"), y = b.split("\n");
    for (let i = 0; i < Math.max(x.length, y.length); i++) {
      if (x[i] !== y[i]) return `line ${i + 1}: host ${JSON.stringify(x[i])}, kwemu ${JSON.stringify(y[i])}`;
    }
    return "";
  }

  function stats(r) {
    const m = /instret=(\d+).*MIPS=([\d.]+)/.exec(r.err);
    return (m ? `${(Number(m[1]) / 1e6).toFixed(2)}M insns, ${m[2]} MIPS` : "") + (r.jit ? `; jit: ${r.jit}` : "");
  }

  const modeNames = ["native", "wasm64", "wasm64+jit", "wasm64+jit/thr", "wasm64+jit/nosimd", "wasm64+jit/notable", "lockstep"];
  if (jit32Module) modeNames.splice(4, 0, "wasm32+jit");
  else skipped += cases.length;
  for (const c of cases) {
    if (!c.skip) continue;
    skipped += modeNames.length;
    console.log(`SKIP x64 ${c.dir}/${c.guest}: ${c.skip}`);
  }
  console.log(`x64: timeout ${timeout / 1000} s per run, ${lockstepTimeout / 1000} s per lockstep run`);
  const width = Math.max(...modeNames.map((m) => m.length));
  const wasm64Index = modeNames.indexOf("wasm64");

  const selfUrl = new URL(import.meta.url);
  let useBytes = false;
  function spawnPoolWorker() {
    if (!useBytes) {
      try {
        return new Worker(selfUrl, { workerData: { prefix, timeout, wasmModule, jitModule, jit32Module } });
      } catch {
        useBytes = true;
      }
    }
    return new Worker(selfUrl, { workerData: { prefix, timeout, wasmBytes, jitBytes, jit32Bytes } });
  }

  const run = cases.filter((c) => !c.skip);
  const poolSize = Math.min(jobs, Math.max(run.length * modeNames.length, run.length, 1));
  const workers = Array.from({ length: poolSize }, spawnPoolWorker);

  async function runPool(tasks) {
    if (!tasks.length) return [];
    const results = new Array(tasks.length);
    let next = 0;
    await Promise.all(workers.map((worker) => new Promise((resolveWorker, rejectWorker) => {
      let current = -1;
      const onMessage = (msg) => {
        if (msg.error) {
          cleanup();
          rejectWorker(new Error(msg.error));
          return;
        }
        results[msg.id] = msg.result;
        dispatch();
      };
      const onError = (err) => {
        cleanup();
        rejectWorker(err);
      };
      const onExit = (code) => {
        if (current !== -1) {
          cleanup();
          rejectWorker(new Error(`worker exited with code ${code}`));
        }
      };
      function cleanup() {
        worker.off("message", onMessage);
        worker.off("error", onError);
        worker.off("exit", onExit);
      }
      function dispatch() {
        if (next >= tasks.length) {
          current = -1;
          cleanup();
          resolveWorker();
          return;
        }
        current = next++;
        worker.postMessage({ id: current, ...tasks[current] });
      }
      worker.on("message", onMessage);
      worker.on("error", onError);
      worker.on("exit", onExit);
      dispatch();
    })));
    return results;
  }

  try {
    const refs = await runPool(run.map((c) => ({
      kind: "host",
      elf: join(prefix, "guest", c.dir, `${c.guest}.elf`),
      args: c.args,
    })));

    const weight = { "fp-audit": 5, "isa-audit": 4, "integer-audit": 3, "x87-fp-audit": 2, "x87-audit": 1 };
    const modeTasks = [];
    for (let ci = 0; ci < run.length; ci++) {
      if (refs[ci].status !== run[ci].status) continue;
      const elf = join(prefix, "guest", run[ci].dir, `${run[ci].guest}.elf`);
      for (let mi = 0; mi < modeNames.length; mi++) {
        modeTasks.push({ ci, mi, kind: "mode", modeName: modeNames[mi], elf, args: run[ci].args });
      }
    }
    modeTasks.sort((a, b) => (weight[run[b.ci].guest] ?? 0) - (weight[run[a.ci].guest] ?? 0) || a.ci - b.ci || a.mi - b.mi);

    const flatResults = await runPool(modeTasks);
    const modeResults = Array.from({ length: run.length }, () => new Array(modeNames.length));
    for (let i = 0; i < modeTasks.length; i++) {
      modeResults[modeTasks[i].ci][modeTasks[i].mi] = flatResults[i];
    }

    for (let ci = 0; ci < run.length; ci++) {
      const c = run[ci];
      const ref = refs[ci];
      if (ref.status !== c.status) {
        failed++;
        console.log(`FAIL x64 host ${c.guest}: status ${ref.status}, want ${c.status}\n${ref.err}`);
        continue;
      }
      if (c.guest === "isa-audit" || c.guest === "fp-audit") {
        const lines = ref.out.trimEnd().split("\n");
        const field = c.guest === "isa-audit" ? 1 : 0;
        const forms = new Set(lines.map((line) => line.split(" ")[field]));
        console.log(`coverage ${c.dir}/${c.guest}: ${forms.size} named forms, ${lines.length} operand/state cases, physical CPU oracle`);
      }
      const instret = /instret=(\d+)/.exec(modeResults[ci][wasm64Index].err)?.[1];
      for (let mi = 0; mi < modeNames.length; mi++) {
        const mode = modeNames[mi];
        const r = modeResults[ci][mi];
        const n = /instret=(\d+)/.exec(r.err)?.[1];
        let why = "";
        if (r.status !== c.status) why = `status ${r.status}, want ${c.status}`;
        else if (r.out !== ref.out) why = `stdout differs from physical CPU (${firstDiff(ref.out, r.out)})`;
        else if (mode.includes("jit") && n !== instret) why = `instret ${n}, the wasm64 interpreter retired ${instret}`;
        if (why) {
          failed++;
          console.log(`FAIL x64 ${mode.padEnd(width)} ${c.guest}: ${why}\n--- stdout (first 4096 characters) ---\n${r.out.slice(0, 4096)}--- stderr ---\n${r.err}`);
        } else {
          ok++;
          console.log(`ok   x64 ${mode.padEnd(width)} ${c.guest.padEnd(11)} = physical CPU (${stats(r)})`);
        }
      }
    }
  } finally {
    await Promise.all(workers.map((w) => w.terminate()));
  }

  if (jit32Note) {
    console.log(jit32Note);
    if (jit32Note.startsWith("FAIL")) failed++;
  }

  console.log(`x64: ${ok} ok, ${failed} failed, ${skipped} skipped`);
  if (failed) process.exit(1);
}
