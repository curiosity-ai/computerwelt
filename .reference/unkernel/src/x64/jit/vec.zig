// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
// Copyright (C) 2026 Gabriel Pérez
const std = @import("std");
const ops = @import("../ops.zig");
const state = @import("../state.zig");
const kwemu = @import("../../emu/kwemu.zig");
const jc = @import("../../emu/jitcore.zig");
const jit = @import("emit.zig");
const cm = @import("common.zig");
const opexec = @import("../opexec.zig");
const d = @import("../decode.zig");
const Op = ops.Op;
const H = ops.H;
const VecKind = ops.VecKind;
const Use = jit.Use;
const Emit = jit.Emit;
const At = jit.At;
const Cpu = kwemu.Cpu;
const W = jc.W;

pub const kinds = [_]H{ .vec_op, .vec_m, .vec_x, .fma, .mmx, .vec_f, .vec_h };
pub const mmx = @import("mmx.zig");
const vecf = @import("vecf.zig");
const vech = @import("vech.zig");

pub const Ext = struct {
    mxcsr_cached: bool = false,
    /// PE was set at the member's entry check (`emit.fpEntry`).
    mxcsr_pe_cached: bool = false,
    /// Registers whose lane 0 (s32/s64), low 128b (lo32/lo64), or high 128b
    /// (hi32/hi64) are known not to contain denormals on the current path.
    ok_s32: u16 = 0,
    ok_s64: u16 = 0,
    ok_lo32: u16 = 0,
    ok_hi32: u16 = 0,
    ok_lo64: u16 = 0,
    ok_hi64: u16 = 0,

    pub fn clearOk(x: *Ext, mask: u16) void {
        const keep = ~mask;
        x.ok_s32 &= keep;
        x.ok_s64 &= keep;
        x.ok_lo32 &= keep;
        x.ok_hi32 &= keep;
        x.ok_lo64 &= keep;
        x.ok_hi64 &= keep;
    }

    pub fn setScalarOk(x: *Ext, dst: u8, s1: u8, is_f64: bool, is_vex: bool) void {
        const bit = cm.vbit(dst);
        const keep_lo32 = dst == s1 and !is_f64 and (x.ok_lo32 & bit) != 0;
        const keep_lo64 = dst == s1 and is_f64 and (x.ok_lo64 & bit) != 0;
        const keep_hi32 = !is_vex and (x.ok_hi32 & bit) != 0;
        const keep_hi64 = !is_vex and (x.ok_hi64 & bit) != 0;
        x.clearOk(bit);
        if (is_f64) x.ok_s64 |= bit else x.ok_s32 |= bit;
        if (keep_lo32) x.ok_lo32 |= bit;
        if (keep_lo64) x.ok_lo64 |= bit;
        if (is_vex or keep_hi32) x.ok_hi32 |= bit;
        if (is_vex or keep_hi64) x.ok_hi64 |= bit;
    }

    pub fn setVecOk(x: *Ext, dst: u8, is_f64: bool, is_vex: bool, is_256: bool) void {
        const bit = cm.vbit(dst);
        const keep_hi32 = !is_vex and !is_256 and (x.ok_hi32 & bit) != 0;
        const keep_hi64 = !is_vex and !is_256 and (x.ok_hi64 & bit) != 0;
        x.clearOk(bit);
        if (is_f64) {
            x.ok_s64 |= bit;
            x.ok_lo64 |= bit;
            if (is_vex or is_256 or keep_hi64) x.ok_hi64 |= bit;
            if (is_vex and !is_256) x.ok_hi32 |= bit else if (keep_hi32) x.ok_hi32 |= bit;
        } else {
            x.ok_s32 |= bit;
            x.ok_lo32 |= bit;
            if (is_vex or is_256 or keep_hi32) x.ok_hi32 |= bit;
            if (is_vex and !is_256) x.ok_hi64 |= bit else if (keep_hi64) x.ok_hi64 |= bit;
        }
    }
};

pub fn invalidateMxcsr(e: *Emit) void {
    e.x.vec.mxcsr_cached = false;
    e.x.vec.mxcsr_pe_cached = false;
}

const aes_off: u64 = jc.priv_off + @offsetOf(@FieldType(Cpu, "priv"), "jit") + @offsetOf(jc.State, "aes");
const tab_te: u64 = @offsetOf(jc.AesTab, "te");
const tab_td: u64 = @offsetOf(jc.AesTab, "td");
const tab_im: u64 = @offsetOf(jc.AesTab, "im");
const tab_s: u64 = @offsetOf(jc.AesTab, "s");
const tab_is: u64 = @offsetOf(jc.AesTab, "is");

const shift_rows = rowShift(1);
const inv_shift_rows = rowShift(3);
const identity = rowShift(0);

fn rowShift(comptime dir: u32) [16]u8 {
    var m: [16]u8 = undefined;
    for (0..16) |i| m[i] = @intCast(i % 4 + 4 * ((i / 4 + dir * (i % 4)) % 4));
    return m;
}

pub fn supported(o: Op) bool {
    return isSimd(o.h) or o.h == .mmx;
}

/// The ops of this family that need host SIMD (else generic calls; mmx ops
/// do not).
pub fn isSimd(h: H) bool {
    return h == .vec_op or h == .vec_m or h == .vec_x or h == .fma or h == .vec_f or h == .vec_h;
}

/// The locations of a vec_op's s2 operand: its register's locals, or
/// those a vec_m's memory operand was loaded into.
pub const Src = struct { lo: u32, hi: u32 };

pub fn regSrc(n: u8) Src {
    return .{ .lo = cm.vloLoc(n), .hi = cm.vhiLoc(n) };
}

/// The locals a vec_m loads its memory operand into.
const mem_src: Src = .{ .lo = cm.l_q + 6, .hi = cm.l_q + 7 };

pub fn usage(o: Op) Use {
    if (o.h == .mmx) return mmx.usage(o);
    if (o.h == .vec_m) {
        const x = ops.vecMemScratch(o);
        const u = usage(ops.vecMemOp(o, x));
        return jit.mem.memAddrUse(o).with(.{ .read = u.read, .write = u.write, .vread = u.vread & ~cm.vbit(x), .vwrite = u.vwrite, .flags_read = u.flags_read, .flags_write = u.flags_write });
    }
    if (o.h == .vec_x) return xUsage(o);
    if (o.h == .vec_f) return vecf.usage(o);
    if (o.h == .vec_h) return vech.usage(o);
    if (o.h == .fma) {
        const vvvv: u8 = @truncate((o.imm >> 32) & 0xf);
        if ((o.aux & 0x80) != 0) return jit.mem.memAddrUse(o).with(.{ .vread = cm.vbit(o.d) | cm.vbit(vvvv), .vwrite = cm.vbit(o.d) });
        return .{ .vread = cm.vbit(o.d) | cm.vbit(vvvv) | cm.vbit(o.e & 0xf), .vwrite = cm.vbit(o.d) };
    }
    const vk: VecKind = @enumFromInt(o.sz & 0x3f);
    const s1: u8 = o.e >> 4;
    const s2: u8 = o.e & 0xf;
    return switch (vk) {
        .vzero => .{ .vwrite = 0xffff },
        .pmovmskb => .{ .write = cm.xbit(o.d), .vread = cm.vbit(s2) },
        .mov_g2x => .{ .read = cm.xbit(s2), .vwrite = cm.vbit(o.d) },
        .mov_x2g => .{ .write = cm.xbit(o.d), .vread = cm.vbit(s2) },
        .vmov, .movq, .pshufd, .pshufw, .psllw_i, .psrlw_i, .psraw_i, .pslld_i, .psrld_i, .psrad_i, .psllq_i, .psrlq_i, .vpbroadcastb, .vpbroadcastw, .vpbroadcastd, .vpbroadcastq, .aesimc => .{
            .vread = cm.vbit(s2),
            .vwrite = cm.vbit(o.d),
        },
        .sha256rnds2 => .{
            .vread = cm.vbit(s1) | cm.vbit(s2) | cm.vbit(0),
            .vwrite = cm.vbit(o.d),
        },
        else => .{
            .vread = cm.vbit(s1) | cm.vbit(s2),
            .vwrite = cm.vbit(o.d),
        },
    };
}

pub fn beginMember(e: *Emit, o: []const Op) void {
    _ = o;
    e.x.vec = .{};
}

pub fn sync(e: *Emit) void {
    _ = e;
}

pub fn storeDst(e: *Emit, dst: u8, is_vex: bool, is_256: bool) void {
    _ = is_256;
    if (is_vex) {
        cm.k128(e, 0, 0);
        e.set(cm.vhiLoc(dst));
    }
}

fn emitWidenMul(e: *Emit, dst: u32, a: u32, b: u32, add_pairs: bool) void {
    // PMULUDQ selects dwords 0 and 2 in each 128-bit lane. Move those
    // to the low half before unsigned widening multiplication. PMADDWD
    // directly matches the wrapping signed-word dot product.
    const even = [16]u8{ 0, 1, 2, 3, 8, 9, 10, 11, 4, 5, 6, 7, 12, 13, 14, 15 };
    e.get(a);
    if (!add_pairs) {
        e.get(a);
        e.vop(cm.S.i8x16_shuffle);
        e.ops(&even);
    }
    e.get(b);
    if (!add_pairs) {
        e.get(b);
        e.vop(cm.S.i8x16_shuffle);
        e.ops(&even);
    }
    e.vop(if (add_pairs) cm.S.i32x4_dot_i16x8_s else cm.S.i64x2_extmul_low_i32x4_u);
    e.set(dst);
}

fn emitSimpleBin(e: *Emit, dst: u8, s1: u8, b: Src, is_vex: bool, is_256: bool, wop: u32, comptime swap: bool) void {
    if (swap) {
        e.get(b.lo);
        e.get(cm.vloLoc(s1));
    } else {
        e.get(cm.vloLoc(s1));
        e.get(b.lo);
    }
    e.vop(wop);
    e.set(cm.vloLoc(dst));
    if (is_256) {
        if (swap) {
            e.get(b.hi);
            e.get(cm.vhiLoc(s1));
        } else {
            e.get(cm.vhiLoc(s1));
            e.get(b.hi);
        }
        e.vop(wop);
        e.set(cm.vhiLoc(dst));
    } else if (is_vex) {
        cm.k128(e, 0, 0);
        e.set(cm.vhiLoc(dst));
    }
}

fn emitByteShuffle(e: *Emit, dst: u8, first: Src, second: ?Src, is_vex: bool, is_256: bool, perm: *const [16]u8) void {
    for (0..(if (is_256) @as(usize, 2) else 1)) |lane| {
        e.get(if (lane == 0) first.lo else first.hi);
        if (second) |reg| e.get(if (lane == 0) reg.lo else reg.hi) else cm.k128(e, 0, 0);
        e.vop(cm.S.i8x16_shuffle);
        e.ops(perm);
        e.set(if (lane == 0) cm.vloLoc(dst) else cm.vhiLoc(dst));
    }
    if (!is_256) storeDst(e, dst, is_vex, false);
    e.x.vec.clearOk(cm.vbit(dst));
}

