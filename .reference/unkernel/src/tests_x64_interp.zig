// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
//! Interpreter regressions: interrupt shadow chains, REP string yielding,
//! x87 special operands. Each runs on the reference loop and on the
//! decoded tier (the JIT is only in the wasm build).
const std = @import("std");
const t = std.testing;
const kw = @import("kw_h");
const kwemu = @import("emu/kwemu.zig");
const c = @import("x64/state.zig");
const xrun = @import("x64/run.zig");
const segment = @import("x64/segment.zig");

const Cpu = kwemu.Cpu;
const pa_base: u64 = 0x8000_0000;
const PTE_V: u64 = 1 << 0;
const PTE_R: u64 = 1 << 1;
const PTE_W: u64 = 1 << 2;
const PTE_X: u64 = 1 << 3;
const PTE_U: u64 = 1 << 4;
const PTE_A: u64 = 1 << 6;
const PTE_D: u64 = 1 << 7;

pub const Machine = struct {
    mem: []align(4096) u8,
    next: u64 = 0,
    root: u64 = 0,
    cpu: *Cpu,
    regs: c.Regs = .{},

    pub fn init(is_compat: bool) !Machine {
        const mem = try t.allocator.alignedAlloc(u8, .fromByteUnits(4096), 4 << 20);
        @memset(mem, 0);
        const cpu_mem = try t.allocator.alignedAlloc(u8, .fromByteUnits(8), kwemu.cpu_size);
        const cpu: *Cpu = @ptrCast(cpu_mem.ptr);
        xrun.cpuInit(cpu, kwemu.cpu_size);
        var m: Machine = .{ .mem = mem, .cpu = cpu };
        if (is_compat) {
            m.regs.is_compat = 1;
            m.regs.cs = 0x23;
            m.regs.ss = 0x2b;
            _ = segment.load(&m.regs, 0, 0x2b);
            _ = segment.load(&m.regs, 3, 0x2b);
            _ = segment.load(&m.regs, 1, 0x23);
        }
        cpu.phys_base = @intFromPtr(mem.ptr) -% pa_base;
        m.root = m.frame();
        kwemu.setPgd(cpu, m.root);
        return m;
    }

    pub fn deinit(m: *Machine) void {
        m.cpu.resetCache();
        t.allocator.free(m.mem);
        const p: [*]align(8) u8 = @ptrCast(m.cpu);
        const sl: []align(8) u8 = p[0..kwemu.cpu_size];
        t.allocator.free(sl);
    }

    fn frame(m: *Machine) u64 {
        const pa = pa_base + m.next;
        m.next += 4096;
        return pa;
    }

    fn bytes(m: *Machine, pa: u64) []u8 {
        return m.mem[@intCast(pa - pa_base)..][0..4096];
    }

    fn slot(m: *Machine, va: u64) *u64 {
        var tp = m.root;
        var level: u6 = 3;
        while (level > 0) : (level -= 1) {
            const tbl: *[512]u64 = @ptrCast(@alignCast(m.bytes(tp).ptr));
            const e = &tbl[@intCast((va >> (12 + 9 * level)) & 511)];
            if (e.* & PTE_V == 0) e.* = ((m.frame() >> 12) << 10) | PTE_V;
            tp = (e.* >> 10) << 12;
        }
        const leaf: *[512]u64 = @ptrCast(@alignCast(m.bytes(tp).ptr));
        return &leaf[@intCast((va >> 12) & 511)];
    }

    pub fn mapPage(m: *Machine, va: u64, perms: u64) []u8 {
        const s = m.slot(va);
        if (s.* & PTE_V == 0) s.* = ((m.frame() >> 12) << 10) | PTE_V | PTE_U | PTE_A | PTE_D;
        s.* |= perms;
        return m.bytes((s.* >> 10) << 12);
    }

    pub fn unmap(m: *Machine, va: u64) void {
        m.slot(va).* = 0;
        m.cpu.flushRange(va, va + 4096);
    }

    pub fn mapData(m: *Machine, va: u64, npages: usize) void {
        for (0..npages) |i| _ = m.mapPage(va + i * 4096, PTE_R | PTE_W);
    }

    pub fn code(m: *Machine, va: u64, bs: []const u8) void {
        var off: usize = 0;
        while (off < bs.len) {
            const cur = va + off;
            const page = m.mapPage(cur & ~@as(u64, 0xfff), PTE_R | PTE_X);
            const p_off: usize = @intCast(cur & 0xfff);
            const n = @min(4096 - p_off, bs.len - off);
            @memcpy(page[p_off..][0..n], bs[off..][0..n]);
            off += n;
        }
        m.cpu.flushRange(va, va + bs.len + 4096);
    }

    pub fn stack(m: *Machine, top: u64) void {
        m.mapData(top - 8192, 2);
        m.regs.gpr[c.RSP] = top - 256;
    }

    pub fn run(m: *Machine, reference: bool, budget: u64) u32 {
        m.cpu.budget = budget;
        return if (reference) xrun.runRef(m.cpu, &m.regs) else xrun.run(m.cpu, &m.regs);
    }
};

test "x64 interrupt shadow: consecutive SS loads inhibit one instruction only" {
    // 16 x MOV SS, EAX; then (compat) 16 x POP SS; then NOPs.
    var prog: [16 * 2 + 16 + 16]u8 = undefined;
    for (0..16) |i| prog[2 * i ..][0..2].* = .{ 0x8e, 0xd0 };
    @memset(prog[32..48], 0x17);
    @memset(prog[48..], 0x90);
    // A chained SS load ends as a jump, so every loop polls right after it.
    for ([_]bool{ false, true }) |compat| for ([_]bool{ true, false }) |reference| {
        var m = try Machine.init(compat);
        defer m.deinit();
        errdefer std.debug.print("compat={} reference={} rip={x} shadow={}\n", .{ compat, reference, m.regs.rip, m.regs.interrupt_shadow });
        m.code(0x10000, &prog);
        m.stack(0x40000);
        const sp_page = m.mapPage(0x3f000, PTE_R | PTE_W);
        for (0..1024) |i| std.mem.writeInt(u32, sp_page[i * 4 ..][0..4], 0x2b, .little);
        m.regs.rip = 0x10000;
        m.regs.gpr[c.RAX] = 0x2b;
        // The first SS load sets the shadow.
        try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), m.run(reference, 1));
        try t.expectEqual(@as(u64, 1), m.regs.interrupt_shadow);
        var irq: u32 = 1;
        m.cpu.irq_pending = &irq;
        // The second one runs in it and sets none: the interrupt comes next.
        try t.expectEqual(@as(u32, kw.KW_EV_INTERRUPT), m.run(reference, 1000));
        try t.expectEqual(@as(u64, 0x10004), m.regs.rip);
        try t.expectEqual(@as(u64, 0), m.regs.interrupt_shadow);
        // A new chain after the interrupt starts with a shadow again.
        irq = 0;
        try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), m.run(reference, 1));
        try t.expectEqual(@as(u64, 1), m.regs.interrupt_shadow);
        irq = 1;
        try t.expectEqual(@as(u32, kw.KW_EV_INTERRUPT), m.run(reference, 1000));
        try t.expectEqual(@as(u64, 0x10008), m.regs.rip);
        // A whole chain with an interrupt pending throughout: at most one
        // shadowed instruction after each unshadowed SS load.
        irq = 0;
        m.regs.rip = 0x10000;
        _ = m.run(reference, 1);
        irq = 1;
        var stops: u32 = 0;
        while (m.regs.rip < 0x10000 + (if (compat) @as(u64, 48) else 32)) : (stops += 1) {
            const before = m.regs.rip;
            try t.expectEqual(@as(u32, kw.KW_EV_INTERRUPT), m.run(reference, 1000));
            try t.expect(m.regs.rip - before <= (if (before < 0x10020) @as(u64, 2) else 1));
            irq = 0;
            _ = m.run(reference, 1);
            irq = 1;
        }
        try t.expect(stops >= 8);
        // POP SS chains with MOV SS too: the shadow does not carry over.
        if (compat) try t.expectEqual(@as(u64, 0x2b), m.regs.ss);
    };
}

test "x64 jit: a chain of SS loads takes a pending interrupt after its second load" {
    // (named for the wasm JIT test run, which filters on "x64 jit"; natively
    // it runs on the decoded tier)
    const jc = @import("emu/jitcore.zig");
    var prog: [64 + 2]u8 = undefined;
    for (0..32) |i| prog[2 * i ..][0..2].* = .{ 0x8e, 0xd0 };
    prog[64..66].* = .{ 0xeb, 0xbe }; // jmp back to the start
    for ([_]bool{ false, true }) |compat| {
        var m = try Machine.init(compat);
        defer m.deinit();
        m.code(0x10000, &prog);
        m.regs.gpr[c.RAX] = 0x2b;
        var irq: u32 = 0;
        m.cpu.irq_pending = &irq;
        // Warm the loop up until it is compiled (with the JIT).
        m.regs.rip = 0x10000;
        for (0..400) |_| _ = m.run(false, 1000);
        if (jc.enabled) try t.expect(m.cpu.priv.jit.compiles > 0);
        for (0..64) |_| {
            irq = 0;
            m.regs.interrupt_shadow = 0;
            _ = m.run(false, 1);
            const before = m.regs.rip;
            const shadow = m.regs.interrupt_shadow;
            irq = 1;
            try t.expectEqual(@as(u32, kw.KW_EV_INTERRUPT), m.run(false, 1 << 20));
            // At most the SS load in the shadow ran (and the jump).
            const ran = (m.regs.rip -% before) & 0xffff;
            if (shadow != 0) try t.expect(ran <= 2 or m.regs.rip == 0x10000) else try t.expectEqual(@as(u64, 0), ran);
            try t.expectEqual(@as(u64, 0), m.regs.interrupt_shadow);
        }
    }
}

test "x64 interrupt shadow: an SS load retried after a fault sets the shadow" {
    for ([_]bool{ true, false }) |reference| {
        var m = try Machine.init(true);
        defer m.deinit();
        // MOV SS, EAX; POP SS (the stack page is missing first); NOP
        m.code(0x10000, &.{ 0x8e, 0xd0, 0x17, 0x90, 0x90 });
        m.regs.rip = 0x10000;
        m.regs.gpr[c.RAX] = 0x2b;
        m.regs.gpr[c.RSP] = 0x3f000;
        try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), m.run(reference, 1));
        try t.expectEqual(@as(u32, kw.KW_EV_FAULT), m.run(reference, 10));
        try t.expectEqual(@as(u64, 0x10002), m.regs.rip);
        m.mapData(0x3f000, 1);
        @as(*align(1) u32, @ptrCast(m.mapPage(0x3f000, PTE_R | PTE_W).ptr)).* = 0x2b;
        m.cpu.flushRange(0x3f000, 0x40000);
        try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), m.run(reference, 1));
        try t.expectEqual(@as(u64, 0x10003), m.regs.rip);
        try t.expectEqual(@as(u64, 1), m.regs.interrupt_shadow);
    }
}

const F80 = struct { sig: u64, exp: u16 };
const X87Out = struct { res: F80, sw: u16, mem: u64 };

/// fninit; fld b; fld a (st0 = a, st1 = b); `op`; fnstsw [rbx+48];
/// fnclex; fstp tbyte [rbx+32]; int3. `cw` replaces the control word when nonzero;
/// `op` may store to [rbx+56] (`mem`).
fn x87Run(a: F80, b: F80, op: []const u8, cw: u16) !X87Out {
    for ([_]bool{ true, false }) |reference| {
        var m = try Machine.init(false);
        defer m.deinit();
        var prog: [64]u8 = undefined;
        var n: usize = 0;
        const head = [_]u8{ 0xdb, 0xe3, 0xd9, 0x6b, 0x40, 0xdb, 0x6b, 0x10, 0xdb, 0x2b };
        @memcpy(prog[n..][0..head.len], &head);
        n += head.len;
        @memcpy(prog[n..][0..op.len], op);
        n += op.len;
        const tail = [_]u8{ 0xdd, 0x7b, 0x30, 0xdb, 0xe2, 0xdb, 0x7b, 0x20, 0xcc };
        @memcpy(prog[n..][0..tail.len], &tail);
        n += tail.len;
        m.code(0x10000, prog[0..n]);
        const data = m.mapPage(0x20000, PTE_R | PTE_W);
        std.mem.writeInt(u64, data[0..8], a.sig, .little);
        std.mem.writeInt(u16, data[8..10], a.exp, .little);
        std.mem.writeInt(u64, data[16..24], b.sig, .little);
        std.mem.writeInt(u16, data[24..26], b.exp, .little);
        std.mem.writeInt(u16, data[0x40..0x42], if (cw != 0) cw else 0x37f, .little);
        m.regs.rip = 0x10000;
        m.regs.gpr[c.RBX] = 0x20000;
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), m.run(reference, 100000));
        const out: X87Out = .{
            .res = .{ .sig = std.mem.readInt(u64, data[32..40], .little), .exp = std.mem.readInt(u16, data[40..42], .little) },
            .sw = std.mem.readInt(u16, data[48..50], .little),
            .mem = std.mem.readInt(u64, data[56..64], .little),
        };
        if (!reference) return out;
    }
    unreachable;
}

