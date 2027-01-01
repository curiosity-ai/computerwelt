// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
const std = @import("std");
const c = @import("state.zig");
const d = @import("decode.zig");
const ctrl = @import("ctrl.zig");

inline fn widthMask(size: u8) u64 {
    return switch (size) {
        8 => 0xff,
        16 => 0xffff,
        32 => 0xffff_ffff,
        else => 0xffff_ffff_ffff_ffff,
    };
}

inline fn signBit(size: u8) u64 {
    return switch (size) {
        8 => 0x80,
        16 => 0x8000,
        32 => 0x8000_0000,
        else => 0x8000_0000_0000_0000,
    };
}

inline fn sextVal(v: u64, from_size: u8) u64 {
    return switch (from_size) {
        8 => @bitCast(@as(i64, @as(i8, @bitCast(@as(u8, @truncate(v)))))),
        16 => @bitCast(@as(i64, @as(i16, @bitCast(@as(u16, @truncate(v)))))),
        32 => @bitCast(@as(i64, @as(i32, @bitCast(@as(u32, @truncate(v)))))),
        else => v,
    };
}

pub fn readRm(s: c.St, insn: d.Insn, next_rip: u64, size: u8) c.Error!u64 {
    if (insn.isReg()) return c.getGpr(s.r, insn.rmField(), size, insn.has_rex);
    const va = try d.effectiveAddress(s, insn, next_rip);
    return switch (size) {
        8 => try c.readMem(s, u8, va),
        16 => try c.readMem(s, u16, va),
        32 => try c.readMem(s, u32, va),
        else => try c.readMem(s, u64, va),
    };
}

/// The read of a read-modify-write operand: a page fault on it is a write
/// fault (c.rmwReadError), as on hardware, which checks the page for
/// writing before it reads.
pub fn readRmForWrite(s: c.St, insn: d.Insn, next_rip: u64, size: u8) c.Error!u64 {
    return readRm(s, insn, next_rip, size) catch |err| return c.rmwReadError(s, err);
}

pub fn writeRm(s: c.St, insn: d.Insn, next_rip: u64, size: u8, val: u64) c.Error!void {
    if (insn.isReg()) {
        c.setGpr(s.r, insn.rmField(), size, insn.has_rex, val);
        return;
    }
    const va = try d.effectiveAddress(s, insn, next_rip);
    switch (size) {
        8 => try c.writeMem(s, u8, va, @truncate(val)),
        16 => try c.writeMem(s, u16, va, @truncate(val)),
        32 => try c.writeMem(s, u32, va, @truncate(val)),
        else => try c.writeMem(s, u64, va, val),
    }
}

pub fn setLogicFlags(r: *c.Regs, res: u64, size: u8) void {
    const m = widthMask(size);
    const v = res & m;
    var f = r.rflags & ~(c.CF | c.OF | c.SF | c.ZF | c.PF | c.AF);
    if (v == 0) f |= c.ZF;
    if ((v & signBit(size)) != 0) f |= c.SF;
    f |= c.parity8(@truncate(v));
    r.rflags = f;
}

pub fn addWithCarry(r: *c.Regs, a: u64, b: u64, carry_in: u1, size: u8) u64 {
    const m = widthMask(size);
    const sb = signBit(size);
    const ua = a & m;
    const ub = b & m;
    const cin: u64 = carry_in;
    const sum1 = ua +% ub;
    const sum = sum1 +% cin;
    const res = sum & m;
    const cf = (sum1 < ua) or (sum < sum1) or (size < 64 and (sum >> @intCast(size)) != 0);
    const of = (((ua ^ res) & (ub ^ res)) & sb) != 0;
    const af = (((ua ^ ub ^ res) & 0x10) != 0);
    var f = r.rflags & ~(c.CF | c.OF | c.SF | c.ZF | c.PF | c.AF);
    if (cf) f |= c.CF;
    if (of) f |= c.OF;
    if (af) f |= c.AF;
    if (res == 0) f |= c.ZF;
    if ((res & sb) != 0) f |= c.SF;
    f |= c.parity8(@truncate(res));
    r.rflags = f;
    return res;
}

pub fn subWithBorrow(r: *c.Regs, a: u64, b: u64, borrow_in: u1, size: u8) u64 {
    const m = widthMask(size);
    const sb = signBit(size);
    const ua = a & m;
    const ub = b & m;
    const bin: u64 = borrow_in;
    const d1 = ua -% ub;
    const d2 = d1 -% bin;
    const res = d2 & m;
    const cf = (ua < ub) or (d1 < bin);
    const of = (((ua ^ ub) & (ua ^ res)) & sb) != 0;
    const af = (((ua ^ ub ^ res) & 0x10) != 0);
    var f = r.rflags & ~(c.CF | c.OF | c.SF | c.ZF | c.PF | c.AF);
    if (cf) f |= c.CF;
    if (of) f |= c.OF;
    if (af) f |= c.AF;
    if (res == 0) f |= c.ZF;
    if ((res & sb) != 0) f |= c.SF;
    f |= c.parity8(@truncate(res));
    r.rflags = f;
    return res;
}

pub fn aluOp(r: *c.Regs, op: u3, dst: u64, src: u64, size: u8) struct { val: u64, write: bool } {
    const cin: u1 = @truncate(r.rflags & 1);
    return switch (op) {
        0 => .{ .val = addWithCarry(r, dst, src, 0, size), .write = true },
        1 => blk: {
            const v = (dst | src) & widthMask(size);
            setLogicFlags(r, v, size);
            break :blk .{ .val = v, .write = true };
        },
        2 => .{ .val = addWithCarry(r, dst, src, cin, size), .write = true },
        3 => .{ .val = subWithBorrow(r, dst, src, cin, size), .write = true },
        4 => blk: {
            const v = (dst & src) & widthMask(size);
            setLogicFlags(r, v, size);
            break :blk .{ .val = v, .write = true };
        },
        5 => .{ .val = subWithBorrow(r, dst, src, 0, size), .write = true },
        6 => blk: {
            const v = (dst ^ src) & widthMask(size);
            setLogicFlags(r, v, size);
            break :blk .{ .val = v, .write = true };
        },
        7 => .{ .val = subWithBorrow(r, dst, src, 0, size), .write = false },
    };
}

fn readVaSized(s: c.St, va: u64, size: u8) c.Error!u64 {
    return switch (size) {
        8 => try c.readMem(s, u8, va),
        16 => try c.readMem(s, u16, va),
        32 => try c.readMem(s, u32, va),
        else => try c.readMem(s, u64, va),
    };
}

fn writeVaSized(s: c.St, va: u64, size: u8, val: u64) c.Error!void {
    switch (size) {
        8 => try c.writeMem(s, u8, va, @truncate(val)),
        16 => try c.writeMem(s, u16, va, @truncate(val)),
        32 => try c.writeMem(s, u32, va, @truncate(val)),
        else => try c.writeMem(s, u64, va, val),
    }
}

fn atomicAlignedInPage(va: u64, size: u8) bool {
    const bytes: u64 = size >> 3;
    return (va & (bytes - 1)) == 0 and (va & 0xfff) + bytes <= 4096;
}

fn atomicRmwVa(s: c.St, va: u64, size: u8, comptime op: std.builtin.AtomicRmwOp, operand: u64) c.Error!u64 {
    ctrl.lockPair();
    defer ctrl.unlockPair();
    if (atomicAlignedInPage(va, size)) {
        const ptr = try s.m.rmwPtr(u8, va);
        return switch (size) {
            8 => @atomicRmw(u8, @as(*allowzero volatile u8, ptr), op, @truncate(operand), .seq_cst),
            16 => @atomicRmw(u16, @as(*allowzero volatile u16, @ptrCast(@alignCast(ptr))), op, @truncate(operand), .seq_cst),
            32 => @atomicRmw(u32, @as(*allowzero volatile u32, @ptrCast(@alignCast(ptr))), op, @truncate(operand), .seq_cst),
            else => @atomicRmw(u64, @as(*allowzero volatile u64, @ptrCast(@alignCast(ptr))), op, operand, .seq_cst),
        };
    }
    try s.m.probe(va, .write);
    const old = readVaSized(s, va, size) catch |err| return c.rmwReadError(s, err);
    const m = widthMask(size);
    const new_val: u64 = switch (op) {
        .Add => (old +% operand) & m,
        .Sub => (old -% operand) & m,
        .Or => (old | operand) & m,
        .And => (old & operand) & m,
        .Xor => (old ^ operand) & m,
        else => unreachable,
    };
    try writeVaSized(s, va, size, new_val);
    return old;
}

