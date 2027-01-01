// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Kotaro Chikuba
import { CameraFrameStore, prepareCamera } from "./camera.ts";
import { Gx, startGx } from "./gx.ts";
import {
	attachBluetoothController, attachSerialBackends, bootLocalKernel, prepareKernelBoot,
	type CreateKernelOptions, type KernelHandle, type KernelInstance, type Platform, type WorkerOption,
} from "./instance.ts";
import { watchDefaultUser } from "./tty.ts";
import { attachUsbBackends } from "./usb.ts";
import { checkWorkerOptions, createKernelInWorker, type WorkerKernel } from "./worker-host.ts";

/** SDK entry for a platform. Graphics (gx.ts) and worker creation live here. */
export function createKernelOn(platform: Platform, opts: CreateKernelOptions & { worker: true }): Promise<WorkerKernel>;
export function createKernelOn(platform: Platform, opts?: CreateKernelOptions & { worker?: false }): Promise<KernelInstance>;
export function createKernelOn(platform: Platform, opts?: CreateKernelOptions & WorkerOption): Promise<KernelHandle>;
export async function createKernelOn(platform: Platform, options: CreateKernelOptions & WorkerOption = {}): Promise<KernelHandle> {
	const { options: given, ...context } = prepareKernelBoot(options);
	const { vopt, raw, mounts, commands, progress, log } = context;
	const hostVsock = !!vopt && !raw;
	const gx = new Gx(given, { vsock: hostVsock, restoring: !!given.restore, assets: platform.gx?.(), log });
	const opts = gx.needsDisplay && given.display == null ? { ...given, display: true } : given;
	await prepareCamera(opts.camera, log);
	const cameraStore = gx.wantsCameraFrames && typeof opts.camera === "object" && opts.camera.read ? new CameraFrameStore() : undefined;
	const attach = (vm: KernelInstance | WorkerKernel) => startGx(gx, vm.vsock, cameraStore);
	if (opts.worker) {
		checkWorkerOptions(platform, opts);
		const vm = await createKernelInWorker(platform, opts, progress, gx, mounts, cameraStore);
		if (opts.distro !== undefined && vm.vsock) watchDefaultUser(vm.vsock, log);
		if (vm.serial) attachSerialBackends(vm.serial, typeof opts.serial === "object" ? opts.serial.attach : undefined, log);
		if (vm.bluetooth && typeof opts.bluetooth === "object" && opts.bluetooth.attach) attachBluetoothController(vm.bluetooth, opts.bluetooth.attach, log);
		if (vm.usb) attachUsbBackends(vm.usb, typeof opts.usb === "object" ? opts.usb.attach : undefined, log);
		vm.startMounts(mounts);
		vm.startCommands(commands);
		attach(vm);
		return vm;
	}
	return bootLocalKernel(platform, opts, context, {
		gx,
		cameraStore,
		attach,
	});
}
