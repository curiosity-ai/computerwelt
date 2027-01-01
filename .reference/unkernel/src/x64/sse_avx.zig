// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
const std = @import("std");
const c = @import("state.zig");
const d = @import("decode.zig");
const alu = @import("alu.zig");
const x87 = @import("x87.zig");
const so = @import("simd_ops.zig");

inline fn checkAvx(s: c.St, insn: d.Insn) bool {
    _ = insn;
    return c.has(s, .avx) and (s.r.xcr0 & 6) == 6;
}

inline fn writeVec(r: *c.Regs, dst: u4, is_vex: bool, l: u1, v: [4]u64) void {
    if (!is_vex) {
        r.ymm[dst][0] = v[0];
        r.ymm[dst][1] = v[1];
    } else if (l == 0) {
        r.ymm[dst] = .{ v[0], v[1], 0, 0 };
    } else {
        r.ymm[dst] = v;
    }
}

fn readVecRm(s: c.St, insn: d.Insn, next_rip: u64, is_256: bool) c.Error![4]u64 {
    return readVecBytes(s, insn, next_rip, if (is_256) 32 else 16);
}

fn readVecBytes(s: c.St, insn: d.Insn, next_rip: u64, nbytes: u8) c.Error![4]u64 {
    if (insn.isReg()) return c.getYmm(s.r, insn.rmField());
    const va = try d.effectiveAddress(s, insn, next_rip);
    if (nbytes == 4) return .{ try c.readMem(s, u32, va), 0, 0, 0 };
    if (nbytes == 8) return .{ try c.readMem(s, u64, va), 0, 0, 0 };
    if (nbytes == 32) return c.readMem256(s, va);
    if ((va & 15) != 0 and legacyNeedsAlignment(insn)) return error.GeneralProtection;
    const x = try c.readMem128(s, va);
    return .{ x[0], x[1], 0, 0 };
}

/// Legacy SSE instructions with a 16-byte memory operand raise #GP when it
/// is not 16-byte aligned (before any page fault). Their VEX forms, the
/// unaligned moves (MOVUPS, MOVUPD, MOVDQU, LDDQU), PCMPxSTRx, the MMX
/// forms and smaller operands do not. (MOVAPS, MOVDQA and the
/// non-temporal moves check where they are executed.)
fn legacyNeedsAlignment(insn: d.Insn) bool {
    if (insn.is_vex) return false;
    const pp: u2 = if (insn.p_f2) 3 else if (insn.p_f3) 2 else if (insn.p_66) 1 else 0;
    return switch (insn.map) {
        .of => switch (insn.op) {
            0x14, 0x15, 0x51...0x59, 0x5c...0x5f, 0xc2, 0xc6 => pp <= 1,
            0x12, 0x16 => pp == 2,
            0x5a => pp == 1,
            0x5b => pp <= 2,
            0x60...0x6d, 0x74...0x76, 0xd1...0xd5, 0xd8...0xdf, 0xe0...0xe5, 0xe8...0xef, 0xf1...0xf6, 0xf8...0xfe => pp == 1,
            0x70 => pp != 0,
            0x7c, 0x7d, 0xd0, 0xe6 => pp == 1 or pp == 3,
            else => false,
        },
        .of38 => switch (insn.op) {
            0x00...0x0b, 0x10, 0x14, 0x15, 0x17, 0x1c...0x1e, 0x28, 0x29, 0x2b, 0x37...0x41, 0xdb...0xdf => pp == 1,
            0xc8...0xcd => pp == 0,
            else => false,
        },
        .of3a => switch (insn.op) {
            0x08, 0x09, 0x0c...0x0f, 0x40...0x42, 0x44, 0xdf => pp == 1,
            0xcc => pp == 0,
            else => false,
        },
        else => false,
    };
}

fn readFpRm(s: c.St, insn: d.Insn, next_rip: u64, is_256: bool, pp: u2) c.Error![4]u64 {
    return readVecBytes(s, insn, next_rip, if (pp == 2) 4 else if (pp == 3) 8 else if (is_256) 32 else 16);
}

fn readScalar32(s: c.St, insn: d.Insn, next_rip: u64) c.Error!u32 {
    if (insn.isReg()) return @truncate(s.r.ymm[insn.rmField()][0]);
    return c.readMem(s, u32, try d.effectiveAddress(s, insn, next_rip));
}

fn readScalar64(s: c.St, insn: d.Insn, next_rip: u64) c.Error!u64 {
    if (insn.isReg()) return s.r.ymm[insn.rmField()][0];
    return c.readMem(s, u64, try d.effectiveAddress(s, insn, next_rip));
}

inline fn getLane32(v: [4]u64, i: usize) u32 {
    return @truncate(v[i >> 1] >> @intCast((i & 1) * 32));
}

inline fn setLane32(v: *[4]u64, i: usize, val: u32) void {
    const sh: u6 = @intCast((i & 1) * 32);
    v[i >> 1] = (v[i >> 1] & ~(@as(u64, 0xffff_ffff) << sh)) | (@as(u64, val) << sh);
}

inline fn getLane16(v: [4]u64, i: usize) u16 {
    return @truncate(v[i >> 2] >> @intCast((i & 3) * 16));
}

inline fn setLane16(v: *[4]u64, i: usize, val: u16) void {
    const sh: u6 = @intCast((i & 3) * 16);
    v[i >> 2] = (v[i >> 2] & ~(@as(u64, 0xffff) << sh)) | (@as(u64, val) << sh);
}

inline fn getLane8(v: [4]u64, i: usize) u8 {
    return @truncate(v[i >> 3] >> @intCast((i & 7) * 8));
}

inline fn setLane8(v: *[4]u64, i: usize, val: u8) void {
    const sh: u6 = @intCast((i & 7) * 8);
    v[i >> 3] = (v[i >> 3] & ~(@as(u64, 0xff) << sh)) | (@as(u64, val) << sh);
}

/// MASKMOVQ / MASKMOVDQU: the bytes they store (`mask`, one bit a byte
/// from `va`) are checked for writing, both pages, before the first.
fn maskStoreCheck(s: c.St, va: u64, mask: u32) c.Error!void {
    if (mask == 0) return;
    const first: u64 = @ctz(mask);
    const len: u64 = 32 - @as(u64, @clz(mask)) - first;
    try c.checkSegmentAccess(s, va +% first, len, true);
    const mva = try c.checkAccessRange(s, va +% first, len);
    try c.probeAccess(s, mva, len, .write);
}

pub fn execLegacy(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const pp: u2 = if (insn.p_f2) 3 else if (insn.p_f3) 2 else if (insn.p_66) 1 else 0;
    if (insn.map == .of and insn.op == 0x77 and !insn.p_66 and !insn.p_f2 and !insn.p_f3) {
        s.r.fpu_tw = 0xffff;
        return .next;
    }
    if (pp == 0 and insn.map == .of and isMmxOpcode(insn.op)) {
        return execMmx(s, insn, next_rip);
    }
    if (pp == 0 and ((insn.map == .of38 and (insn.op <= 0x0b or (insn.op >= 0x1c and insn.op <= 0x1e))) or (insn.map == .of3a and insn.op == 0x0f))) {
        if (!c.has(s, .ssse3)) return c.ill(s, insn.rawWord());
        const dst: u3 = @truncate(insn.regField());
        const a: [4]u64 = .{ x87.getMm(s.r, dst), 0, 0, 0 };
        const b: [4]u64 = .{ if (insn.isReg()) x87.getMm(s.r, @truncate(insn.rmField())) else try c.readMem(s, u64, try d.effectiveAddress(s, insn, next_rip)), 0, 0, 0 };
        const out = if (insn.map == .of38) execSsse3(insn.op, a, b, 8) orelse return c.ill(s, insn.rawWord()) else alignRight(a, b, 8, @truncate(insn.imm));
        x87.setMm(s.r, dst, out[0]);
        return .next;
    }
    return execSimdChecked(s, insn, next_rip, false, 0, pp, insn.regField(), false);
}

pub fn execVex(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    if (!checkAvx(s, insn)) return c.ill(s, insn.rawWord());
    if (insn.map == .of and insn.op == 0x77) {
        if (insn.vex_l == 0) {
            for (0..16) |i| c.zeroYmmHi(s.r, @intCast(i));
        } else {
            for (0..16) |i| s.r.ymm[i] = .{ 0, 0, 0, 0 };
        }
        return .next;
    }
    return execSimdChecked(s, insn, next_rip, true, insn.vex_l, insn.vex_pp, insn.vex_vvvv, insn.vex_w == 1);
}

fn hasFpEffects(insn: d.Insn) bool {
    return switch (insn.map) {
        .of => switch (insn.op) {
            0x2a...0x2f, 0x51...0x53, 0x58...0x5f, 0x7c, 0x7d, 0xc2, 0xd0, 0xe6 => true,
            else => false,
        },
        .of38 => insn.op == 0x13 or (insn.op >= 0x96 and insn.op <= 0xbf),
        .of3a => (insn.op >= 0x08 and insn.op <= 0x0b) or insn.op == 0x1d or insn.op == 0x40 or insn.op == 0x41,
        else => false,
    };
}

fn simdSignalCode(mxcsr: u32) u64 {
    // Linux x86 fpu__exception_code(): report the highest-priority unmasked
    // sticky condition, including conditions already set before this insn.
    const raised = mxcsr & ~(mxcsr >> 7) & 0x3f;
    if ((raised & 1) != 0) return 7; // FPE_FLTINV
    if ((raised & 4) != 0) return 3; // FPE_FLTDIV
    if ((raised & 8) != 0) return 4; // FPE_FLTOVF
    if ((raised & 0x12) != 0) return 5; // FPE_FLTUND
    return 6; // FPE_FLTRES
}

fn execSimdChecked(s: c.St, insn: d.Insn, next_rip: u64, is_vex: bool, l: u1, pp: u2, vvvv: u4, w: bool) c.Error!c.Exit {
    if ((s.r.mxcsr & 0x1f80) == 0x1f80 or !hasFpEffects(insn)) return execSimd(s, insn, next_rip, is_vex, l, pp, vvvv, w);
    var regs = s.r.*;
    const old_flags = regs.mxcsr & 0x3f;
    regs.mxcsr &= ~@as(u32, 0x3f);
    const st: c.St = .{ .r = &regs, .h = s.h, .m = s.m };
    const result = try execSimd(st, insn, next_rip, is_vex, l, pp, vvvv, w);
    // Unmasked pre-computation conditions stop the instruction before
    // overflow/underflow/precision processing, across all packed lanes.
    if (((regs.mxcsr & 7) & ~(regs.mxcsr >> 7)) != 0) regs.mxcsr &= ~@as(u32, 0x38);
    s.r.mxcsr |= regs.mxcsr & 0x3f;
    if (((regs.mxcsr & 0x3f) & ~(regs.mxcsr >> 7)) != 0) return c.fpe(s, simdSignalCode(s.r.mxcsr));
    regs.mxcsr |= old_flags;
    s.r.* = regs;
    return result;
}

fn isMmxOpcode(op: u8) bool {
    return switch (op) {
        0x60...0x6f, 0x70, 0x71...0x76, 0x7e, 0x7f, 0xc4, 0xc5, 0xd1...0xd5, 0xd7...0xdf, 0xe0...0xef, 0xf1...0xff => true,
        else => false,
    };
}

fn execMmx(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const result = try execMmxInner(s, insn, next_rip);
    if (result == .next) {
        s.r.fpu_tw = 0;
        c.x87SetTop(s.r, 0);
    }
    return result;
}

