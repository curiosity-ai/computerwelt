// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa
//
// The forms of ops_h.zig (PCLMULQDQ, PCMPxSTRx, SHA1, AESKEYGENASSIST,
// DPPS/DPPD, PHMINPOSUW, MPSADBW, F16C, RCP/RSQRT, PHADD/PHSUB, the masked
// moves, MASKMOVDQU, the gathers, LDMXCSR and STMXCSR), legacy and VEX, register and memory, i386
// and x86-64, compared with the reference executor over edge values, MXCSR
// states and operands in unmapped, read-only and split pages, and loops
// that must run without hand-backs.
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
    for ([_]u64{ 0x20000, 0x22000 }) |va| {
        const pa = a.mapPage(va, PTE_R);
        const pb = b.mapPage(va, PTE_R);
        if (!std.mem.eql(u8, pa, pb)) {
            std.debug.print("memory mismatch at {x}\n", .{va});
            return error.TestUnexpectedResult;
        }
    }
}

const f32_edges = [_]u32{
    0,           0x8000_0000, 0x3f80_0000, 0x4000_0000, 0xc040_0000, 0x3fc0_0000, 0x3f80_0001, 0x7f7f_ffff,
    0x0080_0000, 0x0080_0001, 1,           0x007f_ffff, 0x8000_0001, 0xbf80_0000, 0x7f80_0000, 0xff80_0000,
    0x7fc0_0001, 0x7fa0_0001, 0xffc0_0000, 0x4780_0000, 0x477f_e000, 0x477f_f000, 0x3880_0000, 0x3380_0000,
    0x3300_0000, 0x3f00_0000, 0x4b00_0001, 0x5f00_0000, 0x7fff_ffff, 0x0000_0003, 0xffff_fffd, 0x3c00_3c00,
};

const f64_edges = [_]u64{
    0,                     0x8000_0000_0000_0000, 0x3ff0_0000_0000_0000, 0xc008_0000_0000_0000, 0x3ff0_0000_0000_0001,
    0x7fef_ffff_ffff_ffff, 0x0010_0000_0000_0000, 1,                     0x7ff0_0000_0000_0000, 0x7ff8_0000_0000_0001,
    0x7ff4_0000_0000_0001, 0xfff8_0000_0000_0000, 0x3fe0_0000_0000_0000,
};

const f16_edges = [_]u16{ 0, 0x8000, 0x3c00, 0xbc00, 0x7bff, 0x0400, 0x0001, 0x03ff, 0x7c00, 0xfc00, 0x7e00, 0x7d00, 0xfe01, 0x3555, 0x8001 };

/// A qword of float edges (f32, f64, f16) or random bits.
fn lane(r: std.Random) u64 {
    return switch (r.uintLessThan(u8, 8)) {
        0, 1 => @as(u64, f32_edges[r.uintLessThan(usize, f32_edges.len)]) | (@as(u64, f32_edges[r.uintLessThan(usize, f32_edges.len)]) << 32),
        2 => f64_edges[r.uintLessThan(usize, f64_edges.len)],
        3 => blk: {
            var v: u64 = 0;
            for (0..4) |i| v |= @as(u64, f16_edges[r.uintLessThan(usize, f16_edges.len)]) << @intCast(i * 16);
            break :blk v;
        },
        4 => @as(u64, @as(u32, @bitCast(@as(f32, @floatFromInt(r.intRangeAtMost(i32, -64, 64))) * 0.5))) | (@as(u64, @as(u32, @bitCast(@as(f32, @floatFromInt(r.intRangeAtMost(i32, -64, 64)))))) << 32),
        else => r.int(u64),
    };
}

