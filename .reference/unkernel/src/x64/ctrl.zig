// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
const std = @import("std");
const builtin = @import("builtin");
const c = @import("state.zig");
const d = @import("decode.zig");
const alu = @import("alu.zig");
const sse_avx = @import("sse_avx.zig");
const x87 = @import("x87.zig");
const segments = @import("segment.zig");
const core = @import("../cpu/core.zig");
const Cpu = @import("../emu/kwemu.zig").Cpu;

// Every x86 locked RMW participates, including aligned host atomics. Otherwise
// an unaligned software RMW can overwrite an overlapping aligned host RMW.
// Public: compiled code takes it around its inline atomics (jit/mem.zig).
pub var pair_lock: u32 align(64) = 0;

pub inline fn lockPair() void {
    if (!c.smp) return;
    while (@cmpxchgWeak(u32, &pair_lock, 0, 1, .acquire, .monotonic) != null) {}
}

pub inline fn unlockPair() void {
    if (!c.smp) return;
    @atomicStore(u32, &pair_lock, 0, .release);
}

inline fn stackSize(insn: d.Insn) u8 {
    if (!insn.is_compat and insn.rexW()) return 64;
    if (insn.p_66) return 16;
    return if (insn.is_compat) 32 else 64;
}

inline fn pushVal(s: c.St, sz: u8, val: u64) c.Error!void {
    const step: u64 = sz >> 3;
    const sp_sz: u8 = if (s.r.is_compat != 0) 32 else 64;
    const new_sp = c.maskVa(s.r, s.r.gpr[c.RSP] -% step);
    switch (sz) {
        16 => try c.writeMem(s, u16, c.segmentAddress(s, 3, new_sp), @truncate(val)),
        32 => try c.writeMem(s, u32, c.segmentAddress(s, 3, new_sp), @truncate(val)),
        else => try c.writeMem(s, u64, c.segmentAddress(s, 3, new_sp), val),
    }
    c.setGpr(s.r, c.RSP, sp_sz, false, new_sp);
}

inline fn popVal(s: c.St, sz: u8) c.Error!u64 {
    const step: u64 = sz >> 3;
    const sp_sz: u8 = if (s.r.is_compat != 0) 32 else 64;
    const sp = c.maskVa(s.r, s.r.gpr[c.RSP]);
    const val: u64 = switch (sz) {
        16 => try c.readMem(s, u16, c.segmentAddress(s, 3, sp)),
        32 => try c.readMem(s, u32, c.segmentAddress(s, 3, sp)),
        else => try c.readMem(s, u64, c.segmentAddress(s, 3, sp)),
    };
    c.setGpr(s.r, c.RSP, sp_sz, false, c.maskVa(s.r, sp +% step));
    return val;
}

pub fn execPushPopReg(s: c.St, insn: d.Insn) c.Error!c.Exit {
    const sz = stackSize(insn);
    const reg = insn.opReg();
    if (insn.op < 0x58) {
        try pushVal(s, sz, c.getGpr(s.r, reg, sz, insn.has_rex));
    } else {
        const v = try popVal(s, sz);
        c.setGpr(s.r, reg, sz, insn.has_rex, v);
    }
    return .next;
}

pub fn execPushImm(s: c.St, insn: d.Insn) c.Error!c.Exit {
    const sz = stackSize(insn);
    const v = if (insn.op == 0x6a)
        @as(u64, @bitCast(@as(i64, @as(i8, @bitCast(@as(u8, @truncate(insn.imm)))))))
    else if (sz == 16)
        insn.imm & 0xffff
    else
        @as(u64, @bitCast(@as(i64, @as(i32, @bitCast(@as(u32, @truncate(insn.imm)))))));
    try pushVal(s, sz, v);
    return .next;
}

pub fn execPopRm(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    if (((insn.modrm >> 3) & 7) != 0) return c.ill(s, insn.rawWord());
    const sz = stackSize(insn);
    const step: u64 = sz >> 3;
    const sp = c.maskVa(s.r, s.r.gpr[c.RSP]);
    const v: u64 = switch (sz) {
        16 => try c.readMem(s, u16, c.segmentAddress(s, 3, sp)),
        32 => try c.readMem(s, u32, c.segmentAddress(s, 3, sp)),
        else => try c.readMem(s, u64, c.segmentAddress(s, 3, sp)),
    };
    const sp_sz: u8 = if (s.r.is_compat != 0) 32 else 64;
    const saved_sp = s.r.gpr[c.RSP];
    c.setGpr(s.r, c.RSP, sp_sz, false, c.maskVa(s.r, sp +% step));
    alu.writeRm(s, insn, next_rip, sz, v) catch |e| {
        s.r.gpr[c.RSP] = saved_sp;
        return e;
    };
    return .next;
}

pub fn execFlagsStack(s: c.St, insn: d.Insn) c.Error!c.Exit {
    const sz = stackSize(insn);
    if (insn.op == 0x9c) {
        try pushVal(s, sz, (s.r.rflags & 0x0024_7fd5) | 0x2);
    } else {
        const v = try popVal(s, sz);
        const mask: u64 = if (sz == 16) 0x4fd5 else 0x0024_4fd5;
        s.r.rflags = (s.r.rflags & ~mask) | (v & mask) | 0x202;
    }
    return .next;
}

/// MOV SS and POP SS inhibit interrupts for the next instruction, unless
/// they began in such a shadow themselves: a chain of SS loads holds off
/// interrupts for one instruction only, as on hardware. Taken (and the
/// mark cleared) before the instruction touches memory, so a retry after
/// a fault starts afresh.
fn ssLoadChained(s: c.St, insn: d.Insn, next_rip: u64) bool {
    const p = s.priv();
    if (p.shadow_pc == 0) return false;
    const chained = p.shadow_pc == @as(u32, @truncate(c.maskVa(s.r, next_rip -% insn.len) +% 1));
    p.shadow_pc = 0;
    return chained;
}

/// `ss_shadow`: null for a load that sets no shadow (LSS, other segments),
/// else whether the SS load is chained (ssLoadChained).
fn loadSegment(s: c.St, index: u3, selector: u16, ss_shadow: ?bool) c.Exit {
    const fault = segments.load(s.r, index, selector);
    if (fault != 0) return c.exception(s, @truncate(fault >> 32), @truncate(fault), null);
    if (ss_shadow) |chained| {
        if (!chained) s.r.interrupt_shadow = 1;
    }
    return .next;
}

/// Budget units an SS load takes beyond its own instruction
/// (`Priv.rep_charge`): each one ends a block (its shadow, or the jump of a
/// chained one), so a run of them is far slower than other code, while the
/// kernel's time slices count instructions.
///
/// A charge, like the REP string units (rep_chunk), and not an exit to
/// the run loop when an interrupt is pending: kwemu has no clock, and on a
/// single CPU the kernel sees its timer only between runs, so nothing is
/// pending inside a run that the CPU could act on. Only the budget bounds
/// a run's wall time. It must apply to every SS load, not only to chained
/// ones: `mov ss; nop` repeated is unchained and as slow per instruction.
pub const ss_load_charge: u32 = 63;

/// The end of a completed SS load. A chained one is the first boundary an
/// interrupt may take again: it ends as a jump to the next instruction, so
/// every loop (and a decoded or compiled block) polls there.
fn ssLoadDone(s: c.St, ss_shadow: ?bool, next_rip: u64) c.Exit {
    if (ss_shadow != null) {
        const p = s.priv();
        p.rep_charge = @intCast(@min(@as(u64, p.rep_charge) + ss_load_charge, std.math.maxInt(u32)));
    }
    if (ss_shadow orelse false) {
        s.r.rip = next_rip;
        return .jump;
    }
    return .next;
}

pub fn execPushPopSeg(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    if (insn.map == .one and !insn.is_compat) return c.ill(s, insn.rawWord());
    const sz = stackSize(insn);
    const segment: u3 = if (insn.map == .one) @truncate(insn.op >> 3) else if (insn.op >= 0xa8) 5 else 4;
    const is_pop = (insn.op & 1) != 0;
    if (is_pop) {
        const ss_shadow: ?bool = if (segment == 2) ssLoadChained(s, insn, next_rip) else null;
        const sp = c.maskVa(s.r, s.r.gpr[c.RSP]);
        const selector = try c.readMem(s, u16, c.segmentAddress(s, 3, sp));
        const result = loadSegment(s, segment, selector, ss_shadow);
        if (result == .trap) return result;
        c.setAddrReg(s.r, c.RSP, if (insn.is_compat) 32 else 64, sp +% (sz >> 3));
        return ssLoadDone(s, ss_shadow, next_rip);
    } else {
        const selector = switch (segment) {
            0 => s.r.es,
            1 => s.r.cs,
            2 => s.r.ss,
            3 => s.r.ds,
            4 => s.r.fs,
            5 => s.r.gs,
            else => unreachable,
        };
        try pushVal(s, sz, selector);
    }
    return .next;
}

pub fn execMovSeg(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const seg_idx: u3 = @truncate((insn.modrm >> 3) & 7);
    if (seg_idx >= 6) return c.ill(s, insn.rawWord());
    if (insn.op == 0x8c) {
        const v: u64 = switch (seg_idx) {
            0 => s.r.es,
            1 => s.r.cs,
            2 => s.r.ss,
            3 => s.r.ds,
            4 => s.r.fs,
            5 => s.r.gs,
            else => 0,
        };
        if (insn.isReg()) {
            c.setGpr(s.r, insn.rmField(), insn.op_size, insn.has_rex, v);
        } else {
            try alu.writeRm(s, insn, next_rip, 16, v);
        }
    } else {
        if (seg_idx == 1) return c.ill(s, insn.rawWord());
        const ss_shadow: ?bool = if (seg_idx == 2) ssLoadChained(s, insn, next_rip) else null;
        const v: u16 = @truncate(try alu.readRm(s, insn, next_rip, 16));
        const result = loadSegment(s, seg_idx, v, ss_shadow);
        if (result == .trap) return result;
        return ssLoadDone(s, ss_shadow, next_rip);
    }
    return .next;
}

pub fn execLesLds(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    if (!insn.is_compat or insn.isReg()) return c.ill(s, insn.rawWord());
    const va = try d.effectiveAddress(s, insn, next_rip);
    const sz = insn.op_size;
    const off: u64 = if (sz == 16) try c.readMem(s, u16, va) else try c.readMem(s, u32, va);
    const sel: u16 = try c.readMem(s, u16, va +% (sz >> 3));
    const result = loadSegment(s, if (insn.op == 0xc4) 0 else 3, sel, null);
    if (result == .trap) return result;
    c.setGpr(s.r, insn.regField(), sz, false, off);
    return .next;
}

