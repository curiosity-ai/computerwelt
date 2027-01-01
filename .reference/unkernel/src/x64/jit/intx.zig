// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
//! Compiled forms of the integer ops of intops.zig (their layouts are
//! there): DIV and IDIV, narrow MUL and IMUL, shifts and rotates of memory,
//! RCL and RCR, CWD/CDQ/CQO, the bit tests, PUSH imm, LEAVE, MOVBE, XCHG
//! between registers and the flag instructions. Every check that can fail
//! (an access, a zero divisor, a quotient that does not fit) hands the op
//! back before it changes anything; the decoded tier then raises the
//! fault exactly.
const std = @import("std");
const ops = @import("../ops.zig");
const state = @import("../state.zig");
const intops = @import("../intops.zig");
const jc = @import("../../emu/jitcore.zig");
const jit = @import("emit.zig");
const cm = @import("common.zig");
const alu = @import("alu.zig");
const mem = @import("mem.zig");
const Op = ops.Op;
const H = ops.H;
const Use = jit.Use;
const Emit = jit.Emit;
const At = jit.At;
const W = jc.W;

pub const kinds = [_]H{ .muldiv_r, .muldiv_m, .shift_m, .rc_r, .sign_fill, .bt_r, .bt_m, .push_i, .leave, .movbe_m, .xchg_rr, .flag_op };

const lt0 = cm.l_t;
const lt1 = cm.l_t + 1;
const lt2 = cm.l_t + 2;
const lt3 = cm.l_t + 3;
const lt4 = cm.l_t + 4;
const lt5 = cm.l_t + 5;
/// The loaded operand and its host address (as mem.zig's alu_mem).
const l_value = cm.l_u;
const l_pointer = cm.l_u + 1;
const l_b = cm.l_u + 3;
const l_q = cm.l_u + 4;
const l_r = cm.l_u + 5;
const l_num = cm.l_u + 6;
const l_den = cm.l_u + 7;

const rax = cm.localGpr(state.RAX);
const rdx = cm.localGpr(state.RDX);

pub fn supported(o: Op) bool {
    _ = o;
    return true;
}

pub fn usage(o: Op) Use {
    const acc: u16 = cm.xbit(state.RAX) | (if (o.sz > 8) cm.xbit(state.RDX) else 0);
    return switch (o.h) {
        .muldiv_r => .{ .read = acc | cm.gprCodeBit(o.e), .write = acc, .flags_read = o.d < 2, .flags_write = o.d < 2 },
        .muldiv_m => mem.memAddrUse(o).with(.{ .read = acc, .write = acc, .flags_read = true, .flags_write = o.d < 2 }),
        .shift_m => mem.memAddrUse(o).with(.{ .read = if (o.aux & 0x40 != 0) cm.xbit(state.RCX) else 0, .flags_read = true, .flags_write = true }),
        .rc_r => .{ .read = cm.gprCodeBit(o.d) | (if (o.aux & 2 != 0) cm.xbit(state.RCX) else 0), .write = cm.gprCodeBit(o.d), .flags_read = true, .flags_write = true },
        .sign_fill => .{ .read = cm.xbit(state.RAX) | cm.xbit(state.RDX), .write = cm.xbit(state.RDX) },
        .bt_r => .{ .read = cm.xbit(o.d) | (if (o.aux & 4 == 0) cm.xbit(o.e) else 0), .write = if (o.aux & 3 != 0) cm.xbit(o.d) else 0, .flags_read = true, .flags_write = true },
        .bt_m => mem.memAddrUse(o).with(.{ .read = if (o.aux & 0x80 == 0) cm.xbit(o.d & 15) else 0, .flags_read = true, .flags_write = true }),
        .push_i => .{ .read = cm.xbit(state.RSP), .write = cm.xbit(state.RSP), .flags_read = true },
        .leave => .{ .read = cm.xbit(state.RBP), .write = cm.xbit(state.RSP) | cm.xbit(state.RBP), .flags_read = true },
        .movbe_m => mem.memAddrUse(o).with(if (o.aux & 0x40 != 0)
            .{ .read = cm.xbit(o.d), .flags_read = true }
        else
            .{ .read = cm.xbit(o.d), .write = cm.xbit(o.d), .flags_read = true }),
        .xchg_rr => .{ .read = cm.gprCodeBit(o.d) | cm.gprCodeBit(o.e), .write = cm.gprCodeBit(o.d) | cm.gprCodeBit(o.e) },
        .flag_op => .{
            .read = if (o.aux >= 5) cm.xbit(state.RAX) else 0,
            .write = if (o.aux == 5) cm.xbit(state.RAX) else 0,
            .flags_read = true,
            .flags_write = o.aux != 5,
        },
        else => unreachable,
    };
}

