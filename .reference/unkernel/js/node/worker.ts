// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// Start the kernel worker (worker-entry.ts) on a worker_threads Worker, for
// createKernel({ worker: true }) (core/worker-host.ts).
//
// From source, Node starts the worker from worker-entry.ts itself. `pnpm
// build` (build.config.ts) bundles worker-entry.ts into one minified ES
// module and replaces the URL of worker-entry.ts below (the expression
// must appear exactly once in this file) with a data: URL of that code,
// so the published package has no worker file to find and nothing for a
// downstream bundler to resolve.

import { Worker } from "node:worker_threads";
import type { WorkerEndpoint } from "../core/worker-protocol.ts";
import { workerExecArgv } from "./exec-argv.ts";

export function spawnNodeWorker(): WorkerEndpoint {
	const w = new Worker(new URL("./worker-entry.ts", import.meta.url), { name: "unkernel", ...workerExecArgv() });
	return {
		post: (msg, transfer) => w.postMessage(msg, transfer),
		listen(h) {
			w.on("message", h.message);
			w.on("error", h.error);
			w.on("exit", h.exit);
		},
		terminate: () => void w.terminate(),
	};
}

/**
 * spawnNodeWorker() ahead of its listener: what the worker reports before
 * listen(), such as a failed start (an "error" event nobody listens to
 * would end the process), is kept and passed on then.
 */
export function prestartNodeWorker(): WorkerEndpoint {
	type Handlers = Parameters<WorkerEndpoint["listen"]>[0];
	const worker = spawnNodeWorker();
	const early: Array<(h: Handlers) => void> = [];
	let handlers: Handlers | undefined;
	const pass = (event: (h: Handlers) => void) => {
		if (handlers) event(handlers);
		else early.push(event);
	};
	worker.listen({
		message: (msg) => pass((h) => h.message(msg)),
		error: (err) => pass((h) => h.error(err)),
		exit: () => pass((h) => h.exit()),
	});
	return {
		...worker,
		// Not from inside listen(): the caller expects events later, as from a new worker.
		listen: (h) => queueMicrotask(() => {
			handlers = h;
			for (const event of early.splice(0)) event(h);
		}),
	};
}
