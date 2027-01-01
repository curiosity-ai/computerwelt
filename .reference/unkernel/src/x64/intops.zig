// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
//! Integer forms with ops of their own, beyond those of ops.zig's main
//! switch: their decode, the decoded tier's executor (the reference
//! executor's own semantics, alu.zig and ctrl.zig) and the helper compiled
//! code calls for 128-bit division. jit/intx.zig compiles them.
//!
//! Memory operands are alu_m's (e, aux bits 0-5, imm) unless noted.
//!   muldiv_r   MUL (d 0), IMUL (1) of 8 or 16 bits, DIV (2) or IDIV (3) of
//!              any size: rDX:rAX by register e (an 8-bit register code
//!              when sz is 8)
//!   muldiv_m   the same by a memory operand
//!   shift_m    group 2 /d (ModR/M numbering: ROL, ROR, RCL, RCR, SHL, SHR,
//!              SAL, SAR) of a memory operand of sz bits; imm the raw disp32
//!              and the count (immediateMemAddress, memoryImmediate), aux
//!              bit 6: the count is CL instead
//!   rc_r       RCL (aux bit 0 clear) or RCR of register d (an 8-bit code
//!              when sz is 8); aux bit 1: by CL, else by imm (unmasked)
//!   sign_fill  CWD, CDQ or CQO (sz 16, 32, 64)
//!   bt_r       BT, BTS, BTR, BTC (aux bits 0-1) of register d, sz 16-64;
//!              aux bit 2: the bit offset is imm, else register e
//!   bt_m       the same of a memory operand: d bits 5-6 the kind; aux bit
//!              7: offset imm (packed as shift_m's), else register d & 15
//!              (64-bit mode only: the operand moves by its offset)
//!   push_i     PUSH imm (6A, 68): imm sign extended, sz the stack width
//!   leave      LEAVE, sz the stack width (32 or 64)
//!   movbe_m    MOVBE r(d), m (aux bit 6 clear) or m, r(d); sz 16-64
//!   xchg_rr    XCHG of registers d and e (8-bit codes when sz is 8)
//!   flag_op    aux: 0 CMC, 1 CLC, 2 STC, 3 CLD, 4 STD, 5 LAHF, 6 SAHF
const std = @import("std");
const c = @import("state.zig");
const d = @import("decode.zig");
const ops = @import("ops.zig");
const alu = @import("alu.zig");
const opexec = @import("opexec.zig");
const Op = ops.Op;
const Dec = ops.Dec;

fn hasFeat(isa: u64, f: c.Feature) bool {
    return (c.implemented & c.featureBit(f) != 0) and (isa & c.featureBit(f) != 0);
}

fn dec(op: Op) Dec {
    return .{ .op = op, .ends = false };
}

/// The raw disp32 and a 32-bit immediate in one imm (ops.immediateMemAddress).
fn packedImm(insn: d.Insn, imm: u64) u64 {
    return @as(u64, @as(u32, @truncate(@as(u64, @bitCast(insn.disp))))) | (@as(u64, @as(u32, @truncate(imm))) << 32);
}