fn atomicCasStepVa(s: c.St, va: u64, size: u8, comptime step: fn (u64, u64) u64, arg: u64) c.Error!u64 {
    ctrl.lockPair();
    defer ctrl.unlockPair();
    if (atomicAlignedInPage(va, size)) {
        const ptr = try s.m.rmwPtr(u8, va);
        return switch (size) {
            8 => blk: {
                const p = @as(*allowzero volatile u8, ptr);
                var cur = @atomicLoad(u8, p, .seq_cst);
                while (@cmpxchgWeak(u8, p, cur, @truncate(step(cur, arg)), .seq_cst, .seq_cst)) |actual| cur = actual;
                break :blk cur;
            },
            16 => blk: {
                const p = @as(*allowzero volatile u16, @ptrCast(@alignCast(ptr)));
                var cur = @atomicLoad(u16, p, .seq_cst);
                while (@cmpxchgWeak(u16, p, cur, @truncate(step(cur, arg)), .seq_cst, .seq_cst)) |actual| cur = actual;
                break :blk cur;
            },
            32 => blk: {
                const p = @as(*allowzero volatile u32, @ptrCast(@alignCast(ptr)));
                var cur = @atomicLoad(u32, p, .seq_cst);
                while (@cmpxchgWeak(u32, p, cur, @truncate(step(cur, arg)), .seq_cst, .seq_cst)) |actual| cur = actual;
                break :blk cur;
            },
            else => blk: {
                const p = @as(*allowzero volatile u64, @ptrCast(@alignCast(ptr)));
                var cur = @atomicLoad(u64, p, .seq_cst);
                while (@cmpxchgWeak(u64, p, cur, step(cur, arg), .seq_cst, .seq_cst)) |actual| cur = actual;
                break :blk cur;
            },
        };
    }
    try s.m.probe(va, .write);
    const old = readVaSized(s, va, size) catch |err| return c.rmwReadError(s, err);
    try writeVaSized(s, va, size, step(old, arg) & widthMask(size));
    return old;
}

fn stepAdc0(old: u64, src: u64) u64 {
    return old +% src;
}

fn stepAdc1(old: u64, src: u64) u64 {
    return old +% src +% 1;
}

fn stepSbb0(old: u64, src: u64) u64 {
    return old -% src;
}

fn stepSbb1(old: u64, src: u64) u64 {
    return old -% src -% 1;
}

fn stepNot(old: u64, _: u64) u64 {
    return ~old;
}

fn stepNeg(old: u64, _: u64) u64 {
    return 0 -% old;
}

fn execLockAlu(s: c.St, insn: d.Insn, next_rip: u64, size: u8, op_kind: u3, src: u64) c.Error!c.Exit {
    const va = try d.effectiveAddress(s, insn, next_rip);
    const cin: u1 = @intFromBool((s.r.rflags & c.CF) != 0);
    const old = switch (op_kind) {
        0 => try atomicRmwVa(s, va, size, .Add, src),
        1 => try atomicRmwVa(s, va, size, .Or, src),
        2 => if (cin == 0) try atomicCasStepVa(s, va, size, stepAdc0, src) else try atomicCasStepVa(s, va, size, stepAdc1, src),
        3 => if (cin == 0) try atomicCasStepVa(s, va, size, stepSbb0, src) else try atomicCasStepVa(s, va, size, stepSbb1, src),
        4 => try atomicRmwVa(s, va, size, .And, src),
        5 => try atomicRmwVa(s, va, size, .Sub, src),
        6 => try atomicRmwVa(s, va, size, .Xor, src),
        7 => return c.ill(s, insn.rawWord()),
    };
    _ = aluOp(s.r, op_kind, old, src, size);
    return .next;
}

pub fn execLockIncDec(s: c.St, insn: d.Insn, next_rip: u64, size: u8, is_dec: bool) c.Error!c.Exit {
    const va = try d.effectiveAddress(s, insn, next_rip);
    const old_cf = s.r.rflags & c.CF;
    const old = if (is_dec)
        try atomicRmwVa(s, va, size, .Sub, 1)
    else
        try atomicRmwVa(s, va, size, .Add, 1);
    _ = if (is_dec) subWithBorrow(s.r, old, 1, 0, size) else addWithCarry(s.r, old, 1, 0, size);
    s.r.rflags = (s.r.rflags & ~c.CF) | old_cf;
    return .next;
}

pub fn execAlu(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const op_kind: u3 = @truncate((insn.op >> 3) & 7);
    const low: u3 = @truncate(insn.op & 7);
    const size: u8 = if ((low & 1) == 0) 8 else insn.op_size;
    if (low < 4) {
        const to_reg = (low & 2) != 0;
        if (insn.p_lock and !to_reg and !insn.isReg()) {
            const src = c.getGpr(s.r, insn.regField(), size, insn.has_rex);
            if (c.smp) return execLockAlu(s, insn, next_rip, size, op_kind, src);
            const va = try d.effectiveAddress(s, insn, next_rip);
            try s.m.probe(va, .write);
            const dst = try readRmForWrite(s, insn, next_rip, size);
            const res = aluOp(s.r, op_kind, dst, src, size);
            if (res.write) try writeRm(s, insn, next_rip, size, res.val);
            return .next;
        }
        const rm_val = if (!to_reg and op_kind != 7)
            try readRmForWrite(s, insn, next_rip, size)
        else
            try readRm(s, insn, next_rip, size);
        const reg_val = c.getGpr(s.r, insn.regField(), size, insn.has_rex);
        if (to_reg) {
            const res = aluOp(s.r, op_kind, reg_val, rm_val, size);
            if (res.write) c.setGpr(s.r, insn.regField(), size, insn.has_rex, res.val);
        } else {
            const res = aluOp(s.r, op_kind, rm_val, reg_val, size);
            if (res.write) try writeRm(s, insn, next_rip, size, res.val);
        }
        return .next;
    }
    const dst = c.getGpr(s.r, c.RAX, size, false);
    const src = if (size == 8) insn.imm & 0xff else if (size == 16) insn.imm & 0xffff else sextVal(insn.imm, 32);
    const res = aluOp(s.r, op_kind, dst, src, size);
    if (res.write) c.setGpr(s.r, c.RAX, size, false, res.val);
    return .next;
}

pub fn execGrp1(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const size: u8 = if (insn.op == 0x80 or insn.op == 0x82) 8 else insn.op_size;
    if (insn.op == 0x82 and !insn.is_compat) return c.ill(s, insn.rawWord());
    const imm = if (insn.op == 0x83) sextVal(insn.imm, 8) else if (size == 8) insn.imm & 0xff else if (size == 16) insn.imm & 0xffff else sextVal(insn.imm, 32);
    const op_kind: u3 = @truncate((insn.modrm >> 3) & 7);
    if (insn.p_lock and !insn.isReg() and c.smp) {
        return execLockAlu(s, insn, next_rip, size, op_kind, imm);
    }
    const dst = if (op_kind != 7) try readRmForWrite(s, insn, next_rip, size) else try readRm(s, insn, next_rip, size);
    const res = aluOp(s.r, op_kind, dst, imm, size);
    if (res.write) try writeRm(s, insn, next_rip, size, res.val);
    return .next;
}

pub fn execTestRm(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const size: u8 = if (insn.op == 0x84) 8 else insn.op_size;
    const a = try readRm(s, insn, next_rip, size);
    const b = c.getGpr(s.r, insn.regField(), size, insn.has_rex);
    setLogicFlags(s.r, a & b, size);
    return .next;
}

pub fn execTestAcc(s: c.St, insn: d.Insn) c.Exit {
    const size: u8 = if (insn.op == 0xa8) 8 else insn.op_size;
    const a = c.getGpr(s.r, c.RAX, size, false);
    const b = if (size == 8) insn.imm & 0xff else if (size == 16) insn.imm & 0xffff else sextVal(insn.imm, 32);
    setLogicFlags(s.r, a & b, size);
    return .next;
}

pub fn execIncDec32(s: c.St, insn: d.Insn) c.Exit {
    const reg_idx: u4 = @truncate(insn.op & 7);
    const is_dec = (insn.op & 8) != 0;
    const size = insn.op_size;
    const old_cf = s.r.rflags & c.CF;
    const v = c.getGpr(s.r, reg_idx, size, false);
    const res = if (is_dec) subWithBorrow(s.r, v, 1, 0, size) else addWithCarry(s.r, v, 1, 0, size);
    s.r.rflags = (s.r.rflags & ~c.CF) | old_cf;
    c.setGpr(s.r, reg_idx, size, false, res);
    return .next;
}

pub fn execMovRm(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const size: u8 = if ((insn.op & 1) == 0) 8 else insn.op_size;
    if ((insn.op & 2) != 0) {
        const v = try readRm(s, insn, next_rip, size);
        c.setGpr(s.r, insn.regField(), size, insn.has_rex, v);
    } else {
        const v = c.getGpr(s.r, insn.regField(), size, insn.has_rex);
        try writeRm(s, insn, next_rip, size, v);
    }
    return .next;
}

pub fn execMovImm(s: c.St, insn: d.Insn) c.Exit {
    const size: u8 = if (insn.op < 0xb8) 8 else insn.op_size;
    c.setGpr(s.r, insn.opReg(), size, insn.has_rex, insn.imm);
    return .next;
}

