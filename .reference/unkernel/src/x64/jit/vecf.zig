// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa
//
// vec_f (ops_f.zig) in wasm SIMD: packed float arithmetic, compares,
// conversions and rounding, float compares into RFLAGS, PTEST, and the float
// data movement.
//
// The float kinds keep vec.zig's scalar scheme, lane-parallel: wasm computes
// the IEEE result in round-to-nearest, which is the x86 one when MXCSR has
// every exception masked and RC nearest (vec.mxcsrFast; FTZ and DAZ only
// matter for what is handed back below), no input is a denormal (DE, DAZ)
// or a NaN (IE, x86's NaN propagation; wasm's NaN results are not
// deterministic), and every result is a normal number away from the edge
// binades (no OE, UE, FTZ) or an exact zero. Unless the sticky PE flag is
// already set, the results must also be exact: TwoSum for sums, products
// in binary64 for binary32 products, quotients and roots, and the integer
// tests of vec.exactScalar per lane for binary64 products and quotients.
// Compares, MIN and MAX take NaNs when IE is already set (their results are
// deterministic). Whatever fails hands back before any register changes;
// the reference executor then sets the flags or raises #XM.
const std = @import("std");
const ops = @import("../ops.zig");
const of = ops.vf;
const state = @import("../state.zig");
const jc = @import("../../emu/jitcore.zig");
const jit = @import("emit.zig");
const cm = @import("common.zig");
const vec = @import("vec.zig");
const Op = ops.Op;
const Use = jit.Use;
const Emit = jit.Emit;
const At = jit.At;
const W = jc.W;
const S = cm.S;
const Src = vec.Src;

/// wasm SIMD and scalar float opcodes the other files do not name.
const F = struct {
    const f32x4_splat = 0x13;
    const f64x2_splat = 0x14;
    const f32x4_extract_lane = 0x1f;
    const f32x4_replace_lane = 0x20;
    const f64x2_extract_lane = 0x21;
    const f64x2_replace_lane = 0x22;
    const i32x4_lt_u = 0x3a;
    const i32x4_ge_u = 0x40;
    const f32x4_eq = 0x41;
    const f32x4_ne = 0x42;
    const f32x4_lt = 0x43;
    const f32x4_gt = 0x44;
    const f32x4_le = 0x45;
    const f32x4_ge = 0x46;
    const f64x2_eq = 0x47;
    const f64x2_ne = 0x48;
    const f64x2_lt = 0x49;
    const f64x2_gt = 0x4a;
    const f64x2_le = 0x4b;
    const f64x2_ge = 0x4c;
    const v128_any_true = 0x53;
    const f32x4_demote_f64x2_zero = 0x5e;
    const f64x2_promote_low_f32x4 = 0x5f;
    const f32x4_ceil = 0x67;
    const f32x4_floor = 0x68;
    const f32x4_trunc = 0x69;
    const f32x4_nearest = 0x6a;
    const f64x2_ceil = 0x74;
    const f64x2_floor = 0x75;
    const f64x2_trunc = 0x7a;
    const f64x2_nearest = 0x94;
    const i32x4_all_true = 0xa3;
    const i32x4_bitmask = 0xa4;
    const i64x2_bitmask = 0xc4;
    const i64x2_shr_u = 0xcd;
    const i64x2_mul = 0xd5;
    const i64x2_lt_s = 0xd8;
    const f32x4_abs = 0xe0;
    const f32x4_sqrt = 0xe3;
    const f32x4_add = 0xe4;
    const f32x4_sub = 0xe5;
    const f32x4_mul = 0xe6;
    const f32x4_div = 0xe7;
    const f64x2_abs = 0xec;
    const f64x2_sqrt = 0xef;
    const f64x2_add = 0xf0;
    const f64x2_sub = 0xf1;
    const f64x2_mul = 0xf2;
    const f64x2_div = 0xf3;
    const i32x4_trunc_sat_f32x4_s = 0xf8;
    const f32x4_convert_i32x4_s = 0xfa;
    const i32x4_trunc_sat_f64x2_s_zero = 0xfc;
    const f64x2_convert_low_i32x4_s = 0xfe;
    const f32x4_relaxed_madd = 0x105;
    const f32x4_relaxed_nmadd = 0x106;
    const f64x2_relaxed_madd = 0x107;
    const f64x2_relaxed_nmadd = 0x108;
    // scalar
    const f32_ne = 0x5c;
    const f32_gt = 0x5e;
    const f32_ge = 0x60;
    const f32_lt = 0x5d;
    const f32_abs = 0x8b;
    const f32_trunc = 0x8f;
    const f32_nearest = 0x90;
    const f64_abs = 0x99;
    const i32_trunc_f32_s = 0xa8;
    const i32_trunc_f64_s = 0xaa;
    const i64_trunc_f32_s = 0xae;
    const i64_trunc_f64_s = 0xb0;
    const i32_lt_u = 0x49;
};

// v128 temporaries: l_q + 0..5 (vec.mem_src is l_q + 6, 7)
const q_r0 = cm.l_q;
const q_r1 = cm.l_q + 1;
const q_a = cm.l_q + 2;
const q_b = cm.l_q + 3;
const q_t = cm.l_q + 4;
const q_u = cm.l_q + 5;
// i32 accumulators: whether every lane is in range, and exact
const w_rng = cm.l_w + 6;
const w_ex = cm.l_w + 7;

const mask_6flags: u64 = ~(state.CF | state.PF | state.AF | state.ZF | state.SF | state.OF);

pub fn usage(o: Op) Use {
    const s1: u8 = o.e >> 4;
    const s2: u8 = o.e & 0xf;
    return switch (of.kind(o)) {
        .cvt2si, .movmsk => .{ .write = cm.xbit(o.d), .vread = cm.vbit(s2) },
        .comi, .ptest => .{ .vread = cm.vbit(s1) | cm.vbit(s2), .flags_read = true, .flags_write = true },
        else => .{ .vread = cm.vbit(s1) | cm.vbit(s2), .vwrite = cm.vbit(o.d) },
    };
}

inline fn lo(n: u8) u32 {
    return cm.vloLoc(n);
}

inline fn hi(n: u8) u32 {
    return cm.vhiLoc(n);
}

fn half(n: u8, h: usize) u32 {
    return if (h == 0) lo(n) else hi(n);
}

fn srcHalf(b: Src, h: usize) u32 {
    return if (h == 0) b.lo else b.hi;
}

fn fv(e: *Emit, wide: bool, op32: u32, op64: u32) void {
    e.vop(if (wide) op64 else op32);
}

/// A v128 of `v` in every f32 (f64) lane.
fn splatF(e: *Emit, wide: bool, v: f64) void {
    if (wide) {
        const b: u64 = @bitCast(v);
        cm.k128(e, b, b);
    } else {
        const x: u64 = @as(u32, @bitCast(@as(f32, @floatCast(v))));
        cm.k128(e, x | x << 32, x | x << 32);
    }
}

fn minNormal(wide: bool) f64 {
    return if (wide) std.math.floatMin(f64) else std.math.floatMin(f32);
}

/// Lanes of v128 local `l` that are zero, normal or infinite (not a
/// denormal or NaN).
fn okInput(e: *Emit, l: u32, wide: bool) void {
    e.get(l);
    fv(e, wide, F.f32x4_abs, F.f64x2_abs);
    splatF(e, wide, minNormal(wide));
    fv(e, wide, F.f32x4_ge, F.f64x2_ge);
    e.get(l);
    if (e.x.fp_checked and e.x.fp_level == 1) e.get(cm.l_fpk) else splatF(e, wide, 0);
    fv(e, wide, F.f32x4_eq, F.f64x2_eq);
    e.vop(S.v128_or);
}

/// Lanes of `l` that are not denormal (zero, normal, Inf or NaN; NaN/Inf
/// are caught by the result check).
fn notDenormal(e: *Emit, l: u32, wide: bool) void {
    if (!wide) {
        e.get(l);
        e.vop(F.f32x4_abs);
        cm.k128(e, 0x0000_0001_0000_0001, 0x0000_0001_0000_0001);
        e.vop(S.i32x4_sub);
        cm.k128(e, 0x007f_ffff_007f_ffff, 0x007f_ffff_007f_ffff);
        e.vop(F.i32x4_ge_u);
        return;
    }
    okInput(e, l, true);
}