fn widthMask(size: u8) u64 {
    return @as(u64, std.math.maxInt(u64)) >> @intCast(64 - size);
}

fn loadOp(size: u64) u8 {
    return switch (size) {
        1 => W.i64_load8_u,
        2 => W.i64_load16_u,
        4 => W.i64_load32_u,
        else => W.i64_load,
    };
}

fn storeOp(size: u64) u8 {
    return switch (size) {
        1 => W.i64_store8,
        2 => W.i64_store16,
        4 => W.i64_store32,
        else => W.i64_store,
    };
}

/// The value on the stack, sign extended from `size` bits.
fn sextTop(e: *Emit, size: u8) void {
    if (size == 64) return;
    e.k64(64 - size);
    e.op(W.i64_shl);
    e.k64(64 - size);
    e.op(W.i64_shr_s);
}

/// The value on the stack, masked to `size` bits.
fn maskTop(e: *Emit, size: u8) void {
    if (size == 64) return;
    e.k64(widthMask(size));
    e.op(W.i64_and);
}

/// Hand op `at` back if the i32 on the stack is nonzero.
fn handBackIf(e: *Emit, at: At) void {
    e.open(W.@"if", W.void_t);
    e.handBack(at.k, at.pc);
    e.close();
}

/// The low `size` bits of the value on the stack, byte reversed (`tmp` scratch).
fn byteSwap(e: *Emit, size: u8, tmp: u32) void {
    e.set(tmp);
    const n: u64 = size >> 3;
    e.k64(0);
    for (0..n) |i| {
        e.get(tmp);
        if (i > 0) {
            e.k64(i * 8);
            e.op(W.i64_shr_u);
        }
        e.k64(0xff);
        e.op(W.i64_and);
        if (n - 1 - i > 0) {
            e.k64((n - 1 - i) * 8);
            e.op(W.i64_shl);
        }
        e.op(W.i64_or);
    }
}

/// The host address of an access the caller checked (on the stack) into
/// l_pointer, and the operand of `size` bytes it reads into l_value.
fn loadVia(e: *Emit, size: u64, off: u64) void {
    if (e.mem32) e.op(W.i64_ext_u);
    e.tee(l_pointer);
    e.addr();
    e.mem(loadOp(size), 0, off);
    e.set(l_value);
}

fn storeVia(e: *Emit, size: u64, off: u64) void {
    e.get(l_pointer);
    e.addr();
    e.get(l_value);
    e.mem(storeOp(size), 0, off);
}

fn nextPc(o: Op, at: At) u64 {
    return jit.branch.stripKey(at.pc) +% o.len;
}