const indefinite: F80 = .{ .sig = 0xc000_0000_0000_0000, .exp = 0xffff };
const one: F80 = .{ .sig = 1 << 63, .exp = 0x3fff };

test "x64 x87: addition with exponents 64 apart rounds like hardware" {
    // 2^64 + 1: the addend is exactly half an ulp, ties to even.
    const r = try x87Run(.{ .sig = 1 << 63, .exp = 0x403f }, one, &.{ 0xd8, 0xc1 }, 0);
    try t.expectEqual(F80{ .sig = 1 << 63, .exp = 0x403f }, r.res);
    try t.expectEqual(@as(u16, 0x20), r.sw & 0x023f);
    // 2^64 + 1.5 rounds up; 2^64 - 1 is exact at 64 bits.
    const up = try x87Run(.{ .sig = 1 << 63, .exp = 0x403f }, .{ .sig = 0xc000_0000_0000_0000, .exp = 0x3fff }, &.{ 0xd8, 0xc1 }, 0);
    try t.expectEqual(F80{ .sig = (1 << 63) | 1, .exp = 0x403f }, up.res);
    try t.expectEqual(@as(u16, 0x220), up.sw & 0x023f);
    const sub = try x87Run(.{ .sig = 1 << 63, .exp = 0x403f }, one, &.{ 0xd8, 0xe1 }, 0);
    try t.expectEqual(F80{ .sig = ~@as(u64, 0), .exp = 0x403e }, sub.res);
    try t.expectEqual(@as(u16, 0), sub.sw & 0x003f);
}

test "x64 x87: unsupported encodings raise #IA and give the indefinite" {
    const unnormal: F80 = .{ .sig = 0x4000_0000_0000_0000, .exp = 0x4000 };
    const pseudo_zero: F80 = .{ .sig = 0, .exp = 0x1234 };
    const ops = [_][]const u8{
        &.{ 0xd9, 0xf4 }, // FXTRACT
        &.{ 0xd9, 0xf8 }, // FPREM
        &.{ 0xd9, 0xf5 }, // FPREM1
        &.{ 0xd9, 0xfe }, // FSIN
        &.{ 0xd9, 0xff }, // FCOS
        &.{ 0xd9, 0xfa }, // FSQRT
        &.{ 0xd9, 0xf3 }, // FPATAN
        &.{ 0xd9, 0xf1 }, // FYL2X
        &.{ 0xd9, 0xf9 }, // FYL2XP1
        &.{ 0xd9, 0xf0 }, // F2XM1
        &.{ 0xd9, 0xfd }, // FSCALE
        &.{ 0xd9, 0xfc }, // FRNDINT
        &.{ 0xd8, 0xc1 }, // FADD
        &.{ 0xd8, 0xf1 }, // FDIV
    };
    for ([_]F80{ unnormal, pseudo_zero }) |bad| for (ops) |op| {
        errdefer std.debug.print("op={x} operand={x}:{x}\n", .{ op, bad.exp, bad.sig });
        const r = try x87Run(bad, one, op, 0);
        try t.expectEqual(indefinite, r.res);
        try t.expect(r.sw & 1 != 0);
    };
    // FXAM reports an unsupported encoding as C3:C2:C0 = 000.
    const fxam = try x87Run(unnormal, one, &.{ 0xd9, 0xe5 }, 0);
    try t.expectEqual(@as(u16, 0), fxam.sw & 0x4500);
}

test "x64 x87: FPATAN terminates over the whole argument range" {
    // atan(y / x) for y / x around 0.41 and others; the result is checked
    // against the double-precision value.
    for ([_]f64{ 0.0001, 0.1, 0.4, 0.41, 0.42, 0.4285, 0.5, 1.0, 2.0, 2.4, 1e10 }) |z| {
        const bits: u64 = @bitCast(z);
        const e: i64 = @intCast(bits >> 52);
        const y: F80 = .{ .sig = (1 << 63) | ((bits & ((1 << 52) - 1)) << 11), .exp = @intCast(e - 1023 + 0x3fff) };
        // st0 = x = 1, st1 = y
        const r = try x87Run(one, y, &.{ 0xd9, 0xf3 }, 0);
        const got = std.math.ldexp(@as(f64, @floatFromInt(r.res.sig)), @as(i32, r.res.exp) - 0x3fff - 63);
        try t.expect(@abs(got - std.math.atan(z)) <= 1e-15 * @abs(got));
    }
}

test "x64 x87: FDIV and FSQRT rounding at the top of the significand range" {
    const next: F80 = .{ .sig = 0x8000_0000_0000_0001, .exp = 0x3fff };
    const below_four: F80 = .{ .sig = 0xffff_ffff_ffff_ffff, .exp = 0x4000 };
    const two: F80 = .{ .sig = 1 << 63, .exp = 0x4000 };
    for ([_]u16{ 0x037f, 0x077f, 0x0b7f, 0x0f7f }) |cw| {
        const up = cw == 0x0b7f;
        // 1/(1+2^-63) is just above 1-2^-63. The first quotient digit
        // needs correction even though the divisor's high half is exact.
        const q = try x87Run(one, next, &.{ 0xd8, 0xf1 }, cw);
        try t.expectEqual(F80{ .sig = @as(u64, 0xffff_ffff_ffff_fffe) + @intFromBool(up), .exp = 0x3ffe }, q.res);
        try t.expectEqual(@as(u16, if (up) 0x220 else 0x20), q.sw & 0x23f);
        // sqrt(4-2^-62) is just below the midpoint between 2 and its predecessor.
        const r = try x87Run(below_four, one, &.{ 0xd9, 0xfa }, cw);
        try t.expectEqual(if (up) two else F80{ .sig = 0xffff_ffff_ffff_ffff, .exp = 0x3fff }, r.res);
        try t.expectEqual(@as(u16, if (up) 0x220 else 0x20), r.sw & 0x23f);
    }
    const exact = try x87Run(next, next, &.{ 0xd8, 0xf1 }, 0);
    try t.expectEqual(one, exact.res);
    try t.expectEqual(@as(u16, 0), exact.sw & 0x23f);
    // A quotient digit estimated two too high.
    const twice = try x87Run(.{ .sig = 0x874d_b0ef_e031_575b, .exp = 0x3fff }, .{ .sig = 0x874d_b0ef_e031_575f, .exp = 0x3fff }, &.{ 0xd8, 0xf1 }, 0);
    try t.expectEqual(F80{ .sig = 0xffff_ffff_ffff_fff8, .exp = 0x3ffe }, twice.res);
    try t.expectEqual(@as(u16, 0x20), twice.sw & 0x23f);
    // A remainder that is nonzero only below the half-way bit.
    const sticky = try x87Run(.{ .sig = 0xfb58_9853_e2c8_2b0a, .exp = 0x3fff }, .{ .sig = 0xfb58_9853_e2c8_2b05, .exp = 0x3fff }, &.{ 0xd8, 0xf1 }, 0);
    try t.expectEqual(F80{ .sig = 0x8000_0000_0000_0003, .exp = 0x3fff }, sticky.res);
    try t.expectEqual(@as(u16, 0x220), sticky.sw & 0x23f);
    // A root whose high half is estimated one too high.
    const high = try x87Run(.{ .sig = 0xe5de_5b6c_af0f_25b0, .exp = 0x3fff }, one, &.{ 0xd9, 0xfa }, 0);
    try t.expectEqual(F80{ .sig = 0xab88_27e4_ffff_ffff, .exp = 0x3fff }, high.res);
    try t.expectEqual(@as(u16, 0x20), high.sw & 0x23f);
}

test "x64 x87: FSQRT, FPREM and FCOM edge results" {
    // sqrt(2) rounds to nearest at 64 bits.
    const two: F80 = .{ .sig = 1 << 63, .exp = 0x4000 };
    const sq = try x87Run(two, one, &.{ 0xd9, 0xfa }, 0);
    try t.expectEqual(F80{ .sig = 0xb504_f333_f9de_6484, .exp = 0x3fff }, sq.res);
    // 2^100 mod 3 = 1, reached through partial remainders (C2 set until
    // the last): fprem; fnstsw ax; test ah, 4; jnz back.
    const big: F80 = .{ .sig = 1 << 63, .exp = 0x3fff + 100 };
    const three: F80 = .{ .sig = 0xc000_0000_0000_0000, .exp = 0x4000 };
    const partial = try x87Run(big, three, &.{ 0xd9, 0xf8 }, 0);
    try t.expect(partial.sw & 0x400 != 0);
    // (one pass reduces the exponent by 32 + 99 mod 32 = 35 at most)
    try t.expect(partial.res.exp <= 0x4000 + 99 - 35 and partial.res.exp > 0x4000);
    const rem = try x87Run(big, three, &.{ 0xd9, 0xf8, 0xdf, 0xe0, 0xf6, 0xc4, 0x04, 0x75, 0xf7 }, 0);
    try t.expectEqual(one, rem.res);
    try t.expectEqual(@as(u16, 0), rem.sw & 0x400);
    // FPREM1 of 1.625 by 2: 1.625 - 2 = -0.375, quotient 1 (C1).
    const near = try x87Run(.{ .sig = 0xd000_0000_0000_0000, .exp = 0x3fff }, .{ .sig = 1 << 63, .exp = 0x4000 }, &.{ 0xd9, 0xf5 }, 0);
    try t.expectEqual(F80{ .sig = 0xc000_0000_0000_0000, .exp = 0xbffd }, near.res);
    try t.expectEqual(@as(u16, 0x200), near.sw & 0x4700);
    // FIST of a negative value that rounds to the most negative integer
    // fits (only #P), one that rounds past it is invalid.
    const fist32 = try x87Run(.{ .sig = (1 << 63) | 1, .exp = 0xc01e }, one, &.{ 0xdb, 0x53, 0x38 }, 0);
    try t.expectEqual(@as(u64, 0x8000_0000), fist32.mem & 0xffff_ffff);
    try t.expectEqual(@as(u16, 0x20), fist32.sw & 0x3f);
    const fist16 = try x87Run(.{ .sig = 0x8000_8000_0000_0000, .exp = 0xc00e }, one, &.{ 0xdf, 0x53, 0x38 }, 0x0f7f);
    try t.expectEqual(@as(u64, 0x8000), fist16.mem & 0xffff); // (round toward zero: -32768.5 -> -32768)
    try t.expectEqual(@as(u16, 0x20), fist16.sw & 0x3f);
    const past = try x87Run(.{ .sig = 0x8000_8000_0000_0000, .exp = 0xc00e }, one, &.{ 0xdf, 0x53, 0x38 }, 0x077f);
    try t.expectEqual(@as(u16, 0x01), past.sw & 0x3f); // (round down: -32769)
    // +0 compared with a positive denormal is below it.
    const cmp = try x87Run(.{ .sig = 0, .exp = 0 }, .{ .sig = 1, .exp = 0 }, &.{ 0xd8, 0xd1 }, 0);
    try t.expectEqual(@as(u16, 0x0100), cmp.sw & 0x4500);
}

const ctrl = @import("x64/ctrl.zig");

