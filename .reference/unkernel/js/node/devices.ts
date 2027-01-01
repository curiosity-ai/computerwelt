// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// The Node device kinds (core/devices.ts): "file" disks and "direct"
// networking over host sockets. Used by the Node platform on the caller's
// thread and by the kernel worker (worker-entry.ts).

import { coreDevices, extendDevices, type DeviceContext, type DeviceRegistry, type FileDiskSpec } from "../core/devices.ts";
import { FileCowDisk, FileDisk } from "./disk.ts";
import { directBackend } from "./net.ts";

export const nodeDevices: DeviceRegistry = extendDevices(coreDevices, {
	disks: {
		file: (spec: FileDiskSpec, ctx: DeviceContext) =>
			spec.snapshot && !spec.readOnly ? new FileCowDisk(spec.path, ctx.log) : new FileDisk(spec.path, { readOnly: spec.readOnly }),
	},
	backends: {
		direct: () => directBackend(),
	},
});
