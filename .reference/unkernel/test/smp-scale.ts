// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// Where SMP scaling goes: boot the SMP kernel in worker mode on 1..N CPUs,
// run N copies of each workload (the same work per copy, so ideal scaling
// keeps the time flat), and record per workload:
//   - the wall time and the efficiency against 1 CPU (t1 / tN);
//   - the guest's /proc/stat per CPU: user, system, irq+softirq, idle (in
//     jiffies), so idle CPUs (serialisation, imbalance) and time in the
//     kernel (locks, faults, IPIs) show;
//   - the host's CPU time per thread (/proc/self/task/*/stat), so host CPUs
//     the guest leaves unused, and threads that wait, show;
//   - /proc/kwmove deltas (task moves).
//
//   node test/smp-scale.ts [--cpus 1,2,4] [--distro alpine|debian|none]
//                          [--mem MiB] [--runs 3] [--scale 1] [--only a,b]
//                          [--no-jit] [--append CMDLINE] [--up] [--pin FILE]
//                          [--json FILE]
// --up: the 1-CPU row boots the UP kernel (default: the SMP kernel with
// nr_cpus=1, so efficiency compares one build).
//   UNKERNEL_TEST_KERNEL=path ...   another bundle
import { readdirSync, readFileSync, writeFileSync } from "node:fs";
import os from "node:os";
import { bundledBoot } from "../js/core/kernel.ts";
import { bundledKernelUrl, createKernel, fetchDistro, type KernelHandle } from "../js/node.ts";

const argv = process.argv.slice(2);
const flag = (f: string) => argv.includes(f);
function opt(flag: string, fallback: string): string {
	const index = argv.indexOf(flag);
	if (index < 0) return fallback;
	const value = argv[index + 1];
	if (value === undefined || value.startsWith("--")) throw new Error(`${flag} requires a value`);
	return value;
}

const cpuList = opt("--cpus", "1,2,4").split(",").map(Number);
if (cpuList.some((n) => !Number.isInteger(n) || n < 1 || n > 16)) throw new Error("--cpus requires CPU counts from 1 to 16");
const runs = Number(opt("--runs", "3"));
if (!Number.isSafeInteger(runs) || runs < 1) throw new Error("--runs requires a positive integer");
const scale = Number(opt("--scale", "1"));
if (!Number.isFinite(scale) || scale <= 0) throw new Error("--scale requires a positive number");
const distroName = opt("--distro", "alpine");
const mem = Number(opt("--mem", "1024"));
const jit = !flag("--no-jit");
const append = opt("--append", "");
const only = opt("--only", "").split(",").filter(Boolean);
const kernel = process.env.UNKERNEL_TEST_KERNEL;
// --pin FILE: test/smp-pin.c built for the guest (`pin CPU CMD...`: sched_setaffinity, then
// exec) copied into the guest; copy i then runs pinned to CPU i, so no task
// of one copy moves or wakes across CPUs.
const pinBin = opt("--pin", "");
const json = opt("--json", "");
const log = (m: string) => process.stderr.write(`${m}\n`);

// Each workload is one copy's command; N copies run in parallel.
const loop = (k: number) => `i=0; while [ $i -lt ${k} ]; do i=$((i+1)); done`;
interface Work { id: string; what: string; cmd: (n: (x: number) => number) => string }
const works: Work[] = [
	{ id: "loop", what: "shell arithmetic loop (user code, few syscalls)", cmd: (n) => loop(n(30000)) },
	{ id: "gzip", what: "seq | gzip (compute, pipe)", cmd: (n) => `seq ${n(150000)} | gzip -c >/dev/null` },
	{ id: "sort", what: "seq | sort -rn | md5sum (compute, pipes, memory)", cmd: (n) => `seq ${n(40000)} | sort -rn | md5sum >/dev/null` },
	{ id: "sha", what: "dd | sha256sum (pipe copies, compute)", cmd: (n) => `dd if=/dev/zero bs=64k count=${n(128)} 2>/dev/null | sha256sum >/dev/null` },
	{ id: "syscall", what: "dd bs=1 (read/write syscalls)", cmd: (n) => `dd if=/dev/zero of=/dev/null bs=1 count=${n(400000)} 2>/dev/null` },
	{ id: "spawn", what: "fork+exec /bin/true (mm, exec, faults)", cmd: (n) => `for i in $(seq ${n(150)}); do /bin/true; done` },
	{ id: "fork", what: "subshell forks (fork+exit, no exec)", cmd: (n) => `for i in $(seq ${n(300)}); do (:); done` },
	{ id: "fs", what: "find /usr (VFS, dcache)", cmd: () => `find /usr -xdev >/dev/null 2>&1` },
	{ id: "mmap", what: "big anon allocs + touch (page faults)", cmd: (n) => `for i in $(seq ${n(8)}); do head -c 4000000 /dev/zero | tr '\\0' a | wc -c >/dev/null; done` },
];
if (only.some((id) => !works.some((work) => work.id === id))) throw new Error("--only requires known workload names");