pub fn emit(e: *Emit, o: Op, at: At) void {
    switch (o.h) {
        .muldiv_r => {
            cm.getGprCode(e, o.e);
            e.set(l_b);
            emitMulDiv(e, at, o.d, o.sz);
        },
        .muldiv_m => {
            mem.loadScalar(e, o, at, o.sz >> 3);
            e.set(l_b);
            emitMulDiv(e, at, o.d, o.sz);
        },
        .shift_m => emitShiftMem(e, o, at),
        .rc_r => {
            cm.getGprCode(e, o.d);
            maskTop(e, o.sz);
            e.set(l_value);
            emitRc(e, l_value, o.aux & 1 != 0, o.sz, if (o.aux & 2 != 0) null else o.imm);
            // (also a count of 0 zero-extends a 32-bit register)
            e.get(l_value);
            cm.setGprSized(e, o.d, o.sz);
        },
        .sign_fill => {
            e.get(rax);
            e.k64(64 - o.sz);
            e.op(W.i64_shl);
            e.k64(63);
            e.op(W.i64_shr_s);
            cm.setGprSized(e, state.RDX, o.sz);
        },
        .bt_r => emitBtReg(e, o),
        .bt_m => emitBtMem(e, o, at),
        .push_i => {
            const step: u64 = o.sz >> 3;
            const slot: Op = .{ .h = .store_r, .e = state.RSP | (if (e.x.is_compat) @as(u8, 0x80) else 0), .aux = ops.mem_no_index, .imm = 0 -% step };
            const off = mem.storeOperand(e, slot, at, step);
            e.k64(o.imm);
            e.mem(storeOp(step), 0, off);
            mem.advanceStack(e, -@as(i64, @intCast(step)));
        },
        .leave => {
            const step: u64 = o.sz >> 3;
            const frame: Op = .{ .h = .load_u, .e = state.RBP | (if (e.x.is_compat) @as(u8, 0x80) else 0), .aux = ops.mem_no_index, .imm = 0 };
            mem.loadScalar(e, frame, at, step);
            e.set(lt0);
            e.get(cm.localGpr(state.RBP));
            if (e.x.is_compat) maskTop(e, 32);
            e.k64(step);
            e.op(W.i64_add);
            if (e.x.is_compat) maskTop(e, 32);
            e.set(cm.localGpr(state.RSP));
            e.get(lt0);
            e.set(cm.localGpr(state.RBP));
        },
        .movbe_m => {
            const size: u64 = o.sz >> 3;
            if (o.aux & 0x40 != 0) {
                const off = mem.storeOperand(e, o, at, size);
                e.get(cm.localGpr(o.d));
                byteSwap(e, o.sz, lt0);
                e.mem(storeOp(size), 0, off);
            } else {
                mem.loadScalar(e, o, at, size);
                byteSwap(e, o.sz, lt0);
                cm.setGprSized(e, o.d, o.sz);
            }
        },
        .xchg_rr => {
            cm.getGprCode(e, o.d);
            e.set(lt0);
            cm.getGprCode(e, o.e);
            cm.setGprSized(e, o.d, o.sz);
            e.get(lt0);
            cm.setGprSized(e, o.e, o.sz);
        },
        .flag_op => emitFlagOp(e, o.aux),
        else => unreachable,
    }
}

fn setRflagsBits(e: *Emit, clear: u64, set: u64) void {
    e.get(cm.l_rflags);
    if (clear != 0) {
        e.k64(~clear);
        e.op(W.i64_and);
    }
    if (set != 0) {
        e.k64(set);
        e.op(W.i64_or);
    }
    e.set(cm.l_rflags);
}

fn emitFlagOp(e: *Emit, kind: u8) void {
    // DF is never lazy: CLD and STD leave the arithmetic state as it is.
    if (kind == 3) return setRflagsBits(e, state.DF, 0);
    if (kind == 4) return setRflagsBits(e, 0, state.DF);
    alu.exactNow(e);
    switch (kind) {
        0 => {
            e.get(cm.l_rflags);
            e.k64(state.CF);
            e.op(W.i64_xor);
            e.set(cm.l_rflags);
        },
        1 => setRflagsBits(e, state.CF, 0),
        2 => setRflagsBits(e, 0, state.CF),
        5 => {
            e.get(cm.l_rflags);
            e.k64(0xd5);
            e.op(W.i64_and);
            e.k64(2);
            e.op(W.i64_or);
            cm.setGpr8Code(e, 16, cm.l_t + 6);
        },
        else => {
            e.get(cm.l_rflags);
            e.k64(~@as(u64, 0xd5));
            e.op(W.i64_and);
            e.get(rax);
            e.k64(8);
            e.op(W.i64_shr_u);
            e.k64(0xd5);
            e.op(W.i64_and);
            e.op(W.i64_or);
            e.k64(2);
            e.op(W.i64_or);
            e.set(cm.l_rflags);
        },
    }
}

