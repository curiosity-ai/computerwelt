// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa
//
// MMX ops (ops.MmxKind) in compiled code, on 64-bit integers: no host SIMD
// needed. The ops SWAR does badly (saturating, multiplying, comparing,
// packing ops; execIntAluVec's rows) use v128 with host SIMD and else call
// opexec.jitMmxAlu, the reference's own code. The MMX registers are the x87 significands, which compiled code
// never keeps in locals: each op reads and writes the CPU state in memory,
// so MMX, x87 and generic ops interleave in any order. As the reference
// (sse_avx.zig execMmx, x87.setMm): a written register's exponent becomes
// 0xFFFF, and every op but EMMS makes all tags valid and TOS 0; EMMS
// empties the tags. A memory operand's checks come first: a failed one
// hands back before anything changes.
const std = @import("std");
const ops = @import("../ops.zig");
const state = @import("../state.zig");
const jc = @import("../../emu/jitcore.zig");
const jit = @import("emit.zig");
const opexec = @import("../opexec.zig");
const cm = @import("common.zig");
const Op = ops.Op;
const MmxKind = ops.MmxKind;
const Use = jit.Use;
const Emit = jit.Emit;
const At = jit.At;
const W = jc.W;

const st_off: u64 = @offsetOf(state.Regs, "st");
const sw_off: u64 = @offsetOf(state.Regs, "fpu_sw");
const tw_off: u64 = @offsetOf(state.Regs, "fpu_tw");

comptime {
    std.debug.assert(@sizeOf(state.StReg) == 16 and @offsetOf(state.StReg, "sig") == 0 and @offsetOf(state.StReg, "exp") == 8);
}

inline fn sigOff(n: u8) u64 {
    return st_off + @as(u64, n & 7) * 16;
}

const lo32: u64 = 0xffff_ffff;
const hi32: u64 = 0xffff_ffff_0000_0000;

const l_a = cm.l_t;
const l_b = cm.l_t + 1;

fn isGpr(k: MmxKind) bool {
    return k == .movd_in or k == .movq_in or k == .movd_out or k == .movq_out;
}

pub fn usage(o: Op) Use {
    const k = ops.mmxKind(o);
    // A memory operand may hand back, which needs the flags.
    if (ops.mmxIsMem(o)) return jit.mem.memAddrUse(o).with(.{ .flags_read = true });
    return switch (k) {
        .movd_in, .movq_in, .pinsrw => .{ .read = cm.xbit(o.e) },
        .movd_out, .movq_out => .{ .write = cm.xbit(o.e) },
        .pmovmskb, .pextrw => .{ .write = cm.xbit(o.d) },
        else => .{},
    };
}

fn base(e: *Emit) void {
    cm.xAddr(e);
}

fn loadMm(e: *Emit, n: u8) void {
    base(e);
    e.mem(W.i64_load, 3, sigOff(n));
}

/// MMX register n = local `l` (sig, and exponent 0xFFFF).
fn writeMm(e: *Emit, n: u8, l: u32) void {
    base(e);
    e.get(l);
    e.mem(W.i64_store, 3, sigOff(n));
    base(e);
    e.k64(0xffff);
    e.mem(W.i64_store16, 1, sigOff(n) + 8);
}

/// Tags all valid, TOS 0.
fn enterMmx(e: *Emit) void {
    base(e);
    e.k64(0);
    e.mem(W.i64_store16, 1, tw_off);
    base(e);
    base(e);
    e.mem(W.i64_load16_u, 1, sw_off);
    e.k64(0xffff & ~@as(u64, 0x3800));
    e.op(W.i64_and);
    e.mem(W.i64_store16, 1, sw_off);
}

/// The 64-bit source operand (r/m) into `l`.
fn source(e: *Emit, o: Op, at: At, l: u32) void {
    if (ops.mmxIsMem(o)) {
        jit.mem.loadScalar(e, o, at, ops.mmxMemBytes(o));
    } else {
        loadMm(e, o.e);
    }
    e.set(l);
}