pub fn execLssLfsLgs(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    if (insn.isReg()) return c.ill(s, insn.rawWord());
    const va = try d.effectiveAddress(s, insn, next_rip);
    const sz = insn.op_size;
    const off: u64 = switch (sz) {
        16 => try c.readMem(s, u16, va),
        32 => try c.readMem(s, u32, va),
        else => try c.readMem(s, u64, va),
    };
    const sel: u16 = try c.readMem(s, u16, va +% (sz >> 3));
    const index: u3 = switch (insn.op) {
        0xb2 => 2,
        0xb4 => 4,
        0xb5 => 5,
        else => unreachable,
    };
    const result = loadSegment(s, index, sel, null);
    if (result == .trap) return result;
    c.setGpr(s.r, insn.regField(), sz, insn.has_rex, off);
    return .next;
}

pub fn execJcc(s: c.St, insn: d.Insn, next_rip: u64) c.Exit {
    const cc: u4 = @truncate(insn.op & 0xf);
    if (!c.evalCc(s.r.rflags, cc)) return .next;
    const rel: u64 = if (insn.map == .one)
        @bitCast(@as(i64, @as(i8, @bitCast(@as(u8, @truncate(insn.imm))))))
    else if (insn.op_size == 16)
        @bitCast(@as(i64, @as(i16, @bitCast(@as(u16, @truncate(insn.imm))))))
    else
        @bitCast(@as(i64, @as(i32, @bitCast(@as(u32, @truncate(insn.imm))))));
    var target = c.maskVa(s.r, next_rip +% rel);
    if (insn.is_compat and insn.map == .of and insn.op_size == 16) target &= 0xffff;
    if (!c.validBranchTarget(s.r, target)) return c.gpf(s);
    s.r.rip = target;
    return .jump;
}

pub fn execLoopJcxz(s: c.St, insn: d.Insn, next_rip: u64) c.Exit {
    const cnt = c.getAddrReg(s.r, c.RCX, insn.addr_size);
    const rel: u64 = @bitCast(@as(i64, @as(i8, @bitCast(@as(u8, @truncate(insn.imm))))));
    if (insn.op == 0xe3) {
        if (cnt != 0) return .next;
        const target = c.maskVa(s.r, next_rip +% rel);
        if (!c.validBranchTarget(s.r, target)) return c.gpf(s);
        s.r.rip = target;
        return .jump;
    }
    const next_cnt = cnt -% 1;
    const take = switch (insn.op) {
        0xe0 => next_cnt != 0 and (s.r.rflags & c.ZF) == 0,
        0xe1 => next_cnt != 0 and (s.r.rflags & c.ZF) != 0,
        else => next_cnt != 0,
    };
    const target = c.maskVa(s.r, next_rip +% rel);
    if (take and !c.validBranchTarget(s.r, target)) return c.gpf(s);
    c.setAddrReg(s.r, c.RCX, insn.addr_size, next_cnt);
    if (!take) return .next;
    s.r.rip = target;
    return .jump;
}

pub fn execBranchRel(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const rel: u64 = if (insn.op == 0xeb)
        @bitCast(@as(i64, @as(i8, @bitCast(@as(u8, @truncate(insn.imm))))))
    else if (insn.op_size == 16)
        @bitCast(@as(i64, @as(i16, @bitCast(@as(u16, @truncate(insn.imm))))))
    else
        @bitCast(@as(i64, @as(i32, @bitCast(@as(u32, @truncate(insn.imm))))));
    var target = c.maskVa(s.r, next_rip +% rel);
    if (insn.is_compat and insn.op_size == 16 and insn.op != 0xeb) target &= 0xffff;
    if (!c.validBranchTarget(s.r, target)) return c.gpf(s);
    if (insn.op == 0xe8) {
        const sz: u8 = if (insn.is_compat) (if (insn.p_66) 16 else 32) else 64;
        try pushVal(s, sz, next_rip);
    }
    s.r.rip = target;
    return .jump;
}

pub fn execRet(s: c.St, insn: d.Insn) c.Error!c.Exit {
    const sz = stackSize(insn);
    const sp_sz: u8 = if (insn.is_compat) 32 else 64;
    const sp = c.maskVa(s.r, s.r.gpr[c.RSP]);
    const target = c.maskVa(s.r, try readSized(s, c.segmentAddress(s, 3, sp), sz));
    if (!c.validBranchTarget(s.r, target)) return c.gpf(s);
    c.setGpr(s.r, c.RSP, sp_sz, false, c.maskVa(s.r, sp +% (sz >> 3)));
    if (insn.op == 0xc2) {
        c.setGpr(s.r, c.RSP, sp_sz, false, c.maskVa(s.r, s.r.gpr[c.RSP] +% (insn.imm & 0xffff)));
    }
    s.r.rip = target;
    return .jump;
}

fn readSized(s: c.St, va: u64, size: u8) c.Error!u64 {
    return switch (size) {
        16 => try c.readMem(s, u16, va),
        32 => try c.readMem(s, u32, va),
        else => try c.readMem(s, u64, va),
    };
}

fn codeDescriptor(s: c.St, selector: u16, target: u64, returning: bool) ?Descriptor {
    const desc = descriptor(s.r, selector) orelse {
        _ = c.exception(s, 13, selector & 0xfffc, null);
        return null;
    };
    if ((desc.rights & 0x800) == 0 or (returning and (selector & 3) != 3)) {
        _ = c.exception(s, 13, selector & 0xfffc, null);
        return null;
    }
    if ((desc.rights & 0x8000) == 0) {
        _ = c.exception(s, 11, selector & 0xfffc, null);
        return null;
    }
    if ((desc.rights & 0x200000) == 0 and target > desc.limit) {
        _ = c.gpf(s);
        return null;
    }
    if ((desc.rights & 0x200000) != 0 and !c.canonical(target)) {
        _ = c.gpf(s);
        return null;
    }
    return desc;
}

fn commitCode(s: c.St, selector: u16, target: u64, desc: Descriptor) void {
    segments.install(s.r, 1, selector | 3, desc);
    s.r.rip = if (s.r.is_compat != 0) target & 0xffff_ffff else target;
}

pub fn execFarBranch(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const size = insn.op_size;
    var target: u64 = undefined;
    var selector: u16 = undefined;
    const call = if (insn.map == .one and insn.op == 0xff) ((insn.modrm >> 3) & 7) == 3 else insn.op == 0x9a;
    if (insn.op == 0xff) {
        if (insn.isReg()) return c.ill(s, insn.rawWord());
        const va = try d.effectiveAddress(s, insn, next_rip);
        target = try readSized(s, va, size);
        selector = try c.readMem(s, u16, va +% (size >> 3));
    } else {
        if (!insn.is_compat) return c.ill(s, insn.rawWord());
        target = insn.imm;
        selector = @truncate(insn.imm2);
    }
    const desc = codeDescriptor(s, selector, target, false) orelse return .trap;
    if (call) {
        const old_sp = s.r.gpr[c.RSP];
        errdefer s.r.gpr[c.RSP] = old_sp;
        try pushVal(s, size, s.r.cs);
        try pushVal(s, size, next_rip);
    }
    commitCode(s, selector, target, desc);
    return .jump;
}

fn readStackSized(s: c.St, offset: u64, size: u8) c.Error!u64 {
    return readSized(s, c.segmentAddress(s, 3, offset), size);
}

pub fn execFarReturn(s: c.St, insn: d.Insn) c.Error!c.Exit {
    const size = insn.op_size;
    const step: u64 = size >> 3;
    const sp = c.maskVa(s.r, s.r.gpr[c.RSP]);
    const target = try readStackSized(s, sp, size);
    const selector: u16 = @truncate(try readStackSized(s, c.maskVa(s.r, sp +% step), size));
    const desc = codeDescriptor(s, selector, target, true) orelse return .trap;
    var flags = s.r.rflags;
    var new_sp = c.maskVa(s.r, sp +% 2 * step);
    var new_ss = s.r.ss;
    if (insn.op == 0xcf) {
        const popped_flags = try readStackSized(s, c.maskVa(s.r, sp +% 2 * step), size);
        // At CPL=3 IRET preserves IOPL and IF. VM86/NT transitions are not
        // available from this IA-32e user-mode environment.
        if ((s.r.rflags & 0x4000) != 0) return c.gpf(s);
        const mask: u64 = if (size == 16) 0x4dd5 else 0x25_4dd5;
        flags = (flags & ~mask) | (popped_flags & mask) | 2;
        new_sp = c.maskVa(s.r, sp +% 3 * step);
        if (!insn.is_compat) {
            new_sp = try readStackSized(s, sp +% 3 * step, size);
            new_ss = @truncate(try readStackSized(s, sp +% 4 * step, size));
            if ((new_ss & 0xfffc) == 0 or (new_ss & 3) != 3) return c.exception(s, 13, new_ss & 0xfffc, null);
            const ss_desc = descriptor(s.r, new_ss) orelse return c.exception(s, 13, new_ss & 0xfffc, null);
            if ((ss_desc.rights & 0xa00) != 0x200) return c.exception(s, 13, new_ss & 0xfffc, null);
            if ((ss_desc.rights & 0x8000) == 0) return c.exception(s, 12, new_ss & 0xfffc, null);
            if ((desc.rights & 0x200000) != 0 and !c.canonical(new_sp)) return c.exception(s, 12, 0, null);
        }
    } else if (insn.op == 0xca) new_sp +%= insn.imm & 0xffff;
    commitCode(s, selector, target, desc);
    s.r.gpr[c.RSP] = c.maskVa(s.r, new_sp);
    if (new_ss != s.r.ss) segments.install(s.r, 2, new_ss, descriptor(s.r, new_ss));
    s.r.rflags = flags;
    return .jump;
}

pub fn execGrp5(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const sub: u3 = @truncate((insn.modrm >> 3) & 7);
    const sz = insn.op_size;
    switch (sub) {
        0, 1 => {
            if (!insn.isReg() and insn.p_lock and c.smp) {
                return alu.execLockIncDec(s, insn, next_rip, sz, sub == 1);
            }
            try alu.execIncDecRm(s, insn, next_rip, sz, sub == 1);
            return .next;
        },
        2 => {
            const call_sz: u8 = if (insn.is_compat) (if (insn.p_66) 16 else 32) else 64;
            const target = c.maskVa(s.r, try alu.readRm(s, insn, next_rip, call_sz));
            if (!c.validBranchTarget(s.r, target)) return c.gpf(s);
            try pushVal(s, call_sz, next_rip);
            s.r.rip = target;
            return .jump;
        },
        4 => {
            const jmp_sz: u8 = if (insn.is_compat) (if (insn.p_66) 16 else 32) else 64;
            const target = c.maskVa(s.r, try alu.readRm(s, insn, next_rip, jmp_sz));
            if (!c.validBranchTarget(s.r, target)) return c.gpf(s);
            s.r.rip = target;
            return .jump;
        },
        3, 5 => return execFarBranch(s, insn, next_rip),
        6 => {
            const push_sz = stackSize(insn);
            const v = try alu.readRm(s, insn, next_rip, push_sz);
            try pushVal(s, push_sz, v);
            return .next;
        },
        else => return c.ill(s, insn.rawWord()),
    }
}