pub fn execMovRmImm(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    if (((insn.modrm >> 3) & 7) != 0) return c.ill(s, insn.rawWord());
    const size: u8 = if (insn.op == 0xc6) 8 else insn.op_size;
    const v = if (size == 64) sextVal(insn.imm, 32) else insn.imm;
    try writeRm(s, insn, next_rip, size, v);
    return .next;
}

pub fn execMovMoffs(s: c.St, insn: d.Insn) c.Error!c.Exit {
    const size: u8 = if ((insn.op & 1) == 0) 8 else insn.op_size;
    const va = try c.checkAccessVa(s, c.segmentAddress(s, d.effectiveSegment(insn), insn.imm));
    if (insn.op <= 0xa1) {
        const v: u64 = switch (size) {
            8 => try c.readMem(s, u8, va),
            16 => try c.readMem(s, u16, va),
            32 => try c.readMem(s, u32, va),
            else => try c.readMem(s, u64, va),
        };
        c.setGpr(s.r, c.RAX, size, false, v);
    } else {
        const v = c.getGpr(s.r, c.RAX, size, false);
        switch (size) {
            8 => try c.writeMem(s, u8, va, @truncate(v)),
            16 => try c.writeMem(s, u16, va, @truncate(v)),
            32 => try c.writeMem(s, u32, va, @truncate(v)),
            else => try c.writeMem(s, u64, va, v),
        }
    }
    return .next;
}

pub fn execMovsxd(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const v = try readRm(s, insn, next_rip, 32);
    c.setGpr(s.r, insn.regField(), insn.op_size, insn.has_rex, sextVal(v, 32));
    return .next;
}

pub fn execMovxz(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const src_size: u8 = if ((insn.op & 1) == 0) 8 else 16;
    const is_sext = insn.op >= 0xbe;
    const raw = try readRm(s, insn, next_rip, src_size);
    const val = if (is_sext) sextVal(raw, src_size) else raw & widthMask(src_size);
    c.setGpr(s.r, insn.regField(), insn.op_size, insn.has_rex, val);
    return .next;
}

pub fn execLea(s: c.St, insn: d.Insn, next_rip: u64) c.Exit {
    if (insn.isReg()) return c.ill(s, insn.rawWord());
    var ea_insn = insn;
    ea_insn.seg = 0;
    const ea = d.effectiveAddressRaw(s.r, ea_insn, next_rip);
    c.setGpr(s.r, insn.regField(), insn.op_size, insn.has_rex, ea);
    return .next;
}

pub fn execXchgAcc(s: c.St, insn: d.Insn) c.Exit {
    const reg_idx = insn.opReg();
    if (reg_idx == 0) return .next;
    const size = insn.op_size;
    const a = c.getGpr(s.r, c.RAX, size, false);
    const b = c.getGpr(s.r, reg_idx, size, insn.has_rex);
    c.setGpr(s.r, c.RAX, size, false, b);
    c.setGpr(s.r, reg_idx, size, insn.has_rex, a);
    return .next;
}

pub fn execSignExt(s: c.St, insn: d.Insn) c.Exit {
    if (insn.op == 0x98) {
        const ax = c.getGpr(s.r, c.RAX, 32, false);
        switch (insn.op_size) {
            16 => c.setGpr(s.r, c.RAX, 16, false, sextVal(ax, 8)),
            32 => c.setGpr(s.r, c.RAX, 32, false, sextVal(ax, 16)),
            else => c.setGpr(s.r, c.RAX, 64, false, sextVal(ax, 32)),
        }
    } else {
        const v = c.getGpr(s.r, c.RAX, insn.op_size, false);
        const fill: u64 = if ((v & signBit(insn.op_size)) != 0) widthMask(insn.op_size) else 0;
        c.setGpr(s.r, c.RDX, insn.op_size, false, fill);
    }
    return .next;
}

pub fn execSahfLahf(s: c.St, insn: d.Insn) c.Exit {
    if (!insn.is_compat and !c.has(s, .lahf_lm)) return c.ill(s, insn.rawWord());
    if (insn.op == 0x9e) {
        const ah = (s.r.gpr[c.RAX] >> 8) & 0xd5;
        s.r.rflags = (s.r.rflags & ~@as(u64, 0xd5)) | ah | 2;
    } else {
        const flags: u64 = (s.r.rflags & 0xd5) | 2;
        s.r.gpr[c.RAX] = (s.r.gpr[c.RAX] & ~@as(u64, 0xff00)) | (flags << 8);
    }
    return .next;
}

pub fn execFlagBit(s: c.St, insn: d.Insn) c.Exit {
    switch (insn.op) {
        0xf5 => s.r.rflags ^= c.CF,
        0xf8 => s.r.rflags &= ~c.CF,
        0xf9 => s.r.rflags |= c.CF,
        0xfc => s.r.rflags &= ~c.DF,
        0xfd => s.r.rflags |= c.DF,
        else => return c.gpf(s),
    }
    return .next;
}

pub fn execCmovcc(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const cc: u4 = @truncate(insn.op & 0xf);
    const val = try readRm(s, insn, next_rip, insn.op_size);
    if (c.evalCc(s.r.rflags, cc)) {
        c.setGpr(s.r, insn.regField(), insn.op_size, insn.has_rex, val);
    } else if (insn.op_size == 32) {
        s.r.gpr[insn.regField()] &= 0xffff_ffff;
    }
    return .next;
}

pub fn execSetcc(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const cc: u4 = @truncate(insn.op & 0xf);
    const v: u64 = @intFromBool(c.evalCc(s.r.rflags, cc));
    try writeRm(s, insn, next_rip, 8, v);
    return .next;
}

pub fn execShift(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const size: u8 = if ((insn.op & 1) == 0) 8 else insn.op_size;
    const raw_cnt: u8 = switch (insn.op) {
        0xc0, 0xc1 => @truncate(insn.imm),
        0xd0, 0xd1 => 1,
        else => @truncate(s.r.gpr[c.RCX] & 0xff),
    };
    const kind: u3 = @truncate((insn.modrm >> 3) & 7);
    // (a write access even with a count of 0)
    const old_val = try readRmForWrite(s, insn, next_rip, size);
    const res = shiftResult(s.r.rflags, kind, size, raw_cnt, old_val);
    try writeRm(s, insn, next_rip, size, res.v);
    s.r.rflags = res.f;
    return .next;
}

/// Group 2 (C0/C1/D0-D3) /kind of the size-bit value `old_val` by the
/// unmasked count `raw_cnt`: the result and the flags (`rflags` with CF, OF
/// and, for shifts, SZAP replaced; unchanged for a masked count of 0).
pub fn shiftResult(rflags: u64, kind: u3, size: u8, raw_cnt: u8, old_val: u64) struct { v: u64, f: u64 } {
    const mask_cnt: u8 = if (size == 64) 63 else 31;
    const count = raw_cnt & mask_cnt;
    if (count == 0) return .{ .v = old_val, .f = rflags };
    const m = widthMask(size);
    const sb = signBit(size);
    var v = old_val & m;
    var cf = (rflags & c.CF) != 0;
    var of = (rflags & c.OF) != 0;
    switch (kind) {
        0 => {
            const c_mod = count % size;
            if (c_mod != 0) {
                const sh: u6 = @intCast(c_mod);
                const rsh: u6 = @intCast(size - c_mod);
                v = ((v << sh) | (v >> rsh)) & m;
            }
            cf = (v & 1) != 0;
            of = (((v & sb) != 0) != cf);
        },
        1 => {
            const c_mod = count % size;
            if (c_mod != 0) {
                const sh: u6 = @intCast(c_mod);
                const lsh: u6 = @intCast(size - c_mod);
                v = ((v >> sh) | (v << lsh)) & m;
            }
            cf = (v & sb) != 0;
            const msb2 = (v >> @intCast(size - 2)) & 1;
            of = (((v & sb) != 0) != (msb2 != 0));
        },
        2 => {
            const c_mod = count % (size + 1);
            var step: u8 = 0;
            while (step < c_mod) : (step += 1) {
                const new_cf = (v & sb) != 0;
                v = ((v << 1) | @intFromBool(cf)) & m;
                cf = new_cf;
            }
            of = (((v & sb) != 0) != cf);
        },
        3 => {
            const c_mod = count % (size + 1);
            const pre_msb = (v & sb) != 0;
            of = pre_msb != cf;
            var step: u8 = 0;
            while (step < c_mod) : (step += 1) {
                const new_cf = (v & 1) != 0;
                v = (v >> 1) | (if (cf) sb else 0);
                cf = new_cf;
            }
        },
        4, 6 => {
            if (count >= size) {
                cf = if (count == size) (v & 1) != 0 else false;
                v = 0;
            } else {
                const sh: u6 = @intCast(count);
                cf = ((v >> @intCast(size - count)) & 1) != 0;
                v = (v << sh) & m;
            }
            of = (((v & sb) != 0) != cf);
        },
        5 => {
            of = (v & sb) != 0;
            if (count >= size) {
                cf = if (count == size) (v & sb) != 0 else false;
                v = 0;
            } else {
                const sh: u6 = @intCast(count);
                cf = ((v >> @intCast(count - 1)) & 1) != 0;
                v = v >> sh;
            }
        },
        7 => {
            of = false;
            const sx = sextVal(v, size);
            if (count >= size) {
                cf = (v & sb) != 0;
                v = if (cf) m else 0;
            } else {
                const sh: u6 = @intCast(count);
                cf = ((v >> @intCast(count - 1)) & 1) != 0;
                v = @as(u64, @bitCast(@as(i64, @bitCast(sx)) >> sh)) & m;
            }
        },
    }
    var f = rflags;
    if (kind >= 4) {
        f &= ~(c.CF | c.OF | c.SF | c.ZF | c.PF | c.AF);
        if (cf) f |= c.CF;
        if (count == 1 and of) f |= c.OF;
        if (v == 0) f |= c.ZF;
        if ((v & sb) != 0) f |= c.SF;
        f |= c.parity8(@truncate(v));
    } else {
        f &= ~(c.CF | c.OF);
        if (cf) f |= c.CF;
        if (count == 1 and of) f |= c.OF;
    }
    return .{ .v = v, .f = f };
}

