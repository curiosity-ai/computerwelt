// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
//
// Scalar SSE/AVX float ops the JIT compiles (SQRT, MIN, MAX, CMP, CVTSI2SS/SD,
// the VEX arithmetic memory forms) and the FTZ/DAZ-tolerant MXCSR guard,
// each compared with the reference executor over edge inputs and MXCSR
// states, and loops that must run without hand-backs.
const std = @import("std");
const t = std.testing;
const kw = @import("kw_h");
const jc = @import("../../emu/jitcore.zig");
const state = @import("../state.zig");
const xrun = @import("../run.zig");
const base = @import("tests.zig");
const tier = @import("../tier.zig");
const xops = @import("../ops.zig");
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

fn expectSame(a: *const Machine, b: *const Machine, ev_a: u32, ev_b: u32) !void {
    if (ev_a != ev_b or a.cpu.ev.access != b.cpu.ev.access or a.cpu.ev.addr != b.cpu.ev.addr or a.cpu.icount != b.cpu.icount) {
        std.debug.print("event mismatch: tier=({},{x},ic={}) ref=({},{x},ic={})\n", .{ ev_a, a.cpu.ev.addr, a.cpu.icount, ev_b, b.cpu.ev.addr, b.cpu.icount });
        return error.TestUnexpectedResult;
    }
    if (!std.mem.eql(u8, std.mem.asBytes(&a.regs), std.mem.asBytes(&b.regs))) {
        std.debug.print("regs mismatch at rip={x}/{x}: mxcsr=({x},{x})\n", .{ a.regs.rip, b.regs.rip, a.regs.mxcsr, b.regs.mxcsr });
        for (0..16) |i| {
            if (a.regs.gpr[i] != b.regs.gpr[i]) std.debug.print("  gpr[{}]: tier={x} ref={x}\n", .{ i, a.regs.gpr[i], b.regs.gpr[i] });
            if (!std.mem.eql(u64, &a.regs.ymm[i], &b.regs.ymm[i])) std.debug.print("  ymm[{}]: tier={any} ref={any}\n", .{ i, a.regs.ymm[i], b.regs.ymm[i] });
        }
        return error.TestUnexpectedResult;
    }
}

const f64_edges = [_]u64{
    0,                  0x8000_0000_0000_0000, 0x3ff0_0000_0000_0000, 0x4000_0000_0000_0000, 0x4010_0000_0000_0000,
    0x4022_0000_0000_0000, 0x3ff0_0000_0000_0001, 0x7fef_ffff_ffff_ffff, 0x0010_0000_0000_0000, 0x0010_0000_0000_0001,
    1,                  0x000f_ffff_ffff_ffff, 0x8000_0000_0000_0001, 0xbff0_0000_0000_0000, 0x7ff0_0000_0000_0000,
    0xfff0_0000_0000_0000, 0x7ff8_0000_0000_0001, 0x7ff4_0000_0000_0001, 0xfff8_0000_0000_0000, 0x8010_0000_0000_0000,
    @bitCast(@as(f64, 4503599761588225.0)), // (2^26+1)^2: exact root
    @bitCast(@as(f64, 9007199136250225.0)), // 94906265^2: exact root, widest odd part
    @bitCast(@as(f64, 9007199136250224.0)),
    0x0020_0000_0000_0000, 0x3fe0_0000_0000_0000,
};

const f32_edges = [_]u64{
    0,          0x8000_0000, 0x3f80_0000, 0x4000_0000, 0x4080_0000, 0x4110_0000, 0x3f80_0001, 0x7f7f_ffff,
    0x0080_0000, 0x0080_0001, 1,          0x007f_ffff, 0x8000_0001, 0xbf80_0000, 0x7f80_0000, 0xff80_0000,
    0x7fc0_0001, 0x7fa0_0001, 0xffc0_0000, 0x8080_0000, 0x4b80_0001, 0x4c00_0000, 0x0100_0000, 0x3f00_0000,
};

const int_edges = [_]u64{
    0,                     1,                     0xffff_ffff_ffff_ffff, 0x7fff_ffff,           0x8000_0000,
    0x0100_0001,           0x0100_0000,           0xffff_ffff_feff_ffff, 0x0020_0000_0000_0001, 0x0020_0000_0000_0000,
    0x8000_0000_0000_0000, 0x7fff_ffff_ffff_ffff, 0x0000_0001_2345_6789, 0xffff_ffff_ffff_fffd, 0xffff_ffff,
};

/// MXCSR states: defaults, sticky PE, all flags, DAZ, FTZ and both (with
/// and without PE), each rounding mode, and each exception unmasked.
const csrs = [_]u32{ 0x1f80, 0x1fa0, 0x1fbf, 0x1fc0, 0x9f80, 0x9fc0, 0x9fe0, 0x1fe2, 0x3f80, 0x5f80, 0x7f80, 0xffc0, 0x1f00, 0x1e80, 0x1d80, 0x1b80, 0x1780, 0x0f80 };