fn laneMask32(left: bool, n: u8) u64 {
    const m: u64 = if (left) (lo32 << @intCast(n)) & lo32 else lo32 >> @intCast(n);
    return m * 0x1_0000_0001;
}

fn laneMask16(left: bool, n: u8) u64 {
    const m: u64 = if (left) (@as(u64, 0xffff) << @intCast(n)) & 0xffff else @as(u64, 0xffff) >> @intCast(n);
    return m * 0x0001_0001_0001_0001;
}

/// The top bit of each lane of `bytes` bytes.
fn topBits(bytes: u8) u64 {
    return if (bytes == 1) 0x8080_8080_8080_8080 else 0x8000_8000_8000_8000;
}

pub fn emit(e: *Emit, o: Op, at: At) void {
    const k = ops.mmxKind(o);
    const mem = ops.mmxIsMem(o);
    if (@intFromEnum(k) > @intFromEnum(MmxKind.emms) and !e.simd and !e.table) switch (k) {
        .pshufw, .pmovmskb, .pextrw, .pinsrw, .movntq => {},
        // needs jitMmxAlu
        else => return e.handBack(at.k, at.pc),
    };
    switch (k) {
        .emms => {
            base(e);
            e.k64(0xffff);
            e.mem(W.i64_store16, 1, tw_off);
            return;
        },
        .movd_in, .movq_in => {
            if (mem) {
                jit.mem.loadScalar(e, o, at, ops.mmxMemBytes(o));
            } else {
                e.get(cm.localGpr(o.e));
                if (k == .movd_in) {
                    e.k64(lo32);
                    e.op(W.i64_and);
                }
            }
            e.set(l_a);
            writeMm(e, o.d, l_a);
        },
        .movd_out, .movq_out => {
            const wide = k == .movq_out;
            if (mem) {
                const off = jit.mem.storeOperand(e, o, at, if (wide) 8 else 4);
                loadMm(e, o.d);
                e.mem(if (wide) W.i64_store else W.i64_store32, 0, off);
            } else {
                loadMm(e, o.d);
                if (!wide) {
                    e.k64(lo32);
                    e.op(W.i64_and);
                }
                e.set(cm.localGpr(o.e));
            }
        },
        .mov_load => {
            source(e, o, at, l_a);
            writeMm(e, o.d, l_a);
        },
        .pshufw => {
            e.k64(0);
            for (0..4) |i| {
                const sel: u6 = @intCast((o.aux >> @intCast(i * 2)) & 3);
                loadMm(e, o.e);
                if (sel != 0) {
                    e.k64(@as(u64, sel) * 16);
                    e.op(W.i64_shr_u);
                }
                e.k64(0xffff);
                e.op(W.i64_and);
                if (i != 0) {
                    e.k64(i * 16);
                    e.op(W.i64_shl);
                }
                e.op(W.i64_or);
            }
            e.set(l_a);
            writeMm(e, o.d, l_a);
        },
        .pmovmskb => {
            loadMm(e, o.e);
            e.k64(7);
            e.op(W.i64_shr_u);
            e.k64(0x0101_0101_0101_0101);
            e.op(W.i64_and);
            e.k64(0x0102_0408_1020_4080);
            e.op(W.i64_mul);
            e.k64(56);
            e.op(W.i64_shr_u);
            e.set(cm.localGpr(o.d));
        },
        .pextrw => {
            loadMm(e, o.e);
            if (o.aux & 3 != 0) {
                e.k64(@as(u64, o.aux & 3) * 16);
                e.op(W.i64_shr_u);
            }
            e.k64(0xffff);
            e.op(W.i64_and);
            e.set(cm.localGpr(o.d));
        },
        .pinsrw => {
            const sh: u6 = @intCast(@as(u64, o.aux & 3) * 16);
            loadMm(e, o.d);
            e.k64(~(@as(u64, 0xffff) << sh));
            e.op(W.i64_and);
            e.get(cm.localGpr(o.e));
            e.k64(0xffff);
            e.op(W.i64_and);
            if (sh != 0) {
                e.k64(sh);
                e.op(W.i64_shl);
            }
            e.op(W.i64_or);
            e.set(l_a);
            writeMm(e, o.d, l_a);
        },
        .psraw_i, .psrad_i => {
            const word = k == .psraw_i;
            const n: u64 = @min(o.aux, @as(u64, if (word) 15 else 31));
            loadMm(e, o.e);
            e.set(l_a);
            if (e.simd) {
                splat(e, l_a);
                e.k32(@intCast(n));
                e.vop(if (word) cm.S.i16x8_shr_s else cm.S.i32x4_shr_s);
                lane0(e);
            } else {
                e.get(l_a);
                e.k64(n);
                e.k64(if (word) 0xe1 else 0xe2);
                e.k64(0);
                e.callTable(@intFromPtr(&opexec.jitMmxAlu));
            }
            e.set(l_a);
            writeMm(e, o.e, l_a);
        },
        .movntq => {
            const off = jit.mem.storeOperand(e, o, at, 8);
            loadMm(e, o.d);
            e.mem(W.i64_store, 0, off);
        },
        .mov_store => {
            if (mem) {
                const off = jit.mem.storeOperand(e, o, at, 8);
                loadMm(e, o.d);
                e.mem(W.i64_store, 0, off);
            } else {
                loadMm(e, o.d);
                e.set(l_a);
                writeMm(e, o.e, l_a);
            }
        },
        .psllq_i, .psrlq_i, .pslld_i, .psrld_i, .psllw_i, .psrlw_i => {
            const n = o.aux;
            const left = k == .psllq_i or k == .pslld_i or k == .psllw_i;
            const bits: u8 = switch (k) {
                .psllq_i, .psrlq_i => 64,
                .pslld_i, .psrld_i => 32,
                else => 16,
            };
            if (n >= bits) {
                e.k64(0);
            } else {
                loadMm(e, o.e);
                if (n != 0) {
                    e.k64(n);
                    e.op(if (left) W.i64_shl else W.i64_shr_u);
                    if (bits != 64) {
                        e.k64(if (bits == 32) laneMask32(left, n) else laneMask16(left, n));
                        e.op(W.i64_and);
                    }
                }
            }
            e.set(l_a);
            writeMm(e, o.e, l_a);
        },
        else => {
            source(e, o, at, l_b);
            loadMm(e, o.d);
            e.set(l_a);
            switch (k) {
                .paddq, .psubq => {
                    e.get(l_a);
                    e.get(l_b);
                    e.op(if (k == .paddq) W.i64_add else W.i64_sub);
                },
                .pmuludq => {
                    e.get(l_a);
                    e.k64(lo32);
                    e.op(W.i64_and);
                    e.get(l_b);
                    e.k64(lo32);
                    e.op(W.i64_and);
                    e.op(W.i64_mul);
                },
                .pand, .por, .pxor => {
                    e.get(l_a);
                    e.get(l_b);
                    e.op(switch (k) {
                        .pand => W.i64_and,
                        .por => W.i64_or,
                        else => W.i64_xor,
                    });
                },
                .pandn => {
                    e.get(l_a);
                    e.k64(~@as(u64, 0));
                    e.op(W.i64_xor);
                    e.get(l_b);
                    e.op(W.i64_and);
                },
                .psllq, .psrlq => {
                    // A count of 64 or more clears the register.
                    e.get(l_a);
                    e.get(l_b);
                    e.op(if (k == .psllq) W.i64_shl else W.i64_shr_u);
                    e.k64(0);
                    e.get(l_b);
                    e.k64(64);
                    e.op(W.i64_lt_u);
                    e.op(W.select);
                },
                .paddd, .psubd => {
                    // The high lanes' sum alone, the low lane's from the
                    // full sum (its carry or borrow dropped).
                    const wop: u8 = if (k == .paddd) W.i64_add else W.i64_sub;
                    e.get(l_a);
                    e.k64(hi32);
                    e.op(W.i64_and);
                    e.get(l_b);
                    e.k64(hi32);
                    e.op(W.i64_and);
                    e.op(wop);
                    e.get(l_a);
                    e.get(l_b);
                    e.op(wop);
                    e.k64(lo32);
                    e.op(W.i64_and);
                    e.op(W.i64_or);
                },
                .paddb, .paddw => {
                    // SWAR: the low bits' sums, then each lane's top bit.
                    const h = topBits(if (k == .paddb) 1 else 2);
                    e.get(l_a);
                    e.k64(~h);
                    e.op(W.i64_and);
                    e.get(l_b);
                    e.k64(~h);
                    e.op(W.i64_and);
                    e.op(W.i64_add);
                    e.get(l_a);
                    e.get(l_b);
                    e.op(W.i64_xor);
                    e.k64(h);
                    e.op(W.i64_and);
                    e.op(W.i64_xor);
                },
                .psubb, .psubw => {
                    // SWAR: ((a | H) - (b & ~H)) ^ ((a ^ ~b) & H).
                    const h = topBits(if (k == .psubb) 1 else 2);
                    e.get(l_a);
                    e.k64(h);
                    e.op(W.i64_or);
                    e.get(l_b);
                    e.k64(~h);
                    e.op(W.i64_and);
                    e.op(W.i64_sub);
                    e.get(l_a);
                    e.get(l_b);
                    e.op(W.i64_xor);
                    e.k64(h);
                    e.op(W.i64_xor);
                    e.k64(h);
                    e.op(W.i64_and);
                    e.op(W.i64_xor);
                },
                .punpckldq => {
                    e.get(l_a);
                    e.k64(lo32);
                    e.op(W.i64_and);
                    e.get(l_b);
                    e.k64(32);
                    e.op(W.i64_shl);
                    e.op(W.i64_or);
                },
                .punpckhdq => {
                    e.get(l_a);
                    e.k64(32);
                    e.op(W.i64_shr_u);
                    e.get(l_b);
                    e.k64(hi32);
                    e.op(W.i64_and);
                    e.op(W.i64_or);
                },
                else => if (e.simd) simdAlu(e, k) else {
                    e.get(l_a);
                    e.get(l_b);
                    e.k64(ops.mmxAluOpcode(k).?);
                    e.k64(0);
                    e.callTable(@intFromPtr(&opexec.jitMmxAlu));
                },
            }
            e.set(l_a);
            writeMm(e, o.d, l_a);
        },
    }
    enterMmx(e);
}