fn execMmxInner(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const r = s.r;
    const dst_idx: u3 = @truncate(insn.regField() & 7);
    const src_idx: u3 = @truncate(insn.rmField() & 7);
    const readMm = struct {
        fn f(st: c.St, ins: d.Insn, nr: u64) c.Error!u64 {
            if (ins.isReg()) return x87.getMm(st.r, @truncate(ins.rmField() & 7));
            return c.readMem(st, u64, try d.effectiveAddress(st, ins, nr));
        }
    }.f;

    switch (insn.op) {
        0x6c, 0x6d => return c.ill(s, insn.rawWord()),
        0xc4 => {
            const value: u16 = @truncate(try alu.readRm(s, insn, next_rip, if (insn.isReg()) 32 else 16));
            const sh: u6 = @intCast((insn.imm & 3) * 16);
            const old = x87.getMm(r, dst_idx);
            x87.setMm(r, dst_idx, (old & ~(@as(u64, 0xffff) << sh)) | (@as(u64, value) << sh));
            return .next;
        },
        0xc5 => {
            if (!insn.isReg()) return c.ill(s, insn.rawWord());
            const sh: u6 = @intCast((insn.imm & 3) * 16);
            c.setGpr(r, insn.regField(), 32, true, (x87.getMm(r, src_idx) >> sh) & 0xffff);
            return .next;
        },
        0xe7 => {
            if (insn.isReg()) return c.ill(s, insn.rawWord());
            try c.writeMem(s, u64, try d.effectiveAddress(s, insn, next_rip), x87.getMm(r, dst_idx));
            return .next;
        },
        0x6e => {
            const v: u64 = if (insn.rexW())
                try alu.readRm(s, insn, next_rip, 64)
            else
                (try alu.readRm(s, insn, next_rip, 32)) & 0xffff_ffff;
            x87.setMm(r, dst_idx, v);
            return .next;
        },
        0x7e => {
            const v = x87.getMm(r, dst_idx);
            const sz: u8 = if (insn.rexW()) 64 else 32;
            try alu.writeRm(s, insn, next_rip, sz, v);
            return .next;
        },
        0x6f => {
            const v = try readMm(s, insn, next_rip);
            x87.setMm(r, dst_idx, v);
            return .next;
        },
        0x7f => {
            const v = x87.getMm(r, dst_idx);
            if (insn.isReg()) x87.setMm(r, src_idx, v) else try c.writeMem(s, u64, try d.effectiveAddress(s, insn, next_rip), v);
            return .next;
        },
        0x71, 0x72, 0x73 => {
            const sub: u3 = @truncate((insn.modrm >> 3) & 7);
            const sh_imm: u8 = @truncate(insn.imm);
            const a = x87.getMm(r, src_idx);
            var v4: [4]u64 = .{ a, 0, 0, 0 };
            if (insn.op == 0x71 and (sub == 2 or sub == 4 or sub == 6)) {
                const sh: u4 = @truncate(@min(sh_imm, 16));
                for (0..4) |i| {
                    const x = getLane16(v4, i);
                    const res: u16 = switch (sub) {
                        2 => if (sh_imm >= 16) 0 else x >> sh,
                        4 => if (sh_imm >= 16) (@as(u16, @bitCast(@as(i16, @bitCast(x)) >> 15))) else @bitCast(@as(i16, @bitCast(x)) >> sh),
                        else => if (sh_imm >= 16) 0 else x << sh,
                    };
                    setLane16(&v4, i, res);
                }
            } else if (insn.op == 0x72 and (sub == 2 or sub == 4 or sub == 6)) {
                const sh: u5 = @truncate(@min(sh_imm, 32));
                for (0..2) |i| {
                    const x = getLane32(v4, i);
                    const res: u32 = switch (sub) {
                        2 => if (sh_imm >= 32) 0 else x >> sh,
                        4 => if (sh_imm >= 32) (@as(u32, @bitCast(@as(i32, @bitCast(x)) >> 31))) else @bitCast(@as(i32, @bitCast(x)) >> sh),
                        else => if (sh_imm >= 32) 0 else x << sh,
                    };
                    setLane32(&v4, i, res);
                }
            } else if (insn.op == 0x73 and (sub == 2 or sub == 6)) {
                v4[0] = if (sh_imm >= 64) 0 else if (sub == 2) a >> @intCast(sh_imm) else a << @intCast(sh_imm);
            } else return c.ill(s, insn.rawWord());
            x87.setMm(r, src_idx, v4[0]);
            return .next;
        },
        0x70 => {
            const a = try readMm(s, insn, next_rip);
            var out: u64 = 0;
            const imm: u8 = @truncate(insn.imm);
            for (0..4) |i| {
                const sel = (imm >> @intCast(i * 2)) & 3;
                const w: u16 = @truncate(a >> @intCast(sel * 16));
                out |= @as(u64, w) << @intCast(i * 16);
            }
            x87.setMm(r, dst_idx, out);
            return .next;
        },
        0xd7 => {
            if (!insn.isReg()) return c.ill(s, insn.rawWord());
            const v = x87.getMm(r, src_idx);
            var mask: u32 = 0;
            for (0..8) |i| {
                if (((v >> @intCast(i * 8)) & 0x80) != 0) mask |= @as(u32, 1) << @intCast(i);
            }
            c.setGpr(r, insn.regField(), if (insn.rexW()) 64 else 32, insn.has_rex, mask);
            return .next;
        },
        0xf7 => {
            if (!insn.isReg()) return c.ill(s, insn.rawWord());
            const a = x87.getMm(r, dst_idx);
            const b = x87.getMm(r, src_idx);
            const va = c.segmentAddress(s, d.dataSegment(insn), c.getAddrReg(r, c.RDI, insn.addr_size));
            var mask: u32 = 0;
            for (0..8) |i| mask |= @as(u32, @intCast((b >> @intCast(i * 8 + 7)) & 1)) << @intCast(i);
            try maskStoreCheck(s, va, mask);
            for (0..8) |i| {
                const byte_b: u8 = @truncate(b >> @intCast(i * 8));
                if ((byte_b & 0x80) != 0) {
                    try c.writeMem(s, u8, va +% i, @truncate(a >> @intCast(i * 8)));
                }
            }
            return .next;
        },
        else => {
            const a: [4]u64 = .{ x87.getMm(r, dst_idx), 0, 0, 0 };
            const b: [4]u64 = .{ try readMm(s, insn, next_rip), 0, 0, 0 };
            const res = execIntAluVec(insn.op, a, b, 8) orelse return c.ill(s, insn.rawWord());
            x87.setMm(r, dst_idx, res[0]);
            return .next;
        },
    }
}

fn alignRight(a: [4]u64, b: [4]u64, nbytes: usize, imm: u8) [4]u64 {
    var out: [4]u64 = @splat(0);
    const lane_bytes: usize = @min(nbytes, 16);
    for (0..nbytes / lane_bytes) |lane| {
        const base = lane * lane_bytes;
        for (0..lane_bytes) |i| {
            const idx = i + @as(usize, imm);
            setLane8(&out, base + i, if (idx < lane_bytes) getLane8(b, base + idx) else if (idx < 2 * lane_bytes) getLane8(a, base + idx - lane_bytes) else 0);
        }
    }
    return out;
}

test "x64 alignRight concatenates the whole source lane" {
    const out = alignRight(.{ 0xffffffffffffffff, 0, 0, 0 }, .{ 0, 0x8000000000000000, 0, 0 }, 16, 7);
    try std.testing.expectEqual(@as(u64, 0xffffffffffffff80), out[1]);
}

pub fn execSsse3(op: u8, a: [4]u64, b: [4]u64, nbytes: usize) ?[4]u64 {
    var out: [4]u64 = @splat(0);
    const lane_bytes: usize = @min(nbytes, 16);
    switch (op) {
        0x00 => for (0..nbytes) |i| {
            const ctrl = getLane8(b, i);
            const base = i / lane_bytes * lane_bytes;
            setLane8(&out, i, if ((ctrl & 0x80) != 0) 0 else getLane8(a, base + (ctrl & (lane_bytes - 1))));
        },
        0x01, 0x02, 0x03, 0x05, 0x06, 0x07 => {
            const sub = op >= 0x05;
            const dwords = op == 0x02 or op == 0x06;
            const half = lane_bytes / (if (dwords) @as(usize, 8) else 4);
            for (0..nbytes / lane_bytes) |lane| {
                const base = lane * half * 2;
                for (0..half * 2) |i| {
                    const v = if (i < half) a else b;
                    const idx = base + (i % half) * 2;
                    if (dwords) {
                        const x = getLane32(v, idx);
                        const y = getLane32(v, idx + 1);
                        setLane32(&out, base + i, if (sub) x -% y else x +% y);
                    } else {
                        const x: i32 = @as(i16, @bitCast(getLane16(v, idx)));
                        const y: i32 = @as(i16, @bitCast(getLane16(v, idx + 1)));
                        const res = if (sub) x - y else x + y;
                        const val = if (op == 0x03 or op == 0x07) std.math.clamp(res, -32768, 32767) else res;
                        setLane16(&out, base + i, @truncate(@as(u32, @bitCast(val))));
                    }
                }
            }
        },
        0x04 => for (0..nbytes / 2) |i| {
            const p0 = @as(i32, getLane8(a, 2 * i)) * @as(i32, @as(i8, @bitCast(getLane8(b, 2 * i))));
            const p1 = @as(i32, getLane8(a, 2 * i + 1)) * @as(i32, @as(i8, @bitCast(getLane8(b, 2 * i + 1))));
            setLane16(&out, i, @truncate(@as(u32, @bitCast(std.math.clamp(p0 + p1, -32768, 32767)))));
        },
        0x08 => for (0..nbytes) |i| {
            const x: i8 = @bitCast(getLane8(a, i));
            const y: i8 = @bitCast(getLane8(b, i));
            setLane8(&out, i, @bitCast(if (y < 0) -%x else if (y == 0) @as(i8, 0) else x));
        },
        0x09 => for (0..nbytes / 2) |i| {
            const x: i16 = @bitCast(getLane16(a, i));
            const y: i16 = @bitCast(getLane16(b, i));
            setLane16(&out, i, @bitCast(if (y < 0) -%x else if (y == 0) @as(i16, 0) else x));
        },
        0x0a => for (0..nbytes / 4) |i| {
            const x: i32 = @bitCast(getLane32(a, i));
            const y: i32 = @bitCast(getLane32(b, i));
            setLane32(&out, i, @bitCast(if (y < 0) -%x else if (y == 0) @as(i32, 0) else x));
        },
        0x0b => for (0..nbytes / 2) |i| {
            const x: i32 = @as(i16, @bitCast(getLane16(a, i)));
            const y: i32 = @as(i16, @bitCast(getLane16(b, i)));
            setLane16(&out, i, @truncate(@as(u32, @bitCast(((x * y >> 14) + 1) >> 1))));
        },
        0x1c => for (0..nbytes) |i| {
            const x: i8 = @bitCast(getLane8(b, i));
            setLane8(&out, i, @bitCast(if (x < 0) -%x else x));
        },
        0x1d => for (0..nbytes / 2) |i| {
            const x: i16 = @bitCast(getLane16(b, i));
            setLane16(&out, i, @bitCast(if (x < 0) -%x else x));
        },
        0x1e => for (0..nbytes / 4) |i| {
            const x: i32 = @bitCast(getLane32(b, i));
            setLane32(&out, i, @bitCast(if (x < 0) -%x else x));
        },
        else => return null,
    }
    return out;
}

pub fn execIntAluVec(op: u8, a: [4]u64, b: [4]u64, nbytes: usize) ?[4]u64 {
    // One function per opcode row keeps the frame of each small: the
    // whole switch in one function needs several KiB of kernel stack.
    return switch (op >> 4) {
        0x6 => intAluRow(0x6, op, a, b, nbytes),
        0x7 => intAluRow(0x7, op, a, b, nbytes),
        0xd => intAluRow(0xd, op, a, b, nbytes),
        0xe => intAluRow(0xe, op, a, b, nbytes),
        0xf => intAluRow(0xf, op, a, b, nbytes),
        else => null,
    };
}

