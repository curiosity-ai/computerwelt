// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
//! The JIT fuzz: random programs (fuzz_gen.zig) on two machines, one on the
//! decoded tier and the JIT, one on the reference interpreter, compared after
//! every slice and event: registers, exact flags, vectors, MXCSR, x87,
//! memory, the event and the instruction count.
//!
//! In the wasm64 unit tests it fuzzes the JIT with what the host offers
//! (test/kwemu-unit-wasm.mjs; build.zig runs every format, with and without
//! SIMD and fused multiply-adds); each program draws its own threshold,
//! region size and code buffer limit. Natively there is no JIT and it
//! fuzzes the decoded tier.
//!
//! KWEMU_X64_JIT_FUZZ=N programs from seed KWEMU_X64_JIT_FUZZ_SEED=S
//! (build.zig: -Dkwemu-x64-jit-fuzz=N, -Dkwemu-x64-jit-fuzz-seed=S). A
//! program depends on its seed alone. A mismatch is reduced (instructions
//! become NOPs while it stays) and printed.
const std = @import("std");
const t = std.testing;
const kw = @import("kw_h");
const kwemu = @import("../../emu/kwemu.zig");
const jc = @import("../../emu/jitcore.zig");
const state = @import("../state.zig");
const segment = @import("../segment.zig");
const xrun = @import("../run.zig");
const base = @import("tests.zig");
const gen = @import("fuzz_gen.zig");

const Machine = base.Machine;
const Gen = gen.Gen;
const Rng = std.Random.DefaultPrng;

const PTE_R: u64 = 1 << 1;
const PTE_W: u64 = 1 << 2;
const PTE_X: u64 = 1 << 3;

const code_va: u64 = 0x10000;
const code_pages = 4;
const data_pages = 5; // the last one is read-only
const stack_pages = 2;
const code_size = code_pages * 4096;
const default_programs = 400;
/// Mismatches printed before the fuzz gives up.
const max_reports = 8;

/// Set by the host of the wasm64 unit tests (tests_x64_wasm.zig).
pub var programs: u64 = 0;
pub var first_seed: u64 = 1;
/// The program that runs, for a host that sees a trap (a failed assertion
/// of the JIT): kwemu-unit-wasm.mjs reduces it with `nops`, instructions to
/// replace by NOPs, and prints it (`printProgram`).
pub var current_seed: u64 = 0;
pub var nops: [gen.max_insns]bool = @splat(false);
var current_setup: Setup = undefined;

pub fn insnCount() u32 {
    return @intCast(g_buf.count);
}

var totals: struct { compiles: u64 = 0, entries: u64 = 0, handbacks: u64 = 0, grows: u64 = 0, shortened: u64 = 0, insns: u64 = 0, events: u64 = 0, faults: u64 = 0 } = .{};

/// One of the two machines, kept for all programs. (One JIT machine: its
/// slot pool is the wasm instance's.)
const Side = struct {
    m: Machine,
    code: [code_pages][]u8,
    data: [data_pages][]u8,
    stack: [stack_pages][]u8,
    /// The op arena as kw_cpu_init lays it out.
    nursery: u64,
    ten_mask: u64,

    fn init() !Side {
        var s: Side = .{ .m = try Machine.init(t.allocator, false), .code = undefined, .data = undefined, .stack = undefined, .nursery = 0, .ten_mask = 0 };
        s.nursery = s.m.cpu.priv.nursery;
        s.ten_mask = s.m.cpu.priv.ten_mask;
        for (&s.code, 0..) |*p, i| p.* = s.m.mapPage(code_va + i * 4096, PTE_R | PTE_X);
        for (&s.data, 0..) |*p, i| p.* = s.m.mapPage(gen.data_va + i * 4096, PTE_R);
        for (&s.stack, 0..) |*p, i| p.* = s.m.mapPage(gen.stack_va + i * 4096, PTE_R | PTE_W);
        return s;
    }

    fn writable(s: *Side, va: u64, on: bool) void {
        var table = s.m.root;
        var level: u6 = 3;
        while (true) : (level -= 1) {
            const e: *u64 = @ptrCast(@alignCast(s.m.mem[@intCast(table - 0x8000_0000 + 8 * ((va >> (12 + 9 * level)) & 511))..].ptr));
            if (level == 0) {
                e.* = if (on) e.* | PTE_W else e.* & ~PTE_W;
                return;
            }
            table = (e.* >> 10) << 12;
        }
    }

    fn run(s: *Side, budget: u64, ref: bool) u32 {
        s.m.cpu.budget = budget;
        return if (ref) xrun.runRef(s.m.cpu, &s.m.regs) else xrun.run(s.m.cpu, &s.m.regs);
    }
};

