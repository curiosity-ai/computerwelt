// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
//! Unit tests of the A64 JIT core (emit.zig, the JIT parts of tier.zig and
//! jitcore.zig as A64 uses it): hand-backs resume at op k with XZR = 0,
//! compiled self-loops keep the budget exact and poll *irq_pending and the
//! code epoch at their back edges, regions across pages, a flush asked for
//! during a compile. Each test also runs natively (the tier alone) where it
//! does not depend on compiled code. The per-kind tests are in the family
//! files (kindtest.zig), the block fuzz in tier_tests.zig.

const std = @import("std");
const t = std.testing;
const c = @import("../common.zig");
const kwemu = @import("../../emu/kwemu.zig");
const jc = @import("../../emu/jitcore.zig");
const mach = @import("../machine.zig");
const tier = @import("../tier.zig");
const Machine = mach.Machine;
const Cpu = kwemu.Cpu;

/// The JIT host calls `kwemu_test_compile_hook` (tests_a64_wasm.zig) after
/// every compile, inside kwemu's compile window: what "another CPU" does
/// then.
pub const Hook = struct {
    /// Set this word to 1 (an interrupt raised during the compile).
    irq: ?*u32 = null,
    /// Ask this CPU for a full flush during every `flush_every`-th compile
    /// (0: never), as a CPU flushing TLBs would (jitcore.zig, windowClose).
    cpu: ?*Cpu = null,
    flush_every: u32 = 0,
    compiles: u32 = 0,
    flushes: u32 = 0,
    /// Called after every compile (after the above), with the compile's
    /// number (1, 2, ...): a family test's own stand-in for another CPU.
    call: ?*const fn (n: u32) void = null,
};
pub var hook: Hook = .{};

pub fn compileHook() void {
    hook.compiles += 1;
    if (hook.irq) |p| p.* = 1;
    if (hook.cpu) |cpu| {
        if (hook.flush_every != 0 and hook.compiles % hook.flush_every == 0) {
            // Another CPU sees the window open and asks instead of waiting.
            if (@atomicLoad(u32, &cpu.jit_busy, .seq_cst) == 1) {
                @atomicStore(u32, &cpu.flush_all, 1, .seq_cst);
                hook.flushes += 1;
            }
        }
    }
    if (hook.call) |f| f(hook.compiles);
}

const movz_x0_1: u32 = 0xd280_0020;
const movz_x0_7: u32 = 0xd280_00e0;
const movz_x1_5: u32 = 0xd280_00a1;
const movz_x2_3: u32 = 0xd280_0062;
const add_x4_x1_xzr: u32 = 0x8b1f_0024; // add x4, x1, xzr (shifted register): reads slot 32
const svc = mach.svc0;

fn b(from: u64, to: u64) u32 {
    return 0x1400_0000 | (@as(u32, @truncate((to -% from) >> 2)) & 0x3ff_ffff);
}

fn jitStats(m: *Machine) if (jc.enabled) *jc.State else void {
    if (jc.enabled) return &m.cpu.priv.jit;
}

test "a64 jit: a hand-back resumes at op k of the same decode with XZR = 0" {
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    // movi, movi (compiled), a load missing the data TLB (handed back),
    // add_rr reading XZR (run by the ops after it), svc.
    const ldr_x6_x5: u32 = 0xf940_00a6; // ldr x6, [x5]
    m.mapData(0x40000, 1);
    m.regs.x[5] = 0x40000;
    m.regs.x[6] = 9;
    m.code(0x10000, &.{ movz_x0_1, movz_x1_5, ldr_x6_x5, add_x4_x1_xzr, svc });
    try t.expectEqual(@as(u32, mach.EV_SYSCALL), m.run(100));
    try t.expectEqual(@as(u64, 5), m.regs.x[4]);
    try t.expectEqual(@as(u64, 1), m.regs.x[0]);
    try t.expectEqual(@as(u64, 0), m.regs.x[6]);
    try t.expectEqual(@as(u64, 0x10014), m.regs.pc);
    try t.expectEqual(@as(u64, 5), m.cpu.icount);
    if (jc.enabled) {
        const st = jitStats(&m);
        try t.expect(st.compiles >= 1);
        try t.expect(st.handbacks >= 1);
    }
}

test "a64 jit: fused multiply-add flushes subnormal inputs and sets IDC" {
    const scale: u64 = @bitCast(@as(f64, 0x1p1000));
    const unflushed: u64 = @bitCast(@as(f64, 0x1p-74));
    const one: u128 = @as(u64, @bitCast(@as(f64, 1)));
    const cases = [_]struct { word: u32, result: u64 }{
        .{ .word = 0x1f42_0c20, .result = unflushed }, // fmadd d0, d1, d2, d3
        .{ .word = 0x4e62_cc20, .result = unflushed }, // fmla v0.2d, v1.2d, v2.2d
        .{ .word = 0x4fc2_5020, .result = unflushed | (1 << 63) }, // fmls v0.2d, v1.2d, v2.d[0]
    };
    for (cases) |case| {
        for ([_]u32{ 0, c.FPCR_FZ }) |fpcr| {
            var m = try Machine.init(t.allocator);
            defer m.deinit();
            m.code(0x10000, &.{ case.word, svc });
            m.regs.fpcr = fpcr;
            m.regs.fpsr = c.FPSR_IXC;
            m.regs.v[1] = (one << 64) | 1;
            m.regs.v[2] = (one << 64) | scale;
            try t.expectEqual(@as(u32, mach.EV_SYSCALL), m.run(100));
            const result = if (fpcr != 0) 0 else case.result;
            try t.expectEqual(result, @as(u64, @truncate(m.regs.v[0])));
            try t.expectEqual(c.FPSR_IXC | (if (fpcr != 0) c.FPSR_IDC else 0), m.regs.fpsr);
            if (jc.enabled) try t.expect(jitStats(&m).compiles >= 1);
        }
    }
}

