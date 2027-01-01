// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
const std = @import("std");
const O = @import("../ops.zig");
const state = @import("../state.zig");
const d = @import("../decode.zig");
const kwemu = @import("../../emu/kwemu.zig");
const jc = @import("../../emu/jitcore.zig");
const tier = @import("../tier.zig");
const cm = @import("common.zig");
const opexec = @import("../opexec.zig");
const Cpu = kwemu.Cpu;
const Block = kwemu.Block;
const H = O.H;
const W = jc.W;

pub const alu = @import("alu.zig");
pub const flags = @import("flags.zig");
pub const mem = @import("mem.zig");
pub const branch = @import("branch.zig");
pub const vec = @import("vec.zig");
pub const x87 = @import("x87.zig");
pub const intx = @import("intx.zig");
pub const xstate = @import("xstate.zig");
pub const string = @import("string.zig");
pub const crc = @import("crc.zig");
pub const lane = @import("lane.zig");

pub const Op = O.Op;
pub const C = jc.Jit(@This());
pub const Emit = C.Emit;

/// The block cache's x86 sets (kwemu.zig `blockSetFor`).
pub const x86_blocks = true;

pub const Use = struct {
    read: u16 = 0,
    write: u16 = 0,
    vread: u16 = 0,
    vwrite: u16 = 0,
    fs_read: bool = false,
    flags_read: bool = false,
    flags_write: bool = false,

    pub fn add(u: *Use, x: Use) void {
        u.read |= x.read;
        u.write |= x.write;
        u.vread |= x.vread;
        u.vwrite |= x.vwrite;
        u.fs_read = u.fs_read or x.fs_read;
        u.flags_read = u.flags_read or x.flags_read;
        u.flags_write = u.flags_write or x.flags_write;
    }

    pub fn with(u: Use, x: Use) Use {
        var r = u;
        r.add(x);
        return r;
    }
};

pub const At = struct {
    k: usize,
    pc: u64,
    b: *const Block,
    self_loop: bool,
};

pub const EmitExt = struct {
    locals_at: usize = 0,
    /// After a `generic` call: what the interpreter may have written, so
    /// that the locals are stale and memory holds the value (reloaded before
    /// the next op of a family or on any exit).
    stale: Stale = .{},
    is_compat: bool = false,
    raw_off: u16 = 0,
    /// FP level of the module (`fpBegin`): 0 per-op guards, 1 MXCSR masked+RNE+PE
    /// with FTZ clear (DAZ either way), 2 also DE/ZE/OE/UE set and DAZ clear.
    fp_level: u8 = 0,
    /// The current member starts with the entry check of `fp_level` (`fpEntry`).
    fp_checked: bool = false,
    alu: alu.Ext = .{},
    flags: flags.Ext = .{},
    mem: mem.Ext = .{},
    branch: branch.Ext = .{},
    vec: vec.Ext = .{},
    x87: x87.Ext = .{},
};

pub const Stale = struct {
    gpr: u16 = 0,
    v: u16 = 0,
    flags: bool = false,
    /// FS base, MXCSR and anything else a family caches.
    other: bool = false,

    pub fn any(s: Stale) bool {
        return s.gpr != 0 or s.v != 0 or s.flags or s.other;
    }
};

/// What a `generic` call may read or write of what compiled code keeps in
/// locals: GPRs, vector registers, flags, the rest (`other`).
pub const Effects = struct {
    gr: u16 = 0xffff,
    gw: u16 = 0xffff,
    vr: u16 = 0xffff,
    vw: u16 = 0xffff,
    fr: bool = true,
    fw: bool = true,
    other: bool = true,
};

pub const Family = enum { alu, mem, branch, vec, intx, none };

pub fn family(h: H) Family {
    return owner[@intFromEnum(h)];
}

const owner: [@typeInfo(H).@"enum".fields.len]Family = blk: {
    var t: [@typeInfo(H).@"enum".fields.len]Family = @splat(.none);
    var seen: [t.len]bool = @splat(false);
    for (.{ .{ Family.alu, alu.kinds }, .{ Family.mem, mem.kinds }, .{ Family.branch, branch.kinds }, .{ Family.vec, vec.kinds }, .{ Family.intx, intx.kinds } }) |fk| {
        for (fk[1]) |h| {
            const i = @intFromEnum(h);
            if (seen[i]) @compileError("op kind in two JIT families: " ++ @tagName(h));
            seen[i] = true;
            t[i] = fk[0];
        }
    }
    for (@typeInfo(H).@"enum".fields, 0..) |f, i| {
        if (!seen[i] and !std.mem.eql(u8, f.name, "generic") and !std.mem.eql(u8, f.name, "step_cross") and !std.mem.eql(u8, f.name, "trap_ill") and !std.mem.eql(u8, f.name, "cross")) {
            @compileError("op kind without a JIT family: " ++ f.name);
        }
    }
    break :blk t;
};

pub fn supported(o: Op) bool {
    return switch (family(o.h)) {
        .alu => alu.supported(o),
        .mem => mem.supported(o),
        .branch => branch.supported(o),
        .vec => vec.supported(o),
        .intx => intx.supported(o),
        .none => (o.h == .generic and jc.table_ok) or o.h == .cross,
    };
}