const Sides = [2]Side;

/// What a mismatch looked like; `none` if there was none.
const Outcome = struct {
    what: enum { none, event, regs, memory } = .none,
    pass: u32 = 0,
    slice: u32 = 0,
    ev: [2]u32 = .{ 0, 0 },
    budget: u64 = 0,
};

/// The registers before the slice that ran last.
var before_regs: state.Regs = .{};

/// How the JIT machine is set up. Drawn from the seed; `decoded` runs the
/// same without the JIT, to tell the two tiers apart.
const Setup = struct {
    threshold: u32,
    region_max: u32,
    grow: u32,
    buf_limit: usize,
    nursery: u64,
    flush_every: u32,
    smc: bool,
    passes: u32,

    fn draw(seed: u64) Setup {
        var rng = Rng.init(seed ^ 0x6a09_e667_f3bc_c908);
        const r = rng.random();
        return .{
            .threshold = if (r.uintLessThan(u32, 4) != 0) 1 else 1 + r.uintLessThan(u32, 200),
            .region_max = if (r.boolean()) jc.max_members else 1 + r.uintLessThan(u32, jc.max_members),
            .grow = ([_]u32{ 1, 16, 1 << 20 })[r.uintLessThan(usize, 3)],
            .buf_limit = if (r.uintLessThan(u32, 5) < 3) jc.buf_size else 900 + r.uintLessThan(usize, if (r.boolean()) 4000 else 16000),
            .nursery = if (r.uintLessThan(u32, 8) == 0) 240 + r.uintLessThan(u64, 1000) else 0,
            .flush_every = if (r.uintLessThan(u32, 12) == 0) 2 else 0,
            .smc = r.uintLessThan(u32, 24) == 0,
            .passes = 1 + r.uintLessThan(u32, 4),
        };
    }
};

fn fillF32(r: std.Random) u32 {
    const sign = r.uintLessThan(u32, 2) << 31;
    return switch (r.uintLessThan(u32, 16)) {
        0 => sign, // zero
        1 => sign | 0x7f80_0000, // infinity
        2 => sign | 0x7fc0_0000 | r.uintLessThan(u32, 16), // quiet NaN
        3 => sign | 0x7f80_0001 | r.uintLessThan(u32, 1 << 20), // signalling NaN
        4 => sign | r.uintLessThan(u32, 1 << 23), // denormal
        5 => sign | 0x0080_0000 | r.uintLessThan(u32, 1 << 22), // near the smallest normal
        6 => sign | 0x7f00_0000 | r.uintLessThan(u32, 1 << 23), // near the largest
        7 => r.int(u32),
        8, 9 => @bitCast(@as(f32, @floatFromInt(r.intRangeAtMost(i32, -40, 40)))),
        10 => @bitCast(@as(f32, @floatFromInt(r.int(i32)))),
        else => sign | (120 + r.uintLessThan(u32, 16)) << 23 | r.uintLessThan(u32, 1 << 23),
    };
}

fn fillF64(r: std.Random) u64 {
    const sign = r.uintLessThan(u64, 2) << 63;
    return switch (r.uintLessThan(u32, 16)) {
        0 => sign,
        1 => sign | 0x7ff0_0000_0000_0000,
        2 => sign | 0x7ff8_0000_0000_0000 | r.uintLessThan(u64, 16),
        3 => sign | 0x7ff0_0000_0000_0001 | r.uintLessThan(u64, 1 << 50),
        4 => sign | r.uintLessThan(u64, 1 << 52),
        5 => sign | 0x0010_0000_0000_0000 | r.uintLessThan(u64, 1 << 51),
        6 => sign | 0x7fe0_0000_0000_0000 | r.uintLessThan(u64, 1 << 52),
        7 => r.int(u64),
        8, 9 => @bitCast(@as(f64, @floatFromInt(r.intRangeAtMost(i32, -40, 40)))),
        // around the limits of i32, i64, f32
        10 => sign | ([_]u64{ 0x41d, 0x41e, 0x41f, 0x43d, 0x43e, 0x43f, 0x47e, 0x47f, 0x380, 0x36a })[r.uintLessThan(usize, 10)] << 52 | r.uintLessThan(u64, 1 << 52),
        else => sign | (1016 + r.uintLessThan(u64, 16)) << 52 | r.uintLessThan(u64, 1 << 52),
    };
}

