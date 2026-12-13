// Runs ../workloads.json on the original unkernel SDK (the npm package) and
// prints JSON lines in the shape Program.cs prints.
//
//   UNKERNEL_PKG=/path/to/node_modules/unkernel node bench.mjs [--rounds N] [--no-jit] [--cpus N] [--only substring] [--workloads FILE] [--kernel FILE]
//
// --kernel runs another kernel than the package's own (this repository's kernel/unkernel.wasm, so
// both hosts run the same module: bench/codegen-compare does, to pair functions by index).
import { appendFileSync, readFileSync } from "node:fs";
import path from "node:path";
import { pathToFileURL, fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const pkg = process.env.UNKERNEL_PKG;
if (!pkg) {
	console.error("set UNKERNEL_PKG to an unpacked unkernel npm package");
	process.exit(2);
}
const sdk = await import(pathToFileURL(path.join(pkg, "dist/node.mjs")).href);
const argv = process.argv.slice(2);
const rounds = argv.includes("--rounds") ? Number(argv[argv.indexOf("--rounds") + 1]) : 3;
const jit = !argv.includes("--no-jit");
const cpus = argv.includes("--cpus") ? Number(argv[argv.indexOf("--cpus") + 1]) : 1;
const only = argv.includes("--only") ? argv[argv.indexOf("--only") + 1] : null;
const engine = (jit ? "node" : "node-nojit") + (cpus > 1 ? `-${cpus}cpu` : "");
const workloads = JSON.parse(readFileSync(argv.includes("--workloads") ? path.resolve(argv[argv.indexOf("--workloads") + 1]) : path.join(here, "../workloads.json"), "utf8"));
const emit = (name, round, ms, note) => console.log(JSON.stringify({ engine, name, round, ms: Math.round(ms * 10) / 10, note: note ?? null }));

let t = performance.now();
const kernelUrl = argv.includes("--kernel") ? pathToFileURL(path.resolve(argv[argv.indexOf("--kernel") + 1])) : sdk.bundledKernelUrl;
const module = await sdk.loadKernelModule(kernelUrl, { smp: cpus > 1 });
emit("load module", 0, performance.now() - t);

for (let round = 1; round <= rounds; round++) {
	t = performance.now();
	const k = await sdk.createKernel({ kernel: module, cpus, jit, log: () => {} });
	await k.exec("true", [], { timeout: 600000 });
	emit("boot to first exec", round, performance.now() - t);
	for (const w of workloads) {
		if (only !== null && !w.name.includes(only)) continue;
		const repeat = Math.max(1, w.repeat ?? 1);
		// inputFile: a host file as the input ($NAME: the file an environment variable names).
		const input = w.inputFile ? new Uint8Array(readFileSync(w.inputFile.startsWith("$") ? process.env[w.inputFile.slice(1)] : w.inputFile)) : new Uint8Array(w.inputBytes ?? 0);
		t = performance.now();
		const window0 = process.hrtime.bigint();
		let r;
		for (let i = 0; i < repeat; i++) r = await k.exec(w.file, w.args, { input, encoding: "buffer", maxBuffer: 64 << 20 });
		const ms = (performance.now() - t) / repeat;
		// BENCH_WINDOW_LOG=FILE: the workload's start and end, CLOCK_MONOTONIC ns (as Program.cs writes them).
		if (process.env.BENCH_WINDOW_LOG) appendFileSync(process.env.BENCH_WINDOW_LOG, `${w.name}\t${round}\t${window0}\t${process.hrtime.bigint()}\n`);
		const out = new TextDecoder().decode(r.stdout);
		const bad = r.exitCode !== 0 ? `exit ${r.exitCode}` : w.expect && out !== w.expect ? `unexpected output ${out}` : w.outputBytes && r.stdout.length !== w.outputBytes ? `${r.stdout.length} bytes of output` : null;
		emit(w.name, round, ms, bad);
	}
	await k.stop();
}
process.exit(0);
