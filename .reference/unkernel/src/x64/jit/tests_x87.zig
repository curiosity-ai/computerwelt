// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa
//
// x87 instructions compiled code runs (jit/x87.zig): every form compared
// with the reference executor over random and edge x87 states (values at
// the format boundaries, specials, empty and full stacks, inconsistent
// tags, every precision and rounding control, masked and unmasked
// exceptions, pending exceptions), register and memory operands, and
// memory faults.
const std = @import("std");
const t = std.testing;
const kw = @import("kw_h");
const jc = @import("../../emu/jitcore.zig");
const state = @import("../state.zig");
const xrun = @import("../run.zig");
const base = @import("tests.zig");
const x87j = @import("x87.zig");
const xops = @import("../ops.zig");
const dec = @import("../decode.zig");
const x87 = @import("../x87.zig");
const Machine = base.Machine;

const PTE_R: u64 = 1 << 1;
const PTE_W: u64 = 1 << 2;

/// An x87 instruction: opcode, ModR/M (a memory form uses [rbx+8] with its
/// reg field) and whether it is a memory form.
const Form = struct { op: u8, modrm: u8, mem: bool = false };

fn m(op: u8, reg: u3) Form {
    return .{ .op = op, .modrm = 0x43 | (@as(u8, reg) << 3), .mem = true };
}

fn r(op: u8, modrm: u8) Form {
    return .{ .op = op, .modrm = modrm };
}

const forms = blk: {
    var f: []const Form = &.{};
    // memory forms of x87.isMemoryData and the control forms
    for ([_]u8{ 0xd8, 0xd9, 0xda, 0xdb, 0xdc, 0xdd, 0xde, 0xdf }) |op| {
        for (0..8) |g| {
            const reg: u3 = @intCast(g);
            if (op == 0xd9 and (reg == 1 or reg == 4 or reg == 6)) continue;
            if (op == 0xdb and (reg == 4 or reg == 6)) continue;
            if (op == 0xdd and (reg == 4 or reg == 5 or reg == 6)) continue;
            if (op == 0xdf and (reg == 4 or reg == 6)) continue;
            f = f ++ &[_]Form{m(op, reg)};
        }
    }
    // register forms: every valid one, those naming st(i) with st(0),
    // st(1) and st(5); not FENI, FDISI, FSETPM (generic) nor the
    // transcendentals (slow; the guests cover them)
    @setEvalBranchQuota(100_000);
    for ([_]u8{ 0xd8, 0xd9, 0xda, 0xdb, 0xdc, 0xdd, 0xde, 0xdf }) |op| {
        for (0xc0..0x100) |mm| {
            const mr: u8 = @intCast(mm);
            if (!x87.validRegister(op, mr)) continue;
            const fixed = (op == 0xd9 and mr >= 0xd0 and !(mr >= 0xd8 and mr <= 0xdf)) or (op == 0xdb and mr >= 0xe0 and mr <= 0xe4) or (op == 0xdf and mr == 0xe0) or (op == 0xde and mr == 0xd9) or (op == 0xda and mr == 0xe9);
            const i = mr & 7;
            if (!fixed and i != 0 and i != 1 and i != 5) continue;
            if (op == 0xdb and mr >= 0xe0 and mr <= 0xe4 and mr != 0xe2 and mr != 0xe3) continue;
            if (op == 0xd9 and mr >= 0xf0 and mr != 0xfa and mr != 0xfc and mr != 0xf4 and mr != 0xf6 and mr != 0xf7) continue;
            f = f ++ &[_]Form{r(op, mr)};
        }
    }
    break :blk f;
};

fn nextSeed(seed: *u64) u64 {
    seed.* = seed.* *% 6364136223846793005 +% 1442695040888963407;
    return seed.* ^ (seed.* >> 29);
}

const F80 = struct { sig: u64, exp: u16 };