pub fn decode(insn: d.Insn, next_raw: u64, off: u16, isa: u64) ?Dec {
    if (insn.is_vex or insn.p_lock) return null;
    const len = insn.len;
    const reg = insn.isReg();
    switch (insn.map) {
        .one => switch (insn.op) {
            0xf6, 0xf7 => {
                const sub: u8 = (insn.modrm >> 3) & 7;
                const size: u8 = if (insn.op == 0xf6) 8 else insn.op_size;
                if (sub < 4 or (sub < 6 and size >= 32)) return null;
                const kind = sub - 4;
                if (reg) return dec(.{ .h = .muldiv_r, .d = kind, .e = if (size == 8) ops.gpr8Code(insn.rmField(), insn.has_rex) else insn.rmField(), .sz = size, .len = len, .off = off });
                const me = ops.encodeMem(insn, next_raw, false) orelse return null;
                return dec(.{ .h = .muldiv_m, .d = kind, .e = me.e, .sz = size, .len = len, .aux = me.idx_seg, .off = off, .imm = me.disp });
            },
            0xc0, 0xc1, 0xd0, 0xd1, 0xd2, 0xd3 => {
                const sub: u8 = (insn.modrm >> 3) & 7;
                const size: u8 = if (insn.op & 1 == 0) 8 else insn.op_size;
                const cl = insn.op >= 0xd2;
                const count: u64 = if (insn.op >= 0xd0) 1 else insn.imm & 0xff;
                if (reg) {
                    if (sub != 2 and sub != 3) return null;
                    const dst = if (size == 8) ops.gpr8Code(insn.rmField(), insn.has_rex) else insn.rmField();
                    return dec(.{ .h = .rc_r, .d = dst, .sz = size, .len = len, .aux = (sub & 1) | (@as(u8, @intFromBool(cl)) << 1), .off = off, .imm = if (cl) 0 else count });
                }
                const me = ops.encodeMem(insn, next_raw, false) orelse return null;
                return dec(.{ .h = .shift_m, .d = sub, .e = me.e, .sz = size, .len = len, .aux = me.idx_seg | (if (cl) @as(u8, 0x40) else 0), .off = off, .imm = packedImm(insn, if (cl) 0 else count) });
            },
            0x99 => return dec(.{ .h = .sign_fill, .sz = insn.op_size, .len = len, .off = off }),
            0x98 => return dec(.{ .h = .movsx_rr, .d = c.RAX, .e = c.RAX, .sz = insn.op_size, .len = len, .aux = insn.op_size / 2, .off = off }),
            0x6a, 0x68 => if (!insn.p_66 or (!insn.is_compat and insn.rexW())) {
                const v: u64 = if (insn.op == 0x6a)
                    @bitCast(@as(i64, @as(i8, @bitCast(@as(u8, @truncate(insn.imm))))))
                else
                    @bitCast(@as(i64, @as(i32, @bitCast(@as(u32, @truncate(insn.imm))))));
                return dec(.{ .h = .push_i, .sz = if (insn.is_compat) 32 else 64, .len = len, .off = off, .imm = v });
            },
            0xc9 => if (!insn.p_66) return dec(.{ .h = .leave, .sz = if (insn.is_compat) 32 else 64, .len = len, .off = off }),
            0x86, 0x87 => if (reg) {
                const size: u8 = if (insn.op == 0x86) 8 else insn.op_size;
                const a = if (size == 8) ops.gpr8Code(insn.regField(), insn.has_rex) else insn.regField();
                const b = if (size == 8) ops.gpr8Code(insn.rmField(), insn.has_rex) else insn.rmField();
                return dec(.{ .h = .xchg_rr, .d = a, .e = b, .sz = size, .len = len, .off = off });
            },
            0x91...0x97 => return dec(.{ .h = .xchg_rr, .d = c.RAX, .e = insn.opReg(), .sz = insn.op_size, .len = len, .off = off }),
            0x90 => if (insn.opReg() != 0) return dec(.{ .h = .xchg_rr, .d = c.RAX, .e = insn.opReg(), .sz = insn.op_size, .len = len, .off = off }),
            0xf5, 0xf8, 0xf9, 0xfc, 0xfd => return dec(.{ .h = .flag_op, .len = len, .off = off, .aux = switch (insn.op) {
                0xf5 => 0,
                0xf8 => 1,
                0xf9 => 2,
                0xfc => 3,
                else => 4,
            } }),
            0x9f, 0x9e => if (insn.is_compat or hasFeat(isa, .lahf_lm)) return dec(.{ .h = .flag_op, .len = len, .off = off, .aux = if (insn.op == 0x9f) 5 else 6 }),
            else => {},
        },
        .of => switch (insn.op) {
            0xa3, 0xab, 0xb3, 0xbb, 0xba => {
                const kind: u8 = switch (insn.op) {
                    0xa3 => 0,
                    0xab => 1,
                    0xb3 => 2,
                    0xbb => 3,
                    else => blk: {
                        const sub = (insn.modrm >> 3) & 7;
                        if (sub < 4) return null;
                        break :blk sub - 4;
                    },
                };
                const size = insn.op_size;
                const imm = insn.op == 0xba;
                if (reg) return dec(.{ .h = .bt_r, .d = insn.rmField(), .e = insn.regField(), .sz = size, .len = len, .aux = kind | (@as(u8, @intFromBool(imm)) << 2), .off = off, .imm = if (imm) insn.imm & (size - 1) else 0 });
                if (!imm and insn.is_compat) return null;
                const me = ops.encodeMem(insn, next_raw, false) orelse return null;
                if (imm) return dec(.{ .h = .bt_m, .d = kind << 5, .e = me.e, .sz = size, .len = len, .aux = me.idx_seg | 0x80, .off = off, .imm = packedImm(insn, insn.imm & (size - 1)) });
                return dec(.{ .h = .bt_m, .d = (kind << 5) | insn.regField(), .e = me.e, .sz = size, .len = len, .aux = me.idx_seg, .off = off, .imm = me.disp });
            },
            else => {},
        },
        .of38 => if ((insn.op == 0xf0 or insn.op == 0xf1) and !insn.p_f2 and !reg and hasFeat(isa, .movbe)) {
            const me = ops.encodeMem(insn, next_raw, false) orelse return null;
            return dec(.{ .h = .movbe_m, .d = insn.regField(), .e = me.e, .sz = insn.op_size, .len = len, .aux = me.idx_seg | (if (insn.op == 0xf1) @as(u8, 0x40) else 0), .off = off, .imm = me.disp });
        },
        else => {},
    }
    return null;
}