noinline fn intAluRow(comptime row: u8, op: u8, a: [4]u64, b: [4]u64, nbytes: usize) ?[4]u64 {
    if ((op >> 4) != row) unreachable;
    var out: [4]u64 = .{ 0, 0, 0, 0 };
    const lane_bytes: usize = @min(nbytes, 16);
    switch (op) {
        0x60 => {
            const half = nbytes / 2;
            for (0..half) |i| {
                const lane = if (i < 8) i else i + 8;
                const dst_i = if (i < 8) i * 2 else (i - 8) * 2 + 16;
                setLane8(&out, dst_i, getLane8(a, lane));
                setLane8(&out, dst_i + 1, getLane8(b, lane));
            }
            return out;
        },
        0x61 => {
            const nw = nbytes / 2;
            const half = nw / 2;
            for (0..half) |i| {
                const lane = if (i < 4) i else i + 4;
                const dst_i = if (i < 4) i * 2 else (i - 4) * 2 + 8;
                setLane16(&out, dst_i, getLane16(a, lane));
                setLane16(&out, dst_i + 1, getLane16(b, lane));
            }
            return out;
        },
        0x62 => {
            const nd = nbytes / 4;
            const half = nd / 2;
            for (0..half) |i| {
                const lane = if (i < 2) i else i + 2;
                const dst_i = if (i < 2) i * 2 else (i - 2) * 2 + 4;
                setLane32(&out, dst_i, getLane32(a, lane));
                setLane32(&out, dst_i + 1, getLane32(b, lane));
            }
            return out;
        },
        0x63 => {
            for (0..nbytes / lane_bytes) |l128| {
                for (0..lane_bytes / 2) |i| {
                    const va: i16 = @bitCast(getLane16(a, l128 * lane_bytes / 2 + i));
                    const vb: i16 = @bitCast(getLane16(b, l128 * lane_bytes / 2 + i));
                    const ca: u8 = @intCast(@as(i16, std.math.clamp(va, -128, 127)) & 0xff);
                    const cb: u8 = @intCast(@as(i16, std.math.clamp(vb, -128, 127)) & 0xff);
                    setLane8(&out, l128 * lane_bytes + i, ca);
                    setLane8(&out, l128 * lane_bytes + lane_bytes / 2 + i, cb);
                }
            }
            return out;
        },
        0x64 => {
            for (0..nbytes) |i| {
                const va: i8 = @bitCast(getLane8(a, i));
                const vb: i8 = @bitCast(getLane8(b, i));
                setLane8(&out, i, if (va > vb) 0xff else 0);
            }
            return out;
        },
        0x65 => {
            for (0..nbytes / 2) |i| {
                const va: i16 = @bitCast(getLane16(a, i));
                const vb: i16 = @bitCast(getLane16(b, i));
                setLane16(&out, i, if (va > vb) 0xffff else 0);
            }
            return out;
        },
        0x66 => {
            for (0..nbytes / 4) |i| {
                const va: i32 = @bitCast(getLane32(a, i));
                const vb: i32 = @bitCast(getLane32(b, i));
                setLane32(&out, i, if (va > vb) 0xffff_ffff else 0);
            }
            return out;
        },
        0x67 => {
            for (0..nbytes / lane_bytes) |l128| {
                for (0..lane_bytes / 2) |i| {
                    const va: i16 = @bitCast(getLane16(a, l128 * lane_bytes / 2 + i));
                    const vb: i16 = @bitCast(getLane16(b, l128 * lane_bytes / 2 + i));
                    const ca: u8 = @intCast(std.math.clamp(va, 0, 255));
                    const cb: u8 = @intCast(std.math.clamp(vb, 0, 255));
                    setLane8(&out, l128 * lane_bytes + i, ca);
                    setLane8(&out, l128 * lane_bytes + lane_bytes / 2 + i, cb);
                }
            }
            return out;
        },
        0x68 => {
            const half = nbytes / 2;
            for (0..half) |i| {
                const lane = (i / (lane_bytes / 2)) * lane_bytes + lane_bytes / 2 + i % (lane_bytes / 2);
                const dst_i = if (i < 8) i * 2 else (i - 8) * 2 + 16;
                setLane8(&out, dst_i, getLane8(a, lane));
                setLane8(&out, dst_i + 1, getLane8(b, lane));
            }
            return out;
        },
        0x69 => {
            const half = (nbytes / 2) / 2;
            for (0..half) |i| {
                const lane = (i / (lane_bytes / 4)) * (lane_bytes / 2) + lane_bytes / 4 + i % (lane_bytes / 4);
                const dst_i = if (i < 4) i * 2 else (i - 4) * 2 + 8;
                setLane16(&out, dst_i, getLane16(a, lane));
                setLane16(&out, dst_i + 1, getLane16(b, lane));
            }
            return out;
        },
        0x6a => {
            const half = (nbytes / 4) / 2;
            for (0..half) |i| {
                const lane = (i / (lane_bytes / 8)) * (lane_bytes / 4) + lane_bytes / 8 + i % (lane_bytes / 8);
                const dst_i = if (i < 2) i * 2 else (i - 2) * 2 + 4;
                setLane32(&out, dst_i, getLane32(a, lane));
                setLane32(&out, dst_i + 1, getLane32(b, lane));
            }
            return out;
        },
        0x6b => {
            for (0..nbytes / lane_bytes) |l128| {
                for (0..lane_bytes / 4) |i| {
                    const va: i32 = @bitCast(getLane32(a, l128 * lane_bytes / 4 + i));
                    const vb: i32 = @bitCast(getLane32(b, l128 * lane_bytes / 4 + i));
                    const ca: u16 = @intCast(@as(i32, std.math.clamp(va, -32768, 32767)) & 0xffff);
                    const cb: u16 = @intCast(@as(i32, std.math.clamp(vb, -32768, 32767)) & 0xffff);
                    setLane16(&out, l128 * lane_bytes / 2 + i, ca);
                    setLane16(&out, l128 * lane_bytes / 2 + lane_bytes / 4 + i, cb);
                }
            }
            return out;
        },
        0x6c => {
            const nq = nbytes / 8;
            if (nq == 2) {
                out[0] = a[0];
                out[1] = b[0];
            } else {
                out[0] = a[0];
                out[1] = b[0];
                out[2] = a[2];
                out[3] = b[2];
            }
            return out;
        },
        0x6d => {
            const nq = nbytes / 8;
            if (nq == 2) {
                out[0] = a[1];
                out[1] = b[1];
            } else {
                out[0] = a[1];
                out[1] = b[1];
                out[2] = a[3];
                out[3] = b[3];
            }
            return out;
        },
        0x74 => {
            for (0..nbytes) |i| setLane8(&out, i, if (getLane8(a, i) == getLane8(b, i)) 0xff else 0);
            return out;
        },
        0x75 => {
            for (0..nbytes / 2) |i| setLane16(&out, i, if (getLane16(a, i) == getLane16(b, i)) 0xffff else 0);
            return out;
        },
        0x76 => {
            for (0..nbytes / 4) |i| setLane32(&out, i, if (getLane32(a, i) == getLane32(b, i)) 0xffff_ffff else 0);
            return out;
        },
        0xd1 => {
            const sh = b[0];
            for (0..nbytes / 2) |i| setLane16(&out, i, if (sh >= 16) 0 else getLane16(a, i) >> @intCast(sh));
            return out;
        },
        0xd2 => {
            const sh = b[0];
            for (0..nbytes / 4) |i| setLane32(&out, i, if (sh >= 32) 0 else getLane32(a, i) >> @intCast(sh));
            return out;
        },
        0xd3 => {
            const sh = b[0];
            for (0..nbytes / 8) |i| out[i] = if (sh >= 64) 0 else a[i] >> @intCast(sh);
            return out;
        },
        0xd4 => {
            for (0..nbytes / 8) |i| out[i] = a[i] +% b[i];
            return out;
        },
        0xd5 => {
            for (0..nbytes / 2) |i| setLane16(&out, i, getLane16(a, i) *% getLane16(b, i));
            return out;
        },
        0xd8 => {
            for (0..nbytes) |i| {
                const r = @as(i16, getLane8(a, i)) - @as(i16, getLane8(b, i));
                setLane8(&out, i, if (r < 0) 0 else @intCast(r));
            }
            return out;
        },
        0xd9 => {
            for (0..nbytes / 2) |i| {
                const r = @as(i32, getLane16(a, i)) - @as(i32, getLane16(b, i));
                setLane16(&out, i, if (r < 0) 0 else @intCast(r));
            }
            return out;
        },
        0xda => {
            for (0..nbytes) |i| setLane8(&out, i, @min(getLane8(a, i), getLane8(b, i)));
            return out;
        },
        0xdb => {
            for (0..nbytes / 8) |i| out[i] = a[i] & b[i];
            return out;
        },
        0xdc => {
            for (0..nbytes) |i| {
                const r = @as(u16, getLane8(a, i)) + @as(u16, getLane8(b, i));
                setLane8(&out, i, @intCast(@min(r, 255)));
            }
            return out;
        },
        0xdd => {
            for (0..nbytes / 2) |i| {
                const r = @as(u32, getLane16(a, i)) + @as(u32, getLane16(b, i));
                setLane16(&out, i, @intCast(@min(r, 65535)));
            }
            return out;
        },
        0xde => {
            for (0..nbytes) |i| setLane8(&out, i, @max(getLane8(a, i), getLane8(b, i)));
            return out;
        },
        0xdf => {
            for (0..nbytes / 8) |i| out[i] = (~a[i]) & b[i];
            return out;
        },
        0xe0 => {
            for (0..nbytes) |i| {
                const r = (@as(u16, getLane8(a, i)) + @as(u16, getLane8(b, i)) + 1) >> 1;
                setLane8(&out, i, @intCast(r));
            }
            return out;
        },
        0xe1 => {
            const sh = b[0];
            for (0..nbytes / 2) |i| {
                const x: i16 = @bitCast(getLane16(a, i));
                const r: i16 = if (sh >= 16) (x >> 15) else (x >> @intCast(sh));
                setLane16(&out, i, @bitCast(r));
            }
            return out;
        },
        0xe2 => {
            const sh = b[0];
            for (0..nbytes / 4) |i| {
                const x: i32 = @bitCast(getLane32(a, i));
                const r: i32 = if (sh >= 32) (x >> 31) else (x >> @intCast(sh));
                setLane32(&out, i, @bitCast(r));
            }
            return out;
        },
        0xe3 => {
            for (0..nbytes / 2) |i| {
                const r = (@as(u32, getLane16(a, i)) + @as(u32, getLane16(b, i)) + 1) >> 1;
                setLane16(&out, i, @intCast(r));
            }
            return out;
        },
        0xe4 => {
            for (0..nbytes / 2) |i| {
                const p: u32 = @as(u32, getLane16(a, i)) * @as(u32, getLane16(b, i));
                setLane16(&out, i, @truncate(p >> 16));
            }
            return out;
        },
        0xe5 => {
            for (0..nbytes / 2) |i| {
                const sa: i32 = @as(i16, @bitCast(getLane16(a, i)));
                const sb: i32 = @as(i16, @bitCast(getLane16(b, i)));
                const p: u32 = @bitCast(sa * sb);
                setLane16(&out, i, @truncate(p >> 16));
            }
            return out;
        },
        0xe8 => {
            for (0..nbytes) |i| {
                const va: i16 = @as(i8, @bitCast(getLane8(a, i)));
                const vb: i16 = @as(i8, @bitCast(getLane8(b, i)));
                setLane8(&out, i, @intCast(@as(i16, std.math.clamp(va - vb, -128, 127)) & 0xff));
            }
            return out;
        },
        0xe9 => {
            for (0..nbytes / 2) |i| {
                const va: i32 = @as(i16, @bitCast(getLane16(a, i)));
                const vb: i32 = @as(i16, @bitCast(getLane16(b, i)));
                setLane16(&out, i, @intCast(std.math.clamp(va - vb, -32768, 32767) & 0xffff));
            }
            return out;
        },
        0xea => {
            for (0..nbytes / 2) |i| {
                const va: i16 = @bitCast(getLane16(a, i));
                const vb: i16 = @bitCast(getLane16(b, i));
                setLane16(&out, i, @bitCast(@min(va, vb)));
            }
            return out;
        },
        0xeb => {
            for (0..nbytes / 8) |i| out[i] = a[i] | b[i];
            return out;
        },
        0xec => {
            for (0..nbytes) |i| {
                const va: i16 = @as(i8, @bitCast(getLane8(a, i)));
                const vb: i16 = @as(i8, @bitCast(getLane8(b, i)));
                setLane8(&out, i, @intCast(@as(i16, std.math.clamp(va + vb, -128, 127)) & 0xff));
            }
            return out;
        },
        0xed => {
            for (0..nbytes / 2) |i| {
                const va: i32 = @as(i16, @bitCast(getLane16(a, i)));
                const vb: i32 = @as(i16, @bitCast(getLane16(b, i)));
                setLane16(&out, i, @intCast(std.math.clamp(va + vb, -32768, 32767) & 0xffff));
            }
            return out;
        },
        0xee => {
            for (0..nbytes / 2) |i| {
                const va: i16 = @bitCast(getLane16(a, i));
                const vb: i16 = @bitCast(getLane16(b, i));
                setLane16(&out, i, @bitCast(@max(va, vb)));
            }
            return out;
        },
        0xef => {
            for (0..nbytes / 8) |i| out[i] = a[i] ^ b[i];
            return out;
        },
        0xf1 => {
            const sh = b[0];
            for (0..nbytes / 2) |i| setLane16(&out, i, if (sh >= 16) 0 else getLane16(a, i) << @intCast(sh));
            return out;
        },
        0xf2 => {
            const sh = b[0];
            for (0..nbytes / 4) |i| setLane32(&out, i, if (sh >= 32) 0 else getLane32(a, i) << @intCast(sh));
            return out;
        },
        0xf3 => {
            const sh = b[0];
            for (0..nbytes / 8) |i| out[i] = if (sh >= 64) 0 else a[i] << @intCast(sh);
            return out;
        },
        0xf4 => {
            const nq = nbytes / 8;
            for (0..nq) |i| {
                const la: u64 = getLane32(a, i * 2);
                const lb: u64 = getLane32(b, i * 2);
                out[i] = la *% lb;
            }
            return out;
        },
        0xf5 => {
            for (0..nbytes / 4) |i| {
                const a0: i32 = @as(i16, @bitCast(getLane16(a, i * 2)));
                const b0: i32 = @as(i16, @bitCast(getLane16(b, i * 2)));
                const a1: i32 = @as(i16, @bitCast(getLane16(a, i * 2 + 1)));
                const b1: i32 = @as(i16, @bitCast(getLane16(b, i * 2 + 1)));
                setLane32(&out, i, @bitCast(a0 *% b0 +% a1 *% b1));
            }
            return out;
        },
        0xf6 => {
            const nq = nbytes / 8;
            for (0..nq) |i| {
                var sum: u64 = 0;
                for (0..8) |j| {
                    const idx = i * 8 + j;
                    const va: i16 = getLane8(a, idx);
                    const vb: i16 = getLane8(b, idx);
                    sum += @intCast(if (va >= vb) va - vb else vb - va);
                }
                out[i] = sum;
            }
            return out;
        },
        0xf8 => {
            for (0..nbytes) |i| setLane8(&out, i, getLane8(a, i) -% getLane8(b, i));
            return out;
        },
        0xf9 => {
            for (0..nbytes / 2) |i| setLane16(&out, i, getLane16(a, i) -% getLane16(b, i));
            return out;
        },
        0xfa => {
            for (0..nbytes / 4) |i| setLane32(&out, i, getLane32(a, i) -% getLane32(b, i));
            return out;
        },
        0xfb => {
            for (0..nbytes / 8) |i| out[i] = a[i] -% b[i];
            return out;
        },
        0xfc => {
            for (0..nbytes) |i| setLane8(&out, i, getLane8(a, i) +% getLane8(b, i));
            return out;
        },
        0xfd => {
            for (0..nbytes / 2) |i| setLane16(&out, i, getLane16(a, i) +% getLane16(b, i));
            return out;
        },
        0xfe => {
            for (0..nbytes / 4) |i| setLane32(&out, i, getLane32(a, i) +% getLane32(b, i));
            return out;
        },
        else => return null,
    }
}