/// A qword of string bytes (PCMPxSTRx): a small alphabet with NULs.
fn strLane(r: std.Random) u64 {
    const alphabet = [_]u8{ 0, 'a', 'b', 'c', 'z', 0x80, 0xff, 0x7f, 'a', 'b' };
    var v: u64 = 0;
    for (0..8) |i| {
        const b: u8 = if (r.uintLessThan(u8, 12) == 0) r.int(u8) else alphabet[r.uintLessThan(usize, alphabet.len)];
        v |= @as(u64, b) << @intCast(i * 8);
    }
    // mostly few NULs: the strings run on
    if (r.boolean()) v |= 0x0101_0101_0101_0101 & ~(v & 0x0101_0101_0101_0101);
    return v;
}

/// MXCSR states: default, sticky PE, all flags, DAZ, FTZ with PE, round
/// down, PE unmasked, IE unmasked.
const csrs = [_]u32{ 0x1f80, 0x1fa0, 0x1fbf, 0x1fc0, 0x9fa0, 0x3f80, 0x0f80, 0x1f00 };

const Map = enum(u8) { of = 1, of38 = 2, of3a = 3 };

const Kind = enum { plain, str, mask, gather, csr, maskmov };

const Form = struct {
    map: Map,
    op: u8,
    pp: u2,
    legacy: bool = true,
    vex: bool = true,
    l256: bool = false,
    unary: bool = false,
    /// both W
    any_w: bool = false,
    w: u1 = 0,
    imm: ?[]const u8 = null,
    reg: bool = true,
    mem: bool = true,
    kind: Kind = .plain,
    /// the ModR/M byte of the memory form (else [rbx]), and a SIB byte
    modrm_mem: u8 = 0x03,
    sib: ?u8 = null,
};

const imm_pclmul = [_]u8{ 0x00, 0x01, 0x10, 0x11 };
const imm_str = [_]u8{ 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x08, 0x0c, 0x0d, 0x12, 0x18, 0x1a, 0x30, 0x3a, 0x40, 0x44, 0x4c, 0x70, 0x7c, 0x0f };
const imm_sha = [_]u8{ 0, 1, 2, 3 };
const imm_any = [_]u8{ 0x00, 0x1b, 0x4e, 0xb1, 0xe4, 0xff, 0x93, 0x72, 0x31, 0xf1 };
const imm_mpsad = [_]u8{ 0, 1, 2, 3, 4, 5, 6, 7, 0x2d, 0x38 };
const imm_ph = [_]u8{ 0, 1, 2, 3, 4, 7 };

