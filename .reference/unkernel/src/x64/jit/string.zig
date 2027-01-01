// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
//
// MOVS and STOS, with and without REP, in compiled code. They stay generic
// ops in the decoded tier; compiled code recognises them from the packing
// (`form`), as x87.zig does x87 forms, and runs in line what the reference
// executor (ctrl.execString) does in one batch: DF clear, #AC off, the whole
// operands within one page each that the data TLB holds (the destination's
// without decoded code), and no element reading what an earlier one wrote.
// Anything else calls the reference before anything has changed: page
// crossings, faults, stores into code, DF set, overlapping copies, segments
// that are not flat. It commits its progress to the registers, so a fault
// hands back at the element that raised it, and it returns every
// ctrl.rep_chunk units of work, where the block ends and polls.
//
// Both charge the work beyond one instruction to the budget at once (jl),
// so a compiled loop of large copies ends its time slice as the other tiers
// do.
const std = @import("std");
const ops = @import("../ops.zig");
const state = @import("../state.zig");
const opexec = @import("../opexec.zig");
const jc = @import("../../emu/jitcore.zig");
const kwemu = @import("../../emu/kwemu.zig");
const jit = @import("emit.zig");
const cm = @import("common.zig");
const Op = ops.Op;
const Use = jit.Use;
const Emit = jit.Emit;
const At = jit.At;
const W = jc.W;

pub const Form = struct {
    store_only: bool,
    rep: bool,
    /// element bytes
    step: u8,
};

pub fn form(o: Op) ?Form {
    if (o.h != .generic) return null;
    const zero: [16]u8 = @splat(0);
    const insn = ops.unpackGeneric(o, &zero) orelse return null;
    if (insn.is_vex or insn.map != .one or insn.p_lock) return null;
    if (insn.op != 0xa4 and insn.op != 0xa5 and insn.op != 0xaa and insn.op != 0xab) return null;
    if (insn.addr_size != @as(u8, if (insn.is_compat) 32 else 64)) return null;
    // a source segment other than DS that has an effect
    if (insn.op < 0xaa and (insn.seg >= 5 or (insn.is_compat and insn.seg != 0))) return null;
    return .{
        .store_only = insn.op >= 0xaa,
        .rep = insn.p_f3 or insn.p_f2,
        .step = if (insn.op & 1 == 0) 1 else insn.op_size >> 3,
    };
}

fn regs(f: Form) u16 {
    var r = cm.xbit(state.RDI);
    if (!f.store_only) r |= cm.xbit(state.RSI);
    if (f.rep) r |= cm.xbit(state.RCX);
    return r;
}

pub fn usage(o: Op) ?Use {
    const f = form(o) orelse return null;
    return .{
        .read = regs(f) | (if (f.store_only) cm.xbit(state.RAX) else 0),
        .write = regs(f),
        .flags_read = true,
    };
}

const l_count = cm.l_t;
const l_total = cm.l_t + 1;
const l_src = cm.l_t + 2;
const l_dst = cm.l_t + 3;
const l_val = cm.l_t + 4;
const l_ret = cm.l_t + 5;
const l_end = l_ret;

const charge_off: u64 = jc.priv_off + @offsetOf(@FieldType(kwemu.Cpu, "priv"), "x64") + @offsetOf(state.Priv, "rep_charge");

/// Branch to the block `depth` levels out if the i32 on the stack is set.
fn brIf(e: *Emit, depth: u32) void {
    e.op(W.br_if);
    e.uleb(depth);
}

/// The host address of the operand at GPR `r` into `host`; to the slow path
/// (the innermost block) unless its bytes lie in one page of the TLB.
fn operand(e: *Emit, f: Form, r: u8, tlb_off: u64, host: u32) void {
    e.get(cm.localGpr(r));
    if (e.x.is_compat) {
        e.k64(0xffff_ffff);
        e.op(W.i64_and);
    }
    e.set(cm.l_va);
    e.tlbProbe(tlb_off, if (f.rep) 1 else f.step);
    brIf(e, 0);
    if (f.rep) {
        e.get(cm.l_va);
        e.k64(0xfff);
        e.op(W.i64_and);
        e.get(l_total);
        e.op(W.i64_add);
        e.k64(4096);
        e.op(W.i64_gt_u);
        brIf(e, 0);
    }
    if (e.mem32) {
        e.get(cm.l_e32);
    } else {
        e.get(cm.l_e);
        e.addr();
    }
    e.mem(W.i64_load, 3, e.tlbAt(tlb_off) + 8);
    e.get(cm.l_va);
    e.op(W.i64_add);
    e.set(host);
}

