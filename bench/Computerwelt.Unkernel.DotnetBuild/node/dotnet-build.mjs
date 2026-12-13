// The same guest steps as `Program.cs linux`, on the original unkernel SDK (the npm package):
// the .NET SDK image's files (a host directory) mounted read-only over 9p, an overlay with a
// tmpfs upper over it, chrooted into, and dotnet new / restore / build run there.
//
//   UNKERNEL_PKG=/path/to/package node dotnet-build.mjs ROOTDIR [--kernel path.wasm] [--memory MiB] [--no-jit]
import { readFileSync } from "node:fs";
import path from "node:path";
import { pathToFileURL, fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const sdk = await import(pathToFileURL(path.join(process.env.UNKERNEL_PKG, "dist/node.mjs")).href);
const argv = process.argv.slice(2);
const opt = (n, d) => (argv.includes(n) ? argv[argv.indexOf(n) + 1] : d);
const root = argv[0];
const spec = JSON.parse(readFileSync(path.join(here, "../steps.json"), "utf8"));
const kernelSrc = opt("--kernel", null);
const engine = "node" + (kernelSrc ? "-" + path.basename(kernelSrc) : "-bundled") + (argv.includes("--no-jit") ? "-nojit" : "");
const emit = (o) => console.log(JSON.stringify({ engine, ...o }));

let t = performance.now();
const module = await sdk.loadKernelModule(kernelSrc ?? sdk.bundledKernelUrl);
const k = await sdk.createKernel({
	kernel: module,
	memoryMiB: Number(opt("--memory", "3072")),
	jit: !argv.includes("--no-jit"),
	log: (m) => process.stderr.write(m + "\n"),
	mounts: { "/cw/l/0": { fs: sdk.nodeFs(root), readOnly: true } },
});
let r = await k.exec("/bin/sh", ["-c", spec.setup], { timeout: 600000 });
emit({ name: "boot + setup", seconds: +((performance.now() - t) / 1000).toFixed(2), exit: r.exitCode, out: (r.stdout + r.stderr).trim().slice(-300) });
for (const [name, script] of spec.steps) {
	t = performance.now();
	r = await k.exec("/bin/chroot", ["/cw/r", "/usr/bin/env", "-i", ...spec.env, "/bin/sh", "-c", script], { timeout: 3600000 });
	const out = (r.stdout + r.stderr).split("\n").filter((l) => /Csc|Time Elapsed|error|rror\(s\)|^\d+\.\d+/.test(l)).join(" | ");
	emit({ name, seconds: +((performance.now() - t) / 1000).toFixed(2), exit: r.exitCode, out });
}
const s = k.jitStats?.() ?? null;
if (s) emit({ name: "jit", stats: s });
process.exit(0);