/// An 80-bit value: mostly normal numbers near 1 (so that sums align),
/// format boundaries of binary32/64, and specials.
fn value80(seed: *u64) F80 {
    const x = nextSeed(seed);
    const s: u16 = if (x & 1 != 0) 0x8000 else 0;
    const sig_r = nextSeed(seed);
    const sigs = [_]u64{ 1 << 63, 0xffff_ffff_ffff_ffff, 0x8000_0000_0000_0400, 0x8000_0000_0000_0c00, 0x8000_0000_0000_0401, 0x8000_0080_0000_0000, 0x8000_0180_0000_0000, 0xffff_ff80_0000_0000, 0xffff_ffff_ffff_fc00, 0x8000_0000_0000_0001, 0xc000_0000_0000_0000 };
    const sig: u64 = if ((x >> 8) & 3 == 0) sigs[(x >> 10) % sigs.len] else sig_r | (1 << 63);
    switch ((x >> 16) % 24) {
        0...9 => return .{ .sig = sig, .exp = s | @as(u16, @intCast(0x3ff8 + (x >> 24) % 16)) },
        10 => return .{ .sig = sig, .exp = s | @as(u16, @intCast(1 + (x >> 24) % 0x7ffe)) },
        11 => {
            const edges = [_]u16{ 1, 2, 0x7ffe, 0x7ffd, 0x3c00, 0x3c01, 0x3bff, 0x43fe, 0x43ff, 0x4400, 0x3f80, 0x3f81, 0x3f7f, 0x407e, 0x407f, 0x4080, 0x3bcd, 0x3f6a };
            return .{ .sig = sig, .exp = s | edges[(x >> 24) % edges.len] };
        },
        12 => return .{ .sig = 0, .exp = s },
        13 => return .{ .sig = sig_r >> @intCast(1 + (x >> 24) % 63), .exp = s }, // denormal
        14 => return .{ .sig = sig, .exp = s }, // pseudo-denormal
        15 => return .{ .sig = 1 << 63, .exp = s | 0x7fff }, // infinity
        16 => return .{ .sig = sig | (1 << 62), .exp = s | 0x7fff }, // QNaN
        17 => return .{ .sig = (sig & ~@as(u64, 1 << 62)) | 1, .exp = s | 0x7fff }, // SNaN
        18 => return .{ .sig = sig_r >> 1, .exp = s | @as(u16, @intCast(0x3fff + (x >> 24) % 4)) }, // unsupported
        19 => return .{ .sig = 0xffff_0000_0000_0000, .exp = 0xffff }, // MMX-written
        20 => return .{ .sig = sig, .exp = s | @as(u16, @intCast(0x403e + (x >> 24) % 3)) }, // integer range
        else => return .{ .sig = sig, .exp = s | @as(u16, @intCast(0x3ff0 + (x >> 24) % 32)) },
    }
}

/// 8 bytes of memory operand: binary32 and binary64 edges, integers.
fn memValue(seed: *u64) u64 {
    const x = nextSeed(seed);
    const y = nextSeed(seed);
    const s32: u64 = if (x & 1 != 0) 0x8000_0000 else 0;
    const s64: u64 = if (x & 1 != 0) 0x8000_0000_0000_0000 else 0;
    return switch ((x >> 8) % 20) {
        0...4 => s64 | (@as(u64, 0x3fe + (x >> 16) % 4) << 52) | (y & 0xf_ffff_ffff_ffff), // binary64 near 1
        5...7 => (y & 0xffff_ffff_0000_0000) | s32 | (@as(u64, 0x7e + (x >> 16) % 4) << 23) | (y & 0x7f_ffff), // binary32 near 1
        8 => s64 | (y & 0xf_ffff_ffff_ffff), // binary64 denormal or zero
        9 => s64 | 0x7ff0_0000_0000_0000 | ((y & 1) << 51) | ((y >> 8) & 7), // inf, NaN
        10 => (y & 0xffff_ffff_0000_0000) | s32 | (y & 0x7f_ffff) | (if (y & 2 != 0) @as(u64, 0x7f80_0000) else 0),
        11 => s64 | (@as(u64, if (y & 1 != 0) 0x7fe else 1) << 52) | (y >> 12),
        12 => (y & 0xffff_ffff_0000_0000) | s32 | (@as(u64, if (y & 1 != 0) 0xfe else 1) << 23) | ((y >> 9) & 0x7f_ffff),
        13 => 0,
        14 => s64,
        15 => y,
        16 => y & 0xffff,
        17 => @as(u64, @bitCast(@as(i64, @as(i16, @bitCast(@as(u16, @truncate(y))))))),
        18 => @as(u64, @bitCast(@as(i64, @as(i32, @bitCast(@as(u32, @truncate(y))))))),
        else => (y & 0xffff_ffff_ffff_0000) | 0x3fff, // an 80-bit value's exponent at +8
    };
}

