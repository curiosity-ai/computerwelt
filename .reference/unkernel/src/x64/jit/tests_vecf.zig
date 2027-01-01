// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa
//
// The SSE/AVX float forms of ops_f.zig (packed arithmetic, MIN/MAX, SQRT,
// CMP, conversions, ROUND, (U)COMIS, CVT(T)SS/SD2SI, PTEST, the float
// shuffles, permutes and moves), legacy and VEX, register and memory, i386
// and x86-64, compared with the reference executor over edge lanes and
// MXCSR states, and loops that must run without hand-backs.
const std = @import("std");
const t = std.testing;
const kw = @import("kw_h");
const jc = @import("../../emu/jitcore.zig");
const state = @import("../state.zig");
const xrun = @import("../run.zig");
const base = @import("tests.zig");
const Machine = base.Machine;

const PTE_R: u64 = 1 << 1;
const PTE_W: u64 = 1 << 2;

fn run(m: *Machine, budget: u64) u32 {
    m.cpu.budget = budget;
    return xrun.run(m.cpu, &m.regs);
}

fn runRef(m: *Machine, budget: u64) u32 {
    m.cpu.budget = budget;
    return xrun.runRef(m.cpu, &m.regs);
}

fn expectSame(a: *Machine, b: *Machine, ev_a: u32, ev_b: u32) !void {
    if (ev_a != ev_b or a.cpu.ev.access != b.cpu.ev.access or a.cpu.ev.addr != b.cpu.ev.addr or a.cpu.icount != b.cpu.icount) {
        std.debug.print("event mismatch: tier=({},{x},ic={}) ref=({},{x},ic={})\n", .{ ev_a, a.cpu.ev.addr, a.cpu.icount, ev_b, b.cpu.ev.addr, b.cpu.icount });
        return error.TestUnexpectedResult;
    }
    if (!std.mem.eql(u8, std.mem.asBytes(&a.regs), std.mem.asBytes(&b.regs))) {
        std.debug.print("regs mismatch at rip={x}/{x}: mxcsr=({x},{x}) rflags=({x},{x})\n", .{ a.regs.rip, b.regs.rip, a.regs.mxcsr, b.regs.mxcsr, a.regs.rflags, b.regs.rflags });
        for (0..16) |i| {
            if (a.regs.gpr[i] != b.regs.gpr[i]) std.debug.print("  gpr[{}]: tier={x} ref={x}\n", .{ i, a.regs.gpr[i], b.regs.gpr[i] });
            if (!std.mem.eql(u64, &a.regs.ymm[i], &b.regs.ymm[i])) std.debug.print("  ymm[{}]: tier={any} ref={any}\n", .{ i, a.regs.ymm[i], b.regs.ymm[i] });
        }
        return error.TestUnexpectedResult;
    }
    const pa = a.mapPage(0x20000, PTE_R | PTE_W);
    const pb = b.mapPage(0x20000, PTE_R | PTE_W);
    if (!std.mem.eql(u8, pa, pb)) {
        std.debug.print("memory mismatch\n", .{});
        return error.TestUnexpectedResult;
    }
}

const f64_edges = [_]u64{
    0,                     0x8000_0000_0000_0000, 0x3ff0_0000_0000_0000, 0x4000_0000_0000_0000, 0xc008_0000_0000_0000,
    0x3ff8_0000_0000_0000, 0x3ff0_0000_0000_0001, 0x7fef_ffff_ffff_ffff, 0x0010_0000_0000_0000, 0x0010_0000_0000_0001,
    1,                     0x000f_ffff_ffff_ffff, 0x8000_0000_0000_0001, 0xbff0_0000_0000_0000, 0x7ff0_0000_0000_0000,
    0xfff0_0000_0000_0000, 0x7ff8_0000_0000_0001, 0x7ff4_0000_0000_0001, 0xfff8_0000_0000_0000, 0x8010_0000_0000_0000,
    0x41df_ffff_ffc0_0000, 0x41e0_0000_0000_0000, 0xc1e0_0000_0000_0000, 0xc1e0_0000_0020_0000, 0x43e0_0000_0000_0000,
    0xc3e0_0000_0000_0000, 0x3fe0_0000_0000_0000, 0x3fe8_0000_0000_0000, 0x4004_0000_0000_0000, 0x4330_0000_0000_0001,
    @bitCast(@as(f64, 9007199136250225.0)), @bitCast(@as(f64, 2.5)), @bitCast(@as(f64, -0.5)), @bitCast(@as(f64, 1e300)), @bitCast(@as(f64, 1e-300)),
    0x3810_0000_0000_0000, 0x47ef_ffff_e000_0000, 0x47ef_ffff_f000_0000, 0x3690_0000_0000_0000,
};