// --- host threads ------------------------------------------------------------
const HZ = 100;
function hostThreads(): Map<string, { name: string; ticks: number }> {
	const m = new Map<string, { name: string; ticks: number }>();
	for (const t of readdirSync("/proc/self/task")) {
		try {
			const s = readFileSync(`/proc/self/task/${t}/stat`, "utf8");
			const r = s.slice(s.lastIndexOf(")") + 2).split(" ");
			const name = s.slice(s.indexOf("(") + 1, s.lastIndexOf(")"));
			m.set(t, { name, ticks: Number(r[11]) + Number(r[12]) });
		} catch { /* exited */ }
	}
	return m;
}
function hostDelta(a: Map<string, { name: string; ticks: number }>, b: Map<string, { name: string; ticks: number }>) {
	const out: { tid: string; name: string; ms: number }[] = [];
	for (const [tid, v] of b) out.push({ tid, name: v.name, ms: (v.ticks - (a.get(tid)?.ticks ?? 0)) * 1000 / HZ });
	return out.filter((x) => x.ms > 0).sort((x, y) => y.ms - x.ms);
}

// --- guest /proc/stat ----------------------------------------------------------
type CpuStat = { user: number; nice: number; system: number; idle: number; iowait: number; irq: number; softirq: number; steal: number };
function parseStat(s: string): Map<string, CpuStat> {
	const m = new Map<string, CpuStat>();
	for (const l of s.split("\n")) {
		const f = l.trim().split(/\s+/);
		if (!/^cpu\d*$/.test(f[0] ?? "")) continue;
		const v = f.slice(1).map(Number);
		m.set(f[0]!, { user: v[0]!, nice: v[1]!, system: v[2]!, idle: v[3]!, iowait: v[4]!, irq: v[5]!, softirq: v[6]!, steal: v[7] ?? 0 });
	}
	return m;
}
function statDelta(a: Map<string, CpuStat>, b: Map<string, CpuStat>) {
	const out: Record<string, CpuStat> = {};
	for (const [k, v] of b) {
		const o = a.get(k);
		if (!o) continue;
		out[k] = Object.fromEntries(Object.entries(v).map(([f, x]) => [f, x - (o as Record<string, number>)[f]!])) as CpuStat;
	}
	return out;
}
function parseKv(s: string): Record<string, number> {
	const o: Record<string, number> = {};
	for (const m of s.matchAll(/([a-z_]+)[:\s]+(\d+)/g)) o[m[1]!] = Number(m[2]);
	return o;
}

interface RunResult { ms: number; guest: Record<string, CpuStat>; host: { tid: string; name: string; ms: number }[]; hostTotalMs: number; kwmove: Record<string, number> }
interface WorkResult { id: string; runs: RunResult[]; median: number; error?: string }
interface ConfResult { cpus: number; bootMs: number; nproc: string; works: WorkResult[]; error?: string }
const median = (a: number[]) => { const s = [...a].sort((x, y) => x - y); return s.length ? s[s.length >> 1]! : NaN; };

const distro = distroName === "none" ? undefined : await fetchDistro(distroName);
// The 1-CPU row runs the SMP kernel too (2 CPUs offered, nr_cpus=1), unless
// --up: then it is the UP kernel the SDK boots for one CPU.
const up = flag("--up");
const baseCmdline = append || bundledBoot(await WebAssembly.compile(readFileSync(kernel ?? bundledKernelUrl))).cmdline || "console=hvc0 rdinit=/init";

