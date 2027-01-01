// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
const std = @import("std");
const ops = @import("../ops.zig");
const state = @import("../state.zig");
const kwemu = @import("../../emu/kwemu.zig");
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
const Block = kwemu.Block;
const Region = jc.Region;
const W = jc.W;

pub const kinds = [_]H{
    .jcc_exit,
    .jcc_side,
    .jmp_f,
    .call_f,
    .ret_op,
    .jmp_r,
    .call_r,
    .jmp_m,
    .call_m,
    .goto,
};

pub const Ext = struct {};

pub fn supported(o: Op) bool {
    return switch (o.h) {
        .jcc_exit, .jcc_side, .jmp_f, .call_f, .ret_op, .jmp_r, .call_r, .jmp_m, .call_m, .goto => true,
        else => false,
    };
}

pub fn usage(o: Op) Use {
    return switch (o.h) {
        .jcc_exit, .jcc_side => .{ .flags_read = true },
        .jmp_f, .goto => .{},
        .call_f => .{ .read = cm.xbit(state.RSP), .write = cm.xbit(state.RSP), .flags_read = true },
        .ret_op => .{ .read = cm.xbit(state.RSP), .write = cm.xbit(state.RSP), .flags_read = true },
        .jmp_r => .{ .read = cm.xbit(o.d) },
        .call_r => .{ .read = cm.xbit(o.d) | cm.xbit(state.RSP), .write = cm.xbit(state.RSP), .flags_read = true },
        .jmp_m => mem.memAddrUse(o).with(.{ .flags_read = true }),
        .call_m => mem.memAddrUse(o).with(.{ .read = cm.xbit(state.RSP), .write = cm.xbit(state.RSP), .flags_read = true }),
        else => unreachable,
    };
}

pub inline fn isCompatBlock(b: *const Block) bool {
    return (b.pc >> 32) == 0x8000_0000;
}

pub inline fn keyOf(b: *const Block, va: u64) u64 {
    if (isCompatBlock(b)) return (va & 0xffff_ffff) | (@as(u64, 1) << 63);
    return va;
}

pub inline fn stripKey(pc: u64) u64 {
    if ((pc >> 32) == 0x8000_0000) return pc & 0xffff_ffff;
    return pc;
}

/// The computed target in `local` is canonical. In compatibility mode every
/// target is valid: CS's limit is 4 GiB (state.Priv.easy_seg).
fn checkTarget(e: *Emit, at: At, local: u32) void {
    if (e.x.is_compat) return;
    e.get(local);
    e.k64(16);
    e.op(W.i64_shl);
    e.k64(16);
    e.op(W.i64_shr_s);
    e.get(local);
    e.op(W.i64_ne);
    e.open(W.@"if", W.void_t);
    e.handBack(at.k, at.pc);
    e.close();
}

/// checkTarget of a direct target.
fn checkFixedTarget(e: *Emit, at: At, target: u64) void {
    if (!e.x.is_compat and !state.canonical(target)) e.handBack(at.k, at.pc);
}

fn directExit(e: *Emit, pc: u64) void {
    if (e.rg == null) return e.exit(pc, jc.code_done);
    e.k64(pc);
    e.set(cm.l_npc);
    e.k64(jc.code_done);
    e.set(cm.l_code);
}