pub fn execShldShrd(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const is_shrd = insn.op >= 0xac;
    const is_cl = (insn.op & 1) != 0;
    const size = insn.op_size;
    const raw_cnt: u8 = if (is_cl) @truncate(s.r.gpr[c.RCX] & 0xff) else @truncate(insn.imm);
    const count = raw_cnt & (if (size == 64) @as(u8, 63) else @as(u8, 31));
    const dst = try readRmForWrite(s, insn, next_rip, size);
    if (count == 0) {
        try writeRm(s, insn, next_rip, size, dst);
        return .next;
    }
    const src = c.getGpr(s.r, insn.regField(), size, insn.has_rex);
    const m = widthMask(size);
    const sb = signBit(size);
    var res: u64 = 0;
    var cf = false;
    var of = false;
    if (count <= size) {
        if (!is_shrd) {
            cf = ((dst >> @intCast(size - count)) & 1) != 0;
            const hi_part = if (count == size) 0 else (dst << @intCast(count)) & m;
            const lo_part = if (count == size) src & m else (src & m) >> @intCast(size - count);
            res = (hi_part | lo_part) & m;
            of = (((dst & sb) != 0) != ((res & sb) != 0));
        } else {
            cf = ((dst >> @intCast(count - 1)) & 1) != 0;
            const lo_part = if (count == size) 0 else (dst & m) >> @intCast(count);
            const hi_part = if (count == size) src & m else ((src & m) << @intCast(size - count)) & m;
            res = (hi_part | lo_part) & m;
            of = (((dst & sb) != 0) != ((res & sb) != 0));
        }
    }
    try writeRm(s, insn, next_rip, size, res);
    var f = s.r.rflags & ~(c.CF | c.OF | c.SF | c.ZF | c.PF | c.AF);
    if (cf) f |= c.CF;
    if (count == 1 and of) f |= c.OF;
    if (res == 0) f |= c.ZF;
    if ((res & sb) != 0) f |= c.SF;
    f |= c.parity8(@truncate(res));
    s.r.rflags = f;
    return .next;
}

fn mulSigned64(a: u64, b: u64) struct { hi: u64, lo: u64 } {
    const p = c.fpu.mul64(a, b);
    var hi = p.hi;
    if (@as(i64, @bitCast(a)) < 0) hi -%= b;
    if (@as(i64, @bitCast(b)) < 0) hi -%= a;
    return .{ .hi = hi, .lo = p.lo };
}

pub fn divmod128(hi_in: u64, lo_in: u64, den: u64) ?struct { q: u64, r: u64 } {
    if (den == 0 or hi_in >= den) return null;
    var rem = hi_in;
    var lo = lo_in;
    var q: u64 = 0;
    var i: u32 = 0;
    while (i < 64) : (i += 1) {
        const carry = (rem >> 63) != 0;
        const msb_lo = (lo >> 63) != 0;
        rem = (rem << 1) | @intFromBool(msb_lo);
        lo <<= 1;
        q <<= 1;
        if (carry or rem >= den) {
            rem -%= den;
            q |= 1;
        }
    }
    return .{ .q = q, .r = rem };
}

pub fn idiv128(hi_in: u64, lo_in: u64, d_in: u64) ?struct { q: u64, r: u64 } {
    if (d_in == 0) return null;
    const neg_num = (hi_in >> 63) != 0;
    const neg_den = (d_in >> 63) != 0;
    var hi = hi_in;
    var lo = lo_in;
    if (neg_num) {
        lo = 0 -% lo;
        hi = (~hi) +% @intFromBool(lo == 0);
    }
    const ud: u64 = if (neg_den) 0 -% d_in else d_in;
    const dm = divmod128(hi, lo, ud) orelse return null;
    const q_neg = neg_num != neg_den;
    if (!q_neg and dm.q > 0x7fff_ffff_ffff_ffff) return null;
    if (q_neg and dm.q > 0x8000_0000_0000_0000) return null;
    return .{
        .q = if (q_neg) 0 -% dm.q else dm.q,
        .r = if (neg_num) 0 -% dm.r else dm.r,
    };
}

fn imulSetFlags(r: *c.Regs, truncated: bool) void {
    var f = r.rflags & ~(c.CF | c.OF);
    if (truncated) f |= (c.CF | c.OF);
    r.rflags = f;
}

pub fn execImul2(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const size = insn.op_size;
    const a = sextVal(c.getGpr(s.r, insn.regField(), size, insn.has_rex), size);
    const b = sextVal(try readRm(s, insn, next_rip, size), size);
    const p = mulSigned64(a, b);
    const res = p.lo & widthMask(size);
    const trunc = sextVal(res, size) != p.lo or ((@as(i64, @bitCast(p.lo)) < 0) and p.hi != 0xffff_ffff_ffff_ffff) or ((@as(i64, @bitCast(p.lo)) >= 0) and p.hi != 0);
    c.setGpr(s.r, insn.regField(), size, insn.has_rex, res);
    imulSetFlags(s.r, trunc);
    return .next;
}

pub fn execImul3(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const size = insn.op_size;
    const a = sextVal(try readRm(s, insn, next_rip, size), size);
    const b = if (insn.op == 0x6b) sextVal(insn.imm, 8) else sextVal(insn.imm, if (size == 16) 16 else 32);
    const p = mulSigned64(a, b);
    const res = p.lo & widthMask(size);
    const trunc = sextVal(res, size) != p.lo or ((@as(i64, @bitCast(p.lo)) < 0) and p.hi != 0xffff_ffff_ffff_ffff) or ((@as(i64, @bitCast(p.lo)) >= 0) and p.hi != 0);
    c.setGpr(s.r, insn.regField(), size, insn.has_rex, res);
    imulSetFlags(s.r, trunc);
    return .next;
}

pub fn execGrp3(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const size: u8 = if (insn.op == 0xf6) 8 else insn.op_size;
    const sub: u3 = @truncate((insn.modrm >> 3) & 7);
    if (insn.p_lock and !insn.isReg() and c.smp and (sub == 2 or sub == 3)) {
        const va = try d.effectiveAddress(s, insn, next_rip);
        if (sub == 2) {
            _ = try atomicCasStepVa(s, va, size, stepNot, 0);
        } else {
            const old = try atomicCasStepVa(s, va, size, stepNeg, 0);
            _ = subWithBorrow(s.r, 0, old, 0, size);
        }
        return .next;
    }
    const val = if (sub == 2 or sub == 3) try readRmForWrite(s, insn, next_rip, size) else try readRm(s, insn, next_rip, size);
    switch (sub) {
        0, 1 => {
            const imm = if (size == 8) insn.imm & 0xff else if (size == 16) insn.imm & 0xffff else sextVal(insn.imm, 32);
            setLogicFlags(s.r, val & imm, size);
        },
        2 => try writeRm(s, insn, next_rip, size, (~val) & widthMask(size)),
        3 => {
            const res = subWithBorrow(s.r, 0, val, 0, size);
            try writeRm(s, insn, next_rip, size, res);
        },
        else => return mulDivAcc(s, sub, size, val),
    }
    return .next;
}

