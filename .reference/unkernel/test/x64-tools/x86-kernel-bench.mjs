// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Jeremy Su
// Native ISA front ends on the same unified kernel, using disposable RAM
// files only. The JSON specification describes every input and engine flag.
import { readFile, writeFile, mkdir } from "node:fs/promises";
import { resolve, dirname, join, sep } from "node:path";
import { createHash } from "node:crypto";
import { cpus, hostname, release } from "node:os";
import { spawnSync } from "node:child_process";
import { Session } from "node:inspector/promises";
import { createKernelOn } from "../../js/core/create-kernel.ts";
import { nodePlatform } from "../../js/node/platform.ts";
import { nodeFs } from "../../js/node/nodefs.ts";

const [specFile, output] = process.argv.slice(2);
if (!specFile || !output) throw new Error("usage: node test/x64-tools/x86-kernel-bench.mjs SPEC.json OUTPUT.json");
const spec = JSON.parse(await readFile(specFile, "utf8"));
const rounds = spec.rounds ?? 3;
if (!Number.isInteger(rounds) || rounds < 3 || !spec.kernels?.length || !spec.engines?.length || !spec.workloads?.length)
	throw new Error("at least three rounds, kernels, engines and workloads required");
if (spec.profiles !== undefined && (typeof spec.profiles !== "string" || !spec.profiles.length))
	throw new Error("profiles must name a diagnostic output directory");
const hash = (bytes) => createHash("sha256").update(bytes).digest("hex");
const compare = (bytes, w) => w.compareLines
	? Buffer.from(Buffer.from(bytes).toString("utf8").split("\n").filter((line) => new RegExp(w.compareLines).test(line)).join("\n"))
	: Buffer.from(bytes);
const report = { date: new Date().toISOString(), node: process.version, v8: process.versions.v8,
	host: { hostname: hostname(), release: release(), cpus: cpus() }, spec,
	specSha256: hash(await readFile(specFile)), timingEligible: !spec.diagnostic && !spec.profiles,
	inputs: [], references: [], samples: [], consoles: [], setups: [] };
