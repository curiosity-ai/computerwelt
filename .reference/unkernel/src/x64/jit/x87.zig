// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa
//
// x87 instructions in compiled code. They stay generic ops in the decoded
// tier (the reference executor runs them from their packed decode); compiled
// code recognises their forms from that packing (`form`) and runs them
// without the generic call's fetch, decode and dispatch:
//
// - Every non-control form first tests that all six x87 exceptions are
//   masked (none can then be pending: no #MF, no precise rollback, ES and B
//   stay clear); else it hands back, and the decoded tier runs the
//   reference. The test is made once per member until something may change
//   FCW (a generic op, FLDCW).
// - A memory operand's checks (segment, alignment, TLB) come next and hand
//   back before anything changes, as other memory ops'.
// - The operation itself is inline integer code on the x87 state in memory
//   for the hot forms (`fast`), with exact results for every value the fast
//   path accepts; anything else (special operands, stack faults, other
//   precision or rounding where the fast path needs them) and all other
//   forms call opexec.jitX87, which runs the reference's own code for the
//   form (x87.memData, x87.regOp) on the operand's host address. The fast
//   path has the loads (FLD, FILD m16/m32/m64, constants 0 and 1), the
//   stores (FST/FSTP m32/m64/m80 and st(i)), FXCH, FCHS, FABS, the compares
//   (FCOM*, FUCOM*, FCOMI*, FUCOMI*, FTST) and FADD/FSUB/FSUBR/FMUL of
//   normal numbers with normal results; FDIV, FSQRT, the integer stores,
//   FPREM, FRNDINT, FSCALE, FXAM and the transcendentals always call.
// - Then FIP, FOP and FDP are written as the reference writes them.
//
// The control forms FNSTSW, FNSTCW, FLDCW, FNCLEX and FNINIT are inline in
// full. The environment, save and BCD forms and 16-bit addressing stay
// generic.
const std = @import("std");
const ops = @import("../ops.zig");
const state = @import("../state.zig");
const x87 = @import("../x87.zig");
const opexec = @import("../opexec.zig");
const jc = @import("../../emu/jitcore.zig");
const jit = @import("emit.zig");
const cm = @import("common.zig");
const Op = ops.Op;
const Use = jit.Use;
const Emit = jit.Emit;
const At = jit.At;
const W = jc.W;

pub const Ext = struct {
    /// This member has tested FCW's exception masks on its main path, and
    /// nothing since may have changed them.
    masked: bool = false,
};

const R = state.Regs;
const cw_off: u64 = @offsetOf(R, "fpu_cw");
const sw_off: u64 = @offsetOf(R, "fpu_sw");
const tw_off: u64 = @offsetOf(R, "fpu_tw");
const fop_off: u64 = @offsetOf(R, "fpu_fop");
const fip_off: u64 = @offsetOf(R, "fpu_rip");
const fdp_off: u64 = @offsetOf(R, "fpu_rdp");
const st_off: u64 = @offsetOf(R, "st");

comptime {
    std.debug.assert(@sizeOf(state.StReg) == 16 and @offsetOf(state.StReg, "sig") == 0 and @offsetOf(state.StReg, "exp") == 8);
}

const l_host = cm.l_u;
const l_sw = cm.l_u + 1;
const l_cw = cm.l_u + 2;

pub const Kind = enum {
    /// a register form, through opexec.jitX87
    reg,
    /// a memory form of x87.isMemoryData, through opexec.jitX87
    mem,
    fnstsw_ax,
    fnstsw_m,
    fnstcw_m,
    fldcw_m,
    fnclex,
    fninit,
};

pub const Form = struct {
    kind: Kind,
    op: u8,
    modrm: u8,
    /// memory operand bytes
    size: u8 = 0,
    write: bool = false,
    /// FCOMI, FUCOMI and their popping forms write ZF, PF, CF, OF, SF, AF;
    /// FCMOVcc reads the flags.
    flags_write: bool = false,
    flags_read: bool = false,
};

fn memSize(op: u8, reg: u3) u8 {
    return switch (op) {
        0xd8, 0xda, 0xd9 => 4,
        0xdc => 8,
        0xde => 2,
        0xdb => if (reg <= 3) 4 else 10,
        0xdd => 8,
        0xdf => if (reg <= 3) 2 else 8,
        else => unreachable,
    };
}

fn memWrites(op: u8, reg: u3) bool {
    return switch (op) {
        0xd9 => reg == 2 or reg == 3,
        0xdb, 0xdf => reg == 1 or reg == 2 or reg == 3 or reg == 7,
        0xdd => reg >= 1 and reg <= 3,
        else => false,
    };
}

/// The instruction a generic op packs, if it is an x87 form compiled code
/// runs (its displacement and immediate read as zero).
fn packedInsn(o: Op) ?@import("../decode.zig").Insn {
    if (o.h != .generic) return null;
    const zero: [16]u8 = @splat(0);
    const insn = ops.unpackGeneric(o, &zero) orelse return null;
    if (insn.is_vex or insn.map != .one or insn.op < 0xd8 or insn.op > 0xdf or !insn.has_modrm or insn.p_lock) return null;
    return insn;
}

pub fn form(o: Op) ?Form {
    const insn = packedInsn(o) orelse return null;
    const op = insn.op;
    const modrm = insn.modrm;
    const reg: u3 = @truncate(modrm >> 3);
    if (insn.isReg()) {
        if (!x87.validRegister(op, modrm)) return null;
        if (op == 0xdf and modrm == 0xe0) return .{ .kind = .fnstsw_ax, .op = op, .modrm = modrm };
        if (op == 0xdb and modrm == 0xe2) return .{ .kind = .fnclex, .op = op, .modrm = modrm };
        if (op == 0xdb and modrm == 0xe3) return .{ .kind = .fninit, .op = op, .modrm = modrm };
        if (x87.controlRegister(op, modrm)) return null;
        return .{
            .kind = .reg,
            .op = op,
            .modrm = modrm,
            .flags_write = (op == 0xdb or op == 0xdf) and (reg == 5 or reg == 6),
            .flags_read = (op == 0xda or op == 0xdb) and reg <= 3,
        };
    }
    // (16-bit addressing: no memory op encodes it)
    if (insn.addr_size == 16) return null;
    _ = ops.memOperand(insn, 0) orelse return null;
    if (x87.isMemoryData(op, reg)) return .{ .kind = .mem, .op = op, .modrm = modrm, .size = memSize(op, reg), .write = memWrites(op, reg) };
    if (op == 0xd9 and reg == 5) return .{ .kind = .fldcw_m, .op = op, .modrm = modrm, .size = 2 };
    if (op == 0xd9 and reg == 7) return .{ .kind = .fnstcw_m, .op = op, .modrm = modrm, .size = 2, .write = true };
    if (op == 0xdd and reg == 7) return .{ .kind = .fnstsw_m, .op = op, .modrm = modrm, .size = 2, .write = true };
    return null;
}