test "x64 REP string: huge counts yield per chunk and resume" {
    const n_pages = 40;
    const src: u64 = 0x100000;
    const dst: u64 = 0x200000;
    const len: u64 = n_pages * 4096;
    // (code, DF, element size)
    const cases = [_]struct { code: []const u8, df: bool, size: u64 }{
        .{ .code = &.{ 0xf3, 0xa4, 0xcc }, .df = false, .size = 1 }, // rep movsb (bulk)
        .{ .code = &.{ 0xf3, 0x48, 0xa5, 0xcc }, .df = false, .size = 8 }, // rep movsq
        .{ .code = &.{ 0xfd, 0xf3, 0x48, 0xa5, 0xfc, 0xcc }, .df = true, .size = 8 }, // std; rep movsq; cld
        .{ .code = &.{ 0xfd, 0xf3, 0xa4, 0xfc, 0xcc }, .df = true, .size = 1 }, // std; rep movsb; cld
    };
    for (cases) |case| for ([_]bool{ true, false }) |reference| {
        var m = try Machine.init(false);
        defer m.deinit();
        errdefer std.debug.print("code={x} reference={} rip={x} rcx={x} rsi={x} rdi={x}\n", .{ case.code, reference, m.regs.rip, m.regs.gpr[c.RCX], m.regs.gpr[c.RSI], m.regs.gpr[c.RDI] });
        m.code(0x10000, case.code);
        m.mapData(src, n_pages);
        m.mapData(dst, n_pages);
        for (0..n_pages) |p| {
            const page = m.mapPage(src + p * 4096, PTE_R);
            for (page, 0..) |*b, i| b.* = @truncate(i *% 7 +% p *% 13 +% 1);
        }
        // The destination's last page is missing at first: the copy faults
        // there (forward) or at once (backward), progress committed.
        m.unmap(dst + len - 4096);
        const count = len / case.size;
        m.regs.gpr[c.RCX] = count;
        m.regs.gpr[c.RSI] = if (case.df) src + len - case.size else src;
        m.regs.gpr[c.RDI] = if (case.df) dst + len - case.size else dst;
        m.regs.rip = 0x10000;
        // Budget 1 per call (2 for the leading STD): one chunk each.
        if (case.df) try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), m.run(reference, 1));
        const insn_pc = m.regs.rip;
        var calls: u32 = 0;
        var faults: u32 = 0;
        while (true) {
            const before = m.regs.gpr[c.RCX];
            const ev = m.run(reference, 1);
            calls += 1;
            if (ev == kw.KW_EV_FAULT) {
                faults += 1;
                try t.expectEqual(insn_pc, m.regs.rip);
                try t.expectEqual(dst + len - 4096, m.cpu.ev.addr & ~@as(u64, 0xfff));
                // The registers describe exactly the elements done.
                const done = count - m.regs.gpr[c.RCX];
                try t.expectEqual(if (case.df) src + len - case.size - done * case.size else src + done * case.size, m.regs.gpr[c.RSI]);
                _ = m.mapPage(dst + len - 4096, PTE_R | PTE_W);
                m.cpu.flushRange(dst + len - 4096, dst + len);
                continue;
            }
            try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), ev);
            if (m.regs.rip != insn_pc) break;
            const done = before - m.regs.gpr[c.RCX];
            errdefer std.debug.print("done={}\n", .{done});
            // (64 bytes a unit; the last batch may pass the limit)
            try t.expect(done > 0 and done * case.size <= 64 * ctrl.rep_chunk + 4096);
        }
        try t.expectEqual(@as(u32, 1), faults);
        try t.expect(calls >= len / (64 * ctrl.rep_chunk));
        try t.expectEqual(@as(u64, 0), m.regs.gpr[c.RCX]);
        for (0..n_pages) |p| {
            try t.expectEqualSlices(u8, m.mapPage(src + p * 4096, PTE_R), m.mapPage(dst + p * 4096, PTE_R | PTE_W));
        }
        // The work is charged to the budget, a unit per 64 bytes, through Priv.rep_charge, which the loops
        // take (it stays there when no loop takes it).
        m.regs.gpr[c.RCX] = count;
        m.regs.gpr[c.RSI] = if (case.df) src + len - case.size else src;
        m.regs.gpr[c.RDI] = if (case.df) dst + len - case.size else dst;
        m.regs.rip = 0x10000;
        const before = m.cpu.icount + m.cpu.priv.x64.rep_charge;
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), m.run(reference, 1 << 40));
        const charged = m.cpu.icount + m.cpu.priv.x64.rep_charge - before;
        try t.expect(charged >= len / 64);
    };
}

test "x64 REP string: a pending interrupt is taken between chunks" {
    for ([_]bool{ true, false }) |reference| {
        var m = try Machine.init(false);
        defer m.deinit();
        // rep stosb over 1 MiB, rep lodsb over 64 KiB, int3
        m.code(0x10000, &.{ 0xf3, 0xaa, 0xbe, 0x00, 0x00, 0x10, 0x00, 0xb9, 0x00, 0x00, 0x01, 0x00, 0xf3, 0xac, 0xcc });
        m.mapData(0x100000, 256);
        m.regs.gpr[c.RCX] = 1 << 20;
        m.regs.gpr[c.RDI] = 0x100000;
        m.regs.gpr[c.RAX] = 0x5a;
        m.regs.rip = 0x10000;
        var irq: u32 = 1;
        m.cpu.irq_pending = &irq;
        // (the entry check would stop at once: let the first chunk start)
        try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), blk: {
            irq = 0;
            break :blk m.run(reference, 1);
        });
        irq = 1;
        var stops: u32 = 0;
        while (m.regs.rip == 0x10000) : (stops += 1) {
            irq = 0;
            _ = m.run(reference, 1);
            irq = 1;
            const ev = m.run(reference, 1 << 30);
            if (m.regs.rip == 0x10000) try t.expectEqual(@as(u32, kw.KW_EV_INTERRUPT), ev);
        }
        try t.expect(stops >= 4);
        irq = 0;
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), m.run(reference, 1 << 30));
        try t.expectEqual(@as(u64, 0), m.regs.gpr[c.RCX]);
        try t.expectEqual(@as(u64, 0x110000), m.regs.gpr[c.RSI]);
        try t.expectEqual(@as(u64, 0x5a), m.regs.gpr[c.RAX] & 0xff);
        try t.expectEqual(@as(u8, 0x5a), m.mapPage(0x1ff000, PTE_R)[4095]);
    }
}

test "x64 REP string: LODS, SCAS and CMPS batches match the per-element model" {
    // Forward REP LODS/SCAS/CMPS run on host memory a page at a time
    // (ctrl.repScanBatch). Against a per-element model: random buffers over
    // three pages, every element size, REPE and REPNE, random alignment and
    // count, an end condition anywhere (or none), and a missing page.
    const alu = @import("x64/alu.zig");
    var prng = std.Random.DefaultPrng.init(0x5ca9);
    const rnd = prng.random();
    const src: u64 = 0x100000;
    const dst: u64 = 0x200000;
    for (0..600) |iter| {
        const kind = rnd.uintLessThan(u8, 3); // lods, scas, cmps
        const lg = rnd.uintLessThan(u6, 4);
        const step: u64 = @as(u64, 1) << lg;
        const repz = rnd.boolean();
        const reference = rnd.boolean();
        const missing: ?u64 = if (rnd.uintLessThan(u8, 4) == 0) rnd.uintLessThan(u64, 3) else null;
        var code: [6]u8 = undefined;
        var n: usize = 0;
        code[n] = if (repz) 0xf3 else 0xf2;
        n += 1;
        if (lg == 1) {
            code[n] = 0x66;
            n += 1;
        }
        if (lg == 3) {
            code[n] = 0x48;
            n += 1;
        }
        code[n] = @as(u8, switch (kind) {
            0 => 0xac,
            1 => 0xae,
            else => 0xa6,
        }) + @intFromBool(lg != 0);
        code[n + 1] = 0xcc;
        n += 2;
        var m = try Machine.init(false);
        defer m.deinit();
        errdefer std.debug.print("iter={} kind={} step={} repz={} reference={} missing={?} rcx={x} rsi={x} rdi={x}\n", .{ iter, kind, step, repz, reference, missing, m.regs.gpr[c.RCX], m.regs.gpr[c.RSI], m.regs.gpr[c.RDI] });
        m.code(0x10000, code[0..n]);
        var bytes: [2][3 * 4096]u8 = undefined;
        const fill = rnd.int(u8);
        @memset(&bytes[0], fill);
        if (rnd.boolean()) rnd.bytes(bytes[0][rnd.uintLessThan(usize, 3 * 4096)..][0..1]);
        bytes[1] = bytes[0];
        for (0..rnd.uintLessThan(usize, 3)) |_| bytes[1][rnd.uintLessThan(usize, 3 * 4096)] ^= 0x10;
        for (0..3) |p| {
            @memcpy(m.mapPage(src + p * 4096, PTE_R | PTE_W), bytes[0][p * 4096 ..][0..4096]);
            @memcpy(m.mapPage(dst + p * 4096, PTE_R | PTE_W), bytes[1][p * 4096 ..][0..4096]);
        }
        const so = rnd.uintLessThan(u64, 64);
        const do_ = rnd.uintLessThan(u64, 64);
        const count = rnd.uintLessThan(u64, (3 * 4096 - 64) / step);
        const acc: u64 = @as(u64, fill) * 0x0101_0101_0101_0101;
        // The model, element by element.
        var mr: c.Regs = .{};
        mr.gpr[c.RAX] = if (rnd.boolean()) acc else acc ^ 1;
        mr.gpr[c.RCX] = count;
        mr.gpr[c.RSI] = src + so;
        mr.gpr[c.RDI] = dst + do_;
        mr.rflags = 0x202;
        m.regs = mr;
        m.regs.rip = 0x10000;
        const mask: u64 = if (step == 8) ~@as(u64, 0) else (@as(u64, 1) << @intCast(step * 8)) - 1;
        var faulted = false;
        while (mr.gpr[c.RCX] > 0) {
            const sa = mr.gpr[c.RSI] - src;
            const da = mr.gpr[c.RDI] - dst;
            if (missing) |p| {
                const hit = (kind != 1 and (sa + step - 1) / 4096 >= p and sa / 4096 <= p) or (kind != 0 and (da + step - 1) / 4096 >= p and da / 4096 <= p);
                if (hit) {
                    faulted = true;
                    break;
                }
            }
            const sv = std.mem.readInt(u64, bytes[0][@intCast(sa)..][0..8], .little) & mask;
            const dv = std.mem.readInt(u64, bytes[1][@intCast(da)..][0..8], .little) & mask;
            const size: u8 = @intCast(step * 8);
            switch (kind) {
                0 => c.setGpr(&mr, c.RAX, size, false, sv),
                1 => _ = alu.subWithBorrow(&mr, mr.gpr[c.RAX] & mask, dv, 0, size),
                else => _ = alu.subWithBorrow(&mr, sv, dv, 0, size),
            }
            if (kind != 1) mr.gpr[c.RSI] += step;
            if (kind != 0) mr.gpr[c.RDI] += step;
            mr.gpr[c.RCX] -= 1;
            if (kind != 0 and ((mr.rflags & c.ZF != 0) != repz)) break;
        }
        if (missing) |p| {
            m.unmap(src + p * 4096);
            m.unmap(dst + p * 4096);
        }
        var ev: u32 = undefined;
        var calls: u32 = 0;
        while (true) : (calls += 1) {
            const before = m.regs.gpr[c.RCX];
            ev = m.run(reference, 1);
            if (ev != kw.KW_EV_BUDGET or m.regs.rip != 0x10000) break;
            // One call does at most a chunk (a batch may end a page past it).
            const done_bytes = (before - m.regs.gpr[c.RCX]) * step;
            try t.expect(done_bytes > 0 and done_bytes <= @as(u64, if (kind == 0) 64 else 16) * ctrl.rep_chunk + 4096);
        }
        try t.expectEqual(@as(u32, if (faulted) kw.KW_EV_FAULT else kw.KW_EV_BUDGET), ev);
        try t.expectEqual(mr.gpr[c.RCX], m.regs.gpr[c.RCX]);
        try t.expectEqual(mr.gpr[c.RSI], m.regs.gpr[c.RSI]);
        try t.expectEqual(mr.gpr[c.RDI], m.regs.gpr[c.RDI]);
        try t.expectEqual(mr.gpr[c.RAX], m.regs.gpr[c.RAX]);
        try t.expectEqual(mr.rflags & 0x8d5, m.regs.rflags & 0x8d5);
        if (!faulted) try t.expectEqual(@as(u64, 0x10000 + n - 1), m.regs.rip);
    }
}

/// Runs `code` once at 0x10000 (64-bit) with RAX = `rax`, a writable page
/// at 0x20000, a read-only one at 0x30000 and nothing at 0x40000; returns
/// the event.
fn runOnce(code: []const u8, rax: u64, reference: bool, m: *Machine) u32 {
    m.code(0x10000, code);
    _ = m.mapPage(0x20000, PTE_R | PTE_W);
    _ = m.mapPage(0x30000, PTE_R);
    m.regs.rip = 0x10000;
    m.regs.gpr[c.RAX] = rax;
    return m.run(reference, 1);
}

test "x64 SSE: misaligned legacy m128 operands raise #GP before #PF" {
    const Case = struct { code: []const u8, rax: u64, ev: u32 };
    const cases = [_]Case{
        .{ .code = &.{ 0x66, 0x0f, 0xfe, 0x00 }, .rax = 0x20008, .ev = kw.KW_EV_GPF }, // paddd xmm0, [rax]
        .{ .code = &.{ 0x66, 0x0f, 0xfe, 0x00 }, .rax = 0x40008, .ev = kw.KW_EV_GPF }, // (unmapped too)
        .{ .code = &.{ 0x66, 0x0f, 0xfe, 0x00 }, .rax = 0x40000, .ev = kw.KW_EV_FAULT },
        .{ .code = &.{ 0x66, 0x0f, 0xfe, 0x00 }, .rax = 0x20010, .ev = kw.KW_EV_BUDGET },
        .{ .code = &.{ 0x0f, 0x58, 0x00 }, .rax = 0x20004, .ev = kw.KW_EV_GPF }, // addps
        .{ .code = &.{ 0xf3, 0x0f, 0x58, 0x00 }, .rax = 0x20004, .ev = kw.KW_EV_BUDGET }, // addss (m32)
        .{ .code = &.{ 0x0f, 0x10, 0x00 }, .rax = 0x20004, .ev = kw.KW_EV_BUDGET }, // movups
        .{ .code = &.{ 0xf3, 0x0f, 0x6f, 0x00 }, .rax = 0x20004, .ev = kw.KW_EV_BUDGET }, // movdqu
        .{ .code = &.{ 0xf2, 0x0f, 0xf0, 0x00 }, .rax = 0x20004, .ev = kw.KW_EV_BUDGET }, // lddqu
        .{ .code = &.{ 0x0f, 0x5a, 0x00 }, .rax = 0x20004, .ev = kw.KW_EV_BUDGET }, // cvtps2pd (m64)
        .{ .code = &.{ 0x66, 0x0f, 0x38, 0x00, 0x00 }, .rax = 0x20004, .ev = kw.KW_EV_GPF }, // pshufb
        .{ .code = &.{ 0x66, 0x0f, 0x38, 0x20, 0x00 }, .rax = 0x20004, .ev = kw.KW_EV_BUDGET }, // pmovsxbw (m64)
        .{ .code = &.{ 0xc5, 0xf9, 0xfe, 0x00 }, .rax = 0x20004, .ev = kw.KW_EV_BUDGET }, // vpaddd (VEX)
        .{ .code = &.{ 0x66, 0x0f, 0x38, 0x2a, 0x00 }, .rax = 0x20004, .ev = kw.KW_EV_GPF }, // movntdqa
        .{ .code = &.{ 0xc4, 0xe2, 0x79, 0x2a, 0x00 }, .rax = 0x20004, .ev = kw.KW_EV_GPF }, // vmovntdqa
        .{ .code = &.{ 0x0f, 0x38, 0xf6, 0x00 }, .rax = 0x40000, .ev = kw.KW_EV_ILLEGAL }, // ADCX without 66: #UD, not #PF
    };
    for (cases) |case| for ([_]bool{ true, false }) |reference| {
        errdefer std.debug.print("code={x} rax={x} reference={}\n", .{ case.code, case.rax, reference });
        var m = try Machine.init(false);
        defer m.deinit();
        try t.expectEqual(case.ev, runOnce(case.code, case.rax, reference, &m));
    };
}

