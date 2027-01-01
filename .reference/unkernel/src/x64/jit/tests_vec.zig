// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
//
// Vector ops with a memory operand and the further vector kinds, each
// compared with the reference executor (and, where the build compiles, the
// JIT) over edge inputs, alignments and faults.
const std = @import("std");
const t = std.testing;
const kw = @import("kw_h");
const jc = @import("../../emu/jitcore.zig");
const state = @import("../state.zig");
const xrun = @import("../run.zig");
const dec = @import("../decode.zig");
const xops = @import("../ops.zig");
const base = @import("tests.zig");
const xemit = @import("emit.zig");
const Machine = base.Machine;

const PTE_R: u64 = 1 << 1;
const PTE_W: u64 = 1 << 2;

/// Machine pairs reused across the cases of a test (by compat and whether
/// page 0x21000 is mapped): each case rewrites the code (flushing what was
/// decoded or compiled there), the registers and the data.
/// One pair at a time: the JIT host's slots belong to one CPU's cache.
var pool: ?*[2]Machine = null;
var pool_key: u8 = 0;

fn pair(compat: bool, next: bool) !*[2]Machine {
    const key: u8 = @as(u8, @intFromBool(compat)) | (@as(u8, @intFromBool(next)) << 1);
    if (pool) |p| {
        if (pool_key == key) return p;
        freePool();
    }
    const p = try t.allocator.create([2]Machine);
    p.* = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
    pool = p;
    pool_key = key;
    return p;
}

fn freePool() void {
    if (pool) |p| {
        for (p) |*m| m.deinit();
        t.allocator.destroy(p);
        pool = null;
    }
}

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
        std.debug.print("event mismatch: tier=({},{},{x},ic={}) ref=({},{},{x},ic={}) rip=({x},{x})\n", .{
            ev_a, a.cpu.ev.access, a.cpu.ev.addr, a.cpu.icount,
            ev_b, b.cpu.ev.access, b.cpu.ev.addr, b.cpu.icount,
            a.regs.rip, b.regs.rip,
        });
        return error.TestUnexpectedResult;
    }
    if (!std.mem.eql(u8, std.mem.asBytes(&a.regs), std.mem.asBytes(&b.regs))) {
        std.debug.print("regs mismatch at rip={x}: fl=({x},{x})\n", .{ a.regs.rip, a.regs.rflags, b.regs.rflags });
        for (0..16) |i| {
            if (a.regs.gpr[i] != b.regs.gpr[i]) std.debug.print("  gpr[{}]: tier={x} ref={x}\n", .{ i, a.regs.gpr[i], b.regs.gpr[i] });
            if (!std.mem.eql(u64, &a.regs.ymm[i], &b.regs.ymm[i])) std.debug.print("  ymm[{}]: tier={any} ref={any}\n", .{ i, a.regs.ymm[i], b.regs.ymm[i] });
        }
        return error.TestUnexpectedResult;
    }
    if (!std.mem.eql(u8, a.mem, b.mem)) {
        std.debug.print("mem mismatch at rip={x}\n", .{a.regs.rip});
        return error.TestUnexpectedResult;
    }
}

/// An SSE/AVX instruction with ModR/M reg 2 and r/m [rbx+8] (or a register).
pub const Form = struct {
    vex: bool,
    map: u2, // 1 0F, 2 0F38, 3 0F3A
    pp: u2,
    op: u8,
    l: u1 = 0,
    w: bool = false,
    /// VEX.vvvv as a register number (0 for an unused field)
    v: u4 = 1,
    imm: ?u8 = null,
    /// ModR/M reg (the destination, or an opcode extension)
    reg: u3 = 2,
};

/// Encode `f`; `rm` null: the memory operand [rbx+8], else that register.
pub fn encode(buf: []u8, f: Form, rm: ?u4) usize {
    var n: usize = 0;
    if (f.vex) {
        buf[0] = 0xc4;
        buf[1] = 0xe0 | @as(u8, f.map);
        if (rm) |r| {
            if (r >= 8) buf[1] &= ~@as(u8, 0x20);
        }
        buf[2] = (@as(u8, @intFromBool(f.w)) << 7) | (@as(u8, ~f.v) << 3) | (@as(u8, f.l) << 2) | f.pp;
        n = 3;
    } else {
        switch (f.pp) {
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
            0 => {},
        }
        if (rm) |r| {
            if (r >= 8) {
                buf[n] = 0x41;
                n += 1;
            }
        }
        buf[n] = 0x0f;
        n += 1;
        if (f.map == 2) {
            buf[n] = 0x38;
            n += 1;
        } else if (f.map == 3) {
            buf[n] = 0x3a;
            n += 1;
        }
    }
    buf[n] = f.op;
    n += 1;
    if (rm) |r| {
        buf[n] = 0xc0 | (@as(u8, f.reg) << 3) | @as(u8, r & 7);
        n += 1;
    } else {
        buf[n] = 0x43 | (@as(u8, f.reg) << 3);
        buf[n + 1] = 0x08;
        n += 2;
    }
    if (f.imm) |i| {
        buf[n] = i;
        n += 1;
    }
    return n;
}

fn decodeBytes(bytes: []const u8, compat: bool) ?xops.Op {
    const Reader = struct {
        buf: []const u8,
        pos: usize = 0,
        pub fn next(self: *@This()) dec.DecodeError!u8 {
            if (self.pos >= self.buf.len) return error.CrossPage;
            self.pos += 1;
            return self.buf[self.pos - 1];
        }
        pub fn peek(self: *@This()) dec.DecodeError!u8 {
            if (self.pos >= self.buf.len) return error.CrossPage;
            return self.buf[self.pos];
        }
    };
    var rd: Reader = .{ .buf = bytes };
    const insn = dec.decode(&rd, compat) catch return null;
    return xops.decode(insn, 0x10000, 0, 0, std.math.maxInt(u64)).op;
}

fn decodeInsn(bytes: []const u8) dec.Insn {
    var buf: [16]u8 = @splat(0x90);
    @memcpy(buf[0..bytes.len], bytes);
    var rd: struct {
        buf: []const u8,
        pos: usize = 0,
        pub fn next(self: *@This()) dec.DecodeError!u8 {
            self.pos += 1;
            return self.buf[self.pos - 1];
        }
        pub fn peek(self: *@This()) dec.DecodeError!u8 {
            return self.buf[self.pos];
        }
    } = .{ .buf = &buf };
    return dec.decode(&rd, false) catch unreachable;
}

