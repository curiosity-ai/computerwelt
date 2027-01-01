// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa
//
// MMX ops (ops.MmxKind): decode, and every form compared with the reference
// executor (and, where the build compiles, the JIT) over edge inputs, x87
// state, interleaved x87 and generic MMX instructions, and memory faults.
const std = @import("std");
const t = std.testing;
const kw = @import("kw_h");
const jc = @import("../../emu/jitcore.zig");
const state = @import("../state.zig");
const xrun = @import("../run.zig");
const dec = @import("../decode.zig");
const xops = @import("../ops.zig");
const base = @import("tests.zig");
const Machine = base.Machine;
const K = xops.MmxKind;

const PTE_R: u64 = 1 << 1;
const PTE_W: u64 = 1 << 2;

/// An MMX instruction: opcode `op` (0F map), ModR/M reg `reg`, REX.W `w`,
/// an immediate, and the kind it decodes to (null: it stays generic).
const Form = struct {
    op: u8,
    reg: u3 = 2,
    w: bool = false,
    imm: ?u8 = null,
    /// a GPR r/m operand (MOVD/MOVQ)
    gpr: bool = false,
    kind: ?K,
    /// only the register form exists (the immediate shifts) or is an mmx op
    reg_only: bool = false,
    /// only the memory form exists
    mem_only: bool = false,
    /// a GPR reg operand (PMOVMSKB, PEXTRW)
    gpr_reg: bool = false,
    /// 0F 38 or 0F 3A: the escape byte after 0F
    map: u8 = 0,
    /// a generic op that compiled code runs itself (mmx.genericForm)
    compiled: bool = false,
};