const f32_edges = [_]u32{
    0,           0x8000_0000, 0x3f80_0000, 0x4000_0000, 0xc040_0000, 0x3fc0_0000, 0x3f80_0001, 0x7f7f_ffff,
    0x0080_0000, 0x0080_0001, 1,           0x007f_ffff, 0x8000_0001, 0xbf80_0000, 0x7f80_0000, 0xff80_0000,
    0x7fc0_0001, 0x7fa0_0001, 0xffc0_0000, 0x8080_0000, 0x4eff_ffff, 0x4f00_0000, 0xcf00_0000, 0xcf00_0001,
    0x3f00_0000, 0x3f40_0000, 0x4020_0000, 0x4b00_0001, 0x4080_0000, 0xbf00_0000, 0x0100_0000, 0x5f00_0000,
    0x7fff_ffff, 0x8000_0000, 0x0000_0003, 0xffff_fffd,
};

/// A qword of two f32 edges, an f64 edge, or random bits.
fn lane(r: std.Random) u64 {
    return switch (r.uintLessThan(u8, 8)) {
        0, 1, 2 => @as(u64, f32_edges[r.uintLessThan(usize, f32_edges.len)]) | (@as(u64, f32_edges[r.uintLessThan(usize, f32_edges.len)]) << 32),
        3, 4, 5 => f64_edges[r.uintLessThan(usize, f64_edges.len)],
        6 => r.int(u64),
        // small normal values, so that most results are exact
        else => if (r.boolean()) @bitCast(@as(f64, @floatFromInt(r.intRangeAtMost(i32, -64, 64))) * 0.25) else @as(u64, @as(u32, @bitCast(@as(f32, @floatFromInt(r.intRangeAtMost(i32, -64, 64))) * 0.5))) | (@as(u64, @as(u32, @bitCast(@as(f32, @floatFromInt(r.intRangeAtMost(i32, -64, 64)))))) << 32),
    };
}

/// MXCSR states: default, sticky PE, all flags, DAZ, FTZ with PE, round
/// down, PE unmasked, IE sticky with PE.
const csrs = [_]u32{ 0x1f80, 0x1fa0, 0x1fbf, 0x1fc0, 0x9fa0, 0x3f80, 0x0f80, 0x1fa1 };

const Map = enum(u8) { of = 1, of38 = 2, of3a = 3 };

const Form = struct {
    map: Map,
    op: u8,
    pp: u2,
    /// legacy and VEX forms
    legacy: bool = true,
    vex: bool = true,
    /// VEX.L = 1 too
    l256: bool = true,
    /// VEX.L = 1 only
    l256_only: bool = false,
    /// vvvv unused (1111)
    unary: bool = false,
    w: u1 = 0,
    /// both W (CVTxS2SI)
    any_w: bool = false,
    imm: ?[]const u8 = null,
    reg: bool = true,
    mem: bool = true,
};

const imm_cmp = [_]u8{ 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 0x0a, 0x0b, 0x0c, 0x0d, 0x0e, 0x0f, 0x10, 0x11, 0x13, 0x15, 0x18, 0x1d, 0x1f };
const imm_any = [_]u8{ 0x00, 0x1b, 0x4e, 0xb1, 0xe4, 0xff, 0x93, 0x72 };
const imm_round = [_]u8{ 0, 1, 2, 3, 4, 8, 9, 0x0a, 0x0b, 0x0c };
const imm_perm2 = [_]u8{ 0x00, 0x01, 0x20, 0x31, 0x13, 0x08, 0x80, 0x88, 0x02, 0x30 };
const imm_bit = [_]u8{ 0, 1 };
const imm_insertps = [_]u8{ 0x00, 0x10, 0x60, 0xf0, 0x35, 0xca, 0x0f, 0x9c };
const imm_blendv = [_]u8{0x30};