fn plainF32(r: std.Random) u32 {
    return r.uintLessThan(u32, 2) << 31 | (124 + r.uintLessThan(u32, 8)) << 23 | (if (r.boolean()) r.uintLessThan(u32, 1 << 23) else r.uintLessThan(u32, 16) << 19);
}

fn plainF64(r: std.Random) u64 {
    return r.uintLessThan(u64, 2) << 63 | (1020 + r.uintLessThan(u64, 8)) << 52 | (if (r.boolean()) r.uintLessThan(u64, 1 << 52) else r.uintLessThan(u64, 16) << 48);
}

/// 32 bytes of one kind of data.
fn fill32(r: std.Random) [4]u64 {
    var v: [4]u64 = undefined;
    const kind = r.uintLessThan(u32, 12);
    for (&v) |*x| x.* = switch (kind) {
        0, 1 => fillF64(r),
        2, 3 => @as(u64, fillF32(r)) << 32 | fillF32(r),
        4, 5 => plainF64(r),
        6, 7 => @as(u64, plainF32(r)) << 32 | plainF32(r),
        8 => r.uintLessThan(u64, 70),
        9 => if (r.boolean()) 0 else 0xffff_ffff_ffff_ffff,
        else => r.int(u64),
    };
    return v;
}

fn fillGpr(r: std.Random) u64 {
    return switch (r.uintLessThan(u32, 12)) {
        0 => 0,
        1 => 1,
        2 => 0xffff_ffff_ffff_ffff,
        3 => 0x8000_0000,
        4 => 0x7fff_ffff,
        5 => 0x8000_0000_0000_0000,
        6 => 0x7fff_ffff_ffff_ffff,
        7 => r.uintLessThan(u64, 256),
        8 => r.int(u32),
        9 => @as(u64, 0xffff_ffff_8000_0000) | r.int(u32),
        else => r.int(u64),
    };
}

/// Point the registers with a role back at memory (gen.Gen).
fn aim(r: std.Random, regs: *state.Regs, compat: bool, smc: bool) void {
    const ptrs: []const u8 = if (compat) &Gen.ptrs32 else &Gen.ptrs64;
    for (ptrs) |p| {
        const page: u64 = gen.data_va + 4096 * r.uintLessThan(u64, 4);
        regs.gpr[p] = page + switch (r.uintLessThan(u32, 8)) {
            0, 1 => 4096 - 8 * r.uintLessThan(u64, 24),
            2 => 4096 - r.uintLessThan(u64, 80),
            3 => r.uintLessThan(u64, 4096),
            else => 32 * r.uintLessThan(u64, 128),
        };
    }
    if (smc) regs.gpr[6] = regs.rip +% r.uintLessThan(u64, 200);
    regs.gpr[5] = switch (r.uintLessThan(u32, 4)) {
        0 => 0,
        1 => (0 -% r.uintLessThan(u64, 16)) & (if (compat) @as(u64, 0xffff_ffff) else 0xffff_ffff_ffff_ffff),
        else => r.uintLessThan(u64, 32),
    };
    regs.gpr[1] = r.uintLessThan(u64, 70);
    const top = gen.stack_va + stack_pages * 4096;
    regs.gpr[4] = switch (r.uintLessThan(u32, 8)) {
        0 => top - 4096 + 8 * r.uintLessThan(u64, 16), // around the page end
        1 => gen.stack_va + 8 * r.uintLessThan(u64, 64), // near the guard page
        2 => top - 512 - r.uintLessThan(u64, 64),
        else => top - 512 - 16 * r.uintLessThan(u64, 32),
    };
}