const forms = [_]Form{
    .{ .op = 0x6e, .gpr = true, .kind = .movd_in },
    .{ .op = 0x6e, .gpr = true, .w = true, .kind = .movq_in },
    .{ .op = 0x7e, .gpr = true, .kind = .movd_out },
    .{ .op = 0x7e, .gpr = true, .w = true, .kind = .movq_out },
    .{ .op = 0x6f, .kind = .mov_load },
    .{ .op = 0x7f, .kind = .mov_store },
    .{ .op = 0xd4, .kind = .paddq },
    .{ .op = 0xfb, .kind = .psubq },
    .{ .op = 0xf4, .kind = .pmuludq },
    .{ .op = 0xdb, .kind = .pand },
    .{ .op = 0xdf, .kind = .pandn },
    .{ .op = 0xeb, .kind = .por },
    .{ .op = 0xef, .kind = .pxor },
    .{ .op = 0xf3, .kind = .psllq },
    .{ .op = 0xd3, .kind = .psrlq },
    .{ .op = 0xfe, .kind = .paddd },
    .{ .op = 0xfa, .kind = .psubd },
    .{ .op = 0xfc, .kind = .paddb },
    .{ .op = 0xfd, .kind = .paddw },
    .{ .op = 0xf8, .kind = .psubb },
    .{ .op = 0xf9, .kind = .psubw },
    .{ .op = 0x62, .kind = .punpckldq },
    .{ .op = 0x6a, .kind = .punpckhdq },
    .{ .op = 0x60, .kind = .punpcklbw },
    .{ .op = 0x61, .kind = .punpcklwd },
    .{ .op = 0x63, .kind = .packsswb },
    .{ .op = 0x64, .kind = .pcmpgtb },
    .{ .op = 0x65, .kind = .pcmpgtw },
    .{ .op = 0x66, .kind = .pcmpgtd },
    .{ .op = 0x67, .kind = .packuswb },
    .{ .op = 0x68, .kind = .punpckhbw },
    .{ .op = 0x69, .kind = .punpckhwd },
    .{ .op = 0x6b, .kind = .packssdw },
    .{ .op = 0x74, .kind = .pcmpeqb },
    .{ .op = 0x75, .kind = .pcmpeqw },
    .{ .op = 0x76, .kind = .pcmpeqd },
    .{ .op = 0xd1, .kind = .psrlw },
    .{ .op = 0xd2, .kind = .psrld },
    .{ .op = 0xd5, .kind = .pmullw },
    .{ .op = 0xd8, .kind = .psubusb },
    .{ .op = 0xd9, .kind = .psubusw },
    .{ .op = 0xda, .kind = .pminub },
    .{ .op = 0xdc, .kind = .paddusb },
    .{ .op = 0xdd, .kind = .paddusw },
    .{ .op = 0xde, .kind = .pmaxub },
    .{ .op = 0xe0, .kind = .pavgb },
    .{ .op = 0xe1, .kind = .psraw },
    .{ .op = 0xe2, .kind = .psrad },
    .{ .op = 0xe3, .kind = .pavgw },
    .{ .op = 0xe4, .kind = .pmulhuw },
    .{ .op = 0xe5, .kind = .pmulhw },
    .{ .op = 0xe8, .kind = .psubsb },
    .{ .op = 0xe9, .kind = .psubsw },
    .{ .op = 0xea, .kind = .pminsw },
    .{ .op = 0xec, .kind = .paddsb },
    .{ .op = 0xed, .kind = .paddsw },
    .{ .op = 0xee, .kind = .pmaxsw },
    .{ .op = 0xf1, .kind = .psllw },
    .{ .op = 0xf2, .kind = .pslld },
    .{ .op = 0xf5, .kind = .pmaddwd },
    .{ .op = 0xf6, .kind = .psadbw },
    .{ .op = 0x70, .imm = 0x1b, .kind = .pshufw, .reg_only = true },
    .{ .op = 0x70, .imm = 0xe4, .kind = .pshufw, .reg_only = true },
    .{ .op = 0x70, .imm = 0x00, .kind = .pshufw, .reg_only = true },
    .{ .op = 0xd7, .kind = .pmovmskb, .reg_only = true, .gpr_reg = true },
    .{ .op = 0xd7, .w = true, .kind = .pmovmskb, .reg_only = true, .gpr_reg = true },
    .{ .op = 0xc5, .imm = 0, .kind = .pextrw, .reg_only = true, .gpr_reg = true },
    .{ .op = 0xc5, .imm = 7, .kind = .pextrw, .reg_only = true, .gpr_reg = true },
    .{ .op = 0xc4, .imm = 2, .gpr = true, .kind = .pinsrw, .reg_only = true },
    .{ .op = 0xc4, .imm = 0xfd, .gpr = true, .kind = .pinsrw, .reg_only = true },
    .{ .op = 0xe7, .kind = .movntq, .mem_only = true },
    .{ .map = 0x38, .op = 0x00, .kind = null, .compiled = true },
    .{ .map = 0x38, .op = 0x01, .kind = null, .compiled = true },
    .{ .map = 0x38, .op = 0x02, .kind = null, .compiled = true },
    .{ .map = 0x38, .op = 0x03, .kind = null, .compiled = true },
    .{ .map = 0x38, .op = 0x04, .kind = null, .compiled = true },
    .{ .map = 0x38, .op = 0x05, .kind = null, .compiled = true },
    .{ .map = 0x38, .op = 0x06, .kind = null, .compiled = true },
    .{ .map = 0x38, .op = 0x07, .kind = null, .compiled = true },
    .{ .map = 0x38, .op = 0x08, .kind = null, .compiled = true },
    .{ .map = 0x38, .op = 0x09, .kind = null, .compiled = true },
    .{ .map = 0x38, .op = 0x0a, .kind = null, .compiled = true },
    .{ .map = 0x38, .op = 0x0b, .kind = null, .compiled = true },
    .{ .map = 0x38, .op = 0x1c, .kind = null, .compiled = true },
    .{ .map = 0x38, .op = 0x1d, .kind = null, .compiled = true },
    .{ .map = 0x38, .op = 0x1e, .kind = null, .compiled = true },
    .{ .map = 0x3a, .op = 0x0f, .imm = 0, .kind = null, .compiled = true },
    .{ .map = 0x3a, .op = 0x0f, .imm = 3, .kind = null, .compiled = true },
    .{ .map = 0x3a, .op = 0x0f, .imm = 8, .kind = null, .compiled = true },
    .{ .map = 0x3a, .op = 0x0f, .imm = 9, .kind = null, .compiled = true },
    .{ .map = 0x3a, .op = 0x0f, .imm = 15, .kind = null, .compiled = true },
    .{ .map = 0x3a, .op = 0x0f, .imm = 16, .kind = null, .compiled = true },
    .{ .map = 0x3a, .op = 0x0f, .imm = 255, .kind = null, .compiled = true },
    .{ .op = 0x70, .imm = 0x1b, .kind = null, .compiled = true, .mem_only = true },
    .{ .op = 0x70, .imm = 0xc6, .kind = null, .compiled = true, .mem_only = true },
    .{ .op = 0xc4, .imm = 1, .kind = null, .compiled = true, .mem_only = true },
    .{ .op = 0xc4, .imm = 6, .kind = null, .compiled = true, .mem_only = true },
    .{ .op = 0x2a, .kind = null }, // CVTPI2PS: generic
    .{ .op = 0xf7, .kind = null, .reg_only = true }, // MASKMOVQ: generic
    .{ .op = 0x73, .reg = 6, .imm = 1, .kind = .psllq_i, .reg_only = true },
    .{ .op = 0x73, .reg = 6, .imm = 0, .kind = .psllq_i, .reg_only = true },
    .{ .op = 0x73, .reg = 6, .imm = 63, .kind = .psllq_i, .reg_only = true },
    .{ .op = 0x73, .reg = 6, .imm = 64, .kind = .psllq_i, .reg_only = true },
    .{ .op = 0x73, .reg = 2, .imm = 32, .kind = .psrlq_i, .reg_only = true },
    .{ .op = 0x73, .reg = 2, .imm = 0xff, .kind = .psrlq_i, .reg_only = true },
    .{ .op = 0x73, .reg = 2, .imm = 7, .kind = .psrlq_i, .reg_only = true },
    .{ .op = 0x72, .reg = 6, .imm = 5, .kind = .pslld_i, .reg_only = true },
    .{ .op = 0x72, .reg = 6, .imm = 31, .kind = .pslld_i, .reg_only = true },
    .{ .op = 0x72, .reg = 6, .imm = 32, .kind = .pslld_i, .reg_only = true },
    .{ .op = 0x72, .reg = 2, .imm = 1, .kind = .psrld_i, .reg_only = true },
    .{ .op = 0x72, .reg = 2, .imm = 0, .kind = .psrld_i, .reg_only = true },
    .{ .op = 0x72, .reg = 2, .imm = 33, .kind = .psrld_i, .reg_only = true },
    .{ .op = 0x71, .reg = 6, .imm = 3, .kind = .psllw_i, .reg_only = true },
    .{ .op = 0x71, .reg = 6, .imm = 15, .kind = .psllw_i, .reg_only = true },
    .{ .op = 0x71, .reg = 6, .imm = 16, .kind = .psllw_i, .reg_only = true },
    .{ .op = 0x71, .reg = 2, .imm = 1, .kind = .psrlw_i, .reg_only = true },
    .{ .op = 0x71, .reg = 2, .imm = 9, .kind = .psrlw_i, .reg_only = true },
    .{ .op = 0x71, .reg = 2, .imm = 0x80, .kind = .psrlw_i, .reg_only = true },
    .{ .op = 0x72, .reg = 4, .imm = 3, .kind = .psrad_i, .reg_only = true },
    .{ .op = 0x72, .reg = 4, .imm = 31, .kind = .psrad_i, .reg_only = true },
    .{ .op = 0x72, .reg = 4, .imm = 32, .kind = .psrad_i, .reg_only = true },
    .{ .op = 0x71, .reg = 4, .imm = 0, .kind = .psraw_i, .reg_only = true },
    .{ .op = 0x71, .reg = 4, .imm = 9, .kind = .psraw_i, .reg_only = true },
    .{ .op = 0x71, .reg = 4, .imm = 0xff, .kind = .psraw_i, .reg_only = true },
};