const forms = [_]Form{
    .{ .map = .of3a, .op = 0x44, .pp = 1, .imm = &imm_pclmul },
    .{ .map = .of3a, .op = 0x60, .pp = 1, .unary = true, .imm = &imm_str, .any_w = true, .kind = .str },
    .{ .map = .of3a, .op = 0x61, .pp = 1, .unary = true, .imm = &imm_str, .any_w = true, .kind = .str },
    .{ .map = .of3a, .op = 0x62, .pp = 1, .unary = true, .imm = &imm_str, .any_w = true, .kind = .str },
    .{ .map = .of3a, .op = 0x63, .pp = 1, .unary = true, .imm = &imm_str, .any_w = true, .kind = .str },
    .{ .map = .of3a, .op = 0xcc, .pp = 0, .vex = false, .imm = &imm_sha },
    .{ .map = .of38, .op = 0xc8, .pp = 0, .vex = false },
    .{ .map = .of38, .op = 0xc9, .pp = 0, .vex = false },
    .{ .map = .of38, .op = 0xca, .pp = 0, .vex = false },
    .{ .map = .of3a, .op = 0xdf, .pp = 1, .unary = true, .imm = &imm_any },
    .{ .map = .of3a, .op = 0x40, .pp = 1, .l256 = true, .imm = &imm_any },
    .{ .map = .of3a, .op = 0x41, .pp = 1, .imm = &imm_any },
    .{ .map = .of38, .op = 0x41, .pp = 1, .unary = true },
    .{ .map = .of3a, .op = 0x42, .pp = 1, .l256 = true, .imm = &imm_mpsad },
    .{ .map = .of38, .op = 0x13, .pp = 1, .legacy = false, .l256 = true, .unary = true },
    .{ .map = .of3a, .op = 0x1d, .pp = 1, .legacy = false, .l256 = true, .unary = true, .imm = &imm_ph },
    .{ .map = .of38, .op = 0x2c, .pp = 1, .legacy = false, .l256 = true, .reg = false, .kind = .mask },
    .{ .map = .of38, .op = 0x2d, .pp = 1, .legacy = false, .l256 = true, .reg = false, .kind = .mask },
    .{ .map = .of38, .op = 0x2e, .pp = 1, .legacy = false, .l256 = true, .reg = false, .kind = .mask },
    .{ .map = .of38, .op = 0x2f, .pp = 1, .legacy = false, .l256 = true, .reg = false, .kind = .mask },
    .{ .map = .of38, .op = 0x8c, .pp = 1, .legacy = false, .l256 = true, .reg = false, .any_w = true, .kind = .mask },
    .{ .map = .of38, .op = 0x8e, .pp = 1, .legacy = false, .l256 = true, .reg = false, .any_w = true, .kind = .mask },
    .{ .map = .of, .op = 0xf7, .pp = 1, .unary = true, .mem = false, .kind = .maskmov },
    // gathers: [rbx + xmm3 * scale + disp8] (SIB scale 1, 4, 8)
    .{ .map = .of38, .op = 0x90, .pp = 1, .legacy = false, .l256 = true, .reg = false, .any_w = true, .kind = .gather, .modrm_mem = 0x44, .sib = 0x1b },
    .{ .map = .of38, .op = 0x91, .pp = 1, .legacy = false, .l256 = true, .reg = false, .any_w = true, .kind = .gather, .modrm_mem = 0x04, .sib = 0x9b },
    .{ .map = .of38, .op = 0x92, .pp = 1, .legacy = false, .l256 = true, .reg = false, .any_w = true, .kind = .gather, .modrm_mem = 0x04, .sib = 0xdb },
    .{ .map = .of38, .op = 0x93, .pp = 1, .legacy = false, .l256 = true, .reg = false, .any_w = true, .kind = .gather, .modrm_mem = 0x44, .sib = 0x5b },
    // LDMXCSR, STMXCSR [rbx]
    .{ .map = .of, .op = 0xae, .pp = 0, .unary = true, .reg = false, .kind = .csr, .modrm_mem = 0x13 },
    .{ .map = .of, .op = 0xae, .pp = 0, .unary = true, .reg = false, .kind = .csr, .modrm_mem = 0x1b },
    // RSQRTPS, RCPPS, RSQRTSS, RCPSS
    .{ .map = .of, .op = 0x52, .pp = 0, .l256 = true, .unary = true },
    .{ .map = .of, .op = 0x53, .pp = 0, .l256 = true, .unary = true },
    .{ .map = .of, .op = 0x52, .pp = 2 },
    .{ .map = .of, .op = 0x53, .pp = 2 },
    // PHADDW/D/SW, PHSUBW/D/SW
    .{ .map = .of38, .op = 0x01, .pp = 1, .l256 = true },
    .{ .map = .of38, .op = 0x02, .pp = 1, .l256 = true },
    .{ .map = .of38, .op = 0x03, .pp = 1, .l256 = true },
    .{ .map = .of38, .op = 0x05, .pp = 1, .l256 = true },
    .{ .map = .of38, .op = 0x06, .pp = 1, .l256 = true },
    .{ .map = .of38, .op = 0x07, .pp = 1, .l256 = true },
};

/// dst (reg field) 0, VEX vvvv 1, r/m 2 or the memory operand.
fn encode(buf: []u8, f: Form, vex: bool, l: u1, w: u1, is_mem: bool, imm: ?u8) usize {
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
    n += 1;
    if (is_mem) {
        buf[n] = f.modrm_mem;
        n += 1;
        if (f.sib) |s| {
            buf[n] = s;
            n += 1;
        }
        // disp8
        if (f.modrm_mem & 0xc0 == 0x40) {
            buf[n] = 0xf8;
            n += 1;
        }
    } else {
        buf[n] = 0xc2;
        n += 1;
    }
    if (imm) |v| {
        buf[n] = v;
        n += 1;
    }
    return n;
}

