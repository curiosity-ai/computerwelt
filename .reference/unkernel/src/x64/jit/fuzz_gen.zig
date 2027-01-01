// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
//! Random x86-64 and i386 programs for the JIT fuzz (fuzz.zig), weighted
//! towards what the JIT compiles in line. Every program ends in INT3; loops
//! count down, but nothing depends on it: the fuzz runs programs on a budget.
//!
//! Register roles, so that most accesses reach mapped memory: `ptrs` point
//! into the data pages (instructions move them by small strides only), BP
//! holds a small index, CX counts loops, SP is the stack. The other
//! registers hold anything.
const std = @import("std");

pub const max_bytes = 0x2000;
pub const max_insns = 1200;

pub const data_va: u64 = 0x20000;
/// Base of FS in the mode where programs address it without a base register.
pub const tls_va: u64 = data_va + 0x1ff0;
pub const stack_va: u64 = 0x30000;

const Mem = struct {
    base: ?u8 = null,
    index: ?u8 = null,
    scale: u8 = 0,
    disp: i32 = 0,
    /// Absolute address (RIP-relative in 64-bit mode, or a disp32).
    abs: ?u32 = null,
    seg: u8 = 0,
    addr32: bool = false,
};

const Rm = union(enum) { reg: u8, mem: Mem };

/// What a program is mostly made of.
const Profile = enum { mixed, int, carry, vec, fp };

const VecForm = enum {
    rvm, // op xmm, [vvvv,] xmm/m
    rm, // op xmm, xmm/m (no vvvv)
    mr, // store form of rm
    gr, // op r32/r64, xmm (register only)
    rg, // op xmm, r/m32
    rvg, // op xmm, [vvvv,] r/m32
    mg, // op r/m32, xmm
    shift, // op xmm, imm8 by the ModRM reg field
};
const Vec = struct {
    pp: u8,
    map: u8,
    op: u8,
    form: VecForm = .rvm,
    imm: bool = false,
    /// 0: no VEX form, 1: VEX.128 only, 2: VEX.128 and VEX.256, 3: VEX.256 only.
    vex: u8 = 2,
    legacy: bool = true,
    w: bool = false,
};

fn many(comptime pp: u8, comptime map: u8, comptime ops: []const u8, comptime rest: Vec) [ops.len]Vec {
    var out: [ops.len]Vec = undefined;
    for (ops, 0..) |o, i| {
        out[i] = rest;
        out[i].pp = pp;
        out[i].map = map;
        out[i].op = o;
    }
    return out;
}

const none: Vec = .{ .pp = 0, .map = 0, .op = 0 };

const vec_int = many(1, 1, &.{
    0x60, 0x61, 0x62, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6a, 0x6b, 0x6c, 0x6d, 0x74, 0x75, 0x76,
    0xd1, 0xd2, 0xd3, 0xd4, 0xd5, 0xd8, 0xd9, 0xda, 0xdb, 0xdc, 0xdd, 0xde, 0xdf, 0xe0, 0xe1, 0xe2, 0xe3,
    0xe4, 0xe5, 0xe8, 0xe9, 0xea, 0xeb, 0xec, 0xed, 0xee, 0xef, 0xf1, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf8,
    0xf9, 0xfa, 0xfb, 0xfc, 0xfd, 0xfe,
}, none) ++ many(1, 2, &.{
    0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0a, 0x0b, 0x28, 0x29, 0x2b, 0x37,
    0x38, 0x39, 0x3a, 0x3b, 0x3c, 0x3d, 0x3e, 0x3f, 0x40,
}, none) ++ many(1, 2, &.{
    0x1c, 0x1d, 0x1e, 0x20, 0x21, 0x22, 0x23, 0x24, 0x25, 0x30, 0x31, 0x32, 0x33, 0x34, 0x35, 0x17,
}, .{ .pp = 0, .map = 0, .op = 0, .form = .rm }) ++ [_]Vec{
    .{ .pp = 1, .map = 2, .op = 0x41, .form = .rm, .vex = 1 },
    .{ .pp = 1, .map = 1, .op = 0x70, .form = .rm, .imm = true },
    .{ .pp = 2, .map = 1, .op = 0x70, .form = .rm, .imm = true },
    .{ .pp = 3, .map = 1, .op = 0x70, .form = .rm, .imm = true },
    .{ .pp = 1, .map = 3, .op = 0x0f, .imm = true },
    .{ .pp = 1, .map = 3, .op = 0x0e, .imm = true },
    .{ .pp = 1, .map = 3, .op = 0x42, .imm = true },
    .{ .pp = 1, .map = 1, .op = 0x71, .form = .shift, .imm = true },
    .{ .pp = 1, .map = 1, .op = 0x72, .form = .shift, .imm = true },
    .{ .pp = 1, .map = 1, .op = 0x73, .form = .shift, .imm = true },
    .{ .pp = 1, .map = 1, .op = 0xd7, .form = .gr },
    .{ .pp = 1, .map = 1, .op = 0x50, .form = .gr },
    .{ .pp = 0, .map = 1, .op = 0x50, .form = .gr },
    .{ .pp = 1, .map = 1, .op = 0xc4, .form = .rvg, .imm = true, .vex = 1 },
    .{ .pp = 1, .map = 1, .op = 0xc5, .form = .gr, .imm = true, .vex = 1 },
    .{ .pp = 1, .map = 3, .op = 0x14, .form = .mg, .imm = true, .vex = 1 },
    .{ .pp = 1, .map = 3, .op = 0x15, .form = .mg, .imm = true, .vex = 1 },
    .{ .pp = 1, .map = 3, .op = 0x16, .form = .mg, .imm = true, .vex = 1 },
    .{ .pp = 1, .map = 3, .op = 0x17, .form = .mg, .imm = true, .vex = 1 },
    .{ .pp = 1, .map = 3, .op = 0x20, .form = .rvg, .imm = true, .vex = 1 },
    .{ .pp = 1, .map = 3, .op = 0x21, .imm = true, .vex = 1 },
    .{ .pp = 1, .map = 3, .op = 0x22, .form = .rvg, .imm = true, .vex = 1 },
    .{ .pp = 1, .map = 2, .op = 0x10, .vex = 0 }, // pblendvb, by XMM0
    .{ .pp = 1, .map = 2, .op = 0x14, .vex = 0 },
    .{ .pp = 1, .map = 2, .op = 0x15, .vex = 0 },
} ++ many(1, 2, &.{ 0x45, 0x46, 0x47 }, .{ .pp = 0, .map = 0, .op = 0, .legacy = false }) ++
    many(1, 2, &.{ 0x45, 0x47 }, .{ .pp = 0, .map = 0, .op = 0, .legacy = false, .w = true }) ++
    many(1, 2, &.{ 0x18, 0x58, 0x59, 0x78, 0x79 }, .{ .pp = 0, .map = 0, .op = 0, .form = .rm, .legacy = false }) ++
    many(1, 2, &.{ 0x19, 0x1a, 0x5a }, .{ .pp = 0, .map = 0, .op = 0, .form = .rm, .vex = 3, .legacy = false }) ++
    many(1, 2, &.{ 0x16, 0x36 }, .{ .pp = 0, .map = 0, .op = 0, .vex = 3, .legacy = false }) ++
    many(1, 2, &.{ 0x0c, 0x0d }, .{ .pp = 0, .map = 0, .op = 0, .legacy = false }) ++
    many(1, 3, &.{ 0x00, 0x01 }, .{ .pp = 0, .map = 0, .op = 0, .form = .rm, .imm = true, .vex = 3, .legacy = false, .w = true }) ++
    many(1, 3, &.{ 0x04, 0x05 }, .{ .pp = 0, .map = 0, .op = 0, .form = .rm, .imm = true, .legacy = false }) ++
    many(1, 3, &.{ 0x02, 0x4a, 0x4b, 0x4c }, .{ .pp = 0, .map = 0, .op = 0, .imm = true, .legacy = false }) ++
    many(1, 3, &.{ 0x06, 0x46, 0x18, 0x38 }, .{ .pp = 0, .map = 0, .op = 0, .imm = true, .vex = 3, .legacy = false }) ++
    many(1, 3, &.{ 0x19, 0x39 }, .{ .pp = 0, .map = 0, .op = 0, .form = .mr, .imm = true, .vex = 3, .legacy = false });

