// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Jeremy Su
// The x86-64 kernel checks on the one kernel that runs arm64 and x86-64
// tasks (CONFIG_WASM_X86): kwtest-x86_64 and abitest-x86_64 from
// base-test.cpio, and fault-audit, its i386 twin and rng-audit (zig build install-x64)
// against this machine's CPU, UP (memory32 and memory64, with and without
// the JIT) and SMP. The other IA32 checks and three-ISA exec checks are in test/i386/matrix.mjs.
import { spawn, spawnSync } from "node:child_process";
import { readFileSync } from "node:fs";
import { mkdir, readFile, writeFile } from "node:fs/promises";
import { availableParallelism } from "node:os";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const build = resolve(process.env.KW_BUILD ?? join(root, "vendor/build"));
const guests = resolve(process.env.KWEMU_GUEST_PREFIX ?? join(root, "zig-out"));
const output = resolve(process.argv[2] ?? join(build, "x64-audit/kernel"));
// Schedule concurrently up to a total guest vCPU budget across all host CPUs
// by default; set KWEMU_KERNEL_JOBS=1 to run one VM at a time serially.
const jobs = Number(process.env.KWEMU_KERNEL_JOBS ?? availableParallelism());
if (!Number.isInteger(jobs) || jobs < 1) throw new Error("KWEMU_KERNEL_JOBS must be a positive integer");
const mixedSame = process.env.KWEMU_MIXED_SAME === "1";
const mixedExecs = Number(process.env.KWEMU_MIXED_EXECS ?? 8);
if (!Number.isInteger(mixedExecs) || mixedExecs < 1) throw new Error("KWEMU_MIXED_EXECS must be a positive integer");
// On an AMD host the fault audits leave out, given the argument "amd", what AMD
// CPUs do otherwise than Intel's, which kwemu follows (as in x64-test.mjs).
let amd = false;
try { amd = /^vendor_id\s*:\s*(AuthenticAMD|HygonGenuine)$/m.test(readFileSync("/proc/cpuinfo", "utf8")); } catch {}
const programArgs = (program) => program.startsWith("mixed-") ? [String(mixedExecs), ...(mixedSame ? ["same"] : [])]
  : amd && program.startsWith("fault-audit") ? ["amd"] : [];
const guestArgs = (program) => programArgs(program).length ? ` -- ${programArgs(program).join(" ")}` : "";
let cases = [];
for (const program of ["kwtest", "abitest", "kwtest-x86_64", "abitest-x86_64", "fault-audit", "fault-audit32", "rng-audit", "atomic-audit", "mixed-a64", "mixed-x86_64"]) {
  for (const width of ["32", "64"]) for (const nojit of [false, true]) {
    cases.push({ name: `${program}-up${width}${nojit ? "-nojit" : ""}`, program, cpus: 1,
      kernel: join(build, "kernel", width === "32" ? "vmlinux32.wasm" : "vmlinux"),
      args: nojit ? ["--no-jit"] : [], guestArgs: guestArgs(program) });
  }
  for (const [cpus, nojit] of [[2, false], [2, true], [4, false]]) {
    if (!program.startsWith("kwtest") && !program.startsWith("mixed-") && program !== "atomic-audit" && cpus === 4) continue;
    cases.push({ name: `${program}-smp${cpus}${nojit ? "-nojit" : ""}`, program, cpus,
      kernel: join(build, "kernel-smp/vmlinux32.wasm"),
      args: ["--cpus", String(cpus), ...(nojit ? ["--no-jit"] : [])], guestArgs: guestArgs(program) });
  }
}
const repeats = Number(process.env.KWEMU_KERNEL_REPEATS ?? 5);
if (!Number.isInteger(repeats) || repeats < 0) throw new Error("KWEMU_KERNEL_REPEATS must be a nonnegative integer");
for (const program of ["kwtest", "kwtest-x86_64"]) for (const cpus of [2, 4])
  for (let i = 1; i <= repeats; i++) cases.push({ name: `${program}-smp${cpus}-repeat-${i}`, program, cpus,
    kernel: join(build, "kernel-smp/vmlinux32.wasm"), args: ["--cpus", String(cpus)], guestArgs: " -- smp" });

if (process.env.KWEMU_KERNEL_FILTER) cases = cases.filter((c) => c.name.includes(process.env.KWEMU_KERNEL_FILTER));
if (!cases.length) throw new Error("KWEMU_KERNEL_FILTER selected no cases");
await mkdir(output, { recursive: true });
const references = {};
const extraFiles = [];
for (const [isa, target, cpu] of [["a64", "aarch64-linux-musl", "generic"], ["x86_64", "x86_64-linux-musl", "x86_64_v3"]]) {
  const elf = join(output, `mixed-${isa}`);
  const compile = spawnSync(process.env.ZIG || "zig",
    ["cc", "-target", target, `-mcpu=${cpu}`, "-static", "-O2", join(root, "test/x86-mixed.c"), "-o", elf], { encoding: "utf8" });
  if (compile.status !== 0) throw new Error(`mixed-${isa} build failed: ${compile.stderr}`);
  extraFiles.push(newcFile(`usr/bin/mixed-${isa}`, await readFile(elf), 0o100755, extraFiles.length + 1));
}
const atomicElf = join(output, "atomic-audit");
const atomicBuild = spawnSync(process.env.ZIG || "zig",
  ["cc", "-target", "x86_64-linux-musl", "-static", "-O2", "-pthread", join(root, "test/x86-atomic.c"), "-o", atomicElf], { encoding: "utf8" });