fn execSimd(s: c.St, insn: d.Insn, next_rip: u64, is_vex: bool, l: u1, pp: u2, vvvv: u4, w: bool) c.Error!c.Exit {
    const r = s.r;
    const dst = insn.regField();
    const is_256 = is_vex and l == 1;
    if (is_256 and !c.has(s, .avx2) and (insn.map == .of38 or (insn.map == .of and insn.op >= 0x60 and insn.op != 0x77 and insn.op != 0xc2 and insn.op != 0xc6))) {
        if (insn.op >= 0xd0 or (insn.op >= 0x60 and insn.op <= 0x76)) {
            if (!c.has(s, .avx2)) return c.ill(s, insn.rawWord());
        }
    }
    const nlanes32: usize = if (is_256) 8 else 4;
    const nlanes64: usize = if (is_256) 4 else 2;
    const nbytes: usize = if (is_256) 32 else 16;

    switch (insn.map) {
        .of => switch (insn.op) {
            0x10, 0x11, 0x28, 0x29, 0x6f, 0x7f => {
                const is_store = insn.op == 0x11 or insn.op == 0x29 or insn.op == 0x7f;
                const aligned = insn.op == 0x28 or insn.op == 0x29 or (insn.op == 0x6f and pp == 1) or (insn.op == 0x7f and pp == 1);
                if ((pp == 2 or pp == 3) and (insn.op == 0x10 or insn.op == 0x11)) {
                    const va_reg = c.getYmm(r, vvvv);
                    if (is_store) {
                        const v = c.getYmm(r, dst);
                        if (insn.isReg()) {
                            var out = if (is_vex) va_reg else c.getYmm(r, insn.rmField());
                            if (pp == 2) {
                                out[0] = (out[0] & ~@as(u64, 0xffff_ffff)) | (v[0] & 0xffff_ffff);
                                if (is_vex) out[0] = (va_reg[0] & ~@as(u64, 0xffff_ffff)) | (v[0] & 0xffff_ffff);
                            } else {
                                out[0] = v[0];
                            }
                            writeVec(r, insn.rmField(), is_vex, 0, out);
                        } else {
                            const va = try d.effectiveAddress(s, insn, next_rip);
                            if (pp == 2) try c.writeMem(s, u32, va, @truncate(v[0])) else try c.writeMem(s, u64, va, v[0]);
                        }
                    } else {
                        var out: [4]u64 = if (is_vex) .{ va_reg[0], va_reg[1], 0, 0 } else c.getYmm(r, dst);
                        if (insn.isReg()) {
                            const src = c.getYmm(r, insn.rmField());
                            if (pp == 2) out[0] = (out[0] & ~@as(u64, 0xffff_ffff)) | (src[0] & 0xffff_ffff) else out[0] = src[0];
                        } else {
                            const va = try d.effectiveAddress(s, insn, next_rip);
                            if (pp == 2) out = .{ try c.readMem(s, u32, va), 0, 0, 0 } else out = .{ try c.readMem(s, u64, va), 0, 0, 0 };
                        }
                        writeVec(r, dst, is_vex, 0, out);
                    }
                    return .next;
                }
                if (is_store) {
                    const v = c.getYmm(r, dst);
                    if (insn.isReg()) {
                        writeVec(r, insn.rmField(), is_vex, l, v);
                    } else {
                        const va = try d.effectiveAddress(s, insn, next_rip);
                        if (aligned and ((va & (if (is_256) @as(u64, 31) else @as(u64, 15))) != 0)) return c.gpf(s);
                        if (is_256) {
                            try c.writeMem256(s, va, v);
                        } else if (aligned) {
                            try c.writeMem128Atomic(s, va, .{ v[0], v[1] });
                        } else {
                            try c.writeMem128(s, va, .{ v[0], v[1] });
                        }
                    }
                } else {
                    if (!insn.isReg() and aligned) {
                        const va = try d.effectiveAddress(s, insn, next_rip);
                        if ((va & (if (is_256) @as(u64, 31) else @as(u64, 15))) != 0) return c.gpf(s);
                        if (!is_256) {
                            const x = try c.readMem128Atomic(s, va);
                            writeVec(r, dst, is_vex, l, .{ x[0], x[1], 0, 0 });
                            return .next;
                        }
                    }
                    const v = try readVecRm(s, insn, next_rip, is_256);
                    writeVec(r, dst, is_vex, l, v);
                }
                return .next;
            },
            0x12, 0x13, 0x16, 0x17 => {
                if (!is_vex and !c.has(s, .sse3) and ((insn.op == 0x12 and pp >= 2) or (insn.op == 0x16 and pp == 2))) return c.ill(s, insn.rawWord());
                const va_reg = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
                if (insn.op == 0x13 or insn.op == 0x17) {
                    if (insn.isReg()) return c.ill(s, insn.rawWord());
                    const v = c.getYmm(r, dst);
                    const va = try d.effectiveAddress(s, insn, next_rip);
                    try c.writeMem(s, u64, va, if (insn.op == 0x13) v[0] else v[1]);
                } else if (insn.op == 0x12) {
                    if (pp == 3) {
                        const v = try readVecBytes(s, insn, next_rip, if (is_256) 32 else 8);
                        writeVec(r, dst, is_vex, l, .{ v[0], v[0], v[2], v[2] });
                    } else if (pp == 2) {
                        const v = try readVecRm(s, insn, next_rip, is_256);
                        var out: [4]u64 = .{ 0, 0, 0, 0 };
                        for (0..nlanes32 / 2) |i| {
                            const val = getLane32(v, i * 2);
                            setLane32(&out, i * 2, val);
                            setLane32(&out, i * 2 + 1, val);
                        }
                        writeVec(r, dst, is_vex, l, out);
                    } else {
                        var out = va_reg;
                        if (insn.isReg()) {
                            out[0] = c.getYmm(r, insn.rmField())[1];
                        } else {
                            out[0] = try c.readMem(s, u64, try d.effectiveAddress(s, insn, next_rip));
                        }
                        writeVec(r, dst, is_vex, 0, out);
                    }
                } else {
                    if (pp == 2) {
                        const v = try readVecRm(s, insn, next_rip, is_256);
                        var out: [4]u64 = .{ 0, 0, 0, 0 };
                        for (0..nlanes32 / 2) |i| {
                            const val = getLane32(v, i * 2 + 1);
                            setLane32(&out, i * 2, val);
                            setLane32(&out, i * 2 + 1, val);
                        }
                        writeVec(r, dst, is_vex, l, out);
                    } else {
                        var out = va_reg;
                        if (insn.isReg()) {
                            out[1] = c.getYmm(r, insn.rmField())[0];
                        } else {
                            out[1] = try c.readMem(s, u64, try d.effectiveAddress(s, insn, next_rip));
                        }
                        writeVec(r, dst, is_vex, 0, out);
                    }
                }
                return .next;
            },
            0x14, 0x15 => {
                const a = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
                const b = try readVecRm(s, insn, next_rip, is_256);
                var out: [4]u64 = .{ 0, 0, 0, 0 };
                const hi_off: usize = if (insn.op == 0x15) 1 else 0;
                if (pp == 1) {
                    if (is_256) {
                        out[0] = a[hi_off];
                        out[1] = b[hi_off];
                        out[2] = a[2 + hi_off];
                        out[3] = b[2 + hi_off];
                    } else {
                        out[0] = a[hi_off];
                        out[1] = b[hi_off];
                    }
                } else {
                    const base_l = hi_off * 2;
                    for (0..(if (is_256) @as(usize, 2) else @as(usize, 1))) |lane128| {
                        const sbase = lane128 * 4 + base_l;
                        const dbase = lane128 * 4;
                        setLane32(&out, dbase, getLane32(a, sbase));
                        setLane32(&out, dbase + 1, getLane32(b, sbase));
                        setLane32(&out, dbase + 2, getLane32(a, sbase + 1));
                        setLane32(&out, dbase + 3, getLane32(b, sbase + 1));
                    }
                }
                writeVec(r, dst, is_vex, l, out);
                return .next;
            },
            0x2a => {
                const va_reg = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
                var out = va_reg;
                if (pp == 2 or pp == 3) {
                    const sz: u8 = if (insn.rexW()) 64 else 32;
                    const iv: i64 = @bitCast(if (sz == 32)
                        @as(u64, @bitCast(@as(i64, @as(i32, @bitCast(@as(u32, @truncate(try alu.readRm(s, insn, next_rip, 32))))))))
                    else
                        try alu.readRm(s, insn, next_rip, 64));
                    const neg = iv < 0;
                    const mag: u64 = if (neg) 0 -% @as(u64, @bitCast(iv)) else @bitCast(iv);
                    var fl: u32 = 0;
                    const rm = so.mxcsrRm(r.mxcsr);
                    if (pp == 2) {
                        setLane32(&out, 0, c.fpu.F32.fromInt(neg, mag, rm, &fl));
                    } else {
                        out[0] = c.fpu.F64.fromInt(neg, mag, rm, &fl);
                    }
                    so.mergeMxcsr(r, fl);
                    writeVec(r, dst, is_vex, 0, out);
                } else {
                    const mm = if (insn.isReg()) x87.getMm(r, @truncate(insn.rmField() & 7)) else try c.readMem(s, u64, try d.effectiveAddress(s, insn, next_rip));
                    var fl: u32 = 0;
                    const rm = so.mxcsrRm(r.mxcsr);
                    if (pp == 0) {
                        const v0: i32 = @bitCast(@as(u32, @truncate(mm)));
                        const v1: i32 = @bitCast(@as(u32, @truncate(mm >> 32)));
                        setLane32(&out, 0, c.fpu.F32.fromInt(v0 < 0, if (v0 < 0) 0 -% @as(u64, @bitCast(@as(i64, v0))) else @intCast(v0), rm, &fl));
                        setLane32(&out, 1, c.fpu.F32.fromInt(v1 < 0, if (v1 < 0) 0 -% @as(u64, @bitCast(@as(i64, v1))) else @intCast(v1), rm, &fl));
                    } else {
                        const v0: i32 = @bitCast(@as(u32, @truncate(mm)));
                        const v1: i32 = @bitCast(@as(u32, @truncate(mm >> 32)));
                        out[0] = c.fpu.F64.fromInt(v0 < 0, if (v0 < 0) 0 -% @as(u64, @bitCast(@as(i64, v0))) else @intCast(v0), rm, &fl);
                        out[1] = c.fpu.F64.fromInt(v1 < 0, if (v1 < 0) 0 -% @as(u64, @bitCast(@as(i64, v1))) else @intCast(v1), rm, &fl);
                    }
                    so.mergeMxcsr(r, fl);
                    writeVec(r, dst, is_vex, 0, out);
                }
                return .next;
            },
            0x2b => {
                if (insn.isReg()) return c.ill(s, insn.rawWord());
                const v = c.getYmm(r, dst);
                const va = try d.effectiveAddress(s, insn, next_rip);
                if ((va & (if (is_256) @as(u64, 31) else 15)) != 0) return c.gpf(s);
                if (is_256) try c.writeMem256(s, va, v) else try c.writeMem128(s, va, .{ v[0], v[1] });
                return .next;
            },
            0x2c, 0x2d => {
                const trunc = insn.op == 0x2c;
                const rm = if (trunc) c.fpu.RTZ else so.mxcsrRm(r.mxcsr);
                const sz: u8 = if (insn.rexW()) 64 else 32;
                if (pp == 2) {
                    const a = try readScalar32(s, insn, next_rip);
                    const res = if (sz == 32) so.f32ToInt(r, a, rm, 32) else so.f32ToInt(r, a, rm, 64);
                    c.setGpr(r, dst, sz, true, res);
                } else if (pp == 3) {
                    const a = try readScalar64(s, insn, next_rip);
                    const res = if (sz == 32) so.f64ToInt(r, a, rm, 32) else so.f64ToInt(r, a, rm, 64);
                    c.setGpr(r, dst, sz, true, res);
                } else {
                    const src = try readVecRm(s, insn, next_rip, false);
                    const r0: u32 = @truncate(if (pp == 0) so.f32ToInt(r, getLane32(src, 0), rm, 32) else so.f64ToInt(r, src[0], rm, 32));
                    const r1: u32 = @truncate(if (pp == 0) so.f32ToInt(r, getLane32(src, 1), rm, 32) else so.f64ToInt(r, src[1], rm, 32));
                    x87.setMm(r, @truncate(dst & 7), @as(u64, r0) | (@as(u64, r1) << 32));
                }
                return .next;
            },
            0x2e, 0x2f => {
                const sig = insn.op == 0x2f;
                var unord = false;
                var lt = false;
                var eq = false;
                if (pp == 0) {
                    const a = getLane32(c.getYmm(r, dst), 0);
                    const b = try readScalar32(s, insn, next_rip);
                    if (c.fpu.F32.isNan(a) or c.fpu.F32.isNan(b)) {
                        unord = true;
                        if (sig or c.fpu.F32.isSnan(a) or c.fpu.F32.isSnan(b)) r.mxcsr |= 1;
                    } else {
                        const fa: f32 = @bitCast(so.input32(r, a));
                        const fb: f32 = @bitCast(so.input32(r, b));
                        eq = fa == fb;
                        lt = fa < fb;
                    }
                } else {
                    const a = c.getYmm(r, dst)[0];
                    const b = try readScalar64(s, insn, next_rip);
                    if (c.fpu.F64.isNan(a) or c.fpu.F64.isNan(b)) {
                        unord = true;
                        if (sig or c.fpu.F64.isSnan(a) or c.fpu.F64.isSnan(b)) r.mxcsr |= 1;
                    } else {
                        const fa: f64 = @bitCast(so.input64(r, a));
                        const fb: f64 = @bitCast(so.input64(r, b));
                        eq = fa == fb;
                        lt = fa < fb;
                    }
                }
                var f = r.rflags & ~(c.ZF | c.PF | c.CF | c.OF | c.SF | c.AF);
                if (unord) f |= (c.ZF | c.PF | c.CF) else if (eq) f |= c.ZF else if (lt) f |= c.CF;
                r.rflags = f;
                return .next;
            },
            0x50 => {
                if (!insn.isReg()) return c.ill(s, insn.rawWord());
                const v = c.getYmm(r, insn.rmField());
                var mask: u32 = 0;
                if (pp == 1) {
                    for (0..nlanes64) |i| {
                        if ((v[i] >> 63) != 0) mask |= @as(u32, 1) << @intCast(i);
                    }
                } else {
                    for (0..nlanes32) |i| {
                        if ((getLane32(v, i) >> 31) != 0) mask |= @as(u32, 1) << @intCast(i);
                    }
                }
                c.setGpr(r, dst, 32, true, mask);
                return .next;
            },
            0x51 => {
                const src = try readFpRm(s, insn, next_rip, is_256, pp);
                var out: [4]u64 = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
                switch (pp) {
                    0 => for (0..nlanes32) |i| setLane32(&out, i, so.f32Sqrt(r, getLane32(src, i))),
                    1 => for (0..nlanes64) |i| {
                        out[i] = so.f64Sqrt(r, src[i]);
                    },
                    2 => setLane32(&out, 0, so.f32Sqrt(r, getLane32(src, 0))),
                    3 => out[0] = so.f64Sqrt(r, src[0]),
                }
                writeVec(r, dst, is_vex, l, out);
                return .next;
            },
            0x52, 0x53 => {
                const is_rcp = insn.op == 0x53;
                const src = try readFpRm(s, insn, next_rip, is_256, pp);
                var out: [4]u64 = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
                const approx = so.approx;
                if (pp == 2) {
                    setLane32(&out, 0, approx(getLane32(src, 0), is_rcp));
                } else if (pp == 0) {
                    for (0..nlanes32) |i| setLane32(&out, i, approx(getLane32(src, i), is_rcp));
                } else return c.ill(s, insn.rawWord());
                writeVec(r, dst, is_vex, l, out);
                return .next;
            },
            0x54, 0x55, 0x56, 0x57 => {
                const a = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
                const b = try readVecRm(s, insn, next_rip, is_256);
                var out: [4]u64 = .{ 0, 0, 0, 0 };
                for (0..nlanes64) |i| {
                    out[i] = switch (insn.op) {
                        0x54 => a[i] & b[i],
                        0x55 => (~a[i]) & b[i],
                        0x56 => a[i] | b[i],
                        0x57 => a[i] ^ b[i],
                        else => unreachable,
                    };
                }
                writeVec(r, dst, is_vex, l, out);
                return .next;
            },
            0x58, 0x59, 0x5c, 0x5e => {
                const a = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
                const b = try readFpRm(s, insn, next_rip, is_256, pp);
                var out = a;
                const opk = switch (insn.op) {
                    0x58 => @as(u2, 0),
                    0x5c => @as(u2, 1),
                    0x59 => @as(u2, 2),
                    else => @as(u2, 3),
                };
                switch (pp) {
                    0 => for (0..nlanes32) |i| {
                        const x = getLane32(a, i);
                        const y = getLane32(b, i);
                        const rv = switch (opk) {
                            0 => so.f32Op(r, x, y, .add),
                            1 => so.f32Op(r, x, y, .sub),
                            2 => so.f32Op(r, x, y, .mul),
                            3 => so.f32Op(r, x, y, .div),
                        };
                        setLane32(&out, i, rv);
                    },
                    1 => for (0..nlanes64) |i| {
                        out[i] = switch (opk) {
                            0 => so.f64Op(r, a[i], b[i], .add),
                            1 => so.f64Op(r, a[i], b[i], .sub),
                            2 => so.f64Op(r, a[i], b[i], .mul),
                            3 => so.f64Op(r, a[i], b[i], .div),
                        };
                    },
                    2 => {
                        const x = getLane32(a, 0);
                        const y = getLane32(b, 0);
                        const rv = switch (opk) {
                            0 => so.f32Op(r, x, y, .add),
                            1 => so.f32Op(r, x, y, .sub),
                            2 => so.f32Op(r, x, y, .mul),
                            3 => so.f32Op(r, x, y, .div),
                        };
                        setLane32(&out, 0, rv);
                    },
                    3 => out[0] = switch (opk) {
                        0 => so.f64Op(r, a[0], b[0], .add),
                        1 => so.f64Op(r, a[0], b[0], .sub),
                        2 => so.f64Op(r, a[0], b[0], .mul),
                        3 => so.f64Op(r, a[0], b[0], .div),
                    },
                }
                writeVec(r, dst, is_vex, l, out);
                return .next;
            },
            0x5a => {
                const src = try readVecBytes(s, insn, next_rip, if (pp == 0) (if (is_256) @as(u8, 16) else 8) else if (pp == 2) 4 else if (pp == 3) 8 else if (is_256) 32 else 16);
                var out: [4]u64 = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
                var fl: u32 = 0;
                const rm = so.mxcsrRm(r.mxcsr);
                switch (pp) {
                    0 => {
                        for (0..nlanes64) |i| {
                            const s32 = getLane32(src, i);
                            out[i] = c.fpu.F64.fromOther(u32, s32, rm, &fl);
                        }
                    },
                    1 => {
                        if (is_256) {
                            out = .{ 0, 0, 0, 0 };
                            for (0..4) |i| setLane32(&out, i, c.fpu.F32.fromOther(u64, src[i], rm, &fl));
                            writeVec(r, dst, true, 0, out);
                            so.mergeMxcsr(r, fl);
                            return .next;
                        } else {
                            out = .{ 0, 0, 0, 0 };
                            for (0..2) |i| setLane32(&out, i, c.fpu.F32.fromOther(u64, src[i], rm, &fl));
                        }
                    },
                    2 => {
                        out[0] = c.fpu.F64.fromOther(u32, getLane32(src, 0), rm, &fl);
                    },
                    3 => {
                        setLane32(&out, 0, c.fpu.F32.fromOther(u64, src[0], rm, &fl));
                    },
                }
                so.mergeMxcsr(r, fl);
                writeVec(r, dst, is_vex, l, out);
                return .next;
            },
            0x5b => {
                const src = try readVecRm(s, insn, next_rip, is_256);
                var out: [4]u64 = .{ 0, 0, 0, 0 };
                var fl: u32 = 0;
                const rm = if (pp == 2) c.fpu.RTZ else so.mxcsrRm(r.mxcsr);
                if (pp == 0) {
                    for (0..nlanes32) |i| {
                        const x: i32 = @bitCast(getLane32(src, i));
                        const mag: u64 = if (x < 0) 0 -% @as(u64, @bitCast(@as(i64, x))) else @intCast(x);
                        setLane32(&out, i, c.fpu.F32.fromInt(x < 0, mag, rm, &fl));
                    }
                    so.mergeMxcsr(r, fl);
                } else {
                    for (0..nlanes32) |i| {
                        setLane32(&out, i, @truncate(so.f32ToInt(r, getLane32(src, i), rm, 32)));
                    }
                }
                writeVec(r, dst, is_vex, l, out);
                return .next;
            },
            0xe6 => {
                const src = try readVecBytes(s, insn, next_rip, if (pp == 2) (if (is_256) @as(u8, 16) else 8) else if (is_256) 32 else 16);
                var out: [4]u64 = @splat(0);
                if (pp == 2) {
                    var fl: u32 = 0;
                    for (0..nlanes64) |i| {
                        const x: i32 = @bitCast(getLane32(src, i));
                        const mag: u64 = if (x < 0) 0 -% @as(u64, @bitCast(@as(i64, x))) else @intCast(x);
                        out[i] = c.fpu.F64.fromInt(x < 0, mag, so.mxcsrRm(r.mxcsr), &fl);
                    }
                    so.mergeMxcsr(r, fl);
                    writeVec(r, dst, is_vex, l, out);
                } else if (pp == 1 or pp == 3) {
                    const rm = if (pp == 1) c.fpu.RTZ else so.mxcsrRm(r.mxcsr);
                    for (0..nlanes64) |i| setLane32(&out, i, @truncate(so.f64ToInt(r, src[i], rm, 32)));
                    writeVec(r, dst, is_vex, 0, out);
                } else return c.ill(s, insn.rawWord());
                return .next;
            },
            0xe7 => {
                if (insn.isReg() or pp != 1) return c.ill(s, insn.rawWord());
                const va = try d.effectiveAddress(s, insn, next_rip);
                if ((va & (if (is_256) @as(u64, 31) else 15)) != 0) return c.gpf(s);
                const v = c.getYmm(r, dst);
                if (is_256) try c.writeMem256(s, va, v) else try c.writeMem128(s, va, .{ v[0], v[1] });
                return .next;
            },
            0x5d, 0x5f => {
                const is_max = insn.op == 0x5f;
                const a = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
                const b = try readFpRm(s, insn, next_rip, is_256, pp);
                var out = a;
                switch (pp) {
                    0 => for (0..nlanes32) |i| setLane32(&out, i, so.f32MinMax(r, getLane32(a, i), getLane32(b, i), is_max)),
                    1 => for (0..nlanes64) |i| {
                        out[i] = so.f64MinMax(r, a[i], b[i], is_max);
                    },
                    2 => setLane32(&out, 0, so.f32MinMax(r, getLane32(a, 0), getLane32(b, 0), is_max)),
                    3 => out[0] = so.f64MinMax(r, a[0], b[0], is_max),
                }
                writeVec(r, dst, is_vex, l, out);
                return .next;
            },
            0xc2 => {
                const a = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
                const b = try readFpRm(s, insn, next_rip, is_256, pp);
                const pred: u5 = @truncate(insn.imm & (if (is_vex) @as(u64, 31) else @as(u64, 7)));
                var out = a;
                switch (pp) {
                    0 => for (0..nlanes32) |i| setLane32(&out, i, if (so.f32Cmp(r, getLane32(a, i), getLane32(b, i), pred)) 0xffff_ffff else 0),
                    1 => for (0..nlanes64) |i| {
                        out[i] = if (so.f64Cmp(r, a[i], b[i], pred)) 0xffff_ffff_ffff_ffff else 0;
                    },
                    2 => setLane32(&out, 0, if (so.f32Cmp(r, getLane32(a, 0), getLane32(b, 0), pred)) 0xffff_ffff else 0),
                    3 => out[0] = if (so.f64Cmp(r, a[0], b[0], pred)) 0xffff_ffff_ffff_ffff else 0,
                }
                writeVec(r, dst, is_vex, l, out);
                return .next;
            },
            0xc4 => {
                const a = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
                const val: u16 = @truncate(try alu.readRm(s, insn, next_rip, if (insn.isReg()) 32 else 16));
                var out = a;
                setLane16(&out, @truncate(insn.imm & 7), val);
                writeVec(r, dst, is_vex, 0, out);
                return .next;
            },
            0xc5 => {
                if (!insn.isReg()) return c.ill(s, insn.rawWord());
                const src = c.getYmm(r, insn.rmField());
                const val = getLane16(src, @truncate(insn.imm & 7));
                c.setGpr(r, dst, if (insn.rexW()) 64 else 32, true, val);
                return .next;
            },
            0xc6 => {
                const a = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
                const b = try readVecRm(s, insn, next_rip, is_256);
                const imm: u8 = @truncate(insn.imm);
                var out: [4]u64 = .{ 0, 0, 0, 0 };
                if (pp == 1) {
                    if (is_256) {
                        out[0] = a[imm & 1];
                        out[1] = b[(imm >> 1) & 1];
                        out[2] = a[2 + ((imm >> 2) & 1)];
                        out[3] = b[2 + ((imm >> 3) & 1)];
                    } else {
                        out[0] = a[imm & 1];
                        out[1] = b[(imm >> 1) & 1];
                    }
                } else {
                    for (0..(if (is_256) @as(usize, 2) else @as(usize, 1))) |l128| {
                        const base = l128 * 4;
                        setLane32(&out, base, getLane32(a, base + (imm & 3)));
                        setLane32(&out, base + 1, getLane32(a, base + ((imm >> 2) & 3)));
                        setLane32(&out, base + 2, getLane32(b, base + ((imm >> 4) & 3)));
                        setLane32(&out, base + 3, getLane32(b, base + ((imm >> 6) & 3)));
                    }
                }
                writeVec(r, dst, is_vex, l, out);
                return .next;
            },
            0xd0 => {
                if (!is_vex and !c.has(s, .sse3)) return c.ill(s, insn.rawWord());
                const a = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
                const b = try readVecRm(s, insn, next_rip, is_256);
                var out: [4]u64 = .{ 0, 0, 0, 0 };
                if (pp == 1) {
                    for (0..nlanes64) |i| {
                        out[i] = if ((i & 1) == 0) so.f64Op(r, a[i], b[i], .sub) else so.f64Op(r, a[i], b[i], .add);
                    }
                } else if (pp == 3) {
                    for (0..nlanes32) |i| {
                        const rv = if ((i & 1) == 0) so.f32Op(r, getLane32(a, i), getLane32(b, i), .sub) else so.f32Op(r, getLane32(a, i), getLane32(b, i), .add);
                        setLane32(&out, i, rv);
                    }
                } else return c.ill(s, insn.rawWord());
                writeVec(r, dst, is_vex, l, out);
                return .next;
            },
            0x7c, 0x7d => {
                if (!is_vex and !c.has(s, .sse3)) return c.ill(s, insn.rawWord());
                const is_sub = insn.op == 0x7d;
                const a = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
                const b = try readVecRm(s, insn, next_rip, is_256);
                var out: [4]u64 = .{ 0, 0, 0, 0 };
                if (pp == 1) {
                    for (0..(if (is_256) @as(usize, 2) else @as(usize, 1))) |l128| {
                        const base = l128 * 2;
                        out[base] = if (is_sub) so.f64Op(r, a[base], a[base + 1], .sub) else so.f64Op(r, a[base], a[base + 1], .add);
                        out[base + 1] = if (is_sub) so.f64Op(r, b[base], b[base + 1], .sub) else so.f64Op(r, b[base], b[base + 1], .add);
                    }
                } else if (pp == 3) {
                    for (0..(if (is_256) @as(usize, 2) else @as(usize, 1))) |l128| {
                        const base = l128 * 4;
                        setLane32(&out, base, if (is_sub) so.f32Op(r, getLane32(a, base), getLane32(a, base + 1), .sub) else so.f32Op(r, getLane32(a, base), getLane32(a, base + 1), .add));
                        setLane32(&out, base + 1, if (is_sub) so.f32Op(r, getLane32(a, base + 2), getLane32(a, base + 3), .sub) else so.f32Op(r, getLane32(a, base + 2), getLane32(a, base + 3), .add));
                        setLane32(&out, base + 2, if (is_sub) so.f32Op(r, getLane32(b, base), getLane32(b, base + 1), .sub) else so.f32Op(r, getLane32(b, base), getLane32(b, base + 1), .add));
                        setLane32(&out, base + 3, if (is_sub) so.f32Op(r, getLane32(b, base + 2), getLane32(b, base + 3), .sub) else so.f32Op(r, getLane32(b, base + 2), getLane32(b, base + 3), .add));
                    }
                } else return c.ill(s, insn.rawWord());
                writeVec(r, dst, is_vex, l, out);
                return .next;
            },
            0x6e => {
                const sz: u8 = if (insn.rexW()) 64 else 32;
                const v = try alu.readRm(s, insn, next_rip, sz);
                writeVec(r, dst, is_vex, 0, .{ v, 0, 0, 0 });
                return .next;
            },
            0x7e => {
                if (pp == 2) {
                    const v = try readScalar64(s, insn, next_rip);
                    writeVec(r, dst, is_vex, 0, .{ v, 0, 0, 0 });
                } else {
                    const v = c.getYmm(r, dst)[0];
                    const sz: u8 = if (insn.rexW()) 64 else 32;
                    try alu.writeRm(s, insn, next_rip, sz, v);
                }
                return .next;
            },
            0xd6 => {
                if (pp == 1) {
                    const v = c.getYmm(r, dst)[0];
                    if (insn.isReg()) writeVec(r, insn.rmField(), is_vex, 0, .{ v, 0, 0, 0 }) else try c.writeMem(s, u64, try d.effectiveAddress(s, insn, next_rip), v);
                } else if (pp == 2) {
                    if (!insn.isReg()) return c.ill(s, insn.rawWord());
                    const v = x87.getMm(r, @truncate(insn.rmField() & 7));
                    writeVec(r, dst, false, 0, .{ v, 0, 0, 0 });
                } else if (pp == 3) {
                    if (!insn.isReg()) return c.ill(s, insn.rawWord());
                    x87.setMm(r, @truncate(dst & 7), c.getYmm(r, insn.rmField())[0]);
                } else return c.ill(s, insn.rawWord());
                return .next;
            },
            0x70 => {
                const src = try readVecRm(s, insn, next_rip, is_256);
                const imm: u8 = @truncate(insn.imm);
                var out: [4]u64 = .{ 0, 0, 0, 0 };
                for (0..(if (is_256) @as(usize, 2) else @as(usize, 1))) |l128| {
                    if (pp == 1) {
                        const base = l128 * 4;
                        for (0..4) |i| setLane32(&out, base + i, getLane32(src, base + ((imm >> @intCast(i * 2)) & 3)));
                    } else if (pp == 3) {
                        const base = l128 * 8;
                        for (0..4) |i| setLane16(&out, base + i, getLane16(src, base + ((imm >> @intCast(i * 2)) & 3)));
                        for (4..8) |i| setLane16(&out, base + i, getLane16(src, base + i));
                    } else if (pp == 2) {
                        const base = l128 * 8;
                        for (0..4) |i| setLane16(&out, base + i, getLane16(src, base + i));
                        for (4..8) |i| setLane16(&out, base + i, getLane16(src, base + 4 + ((imm >> @intCast((i - 4) * 2)) & 3)));
                    } else return c.ill(s, insn.rawWord());
                }
                writeVec(r, dst, is_vex, l, out);
                return .next;
            },
            0x71, 0x72, 0x73 => {
                const sub: u3 = @truncate((insn.modrm >> 3) & 7);
                const src = try readVecRm(s, insn, next_rip, is_256);
                const sh_imm: u8 = @truncate(insn.imm);
                const target = if (is_vex) vvvv else insn.rmField();
                var out: [4]u64 = .{ 0, 0, 0, 0 };
                if (insn.op == 0x71 and (sub == 2 or sub == 4 or sub == 6)) {
                    for (0..nbytes / 2) |i| {
                        const x = getLane16(src, i);
                        const rv: u16 = switch (sub) {
                            2 => if (sh_imm >= 16) 0 else x >> @as(u4, @intCast(sh_imm)),
                            4 => if (sh_imm >= 16) (@as(u16, @bitCast(@as(i16, @bitCast(x)) >> 15))) else @bitCast(@as(i16, @bitCast(x)) >> @as(u4, @intCast(sh_imm))),
                            else => if (sh_imm >= 16) 0 else x << @as(u4, @intCast(sh_imm)),
                        };
                        setLane16(&out, i, rv);
                    }
                } else if (insn.op == 0x72 and (sub == 2 or sub == 4 or sub == 6)) {
                    for (0..nlanes32) |i| {
                        const x = getLane32(src, i);
                        const rv: u32 = switch (sub) {
                            2 => if (sh_imm >= 32) 0 else x >> @as(u5, @intCast(sh_imm)),
                            4 => if (sh_imm >= 32) (@as(u32, @bitCast(@as(i32, @bitCast(x)) >> 31))) else @bitCast(@as(i32, @bitCast(x)) >> @as(u5, @intCast(sh_imm))),
                            else => if (sh_imm >= 32) 0 else x << @as(u5, @intCast(sh_imm)),
                        };
                        setLane32(&out, i, rv);
                    }
                } else if (insn.op == 0x73) {
                    if (sub == 3 or sub == 7) {
                        const byte_sh: usize = @min(@as(usize, sh_imm), 16);
                        for (0..(if (is_256) @as(usize, 2) else @as(usize, 1))) |l128| {
                            const base = l128 * 16;
                            for (0..16) |i| {
                                const b: u8 = if (sub == 3) (if (i + byte_sh < 16) getLane8(src, base + i + byte_sh) else 0) else (if (i >= byte_sh) getLane8(src, base + i - byte_sh) else 0);
                                setLane8(&out, base + i, b);
                            }
                        }
                    } else if (sub == 2 or sub == 6) {
                        for (0..nlanes64) |i| out[i] = if (sh_imm >= 64) 0 else if (sub == 2) src[i] >> @as(u6, @intCast(sh_imm)) else src[i] << @as(u6, @intCast(sh_imm));
                    } else return c.ill(s, insn.rawWord());
                } else return c.ill(s, insn.rawWord());
                writeVec(r, target, is_vex, l, out);
                return .next;
            },
            0xd7 => {
                if (!insn.isReg()) return c.ill(s, insn.rawWord());
                const src = c.getYmm(r, insn.rmField());
                var mask: u32 = 0;
                for (0..nbytes) |i| {
                    if ((getLane8(src, i) & 0x80) != 0) mask |= @as(u32, 1) << @intCast(i);
                }
                c.setGpr(r, dst, 32, true, mask);
                return .next;
            },
            0xf0 => {
                if (!is_vex and !c.has(s, .sse3)) return c.ill(s, insn.rawWord());
                if (insn.isReg()) return c.ill(s, insn.rawWord());
                const v = try readVecRm(s, insn, next_rip, is_256);
                writeVec(r, dst, is_vex, l, v);
                return .next;
            },
            0xf7 => {
                if (!insn.isReg()) return c.ill(s, insn.rawWord());
                const a = c.getYmm(r, dst);
                const b = c.getYmm(r, insn.rmField());
                const va = c.segmentAddress(s, d.dataSegment(insn), c.getAddrReg(r, c.RDI, insn.addr_size));
                var mask: u32 = 0;
                for (0..16) |i| mask |= @as(u32, getLane8(b, i) >> 7) << @intCast(i);
                try maskStoreCheck(s, va, mask);
                for (0..16) |i| {
                    if ((getLane8(b, i) & 0x80) != 0) try c.writeMem(s, u8, va +% i, getLane8(a, i));
                }
                return .next;
            },
            else => {
                const a = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
                const b = try readVecRm(s, insn, next_rip, is_256);
                const out = execIntAluVec(insn.op, a, b, nbytes) orelse return c.ill(s, insn.rawWord());
                writeVec(r, dst, is_vex, l, out);
                return .next;
            },
        },
        .of38 => return execOf38(s, insn, next_rip, is_vex, l, pp, vvvv, w),
        .of3a => return execOf3a(s, insn, next_rip, is_vex, l, pp, vvvv, w),
        .one => return c.ill(s, insn.rawWord()),
    }
}

