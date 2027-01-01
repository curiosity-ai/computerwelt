// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
//! The x86 C ABI of include/kw_emu.h (kw_x64_*) on the shared core.

const std = @import("std");
const core = @import("../cpu/core.zig");
const kwemu = @import("../emu/kwemu.zig");
const c = @import("state.zig");
const d = @import("decode.zig");
const tier = @import("tier.zig");
const kw_h = @import("kw_h");

pub const Regs = c.Regs;
const Cpu = kwemu.Cpu;

const poll_every: u32 = 64;

comptime {
    const H = kw_h.struct_kw_x64_regs;
    std.debug.assert(@sizeOf(Regs) == @sizeOf(H));
    std.debug.assert(@sizeOf(Regs) == 992);
    std.debug.assert(@alignOf(Regs) == 32 and @alignOf(H) == 32);
    for (.{ "gpr", "rip", "rflags", "orig_rax", "fs_base", "gs_base", "cs", "ss", "ds", "es", "fs", "gs", "is_compat", "tls_base", "tls_limit", "tls_flags", "seg_base", "seg_limit", "seg_attr", "mxcsr", "xcr0", "fpu_cw", "fpu_sw", "fpu_tw", "fpu_fop", "fpu_rip", "fpu_rdp", "st", "ymm", "interrupt_shadow" }) |f| {
        std.debug.assert(@offsetOf(Regs, f) == @offsetOf(H, f));
    }
    for (.{
        "sse3",   "pclmulqdq", "ssse3", "fma",   "cx16",    "sse4_1",   "sse4_2", "movbe",
        "popcnt", "aes",       "xsave", "avx",   "f16c",    "rdrand",   "bmi1",   "avx2",
        "bmi2",   "rdseed",    "sha",   "lzcnt", "lahf_lm", "xsaveopt", "xsavec", "fsgsbase",
        "ia32",
    }, .{
        kw_h.KW_X64_ISA_SSE3,    kw_h.KW_X64_ISA_PCLMULQDQ, kw_h.KW_X64_ISA_SSSE3,  kw_h.KW_X64_ISA_FMA,
        kw_h.KW_X64_ISA_CX16,    kw_h.KW_X64_ISA_SSE4_1,    kw_h.KW_X64_ISA_SSE4_2, kw_h.KW_X64_ISA_MOVBE,
        kw_h.KW_X64_ISA_POPCNT,  kw_h.KW_X64_ISA_AES,       kw_h.KW_X64_ISA_XSAVE,  kw_h.KW_X64_ISA_AVX,
        kw_h.KW_X64_ISA_F16C,    kw_h.KW_X64_ISA_RDRAND,    kw_h.KW_X64_ISA_BMI1,   kw_h.KW_X64_ISA_AVX2,
        kw_h.KW_X64_ISA_BMI2,    kw_h.KW_X64_ISA_RDSEED,    kw_h.KW_X64_ISA_SHA,    kw_h.KW_X64_ISA_LZCNT,
        kw_h.KW_X64_ISA_LAHF_LM, kw_h.KW_X64_ISA_XSAVEOPT,  kw_h.KW_X64_ISA_XSAVEC, kw_h.KW_X64_ISA_FSGSBASE,
        kw_h.KW_X64_ISA_IA32,
    }) |name, v| {
        std.debug.assert(c.featureBit(@field(c.Feature, name)) == v);
    }
    std.debug.assert(@intFromEnum(core.Kind.fpe) == kw_h.KW_EV_FPE);
    std.debug.assert(@intFromEnum(core.Kind.gpf) == kw_h.KW_EV_GPF);
}

pub fn run(cpu: *Cpu, regs: *Regs) u32 {
    // XCR0 is supplied with the task state. XSETBV is privileged, so AVX
    // availability is stable during one user execution window, but can
    // change between calls. Cached specializations must follow that state
    // without changing the hardware features reported by CPUID.
    const avx_disabled = regs.xcr0 & 6 != 6;
    if (cpu.priv.x64.avx_disabled != avx_disabled) {
        cpu.dropX86Blocks(); // A64 blocks do not depend on it
        cpu.priv.x64.avx_disabled = avx_disabled;
    }
    cpu.beginLowRun();
    const ev = tier.run(cpu, regs);
    cpu.endLowRun();
    cpu.x64Leave(); // several CPUs: before the kernel acts on the event
    return ev;
}

