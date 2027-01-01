// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
// Copyright (C) 2026 Gabriel Pérez
const std = @import("std");
const builtin = @import("builtin");
const ops = @import("../ops.zig");
const state = @import("../state.zig");
const jc = @import("../../emu/jitcore.zig");
const jit = @import("emit.zig");
const cm = @import("common.zig");
const vec = @import("vec.zig");
const kwemu = @import("../../emu/kwemu.zig");
const ctrl = @import("../ctrl.zig");
const Op = ops.Op;
const H = ops.H;
const Use = jit.Use;
const Emit = jit.Emit;
const At = jit.At;
const W = jc.W;

pub const kinds = [_]H{
    .lea_m,
    .load_u,
    .load_s,
    .store_r,
    .store_i,
    .push_r,
    .push_m,
    .pop_r,
    .load_v,
    .store_v,
    .alu_m,
    .alu_mem,
    .unary_m,
    .imul_m,
    .mul_m,
    .atomic,
    .cmov_m,
    .setcc_m,
    .mulx_m,
    .bscan_m,
    .bit_m,
};

/// The member's coalesced TLB checks (`planMember`).
pub const Ext = struct {
    /// Planned for the member being emitted (its first op plans it).
    planned: bool = false,
    plan: [max_plan_ops]Plan = @splat(.{}),
    head: [max_clusters]Head = @splat(.{}),
    /// Loop-invariant ranges, l_hoist + s: slots 0 .. n_rg - 1 the
    /// region's (`beginRegion`, for the whole module), then n_pre of the
    /// self-loop member being emitted (`loopPreheader`).
    hoist: [cm.n_hoist]Hoist = @splat(.{}),
    n_rg: u8 = 0,
    n_pre: u8 = 0,
    /// Bit m: region member m is on a cycle of the region's branches.
    rg_in_loop: u16 = 0,
    /// Bit m: member m (0: a module's only block) shares no TLB check over
    /// more than one access's bytes (`jc.spanHandBack`).
    narrow: u16 = 0,
    /// The registers of the region's slots.
    rg_bases: u16 = 0,
    /// Self-loop page windows (`ivPlan`, `loopHead`).
    iv: [cm.n_iv]IvGroup = @splat(.{}),
    n_iv: u8 = 0,
    iv_site_group: [max_plan_ops]u8 = @splat(0xff),
    iv_site_delta: [max_plan_ops]u16 = @splat(0),
    iv_sites: u64 = 0,
    fill_exit: bool = false,
    tmp: Tmp = undefined,
};

const lt0 = cm.l_mem;
const i32_load8_s = 0x2c;
const i32_load16_s = 0x2e;

pub fn supported(o: Op) bool {
    return switch (o.h) {
        .lea_m, .load_u, .load_s, .store_r, .store_i, .push_r, .push_m, .pop_r, .alu_m, .alu_mem, .unary_m, .imul_m, .mul_m => true,
        .cmov_m, .setcc_m, .mulx_m, .bscan_m, .bit_m => true,
        .load_v, .store_v => true,
        .atomic => true,
        else => false,
    };
}

pub fn memAddrUse(o: Op) Use {
    var rb: u16 = 0;
    const base_code: u8 = o.e & 0x1f;
    if (base_code < 16) rb |= cm.xbit(base_code);
    if (ops.memIndex(o)) |idx| rb |= cm.xbit(idx);
    return .{
        .read = rb,
        .fs_read = (o.aux & ops.mem_fs) != 0,
    };
}

/// The checks of a vec_m's memory operand `a` (its address resolved:
/// ops.vecMemAddress) of `size` bytes: leaves the host address on the
/// stack and returns the offset to add, as `access`.
pub fn vecOperand(e: *Emit, a: Op, at: At, size: u64, align_mask: u64) u64 {
    return access(e, a, at, memorySegment(a), size, false, align_mask);
}

/// Read a scalar operand without changing any architectural register or
/// flags. A failed check hands back before the instruction executes.
pub fn loadScalar(e: *Emit, o: Op, at: At, size: u64) void {
    const off = access(e, o, at, memorySegment(o), size, false, 0);
    e.mem(switch (size) {
        1 => W.i64_load8_u,
        2 => W.i64_load16_u,
        4 => W.i64_load32_u,
        else => W.i64_load,
    }, 0, off);
}

/// The checks of a stack access of `size` bytes at RSP + `delta`: leaves the
/// host address on the stack and returns the offset the access adds to it.
pub fn stackAccess(e: *Emit, delta: i64, at: At, size: u64, writing: bool) u64 {
    return accessAt(e, null, delta, at, 3, size, writing, 0);
}

/// The checks of a write of `size` bytes at memory operand `o`: leaves the
/// host address on the stack and returns the offset to add, as `access`.
pub fn storeOperand(e: *Emit, o: Op, at: At, size: u64) u64 {
    return access(e, o, at, memorySegment(o), size, true, 0);
}

const fs_base_reg: u8 = 17;
const fs_sym_root: u16 = 0xffff;

/// The checks of an access of `size` bytes at the address in l_va, made by
/// the caller (segment `segment`): leaves the host address on the stack.
pub fn accessVa(e: *Emit, at: At, segment: u8, size: u64, writing: bool) void {
    segmentCheck(e, at, segment, size, writing);
    e.tlbCheck(at.k, at.pc, if (writing) jc.tlb_w_off else jc.tlb_r_off, size);
}

/// The checks of an access of `size` bytes at memory operand `a` (segment
/// `segment`, a write if `writing`): leaves the host address on the stack
/// and returns the offset the access adds to it. Op k's plan may take the
/// TLB check of a cluster of accesses (its head) or the host address of an
/// earlier check (a use); anything else checks the access alone.
/// `a` null: a stack access at RSP + `stack`. `align_mask`: the address
/// must be aligned (MOVAPS and the like; a misaligned one hands back).
fn access(e: *Emit, a: ?Op, at: At, segment: u8, size: u64, writing: bool, align_mask: u64) u64 {
    return accessAt(e, a, 0, at, segment, size, writing, align_mask);
}

fn accessAt(e: *Emit, a: ?Op, stack: i64, at: At, segment: u8, size: u64, writing: bool, align_mask: u64) u64 {
    const p: Plan = if (e.x.mem.planned and at.k < max_plan_ops) e.x.mem.plan[at.k] else .{};
    if (p.mode == .normal or align_mask != 0) {
        if (a) |o| emitVaRaw(e, o, cm.l_va) else emitStackVa(e, stack);
    }
    segmentCheck(e, at, segment, size, writing);
    if (align_mask != 0) {
        e.get(cm.l_va);
        e.k64(align_mask);
        e.op(W.i64_and);
        e.k64(0);
        e.op(W.i64_ne);
        e.open(W.@"if", W.void_t);
        e.handBack(at.k, at.pc);
        e.close();
    }
    switch (p.mode) {
        .normal => {
            if (!writing and align_mask == 0 and splitLoad(e.x.is_compat, size) and e.table) {
                e.tlbCheckSplit(at.k, at.pc, size);
            } else {
                e.tlbCheck(at.k, at.pc, if (writing) jc.tlb_w_off else jc.tlb_r_off, size);
            }
            return 0;
        },
        .head => {
            const h = e.x.mem.head[p.cluster];
            if (h.base < 16 or h.base == fs_base_reg or h.index < 16) {
                var has_term = false;
                if (h.base != 16) {
                    e.get(if (h.base == fs_base_reg) cm.l_fsbase else cm.localGpr(h.base));
                    has_term = true;
                }
                if (h.index < 16) {
                    e.get(cm.localGpr(h.index));
                    if (h.scale != 0) {
                        e.k64(h.scale);
                        e.op(W.i64_shl);
                    }
                    if (has_term) e.op(W.i64_add);
                    has_term = true;
                }
                if (h.off != 0) {
                    e.k64(@bitCast(h.off));
                    e.op(W.i64_add);
                }
                if (e.x.is_compat) {
                    e.k64(0xffff_ffff);
                    e.op(W.i64_and);
                }
            } else e.k64(@bitCast(h.off));
            e.set(cm.l_va);
            sharedCheck(e, at.k, at.pc, p.write, h.base == 16 and h.index == 16, h.span);
            if (e.mem32) e.op(W.i64_ext_u);
            e.tee(cm.l_tlb + p.slot);
            e.addr();
            return p.delta;
        },
        .use => {
            e.get(cm.l_tlb + p.slot);
            e.addr();
            return p.delta;
        },
        .hoist_use, .rg_use => {
            e.get(cm.l_hoist + p.slot);
            e.addr();
            return p.delta;
        },
        .rg_head => {
            // The first pass through here in this run of the function checks
            // the slot's range (l_g bit 16 + slot); later ones reuse it.
            const bit: u64 = @as(u64, 1) << @intCast(16 + @as(u32, p.slot));
            e.get(l_g);
            e.k64(bit);
            e.op(W.i64_and);
            e.op(W.i64_eqz);
            e.open(W.@"if", W.void_t);
            hoistCheck(e, p.slot, at.k, at.pc);
            e.get(l_g);
            e.k64(bit);
            e.op(W.i64_or);
            e.set(l_g);
            e.close();
            e.get(cm.l_hoist + p.slot);
            e.addr();
            return p.delta;
        },
        .iv_use => {
            e.get(cm.l_iv + p.slot);
            e.addr();
            return p.delta;
        },
    }
}

/// The TLB check of `span` + 1 bytes at l_va that several accesses share. A
/// miss because they cross a page end is flagged (`jc.spanHandBack`), but
/// in a constant page and in a narrow member it cannot be the sharing's.
fn sharedCheck(e: *Emit, k: usize, pc: u64, write: bool, page: bool, span: u16) void {
    const tlb: u64 = if (write) jc.tlb_w_off else jc.tlb_r_off;
    const n = @as(u64, span) + 1;
    if (page or narrow(e)) e.tlbCheck(k, pc, tlb, n) else e.tlbCheckSpan(k, pc, tlb, n);
}

/// Whether op k's memory access uses an already-checked TLB host address
/// (cluster follow, preheader/region hoist or page-window use) and therefore
/// cannot fault or hand back on TLB translation. A self-loop's window is
/// checked at the head of the pass (`loopHead`), where the flags of the pass
/// before are whole: a member's last op leaves them all live.
pub fn isPrechecked(e: *const Emit, k: usize) bool {
    if (!e.x.mem.planned or k >= max_plan_ops) return false;
    return switch (e.x.mem.plan[k].mode) {
        .use, .hoist_use, .rg_use, .iv_use => true,
        else => false,
    };
}

/// Whether an unaligned load of `size` bytes that misses its TLB check runs
/// on across a page end (Cpu.jitLoadSplit) instead of handing back.
fn splitLoad(compat: bool, size: u64) bool {
    return !compat and size >= 16 and size <= jc.split_max;
}

/// Before anything of a module is emitted.
pub fn beginModule(e: *Emit, cpu: *kwemu.Cpu, b: *const kwemu.Block, rg: ?*const jc.Region) void {
    e.x.mem.narrow = 0;
    e.x.mem.fill_exit = false;
    e.x.mem.iv_sites = 0;
    e.x.mem.n_iv = 0;
    for (0..if (rg) |r| r.n else 1) |m| {
        const pc = if (rg) |r| r.block(m).pc else b.pc;
        if (jc.narrowChecks(cpu, pc)) e.x.mem.narrow |= @as(u16, 1) << @intCast(m);
    }
}

/// Whether the member being emitted is compiled without span checks.
fn narrow(e: *const Emit) bool {
    const m: u4 = if (e.rg) |rg| @intCast(rg.cur) else 0;
    return e.x.mem.narrow >> m & 1 != 0;
}

/// jitcore's l_g: bits 0..15 the members checked in this run of a region's
/// function, 16 + s the region hoist slot s checked (`beginRegion`).
const l_g: u32 = cm.l_region + 3;

/// Before op o of a region member: if it is a barrier, or writes the
/// register of a region slot (in a member on no cycle), the slots are
/// checked again at their next use (before: the op may leave for another
/// member).
pub fn beforeOp(e: *Emit, o: Op) void {
    const ext = &e.x.mem;
    if (e.rg == null or ext.n_rg == 0) return;
    if (!barrier(e, o) and jit.usage(o).write & ext.rg_bases == 0) return;
    e.get(l_g);
    e.k64(0xffff);
    e.op(W.i64_and);
    e.set(l_g);
}

/// Check hoist slot s's whole range (handing op k back on a miss) and keep
/// its host address in l_hoist + s.
fn hoistCheck(e: *Emit, s: u8, k: usize, pc: u64) void {
    const h = e.x.mem.hoist[s];
    if (h.base < 16 or h.base == fs_base_reg) {
        e.get(if (h.base == fs_base_reg) cm.l_fsbase else cm.localGpr(h.base));
        if (h.off != 0) {
            e.k64(@bitCast(h.off));
            e.op(W.i64_add);
        }
        if (e.x.is_compat) {
            e.k64(0xffff_ffff);
            e.op(W.i64_and);
        }
    } else e.k64(@bitCast(h.off));
    e.set(cm.l_va);
    sharedCheck(e, k, pc, h.write, h.base == 16, h.span);
    if (e.mem32) e.op(W.i64_ext_u);
    e.set(cm.l_hoist + s);
}