/// The registers a pass starts with.
fn draw(r: std.Random, regs: *state.Regs, g: *const Gen, smc: bool) void {
    const compat = g.compat;
    regs.* = .{ .rip = g.va };
    for (&regs.gpr, 0..) |*x, i| x.* = if (compat) (if (i < 8) @as(u32, @truncate(fillGpr(r))) else 0) else fillGpr(r);
    aim(r, regs, compat, smc);
    regs.rflags = 0x202 | (r.int(u64) & 0x8d5);
    if (r.uintLessThan(u32, 20) == 0) regs.rflags |= 0x400;
    if (r.uintLessThan(u32, 20) == 0) regs.rflags |= 1 << 18; // AC
    regs.mxcsr = if (r.uintLessThan(u32, 3) == 0) gen.Gen.mxcsrValue(r) else if (r.boolean()) 0x1fa0 else 0x1f80;
    for (&regs.ymm) |*y| y.* = fill32(r);
    if (compat) for (regs.ymm[8..]) |*y| {
        y.* = @splat(0);
    };
    if (compat) for (0..6) |i| {
        _ = segment.load(regs, @intCast(i), if (i == 1) 0x23 else 0x2b);
    };
    regs.fs_base = if (g.fs_tls) gen.tls_va else 8 * r.uintLessThan(u64, 16);
    regs.gs_base = 0x100;
    if (compat and r.uintLessThan(u32, 15) == 0) regs.seg_limit[([_]usize{ 0, 2, 3, 4 })[r.uintLessThan(usize, 4)]] = @intCast(gen.data_va + r.uintLessThan(u64, 4 * 4096));
}

fn same(s: *const Sides, ev: [2]u32, strings: bool) @FieldType(Outcome, "what") {
    const a = &s[0].m;
    const b = &s[1].m;
    if (ev[0] != ev[1] or (a.cpu.icount != b.cpu.icount and !strings)) return .event;
    if (ev[0] != kw.KW_EV_BUDGET and (a.cpu.ev.access != b.cpu.ev.access or a.cpu.ev.addr != b.cpu.ev.addr or a.cpu.ev.insn != b.cpu.ev.insn)) return .event;
    if (!std.mem.eql(u8, std.mem.asBytes(&a.regs), std.mem.asBytes(&b.regs))) return .regs;
    for (s[0].data, s[1].data) |x, y| if (!std.mem.eql(u8, x, y)) return .memory;
    for (s[0].stack, s[1].stack) |x, y| if (!std.mem.eql(u8, x, y)) return .memory;
    for (s[0].code, s[1].code) |x, y| if (!std.mem.eql(u8, x, y)) return .memory;
    return .none;
}

/// Differences between the reference and the tiers that are not the JIT's
/// fault; the program ends there.
fn known(s: *const Sides, ev: [2]u32, smc: bool) bool {
    if (smc and ev[0] == ev[1]) {
        // The reference keeps bits 255:128 of the first source of a scalar
        // VEX instruction with L=1, the tiers clear them. (The generator
        // makes none, but code that changes itself does.)
        var r = s[0].m.regs;
        for (&r.ymm, s[1].m.regs.ymm) |*x, y| if (x[2] == 0 and x[3] == 0) {
            x[2..4].* = y[2..4].*;
        };
        if (std.mem.eql(u8, std.mem.asBytes(&r), std.mem.asBytes(&s[1].m.regs))) return true;
    }
    const at = s[1].m.regs.rip -% code_va;
    if (at >= code_size) return false;
    const page = s[1].code[@intCast(at >> 12)];
    var i: usize = @intCast(at & 4095);
    var lock = false;
    while (i < 4096) : (i += 1) switch (page[i]) {
        0xf0 => lock = true,
        0x26, 0x2e, 0x36, 0x3e, 0x64, 0x65, 0x66, 0x67, 0xf2, 0xf3 => {},
        else => break,
    };
    // A locked access that is misaligned under EFLAGS.AC, or beyond a segment
    // limit, on a read-only page: #AC or #GP, or the page fault.
    if (lock) return (ev[0] == kw.KW_EV_GPF and ev[1] == kw.KW_EV_FAULT) or (ev[0] == kw.KW_EV_FAULT and ev[1] == kw.KW_EV_GPF);
    if (i + 4 > 4096) return false;
    // VPSLLW/D/Q, VPSRLW/D/Q and VPSRAW/D ymm, ymm, m128: the interpreters read
    // 32 bytes, and fault for the upper 16; compiled code reads the 16 it uses.
    const vex, const op = switch (page[i]) {
        0xc5 => .{ page[i + 1], page[i + 2] },
        0xc4 => .{ if (page[i + 1] & 0x1f == 1) page[i + 2] else 0, page[i + 3] },
        else => return false,
    };
    if (vex & 7 == 5) switch (op) {
        0xd1...0xd3, 0xe1, 0xe2, 0xf1...0xf3 => return ev[1] == kw.KW_EV_FAULT or ev[1] == kw.KW_EV_GPF,
        else => {},
    };
    // VCVTPS2PH m: MXCSR's flags after a store that faults.
    if (page[i] != 0xc4 or page[i + 1] & 0x1f != 3 or page[i + 3] != 0x1d) return false;
    if (ev[0] != ev[1] or (ev[0] != kw.KW_EV_FAULT and ev[0] != kw.KW_EV_GPF)) return false;
    var r = s[0].m.regs;
    r.mxcsr = s[1].m.regs.mxcsr;
    return std.mem.eql(u8, std.mem.asBytes(&r), std.mem.asBytes(&s[1].m.regs));
}