/// Encode `f` with r/m `rm` (null: [rbx+8]); r/m GPRs 8-15 take REX.B.
fn encode(buf: []u8, f: Form, rm: ?u4, compat: bool) usize {
    var n: usize = 0;
    var rex: u8 = 0;
    if (f.w and !compat) rex |= 0x48;
    if (rm) |r| {
        if (r >= 8) rex |= 0x41;
    }
    if (rex != 0) {
        buf[n] = rex;
        n += 1;
    }
    buf[n] = 0x0f;
    n += 1;
    if (f.map != 0) {
        buf[n] = f.map;
        n += 1;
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

test "x64 jit mmx: MMX forms decode to mmx ops, others stay generic" {
    for ([_]bool{ false, true }) |compat| for (forms) |f| for ([_]?u4{ null, 1, 9 }) |rm| {
        if (compat and rm != null and rm.? >= 8) continue;
        if (compat and f.w) continue;
        if (f.reg_only and rm == null) continue;
        if (f.mem_only and rm != null) continue;
        var buf: [16]u8 = undefined;
        const n = encode(&buf, f, rm, compat);
        const o = decodeBytes(buf[0..n], compat) orelse return error.TestUnexpectedResult;
        const want: ?K = f.kind;
        if (want) |k| {
            if (o.h != .mmx or xops.mmxKind(o) != k or xops.mmxIsMem(o) != (rm == null)) {
                std.debug.print("{x} compat={}: {s}\n", .{ buf[0..n], compat, @tagName(o.h) });
                return error.TestUnexpectedResult;
            }
        } else {
            try t.expect(o.h != .mmx);
            try t.expectEqual(f.compiled, @import("mmx.zig").genericForm(o) != null);
        }
    };
    try t.expectEqual(xops.H.mmx, decodeBytes(&.{ 0x0f, 0x77 }, false).?.h);
    // prefixed (SSE) forms, LOCK, 16-bit addressing and memory immediate
    // shifts are no mmx ops
    const not_mmx = [_][]const u8{
        &.{ 0x66, 0x0f, 0xd4, 0xc1 }, // paddq xmm0, xmm1
        &.{ 0xf3, 0x0f, 0x7e, 0xc1 }, // movq xmm0, xmm1
        &.{ 0xf0, 0x0f, 0xd4, 0x07 }, // lock paddq
        &.{ 0x0f, 0x73, 0x37, 0x04 }, // psllq [rdi], 4 (no such form)
        &.{ 0xc5, 0xf9, 0xd4, 0xc1 }, // vpaddq
        &.{ 0x0f, 0x38, 0x00, 0xc1 }, // pshufb mm0, mm1 (SSSE3: generic)
        &.{ 0x0f, 0x70, 0x07, 0x1b }, // pshufw mm0, [rdi], 0x1b (generic)
        &.{ 0x0f, 0xc4, 0x07, 0x01 }, // pinsrw mm0, [rdi], 1 (generic)
        &.{ 0x0f, 0xe7, 0xc1 }, // movntq mm1, mm0 (no such form)
    };
    for (not_mmx) |b| if (decodeBytes(b, false)) |o| try t.expect(o.h != .mmx);
    if (decodeBytes(&.{ 0x67, 0x0f, 0xd4, 0x07 }, true)) |o| try t.expect(o.h != .mmx); // 16-bit address
}

fn nextSeed(seed: *u64) u64 {
    seed.* = seed.* *% 6364136223846793005 +% 1442695040888963407;
    return seed.*;
}

const edges = [_]u64{ 0, 0xffff_ffff_ffff_ffff, 0x8000_0000_0000_0000, 0x7fff_ffff_ffff_ffff, 0xffff_ffff, 0x1_0000_0000, 0x8000_0000_8000_0000, 0x7fff_ffff_7fff_ffff, 0xffff_ffff_0000_0001, 1, 63, 64, 32, 0x0123_4567_89ab_cdef, 0x8080_8080_8080_8080, 0x7f7f_7f7f_7f7f_7f7f, 0xff00_ff00_ff00_ff00, 0x8000_7fff_0001_ffff };

fn value(seed: *u64) u64 {
    const x = nextSeed(seed);
    return if ((x >> 62) == 0) nextSeed(seed) else edges[(x >> 20) % edges.len];
}

fn setup(m: *Machine, code: []const u8, addr: u64, next_page: bool, writable: bool, seed0: u64, iters: u64, stride: u64) void {
    var seed = seed0;
    const p0 = m.mapPage(0x20000, PTE_R | (if (writable) PTE_W else 0));
    const words: [*]u64 = @ptrCast(@alignCast(p0.ptr));
    for (0..512) |i| words[i] = value(&seed);
    if (next_page) {
        const p1: [*]u64 = @ptrCast(@alignCast(m.mapPage(0x21000, PTE_R | PTE_W).ptr));
        for (0..512) |i| p1[i] = value(&seed);
    }
    m.mapPage(0x40000 - 8192, PTE_R | PTE_W)[0] = 0;
    _ = m.mapPage(0x40000 - 4096, PTE_R | PTE_W);
    m.code(0x10000, code);
    m.regs.rip = 0x10000;
    for (&m.regs.st) |*s| {
        s.sig = value(&seed);
        s.exp = @truncate(nextSeed(&seed));
    }
    const x = nextSeed(&seed);
    m.regs.fpu_tw = @truncate(x);
    m.regs.fpu_sw = @truncate(x >> 16);
    for (&m.regs.ymm) |*v| for (v) |*q| {
        q.* = value(&seed);
    };
    for (&m.regs.gpr, 0..) |*g, i| g.* = value(&seed) ^ i;
    m.regs.gpr[state.RSP] = 0x40000 - 256;
    m.regs.gpr[state.RBX] = addr -% 8;
    m.regs.gpr[state.RDI] = iters;
    m.regs.gpr[state.RSI] = stride;
    m.regs.rflags = 0x202;
    m.cpu.icount = 0;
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
        std.debug.print("regs mismatch at rip={x}: fl=({x},{x}) sw=({x},{x}) tw=({x},{x})\n", .{ a.regs.rip, a.regs.rflags, b.regs.rflags, a.regs.fpu_sw, b.regs.fpu_sw, a.regs.fpu_tw, b.regs.fpu_tw });
        for (0..16) |i| {
            if (a.regs.gpr[i] != b.regs.gpr[i]) std.debug.print("  gpr[{}]: tier={x} ref={x}\n", .{ i, a.regs.gpr[i], b.regs.gpr[i] });
        }
        for (0..8) |i| {
            if (a.regs.st[i].sig != b.regs.st[i].sig or a.regs.st[i].exp != b.regs.st[i].exp) std.debug.print("  st[{}]: tier={x}/{x} ref={x}/{x}\n", .{ i, a.regs.st[i].sig, a.regs.st[i].exp, b.regs.st[i].sig, b.regs.st[i].exp });
        }
        return error.TestUnexpectedResult;
    }
    if (!std.mem.eql(u8, a.mem, b.mem)) {
        std.debug.print("mem mismatch at rip={x}\n", .{a.regs.rip});
        return error.TestUnexpectedResult;
    }
}

/// Machine pairs reused across cases (by compat, whether page 0x21000 is
/// mapped and whether page 0x20000 is writable: a pair keeps what was
/// mapped); each case rewrites the code (flushing what was compiled there),
/// the registers and the data. One pair at a time: the JIT host's slots
/// belong to one CPU's cache.
var pool: ?*[2]Machine = null;
var pool_key: u8 = 0;

fn pair(compat: bool, next: bool, writable: bool) !*[2]Machine {
    const key: u8 = @as(u8, @intFromBool(compat)) | (@as(u8, @intFromBool(next)) << 1) | (@as(u8, @intFromBool(writable)) << 2);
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

fn compare(code: []const u8, compat: bool, addr: u64, next_page: bool, writable: bool, seed: u64, iters: u64, stride: u64) !u32 {
    const ms = try pair(compat, next_page, writable);
    for (ms) |*m| setup(m, code, addr, next_page, writable, seed, iters, stride);
    ms[0].cpu.budget = 100_000;
    const a = xrun.run(ms[0].cpu, &ms[0].regs);
    ms[1].cpu.budget = 100_000;
    const b = xrun.runRef(ms[1].cpu, &ms[1].regs);
    try expectSame(&ms[0], &ms[1], a, b);
    if (jc.enabled) try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
    return a;
}

/// The x87 and MMX instructions interleaved before (and after) the op.
const mixes = [_]struct { pre: []const u8, post: []const u8 }{
    .{ .pre = &.{}, .post = &.{} },
    .{ .pre = &.{ 0xd9, 0xe8 }, .post = &.{} }, // fld1; op
    .{ .pre = &.{}, .post = &.{ 0x0f, 0x77, 0xd9, 0xe8, 0xd9, 0xc9 } }, // op; emms; fld1; fxch st1
    .{ .pre = &.{ 0xde, 0xc1 }, .post = &.{ 0x0f, 0x2a, 0xca } }, // faddp; op; cvtpi2ps xmm1, mm2 (generic)
    .{ .pre = &.{ 0x0f, 0x77 }, .post = &.{ 0xdd, 0xd8 } }, // emms; op; fstp st0
};

/// loop: add ecx, esi (a lazy flags producer); <pre>; <form>; <post>;
/// add rbx, rsi; dec edi; jnz loop; int3
fn loopCode(buf: []u8, f: Form, rm: ?u4, compat: bool, mix: usize) usize {
    var n: usize = 0;
    buf[0..2].* = .{ 0x01, 0xf1 };
    n += 2;
    @memcpy(buf[n..][0..mixes[mix].pre.len], mixes[mix].pre);
    n += mixes[mix].pre.len;
    n += encode(buf[n..], f, rm, compat);
    @memcpy(buf[n..][0..mixes[mix].post.len], mixes[mix].post);
    n += mixes[mix].post.len;
    const tail = [_]u8{ 0x48, 0x01, 0xf3, 0xff, 0xcf, 0x75 };
    const tail_len: usize = if (compat) tail.len - 1 else tail.len;
    @memcpy(buf[n..][0..tail_len], if (compat) tail[1..] else tail[0..]);
    n += tail_len;
    buf[n] = @bitCast(@as(i8, @intCast(-@as(isize, @intCast(n + 1)))));
    buf[n + 1] = 0xcc;
    return n + 2;
}

test "x64 jit mmx: register forms match the reference with x87 state and interleaved x87 ops" {
    defer freePool();
    var seed: u64 = 0x33_0001;
    for ([_]bool{ false, true }) |compat| for (forms, 0..) |f, fi| for ([_]u4{ 0, 3, 9 }) |rm| for (0..mixes.len) |mix| for ([_]u3{ 2, @truncate(rm) }) |reg| {
        if (compat and (rm >= 8 or f.w)) continue;
        // RBX, RSI, RDI and RCX belong to the loop
        if (f.gpr and (rm == 3 or rm == 1)) continue;
        if (f.mem_only or (f.kind == null and !f.compiled)) continue;
        var g = f;
        if (!f.reg_only) g.reg = reg else if (reg != 2) continue;
        var code: [48]u8 = undefined;
        const n = loopCode(&code, g, rm, compat, mix);
        seed +%= 0x9e37_79b9;
        const ev = compare(code[0..n], compat, 0x20010, true, true, seed, 40, 0) catch |err| {
            std.debug.print("form {} ({x}) compat={} mix={}\n", .{ fi, code[0..n], compat, mix });
            return err;
        };
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), ev);
    };
}