const vec_move = [_]Vec{
    .{ .pp = 0, .map = 1, .op = 0x10, .form = .rm },                      .{ .pp = 0, .map = 1, .op = 0x11, .form = .mr },
    .{ .pp = 1, .map = 1, .op = 0x10, .form = .rm },                      .{ .pp = 1, .map = 1, .op = 0x11, .form = .mr },
    .{ .pp = 0, .map = 1, .op = 0x28, .form = .rm },                      .{ .pp = 0, .map = 1, .op = 0x29, .form = .mr },
    .{ .pp = 1, .map = 1, .op = 0x28, .form = .rm },                      .{ .pp = 1, .map = 1, .op = 0x29, .form = .mr },
    .{ .pp = 1, .map = 1, .op = 0x6f, .form = .rm },                      .{ .pp = 1, .map = 1, .op = 0x7f, .form = .mr },
    .{ .pp = 2, .map = 1, .op = 0x6f, .form = .rm },                      .{ .pp = 2, .map = 1, .op = 0x7f, .form = .mr },
    .{ .pp = 2, .map = 1, .op = 0x6f, .form = .rm },                      .{ .pp = 2, .map = 1, .op = 0x7f, .form = .mr },
    .{ .pp = 3, .map = 1, .op = 0xf0, .form = .rm },                      .{ .pp = 1, .map = 1, .op = 0xe7, .form = .mr },
    .{ .pp = 2, .map = 1, .op = 0x10, .vex = 1 },                         .{ .pp = 2, .map = 1, .op = 0x11, .form = .mr, .vex = 1 },
    .{ .pp = 3, .map = 1, .op = 0x10, .vex = 1 },                         .{ .pp = 3, .map = 1, .op = 0x11, .form = .mr, .vex = 1 },
    .{ .pp = 2, .map = 1, .op = 0x7e, .form = .rm, .vex = 1 },            .{ .pp = 1, .map = 1, .op = 0xd6, .form = .mr, .vex = 1 },
    .{ .pp = 1, .map = 1, .op = 0x6e, .form = .rg, .vex = 1 },            .{ .pp = 1, .map = 1, .op = 0x7e, .form = .mg, .vex = 1 },
    .{ .pp = 1, .map = 1, .op = 0x6e, .form = .rg, .vex = 1, .w = true }, .{ .pp = 1, .map = 1, .op = 0x7e, .form = .mg, .vex = 1, .w = true },
    .{ .pp = 0, .map = 1, .op = 0x12, .vex = 1 },                         .{ .pp = 0, .map = 1, .op = 0x13, .form = .mr, .vex = 1 },
    .{ .pp = 0, .map = 1, .op = 0x16, .vex = 1 },                         .{ .pp = 0, .map = 1, .op = 0x17, .form = .mr, .vex = 1 },
    .{ .pp = 1, .map = 1, .op = 0x12, .vex = 1 },                         .{ .pp = 1, .map = 1, .op = 0x13, .form = .mr, .vex = 1 },
    .{ .pp = 1, .map = 1, .op = 0x16, .vex = 1 },                         .{ .pp = 1, .map = 1, .op = 0x17, .form = .mr, .vex = 1 },
    .{ .pp = 2, .map = 1, .op = 0x12, .form = .rm },                      .{ .pp = 2, .map = 1, .op = 0x16, .form = .rm },
    .{ .pp = 3, .map = 1, .op = 0x12, .form = .rm },                      .{ .pp = 1, .map = 2, .op = 0x2a, .form = .rm },
    .{ .pp = 0, .map = 1, .op = 0x14 },                                   .{ .pp = 0, .map = 1, .op = 0x15 },
    .{ .pp = 1, .map = 1, .op = 0x14 },                                   .{ .pp = 1, .map = 1, .op = 0x15 },
    .{ .pp = 0, .map = 1, .op = 0xc6, .imm = true },                      .{ .pp = 1, .map = 1, .op = 0xc6, .imm = true },
    .{ .pp = 1, .map = 3, .op = 0x0c, .imm = true },                      .{ .pp = 1, .map = 3, .op = 0x0d, .imm = true },
};

const vec_fp = many(0, 1, &.{ 0x54, 0x55, 0x56, 0x57, 0x58, 0x58, 0x59, 0x59, 0x5c, 0x5d, 0x5e, 0x5f }, none) ++
    many(1, 1, &.{ 0x54, 0x55, 0x56, 0x57, 0x58, 0x58, 0x59, 0x59, 0x5c, 0x5d, 0x5e, 0x5f, 0x7c, 0x7d, 0xd0 }, none) ++
    many(3, 1, &.{ 0x7c, 0x7d, 0xd0 }, none) ++
    many(2, 1, &.{ 0x51, 0x52, 0x53, 0x58, 0x58, 0x59, 0x59, 0x5a, 0x5c, 0x5d, 0x5e, 0x5f }, .{ .pp = 0, .map = 0, .op = 0, .vex = 1 }) ++
    many(3, 1, &.{ 0x51, 0x58, 0x58, 0x59, 0x59, 0x5a, 0x5c, 0x5d, 0x5e, 0x5f }, .{ .pp = 0, .map = 0, .op = 0, .vex = 1 }) ++
    many(0, 1, &.{ 0x51, 0x52, 0x53, 0x5a, 0x5b }, .{ .pp = 0, .map = 0, .op = 0, .form = .rm }) ++
    many(1, 1, &.{ 0x51, 0x5a, 0x5b, 0xe6 }, .{ .pp = 0, .map = 0, .op = 0, .form = .rm }) ++
    many(2, 1, &.{ 0x5b, 0xe6 }, .{ .pp = 0, .map = 0, .op = 0, .form = .rm }) ++
    many(3, 1, &.{0xe6}, .{ .pp = 0, .map = 0, .op = 0, .form = .rm }) ++
    many(0, 1, &.{ 0x2e, 0x2f }, .{ .pp = 0, .map = 0, .op = 0, .form = .rm, .vex = 1 }) ++
    many(1, 1, &.{ 0x2e, 0x2f }, .{ .pp = 0, .map = 0, .op = 0, .form = .rm, .vex = 1 }) ++
    many(1, 3, &.{ 0x08, 0x09 }, .{ .pp = 0, .map = 0, .op = 0, .form = .rm, .imm = true }) ++
    many(1, 3, &.{ 0x0a, 0x0b }, .{ .pp = 0, .map = 0, .op = 0, .imm = true, .vex = 1 }) ++
    many(1, 2, &.{ 0x0e, 0x0f }, .{ .pp = 0, .map = 0, .op = 0, .form = .rm, .legacy = false }) ++ [_]Vec{
    .{ .pp = 0, .map = 1, .op = 0xc2, .imm = true },
    .{ .pp = 1, .map = 1, .op = 0xc2, .imm = true },
    .{ .pp = 2, .map = 1, .op = 0xc2, .imm = true, .vex = 1 },
    .{ .pp = 3, .map = 1, .op = 0xc2, .imm = true, .vex = 1 },
    .{ .pp = 2, .map = 1, .op = 0x2a, .form = .rvg, .vex = 1 },
    .{ .pp = 3, .map = 1, .op = 0x2a, .form = .rvg, .vex = 1 },
    .{ .pp = 2, .map = 1, .op = 0x2a, .form = .rvg, .vex = 1, .w = true },
    .{ .pp = 3, .map = 1, .op = 0x2a, .form = .rvg, .vex = 1, .w = true },
};

