// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// Differential fuzz of the AdvSIMD arithmetic group (src/a64/simd_arith.zig
// and the files it dispatches to) against qemu-aarch64, run by hand:
//
//   zig build && node test/a64-simd-fuzz.mjs [--fp|--fp16] [count=20000] [seed=1]
//
// Draws random words from the AdvSIMD arithmetic encoding classes (vector
// and scalar; random register numbers, sizes, opcodes and immediates,
// reserved neighbours included; --fp: mostly the FP opcodes of each class),
// keeps those decode.zig routes to simd_arith, and compares
//  1. legality: kwemu-a64-classify (ILLEGAL or not) against qemu-aarch64
//     -cpu cortex-a53 (ARMv8.0 with the crypto extensions; SIGILL or not),
//     disassembling the words where they disagree with llvm-mc. kwemu
//     ILLEGAL where qemu runs it is expected only for PMULL on 64-bit lanes
//     while the PMULL feature is off, and kwemu running what qemu refuses
//     only for SDOT/UDOT (FEAT_DotProd) and the half-precision forms
//     (FEAT_FP16), which cortex-a53 lacks (their results are compared under
//     qemu's default cpu, which has both); anything else is a failure;
//  2. results: every word legal on both runs under qemu and under the
//     native harness; V0..V31 and FPSR must hash the same. Default:
//     test/guest/a64/simdtest ("W"/"w" mode, 16 integer register states, FPCR
//     0). --fp: test/guest/a64/simdfptest (48 FP register states under every
//     FPCR mode, made from a new seed for each batch of words).
// --fp16: the half-precision (FEAT_FP16) encodings and their reserved
// neighbours instead: the AdvSIMD FP16 classes (src/a64/simd_fp.zig), FMOV
// (vector, immediate) and scalar FP with ftype 11 (src/a64/fp.zig), kept
// when decode.zig routes them to simd_arith, simd_move or fp. Legality and
// results are both compared under qemu's default cpu (cortex-a53 has no
// FP16), where kwemu ILLEGAL and qemu running it is expected only for the
// later extensions that share these classes (I8MM's SUDOT/USDOT by
// element, FAMINMAX, FP8's FSCALE, FDOT and FMLALL*, FPRCVT's conversions
// between FP registers; llvm-mc names them); results come from
// test/guest/a64/fp16test (48 half register states under every FPCR
// rounding mode with FZ16, DN, FZ and AHP; X8..X15 and NZCV hashed too).
// Exit status 1 on any unexpected difference.
import { spawnSync } from "node:child_process";
import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { join, resolve } from "node:path";
import { tmpdir } from "node:os";
import { fileURLToPath } from "node:url";

const root = fileURLToPath(new URL("..", import.meta.url));
const prefix = resolve(root, "zig-out");
const args = process.argv.slice(2);
const fp16Mode = args[0] === "--fp16";
const fpMode = args[0] === "--fp" || fp16Mode;
if (fpMode) args.shift();
const count = Number(args[0] ?? 20000);
let seed = Number(args[1] ?? 1) >>> 0 || 1;
const qemu = process.env.QEMU_AARCH64 ?? "qemu-aarch64";
const elf = join(prefix, "guest", "a64", fp16Mode ? "fp16test.elf" : fpMode ? "simdfptest.elf" : "simdtest.elf");

function rand32() {
  // mulberry32
  seed = (seed + 0x6d2b79f5) >>> 0;
  let t = seed;
  t = Math.imul(t ^ (t >>> 15), t | 1);
  t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
  return (t ^ (t >>> 14)) >>> 0;
}