pub fn usage(o: Op) Use {
    return switch (o.h) {
        .lea_m => memAddrUse(o).with(.{ .write = cm.xbit(o.d) }),
        .load_u, .load_s => memAddrUse(o).with(.{ .write = cm.xbit(o.d), .flags_read = true }),
        .store_r => memAddrUse(o).with(.{ .read = cm.gprCodeBit(o.d), .flags_read = true }),
        .store_i => memAddrUse(o).with(.{ .flags_read = true }),
        .push_r => .{ .read = cm.xbit(o.d) | cm.xbit(state.RSP), .write = cm.xbit(state.RSP), .flags_read = true },
        .push_m => memAddrUse(o).with(.{ .read = cm.xbit(state.RSP), .write = cm.xbit(state.RSP), .flags_read = true }),
        .pop_r => .{ .read = cm.xbit(state.RSP), .write = cm.xbit(state.RSP) | cm.xbit(o.d), .flags_read = true },
        .load_v => memAddrUse(o).with(.{
            .vwrite = cm.vbit(o.d),
            .vread = if ((o.sz & 0x40) != 0) cm.vbit(o.d) else 0,
            .flags_read = (o.sz & 0x0f) == 4 or (o.sz & 0x0f) == 8,
        }),
        .store_v => memAddrUse(o).with(.{ .vread = cm.vbit(o.d), .flags_read = (o.sz & 0x3f) == 4 or (o.sz & 0x3f) == 8 }),
        .alu_m => memAddrUse(o).with(.{
            .read = cm.gprCodeBit(o.d & 31),
            .write = if (o.d >> 5 == 7) 0 else cm.gprCodeBit(o.d & 31),
            // A fault must expose the flags preceding the load, including
            // a preceding lazy producer even when this op overwrites them.
            .flags_read = true,
            .flags_write = true,
        }),
        .alu_mem => memAddrUse(o).with(.{
            .read = if (o.aux & 0x80 != 0) 0 else cm.gprCodeBit(o.d & 31),
            .flags_read = true,
            .flags_write = true,
        }),
        .unary_m => memAddrUse(o).with(.{ .flags_read = true, .flags_write = true }),
        .imul_m => memAddrUse(o).with(.{ .read = if (o.aux & 0x80 != 0) 0 else cm.xbit(o.d), .write = cm.xbit(o.d), .flags_read = true, .flags_write = true }),
        .mul_m => memAddrUse(o).with(.{ .read = cm.xbit(state.RAX), .write = cm.xbit(state.RAX) | cm.xbit(state.RDX), .flags_read = true, .flags_write = true }),
        .atomic => atomicUse(o),
        .cmov_m => memAddrUse(o).with(.{ .read = cm.xbit(o.d & 15), .write = cm.xbit(o.d & 15), .flags_read = true }),
        .setcc_m => memAddrUse(o).with(.{ .flags_read = true }),
        .bscan_m => memAddrUse(o).with(.{ .read = cm.xbit(o.d & 15), .write = cm.xbit(o.d & 15), .flags_read = true, .flags_write = true }),
        .mulx_m => memAddrUse(o).with(.{ .read = cm.xbit(state.RDX), .write = cm.xbit(o.d & 15) | cm.xbit(o.d >> 4), .flags_read = true }),
        .bit_m => blk: {
            // the bit_r form's registers, its r/m source aside (the access reads RFLAGS.AC)
            var u = jit.alu.usage(ops.bitMemOp(o));
            u.read &= ~cm.xbit(0);
            const op = ops.bitMemOp(o);
            if (ops.bitHasS1(@enumFromInt(op.aux))) u.read |= cm.xbit(op.e >> 4);
            u.flags_read = true;
            break :blk memAddrUse(o).with(u);
        },
        else => unreachable,
    };
}

pub fn beginMember(e: *Emit, o: []const Op) void {
    _ = o;
    e.x.mem.planned = false;
    e.x.mem.n_pre = 0;
    e.x.mem.n_iv = 0;
}

pub fn sync(e: *Emit) void {
    _ = e;
}

const memorySegment = ops.memSegment;

// `run` enters compiled code only while state.Priv.easy_seg is set, and
// opexec.jitGeneric stops after an op that clears it: EFLAGS.AC is clear,
// and in compatibility mode DS and SS are flat (base 0, limit 4 GiB, present
// writable expand-up data) and CS's limit is 4 GiB (every 32-bit target is
// then within it, state.validBranchTarget). So neither accesses nor branches
// test those here. A flat access needs no limit check either: one past 4 GiB
// straddles a page, which the TLB check hands back.

/// Pushes 1 (i64) if segment `slot` is flat writable data, else 0.
pub fn flatTest(e: *Emit, slot: u8) void {
    segmentField(e, "seg_attr", slot);
    e.k64(0x8e00);
    e.op(W.i64_and);
    e.k64(0x8200);
    e.op(W.i64_xor);
    segmentField(e, "seg_base", slot);
    e.op(W.i64_or);
    segmentField(e, "seg_limit", slot);
    e.k64(0xffff_ffff);
    e.op(W.i64_xor);
    e.op(W.i64_or);
    e.op(W.i64_eqz);
    e.op(W.i64_ext_u);
}

fn segmentField(e: *Emit, comptime field: []const u8, slot: u8) void {
    cm.xAddr(e);
    e.mem(W.i64_load32_u, 2, @offsetOf(state.Regs, field) + @as(u64, slot) * 4);
}

// Keep ordinary accesses compiled. Only an actual protection violation returns
// to the decoded executor, which constructs the precise architectural fault.
pub fn segmentCheck(e: *Emit, at: At, segment: u8, size: u64, writing: bool) void {
    if (!e.x.is_compat or segment == 0 or segment == 3 or segment == 4) return;
    const attr = cm.l_mem + 1;
    const offset = cm.l_mem + 2;
    const limit = cm.l_mem + 3;
    segmentField(e, "seg_attr", segment - 1);
    e.set(attr);
    e.get(cm.l_va);
    if (segment <= 4) segmentField(e, "seg_base", segment - 1) else {
        cm.xAddr(e);
        e.mem(W.i64_load, 3, if (segment == 5) @offsetOf(state.Regs, "fs_base") else @offsetOf(state.Regs, "gs_base"));
    }
    e.op(W.i64_sub);
    e.k64(0xffff_ffff);
    e.op(W.i64_and);
    e.set(offset);
    segmentField(e, "seg_limit", segment - 1);
    e.set(limit);
    // FS and GS (TLS): recheck the live cache on every access. A flat
    // descriptor with a nonzero base still uses the wrapped
    // segment-relative offset above.
    e.get(attr);
    e.k64(0x00cf_f300);
    e.op(W.i64_eq);
    e.get(limit);
    e.k64(0xffff_ffff);
    e.op(W.i64_eq);
    e.op(W.i32_and);
    e.open(W.@"if", W.i32_t);
    e.get(offset);
    e.k64(0x1_0000_0000 - size);
    e.op(W.i64_le_u);
    e.op(W.@"else");
    e.get(attr);
    e.k64(0x8000);
    e.op(W.i64_and);
    e.k64(0);
    e.op(W.i64_ne);
    e.get(attr);
    e.k64(0xa00);
    e.op(W.i64_and);
    e.k64(if (writing) 0x200 else 0x800);
    e.op(if (writing) W.i64_eq else W.i64_ne);
    e.op(W.i32_and);
    // Expand-down data descriptors require offset > limit. Ordinary segments
    // only require the final byte to remain within their limit.
    e.get(offset);
    e.get(limit);
    e.op(W.i64_gt_u);
    e.k32(1);
    e.get(attr);
    e.k64(0xc00);
    e.op(W.i64_and);
    e.k64(0x400);
    e.op(W.i64_eq);
    e.op(W.select);
    e.op(W.i32_and);
    e.get(offset);
    e.k64(size - 1);
    e.op(W.i64_add);
    e.k64(0xffff_ffff);
    e.k64(0xffff);
    e.get(attr);
    e.k64(0x400000);
    e.op(W.i64_and);
    e.k64(0);
    e.op(W.i64_ne);
    e.op(W.select);
    e.get(limit);
    e.get(attr);
    e.k64(0xc00);
    e.op(W.i64_and);
    e.k64(0x400);
    e.op(W.i64_eq);
    e.op(W.select);
    e.op(W.i64_le_u);
    e.op(W.i32_and);
    e.close();
    e.op(W.i32_eqz);
    e.open(W.@"if", W.void_t);
    e.handBack(at.k, at.pc);
    e.close();
}

pub fn emitStackVa(e: *Emit, delta: i64) void {
    // Compatibility mode: SS is flat (state.Priv.easy_seg).
    stackPlus(e, delta);
    e.set(cm.l_va);
}

pub fn advanceStack(e: *Emit, delta: i64) void {
    stackPlus(e, delta);
    e.set(cm.localGpr(state.RSP));
}

/// RSP + delta (modulo 4 GiB in compatibility mode).
fn stackPlus(e: *Emit, delta: i64) void {
    e.get(cm.localGpr(state.RSP));
    if (e.x.is_compat) {
        e.op(W.i32_wrap);
        if (delta != 0) {
            e.k32(@truncate(delta));
            e.op(W.i32_add);
        }
        e.op(W.i64_ext_u);
    } else if (delta != 0) {
        e.k64(@bitCast(delta));
        e.op(W.i64_add);
    }
}

/// The low 32 bits of the effective address (no segment base), as i32.
fn emitVa32(e: *Emit, o: Op) void {
    const base_code: u8 = o.e & 0x1f;
    const scale: u5 = @truncate((o.e >> 5) & 3);
    var has_term = false;
    if (base_code < 16) {
        e.get(cm.localGpr(base_code));
        e.op(W.i32_wrap);
        has_term = true;
    }
    if (ops.memIndex(o)) |idx_code| {
        e.get(cm.localGpr(idx_code));
        e.op(W.i32_wrap);
        if (scale != 0) {
            e.k32(scale);
            e.op(W.i32_shl);
        }
        if (has_term) e.op(W.i32_add);
        has_term = true;
    }
    const disp: i32 = @bitCast(@as(u32, @truncate(o.imm)));
    if (disp != 0 or !has_term) {
        e.k32(disp);
        if (has_term) e.op(W.i32_add);
    }
}

pub fn emitVaRaw(e: *Emit, o: Op, dest_local: u32) void {
    if (e.x.is_compat and o.aux & (ops.mem_fs | ops.mem_gs) == 0) {
        // DS and SS are flat (state.Priv.easy_seg).
        emitVa32(e, o);
        e.op(W.i64_ext_u);
        return e.set(dest_local);
    }
    const base_code: u8 = o.e & 0x1f;
    const scale: u6 = @truncate((o.e >> 5) & 3);
    const addr32 = (o.e & 0x80) != 0;
    const fs_seg = (o.aux & ops.mem_fs) != 0;
    const gs_seg = (o.aux & ops.mem_gs) != 0;

    var has_term = false;
    if (base_code < 16) {
        e.get(cm.localGpr(base_code));
        if (addr32) {
            e.k64(0xffff_ffff);
            e.op(W.i64_and);
        }
        has_term = true;
    }
    if (ops.memIndex(o)) |idx_code| {
        e.get(cm.localGpr(idx_code));
        if (addr32) {
            e.k64(0xffff_ffff);
            e.op(W.i64_and);
        }
        if (scale != 0) {
            e.k64(scale);
            e.op(W.i64_shl);
        }
        if (has_term) e.op(W.i64_add);
        has_term = true;
    }
    if (o.imm != 0 or !has_term) {
        e.k64(o.imm);
        if (has_term) e.op(W.i64_add);
        has_term = true;
    }
    if (addr32) {
        e.k64(0xffff_ffff);
        e.op(W.i64_and);
    }
    if (fs_seg) {
        e.get(cm.l_fsbase);
        e.op(W.i64_add);
    } else if (gs_seg) {
        cm.xAddr(e);
        e.mem(W.i64_load, 3, @offsetOf(state.Regs, "gs_base"));
        e.op(W.i64_add);
    }
    if (e.x.is_compat) {
        // DS and SS are flat (state.Priv.easy_seg).
        e.k64(0xffff_ffff);
        e.op(W.i64_and);
    }
    e.set(dest_local);
}

/// INC (kind 0), DEC (1), NOT (2) or NEG (3) of the sz-bit value in local
/// `value`, in place, with the flags of the register forms (`rhs` scratch).
pub fn unaryLocal(e: *Emit, kind: u2, sz: u8, value: u32, rhs: u32) void {
    switch (kind) {
        0, 1 => {
            jit.alu.keepCf(e);
            jit.alu.emitAluValue(e, if (kind == 0) 0 else 5, sz, value, 1, rhs);
            jit.alu.keptCf(e);
        },
        2 => {
            e.get(value);
            e.k64(if (sz == 64) std.math.maxInt(u64) else (@as(u64, 1) << @intCast(sz)) - 1);
            e.op(W.i64_xor);
            e.set(value);
        },
        3 => {
            e.get(value);
            e.set(rhs);
            e.k64(0);
            e.set(value);
            jit.alu.emitAluValue(e, 5, sz, value, null, rhs);
        },
    }
}