const forms = [_]Form{
    // packed arithmetic, MIN/MAX, SQRT, CMP
    .{ .map = .of, .op = 0x58, .pp = 0 }, .{ .map = .of, .op = 0x58, .pp = 1 },
    .{ .map = .of, .op = 0x5c, .pp = 0 }, .{ .map = .of, .op = 0x5c, .pp = 1 },
    .{ .map = .of, .op = 0x59, .pp = 0 }, .{ .map = .of, .op = 0x59, .pp = 1 },
    .{ .map = .of, .op = 0x5e, .pp = 0 }, .{ .map = .of, .op = 0x5e, .pp = 1 },
    .{ .map = .of, .op = 0x5d, .pp = 0 }, .{ .map = .of, .op = 0x5d, .pp = 1 },
    .{ .map = .of, .op = 0x5f, .pp = 0 }, .{ .map = .of, .op = 0x5f, .pp = 1 },
    .{ .map = .of, .op = 0x51, .pp = 0, .unary = true }, .{ .map = .of, .op = 0x51, .pp = 1, .unary = true },
    .{ .map = .of, .op = 0xc2, .pp = 0, .imm = &imm_cmp }, .{ .map = .of, .op = 0xc2, .pp = 1, .imm = &imm_cmp },
    .{ .map = .of, .op = 0xd0, .pp = 1 }, .{ .map = .of, .op = 0xd0, .pp = 3 },
    .{ .map = .of, .op = 0x7c, .pp = 1 }, .{ .map = .of, .op = 0x7c, .pp = 3 },
    .{ .map = .of, .op = 0x7d, .pp = 1 }, .{ .map = .of, .op = 0x7d, .pp = 3 },
    // conversions
    .{ .map = .of, .op = 0x5a, .pp = 0, .unary = true }, .{ .map = .of, .op = 0x5a, .pp = 1, .unary = true },
    .{ .map = .of, .op = 0x5a, .pp = 2, .l256 = false }, .{ .map = .of, .op = 0x5a, .pp = 3, .l256 = false },
    .{ .map = .of, .op = 0x5b, .pp = 0, .unary = true }, .{ .map = .of, .op = 0x5b, .pp = 1, .unary = true },
    .{ .map = .of, .op = 0x5b, .pp = 2, .unary = true },
    .{ .map = .of, .op = 0xe6, .pp = 1, .unary = true }, .{ .map = .of, .op = 0xe6, .pp = 2, .unary = true },
    .{ .map = .of, .op = 0xe6, .pp = 3, .unary = true },
    .{ .map = .of, .op = 0x2c, .pp = 2, .unary = true, .l256 = false, .any_w = true }, .{ .map = .of, .op = 0x2c, .pp = 3, .unary = true, .l256 = false, .any_w = true },
    .{ .map = .of, .op = 0x2d, .pp = 2, .unary = true, .l256 = false, .any_w = true }, .{ .map = .of, .op = 0x2d, .pp = 3, .unary = true, .l256 = false, .any_w = true },
    .{ .map = .of, .op = 0x2e, .pp = 0, .unary = true, .l256 = false }, .{ .map = .of, .op = 0x2e, .pp = 1, .unary = true, .l256 = false },
    .{ .map = .of, .op = 0x2f, .pp = 0, .unary = true, .l256 = false }, .{ .map = .of, .op = 0x2f, .pp = 1, .unary = true, .l256 = false },
    .{ .map = .of3a, .op = 0x08, .pp = 1, .unary = true, .imm = &imm_round }, .{ .map = .of3a, .op = 0x09, .pp = 1, .unary = true, .imm = &imm_round },
    .{ .map = .of3a, .op = 0x0a, .pp = 1, .l256 = false, .imm = &imm_round }, .{ .map = .of3a, .op = 0x0b, .pp = 1, .l256 = false, .imm = &imm_round },
    // data movement
    .{ .map = .of, .op = 0x14, .pp = 0 }, .{ .map = .of, .op = 0x14, .pp = 1 },
    .{ .map = .of, .op = 0x15, .pp = 0 }, .{ .map = .of, .op = 0x15, .pp = 1 },
    .{ .map = .of, .op = 0xc6, .pp = 0, .imm = &imm_any }, .{ .map = .of, .op = 0xc6, .pp = 1, .imm = &imm_any },
    .{ .map = .of, .op = 0x12, .pp = 0, .l256 = false }, .{ .map = .of, .op = 0x16, .pp = 0, .l256 = false },
    .{ .map = .of, .op = 0x12, .pp = 1, .l256 = false, .reg = false }, .{ .map = .of, .op = 0x16, .pp = 1, .l256 = false, .reg = false },
    .{ .map = .of, .op = 0x13, .pp = 0, .l256 = false, .unary = true, .reg = false }, .{ .map = .of, .op = 0x17, .pp = 1, .l256 = false, .unary = true, .reg = false },
    .{ .map = .of, .op = 0x12, .pp = 2, .unary = true }, .{ .map = .of, .op = 0x16, .pp = 2, .unary = true },
    .{ .map = .of, .op = 0x12, .pp = 3, .unary = true },
    .{ .map = .of, .op = 0x50, .pp = 0, .unary = true, .mem = false }, .{ .map = .of, .op = 0x50, .pp = 1, .unary = true, .mem = false },
    .{ .map = .of, .op = 0x2b, .pp = 0, .unary = true, .reg = false }, .{ .map = .of, .op = 0xe7, .pp = 1, .unary = true, .reg = false },
    .{ .map = .of, .op = 0xf0, .pp = 3, .unary = true, .reg = false }, .{ .map = .of38, .op = 0x2a, .pp = 1, .unary = true, .reg = false },
    .{ .map = .of38, .op = 0x17, .pp = 1, .unary = true },
    .{ .map = .of38, .op = 0x0e, .pp = 1, .unary = true, .legacy = false }, .{ .map = .of38, .op = 0x0f, .pp = 1, .unary = true, .legacy = false },
    .{ .map = .of38, .op = 0x14, .pp = 1, .vex = false }, .{ .map = .of38, .op = 0x15, .pp = 1, .vex = false },
    .{ .map = .of3a, .op = 0x4a, .pp = 1, .legacy = false, .imm = &imm_blendv }, .{ .map = .of3a, .op = 0x4b, .pp = 1, .legacy = false, .imm = &imm_blendv },
    .{ .map = .of3a, .op = 0x0c, .pp = 1, .imm = &imm_any }, .{ .map = .of3a, .op = 0x0d, .pp = 1, .imm = &imm_any },
    .{ .map = .of38, .op = 0x0c, .pp = 1, .legacy = false }, .{ .map = .of38, .op = 0x0d, .pp = 1, .legacy = false },
    .{ .map = .of3a, .op = 0x04, .pp = 1, .legacy = false, .unary = true, .imm = &imm_any }, .{ .map = .of3a, .op = 0x05, .pp = 1, .legacy = false, .unary = true, .imm = &imm_any },
    .{ .map = .of38, .op = 0x16, .pp = 1, .legacy = false, .l256_only = true }, .{ .map = .of38, .op = 0x36, .pp = 1, .legacy = false, .l256_only = true },
    .{ .map = .of3a, .op = 0x00, .pp = 1, .legacy = false, .l256_only = true, .unary = true, .w = 1, .imm = &imm_any }, .{ .map = .of3a, .op = 0x01, .pp = 1, .legacy = false, .l256_only = true, .unary = true, .w = 1, .imm = &imm_any },
    .{ .map = .of3a, .op = 0x06, .pp = 1, .legacy = false, .l256_only = true, .imm = &imm_perm2 }, .{ .map = .of3a, .op = 0x46, .pp = 1, .legacy = false, .l256_only = true, .imm = &imm_perm2 },
    .{ .map = .of3a, .op = 0x18, .pp = 1, .legacy = false, .l256_only = true, .imm = &imm_bit }, .{ .map = .of3a, .op = 0x38, .pp = 1, .legacy = false, .l256_only = true, .imm = &imm_bit },
    .{ .map = .of3a, .op = 0x19, .pp = 1, .legacy = false, .l256_only = true, .unary = true, .imm = &imm_bit }, .{ .map = .of3a, .op = 0x39, .pp = 1, .legacy = false, .l256_only = true, .unary = true, .imm = &imm_bit },
    .{ .map = .of3a, .op = 0x17, .pp = 1, .l256 = false, .unary = true, .imm = &imm_any },
    .{ .map = .of3a, .op = 0x21, .pp = 1, .l256 = false, .imm = &imm_insertps },
};