pub fn usage(o: Op) ?Use {
    const f = form(o) orelse return null;
    if (f.size != 0) {
        const insn = packedInsn(o).?;
        // A memory operand may hand back, and its alignment check reads AC.
        return jit.mem.memAddrUse(ops.memOperand(insn, 0).?).with(.{ .flags_read = true });
    }
    return switch (f.kind) {
        .fnstsw_ax => .{ .read = cm.xbit(state.RAX), .write = cm.xbit(state.RAX) },
        else => .{ .flags_read = f.flags_read or f.flags_write, .flags_write = f.flags_write },
    };
}

pub fn beginMember(e: *Emit) void {
    e.x.x87 = .{};
}

/// After a generic op, which may have changed FCW.
pub fn cwChanged(e: *Emit) void {
    e.x.x87.masked = false;
}

fn base(e: *Emit) void {
    cm.xAddr(e);
}

/// Hand back unless every x87 exception is masked.
fn guard(e: *Emit, at: At) void {
    if (e.x.x87.masked) return;
    base(e);
    e.mem(W.i64_load16_u, 1, cw_off);
    e.k64(0x3f);
    e.op(W.i64_and);
    e.k64(0x3f);
    e.op(W.i64_ne);
    e.open(W.@"if", W.void_t);
    e.handBack(at.k, at.pc);
    e.close();
    e.x.x87.masked = true;
}

/// l_sw: ES and B set exactly when an unmasked exception is pending under
/// the control word in `cw` (what `exec` does after a control form).
fn errorSummary(e: *Emit, cw: u32) void {
    e.get(l_sw);
    e.k64(0xffff & ~@as(u64, 0x8080));
    e.op(W.i64_and);
    e.get(l_sw);
    e.get(cw);
    e.k64(~@as(u64, 0));
    e.op(W.i64_xor);
    e.op(W.i64_and);
    e.k64(0x3f);
    e.op(W.i64_and);
    e.k64(0);
    e.op(W.i64_ne);
    e.op(W.i64_ext_u);
    e.k64(0x8080);
    e.op(W.i64_mul);
    e.op(W.i64_or);
    e.set(l_sw);
}

fn loadField(e: *Emit, off: u64, l: u32) void {
    base(e);
    e.mem(W.i64_load16_u, 1, off);
    e.set(l);
}

fn storeField(e: *Emit, off: u64, l: u32) void {
    base(e);
    e.get(l);
    e.mem(W.i64_store16, 1, off);
}

/// The operand's checks; its host address in l_host (l_va its linear
/// address, which FDP takes).
fn operand(e: *Emit, mo: Op, at: At, f: Form) void {
    const off = if (f.write) jit.mem.storeOperand(e, mo, at, f.size) else jit.mem.vecOperand(e, mo, at, f.size, 0);
    if (e.mem32) e.op(W.i64_ext_u);
    if (off != 0) {
        e.k64(off);
        e.op(W.i64_add);
    }
    e.set(l_host);
}

/// FIP, FOP and FDP, as `exec` writes them after a non-control form.
fn pointers(e: *Emit, at: At, f: Form, mo: Op) void {
    var fip = jit.branch.stripKey(at.pc);
    if (e.x.is_compat) fip &= 0xffff_ffff;
    base(e);
    e.k64(fip);
    e.mem(W.i64_store, 3, fip_off);
    base(e);
    e.k64((@as(u64, f.op & 7) << 8) | f.modrm);
    e.mem(W.i64_store16, 1, fop_off);
    if (f.size != 0) {
        const seg = ops.memSegment(mo);
        if (seg == 5 or seg == 6) {
            // The offset plus the FS or GS base, not wrapped to 32 bits in
            // compatibility mode (d.effectiveAddressRaw); l_va is wrapped.
            const compat = e.x.is_compat;
            e.x.is_compat = false;
            jit.mem.emitVaRaw(e, mo, cm.l_t);
            e.x.is_compat = compat;
            base(e);
            e.get(cm.l_t);
        } else {
            base(e);
            e.get(cm.l_va);
        }
        e.mem(W.i64_store, 3, fdp_off);
    }
}

/// opexec.jitX87 for form `f` (its operand's host address in l_host).
fn call(e: *Emit, at: At, f: Form) void {
    e.get(jc.l_x);
    e.get(jc.l_cpu);
    e.k64(@as(u64, f.op) | (@as(u64, f.modrm) << 8));
    if (f.size != 0) e.get(l_host) else e.k64(0);
    e.callTable(@intFromPtr(&opexec.jitX87));
    e.op(W.i64_eqz);
    e.op(W.i32_eqz);
    e.open(W.@"if", W.void_t);
    e.handBack(at.k, at.pc);
    e.close();
}

pub fn emit(e: *Emit, o: Op, at: At, f: Form, raw: [*]const u8) void {
    const insn = ops.unpackGeneric(o, raw).?;
    var next = jit.branch.stripKey(jit.nextPc(o, at.pc));
    if (e.x.is_compat) next &= 0xffff_ffff;
    const mo: Op = if (f.size != 0) ops.memOperand(insn, next).? else undefined;
    switch (f.kind) {
        .fnstsw_ax => {
            loadField(e, sw_off, l_sw);
            e.get(l_sw);
            cm.setGprSized(e, state.RAX, 16);
            loadField(e, cw_off, l_cw);
            errorSummary(e, l_cw);
            storeField(e, sw_off, l_sw);
        },
        .fnstsw_m, .fnstcw_m => {
            operand(e, mo, at, f);
            loadField(e, sw_off, l_sw);
            loadField(e, cw_off, l_cw);
            e.get(l_host);
            e.addr();
            e.get(if (f.kind == .fnstsw_m) l_sw else l_cw);
            e.mem(W.i64_store16, 0, 0);
            errorSummary(e, l_cw);
            storeField(e, sw_off, l_sw);
        },
        .fldcw_m => {
            guard(e, at);
            operand(e, mo, at, f);
            e.get(l_host);
            e.addr();
            e.mem(W.i64_load16_u, 0, 0);
            e.k64(0x1f3f);
            e.op(W.i64_and);
            e.k64(0x40);
            e.op(W.i64_or);
            e.set(l_cw);
            storeField(e, cw_off, l_cw);
            loadField(e, sw_off, l_sw);
            errorSummary(e, l_cw);
            storeField(e, sw_off, l_sw);
            e.x.x87.masked = false;
        },
        .fninit => {
            // x87.initState; nothing can be pending after it
            inline for (.{ .{ cw_off, 0x037f, W.i64_store16 }, .{ sw_off, 0, W.i64_store16 }, .{ tw_off, 0xffff, W.i64_store16 }, .{ fop_off, 0, W.i64_store16 }, .{ fip_off, 0, W.i64_store }, .{ fdp_off, 0, W.i64_store } }) |fld| {
                base(e);
                e.k64(fld[1]);
                e.mem(fld[2], if (fld[2] == W.i64_store) 3 else 1, fld[0]);
            }
            e.x.x87.masked = true;
        },
        .fnclex => {
            loadField(e, sw_off, l_sw);
            e.get(l_sw);
            e.k64(0x7f00);
            e.op(W.i64_and);
            e.set(l_sw);
            storeField(e, sw_off, l_sw);
        },
        .reg, .mem => {
            guard(e, at);
            if (f.size != 0) operand(e, mo, at, f);
            if (f.flags_read or f.flags_write) {
                // The reference reads and writes RFLAGS in memory.
                jit.alu.exactNow(e);
                base(e);
                e.get(cm.l_rflags);
                e.mem(W.i64_store, 3, cm.rflags_off);
            }
            if (fastKind(f)) |fk| {
                e.open(W.block, W.void_t);
                const out = e.nest;
                e.open(W.block, W.void_t);
                const slow = e.nest;
                fast(e, f, fk, slow);
                e.op(W.br);
                e.uleb(e.nest - out);
                e.close();
                call(e, at, f);
                e.close();
            } else call(e, at, f);
            if (f.flags_write) {
                base(e);
                e.mem(W.i64_load, 3, cm.rflags_off);
                e.set(cm.l_rflags);
            }
            pointers(e, at, f, mo);
        },
    }
    if (at.k + 1 == at.b.n) e.exit(jit.nextPc(o, at.pc), jc.code_done);
}