fn execOf38(s: c.St, insn: d.Insn, next_rip: u64, is_vex: bool, l: u1, pp: u2, vvvv: u4, w: bool) c.Error!c.Exit {
    const r = s.r;
    const dst = insn.regField();
    const is_256 = is_vex and l == 1;
    const nlanes32: usize = if (is_256) 8 else 4;
    const nlanes64: usize = if (is_256) 4 else 2;
    const nbytes: usize = if (is_256) 32 else 16;

    if (insn.op >= 0x90 and insn.op <= 0x93) {
        if (!is_vex or !c.has(s, .avx2)) return c.ill(s, insn.rawWord());
        return execGather(s, insn, next_rip, is_256, vvvv, w);
    }
    if (insn.op >= 0x96 and insn.op <= 0xbf and (insn.op & 0x0f) >= 0x06) {
        if (!is_vex or !c.has(s, .fma)) return c.ill(s, insn.rawWord());
        return execFma(s, insn, next_rip, is_256, l, vvvv, w);
    }

    switch (insn.op) {
        0x0e, 0x0f => {
            if (!is_vex or pp != 1 or vvvv != 0 or w) return c.ill(s, insn.rawWord());
            const a = c.getYmm(r, dst);
            const b = try readVecRm(s, insn, next_rip, is_256);
            // VTEST uses only each FP element's sign bit; PTEST tests all bits.
            const mask: u64 = if (insn.op == 0x0e) 0x8000_0000_8000_0000 else 0x8000_0000_0000_0000;
            var and_bits: u64 = 0;
            var andn_bits: u64 = 0;
            for (0..nlanes64) |i| {
                and_bits |= a[i] & b[i] & mask;
                andn_bits |= ~a[i] & b[i] & mask;
            }
            r.rflags = (r.rflags & ~(c.ZF | c.CF | c.OF | c.SF | c.AF | c.PF)) |
                (if (and_bits == 0) c.ZF else @as(u64, 0)) |
                (if (andn_bits == 0) c.CF else @as(u64, 0));
            return .next;
        },
        0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0a, 0x0b, 0x1c, 0x1d, 0x1e => {
            if (!is_vex and !c.has(s, .ssse3)) return c.ill(s, insn.rawWord());
            const a = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
            const b = try readVecRm(s, insn, next_rip, is_256);
            const out = execSsse3(insn.op, a, b, nbytes).?;
            writeVec(r, dst, is_vex, l, out);
            return .next;
        },
        0x10, 0x14, 0x15 => {
            if (!is_vex and !c.has(s, .sse4_1)) return c.ill(s, insn.rawWord());
            const a = c.getYmm(r, dst);
            const b = try readVecRm(s, insn, next_rip, is_256);
            const m = c.getYmm(r, 0);
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            if (insn.op == 0x10) {
                for (0..nbytes) |i| setLane8(&out, i, if ((getLane8(m, i) & 0x80) != 0) getLane8(b, i) else getLane8(a, i));
            } else if (insn.op == 0x14) {
                for (0..nlanes32) |i| setLane32(&out, i, if ((getLane32(m, i) & 0x8000_0000) != 0) getLane32(b, i) else getLane32(a, i));
            } else {
                for (0..nlanes64) |i| out[i] = if ((m[i] & 0x8000_0000_0000_0000) != 0) b[i] else a[i];
            }
            writeVec(r, dst, is_vex, l, out);
            return .next;
        },
        0x13 => {
            if (!is_vex or !c.has(s, .f16c)) return c.ill(s, insn.rawWord());
            var src: [4]u64 = .{ 0, 0, 0, 0 };
            if (insn.isReg()) {
                src = c.getYmm(r, insn.rmField());
            } else {
                const va = try d.effectiveAddress(s, insn, next_rip);
                if (is_256) {
                    const x = try c.readMem128(s, va);
                    src = .{ x[0], x[1], 0, 0 };
                } else {
                    src = .{ try c.readMemNoAlign(s, u64, va), 0, 0, 0 };
                }
            }
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            for (0..nlanes32) |i| setLane32(&out, i, so.f16ToF32(r, getLane16(src, i)));
            writeVec(r, dst, true, l, out);
            return .next;
        },
        0x16, 0x36 => {
            if (!is_vex or !c.has(s, .avx2)) return c.ill(s, insn.rawWord());
            const a = c.getYmm(r, vvvv);
            const b = try readVecRm(s, insn, next_rip, is_256);
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            if (insn.op == 0x16) {
                for (0..nlanes32) |i| setLane32(&out, i, getLane32(b, getLane32(a, i) & 7));
            } else {
                for (0..nlanes32) |i| setLane32(&out, i, getLane32(b, getLane32(a, i) & 7));
            }
            writeVec(r, dst, true, 1, out);
            return .next;
        },
        0x0c, 0x0d => {
            if (!is_vex) return c.ill(s, insn.rawWord());
            const a = c.getYmm(r, vvvv);
            const b = try readVecRm(s, insn, next_rip, is_256);
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            if (insn.op == 0x0c) {
                for (0..(if (is_256) @as(usize, 2) else @as(usize, 1))) |l128| {
                    const base = l128 * 4;
                    for (0..4) |i| setLane32(&out, base + i, getLane32(a, base + (getLane32(b, base + i) & 3)));
                }
            } else {
                for (0..nlanes64) |i| {
                    const base = (i & ~@as(usize, 1));
                    out[i] = a[base + ((b[i] >> 1) & 1)];
                }
            }
            writeVec(r, dst, true, l, out);
            return .next;
        },
        0x17 => {
            if (!is_vex and !c.has(s, .sse4_1)) return c.ill(s, insn.rawWord());
            const a = c.getYmm(r, dst);
            const b = try readVecRm(s, insn, next_rip, is_256);
            var all_zero = true;
            var all_andc = true;
            for (0..nlanes64) |i| {
                if ((a[i] & b[i]) != 0) all_zero = false;
                if (((~a[i]) & b[i]) != 0) all_andc = false;
            }
            var f = r.rflags & ~(c.ZF | c.CF | c.OF | c.SF | c.AF | c.PF);
            if (all_zero) f |= c.ZF;
            if (all_andc) f |= c.CF;
            r.rflags = f;
            return .next;
        },
        0x18, 0x19, 0x1a, 0x58, 0x59, 0x5a, 0x78, 0x79 => {
            if (!is_vex) return c.ill(s, insn.rawWord());
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            if (insn.op == 0x18 or insn.op == 0x58) {
                const v: u32 = if (insn.isReg()) getLane32(c.getYmm(r, insn.rmField()), 0) else try c.readMem(s, u32, try d.effectiveAddress(s, insn, next_rip));
                for (0..nlanes32) |i| setLane32(&out, i, v);
            } else if (insn.op == 0x19 or insn.op == 0x59) {
                const v: u64 = if (insn.isReg()) c.getYmm(r, insn.rmField())[0] else try c.readMem(s, u64, try d.effectiveAddress(s, insn, next_rip));
                for (0..nlanes64) |i| out[i] = v;
            } else if (insn.op == 0x1a or insn.op == 0x5a) {
                if (!is_256 or insn.isReg() or (insn.op == 0x5a and !c.has(s, .avx2))) return c.ill(s, insn.rawWord());
                const v = try c.readMem128(s, try d.effectiveAddress(s, insn, next_rip));
                out = .{ v[0], v[1], v[0], v[1] };
            } else if (insn.op == 0x78) {
                const v: u8 = if (insn.isReg()) getLane8(c.getYmm(r, insn.rmField()), 0) else try c.readMem(s, u8, try d.effectiveAddress(s, insn, next_rip));
                for (0..nbytes) |i| setLane8(&out, i, v);
            } else if (insn.op == 0x79) {
                const v: u16 = if (insn.isReg()) getLane16(c.getYmm(r, insn.rmField()), 0) else try c.readMem(s, u16, try d.effectiveAddress(s, insn, next_rip));
                for (0..nbytes / 2) |i| setLane16(&out, i, v);
            }
            writeVec(r, dst, true, l, out);
            return .next;
        },
        0x20...0x25, 0x30...0x35 => {
            if (!is_vex and !c.has(s, .sse4_1)) return c.ill(s, insn.rawWord());
            const is_sx = insn.op < 0x30;
            const kind = insn.op & 7;
            var src: [4]u64 = .{ 0, 0, 0, 0 };
            if (insn.isReg()) {
                src = c.getYmm(r, insn.rmField());
            } else {
                const va = try d.effectiveAddress(s, insn, next_rip);
                const src_bytes: usize = switch (kind) {
                    0 => if (is_256) 16 else 8,
                    1 => if (is_256) 8 else 4,
                    2 => if (is_256) 4 else 2,
                    3 => if (is_256) 16 else 8,
                    4 => if (is_256) 8 else 4,
                    5 => if (is_256) 16 else 8,
                    else => return c.ill(s, insn.rawWord()),
                };
                switch (src_bytes) {
                    2 => src[0] = try c.readMem(s, u16, va),
                    4 => src[0] = try c.readMem(s, u32, va),
                    8 => src[0] = try c.readMem(s, u64, va),
                    16 => {
                        const x = try c.readMem128(s, va);
                        src[0] = x[0];
                        src[1] = x[1];
                    },
                    else => unreachable,
                }
            }
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            switch (kind) {
                0 => for (0..nbytes / 2) |i| {
                    const v: u16 = if (is_sx) @bitCast(@as(i16, @as(i8, @bitCast(getLane8(src, i))))) else getLane8(src, i);
                    setLane16(&out, i, v);
                },
                1 => for (0..nlanes32) |i| {
                    const v: u32 = if (is_sx) @bitCast(@as(i32, @as(i8, @bitCast(getLane8(src, i))))) else getLane8(src, i);
                    setLane32(&out, i, v);
                },
                2 => for (0..nlanes64) |i| {
                    out[i] = if (is_sx) @bitCast(@as(i64, @as(i8, @bitCast(getLane8(src, i))))) else getLane8(src, i);
                },
                3 => for (0..nlanes32) |i| {
                    const v: u32 = if (is_sx) @bitCast(@as(i32, @as(i16, @bitCast(getLane16(src, i))))) else getLane16(src, i);
                    setLane32(&out, i, v);
                },
                4 => for (0..nlanes64) |i| {
                    out[i] = if (is_sx) @bitCast(@as(i64, @as(i16, @bitCast(getLane16(src, i))))) else getLane16(src, i);
                },
                5 => for (0..nlanes64) |i| {
                    out[i] = if (is_sx) @bitCast(@as(i64, @as(i32, @bitCast(getLane32(src, i))))) else getLane32(src, i);
                },
                else => return c.ill(s, insn.rawWord()),
            }
            writeVec(r, dst, is_vex, l, out);
            return .next;
        },
        0x28, 0x29, 0x2a, 0x2b, 0x38, 0x39, 0x3a, 0x3b, 0x3c, 0x3d, 0x3e, 0x3f, 0x40 => {
            if (!is_vex and !c.has(s, .sse4_1)) return c.ill(s, insn.rawWord());
            if (insn.op == 0x2a) {
                if (insn.isReg()) return c.ill(s, insn.rawWord());
                const va = try d.effectiveAddress(s, insn, next_rip);
                // MOVNTDQA needs an aligned operand in every form.
                if ((va & (if (is_256) @as(u64, 31) else 15)) != 0) return c.gpf(s);
                const v = if (is_256) try c.readMem256(s, va) else blk: {
                    const x = try c.readMem128(s, va);
                    break :blk [4]u64{ x[0], x[1], 0, 0 };
                };
                writeVec(r, dst, is_vex, l, v);
                return .next;
            }
            const a = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
            const b = try readVecRm(s, insn, next_rip, is_256);
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            switch (insn.op) {
                0x28 => for (0..nlanes64) |i| {
                    const la: i64 = @as(i32, @bitCast(@as(u32, @truncate(a[i]))));
                    const lb: i64 = @as(i32, @bitCast(@as(u32, @truncate(b[i]))));
                    out[i] = @bitCast(la *% lb);
                },
                0x29 => for (0..nlanes64) |i| {
                    out[i] = if (a[i] == b[i]) 0xffff_ffff_ffff_ffff else 0;
                },
                0x2b => {
                    for (0..(if (is_256) @as(usize, 2) else @as(usize, 1))) |l128| {
                        const base = l128 * 4;
                        for (0..4) |i| {
                            const va: i32 = @bitCast(getLane32(a, base + i));
                            const vb: i32 = @bitCast(getLane32(b, base + i));
                            setLane16(&out, l128 * 8 + i, @intCast(std.math.clamp(va, 0, 65535)));
                            setLane16(&out, l128 * 8 + 4 + i, @intCast(std.math.clamp(vb, 0, 65535)));
                        }
                    }
                },
                0x38 => for (0..nbytes) |i| setLane8(&out, i, @bitCast(@min(@as(i8, @bitCast(getLane8(a, i))), @as(i8, @bitCast(getLane8(b, i)))))),
                0x39 => for (0..nlanes32) |i| setLane32(&out, i, @bitCast(@min(@as(i32, @bitCast(getLane32(a, i))), @as(i32, @bitCast(getLane32(b, i)))))),
                0x3a => for (0..nbytes / 2) |i| setLane16(&out, i, @min(getLane16(a, i), getLane16(b, i))),
                0x3b => for (0..nlanes32) |i| setLane32(&out, i, @min(getLane32(a, i), getLane32(b, i))),
                0x3c => for (0..nbytes) |i| setLane8(&out, i, @bitCast(@max(@as(i8, @bitCast(getLane8(a, i))), @as(i8, @bitCast(getLane8(b, i)))))),
                0x3d => for (0..nlanes32) |i| setLane32(&out, i, @bitCast(@max(@as(i32, @bitCast(getLane32(a, i))), @as(i32, @bitCast(getLane32(b, i)))))),
                0x3e => for (0..nbytes / 2) |i| setLane16(&out, i, @max(getLane16(a, i), getLane16(b, i))),
                0x3f => for (0..nlanes32) |i| setLane32(&out, i, @max(getLane32(a, i), getLane32(b, i))),
                0x40 => for (0..nlanes32) |i| setLane32(&out, i, getLane32(a, i) *% getLane32(b, i)),
                else => unreachable,
            }
            writeVec(r, dst, is_vex, l, out);
            return .next;
        },
        0x37 => {
            if (!is_vex and !c.has(s, .sse4_2)) return c.ill(s, insn.rawWord());
            const a = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
            const b = try readVecRm(s, insn, next_rip, is_256);
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            for (0..nlanes64) |i| out[i] = if (@as(i64, @bitCast(a[i])) > @as(i64, @bitCast(b[i]))) 0xffff_ffff_ffff_ffff else 0;
            writeVec(r, dst, is_vex, l, out);
            return .next;
        },
        0x41 => {
            if (pp != 1 or (is_vex and (l != 0 or vvvv != 0)) or (!is_vex and !c.has(s, .sse4_1))) return c.ill(s, insn.rawWord());
            const b = try readVecRm(s, insn, next_rip, false);
            writeVec(r, dst, is_vex, 0, so.phminpos(b));
            return .next;
        },
        0x45, 0x46, 0x47 => {
            if (!is_vex or !c.has(s, .avx2)) return c.ill(s, insn.rawWord());
            const a = c.getYmm(r, vvvv);
            const b = try readVecRm(s, insn, next_rip, is_256);
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            if (w) {
                for (0..nlanes64) |i| {
                    const sh = b[i];
                    out[i] = if (sh >= 64) 0 else if (insn.op == 0x47) a[i] << @intCast(sh) else a[i] >> @intCast(sh);
                }
            } else {
                for (0..nlanes32) |i| {
                    const sh = getLane32(b, i);
                    const x = getLane32(a, i);
                    const rv: u32 = switch (insn.op) {
                        0x45 => if (sh >= 32) 0 else x >> @intCast(sh),
                        0x46 => if (sh >= 32) (@as(u32, @bitCast(@as(i32, @bitCast(x)) >> 31))) else @bitCast(@as(i32, @bitCast(x)) >> @intCast(sh)),
                        else => if (sh >= 32) 0 else x << @intCast(sh),
                    };
                    setLane32(&out, i, rv);
                }
            }
            writeVec(r, dst, true, l, out);
            return .next;
        },
        0x8c, 0x8e => {
            if (!is_vex or !c.has(s, .avx2) or insn.isReg()) return c.ill(s, insn.rawWord());
            const mask = c.getYmm(r, vvvv);
            s.priv().mem_segment = d.effectiveSegment(insn);
            const va = d.effectiveAddressRaw(r, insn, next_rip);
            if (insn.op == 0x8c) {
                var out: [4]u64 = .{ 0, 0, 0, 0 };
                if (w) {
                    for (0..nlanes64) |i| {
                        if ((mask[i] >> 63) != 0) out[i] = try c.readMemNoAlign(s, u64, va +% i * 8);
                    }
                } else {
                    for (0..nlanes32) |i| {
                        if ((getLane32(mask, i) >> 31) != 0) setLane32(&out, i, try c.readMemNoAlign(s, u32, va +% i * 4));
                    }
                }
                writeVec(r, dst, true, l, out);
            } else {
                const v = c.getYmm(r, dst);
                if (w) {
                    for (0..nlanes64) |i| {
                        if ((mask[i] >> 63) != 0) try c.writeMemNoAlign(s, u64, va +% i * 8, v[i]);
                    }
                } else {
                    for (0..nlanes32) |i| {
                        if ((getLane32(mask, i) >> 31) != 0) try c.writeMemNoAlign(s, u32, va +% i * 4, getLane32(v, i));
                    }
                }
            }
            return .next;
        },
        0x2c, 0x2d, 0x2e, 0x2f => {
            if (!is_vex or insn.isReg()) return c.ill(s, insn.rawWord());
            const mask = c.getYmm(r, vvvv);
            s.priv().mem_segment = d.effectiveSegment(insn);
            const va = d.effectiveAddressRaw(r, insn, next_rip);
            const is_store = insn.op >= 0x2e;
            const is_pd = (insn.op & 1) != 0;
            if (!is_store) {
                var out: [4]u64 = .{ 0, 0, 0, 0 };
                if (is_pd) {
                    for (0..nlanes64) |i| {
                        if ((mask[i] >> 63) != 0) out[i] = try c.readMemNoAlign(s, u64, va +% i * 8);
                    }
                } else {
                    for (0..nlanes32) |i| {
                        if ((getLane32(mask, i) >> 31) != 0) setLane32(&out, i, try c.readMemNoAlign(s, u32, va +% i * 4));
                    }
                }
                writeVec(r, dst, true, l, out);
            } else {
                const v = c.getYmm(r, dst);
                if (is_pd) {
                    for (0..nlanes64) |i| {
                        if ((mask[i] >> 63) != 0) try c.writeMemNoAlign(s, u64, va +% i * 8, v[i]);
                    }
                } else {
                    for (0..nlanes32) |i| {
                        if ((getLane32(mask, i) >> 31) != 0) try c.writeMemNoAlign(s, u32, va +% i * 4, getLane32(v, i));
                    }
                }
            }
            return .next;
        },
        0xc8, 0xc9, 0xca, 0xcb, 0xcc, 0xcd => {
            if (is_vex or !c.has(s, .sha)) return c.ill(s, insn.rawWord());
            const a = c.getXmm(r, dst);
            const b_full = try readVecRm(s, insn, next_rip, false);
            const b: [2]u64 = .{ b_full[0], b_full[1] };
            const res = switch (insn.op) {
                0xc8 => so.sha1Nexte(a, b),
                0xc9 => so.sha1Msg1(a, b),
                0xca => so.sha1Msg2(a, b),
                0xcb => so.sha256Rnds2(a, b, c.getXmm(r, 0)),
                0xcc => so.sha256Msg1(a, b),
                0xcd => so.sha256Msg2(a, b),
                else => unreachable,
            };
            c.setXmmSse(r, dst, res);
            return .next;
        },
        0xdb, 0xdc, 0xdd, 0xde, 0xdf => {
            if (!c.has(s, .aes)) return c.ill(s, insn.rawWord());
            const src_full = try readVecRm(s, insn, next_rip, false);
            const src: [2]u64 = .{ src_full[0], src_full[1] };
            const a_full = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
            const a: [2]u64 = .{ a_full[0], a_full[1] };
            const res = switch (insn.op) {
                0xdb => so.aesImc(src),
                0xdc => so.aesEnc(a, src, false),
                0xdd => so.aesEnc(a, src, true),
                0xde => so.aesDec(a, src, false),
                0xdf => so.aesDec(a, src, true),
                else => unreachable,
            };
            writeVec(r, dst, is_vex, 0, .{ res[0], res[1], 0, 0 });
            return .next;
        },
        else => return c.ill(s, insn.rawWord()),
    }
}

