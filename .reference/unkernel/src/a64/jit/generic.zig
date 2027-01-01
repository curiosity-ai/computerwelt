// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa
//! A64 JIT: the `generic` ops that compiled code runs inline instead of
//! calling the interpreter (emit.zig, `generic`). The tier keeps them
//! `generic` (the reference interpreter runs them there); these are the
//! frequent ones on the image, measured 2026-11-18 with a stats kernel:
//! musl's soft long double in printf (busybox `seq`: FMOV between general
//! and FP registers, MRS FPCR, MOVI, ORR (vector) as MOV, FCMPE) and its
//! memset (DUP, MOVI, MVNI, MRS DCZID_EL0), and UMOV/INS of 64-bit lanes;
//! and V8's scalar FP (SCVTF, FCVTZS, FADD, FMUL, FSQRT, ...), with a fast
//! path and the interpreter on the rest (see "scalar FP" below).
//!
//!   decode(raw) ?Fast   the word's fast form, only for encodings the
//!                       reference accepts with exactly that meaning
//!   usage(f) Use        what it reads and writes
//!   emit(e, f, at)      its code; FCMP hands back on a NaN operand or
//!                       FPCR.FZ (flags or flushing to compute), the FP
//!                       arithmetic calls the interpreter off its fast path
//!
//! Each is checked against the reference by emit.zig's generic kind test.

const std = @import("std");
const c = @import("../common.zig");
const ops = @import("../ops.zig");
const jc = @import("../../emu/jitcore.zig");
const simd_move = @import("../simd_move.zig");
const branch = @import("../branch.zig");
const jit = @import("emit.zig");
const cm = @import("common.zig");
const alu = @import("alu.zig");
const fa = @import("../fparith.zig");
const opexec = @import("../opexec.zig");
const Use = jit.Use;
const Emit = jit.Emit;
const At = jit.At;
const W = jc.W;

pub const Kind = enum(u8) {
    /// Xd = (Vn's 64-bit half h) & mask (FMOV Wd/Xd from Sn/Dn/Vn.D[1], UMOV)
    to_x,
    /// Vd: lo = Xn & mask, hi = 0 (FMOV Sd, Wn and Dd, Xn)
    from_x,
    /// Vd's half h = Xn (FMOV Vd.D[1], Xn; INS Vd.D[i], Xn)
    ins64,
    /// Vd = the constant k in lo and, if q, in hi (MOVI, MVNI)
    movi,
    /// Vd = n op m per half (AND, BIC, ORR, ORN, EOR; vector)
    logic,
    /// Vd = (Xn & mask) * pattern in lo and, if q, in hi (DUP general)
    dup,
    /// Xt = regs.fpcr / regs.fpsr (MRS)
    mrs_fp,
    /// Xt = NZCV (MRS)
    mrs_nzcv,
    /// NZCV = Xt bits 31..28 (MSR)
    msr_nzcv,
    /// C inverted (CFINV; FLAGM only, as the next two)
    cfinv,
    /// The flags of `mask` (bits 31..28) = (Xn ROR shift) << 28 (RMIF)
    rmif,
    /// N, Z, V of Wn's low byte or (h) halfword, C kept (SETF8, SETF16)
    setf,
    /// Xt = the constant k (MRS DCZID_EL0, CTR_EL0, CNTFRQ_EL0)
    mrs_k,
    /// NZCV = compare of Sn/Dn with Sm/Dm or +0 (FCMP, FCMPE)
    fcmp,
    /// FCCMP/FCCMPE: compare when condition k holds, otherwise install NZCV from d.
    fccmp,
    /// Sd/Dd = Sn/Dn op Sm/Dm (FMUL, FDIV, FADD, FSUB: op 0..3; h: double;
    /// FNMUL: op 0 with `neg`)
    farith,
    /// Sd/Dd = sqrt(Sn/Dn) (FSQRT)
    fsqrt,
    /// Sd/Dd = Sn/Dn with its sign kept, cleared or flipped (FMOV, FABS,
    /// FNEG (register): op 0..2)
    fmov1,
    /// Sd/Dd = the constant k (FMOV (immediate))
    fimm,
    /// Sd/Dd = the condition k holds ? Sn/Dn : Sm/Dm (FCSEL)
    fcsel,
    /// Sd/Dd = min/max/minnm/maxnm of Sn/Dn and Sm/Dm (FMAX, FMIN, FMAXNM, FMINNM: op 0..3; h: double)
    fminmax,
    /// Sd/Dd = ±Sa/Da ± Sn/Dn * Sm/Dm (FMADD, FMSUB, FNMADD, FNMSUB: op = (o1<<1)|o0; h: double)
    fmadd,
    /// Sd/Dd = Wn/Xn (SCVTF, UCVTF (integer): op 1 unsigned; q: Xn); with
    /// `vr` the integer is Sn/Dn (the scalar AdvSIMD form, q = h); with
    /// `fbits` the fixed-point form (Wn/Xn / 2^fbits)
    cvtf,
    /// Wd/Xd = Sn/Dn rounded towards zero (FCVTZS, FCVTZU (integer): op 1
    /// unsigned; q: Xd); with `vr` the result goes to Sd/Dd (the scalar
    /// AdvSIMD form, q = h); with `fbits` the fixed-point form (Sn/Dn *
    /// 2^fbits)
    cvtz,
    /// Wd/Xd = Sn/Dn rounded to nearest with ties away (FCVTAS, FCVTAU:
    /// op 1 unsigned; q: Xd)
    cvta,
    /// Wd = Dn truncated modulo 2^32, NZCV = 0Z00 (FJCVTZS; JSCVT only)
    fjcvtzs,
    /// Dd = Sn (h 0) or Sd = Dn (h 1) (FCVT)
    fcvt,
    /// Sd = Hn (h 0) or Dd = Hn (h 1) (FCVT from half)
    fcvth,
    /// Sd/Dd = Sn/Dn rounded to an integral value (FRINTN, FRINTP, FRINTM,
    /// FRINTZ, FRINTA, FRINTX, FRINTI: `rnd` = opcode<2:0>, 0 N, 1 P, 2 M,
    /// 3 Z, 4 A, 6 X, 7 I; X and I round as FPCR.RMode says, X raises IXC)
    frint,
    /// Wd/Xd = Sn/Dn rounded as `rnd` says (FCVTNS/NU, FCVTPS/PU,
    /// FCVTMS/MU: rmode 0 N, 1 P, 2 M; op 1 unsigned; q: Xd)
    cvtr,
    /// SVC (any immediate; it ends its block): leave with pc past it and
    /// jc.code_syscall, `run` raises KW_EV_SYSCALL
    svc,
};

pub const Fast = struct {
    kind: Kind,
    /// Register numbers (V or X by kind; 31 is XZR for X).
    d: u8 = 0,
    n: u8 = 0,
    m: u8 = 0,
    a: u8 = 0,
    /// to_x: which half (0 lo, 1 hi) and the shift in it; ins64: the half;
    /// mrs_fp: 0 FPCR, 1 FPSR; fcmp: 1 = double.
    h: u8 = 0,
    shift: u8 = 0,
    q: bool = false,
    /// fcmp: compare with +0.0
    zero: bool = false,
    /// cvtf, cvtz: the integer side is a V register (the scalar AdvSIMD form)
    vr: bool = false,
    /// logic: 0 AND, 1 BIC, 2 ORR, 3 ORN, 4 EOR
    op: u8 = 0,
    mask: u64 = 0,
    k: u64 = 0,
    /// The raw word (the FP kinds call the interpreter with it on their
    /// slow path).
    raw: u32 = 0,
    /// frint: opcode<2:0>; cvtr: rmode.
    rnd: u8 = 0,
    /// cvtf, cvtz: the fraction bits of the fixed-point forms (0: integer).
    fbits: u8 = 0,
    /// farith: the product negated (FNMUL, op 0).
    neg: bool = false,
};

fn bits(x: u32, comptime hi: u5, comptime lo: u5) u32 {
    return c.bits(x, hi, lo);
}

pub fn decode(raw: u32) ?Fast {
    const d: u8 = @intCast(raw & 31);
    const n: u8 = @intCast((raw >> 5) & 31);
    const m: u8 = @intCast((raw >> 16) & 31);
    // SVC #imm16 (branch.exception; Linux ignores the immediate)
    if (raw & 0xffe0_001f == 0xd400_0001) return .{ .kind = .svc };
    // FMOV (general): sf 0 0 11110 ftype 1 rmode opcode 000000 Rn Rd
    switch (raw & 0xffff_fc00) {
        0x1e7e_0000 => return .{ .kind = .fjcvtzs, .d = d, .n = n, .raw = raw },
        0x1e26_0000 => return .{ .kind = .to_x, .d = d, .n = n, .mask = 0xffff_ffff }, // fmov wd, sn
        0x9e66_0000 => return .{ .kind = .to_x, .d = d, .n = n, .mask = ~@as(u64, 0) }, // fmov xd, dn
        0x9eae_0000 => return .{ .kind = .to_x, .d = d, .n = n, .h = 1, .mask = ~@as(u64, 0) }, // fmov xd, vn.d[1]
        0x1e27_0000 => return .{ .kind = .from_x, .d = d, .n = n, .mask = 0xffff_ffff }, // fmov sd, wn
        0x9e67_0000 => return .{ .kind = .from_x, .d = d, .n = n, .mask = ~@as(u64, 0) }, // fmov dd, xn
        0x9eaf_0000 => return .{ .kind = .ins64, .d = d, .n = n, .h = 1 }, // fmov vd.d[1], xn
        else => {},
    }
    // FEAT_FlagM (`flagsOnly`, `emit`: only while the CPU has it)
    if (raw == branch.cfinv_word) return .{ .kind = .cfinv };
    if (raw & 0xffe0_7c10 == 0xba00_0400) return .{ .kind = .rmif, .n = n, .shift = @intCast(bits(raw, 20, 15)), .mask = @as(u64, raw & 15) << 28 };
    if (raw & 0xffff_bc1f == 0x3a00_080d) return .{ .kind = .setf, .n = n, .h = @intCast(bits(raw, 14, 14)) };
    // MRS Xt, <reg> (L = 1, op0 = 3, op1 = 3)
    switch (raw & 0xffff_ffe0) {
        0xd53b_4400 => return .{ .kind = .mrs_fp, .d = d, .h = 0 }, // FPCR
        0xd53b_4420 => return .{ .kind = .mrs_fp, .d = d, .h = 1 }, // FPSR
        0xd53b_4200 => return .{ .kind = .mrs_nzcv, .d = d },
        0xd51b_4200 => return .{ .kind = .msr_nzcv, .n = d },
        0xd53b_00e0 => return .{ .kind = .mrs_k, .d = d, .k = branch.dczid },
        else => {},
    }
    // AdvSIMD modified immediate: MOVI, MVNI (not ORR/BIC, not FMOV half)
    if (raw & 0x9ff8_0c00 == 0x0f00_0400) {
        const q = raw & (1 << 30) != 0;
        const op = raw & (1 << 29) != 0;
        const cmode: u4 = @intCast(bits(raw, 15, 12));
        if (cmode & 1 == 1 and cmode < 12) return null; // ORR, BIC: read Vd
        const imm8: u8 = @intCast((bits(raw, 18, 16) << 5) | bits(raw, 9, 5));
        const imm = simd_move.expandImm(op, cmode, imm8, q) orelse return null;
        return .{ .kind = .movi, .d = d, .q = q, .k = if (op and cmode < 14) ~imm else imm };
    }
    // AdvSIMD three same, logical: AND, BIC, ORR, ORN, EOR (not BSL/BIT/BIF)
    if (raw & 0x9f20_fc00 == 0x0e20_1c00) {
        const op = (bits(raw, 29, 29) << 2) | bits(raw, 23, 22);
        if (op > 4) return null;
        return .{ .kind = .logic, .d = d, .n = n, .m = m, .q = raw & (1 << 30) != 0, .op = @intCast(op) };
    }
    // AdvSIMD copy: DUP (general), INS (general), UMOV
    if (raw & 0xbfe0_8400 == 0x0e00_0400) {
        const q = raw & (1 << 30) != 0;
        const imm5 = bits(raw, 20, 16);
        if (imm5 & 15 == 0) return null;
        const size: u6 = @intCast(@ctz(imm5));
        const index = imm5 >> @intCast(size + 1);
        const esize: u7 = @as(u7, 8) << @intCast(size);
        const mask: u64 = if (esize == 64) ~@as(u64, 0) else (@as(u64, 1) << @intCast(esize)) - 1;
        const bit = index * esize; // 0..127
        switch (bits(raw, 14, 11)) {
            0b0001 => { // DUP (general)
                if (size == 3 and !q) return null;
                return .{ .kind = .dup, .d = d, .n = n, .q = q, .mask = mask, .k = c.replicate(1, esize) };
            },
            0b0011 => { // INS (general): only whole 64-bit lanes
                if (!q or size != 3) return null;
                return .{ .kind = .ins64, .d = d, .n = n, .h = @intCast(bit >> 6) };
            },
            0b0111 => { // UMOV
                if ((q and size != 3) or (!q and size == 3)) return null;
                return .{ .kind = .to_x, .d = d, .n = n, .h = @intCast(bit >> 6), .shift = @intCast(bit & 63), .mask = mask };
            },
            else => return null,
        }
    }
    // SCVTF/UCVTF (scalar, integer) and FCVTZS/FCVTZU (scalar, integer):
    // 01 U 11110 0 sz 10000 11101 10 / 01 U 11110 1 sz 10000 11011 10, the
    // integer as wide as the float, in Vn / Vd.
    {
        const u: u8 = @intCast(bits(raw, 29, 29));
        const sz: u8 = @intCast(bits(raw, 22, 22));
        switch (raw & 0xdfbf_fc00) {
            0x5e21_d800 => return .{ .kind = .cvtf, .d = d, .n = n, .h = sz, .q = sz == 1, .op = u, .vr = true, .raw = raw },
            0x5ea1_b800 => return .{ .kind = .cvtz, .d = d, .n = n, .h = sz, .q = sz == 1, .op = u, .vr = true, .raw = raw },
            else => {},
        }
    }
    // FCMP, FCMPE (single, double; register or #0.0; bit 4 = E/signal)
    if (raw & 0xffa0_fc07 == 0x1e20_2000) {
        return .{ .kind = .fcmp, .n = n, .m = m, .h = @intCast(bits(raw, 22, 22)), .zero = raw & 8 != 0, .op = @intCast(bits(raw, 4, 4)) };
    }
    return decodeFp(raw, d, n, m);
}