// ---- inline fast paths ---------------------------------------------------
//
// Each reads the x87 state into locals, takes the slow path (the call) on
// anything it does not handle before it writes anything, and else commits:
// the registers it changes, the tag word and the status word (C1 cleared as
// every non-control form clears it; TOP; PE and C1 of a rounded store).

const Fast = enum {
    fld_m32,
    fld_m64,
    fld_m80,
    fild_m16,
    fild_m32,
    fild_m64,
    fld_st,
    fldz,
    fld1,
    fst_st,
    fstp_st,
    fxch,
    fchs,
    fabs,
    fst_m32,
    fstp_m32,
    fst_m64,
    fstp_m64,
    fstp_m80,
    /// FCOM, FCOMP, FUCOM, FUCOMP st(i); FCOMPP, FUCOMPP; FTST; FCOM(P) m32/m64
    fcom,
    /// FCOMI, FUCOMI, FCOMIP, FUCOMIP
    fcomi,
    /// FADD, FMUL, FSUB, FSUBR: ST0 op= ST(i) (D8), ST(i) op= ST0 (DC,
    /// and DE with a pop), ST0 op= m32 (D8) or m64 (DC)
    arith,
};

fn fastKind(f: Form) ?Fast {
    const reg: u3 = @truncate(f.modrm >> 3);
    if (f.kind == .mem) return switch (f.op) {
        0xd9 => switch (reg) {
            0 => .fld_m32,
            2 => .fst_m32,
            3 => .fstp_m32,
            else => null,
        },
        0xdd => switch (reg) {
            0 => .fld_m64,
            2 => .fst_m64,
            3 => .fstp_m64,
            else => null,
        },
        0xdb => switch (reg) {
            0 => .fild_m32,
            5 => .fld_m80,
            7 => .fstp_m80,
            else => null,
        },
        0xdf => switch (reg) {
            0 => .fild_m16,
            5 => .fild_m64,
            else => null,
        },
        0xd8, 0xdc => switch (reg) {
            2, 3 => .fcom,
            0, 1, 4, 5 => .arith,
            else => null,
        },
        else => null,
    };
    const m = f.modrm;
    return switch (f.op) {
        0xd8 => switch (reg) {
            2, 3 => .fcom,
            0, 1, 4, 5 => .arith,
            else => null,
        },
        0xdc => switch (reg) {
            0, 1, 4, 5 => .arith,
            else => null,
        },
        0xd9 => switch (m) {
            0xc0...0xc7 => .fld_st,
            0xc8...0xcf => .fxch,
            0xe0 => .fchs,
            0xe1 => .fabs,
            0xe4 => .fcom,
            0xe8 => .fld1,
            0xee => .fldz,
            else => null,
        },
        0xdd => switch (reg) {
            2 => .fst_st,
            3 => .fstp_st,
            4, 5 => .fcom,
            else => null,
        },
        0xde => if (m == 0xd9) .fcom else switch (reg) {
            0, 1, 4, 5 => .arith,
            else => null,
        },
        0xda => if (m == 0xe9) .fcom else null,
        0xdb, 0xdf => if (reg == 5 or reg == 6) .fcomi else null,
        else => null,
    };
}

const l_top = cm.l_u + 3;
const l_tw = cm.l_u + 4;
const l_p = cm.l_u + 5;
const l_q = cm.l_u + 6;
const l_tag = cm.l_u + 7;
const l_a = cm.l_t;
const l_b = cm.l_t + 1;
const l_c = cm.l_t + 2;
const l_d = cm.l_t + 3;
const l_f = cm.l_t + 4;
const l_g = cm.l_t + 5;
const l_h = cm.l_t + 6;
const l_k = cm.l_t + 7;

/// Branch to the slow path if the i32 on the stack is nonzero.
fn slowIf(e: *Emit, slow: u32) void {
    e.op(W.br_if);
    e.uleb(e.nest - slow);
}

/// l_sw (C1 cleared), l_top, l_tw.
fn loadState(e: *Emit) void {
    loadField(e, sw_off, l_sw);
    e.get(l_sw);
    e.k64(0xffff & ~@as(u64, 0x200));
    e.op(W.i64_and);
    e.set(l_sw);
    e.get(l_sw);
    e.k64(11);
    e.op(W.i64_shr_u);
    e.k64(7);
    e.op(W.i64_and);
    e.set(l_top);
    loadField(e, tw_off, l_tw);
}

/// dst = the byte offset of st(i)'s physical register in `st`.
fn phys(e: *Emit, i: u8, dst: u32) void {
    e.get(l_top);
    if (i != 0) {
        e.k64(i);
        e.op(W.i64_add);
        e.k64(7);
        e.op(W.i64_and);
    }
    e.k64(4);
    e.op(W.i64_shl);
    e.set(dst);
}

/// The tag of the physical register at byte offset `p` (i64).
fn tagOf(e: *Emit, p: u32) void {
    e.get(l_tw);
    e.get(p);
    e.k64(3);
    e.op(W.i64_shr_u);
    e.op(W.i64_shr_u);
    e.k64(3);
    e.op(W.i64_and);
}

/// Slow path unless register `p` is empty (`empty`) or not empty.
fn need(e: *Emit, p: u32, empty: bool, slow: u32) void {
    tagOf(e, p);
    e.k64(3);
    e.op(if (empty) W.i64_ne else W.i64_eq);
    slowIf(e, slow);
}

/// l_tw: register `p`'s tag = the i64 left on the stack by `pushTag`.
fn setTag(e: *Emit, p: u32, comptime pushTag: fn (*Emit) void) void {
    e.get(l_tw);
    e.k64(3);
    e.get(p);
    e.k64(3);
    e.op(W.i64_shr_u);
    e.op(W.i64_shl);
    e.k64(~@as(u64, 0));
    e.op(W.i64_xor);
    e.op(W.i64_and);
    pushTag(e);
    e.get(p);
    e.k64(3);
    e.op(W.i64_shr_u);
    e.op(W.i64_shl);
    e.op(W.i64_or);
    e.set(l_tw);
}

fn tagLocal(e: *Emit) void {
    e.get(l_tag);
}

