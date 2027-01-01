// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
// Copyright (C) 2026 Gabriel Pérez
const std = @import("std");
const builtin = @import("builtin");
const c = @import("state.zig");
const d = @import("decode.zig");
const alu = @import("alu.zig");
const so = @import("simd_ops.zig");
const sse = @import("sse_avx.zig");
const x87 = @import("x87.zig");
const ops = @import("ops.zig");
const tier = @import("tier.zig");
const intops = @import("intops.zig");
const kwemu = @import("../emu/kwemu.zig");
const Op = ops.Op;
const Cpu = kwemu.Cpu;
const Regs = c.Regs;

/// A profiling key groups operand registers together, but keeps ModRM.reg
/// when it selects an instruction. Otherwise a few hot SIMD families can
/// exhaust the dictionary before the largest remaining families appear.
pub fn genericEncoding(insn: d.Insn) u64 {
    const group = switch (insn.map) {
        .one => switch (insn.op) {
            0x80...0x83, 0x8f, 0xc0, 0xc1, 0xc6, 0xc7, 0xd0...0xd3, 0xd8...0xdf, 0xf6, 0xf7, 0xfe, 0xff => true,
            else => false,
        },
        .of => switch (insn.op) {
            0x00, 0x01, 0x0d, 0x18, 0x71...0x73, 0xae, 0xba, 0xc7 => true,
            else => false,
        },
        .of38 => insn.op == 0xf3,
        .of3a => false,
    };
    const raw: u32 = @as(u32, @intFromEnum(insn.map)) << 8 | insn.op |
        @as(u32, @intFromBool(insn.is_vex)) << 10 |
        @as(u32, insn.vex_pp) << 11 |
        @as(u32, @intFromBool(insn.p_66)) << 13 |
        @as(u32, @intFromBool(insn.p_f2)) << 14 |
        @as(u32, @intFromBool(insn.p_f3)) << 15 |
        @as(u32, @intFromBool(insn.isReg())) << 16 |
        @as(u32, if (group) (insn.modrm >> 3) & 7 else 0) << 17;
    return @as(u64, raw) | 2 << 32;
}

fn countGeneric(cpu: *Cpu, insn: d.Insn, from_jit: bool) void {
    if (!kwemu.stats_on) return;
    kwemu.count(cpu, "generic_ops", 1);
    countEncoding(cpu, genericEncoding(insn), from_jit);
}

/// Page-crossing instruction dispatches, separate from a budget tail.
/// Tags 4/5 in bits 48-63 retain the full 48-bit PC for long/compat mode.
/// These keys remain exactly representable by the SDK's numeric words.
pub fn countCrossStep(cpu: *Cpu, pc: u64, compat: bool) void {
    if (!kwemu.stats_on) return;
    const tag: u64 = if (compat) 5 else 4;
    countEncoding(cpu, tag << 48 | (pc & 0xffff_ffff_ffff), false);
}

fn countFp(cpu: *Cpu, r: *const Regs, kind: u8) void {
    if (!kwemu.stats_on) return;
    // Decoded scalar arithmetic, including compiled-code handbacks. Keep
    // MXCSR controls and sticky flags distinct from instruction families.
    countEncoding(cpu, 3 << 32 | @as(u64, kind) << 16 | r.mxcsr, false);
}

fn countEncoding(cpu: *Cpu, key: u64, from_jit: bool) void {
    const raw: u32 = @truncate(key);
    const table = &cpu.priv.stats.jit.gen_words;
    var i: usize = @intCast((raw *% 0x9e37_79b1) >> 24);
    for (0..16) |_| {
        if (i == kwemu.gen_words_n - 1) i = 0;
        if (table[3 * i] == 0) table[3 * i] = key;
        if (table[3 * i] == key) {
            table[3 * i + 1 + @intFromBool(from_jit)] += 1;
            return;
        }
        i += 1;
    }
    table[3 * (kwemu.gen_words_n - 1) + 1 + @as(usize, @intFromBool(from_jit))] += 1;
}

pub const Next = enum { done, side, fault, trap, cross };

pub const Result = struct {
    next: Next,
    op: [*]const Op,
    left: u64,
};

noinline fn accessError(s: c.St, err: c.Error, op: [*]const Op, left: u64) Result {
    if (err != error.PageFault) {
        _ = c.accessTrap(s, err);
        return .{ .next = .trap, .op = op, .left = left };
    }
    return .{ .next = .fault, .op = op, .left = left };
}

const RawReader = struct {
    ptr: [*]const u8,
    pos: usize = 0,
    len: usize,

    pub inline fn next(self: *RawReader) d.DecodeError!u8 {
        if (self.pos >= self.len) return error.TooLong;
        const b = self.ptr[self.pos];
        self.pos += 1;
        return b;
    }

    pub inline fn peek(self: *RawReader) d.DecodeError!u8 {
        if (self.pos >= self.len) return error.TooLong;
        return self.ptr[self.pos];
    }
};

inline fn widthMask(size: u8) u64 {
    return switch (size) {
        8 => 0xff,
        16 => 0xffff,
        32 => 0xffff_ffff,
        else => 0xffff_ffff_ffff_ffff,
    };
}

inline fn signBit(size: u8) u64 {
    return switch (size) {
        8 => 0x80,
        16 => 0x8000,
        32 => 0x8000_0000,
        else => 0x8000_0000_0000_0000,
    };
}

inline fn sextVal(v: u64, bits: u8) u64 {
    return switch (bits) {
        8 => @bitCast(@as(i64, @as(i8, @bitCast(@as(u8, @truncate(v)))))),
        16 => @bitCast(@as(i64, @as(i16, @bitCast(@as(u16, @truncate(v)))))),
        32 => @bitCast(@as(i64, @as(i32, @bitCast(@as(u32, @truncate(v)))))),
        else => v,
    };
}

pub inline fn readGprCode(r: *const Regs, code: u8) u64 {
    if (code >= 16) return (r.gpr[code - 16] >> 8) & 0xff;
    return r.gpr[code];
}

inline fn writeGpr8Code(r: *Regs, code: u8, val: u64) void {
    if (code >= 16) {
        const idx = code - 16;
        r.gpr[idx] = (r.gpr[idx] & ~@as(u64, 0xff00)) | ((val & 0xff) << 8);
    } else {
        r.gpr[code] = (r.gpr[code] & ~@as(u64, 0xff)) | (val & 0xff);
    }
}

pub inline fn writeGprSized(r: *Regs, idx: u8, size: u8, val: u64) void {
    if (size == 8) {
        writeGpr8Code(r, idx, val);
    } else if (size == 16) {
        r.gpr[idx] = (r.gpr[idx] & ~@as(u64, 0xffff)) | (val & 0xffff);
    } else if (size == 32) {
        r.gpr[idx] = val & 0xffff_ffff;
    } else {
        r.gpr[idx] = val;
    }
}

// The decoded tier's flags: the reference executor's results (alu.zig),
// without branches on the size or the condition (the test compares them).
const fast = struct {
    const arith = c.CF | c.OF | c.SF | c.ZF | c.PF | c.AF;

    inline fn mask(size: u8) u64 {
        return @as(u64, std.math.maxInt(u64)) >> @truncate(64 - size);
    }

    /// PF, ZF and SF of the masked result `res`.
    inline fn pzs(res: u64, size: u8) u64 {
        // Bit 6 of the leading zeros' count is set only for zero.
        return (@as(u64, ~@popCount(@as(u8, @truncate(res))) & 1) << 2) | (@as(u64, @clz(res)) & c.ZF) | ((res >> @truncate(size - 8)) & c.SF);
    }

    inline fn logic(r: *Regs, v: u64, size: u8) u64 {
        const res = v & mask(size);
        r.rflags = (r.rflags & ~arith) | pzs(res, size);
        return res;
    }

    inline fn add(r: *Regs, a: u64, b: u64, carry_in: u64, size: u8) u64 {
        const res = (a +% b +% carry_in) & mask(size);
        // Bit size - 1: the carry out of it and the signed overflow.
        const top: u6 = @truncate(size - 1);
        const carry = ((a & b) | ((a | b) & ~res)) >> top;
        const over = ((a ^ res) & (b ^ res)) >> top;
        r.rflags = (r.rflags & ~arith) | (carry & 1) | ((over & 1) << 11) | ((a ^ b ^ res) & c.AF) | pzs(res, size);
        return res;
    }

    inline fn sub(r: *Regs, a: u64, b: u64, borrow_in: u64, size: u8) u64 {
        const res = (a -% b -% borrow_in) & mask(size);
        const top: u6 = @truncate(size - 1);
        const borrow = ((~a & b) | (~(a ^ b) & res)) >> top;
        const over = ((a ^ b) & (a ^ res)) >> top;
        r.rflags = (r.rflags & ~arith) | (borrow & 1) | ((over & 1) << 11) | ((a ^ b ^ res) & c.AF) | pzs(res, size);
        return res;
    }

    const Alu = struct { val: u64, write: bool };
    inline fn aluOp(r: *Regs, op: u3, a: u64, b: u64, size: u8) Alu {
        return switch (op) {
            0 => .{ .val = add(r, a, b, 0, size), .write = true },
            1 => .{ .val = logic(r, a | b, size), .write = true },
            2 => .{ .val = add(r, a, b, r.rflags & 1, size), .write = true },
            3 => .{ .val = sub(r, a, b, r.rflags & 1, size), .write = true },
            4 => .{ .val = logic(r, a & b, size), .write = true },
            5 => .{ .val = sub(r, a, b, 0, size), .write = true },
            6 => .{ .val = logic(r, a ^ b, size), .write = true },
            7 => .{ .val = sub(r, a, b, 0, size), .write = false },
        };
    }

    inline fn cond(rflags: u64, cc: u4) bool {
        // One mask per condition pair, with SF != OF in bit 12.
        const f: u32 = @as(u32, @truncate(rflags)) & 0x8c5;
        const x = f | ((((f >> 4) ^ f) & 0x80) << 5);
        const masks = [8]u16{ 0x800, 0x1, 0x40, 0x41, 0x80, 0x4, 0x1000, 0x1040 };
        return ((x & masks[cc >> 1]) != 0) != (cc & 1 != 0);
    }

    inline fn setGpr(r: *Regs, code: u8, size: u8, val: u64) void {
        if (size >= 32) {
            r.gpr[code] = val & mask(size);
        } else writeGprSized(r, code, size, val);
    }
};

/// c.readMem and c.writeMem for the decoded tier: with `easy_seg` a TLB hit
/// needs no other check.
inline fn rd(s: c.St, comptime T: type, va: u64) c.Error!T {
    if (s.priv().mem_segment < s.priv().easy_seg) if (s.m.loadHit(T, va)) |v| return v;
    return rdSlow(s, T, va);
}

noinline fn rdSlow(s: c.St, comptime T: type, va: u64) c.Error!T {
    return c.readMem(s, T, va);
}

inline fn wr(s: c.St, comptime T: type, va: u64, v: T) c.Error!void {
    if (s.priv().mem_segment < s.priv().easy_seg and s.m.storeHit(T, va, v)) return;
    return wrSlow(s, T, va, v);
}

noinline fn wrSlow(s: c.St, comptime T: type, va: u64, v: T) c.Error!void {
    return c.writeMem(s, T, va, v);
}

inline fn rdSized(s: c.St, va: u64, size: u8) c.Error!u64 {
    return switch (size) {
        8 => try rd(s, u8, va),
        16 => try rd(s, u16, va),
        32 => try rd(s, u32, va),
        else => try rd(s, u64, va),
    };
}

inline fn wrSized(s: c.St, va: u64, size: u8, value: u64) c.Error!void {
    switch (size) {
        8 => try wr(s, u8, va, @truncate(value)),
        16 => try wr(s, u16, va, @truncate(value)),
        32 => try wr(s, u32, va, @truncate(value)),
        else => try wr(s, u64, va, value),
    }
}

/// The offset of memory operand `op` in its segment.
inline fn offsetOf(r: *const Regs, op: Op) u64 {
    const base_code: u8 = op.e & 0x1f;
    var addr: u64 = op.imm;
    if (base_code < 16) addr +%= r.gpr[base_code];
    if (ops.memIndex(op)) |idx| addr +%= r.gpr[idx] << @as(u6, @truncate((op.e >> 5) & 3));
    return if ((op.e & 0x80) != 0) addr & 0xffff_ffff else addr;
}

/// calcEa (not of LEA).
inline fn easyEa(s: c.St, op: Op, compat: bool) u64 {
    const addr = offsetOf(s.r, op);
    if ((op.aux & (ops.mem_fs | ops.mem_gs)) != 0 or (compat and s.priv().easy_seg == 0)) return c.segmentAddress(s, ops.memSegment(op), addr);
    s.priv().mem_segment = if ((@as(u32, 0x3030) >> @truncate(op.e & 0x1f)) & 1 != 0) 3 else 4;
    return if (compat) addr & 0xffff_ffff else addr;
}

test "x64 decoded: flags as the reference's" {
    for (0..0x1000) |f| {
        for (0..16) |cc| try std.testing.expectEqual(c.evalCc(f, @intCast(cc)), fast.cond(f, @intCast(cc)));
    }
    const vals = [_]u64{ 0, 1, 2, 0xf, 0x10, 0x7f, 0x80, 0x81, 0xff, 0x100, 0x7fff, 0x8000, 0xffff, 0x7fff_ffff, 0x8000_0000, 0xffff_ffff, 0x1_0000_0000, 0x7fff_ffff_ffff_ffff, 0x8000_0000_0000_0000, 0xffff_ffff_ffff_ff80, 0xffff_ffff_ffff_ffff, 0x1234_5678_9abc_def0 };
    var a: Regs = .{};
    var b: Regs = .{};
    for (0..8) |op| for ([_]u8{ 8, 16, 32, 64 }) |size| for (vals) |x| for (vals) |y| for ([_]u64{ 0x202, 0xad7 }) |f| {
        a.rflags = f;
        b.rflags = f;
        const m = widthMask(size);
        const p = alu.aluOp(&a, @intCast(op), x, y, size);
        const q = fast.aluOp(&b, @intCast(op), x, y, size);
        try std.testing.expectEqual(p.val & m, q.val & m);
        try std.testing.expectEqual(p.write, q.write);
        try std.testing.expectEqual(a.rflags, b.rflags);
    };
}

pub inline fn calcEa(s: c.St, op: Op) u64 {
    const r = s.r;
    const base_code: u8 = op.e & 0x1f;
    const scale: u6 = @truncate((op.e >> 5) & 3);
    const addr32 = (op.e & 0x80) != 0;

    var addr: u64 = 0;
    if (base_code < 16) {
        addr = if (addr32) (r.gpr[base_code] & 0xffff_ffff) else r.gpr[base_code];
    }
    if (ops.memIndex(op)) |idx_code| {
        const iv = if (addr32) (r.gpr[idx_code] & 0xffff_ffff) else r.gpr[idx_code];
        addr +%= iv << scale;
    }
    addr +%= op.imm;
    if (addr32) addr &= 0xffff_ffff;
    return c.segmentAddress(s, ops.memSegment(op), addr);
}

pub inline fn readScalar(s: c.St, va: u64, size: u8) c.Error!u64 {
    return switch (size) {
        8 => try c.readMem(s, u8, va),
        16 => try c.readMem(s, u16, va),
        32 => try c.readMem(s, u32, va),
        else => try c.readMem(s, u64, va),
    };
}

pub inline fn writeScalar(s: c.St, va: u64, size: u8, value: u64) c.Error!void {
    switch (size) {
        8 => try c.writeMem(s, u8, va, @truncate(value)),
        16 => try c.writeMem(s, u16, va, @truncate(value)),
        32 => try c.writeMem(s, u32, va, @truncate(value)),
        else => try c.writeMem(s, u64, va, value),
    }
}