/// Scalar FP data processing and conversions (fp.zig's encodings, single
/// and double only).
fn decodeFp(raw: u32, d: u8, n: u8, m: u8) ?Fast {
    const h: u8 = @intCast(bits(raw, 22, 22));
    // Data-processing (3 source): M = 0, S = 0, bits 28..24 = 11111, ftype 00/01.
    if (raw & 0xff80_0000 == 0x1f00_0000) {
        return .{
            .kind = .fmadd,
            .d = d,
            .n = n,
            .m = m,
            .a = @intCast(bits(raw, 14, 10)),
            .h = h,
            .op = @intCast((bits(raw, 21, 21) << 1) | bits(raw, 15, 15)),
            .raw = raw,
        };
    }
    // Conversion (fixed point): sf 0 0 11110 ftype 0 rmode opcode scale Rn
    // Rd, fbits = 64 - scale (a W form needs scale >= 32).
    if (raw & 0x7fa0_0000 == 0x1e00_0000) {
        const scale = bits(raw, 15, 10);
        if (raw >> 31 == 0 and scale < 32) return null;
        const fb: u8 = @intCast(64 - scale);
        const q = raw >> 31 != 0;
        return switch (bits(raw, 20, 16)) {
            0b00_010, 0b00_011 => .{ .kind = .cvtf, .d = d, .n = n, .h = h, .q = q, .op = @intCast(bits(raw, 16, 16)), .fbits = fb, .raw = raw },
            0b11_000, 0b11_001 => .{ .kind = .cvtz, .d = d, .n = n, .h = h, .q = q, .op = @intCast(bits(raw, 16, 16)), .fbits = fb, .raw = raw },
            else => null,
        };
    }
    // FCVT Sd, Hn / Dd, Hn: ftype 11, opcode 00010 opc<0>
    if (raw & 0xffff_7c00 == 0x1ee2_4000) return .{ .kind = .fcvth, .d = d, .n = n, .h = @intCast(bits(raw, 15, 15)), .raw = raw };
    // ftype 00 or 01 (bit 23 clear), M = S = 0, bit 21 set
    if (raw & 0x7fa0_0000 != 0x1e20_0000) return null;
    const sf = raw >> 31 != 0;
    // Conversion (integer): sf 0 0 11110 ftype 1 rmode opcode 000000 Rn Rd
    if (bits(raw, 15, 10) == 0) {
        return switch (bits(raw, 20, 16)) {
            0b00_010, 0b00_011 => .{ .kind = .cvtf, .d = d, .n = n, .h = h, .q = sf, .op = @intCast(bits(raw, 16, 16)), .raw = raw },
            0b00_100, 0b00_101 => .{ .kind = .cvta, .d = d, .n = n, .h = h, .q = sf, .op = @intCast(bits(raw, 16, 16)), .raw = raw },
            0b11_000, 0b11_001 => .{ .kind = .cvtz, .d = d, .n = n, .h = h, .q = sf, .op = @intCast(bits(raw, 16, 16)), .raw = raw },
            0b00_000, 0b00_001, 0b01_000, 0b01_001, 0b10_000, 0b10_001 => .{ .kind = .cvtr, .d = d, .n = n, .h = h, .q = sf, .op = @intCast(bits(raw, 16, 16)), .rnd = @intCast(bits(raw, 20, 19)), .raw = raw },
            else => null,
        };
    }
    if (sf) return null; // M
    if (bits(raw, 11, 10) == 0b01) return .{ .kind = .fccmp, .n = n, .m = m, .h = h, .d = d & 15, .op = @intCast(bits(raw, 4, 4)), .k = ops.condMask(@intCast(bits(raw, 15, 12))) };
    // 1 source: opcode 10000 Rn Rd
    if (bits(raw, 14, 10) == 0b10000) {
        return switch (bits(raw, 20, 15)) {
            0, 1, 2 => .{ .kind = .fmov1, .d = d, .n = n, .h = h, .op = @intCast(bits(raw, 20, 15)), .raw = raw },
            3 => .{ .kind = .fsqrt, .d = d, .n = n, .h = h, .raw = raw },
            0b000101 => if (h == 0) .{ .kind = .fcvt, .d = d, .n = n, .h = 0, .raw = raw } else null, // FCVT Dd, Sn
            0b000100 => if (h == 1) .{ .kind = .fcvt, .d = d, .n = n, .h = 1, .raw = raw } else null, // FCVT Sd, Dn
            0b001000...0b001100, 0b001110, 0b001111 => .{ .kind = .frint, .d = d, .n = n, .h = h, .rnd = @intCast(bits(raw, 17, 15)), .raw = raw }, // FRINT[NPMZAXI]
            else => null,
        };
    }
    // Immediate: imm8 100 00000 Rd
    if (bits(raw, 12, 10) == 0b100) {
        if (bits(raw, 9, 5) != 0) return null;
        const imm8: u8 = @intCast(bits(raw, 20, 13));
        return .{ .kind = .fimm, .d = d, .h = h, .k = if (h == 1) fa.expandImm(u64, imm8) else fa.expandImm(u32, imm8), .raw = raw };
    }
    if (bits(raw, 13, 10) == 0b1000) return null; // compare (above)
    return switch (bits(raw, 11, 10)) {
        // 2 source: Rm opcode 10 Rn Rd
        0b10 => blk: {
            const opc: u8 = @intCast(bits(raw, 15, 12));
            if (opc <= 3) break :blk .{ .kind = .farith, .d = d, .n = n, .m = m, .h = h, .op = opc, .raw = raw };
            if (opc <= 7) break :blk .{ .kind = .fminmax, .d = d, .n = n, .m = m, .h = h, .op = opc - 4, .raw = raw };
            if (opc == 8) break :blk .{ .kind = .farith, .d = d, .n = n, .m = m, .h = h, .op = 0, .neg = true, .raw = raw }; // FNMUL
            break :blk null;
        },
        // FCSEL: Rm cond 11 Rn Rd
        0b11 => .{ .kind = .fcsel, .d = d, .n = n, .m = m, .h = h, .k = ops.condMask(@intCast(bits(raw, 15, 12))), .raw = raw },
        else => null,
    };
}

fn xs(r: u8) u8 {
    return if (r == 31) ops.zr else r;
}
fn vlo(r: u8) u8 {
    return ops.v0_slot + 2 * r;
}

fn flagm(e: *Emit) bool {
    return e.cpu().priv.a64.isa & c.featureBit(.flagm) != 0;
}

/// A word that only writes flags, reads them only when its own are live and
/// cannot leave: true if it writes all four (MSR NZCV, RMIF), false if it
/// keeps or inverts some (CFINV, RMIF, SETF8, SETF16); else null.
pub fn flagsOnly(e: *Emit, raw: u32) ?bool {
    const f = decode(raw) orelse return null;
    return switch (f.kind) {
        .msr_nzcv => true,
        .rmif => if (flagm(e)) f.mask == 0xf000_0000 else null,
        .cfinv, .setf => if (flagm(e)) false else null,
        else => null,
    };
}

pub fn usage(f: Fast) Use {
    return switch (f.kind) {
        .to_x => cm.rd(vlo(f.n)).with(cm.wr(xs(f.d))),
        .from_x => cm.rd(xs(f.n)).with(cm.wr(vlo(f.d))),
        .ins64 => cm.rd(xs(f.n)).with(cm.rd(vlo(f.d))).with(cm.wr(vlo(f.d))),
        .movi => cm.wr(vlo(f.d)),
        .logic => cm.rd(vlo(f.n)).with(cm.rd(vlo(f.m))).with(cm.wr(vlo(f.d))),
        .dup => cm.rd(xs(f.n)).with(cm.wr(vlo(f.d))),
        .mrs_fp, .mrs_k => cm.wr(xs(f.d)),
        .mrs_nzcv => cm.wr(xs(f.d)).with(.{ .flags_read = true }),
        .msr_nzcv => cm.rd(xs(f.n)).with(.{ .flags_write = true }),
        .cfinv => .{ .flags_read = true, .flags_write = true },
        .rmif, .setf => cm.rd(xs(f.n)).with(.{ .flags_read = true, .flags_write = true }),
        .fccmp => cm.rd(vlo(f.n)).with(cm.rd(vlo(f.m))).with(.{ .flags_read = true, .flags_write = true }),
        .fcmp => cm.rd(vlo(f.n)).with(if (f.zero) .{} else cm.rd(vlo(f.m))).with(.{ .flags_write = true }),
        .farith, .fminmax => cm.rd(vlo(f.n)).with(cm.rd(vlo(f.m))).with(cm.wr(vlo(f.d))),
        .fmadd => cm.rd(vlo(f.n)).with(cm.rd(vlo(f.m))).with(cm.rd(vlo(f.a))).with(cm.wr(vlo(f.d))),
        .fsqrt, .fmov1, .fcvt, .fcvth, .frint => cm.rd(vlo(f.n)).with(cm.wr(vlo(f.d))),
        .fimm => cm.wr(vlo(f.d)),
        .fcsel => cm.rd(vlo(f.n)).with(cm.rd(vlo(f.m))).with(cm.wr(vlo(f.d))).with(.{ .flags_read = true }),
        .cvtf => cm.rd(if (f.vr) vlo(f.n) else xs(f.n)).with(cm.wr(vlo(f.d))),
        .fjcvtzs => cm.rd(vlo(f.n)).with(cm.wr(xs(f.d))).with(.{ .flags_write = true }),
        .cvtz, .cvta, .cvtr => cm.rd(vlo(f.n)).with(cm.wr(if (f.vr) vlo(f.d) else xs(f.d))),
        .svc => .{},
    };
}

fn andMask(e: *Emit, m: u64) void {
    if (m == ~@as(u64, 0)) return;
    e.k64(m);
    e.op(W.i64_and);
}

/// Push FP operand r (single: its low 32 bits as f32; double: lo as f64).
fn fp(e: *Emit, r: u8, double: bool) void {
    cm.get(e, vlo(r));
    if (double) e.op(0xbf) else { // f64.reinterpret_i64
        e.op(W.i32_wrap);
        e.op(0xbe); // f32.reinterpret_i32
    }
}
fn fzero(e: *Emit, double: bool) void {
    if (double) e.kf(0.0) else {
        e.op(0x43); // f32.const 0
        e.ops(&.{ 0, 0, 0, 0 });
    }
}
/// Push the i32 "operand is a NaN".
fn isNan(e: *Emit, r: u8, double: bool) void {
    fp(e, r, double);
    fp(e, r, double);
    e.op(if (double) W.f64_ne else 0x5c); // f32.ne
}
/// Push the i32 "operand is a signalling NaN": a NaN whose quiet bit,
/// shifted up to bit 63, is clear (`nan`: the operand is known to be one).
fn isSnan(e: *Emit, r: u8, double: bool, nan: bool) void {
    if (!nan) isNan(e, r, double);
    cm.get(e, vlo(r));
    e.k64(if (double) 12 else 41);
    e.op(W.i64_shl);
    e.k64(0);
    e.op(W.i64_ge_s);
    if (!nan) e.op(W.i32_and);
}