// Bulk REP operations stop at segment/address boundaries and commit progress
// after each batch, so a later fault exposes the completed iteration count.
fn stringBatchBytes(s: c.St, segment: u8, va: u64, writing: bool) c.Error!u64 {
    s.priv().mem_segment = segment;
    _ = try c.checkAccessVa(s, va);
    try c.checkSegmentAccess(s, va, 1, writing);
    if (s.r.is_compat == 0) return 4096;
    const slot = segment - 1;
    const attr = s.r.seg_attr[slot];
    const offset = (va -% c.segBase(s.r, segment)) & 0xffff_ffff;
    const maximum: u64 = if ((attr & 0xc00) != 0x400) s.r.seg_limit[slot] else if ((attr & 0x400000) != 0) 0xffff_ffff else 0xffff;
    return @min(@as(u64, 4096), maximum - offset + 1);
}

fn readStringValue(s: c.St, segment: u8, va: u64, size: u8) c.Error!u64 {
    s.priv().mem_segment = segment;
    return switch (size) {
        8 => try c.readMem(s, u8, va),
        16 => try c.readMem(s, u16, va),
        32 => try c.readMem(s, u32, va),
        else => try c.readMem(s, u64, va),
    };
}

fn writeStringValue(s: c.St, va: u64, size: u8, value: u64) c.Error!void {
    s.priv().mem_segment = 1;
    switch (size) {
        8 => try c.writeMem(s, u8, va, @truncate(value)),
        16 => try c.writeMem(s, u16, va, @truncate(value)),
        32 => try c.writeMem(s, u32, va, @truncate(value)),
        else => try c.writeMem(s, u64, va, value),
    }
}

/// Work a REP string instruction does in one call before it returns to
/// the run loop, in units of about one ordinary instruction's time (as
/// measured with the native harness): an element of LODS, STOS or SCAS is
/// 2 units and one of MOVS or CMPS 3 on the per-element path, and 16
/// bytes scanned or compared (SCAS, CMPS) or 64 bytes loaded, copied or
/// filled (LODS, MOVS, STOS) one unit on the host-memory paths. The same
/// units are charged to the budget (`repCharge`), so a REP instruction
/// ends a time slice about as soon as other code would. Compiled MOVS and
/// STOS (jit/string.zig) charge what a batch here does.
pub const rep_chunk: u32 = 1024;

const Scan = enum { lods, scas, cmps };

/// Budget units of `bytes` done by a host-memory batch (rep_chunk).
inline fn batchUnits(comptime kind: Scan, bytes: u64) u64 {
    return if (kind == .lods) (bytes + 63) / 64 else (bytes + 15) / 16;
}

/// Whether the elements at `va` may be accessed as a batch: #AC needs the
/// per-element path when it applies to a misaligned element.
inline fn batchAligned(s: c.St, va: u64, step: u64) bool {
    return step == 1 or (s.r.rflags & 0x40000) == 0 or (va & (step - 1)) == 0;
}

/// Elements from `va` within its page, the segment and the address size,
/// at most `n`; `seg_bytes` from stringBatchBytes.
inline fn batchElements(insn: d.Insn, va: u64, reg: u64, addr_mask: u64, seg_bytes: u64, step: u64, n: u64) u64 {
    const address_bytes = if (insn.addr_size == 64) @as(u64, 4096) else addr_mask - reg + 1;
    return @min(n, @min(@as(u64, 4096) - (va & 0xfff), @min(seg_bytes, address_bytes)) / step);
}

/// The first index where `a` and `b` differ, 32 bytes at a time.
fn firstDiff(a: []const u8, b: []const u8) ?usize {
    const V = @Vector(32, u8);
    var i: usize = 0;
    while (i + 32 <= a.len) : (i += 32) {
        const x: V = a[i..][0..32].*;
        const y: V = b[i..][0..32].*;
        if (@reduce(.Or, x != y)) break;
    }
    while (i < a.len) : (i += 1) if (a[i] != b[i]) return i;
    return null;
}

inline fn hostElement(host: u64, i: u64, step: u64) u64 {
    const p: [*]const u8 = @ptrFromInt(@as(usize, @intCast(host + i * step)));
    return switch (step) {
        1 => p[0],
        2 => std.mem.readInt(u16, p[0..2], .little),
        4 => std.mem.readInt(u32, p[0..4], .little),
        else => std.mem.readInt(u64, p[0..8], .little),
    };
}

/// One batch of a forward REP LODS, SCAS or CMPS on host memory: the
/// whole elements left in the current page of each operand (and within
/// its segment and the address size). Commits RCX, RSI, RDI and RAX or
/// the flags for the elements done and returns their number; 0 when the
/// next element needs the per-element path (it crosses a page or a bound,
/// or #AC applies). A fault comes before anything is committed, at the
/// first element's address, as the per-element path's would. `stop`: a
/// SCAS or CMPS ended on its condition.
noinline fn repScanBatch(s: c.St, insn: d.Insn, comptime kind: Scan, cnt: u64, source_segment: u8, stop: *bool) c.Error!u64 {
    const size: u8 = if ((insn.op & 1) == 0) 8 else insn.op_size;
    const step: u64 = size >> 3;
    const addr_mask: u64 = if (insn.addr_size == 64) 0xffff_ffff_ffff_ffff else if (insn.addr_size == 32) 0xffff_ffff else 0xffff;
    const rsi = c.getAddrReg(s.r, c.RSI, insn.addr_size);
    const rdi = c.getAddrReg(s.r, c.RDI, insn.addr_size);
    var n = cnt;
    var src_va: u64 = 0;
    var dst_va: u64 = 0;
    if (kind != .scas) {
        src_va = c.maskVa(s.r, (rsi & addr_mask) +% c.segBase(s.r, source_segment));
        if (!batchAligned(s, src_va, step)) return 0;
        n = batchElements(insn, src_va, rsi, addr_mask, try stringBatchBytes(s, source_segment, src_va, false), step, n);
    }
    if (kind != .lods) {
        dst_va = c.maskVa(s.r, (rdi & addr_mask) +% c.segBase(s.r, 1));
        if (!batchAligned(s, dst_va, step)) return 0;
        n = batchElements(insn, dst_va, rdi, addr_mask, try stringBatchBytes(s, 1, dst_va, false), step, n);
    }
    if (n <= 1) return 0;
    const src: u64 = if (kind != .scas) @intFromPtr(try s.m.readPtr(u8, src_va)) else 0;
    const dst: u64 = if (kind != .lods) @intFromPtr(try s.m.readPtr(u8, dst_va)) else 0;
    const repz = insn.p_f3;
    var k = n;
    switch (kind) {
        .lods => c.setGpr(s.r, c.RAX, size, false, hostElement(src, n - 1, step)),
        .scas => {
            const acc = c.getGpr(s.r, c.RAX, size, false);
            if (step == 1) {
                const bytes = @as([*]const u8, @ptrFromInt(@as(usize, @intCast(dst))))[0..@intCast(n)];
                const al: u8 = @truncate(acc);
                const hit = if (repz) std.mem.indexOfNone(u8, bytes, &.{al}) else std.mem.indexOfScalar(u8, bytes, al);
                if (hit) |i| k = i + 1;
            } else for (0..@intCast(n)) |i| {
                if ((hostElement(dst, i, step) == acc) != repz) {
                    k = i + 1;
                    break;
                }
            }
            _ = alu.subWithBorrow(s.r, acc, hostElement(dst, k - 1, step), 0, size);
            stop.* = (s.r.rflags & c.ZF != 0) != repz;
        },
        .cmps => {
            if (step == 1 and repz) {
                const a = @as([*]const u8, @ptrFromInt(@as(usize, @intCast(src))))[0..@intCast(n)];
                const b = @as([*]const u8, @ptrFromInt(@as(usize, @intCast(dst))))[0..@intCast(n)];
                if (firstDiff(a, b)) |i| k = i + 1;
            } else for (0..@intCast(n)) |i| {
                if ((hostElement(src, i, step) == hostElement(dst, i, step)) != repz) {
                    k = i + 1;
                    break;
                }
            }
            _ = alu.subWithBorrow(s.r, hostElement(src, k - 1, step), hostElement(dst, k - 1, step), 0, size);
            stop.* = (s.r.rflags & c.ZF != 0) != repz;
        },
    }
    c.setAddrReg(s.r, c.RCX, insn.addr_size, cnt - k);
    if (kind != .scas) c.setAddrReg(s.r, c.RSI, insn.addr_size, (rsi +% k * step) & addr_mask);
    if (kind != .lods) c.setAddrReg(s.r, c.RDI, insn.addr_size, (rdi +% k * step) & addr_mask);
    return k;
}

/// The elements a batch of MOVS or STOS may take from the one at `va` (its
/// address register `reg`), up or, with DF set, down: those wholly in the
/// page of `va`, its segment and the address size. 0 when the next element
/// needs the per-element path, which also raises its faults.
fn batchRoom(s: c.St, insn: d.Insn, segment: u8, va: u64, reg: u64, step: u64, down: bool, writing: bool) u64 {
    const off = va & 0xfff;
    if (off + step > 4096 or !batchAligned(s, va, step)) return 0;
    const bytes = stringBatchBytes(s, segment, va, writing) catch return 0;
    if (down) {
        if (s.r.is_compat != 0) {
            // Only an expand-up segment has no bound below, and the element
            // at `va` must itself end within the limit.
            if ((s.r.seg_attr[segment - 1] & 0xc00) == 0x400 or bytes < step) return 0;
        }
        return @min(off, reg) / step + 1;
    }
    const addr_mask: u64 = if (insn.addr_size == 32) 0xffff_ffff else 0xffff;
    const address_bytes = if (insn.addr_size == 64) @as(u64, 4096) else addr_mask - reg + 1;
    return @min(@as(u64, 4096) - off, @min(bytes, address_bytes)) / step;
}

fn copyElements(comptime T: type, dst: u64, src: u64, n: u64, down: bool) void {
    for (0..@intCast(n)) |i| {
        const at = (if (down) n - 1 - i else i) * @sizeOf(T);
        Cpu.hostWrite(T, dst + at, Cpu.hostRead(T, src + at));
    }
}

/// Copies `n` elements at the host addresses `src` and `dst` (the lowest
/// ones) as MOVS does, one after the other: memmove, unless an element
/// reads what an earlier one wrote.
fn copyBatch(dst: u64, src: u64, n: u64, step: u64, down: bool) void {
    const total = n * step;
    // how far the elements written run ahead of those still to be read
    const ahead = if (down) src -% dst else dst -% src;
    if (ahead >= total or ahead == 0) {
        const len: usize = @intCast(total);
        return @memmove(@as([*]u8, @ptrFromInt(@as(usize, @intCast(dst))))[0..len], @as([*]const u8, @ptrFromInt(@as(usize, @intCast(src))))[0..len]);
    }
    switch (step) {
        1 => copyElements(u8, dst, src, n, down),
        2 => copyElements(u16, dst, src, n, down),
        4 => copyElements(u32, dst, src, n, down),
        else => copyElements(u64, dst, src, n, down),
    }
}