pub fn usage(o: Op) Use {
    return switch (family(o.h)) {
        .alu => alu.usage(o),
        .mem => mem.usage(o),
        .branch => branch.usage(o),
        .vec => vec.usage(o),
        .none => if (o.h == .cross) crossUse(o) else x87.usage(o) orelse vec.mmx.genericUsage(o) orelse xstate.usage(o) orelse string.usage(o) orelse crc.usage(o) orelse lane.usage(o) orelse .{},
        .intx => intx.usage(o),
    };
}

/// The usage of a cross op's decoded op, which it carries (tier.zig crossOp).
fn crossUse(o: Op) Use {
    return .{
        .read = @truncate(o.imm),
        .write = @truncate(o.imm >> 16),
        .vread = @truncate(o.imm >> 32),
        .vwrite = @truncate(o.imm >> 48),
        .fs_read = o.d & 1 != 0,
        .flags_read = o.d & 2 != 0,
        .flags_write = o.d & 4 != 0,
    };
}

const XTlb = @typeInfo(@FieldType(@FieldType(Cpu, "priv"), "tlb_x")).array.child;
const xtlb_off = jc.priv_off + @offsetOf(@FieldType(Cpu, "priv"), "tlb_x");
const xtlb_sets = @typeInfo(@FieldType(@FieldType(Cpu, "priv"), "tlb_x")).array.len / 2;

/// A cross op: its bytes on the next page, read through that page's
/// exec-TLB entry, must still be the decoded ones (else op k goes back to
/// the decoded executor, which fetches them as the CPU would); then its
/// decoded op runs as any other.
fn crossOp(e: *Emit, o: Op, at: At, raw_off: u16) void {
    const first = e.cpu().opArena(Op) + e.cpu().opIndex(at.b.op);
    const inner = first[o.e];
    const raw: [*]const u8 = @ptrCast(first + at.b.n);
    const tail: [*]const u8 = raw + raw_off + o.sz;
    const n_tail: usize = o.len - o.sz;
    var va2 = (branch.stripKey(at.pc) & ~@as(u64, 0xfff)) +% 4096;
    if (e.x.is_compat) va2 &= 0xffff_ffff;
    const vpn = va2 >> 12;
    const set: u64 = xtlb_off + 2 * (vpn % xtlb_sets) * @sizeOf(XTlb);
    // l_t: whether way 1 holds the page.
    e.get(jc.l_cpu);
    e.addr();
    e.mem(W.i64_load, 3, set + @sizeOf(XTlb) + @offsetOf(XTlb, "tag"));
    e.k64(vpn);
    e.op(W.i64_eq);
    e.op(W.i64_ext_u);
    e.set(cm.l_t);
    e.get(jc.l_cpu);
    e.addr();
    e.mem(W.i64_load, 3, set + @offsetOf(XTlb, "tag"));
    e.k64(vpn);
    e.op(W.i64_eq);
    e.get(cm.l_t);
    e.op(W.i32_wrap);
    e.op(W.i32_or);
    e.op(W.i32_eqz);
    e.open(W.@"if", W.void_t);
    e.handBack(at.k, at.pc);
    e.close();
    // The host address of the next page: va2 + the matching way's add.
    e.get(jc.l_cpu);
    e.addr();
    e.mem(W.i64_load, 3, set + @sizeOf(XTlb) + @offsetOf(XTlb, "add"));
    e.get(jc.l_cpu);
    e.addr();
    e.mem(W.i64_load, 3, set + @offsetOf(XTlb, "add"));
    e.get(cm.l_t);
    e.op(W.i32_wrap);
    e.op(W.select);
    e.k64(va2);
    e.op(W.i64_add);
    e.set(cm.l_t);
    var i: usize = 0;
    while (i < n_tail) : (i += 8) {
        const m: usize = @min(n_tail - i, 8);
        var want: u64 = 0;
        for (0..m) |j| want |= @as(u64, tail[i + j]) << @intCast(8 * j);
        const mask: u64 = if (m == 8) std.math.maxInt(u64) else (@as(u64, 1) << @intCast(8 * m)) - 1;
        e.get(cm.l_t);
        e.addr();
        e.mem(W.i64_load, 0, i);
        if (m != 8) {
            e.k64(mask);
            e.op(W.i64_and);
        }
        e.k64(want);
        e.op(W.i64_ne);
        e.open(W.@"if", W.void_t);
        e.handBack(at.k, at.pc);
        e.close();
    }
    switch (family(inner.h)) {
        .alu => alu.emit(e, inner, at),
        .mem => if (!e.simd and (inner.h == .load_v or inner.h == .store_v)) e.handBack(at.k, at.pc) else mem.emit(e, inner, at),
        .vec => if (!e.simd) e.handBack(at.k, at.pc) else vec.emit(e, inner, at),
        .intx => intx.emit(e, inner, at),
        .branch, .none => e.handBack(at.k, at.pc),
    }
}