pub fn emit(e: *Emit, o: Op, at: At) void {
    switch (o.h) {
        .jcc_side => {
            alu.cond(e, @truncate(o.d));
            e.open(W.@"if", W.void_t);
            checkFixedTarget(e, at, o.imm);
            const tgt_key = keyOf(at.b, o.imm);
            if (e.rg) |rg| {
                e.regionSide(rg, tgt_key, at.k, at.b);
            } else {
                e.exit(tgt_key, jc.code_side + at.k);
                e.brExit();
            }
            e.close();
        },
        .jcc_exit => {
            if (!e.x.is_compat and !state.canonical(o.imm)) {
                alu.cond(e, @truncate(o.d));
                e.open(W.@"if", W.void_t);
                checkFixedTarget(e, at, o.imm);
                e.close();
            }
            const tgt_key = keyOf(at.b, o.imm);
            const fall_key = keyOf(at.b, stripKey(at.b.end_pc));
            if (at.self_loop) {
                alu.cond(e, @truncate(o.d));
                e.open(W.@"if", W.void_t);
                e.backEdge(at.b);
                e.close();
                e.exit(fall_key, jc.code_done);
            } else {
                if (e.rg == null) jit.syncExact(e);
                e.k64(tgt_key);
                e.k64(fall_key);
                alu.cond(e, @truncate(o.d));
                e.op(W.select);
                e.set(cm.l_npc);
                e.k64(jc.code_done);
                e.set(cm.l_code);
            }
        },
        .jmp_f, .goto => {
            if (o.h == .jmp_f) checkFixedTarget(e, at, o.imm);
            const tgt_key = keyOf(at.b, o.imm);
            if (at.self_loop) {
                e.backEdge(at.b);
            } else {
                if (e.rg == null) jit.syncExact(e);
                directExit(e, tgt_key);
            }
        },
        .call_f => {
            checkFixedTarget(e, at, o.imm);
            const step: u64 = o.sz >> 3;
            const ret_va = stripKey(at.b.end_pc);
            const off = mem.stackAccess(e, -@as(i64, @intCast(step)), at, step, true);
            e.k64(ret_va);
            if (o.sz == 32) e.mem(W.i64_store32, 0, off) else e.mem(W.i64_store, 0, off);
            mem.advanceStack(e, -@as(i64, @intCast(step)));

            const tgt_key = keyOf(at.b, o.imm);
            if (at.self_loop) {
                e.backEdge(at.b);
            } else {
                if (e.rg == null) jit.syncExact(e);
                directExit(e, tgt_key);
            }
        },
        .ret_op => {
            const step: u64 = o.sz >> 3;
            if (e.rg == null) jit.syncExact(e);
            const off = mem.stackAccess(e, 0, at, step, false);
            if (o.sz == 32) e.mem(W.i64_load32_u, 0, off) else e.mem(W.i64_load, 0, off);
            if (isCompatBlock(at.b)) {
                e.k64(@as(u64, 1) << 63);
                e.op(W.i64_or);
            }
            e.set(cm.l_npc);
            checkTarget(e, at, cm.l_npc);
            mem.advanceStack(e, @intCast(step + o.imm));
            e.k64(jc.code_done);
            e.set(cm.l_code);
        },
        .jmp_r, .jmp_m => {
            if (e.rg == null) jit.syncExact(e);
            if (o.h == .jmp_m) mem.loadScalar(e, o, at, o.sz >> 3) else e.get(cm.localGpr(o.d));
            if (isCompatBlock(at.b)) {
                e.k64(0xffff_ffff);
                e.op(W.i64_and);
                e.k64(@as(u64, 1) << 63);
                e.op(W.i64_or);
            }
            e.set(cm.l_npc);
            checkTarget(e, at, cm.l_npc);
            e.k64(jc.code_done);
            e.set(cm.l_code);
        },
        .call_r, .call_m => {
            const step: u64 = o.sz >> 3;
            const ret_va = stripKey(at.b.end_pc);
            if (o.h == .call_m) mem.loadScalar(e, o, at, step) else e.get(cm.localGpr(o.d));
            if (isCompatBlock(at.b)) {
                e.k64(0xffff_ffff);
                e.op(W.i64_and);
                e.k64(@as(u64, 1) << 63);
                e.op(W.i64_or);
            }
            e.set(cm.l_t);
            checkTarget(e, at, cm.l_t);

            const off = if (o.h == .call_r)
                mem.stackAccess(e, -@as(i64, @intCast(step)), at, step, true)
            else blk: {
                mem.emitStackVa(e, -@as(i64, @intCast(step)));
                e.tlbCheck(at.k, at.pc, jc.tlb_w_off, step);
                break :blk 0;
            };
            e.k64(ret_va);
            if (o.sz == 32) e.mem(W.i64_store32, 0, off) else e.mem(W.i64_store, 0, off);

            mem.advanceStack(e, -@as(i64, @intCast(step)));

            // The target was checked above, before the stack changed.
            if (e.rg == null) jit.syncExact(e);
            e.get(cm.l_t);
            e.set(cm.l_npc);
            e.k64(jc.code_done);
            e.set(cm.l_code);
        },
        else => unreachable,
    }
}

pub fn beginMember(e: *Emit, o: []const Op) void {
    _ = .{ e, o };
}

pub fn sync(e: *Emit) void {
    _ = e;
}

pub fn selfLoop(last: Op, b: *const Block) bool {
    return switch (last.h) {
        .jcc_exit, .jmp_f, .call_f, .goto => keyOf(b, last.imm) == b.pc,
        else => false,
    };
}

// Stack returns and indirect jumps may reach every member. Keys retain
// the execution mode throughout the graph.
pub const Edges = struct { t: [2]?u64 = .{ null, null }, all: bool = false };
pub fn clusterEdges(o: Op, b: *const Block) Edges {
    return switch (o.h) {
        .jmp_r, .jmp_m => .{ .all = true },
        // RET reads an unconstrained stack target. Include its back edges
        // so recursive/return-threaded cycles retain local deferred flags.
        .ret_op => .{ .all = true },
        else => .{ .t = targets(o, b) },
    };
}