test "x64 SSE: every legacy m128 form that needs alignment checks it" {
    // The forms of sse_avx.legacyNeedsAlignment, each with a misaligned
    // operand on a mapped page: #GP (or #UD for an encoding the CPU does not
    // have), never a completed access, whichever path reads the operand.
    const Row = struct { map: u8, lo: u8, hi: u8, pps: []const u2 };
    const rows = [_]Row{
        .{ .map = 0, .lo = 0x14, .hi = 0x15, .pps = &.{ 0, 1 } },
        .{ .map = 0, .lo = 0x51, .hi = 0x59, .pps = &.{ 0, 1 } },
        .{ .map = 0, .lo = 0x5c, .hi = 0x5f, .pps = &.{ 0, 1 } },
        .{ .map = 0, .lo = 0xc2, .hi = 0xc2, .pps = &.{ 0, 1 } },
        .{ .map = 0, .lo = 0xc6, .hi = 0xc6, .pps = &.{ 0, 1 } },
        .{ .map = 0, .lo = 0x12, .hi = 0x12, .pps = &.{2} },
        .{ .map = 0, .lo = 0x16, .hi = 0x16, .pps = &.{2} },
        .{ .map = 0, .lo = 0x5a, .hi = 0x5a, .pps = &.{1} },
        .{ .map = 0, .lo = 0x5b, .hi = 0x5b, .pps = &.{ 0, 1, 2 } },
        .{ .map = 0, .lo = 0x60, .hi = 0x6d, .pps = &.{1} },
        .{ .map = 0, .lo = 0x74, .hi = 0x76, .pps = &.{1} },
        .{ .map = 0, .lo = 0xd1, .hi = 0xd5, .pps = &.{1} },
        .{ .map = 0, .lo = 0xd8, .hi = 0xdf, .pps = &.{1} },
        .{ .map = 0, .lo = 0xe0, .hi = 0xe5, .pps = &.{1} },
        .{ .map = 0, .lo = 0xe8, .hi = 0xef, .pps = &.{1} },
        .{ .map = 0, .lo = 0xf1, .hi = 0xf6, .pps = &.{1} },
        .{ .map = 0, .lo = 0xf8, .hi = 0xfe, .pps = &.{1} },
        .{ .map = 0, .lo = 0x70, .hi = 0x70, .pps = &.{ 1, 2, 3 } },
        .{ .map = 0, .lo = 0x7c, .hi = 0x7d, .pps = &.{ 1, 3 } },
        .{ .map = 0, .lo = 0xd0, .hi = 0xd0, .pps = &.{ 1, 3 } },
        .{ .map = 0, .lo = 0xe6, .hi = 0xe6, .pps = &.{ 1, 3 } },
        .{ .map = 1, .lo = 0x00, .hi = 0x0b, .pps = &.{1} },
        .{ .map = 1, .lo = 0x10, .hi = 0x10, .pps = &.{1} },
        .{ .map = 1, .lo = 0x14, .hi = 0x15, .pps = &.{1} },
        .{ .map = 1, .lo = 0x17, .hi = 0x17, .pps = &.{1} },
        .{ .map = 1, .lo = 0x1c, .hi = 0x1e, .pps = &.{1} },
        .{ .map = 1, .lo = 0x28, .hi = 0x29, .pps = &.{1} },
        .{ .map = 1, .lo = 0x2b, .hi = 0x2b, .pps = &.{1} },
        .{ .map = 1, .lo = 0x37, .hi = 0x41, .pps = &.{1} },
        .{ .map = 1, .lo = 0xdb, .hi = 0xdf, .pps = &.{1} },
        .{ .map = 1, .lo = 0xc8, .hi = 0xcd, .pps = &.{0} },
        .{ .map = 2, .lo = 0x08, .hi = 0x09, .pps = &.{1} },
        .{ .map = 2, .lo = 0x0c, .hi = 0x0f, .pps = &.{1} },
        .{ .map = 2, .lo = 0x40, .hi = 0x42, .pps = &.{1} },
        .{ .map = 2, .lo = 0x44, .hi = 0x44, .pps = &.{1} },
        .{ .map = 2, .lo = 0xdf, .hi = 0xdf, .pps = &.{1} },
        .{ .map = 2, .lo = 0xcc, .hi = 0xcc, .pps = &.{0} },
    };
    var checked: u32 = 0;
    for (rows) |row| for (row.pps) |pp| for (row.lo..@as(usize, row.hi) + 1) |op| for ([_]bool{ true, false }) |reference| {
        var code: [8]u8 = undefined;
        var n: usize = 0;
        if (pp != 0) {
            code[n] = ([_]u8{ 0, 0x66, 0xf3, 0xf2 })[pp];
            n += 1;
        }
        code[n] = 0x0f;
        n += 1;
        if (row.map != 0) {
            code[n] = if (row.map == 1) 0x38 else 0x3a;
            n += 1;
        }
        code[n] = @intCast(op);
        code[n + 1] = 0x08; // xmm1, [rax]
        n += 2;
        if (row.map == 2 or (row.map == 0 and (op == 0x70 or op == 0xc2 or op == 0xc6))) {
            code[n] = 0;
            n += 1;
        }
        errdefer std.debug.print("code={x} reference={}\n", .{ code[0..n], reference });
        var m = try Machine.init(false);
        defer m.deinit();
        const ev = runOnce(code[0..n], 0x20004, reference, &m);
        try t.expect(ev == kw.KW_EV_GPF or ev == kw.KW_EV_ILLEGAL);
        checked += @intFromBool(ev == kw.KW_EV_GPF);
    };
    try t.expect(checked > 300);
}

test "x64 encodings: reserved prefixes and opcodes are #UD as on the host" {
    // The forms up to the valid ones at the end were run on an i7-10700K
    // (SIGILL or none), which has CLFLUSHOPT and no CLWB, PTWRITE, WAITPKG,
    // RTM or HLE, as CPUID here reports (CLFLUSHOPT is not reported but
    // runs as CLFLUSH). Operand: [rax] or xmm1, xmm0.
    const Case = struct { code: []const u8, ud: bool };
    const cases = [_]Case{
        .{ .code = &.{ 0x66, 0x0f, 0xae, 0x30 }, .ud = true }, // clwb
        .{ .code = &.{ 0x66, 0x0f, 0xae, 0x38 }, .ud = false }, // clflushopt
        .{ .code = &.{ 0x0f, 0xae, 0x38 }, .ud = false }, // clflush
        .{ .code = &.{ 0xf3, 0x0f, 0xae, 0x20 }, .ud = true }, // ptwrite
        .{ .code = &.{ 0xf3, 0x0f, 0xae, 0x30 }, .ud = true },
        .{ .code = &.{ 0xf3, 0x0f, 0xae, 0x38 }, .ud = true },
        .{ .code = &.{ 0xf2, 0x0f, 0xae, 0x00 }, .ud = true }, // f2 fxsave
        .{ .code = &.{ 0x66, 0x0f, 0xae, 0x00 }, .ud = true }, // 66 fxsave
        .{ .code = &.{ 0x66, 0x0f, 0xae, 0x18 }, .ud = true }, // 66 stmxcsr
        .{ .code = &.{ 0xf3, 0x0f, 0xae, 0x18 }, .ud = true },
        .{ .code = &.{ 0xf2, 0x0f, 0xae, 0x38 }, .ud = true }, // f2 clflush
        .{ .code = &.{ 0x66, 0x0f, 0xae, 0xe8 }, .ud = true }, // 66 lfence
        .{ .code = &.{ 0xf3, 0x0f, 0xae, 0xe8 }, .ud = true },
        .{ .code = &.{ 0xf2, 0x0f, 0xae, 0xe8 }, .ud = true },
        .{ .code = &.{ 0x66, 0x0f, 0xae, 0xf0 }, .ud = true }, // tpause
        .{ .code = &.{ 0xf3, 0x0f, 0xae, 0xf0 }, .ud = true }, // umonitor
        .{ .code = &.{ 0xf2, 0x0f, 0xae, 0xf0 }, .ud = true }, // umwait
        .{ .code = &.{ 0x66, 0x0f, 0xae, 0xf8 }, .ud = true },
        .{ .code = &.{ 0xf3, 0x0f, 0xae, 0xf8 }, .ud = true },
        .{ .code = &.{ 0xf2, 0x0f, 0xae, 0xf8 }, .ud = true },
        .{ .code = &.{ 0x0f, 0xae, 0xe9 }, .ud = false }, // lfence
        .{ .code = &.{ 0x0f, 0xae, 0xf1 }, .ud = false }, // mfence
        .{ .code = &.{ 0x0f, 0xae, 0xff }, .ud = false }, // sfence
        .{ .code = &.{ 0x0f, 0x01, 0xd6 }, .ud = true }, // xtest
        .{ .code = &.{ 0xf3, 0x0f, 0xfe, 0xc1 }, .ud = true }, // f3 paddd
        .{ .code = &.{ 0xf2, 0x0f, 0xfe, 0xc1 }, .ud = true },
        .{ .code = &.{ 0xf3, 0x0f, 0xf8, 0xc1 }, .ud = true },
        .{ .code = &.{ 0xf2, 0x0f, 0xd5, 0xc1 }, .ud = true },
        .{ .code = &.{ 0x0f, 0x38, 0x10, 0xc1 }, .ud = true }, // pblendvb without 66
        .{ .code = &.{ 0x0f, 0x38, 0x17, 0xc1 }, .ud = true }, // ptest without 66
        .{ .code = &.{ 0xf3, 0x0f, 0x38, 0x10, 0xc1 }, .ud = true },
        .{ .code = &.{ 0xf3, 0x0f, 0x54, 0xc1 }, .ud = true }, // f3 andps
        .{ .code = &.{ 0xf3, 0x0f, 0x55, 0xc1 }, .ud = true },
        .{ .code = &.{ 0xf3, 0x0f, 0x56, 0xc1 }, .ud = true },
        .{ .code = &.{ 0xf3, 0x0f, 0x57, 0xc1 }, .ud = true },
        .{ .code = &.{ 0xf2, 0x0f, 0x54, 0xc1 }, .ud = true },
        .{ .code = &.{ 0xf2, 0x0f, 0x57, 0xc1 }, .ud = true },
        .{ .code = &.{ 0x66, 0xf3, 0x0f, 0x54, 0xc1 }, .ud = true },
        .{ .code = &.{ 0xc4, 0xe2, 0x79, 0x10, 0xc1 }, .ud = true }, // VEX.66.0F38 10
        .{ .code = &.{ 0xc4, 0xe2, 0x79, 0x11, 0xc1 }, .ud = true },
        .{ .code = &.{ 0xc4, 0xe2, 0x79, 0x12, 0xc1 }, .ud = true },
        .{ .code = &.{ 0xc4, 0xe2, 0x79, 0x14, 0xc1 }, .ud = true },
        .{ .code = &.{ 0xc4, 0xe2, 0x79, 0x15, 0xc1 }, .ud = true },
        .{ .code = &.{ 0xc5, 0xe3, 0xf7, 0xcc }, .ud = true }, // VEX.F2.0F F7 (found by the fault fuzzer)
        .{ .code = &.{ 0x66, 0x0f, 0xc7, 0x20 }, .ud = true }, // 66 xsavec
        .{ .code = &.{ 0xf3, 0x0f, 0xc7, 0x20 }, .ud = true },
        .{ .code = &.{ 0xf2, 0x0f, 0xc7, 0x20 }, .ud = true },
        .{ .code = &.{ 0xf3, 0x0f, 0x74, 0xc1 }, .ud = true },
        .{ .code = &.{ 0xf2, 0x0f, 0xf5, 0xc1 }, .ud = true },
        .{ .code = &.{ 0xf3, 0x0f, 0x60, 0xc1 }, .ud = true },
        .{ .code = &.{ 0xf3, 0x0f, 0x38, 0x00, 0xc1 }, .ud = true }, // f3 pshufb
        .{ .code = &.{ 0xf2, 0x0f, 0x38, 0x00, 0xc1 }, .ud = true },
        .{ .code = &.{ 0xf3, 0x0f, 0x38, 0x20, 0xc1 }, .ud = true },
        .{ .code = &.{ 0x0f, 0x38, 0x20, 0xc1 }, .ud = true }, // pmovsxbw without 66
        .{ .code = &.{ 0x0f, 0x38, 0x28, 0xc1 }, .ud = true }, // pmuldq without 66
        // Valid forms next to them still run.
        .{ .code = &.{ 0x66, 0x0f, 0xfe, 0xc1 }, .ud = false }, // paddd
        .{ .code = &.{ 0x0f, 0xfe, 0xc1 }, .ud = false }, // paddd mm
        .{ .code = &.{ 0x66, 0x0f, 0x38, 0x10, 0xc1 }, .ud = false }, // pblendvb
        .{ .code = &.{ 0x0f, 0x38, 0x00, 0xc1 }, .ud = false }, // pshufb mm
        .{ .code = &.{ 0x0f, 0x54, 0xc1 }, .ud = false }, // andps
        .{ .code = &.{ 0xf3, 0x0f, 0x6f, 0xc1 }, .ud = false }, // movdqu
        .{ .code = &.{ 0xf3, 0x0f, 0x7e, 0xc1 }, .ud = false }, // movq
        .{ .code = &.{ 0xf2, 0x0f, 0x70, 0xc1, 0x1b }, .ud = false }, // pshuflw
        .{ .code = &.{ 0xc4, 0xe2, 0x79, 0x00, 0xc1 }, .ud = false }, // vpshufb
        .{ .code = &.{ 0xc4, 0xe2, 0x79, 0x17, 0xc1 }, .ud = false }, // vptest
        .{ .code = &.{ 0xc4, 0xe2, 0x71, 0x98, 0xc2 }, .ud = false }, // vfmadd132ps
        .{ .code = &.{ 0x66, 0x0f, 0x3a, 0x0f, 0xc1, 0x04 }, .ud = false }, // palignr
        .{ .code = &.{ 0x0f, 0x3a, 0x0f, 0xc1, 0x04 }, .ud = false }, // palignr mm
        .{ .code = &.{ 0x0f, 0x3a, 0x0e, 0xc1, 0x04 }, .ud = true }, // pblendw without 66
    };
    for (cases) |case| for ([_]bool{ true, false }) |reference| {
        errdefer std.debug.print("code={x} reference={}\n", .{ case.code, reference });
        var m = try Machine.init(false);
        defer m.deinit();
        try t.expectEqual(@as(u32, if (case.ud) kw.KW_EV_ILLEGAL else kw.KW_EV_BUDGET), runOnce(case.code, 0x20040, reference, &m));
    };
}