pub fn emitOp(e: *Emit, o: Op, k: usize, pc: u64, b: *const Block, self_loop: bool) void {
    e.x.is_compat = branch.isCompatBlock(b);
    const cur_raw_off = e.x.raw_off;
    e.x.raw_off +%= o.len;

    if (k == 0) {
        mem.planMember(e, ops(e.cpu(), b), b);
        alu.refineLiveness(e, ops(e.cpu(), b));
    }
    const at: At = .{ .k = k, .pc = pc, .b = b, .self_loop = self_loop };
    if (k == 0 and self_loop and e.x.flags.enabled) e.x.alu.lazy = .{ .kind = .dynamic };
    // A region's hoisted checks do not outlive a barrier op or a write of
    // their registers.
    mem.beforeOp(e, o);
    alu.beginOp(e, k);
    defer alu.endOp(e);
    const is_simd_op = o.h == .load_v or o.h == .store_v or vec.isSimd(o.h);
    const fam = family(o.h);
    if (o.h == .generic and e.table) if (x87.form(o)) |f| {
        if (e.x.stale.any()) {
            reload(e);
            e.x.stale = .{};
        }
        const raw: [*]const u8 = @ptrCast(ops(e.cpu(), b).ptr + b.n);
        return x87.emit(e, o, at, f, raw + cur_raw_off);
    };
    if (o.h == .generic and e.table) if (vec.mmx.genericForm(o)) |f| if (vec.mmx.genericSupported(f, e.cpu().priv.x64.isa)) {
        if (e.x.stale.any()) {
            reload(e);
            e.x.stale = .{};
        }
        const raw: [*]const u8 = @ptrCast(ops(e.cpu(), b).ptr + b.n);
        return vec.mmx.emitGeneric(e, o, at, f, raw + cur_raw_off);
    };
    if (o.h == .generic and e.table) if (xstate.form(o)) |f| {
        if (e.x.stale.any()) {
            reload(e);
            e.x.stale = .{};
        }
        const raw: [*]const u8 = @ptrCast(ops(e.cpu(), b).ptr + b.n);
        return xstate.emit(e, o, at, f, raw + cur_raw_off);
    };
    if (o.h == .generic and e.table) if (string.form(o)) |f| {
        if (e.x.stale.any()) {
            reload(e);
            e.x.stale = .{};
        }
        return string.emit(e, o, at, f, cur_raw_off);
    };
    if (o.h == .generic) if (crc.form(o)) |f| if (O.hasFeat(e.cpu().priv.x64.isa, .sse4_2)) {
        if (e.x.stale.any()) {
            reload(e);
            e.x.stale = .{};
        }
        const raw: [*]const u8 = @ptrCast(ops(e.cpu(), b).ptr + b.n);
        return crc.emit(e, o, at, f, raw + cur_raw_off);
    };
    if (o.h == .generic) if (lane.form(o)) |f| if (lane.supported(e, f)) {
        if (e.x.stale.any()) {
            reload(e);
            e.x.stale = .{};
        }
        const raw: [*]const u8 = @ptrCast(ops(e.cpu(), b).ptr + b.n);
        return lane.emit(e, o, at, f, raw + cur_raw_off);
    };
    if ((fam == .none and o.h != .cross) or (is_simd_op and !e.simd)) {
        if (e.table) {
            generic(e, o, at, cur_raw_off);
        } else {
            e.handBack(at.k, at.pc);
        }
        return;
    }

    if (e.x.stale.any()) {
        reload(e);
        e.x.stale = .{};
    }
    switch (fam) {
        .alu => alu.emit(e, o, at),
        .mem => mem.emit(e, o, at),
        .branch => branch.emit(e, o, at),
        .vec => vec.emit(e, o, at),
        .intx => intx.emit(e, o, at),
        .none => crossOp(e, o, at, cur_raw_off),
    }
    if (fam != .vec and !(o.h == .load_v and (o.sz & 0x40) != 0)) {
        const vw = usage(o).vwrite;
        if (vw != 0) e.x.vec.clearOk(vw);
    }
}

/// The address registers of a memory operand (all GPRs for 16-bit
/// addressing), none for a register operand.
pub fn addressRegs(insn: d.Insn) u16 {
    if (!insn.has_modrm or insn.isReg()) return 0;
    if (insn.addr_size == 16) return 0xffff;
    var r: u16 = 0;
    if (insn.has_sib) {
        const idx: u8 = (@as(u8, insn.rexX()) << 3) | ((insn.sib >> 3) & 7);
        if (idx != 4) r |= cm.xbit(idx);
        if (!(insn.mod() == 0 and insn.sib & 7 == 5)) r |= cm.xbit((@as(u8, insn.rexB()) << 3) | (insn.sib & 7));
    } else if (!(insn.mod() == 0 and insn.modrm & 7 == 5)) {
        r |= cm.xbit(insn.rmField());
    }
    return r;
}