const vec_rare = [_]Vec{
    .{ .pp = 1, .map = 3, .op = 0x44, .imm = true, .vex = 1 }, // pclmulqdq
    .{ .pp = 1, .map = 3, .op = 0x44, .imm = true, .vex = 1 },
    .{ .pp = 0, .map = 2, .op = 0xc8, .vex = 0 }, // sha
    .{ .pp = 0, .map = 2, .op = 0xc9, .vex = 0 },
    .{ .pp = 0, .map = 2, .op = 0xca, .vex = 0 },
    .{ .pp = 0, .map = 2, .op = 0xcb, .vex = 0 },
    .{ .pp = 0, .map = 2, .op = 0xcc, .vex = 0 },
    .{ .pp = 0, .map = 2, .op = 0xcd, .vex = 0 },
    .{ .pp = 0, .map = 3, .op = 0xcc, .imm = true, .vex = 0 },
    .{ .pp = 1, .map = 2, .op = 0xdb, .form = .rm, .vex = 1 }, // aes
    .{ .pp = 1, .map = 2, .op = 0xdc, .vex = 1 },
    .{ .pp = 1, .map = 2, .op = 0xdd, .vex = 1 },
    .{ .pp = 1, .map = 2, .op = 0xde, .vex = 1 },
    .{ .pp = 1, .map = 2, .op = 0xdf, .vex = 1 },
    .{ .pp = 1, .map = 3, .op = 0xdf, .form = .rm, .imm = true, .vex = 1 },
    .{ .pp = 1, .map = 3, .op = 0x60, .form = .rm, .imm = true, .vex = 1 }, // pcmpxstrx
    .{ .pp = 1, .map = 3, .op = 0x61, .form = .rm, .imm = true, .vex = 1 },
    .{ .pp = 1, .map = 3, .op = 0x62, .form = .rm, .imm = true, .vex = 1 },
    .{ .pp = 1, .map = 3, .op = 0x63, .form = .rm, .imm = true, .vex = 1 },
    .{ .pp = 1, .map = 3, .op = 0x40, .imm = true }, // dpps, dppd
    .{ .pp = 1, .map = 3, .op = 0x41, .imm = true, .vex = 1 },
    .{ .pp = 1, .map = 2, .op = 0x13, .form = .rm, .legacy = false }, // f16c
    .{ .pp = 1, .map = 3, .op = 0x1d, .form = .mr, .imm = true, .legacy = false },
    .{ .pp = 1, .map = 2, .op = 0x2c, .legacy = false }, // vmaskmov
    .{ .pp = 1, .map = 2, .op = 0x2d, .legacy = false },
    .{ .pp = 1, .map = 2, .op = 0x8c, .legacy = false },
};

