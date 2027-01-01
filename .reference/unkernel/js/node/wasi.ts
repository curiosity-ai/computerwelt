// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// The guest's WASI programs on Node (core/wasi-exec.ts): each in a
// worker_threads Worker running wasi-entry.ts, started by the owner of
// vm.vsock. serveWasiPrograms() is core's with this spawner, which also
// gives each worker's CPU time (worker.cpuUsage(), for threaded programs'
// process clock).
//
// From source, Node starts the worker from wasi-entry.ts itself. `pnpm
// build` (build.config.ts, WORKERS) replaces the URL below (it must appear
// exactly once in this file) with a data: URL of the bundled entry.

import { Worker } from "node:worker_threads";
import type { Vsock } from "../core/vsock.ts";
import { serveWasiProgramsWith, type WasiExecOptions, type WasiExecServer } from "../core/wasi-exec.ts";
import type { WasiFromProgram, WasiProgramEndpoint } from "../core/wasi-program.ts";
import { workerExecArgv } from "./exec-argv.ts";

/**
 * WasiExecOptions.stackSizeMb's default. Node's own, 4 MiB, ends programs that
 * run natively on a thread's 8 MiB: the engine's frames are larger. The worker's
 * thread maps it, and the system gives it memory as it is used.
 */
const STACK_MB = 64;

export function spawnNodeWasi(stackSizeMb = STACK_MB): WasiProgramEndpoint {
	const w = new Worker(new URL("./wasi-entry.ts", import.meta.url), { name: "unkernel-wasi", resourceLimits: { stackSizeMb }, ...workerExecArgv() });
	return {
		post: (msg, transfer) => w.postMessage(msg, transfer),
		listen(h) {
			w.on("message", (m: WasiFromProgram) => h.message(m));
			w.on("error", h.error);
			w.on("exit", () => h.exit());
			// A program never keeps the process alive: it belongs to the machine, whose end ends it.
			// After the "message" listener, which refs the worker again (Node 24, Bun).
			w.unref();
		},
		terminate: () => void w.terminate(),
		// Read on the worker's thread (an interrupt, also while it computes or waits); Node 24.6 and later.
		...(typeof w.cpuUsage === "function" && { cpuUsage: () => w.cpuUsage().then((u) => u.user + u.system) }),
	};
}

/** Run the guest's WASI programs (kwwasi, vsock port 1021) on this host, each in a worker thread. */
export function serveWasiPrograms(vsock: Vsock, opts: WasiExecOptions = {}): WasiExecServer {
	const { stackSizeMb } = opts;
	if (stackSizeMb !== undefined && !(stackSizeMb >= 1 && stackSizeMb <= 1024)) throw new RangeError(`serveWasiPrograms: a stackSizeMb of ${stackSizeMb}; it is 1 to 1024`);
	return serveWasiProgramsWith(vsock, { ...opts, spawn: () => spawnNodeWasi(stackSizeMb) });
}
