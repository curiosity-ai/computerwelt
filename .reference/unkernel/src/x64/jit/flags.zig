// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
//! Deferred arithmetic state shared by the members of one generated module.
//! The operands remain in private Wasm locals; faults and module exits
//! recover the same complete flags as the static ALU emitter.
const std = @import("std");
const jit = @import("emit.zig");
const alu = @import("alu.zig");
const cm = @import("common.zig");
const jc = @import("../../emu/jitcore.zig");
const Emit = jit.Emit;
const W = jc.W;

pub const Ext = struct {
    enabled: bool = false,
    helper_index: u32 = 1,
    kinds: u32 = 0,
};

const keep_cf: u64 = 1 << 5;

comptime {
    std.debug.assert(@intFromEnum(alu.FlagKind.exact) == 0);
    std.debug.assert(@intFromEnum(alu.FlagKind.add8) == 1);
    std.debug.assert(@intFromEnum(alu.FlagKind.add64) == 4);
    std.debug.assert(@intFromEnum(alu.FlagKind.sub8) == 5);
    std.debug.assert(@intFromEnum(alu.FlagKind.sub64) == 8);
    std.debug.assert(@intFromEnum(alu.FlagKind.logic8) == 9);
    std.debug.assert(@intFromEnum(alu.FlagKind.logic64) == 12);
    std.debug.assert(@intFromEnum(alu.FlagKind.dynamic) <= keep_cf);
}

pub fn clear(e: *Emit) void {
    e.k64(0);
    e.set(cm.l_flag_kind);
}

/// This may be emitted in a taken conditional arm. Keep the caller's
/// compile-time knowledge for its other paths.
pub fn deferState(e: *Emit) void {
    if (!e.x.flags.enabled) return alu.sync(e);
    const kind = e.x.alu.lazy.kind;
    if (kind == .dynamic) return;
    if (kind == .exact) return clear(e);
    const id = @intFromEnum(kind);
    std.debug.assert(id < @intFromEnum(alu.FlagKind.dynamic));
    std.debug.assert(!alu.isShift(kind) or e.x.alu.lazy.cf_kept);
    e.x.flags.kinds |= @as(u32, 1) << @as(u5, @intCast(id));
    // Only what the helper reads for this kind: each local is one more value
    // to carry through the region's loops.
    const operands = alu.isAdd(kind) or alu.isSub(kind);
    if (operands) {
        e.get(cm.l_alu);
        e.set(cm.l_flag_lhs);
        e.get(cm.l_alu + 1);
        e.set(cm.l_flag_rhs);
    }
    if (!operands or e.x.alu.lazy.cf_kept) {
        e.get(cm.l_alu + 2);
        e.set(cm.l_flag_res);
    }
    e.k64(id | (if (e.x.alu.lazy.cf_kept) keep_cf else 0));
    e.set(cm.l_flag_kind);
}

pub fn materialise(e: *Emit) void {
    std.debug.assert(e.x.flags.enabled);
    e.get(cm.l_flag_kind);
    e.k64(0);
    e.op(W.i64_ne);
    e.open(W.@"if", W.void_t);
    e.get(cm.l_rflags);
    e.get(cm.l_flag_lhs);
    e.get(cm.l_flag_rhs);
    e.get(cm.l_flag_res);
    e.get(cm.l_flag_kind);
    e.op(W.call);
    e.uleb(e.x.flags.helper_index);
    e.set(cm.l_rflags);
    e.close();
    clear(e);
}