/// Operand addresses: aligned, misaligned, split into an unmapped page,
/// unmapped, read-only, the end of the page.
const addrs = [_]u64{ 0x20040, 0x20048, 0x20ff8, 0x30000, 0x22040, 0x20fe0, 0x20044 };

fn setup(m: *Machine, compat: bool, f: Form, addr: u64, csr: u32, flags: u64, regs: [4][4]u64, data: []const u8, gpr0: u64, gpr2: u64) void {
    const page = m.mapPage(0x20000, PTE_R | PTE_W);
    @memset(page, 0x5a);
    @memcpy(page[0x100..][0..data.len], data);
    if (addr < 0x21000) {
        const off: usize = @intCast(addr - 0x20000);
        const room = @min(@as(usize, 32), 0x1000 - off);
        @memcpy(page[off..][0..room], data[0..room]);
    }
    const ro = m.mapPage(0x22000, PTE_R);
    @memset(ro, 0x3c);
    @memcpy(ro[0x40..][0..32], data[0..32]);
    m.regs.rip = 0x10000;
    m.regs.mxcsr = csr;
    m.regs.rflags = flags;
    for (0..4) |i| m.regs.ymm[i] = regs[i];
    const mask: u64 = if (compat) 0xffff_ffff else std.math.maxInt(u64);
    m.regs.gpr[0] = gpr0 & mask;
    m.regs.gpr[2] = gpr2 & mask;
    m.regs.gpr[state.RBX] = addr;
    m.regs.gpr[state.RDI] = addr;
    _ = f;
}