/// dst (reg field) 0, VEX vvvv 1, r/m `modrm` (2 for xmm2, 03 for [rbx]).
fn encode(buf: []u8, f: Form, vex: bool, l: u1, w: u1, modrm: u8, imm: ?u8) usize {
    var n: usize = 0;
    if (vex) {
        const vvvv: u8 = if (f.unary) 0 else 1;
        buf[0..3].* = .{ 0xc4, 0xe0 | @intFromEnum(f.map), (@as(u8, w) << 7) | ((~vvvv & 15) << 3) | (@as(u8, l) << 2) | f.pp };
        n = 3;
    } else {
        switch (f.pp) {
            0 => {},
            1 => {
                buf[n] = 0x66;
                n += 1;
            },
            2 => {
                buf[n] = 0xf3;
                n += 1;
            },
            3 => {
                buf[n] = 0xf2;
                n += 1;
            },
        }
        if (w == 1) {
            buf[n] = 0x48;
            n += 1;
        }
        buf[n] = 0x0f;
        n += 1;
        switch (f.map) {
            .of => {},
            .of38 => {
                buf[n] = 0x38;
                n += 1;
            },
            .of3a => {
                buf[n] = 0x3a;
                n += 1;
            },
        }
    }
    buf[n] = f.op;
    buf[n + 1] = modrm;
    n += 2;
    if (imm) |v| {
        buf[n] = v;
        n += 1;
    }
    return n;
}

