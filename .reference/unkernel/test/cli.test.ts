// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Nicko van Someren <nicko@nicko.org>
// The CLI's --run: a command in the guest, its stdio, and its exit status as
// the CLI's, run as `node js/cli.ts` in a child process.
//
//   node --test test/cli.test.ts
//   UNKERNEL_TEST_BASE_KERNEL=path ...   # another bundle (default vendor/build/bundle/unkernel.wasm)
//
// Skips what is not built (kernel/build.sh base, kernel/build.sh distro alpine).
// Pipes only: the pty path needs a terminal (`script -q /dev/null node js/cli.ts --run tty`).
import test, { describe } from "node:test";
import assert from "node:assert/strict";
import { spawn, type ChildProcess } from "node:child_process";
import { existsSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const cli = path.join(root, "js/cli.ts");
const kernel = path.resolve(process.env.UNKERNEL_TEST_BASE_KERNEL ?? path.join(root, "vendor/build/bundle/unkernel.wasm"));
const noKernel = !existsSync(kernel) && `no ${kernel} (kernel/build.sh base)`;
const noAlpine = noKernel || (!existsSync(path.join(root, "vendor/build/distro/alpine.erofs")) && "no vendor/build/distro/alpine.erofs (kernel/build.sh distro alpine)");

interface Run { code: number | null; stdout: string; stderr: string }

/** The CLI with `args` (the base shell, no network, unless args say otherwise), `input` on stdin; `onStdout` is called with the process after each output. */
function run(args: string[], input = "", distro = "none", onStdout?: (p: ChildProcess) => void): Promise<Run> {
	return new Promise((resolve, reject) => {
		const p = spawn(process.execPath, [cli, "--kernel", kernel, "--distro", distro, "--no-net", "--mem", "512", "--timeout", "150", ...args]);
		let stdout = "", stderr = "";
		p.stdout.setEncoding("utf8").on("data", (d: string) => {
			stdout += d;
			onStdout?.(p);
		});
		p.stderr.setEncoding("utf8").on("data", (d: string) => (stderr += d));
		p.on("error", reject);
		p.on("close", (code) => resolve({ code, stdout, stderr }));
		p.stdin.end(input);
	});
}

describe("cli --run", { skip: noKernel, concurrency: 1 }, () => {
	test("exits with the command's status; stdout has only its output, stderr its errors", async () => {
		const r = await run(["--run", "echo out; echo err >&2; exit 42"]);
		assert.equal(r.code, 42, r.stderr);
		assert.equal(r.stdout, "out\n");
		assert.match(r.stderr, /^err$/m);
		assert.match(r.stderr, /--run: the command exited with 42 \(code 42\)/);
	});

	test("stdin reaches the command, with EOF; exit 0", async () => {
		const r = await run(["--run", "tr a-z A-Z"], "hello\nworld\n");
		assert.equal(r.code, 0, r.stderr);
		assert.equal(r.stdout, "HELLO\nWORLD\n");
	});

	test("a signal gives 128 + its number, a missing command the shell's 127", async () => {
		const killed = await run(["--run", "kill -TERM $$"]);
		assert.equal(killed.code, 143, killed.stderr);
		const missing = await run(["--run", "no-such-command-here"]);
		assert.equal(missing.code, 127, missing.stderr);
		assert.match(missing.stderr, /no-such-command-here: not found/);
	});

	test("a closed stdout (`| head -1`) is SIGPIPE for the command: 141", async () => {
		const r = await run(["--run", "yes"], "", "none", (p) => p.stdout!.destroy());
		assert.equal(r.code, 141, r.stderr);
		assert.match(r.stdout, /^y\n/);
		assert.doesNotMatch(r.stderr, /EPIPE/);
	});

	test("a command that cannot start (an unknown user) gives 125", async () => {
		const r = await run(["--user", "nosuch", "--run", "true"]);
		assert.equal(r.code, 125, r.stderr);
		assert.match(r.stderr, /--run: kwtty: no user nosuch/);
		assert.equal(r.stdout, "");
	});

	test("a guest that powers off before the command ended gives 125, not 0", async () => {
		const r = await run(["--run", "echo started; sleep 1; poweroff -f; sleep 60"]);
		assert.equal(r.code, 125, r.stderr);
		assert.equal(r.stdout, "started\n");
		assert.match(r.stderr, /--run: the guest powered off before the command ended/);
	});

	test("SIGINT and SIGTERM power the guest off: 130 and 143", async () => {
		for (const [sig, code] of [["SIGINT", 130], ["SIGTERM", 143]] as const) {
			const r = await run(["--run", "echo started; sleep 60"], "", "none", (p) => p.kill(sig));
			assert.equal(r.code, code, r.stderr);
			assert.equal(r.stdout, "started\n");
			assert.match(r.stderr, new RegExp(`kernel exited: halt; --run: ${sig} \\(code ${code}\\)`));
		}
	});

	test("refused with --no-vsock, --input or no command, before booting", async () => {
		for (const [args, msg] of [
			[["--no-vsock", "--run", "true"], /--run needs vsock/],
			[["--input", "x", "--run", "true"], /--run and --input/],
			[["--run"], /--run "command"/],
			[["--cwd", "/tmp"], /--cwd needs --run/],
			[["--cwd", "tmp", "--run", "true"], /--cwd GUESTDIR: an absolute path/],
		] as const) {
			const r = await run([...args]);
			assert.equal(r.code, 1, r.stderr);
			assert.match(r.stderr, msg);
			assert.doesNotMatch(r.stderr, /\[host\] kernel /);
		}
	});

	test("--cwd: the command starts there (a host directory through --mount); one that cannot be entered gives 125", async (t) => {
		const dir = mkdtempSync(path.join(tmpdir(), "unkernel-cli-"));
		t.after(() => rmSync(dir, { recursive: true, force: true }));
		writeFileSync(path.join(dir, "hello.txt"), "from the host\n");
		const r = await run(["--mount", `${dir}:/work`, "--cwd", "/work", "--run", "pwd; cat hello.txt"]);
		assert.equal(r.code, 0, r.stderr);
		assert.equal(r.stdout, "/work\nfrom the host\n");
		const missing = await run(["--cwd", "/no/such/dir", "--run", "true"]);
		assert.equal(missing.code, 125, missing.stderr);
		assert.match(missing.stderr, /--run: .*\/no\/such\/dir/);
	});

	test("on Alpine: as the image's user, or --user's", { skip: noAlpine }, async () => {
		const r = await run(["--run", "id -un; cat /etc/alpine-release"], "", "alpine");
		assert.equal(r.code, 0, r.stderr);
		assert.match(r.stdout, /^user\n\d+\.\d+\.\d+\n$/);
		const asRoot = await run(["--user", "root", "--run", "id -u"], "", "alpine");
		assert.equal(asRoot.code, 0, asRoot.stderr);
		assert.equal(asRoot.stdout, "0\n");
	});
});