/// Group 3 /4-/7 (MUL, IMUL, DIV, IDIV) of rAX (and rDX) by the size-bit
/// operand `val`; #DE for a zero divisor or a quotient that does not fit.
pub fn mulDivAcc(s: c.St, sub: u3, size: u8, val: u64) c.Exit {
    switch (sub) {
        4 => {
            const a = c.getGpr(s.r, c.RAX, size, false);
            if (size == 8) {
                const prod: u16 = @as(u16, @as(u8, @truncate(a))) * @as(u16, @as(u8, @truncate(val)));
                c.setGpr(s.r, c.RAX, 16, false, prod);
                imulSetFlags(s.r, (prod >> 8) != 0);
            } else if (size == 16) {
                const prod: u32 = @as(u32, @as(u16, @truncate(a))) * @as(u32, @as(u16, @truncate(val)));
                c.setGpr(s.r, c.RAX, 16, false, prod & 0xffff);
                c.setGpr(s.r, c.RDX, 16, false, prod >> 16);
                imulSetFlags(s.r, (prod >> 16) != 0);
            } else if (size == 32) {
                const prod: u64 = (a & 0xffff_ffff) * (val & 0xffff_ffff);
                c.setGpr(s.r, c.RAX, 32, false, prod & 0xffff_ffff);
                c.setGpr(s.r, c.RDX, 32, false, prod >> 32);
                imulSetFlags(s.r, (prod >> 32) != 0);
            } else {
                const prod = c.fpu.mul64(a, val);
                s.r.gpr[c.RAX] = prod.lo;
                s.r.gpr[c.RDX] = prod.hi;
                imulSetFlags(s.r, prod.hi != 0);
            }
        },
        5 => {
            const a = sextVal(c.getGpr(s.r, c.RAX, size, false), size);
            const b = sextVal(val, size);
            if (size == 8) {
                const prod: i16 = @as(i16, @as(i8, @truncate(@as(i64, @bitCast(a))))) * @as(i16, @as(i8, @truncate(@as(i64, @bitCast(b)))));
                const u: u16 = @bitCast(prod);
                c.setGpr(s.r, c.RAX, 16, false, u);
                imulSetFlags(s.r, prod != @as(i8, @bitCast(@as(u8, @truncate(u)))));
            } else if (size == 16) {
                const prod: i32 = @as(i32, @as(i16, @truncate(@as(i64, @bitCast(a))))) * @as(i32, @as(i16, @truncate(@as(i64, @bitCast(b)))));
                const u: u32 = @bitCast(prod);
                c.setGpr(s.r, c.RAX, 16, false, u & 0xffff);
                c.setGpr(s.r, c.RDX, 16, false, u >> 16);
                imulSetFlags(s.r, prod != @as(i16, @bitCast(@as(u16, @truncate(u)))));
            } else if (size == 32) {
                const prod: i64 = @as(i64, @as(i32, @truncate(@as(i64, @bitCast(a))))) * @as(i64, @as(i32, @truncate(@as(i64, @bitCast(b)))));
                const u: u64 = @bitCast(prod);
                c.setGpr(s.r, c.RAX, 32, false, u & 0xffff_ffff);
                c.setGpr(s.r, c.RDX, 32, false, u >> 32);
                imulSetFlags(s.r, prod != @as(i32, @bitCast(@as(u32, @truncate(u)))));
            } else {
                const prod = mulSigned64(a, b);
                s.r.gpr[c.RAX] = prod.lo;
                s.r.gpr[c.RDX] = prod.hi;
                const neg_lo = @as(i64, @bitCast(prod.lo)) < 0;
                imulSetFlags(s.r, prod.hi != (if (neg_lo) @as(u64, 0xffff_ffff_ffff_ffff) else @as(u64, 0)));
            }
        },
        6 => {
            if (val == 0) return c.fpe(s, 1);
            if (size == 8) {
                const ax: u16 = @truncate(s.r.gpr[c.RAX]);
                const den: u16 = @truncate(val);
                const q = ax / den;
                if (q > 0xff) return c.fpe(s, 1);
                const rem = ax % den;
                c.setGpr(s.r, c.RAX, 16, false, (rem << 8) | q);
            } else if (size == 16) {
                const num: u32 = @truncate(((s.r.gpr[c.RDX] & 0xffff) << 16) | (s.r.gpr[c.RAX] & 0xffff));
                const den: u32 = @truncate(val);
                const q = num / den;
                if (q > 0xffff) return c.fpe(s, 1);
                c.setGpr(s.r, c.RAX, 16, false, q);
                c.setGpr(s.r, c.RDX, 16, false, num % den);
            } else if (size == 32) {
                const num: u64 = ((s.r.gpr[c.RDX] & 0xffff_ffff) << 32) | (s.r.gpr[c.RAX] & 0xffff_ffff);
                const q = num / val;
                if (q > 0xffff_ffff) return c.fpe(s, 1);
                c.setGpr(s.r, c.RAX, 32, false, q);
                c.setGpr(s.r, c.RDX, 32, false, num % val);
            } else {
                const dm = divmod128(s.r.gpr[c.RDX], s.r.gpr[c.RAX], val) orelse return c.fpe(s, 1);
                s.r.gpr[c.RAX] = dm.q;
                s.r.gpr[c.RDX] = dm.r;
            }
        },
        7 => {
            if (val == 0) return c.fpe(s, 1);
            if (size == 8) {
                const ax: i16 = @bitCast(@as(u16, @truncate(s.r.gpr[c.RAX])));
                const den: i16 = @as(i8, @bitCast(@as(u8, @truncate(val))));
                if (ax == -32768 and den == -1) return c.fpe(s, 1);
                const q = @divTrunc(ax, den);
                if (q < -128 or q > 127) return c.fpe(s, 1);
                const rem = @rem(ax, den);
                const uq: u8 = @bitCast(@as(i8, @intCast(q)));
                const ur: u8 = @bitCast(@as(i8, @intCast(rem)));
                c.setGpr(s.r, c.RAX, 16, false, (@as(u16, ur) << 8) | uq);
            } else if (size == 16) {
                const num: i32 = @bitCast(@as(u32, @truncate(((s.r.gpr[c.RDX] & 0xffff) << 16) | (s.r.gpr[c.RAX] & 0xffff))));
                const den: i32 = @as(i16, @bitCast(@as(u16, @truncate(val))));
                if (num == std.math.minInt(i32) and den == -1) return c.fpe(s, 1);
                const q = @divTrunc(num, den);
                if (q < -32768 or q > 32767) return c.fpe(s, 1);
                const rem = @rem(num, den);
                c.setGpr(s.r, c.RAX, 16, false, @bitCast(@as(i64, q)));
                c.setGpr(s.r, c.RDX, 16, false, @bitCast(@as(i64, rem)));
            } else if (size == 32) {
                const num: i64 = @bitCast(((s.r.gpr[c.RDX] & 0xffff_ffff) << 32) | (s.r.gpr[c.RAX] & 0xffff_ffff));
                const den: i64 = @as(i32, @bitCast(@as(u32, @truncate(val))));
                if (num == std.math.minInt(i64) and den == -1) return c.fpe(s, 1);
                const q = @divTrunc(num, den);
                if (q < std.math.minInt(i32) or q > std.math.maxInt(i32)) return c.fpe(s, 1);
                const rem = @rem(num, den);
                c.setGpr(s.r, c.RAX, 32, false, @bitCast(q));
                c.setGpr(s.r, c.RDX, 32, false, @bitCast(rem));
            } else {
                const dm = idiv128(s.r.gpr[c.RDX], s.r.gpr[c.RAX], val) orelse return c.fpe(s, 1);
                s.r.gpr[c.RAX] = dm.q;
                s.r.gpr[c.RDX] = dm.r;
            }
        },
        else => unreachable,
    }
    return .next;
}

pub fn execGrp4(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const sub: u3 = @truncate((insn.modrm >> 3) & 7);
    if (sub > 1) return c.ill(s, insn.rawWord());
    if (insn.p_lock and !insn.isReg() and c.smp) {
        return execLockIncDec(s, insn, next_rip, 8, sub == 1);
    }
    try execIncDecRm(s, insn, next_rip, 8, sub == 1);
    return .next;
}

/// INC or DEC of a register or memory operand (FE /0-1, FF /0-1).
pub fn execIncDecRm(s: c.St, insn: d.Insn, next_rip: u64, size: u8, is_dec: bool) c.Error!void {
    const old_cf = s.r.rflags & c.CF;
    const v = try readRmForWrite(s, insn, next_rip, size);
    const res = if (is_dec) subWithBorrow(s.r, v, 1, 0, size) else addWithCarry(s.r, v, 1, 0, size);
    s.r.rflags = (s.r.rflags & ~c.CF) | old_cf;
    try writeRm(s, insn, next_rip, size, res);
}