/// Operand addresses: aligned, misaligned, split into an unmapped page,
/// unmapped.
const addrs = [_]u64{ 0x20040, 0x20048, 0x20ff8, 0x30000 };

test "x64 jit vecf: SSE/AVX float forms match the reference over edge lanes and MXCSR states" {
    var prng = std.Random.DefaultPrng.init(0x7665_6366);
    const r = prng.random();
    const iters: usize = 16;
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        const initial = ms[0].regs;
        var compiled_forms: usize = 0;
        for (forms) |f| for ([_]bool{ false, true }) |vex| for ([_]u1{ 0, 1 }) |l| for ([_]bool{ false, true }) |is_mem| for ([_]u1{ 0, 1 }) |w0| {
            if (vex and !f.vex or !vex and !f.legacy) continue;
            if (l == 1 and (!vex or !(f.l256 or f.l256_only)) or (vex and f.l256_only and l == 0)) continue;
            if (is_mem and !f.mem or !is_mem and !f.reg) continue;
            if (w0 == 1 and !f.any_w) continue;
            const w: u1 = if (f.any_w) (if (compat and !vex) 0 else w0) else if (vex) f.w else 0;
            const imms: []const u8 = f.imm orelse &.{0};
            for (imms) |imm| {
                var code: [16]u8 = undefined;
                const n = encode(&code, f, vex, l, w, if (is_mem) 0x03 else 0xc2, if (f.imm != null) imm else null);
                code[n] = 0xcc;
                for (&ms) |*m| m.code(0x10000, code[0 .. n + 1]);
                compiled_forms += 1;
                for (0..iters) |it| for (csrs, 0..) |csr, ci| {
                    // memory forms: fewer MXCSR states, every address
                    if (is_mem and ci % 2 == 1) continue;
                    const addr = if (is_mem) addrs[(it + ci) % addrs.len] else 0x20040;
                    var regs: [4][4]u64 = undefined;
                    for (&regs) |*v| for (v) |*q| {
                        q.* = lane(r);
                    };
                    // the second operand: often the first's lanes again (equal, exact differences)
                    if (r.uintLessThan(u8, 4) == 0) regs[2] = regs[1];
                    var data: [32]u8 = undefined;
                    for (0..4) |i| std.mem.writeInt(u64, data[i * 8 ..][0..8], lane(r), .little);
                    const gpr0 = r.int(u64);
                    for (&ms) |*m| {
                        const page = m.mapPage(0x20000, PTE_R | PTE_W);
                        @memset(page, 0x5a);
                        if (addr < 0x21000) {
                            const off: usize = @intCast(addr - 0x20000);
                            const room = @min(@as(usize, 32), 0x1000 - off);
                            @memcpy(page[off..][0..room], data[0..room]);
                        }
                        m.regs = initial;
                        m.regs.rip = 0x10000;
                        m.regs.mxcsr = csr;
                        m.regs.rflags = 0x202 | (if (it & 1 != 0) @as(u64, 0x8d5) else 0);
                        for (0..4) |i| m.regs.ymm[i] = regs[i];
                        m.regs.gpr[0] = if (compat) gpr0 & 0xffff_ffff else gpr0;
                        m.regs.gpr[2] = 0x1234_5678;
                        m.regs.gpr[state.RBX] = addr;
                    }
                    const a = run(&ms[0], 100);
                    const b = runRef(&ms[1], 100);
                    expectSame(&ms[0], &ms[1], a, b) catch |err| {
                        std.debug.print("vecf compat={} vex={} L={} W={} mem={} code={x} mxcsr={x} addr={x}\n  in: {any}\n  data: {any}\n", .{ compat, vex, l, w, is_mem, code[0..n], csr, addr, regs, data });
                        return err;
                    };
                };
            }
        };
        try t.expect(compiled_forms > 200);
        if (jc.enabled) try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
    }
}