test "x64 jit vech: helper forms match the reference over edge values, MXCSR states and faults" {
    var prng = std.Random.DefaultPrng.init(0x7665_6368);
    const r = prng.random();
    const iters: usize = 12;
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        const initial = ms[0].regs;
        var compiled_forms: usize = 0;
        for (forms) |f| for ([_]bool{ false, true }) |vex| for ([_]u1{ 0, 1 }) |l| for ([_]bool{ false, true }) |is_mem| for ([_]u1{ 0, 1 }) |w0| {
            if (vex and !f.vex or !vex and !f.legacy) continue;
            if (l == 1 and (!vex or !f.l256)) continue;
            if (is_mem and !f.mem or !is_mem and !f.reg) continue;
            if (w0 == 1 and !f.any_w) continue;
            const w: u1 = if (f.any_w) (if (compat and !vex) 0 else w0) else if (vex) f.w else 0;
            if (w0 == 1 and w == 0) continue;
            const imms: []const u8 = f.imm orelse &.{0};
            for (imms) |imm| {
                var code: [16]u8 = undefined;
                const n = encode(&code, f, vex, l, w, is_mem, if (f.imm != null) imm else null);
                code[n] = 0xcc;
                for (&ms) |*m| m.code(0x10000, code[0 .. n + 1]);
                compiled_forms += 1;
                for (0..iters) |it| for (csrs, 0..) |csr, ci| {
                    if (is_mem and ci % 2 == 1) continue;
                    const addr = if (is_mem or f.kind == .maskmov) addrs[(it + ci) % addrs.len] else 0x20040;
                    var regs: [4][4]u64 = undefined;
                    for (&regs) |*v| for (v) |*q| {
                        q.* = if (f.kind == .str) strLane(r) else lane(r);
                    };
                    var data: [64]u8 = undefined;
                    for (0..8) |i| std.mem.writeInt(u64, data[i * 8 ..][0..8], if (f.kind == .str) strLane(r) else lane(r), .little);
                    switch (f.kind) {
                        // masks: none, all, or random signs
                        .mask, .gather, .maskmov => switch (it % 4) {
                            0 => regs[if (f.kind == .maskmov) 2 else 1] = @splat(0),
                            1 => regs[if (f.kind == .maskmov) 2 else 1] = @splat(std.math.maxInt(u64)),
                            else => {},
                        },
                        // a valid MXCSR most of the time
                        .csr => if (it % 4 != 3) std.mem.writeInt(u32, data[0..4], csrs[r.uintLessThan(usize, csrs.len)] ^ (r.int(u32) & 0xffff & ~@as(u32, 0x40)), .little),
                        else => {},
                    }
                    if (f.kind == .gather) {
                        // indices into the page at 0x20100 (rbx = 0x20108 - 8): in-page,
                        // across its end or far
                        for (0..8) |i| {
                            const v: u32 = switch (r.uintLessThan(u8, 10)) {
                                0 => 0x3fe,
                                1 => 0x7fff_fff0,
                                2 => 0xffff_fff0,
                                else => r.uintLessThan(u32, 0x20),
                            };
                            const sh: u6 = @intCast((i & 1) * 32);
                            regs[3][i >> 1] = (regs[3][i >> 1] & ~(@as(u64, 0xffff_ffff) << sh)) | (@as(u64, v) << sh);
                        }
                        if (r.boolean()) {
                            for (0..4) |i| regs[3][i] = @as(u64, @as(u32, @truncate(regs[3][i])));
                        }
                    }
                    const gpr0: u64 = switch (r.uintLessThan(u8, 6)) {
                        0 => r.int(u64),
                        1 => @bitCast(@as(i64, -r.intRangeAtMost(i64, 0, 20))),
                        else => r.uintLessThan(u64, 20),
                    };
                    const gpr2: u64 = switch (r.uintLessThan(u8, 6)) {
                        0 => r.int(u64),
                        1 => @bitCast(@as(i64, -r.intRangeAtMost(i64, 0, 20))),
                        else => r.uintLessThan(u64, 20),
                    };
                    const gaddr: u64 = if (f.kind == .gather) (if (it % 5 == 4) 0x20ff0 else 0x20108) else addr;
                    for (&ms) |*m| {
                        m.regs = initial;
                        setup(m, compat, f, gaddr, csr, 0x202 | (if (it & 1 != 0) @as(u64, 0x8d5) else 0), regs, &data, gpr0, gpr2);
                    }
                    const a = run(&ms[0], 100);
                    const b = runRef(&ms[1], 100);
                    expectSame(&ms[0], &ms[1], a, b) catch |err| {
                        std.debug.print("vech compat={} vex={} L={} W={} mem={} code={x} mxcsr={x} addr={x}\n  in: {any}\n  data: {any}\n", .{ compat, vex, l, w, is_mem, code[0..n], csr, gaddr, regs, data });
                        return err;
                    };
                };
            }
        };
        try t.expect(compiled_forms > 150);
        if (jc.enabled) try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
    }
}

