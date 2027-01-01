// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
const std = @import("std");
const ops = @import("../ops.zig");
const state = @import("../state.zig");
const jc = @import("../../emu/jitcore.zig");
const jit = @import("emit.zig");
const Use = jit.Use;
const Emit = jit.Emit;
const W = jc.W;

/// i32 locals, before the i64 ones: on a memory32 kernel the low half of
/// `x` (set by the prologue) and the core's entry offset (jitcore.zig).
pub const l_a32: u32 = 4;
pub const n_a32 = 2;
pub const l_x32: u32 = l_a32;
pub const l_e32: u32 = l_a32 + 1;

pub const l_npc: u32 = l_a32 + n_a32;
pub const l_code: u32 = l_npc + 1;
pub const l_va: u32 = l_npc + 2;
pub const l_e: u32 = l_npc + 3;
pub const l_region: u32 = l_npc + 4;
pub const l_rflags: u32 = l_region + jc.n_region_locals;
pub const l_t: u32 = l_rflags + 1;
pub const n_t = 8;
pub const l_alu: u32 = l_t + n_t;
pub const n_alu = 5;
pub const l_flag_kind: u32 = l_alu + n_alu;
pub const l_flag_lhs: u32 = l_flag_kind + 1;
pub const l_flag_rhs: u32 = l_flag_lhs + 1;
pub const l_flag_res: u32 = l_flag_rhs + 1;
pub const l_mem: u32 = l_flag_res + 1;
pub const n_mem = 4;
pub const l_xbase: u32 = l_mem + n_mem;
pub const l_fsbase: u32 = l_xbase + 16;
pub const l_u: u32 = l_fsbase + 1;
pub const n_u = 8;
/// Host addresses of coalesced TLB checks (mem.zig, planMember).
pub const l_tlb: u32 = l_u + n_u;
pub const n_tlb = 5;
/// Host addresses of loop-invariant TLB checks (mem.zig, beginRegion and
/// loopPreheader).
pub const l_hoist: u32 = l_tlb + n_tlb;
pub const n_hoist = 6;
/// Page-window addends of a self-loop (`ivPlan`), passes left in the
/// window, and the deferred fill request (`fillExit`).
pub const l_iv: u32 = l_hoist + n_hoist;
pub const n_iv = 6;
pub const l_iv_cnt: u32 = l_iv + n_iv;
pub const l_fill: u32 = l_iv_cnt + 1;
pub const l_fill_va: u32 = l_fill + 1;
pub const l_vlo_base: u32 = l_fill_va + 1;
pub const l_vhi_base: u32 = l_vlo_base + 16;
pub const n_locals: u32 = l_vlo_base;
pub const l_q: u32 = l_vhi_base + 16;
pub const n_q = 8;
/// Preloaded v128 constants for FP level 1 (0, 2*minNormal f32x4, +Inf f32x4).
pub const l_fpk: u32 = l_q + n_q;
pub const n_fpk = 3;
pub const l_w: u32 = l_fpk + n_fpk;
pub const n_w = 8;
pub const l_mxcsr: u32 = l_w + n_w;
pub const n_locals_simd: u32 = l_mxcsr + 1;

comptime {
    std.debug.assert(l_a32 == jc.l_jl + 1);
    std.debug.assert(l_t + n_t == l_alu and l_alu + n_alu == l_flag_kind and l_flag_res + 1 == l_mem and l_mem + n_mem == l_xbase);
    std.debug.assert(l_xbase + 16 == l_fsbase and l_fsbase + 1 == l_u);
}

pub const rip_off: u64 = @offsetOf(state.Regs, "rip");
pub const rflags_off: u64 = @offsetOf(state.Regs, "rflags");
pub const fsbase_off: u64 = @offsetOf(state.Regs, "fs_base");
pub const ymm_off: u64 = @offsetOf(state.Regs, "ymm");