fn tabAddr(e: *Emit, q_loc: u32, b: u8, shift: u5) void {
    e.get(q_loc);
    e.vlane(cm.S.i8x16_extract_lane_u, b);
    if (shift != 0) {
        e.k32(shift);
        e.op(W.i32_shl);
    }
    if (e.mem32) {
        e.get(jc.l_cpu);
        e.op(W.i32_wrap);
        e.op(0x6a);
    } else {
        e.op(W.i64_ext_u);
        e.get(jc.l_cpu);
        e.op(W.i64_add);
    }
}

fn aesSubShift(e: *Emit, q_in: u32, tab: u64, perm: [16]u8) void {
    cm.k128(e, 0, 0);
    for (0..16) |i| {
        tabAddr(e, q_in, perm[i], 0);
        e.mem(0x2d, 0, aes_off + tab);
        e.vlane(cm.S.i8x16_replace_lane, @intCast(i));
    }
}

fn aesColumns(e: *Emit, q_in: u32, tab: u64, perm: [16]u8) void {
    for (0..4) |col| {
        for (0..4) |r| {
            tabAddr(e, q_in, perm[4 * col + r], 2);
            e.mem(W.i32_load, 2, aes_off + tab);
            if (r > 0) {
                e.k32(@intCast(8 * r));
                e.op(W.i32_rotl);
                e.op(W.i32_xor);
            }
        }
        e.set(cm.l_w + @as(u32, @intCast(col)));
    }
    cm.k128(e, 0, 0);
    for (0..4) |col| {
        e.get(cm.l_w + @as(u32, @intCast(col)));
        e.vlane(cm.S.i32x4_replace_lane, @intCast(col));
    }
}

fn shaStepRot(e: *Emit, reg_w: u32, r1: i32, r2: i32, r3: i32, is_shift: bool) void {
    e.get(reg_w);
    e.k32(r1);
    e.op(W.i32_rotr);
    e.get(reg_w);
    e.k32(r2);
    e.op(W.i32_rotr);
    e.op(W.i32_xor);
    e.get(reg_w);
    e.k32(r3);
    e.op(if (is_shift) W.i32_shr_u else W.i32_rotr);
    e.op(W.i32_xor);
}

fn sha256Rnds2Clean(e: *Emit, dst: u8, s1: u8, b: Src) void {
    const wa = cm.l_w + 0;
    const wb = cm.l_w + 1;
    const wc = cm.l_w + 2;
    const wd = cm.l_w + 3;
    const we = cm.l_w + 4;
    const wf = cm.l_w + 5;
    const wg = cm.l_w + 6;
    const wh = cm.l_w + 7;

    e.get(b.lo);
    e.tee(cm.l_q);
    e.vlane(cm.S.i32x4_extract_lane, 3);
    e.set(wa);
    e.get(cm.l_q);
    e.vlane(cm.S.i32x4_extract_lane, 2);
    e.set(wb);
    e.get(cm.l_q);
    e.vlane(cm.S.i32x4_extract_lane, 1);
    e.set(we);
    e.get(cm.l_q);
    e.vlane(cm.S.i32x4_extract_lane, 0);
    e.set(wf);

    e.get(cm.vloLoc(s1));
    e.tee(cm.l_q + 1);
    e.vlane(cm.S.i32x4_extract_lane, 3);
    e.set(wc);
    e.get(cm.l_q + 1);
    e.vlane(cm.S.i32x4_extract_lane, 2);
    e.set(wd);
    e.get(cm.l_q + 1);
    e.vlane(cm.S.i32x4_extract_lane, 1);
    e.set(wg);
    e.get(cm.l_q + 1);
    e.vlane(cm.S.i32x4_extract_lane, 0);
    e.set(wh);

    e.get(cm.vloLoc(0));
    e.set(cm.l_q + 2);

    const lt_t1 = cm.l_t;
    const lt_t2 = cm.l_t + 1;
    for (0..2) |rnd| {
        e.get(wh);
        shaStepRot(e, we, 6, 11, 25, false);
        e.op(0x6a);
        e.get(we);
        e.get(wf);
        e.op(W.i32_and);
        e.get(we);
        e.k32(-1);
        e.op(W.i32_xor);
        e.get(wg);
        e.op(W.i32_and);
        e.op(W.i32_xor);
        e.op(0x6a);
        e.get(cm.l_q + 2);
        e.vlane(cm.S.i32x4_extract_lane, @intCast(rnd));
        e.op(0x6a);
        e.op(W.i64_ext_u);
        e.set(lt_t1);

        shaStepRot(e, wa, 2, 13, 22, false);
        e.get(wa);
        e.get(wb);
        e.op(W.i32_and);
        e.get(wa);
        e.get(wc);
        e.op(W.i32_and);
        e.op(W.i32_xor);
        e.get(wb);
        e.get(wc);
        e.op(W.i32_and);
        e.op(W.i32_xor);
        e.op(0x6a);
        e.op(W.i64_ext_u);
        e.set(lt_t2);

        e.get(wg);
        e.set(wh);
        e.get(wf);
        e.set(wg);
        e.get(we);
        e.set(wf);
        e.get(wd);
        e.get(lt_t1);
        e.op(W.i32_wrap);
        e.op(0x6a);
        e.set(we);
        e.get(wc);
        e.set(wd);
        e.get(wb);
        e.set(wc);
        e.get(wa);
        e.set(wb);
        e.get(lt_t1);
        e.op(W.i32_wrap);
        e.get(lt_t2);
        e.op(W.i32_wrap);
        e.op(0x6a);
        e.set(wa);
    }

    cm.k128(e, 0, 0);
    e.get(wf);
    e.vlane(cm.S.i32x4_replace_lane, 0);
    e.get(we);
    e.vlane(cm.S.i32x4_replace_lane, 1);
    e.get(wb);
    e.vlane(cm.S.i32x4_replace_lane, 2);
    e.get(wa);
    e.vlane(cm.S.i32x4_replace_lane, 3);
    e.set(cm.vloLoc(dst));
}

fn emitSha256Msg1(e: *Emit, dst: u8, s1: u8, b: Src) void {
    e.get(cm.vloLoc(s1));
    e.tee(cm.l_q);
    e.get(b.lo);
    e.vop(cm.S.i8x16_shuffle);
    e.ops(&.{ 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19 });
    e.tee(cm.l_q + 1);

    e.k32(7);
    e.vop(cm.S.i32x4_shr_u);
    e.get(cm.l_q + 1);
    e.k32(25);
    e.vop(cm.S.i32x4_shl);
    e.vop(cm.S.v128_or);

    e.get(cm.l_q + 1);
    e.k32(18);
    e.vop(cm.S.i32x4_shr_u);
    e.get(cm.l_q + 1);
    e.k32(14);
    e.vop(cm.S.i32x4_shl);
    e.vop(cm.S.v128_or);
    e.vop(cm.S.v128_xor);

    e.get(cm.l_q + 1);
    e.k32(3);
    e.vop(cm.S.i32x4_shr_u);
    e.vop(cm.S.v128_xor);

    e.get(cm.l_q);
    e.vop(cm.S.i32x4_add);
    e.set(cm.vloLoc(dst));
}

fn emitSha256Msg2(e: *Emit, dst: u8, s1: u8, b: Src) void {
    const w0 = cm.l_w;
    const w1 = cm.l_w + 1;
    const w2 = cm.l_w + 2;
    const w3 = cm.l_w + 3;
    const s2_w = cm.l_w + 4;
    const s3_w = cm.l_w + 5;

    e.get(cm.vloLoc(s1));
    e.tee(cm.l_q);
    e.vlane(cm.S.i32x4_extract_lane, 0);
    e.set(w0);
    e.get(cm.l_q);
    e.vlane(cm.S.i32x4_extract_lane, 1);
    e.set(w1);
    e.get(cm.l_q);
    e.vlane(cm.S.i32x4_extract_lane, 2);
    e.set(w2);
    e.get(cm.l_q);
    e.vlane(cm.S.i32x4_extract_lane, 3);
    e.set(w3);

    e.get(b.lo);
    e.tee(cm.l_q + 1);
    e.vlane(cm.S.i32x4_extract_lane, 2);
    e.set(s2_w);
    e.get(cm.l_q + 1);
    e.vlane(cm.S.i32x4_extract_lane, 3);
    e.set(s3_w);

    e.get(w0);
    shaStepRot(e, s2_w, 17, 19, 10, true);
    e.op(0x6a);
    e.set(w0);

    e.get(w1);
    shaStepRot(e, s3_w, 17, 19, 10, true);
    e.op(0x6a);
    e.set(w1);

    e.get(w2);
    shaStepRot(e, w0, 17, 19, 10, true);
    e.op(0x6a);
    e.set(w2);

    e.get(w3);
    shaStepRot(e, w1, 17, 19, 10, true);
    e.op(0x6a);
    e.set(w3);

    cm.k128(e, 0, 0);
    e.get(w0);
    e.vlane(cm.S.i32x4_replace_lane, 0);
    e.get(w1);
    e.vlane(cm.S.i32x4_replace_lane, 1);
    e.get(w2);
    e.vlane(cm.S.i32x4_replace_lane, 2);
    e.get(w3);
    e.vlane(cm.S.i32x4_replace_lane, 3);
    e.set(cm.vloLoc(dst));
}

pub const mxcsr_off: u64 = @offsetOf(state.Regs, "mxcsr");
const op_i32_sub: u8 = 0x6b;
const op_i32_lt_u: u8 = 0x49;
const op_i32_ge_u: u8 = 0x4f;
const op_i64_lt_u: u8 = 0x54;
const op_i64_ge_u: u8 = 0x5a;
const op_i64_eqz: u8 = 0x50;

/// addss/subss/mulss/divss and the sd forms, lane 0 (fp_s). wasm computes the IEEE result in round-to-nearest; it
/// is the x86 result with default MXCSR controls, no denormal input (DE),
/// and a safe normal result or exact zero. When PE is clear we also prove
/// exactness before committing; otherwise the interpreter supplies flags.
fn emitFpScalar(e: *Emit, o: Op, at: At, dst: u8, s1: u8, s2: u8, b: Src, is_vex: bool) void {
    const is_f64 = (o.aux & 4) != 0;
    if ((o.aux & 8) != 0) {
        // movss / movsd between registers: lane 0 of s2 into s1
        e.get(cm.vloLoc(s1));
        e.get(cm.vloLoc(s2));
        if (is_f64) {
            e.vlane(cm.S.i64x2_extract_lane, 0);
            e.vlane(cm.S.i64x2_replace_lane, 0);
        } else {
            e.vlane(cm.S.i32x4_extract_lane, 0);
            e.vlane(cm.S.i32x4_replace_lane, 0);
        }
        e.set(cm.vloLoc(dst));
        storeDst(e, dst, is_vex, false);
        const s2_ok = ((if (is_f64) e.x.vec.ok_s64 else e.x.vec.ok_s32) & cm.vbit(s2)) != 0;
        if (s2_ok) e.x.vec.setScalarOk(dst, s1, is_f64, is_vex) else e.x.vec.clearOk(cm.vbit(dst));
        return;
    }
    const k: u2 = @truncate(o.aux & 3);
    // s2's register, or a vec_m's loaded operand (VEX forms with memory)
    e.get(b.lo);
    if (is_f64) {
        e.vlane(cm.S.i64x2_extract_lane, 0);
        e.set(fp_lb64);
    } else {
        e.vlane(cm.S.i32x4_extract_lane, 0);
        e.set(fp_lb32);
    }
    fpArithReg(e, at, k, is_f64, dst, s1, if (b.lo == mem_src.lo) null else s2, is_vex);
}