pub fn runRef(cpu: *Cpu, regs: *Regs) u32 {
    const start = cpu.budget;
    var left = start;
    defer {
        left -|= takeRepCharge(cpu);
        cpu.budget = left;
        cpu.icount +%= start - left;
    }
    cpu.priv.x64.debug_changed = false;
    const irq = cpu.irq_pending;
    if (irq) |p| if (p.* != 0 and regs.interrupt_shadow == 0) return tier.stopEvent(cpu, .interrupt, .entry, 0);
    const h = &cpu.priv.hart;
    const s: c.St = .{ .r = regs, .h = h, .m = cpu };
    var since_poll: u32 = 0;
    while (true) {
        left -|= takeRepCharge(cpu);
        if (left == 0) return tier.stopEvent(cpu, .budget, .budget, 0);
        const e = d.step(s) catch |err| {
            cpu.finishSmc();
            if (err != error.PageFault) {
                _ = c.accessTrap(s, err);
                return tier.trapEvent(cpu, regs);
            }
            cpu.ev = .{ .kind = @intFromEnum(core.Kind.fault), .access = cpu.priv.fault_access, .addr = cpu.priv.fault_addr, .insn = 0 };
            return @intFromEnum(core.Kind.fault);
        };
        cpu.finishSmc();
        if (cpu.priv.x64.debug_changed and e != .trap) {
            left -= 1;
            return tier.stopEvent(cpu, .interrupt, .reference, 0);
        }
        switch (e) {
            .next => {
                left -= 1;
                since_poll += 1;
                if (since_poll < poll_every) continue;
            },
            .jump => left -= 1,
            .trap => {
                if (c.retiredTrap(h)) left -= 1;
                return tier.trapEvent(cpu, regs);
            },
        }
        since_poll = 0;
        if (irq) |p| if (p.* != 0 and regs.interrupt_shadow == 0) return tier.stopEvent(cpu, .interrupt, .reference, 0);
    }
}

/// The work of REP string instructions beyond one instruction each
/// (ctrl.execString), taken from the budget.
inline fn takeRepCharge(cpu: *Cpu) u64 {
    const charge = cpu.priv.x64.rep_charge;
    if (charge != 0) cpu.priv.x64.rep_charge = 0;
    return charge;
}

pub fn cpuInit(cpu: *Cpu, size: usize) void {
    kwemu.cpuInit(cpu, size);
    stateInit(cpu);
}

/// The x86 part of kw_cpu_init (src/a64/run.zig calls it): every
/// implemented feature enabled.
pub fn stateInit(cpu: *Cpu) void {
    cpu.priv.x64 = .{ .isa = c.implemented };
    tier.epochInit(cpu);
}

/// The x86 part of kw_host_reset.
pub fn hostResetState(cpu: *Cpu) void {
    tier.epochInit(cpu);
}

pub fn setIsa(cpu: *Cpu, isa: u64) u64 {
    cpu.priv.x64.isa = c.consistentIsa(isa & c.implemented);
    cpu.dropX86Blocks();
    return cpu.priv.x64.isa;
}

/// The x86 functions of include/kw_emu.h (kw_x64_*); the rest of the ABI,
/// kw_cpu_init included, is src/a64/run.zig's.
pub fn exportAbi() void {
    @export(&kw_x64_run, .{ .name = "kw_x64_run" });
    @export(&kw_x64_isa_supported, .{ .name = "kw_x64_isa_supported" });
    @export(&kw_x64_set_isa, .{ .name = "kw_x64_set_isa" });
    @export(&kw_x64_complete_entropy, .{ .name = "kw_x64_complete_entropy" });
    @export(&kw_x64_load_segment, .{ .name = "kw_x64_load_segment" });
    @export(&kw_x64_set_tsc_aux, .{ .name = "kw_x64_set_tsc_aux" });
    @export(&kw_x64_code_written, .{ .name = "kw_x64_code_written" });
    @export(&kw_x64_sync, .{ .name = "kw_x64_sync" });
    @export(&kw_x64_debug_run_ref, .{ .name = "kw_x64_debug_run_ref" });
    @export(&kw_x64_debug_last_stop, .{ .name = "kw_x64_debug_last_stop" });
}

fn kw_x64_debug_run_ref(cpu: *Cpu, regs: *Regs) callconv(.c) u32 {
    return runRef(cpu, regs);
}

fn kw_x64_debug_last_stop(cpu: *Cpu, block: *u64) callconv(.c) u32 {
    block.* = cpu.priv.x64.stop_block;
    return cpu.priv.x64.stop_tier;
}

fn kw_x64_run(cpu: *Cpu, regs: *Regs) callconv(.c) u32 {
    return run(cpu, regs);
}

fn kw_x64_complete_entropy(cpu: *Cpu, regs: *Regs, value: u64, success: u32) callconv(.c) void {
    c.completeEntropy(.{ .r = regs, .h = &cpu.priv.hart, .m = cpu }, value, success != 0);
}

fn kw_x64_isa_supported() callconv(.c) u64 {
    return c.implemented;
}

fn kw_x64_set_isa(cpu: *Cpu, isa: u64) callconv(.c) u64 {
    return setIsa(cpu, isa);
}

pub fn kw_x64_set_tsc_aux(cpu: *Cpu, tsc_aux: u32) callconv(.c) void {
    cpu.setX64TscAux(tsc_aux);
}

pub fn kw_x64_code_written(cpu: *Cpu, host: u64, len: u64) callconv(.c) void {
    cpu.x64CodeWritten(host, len);
}

pub fn kw_x64_sync(cpu: *Cpu) callconv(.c) void {
    cpu.x64Leave();
}

fn kw_x64_load_segment(regs: *Regs, index: u32, selector: u32) callconv(.c) u64 {
    if (index >= 6) return @as(u64, 13) << 32;
    return @import("segment.zig").load(regs, @intCast(index), @truncate(selector));
}
