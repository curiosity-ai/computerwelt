// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa
//
// vec_f: the packed and scalar SSE/AVX float forms, conversions, float
// compares into RFLAGS and the float data movement that compiled code runs
// (jit/vecf.zig), and the further forms decoded as existing kinds (unpacks,
// blends, VPERMILPS, EXTRACTPS, non-temporal and LDDQU moves, MOVLPS and
// VEXTRACTF128 stores).
//
// A vec_f op is laid out as vec_op: d the destination (a GPR for CVTxS2SI
// and MOVMSKPS/PD), e = s1 << 4 | s2 (s2 the r/m register; s1 the reg field
// for the kinds with one source, unused), sz = VEX << 7 |
// L << 6 | the kind, imm (and aux, its low byte) the kind's parameter of at
// most 12 bits. A kind that reads its r/m operand as s2 only takes memory
// operands as vec_m (ops.zig vecMemDecode, vec_m imm bit 57).
// The decoded tier runs vec_f as the reference executor computes it
// (opexec.zig execVecF; a float kind with an MXCSR exception unmasked
// through the reference executor); compiled code without wasm SIMD calls
// opexec.jitGeneric.
const std = @import("std");
const d = @import("decode.zig");
const ops = @import("ops.zig");
const Op = ops.Op;
const Dec = ops.Dec;

pub const Kind = enum(u8) {
    /// packed ADD/SUB/MUL/DIV, ADDSUB, HADD, HSUB: bits 0-2 the operation
    /// (Arith), bit 3 f64
    arith = 0,
    /// MINPS/PD (bit 0 clear), MAXPS/PD: bit 3 f64
    minmax = 1,
    /// SQRTPS/PD: bit 3 f64
    sqrt = 2,
    /// CMPPS/PD: bit 3 f64, bits 4-8 the predicate
    cmp = 3,
    /// CVT(T)SS2SI, CVT(T)SD2SI: GPR d from lane 0 of s2; bit 0 truncate,
    /// bit 1 a 64-bit destination, bit 3 f64
    cvt2si = 4,
    /// UCOMISS/SD, COMISS/SD (bit 0): RFLAGS from lane 0 of s1 and s2; bit 3 f64
    comi = 5,
    /// packed and scalar conversions: bits 0-3 the Cvt
    cvt = 6,
    /// ROUNDPS/PD/SS/SD: bits 0-3 the immediate, bit 4 f64, bit 5 scalar
    round = 7,
    /// SHUFPS (bits 0-7 the immediate), SHUFPD (bit 8)
    shuf = 8,
    /// d = s1 with qword (bit 0) from qword (bit 1) of s2: MOVHLPS,
    /// MOVLHPS, and through a splat load MOVLPS/MOVHPS/MOVLPD/MOVHPD
    movq2 = 9,
    /// MOVDDUP (0), MOVSLDUP (1), MOVSHDUP (2)
    dup = 10,
    /// MOVMSKPS/PD: GPR d; bit 3 f64
    movmsk = 11,
    /// PTEST (0), VTESTPS (1), VTESTPD (2): ZF and CF from s1 and s2
    ptest = 12,
    /// 128-bit halves: bits 0-2 the low half's source, bits 4-6 the high
    /// half's (0 s1.lo, 1 s1.hi, 2 s2.lo, 3 s2.hi, 4 zero): VPERM2F128,
    /// VINSERTF128 (bit 8: a 16-byte r/m operand), VEXTRACTF128 to a
    /// register (and their I128 forms)
    halves = 13,
    /// VPERMQ/VPERMPD: the immediate
    perm4x64 = 14,
    /// VPERMD/VPERMPS: s1 the indices, s2 the table
    permd = 15,
    /// VPERMILPD with an immediate (bits 0-3)
    permilpd = 16,
    /// VPERMILPS/PD with a vector control (s2) over s1: bit 8 PD
    permilv = 17,
    /// INSERTPS: the immediate
    insertps = 18,
};

pub const Arith = enum(u3) { add, sub, mul, div, addsub, hadd, hsub };

pub const Cvt = enum(u4) {
    dq2ps = 0,
    ttps2dq = 1,
    ps2dq = 2,
    dq2pd = 3,
    ttpd2dq = 4,
    pd2dq = 5,
    ps2pd = 6,
    pd2ps = 7,
    ss2sd = 8,
    sd2ss = 9,
};

pub inline fn kind(o: Op) Kind {
    return @enumFromInt(o.sz & 0x3f);
}

fn enc(d_reg: u4, s1: u4, s2: u4, is_vex: bool, l: u1, k: Kind, imm: u64, len: u8, off: u16) Dec {
    var r = ops.vecOpEnc(d_reg, s1, s2, is_vex, l, .vmov, imm, len, off);
    r.op.h = .vec_f;
    r.op.sz = (r.op.sz & 0xc0) | @intFromEnum(k);
    return r;
}