/// The second operand's bits, for fpArith: an i64 temporary for sd, an i32 one for ss.
pub const fp_lb64: u32 = cm.l_t + 1;
pub const fp_lb32: u32 = cm.l_w + 1;

/// dst = s1 with lane 0 replaced by (lane 0 of s1) op (fp_lb64 or fp_lb32), or a hand-back (see emitFpScalar).
pub fn fpArith(e: *Emit, at: At, k: u2, is_f64: bool, dst: u8, s1: u8, is_vex: bool) void {
    fpArithReg(e, at, k, is_f64, dst, s1, null, is_vex);
}

fn fpArithReg(e: *Emit, at: At, k: u2, is_f64: bool, dst: u8, s1: u8, s2: ?u8, is_vex: bool) void {
    const zero_ok_always = k <= 1; // a sum that is zero is exact
    const lvl: u8 = if (e.x.fp_checked) e.x.fp_level else 0;
    const ok_mask: u16 = if (is_f64) e.x.vec.ok_s64 else e.x.vec.ok_s32;
    const a_ok = (ok_mask & cm.vbit(s1)) != 0;
    const b_ok = if (s2) |r2| (ok_mask & cm.vbit(r2)) != 0 else false;
    if (is_f64) {
        const la = cm.l_t;
        const lb = fp_lb64;
        const lr = cm.l_t + 2;
        e.get(cm.vloLoc(s1));
        e.vlane(cm.S.i64x2_extract_lane, 0);
        e.set(la);
        e.get(la);
        e.op(W.f64_reinterpret);
        e.get(lb);
        e.op(W.f64_reinterpret);
        e.op(@as(u8, 0xa0) + @as(u8, k));
        e.op(W.i64_reinterpret);
        e.set(lr);
        if (lvl == 2) {
            getFloat(e, lr, true, false);
            getFloat(e, lr, true, false);
            e.op(W.f64_ne);
            e.open(W.@"if", W.void_t);
            e.handBack(at.k, at.pc);
            e.close();
            e.x.vec.clearOk(cm.vbit(dst));
        } else {
            var have_cond = false;
            if (lvl == 0) {
                mxcsrFast(e);
                have_cond = true;
            }
            for ([_]u32{ la, lb }, [_]bool{ a_ok, b_ok }) |l, known| {
                if (known) continue;
                // not denormal: (x << 1) - 1 >= 2^53 - 1 (unsigned)
                e.get(l);
                e.k64(1);
                e.op(W.i64_shl);
                e.k64(1);
                e.op(W.i64_sub);
                e.k64((@as(u64, 1) << 53) - 1);
                e.op(op_i64_ge_u);
                if (have_cond) e.op(W.i32_and) else have_cond = true;
            }
            // normal result: exponent in [1, 2046] for level 1 add/sub (FTZ=0, PE=1),
            // else [2, 2045] (no underflow/overflow/FTZ)
            e.get(lr);
            e.k64(1);
            e.op(W.i64_shl);
            if (lvl == 1 and zero_ok_always) {
                e.k64(@as(u64, 1) << 53);
                e.op(W.i64_sub);
                e.k64(@as(u64, 0x7fe) << 53);
            } else {
                e.k64(@as(u64, 2) << 53);
                e.op(W.i64_sub);
                e.k64(@as(u64, 2044) << 53);
            }
            e.op(op_i64_lt_u);
            // or an exact zero
            e.get(lr);
            e.k64(1);
            e.op(W.i64_shl);
            e.op(op_i64_eqz);
            if (!zero_ok_always) {
                zeroInput64(e, la);
                if (k == 2) {
                    zeroInput64(e, lb);
                    e.op(W.i32_or);
                }
                e.op(W.i32_and);
            }
            e.op(W.i32_or);
            if (have_cond) e.op(W.i32_and);
            e.op(W.i32_eqz);
            e.open(W.@"if", W.void_t);
            e.handBack(at.k, at.pc);
            e.close();
            if (lvl == 0) precisionCheck(e, at, k, true);
            e.x.vec.ok_s64 |= cm.vbit(s1);
            if (s2) |r2| e.x.vec.ok_s64 |= cm.vbit(r2);
            e.x.vec.setScalarOk(dst, s1, true, is_vex);
        }
        e.get(cm.vloLoc(s1));
        e.get(lr);
        e.vlane(cm.S.i64x2_replace_lane, 0);
    } else {
        const la = cm.l_w;
        const lb = fp_lb32;
        const lr = cm.l_w + 2;
        e.get(cm.vloLoc(s1));
        e.vlane(cm.S.i32x4_extract_lane, 0);
        e.set(la);
        e.get(la);
        e.op(W.f32_reinterpret);
        e.get(lb);
        e.op(W.f32_reinterpret);
        e.op(@as(u8, 0x92) + @as(u8, k));
        e.op(W.i32_reinterpret);
        e.set(lr);
        if (lvl == 2) {
            getFloat(e, lr, false, false);
            getFloat(e, lr, false, false);
            e.op(0x5c); // f32.ne
            e.open(W.@"if", W.void_t);
            e.handBack(at.k, at.pc);
            e.close();
            e.x.vec.clearOk(cm.vbit(dst));
        } else {
            var have_cond = false;
            if (lvl == 0) {
                mxcsrFast(e);
                have_cond = true;
            }
            for ([_]u32{ la, lb }, [_]bool{ a_ok, b_ok }) |l, known| {
                if (known) continue;
                e.get(l);
                e.k32(1);
                e.op(W.i32_shl);
                e.k32(1);
                e.op(op_i32_sub);
                e.k32((1 << 24) - 1);
                e.op(op_i32_ge_u);
                if (have_cond) e.op(W.i32_and) else have_cond = true;
            }
            // normal result: exponent in [1, 254] for level 1 add/sub, else [2, 253]
            e.get(lr);
            e.k32(1);
            e.op(W.i32_shl);
            if (lvl == 1 and zero_ok_always) {
                e.k32(1 << 24);
                e.op(op_i32_sub);
                e.k32(@bitCast(@as(u32, 0xfe) << 24));
            } else {
                e.k32(2 << 24);
                e.op(op_i32_sub);
                e.k32(@bitCast(@as(u32, 252) << 24));
            }
            e.op(op_i32_lt_u);
            e.get(lr);
            e.k32(1);
            e.op(W.i32_shl);
            e.op(W.i32_eqz);
            if (!zero_ok_always) {
                zeroInput32(e, la);
                if (k == 2) {
                    zeroInput32(e, lb);
                    e.op(W.i32_or);
                }
                e.op(W.i32_and);
            }
            e.op(W.i32_or);
            if (have_cond) e.op(W.i32_and);
            e.op(W.i32_eqz);
            e.open(W.@"if", W.void_t);
            e.handBack(at.k, at.pc);
            e.close();
            if (lvl == 0) precisionCheck(e, at, k, false);
            e.x.vec.ok_s32 |= cm.vbit(s1);
            if (s2) |r2| e.x.vec.ok_s32 |= cm.vbit(r2);
            e.x.vec.setScalarOk(dst, s1, false, is_vex);
        }
        e.get(cm.vloLoc(s1));
        e.get(lr);
        e.vlane(cm.S.i32x4_replace_lane, 0);
    }
    e.set(cm.vloLoc(dst));
    storeDst(e, dst, is_vex, false);
}

pub const fp_mxcsr = cm.l_mxcsr;

/// Default rounding and masks (any FTZ/DAZ); sticky flags are retained.
pub fn mxcsrFast(e: *Emit) void {
    // Compiled arithmetic either leaves MXCSR unchanged or hands back.
    // A successful guard therefore dominates later operations in this
    // member. Unknown helpers invalidate it through the register reload.
    if (e.x.vec.mxcsr_cached) {
        e.k32(1);
        return;
    }
    cm.xAddr(e);
    e.mem(W.i32_load, 2, mxcsr_off);
    e.tee(fp_mxcsr);
    // FTZ (bit 15) and DAZ (bit 6) are ignored: every compiled FP path
    // hands back on a denormal input and on any nonzero result outside the
    // normal range (or produces neither), the only cases they change.
    e.k32(0x7f80);
    e.op(W.i32_and);
    e.k32(0x1f80);
    e.op(W.i32_eq);
    e.x.vec.mxcsr_cached = true;
}

pub fn getFloat(e: *Emit, local: u32, wide: bool, negate: bool) void {
    e.get(local);
    if (negate) {
        if (wide) e.k64(0x8000_0000_0000_0000) else e.k32(@bitCast(@as(u32, 0x8000_0000)));
        e.op(if (wide) W.i64_xor else W.i32_xor);
    }
    e.op(if (wide) W.f64_reinterpret else W.f32_reinterpret);
}

/// Use the same exactness predicates as cpu/fpu.zig's RNE fast paths.
/// No architectural state changes until both the range and this proof pass.
fn precisionCheck(e: *Emit, at: At, k: u2, wide: bool) void {
    e.get(fp_mxcsr);
    e.k32(0x20);
    e.op(W.i32_and);
    e.op(W.i32_eqz);
    e.open(W.@"if", W.void_t);
    exactScalar(e, k, wide);
    e.op(W.i32_eqz);
    e.open(W.@"if", W.void_t);
    e.handBack(at.k, at.pc);
    e.close();
    e.close();
}