pub fn execBitTest(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const size = insn.op_size;
    const kind: u3 = switch (insn.op) {
        0xa3 => 4,
        0xab => 5,
        0xb3 => 6,
        0xbb => 7,
        else => @truncate((insn.modrm >> 3) & 7),
    };
    if (kind < 4) return c.ill(s, insn.rawWord());
    const bit_off_raw: i64 = if (insn.op == 0xba)
        @as(i64, @as(u8, @truncate(insn.imm)) & (if (size == 64) @as(u8, 63) else @as(u8, size - 1)))
    else
        @bitCast(sextVal(c.getGpr(s.r, insn.regField(), size, insn.has_rex), size));

    const size_bytes: i64 = size >> 3;
    var val: u64 = 0;
    var bit_in_word: u6 = 0;
    var mem_va: u64 = 0;
    if (insn.isReg()) {
        val = c.getGpr(s.r, insn.rmField(), size, insn.has_rex);
        bit_in_word = @intCast(@as(u64, @bitCast(bit_off_raw)) & (size - 1));
    } else {
        const base_va = try d.effectiveAddress(s, insn, next_rip);
        if (insn.op == 0xba) {
            mem_va = base_va;
            bit_in_word = @intCast(@as(u64, @bitCast(bit_off_raw)) & (size - 1));
        } else {
            const word_off = @divFloor(bit_off_raw, size);
            const bit_rem = @mod(bit_off_raw, size);
            mem_va = base_va +% @as(u64, @bitCast(word_off * size_bytes));
            mem_va = try c.checkAccessVa(s, mem_va);
            bit_in_word = @intCast(bit_rem);
        }
        if (insn.p_lock and kind != 4 and c.smp) {
            const mask = @as(u64, 1) << bit_in_word;
            const old = switch (kind) {
                5 => try atomicRmwVa(s, mem_va, size, .Or, mask),
                6 => try atomicRmwVa(s, mem_va, size, .And, ~mask),
                7 => try atomicRmwVa(s, mem_va, size, .Xor, mask),
                else => unreachable,
            };
            if ((old & mask) != 0) s.r.rflags |= c.CF else s.r.rflags &= ~c.CF;
            return .next;
        }
        val = readVaSized(s, mem_va, size) catch |err| return if (kind == 4) err else c.rmwReadError(s, err);
    }
    const mask = @as(u64, 1) << bit_in_word;
    const cf = (val & mask) != 0;
    const new_val = switch (kind) {
        4 => val,
        5 => val | mask,
        6 => val & ~mask,
        7 => val ^ mask,
        else => unreachable,
    };
    if (kind != 4) {
        if (insn.isReg()) {
            c.setGpr(s.r, insn.rmField(), size, insn.has_rex, new_val);
        } else {
            switch (size) {
                16 => try c.writeMem(s, u16, mem_va, @truncate(new_val)),
                32 => try c.writeMem(s, u32, mem_va, @truncate(new_val)),
                else => try c.writeMem(s, u64, mem_va, new_val),
            }
        }
    }
    if (cf) s.r.rflags |= c.CF else s.r.rflags &= ~c.CF;
    return .next;
}

pub fn execBitScan(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const size = insn.op_size;
    const val = try readRm(s, insn, next_rip, size) & widthMask(size);
    const is_rev = insn.op == 0xbd;
    if (insn.p_f3) {
        if (is_rev and !c.has(s, .lzcnt)) return execBitScanCore(s, insn, val, size, is_rev);
        if (!is_rev and !c.has(s, .bmi1)) return execBitScanCore(s, insn, val, size, is_rev);
        const cnt: u64 = if (val == 0) size else if (is_rev) switch (size) {
            16 => @clz(@as(u16, @truncate(val))),
            32 => @clz(@as(u32, @truncate(val))),
            else => @clz(val),
        } else switch (size) {
            16 => @ctz(@as(u16, @truncate(val))),
            32 => @ctz(@as(u32, @truncate(val))),
            else => @ctz(val),
        };
        c.setGpr(s.r, insn.regField(), size, insn.has_rex, cnt);
        var f = s.r.rflags & ~(c.CF | c.ZF);
        if (val == 0) f |= c.CF;
        if (cnt == 0) f |= c.ZF;
        s.r.rflags = f;
        return .next;
    }
    return execBitScanCore(s, insn, val, size, is_rev);
}

fn execBitScanCore(s: c.St, insn: d.Insn, val: u64, size: u8, is_rev: bool) c.Exit {
    if (val == 0) {
        s.r.rflags |= c.ZF;
        if (size == 32) s.r.gpr[insn.regField()] &= 0xffff_ffff;
    } else {
        s.r.rflags &= ~c.ZF;
        const bit: u64 = if (is_rev) (size - 1 - @as(u64, switch (size) {
            16 => @clz(@as(u16, @truncate(val))),
            32 => @clz(@as(u32, @truncate(val))),
            else => @clz(val),
        })) else @as(u64, switch (size) {
            16 => @ctz(@as(u16, @truncate(val))),
            32 => @ctz(@as(u32, @truncate(val))),
            else => @ctz(val),
        });
        c.setGpr(s.r, insn.regField(), size, insn.has_rex, bit);
    }
    return .next;
}

pub fn execPopcnt(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    if (!c.has(s, .popcnt)) return c.ill(s, insn.rawWord());
    const size = insn.op_size;
    const val = try readRm(s, insn, next_rip, size) & widthMask(size);
    const cnt: u64 = @popCount(val);
    c.setGpr(s.r, insn.regField(), size, insn.has_rex, cnt);
    var f = s.r.rflags & ~(c.CF | c.OF | c.SF | c.ZF | c.AF | c.PF);
    if (cnt == 0) f |= c.ZF;
    s.r.rflags = f;
    return .next;
}

pub fn execBswap(s: c.St, insn: d.Insn) c.Exit {
    const idx = insn.opReg();
    if (insn.op_size == 64) {
        s.r.gpr[idx] = @byteSwap(s.r.gpr[idx]);
    } else {
        const v: u32 = @truncate(s.r.gpr[idx]);
        s.r.gpr[idx] = @byteSwap(v);
    }
    return .next;
}

pub fn execMovbe(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    if (!c.has(s, .movbe) or insn.isReg()) return c.ill(s, insn.rawWord());
    const size = insn.op_size;
    if (insn.op == 0xf0) {
        const raw = try readRm(s, insn, next_rip, size);
        const sw = switch (size) {
            16 => @as(u64, @byteSwap(@as(u16, @truncate(raw)))),
            32 => @as(u64, @byteSwap(@as(u32, @truncate(raw)))),
            else => @byteSwap(raw),
        };
        c.setGpr(s.r, insn.regField(), size, insn.has_rex, sw);
    } else {
        const v = c.getGpr(s.r, insn.regField(), size, insn.has_rex);
        const sw = switch (size) {
            16 => @as(u64, @byteSwap(@as(u16, @truncate(v)))),
            32 => @as(u64, @byteSwap(@as(u32, @truncate(v)))),
            else => @byteSwap(v),
        };
        try writeRm(s, insn, next_rip, size, sw);
    }
    return .next;
}

pub fn execCrc32(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    if (!c.has(s, .sse4_2)) return c.ill(s, insn.rawWord());
    const src_size: u8 = if (insn.op == 0xf0) 8 else if (insn.p_66) 16 else if (insn.rexW()) 64 else 32;
    const dst_size: u8 = if (insn.rexW()) 64 else 32;
    const src = try readRm(s, insn, next_rip, src_size);
    var crc: u32 = @truncate(c.getGpr(s.r, insn.regField(), 32, insn.has_rex));
    const nbytes: usize = src_size >> 3;
    var tmp = src;
    for (0..nbytes) |_| {
        crc ^= @as(u8, @truncate(tmp));
        tmp >>= 8;
        for (0..8) |_| {
            crc = if ((crc & 1) != 0) (crc >> 1) ^ 0x82f63b78 else (crc >> 1);
        }
    }
    c.setGpr(s.r, insn.regField(), dst_size, insn.has_rex, crc);
    return .next;
}

pub fn execAdcxAdox(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const size: u8 = if (insn.rexW()) 64 else 32;
    const is_of = insn.p_f3;
    // (#UD before any access to the operand)
    if (!is_of and !insn.p_66) return c.ill(s, insn.rawWord());
    const a = c.getGpr(s.r, insn.regField(), size, insn.has_rex);
    const b = try readRm(s, insn, next_rip, size);
    const cin: u64 = if (is_of) @intFromBool((s.r.rflags & c.OF) != 0) else @intFromBool((s.r.rflags & c.CF) != 0);
    const m = widthMask(size);
    const ua = a & m;
    const ub = b & m;
    const s1 = ua +% ub;
    const s2 = s1 +% cin;
    const cout = (s1 < ua) or (s2 < s1) or (size < 64 and (s2 >> @intCast(size)) != 0);
    c.setGpr(s.r, insn.regField(), size, insn.has_rex, s2 & m);
    if (is_of) {
        if (cout) s.r.rflags |= c.OF else s.r.rflags &= ~c.OF;
    } else {
        if (cout) s.r.rflags |= c.CF else s.r.rflags &= ~c.CF;
    }
    return .next;
}

pub fn execMovnti(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    if (insn.isReg()) return c.ill(s, insn.rawWord());
    const size: u8 = if (insn.rexW()) 64 else 32;
    const v = c.getGpr(s.r, insn.regField(), size, insn.has_rex);
    try writeRm(s, insn, next_rip, size, v);
    return .next;
}