/// `value` with its low `size` bits in every element of 64 bits.
fn repeated(value: u64, size: u8) u64 {
    return switch (size) {
        8 => (value & 0xff) * 0x0101_0101_0101_0101,
        16 => (value & 0xffff) * 0x0001_0001_0001_0001,
        32 => (value & 0xffff_ffff) * 0x0000_0001_0000_0001,
        else => value,
    };
}

fn fillBatch(dst: u64, value: u64, size: u8, n: u64) void {
    const total = n * (size >> 3);
    const v = repeated(value, size);
    if (v == repeated(v, 8)) {
        return @memset(@as([*]u8, @ptrFromInt(@as(usize, @intCast(dst))))[0..@intCast(total)], @truncate(v));
    }
    var i: u64 = 0;
    while (i + 8 <= total) : (i += 8) Cpu.hostWrite(u64, dst + i, v);
    while (i < total) : (i += size >> 3) {
        if (size == 16) Cpu.hostWrite(u16, dst + i, @truncate(v)) else Cpu.hostWrite(u32, dst + i, @truncate(v));
    }
}

/// One batch of MOVS or STOS on host memory: the elements left in the
/// current page of each operand. Commits RSI and RDI for them and returns
/// their number; 0 when the next element needs the per-element path (it
/// crosses a page or a bound, #AC applies, or its page holds decoded code).
/// A fault comes before anything of the batch is done, at the first
/// element's address, as the per-element path's would.
fn moveBatch(s: c.St, insn: d.Insn, comptime store_only: bool, cnt: u64, source_segment: u8, down: bool) c.Error!u64 {
    const size: u8 = if ((insn.op & 1) == 0) 8 else insn.op_size;
    const step: u64 = size >> 3;
    const rdi = c.getAddrReg(s.r, c.RDI, insn.addr_size);
    const dst_va = c.maskVa(s.r, rdi +% c.segBase(s.r, 1));
    var n = cnt;
    var rsi: u64 = 0;
    var src: u64 = 0;
    if (!store_only) {
        rsi = c.getAddrReg(s.r, c.RSI, insn.addr_size);
        const src_va = c.maskVa(s.r, rsi +% c.segBase(s.r, source_segment));
        n = @min(n, batchRoom(s, insn, source_segment, src_va, rsi, step, down, false));
        if (n == 0) return 0;
        n = @min(n, batchRoom(s, insn, 1, dst_va, rdi, step, down, true));
        if (n == 0) return 0;
        src = @intFromPtr(try s.m.readPtr(u8, src_va));
    } else {
        n = @min(n, batchRoom(s, insn, 1, dst_va, rdi, step, down, true));
        if (n == 0) return 0;
    }
    const dst = s.m.writeFast(dst_va, 1) orelse blk: {
        try s.m.probe(dst_va, .write);
        break :blk s.m.writeFast(dst_va, 1) orelse return 0;
    };
    const bytes = n * step;
    const below = if (down) bytes - step else 0;
    if (store_only) {
        fillBatch(dst - below, c.getGpr(s.r, c.RAX, size, false), size, n);
    } else {
        copyBatch(dst - below, src - below, n, step, down);
        c.setAddrReg(s.r, c.RSI, insn.addr_size, if (down) rsi -% bytes else rsi +% bytes);
    }
    c.setAddrReg(s.r, c.RDI, insn.addr_size, if (down) rdi -% bytes else rdi +% bytes);
    return n;
}

/// Cleared by the native harness's lockstep run: the tiers take a charge at
/// different instructions (after the block, or after the instruction), so a
/// slice that ends within one would end at different places.
var rep_charges: bool = true;
comptime {
    if (!builtin.cpu.arch.isWasm()) @export(&rep_charges, .{ .name = "kwemu_x64_rep_charges" });
}

/// Adds the work of a REP string instruction beyond the one instruction
/// its loop charges to the budget (`Priv.rep_charge`).
fn repCharge(s: c.St, units: u64) void {
    if (units <= 1) return;
    if (comptime !builtin.cpu.arch.isWasm()) if (!rep_charges) return;
    const p = s.priv();
    p.rep_charge = @intCast(@min(@as(u64, p.rep_charge) + (units - 1), std.math.maxInt(u32)));
}

/// Ends a REP string instruction that has done `rep_chunk` units with
/// iterations left: RCX, RSI and RDI hold the progress, rip stays at the
/// instruction, which resumes when it runs again (as after an interrupt
/// on hardware). Returning as a jump makes every loop poll for interrupts
/// and the budget before it continues.
fn repYield(s: c.St, insn: d.Insn, next_rip: u64) c.Exit {
    s.r.rip = c.maskVa(s.r, next_rip -% insn.len);
    return .jump;
}

pub fn execString(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    var units: u64 = 0;
    defer repCharge(s, units);
    const size: u8 = if ((insn.op & 1) == 0) 8 else insn.op_size;
    const step: u64 = size >> 3;
    const df_neg = (s.r.rflags & c.DF) != 0;
    const has_rep = insn.p_f3 or insn.p_f2;
    const is_repz = insn.p_f3;
    var cnt: u64 = if (has_rep) c.getAddrReg(s.r, c.RCX, insn.addr_size) else 1;
    if (has_rep and cnt == 0) return .next;
    var rsi = c.getAddrReg(s.r, c.RSI, insn.addr_size);
    var rdi = c.getAddrReg(s.r, c.RDI, insn.addr_size);
    const addr_mask: u64 = if (insn.addr_size == 64) 0xffff_ffff_ffff_ffff else if (insn.addr_size == 32) 0xffff_ffff else 0xffff;
    const source_segment: u8 = if (insn.seg >= 5 or (insn.is_compat and insn.seg != 0)) insn.seg else 4;
    const base_src = c.segBase(s.r, source_segment);
    const base_dst = c.segBase(s.r, 1);

    switch (insn.op) {
        0xa4, 0xa5 => {
            while (cnt > 0) {
                const k = try moveBatch(s, insn, false, cnt, source_segment, df_neg);
                if (k != 0) {
                    cnt -= k;
                    if (has_rep) c.setAddrReg(s.r, c.RCX, insn.addr_size, cnt);
                    units += (k * step + 63) / 64;
                    if (cnt > 0 and units >= rep_chunk) return repYield(s, insn, next_rip);
                    continue;
                }
                rsi = c.getAddrReg(s.r, c.RSI, insn.addr_size);
                rdi = c.getAddrReg(s.r, c.RDI, insn.addr_size);
                const src_va = c.maskVa(s.r, rsi +% base_src);
                const dst_va = c.maskVa(s.r, rdi +% base_dst);
                const sv = try readStringValue(s, source_segment, src_va, size);
                try writeStringValue(s, dst_va, size, sv);
                cnt -= 1;
                c.setAddrReg(s.r, c.RSI, insn.addr_size, if (df_neg) rsi -% step else rsi +% step);
                c.setAddrReg(s.r, c.RDI, insn.addr_size, if (df_neg) rdi -% step else rdi +% step);
                if (has_rep) c.setAddrReg(s.r, c.RCX, insn.addr_size, cnt);
                units += 3;
                if (cnt > 0 and units >= rep_chunk) return repYield(s, insn, next_rip);
            }
        },
        0xaa, 0xab => {
            while (cnt > 0) {
                const k = try moveBatch(s, insn, true, cnt, source_segment, df_neg);
                if (k != 0) {
                    cnt -= k;
                    if (has_rep) c.setAddrReg(s.r, c.RCX, insn.addr_size, cnt);
                    units += (k * step + 63) / 64;
                    if (cnt > 0 and units >= rep_chunk) return repYield(s, insn, next_rip);
                    continue;
                }
                rdi = c.getAddrReg(s.r, c.RDI, insn.addr_size);
                const dst_va = c.maskVa(s.r, rdi +% base_dst);
                try writeStringValue(s, dst_va, size, c.getGpr(s.r, c.RAX, size, false));
                cnt -= 1;
                c.setAddrReg(s.r, c.RDI, insn.addr_size, if (df_neg) rdi -% step else rdi +% step);
                if (has_rep) c.setAddrReg(s.r, c.RCX, insn.addr_size, cnt);
                units += 2;
                if (cnt > 0 and units >= rep_chunk) return repYield(s, insn, next_rip);
            }
        },
        0xac, 0xad => {
            while (cnt > 0) {
                if (has_rep and !df_neg) {
                    var stop = false;
                    const k = try repScanBatch(s, insn, .lods, cnt, source_segment, &stop);
                    if (k != 0) {
                        cnt -= k;
                        rsi = c.getAddrReg(s.r, c.RSI, insn.addr_size);
                        units += batchUnits(.lods, k * step);
                        if (cnt > 0 and units >= rep_chunk) return repYield(s, insn, next_rip);
                        continue;
                    }
                }
                const src_va = c.maskVa(s.r, (rsi & addr_mask) +% base_src);
                const sv = try readStringValue(s, source_segment, src_va, size);
                c.setGpr(s.r, c.RAX, size, false, sv);
                rsi = (if (df_neg) rsi -% step else rsi +% step) & addr_mask;
                cnt -= 1;
                c.setAddrReg(s.r, c.RSI, insn.addr_size, rsi);
                if (has_rep) c.setAddrReg(s.r, c.RCX, insn.addr_size, cnt);
                units += 2;
                if (has_rep and cnt > 0 and units >= rep_chunk) return repYield(s, insn, next_rip);
            }
        },
        0xa6, 0xa7 => {
            while (cnt > 0) {
                if (has_rep and !df_neg) {
                    var stop = false;
                    const k = try repScanBatch(s, insn, .cmps, cnt, source_segment, &stop);
                    if (k != 0) {
                        cnt -= k;
                        rsi = c.getAddrReg(s.r, c.RSI, insn.addr_size);
                        rdi = c.getAddrReg(s.r, c.RDI, insn.addr_size);
                        units += batchUnits(.cmps, k * step);
                        if (stop) break;
                        if (cnt > 0 and units >= rep_chunk) return repYield(s, insn, next_rip);
                        continue;
                    }
                }
                const src_va = c.maskVa(s.r, (rsi & addr_mask) +% base_src);
                const dst_va = c.maskVa(s.r, (rdi & addr_mask) +% base_dst);
                const sv = try readStringValue(s, source_segment, src_va, size);
                const dv = try readStringValue(s, 1, dst_va, size);
                _ = alu.subWithBorrow(s.r, sv, dv, 0, size);
                rsi = (if (df_neg) rsi -% step else rsi +% step) & addr_mask;
                rdi = (if (df_neg) rdi -% step else rdi +% step) & addr_mask;
                cnt -= 1;
                c.setAddrReg(s.r, c.RSI, insn.addr_size, rsi);
                c.setAddrReg(s.r, c.RDI, insn.addr_size, rdi);
                if (has_rep) c.setAddrReg(s.r, c.RCX, insn.addr_size, cnt);
                if (has_rep and (((s.r.rflags & c.ZF) != 0) != is_repz)) break;
                units += 3;
                if (has_rep and cnt > 0 and units >= rep_chunk) return repYield(s, insn, next_rip);
            }
        },
        0xae, 0xaf => {
            const acc = c.getGpr(s.r, c.RAX, size, false);
            while (cnt > 0) {
                if (has_rep and !df_neg) {
                    var stop = false;
                    const k = try repScanBatch(s, insn, .scas, cnt, source_segment, &stop);
                    if (k != 0) {
                        cnt -= k;
                        rdi = c.getAddrReg(s.r, c.RDI, insn.addr_size);
                        units += batchUnits(.scas, k * step);
                        if (stop) break;
                        if (cnt > 0 and units >= rep_chunk) return repYield(s, insn, next_rip);
                        continue;
                    }
                }
                const dst_va = c.maskVa(s.r, (rdi & addr_mask) +% base_dst);
                const dv = try readStringValue(s, 1, dst_va, size);
                _ = alu.subWithBorrow(s.r, acc, dv, 0, size);
                rdi = (if (df_neg) rdi -% step else rdi +% step) & addr_mask;
                cnt -= 1;
                c.setAddrReg(s.r, c.RDI, insn.addr_size, rdi);
                if (has_rep) c.setAddrReg(s.r, c.RCX, insn.addr_size, cnt);
                if (has_rep and (((s.r.rflags & c.ZF) != 0) != is_repz)) break;
                units += 2;
                if (has_rep and cnt > 0 and units >= rep_chunk) return repYield(s, insn, next_rip);
            }
        },
        else => return c.ill(s, insn.rawWord()),
    }
    return .next;
}