fn L(comptime fs: []const Form) []const Form {
    return fs;
}

/// Legacy and VEX forms of every kind vec_m takes (ops.vecMemKind).
const mem_forms = blk: {
    var fs: []const Form = &.{};
    // 66 0F integer and logic ops, legacy, VEX.128 and VEX.256
    const of_ops = [_]u8{ 0xdb, 0xdf, 0xeb, 0xef, 0x60, 0x61, 0x62, 0x68, 0x69, 0x6a, 0x6c, 0x6d, 0x64, 0x65, 0x66, 0x74, 0x75, 0x76, 0xd4, 0xd8, 0xd9, 0xda, 0xdc, 0xdd, 0xde, 0xe8, 0xe9, 0xea, 0xec, 0xed, 0xee, 0xf4, 0xf5, 0xf8, 0xf9, 0xfa, 0xfb, 0xfc, 0xfd, 0xfe };
    for (of_ops) |op| {
        fs = fs ++ L(&.{ .{ .vex = false, .map = 1, .pp = 1, .op = op }, .{ .vex = true, .map = 1, .pp = 1, .op = op }, .{ .vex = true, .map = 1, .pp = 1, .op = op, .l = 1, .v = 5 } });
    }
    // ANDPS/ANDNPS/ORPS/XORPS and the PD forms
    for ([_]u8{ 0x54, 0x55, 0x56, 0x57 }) |op| for ([_]u2{ 0, 1 }) |pp| {
        fs = fs ++ L(&.{ .{ .vex = false, .map = 1, .pp = pp, .op = op }, .{ .vex = true, .map = 1, .pp = pp, .op = op, .l = 1 } });
    };
    // PSHUFD/PSHUFHW/PSHUFLW
    for ([_]u2{ 1, 2, 3 }) |pp| {
        fs = fs ++ L(&.{ .{ .vex = false, .map = 1, .pp = pp, .op = 0x70, .imm = 0x1b }, .{ .vex = true, .map = 1, .pp = pp, .op = 0x70, .v = 0, .imm = 0xb1 }, .{ .vex = true, .map = 1, .pp = pp, .op = 0x70, .l = 1, .v = 0, .imm = 0x4e } });
    }
    // 66 0F38: PSHUFB, PCMPEQQ, PCMPGTQ, PMIN/PMAX, PMULLD
    for ([_]u8{ 0x00, 0x29, 0x37, 0x38, 0x39, 0x3b, 0x3c, 0x3d, 0x3f, 0x40 }) |op| {
        fs = fs ++ L(&.{ .{ .vex = false, .map = 2, .pp = 1, .op = op }, .{ .vex = true, .map = 2, .pp = 1, .op = op, .v = 3 }, .{ .vex = true, .map = 2, .pp = 1, .op = op, .l = 1 } });
    }
    // AES
    for ([_]u8{ 0xdc, 0xdd, 0xde, 0xdf }) |op| {
        fs = fs ++ L(&.{ .{ .vex = false, .map = 2, .pp = 1, .op = op }, .{ .vex = true, .map = 2, .pp = 1, .op = op, .v = 6 } });
    }
    fs = fs ++ L(&.{ .{ .vex = false, .map = 2, .pp = 1, .op = 0xdb }, .{ .vex = true, .map = 2, .pp = 1, .op = 0xdb, .v = 0 } });
    // SHA-256
    for ([_]u8{ 0xcb, 0xcc, 0xcd }) |op| fs = fs ++ L(&.{.{ .vex = false, .map = 2, .pp = 0, .op = op }});
    // PALIGNR
    for ([_]u8{ 0, 3, 15, 16, 17, 31, 32 }) |imm| {
        fs = fs ++ L(&.{ .{ .vex = false, .map = 3, .pp = 1, .op = 0x0f, .imm = imm }, .{ .vex = true, .map = 3, .pp = 1, .op = 0x0f, .imm = imm, .l = 1, .v = 4 } });
    }
    // broadcasts from memory: VBROADCASTSS/SD, VPBROADCASTB/W/D/Q, VBROADCASTI128/F128
    for ([_]u8{ 0x18, 0x58, 0x59, 0x78, 0x79 }) |op| {
        fs = fs ++ L(&.{ .{ .vex = true, .map = 2, .pp = 1, .op = op, .v = 0 }, .{ .vex = true, .map = 2, .pp = 1, .op = op, .l = 1, .v = 0 } });
    }
    fs = fs ++ L(&.{ .{ .vex = true, .map = 2, .pp = 1, .op = 0x19, .l = 1, .v = 0 }, .{ .vex = true, .map = 2, .pp = 1, .op = 0x5a, .l = 1, .v = 0 }, .{ .vex = true, .map = 2, .pp = 1, .op = 0x1a, .l = 1, .v = 0 } });
    break :blk fs;
};