if (atomicBuild.status !== 0) throw new Error(`atomic-audit build failed: ${atomicBuild.stderr}`);
for (const program of ["fault-audit", "fault-audit32", "rng-audit", "atomic-audit"]) {
  const elf = program === "atomic-audit" ? atomicElf : join(guests, "guest", program.endsWith("32") ? "i386" : "x64", `${program}.elf`);
  const native = spawnSync(elf, programArgs(program), { encoding: "utf8", stdio: ["ignore", "pipe", "pipe"], timeout: 60000 });
  if (native.status !== 0) throw new Error(`${program} physical CPU reference failed: ${native.stdout}\n${native.stderr}`);
  references[program] = native.stdout;
  await writeFile(join(output, `${program}-native.log`), native.stdout);
  extraFiles.push(newcFile(`usr/bin/${program}`, await readFile(elf), 0o100755, extraFiles.length + 1));
}
function newcFile(name, data, mode, ino) {
  const path = Buffer.from(`${name}\0`);
  const fields = [ino, mode, 0, 0, 1, 0, data.length, 0, 0, 0, 0, path.length, 0];
  const header = Buffer.from("070701" + fields.map((n) => n.toString(16).padStart(8, "0")).join(""));
  return Buffer.concat([header, path, Buffer.alloc((4 - (header.length + path.length) % 4) % 4),
    data, Buffer.alloc((4 - data.length % 4) % 4)]);
}
const faultInitrd = join(output, "base-fault-test.cpio");
await writeFile(faultInitrd, Buffer.concat([
  await readFile(join(build, "initramfs/base-test.cpio")),
  ...extraFiles,
  newcFile("TRAILER!!!", Buffer.alloc(0), 0, extraFiles.length + 1),
]));
async function check(c) {
  const args = [join(root, "js/cli.ts"), "--kernel", c.kernel, "--initrd", faultInitrd,
    "--distro", "none", "--timeout", "180", "--append", `console=hvc0 rdinit=/usr/bin/${c.program}${c.guestArgs ?? ""}`, ...c.args];
  const run = await new Promise((resolveRun) => {
    const child = spawn(process.execPath, args, { cwd: root, stdio: ["ignore", "pipe", "pipe"] });
    let text = "", stdout = "", stderr = "";
    child.stdout.on("data", (chunk) => { stdout += chunk; text += chunk; });
    child.stderr.on("data", (chunk) => { stderr += chunk; text += chunk; });
    child.on("error", (error) => { text += `${error}\n`; });
    const timer = setTimeout(() => child.kill("SIGKILL"), 240000);
    child.on("close", (code, signal) => { clearTimeout(timer); resolveRun({ code, signal, text, stdout, stderr }); });
  });
  await writeFile(join(output, `${c.name}.log`), run.text);
  await writeFile(join(output, `${c.name}.stdout.log`), run.stdout);
  await writeFile(join(output, `${c.name}.stderr.log`), run.stderr);
  const zero = c.program.startsWith("kwtest") ? /kwtest: 0 failure\(s\)/.test(run.stdout)
    : c.program === "abitest" ? /abitest: 0 failure\(s\)/.test(run.stdout)
    : c.program.startsWith("mixed-") ? /mixed: 0 failure\(s\)/.test(run.stdout)
      && (run.stdout.match(/mixed: .* reuse\/COW\/code ok remaining=/g) ?? []).length === mixedExecs + 1
      && (mixedSame || /mixed: a64 reuse/.test(run.stdout) && /mixed: x86_64 reuse/.test(run.stdout))
    : c.program === "atomic-audit" ? /atomic-audit: 0 failure\(s\)/.test(run.stdout)
    : c.program.startsWith("fault-audit") ? /fault-audit: 0 failure\(s\)/.test(run.stdout)
    : c.program.startsWith("rng-audit") ? /rng-audit: rdrand .* ok=1/.test(run.stdout) && /rng-audit: rdseed .* ok=1/.test(run.stdout)
    : /abitest x86_64: 0x0+ failure\(s\)/.test(run.stdout);
  const initExit = !c.program.startsWith("kwtest") && run.code === 253 && /Attempted to kill init! exitcode=0x0+(?:[^0-9a-fA-F]|$)/.test(run.stdout);
  // Host stderr can arrive between chunks of a guest console line.
  const referenceMatched = !references[c.program] || run.stdout.replace(/\r/g, "").split("\n")
    .filter((line) => line.startsWith(`${c.program.replace(/32$/, "")}:`)).join("\n") + "\n" === references[c.program];
  const passed = zero && referenceMatched && !/\bFAIL(?:ED)?\b|BUG:|Bad page map|WARNING:|wasm trap/i.test(run.stdout)
    && (!/Kernel panic/.test(run.stdout) || initExit) && (run.code === 0 || initExit);
  const result = { name: c.name, exit: run.code, signal: run.signal, passed, referenceMatched, expectedInitExitPanic: initExit, hostParallelism: jobs, assertionsPassed: zero };
  console.log(`${passed ? "ok  " : "FAIL"} ${c.name} exit=${run.code}${initExit ? " (PID 1 exited successfully)" : ""}`);
  return result;
}
const pending = cases.map((c, index) => ({ c, index, cost: Math.min(c.cpus, jobs) }));
const results = new Array(cases.length);
let used = 0;
const active = new Set();
while (pending.length || active.size) {
  let launched = false;
  for (let i = 0; i < pending.length; i++) {
    if (used + pending[i].cost <= jobs) {
      const item = pending.splice(i, 1)[0];
      used += item.cost;
      const p = check(item.c).then((res) => {
        results[item.index] = res;
      }).finally(() => {
        used -= item.cost;
        active.delete(p);
      });
      active.add(p);
      launched = true;
      i--;
    }
  }
  if (!launched) await Promise.race(active);
}
await writeFile(join(output, "summary.json"), JSON.stringify(results, null, 2) + "\n");
process.exitCode = results.every((result) => result.passed) ? 0 : 1;