/// RAX's element in every element of l_val.
fn repeated(e: *Emit, step: u8) void {
    e.get(cm.localGpr(state.RAX));
    if (step < 8) {
        e.k64((@as(u64, 1) << @intCast(@as(u32, step) * 8)) - 1);
        e.op(W.i64_and);
        e.k64(switch (step) {
            1 => 0x0101_0101_0101_0101,
            2 => 0x0001_0001_0001_0001,
            else => 0x0000_0001_0000_0001,
        });
        e.op(W.i64_mul);
    }
    e.set(l_val);
}

/// Stores `n` bytes of l_val (16: twice) at l_src, or the last before l_end.
fn storeVal(e: *Emit, n: u8, at_end: bool) void {
    if (at_end) {
        e.get(l_end);
        e.k64(n);
        e.op(W.i64_sub);
    } else e.get(l_src);
    e.addr();
    e.get(l_val);
    if (n == 16) {
        e.vop(cm.S.i64x2_splat);
        e.vop(cm.S.v128_store);
        e.uleb(0);
        e.uleb(0);
    } else e.mem(switch (n) {
        2 => W.i64_store16,
        4 => W.i64_store32,
        else => W.i64_store,
    }, 0, 0);
}

/// l_total bytes at l_dst from l_val, whose bytes differ: `wide` ones at a
/// time and the last `wide` once more (elements are aligned to the
/// destination, so the overlap stores the same), or element by element when
/// there are fewer. (l_src is free: nothing is copied.)
fn pattern(e: *Emit, step: u8) void {
    const wide: u8 = if (e.simd) 16 else 8;
    e.get(l_dst);
    e.tee(l_src);
    e.get(l_total);
    e.op(W.i64_add);
    e.set(l_end);
    e.get(l_total);
    e.k64(wide);
    e.op(W.i64_lt_u);
    e.open(W.@"if", W.void_t);
    storeLoop(e, step, 0);
    e.op(W.@"else");
    storeLoop(e, wide, wide - 1);
    storeVal(e, wide, true);
    e.close();
}

/// Stores `n` bytes at l_src and advances it, until at most `slack` bytes are
/// left.
fn storeLoop(e: *Emit, n: u8, slack: u8) void {
    e.open(W.loop, W.void_t);
    storeVal(e, n, false);
    e.get(l_src);
    e.k64(n);
    e.op(W.i64_add);
    e.tee(l_src);
    if (slack != 0) {
        e.k64(slack);
        e.op(W.i64_add);
    }
    e.get(l_end);
    e.op(W.i64_lt_u);
    brIf(e, 0);
    e.close();
}

fn advance(e: *Emit, f: Form, r: u8) void {
    e.get(cm.localGpr(r));
    if (f.rep) e.get(l_total) else e.k64(f.step);
    e.op(W.i64_add);
    if (e.x.is_compat) {
        e.k64(0xffff_ffff);
        e.op(W.i64_and);
    }
    e.set(cm.localGpr(r));
}

/// The batch in line; leaves for the innermost block, nothing changed, when
/// it does not apply.
fn fast(e: *Emit, f: Form) void {
    e.get(cm.l_rflags);
    e.k64(state.DF);
    e.op(W.i64_and);
    e.op(W.i64_eqz);
    e.op(W.i32_eqz);
    brIf(e, 0);
    if (e.x.is_compat) {
        // (DS is flat and AC clear: state.Priv.easy_seg)
        jit.mem.flatTest(e, 0);
        e.op(W.i64_eqz);
        brIf(e, 0);
    }
    if (f.rep) {
        e.get(l_count);
        e.k64(4096 / @as(u64, f.step));
        e.op(W.i64_gt_u);
        brIf(e, 0);
        e.get(l_count);
        if (f.step > 1) {
            e.k64(std.math.log2_int(u8, f.step));
            e.op(W.i64_shl);
        }
        e.set(l_total);
    }
    if (!f.store_only) operand(e, f, state.RSI, jc.tlb_r_off, l_src);
    operand(e, f, state.RDI, jc.tlb_w_off, l_dst);
    if (!f.rep) {
        e.get(l_dst);
        e.addr();
        if (f.store_only) e.get(cm.localGpr(state.RAX)) else {
            e.get(l_src);
            e.addr();
            e.mem(switch (f.step) {
                1 => W.i64_load8_u,
                2 => W.i64_load16_u,
                4 => W.i64_load32_u,
                else => W.i64_load,
            }, 0, 0);
        }
        e.mem(switch (f.step) {
            1 => W.i64_store8,
            2 => W.i64_store16,
            4 => W.i64_store32,
            else => W.i64_store,
        }, 0, 0);
    } else if (f.store_only) {
        repeated(e, f.step);
        if (f.step > 1) {
            // memory.fill stores one byte value
            e.get(l_val);
            e.get(l_val);
            e.k64(8);
            e.op(W.i64_rotl);
            e.op(W.i64_ne);
            e.open(W.@"if", W.void_t);
            pattern(e, f.step);
            e.op(W.@"else");
        }
        e.get(l_dst);
        e.addr();
        e.get(l_val);
        e.op(W.i32_wrap);
        e.get(l_total);
        e.addr();
        e.ops(&.{ 0xfc, 0x0b, 0 }); // memory.fill
        if (f.step > 1) e.close();
    } else {
        // memory.copy is memmove: the elements' order shows when the
        // destination starts inside the source.
        e.get(l_dst);
        e.get(l_src);
        e.op(W.i64_sub);
        e.get(l_total);
        e.op(W.i64_lt_u);
        brIf(e, 0);
        e.get(l_dst);
        e.addr();
        e.get(l_src);
        e.addr();
        e.get(l_total);
        e.addr();
        e.ops(&.{ 0xfc, 0x0a, 0, 0 }); // memory.copy
    }
    if (!f.store_only) advance(e, f, state.RSI);
    advance(e, f, state.RDI);
    if (!f.rep) return;
    e.k64(0);
    e.set(cm.localGpr(state.RCX));
    // ctrl.execString's units, less the instruction's own
    e.get(l_total);
    e.k64(1);
    e.op(W.i64_sub);
    e.k64(6);
    e.op(W.i64_shr_u);
    e.set(l_val);
    chargeUnits(e);
}