/// Lanes of `l` that are denormal.
fn denormal(e: *Emit, l: u32, wide: bool) void {
    e.get(l);
    fv(e, wide, F.f32x4_abs, F.f64x2_abs);
    splatF(e, wide, minNormal(wide));
    fv(e, wide, F.f32x4_lt, F.f64x2_lt);
    e.get(l);
    splatF(e, wide, 0);
    fv(e, wide, F.f32x4_ne, F.f64x2_ne);
    e.vop(S.v128_and);
}

/// Lanes of `l` that are NaN.
fn nan(e: *Emit, l: u32, wide: bool) void {
    e.get(l);
    e.get(l);
    fv(e, wide, F.f32x4_ne, F.f64x2_ne);
}

/// Lanes of result `l` that are normal and away from the edge binades
/// (exponent 2 to max - 1): no overflow, underflow or FTZ.
fn safeResult(e: *Emit, l: u32, wide: bool) void {
    if (!wide) {
        e.get(l);
        e.vop(F.f32x4_abs);
        cm.k128(e, 0x0100_0000_0100_0000, 0x0100_0000_0100_0000);
        e.vop(S.i32x4_sub);
        cm.k128(e, 0x7e00_0000_7e00_0000, 0x7e00_0000_7e00_0000);
        e.vop(F.i32x4_lt_u);
    } else {
        e.get(l);
        e.vop(F.f64x2_abs);
        cm.k128(e, 0x7fe0_0000_0000_0000, 0x7fe0_0000_0000_0000);
        e.vop(S.i64x2_add);
        cm.k128(e, 0xffc0_0000_0000_0000, 0xffc0_0000_0000_0000);
        e.vop(F.i64x2_lt_s);
    }
}

/// Lanes of result `l` that are normal (exponent 1 to max - 1): finite and
/// not denormal (for level 1 add/sub where FTZ=0, PE=1).
fn normalResult(e: *Emit, l: u32, wide: bool) void {
    if (!wide) {
        e.get(l);
        e.vop(F.f32x4_abs);
        cm.k128(e, 0x0080_0000_0080_0000, 0x0080_0000_0080_0000);
        e.vop(S.i32x4_sub);
        cm.k128(e, 0x7f00_0000_7f00_0000, 0x7f00_0000_7f00_0000);
        e.vop(F.i32x4_lt_u);
    } else {
        e.get(l);
        e.vop(F.f64x2_abs);
        cm.k128(e, 0x7ff0_0000_0000_0000, 0x7ff0_0000_0000_0000);
        e.vop(S.i64x2_add);
        cm.k128(e, 0xffe0_0000_0000_0000, 0xffe0_0000_0000_0000);
        e.vop(F.i64x2_lt_s);
    }
}

fn isZero(e: *Emit, l: u32, wide: bool) void {
    e.get(l);
    if (e.x.fp_checked and e.x.fp_level == 1) e.get(cm.l_fpk) else splatF(e, wide, 0);
    fv(e, wide, F.f32x4_eq, F.f64x2_eq);
}

/// i32 accumulator `w` (&=) whether every lane of the mask on the stack is
/// all ones (`bitmask == all`, 2 x86 insns in V8 vs 5 for `all_true`).
fn accLanes(e: *Emit, w: u32, first: bool, wide: bool) void {
    e.vop(if (wide) F.i64x2_bitmask else F.i32x4_bitmask);
    e.k32(if (wide) 0b11 else 0b1111);
    e.op(W.i32_eq);
    if (!first) {
        e.get(w);
        e.op(W.i32_and);
    }
    e.set(w);
}

fn acc(e: *Emit, w: u32, first: bool) void {
    accLanes(e, w, first, false);
}

/// IE (MXCSR bit 0) of the cached MXCSR, as 0 or 1 (after vec.mxcsrFast).
fn ieSet(e: *Emit) void {
    e.get(vec.fp_mxcsr);
    e.k32(1);
    e.op(W.i32_and);
}

/// Hand back unless the i32 on the stack is nonzero.
fn guard(e: *Emit, at: At) void {
    e.op(W.i32_eqz);
    e.open(W.@"if", W.void_t);
    e.handBack(at.k, at.pc);
    e.close();
}

/// The high two f32 lanes of `l` moved to the low two.
fn highPair(e: *Emit, l: u32) void {
    e.get(l);
    e.get(l);
    e.vop(S.i8x16_shuffle);
    e.ops(&.{ 8, 9, 10, 11, 12, 13, 14, 15, 8, 9, 10, 11, 12, 13, 14, 15 });
}

fn promote(e: *Emit, l: u32, high: bool) void {
    if (high) highPair(e, l) else e.get(l);
    e.vop(F.f64x2_promote_low_f32x4);
}

/// Mask of 64-bit lanes (two per f32 half) where promote(x) * promote(y) ==
/// promote(z), for f32 lanes of locals x, y, z: products of binary32
/// values are exact in binary64.
fn productEq32(e: *Emit, x: u32, y: u32, z: u32) void {
    for (0..2) |p| {
        promote(e, x, p == 1);
        promote(e, y, p == 1);
        e.vop(F.f64x2_mul);
        promote(e, z, p == 1);
        e.vop(F.f64x2_eq);
    }
    e.vop(S.v128_and);
}

/// d = (lo, hi) from q_r0 and q_r1 (the high half zero for VEX.128, kept
/// for legacy SSE).
fn writeResult(e: *Emit, dst: u8, is_vex: bool, is_256: bool) void {
    e.get(q_r0);
    e.set(lo(dst));
    if (is_256) {
        e.get(q_r1);
        e.set(hi(dst));
    } else vec.storeDst(e, dst, is_vex, false);
}

pub fn emit(e: *Emit, o: Op, at: At, b: Src) void {
    const is_vex = (o.sz & 0x80) != 0;
    const is_256 = (o.sz & 0x40) != 0;
    switch (of.kind(o)) {
        .arith => arith(e, o, at, b, is_vex, is_256),
        .minmax, .cmp => compare(e, o, at, b, is_vex, is_256),
        .sqrt => sqrt(e, o, at, b, is_vex, is_256),
        .cvt2si => cvt2si(e, o, at, b),
        .comi => comi(e, o, at, b),
        .cvt => cvt(e, o, at, b, is_vex, is_256),
        .round => round(e, o, at, b, is_vex, is_256),
        .ptest => ptest(e, o, b, is_256),
        .movmsk => {
            const wide = (o.imm & 8) != 0;
            e.get(b.lo);
            e.vop(if (wide) F.i64x2_bitmask else F.i32x4_bitmask);
            if (is_256) {
                e.get(b.hi);
                e.vop(if (wide) F.i64x2_bitmask else F.i32x4_bitmask);
                e.k32(if (wide) 2 else 4);
                e.op(W.i32_shl);
                e.op(W.i32_or);
            }
            e.op(W.i64_ext_u);
            e.set(cm.localGpr(o.d));
        },
        else => move(e, o, b, is_vex, is_256),
    }
}

// ---- arithmetic ------------------------------------------------------------