fn branchTarget(s: c.St, op: Op) c.Error!u64 {
    if (op.h == .jmp_r or op.h == .call_r) return c.maskVa(s.r, s.r.gpr[op.d]);
    const va = calcEa(s, op);
    return if (op.sz == 32) try c.readMem(s, u32, va) else try c.readMem(s, u64, va);
}

inline fn execShiftOp(r: *Regs, op_d: u8, kind: u8, size: u8, raw_cnt: u64) void {
    if (size < 32) return execNarrowShiftOp(r, op_d, kind, size, raw_cnt);
    const mask_cnt: u64 = if (size == 64) 63 else 31;
    const count: u8 = @intCast(raw_cnt & mask_cnt);
    if (count == 0) {
        if (size == 32) r.gpr[op_d] &= 0xffff_ffff;
        return;
    }
    if (kind >= 3) {
        const old = r.gpr[op_d];
        const v = if (size == 32)
            @as(u64, if (kind == 3) std.math.rotl(u32, @truncate(old), count) else std.math.rotr(u32, @truncate(old), count))
        else if (kind == 3) std.math.rotl(u64, old, count) else std.math.rotr(u64, old, count);
        writeGprSized(r, op_d, size, v);
        const cf = if (kind == 3) (v & 1) else (v >> @intCast(size - 1));
        const of = if (kind == 3) (v >> @intCast(size - 1)) ^ cf else (v >> @intCast(size - 1)) ^ (v >> @intCast(size - 2));
        r.rflags = (r.rflags & ~(c.CF | c.OF)) | cf | (if (count == 1) (of & 1) << 11 else 0);
        return;
    }
    const m = widthMask(size);
    const sb = signBit(size);
    var v = r.gpr[op_d] & m;
    var cf = false;
    var of = false;
    const sh: u6 = @intCast(count);
    switch (kind) {
        0 => {
            cf = ((v >> @intCast(size - count)) & 1) != 0;
            v = (v << sh) & m;
            of = ((v & sb) != 0) != cf;
        },
        1 => {
            of = (v & sb) != 0;
            cf = ((v >> @intCast(count - 1)) & 1) != 0;
            v = v >> sh;
        },
        else => {
            of = false;
            cf = ((v >> @intCast(count - 1)) & 1) != 0;
            const sx = sextVal(v, size);
            v = @as(u64, @bitCast(@as(i64, @bitCast(sx)) >> sh)) & m;
        },
    }
    writeGprSized(r, op_d, size, v);
    var f = r.rflags & ~(c.CF | c.OF | c.SF | c.ZF | c.PF | c.AF);
    if (cf) f |= c.CF;
    if (count == 1 and of) f |= c.OF;
    if (v == 0) f |= c.ZF;
    if ((v & sb) != 0) f |= c.SF;
    f |= c.parity8(@truncate(v));
    r.rflags = f;
}

// Keep narrow alias and oversized-count handling out of the wide shift
// and central dispatch code. Those paths retain their specialized rotates.
noinline fn execNarrowShiftOp(r: *Regs, op_d: u8, kind: u8, size: u8, raw_cnt: u64) void {
    std.debug.assert(size == 8 or size == 16);
    const count: u8 = @intCast(raw_cnt & 31);
    if (count == 0) return;
    if (kind >= 3) {
        const old = readGprCode(r, op_d) & widthMask(size);
        const turn = count % size;
        const v = if (turn == 0) old else blk: {
            const sh: u6 = @intCast(turn);
            const other: u6 = @intCast(size - turn);
            break :blk (if (kind == 3) (old << sh) | (old >> other) else (old >> sh) | (old << other)) & widthMask(size);
        };
        writeGprSized(r, op_d, size, v);
        const cf = if (kind == 3) (v & 1) else (v >> @intCast(size - 1));
        const of = if (kind == 3) (v >> @intCast(size - 1)) ^ cf else (v >> @intCast(size - 1)) ^ (v >> @intCast(size - 2));
        r.rflags = (r.rflags & ~(c.CF | c.OF)) | cf | (if (count == 1) (of & 1) << 11 else 0);
        return;
    }
    const m = widthMask(size);
    const sb = signBit(size);
    var v = readGprCode(r, op_d) & m;
    var cf = false;
    var of = false;
    const sh: u6 = @intCast(count);
    switch (kind) {
        0 => {
            if (count >= size) {
                cf = count == size and (v & 1) != 0;
                v = 0;
            } else {
                cf = ((v >> @intCast(size - count)) & 1) != 0;
                v = (v << sh) & m;
            }
            of = ((v & sb) != 0) != cf;
        },
        1 => {
            of = (v & sb) != 0;
            if (count >= size) {
                cf = count == size and (v & sb) != 0;
                v = 0;
            } else {
                cf = ((v >> @intCast(count - 1)) & 1) != 0;
                v = v >> sh;
            }
        },
        else => {
            of = false;
            if (count >= size) {
                cf = (v & sb) != 0;
                v = if (cf) m else 0;
            } else {
                cf = ((v >> @intCast(count - 1)) & 1) != 0;
                const sx = sextVal(v, size);
                v = @as(u64, @bitCast(@as(i64, @bitCast(sx)) >> sh)) & m;
            }
        },
    }
    writeGprSized(r, op_d, size, v);
    var f = r.rflags & ~(c.CF | c.OF | c.SF | c.ZF | c.PF | c.AF);
    if (cf) f |= c.CF;
    if (count == 1 and of) f |= c.OF;
    if (v == 0) f |= c.ZF;
    if ((v & sb) != 0) f |= c.SF;
    f |= c.parity8(@truncate(v));
    r.rflags = f;
}

inline fn mulSigned64(a: u64, b: u64) struct { hi: u64, lo: u64 } {
    const p = c.fpu.mul64(a, b);
    var hi = p.hi;
    if (@as(i64, @bitCast(a)) < 0) hi -%= b;
    if (@as(i64, @bitCast(b)) < 0) hi -%= a;
    return .{ .hi = hi, .lo = p.lo };
}

/// One-operand MUL or IMUL of 32 or 64 bits: RDX:RAX = RAX * b.
noinline fn execMulAcc(r: *Regs, signed: bool, b: u64, size: u8) void {
    var truncated: bool = undefined;
    if (size == 32) {
        const a32 = r.gpr[c.RAX] & 0xffff_ffff;
        const b32 = b & 0xffff_ffff;
        const p: u64 = if (signed) @bitCast(@as(i64, @as(i32, @bitCast(@as(u32, @truncate(a32))))) * @as(i64, @as(i32, @bitCast(@as(u32, @truncate(b32)))))) else a32 * b32;
        r.gpr[c.RAX] = p & 0xffff_ffff;
        r.gpr[c.RDX] = p >> 32;
        truncated = if (signed) p != sextVal(p, 32) else (p >> 32) != 0;
    } else {
        var hi: u64 = undefined;
        var lo: u64 = undefined;
        if (signed) {
            const p = mulSigned64(r.gpr[c.RAX], b);
            hi = p.hi;
            lo = p.lo;
        } else {
            const p = c.fpu.mul64(r.gpr[c.RAX], b);
            hi = p.hi;
            lo = p.lo;
        }
        r.gpr[c.RAX] = lo;
        r.gpr[c.RDX] = hi;
        truncated = if (signed) hi != (if (@as(i64, @bitCast(lo)) < 0) @as(u64, std.math.maxInt(u64)) else 0) else hi != 0;
    }
    r.rflags = (r.rflags & ~(c.CF | c.OF)) | (if (truncated) @as(u64, c.CF | c.OF) else 0);
}

inline fn execImul(r: *Regs, dst: u8, a_in: u64, b_in: u64, size: u8) void {
    const a = sextVal(a_in, size);
    const b = sextVal(b_in, size);
    const p = mulSigned64(a, b);
    const res = p.lo & widthMask(size);
    const trunc = sextVal(res, size) != p.lo or ((@as(i64, @bitCast(p.lo)) < 0) and p.hi != 0xffff_ffff_ffff_ffff) or ((@as(i64, @bitCast(p.lo)) >= 0) and p.hi != 0);
    writeGprSized(r, dst, size, res);
    var f = r.rflags & ~(c.CF | c.OF);
    if (trunc) f |= (c.CF | c.OF);
    r.rflags = f;
}

/// BSF (d bit 4 clear) or BSR into r(d & 15), as alu.zig execBitScanCore:
/// a zero source sets ZF and keeps the register (zero-extended at 32 bits).
noinline fn execBitScan(r: *Regs, d_rev: u8, src: u64, size: u8) void {
    const dst = d_rev & 15;
    const v = src & widthMask(size);
    if (v == 0) {
        r.rflags |= c.ZF;
        if (size == 32) r.gpr[dst] &= 0xffff_ffff;
        return;
    }
    r.rflags &= ~c.ZF;
    writeGprSized(r, dst, size, if (d_rev & 16 != 0) 63 - @as(u64, @clz(v)) else @ctz(v));
}

/// MULX: hi into `hi`, lo into `lo` (hi wins when they are the same).
noinline fn execMulx(r: *Regs, hi: u8, lo: u8, src: u64, size: u8) void {
    const m = widthMask(size);
    const a = r.gpr[c.RDX] & m;
    const b = src & m;
    if (size == 32) {
        const prod = a * b;
        writeGprSized(r, lo, 32, prod & 0xffff_ffff);
        writeGprSized(r, hi, 32, prod >> 32);
    } else {
        const prod = c.fpu.mul64(a, b);
        writeGprSized(r, lo, 64, prod.lo);
        writeGprSized(r, hi, 64, prod.hi);
    }
}

/// SHLD/SHRD between registers (ops.zig shd_r), as alu.zig execShldShrd.
noinline fn execShd(r: *Regs, op: Op) void {
    const size = op.sz;
    const count: u8 = @truncate(if (op.aux & 2 != 0) r.gpr[c.RCX] & (if (size == 64) @as(u64, 63) else 31) else op.imm);
    if (count == 0) {
        writeGprSized(r, op.d, size, r.gpr[op.d]);
        return;
    }
    const m = widthMask(size);
    const sb: u64 = @as(u64, 1) << @intCast(size - 1);
    const dst = r.gpr[op.d] & m;
    const src = r.gpr[op.e] & m;
    const res, const cf = if (op.aux & 1 == 0) .{
        ((dst << @intCast(count)) | (src >> @intCast(size - count))) & m,
        (dst >> @intCast(size - count)) & 1,
    } else .{
        ((dst >> @intCast(count)) | (src << @intCast(size - count))) & m,
        (dst >> @intCast(count - 1)) & 1,
    };
    writeGprSized(r, op.d, size, res);
    var f = r.rflags & ~(c.CF | c.OF | c.SF | c.ZF | c.PF | c.AF);
    if (cf != 0) f |= c.CF;
    if (count == 1 and ((dst ^ res) & sb) != 0) f |= c.OF;
    if (res == 0) f |= c.ZF;
    if ((res & sb) != 0) f |= c.SF;
    f |= c.parity8(@truncate(res));
    r.rflags = f;
}

/// bit_r `op`: the r/m source is register e (the low four bits of e).
inline fn execBit(r: *Regs, op: Op) void {
    execBitSrc(r, op, r.gpr[op.e & 0xf]);
}

/// bit_r `op` with its r/m source `src` (bit_m: the memory operand).
noinline fn execBitSrc(r: *Regs, op: Op, src: u64) void {
    const bk: ops.BitKind = @enumFromInt(op.aux);
    const size = op.sz;
    const m = widthMask(size);
    const sb = signBit(size);
    const s1_reg: u8 = op.e >> 4;
    switch (bk) {
        .bswap => {
            if (size == 64) {
                r.gpr[op.d] = @byteSwap(r.gpr[op.d]);
            } else {
                const v: u32 = @truncate(r.gpr[op.d]);
                r.gpr[op.d] = @byteSwap(v);
            }
        },
        .popcnt => {
            const v = src & m;
            const cnt: u64 = @popCount(v);
            writeGprSized(r, op.d, size, cnt);
            var f = r.rflags & ~(c.CF | c.OF | c.SF | c.ZF | c.AF | c.PF);
            if (cnt == 0) f |= c.ZF;
            r.rflags = f;
        },
        .lzcnt => {
            const v = src & m;
            const cnt: u64 = if (v == 0) size else if (size == 32) @clz(@as(u32, @truncate(v))) else @clz(v);
            writeGprSized(r, op.d, size, cnt);
            var f = r.rflags & ~(c.CF | c.ZF);
            if (v == 0) f |= c.CF;
            if (cnt == 0) f |= c.ZF;
            r.rflags = f;
        },
        .tzcnt => {
            const v = src & m;
            const cnt: u64 = if (v == 0) size else if (size == 32) @ctz(@as(u32, @truncate(v))) else @ctz(v);
            writeGprSized(r, op.d, size, cnt);
            var f = r.rflags & ~(c.CF | c.ZF);
            if (v == 0) f |= c.CF;
            if (cnt == 0) f |= c.ZF;
            r.rflags = f;
        },
        .andn => {
            const v1 = r.gpr[s1_reg] & m;
            const v2 = src & m;
            const res = ((~v1) & v2) & m;
            writeGprSized(r, op.d, size, res);
            var f = r.rflags & ~(c.CF | c.OF | c.ZF | c.SF);
            if (res == 0) f |= c.ZF;
            if ((res & sb) != 0) f |= c.SF;
            r.rflags = f;
        },
        .mulx => execMulx(r, op.d, s1_reg, src, size),
        .bzhi => {
            const idx: u8 = @truncate(r.gpr[s1_reg]);
            const v = src & m;
            const res = if (idx >= size) v else v & ((@as(u64, 1) << @intCast(idx)) - 1);
            writeGprSized(r, op.d, size, res);
            var f = r.rflags & ~(c.CF | c.OF | c.ZF | c.SF);
            if (idx >= size) f |= c.CF;
            if (res == 0) f |= c.ZF;
            if ((res & sb) != 0) f |= c.SF;
            r.rflags = f;
        },
        .bextr => {
            const ctl = r.gpr[s1_reg] & m;
            const start: u8 = @truncate(ctl & 0xff);
            const len: u8 = @truncate((ctl >> 8) & 0xff);
            const v = src & m;
            var res: u64 = 0;
            if (start < size and len > 0) {
                const shifted = v >> @intCast(start);
                res = if (len >= size) shifted else shifted & ((@as(u64, 1) << @intCast(len)) - 1);
            }
            writeGprSized(r, op.d, size, res);
            var f = r.rflags & ~(c.CF | c.OF | c.ZF);
            if (res == 0) f |= c.ZF;
            r.rflags = f;
        },
        .pdep, .pext => {
            const v = r.gpr[s1_reg] & m;
            var res: u64 = 0;
            var mask = src & m;
            var bit: u64 = 1;
            while (mask != 0) {
                const lsb = mask & (0 -% mask);
                if (bk == .pdep) {
                    if ((v & bit) != 0) res |= lsb;
                } else if ((v & lsb) != 0) res |= bit;
                bit <<= 1;
                mask &= mask -% 1;
            }
            writeGprSized(r, op.d, size, res);
        },
        .shlx => {
            const sh: u6 = @intCast(r.gpr[s1_reg] & (size - 1));
            const res = ((src & m) << sh) & m;
            writeGprSized(r, op.d, size, res);
        },
        .shrx => {
            const sh: u6 = @intCast(r.gpr[s1_reg] & (size - 1));
            const res = (src & m) >> sh;
            writeGprSized(r, op.d, size, res);
        },
        .sarx => {
            const sh: u6 = @intCast(r.gpr[s1_reg] & (size - 1));
            const sx = sextVal(src & m, size);
            const res = @as(u64, @bitCast(@as(i64, @bitCast(sx)) >> sh)) & m;
            writeGprSized(r, op.d, size, res);
        },
        .rorx => {
            const v = src & m;
            const cnt: u6 = @intCast(op.imm & (size - 1));
            const res = if (size == 64) std.math.rotr(u64, v, cnt) else std.math.rotr(u32, @truncate(v), @as(u5, @intCast(cnt)));
            writeGprSized(r, op.d, size, res);
        },
        .blsi, .blsmsk, .blsr => {
            const v = src & m;
            const res = switch (bk) {
                .blsr => (v & (v -% 1)) & m,
                .blsmsk => (v ^ (v -% 1)) & m,
                else => (v & (0 -% v)) & m,
            };
            writeGprSized(r, op.d, size, res);
            var f = r.rflags & ~(c.CF | c.OF | c.ZF | c.SF);
            if (bk == .blsi) {
                if (v != 0) f |= c.CF;
            } else {
                if (v == 0) f |= c.CF;
            }
            if (res == 0) f |= c.ZF;
            if ((res & sb) != 0) f |= c.SF;
            r.rflags = f;
        },
    }
}