test "x64 jit vech: every form runs compiled on ordinary values" {
    // <op>; jmp <op>: a compiled self-loop until the budget runs out, which
    // hands back only if the op does (a memory operand: once for the first
    // TLB miss; a gather: once, its helper sees the TLB only).
    if (!jc.enabled) return;
    var bad: usize = 0;
    for ([_]bool{ false, true }) |compat| for (forms) |f| for ([_]bool{ false, true }) |vex| for ([_]u1{ 0, 1 }) |l| for ([_]bool{ false, true }) |is_mem| {
        if (vex and !f.vex or !vex and !f.legacy) continue;
        if (l == 1 and (!vex or !f.l256)) continue;
        if (is_mem and !f.mem or !is_mem and !f.reg) continue;
        const w: u1 = if (vex) f.w else 0;
        var code: [16]u8 = undefined;
        const n = encode(&code, f, vex, l, w, is_mem, if (f.imm) |i| i[i.len / 2] else null);
        code[n] = 0xeb;
        code[n + 1] = @bitCast(@as(i8, -@as(i8, @intCast(n + 2))));
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        m.code(0x10000, code[0 .. n + 2]);
        const page = m.mapPage(0x20000, PTE_R | PTE_W);
        const v: u64 = 0x3fc0_0000_3fc0_0000;
        for (0..64) |i| std.mem.writeInt(u64, page[i * 8 ..][0..8], v, .little);
        std.mem.writeInt(u32, page[0x40..][0..4], 0x1fa0, .little);
        m.regs.rip = 0x10000;
        m.regs.mxcsr = 0x1fa0;
        m.regs.gpr[state.RBX] = if (f.kind == .gather) 0x20108 else 0x20040;
        m.regs.gpr[state.RDI] = 0x20040;
        m.regs.gpr[state.RAX] = 5;
        m.regs.gpr[state.RDX] = 7;
        for (0..4) |i| m.regs.ymm[i] = @splat(v);
        m.regs.ymm[3] = .{ 0x0000_0004_0000_0000, 0x0000_000c_0000_0008, 0x10, 0x14 };
        _ = run(&m, 200);
        if (m.cpu.priv.jit.handbacks > @intFromBool(is_mem or f.kind == .maskmov) or m.cpu.priv.jit.fails != 0) {
            std.debug.print("vech form compat={} vex={} L={} mem={} code={x}: {} hand-backs, {} entries\n", .{ compat, vex, l, is_mem, code[0..n], m.cpu.priv.jit.handbacks, m.cpu.priv.jit.entries });
            bad += 1;
        }
    };
    try t.expectEqual(@as(usize, 0), bad);
}

test "x64 jit vech: string and CRC loops stay compiled" {
    // loop: pcmpistri xmm1, [rbx], 0x0c; pclmulqdq xmm2, xmm3, 0x11;
    // vpgatherdd xmm4, [rbx + xmm5 * 4], xmm6 (mask restored by
    // vpcmpeqd xmm6, xmm6, xmm6); vpmaskmovd xmm7, xmm6, [rbx];
    // stmxcsr [rbx + 0x40]; ldmxcsr [rbx + 0x40]; dec ebp; jnz loop; int3
    const code = comptime blk: {
        var c = [_]u8{
            0x66, 0x0f, 0x3a, 0x63, 0x0b, 0x0c, // pcmpistri xmm1, [rbx], 0x0c
            0x66, 0x0f, 0x3a, 0x44, 0xd3, 0x11, // pclmulqdq xmm2, xmm3, 0x11
            0xc5, 0xc9, 0x76, 0xf6, // vpcmpeqd xmm6, xmm6, xmm6
            0xc4, 0xe2, 0x49, 0x90, 0x24, 0xab, // vpgatherdd xmm4, [rbx + xmm5 * 4], xmm6
            0xc5, 0xc9, 0x76, 0xf6, // vpcmpeqd xmm6, xmm6, xmm6
            0xc4, 0xe2, 0x49, 0x8c, 0x3b, // vpmaskmovd xmm7, xmm6, [rbx]
            0x0f, 0xae, 0x5b, 0x40, // stmxcsr [rbx + 0x40]
            0x0f, 0xae, 0x53, 0x40, // ldmxcsr [rbx + 0x40]
            0xff, 0xcd, 0x75, 0x00, // dec ebp; jnz loop
            0xcc,
        };
        c[c.len - 2] = @bitCast(@as(i8, -@as(i8, c.len - 1)));
        break :blk c;
    };
    var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
    defer for (&ms) |*m| m.deinit();
    for (&ms) |*m| {
        m.code(0x10000, &code);
        const page = m.mapPage(0x20000, PTE_R | PTE_W);
        @memcpy(page[0..16], "hello, world\x00...");
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RBX] = 0x20000;
        m.regs.gpr[state.RBP] = 2000;
        m.regs.ymm[1] = .{ 0x6f6c, 0, 0, 0 };
        m.regs.ymm[2] = .{ 0x1234_5678_9abc_def0, 0x0fed_cba9_8765_4321, 0, 0 };
        m.regs.ymm[3] = .{ 0x8000_0000_0000_0001, 0xffff_0000_ffff_0000, 0, 0 };
        m.regs.ymm[5] = .{ 0x0000_0001_0000_0000, 0x0000_0003_0000_0002, 0, 0 };
    }
    const a = run(&ms[0], 100000);
    const b = runRef(&ms[1], 100000);
    try expectSame(&ms[0], &ms[1], a, b);
    try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
    if (jc.enabled) {
        try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
        if (ms[0].cpu.priv.jit.handbacks > 4) {
            std.debug.print("{} hand-backs, {} entries\n", .{ ms[0].cpu.priv.jit.handbacks, ms[0].cpu.priv.jit.entries });
            return error.TestUnexpectedResult;
        }
    }
}