pub const fpcr_off = cm.off(ops.nzcv_slot) + 4;

pub fn emit(e: *Emit, f: Fast, at: At) void {
    switch (f.kind) {
        // As the reference loop: the SVC retires (its block was charged in
        // full), pc moves past it, KW_EV_SYSCALL (tier.run). It is the
        // block's last instruction, so the rest of its code is not reached.
        .svc => {
            e.exit(at.pc +% 4, jc.code_syscall);
            e.brExit();
        },
        .to_x => {
            cm.get(e, vlo(f.n) + f.h);
            if (f.shift != 0) {
                e.k64(f.shift);
                e.op(W.i64_shr_u);
            }
            andMask(e, f.mask);
            cm.set(e, xs(f.d));
        },
        .from_x => {
            cm.get(e, xs(f.n));
            andMask(e, f.mask);
            cm.setScalar(e, vlo(f.d));
        },
        .ins64 => {
            cm.get(e, xs(f.n));
            cm.set(e, vlo(f.d) + f.h);
        },
        .movi => {
            e.k64(f.k);
            if (e.simd and f.q) {
                e.vop(cm.S.i64x2_splat);
                cm.setV(e, f.d);
            } else if (e.simd or !f.q) {
                cm.setScalar(e, vlo(f.d));
            } else {
                cm.set(e, vlo(f.d));
                e.k64(f.k);
                cm.set(e, vlo(f.d) + 1);
            }
        },
        .logic => if (e.simd) {
            cm.getV(e, f.n);
            cm.getV(e, f.m);
            switch (f.op) {
                0 => e.vop(cm.S.v128_and),
                1 => e.vop(cm.S.v128_andnot),
                2 => e.vop(cm.S.v128_or),
                3 => {
                    e.vop(cm.S.v128_not);
                    e.vop(cm.S.v128_or);
                },
                else => e.vop(cm.S.v128_xor),
            }
            cm.setVq(e, f.d, f.q);
        } else {
            // The halves of n and m go through l_t first: d may be n or m.
            for (0..2) |h| {
                if (h == 1 and !f.q) {
                    e.k64(0);
                } else {
                    cm.get(e, vlo(f.n) + @as(u8, @intCast(h)));
                    cm.get(e, vlo(f.m) + @as(u8, @intCast(h)));
                    if (f.op == 1 or f.op == 3) {
                        e.k64(~@as(u64, 0));
                        e.op(W.i64_xor);
                    }
                    e.op(switch (f.op) {
                        0, 1 => W.i64_and,
                        2, 3 => W.i64_or,
                        else => W.i64_xor,
                    });
                }
                e.set(cm.l_t + @as(u32, @intCast(h)));
            }
            e.get(cm.l_t);
            cm.set(e, vlo(f.d));
            e.get(cm.l_t + 1);
            cm.set(e, vlo(f.d) + 1);
        },
        .dup => {
            cm.get(e, xs(f.n));
            andMask(e, f.mask);
            if (f.k != 1) {
                e.k64(f.k);
                e.op(W.i64_mul);
            }
            if (e.simd) {
                e.vop(cm.S.i64x2_splat);
                cm.setVq(e, f.d, f.q);
                return;
            }
            e.set(cm.l_t);
            e.get(cm.l_t);
            cm.set(e, vlo(f.d));
            if (f.q) e.get(cm.l_t) else e.k64(0);
            cm.set(e, vlo(f.d) + 1);
        },
        .mrs_fp => {
            e.get(jc.l_x);
            e.addr();
            e.mem(W.i64_load32_u, 2, fpcr_off + 4 * @as(u64, f.h));
            cm.set(e, xs(f.d));
        },
        .mrs_nzcv => {
            alu.nzcv(e);
            cm.set(e, xs(f.d));
        },
        .msr_nzcv => {
            if (alu.isDead(e, at)) return;
            cm.get(e, xs(f.n));
            e.k64(0xf000_0000);
            e.op(W.i64_and);
            e.set(cm.l_nzcv);
            alu.exactNow(e);
        },
        .cfinv => {
            if (!flagm(e)) return e.handBack(at.k, at.pc);
            alu.cfinv(e, at);
        },
        .rmif => {
            if (!flagm(e)) return e.handBack(at.k, at.pc);
            if (f.mask == 0 or alu.isDead(e, at)) return;
            cm.get(e, xs(f.n));
            e.k64((28 + 64 - @as(u64, f.shift)) & 63);
            e.op(W.i64_rotl);
            e.k64(f.mask);
            e.op(W.i64_and);
            if (f.mask != 0xf000_0000) {
                alu.nzcv(e);
                e.k64(0xf000_0000 & ~f.mask);
                e.op(W.i64_and);
                e.op(W.i64_or);
            }
            e.set(cm.l_nzcv);
            alu.exactNow(e);
        },
        .setf => {
            if (!flagm(e)) return e.handBack(at.k, at.pc);
            if (alu.isDead(e, at)) return;
            const top: u64 = if (f.h != 0) 15 else 7;
            alu.nzcv(e);
            e.k64(1 << 29);
            e.op(W.i64_and);
            // N: the top bit to bit 31
            cm.get(e, xs(f.n));
            e.k64(31 - top);
            e.op(W.i64_shl);
            e.k64(1 << 31);
            e.op(W.i64_and);
            e.op(W.i64_or);
            // Z
            cm.get(e, xs(f.n));
            e.k64((@as(u64, 2) << @intCast(top)) - 1);
            e.op(W.i64_and);
            e.op(W.i64_eqz);
            e.op(W.i64_ext_u);
            e.k64(30);
            e.op(W.i64_shl);
            e.op(W.i64_or);
            // V: the top bit and the one above it differ; both to bit 28
            cm.get(e, xs(f.n));
            e.k64(28 - top);
            e.op(W.i64_shl);
            cm.get(e, xs(f.n));
            e.k64(27 - top);
            e.op(W.i64_shl);
            e.op(W.i64_xor);
            e.k64(1 << 28);
            e.op(W.i64_and);
            e.op(W.i64_or);
            e.set(cm.l_nzcv);
            alu.exactNow(e);
        },
        .mrs_k => {
            e.k64(f.k);
            cm.set(e, xs(f.d));
        },
        .fcmp, .fccmp => {
            if (f.kind == .fccmp) {
                alu.cond(e, @intCast(f.k));
                e.open(W.@"if", W.void_t);
            }
            const dbl = f.h == 1;
            // Denormals flushed by FZ need the interpreter for IDC before NaN
            // handling (FPCompare flushes inputs first). NaN operands are
            // handled inline (unordered = C|V, IOC on FCMPE/FCCMPE or sNaN).
            // One branch leaves the ordered case, as before NaNs were inline.
            const checked = e.x.fp_checked; // FZ is clear
            if (!checked) {
                fzOk(e, if (f.zero) &.{f.n} else &.{ f.n, f.m }, dbl, null, .registers);
                e.op(W.i64_ext_u);
                e.tee(cm.l_t);
                e.op(W.i64_eqz);
            }
            isNan(e, f.n, dbl);
            if (!f.zero) {
                isNan(e, f.m, dbl);
                e.op(W.i32_or);
            }
            if (!checked) e.op(W.i32_or);
            e.open(W.@"if", W.void_t);
            if (!checked) {
                e.get(cm.l_t);
                e.op(W.i64_eqz);
                e.open(W.@"if", W.void_t);
                e.handBack(at.k, at.pc);
                e.close();
            }
            // FPSR.IOC (bit 0) always for the E forms, else for a
            // signalling NaN; ORing in 0 needs no branch.
            comptime std.debug.assert(c.FPSR_IOC == 1);
            e.get(jc.l_x);
            e.addr();
            e.get(jc.l_x);
            e.addr();
            e.mem(W.i32_load, 2, fpsr_off);
            if (f.op == 1) e.k32(c.FPSR_IOC) else {
                isSnan(e, f.n, dbl, f.zero);
                if (!f.zero) {
                    isSnan(e, f.m, dbl, false);
                    e.op(W.i32_or);
                }
            }
            e.op(W.i32_or);
            e.mem(W.i32_store, 2, fpsr_off);
            e.k64(c.C | c.V);
            e.set(cm.l_nzcv);
            e.op(W.@"else");
            // less: N; equal: Z C; greater: C
            e.k64(c.N);
            e.k64(c.Z | c.C);
            e.k64(c.C);
            fp(e, f.n, dbl);
            if (f.zero) fzero(e, dbl) else fp(e, f.m, dbl);
            e.op(if (dbl) W.f64_eq else W.f32_eq);
            e.op(W.select);
            fp(e, f.n, dbl);
            if (f.zero) fzero(e, dbl) else fp(e, f.m, dbl);
            e.op(if (dbl) W.f64_lt else W.f32_lt);
            e.op(W.select);
            e.set(cm.l_nzcv);
            e.close();
            if (f.kind == .fccmp) {
                e.op(W.@"else");
                e.k64(@as(u64, f.d) << 28);
                e.set(cm.l_nzcv);
                e.close();
            }
            alu.exactNow(e);
        },
        .fjcvtzs => fjcvtzs(e, f, at),
        .fcvt, .fminmax => {
            if (at.k >= e.x.scalar_end and !emitRangeRun(e, f, at)) fpFast(e, f, at);
        },
        .farith, .fsqrt, .cvtf, .cvtz, .cvta, .fmadd, .cvtr => fpFast(e, f, at),
        .fcvth => fcvtFromHalf(e, f, at),
        .frint => frint(e, f, at),
        .fmov1 => {
            const sign: u64 = if (f.h == 1) 1 << 63 else 1 << 31;
            cm.get(e, vlo(f.n));
            if (f.h == 0) andMask(e, 0xffff_ffff);
            switch (f.op) {
                1 => andMask(e, ~sign),
                2 => {
                    e.k64(sign);
                    e.op(W.i64_xor);
                },
                else => {},
            }
            cm.setScalar(e, vlo(f.d));
        },
        .fimm => {
            e.k64(f.k);
            cm.setScalar(e, vlo(f.d));
        },
        .fcsel => {
            const m: u64 = if (f.h == 1) ~@as(u64, 0) else 0xffff_ffff;
            cm.get(e, vlo(f.n));
            andMask(e, m);
            cm.get(e, vlo(f.m));
            andMask(e, m);
            alu.cond(e, @intCast(f.k));
            e.op(W.select);
            cm.setScalar(e, vlo(f.d));
        },
    }
}

// ---- scalar FP arithmetic and conversions -----------------------------------------
//
// Bit-exact with the interpreter (fparith.zig) on a fast path, and the
// interpreter itself (opexec.jitFp) on the rest. The fast path needs
// FPCR.RMode = round to nearest and FPCR.FZ = 0 (DN and AHP do not matter
// for it: it never produces or meets a NaN, nor a half). FADD, FSUB, FMUL,
// FDIV and FSQRT then check only the result, not the operands: a result
// that is a normal number away from both ends of the range (biased exponent
// 2 .. max - 1) is not a NaN (no IOC), an infinity (no DZC, OFC) or tiny
// (no UFC), and with FZ = 0 a denormal operand raises no IDC, so IXC is the
// only flag that can arise and wasm's result (IEEE, gradual underflow) is
// the Arm one. The hot path is that result with FPSR.IXC set already: the
// result is written and FPSR is not. Otherwise (the cold path) an exact
// zero takes the fast path too: a zero sum of two numbers is exact (a
// non-zero one is never rounded to zero), and FMUL, FDIV and FSQRT take a
// zero result only from a zero first operand (either for FMUL), as 0 * inf,
// 0 / 0 and the NaNs give a NaN. And a result in range with IXC clear, IXC
// ORed in when it is inexact: exactly computed for FADD/FSUB (TwoSum in the
// same format, exact with denormals), single FMUL/FDIV/FSQRT (the exact
// product in double); double FMUL, FDIV and FSQRT call the interpreter then
// (an exact product would need an FMA, which MVP wasm lacks). FMAX, FMIN,
// FMAXNM and FMINNM are wasm's min/max with FZ = 0 and a result that is not
// a NaN. FMADD, FMSUB, FNMADD and FNMSUB take the path with FPSR.IXC set,
// and operands that are normal numbers or zeros: single in f64 (the
// product is exact) unless the sum is an f32 tie, double by TwoProd and
// TwoSum over bounded exponents unless the error is near half an ulp or the
// result a power of two; and with any FPSR for an exact zero result (a
// zero sum in f64; double: from non-zero operands, r and both errors
// zero). Conversions to an integer take the path while the rounded value
// is in range (no IOC), under any RMode (their rounding is fixed, done in
// binary64: roundF64), from an integer always (the result
// is a normal number or zero), double to single for a result in range or a
// zero input, single to double for all but a NaN; with IXC clear, IXC from
// the integer's significant bits or the single's round trip to double. The
// fixed-point forms scale by 2^fbits, exactly: after the conversion from an
// integer, before the one to an integer. FNMUL is FMUL with the sign of
// what is written flipped. FRINT* (`frint`) need only a non-NaN operand
// (with FZ set, not a denormal either).