pub fn execXchgRm(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const size: u8 = if (insn.op == 0x86) 8 else insn.op_size;
    if (insn.isReg()) {
        const a = c.getGpr(s.r, insn.regField(), size, insn.has_rex);
        const b = c.getGpr(s.r, insn.rmField(), size, insn.has_rex);
        c.setGpr(s.r, insn.regField(), size, insn.has_rex, b);
        c.setGpr(s.r, insn.rmField(), size, insn.has_rex, a);
        return .next;
    }
    lockPair();
    defer unlockPair();
    const va = try d.effectiveAddress(s, insn, next_rip);
    const reg_val = c.getGpr(s.r, insn.regField(), size, insn.has_rex);
    if (c.smp and (va & ((size >> 3) - 1)) == 0 and (va & 0xfff) + (size >> 3) <= 4096) {
        const ptr = try s.m.rmwPtr(u8, va);
        const old: u64 = switch (size) {
            8 => @atomicRmw(u8, @as(*allowzero volatile u8, ptr), .Xchg, @truncate(reg_val), .seq_cst),
            16 => @atomicRmw(u16, @as(*allowzero volatile u16, @ptrCast(@alignCast(ptr))), .Xchg, @truncate(reg_val), .seq_cst),
            32 => @atomicRmw(u32, @as(*allowzero volatile u32, @ptrCast(@alignCast(ptr))), .Xchg, @truncate(reg_val), .seq_cst),
            else => @atomicRmw(u64, @as(*allowzero volatile u64, @ptrCast(@alignCast(ptr))), .Xchg, reg_val, .seq_cst),
        };
        c.setGpr(s.r, insn.regField(), size, insn.has_rex, old);
        return .next;
    }
    const old = try alu.readRmForWrite(s, insn, next_rip, size);
    try alu.writeRm(s, insn, next_rip, size, reg_val);
    c.setGpr(s.r, insn.regField(), size, insn.has_rex, old);
    return .next;
}

pub fn execCmpxchg(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const locked = insn.p_lock and !insn.isReg();
    if (locked) lockPair();
    defer if (locked) unlockPair();
    const size: u8 = if (insn.op == 0xb0) 8 else insn.op_size;
    const new_val = c.getGpr(s.r, insn.regField(), size, insn.has_rex);
    const acc = c.getGpr(s.r, c.RAX, size, false);
    if (!insn.isReg() and insn.p_lock and c.smp) {
        const va = try d.effectiveAddress(s, insn, next_rip);
        if ((va & ((size >> 3) - 1)) == 0 and (va & 0xfff) + (size >> 3) <= 4096) {
            const ptr = try s.m.rmwPtr(u8, va);
            const fail_val: ?u64 = switch (size) {
                8 => if (@cmpxchgStrong(u8, @as(*allowzero volatile u8, ptr), @truncate(acc), @truncate(new_val), .seq_cst, .seq_cst)) |v| @as(u64, v) else null,
                16 => if (@cmpxchgStrong(u16, @as(*allowzero volatile u16, @ptrCast(@alignCast(ptr))), @truncate(acc), @truncate(new_val), .seq_cst, .seq_cst)) |v| @as(u64, v) else null,
                32 => if (@cmpxchgStrong(u32, @as(*allowzero volatile u32, @ptrCast(@alignCast(ptr))), @truncate(acc), @truncate(new_val), .seq_cst, .seq_cst)) |v| @as(u64, v) else null,
                else => @cmpxchgStrong(u64, @as(*allowzero volatile u64, @ptrCast(@alignCast(ptr))), acc, new_val, .seq_cst, .seq_cst),
            };
            const old = fail_val orelse acc;
            _ = alu.subWithBorrow(s.r, acc, old, 0, size);
            if (fail_val != null) c.setGpr(s.r, c.RAX, size, false, old);
            return .next;
        }
    }
    // A memory destination is always written: back with its own value
    // when the comparison fails (so a read-only page faults either way).
    const dst = try alu.readRmForWrite(s, insn, next_rip, size);
    _ = alu.subWithBorrow(s.r, acc, dst, 0, size);
    if ((s.r.rflags & c.ZF) != 0) {
        try alu.writeRm(s, insn, next_rip, size, new_val);
    } else {
        if (!insn.isReg()) try alu.writeRm(s, insn, next_rip, size, dst);
        c.setGpr(s.r, c.RAX, size, false, dst);
    }
    return .next;
}

pub fn execXadd(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const locked = insn.p_lock and !insn.isReg();
    if (locked) lockPair();
    defer if (locked) unlockPair();
    const size: u8 = if (insn.op == 0xc0) 8 else insn.op_size;
    const reg_val = c.getGpr(s.r, insn.regField(), size, insn.has_rex);
    if (!insn.isReg() and insn.p_lock and c.smp) {
        const va = try d.effectiveAddress(s, insn, next_rip);
        if ((va & ((size >> 3) - 1)) == 0 and (va & 0xfff) + (size >> 3) <= 4096) {
            const ptr = try s.m.rmwPtr(u8, va);
            const old: u64 = switch (size) {
                8 => @atomicRmw(u8, @as(*allowzero volatile u8, ptr), .Add, @truncate(reg_val), .seq_cst),
                16 => @atomicRmw(u16, @as(*allowzero volatile u16, @ptrCast(@alignCast(ptr))), .Add, @truncate(reg_val), .seq_cst),
                32 => @atomicRmw(u32, @as(*allowzero volatile u32, @ptrCast(@alignCast(ptr))), .Add, @truncate(reg_val), .seq_cst),
                else => @atomicRmw(u64, @as(*allowzero volatile u64, @ptrCast(@alignCast(ptr))), .Add, reg_val, .seq_cst),
            };
            _ = alu.addWithCarry(s.r, old, reg_val, 0, size);
            c.setGpr(s.r, insn.regField(), size, insn.has_rex, old);
            return .next;
        }
    }
    const dst = try alu.readRmForWrite(s, insn, next_rip, size);
    const sum = alu.addWithCarry(s.r, dst, reg_val, 0, size);
    try alu.writeRm(s, insn, next_rip, size, sum);
    c.setGpr(s.r, insn.regField(), size, insn.has_rex, dst);
    return .next;
}

pub fn execGrp9(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const sub: u3 = @truncate((insn.modrm >> 3) & 7);
    if (insn.isReg()) {
        const size = insn.op_size;
        if (sub == 6) {
            if (!c.has(s, .rdrand)) return c.ill(s, insn.rawWord());
            return c.entropy(s, next_rip, insn.rmField(), size);
        } else if (sub == 7) {
            // F3: RDPID, the TSC_AUX that RDTSCP reports.
            if (insn.p_f3) {
                s.r.gpr[insn.rmField()] = s.m.x64TscAux();
                return .next;
            }
            if (!c.has(s, .rdseed)) return c.ill(s, insn.rawWord());
            return c.entropy(s, next_rip, insn.rmField(), size);
        }
        return c.ill(s, insn.rawWord());
    }
    if (sub == 4) {
        // (XSAVEC takes no prefix; F3 /4 and 66 /4 are not defined)
        if (!c.has(s, .xsavec) or insn.p_66 or insn.p_f2 or insn.p_f3) return c.ill(s, insn.rawWord());
        const va = try d.effectiveAddress(s, insn, next_rip);
        if ((va & 63) != 0) return c.gpf(s);
        try execXsavec(s, va, insn.rexW());
        return .next;
    }
    if (sub != 1) return c.ill(s, insn.rawWord());
    lockPair();
    defer unlockPair();
    const va = try d.effectiveAddress(s, insn, next_rip);
    if (insn.rexW()) {
        if (!c.has(s, .cx16)) return c.ill(s, insn.rawWord());
        if ((va & 15) != 0) return c.gpf(s);
        // A locked read-modify-write of the whole 16 bytes: it needs write
        // access even when the comparison fails, and it is atomic with
        // respect to the 16-byte aligned vector accesses
        // (c.readMem128Atomic) and other CMPXCHG16B on any CPU.
        try c.checkSegmentAccess(s, va, 16, true);
        const mva = try c.checkAccessRange(s, va, 16);
        const host: u64 = @intFromPtr(try s.m.rmwPtr([2]u64, mva));
        const words: *[2]u64 = @ptrFromInt(@as(usize, @intCast(host)));
        const seq = if (c.smp) c.lock16(host) else undefined;
        defer if (c.smp) c.unlock16(seq);
        const lo = @atomicLoad(u64, &words[0], .monotonic);
        const hi = @atomicLoad(u64, &words[1], .monotonic);
        if (lo == s.r.gpr[c.RAX] and hi == s.r.gpr[c.RDX]) {
            @atomicStore(u64, &words[0], s.r.gpr[c.RBX], .monotonic);
            @atomicStore(u64, &words[1], s.r.gpr[c.RCX], .monotonic);
            s.r.rflags |= c.ZF;
        } else {
            s.r.gpr[c.RAX] = lo;
            s.r.gpr[c.RDX] = hi;
            s.r.rflags &= ~c.ZF;
        }
    } else if (c.smp and (va & 7) == 0 and (va & 0xfff) + 8 <= 4096) {
        const ptr = try s.m.rmwPtr(u8, va);
        const eax: u32 = @truncate(s.r.gpr[c.RAX]);
        const edx: u32 = @truncate(s.r.gpr[c.RDX]);
        const ebx: u32 = @truncate(s.r.gpr[c.RBX]);
        const ecx: u32 = @truncate(s.r.gpr[c.RCX]);
        const expected: u64 = (@as(u64, edx) << 32) | eax;
        const desired: u64 = (@as(u64, ecx) << 32) | ebx;
        if (@cmpxchgStrong(u64, @as(*allowzero volatile u64, @ptrCast(@alignCast(ptr))), expected, desired, .seq_cst, .seq_cst)) |actual| {
            c.setGpr(s.r, c.RAX, 32, false, actual & 0xffff_ffff);
            c.setGpr(s.r, c.RDX, 32, false, actual >> 32);
            s.r.rflags &= ~c.ZF;
        } else {
            s.r.rflags |= c.ZF;
        }
    } else {
        // A locked read-modify-write: write access is checked first, also
        // when the comparison fails.
        try c.checkSegmentAccess(s, va, 8, true);
        const mva = try c.checkAccessRange(s, va, 8);
        try c.probeAccess(s, mva, 8, .write);
        const lo = try c.readMem(s, u32, va);
        const hi = try c.readMem(s, u32, va +% 4);
        const eax: u32 = @truncate(s.r.gpr[c.RAX]);
        const edx: u32 = @truncate(s.r.gpr[c.RDX]);
        if (lo == eax and hi == edx) {
            try c.writeMem(s, u32, va, @truncate(s.r.gpr[c.RBX]));
            try c.writeMem(s, u32, va +% 4, @truncate(s.r.gpr[c.RCX]));
            s.r.rflags |= c.ZF;
        } else {
            c.setGpr(s.r, c.RAX, 32, false, lo);
            c.setGpr(s.r, c.RDX, 32, false, hi);
            s.r.rflags &= ~c.ZF;
        }
    }
    return .next;
}

