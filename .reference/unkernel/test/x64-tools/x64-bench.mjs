// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Jeremy Su
// Interleaved CPU harness measurements checked against the physical x86
// CPU, or qemu-aarch64 when the specification selects isa: "a64". See
// test/x64-tools/README.md and x64-bench.example.json for the input format.
import { readFile, writeFile, mkdir } from "node:fs/promises";
import { resolve, join } from "node:path";
import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import { cpus, hostname, platform, release } from "node:os";
import { Session } from "node:inspector/promises";
import { createJitHost } from "../kwemu-jit-host.mjs";

const [specPath, outPath] = process.argv.slice(2);
if (!specPath || !outPath) throw new Error("usage: node test/x64-tools/x64-bench.mjs SPEC.json OUTPUT.json");
const spec = JSON.parse(await readFile(specPath, "utf8"));
const rounds = spec.rounds ?? 5;
const isa = spec.isa ?? "x64";
const referenceRunner = isa === "a64" ? (process.env.QEMU_AARCH64 ?? "qemu-aarch64") : "physical";
if (!["x64", "a64"].includes(isa)) throw new Error(`unknown ISA ${isa}`);
if (!Number.isInteger(rounds) || rounds < 3) throw new Error("at least three measured rounds required");
if (!spec.variants?.length || !spec.workloads?.length) throw new Error("variants and workloads required");
const digest = (b) => createHash("sha256").update(b).digest("hex");
const checkedOutput = (out, w) => w.compareLines
  ? out.split("\n").filter((line) => new RegExp(w.compareLines).test(line)).join("\n")
  : out;
const decoder = new TextDecoder();
const variants = await Promise.all(spec.variants.map(async (v) => {
  if (!["decoded", "jit", "eager", "reference"].includes(v.mode)) throw new Error(`unknown mode ${v.mode}`);
  const file = resolve(v.prefix, "bin", `kwemu${isa === "x64" ? "-x64" : ""}-harness${v.mode === "jit" || v.mode === "eager" ? "-jit" : ""}.wasm`);
  const bytes = await readFile(file);
  return { ...v, file, sha256: digest(bytes), module: await WebAssembly.compile(bytes) };
}));
const report = {
  date: new Date().toISOString(), node: process.version, v8: process.versions.v8,
  isa, referenceRunner,
  host: { hostname: hostname(), platform: platform(), release: release(), cpus: cpus() },
  spec, specSha256: digest(await readFile(specPath)),
  timingEligible: !spec.diagnostic,
  variants: variants.map(({ module, ...v }) => v), workloads: [], samples: [],
};
const inspector = spec.profiles ? new Session() : null;
inspector?.connect();
if (inspector) { await mkdir(spec.profiles, { recursive: true }); await inspector.post("Profiler.enable"); }
const save = () => writeFile(outPath, JSON.stringify(report, null, 2) + "\n");