/// MUL (kind 0) or IMUL (1) of 8 or 16 bits, DIV (2) or IDIV (3), of the
/// accumulator by local l_b (unmasked).
fn emitMulDiv(e: *Emit, at: At, kind: u8, size: u8) void {
    if (kind < 2) return emitMulNarrow(e, kind == 1, size);
    const signed = kind == 3;
    if (size == 64) return emitDiv64(e, at, signed);
    // l_num: the dividend; l_den: the divisor, extended to 64 bits.
    switch (size) {
        8 => {
            e.get(rax);
            maskTop(e, 16);
            if (signed) sextTop(e, 16);
        },
        16, 32 => {
            e.get(rdx);
            maskTop(e, size);
            e.k64(size);
            e.op(W.i64_shl);
            e.get(rax);
            maskTop(e, size);
            e.op(W.i64_or);
            if (signed and size == 16) sextTop(e, 32);
        },
        else => unreachable,
    }
    e.set(l_num);
    e.get(l_b);
    if (signed) sextTop(e, size) else maskTop(e, size);
    e.tee(l_den);
    e.op(W.i64_eqz);
    handBackIf(e, at);
    if (signed and size == 32) {
        // i64.div_s traps on this one overflow (a #DE here too).
        e.get(l_num);
        e.k64(@as(u64, 1) << 63);
        e.op(W.i64_eq);
        e.get(l_den);
        e.k64(std.math.maxInt(u64));
        e.op(W.i64_eq);
        e.op(W.i32_and);
        handBackIf(e, at);
    }
    e.get(l_num);
    e.get(l_den);
    e.op(if (signed) W.i64_div_s else W.i64_div_u);
    e.tee(l_q);
    // A quotient that does not fit is #DE.
    if (signed) {
        e.k64(@as(u64, 1) << @intCast(size - 1));
        e.op(W.i64_add);
    }
    e.k64(widthMask(size));
    e.op(W.i64_gt_u);
    handBackIf(e, at);
    e.get(l_num);
    e.get(l_den);
    e.op(if (signed) W.i64_rem_s else W.i64_rem_u);
    e.set(l_r);
    switch (size) {
        8 => {
            e.get(l_r);
            e.k64(0xff);
            e.op(W.i64_and);
            e.k64(8);
            e.op(W.i64_shl);
            e.get(l_q);
            e.k64(0xff);
            e.op(W.i64_and);
            e.op(W.i64_or);
            cm.setGprSized(e, state.RAX, 16);
        },
        else => {
            e.get(l_q);
            cm.setGprSized(e, state.RAX, size);
            e.get(l_r);
            cm.setGprSized(e, state.RDX, size);
        },
    }
}