// SIMD opcodes cm.S does not name
const i8x16_narrow_i16x8_s = 0x65;
const i8x16_narrow_i16x8_u = 0x66;
const i16x8_narrow_i32x4_s = 0x85;
const i8x16_avgr_u = 0x7b;
const i16x8_avgr_u = 0x9b;
const i16x8_extadd_pairwise_i8x16_u = 0x7d;
const i32x4_extadd_pairwise_i16x8_u = 0x7f;
const i16x8_mul = 0x95;
const i32x4_extmul_low_i16x8_s = 0xbc;
const i32x4_extmul_low_i16x8_u = 0xbe;
const i64x2_add = 0xce;

/// The i64 in `l` in both lanes of a v128.
fn splat(e: *Emit, l: u32) void {
    e.get(l);
    e.vop(cm.S.i64x2_splat);
}

fn lane0(e: *Emit) void {
    e.vop(cm.S.i64x2_extract_lane);
    e.op(0);
}

/// v128 lane 0 l_a, lane 1 l_b: packs narrow it as one source.
fn pair(e: *Emit) void {
    splat(e, l_a);
    e.get(l_b);
    e.vop(cm.S.i64x2_replace_lane);
    e.op(1);
}

/// The 64-bit result of two-operand op `k` of l_a and l_b, on host SIMD.
fn simdAlu(e: *Emit, k: MmxKind) void {
    const S = cm.S;
    const lanewise: ?u32 = switch (k) {
        .pcmpgtb => S.i8x16_gt_s,
        .pcmpgtw => S.i16x8_gt_s,
        .pcmpgtd => S.i32x4_gt_s,
        .pcmpeqb => S.i8x16_eq,
        .pcmpeqw => S.i16x8_eq,
        .pcmpeqd => S.i32x4_eq,
        .pmullw => i16x8_mul,
        .psubusb => S.i8x16_sub_sat_u,
        .psubusw => S.i16x8_sub_sat_u,
        .psubsb => S.i8x16_sub_sat_s,
        .psubsw => S.i16x8_sub_sat_s,
        .paddusb => S.i8x16_add_sat_u,
        .paddusw => S.i16x8_add_sat_u,
        .paddsb => S.i8x16_add_sat_s,
        .paddsw => S.i16x8_add_sat_s,
        .pminub => S.i8x16_min_u,
        .pmaxub => S.i8x16_max_u,
        .pminsw => S.i16x8_min_s,
        .pmaxsw => S.i16x8_max_s,
        .pavgb => i8x16_avgr_u,
        .pavgw => i16x8_avgr_u,
        // the four products' 32-bit pair sums: lanes 0 and 1
        .pmaddwd => S.i32x4_dot_i16x8_s,
        else => null,
    };
    if (lanewise) |v| {
        splat(e, l_a);
        splat(e, l_b);
        e.vop(v);
        return lane0(e);
    }
    switch (k) {
        .punpcklbw, .punpckhbw, .punpcklwd, .punpckhwd => {
            // bytes of a (0-7) and b (16-23) interleaved
            const from: u8 = if (k == .punpckhbw or k == .punpckhwd) 4 else 0;
            const wide = k == .punpcklwd or k == .punpckhwd;
            var perm: [16]u8 = undefined;
            for (0..8) |i| {
                const unit: u8 = if (wide) 2 else 1;
                const n: u8 = @intCast(i);
                const pairs = n / (2 * unit);
                const which = (n / unit) & 1;
                perm[i] = from + pairs * unit + n % unit + which * 16;
                perm[i + 8] = perm[i];
            }
            splat(e, l_a);
            splat(e, l_b);
            e.vop(S.i8x16_shuffle);
            e.ops(&perm);
            lane0(e);
        },
        .packsswb, .packuswb, .packssdw => {
            pair(e);
            cm.k128(e, 0, 0);
            e.vop(switch (k) {
                .packsswb => i8x16_narrow_i16x8_s,
                .packuswb => i8x16_narrow_i16x8_u,
                else => i16x8_narrow_i32x4_s,
            });
            lane0(e);
        },
        .pmulhw, .pmulhuw => {
            splat(e, l_a);
            splat(e, l_b);
            e.vop(if (k == .pmulhw) i32x4_extmul_low_i16x8_s else i32x4_extmul_low_i16x8_u);
            cm.k128(e, 0, 0);
            e.vop(S.i8x16_shuffle);
            e.ops(&.{ 2, 3, 6, 7, 10, 11, 14, 15, 2, 3, 6, 7, 10, 11, 14, 15 });
            lane0(e);
        },
        .psadbw => {
            // |a - b| per byte, summed: bytes 0-3 in lane 0, 4-7 in lane 1
            splat(e, l_a);
            splat(e, l_b);
            e.vop(S.i8x16_sub_sat_u);
            splat(e, l_b);
            splat(e, l_a);
            e.vop(S.i8x16_sub_sat_u);
            e.vop(S.v128_or);
            e.vop(i16x8_extadd_pairwise_i8x16_u);
            e.vop(i32x4_extadd_pairwise_i16x8_u);
            e.vop(S.i32x4_extract_lane);
            e.op(0);
            e.op(W.i64_ext_u);
            splat(e, l_a);
            splat(e, l_b);
            e.vop(S.i8x16_sub_sat_u);
            splat(e, l_b);
            splat(e, l_a);
            e.vop(S.i8x16_sub_sat_u);
            e.vop(S.v128_or);
            e.vop(i16x8_extadd_pairwise_i8x16_u);
            e.vop(i32x4_extadd_pairwise_i16x8_u);
            e.vop(S.i32x4_extract_lane);
            e.op(1);
            e.op(W.i64_ext_u);
            e.op(W.i64_add);
        },
        .psrlw, .psrld, .psllw, .pslld => {
            // a count past the lane width clears the register
            const width: u64 = if (k == .psrlw or k == .psllw) 16 else 32;
            splat(e, l_a);
            e.get(l_b);
            e.op(W.i32_wrap);
            e.vop(switch (k) {
                .psrlw => S.i16x8_shr_u,
                .psllw => S.i16x8_shl,
                .psrld => S.i32x4_shr_u,
                else => S.i32x4_shl,
            });
            lane0(e);
            e.k64(0);
            e.get(l_b);
            e.k64(width);
            e.op(W.i64_lt_u);
            e.op(W.select);
        },
        .psraw, .psrad => {
            // a count past the lane width fills with the sign
            const max: u64 = if (k == .psraw) 15 else 31;
            splat(e, l_a);
            e.get(l_b);
            e.k64(max);
            e.get(l_b);
            e.k64(max);
            e.op(W.i64_lt_u);
            e.op(W.select);
            e.op(W.i32_wrap);
            e.vop(if (k == .psraw) S.i16x8_shr_s else S.i32x4_shr_s);
            lane0(e);
        },
        else => unreachable,
    }
}