inline fn writeVecOut(r: *Regs, dst: u4, is_vex: bool, is_256: bool, v: [4]u64) void {
    if (!is_vex) {
        r.ymm[dst][0] = v[0];
        r.ymm[dst][1] = v[1];
    } else if (!is_256) {
        r.ymm[dst] = .{ v[0], v[1], 0, 0 };
    } else {
        r.ymm[dst] = v;
    }
}

inline fn getL8(v: [4]u64, i: usize) u8 {
    return @truncate(v[i >> 3] >> @intCast((i & 7) * 8));
}
inline fn setL8(v: *[4]u64, i: usize, val: u8) void {
    const sh: u6 = @intCast((i & 7) * 8);
    v[i >> 3] = (v[i >> 3] & ~(@as(u64, 0xff) << sh)) | (@as(u64, val) << sh);
}
inline fn getL16(v: [4]u64, i: usize) u16 {
    return @truncate(v[i >> 2] >> @intCast((i & 3) * 16));
}
inline fn setL16(v: *[4]u64, i: usize, val: u16) void {
    const sh: u6 = @intCast((i & 3) * 16);
    v[i >> 2] = (v[i >> 2] & ~(@as(u64, 0xffff) << sh)) | (@as(u64, val) << sh);
}
inline fn getL32(v: [4]u64, i: usize) u32 {
    return @truncate(v[i >> 1] >> @intCast((i & 1) * 32));
}
inline fn setL32(v: *[4]u64, i: usize, val: u32) void {
    const sh: u6 = @intCast((i & 1) * 32);
    v[i >> 1] = (v[i >> 1] & ~(@as(u64, 0xffff_ffff) << sh)) | (@as(u64, val) << sh);
}

inline fn saturatingAddSub(comptime T: type, comptime subtract: bool, a: T, b: T, signed: bool) T {
    if (signed) {
        const S = if (T == u8) i8 else i16;
        const x: S = @bitCast(a);
        const y: S = @bitCast(b);
        return @bitCast(if (subtract) x -| y else x +| y);
    }
    return if (subtract) a -| b else a +| b;
}

/// vec_f `op` (ops_f.zig) with its r/m source `b`, as sse_avx.zig execSimd
/// computes the instruction: false, changing nothing, for a float kind with
/// an MXCSR exception unmasked (the reference executor then raises #XM
/// exactly).
noinline fn execVecF(r: *Regs, op: Op, b: [4]u64) bool {
    const F = ops.vf;
    const k = F.kind(op);
    switch (k) {
        .arith, .minmax, .sqrt, .cmp, .cvt2si, .comi, .cvt, .round => if (!fpMasked(r)) return false,
        else => {},
    }
    const is_vex = (op.sz & 0x80) != 0;
    const wide = (op.sz & 0x40) != 0;
    const dst: u4 = @truncate(op.d);
    const a = r.ymm[@as(u4, @truncate(op.e >> 4))];
    const imm = op.imm;
    const f64k = (imm & 8) != 0;
    const n32: usize = if (wide) 8 else 4;
    const n64: usize = if (wide) 4 else 2;
    switch (k) {
        .arith => {
            var out = a;
            switch (@as(F.Arith, @enumFromInt(@as(u3, @truncate(imm))))) {
                inline .add, .sub, .mul, .div => |ar| {
                    const o2 = switch (ar) {
                        .add => .add,
                        .sub => .sub,
                        .mul => .mul,
                        else => .div,
                    };
                    if (f64k) {
                        for (0..n64) |i| out[i] = so.f64Op(r, a[i], b[i], o2);
                    } else for (0..n32) |i| setL32(&out, i, so.f32Op(r, getL32(a, i), getL32(b, i), o2));
                },
                .addsub => {
                    out = .{ 0, 0, 0, 0 };
                    if (f64k) {
                        for (0..n64) |i| out[i] = if ((i & 1) == 0) so.f64Op(r, a[i], b[i], .sub) else so.f64Op(r, a[i], b[i], .add);
                    } else for (0..n32) |i| setL32(&out, i, if ((i & 1) == 0) so.f32Op(r, getL32(a, i), getL32(b, i), .sub) else so.f32Op(r, getL32(a, i), getL32(b, i), .add));
                },
                .hadd, .hsub => |ar| {
                    out = .{ 0, 0, 0, 0 };
                    const sub = ar == .hsub;
                    for (0..(if (wide) @as(usize, 2) else 1)) |h| {
                        if (f64k) {
                            const q = h * 2;
                            out[q] = if (sub) so.f64Op(r, a[q], a[q + 1], .sub) else so.f64Op(r, a[q], a[q + 1], .add);
                            out[q + 1] = if (sub) so.f64Op(r, b[q], b[q + 1], .sub) else so.f64Op(r, b[q], b[q + 1], .add);
                        } else {
                            const q = h * 4;
                            inline for (0..4) |j| {
                                const v = if (j < 2) a else b;
                                const x = getL32(v, q + (j & 1) * 2);
                                const y = getL32(v, q + (j & 1) * 2 + 1);
                                setL32(&out, q + j, if (sub) so.f32Op(r, x, y, .sub) else so.f32Op(r, x, y, .add));
                            }
                        }
                    }
                },
            }
            writeVecOut(r, dst, is_vex, wide, out);
        },
        .minmax => {
            const is_max = (imm & 1) != 0;
            var out = a;
            if (f64k) {
                for (0..n64) |i| out[i] = so.f64MinMax(r, a[i], b[i], is_max);
            } else for (0..n32) |i| setL32(&out, i, so.f32MinMax(r, getL32(a, i), getL32(b, i), is_max));
            writeVecOut(r, dst, is_vex, wide, out);
        },
        .sqrt => {
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            if (f64k) {
                for (0..n64) |i| out[i] = so.f64Sqrt(r, b[i]);
            } else for (0..n32) |i| setL32(&out, i, so.f32Sqrt(r, getL32(b, i)));
            writeVecOut(r, dst, is_vex, wide, out);
        },
        .cmp => {
            const pred: u5 = @truncate(imm >> 4);
            var out = a;
            if (f64k) {
                for (0..n64) |i| out[i] = if (so.f64Cmp(r, a[i], b[i], pred)) 0xffff_ffff_ffff_ffff else 0;
            } else for (0..n32) |i| setL32(&out, i, if (so.f32Cmp(r, getL32(a, i), getL32(b, i), pred)) 0xffff_ffff else 0);
            writeVecOut(r, dst, is_vex, wide, out);
        },
        .cvt2si => {
            const rm = if ((imm & 1) != 0) c.fpu.RTZ else so.mxcsrRm(r.mxcsr);
            const sz: u8 = if ((imm & 2) != 0) 64 else 32;
            const res = if (f64k)
                (if (sz == 32) so.f64ToInt(r, b[0], rm, 32) else so.f64ToInt(r, b[0], rm, 64))
            else
                (if (sz == 32) so.f32ToInt(r, getL32(b, 0), rm, 32) else so.f32ToInt(r, getL32(b, 0), rm, 64));
            c.setGpr(r, dst, sz, true, res);
        },
        .comi => {
            const sig = (imm & 1) != 0;
            var unord = false;
            var lt = false;
            var eq = false;
            if (!f64k) {
                const x = getL32(a, 0);
                const y = getL32(b, 0);
                if (c.fpu.F32.isNan(x) or c.fpu.F32.isNan(y)) {
                    unord = true;
                    if (sig or c.fpu.F32.isSnan(x) or c.fpu.F32.isSnan(y)) r.mxcsr |= 1;
                } else {
                    const fa: f32 = @bitCast(so.input32(r, x));
                    const fb: f32 = @bitCast(so.input32(r, y));
                    eq = fa == fb;
                    lt = fa < fb;
                }
            } else {
                if (c.fpu.F64.isNan(a[0]) or c.fpu.F64.isNan(b[0])) {
                    unord = true;
                    if (sig or c.fpu.F64.isSnan(a[0]) or c.fpu.F64.isSnan(b[0])) r.mxcsr |= 1;
                } else {
                    const fa: f64 = @bitCast(so.input64(r, a[0]));
                    const fb: f64 = @bitCast(so.input64(r, b[0]));
                    eq = fa == fb;
                    lt = fa < fb;
                }
            }
            var f = r.rflags & ~(c.ZF | c.PF | c.CF | c.OF | c.SF | c.AF);
            if (unord) f |= (c.ZF | c.PF | c.CF) else if (eq) f |= c.ZF else if (lt) f |= c.CF;
            r.rflags = f;
        },
        .cvt => {
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            var fl: u32 = 0;
            const mrm = so.mxcsrRm(r.mxcsr);
            switch (@as(F.Cvt, @enumFromInt(@as(u4, @truncate(imm))))) {
                .dq2ps => {
                    for (0..n32) |i| {
                        const x: i32 = @bitCast(getL32(b, i));
                        const mag: u64 = if (x < 0) 0 -% @as(u64, @bitCast(@as(i64, x))) else @intCast(x);
                        setL32(&out, i, c.fpu.F32.fromInt(x < 0, mag, mrm, &fl));
                    }
                    so.mergeMxcsr(r, fl);
                },
                .ttps2dq, .ps2dq => |cv| {
                    const rm = if (cv == .ttps2dq) c.fpu.RTZ else mrm;
                    for (0..n32) |i| setL32(&out, i, @truncate(so.f32ToInt(r, getL32(b, i), rm, 32)));
                },
                .dq2pd => {
                    for (0..n64) |i| {
                        const x: i32 = @bitCast(getL32(b, i));
                        const mag: u64 = if (x < 0) 0 -% @as(u64, @bitCast(@as(i64, x))) else @intCast(x);
                        out[i] = c.fpu.F64.fromInt(x < 0, mag, mrm, &fl);
                    }
                    so.mergeMxcsr(r, fl);
                },
                .ttpd2dq, .pd2dq => |cv| {
                    const rm = if (cv == .ttpd2dq) c.fpu.RTZ else mrm;
                    for (0..n64) |i| setL32(&out, i, @truncate(so.f64ToInt(r, b[i], rm, 32)));
                    writeVecOut(r, dst, is_vex, false, out);
                    return true;
                },
                .ps2pd => {
                    for (0..n64) |i| out[i] = c.fpu.F64.fromOther(u32, getL32(b, i), mrm, &fl);
                    so.mergeMxcsr(r, fl);
                },
                .pd2ps => {
                    for (0..n64) |i| setL32(&out, i, c.fpu.F32.fromOther(u64, b[i], mrm, &fl));
                    so.mergeMxcsr(r, fl);
                    writeVecOut(r, dst, is_vex, false, out);
                    return true;
                },
                .ss2sd, .sd2ss => |cv| {
                    out = a;
                    if (cv == .ss2sd) {
                        out[0] = c.fpu.F64.fromOther(u32, getL32(b, 0), mrm, &fl);
                    } else setL32(&out, 0, c.fpu.F32.fromOther(u64, b[0], mrm, &fl));
                    so.mergeMxcsr(r, fl);
                },
            }
            writeVecOut(r, dst, is_vex, wide, out);
        },
        .round => {
            const ri: u8 = @truncate(imm & 0xf);
            const rm: u32 = if ((ri & 4) != 0) so.mxcsrRm(r.mxcsr) else switch (ri & 3) {
                0 => c.fpu.RNE,
                1 => c.fpu.RDN,
                2 => c.fpu.RUP,
                else => c.fpu.RTZ,
            };
            const nx = (ri & 8) == 0;
            const is64 = (imm & 0x10) != 0;
            var out = a;
            if ((imm & 0x20) != 0) {
                if (is64) {
                    out[0] = so.round64(r, b[0], rm, nx);
                } else setL32(&out, 0, so.round32(r, getL32(b, 0), rm, nx));
            } else if (is64) {
                for (0..n64) |i| out[i] = so.round64(r, b[i], rm, nx);
            } else for (0..n32) |i| setL32(&out, i, so.round32(r, getL32(b, i), rm, nx));
            writeVecOut(r, dst, is_vex, wide, out);
        },
        .shuf => {
            const i8v: u8 = @truncate(imm);
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            if ((imm & 0x100) != 0) {
                out[0] = a[i8v & 1];
                out[1] = b[(i8v >> 1) & 1];
                if (wide) {
                    out[2] = a[2 + ((i8v >> 2) & 1)];
                    out[3] = b[2 + ((i8v >> 3) & 1)];
                }
            } else for (0..(if (wide) @as(usize, 2) else 1)) |h| {
                const q = h * 4;
                setL32(&out, q, getL32(a, q + (i8v & 3)));
                setL32(&out, q + 1, getL32(a, q + ((i8v >> 2) & 3)));
                setL32(&out, q + 2, getL32(b, q + ((i8v >> 4) & 3)));
                setL32(&out, q + 3, getL32(b, q + ((i8v >> 6) & 3)));
            }
            writeVecOut(r, dst, is_vex, wide, out);
        },
        .movq2 => {
            var out = a;
            out[imm & 1] = b[(imm >> 1) & 1];
            writeVecOut(r, dst, is_vex, false, out);
        },
        .dup => {
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            if (imm == 0) {
                out = .{ b[0], b[0], b[2], b[2] };
            } else for (0..n32 / 2) |i| {
                const v = getL32(b, i * 2 + @as(usize, @intFromBool(imm == 2)));
                setL32(&out, i * 2, v);
                setL32(&out, i * 2 + 1, v);
            }
            writeVecOut(r, dst, is_vex, wide, out);
        },
        .movmsk => {
            var mask: u32 = 0;
            if (f64k) {
                for (0..n64) |i| mask |= @as(u32, @intCast(b[i] >> 63)) << @intCast(i);
            } else for (0..n32) |i| mask |= (getL32(b, i) >> 31) << @intCast(i);
            c.setGpr(r, dst, 32, true, mask);
        },
        .ptest => {
            const mask: u64 = switch (imm) {
                1 => 0x8000_0000_8000_0000,
                2 => 0x8000_0000_0000_0000,
                else => std.math.maxInt(u64),
            };
            var and_bits: u64 = 0;
            var andn_bits: u64 = 0;
            for (0..n64) |i| {
                and_bits |= a[i] & b[i] & mask;
                andn_bits |= ~a[i] & b[i] & mask;
            }
            r.rflags = (r.rflags & ~(c.ZF | c.CF | c.OF | c.SF | c.AF | c.PF)) |
                (if (and_bits == 0) c.ZF else @as(u64, 0)) |
                (if (andn_bits == 0) c.CF else @as(u64, 0));
        },
        .halves => {
            const sel = struct {
                fn f(x: [4]u64, y: [4]u64, q: u64) [2]u64 {
                    return switch (q & 7) {
                        0 => .{ x[0], x[1] },
                        1 => .{ x[2], x[3] },
                        2 => .{ y[0], y[1] },
                        3 => .{ y[2], y[3] },
                        else => .{ 0, 0 },
                    };
                }
            }.f;
            const lo = sel(a, b, imm);
            const hi = sel(a, b, imm >> 4);
            r.ymm[dst] = .{ lo[0], lo[1], hi[0], hi[1] };
        },
        .perm4x64 => {
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            for (0..4) |i| out[i] = b[(imm >> @intCast(i * 2)) & 3];
            r.ymm[dst] = out;
        },
        .permd => {
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            for (0..8) |i| setL32(&out, i, getL32(b, getL32(a, i) & 7));
            r.ymm[dst] = out;
        },
        .permilpd => {
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            for (0..n64) |i| out[i] = b[(i & ~@as(usize, 1)) + ((imm >> @intCast(i)) & 1)];
            writeVecOut(r, dst, true, wide, out);
        },
        .permilv => {
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            if ((imm & 0x100) == 0) {
                for (0..(if (wide) @as(usize, 2) else 1)) |h| {
                    const q = h * 4;
                    for (0..4) |i| setL32(&out, q + i, getL32(a, q + (getL32(b, q + i) & 3)));
                }
            } else for (0..n64) |i| {
                out[i] = a[(i & ~@as(usize, 1)) + ((b[i] >> 1) & 1)];
            }
            writeVecOut(r, dst, true, wide, out);
        },
        .insertps => {
            var out = a;
            setL32(&out, (imm >> 4) & 3, getL32(b, (imm >> 6) & 3));
            for (0..4) |i| {
                if ((imm & (@as(u64, 1) << @intCast(i))) != 0) setL32(&out, i, 0);
            }
            writeVecOut(r, dst, is_vex, false, out);
        },
    }
    return true;
}