test "x64 jit vec: SSE/AVX integer and logic memory forms decode to vec_m" {
    for ([_]bool{ false, true }) |compat| for (mem_forms) |f| {
        var buf: [16]u8 = undefined;
        const n = encode(&buf, f, null);
        const o = decodeBytes(buf[0..n], compat) orelse return error.TestUnexpectedResult;
        if (o.h != .vec_m) {
            std.debug.print("not vec_m: {x} compat={} -> {s}\n", .{ buf[0..n], compat, @tagName(o.h) });
            return error.TestUnexpectedResult;
        }
    };
    // the loops of glibc's __strlen_avx2, __memchr_avx2, __strcmp_avx2 and
    // __memcmp_avx2_movbe
    const glibc = [_][]const u8{
        &.{ 0xc5, 0xfd, 0x74, 0x0f }, // vpcmpeqb ymm1, ymm0, [rdi]
        &.{ 0xc5, 0xfd, 0x74, 0x4f, 0x20 }, // vpcmpeqb ymm1, ymm0, [rdi+0x20]
        &.{ 0xc5, 0xf5, 0xda, 0x57, 0x20 }, // vpminub ymm2, ymm1, [rdi+0x20]
        &.{ 0xc5, 0xfd, 0xf8, 0x0e }, // vpsubb ymm1, ymm0, [rsi]
        &.{ 0xc5, 0xed, 0xef, 0x0c, 0x16 }, // vpxor ymm1, ymm2, [rsi+rdx]
        &.{ 0xc4, 0xe2, 0x7d, 0x78, 0x04, 0x24 }, // vpbroadcastb ymm0, [rsp]
        &.{ 0x66, 0x0f, 0x74, 0x0f }, // pcmpeqb xmm1, [rdi]
        &.{ 0x66, 0x0f, 0xda, 0x4f, 0x10 }, // pminub xmm1, [rdi+0x10]
        &.{ 0x66, 0x0f, 0xef, 0x05, 0x10, 0x00, 0x00, 0x00 }, // pxor xmm0, [rip+0x10]
        &.{ 0x66, 0x0f, 0x57, 0x05, 0x10, 0x00, 0x00, 0x00 }, // xorpd xmm0, [rip+0x10]
        &.{ 0x66, 0x0f, 0x38, 0x00, 0x05, 0x10, 0x00, 0x00, 0x00 }, // pshufb xmm0, [rip+0x10]
    };
    for (glibc) |bytes| {
        const o = decodeBytes(bytes, false) orelse return error.TestUnexpectedResult;
        try t.expectEqual(xops.H.vec_m, o.h);
    }
    // register-only and reserved forms stay what they were
    const not_mem = [_][]const u8{
        &.{ 0x66, 0x0f, 0x74, 0xc1 }, // pcmpeqb xmm0, xmm1 (register form)
        &.{ 0x0f, 0x74, 0x07 }, // pcmpeqb mm0, [rdi] (MMX: an mmx op)
        &.{ 0xf0, 0x66, 0x0f, 0xef, 0x07 }, // lock pxor
        &.{ 0x67, 0x66, 0x0f, 0xef, 0x07 }, // 32-bit address: still vec_m
    };
    try t.expectEqual(xops.H.vec_op, decodeBytes(not_mem[0], false).?.h);
    try t.expectEqual(xops.H.mmx, decodeBytes(not_mem[1], false).?.h);
    if (decodeBytes(not_mem[2], false)) |o| try t.expect(o.h != .vec_m);
    try t.expectEqual(xops.H.vec_m, decodeBytes(not_mem[3], false).?.h);
}

const f32_edges = [_]u32{ 0, 0x8000_0000, 0x3f80_0000, 0xbf80_0000, 0x0000_0001, 0x807f_ffff, 0x0080_0000, 0x7f7f_ffff, 0x7f80_0000, 0xff80_0000, 0x7fc0_0000, 0x7fa0_0001, 0xffc0_1234, 0x3400_0000, 0x4b80_0001, 0x3eaa_aaab };
const f64_edges = [_]u64{ 0, 0x8000_0000_0000_0000, 0x3ff0_0000_0000_0000, 0xbff0_0000_0000_0000, 1, 0x800f_ffff_ffff_ffff, 0x0010_0000_0000_0000, 0x7fef_ffff_ffff_ffff, 0x7ff0_0000_0000_0000, 0xfff0_0000_0000_0000, 0x7ff8_0000_0000_0000, 0x7ff4_0000_0000_0001, 0xfff8_0000_0000_1234, 0x3ca0_0000_0000_0000, 0x4340_0000_0000_0001, 0x3fd5_5555_5555_5555 };

fn nextSeed(seed: *u64) u64 {
    seed.* = seed.* *% 6364136223846793005 +% 1442695040888963407;
    return seed.*;
}

/// A random float: an edge value, or a number near 1 (the products and
/// sums then round in every way), or random bits.
fn floatBits(seed: *u64, wide: bool) u64 {
    const x = nextSeed(seed);
    return switch (x >> 61) {
        0, 1, 2 => if (wide) f64_edges[(x >> 20) % f64_edges.len] else f32_edges[(x >> 20) % f32_edges.len],
        3, 4, 5 => if (wide) (0x3fe0_0000_0000_0000 + ((x >> 8) & 0x003f_ffff_ffff_ffff)) ^ (x & 0x8000_0000_0000_0000) else (0x3f00_0000 + ((x >> 8) & 0x007f_ffff)) ^ ((x & 1) << 31),
        else => if (wide) nextSeed(seed) else nextSeed(seed) & 0xffff_ffff,
    };
}

fn fillFloats(words: []u64, seed: *u64, wide: bool) void {
    for (words) |*q| {
        q.* = if (wide) floatBits(seed, true) else floatBits(seed, false) | (floatBits(seed, false) << 32);
    }
}

fn fillVectors(r: *state.Regs, seed: *u64) void {
    const edges = [_]u64{ 0, 0xffff_ffff_ffff_ffff, 0x8080_8080_8080_8080, 0x7f7f_7f7f_7f7f_7f7f, 0x8000_7fff_0001_ffff, 0x0123_4567_89ab_cdef };
    for (&r.ymm, 0..) |*v, i| for (v, 0..) |*q, j| {
        seed.* = seed.* *% 6364136223846793005 +% 1442695040888963407;
        q.* = if ((i + j) % 3 == 0) edges[(i + j + (seed.* >> 60)) % edges.len] else seed.*;
    };
}

fn fillData(data: []u8, seed: *u64) void {
    const edges = [_]u8{ 0, 0xff, 0x80, 0x7f, 1, 0xfe };
    for (data, 0..) |*b, i| {
        seed.* = seed.* *% 6364136223846793005 +% 1442695040888963407;
        b.* = if (i % 5 == 0) edges[(seed.* >> 61) % edges.len] else @truncate(seed.* >> 33);
    }
}

/// Run `code` at 0x10000 with [rbx+8] = `addr`, page 0x20000 mapped
/// (0x21000 too when `next_page`), on the tiered path and the reference;
/// the state and event must match.
fn compareAt(code: []const u8, compat: bool, addr: u64, next_page: bool, writable: bool, seed0: u64) !u32 {
    return compareFp(code, compat, addr, next_page, writable, seed0, 0x1f80, 0);
}

