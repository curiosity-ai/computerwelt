// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
const std = @import("std");
const ops = @import("../ops.zig");
const state = @import("../state.zig");
const jc = @import("../../emu/jitcore.zig");
const jit = @import("emit.zig");
const cm = @import("common.zig");
const Op = ops.Op;
const H = ops.H;
const Use = jit.Use;
const Emit = jit.Emit;
const At = jit.At;
const W = jc.W;

pub const kinds = [_]H{
    .nop,
    .mov_rr,
    .mov_ri,
    .movzx_rr,
    .movsx_rr,
    .alu_rr,
    .alu_ri,
    .test_rr,
    .test_ri,
    .shift_ri,
    .shift_rc,
    .imul_rr,
    .imul_ri,
    .mul_r,
    .neg_not_r,
    .inc_dec_r,
    .cmov_rr,
    .setcc_r,
    .shd_r,
    .bscan_r,
    .bit_r,
};

pub const FlagKind = enum { exact, add8, add16, add32, add64, sub8, sub16, sub32, sub64, logic8, logic16, logic32, logic64, shift8, shift16, shift32, shift64, dynamic, cf_local };

pub fn isShift(k: FlagKind) bool {
    return switch (k) {
        .shift8, .shift16, .shift32, .shift64 => true,
        else => false,
    };
}

fn flagSize(kind: FlagKind) u8 {
    return switch (kind) {
        .add8, .sub8, .logic8, .shift8 => 8,
        .add16, .sub16, .logic16, .shift16 => 16,
        .add32, .sub32, .logic32, .shift32 => 32,
        else => 64,
    };
}

fn aluKind(comptime operation: enum { add, sub, logic }, size: u8) FlagKind {
    return switch (operation) {
        .add => switch (size) {
            8 => .add8,
            16 => .add16,
            32 => .add32,
            else => .add64,
        },
        .sub => switch (size) {
            8 => .sub8,
            16 => .sub16,
            32 => .sub32,
            else => .sub64,
        },
        .logic => switch (size) {
            8 => .logic8,
            16 => .logic16,
            32 => .logic32,
            else => .logic64,
        },
    };
}

fn widthMask(size: u8) u64 {
    return @as(u64, std.math.maxInt(u64)) >> @intCast(64 - size);
}

fn getSized(e: *Emit, code: u8, size: u8) void {
    if (size == 8) cm.getGprCode(e, code) else e.get(cm.localGpr(code));
    if (size == 32) {
        e.op(W.i32_wrap);
        e.op(W.i64_ext_u);
    } else if (size < 32) {
        e.k64(widthMask(size));
        e.op(W.i64_and);
    }
}

/// The low `size` bits of a local, zero- or sign-extended, as the type a
/// comparison at that size uses: i64 for 64, else i32 (`cmpOp`).
fn operand(e: *Emit, local: u32, size: u8, signed: bool) void {
    e.get(local);
    if (size == 64) return;
    e.op(W.i32_wrap);
    if (size == 32) return;
    if (signed) {
        e.k32(32 - size);
        e.op(W.i32_shl);
        e.k32(32 - size);
        e.op(W.i32_shr_s);
    } else {
        e.k32(@intCast(widthMask(size)));
        e.op(W.i32_and);
    }
}

const Cmp = enum { eq, lt_u, le_u, lt_s, le_s };

fn compare(e: *Emit, a: u32, b: u32, size: u8, cmp: Cmp) void {
    const signed = cmp == .lt_s or cmp == .le_s;
    operand(e, a, size, signed);
    operand(e, b, size, signed);
    e.op(if (size == 64) switch (cmp) {
        .eq => W.i64_eq,
        .lt_u => W.i64_lt_u,
        .le_u => W.i64_le_u,
        .lt_s => W.i64_lt_s,
        .le_s => W.i64_le_s,
    } else switch (cmp) {
        .eq => W.i32_eq,
        .lt_u => i32_lt_u,
        .le_u => i32_le_u,
        .lt_s => i32_lt_s,
        .le_s => i32_le_s,
    });
}

fn isZero(e: *Emit, local: u32, size: u8) void {
    e.get(local);
    if (size == 64) return e.op(W.i64_eqz);
    e.op(W.i32_wrap); // a result is zero-extended
    e.op(W.i32_eqz);
}

/// The ops of a block: `max_block` instructions and a closing goto.
const OpSet = std.StaticBitSet(@import("../tier.zig").max_block + 1);

/// Where the arithmetic flags are. An op that produces flags assigns the
/// whole struct, so that nothing of the preceding op's state survives in a
/// field it does not name; only `keptCf` changes a single field.
pub const Lazy = struct {
    kind: FlagKind = .exact,
    /// CF (for a shift kind also OF) is in l_rflags, not in the operands.
    cf_kept: bool = false,
    /// A compare (sub kind, CF not kept) whose l_res is not computed:
    /// only the paths that need it do (`needRes`).
    res_lazy: bool = false,
};

pub const Ext = struct {
    lazy: Lazy = .{},
    head_dead: bool = false,
    /// The ops of the member that are translated (`beginMember`).
    n_ops: u16 = 0,
    /// Bit k: nothing can see the arithmetic flags op k leaves (`liveness`).
    dead_ops: OpSet = .initEmpty(),
    /// Bit k: only CF can be seen after op k before all 6 flags are overwritten,
    /// with no possible exit/fault/sync in between.
    cf_only_ops: OpSet = .initEmpty(),
    /// The op being emitted is one of them: it neither reads the flags it
    /// would keep nor writes any (`beginOp`).
    dead: bool = false,
    /// Only CF is live after the op being emitted.
    cf_only: bool = false,
    /// Active between keepCf and keptCf when INC/DEC runs under cf_only.
    inc_cf_only: bool = false,
};

const i32_lt_s = 0x48;
const i32_lt_u = 0x49;
const i32_le_s = 0x4c;
const i32_le_u = 0x4d;
const i32_mul = 0x6c;

const l_lhs = cm.l_alu;
const l_rhs = cm.l_alu + 1;
const l_res = cm.l_alu + 2;
const l_cf = cm.l_alu + 3;
const l_tmp = cm.l_alu + 4;
const lt0 = cm.l_t;
const lt1 = cm.l_t + 1;
const lt2 = cm.l_t + 2;
const lt3 = cm.l_t + 3;
const lt4 = cm.l_t + 4;
const lt5 = cm.l_t + 5;
const lt6 = cm.l_t + 6;
const lt7 = cm.l_t + 7;

const mask_6flags: u64 = ~(state.CF | state.PF | state.AF | state.ZF | state.SF | state.OF);
const mask_5flags: u64 = ~(state.PF | state.AF | state.ZF | state.SF | state.OF);
const mask_4flags: u64 = ~(state.PF | state.AF | state.ZF | state.SF);

pub fn supported(o: Op) bool {
    return switch (o.h) {
        .nop, .mov_rr, .mov_ri, .movzx_rr, .movsx_rr, .alu_rr, .alu_ri, .test_rr, .test_ri, .shift_ri, .shift_rc, .imul_rr, .imul_ri, .mul_r, .neg_not_r, .inc_dec_r, .cmov_rr, .setcc_r, .bit_r, .shd_r, .bscan_r => true,
        else => false,
    };
}

pub fn usage(o: Op) Use {
    return switch (o.h) {
        .nop => .{},
        .mov_rr => .{ .read = cm.gprCodeBit(o.e), .write = cm.gprCodeBit(o.d) },
        .mov_ri => .{ .write = cm.gprCodeBit(o.d) },
        .movzx_rr, .movsx_rr => .{ .read = cm.gprCodeBit(o.e), .write = cm.gprCodeBit(o.d) },
        .alu_rr => blk: {
            const opk: u3 = @truncate(o.aux);
            const r_bits = cm.gprCodeBit(o.d) | cm.gprCodeBit(o.e);
            const w_bits: u16 = if (opk == 7) 0 else cm.gprCodeBit(o.d);
            const fr = opk == 2 or opk == 3;
            break :blk .{ .read = r_bits, .write = w_bits, .flags_read = fr, .flags_write = true };
        },
        .alu_ri => blk: {
            const opk: u3 = @truncate(o.aux);
            const w_bits: u16 = if (opk == 7) 0 else cm.gprCodeBit(o.d);
            const fr = opk == 2 or opk == 3;
            break :blk .{ .read = cm.gprCodeBit(o.d), .write = w_bits, .flags_read = fr, .flags_write = true };
        },
        .test_rr => .{ .read = cm.gprCodeBit(o.d) | cm.gprCodeBit(o.e), .flags_write = true },
        .test_ri => .{ .read = cm.gprCodeBit(o.d), .flags_write = true },
        .shift_ri => .{ .read = cm.gprCodeBit(o.d), .write = cm.gprCodeBit(o.d), .flags_read = o.aux >= 3, .flags_write = true },
        .shift_rc => .{ .read = cm.gprCodeBit(o.d) | cm.xbit(state.RCX), .write = cm.gprCodeBit(o.d), .flags_read = true, .flags_write = true },
        .imul_rr => .{ .read = cm.gprCodeBit(o.d) | cm.gprCodeBit(o.e), .write = cm.gprCodeBit(o.d), .flags_read = true, .flags_write = true },
        .imul_ri => .{ .read = cm.gprCodeBit(o.e), .write = cm.gprCodeBit(o.d), .flags_read = true, .flags_write = true },
        .mul_r => .{ .read = cm.xbit(state.RAX) | cm.xbit(o.e), .write = cm.xbit(state.RAX) | cm.xbit(state.RDX), .flags_read = true, .flags_write = true },
        .neg_not_r => if (o.aux == 0)
            .{ .read = cm.gprCodeBit(o.d), .write = cm.gprCodeBit(o.d) }
        else
            .{ .read = cm.gprCodeBit(o.d), .write = cm.gprCodeBit(o.d), .flags_read = true, .flags_write = true },
        .inc_dec_r => .{ .read = cm.gprCodeBit(o.d), .write = cm.gprCodeBit(o.d), .flags_read = true, .flags_write = true },
        .cmov_rr => .{ .read = cm.gprCodeBit(o.d) | cm.gprCodeBit(o.e), .write = cm.gprCodeBit(o.d), .flags_read = true },
        .setcc_r => .{ .read = cm.gprCodeBit(o.d), .write = cm.gprCodeBit(o.d), .flags_read = true },
        .bscan_r => .{ .read = cm.xbit(o.e) | cm.xbit(o.d & 15), .write = cm.xbit(o.d & 15), .flags_read = true, .flags_write = true },
        // CL 0 leaves the flags.
        .shd_r => .{ .read = cm.xbit(o.d) | cm.xbit(o.e) | (if (o.aux & 2 != 0) cm.xbit(state.RCX) else 0), .write = cm.xbit(o.d), .flags_read = true, .flags_write = true },
        .bit_r => blk: {
            const bk: ops.BitKind = @enumFromInt(o.aux);
            break :blk switch (bk) {
                .bswap => .{ .read = cm.gprCodeBit(o.d), .write = cm.gprCodeBit(o.d) },
                .popcnt, .lzcnt, .tzcnt, .blsi, .blsmsk, .blsr => .{
                    .read = cm.gprCodeBit(o.e),
                    .write = cm.gprCodeBit(o.d),
                    .flags_read = true,
                    .flags_write = true,
                },
                .mulx => .{
                    .read = cm.xbit(state.RDX) | cm.xbit(o.e & 0xf),
                    .write = cm.xbit(o.d) | cm.xbit(o.e >> 4),
                },
                .andn, .bzhi, .bextr => .{
                    .read = cm.xbit(o.e >> 4) | cm.xbit(o.e & 0xf),
                    .write = cm.gprCodeBit(o.d),
                    .flags_read = true,
                    .flags_write = true,
                },
                .shlx, .shrx, .sarx, .pdep, .pext => .{
                    .read = cm.xbit(o.e >> 4) | cm.xbit(o.e & 0xf),
                    .write = cm.gprCodeBit(o.d),
                },
                .rorx => .{ .read = cm.gprCodeBit(o.e), .write = cm.gprCodeBit(o.d) },
            };
        },
        else => unreachable,
    };
}