/// Run program `g` on both machines as its seed says.
fn play(s: *Sides, g: *const Gen, seed: u64, setup: Setup, decoded: bool) Outcome {
    var rng = Rng.init(seed ^ 0x3c6e_f372_fe94_f82b);
    const r = rng.random();
    for (s) |*side| {
        const cpu = side.m.cpu;
        for (side.code) |p| @memset(p, 0xcc);
        for (0..g.n) |k| {
            const at = g.va - code_va + k;
            side.code[@intCast(at >> 12)][@intCast(at & 4095)] = g.buf[k];
        }
        for (0..code_pages) |k| side.writable(code_va + k * 4096, setup.smc);
        for (0..data_pages - 1) |k| side.writable(gen.data_va + k * 4096, true);
        cpu.priv.nursery = if (setup.nursery != 0) setup.nursery else side.nursery;
        cpu.priv.ten_mask = if (setup.nursery != 0) 511 else side.ten_mask;
        cpu.icount = 0;
        if (jc.enabled) {
            const st = &cpu.priv.jit;
            st.threshold = if (decoded) jc.never else setup.threshold;
            st.region_max = setup.region_max;
            st.grow_threshold = setup.grow;
        }
        cpu.flushAll();
        cpu.resetCache();
    }
    {
        var data = Rng.init(seed ^ 0xbb67_ae85_84ca_a73b);
        const d = data.random();
        for (s[0].data, s[1].data) |x, y| {
            for (0..128) |k| x[k * 32 ..][0..32].* = @bitCast(fill32(d));
            @memcpy(y, x);
        }
        for (s[0].stack, s[1].stack) |x, y| {
            d.bytes(x);
            @memcpy(y, x);
        }
    }
    if (jc.enabled) {
        jc.test_buf_limit = setup.buf_limit;
        base.hook = if (setup.flush_every != 0) .{ .cpu = s[0].m.cpu, .flush_every = setup.flush_every } else .{};
    }
    defer if (jc.enabled) {
        jc.test_buf_limit = jc.buf_size;
        base.hook = .{};
    };
    // The tiers take the charge of a REP string instruction (ctrl.zig
    // repCharge) at other instructions, and not always all of it: no short
    // slices, and the instruction counts are not compared. (Code that
    // changes itself may turn into one, or into a load of SS, which has a
    // charge too.)
    const strings = setup.smc or hasStrings(g);
    var out: Outcome = .{};
    while (out.pass < setup.passes) : (out.pass += 1) {
        draw(r, &s[0].m.regs, g, setup.smc);
        s[1].m.regs = s[0].m.regs;
        var left: u64 = if (strings) 1 << 18 else if (r.uintLessThan(u32, 40) == 0) 40_000 else 2500;
        const short = !strings and r.uintLessThan(u32, 3) == 0;
        out.slice = 0;
        while (left > 0 and out.slice < 60) : (out.slice += 1) {
            const budget = @min(left, if (short) 1 + r.uintLessThan(u64, if (r.boolean()) 12 else 200) else left);
            const before = s[1].m.cpu.icount;
            before_regs = s[1].m.regs;
            out.budget = budget;
            out.ev = .{ s[0].run(budget, false), s[1].run(budget, true) };
            // An endless loop: where the budget ends it, the tiers differ.
            if (strings and out.ev[0] == kw.KW_EV_BUDGET and out.ev[1] == kw.KW_EV_BUDGET) return out;
            out.what = same(s, out.ev, strings);
            if (out.what != .none) {
                if (known(s, out.ev, setup.smc)) out.what = .none;
                return out;
            }
            left -|= @max(1, s[1].m.cpu.icount - before);
            if (out.ev[1] == kw.KW_EV_BREAKPOINT) break;
            if (out.ev[1] == kw.KW_EV_FAULT) totals.faults += 1;
            if (!react(r, s, g, out.ev[1], setup.smc)) break;
        }
        totals.events += out.slice;
    }
    totals.insns += s[1].m.cpu.icount;
    return out;
}