test "a64 jit: double FMLA and FMLS fuse with IXC set without host FMA" {
    // Cancellation leaves an in-range, non-power-of-two product error.
    // Separate multiply and add rounds that error away.
    const unit = 0x1p-28;
    const a: f64 = 1 + 3 * unit;
    const b0: f64 = 1 + 5 * unit;
    const b1: f64 = 1 + 7 * unit;
    const cases = [_]struct { word: u32, subtract: bool, lanes: [2]usize }{
        .{ .word = 0x4e62_cc20, .subtract = false, .lanes = .{ 0, 1 } }, // fmla v0.2d, v1.2d, v2.2d
        .{ .word = 0x4ee2_cc20, .subtract = true, .lanes = .{ 0, 1 } }, // fmls v0.2d, v1.2d, v2.2d
        .{ .word = 0x4fc2_1820, .subtract = false, .lanes = .{ 1, 1 } }, // fmla v0.2d, v1.2d, v2.d[1]
        .{ .word = 0x4fc2_5020, .subtract = true, .lanes = .{ 0, 0 } }, // fmls v0.2d, v1.2d, v2.d[0]
    };
    for (cases) |case| {
        var m = try Machine.init(t.allocator);
        defer m.deinit();
        m.code(0x10000, &.{ case.word, svc });
        m.regs.fpsr = c.FPSR_IXC;
        m.regs.v[1] = @bitCast([2]f64{ a, a });
        m.regs.v[2] = @bitCast([2]f64{ b0, b1 });
        const sign: f64 = if (case.subtract) -1 else 1;
        const rounded = [2]f64{ 1 + 8 * unit, 1 + 10 * unit };
        const residue = [2]f64{ 15 * unit * unit, 21 * unit * unit };
        m.regs.v[0] = @bitCast([2]f64{ -sign * rounded[case.lanes[0]], -sign * rounded[case.lanes[1]] });
        try t.expectEqual(@as(u32, mach.EV_SYSCALL), m.run(100));
        try t.expectEqual([2]f64{ sign * residue[case.lanes[0]], sign * residue[case.lanes[1]] }, @as([2]f64, @bitCast(m.regs.v[0])));
        try t.expectEqual(c.FPSR_IXC, m.regs.fpsr);
        if (jc.enabled) try t.expect(jitStats(&m).compiles >= 1);
        if (jc.enabled and kwemu.stats_on and jc.simd_ok and !jc.fma_ok) {
            const generic = &m.cpu.priv.stats.jit.gen_words;
            for (0..kwemu.gen_words_n) |entry| {
                const key = @as(u64, case.word & 0xffff_fc00) | (1 << 32);
                if (generic[3 * entry] == key) try t.expectEqual(@as(u64, 0), generic[3 * entry + 1]);
            }
        }
    }
}

test "a64 jit: vector FADDP preserves pair order and clears inactive lanes" {
    const cases = [_]struct { word: u32, n: u128, m: u128, result: u128 }{
        .{ // faddp v1.2s, v1.2s, v2.2s, with a subnormal and NaN in inactive lanes
            .word = 0x2e22_d421,
            .n = @bitCast([4]u32{ 0x3f80_0000, 0x4000_0000, 1, 0x7f80_0001 }),
            .m = @bitCast([4]f32{ 10, 20, 30, 40 }),
            .result = @bitCast([4]f32{ 3, 30, 0, 0 }),
        },
        .{ // faddp v2.4s, v1.4s, v2.4s
            .word = 0x6e22_d422,
            .n = @bitCast([4]f32{ 1, 2, 3, 4 }),
            .m = @bitCast([4]f32{ 10, 20, 30, 40 }),
            .result = @bitCast([4]f32{ 3, 7, 30, 70 }),
        },
        .{ // faddp v0.2d, v1.2d, v2.2d
            .word = 0x6e62_d420,
            .n = @bitCast([2]f64{ 1, 2 }),
            .m = @bitCast([2]f64{ 10, 20 }),
            .result = @bitCast([2]f64{ 3, 30 }),
        },
    };
    for (cases) |case| {
        var m = try Machine.init(t.allocator);
        defer m.deinit();
        m.code(0x10000, &.{ case.word, svc });
        m.regs.v[1] = case.n;
        m.regs.v[2] = case.m;
        m.regs.fpcr = c.FPCR_FZ;
        m.regs.fpsr = c.FPSR_IXC;
        try t.expectEqual(@as(u32, mach.EV_SYSCALL), m.run(100));
        try t.expectEqual(case.result, m.regs.v[case.word & 31]);
        try t.expectEqual(c.FPSR_IXC, m.regs.fpsr);
        if (jc.enabled) try t.expect(jitStats(&m).compiles >= 1);
        if (jc.enabled and jc.simd_ok and kwemu.stats_on) {
            const key = @as(u64, case.word & 0xffff_fc00) | (1 << 32);
            const generic = &m.cpu.priv.stats.jit.gen_words;
            for (0..kwemu.gen_words_n) |entry| {
                if (generic[3 * entry] == key) try t.expectEqual(@as(u64, 0), generic[3 * entry + 1]);
            }
        }
    }
}

test "a64 jit: vector FADDP respects flush-to-zero and rounding flags" {
    const cases = [_]struct { fpcr: u32, tiny: u32, result: u32, flags: u32 }{
        .{ .fpcr = c.FPCR_FZ, .tiny = 1, .result = 0x3f80_0000, .flags = c.FPSR_IDC },
        .{ .fpcr = 0, .tiny = 0x3300_0000, .result = 0x3f80_0000, .flags = c.FPSR_IXC },
        .{ .fpcr = 1 << c.FPCR_RMODE_SHIFT, .tiny = 0x3300_0000, .result = 0x3f80_0001, .flags = c.FPSR_IXC },
    };
    for (cases) |case| {
        var m = try Machine.init(t.allocator);
        defer m.deinit();
        m.code(0x10000, &.{ 0x6e22_d422, svc }); // faddp v2.4s, v1.4s, v2.4s
        m.regs.fpcr = case.fpcr;
        m.regs.fpsr = if (case.fpcr == c.FPCR_FZ) c.FPSR_IXC else 0;
        const want_flags = m.regs.fpsr | case.flags;
        m.regs.v[1] = @bitCast([4]u32{ 0x3f80_0000, case.tiny, 0x8000_0000, 0x8000_0000 });
        m.regs.v[2] = @bitCast([4]f32{ 10, 20, 30, 40 });
        try t.expectEqual(@as(u32, mach.EV_SYSCALL), m.run(100));
        const want = [4]u32{ case.result, 0x8000_0000, @bitCast(@as(f32, 30)), @bitCast(@as(f32, 70)) };
        try t.expectEqual(want, @as([4]u32, @bitCast(m.regs.v[2])));
        try t.expectEqual(want_flags, m.regs.fpsr);
    }
}

