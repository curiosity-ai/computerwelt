// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Jeremy Su
import { createHash } from "node:crypto";
import { readFile } from "node:fs/promises";
import { resolve } from "node:path";

import { openPage, startServer } from "../../web/test/lib.mjs";

const root = resolve(import.meta.dirname, "../..");
const bundle = resolve(root, "vendor/build/i386/browser.wasm");
const server = await startServer({
	port: 8097,
	host: "127.0.0.1",
	dev: true,
	env: { KW_KERNEL: bundle, KW_DISTROS: resolve(root, "vendor/build/distro") },
});
let page;
try {
	page = await openPage("i386");
	await page.goto("http://127.0.0.1:8097/?distro=none&data=0&cpus=1&worker=1&gl=0&gpu=0&sound=0&net=none");
	await page.waitFor("globalThis.KW?.vm", "kernel handle", 120000);
	const result = await page.evaluate(
		`KW.vm.exec('sh', ['-c', 'uname -v; /usr/bin/mixed-a64 8 && /usr/bin/abi-static && /usr/bin/abi-musl && /usr/bin/abi-glibc && /usr/bin/busybox-i386 sha256sum /usr/bin/abi-static'], {timeout: 120000}).then(r=>({code:r.exitCode, out:r.stdout, err:r.stderr}))`,
	);
	console.log(JSON.stringify(result, null, 2));
	const served = await page.evaluate(
		`fetch(KW.config.kernelUrl).then(r=>r.arrayBuffer()).then(async b=>Array.from(new Uint8Array(await crypto.subtle.digest('SHA-256',b))).map(x=>x.toString(16).padStart(2,'0')).join(''))`,
	);
	// pageSource splits the bundle into its UP form (no SMP custom section).
	const expected = createHash("sha256")
		.update(await readFile(bundle))
		.digest("hex");
	console.log(JSON.stringify({ expected, served, browser: await page.evaluate("navigator.userAgent") }));
	if (
		result.code ||
		(result.out.match(/i386-inspect: vdso=1 ptrace-fp=1 failures=0/g) ?? []).length !== 3 ||
		(result.out.match(/i386-abi: pointer=4 syscall=20 signals=2 failures=0/g) ?? []).length !== 3 ||
		!result.out.includes("mixed3: i386 pointer=4 left=0") ||
		expected !== served
	)
		throw new Error("browser validation failed");
} finally {
	await page?.close();
	await server.kill();
}