test "x64 jit vecf: every form runs compiled on ordinary values" {
    // <op>; jmp <op>: a compiled self-loop until the budget runs out, which
    // hands back only if the op does. Lanes: binary32 1.5 pairs (binary64
    // 0.125-ish, dword integers exact in binary32), PE sticky.
    if (!jc.enabled) return;
    const v: u64 = 0x3fc0_0000_3fc0_0000;
    var bad: usize = 0;
    for ([_]bool{ false, true }) |compat| for (forms) |f| for ([_]bool{ false, true }) |vex| for ([_]u1{ 0, 1 }) |l| for ([_]bool{ false, true }) |is_mem| {
        if (vex and !f.vex or !vex and !f.legacy) continue;
        if (l == 1 and (!vex or !(f.l256 or f.l256_only)) or (vex and f.l256_only and l == 0)) continue;
        if (is_mem and !f.mem or !is_mem and !f.reg) continue;
        const w: u1 = if (vex) f.w else 0;
        var code: [16]u8 = undefined;
        const n = encode(&code, f, vex, l, w, if (is_mem) 0x03 else 0xc2, if (f.imm) |i| i[i.len / 2] else null);
        code[n] = 0xeb;
        code[n + 1] = @bitCast(@as(i8, -@as(i8, @intCast(n + 2))));
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        m.code(0x10000, code[0 .. n + 2]);
        const page = m.mapPage(0x20000, PTE_R | PTE_W);
        for (0..8) |i| std.mem.writeInt(u64, page[0x40 + i * 8 ..][0..8], v, .little);
        m.regs.rip = 0x10000;
        m.regs.mxcsr = 0x1fa0;
        m.regs.gpr[state.RBX] = 0x20040;
        for (0..4) |i| m.regs.ymm[i] = @splat(v);
        _ = run(&m, 200);
        // (a memory operand: one for the first TLB miss)
        if (m.cpu.priv.jit.handbacks > @intFromBool(is_mem) or m.cpu.priv.jit.fails != 0) {
            std.debug.print("vecf form compat={} vex={} L={} mem={} code={x}: {} hand-backs, {} entries\n", .{ compat, vex, l, is_mem, code[0..n], m.cpu.priv.jit.handbacks, m.cpu.priv.jit.entries });
            bad += 1;
        }
    };
    try t.expectEqual(@as(usize, 0), bad);
}

test "x64 jit vecf: packed float loops stay compiled" {
    // loop: mulps xmm0, xmm1; addpd xmm2, xmm3; vdivps ymm4, ymm1, ymm1;
    // vsqrtpd ymm5, ymm3; maxps xmm6, xmm1; cmpltpd xmm7, xmm3;
    // cvttsd2si eax, xmm3; ucomisd xmm3, xmm2; cvtps2pd xmm8, xmm1;
    // vcvtdq2ps ymm9, ymm10; shufps xmm11, xmm1, 0x1b; roundpd xmm12, xmm3, 1;
    // vptest ymm1, ymm1; dec ecx; jnz loop; int3
    const code = comptime blk: {
        var c = [_]u8{
        0x0f, 0x59, 0xc1, // mulps xmm0, xmm1
        0x66, 0x0f, 0x58, 0xd3, // addpd xmm2, xmm3
        0xc5, 0xf4, 0x5e, 0xe1, // vdivps ymm4, ymm1, ymm1
        0xc5, 0xfd, 0x51, 0xeb, // vsqrtpd ymm5, ymm3
        0x0f, 0x5f, 0xf1, // maxps xmm6, xmm1
        0x66, 0x0f, 0xc2, 0xfb, 0x01, // cmpltpd xmm7, xmm3
        0xf2, 0x0f, 0x2c, 0xc3, // cvttsd2si eax, xmm3
        0x66, 0x0f, 0x2e, 0xda, // ucomisd xmm3, xmm2
        0x44, 0x0f, 0x5a, 0xc1, // cvtps2pd xmm8, xmm1
        0xc4, 0x41, 0x7c, 0x5b, 0xca, // vcvtdq2ps ymm9, ymm10
        0x44, 0x0f, 0xc6, 0xd9, 0x1b, // shufps xmm11, xmm1, 0x1b
        0x66, 0x44, 0x0f, 0x3a, 0x09, 0xe3, 0x01, // roundpd xmm12, xmm3, 1
        0xc4, 0xe2, 0x7d, 0x17, 0xc9, // vptest ymm1, ymm1
        0xff, 0xc9, 0x75, 0x00, // dec ecx; jnz loop
        0xcc,
        };
        c[c.len - 2] = @bitCast(@as(i8, -@as(i8, c.len - 1)));
        break :blk c;
    };
    for ([_]u32{ 0x1f80, 0x1fa0, 0x9fa0, 0x9fe0 }) |csr| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, &code);
            m.regs.rip = 0x10000;
            const one: u64 = @as(u32, @bitCast(@as(f32, 1.0)));
            const two: u64 = @as(u32, @bitCast(@as(f32, 2.0)));
            m.regs.ymm[0] = .{ one | one << 32, one | one << 32, 0, 0 };
            m.regs.ymm[1] = .{ one | one << 32, one | one << 32, one | two << 32, two | two << 32 };
            m.regs.ymm[2] = .{ @bitCast(@as(f64, 0.5)), @bitCast(@as(f64, 1.5)), 0, 0 };
            m.regs.ymm[3] = .{ @bitCast(@as(f64, 4.0)), @bitCast(@as(f64, 16.0)), @bitCast(@as(f64, 64.0)), @bitCast(@as(f64, 0.25)) };
            m.regs.ymm[10] = .{ 0x0000_0003_ffff_fffd, 7, 0x100, 0x8000 };
            m.regs.gpr[state.RCX] = 2000;
            m.regs.mxcsr = csr;
        }
        const a = run(&ms[0], 100000);
        const b = runRef(&ms[1], 100000);
        try expectSame(&ms[0], &ms[1], a, b);
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        if (jc.enabled) {
            try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
            if (ms[0].cpu.priv.jit.handbacks > 4) {
                std.debug.print("mxcsr={x}: {} hand-backs, {} entries\n", .{ csr, ms[0].cpu.priv.jit.handbacks, ms[0].cpu.priv.jit.entries });
                return error.TestUnexpectedResult;
            }
        }
    }
}