test "a64 jit: FCVTA preserves ties, saturation and exception flags" {
    for ([_]u32{ 0x3eff_ffff, 0x3f00_0000, 0xbf00_0000, 0xc020_0000, 0x4020_0000, 0x4eff_ffff, 0x4f00_0000, 0x4f80_0000, 0x7f80_0001, 1 }) |bits| {
        for ([_]u32{ 0x1e24_0020, 0x1e25_0020 }) |word| { // FCVTAS/U W0, S1
            var m = try Machine.init(t.allocator);
            defer m.deinit();
            m.code(0x10000, &.{ word, svc });
            m.regs.v[1] = bits;
            m.regs.fpcr = c.FPCR_FZ | (2 << c.FPCR_RMODE_SHIFT);
            const saved = m.regs;
            try t.expectEqual(@as(u32, mach.EV_SYSCALL), m.runRef(100));
            const expected = m.regs;
            m.regs = saved;
            try t.expectEqual(@as(u32, mach.EV_SYSCALL), m.run(100));
            try t.expectEqual(expected.x[0], m.regs.x[0]);
            try t.expectEqual(expected.fpsr, m.regs.fpsr);
        }
    }
}

test "a64 jit: conditional FP compare only signals on the taken arm" {
    for ([_]u32{ 0, c.Z }) |initial| {
        var m = try Machine.init(t.allocator);
        defer m.deinit();
        m.code(0x10000, &.{ 0x1e22_0435, svc }); // FCCMPE S1, S2, #5, EQ
        m.regs.v[1] = 0x7fc0_0001;
        m.regs.nzcv = initial;
        try t.expectEqual(@as(u32, mach.EV_SYSCALL), m.run(100));
        try t.expectEqual(if (initial == 0) @as(u32, 5 << 28) else c.C | c.V, m.regs.nzcv);
        try t.expectEqual(if (initial == 0) @as(u32, 0) else c.FPSR_IOC, m.regs.fpsr);
    }
}

test "a64 jit: exact widened integers and power-of-two scaling leave IXC clear" {
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    const words = [_]u32{ 0x4e21_d821, 0x4e22_cc20 }; // SCVTF V1.4S,V1.4S; FMLA V0.4S,V1.4S,V2.4S
    m.code(0x10000, &.{ words[0], words[1], svc });
    m.regs.v[1] = @bitCast([4]i32{ -32768, 0, 32767, 1 << 24 });
    m.regs.v[2] = @bitCast([4]f32{ 1, -1, 2, 0.5 });
    m.regs.fpcr = c.FPCR_FZ;
    try t.expectEqual(@as(u32, mach.EV_SYSCALL), m.run(100));
    try t.expectEqual([4]f32{ -32768, 0, 65534, 1 << 23 }, @as([4]f32, @bitCast(m.regs.v[0])));
    try t.expectEqual(@as(u32, 0), m.regs.fpsr);
    if (jc.enabled and jc.fma_ok and kwemu.stats_on) {
        const generic = &m.cpu.priv.stats.jit.gen_words;
        for (words) |word| {
            const key = @as(u64, word & 0xffff_fc00) | (1 << 32);
            for (0..kwemu.gen_words_n) |entry| {
                if (generic[3 * entry] == key) try t.expectEqual(@as(u64, 0), generic[3 * entry + 1]);
            }
        }
    }
}

test "a64 jit: adjacent vector adds and multiply-adds match per-instruction rounding" {
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    m.code(0x10000, &.{
        0x4e22_d423, // FADD V3.4S,V1.4S,V2.4S
        0x6e23_d463, // FADDP V3.4S,V3.4S,V3.4S
        0x4e22_cc23, // FMLA V3.4S,V1.4S,V2.4S
        0x4e22_cc63, // FMLA V3.4S,V3.4S,V2.4S (uses an intermediate as a factor)
        svc,
    });
    const initial = m.regs;
    for ([_][4]u32{
        .{ 0x2f80_0000, 0x4f7f_ffff, 0x8000_0000, 0x3f80_0001 },
        .{ 0xaf80_0001, 0xaf80_0000, 0x3f7f_ffff, 0x8000_0000 },
        .{ 0x2f7f_ffff, 0x4f80_0000, 1, 0x8000_0001 },
        .{ 0x7f80_0001, 0x7f80_0000, 0xff7f_ffff, 0x7fc0_0001 },
    }) |lanes| {
        for ([_]u32{ 0, c.FPCR_FZ, c.FPCR_FZ | (1 << c.FPCR_RMODE_SHIFT) }) |fpcr| {
            for ([_]u32{ 0, c.FPSR_IXC }) |fpsr| {
                m.regs = initial;
                m.regs.v[1] = @bitCast(lanes);
                m.regs.v[2] = @bitCast([4]u32{ 0xaf80_0000, 0x2f80_0000, 0xbf7f_ffff, 0x8000_0000 });
                m.regs.fpcr = fpcr;
                m.regs.fpsr = fpsr;
                const saved = m.regs;
                try t.expectEqual(@as(u32, mach.EV_SYSCALL), m.runRef(100));
                const expected = m.regs;
                m.regs = saved;
                try t.expectEqual(@as(u32, mach.EV_SYSCALL), m.run(100));
                try t.expectEqual(expected.v, m.regs.v);
                try t.expectEqual(expected.fpsr, m.regs.fpsr);
            }
        }
    }
}

test "a64 jit: mixed-precision min/max retains exact register widths and FPSR" {
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    m.code(0x10000, &.{
        0x1e22_c042, // FCVT D2,S2
        0x1e22_c108, // FCVT D8,S8
        0x1e68_7808, // FMINNM D8,D0,D8
        0x1e62_6800, // FMAXNM D0,D0,D2
        0x1e62_4108, // FCVT S8,D8
        0x1e62_4002, // FCVT S2,D0 (D0 is also observable)
        svc,
    });
    const initial = m.regs;
    for ([_]u64{ 0, 1 << 63, 0xc021_0000_0000_0000, 0x3ff0_0000_0000_0001, 1, 0x7ff0_0000_0000_0000, 0x7ff0_0000_0000_0001 }) |d0| {
        for ([_]u32{ 0, 0x8000_0000, 0x4280_0042, 1, 0x7f80_0001 }) |single| {
            for ([_]u32{ 0, c.FPCR_FZ | c.FPCR_DN, 1 << c.FPCR_RMODE_SHIFT }) |fpcr| {
                m.regs = initial;
                m.regs.v[0] = d0;
                m.regs.v[2] = single;
                m.regs.v[8] = single ^ 0x8000_0000;
                m.regs.fpcr = fpcr;
                m.regs.fpsr = c.FPSR_DZC;
                const saved = m.regs;
                try t.expectEqual(@as(u32, mach.EV_SYSCALL), m.runRef(100));
                const expected = m.regs;
                m.regs = saved;
                try t.expectEqual(@as(u32, mach.EV_SYSCALL), m.run(100));
                try t.expectEqual(expected.v, m.regs.v);
                try t.expectEqual(expected.fpsr, m.regs.fpsr);
            }
        }
    }
}