pub fn execSyscall(s: c.St, insn: d.Insn, next_rip: u64) c.Exit {
    // The exposed vendor is Intel: SYSCALL is valid only in 64-bit mode.
    if (s.r.is_compat != 0) return c.ill(s, insn.rawWord());
    s.r.gpr[c.RCX] = next_rip;
    s.r.gpr[11] = s.r.rflags;
    s.r.rip = next_rip;
    return c.syscall(s, 0);
}

pub fn execSysenter(s: c.St, _: d.Insn, next_rip: u64) c.Exit {
    s.r.rip = next_rip;
    return c.syscall(s, 2);
}

pub fn execInt(s: c.St, insn: d.Insn, next_rip: u64) c.Exit {
    const vec: u8 = @truncate(insn.imm);
    if (vec == 0x80) {
        s.r.rip = next_rip;
        return c.syscall(s, 1);
    }
    if (vec == 3) return c.bp(s, next_rip, insn.op);
    return c.gpf(s);
}

/// The last value any CPU's RDTSC returned (SMP).
var tsc_last: u64 align(64) = 0;

/// The TSC counts this CPU's retired instructions (10 ticks each) plus the
/// reads so far, so it is not time. CPUs do not agree on their counts: on
/// SMP every read also passes the last value any CPU returned, so the TSC
/// never goes back when a thread moves to another CPU. RDTSCP reports
/// the CPU's TSC_AUX (kw_x64_set_tsc_aux).
pub fn execRdtsc(s: c.St, is_rdtscp: bool) c.Exit {
    var t = s.m.icount *% 10 +% s.priv().tsc_off;
    s.priv().tsc_off +%= 1;
    if (c.smp) {
        var last = @atomicLoad(u64, &tsc_last, .monotonic);
        while (true) {
            if (t <= last) t = last +% 1;
            last = @cmpxchgWeak(u64, &tsc_last, last, t, .monotonic, .monotonic) orelse break;
        }
    }
    s.r.gpr[c.RAX] = t & 0xffff_ffff;
    s.r.gpr[c.RDX] = t >> 32;
    if (is_rdtscp) s.r.gpr[c.RCX] = s.m.x64TscAux();
    return .next;
}

// The kernel exposes user mode (CPL=3, IOPL=0), so system-register
// accesses fault without reading the register or a memory operand.
pub fn execMovSystem(s: c.St, insn: d.Insn) c.Exit {
    const index = insn.regField();
    if ((insn.op & 1) == 0) {
        if (index != 0 and index != 2 and index != 3 and index != 4 and index != 8)
            return c.ill(s, insn.rawWord());
    } else if (index >= 8) return c.ill(s, insn.rawWord());
    return c.gpf(s);
}

const Descriptor = segments.Descriptor;
const descriptor = segments.descriptor;

pub fn execDescriptorQuery(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const selector: u16 = @truncate(try alu.readRm(s, insn, next_rip, 16));
    const desc = descriptor(s.r, selector);
    s.r.rflags &= ~c.ZF;
    if (desc) |value| {
        var valid = true;
        if (insn.op == 0x00) {
            const writable = ((insn.modrm >> 3) & 7) == 5;
            const code = (value.rights & 0x800) != 0;
            const rw = (value.rights & 0x200) != 0;
            valid = if (writable) !code and rw else !code or rw;
        } else {
            c.setGpr(s.r, insn.regField(), insn.op_size, insn.has_rex, if (insn.op == 0x02) value.rights else value.limit);
        }
        if (valid) s.r.rflags |= c.ZF;
    }
    return .next;
}

fn storeSystemWord(s: c.St, insn: d.Insn, next_rip: u64, value: u64) c.Error!c.Exit {
    try alu.writeRm(s, insn, next_rip, if (insn.isReg()) insn.op_size else 16, value);
    return .next;
}

pub fn execGrp6(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    return switch ((insn.modrm >> 3) & 7) {
        0 => storeSystemWord(s, insn, next_rip, 0), // LDTR: no LDT is installed.
        1 => storeSystemWord(s, insn, next_rip, 0x40), // GDT entry 8 is the TSS.
        2, 3 => c.gpf(s), // LLDT, LTR: privilege checked before the source load.
        4, 5 => execDescriptorQuery(s, insn, next_rip),
        else => c.ill(s, insn.rawWord()),
    };
}

pub fn exec0f01(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const subop = (insn.modrm >> 3) & 7;
    if (!insn.isReg() and (subop == 0 or subop == 1)) {
        // The user-only CPU runs the accompanying Linux ABI with a fixed
        // kernel GDT/IDT, UMIP disabled, and TLS entries 12..14. Their bases
        // are canonical kernel addresses and are never guest user mappings.
        const va = try d.effectiveAddress(s, insn, next_rip);
        const base: u64 = if (subop == 0) 0xffff_ffff_fffe_0000 else 0xffff_ffff_ffff_0000;
        const limit: u16 = if (subop == 0) 16 * 8 - 1 else 256 * 16 - 1;
        const width: u64 = if (insn.is_compat) 6 else 10;
        _ = try c.checkAccessRange(s, va, width);
        try c.writeMem(s, u16, va, limit);
        if (insn.is_compat) try c.writeMem(s, u32, va +% 2, @truncate(base)) else try c.writeMem(s, u64, va +% 2, base);
        return .next;
    }
    if (subop == 4) return storeSystemWord(s, insn, next_rip, 0x8005_0033);
    if (insn.modrm == 0xd0) {
        if (!c.has(s, .xsave)) return c.ill(s, insn.rawWord());
        const ecx: u32 = @truncate(s.r.gpr[c.RCX]);
        if (ecx > 1) return c.gpf(s);
        var value = s.r.xcr0;
        if (ecx == 1) {
            // CPUID.0D.1:EAX[2] advertises XGETBV(1). Recompute in-use
            // components from architectural state, without counting MXCSR
            // toward SSE's XINUSE bit.
            value = 0;
            if (s.r.fpu_cw != 0x037f or s.r.fpu_sw != 0 or s.r.fpu_tw != 0xffff or s.r.fpu_fop != 0 or s.r.fpu_rip != 0 or s.r.fpu_rdp != 0) value |= 1;
            const n: usize = if (s.r.is_compat == 0) 16 else 8;
            for (0..n) |i| {
                if ((s.r.ymm[i][0] | s.r.ymm[i][1]) != 0) value |= 2;
                if ((s.r.ymm[i][2] | s.r.ymm[i][3]) != 0) value |= 4;
            }
            value &= s.r.xcr0;
        }
        s.r.gpr[c.RAX] = value & 0xffff_ffff;
        s.r.gpr[c.RDX] = value >> 32;
        return .next;
    }
    if (insn.modrm == 0xd1) {
        if (!c.has(s, .xsave)) return c.ill(s, insn.rawWord());
        return c.gpf(s); // XSETBV requires CPL=0, even for an invalid XCR index.
    }
    if (insn.modrm == 0xf8) return if (insn.is_compat) c.ill(s, insn.rawWord()) else c.gpf(s);
    const group = (insn.modrm >> 3) & 7;
    if (group == 6 or (!insn.isReg() and (group == 2 or group == 3 or group == 7))) return c.gpf(s);
    if (insn.modrm == 0xf9) return execRdtsc(s, true);
    // (XTEST needs RTM or HLE, which CPUID does not report: #UD)
    return c.ill(s, insn.rawWord());
}

