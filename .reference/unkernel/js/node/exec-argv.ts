// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// Options for the SDK's worker_threads Workers (worker.ts, cpu.ts, wasi.ts).

/**
 * A Worker inherits the process's Node options, and Node refuses to load a
 * worker from a URL under `--input-type`, which only fits `node -e` and a
 * script on stdin (ERR_INPUT_TYPE_NOT_ALLOWED). So a process started with
 * it gives its workers no options; any other's inherit them as usual (an
 * `--import` preload reaches the workers).
 */
export function workerExecArgv(): { execArgv?: string[] } {
	return process.execArgv.some((a) => a.startsWith("--input-type")) ? { execArgv: [] } : {};
}