/// What the reference executor may touch for generic op `o` (decoded from
/// its packing): x87 instructions read their address registers and write
/// no GPR but AX (FNSTSW AX), no vector register, and flags only in FCOMI,
/// FUCOMI(P) (written) and FCMOVcc (read). Anything else: everything.
pub fn genericEffects(insn: d.Insn) Effects {
    if (vec.genericEffects(insn)) |eff| return eff;
    // String instructions (ctrl.execString, REP included): RSI, RDI, RCX
    // and rAX, and the flags (DF, AC; CMPS and SCAS write them).
    if (!insn.is_vex and insn.map == .one and ((insn.op >= 0xa4 and insn.op <= 0xa7) or insn.op >= 0xaa and insn.op <= 0xaf)) {
        const regs = cm.xbit(state.RSI) | cm.xbit(state.RDI) | cm.xbit(state.RCX);
        return .{
            .gr = regs | cm.xbit(state.RAX),
            .gw = regs | (if (insn.op == 0xac or insn.op == 0xad) cm.xbit(state.RAX) else 0),
            .vr = 0,
            .vw = 0,
            .fr = true,
            .fw = insn.op == 0xa6 or insn.op == 0xa7 or insn.op == 0xae or insn.op == 0xaf,
            .other = false,
        };
    }
    if (insn.is_vex or insn.map != .one or insn.op < 0xd8 or insn.op > 0xdf) return .{};
    const reg = insn.isReg();
    const sub = (insn.modrm >> 3) & 7;
    return .{
        .gr = addressRegs(insn),
        .gw = if (insn.op == 0xdf and insn.modrm == 0xe0) cm.xbit(state.RAX) else 0,
        .vr = 0,
        .vw = 0,
        .fr = reg and (insn.op == 0xda or insn.op == 0xdb) and sub < 4,
        .fw = reg and (insn.op == 0xdb or insn.op == 0xdf) and (sub == 5 or sub == 6),
        .other = false,
    };
}

/// What opexec.jitGeneric may touch for the scalar float ops it runs without
/// decoding (opexec.jitScalarFp; the reference executor, when it takes
/// them, touches no more): vector registers, a memory operand's address
/// registers, CVTSI2SS/SD's GPR source; no flags. Null for other ops.
pub fn nativeEffects(o: Op) ?Effects {
    var eff: Effects = .{ .gr = 0, .gw = 0, .vr = 0, .vw = cm.vbit(o.d), .fr = false, .fw = false, .other = false };
    switch (o.h) {
        .vec_op => {
            if ((o.sz & 0x3f) != @intFromEnum(O.VecKind.fp_s)) return null;
            eff.vr = cm.vbit(o.e >> 4) | cm.vbit(o.e);
        },
        .vec_x => {
            if (!O.isFpX(o)) return null;
            eff.vr = cm.vbit(o.e >> 4);
            if ((o.sz & 0x3f) == @intFromEnum(O.VecXKind.fcvtsi)) eff.gr = cm.xbit(o.e) else eff.vr |= cm.vbit(o.e);
        },
        .vec_m => {
            if (!O.vecMemIsFp(o)) return null;
            eff.vr = cm.vbit(@truncate(o.imm >> 32));
            eff.gr = mem.memAddrUse(o).read;
        },
        else => return null,
    }
    return eff;
}

fn effectsOf(e: *Emit, o: Op, at: At, raw_off: u16) Effects {
    if (o.h != .generic) return nativeEffects(o) orelse .{};
    const first = ops(e.cpu(), at.b).ptr;
    const raw: [*]const u8 = @ptrCast(first + at.b.n);
    const insn = O.unpackGeneric(o, raw + raw_off) orelse return .{};
    return genericEffects(insn);
}

fn generic(e: *Emit, o: Op, at: At, raw_off: u16) void {
    const u = e.use.?.*;
    const eff = effectsOf(e, o, at, raw_off);
    spill(e, u, eff);
    callGeneric(e, o, at, raw_off);
    e.set(cm.l_t);
    x87.cwChanged(e);
    e.x.stale.gpr |= eff.gw;
    e.x.stale.v |= eff.vw;
    e.x.stale.other = e.x.stale.other or eff.other;
    if (eff.fw) {
        // The interpreter wrote the flags in memory: l_rflags is stale.
        e.x.stale.flags = true;
        e.x.alu.lazy = .{};
    }

    genericResult(e, o, at, cm.l_t);
    if (at.k + 1 == at.b.n) {
        e.exit(nextPc(o, at.pc), jc.code_done);
    }
}

/// The call of opexec.jitGeneric for generic op `o` (its result on the
/// stack); memory holds the state it uses.
pub fn callGeneric(e: *Emit, o: Op, at: At, raw_off: u16) void {
    const c_cpu = e.cpu();
    const b_idx: u64 = (@intFromPtr(at.b) - @intFromPtr(c_cpu.blocks().ptr)) / @sizeOf(Block);
    // opexec.jitGeneric unpacks it.
    const meta: u64 = (@as(u64, raw_off) << 15) | (@as(u64, o.len & 0x1f) << 27) | (@as(u64, at.k) << 32) | (b_idx << 40);
    const pc_va = branch.stripKey(at.pc);

    e.get(jc.l_x);
    e.get(jc.l_cpu);
    e.k64(meta);
    e.k64(pc_va);
    e.callTable(@intFromPtr(&opexec.jitGeneric));
}