// [mask of the fixed bits, their value]
const templates = [
  [0x9f200400, 0x0e200400], // three same
  [0x9f3e0c00, 0x0e300800], // across lanes
  [0x9f3e0c00, 0x0e200800], // two-register misc
  [0x9f200c00, 0x0e200000], // three different
  [0x9f800400, 0x0f000400], // shift by immediate (and modified immediate)
  [0x9f000400, 0x0f000000], // by element
  [0xdf200400, 0x5e200400], // scalar three same
  [0xdf3e0c00, 0x5e300800], // scalar pairwise
  [0xdf3e0c00, 0x5e200800], // scalar two-register misc
  [0xdf200c00, 0x5e200000], // scalar three different
  [0xdf800400, 0x5f000400], // scalar shift by immediate
  [0xdf000400, 0x5f000000], // scalar by element
  [0x9e000000, 0x0e000000], // any vector AdvSIMD
  [0xde000000, 0x5e000000], // any scalar AdvSIMD
];
// --fp: the FP opcodes of each class (U, size, Q, registers and the other
// fields random)
const fpTemplates = [
  [0x9f20c400, 0x0e20c400], // three same, opcode 11xxx
  [0xdf20c400, 0x5e20c400], // scalar three same, opcode 11xxx
  [0x9f3ecc00, 0x0e20c800], // two-register misc, opcode 011xx
  [0x9f3e8c00, 0x0e208800], // two-register misc, opcode 1xxxx
  [0xdf3ecc00, 0x5e20c800], // scalar two-register misc, opcode 011xx
  [0xdf3e8c00, 0x5e208800], // scalar two-register misc, opcode 1xxxx
  [0x9f3ecc00, 0x0e30c800], // across lanes, opcode 011xx
  [0xdf3ecc00, 0x5e30c800], // scalar pairwise, opcode 011xx
  [0x9f80e400, 0x0f00e400], // shift by immediate, opcode 111xx
  [0xdf80e400, 0x5f00e400], // scalar shift by immediate, opcode 111xx
  [0x9f000400, 0x0f000000], // by element
  [0xdf000400, 0x5f000000], // scalar by element
  [0x9f000400, 0x0f800000], // by element, size 1x
  [0xdf000400, 0x5f800000], // scalar by element, size 1x
];
// --fp16: the FP16 classes, all other fields random
const fp16Templates = [
  [0x9f60c400, 0x0e400400], // three same (FP16)
  [0xdf60c400, 0x5e400400], // scalar three same (FP16)
  [0x9f7e0c00, 0x0e780800], // two-register misc (FP16)
  [0xdf7e0c00, 0x5e780800], // scalar two-register misc (FP16)
  [0xbf7ecc00, 0x0e30c800], // across lanes, sz 0, opcode 011xx
  [0xff7ecc00, 0x5e30c800], // scalar pairwise, sz 0, opcode 011xx
  [0x9f70e400, 0x0f10e400], // shift by immediate, immh 001x, opcode 111xx
  [0xdf70e400, 0x5f10e400], // scalar shift by immediate, immh 001x, opcode 111xx
  [0x9fc00400, 0x0f000000], // by element, size 00
  [0xdfc00400, 0x5f000000], // scalar by element, size 00
  [0x9ff80400, 0x0f000400], // modified immediate (FMOV half: o2 1, cmode 1111)
  [0xffe07c00, 0x1ee04000], // FP data-processing (1 source), ftype 11
  [0xffe00c00, 0x1ee00800], // FP data-processing (2 source), ftype 11
  [0xffc00000, 0x1fc00000], // FP data-processing (3 source), ftype 11
  [0xffe03c00, 0x1ee02000], // FP compare, ftype 11
  [0xffe00c00, 0x1ee00400], // FP conditional compare, ftype 11
  [0xffe00c00, 0x1ee00c00], // FP conditional select, ftype 11
  [0xffe01c00, 0x1ee01000], // FP immediate, ftype 11
  // general registers: X8..X15 (fp16test loads and hashes those), Vn/Vd V8..V15
  [0x7fe0fc00 | 0x318, 0x1ee00000 | 0x108], // conversion between FP and integer, ftype 11
  [0x7fe00000 | 0x318, 0x1ec00000 | 0x108], // conversion between FP and fixed point, ftype 11
];
const pool = fp16Mode ? fp16Templates : fpMode ? fpTemplates : templates;