pub fn beginMember(e: *Emit, o: []const Op) void {
    e.x.alu = .{};
    e.x.alu.n_ops = @intCast(o.len);
    if (o.len == 0) return;
    const l = livenessFor(e, o, false);
    e.x.alu.dead_ops = l.dead;
    e.x.alu.cf_only_ops = l.cf_only;
    e.x.alu.head_dead = l.head_dead;
}

/// After `mem.planMember` at op 0: refine per-op dead/cf_only sets using
/// prechecked memory ops (`.use`/`.hoist_use`/`.rg_use` cannot fault).
/// `head_dead` is kept conservative (used by `helperCount` before emit).
/// `all` may hold more ops than the module translates (`beginMember` got
/// those): it hands back after the last of them, with every flag live.
pub fn refineLiveness(e: *Emit, all: []const Op) void {
    const o = all[0..@min(all.len, e.x.alu.n_ops)];
    if (o.len == 0) return;
    const l = livenessFor(e, o, true);
    e.x.alu.dead_ops = l.dead;
    e.x.alu.cf_only_ops = l.cf_only;
}

const FlagLive = enum { dead, cf_only, all };

/// Backward over a member's ops: can the arithmetic flags still be seen
/// after op k (`dead`: no; `cf_only`: only CF before full overwrite), and
/// those the member starts with? The member's end can see them (its successor,
/// `run`, or the op it hands back), and so can every op that may leave.
pub fn liveness(o: []const Op) struct { dead: OpSet, head_dead: bool } {
    const r = livenessFor(null, o, false);
    return .{ .dead = r.dead, .head_dead = r.head_dead };
}

fn livenessFor(e: ?*const Emit, o: []const Op, use_plan: bool) struct { dead: OpSet, cf_only: OpSet, head_dead: bool } {
    var dead: OpSet = .initEmpty();
    var cf_only: OpSet = .initEmpty();
    var live: FlagLive = .all;
    var k = o.len;
    while (k > 0) {
        k -= 1;
        switch (live) {
            .dead => dead.set(k),
            .cf_only => cf_only.set(k),
            .all => {},
        }
        live = switch (flagEffect(e, o[k], k, use_plan)) {
            .none => live,
            .partial => if (live == .dead) .dead else .all,
            .write => .dead,
            .write_use_cf => .cf_only,
            .use_cf => if (live == .dead) .cf_only else live,
            .use => .all,
        };
    }
    return .{ .dead = dead, .cf_only = cf_only, .head_dead = live == .dead };
}

/// What an op does with CF, PF, AF, ZF, SF and OF, for liveness:
/// `none`, untouched and cannot fault/exit;
/// `partial`, writes some and keeps others (no fault/exit);
/// `write`, overwrites all six without reading any (no fault/exit);
/// `write_use_cf`, reads only CF and overwrites all six (no fault/exit);
/// `use_cf`, reads only CF and writes none (no fault/exit);
/// `use`, reads other flags or may leave compiled code.
const FlagEffect = enum { none, partial, write, write_use_cf, use_cf, use };

fn vecNonFaultingNone(o: Op) bool {
    return switch (o.h) {
        .vec_op => @as(ops.VecKind, @enumFromInt(o.sz & 0x3f)) != .fp_s,
        .vec_x => switch (@as(ops.VecXKind, @enumFromInt(o.sz & 0x3f))) {
            .fsqrt, .fminmax, .fcmp, .fcvtsi => false,
            else => true,
        },
        .vec_f => switch (ops.vf.kind(o)) {
            .movmsk, .shuf, .movq2, .dup, .halves, .perm4x64, .permilpd, .permilv, .permd, .insertps => true,
            else => false,
        },
        else => false,
    };
}

fn flagEffect(em: ?*const Emit, o: Op, k: usize, use_plan: bool) FlagEffect {
    if (o.h == .lea_m or o.h == .sign_fill or o.h == .xchg_rr) return .none;
    if (em) |e| {
        if (e.simd and vecNonFaultingNone(o)) return .none;
        if (use_plan and jit.mem.isPrechecked(e, k)) {
            switch (o.h) {
                .load_u, .load_s, .store_r, .store_i, .push_r, .pop_r, .mulx_m => return .none,
                .load_v => if (e.simd) {
                    // ADDSS and the like (sz bit 6, aux bits 6-7 the operation)
                    // hand back for inputs they do not compute inline. An
                    // aligned load (aux bit 7) checks its address itself.
                    const nsc: u64 = o.sz & 0x0f;
                    if (nsc == 4 or nsc == 8) {
                        if ((o.sz & 0x40) == 0) return .none;
                    } else if ((o.aux & 0x80) == 0) return .none;
                },
                .store_v => if (e.simd) {
                    const nsc: u64 = o.sz & 0x3f;
                    if (nsc == 4 or nsc == 8 or (o.aux & 0x80) == 0) return .none;
                },
                .alu_m => {
                    const opk: u3 = @truncate(o.d >> 5);
                    return if (opk == 2 or opk == 3) .write_use_cf else .write;
                },
                .alu_mem => {
                    if (o.aux & 0x40 != 0) return .write; // TEST
                    const opk: u3 = @truncate(o.d >> 5);
                    return if (opk == 2 or opk == 3) .write_use_cf else .write;
                },
                .unary_m => return switch (@as(u2, @truncate(o.d))) {
                    2 => .none,
                    3 => .write,
                    else => .partial,
                },
                .mul_m, .imul_m, .bscan_m => return .partial,
                .bit_m => return switch (@as(ops.BitKind, @enumFromInt(ops.bitMemOp(o).aux))) {
                    .bswap, .mulx, .shlx, .shrx, .sarx, .rorx, .pdep, .pext => .none,
                    else => .partial,
                },
                else => {},
            }
        }
    }
    if (jit.family(o.h) != .alu) return .use;
    if (writesAll6(o)) return .write;
    return switch (o.h) {
        .nop, .mov_rr, .mov_ri, .movzx_rr, .movsx_rr => .none,
        .neg_not_r => .none, // NOT; NEG writes all
        .alu_rr, .alu_ri => .write_use_cf, // ADC, SBB (others handled by writesAll6)
        .cmov_rr, .setcc_r => if ((o.aux & 0xe) == 2) .use_cf else .use,
        .inc_dec_r, .shift_ri, .shift_rc, .imul_rr, .imul_ri, .mul_r, .shd_r, .bscan_r => .partial,
        .bit_r => switch (@as(ops.BitKind, @enumFromInt(o.aux))) {
            .bswap, .mulx, .shlx, .shrx, .sarx, .rorx, .pdep, .pext => .none,
            else => .partial,
        },
        else => .use,
    };
}

fn writesAll6(o: Op) bool {
    return switch (o.h) {
        .alu_rr, .alu_ri => o.aux != 2 and o.aux != 3,
        .test_rr, .test_ri => true,
        .shift_ri => o.aux < 3,
        .neg_not_r => o.aux != 0,
        else => false,
    };
}

/// Before op k of a member.
pub fn beginOp(e: *Emit, k: usize) void {
    e.x.alu.dead = e.x.alu.dead_ops.isSet(k);
    e.x.alu.cf_only = e.x.alu.cf_only_ops.isSet(k);
}

/// After an op: dead flags are not lazy state either.
pub fn endOp(e: *Emit) void {
    if (e.x.alu.dead) e.x.alu.lazy = .{};
    e.x.alu.dead = false;
    e.x.alu.cf_only = false;
}

pub fn sync(e: *Emit) void {
    std.debug.assert(e.x.alu.lazy.kind != .cf_local);
    if (e.x.alu.lazy.kind == .exact) {
        if (e.x.flags.enabled) jit.flags.clear(e);
        return;
    }
    if (e.x.alu.lazy.kind == .dynamic) return jit.flags.materialise(e);
    needRes(e);
    emitFlagValue(e, e.x.alu.lazy.kind, e.x.alu.lazy.cf_kept, .{ cm.l_rflags, l_lhs, l_rhs, l_res });
    if (e.x.flags.enabled) jit.flags.clear(e);
}

pub fn isAdd(k: FlagKind) bool {
    return switch (k) {
        .add8, .add16, .add32, .add64 => true,
        else => false,
    };
}

pub fn isSub(k: FlagKind) bool {
    return switch (k) {
        .sub8, .sub16, .sub32, .sub64 => true,
        else => false,
    };
}

fn isLogic(k: FlagKind) bool {
    return switch (k) {
        .logic8, .logic16, .logic32, .logic64 => true,
        else => false,
    };
}

/// l_res of a compare, on the path that needs it (`Lazy.res_lazy`; the other
/// paths compute it again).
pub fn needRes(e: *Emit) void {
    if (!e.x.alu.lazy.res_lazy) return;
    std.debug.assert(isSub(e.x.alu.lazy.kind) and !e.x.alu.lazy.cf_kept);
    emitResult(e, e.x.alu.lazy.kind, l_lhs, l_rhs, l_res);
}

/// The result of an add or sub kind without incoming carry, from its
/// operands.
pub fn emitResult(e: *Emit, kind: FlagKind, lhs: u32, rhs: u32, res: u32) void {
    const size = flagSize(kind);
    e.get(lhs);
    e.get(rhs);
    e.op(if (isAdd(kind)) W.i64_add else W.i64_sub);
    if (size < 64) {
        e.k64(widthMask(size));
        e.op(W.i64_and);
    }
    e.set(res);
}

/// The signed overflow of an add or sub kind, in bit size - 1.
fn overflowBits(e: *Emit, kind: FlagKind, lhs: u32, rhs: u32, res: u32) void {
    e.get(lhs);
    e.get(if (isAdd(kind)) res else rhs);
    e.op(W.i64_xor);
    e.get(if (isAdd(kind)) rhs else lhs);
    e.get(res);
    e.op(W.i64_xor);
    e.op(W.i64_and);
}