fn classify(v: F80) u2 {
    return x87.classifyTag(v.sig, v.exp);
}

fn setup(mc: *Machine, code: []const u8, seed0: u64, writable: bool) void {
    var seed = seed0;
    const p0 = mc.mapPage(0x20000, PTE_R | (if (writable) PTE_W else 0));
    const words: [*]u64 = @ptrCast(@alignCast(p0.ptr));
    for (0..512) |i| words[i] = memValue(&seed);
    mc.code(0x10000, code);
    mc.regs.rip = 0x10000;
    const x = nextSeed(&seed);
    // the stack: some registers empty, a full stack, an empty one
    const empties: u8 = switch (x % 8) {
        0 => 0,
        1 => 0xff,
        2 => @truncate(nextSeed(&seed) & nextSeed(&seed)),
        else => @truncate(nextSeed(&seed) & nextSeed(&seed) & nextSeed(&seed)),
    };
    var tw: u16 = 0;
    for (&mc.regs.st, 0..) |*s, i| {
        const v = value80(&seed);
        s.sig = v.sig;
        s.exp = v.exp;
        const tag: u16 = if ((empties >> @intCast(i)) & 1 != 0) 3 else classify(v);
        tw |= tag << @intCast(2 * i);
    }
    // sometimes a tag word that does not match the values
    if ((x >> 3) % 16 == 0) tw = @truncate(nextSeed(&seed));
    mc.regs.fpu_tw = tw;
    // control: all masked mostly; every precision and rounding control
    const y = nextSeed(&seed);
    var cw: u16 = 0x40 | 0x3f | (@as(u16, @truncate(y >> 8)) & 0xf00);
    if ((y >> 16) % 8 == 0) cw &= ~@as(u16, @truncate((y >> 20) & 0x3f));
    mc.regs.fpu_cw = cw;
    var sw: u16 = @as(u16, @truncate(y >> 32)) & 0x473f;
    sw |= @as(u16, @truncate((y >> 48) & 7)) << 11;
    mc.regs.fpu_sw = sw;
    mc.regs.fpu_fop = 0x123;
    mc.regs.fpu_rip = 0x55;
    mc.regs.fpu_rdp = 0x66;
    for (&mc.regs.gpr, 0..) |*g, i| g.* = nextSeed(&seed) ^ i;
    mc.regs.gpr[state.RSP] = 0x40000 - 256;
    mc.regs.gpr[state.RBX] = 0x20000 + ((nextSeed(&seed) % 500) * 8);
    if ((x >> 8) % 16 == 0) mc.regs.gpr[state.RBX] = 0x20ff8 + (x >> 12) % 8; // across the page end (unmapped)
    mc.regs.rflags = 0x202 | (nextSeed(&seed) & 0x8d5);
    mc.cpu.icount = 0;
}