test "x64 SSE: a 16- or 32-byte store into a missing page writes nothing" {
    // The access may end one byte into the next page, past its last
    // 8-byte half: both pages are checked before the first store.
    const Case = struct { code: []const u8, width: u64 };
    const cases = [_]Case{
        .{ .code = &.{ 0x0f, 0x11, 0x02 }, .width = 16 }, // movups [rdx], xmm0
        .{ .code = &.{ 0xf3, 0x0f, 0x7f, 0x02 }, .width = 16 }, // movdqu [rdx], xmm0
        .{ .code = &.{ 0xc5, 0xfe, 0x7f, 0x02 }, .width = 32 }, // vmovdqu [rdx], ymm0
        .{ .code = &.{ 0x66, 0x0f, 0xf7, 0xc1 }, .width = 16 }, // maskmovdqu xmm0, xmm1 ([rdi])
        .{ .code = &.{ 0xc5, 0xf9, 0xf7, 0xc1 }, .width = 16 }, // vmaskmovdqu
        .{ .code = &.{ 0x0f, 0xf7, 0xc1 }, .width = 8 }, // maskmovq mm0, mm1
    };
    for (cases) |case| for (1..case.width) |into| for ([_]bool{ true, false }) |reference| {
        errdefer std.debug.print("code={x} into={} reference={}\n", .{ case.code, into, reference });
        var m = try Machine.init(false);
        defer m.deinit();
        m.code(0x10000, case.code);
        const page = m.mapPage(0x2c000, PTE_R | PTE_W);
        @memset(page, 0x11);
        m.regs.rip = 0x10000;
        m.regs.gpr[c.RDX] = 0x2d000 - (case.width - into);
        m.regs.gpr[c.RDI] = m.regs.gpr[c.RDX];
        m.regs.ymm[0] = .{ ~@as(u64, 0), ~@as(u64, 0), ~@as(u64, 0), ~@as(u64, 0) };
        m.regs.ymm[1] = m.regs.ymm[0];
        // (all of mm0 and mm1 ones as well: the mask selects every byte)
        m.regs.st[0].sig = ~@as(u64, 0);
        m.regs.st[1].sig = ~@as(u64, 0);
        try t.expectEqual(@as(u32, kw.KW_EV_FAULT), m.run(reference, 1));
        try t.expectEqual(@as(u64, 0x2d000), m.cpu.ev.addr & ~@as(u64, 0xfff));
        for (page) |b| try t.expectEqual(@as(u8, 0x11), b);
    };
}

test "x64 XSAVE: a save area reaching a missing page writes nothing" {
    const codes = [_][]const u8{
        &.{ 0x0f, 0xae, 0x23 }, // xsave [rbx]
        &.{ 0x0f, 0xc7, 0x23 }, // xsavec [rbx]
        &.{ 0x0f, 0xae, 0x03 }, // fxsave [rbx]
    };
    for (codes) |code| for ([_]u64{ 0x2d000 - 576, 0x2d000 - 512, 0x2d000 - 64 }) |va| for ([_]bool{ true, false }) |reference| {
        // (an FXSAVE area is 512 bytes, an XSAVE one with AVX 832)
        if (va + @as(u64, if (code[2] == 0x03) 512 else 832) <= 0x2d000) continue;
        errdefer std.debug.print("code={x} va={x} reference={}\n", .{ code, va, reference });
        var m = try Machine.init(false);
        defer m.deinit();
        m.code(0x10000, code);
        const page = m.mapPage(0x2c000, PTE_R | PTE_W);
        @memset(page, 0);
        m.regs.rip = 0x10000;
        m.regs.gpr[c.RBX] = va;
        m.regs.gpr[c.RAX] = 7; // EDX:EAX: x87, SSE, AVX
        m.regs.gpr[c.RDX] = 0;
        try t.expectEqual(@as(u32, kw.KW_EV_FAULT), m.run(reference, 1));
        try t.expectEqual(@as(u64, 0x2d000), m.cpu.ev.addr & ~@as(u64, 0xfff));
        for (page) |b| try t.expectEqual(@as(u8, 0), b);
    };
}

test "x64 RMW: a page fault on a read-modify-write operand is a write fault" {
    // As on hardware (checked on an i7-10700K through the page-fault error
    // code of SIGSEGV): the read of a read-modify-write operand checks the
    // page for writing, on a page that is not present and on a read-only
    // one alike, even when nothing changes (a shift by 0, a failing
    // CMPXCHG). Plain reads report a read.
    const Case = struct { code: []const u8, rmw: bool };
    const cases = [_]Case{
        .{ .code = &.{ 0x01, 0x08 }, .rmw = true }, // add [rax], ecx
        .{ .code = &.{ 0x83, 0x10, 0x01 }, .rmw = true }, // adc dword [rax], 1
        .{ .code = &.{ 0xff, 0x00 }, .rmw = true }, // inc dword [rax]
        .{ .code = &.{ 0xfe, 0x08 }, .rmw = true }, // dec byte [rax]
        .{ .code = &.{ 0xf7, 0x18 }, .rmw = true }, // neg dword [rax]
        .{ .code = &.{ 0xf7, 0x10 }, .rmw = true }, // not dword [rax]
        .{ .code = &.{ 0xd3, 0x20 }, .rmw = true }, // shl dword [rax], cl (cl = 0)
        .{ .code = &.{ 0x0f, 0xa4, 0x08, 0x01 }, .rmw = true }, // shld [rax], ecx, 1
        .{ .code = &.{ 0x0f, 0xba, 0x28, 0x01 }, .rmw = true }, // bts dword [rax], 1
        .{ .code = &.{ 0x0f, 0xc1, 0x08 }, .rmw = true }, // xadd [rax], ecx
        .{ .code = &.{ 0x0f, 0xb1, 0x08 }, .rmw = true }, // cmpxchg [rax], ecx (fails)
        .{ .code = &.{ 0x87, 0x08 }, .rmw = true }, // xchg [rax], ecx
        .{ .code = &.{ 0x0f, 0xc7, 0x08 }, .rmw = true }, // cmpxchg8b [rax] (fails)
        .{ .code = &.{ 0x39, 0x08 }, .rmw = false }, // cmp [rax], ecx
        .{ .code = &.{ 0x0f, 0xba, 0x20, 0x01 }, .rmw = false }, // bt dword [rax], 1
        .{ .code = &.{ 0xff, 0x30 }, .rmw = false }, // push qword [rax]
    };
    for (cases) |case| for ([_]u64{ 0x40000, 0x30000 }) |addr| {
        // (the decoded tier's own ops for these are checked by the JIT tests)
        errdefer std.debug.print("code={x} addr={x}\n", .{ case.code, addr });
        var m = try Machine.init(false);
        defer m.deinit();
        m.stack(0x60000);
        m.regs.gpr[c.RCX] = 0;
        const ev = runOnce(case.code, addr, true, &m);
        if (!case.rmw and addr == 0x30000) {
            try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), ev);
            continue;
        }
        try t.expectEqual(@as(u32, kw.KW_EV_FAULT), ev);
        try t.expectEqual(addr, m.cpu.ev.addr);
        try t.expectEqual(@as(u32, if (case.rmw) kw.KW_ACCESS_WRITE else kw.KW_ACCESS_READ), m.cpu.ev.access);
        try t.expectEqual(@as(u64, 0x10000), m.regs.rip);
    };
}

test "x64 CMPXCHG16B: a locked write of all 16 bytes" {
    // lock cmpxchg16b [rdi]
    const code = [_]u8{ 0xf0, 0x48, 0x0f, 0xc7, 0x0f };
    for ([_]bool{ true, false }) |reference| {
        var m = try Machine.init(false);
        defer m.deinit();
        m.regs.gpr[c.RDI] = 0x30010;
        // A failing compare still needs write access (read-only page).
        try t.expectEqual(@as(u32, kw.KW_EV_FAULT), runOnce(&code, 0, reference, &m));
        try t.expectEqual(@as(u32, kw.KW_ACCESS_WRITE), m.cpu.ev.access);
        const page = m.mapPage(0x20000, PTE_R | PTE_W);
        std.mem.writeInt(u64, page[16..24], 5, .little);
        std.mem.writeInt(u64, page[24..32], 6, .little);
        m.regs.gpr[c.RDI] = 0x20010;
        m.regs.gpr[c.RDX] = 6;
        m.regs.gpr[c.RBX] = 7;
        m.regs.gpr[c.RCX] = 8;
        try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), runOnce(&code, 5, reference, &m));
        try t.expect(m.regs.rflags & c.ZF != 0);
        try t.expectEqual(@as(u64, 7), std.mem.readInt(u64, page[16..24], .little));
        try t.expectEqual(@as(u64, 8), std.mem.readInt(u64, page[24..32], .little));
        try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), runOnce(&code, 5, reference, &m));
        try t.expect(m.regs.rflags & c.ZF == 0);
        try t.expectEqual(@as(u64, 7), m.regs.gpr[c.RAX]);
        try t.expectEqual(@as(u64, 8), m.regs.gpr[c.RDX]);
    }
}

// Random instructions through the reference loop and the decoded tier with
// Zig's safety checks on (the kernel's ReleaseFast build has none, so any
// panic here is undefined behaviour a guest can reach there). The options
// x64_fuzz (iterations, default 20000) and x64_fuzz_seed come from
// kwemu_options when the build defines them.
const options = @import("kwemu_options");