/// The encoding of op `opcode` with dst xmm0, VEX vvvv xmm1, and r/m `modrm`
/// (register 2, or memory): legacy F3/F2 [REX.W] 0F op, or VEX (C4 when W).
fn encode(buf: []u8, vex: bool, wide: bool, w: bool, opcode: u8, modrm: u8) usize {
    const pp: u8 = if (wide) 3 else 2;
    if (vex) {
        if (w) {
            buf[0..5].* = .{ 0xc4, 0xe1, 0x80 | ((~@as(u8, 1) & 15) << 3) | pp, opcode, modrm };
            return 5;
        }
        buf[0..4].* = .{ 0xc5, 0x80 | ((~@as(u8, 1) & 15) << 3) | pp, opcode, modrm };
        return 4;
    }
    var n: usize = 0;
    buf[n] = if (wide) 0xf2 else 0xf3;
    n += 1;
    if (w) {
        buf[n] = 0x48;
        n += 1;
    }
    buf[n..][0..3].* = .{ 0x0f, opcode, modrm };
    return n + 3;
}

test "x64 jit fp: scalar SQRT, MIN, MAX, CMP and CVTSI2SS/SD match the reference over edge inputs and MXCSR states" {
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        const initial = ms[0].regs;
        for ([_]bool{ false, true }) |wide| for ([_]bool{ false, true }) |vex| for ([_]u8{ 0x51, 0x5d, 0x5f, 0x2a, 0xc2 }) |opcode| for ([_]bool{ false, true }) |w| for ([_]u8{ 0, 1, 2, 3, 4, 5, 6, 7, 0x0d, 0x4a, 0x08, 0x09, 0x0b, 0x0f, 0x13, 0x1c }) |imm| {
            if (w and opcode != 0x2a) continue;
            if (imm != 0 and opcode != 0xc2) continue;
            var code: [8]u8 = undefined;
            var n = encode(&code, vex, wide, w and !(compat and !vex), opcode, 0xc2);
            if (opcode == 0xc2) {
                code[n] = imm;
                n += 1;
            }
            code[n] = 0xcc;
            for (&ms) |*m| m.code(0x10000, code[0 .. n + 1]);
            const edges = if (opcode == 0x2a) &int_edges else if (wide) &f64_edges else &f32_edges;
            for (edges, 0..) |x, xi| for (csrs) |csr| {
                // the other operand: every edge for MIN/MAX, else one
                const ys = if (opcode == 0x5d or opcode == 0x5f or opcode == 0xc2) edges.len else 1;
                for (0..ys) |yi| {
                    for (&ms) |*m| {
                        m.regs = initial;
                        m.regs.rip = 0x10000;
                        m.regs.mxcsr = csr;
                        m.regs.rflags = 0x202;
                        for (0..3) |i| m.regs.ymm[i] = .{ 0xaaaaaaaa_55555555, 2 + i, 3 + i, 4 + i };
                        const y = edges[(xi + yi) % edges.len];
                        m.regs.ymm[1][0] = (if (wide) @as(u64, 0) else 0xbbbb6666_00000000) | (if (opcode == 0x2a) 0x3ff0_0000 else y);
                        m.regs.ymm[0][0] = (if (wide) @as(u64, 0) else 0xaaaa5555_00000000) | (if (opcode == 0x2a) 0x4000_0000 else y);
                        m.regs.ymm[2][0] = (if (wide) @as(u64, 0) else 0xcccc7777_00000000) | x;
                        m.regs.gpr[state.RDX] = if (compat) x & 0xffff_ffff else x;
                    }
                    const a = run(&ms[0], 100);
                    const b = runRef(&ms[1], 100);
                    expectSame(&ms[0], &ms[1], a, b) catch |err| {
                        std.debug.print("scalar fp compat={} wide={} vex={} w={} op={x} imm={x} x={x} y#{} mxcsr={x}\n", .{ compat, wide, vex, w, opcode, imm, x, yi, csr });
                        return err;
                    };
                }
            };
        };
        if (jc.enabled) try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
    }
}