test "a64 jit: exact FADDP cancellation with IXC clear ignores inactive lanes" {
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    m.code(0x10000, &.{ 0x2e22_d423, svc }); // FADDP V3.2S,V1.2S,V2.2S
    m.regs.fpcr = c.FPCR_FZ;
    m.regs.v[1] = @bitCast([4]u32{ 0xbf80_0000, 0x3f80_0000, 0x7f80_0001, 1 });
    m.regs.v[2] = @bitCast([4]u32{ 0x8000_0000, 0x8000_0000, 1, 0x7f80_0001 });
    try t.expectEqual(@as(u32, mach.EV_SYSCALL), m.run(100));
    try t.expectEqual([4]u32{ 0, 0x8000_0000, 0, 0 }, @as([4]u32, @bitCast(m.regs.v[3])));
    try t.expectEqual(@as(u32, 0), m.regs.fpsr);
}

test "a64 jit: grouped zero products preserve signs and exceptional factors" {
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    m.code(0x10000, &.{
        0x4e22_cc23, // FMLA V3.4S,V1.4S,V2.4S
        0x4ea2_cc24, // FMLS V4.4S,V1.4S,V2.4S
        0x6e24_d465, // FADDP V5.4S,V3.4S,V4.4S
        svc,
    });
    const initial = m.regs;
    for ([_]u32{ 0x3f40_0000, 0xbf40_0000, 1, 0x7f80_0000, 0x7f80_0001 }) |factor| {
        m.regs = initial;
        m.regs.fpcr = c.FPCR_FZ;
        m.regs.v[1] = @bitCast([4]u32{ 0, 0x8000_0000, 0x8000_0000, 0 });
        m.regs.v[2] = @bitCast([_]u32{factor} ** 4);
        m.regs.v[3] = m.regs.v[1];
        const saved = m.regs;
        try t.expectEqual(@as(u32, mach.EV_SYSCALL), m.runRef(100));
        const expected = m.regs;
        m.regs = saved;
        try t.expectEqual(@as(u32, mach.EV_SYSCALL), m.run(100));
        try t.expectEqual(expected.v, m.regs.v);
        try t.expectEqual(expected.fpsr, m.regs.fpsr);
    }
}

/// movz x0, #7; b . - 4: a self-loop of two instructions at 0x10000.
fn selfLoop(m: *Machine) void {
    m.code(0x10000, &.{ movz_x0_7, b(0x10004, 0x10000) });
}

test "a64 jit: a compiled self-loop retires exactly its budget" {
    for ([_]u64{ 1, 2, 3, 999, 1000, 1001 }) |budget| {
        var m = try Machine.init(t.allocator);
        defer m.deinit();
        selfLoop(&m);
        try t.expectEqual(@as(u32, mach.EV_BUDGET), m.run(budget));
        try t.expectEqual(budget, m.cpu.icount);
        try t.expectEqual(@as(u64, if (budget % 2 == 0) 0x10000 else 0x10004), m.regs.pc);
        try t.expectEqual(@as(u64, 7), m.regs.x[0]);
        if (jc.enabled and budget >= 1000) try t.expect(jitStats(&m).entries <= 2);
    }
}

test "a64 jit: a compiled self-loop polls *irq_pending at its back edge" {
    if (!jc.enabled) return error.SkipZigTest;
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    var irq: u32 = 0;
    m.cpu.irq_pending = &irq;
    selfLoop(&m);
    hook = .{ .irq = &irq };
    defer hook = .{};
    // The interrupt is raised during the compile: the first pass runs, the
    // back edge sees it.
    try t.expectEqual(@as(u32, mach.EV_INTERRUPT), m.run(100_000));
    try t.expectEqual(@as(u64, 2), m.cpu.icount);
    try t.expectEqual(@as(u64, 0x10000), m.regs.pc);
}

test "a64 jit: a compiled self-loop polls the code epoch at its back edge" {
    if (!jc.enabled) return error.SkipZigTest;
    for ([_]bool{ false, true }) |changed| {
        var m = try Machine.init(t.allocator);
        defer m.deinit();
        selfLoop(&m);
        // A stand-in for the global epoch that another CPU bumped: compiled
        // code reads it through epoch_ptr; `run` reads the real one (which
        // did not change), so each stop resumes at the next lookup.
        var fake: u64 = m.cpu.priv.a64.seen_epoch +% @intFromBool(changed);
        m.cpu.priv.a64.epoch_ptr = @intFromPtr(&fake);
        try t.expectEqual(@as(u32, mach.EV_BUDGET), m.run(1000));
        try t.expectEqual(@as(u64, 1000), m.cpu.icount);
        try t.expectEqual(@as(u64, 0x10000), m.regs.pc);
        const entries = jitStats(&m).entries;
        if (changed) try t.expect(entries >= 450) else try t.expectEqual(@as(u64, 1), entries);
    }
}

test "a64 jit: two blocks on two pages that branch to each other form a region" {
    // Every budget from 1 to 40 stops at some member boundary or inside a
    // member (single-stepped); registers start nonzero, so a member's
    // registers written back without having been loaded would show.
    var budgets: [44]u64 = undefined;
    for (0..40) |i| budgets[i] = i + 1;
    budgets[40..].* = .{ 1000, 9999, 10000, 10001 };
    // Without chaining and with it where the host offers it (`chainOut`
    // counts the exits, and sends the one that grows the region to `run`).
    for ([_]bool{ false, true }) |chain| for (budgets) |budget| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator), try Machine.init(t.allocator) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x20000, &.{ movz_x1_5, b(0x20004, 0x10000) });
            m.code(0x10000, &.{ movz_x0_1, movz_x2_3, b(0x10008, 0x20000) });
            for (0..3) |k| m.regs.x[k] = 0x1111 * (k + 7);
            if (jc.enabled) {
                m.cpu.priv.jit.grow_threshold = 1;
                m.cpu.priv.jit.chain = chain and m.cpu.priv.jit.chain;
            }
        }
        const kt = ms[0].run(budget);
        const kr = ms[1].runRef(budget);
        try t.expectEqual(kr, kt);
        try t.expectEqual(ms[1].cpu.icount, ms[0].cpu.icount);
        try t.expect(std.mem.eql(u8, std.mem.asBytes(&ms[0].regs), std.mem.asBytes(&ms[1].regs)));
        if (jc.enabled and budget >= 1000) {
            const st = jitStats(&ms[0]);
            // The first region grew along its exit to the other page.
            try t.expect(st.exit_grows >= 1);
            try t.expect(st.entries < 100);
        }
    };
}