/// Kinds whose r/m operand is read as s2 only (vec_m can take them).
pub fn memKind(o: Op) bool {
    return switch (kind(o)) {
        .movmsk => false,
        else => true,
    };
}

/// The size of vec_f `o`'s r/m operand when it is memory.
pub fn memBytes(o: Op) u8 {
    const wide = (o.sz & 0x40) != 0;
    const full: u8 = if (wide) 32 else 16;
    return switch (kind(o)) {
        .cvt2si, .comi => if ((o.imm & 8) != 0) 8 else 4,
        .round => if ((o.imm & 0x20) != 0) (if ((o.imm & 0x10) != 0) @as(u8, 8) else 4) else full,
        .cvt => switch (@as(Cvt, @enumFromInt(o.imm & 0xf))) {
            .dq2pd, .ps2pd => if (wide) 16 else 8,
            .ss2sd => 4,
            .sd2ss => 8,
            else => full,
        },
        .movq2 => 8,
        .dup => if (o.imm == 0 and !wide) 8 else full,
        .insertps => 4,
        .halves => if ((o.imm & 0x100) != 0) 16 else 32,
        else => full,
    };
}

fn ppOf(insn: d.Insn) u2 {
    if (insn.is_vex) return insn.vex_pp;
    return if (insn.p_f2) 3 else if (insn.p_f3) 2 else if (insn.p_66) 1 else 0;
}

fn storeV(insn: d.Insn, next_raw: u64, bytes: u8, aligned: bool, hi: bool, off: u16) ?Dec {
    var r = ops.vecMoveMemEnc(insn, next_raw, bytes, true, off) orelse return null;
    if (aligned) r.op.aux |= 0x80;
    if (hi) r.op.sz |= 0x40;
    return r;
}

fn loadV(insn: d.Insn, next_raw: u64, bytes: u8, aligned: bool, off: u16) ?Dec {
    var r = ops.vecMoveMemEnc(insn, next_raw, bytes, false, off) orelse return null;
    if (aligned) r.op.aux |= 0x80;
    return r;
}