test "x64 jit vecf: changing sticky PE at a packed loop checks both halves when clear" {
    const one: u64 = 0x3f80_0000_3f80_0000;
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| m.code(0x10000, &.{
            0xc5, 0xfc, 0x59, 0xc1, // vmulps ymm0, ymm0, ymm1
            0xc5, 0xfc, 0x58, 0xc2, // vaddps ymm0, ymm0, ymm2
            0xff, 0xc9, 0x75, 0xf4, // dec ecx; jnz loop
            0xcc,
        });
        // Reuse the compiled code. Just one lane has an inexact operation.
        for ([_]usize{ 0, 3 }) |word| for ([_]bool{ false, true }) |mul| for ([_]u32{ 0x1fa0, 0x1f80, 0x0f80, 0x1fa0 }) |csr| {
            for (&ms) |*m| {
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RCX] = 16;
                m.regs.mxcsr = csr;
                m.regs.ymm[0] = @splat(one);
                m.regs.ymm[1] = @splat(one);
                m.regs.ymm[2] = @splat(0);
                if (mul) {
                    m.regs.ymm[0][word] += 1;
                    m.regs.ymm[1][word] += 1;
                } else {
                    m.regs.ymm[2][word] = 0x3380_0000; // 1 + 2^-24
                }
                m.cpu.icount = 0;
            }
            const actual = run(&ms[0], 128);
            try expectSame(&ms[0], &ms[1], actual, runRef(&ms[1], 128));
        };
        if (jc.enabled) try t.expect(ms[0].cpu.priv.jit.entries != 0);
    }
}