pub inline fn gprOff(r: u8) u64 {
    return @as(u64, r) * 8;
}

pub inline fn vloOff(n: u8) u64 {
    return ymm_off + @as(u64, n) * 32;
}

pub inline fn vhiOff(n: u8) u64 {
    return ymm_off + @as(u64, n) * 32 + 16;
}

pub inline fn localGpr(r: u8) u32 {
    return l_xbase + r;
}

pub inline fn vloLoc(n: u8) u32 {
    return l_vlo_base + n;
}

pub inline fn vhiLoc(n: u8) u32 {
    return l_vhi_base + n;
}

pub inline fn xbit(r: u8) u16 {
    return @as(u16, 1) << @intCast(r & 15);
}

pub inline fn gprCodeBit(code: u8) u16 {
    if (code >= 16) return @as(u16, 1) << @intCast(code - 16);
    return @as(u16, 1) << @intCast(code & 15);
}

pub inline fn vbit(n: u8) u16 {
    return @as(u16, 1) << @intCast(n & 15);
}

pub fn getGprCode(e: *Emit, code: u8) void {
    if (code >= 16) {
        e.get(localGpr(code - 16));
        e.k64(8);
        e.op(W.i64_shr_u);
        e.k64(0xff);
        e.op(W.i64_and);
    } else {
        e.get(localGpr(code));
    }
}

pub fn setGprSized(e: *Emit, r: u8, size: u8) void {
    if (size == 8) return setGpr8Code(e, r, l_t + 6);
    if (size == 16) {
        e.k64(0xffff);
        e.op(W.i64_and);
        e.get(localGpr(r));
        e.k64(~@as(u64, 0xffff));
        e.op(W.i64_and);
        e.op(W.i64_or);
        e.set(localGpr(r));
        return;
    }
    if (size == 32) {
        e.op(W.i32_wrap);
        e.op(W.i64_ext_u);
    }
    e.set(localGpr(r));
}

pub fn setGpr8Code(e: *Emit, code: u8, scratch: u32) void {
    e.k64(0xff);
    e.op(W.i64_and);
    if (code >= 16) {
        e.k64(8);
        e.op(W.i64_shl);
        e.set(scratch);
        const r = code - 16;
        e.get(localGpr(r));
        e.k64(~@as(u64, 0xff00));
        e.op(W.i64_and);
        e.get(scratch);
        e.op(W.i64_or);
        e.set(localGpr(r));
    } else {
        e.set(scratch);
        e.get(localGpr(code));
        e.k64(~@as(u64, 0xff));
        e.op(W.i64_and);
        e.get(scratch);
        e.op(W.i64_or);
        e.set(localGpr(code));
    }
}

pub fn k128(e: *Emit, lo: u64, hi: u64) void {
    e.vop(S.v128_const);
    for (0..8) |i| e.op(@truncate(lo >> @intCast(i * 8)));
    for (0..8) |i| e.op(@truncate(hi >> @intCast(i * 8)));
}

/// The memory operand `x` (struct kw_x64_regs).
pub fn xAddr(e: *Emit) void {
    if (e.mem32) {
        e.get(l_x32);
    } else {
        e.get(jc.l_x);
        e.addr();
    }
}

pub fn loadV(e: *Emit, n: u8) void {
    xAddr(e);
    e.vop(S.v128_load);
    e.uleb(4);
    e.uleb(vloOff(n));
    e.set(vloLoc(n));

    xAddr(e);
    e.vop(S.v128_load);
    e.uleb(4);
    e.uleb(vhiOff(n));
    e.set(vhiLoc(n));
}

pub fn storeV(e: *Emit, n: u8) void {
    xAddr(e);
    e.get(vloLoc(n));
    e.vop(S.v128_store);
    e.uleb(4);
    e.uleb(vloOff(n));

    xAddr(e);
    e.get(vhiLoc(n));
    e.vop(S.v128_store);
    e.uleb(4);
    e.uleb(vhiOff(n));
}