fn tagEmpty(e: *Emit) void {
    e.k64(3);
}

fn regAddr(e: *Emit, p: u32) void {
    cm.xAddr(e);
    e.get(p);
    if (e.mem32) {
        e.op(W.i32_wrap);
        e.op(W.i32_add);
    } else e.op(W.i64_add);
}

fn loadReg(e: *Emit, p: u32, sig: u32, exp: u32) void {
    regAddr(e, p);
    e.mem(W.i64_load, 3, st_off);
    e.set(sig);
    regAddr(e, p);
    e.mem(W.i64_load16_u, 1, st_off + 8);
    e.set(exp);
}

fn storeReg(e: *Emit, p: u32, sig: u32, exp: u32) void {
    regAddr(e, p);
    e.get(sig);
    e.mem(W.i64_store, 3, st_off);
    regAddr(e, p);
    e.get(exp);
    e.mem(W.i64_store16, 1, st_off + 8);
}

/// l_sw's TOP = (l_top + delta) & 7.
fn moveTop(e: *Emit, delta: u8) void {
    e.get(l_sw);
    e.k64(0xffff & ~@as(u64, 0x3800));
    e.op(W.i64_and);
    e.get(l_top);
    e.k64(delta);
    e.op(W.i64_add);
    e.k64(7);
    e.op(W.i64_and);
    e.k64(11);
    e.op(W.i64_shl);
    e.op(W.i64_or);
    e.set(l_sw);
}

fn commit(e: *Emit) void {
    storeField(e, sw_off, l_sw);
    storeField(e, tw_off, l_tw);
}

/// Push l_a (significand) and l_b (exponent) with tag l_tag: register
/// l_p (st(7), the new top) must be empty.
fn pushCommit(e: *Emit) void {
    storeReg(e, l_p, l_a, l_b);
    setTag(e, l_p, tagLocal);
    moveTop(e, 7);
    commit(e);
}

/// Pop: the top register empty, TOP + 1.
fn popTop(e: *Emit) void {
    phys(e, 0, l_q);
    setTag(e, l_q, tagEmpty);
    moveTop(e, 1);
}

/// l_tag = x87.classifyTag(l_a, l_b): the tag the reference gives a value
/// it writes (setSt, pushSt), whatever the tag word said before.
fn classify(e: *Emit) void {
    classifyOf(e, l_a, l_b, l_tag);
}

fn classifyOf(e: *Emit, sig: u32, exp: u32, dst: u32) void {
    // exponent 0x7fff or no integer bit: 2, else 0
    e.k64(2);
    e.k64(0);
    e.get(exp);
    e.k64(0x7fff);
    e.op(W.i64_and);
    e.k64(0x7fff);
    e.op(W.i64_eq);
    e.get(sig);
    e.k64(0);
    e.op(W.i64_ge_s);
    e.op(W.i32_or);
    e.op(W.select);
    // exponent 0: 1 for a zero, else 2
    e.k64(2);
    e.get(sig);
    e.op(W.i64_eqz);
    e.op(W.i64_ext_u);
    e.op(W.i64_sub);
    e.get(exp);
    e.k64(0x7fff);
    e.op(W.i64_and);
    e.k64(0);
    e.op(W.i64_ne);
    e.op(W.select);
    e.set(dst);
}

fn loadHost(e: *Emit, opc: u8) void {
    e.get(l_host);
    e.addr();
    e.mem(opc, 0, 0);
}

/// FLD m32 (`bits` 32) or m64: l_a/l_b/l_tag from the value in l_c, a
/// normal number or a zero (else the slow path: denormals, infinities and
/// NaNs, which report exceptions).
fn fromFloat(e: *Emit, bits: u7, slow: u32) void {
    const mbits: u7 = if (bits == 32) 23 else 52;
    const emax: u64 = if (bits == 32) 0xff else 0x7ff;
    const bias: u64 = if (bits == 32) 127 else 1023;
    // l_d = biased exponent, l_f = zero (i64 0/1)
    e.get(l_c);
    e.k64(mbits);
    e.op(W.i64_shr_u);
    e.k64(emax);
    e.op(W.i64_and);
    e.set(l_d);
    e.get(l_c);
    e.k64(65 - @as(u64, bits));
    e.op(W.i64_shl);
    e.op(W.i64_eqz);
    e.op(W.i64_ext_u);
    e.set(l_f);
    e.get(l_f);
    e.op(W.i64_eqz);
    e.get(l_d);
    e.k64(1);
    e.op(W.i64_sub);
    e.k64(emax - 1);
    e.op(W.i64_ge_u);
    e.op(W.i32_and);
    slowIf(e, slow);
    // significand: the integer bit and the fraction, or 0
    e.get(l_c);
    e.k64(64 - @as(u64, mbits) - 1);
    e.op(W.i64_shl);
    e.k64(@as(u64, 1) << 63);
    e.op(W.i64_or);
    e.k64(0);
    e.get(l_f);
    e.op(W.i64_eqz);
    e.op(W.select);
    e.set(l_a);
    // exponent: sign << 15 | (e + 16383 - bias), or the sign alone
    e.get(l_c);
    e.k64(bits - 1);
    e.op(W.i64_shr_u);
    e.k64(1);
    e.op(W.i64_and);
    e.k64(15);
    e.op(W.i64_shl);
    e.get(l_d);
    e.k64(16383 - bias);
    e.op(W.i64_add);
    e.k64(0);
    e.get(l_f);
    e.op(W.i64_eqz);
    e.op(W.select);
    e.op(W.i64_or);
    e.set(l_b);
    e.get(l_f);
    e.set(l_tag);
}

/// FILD: l_a/l_b/l_tag from the signed integer in l_c.
fn fromInt(e: *Emit) void {
    // l_d = sign (0 or -1), l_f = magnitude
    e.get(l_c);
    e.k64(63);
    e.op(W.i64_shr_s);
    e.set(l_d);
    e.get(l_c);
    e.get(l_d);
    e.op(W.i64_xor);
    e.get(l_d);
    e.op(W.i64_sub);
    e.set(l_f);
    e.get(l_f);
    e.get(l_f);
    e.op(W.i64_clz);
    e.set(l_g);
    e.get(l_g);
    e.op(W.i64_shl);
    e.set(l_a);
    e.get(l_d);
    e.k64(0x8000);
    e.op(W.i64_and);
    e.k64(16383 + 63);
    e.get(l_g);
    e.op(W.i64_sub);
    e.k64(0);
    e.get(l_c);
    e.k64(0);
    e.op(W.i64_ne);
    e.op(W.select);
    e.op(W.i64_or);
    e.set(l_b);
    e.get(l_c);
    e.op(W.i64_eqz);
    e.op(W.i64_ext_u);
    e.set(l_tag);
}

