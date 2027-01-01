// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// What a running machine's handle gets from gx: a member per graphics API.
// The embedder's handle classes extend GxHandle, so they name none of them.
// Types only from the rest of gx: a kernel worker's bundle has this file
// without the hosts.

import type { GlHost } from "./gl.ts";
import type { Gx } from "./gx.ts";
import type { VaHost } from "./va.ts";
import type { VkHost } from "./vk.ts";

/** The graphics APIs' host sides, each where its option was given and could start; on the owner's thread. */
export interface GxHosts {
	/** With the gl option, where it could start: the renderer's host side (ready, stats); it runs on this thread in both modes. */
	readonly gl: GlHost | undefined;
	/** With the vk option, where it could start: the Vulkan renderer's host side (status, stats); on this thread in both modes. */
	readonly vk: VkHost | undefined;
	/** With the va option, where it could start: the VA-API decoder's host side (status, stats); on this thread in both modes. */
	readonly va: VaHost | undefined;
}

/** @internal The base of the embedder's handle classes: attachGx() once, then the hosts as they start. */
export abstract class GxHandle implements GxHosts {
	#gx: Gx | undefined;

	/** @internal Before the kernel runs. */
	attachGx(gx: Gx | undefined): void {
		this.#gx = gx;
	}

	/** What attachGx() gave (nothing on a kernel worker's own thread). */
	protected get gx(): Gx | undefined {
		return this.#gx;
	}

	/** With the gl option: the GL renderer's host side (gl.ts), or undefined. */
	get gl(): GlHost | undefined {
		return this.#gx?.gl;
	}

	/** With the vk option: the Vulkan renderer's host side (vk.ts), or undefined. */
	get vk(): VkHost | undefined {
		return this.#gx?.vk;
	}

	/** With the va option: the VA-API decoder's host side (va.ts), or undefined. */
	get va(): VaHost | undefined {
		return this.#gx?.va;
	}
}