/// compareAt with MXCSR `mxcsr`; `floats` 4 or 8: vectors and data hold
/// float lanes of that size.
fn compareFp(code: []const u8, compat: bool, addr: u64, next_page: bool, writable: bool, seed0: u64, mxcsr: u32, floats: u8) !u32 {
    const ms = try pair(compat, next_page);
    for (ms) |*m| {
        var seed = seed0;
        const p0 = m.mapPage(0x20000, PTE_R | (if (writable) PTE_W else 0));
        if (floats != 0) fillFloats(@as([*]u64, @ptrCast(@alignCast(p0.ptr)))[0..512], &seed, floats == 8) else fillData(p0, &seed);
        if (next_page) fillData(m.mapPage(0x21000, PTE_R), &seed);
        m.mapPage(0x40000 - 8192, PTE_R | PTE_W)[0] = 0;
        _ = m.mapPage(0x40000 - 4096, PTE_R | PTE_W);
        m.regs.gpr[state.RSP] = 0x40000 - 256;
        m.code(0x10000, code);
        m.regs.rip = 0x10000;
        fillVectors(&m.regs, &seed);
        if (floats != 0) for (&m.regs.ymm) |*v| fillFloats(v, &seed, floats == 8);
        m.regs.mxcsr = mxcsr;
        for (&m.regs.gpr, 0..) |*g, i| g.* = 0x1111 *% (i + 3);
        m.regs.gpr[state.RSP] = 0x40000 - 256;
        m.regs.gpr[state.RBX] = addr -% 8;
        m.regs.gpr[state.RDI] = 3;
        m.regs.gpr[state.RSI] = 16;
        m.regs.rflags = 0x202;
        m.cpu.icount = 0;
    }
    const a = run(&ms[0], 1000);
    const b = runRef(&ms[1], 1000);
    try expectSame(&ms[0], &ms[1], a, b);
    if (jc.enabled) try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
    return a;
}

test "x64 jit vec: memory forms match the reference at every alignment, page split and fault" {
    defer freePool();
    // loop: add ecx, esi (a lazy flags producer); <form>; add rbx, rsi;
    // dec edi; jnz loop; int3
    const addrs = [_]struct { addr: u64, next: bool }{
        .{ .addr = 0x20010, .next = false }, // aligned
        .{ .addr = 0x20023, .next = false }, // misaligned
        .{ .addr = 0x20fc0, .next = true }, // aligned, the third pass in the next page
        .{ .addr = 0x20fd8, .next = true }, // the second pass splits the page end
        .{ .addr = 0x20fd8, .next = false }, // ... into an unmapped page
        .{ .addr = 0x20fe0, .next = false }, // aligned, the third pass unmapped
        .{ .addr = 0x30010, .next = false }, // unmapped
    };
    var seed: u64 = 0x5eed_0001;
    for ([_]bool{ false, true }) |compat| for (addrs, 0..) |sc, si| for (mem_forms, 0..) |f, fi| {
        var code: [32]u8 = undefined;
        var n: usize = 0;
        code[0..2].* = .{ 0x01, 0xf1 };
        n += 2;
        n += encode(code[n..], f, null);
        const tail = [_]u8{ 0x48, 0x01, 0xf3, 0xff, 0xcf, 0x75 };
        const tail_len: usize = if (compat) tail.len - 1 else tail.len;
        @memcpy(code[n..][0..tail_len], if (compat) tail[1..] else tail[0..]);
        n += tail_len;
        code[n] = @bitCast(@as(i8, @intCast(-@as(isize, @intCast(n + 1)))));
        code[n + 1] = 0xcc;
        n += 2;
        seed +%= 0x9e37_79b9;
        _ = compareAt(code[0..n], compat, sc.addr, sc.next, true, seed) catch |err| {
            std.debug.print("vec_m form {} ({x}) compat={} scenario={}\n", .{ fi, code[0..n], compat, si });
            return err;
        };
    };
}

test "x64 jit vec: RIP-relative and indexed memory forms resolve the full address" {
    // pxor xmm3, [rip+disp] with the operand at 0x20000; vpminub ymm2, ymm1,
    // [rbx+rcx*2+0x10]; pshufb xmm4, [rbx-0x10]; int3
    var code: [64]u8 = undefined;
    var n: usize = 0;
    const rel: i32 = @intCast(@as(i64, 0x20040) - @as(i64, 0x10000 + 8));
    code[0..4].* = .{ 0x66, 0x0f, 0xef, 0x1d };
    std.mem.writeInt(i32, code[4..8], rel, .little);
    n = 8;
    const rest = [_]u8{ 0xc5, 0xf5, 0xda, 0x54, 0x4b, 0x10, 0x66, 0x0f, 0x38, 0x00, 0x63, 0xf0, 0xcc };
    @memcpy(code[n..][0..rest.len], &rest);
    n += rest.len;
    var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
    defer for (&ms) |*m| m.deinit();
    for (&ms) |*m| {
        var seed: u64 = 77;
        fillData(m.mapPage(0x20000, PTE_R), &seed);
        m.code(0x10000, code[0..n]);
        m.regs.rip = 0x10000;
        fillVectors(&m.regs, &seed);
        m.regs.gpr[state.RBX] = 0x20100;
        m.regs.gpr[state.RCX] = 0x18;
    }
    const a = run(&ms[0], 100);
    const b = runRef(&ms[1], 100);
    try expectSame(&ms[0], &ms[1], a, b);
    try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
}