/// 64-bit DIV or IDIV: a 64-bit division when RDX holds the zero or sign
/// extension of RAX, else a call of intops.jitDiv128 (with no function
/// table: a hand-back).
fn emitDiv64(e: *Emit, at: At, signed: bool) void {
    e.get(l_b);
    e.op(W.i64_eqz);
    handBackIf(e, at);
    e.get(rdx);
    if (signed) {
        e.get(rax);
        e.k64(63);
        e.op(W.i64_shr_s);
        e.op(W.i64_eq);
    } else e.op(W.i64_eqz);
    e.open(W.@"if", W.void_t);
    if (signed) {
        e.get(rax);
        e.k64(@as(u64, 1) << 63);
        e.op(W.i64_eq);
        e.get(l_b);
        e.k64(std.math.maxInt(u64));
        e.op(W.i64_eq);
        e.op(W.i32_and);
        handBackIf(e, at);
    }
    e.get(rax);
    e.get(l_b);
    e.op(if (signed) W.i64_rem_s else W.i64_rem_u);
    e.set(l_r);
    e.get(rax);
    e.get(l_b);
    e.op(if (signed) W.i64_div_s else W.i64_div_u);
    e.set(rax);
    e.get(l_r);
    e.set(rdx);
    e.op(W.@"else");
    if (!e.table) {
        e.handBack(at.k, at.pc);
    } else {
        for ([_]u8{ state.RAX, state.RDX }) |reg| {
            cm.xAddr(e);
            e.get(cm.localGpr(reg));
            e.mem(W.i64_store, 3, cm.gprOff(reg));
        }
        e.get(jc.l_x);
        e.get(l_b);
        e.k64(@intFromBool(signed));
        e.k64(0);
        e.callTable(@intFromPtr(&intops.jitDiv128));
        e.op(W.i64_eqz);
        handBackIf(e, at);
        for ([_]u8{ state.RAX, state.RDX }) |reg| {
            cm.xAddr(e);
            e.mem(W.i64_load, 3, cm.gprOff(reg));
            e.set(cm.localGpr(reg));
        }
    }
    e.close();
}

/// MUL or IMUL of AL (AX) by l_b into AX (DX:AX): CF and OF tell whether
/// the high half is more than the extension of the low one.
fn emitMulNarrow(e: *Emit, signed: bool, size: u8) void {
    alu.exactNow(e);
    e.get(rax);
    if (signed) sextTop(e, size) else maskTop(e, size);
    e.get(l_b);
    if (signed) sextTop(e, size) else maskTop(e, size);
    e.op(W.i64_mul);
    e.tee(l_q);
    cm.setGprSized(e, state.RAX, 16);
    if (size == 16) {
        e.get(l_q);
        e.k64(16);
        e.op(W.i64_shr_u);
        cm.setGprSized(e, state.RDX, 16);
    }
    e.get(cm.l_rflags);
    e.k64(~(state.CF | state.OF));
    e.op(W.i64_and);
    e.k64(state.CF | state.OF);
    e.k64(0);
    e.get(l_q);
    if (signed) {
        e.get(l_q);
        sextTop(e, size);
        e.op(W.i64_ne);
    } else {
        e.k64(size);
        e.op(W.i64_shr_u);
        e.k64(0);
        e.op(W.i64_ne);
    }
    e.op(W.select);
    e.op(W.i64_or);
    e.set(cm.l_rflags);
}

/// Group 2 of a memory operand: one write check, the load, the shift of
/// the register forms, the store.
fn emitShiftMem(e: *Emit, o: Op, at: At) void {
    const size: u64 = o.sz >> 3;
    const address = ops.immediateMemAddress(o, nextPc(o, at), e.x.is_compat);
    const off = mem.storeOperand(e, address, at, size);
    const cl = o.aux & 0x40 != 0;
    const count: u64 = (o.imm >> 32) & (if (o.sz == 64) @as(u64, 63) else 31);
    if (!cl and count == 0) {
        // Only the write check: the value and the flags stay.
        e.op(W.drop);
        return;
    }
    loadVia(e, size, off);
    const cnt: ?u64 = if (cl) null else count;
    switch (o.d) {
        2, 3 => emitRc(e, l_value, o.d == 3, o.sz, cnt),
        else => alu.emitShiftValue(e, l_value, switch (o.d) {
            0 => 3,
            1 => 4,
            5 => 1,
            7 => 2,
            else => 0,
        }, o.sz, cnt),
    }
    storeVia(e, size, off);
}