pub fn execVexBmi(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const size: u8 = if (insn.rexW()) 64 else 32;
    const m = widthMask(size);
    const sb = signBit(size);
    const rmv = try readRm(s, insn, next_rip, size) & m;
    const vvvv = c.getGpr(s.r, insn.vex_vvvv, size, true) & m;
    switch (insn.op) {
        0xf2 => {
            if (insn.vex_pp != 0 or !c.has(s, .bmi1)) return c.ill(s, insn.rawWord());
            const res = (~vvvv) & rmv;
            c.setGpr(s.r, insn.regField(), size, true, res);
            var f = s.r.rflags & ~(c.CF | c.OF | c.ZF | c.SF);
            if (res == 0) f |= c.ZF;
            if ((res & sb) != 0) f |= c.SF;
            s.r.rflags = f;
        },
        0xf3 => {
            if (insn.vex_pp != 0 or !c.has(s, .bmi1)) return c.ill(s, insn.rawWord());
            const sub: u3 = @truncate((insn.modrm >> 3) & 7);
            const res = switch (sub) {
                1 => rmv & (rmv -% 1),
                2 => rmv ^ (rmv -% 1),
                3 => rmv & (0 -% rmv),
                else => return c.ill(s, insn.rawWord()),
            };
            c.setGpr(s.r, insn.vex_vvvv, size, true, res);
            var f = s.r.rflags & ~(c.CF | c.OF | c.ZF | c.SF);
            if (sub == 3) {
                if (rmv != 0) f |= c.CF;
            } else {
                if (rmv == 0) f |= c.CF;
            }
            if (res == 0) f |= c.ZF;
            if ((res & sb) != 0) f |= c.SF;
            s.r.rflags = f;
        },
        0xf5 => {
            if (!c.has(s, .bmi2)) return c.ill(s, insn.rawWord());
            switch (insn.vex_pp) {
                0 => {
                    const idx: u8 = @truncate(vvvv & 0xff);
                    const res = if (idx >= size) rmv else rmv & ((@as(u64, 1) << @intCast(idx)) - 1);
                    c.setGpr(s.r, insn.regField(), size, true, res);
                    var f = s.r.rflags & ~(c.CF | c.OF | c.ZF | c.SF);
                    if (idx >= size) f |= c.CF;
                    if (res == 0) f |= c.ZF;
                    if ((res & sb) != 0) f |= c.SF;
                    s.r.rflags = f;
                },
                2 => {
                    var res: u64 = 0;
                    var mask = rmv;
                    var dbit: u64 = 1;
                    while (mask != 0) {
                        const lsb = mask & (0 -% mask);
                        if ((vvvv & lsb) != 0) res |= dbit;
                        dbit <<= 1;
                        mask &= mask -% 1;
                    }
                    c.setGpr(s.r, insn.regField(), size, true, res);
                },
                3 => {
                    var res: u64 = 0;
                    var mask = rmv;
                    var sbit: u64 = 1;
                    while (mask != 0) {
                        const lsb = mask & (0 -% mask);
                        if ((vvvv & sbit) != 0) res |= lsb;
                        sbit <<= 1;
                        mask &= mask -% 1;
                    }
                    c.setGpr(s.r, insn.regField(), size, true, res);
                },
                1 => return c.ill(s, insn.rawWord()),
            }
        },
        0xf6 => {
            if (insn.vex_pp != 3 or !c.has(s, .bmi2)) return c.ill(s, insn.rawWord());
            const a = c.getGpr(s.r, c.RDX, size, true) & m;
            if (size == 32) {
                const prod = a * rmv;
                c.setGpr(s.r, insn.vex_vvvv, 32, true, prod & 0xffff_ffff);
                c.setGpr(s.r, insn.regField(), 32, true, prod >> 32);
            } else {
                const prod = c.fpu.mul64(a, rmv);
                c.setGpr(s.r, insn.vex_vvvv, 64, true, prod.lo);
                c.setGpr(s.r, insn.regField(), 64, true, prod.hi);
            }
        },
        0xf7 => {
            switch (insn.vex_pp) {
                0 => {
                    if (!c.has(s, .bmi1)) return c.ill(s, insn.rawWord());
                    const start: u8 = @truncate(vvvv & 0xff);
                    const len: u8 = @truncate((vvvv >> 8) & 0xff);
                    var res: u64 = 0;
                    if (start < size and len > 0) {
                        const shifted = rmv >> @intCast(start);
                        if (len >= size) {
                            res = shifted;
                        } else {
                            res = shifted & ((@as(u64, 1) << @intCast(len)) - 1);
                        }
                    }
                    c.setGpr(s.r, insn.regField(), size, true, res);
                    var f = s.r.rflags & ~(c.CF | c.OF | c.ZF);
                    if (res == 0) f |= c.ZF;
                    s.r.rflags = f;
                },
                1 => {
                    if (!c.has(s, .bmi2)) return c.ill(s, insn.rawWord());
                    const sh: u6 = @intCast(vvvv & (size - 1));
                    const res = (rmv << sh) & m;
                    c.setGpr(s.r, insn.regField(), size, true, res);
                },
                2 => {
                    if (!c.has(s, .bmi2)) return c.ill(s, insn.rawWord());
                    const sh: u6 = @intCast(vvvv & (size - 1));
                    const sx = sextVal(rmv, size);
                    const res = @as(u64, @bitCast(@as(i64, @bitCast(sx)) >> sh)) & m;
                    c.setGpr(s.r, insn.regField(), size, true, res);
                },
                3 => {
                    if (!c.has(s, .bmi2)) return c.ill(s, insn.rawWord());
                    const sh: u6 = @intCast(vvvv & (size - 1));
                    const res = (rmv >> sh) & m;
                    c.setGpr(s.r, insn.regField(), size, true, res);
                },
            }
        },
        else => return c.ill(s, insn.rawWord()),
    }
    return .next;
}

pub fn execVexRorx(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    if (insn.vex_pp != 3 or !c.has(s, .bmi2)) return c.ill(s, insn.rawWord());
    const size: u8 = if (insn.rexW()) 64 else 32;
    const v = try readRm(s, insn, next_rip, size) & widthMask(size);
    const cnt: u6 = @intCast(insn.imm & (size - 1));
    const res = if (size == 64) std.math.rotr(u64, v, cnt) else std.math.rotr(u32, @truncate(v), @as(u5, @intCast(cnt)));
    c.setGpr(s.r, insn.regField(), size, true, res);
    return .next;
}

pub fn execBcd(s: c.St, insn: d.Insn) c.Exit {
    if (!insn.is_compat) return c.ill(s, insn.rawWord());
    const al: u8 = @truncate(s.r.gpr[c.RAX]);
    const ah: u8 = @truncate(s.r.gpr[c.RAX] >> 8);
    const cf = (s.r.rflags & c.CF) != 0;
    const af = (s.r.rflags & c.AF) != 0;
    switch (insn.op) {
        0x27 => {
            var new_al = al;
            var new_cf = false;
            const new_af = (al & 0x0f) > 9 or af;
            if (new_af) {
                const sum: u16 = @as(u16, new_al) + 6;
                new_al = @truncate(sum);
                new_cf = cf or (sum > 0xff);
            } else {
                new_cf = cf;
            }
            if (al > 0x99 or cf) {
                new_al +%= 0x60;
                new_cf = true;
            }
            c.setGpr(s.r, c.RAX, 8, false, new_al);
            var f = s.r.rflags & ~(c.CF | c.AF | c.SF | c.ZF | c.PF);
            if (new_cf) f |= c.CF;
            if (new_af) f |= c.AF;
            if (new_al == 0) f |= c.ZF;
            if ((new_al & 0x80) != 0) f |= c.SF;
            f |= c.parity8(new_al);
            s.r.rflags = f;
        },
        0x2f => {
            var new_al = al;
            var new_cf = false;
            const new_af = (al & 0x0f) > 9 or af;
            if (new_af) {
                const diff: i16 = @as(i16, new_al) - 6;
                new_al = @truncate(@as(u16, @bitCast(diff)));
                new_cf = cf or (diff < 0);
            } else {
                new_cf = cf;
            }
            if (al > 0x99 or cf) {
                new_al -%= 0x60;
                new_cf = true;
            }
            c.setGpr(s.r, c.RAX, 8, false, new_al);
            var f = s.r.rflags & ~(c.CF | c.AF | c.SF | c.ZF | c.PF);
            if (new_cf) f |= c.CF;
            if (new_af) f |= c.AF;
            if (new_al == 0) f |= c.ZF;
            if ((new_al & 0x80) != 0) f |= c.SF;
            f |= c.parity8(new_al);
            s.r.rflags = f;
        },
        0x37, 0x3f => {
            var new_al = al;
            var new_ah = ah;
            var new_cf = false;
            var new_af = false;
            if ((al & 0x0f) > 9 or af) {
                if (insn.op == 0x37) {
                    new_al +%= 6;
                    new_ah +%= 1;
                } else {
                    new_al -%= 6;
                    new_ah -%= 1;
                }
                new_cf = true;
                new_af = true;
            }
            new_al &= 0x0f;
            c.setGpr(s.r, c.RAX, 16, false, (@as(u16, new_ah) << 8) | new_al);
            var f = s.r.rflags & ~(c.CF | c.AF);
            if (new_cf) f |= c.CF;
            if (new_af) f |= c.AF;
            s.r.rflags = f;
        },
        else => unreachable,
    }
    return .next;
}