const fpsr_off = fpcr_off + 4;
// FZ is not in the mask: with FPCR.FZ set the fast paths also need every
// operand to be a non-denormal (fzOk), and then FZ changes nothing (results
// are already checked to be normal numbers or exact zeros).
const fpcr_fast_mask: i32 = @bitCast(@as(u32, 3 << c.FPCR_RMODE_SHIFT));

const Fo = struct {
    const f32_abs = 0x8b;
    const f32_trunc = 0x8f;
    const f32_sqrt = 0x91;
    const f32_add = 0x92;
    const f32_sub = 0x93;
    const f32_mul = 0x94;
    const f32_div = 0x95;
    const f32_min = 0x96;
    const f32_max = 0x97;
    const f64_abs = 0x99;
    const f64_neg = 0x9a;
    const f64_trunc = 0x9d;
    const f64_sqrt = 0x9f;
    const f64_add = 0xa0;
    const f64_sub = 0xa1;
    const f64_mul = 0xa2;
    const f64_div = 0xa3;
    const f64_min = 0xa4;
    const f64_max = 0xa5;
    const f64_copysign = 0xa6;
    const f32_neg = 0x8c;
    const f64_ne = 0x62;
    const f64_lt = 0x63;
    const f64_gt = 0x64;
    const f32_ne = 0x5c;
    const i64_trunc_f64_s = 0xb0;
    const i64_trunc_f64_u = 0xb1;
    const f32_convert_i64_s = 0xb4;
    const f32_convert_i64_u = 0xb5;
    const f32_demote = 0xb6;
    const f64_convert_i64_s = 0xb9;
    const f64_convert_i64_u = 0xba;
    const f64_promote = 0xbb;
    const i32_reinterpret = 0xbc;
    const i64_reinterpret = 0xbd;
    const f32_reinterpret = 0xbe;
    const f64_reinterpret = 0xbf;
    const i64_clz = 0x79;
    const i64_ctz = 0x7a;
    const f64_floor = 0x9c;
    const f64_nearest = 0x9e;
};

/// Push local l (raw bits) as an f64 or f32.
fn pushF(e: *Emit, l: u32, dbl: bool) void {
    e.get(l);
    if (dbl) e.op(Fo.f64_reinterpret) else {
        e.op(W.i32_wrap);
        e.op(Fo.f32_reinterpret);
    }
}
/// Pop an f64 or f32 into local l as its raw bits (zero-extended).
fn popF(e: *Emit, l: u32, dbl: bool) void {
    if (dbl) e.op(Fo.i64_reinterpret) else {
        e.op(Fo.i32_reinterpret);
        e.op(W.i64_ext_u);
    }
    e.set(l);
}
/// Push local l (single) as an exact f64.
fn pushSD(e: *Emit, l: u32) void {
    pushF(e, l, false);
    e.op(Fo.f64_promote);
}
fn fop(e: *Emit, dbl: bool, d: u8, s_: u8) void {
    e.op(if (dbl) d else s_);
}

/// FMUL, FDIV, FADD, FSUB (Fast.op 0..3) on the two operands on the stack.
fn farithOp(e: *Emit, op: u8, dbl: bool) void {
    fop(e, dbl, switch (op) {
        0 => Fo.f64_mul,
        1 => Fo.f64_div,
        2 => Fo.f64_add,
        else => Fo.f64_sub,
    }, switch (op) {
        0 => Fo.f32_mul,
        1 => Fo.f32_div,
        2 => Fo.f32_add,
        else => Fo.f32_sub,
    });
}

/// The i64 local holding slot `slot` (a V half): its own local, or with
/// SIMD a copy in `scratch`.
fn srcLocal(e: *Emit, slot: u8, scratch: u32) u32 {
    if (!e.simd) return cm.local(slot);
    cm.get(e, slot);
    e.set(scratch);
    return scratch;
}

/// Push the i32 "the raw bits in local l are a normal number with a biased
/// exponent of 2 .. max - 1": shifted up so that the exponent is the top
/// bits (the sign, and a single's upper half, shifted out), less 2, below
/// max - 3 (unsigned).
fn inRange(e: *Emit, l: u32, dbl: bool) void {
    const top: u6 = if (dbl) 53 else 56;
    e.get(l);
    e.k64(if (dbl) 1 else 33);
    e.op(W.i64_shl);
    e.k64(@as(u64, 2) << top);
    e.op(W.i64_sub);
    e.k64(@as(u64, if (dbl) 0x7ff - 3 else 0xff - 3) << top);
    e.op(W.i64_lt_u);
}

/// Push the i32 "the raw bits in local l are +0.0 or -0.0".
fn isZero(e: *Emit, l: u32, dbl: bool) void {
    e.get(l);
    if (dbl) {
        e.k64(1);
        e.op(W.i64_shl);
        e.op(W.i64_eqz);
    } else {
        e.op(W.i32_wrap);
        e.k32(1);
        e.op(W.i32_shl);
        e.op(W.i32_eqz);
    }
}

/// Push the i32 "inRange(l) or +-0.0".
fn inRangeOrZero(e: *Emit, l: u32, dbl: bool) void {
    inRange(e, l, dbl);
    isZero(e, l, dbl);
    e.op(W.i32_or);
}

/// Push the i32 "double l has biased exponent in 580..1460" (safe for Dekker TwoProd + Knuth TwoSum).
fn fmaRangeD(e: *Emit, l: u32) void {
    e.get(l);
    e.k64(52);
    e.op(W.i64_shr_u);
    e.k64(0x7ff);
    e.op(W.i64_and);
    e.k64(580);
    e.op(W.i64_sub);
    e.k64(881);
    e.op(W.i64_lt_u);
}

fn fmaRangeOrZeroD(e: *Emit, l: u32) void {
    fmaRangeD(e, l);
    isZero(e, l, true);
    e.op(W.i32_or);
}

/// Knuth TwoSum (la, lb) -> out_s = fl(la + lb), out_err = exact rounding error.
fn twoSum(e: *Emit, dbl: bool, la: u32, lb: u32, out_s: u32, out_err: u32, tmp_v: u32) void {
    pushF(e, la, dbl);
    pushF(e, lb, dbl);
    fop(e, dbl, Fo.f64_add, Fo.f32_add);
    popF(e, out_s, dbl);
    pushF(e, out_s, dbl);
    pushF(e, la, dbl);
    fop(e, dbl, Fo.f64_sub, Fo.f32_sub);
    popF(e, tmp_v, dbl);
    pushF(e, la, dbl);
    pushF(e, out_s, dbl);
    pushF(e, tmp_v, dbl);
    fop(e, dbl, Fo.f64_sub, Fo.f32_sub);
    fop(e, dbl, Fo.f64_sub, Fo.f32_sub);
    pushF(e, lb, dbl);
    pushF(e, tmp_v, dbl);
    fop(e, dbl, Fo.f64_sub, Fo.f32_sub);
    fop(e, dbl, Fo.f64_add, Fo.f32_add);
    popF(e, out_err, dbl);
}

/// Veltkamp split (double l -> hi, lo using C = 2^27 + 1).
fn splitD(e: *Emit, l: u32, hi: u32, lo: u32, tmp: u32) void {
    pushF(e, l, true);
    e.kf(134217729.0);
    e.op(Fo.f64_mul);
    popF(e, tmp, true);
    pushF(e, tmp, true);
    pushF(e, tmp, true);
    pushF(e, l, true);
    e.op(Fo.f64_sub);
    e.op(Fo.f64_sub);
    popF(e, hi, true);
    pushF(e, l, true);
    pushF(e, hi, true);
    e.op(Fo.f64_sub);
    popF(e, lo, true);
}

/// Push the i32 "FPCR selects round to nearest".
fn fpcrFast(e: *Emit) void {
    e.get(jc.l_x);
    e.addr();
    e.mem(W.i32_load, 2, fpcr_off);
    e.k32(fpcr_fast_mask);
    e.op(W.i32_and);
    e.op(W.i32_eqz);
}

/// Push the i32 "FPCR allows the fast path and FPSR.IXC is set": FPCR and
/// FPSR (the word after it) in one i64 load, kept in local `save` if any.
fn fastIxc(e: *Emit, save: ?u32) void {
    const ixc: u64 = @as(u64, c.FPSR_IXC) << 32;
    e.get(jc.l_x);
    e.addr();
    e.mem(W.i64_load, 2, fpcr_off);
    if (save) |l| e.tee(l);
    e.k64(@as(u64, @as(u32, @bitCast(fpcr_fast_mask))) | ixc);
    e.op(W.i64_and);
    e.k64(ixc);
    e.op(W.i64_eq);
}

/// Push the i32 "FPCR allows the fast path" from FPCR and FPSR as
/// `fastIxc` saved them in local l.
fn fastFrom(e: *Emit, l: u32) void {
    e.get(l);
    e.k64(@as(u32, @bitCast(fpcr_fast_mask)));
    e.op(W.i64_and);
    e.op(W.i64_eqz);
}

/// Push the i32 "FPCR.FZ is clear, or no operand in `ls` is a denormal".
/// Use the FPCR/FPSR word already loaded by fastIxc when available. Only
/// inspect operands when FZ is set. Callers also exclude any result that
/// could be tiny before rounding (an exact zero is safe).
fn fzOk(e: *Emit, ls: []const u32, dbl: bool, saved: ?u32, comptime source: enum { locals, registers }) void {
    if (saved) |l| {
        e.get(l);
        e.op(W.i32_wrap);
    } else {
        e.get(jc.l_x);
        e.addr();
        e.mem(W.i32_load, 2, fpcr_off);
    }
    e.k32(@bitCast(c.FPCR_FZ));
    e.op(W.i32_and);
    e.open(W.@"if", W.i32_t);
    // Shift out the sign and subtract one: zero wraps, a denormal is
    // below the threshold, and a normal, infinity or NaN is above it.
    const top: u6 = if (dbl) 53 else 56;
    for (ls, 0..) |l, i| {
        switch (source) {
            .locals => e.get(l),
            .registers => cm.get(e, vlo(@intCast(l))),
        }
        e.k64(if (dbl) 1 else 33);
        e.op(W.i64_shl);
        e.k64(1);
        e.op(W.i64_sub);
        e.k64((@as(u64, 1) << top) - 1);
        e.op(W.i64_ge_u);
        if (i > 0) e.op(W.i32_and);
    }
    e.op(W.@"else");
    e.k32(1);
    e.close();
}

/// Append the FZ condition for fpFast's arithmetic and conversion
/// operands. An integer source needs no check.
fn guardFz(e: *Emit, f: Fast, dbl: bool, ln: u32, lm: u32) void {
    if (e.x.fp_checked) return;
    const saved = if (f.kind == .fcvt and !dbl) null else cm.l_t + 7;
    switch (f.kind) {
        .farith => fzOk(e, &.{ ln, lm }, dbl, saved, .locals),
        .fsqrt, .fcvt => fzOk(e, &.{ln}, dbl, saved, .locals),
        else => return,
    }
    e.op(W.i32_and);
}

/// Push the i32 "the i64 mag (an integer magnitude, as the u64 in local l)
/// has more than `p` significant bits" (a conversion to a format of
/// precision p is inexact).
fn wide(e: *Emit, l: u32, p: u64) void {
    e.k64(64);
    e.get(l);
    e.op(Fo.i64_clz);
    e.op(W.i64_sub);
    e.get(l);
    e.op(Fo.i64_ctz);
    e.op(W.i64_sub);
    e.k64(p);
    e.op(W.i64_gt_s);
}

/// FCVT Sd, Hn and Dd, Hn: a zero or normal half (m = h & 0x7fff, m = 0
/// or m - 0x400 <u 0x7800) converts exactly under any FPCR (AHP changes
/// only exponent 31, halves are never flushed) and raises nothing: the
/// sign (h ^ m) moved up, m rebiased and shifted into place, 0 for a zero.
/// Subnormals and exponent 31 (Inf, NaN, AHP) take fpSlow.
fn fcvtFromHalf(e: *Emit, f: Fast, at: At) void {
    const dbl = f.h == 1;
    const t0 = cm.l_t;
    const t1 = cm.l_t + 1;
    cm.get(e, vlo(f.n));
    andMask(e, 0xffff);
    e.tee(t0);
    andMask(e, 0x7fff);
    e.tee(t1);
    e.k64(0x400);
    e.op(W.i64_sub);
    e.k64(0x7800);
    e.op(W.i64_lt_u);
    e.get(t1);
    e.op(W.i64_eqz);
    e.op(W.i32_or);
    e.open(W.@"if", W.void_t);
    e.get(t0);
    e.get(t1);
    e.op(W.i64_xor);
    e.k64(if (dbl) 48 else 16);
    e.op(W.i64_shl);
    e.get(t1);
    e.k64(if (dbl) (1023 - 15) << 10 else (127 - 15) << 10);
    e.op(W.i64_add);
    e.k64(if (dbl) 42 else 13);
    e.op(W.i64_shl);
    e.k64(0);
    e.get(t1);
    e.op(W.i32_wrap);
    e.op(W.select);
    e.op(W.i64_or);
    cm.setScalar(e, vlo(f.d));
    e.op(W.@"else");
    fpSlow(e, f, at);
    e.close();
}