test "x64 jit mmx: memory forms match the reference at every alignment, page split and fault" {
    defer freePool();
    const Sc = struct { addr: u64, next: bool, writable: bool = true };
    const scs = [_]Sc{
        .{ .addr = 0x20010, .next = true }, // aligned
        .{ .addr = 0x20023, .next = true }, // misaligned
        .{ .addr = 0x20fe8, .next = true }, // the third pass splits the page end
        .{ .addr = 0x20fe8, .next = false }, // ... into an unmapped page
        .{ .addr = 0x20ff0, .next = false }, // the third pass unmapped
        .{ .addr = 0x30010, .next = false }, // unmapped
        .{ .addr = 0x20010, .next = false, .writable = false }, // read-only
    };
    var seed: u64 = 0x33_0002;
    for ([_]bool{ false, true }) |compat| for (scs, 0..) |sc, si| for (forms, 0..) |f, fi| for (0..mixes.len) |mix| {
        if (f.reg_only or (compat and f.w) or (f.kind == null and !f.compiled)) continue;
        if (mix == 2 or mix == 4) continue;
        var code: [48]u8 = undefined;
        const n = loopCode(&code, f, null, compat, mix);
        seed +%= 0x9e37_79b9;
        _ = compare(code[0..n], compat, sc.addr, sc.next, sc.writable, seed, 3, 12) catch |err| {
            std.debug.print("form {} ({x}) compat={} scenario={} mix={}\n", .{ fi, code[0..n], compat, si, mix });
            return err;
        };
    };
}