pub fn emit(e: *Emit, o: Op, at: At) void {
    switch (o.h) {
        .lea_m => {
            var lea_o = o;
            lea_o.aux &= ~(ops.mem_fs | ops.mem_gs);
            if (o.sz == 32) {
                emitVa32(e, lea_o);
                e.op(W.i64_ext_u);
                e.set(cm.localGpr(o.d));
                return;
            }
            emitVaRaw(e, lea_o, lt0);
            e.get(lt0);
            cm.setGprSized(e, o.d, o.sz);
        },
        .load_u, .load_s => {
            const wlog: u2 = @truncate(o.aux >> 6);
            const size_bytes: u64 = @as(u64, 1) << wlog;
            const off = access(e, o, at, memorySegment(o), size_bytes, false, 0);
            if (o.h == .load_u) {
                switch (wlog) {
                    0 => e.mem(W.i64_load8_u, 0, off),
                    1 => e.mem(W.i64_load16_u, 0, off),
                    2 => e.mem(W.i64_load32_u, 0, off),
                    3 => e.mem(W.i64_load, 0, off),
                }
            } else if (o.sz == 32 and wlog < 2) {
                e.mem(if (wlog == 0) i32_load8_s else i32_load16_s, 0, off);
                e.op(W.i64_ext_u);
                e.set(cm.localGpr(o.d));
                return;
            } else {
                switch (wlog) {
                    0 => e.mem(W.i64_load8_s, 0, off),
                    1 => e.mem(W.i64_load16_s, 0, off),
                    2 => e.mem(W.i64_load32_s, 0, off),
                    3 => e.mem(W.i64_load, 0, off),
                }
            }
            // A zero-extending load already clears the upper half of a
            // 32-bit destination.
            if (o.h == .load_u and o.sz == 32 and wlog < 3) e.set(cm.localGpr(o.d)) else cm.setGprSized(e, o.d, o.sz);
        },
        .alu_m => {
            const size: u64 = o.sz >> 3;
            loadScalar(e, o, at, size);
            e.set(lt0);
            jit.alu.emitAluCore(e, @truncate(o.d >> 5), o.sz, o.d & 31, null, lt0);
        },
        .alu_mem => {
            const size: u64 = o.sz >> 3;
            const kind: u3 = @truncate(o.d >> 5);
            const test_only = o.aux & 0x40 != 0;
            const write = !test_only and kind != 7;
            const address = ops.aluMemAddress(o, jit.branch.stripKey(at.pc) +% o.len, e.x.is_compat);
            const value = cm.l_u;
            const pointer = cm.l_u + 1;
            const rhs = cm.l_u + 2;
            // One check for the read and the write: any failure hands the
            // op back before it changes anything, and the reference executor
            // orders the faults. A write TLB entry implies a readable page.
            const off = access(e, address, at, memorySegment(o), size, write, 0);
            if (e.mem32) e.op(W.i64_ext_u);
            e.tee(pointer);
            e.addr();
            e.mem(loadOp(size), 0, off);
            e.set(value);
            const immediate: ?u64 = if (o.aux & 0x80 != 0) ops.memoryImmediate(o) else null;
            if (immediate == null) {
                cm.getGprCode(e, o.d & 31);
                e.set(rhs);
            }
            jit.alu.emitAluValue(e, kind, o.sz, value, immediate, rhs);
            if (write) {
                e.get(pointer);
                e.addr();
                e.get(value);
                e.mem(storeOp(size), 0, off);
            }
        },
        .unary_m => {
            const size: u64 = o.sz >> 3;
            const value = cm.l_u;
            const pointer = cm.l_u + 1;
            const rhs = cm.l_u + 2;
            // As alu_mem: one check, then the flags and the store.
            const off = access(e, o, at, memorySegment(o), size, true, 0);
            if (e.mem32) e.op(W.i64_ext_u);
            e.tee(pointer);
            e.addr();
            e.mem(loadOp(size), 0, off);
            e.set(value);
            unaryLocal(e, @truncate(o.d), o.sz, value, rhs);
            e.get(pointer);
            e.addr();
            e.get(value);
            e.mem(storeOp(size), 0, off);
        },
        .atomic => emitAtomic(e, o, at),
        .mul_m => {
            const b = cm.l_u + 3;
            loadScalar(e, o, at, o.sz >> 3);
            e.set(b);
            jit.alu.emitMulAcc(e, o.d != 0, o.sz, b);
        },
        .bscan_m => {
            const b = cm.l_u + 3;
            loadScalar(e, o, at, o.sz >> 3);
            e.set(b);
            jit.alu.emitBitScan(e, o.d, b, o.sz);
        },
        .bit_m => {
            const b = cm.l_u + 3;
            loadScalar(e, ops.immediateMemAddress(o, jit.branch.stripKey(at.pc) +% o.len, e.x.is_compat), at, o.sz >> 3);
            e.set(b);
            jit.alu.emitBitSrc(e, ops.bitMemOp(o), b);
        },
        .mulx_m => {
            const b = cm.l_u + 3;
            loadScalar(e, o, at, o.sz >> 3);
            e.set(b);
            jit.alu.emitMulx(e, o.d & 15, o.d >> 4, b, o.sz);
        },
        .cmov_m => {
            // The load first: it faults whatever the condition.
            loadScalar(e, o, at, o.sz >> 3);
            cm.getGprCode(e, o.d & 15);
            jit.alu.cond(e, @truncate(o.d >> 4));
            e.op(W.select);
            cm.setGprSized(e, o.d & 15, o.sz);
        },
        .setcc_m => {
            const off = access(e, o, at, memorySegment(o), 1, true, 0);
            jit.alu.cond(e, @truncate(o.d));
            e.op(W.i64_ext_u);
            e.mem(storeOp(1), 0, off);
        },
        .imul_m => {
            const b = cm.l_u + 3;
            if (o.aux & 0x80 != 0) {
                const address = ops.immediateMemAddress(o, jit.branch.stripKey(at.pc) +% o.len, e.x.is_compat);
                loadScalar(e, address, at, o.sz >> 3);
                e.set(b);
                jit.alu.emitImulLocal(e, o.d, b, ops.memoryImmediate(o), b, o.sz);
            } else {
                loadScalar(e, o, at, o.sz >> 3);
                e.set(b);
                jit.alu.emitImulFrom(e, o.d, o.d, null, b, o.sz);
            }
        },
        .store_r => {
            const wlog: u2 = @truncate(o.aux >> 6);
            const size_bytes: u64 = @as(u64, 1) << wlog;
            const off = access(e, o, at, memorySegment(o), size_bytes, true, 0);
            cm.getGprCode(e, o.d);
            e.mem(storeOp(size_bytes), 0, off);
        },
        .store_i => {
            const size: u64 = o.sz >> 3;
            const address = ops.immediateMemAddress(o, jit.branch.stripKey(at.pc) +% o.len, e.x.is_compat);
            const off = access(e, address, at, memorySegment(address), size, true, 0);
            e.k64(ops.memoryImmediate(o));
            e.mem(storeOp(size), 0, off);
        },
        .push_r => {
            const step: u64 = o.sz >> 3;
            const off = accessAt(e, null, -@as(i64, @intCast(step)), at, 3, step, true, 0);
            e.get(cm.localGpr(o.d));
            e.mem(storeOp(step), 0, off);
            advanceStack(e, -@as(i64, @intCast(step)));
        },
        .push_m => {
            // The operand's checks and load, then the push's: either
            // failure hands back before anything changed.
            const step: u64 = o.sz >> 3;
            loadScalar(e, o, at, step);
            e.set(lt0);
            const off = accessAt(e, null, -@as(i64, @intCast(step)), at, 3, step, true, 0);
            e.get(lt0);
            e.mem(storeOp(step), 0, off);
            advanceStack(e, -@as(i64, @intCast(step)));
        },
        .pop_r => {
            const step: u64 = o.sz >> 3;
            const off = accessAt(e, null, 0, at, 3, step, false, 0);
            e.mem(loadOp(step), 0, off);
            e.set(lt0);
            advanceStack(e, @intCast(step));
            e.get(lt0);
            cm.setGprSized(e, o.d, o.sz);
        },
        .load_v => {
            const is_vex = (o.sz & 0x80) != 0;
            const is_256 = (o.sz & 0x3f) == 32;
            const aligned = (o.aux & 0x80) != 0;
            const nsc: u64 = o.sz & 0x0f;
            if (nsc == 4 or nsc == 8) {
                // movss / movsd load: lane 0 from memory, the rest of the xmm register zero
                const off = access(e, o, at, memorySegment(o), nsc, false, 0);
                if (e.mem32) e.op(W.i64_ext_u);
                e.set(lt0);
                if ((o.sz & 0x40) != 0) {
                    // addss xmm, m32 and the like (legacy forms only)
                    e.get(lt0);
                    e.addr();
                    if (nsc == 8) {
                        e.mem(W.i64_load, 0, off);
                        e.set(vec.fp_lb64);
                    } else {
                        e.mem(W.i32_load, 0, off);
                        e.set(vec.fp_lb32);
                    }
                    vec.fpArith(e, at, @truncate(o.aux >> 6), nsc == 8, o.d, o.d, false);
                    return;
                }
                cm.k128(e, 0, 0);
                e.get(lt0);
                e.addr();
                if (nsc == 4) {
                    e.mem(W.i32_load, 0, off);
                    e.vlane(cm.S.i32x4_replace_lane, 0);
                } else {
                    e.mem(W.i64_load, 0, off);
                    e.vlane(cm.S.i64x2_replace_lane, 0);
                }
                e.set(cm.vloLoc(o.d));
                if (is_vex) {
                    cm.k128(e, 0, 0);
                    e.set(cm.vhiLoc(o.d));
                }
                return;
            }
            const nbytes: u64 = if (is_256) 32 else 16;
            const atomic16 = v16_atomic and aligned and !is_256;
            if (atomic16 and !v16_inline) return e.handBack(at.k, at.pc);
            const off = access(e, o, at, memorySegment(o), nbytes, false, if (aligned) nbytes - 1 else 0);
            if (e.mem32) e.op(W.i64_ext_u);
            e.set(lt0);
            if (atomic16) {
                load16Atomic(e, at, off);
                e.set(cm.vloLoc(o.d));
            } else {
                e.get(lt0);
                e.addr();
                e.vop(cm.S.v128_load);
                e.uleb(0);
                e.uleb(off);
                e.set(cm.vloLoc(o.d));
            }
            if (is_256) {
                e.get(lt0);
                e.addr();
                e.vop(cm.S.v128_load);
                e.uleb(0);
                e.uleb(off + 16);
                e.set(cm.vhiLoc(o.d));
            } else if (is_vex) {
                cm.k128(e, 0, 0);
                e.set(cm.vhiLoc(o.d));
            }
        },
        .store_v => {
            const is_256 = (o.sz & 0x3f) == 32;
            const aligned = (o.aux & 0x80) != 0;
            const nsc: u64 = o.sz & 0x3f;
            if (nsc == 4 or nsc == 8) {
                // movss / movsd store: lane 0 only
                const off = access(e, o, at, memorySegment(o), nsc, true, 0);
                e.get(cm.vloLoc(o.d));
                if (nsc == 4) {
                    e.vlane(cm.S.i32x4_extract_lane, 0);
                    e.mem(W.i32_store, 0, off);
                } else {
                    // sz bit 6: the second qword (MOVHPS, MOVHPD)
                    e.vlane(cm.S.i64x2_extract_lane, @intFromBool((o.sz & 0x40) != 0));
                    e.mem(W.i64_store, 0, off);
                }
                return;
            }
            const nbytes: u64 = if (is_256) 32 else 16;
            const atomic16 = v16_atomic and aligned and !is_256;
            if (atomic16 and !v16_inline) return e.handBack(at.k, at.pc);
            const off = access(e, o, at, memorySegment(o), nbytes, true, if (aligned) nbytes - 1 else 0);
            if (e.mem32) e.op(W.i64_ext_u);
            e.set(lt0);
            if (atomic16) return store16Atomic(e, at, off, o.d);
            e.get(lt0);
            e.addr();
            // sz bit 6: the high 16 bytes (VEXTRACTF128 m128)
            e.get(if ((o.sz & 0x40) != 0) cm.vhiLoc(o.d) else cm.vloLoc(o.d));
            e.vop(cm.S.v128_store);
            e.uleb(0);
            e.uleb(off);
            if (is_256) {
                e.get(lt0);
                e.addr();
                e.get(cm.vhiLoc(o.d));
                e.vop(cm.S.v128_store);
                e.uleb(0);
                e.uleb(off + 16);
            }
        },
        else => unreachable,
    }
}

// ---- 16-byte atomicity (SMP) ------------------------------------------------
//
// With -Dkwemu-atomics the aligned 16-byte accesses of MOVAPS, MOVAPD,
// MOVDQA and their VEX.128 forms (load_v/store_v with the aligned bit, 16
// bytes) are atomic against each other and CMPXCHG16B, as in the reference
// executor and the decoded tier (state.zig readMem128Atomic,
// writeMem128Atomic: one seqlock per stripe of host addresses). A load reads
// both halves with i64 atomics between two reads of its stripe's sequence;
// a store takes the stripe with a compare-and-swap, stores both halves and
// releases it. Where another CPU holds the stripe (or a load saw it move),
// the op is handed back before it changed anything, and the decoded tier
// waits for that CPU. One CPU (no atomics) keeps plain v128 accesses.
// Compiled code needs the stripes' address (`pub` in state.zig); without
// it these accesses hand back on SMP builds.

const v16_atomic = state.smp;
pub const v16_inline = !state.smp or @hasDecl(state, "stripes16");

/// Whether op `o` is an aligned 16-byte vector move that takes a stripe.
pub fn isV16Atomic(o: Op) bool {
    if (!v16_atomic or (o.h != .load_v and o.h != .store_v)) return false;
    const nsc: u8 = o.sz & (if (o.h == .load_v) @as(u8, 0x0f) else 0x3f);
    return (o.aux & 0x80) != 0 and (o.sz & 0x3f) == 16 and nsc != 4 and nsc != 8;
}

fn stripesAddr() u64 {
    if (!@hasDecl(state, "stripes16")) unreachable;
    comptime {
        std.debug.assert(@typeInfo(@TypeOf(state.stripes16)).array.len == 64);
        std.debug.assert(@sizeOf(@typeInfo(@TypeOf(state.stripes16)).array.child) == 64);
        std.debug.assert(@offsetOf(@typeInfo(@TypeOf(state.stripes16)).array.child, "seq") == 0);
    }
    return @intFromPtr(&state.stripes16);
}

/// The address of the stripe sequence of the 16 bytes at host lt0 + off
/// (state.zig stripe16: (host >> 4) & 63, 64 bytes each) into l_u.
fn stripeOf(e: *Emit, off: u64) void {
    e.k64(stripesAddr());
    e.get(lt0);
    if (off != 0) {
        e.k64(off);
        e.op(W.i64_add);
    }
    e.k64(4);
    e.op(W.i64_shr_u);
    e.k64(63);
    e.op(W.i64_and);
    e.k64(6);
    e.op(W.i64_shl);
    e.op(W.i64_add);
    e.set(cm.l_u);
}

/// The stripe's sequence (i32.atomic.load), zero-extended.
fn stripeSeq(e: *Emit) void {
    e.get(cm.l_u);
    e.addr();
    atom(e, 0x10, 2, 0); // i32.atomic.load
    e.op(W.i64_ext_u);
}

/// Pushes the v128 at host lt0 + off, read atomically.
fn load16Atomic(e: *Emit, at: At, off: u64) void {
    stripeOf(e, off);
    stripeSeq(e);
    e.tee(cm.l_u + 1);
    e.k64(1);
    e.op(W.i64_and);
    e.op(W.i32_wrap);
    e.open(W.@"if", W.void_t);
    e.handBack(at.k, at.pc);
    e.close();
    e.get(lt0);
    e.addr();
    atom(e, at_load[3], 3, off);
    e.vop(cm.S.i64x2_splat);
    e.get(lt0);
    e.addr();
    atom(e, at_load[3], 3, off + 8);
    e.vlane(cm.S.i64x2_replace_lane, 1);
    e.set(cm.l_q);
    stripeSeq(e);
    e.get(cm.l_u + 1);
    e.op(W.i64_ne);
    e.open(W.@"if", W.void_t);
    e.handBack(at.k, at.pc);
    e.close();
    e.get(cm.l_q);
}

