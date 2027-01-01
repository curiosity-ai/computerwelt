// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa
//
// XSAVEC and XRSTOR, generic ops in the decoded tier: a direct call of
// ctrl.jitXstate, which runs the reference's own code on an area the data
// TLB maps (it may cross a page) and otherwise returns 1, changing nothing,
// and the op hands back. glibc's i386 TLS descriptors run the pair on every
// access to a thread-local variable of a dynamically loaded module; its
// lazy binding does too, in both modes.
//
// The call works on the registers in memory: the vector registers the module
// wrote are stored first, and after XRSTOR the module's are reloaded before
// their next use (emit.zig Stale). x87 state is always in memory. Neither
// instruction reads or writes flags (the area is 64-byte aligned, so no
// access is misaligned for RFLAGS.AC).
const ops = @import("../ops.zig");
const ctrl = @import("../ctrl.zig");
const d = @import("../decode.zig");
const state = @import("../state.zig");
const jc = @import("../../emu/jitcore.zig");
const jit = @import("emit.zig");
const cm = @import("common.zig");
const Op = ops.Op;
const Use = jit.Use;
const Emit = jit.Emit;
const At = jit.At;
const W = jc.W;

pub const Form = enum { xsavec, xrstor };

/// The form generic op `o` packs, or null.
pub fn form(o: Op) ?Form {
    if (o.h != .generic) return null;
    const zero: [16]u8 = @splat(0);
    return formOf(ops.unpackGeneric(o, &zero) orelse return null);
}

fn formOf(insn: d.Insn) ?Form {
    if (insn.is_vex or insn.map != .of or insn.isReg()) return null;
    if (insn.p_66 or insn.p_f2 or insn.p_f3 or insn.p_lock) return null;
    const sub = (insn.modrm >> 3) & 7;
    const f: Form = if (insn.op == 0xc7 and sub == 4) .xsavec else if (insn.op == 0xae and sub == 5) .xrstor else return null;
    // (16-bit addressing: no memory op encodes it)
    _ = ops.memOperand(insn, 0) orelse return null;
    return f;
}

/// The address registers. The call's other registers are left out: declaring
/// all vector registers would load and store them in every block with one.
pub fn usage(o: Op) ?Use {
    _ = form(o) orelse return null;
    const zero: [16]u8 = @splat(0);
    return jit.mem.memAddrUse(ops.memOperand(ops.unpackGeneric(o, &zero).?, 0).?).with(.{ .flags_read = true });
}

pub fn emit(e: *Emit, o: Op, at: At, f: Form, raw: [*]const u8) void {
    const insn = ops.unpackGeneric(o, raw).?;
    var next = jit.branch.stripKey(at.pc) +% o.len;
    if (e.x.is_compat) next &= 0xffff_ffff;
    const address = ops.memOperand(insn, next).?;
    jit.spill(e, e.use.?.*, .{
        .gr = cm.xbit(state.RAX) | cm.xbit(state.RDX),
        .gw = 0,
        .vr = 0xffff,
        .vw = 0xffff,
        .fr = false,
        .fw = false,
        .other = false,
    });
    jit.mem.emitVaRaw(e, address, cm.l_va);
    // (the largest area: a segment limit inside it hands back)
    jit.mem.segmentCheck(e, at, ops.memSegment(address), 832, f == .xsavec);
    e.get(jc.l_x);
    e.get(jc.l_cpu);
    e.k64(@as(u64, @intFromBool(f == .xsavec)) | @as(u64, @intFromBool(insn.rexW())) << 1);
    e.get(cm.l_va);
    e.callTable(@intFromPtr(&ctrl.jitXstate));
    e.op(W.i64_eqz);
    e.op(W.i32_eqz);
    e.open(W.@"if", W.void_t);
    e.handBack(at.k, at.pc);
    e.close();
    if (f == .xrstor) {
        e.x.stale.v = 0xffff;
        jit.vec.invalidateMxcsr(e);
        jit.x87.cwChanged(e);
    }
}