test "x64 jit mmx: the bignum loop of OpenSSL's i386 Montgomery multiply" {
    defer freePool();
    // pxor mm2, mm2; xor ecx, ecx;
    // 1: movd mm0, [esi+ecx*4]; movd mm1, [edi+ecx*4]; pmuludq mm0, mm1;
    //    paddq mm2, mm0; movd [ebx+ecx*4], mm2; psrlq mm2, 32; inc ecx (FF C1);
    //    cmp ecx, edx; jb 1b; movd eax, mm2; emms; int3
    const code = [_]u8{
        0x0f, 0xef, 0xd2, 0x31, 0xc9,
        0x0f, 0x6e, 0x04, 0x8e, 0x0f, 0x6e, 0x0c, 0x8f, 0x0f, 0xf4, 0xc1, 0x0f, 0xd4, 0xd0, 0x0f, 0x7e, 0x14, 0x8b,
        0x0f, 0x73, 0xd2, 0x20, 0xff, 0xc1, 0x39, 0xd1, 0x72, 0xe4,
        0x0f, 0x7e, 0xd0, 0x0f, 0x77, 0xcc,
    };
    for ([_]bool{ true, false }) |compat| {
        const ms = try pair(compat, true, true);
        for (ms) |*m| {
            setup(m, &code, 0x20010, true, true, 9, 0, 0);
            m.regs.gpr[state.RSI] = 0x20000;
            m.regs.gpr[state.RDI] = 0x20800;
            m.regs.gpr[state.RBX] = 0x21000;
            m.regs.gpr[state.RDX] = 300;
        }
        ms[0].cpu.budget = 100_000;
        const a = xrun.run(ms[0].cpu, &ms[0].regs);
        ms[1].cpu.budget = 100_000;
        const b = xrun.runRef(ms[1].cpu, &ms[1].regs);
        try expectSame(&ms[0], &ms[1], a, b);
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        if (jc.enabled) try t.expect(ms[0].cpu.priv.jit.entries > 0);
    }
}