fn arith(e: *Emit, o: Op, at: At, b: Src, is_vex: bool, is_256: bool) void {
    const wide = (o.imm & 8) != 0;
    const k: of.Arith = @enumFromInt(o.imm & 7);
    const s1: u8 = o.e >> 4;
    const s2_reg: ?u8 = if (b.lo == cm.l_q + 6) null else o.e & 0xf;
    const halves: usize = if (is_256) 2 else 1;
    const lvl: u8 = if (e.x.fp_checked) e.x.fp_level else 0;
    // the basic operation of a, b once rearranged: sums use TwoSum
    const basic: u2 = switch (k) {
        .add, .addsub, .hadd => 0,
        .sub, .hsub => 1,
        .mul => 2,
        .div => 3,
    };
    const lane_exact = !(wide and basic >= 2);
    // Keep the MXCSR test under the range result on the Wasm stack (level 0 only).
    if (lvl == 0) vec.mxcsrFast(e);
    for (0..halves) |h| {
        const a_l = half(s1, h);
        const b_l = srcHalf(b, h);
        // the operands, rearranged: q_a and q_b
        switch (k) {
            .hadd, .hsub => {
                const even: []const u8 = if (wide) &.{ 0, 1, 2, 3, 4, 5, 6, 7, 16, 17, 18, 19, 20, 21, 22, 23 } else &.{ 0, 1, 2, 3, 8, 9, 10, 11, 16, 17, 18, 19, 24, 25, 26, 27 };
                const odd: []const u8 = if (wide) &.{ 8, 9, 10, 11, 12, 13, 14, 15, 24, 25, 26, 27, 28, 29, 30, 31 } else &.{ 4, 5, 6, 7, 12, 13, 14, 15, 20, 21, 22, 23, 28, 29, 30, 31 };
                e.get(a_l);
                e.get(b_l);
                e.vop(S.i8x16_shuffle);
                e.ops(even);
                e.set(q_a);
                e.get(a_l);
                e.get(b_l);
                e.vop(S.i8x16_shuffle);
                e.ops(odd);
                e.set(q_b);
            },
            .addsub => {
                e.get(a_l);
                e.set(q_a);
                // a - b == a + (-b): negate the even lanes of b
                e.get(b_l);
                if (wide) cm.k128(e, 0x8000_0000_0000_0000, 0) else cm.k128(e, 0x8000_0000, 0x8000_0000);
                e.vop(S.v128_xor);
                e.set(q_b);
            },
            else => {
                e.get(a_l);
                e.set(q_a);
                e.get(b_l);
                e.set(q_b);
            },
        }
        const r_l = if (h == 0) q_r0 else q_r1;
        e.get(q_a);
        e.get(q_b);
        e.vop(switch (basic) {
            0 => if (wide) F.f64x2_add else F.f32x4_add,
            1 => if (wide) F.f64x2_sub else F.f32x4_sub,
            2 => if (wide) F.f64x2_mul else F.f32x4_mul,
            3 => if (wide) F.f64x2_div else F.f32x4_div,
        });
        e.set(r_l);
        if (lvl == 2) {
            // All 5 non-IE flags set, FTZ=0, DAZ=0: only a NaN result hands back.
            nan(e, r_l, wide);
            if (h == 1) e.vop(S.v128_or);
            continue;
        }
        // range
        const ok_h: u16 = if (wide) (if (h == 0) e.x.vec.ok_lo64 else e.x.vec.ok_hi64) else (if (h == 0) e.x.vec.ok_lo32 else e.x.vec.ok_hi32);
        const rearr = k == .hadd or k == .hsub;
        const a_ok = !rearr and (ok_h & cm.vbit(s1)) != 0;
        const b_ok = !rearr and if (s2_reg) |r2| (ok_h & cm.vbit(r2)) != 0 else false;
        const both_ok = rearr and (ok_h & cm.vbit(s1)) != 0 and (if (s2_reg) |r2| (ok_h & cm.vbit(r2)) != 0 else false);
        var have_mask = false;
        if (!both_ok) {
            if (!a_ok) {
                notDenormal(e, q_a, wide);
                have_mask = true;
            }
            if (!b_ok and !(s2_reg != null and s2_reg.? == s1 and !rearr)) {
                notDenormal(e, q_b, wide);
                if (have_mask) e.vop(S.v128_and) else have_mask = true;
            }
        }
        if (lvl == 1 and basic <= 1) normalResult(e, r_l, wide) else safeResult(e, r_l, wide);
        isZero(e, r_l, wide);
        switch (basic) {
            0, 1 => {},
            2 => {
                isZero(e, q_a, wide);
                isZero(e, q_b, wide);
                e.vop(S.v128_or);
                e.vop(S.v128_and);
            },
            3 => {
                isZero(e, q_a, wide);
                e.vop(S.v128_and);
            },
        }
        e.vop(S.v128_or);
        if (have_mask) e.vop(S.v128_and);
        accLanes(e, w_rng, h == 0, wide);
        if (lvl == 1 or !lane_exact) continue;
        // PE is sticky. Once set, an inexact operation cannot change it.
        // Retain the operand and result range checks on both paths.
        e.get(vec.fp_mxcsr);
        e.k32(0x20);
        e.op(W.i32_and);
        e.op(W.i32_eqz);
        e.open(W.@"if", W.void_t);
        switch (basic) {
            0, 1 => {
                // TwoSum: bb = r - a; error = (a - (r - bb)) + (b' - bb), b' = ±b
                const sub: u32 = if (wide) F.f64x2_sub else F.f32x4_sub;
                e.get(r_l);
                e.get(q_a);
                e.vop(sub);
                e.set(q_t);
                e.get(q_a);
                e.get(r_l);
                e.get(q_t);
                e.vop(sub);
                e.vop(sub);
                e.get(q_b);
                if (basic == 1) {
                    if (wide) cm.k128(e, 0x8000_0000_0000_0000, 0x8000_0000_0000_0000) else cm.k128(e, 0x8000_0000_8000_0000, 0x8000_0000_8000_0000);
                    e.vop(S.v128_xor);
                }
                e.get(q_t);
                e.vop(sub);
                e.vop(if (wide) F.f64x2_add else F.f32x4_add);
                // exact iff the error is zero
                splatF(e, wide, 0);
                fv(e, wide, F.f32x4_eq, F.f64x2_eq);
                accLanes(e, w_rng, false, wide);
            },
            2 => {
                productEq32(e, q_a, q_b, r_l);
                accLanes(e, w_rng, false, true);
            },
            3 => {
                productEq32(e, r_l, q_b, q_a);
                accLanes(e, w_rng, false, true);
            },
        }
        e.close();
    }
    if (lvl == 2) {
        e.vop(F.v128_any_true);
        e.open(W.@"if", W.void_t);
        e.handBack(at.k, at.pc);
        e.close();
        writeResult(e, o.d, is_vex, is_256);
        e.x.vec.clearOk(cm.vbit(o.d));
        return;
    }
    e.get(w_rng);
    if (lvl == 0) e.op(W.i32_and);
    guard(e, at);
    if (lvl == 0 and !lane_exact) {
        // binary64 products and quotients: vec.exactScalar per lane
        e.get(vec.fp_mxcsr);
        e.k32(0x20);
        e.op(W.i32_and);
        e.op(W.i32_eqz);
        e.open(W.@"if", W.void_t);
        for (0..halves) |h| for (0..2) |i| {
            const li: u8 = @intCast(i);
            for ([_]u32{ half(s1, h), srcHalf(b, h), if (h == 0) q_r0 else q_r1 }, 0..) |l, j| {
                e.get(l);
                e.vlane(S.i64x2_extract_lane, li);
                e.set(cm.l_t + @as(u32, @intCast(j)));
            }
            vec.exactScalar(e, basic, true);
            guard(e, at);
        };
        e.close();
    }
    writeResult(e, o.d, is_vex, is_256);
    if (wide) {
        e.x.vec.ok_lo64 |= cm.vbit(s1);
        if (is_256) e.x.vec.ok_hi64 |= cm.vbit(s1);
        if (s2_reg) |r2| {
            e.x.vec.ok_lo64 |= cm.vbit(r2);
            if (is_256) e.x.vec.ok_hi64 |= cm.vbit(r2);
        }
    } else {
        e.x.vec.ok_lo32 |= cm.vbit(s1);
        if (is_256) e.x.vec.ok_hi32 |= cm.vbit(s1);
        if (s2_reg) |r2| {
            e.x.vec.ok_lo32 |= cm.vbit(r2);
            if (is_256) e.x.vec.ok_hi32 |= cm.vbit(r2);
        }
    }
    e.x.vec.setVecOk(o.d, wide, is_vex, is_256);
}

// ---- MIN, MAX and CMP ---------------------------------------------------------

/// The CMPPS/PD predicate `pred` on f32/f64 lanes of q_a, q_b (any NaN
/// gives the predicate's unordered result).
fn predicate(e: *Emit, pred: u5, wide: bool) void {
    const p: u4 = @truncate(pred);
    const cmpOp = struct {
        fn f(em: *Emit, w: bool, c32: u32, c64: u32) void {
            em.get(q_a);
            em.get(q_b);
            fv(em, w, c32, c64);
        }
    }.f;
    switch (p) {
        0 => cmpOp(e, wide, F.f32x4_eq, F.f64x2_eq),
        1, 9 => if (p == 1) cmpOp(e, wide, F.f32x4_lt, F.f64x2_lt) else {
            cmpOp(e, wide, F.f32x4_ge, F.f64x2_ge);
            e.vop(S.v128_not);
        },
        2, 10 => if (p == 2) cmpOp(e, wide, F.f32x4_le, F.f64x2_le) else {
            cmpOp(e, wide, F.f32x4_gt, F.f64x2_gt);
            e.vop(S.v128_not);
        },
        3, 7 => {
            nan(e, q_a, wide);
            nan(e, q_b, wide);
            e.vop(S.v128_or);
            if (p == 7) e.vop(S.v128_not);
        },
        4 => cmpOp(e, wide, F.f32x4_ne, F.f64x2_ne),
        5 => {
            cmpOp(e, wide, F.f32x4_lt, F.f64x2_lt);
            e.vop(S.v128_not);
        },
        6 => {
            cmpOp(e, wide, F.f32x4_le, F.f64x2_le);
            e.vop(S.v128_not);
        },
        8 => {
            cmpOp(e, wide, F.f32x4_eq, F.f64x2_eq);
            nan(e, q_a, wide);
            e.vop(S.v128_or);
            nan(e, q_b, wide);
            e.vop(S.v128_or);
        },
        11 => cm.k128(e, 0, 0),
        12 => {
            // ordered and not equal
            cmpOp(e, wide, F.f32x4_lt, F.f64x2_lt);
            cmpOp(e, wide, F.f32x4_gt, F.f64x2_gt);
            e.vop(S.v128_or);
        },
        13 => cmpOp(e, wide, F.f32x4_ge, F.f64x2_ge),
        14 => cmpOp(e, wide, F.f32x4_gt, F.f64x2_gt),
        15 => cm.k128(e, std.math.maxInt(u64), std.math.maxInt(u64)),
    }
}