/// The slow path: the interpreter runs the word (it cannot fault or trap,
/// and touches only Vn/Vm/Xn, Vd/Xd and FPSR): what it reads is written to
/// memory first, what it writes loaded after.
fn fpSlow(e: *Emit, f: Fast, at: At) void {
    if (!e.table) {
        e.handBack(at.k, at.pc);
        return;
    }
    const reads: [3]u8 = switch (f.kind) {
        .cvtf => .{ if (f.vr) vlo(f.n) else xs(f.n), ops.zr, ops.zr },
        .farith, .fminmax => .{ vlo(f.n), vlo(f.m), ops.zr },
        .fmadd => .{ vlo(f.n), vlo(f.m), vlo(f.a) },
        else => .{ vlo(f.n), ops.zr, ops.zr },
    };
    for (reads) |r| {
        if (r == ops.zr) continue;
        e.get(jc.l_x);
        e.addr();
        cm.get(e, r);
        e.mem(W.i64_store, 3, cm.off(r));
    }
    e.get(jc.l_x);
    e.get(jc.l_cpu);
    e.k64(f.raw);
    e.k64(at.pc);
    e.callTable(@intFromPtr(&opexec.jitFp));
    e.op(W.drop);
    if ((f.kind != .cvtz and f.kind != .cvta and f.kind != .cvtr) or f.vr) return cm.loadV(e, f.d);
    if (xs(f.d) == ops.zr) return;
    e.get(jc.l_x);
    e.addr();
    e.mem(W.i64_load, 3, cm.off(xs(f.d)));
    cm.set(e, xs(f.d));
}

const RangeValue = union(enum) {
    single: u8,
    double: u8,
    scratch: u32,

    fn source(values: *const [32]?RangeValue, reg: u8, dbl: bool) RangeValue {
        return values[reg] orelse if (dbl) .{ .double = reg } else .{ .single = reg };
    }

    fn push(value: RangeValue, e: *Emit) void {
        switch (value) {
            .single => |reg| fp(e, reg, false),
            .double => |reg| {
                fp(e, reg, true);
                e.op(Fo.f32_demote);
            },
            .scratch => |local| pushF(e, local, false),
        }
    }
};

/// A run of scalar FCVT and min/max only selects or changes the precision
/// of its inputs. For zeros and normals exactly representable as binary32,
/// none of these operations can round, signal or flush, under any FPCR.
/// Check each live-in once. A differently sized read of a previous result
/// is a bit reinterpretation and ends the run.
fn emitRangeRun(e: *Emit, first: Fast, at: At) bool {
    var run: [cm.n_u]Fast = undefined;
    var count: usize = 0;
    var conversions: usize = 0;
    var writes: u32 = 0;
    var doubles: u32 = 0;
    var single_in: u32 = 0;
    var double_in: u32 = 0;
    for (e.x.member[at.k..]) |o| {
        if (count == run.len or o.h != .generic) break;
        const f = if (count == 0) first else decode(o.aux()) orelse break;
        if (f.kind != .fcvt and f.kind != .fminmax) break;
        const inputs = (@as(u32, 1) << @intCast(f.n)) | (if (f.kind == .fminmax) @as(u32, 1) << @intCast(f.m) else 0);
        const dbl = f.h == 1;
        if (inputs & writes & (if (dbl) ~doubles else doubles) != 0) break;
        if (dbl) double_in |= inputs & ~writes else single_in |= inputs & ~writes;
        const d = @as(u32, 1) << @intCast(f.d);
        writes |= d;
        if (dbl != (f.kind == .fcvt)) doubles |= d else doubles &= ~d;
        conversions += @intFromBool(f.kind == .fcvt);
        run[count] = f;
        count += 1;
    }
    if (count < 3 or conversions == 0 or conversions == count) return false;
    e.x.scalar_end = at.k + count;
    e.k32(1);
    inline for (.{ false, true }) |dbl| {
        var mask = if (dbl) double_in else single_in;
        while (mask != 0) : (mask &= mask - 1) {
            const r: u8 = @intCast(@ctz(mask));
            fp(e, r, dbl);
            if (dbl) e.op(Fo.f32_demote);
            popF(e, cm.l_t, false);
            // The allowed single exponents lie strictly inside the normal
            // range (plus signed zeros). This conservative bound is enough.
            inRangeOrZero(e, cm.l_t, false);
            if (dbl) {
                pushSD(e, cm.l_t);
                fp(e, r, true);
                e.op(W.f64_eq);
                e.op(W.i32_and);
            }
            e.op(W.i32_and);
        }
    }
    e.open(W.@"if", W.void_t);
    // Conversions of the proven inputs are exact. Track their binary32
    // values, only materialising the architectural width on the last write.
    var values: [32]?RangeValue = @splat(null);
    for (run[0..count], 0..) |f, i| {
        const dbl = f.h == 1;
        const n = RangeValue.source(&values, f.n, dbl);
        if (f.kind == .fcvt) {
            values[f.d] = n;
        } else {
            n.push(e);
            RangeValue.source(&values, f.m, dbl).push(e);
            e.op(if (f.op & 1 != 0) Fo.f32_min else Fo.f32_max);
            const local = cm.l_u + @as(u32, @intCast(i));
            popF(e, local, false);
            values[f.d] = .{ .scratch = local };
        }
    }
    // Stage all results before writing back an original input register.
    var outputs = writes;
    while (outputs != 0) : (outputs &= outputs - 1) {
        const d = @ctz(outputs);
        values[d].?.push(e);
        if ((doubles >> @intCast(d)) & 1 != 0) {
            e.op(Fo.f64_promote);
            e.op(Fo.i64_reinterpret);
        } else {
            e.op(Fo.i32_reinterpret);
            e.op(W.i64_ext_u);
        }
    }
    while (writes != 0) {
        const d: u5 = @intCast(31 - @clz(writes));
        cm.setScalar(e, vlo(d));
        writes &= ~(@as(u32, 1) << d);
    }
    e.op(W.@"else");
    for (run[0..count], 0..) |f, i| {
        var next = at;
        next.k += i;
        next.pc +%= 4 * i;
        fpFast(e, f, next);
    }
    e.close();
    return true;
}

/// The cold path of FADD and FSUB (FPSR.IXC clear, or a zero result): see fpFast.
fn coldAddSub(e: *Emit, f: Fast, at: At, dbl: bool, ln: u32, lm: u32) void {
    const t0 = cm.l_t;
    const t2 = cm.l_t + 2;
    const t3 = cm.l_t + 3;
    const t7 = cm.l_t + 7;
    // TwoSum (exact without overflow, and with denormals): bb = r - a,
    // err = (a - (r - bb)) + (b' - bb); a zero sum has err = 0.
    pushF(e, t0, dbl);
    pushF(e, ln, dbl);
    fop(e, dbl, Fo.f64_sub, Fo.f32_sub);
    popF(e, t2, dbl);
    pushF(e, ln, dbl);
    pushF(e, t0, dbl);
    pushF(e, t2, dbl);
    fop(e, dbl, Fo.f64_sub, Fo.f32_sub);
    fop(e, dbl, Fo.f64_sub, Fo.f32_sub);
    pushF(e, lm, dbl);
    if (f.op == 3) fop(e, dbl, Fo.f64_neg, Fo.f32_neg);
    pushF(e, t2, dbl);
    fop(e, dbl, Fo.f64_sub, Fo.f32_sub);
    fop(e, dbl, Fo.f64_add, Fo.f32_add);
    popF(e, t3, dbl);
    // fast: in range or zero, err finite (err - err == 0)
    inRangeOrZero(e, t0, dbl);
    pushF(e, t3, dbl);
    pushF(e, t3, dbl);
    fop(e, dbl, Fo.f64_sub, Fo.f32_sub);
    if (dbl) e.kf(0.0) else f32zero(e);
    e.op(if (dbl) W.f64_eq else W.f32_eq);
    e.op(W.i32_and);
    fastFrom(e, t7);
    e.op(W.i32_and);
    guardFz(e, f, dbl, ln, lm);
    e.open(W.@"if", W.void_t);
    // inexact = err != 0
    pushF(e, t3, dbl);
    if (dbl) e.kf(0.0) else f32zero(e);
    fop(e, dbl, Fo.f64_ne, Fo.f32_ne);
    orIxcIf(e);
    e.get(t0);
    cm.setScalar(e, vlo(f.d));
    e.op(W.@"else");
    fpSlow(e, f, at);
    e.close();
}

/// Flip the sign of lane 0 of the v128 on the stack (FNMUL).
fn negLane0(e: *Emit, dbl: bool) void {
    e.vop(cm.S.v128_const);
    const sign: u64 = if (dbl) 1 << 63 else 1 << 31;
    for (0..8) |i| e.op(@truncate(sign >> @intCast(8 * i)));
    for (0..8) |_| e.op(0);
    e.vop(cm.S.v128_xor);
}

/// fpFast for FADD, FSUB, FMUL, FNMUL, FDIV and FSQRT with SIMD: the
/// operands come from the V registers' v128 locals as f64/f32 lanes and
/// the result goes back as a v128, so that a chain of FP ops does not move
/// each value through i64 locals. The guard and the cold paths read the
/// result's bits (t0) and, on the cold path, the operands' (ln, lm), as in
/// fpFast.
fn fpDomain(e: *Emit, f: Fast, at: At) void {
    const dbl = f.h == 1;
    const t0 = cm.l_t;
    const t7 = cm.l_t + 7;
    const ln = cm.l_t + 4;
    const lm = cm.l_t + 5;
    const vr = cm.l_q;
    const ext: u32 = if (dbl) cm.S.f64x2_extract_lane else cm.S.f32x4_extract_lane;
    const rep: u32 = if (dbl) cm.S.f64x2_replace_lane else cm.S.f32x4_replace_lane;
    e.k64(0);
    e.vop(cm.S.i64x2_splat); // the other lanes zero
    cm.getV(e, f.n);
    e.vlane(ext, 0);
    if (f.kind == .farith) {
        cm.getV(e, f.m);
        e.vlane(ext, 0);
        farithOp(e, f.op, dbl);
    } else fop(e, dbl, Fo.f64_sqrt, Fo.f32_sqrt);
    e.vlane(rep, 0);
    e.tee(vr);
    e.vlane(cm.S.i64x2_extract_lane, 0);
    e.set(t0);
    if (e.x.fp_checked) return fpCheckedResult(e, f, at, dbl, t0, vr);
    inRange(e, t0, dbl);
    fastIxc(e, t7);
    e.op(W.i32_and);
    if (f.kind == .farith) fzOk(e, &.{ f.n, f.m }, dbl, t7, .registers) else fzOk(e, &.{f.n}, dbl, t7, .registers);
    e.op(W.i32_and);
    e.open(W.@"if", W.void_t);
    e.get(vr);
    if (f.neg) negLane0(e, dbl);
    cm.setV(e, f.d);
    e.op(W.@"else");
    cm.get(e, vlo(f.n));
    e.set(ln);
    if (f.kind == .farith) {
        cm.get(e, vlo(f.m));
        e.set(lm);
    }
    if (f.kind == .farith and f.op >= 2) coldAddSub(e, f, at, dbl, ln, lm) else coldExactOrZero(e, f, at, dbl, ln, lm);
    e.close();
}