fn execOf3a(s: c.St, insn: d.Insn, next_rip: u64, is_vex: bool, l: u1, pp: u2, vvvv: u4, _: bool) c.Error!c.Exit {
    const r = s.r;
    const dst = insn.regField();
    const is_256 = is_vex and l == 1;
    const nbytes: usize = if (is_256) 32 else 16;
    const imm: u8 = @truncate(insn.imm);
    switch (insn.op) {
        0x00 => {
            if (!is_vex or !c.has(s, .avx2)) return c.ill(s, insn.rawWord());
            const src = try readVecRm(s, insn, next_rip, true);
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            for (0..4) |i| out[i] = src[(imm >> @intCast(i * 2)) & 3];
            writeVec(r, dst, true, 1, out);
            return .next;
        },
        0x01 => {
            if (!is_vex or !c.has(s, .avx2)) return c.ill(s, insn.rawWord());
            const src = try readVecRm(s, insn, next_rip, true);
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            for (0..4) |i| out[i] = src[(imm >> @intCast(i * 2)) & 3];
            writeVec(r, dst, true, 1, out);
            return .next;
        },
        0x02, 0x0e, 0x0c, 0x0d => {
            const a = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
            const b = try readVecRm(s, insn, next_rip, is_256);
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            if (insn.op == 0x0e) {
                for (0..(if (is_256) @as(usize, 16) else @as(usize, 8))) |i| {
                    setLane16(&out, i, if ((imm & (@as(u8, 1) << @intCast(i & 7))) != 0) getLane16(b, i) else getLane16(a, i));
                }
            } else if (insn.op == 0x02 or insn.op == 0x0c) {
                for (0..(if (is_256) @as(usize, 8) else @as(usize, 4))) |i| {
                    setLane32(&out, i, if ((imm & (@as(u8, 1) << @intCast(i))) != 0) getLane32(b, i) else getLane32(a, i));
                }
            } else {
                for (0..(if (is_256) @as(usize, 4) else @as(usize, 2))) |i| {
                    out[i] = if ((imm & (@as(u8, 1) << @intCast(i))) != 0) b[i] else a[i];
                }
            }
            writeVec(r, dst, is_vex, l, out);
            return .next;
        },
        0x04, 0x05 => {
            if (!is_vex) return c.ill(s, insn.rawWord());
            const src = try readVecRm(s, insn, next_rip, is_256);
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            if (insn.op == 0x04) {
                for (0..(if (is_256) @as(usize, 2) else @as(usize, 1))) |l128| {
                    const base = l128 * 4;
                    for (0..4) |i| setLane32(&out, base + i, getLane32(src, base + ((imm >> @intCast(i * 2)) & 3)));
                }
            } else {
                for (0..(if (is_256) @as(usize, 4) else @as(usize, 2))) |i| {
                    const base = i & ~@as(usize, 1);
                    out[i] = src[base + ((imm >> @intCast(i)) & 1)];
                }
            }
            writeVec(r, dst, true, l, out);
            return .next;
        },
        0x06, 0x46 => {
            if (!is_vex) return c.ill(s, insn.rawWord());
            const a = c.getYmm(r, vvvv);
            const b = try readVecRm(s, insn, next_rip, true);
            const sel128 = struct {
                fn f(va: [4]u64, vb: [4]u64, ctrl: u4) [2]u64 {
                    if ((ctrl & 8) != 0) return .{ 0, 0 };
                    return switch (ctrl & 3) {
                        0 => .{ va[0], va[1] },
                        1 => .{ va[2], va[3] },
                        2 => .{ vb[0], vb[1] },
                        else => .{ vb[2], vb[3] },
                    };
                }
            }.f;
            const lo = sel128(a, b, @truncate(imm & 0xf));
            const hi = sel128(a, b, @truncate(imm >> 4));
            writeVec(r, dst, true, 1, .{ lo[0], lo[1], hi[0], hi[1] });
            return .next;
        },
        0x08...0x0b => {
            const rm: u32 = if ((imm & 4) != 0) so.mxcsrRm(r.mxcsr) else switch (imm & 3) {
                0 => c.fpu.RNE,
                1 => c.fpu.RDN,
                2 => c.fpu.RUP,
                else => c.fpu.RTZ,
            };
            const nx = (imm & 8) == 0;
            const src = try readVecBytes(s, insn, next_rip, if (insn.op == 0x0a) 4 else if (insn.op == 0x0b) 8 else if (is_256) 32 else 16);
            var out: [4]u64 = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
            switch (insn.op) {
                0x08 => for (0..(if (is_256) @as(usize, 8) else @as(usize, 4))) |i| setLane32(&out, i, so.round32(r, getLane32(src, i), rm, nx)),
                0x09 => for (0..(if (is_256) @as(usize, 4) else @as(usize, 2))) |i| {
                    out[i] = so.round64(r, src[i], rm, nx);
                },
                0x0a => setLane32(&out, 0, so.round32(r, getLane32(src, 0), rm, nx)),
                0x0b => out[0] = so.round64(r, src[0], rm, nx),
                else => unreachable,
            }
            writeVec(r, dst, is_vex, l, out);
            return .next;
        },
        0x0f => {
            if (!is_vex and !c.has(s, .ssse3)) return c.ill(s, insn.rawWord());
            if (is_256 and !c.has(s, .avx2)) return c.ill(s, insn.rawWord());
            const a = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
            const b = try readVecRm(s, insn, next_rip, is_256);
            const out = alignRight(a, b, nbytes, imm);
            writeVec(r, dst, is_vex, l, out);
            return .next;
        },
        0x14, 0x15, 0x16, 0x17 => {
            const src = c.getYmm(r, dst);
            if (insn.op == 0x14) {
                const v = getLane8(src, @truncate(imm & 15));
                if (insn.isReg()) c.setGpr(r, insn.rmField(), 32, true, v) else try c.writeMemNoAlign(s, u8, try d.effectiveAddress(s, insn, next_rip), v);
            } else if (insn.op == 0x15) {
                const v = getLane16(src, @truncate(imm & 7));
                if (insn.isReg()) c.setGpr(r, insn.rmField(), 32, true, v) else try c.writeMemNoAlign(s, u16, try d.effectiveAddress(s, insn, next_rip), v);
            } else if (insn.op == 0x16) {
                if (insn.rexW()) {
                    const v = src[@intCast(imm & 1)];
                    try alu.writeRm(s, insn, next_rip, 64, v);
                } else {
                    const v = getLane32(src, @truncate(imm & 3));
                    try alu.writeRm(s, insn, next_rip, 32, v);
                }
            } else {
                const v = getLane32(src, @truncate(imm & 3));
                try alu.writeRm(s, insn, next_rip, 32, v);
            }
            return .next;
        },
        0x18, 0x38 => {
            if (!is_vex) return c.ill(s, insn.rawWord());
            const a = c.getYmm(r, vvvv);
            const b = try readVecRm(s, insn, next_rip, false);
            var out = a;
            if ((imm & 1) == 0) {
                out[0] = b[0];
                out[1] = b[1];
            } else {
                out[2] = b[0];
                out[3] = b[1];
            }
            writeVec(r, dst, true, 1, out);
            return .next;
        },
        0x19, 0x39 => {
            if (!is_vex) return c.ill(s, insn.rawWord());
            const src = c.getYmm(r, dst);
            const half: [2]u64 = if ((imm & 1) == 0) .{ src[0], src[1] } else .{ src[2], src[3] };
            if (insn.isReg()) writeVec(r, insn.rmField(), true, 0, .{ half[0], half[1], 0, 0 }) else try c.writeMem128(s, try d.effectiveAddress(s, insn, next_rip), half);
            return .next;
        },
        0x1d => {
            if (!is_vex or !c.has(s, .f16c)) return c.ill(s, insn.rawWord());
            const src = c.getYmm(r, dst);
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            for (0..(if (is_256) @as(usize, 8) else @as(usize, 4))) |i| setLane16(&out, i, so.f32ToF16(r, getLane32(src, i), imm));
            if (insn.isReg()) {
                writeVec(r, insn.rmField(), true, 0, .{ out[0], out[1], 0, 0 });
            } else {
                const va = try d.effectiveAddress(s, insn, next_rip);
                if (((r.mxcsr & 0x3f) & ~(r.mxcsr >> 7)) != 0) return c.fpe(s, simdSignalCode(r.mxcsr));
                if (is_256) try c.writeMem128(s, va, .{ out[0], out[1] }) else try c.writeMemNoAlign(s, u64, va, out[0]);
            }
            return .next;
        },
        0x20, 0x21, 0x22 => {
            var out = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
            if (insn.op == 0x20) {
                const v: u8 = @truncate(try alu.readRm(s, insn, next_rip, if (insn.isReg()) 32 else 8));
                setLane8(&out, @truncate(imm & 15), v);
            } else if (insn.op == 0x21) {
                const v = if (insn.isReg()) getLane32(c.getYmm(r, insn.rmField()), (imm >> 6) & 3) else try readScalar32(s, insn, next_rip);
                setLane32(&out, @truncate((imm >> 4) & 3), v);
                const zero_mask = imm & 0xf;
                for (0..4) |i| {
                    if ((zero_mask & (@as(u8, 1) << @intCast(i))) != 0) setLane32(&out, i, 0);
                }
            } else if (insn.rexW()) {
                const v = try alu.readRm(s, insn, next_rip, 64);
                out[@intCast(imm & 1)] = v;
            } else {
                const v: u32 = @truncate(try alu.readRm(s, insn, next_rip, 32));
                setLane32(&out, @truncate(imm & 3), v);
            }
            writeVec(r, dst, is_vex, 0, out);
            return .next;
        },
        0x40, 0x41 => {
            if (pp != 1 or (!is_vex and !c.has(s, .sse4_1)) or (insn.op == 0x41 and is_256)) return c.ill(s, insn.rawWord());
            const a = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
            const b = try readVecRm(s, insn, next_rip, is_256);
            var out: [4]u64 = @splat(0);
            for (0..nbytes / 16) |lane| {
                if (insn.op == 0x40) so.dpps(r, a, b, imm, lane, &out) else so.dppd(r, a, b, imm, &out);
            }
            writeVec(r, dst, is_vex, l, out);
            return .next;
        },
        0x42 => {
            if (pp != 1 or (!is_vex and !c.has(s, .sse4_1)) or (is_256 and !c.has(s, .avx2))) return c.ill(s, insn.rawWord());
            const a = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
            const b = try readVecRm(s, insn, next_rip, is_256);
            const out = so.mpsadbw(a, b, imm, nbytes / 16);
            writeVec(r, dst, is_vex, l, out);
            return .next;
        },
        0x44 => {
            if (!c.has(s, .pclmulqdq)) return c.ill(s, insn.rawWord());
            const a = if (is_vex) c.getYmm(r, vvvv) else c.getYmm(r, dst);
            const b = try readVecRm(s, insn, next_rip, false);
            const res = so.pclmul(.{ a[0], a[1] }, .{ b[0], b[1] }, imm);
            writeVec(r, dst, is_vex, 0, .{ res[0], res[1], 0, 0 });
            return .next;
        },
        0x4a, 0x4b, 0x4c => {
            if (!is_vex) return c.ill(s, insn.rawWord());
            const a = c.getYmm(r, vvvv);
            const b = try readVecRm(s, insn, next_rip, is_256);
            const m = c.getYmm(r, @truncate((imm >> 4) & 15));
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            if (insn.op == 0x4c) {
                for (0..nbytes) |i| setLane8(&out, i, if ((getLane8(m, i) & 0x80) != 0) getLane8(b, i) else getLane8(a, i));
            } else if (insn.op == 0x4a) {
                for (0..(if (is_256) @as(usize, 8) else @as(usize, 4))) |i| setLane32(&out, i, if ((getLane32(m, i) >> 31) != 0) getLane32(b, i) else getLane32(a, i));
            } else {
                for (0..(if (is_256) @as(usize, 4) else @as(usize, 2))) |i| out[i] = if ((m[i] >> 63) != 0) b[i] else a[i];
            }
            writeVec(r, dst, true, l, out);
            return .next;
        },
        0x60, 0x61, 0x62, 0x63 => {
            if (!is_vex and !c.has(s, .sse4_2)) return c.ill(s, insn.rawWord());
            const a = c.getXmm(r, dst);
            const bf = try readVecRm(s, insn, next_rip, false);
            so.pcmpStr(r, a, .{ bf[0], bf[1] }, imm, insn.op <= 0x61, (insn.op & 1) == 0, insn.rexW());
            if (is_vex and (insn.op & 1) == 0) c.zeroYmmHi(r, 0);
            return .next;
        },
        0xcc => {
            if (is_vex or !c.has(s, .sha)) return c.ill(s, insn.rawWord());
            const a = c.getXmm(r, dst);
            const bf = try readVecRm(s, insn, next_rip, false);
            c.setXmmSse(r, dst, so.sha1Rnds4(a, .{ bf[0], bf[1] }, imm));
            return .next;
        },
        0xdf => {
            if (!c.has(s, .aes)) return c.ill(s, insn.rawWord());
            const bf = try readVecRm(s, insn, next_rip, false);
            const res = so.aesKeygenAssist(.{ bf[0], bf[1] }, imm);
            writeVec(r, dst, is_vex, 0, .{ res[0], res[1], 0, 0 });
            return .next;
        },
        else => return c.ill(s, insn.rawWord()),
    }
}