pub fn exactScalar(e: *Emit, k: u2, wide: bool) void {
    const la = if (wide) cm.l_t else cm.l_w;
    const lb = la + 1;
    const lr = la + 2;
    if (k <= 1) {
        // Knuth TwoSum: bb = r-a; error = (a-(r-bb)) + (b-bb).
        // Its residual is exact even with gradual underflow. Subtraction
        // uses -b consistently, while r is the already computed a-b.
        const bb = la + 3;
        const sub: u8 = if (wide) W.f64_sub else 0x93;
        getFloat(e, lr, wide, false);
        getFloat(e, la, wide, false);
        e.op(sub);
        e.op(if (wide) W.i64_reinterpret else W.i32_reinterpret);
        e.set(bb);
        getFloat(e, la, wide, false);
        getFloat(e, lr, wide, false);
        getFloat(e, bb, wide, false);
        e.op(sub);
        e.op(sub);
        getFloat(e, lb, wide, k == 1);
        getFloat(e, bb, wide, false);
        e.op(sub);
        e.op(if (wide) W.f64_add else 0x92);
        e.op(if (wide) W.i64_reinterpret else W.i32_reinterpret);
        if (wide) e.k64(1) else e.k32(1);
        e.op(if (wide) W.i64_shl else W.i32_shl);
        e.op(if (wide) W.i64_eqz else W.i32_eqz);
        return;
    }
    // The preceding range check admits a zero only when it is exact.
    if (wide) zeroInput64(e, lr) else zeroInput32(e, lr);
    if (!wide) {
        // A product of binary32 significands has at most 48 bits and its
        // entire exponent range fits binary64. Both products below are
        // exact, including the division check r*b == a.
        getFloat(e, if (k == 2) la else lr, false, false);
        e.op(W.f64_promote);
        getFloat(e, lb, false, false);
        e.op(W.f64_promote);
        e.op(W.f64_mul);
        getFloat(e, if (k == 2) lr else la, false, false);
        e.op(W.f64_promote);
        e.op(W.f64_eq);
    } else {
        const ma = cm.l_t + 4;
        const mb = cm.l_t + 5;
        const za = cm.l_t + 6;
        const zb = cm.l_t + 7;
        for ([_]u32{ la, lb }, [_]u32{ ma, mb }, [_]u32{ za, zb }) |input, mantissa, zeros| {
            e.get(input);
            e.k64(0x000f_ffff_ffff_ffff);
            e.op(W.i64_and);
            e.k64(1 << 52);
            e.op(W.i64_or);
            e.tee(mantissa);
            e.op(W.i64_ctz);
            e.set(zeros);
        }
        if (k == 2) {
            // Odd-significand product fits 53 bits iff t>=53, or t==52
            // and the product is below 2^53. Only the latter case uses
            // the product comparison, and its product is at most 54 bits.
            e.get(za);
            e.get(zb);
            e.op(W.i64_add);
            e.tee(cm.l_t + 3);
            e.k64(53);
            e.op(W.i64_ge_u);
            e.get(cm.l_t + 3);
            e.k64(52);
            e.op(W.i64_eq);
        }
        e.get(ma);
        e.get(za);
        e.op(W.i64_shr_u);
        e.get(mb);
        e.get(zb);
        e.op(W.i64_shr_u);
        if (k == 2) {
            e.op(W.i64_mul);
            e.k64(1 << 53);
            e.op(W.i64_lt_u);
            e.op(W.i32_and);
            e.op(W.i32_or);
        } else {
            // The implicit bit makes both odd significands nonzero, so
            // remainder cannot trap. Division is exact iff ob divides oa.
            e.op(W.i64_rem_u);
            e.op(W.i64_eqz);
        }
    }
    e.op(W.i32_or);
}

fn zeroInput32(e: *Emit, l: u32) void {
    e.get(l);
    e.k32(1);
    e.op(W.i32_shl);
    e.op(W.i32_eqz);
}

fn zeroInput64(e: *Emit, l: u32) void {
    e.get(l);
    e.k64(1);
    e.op(W.i64_shl);
    e.op(op_i64_eqz);
}

pub fn emit(e: *Emit, o: Op, at: At) void {
    if (o.h == .mmx) {
        mmx.emit(e, o, at);
        return;
    }
    if (o.h == .vec_m) return emitMem(e, o, at);
    if (o.h == .vec_x) return emitX(e, o, at, regSrc(o.e & 0xf));
    if (o.h == .vec_f) return vecf.emit(e, o, at, regSrc(o.e & 0xf));
    if (o.h == .vec_h) {
        vech.emit(e, o, at);
        e.x.vec.clearOk(vech.usage(o).vwrite);
        return;
    }
    if (o.h == .fma) {
        emitFma(e, o, at);
        e.x.vec.clearOk(cm.vbit(o.d));
        return;
    }
    emitKind(e, o, at, regSrc(o.e & 0xf));
}

/// vec_m: the memory operand's checks (any failure hands back before a
/// register changes), its load into `mem_src`, then the vec_op.
fn emitMem(e: *Emit, o: Op, at: At) void {
    const n: u64 = ops.vecMemBytes(o);
    const lt = cm.l_mem;
    const address = ops.vecMemAddress(o, jit.branch.stripKey(at.pc) +% o.len, e.x.is_compat);
    const off = jit.mem.vecOperand(e, address, at, n, if ((o.aux & 0x80) != 0) 15 else 0);
    switch (n) {
        1, 2, 4, 8 => {
            e.vop(switch (n) {
                1 => cm.S.v128_load8_splat,
                2 => cm.S.v128_load16_splat,
                4 => cm.S.v128_load32_splat,
                else => cm.S.v128_load64_splat,
            });
            e.uleb(0);
            e.uleb(off);
            e.set(mem_src.lo);
        },
        else => {
            if (e.mem32) e.op(W.i64_ext_u);
            e.set(lt);
            e.get(lt);
            e.addr();
            e.vop(cm.S.v128_load);
            e.uleb(0);
            e.uleb(off);
            e.set(mem_src.lo);
            if ((o.sz & 0x40) != 0) {
                if (n == 32) {
                    e.get(lt);
                    e.addr();
                    e.vop(cm.S.v128_load);
                    e.uleb(0);
                    e.uleb(off + 16);
                    e.set(mem_src.hi);
                } else {
                    e.get(mem_src.lo);
                    e.set(mem_src.hi);
                }
            }
        },
    }
    const inner = ops.vecMemOp(o, 0);
    if (inner.h == .vec_f) vecf.emit(e, inner, at, mem_src) else if (inner.h == .vec_x) emitX(e, inner, at, mem_src) else emitKind(e, inner, at, mem_src);
}

