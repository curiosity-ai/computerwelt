// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// gx, the host side of guest graphics: the only module of it an embedder
// imports. Gx (gx.ts) on the owner's thread, GxWorker (worker.ts) next to a
// kernel on another one, GxHandle (handle.ts) under the machine's handle,
// and in host.ts what gx needs of its embedder.

// The seam.
export { Gx } from "./gx.ts";
export type { GxAssets, GxContext, GxDeviceStats, GxOptions } from "./gx.ts";
export { GxWorker } from "./worker.ts";
export { GxHandle } from "./handle.ts";
export type { GxHosts } from "./handle.ts";
export { GxNoProgramError } from "./host.ts";
export type {
	GxCameraFrame, GxCameraFrames, GxCameraStats, GxCameraVideoFrame, GxChannel, GxConnection, GxDeviceContext, GxDeviceFactory, GxDisplay, GxDisplayMode, GxDisplaySize, GxDisplaySource,
	GxFrame, GxGuest, GxListener, GxLog, GxRun, GxRunResult, GxVirtioDevice, GxVirtqBuffer, GxVirtqChain, GxVirtqueue, GxVsock,
} from "./host.ts";

// What a machine's user sees of each API.
export { GL_FORWARDER, GL_PORT, GlHost } from "./gl.ts";
export type { GlOption, GlOptions, GlRendererStatus, GlStats, VirglTotals } from "./gl.ts";
export { Deframer, MUX, StreamHost, frame } from "./gl-stream.ts";
export type { StreamHostStats, VtestRenderer } from "./gl-stream.ts";
export { VK_PORT, VkHost } from "./vk.ts";
export type { VkExternalRef, VkGpuAdapter, VkGpuDevice, VkOption, VkOptions, VkRendererStatus, VkStats } from "./vk.ts";
export { VA_PORT, VaHost } from "./va.ts";
export type { VaContextStats, VaOption, VaOptions, VaStats, VaStatus } from "./va.ts";
export type { VirtioGpuStats } from "./virtio-gpu.ts";