const hex = (w) => w.toString(16).padStart(8, "0");
const words = new Set();
const targets = new Map();
if (fpMode && count >= 50000) {
  for (const [name, base] of Object.entries({
    FADDP: 0x7e30d800, FMAXNMP: 0x7e30c800, FMINNMP: 0x7eb0c800,
    FMAXP: 0x7e30f800, FMINP: 0x7eb0f800,
  })) {
    targets.set(name + ".S", base);
    targets.set(name + ".D", base | 0x400000);
  }
  targets.set("FMULX.S", 0x5e22dc00);
  targets.set("FMULX.D", 0x5e62dc00);
  targets.set("FMULX.2S", 0xe22dc00);
  targets.set("FMULX.4S", 0x4e22dc00);
  targets.set("FMULX.2D", 0x4e62dc00);
  targets.set("FMULX.S.elem", 0x7f829000);
  targets.set("FMULX.D.elem", 0x7fc29000);
  targets.set("FMULX.2S.elem", 0x2f829000);
  targets.set("FMULX.4S.elem", 0x6f829000);
  targets.set("FMULX.2D.elem", 0x6fc29000);
  targets.set("FRECPS.S", 0x5e22fc00);
  targets.set("FRECPS.D", 0x5e62fc00);
  targets.set("FRECPS.2S", 0xe22fc00);
  targets.set("FRECPS.4S", 0x4e22fc00);
  targets.set("FRECPS.2D", 0x4e62fc00);
  targets.set("FRSQRTS.S", 0x5ea2fc00);
  targets.set("FRSQRTS.D", 0x5ee2fc00);
  targets.set("FRSQRTS.2S", 0xea2fc00);
  targets.set("FRSQRTS.4S", 0x4ea2fc00);
  targets.set("FRSQRTS.2D", 0x4ee2fc00);
  for (const base of targets.values()) {
    const start = rand32();
    for (let i = 0; i < 256; i++) words.add(hex(base | ((start + 73 * i) & 1023)));
  }
}
while (words.size < count) {
  const [m, v] = pool[rand32() % pool.length];
  words.add(hex(((rand32() & ~m) | v) >>> 0));
}

// 1. kwemu's view
const dir = await mkdtemp(join(tmpdir(), "a64-fuzz-"));
const file = join(dir, "words.txt");
await writeFile(file, [...words].join("\n") + "\n");
const cl = spawnSync(join(prefix, "bin", "kwemu-a64-classify"), [file], { encoding: "utf8", maxBuffer: 1 << 28 });
await rm(dir, { recursive: true, force: true });
if (cl.status !== 0) throw new Error(`kwemu-a64-classify failed: ${cl.stderr}`);
const kw = new Map();
for (const line of cl.stdout.trim().split("\n")) {
  const [w, group, st] = line.split(" ");
  if (group === "simd_arith" || (fp16Mode && (group === "simd_move" || group === "fp"))) kw.set(w, st === "ok");
}
const list = [...kw.keys()];

// 2. qemu's view and results
// the harness takes at most 64 argv and envp entries together (src/emu/harness.zig,
// `ptrs`; it passes 3 envp strings): 56 words, the ELF, the mode and the seed
const BATCH = 56;
// simdfptest takes a register-state seed after the mode: one per batch
function runBatches(cmd, pre, mode, ws, size) {
  const out = new Map();
  for (let i = 0; i < ws.length; i += size) {
    const batch = ws.slice(i, i + size);
    const st = fpMode ? [String(seed + i)] : [];
    const p = spawnSync(cmd, [...pre, elf, mode, ...st, ...batch], { encoding: "utf8", maxBuffer: 1 << 28 });
    if (p.status !== 0) throw new Error(`${cmd} exited ${p.status} (${p.signal ?? ""}) on ${[mode, ...st, ...batch].join(" ")}: ${p.stderr}`);
    for (const line of p.stdout.trim().split("\n")) {
      const [w, h] = line.split(" ");
      out.set(w, h);
    }
  }
  return out;
}
const qemuCpu = fp16Mode ? [] : ["-cpu", "cortex-a53"];
const qm = runBatches(qemu, qemuCpu, "W", list, 1500);
const qemuIll = (w) => qm.get(w) === "ILL";