/// MIN/MAX: a < b (a > b) ? a : b, the second operand for equal values or
/// a NaN. CMP: the predicate. No denormal; a NaN only with IE set.
fn compare(e: *Emit, o: Op, at: At, b: Src, is_vex: bool, is_256: bool) void {
    const wide = (o.imm & 8) != 0;
    const s1: u8 = o.e >> 4;
    const is_cmp = of.kind(o) == .cmp;
    for (0..(if (is_256) @as(usize, 2) else 1)) |h| {
        e.get(half(s1, h));
        e.set(q_a);
        e.get(srcHalf(b, h));
        e.set(q_b);
        if (is_cmp) predicate(e, @truncate(o.imm >> 4), wide) else {
            e.get(q_a);
            e.get(q_b);
            e.get(q_a);
            e.get(q_b);
            if ((o.imm & 1) != 0) fv(e, wide, F.f32x4_gt, F.f64x2_gt) else fv(e, wide, F.f32x4_lt, F.f64x2_lt);
            e.vop(S.v128_bitselect);
        }
        e.set(if (h == 0) q_r0 else q_r1);
        // no denormal (w_rng), no NaN (w_ex)
        denormal(e, q_a, wide);
        denormal(e, q_b, wide);
        e.vop(S.v128_or);
        e.vop(F.v128_any_true);
        e.op(W.i32_eqz);
        if (h != 0) {
            e.get(w_rng);
            e.op(W.i32_and);
        }
        e.set(w_rng);
        nan(e, q_a, wide);
        nan(e, q_b, wide);
        e.vop(S.v128_or);
        e.vop(F.v128_any_true);
        e.op(W.i32_eqz);
        if (h != 0) {
            e.get(w_ex);
            e.op(W.i32_and);
        }
        e.set(w_ex);
    }
    vec.mxcsrFast(e);
    e.get(w_rng);
    e.op(W.i32_and);
    ieSet(e);
    e.get(w_ex);
    e.op(W.i32_or);
    e.op(W.i32_and);
    guard(e, at);
    writeResult(e, o.d, is_vex, is_256);
    e.x.vec.clearOk(cm.vbit(o.d));
}

// ---- SQRT ----------------------------------------------------------------------

fn sqrt(e: *Emit, o: Op, at: At, b: Src, is_vex: bool, is_256: bool) void {
    const wide = (o.imm & 8) != 0;
    const halves: usize = if (is_256) 2 else 1;
    const lvl: u8 = if (e.x.fp_checked) e.x.fp_level else 0;
    for (0..halves) |h| {
        const x = srcHalf(b, h);
        const r_l = if (h == 0) q_r0 else q_r1;
        e.get(x);
        fv(e, wide, F.f32x4_sqrt, F.f64x2_sqrt);
        e.set(r_l);
        if (lvl == 2) {
            nan(e, r_l, wide);
            if (h == 1) e.vop(S.v128_or);
            continue;
        }
        // a positive normal (not infinite) or a zero
        e.get(x);
        splatF(e, wide, minNormal(wide));
        fv(e, wide, F.f32x4_ge, F.f64x2_ge);
        e.get(x);
        if (!wide and lvl == 1) e.get(cm.l_fpk + 2) else splatF(e, wide, std.math.inf(f64));
        fv(e, wide, F.f32x4_lt, F.f64x2_lt);
        e.vop(S.v128_and);
        isZero(e, x, wide);
        e.vop(S.v128_or);
        accLanes(e, w_rng, h == 0, wide);
        if (lvl == 0 and !wide) {
            // exact: r*r (exact in binary64) equals the input
            productEq32(e, r_l, r_l, x);
            accLanes(e, w_ex, h == 0, true);
        }
    }
    if (lvl == 2) {
        e.vop(F.v128_any_true);
        e.open(W.@"if", W.void_t);
        e.handBack(at.k, at.pc);
        e.close();
        writeResult(e, o.d, is_vex, is_256);
        e.x.vec.clearOk(cm.vbit(o.d));
        return;
    }
    e.get(w_rng);
    if (lvl == 0) {
        vec.mxcsrFast(e);
        e.op(W.i32_and);
    }
    guard(e, at);
    if (lvl == 0) {
        if (!wide) {
            vec.peSet(e);
            e.get(w_ex);
            e.op(W.i32_or);
            guard(e, at);
        } else {
            e.get(vec.fp_mxcsr);
            e.k32(0x20);
            e.op(W.i32_and);
            e.op(W.i32_eqz);
            e.open(W.@"if", W.void_t);
            for (0..halves) |h| for (0..2) |i| {
                const li: u8 = @intCast(i);
                const lr = cm.l_t + 2;
                const lx = cm.l_t + 1;
                e.get(srcHalf(b, h));
                e.vlane(S.i64x2_extract_lane, li);
                e.set(lx);
                e.get(if (h == 0) q_r0 else q_r1);
                e.vlane(S.i64x2_extract_lane, li);
                e.set(lr);
                // r*r is representable (odd part of r's significand at most
                // floor(sqrt(2^53 - 1))) and equals the input; or a zero
                e.get(lr);
                e.k64(0x000f_ffff_ffff_ffff);
                e.op(W.i64_and);
                e.k64(@as(u64, 1) << 52);
                e.op(W.i64_or);
                e.tee(cm.l_t + 3);
                e.get(cm.l_t + 3);
                e.op(W.i64_ctz);
                e.op(W.i64_shr_u);
                e.k64(94906266);
                e.op(W.i64_lt_u);
                vec.getFloat(e, lr, true, false);
                vec.getFloat(e, lr, true, false);
                e.op(W.f64_mul);
                vec.getFloat(e, lx, true, false);
                e.op(W.f64_eq);
                e.op(W.i32_and);
                e.get(lx);
                e.k64(1);
                e.op(W.i64_shl);
                e.op(W.i64_eqz);
                e.op(W.i32_or);
                guard(e, at);
            };
            e.close();
        }
    }
    writeResult(e, o.d, is_vex, is_256);
    e.x.vec.setVecOk(o.d, wide, is_vex, is_256);
}

// ---- CVT(T)SS/SD2SI -------------------------------------------------------------

/// Lane 0 of the source as a scalar float in `l` (i64 bits for f64, i32 for f32).
fn scalarIn(e: *Emit, b: Src, wide: bool, l: u32) void {
    e.get(b.lo);
    e.vlane(if (wide) S.i64x2_extract_lane else S.i32x4_extract_lane, 0);
    e.set(l);
}