fn execGather(s: c.St, insn: d.Insn, next_rip: u64, is_256: bool, vvvv: u4, w: bool) c.Error!c.Exit {
    _ = next_rip;
    if (insn.isReg() or !insn.has_sib or insn.addr_size == 16) return c.ill(s, insn.rawWord());
    const dst = insn.regField();
    const vidx_reg: u4 = (@as(u4, insn.rexX()) << 3) | @as(u4, @truncate((insn.sib >> 3) & 7));
    if (dst == vvvv or dst == vidx_reg or vvvv == vidx_reg) return c.ill(s, insn.rawWord());
    const base_reg: u4 = (@as(u4, insn.rexB()) << 3) | @as(u4, @truncate(insn.sib & 7));
    const has_base = (insn.sib & 7) != 5 or insn.mod() != 0;
    const base_va: u64 = if (has_base) c.getAddrReg(s.r, base_reg, insn.addr_size) else 0;
    const scale: u6 = @truncate(insn.sib >> 6);
    const disp: u64 = @bitCast(insn.disp);
    const segment = d.effectiveSegment(insn);

    const idx_vec = c.getYmm(s.r, vidx_reg);
    var dst_vec = c.getYmm(s.r, dst);
    var mask_vec = c.getYmm(s.r, vvvv);
    const idx_64 = (insn.op == 0x91 or insn.op == 0x93);
    const elem_64 = w;
    const count: usize = if (!idx_64 and !elem_64) (if (is_256) 8 else 4) else if (idx_64 and !elem_64) (if (is_256) 4 else 2) else if (!idx_64 and elem_64) (if (is_256) 4 else 2) else (if (is_256) 4 else 2);

    // Normalize the mask before the first access, then commit each completed
    // element. A fault must leave the gather restartable with partial progress.
    for (0..count) |i| {
        if (elem_64) {
            mask_vec[i] = if ((mask_vec[i] >> 63) != 0) std.math.maxInt(u64) else 0;
        } else {
            setLane32(&mask_vec, i, if ((getLane32(mask_vec, i) >> 31) != 0) std.math.maxInt(u32) else 0);
        }
    }
    if (idx_64 and !elem_64 and !is_256) {
        dst_vec[1] = 0;
        mask_vec[1] = 0;
    }
    const out_l: u1 = if (is_256 and !(idx_64 and !elem_64)) 1 else 0;
    writeVec(s.r, dst, true, out_l, dst_vec);
    writeVec(s.r, vvvv, true, out_l, mask_vec);

    for (0..count) |i| {
        const mbit = if (elem_64) (mask_vec[i] >> 63) != 0 else (getLane32(mask_vec, i) >> 31) != 0;
        if (!mbit) continue;
        const raw_idx: i64 = if (idx_64) @bitCast(idx_vec[i]) else @as(i32, @bitCast(getLane32(idx_vec, i)));
        var va = base_va +% (@as(u64, @bitCast(raw_idx)) << scale) +% disp;
        if (insn.addr_size == 32) va &= 0xffff_ffff;
        va = try c.checkAccessVa(s, c.segmentAddress(s, segment, va));
        if (elem_64) {
            dst_vec[i] = try c.readMemNoAlign(s, u64, va);
            mask_vec[i] = 0;
        } else {
            setLane32(&dst_vec, i, try c.readMemNoAlign(s, u32, va));
            setLane32(&mask_vec, i, 0);
        }
        writeVec(s.r, dst, true, out_l, dst_vec);
        writeVec(s.r, vvvv, true, out_l, mask_vec);
    }
    if (is_256 and idx_64 and !elem_64) {
        dst_vec[2] = 0;
        dst_vec[3] = 0;
        mask_vec[2] = 0;
        mask_vec[3] = 0;
    }
    writeVec(s.r, dst, true, out_l, dst_vec);
    writeVec(s.r, vvvv, true, out_l, mask_vec);
    return .next;
}