test "a64 jit: a flush asked for during a compile looks the block up again" {
    if (!jc.enabled) return error.SkipZigTest;
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    m.code(0x10000, &.{ movz_x0_1, movz_x1_5, svc });
    hook = .{ .cpu = m.cpu, .flush_every = 1 };
    defer hook = .{};
    try t.expectEqual(@as(u32, mach.EV_SYSCALL), m.run(100));
    try t.expectEqual(@as(u64, 5), m.regs.x[1]);
    try t.expectEqual(@as(u64, 3), m.cpu.icount);
    try t.expect(hook.flushes >= 1);
}

/// ADDs per chain page: with the branch, one block (`tier.max_block`).
const chain_adds = @min(40, tier.max_block - 1);

/// An outer loop of `iters` passes over a self-loop at 0x10000 (x1 counts
/// down from 100) and a chain of 19 pages from 0x40000, each `chain_adds`
/// ADDs of x3 and a branch to the next; a 20th page counts x2 down and
/// branches back to 0x10000, then SVC. Each pass decodes 800 to 1000 arena
/// slots.
fn chainProgram(m: *Machine, iters: u16) void {
    const add_x0_1: u32 = 0x9100_0400; // add x0, x0, #1
    const add_x3_1: u32 = 0x9100_0463; // add x3, x3, #1
    const subs_x1_1: u32 = 0xf100_0421; // subs x1, x1, #1
    const subs_x2_1: u32 = 0xf100_0442; // subs x2, x2, #1
    const bne_back3: u32 = 0x5400_0000 | ((@as(u32, @bitCast(@as(i32, -2))) & 0x7ffff) << 5) | 1; // b.ne . - 8
    const movz_x1_100: u32 = 0xd280_0c81;
    m.code(0x10000, &.{ add_x0_1, subs_x1_1, bne_back3, movz_x1_100, b(0x10010, 0x40000) });
    var w: [chain_adds + 1]u32 = undefined;
    for (0..chain_adds) |i| w[i] = add_x3_1;
    for (0..19) |p| {
        const va = 0x40000 + p * 4096;
        w[chain_adds] = b(va + 4 * chain_adds, va + 4096);
        m.code(va, &w);
    }
    const last = 0x40000 + 19 * 4096;
    m.code(last, &.{ subs_x2_1, 0x5400_0000 | ((@as(u32, @truncate((0x10000 -% (last + 4)) >> 2)) & 0x7ffff) << 5) | 1, svc });
    m.regs.x[1] = 100;
    m.regs.x[2] = iters;
    m.regs.pc = 0x10000;
}

fn shrinkArena(m: *Machine, nursery: u64, tenured: u64) void {
    m.cpu.priv.nursery = nursery;
    m.cpu.priv.ten_mask = tenured - 1;
    m.cpu.resetCache();
}

test "a64 jit: nursery resets and the tenured ring keep running the right code" {
    // Nursery of 600 slots (a reset every pass); tenured rings that hold
    // less than everything compiled (the oldest go), or all of it.
    for ([_]u64{ 2048, 4096, 65536 }) |ten| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator), try Machine.init(t.allocator) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            chainProgram(m, 6);
            shrinkArena(m, 600, ten);
        }
        const kt = ms[0].run(1 << 30);
        const kr = ms[1].runRef(1 << 30);
        try t.expectEqual(@as(u32, mach.EV_SYSCALL), kr);
        try t.expectEqual(kr, kt);
        try t.expectEqual(ms[1].cpu.icount, ms[0].cpu.icount);
        try t.expect(std.mem.eql(u8, std.mem.asBytes(&ms[0].regs), std.mem.asBytes(&ms[1].regs)));
        try t.expectEqual(@as(u64, 6 * 19 * chain_adds), ms[0].regs.x[3]);
        if (jc.enabled and ten >= 4096) {
            // Everything is compiled once (eager host: at its first pass) and
            // stays compiled across the nursery resets of later passes.
            const st = jitStats(&ms[0]);
            try t.expect(st.compiles <= 23);
            if (!st.chain) try t.expect(st.entries >= 6 * 20);
        }
    }
}

test "a64 jit: a block decoded again after a nursery reset goes on counting" {
    if (!jc.enabled) return error.SkipZigTest;
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    chainProgram(&m, 5);
    shrinkArena(&m, 600, 60000);
    m.cpu.priv.jit.threshold = 1000;
    try t.expectEqual(@as(u32, mach.EV_SYSCALL), m.run(1 << 30));
    // The first chain page (one block) ran 5 times, each pass decoded anew
    // after a reset: 5 passes charged in all, not just the last pass.
    const pc: u64 = 0x40000;
    const set = kwemu.blockSet(pc);
    const blk = for (m.cpu.priv.blocks[set..][0..2]) |*x| {
        if (x.pc == pc) break x;
    } else return error.TestUnexpectedResult;
    try t.expectEqual(@as(u32, 1000 - 5 * (chain_adds + 1)), blk.jx.st);
}

test "a64 jit: a host's compile cost raises the threshold of new blocks, one step at most" {
    if (!jc.enabled) return error.SkipZigTest;
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    const st = &m.cpu.priv.jit;
    const caps = st.caps;
    const base = @import("kwemu_options").jit_threshold;
    // The unit tests' host is eager: its threshold stays 1 whatever it says.
    jc.costShift(st, 2);
    try t.expectEqual(@as(u32, 1), st.threshold);
    // A host that compiles at the threshold.
    st.caps = caps & ~jc.cap_eager;
    st.threshold = base;
    jc.costShift(st, 0); // old hosts, the test host: nothing
    try t.expectEqual(base, st.threshold);
    jc.costShift(st, 2);
    try t.expectEqual(base << 1, st.threshold);
    jc.costShift(st, 9); // bounded by max_cost_shift
    try t.expectEqual(base << jc.max_cost_shift, st.threshold);
    jc.costShift(st, 1); // the built-in one again
    try t.expectEqual(base, st.threshold);
    jc.costShift(st, -1); // a failure says nothing
    try t.expectEqual(base, st.threshold);
    // A block decoded now counts down from the threshold in force.
    jc.costShift(st, 2);
    try t.expectEqual(base << 1, jc.newBlock(m.cpu).st);
    st.caps = caps & ~jc.cap_available; // no JIT: never
    st.threshold = jc.never;
    jc.costShift(st, 2);
    try t.expectEqual(jc.never, st.threshold);
    st.caps = caps;
    st.threshold = 1;
}