fn cvt2si(e: *Emit, o: Op, at: At, b: Src) void {
    const wide = (o.imm & 8) != 0;
    const trunc = (o.imm & 1) != 0;
    const q = (o.imm & 2) != 0;
    const lvl: u8 = if (e.x.fp_checked) e.x.fp_level else 0;
    const lx: u32 = if (wide) cm.l_t + 1 else cm.l_w + 1;
    scalarIn(e, b, wide, lx);
    // the rounded value: trunc, or nearest (MXCSR RC nearest)
    const lr: u32 = cm.l_t + 2;
    vec.getFloat(e, lx, wide, false);
    if (!wide) e.op(W.f64_promote);
    e.op(if (trunc) W.f64_trunc else W.f64_nearest);
    e.op(W.i64_reinterpret);
    e.set(lr);
    if (lvl == 0) vec.mxcsrFast(e);
    // in range (NaN is not): [-2^31, 2^31) or [-2^63, 2^63)
    const bound: f64 = if (q) std.math.ldexp(@as(f64, 1), 63) else std.math.ldexp(@as(f64, 1), 31);
    vec.getFloat(e, lr, true, false);
    e.kf(-bound);
    e.op(W.f64_ge);
    if (lvl == 0) e.op(W.i32_and);
    vec.getFloat(e, lr, true, false);
    e.kf(bound);
    e.op(W.f64_lt);
    e.op(W.i32_and);
    // exact, or PE set (the binary32 input is exact in binary64)
    if (lvl == 0) {
        vec.peSet(e);
        vec.getFloat(e, lr, true, false);
        vec.getFloat(e, lx, wide, false);
        if (!wide) e.op(W.f64_promote);
        e.op(W.f64_eq);
        e.op(W.i32_or);
        e.op(W.i32_and);
    }
    guard(e, at);
    vec.getFloat(e, lr, true, false);
    if (q) {
        e.op(F.i64_trunc_f64_s);
    } else {
        e.op(F.i32_trunc_f64_s);
        e.op(W.i64_ext_u);
    }
    e.set(cm.localGpr(o.d));
}

// ---- UCOMISS/SD, COMISS/SD ---------------------------------------------------------

fn comi(e: *Emit, o: Op, at: At, b: Src) void {
    const wide = (o.imm & 8) != 0;
    const sig = (o.imm & 1) != 0;
    const s1: u8 = o.e >> 4;
    const la = cm.l_t + 1;
    const lb = cm.l_t + 2;
    for ([_]u32{ lo(s1), b.lo }, [_]u32{ la, lb }) |v, l| {
        e.get(v);
        if (wide) {
            e.vlane(S.i64x2_extract_lane, 0);
        } else {
            e.vlane(S.i32x4_extract_lane, 0);
            e.op(W.i64_ext_u);
        }
        e.set(l);
    }
    vec.mxcsrFast(e);
    const exp_mask: u64 = if (wide) 0x7ff0_0000_0000_0000 else 0x7f80_0000;
    const man_mask: u64 = if (wide) 0x000f_ffff_ffff_ffff else 0x007f_ffff;
    const quiet: u64 = if (wide) 0x0008_0000_0000_0000 else 0x0040_0000;
    for ([_]u32{ la, lb }) |l| {
        // not denormal: exponent nonzero or mantissa zero
        e.get(l);
        e.k64(exp_mask);
        e.op(W.i64_and);
        e.op(W.i64_eqz);
        e.get(l);
        e.k64(man_mask);
        e.op(W.i64_and);
        e.op(W.i64_eqz);
        e.op(W.i32_eqz);
        e.op(W.i32_and);
        e.op(W.i32_eqz);
        e.op(W.i32_and);
    }
    // a NaN raises IE (COMIS), an SNaN (UCOMIS): only with IE already set
    ieSet(e);
    e.k32(1);
    for ([_]u32{ la, lb }) |l| {
        // NaN: exponent all ones, mantissa nonzero
        e.get(l);
        e.k64(exp_mask);
        e.op(W.i64_and);
        e.k64(exp_mask);
        e.op(W.i64_eq);
        e.get(l);
        e.k64(man_mask);
        e.op(W.i64_and);
        e.op(W.i64_eqz);
        e.op(W.i32_eqz);
        e.op(W.i32_and);
        if (!sig) {
            e.get(l);
            e.k64(quiet);
            e.op(W.i64_and);
            e.op(W.i64_eqz);
            e.op(W.i32_and);
        }
        e.op(W.i32_eqz);
        e.op(W.i32_and);
    }
    e.op(W.i32_or);
    e.op(W.i32_and);
    guard(e, at);
    jit.alu.exactNow(e);
    // unordered: ZF PF CF; equal: ZF; less: CF
    const getF = struct {
        fn f(em: *Emit, l: u32, w: bool) void {
            em.get(l);
            if (!w) em.op(W.i32_wrap);
            em.op(if (w) W.f64_reinterpret else W.f32_reinterpret);
        }
    }.f;
    e.get(cm.l_rflags);
    e.k64(mask_6flags);
    e.op(W.i64_and);
    // unordered in l_w + 1
    getF(e, la, wide);
    getF(e, la, wide);
    e.op(if (wide) W.f64_ne else F.f32_ne);
    getF(e, lb, wide);
    getF(e, lb, wide);
    e.op(if (wide) W.f64_ne else F.f32_ne);
    e.op(W.i32_or);
    e.tee(cm.l_w + 1);
    e.op(W.i64_ext_u);
    e.k64(state.PF);
    e.op(W.i64_mul);
    e.op(W.i64_or);
    getF(e, la, wide);
    getF(e, lb, wide);
    e.op(if (wide) W.f64_eq else W.f32_eq);
    e.get(cm.l_w + 1);
    e.op(W.i32_or);
    e.op(W.i64_ext_u);
    e.k64(state.ZF);
    e.op(W.i64_mul);
    e.op(W.i64_or);
    getF(e, la, wide);
    getF(e, lb, wide);
    e.op(if (wide) W.f64_lt else F.f32_lt);
    e.get(cm.l_w + 1);
    e.op(W.i32_or);
    e.op(W.i64_ext_u);
    e.op(W.i64_or);
    e.set(cm.l_rflags);
}

// ---- PTEST, VTESTPS/PD ------------------------------------------------------------

fn ptest(e: *Emit, o: Op, b: Src, is_256: bool) void {
    const s1: u8 = o.e >> 4;
    const sign: ?u64 = switch (o.imm & 3) {
        1 => 0x8000_0000_8000_0000,
        2 => 0x8000_0000_0000_0000,
        else => null,
    };
    jit.alu.exactNow(e);
    e.get(cm.l_rflags);
    e.k64(mask_6flags);
    e.op(W.i64_and);
    // ZF: s1 & s2 is zero; CF: ~s1 & s2 is zero
    for (0..2) |which| {
        for (0..(if (is_256) @as(usize, 2) else 1)) |h| {
            e.get(srcHalf(b, h));
            e.get(half(s1, h));
            e.vop(if (which == 0) S.v128_and else S.v128_andnot);
            if (sign) |m| {
                cm.k128(e, m, m);
                e.vop(S.v128_and);
            }
            if (h == 1) e.vop(S.v128_or);
        }
        e.vop(F.v128_any_true);
        e.op(W.i32_eqz);
        e.op(W.i64_ext_u);
        if (which == 0) {
            e.k64(6);
            e.op(W.i64_shl);
        }
        e.op(W.i64_or);
    }
    e.set(cm.l_rflags);
}

// ---- conversions ------------------------------------------------------------------