/// locals_: flags in and out, lhs, rhs, result. The operands may have any
/// bits above the kind's width, the result none. No comparisons here: V8
/// shares equal ones with the branch that uses the condition (`cond`), and
/// then neither can become one compare-and-branch.
pub fn emitFlagValue(e: *Emit, kind: FlagKind, cf_kept: bool, locals_: [4]u32) void {
    const k = kind;
    std.debug.assert(k != .dynamic);
    if (k == .exact) return;
    const flags, const lhs, const rhs, const res = locals_;
    const size = flagSize(k);
    e.get(flags);
    // Immediate shifts of these kinds already hold CF and OF in rflags;
    // only parity, auxiliary carry, zero and sign remain deferred.
    e.k64(if (isShift(k)) mask_4flags else if (cf_kept) mask_5flags else mask_6flags);
    e.op(W.i64_and);

    if (!cf_kept and (isAdd(k) or isSub(k))) {
        // The carry out of bit size - 1:
        // add: (lhs & rhs) | ((lhs | rhs) & ~res)
        // sub: (~lhs & rhs) | (~(lhs ^ rhs) & res)
        const ones = std.math.maxInt(u64);
        if (isAdd(k)) {
            e.get(lhs);
            e.get(rhs);
            e.op(W.i64_and);
            e.get(lhs);
            e.get(rhs);
            e.op(W.i64_or);
            e.get(res);
            e.k64(ones);
            e.op(W.i64_xor);
        } else {
            e.get(lhs);
            e.k64(ones);
            e.op(W.i64_xor);
            e.get(rhs);
            e.op(W.i64_and);
            e.get(lhs);
            e.get(rhs);
            e.op(W.i64_xor);
            e.k64(ones);
            e.op(W.i64_xor);
            e.get(res);
        }
        e.op(W.i64_and);
        e.op(W.i64_or);
        e.k64(size - 1);
        e.op(W.i64_shr_u);
        e.k64(1);
        e.op(W.i64_and);
        e.op(W.i64_or);
    }

    emitPzs(e, res, size);

    if (isAdd(k) or isSub(k)) {
        e.get(lhs);
        e.get(rhs);
        e.op(W.i64_xor);
        e.get(res);
        e.op(W.i64_xor);
        e.k64(0x10);
        e.op(W.i64_and);
        e.op(W.i64_or);

        overflowBits(e, k, lhs, rhs, res);
        if (size == 8) {
            e.k64(4);
            e.op(W.i64_shl);
        } else {
            e.k64(size - 12);
            e.op(W.i64_shr_u);
        }
        e.k64(0x800);
        e.op(W.i64_and);
        e.op(W.i64_or);
    }

    e.set(flags);
}

/// PF, ZF and SF of the size-bit result in local `res`, OR-ed into the
/// flags on the stack.
fn emitPzs(e: *Emit, res: u32, size: u8) void {
    e.get(res);
    e.k64(0xff);
    e.op(W.i64_and);
    e.op(W.i64_popcnt);
    e.k64(1);
    e.op(W.i64_and);
    e.k64(1);
    e.op(W.i64_xor);
    e.k64(2);
    e.op(W.i64_shl);
    e.op(W.i64_or);

    // ZF is bit 6, and only zero has 64 leading zeros.
    e.get(res);
    e.op(W.i64_clz);
    e.k64(64);
    e.op(W.i64_and);
    e.op(W.i64_or);

    e.get(res);
    e.k64(size - 8);
    e.op(W.i64_shr_u);
    e.k64(0x80);
    e.op(W.i64_and);
    e.op(W.i64_or);
}

pub fn syncHead(e: *Emit) void {
    if (e.x.alu.head_dead) return;
    sync(e);
}

/// Before an op that keeps some flags, or reuses the lazy state's locals:
/// the incoming flags in l_rflags, unless nothing sees them.
fn keepFlags(e: *Emit) void {
    if (!e.x.alu.dead) exactNow(e);
}

pub fn exactNow(e: *Emit) void {
    sync(e);
    e.x.alu.lazy = .{};
}

/// CF as an i32, for an op that replaces the other arithmetic flags or
/// (static kinds only) for a condition.
fn pushCf(e: *Emit) void {
    const k = e.x.alu.lazy.kind;
    if (k == .cf_local) {
        e.get(l_cf);
        e.op(W.i32_wrap);
        return;
    }
    if (k == .dynamic) {
        jit.flags.carryOnly(e);
        e.get(cm.l_rflags);
        e.k64(1);
        e.op(W.i64_and);
        e.op(W.i32_wrap);
        return;
    }
    if (k == .exact or e.x.alu.lazy.cf_kept) {
        e.get(cm.l_rflags);
        e.k64(1);
        e.op(W.i64_and);
        e.op(W.i32_wrap);
        return;
    }
    const size = flagSize(k);
    if (isAdd(k)) return compare(e, l_res, l_lhs, size, .lt_u);
    if (isSub(k)) return compare(e, l_lhs, l_rhs, size, .lt_u);
    std.debug.assert(isLogic(k)); // the shift kinds keep CF
    e.k32(0);
}

pub fn cond(e: *Emit, cc: u4) void {
    const k = e.x.alu.lazy.kind;
    if (k == .cf_local) {
        std.debug.assert((cc & 0xe) == 2);
        e.get(l_cf);
        e.op(W.i32_wrap);
        if ((cc & 1) != 0) e.op(W.i32_eqz);
        return;
    }
    if (k == .dynamic) {
        // Materialised on the path that evaluates the condition: a later
        // consumer on it reads the exact flags without another helper call.
        exactNow(e);
        exactCond(e, cc);
        return;
    }
    const base = cc & 0xe;
    // The shift kinds keep OF in l_rflags.
    if (k == .exact or (isShift(k) and (base == 0 or base >= 12))) {
        exactNow(e);
        exactCond(e, cc);
        return;
    }
    const size = flagSize(k);
    // A sub without incoming borrow compares its operands.
    const direct = isSub(k) and !e.x.alu.lazy.cf_kept;
    switch (base) {
        0 => if (isLogic(k)) e.k32(0) else {
            needRes(e);
            overflowBits(e, k, l_lhs, l_rhs, l_res);
            signBit(e, size);
        },
        2 => pushCf(e),
        4 => if (e.x.alu.lazy.res_lazy) compare(e, l_lhs, l_rhs, size, .eq) else isZero(e, l_res, size),
        6 => {
            if (direct) {
                compare(e, l_lhs, l_rhs, size, .le_u);
            } else if (isLogic(k) and !e.x.alu.lazy.cf_kept) {
                isZero(e, l_res, size);
            } else {
                pushCf(e);
                isZero(e, l_res, size);
                e.op(W.i32_or);
            }
        },
        8 => {
            needRes(e);
            e.get(l_res);
            signBit(e, size);
        },
        10 => {
            needRes(e);
            e.get(l_res);
            e.k64(0xff);
            e.op(W.i64_and);
            e.op(W.i64_popcnt);
            e.op(W.i32_wrap);
            e.k32(1);
            e.op(W.i32_and);
            e.op(W.i32_eqz);
        },
        12 => if (direct) compare(e, l_lhs, l_rhs, size, .lt_s) else signXorOverflow(e, k, size),
        else => if (direct) {
            compare(e, l_lhs, l_rhs, size, .le_s);
        } else {
            signXorOverflow(e, k, size);
            isZero(e, l_res, size);
            e.op(W.i32_or);
        },
    }
    if ((cc & 1) != 0) e.op(W.i32_eqz);
}

/// Bit size - 1 of the i64 on the stack, as an i32 of 0 or 1.
fn signBit(e: *Emit, size: u8) void {
    if (size == 64) {
        e.k64(0);
        e.op(W.i64_lt_s);
        return;
    }
    e.op(W.i32_wrap);
    if (size < 32) {
        e.k32(32 - size);
        e.op(W.i32_shl);
    }
    e.k32(0);
    e.op(i32_lt_s);
}

/// SF != OF of a kind whose l_res is computed.
fn signXorOverflow(e: *Emit, k: FlagKind, size: u8) void {
    e.get(l_res);
    if (!isLogic(k)) {
        overflowBits(e, k, l_lhs, l_rhs, l_res);
        e.op(W.i64_xor);
    }
    signBit(e, size);
}

fn exactCond(e: *Emit, cc: u4) void {
    const bitTest = struct {
        fn f(em: *Emit, bit: u6) void {
            em.get(cm.l_rflags);
            em.k64(@as(u64, 1) << bit);
            em.op(W.i64_and);
            em.k64(0);
            em.op(W.i64_ne);
        }
    }.f;
    switch (cc & 0xe) {
        0 => bitTest(e, 11),
        2 => bitTest(e, 0),
        4 => bitTest(e, 6),
        6 => {
            e.get(cm.l_rflags);
            e.k64(state.CF | state.ZF);
            e.op(W.i64_and);
            e.k64(0);
            e.op(W.i64_ne);
        },
        8 => bitTest(e, 7),
        10 => bitTest(e, 2),
        12 => {
            e.get(cm.l_rflags);
            e.k64(7);
            e.op(W.i64_shr_u);
            e.get(cm.l_rflags);
            e.k64(11);
            e.op(W.i64_shr_u);
            e.op(W.i64_xor);
            e.k64(1);
            e.op(W.i64_and);
            e.op(W.i32_wrap);
        },
        14 => {
            bitTest(e, 6);
            e.get(cm.l_rflags);
            e.k64(7);
            e.op(W.i64_shr_u);
            e.get(cm.l_rflags);
            e.k64(11);
            e.op(W.i64_shr_u);
            e.op(W.i64_xor);
            e.k64(1);
            e.op(W.i64_and);
            e.op(W.i32_wrap);
            e.op(W.i32_or);
        },
        else => unreachable,
    }
    if ((cc & 1) != 0) e.op(W.i32_eqz);
}

pub const AluDest = union(enum) { gpr: u8, value: u32 };

fn getAluDest(e: *Emit, dst: AluDest, size: u8) void {
    switch (dst) {
        .gpr => |reg| getSized(e, reg, size),
        // Memory operands have already been loaded at their actual width.
        .value => |local| e.get(local),
    }
}

fn setAluDest(e: *Emit, dst: AluDest, size: u8) void {
    switch (dst) {
        .gpr => |reg| cm.setGprSized(e, reg, size),
        .value => |local| e.set(local),
    }
}

pub fn emitAluCore(e: *Emit, opk: u3, size: u8, dst_reg: u8, rhs_imm: ?u64, rhs_reg: u32) void {
    emitAluDest(e, opk, size, .{ .gpr = dst_reg }, rhs_imm, rhs_reg);
}

/// Update a loaded value and the same precise lazy flags as a register ALU.
/// The caller must finish all faulting access checks before calling this.
pub fn emitAluValue(e: *Emit, opk: u3, size: u8, value: u32, rhs_imm: ?u64, rhs_reg: u32) void {
    emitAluDest(e, opk, size, .{ .value = value }, rhs_imm, rhs_reg);
}

/// A 32-bit (or narrower) result on the stack as i32: to i64, zero-extended
/// from `size` bits.
fn widen(e: *Emit, size: u8) void {
    if (size < 32) {
        e.k32(@intCast(widthMask(size)));
        e.op(W.i32_and);
    }
    e.op(W.i64_ext_u);
}

/// Store a zero-extended result.
fn setResult(e: *Emit, dst: AluDest, size: u8) void {
    if (dst == .gpr and size >= 32) e.set(cm.localGpr(dst.gpr)) else setAluDest(e, dst, size);
}

/// The destination operand, any bits above `size`.
fn getRawDest(e: *Emit, dst: AluDest, size: u8) void {
    switch (dst) {
        .gpr => |reg| if (size == 8) cm.getGprCode(e, reg) else e.get(cm.localGpr(reg)),
        .value => |local| e.get(local),
    }
}

/// a OP b at `size` bits, zero-extended: `a` a local or the destination.
/// Below 64 bits as i32, whose results the host has zero-extended already.
fn binary(e: *Emit, opk: u3, size: u8, a: union(enum) { dst: AluDest, local: u32 }, b_imm: ?u64, b: u32) void {
    switch (a) {
        .dst => |dst| getRawDest(e, dst, size),
        .local => |local| e.get(local),
    }
    if (size < 64) e.op(W.i32_wrap);
    if (b_imm) |iv| {
        if (size == 64) e.k64(iv) else e.k32(@bitCast(@as(u32, @truncate(iv & widthMask(size)))));
    } else {
        e.get(b);
        if (size < 64) e.op(W.i32_wrap);
    }
    e.op(if (size == 64) switch (opk) {
        0 => W.i64_add,
        1 => W.i64_or,
        4 => W.i64_and,
        6 => W.i64_xor,
        else => W.i64_sub,
    } else switch (opk) {
        0 => W.i32_add,
        1 => W.i32_or,
        4 => W.i32_and,
        6 => W.i32_xor,
        else => W.i32_sub,
    });
    if (size < 64) widen(e, size);
}