const fuzz = struct {
    var bytes: [16]u8 = @splat(0);
    var iter: u64 = 0;
    var seed: u64 = 0;
    var compat: bool = false;
    var tier: bool = false;

    const code_va: u64 = 0x40_0000;
    const data_va: u64 = 0x1000_0000;
    const data_pages: u64 = 32;
    const ro_va: u64 = 0x2000_0000;
    const prefixes = [_]u8{ 0x26, 0x2e, 0x36, 0x3e, 0x64, 0x65, 0x66, 0x67, 0xf0, 0xf2, 0xf3 };

    fn ptrish(rnd: std.Random) u64 {
        return switch (rnd.uintLessThan(u8, 10)) {
            0...4 => data_va + rnd.uintLessThan(u64, data_pages * 4096),
            5 => rnd.int(u64),
            6 => rnd.uintLessThan(u64, 64),
            7 => 0 -% rnd.uintLessThan(u64, 64),
            8 => @as(u64, 1) << rnd.int(u6),
            else => rnd.int(u32),
        };
    }

    fn randomRegs(rnd: std.Random, is_compat: bool) c.Regs {
        var r: c.Regs = .{};
        if (is_compat) {
            r.is_compat = 1;
            r.cs = 0x23;
            r.ss = 0x2b;
            r.ds = 0x2b;
            r.es = 0x2b;
            r.seg_attr = .{ 0x00cf_f300, 0x00cf_fb00, 0x00cf_f300, 0x00cf_f300, 0x00cf_f300, 0x00cf_f300 };
            if (rnd.boolean()) {
                r.seg_base[rnd.uintLessThan(usize, 4)] = rnd.int(u32);
                r.seg_limit[rnd.uintLessThan(usize, 6)] = rnd.int(u32);
                r.seg_attr[rnd.uintLessThan(usize, 6)] = rnd.int(u32);
            }
        }
        for (&r.gpr) |*g| g.* = ptrish(rnd);
        if (is_compat) for (&r.gpr) |*g| {
            if (rnd.boolean()) g.* &= 0xffff_ffff;
        };
        r.gpr[c.RSP] = data_va + 16 * 4096 + rnd.uintLessThan(u64, 64) * 8;
        if (rnd.uintLessThan(u8, 8) == 0) r.gpr[c.RSP] = ptrish(rnd);
        r.rflags = 0x202 | (rnd.int(u64) & (if (rnd.uintLessThan(u8, 4) == 0) @as(u64, 0x4_4ed5) else 0x8d5));
        r.mxcsr = if (rnd.boolean()) 0x1f80 else rnd.int(u16);
        if (rnd.boolean()) {
            r.fpu_cw = rnd.int(u16);
            r.fpu_sw = rnd.int(u16);
            r.fpu_tw = rnd.int(u16);
            for (&r.st) |*st| {
                st.sig = rnd.int(u64);
                st.exp = rnd.int(u16);
                switch (rnd.uintLessThan(u8, 12)) {
                    0 => st.sig = 0,
                    1 => st.sig = 0x8000_0000_0000_0000,
                    2 => st.sig = 0xc000_0000_0000_0000,
                    3 => st.exp = 0,
                    4 => st.exp = 0x7fff | (st.exp & 0x8000),
                    5 => st.sig >>= rnd.int(u6),
                    6 => st.exp = 0x3fff + rnd.uintLessThan(u16, 80),
                    7 => st.sig |= 0x8000_0000_0000_0000,
                    else => {},
                }
            }
        }
        for (&r.ymm) |*y| for (y) |*w| {
            w.* = switch (rnd.uintLessThan(u8, 14)) {
                0 => 0x7ff8_0000_0000_0000,
                1 => 0x7ff0_0000_0000_0001,
                2 => 0x7f80_0001_7fc0_0000,
                3 => 0x8000_0000_8000_0000,
                4 => 0x0000_0001_0000_0001,
                5 => 0x7ff0_0000_0000_0000,
                6 => 0x4f00_0000_cf00_0000,
                7 => 0x43e0_0000_0000_0000,
                8 => 0xffff_ffff_ffff_ffff,
                9 => 0,
                10, 11 => rnd.int(u64),
                else => ptrish(rnd),
            };
        };
        r.fs_base = ptrish(rnd);
        r.gs_base = ptrish(rnd);
        r.xcr0 = switch (rnd.uintLessThan(u8, 8)) {
            0 => 3,
            1 => 1,
            else => 7,
        };
        for (0..3) |i| {
            r.tls_flags[i] = rnd.int(u32);
            r.tls_base[i] = rnd.int(u32);
            r.tls_limit[i] = rnd.int(u32);
        }
        return r;
    }

    fn instruction(rnd: std.Random, is_compat: bool) [16]u8 {
        var buf: [16]u8 = undefined;
        rnd.bytes(&buf);
        var n: usize = 0;
        for (0..rnd.uintLessThan(usize, 4)) |_| {
            buf[n] = prefixes[rnd.uintLessThan(usize, prefixes.len)];
            n += 1;
        }
        if (!is_compat and rnd.boolean()) {
            buf[n] = 0x40 | @as(u8, rnd.int(u4));
            n += 1;
        }
        switch (rnd.uintLessThan(u8, 20)) {
            0...5 => {},
            6...10 => {
                buf[n] = 0x0f;
                n += 1;
            },
            11...12 => {
                buf[n..][0..2].* = .{ 0x0f, 0x38 };
                n += 2;
            },
            13...14 => {
                buf[n..][0..2].* = .{ 0x0f, 0x3a };
                n += 2;
            },
            15...16 => {
                buf[n] = 0xc5;
                if (is_compat) buf[n + 1] |= 0xc0;
                n += 2;
            },
            17...18 => {
                buf[n] = 0xc4;
                buf[n + 1] = (buf[n + 1] & 0xe0) | (1 + rnd.uintLessThan(u8, 3));
                if (is_compat) buf[n + 1] |= 0xc0;
                n += 3;
            },
            else => {
                buf[n] = 0xd8 + rnd.uintLessThan(u8, 8);
                n += 1;
            },
        }
        // Bias ModRM toward register forms now and then.
        if (n + 1 < 16 and rnd.uintLessThan(u8, 3) == 0) buf[n + 1] = (buf[n + 1] & 0x3f) | 0xc0;
        return buf;
    }

    fn run(first_seed: u64, iters: u64) !void {
        var m = try Machine.init(false);
        defer m.deinit();
        const code = m.mapPage(code_va, PTE_R | PTE_W | PTE_X);
        _ = m.mapPage(code_va - 4096, PTE_R | PTE_W | PTE_X);
        var data: [data_pages][]u8 = undefined;
        for (0..data_pages) |i| data[i] = m.mapPage(data_va + i * 4096, PTE_R | PTE_W);
        _ = m.mapPage(ro_va, PTE_R);
        _ = m.mapPage(0x7fff_ffff_f000, PTE_R | PTE_W | PTE_X);
        _ = m.mapPage(0, PTE_R | PTE_W);
        var prng = std.Random.DefaultPrng.init(first_seed);
        const rnd = prng.random();
        seed = first_seed;
        var it: u64 = 0;
        while (it < iters) : (it += 1) {
            iter = it;
            compat = rnd.uintLessThan(u8, 4) == 0;
            var r = randomRegs(rnd, compat);
            bytes = instruction(rnd, compat);
            const off: u64 = if (rnd.uintLessThan(u8, 8) == 0) 4096 - 1 - rnd.uintLessThan(u64, 15) else 0x100;
            const n: usize = @intCast(@min(16, 4096 - off));
            @memcpy(code[@intCast(off)..][0..n], bytes[0..n]);
            rnd.bytes(data[rnd.uintLessThan(usize, data_pages)][0..256]);
            r.rip = code_va + off;
            m.cpu.flushRange(code_va, code_va + 4096);
            tier = rnd.boolean();
            m.regs = r;
            m.cpu.irq_pending = null;
            _ = m.run(!tier, 1 + rnd.uintLessThan(u64, 3));
        }
    }
};

test "x64 fuzz: random instructions under safety checks" {
    const iters: u64 = if (@hasDecl(options, "x64_fuzz") and options.x64_fuzz != 0) options.x64_fuzz else 20_000;
    const seed: u64 = if (@hasDecl(options, "x64_fuzz_seed")) options.x64_fuzz_seed else 1;
    errdefer std.debug.print("x64 fuzz: seed={d} iteration={d} compat={} tier={} bytes={x}\n", .{ fuzz.seed, fuzz.iter, fuzz.compat, fuzz.tier, fuzz.bytes });
    try fuzz.run(seed, iters);
}

fn bitsF80(bits: u80) F80 {
    return .{ .sig = @truncate(bits), .exp = @intCast(bits >> 64) };
}

