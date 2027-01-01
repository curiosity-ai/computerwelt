// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
//! x86-64/i386 JIT: PEXTRB/W/D/Q and EXTRACTPS to memory, PINSRB and
//! PINSRD/Q from memory (0F 3A 14-17, 20, 22, legacy and VEX) in line. The
//! decoded tier has only their register forms (vec_x pextr, pinsr);
//! recognised from the `.generic` packing (`form`), as crc.zig does.

const std = @import("std");
const ops = @import("../ops.zig");
const decode = @import("../decode.zig");
const jc = @import("../../emu/jitcore.zig");
const jit = @import("emit.zig");
const cm = @import("common.zig");
const Op = ops.Op;
const Use = jit.Use;
const Emit = jit.Emit;
const At = jit.At;
const W = jc.W;

pub const Form = struct {
    /// the lane goes to memory
    extract: bool,
    vex: bool,
    /// the XMM register of ModRM.reg
    reg: u4,
    /// PINSR's other source
    src: u4,
    /// log2 of the lane's bytes
    lg: u2,
};

/// `raw`: the instruction's bytes, for the displacement and the immediate.
fn packedInsn(o: Op, raw: [*]const u8) ?decode.Insn {
    if (o.h != .generic) return null;
    const insn = ops.unpackGeneric(o, raw) orelse return null;
    if (insn.map != .of3a or !insn.has_modrm or insn.isReg() or insn.p_lock or insn.addr_size == 16) return null;
    if (if (insn.is_vex) insn.vex_pp != 1 or insn.vex_l != 0 else !insn.p_66 or insn.p_f2 or insn.p_f3) return null;
    return insn;
}

pub fn form(o: Op) ?Form {
    const zero: [16]u8 = @splat(0);
    const insn = packedInsn(o, &zero) orelse return null;
    const wide = insn.op == 0x16 or insn.op == 0x22;
    const q = wide and !insn.is_compat and (if (insn.is_vex) insn.vex_w == 1 else insn.rexW());
    if (insn.is_vex and insn.vex_w == 1 and !q) return null;
    const extract = insn.op < 0x20;
    if (extract and insn.is_vex and !insn.unusedVvvv()) return null;
    _ = ops.memOperand(insn, 0) orelse return null;
    return .{
        .extract = extract,
        .vex = insn.is_vex,
        .reg = insn.regField(),
        .src = if (insn.is_vex) insn.vex_vvvv else insn.regField(),
        .lg = switch (insn.op) {
            0x14, 0x20 => 0,
            0x15 => 1,
            0x16, 0x22 => if (q) 3 else 2,
            0x17 => 2,
            else => return null,
        },
    };
}

pub fn usage(o: Op) ?Use {
    const f = form(o) orelse return null;
    const zero: [16]u8 = @splat(0);
    var u: Use = if (f.extract) .{ .vread = cm.vbit(f.reg) } else .{ .vread = cm.vbit(f.src) | cm.vbit(f.reg), .vwrite = cm.vbit(f.reg) };
    u.add(jit.mem.memAddrUse(ops.memOperand(packedInsn(o, &zero).?, 0).?).with(.{ .flags_read = true }));
    return u;
}

/// Whether compiled code runs `f` on this CPU.
pub fn supported(e: *Emit, f: Form) bool {
    const x64 = &e.cpu().priv.x64;
    return e.simd and ops.hasFeat(x64.isa, .sse4_1) and (!f.vex or (ops.hasFeat(x64.isa, .avx) and !x64.avx_disabled));
}

pub fn emit(e: *Emit, o: Op, at: At, f: Form, raw: [*]const u8) void {
    const insn = packedInsn(o, raw).?;
    var next = jit.branch.stripKey(at.pc) +% o.len;
    if (e.x.is_compat) next &= 0xffff_ffff;
    const address = ops.memOperand(insn, next).?;
    const size = @as(u64, 1) << f.lg;
    const lane: u8 = @intCast(insn.imm & (16 / size - 1));
    if (f.extract) {
        const off = jit.mem.storeOperand(e, address, at, size);
        e.get(cm.vloLoc(f.reg));
        e.vlane(([4]u32{ cm.S.i8x16_extract_lane_u, 0x19, cm.S.i32x4_extract_lane, cm.S.i64x2_extract_lane })[f.lg], lane);
        if (f.lg != 3) e.op(W.i64_ext_u);
        e.mem(([4]u8{ W.i64_store8, W.i64_store16, W.i64_store32, W.i64_store })[f.lg], 0, off);
    } else {
        jit.mem.loadScalar(e, address, at, size);
        e.set(cm.l_t);
        e.get(cm.vloLoc(f.src));
        e.get(cm.l_t);
        if (f.lg != 3) e.op(W.i32_wrap);
        e.vlane(([4]u32{ cm.S.i8x16_replace_lane, 0x1a, cm.S.i32x4_replace_lane, cm.S.i64x2_replace_lane })[f.lg], lane);
        e.set(cm.vloLoc(f.reg));
        if (f.vex) {
            cm.k128(e, 0, 0);
            e.set(cm.vhiLoc(f.reg));
        }
        e.x.vec.clearOk(cm.vbit(f.reg));
    }
    if (at.k + 1 == at.b.n) e.exit(jit.nextPc(o, at.pc), jc.code_done);
}