/// Four blocks on four pages in a loop, each a module of its own (regions of
/// one member, no growth): A, B, C (which rings a doorbell when x5 = 1 by
/// storing x5 at [x6]), D, back to A. Every transfer is between modules.
fn modulesLoop(m: *Machine) void {
    const addi_x0: u32 = 0x9100_0400; // add x0, x0, #1
    const str_w5: u32 = 0xb900_00c5; // str w5, [x6]
    for (0..4) |k| {
        const va: u64 = 0x10000 + k * 0x1000;
        const next: u64 = 0x10000 + ((k + 1) % 4) * 0x1000;
        if (k == 2) m.code(va, &.{ str_w5, addi_x0, b(va + 8, next) }) else m.code(va, &.{ addi_x0, b(va + 4, next) });
    }
    m.mapData(0x40000, 1);
    m.regs.x[6] = 0x40000;
    m.regs.pc = 0x10000;
    if (jc.enabled) {
        m.cpu.priv.jit.region_max = 1;
        m.cpu.priv.jit.grow_threshold = std.math.maxInt(u32);
    }
}

test "a64 jit: modules entered by compiled code (chaining): budgets, interrupts" {
    var ms: [2]Machine = .{ try Machine.init(t.allocator), try Machine.init(t.allocator) };
    defer for (&ms) |*m| m.deinit();
    for (&ms) |*m| modulesLoop(m);
    const T = &ms[0];
    const R = &ms[1];
    try t.expectEqual(@as(u32, mach.EV_BUDGET), T.run(20000));
    // Chaining: the loop stays in compiled code, `run` enters it about once
    // per kw_run (cap_chain; else once per block).
    if (jc.enabled and T.cpu.priv.jit.chain) {
        const e0 = T.cpu.priv.jit.entries;
        try t.expectEqual(@as(u32, mach.EV_BUDGET), T.run(20000));
        try t.expect(T.cpu.priv.jit.entries - e0 < 10);
    }
    // Every budget ends exactly where the reference loop's does.
    for (1..80) |budget| {
        for (&ms) |*m| {
            m.regs.pc = 0x10000;
            m.regs.x[0] = 0;
            m.cpu.icount = 0;
        }
        const et = T.run(budget);
        const er = R.runRef(budget);
        try t.expectEqual(er, et);
        try t.expectEqual(R.cpu.icount, T.cpu.icount);
        try t.expect(std.mem.eql(u8, std.mem.asBytes(&T.regs), std.mem.asBytes(&R.regs)));
    }
    // Open regions (room for members, the default growth threshold): the
    // exits are counted towards growth in compiled code and still chained,
    // apart from the few that grow a region.
    // (T again: the machines of one test instance share its slots.)
    if (jc.enabled and T.cpu.priv.jit.chain) {
        T.cpu.resetCache();
        T.cpu.flushAll();
        T.regs.pc = 0x10000;
        T.cpu.priv.jit.region_max = jc.max_members;
        T.cpu.priv.jit.grow_threshold = 1000;
        try t.expectEqual(@as(u32, mach.EV_BUDGET), T.run(20000));
        const e0 = T.cpu.priv.jit.entries;
        try t.expectEqual(@as(u32, mach.EV_BUDGET), T.run(20000));
        try t.expect(T.cpu.priv.jit.entries - e0 < 40);
        T.cpu.priv.jit.region_max = 1;
        T.cpu.priv.jit.grow_threshold = std.math.maxInt(u32);
    }
    // A doorbell rung in C is seen before D runs: at D's start, after A, B
    // and C (2 + 2 + 3 instructions), as the interpreter sees it at C's end.
    const bell: *volatile u32 = @ptrCast(@alignCast(T.at(0x40000).ptr));
    bell.* = 0;
    T.cpu.irq_pending = bell;
    T.regs.x[5] = 1;
    T.regs.pc = 0x10000;
    T.cpu.icount = 0;
    try t.expectEqual(@as(u32, mach.EV_INTERRUPT), T.run(100000));
    try t.expectEqual(@as(u64, 0x13000), T.regs.pc);
    try t.expectEqual(@as(u64, 7), T.cpu.icount);
    bell.* = 0;
    T.cpu.irq_pending = null;
}

test "a64 jit: a million nested guest calls between modules keep the host stack flat" {
    // A (0x10000): subs x0, x0, #1; b.eq D; bl B. B (0x20000): bl A. D:
    // svc. Two million calls that never return, each into another module:
    // with chaining every one is a tail call (no wasm frame stays behind),
    // without it each returns to `run`. Either way the result is exact.
    var ms: [2]Machine = .{ try Machine.init(t.allocator), try Machine.init(t.allocator) };
    defer for (&ms) |*m| m.deinit();
    for (&ms) |*m| {
        m.code(0x10000, &.{ 0xf100_0400, 0x5400_0040, 0x9400_0000 | @as(u32, (0x20000 - 0x10008) >> 2), svc }); // b.eq +8
        m.code(0x20000, &.{0x9400_0000 | (@as(u32, @truncate((0x10000 -% @as(u64, 0x20000)) >> 2)) & 0x3ff_ffff)});
        m.regs.x[0] = 1_000_000;
        m.regs.pc = 0x10000;
        if (jc.enabled) {
            m.cpu.priv.jit.region_max = 1;
            m.cpu.priv.jit.grow_threshold = std.math.maxInt(u32);
        }
    }
    const et = ms[0].run(1 << 40);
    const er = ms[1].runRef(1 << 40);
    try t.expectEqual(@as(u32, mach.EV_SYSCALL), er);
    try t.expectEqual(er, et);
    try t.expectEqual(ms[1].cpu.icount, ms[0].cpu.icount);
    try t.expect(std.mem.eql(u8, std.mem.asBytes(&ms[0].regs), std.mem.asBytes(&ms[1].regs)));
    if (jc.enabled and ms[0].cpu.priv.jit.chain) try t.expect(ms[0].cpu.priv.jit.entries < 100);
}