/// INC/DEC keep CF and ADC/SBB read it; all replace the other arithmetic
/// flags. If the incoming record already kept CF in l_rflags, the other five
/// values are dead. Call only after the last faulting check and immediately
/// before replacing the flags.
pub fn carryOnly(e: *Emit) void {
    std.debug.assert(e.x.flags.enabled);
    // Tags 1..12 are add8..64 (1..4), sub8..64 (5..8) and logic8..64 (9..12).
    // Tag 0 is exact and tags >= keep_cf (shift8..64, ADC/SBB, INC/DEC)
    // already keep the current CF in l_rflags. Compute only CF inline so
    // hot region paths do not call the full flag helper.
    const t_k = cm.l_alu;
    const t_mask = cm.l_alu + 1;
    const t_a = cm.l_alu + 2;
    const t_b = cm.l_alu + 3;
    e.get(cm.l_flag_kind);
    e.k64(1);
    e.op(W.i64_sub);
    e.tee(t_k);
    e.k64(12);
    e.op(W.i64_lt_u);
    e.open(W.@"if", W.void_t);
    e.get(cm.l_rflags);
    e.k64(~@as(u64, 1));
    e.op(W.i64_and);
    e.get(t_k);
    e.k64(8);
    e.op(W.i64_lt_u);
    e.open(W.@"if", W.i64_t);
    e.k64(std.math.maxInt(u64));
    e.k64(64);
    e.k64(8);
    e.get(t_k);
    e.k64(3);
    e.op(W.i64_and);
    e.op(W.i64_shl);
    e.op(W.i64_sub);
    e.op(W.i64_shr_u);
    e.tee(t_mask);
    e.get(cm.l_flag_lhs);
    e.op(W.i64_and);
    e.set(t_a);
    e.get(cm.l_flag_rhs);
    e.get(t_mask);
    e.op(W.i64_and);
    e.set(t_b);
    e.get(t_a);
    e.get(t_b);
    e.op(W.i64_add);
    e.get(t_mask);
    e.op(W.i64_and);
    e.get(t_a);
    e.op(W.i64_lt_u);
    e.get(t_a);
    e.get(t_b);
    e.op(W.i64_lt_u);
    e.get(t_k);
    e.k64(4);
    e.op(W.i64_lt_u);
    e.op(W.select);
    e.op(W.i64_ext_u);
    e.op(W.@"else");
    e.k64(0);
    e.close();
    e.op(W.i64_or);
    e.set(cm.l_rflags);
    e.close();
    clear(e);
}

/// Called only by f(cpu = 0), inside the host's compilation window.
/// Its zero mode returns the first argument without reading any memory.
pub fn warm(e: *Emit) void {
    if (!e.x.flags.enabled) return;
    for (0..5) |_| e.k64(0);
    e.op(W.call);
    e.uleb(e.x.flags.helper_index);
    e.op(W.drop);
}

/// Type 1: (flags, lhs, rhs, actual result, mode) -> complete flags.
/// The result is passed for logic and shifts, and for adds and subs that
/// keep CF: ADC/SBB's includes the incoming carry and must not be recomputed
/// from lhs and rhs. It is computed for the other adds and subs. Use the
/// static emitter's identical flag formulas.
pub fn emitHelper(e: *Emit) void {
    if (!e.x.flags.enabled) return;
    const body = e.reserve();
    if (e.x.flags.kinds == 0) {
        e.op(0); // no locals
        e.get(0);
        e.op(W.end);
        e.patch(body);
        return;
    }
    e.ops(&.{ 1, 1, W.i64_t }); // local 5: original flags, for preserved CF
    e.get(4);
    e.op(W.i64_eqz);
    e.open(W.@"if", W.void_t);
    e.get(0);
    e.op(W.@"return");
    e.close();
    e.get(0);
    e.set(5);
    const n: u32 = @popCount(e.x.flags.kinds);
    e.open(W.block, W.void_t); // an absent kind leaves to unreachable
    for (0..n) |_| e.open(W.block, W.void_t);
    e.get(4);
    e.k64(keep_cf - 1);
    e.op(W.i64_and);
    e.op(W.i32_wrap);
    e.op(W.br_table);
    e.uleb(@intFromEnum(alu.FlagKind.dynamic));
    var label: u32 = 0;
    for (0..@intFromEnum(alu.FlagKind.dynamic)) |id| {
        const present = e.x.flags.kinds & (@as(u32, 1) << @as(u5, @intCast(id))) != 0;
        e.uleb(if (present) label else n);
        if (present) label += 1;
    }
    e.uleb(n);
    for (1..@intFromEnum(alu.FlagKind.dynamic)) |id| {
        if (e.x.flags.kinds & (@as(u32, 1) << @as(u5, @intCast(id))) == 0) continue;
        const kind: alu.FlagKind = @enumFromInt(id);
        e.close();
        if (alu.isAdd(kind) or alu.isSub(kind)) {
            e.get(4);
            e.k64(keep_cf);
            e.op(W.i64_and);
            e.op(W.i64_eqz);
            e.open(W.@"if", W.void_t);
            alu.emitResult(e, kind, 1, 2, 3);
            e.close();
        }
        alu.emitFlagValue(e, kind, alu.isShift(kind), .{ 0, 1, 2, 3 });
        e.get(4);
        e.k64(keep_cf);
        e.op(W.i64_and);
        e.op(W.i64_eqz);
        e.open(W.@"if", W.i64_t);
        e.get(0);
        e.op(W.@"else");
        e.get(0);
        e.k64(~@as(u64, 1));
        e.op(W.i64_and);
        e.get(5);
        e.k64(1);
        e.op(W.i64_and);
        e.op(W.i64_or);
        e.close();
        e.op(W.@"return");
    }
    e.close();
    e.op(0x00); // a kind absent from this module must not lose flags
    e.op(W.end);
    e.patch(body);
}