test "x64 x87: underflow is detected after rounding with an unbounded exponent" {
    const Out = struct { sw: u16, res: u80 };
    const Case = struct { op: []const u8, a: u80, b: u80 = 0x3fff_8000_0000_0000_0000, cw: u16, masked: Out, unmasked: Out };
    const fsub = &[_]u8{ 0xd8, 0xe1 };
    const fmul = &[_]u8{ 0xd8, 0xc9 };
    const fdiv = &[_]u8{ 0xd8, 0xf1 };
    const fscale = &[_]u8{ 0xd9, 0xfd };
    const fst32 = &[_]u8{ 0xd9, 0x53, 0x38 }; // `res`: the stored value
    const fst64 = &[_]u8{ 0xdd, 0x53, 0x38 };
    // From an x86 CPU, with #U masked (`cw`) and unmasked. A result that only
    // the denormal's shorter significand rounds up to the smallest normal is
    // tiny (#U); one that rounds up to it at full precision is not. Masked,
    // #U also needs an inexact result; unmasked, it rescales the result (a
    // store writes nothing).
    const cases = [_]Case{
        .{ .op = fdiv, .a = 0x0000_ffff_ffff_ffff_ffff, .b = 0x4000_8000_0000_0000_0000, .cw = 0x037f, .masked = .{ .sw = 0x232, .res = 0x0001_8000_0000_0000_0000 }, .unmasked = .{ .sw = 0x012, .res = 0x6000_ffff_ffff_ffff_ffff } },
        .{ .op = fdiv, .a = 0x0000_ffff_ffff_ffff_ffff, .b = 0x4000_8000_0000_0000_0000, .cw = 0x077f, .masked = .{ .sw = 0x032, .res = 0x0000_7fff_ffff_ffff_ffff }, .unmasked = .{ .sw = 0x012, .res = 0x6000_ffff_ffff_ffff_ffff } },
        .{ .op = fdiv, .a = 0x0000_ffff_ffff_ffff_ffff, .b = 0x4000_8000_0000_0000_0000, .cw = 0x0b7f, .masked = .{ .sw = 0x232, .res = 0x0001_8000_0000_0000_0000 }, .unmasked = .{ .sw = 0x012, .res = 0x6000_ffff_ffff_ffff_ffff } },
        .{ .op = fdiv, .a = 0x0000_ffff_ffff_ffff_ffff, .b = 0x4000_8000_0000_0000_0000, .cw = 0x0f7f, .masked = .{ .sw = 0x032, .res = 0x0000_7fff_ffff_ffff_ffff }, .unmasked = .{ .sw = 0x012, .res = 0x6000_ffff_ffff_ffff_ffff } },
        .{ .op = fdiv, .a = 0x8000_ffff_ffff_ffff_ffff, .b = 0x4000_8000_0000_0000_0000, .cw = 0x077f, .masked = .{ .sw = 0x232, .res = 0x8001_8000_0000_0000_0000 }, .unmasked = .{ .sw = 0x012, .res = 0xe000_ffff_ffff_ffff_ffff } },
        .{ .op = fdiv, .a = 0x0000_ffff_ffff_ffff_fffd, .b = 0x4000_8000_0000_0000_0000, .cw = 0x037f, .masked = .{ .sw = 0x032, .res = 0x0000_7fff_ffff_ffff_fffe }, .unmasked = .{ .sw = 0x012, .res = 0x6000_ffff_ffff_ffff_fffd } },
        .{ .op = fdiv, .a = 0x0000_ffff_ffff_ffff_fffe, .b = 0x4000_8000_0000_0000_0000, .cw = 0x037f, .masked = .{ .sw = 0x002, .res = 0x0000_7fff_ffff_ffff_ffff }, .unmasked = .{ .sw = 0x012, .res = 0x6000_ffff_ffff_ffff_fffe } },
        .{ .op = fdiv, .a = 0x0000_ffff_ffff_ffff_f800, .b = 0x4000_8000_0000_0000_0000, .cw = 0x027f, .masked = .{ .sw = 0x232, .res = 0x0001_8000_0000_0000_0000 }, .unmasked = .{ .sw = 0x012, .res = 0x6000_ffff_ffff_ffff_f800 } },
        .{ .op = fdiv, .a = 0x0000_ffff_ffff_ffff_f800, .b = 0x4000_8000_0000_0000_0000, .cw = 0x067f, .masked = .{ .sw = 0x032, .res = 0x0000_7fff_ffff_ffff_f800 }, .unmasked = .{ .sw = 0x012, .res = 0x6000_ffff_ffff_ffff_f800 } },
        .{ .op = fdiv, .a = 0x0000_ffff_ffff_ffff_f800, .b = 0x4000_8000_0000_0000_0000, .cw = 0x0a7f, .masked = .{ .sw = 0x232, .res = 0x0001_8000_0000_0000_0000 }, .unmasked = .{ .sw = 0x012, .res = 0x6000_ffff_ffff_ffff_f800 } },
        .{ .op = fdiv, .a = 0x0000_ffff_ffff_ffff_f800, .b = 0x4000_8000_0000_0000_0000, .cw = 0x0e7f, .masked = .{ .sw = 0x032, .res = 0x0000_7fff_ffff_ffff_f800 }, .unmasked = .{ .sw = 0x012, .res = 0x6000_ffff_ffff_ffff_f800 } },
        .{ .op = fdiv, .a = 0x0000_ffff_ffff_ffff_fc00, .b = 0x4000_8000_0000_0000_0000, .cw = 0x027f, .masked = .{ .sw = 0x222, .res = 0x0001_8000_0000_0000_0000 }, .unmasked = .{ .sw = 0x222, .res = 0x0001_8000_0000_0000_0000 } },
        .{ .op = fdiv, .a = 0x0000_ffff_ffff_ffff_fc00, .b = 0x4000_8000_0000_0000_0000, .cw = 0x0e7f, .masked = .{ .sw = 0x032, .res = 0x0000_7fff_ffff_ffff_f800 }, .unmasked = .{ .sw = 0x032, .res = 0x6000_ffff_ffff_ffff_f800 } },
        .{ .op = fdiv, .a = 0x0000_ffff_ff00_0000_0000, .b = 0x4000_8000_0000_0000_0000, .cw = 0x007f, .masked = .{ .sw = 0x232, .res = 0x0001_8000_0000_0000_0000 }, .unmasked = .{ .sw = 0x012, .res = 0x6000_ffff_ff00_0000_0000 } },
        .{ .op = fdiv, .a = 0x0000_ffff_ff00_0000_0000, .b = 0x4000_8000_0000_0000_0000, .cw = 0x047f, .masked = .{ .sw = 0x032, .res = 0x0000_7fff_ff00_0000_0000 }, .unmasked = .{ .sw = 0x012, .res = 0x6000_ffff_ff00_0000_0000 } },
        .{ .op = fdiv, .a = 0x0000_ffff_ff00_0000_0000, .b = 0x4000_8000_0000_0000_0000, .cw = 0x087f, .masked = .{ .sw = 0x232, .res = 0x0001_8000_0000_0000_0000 }, .unmasked = .{ .sw = 0x012, .res = 0x6000_ffff_ff00_0000_0000 } },
        .{ .op = fdiv, .a = 0x0000_ffff_ff00_0000_0000, .b = 0x4000_8000_0000_0000_0000, .cw = 0x0c7f, .masked = .{ .sw = 0x032, .res = 0x0000_7fff_ff00_0000_0000 }, .unmasked = .{ .sw = 0x012, .res = 0x6000_ffff_ff00_0000_0000 } },
        .{ .op = fdiv, .a = 0x0000_ffff_ff80_0000_0000, .b = 0x4000_8000_0000_0000_0000, .cw = 0x007f, .masked = .{ .sw = 0x222, .res = 0x0001_8000_0000_0000_0000 }, .unmasked = .{ .sw = 0x222, .res = 0x0001_8000_0000_0000_0000 } },
        .{ .op = fdiv, .a = 0x0000_ffff_ff80_0000_0000, .b = 0x4000_8000_0000_0000_0000, .cw = 0x0c7f, .masked = .{ .sw = 0x032, .res = 0x0000_7fff_ff00_0000_0000 }, .unmasked = .{ .sw = 0x032, .res = 0x6000_ffff_ff00_0000_0000 } },
        .{ .op = fmul, .a = 0x0001_8000_0000_0000_0001, .b = 0x3ffe_ffff_ffff_ffff_fffe, .cw = 0x037f, .masked = .{ .sw = 0x220, .res = 0x0001_8000_0000_0000_0000 }, .unmasked = .{ .sw = 0x220, .res = 0x0001_8000_0000_0000_0000 } },
        .{ .op = fmul, .a = 0x0001_8000_0000_0000_0001, .b = 0x3ffe_ffff_ffff_ffff_fffe, .cw = 0x077f, .masked = .{ .sw = 0x030, .res = 0x0000_7fff_ffff_ffff_ffff }, .unmasked = .{ .sw = 0x030, .res = 0x6000_ffff_ffff_ffff_ffff } },
        .{ .op = fmul, .a = 0x0001_8000_0000_0000_0001, .b = 0x3ffe_ffff_ffff_ffff_fffe, .cw = 0x0b7f, .masked = .{ .sw = 0x220, .res = 0x0001_8000_0000_0000_0000 }, .unmasked = .{ .sw = 0x220, .res = 0x0001_8000_0000_0000_0000 } },
        .{ .op = fmul, .a = 0x0001_8000_0000_0000_0001, .b = 0x3ffe_ffff_ffff_ffff_fffe, .cw = 0x0f7f, .masked = .{ .sw = 0x030, .res = 0x0000_7fff_ffff_ffff_ffff }, .unmasked = .{ .sw = 0x030, .res = 0x6000_ffff_ffff_ffff_ffff } },
        .{ .op = fsub, .a = 0x0001_8000_0000_0000_0000, .b = 0x0000_0000_0000_0000_0400, .cw = 0x027f, .masked = .{ .sw = 0x232, .res = 0x0001_8000_0000_0000_0000 }, .unmasked = .{ .sw = 0x012, .res = 0x6000_ffff_ffff_ffff_f800 } },
        .{ .op = fsub, .a = 0x0001_8000_0000_0000_0000, .b = 0x0000_0000_0000_0000_0400, .cw = 0x007f, .masked = .{ .sw = 0x222, .res = 0x0001_8000_0000_0000_0000 }, .unmasked = .{ .sw = 0x222, .res = 0x0001_8000_0000_0000_0000 } },
        .{ .op = fscale, .a = 0x0001_ffff_ffff_ffff_ffff, .b = 0xbfff_8000_0000_0000_0000, .cw = 0x037f, .masked = .{ .sw = 0x230, .res = 0x0001_8000_0000_0000_0000 }, .unmasked = .{ .sw = 0x010, .res = 0x6000_ffff_ffff_ffff_ffff } },
        .{ .op = fscale, .a = 0x0001_ffff_ffff_ffff_ffff, .b = 0xbfff_8000_0000_0000_0000, .cw = 0x0b7f, .masked = .{ .sw = 0x230, .res = 0x0001_8000_0000_0000_0000 }, .unmasked = .{ .sw = 0x010, .res = 0x6000_ffff_ffff_ffff_ffff } },
        .{ .op = fst32, .a = 0x3f80_ffff_ff00_0000_0000, .cw = 0x037f, .masked = .{ .sw = 0x230, .res = 0x800000 }, .unmasked = .{ .sw = 0x010, .res = 0x0 } },
        .{ .op = fst32, .a = 0x3f80_ffff_ff00_0000_0000, .cw = 0x077f, .masked = .{ .sw = 0x030, .res = 0x7fffff }, .unmasked = .{ .sw = 0x010, .res = 0x0 } },
        .{ .op = fst32, .a = 0x3f80_ffff_ff00_0000_0000, .cw = 0x0b7f, .masked = .{ .sw = 0x230, .res = 0x800000 }, .unmasked = .{ .sw = 0x010, .res = 0x0 } },
        .{ .op = fst32, .a = 0x3f80_ffff_ff00_0000_0000, .cw = 0x0f7f, .masked = .{ .sw = 0x030, .res = 0x7fffff }, .unmasked = .{ .sw = 0x010, .res = 0x0 } },
        .{ .op = fst32, .a = 0x3f80_ffff_ff7f_ffff_ffff, .cw = 0x037f, .masked = .{ .sw = 0x230, .res = 0x800000 }, .unmasked = .{ .sw = 0x010, .res = 0x0 } },
        .{ .op = fst32, .a = 0x3f80_ffff_ff7f_ffff_ffff, .cw = 0x0b7f, .masked = .{ .sw = 0x220, .res = 0x800000 }, .unmasked = .{ .sw = 0x220, .res = 0x800000 } },
        .{ .op = fst32, .a = 0x3f80_ffff_ff80_0000_0000, .cw = 0x037f, .masked = .{ .sw = 0x220, .res = 0x800000 }, .unmasked = .{ .sw = 0x220, .res = 0x800000 } },
        .{ .op = fst32, .a = 0x3f80_ffff_ff80_0000_0000, .cw = 0x0f7f, .masked = .{ .sw = 0x030, .res = 0x7fffff }, .unmasked = .{ .sw = 0x010, .res = 0x0 } },
        .{ .op = fst64, .a = 0x3c00_ffff_ffff_ffff_f800, .cw = 0x037f, .masked = .{ .sw = 0x230, .res = 0x10000000000000 }, .unmasked = .{ .sw = 0x010, .res = 0x0 } },
        .{ .op = fst64, .a = 0x3c00_ffff_ffff_ffff_f800, .cw = 0x077f, .masked = .{ .sw = 0x030, .res = 0xfffffffffffff }, .unmasked = .{ .sw = 0x010, .res = 0x0 } },
        .{ .op = fst64, .a = 0x3c00_ffff_ffff_ffff_f800, .cw = 0x0b7f, .masked = .{ .sw = 0x230, .res = 0x10000000000000 }, .unmasked = .{ .sw = 0x010, .res = 0x0 } },
        .{ .op = fst64, .a = 0x3c00_ffff_ffff_ffff_f800, .cw = 0x0f7f, .masked = .{ .sw = 0x030, .res = 0xfffffffffffff }, .unmasked = .{ .sw = 0x010, .res = 0x0 } },
        .{ .op = fst64, .a = 0x3c00_ffff_ffff_ffff_fbff, .cw = 0x037f, .masked = .{ .sw = 0x230, .res = 0x10000000000000 }, .unmasked = .{ .sw = 0x010, .res = 0x0 } },
        .{ .op = fst64, .a = 0x3c00_ffff_ffff_ffff_fbff, .cw = 0x0b7f, .masked = .{ .sw = 0x220, .res = 0x10000000000000 }, .unmasked = .{ .sw = 0x220, .res = 0x10000000000000 } },
        .{ .op = fst64, .a = 0x3c00_ffff_ffff_ffff_fc00, .cw = 0x037f, .masked = .{ .sw = 0x220, .res = 0x10000000000000 }, .unmasked = .{ .sw = 0x220, .res = 0x10000000000000 } },
        .{ .op = fst64, .a = 0x3c00_ffff_ffff_ffff_fc00, .cw = 0x0f7f, .masked = .{ .sw = 0x030, .res = 0xfffffffffffff }, .unmasked = .{ .sw = 0x010, .res = 0x0 } },
    };
    for (cases) |k| {
        const store = k.op.len == 3;
        for ([_]Out{ k.masked, k.unmasked }, [_]u16{ k.cw, k.cw & ~@as(u16, 0x10) }) |want, cw| {
            errdefer std.debug.print("op={x} a={x} b={x} cw={x}\n", .{ k.op, k.a, k.b, cw });
            const r = try x87Run(bitsF80(k.a), bitsF80(k.b), k.op, cw);
            try t.expectEqual(want.sw, r.sw & 0x023f);
            if (store) try t.expectEqual(@as(u64, @intCast(want.res)), r.mem) else try t.expectEqual(bitsF80(want.res), r.res);
        }
    }
}