/// i64 1 if the value rounds away (x87.roundInc80): sign in l_d (0/1),
/// discarded bits in l_f, the kept value's low bit in l_g, `half` the
/// discarded bits' half; rounding control in l_cw bits 10-11.
fn roundInc(e: *Emit, half: u64) void {
    // nearest even: rem > half or (rem == half and lsb)
    e.get(l_f);
    e.k64(half);
    e.op(W.i64_gt_u);
    e.get(l_f);
    e.k64(half);
    e.op(W.i64_eq);
    e.get(l_g);
    e.op(W.i32_wrap);
    e.op(W.i32_and);
    e.op(W.i32_or);
    e.op(W.i64_ext_u);
    // down: negative and inexact; up: positive and inexact
    e.get(l_d);
    e.get(l_d);
    e.k64(1);
    e.op(W.i64_xor);
    e.get(l_cw);
    e.k64(1 << 10);
    e.op(W.i64_and);
    e.k64(0);
    e.op(W.i64_ne);
    e.op(W.select);
    e.get(l_f);
    e.k64(0);
    e.op(W.i64_ne);
    e.op(W.i64_ext_u);
    e.op(W.i64_and);
    // RC 0: nearest; 1 down, 2 up; 3 toward zero
    e.get(l_cw);
    e.k64(0xc00);
    e.op(W.i64_and);
    e.op(W.i64_eqz);
    e.op(W.select);
    e.k64(0);
    e.get(l_cw);
    e.k64(0xc00);
    e.op(W.i64_and);
    e.k64(0xc00);
    e.op(W.i64_ne);
    e.op(W.select);
}

/// FST m32/m64 of ST0 (l_a, l_b, tag l_tag 0 or 1): the stored bits in l_c
/// and l_sw's PE and C1; else the slow path (results out of the format's
/// normal range).
fn toFloat(e: *Emit, bits: u7, slow: u32) void {
    const mbits: u7 = if (bits == 32) 23 else 52;
    const emax: u64 = if (bits == 32) 0xff else 0x7ff;
    const bias: u64 = if (bits == 32) 127 else 1023;
    const drop: u7 = 63 - mbits;
    // l_d sign, l_h biased exponent of the format
    e.get(l_b);
    e.k64(15);
    e.op(W.i64_shr_u);
    e.set(l_d);
    e.get(l_b);
    e.k64(0x7fff);
    e.op(W.i64_and);
    e.k64(16383 - bias);
    e.op(W.i64_sub);
    e.set(l_h);
    // a normal number outside the format's normal exponents: slow
    e.get(l_tag);
    e.op(W.i64_eqz);
    e.get(l_h);
    e.k64(1);
    e.op(W.i64_sub);
    e.k64(emax - 1);
    e.op(W.i64_ge_u);
    e.op(W.i32_and);
    slowIf(e, slow);
    // Start with the truncated absolute value. Signed zero has no fraction.
    e.get(l_h);
    e.k64(mbits);
    e.op(W.i64_shl);
    e.get(l_a);
    e.k64(drop);
    e.op(W.i64_shr_u);
    e.k64((@as(u64, 1) << @intCast(mbits)) - 1);
    e.op(W.i64_and);
    e.op(W.i64_or);
    e.k64(0);
    e.get(l_tag);
    e.op(W.i64_eqz);
    e.op(W.select);
    e.set(l_k);
    // An exact store needs neither the rounding mode nor a status
    // update. An inexact store may carry into the exponent.
    e.get(l_a);
    e.k64((@as(u64, 1) << @intCast(drop)) - 1);
    e.op(W.i64_and);
    e.tee(l_f);
    e.k64(0);
    e.op(W.i64_ne);
    e.open(W.@"if", W.void_t);
    loadField(e, cw_off, l_cw);
    e.get(l_a);
    e.k64(drop);
    e.op(W.i64_shr_u);
    e.k64(1);
    e.op(W.i64_and);
    e.set(l_g);
    e.get(l_k);
    roundInc(e, @as(u64, 1) << @intCast(drop - 1));
    e.tee(l_q);
    e.op(W.i64_add);
    e.set(l_k);
    // overflow to the format's infinity: slow
    e.get(l_k);
    e.k64(mbits);
    e.op(W.i64_shr_u);
    e.k64(emax);
    e.op(W.i64_eq);
    slowIf(e, slow);
    e.get(l_sw);
    e.k64(0x20);
    e.op(W.i64_or);
    e.get(l_q);
    e.k64(9);
    e.op(W.i64_shl);
    e.op(W.i64_or);
    e.set(l_sw);
    e.close();
    e.get(l_k);
    e.get(l_d);
    e.k64(bits - 1);
    e.op(W.i64_shl);
    e.op(W.i64_or);
    e.set(l_c);
}

/// Slow path unless the tag in l_tag is 0 or 1 (a normal number or a zero).
fn needOrdinary(e: *Emit, slow: u32) void {
    e.get(l_tag);
    e.k64(1);
    e.op(W.i64_gt_u);
    slowIf(e, slow);
}

/// The compare of ST0 (l_a, l_b) with l_c, l_d (normal numbers or zeros):
/// l_f = equal, l_g = less (i64 0/1).
fn compare(e: *Emit) void {
    // magnitudes: exponent then significand
    e.get(l_b);
    e.k64(0x7fff);
    e.op(W.i64_and);
    e.set(l_h);
    e.get(l_d);
    e.k64(0x7fff);
    e.op(W.i64_and);
    e.set(l_k);
    // needOrdinary excludes special encodings. Normals must have the
    // same sign as well as magnitude, but +0 and -0 compare equal.
    e.get(l_b);
    e.get(l_d);
    e.op(W.i64_eq);
    e.get(l_a);
    e.op(W.i64_eqz);
    e.op(W.i32_or);
    e.get(l_a);
    e.get(l_c);
    e.op(W.i64_eq);
    e.op(W.i32_and);
    e.op(W.i64_ext_u);
    e.set(l_f);
    // |a| < |b|
    e.get(l_a);
    e.get(l_c);
    e.op(W.i64_lt_u);
    e.get(l_h);
    e.get(l_k);
    e.op(W.i64_lt_u);
    e.get(l_h);
    e.get(l_k);
    e.op(W.i64_eq);
    e.op(W.select);
    e.op(W.i64_ext_u);
    // signs differ: a's sign; else a's sign ^ |a| < |b|
    e.get(l_b);
    e.k64(15);
    e.op(W.i64_shr_u);
    e.op(W.i64_xor);
    e.get(l_b);
    e.k64(15);
    e.op(W.i64_shr_u);
    e.get(l_b);
    e.get(l_d);
    e.op(W.i64_xor);
    e.k64(0x8000);
    e.op(W.i64_and);
    e.op(W.i64_eqz);
    e.op(W.select);
    e.get(l_f);
    e.op(W.i64_eqz);
    e.op(W.i64_ext_u);
    e.op(W.i64_and);
    e.set(l_g);
}