pub fn execCpuid(s: c.St) c.Exit {
    if (c.smp) _ = @atomicRmw(u32, &s.h.fence_word, .Add, 0, .seq_cst);
    const leaf: u32 = @truncate(s.r.gpr[c.RAX]);
    const sub: u32 = @truncate(s.r.gpr[c.RCX]);
    const isa = s.priv().isa;
    var eax: u32 = 0;
    var ebx: u32 = 0;
    var ecx: u32 = 0;
    var edx: u32 = 0;
    const bit = struct {
        fn f(isa_val: u64, feat: c.Feature, b: u5) u32 {
            return if ((isa_val & c.featureBit(feat)) != 0) (@as(u32, 1) << b) else 0;
        }
    }.f;
    switch (leaf) {
        0 => {
            eax = 0x0d;
            ebx = 0x756e6547;
            edx = 0x49656e69;
            ecx = 0x6c65746e;
        },
        1 => {
            eax = 0x000a0671;
            ebx = 0x00010800;
            ecx = bit(isa, .sse3, 0) | bit(isa, .pclmulqdq, 1) | bit(isa, .ssse3, 9) |
                bit(isa, .fma, 12) | bit(isa, .cx16, 13) | bit(isa, .sse4_1, 19) |
                bit(isa, .sse4_2, 20) | bit(isa, .movbe, 22) | bit(isa, .popcnt, 23) |
                bit(isa, .aes, 25) | bit(isa, .xsave, 26) | bit(isa, .xsave, 27) |
                bit(isa, .avx, 28) | bit(isa, .f16c, 29) | bit(isa, .rdrand, 30);
            edx = (1 << 0) | (1 << 1) | (1 << 2) | (1 << 3) | (1 << 4) | (1 << 5) |
                (1 << 6) | (1 << 7) | (1 << 8) | (1 << 9) | (1 << 11) | (1 << 12) |
                (1 << 13) | (1 << 14) | (1 << 15) | (1 << 16) | (1 << 17) | (1 << 19) |
                (1 << 23) | (1 << 24) | (1 << 25) | (1 << 26) | (1 << 28);
        },
        4 => {
            switch (sub) {
                0 => {
                    eax = 0x1c000121;
                    ebx = 0x01c0003f;
                    ecx = 63;
                    edx = 0;
                },
                1 => {
                    eax = 0x1c000122;
                    ebx = 0x01c0003f;
                    ecx = 63;
                    edx = 0;
                },
                2 => {
                    eax = 0x1c000143;
                    ebx = 0x01c0003f;
                    ecx = 1023;
                    edx = 0;
                },
                3 => {
                    eax = 0x1c000163;
                    ebx = 0x03c0003f;
                    ecx = 16383;
                    edx = 6;
                },
                else => {},
            }
        },
        7 => {
            if (sub == 0) {
                ebx = bit(isa, .fsgsbase, 0) | bit(isa, .bmi1, 3) | bit(isa, .avx2, 5) |
                    bit(isa, .bmi2, 8) | (1 << 9) | bit(isa, .rdseed, 18) | bit(isa, .sha, 29);
                ecx = 1 << 22; // RDPID
            }
        },
        0x0b => {
            eax = if (sub == 0) 1 else 0;
            ebx = if (sub <= 1) 1 else 0;
            ecx = (sub & 0xff) | (if (sub == 0) @as(u32, 0x100) else if (sub == 1) @as(u32, 0x200) else 0);
            edx = 0;
        },
        0x0d => {
            if ((isa & c.featureBit(.xsave)) != 0) {
                const avx_on = (isa & c.featureBit(.avx)) != 0;
                const xsize: u32 = if (avx_on) 832 else 576;
                switch (sub) {
                    0 => {
                        eax = if (avx_on) 7 else 3;
                        ebx = if (avx_on and (s.r.xcr0 & 4) != 0) 832 else 576;
                        ecx = xsize;
                        edx = 0;
                    },
                    1 => {
                        eax = bit(isa, .xsaveopt, 0) | bit(isa, .xsavec, 1) | bit(isa, .xsave, 2);
                        ebx = xsize;
                    },
                    2 => {
                        if (avx_on) {
                            eax = 256;
                            ebx = 576;
                        }
                    },
                    else => {},
                }
            }
        },
        0x80000000 => eax = 0x80000008,
        0x80000001 => {
            ecx = bit(isa, .lahf_lm, 0) | bit(isa, .lzcnt, 5);
            edx = (1 << 11) | (1 << 20) | (1 << 27) | (1 << 29);
        },
        0x80000002, 0x80000003, 0x80000004 => {
            const brand = "unkernel x86-64-v3 CPU\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00";
            const off: usize = @intCast((leaf - 0x80000002) * 16);
            eax = std.mem.readInt(u32, brand[off..][0..4], .little);
            ebx = std.mem.readInt(u32, brand[off + 4 ..][0..4], .little);
            ecx = std.mem.readInt(u32, brand[off + 8 ..][0..4], .little);
            edx = std.mem.readInt(u32, brand[off + 12 ..][0..4], .little);
        },
        0x80000008 => eax = 0x0000302e,
        else => {},
    }
    s.r.gpr[c.RAX] = eax;
    s.r.gpr[c.RBX] = ebx;
    s.r.gpr[c.RCX] = ecx;
    s.r.gpr[c.RDX] = edx;
    return .next;
}

pub fn execGrp15(s: c.St, insn: d.Insn, next_rip: u64) c.Error!c.Exit {
    const sub: u3 = @truncate((insn.modrm >> 3) & 7);
    if (insn.isReg()) {
        if (insn.p_f3 and sub <= 3) {
            if (insn.is_compat or !c.has(s, .fsgsbase)) return c.ill(s, insn.rawWord());
            const sz: u8 = if (insn.rexW()) 64 else 32;
            const reg = insn.rmField();
            if (sub >= 2 and !c.canonical(c.getGpr(s.r, reg, sz, true))) return c.gpf(s);
            switch (sub) {
                0 => c.setGpr(s.r, reg, sz, true, s.r.fs_base),
                1 => c.setGpr(s.r, reg, sz, true, s.r.gs_base),
                2 => s.r.fs_base = c.getGpr(s.r, reg, sz, true),
                3 => s.r.gs_base = c.getGpr(s.r, reg, sz, true),
                else => unreachable,
            }
            return .next;
        }
        // LFENCE, MFENCE, SFENCE take no prefix (66, F2 and F3 forms are
        // TPAUSE, UMWAIT, UMONITOR and the like, which CPUID does not report).
        if (sub >= 5 and !insn.p_66 and !insn.p_f2 and !insn.p_f3) {
            if (c.smp) _ = @atomicRmw(u32, &s.h.fence_word, .Add, 0, .seq_cst);
            return .next;
        }
        return c.ill(s, insn.rawWord());
    }
    // The memory forms take no prefix, but for 66 /7 (CLFLUSHOPT, run as
    // CLFLUSH). 66 /6 (CLWB) and F3 /4 (PTWRITE) are #UD: CPUID reports
    // neither.
    if (insn.p_f2 or insn.p_f3 or (insn.p_66 and sub != 7)) return c.ill(s, insn.rawWord());
    if ((sub == 4 or sub == 5) and !c.has(s, .xsave)) return c.ill(s, insn.rawWord());
    if (sub == 6 and !c.has(s, .xsaveopt)) return c.ill(s, insn.rawWord());
    const va = try d.effectiveAddress(s, insn, next_rip);
    if ((sub <= 1 and (va & 15) != 0) or (sub >= 4 and sub <= 6 and (va & 63) != 0)) return c.gpf(s);
    switch (sub) {
        0 => try fxsave(s, va, insn.rexW()),
        1 => return fxrstor(s, va, insn.rexW()),
        2 => {
            const v = try c.readMem(s, u32, va);
            if ((v & 0xffff_0000) != 0) return c.gpf(s);
            s.r.mxcsr = v;
        },
        3 => try c.writeMem(s, u32, va, s.r.mxcsr),
        4 => {
            if (!c.has(s, .xsave)) return c.ill(s, insn.rawWord());
            try xsave(s, va, false, insn.rexW());
        },
        5 => {
            if (!c.has(s, .xsave)) return c.ill(s, insn.rawWord());
            return xrstor(s, va, insn.rexW());
        },
        6 => {
            if (!c.has(s, .xsaveopt)) return c.ill(s, insn.rawWord());
            try xsave(s, va, true, insn.rexW());
        },
        // CLFLUSH: the permission checks and faults of a byte load.
        7 => _ = try c.readMem(s, u8, va),
    }
    return .next;
}

fn abridgedTw(r: *const c.Regs) u8 {
    var ab: u8 = 0;
    for (0..8) |i| {
        if (c.x87Tag(r, @intCast(i)) != 3) ab |= (@as(u8, 1) << @intCast(i));
    }
    return ab;
}

/// An FXSAVE/XSAVE area at linear address `va`, each access checked and
/// translated as the instruction's.
const GuestArea = struct {
    s: c.St,
    va: u64,
    const Err = c.Error;
    inline fn rd(a: GuestArea, comptime T: type, off: u64) Err!T {
        return c.readMem(a.s, T, a.va +% off);
    }
    inline fn wr(a: GuestArea, comptime T: type, off: u64, v: T) Err!void {
        return c.writeMem(a.s, T, a.va +% off, v);
    }
    inline fn rd128(a: GuestArea, off: u64) Err![2]u64 {
        return c.readMem128(a.s, a.va +% off);
    }
    inline fn wr128(a: GuestArea, off: u64, v: [2]u64) Err!void {
        return c.writeMem128(a.s, a.va +% off, v);
    }
};

/// The same area when the TLB maps all of it (`hostArea`): offsets below
/// `split` at host address `first` + offset, the others at `next` + offset.
/// The area is 64-byte aligned, so no access crosses the page end.
const HostArea = struct {
    first: u64,
    next: u64,
    split: u64,
    const Err = error{};
    inline fn at(a: HostArea, off: u64) u64 {
        return (if (off < a.split) a.first else a.next) +% off;
    }
    inline fn rd(a: HostArea, comptime T: type, off: u64) Err!T {
        return Cpu.hostRead(T, a.at(off));
    }
    inline fn wr(a: HostArea, comptime T: type, off: u64, v: T) Err!void {
        Cpu.hostWrite(T, a.at(off), v);
    }
    inline fn rd128(a: HostArea, off: u64) Err![2]u64 {
        const p = a.at(off);
        return .{ Cpu.hostRead(u64, p), Cpu.hostRead(u64, p +% 8) };
    }
    inline fn wr128(a: HostArea, off: u64, v: [2]u64) Err!void {
        const p = a.at(off);
        Cpu.hostWrite(u64, p, v[0]);
        Cpu.hostWrite(u64, p +% 8, v[1]);
    }
};

fn saveX87(a: anytype, r: *const c.Regs, is_64: bool) @TypeOf(a).Err!void {
    try a.wr(u16, 0, r.fpu_cw);
    try a.wr(u16, 2, r.fpu_sw);
    try a.wr(u16, 4, abridgedTw(r));
    try a.wr(u16, 6, r.fpu_fop);
    if (is_64) {
        try a.wr(u64, 8, r.fpu_rip);
        try a.wr(u64, 16, r.fpu_rdp);
    } else {
        try a.wr(u32, 8, @truncate(r.fpu_rip));
        try a.wr(u32, 12, r.cs);
        try a.wr(u32, 16, @truncate(r.fpu_rdp));
        try a.wr(u32, 20, r.ds);
    }
    for (0..8) |i| {
        const phys = c.x87Phys(r, @intCast(i));
        const off = 32 + i * 16;
        try a.wr(u64, off, r.st[phys].sig);
        try a.wr(u16, off + 8, r.st[phys].exp);
    }
}

fn saveXmm(a: anytype, r: *const c.Regs) @TypeOf(a).Err!void {
    const nxmm: usize = if (r.is_compat == 0) 16 else 8;
    for (0..nxmm) |i| try a.wr128(160 + i * 16, .{ r.ymm[i][0], r.ymm[i][1] });
}