test "x64 jit fp: scalar float memory forms match the reference, faults included" {
    // <op> xmm0, [rbx] (VEX: xmm0, xmm1, [rbx]); int3. Operand addresses:
    // mapped, misaligned, split into an unmapped page, unmapped.
    const addrs = [_]u64{ 0x20010, 0x20ff3, 0x20ffc, 0x30000 };
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        const initial = ms[0].regs;
        for ([_]bool{ false, true }) |wide| for ([_]bool{ false, true }) |vex| for ([_]u8{ 0x51, 0x5d, 0x5f, 0x58, 0x59, 0x5c, 0x5e, 0xc2 }) |opcode| {
            if (!vex and opcode >= 0x58 and opcode != 0x5d and opcode != 0x5f and opcode != 0xc2) continue; // legacy forms are load_v (tested elsewhere)
            var code: [8]u8 = undefined;
            var n = encode(&code, vex, wide, false, opcode, 0x03);
            if (opcode == 0xc2) {
                code[n] = 6; // NLE
                n += 1;
            }
            code[n] = 0xcc;
            for (&ms) |*m| {
                m.code(0x10000, code[0 .. n + 1]);
                _ = m.mapPage(0x20000, PTE_R | PTE_W);
            }
            const edges = if (wide) &f64_edges else &f32_edges;
            for (addrs) |addr| for (edges, 0..) |x, xi| for ([_]u32{ 0x1f80, 0x1fa0, 0x9fc0, 0x1f00 }) |csr| {
                for (&ms) |*m| {
                    const page = m.mapPage(0x20000, PTE_R | PTE_W);
                    if (addr < 0x21000) {
                        const off = addr - 0x20000;
                        const room = @min(@as(u64, 8), 0x1000 - off);
                        var bytes: [8]u8 = undefined;
                        std.mem.writeInt(u64, &bytes, x, .little);
                        @memcpy(page[off..][0..room], bytes[0..room]);
                    }
                    m.regs = initial;
                    m.regs.rip = 0x10000;
                    m.regs.mxcsr = csr;
                    m.regs.rflags = 0x202;
                    for (0..3) |i| m.regs.ymm[i] = .{ 0xaaaaaaaa_55555555, 2 + i, 3 + i, 4 + i };
                    const y = edges[(xi * 7 + 3) % edges.len];
                    m.regs.ymm[0][0] = (if (wide) @as(u64, 0) else 0xaaaa5555_00000000) | y;
                    m.regs.ymm[1][0] = (if (wide) @as(u64, 0) else 0xbbbb6666_00000000) | y;
                    m.regs.gpr[state.RBX] = addr;
                }
                const a = run(&ms[0], 100);
                const b = runRef(&ms[1], 100);
                expectSame(&ms[0], &ms[1], a, b) catch |err| {
                    std.debug.print("scalar fp memory compat={} wide={} vex={} op={x} addr={x} x={x} mxcsr={x}\n", .{ compat, wide, vex, opcode, addr, x, csr });
                    return err;
                };
            };
        };
        if (jc.enabled) try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
    }
}

test "x64 jit fp: scalar loops stay compiled under FTZ and DAZ" {
    // loop: mulsd xmm0, xmm1; addsd xmm0, xmm2; vsqrtsd xmm3, xmm3, xmm0;
    // vminsd xmm4, xmm3, xmm1; vmaxsd xmm5, xmm4, [rbx]; cvtsi2sd xmm6, ecx;
    // vsubsd xmm7, xmm6, [rbx]; dec ecx; jnz loop; int3
    const code = [_]u8{
        0xf2, 0x0f, 0x59, 0xc1, 0xf2, 0x0f, 0x58, 0xc2, 0xc5, 0xe3, 0x51, 0xd8,
        0xc5, 0xe3, 0x5d, 0xe1, 0xc5, 0xdb, 0x5f, 0x2b, 0xf2, 0x0f, 0x2a, 0xf1,
        0xc5, 0xcb, 0x5c, 0x3b, 0xff, 0xc9, 0x75, 0xe0, 0xcc,
    };
    for ([_]u32{ 0x1fa0, 0x1fe0, 0x9fa0, 0x9fe0 }) |csr| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            const page = m.mapPage(0x20000, PTE_R);
            std.mem.writeInt(u64, page[0..8], @bitCast(@as(f64, 0.25)), .little);
            m.code(0x10000, &code);
            m.regs.rip = 0x10000;
            m.regs.ymm[0][0] = @bitCast(@as(f64, 1.5));
            m.regs.ymm[1][0] = @bitCast(@as(f64, 0.75));
            m.regs.ymm[2][0] = @bitCast(@as(f64, 0.5));
            m.regs.ymm[3][0] = @bitCast(@as(f64, 2.0));
            m.regs.gpr[state.RBX] = 0x20000;
            m.regs.gpr[state.RCX] = 2000;
            m.regs.mxcsr = csr;
        }
        const a = run(&ms[0], 100000);
        const b = runRef(&ms[1], 100000);
        try expectSame(&ms[0], &ms[1], a, b);
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        if (jc.enabled) {
            try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
            // compiled: a few hand-backs at most (warm-up), not one per iteration
            if (ms[0].cpu.priv.jit.handbacks > 4) {
                std.debug.print("mxcsr={x}: {} hand-backs, {} entries\n", .{ csr, ms[0].cpu.priv.jit.handbacks, ms[0].cpu.priv.jit.entries });
                return error.TestUnexpectedResult;
            }
        }
    }
}