/// What the kernel does between two slices, the same on both machines.
/// False: the pass is over.
fn react(r: std.Random, s: *Sides, g: *const Gen, ev: u32, smc: bool) bool {
    var regs = s[1].m.regs;
    switch (ev) {
        kw.KW_EV_BUDGET => {},
        kw.KW_EV_SYSCALL => regs.gpr[0] = r.int(u32),
        else => {
            // Go on after the instruction, with every pointer valid again.
            const at = regs.rip -% g.va;
            const next = for (g.starts[0..g.count], 0..) |o, i| {
                if (o == at) break i + 1;
            } else return false;
            if (next >= g.count) return false;
            regs.rip = g.va + g.starts[next];
            aim(r, &regs, g.compat, smc);
            regs.mxcsr |= 0x1f80;
            regs.fpu_sw &= 0x7f00;
        },
    }
    for (s) |*side| side.m.regs = regs;
    switch (r.uintLessThan(u32, 24)) {
        0 => for (s) |*side| side.m.cpu.flushAll(),
        1 => for (s) |*side| kwemu.setPgd(side.m.cpu, side.m.root),
        2, 3 => {
            const va = gen.data_va + 4096 * r.uintLessThan(u64, data_pages - 1);
            const on = r.boolean();
            for (s) |*side| {
                side.writable(va, on);
                side.m.cpu.flushRange(va, va + 4096);
            }
        },
        else => {},
    }
    return true;
}

fn hasStrings(g: *const Gen) bool {
    for (g.starts[0..g.count]) |o| {
        var at: usize = o;
        while (at < g.n and (g.buf[at] == 0x66 or g.buf[at] == 0xf2 or g.buf[at] == 0xf3 or g.buf[at] == 0x48)) at += 1;
        switch (g.buf[at]) {
            0xa4...0xa7, 0xaa...0xaf => return true,
            else => {},
        }
    }
    return false;
}

/// Replace instructions by NOPs while the two machines still disagree.
fn reduce(s: *Sides, g: *Gen, seed: u64, setup: *Setup) void {
    var len: usize = @max(1, g.count / 2);
    while (true) {
        var changed = false;
        var i: usize = 0;
        while (i + 1 < g.count) : (i += len) {
            const to = @min(i + len, g.count - 1);
            const from = g.starts[i];
            const n = g.starts[to] - from;
            var old: [gen.max_bytes]u8 = undefined;
            @memcpy(old[0..n], g.buf[from..][0..n]);
            if (std.mem.allEqual(u8, old[0..n], 0x90)) continue;
            @memset(g.buf[from..][0..n], 0x90);
            if (play(s, g, seed, setup.*, false).what == .none) @memcpy(g.buf[from..][0..n], old[0..n]) else changed = true;
        }
        if (len == 1) {
            if (!changed) break;
        } else len /= 2;
    }
    // The plainest setup that shows it.
    const plain = [_]Setup{
        with(setup.*, "smc", false),             with(setup.*, "flush_every", 0), with(setup.*, "nursery", 0),
        with(setup.*, "buf_limit", jc.buf_size), with(setup.*, "region_max", 1),  with(setup.*, "threshold", 1),
    };
    inline for (.{ "smc", "flush_every", "nursery", "buf_limit", "region_max", "threshold" }, 0..) |name, i| {
        const was = setup.*;
        @field(setup, name) = @field(plain[i], name);
        if (play(s, g, seed, setup.*, false).what == .none) setup.* = was;
    }
}

fn with(setup: Setup, comptime name: []const u8, value: anytype) Setup {
    var x = setup;
    @field(x, name) = value;
    return x;
}