fn cvt(e: *Emit, o: Op, at: At, b: Src, is_vex: bool, is_256: bool) void {
    const cv: of.Cvt = @enumFromInt(o.imm & 0xf);
    const s1: u8 = o.e >> 4;
    const dst = o.d;
    const lvl: u8 = if (e.x.fp_checked) e.x.fp_level else 0;
    // w_rng: in range; w_ex: exact (1 where the conversion is always exact)
    if (lvl == 0) {
        e.k32(1);
        e.set(w_ex);
    }
    var always_in_range = false;
    switch (cv) {
        .dq2ps => {
            for (0..(if (is_256) @as(usize, 2) else 1)) |h| {
                const r_l = if (h == 0) q_r0 else q_r1;
                const x = srcHalf(b, h);
                e.get(x);
                e.vop(F.f32x4_convert_i32x4_s);
                e.set(r_l);
                if (lvl == 0) {
                    for (0..2) |p| {
                        if (p == 0) e.get(x) else highPair(e, x);
                        e.vop(F.f64x2_convert_low_i32x4_s);
                        promote(e, r_l, p == 1);
                        e.vop(F.f64x2_eq);
                    }
                    e.vop(S.v128_and);
                    accLanes(e, w_ex, false, true);
                }
            }
            always_in_range = true;
        },
        .ttps2dq, .ps2dq => for (0..(if (is_256) @as(usize, 2) else 1)) |h| {
            const r_l = if (h == 0) q_r0 else q_r1;
            const x = srcHalf(b, h);
            e.get(x);
            e.vop(if (cv == .ttps2dq) F.f32x4_trunc else F.f32x4_nearest);
            e.set(q_t);
            e.get(q_t);
            e.vop(F.i32x4_trunc_sat_f32x4_s);
            e.set(r_l);
            e.get(q_t);
            splatF(e, false, -std.math.ldexp(@as(f64, 1), 31));
            e.vop(F.f32x4_ge);
            e.get(q_t);
            splatF(e, false, std.math.ldexp(@as(f64, 1), 31));
            e.vop(F.f32x4_lt);
            e.vop(S.v128_and);
            acc(e, w_rng, h == 0);
            if (lvl == 0) {
                e.get(q_t);
                e.get(x);
                e.vop(F.f32x4_eq);
                acc(e, w_ex, false);
            }
        },
        .dq2pd => {
            e.get(b.lo);
            e.vop(F.f64x2_convert_low_i32x4_s);
            e.set(q_r0);
            if (is_256) {
                highPair(e, b.lo);
                e.vop(F.f64x2_convert_low_i32x4_s);
                e.set(q_r1);
            }
            always_in_range = true;
        },
        .ttpd2dq, .pd2dq => {
            for (0..(if (is_256) @as(usize, 2) else 1)) |h| {
                const x = srcHalf(b, h);
                e.get(x);
                e.vop(if (cv == .ttpd2dq) F.f64x2_trunc else F.f64x2_nearest);
                e.set(q_t);
                e.get(q_t);
                e.vop(F.i32x4_trunc_sat_f64x2_s_zero);
                e.set(if (h == 0) q_r0 else q_r1);
                e.get(q_t);
                splatF(e, true, -std.math.ldexp(@as(f64, 1), 31));
                e.vop(F.f64x2_ge);
                e.get(q_t);
                splatF(e, true, std.math.ldexp(@as(f64, 1), 31));
                e.vop(F.f64x2_lt);
                e.vop(S.v128_and);
                accLanes(e, w_rng, h == 0, true);
                if (lvl == 0) {
                    e.get(q_t);
                    e.get(x);
                    e.vop(F.f64x2_eq);
                    accLanes(e, w_ex, false, true);
                }
            }
            if (is_256) {
                e.get(q_r0);
                e.get(q_r1);
                e.vop(S.i8x16_shuffle);
                e.ops(&.{ 0, 1, 2, 3, 4, 5, 6, 7, 16, 17, 18, 19, 20, 21, 22, 23 });
                e.set(q_r0);
            }
        },
        .ps2pd => {
            for (0..(if (is_256) @as(usize, 2) else 1)) |h| {
                const r_l = if (h == 0) q_r0 else q_r1;
                promote(e, b.lo, h == 1);
                e.set(r_l);
                // no NaN, no denormal input (a binary32 denormal promotes below 2^-126)
                e.get(r_l);
                e.vop(F.f64x2_abs);
                splatF(e, true, std.math.floatMin(f32));
                e.vop(F.f64x2_ge);
                isZero(e, r_l, true);
                e.vop(S.v128_or);
                accLanes(e, w_rng, h == 0, true);
            }
        },
        .pd2ps => {
            for (0..(if (is_256) @as(usize, 2) else 1)) |h| {
                const x = srcHalf(b, h);
                e.get(x);
                e.vop(F.f32x4_demote_f64x2_zero);
                e.set(if (h == 0) q_r0 else q_r1);
                demoteChecks(e, x, if (h == 0) q_r0 else q_r1, h == 0, lvl == 0);
            }
            if (is_256) {
                e.get(q_r0);
                e.get(q_r1);
                e.vop(S.i8x16_shuffle);
                e.ops(&.{ 0, 1, 2, 3, 4, 5, 6, 7, 16, 17, 18, 19, 20, 21, 22, 23 });
                e.set(q_r0);
            }
        },
        .ss2sd => {
            promote(e, b.lo, false);
            e.set(q_t);
            e.get(q_t);
            e.vop(F.f64x2_abs);
            splatF(e, true, std.math.floatMin(f32));
            e.vop(F.f64x2_ge);
            isZero(e, q_t, true);
            e.vop(S.v128_or);
            e.vlane(S.i64x2_extract_lane, 0);
            e.op(W.i32_wrap);
            e.set(w_rng);
            e.get(lo(s1));
            e.get(q_t);
            e.vlane(S.i64x2_extract_lane, 0);
            e.vlane(S.i64x2_replace_lane, 0);
            e.set(q_r0);
        },
        .sd2ss => {
            // lane 0 only: the checks on a copy of b's lane 0 in both lanes
            e.get(b.lo);
            e.vlane(S.i64x2_extract_lane, 0);
            e.vop(S.i64x2_splat);
            e.set(q_a);
            e.get(q_a);
            e.vop(F.f32x4_demote_f64x2_zero);
            e.set(q_t);
            demoteChecks(e, q_a, q_t, true, lvl == 0);
            e.get(lo(s1));
            e.get(q_t);
            e.vlane(S.i32x4_extract_lane, 0);
            e.vlane(S.i32x4_replace_lane, 0);
            e.set(q_r0);
        },
    }
    if (lvl == 0) {
        vec.mxcsrFast(e);
        if (!always_in_range) {
            e.get(w_rng);
            e.op(W.i32_and);
        }
        guard(e, at);
        vec.peSet(e);
        e.get(w_ex);
        e.op(W.i32_or);
        guard(e, at);
    } else if (!always_in_range) {
        e.get(w_rng);
        guard(e, at);
    }
    switch (cv) {
        // an xmm result (the narrowing forms zeroed its unused lanes)
        .ttpd2dq, .pd2dq, .pd2ps, .ss2sd, .sd2ss => {
            e.get(q_r0);
            e.set(lo(dst));
            vec.storeDst(e, dst, is_vex, false);
        },
        else => writeResult(e, dst, is_vex, is_256),
    }
    switch (cv) {
        .dq2ps => e.x.vec.setVecOk(dst, false, is_vex, is_256),
        .dq2pd, .ps2pd => e.x.vec.setVecOk(dst, true, is_vex, is_256),
        .ss2sd => e.x.vec.setScalarOk(dst, s1, true, is_vex),
        .sd2ss => e.x.vec.setScalarOk(dst, s1, false, is_vex),
        else => e.x.vec.clearOk(cm.vbit(dst)),
    }
}

/// CVTPD2PS on f64 lanes of `x` with the result's two f32 lanes in `r`:
/// w_rng (set when `first`) and w_ex (&=, when `check_exact`).
fn demoteChecks(e: *Emit, x: u32, r: u32, first: bool, check_exact: bool) void {
    // the input: no NaN, no denormal; the result: safe, or the input a zero
    // or an infinity (converted exactly)
    okInput(e, x, true);
    promote(e, r, false);
    e.set(q_u);
    safeResult32(e, q_u);
    isZero(e, x, true);
    e.vop(S.v128_or);
    e.get(x);
    e.vop(F.f64x2_abs);
    splatF(e, true, std.math.inf(f64));
    e.vop(F.f64x2_eq);
    e.vop(S.v128_or);
    e.vop(S.v128_and);
    accLanes(e, w_rng, first, true);
    if (check_exact) {
        e.get(q_u);
        e.get(x);
        e.vop(F.f64x2_eq);
        accLanes(e, w_ex, false, true);
    }
}

/// f64 lanes of `l` in binary32's safe range (as safeResult's).
fn safeResult32(e: *Emit, l: u32) void {
    e.get(l);
    e.vop(F.f64x2_abs);
    splatF(e, true, 2 * @as(f64, std.math.floatMin(f32)));
    e.vop(F.f64x2_ge);
    e.get(l);
    e.vop(F.f64x2_abs);
    splatF(e, true, std.math.ldexp(@as(f64, 1), 127));
    e.vop(F.f64x2_lt);
    e.vop(S.v128_and);
}

// ---- ROUND ------------------------------------------------------------------------