/// After the call, with its result (opexec.jitGeneric's) in local `ret`: go
/// on (0), hand back (1), or leave with the rest of the block refunded: stop
/// at the next instruction (2), go on at rip (3: a jump, which may chain)
/// or stop there (4). A stop never chains: `run` must see an interrupt
/// shadow, a debug change or an op that ended compiled code's assumptions
/// (state.Priv.easy_seg).
pub fn genericResult(e: *Emit, o: Op, at: At, ret: u32) void {
    e.get(ret);
    e.op(W.i64_eqz);
    e.op(W.i32_eqz);
    e.open(W.@"if", W.void_t);

    e.get(ret);
    e.k64(1);
    e.op(W.i64_eq);
    e.open(W.@"if", W.void_t);
    e.handBack(at.k, at.pc);
    e.close();

    const refund = at.b.ninsn - (at.k + 1);
    if (refund > 0) {
        e.get(jc.l_jl);
        e.k64(refund);
        e.op(W.i64_add);
        e.set(jc.l_jl);
    }
    e.get(ret);
    e.k64(2);
    e.op(W.i64_eq);
    e.open(W.@"if", W.void_t);
    e.exit(nextPc(o, at.pc), jc.code_done_stop);
    e.brExit();
    e.close();

    e.site = 0;
    sync(e);
    cm.xAddr(e);
    e.mem(W.i64_load, 3, cm.rip_off);
    if (branch.isCompatBlock(at.b)) {
        e.k64(@as(u64, 1) << 63);
        e.op(W.i64_or);
    }
    e.set(l_npc);
    comptime std.debug.assert(jc.code_done_stop == jc.code_done_side + 1);
    e.get(ret);
    e.k64(jc.code_done_side - 3);
    e.op(W.i64_add);
    e.set(l_code);
    e.brExit();

    e.close();
}

/// Before a generic call: store what the module wrote and the call may read
/// or write (a partial write keeps the rest), unless memory already holds
/// it (stale after an earlier call). Flags become exact only for a call that
/// reads or writes them; otherwise their lazy state stays in locals.
pub fn spill(e: *Emit, u: Use, eff: Effects) void {
    e.site = 4;
    const st = e.x.stale;
    if (eff.fr or eff.fw or eff.other) alu.exactNow(e);
    const g = u.write & (eff.gr | eff.gw) & ~st.gpr;
    for (0..16) |s| {
        if (g & (@as(u16, 1) << @intCast(s)) != 0) store(e, W.i64_store, 3, cm.gprOff(@intCast(s)), cm.localGpr(@intCast(s)));
    }
    if (e.simd) {
        const v = u.vwrite & (eff.vr | eff.vw) & ~st.v;
        for (0..16) |n| {
            if (v & (@as(u16, 1) << @intCast(n)) != 0) cm.storeV(e, @intCast(n));
        }
    }
    if (u.flags_write and !st.flags and (eff.fr or eff.fw or eff.other)) store(e, W.i64_store, 3, cm.rflags_off, cm.l_rflags);
}

/// Load what a generic call may have written (see `spill`).
fn reload(e: *Emit) void {
    const use = e.use.?.*;
    const st = e.x.stale;
    var part: Use = .{
        .read = (use.read | use.write) & st.gpr,
        .vread = (use.vread | use.vwrite) & st.v,
        .fs_read = use.fs_read and st.other,
        .flags_read = (use.flags_read or use.flags_write) and st.flags,
    };
    if (!e.simd) part.vread = 0;
    loadRegs(e, part);
    if (st.other) vec.invalidateMxcsr(e);
    if (st.v != 0 or st.other) e.x.vec.clearOk(if (st.other) 0xffff else st.v);
}

pub const l_npc = cm.l_npc;
pub const l_code = cm.l_code;
pub const l_va = cm.l_va;
pub const l_e = cm.l_e;
pub const l_e32 = cm.l_e32;
pub const l_x32 = cm.l_x32;
pub const l_region = cm.l_region;

pub fn ops(cpu: *Cpu, b: *const Block) []const Op {
    return cpu.opArena(Op)[cpu.opIndex(b.op)..][0..b.n];
}

pub fn slots(b: *const Block) u32 {
    const pc = branch.stripKey(b.pc);
    const span: u32 = @intCast((b.end_pc -% pc) & 0x1fff);
    const raw_slots: u32 = if (span == 0) 1 else (span + 15) / 16;
    // A block whose last instruction crosses the page end keeps its cross
    // op's decoded op after the raw bytes (tier.zig).
    const crosses = span != 0 and ((b.end_pc -% 1) ^ pc) & ~@as(u64, 0xfff) != 0;
    return @as(u32, b.n) + raw_slots + @intFromBool(crosses);
}

pub inline fn nextPc(o: Op, pc: u64) u64 {
    if ((pc >> 32) == 0x8000_0000) return ((pc +% o.len) & 0xffff_ffff) | (@as(u64, 1) << 63);
    return pc +% o.len;
}

pub fn blockUse(o: []const Op) Use {
    var u: Use = .{};
    for (o) |x| u.add(usage(x));
    return u;
}