test "x64 jit fp: the decoded tier and no-SIMD calls run scalar float and MMX ops without decoding them again" {
    // Each instruction's copy in the block's raw bytes is changed after the
    // decode (the guest's code is not): a tier that decoded it again would
    // run the other instruction. The decoded tier (no compiles) runs the op
    // itself; compiled code runs it inline, or (without wasm SIMD) calls
    // opexec.jitGeneric, which runs it as the decoded tier does.
    const Case = struct { code: []const u8, at: usize, to: u8 };
    const cases = [_]Case{
        .{ .code = &.{ 0xf2, 0x0f, 0x51, 0xc2 }, .at = 2, .to = 0x58 }, // sqrtsd xmm0, xmm2 -> addsd
        .{ .code = &.{ 0xc5, 0xf3, 0x51, 0x03 }, .at = 2, .to = 0x58 }, // vsqrtsd xmm0, xmm1, [rbx] -> vaddsd
        .{ .code = &.{ 0xf2, 0x0f, 0x5d, 0x03 }, .at = 2, .to = 0x5f }, // minsd xmm0, [rbx] -> maxsd
        .{ .code = &.{ 0xf2, 0x48, 0x0f, 0x2a, 0xc2 }, .at = 3, .to = 0x51 }, // cvtsi2sd xmm0, rdx -> sqrtsd xmm0, xmm2
        .{ .code = &.{ 0xf2, 0x0f, 0xc2, 0xc2, 0x01 }, .at = 4, .to = 0x02 }, // cmpltsd -> cmplesd
        .{ .code = &.{ 0xc5, 0xf3, 0x58, 0x03 }, .at = 2, .to = 0x5c }, // vaddsd xmm0, xmm1, [rbx] -> vsubsd
        .{ .code = &.{ 0xf2, 0x0f, 0x58, 0xc2 }, .at = 2, .to = 0x5c }, // addsd xmm0, xmm2 -> subsd
        .{ .code = &.{ 0x0f, 0xd4, 0xc1 }, .at = 1, .to = 0xfb }, // paddq mm0, mm1 -> psubq
        .{ .code = &.{ 0x0f, 0xd4, 0x03 }, .at = 1, .to = 0xfb }, // paddq mm0, [rbx] -> psubq
        .{ .code = &.{ 0x0f, 0x73, 0xd1, 0x04 }, .at = 3, .to = 0x08 }, // psrlq mm1, 4 -> 8
        .{ .code = &.{ 0x0f, 0x7e, 0x03 }, .at = 2, .to = 0x0b }, // movd [rbx], mm0 -> [rbx], mm1
    };
    const tiers: []const bool = if (jc.enabled) &.{ false, true } else &.{false};
    for (cases) |tc| for (tiers) |compiled| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        if (jc.enabled and !compiled) ms[0].cpu.priv.jit.threshold = jc.never;
        for (&ms) |*m| {
            var code: [8]u8 = undefined;
            @memcpy(code[0..tc.code.len], tc.code);
            code[tc.code.len] = 0xcc;
            m.code(0x10000, code[0 .. tc.code.len + 1]);
            const page = m.mapPage(0x20000, PTE_R | PTE_W);
            std.mem.writeInt(u64, page[0..8], @bitCast(@as(f64, 16.0)), .little);
            m.regs.rip = 0x10000;
            m.regs.rflags = 0x202;
            m.regs.ymm[0][0] = @bitCast(@as(f64, 1.0));
            m.regs.ymm[1][0] = @bitCast(@as(f64, 2.0));
            m.regs.ymm[2][0] = @bitCast(@as(f64, 16.0));
            m.regs.gpr[state.RBX] = 0x20000;
            m.regs.gpr[state.RDX] = 9;
            m.regs.st[0].sig = 5;
            m.regs.st[1].sig = 0x30;
        }
        const block = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000);
        const raw: [*]u8 = @ptrCast(ms[0].cpu.opArena(xops.Op) + ms[0].cpu.opIndex(block.op) + block.n);
        try t.expectEqual(tc.code[tc.at], raw[tc.at]);
        raw[tc.at] = tc.to;
        const a = run(&ms[0], 100);
        const b = runRef(&ms[1], 100);
        expectSame(&ms[0], &ms[1], a, b) catch |err| {
            std.debug.print("raw copy {x} changed at {} to {x}, compiled={}\n", .{ tc.code, tc.at, tc.to, compiled });
            return err;
        };
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        // 16 at [rbx] stays unless the store ran
        if (tc.code[1] == 0x7e) try t.expectEqual(@as(u64, 5), std.mem.readInt(u64, ms[0].mapPage(0x20000, PTE_R | PTE_W)[0..8], .little) & 0xffff_ffff);
    };
}