inline fn mask(size: u8) u64 {
    return @as(u64, std.math.maxInt(u64)) >> @intCast(64 - size);
}

fn sext(v: u64, size: u8) i64 {
    const sh: u6 = @intCast(64 - size);
    return @as(i64, @bitCast(v << sh)) >> sh;
}

fn swap(v: u64, size: u8) u64 {
    return switch (size) {
        16 => @byteSwap(@as(u16, @truncate(v))),
        32 => @byteSwap(@as(u32, @truncate(v))),
        else => @byteSwap(v),
    };
}

/// Run op `o` (one of this file's) as the reference executor does; next_pc
/// its successor. A fault leaves RFLAGS as they were (decode.zig execInsn).
pub fn exec(s: c.St, o: Op, next_pc: u64) c.Error!c.Exit {
    const r = s.r;
    const old_flags = r.rflags;
    errdefer r.rflags = old_flags;
    const compat = r.is_compat != 0;
    switch (o.h) {
        .muldiv_r => return alu.mulDivAcc(s, @intCast(4 + o.d), o.sz, opexec.readGprCode(r, o.e) & mask(o.sz)),
        .muldiv_m => {
            const v = try opexec.readScalar(s, opexec.calcEa(s, o), o.sz);
            return alu.mulDivAcc(s, @intCast(4 + o.d), o.sz, v);
        },
        .shift_m => {
            const va = opexec.calcEa(s, ops.immediateMemAddress(o, next_pc, compat));
            const old = opexec.readScalar(s, va, o.sz) catch |err| return c.rmwReadError(s, err);
            const count: u8 = if (o.aux & 0x40 != 0) @truncate(r.gpr[c.RCX]) else @truncate(o.imm >> 32);
            const res = alu.shiftResult(r.rflags, @intCast(o.d), o.sz, count, old);
            try opexec.writeScalar(s, va, o.sz, res.v);
            r.rflags = res.f;
        },
        .rc_r => {
            const count: u8 = if (o.aux & 2 != 0) @truncate(r.gpr[c.RCX]) else @truncate(o.imm);
            const res = alu.shiftResult(r.rflags, @intCast(2 + (o.aux & 1)), o.sz, count, opexec.readGprCode(r, o.d) & mask(o.sz));
            opexec.writeGprSized(r, o.d, o.sz, res.v);
            r.rflags = res.f;
        },
        .sign_fill => {
            const negative = (r.gpr[c.RAX] >> @intCast(o.sz - 1)) & 1 != 0;
            opexec.writeGprSized(r, c.RDX, o.sz, if (negative) mask(o.sz) else 0);
        },
        .bt_r => {
            const offset = if (o.aux & 4 != 0) o.imm else r.gpr[o.e];
            const bit: u6 = @intCast(offset & (o.sz - 1));
            const v = r.gpr[o.d] & mask(o.sz);
            const m = @as(u64, 1) << bit;
            r.rflags = (r.rflags & ~c.CF) | ((v >> bit) & 1);
            switch (o.aux & 3) {
                0 => {},
                1 => opexec.writeGprSized(r, o.d, o.sz, v | m),
                2 => opexec.writeGprSized(r, o.d, o.sz, v & ~m),
                else => opexec.writeGprSized(r, o.d, o.sz, v ^ m),
            }
        },
        .bt_m => {
            const kind: u2 = @truncate(o.d >> 5);
            var va: u64 = undefined;
            var bit: u6 = undefined;
            if (o.aux & 0x80 != 0) {
                va = opexec.calcEa(s, ops.immediateMemAddress(o, next_pc, compat));
                bit = @intCast(ops.memoryImmediate(o) & (o.sz - 1));
            } else {
                const offset = sext(r.gpr[o.d & 15] & mask(o.sz), o.sz);
                const words = @divFloor(offset, @as(i64, o.sz));
                va = try c.checkAccessVa(s, opexec.calcEa(s, o) +% @as(u64, @bitCast(words * (o.sz >> 3))));
                bit = @intCast(@mod(offset, @as(i64, o.sz)));
            }
            const v = opexec.readScalar(s, va, o.sz) catch |err| return if (kind == 0) err else c.rmwReadError(s, err);
            const m = @as(u64, 1) << bit;
            switch (kind) {
                0 => {},
                1 => try opexec.writeScalar(s, va, o.sz, v | m),
                2 => try opexec.writeScalar(s, va, o.sz, v & ~m),
                3 => try opexec.writeScalar(s, va, o.sz, v ^ m),
            }
            r.rflags = (r.rflags & ~c.CF) | ((v >> bit) & 1);
        },
        .push_i => {
            const step: u64 = o.sz >> 3;
            const new_sp = c.maskVa(r, r.gpr[c.RSP] -% step);
            try opexec.writeScalar(s, c.segmentAddress(s, 3, new_sp), o.sz, o.imm);
            r.gpr[c.RSP] = new_sp;
        },
        .leave => {
            const step: u64 = o.sz >> 3;
            const bp = if (compat) r.gpr[c.RBP] & 0xffff_ffff else r.gpr[c.RBP];
            const v = try opexec.readScalar(s, c.segmentAddress(s, 3, bp), o.sz);
            r.gpr[c.RBP] = v;
            r.gpr[c.RSP] = if (compat) (bp +% step) & 0xffff_ffff else bp +% step;
        },
        .movbe_m => {
            const va = opexec.calcEa(s, o);
            if (o.aux & 0x40 != 0) {
                try opexec.writeScalar(s, va, o.sz, swap(r.gpr[o.d], o.sz));
            } else {
                opexec.writeGprSized(r, o.d, o.sz, swap(try opexec.readScalar(s, va, o.sz), o.sz));
            }
        },
        .xchg_rr => {
            const a = opexec.readGprCode(r, o.d);
            const b = opexec.readGprCode(r, o.e);
            opexec.writeGprSized(r, o.d, o.sz, b);
            opexec.writeGprSized(r, o.e, o.sz, a);
        },
        .flag_op => switch (o.aux) {
            0 => r.rflags ^= c.CF,
            1 => r.rflags &= ~c.CF,
            2 => r.rflags |= c.CF,
            3 => r.rflags &= ~c.DF,
            4 => r.rflags |= c.DF,
            5 => r.gpr[c.RAX] = (r.gpr[c.RAX] & ~@as(u64, 0xff00)) | (((r.rflags & 0xd5) | 2) << 8),
            else => r.rflags = (r.rflags & ~@as(u64, 0xd5)) | ((r.gpr[c.RAX] >> 8) & 0xd5) | 2,
        },
        else => unreachable,
    }
    return .next;
}

/// Compiled code's 64-bit DIV (signed 0) or IDIV (1) of RDX:RAX, both in
/// the register file, by `den` (jit/intx.zig): 1 with the quotient in RAX
/// and the remainder in RDX, or 0 (#DE) with neither changed.
pub fn jitDiv128(regs_ptr: u64, den: u64, signed: u64, _: u64) callconv(.c) u64 {
    const r: *c.Regs = @ptrFromInt(@as(usize, @intCast(regs_ptr)));
    if (signed != 0) {
        const res = alu.idiv128(r.gpr[c.RDX], r.gpr[c.RAX], den) orelse return 0;
        r.gpr[c.RAX] = res.q;
        r.gpr[c.RDX] = res.r;
    } else {
        const res = alu.divmod128(r.gpr[c.RDX], r.gpr[c.RAX], den) orelse return 0;
        r.gpr[c.RAX] = res.q;
        r.gpr[c.RDX] = res.r;
    }
    return 1;
}