pub fn beginMember(e: *Emit, o: []const Op) void {
    e.x.stale = .{};
    e.x.raw_off = 0;
    alu.beginMember(e, o);
    mem.beginMember(e, o);
    branch.beginMember(e, o);
    vec.beginMember(e, o);
    x87.beginMember(e);
    if (e.rg != null and e.x.flags.enabled) e.x.alu.lazy = .{ .kind = .dynamic };
}

/// A member's checked entry (jitcore `checkedEntry`) follows the code of
/// the previous member: its stop path must not see that member's emit-time
/// state (lazy flags, stale locals). Nothing is known there but the
/// architectural state and the deferred flag locals.
pub fn beginCheckedEntry(e: *Emit, m: usize) void {
    _ = m;
    beginMember(e, &.{});
}

pub fn sync(e: *Emit) void {
    if (e.x.stale.any()) reload(e);
    if (e.x.flags.enabled and (e.x.alu.lazy.kind == .dynamic or e.x.alu.lazy.kind == .exact))
        flags.deferState(e)
    else
        alu.sync(e);
    mem.sync(e);
    branch.sync(e);
    vec.sync(e);
}

/// Exit sync: cold paths (hand-backs and checked-entry stops) defer static
/// lazy flags to the single epilogue materializer to keep cold arms tiny;
/// hot static exits stay inline so chained transfers avoid a helper call.
pub fn syncExit(e: *Emit, code: u64) void {
    if (e.x.stale.any()) reload(e);
    const cold = code < jc.code_done or code == jc.code_done_stop;
    if (e.x.flags.enabled and (cold or e.x.alu.lazy.kind == .dynamic or e.x.alu.lazy.kind == .exact))
        flags.deferState(e)
    else
        alu.sync(e);
    mem.sync(e);
    branch.sync(e);
    vec.sync(e);
}

/// Materialize state on an unconditional path and retain that knowledge.
/// Conditional fault/exit arms must keep using sync: their fallthrough
/// still needs the preceding lazy state when the arm is not taken.
pub fn syncExact(e: *Emit) void {
    if (e.x.stale.any()) {
        reload(e);
        e.x.stale = .{};
    }
    alu.exactNow(e);
    mem.sync(e);
    branch.sync(e);
    vec.sync(e);
}

pub fn syncHead(e: *Emit) void {
    if (e.x.stale.any()) reload(e);
    if (e.x.flags.enabled) {
        if (!e.x.alu.head_dead) flags.deferState(e);
    } else alu.syncHead(e);
    mem.sync(e);
    branch.sync(e);
    vec.sync(e);
}

/// Before an indirect branch's member search (branch.zig indirectTargets),
/// on the member's main path: what each matching member's transfer
/// (`syncTransfer`) needs, emitted once; the transfers then emit nothing.
/// Returns the flag state to restore for the path that leaves the region,
/// which materializes the flags from it as before.
pub fn syncIndirect(e: *Emit) alu.Ext {
    if (e.x.stale.any()) {
        reload(e);
        e.x.stale = .{};
    }
    if (!e.x.flags.enabled) {
        alu.exactNow(e);
        return e.x.alu;
    }
    const saved = e.x.alu;
    flags.deferState(e);
    e.x.alu.lazy = .{ .kind = .dynamic };
    return saved;
}

pub fn syncTransfer(e: *Emit) void {
    if (e.x.stale.any()) reload(e);
    flags.deferState(e);
    mem.sync(e);
    branch.sync(e);
    vec.sync(e);
}

pub fn helperCount(e: *Emit, use: Use) u32 {
    // Plain exits are exact. Only regions and loops with live incoming
    // flags need a runtime representation and recovery helper.
    e.x.flags.enabled = use.flags_write and (e.rg != null or (e.self_loop and !e.x.alu.head_dead));
    return @intFromBool(e.x.flags.enabled);
}

pub fn helperParams(e: *const Emit) u8 {
    return if (e.x.flags.enabled) 5 else 3;
}

pub fn warmHelpers(e: *Emit) void {
    flags.warm(e);
}

pub fn locals(e: *Emit, region: bool) void {
    _ = region;
    e.op(if (e.simd) 0x04 else 0x02);
    e.uleb(cm.n_a32);
    e.op(W.i32_t);
    e.x.locals_at = e.reserve();
    e.op(W.i64_t);
    if (!e.simd) return;
    _ = e.reserve();
    e.op(0x7b);
    _ = e.reserve();
    e.op(W.i32_t);
}

fn patchCount(e: *Emit, at: usize, n: u32) void {
    var v = n;
    for (0..5) |i| {
        e.buf[at + i] = @as(u8, @truncate(v & 0x7f)) | (if (i < 4) @as(u8, 0x80) else 0);
        v >>= 7;
    }
}

pub fn finishLocals(e: *Emit) void {
    if (!e.ok) return;
    const first = cm.l_npc;
    const end = @max(e.top + 1, first + 1);
    if (!e.simd) {
        patchCount(e, e.x.locals_at, end - first);
    } else {
        patchCount(e, e.x.locals_at, @min(end, cm.l_vlo_base) - first);
        patchCount(e, e.x.locals_at + 6, std.math.clamp(end, cm.l_vlo_base, cm.l_w) - cm.l_vlo_base);
        patchCount(e, e.x.locals_at + 12, @max(end, cm.l_w) - cm.l_w);
    }
}

