// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Jeremy Su
import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import { mkdir, readFile, writeFile } from "node:fs/promises";
import { cpus } from "node:os";
import { join, resolve } from "node:path";

const root = resolve(import.meta.dirname, "../..");
const [before, after, output = "vendor/build/i386/benchmark"] = process.argv.slice(2);
if (!before || !after) throw new Error("usage: node test/i386/benchmark.mjs BEFORE.wasm AFTER.wasm [OUTPUT]");
const out = resolve(root, output);
await mkdir(out, { recursive: true });
const rounds = Number(process.env.I386_BENCH_ROUNDS ?? 3);
if (!Number.isSafeInteger(rounds) || rounds < 1 || rounds > 20) throw new Error("I386_BENCH_ROUNDS must be an integer from 1 to 20");
await writeFile(
	join(out, "metadata.json"),
	JSON.stringify(
		{
			node: process.version,
			cpu: cpus()[0]?.model,
			guestCPUs: 1,
			memoryMiB: 2048,
			jit: true,
			rounds,
			runs: 7,
			protocol: "one first-execution suite pass followed by six complete warm passes",
			environment: Object.fromEntries(["KW_JIT_CHAIN", "KW_JIT_V2", "KW_JIT_TAIL", "KW_JIT_COST"].map((k) => [k, process.env[k] ?? null])),
		},
		null,
		2,
	) + "\n",
);
const referenceData = Buffer.alloc(4 * 1024 * 1024);
for (let i = 0; i < referenceData.length; ++i) referenceData[i] = i & 255;
const expectedDigest = createHash("sha256").update(referenceData).digest("hex");
const samples = [];
for (let round = 0; round < rounds; round++)
	for (const variant of round % 2 ? ["after", "before"] : ["before", "after"]) {
		const kernel = variant === "before" ? before : after;
		const hash = createHash("sha256")
			.update(await readFile(resolve(root, kernel)))
			.digest("hex");
		const args = [
			"js/cli.ts",
			"--kernel",
			kernel,
			"--initrd",
			"vendor/build/i386/test.cpio",
			"--distro",
			"none",
			"--mem",
			"2048",
			"--timeout",
			"180",
			"--input",
			"{2}/usr/bin/driver; echo BENCH-RC:$?; /usr/bin/busybox-i386 sha256sum /tmp/bench-data; poweroff\n",
		];
		const r = spawnSync(process.execPath, args, { cwd: root, encoding: "utf8", timeout: 210000, maxBuffer: 8 * 1024 * 1024 });
		const log = (r.stdout ?? "") + (r.stderr ?? "");
		await writeFile(join(out, `${variant}-${round}.log`), log);
		if (r.status !== 0 || !/^BENCH-RC:0\r?$/m.test(log)) throw new Error(`${variant} round ${round} failed: ${log.slice(-2000)}`);
		if (!log.includes(expectedDigest + "  /tmp/bench-data")) throw new Error(`${variant} round ${round}: BusyBox digest mismatch`);
		const rows = [...log.matchAll(/^BENCH (\S+) (\S+) (\d+) ([\d.]+)\r?$/gm)];
		if (rows.length !== 126) throw new Error(`expected 126 samples, got ${rows.length}`);
		for (const [, isa, workload, run, ms] of rows) samples.push({ variant, round, isa, workload, run: +run, ms: +ms, kernel, hash });
		console.log(`${variant} round ${round}: ${rows.length} samples`);
	}
await writeFile(join(out, "samples.json"), JSON.stringify(samples, null, 2) + "\n");
function median(a) {
	a = [...a].sort((x, y) => x - y);
	return (a[(a.length - 1) >> 1] + a[a.length >> 1]) / 2;
}
const table = [];
for (const row of samples.filter((x) => x.variant === "before" && x.round === 0 && x.run === 0)) {
	const record = { isa: row.isa, workload: row.workload };
	for (const phase of ["first", "warm"])
		for (const variant of ["before", "after"]) {
			const a = samples
				.filter(
					(x) => x.variant === variant && x.isa === row.isa && x.workload === row.workload && (phase === "first" ? x.run === 0 : x.run > 0),
				)
				.map((x) => x.ms);
			record[`${phase}_${variant}`] = { median: median(a), n: a.length, min: Math.min(...a), max: Math.max(...a) };
		}
	record.change = (record.warm_after.median / record.warm_before.median - 1) * 100;
	table.push(record);
}
await writeFile(join(out, "summary.json"), JSON.stringify(table, null, 2) + "\n");
console.table(
	table.map((x) => ({
		isa: x.isa,
		workload: x.workload,
		before: x.warm_before.median,
		after: x.warm_after.median,
		change: x.change.toFixed(1) + "%",
		n: x.warm_after.n,
		firstBefore: x.first_before.median,
		firstAfter: x.first_after.median,
	})),
);