const save = () => writeFile(output, JSON.stringify(report, null, 2) + "\n");
const references = new Map();
for (const file of new Set([spec.initrd, ...spec.kernels.map((k) => k.file), ...spec.workloads.map((w) => w.host.file), ...(spec.inputs ?? [])])) {
	if (file) report.inputs.push({ file: resolve(file), sha256: hash(await readFile(file)) });
}
if (spec.inputManifest) {
	const file = resolve(spec.inputManifest), base = dirname(file), bytes = await readFile(file);
	report.inputs.push({ file, sha256: hash(bytes) });
	for (const line of bytes.toString("utf8").trim().split("\n")) {
		const match = /^([0-9a-f]{64}) [ *](.+)$/.exec(line);
		if (!match) throw new Error(`invalid input manifest line: ${line}`);
		const path = resolve(base, match[2]);
		if (!path.startsWith(base + sep)) throw new Error(`input escapes manifest directory: ${path}`);
		const actual = hash(await readFile(path));
		if (actual !== match[1]) throw new Error(`input checksum mismatch: ${path}`);
		report.inputs.push({ file: path, sha256: actual });
	}
}
for (const w of spec.workloads) {
	const r = spawnSync(w.host.file, w.host.args ?? [], { cwd: w.host.cwd, env: { ...process.env, ...(w.host.env ?? {}) },
		timeout: w.timeout ?? 120000, maxBuffer: 64 << 20 });
	if (r.error || r.signal || r.status !== (w.status ?? 0)) throw new Error(`physical reference failed: ${w.name}: ${r.error ?? r.stderr}`);
	const checked = compare(r.stdout, w);
	if (w.compareLines && !checked.length) throw new Error(`${w.name}: compareLines selected no physical output`);
	references.set(w.name, { status: r.status, sha256: hash(checked) });
	report.references.push({ name: w.name, ...references.get(w.name), stdoutSha256: hash(r.stdout), stderr: r.stderr.toString("utf8"),
		stdout: r.stdout.length < 16384 ? r.stdout.toString("utf8") : undefined });
}
const platform = nodePlatform(new URL("../../js/unkernel.wasm", import.meta.url));
await mkdir(resolve(output, ".."), { recursive: true });
let invalid = 0;
const profiler = spec.profiles ? new Session() : null;
if (profiler) {
	await mkdir(spec.profiles, { recursive: true });
	profiler.connect();
	await profiler.post("Profiler.enable");
}
try {
	for (let round = 0; round < rounds; round++) for (let ki = 0; ki < spec.kernels.length; ki++) {
		const k = spec.kernels[(ki + round) % spec.kernels.length];
		let consoleText = "";
		const warnings = [];
		const vm = await createKernelOn(platform, { kernel: resolve(k.file), initrd: spec.initrd ? resolve(spec.initrd) : undefined,
			memoryMiB: spec.memoryMiB ?? 2048, cpus: spec.cpus ?? 1, jit: true,
			mounts: Object.fromEntries(Object.entries(spec.mounts ?? {}).map(([guest, host]) => [guest, nodeFs(resolve(host))])),
			onOutput: (b) => { consoleText += Buffer.from(b).toString("utf8"); },
			log: (message) => { warnings.push(String(message)); } });
		try {
			for (const command of spec.setup ?? []) {
				const r = await vm.exec(command[0], command.slice(1), { timeout: 120000 });
				report.setups.push({ kernel: k.name, round, command, status: r.exitCode, stdout: r.stdout, stderr: r.stderr });
				if (r.exitCode !== 0) throw new Error(`setup failed: ${JSON.stringify(command)}: ${r.stderr}`);
			}
			for (const w of spec.workloads) for (let ei = 0; ei < spec.engines.length; ei++) {
				const engine = spec.engines[(ei + round) % spec.engines.length];
				for (const phase of ["first", "later"]) {
					const guestRoot = engine.roots?.[w.root] ?? w.root;
					const argv = [...(guestRoot ? ["chroot", guestRoot] : []),
						...(guestRoot && w.cwd ? ["/usr/bin/kw-arm-sh", "-c", 'cd "$1" && shift && exec "$@"', "kwbench", w.cwd] : []),
						...(engine.prefix ?? []), ...w.argv];
					const before = vm.stats();
					const jitBefore = { ...before.jit };
					const warningStart = warnings.length;
					if (profiler) await profiler.post("Profiler.start");
					const t0 = performance.now();
					let result;
					try { result = await vm.exec(argv[0], argv.slice(1), { encoding: "buffer", timeout: w.timeout ?? 120000,
						env: { ...(spec.env ?? {}), ...(engine.env ?? {}), ...(w.env ?? {}) }, cwd: w.root ? undefined : w.cwd }); }
					catch (error) { result = { exitCode: null, signal: null, error: String(error), stdout: new Uint8Array(), stderr: Buffer.from(String(error)) }; }
					const ms = performance.now() - t0;
					const after = vm.stats(), jit = after.jit;
					let profile;
					if (profiler) {
						const { profile: data } = await profiler.post("Profiler.stop");
						profile = join(spec.profiles, `${report.samples.length}.cpuprofile`);
						await writeFile(profile, JSON.stringify(data));
					}
					if (before.kwemu || after.kwemu) report.timingEligible = false;
					const checked = compare(result.stdout, w), reference = references.get(w.name);
					const valid = !result.error && result.signal == null && result.exitCode === reference.status && hash(checked) === reference.sha256 && jit.failed === 0 &&
						!/(?:Kernel panic|BUG:|Bad page map)/.test(consoleText);
					if (!valid) invalid++;
					report.samples.push({ round, kernel: k.name, engine: engine.name, workload: w.name, phase, ms, valid,
						status: result.exitCode, signal: result.signal, error: result.error, jitBefore, jit, profile,
						kwemuBefore: before.kwemu, kwemu: after.kwemu,
						warnings: warnings.slice(warningStart), stdoutSha256: hash(result.stdout), comparedSha256: hash(checked),
						stdout: result.stdout.length < 16384 ? Buffer.from(result.stdout).toString("utf8") : undefined,
						stderr: Buffer.from(result.stderr).toString("utf8") });
					await save();
					console.error(`${k.name} ${engine.name} ${w.name} ${phase} round=${round + 1} ${ms.toFixed(1)} ms valid=${valid}`);
				}
			}
		} finally {
			await vm.stop();
			report.consoles.push({ kernel: k.name, round, text: consoleText, warnings });
			await save();
		}
	}
} finally {
	profiler?.disconnect();
	await save();
}
const median = (a) => { a.sort((x, y) => x - y); return (a[Math.floor(a.length / 2)] + a[Math.ceil(a.length / 2) - 1]) / 2; };
for (const k of spec.kernels) for (const w of spec.workloads) for (const e of spec.engines) for (const phase of ["first", "later"]) {
	const samples = report.samples.filter((s) => s.kernel === k.name && s.workload === w.name && s.engine === e.name && s.phase === phase);
	const times = samples.filter((s) => s.valid).map((s) => s.ms);
	console.log(`${k.name}\t${w.name}\t${e.name}\t${phase}\t${times.length !== rounds ? "INVALID" : !report.timingEligible ? "DIAGNOSTIC" : `${median(times).toFixed(2)} ms (${Math.min(...times).toFixed(2)}–${Math.max(...times).toFixed(2)})`}`);
}
if (invalid) process.exitCode = 1;