fn emitAluDest(e: *Emit, opk: u3, size: u8, dst: AluDest, rhs_imm: ?u64, rhs_reg: u32) void {
    const getRhs = struct {
        fn f(em: *Emit, imm: ?u64, local: u32, bits: u8) void {
            if (imm) |iv| em.k64(iv & widthMask(bits)) else {
                em.get(local);
                if (bits < 64) {
                    em.k64(widthMask(bits));
                    em.op(W.i64_and);
                }
            }
        }
    }.f;

    switch (opk) {
        0, 5, 7 => {
            if (e.x.alu.dead) {
                if (opk == 7) return;
                binary(e, opk, size, .{ .dst = dst }, rhs_imm, rhs_reg);
                return setResult(e, dst, size);
            }
            if (e.x.alu.cf_only) {
                getAluDest(e, dst, size);
                e.set(lt2);
                getRhs(e, rhs_imm, rhs_reg, size);
                e.set(lt1);
                if (opk == 0) {
                    e.get(lt2);
                    e.get(lt1);
                    e.op(W.i64_add);
                    e.tee(lt0);
                    if (size < 64) {
                        e.k64(size);
                        e.op(W.i64_shr_u);
                        e.set(l_cf);
                        e.get(lt0);
                        e.k64(widthMask(size));
                        e.op(W.i64_and);
                    } else {
                        e.get(lt2);
                        e.op(W.i64_lt_u);
                        e.op(W.i64_ext_u);
                        e.set(l_cf);
                        e.get(lt0);
                    }
                    setAluDest(e, dst, size);
                } else {
                    e.get(lt2);
                    e.get(lt1);
                    e.op(W.i64_lt_u);
                    e.op(W.i64_ext_u);
                    e.set(l_cf);
                    if (opk == 5) {
                        e.get(lt2);
                        e.get(lt1);
                        e.op(W.i64_sub);
                        if (size < 64) {
                            e.k64(widthMask(size));
                            e.op(W.i64_and);
                        }
                        setAluDest(e, dst, size);
                    }
                }
                e.x.alu.lazy = .{ .kind = .cf_local };
                return;
            }
            getRawDest(e, dst, size);
            e.set(l_lhs);
            if (rhs_imm) |iv| e.k64(iv & widthMask(size)) else e.get(rhs_reg);
            e.set(l_rhs);
            if (opk != 7) {
                binary(e, opk, size, .{ .local = l_lhs }, rhs_imm, l_rhs);
                e.tee(l_res);
                setResult(e, dst, size);
            }
            e.x.alu.lazy = .{ .kind = if (opk == 0) aluKind(.add, size) else aluKind(.sub, size), .res_lazy = opk == 7 };
        },
        1, 4, 6 => {
            binary(e, opk, size, .{ .dst = dst }, rhs_imm, rhs_reg);
            if (e.x.alu.cf_only) {
                setResult(e, dst, size);
                e.k64(0);
                e.set(l_cf);
                e.x.alu.lazy = .{ .kind = .cf_local };
                return;
            }
            if (!e.x.alu.dead) e.tee(l_res);
            setResult(e, dst, size);
            e.x.alu.lazy = .{ .kind = aluKind(.logic, size) };
        },
        2 => {
            if (e.x.alu.dead) {
                if (e.x.alu.lazy.kind != .cf_local) {
                    pushCf(e);
                    e.op(W.i64_ext_u);
                    e.set(l_cf);
                }
                getAluDest(e, dst, size);
                getRhs(e, rhs_imm, rhs_reg, size);
                e.op(W.i64_add);
                e.get(l_cf);
                e.op(W.i64_add);
                if (size < 64) {
                    e.k64(widthMask(size));
                    e.op(W.i64_and);
                }
                return setAluDest(e, dst, size);
            }
            if (e.x.alu.cf_only) {
                if (e.x.alu.lazy.kind != .cf_local) {
                    pushCf(e);
                    e.op(W.i64_ext_u);
                    e.set(l_cf);
                }
                getAluDest(e, dst, size);
                e.set(lt2);
                e.get(lt2);
                getRhs(e, rhs_imm, rhs_reg, size);
                e.op(W.i64_add);
                e.tee(lt0);
                e.get(l_cf);
                e.op(W.i64_add);
                e.set(lt1);
                if (size < 64) {
                    e.get(lt1);
                    e.k64(size);
                    e.op(W.i64_shr_u);
                    e.set(l_cf);
                    e.get(lt1);
                    e.k64(widthMask(size));
                    e.op(W.i64_and);
                } else {
                    e.get(lt0);
                    e.get(lt2);
                    e.op(W.i64_lt_u);
                    e.get(lt1);
                    e.get(lt0);
                    e.op(W.i64_lt_u);
                    e.op(W.i32_or);
                    e.op(W.i64_ext_u);
                    e.set(l_cf);
                    e.get(lt1);
                }
                setAluDest(e, dst, size);
                e.x.alu.lazy = .{ .kind = .cf_local };
                return;
            }
            pushCf(e);
            e.op(W.i64_ext_u);
            e.set(l_cf);
            getAluDest(e, dst, size);
            e.set(l_lhs);
            getRhs(e, rhs_imm, rhs_reg, size);
            e.set(l_rhs);
            e.get(l_lhs);
            e.get(l_rhs);
            e.op(W.i64_add);
            e.tee(lt0);
            e.get(l_cf);
            e.op(W.i64_add);
            e.set(lt1);

            e.get(cm.l_rflags);
            e.k64(~@as(u64, state.CF));
            e.op(W.i64_and);
            if (size < 64) {
                e.get(lt1);
                e.k64(size);
                e.op(W.i64_shr_u);
                e.k64(0);
                e.op(W.i64_ne);
            } else {
                e.get(lt0);
                e.get(l_lhs);
                e.op(W.i64_lt_u);
                e.get(lt1);
                e.get(lt0);
                e.op(W.i64_lt_u);
                e.op(W.i32_or);
            }
            e.op(W.i64_ext_u);
            e.op(W.i64_or);
            e.set(cm.l_rflags);

            e.get(lt1);
            if (size < 64) {
                e.k64(widthMask(size));
                e.op(W.i64_and);
            }
            e.tee(l_res);
            setAluDest(e, dst, size);
            e.x.alu.lazy = .{ .kind = aluKind(.add, size), .cf_kept = true };
        },
        3 => {
            if (e.x.alu.dead) {
                if (e.x.alu.lazy.kind != .cf_local) {
                    pushCf(e);
                    e.op(W.i64_ext_u);
                    e.set(l_cf);
                }
                getAluDest(e, dst, size);
                getRhs(e, rhs_imm, rhs_reg, size);
                e.op(W.i64_sub);
                e.get(l_cf);
                e.op(W.i64_sub);
                if (size < 64) {
                    e.k64(widthMask(size));
                    e.op(W.i64_and);
                }
                return setAluDest(e, dst, size);
            }
            if (e.x.alu.cf_only) {
                if (e.x.alu.lazy.kind != .cf_local) {
                    pushCf(e);
                    e.op(W.i64_ext_u);
                    e.set(l_cf);
                }
                getAluDest(e, dst, size);
                e.set(lt2);
                getRhs(e, rhs_imm, rhs_reg, size);
                e.set(lt1);
                e.get(lt2);
                e.get(lt1);
                e.op(W.i64_sub);
                e.get(l_cf);
                e.op(W.i64_sub);
                if (size < 64) {
                    e.k64(widthMask(size));
                    e.op(W.i64_and);
                }
                setAluDest(e, dst, size);
                e.get(lt2);
                e.get(lt1);
                e.op(W.i64_lt_u);
                e.get(lt2);
                e.get(lt1);
                e.op(W.i64_eq);
                e.get(l_cf);
                e.op(W.i32_wrap);
                e.op(W.i32_and);
                e.op(W.i32_or);
                e.op(W.i64_ext_u);
                e.set(l_cf);
                e.x.alu.lazy = .{ .kind = .cf_local };
                return;
            }
            pushCf(e);
            e.op(W.i64_ext_u);
            e.set(l_cf);
            getAluDest(e, dst, size);
            e.set(l_lhs);
            getRhs(e, rhs_imm, rhs_reg, size);
            e.set(l_rhs);

            e.get(l_lhs);
            e.get(l_rhs);
            e.op(W.i64_sub);
            e.tee(lt0);
            e.get(l_cf);
            e.op(W.i64_sub);
            if (size < 64) {
                e.k64(widthMask(size));
                e.op(W.i64_and);
            }
            e.tee(l_res);
            setAluDest(e, dst, size);

            e.get(cm.l_rflags);
            e.k64(~@as(u64, state.CF));
            e.op(W.i64_and);
            e.get(l_lhs);
            e.get(l_rhs);
            e.op(W.i64_lt_u);
            e.get(l_lhs);
            e.get(l_rhs);
            e.op(W.i64_eq);
            e.get(l_cf);
            e.op(W.i32_wrap);
            e.op(W.i32_and);
            e.op(W.i32_or);
            e.op(W.i64_ext_u);
            e.op(W.i64_or);
            e.set(cm.l_rflags);

            e.x.alu.lazy = .{ .kind = aluKind(.sub, size), .cf_kept = true };
        },
    }
}

fn narrowCount(e: *Emit, immediate: ?u64) void {
    if (immediate) |count| e.k64(count) else e.get(lt1);
}

fn narrowOverflow(e: *Emit, kind: u8, size: u8) void {
    e.get(if (kind == 1) lt0 else l_res);
    e.k64(size - 1);
    e.op(W.i64_shr_u);
    if (kind == 0 or kind == 3) {
        e.get(l_cf);
        e.op(W.i64_xor);
    } else if (kind == 4) {
        e.get(l_res);
        e.k64(size - 2);
        e.op(W.i64_shr_u);
        e.op(W.i64_xor);
    }
    e.k64(1);
    e.op(W.i64_and);
    e.k64(11);
    e.op(W.i64_shl);
}

/// A shift or rotate whose flags nothing sees. A count of zero needs no
/// care: the value stays, and a 32-bit register is zero-extended.
fn emitShiftOnly(e: *Emit, dst: AluDest, kind: u8, size: u8, immediate: ?u64) void {
    const wide = size == 64;
    getAluDest(e, dst, size);
    if (!wide) e.op(W.i32_wrap);
    if (kind == 2 and size < 32) {
        e.k32(32 - size);
        e.op(W.i32_shl);
        e.k32(32 - size);
        e.op(W.i32_shr_s);
    }
    // The count, below 32 (64 for a 64-bit value) as x86 masks it.
    if (immediate) |count| {
        if (wide) e.k64(count & 63) else e.k32(@intCast(count & 31));
    } else {
        e.get(cm.localGpr(state.RCX));
        if (!wide) e.op(W.i32_wrap);
    }
    // Wasm masks a count as x86 does.
    e.op(if (wide) switch (kind) {
        0 => W.i64_shl,
        1 => W.i64_shr_u,
        2 => W.i64_shr_s,
        3 => W.i64_rotl,
        else => W.i64_rotr,
    } else switch (kind) {
        0 => W.i32_shl,
        1 => W.i32_shr_u,
        2 => W.i32_shr_s,
        3 => W.i32_rotl,
        else => W.i32_rotr,
    });
    if (!wide) e.op(W.i64_ext_u);
    if (size < 32) {
        e.k64(widthMask(size));
        e.op(W.i64_and);
    }
    if (size >= 32 and dst == .gpr) e.set(cm.localGpr(dst.gpr)) else setAluDest(e, dst, size);
}