fn emitKind(e: *Emit, o: Op, at: At, b: Src) void {
    const is_vex = (o.sz & 0x80) != 0;
    const is_256 = (o.sz & 0x40) != 0;
    const vk: VecKind = @enumFromInt(o.sz & 0x3f);
    const dst: u8 = o.d;
    const s1: u8 = o.e >> 4;
    const s2: u8 = o.e & 0xf;

    switch (vk) {
        .fp_s => return emitFpScalar(e, o, at, dst, s1, s2, b, is_vex),
        .vmov => {
            e.get(b.lo);
            e.set(cm.vloLoc(dst));
            if (is_256) {
                e.get(b.hi);
                e.set(cm.vhiLoc(dst));
            } else storeDst(e, dst, is_vex, false);
            if (b.lo != mem_src.lo) {
                const sbit = cm.vbit(s2);
                const dbit = cm.vbit(dst);
                const s32 = (e.x.vec.ok_s32 & sbit) != 0;
                const s64 = (e.x.vec.ok_s64 & sbit) != 0;
                const lo32 = (e.x.vec.ok_lo32 & sbit) != 0;
                const lo64 = (e.x.vec.ok_lo64 & sbit) != 0;
                const hi32 = if (is_256) (e.x.vec.ok_hi32 & sbit) != 0 else if (is_vex) true else (e.x.vec.ok_hi32 & dbit) != 0;
                const hi64 = if (is_256) (e.x.vec.ok_hi64 & sbit) != 0 else if (is_vex) true else (e.x.vec.ok_hi64 & dbit) != 0;
                e.x.vec.clearOk(dbit);
                if (s32) e.x.vec.ok_s32 |= dbit;
                if (s64) e.x.vec.ok_s64 |= dbit;
                if (lo32) e.x.vec.ok_lo32 |= dbit;
                if (lo64) e.x.vec.ok_lo64 |= dbit;
                if (hi32) e.x.vec.ok_hi32 |= dbit;
                if (hi64) e.x.vec.ok_hi64 |= dbit;
            } else e.x.vec.clearOk(cm.vbit(dst));
            return;
        },
        .movq => {
            e.get(b.lo);
            cm.k128(e, std.math.maxInt(u64), 0);
            e.vop(cm.S.v128_and);
            e.set(cm.vloLoc(dst));
            storeDst(e, dst, is_vex, false);
        },
        .unpack => {
            const perm = ops.unpackMask(o.aux);
            e.get(cm.vloLoc(s1));
            e.get(b.lo);
            e.vop(cm.S.i8x16_shuffle);
            e.ops(&perm);
            e.set(cm.vloLoc(dst));
            if (is_256) {
                e.get(cm.vhiLoc(s1));
                e.get(b.hi);
                e.vop(cm.S.i8x16_shuffle);
                e.ops(&perm);
                e.set(cm.vhiLoc(dst));
            } else storeDst(e, dst, is_vex, false);
        },
        .vzero => {
            for (0..16) |i| {
                cm.k128(e, 0, 0);
                e.set(cm.vhiLoc(@intCast(i)));
                if (o.aux != 0) {
                    cm.k128(e, 0, 0);
                    e.set(cm.vloLoc(@intCast(i)));
                }
            }
        },
        .vand => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.v128_and, false),
        .vandn => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.v128_andnot, true),
        .vor => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.v128_or, false),
        .vxor => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.v128_xor, false),
        .paddb => emitSimpleBin(e, dst, s1, b, is_vex, is_256, switch (o.aux) {
            0 => cm.S.i8x16_add,
            1 => cm.S.i8x16_add_sat_u,
            else => cm.S.i8x16_add_sat_s,
        }, false),
        .paddw => emitSimpleBin(e, dst, s1, b, is_vex, is_256, switch (o.aux) {
            0 => cm.S.i16x8_add,
            1 => cm.S.i16x8_add_sat_u,
            else => cm.S.i16x8_add_sat_s,
        }, false),
        .paddd => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i32x4_add, false),
        .paddq => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i64x2_add, false),
        .psubb => emitSimpleBin(e, dst, s1, b, is_vex, is_256, switch (o.aux) {
            0 => cm.S.i8x16_sub,
            1 => cm.S.i8x16_sub_sat_u,
            else => cm.S.i8x16_sub_sat_s,
        }, false),
        .psubw => emitSimpleBin(e, dst, s1, b, is_vex, is_256, switch (o.aux) {
            0 => cm.S.i16x8_sub,
            1 => cm.S.i16x8_sub_sat_u,
            else => cm.S.i16x8_sub_sat_s,
        }, false),
        .psubd => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i32x4_sub, false),
        .psubq => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i64x2_sub, false),
        .pcmpeqb => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i8x16_eq, false),
        .pcmpeqw => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i16x8_eq, false),
        .pcmpeqd => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i32x4_eq, false),
        .pcmpeqq => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i64x2_eq, false),
        .pcmpgtb => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i8x16_gt_s, false),
        .pcmpgtw => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i16x8_gt_s, false),
        .pcmpgtd => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i32x4_gt_s, false),
        .pcmpgtq => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i64x2_gt_s, false),
        .pminub => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i8x16_min_u, false),
        .pmaxub => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i8x16_max_u, false),
        .pminsb => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i8x16_min_s, false),
        .pmaxsb => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i8x16_max_s, false),
        .pminsw => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i16x8_min_s, false),
        .pmaxsw => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i16x8_max_s, false),
        .pminud => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i32x4_min_u, false),
        .pmaxud => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i32x4_max_u, false),
        .pminsd => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i32x4_min_s, false),
        .pmaxsd => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i32x4_max_s, false),
        .pmulld => emitSimpleBin(e, dst, s1, b, is_vex, is_256, cm.S.i32x4_mul, false),
        .pmul_wide => {
            emitWidenMul(e, cm.vloLoc(dst), cm.vloLoc(s1), b.lo, o.aux != 0);
            if (is_256) {
                emitWidenMul(e, cm.vhiLoc(dst), cm.vhiLoc(s1), b.hi, o.aux != 0);
            } else storeDst(e, dst, is_vex, false);
        },
        .pmovmskb => {
            e.get(b.lo);
            e.vop(cm.S.i8x16_bitmask);
            if (is_256) {
                e.get(b.hi);
                e.vop(cm.S.i8x16_bitmask);
                e.k32(16);
                e.op(W.i32_shl);
                e.op(W.i32_or);
            }
            e.op(W.i64_ext_u);
            e.set(cm.localGpr(dst));
        },
        .pshufb => {
            cm.k128(e, 0x0f0f_0f0f_0f0f_0f0f, 0x0f0f_0f0f_0f0f_0f0f);
            e.set(cm.l_q);
            cm.k128(e, 0x8080_8080_8080_8080, 0x8080_8080_8080_8080);
            e.set(cm.l_q + 1);

            const swizOne = struct {
                fn f(em: *Emit, a_loc: u32, b_loc: u32, out_loc: u32) void {
                    em.get(a_loc);
                    em.get(b_loc);
                    em.get(cm.l_q);
                    em.vop(cm.S.v128_and);
                    em.get(b_loc);
                    em.get(cm.l_q + 1);
                    em.vop(cm.S.v128_and);
                    em.vop(cm.S.v128_or);
                    em.vop(cm.S.i8x16_swizzle);
                    em.set(out_loc);
                }
            }.f;

            swizOne(e, cm.vloLoc(s1), b.lo, cm.vloLoc(dst));
            if (is_256) {
                swizOne(e, cm.vhiLoc(s1), b.hi, cm.vhiLoc(dst));
            } else storeDst(e, dst, is_vex, false);
        },
        .pshufw => {
            const imm: u8 = @truncate(o.imm);
            const first: usize = if (o.imm & 0x100 != 0) 8 else 0;
            var perm: [16]u8 = undefined;
            for (&perm, 0..) |*v, i| v.* = @intCast(i);
            for (0..4) |i| {
                const dest = first + i * 2;
                const from = first + ((imm >> @intCast(i * 2)) & 3) * 2;
                perm[dest] = @intCast(from);
                perm[dest + 1] = @intCast(from + 1);
            }
            emitByteShuffle(e, dst, b, b, is_vex, is_256, &perm);
        },
        .palignr => {
            const imm: u8 = @truncate(o.imm);
            if (imm >= 32) {
                cm.k128(e, 0, 0);
                e.set(cm.vloLoc(dst));
                if (is_256 or is_vex) {
                    cm.k128(e, 0, 0);
                    e.set(cm.vhiLoc(dst));
                }
            } else {
                var perm: [16]u8 = undefined;
                for (&perm, 0..) |*v, i| v.* = @intCast((imm & 15) + i);
                emitByteShuffle(e, dst, if (imm < 16) b else regSrc(s1), if (imm < 16) regSrc(s1) else null, is_vex, is_256, &perm);
            }
        },
        .pshufd => {
            const imm: u8 = @truncate(o.imm);
            var perm: [16]u8 = undefined;
            for (0..4) |di| {
                const sel = (imm >> @intCast(di * 2)) & 3;
                for (0..4) |bi| perm[di * 4 + bi] = @intCast(sel * 4 + bi);
            }
            e.get(b.lo);
            e.get(b.lo);
            e.vop(cm.S.i8x16_shuffle);
            e.ops(&perm);
            e.set(cm.vloLoc(dst));
            if (is_256) {
                e.get(b.hi);
                e.get(b.hi);
                e.vop(cm.S.i8x16_shuffle);
                e.ops(&perm);
                e.set(cm.vhiLoc(dst));
            } else storeDst(e, dst, is_vex, false);
        },
        .psllw_i, .psrlw_i, .psraw_i, .pslld_i, .psrld_i, .psrad_i, .psllq_i, .psrlq_i => {
            const sh = o.imm;
            const limit: u64 = switch (vk) {
                .psllw_i, .psrlw_i, .psraw_i => 16,
                .pslld_i, .psrld_i, .psrad_i => 32,
                else => 64,
            };
            const is_sra = vk == .psraw_i or vk == .psrad_i;
            const wop: u32 = switch (vk) {
                .psllw_i => cm.S.i16x8_shl,
                .psrlw_i => cm.S.i16x8_shr_u,
                .psraw_i => cm.S.i16x8_shr_s,
                .pslld_i => cm.S.i32x4_shl,
                .psrld_i => cm.S.i32x4_shr_u,
                .psrad_i => cm.S.i32x4_shr_s,
                .psllq_i => cm.S.i64x2_shl,
                .psrlq_i => cm.S.i64x2_shr_u,
                else => unreachable,
            };
            const emitShiftLane = struct {
                fn f(em: *Emit, src_loc: u32, dst_loc: u32, count: u64, lim: u64, sra: bool, opw: u32) void {
                    if (count >= lim) {
                        if (sra) {
                            em.get(src_loc);
                            em.k32(@intCast(lim - 1));
                            em.vop(opw);
                            em.set(dst_loc);
                        } else {
                            cm.k128(em, 0, 0);
                            em.set(dst_loc);
                        }
                    } else {
                        em.get(src_loc);
                        em.k32(@intCast(count));
                        em.vop(opw);
                        em.set(dst_loc);
                    }
                }
            }.f;
            emitShiftLane(e, b.lo, cm.vloLoc(dst), sh, limit, is_sra, wop);
            if (is_256) {
                emitShiftLane(e, b.hi, cm.vhiLoc(dst), sh, limit, is_sra, wop);
            } else storeDst(e, dst, is_vex, false);
        },
        .vpbroadcastb => {
            e.get(b.lo);
            e.vlane(cm.S.i8x16_extract_lane_u, 0);
            e.vop(cm.S.i8x16_splat);
            e.tee(cm.vloLoc(dst));
            if (is_256) e.set(cm.vhiLoc(dst)) else {
                e.op(W.drop);
                storeDst(e, dst, true, false);
            }
        },
        .vpbroadcastw => {
            e.get(b.lo);
            e.vlane(0x19, 0);
            e.vop(cm.S.i16x8_splat);
            e.tee(cm.vloLoc(dst));
            if (is_256) e.set(cm.vhiLoc(dst)) else {
                e.op(W.drop);
                storeDst(e, dst, true, false);
            }
        },
        .vpbroadcastd => {
            e.get(b.lo);
            e.vlane(cm.S.i32x4_extract_lane, 0);
            e.vop(cm.S.i32x4_splat);
            e.tee(cm.vloLoc(dst));
            if (is_256) e.set(cm.vhiLoc(dst)) else {
                e.op(W.drop);
                storeDst(e, dst, true, false);
            }
        },
        .vpbroadcastq => {
            e.get(b.lo);
            e.vlane(cm.S.i64x2_extract_lane, 0);
            e.vop(cm.S.i64x2_splat);
            e.tee(cm.vloLoc(dst));
            if (is_256) e.set(cm.vhiLoc(dst)) else {
                e.op(W.drop);
                storeDst(e, dst, true, false);
            }
        },
        .mov_g2x => {
            cm.k128(e, 0, 0);
            e.get(cm.localGpr(s2));
            if (o.aux == 64) {
                e.vlane(cm.S.i64x2_replace_lane, 0);
            } else {
                e.op(W.i32_wrap);
                e.vlane(cm.S.i32x4_replace_lane, 0);
            }
            e.set(cm.vloLoc(dst));
            storeDst(e, dst, is_vex, false);
        },
        .mov_x2g => {
            e.get(b.lo);
            if (o.aux == 64) {
                e.vlane(cm.S.i64x2_extract_lane, 0);
            } else {
                e.vlane(cm.S.i32x4_extract_lane, 0);
                e.op(W.i64_ext_u);
            }
            e.set(cm.localGpr(dst));
        },
        .aesenc => {
            aesColumns(e, cm.vloLoc(s1), tab_te, shift_rows);
            e.get(b.lo);
            e.vop(cm.S.v128_xor);
            e.set(cm.vloLoc(dst));
            storeDst(e, dst, is_vex, false);
        },
        .aesenclast => {
            aesSubShift(e, cm.vloLoc(s1), tab_s, shift_rows);
            e.get(b.lo);
            e.vop(cm.S.v128_xor);
            e.set(cm.vloLoc(dst));
            storeDst(e, dst, is_vex, false);
        },
        .aesdec => {
            aesColumns(e, cm.vloLoc(s1), tab_td, inv_shift_rows);
            e.get(b.lo);
            e.vop(cm.S.v128_xor);
            e.set(cm.vloLoc(dst));
            storeDst(e, dst, is_vex, false);
        },
        .aesdeclast => {
            aesSubShift(e, cm.vloLoc(s1), tab_is, inv_shift_rows);
            e.get(b.lo);
            e.vop(cm.S.v128_xor);
            e.set(cm.vloLoc(dst));
            storeDst(e, dst, is_vex, false);
        },
        .aesimc => {
            aesColumns(e, b.lo, tab_im, identity);
            e.set(cm.vloLoc(dst));
            storeDst(e, dst, is_vex, false);
        },
        .sha256rnds2 => sha256Rnds2Clean(e, dst, s1, b),
        .sha256msg1 => emitSha256Msg1(e, dst, s1, b),
        .sha256msg2 => emitSha256Msg2(e, dst, s1, b),
    }
    e.x.vec.clearOk(if (vk == .vzero) 0xffff else cm.vbit(dst));
}

// ---- vec_x ---------------------------------------------------------------