/// fpDomain in a member behind an FP entry check (emit.zig `fpEntry`):
/// FPCR and FPSR hold e.x.fp_level's state and nothing in the module
/// changes them, so at level 1 a finite sum or root raises nothing new, nor
/// does a product or quotient in range or an exact zero (a product with a
/// zero factor; a quotient of a zero), and at level 2 only a NaN result
/// (whose payload is Arm's, not wasm's) needs the interpreter. Anything else
/// hands the op back or calls it (`checkFailed`). t0 holds the result's bits, vr the result as a v128
/// (other lanes zero); the operands are read only for a zero result.
fn fpCheckedResult(e: *Emit, f: Fast, at: At, dbl: bool, t0: u32, vr: u32) void {
    if (e.x.fp_level == 2) {
        pushF(e, t0, dbl);
        pushF(e, t0, dbl);
        fop(e, dbl, Fo.f64_ne, Fo.f32_ne);
    } else if (f.kind != .farith or f.op > 1) {
        // A sum is exact when it is tiny and a root never is, so a finite
        // result raised nothing but IXC (no branch on a zero, as in vec.zig
        // `noFlagMask`).
        e.get(t0);
        e.k64(if (dbl) 1 else 33);
        e.op(W.i64_shl);
        e.k64(@as(u64, if (dbl) 0x7ff else 0xff) << (if (dbl) 53 else 56));
        e.op(W.i64_ge_u);
    } else {
        inRange(e, t0, dbl);
        e.op(W.i32_eqz);
        e.open(W.@"if", W.i32_t);
        isZero(e, t0, dbl);
        isZero(e, srcLocal(e, vlo(f.n), cm.l_t + 4), dbl);
        if (f.op == 0) {
            isZero(e, srcLocal(e, vlo(f.m), cm.l_t + 5), dbl);
            e.op(W.i32_or);
        }
        e.op(W.i32_and);
        e.op(W.i32_eqz);
        e.op(W.@"else");
        e.k32(0);
        e.close();
    }
    e.open(W.@"if", W.void_t);
    checkFailed(e, f, at);
    e.get(vr);
    if (f.neg) negLane0(e, dbl);
    cm.setV(e, f.d);
    if (e.x.fp_calls) e.close();
}

/// The rest of an `if` that a failed check of f's result opened: hand the op
/// back and close it, or (`fp_calls`) call the interpreter and leave the
/// `else` open for the result.
fn checkFailed(e: *Emit, f: Fast, at: At) void {
    if (e.x.fp_calls) {
        fpSlow(e, f, at);
        e.op(W.@"else");
        return;
    }
    jit.fpFail(e, jc.fp_fail_value);
    e.handBack(at.k, at.pc);
    e.close();
}

/// FADD, FSUB, FMUL, FNMUL, FDIV, FSQRT, FMAX/FMIN(NM), FMADD/FMSUB/FNMADD/
/// FNMSUB, SCVTF, UCVTF, FCVT[ZNPMA][SU], FCVT (see above): one test and branch on
/// the hot path, the zero and IXC-clear cases behind it. Locals: t0 the
/// result (raw bits or the integer), t1 "inexact" (0/1), t2 scratch (an f64
/// or the integer's magnitude), t3 scratch, t4..t6 the operands where a
/// register has no local of its own, t7 "fast path taken" (FMADD); FMADD
/// also uses l_u + 0..7.
fn fpFast(e: *Emit, f: Fast, at: At) void {
    if (e.simd and (f.kind == .farith or f.kind == .fsqrt)) return fpDomain(e, f, at);
    if (f.kind == .cvtz or f.kind == .cvta or f.kind == .cvtr) return fpToInt(e, f, at);
    if (f.kind == .fmadd and e.simd and jc.fma_ok) return fmaFused(e, f, at);
    const dbl = f.h == 1;
    const t0 = cm.l_t;
    const t1 = cm.l_t + 1;
    const t2 = cm.l_t + 2;
    const t3 = cm.l_t + 3;
    const t7 = cm.l_t + 7;
    const ln = if (f.kind == .cvtf) 0 else srcLocal(e, vlo(f.n), cm.l_t + 4);
    const lm = if (f.kind == .farith or f.kind == .fminmax or f.kind == .fmadd) srcLocal(e, vlo(f.m), cm.l_t + 5) else 0;
    const la = if (f.kind == .fmadd) srcLocal(e, vlo(f.a), cm.l_t + 6) else 0;

    if (f.kind == .fminmax) {
        pushF(e, ln, dbl);
        pushF(e, lm, dbl);
        fop(e, dbl, if (f.op & 1 != 0) Fo.f64_min else Fo.f64_max, if (f.op & 1 != 0) Fo.f32_min else Fo.f32_max);
        popF(e, t0, dbl);
        if (!e.x.fp_checked) fzOk(e, &.{ ln, lm }, dbl, null, .locals);
        pushF(e, t0, dbl);
        pushF(e, t0, dbl);
        e.op(if (dbl) W.f64_eq else W.f32_eq);
        if (!e.x.fp_checked) e.op(W.i32_and);
        e.open(W.@"if", W.void_t);
        e.get(t0);
        cm.setScalar(e, vlo(f.d));
        e.op(W.@"else");
        fpSlow(e, f, at);
        e.close();
        return;
    }

    if (f.kind == .fmadd) {
        const neg_a = (f.op & 2) != 0;
        const neg_p = ((f.op >> 1) ^ (f.op & 1)) != 0;
        // One test of FPCR and the operands: a block for IXC alone first
        // made the IXC-set path slower (V8, 2026-11-24) than the range
        // checks cost IXC clear (next to the interpreter call). FPSR.IXC is
        // part of the flag the computation leaves: an exact zero (exact
        // cancellation, no flag) is taken with any FPSR. t7: FPCR and FPSR.
        e.get(jc.l_x);
        e.addr();
        e.mem(W.i64_load, 2, fpcr_off);
        e.set(t7);
        fastFrom(e, t7);
        if (!dbl) {
            inRangeOrZero(e, ln, false);
            inRangeOrZero(e, lm, false);
            inRangeOrZero(e, la, false);
            e.op(W.i32_and);
            e.op(W.i32_and);
            e.op(W.i32_and);
            e.open(W.@"if", W.i32_t);
            pushSD(e, ln);
            if (neg_p) e.op(Fo.f64_neg);
            pushSD(e, lm);
            e.op(Fo.f64_mul);
            pushSD(e, la);
            if (neg_a) e.op(Fo.f64_neg);
            e.op(Fo.f64_add);
            e.op(Fo.i64_reinterpret);
            e.set(t2);
            pushF(e, t2, true);
            e.op(Fo.f32_demote);
            popF(e, t0, false);
            inRange(e, t0, false);
            e.get(t2);
            e.k64(0x1fff_ffff);
            e.op(W.i64_and);
            e.k64(0x1000_0000);
            e.op(W.i64_ne);
            e.op(W.i32_and);
            ixcSet(e, t7);
            e.op(W.i32_and);
            // Or a zero sum in double: the product is exact there and the
            // sum's granularity (2^-298) is far from double's underflow, so
            // it is the exact result, a zero (signed as Arm's FPMulAdd
            // signs it, IEEE's rule) that no flag goes with.
            isZero(e, t2, true);
            e.op(W.i32_or);
            e.op(W.@"else");
            e.k32(0);
            e.close();
        } else {
            fmaRangeOrZeroD(e, ln);
            fmaRangeOrZeroD(e, lm);
            fmaRangeOrZeroD(e, la);
            e.op(W.i32_and);
            e.op(W.i32_and);
            e.op(W.i32_and);
            e.open(W.@"if", W.i32_t);
            const u = cm.l_u;
            pushF(e, ln, true);
            if (neg_p) e.op(Fo.f64_neg);
            popF(e, u, true);
            pushF(e, la, true);
            if (neg_a) e.op(Fo.f64_neg);
            popF(e, t2, true);
            // Dekker TwoProd(u0, lm) -> (u2 = p, u3 = perr) using u4..u7, t3
            splitD(e, u, u + 4, u + 5, t3);
            splitD(e, lm, u + 6, u + 7, t3);
            pushF(e, u, true);
            pushF(e, lm, true);
            e.op(Fo.f64_mul);
            popF(e, u + 2, true);
            pushF(e, u + 4, true);
            pushF(e, u + 6, true);
            e.op(Fo.f64_mul);
            pushF(e, u + 2, true);
            e.op(Fo.f64_sub);
            pushF(e, u + 4, true);
            pushF(e, u + 7, true);
            e.op(Fo.f64_mul);
            e.op(Fo.f64_add);
            pushF(e, u + 5, true);
            pushF(e, u + 6, true);
            e.op(Fo.f64_mul);
            e.op(Fo.f64_add);
            pushF(e, u + 5, true);
            pushF(e, u + 7, true);
            e.op(Fo.f64_mul);
            e.op(Fo.f64_add);
            popF(e, u + 3, true);
            // Knuth TwoSum chain: s = p + a, e = serr + perr, r = s + e
            twoSum(e, true, u + 2, t2, u + 4, u + 5, t3);
            twoSum(e, true, u + 5, u + 3, u + 6, u + 7, t3);
            twoSum(e, true, u + 4, u + 6, t0, t1, t3);
            // Check r in range, not an exact power of two, and |rerr| + 2*|eerr| < 0.99 * half_ulp(r)
            fmaRangeD(e, t0);
            e.get(t0);
            e.k64(0x000f_ffff_ffff_ffff);
            e.op(W.i64_and);
            e.k64(0);
            e.op(W.i64_ne);
            e.op(W.i32_and);
            pushF(e, t1, true);
            e.op(Fo.f64_abs);
            e.kf(2.0);
            pushF(e, u + 7, true);
            e.op(Fo.f64_abs);
            e.op(Fo.f64_mul);
            e.op(Fo.f64_add);
            e.get(t0);
            e.k64(0x7ff0_0000_0000_0000);
            e.op(W.i64_and);
            e.k64(@as(u64, 53) << 52);
            e.op(W.i64_sub);
            e.op(Fo.f64_reinterpret);
            e.kf(0.99);
            e.op(Fo.f64_mul);
            e.op(Fo.f64_lt);
            e.op(W.i32_and);
            ixcSet(e, t7);
            e.op(W.i32_and);
            // Or an exact zero from non-zero operands: TwoProd and the
            // TwoSums are exact, so the exact result is r + rerr + eerr,
            // and with all three zero r is +0 (x + -x under RNE), Arm's
            // result for an exact cancellation, with no flag.
            e.get(t0);
            e.op(W.i64_eqz);
            isZero(e, t1, true);
            e.op(W.i32_and);
            isZero(e, u + 7, true);
            e.op(W.i32_and);
            for ([_]u32{ ln, lm, la }) |l| {
                isZero(e, l, true);
                e.op(W.i32_eqz);
                e.op(W.i32_and);
            }
            e.op(W.i32_or);
            e.op(W.@"else");
            e.k32(0);
            e.close();
        }
        e.open(W.@"if", W.void_t);
        e.get(t0);
        cm.setScalar(e, vlo(f.d));
        e.op(W.@"else");
        fpSlow(e, f, at);
        e.close();
        return;
    }

    // The result in t0 (SCVTF/UCVTF: the integer in t3), and the i32 "the
    // result is one that no flag but IXC goes with" (see above).
    switch (f.kind) {
        .farith => {
            pushF(e, ln, dbl);
            pushF(e, lm, dbl);
            farithOp(e, f.op, dbl);
            popF(e, t0, dbl);
            inRange(e, t0, dbl);
        },
        .fsqrt => {
            pushF(e, ln, dbl);
            fop(e, dbl, Fo.f64_sqrt, Fo.f32_sqrt);
            popF(e, t0, dbl);
            inRange(e, t0, dbl);
        },
        .cvtf => {
            // The integer, sign- or zero-extended from W (or from Sn).
            cm.get(e, if (f.vr) vlo(f.n) else xs(f.n));
            if (!f.q) {
                e.k64(32);
                e.op(W.i64_shl);
                e.k64(32);
                e.op(if (f.op == 1) W.i64_shr_u else W.i64_shr_s);
            }
            e.set(t3);
            e.get(t3);
            e.op(if (dbl)
                (if (f.op == 1) Fo.f64_convert_i64_u else Fo.f64_convert_i64_s)
            else if (f.op == 1) Fo.f32_convert_i64_u else Fo.f32_convert_i64_s);
            // Fixed point: / 2^fbits is exact (the magnitude stays a
            // normal number from 2^-64 up), so the integer's rounding is it.
            if (f.fbits != 0) {
                if (dbl) e.kf(@bitCast(@as(u64, 1023 - @as(u64, f.fbits)) << 52)) else kf32(e, @as(u32, 127 - @as(u32, f.fbits)) << 23);
                fop(e, dbl, Fo.f64_mul, Fo.f32_mul);
            }
            popF(e, t0, dbl);
            e.k32(1);
        },
        .fcvt => if (dbl) {
            // Sd = Dn: the rounded single must be in range.
            pushF(e, ln, true);
            e.op(Fo.f32_demote);
            popF(e, t0, false);
            inRange(e, t0, false);
        } else {
            // Dd = Sn: exact; not for a NaN (quieted, payload rules).
            pushSD(e, ln);
            popF(e, t0, true);
            e.get(ln);
            e.k64(0x7fff_ffff);
            e.op(W.i64_and);
            e.k64(0x7f80_0000);
            e.op(W.i64_le_u);
        },
        else => unreachable,
    }
    // The hot path: FPSR.IXC set already (FCVT to double is never inexact),
    // so the result is all there is to write. t7 keeps FPCR and FPSR.
    if (e.x.fp_checked and f.kind == .cvtf) { // RMode nearest, IXC set: always
        e.op(W.drop);
        return putRes(e, f, t0);
    }
    if (!(e.x.fp_checked and f.kind == .fcvt)) {
        if (f.kind == .fcvt and !dbl) fpcrFast(e) else fastIxc(e, t7);
        e.op(W.i32_and);
    }
    guardFz(e, f, dbl, ln, lm);
    e.open(W.@"if", W.void_t);
    putRes(e, f, t0);
    e.op(W.@"else");
    if (f.kind == .fcvt and !dbl) {
        fpSlow(e, f, at);
        e.close();
        return;
    }
    // The cold path. Past the hot test, FPCR fast and a result in range
    // mean IXC clear: IXC is ORed in when the result is inexact, which is
    // stored only then (an exact loop stores nothing for the next op's
    // FPCR/FPSR load to wait on), before Vd is written (without SIMD, ln
    // and lm are the registers' own locals, and Vd may be one of them).
    // Then the exact zeros.
    switch (f.kind) {
        .farith => if (f.op >= 2) coldAddSub(e, f, at, dbl, ln, lm) else coldExactOrZero(e, f, at, dbl, ln, lm),
        .fsqrt => coldExactOrZero(e, f, at, dbl, ln, lm),
        .cvtf => {
            fastFrom(e, t7);
            e.open(W.@"if", W.void_t);
            e.get(t0);
            cm.setScalar(e, vlo(f.d));
            // |x| (2^63 stays 2^63 as a u64) has more significant bits than
            // fit (from t3, a copy of Xn)
            if (f.op == 1) {
                e.get(t3);
            } else {
                e.k64(0);
                e.get(t3);
                e.op(W.i64_sub);
                e.get(t3);
                e.get(t3);
                e.k64(0);
                e.op(W.i64_lt_s);
                e.op(W.select);
            }
            e.set(t2);
            wide(e, t2, if (dbl) 53 else 24);
            orIxcIf(e);
            e.op(W.@"else");
            fpSlow(e, f, at);
            e.close();
        },
        .fcvt => {
            // Sd = Dn: in range, or from a zero.
            inRange(e, t0, false);
            isZero(e, ln, true);
            e.op(W.i32_or);
            if (!e.x.fp_checked) {
                fastFrom(e, t7);
                e.op(W.i32_and);
            }
            guardFz(e, f, dbl, ln, lm);
            e.open(W.@"if", W.void_t);
            pushSD(e, t0);
            pushF(e, ln, true);
            e.op(Fo.f64_ne);
            orIxcIf(e);
            e.get(t0);
            cm.setScalar(e, vlo(f.d));
            e.op(W.@"else");
            fpSlow(e, f, at);
            e.close();
        },
        else => unreachable,
    }
    e.close();
}