fn fast(e: *Emit, f: Form, fk: Fast, slow: u32) void {
    const i: u8 = f.modrm & 7;
    const reg: u3 = @truncate(f.modrm >> 3);
    loadState(e);
    switch (fk) {
        .fld_m32, .fld_m64, .fld_m80, .fild_m16, .fild_m32, .fild_m64, .fldz, .fld1, .fld_st => {
            phys(e, 7, l_p);
            need(e, l_p, true, slow);
            switch (fk) {
                .fld_m32 => {
                    loadHost(e, W.i64_load32_u);
                    e.set(l_c);
                    fromFloat(e, 32, slow);
                },
                .fld_m64 => {
                    loadHost(e, W.i64_load);
                    e.set(l_c);
                    fromFloat(e, 64, slow);
                },
                .fld_m80 => {
                    loadHost(e, W.i64_load);
                    e.set(l_a);
                    e.get(l_host);
                    e.addr();
                    e.mem(W.i64_load16_u, 0, 8);
                    e.set(l_b);
                    classify(e);
                },
                .fild_m16, .fild_m32, .fild_m64 => {
                    loadHost(e, switch (fk) {
                        .fild_m16 => W.i64_load16_s,
                        .fild_m32 => W.i64_load32_s,
                        else => W.i64_load,
                    });
                    e.set(l_c);
                    fromInt(e);
                },
                .fldz, .fld1 => {
                    e.k64(if (fk == .fld1) @as(u64, 1) << 63 else 0);
                    e.set(l_a);
                    e.k64(if (fk == .fld1) 0x3fff else 0);
                    e.set(l_b);
                    e.k64(if (fk == .fld1) 0 else 1);
                    e.set(l_tag);
                },
                .fld_st => {
                    phys(e, i, l_q);
                    need(e, l_q, false, slow);
                    loadReg(e, l_q, l_a, l_b);
                    classify(e);
                },
                else => unreachable,
            }
            pushCommit(e);
        },
        .fst_st, .fstp_st, .fxch, .fchs, .fabs, .fstp_m80 => {
            phys(e, 0, l_p);
            need(e, l_p, false, slow);
            loadReg(e, l_p, l_a, l_b);
            classify(e);
            switch (fk) {
                .fst_st, .fstp_st => {
                    phys(e, i, l_q);
                    storeReg(e, l_q, l_a, l_b);
                    setTag(e, l_q, tagLocal);
                    if (fk == .fstp_st) popTop(e);
                },
                .fxch => {
                    phys(e, i, l_q);
                    need(e, l_q, false, slow);
                    loadReg(e, l_q, l_c, l_d);
                    storeReg(e, l_p, l_c, l_d);
                    storeReg(e, l_q, l_a, l_b);
                    setTag(e, l_q, tagLocal);
                    classifyOf(e, l_c, l_d, l_tag);
                    setTag(e, l_p, tagLocal);
                },
                .fchs, .fabs => {
                    e.get(l_b);
                    if (fk == .fchs) {
                        e.k64(0x8000);
                        e.op(W.i64_xor);
                    } else {
                        e.k64(0x7fff);
                        e.op(W.i64_and);
                    }
                    e.set(l_b);
                    regAddr(e, l_p);
                    e.get(l_b);
                    e.mem(W.i64_store16, 1, st_off + 8);
                    setTag(e, l_p, tagLocal);
                },
                .fstp_m80 => {
                    e.get(l_host);
                    e.addr();
                    e.get(l_a);
                    e.mem(W.i64_store, 0, 0);
                    e.get(l_host);
                    e.addr();
                    e.get(l_b);
                    e.mem(W.i64_store16, 0, 8);
                    popTop(e);
                },
                else => unreachable,
            }
            commit(e);
        },
        .fst_m32, .fstp_m32, .fst_m64, .fstp_m64 => {
            const wide = fk == .fst_m64 or fk == .fstp_m64;
            phys(e, 0, l_p);
            need(e, l_p, false, slow);
            loadReg(e, l_p, l_a, l_b);
            classify(e);
            needOrdinary(e, slow);
            toFloat(e, if (wide) 64 else 32, slow);
            e.get(l_host);
            e.addr();
            e.get(l_c);
            e.mem(if (wide) W.i64_store else W.i64_store32, 0, 0);
            if (fk == .fstp_m32 or fk == .fstp_m64) popTop(e);
            commit(e);
        },
        .arith => arith(e, f, slow),
        .fcom, .fcomi => {
            phys(e, 0, l_p);
            need(e, l_p, false, slow);
            loadReg(e, l_p, l_a, l_b);
            classify(e);
            needOrdinary(e, slow);
            // the other operand: l_c, l_d
            var pops: u8 = 0;
            if (f.kind == .mem) {
                const wide = f.op == 0xdc;
                // fromFloat writes l_a, l_b, l_tag: keep ST0 in l_q, l_k
                e.get(l_a);
                e.set(l_q);
                e.get(l_b);
                e.set(l_k);
                loadHost(e, if (wide) W.i64_load else W.i64_load32_u);
                e.set(l_c);
                fromFloat(e, if (wide) 64 else 32, slow);
                e.get(l_a);
                e.set(l_c);
                e.get(l_b);
                e.set(l_d);
                e.get(l_q);
                e.set(l_a);
                e.get(l_k);
                e.set(l_b);
                if (reg == 3) pops = 1;
            } else if (f.op == 0xd9) {
                // FTST: +0
                e.k64(0);
                e.set(l_c);
                e.k64(0);
                e.set(l_d);
            } else {
                phys(e, i, l_q);
                need(e, l_q, false, slow);
                loadReg(e, l_q, l_c, l_d);
                classifyOf(e, l_c, l_d, l_tag);
                needOrdinary(e, slow);
                pops = switch (f.op) {
                    0xd8 => if (reg == 3) 1 else 0,
                    0xdd => if (reg == 5) 1 else 0,
                    0xde, 0xda => 2,
                    0xdf => 1,
                    else => 0,
                };
            }
            compare(e);
            if (fk == .fcomi) {
                // ZF = equal, CF = less; PF, OF, SF, AF clear
                base(e);
                e.get(cm.l_rflags);
                e.k64(~@as(u64, state.ZF | state.PF | state.CF | state.OF | state.SF | state.AF));
                e.op(W.i64_and);
                e.get(l_f);
                e.k64(6);
                e.op(W.i64_shl);
                e.op(W.i64_or);
                e.get(l_g);
                e.op(W.i64_or);
                e.mem(W.i64_store, 3, cm.rflags_off);
            } else {
                // C3 = equal, C2 = 0, C0 = less (C1 already clear)
                e.get(l_sw);
                e.k64(0xffff & ~@as(u64, 0x4500));
                e.op(W.i64_and);
                e.get(l_f);
                e.k64(14);
                e.op(W.i64_shl);
                e.op(W.i64_or);
                e.get(l_g);
                e.k64(8);
                e.op(W.i64_shl);
                e.op(W.i64_or);
                e.set(l_sw);
            }
            for (0..pops) |_| {
                popTop(e);
                // the next pop is of the new top
                e.get(l_top);
                e.k64(1);
                e.op(W.i64_add);
                e.k64(7);
                e.op(W.i64_and);
                e.set(l_top);
            }
            commit(e);
        },
    }
}

const m0 = cm.l_mem;
const m1 = cm.l_mem + 1;
const m2 = cm.l_mem + 2;
const m3 = cm.l_mem + 3;