/// FMA op `op` with every MXCSR exception masked: its memory operand read
/// as the reference executor reads it (sse_avx.zig readVecBytes), then
/// jitFma's computation.
noinline fn execFmaOp(s: c.St, op: Op, next_pc: u64, is_compat: bool) c.Error!void {
    const is_mem = (op.aux & 0x80) != 0;
    var buf: [32]u8 = @splat(0);
    if (is_mem) {
        const va = try c.checkAccessVa(s, calcEa(s, ops.immediateMemAddress(op, next_pc, is_compat)));
        switch (ops.fmaBytes(op)) {
            4 => std.mem.writeInt(u32, buf[0..4], try c.readMem(s, u32, va), .little),
            8 => std.mem.writeInt(u64, buf[0..8], try c.readMem(s, u64, va), .little),
            16 => {
                const x = try c.readMem128(s, va);
                std.mem.writeInt(u64, buf[0..8], x[0], .little);
                std.mem.writeInt(u64, buf[8..16], x[1], .little);
            },
            else => {
                const x = try c.readMem256(s, va);
                for (0..4) |i| std.mem.writeInt(u64, buf[i * 8 ..][0..8], x[i], .little);
            },
        }
    }
    const vvvv: u64 = (op.imm >> 32) & 0xf;
    const rm: u64 = if (is_mem) 0 else op.e & 0xf;
    const meta: u64 = @as(u64, op.d) | (rm << 4) | (vvvv << 8) | (((op.imm >> 40) & 0xff) << 16) | (((op.imm >> 48) & 3) << 24) | (@as(u64, @intFromBool(is_mem)) << 26);
    _ = jitFma(@intFromPtr(s.r), @intFromPtr(s.m), meta, @intFromPtr(&buf));
}

/// A vec_f memory operand as compiled code loads it (jit/vec.zig emitMem):
/// up to 8 bytes splat across the low 128 bits.
fn splatVecF(v: [4]u64, n: u8) [4]u64 {
    return switch (n) {
        4 => blk: {
            const x = (v[0] & 0xffff_ffff) | (v[0] << 32);
            break :blk .{ x, x, 0, 0 };
        },
        8 => .{ v[0], v[0], 0, 0 },
        else => v,
    };
}

/// The memory operand of vec_m `op` (ops.vecMemOp), zero-extended.
noinline fn readVecMem(s: c.St, va: u64, op: Op) c.Error![4]u64 {
    const n = ops.vecMemBytes(op);
    return switch (n) {
        1 => .{ try c.readMem(s, u8, va), 0, 0, 0 },
        2 => .{ try c.readMem(s, u16, va), 0, 0, 0 },
        4 => .{ try c.readMem(s, u32, va), 0, 0, 0 },
        8 => .{ try c.readMem(s, u64, va), 0, 0, 0 },
        32 => try c.readMem256(s, va),
        else => blk: {
            const x = try c.readMem128(s, va);
            // VBROADCASTI128 / VBROADCASTF128 (a vmov with L set)
            break :blk if ((op.sz & 0x40) != 0) .{ x[0], x[1], x[0], x[1] } else .{ x[0], x[1], 0, 0 };
        },
    };
}

/// Run vec_m `op` with its memory operand `v`: the vec_op with s2 a register
/// that is neither its destination nor s1, holding `v` for the call only.
noinline fn execVecMem(r: *Regs, op: Op, v: [4]u64) void {
    const x = ops.vecMemScratch(op);
    const saved = r.ymm[x];
    r.ymm[x] = v;
    if (ops.vecMemIsX(op)) execFpX(r, ops.vecMemOp(op, x)) else execVecOp(r, ops.vecMemOp(op, x));
    r.ymm[x] = saved;
}

/// Every MXCSR exception is masked: a scalar float op (fp_s arithmetic, a
/// scalar float vec_x) can raise none, so it runs here as the reference
/// executor computes it (sse_avx.zig execSimdChecked runs execSimd directly
/// then). Otherwise the reference runs it and raises #XM exactly.
inline fn fpMasked(r: *const Regs) bool {
    return (r.mxcsr & 0x1f80) == 0x1f80;
}

/// Scalar float vec_x `op` (ops.isFpX) with s2 a register (a GPR for
/// CVTSI2SS/SD), as sse_avx.zig execSimd: lane 0 from the operation, the rest
/// of the low 128 bits from s1 (the destination for legacy SSE, vvvv for VEX);
/// VEX zeroes bits 128-255. Only with every exception masked (fpMasked).
noinline fn execFpX(r: *Regs, op: Op) void {
    const is_vex = (op.sz & 0x80) != 0;
    const dst: u4 = @truncate(op.d);
    const s2: u4 = @truncate(op.e & 0xf);
    const is_f64 = (op.imm & 1) != 0;
    var out = r.ymm[@as(u4, @truncate(op.e >> 4))];
    const b = r.ymm[s2];
    switch (@as(ops.VecXKind, @enumFromInt(op.sz & 0x3f))) {
        .fsqrt => if (is_f64) {
            out[0] = so.f64Sqrt(r, b[0]);
        } else setL32(&out, 0, so.f32Sqrt(r, getL32(b, 0))),
        .fminmax => {
            const is_max = (op.imm & 2) != 0;
            if (is_f64) {
                out[0] = so.f64MinMax(r, out[0], b[0], is_max);
            } else setL32(&out, 0, so.f32MinMax(r, getL32(out, 0), getL32(b, 0), is_max));
        },
        .fcmp => {
            const pred: u5 = @truncate(op.imm >> 4);
            if (is_f64) {
                out[0] = if (so.f64Cmp(r, out[0], b[0], pred)) 0xffff_ffff_ffff_ffff else 0;
            } else setL32(&out, 0, if (so.f32Cmp(r, getL32(out, 0), getL32(b, 0), pred)) 0xffff_ffff else 0);
        },
        .fcvtsi => {
            const g = r.gpr[s2];
            const iv: i64 = if ((op.imm & 2) != 0) @bitCast(g) else @as(i32, @bitCast(@as(u32, @truncate(g))));
            const neg = iv < 0;
            const mag: u64 = if (neg) 0 -% @as(u64, @bitCast(iv)) else @bitCast(iv);
            var fl: u32 = 0;
            const rm = so.mxcsrRm(r.mxcsr);
            if (is_f64) {
                out[0] = c.fpu.F64.fromInt(neg, mag, rm, &fl);
            } else setL32(&out, 0, c.fpu.F32.fromInt(neg, mag, rm, &fl));
            so.mergeMxcsr(r, fl);
        },
        else => unreachable,
    }
    writeVecOut(r, dst, is_vex, false, out);
}

/// The opcode (0F map) of the MMX arithmetic, logic and count-shift kinds,
/// for sse_avx.zig execIntAluVec.
/// PSHUFW: word i of the result is word (imm >> 2i) & 3 of `a`.
pub fn mmxShuffle(a: u64, imm: u8) u64 {
    var out: u64 = 0;
    for (0..4) |i| {
        const sel: u6 = @intCast((imm >> @intCast(i * 2)) & 3);
        out |= ((a >> (sel * 16)) & 0xffff) << @intCast(i * 16);
    }
    return out;
}

/// PMOVMSKB: the top bit of each byte.
pub fn mmxMoveMask(a: u64) u64 {
    return (((a >> 7) & 0x0101_0101_0101_0101) *% 0x0102_0408_1020_4080) >> 56;
}

/// Compiled code's MMX two-operand op `opcode` (ops.mmxAluOpcode) without
/// host SIMD: sse_avx.zig execIntAluVec on 64-bit lanes, as the reference.
pub fn jitMmxAlu(a: u64, b: u64, opcode: u64, _: u64) callconv(.c) u64 {
    return (sse.execIntAluVec(@truncate(opcode), .{ a, 0, 0, 0 }, .{ b, 0, 0, 0 }, 8) orelse unreachable)[0];
}

/// Compiled code's SSSE3 MMX op (0F 38 `opcode`): sse_avx.zig execSsse3 on
/// 64-bit lanes, as the reference.
pub fn jitMmxSsse3(a: u64, b: u64, opcode: u64, _: u64) callconv(.c) u64 {
    return (sse.execSsse3(@truncate(opcode), .{ a, 0, 0, 0 }, .{ b, 0, 0, 0 }, 8) orelse unreachable)[0];
}

/// MMX op `op` (ops.mmxDecode) as the reference executor (sse_avx.zig
/// execMmx): a memory operand is read or written before any register
/// changes, so a fault changes nothing; then every op but EMMS makes all
/// tags valid and TOS 0, and EMMS empties the tags.
noinline fn execMmx(s: c.St, op: Op) c.Error!void {
    const r = s.r;
    const k = ops.mmxKind(op);
    if (k == .emms) {
        r.fpu_tw = 0xffff;
        return;
    }
    const mem = ops.mmxIsMem(op);
    const va: u64 = if (mem) try c.checkAccessVa(s, calcEa(s, op)) else 0;
    const dst: u3 = @truncate(op.d);
    const rm: u3 = @truncate(op.e);
    switch (k) {
        .movd_in => x87.setMm(r, dst, if (mem) try c.readMem(s, u32, va) else r.gpr[op.e & 15] & 0xffff_ffff),
        .movq_in => x87.setMm(r, dst, if (mem) try c.readMem(s, u64, va) else r.gpr[op.e & 15]),
        .movd_out => if (mem) {
            try c.writeMem(s, u32, va, @truncate(x87.getMm(r, dst)));
        } else {
            r.gpr[op.e & 15] = x87.getMm(r, dst) & 0xffff_ffff;
        },
        .movq_out => if (mem) {
            try c.writeMem(s, u64, va, x87.getMm(r, dst));
        } else {
            r.gpr[op.e & 15] = x87.getMm(r, dst);
        },
        .mov_load => x87.setMm(r, dst, if (mem) try c.readMem(s, u64, va) else x87.getMm(r, rm)),
        .mov_store => if (mem) {
            try c.writeMem(s, u64, va, x87.getMm(r, dst));
        } else {
            x87.setMm(r, rm, x87.getMm(r, dst));
        },
        // immediate shifts of the r/m register by aux; a count past the lane
        // width gives 0
        .psllq_i, .psrlq_i => {
            const a = x87.getMm(r, rm);
            const n = op.aux;
            x87.setMm(r, rm, if (n >= 64) 0 else if (k == .psllq_i) a << @intCast(n) else a >> @intCast(n));
        },
        .pslld_i, .psrld_i => {
            const a = x87.getMm(r, rm);
            const n = op.aux;
            var v: u64 = 0;
            if (n < 32) for (0..2) |i| {
                const sh: u6 = @intCast(i * 32);
                const x: u32 = @truncate(a >> sh);
                v |= @as(u64, if (k == .pslld_i) x << @intCast(n) else x >> @intCast(n)) << sh;
            };
            x87.setMm(r, rm, v);
        },
        .psllw_i, .psrlw_i => {
            const a = x87.getMm(r, rm);
            const n = op.aux;
            var v: u64 = 0;
            if (n < 16) for (0..4) |i| {
                const sh: u6 = @intCast(i * 16);
                const x: u16 = @truncate(a >> sh);
                v |= @as(u64, if (k == .psllw_i) x << @intCast(n) else x >> @intCast(n)) << sh;
            };
            x87.setMm(r, rm, v);
        },
        .psraw_i, .psrad_i => {
            // as the shifts by a count in a register (a count past the
            // lane width fills with the sign)
            const res = sse.execIntAluVec(if (k == .psraw_i) 0xe1 else 0xe2, .{ x87.getMm(r, rm), 0, 0, 0 }, .{ op.aux, 0, 0, 0 }, 8) orelse unreachable;
            x87.setMm(r, rm, res[0]);
        },
        .pshufw => x87.setMm(r, dst, mmxShuffle(x87.getMm(r, rm), op.aux)),
        .pmovmskb => r.gpr[op.d & 15] = mmxMoveMask(x87.getMm(r, rm)),
        .pextrw => r.gpr[op.d & 15] = (x87.getMm(r, rm) >> @intCast((op.aux & 3) * 16)) & 0xffff,
        .pinsrw => {
            const sh: u6 = @intCast((op.aux & 3) * 16);
            x87.setMm(r, dst, (x87.getMm(r, dst) & ~(@as(u64, 0xffff) << sh)) | ((r.gpr[op.e & 15] & 0xffff) << sh));
        },
        .movntq => try c.writeMem(s, u64, va, x87.getMm(r, dst)),
        else => {
            const b = if (mem) try c.readMem(s, u64, va) else x87.getMm(r, rm);
            x87.setMm(r, dst, jitMmxAlu(x87.getMm(r, dst), b, ops.mmxAluOpcode(k).?, 0));
        },
    }
    r.fpu_tw = 0;
    c.x87SetTop(r, 0);
}