/// vec_x register forms (and, through the same table, their memory forms).
const x_forms = blk: {
    var fs: []const Form = &.{};
    for ([_]u8{ 0x63, 0x6b, 0x67, 0xe0, 0xe3, 0xd5, 0xe5, 0xe4, 0xf6, 0xd1, 0xd2, 0xd3, 0xe1, 0xe2, 0xf1, 0xf2, 0xf3 }) |op| {
        fs = fs ++ L(&.{ .{ .vex = false, .map = 1, .pp = 1, .op = op }, .{ .vex = true, .map = 1, .pp = 1, .op = op, .v = 3 }, .{ .vex = true, .map = 1, .pp = 1, .op = op, .l = 1, .v = 5 } });
    }
    for ([_]u8{ 0x2b, 0x28, 0x3a, 0x3e, 0x08, 0x09, 0x0a, 0x0b, 0x04 }) |op| {
        fs = fs ++ L(&.{ .{ .vex = false, .map = 2, .pp = 1, .op = op }, .{ .vex = true, .map = 2, .pp = 1, .op = op, .v = 3 }, .{ .vex = true, .map = 2, .pp = 1, .op = op, .l = 1, .v = 5 } });
    }
    for ([_]u8{ 0x1c, 0x1d, 0x1e, 0x20, 0x21, 0x22, 0x23, 0x24, 0x25, 0x30, 0x31, 0x32, 0x33, 0x34, 0x35 }) |op| {
        fs = fs ++ L(&.{ .{ .vex = false, .map = 2, .pp = 1, .op = op }, .{ .vex = true, .map = 2, .pp = 1, .op = op, .v = 0 }, .{ .vex = true, .map = 2, .pp = 1, .op = op, .l = 1, .v = 0 } });
    }
    fs = fs ++ L(&.{.{ .vex = false, .map = 2, .pp = 1, .op = 0x10 }});
    for ([_]u8{ 0x45, 0x46, 0x47 }) |op| for ([_]bool{ false, true }) |w| {
        if (op == 0x46 and w) continue;
        fs = fs ++ L(&.{ .{ .vex = true, .map = 2, .pp = 1, .op = op, .w = w, .v = 3 }, .{ .vex = true, .map = 2, .pp = 1, .op = op, .w = w, .l = 1, .v = 5 } });
    };
    for ([_]u8{ 0x00, 0x5a, 0xff, 0x81 }) |imm| {
        fs = fs ++ L(&.{ .{ .vex = false, .map = 3, .pp = 1, .op = 0x0e, .imm = imm }, .{ .vex = true, .map = 3, .pp = 1, .op = 0x0e, .imm = imm, .v = 4 }, .{ .vex = true, .map = 3, .pp = 1, .op = 0x0e, .imm = imm, .l = 1, .v = 4 } });
        fs = fs ++ L(&.{ .{ .vex = true, .map = 3, .pp = 1, .op = 0x02, .imm = imm, .v = 4 }, .{ .vex = true, .map = 3, .pp = 1, .op = 0x02, .imm = imm, .l = 1, .v = 4 } });
    }
    for ([_]u8{ 0x00, 0x60, 0x20, 0x40 }) |imm| {
        fs = fs ++ L(&.{ .{ .vex = true, .map = 3, .pp = 1, .op = 0x4c, .imm = imm, .v = 4 }, .{ .vex = true, .map = 3, .pp = 1, .op = 0x4c, .imm = imm, .l = 1, .v = 1 } });
    }
    break :blk fs;
};

/// PEXTRB/W/D/Q and PINSRB/W/D/Q (register forms): GPR r/m operands.
const gpr_forms = blk: {
    var fs: []const Form = &.{};
    for ([_]u8{ 0, 1, 3, 7, 9, 15 }) |imm| {
        fs = fs ++ L(&.{
            .{ .vex = false, .map = 1, .pp = 1, .op = 0xc5, .imm = imm }, .{ .vex = true, .map = 1, .pp = 1, .op = 0xc5, .v = 0, .imm = imm },
            .{ .vex = false, .map = 1, .pp = 1, .op = 0xc4, .imm = imm }, .{ .vex = true, .map = 1, .pp = 1, .op = 0xc4, .v = 5, .imm = imm },
        });
        for ([_]u8{ 0x14, 0x15, 0x16, 0x20, 0x22 }) |op| for ([_]bool{ false, true }) |w| {
            const ext = op <= 0x16;
            fs = fs ++ L(&.{ .{ .vex = false, .map = 3, .pp = 1, .op = op, .w = w, .imm = imm }, .{ .vex = true, .map = 3, .pp = 1, .op = op, .w = w and (op == 0x16 or op == 0x22), .v = if (ext) 0 else 5, .imm = imm } });
        };
    }
    break :blk fs;
};

/// PSRLDQ/PSLLDQ: register only; the destination is r/m (VEX: vvvv).
const dq_forms = blk: {
    var fs: []const Form = &.{};
    for ([_]u8{ 0, 1, 7, 8, 15, 16, 200 }) |imm| for ([_]u3{ 3, 7 }) |sub| {
        fs = fs ++ L(&.{ .{ .vex = false, .map = 1, .pp = 1, .op = 0x73, .reg = sub, .imm = imm }, .{ .vex = true, .map = 1, .pp = 1, .op = 0x73, .reg = sub, .imm = imm, .v = 6 }, .{ .vex = true, .map = 1, .pp = 1, .op = 0x73, .reg = sub, .imm = imm, .l = 1, .v = 6 } });
    };
    break :blk fs;
};

fn compareReg(code: []const u8, compat: bool, seed0: u64, mxcsr: u32, floats: u8, edge_counts: bool) !void {
    const ms = try pair(compat, false);
    for (ms) |*m| {
        var seed = seed0;
        m.code(0x10000, code);
        m.regs.rip = 0x10000;
        fillVectors(&m.regs, &seed);
        if (floats != 0) for (&m.regs.ymm) |*v| fillFloats(v, &seed, floats == 8);
        if (edge_counts) {
            // shift counts: 0, in range, the width, past it, past 2^32
            const counts = [_]u64{ 0, 1, 7, 15, 16, 31, 32, 63, 64, 65, 0x1_0000_0003, 0x8000_0000_0000_0000 };
            for (&m.regs.ymm, 0..) |*v, i| {
                const c0 = counts[(i + (seed0 >> 3)) % counts.len];
                v[0] = c0;
                if (i % 2 == 0) v[1] = c0 >> 1;
            }
        }
        for (&m.regs.gpr) |*g| g.* = nextSeed(&seed) & (if (compat) @as(u64, 0xffff_ffff) else std.math.maxInt(u64));
        m.regs.mxcsr = mxcsr;
        m.cpu.icount = 0;
    }
    const a = run(&ms[0], 100);
    const b = runRef(&ms[1], 100);
    try expectSame(&ms[0], &ms[1], a, b);
    if (jc.enabled) try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
}