/// Stores vector register n's low 128 bits at host lt0 + off, holding its
/// stripe.
fn store16Atomic(e: *Emit, at: At, off: u64, n: u8) void {
    stripeOf(e, off);
    stripeSeq(e);
    e.tee(cm.l_u + 1);
    e.k64(1);
    e.op(W.i64_and);
    e.op(W.i32_wrap);
    e.open(W.@"if", W.void_t);
    e.handBack(at.k, at.pc);
    e.close();
    // Take it: seq -> seq + 1, unless another CPU came first.
    e.get(cm.l_u);
    e.addr();
    e.get(cm.l_u + 1);
    e.op(W.i32_wrap);
    e.get(cm.l_u + 1);
    e.op(W.i32_wrap);
    e.k32(1);
    e.op(W.i32_add);
    atom(e, 0x48, 2, 0); // i32.atomic.rmw.cmpxchg
    e.get(cm.l_u + 1);
    e.op(W.i32_wrap);
    e.op(W.i32_ne);
    e.open(W.@"if", W.void_t);
    e.handBack(at.k, at.pc);
    e.close();
    for (0..2) |lane| {
        e.get(lt0);
        e.addr();
        e.get(cm.vloLoc(n));
        e.vlane(cm.S.i64x2_extract_lane, @intCast(lane));
        atom(e, 0x18, 3, off + 8 * lane); // i64.atomic.store
    }
    e.get(cm.l_u);
    e.addr();
    e.get(cm.l_u + 1);
    e.op(W.i32_wrap);
    e.k32(2);
    e.op(W.i32_add);
    atom(e, 0x17, 2, 0); // i32.atomic.store
}

// ---- atomic ops (ops.zig atomicOp) ------------------------------------------
//
// One write check over the operand first (a write TLB entry implies a
// readable page, and a page of decoded code misses it): any failure hands
// the op back before it changes anything, and the reference executor
// raises what it raises (a write fault, also for a CMPXCHG whose compare
// fails, which writes the old value back, as on hardware). Past the check
// the op cannot fault.
//
// Atomicity: one CPU needs none (a module never stops inside an op), so
// the accesses are plain loads and stores, as the reference executor's
// own UP path. With -Dkwemu-atomics (`state.smp`) a locked form runs as
// the reference executor's (alu.zig atomicRmwVa, ctrl.zig execXchgRm,
// execXadd, execCmpxchg): under its pair lock (ctrl.zig pair_lock, which
// every locked x86 RMW takes, so that an unaligned one, done in software,
// cannot overwrite an overlapping aligned one), as one seq_cst wasm atomic
// (NEG: a compare-and-swap loop). A misaligned operand hands back (wasm
// atomics require the natural alignment). An unlocked XADD or CMPXCHG
// stays plain, as in the reference executor.

/// Whether compiled code runs atomic ops inline: SMP builds need the pair
/// lock's address (`pub` in ctrl.zig); without it no atomic op is made
/// (ops.atomic_ops) and these stay generic ops.
pub const atomic_inline = !state.smp or @hasDecl(ctrl, "pair_lock");
comptime {
    std.debug.assert(!ops.atomic_ops or atomic_inline);
}

fn atomicUse(o: Op) Use {
    const reg = cm.gprCodeBit(o.d & 31);
    const fl: Use = .{ .flags_read = true, .flags_write = true };
    return memAddrUse(o).with(switch (ops.atomicForm(o)) {
        .alu_reg => fl.with(.{ .read = reg }),
        .alu_imm, .unary => fl,
        .exchange => switch ((o.d >> 5) & 3) {
            // A fault must expose the flags preceding the op (as store_r).
            0 => .{ .read = reg, .write = reg, .flags_read = true },
            1 => fl.with(.{ .read = reg, .write = reg }),
            else => fl.with(.{ .read = reg | cm.xbit(state.RAX), .write = cm.xbit(state.RAX) }),
        },
    });
}

/// Wasm atomic opcodes (0xfe prefix) by log2 of the size, i64 forms.
const at_load = [4]u8{ 0x14, 0x15, 0x16, 0x11 };
const at_add = [4]u8{ 0x22, 0x23, 0x24, 0x1f };
const at_sub = [4]u8{ 0x29, 0x2a, 0x2b, 0x26 };
const at_and = [4]u8{ 0x30, 0x31, 0x32, 0x2d };
const at_or = [4]u8{ 0x37, 0x38, 0x39, 0x34 };
const at_xor = [4]u8{ 0x3e, 0x3f, 0x40, 0x3b };
const at_xchg = [4]u8{ 0x45, 0x46, 0x47, 0x42 };
const at_cmpxchg = [4]u8{ 0x4c, 0x4d, 0x4e, 0x49 };

fn atom(e: *Emit, code: u8, lg: u2, off: u64) void {
    e.ops(&.{ 0xfe, code });
    e.uleb(lg); // atomics take exactly the natural alignment
    e.uleb(off);
}

fn pairLockAddr() u64 {
    return if (@hasDecl(ctrl, "pair_lock")) @intFromPtr(&ctrl.pair_lock) else unreachable;
}

/// Spin until this CPU holds the pair lock (ctrl.zig lockPair).
fn pairLock(e: *Emit) void {
    e.open(W.loop, W.void_t);
    e.k64(pairLockAddr());
    e.addr();
    e.k32(0);
    e.k32(1);
    atom(e, 0x48, 2, 0); // i32.atomic.rmw.cmpxchg
    e.op(W.br_if);
    e.uleb(0);
    e.close();
}

fn pairUnlock(e: *Emit) void {
    e.k64(pairLockAddr());
    e.addr();
    e.k32(0);
    atom(e, 0x17, 2, 0); // i32.atomic.store
}

fn widthMask(sz: u8) u64 {
    return if (sz == 64) std.math.maxInt(u64) else (@as(u64, 1) << @intCast(sz)) - 1;
}

fn emitAtomic(e: *Emit, o: Op, at: At) void {
    const size: u64 = o.sz >> 3;
    const lg: u2 = @intCast(std.math.log2_int(u64, size));
    const form = ops.atomicForm(o);
    const kind: u3 = @truncate(o.d >> 5);
    const reg = o.d & 31;
    const xk: u2 = @truncate(o.d >> 5);
    const locked = state.smp and (form != .exchange or o.d & 0x80 != 0);
    var a = o;
    a.aux &= 0x3f;
    if (form == .alu_imm) a = ops.immediateMemAddress(a, jit.branch.stripKey(at.pc) +% o.len, e.x.is_compat);
    const immediate: ?u64 = if (form == .alu_imm) ops.memoryImmediate(o) & widthMask(o.sz) else null;
    const value = cm.l_u;
    const pointer = cm.l_u + 1;
    const rhs = cm.l_u + 2;
    const old = cm.l_u + 3;
    const off = access(e, a, at, memorySegment(a), size, true, if (locked) size - 1 else 0);
    if (e.mem32) e.op(W.i64_ext_u);
    e.set(pointer);
    if (form == .alu_reg or form == .exchange) {
        cm.getGprCode(e, reg);
        if (o.sz < 64) {
            e.k64(widthMask(o.sz));
            e.op(W.i64_and);
        }
        e.set(rhs);
    }
    if (form == .exchange and xk == 2) {
        // CMPXCHG compares the accumulator (AL, AX, EAX, RAX).
        e.get(cm.localGpr(state.RAX));
        if (o.sz < 64) {
            e.k64(widthMask(o.sz));
            e.op(W.i64_and);
        }
        e.set(value);
    }
    if (!locked) {
        e.get(pointer);
        e.addr();
        e.mem(loadOp(size), 0, off);
        e.set(old);
        switch (form) {
            .alu_reg, .alu_imm => {
                e.get(old);
                e.set(value);
                jit.alu.emitAluValue(e, kind, o.sz, value, immediate, rhs);
                atomicStore(e, pointer, value, size, off);
            },
            .unary => unaryValue(e, kind, o.sz, old, value, rhs, pointer, size, off),
            .exchange => switch (xk) {
                0 => {
                    atomicStore(e, pointer, rhs, size, off);
                    e.get(old);
                    cm.setGprSized(e, reg, o.sz);
                },
                1 => {
                    e.get(old);
                    e.set(value);
                    jit.alu.emitAluValue(e, 0, o.sz, value, null, rhs);
                    atomicStore(e, pointer, value, size, off);
                    e.get(old);
                    cm.setGprSized(e, reg, o.sz);
                },
                else => {
                    jit.alu.emitAluValue(e, 7, o.sz, value, null, old);
                    e.get(value);
                    e.get(old);
                    e.op(W.i64_eq);
                    e.open(W.@"if", W.void_t);
                    atomicStore(e, pointer, rhs, size, off);
                    e.op(W.@"else");
                    e.get(old);
                    cm.setGprSized(e, 0, o.sz);
                    e.close();
                },
            },
        }
        return;
    }
    pairLock(e);
    switch (form) {
        .alu_reg, .alu_imm => {
            e.get(pointer);
            e.addr();
            if (immediate) |iv| e.k64(iv) else e.get(rhs);
            atom(e, switch (kind) {
                0 => at_add[lg],
                1 => at_or[lg],
                4 => at_and[lg],
                5 => at_sub[lg],
                else => at_xor[lg],
            }, lg, off);
            e.set(value);
            pairUnlock(e);
            jit.alu.emitAluValue(e, kind, o.sz, value, immediate, rhs);
        },
        .unary => switch (kind) {
            0, 1 => {
                e.get(pointer);
                e.addr();
                e.k64(1);
                atom(e, if (kind == 0) at_add[lg] else at_sub[lg], lg, off);
                e.set(value);
                pairUnlock(e);
                jit.alu.keepCf(e);
                jit.alu.emitAluValue(e, if (kind == 0) 0 else 5, o.sz, value, 1, rhs);
                jit.alu.keptCf(e);
            },
            2 => {
                e.get(pointer);
                e.addr();
                e.k64(widthMask(o.sz));
                atom(e, at_xor[lg], lg, off);
                e.op(W.drop);
                pairUnlock(e);
            },
            else => {
                // NEG: compare-and-swap 0 - old until no other store came between.
                e.get(pointer);
                e.addr();
                atom(e, at_load[lg], lg, off);
                e.set(old);
                e.open(W.loop, W.void_t);
                e.get(pointer);
                e.addr();
                e.get(old);
                e.k64(0);
                e.get(old);
                e.op(W.i64_sub);
                if (o.sz < 64) {
                    e.k64(widthMask(o.sz));
                    e.op(W.i64_and);
                }
                atom(e, at_cmpxchg[lg], lg, off);
                e.tee(value);
                e.get(old);
                e.op(W.i64_ne);
                e.open(W.@"if", W.void_t);
                e.get(value);
                e.set(old);
                e.op(W.br);
                e.uleb(1); // the loop
                e.close();
                e.close();
                pairUnlock(e);
                e.k64(0);
                e.set(value);
                jit.alu.emitAluValue(e, 5, o.sz, value, null, old);
            },
        },
        .exchange => switch (xk) {
            0 => {
                e.get(pointer);
                e.addr();
                e.get(rhs);
                atom(e, at_xchg[lg], lg, off);
                e.set(old);
                pairUnlock(e);
                e.get(old);
                cm.setGprSized(e, reg, o.sz);
            },
            1 => {
                e.get(pointer);
                e.addr();
                e.get(rhs);
                atom(e, at_add[lg], lg, off);
                e.tee(old);
                e.set(value);
                pairUnlock(e);
                jit.alu.emitAluValue(e, 0, o.sz, value, null, rhs);
                e.get(old);
                cm.setGprSized(e, reg, o.sz);
            },
            else => {
                e.get(pointer);
                e.addr();
                e.get(value);
                e.get(rhs);
                atom(e, at_cmpxchg[lg], lg, off);
                e.set(old);
                pairUnlock(e);
                jit.alu.emitAluValue(e, 7, o.sz, value, null, old);
                e.get(value);
                e.get(old);
                e.op(W.i64_ne);
                e.open(W.@"if", W.void_t);
                e.get(old);
                cm.setGprSized(e, 0, o.sz);
                e.close();
            },
        },
    }
}

fn atomicStore(e: *Emit, pointer: u32, v: u32, size: u64, off: u64) void {
    e.get(pointer);
    e.addr();
    e.get(v);
    e.mem(storeOp(size), 0, off);
}