pub const emitModuleHelpers = flags.emitHelper;

pub fn setHelperBase(e: *Emit, index: u32) void {
    e.x.flags.helper_index = index;
}

pub fn emitHelpers(e: *Emit) void {
    finishLocals(e);
    emitModuleHelpers(e);
}

fn load(e: *Emit, opc: u8, alignment: u8, byte_off: u64, l: u32) void {
    cm.xAddr(e);
    e.mem(opc, alignment, byte_off);
    e.set(l);
}

fn store(e: *Emit, opc: u8, alignment: u8, byte_off: u64, l: u32) void {
    cm.xAddr(e);
    e.get(l);
    e.mem(opc, alignment, byte_off);
}

fn loadRegs(e: *Emit, use: Use) void {
    const live = use.read | use.write;
    for (0..16) |s| {
        if (live & (@as(u16, 1) << @intCast(s)) != 0) load(e, W.i64_load, 3, cm.gprOff(@intCast(s)), cm.localGpr(@intCast(s)));
    }
    if (e.simd) {
        const vlive = use.vread | use.vwrite;
        for (0..16) |n| {
            if (vlive & (@as(u16, 1) << @intCast(n)) != 0) cm.loadV(e, @intCast(n));
        }
    }
    if (use.fs_read) load(e, W.i64_load, 3, cm.fsbase_off, cm.l_fsbase);
    if (use.flags_read or use.flags_write) load(e, W.i64_load, 3, cm.rflags_off, cm.l_rflags);
}

pub fn prologue(e: *Emit, use: Use) void {
    if (e.mem32) {
        e.get(jc.l_x);
        e.op(W.i32_wrap);
        e.set(cm.l_x32);
    }
    loadRegs(e, use);
}

pub fn epilogue(e: *Emit, use: Use) void {
    for (0..16) |s| {
        if (use.write & (@as(u16, 1) << @intCast(s)) != 0) store(e, W.i64_store, 3, cm.gprOff(@intCast(s)), cm.localGpr(@intCast(s)));
    }
    if (e.simd) {
        for (0..16) |n| {
            if (use.vwrite & (@as(u16, 1) << @intCast(n)) != 0) cm.storeV(e, @intCast(n));
        }
    }
    if (use.flags_write) {
        if (e.x.flags.enabled) flags.materialise(e);
        store(e, W.i64_store, 3, cm.rflags_off, cm.l_rflags);
    }
    mem.fillExit(e);
}

pub fn storePc(e: *Emit) void {
    cm.xAddr(e);
    e.get(l_npc);
    if (e.x.is_compat) {
        e.k64(0xffff_ffff);
        e.op(W.i64_and);
    }
    e.mem(W.i64_store, 3, cm.rip_off);
}

pub const selfLoop = branch.selfLoop;
pub const loopPreheader = mem.loopPreheader;
pub const loopHead = mem.loopHead;
pub const ivSites = mem.ivSites;

pub fn beginModule(e: *Emit, cpu: *Cpu, b: *const Block, rg: ?*const jc.Region) void {
    mem.beginModule(e, cpu, b, rg);
}

pub fn beginRegion(e: *Emit, cpu: *Cpu, rg: *const jc.Region, use: Use) void {
    mem.beginRegion(e, cpu, rg, use);
}

fn writesFpEnv(o: Op) bool {
    return switch (o.h) {
        .generic, .cross => true,
        .vec_h => O.vh.kind(o) == .ldmxcsr,
        else => false,
    };
}

fn fpCheckedOp(o: Op) bool {
    return switch (o.h) {
        .load_v => (o.sz & 0x40) != 0,
        .vec_op => @as(O.VecKind, @enumFromInt(o.sz & 0x3f)) == .fp_s and (o.aux & 8) == 0,
        .vec_x => switch (@as(O.VecXKind, @enumFromInt(o.sz & 0x3f))) {
            .fsqrt, .fcvtsi => true,
            else => false,
        },
        .vec_f => switch (O.vf.kind(o)) {
            .arith, .sqrt, .cvt2si, .cvt, .round => true,
            else => false,
        },
        .vec_m => fpCheckedOp(O.vecMemOp(o, 0)),
        .fma => jc.fma_ok,
        else => false,
    };
}

/// FP level that the guest's current MXCSR allows:
/// 2 if masked+RNE, FTZ/DAZ clear, and DE|ZE|OE|UE|PE all set;
/// 1 if masked+RNE, FTZ clear, and PE set (DAZ may be set: a denormal input
/// hands back at levels 0 and 1, so neither DE nor DAZ matters); else 0.
pub fn fpStateLevel(cpu: *Cpu) u8 {
    if (!jc.simd_ok or cpu.priv.jit.run_regs == 0) return 0;
    const regs: *const state.Regs = @ptrFromInt(@as(usize, @intCast(cpu.priv.jit.run_regs)));
    if ((regs.mxcsr & 0xffa0) != 0x1fa0) return 0;
    return if ((regs.mxcsr & 0xfffe) == 0x1fbe) 2 else 1;
}