test "x64 jit vec: further integer kinds match the reference in every form" {
    defer freePool();
    var seed: u64 = 0xabcd_0001;
    for ([_]bool{ false, true }) |compat| {
        for (x_forms, 0..) |f, fi| for (0..12) |round| {
            var code: [16]u8 = undefined;
            const n = encode(&code, f, if (compat) 7 else 9);
            code[n] = 0xcc;
            const o = decodeBytes(code[0..n], compat) orelse return error.TestUnexpectedResult;
            if (o.h != .vec_x) {
                std.debug.print("not vec_x: {x} compat={}\n", .{ code[0..n], compat });
                return error.TestUnexpectedResult;
            }
            seed +%= 0x9e37_79b9;
            compareReg(code[0 .. n + 1], compat, seed, 0x1f80, 0, round % 2 == 1) catch |err| {
                std.debug.print("vec_x form {} ({x}) compat={} round={}\n", .{ fi, code[0..n], compat, round });
                return err;
            };
        };
        for (gpr_forms, 0..) |f, fi| for (0..3) |round| {
            if (compat and f.w) continue;
            var code: [16]u8 = undefined;
            var n: usize = 0;
            if (f.w and !f.vex) {
                // REX.W (after the 66 prefix)
                const m = encode(code[1..], f, 9);
                code[0] = 0x66;
                code[1] = 0x48 | 0x01;
                n = 1 + m;
                // encode put 66, 41 at code[1..3]: drop its 66
                std.mem.copyForwards(u8, code[2..n], code[3 .. n + 1]);
                n -= 1;
            } else n = encode(&code, f, if (compat) 7 else 9);
            code[n] = 0xcc;
            const o = decodeBytes(code[0..n], compat) orelse return error.TestUnexpectedResult;
            if (o.h != .vec_x) {
                std.debug.print("not vec_x: {x} compat={}\n", .{ code[0..n], compat });
                return error.TestUnexpectedResult;
            }
            seed +%= 0x9e37_79b9;
            compareReg(code[0 .. n + 1], compat, seed + round, 0x1f80, 0, false) catch |err| {
                std.debug.print("gpr form {} ({x}) compat={}\n", .{ fi, code[0..n], compat });
                return err;
            };
        };
        for (dq_forms, 0..) |f, fi| {
            var code: [16]u8 = undefined;
            const n = encode(&code, f, if (compat) 5 else 12);
            code[n] = 0xcc;
            try t.expectEqual(xops.H.vec_x, (decodeBytes(code[0..n], compat) orelse return error.TestUnexpectedResult).h);
            seed +%= 0x9e37_79b9;
            compareReg(code[0 .. n + 1], compat, seed, 0x1f80, 0, false) catch |err| {
                std.debug.print("dq form {} ({x}) compat={}\n", .{ fi, code[0..n], compat });
                return err;
            };
        }
    }
}

test "x64 jit vec: further integer kinds with a memory operand at every alignment and fault" {
    defer freePool();
    const addrs = [_]u64{ 0x20010, 0x20023, 0x20ff8, 0x20ff0, 0x30010 };
    var seed: u64 = 0x5eed_0002;
    for ([_]bool{ false, true }) |compat| for (addrs, 0..) |addr, si| for (x_forms, 0..) |f, fi| {
        var code: [32]u8 = undefined;
        const n = encode(&code, f, null);
        code[n] = 0xcc;
        const o = decodeBytes(code[0..n], compat) orelse return error.TestUnexpectedResult;
        if (o.h != .vec_m) {
            std.debug.print("not vec_m: {x} compat={}\n", .{ code[0..n], compat });
            return error.TestUnexpectedResult;
        }
        seed +%= 0x9e37_79b9;
        _ = compareAt(code[0 .. n + 1], compat, addr, si == 3, true, seed) catch |err| {
            std.debug.print("vec_x memory form {} ({x}) compat={} addr={x}\n", .{ fi, code[0..n], compat, addr });
            return err;
        };
    };
}

test "x64 jit vec: generic vector calls between compiled ops keep every register" {
    defer freePool();
    // Compiled PADDD/VPADDD around a generic VSQRTSS (VEX.L=1), BLENDVPS
    // (xmm0), VPERMILPS, PHMINPOSUW, a PTEST (flags, all state) and a
    // MOVMSKPS (GPR write, all state) on the same registers.
    const seq = [_][]const u8{
        &.{ 0x66, 0x0f, 0xfe, 0xca }, // paddd xmm1, xmm2
        &.{ 0xc5, 0xf6, 0x51, 0xca }, // vsqrtss xmm1, xmm1, xmm2 (VEX.L=1)
        &.{ 0x66, 0x0f, 0xfe, 0xd1 }, // paddd xmm2, xmm1
        &.{ 0x66, 0x0f, 0x38, 0x14, 0xd9 }, // blendvps xmm3, xmm1, xmm0
        &.{ 0xc5, 0xe5, 0xfe, 0xc3 }, // vpaddd ymm0, ymm3, ymm3
        &.{ 0xc4, 0xe2, 0x75, 0x0c, 0xe3 }, // vpermilps ymm4, ymm1, ymm3
        &.{ 0x66, 0x0f, 0xfe, 0xe0 }, // paddd xmm4, xmm0
        &.{ 0x66, 0x0f, 0x38, 0x41, 0xec }, // phminposuw xmm5, xmm4
        &.{ 0x66, 0x0f, 0xfe, 0xee }, // paddd xmm5, xmm6
        &.{ 0x66, 0x0f, 0x38, 0x17, 0xe9 }, // ptest xmm5, xmm1
        &.{ 0x0f, 0x50, 0xc5 }, // movmskps eax, xmm5
        &.{ 0x66, 0x0f, 0xfe, 0xf5 }, // paddd xmm6, xmm5
    };
    var code: [64]u8 = undefined;
    var n: usize = 0;
    for (seq) |b| {
        @memcpy(code[n .. n + b.len], b);
        n += b.len;
    }
    code[n] = 0xcc;
    try t.expectEqual(xops.H.generic, (decodeBytes(seq[1], false) orelse return error.TestUnexpectedResult).h);
    try t.expect(xemit.genericEffects(decodeInsn(seq[1])).other == false);
    try t.expect(xemit.genericEffects(decodeInsn(seq[9])).other == true);
    try t.expect(xemit.genericEffects(decodeInsn(seq[10])).other == true);
    var seed: u64 = 0x6e_0001;
    for ([_]bool{ false, true }) |compat| for (0..24) |_| {
        seed +%= 0x9e37_79b9;
        compareReg(code[0 .. n + 1], compat, seed, 0x1f80, 4, false) catch |err| {
            std.debug.print("generic sequence compat={}\n", .{compat});
            return err;
        };
    };
}