pub fn printProgram() void {
    printed(&g_buf, current_setup);
}

fn printed(g: *Gen, setup: Setup) void {
    const p = std.debug.print;
    p("  threshold {d}, region {d}, grow {d}, buffer {d}, nursery {d}, flush {d}, smc {}\n", .{ setup.threshold, setup.region_max, setup.grow, setup.buf_limit, setup.nursery, setup.flush_every, setup.smc });
    p("  {s} program at {x}:\n", .{ if (g.compat) "i386" else "x86-64", g.va });
    for (0..g.count) |i| {
        const insn = g.insn(i);
        if (!std.mem.allEqual(u8, insn, 0x90)) p("    {x}: {x}\n", .{ g.va + g.starts[i], insn });
    }
}

fn report(s: *Sides, g: *Gen, seed: u64, setup: Setup) void {
    const p = std.debug.print;
    // Where it first shows, and the state before that slice.
    const decoded = play(s, g, seed, setup, true);
    const out = play(s, g, seed, setup, false);
    const a = &s[0].m;
    const b = &s[1].m;
    p("x64 jit fuzz: seed {d} ({s}): {s} differs in pass {d}, slice {d}; the decoded tier alone {s}\n", .{
        seed, if (g.compat) "i386" else "x86-64", @tagName(out.what), out.pass, out.slice, if (decoded.what == .none) "agrees" else "differs too",
    });
    printed(g, setup);
    const w = &before_regs;
    p("  before the slice (budget {d}): rip {x}, rflags {x}, mxcsr {x}, fs {x}, gs {x}\n    gpr", .{ out.budget, w.rip, w.rflags, w.mxcsr, w.fs_base, w.gs_base });
    for (w.gpr) |v| p(" {x}", .{v});
    p("\n", .{});
    if (g.compat) p("    segment limits {any}\n", .{w.seg_limit});
    for (0..if (g.compat) 8 else 16) |i| p("    ymm {d}: {s}\n", .{ i, hex(&w.ymm[i]) });
    if (setup.smc) for ([_]u64{ w.rip, b.regs.rip }) |rip| {
        const at = rip -% code_va;
        if (at >= code_size) continue;
        const page = s[1].code[@intCast(at >> 12)];
        const off: usize = @intCast(at & 4095);
        p("    code now at {x}: {x}\n", .{ rip, page[off..@min(off + 32, 4096)] });
    };
    p("  tier: event {d} (access {d}, address {x}, insn {x}), rip {x}, {d} instructions\n", .{ out.ev[0], a.cpu.ev.access, a.cpu.ev.addr, a.cpu.ev.insn, a.regs.rip, a.cpu.icount });
    p("  ref:  event {d} (access {d}, address {x}, insn {x}), rip {x}, {d} instructions\n", .{ out.ev[1], b.cpu.ev.access, b.cpu.ev.addr, b.cpu.ev.insn, b.regs.rip, b.cpu.icount });
    if (a.regs.rflags != b.regs.rflags) p("  rflags: tier {x}, ref {x}\n", .{ a.regs.rflags, b.regs.rflags });
    if (a.regs.mxcsr != b.regs.mxcsr) p("  mxcsr: tier {x}, ref {x}\n", .{ a.regs.mxcsr, b.regs.mxcsr });
    for (0..16) |i| if (a.regs.gpr[i] != b.regs.gpr[i]) p("  gpr {d}: tier {x}, ref {x}\n", .{ i, a.regs.gpr[i], b.regs.gpr[i] });
    for (0..16) |i| if (!std.mem.eql(u64, &a.regs.ymm[i], &b.regs.ymm[i])) p("  ymm {d}: tier {s}\n         ref  {s}\n", .{ i, hex(&a.regs.ymm[i]), hex(&b.regs.ymm[i]) });
    inline for (@typeInfo(state.Regs).@"struct".fields) |f| {
        if (comptime std.mem.eql(u8, f.name, "gpr") or std.mem.eql(u8, f.name, "ymm") or std.mem.eql(u8, f.name, "rflags") or std.mem.eql(u8, f.name, "mxcsr") or std.mem.eql(u8, f.name, "rip")) continue;
        const x = &@field(a.regs, f.name);
        const y = &@field(b.regs, f.name);
        if (!std.mem.eql(u8, std.mem.asBytes(x), std.mem.asBytes(y))) p("  {s}: tier {any}, ref {any}\n", .{ f.name, x.*, y.* });
    }
    differences("data", gen.data_va, &s[0].data, &s[1].data);
    differences("stack", gen.stack_va, &s[0].stack, &s[1].stack);
    differences("code", code_va, &s[0].code, &s[1].code);
    p("  again: KWEMU_X64_JIT_FUZZ=1 KWEMU_X64_JIT_FUZZ_SEED={d} (or -Dkwemu-x64-jit-fuzz=1 -Dkwemu-x64-jit-fuzz-seed={d})\n", .{ seed, seed });
}

