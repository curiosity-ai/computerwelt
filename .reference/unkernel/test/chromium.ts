// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// Test helper: the newest Playwright Chromium (~/.cache/ms-playwright/
// chromium-N/chrome-linux64/chrome, highest N), the browser with a WebGPU
// adapter on this host ("chromium" from PATH when there is none), and the
// flags that give it one.
import { existsSync, readdirSync } from "node:fs";
import { homedir } from "node:os";
import { join } from "node:path";

export function playwrightChromium(): string {
	const base = join(homedir(), ".cache/ms-playwright");
	const builds = existsSync(base) ? readdirSync(base).map((d) => /^chromium-(\d+)$/.exec(d)).filter((m) => m !== null) : [];
	for (const m of builds.sort((a, b) => Number(b[1]) - Number(a[1]))) {
		const p = join(base, m[0], "chrome-linux64/chrome");
		if (existsSync(p)) return p;
	}
	return "chromium";
}

/** The host's GPU (`--gpu` before any `--`, or KW_GPU=1) rather than SwiftShader, the default (the same results on a host without a GPU). */
const ownArgs = process.argv.includes("--") ? process.argv.slice(0, process.argv.indexOf("--")) : process.argv;
export const realGpu = ownArgs.includes("--gpu") || process.env.KW_GPU === "1";

/**
 * Headless Chrome's flags for a WebGPU adapter: SwiftShader's Vulkan, or
 * with `gpu` the host's GPU through Vulkan; ANGLE on the same backend gives
 * WebGPU canvases a GL backend (without one Chrome destroys the device at
 * transferToImageBitmap: vk.ts probeCanvas).
 */
export function webgpuFlags(gpu = realGpu): string[] {
	return ["--headless", "--no-sandbox", "--disable-gpu-sandbox", "--enable-unsafe-webgpu", "--enable-features=Vulkan,WebGPU", "--ignore-gpu-blocklist", "--disable-dev-shm-usage",
		...(gpu ? ["--use-angle=vulkan"] : ["--use-vulkan=swiftshader", "--use-webgpu-adapter=swiftshader", "--use-angle=swiftshader", "--enable-unsafe-swiftshader"])];
}