/// RCL or RCR (`right`) of the size-bit value in local `v`, in place, by an
/// immediate or CL: CF and OF as alu.zig shiftResult.
fn emitRc(e: *Emit, v: u32, right: bool, size: u8, imm: ?u64) void {
    const cmask: u64 = if (size == 64) 63 else 31;
    const narrow = size < 32;
    const l_cf = cm.l_u + 6;
    if (imm) |raw| {
        const masked = raw & cmask;
        if (masked == 0) return;
        alu.exactNow(e);
        e.k64(if (narrow) masked % (size + 1) else masked);
        e.set(lt1);
    } else {
        alu.exactNow(e);
        e.get(cm.localGpr(state.RCX));
        e.k64(cmask);
        e.op(W.i64_and);
        e.tee(lt2);
        if (narrow) {
            e.k64(size + 1);
            e.op(W.i64_rem_u);
        }
        e.set(lt1);
        e.get(lt2);
        e.op(W.i64_eqz);
        e.op(W.i32_eqz);
        e.open(W.@"if", W.void_t);
    }
    e.get(cm.l_rflags);
    e.k64(1);
    e.op(W.i64_and);
    e.set(lt0);
    // lt5: OF if the count is 1 (RCR: from the incoming value).
    if (right) {
        e.get(v);
        e.k64(size - 1);
        e.op(W.i64_shr_u);
        e.get(lt0);
        e.op(W.i64_xor);
        e.k64(1);
        e.op(W.i64_and);
        e.set(lt5);
    }
    if (size <= 32) {
        // x: the size + 1 bits of CF:v, rotated within them.
        e.get(v);
        e.get(lt0);
        e.k64(size);
        e.op(W.i64_shl);
        e.op(W.i64_or);
        e.set(lt3);
        e.get(lt3);
        e.get(lt1);
        e.op(if (right) W.i64_shr_u else W.i64_shl);
        e.get(lt3);
        e.k64(size + 1);
        e.get(lt1);
        e.op(W.i64_sub);
        e.op(if (right) W.i64_shl else W.i64_shr_u);
        e.op(W.i64_or);
        e.k64(widthMask(size + 1));
        e.op(W.i64_and);
        e.tee(lt4);
        e.k64(size);
        e.op(W.i64_shr_u);
        e.set(l_cf);
        e.get(lt4);
        maskTop(e, size);
        e.set(v);
    } else {
        // 65-bit rotate, count 1 to 63.
        e.get(v);
        e.get(lt1);
        e.op(if (right) W.i64_shr_u else W.i64_shl);
        e.get(lt0);
        if (right) {
            e.k64(64);
            e.get(lt1);
            e.op(W.i64_sub);
        } else {
            e.get(lt1);
            e.k64(1);
            e.op(W.i64_sub);
        }
        e.op(W.i64_shl);
        e.op(W.i64_or);
        e.get(v);
        e.k64(65);
        e.get(lt1);
        e.op(W.i64_sub);
        e.op(if (right) W.i64_shl else W.i64_shr_u);
        e.k64(0);
        e.get(lt1);
        e.k64(1);
        e.op(W.i64_ne);
        e.op(W.select);
        e.op(W.i64_or);
        e.set(lt4);
        e.get(v);
        if (right) {
            e.get(lt1);
            e.k64(1);
            e.op(W.i64_sub);
        } else {
            e.k64(64);
            e.get(lt1);
            e.op(W.i64_sub);
        }
        e.op(W.i64_shr_u);
        e.k64(1);
        e.op(W.i64_and);
        e.set(l_cf);
        e.get(lt4);
        e.set(v);
    }
    if (!right) {
        e.get(v);
        e.k64(size - 1);
        e.op(W.i64_shr_u);
        e.get(l_cf);
        e.op(W.i64_xor);
        e.k64(1);
        e.op(W.i64_and);
        e.set(lt5);
    }
    e.get(cm.l_rflags);
    e.k64(~(state.CF | state.OF));
    e.op(W.i64_and);
    e.get(l_cf);
    e.op(W.i64_or);
    if (imm) |raw| {
        if (raw & cmask == 1) {
            e.get(lt5);
            e.k64(11);
            e.op(W.i64_shl);
            e.op(W.i64_or);
        }
    } else {
        e.get(lt5);
        e.k64(11);
        e.op(W.i64_shl);
        e.k64(0);
        e.get(lt2);
        e.k64(1);
        e.op(W.i64_eq);
        e.op(W.select);
        e.op(W.i64_or);
    }
    e.set(cm.l_rflags);
    if (imm == null) e.close();
}