/// A register with its highest quadword first.
fn hex(v: *const [4]u64) [67]u8 {
    var out: [67]u8 = undefined;
    _ = std.fmt.bufPrint(&out, "{x:0>16} {x:0>16} {x:0>16} {x:0>16}", .{ v[3], v[2], v[1], v[0] }) catch unreachable;
    return out;
}

fn differences(name: []const u8, va: u64, a: []const []u8, b: []const []u8) void {
    var n: usize = 0;
    for (a, b, 0..) |x, y, page| {
        var i: usize = 0;
        while (i < 4096) : (i += 8) {
            if (std.mem.eql(u8, x[i..][0..8], y[i..][0..8])) continue;
            n += 1;
            if (n <= 4) std.debug.print("  {s} {x}: tier {x}, ref {x}\n", .{ name, va + page * 4096 + i, x[i..][0..8], y[i..][0..8] });
        }
    }
    if (n > 4) std.debug.print("  ... {d} quadwords of {s} differ\n", .{ n, name });
}

var g_buf: Gen = undefined;

/// The program and the mode of `seed`; true if the machines agree on it.
fn one(s: *Sides, seed: u64) bool {
    current_seed = seed;
    var rng = Rng.init(seed);
    const r = rng.random();
    const g = &g_buf;
    const compat = r.uintLessThan(u32, 3) == 0;
    // Half the programs begin near a page end.
    const at = if (r.boolean()) r.uintLessThan(u64, 4096) else 4096 - r.uintLessThan(u64, 256);
    g.* = .{ .r = r, .compat = compat, .va = code_va + at, .fs_tls = r.boolean() };
    g.program();
    for (0..g.count) |i| if (nops[i]) @memset(g.insn(i), 0x90);
    var setup = Setup.draw(seed);
    current_setup = setup;
    if (play(s, g, seed, setup, false).what == .none) return true;
    reduce(s, g, seed, &setup);
    report(s, g, seed, setup);
    return false;
}

fn envNumber(name: []const u8) ?u64 {
    if (@import("builtin").os.tag == .freestanding) return null;
    const v = std.fmt.parseInt(u64, t.environ.getPosix(name) orelse return null, 10) catch return null;
    return if (v == 0) null else v;
}

test "x64 jit fuzz: random programs match the reference" {
    const n = if (programs != 0) programs else envNumber("KWEMU_X64_JIT_FUZZ") orelse default_programs;
    const first = envNumber("KWEMU_X64_JIT_FUZZ_SEED") orelse first_seed;
    var sides: Sides = .{ try Side.init(), try Side.init() };
    defer for (&sides) |*side| side.m.deinit();
    totals = .{};
    var bad: u32 = 0;
    for (0..n) |k| {
        if (!one(&sides, first +% k)) bad += 1;
        if (bad == max_reports) break;
    }
    if (jc.enabled) {
        const st = &sides[0].m.cpu.priv.jit;
        totals.compiles += st.compiles;
        totals.entries += st.entries;
        totals.handbacks += st.handbacks;
        totals.grows += st.grows + st.exit_grows;
        totals.shortened += st.shortened;
    }
    if (n > default_programs or bad != 0) std.debug.print("x64 jit fuzz: {d} programs from seed {d}: {d} instructions, {d} slices ({d} page faults), {d} compiles ({d} regions grown, {d} cut), {d} entries, {d} hand-backs, {d} mismatches\n", .{
        n, first, totals.insns, totals.events, totals.faults, totals.compiles, totals.grows, totals.shortened, totals.entries, totals.handbacks, bad,
    });
    if (bad != 0) return error.TestUnexpectedResult;
}