const X = struct {
    const i8x16_abs = 0x60;
    const i8x16_narrow_i16x8_s = 0x65;
    const i8x16_narrow_i16x8_u = 0x66;
    const i8x16_avgr_u = 0x7b;
    const i16x8_extadd_pairwise_i8x16_u = 0x7d;
    const i32x4_extadd_pairwise_i16x8_u = 0x7f;
    const i16x8_abs = 0x80;
    const i16x8_q15mulr_sat_s = 0x82;
    const i16x8_narrow_i32x4_s = 0x85;
    const i16x8_narrow_i32x4_u = 0x86;
    const i16x8_mul = 0x95;
    const i16x8_min_u = 0x97;
    const i16x8_max_u = 0x99;
    const i16x8_avgr_u = 0x9b;
    const i32x4_abs = 0xa0;
    const i32x4_extmul_low_i16x8_s = 0xbc;
    const i32x4_extmul_high_i16x8_s = 0xbd;
    const i32x4_extmul_low_i16x8_u = 0xbe;
    const i32x4_extmul_high_i16x8_u = 0xbf;
    const i64x2_extmul_low_i32x4_s = 0xdc;
    const i8x16_ne = 0x24;
    const i16x8_ne = 0x2e;
    const i32x4_ne = 0x38;
    const i64x2_shr_u = 0xcd;
    const i64x2_shr_s = 0xcc;
    const i16x8_sub = 0x91;
    /// extend_low_s; +1 high_s, +2 low_u, +3 high_u: 8->16, 16->32, 32->64
    const extend = [3]u32{ 0x87, 0xa7, 0xc7 };
};

fn xUsage(o: Op) Use {
    const k: ops.VecXKind = @enumFromInt(o.sz & 0x3f);
    const s1: u8 = o.e >> 4;
    const s2: u8 = o.e & 0xf;
    return switch (k) {
        .pabsb, .pabsw, .pabsd, .pmovx, .pslldq, .psrldq => .{ .vread = cm.vbit(s2), .vwrite = cm.vbit(o.d) },
        .pextr => .{ .write = cm.xbit(o.d), .vread = cm.vbit(s2) },
        .pinsr, .fcvtsi => .{ .read = cm.xbit(s2), .vread = cm.vbit(s1), .vwrite = cm.vbit(o.d) },
        .pblendvb => .{
            .vread = cm.vbit(s1) | cm.vbit(s2) | cm.vbit(if ((o.sz & 0x80) != 0) @truncate(o.imm & 0xf) else 0),
            .vwrite = cm.vbit(o.d),
        },
        else => .{ .vread = cm.vbit(s1) | cm.vbit(s2), .vwrite = cm.vbit(o.d) },
    };
}

fn evenDwords(e: *Emit, l: u32) void {
    e.get(l);
    e.get(l);
    e.vop(cm.S.i8x16_shuffle);
    e.ops(&.{ 0, 1, 2, 3, 8, 9, 10, 11, 4, 5, 6, 7, 12, 13, 14, 15 });
}

fn bin(e: *Emit, a: u32, b: u32, wop: u32) void {
    e.get(a);
    e.get(b);
    e.vop(wop);
}

/// One 128-bit half of vec_x kind `k` (a and b that half's locals of s1
/// and s2, h the half): the result on the stack.
fn xHalf(e: *Emit, o: Op, k: ops.VecXKind, a: u32, b: u32, h: usize) void {
    const imm: u8 = @truncate(o.imm);
    switch (k) {
        .packsswb => bin(e, a, b, X.i8x16_narrow_i16x8_s),
        .packssdw => bin(e, a, b, X.i16x8_narrow_i32x4_s),
        .packuswb => bin(e, a, b, X.i8x16_narrow_i16x8_u),
        .packusdw => bin(e, a, b, X.i16x8_narrow_i32x4_u),
        .pavgb => bin(e, a, b, X.i8x16_avgr_u),
        .pavgw => bin(e, a, b, X.i16x8_avgr_u),
        .pmullw => bin(e, a, b, X.i16x8_mul),
        .pminuw => bin(e, a, b, X.i16x8_min_u),
        .pmaxuw => bin(e, a, b, X.i16x8_max_u),
        .pmulhw, .pmulhuw => {
            bin(e, a, b, if (k == .pmulhw) X.i32x4_extmul_low_i16x8_s else X.i32x4_extmul_low_i16x8_u);
            bin(e, a, b, if (k == .pmulhw) X.i32x4_extmul_high_i16x8_s else X.i32x4_extmul_high_i16x8_u);
            e.vop(cm.S.i8x16_shuffle);
            e.ops(&.{ 2, 3, 6, 7, 10, 11, 14, 15, 18, 19, 22, 23, 26, 27, 30, 31 });
        },
        .pmuldq => {
            evenDwords(e, a);
            evenDwords(e, b);
            e.vop(X.i64x2_extmul_low_i32x4_s);
        },
        .pabsb => {
            e.get(b);
            e.vop(X.i8x16_abs);
        },
        .pabsw => {
            e.get(b);
            e.vop(X.i16x8_abs);
        },
        .pabsd => {
            e.get(b);
            e.vop(X.i32x4_abs);
        },
        .psignb, .psignw, .psignd => {
            // (a ^ m) - m with m the sign mask of b, and zero where b is
            const w: u32 = switch (k) {
                .psignb => 0,
                .psignw => 1,
                else => 2,
            };
            const shr_s = ([3]u32{ cm.S.i8x16_shr_s, cm.S.i16x8_shr_s, cm.S.i32x4_shr_s })[w];
            const sub = ([3]u32{ cm.S.i8x16_sub, X.i16x8_sub, cm.S.i32x4_sub })[w];
            const ne = ([3]u32{ X.i8x16_ne, X.i16x8_ne, X.i32x4_ne })[w];
            const t = cm.l_q + 2;
            e.get(a);
            e.get(b);
            e.k32((@as(i32, 8) << @intCast(w)) - 1);
            e.vop(shr_s);
            e.tee(t);
            e.vop(cm.S.v128_xor);
            e.get(t);
            e.vop(sub);
            e.get(b);
            cm.k128(e, 0, 0);
            e.vop(ne);
            e.vop(cm.S.v128_and);
        },
        .psadbw => {
            const t = cm.l_q + 2;
            bin(e, a, b, cm.S.i8x16_max_u);
            bin(e, a, b, cm.S.i8x16_min_u);
            e.vop(cm.S.i8x16_sub);
            e.vop(X.i16x8_extadd_pairwise_i8x16_u);
            e.vop(X.i32x4_extadd_pairwise_i16x8_u);
            e.tee(t);
            e.get(t);
            e.k32(32);
            e.vop(X.i64x2_shr_u);
            e.vop(cm.S.i32x4_add);
            cm.k128(e, 0xffff, 0xffff);
            e.vop(cm.S.v128_and);
        },
        .pslldq, .psrldq => {
            var perm: [16]u8 = undefined;
            for (&perm, 0..) |*v, i| {
                v.* = if (imm >= 16) 16 else if (k == .psrldq)
                    (if (i + imm < 16) @intCast(i + imm) else 16)
                else if (i >= imm) @intCast(i - imm) else 16;
            }
            e.get(b);
            cm.k128(e, 0, 0);
            e.vop(cm.S.i8x16_shuffle);
            e.ops(&perm);
        },
        .psrlw, .psrld, .psrlq, .psraw, .psrad, .psllw, .pslld, .psllq => {
            // the count in l_t (xShiftCount)
            const width: u32 = switch (k) {
                .psrlw, .psraw, .psllw => 16,
                .psrld, .psrad, .pslld => 32,
                else => 64,
            };
            const wop: u32 = switch (k) {
                .psrlw => cm.S.i16x8_shr_u,
                .psrld => cm.S.i32x4_shr_u,
                .psrlq => cm.S.i64x2_shr_u,
                .psraw => cm.S.i16x8_shr_s,
                .psrad => cm.S.i32x4_shr_s,
                .psllw => cm.S.i16x8_shl,
                .pslld => cm.S.i32x4_shl,
                else => cm.S.i64x2_shl,
            };
            const arith = k == .psraw or k == .psrad;
            e.get(a);
            if (arith) {
                // min(count, width - 1)
                e.get(cm.l_t);
                e.k64(width - 1);
                e.get(cm.l_t);
                e.k64(width);
                e.op(W.i64_lt_u);
                e.op(W.select);
                e.op(W.i32_wrap);
                e.vop(wop);
            } else {
                e.get(cm.l_t);
                e.op(W.i32_wrap);
                e.vop(wop);
                cm.k128(e, 0, 0);
                e.get(cm.l_t);
                e.k64(width);
                e.op(W.i64_lt_u);
                e.op(W.select);
            }
        },
        .pblendw, .vpblendd => {
            var perm: [16]u8 = undefined;
            for (&perm, 0..) |*v, i| {
                const pick = if (k == .pblendw) (imm >> @intCast(i / 2)) & 1 else (imm >> @intCast(i / 4 + 4 * h)) & 1;
                v.* = @intCast(i + 16 * @as(usize, pick));
            }
            e.get(a);
            e.get(b);
            e.vop(cm.S.i8x16_shuffle);
            e.ops(&perm);
        },
        .pextr, .pinsr => unreachable,
        .fsqrt, .fminmax, .fcvtsi, .fcmp => unreachable,
        .pblendvb => {
            const m: u8 = if ((o.sz & 0x80) != 0) @truncate(o.imm & 0xf) else 0;
            e.get(b);
            e.get(a);
            e.get(if (h == 0) cm.vloLoc(m) else cm.vhiLoc(m));
            switch ((o.imm >> 4) & 3) {
                0 => {
                    e.k32(7);
                    e.vop(cm.S.i8x16_shr_s);
                },
                1 => {
                    e.k32(31);
                    e.vop(cm.S.i32x4_shr_s);
                },
                else => {
                    e.k32(63);
                    e.vop(X.i64x2_shr_s);
                },
            }
            e.vop(cm.S.v128_bitselect);
        },
        .pmovx => {
            // l_q + 2: the source (xEmit stores it first); 256 bits: the
            // last step's low half for h 0, its high half for h 1
            const form: u8 = @truncate(o.imm & 7);
            const z: u32 = if ((o.imm & 8) != 0) 2 else 0;
            const from: usize = switch (form) {
                0, 1, 2 => 0,
                3, 4 => 1,
                else => 2,
            };
            const to: usize = switch (form) {
                0 => 1,
                1, 3 => 2,
                else => 3,
            };
            e.get(cm.l_q + 2);
            for (from..to) |st| {
                const last = st + 1 == to;
                e.vop(X.extend[st] + z + @as(u32, if (last and h == 1) 1 else 0));
            }
        },
        .psllv, .psrlv, .psrav => {
            const q = (o.imm & 1) != 0;
            cm.k128(e, 0, 0);
            for (0..(if (q) @as(usize, 2) else 4)) |i| {
                const li: u8 = @intCast(i);
                if (q) {
                    e.get(a);
                    e.vlane(cm.S.i64x2_extract_lane, li);
                    e.get(b);
                    e.vlane(cm.S.i64x2_extract_lane, li);
                    e.tee(cm.l_t);
                    e.op(if (k == .psllv) W.i64_shl else W.i64_shr_u);
                    e.k64(0);
                    e.get(cm.l_t);
                    e.k64(64);
                    e.op(W.i64_lt_u);
                    e.op(W.select);
                    e.vlane(cm.S.i64x2_replace_lane, li);
                } else {
                    e.get(a);
                    e.vlane(cm.S.i32x4_extract_lane, li);
                    e.get(b);
                    e.vlane(cm.S.i32x4_extract_lane, li);
                    e.set(cm.l_w);
                    if (k == .psrav) {
                        e.get(cm.l_w);
                        e.k32(31);
                        e.get(cm.l_w);
                        e.k32(32);
                        e.op(op_i32_lt_u);
                        e.op(W.select);
                        e.op(W.i32_shr_s);
                    } else {
                        e.get(cm.l_w);
                        e.op(if (k == .psllv) W.i32_shl else W.i32_shr_u);
                        e.k32(0);
                        e.get(cm.l_w);
                        e.k32(32);
                        e.op(op_i32_lt_u);
                        e.op(W.select);
                    }
                    e.vlane(cm.S.i32x4_replace_lane, li);
                }
            }
        },
        .pmulhrsw => {
            // q15mulr saturates 0x8000 * 0x8000 to 0x7fff; x86 gives 0x8000
            bin(e, a, b, X.i16x8_q15mulr_sat_s);
            e.get(a);
            cm.k128(e, 0x8000_8000_8000_8000, 0x8000_8000_8000_8000);
            e.vop(cm.S.i16x8_eq);
            e.get(b);
            cm.k128(e, 0x8000_8000_8000_8000, 0x8000_8000_8000_8000);
            e.vop(cm.S.i16x8_eq);
            e.vop(cm.S.v128_and);
            e.vop(cm.S.v128_xor);
        },
        .pmaddubsw => {
            // a's bytes unsigned, b's signed; each product fits 16 bits
            e.get(a);
            cm.k128(e, 0x00ff_00ff_00ff_00ff, 0x00ff_00ff_00ff_00ff);
            e.vop(cm.S.v128_and);
            e.get(b);
            e.k32(8);
            e.vop(cm.S.i16x8_shl);
            e.k32(8);
            e.vop(cm.S.i16x8_shr_s);
            e.vop(X.i16x8_mul);
            e.get(a);
            e.k32(8);
            e.vop(cm.S.i16x8_shr_u);
            e.get(b);
            e.k32(8);
            e.vop(cm.S.i16x8_shr_s);
            e.vop(X.i16x8_mul);
            e.vop(cm.S.i16x8_add_sat_s);
        },
    }
}