fn saveMxcsr(a: anytype, r: *const c.Regs) @TypeOf(a).Err!void {
    try a.wr(u32, 24, r.mxcsr);
    try a.wr(u32, 28, 0xffff);
}

fn fxsave(s: c.St, va: u64, is_64: bool) c.Error!void {
    try c.checkSegmentAccess(s, va, 512, true);
    _ = try c.checkAccessRange(s, va, 512);
    try s.m.probe(va, .write);
    try s.m.probe(va +% 511, .write);
    const a: GuestArea = .{ .s = s, .va = va };
    try saveX87(a, s.r, is_64);
    try saveMxcsr(a, s.r);
    try saveXmm(a, s.r);
}

fn restoreX87(a: anytype, r: *c.Regs, is_64: bool) @TypeOf(a).Err!void {
    r.fpu_cw = try a.rd(u16, 0);
    r.fpu_sw = try a.rd(u16, 2);
    const ab = try a.rd(u8, 4);
    r.fpu_fop = try a.rd(u16, 6) & 0x7ff;
    r.fpu_rip = if (is_64) try a.rd(u64, 8) else try a.rd(u32, 8);
    r.fpu_rdp = if (is_64) try a.rd(u64, 16) else try a.rd(u32, 16);
    for (0..8) |i| {
        const phys = c.x87Phys(r, @intCast(i));
        const off = 32 + i * 16;
        r.st[phys].sig = try a.rd(u64, off);
        r.st[phys].exp = try a.rd(u16, off + 8);
        const present = ((ab >> @intCast(phys)) & 1) != 0;
        c.x87SetTag(r, phys, if (!present) 3 else x87.classifyTag(r.st[phys].sig, r.st[phys].exp));
    }
}

fn restoreXmm(a: anytype, r: *c.Regs) @TypeOf(a).Err!void {
    const nxmm: usize = if (r.is_compat == 0) 16 else 8;
    for (0..nxmm) |i| {
        const v = try a.rd128(160 + i * 16);
        r.ymm[i][0] = v[0];
        r.ymm[i][1] = v[1];
    }
}

fn fxrstor(s: c.St, va: u64, is_64: bool) c.Error!c.Exit {
    const mxcsr = try c.readMem(s, u32, va +% 24);
    if ((mxcsr & 0xffff_0000) != 0) return c.gpf(s);
    var regs = s.r.*;
    const a: GuestArea = .{ .s = s, .va = va };
    try restoreX87(a, &regs, is_64);
    try restoreXmm(a, &regs);
    regs.mxcsr = mxcsr;
    s.r.* = regs;
    return .next;
}

fn requestedState(s: c.St) u64 {
    return (((s.r.gpr[c.RDX] & 0xffff_ffff) << 32) | (s.r.gpr[c.RAX] & 0xffff_ffff)) & s.r.xcr0;
}

fn saveComponents(a: anytype, r: *const c.Regs, is_64: bool, rfbm: u64, compact: bool) @TypeOf(a).Err!void {
    if ((rfbm & 1) != 0) try saveX87(a, r, is_64);
    if ((rfbm & 2) != 0) try saveXmm(a, r);
    if ((rfbm & (if (compact) @as(u64, 2) else 6)) != 0) try saveMxcsr(a, r);
    if ((rfbm & 4) != 0) {
        const ny: usize = if (r.is_compat == 0) 16 else 8;
        for (0..ny) |i| try a.wr128(576 + i * 16, .{ r.ymm[i][2], r.ymm[i][3] });
    }
}

/// The save area of XSAVE/XSAVEC (legacy area, header and, when requested,
/// the AVX state) is checked for writing, both pages, before the first
/// store: a fault leaves memory unchanged.
fn xsaveCheck(s: c.St, va: u64, rfbm: u64) c.Error!void {
    const size: u64 = if ((rfbm & 4) != 0) 832 else 576;
    try c.checkSegmentAccess(s, va, size, true);
    const mva = try c.checkAccessRange(s, va, size);
    try s.m.probe(mva, .write);
    try s.m.probe(c.maskVa(s.r, mva +% (size - 1)), .write);
}

fn xsave(s: c.St, va: u64, is_opt: bool, is_64: bool) c.Error!void {
    _ = is_opt;
    const rfbm = requestedState(s);
    const old_bv = try c.readMem(s, u64, va +% 512);
    try xsaveCheck(s, va, rfbm);
    try saveComponents(GuestArea{ .s = s, .va = va }, s.r, is_64, rfbm, false);
    // Conservatively track every requested component as in use. Unrequested
    // XSTATE_BV bits and all other header bytes belong to the caller.
    try c.writeMem(s, u64, va +% 512, old_bv | rfbm);
}

pub fn execXsavec(s: c.St, va: u64, is_64: bool) c.Error!void {
    const rfbm = requestedState(s);
    try xsaveCheck(s, va, rfbm);
    try writeXsavec(GuestArea{ .s = s, .va = va }, s.r, is_64, rfbm);
}

fn writeXsavec(a: anytype, r: *const c.Regs, is_64: bool, rfbm: u64) @TypeOf(a).Err!void {
    try saveComponents(a, r, is_64, rfbm, true);
    try a.wr(u64, 512, rfbm);
    try a.wr(u64, 520, rfbm | (@as(u64, 1) << 63));
    for (0..6) |i| try a.wr(u64, 528 + i * 8, 0);
}

/// What XRSTOR does with the state components of its area.
const XrstorPlan = struct {
    rfbm: u64,
    /// The components it loads; the other requested ones get their initial
    /// values.
    active: u64,
    compact: bool,

    /// From the area's header; null: #GP.
    fn read(a: anytype, s: c.St, rfbm: u64) @TypeOf(a).Err!?XrstorPlan {
        const bv = try a.rd(u64, 512);
        const comp = try a.rd(u64, 520);
        const compact = (comp >> 63) != 0;
        if (compact) {
            const format = comp & ~(@as(u64, 1) << 63);
            if (!c.has(s, .xsavec) or (format & ~s.r.xcr0) != 0 or (bv & ~format) != 0) return null;
            for (0..6) |i| if (try a.rd(u64, 528 + i * 8) != 0) return null;
        } else {
            if (comp != 0 or (bv & ~s.r.xcr0) != 0 or try a.rd(u64, 528) != 0) return null;
        }
        return .{ .rfbm = rfbm, .active = rfbm & bv, .compact = compact };
    }

    fn loadsMxcsr(p: XrstorPlan) bool {
        return if (p.compact) (p.active & 2) != 0 else (p.rfbm & 6) != 0;
    }

    /// False, with `r` partly changed: reserved MXCSR bits (#GP).
    fn load(p: XrstorPlan, a: anytype, r: *c.Regs, is_64: bool) @TypeOf(a).Err!bool {
        if ((p.active & 1) != 0) try restoreX87(a, r, is_64) else if ((p.rfbm & 1) != 0) x87.initState(r);
        if (p.loadsMxcsr()) {
            const mxcsr = try a.rd(u32, 24);
            if ((mxcsr & 0xffff_0000) != 0) return false;
            r.mxcsr = mxcsr;
        } else if (p.compact and (p.rfbm & 2) != 0) r.mxcsr = 0x1f80;
        const ny: usize = if (r.is_compat == 0) 16 else 8;
        if ((p.active & 2) != 0) {
            try restoreXmm(a, r);
        } else if ((p.rfbm & 2) != 0) {
            for (0..ny) |i| {
                r.ymm[i][0] = 0;
                r.ymm[i][1] = 0;
            }
        }
        if ((p.rfbm & 4) != 0) {
            for (0..ny) |i| {
                const hi = if ((p.active & 4) != 0) try a.rd128(576 + i * 16) else [2]u64{ 0, 0 };
                r.ymm[i][2] = hi[0];
                r.ymm[i][3] = hi[1];
            }
        }
        return true;
    }
};

fn xrstor(s: c.St, va: u64, is_64: bool) c.Error!c.Exit {
    const rfbm = requestedState(s);
    const a: GuestArea = .{ .s = s, .va = va };
    const plan = try XrstorPlan.read(a, s, rfbm) orelse return c.gpf(s);
    var regs = s.r.*;
    if (!try plan.load(a, &regs, is_64)) return c.gpf(s);
    s.r.* = regs;
    return .next;
}

/// The `size` bytes at 64-byte aligned `va` (at most two pages) through the
/// data TLB (`writing`: the write TLB, which misses on a page that holds
/// decoded code), or null: a non-canonical address, the end of the 32-bit
/// address space or a miss.
fn hostArea(s: c.St, va: u64, size: u64, writing: bool) ?HostArea {
    const mva = c.checkAccessRange(s, va, size) catch return null;
    const first = (if (writing) s.m.writeFast(mva, 64) else s.m.readFast(mva, 64)) orelse return null;
    const split = 4096 - (mva & 0xfff);
    if (split >= size) return .{ .first = first, .next = first, .split = split };
    const mva2 = c.maskVa(s.r, mva +% split);
    if (mva2 < mva) return null;
    const second = (if (writing) s.m.writeFast(mva2, 64) else s.m.readFast(mva2, 64)) orelse return null;
    return .{ .first = first, .next = second -% split, .split = split };
}

/// XSAVEC and XRSTOR from compiled code (jit/xstate.zig): meta bit 0
/// XSAVEC, bit 1 REX.W; `va` the operand's linear address, its segment
/// checked. EDX:EAX and the vector registers are in memory. Returns 1 for
/// what the reference executor must run, with nothing changed: a TLB miss or
/// any fault; else 0.
pub fn jitXstate(regs_ptr: u64, cpu_ptr: u64, meta: u64, va_raw: u64) callconv(.c) u64 {
    const cpu: *Cpu = @ptrFromInt(@as(usize, @intCast(cpu_ptr)));
    const s: c.St = .{ .r = @ptrFromInt(@as(usize, @intCast(regs_ptr))), .h = &cpu.priv.hart, .m = cpu };
    const save = meta & 1 != 0;
    const is_64 = meta & 2 != 0;
    if (!(if (save) c.has(s, .xsavec) else c.has(s, .xsave))) return 1;
    const va = c.maskVa(s.r, va_raw);
    if ((va & 63) != 0) return 1;
    const rfbm = requestedState(s);
    const a = hostArea(s, va, if ((rfbm & 4) != 0) 832 else 576, save) orelse return 1;
    if (save) {
        writeXsavec(a, s.r, is_64, rfbm) catch unreachable;
        return 0;
    }
    const plan = (XrstorPlan.read(a, s, rfbm) catch unreachable) orelse return 1;
    if (plan.loadsMxcsr() and ((a.rd(u32, 24) catch unreachable) & 0xffff_0000) != 0) return 1;
    const ok = plan.load(a, s.r, is_64) catch unreachable;
    std.debug.assert(ok);
    return 0;
}