pub fn fpBegin(e: *Emit, cpu: *Cpu, b: *const Block, rg: ?*jc.Region) void {
    e.x.fp_level = 0;
    if (!e.simd) return;
    const st = &cpu.priv.jit;
    var level = fpStateLevel(cpu);
    var can = false;
    const n = if (rg) |r| r.n else 1;
    for (0..n) |m| {
        const blk = if (rg) |r| r.block(m) else b;
        level = jc.fpCapped(cpu, blk.pc, level, &st.fp_emit_hold);
        for (ops(cpu, blk)) |o| {
            if (writesFpEnv(o)) return;
            can = can or fpCheckedOp(o);
        }
    }
    e.x.fp_level = level;
    st.fp_emit_level = level;
    st.fp_emit_can = can;
}

pub fn fpEntry(e: *Emit, b: *const Block, o: []const Op) void {
    e.x.fp_checked = false;
    if (e.x.fp_level == 0) return;
    var need_f32_consts = false;
    var has_fp = false;
    for (o) |x| {
        if (!fpCheckedOp(x)) continue;
        has_fp = true;
        const inner = if (x.h == .vec_m) O.vecMemOp(x, 0) else x;
        if (inner.h == .vec_f and (inner.imm & 8) == 0) {
            const k = O.vf.kind(inner);
            if (k == .arith or k == .sqrt) need_f32_consts = true;
        }
    }
    if (!has_fp) return;
    e.x.fp_checked = true;
    e.x.vec.mxcsr_cached = true;
    e.x.vec.mxcsr_pe_cached = true;
    const mask: i32 = if (e.x.fp_level == 2) 0xfffe else 0xffa0;
    const want: i32 = if (e.x.fp_level == 2) 0x1fbe else 0x1fa0;
    cm.xAddr(e);
    e.mem(W.i32_load, 2, @offsetOf(state.Regs, "mxcsr"));
    e.tee(vec.fp_mxcsr);
    e.k32(mask);
    e.op(W.i32_and);
    e.k32(want);
    e.op(W.i32_ne);
    e.open(W.@"if", W.void_t);
    fpFail(e, jc.fp_fail_entry);
    e.handBack(0, b.pc);
    e.close();
    if (e.x.fp_level == 1 and need_f32_consts) {
        const two_min: u64 = @as(u32, @bitCast(2 * std.math.floatMin(f32)));
        cm.k128(e, two_min | (two_min << 32), two_min | (two_min << 32));
        e.set(cm.l_fpk + 1);
        const inf32: u64 = 0x7f80_0000;
        cm.k128(e, inf32 | (inf32 << 32), inf32 | (inf32 << 32));
        e.set(cm.l_fpk + 2);
    }
}

pub fn fpFail(e: *Emit, what: i32) void {
    const off = e.cpuAddr(jc.jit_off + @offsetOf(jc.State, "fp_flag"));
    e.k32(what);
    e.mem(W.i32_store, 2, off);
}
pub const targets = branch.targets;
pub const clusterEdges = branch.clusterEdges;
pub const memberTail = branch.memberTail;
pub const indirect = branch.indirect;

const x64_off = jc.priv_off + @offsetOf(@FieldType(Cpu, "priv"), "x64");

pub fn poll(e: *Emit) void {
    e.irqWord();
    if (!tier.multi_cpu) return;
    const epoch_ptr_off = e.cpuAddr(x64_off + @offsetOf(state.Priv, "epoch_ptr"));
    e.mem(W.i64_load, 3, epoch_ptr_off);
    e.addr();
    e.mem(W.i64_load, 3, 0);
    const seen_epoch_off = e.cpuAddr(x64_off + @offsetOf(state.Priv, "seen_epoch"));
    e.mem(W.i64_load, 3, seen_epoch_off);
    e.op(W.i64_ne);
    e.op(W.i32_or);
    // Another CPU published a page of x86 code: leave, so that the run loop
    // (tier.zig epochCheck) flags this CPU's write-TLB entries of it before
    // a store of this loop goes through one.
    e.k64(@intFromPtr(&kwemu.x64_mark_epoch.v));
    e.addr();
    e.mem(W.i64_load, 3, 0);
    const seen_mark_epoch_off = e.cpuAddr(x64_off + @offsetOf(state.Priv, "seen_mark_epoch"));
    e.mem(W.i64_load, 3, seen_mark_epoch_off);
    e.op(W.i64_ne);
    e.op(W.i32_or);
}

test "x64 jit: every op kind has one family" {
    inline for (@typeInfo(H).@"enum".fields) |f| {
        const h: H = @enumFromInt(f.value);
        const is_none = std.mem.eql(u8, f.name, "generic") or std.mem.eql(u8, f.name, "step_cross") or std.mem.eql(u8, f.name, "trap_ill") or std.mem.eql(u8, f.name, "cross");
        try std.testing.expect((family(h) == .none) == is_none);
    }
}