test "a64 jit: code a module stores into the next module's page runs at once (chaining)" {
    // A (0x10000): str w5, [x6]; b B. B (0x20000, writable): movz x0, #1;
    // svc. A's store into B's page goes to the interpreter (the write TLB
    // marks code pages) and retires B's generation, so the transfer to B
    // runs the new instruction, compiled or not.
    const movz_x0_2: u32 = 0xd280_0040;
    var ms: [2]Machine = .{ try Machine.init(t.allocator), try Machine.init(t.allocator) };
    defer for (&ms) |*m| m.deinit();
    for (&ms) |*m| {
        const pb = m.frame();
        @memcpy(m.bytes(pb)[0..8], std.mem.sliceAsBytes(&[_]u32{ movz_x0_1, svc }));
        m.map(0x20000, pb, 2 | 4 | 8); // R W X
        m.code(0x10000, &.{ 0xb900_00c5, b(0x10004, 0x20000) }); // str w5, [x6]
        m.regs.x[6] = 0x20000;
        if (jc.enabled) {
            m.cpu.priv.jit.region_max = 1;
            m.cpu.priv.jit.grow_threshold = std.math.maxInt(u32);
        }
    }
    for (0..40) |i| {
        for (&ms) |*m| {
            m.regs.x[5] = if (i < 30) movz_x0_1 else if (i % 2 == 0) movz_x0_2 else movz_x0_7;
            m.regs.x[0] = 0;
            m.regs.pc = 0x10000;
            m.cpu.icount = 0;
        }
        const et = ms[0].run(1000);
        const er = ms[1].runRef(1000);
        try t.expectEqual(er, et);
        try t.expectEqual(ms[1].cpu.icount, ms[0].cpu.icount);
        try t.expect(std.mem.eql(u8, std.mem.asBytes(&ms[0].regs), std.mem.asBytes(&ms[1].regs)));
        try t.expectEqual(@as(u64, if (i < 30) 1 else if (i % 2 == 0) 2 else 7), ms[0].regs.x[0]);
    }
}

test "a64 jit: LD2-4/ST2-4 24-byte, register wrap past V31, post-index and .1D illegal" {
    // LD3 {v30.8b, v31.8b, v0.8b}, [x0], #24 (24 bytes, wraps past V31, zeroes high halves)
    // ST3 {v30.8b, v31.8b, v0.8b}, [x1], x2
    // LD4 {v30.4s, v31.4s, v0.4s, v1.4s}, [x3], #64 (64 bytes, wraps past V31)
    // ST4 {v30.4s, v31.4s, v0.4s, v1.4s}, [x4]
    const ld3_wrap_post: u32 = 0x0cdf_401e; // Q=0 L=1 post=1 Rm=31 opcode=0100 size=00 Rn=0 Rt=30
    const st3_wrap_reg: u32 = 0x0c82_403e; // Q=0 L=0 post=1 Rm=2  opcode=0100 size=00 Rn=1 Rt=30
    const ld4_wrap_post: u32 = 0x4cdf_087e; // Q=1 L=1 post=1 Rm=31 opcode=0000 size=10 Rn=3 Rt=30
    const st4_wrap: u32 = 0x4c00_089e; // Q=1 L=0 post=0 Rm=0  opcode=0000 size=10 Rn=4 Rt=30
    {
        var ms: [2]Machine = .{ try Machine.init(t.allocator), try Machine.init(t.allocator) };
        defer for (&ms) |*m| m.deinit();
        var pas: [2]u64 = undefined;
        for (&ms, 0..) |*m, mi| {
            const pa = m.frame();
            pas[mi] = pa;
            m.map(0x40000, pa, 2 | 4); // R W
            m.code(0x10000, &.{ ld3_wrap_post, st3_wrap_reg, ld4_wrap_post, st4_wrap, svc });
            const page = m.bytes(pa);
            for (0..128) |i| page[i] = @truncate(i * 3 + 7);
            m.regs.x[0] = 0x40000;
            m.regs.x[1] = 0x40100;
            m.regs.x[2] = 24;
            m.regs.x[3] = 0x40020;
            m.regs.x[4] = 0x40200;
            m.regs.v[30] = ~@as(u128, 0);
            m.regs.v[31] = ~@as(u128, 0);
            m.regs.v[0] = ~@as(u128, 0);
            m.regs.v[1] = ~@as(u128, 0);
            // A warm data TLB, so that the ops run compiled: from a cold
            // one the first hands back and the rest run in the tier.
            m.cpu.probe(0x40000, .read) catch unreachable;
            m.cpu.probe(0x40000, .write) catch unreachable;
        }
        try t.expectEqual(ms[1].runRef(100), ms[0].run(100));
        try t.expectEqual(ms[1].cpu.icount, ms[0].cpu.icount);
        try t.expect(std.mem.eql(u8, std.mem.asBytes(&ms[0].regs), std.mem.asBytes(&ms[1].regs)));
        try t.expect(std.mem.eql(u8, ms[0].bytes(pas[0]), ms[1].bytes(pas[1])));
    }

    // LD2 {v0.1d, v1.1d}, [x0] (Q=0, size=3) is illegal and must raise EV_ILLEGAL.
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    m.mapData(0x40000, 1);
    m.regs.x[0] = 0x40000;
    m.code(0x10000, &.{ 0x0c40_8c00, svc });
    try t.expectEqual(@as(u32, mach.EV_ILLEGAL), m.run(100));
}

/// SVC #imm16.
fn svcImm(imm: u16) u32 {
    return 0xd400_0001 | (@as(u32, imm) << 5);
}

/// Two machines, kw_run (`ms[0]`) and the reference loop, on the same code:
/// `p0` at 0x10000, `p1` at 0x20000 (the rest of both pages `fill`).
const TrapPair = struct {
    ms: [2]Machine,

    fn init(p0: []const u32, p1: []const u32, fill: u32) !TrapPair {
        var p: TrapPair = .{ .ms = .{ try Machine.init(t.allocator), try Machine.init(t.allocator) } };
        for (&p.ms) |*m| {
            for ([_]u64{ 0x10000, 0x20000 }, [_][]const u32{ p0, p1 }) |va, w| {
                const pa = m.frame();
                const words: []align(1) u32 = std.mem.bytesAsSlice(u32, m.bytes(pa));
                @memset(words, fill);
                @memcpy(words[0..w.len], w);
                m.map(va, pa, 2 | 8); // R X
            }
            m.regs.pc = 0x10000;
            // Regions grow along the first exit towards another block.
            if (jc.enabled) m.cpu.priv.jit.grow_threshold = 1;
            // What the trap path must overwrite (the reference sets it).
            m.cpu.priv.hart.trap = .interrupt;
        }
        return p;
    }
    fn deinit(p: *TrapPair) void {
        for (&p.ms) |*m| m.deinit();
    }
    /// Both run on from where they stopped; event, icount, every register
    /// (pc too), the event's fields and Hart.trap/trap_val must match.
    fn go(p: *TrapPair) !u32 {
        const T = &p.ms[0];
        const Rf = &p.ms[1];
        const et = T.run(1000);
        const er = Rf.runRef(1000);
        var bad = et != er or T.cpu.icount != Rf.cpu.icount or !std.mem.eql(u8, std.mem.asBytes(&T.regs), std.mem.asBytes(&Rf.regs));
        if (!std.mem.eql(u8, std.mem.asBytes(&T.cpu.ev), std.mem.asBytes(&Rf.cpu.ev))) bad = true;
        if (T.cpu.priv.hart.trap != Rf.cpu.priv.hart.trap or T.cpu.priv.hart.trap_val != Rf.cpu.priv.hart.trap_val) bad = true;
        if (bad) {
            std.debug.print("kw_run event {d} icount {d} pc 0x{x} ev {any} trap {any}, reference {d} icount {d} pc 0x{x} ev {any} trap {any}\n", .{
                et, T.cpu.icount, T.regs.pc, T.cpu.ev, T.cpu.priv.hart.trap, er, Rf.cpu.icount, Rf.regs.pc, Rf.cpu.ev, Rf.cpu.priv.hart.trap,
            });
            return error.TestUnexpectedResult;
        }
        return et;
    }
};