/// The 128-bit product of the significands l_a and l_c: l_h high, l_k low;
/// m0 exponent, m1 sign (the operands normal numbers, exponents in l_b, l_d).
fn product(e: *Emit) void {
    const lo32: u64 = 0xffff_ffff;
    e.get(l_b);
    e.get(l_d);
    e.op(W.i64_xor);
    e.k64(15);
    e.op(W.i64_shr_u);
    e.k64(1);
    e.op(W.i64_and);
    e.set(m1);
    e.get(l_b);
    e.k64(0x7fff);
    e.op(W.i64_and);
    e.get(l_d);
    e.k64(0x7fff);
    e.op(W.i64_and);
    e.op(W.i64_add);
    e.k64(16382);
    e.op(W.i64_sub);
    e.set(m0);
    // halves: l_f a0, l_g a1, m2 b0, m3 b1
    e.get(l_a);
    e.k64(lo32);
    e.op(W.i64_and);
    e.set(l_f);
    e.get(l_a);
    e.k64(32);
    e.op(W.i64_shr_u);
    e.set(l_g);
    e.get(l_c);
    e.k64(lo32);
    e.op(W.i64_and);
    e.set(m2);
    e.get(l_c);
    e.k64(32);
    e.op(W.i64_shr_u);
    e.set(m3);
    // l_tag p00, l_q p01, l_f p10, l_g p11
    e.get(l_f);
    e.get(m2);
    e.op(W.i64_mul);
    e.set(l_tag);
    e.get(l_f);
    e.get(m3);
    e.op(W.i64_mul);
    e.set(l_q);
    e.get(l_g);
    e.get(m2);
    e.op(W.i64_mul);
    e.set(l_f);
    e.get(l_g);
    e.get(m3);
    e.op(W.i64_mul);
    e.set(l_g);
    // m2 = mid = (p00 >> 32) + (p01 & lo32) + (p10 & lo32)
    e.get(l_tag);
    e.k64(32);
    e.op(W.i64_shr_u);
    e.get(l_q);
    e.k64(lo32);
    e.op(W.i64_and);
    e.op(W.i64_add);
    e.get(l_f);
    e.k64(lo32);
    e.op(W.i64_and);
    e.op(W.i64_add);
    e.set(m2);
    e.get(l_tag);
    e.k64(lo32);
    e.op(W.i64_and);
    e.get(m2);
    e.k64(32);
    e.op(W.i64_shl);
    e.op(W.i64_or);
    e.set(l_k);
    e.get(l_g);
    e.get(l_q);
    e.k64(32);
    e.op(W.i64_shr_u);
    e.op(W.i64_add);
    e.get(l_f);
    e.k64(32);
    e.op(W.i64_shr_u);
    e.op(W.i64_add);
    e.get(m2);
    e.k64(32);
    e.op(W.i64_shr_u);
    e.op(W.i64_add);
    e.set(l_h);
    // below 2^127: one bit left
    e.get(l_h);
    e.k64(0);
    e.op(W.i64_ge_s);
    e.open(W.@"if", W.void_t);
    e.get(l_h);
    e.k64(1);
    e.op(W.i64_shl);
    e.get(l_k);
    e.k64(63);
    e.op(W.i64_shr_u);
    e.op(W.i64_or);
    e.set(l_h);
    e.get(l_k);
    e.k64(1);
    e.op(W.i64_shl);
    e.set(l_k);
    e.get(m0);
    e.k64(1);
    e.op(W.i64_sub);
    e.set(m0);
    e.close();
}

/// The sum of l_a/l_b and l_c/l_d (normal numbers) as x87.add80Controlled
/// forms it before rounding: l_h high, l_k low (normalized), m0 exponent,
/// m1 sign. The slow path for an exponent difference of 64 or more and for
/// a cancellation that leaves the high word 0 (also an exact zero).
fn sum(e: *Emit, slow: u32) void {
    // the larger magnitude first: l_h, m0 its significand and exponent
    // word, l_k, m1 the other's
    e.get(l_b);
    e.k64(0x7fff);
    e.op(W.i64_and);
    e.set(m2);
    e.get(l_d);
    e.k64(0x7fff);
    e.op(W.i64_and);
    e.set(m3);
    e.get(l_a);
    e.get(l_c);
    e.op(W.i64_lt_u);
    e.get(m2);
    e.get(m3);
    e.op(W.i64_lt_u);
    e.get(m2);
    e.get(m3);
    e.op(W.i64_eq);
    e.op(W.select);
    e.op(W.i64_ext_u);
    e.set(l_f);
    inline for (.{ .{ l_h, l_c, l_a }, .{ l_k, l_a, l_c }, .{ m0, l_d, l_b }, .{ m1, l_b, l_d } }) |t| {
        e.get(t[1]);
        e.get(t[2]);
        e.get(l_f);
        e.op(W.i32_wrap);
        e.op(W.select);
        e.set(t[0]);
    }
    // l_g: signs differ; l_f: exponent difference (slow from 64)
    e.get(m0);
    e.get(m1);
    e.op(W.i64_xor);
    e.k64(0x8000);
    e.op(W.i64_and);
    e.set(l_g);
    e.get(m0);
    e.k64(0x7fff);
    e.op(W.i64_and);
    e.get(m1);
    e.k64(0x7fff);
    e.op(W.i64_and);
    e.op(W.i64_sub);
    e.tee(l_f);
    e.k64(64);
    e.op(W.i64_ge_u);
    slowIf(e, slow);
    e.get(m0);
    e.k64(15);
    e.op(W.i64_shr_u);
    e.set(m1);
    e.get(m0);
    e.k64(0x7fff);
    e.op(W.i64_and);
    e.set(m0);
    // aligned smaller operand: m2 high, m3 low
    e.get(l_k);
    e.get(l_f);
    e.op(W.i64_shr_u);
    e.set(m2);
    e.get(l_k);
    e.k64(64);
    e.get(l_f);
    e.op(W.i64_sub);
    e.op(W.i64_shl);
    e.k64(0);
    e.get(l_f);
    e.op(W.i64_eqz);
    e.op(W.i32_eqz);
    e.op(W.select);
    e.set(m3);
    e.get(l_g);
    e.op(W.i64_eqz);
    e.open(W.@"if", W.void_t);
    {
        // same signs: l_f = big + high; a carry shifts right by one
        e.get(l_h);
        e.get(m2);
        e.op(W.i64_add);
        e.set(l_f);
        e.get(l_f);
        e.get(l_h);
        e.op(W.i64_lt_u);
        e.open(W.@"if", W.void_t);
        e.get(l_f);
        e.k64(1);
        e.op(W.i64_shr_u);
        e.k64(@as(u64, 1) << 63);
        e.op(W.i64_or);
        e.set(l_h);
        e.get(m3);
        e.k64(1);
        e.op(W.i64_shr_u);
        e.get(l_f);
        e.k64(63);
        e.op(W.i64_shl);
        e.op(W.i64_or);
        e.get(m3);
        e.k64(1);
        e.op(W.i64_and);
        e.op(W.i64_or);
        e.set(l_k);
        e.get(m0);
        e.k64(1);
        e.op(W.i64_add);
        e.set(m0);
        e.op(W.@"else");
        e.get(l_f);
        e.set(l_h);
        e.get(m3);
        e.set(l_k);
        e.close();
    }
    e.op(W.@"else");
    {
        // different signs: big - aligned, then normalize
        e.get(l_h);
        e.get(m2);
        e.op(W.i64_sub);
        e.get(m3);
        e.k64(0);
        e.op(W.i64_ne);
        e.op(W.i64_ext_u);
        e.op(W.i64_sub);
        e.set(l_h);
        e.k64(0);
        e.get(m3);
        e.op(W.i64_sub);
        e.set(l_k);
        e.get(l_h);
        e.op(W.i64_eqz);
        slowIf(e, slow);
        e.get(l_h);
        e.op(W.i64_clz);
        e.set(l_f);
        e.get(l_h);
        e.get(l_f);
        e.op(W.i64_shl);
        e.get(l_k);
        e.k64(1);
        e.op(W.i64_shr_u);
        e.k64(63);
        e.get(l_f);
        e.op(W.i64_sub);
        e.op(W.i64_shr_u);
        e.op(W.i64_or);
        e.set(l_h);
        e.get(l_k);
        e.get(l_f);
        e.op(W.i64_shl);
        e.set(l_k);
        e.get(m0);
        e.get(l_f);
        e.op(W.i64_sub);
        e.set(m0);
    }
    e.close();
}