fn round(e: *Emit, o: Op, at: At, b: Src, is_vex: bool, is_256: bool) void {
    const imm: u8 = @truncate(o.imm);
    const wide = (imm & 0x10) != 0;
    const scalar = (imm & 0x20) != 0;
    const s1: u8 = o.e >> 4;
    const lvl: u8 = if (e.x.fp_checked) e.x.fp_level else 0;
    const mode: u2 = if ((imm & 4) != 0) 0 else @truncate(imm & 3);
    const rop: u32 = switch (mode) {
        0 => if (wide) F.f64x2_nearest else F.f32x4_nearest,
        1 => if (wide) F.f64x2_floor else F.f32x4_floor,
        2 => if (wide) F.f64x2_ceil else F.f32x4_ceil,
        3 => if (wide) F.f64x2_trunc else F.f32x4_trunc,
    };
    const halves: usize = if (is_256 and !scalar) 2 else 1;
    for (0..halves) |h| {
        const x = if (scalar) q_a else srcHalf(b, h);
        if (scalar) {
            // lane 0 in every lane
            e.get(b.lo);
            if (wide) {
                e.vlane(S.i64x2_extract_lane, 0);
                e.vop(S.i64x2_splat);
            } else {
                e.vlane(S.i32x4_extract_lane, 0);
                e.vop(S.i32x4_splat);
            }
            e.set(q_a);
        }
        const r_l = if (h == 0) q_r0 else q_r1;
        e.get(x);
        e.vop(rop);
        e.set(r_l);
        okInput(e, x, wide);
        accLanes(e, w_rng, h == 0, wide);
        if (lvl == 0 and (imm & 8) == 0) {
            e.get(r_l);
            e.get(x);
            fv(e, wide, F.f32x4_eq, F.f64x2_eq);
            accLanes(e, w_ex, h == 0, wide);
        }
    }
    e.get(w_rng);
    if (lvl == 0) {
        vec.mxcsrFast(e);
        e.op(W.i32_and);
    }
    guard(e, at);
    if (lvl == 0 and (imm & 8) == 0) {
        vec.peSet(e);
        e.get(w_ex);
        e.op(W.i32_or);
        guard(e, at);
    }
    if (scalar) {
        e.get(lo(s1));
        e.get(q_r0);
        if (wide) {
            e.vlane(S.i64x2_extract_lane, 0);
            e.vlane(S.i64x2_replace_lane, 0);
        } else {
            e.vlane(S.i32x4_extract_lane, 0);
            e.vlane(S.i32x4_replace_lane, 0);
        }
        e.set(lo(o.d));
        vec.storeDst(e, o.d, is_vex, false);
        e.x.vec.setScalarOk(o.d, s1, wide, is_vex);
        return;
    }
    writeResult(e, o.d, is_vex, is_256);
    e.x.vec.setVecOk(o.d, wide, is_vex, is_256);
}

// ---- data movement ----------------------------------------------------------------

/// Byte indexes of a shuffle of two v128 (second +16) picking qwords
/// `q0`, `q1` (0-3: first.lo, first.hi, second.lo, second.hi).
fn qwords(q0: u8, q1: u8) [16]u8 {
    var m: [16]u8 = undefined;
    for (0..8) |i| {
        m[i] = q0 * 8 + @as(u8, @intCast(i));
        m[8 + i] = q1 * 8 + @as(u8, @intCast(i));
    }
    return m;
}

fn dwords(sel: [4]u8) [16]u8 {
    var m: [16]u8 = undefined;
    for (0..4) |j| for (0..4) |i| {
        m[j * 4 + i] = sel[j] * 4 + @as(u8, @intCast(i));
    };
    return m;
}

fn shuffle2(e: *Emit, x: u32, y: u32, m: [16]u8) void {
    e.get(x);
    e.get(y);
    e.vop(S.i8x16_shuffle);
    e.ops(&m);
}

fn move(e: *Emit, o: Op, b: Src, is_vex: bool, is_256: bool) void {
    const s1: u8 = o.e >> 4;
    const dst = o.d;
    const imm: u16 = @truncate(o.imm);
    const halves: usize = if (is_256) 2 else 1;
    switch (of.kind(o)) {
        .shuf => for (0..halves) |h| {
            const m = if ((imm & 0x100) != 0)
                qwords(@intCast((imm >> @intCast(2 * h)) & 1), 2 + @as(u8, @intCast((imm >> @intCast(2 * h + 1)) & 1)))
            else
                dwords(.{ @intCast(imm & 3), @intCast((imm >> 2) & 3), 4 + @as(u8, @intCast((imm >> 4) & 3)), 4 + @as(u8, @intCast((imm >> 6) & 3)) });
            shuffle2(e, half(s1, h), srcHalf(b, h), m);
            e.set(if (h == 0) q_r0 else q_r1);
        },
        .movq2 => {
            const dq: u8 = @intCast(imm & 1);
            const sq: u8 = @intCast((imm >> 1) & 1);
            shuffle2(e, lo(s1), b.lo, if (dq == 0) qwords(2 + sq, 1) else qwords(0, 2 + sq));
            e.set(q_r0);
        },
        .dup => for (0..halves) |h| {
            const m = switch (imm) {
                0 => qwords(0, 0),
                1 => dwords(.{ 0, 0, 2, 2 }),
                else => dwords(.{ 1, 1, 3, 3 }),
            };
            // MOVDDUP ymm: each half's low qword
            shuffle2(e, srcHalf(b, h), srcHalf(b, h), m);
            e.set(if (h == 0) q_r0 else q_r1);
        },
        .halves => for (0..2) |h| {
            const sel: u8 = @intCast((imm >> @intCast(4 * h)) & 7);
            if (sel >= 4) cm.k128(e, 0, 0) else e.get(switch (sel) {
                0 => lo(s1),
                1 => hi(s1),
                2 => b.lo,
                else => b.hi,
            });
            e.set(if (h == 0) q_r0 else q_r1);
        },
        .perm4x64 => for (0..2) |h| {
            const q0: u8 = @intCast((imm >> @intCast(4 * h)) & 3);
            const q1: u8 = @intCast((imm >> @intCast(4 * h + 2)) & 3);
            shuffle2(e, b.lo, b.hi, qwords(q0, q1));
            e.set(if (h == 0) q_r0 else q_r1);
        },
        .permilpd => for (0..halves) |h| {
            shuffle2(e, srcHalf(b, h), srcHalf(b, h), qwords(@intCast((imm >> @intCast(2 * h)) & 1), @intCast((imm >> @intCast(2 * h + 1)) & 1)));
            e.set(if (h == 0) q_r0 else q_r1);
        },
        .permilv => for (0..halves) |h| {
            // byte indexes from the control: dword (c & 3) or qword ((c >> 1) & 1)
            e.get(srcHalf(b, h));
            if ((imm & 0x100) != 0) {
                e.k32(1);
                e.vop(F.i64x2_shr_u);
                cm.k128(e, 1, 1);
                e.vop(S.v128_and);
                e.k32(3);
                e.vop(S.i64x2_shl);
                cm.k128(e, 0x0101_0101_0101_0101, 0x0101_0101_0101_0101);
                e.vop(F.i64x2_mul);
                cm.k128(e, 0x0706_0504_0302_0100, 0x0706_0504_0302_0100);
                e.vop(S.i64x2_add);
            } else {
                cm.k128(e, 0x0000_0003_0000_0003, 0x0000_0003_0000_0003);
                e.vop(S.v128_and);
                e.k32(2);
                e.vop(S.i32x4_shl);
                cm.k128(e, 0x0101_0101_0101_0101, 0x0101_0101_0101_0101);
                e.vop(S.i32x4_mul);
                cm.k128(e, 0x0302_0100_0302_0100, 0x0302_0100_0302_0100);
                e.vop(S.i32x4_add);
            }
            e.set(q_t);
            e.get(half(s1, h));
            e.get(q_t);
            e.vop(S.i8x16_swizzle);
            e.set(if (h == 0) q_r0 else q_r1);
        },
        .permd => for (0..2) |h| {
            // byte indexes 0-31 into the table (s2) from the dword indexes (s1)
            e.get(half(s1, h));
            cm.k128(e, 0x0000_0007_0000_0007, 0x0000_0007_0000_0007);
            e.vop(S.v128_and);
            e.k32(2);
            e.vop(S.i32x4_shl);
            cm.k128(e, 0x0101_0101_0101_0101, 0x0101_0101_0101_0101);
            e.vop(S.i32x4_mul);
            cm.k128(e, 0x0302_0100_0302_0100, 0x0302_0100_0302_0100);
            e.vop(S.i32x4_add);
            e.set(q_t);
            e.get(b.lo);
            e.get(q_t);
            e.vop(S.i8x16_swizzle);
            e.get(b.hi);
            e.get(q_t);
            cm.k128(e, 0x1010_1010_1010_1010, 0x1010_1010_1010_1010);
            e.vop(S.i8x16_sub);
            e.vop(S.i8x16_swizzle);
            e.vop(S.v128_or);
            e.set(if (h == 0) q_r0 else q_r1);
        },
        .insertps => {
            const from: u8 = @intCast((imm >> 6) & 3);
            const to: u8 = @intCast((imm >> 4) & 3);
            var sel: [4]u8 = .{ 0, 1, 2, 3 };
            sel[to] = 4 + from;
            shuffle2(e, lo(s1), b.lo, dwords(sel));
            var keep: [2]u64 = .{ 0, 0 };
            for (0..4) |i| {
                if ((imm >> @intCast(i)) & 1 == 0) keep[i / 2] |= @as(u64, 0xffff_ffff) << @intCast(32 * (i % 2));
            }
            cm.k128(e, keep[0], keep[1]);
            e.vop(S.v128_and);
            e.set(q_r0);
        },
        else => unreachable,
    }
    const both = is_256 or of.kind(o) == .halves or of.kind(o) == .perm4x64 or of.kind(o) == .permd;
    writeResult(e, dst, is_vex, both);
    e.x.vec.clearOk(cm.vbit(dst));
}

