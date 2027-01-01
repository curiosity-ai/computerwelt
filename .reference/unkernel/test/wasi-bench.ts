// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// What one request of a guest WASI program costs: the process and the Linux
// module's calls beside the nearest WASI ones (test/wasi/bench.c says which), on Alpine.
//
//   node test/wasi-bench.ts [--cpus 1,2] [--paths shared,messages] [--boots 5]
//                           [--runs 2] [--rounds 20] [--only NAME,...]
//                           [--against DIR] [--json FILE]
//   --cpus       1 is the UP kernel on this thread, more the SMP kernel in workers
//   --against    another checkout: its js/ and guest/src/kwwasi.c run too, by
//                turns with this one's in the same process (A B, B A, ...)
//   --boots      machines booted for each configuration and variant, one after
//                the other: what one boot measures differs from the next by
//                more than its rounds do
//   ZIG, UNKERNEL_TEST_KERNEL, UNKERNEL_TEST_DISTRO_DIR: as test/wasi-binfmt.ts
//
// Prints for each operation the median of all rounds (us a call), the
// quartiles, and with --against this/against: the mean over the boots of the
// ratio of their medians, with its 95% interval. A change counts when the
// interval leaves 1 out, and does so again; two copies of the same code
// (--against a copy) show what the machine alone does.
import { execFileSync } from "node:child_process";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const argv = process.argv.slice(2);
const opt = (f: string, d: string) => { const i = argv.indexOf(f); return i >= 0 && argv[i + 1] ? argv[i + 1]! : d; };
const boots = Number(opt("--boots", "5")), runs = Number(opt("--runs", "2")), rounds = Number(opt("--rounds", "20"));
const against = opt("--against", ""), only = opt("--only", ""), json = opt("--json", "");
const kernel = process.env.UNKERNEL_TEST_KERNEL ? path.resolve(process.env.UNKERNEL_TEST_KERNEL) : path.join(root, "vendor/build/bundle/unkernel.wasm");
const distro = path.join(path.resolve(process.env.UNKERNEL_TEST_DISTRO_DIR ?? path.join(root, "vendor/build/distro")), "alpine.erofs");
const zig = process.env.ZIG ?? "zig";

const dir = mkdtempSync(path.join(tmpdir(), "kwbench-"));
const trees = [{ name: "this", root }, ...(against ? [{ name: "against", root: path.resolve(against) }] : [])];
execFileSync(zig, ["cc", "-target", "wasm32-wasi", "-O2", "-s", "-o", path.join(dir, "bench.wasm"), path.join(root, "test/wasi/bench.c")]);
for (const t of trees)
	execFileSync(zig, ["cc", "-target", "aarch64-linux-musl", "-O2", "-s", "-mcpu=generic", "-static", "-o", path.join(dir, `kwwasi-${t.name}`), path.join(t.root, "guest/src/kwwasi.c")]);

const quantile = (v: number[], q: number) => {
	const s = [...v].sort((a, b) => a - b), at = (s.length - 1) * q, lo = Math.floor(at);
	return s[lo]! + (s[Math.min(lo + 1, s.length - 1)]! - s[lo]!) * (at - lo);
};
const us = (ns: number) => (ns / 1000).toFixed(ns < 99950 ? 1 : 0);
/** Student's t for a 95% interval, by degrees of freedom. */
const T95 = [NaN, 12.7, 4.3, 3.18, 2.78, 2.57, 2.45, 2.36, 2.31, 2.26, 2.23, 2.2, 2.18, 2.16, 2.14, 2.13];
/** The geometric mean of ratios and its 95% interval. */
function ratio(v: number[]): string {
	const l = v.map(Math.log), mean = l.reduce((a, b) => a + b) / l.length;
	if (l.length < 2) return Math.exp(mean).toFixed(2);
	const half = (T95[l.length - 1] ?? 2.1) * Math.sqrt(l.reduce((a, b) => a + (b - mean) ** 2, 0) / (l.length - 1) / l.length);
	return `${Math.exp(mean).toFixed(2)} (${Math.exp(mean - half).toFixed(2)}-${Math.exp(mean + half).toFixed(2)})`;
}
/** Every round's figures (ns a call): by configuration, variant, operation and boot. */
const all: Record<string, Record<string, Record<string, number[][]>>> = {};
try {
	for (const cpus of opt("--cpus", "1,2").split(",").map(Number)) for (const how of opt("--paths", "shared,messages").split(",")) {
		const conf = `${cpus} CPU${cpus > 1 ? "s" : ""}, ${how}`;
		const got: Record<string, Record<string, number[][]>> = all[conf] = {};
		for (let boot = 0; boot < boots; boot++) {
			const vms = [];
			for (const t of boot % 2 ? [...trees].reverse() : trees) {
				const js = (await import(pathToFileURL(path.join(t.root, "js/node.ts")).href)) as typeof import("../js/node.ts");
				const vm = await js.createKernel({ kernel, distro, cpus: cpus > 1 ? cpus : undefined, log: () => {}, mounts: { "/mnt/kw": { fs: js.nodeFs(dir), readOnly: true } } });
				js.serveWasiPrograms(vm.vsock!, { log: (m) => process.stderr.write(`${m}\n`), sharedMemory: how === "shared" });
				const sh = async (cmd: string) => {
					const r = await vm.exec("sh", ["-c", cmd], { user: "root" });
					if (r.exitCode) throw new Error(`${t.name}: ${cmd}: exit ${r.exitCode}\n${r.stdout}${r.stderr}`);
					return r.stdout;
				};
				await sh(`install -m 755 /mnt/kw/kwwasi-${t.name} /usr/lib/kw/kwwasi; cp /mnt/kw/bench.wasm /tmp/ && chmod 755 /tmp/bench.wasm
					[ -e /proc/sys/fs/binfmt_misc/wasi ] || printf '%s\\n' ':wasi:M::\\x00asm\\x01\\x00\\x00\\x00::/usr/lib/kw/kwwasi:P' > /proc/sys/fs/binfmt_misc/register`);
				got[t.name] ??= {};
				vms.push({ name: t.name, vm, sh });
			}
			for (let run = 0; run < runs; run++) for (const mode of ["plain", "caught"]) for (const { name, sh } of run % 2 ? [...vms].reverse() : vms) {
				const text = await sh(`/tmp/bench.wasm ${mode} ${rounds} '${only}'`);
				for (const line of text.trim().split("\n").filter(Boolean)) {
					const [op, ns] = line.split("\t") as [string, string];
					((got[name]![op] ??= [])[boot] ??= []).push(Number(ns));
				}
			}
			for (const { vm } of vms) await vm.stop();
		}
		console.log(`\n${conf} (Node ${process.version}, ${boots} boots, ${runs} runs of ${rounds} rounds each; us a call: median, quartiles)\n`);
		console.log(`| operation | this |${against ? " against | this/against (95%) |" : ""}\n|---|---|${against ? "---|---|" : ""}`);
		for (const [op, a] of Object.entries(got.this!)) {
			const cell = (v: number[]) => `${us(quantile(v, 0.5))} (${us(quantile(v, 0.25))}-${us(quantile(v, 0.75))})`;
			let row = `| ${op} | ${cell(a.flat())} |`;
			const b = got.against?.[op];
			if (b) row += ` ${cell(b.flat())} | ${ratio(a.map((v, i) => quantile(v, 0.5) / quantile(b[i]!, 0.5)))} |`;
			console.log(row);
		}
	}
	if (json) writeFileSync(json, JSON.stringify(all));
} finally {
	rmSync(dir, { recursive: true, force: true });
}