/// FMADD, FMSUB, FNMADD, FNMSUB where the host's relaxed multiply-adds are
/// fused (jitcore.zig cap_fma): lane 0 of f64x2/f32x4 relaxed_madd (FMADD,
/// FNMSUB) or relaxed_nmadd (FMSUB, FNMADD) of Vn, Vm and Va (negated for
/// FNMADD, FNMSUB). Arm's FPMulAdd negates operands, which
/// for every number (zeros too) is IEEE fma with the product or addend
/// negated, as these ops are. The hot path, one test: FPCR fast, FPSR.IXC
/// set, and a result in range (as FADD's: no operand was a NaN or an
/// infinity, and nothing but IXC can arise). Behind it an exact zero: a
/// zero addend and a zero factor (the result then is a zero, from no
/// flag, unless the other factor is an infinity or a NaN, which the result
/// shows), or factors whose product is a multiple of the smallest denormal
/// (`fineProduct`: a zero result is then an exact cancellation, +0, no
/// flag), with any FPSR and FPCR.FZ clear (one mask test: checking the
/// operands for denormals under FZ here cost about 70 module bytes per op,
/// and module bytes decide how far a region grows within the emit buffer).
/// Anything else calls the interpreter: with FPSR.IXC
/// clear inexactness would need the FMA's error (ErrFma, about 20 more
/// ops), and the state is brief (IXC is sticky). The operands are looked
/// at only for a zero result (extracting them for every cold pass cost
/// the IXC-clear case about 3%). Locals: t0 the result, l_q the double hot-path
/// v128 result, t1 "an exact zero", t4..t6 the operands on the cold path.
fn fmaFused(e: *Emit, f: Fast, at: At) void {
    const dbl = f.h == 1;
    const t0 = cm.l_t;
    const t1 = cm.l_t + 1;
    const t7 = cm.l_t + 7;
    const neg_a = (f.op & 2) != 0;
    const neg_p = ((f.op >> 1) ^ (f.op & 1)) != 0;
    for ([_]u8{ f.n, f.m, f.a }) |r| cm.getV(e, r);
    if (neg_a) e.vop(if (dbl) cm.S.f64x2_neg else cm.S.f32x4_neg);
    e.vop(if (dbl)
        (if (neg_p) cm.S.f64x2_relaxed_nmadd else cm.S.f64x2_relaxed_madd)
    else if (neg_p) cm.S.f32x4_relaxed_nmadd else cm.S.f32x4_relaxed_madd);
    if (dbl) {
        e.tee(cm.l_q);
        e.vlane(cm.S.i64x2_extract_lane, 0);
    } else {
        e.vlane(cm.S.i32x4_extract_lane, 0);
        e.op(W.i64_ext_u);
    }
    e.set(t0);
    if (e.x.fp_checked) return fmaChecked(e, f, at, dbl);
    inRange(e, t0, dbl);
    fastIxc(e, t7);
    e.op(W.i32_and);
    fzOk(e, &.{ f.n, f.m, f.a }, dbl, t7, .registers);
    e.op(W.i32_and);
    e.open(W.@"if", W.void_t);
    if (dbl) {
        e.get(cm.l_q);
        cm.setV64(e, f.d);
    } else {
        e.get(t0);
        cm.setScalar(e, vlo(f.d));
    }
    e.op(W.@"else");
    // t1 = "an exact zero", the operands looked at only for a zero result
    e.k64(0);
    e.set(t1);
    isZero(e, t0, dbl);
    e.open(W.@"if", W.void_t);
    const ln = srcLocal(e, vlo(f.n), cm.l_t + 4);
    const lm = srcLocal(e, vlo(f.m), cm.l_t + 5);
    const la = srcLocal(e, vlo(f.a), cm.l_t + 6);
    isZero(e, la, dbl);
    isZero(e, ln, dbl);
    isZero(e, lm, dbl);
    e.op(W.i32_or);
    e.op(W.i32_and);
    // Or factors whose product is a multiple of the smallest denormal (the
    // addend is one too): then a non-zero exact result is at least that
    // and never rounds to zero, so a zero result is the exact one.
    fineProduct(e, ln, lm, dbl);
    e.op(W.i32_or);
    // FPCR allows the fast path and FZ is clear.
    e.get(t7);
    e.k64(@as(u32, @bitCast(fpcr_fast_mask)) | c.FPCR_FZ);
    e.op(W.i64_and);
    e.op(W.i64_eqz);
    e.op(W.i32_and);
    e.op(W.i64_ext_u);
    e.set(t1);
    e.close();
    e.get(t1);
    e.op(W.i32_wrap);
    e.open(W.@"if", W.void_t);
    e.get(t0);
    cm.setScalar(e, vlo(f.d));
    e.op(W.@"else");
    fpSlow(e, f, at);
    e.close();
    e.close();
}

/// fmaFused in a member behind an FP entry check (emit.zig `fpEntry`, level
/// e.x.fp_level), with the result in t0 (and, double, in l_q as a v128):
/// FPCR and FPSR need no test. Level 2: only a NaN result goes back to the
/// interpreter; level 1: anything but a result in range or an exact zero
/// (as in fmaFused). A failure hands the op back or calls it (`checkFailed`).
fn fmaChecked(e: *Emit, f: Fast, at: At, dbl: bool) void {
    const t0 = cm.l_t;
    if (e.x.fp_level == 2) {
        pushF(e, t0, dbl);
        pushF(e, t0, dbl);
        fop(e, dbl, Fo.f64_ne, Fo.f32_ne);
    } else {
        inRange(e, t0, dbl);
        e.op(W.i32_eqz);
        e.open(W.@"if", W.i32_t);
        isZero(e, t0, dbl);
        const ln = srcLocal(e, vlo(f.n), cm.l_t + 4);
        const lm = srcLocal(e, vlo(f.m), cm.l_t + 5);
        const la = srcLocal(e, vlo(f.a), cm.l_t + 6);
        isZero(e, la, dbl);
        isZero(e, ln, dbl);
        isZero(e, lm, dbl);
        e.op(W.i32_or);
        e.op(W.i32_and);
        fineProduct(e, ln, lm, dbl);
        e.op(W.i32_or);
        e.op(W.i32_and);
        e.op(W.i32_eqz);
        e.op(W.@"else");
        e.k32(0);
        e.close();
    }
    e.open(W.@"if", W.void_t);
    checkFailed(e, f, at);
    if (dbl) {
        e.get(cm.l_q);
        cm.setV64(e, f.d);
    } else {
        e.get(t0);
        cm.setScalar(e, vlo(f.d));
    }
    if (e.x.fp_calls) e.close();
}

/// The cold path of FMUL, FDIV, FSQRT (t0 the result, t7 FPCR and FPSR).
/// Single: a result in range (IXC clear) is exact unless the exact product
/// in double says otherwise (a * b against r, r * b against a, r * r
/// against a). Double has no such check (it would need an FMA, which MVP
/// wasm lacks). Then a zero from a zero first operand (either for FMUL),
/// exact: 0 * inf, 0 / 0 and the NaNs give a NaN, a non-zero over an
/// infinity is not taken.
fn coldExactOrZero(e: *Emit, f: Fast, at: At, dbl: bool, ln: u32, lm: u32) void {
    const t0 = cm.l_t;
    const t7 = cm.l_t + 7;
    if (!dbl) {
        inRange(e, t0, false);
        fastFrom(e, t7);
        e.op(W.i32_and);
        guardFz(e, f, dbl, ln, lm);
        e.open(W.@"if", W.void_t);
        if (f.kind == .fsqrt) {
            pushSD(e, t0);
            pushSD(e, t0);
            e.op(Fo.f64_mul);
            pushSD(e, ln);
        } else if (f.op == 0) {
            pushSD(e, ln);
            pushSD(e, lm);
            e.op(Fo.f64_mul);
            pushSD(e, t0);
        } else {
            pushSD(e, t0);
            pushSD(e, lm);
            e.op(Fo.f64_mul);
            pushSD(e, ln);
        }
        e.op(Fo.f64_ne);
        orIxcIf(e);
        putRes(e, f, t0);
        e.op(W.@"else");
    }
    isZero(e, ln, dbl);
    if (f.kind == .farith and f.op == 0) {
        isZero(e, lm, dbl);
        e.op(W.i32_or);
    }
    if (f.kind == .farith) {
        isZero(e, t0, dbl);
        e.op(W.i32_and);
    }
    fastFrom(e, t7);
    e.op(W.i32_and);
    guardFz(e, f, dbl, ln, lm);
    e.open(W.@"if", W.void_t);
    putRes(e, f, t0);
    e.op(W.@"else");
    fpSlow(e, f, at);
    e.close();
    if (!dbl) e.close();
}

/// Pop the i32 "inexact" and, if set, OR IXC into FPSR.
fn orIxcIf(e: *Emit) void {
    e.open(W.@"if", W.void_t);
    e.get(jc.l_x);
    e.addr();
    e.get(jc.l_x);
    e.addr();
    e.mem(W.i32_load, 2, fpsr_off);
    e.k32(@bitCast(c.FPSR_IXC));
    e.op(W.i32_or);
    e.mem(W.i32_store, 2, fpsr_off);
    e.close();
}

/// FPSR |= the flags in local l (an i64).
fn orFpsr(e: *Emit, l: u32) void {
    e.get(jc.l_x);
    e.addr();
    e.get(jc.l_x);
    e.addr();
    e.mem(W.i32_load, 2, fpsr_off);
    e.get(l);
    e.op(W.i32_wrap);
    e.op(W.i32_or);
    e.mem(W.i32_store, 2, fpsr_off);
}

/// Push the i32 "FPCR.FZ is clear".
fn fzClear(e: *Emit) void {
    e.get(jc.l_x);
    e.addr();
    e.mem(W.i32_load, 2, fpcr_off);
    e.k32(@bitCast(c.FPCR_FZ));
    e.op(W.i32_and);
    e.op(W.i32_eqz);
}

