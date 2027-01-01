// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Jeremy Su
import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import { mkdir, readFile, writeFile } from "node:fs/promises";
import { join, resolve } from "node:path";

const root = resolve(import.meta.dirname, "../..");
const width = process.env.I386_KERNEL_WIDTH ?? "32";
if (!["32", "64"].includes(width)) throw new Error("I386_KERNEL_WIDTH must be 32 or 64");
const out = join(root, "vendor/build/i386", width === "32" ? "matrix" : "matrix-memory64");
await mkdir(out, { recursive: true });
const results = [];
for (const cpus of [1, 2])
	for (const jit of [true, false]) {
		const kernel = `vendor/build/${cpus === 1 ? "kernel" : "kernel-smp"}/${width === "32" ? "vmlinux32.wasm" : "vmlinux"}`;
		const sha256 = createHash("sha256")
			.update(await readFile(join(root, kernel)))
			.digest("hex");
		const options = ["--cpus", String(cpus), ...(jit ? [] : ["--no-jit"])];
		for (const program of ["mixed", "kwtest", "abitest", "kwtest-x86_64", "abitest-x86_64"]) {
			const args =
				program === "mixed"
					? ["test/i386/run.mjs", ...options]
					: [
							"js/cli.ts",
							"--kernel",
							kernel,
							"--initrd",
							"base-test",
							"--distro",
							"none",
							...options,
							"--append",
							`console=hvc0 rdinit=/usr/bin/${program}`,
							"--timeout",
							"180",
						];
			const r = spawnSync(process.execPath, args, {
				cwd: root,
				env: { ...process.env, I386_KERNEL: kernel },
				encoding: "utf8",
				timeout: 210000,
				maxBuffer: 16 * 1024 * 1024,
			});
			const log = (r.stdout ?? "") + (r.stderr ?? "");
			const pass =
				program === "mixed"
					? r.status === 0
					: (r.status === 0 || (program === "abitest-x86_64" && r.status === 253)) &&
						/(?:kwtest|abitest[^:\r\n]*): (?:0|0x0+) failure\(s\)/.test(log);
			const file = `${program}-${cpus}-${jit ? "on" : "off"}.log`;
			await writeFile(join(out, file), log);
			results.push({ program, cpus, jit, width, kernel, sha256, args, status: r.status, signal: r.signal, pass, file });
			console.log(`${pass ? "PASS" : "FAIL"} ${program} cpus=${cpus} jit=${jit} status=${r.status}`);
		}
	}
await writeFile(join(out, "results.json"), JSON.stringify(results, null, 2) + "\n");
if (results.some((r) => !r.pass)) process.exitCode = 1;