fn emitNarrowShift(e: *Emit, dst: AluDest, kind: u8, size: u8, immediate: ?u64) void {
    std.debug.assert(size == 8 or size == 16);
    // Rotates retain SZAP. A variable zero count retains all flags, so
    // materialize the incoming state before either path can reuse locals.
    if (kind >= 3 or immediate == null) keepFlags(e);
    if (immediate == null) {
        e.get(cm.localGpr(state.RCX));
        e.k64(31);
        e.op(W.i64_and);
        e.tee(lt1);
        e.op(W.i64_eqz);
        e.op(W.i32_eqz);
        e.open(W.@"if", W.void_t);
    }
    getAluDest(e, dst, size);
    if (kind == 2) {
        e.k64(64 - size);
        e.op(W.i64_shl);
        e.k64(64 - size);
        e.op(W.i64_shr_s);
    }
    e.set(lt0);
    if (kind >= 3) {
        narrowCount(e, immediate);
        e.k64(size - 1);
        e.op(W.i64_and);
        e.set(lt2);
        e.get(lt0);
        e.get(lt2);
        e.op(if (kind == 3) W.i64_shl else W.i64_shr_u);
        e.get(lt0);
        e.k64(size);
        e.get(lt2);
        e.op(W.i64_sub);
        e.op(if (kind == 3) W.i64_shr_u else W.i64_shl);
        e.op(W.i64_or);
    } else {
        e.get(lt0);
        narrowCount(e, immediate);
        e.op(if (kind == 0) W.i64_shl else if (kind == 1) W.i64_shr_u else W.i64_shr_s);
    }
    e.k64(widthMask(size));
    e.op(W.i64_and);
    e.tee(l_res);
    setAluDest(e, dst, size);

    if (kind >= 3) {
        e.get(l_res);
        if (kind == 4) {
            e.k64(size - 1);
            e.op(W.i64_shr_u);
        }
    } else if (kind == 0 and immediate != null and immediate.? > size) {
        e.k64(0);
    } else {
        e.get(lt0);
        if (kind == 0) {
            e.k64(size);
            narrowCount(e, immediate);
            e.op(W.i64_sub);
            // For counts above the width, Wasm wraps this negative shift
            // to [41,63]. An 8/16-bit input then contributes zero carry.
        } else {
            narrowCount(e, immediate);
            e.k64(1);
            e.op(W.i64_sub);
        }
        e.op(W.i64_shr_u);
    }
    e.k64(1);
    e.op(W.i64_and);
    e.set(l_cf);
    e.get(cm.l_rflags);
    e.k64(~@as(u64, state.CF | state.OF));
    e.op(W.i64_and);
    e.get(l_cf);
    e.op(W.i64_or);
    if (kind != 2 and immediate != null and immediate.? == 1) {
        narrowOverflow(e, kind, size);
        e.op(W.i64_or);
    }
    e.set(cm.l_rflags);
    if (kind != 2 and immediate == null) {
        e.get(lt1);
        e.k64(1);
        e.op(W.i64_eq);
        e.open(W.@"if", W.void_t);
        e.get(cm.l_rflags);
        narrowOverflow(e, kind, size);
        e.op(W.i64_or);
        e.set(cm.l_rflags);
        e.close();
    }
    if (kind < 3) {
        if (immediate != null) {
            e.x.alu.lazy = .{ .kind = if (size == 8) .shift8 else .shift16, .cf_kept = true };
        } else {
            e.get(cm.l_rflags);
            e.k64(mask_4flags);
            e.op(W.i64_and);
            emitPzs(e, l_res, size);
            e.set(cm.l_rflags);
        }
    }
    if (immediate == null) e.close();
}

fn emitShiftCnt(e: *Emit, dst_reg: u8, kind: u8, size: u8, cnt_imm: ?u64) void {
    emitShiftDest(e, .{ .gpr = dst_reg }, kind, size, cnt_imm);
}

/// SHL (kind 0), SHR, SAR, ROL or ROR (4) of a loaded size-bit value in
/// local `value`, in place, as the register forms (a count of 1 to 31 or
/// 63, or CL).
pub fn emitShiftValue(e: *Emit, value: u32, kind: u8, size: u8, cnt_imm: ?u64) void {
    emitShiftDest(e, .{ .value = value }, kind, size, cnt_imm);
}

fn emitShiftDest(e: *Emit, dst: AluDest, kind: u8, size: u8, cnt_imm: ?u64) void {
    // A narrow rotate has no Wasm counterpart.
    if (e.x.alu.dead and (kind < 3 or size >= 32)) return emitShiftOnly(e, dst, kind, size, cnt_imm);
    if (size < 32) return emitNarrowShift(e, dst, kind, size, cnt_imm);
    if (kind >= 3) return emitRotate(e, dst, kind == 4, size, cnt_imm);
    const is_32 = size == 32;
    const sh_mask: u64 = if (is_32) 31 else 63;

    if (cnt_imm) |cnt| {
        const sh: u64 = cnt & sh_mask;
        getAluDest(e, dst, size);
        e.set(lt0);

        switch (kind) {
            0 => {
                e.get(lt0);
                e.k64(size - sh);
                e.op(W.i64_shr_u);
                e.k64(1);
                e.op(W.i64_and);
                e.set(l_cf);
                e.get(lt0);
                e.k64(sh);
                e.op(W.i64_shl);
            },
            1 => {
                e.get(lt0);
                e.k64(sh - 1);
                e.op(W.i64_shr_u);
                e.k64(1);
                e.op(W.i64_and);
                e.set(l_cf);
                e.get(lt0);
                e.k64(sh);
                e.op(W.i64_shr_u);
            },
            else => {
                e.get(lt0);
                e.k64(sh - 1);
                e.op(W.i64_shr_u);
                e.k64(1);
                e.op(W.i64_and);
                e.set(l_cf);
                e.get(lt0);
                if (is_32) {
                    e.op(W.i32_wrap);
                    e.k32(@intCast(sh));
                    e.op(W.i32_shr_s);
                    e.op(W.i64_ext_u);
                } else {
                    e.k64(sh);
                    e.op(W.i64_shr_s);
                }
            },
        }
        if (is_32) {
            e.op(W.i32_wrap);
            e.op(W.i64_ext_u);
        }
        e.tee(l_res);
        setResult(e, dst, size);

        // CF, and OF of a count of 1 (else clear), now; the rest lazily.
        e.get(cm.l_rflags);
        e.k64(mask_6flags);
        e.op(W.i64_and);
        e.get(l_cf);
        e.op(W.i64_or);
        if (sh == 1 and kind != 2) {
            // SHL: the new sign against CF; SHR: the old sign.
            e.get(if (kind == 0) l_res else lt0);
            e.k64(size - 1);
            e.op(W.i64_shr_u);
            if (kind == 0) {
                e.get(l_cf);
                e.op(W.i64_xor);
            }
            e.k64(11);
            e.op(W.i64_shl);
            e.op(W.i64_or);
        }
        e.set(cm.l_rflags);
        e.x.alu.lazy = .{ .kind = if (is_32) .shift32 else .shift64, .cf_kept = true };
        return;
    }

    exactNow(e);
    if (is_32 and dst == .gpr) {
        e.get(cm.localGpr(dst.gpr));
        e.k64(0xffff_ffff);
        e.op(W.i64_and);
        e.set(cm.localGpr(dst.gpr));
    }
    e.get(cm.localGpr(state.RCX));
    e.k64(sh_mask);
    e.op(W.i64_and);
    e.tee(lt1);
    e.k64(0);
    e.op(W.i64_ne);
    e.open(W.@"if", W.void_t);

    getAluDest(e, dst, size);
    e.set(lt0);

    switch (kind) {
        0 => {
            e.get(lt0);
            e.k64(size);
            e.get(lt1);
            e.op(W.i64_sub);
            e.op(W.i64_shr_u);
            e.k64(1);
            e.op(W.i64_and);
            e.set(l_cf);
            e.get(lt0);
            e.get(lt1);
            e.op(W.i64_shl);
        },
        1 => {
            e.get(lt0);
            e.get(lt1);
            e.k64(1);
            e.op(W.i64_sub);
            e.op(W.i64_shr_u);
            e.k64(1);
            e.op(W.i64_and);
            e.set(l_cf);
            e.get(lt0);
            e.get(lt1);
            e.op(W.i64_shr_u);
        },
        else => {
            e.get(lt0);
            e.get(lt1);
            e.k64(1);
            e.op(W.i64_sub);
            e.op(W.i64_shr_u);
            e.k64(1);
            e.op(W.i64_and);
            e.set(l_cf);
            e.get(lt0);
            if (is_32) {
                e.op(W.i32_wrap);
                e.get(lt1);
                e.op(W.i32_wrap);
                e.op(W.i32_shr_s);
                e.op(W.i64_ext_u);
            } else {
                e.get(lt1);
                e.op(W.i64_shr_s);
            }
        },
    }
    if (is_32) {
        e.k64(0xffff_ffff);
        e.op(W.i64_and);
    }
    e.tee(l_res);
    setAluDest(e, dst, size);

    e.get(cm.l_rflags);
    e.k64(mask_6flags);
    e.op(W.i64_and);
    e.get(l_cf);
    e.op(W.i64_or);

    if (kind == 0) {
        e.get(l_res);
        e.k64(if (is_32) 31 else 63);
        e.op(W.i64_shr_u);
        e.k64(1);
        e.op(W.i64_and);
        e.get(l_cf);
        e.op(W.i64_xor);
        e.k64(11);
        e.op(W.i64_shl);
        e.k64(0);
        e.get(lt1);
        e.k64(1);
        e.op(W.i64_eq);
        e.op(W.select);
        e.op(W.i64_or);
    } else if (kind == 1) {
        e.get(lt0);
        e.k64(if (is_32) 31 else 63);
        e.op(W.i64_shr_u);
        e.k64(1);
        e.op(W.i64_and);
        e.k64(11);
        e.op(W.i64_shl);
        e.k64(0);
        e.get(lt1);
        e.k64(1);
        e.op(W.i64_eq);
        e.op(W.select);
        e.op(W.i64_or);
    }

    emitPzs(e, l_res, size);

    e.set(cm.l_rflags);
    e.close();
}

fn emitRotate(e: *Emit, dst: AluDest, right: bool, size: u8, immediate: ?u64) void {
    // A rotate changes only CF/OF. Materialize preceding lazy arithmetic
    // flags before reusing its temporaries or overwriting the destination.
    exactNow(e);
    const narrow = size == 32;
    if (immediate) |count| {
        e.k64(count);
    } else {
        e.get(cm.localGpr(state.RCX));
        e.k64(if (narrow) 31 else 63);
        e.op(W.i64_and);
    }
    e.set(lt1);
    switch (dst) {
        .gpr => |reg| e.get(cm.localGpr(reg)),
        .value => |local| e.get(local),
    }
    if (narrow) e.op(W.i32_wrap);
    e.get(lt1);
    if (narrow) e.op(W.i32_wrap);
    e.op(if (narrow) (if (right) W.i32_rotr else W.i32_rotl) else (if (right) W.i64_rotr else W.i64_rotl));
    if (narrow) e.op(W.i64_ext_u);
    e.tee(l_res);
    switch (dst) {
        .gpr => |reg| e.set(cm.localGpr(reg)),
        .value => |local| e.set(local),
    }

    // Even a zero-count 32-bit rotate zero-extends its destination; it
    // leaves every flag unchanged. The immediate decoder folds that case.
    if (immediate == null) {
        e.get(lt1);
        e.op(W.i64_eqz);
        e.op(W.i32_eqz);
        e.open(W.@"if", W.void_t);
    }
    e.get(l_res);
    if (right) {
        e.k64(size - 1);
        e.op(W.i64_shr_u);
    }
    e.k64(1);
    e.op(W.i64_and);
    e.set(l_cf);
    e.get(cm.l_rflags);
    e.k64(~@as(u64, state.CF | state.OF));
    e.op(W.i64_and);
    e.get(l_cf);
    e.op(W.i64_or);
    e.set(cm.l_rflags);

    if (immediate == null or immediate.? == 1) {
        if (immediate == null) {
            e.get(lt1);
            e.k64(1);
            e.op(W.i64_eq);
            e.open(W.@"if", W.void_t);
        }
        e.get(l_res);
        e.k64(size - 1);
        e.op(W.i64_shr_u);
        if (right) {
            e.get(l_res);
            e.k64(size - 2);
            e.op(W.i64_shr_u);
        } else {
            e.get(l_cf);
        }
        e.op(W.i64_xor);
        e.k64(1);
        e.op(W.i64_and);
        e.k64(11);
        e.op(W.i64_shl);
        e.get(cm.l_rflags);
        e.op(W.i64_or);
        e.set(cm.l_rflags);
        if (immediate == null) e.close();
    }
    if (immediate == null) e.close();
}