test "x64 x87: transcendental results round once, in the guest's mode" {
    const Case = struct { op: []const u8, a: u80, b: u80 = 0x3fff_8000_0000_0000_0000, cw: u16, res: u80, sw: u16 };
    const rne = 0x037f;
    const rdn = 0x077f;
    const rup = 0x0b7f;
    const fsin = &[_]u8{ 0xd9, 0xfe };
    const fcos = &[_]u8{ 0xd9, 0xff };
    const fpatan = &[_]u8{ 0xd9, 0xf3 };
    const fyl2x = &[_]u8{ 0xd9, 0xf1 };
    const f2xm1 = &[_]u8{ 0xd9, 0xf0 };
    const fsincos_sin = &[_]u8{ 0xd9, 0xfb, 0xdd, 0xd8 }; // fsincos; fstp st0
    const tiny: u80 = 0x3fb9_8000_0000_0000_0000; // 2^-70
    const cases = [_]Case{
        // log2(1 - 2^-62): the argument is not reduced to [1, 2) and back,
        // which cancelled (16,000 ulps off before); as on this CPU.
        .{ .op = fyl2x, .a = 0x3ffe_ffff_ffff_ffff_fffc, .cw = rne, .res = 0xbfc1_b8aa_3b29_5c17_f0bd, .sw = 0x20 },
        .{ .op = fyl2x, .a = 0x3fff_8000_0000_0000_0001, .cw = rne, .res = 0x3fc0_b8aa_3b29_5c17_f0bb, .sw = 0x20 },
        // 1 * log2(1) = +0; -m * log2(1) = -0
        .{ .op = fyl2x, .a = 0x3fff_8000_0000_0000_0000, .b = 0x8001_8000_0000_0000_0000, .cw = rne, .res = 0x8000_0000_0000_0000_0000, .sw = 0 },
        // inf * log2(denormal): #D, as on this CPU
        .{ .op = fyl2x, .a = 1, .b = 0x7fff_8000_0000_0000_0000, .cw = rne, .res = 0xffff_8000_0000_0000_0000, .sw = 0x02 },
        // sin, cos and atan of a tiny x: the exact result lies just below x
        // (or 1), so nearest rounds up (C1) and down-rounding goes one below
        // (this CPU returns x and 1 there).
        .{ .op = fsin, .a = tiny, .cw = rne, .res = tiny, .sw = 0x220 },
        .{ .op = fsin, .a = tiny, .cw = rdn, .res = 0x3fb8_ffff_ffff_ffff_ffff, .sw = 0x20 },
        .{ .op = fcos, .a = tiny, .cw = rne, .res = 0x3fff_8000_0000_0000_0000, .sw = 0x220 },
        .{ .op = fcos, .a = tiny, .cw = rdn, .res = 0x3ffe_ffff_ffff_ffff_ffff, .sw = 0x20 },
        .{ .op = fsincos_sin, .a = tiny, .cw = rdn, .res = 0x3fb8_ffff_ffff_ffff_ffff, .sw = 0x20 },
        .{ .op = fpatan, .a = 0x3fff_8000_0000_0000_0000, .b = tiny, .cw = rne, .res = tiny, .sw = 0x220 },
        .{ .op = fpatan, .a = 0x3fff_8000_0000_0000_0000, .b = tiny, .cw = rdn, .res = 0x3fb8_ffff_ffff_ffff_ffff, .sw = 0x20 },
        // atan(min denormal): inexact and tiny, so #U too (as on this CPU)
        .{ .op = fpatan, .a = 0x3fff_8000_0000_0000_0000, .b = 1, .cw = rne, .res = 1, .sw = 0x232 },
        // sin of the 80-bit pi: reduced exactly by the hardware's 68-bit pi,
        // r = -2^-64, whose sine is just above it; as on this CPU.
        .{ .op = fsin, .a = 0x4000_c90f_daa2_2168_c235, .cw = rne, .res = 0xbfbf_8000_0000_0000_0000, .sw = 0x220 },
        .{ .op = fsin, .a = 0x4000_c90f_daa2_2168_c235, .cw = rup, .res = 0xbfbe_ffff_ffff_ffff_ffff, .sw = 0x20 },
        // 2^1 - 1 and 2^-1 - 1 are exact; beyond |x| = 1 the operand comes
        // back, as on this CPU.
        .{ .op = f2xm1, .a = 0x3fff_8000_0000_0000_0000, .cw = rup, .res = 0x3fff_8000_0000_0000_0000, .sw = 0x20 },
        .{ .op = f2xm1, .a = 0xbfff_8000_0000_0000_0000, .cw = rdn, .res = 0xbffe_8000_0000_0000_0000, .sw = 0x20 },
        .{ .op = f2xm1, .a = 0x4000_8000_0000_0000_0000, .cw = rne, .res = 0x4000_8000_0000_0000_0000, .sw = 0x20 },
    };
    for (cases) |k| {
        errdefer std.debug.print("op={x} a={x} b={x} cw={x}\n", .{ k.op, k.a, k.b, k.cw });
        const r = try x87Run(bitsF80(k.a), bitsF80(k.b), k.op, k.cw);
        try t.expectEqual(bitsF80(k.res), r.res);
        try t.expectEqual(k.sw, r.sw & 0x027f);
    }
    // A sweep of sin, cos and log2 over consecutive arguments is monotonic
    // (the series and the argument reductions switch inside it).
    for ([_]struct { op: []const u8, start: u80, rising: bool }{
        .{ .op = fsin, .start = 0x3ffe_c90f_daa2_2168_c000, .rising = true }, // pi/4
        .{ .op = fcos, .start = 0x3ffe_ffff_ffff_ffff_ff00, .rising = false }, // 0.5 - 2^-56: reduction starts at 0.5
        .{ .op = fyl2x, .start = 0x3fff_b504_f333_f9de_6400, .rising = true }, // sqrt(2)
        .{ .op = fyl2x, .start = 0x3ffe_ffff_ffff_ffff_ff80, .rising = true }, // 1
    }) |sweep| {
        var prev: ?F80 = null;
        var arg = sweep.start;
        var i: u32 = 0;
        while (i < 256) : (i += 1) {
            // the next 80-bit value (the integer bit stays set across binades)
            arg = if (@as(u64, @truncate(arg)) == ~@as(u64, 0)) ((arg >> 64) + 1) << 64 | (1 << 63) else arg + 1;
            const r = try x87Run(bitsF80(arg), one, sweep.op, 0);
            if (prev) |p| {
                const before: i128 = if (p.exp >> 15 != 0) -@as(i128, (@as(u80, p.exp & 0x7fff) << 64) | p.sig) else (@as(u80, p.exp) << 64) | p.sig;
                const now: i128 = if (r.res.exp >> 15 != 0) -@as(i128, (@as(u80, r.res.exp & 0x7fff) << 64) | r.res.sig) else (@as(u80, r.res.exp) << 64) | r.res.sig;
                errdefer std.debug.print("sweep op={x} at {x}: {x}:{x} after {x}:{x}\n", .{ sweep.op, arg, r.res.exp, r.res.sig, p.exp, p.sig });
                try t.expect(if (sweep.rising) now >= before else now <= before);
            }
            prev = r.res;
        }
    }
}

// Fault injection: every data page starts without its accessed and dirty
// bits, so the first access of an instruction to each page faults (a read
// or a write to a page without A, a write to one without D). Each such
// fault must leave every register and every byte of memory as they were
// before the instruction; then the page gets the bit it lacked and the
// instruction runs again, until it completes or stops for another reason.
// This reaches each page an instruction touches, in its order of access,
// for reads, writes and the write half of read-modify-writes.
const inject = struct {
    const max_granted = 8;
    var snapshot: [max_granted][4096]u8 = undefined;
    var granted: [max_granted]u64 = undefined;
    var faults: u64 = 0;
    var failures: u64 = 0;
    var write_faults: u64 = 0;
    const max_shown = 40;

    fn controlled(va: u64) bool {
        const page = va & ~@as(u64, 0xfff);
        return (page >= fuzz.data_va and page < fuzz.data_va + fuzz.data_pages * 4096) or page == fuzz.ro_va or page == 0;
    }

    /// REP string instructions commit each element's progress, so a fault
    /// after the first element changes RCX/RSI/RDI and memory (as on
    /// hardware); the REP unit tests check those.
    fn repString(bytes: []const u8) bool {
        var rep = false;
        for (bytes) |b| switch (b) {
            0xf2, 0xf3 => rep = true,
            0x26, 0x2e, 0x36, 0x3e, 0x64, 0x65, 0x66, 0x67, 0xf0, 0x40...0x4f => {},
            0xa4...0xa7, 0xaa...0xaf => return rep,
            else => return false,
        };
        return false;
    }

    /// AVX2 gathers (VEX.0F38 90-93): a fault leaves the elements gathered
    /// before it in the destination and their mask bits cleared, as on
    /// hardware, so only memory must be unchanged.
    fn gather(bytes: []const u8) bool {
        for (bytes, 0..) |b, i| switch (b) {
            0x26, 0x2e, 0x36, 0x3e, 0x64, 0x65, 0x66, 0x67, 0xf0, 0xf2, 0xf3 => {},
            0xc4 => return i + 3 < bytes.len and (bytes[i + 1] & 0x1f) == 2 and bytes[i + 3] >= 0x90 and bytes[i + 3] <= 0x93,
            else => return false,
        };
        return false;
    }

    /// PUSHA and POPA (0x60, 0x61; #UD in 64-bit mode) are eight accesses: a
    /// fault leaves the pushes before it in memory, or the registers popped
    /// before it, as on hardware (jit/tests.zig, "PUSHA and POPA fault as
    /// eight accesses", checks which).
    fn opcodeIs(bytes: []const u8, opcode: u8) bool {
        for (bytes) |b| switch (b) {
            0x26, 0x2e, 0x36, 0x3e, 0x64, 0x65, 0x66, 0x67, 0xf0, 0xf2, 0xf3 => {},
            else => return b == opcode,
        };
        return false;
    }

    fn diffRegs(a: *const c.Regs, b: *const c.Regs) void {
        inline for (std.meta.fields(c.Regs)) |f| {
            if (!std.mem.eql(u8, std.mem.asBytes(&@field(a, f.name)), std.mem.asBytes(&@field(b, f.name))))
                std.debug.print("  {s}: before {any} after {any}\n", .{ f.name, @field(a, f.name), @field(b, f.name) });
        }
    }

    fn run(first_seed: u64, iters: u64) !void {
        var m = try Machine.init(false);
        defer m.deinit();
        const code = m.mapPage(fuzz.code_va, PTE_R | PTE_W | PTE_X);
        _ = m.mapPage(fuzz.code_va - 4096, PTE_R | PTE_W | PTE_X);
        var data: [fuzz.data_pages][]u8 = undefined;
        for (0..fuzz.data_pages) |i| data[i] = m.mapPage(fuzz.data_va + i * 4096, PTE_R | PTE_W);
        _ = m.mapPage(fuzz.ro_va, PTE_R);
        _ = m.mapPage(0, PTE_R | PTE_W);
        var prng = std.Random.DefaultPrng.init(first_seed ^ 0x5eed_fa17);
        const rnd = prng.random();
        fuzz.seed = first_seed;
        var it: u64 = 0;
        while (it < iters) : (it += 1) {
            fuzz.iter = it;
            fuzz.compat = rnd.uintLessThan(u8, 4) == 0;
            var r0 = fuzz.randomRegs(rnd, fuzz.compat);
            fuzz.bytes = fuzz.instruction(rnd, fuzz.compat);
            if (repString(&fuzz.bytes)) continue;
            const off: u64 = if (rnd.uintLessThan(u8, 8) == 0) 4096 - 1 - rnd.uintLessThan(u64, 15) else 0x100;
            const n: usize = @intCast(@min(16, 4096 - off));
            @memcpy(code[@intCast(off)..][0..n], fuzz.bytes[0..n]);
            rnd.bytes(data[rnd.uintLessThan(usize, fuzz.data_pages)][0..256]);
            r0.rip = fuzz.code_va + off;
            fuzz.tier = rnd.boolean();
            for (0..fuzz.data_pages) |i| m.slot(fuzz.data_va + i * 4096).* &= ~(PTE_A | PTE_D);
            m.slot(fuzz.ro_va).* &= ~PTE_A;
            m.slot(0).* &= ~(PTE_A | PTE_D);
            m.cpu.flushAll();
            var n_granted: usize = 0;
            while (true) {
                m.regs = r0;
                m.cpu.irq_pending = null;
                const ev = m.run(!fuzz.tier, 1);
                if (ev != kw.KW_EV_FAULT or !controlled(m.cpu.ev.addr)) break;
                const pte = m.slot(m.cpu.ev.addr & ~@as(u64, 0xfff));
                const writing = m.cpu.ev.access == kw.KW_ACCESS_WRITE;
                const bit: u64 = if (pte.* & PTE_A == 0) PTE_A else if (writing and pte.* & PTE_W != 0 and pte.* & PTE_D == 0) PTE_D else break;
                faults += 1;
                if (bit == PTE_D) write_faults += 1;
                // Precise: nothing changed.
                const same_regs = std.mem.eql(u8, std.mem.asBytes(&m.regs), std.mem.asBytes(&r0));
                var same_mem = true;
                for (granted[0..n_granted], snapshot[0..n_granted]) |va, *snap| {
                    const page = m.mapPage(va, 0);
                    if (!std.mem.eql(u8, page, snap)) same_mem = false;
                    @memcpy(page, snap);
                }
                if ((!same_mem and !opcodeIs(&fuzz.bytes, 0x60)) or (!same_regs and !gather(&fuzz.bytes) and !opcodeIs(&fuzz.bytes, 0x61))) {
                    failures += 1;
                    if (failures <= max_shown) {
                        std.debug.print("x64 fault injection: imprecise fault at {x} ({s}, {s} bit), registers {s}, memory {s}; iteration={d} compat={} tier={} bytes={x}\n", .{ m.cpu.ev.addr, if (writing) "write" else "read", if (bit == PTE_A) "A" else "D", if (same_regs) "same" else "changed", if (same_mem) "same" else "changed", it, fuzz.compat, fuzz.tier, fuzz.bytes });
                        diffRegs(&r0, &m.regs);
                    }
                    break;
                }
                if (bit == PTE_D) {
                    if (n_granted == max_granted) break;
                    granted[n_granted] = m.cpu.ev.addr & ~@as(u64, 0xfff);
                    @memcpy(&snapshot[n_granted], m.mapPage(granted[n_granted], 0));
                    n_granted += 1;
                }
                pte.* |= bit;
                m.cpu.flushAll();
            }
        }
    }
};

test "x64 fuzz: a fault at any memory access leaves the state unchanged" {
    const iters: u64 = if (@hasDecl(options, "x64_fuzz") and options.x64_fuzz != 0) options.x64_fuzz else 20_000;
    const seed: u64 = if (@hasDecl(options, "x64_fuzz_seed")) options.x64_fuzz_seed else 1;
    errdefer std.debug.print("x64 fuzz (faults): seed={d} iteration={d} compat={} tier={} bytes={x}\n", .{ fuzz.seed, fuzz.iter, fuzz.compat, fuzz.tier, fuzz.bytes });
    try inject.run(seed, iters);
    try t.expectEqual(@as(u64, 0), inject.failures);
    // (the generator reaches memory often enough to inject thousands)
    try t.expect(inject.faults > iters / 20 and inject.write_faults > iters / 200);
}