// ---- FMA3 ------------------------------------------------------------------

const fma_mem_src: Src = .{ .lo = cm.l_q + 6, .hi = cm.l_q + 7 };
const FmaSrc = union(enum) { reg: u8, mem: void };

fn fmaLoadOp(e: *Emit, src: FmaSrc, h: usize, is_scalar: bool, wide: bool, dst_q: u32) void {
    switch (src) {
        .mem => {
            e.get(if (h == 0) fma_mem_src.lo else fma_mem_src.hi);
            e.set(dst_q);
        },
        .reg => |r| {
            const loc = if (h == 0) lo(r) else hi(r);
            if (is_scalar) {
                e.get(loc);
                e.get(loc);
                e.vop(S.i8x16_shuffle);
                e.ops(if (wide)
                    &.{ 0, 1, 2, 3, 4, 5, 6, 7, 0, 1, 2, 3, 4, 5, 6, 7 }
                else
                    &.{ 0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3 });
            } else e.get(loc);
            e.set(dst_q);
        },
    }
}

/// FMA3 (VFMADD*, VFMSUB*, VFNMADD*, VFNMSUB*, VFMADDSUB*, VFMSUBADD*,
/// scalar SS/SD and packed 128/256-bit PS/PD) via host Relaxed SIMD fused
/// multiply-add (`jc.fma_ok`). A result that fails the check, or any while PE
/// is clear, takes opexec.jitFma (a hand-back when `!e.table`).
pub fn emitFma(e: *Emit, o: Op, at: At) void {
    const dst: u8 = o.d;
    const vvvv: u8 = @truncate((o.imm >> 32) & 0xf);
    const is_mem = (o.aux & 0x80) != 0;
    const rm: u8 = o.e & 0xf;
    const op: u8 = @truncate(o.imm >> 40);
    const wide = (o.imm >> 48) & 1 != 0;
    const is_256 = (o.imm >> 49) & 1 != 0;
    const low = op & 0x0f;
    const is_alt = (low == 0x06 or low == 0x07);
    const is_scalar = !is_alt and (low & 1) != 0;
    const halves: usize = if (!is_scalar and is_256) 2 else 1;
    const prod_neg = !is_alt and (low >= 0x0c);
    const c_neg_all = !is_alt and (low == 0x0a or low == 0x0b or low == 0x0e or low == 0x0f);

    if (is_mem) {
        // The operand's host address, for the call below too.
        const lt = cm.l_mem;
        const address = ops.immediateMemAddress(o, jit.branch.stripKey(at.pc) +% o.len, e.x.is_compat);
        const off = jit.mem.vecOperand(e, address, at, ops.fmaBytes(o), 0);
        if (e.mem32) e.op(W.i64_ext_u);
        if (off != 0) {
            e.k64(off);
            e.op(W.i64_add);
        }
        e.set(lt);
        for (0..halves) |h| {
            e.get(lt);
            e.addr();
            e.vop(if (!is_scalar) S.v128_load else if (wide) S.v128_load64_splat else S.v128_load32_splat);
            e.uleb(0);
            e.uleb(16 * h);
            e.set(if (h == 0) fma_mem_src.lo else fma_mem_src.hi);
        }
    }

    // Require every exception masked and RC = round-to-nearest. An inexact
    // result needs PE set already, too (it cannot change MXCSR then).
    if (!e.x.vec.mxcsr_cached) {
        vec.mxcsrFast(e);
        guard(e, at);
    }

    const s_dst: FmaSrc = .{ .reg = dst };
    const s_vvvv: FmaSrc = .{ .reg = vvvv };
    const s_rm: FmaSrc = if (is_mem) .mem else .{ .reg = rm };
    const sel: [3]FmaSrc = switch (op & 0xf0) {
        0x90 => .{ s_dst, s_rm, s_vvvv },
        0xa0 => .{ s_vvvv, s_dst, s_rm },
        else => .{ s_vvvv, s_rm, s_dst },
    };

    for (0..halves) |h| {
        fmaLoadOp(e, sel[0], h, is_scalar, wide, q_a);
        fmaLoadOp(e, sel[1], h, is_scalar, wide, q_b);
        fmaLoadOp(e, sel[2], h, is_scalar, wide, q_t);
        if (c_neg_all) {
            e.get(q_t);
            if (wide) cm.k128(e, 0x8000_0000_0000_0000, 0x8000_0000_0000_0000) else cm.k128(e, 0x8000_0000_8000_0000, 0x8000_0000_8000_0000);
            e.vop(S.v128_xor);
            e.set(q_t);
        } else if (is_alt) {
            e.get(q_t);
            if (low == 0x06) {
                if (wide) cm.k128(e, 0x8000_0000_0000_0000, 0) else cm.k128(e, 0x8000_0000, 0x8000_0000);
            } else {
                if (wide) cm.k128(e, 0, 0x8000_0000_0000_0000) else cm.k128(e, 0x8000_0000_0000_0000, 0x8000_0000_0000_0000);
            }
            e.vop(S.v128_xor);
            e.set(q_t);
        }
        const r_l = if (h == 0) q_r0 else q_r1;
        e.get(q_a);
        e.get(q_b);
        e.get(q_t);
        e.vop(if (wide)
            (if (prod_neg) F.f64x2_relaxed_nmadd else F.f64x2_relaxed_madd)
        else if (prod_neg) F.f32x4_relaxed_nmadd else F.f32x4_relaxed_madd);
        e.set(r_l);
        // Every input must be zero, normal or infinite (no denormal/NaN);
        // every result must be normal away from edge binades (no OE/UE/FTZ,
        // also rules out any Inf input) or a trivially exact zero (c == 0
        // and (a == 0 or b == 0)).
        okInput(e, q_a, wide);
        okInput(e, q_b, wide);
        e.vop(S.v128_and);
        okInput(e, q_t, wide);
        e.vop(S.v128_and);
        safeResult(e, r_l, wide);
        isZero(e, r_l, wide);
        isZero(e, q_t, wide);
        e.vop(S.v128_and);
        isZero(e, q_a, wide);
        isZero(e, q_b, wide);
        e.vop(S.v128_or);
        e.vop(S.v128_and);
        e.vop(S.v128_or);
        e.vop(S.v128_and);
        acc(e, w_rng, h == 0);
    }

    e.get(w_rng);
    if (!e.x.vec.mxcsr_pe_cached) {
        e.get(vec.fp_mxcsr);
        e.k32(5);
        e.op(W.i32_shr_u);
        e.op(W.i32_and);
    }
    if (!e.table) guard(e, at) else {
        e.op(W.i32_eqz);
        e.open(W.@"if", W.void_t);
        vec.callFma(e, o, at);
        // Only sticky flags may have changed.
        cm.xAddr(e);
        e.mem(W.i32_load, 2, vec.mxcsr_off);
        e.set(vec.fp_mxcsr);
        e.op(W.@"else");
    }
    defer if (e.table) e.close();

    if (is_scalar) {
        if (wide) {
            e.get(q_r0);
            e.get(lo(dst));
            e.vop(S.i8x16_shuffle);
            e.ops(&.{ 0, 1, 2, 3, 4, 5, 6, 7, 24, 25, 26, 27, 28, 29, 30, 31 });
        } else {
            e.get(lo(dst));
            e.get(q_r0);
            e.vop(S.i8x16_shuffle);
            e.ops(&.{ 16, 17, 18, 19, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 });
        }
        e.set(lo(dst));
        cm.k128(e, 0, 0);
        e.set(hi(dst));
    } else {
        writeResult(e, dst, true, is_256);
    }
}