async function runConf(cpus: number): Promise<ConfResult> {
	const res: ConfResult = { cpus, bootMs: 0, nproc: "?", works: [] };
	const t0 = performance.now();
	let vm: KernelHandle | undefined;
	try {
		vm = await createKernel({
			kernel, memoryMiB: mem, jit, distro, vsock: true, log: () => {}, worker: true,
			cpus: cpus === 1 && !up ? 2 : cpus,
			cmdline: cpus === 1 && !up ? `${baseCmdline} nr_cpus=1` : baseCmdline,
		} as Parameters<typeof createKernel>[0]);
		await vm.exec("true", [], { timeout: 300000 });
		res.bootMs = Math.round(performance.now() - t0);
		// Wait until every CPU is online (they come up after the first idle).
		for (let i = 0; i < 100; i++) {
			res.nproc = (await vm.exec("nproc")).stdout.trim();
			if (Number(res.nproc) === cpus) break;
			await new Promise((r) => setTimeout(r, 50));
		}
		if (Number(res.nproc) !== cpus) throw new Error(`expected ${cpus} CPUs online, found ${res.nproc || "none"}`);
		if (pinBin) {
			const r = await vm.exec("sh", ["-c", "cat > /tmp/pin && chmod +x /tmp/pin"], { input: new Uint8Array(readFileSync(pinBin)) });
			if (r.exitCode !== 0) throw new Error(`--pin: ${r.stderr}`);
		}
		log(`${cpus} CPU(s): shell in ${res.bootMs} ms, nproc ${res.nproc}, host ${os.availableParallelism()} threads`);
		const n = (x: number) => Math.max(1, Math.round(x * scale));
		for (const w of works) {
			if (only.length && !only.includes(w.id)) continue;
			const wr: WorkResult = { id: w.id, runs: [], median: NaN };
			res.works.push(wr);
			const command = w.cmd(n);
			const quoted = command.replace(/'/g, `'\\''`);
			const copies = Array.from({ length: cpus }, (_, i) => {
				const copy = pinBin ? `/tmp/pin ${i} sh -c '${quoted}'` : `(${command})`;
				return `${copy} & pids="$pids $!"`;
			}).join("; ");
			const script = `S0=$(cat /proc/stat); M0=$(cat /proc/kwmove 2>/dev/null); pids=""; ${copies}; ` +
				`failed=0; for pid in $pids; do wait "$pid" || failed=$?; done; [ "$failed" -eq 0 ] || exit "$failed"; ` +
				`echo "$S0"; echo @@M0; echo "$M0"; echo @@S1; cat /proc/stat; echo @@M1; cat /proc/kwmove 2>/dev/null || true`;
			const signal = AbortSignal.timeout(600000);
			try {
				for (let i = 0; i <= runs; i++) {
					const h0 = hostThreads();
					const s = performance.now();
					const r = await vm.exec("sh", ["-c", script], { signal });
					const ms = performance.now() - s;
					const h1 = hostThreads();
					if (r.exitCode !== 0) throw new Error(`exit ${r.exitCode ?? `signal ${r.signal}`}: ${r.stderr.trim().slice(0, 200)}`);
					const [s0, rest] = r.stdout.split("@@M0");
					const [m0, rest2] = rest!.split("@@S1");
					const [s1, m1] = rest2!.split("@@M1");
					const host = hostDelta(h0, h1);
					const km0 = parseKv(m0!), km1 = parseKv(m1!);
					const run: RunResult = {
						ms, guest: statDelta(parseStat(s0!), parseStat(s1!)), host,
						hostTotalMs: host.reduce((a, x) => a + x.ms, 0),
						kwmove: Object.fromEntries(Object.keys(km1).map((k) => [k, km1[k]! - (km0[k] ?? 0)])),
					};
					if (i > 0) wr.runs.push(run); // the first run is cold (decode, compile)
				}
				wr.median = median(wr.runs.map((x) => x.ms));
			} catch (e) {
				wr.error = (e as Error)?.message ?? String(e);
				if (signal.aborted) throw e;
			}
			const m = wr.runs.find((x) => x.ms === wr.median);
			if (m) {
				const g = m.guest.cpu!;
				const tot = g.user + g.nice + g.system + g.idle + g.iowait + g.irq + g.softirq;
				log(`  ${w.id.padEnd(8)} ${Math.round(wr.median)} ms  guest usr ${pct(g.user + g.nice, tot)} sys ${pct(g.system, tot)} irq ${pct(g.irq + g.softirq, tot)} idle ${pct(g.idle + g.iowait, tot)}  host ${(m.hostTotalMs / m.ms).toFixed(2)} cores`);
			} else log(`  ${w.id}: ${wr.error}`);
		}
	} catch (e) {
		res.error = (e as Error)?.message ?? String(e);
		log(`${cpus} CPU(s): ${res.error}`);
	} finally {
		await vm?.stop().catch(() => {});
	}
	return res;
}
const pct = (a: number, t: number) => `${t ? Math.round(100 * a / t) : 0}%`.padStart(4);

log(`host: ${os.cpus()[0]?.model}, ${os.availableParallelism()} threads, Node ${process.version}; distro ${distroName}, ${mem} MiB, jit ${jit}, ${runs} runs, scale ${scale}`);
const results: ConfResult[] = [];
for (const c of cpuList) results.push(await runConf(c));

// --- summary -----------------------------------------------------------------------
const base = results.find((r) => r.cpus === Math.min(...cpuList));
const ids = works.filter((w) => !only.length || only.includes(w.id)).map((w) => w.id);
const head = `| work | ${results.map((r) => `${r.cpus} CPU ms`).join(" | ")} | ${results.filter((r) => r !== base).map((r) => `eff ${r.cpus}`).join(" | ")} |`;
const rows = ids.map((id) => {
	const ms = results.map((r) => r.works.find((w) => w.id === id)?.median ?? NaN);
	const b = base?.works.find((w) => w.id === id)?.median ?? NaN;
	return `| ${id} | ${ms.map((x) => Math.round(x)).join(" | ")} | ${results.filter((r) => r !== base).map((r) => (b / (r.works.find((w) => w.id === id)?.median ?? NaN)).toFixed(2)).join(" | ")} |`;
});
// Per CPU count: guest time shares and host cores used, per workload.
const detail: string[] = [];
for (const r of results) {
	detail.push(`\n${r.cpus} CPU(s), boot ${r.bootMs} ms:\n\n| work | ms | usr | sys | irq | idle | per-CPU busy % | host cores | host threads >5% (ms) | kwmove |`);
	detail.push("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");
	for (const w of r.works) {
		const m = w.runs.find((x) => x.ms === w.median);
		if (!m) { detail.push(`| ${w.id} | ${w.error ?? "?"} |`); continue; }
		const g = m.guest.cpu!;
		const tot = g.user + g.nice + g.system + g.idle + g.iowait + g.irq + g.softirq;
		const per = Object.entries(m.guest).filter(([k]) => k !== "cpu").map(([, v]) => {
			const t = v.user + v.nice + v.system + v.idle + v.iowait + v.irq + v.softirq;
			return t ? Math.round(100 * (t - v.idle - v.iowait) / t) : 0;
		}).join("/");
		const thr = m.host.filter((x) => x.ms > m.ms * 0.05).map((x) => `${x.name}:${Math.round(x.ms)}`).join(" ");
		const km = Object.entries(m.kwmove).filter(([, v]) => v).map(([k, v]) => `${k}=${v}`).join(" ");
		detail.push(`| ${w.id} | ${Math.round(m.ms)} | ${pct(g.user + g.nice, tot)} | ${pct(g.system, tot)} | ${pct(g.irq + g.softirq, tot)} | ${pct(g.idle + g.iowait, tot)} | ${per} | ${(m.hostTotalMs / m.ms).toFixed(2)} | ${thr} | ${km} |`);
	}
}
console.log(`${os.cpus()[0]?.model}, ${os.availableParallelism()} threads, Node ${process.version}, ${new Date().toISOString().slice(0, 10)}; ${pinBin ? "copies pinned, " : ""}distro ${distroName}, ${mem} MiB, jit ${jit}, ${runs} runs (median), scale ${scale}; N copies on N CPUs\n\n${head}\n| --- | ${results.map(() => "---").join(" | ")} | ${results.filter((r) => r !== base).map(() => "---").join(" | ")} |\n${rows.join("\n")}\n${detail.join("\n")}`);
if (json) writeFileSync(json, JSON.stringify({ host: os.cpus()[0]?.model, threads: os.availableParallelism(), node: process.version, date: new Date().toISOString(), options: { distro: distroName, mem, jit, runs, scale, append, pin: !!pinBin }, results }, null, 1));
process.exit(results.some((c) => c.error || c.works.some((w) => w.error)) ? 1 : 0);