pub fn execAamAad(s: c.St, insn: d.Insn) c.Exit {
    if (!insn.is_compat) return c.ill(s, insn.rawWord());
    const base: u8 = @truncate(insn.imm);
    const al: u8 = @truncate(s.r.gpr[c.RAX]);
    const ah: u8 = @truncate(s.r.gpr[c.RAX] >> 8);
    if (insn.op == 0xd4) {
        if (base == 0) return c.fpe(s, 1);
        const new_ah = al / base;
        const new_al = al % base;
        c.setGpr(s.r, c.RAX, 16, false, (@as(u16, new_ah) << 8) | new_al);
        setLogicFlags(s.r, new_al, 8);
    } else {
        const new_al: u8 = al +% (ah *% base);
        c.setGpr(s.r, c.RAX, 16, false, new_al);
        setLogicFlags(s.r, new_al, 8);
    }
    return .next;
}

pub fn execSalc(s: c.St, insn: d.Insn) c.Exit {
    if (!insn.is_compat) return c.ill(s, insn.rawWord());
    const v: u8 = if ((s.r.rflags & c.CF) != 0) 0xff else 0x00;
    c.setGpr(s.r, c.RAX, 8, false, v);
    return .next;
}

pub fn execXlat(s: c.St, insn: d.Insn) c.Error!c.Exit {
    const offset = c.getAddrReg(s.r, c.RBX, insn.addr_size) +% (s.r.gpr[c.RAX] & 0xff);
    const masked = if (insn.addr_size == 32) offset & 0xffff_ffff else if (insn.addr_size == 16) offset & 0xffff else offset;
    const va = try c.checkAccessVa(s, c.segmentAddress(s, d.effectiveSegment(insn), masked));
    const b = try c.readMem(s, u8, va);
    c.setGpr(s.r, c.RAX, 8, false, b);
    return .next;
}

pub fn execPushaPopa(s: c.St, insn: d.Insn) c.Error!c.Exit {
    if (!insn.is_compat) return c.ill(s, insn.rawWord());
    const sz: u8 = if (insn.p_66) 16 else 32;
    const step: u64 = sz >> 3;
    var sp = s.r.gpr[c.RSP] & 0xffff_ffff;
    if (insn.op == 0x60) {
        const start = c.segmentAddress(s, 3, c.maskVa(s.r, sp -% 8 * step));
        try c.checkSegmentAccess(s, start, 8 * step, true);
        // Eight pushes, EAX's first at the highest address. As on hardware,
        // a page fault in one leaves the earlier ones in memory, and ESP as
        // it was.
        const orig_sp = sp;
        for (0..8) |i| {
            sp -%= step;
            const v = if (i == 4) orig_sp else c.getGpr(s.r, @intCast(i), sz, false);
            if (sz == 16) try c.writeMem(s, u16, c.segmentAddress(s, 3, sp), @truncate(v)) else try c.writeMem(s, u32, c.segmentAddress(s, 3, sp), @truncate(v));
        }
        c.setGpr(s.r, c.RSP, 32, false, sp);
    } else {
        // Eight pops, EDI's first: a page fault leaves the registers before
        // it loaded, and ESP as it was.
        for (0..8) |idx| {
            const v: u64 = if (sz == 16) try c.readMem(s, u16, c.segmentAddress(s, 3, sp)) else try c.readMem(s, u32, c.segmentAddress(s, 3, sp));
            if (idx != 3) c.setGpr(s.r, @intCast(7 - idx), sz, false, v);
            sp +%= step;
        }
        c.setGpr(s.r, c.RSP, 32, false, sp);
    }
    return .next;
}

pub fn execBound(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    if (!insn.is_compat or insn.isReg()) return c.ill(s, insn.rawWord());
    const va = try d.effectiveAddress(s, insn, next_rip);
    const sz = insn.op_size;
    const idx = sextVal(c.getGpr(s.r, insn.regField(), sz, false), sz);
    const lo = sextVal(if (sz == 16) try c.readMem(s, u16, va) else try c.readMem(s, u32, va), sz);
    const hi = sextVal(if (sz == 16) try c.readMem(s, u16, va +% 2) else try c.readMem(s, u32, va +% 4), sz);
    const si: i64 = @bitCast(idx);
    const slo: i64 = @bitCast(lo);
    const shi: i64 = @bitCast(hi);
    if (si < slo or si > shi) return c.exception(s, 5, 0, null);
    return .next;
}

pub fn execArpl(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const a = try readRm(s, insn, next_rip, 16);
    const b = c.getGpr(s.r, insn.regField(), 16, false);
    if ((a & 3) < (b & 3)) {
        try writeRm(s, insn, next_rip, 16, (a & ~@as(u64, 3)) | (b & 3));
        s.r.rflags |= c.ZF;
    } else {
        s.r.rflags &= ~c.ZF;
    }
    return .next;
}

fn readStackSized(s: c.St, offset: u64, size: u8) c.Error!u64 {
    const va = c.segmentAddress(s, 3, offset);
    return switch (size) {
        16 => try c.readMem(s, u16, va),
        32 => try c.readMem(s, u32, va),
        else => try c.readMem(s, u64, va),
    };
}

fn writeStackSized(s: c.St, offset: u64, size: u8, v: u64) c.Error!void {
    const va = c.segmentAddress(s, 3, offset);
    switch (size) {
        16 => try c.writeMem(s, u16, va, @truncate(v)),
        32 => try c.writeMem(s, u32, va, @truncate(v)),
        else => try c.writeMem(s, u64, va, v),
    }
}

/// ENTER's frame copy (a nesting level above 0), out of line: its 31
/// slots would otherwise sit in every ENTER and LEAVE's frame. All reads
/// and the last write check come before the first store. Returns the new
/// stack pointer before the allocation.
noinline fn enterNested(s: c.St, sz: u8, nest: u6, old_bp: u64, frame_tmp: u64, low: u64) c.Error!u64 {
    const step: u64 = sz >> 3;
    var frames: [31]u64 = undefined;
    var bp = old_bp;
    for (frames[0 .. nest - 1]) |*fv| {
        bp -%= step;
        fv.* = try readStackSized(s, c.maskVa(s.r, bp), sz);
    }
    try s.m.probe(try c.checkAccessRange(s, low, step), .write);
    var sp = frame_tmp;
    try writeStackSized(s, sp, sz, old_bp);
    for (frames[0 .. nest - 1]) |fv| {
        sp = c.maskVa(s.r, sp -% step);
        try writeStackSized(s, sp, sz, fv);
    }
    sp = c.maskVa(s.r, sp -% step);
    try writeStackSized(s, sp, sz, frame_tmp);
    return sp;
}

pub fn execEnterLeave(s: c.St, insn: d.Insn) c.Error!c.Exit {
    const sz: u8 = if (insn.p_66) 16 else if (insn.is_compat) 32 else 64;
    const step: u64 = sz >> 3;
    if (insn.op == 0xc9) {
        const bp = if (insn.is_compat) s.r.gpr[c.RBP] & 0xffff_ffff else s.r.gpr[c.RBP];
        const v: u64 = switch (sz) {
            16 => try c.readMem(s, u16, c.segmentAddress(s, 3, bp)),
            32 => try c.readMem(s, u32, c.segmentAddress(s, 3, bp)),
            else => try c.readMem(s, u64, c.segmentAddress(s, 3, bp)),
        };
        c.setGpr(s.r, c.RBP, sz, false, v);
        c.setGpr(s.r, c.RSP, if (insn.is_compat) 32 else 64, false, bp +% step);
    } else {
        const alloc_sz: u64 = insn.imm & 0xffff;
        const nest: u6 = @intCast(insn.imm2 & 31);
        const sp0 = if (insn.is_compat) s.r.gpr[c.RSP] & 0xffff_ffff else s.r.gpr[c.RSP];
        const old_bp = c.getGpr(s.r, c.RBP, sz, false);
        const frame_tmp = c.maskVa(s.r, sp0 -% step);
        // All reads and write checks come before the first store, so a
        // fault leaves memory as it was (the stores are at most 33 slots).
        const slots: u64 = if (nest == 0) 1 else @as(u64, nest) + 1;
        const low = c.segmentAddress(s, 3, c.maskVa(s.r, sp0 -% slots * step));
        try c.checkSegmentAccess(s, low, slots * step, true);
        const high = c.segmentAddress(s, 3, frame_tmp);
        try c.probeAccess(s, try c.checkAccessRange(s, high, step), step, .write);
        const sp = if (nest == 0) blk: {
            try s.m.probe(try c.checkAccessRange(s, low, step), .write);
            try writeStackSized(s, frame_tmp, sz, old_bp);
            break :blk frame_tmp;
        } else try enterNested(s, sz, nest, old_bp, frame_tmp, low);
        c.setGpr(s.r, c.RBP, sz, false, frame_tmp);
        c.setGpr(s.r, c.RSP, if (insn.is_compat) 32 else 64, false, sp -% alloc_sz);
    }
    return .next;
}