fn execFma(s: c.St, insn: d.Insn, next_rip: u64, is_256: bool, l: u1, vvvv: u4, w: bool) c.Error!c.Exit {
    const r = s.r;
    const dst = insn.regField();
    const low = insn.op & 0x0f;
    const is_alt = (low == 0x06 or low == 0x07);
    const is_scalar = !is_alt and (low & 1) != 0;
    const d_v = c.getYmm(r, dst);
    const v_v = c.getYmm(r, vvvv);
    const m_v = try readVecBytes(s, insn, next_rip, if (is_scalar) (if (w) @as(u8, 8) else 4) else if (is_256) 32 else 16);

    const sel_ops = switch (insn.op & 0xf0) {
        0x90 => .{ d_v, m_v, v_v },
        0xa0 => .{ v_v, d_v, m_v },
        else => .{ v_v, m_v, d_v },
    };
    const oa = sel_ops[0];
    const ob = sel_ops[1];
    const oc = sel_ops[2];
    const prod_neg = !is_alt and (low >= 0x0c);
    const base_c_neg = !is_alt and ((low == 0x0a or low == 0x0b or low == 0x0e or low == 0x0f));

    var out: [4]u64 = if (is_scalar) d_v else .{ 0, 0, 0, 0 };
    const count: usize = if (is_scalar) 1 else if (w) (if (is_256) 4 else 2) else (if (is_256) 8 else 4);

    for (0..count) |i| {
        const neg_c = if (is_alt) (if (low == 0x06) (i & 1) == 0 else (i & 1) != 0) else base_c_neg;
        if (w) {
            const x = if (prod_neg and !c.fpu.F64.isNan(oa[i])) oa[i] ^ 0x8000_0000_0000_0000 else oa[i];
            const y = ob[i];
            const z = if (neg_c and !c.fpu.F64.isNan(oc[i])) oc[i] ^ 0x8000_0000_0000_0000 else oc[i];
            out[i] = so.f64Fma(r, x, y, z);
        } else {
            const x = if (prod_neg and !c.fpu.F32.isNan(getLane32(oa, i))) getLane32(oa, i) ^ 0x8000_0000 else getLane32(oa, i);
            const y = getLane32(ob, i);
            const z = if (neg_c and !c.fpu.F32.isNan(getLane32(oc, i))) getLane32(oc, i) ^ 0x8000_0000 else getLane32(oc, i);
            setLane32(&out, i, so.f32Fma(r, x, y, z));
        }
    }
    writeVec(r, dst, true, if (is_scalar) 0 else l, out);
    return .next;
}