/// Before INC or DEC: the current CF into l_rflags, where the op keeps it.
pub fn keepCf(e: *Emit) void {
    if (e.x.alu.dead) return;
    if (e.x.alu.cf_only) {
        // INC/DEC preserve CF and only write OF/SF/ZF/AF/PF, which are dead.
        e.x.alu.inc_cf_only = true;
        e.x.alu.dead = true;
        e.x.alu.cf_only = false;
        return;
    }
    if (e.x.alu.lazy.kind == .dynamic) return jit.flags.carryOnly(e);
    if (!e.x.alu.lazy.cf_kept and e.x.alu.lazy.kind != .exact) {
        pushCf(e);
        e.op(W.i64_ext_u);
        e.set(lt0);
        e.get(cm.l_rflags);
        e.k64(~@as(u64, state.CF));
        e.op(W.i64_and);
        e.get(lt0);
        e.op(W.i64_or);
        e.set(cm.l_rflags);
    }
}

/// After INC's or DEC's add or sub: CF is the one `keepCf` left.
pub fn keptCf(e: *Emit) void {
    if (e.x.alu.inc_cf_only) {
        e.x.alu.inc_cf_only = false;
        e.x.alu.dead = false;
        return;
    }
    std.debug.assert(e.x.alu.dead or !e.x.alu.lazy.res_lazy);
    e.x.alu.lazy.cf_kept = true;
}

/// The 128-bit product of lt0 and lt1 (unsigned, or signed): the low half
/// in lo_out, the high half on the stack.
fn mulWide64(e: *Emit, signed: bool, lo_out: u32) void {
    e.get(lt0);
    e.get(lt1);
    e.op(W.i64_mul);
    e.set(lo_out);

    e.get(lt0);
    e.k64(0xffff_ffff);
    e.op(W.i64_and);
    e.set(lt2);
    e.get(lt0);
    e.k64(32);
    e.op(W.i64_shr_u);
    e.set(lt3);
    e.get(lt1);
    e.k64(0xffff_ffff);
    e.op(W.i64_and);
    e.set(lt4);
    e.get(lt1);
    e.k64(32);
    e.op(W.i64_shr_u);
    e.set(lt5);

    e.get(lt2);
    e.get(lt4);
    e.op(W.i64_mul);
    e.k64(32);
    e.op(W.i64_shr_u);

    e.get(lt2);
    e.get(lt5);
    e.op(W.i64_mul);
    e.tee(lt6);
    e.k64(0xffff_ffff);
    e.op(W.i64_and);
    e.op(W.i64_add);

    e.get(lt3);
    e.get(lt4);
    e.op(W.i64_mul);
    e.tee(lt7);
    e.k64(0xffff_ffff);
    e.op(W.i64_and);
    e.op(W.i64_add);
    e.k64(32);
    e.op(W.i64_shr_u);

    e.get(lt6);
    e.k64(32);
    e.op(W.i64_shr_u);
    e.op(W.i64_add);

    e.get(lt7);
    e.k64(32);
    e.op(W.i64_shr_u);
    e.op(W.i64_add);

    e.get(lt3);
    e.get(lt5);
    e.op(W.i64_mul);
    e.op(W.i64_add);
    if (!signed) return;
    e.get(lt0);
    e.k64(63);
    e.op(W.i64_shr_s);
    e.get(lt1);
    e.op(W.i64_and);
    e.op(W.i64_sub);

    e.get(lt1);
    e.k64(63);
    e.op(W.i64_shr_s);
    e.get(lt0);
    e.op(W.i64_and);
    e.op(W.i64_sub);
}

/// MUL or IMUL with one operand (size 32 or 64): RDX:RAX = RAX * b_local;
/// CF and OF tell whether RDX holds more than the sign or zero extension.
/// BSF (d_rev bit 4 clear) or BSR into r(d_rev & 15) from local `src`
/// (opexec.zig execBitScan): only ZF changes.
pub fn emitBitScan(e: *Emit, d_rev: u8, src: u32, size: u8) void {
    const dst = cm.localGpr(d_rev & 15);
    keepFlags(e);
    e.get(src);
    if (size == 32) {
        e.k64(0xffff_ffff);
        e.op(W.i64_and);
    }
    e.tee(lt0);
    e.op(W.i64_eqz);
    e.open(W.@"if", W.void_t);
    e.get(cm.l_rflags);
    e.k64(state.ZF);
    e.op(W.i64_or);
    e.set(cm.l_rflags);
    if (size == 32) {
        e.get(dst);
        e.k64(0xffff_ffff);
        e.op(W.i64_and);
        e.set(dst);
    }
    e.op(W.@"else");
    e.get(cm.l_rflags);
    e.k64(~state.ZF);
    e.op(W.i64_and);
    e.set(cm.l_rflags);
    if (d_rev & 16 != 0) {
        e.k64(63);
        e.get(lt0);
        e.op(W.i64_clz);
        e.op(W.i64_sub);
    } else {
        e.get(lt0);
        e.op(W.i64_ctz);
    }
    e.set(dst);
    e.close();
}

/// MULX: hi_reg, lo_reg = RDX * local b_local (hi written last). The flags
/// stay as they are, lazy ones too: the product uses none of their locals.
pub fn emitMulx(e: *Emit, hi_reg: u8, lo_reg: u8, b_local: u32, size: u8) void {
    const m = widthMask(size);
    e.get(cm.localGpr(state.RDX));
    if (size == 32) {
        e.k64(m);
        e.op(W.i64_and);
        e.get(b_local);
        e.k64(m);
        e.op(W.i64_and);
        e.op(W.i64_mul);
        e.tee(lt0);
        e.k64(m);
        e.op(W.i64_and);
        e.set(cm.localGpr(lo_reg));
        e.get(lt0);
        e.k64(32);
        e.op(W.i64_shr_u);
        e.set(cm.localGpr(hi_reg));
        return;
    }
    e.set(lt0);
    e.get(b_local);
    e.set(lt1);
    mulWide64(e, false, cm.l_u + 5);
    e.set(cm.l_u + 4);
    e.get(cm.l_u + 5);
    e.set(cm.localGpr(lo_reg));
    e.get(cm.l_u + 4);
    e.set(cm.localGpr(hi_reg));
}

pub fn emitMulAcc(e: *Emit, signed: bool, size: u8, b_local: u32) void {
    keepFlags(e);
    const rax = cm.localGpr(state.RAX);
    const rdx = cm.localGpr(state.RDX);
    if (size == 32) {
        for ([_]u32{ rax, b_local }) |l| {
            e.get(l);
            if (signed) {
                e.op(W.i32_wrap);
                e.op(W.i64_ext_s);
            } else {
                e.k64(0xffff_ffff);
                e.op(W.i64_and);
            }
        }
        e.op(W.i64_mul);
        e.tee(lt0);
        e.k64(0xffff_ffff);
        e.op(W.i64_and);
        e.set(rax);
        e.get(lt0);
        e.k64(32);
        e.op(W.i64_shr_u);
        e.set(rdx);
        if (e.x.alu.dead) return;
        e.get(lt0);
        if (signed) {
            e.get(lt0);
            e.op(W.i32_wrap);
            e.op(W.i64_ext_s);
            e.op(W.i64_ne);
        } else {
            e.k64(32);
            e.op(W.i64_shr_u);
            e.k64(0);
            e.op(W.i64_ne);
        }
    } else {
        e.get(rax);
        e.set(lt0);
        e.get(b_local);
        e.set(lt1);
        mulWide64(e, signed, l_res);
        if (e.x.alu.dead) {
            e.set(rdx);
            e.get(l_res);
            e.set(rax);
            return;
        }
        e.tee(rdx);
        if (signed) {
            e.get(l_res);
            e.k64(63);
            e.op(W.i64_shr_s);
        } else e.k64(0);
        e.op(W.i64_ne);
        e.get(l_res);
        e.set(rax);
    }
    e.op(W.i64_ext_u);
    e.set(lt2);
    e.get(cm.l_rflags);
    e.k64(~(state.CF | state.OF));
    e.op(W.i64_and);
    e.get(lt2);
    e.op(W.i32_wrap);
    e.open(W.@"if", W.i64_t);
    e.k64(state.CF | state.OF);
    e.op(W.@"else");
    e.k64(0);
    e.close();
    e.op(W.i64_or);
    e.set(cm.l_rflags);
}

/// IMUL dst, a, b: b an immediate, a GPR or (b_local) a loaded operand.
pub fn emitImulSigned(e: *Emit, dst_reg: u8, a_reg: u8, b_imm: ?u64, b_reg: u8, size: u8) void {
    emitImulFrom(e, dst_reg, a_reg, b_imm, cm.localGpr(b_reg), size);
}

pub fn emitImulFrom(e: *Emit, dst_reg: u8, a_reg: u8, b_imm: ?u64, b_local: u32, size: u8) void {
    emitImulLocal(e, dst_reg, cm.localGpr(a_reg), b_imm, b_local, size);
}

/// IMUL of local `a_local` by b_imm or local `b_local` into dst_reg.
pub fn emitImulLocal(e: *Emit, dst_reg: u8, a_local: u32, b_imm: ?u64, b_local: u32, size: u8) void {
    if (e.x.alu.dead) {
        e.get(a_local);
        if (size == 32) e.op(W.i32_wrap);
        if (b_imm) |iv| {
            if (size == 32) e.k32(@truncate(@as(i64, @bitCast(iv)))) else e.k64(iv);
        } else {
            e.get(b_local);
            if (size == 32) e.op(W.i32_wrap);
        }
        e.op(if (size == 32) i32_mul else W.i64_mul);
        if (size == 32) e.op(W.i64_ext_u);
        e.set(cm.localGpr(dst_reg));
        return;
    }
    exactNow(e);
    if (size == 32) {
        e.get(a_local);
        e.op(W.i32_wrap);
        e.op(W.i64_ext_s);
        if (b_imm) |iv| {
            const iv32: i32 = @truncate(@as(i64, @bitCast(iv)));
            e.k64(@bitCast(@as(i64, iv32)));
        } else {
            e.get(b_local);
            e.op(W.i32_wrap);
            e.op(W.i64_ext_s);
        }
        e.op(W.i64_mul);
        e.tee(lt0);
        e.op(W.i32_wrap);
        e.op(W.i64_ext_u);
        e.set(cm.localGpr(dst_reg));

        e.get(cm.l_rflags);
        e.k64(~(state.CF | state.OF));
        e.op(W.i64_and);
        e.k64(state.CF | state.OF);
        e.k64(0);
        e.get(lt0);
        e.get(lt0);
        e.op(W.i32_wrap);
        e.op(W.i64_ext_s);
        e.op(W.i64_ne);
        e.op(W.select);
        e.op(W.i64_or);
        e.set(cm.l_rflags);
        return;
    }

    e.get(a_local);
    e.set(lt0);
    if (b_imm) |iv| e.k64(iv) else e.get(b_local);
    e.set(lt1);

    mulWide64(e, true, l_res);
    e.get(l_res);
    e.k64(63);
    e.op(W.i64_shr_s);
    e.op(W.i64_ne);
    e.op(W.i64_ext_u);
    e.set(lt2);

    e.get(l_res);
    e.set(cm.localGpr(dst_reg));

    e.get(cm.l_rflags);
    e.k64(~(state.CF | state.OF));
    e.op(W.i64_and);
    e.get(lt2);
    e.op(W.i32_wrap);
    e.open(W.@"if", W.i64_t);
    e.k64(state.CF | state.OF);
    e.op(W.@"else");
    e.k64(0);
    e.close();
    e.op(W.i64_or);
    e.set(cm.l_rflags);
}