test "x64 jit vecf: FP guard hoisting adapts to MXCSR level transitions" {
    // Packed + scalar FP loop exercising Level 1 (PE=1 hoisted) -> Level 2
    // (PE=0 exact check) -> non-default rounding/unmasked -> denormal input,
    // plus chained known-normal propagation (vmulps -> vaddps -> vsqrtps).
    const code = comptime blk: {
        var c = [_]u8{
            0xc5, 0xfc, 0x59, 0xc1, // vmulps ymm0, ymm0, ymm1
            0xc5, 0xfc, 0x58, 0xc2, // vaddps ymm0, ymm0, ymm2
            0xc5, 0xfc, 0x51, 0xc0, // vsqrtps ymm0, ymm0
            0xc5, 0xe3, 0x58, 0xdc, // vaddsd xmm3, xmm3, xmm4
            0xff, 0xc9, 0x75, 0x00, // dec ecx; jnz loop
            0xcc,
        };
        c[c.len - 2] = @bitCast(@as(i8, -@as(i8, c.len - 1)));
        break :blk c;
    };
    const one_f32: u64 = 0x3f80_0000_3f80_0000;
    const inexact_f32: u64 = 0x3f80_0001_3f80_0001;
    const denorm_f32: u64 = 0x0000_0001_3f80_0000;
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| m.code(0x10000, &code);
        const cases = [_]struct { csr: u32, y1: u64, y2: u64, iters: u64 }{
            .{ .csr = 0x1fa0, .y1 = inexact_f32, .y2 = one_f32, .iters = 40 },
            .{ .csr = 0x1f80, .y1 = inexact_f32, .y2 = one_f32, .iters = 16 },
            .{ .csr = 0x3f80, .y1 = inexact_f32, .y2 = one_f32, .iters = 8 },
            .{ .csr = 0x1fa0, .y1 = denorm_f32, .y2 = one_f32, .iters = 8 },
            .{ .csr = 0x1fa0, .y1 = one_f32, .y2 = one_f32, .iters = 40 },
        };
        for (cases) |cs| {
            for (&ms) |*m| {
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RCX] = cs.iters;
                m.regs.mxcsr = cs.csr;
                m.regs.ymm[0] = @splat(one_f32);
                m.regs.ymm[1] = @splat(cs.y1);
                m.regs.ymm[2] = @splat(cs.y2);
                m.regs.ymm[3] = .{ @bitCast(@as(f64, 1.25)), 0, 0, 0 };
                m.regs.ymm[4] = .{ @bitCast(@as(f64, 0.375)), 0, 0, 0 };
                m.cpu.icount = 0;
            }
            const a = run(&ms[0], 10000);
            const b = runRef(&ms[1], 10000);
            try expectSame(&ms[0], &ms[1], a, b);
            try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        }
        if (jc.enabled) {
            try t.expect(ms[0].cpu.priv.jit.entries != 0);
            try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
        }
    }
}

test "x64 jit vecf: FP entry checks relevel across MXCSR changes and respect LDMXCSR" {
    // Part 1: compile at Level 2 (0x1fbf), then re-enter under 0x1fa0, 0x1f80,
    // RTZ (0x7f80), and FTZ (0x9fa0) — fpEntry must hand back when MXCSR drops.
    const loop_code = [_]u8{
        0xc5, 0xfd, 0x59, 0xc1, // vmulpd ymm0, ymm0, ymm1
        0xc5, 0xfd, 0x58, 0xc2, // vaddpd ymm0, ymm0, ymm2
        0xff, 0xc9, 0x75, 0xf4, // dec ecx; jnz loop
        0xcc,
    };
    {
        // Freed before part 2: compiled machines share the table slots.
        var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| m.code(0x10000, &loop_code);
        for ([_]u32{ 0x1fbf, 0x1fa0, 0x1f80, 0x7f80, 0x9fa0, 0x1fbf }) |csr| {
            for (&ms) |*m| {
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RCX] = 20;
                m.regs.mxcsr = csr;
                m.regs.ymm[0] = @splat(@bitCast(@as(f64, 1.1)));
                m.regs.ymm[1] = @splat(@bitCast(@as(f64, 1.0001)));
                m.regs.ymm[2] = @splat(@bitCast(@as(f64, 0.3)));
                m.cpu.icount = 0;
            }
            const actual = run(&ms[0], 500);
            try expectSame(&ms[0], &ms[1], actual, runRef(&ms[1], 500));
            try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), actual);
        }
        if (jc.enabled) {
            try t.expect(ms[0].cpu.priv.jit.entries != 0);
            try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
        }
    }

    // Part 2: LDMXCSR inside the block changes rounding mode to RTZ before ADDSD;
    // writesFpEnv must prevent fpEntry from assuming the entry MXCSR still holds.
    const ldmxcsr_code = [_]u8{
        0x0f, 0xae, 0x13, // ldmxcsr [rbx]
        0xf2, 0x0f, 0x58, 0xc1, // addsd xmm0, xmm1
        0xcc,
    };
    var ms2: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
    defer for (&ms2) |*m| m.deinit();
    for (&ms2) |*m| {
        const page = m.mapPage(0x20000, PTE_R);
        std.mem.writeInt(u32, page[0..4], 0x7fa0, .little); // RTZ + PE
        m.code(0x10000, &ldmxcsr_code);
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RBX] = 0x20000;
        m.regs.mxcsr = 0x1fbf;
        m.regs.ymm[0][0] = @bitCast(@as(f64, 1.0));
        m.regs.ymm[1][0] = 0x3cb0_0000_0000_0001; // rounds up under RNE, truncates under RTZ
    }
    const a2 = run(&ms2[0], 64);
    try expectSame(&ms2[0], &ms2[1], a2, runRef(&ms2[1], 64));
    try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a2);
}