/// INC, DEC, NOT, NEG of `old` (unary_m's), stored.
fn unaryValue(e: *Emit, kind: u3, sz: u8, old: u32, value: u32, rhs: u32, pointer: u32, size: u64, off: u64) void {
    switch (kind) {
        0, 1 => {
            e.get(old);
            e.set(value);
            jit.alu.keepCf(e);
            jit.alu.emitAluValue(e, if (kind == 0) 0 else 5, sz, value, 1, rhs);
            jit.alu.keptCf(e);
        },
        2 => {
            e.get(old);
            e.k64(widthMask(sz));
            e.op(W.i64_xor);
            e.set(value);
        },
        else => {
            e.get(old);
            e.set(rhs);
            e.k64(0);
            e.set(value);
            jit.alu.emitAluValue(e, 5, sz, value, null, rhs);
        },
    }
    atomicStore(e, pointer, value, size, off);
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

// ---- coalesced TLB checks (as src/a64/jit/mem.zig planMember) ------------
//
// Within a member, accesses whose addresses are one register's value at a
// known distance (a symbolic root plus an offset, tracked through MOV, LEA,
// ADD/SUB immediate and PUSH/POP) or one constant page form a cluster. Its
// first access (the head) checks the TLB once for the cluster's whole byte
// range and keeps the host address in an l_tlb local; the later ones (uses)
// add their distance to it. A head whose range misses (another page, a
// fault, a store into code) hands its op back before anything changed, as
// an access of its own would, and the decoded executor runs the rest.
// Nothing in a member changes the data TLB but a generic call (`barrier`):
// clusters do not span one (an epoch). FS/GS operands, indexed operands and
// 64-bit code with 32-bit addresses are not clustered. Compatibility mode
// tracks values modulo 2^32: a range that wraps past 4 GiB ends in a page
// the TLB never holds for it, so its head hands back.
//
// Loop-invariant ranges (a register no op of the loop writes, plus offsets
// within max_span_hoist bytes, or one constant page) are checked once per
// loop instead (l_hoist): a self-loop's before its `loop` (`loopPreheader`;
// ranges of accesses before its second side exit, writes before its first),
// and in a v1 region, the first time a member on a cycle reaches it in a
// run of the function or since the last barrier op or write of its register
// (`beginRegion`, a bit of l_g per slot). Nothing compiled changes the data TLB, the code
// marks or the segment and AC state while the function runs; an interrupt
// or another CPU's code publication stops it at the next poll, and the next
// run checks again.
//
// A shared range that crosses a page end misses on every pass, also when
// each access alone would hit. A block where that keeps happening is marked
// (`sharedCheck`, `jc.spanHandBack`) and its module compiled again: its
// checks then cover one access's bytes each (accesses within another's bytes
// still share it), it uses no region slot, and its preheader keeps only
// ranges of single accesses before the first side exit.

const max_plan_ops = 64;
const max_clusters = 16;
const max_span_seg: i64 = 512;
const max_span_xseg: i64 = 256;
const max_sym_off: i64 = 0x1000_0000;
const max_span_hoist: i64 = 128;
/// Region slots; the rest are left to self-loop members' preheaders.
const max_rg_hoist = cm.n_hoist - 2;

const Mode = enum(u3) { normal, head, use, hoist_use, rg_head, rg_use, iv_use };

const max_iv_terms = 3;

const Aff = struct {
    known: bool = false,
    n: u8 = 0,
    reg: [max_iv_terms]u8 = .{ 0, 0, 0 },
    sh: [max_iv_terms]u8 = .{ 0, 0, 0 },
    c: u64 = 0,
};

const IvGroup = struct {
    is_write: bool = false,
    /// A load of it would run on across a page end without the window
    /// (`splitLoad`, Cpu.jitWindowFill).
    vload: bool = false,
    /// It covers more than one offset, so it may cross a page end where no
    /// access does / too few accesses in a page make up for that.
    spread: bool = false,
    costly: bool = false,
    n: u8 = 0,
    reg: [max_iv_terms]u8 = .{ 0, 0, 0 },
    sh: [max_iv_terms]u8 = .{ 0, 0, 0 },
    c: u64 = 0,
    span: u16 = 0,
    stride: i64 = 0,
};

/// A loop-invariant range: register `base` (at the loop's or member's
/// start; 16: none, `off` is a page's address) plus `off`, `span` + 1
/// bytes, checked for writing if `write`.
const Hoist = struct {
    base: u8 = 16,
    off: i64 = 0,
    span: u16 = 0,
    write: bool = false,
    hits: u16 = 0,
};

const Plan = struct {
    mode: Mode = .normal,
    write: bool = false,
    slot: u8 = 0,
    cluster: u8 = 0,
    delta: u16 = 0,
};

const no_root: u16 = 0xffff;

/// A cluster head's range: register `base` (16: none) plus optional scaled
/// `index` (16: none) plus `off` (both 16: `off` is the constant address),
/// `span` + 1 bytes.
const Head = struct {
    base: u8 = 16,
    index: u8 = 16,
    scale: u2 = 0,
    off: i64 = 0,
    span: u16 = 0,
};

const SymKind = enum(u8) { reg_off, constant };

const Sym = struct {
    kind: SymKind = .reg_off,
    root: u16 = 0,
    off: i64 = 0,
    val: u64 = 0,
};

const Node = struct {
    eligible: bool = false,
    write: bool = false,
    is_const: bool = false,
    size: u8 = 0,
    seg: u8 = 0,
    epoch: u8 = 0,
    base: u8 = 16,
    index: u8 = 16,
    scale: u2 = 0,
    root: u16 = no_root,
    idx_root: u16 = no_root,
    /// The register term's offset from its symbolic root(s) before the op.
    base_off: i64 = 0,
    /// The access's offset from the symbolic root(s).
    eff_off: i64 = 0,
    const_addr: u64 = 0,
    cluster: u8 = 0xff,
};

const Cluster = struct {
    epoch: u8 = 0,
    seg: u8 = 0,
    write: bool = false,
    is_const: bool = false,
    scale: u2 = 0,
    root: u16 = no_root,
    idx_root: u16 = no_root,
    const_page: u64 = 0,
    min_off: i64 = 0,
    max_off: i64 = 0,
    first_k: u8 = 0,
    last_k: u8 = 0,
    count: u8 = 0,
    slot: u8 = 0xff,
};

const Tmp = struct {
    syms: [16]Sym,
    nodes: [max_plan_ops]Node,
    clusters: [max_clusters]Cluster,
    cands: [max_cands]Hoist,
};

const max_cands = 16;

/// What an op accesses: `base` (16: none) plus optional scaled `index`
/// (16: none) plus `disp` (both 16: constant address `addr`), `size` bytes,
/// a write or a read.
const Desc = struct {
    base: u8,
    index: u8 = 16,
    scale: u2 = 0,
    disp: i64,
    addr: u64 = 0,
    size: u8,
    write: bool,
};

fn inRange(x: i64) bool {
    return x >= -max_sym_off and x <= max_sym_off;
}

fn sext32(v: u64) i64 {
    return @as(i32, @bitCast(@as(u32, @truncate(v))));
}

/// The address of memory operand `a` as a Desc, if it can be clustered.
fn operandDesc(a: Op, compat: bool, size: u64, write: bool) ?Desc {
    if ((a.aux & ops.mem_gs) != 0) return null;
    const addr32 = (a.e & 0x80) != 0;
    if (addr32 and !compat) return null;
    var base: u8 = a.e & 0x1f;
    if ((a.aux & ops.mem_fs) != 0) {
        if (compat or base < 16 or ops.memIndex(a) != null) return null;
        return .{ .base = fs_base_reg, .disp = @bitCast(a.imm), .size = @intCast(size), .write = write };
    }
    if (base >= 16) base = 16;
    var index: u8 = if (ops.memIndex(a)) |idx| idx else 16;
    const scale: u2 = if (index < 16) @truncate((a.e >> 5) & 3) else 0;
    if (base == 16 and index < 16 and scale == 0) {
        base = index;
        index = 16;
    }
    if (base == 16 and index == 16) {
        const addr = if (compat) a.imm & 0xffff_ffff else a.imm;
        return .{ .base = 16, .disp = 0, .addr = addr, .size = @intCast(size), .write = write };
    }
    return .{
        .base = base,
        .index = index,
        .scale = scale,
        .disp = if (compat) sext32(a.imm) else @bitCast(a.imm),
        .size = @intCast(size),
        .write = write,
    };
}

fn descOf(o: Op, pc: u64, compat: bool) ?Desc {
    const next = jit.branch.stripKey(pc) +% o.len;
    return switch (o.h) {
        .load_u, .load_s => operandDesc(o, compat, @as(u64, 1) << @as(u2, @truncate(o.aux >> 6)), false),
        .store_r => operandDesc(o, compat, @as(u64, 1) << @as(u2, @truncate(o.aux >> 6)), true),
        .store_i => operandDesc(ops.immediateMemAddress(o, next, compat), compat, o.sz >> 3, true),
        .alu_m, .mul_m, .cmov_m, .mulx_m, .bscan_m => operandDesc(o, compat, o.sz >> 3, false),
        .bit_m => operandDesc(ops.immediateMemAddress(o, next, compat), compat, o.sz >> 3, false),
        .imul_m => operandDesc(if (o.aux & 0x80 != 0) ops.immediateMemAddress(o, next, compat) else o, compat, o.sz >> 3, false),
        .setcc_m => operandDesc(o, compat, 1, true),
        .alu_mem => blk: {
            const kind: u3 = @truncate(o.d >> 5);
            const write = o.aux & 0x40 == 0 and kind != 7;
            break :blk operandDesc(ops.aluMemAddress(o, next, compat), compat, o.sz >> 3, write);
        },
        .unary_m => operandDesc(o, compat, o.sz >> 3, true),
        .load_v, .store_v => blk: {
            const nsc: u64 = o.sz & (if (o.h == .load_v) @as(u8, 0x0f) else 0x3f);
            const n: u64 = if (nsc == 4 or nsc == 8) nsc else if ((o.sz & 0x3f) == 32) 32 else 16;
            break :blk operandDesc(o, compat, n, o.h == .store_v);
        },
        .vec_m => operandDesc(ops.vecMemAddress(o, next, compat), compat, ops.vecMemBytes(o), false),
        .fma => if ((o.aux & 0x80) != 0) operandDesc(ops.immediateMemAddress(o, next, compat), compat, ops.fmaBytes(o), false) else null,
        .mmx => if (ops.mmxIsMem(o)) operandDesc(o, compat, ops.mmxMemBytes(o), ops.mmxMemWrites(o)) else null,
        .push_r, .push_i => .{ .base = state.RSP, .disp = -@as(i64, o.sz >> 3), .size = o.sz >> 3, .write = true },
        .pop_r => .{ .base = state.RSP, .disp = 0, .size = o.sz >> 3, .write = false },
        .call_f, .call_r => .{ .base = state.RSP, .disp = -@as(i64, o.sz >> 3), .size = o.sz >> 3, .write = true },
        .ret_op => .{ .base = state.RSP, .disp = 0, .size = o.sz >> 3, .write = false },
        .leave => .{ .base = state.RBP, .disp = 0, .size = o.sz >> 3, .write = false },
        else => null,
    };
}

fn fresh(syms: *[16]Sym, r: u8, next_id: *u16) void {
    syms[r] = .{ .kind = .reg_off, .root = next_id.*, .off = 0 };
    next_id.* += 1;
}

/// syms[r] += delta (modulo 2^32 in compatibility mode).
fn addSym(syms: *[16]Sym, r: u8, from: Sym, delta: i64, compat: bool, next_id: *u16) void {
    switch (from.kind) {
        .constant => {
            const v = from.val +% @as(u64, @bitCast(delta));
            syms[r] = .{ .kind = .constant, .val = if (compat) v & 0xffff_ffff else v };
        },
        .reg_off => {
            const off = from.off + delta;
            if (inRange(delta) and inRange(off)) {
                syms[r] = .{ .kind = .reg_off, .root = from.root, .off = off };
            } else fresh(syms, r, next_id);
        },
    }
}

/// The registers after op o (a full-width value: 64 bits, or 32 in
/// compatibility mode, where only the low 32 bits ever form an address).
fn stepSym(syms: *[16]Sym, o: Op, compat: bool, next_id: *u16) void {
    const full: u8 = if (compat) 32 else 64;
    switch (o.h) {
        .nop => return,
        .mov_rr => if (o.d < 16 and o.e < 16 and (o.sz == 64 or o.sz == full)) {
            syms[o.d] = syms[o.e];
            return;
        },
        .mov_ri => if (o.d < 16 and (o.sz == 64 or o.sz == 32)) {
            syms[o.d] = .{ .kind = .constant, .val = if (o.sz == 32) o.imm & 0xffff_ffff else o.imm };
            return;
        },
        .lea_m => if (o.d < 16 and o.sz == full and ops.memIndex(o) == null and (compat or o.e & 0x80 == 0)) {
            const base: u8 = o.e & 0x1f;
            const disp: i64 = if (compat) sext32(o.imm) else @bitCast(o.imm);
            if (base < 16) {
                addSym(syms, o.d, syms[base], disp, compat, next_id);
            } else {
                syms[o.d] = .{ .kind = .constant, .val = if (compat) o.imm & 0xffff_ffff else o.imm };
            }
            return;
        },
        .alu_ri => if (o.d < 16 and (o.aux == 0 or o.aux == 5) and (o.sz == 64 or o.sz == full)) {
            const imm: i64 = if (o.sz == 64) @bitCast(o.imm) else sext32(o.imm);
            addSym(syms, o.d, syms[o.d], if (o.aux == 0) imm else -imm, compat, next_id);
            return;
        },
        .inc_dec_r => if (o.d < 16 and (o.sz == 64 or o.sz == full)) {
            addSym(syms, o.d, syms[o.d], if (o.aux != 0) -1 else 1, compat, next_id);
            return;
        },
        .push_r, .push_m, .push_i, .call_f, .call_r => {
            addSym(syms, state.RSP, syms[state.RSP], -@as(i64, o.sz >> 3), compat, next_id);
            return;
        },
        .pop_r => {
            addSym(syms, state.RSP, syms[state.RSP], @as(i64, o.sz >> 3), compat, next_id);
            if (o.d < 16) fresh(syms, o.d, next_id);
            return;
        },
        .leave => {
            addSym(syms, state.RSP, syms[state.RBP], @as(i64, o.sz >> 3), compat, next_id);
            fresh(syms, state.RBP, next_id);
            return;
        },
        else => {},
    }
    const wm = jit.usage(o).write;
    for (0..16) |r| {
        if (wm & (@as(u16, 1) << @intCast(r)) != 0) fresh(syms, @intCast(r), next_id);
    }
}

/// Plan member b's checks (its ops `o`; at its first op).
pub fn planMember(e: *Emit, o: []const Op, b: *const kwemu.Block) void {
    const ext = &e.x.mem;
    ext.planned = true;
    ext.plan = @splat(.{});
    const n = @min(o.len, max_plan_ops);
    const own = narrow(e);
    const in_rg_loop = if (own) false else if (e.rg) |rg| ext.n_rg != 0 and ext.rg_in_loop & (@as(u16, 1) << @intCast(rg.cur)) != 0 else false;
    if (n < 2 and ext.n_pre == 0 and !in_rg_loop and ext.n_iv == 0) return;
    var rg_seen: u8 = 0;
    const compat = jit.branch.isCompatBlock(b);
    const t = &ext.tmp;
    const syms = &t.syms;
    for (0..16) |r| syms[r] = .{ .kind = .reg_off, .root = @intCast(r), .off = 0 };
    var next_id: u16 = 16;
    var seg: u8 = 0;
    var epoch: u8 = 0;
    const nodes = &t.nodes;
    nodes.* = @splat(.{});
    var mem_count: usize = 0;
    var pc = b.pc;
    for (o[0..n], 0..) |op, k| {
        defer pc = jit.nextPc(op, pc);
        // Generic calls (also vector ops without host SIMD, jit/emit.zig
        // emitOp) end the epoch and take no plan.
        if (barrier(e, op)) {
            epoch +|= 1;
            for (0..16) |r| fresh(syms, @intCast(r), &next_id);
            // It forgets the region's checks (`beforeOp`).
            rg_seen = 0;
            continue;
        }
        if (ext.n_iv != 0 and ext.iv_site_group[k] != 0xff) {
            ext.plan[k] = .{ .mode = .iv_use, .slot = ext.iv_site_group[k], .delta = ext.iv_site_delta[k] };
        } else if (descOf(op, pc, compat)) |d| {
            if (hoistPlan(ext, syms, d, compat, in_rg_loop, &rg_seen)) |hp| {
                ext.plan[k] = hp;
            } else if (d.base == 16 and d.index == 16) {
                if ((d.addr & 0xfff) + d.size <= 4096) {
                    nodes[k] = .{ .eligible = true, .write = d.write, .is_const = true, .size = d.size, .seg = seg, .epoch = epoch, .const_addr = d.addr };
                    mem_count += 1;
                }
            } else if (d.base == fs_base_reg) {
                if (inRange(d.disp)) {
                    nodes[k] = .{ .eligible = true, .write = d.write, .size = d.size, .seg = seg, .epoch = epoch, .base = fs_base_reg, .root = fs_sym_root, .base_off = 0, .eff_off = d.disp };
                    mem_count += 1;
                }
            } else {
                const base_sym: ?Sym = if (d.base < 16) syms[d.base] else null;
                const idx_sym: ?Sym = if (d.index < 16) syms[d.index] else null;
                const base_is_reg = base_sym != null and base_sym.?.kind == .reg_off;
                const idx_is_reg = idx_sym != null and idx_sym.?.kind == .reg_off;
                if (!base_is_reg and !idx_is_reg) {
                    const bv: u64 = if (base_sym) |s| s.val else 0;
                    const iv: u64 = if (idx_sym) |s| s.val << d.scale else 0;
                    const v = bv +% iv +% @as(u64, @bitCast(d.disp));
                    const addr = if (compat) v & 0xffff_ffff else v;
                    if ((addr & 0xfff) + d.size <= 4096) {
                        nodes[k] = .{ .eligible = true, .write = d.write, .is_const = true, .size = d.size, .seg = seg, .epoch = epoch, .const_addr = addr };
                        mem_count += 1;
                    }
                } else if (base_is_reg and !idx_is_reg) {
                    const sv = base_sym.?;
                    const iv: u64 = if (idx_sym) |s| s.val << d.scale else 0;
                    const disp_u = iv +% @as(u64, @bitCast(d.disp));
                    const disp: i64 = if (compat) sext32(disp_u) else @bitCast(disp_u);
                    if (inRange(disp) and inRange(sv.off + disp)) {
                        nodes[k] = .{ .eligible = true, .write = d.write, .size = d.size, .seg = seg, .epoch = epoch, .base = d.base, .root = sv.root, .base_off = sv.off, .eff_off = sv.off + disp };
                        mem_count += 1;
                    }
                } else if (!base_is_reg and idx_is_reg) {
                    const isv = idx_sym.?;
                    const max_i = max_sym_off >> d.scale;
                    if (isv.off >= -max_i and isv.off <= max_i) {
                        const idx_off = isv.off << d.scale;
                        const bv: u64 = if (base_sym) |s| s.val else 0;
                        const disp_u = bv +% @as(u64, @bitCast(d.disp));
                        const disp: i64 = if (compat) sext32(disp_u) else @bitCast(disp_u);
                        if (inRange(disp) and inRange(idx_off + disp)) {
                            nodes[k] = .{ .eligible = true, .write = d.write, .size = d.size, .seg = seg, .epoch = epoch, .index = d.index, .scale = d.scale, .idx_root = isv.root, .base_off = idx_off, .eff_off = idx_off + disp };
                            mem_count += 1;
                        }
                    }
                } else {
                    const bsv = base_sym.?;
                    const isv = idx_sym.?;
                    const max_i = max_sym_off >> d.scale;
                    if (isv.off >= -max_i and isv.off <= max_i) {
                        const idx_off = isv.off << d.scale;
                        const sym_off = bsv.off + idx_off;
                        if (inRange(sym_off) and inRange(d.disp) and inRange(sym_off + d.disp)) {
                            const swap = d.scale == 0 and bsv.root > isv.root;
                            nodes[k] = .{
                                .eligible = true,
                                .write = d.write,
                                .size = d.size,
                                .seg = seg,
                                .epoch = epoch,
                                .base = d.base,
                                .index = d.index,
                                .scale = d.scale,
                                .root = if (swap) isv.root else bsv.root,
                                .idx_root = if (swap) bsv.root else isv.root,
                                .base_off = sym_off,
                                .eff_off = sym_off + d.disp,
                            };
                            mem_count += 1;
                        }
                    }
                }
            }
        }
        stepSym(syms, op, compat, &next_id);
        if (op.h == .jcc_side) seg +|= 1;
    }
    if (mem_count < 2) return;

    const clusters = &t.clusters;
    var n_cl: usize = 0;
    for (0..n) |k| {
        const nd = &nodes[k];
        if (!nd.eligible) continue;
        var matched: ?usize = null;
        for (0..n_cl) |ci| {
            const c = &clusters[ci];
            if (c.epoch != nd.epoch or c.is_const != nd.is_const) continue;
            // A write entry serves reads too; a read cluster becomes a write
            // one only for a write on the same path (no side exit between).
            const upgrade = !c.write and nd.write;
            if (upgrade and nd.seg != c.seg) continue;
            if (nd.is_const) {
                if ((nd.const_addr >> 12) != c.const_page) continue;
            } else {
                if (nd.root != c.root or nd.idx_root != c.idx_root or nd.scale != c.scale) continue;
                const end = nd.eff_off + @as(i64, nd.size) - 1;
                const lo = @min(c.min_off, nd.eff_off);
                const hi = @max(c.max_off, end);
                if (own and (lo != c.min_off or hi != c.max_off)) continue;
                if (nd.seg == c.seg) {
                    if (hi - lo > max_span_seg) continue;
                } else if (!(nd.eff_off >= c.min_off and end <= c.max_off)) {
                    if (hi - lo > max_span_xseg) continue;
                    if (c.min_off >= 0 and lo < 0) continue;
                }
                c.min_off = lo;
                c.max_off = hi;
            }
            if (upgrade) c.write = true;
            c.last_k = @intCast(k);
            c.count += 1;
            matched = ci;
            break;
        }
        if (matched) |ci| {
            nd.cluster = @intCast(ci);
        } else if (n_cl < max_clusters) {
            clusters[n_cl] = .{
                .epoch = nd.epoch,
                .seg = nd.seg,
                .write = nd.write,
                .is_const = nd.is_const,
                .scale = nd.scale,
                .root = nd.root,
                .idx_root = nd.idx_root,
                .const_page = nd.const_addr >> 12,
                .min_off = nd.eff_off,
                .max_off = nd.eff_off + @as(i64, nd.size) - 1,
                .first_k = @intCast(k),
                .last_k = @intCast(k),
                .count = 1,
            };
            nd.cluster = @intCast(n_cl);
            n_cl += 1;
        }
    }

    // The l_tlb locals, by linear scan over the clusters of two or more.
    var slot_until: [cm.n_tlb]i16 = @splat(-1);
    var heads: usize = 0;
    var head_of: [max_clusters]u8 = @splat(0xff);
    for (0..n_cl) |ci| {
        const c = &clusters[ci];
        if (c.count < 2) continue;
        for (0..cm.n_tlb) |s| {
            if (slot_until[s] >= @as(i16, c.first_k)) continue;
            c.slot = @intCast(s);
            slot_until[s] = @intCast(c.last_k);
            const fk = c.first_k;
            ext.head[heads] = if (c.is_const)
                .{ .base = 16, .off = @bitCast(c.const_page << 12), .span = 0xfff }
            else
                .{ .base = nodes[fk].base, .index = nodes[fk].index, .scale = nodes[fk].scale, .off = c.min_off - nodes[fk].base_off, .span = @intCast(c.max_off - c.min_off) };
            head_of[ci] = @intCast(heads);
            heads += 1;
            break;
        }
    }
    for (0..n) |k| {
        const nd = &nodes[k];
        if (nd.cluster == 0xff) continue;
        const c = &clusters[nd.cluster];
        if (c.slot == 0xff) continue;
        ext.plan[k] = .{
            .mode = if (k == c.first_k) .head else .use,
            .write = c.write,
            .slot = c.slot,
            .cluster = head_of[nd.cluster],
            .delta = if (c.is_const) @intCast(nd.const_addr & 0xfff) else @intCast(nd.eff_off - c.min_off),
        };
    }
}

// ---- loop-invariant TLB checks ---------------------------------------------

/// Tests: the slots planned so far (preheaders, regions).
pub var hoist_count: struct { pre: u64 = 0, rg: u64 = 0 } = .{};

/// Whether op may run code outside the module that changes the data TLB,
/// the code marks or the segment and AC state: a call into the reference
/// executor (generic ops, vector ops without host SIMD, 16-byte atomics
/// without inline stripes), or any op of a kind not listed in `inline_kinds`
/// (a kind added later counts as one until it is listed there). A generic
/// op counts as one also where x87.zig, mmx.zig or string.zig compiles it
/// inline. No TLB check is reused across one.
pub fn barrier(e: *const Emit, op: Op) bool {
    if (!inline_kind[@intFromEnum(op.h)]) return true;
    if (!e.simd and (op.h == .load_v or op.h == .store_v or vec.isSimd(op.h))) return true;
    return !v16_inline and isV16Atomic(op);
}

/// The op kinds whose compiled forms are inline code (or call only helpers
/// that touch neither the TLB nor the code marks: jitFma reads its operand
/// through the checked host address).
const inline_kinds = [_]H{
    // alu.zig
    .nop,       .mov_rr,  .mov_ri,   .movzx_rr, .movsx_rr,   .alu_rr,    .alu_ri,
    .test_rr,   .test_ri, .shift_ri, .shift_rc, .imul_rr,    .imul_ri,   .mul_r,
    .neg_not_r, .inc_dec_r, .cmov_rr, .setcc_r, .shd_r,      .bscan_r,   .bit_r,
    // branch.zig
    .jcc_exit,  .jcc_side, .jmp_f,   .call_f,   .ret_op,     .jmp_r,     .call_r,
    .jmp_m,     .call_m,  .goto,
    // mem.zig
    .lea_m,     .load_u,  .load_s,   .store_r,  .store_i,    .push_r,    .push_m,
    .pop_r,     .load_v,  .store_v,  .alu_m,    .alu_mem,    .unary_m,   .imul_m,
    .mul_m,     .atomic,  .cmov_m,   .setcc_m,  .mulx_m,     .bscan_m,   .bit_m,
    // vec.zig
    // (jitVecH only looks entries up; LDMXCSR is inline)
    .vec_op,    .vec_m,   .vec_x,    .fma,      .mmx,        .vec_f,     .vec_h,
    // intx.zig (jitDiv128 takes values only)
    .muldiv_r,  .muldiv_m, .shift_m, .rc_r,     .sign_fill,  .bt_r,      .bt_m,
    .push_i,    .leave,   .movbe_m,  .xchg_rr,  .flag_op,
};

const inline_kind: [@typeInfo(H).@"enum".fields.len]bool = blk: {
    var t: [@typeInfo(H).@"enum".fields.len]bool = @splat(false);
    for (inline_kinds) |h| t[@intFromEnum(h)] = true;
    break :blk t;
};

/// Access d (its base register's value in `syms`) within a hoisted range:
/// its plan. Region slots apply to members on a cycle (`in_rg_loop`); the
/// first access of a slot in the member checks it (`seen`).
fn hoistPlan(ext: *Ext, syms: *const [16]Sym, d: Desc, compat: bool, in_rg_loop: bool, seen: *u8) ?Plan {
    const r = rangeOf(syms, d, compat) orelse return null;
    // The preheader's slots first: a use of one costs nothing per pass.
    for (0..ext.n_rg + ext.n_pre) |i| {
        const s = (i + ext.n_rg) % (ext.n_rg + ext.n_pre);
        if (s < ext.n_rg and !in_rg_loop) continue;
        const h = ext.hoist[s];
        if (h.base != r.base) continue;
        if (r.off < h.off or r.off + @as(i64, d.size) - 1 > h.off + @as(i64, h.span)) continue;
        const delta: u16 = @intCast(r.off - h.off);
        if (s < ext.n_rg) {
            // Region slots: reads and writes apart, so that no read path
            // checks for a write it does not make.
            if (h.write != d.write) continue;
            const bit = @as(u8, 1) << @intCast(s);
            const first = seen.* & bit == 0;
            seen.* |= bit;
            return .{ .mode = if (first) .rg_head else .rg_use, .slot = @intCast(s), .delta = delta };
        }
        if (d.write and !h.write) continue;
        return .{ .mode = .hoist_use, .slot = @intCast(s), .delta = delta };
    }
    return null;
}

/// Access d as a hoistable position: an original register (the value at
/// the member's or pass's start) plus an offset, or a constant page (base
/// 16, off its address) the access does not leave.
fn rangeOf(syms: *const [16]Sym, d: Desc, compat: bool) ?struct { base: u8, off: i64 } {
    if (d.base == fs_base_reg) return if (inRange(d.disp)) .{ .base = fs_base_reg, .off = d.disp } else null;
    if (d.index < 16) return null;
    const addr: u64 = if (d.base == 16) d.addr else blk: {
        const sv = syms[d.base];
        if (sv.kind == .reg_off) {
            if (sv.root >= 16 or !inRange(d.disp) or !inRange(sv.off + d.disp)) return null;
            return .{ .base = @intCast(sv.root), .off = sv.off + d.disp };
        }
        const v = sv.val +% @as(u64, @bitCast(d.disp));
        break :blk if (compat) v & 0xffff_ffff else v;
    };
    if ((addr & 0xfff) + d.size > 4096) return null;
    return .{ .base = 16, .off = @bitCast(addr) };
}

/// Add access d to the candidate ranges (constant pages whole, register
/// ranges up to max_span_hoist bytes). `join_write`: a read may share a
/// write range, and a read range becomes one for a write. `own`: a range
/// takes no access that would make it longer.
fn addCand(c: []Hoist, n: *usize, base: u8, off: i64, size: u8, write: bool, join_write: bool, own: bool) void {
    const page = base == 16;
    const lo0 = if (page) off & ~@as(i64, 0xfff) else off;
    const hi0 = if (page) lo0 + 0xfff else off + @as(i64, size) - 1;
    for (c[0..n.*]) |*h| {
        if (h.base != base) continue;
        if (h.write != write and !join_write) continue;
        const lo = @min(h.off, lo0);
        const hi = @max(h.off + @as(i64, h.span), hi0);
        // Two constant pages can be further apart than an i64 holds.
        if (@as(u64, @bitCast(hi -% lo)) > (if (page) 0xfff else max_span_hoist)) continue;
        if (own and (lo != h.off or hi != h.off + @as(i64, h.span))) continue;
        h.off = lo;
        h.span = @intCast(hi - lo);
        h.write = h.write or write;
        h.hits +|= 1;
        return;
    }
    if (n.* == c.len) return;
    c[n.*] = .{ .base = base, .off = lo0, .span = @intCast(hi0 - lo0), .write = write, .hits = 1 };
    n.* += 1;
}

/// Move the `max` most used candidates to ext.hoist[first..]: their count.
fn pick(ext: *Ext, c: []Hoist, first: usize, max: usize) u8 {
    var k: usize = 0;
    while (k < max and first + k < cm.n_hoist) : (k += 1) {
        var best: ?usize = null;
        for (c, 0..) |h, i| {
            if (h.hits != 0 and (best == null or h.hits > c[best.?].hits)) best = i;
        }
        const i = best orelse break;
        ext.hoist[first + k] = c[i];
        c[i].hits = 0;
    }
    return @intCast(k);
}

/// Before a self-loop's `loop` (b's ops `o`, all compiled): check the
/// loop-invariant ranges of its accesses once, into l_hoist (after the
/// region's slots). A miss hands op 0 back: nothing of the pass ran.
pub fn loopPreheader(e: *Emit, b: *const kwemu.Block, o: []const Op) void {
    const ext = &e.x.mem;
    ext.n_pre = 0;
    ext.n_iv = 0;
    ext.iv_site_group = @splat(0xff);
    const own = narrow(e);
    const compat = jit.branch.isCompatBlock(b);
    e.x.is_compat = compat;
    var written: u16 = 0;
    for (o) |op| {
        if (barrier(e, op)) return;
        written |= jit.usage(op).write;
    }
    const t = &ext.tmp;
    const syms = &t.syms;
    for (0..16) |r| syms[r] = .{ .kind = .reg_off, .root = @intCast(r), .off = 0 };
    var next_id: u16 = 16;
    var n_cand: usize = 0;
    var side: u8 = 0;
    var pc = b.pc;
    for (o[0..@min(o.len, max_plan_ops)]) |op| {
        defer pc = jit.nextPc(op, pc);
        if (descOf(op, pc, compat)) |d| {
            if (rangeOf(syms, d, compat)) |r| {
                const invariant = r.base >= 16 or written & cm.xbit(r.base) == 0;
                if (invariant and side <= @intFromBool(!d.write and !own)) {
                    addCand(&t.cands, &n_cand, r.base, r.off, d.size, d.write, true, own);
                }
            }
        }
        stepSym(syms, op, compat, &next_id);
        if (op.h == .jcc_side) side +|= 1;
    }
    if (n_cand != 0) {
        ext.n_pre = pick(ext, t.cands[0..n_cand], ext.n_rg, cm.n_hoist);
        if (builtin.is_test) hoist_count.pre += ext.n_pre;
        for (0..ext.n_pre) |i| hoistCheck(e, @intCast(ext.n_rg + i), 0, b.pc);
    }
    ivPlan(e, b, o, compat, own);
}

// ---- self-loop page windows (as src/a64/jit/mem.zig ivPlan) -----------------

fn affReg(r: u8) Aff {
    return .{ .known = true, .n = 1, .reg = .{ r, 0, 0 } };
}
fn affConst(v: u64) Aff {
    return .{ .known = true, .c = v };
}
fn affAdd(a: Aff, b: Aff) Aff {
    if (!a.known or !b.known or a.n + b.n > max_iv_terms) return .{};
    var r = a;
    for (0..b.n) |i| {
        r.reg[r.n] = b.reg[i];
        r.sh[r.n] = b.sh[i];
        r.n += 1;
    }
    r.c = a.c +% b.c;
    return r;
}
fn affShl(a: Aff, s: u8) Aff {
    if (!a.known or s >= 64) return .{};
    var r = a;
    for (0..r.n) |i| {
        if (@as(u16, r.sh[i]) + s >= 64) return .{};
        r.sh[i] += s;
    }
    r.c = a.c << @intCast(s);
    return r;
}
fn affSort(a: *Aff) void {
    var i: usize = 1;
    while (i < a.n) : (i += 1) {
        var j = i;
        while (j > 0 and (@as(u16, a.reg[j]) << 8 | a.sh[j]) < (@as(u16, a.reg[j - 1]) << 8 | a.sh[j - 1])) : (j -= 1) {
            std.mem.swap(u8, &a.reg[j], &a.reg[j - 1]);
            std.mem.swap(u8, &a.sh[j], &a.sh[j - 1]);
        }
    }
}

fn ivStep(vals: *[16]Aff, o: Op, compat: bool) void {
    const full: u8 = if (compat) 32 else 64;
    switch (o.h) {
        .nop => return,
        .mov_rr => if (o.d < 16 and o.e < 16 and (o.sz == 64 or o.sz == full)) {
            vals[o.d] = vals[o.e];
            return;
        },
        .mov_ri => if (o.d < 16 and (o.sz == 64 or o.sz == 32)) {
            vals[o.d] = affConst(if (o.sz == 32) o.imm & 0xffff_ffff else o.imm);
            return;
        },
        .lea_m => if (o.d < 16 and (o.sz == 64 or o.sz == full) and (compat or o.e & 0x80 == 0)) {
            const base: u8 = o.e & 0x1f;
            const scale: u8 = (o.e >> 5) & 3;
            const disp: u64 = @bitCast(if (compat) sext32(o.imm) else @as(i64, @bitCast(o.imm)));
            var a: Aff = if (base < 16) vals[base] else affConst(0);
            if (ops.memIndex(o)) |idx| a = affAdd(a, affShl(vals[idx], scale));
            vals[o.d] = affAdd(a, affConst(disp));
            return;
        },
        .alu_ri => if (o.d < 16 and (o.aux == 0 or o.aux == 5) and (o.sz == 64 or o.sz == full)) {
            const imm: u64 = @bitCast(if (o.sz == 64) @as(i64, @bitCast(o.imm)) else sext32(o.imm));
            vals[o.d] = affAdd(vals[o.d], affConst(if (o.aux == 0) imm else 0 -% imm));
            return;
        },
        .alu_rr => if (o.d < 16 and o.e < 16 and o.aux == 0 and (o.sz == 64 or o.sz == full)) {
            vals[o.d] = affAdd(vals[o.d], vals[o.e]);
            return;
        },
        .inc_dec_r => if (o.d < 16 and (o.sz == 64 or o.sz == full)) {
            vals[o.d] = affAdd(vals[o.d], affConst(if (o.aux == 0) 1 else ~@as(u64, 0)));
            return;
        },
        .push_r, .push_m => {
            vals[state.RSP] = affAdd(vals[state.RSP], affConst(0 -% @as(u64, o.sz >> 3)));
            return;
        },
        .pop_r => {
            vals[state.RSP] = affAdd(vals[state.RSP], affConst(o.sz >> 3));
            if (o.d < 16) vals[o.d] = .{};
            return;
        },
        else => {},
    }
    const wm = jit.usage(o).write;
    for (0..16) |r| {
        if (wm & (@as(u16, 1) << @intCast(r)) != 0) vals[r] = .{};
    }
}

const IvDesc = struct {
    a: Aff,
    size: u8,
    write: bool,
};

fn ivOperand(vals: *const [16]Aff, a: Op, compat: bool, size: u64, write: bool) ?IvDesc {
    if ((a.aux & (ops.mem_fs | ops.mem_gs)) != 0) return null;
    const addr32 = (a.e & 0x80) != 0;
    if (addr32 and !compat) return null;
    const base: u8 = a.e & 0x1f;
    const scale: u8 = (a.e >> 5) & 3;
    const disp: u64 = if (base >= 16 and ops.memIndex(a) == null)
        (if (compat) a.imm & 0xffff_ffff else a.imm)
    else
        @bitCast(if (compat) sext32(a.imm) else @as(i64, @bitCast(a.imm)));
    var af: Aff = if (base < 16) vals[base] else affConst(0);
    if (ops.memIndex(a)) |idx| af = affAdd(af, affShl(vals[idx], scale));
    af = affAdd(af, affConst(disp));
    if (!af.known or af.n == 0) return null;
    return .{ .a = af, .size = @intCast(size), .write = write };
}

fn ivDescOf(vals: *const [16]Aff, o: Op, pc: u64, compat: bool) ?IvDesc {
    const next = jit.branch.stripKey(pc) +% o.len;
    return switch (o.h) {
        .load_u, .load_s => ivOperand(vals, o, compat, @as(u64, 1) << @as(u2, @truncate(o.aux >> 6)), false),
        .store_r => ivOperand(vals, o, compat, @as(u64, 1) << @as(u2, @truncate(o.aux >> 6)), true),
        .store_i => ivOperand(vals, ops.immediateMemAddress(o, next, compat), compat, o.sz >> 3, true),
        .alu_m, .mul_m, .cmov_m, .mulx_m, .bscan_m => ivOperand(vals, o, compat, o.sz >> 3, false),
        .bit_m => ivOperand(vals, ops.immediateMemAddress(o, next, compat), compat, o.sz >> 3, false),
        .imul_m => ivOperand(vals, if (o.aux & 0x80 != 0) ops.immediateMemAddress(o, next, compat) else o, compat, o.sz >> 3, false),
        .setcc_m => ivOperand(vals, o, compat, 1, true),
        .alu_mem => blk: {
            const kind: u3 = @truncate(o.d >> 5);
            const write = o.aux & 0x40 == 0 and kind != 7;
            break :blk ivOperand(vals, ops.aluMemAddress(o, next, compat), compat, o.sz >> 3, write);
        },
        .unary_m => ivOperand(vals, o, compat, o.sz >> 3, true),
        .load_v, .store_v => blk: {
            const nsc: u64 = o.sz & (if (o.h == .load_v) @as(u8, 0x0f) else 0x3f);
            const n: u64 = if (nsc == 4 or nsc == 8) nsc else if ((o.sz & 0x3f) == 32) 32 else 16;
            break :blk ivOperand(vals, o, compat, n, o.h == .store_v);
        },
        .vec_m => ivOperand(vals, ops.vecMemAddress(o, next, compat), compat, ops.vecMemBytes(o), false),
        .fma => if ((o.aux & 0x80) != 0) ivOperand(vals, ops.immediateMemAddress(o, next, compat), compat, ops.fmaBytes(o), false) else null,
        .mmx => if (ops.mmxIsMem(o)) ivOperand(vals, o, compat, ops.mmxMemBytes(o), ops.mmxMemWrites(o)) else null,
        else => null,
    };
}

fn ivTrips(e: *Emit, b: *const kwemu.Block) ?u64 {
    const st = &e.cpu().priv.jit;
    const f = jc.ivFields(st, b.pc);
    const s = b.jx.st;
    const entries = b.jx.hits & 1023;
    if (s != jc.never and s < jc.compiled and entries >= 2) {
        const trips = @min(jc.iv_passes - 1, (b.jx.hits >> 10) / entries / @max(1, b.ninsn));
        jc.ivEntry(st, b.pc).* = jc.ivKey(b.pc) | (f & (jc.iv_no | jc.iv_force)) | trips;
        return trips;
    }
    if (f & jc.iv_passes != jc.iv_passes) return f & jc.iv_passes;
    return null;
}

/// A group of several offsets (`IvGroup.spread`) crosses a page end where its
/// accesses do not, and the interpreter then runs the pass. That costs as much
/// as the checks of about this many accesses, so the windows are dropped for
/// it (`jc.ivHandBack`) when the loop makes fewer in a page. Measured on
/// 2026-12-29: windows took 0.6 to 0.8 times as long at strides of 24 to 56
/// (over 290 accesses in a page), 0.9 to 1 times at 88 and 120 (about 190),
/// and 1.2 to 2 times at 200 to 448 (at most 160).
const iv_spread_min = 180;

fn ivPlan(e: *Emit, b: *const kwemu.Block, o: []const Op, compat: bool, own: bool) void {
    const n = @min(o.len, max_plan_ops);
    if (n == 0 or e.v2) return;
    const jst = &e.cpu().priv.jit;
    if (jc.ivFields(jst, b.pc) & jc.iv_no != 0) return;
    const trips = ivTrips(e, b);
    var vals: [16]Aff = undefined;
    for (0..16) |r| vals[r] = affReg(@intCast(r));
    var written: u16 = 0;
    for (o[0..n]) |op| {
        written |= jit.usage(op).write;
        ivStep(&vals, op, compat);
    }
    var delta: [16]i64 = @splat(0);
    var delta_known: u16 = 0;
    for (0..16) |r| {
        const v = vals[r];
        const bit = @as(u16, 1) << @intCast(r);
        if (written & bit == 0) {
            delta_known |= bit;
        } else if (v.known and v.n == 1 and v.reg[0] == r and v.sh[0] == 0) {
            delta[r] = if (compat) sext32(v.c) else @bitCast(v.c);
            delta_known |= bit;
        }
    }
    for (0..16) |r| vals[r] = affReg(@intCast(r));
    const groups = &e.x.mem.iv;
    var ng: usize = 0;
    var site_group: [max_plan_ops]u8 = @splat(0xff);
    var site_c: [max_plan_ops]u64 = @splat(0);
    var pc = b.pc;
    for (o[0..n], 0..) |op, k| {
        if (op.h == .jcc_side) break;
        defer {
            ivStep(&vals, op, compat);
            pc = jit.nextPc(op, pc);
        }
        const mi = ivDescOf(&vals, op, pc, compat) orelse continue;
        var a = mi.a;
        var stride: i64 = 0;
        var ok = true;
        for (0..a.n) |i| {
            if (delta_known & (@as(u16, 1) << @intCast(a.reg[i])) == 0) {
                ok = false;
                break;
            }
            stride +%= delta[a.reg[i]] << @intCast(a.sh[i]);
        }
        if (compat) stride = sext32(@bitCast(stride));
        if (!ok or stride > 2048 or stride < -2048) continue;
        // Leave plain non-indexed loop-invariant accesses to loopPreheader/region hoist.
        if (stride == 0 and a.n == 1 and a.sh[0] == 0 and (e.x.mem.n_pre != 0 or e.x.mem.n_rg != 0)) continue;
        affSort(&a);
        var gi: ?usize = null;
        for (groups[0..ng], 0..) |*g, i| {
            if (g.n != a.n or g.stride != stride) continue;
            if (!std.mem.eql(u8, g.reg[0..g.n], a.reg[0..a.n]) or !std.mem.eql(u8, g.sh[0..g.n], a.sh[0..a.n])) continue;
            const diff: i64 = if (compat) sext32(a.c -% g.c) else @bitCast(a.c -% g.c);
            if (diff < -256 or diff > 256) continue;
            const lo_rel: i64 = @min(@as(i64, 0), diff);
            const hi_rel: i64 = @max(@as(i64, g.span), diff + @as(i64, mi.size));
            const new_span = hi_rel - lo_rel;
            if (new_span > 256) continue;
            if (diff != 0 and (own or stride == 0 or new_span > @abs(stride))) continue;
            g.c = g.c +% @as(u64, @bitCast(lo_rel));
            g.span = @intCast(new_span);
            g.spread = g.spread or diff != 0;
            g.is_write = g.is_write or mi.write;
            g.vload = g.vload or (!mi.write and splitLoad(compat, mi.size));
            gi = i;
            break;
        }
        if (gi == null) {
            if (ng == cm.n_iv) continue;
            groups[ng] = .{ .is_write = mi.write, .vload = !mi.write and splitLoad(compat, mi.size), .n = a.n, .reg = a.reg, .sh = a.sh, .c = a.c, .span = mi.size, .stride = stride };
            gi = ng;
            ng += 1;
        }
        site_group[k] = @intCast(gi.?);
        site_c[k] = a.c;
    }
    if (ng == 0) return;
    var sites: u64 = 0;
    for (site_group[0..n]) |g| sites += @intFromBool(g != 0xff);
    for (groups[0..ng]) |*g| {
        g.costly = g.spread and sites * (4096 / @max(1, @abs(g.stride))) < iv_spread_min;
    }
    const f = jc.ivFields(jst, b.pc);
    if (f & jc.iv_force == 0) if (trips) |tr| if (tr < jc.iv_trip_min) {
        if (e.rg == null) for (0..n) |k| {
            if (site_group[k] != 0xff) e.x.mem.iv_sites |= @as(u64, 1) << @intCast(k);
        };
        return;
    };
    e.x.mem.n_iv = @intCast(ng);
    e.x.mem.iv_site_group = site_group;
    for (0..n) |k| {
        if (site_group[k] != 0xff) {
            const d: u64 = site_c[k] -% groups[site_group[k]].c;
            e.x.mem.iv_site_delta[k] = @intCast(if (compat) d & 0xffff_ffff else d);
        }
    }
    e.k64(0);
    e.set(cm.l_iv_cnt);
}

const fill_key_off = jc.jit_off + @offsetOf(jc.State, "fill_key");

fn clearFillKey(e: *Emit) void {
    e.get(jc.l_cpu);
    e.addr();
    e.k64(0);
    e.mem(W.i64_store, 3, fill_key_off);
}

fn ivFlag(e: *Emit) void {
    e.get(jc.l_cpu);
    e.addr();
    e.k32(1);
    e.mem(W.i32_store, 2, jc.jit_off + @offsetOf(jc.State, "iv_flag"));
}

pub fn loopHead(e: *Emit, b: *const kwemu.Block) void {
    const ng = e.x.mem.n_iv;
    if (ng == 0) return;
    e.x.is_compat = jit.branch.isCompatBlock(b);
    if (e.x.flags.enabled and !e.x.alu.head_dead) e.x.alu.lazy = .{ .kind = .dynamic };
    const l_min: u32 = cm.l_t;
    const l_n: u32 = cm.l_t + 1;
    e.get(cm.l_iv_cnt);
    e.k64(2);
    e.op(W.i64_lt_u);
    e.open(W.@"if", W.void_t);
    e.k64(1 << 40);
    e.set(l_min);
    for (e.x.mem.iv[0..ng], 0..) |g, gi| {
        for (0..g.n) |i| {
            e.get(cm.localGpr(g.reg[i]));
            if (g.sh[i] != 0) {
                e.k64(g.sh[i]);
                e.op(W.i64_shl);
            }
            if (i > 0) e.op(W.i64_add);
        }
        if (g.c != 0) {
            e.k64(g.c);
            e.op(W.i64_add);
        }
        if (e.x.is_compat) {
            e.k64(0xffff_ffff);
            e.op(W.i64_and);
        }
        e.set(cm.l_va);
        const tlb_off: u64 = if (g.is_write) jc.tlb_w_off else jc.tlb_r_off;
        e.tlbProbe(tlb_off, g.span);
        e.hintUnlikely();
        e.open(W.@"if", W.void_t);
        if (e.rg != null) {
            e.handBack(0, b.pc);
        } else if (e.table) {
            const key: u64 = b.pc << 4 | 8 | gi;
            e.get(jc.l_cpu);
            e.addr();
            e.mem(W.i64_load, 3, fill_key_off);
            e.k64(key);
            e.op(W.i64_sub);
            e.k64(8 - gi);
            e.op(W.i64_lt_u);
            e.open(W.@"if", W.void_t);
            ivFlag(e);
            e.handBack(0, b.pc);
            e.close();
            e.get(jc.l_cpu);
            e.addr();
            e.k64(key);
            e.mem(W.i64_store, 3, fill_key_off);
            e.get(jc.l_jl);
            e.k64(b.ninsn);
            e.op(W.i64_add);
            e.set(jc.l_jl);
            e.get(cm.l_va);
            e.set(cm.l_fill_va);
            e.k64(@as(u64, g.span & 0xff) | (@as(u64, @intFromBool(g.is_write)) << 8) | (@as(u64, @intFromBool(g.vload and !g.is_write or g.costly)) << 9) | (@as(u64, b.ninsn) << 16));
            e.set(cm.l_fill);
            e.exit(b.pc, jc.code_retry);
            e.brExit();
            e.x.mem.fill_exit = true;
        } else {
            e.handBack(0, b.pc);
        }
        e.close();
        if (e.mem32) {
            e.get(cm.l_e32);
        } else {
            e.get(cm.l_e);
            e.addr();
        }
        e.mem(W.i64_load, 3, e.tlbAt(tlb_off) + 8);
        e.get(cm.l_va);
        e.op(W.i64_add);
        e.set(cm.l_iv + @as(u32, @intCast(gi)));
        if (g.stride == 0) continue;
        const step: u64 = @abs(g.stride);
        if (g.stride > 0) {
            e.k64(4096 - @as(u64, g.span));
            e.get(cm.l_va);
            e.k64(4095);
            e.op(W.i64_and);
            e.op(W.i64_sub);
        } else {
            e.get(cm.l_va);
            e.k64(4095);
            e.op(W.i64_and);
        }
        if (std.math.isPowerOfTwo(step)) {
            if (step > 1) {
                e.k64(@as(u64, std.math.log2_int(u64, step)));
                e.op(W.i64_shr_u);
            }
        } else {
            e.k64(step);
            e.op(W.i64_div_u);
        }
        e.k64(1);
        e.op(W.i64_add);
        e.tee(l_n);
        e.get(l_min);
        e.get(l_n);
        e.get(l_min);
        e.op(W.i64_lt_u);
        e.op(W.select);
        e.set(l_min);
    }
    e.get(l_min);
    e.set(cm.l_iv_cnt);
    if (e.table) clearFillKey(e);
    e.op(W.@"else");
    e.get(cm.l_iv_cnt);
    e.k64(1);
    e.op(W.i64_sub);
    e.set(cm.l_iv_cnt);
    for (e.x.mem.iv[0..ng], 0..) |g, gi| {
        if (g.stride == 0) continue;
        e.get(cm.l_iv + @as(u32, @intCast(gi)));
        e.k64(@bitCast(g.stride));
        e.op(W.i64_add);
        e.set(cm.l_iv + @as(u32, @intCast(gi)));
    }
    e.close();
}

pub fn fillExit(e: *Emit) void {
    if (!e.x.mem.fill_exit) return;
    e.get(cm.l_fill);
    e.op(W.i32_wrap);
    e.open(W.@"if", W.void_t);
    e.get(jc.l_x);
    e.get(jc.l_cpu);
    e.get(cm.l_fill_va);
    e.get(cm.l_fill);
    e.k64(0x3ff);
    e.op(W.i64_and);
    e.callTable(@intFromPtr(&kwemu.Cpu.jitWindowFill));
    e.op(W.i64_eqz);
    e.open(W.@"if", W.void_t);
    e.get(jc.l_jl);
    e.get(cm.l_fill);
    e.k64(16);
    e.op(W.i64_shr_u);
    e.op(W.i64_sub);
    e.set(jc.l_jl);
    e.k64(0);
    e.set(cm.l_code);
    e.close();
    e.close();
}

pub fn ivSites(e: *const Emit) u64 {
    return e.x.mem.iv_sites;
}

/// A v1 region (before its members): its hoist slots, for the ranges that
/// members on a cycle of its branches access off registers no member on a
/// cycle writes, or in constant pages; none if the members are not all of
/// one mode. A barrier op, or an op of another member that writes a slot's
/// register, forgets the checks made (`beforeOp`): the next access of a
/// slot checks it again.
pub fn beginRegion(e: *Emit, cpu: *kwemu.Cpu, rg: *const jc.Region, use: Use) void {
    _ = use;
    const ext = &e.x.mem;
    ext.n_rg = 0;
    ext.rg_in_loop = 0;
    ext.rg_bases = 0;
    var writes: [16]u16 = @splat(0);
    const n_m = rg.n;
    if (n_m < 2 or n_m > 16) return;
    const compat = jit.branch.isCompatBlock(rg.block(0));
    var succ: [16]u16 = @splat(0);
    for (0..n_m) |m| {
        const b = rg.block(m);
        if (jit.branch.isCompatBlock(b) != compat) return;
        const all = jit.ops(cpu, b);
        var u: usize = 0;
        while (u < all.len and jit.supported(all[u])) u += 1;
        for (all[0..u]) |op| {
            writes[m] |= jit.usage(op).write;
            const ed = jit.branch.clusterEdges(op, b);
            if (ed.all) succ[m] |= @intCast((@as(u32, 1) << @intCast(n_m)) - 1);
            for (ed.t) |t| if (t) |pc| if (rg.memberAt(pc)) |x| {
                succ[m] |= @as(u16, 1) << @intCast(x);
            };
        }
        // Falling through to the next instruction's block.
        if (u == all.len and u != 0 and jit.family(all[u - 1].h) != .branch) {
            if (rg.memberAt(jit.branch.keyOf(b, jit.branch.stripKey(b.end_pc)))) |x| succ[m] |= @as(u16, 1) << @intCast(x);
        }
    }
    var reach = succ;
    for (0..n_m) |k| for (0..n_m) |i| {
        if (reach[i] & (@as(u16, 1) << @intCast(k)) != 0) reach[i] |= reach[k];
    };
    var in_loop: u16 = 0;
    for (0..n_m) |m| {
        if (reach[m] & (@as(u16, 1) << @intCast(m)) != 0) in_loop |= @as(u16, 1) << @intCast(m);
    }
    if (in_loop == 0) return;
    var written: u16 = 0;
    for (0..n_m) |m| {
        if (in_loop & (@as(u16, 1) << @intCast(m)) != 0) written |= writes[m];
    }
    const t = &ext.tmp;
    const syms = &t.syms;
    var n_cand: usize = 0;
    for (0..n_m) |m| {
        if ((in_loop & ~ext.narrow) & (@as(u16, 1) << @intCast(m)) == 0) continue;
        const b = rg.block(m);
        const all = jit.ops(cpu, b);
        for (0..16) |r| syms[r] = .{ .kind = .reg_off, .root = @intCast(r), .off = 0 };
        var next_id: u16 = 16;
        var pc = b.pc;
        for (all[0..@min(all.len, max_plan_ops)]) |op| {
            if (!jit.supported(op)) break;
            defer pc = jit.nextPc(op, pc);
            if (descOf(op, pc, compat)) |d| {
                if (rangeOf(syms, d, compat)) |r| {
                    if (r.base >= 16 or written & cm.xbit(r.base) == 0)
                        addCand(&t.cands, &n_cand, r.base, r.off, d.size, d.write, false, false);
                }
            }
            stepSym(syms, op, compat, &next_id);
        }
    }
    ext.n_rg = pick(ext, t.cands[0..n_cand], 0, max_rg_hoist);
    if (builtin.is_test) hoist_count.rg += ext.n_rg;
    if (ext.n_rg == 0) return;
    ext.rg_in_loop = in_loop;
    for (ext.hoist[0..ext.n_rg]) |h| {
        if (h.base < 16) ext.rg_bases |= cm.xbit(h.base);
    }
}