pub fn emit(e: *Emit, o: Op, at: At) void {
    _ = at;
    switch (o.h) {
        .nop => {},
        .mov_rr => {
            cm.getGprCode(e, o.e);
            cm.setGprSized(e, o.d, o.sz);
        },
        .mov_ri => {
            e.k64(if (o.sz == 32) (o.imm & 0xffff_ffff) else o.imm);
            if (o.sz < 32) cm.setGprSized(e, o.d, o.sz) else e.set(cm.localGpr(o.d));
        },
        .movzx_rr => {
            cm.getGprCode(e, o.e);
            e.k64(if (o.aux == 8) 0xff else 0xffff);
            e.op(W.i64_and);
            e.set(cm.localGpr(o.d));
        },
        .movsx_rr => {
            cm.getGprCode(e, o.e);
            if (o.aux == 8) {
                e.op(W.i32_wrap);
                e.k32(24);
                e.op(W.i32_shl);
                e.k32(24);
                e.op(W.i32_shr_s);
                e.op(W.i64_ext_s);
            } else if (o.aux == 16) {
                e.op(W.i32_wrap);
                e.k32(16);
                e.op(W.i32_shl);
                e.k32(16);
                e.op(W.i32_shr_s);
                e.op(W.i64_ext_s);
            } else {
                e.op(W.i32_wrap);
                e.op(W.i64_ext_s);
            }
            cm.setGprSized(e, o.d, o.sz);
        },
        .alu_rr => {
            if (o.sz == 8 and o.e >= 16) {
                cm.getGprCode(e, o.e);
                e.set(lt5);
                emitAluCore(e, @truncate(o.aux), o.sz, o.d, null, lt5);
            } else emitAluCore(e, @truncate(o.aux), o.sz, o.d, null, cm.localGpr(o.e));
        },
        .alu_ri => emitAluCore(e, @truncate(o.aux), o.sz, o.d, o.imm, 0),
        .test_rr, .test_ri => {
            if (e.x.alu.dead) return;
            if (o.h == .test_rr and o.d == o.e and o.sz >= 32) {
                getSized(e, o.d, o.sz);
            } else if (o.h == .test_ri) {
                binary(e, 4, o.sz, .{ .dst = .{ .gpr = o.d } }, o.imm, 0);
            } else {
                var b = cm.localGpr(o.e & 15);
                if (o.sz == 8 and o.e >= 16) {
                    cm.getGprCode(e, o.e);
                    b = lt5;
                    e.set(b);
                }
                binary(e, 4, o.sz, .{ .dst = .{ .gpr = o.d } }, null, b);
            }
            e.set(l_res);
            e.x.alu.lazy = .{ .kind = aluKind(.logic, o.sz) };
        },
        .shift_ri => emitShiftCnt(e, o.d, o.aux, o.sz, o.imm),
        .shift_rc => emitShiftCnt(e, o.d, o.aux, o.sz, null),
        .imul_rr => emitImulSigned(e, o.d, o.d, null, o.e, o.sz),
        .imul_ri => emitImulSigned(e, o.d, o.e, o.imm, 0, o.sz),
        .mul_r => emitMulAcc(e, o.d != 0, o.sz, cm.localGpr(o.e)),
        .neg_not_r, .inc_dec_r => if (o.sz < 32) {
            // 8- and 16-bit registers (an 8-bit register code in d): the
            // memory forms' sequence on the register's value.
            const kind: u2 = if (o.h == .neg_not_r) (if (o.aux == 0) 2 else 3) else @intCast(o.aux);
            cm.getGprCode(e, o.d);
            e.k64(widthMask(o.sz));
            e.op(W.i64_and);
            e.set(cm.l_u);
            jit.mem.unaryLocal(e, kind, o.sz, cm.l_u, cm.l_u + 2);
            e.get(cm.l_u);
            cm.setGprSized(e, o.d, o.sz);
        } else if (o.h == .neg_not_r) emitNegNot(e, o) else emitIncDec(e, o),
        .cmov_rr => {
            e.get(cm.localGpr(o.e));
            e.get(cm.localGpr(o.d));
            cond(e, @truncate(o.aux));
            e.op(W.select);
            cm.setGprSized(e, o.d, o.sz);
        },
        .setcc_r => {
            cond(e, @truncate(o.aux));
            e.op(W.i64_ext_u);
            cm.setGpr8Code(e, o.d, lt0);
        },
        .bit_r => emitBit(e, o),
        .shd_r => emitShd(e, o),
        .bscan_r => emitBitScan(e, o.d, cm.localGpr(o.e & 15), o.sz),
        else => unreachable,
    }
}

/// SHLD/SHRD between registers (opexec.zig execShd): the flags exact.
fn emitShd(e: *Emit, o: Op) void {
    const size: u8 = o.sz;
    const m = widthMask(size);
    const shrd = o.aux & 1 != 0;
    const cl = o.aux & 2 != 0;
    const cnt = lt2;
    keepFlags(e);
    if (cl) {
        e.get(cm.localGpr(state.RCX));
        e.k64(if (size == 64) 63 else 31);
        e.op(W.i64_and);
        e.tee(cnt);
        e.op(W.i64_eqz);
        e.open(W.@"if", W.void_t);
        if (size == 32) {
            e.get(cm.localGpr(o.d));
            e.k64(m);
            e.op(W.i64_and);
            e.set(cm.localGpr(o.d));
        }
        e.op(W.@"else");
    } else {
        e.k64(o.imm);
        e.set(cnt);
    }
    e.get(cm.localGpr(o.d));
    if (size == 32) {
        e.k64(m);
        e.op(W.i64_and);
    }
    e.set(lt0);
    e.get(cm.localGpr(o.e));
    if (size == 32) {
        e.k64(m);
        e.op(W.i64_and);
    }
    e.set(lt1);
    // res = dst << cnt | src >> (size - cnt) (SHRD: the shifts swapped)
    e.get(lt0);
    e.get(cnt);
    e.op(if (shrd) W.i64_shr_u else W.i64_shl);
    e.get(lt1);
    e.k64(size);
    e.get(cnt);
    e.op(W.i64_sub);
    e.op(if (shrd) W.i64_shl else W.i64_shr_u);
    e.op(W.i64_or);
    if (size == 32) {
        e.k64(m);
        e.op(W.i64_and);
    }
    e.tee(l_res);
    e.set(cm.localGpr(o.d));
    if (e.x.alu.dead) {
        if (cl) e.close();
        return;
    }
    // CF: the last bit shifted out of dst
    e.get(cm.l_rflags);
    e.k64(mask_6flags);
    e.op(W.i64_and);
    e.get(lt0);
    if (shrd) {
        e.get(cnt);
        e.k64(1);
        e.op(W.i64_sub);
    } else {
        e.k64(size);
        e.get(cnt);
        e.op(W.i64_sub);
    }
    e.op(W.i64_shr_u);
    e.k64(1);
    e.op(W.i64_and);
    e.op(W.i64_or);
    // ZF, SF, PF
    e.get(l_res);
    e.op(W.i64_eqz);
    e.op(W.i64_ext_u);
    e.k64(6);
    e.op(W.i64_shl);
    e.op(W.i64_or);
    e.get(l_res);
    e.k64(size - 1);
    e.op(W.i64_shr_u);
    e.k64(7);
    e.op(W.i64_shl);
    e.op(W.i64_or);
    e.get(l_res);
    e.k64(0xff);
    e.op(W.i64_and);
    e.op(W.i64_popcnt);
    e.k64(1);
    e.op(W.i64_and);
    e.op(W.i64_eqz);
    e.op(W.i64_ext_u);
    e.k64(2);
    e.op(W.i64_shl);
    e.op(W.i64_or);
    // OF: a count of 1 that changed the sign
    if (cl or o.imm == 1) {
        e.get(lt0);
        e.get(l_res);
        e.op(W.i64_xor);
        e.k64(size - 1);
        e.op(W.i64_shr_u);
        if (cl) {
            e.get(cnt);
            e.k64(1);
            e.op(W.i64_eq);
            e.op(W.i64_ext_u);
            e.op(W.i64_and);
        }
        e.k64(11);
        e.op(W.i64_shl);
        e.op(W.i64_or);
    }
    e.set(cm.l_rflags);
    if (cl) e.close();
}

fn emitNegNot(e: *Emit, o: Op) void {
    if (o.aux == 0) {
        binary(e, 6, o.sz, .{ .dst = .{ .gpr = o.d } }, std.math.maxInt(u64), 0);
        e.set(cm.localGpr(o.d));
    } else {
        e.k64(0);
        e.set(l_lhs);
        e.get(cm.localGpr(o.d));
        e.set(l_rhs);
        binary(e, 5, o.sz, .{ .local = l_lhs }, null, l_rhs);
        e.tee(l_res);
        e.set(cm.localGpr(o.d));
        e.x.alu.lazy = .{ .kind = aluKind(.sub, o.sz) };
    }
}

fn emitIncDec(e: *Emit, o: Op) void {
    keepCf(e);
    emitAluCore(e, if (o.aux != 0) 5 else 0, o.sz, o.d, 1, 0);
    keptCf(e);
}

/// BEXTR (opexec.zig execBitSrc): (src >> start) & ((1 << len) - 1), 0
/// when start >= the size; ZF from the result, CF and OF clear.
fn emitBextr(e: *Emit, o: Op, src: u32) void {
    keepFlags(e);
    const size: u64 = o.sz;
    const m = widthMask(o.sz);
    // lt0 start, lt1 length, lt2 result (src read before any write)
    e.get(cm.localGpr(o.e >> 4));
    e.set(lt1);
    e.get(lt1);
    e.k64(0xff);
    e.op(W.i64_and);
    e.set(lt0);
    e.get(lt1);
    e.k64(8);
    e.op(W.i64_shr_u);
    e.k64(0xff);
    e.op(W.i64_and);
    e.set(lt1);
    e.get(src);
    e.k64(m);
    e.op(W.i64_and);
    e.get(lt0);
    e.op(W.i64_shr_u);
    e.k64(std.math.maxInt(u64));
    e.k64(1);
    e.get(lt1);
    e.op(W.i64_shl);
    e.k64(1);
    e.op(W.i64_sub);
    e.get(lt1);
    e.k64(64);
    e.op(W.i64_ge_u);
    e.op(W.select);
    e.op(W.i64_and);
    e.k64(0);
    e.get(lt0);
    e.k64(size);
    e.op(W.i64_lt_u);
    e.op(W.select);
    e.tee(lt2);
    e.set(cm.localGpr(o.d));
    if (e.x.alu.dead) return;

    e.get(cm.l_rflags);
    e.k64(~(state.CF | state.OF | state.ZF));
    e.op(W.i64_and);
    e.get(lt2);
    e.op(W.i64_eqz);
    e.op(W.i64_ext_u);
    e.k64(6);
    e.op(W.i64_shl);
    e.op(W.i64_or);
    e.set(cm.l_rflags);
}