fn emitX(e: *Emit, o: Op, at: At, b: Src) void {
    const is_vex = (o.sz & 0x80) != 0;
    const is_256 = (o.sz & 0x40) != 0;
    const k: ops.VecXKind = @enumFromInt(o.sz & 0x3f);
    const dst: u8 = o.d;
    const s1: u8 = o.e >> 4;
    switch (k) {
        .fsqrt, .fminmax, .fcvtsi, .fcmp => return emitFpX(e, o, at, k, b),
        .pextr, .pinsr => {
            const lane: u8 = @truncate(o.imm & 0xf);
            const lg: u2 = @truncate(o.imm >> 4);
            if (k == .pextr) {
                e.get(b.lo);
                e.vlane(([4]u32{ cm.S.i8x16_extract_lane_u, 0x19, cm.S.i32x4_extract_lane, cm.S.i64x2_extract_lane })[lg], lane);
                if (lg != 3) e.op(W.i64_ext_u);
                e.set(cm.localGpr(dst));
                return;
            }
            e.get(cm.vloLoc(s1));
            e.get(cm.localGpr(o.e & 0xf));
            if (lg != 3) e.op(W.i32_wrap);
            e.vlane(([4]u32{ cm.S.i8x16_replace_lane, 0x1a, cm.S.i32x4_replace_lane, cm.S.i64x2_replace_lane })[lg], lane);
            e.set(cm.vloLoc(dst));
            storeDst(e, dst, is_vex, false);
            e.x.vec.clearOk(cm.vbit(dst));
            return;
        },
        .psrlw, .psrld, .psrlq, .psraw, .psrad, .psllw, .pslld, .psllq => {
            e.get(b.lo);
            e.vlane(cm.S.i64x2_extract_lane, 0);
            e.set(cm.l_t);
        },
        .pmovx => {
            // 256 bits: one source for both halves, kept before dst changes
            const form: u8 = @truncate(o.imm & 7);
            const z: u32 = if ((o.imm & 8) != 0) 2 else 0;
            e.get(b.lo);
            if (is_256) {
                const pre: usize = switch (form) {
                    1 => 1, // BD: B->W first
                    2 => 2, // BQ: B->W->D
                    4 => 1, // WQ: W->D
                    else => 0,
                };
                const first: usize = if (form <= 2) 0 else if (form <= 4) 1 else 2;
                for (first..first + pre) |st| e.vop(X.extend[st] + z);
                e.set(cm.l_q + 2);
                // the last step alone per half (xHalf with the steps before done)
                const last: usize = first + pre;
                for (0..2) |h| {
                    e.get(cm.l_q + 2);
                    e.vop(X.extend[last] + z + @as(u32, @intCast(h)));
                    e.set(if (h == 0) cm.vloLoc(dst) else cm.vhiLoc(dst));
                }
                e.x.vec.clearOk(cm.vbit(dst));
                return;
            }
            e.set(cm.l_q + 2);
        },
        else => {},
    }
    for (0..(if (is_256) @as(usize, 2) else 1)) |h| {
        xHalf(e, o, k, if (h == 0) cm.vloLoc(s1) else cm.vhiLoc(s1), if (h == 0) b.lo else b.hi, h);
        e.set(if (h == 0) cm.vloLoc(dst) else cm.vhiLoc(dst));
    }
    if (!is_256) storeDst(e, dst, is_vex, false);
    e.x.vec.clearOk(cm.vbit(dst));
}

// ---- vec_x scalar float -------------------------------------------------------

const op_i32_le_u: u8 = 0x4d;
const op_i64_le_u: u8 = 0x58;
const op_f32_lt: u8 = 0x5d;
const op_f32_gt: u8 = 0x5e;

/// PE (MXCSR bit 5) of the cached MXCSR as 0 or 1. A generic call since
/// the load may have set it; the stale clear bit only costs a hand-back.
pub fn peSet(e: *Emit) void {
    e.get(fp_mxcsr);
    e.k32(5);
    e.op(W.i32_shr_u);
    e.k32(1);
    e.op(W.i32_and);
}

/// Lane 0 (f64 or f32 bits) of v128 local `v` into `l`.
fn lane0(e: *Emit, v: u32, l: u32, wide: bool) void {
    e.get(v);
    e.vlane(if (wide) cm.S.i64x2_extract_lane else cm.S.i32x4_extract_lane, 0);
    e.set(l);
}