fn expectSame(a: *const Machine, b: *const Machine, ev_a: u32, ev_b: u32) !void {
    if (ev_a != ev_b or a.cpu.ev.addr != b.cpu.ev.addr or a.cpu.icount != b.cpu.icount) {
        std.debug.print("event mismatch: jit=({},{x},ic={}) ref=({},{x},ic={}) rip=({x},{x})\n", .{ ev_a, a.cpu.ev.addr, a.cpu.icount, ev_b, b.cpu.ev.addr, b.cpu.icount, a.regs.rip, b.regs.rip });
        return error.TestUnexpectedResult;
    }
    if (!std.mem.eql(u8, std.mem.asBytes(&a.regs), std.mem.asBytes(&b.regs))) {
        std.debug.print("regs mismatch: fl=({x},{x}) cw=({x},{x}) sw=({x},{x}) tw=({x},{x}) fop=({x},{x}) fip=({x},{x}) fdp=({x},{x})\n", .{ a.regs.rflags, b.regs.rflags, a.regs.fpu_cw, b.regs.fpu_cw, a.regs.fpu_sw, b.regs.fpu_sw, a.regs.fpu_tw, b.regs.fpu_tw, a.regs.fpu_fop, b.regs.fpu_fop, a.regs.fpu_rip, b.regs.fpu_rip, a.regs.fpu_rdp, b.regs.fpu_rdp });
        for (0..16) |i| {
            if (a.regs.gpr[i] != b.regs.gpr[i]) std.debug.print("  gpr[{}]: jit={x} ref={x}\n", .{ i, a.regs.gpr[i], b.regs.gpr[i] });
        }
        for (0..8) |i| {
            if (a.regs.st[i].sig != b.regs.st[i].sig or a.regs.st[i].exp != b.regs.st[i].exp) std.debug.print("  st[{}]: jit={x}/{x} ref={x}/{x}\n", .{ i, a.regs.st[i].sig, a.regs.st[i].exp, b.regs.st[i].sig, b.regs.st[i].exp });
        }
        return error.TestUnexpectedResult;
    }
    if (!std.mem.eql(u8, a.mem, b.mem)) {
        std.debug.print("memory mismatch\n", .{});
        return error.TestUnexpectedResult;
    }
}

var pool: ?*[2]Machine = null;
var pool_key: u8 = 0;

fn pair(compat: bool, writable: bool) !*[2]Machine {
    const key: u8 = @as(u8, @intFromBool(compat)) | (@as(u8, @intFromBool(writable)) << 1);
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
        for (p) |*mc| mc.deinit();
        t.allocator.destroy(p);
        pool = null;
    }
}

/// With an FS or GS prefix: both bases, which the operand's RBX leaves out.
var seg_base: u64 = 0;

fn compare(code: []const u8, compat: bool, writable: bool, seed: u64) !void {
    const ms = try pair(compat, writable);
    for (ms) |*mc| {
        setup(mc, code, seed, writable);
        mc.regs.fs_base = seg_base;
        mc.regs.gs_base = seg_base;
        mc.regs.gpr[state.RBX] -%= seg_base;
    }
    ms[0].cpu.budget = 100_000;
    const a = xrun.run(ms[0].cpu, &ms[0].regs);
    ms[1].cpu.budget = 100_000;
    const b = xrun.runRef(ms[1].cpu, &ms[1].regs);
    try expectSame(&ms[0], &ms[1], a, b);
    if (jc.enabled) try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
}

fn encode(buf: []u8, f: Form) usize {
    buf[0] = f.op;
    buf[1] = f.modrm;
    if (f.mem) {
        buf[2] = 8;
        return 3;
    }
    return 2;
}

/// The form twice (the second sees the first's state), then int3.
fn twice(buf: []u8, f: Form) usize {
    var n = encode(buf, f);
    n += encode(buf[n..], f);
    buf[n] = 0xcc;
    return n + 1;
}