/// PDEP / PEXT (opexec.zig execBitSrc): a loop over the mask's set bits.
fn emitDepExt(e: *Emit, o: Op, src: u32) void {
    const bk: ops.BitKind = @enumFromInt(o.aux);
    const m = widthMask(o.sz);
    // lt0 the source, lt1 the mask left, lt2 the moving bit, lt3 the result
    e.get(cm.localGpr(o.e >> 4));
    e.k64(m);
    e.op(W.i64_and);
    e.set(lt0);
    e.get(src);
    e.k64(m);
    e.op(W.i64_and);
    e.set(lt1);
    e.k64(1);
    e.set(lt2);
    e.k64(0);
    e.set(lt3);
    e.open(W.block, W.void_t);
    e.open(W.loop, W.void_t);
    e.get(lt1);
    e.op(W.i64_eqz);
    e.op(W.br_if);
    e.uleb(1);
    e.get(lt3);
    // PDEP: the mask's lowest bit if the source's moving bit is set;
    // PEXT: the moving bit if the source has the mask's lowest bit
    if (bk == .pdep) {
        e.get(lt1);
        e.k64(0);
        e.get(lt1);
        e.op(W.i64_sub);
        e.op(W.i64_and);
        e.k64(0);
        e.get(lt0);
        e.get(lt2);
    } else {
        e.get(lt2);
        e.k64(0);
        e.get(lt0);
        e.get(lt1);
        e.k64(0);
        e.get(lt1);
        e.op(W.i64_sub);
        e.op(W.i64_and);
    }
    e.op(W.i64_and);
    e.k64(0);
    e.op(W.i64_ne);
    e.op(W.select);
    e.op(W.i64_or);
    e.set(lt3);
    e.get(lt2);
    e.k64(1);
    e.op(W.i64_shl);
    e.set(lt2);
    e.get(lt1);
    e.get(lt1);
    e.k64(1);
    e.op(W.i64_sub);
    e.op(W.i64_and);
    e.set(lt1);
    e.op(W.br);
    e.uleb(0);
    e.close();
    e.close();
    e.get(lt3);
    e.set(cm.localGpr(o.d));
}

fn emitBit(e: *Emit, o: Op) void {
    emitBitSrc(e, o, cm.localGpr(o.e & 0xf));
}

/// bit_r `o` with its r/m source in local `src` (bit_m: the memory operand).
pub fn emitBitSrc(e: *Emit, o: Op, src: u32) void {
    const bk: ops.BitKind = @enumFromInt(o.aux);
    const is_32 = o.sz == 32;
    const s1_reg: u8 = o.e >> 4;
    switch (bk) {
        .bswap => {
            e.get(cm.localGpr(o.d));
            e.set(lt0);
            if (is_32) {
                e.k64(0);
                for (0..4) |i| {
                    e.get(lt0);
                    if (i > 0) {
                        e.k64(i * 8);
                        e.op(W.i64_shr_u);
                    }
                    e.k64(0xff);
                    e.op(W.i64_and);
                    if (3 - i > 0) {
                        e.k64((3 - i) * 8);
                        e.op(W.i64_shl);
                    }
                    e.op(W.i64_or);
                }
                e.set(cm.localGpr(o.d));
            } else {
                e.k64(0);
                for (0..8) |i| {
                    e.get(lt0);
                    if (i > 0) {
                        e.k64(i * 8);
                        e.op(W.i64_shr_u);
                    }
                    e.k64(0xff);
                    e.op(W.i64_and);
                    if (7 - i > 0) {
                        e.k64((7 - i) * 8);
                        e.op(W.i64_shl);
                    }
                    e.op(W.i64_or);
                }
                e.set(cm.localGpr(o.d));
            }
        },
        .popcnt => {
            keepFlags(e);
            e.get(src);
            if (is_32) {
                e.op(W.i32_wrap);
                e.op(W.i32_popcnt);
                e.op(W.i64_ext_u);
            } else {
                e.op(W.i64_popcnt);
            }
            e.tee(lt0);
            e.set(cm.localGpr(o.d));
            if (e.x.alu.dead) return;

            e.get(cm.l_rflags);
            e.k64(mask_6flags);
            e.op(W.i64_and);
            e.get(lt0);
            e.op(W.i64_eqz);
            e.op(W.i64_ext_u);
            e.k64(6);
            e.op(W.i64_shl);
            e.op(W.i64_or);
            e.set(cm.l_rflags);
        },
        .lzcnt, .tzcnt => {
            keepFlags(e);
            e.get(src);
            if (is_32) {
                e.k64(0xffff_ffff);
                e.op(W.i64_and);
            }
            e.tee(lt0);
            if (is_32) {
                e.op(W.i32_wrap);
                e.op(if (bk == .lzcnt) W.i32_clz else W.i32_ctz);
                e.op(W.i64_ext_u);
            } else {
                e.op(if (bk == .lzcnt) W.i64_clz else W.i64_ctz);
            }
            e.tee(lt1);
            e.set(cm.localGpr(o.d));
            if (e.x.alu.dead) return;

            e.get(cm.l_rflags);
            e.k64(~(state.CF | state.ZF));
            e.op(W.i64_and);
            e.get(lt0);
            e.op(W.i64_eqz);
            e.op(W.i64_ext_u);
            e.op(W.i64_or);
            e.get(lt1);
            e.op(W.i64_eqz);
            e.op(W.i64_ext_u);
            e.k64(6);
            e.op(W.i64_shl);
            e.op(W.i64_or);
            e.set(cm.l_rflags);
        },
        .andn => {
            keepFlags(e);
            e.get(cm.localGpr(s1_reg));
            e.k64(std.math.maxInt(u64));
            e.op(W.i64_xor);
            e.get(src);
            e.op(W.i64_and);
            if (is_32) {
                e.k64(0xffff_ffff);
                e.op(W.i64_and);
            }
            e.tee(lt0);
            e.set(cm.localGpr(o.d));
            if (e.x.alu.dead) return;

            e.get(cm.l_rflags);
            e.k64(~(state.CF | state.OF | state.ZF | state.SF));
            e.op(W.i64_and);
            e.get(lt0);
            e.op(W.i64_eqz);
            e.op(W.i64_ext_u);
            e.k64(6);
            e.op(W.i64_shl);
            e.op(W.i64_or);
            e.get(lt0);
            e.k64(if (is_32) 24 else 56);
            e.op(W.i64_shr_u);
            e.k64(0x80);
            e.op(W.i64_and);
            e.op(W.i64_or);
            e.set(cm.l_rflags);
        },
        .mulx => emitMulx(e, o.d, o.e >> 4, src, o.sz),
        .bextr => emitBextr(e, o, src),
        .pdep, .pext => emitDepExt(e, o, src),
        .bzhi => {
            // res = src & (index < size ? (1 << index) - 1 : ~0), CF when
            // index >= size (opexec.zig execBit).
            keepFlags(e);
            e.get(cm.localGpr(s1_reg));
            e.k64(0xff);
            e.op(W.i64_and);
            e.set(lt0);
            e.get(src);
            e.k64(1);
            e.get(lt0);
            e.op(W.i64_shl);
            e.k64(1);
            e.op(W.i64_sub);
            e.k64(std.math.maxInt(u64));
            e.get(lt0);
            e.k64(if (is_32) 32 else 64);
            e.op(W.i64_lt_u);
            e.op(W.select);
            e.op(W.i64_and);
            if (is_32) {
                e.k64(0xffff_ffff);
                e.op(W.i64_and);
            }
            e.tee(lt1);
            e.set(cm.localGpr(o.d));
            if (e.x.alu.dead) return;

            e.get(cm.l_rflags);
            e.k64(~(state.CF | state.OF | state.ZF | state.SF));
            e.op(W.i64_and);
            e.get(lt0);
            e.k64(if (is_32) 32 else 64);
            e.op(W.i64_ge_u);
            e.op(W.i64_ext_u);
            e.op(W.i64_or);
            e.get(lt1);
            e.op(W.i64_eqz);
            e.op(W.i64_ext_u);
            e.k64(6);
            e.op(W.i64_shl);
            e.op(W.i64_or);
            e.get(lt1);
            e.k64(if (is_32) 24 else 56);
            e.op(W.i64_shr_u);
            e.k64(0x80);
            e.op(W.i64_and);
            e.op(W.i64_or);
            e.set(cm.l_rflags);
        },
        .shlx, .shrx, .sarx => {
            e.get(src);
            if (is_32) {
                e.op(W.i32_wrap);
                e.get(cm.localGpr(s1_reg));
                e.op(W.i32_wrap);
                e.op(if (bk == .shlx) W.i32_shl else if (bk == .shrx) W.i32_shr_u else W.i32_shr_s);
                e.op(W.i64_ext_u);
            } else {
                e.get(cm.localGpr(s1_reg));
                e.op(if (bk == .shlx) W.i64_shl else if (bk == .shrx) W.i64_shr_u else W.i64_shr_s);
            }
            e.set(cm.localGpr(o.d));
        },
        .rorx => {
            e.get(src);
            if (is_32) {
                e.op(W.i32_wrap);
                e.k32(@intCast(o.imm & 31));
                e.op(W.i32_rotr);
                e.op(W.i64_ext_u);
            } else {
                e.k64(o.imm & 63);
                e.op(W.i64_rotr);
            }
            e.set(cm.localGpr(o.d));
        },
        .blsi, .blsmsk, .blsr => {
            keepFlags(e);
            e.get(src);
            if (is_32) {
                e.k64(0xffff_ffff);
                e.op(W.i64_and);
            }
            e.tee(lt0);
            if (bk == .blsr) {
                e.get(lt0);
                e.k64(1);
                e.op(W.i64_sub);
                e.op(W.i64_and);
            } else if (bk == .blsmsk) {
                e.get(lt0);
                e.k64(1);
                e.op(W.i64_sub);
                e.op(W.i64_xor);
            } else {
                e.k64(0);
                e.get(lt0);
                e.op(W.i64_sub);
                e.op(W.i64_and);
            }
            if (is_32) {
                e.k64(0xffff_ffff);
                e.op(W.i64_and);
            }
            e.tee(lt1);
            e.set(cm.localGpr(o.d));
            if (e.x.alu.dead) return;

            e.get(cm.l_rflags);
            e.k64(~(state.CF | state.OF | state.ZF | state.SF));
            e.op(W.i64_and);
            e.get(lt0);
            e.op(if (bk == .blsi) W.i64_eqz else W.i64_eqz);
            if (bk == .blsi) e.op(W.i32_eqz);
            e.op(W.i64_ext_u);
            e.op(W.i64_or);
            e.get(lt1);
            e.op(W.i64_eqz);
            e.op(W.i64_ext_u);
            e.k64(6);
            e.op(W.i64_shl);
            e.op(W.i64_or);
            e.get(lt1);
            e.k64(if (is_32) 24 else 56);
            e.op(W.i64_shr_u);
            e.k64(0x80);
            e.op(W.i64_and);
            e.op(W.i64_or);
            e.set(cm.l_rflags);
        },
    }
}