// Vector temporaries otherwise enlarge the central dispatch's Wasm frame,
// slowing integer-only blocks as well as vector execution.
pub noinline fn execVecOp(r: *Regs, op: Op) void {
    const is_vex = (op.sz & 0x80) != 0;
    const is_256 = (op.sz & 0x40) != 0;
    const vk: ops.VecKind = @enumFromInt(op.sz & 0x3f);
    const dst: u4 = @truncate(op.d);
    const s1: u4 = @truncate(op.e >> 4);
    const s2: u4 = @truncate(op.e & 0xf);
    const nlanes32: usize = if (is_256) 8 else 4;
    const nlanes64: usize = if (is_256) 4 else 2;
    const nbytes: usize = if (is_256) 32 else 16;
    const a = r.ymm[s1];
    const b = r.ymm[s2];
    var out: [4]u64 = .{ 0, 0, 0, 0 };

    switch (vk) {
        .vmov => writeVecOut(r, dst, is_vex, is_256, b),
        .movq => writeVecOut(r, dst, is_vex, false, .{ b[0], 0, 0, 0 }),
        .unpack => {
            switch (@as(u3, @truncate(op.aux))) {
                inline 0...7 => |control| {
                    const mask: @Vector(16, i32) = comptime blk: {
                        var m: [16]i32 = undefined;
                        for (ops.unpackMask(control), 0..) |index, i| m[i] = if (index < 16) index else ~@as(i32, index - 16);
                        break :blk m;
                    };
                    for (0..(if (is_256) @as(usize, 2) else 1)) |lane| {
                        const av: @Vector(16, u8) = @bitCast([2]u64{ a[lane * 2], a[lane * 2 + 1] });
                        const bv: @Vector(16, u8) = @bitCast([2]u64{ b[lane * 2], b[lane * 2 + 1] });
                        const q: [2]u64 = @bitCast(@shuffle(u8, av, bv, mask));
                        out[lane * 2] = q[0];
                        out[lane * 2 + 1] = q[1];
                    }
                },
            }
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .fp_s => {
            // lane 0 from the operation (or from b), the rest of the low 128 bits from a
            out = a;
            const is_f64 = (op.aux & 4) != 0;
            if ((op.aux & 8) != 0) {
                if (is_f64) out[0] = b[0] else setL32(&out, 0, getL32(b, 0));
            } else if (is_f64) {
                out[0] = switch (op.aux & 3) {
                    0 => so.f64Op(r, a[0], b[0], .add),
                    1 => so.f64Op(r, a[0], b[0], .sub),
                    2 => so.f64Op(r, a[0], b[0], .mul),
                    else => so.f64Op(r, a[0], b[0], .div),
                };
            } else {
                const x = getL32(a, 0);
                const y = getL32(b, 0);
                setL32(&out, 0, switch (op.aux & 3) {
                    0 => so.f32Op(r, x, y, .add),
                    1 => so.f32Op(r, x, y, .sub),
                    2 => so.f32Op(r, x, y, .mul),
                    else => so.f32Op(r, x, y, .div),
                });
            }
            writeVecOut(r, dst, is_vex, false, out);
        },
        .vzero => {
            if (op.aux == 0) {
                for (0..16) |i| c.zeroYmmHi(r, @intCast(i));
            } else {
                for (0..16) |i| r.ymm[i] = .{ 0, 0, 0, 0 };
            }
        },
        .vand => {
            for (0..nlanes64) |i| out[i] = a[i] & b[i];
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .vandn => {
            for (0..nlanes64) |i| out[i] = (~a[i]) & b[i];
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .vor => {
            for (0..nlanes64) |i| out[i] = a[i] | b[i];
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .vxor => {
            for (0..nlanes64) |i| out[i] = a[i] ^ b[i];
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .paddb => {
            if (op.aux == 0) {
                for (0..nbytes) |i| setL8(&out, i, getL8(a, i) +% getL8(b, i));
            } else {
                for (0..nbytes) |i| setL8(&out, i, saturatingAddSub(u8, false, getL8(a, i), getL8(b, i), op.aux == 2));
            }
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .paddw => {
            if (op.aux == 0) {
                for (0..nbytes / 2) |i| setL16(&out, i, getL16(a, i) +% getL16(b, i));
            } else {
                for (0..nbytes / 2) |i| setL16(&out, i, saturatingAddSub(u16, false, getL16(a, i), getL16(b, i), op.aux == 2));
            }
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .paddd => {
            for (0..nlanes32) |i| setL32(&out, i, getL32(a, i) +% getL32(b, i));
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .paddq => {
            for (0..nlanes64) |i| out[i] = a[i] +% b[i];
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .psubb => {
            if (op.aux == 0) {
                for (0..nbytes) |i| setL8(&out, i, getL8(a, i) -% getL8(b, i));
            } else {
                for (0..nbytes) |i| setL8(&out, i, saturatingAddSub(u8, true, getL8(a, i), getL8(b, i), op.aux == 2));
            }
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .psubw => {
            if (op.aux == 0) {
                for (0..nbytes / 2) |i| setL16(&out, i, getL16(a, i) -% getL16(b, i));
            } else {
                for (0..nbytes / 2) |i| setL16(&out, i, saturatingAddSub(u16, true, getL16(a, i), getL16(b, i), op.aux == 2));
            }
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .psubd => {
            for (0..nlanes32) |i| setL32(&out, i, getL32(a, i) -% getL32(b, i));
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .psubq => {
            for (0..nlanes64) |i| out[i] = a[i] -% b[i];
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pcmpeqb => {
            for (0..nbytes) |i| setL8(&out, i, if (getL8(a, i) == getL8(b, i)) 0xff else 0);
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pcmpeqw => {
            for (0..nbytes / 2) |i| setL16(&out, i, if (getL16(a, i) == getL16(b, i)) 0xffff else 0);
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pcmpeqd => {
            for (0..nlanes32) |i| setL32(&out, i, if (getL32(a, i) == getL32(b, i)) 0xffff_ffff else 0);
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pcmpeqq => {
            for (0..nlanes64) |i| out[i] = if (a[i] == b[i]) 0xffff_ffff_ffff_ffff else 0;
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pcmpgtb => {
            for (0..nbytes) |i| setL8(&out, i, if (@as(i8, @bitCast(getL8(a, i))) > @as(i8, @bitCast(getL8(b, i)))) 0xff else 0);
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pcmpgtw => {
            for (0..nbytes / 2) |i| setL16(&out, i, if (@as(i16, @bitCast(getL16(a, i))) > @as(i16, @bitCast(getL16(b, i)))) 0xffff else 0);
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pcmpgtd => {
            for (0..nlanes32) |i| setL32(&out, i, if (@as(i32, @bitCast(getL32(a, i))) > @as(i32, @bitCast(getL32(b, i)))) 0xffff_ffff else 0);
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pcmpgtq => {
            for (0..nlanes64) |i| out[i] = if (@as(i64, @bitCast(a[i])) > @as(i64, @bitCast(b[i]))) 0xffff_ffff_ffff_ffff else 0;
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pminub => {
            for (0..nbytes) |i| setL8(&out, i, @min(getL8(a, i), getL8(b, i)));
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pmaxub => {
            for (0..nbytes) |i| setL8(&out, i, @max(getL8(a, i), getL8(b, i)));
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pminsb => {
            for (0..nbytes) |i| setL8(&out, i, @bitCast(@min(@as(i8, @bitCast(getL8(a, i))), @as(i8, @bitCast(getL8(b, i))))));
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pmaxsb => {
            for (0..nbytes) |i| setL8(&out, i, @bitCast(@max(@as(i8, @bitCast(getL8(a, i))), @as(i8, @bitCast(getL8(b, i))))));
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pminsw => {
            for (0..nbytes / 2) |i| setL16(&out, i, @bitCast(@min(@as(i16, @bitCast(getL16(a, i))), @as(i16, @bitCast(getL16(b, i))))));
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pmaxsw => {
            for (0..nbytes / 2) |i| setL16(&out, i, @bitCast(@max(@as(i16, @bitCast(getL16(a, i))), @as(i16, @bitCast(getL16(b, i))))));
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pminud => {
            for (0..nlanes32) |i| setL32(&out, i, @min(getL32(a, i), getL32(b, i)));
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pmaxud => {
            for (0..nlanes32) |i| setL32(&out, i, @max(getL32(a, i), getL32(b, i)));
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pminsd => {
            for (0..nlanes32) |i| setL32(&out, i, @bitCast(@min(@as(i32, @bitCast(getL32(a, i))), @as(i32, @bitCast(getL32(b, i))))));
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pmaxsd => {
            for (0..nlanes32) |i| setL32(&out, i, @bitCast(@max(@as(i32, @bitCast(getL32(a, i))), @as(i32, @bitCast(getL32(b, i))))));
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pmovmskb => {
            var mask: u32 = 0;
            for (0..nbytes) |i| {
                if ((getL8(b, i) & 0x80) != 0) mask |= @as(u32, 1) << @intCast(i);
            }
            r.gpr[dst] = mask;
        },
        .pshufb => {
            for (0..(if (is_256) @as(usize, 2) else @as(usize, 1))) |l128| {
                const base = l128 * 16;
                for (0..16) |i| {
                    const ctrl = getL8(b, base + i);
                    setL8(&out, base + i, if ((ctrl & 0x80) != 0) 0 else getL8(a, base + (ctrl & 15)));
                }
            }
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pshufw => {
            const imm: u8 = @truncate(op.imm);
            const first: usize = if (op.imm & 0x100 != 0) 4 else 0;
            out = b;
            for (0..(if (is_256) @as(usize, 2) else 1)) |lane| {
                const base = lane * 8 + first;
                for (0..4) |i| setL16(&out, base + i, getL16(b, base + ((imm >> @intCast(i * 2)) & 3)));
            }
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .palignr => {
            const imm: usize = @intCast(op.imm & 0xff);
            if (imm < 32) {
                for (0..(if (is_256) @as(usize, 2) else 1)) |lane| {
                    const base = lane * 16;
                    for (0..16) |i| {
                        const at = imm + i;
                        setL8(&out, base + i, if (at < 16) getL8(b, base + at) else if (at < 32) getL8(a, base + at - 16) else 0);
                    }
                }
            }
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pshufd => {
            const imm: u8 = @truncate(op.imm);
            for (0..(if (is_256) @as(usize, 2) else @as(usize, 1))) |l128| {
                const base = l128 * 4;
                for (0..4) |i| setL32(&out, base + i, getL32(b, base + ((imm >> @intCast(i * 2)) & 3)));
            }
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .psllw_i, .psrlw_i, .psraw_i => {
            const sh_imm = op.imm;
            const sh: u4 = @truncate(@min(sh_imm, 16));
            for (0..nbytes / 2) |i| {
                const x = getL16(b, i);
                const rv: u16 = switch (vk) {
                    .psrlw_i => if (sh_imm >= 16) 0 else x >> sh,
                    .psraw_i => if (sh_imm >= 16) @as(u16, @bitCast(@as(i16, @bitCast(x)) >> 15)) else @bitCast(@as(i16, @bitCast(x)) >> sh),
                    else => if (sh_imm >= 16) 0 else x << sh,
                };
                setL16(&out, i, rv);
            }
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pslld_i, .psrld_i, .psrad_i => {
            const sh_imm = op.imm;
            const sh: u5 = @truncate(@min(sh_imm, 32));
            for (0..nlanes32) |i| {
                const x = getL32(b, i);
                const rv: u32 = switch (vk) {
                    .psrld_i => if (sh_imm >= 32) 0 else x >> sh,
                    .psrad_i => if (sh_imm >= 32) @as(u32, @bitCast(@as(i32, @bitCast(x)) >> 31)) else @bitCast(@as(i32, @bitCast(x)) >> sh),
                    else => if (sh_imm >= 32) 0 else x << sh,
                };
                setL32(&out, i, rv);
            }
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .psllq_i, .psrlq_i => {
            const sh_imm = op.imm;
            const sh: u6 = @truncate(@min(sh_imm, 63));
            for (0..nlanes64) |i| out[i] = if (sh_imm >= 64) 0 else if (vk == .psrlq_i) b[i] >> sh else b[i] << sh;
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .vpbroadcastb => {
            const v = getL8(b, 0);
            for (0..nbytes) |i| setL8(&out, i, v);
            writeVecOut(r, dst, true, is_256, out);
        },
        .vpbroadcastw => {
            const v = getL16(b, 0);
            for (0..nbytes / 2) |i| setL16(&out, i, v);
            writeVecOut(r, dst, true, is_256, out);
        },
        .vpbroadcastd => {
            const v = getL32(b, 0);
            for (0..nlanes32) |i| setL32(&out, i, v);
            writeVecOut(r, dst, true, is_256, out);
        },
        .vpbroadcastq => {
            for (0..nlanes64) |i| out[i] = b[0];
            writeVecOut(r, dst, true, is_256, out);
        },
        .mov_g2x => {
            const v = if (op.aux == 64) r.gpr[s2] else (r.gpr[s2] & 0xffff_ffff);
            writeVecOut(r, dst, is_vex, false, .{ v, 0, 0, 0 });
        },
        .mov_x2g => {
            const v = b[0];
            writeGprSized(r, dst, op.aux, v);
        },
        .aesenc => {
            const res = so.aesEnc(.{ a[0], a[1] }, .{ b[0], b[1] }, false);
            writeVecOut(r, dst, is_vex, false, .{ res[0], res[1], 0, 0 });
        },
        .aesenclast => {
            const res = so.aesEnc(.{ a[0], a[1] }, .{ b[0], b[1] }, true);
            writeVecOut(r, dst, is_vex, false, .{ res[0], res[1], 0, 0 });
        },
        .aesdec => {
            const res = so.aesDec(.{ a[0], a[1] }, .{ b[0], b[1] }, false);
            writeVecOut(r, dst, is_vex, false, .{ res[0], res[1], 0, 0 });
        },
        .aesdeclast => {
            const res = so.aesDec(.{ a[0], a[1] }, .{ b[0], b[1] }, true);
            writeVecOut(r, dst, is_vex, false, .{ res[0], res[1], 0, 0 });
        },
        .aesimc => {
            const res = so.aesImc(.{ b[0], b[1] });
            writeVecOut(r, dst, is_vex, false, .{ res[0], res[1], 0, 0 });
        },
        .sha256rnds2 => {
            const res = so.sha256Rnds2(.{ a[0], a[1] }, .{ b[0], b[1] }, .{ r.ymm[0][0], r.ymm[0][1] });
            writeVecOut(r, dst, false, false, .{ res[0], res[1], 0, 0 });
        },
        .sha256msg1 => {
            const res = so.sha256Msg1(.{ a[0], a[1] }, .{ b[0], b[1] });
            writeVecOut(r, dst, false, false, .{ res[0], res[1], 0, 0 });
        },
        .sha256msg2 => {
            const res = so.sha256Msg2(.{ a[0], a[1] }, .{ b[0], b[1] });
            writeVecOut(r, dst, false, false, .{ res[0], res[1], 0, 0 });
        },
        .pmulld => {
            for (0..nlanes32) |i| setL32(&out, i, getL32(a, i) *% getL32(b, i));
            writeVecOut(r, dst, is_vex, is_256, out);
        },
        .pmul_wide => {
            if (op.aux == 0) {
                for (0..nlanes64) |i| out[i] = @as(u64, getL32(a, i * 2)) * @as(u64, getL32(b, i * 2));
            } else {
                for (0..nlanes32) |i| {
                    const a0: i32 = @as(i16, @bitCast(getL16(a, i * 2)));
                    const a1: i32 = @as(i16, @bitCast(getL16(a, i * 2 + 1)));
                    const b0: i32 = @as(i16, @bitCast(getL16(b, i * 2)));
                    const b1: i32 = @as(i16, @bitCast(getL16(b, i * 2 + 1)));
                    setL32(&out, i, @bitCast(a0 * b0 +% a1 * b1));
                }
            }
            writeVecOut(r, dst, is_vex, is_256, out);
        },
    }
}

/// The system call a generic op of `len` bytes at `raw` is, as c.syscall's
/// kind: SYSCALL (64-bit mode) or INT 80h, without prefixes. Both tiers
/// recognise them before unpacking the instruction.
inline fn syscallKind(raw: [*]const u8, len: usize, is_compat: bool) ?u64 {
    if (len != 2) return null;
    return switch (std.mem.readInt(u16, raw[0..2], .big)) {
        0x0f05 => if (is_compat) null else 0,
        0xcd80 => 1,
        else => null,
    };
}

noinline fn genericOp(s: c.St, o: [*]const Op, first_op: [*]const Op, raw_base: [*]const u8, vpage: u64, cap: u64) ?Result {
    const r = s.r;
    const cpu = s.m;
    const is_compat = r.is_compat != 0;
    const cur_va = vpage + o[0].off;
    const next_va = c.maskVa(r, cur_va +% o[0].len);
    // (an op that falls back here keeps other data in imm; its bytes follow the block's previous ones)
    const raw_at: usize = if (o[0].h == .generic) @intCast(o[0].imm & 0xfff) else o[0].off - first_op[0].off;
    if (syscallKind(raw_base + raw_at, o[0].len, is_compat)) |kind| {
        // ctrl.execSyscall and ctrl.execInt
        if (kind == 0) {
            r.gpr[c.RCX] = next_va;
            r.gpr[11] = r.rflags;
        }
        r.rip = next_va;
        _ = c.syscall(s, kind);
        return .{ .next = .trap, .op = o, .left = cap };
    }
    var insn: d.Insn = undefined;
    if (!(o[0].h == .generic and ops.unpackInto(o[0], raw_base + raw_at, &insn))) {
        var rr: RawReader = .{ .ptr = raw_base + raw_at, .len = o[0].len };
        insn = d.decode(&rr, is_compat) catch {
            _ = c.ill(s, 0);
            return .{ .next = .trap, .op = o, .left = cap };
        };
    }
    countGeneric(cpu, insn, false);
    defer c.noteEasy(s);
    const ex = d.execInsn(s, insn, next_va) catch |err| return accessError(s, err, o, cap);
    switch (ex) {
        .next => {
            if (cpu.priv.smc != 0 or cpu.priv.x64.debug_changed or r.interrupt_shadow != 0) {
                r.rip = next_va;
                return .{ .next = .side, .op = o, .left = cap };
            }
            if (@intFromPtr(o + 1) == @intFromPtr(raw_base)) {
                r.rip = next_va;
                return .{ .next = .done, .op = o, .left = cap };
            }
        },
        .jump => return .{ .next = .side, .op = o, .left = cap },
        .trap => return .{ .next = .trap, .op = o, .left = cap },
    }
    return null;
}

/// An instruction crossing the page end (tier.zig crossOp): its bytes on
/// the next page are fetched through that page's exec mapping (a fault
/// there is the instruction's fetch fault). The same bytes run as decoded;
/// other bytes are another instruction, which runs from a fresh decode and
/// ends the block.
noinline fn crossOp(s: c.St, o: [*]const Op, first_op: [*]const Op, raw_base: [*]const u8, vpage: u64, cap: u64) ?Result {
    const r = s.r;
    const op = o[0];
    const cur_va = vpage + op.off;
    const va2 = c.maskVa(r, cur_va +% op.sz);
    const host2 = s.m.execHostOf(va2) catch |err| return accessError(s, err, o, cap);
    const raw_at: usize = op.off - first_op[0].off;
    var same = true;
    for (op.sz..op.len) |k| {
        if (Cpu.hostRead(u8, host2 + k - op.sz) != raw_base[raw_at + k]) same = false;
    }
    if (same) return genericOp(s, o, first_op, raw_base, vpage, cap);
    var reader: d.CpuReader = .{ .cpu = s.m, .pc = cur_va, .is_compat = r.is_compat != 0 };
    const insn = d.decode(&reader, r.is_compat != 0) catch |err| switch (err) {
        error.TooLong => {
            _ = c.gpf(s);
            return .{ .next = .trap, .op = o, .left = cap };
        },
        error.InvalidVex => {
            _ = c.ill(s, 0);
            return .{ .next = .trap, .op = o, .left = cap };
        },
        error.CrossPage => unreachable,
        else => |e| return accessError(s, e, o, cap),
    };
    const next_va = c.maskVa(r, cur_va +% insn.len);
    defer c.noteEasy(s);
    const ex = d.execInsn(s, insn, next_va) catch |err| return accessError(s, err, o, cap);
    switch (ex) {
        .next => r.rip = next_va,
        .jump => {},
        .trap => return .{ .next = .trap, .op = o, .left = cap },
    }
    return .{ .next = .side, .op = o, .left = cap };
}

pub fn runOps(
    start_op: [*]const Op,
    first_op: [*]const Op,
    raw_base: [*]const u8,
    r: *Regs,
    cpu: *Cpu,
    block_pc: u64,
    vpage: u64,
    ninsn: u16,
    cap_in: u64,
) Result {
    @setEvalBranchQuota(10_000);
    var o = start_op;
    var cap = cap_in;
    const is_compat = r.is_compat != 0;
    const h = &cpu.priv.hart;
    const s: c.St = .{ .r = r, .h = h, .m = cpu };
    const block_key = block_pc | (@as(u64, @intFromBool(is_compat)) << 63);

    // Only the first instruction can begin in a shadow or with RF set: every
    // op that leaves either ends the block (genericOp).
    c.beginInstruction(s);
    while (true) {
        if (kwemu.stats_on) cpu.priv.stats.op_hist[@intFromEnum(o[0].h)] += 1;
        switch (o[0].h) {
            .nop => {},
            .mov_rr => {
                fast.setGpr(r, o[0].d, o[0].sz, readGprCode(r, o[0].e));
            },
            .mov_ri => {
                fast.setGpr(r, o[0].d, o[0].sz, o[0].imm);
            },
            .movzx_rr => {
                const raw = readGprCode(r, o[0].e);
                const val = if (o[0].aux == 8) (raw & 0xff) else (raw & 0xffff);
                fast.setGpr(r, o[0].d, o[0].sz, val);
            },
            .movsx_rr => {
                const raw = readGprCode(r, o[0].e);
                const val = sextVal(raw, o[0].aux);
                fast.setGpr(r, o[0].d, o[0].sz, val);
            },
            .alu_rr => {
                const res = fast.aluOp(r, @truncate(o[0].aux), readGprCode(r, o[0].d), readGprCode(r, o[0].e), o[0].sz);
                if (res.write) fast.setGpr(r, o[0].d, o[0].sz, res.val);
            },
            .alu_ri => {
                const res = fast.aluOp(r, @truncate(o[0].aux), readGprCode(r, o[0].d), o[0].imm, o[0].sz);
                if (res.write) fast.setGpr(r, o[0].d, o[0].sz, res.val);
            },
            .alu_m => {
                const op = o[0];
                const va = easyEa(s, op, is_compat);
                const value = rdSized(s, va, op.sz) catch |err| return accessError(s, err, o, cap);
                const dst = op.d & 31;
                const result = fast.aluOp(r, @truncate(op.d >> 5), readGprCode(r, dst), value, op.sz);
                if (result.write) fast.setGpr(r, dst, op.sz, result.val);
            },
            .alu_mem => {
                const op = o[0];
                const next_pc = c.maskVa(r, vpage + op.off + op.len);
                const va = easyEa(s, ops.aluMemAddress(op, next_pc, is_compat), is_compat);
                const lhs = rdSized(s, va, op.sz) catch |err| {
                    const writing = op.d >> 5 != 7 and op.aux & 0x40 == 0;
                    return accessError(s, if (writing) c.rmwReadError(s, err) else err, o, cap);
                };
                const rhs = if (op.aux & 0x80 != 0) ops.memoryImmediate(op) else readGprCode(r, op.d & 31);
                if (op.aux & 0x40 != 0) {
                    _ = fast.logic(r, lhs & rhs, op.sz);
                } else {
                    const old_flags = r.rflags;
                    const result = fast.aluOp(r, @truncate(op.d >> 5), lhs, rhs, op.sz);
                    if (result.write) wrSized(s, va, op.sz, result.val) catch |err| {
                        r.rflags = old_flags;
                        return accessError(s, err, o, cap);
                    };
                    if (cpu.priv.smc != 0) {
                        r.rip = next_pc;
                        return .{ .next = .side, .op = o, .left = cap };
                    }
                }
            },
            .unary_m => {
                const op = o[0];
                const va = easyEa(s, op, is_compat);
                // The read of a read-modify-write operand faults as a write
                // (c.rmwReadError), as alu.zig's executors and hardware do.
                const lhs = rdSized(s, va, op.sz) catch |err| return accessError(s, c.rmwReadError(s, err), o, cap);
                const old_flags = r.rflags;
                const res = switch (op.d) {
                    0 => fast.add(r, lhs, 1, 0, op.sz),
                    1 => fast.sub(r, lhs, 1, 0, op.sz),
                    2 => ~lhs & widthMask(op.sz),
                    else => fast.sub(r, 0, lhs, 0, op.sz),
                };
                if (op.d <= 1) r.rflags = (r.rflags & ~c.CF) | (old_flags & c.CF);
                wrSized(s, va, op.sz, res) catch |err| {
                    r.rflags = old_flags;
                    return accessError(s, err, o, cap);
                };
                if (cpu.priv.smc != 0) {
                    r.rip = c.maskVa(r, vpage + op.off + op.len);
                    return .{ .next = .side, .op = o, .left = cap };
                }
            },
            .mul_r => execMulAcc(r, o[0].d != 0, r.gpr[o[0].e], o[0].sz),
            .mul_m => {
                const op = o[0];
                const va = easyEa(s, op, is_compat);
                const v = rdSized(s, va, op.sz) catch |err| return accessError(s, err, o, cap);
                execMulAcc(r, op.d != 0, v, op.sz);
            },
            .imul_m => {
                const op = o[0];
                if (op.aux & 0x80 != 0) {
                    const next_pc = c.maskVa(r, vpage + op.off + op.len);
                    const va = easyEa(s, ops.immediateMemAddress(op, next_pc, is_compat), is_compat);
                    const v = rdSized(s, va, op.sz) catch |err| return accessError(s, err, o, cap);
                    execImul(r, op.d, v, ops.memoryImmediate(op), op.sz);
                } else {
                    const va = easyEa(s, op, is_compat);
                    const v = rdSized(s, va, op.sz) catch |err| return accessError(s, err, o, cap);
                    execImul(r, op.d, r.gpr[op.d], v, op.sz);
                }
            },
            .test_rr => {
                _ = fast.logic(r, readGprCode(r, o[0].d) & readGprCode(r, o[0].e), o[0].sz);
            },
            .test_ri => {
                _ = fast.logic(r, readGprCode(r, o[0].d) & o[0].imm, o[0].sz);
            },
            .shift_ri => {
                execShiftOp(r, o[0].d, o[0].aux, o[0].sz, o[0].imm);
            },
            .shift_rc => {
                execShiftOp(r, o[0].d, o[0].aux, o[0].sz, r.gpr[c.RCX] & 0xff);
            },
            .imul_rr => {
                execImul(r, o[0].d, r.gpr[o[0].d], r.gpr[o[0].e], o[0].sz);
            },
            .imul_ri => {
                execImul(r, o[0].d, r.gpr[o[0].e], o[0].imm, o[0].sz);
            },
            .neg_not_r => {
                // d: an 8-bit register code when sz is 8.
                const v = readGprCode(r, o[0].d);
                if (o[0].aux == 0) {
                    fast.setGpr(r, o[0].d, o[0].sz, (~v) & widthMask(o[0].sz));
                } else {
                    const res = fast.sub(r, 0, v, 0, o[0].sz);
                    fast.setGpr(r, o[0].d, o[0].sz, res);
                }
            },
            .inc_dec_r => {
                const old_cf = r.rflags & c.CF;
                const v = readGprCode(r, o[0].d);
                const res = if (o[0].aux != 0)
                    fast.sub(r, v, 1, 0, o[0].sz)
                else
                    fast.add(r, v, 1, 0, o[0].sz);
                r.rflags = (r.rflags & ~c.CF) | old_cf;
                fast.setGpr(r, o[0].d, o[0].sz, res);
            },
            .cmov_rr => {
                if (fast.cond(r.rflags, @truncate(o[0].aux))) {
                    fast.setGpr(r, o[0].d, o[0].sz, r.gpr[o[0].e]);
                } else if (o[0].sz == 32) {
                    r.gpr[o[0].d] &= 0xffff_ffff;
                }
            },
            .setcc_r => {
                const v: u64 = @intFromBool(fast.cond(r.rflags, @truncate(o[0].aux)));
                writeGpr8Code(r, o[0].d, v);
            },
            .shd_r => execShd(r, o[0]),
            .bscan_r => execBitScan(r, o[0].d, r.gpr[o[0].e], o[0].sz),
            .bscan_m => {
                const op = o[0];
                const v = rdSized(s, easyEa(s, op, is_compat), op.sz) catch |err| return accessError(s, err, o, cap);
                execBitScan(r, op.d, v, op.sz);
            },
            .bit_m => {
                const op = o[0];
                const v = rdSized(s, easyEa(s, ops.immediateMemAddress(op, c.maskVa(r, vpage + op.off + op.len), is_compat), is_compat), op.sz) catch |err| return accessError(s, err, o, cap);
                execBitSrc(r, ops.bitMemOp(op), v);
            },
            .mulx_m => {
                const op = o[0];
                const v = rdSized(s, easyEa(s, op, is_compat), op.sz) catch |err| return accessError(s, err, o, cap);
                execMulx(r, op.d & 15, op.d >> 4, v, op.sz);
            },
            .cmov_m => {
                const op = o[0];
                const v = rdSized(s, easyEa(s, op, is_compat), op.sz) catch |err| return accessError(s, err, o, cap);
                const dst = op.d & 15;
                if (fast.cond(r.rflags, @truncate(op.d >> 4))) {
                    fast.setGpr(r, dst, op.sz, v);
                } else if (op.sz == 32) {
                    r.gpr[dst] &= 0xffff_ffff;
                }
            },
            .setcc_m => {
                const op = o[0];
                const v: u64 = @intFromBool(fast.cond(r.rflags, @truncate(op.d)));
                wrSized(s, easyEa(s, op, is_compat), 8, v) catch |err| return accessError(s, err, o, cap);
                if (cpu.priv.smc != 0) {
                    r.rip = c.maskVa(r, vpage + op.off + op.len);
                    return .{ .next = .side, .op = o, .left = cap };
                }
            },
            .bit_r => {
                execBit(r, o[0]);
            },
            .lea_m => {
                const ea = c.maskVa(r, offsetOf(r, o[0]));
                fast.setGpr(r, o[0].d, o[0].sz, ea);
            },
            .load_u => {
                const va = easyEa(s, o[0], is_compat);
                const wlog: u2 = @truncate(o[0].aux >> 6);
                const val: u64 = switch (wlog) {
                    0 => rd(s, u8, va) catch |err| return accessError(s, err, o, cap),
                    1 => rd(s, u16, va) catch |err| return accessError(s, err, o, cap),
                    2 => rd(s, u32, va) catch |err| return accessError(s, err, o, cap),
                    3 => rd(s, u64, va) catch |err| return accessError(s, err, o, cap),
                };
                fast.setGpr(r, o[0].d, o[0].sz, val);
            },
            .load_s => {
                const va = easyEa(s, o[0], is_compat);
                const wlog: u2 = @truncate(o[0].aux >> 6);
                const raw: u64 = switch (wlog) {
                    0 => rd(s, u8, va) catch |err| return accessError(s, err, o, cap),
                    1 => rd(s, u16, va) catch |err| return accessError(s, err, o, cap),
                    2 => rd(s, u32, va) catch |err| return accessError(s, err, o, cap),
                    3 => rd(s, u64, va) catch |err| return accessError(s, err, o, cap),
                };
                const bits: u8 = @as(u8, 8) << wlog;
                fast.setGpr(r, o[0].d, o[0].sz, sextVal(raw, bits));
            },
            .store_r => {
                const va = easyEa(s, o[0], is_compat);
                const wlog: u2 = @truncate(o[0].aux >> 6);
                const v = readGprCode(r, o[0].d);
                switch (wlog) {
                    0 => wr(s, u8, va, @truncate(v)) catch |err| return accessError(s, err, o, cap),
                    1 => wr(s, u16, va, @truncate(v)) catch |err| return accessError(s, err, o, cap),
                    2 => wr(s, u32, va, @truncate(v)) catch |err| return accessError(s, err, o, cap),
                    3 => wr(s, u64, va, v) catch |err| return accessError(s, err, o, cap),
                }
                if (cpu.priv.smc != 0) {
                    r.rip = c.maskVa(r, vpage + o[0].off + o[0].len);
                    return .{ .next = .side, .op = o, .left = cap };
                }
            },
            .store_i => {
                const op = o[0];
                const next_pc = c.maskVa(r, vpage + op.off + op.len);
                const va = easyEa(s, ops.immediateMemAddress(op, next_pc, is_compat), is_compat);
                wrSized(s, va, op.sz, ops.memoryImmediate(op)) catch |err| return accessError(s, err, o, cap);
                if (cpu.priv.smc != 0) {
                    r.rip = next_pc;
                    return .{ .next = .side, .op = o, .left = cap };
                }
            },
            .push_r => {
                const step: u64 = o[0].sz >> 3;
                const new_sp = c.maskVa(r, r.gpr[c.RSP] -% step);
                if (o[0].sz == 32) {
                    wr(s, u32, c.segmentAddress(s, 3, new_sp), @truncate(r.gpr[o[0].d])) catch |err| return accessError(s, err, o, cap);
                    r.gpr[c.RSP] = new_sp & 0xffff_ffff;
                } else {
                    wr(s, u64, c.segmentAddress(s, 3, new_sp), r.gpr[o[0].d]) catch |err| return accessError(s, err, o, cap);
                    r.gpr[c.RSP] = new_sp;
                }
                if (cpu.priv.smc != 0) {
                    r.rip = c.maskVa(r, vpage + o[0].off + o[0].len);
                    return .{ .next = .side, .op = o, .left = cap };
                }
            },
            .push_m => {
                // The reference's order: read the operand, then push it.
                const va = c.checkAccessVa(s, easyEa(s, o[0], is_compat)) catch |err| return accessError(s, err, o, cap);
                const v = rdSized(s, va, o[0].sz) catch |err| return accessError(s, err, o, cap);
                const step: u64 = o[0].sz >> 3;
                const new_sp = c.maskVa(r, r.gpr[c.RSP] -% step);
                wrSized(s, c.segmentAddress(s, 3, new_sp), o[0].sz, v) catch |err| return accessError(s, err, o, cap);
                r.gpr[c.RSP] = if (o[0].sz == 32) new_sp & 0xffff_ffff else new_sp;
                if (cpu.priv.smc != 0) {
                    r.rip = c.maskVa(r, vpage + o[0].off + o[0].len);
                    return .{ .next = .side, .op = o, .left = cap };
                }
            },
            .pop_r => {
                const step: u64 = o[0].sz >> 3;
                const sp = c.maskVa(r, r.gpr[c.RSP]);
                if (o[0].sz == 32) {
                    const v = rd(s, u32, c.segmentAddress(s, 3, sp)) catch |err| return accessError(s, err, o, cap);
                    r.gpr[c.RSP] = (sp +% step) & 0xffff_ffff;
                    r.gpr[o[0].d] = v;
                } else {
                    const v = rd(s, u64, c.segmentAddress(s, 3, sp)) catch |err| return accessError(s, err, o, cap);
                    r.gpr[c.RSP] = sp +% step;
                    r.gpr[o[0].d] = v;
                }
            },
            .load_v => lv: {
                const raw_va = easyEa(s, o[0], is_compat);
                const va = c.checkAccessVa(s, raw_va) catch |err| return accessError(s, err, o, cap);
                const is_vex = (o[0].sz & 0x80) != 0;
                const is_256 = (o[0].sz & 0x3f) == 32;
                const aligned = (o[0].aux & 0x80) != 0;
                const nsc = o[0].sz & 0x0f;
                if (nsc == 4 or nsc == 8) {
                    const arith = (o[0].sz & 0x40) != 0;
                    if (arith) countFp(cpu, r, (o[0].aux >> 6) | @as(u8, if (nsc == 8) 4 else 0));
                    if (arith and (r.mxcsr & 0x1f80) != 0x1f80) {
                        if (genericOp(s, o, first_op, raw_base, vpage, cap)) |res| return res;
                        break :lv;
                    }
                    // movss / movsd load: bits 32 (64) to 127 become zero; VEX zeroes to 255.
                    const x: u64 = if (nsc == 4)
                        (rd(s, u32, va) catch |err| return accessError(s, err, o, cap))
                    else
                        (rd(s, u64, va) catch |err| return accessError(s, err, o, cap));
                    if (arith) {
                        // addss xmm, m32 and the like: lane 0 only
                        const dst: u4 = @truncate(o[0].d);
                        const k = o[0].aux >> 6;
                        if (nsc == 8) {
                            const a = r.ymm[dst][0];
                            r.ymm[dst][0] = switch (k) {
                                0 => so.f64Op(r, a, x, .add),
                                1 => so.f64Op(r, a, x, .sub),
                                2 => so.f64Op(r, a, x, .mul),
                                else => so.f64Op(r, a, x, .div),
                            };
                        } else {
                            const a = getL32(r.ymm[dst], 0);
                            const y: u32 = @truncate(x);
                            setL32(&r.ymm[dst], 0, switch (k) {
                                0 => so.f32Op(r, a, y, .add),
                                1 => so.f32Op(r, a, y, .sub),
                                2 => so.f32Op(r, a, y, .mul),
                                else => so.f32Op(r, a, y, .div),
                            });
                        }
                        break :lv;
                    }
                    writeVecOut(r, @truncate(o[0].d), is_vex, false, .{ x, 0, 0, 0 });
                    break :lv;
                }
                if (aligned and (va & (if (is_256) @as(u64, 31) else @as(u64, 15))) != 0) {
                    _ = c.gpf(s);
                    return .{ .next = .trap, .op = o, .left = cap };
                }
                // (aligned 16-byte loads are atomic against aligned stores and
                // CMPXCHG16B on SMP, as on AVX hardware: c.readMem128Atomic)
                const v = if (is_256)
                    (c.readMem256(s, va) catch |err| return accessError(s, err, o, cap))
                else blk: {
                    const x = (if (aligned) c.readMem128Atomic(s, va) else c.readMem128(s, va)) catch |err| return accessError(s, err, o, cap);
                    break :blk [4]u64{ x[0], x[1], 0, 0 };
                };
                writeVecOut(r, @truncate(o[0].d), is_vex, is_256, v);
            },
            .store_v => {
                const raw_va = easyEa(s, o[0], is_compat);
                const va = c.checkAccessVa(s, raw_va) catch |err| return accessError(s, err, o, cap);
                const is_256 = (o[0].sz & 0x3f) == 32;
                const aligned = (o[0].aux & 0x80) != 0;
                if (aligned and (va & (if (is_256) @as(u64, 31) else @as(u64, 15))) != 0) {
                    _ = c.gpf(s);
                    return .{ .next = .trap, .op = o, .left = cap };
                }
                const full = r.ymm[@truncate(o[0].d)];
                // sz bit 6: the second qword (MOVHPS) or 16 bytes (VEXTRACTF128)
                const v: [4]u64 = if ((o[0].sz & 0x40) == 0) full else if ((o[0].sz & 0x3f) == 8) .{ full[1], 0, 0, 0 } else .{ full[2], full[3], 0, 0 };
                const nsc = o[0].sz & 0x3f;
                if (nsc == 4) {
                    wr(s, u32, va, @truncate(v[0])) catch |err| return accessError(s, err, o, cap);
                } else if (nsc == 8) {
                    wr(s, u64, va, v[0]) catch |err| return accessError(s, err, o, cap);
                } else if (is_256) {
                    c.writeMem256(s, va, v) catch |err| return accessError(s, err, o, cap);
                } else if (aligned) {
                    c.writeMem128Atomic(s, va, .{ v[0], v[1] }) catch |err| return accessError(s, err, o, cap);
                } else {
                    c.writeMem128(s, va, .{ v[0], v[1] }) catch |err| return accessError(s, err, o, cap);
                }
                if (cpu.priv.smc != 0) {
                    r.rip = c.maskVa(r, vpage + o[0].off + o[0].len);
                    return .{ .next = .side, .op = o, .left = cap };
                }
            },
            .vec_op => {
                // (scalar float with an exception unmasked: the reference executor raises #XM exactly)
                if ((o[0].sz & 0x3f) == @intFromEnum(ops.VecKind.fp_s) and (o[0].aux & 8) == 0) {
                    countFp(cpu, r, o[0].aux & 7);
                    if (!fpMasked(r)) {
                        if (genericOp(s, o, first_op, raw_base, vpage, cap)) |res| return res;
                        o += 1;
                        continue;
                    }
                }
                execVecOp(r, o[0]);
            },
            .vec_x => if (ops.isFpX(o[0]) and fpMasked(r)) {
                execFpX(r, o[0]);
            } else if (genericOp(s, o, first_op, raw_base, vpage, cap)) |res| return res,
            .fma => if (!fpMasked(r)) {
                if (genericOp(s, o, first_op, raw_base, vpage, cap)) |res| return res;
            } else {
                execFmaOp(s, o[0], c.maskVa(r, vpage + o[0].off + o[0].len), is_compat) catch |err| return accessError(s, err, o, cap);
            },
            .vec_f => if (!execVecF(r, o[0], r.ymm[@as(u4, @truncate(o[0].e & 0xf))])) {
                if (genericOp(s, o, first_op, raw_base, vpage, cap)) |res| return res;
            },
            .vec_h => {
                const op = o[0];
                const va: u64 = if (ops.vh.isMem(op)) easyEa(s, ops.immediateMemAddress(op, c.maskVa(r, vpage + op.off + op.len), is_compat), is_compat) else 0;
                const ran = @call(.never_inline, ops.vh.exec, .{ s, op, va }) catch |err| return accessError(s, err, o, cap);
                if (!ran) {
                    if (genericOp(s, o, first_op, raw_base, vpage, cap)) |res| return res;
                } else if (cpu.priv.smc != 0) {
                    r.rip = c.maskVa(r, vpage + op.off + op.len);
                    return .{ .next = .side, .op = o, .left = cap };
                }
            },
            .mmx => {
                execMmx(s, o[0]) catch |err| return accessError(s, err, o, cap);
                if (cpu.priv.smc != 0) {
                    r.rip = c.maskVa(r, vpage + o[0].off + o[0].len);
                    return .{ .next = .side, .op = o, .left = cap };
                }
            },
            .vec_m => if (ops.vecMemIsF(o[0])) {
                const op = o[0];
                const next_pc = c.maskVa(r, vpage + op.off + op.len);
                const va = c.checkAccessVa(s, easyEa(s, ops.vecMemAddress(op, next_pc, is_compat), is_compat)) catch |err| return accessError(s, err, o, cap);
                if ((op.aux & 0x80) != 0 and (va & 15) != 0) {
                    _ = c.gpf(s);
                    return .{ .next = .trap, .op = o, .left = cap };
                }
                const v = readVecMem(s, va, op) catch |err| return accessError(s, err, o, cap);
                // (the scratch register, neither s1 nor the destination, is not read)
                if (!execVecF(r, ops.vecMemOp(op, ops.vecMemScratch(op)), splatVecF(v, ops.vecMemBytes(op)))) {
                    if (genericOp(s, o, first_op, raw_base, vpage, cap)) |res| return res;
                }
            } else if (!ops.vecMemIsFp(o[0]) and ops.vecMemIsX(o[0])) {
                if (genericOp(s, o, first_op, raw_base, vpage, cap)) |res| return res;
            } else {
                const op = o[0];
                // scalar float with memory: as vec_op's fp_s above
                if (ops.vecMemIsFp(op)) {
                    if (!ops.vecMemIsX(op)) countFp(cpu, r, @as(u8, @truncate(op.imm >> 36)) & 7);
                    if (!fpMasked(r)) {
                        if (genericOp(s, o, first_op, raw_base, vpage, cap)) |res| return res;
                        o += 1;
                        continue;
                    }
                }
                const next_pc = c.maskVa(r, vpage + op.off + op.len);
                const va = c.checkAccessVa(s, easyEa(s, ops.vecMemAddress(op, next_pc, is_compat), is_compat)) catch |err| return accessError(s, err, o, cap);
                if ((op.aux & 0x80) != 0 and (va & 15) != 0) {
                    _ = c.gpf(s);
                    return .{ .next = .trap, .op = o, .left = cap };
                }
                const v = readVecMem(s, va, op) catch |err| return accessError(s, err, o, cap);
                execVecMem(r, op, v);
            },
            .jcc_exit => {
                if (fast.cond(r.rflags, @truncate(o[0].d))) {
                    const tgt = o[0].imm;
                    if (!c.validBranchTarget(r, tgt)) return accessError(s, error.GeneralProtection, o, cap);
                    const tgt_key = tgt | (@as(u64, @intFromBool(is_compat)) << 63);
                    if (tgt_key == block_key and cap >= ninsn and tier.quiet(cpu)) {
                        cap -= ninsn;
                        o = first_op;
                        continue;
                    }
                    r.rip = tgt;
                    return .{ .next = .done, .op = o, .left = cap };
                }
                r.rip = c.maskVa(r, vpage + o[0].off + o[0].len);
                return .{ .next = .done, .op = o, .left = cap };
            },
            .jcc_side => {
                if (fast.cond(r.rflags, @truncate(o[0].d))) {
                    if (!c.validBranchTarget(r, o[0].imm)) return accessError(s, error.GeneralProtection, o, cap);
                    r.rip = o[0].imm;
                    return .{ .next = .side, .op = o, .left = cap };
                }
            },
            .jmp_f => {
                const tgt = o[0].imm;
                if (!c.validBranchTarget(r, tgt)) return accessError(s, error.GeneralProtection, o, cap);
                const tgt_key = tgt | (@as(u64, @intFromBool(is_compat)) << 63);
                if (tgt_key == block_key and cap >= ninsn and tier.quiet(cpu)) {
                    cap -= ninsn;
                    o = first_op;
                    continue;
                }
                r.rip = tgt;
                return .{ .next = .done, .op = o, .left = cap };
            },
            .call_f => {
                if (!c.validBranchTarget(r, o[0].imm)) return accessError(s, error.GeneralProtection, o, cap);
                const step: u64 = o[0].sz >> 3;
                const ret_pc = c.maskVa(r, vpage + o[0].off + o[0].len);
                const new_sp = c.maskVa(r, r.gpr[c.RSP] -% step);
                if (o[0].sz == 32) {
                    wr(s, u32, c.segmentAddress(s, 3, new_sp), @truncate(ret_pc)) catch |err| return accessError(s, err, o, cap);
                    r.gpr[c.RSP] = new_sp & 0xffff_ffff;
                } else {
                    wr(s, u64, c.segmentAddress(s, 3, new_sp), ret_pc) catch |err| return accessError(s, err, o, cap);
                    r.gpr[c.RSP] = new_sp;
                }
                if (cpu.priv.smc != 0) {
                    if (!c.validBranchTarget(r, o[0].imm)) return accessError(s, error.GeneralProtection, o, cap);
                    r.rip = o[0].imm;
                    return .{ .next = .side, .op = o, .left = cap };
                }
                const tgt = o[0].imm;
                if (!c.validBranchTarget(r, tgt)) return accessError(s, error.GeneralProtection, o, cap);
                const tgt_key = tgt | (@as(u64, @intFromBool(is_compat)) << 63);
                if (tgt_key == block_key and cap >= ninsn and tier.quiet(cpu)) {
                    cap -= ninsn;
                    o = first_op;
                    continue;
                }
                r.rip = tgt;
                return .{ .next = .done, .op = o, .left = cap };
            },
            .ret_op => {
                const step: u64 = (o[0].sz >> 3) + o[0].imm;
                const sp = c.maskVa(r, r.gpr[c.RSP]);
                if (o[0].sz == 32) {
                    const tgt = rd(s, u32, c.segmentAddress(s, 3, sp)) catch |err| return accessError(s, err, o, cap);
                    if (!c.validBranchTarget(r, tgt)) return accessError(s, error.GeneralProtection, o, cap);
                    r.gpr[c.RSP] = (sp +% step) & 0xffff_ffff;
                    r.rip = tgt;
                } else {
                    const tgt = rd(s, u64, c.segmentAddress(s, 3, sp)) catch |err| return accessError(s, err, o, cap);
                    if (!c.validBranchTarget(r, tgt)) return accessError(s, error.GeneralProtection, o, cap);
                    r.gpr[c.RSP] = sp +% step;
                    r.rip = tgt;
                }
                return .{ .next = .done, .op = o, .left = cap };
            },
            .jmp_r, .jmp_m => {
                const tgt = branchTarget(s, o[0]) catch |err| return accessError(s, err, o, cap);
                if (!c.validBranchTarget(r, tgt)) return accessError(s, error.GeneralProtection, o, cap);
                const tgt_key = tgt | (@as(u64, @intFromBool(is_compat)) << 63);
                if (tgt_key == block_key and cap >= ninsn and tier.quiet(cpu)) {
                    cap -= ninsn;
                    o = first_op;
                    continue;
                }
                r.rip = tgt;
                return .{ .next = .done, .op = o, .left = cap };
            },
            .call_r, .call_m => {
                const step: u64 = o[0].sz >> 3;
                const tgt = branchTarget(s, o[0]) catch |err| return accessError(s, err, o, cap);
                if (!c.validBranchTarget(r, tgt)) return accessError(s, error.GeneralProtection, o, cap);
                const ret_pc = c.maskVa(r, vpage + o[0].off + o[0].len);
                const new_sp = c.maskVa(r, r.gpr[c.RSP] -% step);
                if (o[0].sz == 32) {
                    wr(s, u32, c.segmentAddress(s, 3, new_sp), @truncate(ret_pc)) catch |err| return accessError(s, err, o, cap);
                    r.gpr[c.RSP] = new_sp & 0xffff_ffff;
                } else {
                    wr(s, u64, c.segmentAddress(s, 3, new_sp), ret_pc) catch |err| return accessError(s, err, o, cap);
                    r.gpr[c.RSP] = new_sp;
                }
                if (cpu.priv.smc != 0) {
                    r.rip = tgt;
                    return .{ .next = .side, .op = o, .left = cap };
                }
                const tgt_key = tgt | (@as(u64, @intFromBool(is_compat)) << 63);
                if (tgt_key == block_key and cap >= ninsn and tier.quiet(cpu)) {
                    cap -= ninsn;
                    o = first_op;
                    continue;
                }
                r.rip = tgt;
                return .{ .next = .done, .op = o, .left = cap };
            },
            .generic => if (genericOp(s, o, first_op, raw_base, vpage, cap)) |res| return res,
            .cross => if (crossOp(s, o, first_op, raw_base, vpage, cap)) |res| return res,
            .atomic => if (genericOp(s, o, first_op, raw_base, vpage, cap)) |res| return res,
            .muldiv_r, .muldiv_m, .shift_m, .rc_r, .sign_fill, .bt_r, .bt_m, .push_i, .leave, .movbe_m, .xchg_rr, .flag_op => {
                const next_pc = c.maskVa(r, vpage + o[0].off + o[0].len);
                const ex = @call(.never_inline, intops.exec, .{ s, o[0], next_pc }) catch |err| return accessError(s, err, o, cap);
                if (ex == .trap) return .{ .next = .trap, .op = o, .left = cap };
                if (cpu.priv.smc != 0) {
                    r.rip = next_pc;
                    return .{ .next = .side, .op = o, .left = cap };
                }
            },
            .step_cross => {
                return .{ .next = .cross, .op = o, .left = cap };
            },
            .trap_ill => {
                if (o[0].aux != 0) {
                    _ = c.gpf(s);
                } else {
                    _ = c.ill(s, o[0].imm);
                }
                return .{ .next = .trap, .op = o, .left = cap };
            },
            .goto => {
                const tgt = o[0].imm;
                const tgt_key = tgt | (@as(u64, @intFromBool(is_compat)) << 63);
                if (tgt_key == block_key and cap >= ninsn and tier.quiet(cpu)) {
                    cap -= ninsn;
                    o = first_op;
                    continue;
                }
                r.rip = tgt;
                return .{ .next = .done, .op = o, .left = cap };
            },
        }
        o += 1;
    }
}

/// Tests: calls of jitGeneric.
pub var generic_calls: u64 = 0;

/// A generic op called from compiled code. Returns 0 to go on, 1 to hand the
/// op back, or how to leave (jit/emit.zig genericResult): 2 to stop at the
/// next instruction, 3 to go on at rip, 4 to stop there.
pub fn jitGeneric(regs_ptr: u64, cpu_ptr: u64, meta: u64, pc_va: u64) callconv(.c) u64 {
    if (builtin.is_test) generic_calls += 1;
    const r: *Regs = @ptrFromInt(@as(usize, @intCast(regs_ptr)));
    const cpu: *Cpu = @ptrFromInt(@as(usize, @intCast(cpu_ptr)));
    const b_idx: usize = @intCast(meta >> 40);
    const raw_off: usize = @intCast((meta >> 15) & 0xfff);
    const len: usize = @intCast((meta >> 27) & 0x1f);
    const k: usize = @intCast((meta >> 32) & 0xff);
    const b = &cpu.blocks()[b_idx];
    const first_op = cpu.opArena(Op) + cpu.opIndex(b.op);
    const raw_base: [*]const u8 = @ptrCast(first_op + b.n);
    if (first_op[k].h != .generic) {
        if (jitScalarFp(.{ .r = r, .h = &cpu.priv.hart, .m = cpu }, first_op[k], pc_va)) |res| return res;
    }
    if (syscallKind(raw_base + raw_off, len, r.is_compat != 0) != null) return 1;
    var insn: d.Insn = undefined;
    if (!(first_op[k].h == .generic and ops.unpackInto(first_op[k], raw_base + raw_off, &insn))) {
        var rr: RawReader = .{ .ptr = raw_base + raw_off, .len = len };
        insn = d.decode(&rr, r.is_compat != 0) catch return 1;
    }
    countGeneric(cpu, insn, true);
    // CS changes select a different block key and register interpretation.
    // Execute far transfers at the dispatcher boundary, which reloads the
    // mode, rather than returning through the old module's PC writer.
    const far_transfer = insn.map == .one and (insn.op == 0x9a or insn.op == 0xea or
        insn.op == 0xca or insn.op == 0xcb or insn.op == 0xcf or
        (insn.op == 0xff and ((insn.modrm >> 3) & 7 == 3 or (insn.modrm >> 3) & 7 == 5)));
    if (far_transfer) return 1;
    const is_trap = switch (insn.map) {
        .one => insn.op == 0xcc or insn.op == 0xcd or insn.op == 0xce or insn.op == 0xf4,
        .of => insn.op == 0x05 or insn.op == 0x0b or insn.op == 0x34 or insn.op == 0xb9 or insn.op == 0xff,
        else => false,
    };
    if (is_trap) return 1;
    const h = &cpu.priv.hart;
    const s: c.St = .{ .r = r, .h = h, .m = cpu };
    const next_va = c.maskVa(r, pc_va +% len);
    const ex = d.execInsn(s, insn, next_va) catch {
        c.noteEasy(s);
        cpu.finishSmc();
        return 1;
    };
    c.noteEasy(s);
    switch (ex) {
        .next => {
            if (r.interrupt_shadow != 0) {
                r.rip = next_va;
                return 4;
            }
            if (cpu.priv.smc != 0 or cpu.priv.x64.debug_changed or cpu.priv.x64.easy_seg == 0) {
                cpu.finishSmc();
                return 2;
            }
            return 0;
        },
        .jump => {
            cpu.finishSmc();
            // A plain jump may chain. A chained SS load is a jump too, and
            // that and a REP's progress owe `run` budget (rep_charge).
            const p = &cpu.priv.x64;
            return if (p.easy_seg == 0 or p.debug_changed or p.rep_charge != 0 or r.interrupt_shadow != 0) 4 else 3;
        },
        .trap => {
            cpu.finishSmc();
            return 1;
        },
    }
}

/// An x87 instruction from compiled code (jit/x87.zig), with all x87
/// exceptions masked (so none is pending) and its memory operand checked:
/// meta bits 0-7 the opcode, 8-15 ModR/M; `host` the operand's host
/// address (a memory form, x87.isMemoryData) or 0. Runs it as x87.exec
/// does but for FIP, FOP and FDP, which the caller stores. Returns 1,
/// changing nothing, for an unmasked exception or FISTTP without SSE3 (the
/// decoded tier then runs it); else 0.
pub fn jitX87(regs_ptr: u64, cpu_ptr: u64, meta: u64, host: u64) callconv(.c) u64 {
    const r: *Regs = @ptrFromInt(@as(usize, @intCast(regs_ptr)));
    const cpu: *Cpu = @ptrFromInt(@as(usize, @intCast(cpu_ptr)));
    if ((r.fpu_cw & 0x3f) != 0x3f) return 1;
    const op: u8 = @truncate(meta);
    const modrm: u8 = @truncate(meta >> 8);
    if (modrm < 0xc0) {
        const reg: u3 = @truncate(modrm >> 3);
        if (reg == 1 and (op == 0xdb or op == 0xdd or op == 0xdf) and !c.has(.{ .r = r, .h = &cpu.priv.hart, .m = cpu }, .sse3)) return 1;
        r.fpu_sw &= ~@as(u16, 0x200);
        const p: [*]u8 = @ptrFromInt(@as(usize, @intCast(host)));
        const done = x87.memData(x87.HostMem, .{ .p = p }, r, op, reg) catch unreachable;
        std.debug.assert(done);
    } else {
        const ok = x87.regOp(r, op, modrm);
        std.debug.assert(ok);
    }
    return 0;
}

/// The scalar float ops a JIT without wasm SIMD calls jitGeneric for (fp_s
/// vec_op, scalar float vec_x and vec_m), run as the decoded tier runs them
/// instead of decoding them again: jitGeneric's result, or null for any
/// other op, an unmasked MXCSR exception or an interrupt shadow (then the
/// reference executor runs it). Their effects are jit/emit.zig nativeEffects.
fn jitScalarFp(s: c.St, op: Op, pc_va: u64) ?u64 {
    // (also vec_f, FMA and the vec_h forms that write no memory)
    const r = s.r;
    if (!fpMasked(r) or r.interrupt_shadow != 0) return null;
    switch (op.h) {
        .vec_op => {
            if ((op.sz & 0x3f) != @intFromEnum(ops.VecKind.fp_s)) return null;
            execVecOp(r, op);
        },
        .vec_x => {
            if (!ops.isFpX(op)) return null;
            execFpX(r, op);
        },
        .vec_f => if (!execVecF(r, op, r.ymm[@as(u4, @truncate(op.e & 0xf))])) return null,
        .fma => execFmaOp(s, op, c.maskVa(r, pc_va +% op.len), r.is_compat != 0) catch {
            s.m.finishSmc();
            return 1;
        },
        .vec_h => {
            if (ops.vh.memWrites(ops.vh.kind(op))) return null;
            const va: u64 = if (ops.vh.isMem(op)) calcEa(s, ops.immediateMemAddress(op, c.maskVa(r, pc_va +% op.len), r.is_compat != 0)) else 0;
            const ran = ops.vh.exec(s, op, va) catch {
                s.m.finishSmc();
                return 1;
            };
            if (!ran) return null;
        },
        .vec_m => {
            if (ops.vecMemIsF(op)) {
                const next_pc = c.maskVa(r, pc_va +% op.len);
                const va = c.checkAccessVa(s, calcEa(s, ops.vecMemAddress(op, next_pc, r.is_compat != 0))) catch {
                    s.m.finishSmc();
                    return 1;
                };
                if ((op.aux & 0x80) != 0 and (va & 15) != 0) return 1;
                const v = readVecMem(s, va, op) catch {
                    s.m.finishSmc();
                    return 1;
                };
                if (!execVecF(r, ops.vecMemOp(op, ops.vecMemScratch(op)), splatVecF(v, ops.vecMemBytes(op)))) return null;
                return 0;
            }
            if (!ops.vecMemIsFp(op)) return null;
            const next_pc = c.maskVa(r, pc_va +% op.len);
            // a fault hands back (as jitGeneric's): the decoded tier raises it
            const va = c.checkAccessVa(s, calcEa(s, ops.vecMemAddress(op, next_pc, r.is_compat != 0))) catch {
                s.m.finishSmc();
                return 1;
            };
            const v = readVecMem(s, va, op) catch {
                s.m.finishSmc();
                return 1;
            };
            execVecMem(r, op, v);
        },
        else => return null,
    }
    return 0;
}

/// FMA from compiled code (jit/vec.zig emitFma), with the vector registers
/// in memory. meta: bits 0-3 the destination, 4-7 the r/m register, 8-11
/// vvvv, 16-23 the opcode, bit 24 VEX.W, bit 25 VEX.L, bit 26 a memory
/// operand at host address `src` (checked by the caller: readable, in one
/// page). Returns 1, changing nothing, when an MXCSR exception is unmasked
/// (the decoded tier then runs it through the reference executor); else
/// computes it as sse_avx.zig execFma and returns 0.
pub fn jitFma(regs_ptr: u64, cpu_ptr: u64, meta: u64, src: u64) callconv(.c) u64 {
    _ = cpu_ptr;
    const r: *Regs = @ptrFromInt(@as(usize, @intCast(regs_ptr)));
    if ((r.mxcsr & 0x1f80) != 0x1f80) return 1;
    const dst: u4 = @truncate(meta);
    const vvvv: u4 = @truncate(meta >> 8);
    const op: u8 = @truncate(meta >> 16);
    const w = (meta >> 24) & 1 != 0;
    const is_256 = (meta >> 25) & 1 != 0;
    const low = op & 0x0f;
    const is_alt = (low == 0x06 or low == 0x07);
    const is_scalar = !is_alt and (low & 1) != 0;
    const d_v = r.ymm[dst];
    const v_v = r.ymm[vvvv];
    const m_v: [4]u64 = if ((meta >> 26) & 1 != 0) blk: {
        const p: [*]const u8 = @ptrFromInt(@as(usize, @intCast(src)));
        if (is_scalar) break :blk .{ if (w) std.mem.readInt(u64, p[0..8], .little) else std.mem.readInt(u32, p[0..4], .little), 0, 0, 0 };
        var v: [4]u64 = .{ 0, 0, 0, 0 };
        for (0..(if (is_256) @as(usize, 4) else 2)) |i| v[i] = std.mem.readInt(u64, p[i * 8 ..][0..8], .little);
        break :blk v;
    } else r.ymm[@as(u4, @truncate(meta >> 4))];
    const sel = switch (op & 0xf0) {
        0x90 => [3][4]u64{ d_v, m_v, v_v },
        0xa0 => [3][4]u64{ v_v, d_v, m_v },
        else => [3][4]u64{ v_v, m_v, d_v },
    };
    const prod_neg = !is_alt and (low >= 0x0c);
    const base_c_neg = !is_alt and (low == 0x0a or low == 0x0b or low == 0x0e or low == 0x0f);
    var out: [4]u64 = if (is_scalar) d_v else .{ 0, 0, 0, 0 };
    const count: usize = if (is_scalar) 1 else if (w) (if (is_256) 4 else 2) else (if (is_256) 8 else 4);
    for (0..count) |i| {
        const neg_c = if (is_alt) (if (low == 0x06) (i & 1) == 0 else (i & 1) != 0) else base_c_neg;
        if (w) {
            const x = if (prod_neg and !c.fpu.F64.isNan(sel[0][i])) sel[0][i] ^ 0x8000_0000_0000_0000 else sel[0][i];
            const z = if (neg_c and !c.fpu.F64.isNan(sel[2][i])) sel[2][i] ^ 0x8000_0000_0000_0000 else sel[2][i];
            out[i] = so.f64Fma(r, x, sel[1][i], z);
        } else {
            const a = getL32(sel[0], i);
            const cv = getL32(sel[2], i);
            const x = if (prod_neg and !c.fpu.F32.isNan(a)) a ^ 0x8000_0000 else a;
            const z = if (neg_c and !c.fpu.F32.isNan(cv)) cv ^ 0x8000_0000 else cv;
            setL32(&out, i, so.f32Fma(r, x, getL32(sel[1], i), z));
        }
    }
    r.ymm[dst] = if (is_scalar or !is_256) .{ out[0], out[1], 0, 0 } else out;
    return 0;
}