/// VFMADD/VFMSUB/VFNMADD/VFNMSUB/VFMADDSUB/VFMSUBADD 132/213/231, PS/PD/SS/SD.
const fma_forms = blk: {
    var fs: []const Form = &.{};
    for (0x96..0xc0) |op| {
        if (op & 0x0f < 6) continue;
        for ([_]bool{ false, true }) |w| for ([_]u1{ 0, 1 }) |l| {
            fs = fs ++ L(&.{.{ .vex = true, .map = 2, .pp = 1, .op = op, .w = w, .l = l, .v = 4 }});
        };
    }
    break :blk fs;
};

test "x64 jit vec: FMA is fused, with exact NaNs, flags and MXCSR modes" {
    defer freePool();
    const mxcsrs = [_]u32{ 0x1f80, 0x1fbf, 0x3f80, 0x5f80, 0x7f80, 0x9fc0, 0x1f00, 0x1d80 };
    var seed: u64 = 0xf3a_0001;
    var code: [16]u8 = undefined;
    for ([_]bool{ false, true }) |compat| {
        // register forms
        for (fma_forms, 0..) |f, fi| for (mxcsrs) |mx| for (0..(if (compat) @as(usize, 2) else 4)) |_| {
            seed +%= 0x9e37_79b9;
            const n = encode(&code, f, if (compat) 7 else 9);
            code[n] = 0xcc;
            try t.expectEqual(xops.H.fma, (decodeBytes(code[0..n], compat) orelse return error.TestUnexpectedResult).h);
            compareReg(code[0 .. n + 1], compat, seed, mx, if (f.w) 8 else 4, false) catch |err| {
                std.debug.print("fma form {} ({x}) compat={} mxcsr={x}\n", .{ fi, code[0..n], compat, mx });
                return err;
            };
        };
        // memory forms: aligned, misaligned, split (with and without the
        // next page), unmapped
        for ([_]bool{ false, true }) |next| for (fma_forms, 0..) |f, fi| for (mxcsrs, 0..) |mx, mi| {
            seed +%= 0x9e37_79b9;
            const n = encode(&code, f, null);
            code[n] = 0xcc;
            try t.expectEqual(xops.H.fma, (decodeBytes(code[0..n], compat) orelse return error.TestUnexpectedResult).h);
            const addr = ([_]u64{ 0x20010, 0x20024, 0x20ffc, 0x30000 })[(fi + mi) % 4];
            _ = compareFp(code[0 .. n + 1], compat, addr, next, true, seed, mx, if (f.w) 8 else 4) catch |err| {
                std.debug.print("fma memory form {} ({x}) compat={} mxcsr={x} addr={x}\n", .{ fi, code[0..n], compat, mx, addr });
                return err;
            };
        };
    }
}

test "x64 jit vec: an FMA loop with a memory operand compiles without generic calls" {
    // loop: vfmadd231sd xmm0, xmm1, [rbx+rcx*8]; inc ecx; cmp ecx, edi; jb loop; int3
    const code = [_]u8{ 0xc4, 0xe2, 0xf1, 0xb9, 0x04, 0xcb, 0xff, 0xc1, 0x39, 0xf9, 0x72, 0xf4, 0xcc };
    var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
    defer for (&ms) |*m| m.deinit();
    for (&ms) |*m| {
        var seed: u64 = 5;
        fillFloats(@as([*]u64, @ptrCast(@alignCast(m.mapPage(0x20000, PTE_R).ptr)))[0..512], &seed, true);
        m.code(0x10000, &code);
        m.regs.rip = 0x10000;
        fillFloats(&m.regs.ymm[0], &seed, true);
        fillFloats(&m.regs.ymm[1], &seed, true);
        m.regs.gpr[state.RBX] = 0x20000;
        m.regs.gpr[state.RDI] = 500;
        m.regs.mxcsr = 0x1f80;
    }
    const a = run(&ms[0], 10000);
    const b = runRef(&ms[1], 10000);
    try expectSame(&ms[0], &ms[1], a, b);
    try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
}