/// The vec_f (or another kind's) op of `insn`, a register form or one of
/// the moves with memory above; null for everything else.
pub fn decode(insn: d.Insn, pc: u64, off: u16, isa: u64) ?Dec {
    if (!insn.has_modrm or insn.p_lock) return null;
    const vex = insn.is_vex;
    if (vex and !ops.hasFeat(isa, .avx)) return null;
    if (!vex and insn.map == .one) return null;
    const next_raw = if (insn.is_compat) (pc +% insn.len) & 0xffff_ffff else (pc +% insn.len);
    const pp = ppOf(insn);
    const l: u1 = if (vex) insn.vex_l else 0;
    const reg = insn.isReg();
    const dst = insn.regField();
    const rm = insn.rmField();
    const s1: u4 = if (vex) insn.vex_vvvv else dst;
    const sse3 = vex or ops.hasFeat(isa, .sse3);
    const sse41 = vex or ops.hasFeat(isa, .sse4_1);
    const vbytes: u8 = if (l == 1) 32 else 16;
    // (as the reference executor: these 256-bit forms need AVX2)
    if (vex and l == 1 and !ops.hasFeat(isa, .avx2) and insn.map == .of and (insn.op >= 0xd0 or (insn.op >= 0x60 and insn.op <= 0x76))) return null;
    switch (insn.map) {
        .of => switch (insn.op) {
            // UNPCKLPS/HPS/LPD/HPD: the integer unpack of the same width
            0x14, 0x15 => if (pp <= 1 and reg) {
                const control: u64 = (if (insn.op == 0x15) @as(u64, 4) else 0) | (if (pp == 1) @as(u64, 3) else 2);
                return ops.vecOpEnc(dst, s1, rm, vex, l, .unpack, control, insn.len, off);
            },
            0x12, 0x16 => if (reg) switch (pp) {
                // MOVHLPS / MOVLHPS (66: as the reference runs the register form)
                0, 1 => if (l == 0) return enc(dst, s1, rm, vex, 0, .movq2, if (insn.op == 0x12) 2 else 1, insn.len, off),
                2 => if (sse3) return enc(dst, dst, rm, vex, l, .dup, if (insn.op == 0x12) 1 else 2, insn.len, off),
                3 => if (insn.op == 0x12 and sse3) return enc(dst, dst, rm, vex, l, .dup, 0, insn.len, off),
            },
            // MOVLPS/MOVLPD m64 (the low qword, as MOVQ's store), MOVHPS/MOVHPD m64
            0x13, 0x17 => if (!reg and pp <= 1 and l == 0) return storeV(insn, next_raw, 8, false, insn.op == 0x17, off),
            // MOVNTPS/PD
            0x2b => if (!reg and pp <= 1) return storeV(insn, next_raw, vbytes, true, false, off),
            0xe7 => if (!reg and pp == 1 and (l == 0 or ops.hasFeat(isa, .avx2))) return storeV(insn, next_raw, vbytes, true, false, off),
            // LDDQU
            0xf0 => if (!reg and pp == 3 and sse3) return loadV(insn, next_raw, vbytes, false, off),
            0x2c, 0x2d => if (reg and pp >= 2) {
                const imm: u64 = @as(u64, @intFromBool(insn.op == 0x2c)) | (@as(u64, @intFromBool(insn.rexW())) << 1) | (@as(u64, @intFromBool(pp == 3)) << 3);
                return enc(dst, dst, rm, vex, 0, .cvt2si, imm, insn.len, off);
            },
            0x2e, 0x2f => if (reg and pp <= 1) {
                return enc(dst, dst, rm, vex, 0, .comi, @as(u64, @intFromBool(insn.op == 0x2f)) | (@as(u64, pp) << 3), insn.len, off);
            },
            0x50 => if (reg and pp <= 1) return enc(dst, dst, rm, vex, l, .movmsk, @as(u64, pp) << 3, insn.len, off),
            0x51 => if (reg and pp <= 1) return enc(dst, dst, rm, vex, l, .sqrt, @as(u64, pp) << 3, insn.len, off),
            0x58, 0x59, 0x5c, 0x5e => if (reg and pp <= 1) {
                const a: Arith = switch (insn.op) {
                    0x58 => .add,
                    0x5c => .sub,
                    0x59 => .mul,
                    else => .div,
                };
                return enc(dst, s1, rm, vex, l, .arith, @intFromEnum(a) | (@as(u64, pp) << 3), insn.len, off);
            },
            0x5d, 0x5f => if (reg and pp <= 1) return enc(dst, s1, rm, vex, l, .minmax, @as(u64, @intFromBool(insn.op == 0x5f)) | (@as(u64, pp) << 3), insn.len, off),
            0xc2 => if (reg and pp <= 1) {
                const pred: u64 = insn.imm & (if (vex) @as(u64, 31) else 7);
                return enc(dst, s1, rm, vex, l, .cmp, (@as(u64, pp) << 3) | (pred << 4), insn.len, off);
            },
            0xc6 => if (reg and pp <= 1) return enc(dst, s1, rm, vex, l, .shuf, (insn.imm & 0xff) | (@as(u64, pp) << 8), insn.len, off),
            0xd0 => if (reg and (pp == 1 or pp == 3) and sse3) return enc(dst, s1, rm, vex, l, .arith, @intFromEnum(Arith.addsub) | (@as(u64, @intFromBool(pp == 1)) << 3), insn.len, off),
            0x7c, 0x7d => if (reg and (pp == 1 or pp == 3) and sse3) {
                const a: Arith = if (insn.op == 0x7c) .hadd else .hsub;
                return enc(dst, s1, rm, vex, l, .arith, @intFromEnum(a) | (@as(u64, @intFromBool(pp == 1)) << 3), insn.len, off);
            },
            0x5a => if (reg) {
                const cv: Cvt = switch (pp) {
                    0 => .ps2pd,
                    1 => .pd2ps,
                    2 => .ss2sd,
                    3 => .sd2ss,
                };
                if (pp >= 2) {
                    if (l == 1) return null;
                    return enc(dst, s1, rm, vex, 0, .cvt, @intFromEnum(cv), insn.len, off);
                }
                return enc(dst, dst, rm, vex, l, .cvt, @intFromEnum(cv), insn.len, off);
            },
            0x5b => if (reg and pp <= 2) {
                const cv: Cvt = switch (pp) {
                    0 => .dq2ps,
                    1 => .ps2dq,
                    else => .ttps2dq,
                };
                return enc(dst, dst, rm, vex, l, .cvt, @intFromEnum(cv), insn.len, off);
            },
            0xe6 => if (reg and pp >= 1) {
                const cv: Cvt = switch (pp) {
                    1 => .ttpd2dq,
                    2 => .dq2pd,
                    else => .pd2dq,
                };
                return enc(dst, dst, rm, vex, l, .cvt, @intFromEnum(cv), insn.len, off);
            },
            else => {},
        },
        .of38 => {
            if (pp != 1) return null;
            switch (insn.op) {
                0x17 => if (reg and sse41) return enc(dst, dst, rm, vex, l, .ptest, 0, insn.len, off),
                0x0e, 0x0f => if (reg and vex and insn.vex_w == 0) return enc(dst, dst, rm, true, l, .ptest, insn.op - 0x0d, insn.len, off),
                // BLENDVPS/PD (legacy, xmm0 the mask): PBLENDVB's of that element size
                0x14, 0x15 => if (reg and !vex and sse41) return ops.vecXEnc(dst, dst, rm, false, 0, .pblendvb, @as(u64, insn.op - 0x13) << 4, insn.len, off),
                0x0c, 0x0d => if (reg and vex and insn.vex_w == 0) return enc(dst, s1, rm, true, l, .permilv, @as(u64, insn.op & 1) << 8, insn.len, off),
                0x16, 0x36 => if (reg and vex and l == 1 and insn.vex_w == 0 and ops.hasFeat(isa, .avx2)) return enc(dst, s1, rm, true, 1, .permd, 0, insn.len, off),
                0x2a => if (!reg and (l == 0 or ops.hasFeat(isa, .avx2)) and sse41) return loadV(insn, next_raw, vbytes, true, off),
                else => {},
            }
        },
        .of3a => {
            if (pp != 1) return null;
            const imm: u64 = insn.imm & 0xff;
            switch (insn.op) {
                0x08, 0x09 => if (reg and sse41) return enc(dst, dst, rm, vex, l, .round, (imm & 0xf) | (@as(u64, insn.op & 1) << 4), insn.len, off),
                0x0a, 0x0b => if (reg and sse41 and l == 0) return enc(dst, s1, rm, vex, 0, .round, (imm & 0xf) | (@as(u64, insn.op & 1) << 4) | 0x20, insn.len, off),
                // BLENDPS / BLENDPD: VPBLENDD's dword blend (BLENDPD's bits doubled)
                0x0c, 0x0d => if (reg and sse41) {
                    var m: u64 = imm;
                    if (insn.op == 0x0d) {
                        m = 0;
                        for (0..4) |i| {
                            if ((imm >> @intCast(i)) & 1 != 0) m |= @as(u64, 3) << @intCast(2 * i);
                        }
                    }
                    return ops.vecXEnc(dst, s1, rm, vex, l, .vpblendd, m, insn.len, off);
                },
                0x4a, 0x4b => if (reg and vex and insn.vex_w == 0) return ops.vecXEnc(dst, s1, rm, true, l, .pblendvb, ((imm >> 4) & 0xf) | (@as(u64, insn.op - 0x49) << 4), insn.len, off),
                // VPERMILPS imm: VPSHUFD
                0x04 => if (reg and vex and insn.vex_w == 0) return ops.vecOpEnc(dst, 0, rm, true, l, .pshufd, imm, insn.len, off),
                0x05 => if (reg and vex and insn.vex_w == 0) return enc(dst, dst, rm, true, l, .permilpd, imm & 0xf, insn.len, off),
                0x00, 0x01 => if (reg and vex and l == 1 and insn.vex_w == 1 and ops.hasFeat(isa, .avx2)) return enc(dst, dst, rm, true, 1, .perm4x64, imm, insn.len, off),
                0x06, 0x46 => if (reg and vex and l == 1 and insn.vex_w == 0 and (insn.op == 0x06 or ops.hasFeat(isa, .avx2))) {
                    const lo: u64 = if ((imm & 8) != 0) 4 else imm & 3;
                    const hi: u64 = if ((imm & 0x80) != 0) 4 else (imm >> 4) & 3;
                    return enc(dst, s1, rm, true, 1, .halves, lo | (hi << 4), insn.len, off);
                },
                0x18, 0x38 => if (reg and vex and l == 1 and insn.vex_w == 0 and (insn.op == 0x18 or ops.hasFeat(isa, .avx2))) {
                    const sel: u64 = if ((imm & 1) == 0) 0x112 else 0x120;
                    return enc(dst, s1, rm, true, 1, .halves, sel, insn.len, off);
                },
                0x19, 0x39 => if (vex and l == 1 and insn.vex_w == 0 and (insn.op == 0x19 or ops.hasFeat(isa, .avx2))) {
                    if (!reg) return storeV(insn, next_raw, 16, false, (imm & 1) != 0, off);
                    return enc(rm, dst, dst, true, 1, .halves, 0x40 | (imm & 1), insn.len, off);
                },
                // EXTRACTPS r32: PEXTRD
                0x17 => if (reg and sse41 and l == 0) return ops.vecXEnc(rm, 0, dst, vex, 0, .pextr, (imm & 3) | (2 << 4), insn.len, off),
                0x21 => if (reg and sse41 and l == 0) return enc(dst, s1, rm, vex, 0, .insertps, imm, insn.len, off),
                else => {},
            }
        },
        .one => {},
    }
    return null;
}