// ---- MMX forms that stay generic ops in the decoded tier ------------------
//
// The SSSE3 MMX forms, PALIGNR and the memory forms of PSHUFW and PINSRW
// carry an immediate or a map no mmx op encodes: compiled code recognises
// them from the generic op's packing (as jit/x87.zig does x87 forms) and
// runs them as mmx ops are run.

pub const GKind = enum { ssse3, palignr, pshufw_m, pinsrw_m };

pub const GForm = struct {
    kind: GKind,
    op: u8,
    /// the MMX register of the reg field
    d: u8,
    /// the r/m MMX register (register forms)
    rm: u8,
    mem: bool,
};

pub fn genericForm(o: Op) ?GForm {
    if (o.h != .generic) return null;
    const zero: [16]u8 = @splat(0);
    const insn = ops.unpackGeneric(o, &zero) orelse return null;
    if (insn.is_vex or insn.p_66 or insn.p_f2 or insn.p_f3 or insn.p_lock or !insn.has_modrm) return null;
    const mem = !insn.isReg();
    if (mem and (insn.addr_size == 16 or ops.memOperand(insn, 0) == null)) return null;
    const kind: GKind = switch (insn.map) {
        .of38 => if (insn.op <= 0x0b or (insn.op >= 0x1c and insn.op <= 0x1e)) .ssse3 else return null,
        .of3a => if (insn.op == 0x0f) .palignr else return null,
        .of => if (mem and insn.op == 0x70) .pshufw_m else if (mem and insn.op == 0xc4) .pinsrw_m else return null,
        else => return null,
    };
    return .{ .kind = kind, .op = insn.op, .d = insn.regField() & 7, .rm = insn.rmField() & 7, .mem = mem };
}