// legality differences, named by llvm-mc
const diff = list.filter((w) => kw.get(w) !== (qm.get(w) !== "ILL"));
const names = new Map();
if (diff.length) {
  const input = diff.map((w) => w.match(/../g).reverse().map((b) => "0x" + b).join(" ")).join("\n");
  const p = spawnSync("llvm-mc", ["--disassemble", "-triple=aarch64", fp16Mode ? "-mattr=+fullfp16,+i8mm,+bf16,+complxnum,+fprcvt,+faminmax,+fp8,+fp8dot2,+fp8dot4,+fp8fma,+fptoint" : "-mattr=+v8a,+aes,+dotprod,+fullfp16", "-show-encoding"], { input, encoding: "utf8" });
  for (const line of (p.stdout ?? "").split("\n")) {
    const m = /^\s+(\S+)\s*(.*?)\s*\/\/ encoding: \[(.*)\]/.exec(line);
    if (!m) continue;
    const w = m[3].split(",").map((b) => b.trim().slice(2)).reverse().join("");
    names.set(w, `${m[1]} ${m[2]}`);
  }
}
let unexpected = 0;
const expected = new Map();
const dots = [];
for (const w of diff) {
  const name = names.get(w) ?? "?";
  const mn = name.split(" ")[0];
  const kwOk = kw.get(w);
  if (!kwOk && (mn === "pmull" || mn === "pmull2") && /\.1q/.test(name)) {
    expected.set(mn, (expected.get(mn) ?? 0) + 1);
    continue;
  }
  // FPRCVT: the conversions between FP registers of different sizes
  if (fp16Mode && !kwOk && (/^(sudot|usdot|frint(32|64)[xz]|bf\w+|fcmla|fcadd|famax|famin|fscale|fdot|fmlall\w+)$/.test(mn) || /^(fcvt[nmpaz][su]|[su]cvtf) [hsd]\d+, [hsd]\d+$/.test(name))) {
    expected.set(mn, (expected.get(mn) ?? 0) + 1);
    continue;
  }
  if (!fp16Mode && kwOk && (mn === "sdot" || mn === "udot" || (/^(f\w+|[su]cvtf)$/.test(mn) && /\bv\d+\.[48]h\b|\bh\d+\b/.test(name)))) {
    expected.set(mn, (expected.get(mn) ?? 0) + 1);
    dots.push(w);
    continue;
  }
  unexpected++;
  if (unexpected <= 40) console.log(`LEGALITY ${w} kwemu ${kwOk ? "ok" : "ILLEGAL"} qemu ${kwOk ? "SIGILL" : "runs"}: ${name}`);
}

// 3. results of the words both run
const both = list.filter((w) => kw.get(w) && !qemuIll(w));
for (const [name, base] of targets) {
  const hits = both.filter(w => (parseInt(w, 16) & ~1023) === base).length;
  console.log("hits", name, hits);
  if (hits < 200) throw new Error("insufficient coverage: " + name);
}
// same batches on both sides (simdfptest seeds its states per batch)
const qr = fpMode ? runBatches(qemu, qemuCpu, "w", both, BATCH) : qm;
const km = runBatches(join(prefix, "bin", "kwemu-harness"), [], "w", both, BATCH);
let bad = 0;
for (const w of both) {
  if (km.get(w) === qr.get(w)) continue;
  bad++;
  if (bad <= 40) console.log(`RESULT   ${w} qemu ${qr.get(w)} kwemu ${km.get(w)}${fpMode ? ` (states seed ${seed + Math.floor(both.indexOf(w) / BATCH) * BATCH})` : ""}`);
}
// SDOT/UDOT and FP16 against qemu's default cpu (it has FEAT_DotProd and FEAT_FP16)
if (dots.length) {
  const qd = runBatches(qemu, [], "w", dots, BATCH);
  const kd = runBatches(join(prefix, "bin", "kwemu-harness"), [], "w", dots, BATCH);
  for (const w of dots) {
    if (kd.get(w) === qd.get(w)) continue;
    bad++;
    if (bad <= 40) console.log(`RESULT   ${w} qemu ${qd.get(w)} kwemu ${kd.get(w)} (dot product or FP16)`);
  }
}

const illBoth = list.filter((w) => !kw.get(w) && qemuIll(w)).length;
console.log(`${words.size} words drawn, ${list.length} routed to ${fp16Mode ? "simd_arith, simd_move or fp" : "simd_arith"}: ${both.length} run on both (${fpMode ? 48 : 16} states each), ${illBoth} ILLEGAL on both`);
console.log(`expected legality differences (${fp16Mode ? "later extensions" : `PMULL 1Q; SDOT/UDOT and FP16, ${dots.length} run under qemu's default cpu`}): ${[...expected].map(([m, n]) => `${m} ${n}`).join(", ") || "none"}`);
console.log(`unexpected: ${unexpected} legality, ${bad} result`);
process.exit(unexpected || bad ? 1 : 0);