pub fn targets(o: Op, b: *const Block) [2]?u64 {
    return switch (o.h) {
        .jcc_side, .jmp_f, .goto => .{ keyOf(b, o.imm), null },
        .jcc_exit => .{ keyOf(b, o.imm), keyOf(b, stripKey(b.end_pc)) },
        .call_f => .{ keyOf(b, o.imm), keyOf(b, stripKey(b.end_pc)) },
        .call_r, .call_m => .{ keyOf(b, stripKey(b.end_pc)), null },
        else => .{ null, null },
    };
}

/// Whether member block tb may follow a call (as A64's isCallReturnSite): a
/// CALL rel32 or a near CALL r/m ends right before it. Only an estimate (bytes
/// before the block may be data or another instruction's tail): a return to a
/// member it misses leaves the region, which stays correct.
fn isCallReturnSite(tb: *const Block) bool {
    const at = stripKey(tb.pc) & 0xfff;
    if (at < 7) return true;
    const p = tb.host;
    const rd = struct {
        fn f(h: u64, back: u64) u8 {
            return kwemu.Cpu.hostRead(u8, h - back);
        }
    }.f;
    if (rd(p, 5) == 0xe8) return true;
    // FF /2 by ModR/M form: register or [reg], +disp8, +disp32 (with SIB).
    const m2 = rd(p, 1);
    if (rd(p, 2) == 0xff and ((m2 >= 0xd0 and m2 <= 0xd7) or (m2 >= 0x10 and m2 <= 0x17 and m2 != 0x14 and m2 != 0x15))) return true;
    const m3 = rd(p, 2);
    if (rd(p, 3) == 0xff and (m3 == 0x14 or (m3 >= 0x50 and m3 <= 0x57 and m3 != 0x54))) return true;
    if (rd(p, 4) == 0xff and rd(p, 3) == 0x54) return true;
    const m6 = rd(p, 5);
    if (rd(p, 6) == 0xff and (m6 == 0x15 or (m6 >= 0x90 and m6 <= 0x97 and m6 != 0x94))) return true;
    if (rd(p, 7) == 0xff and rd(p, 6) == 0x94) return true;
    return false;
}

fn indirectTargets(e: *Emit, rg: *Region, ret: bool) void {
    // Sort indexes at emission time, keeping each member's dispatch slot.
    // An unsigned comparison includes the compat tag and all PC bits. A
    // return considers call return sites only.
    var ordered: [jc.max_members]usize = undefined;
    var n: usize = 0;
    for (0..rg.n) |i| {
        if (ret and !isCallReturnSite(rg.block(i))) continue;
        var pos = n;
        while (pos > 0 and rg.block(ordered[pos - 1]).pc > rg.block(i).pc) : (pos -= 1) {
            ordered[pos] = ordered[pos - 1];
        }
        ordered[pos] = i;
        n += 1;
    }
    if (n == 0) return;
    // Every leaf transfers to its member with the flags deferred
    // (`syncTransfer`): do that once here, for all of them; the path that
    // leaves the region (no member matched) also uses the deferred state
    // materialized in the epilogue.
    const saved = jit.syncIndirect(e);
    targetTree(e, rg, ordered[0..n]);
    if (!e.x.flags.enabled) e.x.alu = saved;
}

fn targetTree(e: *Emit, rg: *Region, members: []const usize) void {
    // A nonmember can reach any leaf. Enter only on full equality.
    if (members.len == 1) return e.targetIf(rg, members[0]);
    const mid = members.len / 2;
    e.get(cm.l_npc);
    e.k64(rg.block(members[mid]).pc);
    e.op(W.i64_lt_u);
    e.open(W.@"if", W.void_t);
    targetTree(e, rg, members[0..mid]);
    e.op(W.@"else");
    targetTree(e, rg, members[mid..]);
    e.close();
}

pub fn memberTail(e: *Emit, rg: *Region, b: *const Block, last: Op) bool {
    switch (last.h) {
        .jmp_f, .call_f, .goto => if (rg.memberAt(keyOf(b, last.imm))) |t| {
            // Branches on every path: nothing falls through to the exit.
            e.toMember(rg, t);
            return true;
        },
        .jcc_exit => {
            for ([_]u64{ keyOf(b, last.imm), keyOf(b, stripKey(b.end_pc)) }) |pt| {
                if (rg.memberAt(pt)) |t| e.targetIf(rg, t);
            }
        },
        .ret_op, .jmp_r, .call_r, .jmp_m, .call_m => indirectTargets(e, rg, last.h == .ret_op),
        else => {},
    }
    // Member targets above preserve deferred flags. An unmatched target
    // returns to run, which must see the complete architectural state.
    e.site = 0;
    jit.sync(e);
    return false;
}

pub fn indirect(last: Op) bool {
    return last.h == .ret_op or last.h == .jmp_r or last.h == .call_r or last.h == .jmp_m or last.h == .call_m;
}
