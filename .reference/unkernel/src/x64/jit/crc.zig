// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
//! x86-64/i386 JIT: SSE4.2 CRC32 (F2 0F 38 F0/F1) inline using the
//! slicing-by-8 Castagnoli table in `jc.CrcTab` (cpu-relative, filled by
//! `jitcore.init`). Recognised from `.generic` packing (`form`), as x87.zig
//! and string.zig do.

const std = @import("std");
const ops = @import("../ops.zig");
const state = @import("../state.zig");
const kwemu = @import("../../emu/kwemu.zig");
const jc = @import("../../emu/jitcore.zig");
const jit = @import("emit.zig");
const cm = @import("common.zig");
const Op = ops.Op;
const Use = jit.Use;
const Emit = jit.Emit;
const At = jit.At;
const Cpu = kwemu.Cpu;
const W = jc.W;

pub const Form = struct {
    dst: u4,
    src_size: u8,
    mem: bool,
    src_code: u8,
};

fn packedInsn(o: Op) ?@import("../decode.zig").Insn {
    if (o.h != .generic) return null;
    const zero: [16]u8 = @splat(0);
    const insn = ops.unpackGeneric(o, &zero) orelse return null;
    if (insn.is_vex or insn.map != .of38 or !insn.p_f2 or insn.p_lock or !insn.has_modrm) return null;
    if (insn.op != 0xf0 and insn.op != 0xf1) return null;
    return insn;
}

pub fn form(o: Op) ?Form {
    const insn = packedInsn(o) orelse return null;
    const src_size: u8 = if (insn.op == 0xf0) 8 else if (insn.p_66) 16 else if (insn.rexW()) 64 else 32;
    if (insn.isReg()) {
        const src_code: u8 = if (src_size == 8) ops.gpr8Code(insn.rmField(), insn.has_rex) else insn.rmField();
        return .{ .dst = insn.regField(), .src_size = src_size, .mem = false, .src_code = src_code };
    }
    if (insn.addr_size == 16) return null;
    _ = ops.memOperand(insn, 0) orelse return null;
    return .{ .dst = insn.regField(), .src_size = src_size, .mem = true, .src_code = 0 };
}

pub fn usage(o: Op) ?Use {
    const f = form(o) orelse return null;
    var u: Use = .{ .read = cm.xbit(f.dst), .write = cm.xbit(f.dst) };
    if (!f.mem) {
        u.read |= cm.gprCodeBit(f.src_code);
    } else {
        const insn = packedInsn(o).?;
        u.add(jit.mem.memAddrUse(ops.memOperand(insn, 0).?).with(.{ .flags_read = true }));
    }
    return u;
}

/// Castagnoli (CRC-32C, poly 0x82f63b78) table is index 1 of `jc.CrcTab`.
const crc32c_off: u64 = jc.priv_off + @offsetOf(@FieldType(Cpu, "priv"), "jit") + @offsetOf(jc.State, "crc") + @sizeOf([8][256]u32);

pub fn emit(e: *Emit, o: Op, at: At, f: Form, raw: [*]const u8) void {
    const nb: u32 = f.src_size >> 3;
    if (f.mem) {
        const insn = ops.unpackGeneric(o, raw).?;
        var next = jit.branch.stripKey(at.pc) +% o.len;
        if (e.x.is_compat) next &= 0xffff_ffff;
        const mem_op = ops.memOperand(insn, next).?;
        jit.mem.loadScalar(e, mem_op, at, nb);
    } else {
        cm.getGprCode(e, f.src_code);
        if (f.src_size < 64) {
            e.k64((@as(u64, 1) << @intCast(f.src_size)) - 1);
            e.op(W.i64_and);
        }
    }
    e.get(cm.localGpr(f.dst));
    e.k64(0xffff_ffff);
    e.op(W.i64_and);
    e.op(W.i64_xor);
    e.set(cm.l_t);

    for (0..nb) |j| {
        e.get(cm.l_t);
        if (j == 0) {
            e.k64(2);
            e.op(W.i64_shl);
        } else {
            e.k64(8 * j - 2);
            e.op(W.i64_shr_u);
        }
        e.k64(0x3fc);
        e.op(W.i64_and);
        e.get(jc.l_cpu);
        e.op(W.i64_add);
        e.addr();
        e.mem(W.i64_load32_u, 2, crc32c_off + @as(u64, nb - 1 - @as(u32, @intCast(j))) * @sizeOf([256]u32));
        if (j > 0) e.op(W.i64_xor);
    }
    if (nb < 4) {
        e.get(cm.l_t);
        e.k64(8 * nb);
        e.op(W.i64_shr_u);
        e.op(W.i64_xor);
    }
    e.set(cm.localGpr(f.dst));
    if (at.k + 1 == at.b.n) e.exit(jit.nextPc(o, at.pc), jc.code_done);
}