/// The bit of local lt0 numbered by local lt1 into CF; for BTS, BTR and
/// BTC (kind 1-3) the changed value into lt0.
fn btCore(e: *Emit, kind: u8) void {
    alu.exactNow(e);
    e.get(cm.l_rflags);
    e.k64(~state.CF);
    e.op(W.i64_and);
    e.get(lt0);
    e.get(lt1);
    e.op(W.i64_shr_u);
    e.k64(1);
    e.op(W.i64_and);
    e.op(W.i64_or);
    e.set(cm.l_rflags);
    if (kind == 0) return;
    e.get(lt0);
    if (kind == 2) {
        e.k64(1);
        e.get(lt1);
        e.op(W.i64_shl);
        e.k64(std.math.maxInt(u64));
        e.op(W.i64_xor);
        e.op(W.i64_and);
    } else {
        e.k64(1);
        e.get(lt1);
        e.op(W.i64_shl);
        e.op(if (kind == 1) W.i64_or else W.i64_xor);
    }
    e.set(lt0);
}

fn emitBtReg(e: *Emit, o: Op) void {
    const kind = o.aux & 3;
    if (o.aux & 4 != 0) e.k64(o.imm) else {
        e.get(cm.localGpr(o.e));
        e.k64(o.sz - 1);
        e.op(W.i64_and);
    }
    e.set(lt1);
    e.get(cm.localGpr(o.d));
    maskTop(e, o.sz);
    e.set(lt0);
    btCore(e, kind);
    if (kind == 0) return;
    e.get(lt0);
    cm.setGprSized(e, o.d, o.sz);
}

fn emitBtMem(e: *Emit, o: Op, at: At) void {
    const kind: u8 = (o.d >> 5) & 3;
    const size: u64 = o.sz >> 3;
    const write = kind != 0;
    var off: u64 = 0;
    if (o.aux & 0x80 != 0) {
        const address = ops.immediateMemAddress(o, nextPc(o, at), e.x.is_compat);
        off = if (write) mem.storeOperand(e, address, at, size) else mem.vecOperand(e, address, at, size, 0);
        e.k64(ops.memoryImmediate(o) & (o.sz - 1));
        e.set(lt1);
    } else {
        // 64-bit mode: the operand moves by the signed offset's words.
        const offset = cm.localGpr(o.d & 15);
        const log: u6 = std.math.log2_int(u8, o.sz);
        mem.emitVaRaw(e, o, cm.l_va);
        e.get(cm.l_va);
        e.get(offset);
        sextTop(e, o.sz);
        e.k64(log);
        e.op(W.i64_shr_s);
        e.k64(log - 3);
        e.op(W.i64_shl);
        e.op(W.i64_add);
        e.set(cm.l_va);
        mem.accessVa(e, at, ops.memSegment(o), size, write);
        e.get(offset);
        e.k64(o.sz - 1);
        e.op(W.i64_and);
        e.set(lt1);
    }
    loadVia(e, size, off);
    e.get(l_value);
    e.set(lt0);
    btCore(e, kind);
    if (!write) return;
    e.get(lt0);
    e.set(l_value);
    storeVia(e, size, off);
}
