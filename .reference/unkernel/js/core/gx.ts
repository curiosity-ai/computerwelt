// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// Guest graphics (graphics/js: virtio-gpu, GL, Vulkan, VA-API) in the SDK. This is
// the only file of js/ that knows gx, besides the public names index.ts
// re-exports: it gives gx what it needs of a machine (graphics/js/host.ts) and
// the rest of the SDK gx's types. Kernel takes gx's devices as any virtio
// device (virtio.ts VirtioDeviceFactory), and worker mode carries its
// messages unread ("gx", worker-protocol.ts).

import { Gx, GxHandle, GxNoProgramError, GxWorker, type GxAssets, type GxChannel, type GxDeviceStats, type GxHosts, type GxOptions, type GxRun } from "../../graphics/js/index.ts";
import type { CameraFrameStore } from "./camera.ts";
import { guestRun, noKwbox } from "./mounts.ts";
import { PtyError } from "./tty.ts";
import type { Vsock } from "./vsock.ts";

export { Gx, GxHandle, GxWorker };
export type { GxAssets, GxChannel, GxDeviceStats, GxHosts, GxOptions };

/** Once the kernel runs: its guest for gx (`vsock` undefined: none, or raw). */
export function startGx(gx: Gx, vsock: Vsock | undefined, camera: CameraFrameStore | undefined): void {
	const run: GxRun = async ([file, ...args], timeout) => {
		if (!vsock) throw new Error("no vsock device to reach the guest through");
		try {
			return await guestRun(vsock, file!, args, timeout);
		} catch (e) {
			if (e instanceof PtyError && e.code === "EREMOTE" && noKwbox(e.message)) throw new GxNoProgramError(e.message, { cause: e });
			throw e;
		}
	};
	gx.start({ vsock, run, camera });
}