async function run(v, elf, args, profile, executableName) {
  let mem, stdout = "", stderr = "";
  const jit = createJitHost({ available: v.mode === "jit" || v.mode === "eager", eager: v.mode === "eager", ...v.jit });
  const instance = await WebAssembly.instantiate(v.module, {
    env: {
      host_write(fd, ptr, len) {
        const s = decoder.decode(new Uint8Array(mem.buffer, Number(ptr), Number(len)));
        if (fd === 2) stderr += s; else stdout += s;
      },
      host_now_ns: () => Number(process.hrtime.bigint()),
      host_entropy(ptr, len) { crypto.getRandomValues(new Uint8Array(mem.buffer, Number(ptr), Number(len))); return 1; },
    }, unkernel: jit.imports,
  });
  const ex = instance.exports;
  mem = ex.memory;
  jit.attach(ex);
  const argv = new TextEncoder().encode([executableName, ...args].join("\0") + "\0");
  const ptr = Number(ex.kwh_buf(BigInt(elf.length + argv.length)));
  if (!ptr) throw new Error("guest exceeds harness scratch buffer");
  new Uint8Array(mem.buffer, ptr, elf.length).set(elf);
  new Uint8Array(mem.buffer, ptr + elf.length, argv.length).set(argv);
  if (profile) await inspector.post("Profiler.start");
  const start = process.hrtime.bigint();
  const status = ex.kwh_run(BigInt(elf.length), BigInt(argv.length), v.mode === "reference" ? 5 : 1);
  const wallMs = Number(process.hrtime.bigint() - start) / 1e6;
  if (profile) {
    const { profile: data } = await inspector.post("Profiler.stop");
    await writeFile(profile, JSON.stringify(data));
  }
  const stats = /instret=(\d+).*time=(\d+)ms.*MIPS=([\d.]+)/.exec(stderr);
  if (!stats) throw new Error(`missing harness statistics: ${stderr}`);
  const statsInstrumented = stderr.includes("[kwemu-stats]");
  if (statsInstrumented) report.timingEligible = false;
  return { status, stdout, stderr, wallMs, instructions: stats[1], guestMs: +stats[2], mips: +stats[3],
    statsInstrumented, timingEligible: !spec.diagnostic && !statsInstrumented && !profile,
    jit: { ...jit.stats, compileNs: String(jit.stats.compileNs) } };
}

try {
  for (const w of spec.workloads) {
    const file = resolve(w.elf), elf = await readFile(file), args = w.args ?? [];
    const physical = spawnSync(isa === "a64" ? referenceRunner : file, isa === "a64" ? [file, ...args] : args, { encoding: "utf8", timeout: 120000,
      env: { HOME: "/", PATH: "/bin", TERM: "dumb" }, maxBuffer: 64 << 20 });
    if (physical.error || physical.signal || physical.status !== 0) throw new Error(`reference failed: ${file}: ${physical.error ?? physical.stderr}`);
    const expected = checkedOutput(physical.stdout, w);
    if (w.compareLines && !expected.length) throw new Error(`${w.name}: compareLines selected no physical output`);
    report.workloads.push({ ...w, file, sha256: digest(elf), reference: physical.stdout });
    let instructions;
    // Round zero is recorded separately, never included in the warm median.
    for (let round = 0; round <= rounds + (inspector ? 1 : 0); round++) {
      for (let k = 0; k < variants.length; k++) {
        const v = variants[(k + round) % variants.length];
        const profile = inspector && round === rounds + 1 ? join(spec.profiles, `${report.samples.length}.cpuprofile`) : null;
        const sample = { workload: w.name, variant: v.name, round, profile, ...await run(v, elf, args, profile, file) };
        instructions ??= sample.instructions;
        sample.valid = sample.status === physical.status && checkedOutput(sample.stdout, w) === expected &&
          (w.variableInstructions || sample.instructions === instructions) && sample.jit.failures === 0 && sample.jit.errors.length === 0;
        report.samples.push(sample);
        await save();
        console.error(`${w.name} ${v.name} round=${round} ${sample.wallMs.toFixed(1)} ms valid=${sample.valid}`);
        if (!sample.valid) throw new Error(`invalid sample retained in ${outPath}`);
      }
    }
  }
} finally { inspector?.disconnect(); await save(); }
const median = (a) => { a.sort((x, y) => x - y); return (a[Math.floor(a.length / 2)] + a[Math.ceil(a.length / 2) - 1]) / 2; };
for (const w of spec.workloads) for (const v of variants) {
  const samples = report.samples.filter((s) => s.workload === w.name && s.variant === v.name && s.round > 0 && s.round <= rounds);
  const times = samples.map((s) => s.wallMs);
  console.log(`${w.name}\t${v.name}\t${report.timingEligible ? `${median(times).toFixed(2)} ms\t${Math.min(...times).toFixed(2)}–${Math.max(...times).toFixed(2)}` : "DIAGNOSTIC"}`);
}