pub const S = struct {
    pub const v128_load = 0x00;
    pub const v128_load8_splat = 0x07;
    pub const v128_load16_splat = 0x08;
    pub const v128_load32_splat = 0x09;
    pub const v128_load64_splat = 0x0a;
    pub const v128_store = 0x0b;
    pub const v128_const = 0x0c;
    pub const i8x16_shuffle = 0x0d;
    pub const i8x16_swizzle = 0x0e;
    pub const i8x16_splat = 0x0f;
    pub const i16x8_splat = 0x10;
    pub const i32x4_splat = 0x11;
    pub const i64x2_splat = 0x12;
    pub const i8x16_extract_lane_u = 0x16;
    pub const i8x16_replace_lane = 0x17;
    pub const i32x4_extract_lane = 0x1b;
    pub const i32x4_replace_lane = 0x1c;
    pub const i64x2_extract_lane = 0x1d;
    pub const i64x2_replace_lane = 0x1e;
    pub const i8x16_eq = 0x23;
    pub const i8x16_gt_s = 0x27;
    pub const i16x8_eq = 0x2d;
    pub const i16x8_gt_s = 0x31;
    pub const i32x4_eq = 0x37;
    pub const i32x4_gt_s = 0x3b;
    pub const v128_not = 0x4d;
    pub const v128_and = 0x4e;
    pub const v128_andnot = 0x4f;
    pub const v128_or = 0x50;
    pub const v128_xor = 0x51;
    pub const v128_bitselect = 0x52;
    pub const v128_load32_lane = 0x56;
    pub const v128_load32_zero = 0x5c;
    pub const i8x16_bitmask = 0x64;
    pub const i8x16_shl = 0x6b;
    pub const i8x16_shr_s = 0x6c;
    pub const i8x16_shr_u = 0x6d;
    pub const i8x16_add = 0x6e;
    pub const i8x16_add_sat_s = 0x6f;
    pub const i8x16_add_sat_u = 0x70;
    pub const i8x16_sub = 0x71;
    pub const i8x16_sub_sat_s = 0x72;
    pub const i8x16_sub_sat_u = 0x73;
    pub const i8x16_min_s = 0x76;
    pub const i8x16_min_u = 0x77;
    pub const i8x16_max_s = 0x78;
    pub const i8x16_max_u = 0x79;
    pub const i16x8_shl = 0x8b;
    pub const i16x8_shr_s = 0x8c;
    pub const i16x8_shr_u = 0x8d;
    pub const i16x8_add = 0x8e;
    pub const i16x8_add_sat_s = 0x8f;
    pub const i16x8_add_sat_u = 0x90;
    pub const i16x8_sub = 0x91;
    pub const i16x8_sub_sat_s = 0x92;
    pub const i16x8_sub_sat_u = 0x93;
    pub const i16x8_min_s = 0x96;
    pub const i16x8_max_s = 0x98;
    pub const i32x4_bitmask = 0xa4;
    pub const i32x4_shl = 0xab;
    pub const i32x4_shr_s = 0xac;
    pub const i32x4_shr_u = 0xad;
    pub const i32x4_add = 0xae;
    pub const i32x4_sub = 0xb1;
    pub const i32x4_mul = 0xb5;
    pub const i32x4_min_s = 0xb6;
    pub const i32x4_min_u = 0xb7;
    pub const i32x4_max_s = 0xb8;
    pub const i32x4_max_u = 0xb9;
    pub const i32x4_dot_i16x8_s = 0xba;
    pub const i64x2_shl = 0xcb;
    pub const i64x2_shr_u = 0xcd;
    pub const i64x2_add = 0xce;
    pub const i64x2_sub = 0xd1;
    pub const i64x2_eq = 0xd6;
    pub const i64x2_gt_s = 0xd9;
    pub const i64x2_extmul_low_i32x4_u = 0xde;
};