pub const Gen = struct {
    r: std.Random,
    compat: bool,
    /// Address of buf[0].
    va: u64,
    profile: Profile = .mixed,
    /// FS holds `tls_va` (accesses without a base register) rather than a
    /// small offset.
    fs_tls: bool = false,
    in_loop: bool = false,
    depth: u8 = 0,
    buf: [max_bytes]u8 = undefined,
    n: usize = 0,
    /// Offsets of the instructions, in order.
    starts: [max_insns]u16 = undefined,
    count: usize = 0,

    pub const free64 = [_]u8{ 0, 2, 10, 11, 12, 13, 14, 15 };
    pub const free32 = [_]u8{ 0, 2 };
    pub const ptrs64 = [_]u8{ 6, 7, 3, 8 };
    pub const ptrs32 = [_]u8{ 6, 7, 3 };

    /// The bytes of instruction i.
    pub fn insn(g: *Gen, i: usize) []u8 {
        return g.buf[g.starts[i]..if (i + 1 < g.count) g.starts[i + 1] else g.n];
    }

    fn pick(g: *Gen, comptime T: type, xs: []const T) T {
        return xs[g.r.uintLessThan(usize, xs.len)];
    }
    /// True once in n.
    fn one(g: *Gen, n: u32) bool {
        return g.r.uintLessThan(u32, n) == 0;
    }
    fn below(g: *Gen, n: u32) u32 {
        return g.r.uintLessThan(u32, n);
    }

    pub fn full(g: *const Gen) bool {
        return g.n + 600 > max_bytes or g.count + 100 > max_insns;
    }

    // ---- registers ----

    fn ptr(g: *Gen) u8 {
        return if (g.compat) g.pick(u8, &ptrs32) else g.pick(u8, &ptrs64);
    }
    fn dst(g: *Gen) u8 {
        if (!g.in_loop and g.one(6)) return 1;
        return if (g.compat) g.pick(u8, &free32) else g.pick(u8, &free64);
    }
    fn src(g: *Gen) u8 {
        if (g.one(3)) return @intCast(g.below(if (g.compat) 8 else 16));
        return g.dst();
    }
    /// A byte register that keeps the roles: AL, CL, DL, AH, DH, or R10B...
    fn dst8(g: *Gen) u8 {
        const d = g.dst();
        return if (d <= 2 and g.one(4)) (if (d == 1) 0 else d) + 4 else d;
    }
    fn xmm(g: *Gen) u8 {
        // A few registers, so that values flow; now and then any.
        if (g.one(5)) return @intCast(g.below(if (g.compat) 8 else 16));
        return @intCast(g.below(5));
    }

    // ---- encoding ----

    fn byte(g: *Gen, b: u8) void {
        g.buf[g.n] = b;
        g.n += 1;
    }
    fn bytes(g: *Gen, bs: []const u8) void {
        for (bs) |b| g.byte(b);
    }
    fn imm(g: *Gen, v: u64, size: u32) void {
        for (0..size) |i| g.byte(@truncate(v >> @intCast(8 * i)));
    }
    fn start(g: *Gen) void {
        g.starts[g.count] = @intCast(g.n);
        g.count += 1;
    }
    fn raw(g: *Gen, bs: []const u8) void {
        g.start();
        g.bytes(bs);
    }

    /// ModRM, SIB and displacement; `tail` bytes of immediate follow.
    fn modrm(g: *Gen, reg: u8, rm: Rm, tail: u32) void {
        const rf = (reg & 7) << 3;
        const m = switch (rm) {
            .reg => |r| return g.byte(0xc0 | rf | (r & 7)),
            .mem => |m| m,
        };
        if (m.abs) |a| {
            if (g.compat or m.seg != 0) {
                if (g.compat) g.byte(rf | 5) else g.bytes(&.{ rf | 4, 0x25 });
                return g.imm(a, 4);
            }
            g.byte(rf | 5);
            return g.imm(@as(u64, a) -% (g.va + g.n + 4 + tail), 4);
        }
        const b = m.base.?;
        const mod: u8 = if (m.disp == 0 and b & 7 != 5) 0 else if (m.disp >= -128 and m.disp < 128) 1 else 2;
        if (m.index) |x| {
            g.byte(mod << 6 | rf | 4);
            g.byte(m.scale << 6 | (x & 7) << 3 | (b & 7));
        } else if (b & 7 == 4) {
            g.byte(mod << 6 | rf | 4);
            g.byte(0x24);
        } else g.byte(mod << 6 | rf | (b & 7));
        if (mod == 1) g.imm(@bitCast(@as(i64, m.disp)), 1);
        if (mod == 2) g.imm(@bitCast(@as(i64, m.disp)), 4);
    }

    fn rexBits(reg: u8, rm: Rm) u8 {
        return (reg >> 3) << 2 | switch (rm) {
            .reg => |r| r >> 3,
            .mem => |m| (if (m.index) |x| (x >> 3) << 1 else 0) | (if (m.base) |b| b >> 3 else 0),
        };
    }
    fn memPrefix(g: *Gen, rm: Rm) void {
        if (rm != .mem) return;
        if (rm.mem.seg != 0) g.byte(rm.mem.seg);
        if (rm.mem.addr32 and !g.compat) g.byte(0x67);
    }

    const Enc = struct {
        /// 0: none, 1: 66, 2: F3, 3: F2.
        pp: u8 = 0,
        /// 0: one byte, 1: 0F, 2: 0F38, 3: 0F3A.
        map: u8 = 0,
        op: u8,
        w: bool = false,
        /// Operand-size prefix besides `pp` (CRC32, MOVBE).
        o16: bool = false,
        lock: bool = false,
        /// REX even if empty (SPL..DIL).
        rex: bool = false,
        imm: u64 = 0,
        imm_n: u32 = 0,
    };

    fn legacy(g: *Gen, e: Enc, reg: u8, rm: Rm) void {
        g.start();
        if (e.lock) g.byte(0xf0);
        g.memPrefix(rm);
        if (e.o16) g.byte(0x66);
        switch (e.pp) {
            1 => g.byte(0x66),
            2 => g.byte(0xf3),
            3 => g.byte(0xf2),
            else => {},
        }
        const rex = rexBits(reg, rm) | (if (e.w) @as(u8, 8) else 0);
        if (!g.compat and (rex != 0 or e.rex)) g.byte(0x40 | rex);
        switch (e.map) {
            1 => g.byte(0x0f),
            2 => g.bytes(&.{ 0x0f, 0x38 }),
            3 => g.bytes(&.{ 0x0f, 0x3a }),
            else => {},
        }
        g.byte(e.op);
        g.modrm(reg, rm, e.imm_n);
        g.imm(e.imm, e.imm_n);
    }

    fn vex(g: *Gen, e: Enc, l: bool, reg: u8, vvvv: u8, rm: Rm) void {
        g.start();
        g.memPrefix(rm);
        const rxb = rexBits(reg, rm);
        const tail = (~vvvv & 15) << 3 | (if (l) @as(u8, 4) else 0) | e.pp;
        if (rxb & 3 == 0 and !e.w and e.map == 1 and !g.one(8)) {
            g.bytes(&.{ 0xc5, (if (rxb & 4 == 0) @as(u8, 0x80) else 0) | tail });
        } else g.bytes(&.{ 0xc4, (~rxb & 7) << 5 | e.map, (if (e.w) @as(u8, 0x80) else 0) | tail });
        g.byte(e.op);
        g.modrm(reg, rm, e.imm_n);
        g.imm(e.imm, e.imm_n);
    }

    // ---- operands ----

    /// `size` in bytes: displacements are mostly multiples of it.
    fn mem(g: *Gen, size: u32) Mem {
        var m: Mem = .{};
        const s: i32 = @intCast(size);
        switch (g.below(20)) {
            0, 1 => {
                m.abs = @intCast(data_va + g.below(4 * 4096 / size) * size + (if (g.one(4)) g.below(size) else 0));
                return m;
            },
            2 => {
                m.base = 4;
                m.disp = @as(i32, @intCast(g.below(16))) * 8;
                return m;
            },
            3 => if (g.fs_tls) {
                m.seg = 0x64;
                m.abs = g.below(6) * 8;
                if (!g.compat and g.one(4)) m.abs = @bitCast(-@as(i32, @intCast(8 * (1 + g.below(4)))));
                return m;
            } else {
                m.seg = if (g.one(5)) 0x65 else 0x64;
            },
            4 => if (g.one(3)) {
                m.seg = g.pick(u8, &.{ 0x2e, 0x36, 0x3e, 0x26 });
            },
            else => {},
        }
        m.base = g.ptr();
        m.disp = switch (g.below(12)) {
            0...3 => 0,
            4...8 => @as(i32, @intCast(g.below(9))) * s - 4 * s,
            9, 10 => @as(i32, @intCast(g.below(160))) - 80,
            else => @as(i32, @intCast(g.below(2048))) * 4 - 4096,
        };
        if (g.one(4)) {
            m.index = if (g.one(12)) g.src() else 5;
            if (m.index.? == 4) m.index = 5;
            m.scale = @intCast(g.below(4));
        }
        m.addr32 = g.one(40);
        return m;
    }

    fn rmGpr(g: *Gen, size: u32, reg: u8) Rm {
        return if (g.one(3)) .{ .mem = g.mem(size) } else .{ .reg = reg };
    }

    const Width = struct { bytes: u32, w: bool, o16: bool };
    fn width(g: *Gen, byte_too: bool) Width {
        return switch (g.below(16)) {
            0, 1 => if (byte_too) .{ .bytes = 1, .w = false, .o16 = false } else .{ .bytes = 4, .w = false, .o16 = false },
            2 => .{ .bytes = 2, .w = false, .o16 = true },
            3...9 => .{ .bytes = 4, .w = false, .o16 = false },
            else => if (g.compat) .{ .bytes = 4, .w = false, .o16 = false } else .{ .bytes = 8, .w = true, .o16 = false },
        };
    }

    fn immediate(g: *Gen) u64 {
        return switch (g.below(8)) {
            0 => 0,
            1 => 1,
            2 => 0xffff_ffff_ffff_ffff,
            3 => 0x8000_0000,
            4 => 0x7fff_ffff,
            5 => g.below(256),
            else => g.r.int(u32),
        };
    }

    // ---- integer instructions ----

    fn alu(g: *Gen, op: u8) void {
        const w = g.width(true);
        const wide: u8 = @intFromBool(w.bytes != 1);
        const e: Enc = .{ .op = 0, .w = w.w, .pp = @intFromBool(w.o16) };
        const d = if (w.bytes == 1) g.dst8() else g.dst();
        // (r8 of a REX.W-less form with SPL.. would be another register.)
        switch (g.below(10)) {
            0...2 => { // op r, r/m
                var x = e;
                x.op = op << 3 | 2 | wide;
                const s = if (w.bytes == 1) g.dst8() else g.src();
                g.legacy(x, d, g.rmGpr(w.bytes, s));
            },
            3...5 => { // op r/m, r
                var x = e;
                x.op = op << 3 | wide;
                const rm = g.rmGpr(w.bytes, d);
                x.lock = rm == .mem and op != 7 and g.one(8);
                g.legacy(x, if (w.bytes == 1) g.dst8() else g.src(), rm);
            },
            6...8 => { // op r/m, imm
                var x = e;
                const short = wide == 1 and g.one(2);
                x.op = if (wide == 0) 0x80 else if (short) 0x83 else 0x81;
                x.imm = if (short) g.r.int(u8) else g.immediate();
                x.imm_n = if (short) 1 else @min(w.bytes, 4);
                g.legacy(x, op, g.rmGpr(w.bytes, d));
            },
            else => { // op acc, imm
                g.start();
                if (w.o16) g.byte(0x66);
                if (w.w) g.byte(0x48);
                g.byte(op << 3 | 4 | wide);
                g.imm(g.immediate(), @min(w.bytes, 4));
            },
        }
    }

    /// Instructions that read a flag.
    fn consume(g: *Gen) void {
        const cc: u8 = @intCast(g.below(16));
        switch (g.below(9)) {
            0, 1 => g.alu(if (g.one(2)) 2 else 3), // adc, sbb
            2, 3 => g.legacy(.{ .map = 1, .op = 0x90 | cc }, 0, g.rmGpr(1, g.dst8())),
            4, 5 => {
                const w = g.width(false);
                g.legacy(.{ .map = 1, .op = 0x40 | cc, .w = w.w, .pp = @intFromBool(w.o16) }, g.dst(), g.rmGpr(w.bytes, g.src()));
            },
            6 => if (g.one(3)) {
                g.raw(&.{0x9c}); // pushf; pop
                g.pop(g.dst());
            } else g.raw(&.{0x9f}), // lahf
            7 => { // sbb r, r
                const d = g.dst();
                g.legacy(.{ .op = 0x19, .w = !g.compat and g.one(2) }, d, .{ .reg = d });
            },
            else => g.shift(if (g.one(2)) 2 else 3), // rcl, rcr
        }
    }

    fn shift(g: *Gen, kind: u8) void {
        const w = g.width(true);
        const wide: u8 = @intFromBool(w.bytes != 1);
        const rm = g.rmGpr(w.bytes, if (w.bytes == 1) g.dst8() else g.dst());
        var e: Enc = .{ .op = 0, .w = w.w, .pp = @intFromBool(w.o16) };
        switch (g.below(5)) {
            0 => e.op = 0xd0 | wide,
            1, 2 => e.op = 0xd2 | wide,
            else => {
                e.op = 0xc0 | wide;
                e.imm_n = 1;
                e.imm = if (g.one(8)) g.r.int(u8) else if (g.one(6)) 0 else g.below(66);
            },
        }
        g.legacy(e, kind, rm);
    }

    fn unary(g: *Gen) void {
        const w = g.width(true);
        const wide: u8 = @intFromBool(w.bytes != 1);
        const rm = g.rmGpr(w.bytes, if (w.bytes == 1) g.dst8() else g.dst());
        const k = g.below(7);
        if (g.compat and k < 2 and rm == .reg and w.bytes != 1) {
            g.start();
            if (w.o16) g.byte(0x66);
            return g.byte(0x40 | (if (k == 1) @as(u8, 8) else 0) | rm.reg);
        }
        const lock = rm == .mem and g.one(8);
        switch (k) {
            0...3 => g.legacy(.{ .op = 0xfe | wide, .w = w.w, .pp = @intFromBool(w.o16), .lock = lock }, @intCast(k & 1), rm),
            else => g.legacy(.{ .op = 0xf6 | wide, .w = w.w, .pp = @intFromBool(w.o16), .lock = lock }, if (k == 6) 2 else 3, rm),
        }
    }

    fn mul(g: *Gen) void {
        const w = g.width(false);
        const e: Enc = .{ .op = 0xf7, .w = w.w, .pp = @intFromBool(w.o16) };
        switch (g.below(8)) {
            0, 1 => g.legacy(e, 4, g.rmGpr(w.bytes, g.src())),
            2 => g.legacy(e, 5, g.rmGpr(w.bytes, g.src())),
            3 => { // xor edx, edx (or cdq); div or idiv
                if (g.one(2)) {
                    g.raw(&.{ 0x31, 0xd2 });
                } else {
                    g.start();
                    if (w.o16) g.byte(0x66);
                    if (w.w) g.byte(0x48);
                    g.byte(0x99);
                }
                g.legacy(e, if (g.one(2)) 6 else 7, g.rmGpr(w.bytes, g.src()));
            },
            4, 5 => g.legacy(.{ .map = 1, .op = 0xaf, .w = w.w, .pp = e.pp }, g.dst(), g.rmGpr(w.bytes, g.src())),
            6 => g.legacy(.{ .op = 0x6b, .w = w.w, .pp = e.pp, .imm = g.r.int(u8), .imm_n = 1 }, g.dst(), g.rmGpr(w.bytes, g.src())),
            else => g.legacy(.{ .op = 0x69, .w = w.w, .pp = e.pp, .imm = g.immediate(), .imm_n = @min(4, w.bytes) }, g.dst(), g.rmGpr(w.bytes, g.src())),
        }
    }

    fn mulx(g: *Gen) void {
        const w = !g.compat and !g.one(4);
        g.vex(.{ .pp = 3, .map = 2, .op = 0xf6, .w = w }, false, g.dst(), g.dst(), g.rmGpr(if (w) 8 else 4, g.src()));
    }

    fn bmi(g: *Gen) void {
        const w = !g.compat and g.one(2);
        const size: u32 = if (w) 8 else 4;
        const rm = g.rmGpr(size, g.src());
        const d = g.dst();
        switch (g.below(14)) {
            0 => g.vex(.{ .pp = 0, .map = 2, .op = 0xf2, .w = w }, false, d, g.src(), rm), // andn
            1 => g.vex(.{ .pp = 0, .map = 2, .op = 0xf3, .w = w }, false, @intCast(1 + g.below(3)), d, rm), // blsr, blsmsk, blsi
            2 => g.vex(.{ .pp = 0, .map = 2, .op = 0xf5, .w = w }, false, d, g.src(), rm), // bzhi
            3 => g.vex(.{ .pp = 0, .map = 2, .op = 0xf7, .w = w }, false, d, g.src(), rm), // bextr
            4 => g.vex(.{ .pp = @intCast(1 + g.below(3)), .map = 2, .op = 0xf7, .w = w }, false, d, g.src(), rm), // shlx, sarx, shrx
            5 => g.vex(.{ .pp = @intCast(2 + g.below(2)), .map = 2, .op = 0xf5, .w = w }, false, d, g.src(), rm), // pext, pdep
            6 => g.vex(.{ .pp = 3, .map = 3, .op = 0xf0, .w = w, .imm = g.r.int(u8), .imm_n = 1 }, false, d, 0, rm), // rorx
            7 => g.mulx(),
            8 => g.legacy(.{ .pp = 2, .map = 1, .op = g.pick(u8, &.{ 0xb8, 0xbc, 0xbd }), .w = w }, d, rm), // popcnt, tzcnt, lzcnt
            9 => g.legacy(.{ .map = 1, .op = if (g.one(2)) 0xbc else 0xbd, .w = w }, d, rm), // bsf, bsr
            10 => { // movbe
                g.legacy(.{ .map = 2, .op = if (g.one(2)) 0xf0 else 0xf1, .w = w }, d, .{ .mem = g.mem(size) });
            },
            11, 12 => g.crc(),
            else => g.raw(&.{ 0x0f, 0xc8 | g.pick(u8, &.{ 0, 2 }) }), // bswap
        }
    }

    fn crc(g: *Gen) void {
        const w = !g.compat and g.one(2);
        const byte_src = !w and g.one(3);
        const o16 = !w and !byte_src and g.one(4);
        const size: u32 = if (w) 8 else if (byte_src) 1 else if (o16) 2 else 4;
        g.legacy(.{ .pp = 3, .map = 2, .op = if (byte_src) 0xf0 else 0xf1, .w = w, .o16 = o16 }, g.dst(), g.rmGpr(size, if (byte_src) g.dst8() else g.src()));
    }

    fn bits(g: *Gen) void {
        const w = g.width(false);
        const e: Enc = .{ .map = 1, .op = 0, .w = w.w, .pp = @intFromBool(w.o16) };
        var x = e;
        const k: u8 = @intCast(g.below(4));
        switch (g.below(4)) {
            0 => {
                x.op = 0xa3 | k << 3;
                g.legacy(x, g.src(), .{ .reg = g.dst() });
            },
            1, 2 => {
                x.op = 0xba;
                x.imm = g.r.int(u8);
                x.imm_n = 1;
                g.legacy(x, 4 + k, g.rmGpr(w.bytes, g.dst()));
            },
            else => { // shld, shrd
                x.op = 0xa4 | (k & 1) << 3 | (k >> 1);
                if (k >> 1 == 0) {
                    x.imm = g.below(66);
                    x.imm_n = 1;
                }
                g.legacy(x, g.src(), g.rmGpr(w.bytes, g.dst()));
            },
        }
    }

    fn move(g: *Gen) void {
        const w = g.width(true);
        const wide: u8 = @intFromBool(w.bytes != 1);
        const e: Enc = .{ .op = 0, .w = w.w, .pp = @intFromBool(w.o16) };
        var x = e;
        const d = if (w.bytes == 1) g.dst8() else g.dst();
        const s = if (w.bytes == 1) g.dst8() else g.src();
        switch (g.below(16)) {
            0...3 => { // load
                x.op = 0x8a | wide;
                g.legacy(x, d, .{ .mem = g.mem(w.bytes) });
            },
            4...7 => { // store
                x.op = 0x88 | wide;
                g.legacy(x, s, .{ .mem = g.mem(w.bytes) });
            },
            8 => {
                x.op = 0x88 | wide;
                g.legacy(x, s, .{ .reg = d });
            },
            9 => {
                x.op = 0xc6 | wide;
                x.imm = g.immediate();
                x.imm_n = @min(w.bytes, 4);
                g.legacy(x, 0, g.rmGpr(w.bytes, d));
            },
            10, 11 => { // movzx, movsx
                const from16: u8 = @intCast(g.below(2));
                const size: u32 = if (from16 == 1) 2 else 1;
                g.legacy(.{ .map = 1, .op = (if (g.one(2)) @as(u8, 0xb6) else 0xbe) | from16, .w = !g.compat and g.one(2) }, g.dst(), g.rmGpr(size, if (from16 == 1) g.src() else g.dst8()));
            },
            12 => if (!g.compat) g.legacy(.{ .op = 0x63, .w = true }, d, g.rmGpr(4, g.src())) else g.raw(&.{if (g.one(2)) 0x98 else 0x99}),
            13 => { // lea
                var m = g.mem(8);
                m.seg = 0;
                g.legacy(.{ .op = 0x8d, .w = !g.compat and !g.one(3) }, g.dst(), .{ .mem = m });
            },
            14 => { // xchg, xadd, cmpxchg
                const rm = g.rmGpr(w.bytes, d);
                const k = g.below(3);
                x.op = ([_]u8{ 0x86, 0xc0, 0xb0 })[k] | wide;
                x.map = @intFromBool(k != 0);
                x.lock = rm == .mem and g.one(3);
                g.legacy(x, if (w.bytes == 1) g.dst8() else g.dst(), rm);
            },
            else => { // mov r, imm
                g.start();
                if (!g.compat) g.byte(0x40 | (if (w.w) @as(u8, 8) else 0) | (g.dstLow(d) >> 3));
                g.byte(0xb8 | (g.dstLow(d) & 7));
                g.imm(if (w.w) g.r.int(u64) else g.immediate(), if (!g.compat and w.w) 8 else 4);
            },
        }
    }
    /// AH.. as a full register would be SP..DI: the register it is part of.
    fn dstLow(_: *Gen, d: u8) u8 {
        return if (d >= 4 and d < 8) d - 4 else d;
    }

    fn flagOps(g: *Gen) void {
        switch (g.below(8)) {
            0 => g.raw(&.{0xf8}),
            1 => g.raw(&.{0xf9}),
            2 => g.raw(&.{0xf5}),
            3 => g.raw(&.{0x9e}), // sahf
            4 => g.raw(&.{0xfc}),
            5 => if (g.one(3)) g.raw(&.{0xfd}),
            else => { // pushf; xor dword [sp], flags; popf
                g.raw(&.{0x9c});
                g.legacy(.{ .op = 0x81, .imm = g.r.int(u32) & 0x8d5, .imm_n = 4 }, 6, .{ .mem = .{ .base = 4 } });
                g.raw(&.{0x9d});
            },
        }
    }

    fn push(g: *Gen, r: u8) void {
        g.start();
        if (r >= 8) g.byte(0x41);
        g.byte(0x50 | (r & 7));
    }
    fn pop(g: *Gen, r: u8) void {
        g.start();
        if (r >= 8) g.byte(0x41);
        g.byte(0x58 | (r & 7));
    }

    /// Move a pointer or the index a little.
    fn stride(g: *Gen) void {
        const p = if (g.one(4)) 5 else g.ptr();
        const by = g.pick(i8, &.{ 1, 4, 8, 8, 16, 16, 32, 32, 64, -1, -8, -16, -32, 3, 24, 120 });
        switch (g.below(6)) {
            0 => g.legacy(.{ .op = 0xff, .w = !g.compat }, @intCast(g.below(2)), .{ .reg = p }),
            1 => g.legacy(.{ .op = 0x8d, .w = !g.compat }, p, .{ .mem = .{ .base = p, .disp = by } }),
            2 => g.legacy(.{ .op = 0x83, .w = !g.compat, .imm = @bitCast(-@as(i64, by)), .imm_n = 1 }, 5, .{ .reg = p }),
            else => g.legacy(.{ .op = 0x83, .w = !g.compat, .imm = @bitCast(@as(i64, by)), .imm_n = 1 }, 0, .{ .reg = p }),
        }
    }

    // ---- vectors ----

    fn vec(g: *Gen, v: Vec) void {
        const use_vex = v.vex != 0 and (!v.legacy or g.one(2));
        const l = use_vex and (v.vex == 3 or (v.vex == 2 and g.one(2)));
        const size: u32 = if (l) 32 else if (v.pp >= 2 and v.map == 1 and v.op >= 0x10 and v.op < 0x60) (if (v.pp == 2) 4 else 8) else 16;
        var e: Enc = .{ .pp = v.pp, .map = v.map, .op = v.op, .w = v.w and !g.compat };
        if (v.imm) {
            e.imm = if (g.one(2)) g.r.int(u8) else g.below(32);
            e.imm_n = 1;
        }
        const x = g.xmm();
        const a = g.xmm();
        const mem_ok = v.form != .gr and v.form != .shift;
        const in_mem = mem_ok and g.one(if (v.form == .mr) 1 else 3);
        const mem_size: u32 = switch (v.form) {
            .rg, .rvg, .mg => if (e.w) 8 else 4,
            else => size,
        };
        const vector_rm = switch (v.form) {
            .rvm, .rm, .mr => true,
            else => false,
        };
        const rm: Rm = if (in_mem) .{ .mem = g.mem(mem_size) } else .{ .reg = if (vector_rm) g.xmm() else if (v.form == .mg) g.dst() else g.src() };
        const reg = switch (v.form) {
            .gr => g.dst(),
            .shift => g.pick(u8, if (v.op == 0x73) &.{ 2, 3, 6, 7 } else &.{ 2, 4, 6 }),
            else => x,
        };
        const rm2: Rm = if (v.form == .gr or v.form == .shift) .{ .reg = a } else rm;
        if (use_vex) {
            const vvvv: u8 = switch (v.form) {
                .rvm => if (in_mem and (v.op == 0x10 and v.pp >= 2)) 0 else a,
                .rvg, .shift => if (v.form == .shift) x else a,
                else => 0,
            };
            g.vex(e, l, reg, vvvv, rm2);
        } else g.legacy(e, reg, rm2);
    }

    fn fma(g: *Gen) void {
        const lo: u8 = @intCast(6 + g.below(10));
        const op = g.pick(u8, &.{ 0x90, 0xa0, 0xb0 }) | lo;
        const w = g.one(2);
        const scalar = lo >= 9 and lo & 1 == 1;
        const l = !scalar and g.one(2);
        const size: u32 = if (scalar) (if (w) 8 else 4) else if (l) 32 else 16;
        const rm: Rm = if (g.one(3)) .{ .mem = g.mem(size) } else .{ .reg = g.xmm() };
        g.vex(.{ .pp = 1, .map = 2, .op = op, .w = w }, l, g.xmm(), g.xmm(), rm);
    }

    /// CVT(T)SS/SD2SI.
    fn cvtInt(g: *Gen) void {
        const pp: u8 = @intCast(2 + g.below(2));
        const w = !g.compat and g.one(2);
        const e: Enc = .{ .pp = pp, .map = 1, .op = 0x2c | @as(u8, @intCast(g.below(2))), .w = w };
        const rm: Rm = if (g.one(3)) .{ .mem = g.mem(if (pp == 2) 4 else 8) } else .{ .reg = g.xmm() };
        if (g.one(2)) g.vex(e, false, g.dst(), 0, rm) else g.legacy(e, g.dst(), rm);
    }

    pub fn mxcsrValue(r: std.Random) u32 {
        var v: u32 = 0x1f80;
        if (r.boolean()) v |= r.uintLessThan(u32, 4) << 13;
        switch (r.uintLessThan(u32, 6)) {
            0 => v |= 0x8000,
            1 => v |= 0x40,
            2 => v |= 0x8040,
            else => {},
        }
        switch (r.uintLessThan(u32, 4)) {
            0 => v |= 0x20,
            1 => v |= r.uintLessThan(u32, 64),
            else => {},
        }
        if (r.uintLessThan(u32, 12) == 0) v &= ~(@as(u32, 0x80) << r.uintLessThan(u5, 6));
        return v;
    }

    fn setMxcsr(g: *Gen) void {
        const m: Mem = .{ .base = 4, .disp = -32 };
        const as_vex = g.one(3);
        if (g.one(4)) {
            const at: Rm = .{ .mem = g.mem(4) };
            return if (as_vex) g.vex(.{ .map = 1, .op = 0xae }, false, 3, 0, at) else g.legacy(.{ .map = 1, .op = 0xae }, 3, at);
        }
        g.legacy(.{ .op = 0xc7, .imm = mxcsrValue(g.r), .imm_n = 4 }, 0, .{ .mem = m });
        if (as_vex) g.vex(.{ .map = 1, .op = 0xae }, false, 2, 0, .{ .mem = m }) else g.legacy(.{ .map = 1, .op = 0xae }, 2, .{ .mem = m });
    }

    fn x87(g: *Gen) void {
        switch (g.below(6)) {
            0, 1 => g.legacy(.{ .op = if (g.one(2)) 0xd9 else 0xdd }, 0, .{ .mem = g.mem(8) }), // fld
            2 => g.legacy(.{ .op = if (g.one(2)) 0xd9 else 0xdd }, 3, .{ .mem = g.mem(8) }), // fstp
            3 => g.legacy(.{ .op = if (g.one(2)) 0xd8 else 0xdc }, @intCast(g.below(8)), .{ .mem = g.mem(8) }),
            4 => g.raw(&.{ g.pick(u8, &.{ 0xd8, 0xdc, 0xde }), 0xc0 | @as(u8, @intCast(g.below(64))) }),
            else => g.raw(&.{ g.pick(u8, &.{ 0xd9, 0xdb, 0xdd, 0xdf }), 0xc0 | @as(u8, @intCast(g.below(64))) }),
        }
    }

    fn mmx(g: *Gen) void {
        if (g.one(8)) return g.raw(&.{ 0x0f, 0x77 });
        const op = g.pick(u8, &.{ 0x6f, 0x6f, 0x7f, 0xd4, 0xf4, 0xef, 0xeb, 0xdb, 0xfc, 0xfd, 0xfe, 0x61, 0x62, 0x73, 0xd5, 0xe5, 0x6e, 0x7e });
        if (op == 0x73) return g.raw(&.{ 0x0f, 0x73, g.pick(u8, &.{ 0xd0, 0xf0 }) | @as(u8, @intCast(g.below(8))), @intCast(g.below(66)) });
        const m = op == 0x7f or g.one(3);
        g.legacy(.{ .map = 1, .op = op }, @intCast(g.below(8)), if (m) .{ .mem = g.mem(if (op == 0x6e or op == 0x7e) 4 else 8) } else .{ .reg = if (op == 0x6e) g.src() else if (op == 0x7e) g.dst() else @intCast(g.below(8)) });
    }

    // ---- control flow ----

    /// Replace the last instructions by nothing, back to `n` bytes and
    /// `count` instructions.
    fn cut(g: *Gen, n: usize, count: usize) void {
        g.n = n;
        g.count = count;
    }

    fn body(g: *Gen, most: u32) void {
        g.depth += 1;
        defer g.depth -= 1;
        for (0..1 + g.below(most)) |_| {
            if (g.full()) return;
            g.item();
        }
    }

    fn branch(g: *Gen) void {
        const cc: u8 = @intCast(g.below(16));
        g.start();
        if (g.one(3)) {
            g.bytes(&.{ 0x0f, 0x80 | cc, 0, 0, 0, 0 });
            const at = g.n;
            g.body(5);
            std.mem.writeInt(u32, g.buf[at - 4 ..][0..4], @intCast(g.n - at), .little);
            return;
        }
        g.bytes(&.{ 0x70 | cc, 0 });
        const at = g.n;
        const count = g.count;
        g.body(4);
        if (g.n - at > 127) g.cut(at, count);
        g.buf[at - 1] = @intCast(g.n - at);
    }

    fn call(g: *Gen) void {
        g.raw(&.{ 0xe8, 5, 0, 0, 0 });
        g.raw(&.{ 0xe9, 0, 0, 0, 0 });
        const at = g.n;
        const ret_imm = g.one(5);
        if (ret_imm) g.legacy(.{ .op = 0x8d, .w = !g.compat }, 4, .{ .mem = .{ .base = 4, .disp = 0 } });
        g.body(6);
        if (ret_imm) {
            g.raw(&.{ 0xc2, @intCast(8 * g.below(3)), 0 });
        } else g.raw(&.{0xc3});
        std.mem.writeInt(u32, g.buf[at - 4 ..][0..4], @intCast(g.n - at), .little);
    }

    /// mov reg, target; jmp or call reg (a forward target).
    fn indirect(g: *Gen) void {
        const d = g.dst();
        g.start();
        if (d >= 8) g.byte(0x41);
        g.byte(0xb8 | (d & 7));
        g.imm(0, 4);
        const at = g.n;
        const is_call = g.one(3);
        g.legacy(.{ .op = 0xff }, if (is_call) 2 else 4, .{ .reg = d });
        g.body(3);
        std.mem.writeInt(u32, g.buf[at - 4 ..][0..4], @intCast(g.va + g.n), .little);
        if (is_call) g.pop(d);
    }

    fn loop(g: *Gen) void {
        const was = g.in_loop;
        g.in_loop = true;
        defer g.in_loop = was;
        const n: u32 = if (g.one(6)) 100 + g.below(400) else 2 + g.below(40);
        g.start();
        g.byte(0xb9);
        g.imm(n, 4);
        if (g.one(3)) g.flagOps();
        const top = g.n;
        const plain = !g.one(4);
        const depth = g.depth;
        if (plain) g.depth = 100; // no branches: a self-loop
        g.body(if (g.one(4)) 24 else 7);
        g.depth = depth;
        for (0..g.below(3)) |_| g.stride();
        if (g.one(10) and g.n - top < 120) {
            g.start();
            g.bytes(&.{ 0xe2, 0 });
            g.buf[g.n - 1] = @bitCast(@as(i8, @intCast(@as(i64, @intCast(top)) - @as(i64, @intCast(g.n)))));
            return;
        }
        // dec ecx keeps CF across the back edge; sub does not
        if (g.one(3)) g.raw(&.{ 0x83, 0xe9, 1 }) else if (g.compat and g.one(2)) g.raw(&.{0x49}) else g.raw(&.{ 0xff, 0xc9 });
        g.start();
        if (g.n - top < 120) {
            g.bytes(&.{ 0x75, 0 });
            g.buf[g.n - 1] = @bitCast(@as(i8, @intCast(@as(i64, @intCast(top)) - @as(i64, @intCast(g.n)))));
        } else {
            g.bytes(&.{ 0x0f, 0x85 });
            g.imm(@bitCast(@as(i64, @intCast(top)) - @as(i64, @intCast(g.n + 4))), 4);
        }
    }

    fn stack(g: *Gen) void {
        switch (g.below(9)) {
            0...2 => {
                g.push(g.src());
                if (g.one(2)) g.body(3);
                g.pop(g.dst());
            },
            3 => { // push several, pop several
                const n = 2 + g.below(4);
                for (0..n) |_| g.push(g.src());
                for (0..n) |_| g.pop(g.dst());
            },
            4 => {
                if (g.one(2)) g.raw(&.{ 0x6a, g.r.int(u8) }) else {
                    g.start();
                    g.byte(0x68);
                    g.imm(g.immediate(), 4);
                }
                g.pop(g.dst());
            },
            5 => { // push m; pop m
                g.legacy(.{ .op = 0xff }, 6, .{ .mem = g.mem(8) });
                g.legacy(.{ .op = 0x8f }, 0, .{ .mem = g.mem(8) });
            },
            6, 7 => { // a frame
                g.push(5);
                g.legacy(.{ .op = 0x89, .w = !g.compat }, 4, .{ .reg = 5 });
                g.legacy(.{ .op = 0x83, .w = !g.compat, .imm = 32, .imm_n = 1 }, 5, .{ .reg = 4 });
                for (0..g.below(4)) |_| {
                    const m: Mem = .{ .base = 5, .disp = -8 * @as(i32, @intCast(g.below(5))) };
                    g.legacy(.{ .op = if (g.one(2)) 0x89 else 0x8b, .w = !g.compat and g.one(2) }, g.dst(), .{ .mem = m });
                }
                if (g.one(2)) g.body(3);
                g.raw(&.{0xc9});
            },
            else => if (g.compat) {
                g.raw(&.{0x60});
                g.body(3);
                g.raw(&.{0x61});
            } else {
                g.start();
                g.bytes(&.{ 0x66, 0x50 });
                g.start();
                g.bytes(&.{ 0x66, 0x58 });
            },
        }
    }

    /// [std;] [rep] movs, stos, lods, scas or cmps on the pointers.
    fn string(g: *Gen) void {
        if (g.in_loop) return;
        g.start();
        g.byte(0xb9);
        g.imm(g.below(if (g.one(4)) 600 else 40), 4);
        if (g.one(8)) g.raw(&.{0xfd});
        g.start();
        const op = g.pick(u8, &.{ 0xa4, 0xa4, 0xaa, 0xaa, 0xac, 0xae, 0xa6, 0xa6 });
        const w = g.width(true);
        if (w.o16) g.byte(0x66);
        if (!g.one(5)) g.byte(if ((op == 0xae or op == 0xa6) and g.one(2)) 0xf2 else 0xf3);
        if (w.w) g.byte(0x48);
        g.byte(op | @intFromBool(w.bytes != 1));
        if (g.one(2)) g.consume();
        g.raw(&.{0xfc});
    }

    /// add/adc or sub/sbb chains, as bignum code has them, between other
    /// instructions that keep or read the carry.
    fn chain(g: *Gen) void {
        const op: u8 = if (g.one(2)) 2 else 3;
        g.alu(if (op == 2) 0 else 5);
        for (0..1 + g.below(12)) |_| {
            switch (g.below(6)) {
                0 => g.mulx(),
                1, 2 => g.move(),
                3 => g.unary(),
                else => {},
            }
            g.alu(op);
        }
    }

    fn item(g: *Gen) void {
        const control = g.depth < 4;
        const k = g.below(100);
        if (k < 14 and control) return switch (g.below(12)) {
            0...4 => g.branch(),
            5, 6 => g.call(),
            7 => g.indirect(),
            8, 9 => if (g.in_loop and g.one(2)) g.branch() else g.loop(),
            else => g.stack(),
        };
        if (k < 18) return if (control) g.stack() else g.stride();
        if (k < 22) return g.stride();
        const kind: Profile = switch (g.profile) {
            .mixed => g.pick(Profile, &.{ .int, .int, .carry, .vec, .fp }),
            else => |p| if (g.one(6)) g.pick(Profile, &.{ .int, .carry, .vec, .fp }) else p,
        };
        switch (kind) {
            .mixed => unreachable,
            .int => switch (g.below(32)) {
                0...6 => g.alu(@intCast(g.below(8))),
                7...10 => g.consume(),
                11...16 => g.move(),
                17, 18 => g.unary(),
                19, 20 => g.shift(@intCast(g.pick(u8, &.{ 0, 1, 4, 5, 7, 4, 5, 7 }))),
                21, 22 => g.mul(),
                23, 24 => g.bmi(),
                25 => g.bits(),
                26 => g.flagOps(),
                27, 28 => { // test
                    const w = g.width(true);
                    g.legacy(.{ .op = 0x84 | @as(u8, @intFromBool(w.bytes != 1)), .w = w.w, .pp = @intFromBool(w.o16) }, if (w.bytes == 1) g.dst8() else g.src(), g.rmGpr(w.bytes, if (w.bytes == 1) g.dst8() else g.src()));
                },
                29 => g.string(),
                30 => if (g.one(2)) g.x87() else g.mmx(),
                else => if (g.one(6)) g.raw(if (g.compat) &.{ 0xcd, 0x80 } else &.{ 0x0f, 0x05 }) else g.crc(),
            },
            .carry => switch (g.below(10)) {
                0, 1 => g.chain(),
                2 => g.alu(if (g.one(2)) 0 else 5),
                3, 4 => g.consume(),
                5 => g.unary(),
                6 => g.mulx(),
                7 => g.flagOps(),
                8 => g.shift(@intCast(g.below(8))),
                else => g.move(),
            },
            .vec => switch (g.below(16)) {
                0...8 => g.vec(g.pick(Vec, &vec_int)),
                9...12 => g.vec(g.pick(Vec, &vec_move)),
                13, 14 => g.vec(g.pick(Vec, &vec_rare)),
                else => if (g.one(3)) g.raw(&.{ 0xc5, 0xf8 | @as(u8, if (g.one(4)) 4 else 0), 0x77 }) else g.mmx(),
            },
            .fp => switch (g.below(20)) {
                0...8 => g.vec(g.pick(Vec, &vec_fp)),
                9...12 => g.fma(),
                13...15 => g.vec(g.pick(Vec, &vec_move)),
                16, 17 => g.cvtInt(),
                18 => g.setMxcsr(),
                else => if (g.one(4)) g.x87() else g.consume(),
            },
        }
    }

    pub fn program(g: *Gen) void {
        g.profile = g.pick(Profile, &.{ .mixed, .mixed, .int, .carry, .carry, .vec, .fp, .fp });
        const items = 3 + g.below(if (g.one(4)) 90 else 25);
        for (0..items) |_| {
            if (g.full()) break;
            g.item();
        }
        g.raw(&.{0xcc});
    }
};