/// Use wasm truncation for finite magnitudes below 2^63. Outside this
/// interval high significand bits may still contribute to the low word.
fn fjcvtzs(e: *Emit, f: Fast, at: At) void {
    if (e.cpu().priv.a64.isa & c.featureBit(.jscvt) == 0) return e.handBack(at.k, at.pc);
    const input = srcLocal(e, vlo(f.n), cm.l_t + 4);
    const integer = cm.l_t;
    const flags = cm.l_t + 1;
    e.get(input);
    e.k64(0x7fff_ffff_ffff_ffff);
    e.op(W.i64_and);
    e.k64(@bitCast(@as(f64, 0x1p63)));
    e.op(W.i64_lt_u);
    fzClear(e);
    e.op(W.i32_and);
    e.op(W.i32_eqz);
    e.open(W.@"if", W.void_t);
    e.handBack(at.k, at.pc);
    e.close();

    pushF(e, input, true);
    e.op(Fo.i64_trunc_f64_s);
    e.tee(integer);
    e.op(W.i32_wrap);
    e.op(W.i64_ext_u);
    cm.set(e, xs(f.d));

    // Overflow takes priority over inexact. Rounding back to double is
    // exact here: any magnitude above 2^53 was integral to begin with.
    e.k64(c.FPSR_IOC);
    e.k64(c.FPSR_IXC);
    e.k64(0);
    e.get(integer);
    e.op(Fo.f64_convert_i64_s);
    pushF(e, input, true);
    e.op(Fo.f64_ne);
    e.op(W.select);
    e.get(integer);
    e.op(W.i32_wrap);
    e.op(W.i64_ext_s);
    e.get(integer);
    e.op(W.i64_ne);
    e.op(W.select);
    e.set(flags);
    orFpsr(e, flags);

    e.k64(c.Z);
    e.k64(0);
    e.get(flags);
    e.op(W.i64_eqz);
    e.get(input);
    e.k64(1 << 63); // -0 sets neither Z nor IXC
    e.op(W.i64_ne);
    e.op(W.i32_and);
    e.op(W.select);
    e.set(cm.l_nzcv);
    alu.exactNow(e);
}

/// Float to integer, rounded toward zero (Z), nearest with ties away (A)
/// or as `rnd` says (N, P, M), also from fixed point (`fbits`). NaN and
/// saturation set IOC. An in-range fraction sets IXC. Only a
/// subnormal flushed by FPCR.FZ needs the interpreter for IDC.
fn fpToInt(e: *Emit, f: Fast, at: At) void {
    const t0 = cm.l_t;
    const t1 = cm.l_t + 1;
    const t2 = cm.l_t + 2;
    const ln = srcLocal(e, vlo(f.n), cm.l_t + 4);
    if (f.h == 1) pushF(e, ln, true) else pushSD(e, ln);
    // Fixed point: * 2^fbits (fbits >= 1) is exact up to an overflow to an
    // infinity, which saturates as the value would.
    if (f.fbits != 0) {
        e.kf(@bitCast(@as(u64, 1023 + @as(u64, f.fbits)) << 52));
        e.op(Fo.f64_mul);
    }
    e.op(Fo.i64_reinterpret);
    e.set(t2);
    // For a binary32 source, adding a signed half in binary64 cannot move an
    // in-range value across the wrong integer. A binary64 source and the
    // other roundings use roundF64 (exact). Keep the source for IXC;
    // range-check the rounded value for IOC.
    const rounded = if (f.kind != .cvtz) cm.l_t + 3 else t2;
    if (f.kind == .cvta and f.h == 0) {
        pushF(e, t2, true);
        e.kf(0.5);
        pushF(e, t2, true);
        e.op(Fo.f64_copysign);
        e.op(Fo.f64_add);
        e.op(Fo.f64_trunc);
        popF(e, rounded, true);
    } else if (f.kind != .cvtz) {
        roundF64(e, t2, if (f.kind == .cvta) 4 else f.rnd, rounded);
        popF(e, rounded, true);
    }
    // The open interval whose values truncate into range (-2^63 - 2048 is
    // the double below -2^63; both bounds fail for a NaN).
    const lo: f64, const hi: f64 = if (f.op == 1)
        .{ -1.0, if (f.q) 18446744073709551616.0 else 4294967296.0 }
    else if (f.q)
        .{ -9223372036854775808.0 - 2048.0, 9223372036854775808.0 }
    else
        .{ -2147483649.0, 2147483648.0 };
    const width: u6 = if (f.q) 63 else 31;
    const umax: u64 = if (f.q) ~@as(u64, 0) else 0xffff_ffff;
    // saturated: NaN 0, negative min, positive max
    const smin: u64 = if (f.op == 1) 0 else @as(u64, 1) << width;
    const smax: u64 = if (f.op == 1) umax else (@as(u64, 1) << width) - 1;
    if (e.x.fp_checked) e.k32(1) else fzOk(e, &.{ln}, f.h == 1, null, .locals);
    e.open(W.@"if", W.void_t);
    pushF(e, rounded, true);
    e.kf(lo);
    e.op(Fo.f64_gt);
    pushF(e, rounded, true);
    e.kf(hi);
    e.op(Fo.f64_lt);
    e.op(W.i32_and);
    e.open(W.@"if", W.void_t);
    pushF(e, rounded, true);
    e.op(if (f.op == 1) Fo.i64_trunc_f64_u else Fo.i64_trunc_f64_s);
    if (!f.q) andMask(e, 0xffff_ffff);
    e.set(t0);
    // IXC if a fraction was cut off
    pushF(e, t2, true);
    e.op(Fo.f64_trunc);
    pushF(e, t2, true);
    e.op(Fo.f64_ne);
    e.op(W.i64_ext_u);
    e.k64(@ctz(c.FPSR_IXC));
    e.op(W.i64_shl);
    e.set(t1);
    e.op(W.@"else");
    e.k64(0);
    e.k64(smin);
    e.k64(smax);
    e.get(t2);
    e.k64(0);
    e.op(W.i64_lt_s); // the sign bit
    e.op(W.select);
    pushF(e, t2, true);
    pushF(e, t2, true);
    e.op(Fo.f64_ne); // NaN
    e.op(W.select);
    e.set(t0);
    e.k64(c.FPSR_IOC);
    e.set(t1);
    e.close();
    e.get(t0);
    if (f.vr) cm.setScalar(e, vlo(f.d)) else cm.set(e, xs(f.d));
    orFpsr(e, t1);
    e.op(W.@"else");
    fpSlow(e, f, at);
    e.close();
}

fn f32zero(e: *Emit) void {
    e.op(0x43); // f32.const 0
    e.ops(&.{ 0, 0, 0, 0 });
}

fn kf32(e: *Emit, bits_: u32) void {
    e.op(0x43); // f32.const
    e.ops(&.{ @truncate(bits_), @truncate(bits_ >> 8), @truncate(bits_ >> 16), @truncate(bits_ >> 24) });
}

/// Write the result in local l to Sd/Dd, its sign flipped for FNMUL (Arm's
/// FPNeg of the product, also of a NaN).
fn putRes(e: *Emit, f: Fast, l: u32) void {
    e.get(l);
    if (f.neg) {
        e.k64(if (f.h == 1) @as(u64, 1) << 63 else 1 << 31);
        e.op(W.i64_xor);
    }
    cm.setScalar(e, vlo(f.d));
}

/// Push the f64 in local l (raw bits) rounded to an integral value: rnd 0
/// to nearest with ties to even, 1 towards +inf, 2 towards -inf, 3 towards
/// zero, 4 to nearest with ties away (the truncation, one more away from
/// zero where the cut fraction, exact, is at least a half; local tmp holds
/// the truncation). Exact (IEEE roundToIntegral), a zero result keeps the
/// sign, infinities stay; a NaN gives some NaN (callers exclude it).
fn roundF64(e: *Emit, l: u32, rnd: u8, tmp: u32) void {
    pushF(e, l, true);
    switch (rnd) {
        0 => e.op(Fo.f64_nearest),
        1 => e.op(W.f64_ceil),
        2 => e.op(Fo.f64_floor),
        3 => e.op(Fo.f64_trunc),
        else => {
            e.op(Fo.f64_trunc);
            popF(e, tmp, true);
            pushF(e, tmp, true);
            e.kf(1.0);
            pushF(e, l, true);
            e.op(Fo.f64_copysign);
            e.op(Fo.f64_add);
            pushF(e, tmp, true);
            pushF(e, l, true);
            pushF(e, tmp, true);
            e.op(Fo.f64_sub);
            e.op(Fo.f64_abs);
            e.kf(0.5);
            e.op(W.f64_ge);
            e.op(W.select);
        },
    }
}

/// FRINTN, FRINTP, FRINTM, FRINTZ, FRINTA, FRINTX, FRINTI (S, D): the
/// value in binary64 (a single's is exact there) rounded by roundF64,
/// FRINTX and FRINTI by FPCR.RMode (all four roundings, one picked by a
/// select), narrowed back exactly. The fast path: the operand is not a NaN
/// (quieting, DN, IOC) and, with FPCR.FZ set, not a denormal (IDC, a
/// flushed zero). Then no flag arises but FRINTX's IXC (the result differs
/// from the operand), and wasm's result is Arm's. Locals: t0 the result,
/// t2 the operand as a double, t3 scratch, t4 the operand where Vn has no
/// local of its own, t7 FPCR and FPSR (FRINTX, FRINTI).
fn frint(e: *Emit, f: Fast, at: At) void {
    const dbl = f.h == 1;
    const t0 = cm.l_t;
    const t2 = cm.l_t + 2;
    const t3 = cm.l_t + 3;
    const t7 = cm.l_t + 7;
    const dyn = f.rnd >= 6;
    const ln = srcLocal(e, vlo(f.n), cm.l_t + 4);
    if (dbl) pushF(e, ln, true) else pushSD(e, ln);
    e.op(Fo.i64_reinterpret);
    e.set(t2);
    if (dyn) {
        e.get(jc.l_x);
        e.addr();
        e.mem(W.i64_load, 2, fpcr_off);
        e.set(t7);
        // RMode (FPCR bits 23..22): bit 22 picks ceil over nearest and
        // trunc over floor, bit 23 the second pair.
        roundF64(e, t2, 0, t3);
        roundF64(e, t2, 1, t3);
        rmodeBitClear(e, t7, c.FPCR_RMODE_SHIFT);
        e.op(W.select);
        roundF64(e, t2, 2, t3);
        roundF64(e, t2, 3, t3);
        rmodeBitClear(e, t7, c.FPCR_RMODE_SHIFT);
        e.op(W.select);
        rmodeBitClear(e, t7, c.FPCR_RMODE_SHIFT + 1);
        e.op(W.select);
    } else roundF64(e, t2, f.rnd, t3);
    if (!dbl) e.op(Fo.f32_demote);
    popF(e, t0, dbl);
    pushF(e, t2, true);
    pushF(e, t2, true);
    e.op(W.f64_eq);
    if (!e.x.fp_checked) {
        fzOk(e, &.{ln}, dbl, if (dyn) t7 else null, .locals);
        e.op(W.i32_and);
    }
    e.open(W.@"if", W.void_t);
    if (f.rnd == 6) { // FRINTX: IXC when the value changed
        if (dbl) pushF(e, t0, true) else pushSD(e, t0);
        pushF(e, t2, true);
        e.op(W.f64_ne);
        orIxcIf(e);
    }
    e.get(t0);
    cm.setScalar(e, vlo(f.d));
    e.op(W.@"else");
    fpSlow(e, f, at);
    e.close();
}

/// Push the i32 "bit `b` of the FPCR in local l (FPCR and FPSR) is clear".
fn rmodeBitClear(e: *Emit, l: u32, b: u6) void {
    e.get(l);
    e.k64(@as(u64, 1) << b);
    e.op(W.i64_and);
    e.op(W.i64_eqz);
}

/// Push the i32 "FPSR.IXC is set" from FPCR and FPSR as loaded into local l.
fn ixcSet(e: *Emit, l: u32) void {
    e.get(l);
    e.k64(@as(u64, c.FPSR_IXC) << 32);
    e.op(W.i64_and);
    e.op(W.i64_eqz);
    e.op(W.i32_eqz);
}

/// Push the i32 "the biased exponent fields of the floats in locals la and
/// lb add up to at least 151 (single) or 1076 (double)": the units in the
/// last place of normal factors then multiply to at least the smallest
/// denormal (2^(ea - 150) * 2^(eb - 150) >= 2^-149, 2^(ea - 1075) * 2^(eb -
/// 1075) >= 2^-1074); a denormal or zero factor counts as exponent 0, less
/// than its own, so the test is conservative.
fn fineProduct(e: *Emit, la: u32, lb: u32, dbl: bool) void {
    for ([_]u32{ la, lb }, 0..) |l, i| {
        e.get(l);
        e.k64(if (dbl) 52 else 23);
        e.op(W.i64_shr_u);
        e.k64(if (dbl) 0x7ff else 0xff);
        e.op(W.i64_and);
        if (i == 1) e.op(W.i64_add);
    }
    e.k64(if (dbl) 1076 else 151);
    e.op(W.i64_ge_u);
}