fn decodeOp(bytes: []const u8, compat: bool) ?xops.Op {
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

test "x64 jit x87: the compiled forms are recognised from the generic op's packing" {
    var buf: [8]u8 = undefined;
    for ([_]bool{ false, true }) |compat| for (forms) |f| {
        const n = encode(&buf, f);
        const o = decodeOp(buf[0..n], compat) orelse return error.TestUnexpectedResult;
        try t.expect(o.h == .generic);
        const fm = x87j.form(o);
        const env_or_init = (f.mem and ((f.op == 0xd9 and (f.modrm >> 3) & 7 >= 4 and (f.modrm >> 3) & 7 != 5 and (f.modrm >> 3) & 7 != 7) or (f.op == 0xdd and (f.modrm >> 3) & 7 >= 4 and (f.modrm >> 3) & 7 != 7) or (f.op == 0xdf and ((f.modrm >> 3) & 7 == 4 or (f.modrm >> 3) & 7 == 6))));
        if (!env_or_init and fm == null) {
            std.debug.print("not compiled: {x} {x}\n", .{ f.op, f.modrm });
            return error.TestUnexpectedResult;
        }
    };
    // FS/GS overrides compile, 16-bit addressing stays generic
    try t.expect(x87j.form(decodeOp(&.{ 0x64, 0xdd, 0x43, 0x08 }, false).?) != null);
    try t.expect(x87j.form(decodeOp(&.{ 0x67, 0xdd, 0x47, 0x08 }, true).?) == null);
    try t.expect(x87j.form(decodeOp(&.{ 0xdd, 0x43, 0x08 }, false).?) != null);
}

test "x64 jit x87: every form matches the reference over edge states" {
    defer freePool();
    var seed: u64 = 0x87_0001;
    const rounds: usize = if (jc.enabled) 24 else 6;
    for ([_]bool{ false, true }) |compat| for (forms, 0..) |f, fi| for (0..rounds) |round| {
        var code: [16]u8 = undefined;
        // FS (64-bit mode) or GS overrides in some rounds
        const pre: ?u8 = if (!f.mem or round % 4 != 1) null else if (compat or round % 8 == 1) 0x65 else 0x64;
        var n: usize = 0;
        if (pre) |p| {
            code[0] = p;
            n = 1 + encode(code[1..], f);
            code[n] = p;
            n += 1 + encode(code[n + 1 ..], f);
            code[n] = 0xcc;
            n += 1;
        } else n = twice(&code, f);
        seg_base = if (pre != null) 0x1_0000 + (round % 3) * 0x7fff_0000 else 0;
        defer seg_base = 0;
        seed +%= 0x9e37_79b9;
        compare(code[0..n], compat, round % 7 != 6, seed) catch |err| {
            std.debug.print("form {} ({x}) compat={} round={}\n", .{ fi, code[0..n], compat, round });
            return err;
        };
    };
}

test "x64 jit x87: a dot product loop" {
    defer freePool();
    // fldz; 1: fldl [ebx+esi*8]; fmull [ebx+esi*8+0x800]; faddp; inc esi;
    // cmp esi, edi; jb 1b; fstpl [ebx]; fucomi st0, st0 (empty: IE); int3
    const code = [_]u8{ 0xd9, 0xee, 0xdd, 0x04, 0xf3, 0xdc, 0x8c, 0xf3, 0x00, 0x08, 0x00, 0x00, 0xde, 0xc1, 0xff, 0xc6, 0x39, 0xfe, 0x72, 0xee, 0xdd, 0x1b, 0xdb, 0xe8, 0xcc };
    for ([_]bool{ true, false }) |compat| for (0..8) |round| {
        const ms = try pair(compat, true);
        for (ms) |*mc| {
            setup(mc, &code, 77 + round, true);
            mc.regs.gpr[state.RBX] = 0x20000;
            mc.regs.gpr[state.RSI] = 0;
            mc.regs.gpr[state.RDI] = 250;
            mc.regs.fpu_tw = 0xffff;
            mc.regs.fpu_cw = 0x037f | (@as(u16, @intCast(round & 3)) << 10) | (if (round & 4 != 0) @as(u16, 0) else 0x200);
        }
        ms[0].cpu.budget = 100_000;
        const a = xrun.run(ms[0].cpu, &ms[0].regs);
        ms[1].cpu.budget = 100_000;
        const b = xrun.runRef(ms[1].cpu, &ms[1].regs);
        try expectSame(&ms[0], &ms[1], a, b);
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
    };
}