/// Takes l_val units from the budget; what jl does not cover stays in
/// Priv.rep_charge, which the run loop takes.
fn chargeUnits(e: *Emit) void {
    e.get(l_val);
    e.get(jc.l_jl);
    e.op(W.i64_gt_u);
    e.open(W.@"if", W.void_t);
    e.get(jc.l_cpu);
    e.addr();
    e.get(jc.l_cpu);
    e.addr();
    e.mem(W.i64_load32_u, 2, charge_off);
    e.get(l_val);
    e.op(W.i64_add);
    e.get(jc.l_jl);
    e.op(W.i64_sub);
    e.mem(W.i64_store32, 2, charge_off);
    e.get(jc.l_jl);
    e.set(l_val);
    e.close();
    e.get(jc.l_jl);
    e.get(l_val);
    e.op(W.i64_sub);
    e.set(jc.l_jl);
}

pub fn emit(e: *Emit, o: Op, at: At, f: Form, raw_off: u16) void {
    // Only these registers, DF and AC are the reference's to read and write:
    // the lazy arithmetic flags stay in locals.
    if (f.rep) {
        e.get(cm.localGpr(state.RCX));
        if (e.x.is_compat) {
            e.k64(0xffff_ffff);
            e.op(W.i64_and);
        }
        e.tee(l_count);
        e.op(W.i64_eqz);
        e.op(W.i32_eqz);
        e.open(W.@"if", W.void_t);
    }
    e.open(W.block, W.void_t); // done
    e.open(W.block, W.void_t); // slow
    fast(e, f);
    e.op(W.br);
    e.uleb(1);
    e.close();
    slow(e, o, at, f, raw_off);
    e.close();
    if (f.rep) e.close();
    if (at.k + 1 == at.b.n) e.exit(jit.nextPc(o, at.pc), jc.code_done);
}

/// The reference executor's call, with the registers it uses in memory and
/// read back at once, so that both paths leave the same emission state.
fn slow(e: *Emit, o: Op, at: At, f: Form, raw_off: u16) void {
    const u = e.use.?.*;
    const all = regs(f) | (if (f.store_only) cm.xbit(state.RAX) else 0);
    for (0..16) |r| {
        if (all & u.write & cm.xbit(@intCast(r)) == 0) continue;
        cm.xAddr(e);
        e.get(cm.localGpr(@intCast(r)));
        e.mem(W.i64_store, 3, cm.gprOff(@intCast(r)));
    }
    if (u.flags_write) {
        // (DF and AC; the epilogue stores the exact flags)
        cm.xAddr(e);
        e.get(cm.l_rflags);
        e.mem(W.i64_store, 3, cm.rflags_off);
    }
    jit.callGeneric(e, o, at, raw_off);
    e.set(l_ret);
    for (0..16) |r| {
        if (regs(f) & cm.xbit(@intCast(r)) == 0) continue;
        cm.xAddr(e);
        e.mem(W.i64_load, 3, cm.gprOff(@intCast(r)));
        e.set(cm.localGpr(@intCast(r)));
    }
    e.get(jc.l_cpu);
    e.addr();
    e.mem(W.i64_load32_u, 2, charge_off);
    e.tee(l_val);
    e.op(W.i64_eqz);
    e.op(W.i32_eqz);
    e.open(W.@"if", W.void_t);
    e.get(jc.l_cpu);
    e.addr();
    e.k64(0);
    e.mem(W.i64_store32, 2, charge_off);
    chargeUnits(e);
    e.close();
    jit.genericResult(e, o, at, l_ret);
}