test "x64 jit lane: PEXTR and EXTRACTPS to memory, PINSR from memory" {
    // loop: OP xmm1, [rbx + 5], imm; dec ebp; jnz loop; int3, at the start
    // of a page, across its end and before an unmapped one
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |vex| for ([_]u8{ 0x14, 0x15, 0x16, 0x17, 0x20, 0x22 }) |op| for ([_]bool{ false, true }) |wide| {
        if (wide and (compat or (op != 0x16 and op != 0x22))) continue;
        for ([_]u8{ 0, 3, 5, 14, 0xff }) |imm| for ([_]u64{ 0x20000, 0x20ffa, 0x22ffa }) |addr| {
            var code: [16]u8 = undefined;
            var n: usize = 0;
            if (vex) {
                // vvvv: xmm2 for PINSR
                const vvvv: u8 = if (op >= 0x20) 0x68 else 0x78;
                code[0..6].* = .{ 0xc4, 0xe3, @as(u8, if (wide) 0x80 else 0) | vvvv | 1, op, 0x4b, 5 };
                n = 6;
            } else {
                code[0] = 0x66;
                n = 1;
                if (wide) {
                    code[n] = 0x48;
                    n += 1;
                }
                code[n..][0..5].* = .{ 0x0f, 0x3a, op, 0x4b, 5 };
                n += 5;
            }
            code[n..][0..6].* = .{ imm, 0x83, 0xed, 0x01, 0x75, 0 };
            n += 6;
            code[n - 1] = @bitCast(-@as(i8, @intCast(n)));
            code[n] = 0xcc;
            n += 1;
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                m.code(0x10000, code[0..n]);
                for ([_]u64{ 0x20000, 0x21000, 0x22000 }) |va| {
                    for (m.mapPage(va, PTE_R | PTE_W), 0..) |*x, i| x.* = @truncate(i *% 37 +% (va >> 12));
                }
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RBX] = addr;
                m.regs.gpr[state.RBP] = 20;
                for (0..4) |i| m.regs.ymm[i] = .{ 0x1122_3344_5566_7788 +% i, 0x99aa_bbcc_ddee_ff01, 0x1234 +% i, 0x5678 };
            }
            const a = run(&ms[0], 1000);
            const b = runRef(&ms[1], 1000);
            expectSame(&ms[0], &ms[1], a, b) catch |err| {
                std.debug.print("lane compat={} vex={} op={x} wide={} imm={x} addr={x}\n", .{ compat, vex, op, wide, imm, addr });
                return err;
            };
            if (jc.enabled) try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
            if (jc.enabled and addr == 0x20000 and ms[0].cpu.priv.jit.handbacks > 3) {
                std.debug.print("lane compat={} vex={} op={x} wide={}: {} hand-backs\n", .{ compat, vex, op, wide, ms[0].cpu.priv.jit.handbacks });
                return error.TestUnexpectedResult;
            }
        };
    };
}