pub fn genericUsage(o: Op) ?Use {
    const f = genericForm(o) orelse return null;
    if (!f.mem) return .{};
    const zero: [16]u8 = @splat(0);
    return jit.mem.memAddrUse(ops.memOperand(ops.unpackGeneric(o, &zero).?, 0).?).with(.{ .flags_read = true });
}

/// Whether form `f` runs compiled on this CPU (the SSSE3 forms are #UD
/// without SSSE3; changing the ISA drops the compiled blocks).
pub fn genericSupported(f: GForm, isa: u64) bool {
    return f.kind != .ssse3 and f.kind != .palignr or isa & state.featureBit(.ssse3) != 0;
}

pub fn emitGeneric(e: *Emit, o: Op, at: At, f: GForm, raw: [*]const u8) void {
    const insn = ops.unpackGeneric(o, raw).?;
    const imm: u8 = @truncate(insn.imm);
    // the second operand into l_b
    if (f.mem) {
        var next = jit.branch.stripKey(jit.nextPc(o, at.pc));
        if (e.x.is_compat) next &= 0xffff_ffff;
        jit.mem.loadScalar(e, ops.memOperand(insn, next).?, at, if (f.kind == .pinsrw_m) 2 else 8);
    } else loadMm(e, f.rm);
    e.set(l_b);
    switch (f.kind) {
        .pshufw_m => {
            e.k64(0);
            for (0..4) |i| {
                const sel: u6 = @intCast((imm >> @intCast(i * 2)) & 3);
                e.get(l_b);
                if (sel != 0) {
                    e.k64(@as(u64, sel) * 16);
                    e.op(W.i64_shr_u);
                }
                e.k64(0xffff);
                e.op(W.i64_and);
                if (i != 0) {
                    e.k64(i * 16);
                    e.op(W.i64_shl);
                }
                e.op(W.i64_or);
            }
        },
        .pinsrw_m => {
            const sh: u6 = @intCast(@as(u64, imm & 3) * 16);
            loadMm(e, f.d);
            e.k64(~(@as(u64, 0xffff) << sh));
            e.op(W.i64_and);
            e.get(l_b);
            if (sh != 0) {
                e.k64(sh);
                e.op(W.i64_shl);
            }
            e.op(W.i64_or);
        },
        .palignr => {
            // the low 64 bits of (dst:src) >> 8 * imm
            const n: u64 = imm;
            if (n >= 16) {
                e.k64(0);
            } else if (n >= 8) {
                loadMm(e, f.d);
                if (n > 8) {
                    e.k64((n - 8) * 8);
                    e.op(W.i64_shr_u);
                }
            } else if (n == 0) {
                e.get(l_b);
            } else {
                e.get(l_b);
                e.k64(n * 8);
                e.op(W.i64_shr_u);
                loadMm(e, f.d);
                e.k64(64 - n * 8);
                e.op(W.i64_shl);
                e.op(W.i64_or);
            }
        },
        .ssse3 => {
            loadMm(e, f.d);
            e.set(l_a);
            if (e.simd and (f.op == 0x00 or (f.op >= 0x1c and f.op <= 0x1e))) {
                if (f.op == 0x00) {
                    // PSHUFB: index bits 2-0, or 0 with bit 7
                    splat(e, l_a);
                    splat(e, l_b);
                    cm.k128(e, 0x8787_8787_8787_8787, 0x8787_8787_8787_8787);
                    e.vop(cm.S.v128_and);
                    e.vop(cm.S.i8x16_swizzle);
                } else {
                    splat(e, l_b);
                    e.vop(switch (f.op) {
                        0x1c => i8x16_abs,
                        0x1d => i16x8_abs,
                        else => i32x4_abs,
                    });
                }
                lane0(e);
            } else {
                e.get(l_a);
                e.get(l_b);
                e.k64(f.op);
                e.k64(0);
                e.callTable(@intFromPtr(&opexec.jitMmxSsse3));
            }
        },
    }
    e.set(l_a);
    writeMm(e, f.d, l_a);
    enterMmx(e);
    if (at.k + 1 == at.b.n) e.exit(jit.nextPc(o, at.pc), jc.code_done);
}

const i8x16_abs = 0x60;
const i16x8_abs = 0x80;
const i32x4_abs = 0xa0;