/// fsqrt, fminmax and fcvtsi: d = s1 with lane 0 the result. The wasm
/// result is the x86 one when MXCSR has default masks and rounding
/// (mxcsrFast) and the guard of each kind holds; otherwise the op hands
/// back before any register changes, and the reference executor sets the
/// flags. On the fast path no MXCSR flag changes:
/// - SQRT: the input is +0, -0 or a positive normal (no IE, DE; the result
///   is normal), and PE is already set or the root is exact.
/// - MIN/MAX: neither input is a NaN (IE, and the second operand returned)
///   or a denormal (DE, DAZ); x86 returns the second operand unless the
///   first is strictly less (greater), which also covers signed zeros.
/// - CVTSI2SS/SD: PE is already set or the integer converts exactly.
/// - CMPSS/SD (predicates 0-7): neither input is a NaN or a denormal, so
///   no flag is raised and the predicate is an ordered comparison.
fn emitFpX(e: *Emit, o: Op, at: At, k: ops.VecXKind, b: Src) void {
    const wide = (o.imm & 1) != 0;
    const is_vex = (o.sz & 0x80) != 0;
    const dst: u8 = o.d;
    const s1: u8 = o.e >> 4;
    const la: u32 = if (wide) cm.l_t else cm.l_w;
    const lb = la + 1;
    const lr = la + 2;
    const reinterpret_f: u8 = if (wide) W.f64_reinterpret else W.f32_reinterpret;
    const reinterpret_i: u8 = if (wide) W.i64_reinterpret else W.i32_reinterpret;
    const lvl: u8 = if (e.x.fp_checked) e.x.fp_level else 0;
    var checked_guard = true;
    switch (k) {
        .fcvtsi => {
            const src = cm.l_t + 3;
            const mag = cm.l_t + 4;
            e.get(cm.localGpr(o.e & 0xf));
            if ((o.imm & 2) == 0) {
                e.op(W.i32_wrap);
                e.op(W.i64_ext_s);
            }
            if (lvl >= 1) {
                e.op(if (wide) W.f64_convert_i64_s else W.f32_convert_i64_s);
                e.op(reinterpret_i);
                e.set(lr);
                checked_guard = false;
            } else {
                e.tee(src);
                e.op(if (wide) W.f64_convert_i64_s else W.f32_convert_i64_s);
                e.op(reinterpret_i);
                e.set(lr);
                mxcsrFast(e);
                peSet(e);
                // exact: the magnitude's odd part fits the significand
                e.k64(0);
                e.get(src);
                e.op(W.i64_sub);
                e.get(src);
                e.get(src);
                e.k64(0);
                e.op(W.i64_lt_s);
                e.op(W.select);
                e.tee(mag);
                e.get(mag);
                e.op(W.i64_ctz);
                e.op(W.i64_shr_u);
                e.k64(if (wide) @as(u64, 1) << 53 else @as(u64, 1) << 24);
                e.op(W.i64_lt_u);
                e.op(W.i32_or);
                e.op(W.i32_and);
            }
        },
        .fsqrt => {
            lane0(e, b.lo, lb, wide);
            e.get(lb);
            e.op(reinterpret_f);
            e.op(if (wide) W.f64_sqrt else W.f32_sqrt);
            e.op(reinterpret_i);
            e.set(lr);
            if (lvl == 2) {
                getFloat(e, lr, wide, false);
                getFloat(e, lr, wide, false);
                e.op(if (wide) W.f64_eq else W.f32_eq);
            } else {
                if (lvl == 0) mxcsrFast(e);
                if (wide) {
                    // a positive normal or a zero
                    e.get(lb);
                    e.k64(@as(u64, 1) << 52);
                    e.op(W.i64_sub);
                    e.k64(@as(u64, 0x7fe) << 52);
                    e.op(W.i64_lt_u);
                    zeroInput64(e, lb);
                    e.op(W.i32_or);
                    if (lvl == 0) e.op(W.i32_and);
                    if (lvl == 0) {
                        peSet(e);
                        // exact: r*r is representable (odd part of r's significand
                        // at most floor(sqrt(2^53 - 1))) and equals the input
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
                        getFloat(e, lr, true, false);
                        getFloat(e, lr, true, false);
                        e.op(W.f64_mul);
                        getFloat(e, lb, true, false);
                        e.op(W.f64_eq);
                        e.op(W.i32_and);
                        e.op(W.i32_or);
                        e.op(W.i32_and);
                    }
                } else {
                    e.get(lb);
                    e.k32(1 << 23);
                    e.op(W.i32_sub);
                    e.k32(0xfe << 23);
                    e.op(op_i32_lt_u);
                    zeroInput32(e, lb);
                    e.op(W.i32_or);
                    if (lvl == 0) e.op(W.i32_and);
                    if (lvl == 0) {
                        peSet(e);
                        // exact: r*r (exact in binary64) equals the input
                        getFloat(e, lr, false, false);
                        e.op(W.f64_promote);
                        getFloat(e, lr, false, false);
                        e.op(W.f64_promote);
                        e.op(W.f64_mul);
                        getFloat(e, lb, false, false);
                        e.op(W.f64_promote);
                        e.op(W.f64_eq);
                        e.op(W.i32_or);
                        e.op(W.i32_and);
                    }
                }
            }
        },
        .fminmax, .fcmp => {
            lane0(e, cm.vloLoc(s1), la, wide);
            lane0(e, b.lo, lb, wide);
            if (k == .fminmax) {
                const is_max = (o.imm & 2) != 0;
                e.get(la);
                e.get(lb);
                getFloat(e, la, wide, false);
                getFloat(e, lb, wide, false);
                e.op(if (wide)
                    (if (is_max) W.f64_gt else W.f64_lt)
                else
                    (if (is_max) op_f32_gt else op_f32_lt));
            } else {
                // no NaN on this path: EQ LT LE UNORD NEQ NLT NLE ORD (VEX's
                // 8-15 and 16-31 then equal 0-7: NGE is LT, NGT LE, FALSE
                // UNORD, GE NLT, GT NLE, TRUE ORD; the signalling ones differ
                // on NaN only)
                const pred: u8 = @truncate((o.imm >> 4) & 7);
                if (wide) e.k64(std.math.maxInt(u64)) else e.k32(-1);
                if (wide) e.k64(0) else e.k32(0);
                switch (pred) {
                    3 => e.k32(0),
                    7 => e.k32(1),
                    else => {
                        getFloat(e, la, wide, false);
                        getFloat(e, lb, wide, false);
                        const cmp: [3]u8 = if (wide) .{ W.f64_eq, W.f64_lt, W.f64_le } else .{ W.f32_eq, op_f32_lt, W.f32_le };
                        e.op(cmp[pred & 3]);
                        if (pred >= 4) e.op(W.i32_eqz);
                    },
                }
            }
            e.op(W.select);
            e.set(lr);
            mxcsrFast(e);
            for ([_]u32{ la, lb }) |l| {
                // not denormal: (x << 1) - 1 >= 2^53 - 1 (2^24 - 1)
                e.get(l);
                if (wide) e.k64(1) else e.k32(1);
                e.op(if (wide) W.i64_shl else W.i32_shl);
                if (wide) e.k64(1) else e.k32(1);
                e.op(if (wide) W.i64_sub else op_i32_sub);
                if (wide) e.k64((@as(u64, 1) << 53) - 1) else e.k32((1 << 24) - 1);
                e.op(if (wide) op_i64_ge_u else op_i32_ge_u);
                e.op(W.i32_and);
                // not a NaN: (x << 1) <= infinity << 1
                e.get(l);
                if (wide) e.k64(1) else e.k32(1);
                e.op(if (wide) W.i64_shl else W.i32_shl);
                if (wide) e.k64(@as(u64, 0x7ff) << 53) else e.k32(@bitCast(@as(u32, 0xff) << 24));
                e.op(if (wide) op_i64_le_u else op_i32_le_u);
                e.op(W.i32_and);
            }
        },
        else => unreachable,
    }
    if (checked_guard) {
        e.op(W.i32_eqz);
        e.open(W.@"if", W.void_t);
        e.handBack(at.k, at.pc);
        e.close();
    }
    e.get(cm.vloLoc(s1));
    e.get(lr);
    e.vlane(if (wide) cm.S.i64x2_replace_lane else cm.S.i32x4_replace_lane, 0);
    e.set(cm.vloLoc(dst));
    storeDst(e, dst, is_vex, false);
    if (k == .fcvtsi or (k == .fsqrt and lvl < 2)) {
        e.x.vec.setScalarOk(dst, s1, wide, is_vex);
    } else {
        e.x.vec.clearOk(cm.vbit(dst));
    }
}

// ---- generic calls of vector instructions ---------------------------------

/// What a generic call of SSE/AVX instruction `insn` may touch, for the
/// instructions that read and write only the vector registers their
/// encoding names (ModR/M reg and r/m, VEX.vvvv, an is4 register, xmm0
/// implicitly) and memory: no GPR but the address registers, no flags, no
/// segment or MXCSR control (the sticky MXCSR flags they set leave the
/// cached control check valid; jit.mxcsrFast). Null for everything else
/// (all state): GPR, flag or MXCSR-control writers, gathers, PCMPxSTRx,
/// VZEROUPPER/VZEROALL, MMX.
pub fn genericEffects(insn: d.Insn) ?jit.Effects {
    if (!insn.has_modrm or insn.p_lock) return null;
    const vex = insn.is_vex;
    const one = !insn.p_f2 and !insn.p_f3;
    // Opcodes with an MMX form (pp 0) need VEX or exactly 66 (F3 for
    // MOVDQU); the others have no MMX form and any mandatory prefix.
    const no_mmx = vex or (insn.p_66 and one);
    const sse = vex or insn.p_66 or insn.p_f2 or insn.p_f3;
    const ok = switch (insn.map) {
        .of => switch (insn.op) {
            0x10...0x17, 0x28, 0x29, 0x2b, 0x51...0x5f, 0xc2, 0xc6 => true,
            0x6f, 0x7f => no_mmx or (insn.p_f3 and !insn.p_f2),
            0x60...0x6d, 0x71...0x76, 0xd1...0xd5, 0xd8...0xdf, 0xe0...0xe5, 0xe7...0xef, 0xf1...0xf6, 0xf8...0xfe => no_mmx,
            0x70, 0x7c, 0x7d, 0xd0, 0xe6 => sse,
            0xd6 => no_mmx,
            0xf0 => insn.p_f2 or (vex and insn.vex_pp == 3),
            else => false,
        },
        .of38 => switch (insn.op) {
            0x00...0x0b, 0x1c...0x1e => no_mmx,
            0x0c, 0x0d, 0x10, 0x13...0x16, 0x18...0x1a, 0x20...0x25, 0x28...0x2f, 0x30...0x41, 0x45...0x47, 0x58...0x5a, 0x78, 0x79, 0x8c, 0x8e, 0x96...0x9f, 0xa6...0xaf, 0xb6...0xbf, 0xdb...0xdf => (vex and insn.vex_pp == 1) or (!vex and insn.p_66 and one),
            0xc8...0xcd => !vex and !insn.p_66 and one,
            else => false,
        },
        .of3a => switch (insn.op) {
            0x0f => no_mmx,
            0x00...0x02, 0x04...0x06, 0x08...0x0e, 0x18, 0x19, 0x1d, 0x21, 0x38, 0x39, 0x40...0x42, 0x44, 0x46, 0x4a...0x4c, 0xdf => (vex and insn.vex_pp == 1) or (!vex and insn.p_66 and one),
            0xcc => !vex and !insn.p_66 and one,
            else => false,
        },
        else => false,
    };
    if (!ok) return null;
    var vw: u16 = cm.vbit(insn.regField());
    if (insn.isReg()) vw |= cm.vbit(insn.rmField());
    if (insn.is_vex) vw |= cm.vbit(insn.vex_vvvv);
    var vr = vw | cm.vbit(0);
    if (insn.is_vex and insn.map == .of3a and insn.op >= 0x4a and insn.op <= 0x4c) vr |= cm.vbit(@truncate(insn.imm >> 4));
    return .{
        .gr = jit.addressRegs(insn),
        .gw = 0,
        .vr = vr,
        .vw = vw,
        .fr = false,
        .fw = false,
        .other = false,
    };
}

// ---- FMA -----------------------------------------------------------------

/// FMA3: inline via Wasm Relaxed SIMD (f32x4/f64x2 relaxed_madd / nmadd)
/// when the host guarantees fused single-rounding (`jc.fma_ok`), and
/// opexec.jitFma for special inputs, edge-binade or non-trivial-zero results
/// and while PE is clear. Without `jc.fma_ok`, always opexec.jitFma. Hands
/// back where it would be called when `!e.table`.
fn emitFma(e: *Emit, o: Op, at: At) void {
    if (jc.fma_ok) return vecf.emitFma(e, o, at);
    if (!e.table) return e.handBack(at.k, at.pc);
    const is_mem = (o.aux & 0x80) != 0;
    if (is_mem) {
        const address = ops.immediateMemAddress(o, jit.branch.stripKey(at.pc) +% o.len, e.x.is_compat);
        const off = jit.mem.vecOperand(e, address, at, ops.fmaBytes(o), 0);
        if (e.mem32) e.op(W.i64_ext_u);
        if (off != 0) {
            e.k64(off);
            e.op(W.i64_add);
        }
        e.set(cm.l_mem);
    }
    callFma(e, o, at);
    invalidateMxcsr(e);
}

/// Run FMA op o by opexec.jitFma, a memory operand at host address l_mem:
/// the registers it reads stored before, the destination loaded after. It
/// may set sticky MXCSR flags.
pub fn callFma(e: *Emit, o: Op, at: At) void {
    const vvvv: u8 = @truncate((o.imm >> 32) & 0xf);
    const is_mem = (o.aux & 0x80) != 0;
    const rm: u8 = o.e & 0xf;
    cm.storeV(e, o.d);
    if (vvvv != o.d) cm.storeV(e, vvvv);
    if (!is_mem and rm != o.d and rm != vvvv) cm.storeV(e, rm);
    e.get(jc.l_x);
    e.get(jc.l_cpu);
    const meta: u64 = @as(u64, o.d) | (@as(u64, if (is_mem) 0 else rm) << 4) | (@as(u64, vvvv) << 8) | (((o.imm >> 40) & 0xff) << 16) | (((o.imm >> 48) & 3) << 24) | (@as(u64, @intFromBool(is_mem)) << 26);
    e.k64(meta);
    if (is_mem) e.get(cm.l_mem) else e.k64(0);
    e.callTable(@intFromPtr(&opexec.jitFma));
    e.op(W.i64_eqz);
    e.op(W.i32_eqz);
    e.open(W.@"if", W.void_t);
    e.handBack(at.k, at.pc);
    e.close();
    cm.loadV(e, o.d);
}