test "x64 jit vec: inline FMA loops stay compiled across MXCSR levels and rescue exact zeros" {
    // loop: vfmadd231pd ymm0, ymm1, [rbx+rcx*8]; vfmaddsub231ps ymm2, ymm3, ymm4;
    // inc ecx; cmp ecx, edi; jb loop; int3
    const code = [_]u8{
        0xc4, 0xe2, 0xf5, 0xb8, 0x04, 0xcb, // vfmadd231pd ymm0, ymm1, [rbx+rcx*8]
        0xc4, 0xe2, 0x65, 0xb6, 0xd4, // vfmaddsub231ps ymm2, ymm3, ymm4
        0xff, 0xc1, // inc ecx
        0x39, 0xf9, // cmp ecx, edi
        0x72, 0xef, // jb loop
        0xcc,
    };
    const f64u = struct {
        fn u(x: f64) u64 {
            return @bitCast(x);
        }
    }.u;
    const f32pair = struct {
        fn u(lo: f32, hi: f32) u64 {
            return @as(u64, @as(u32, @bitCast(lo))) | (@as(u64, @as(u32, @bitCast(hi))) << 32);
        }
    }.u;
    for ([_]u32{ 0x1f80, 0x1fa0, 0x1fbf }) |csr| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            const words = @as([*]u64, @ptrCast(@alignCast(m.mapPage(0x20000, PTE_R).ptr)))[0..512];
            for (words, 0..) |*w, i| w.* = f64u(1.0 + @as(f64, @floatFromInt(i % 13)) * 0.125);
            m.code(0x10000, &code);
            m.regs.rip = 0x10000;
            m.regs.ymm[0] = .{ f64u(0.25), f64u(0.5), f64u(0.75), f64u(1.0) };
            m.regs.ymm[1] = .{ f64u(1.0009765625), f64u(1.001953125), f64u(0.9990234375), f64u(1.00048828125) };
            m.regs.ymm[2] = .{ f32pair(1.5, 2.5), f32pair(3.5, 4.5), f32pair(5.5, 6.5), f32pair(7.5, 8.5) };
            m.regs.ymm[3] = .{ f32pair(1.001, 0.999), f32pair(1.002, 0.998), f32pair(1.003, 0.997), f32pair(1.004, 0.996) };
            m.regs.ymm[4] = .{ f32pair(0.25, 0.5), f32pair(0.75, 1.0), f32pair(1.25, 1.5), f32pair(1.75, 2.0) };
            m.regs.gpr[state.RBX] = 0x20000;
            m.regs.gpr[state.RDI] = 128;
            m.regs.mxcsr = csr;
        }
        const a = run(&ms[0], 10000);
        const b = runRef(&ms[1], 10000);
        try expectSame(&ms[0], &ms[1], a, b);
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        if (jc.enabled) {
            try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
            if (jc.fma_ok and csr != 0x1f80) try t.expect(ms[0].cpu.priv.jit.handbacks <= 4);
        }
    }
    // Exact zero cancellation (+0.0 / -0.0), denormal input, and NaN under each level.
    const edge_code = [_]u8{
        0xc4, 0xe2, 0xf1, 0xb8, 0xc2, // vfmadd231pd xmm0, xmm1, xmm2
        0xc4, 0xe2, 0x71, 0xb8, 0xda, // vfmadd231ps xmm3, xmm1, xmm2
        0xcc,
    };
    const cases = [_][3]u64{
        .{ f64u(-6.0), f64u(2.0), f64u(3.0) }, // exact +0.0
        .{ f64u(-0.0), f64u(0.0), f64u(-0.0) }, // exact -0.0
        .{ f64u(1.0), 0x0000_0000_0000_0001, f64u(2.0) }, // denormal input (DE)
        .{ f64u(1.0), 0x7ff8_0000_0000_0123, f64u(2.0) }, // NaN payload
    };
    for ([_]u32{ 0x1f80, 0x1fa0, 0x1fbf }) |csr| for (cases) |c| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, &edge_code);
            m.regs.rip = 0x10000;
            m.regs.ymm[0] = .{ c[0], f64u(1.5), 0, 0 };
            m.regs.ymm[1] = .{ c[1], f64u(2.0), 0, 0 };
            m.regs.ymm[2] = .{ c[2], f64u(3.0), 0, 0 };
            m.regs.ymm[3] = .{ f32pair(-6.0, -0.0), f32pair(1.0, 2.0), 0, 0 };
            m.regs.mxcsr = csr;
        }
        const a = run(&ms[0], 64);
        const b = runRef(&ms[1], 64);
        try expectSame(&ms[0], &ms[1], a, b);
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
    };
}

test "x64 jit vec: inline FMA3 loops match reference across packed, alt, scalar and edge values" {
    defer freePool();
    // Loop with packed 256-bit vfmadd231pd [rbx+rcx*8], vfnmadd213ps ymm2, ymm3, ymm4,
    // vfmaddsub231pd ymm5, ymm6, ymm7, vfmsubadd231ps ymm8, ymm9, ymm10,
    // scalar vfmadd231sd xmm11, xmm12, [rbx+rcx*8], vfmsub132ss xmm13, xmm14, xmm15.
    const code = [_]u8{
        // vfmadd231pd ymm0, ymm1, [rbx+rcx*8]
        0xc4, 0xe2, 0xf5, 0xb8, 0x04, 0xcb,
        // vfnmadd213ps ymm2, ymm3, ymm4
        0xc4, 0xe2, 0x65, 0xac, 0xd4,
        // vfmaddsub231pd ymm5, ymm6, ymm7
        0xc4, 0xe2, 0xcd, 0xb6, 0xef,
        // vfmsubadd231ps ymm8, ymm9, ymm10
        0xc4, 0x42, 0x35, 0xb7, 0xc2,
        // vfmadd231sd xmm11, xmm12, [rbx+rcx*8]
        0xc4, 0x62, 0x99, 0xb9, 0x1c, 0xcb,
        // vfmsub132ss xmm13, xmm14, xmm15
        0xc4, 0x42, 0x09, 0x9b, 0xef,
        // add rcx, 4; cmp rcx, rdi; jb loop; int3
        0x48, 0x83, 0xc1, 0x04,
        0x48, 0x39, 0xf9,
        0x72, 0xd7,
        0xcc,
    };
    for ([_]u32{ 0x1fa0, 0x1f80 }) |mxcsr| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            const page = @as([*]u64, @ptrCast(@alignCast(m.mapPage(0x20000, PTE_R).ptr)))[0..512];
            for (page, 0..) |*slot, idx| {
                const v: f64 = @as(f64, @floatFromInt(@as(i64, @intCast(idx % 17)) - 8)) * 0.01 + 0.0013;
                slot.* = @bitCast(v);
            }
            // Inject edge values mid-array: exact zero, tiny subnormal, NaN.
            page[40] = 0;
            page[80] = 1; // subnormal f64
            page[120] = 0x7ff8_0000_0000_0001; // qNaN
            m.code(0x10000, &code);
            m.regs.rip = 0x10000;
            for (0..16) |r| {
                const f: f64 = 0.25 + @as(f64, @floatFromInt(r)) * 0.03125;
                const f32v: u32 = @bitCast(@as(f32, @floatCast(f)));
                if (r == 2 or r == 3 or r == 4 or r == 8 or r == 9 or r == 10 or r >= 13) {
                    m.regs.ymm[r] = @splat(@as(u64, f32v) | (@as(u64, f32v) << 32));
                } else {
                    m.regs.ymm[r] = @splat(@bitCast(f));
                }
            }
            // Put distinct sentinel values in upper lanes of scalar destinations
            // (xmm11, xmm13) to verify preservation of bits 63..127 / 31..127 and
            // zeroing of bits 128..255.
            m.regs.ymm[11][1] = 0xdead_beef_cafe_babe;
            m.regs.ymm[11][2] = 0x1111_2222_3333_4444;
            m.regs.ymm[13][1] = 0xface_b00c_1234_5678;
            m.regs.ymm[13][3] = 0x9999_aaaa_bbbb_cccc;
            m.regs.gpr[state.RBX] = 0x20000;
            m.regs.gpr[state.RDI] = 160;
            m.regs.mxcsr = mxcsr;
        }
        const a = run(&ms[0], 20000);
        const b = runRef(&ms[1], 20000);
        try expectSame(&ms[0], &ms[1], a, b);
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
    }
}