/// x87.roundPack80Controlled of m1 (sign), m0 (exponent), l_h:l_k (the
/// significand, high bit set) for results that stay normal: l_a, l_b the
/// rounded value, l_sw's PE and C1; else the slow path (denormal results,
/// underflow, overflow).
fn round(e: *Emit, slow: u32) void {
    e.get(m0);
    e.k64(0);
    e.op(W.i64_le_s);
    slowIf(e, slow);
    loadField(e, cw_off, l_cw);
    // l_tag = bits dropped by precision control: 24 bits 40, 53 bits 11, else 0
    e.k64(40);
    e.k64(11);
    e.k64(0);
    e.get(l_cw);
    e.k64(0x300);
    e.op(W.i64_and);
    e.k64(0x200);
    e.op(W.i64_eq);
    e.op(W.select);
    e.get(l_cw);
    e.k64(0x300);
    e.op(W.i64_and);
    e.op(W.i64_eqz);
    e.op(W.select);
    e.set(l_tag);
    e.k64(1);
    e.get(l_tag);
    e.op(W.i64_shl);
    e.k64(1);
    e.op(W.i64_sub);
    e.set(l_q);
    // l_f the discarded bits as a 64-bit fraction (sticky bit 0), l_g lsb
    e.get(l_k);
    e.get(l_h);
    e.get(l_q);
    e.op(W.i64_and);
    e.k64(64);
    e.get(l_tag);
    e.op(W.i64_sub);
    e.op(W.i64_shl);
    e.get(l_k);
    e.k64(0);
    e.op(W.i64_ne);
    e.op(W.i64_ext_u);
    e.op(W.i64_or);
    e.get(l_tag);
    e.op(W.i64_eqz);
    e.op(W.select);
    e.set(l_f);
    e.get(l_h);
    e.get(l_tag);
    e.op(W.i64_shr_u);
    e.k64(1);
    e.op(W.i64_and);
    e.set(l_g);
    e.get(m1);
    e.set(l_d);
    roundInc(e, @as(u64, 1) << 63);
    e.set(m2);
    e.get(l_h);
    e.get(l_q);
    e.k64(~@as(u64, 0));
    e.op(W.i64_xor);
    e.op(W.i64_and);
    e.get(m2);
    e.get(l_tag);
    e.op(W.i64_shl);
    e.op(W.i64_add);
    e.set(l_a);
    // a carry out: 1.0 at the next exponent
    e.get(l_a);
    e.op(W.i64_eqz);
    e.open(W.@"if", W.void_t);
    e.k64(@as(u64, 1) << 63);
    e.set(l_a);
    e.get(m0);
    e.k64(1);
    e.op(W.i64_add);
    e.set(m0);
    e.close();
    e.get(m0);
    e.k64(0x7fff);
    e.op(W.i64_ge_s);
    slowIf(e, slow);
    e.get(m1);
    e.k64(15);
    e.op(W.i64_shl);
    e.get(m0);
    e.op(W.i64_or);
    e.set(l_b);
    e.get(l_sw);
    e.get(l_f);
    e.k64(0);
    e.op(W.i64_ne);
    e.op(W.i64_ext_u);
    e.k64(5);
    e.op(W.i64_shl);
    e.op(W.i64_or);
    e.get(m2);
    e.k64(9);
    e.op(W.i64_shl);
    e.op(W.i64_or);
    e.set(l_sw);
}

/// Slow path unless l_a/l_b is a normal number (classifyTag 0).
fn needNormal(e: *Emit, sig: u32, exp: u32, slow: u32) void {
    classifyOf(e, sig, exp, l_tag);
    e.get(l_tag);
    e.k64(0);
    e.op(W.i64_ne);
    slowIf(e, slow);
}

/// FADD, FMUL, FSUB, FSUBR (fastKind .arith).
fn arith(e: *Emit, f: Form, slow: u32) void {
    const i: u8 = f.modrm & 7;
    const reg: u3 = @truncate(f.modrm >> 3);
    // l_p: ST0, l_q: the other register (the destination for DC and DE)
    phys(e, 0, l_p);
    need(e, l_p, false, slow);
    if (f.kind == .mem) {
        loadHost(e, if (f.op == 0xdc) W.i64_load else W.i64_load32_u);
        e.set(l_c);
        fromFloat(e, if (f.op == 0xdc) 64 else 32, slow);
        e.get(l_tag);
        e.op(W.i64_eqz);
        e.op(W.i32_eqz);
        slowIf(e, slow);
        e.get(l_a);
        e.set(l_c);
        e.get(l_b);
        e.set(l_d);
    } else {
        phys(e, i, l_q);
        need(e, l_q, false, slow);
        loadReg(e, l_q, l_c, l_d);
        needNormal(e, l_c, l_d, slow);
    }
    loadReg(e, l_p, l_a, l_b);
    needNormal(e, l_a, l_b, slow);
    // operands in order (l_a/l_b first): /4 ST0 - x, /5 x - ST0 in every
    // form (x87.zig arithOrCompare, regOp); /0 and /1 commute.
    if (reg == 5) {
        inline for (.{ .{ l_a, l_c }, .{ l_b, l_d } }) |t| {
            e.get(t[0]);
            e.get(t[1]);
            e.set(t[0]);
            e.set(t[1]);
        }
    }
    if (reg == 1) product(e) else {
        if (reg >= 4) {
            e.get(l_d);
            e.k64(0x8000);
            e.op(W.i64_xor);
            e.set(l_d);
        }
        sum(e, slow);
    }
    round(e, slow);
    // the destination: ST0 (D8, memory) or ST(i) (product and round use
    // l_q as a scratch)
    const dst = if (f.op == 0xd8 or f.kind == .mem) l_p else l_q;
    if (dst == l_q) phys(e, i, l_q);
    storeReg(e, dst, l_a, l_b);
    e.k64(0);
    e.set(l_tag);
    setTag(e, dst, tagLocal);
    if (f.op == 0xde) popTop(e);
    commit(e);
}