test "a64 jit: SVC in compiled code leaves with the reference's state, without a call or a hand-back" {
    const cmp_x0_x1: u32 = 0xeb01_001f; // subs xzr, x0, x1: lazy NZCV at the exit
    const frecpe_d1_d2: u32 = 0x5ee1_d841; // a call of the interpreter: stale locals
    const movi_v3: u32 = 0x6f07_e7e3; // movi v3.2d, #0xff..ff
    const add_x0_1: u32 = 0x9100_0400; // add x0, x0, #1
    const cbz_x9_8: u32 = 0xb400_0049; // cbz x9, . + 8
    for ([_]u16{ 0, 1, 0x1234, 0xffff }) |imm| {
        const s = svcImm(imm);
        const Shape = struct { p0: []const u32, p1: []const u32 = &.{}, rounds: u32 = 3, x9: bool = false };
        const shapes = [_]Shape{
            // the last instruction of a block, after lazy flags, a call and a V write
            .{ .p0 = &.{ movz_x0_1, movz_x1_5, cmp_x0_x1, frecpe_d1_d2, movi_v3, s } },
            .{ .p0 = &.{ movz_x0_7, frecpe_d1_d2, s } },
            .{ .p0 = &.{ movz_x0_1, movz_x1_5, cmp_x0_x1, s } },
            // first in a block (the entry is the SVC)
            .{ .p0 = &.{s} },
            // a branch target in the same page: the side exit's target joins
            // the region, so the SVC is first in a region member
            .{ .p0 = &.{ cbz_x9_8, movz_x2_3, s }, .rounds = 6, .x9 = true },
            // first in a block on another page (region across pages, chaining)
            .{ .p0 = &.{ movz_x0_1, b(0x10004, 0x20000) }, .p1 = &.{s} },
            // in a loop, entered again after each syscall: L: add; svc; b L
            .{ .p0 = &.{ add_x0_1, s, b(0x10008, 0x10000) }, .rounds = 40 },
        };
        for (shapes) |sh| {
            var p = try TrapPair.init(sh.p0, sh.p1, svc);
            defer p.deinit();
            for (0..sh.rounds) |r| {
                if (sh.x9) for (&p.ms) |*m| {
                    m.regs.x[9] = r & 1;
                };
                try t.expectEqual(@as(u32, mach.EV_SYSCALL), try p.go());
            }
            if (jc.enabled) {
                const st = jitStats(&p.ms[0]);
                try t.expect(st.entries >= 1);
                // A call of the interpreter for the SVC returned "not
                // executed" and handed it back; none is left.
                try t.expectEqual(@as(u64, 0), st.handbacks);
            }
        }
    }
}

test "a64 jit: BRK, HVC, UDF and unallocated words in compiled code are handed back" {
    const words = [_]u32{
        0xd420_7d00, // brk #0x3e8
        0xd43f_ffe0, // brk #0xffff
        0xd400_0002, // hvc #0
        0xd400_0003, // smc #0
        0xd440_0000, // hlt #0
        0xd4a0_0001, // dcps1
        0xd4e0_0000, // reserved in exception generation
        0xd420_0001, // SVC's LL with BRK's opc: unallocated
        0xd400_0005, // SVC's LL with op2 = 1: unallocated
        0xd440_0001, // SVC's LL with HLT's opc: unallocated

        0x0000_0000, // udf #0
        0x0400_1234, // unallocated (SME space)
        0x2500_0000, // SVE
    };
    for (words) |w| {
        for ([_][]const u32{ &.{ movz_x0_1, movz_x1_5, w }, &.{w} }) |p0| {
            var p = try TrapPair.init(p0, &.{}, svc);
            defer p.deinit();
            const ev = try p.go();
            try t.expect(ev == mach.EV_BREAKPOINT or ev == mach.EV_ILLEGAL);
            if (jc.enabled) {
                const st = jitStats(&p.ms[0]);
                try t.expect(st.entries >= 1);
                try t.expect(st.handbacks >= 1);
            }
        }
    }
}

test "a64 jit: vector loads across a page end run on in compiled code, a fault still hands back" {
    const words = [_]u32{
        0x3dc0_00a0, // ldr q0, [x5]
        0xad40_08c1, // ldp q1, q2, [x6]
        0xfd40_00e3, // ldr d3, [x7]
        0x4c40_a0a4, // ld1 {v4.16b, v5.16b}, [x5]
        0x7d40_0128, // ldr h8, [x9]
        svc,
    };
    // Both pages mapped: every load straddles, none is handed back.
    // Second page unmapped: the first load faults as in the reference.
    for ([_]usize{ 2, 1 }) |pages| {
        var ms = [2]Machine{ try Machine.init(t.allocator), try Machine.init(t.allocator) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.mapData(0x40000, pages);
            for (0..pages * 4096) |i| m.at(0x40000 + i)[0] = @truncate(i *% 7 +% 3);
            m.regs.x[5] = 0x40ff8;
            m.regs.x[6] = 0x40ff0;
            m.regs.x[7] = 0x40ffc;
            m.regs.x[9] = 0x40fff;
            m.code(0x10000, &words);
        }
        for (0..3) |_| {
            for (&ms) |*m| m.regs.pc = 0x10000;
            const et = ms[0].run(100);
            const er = ms[1].runRef(100);
            try t.expectEqual(er, et);
            try t.expectEqual(if (pages == 2) @as(u32, mach.EV_SYSCALL) else et, et);
            try t.expect(std.mem.eql(u8, std.mem.asBytes(&ms[0].regs), std.mem.asBytes(&ms[1].regs)));
            try t.expectEqual(ms[1].cpu.icount, ms[0].cpu.icount);
        }
        if (jc.enabled) {
            const st = jitStats(&ms[0]);
            try t.expect(st.entries >= 1);
            if (pages == 2) try t.expectEqual(@as(u64, 0), st.handbacks) else try t.expect(st.handbacks >= 1);
        }
    }
}
