// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
//! The A64 JIT: the ISA hooks of the ISA-neutral core (src/emu/jitcore.zig:
//! slot pool, compile policy, module skeleton, regions; this file is its
//! hook namespace `I`, `C = jc.Jit(@This())`) and the dispatch to the op
//! families, one file each so that the JIT streams own disjoint files
//! (a64/jit.md):
//!
//!   alu.zig     moves, ALU immediate and register, logical, CSEL, CCMP,
//!               ADC, and the NZCV model (lazy flags) the others consume
//!   bits.zig    bitfield, extract, variable shifts, multiply, divide,
//!               1-source
//!   mem.zig     every load and store (data-TLB fast path, pairs, Q)
//!   branch.zig  side exits, terminators, followed branches, and the
//!               region hooks (targets, member transfers, self-loops)
//!
//! Each family file declares `kinds` (the op kinds it owns; the comptime
//! check below gives every kind exactly one owner) and implements
//!   supported(o: Op) bool          translated (else handed back before it)
//!   usage(o: Op) Use               slots and flags it reads and writes
//!   emit(e: *Emit, o: Op, at: At)  its code (only called when supported)
//!   Ext                            its part of the module's emission state
//!                                  (e.x.<family>), default-initialised
//!   beginMember(e, o: []const Op)  a block's or member's code starts
//!   sync(e: *Emit)                 before a branch out of straight-line
//!                                  code (jitcore.zig, `I.sync`)
//! `generic` ops (FP, AdvSIMD, system, exclusives, LSE, crypto: what the
//! tier runs through the reference interpreter) become calls of
//! `opexec.jitGeneric` (`opexec.jitFp` for the FP and AdvSIMD arithmetic
//! groups) through the kernel's function table, where the host
//! offers it (jitcore.zig, cap_table; else they are handed back): `generic`
//! below; the frequent ones are translated inline (generic.zig). common.zig
//! has the locals, slot access and Use helpers.

const std = @import("std");
const builtin = @import("builtin");
const O = @import("../ops.zig");
const state = @import("../state.zig");
const kwemu = @import("../../emu/kwemu.zig");
const jc = @import("../../emu/jitcore.zig");
const tier = @import("../tier.zig");
const cm = @import("common.zig");
const c = @import("../common.zig");
const opexec = @import("../opexec.zig");
const gen = @import("generic.zig");
const vec = @import("vec.zig");
const atomic = @import("atomic.zig");
const crc = @import("crc.zig");
const Cpu = kwemu.Cpu;
const Block = kwemu.Block;
const H = O.H;
const W = jc.W;

pub const alu = @import("alu.zig");
pub const bits = @import("bits.zig");
pub const mem = @import("mem.zig");
pub const branch = @import("branch.zig");

pub const Op = O.Op;
/// The core instantiated for A64: `C.ready`, `C.noteExit`, ... (tier.zig).
pub const C = jc.Jit(@This());
pub const Emit = C.Emit;

/// What translated ops read and write: X0..X30 and SP (bits 0..31 of
/// read/write), V0..V31 (both halves; vread/vwrite), TPIDR_EL0, NZCV. A
/// module's prologue loads the union of what its members read or write
/// (every written slot too: a hand-back writes all of them back), its
/// epilogue stores what they write. common.zig `rd`/`wr` give the bits of
/// any slot.
pub const Use = struct {
    read: u32 = 0,
    write: u32 = 0,
    vread: u32 = 0,
    vwrite: u32 = 0,
    tpidr_read: bool = false,
    tpidr_write: bool = false,
    flags_read: bool = false,
    flags_write: bool = false,

    pub fn add(u: *Use, x: Use) void {
        u.read |= x.read;
        u.write |= x.write;
        u.vread |= x.vread;
        u.vwrite |= x.vwrite;
        u.tpidr_read = u.tpidr_read or x.tpidr_read;
        u.tpidr_write = u.tpidr_write or x.tpidr_write;
        u.flags_read = u.flags_read or x.flags_read;
        u.flags_write = u.flags_write or x.flags_write;
    }
    /// u and x together.
    pub fn with(u: Use, x: Use) Use {
        var r = u;
        r.add(x);
        return r;
    }
};

/// Where an op is: its index k in block b (k instructions of b retired
/// before it), its pc, and whether b is emitted as a self-loop (its
/// terminator branches to b.pc and continues the module's `loop`, or in a
/// region the member's own `loop`; a block compiled whole).
pub const At = struct {
    k: usize,
    pc: u64,
    b: *const Block,
    self_loop: bool,
};

/// The module's A64 emission state (`Emit.x`): one part per family.
pub const EmitExt = struct {
    /// Position of the padded local count of the i64 group (`locals`; with
    /// SIMD the v128, i32 and second i64 groups' counts follow at + 6, + 12
    /// and + 18),
    /// patched once the code is emitted.
    locals_at: usize = 0,
    /// A `generic` call ran last: regs in memory are current and the
    /// register locals are not; the next op of a family (and every exit,
    /// through `sync`) loads them first, so a run of generic ops spills and
    /// reloads once.
    stale: bool = false,
    member: []const Op = &.{},
    scalar_end: usize = 0,
    /// FP level of the module (`fpBegin`): 0 each op guarded, 1 FPCR
    /// default and FPSR.IXC set, 2 also IOC, DZC, OFC, UFC set.
    fp_level: u8 = 0,
    /// The current member starts with the check of `fp_level` (`fpEntry`):
    /// its FP ops may assume it.
    fp_checked: bool = false,
    /// ... and an FP op whose result fails its check calls the interpreter
    /// (jitcore.zig `fpHandBack` marked the block) instead of handing back.
    fp_calls: bool = false,
    alu: alu.Ext = .{},
    alu_rg: alu.RgExt = .{},
    bits: bits.Ext = .{},
    mem: mem.Ext = .{},
    branch: branch.Ext = .{},
    vec: vec.Ext = .{},
};

pub const Family = enum { alu, bits, mem, branch, none };

/// The family that owns op kind h (`none`: generic, never translated).
pub fn family(h: H) Family {
    return owner[@intFromEnum(h)];
}

const owner: [@typeInfo(H).@"enum".fields.len]Family = blk: {
    var t: [@typeInfo(H).@"enum".fields.len]Family = @splat(.none);
    var seen: [t.len]bool = @splat(false);
    for (.{ .{ Family.alu, alu.kinds }, .{ Family.bits, bits.kinds }, .{ Family.mem, mem.kinds }, .{ Family.branch, branch.kinds } }) |fk| {
        for (fk[1]) |h| {
            const i = @intFromEnum(h);
            if (seen[i]) @compileError("op kind in two JIT families: " ++ @tagName(h));
            seen[i] = true;
            t[i] = fk[0];
        }
    }
    for (@typeInfo(H).@"enum".fields, 0..) |f, i| {
        if (!seen[i] and !std.mem.eql(u8, f.name, "generic")) @compileError("op kind without a JIT family: " ++ f.name);
    }
    break :blk t;
};

pub fn supported(o: Op) bool {
    return switch (family(o.h)) {
        .alu => alu.supported(o),
        .bits => bits.supported(o),
        .mem => mem.supported(o),
        .branch => branch.supported(o),
        .none => jc.table_ok or gen.decode(o.aux()) != null or atomic.decode(o.aux()) != null or xzrLoad(o) != null or vec.decode(o.aux()) != null or crc.decode(o.aux()) != null,
    };
}

pub fn usage(o: Op) Use {
    return switch (family(o.h)) {
        .alu => alu.usage(o),
        .bits => bits.usage(o),
        .mem => mem.usage(o),
        .branch => branch.usage(o),
        // A call spills and reloads what the module holds (`generic`).
        .none => if (gen.decode(o.aux())) |f| gen.usage(f) else if (atomic.decode(o.aux())) |a| atomic.usage(a) else if (xzrLoad(o)) |l| mem.usage(l) else if (vec.decode(o.aux())) |v| vec.usage(v) else if (crc.decode(o.aux())) |x| crc.usage(x) else .{},
    };
}

pub fn emitOp(e: *Emit, o: Op, k: usize, pc: u64, b: *const Block, self_loop: bool) void {
    const at: At = .{ .k = k, .pc = pc, .b = b, .self_loop = self_loop };
    const fast = if (family(o.h) == .none) gen.decode(o.aux()) else null;
    const aa: ?atomic.A = if (family(o.h) == .none and fast == null) atomic.decode(o.aux()) else null;
    const aok = if (aa) |a| atomic.enabled(e, a) else false;
    const zl: ?Op = if (family(o.h) == .none and fast == null and aa == null) xzrLoad(o) else null;
    const vv: ?vec.V = if (family(o.h) == .none and fast == null and aa == null and zl == null) vec.decode(o.aux()) else null;
    const vok = if (vv) |v| vec.enabled(e, v) else false;
    const cc: ?crc.Crc = if (family(o.h) == .none and fast == null and aa == null and zl == null and vv == null) crc.decode(o.aux()) else null;
    const cok = if (cc) |x| crc.enabled(e, x) else false;
    // A pending AESE/AESD is consumed by its AESMC/AESIMC, else written now.
    if (!(vok and vec.consumes(e, vv.?))) vec.flush(e);
    if (e.x.stale and (family(o.h) != .none or fast != null or aok or zl != null or vok or cok)) {
        reload(e);
        e.x.stale = false;
    }
    if (e.x.fp_checked and !e.x.stale) vec.segBefore(e, at);
    defer vec.segAfter(e, at);
    switch (family(o.h)) {
        .alu => alu.emit(e, o, at),
        .bits => bits.emit(e, o, at),
        .mem => mem.emit(e, o, at),
        .branch => branch.emit(e, o, at),
        .none => if (fast) |f| gen.emit(e, f, at) else if (aok) atomic.emit(e, aa.?, at) else if (zl) |l| mem.emit(e, l, at) else if (vok) vec.emit(e, vv.?, at) else if (cok) crc.emit(e, cc.?, at) else if (e.table) generic(e, o, at) else e.handBack(at.k, at.pc),
    }
}

/// A load into XZR (`generic` in the tier, ops.xzrLoad) as its load kind,
/// whose write to XZR mem.zig drops.
fn xzrLoad(o: Op) ?Op {
    const l = O.xzrLoad(@truncate(o.aux()), o.imm) orelse return null;
    return if (mem.supported(l)) l else null;
}

/// A `generic` op: the reference interpreter runs it (`opexec.jitGeneric`,
/// or `opexec.jitFp` for the FP and AdvSIMD arithmetic groups, called
/// through env.table). It may read and write any register, so the
/// module's registers are written back before the call (the ones it
/// writes; NZCV synced first) and loaded again after it (all it holds),
/// and NZCV is exact afterwards. The call returns 0: retired, go on; 1: not
/// executed (a fault, a trap, MRS CNTVCT_EL0): hand it back, the
/// interpreter runs it again and raises what it raises; 2: retired, and
/// the block must end after it (it stored into decoded code, IC IVAU):
/// leave as a side exit to the next instruction. Words the reference always
/// traps on (BRK, HVC and the rest of exception generation but SVC, which
/// generic.zig translates; UDF and unallocated space) are handed back
/// without the call.
fn generic(e: *Emit, o: Op, at: At) void {
    std.debug.assert(!e.x.vec.seg.on); // (`vec.segClass`: a segment runs no op that cannot be run again)
    if (alwaysTraps(o.aux())) return e.handBack(at.k, at.pc);
    const u = e.use.?.*;
    if (!e.x.stale) spill(e, u);
    e.get(jc.l_x);
    e.get(jc.l_cpu);
    e.k64(o.aux());
    e.k64(at.pc);
    // FP and AdvSIMD arithmetic: straight into their group file (jitFp)
    const g = @import("../decode.zig").route(@truncate(o.aux()));
    e.callTable(if (g == .fp or g == .simd_arith) @intFromPtr(&opexec.jitFp) else @intFromPtr(&opexec.jitGeneric));
    e.set(cm.l_t);
    e.x.stale = true;
    alu.exactNow(e);
    e.get(cm.l_t);
    e.op(W.i64_eqz);
    e.op(W.i32_eqz);
    e.open(W.@"if", W.void_t);
    e.get(cm.l_t);
    e.k64(1);
    e.op(W.i64_eq);
    e.open(W.@"if", W.void_t);
    e.handBack(at.k, at.pc); // sync reloads on the way out
    e.close();
    e.forgetChecks();
    // (one that may leave SP misaligned: the block's `goto` tests it)
    if (O.spUse(o.aux()).breaks) e.handBack(at.k + 1, at.pc +% 4) else if (e.rg) |rg| e.regionSide(rg, at.pc +% 4, at.k, at.b) else {
        e.exit(at.pc +% 4, jc.code_side + at.k);
        e.brExit();
    }
    e.close();
}

/// The reference raises KW_EV_ILLEGAL or KW_EV_BREAKPOINT for `raw` under
/// any state (branch.exception, decode.route).
fn alwaysTraps(raw: u32) bool {
    return raw & 0xff00_0000 == 0xd400_0000 or @import("../decode.zig").route(raw) == .unallocated;
}

/// Write back what the module's code wrote (lazy NZCV first).
fn spill(e: *Emit, u: Use) void {
    e.site = 4;
    alu.sync(e);
    for (0..32) |s| {
        if (u.write & (@as(u32, 1) << @intCast(s)) != 0) store(e, W.i64_store, 3, @intCast(s), cm.local(@intCast(s)));
    }
    for (0..32) |n| {
        if (u.vwrite & (@as(u32, 1) << @intCast(n)) != 0) cm.storeV(e, @intCast(n));
    }
    if (u.tpidr_write) store(e, W.i64_store, 3, O.tpidr_slot, cm.local(O.tpidr_slot));
    if (u.flags_write) store(e, W.i64_store32, 2, O.nzcv_slot, cm.l_nzcv);
}

/// Load every register local of the module again (after `generic`).
fn reload(e: *Emit) void {
    const u = e.use.?.*;
    loadRegs(e, u, .{});
}

// ---- the core's hooks (jitcore.zig, `Jit`) ----------------------------------------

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

/// Arena slots of a block: its ops, then its raw words (tier.Blocks).
pub fn slots(b: *const Block) u32 {
    return b.n + (@as(u32, b.ninsn) + 3) / 4;
}

pub const nextPc = O.nextPc;

/// The core's hook in `Emit.handBack`: from inside an FP check segment the
/// segment's first op is handed back.
pub const handBackStart = vec.segHandBack;

pub fn blockUse(o: []const Op) Use {
    var u: Use = .{};
    for (o) |x| u.add(usage(x));
    return u;
}

pub fn beginModule(e: *Emit, cpu: *Cpu, b: *const Block, rg: ?*const jc.Region) void {
    mem.beginModule(e, cpu, b, rg);
}

pub fn beginRegion(e: *Emit, cpu: *Cpu, rg: *const jc.Region, use: Use) void {
    mem.beginRegion(e, cpu, rg, use);
    alu.beginRegion(e, cpu, rg);
}

pub fn beginCheckedEntry(e: *Emit, m: usize) void {
    e.x.stale = false;
    vec.beginMember(e);
    if (!e.v2 and m < jc.max_members and (e.x.alu_rg.single_dead & (@as(u16, 1) << @intCast(m))) != 0) {
        alu.restoreState(e, e.x.alu_rg.saved[m]);
    } else {
        alu.exactNow(e);
    }
}

pub fn syncToMember(e: *Emit, t: usize) void {
    vec.sync(e);
    if (e.x.stale) reload(e);
    if (!e.v2 and t < jc.max_members and (e.x.alu_rg.single_dead & (@as(u16, 1) << @intCast(t))) != 0) {
        e.x.alu_rg.saved[t] = alu.saveState(e);
    } else {
        alu.sync(e);
    }
    bits.sync(e);
    mem.sync(e);
    branch.sync(e);
}

pub fn loopPreheader(e: *Emit, b: *const Block, o: []const Op) void {
    mem.loopPreheader(e, b, o);
}
pub const loopHead = mem.loopHead;
pub const ivSites = mem.ivSites;

/// MSR FPCR or MSR FPSR (register), which a module with FP entry checks must
/// not run: they would change what its entry checks established.
fn writesFpEnv(o: Op) bool {
    if (family(o.h) != .none) return false;
    const w: u32 = @truncate(o.aux());
    return w & 0xffff_ffe0 == 0xd51b_4400 or w & 0xffff_ffe0 == 0xd51b_4420;
}

/// An op whose code relies on the member's FP entry check (generic.zig
/// `fpCheckedResult` and `fmaFused`, vec.zig `fpCheckable`); other ops keep their
/// own guards either way.
fn fpChecked(o: Op) bool {
    if (family(o.h) != .none) return false;
    if (gen.decode(o.aux())) |f| return f.kind == .farith or f.kind == .fsqrt or (f.kind == .fmadd and jc.fma_ok);
    if (vec.decode(o.aux())) |v| return vec.fpCheckable(v);
    return false;
}

/// The FP level that the FP state of the running guest allows: 2 if FPSR
/// holds all five flags, 1 if it holds IXC, else 0; 0 under a rounding mode
/// or FZ, or without SIMD.
pub fn fpStateLevel(cpu: *Cpu) u8 {
    if (!jc.simd_ok or cpu.priv.jit.run_regs == 0) return 0;
    const regs: *const state.Regs = @ptrFromInt(@as(usize, @intCast(cpu.priv.jit.run_regs)));
    if (regs.fpcr & (c.FPCR_FZ | (3 << c.FPCR_RMODE_SHIFT)) != 0 or regs.fpsr & c.FPSR_IXC == 0) return 0;
    return if (regs.fpsr & c.FPSR_CUMULATIVE == c.FPSR_CUMULATIVE) 2 else 1;
}

/// The module's FP level: what the FP state allows now (a level whose checks
/// would fail at once only costs a recompile), no higher than the caps that
/// failed checks left on its blocks (jc.fpCapped), and 0 with a member that
/// writes FPCR or FPSR. A module below the level that its FP ops could use is
/// raised later (jitcore.zig `fpSample`).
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
            can = can or fpChecked(o);
        }
    }
    e.x.fp_level = level;
    st.fp_emit_level = level;
    st.fp_emit_can = can;
}

/// At the start of a member (or of a one-block module, before its loop):
/// if it has FP ops that can rely on it, check the module's level once; on a
/// failure flag it for `jc.fpHandBack` and hand op 0 back (nothing ran).
pub fn fpEntry(e: *Emit, b: *const Block, o: []const Op) void {
    e.x.fp_checked = false;
    if (e.x.fp_level == 0) return;
    for (o) |x| {
        if (fpChecked(x)) break;
    } else return;
    const flags: u64 = if (e.x.fp_level == 2) c.FPSR_CUMULATIVE else c.FPSR_IXC;
    e.x.fp_checked = true;
    e.x.fp_calls = e.table and jc.fpCalls(e.cpu(), b.pc);
    cm.xAddr(e);
    e.mem(W.i64_load, 2, gen.fpcr_off);
    e.k64(c.FPCR_FZ | (3 << c.FPCR_RMODE_SHIFT) | (flags << 32));
    e.op(W.i64_and);
    e.k64(flags << 32);
    e.op(W.i64_ne);
    e.open(W.@"if", W.void_t);
    fpFail(e, jc.fp_fail_entry);
    e.handBack(0, b.pc);
    e.close();
    if (e.x.fp_level == 1) vec.fpConsts(e, o);
}

/// A failed FP guard that hands its op back (`fpEntry`, the ops of a checked
/// member) counts against the module (`jc.fpHandBack`): one whose entry
/// checks keep failing is compiled again one level lower, down to level 0,
/// which keeps each op's own guard with its inline cold path; one whose
/// results do, with calls of the interpreter for them (`fp_calls`).
pub fn fpFail(e: *Emit, what: i32) void {
    const off = e.cpuAddr(jc.jit_off + @offsetOf(jc.State, "fp_flag"));
    e.k32(what);
    e.mem(W.i32_store, 2, off);
}

pub fn beginMember(e: *Emit, o: []const Op) void {
    e.x.member = o;
    e.x.scalar_end = 0;
    e.x.stale = false; // a member is entered with its locals current
    vec.beginMember(e);
    alu.beginMember(e, o);
    bits.beginMember(e, o);
    mem.beginMember(e, o);
    branch.beginMember(e, o);
}

pub fn sync(e: *Emit) void {
    vec.sync(e); // a pending AESE/AESD (never with stale locals)
    if (e.x.stale) reload(e); // on this path only
    alu.sync(e);
    bits.sync(e);
    mem.sync(e);
    branch.sync(e);
}

/// `sync` before a branch back to the start of the block or member being
/// emitted (a self-loop's back edge; jitcore.zig): alu.zig skips NZCV when
/// the block writes it before anything reads it or can leave.
pub fn syncHead(e: *Emit) void {
    vec.sync(e);
    if (e.x.stale) reload(e);
    alu.syncHead(e);
    bits.sync(e);
    mem.sync(e);
    branch.sync(e);
}

/// No helper functions yet.
pub fn helperCount(e: *Emit, use: Use) u32 {
    _ = .{ e, use };
    return 0;
}

/// One group of i64 locals, with SIMD followed by a v128, an i32 and a
/// second i64 group (common.zig); the counts are patched in `emitHelpers` once the code is
/// emitted (up to the highest local it uses, `Emit.top`; a group may be
/// empty).
pub fn locals(e: *Emit, region: bool) void {
    _ = region; // the region locals are among the first (common.zig)
    e.op(if (e.simd) 0x05 else 0x02);
    e.uleb(cm.n_a32);
    e.op(W.i32_t);
    e.x.locals_at = e.reserve();
    e.op(W.i64_t);
    if (!e.simd) return;
    _ = e.reserve(); // locals_at + 6
    e.op(0x7b); // v128
    _ = e.reserve(); // locals_at + 12
    e.op(W.i32_t);
    _ = e.reserve(); // locals_at + 18
    e.op(W.i64_t);
}

fn patchCount(e: *Emit, at: usize, n: u32) void {
    var v = n;
    for (0..5) |i| {
        e.buf[at + i] = @as(u8, @truncate(v & 0x7f)) | (if (i < 4) @as(u8, 0x80) else 0);
        v >>= 7;
    }
}

pub fn emitHelpers(e: *Emit) void {
    if (!e.ok) return;
    const end = @max(e.top + 1, cm.l_npc + 1); // one past the last local used
    if (!e.simd) return patchCount(e, e.x.locals_at, end - cm.l_npc);
    patchCount(e, e.x.locals_at, @min(end, cm.l_vbase) - cm.l_npc);
    patchCount(e, e.x.locals_at + 6, std.math.clamp(end, cm.l_vbase, cm.l_w) - cm.l_vbase);
    patchCount(e, e.x.locals_at + 12, std.math.clamp(end, cm.l_w, cm.l_iv) - cm.l_w);
    patchCount(e, e.x.locals_at + 18, @max(end, cm.l_iv) - cm.l_iv);
}

fn load(e: *Emit, opc: u8, alignment: u8, slot: u8, l: u32) void {
    cm.xAddr(e);
    e.mem(opc, alignment, cm.off(slot));
    e.set(l);
}
fn store(e: *Emit, opc: u8, alignment: u8, slot: u8, l: u32) void {
    cm.xAddr(e);
    e.get(l);
    e.mem(opc, alignment, cm.off(slot));
}

const EntryKills = struct {
    x: u32 = 0,
    flags: bool = false,
};

/// Registers / NZCV unconditionally written by the non-exiting prefix of `o`
/// before any read or possible exit, hand-back, or generic spill.
fn memberKills(o: []const Op) EntryKills {
    var read_x: u32 = 0;
    var kill_x: u32 = 0;
    var read_flags = false;
    var kill_flags = false;
    for (o) |op| {
        const fam = family(op.h);
        if (fam == .alu or fam == .bits) {
            const u = usage(op);
            read_x |= u.read;
            kill_x |= u.write & ~read_x;
            if (u.flags_read) read_flags = true;
            if (u.flags_write and !read_flags) kill_flags = true;
        } else if (fam == .branch and (op.h == .b_f or op.h == .bl_f)) {
            const u = usage(op);
            read_x |= u.read;
            kill_x |= u.write & ~read_x;
        } else {
            if (fam == .branch and op.h == .bl) kill_x |= (@as(u32, 1) << 30) & ~read_x;
            break;
        }
    }
    return .{ .x = kill_x, .flags = kill_flags };
}

fn loadRegs(e: *Emit, use: Use, kill: EntryKills) void {
    const live = (use.read | use.write) & ~kill.x;
    for (0..32) |s| {
        if (live & (@as(u32, 1) << @intCast(s)) != 0) load(e, W.i64_load, 3, @intCast(s), cm.local(@intCast(s)));
    }
    const vlive = use.vread | use.vwrite;
    for (0..32) |n| {
        if (vlive & (@as(u32, 1) << @intCast(n)) != 0) cm.loadV(e, @intCast(n));
    }
    if (use.tpidr_read or use.tpidr_write) load(e, W.i64_load, 3, O.tpidr_slot, cm.local(O.tpidr_slot));
    // regs.nzcv is the low half of its slot (fpcr the high half).
    if ((use.flags_read or use.flags_write) and !kill.flags) load(e, W.i64_load32_u, 2, O.nzcv_slot, cm.l_nzcv);
}

pub fn prologue(e: *Emit, use: Use) void {
    if (e.mem32) {
        e.get(jc.l_x);
        e.op(W.i32_wrap);
        e.set(cm.l_x32);
    }
    var kill: EntryKills = .{};
    if (!e.v2) {
        if (e.rg) |rg| {
            kill = .{ .x = std.math.maxInt(u32), .flags = true };
            for (0..rg.n) |m| {
                const all = ops(rg.cpu, rg.block(m));
                var u: usize = 0;
                while (u < all.len and supported(all[u])) u += 1;
                const mk = memberKills(all[0..u]);
                kill.x &= mk.x;
                kill.flags = kill.flags and mk.flags;
                if (kill.x == 0 and !kill.flags) break;
            }
        } else {
            kill = memberKills(e.x.member);
        }
    }
    loadRegs(e, use, kill);
}

pub fn epilogue(e: *Emit, use: Use) void {
    for (0..32) |s| {
        if (use.write & (@as(u32, 1) << @intCast(s)) != 0) store(e, W.i64_store, 3, @intCast(s), cm.local(@intCast(s)));
    }
    for (0..32) |n| {
        if (use.vwrite & (@as(u32, 1) << @intCast(n)) != 0) cm.storeV(e, @intCast(n));
    }
    if (use.tpidr_write) store(e, W.i64_store, 3, O.tpidr_slot, cm.local(O.tpidr_slot));
    if (use.flags_write) store(e, W.i64_store32, 2, O.nzcv_slot, cm.l_nzcv);
    mem.fillExit(e);
}

pub const selfLoop = branch.selfLoop;
pub const targets = branch.targets;
pub const clusterEdges = branch.clusterEdges;
pub const memberTail = branch.memberTail;
pub const indirect = branch.indirect;

const a64_off = jc.priv_off + @offsetOf(@FieldType(Cpu, "priv"), "a64");

/// Push an i32, nonzero when compiled code must stop at this block or
/// member start: an interrupt is pending (*irqp), or, where several CPUs
/// exist (tier.multi_cpu), another CPU invalidated code since this one last
/// caught up (tier.zig, code coherence: the global code epoch, through the
/// pointer in a64.epoch_ptr, differs from a64.seen_epoch). Called at every
/// self-loop back edge and checked member entry, which `run` cannot see.
pub fn poll(e: *Emit) void {
    e.irqWord();
    if (!tier.multi_cpu) return;
    if (builtin.is_test) {
        // Unit tests redirect `a64.epoch_ptr` after compilation to inject a fake epoch.
        e.get(jc.l_cpu);
        e.addr();
        e.mem(W.i64_load, 3, a64_off + @offsetOf(state.Priv, "epoch_ptr"));
        e.addr();
        e.mem(W.i64_load, 3, 0);
    } else if (e.mem32) {
        // A plain load on a shared memory too (tier.epochNow says why).
        e.k32(0);
        e.mem(W.i64_load, 3, tier.epochAddr());
    } else {
        e.k64(tier.epochAddr());
        e.mem(W.i64_load, 3, 0);
    }
    const seen_off = e.cpuAddr(a64_off + @offsetOf(state.Priv, "seen_epoch"));
    e.mem(W.i64_load, 3, seen_off);
    e.op(W.i64_ne);
    e.op(W.i32_or);
}

test {
    _ = gen;
    _ = atomic;
    _ = vec;
    _ = crc;
    _ = alu;
    _ = bits;
    _ = mem;
    _ = branch;
}

test "a64 jit: every op kind has one family" {
    inline for (@typeInfo(H).@"enum".fields) |f| {
        const h: H = @enumFromInt(f.value);
        try std.testing.expect((family(h) == .none) == (h == .generic));
    }
}

// ---- `generic` calls (kindtest.zig) -------------------------------------------------

const kt = @import("kindtest.zig");

/// Words that decode to `generic` ops of every class `jitGeneric` meets on
/// the image (scalar FP moves, compares, converts and arithmetic, AdvSIMD
/// DUP/MOVI/UMOV/INS, MRS/MSR of FPCR, FPSR and NZCV, CNTVCT (handed back),
/// DMB, exclusives on the data pages, the unmapped one (a fault: handed
/// back) and misaligned, a reserved FP word (ILLEGAL: handed back)), with
/// CMP and B.cond around them so that lazy flags meet the call and its
/// FCMP, and DC ZVA over the code page when it is writable (a store into
/// decoded code: the block ends after it).
fn genGeneric(r: std.Random, out: []u32, pc: u64) usize {
    _ = pc;
    const d = kt.dst(r);
    const n = kt.anyReg(r) & 31;
    const vd = r.uintLessThan(u32, 32);
    const vn = r.uintLessThan(u32, 32);
    const vm = r.uintLessThan(u32, 32);
    const ex: u32 = 20 + r.uintLessThan(u32, 4); // x20..x22 aligned data, x23 unmapped
    // The words that end a program (faults, ILLEGAL) are rarer.
    const sel = r.uintLessThan(u32, 64);
    out[0] = switch (if (sel < 24) sel else sel % 22) {
        0 => 0x9e67_0000 | (n << 5) | vd, // fmov dN, xN
        1 => 0x9e66_0000 | (vn << 5) | d, // fmov xD, dN
        2 => 0x1e27_0000 | (n << 5) | vd, // fmov sD, wN
        3 => @as(u32, if (r.boolean()) 0x1e60_2800 else 0x1ee0_2800) | (vm << 16) | (vn << 5) | vd, // fadd d, fadd h (FP16: an interpreter call)
        4 => 0x1e20_0800 | (vm << 16) | (vn << 5) | vd, // fmul s
        5 => 0x1e60_2010 | (vm << 16) | (vn << 5), // fcmpe d
        6 => 0x9e62_0000 | (n << 5) | vd, // scvtf dD, xN
        7 => 0x9e78_0000 | (vn << 5) | d, // fcvtzs xD, dN
        8 => 0x1e60_0c00 | (vm << 16) | (r.uintLessThan(u32, 16) << 12) | (vn << 5) | vd, // fcsel d
        9 => 0x4e01_0c00 | (n << 5) | vd, // dup vD.16b, wN
        10 => 0x6f00_e400 | vd, // movi vD.2d, #0
        11 => 0x4e18_3c00 | (vn << 5) | d, // umov xD, vN.d[1]
        12 => 0x4e18_1c00 | (n << 5) | vd, // mov vD.d[1], xN
        13 => 0xd53b_4400 | d, // mrs xD, fpcr
        14 => 0xd51b_4420 | (n & 30), // msr fpsr, xN
        15 => 0xd53b_4200 | d, // mrs xD, nzcv
        16 => 0xd51b_4200 | d, // msr nzcv, xD
        17 => 0xd53b_e040 | d, // mrs xD, cntvct_el0
        18 => 0xd503_3bbf, // dmb ish
        19 => 0xc85f_fc00 | (ex << 5) | d, // ldaxr xD, [xEX]
        20 => 0xc800_fc00 | (r.uintLessThan(u32, 19) << 16) | (ex << 5) | kt.anyReg(r) & 30, // stlxr wS, xT, [xEX]
        21 => 0x885f_7c00 | ((20 + r.uintLessThan(u32, 3)) << 5) | d, // ldxr wD, [x20..22]
        22 => 0x1ea0_2800 | (vm << 16) | (vn << 5) | vd, // fadd, ftype 10: ILLEGAL
        else => 0xd50b_7420 | 19, // dc zva, x19 (the code page)
    };
    var i: usize = 1;
    switch (r.uintLessThan(u32, 4)) {
        0 => { // cmp xN, xM before
            out[i] = out[0];
            out[0] = 0xeb00_001f | (kt.anyReg(r) << 16) | ((kt.anyReg(r) & 30) << 5);
            i += 1;
        },
        1 => { // b.cond over one word after
            out[i] = 0x5400_0040 | r.uintLessThan(u32, 14);
            out[i + 1] = kt.movi(r);
            i += 2;
        },
        2 => {
            out[i] = kt.movi(r);
            i += 1;
        },
        else => {},
    }
    return i;
}

/// The forms generic.zig translates inline, every field at random (so
/// also their reserved and untranslated neighbours, which are calls), with
/// MSR FPCR (FZ set at random: FCMP hands back) and the same CMP / B.cond
/// surroundings as `genGeneric`.
fn genFast(r: std.Random, out: []u32, pc: u64) usize {
    const d = if (r.uintLessThan(u32, 8) == 0) 31 else kt.dst(r);
    const n = kt.anyReg(r);
    const vd = r.uintLessThan(u32, 32);
    const vn = r.uintLessThan(u32, 32);
    const vm = if (r.boolean()) vn else r.uintLessThan(u32, 32);
    const q = r.uintLessThan(u32, 2) << 30;
    out[0] = switch (r.uintLessThan(u32, 14)) {
        0 => 0x1e26_0000 | (vn << 5) | d, // fmov wD, sN
        1 => 0x1e27_0000 | (n << 5) | vd, // fmov sD, wN
        2 => 0x9e66_0000 | (vn << 5) | d, // fmov xD, dN
        3 => 0x9e67_0000 | (n << 5) | vd, // fmov dD, xN
        4 => 0x9eae_0000 | (vn << 5) | d, // fmov xD, vN.d[1]
        5 => 0x9eaf_0000 | (n << 5) | vd, // fmov vD.d[1], xN
        6, 7 => blk: { // DUP (general), INS (general), UMOV: any imm5
            const imm4: u32 = switch (r.uintLessThan(u32, 3)) {
                0 => 1,
                1 => 3,
                else => 7,
            };
            const rn = if (imm4 == 7) vn else n;
            const rd = if (imm4 == 7) d else vd;
            break :blk 0x0e00_0400 | q | (r.uintLessThan(u32, 32) << 16) | (imm4 << 11) | (rn << 5) | rd;
        },
        8 => 0x0f00_0400 | q | (r.uintLessThan(u32, 2) << 29) | (r.uintLessThan(u32, 8) << 16) | (r.uintLessThan(u32, 16) << 12) |
            (if (r.uintLessThan(u32, 16) == 0) @as(u32, 1) << 11 else 0) | (r.uintLessThan(u32, 32) << 5) | vd, // MOVI, MVNI, ORR, BIC, FMOV
        9 => 0x0e20_1c00 | q | (r.uintLessThan(u32, 2) << 29) | (r.uintLessThan(u32, 4) << 22) | (vm << 16) | (vn << 5) | vd, // AND .. BIF
        10, 11 => 0x1e20_2000 | (r.uintLessThan(u32, 2) << 22) | (vm << 16) | (vn << 5) | (r.uintLessThan(u32, 4) << 3), // FCMP(E) S/D, reg or #0
        12 => @as(u32, switch (r.uintLessThan(u32, 4)) { // MRS
            0 => 0xd53b_4400,
            1 => 0xd53b_4420,
            2 => 0xd53b_4200,
            else => 0xd53b_00e0,
        }) | d,
        else => 0xd51b_4400 | n, // msr fpcr, xN
    };
    var i: usize = 1;
    switch (r.uintLessThan(u32, 4)) {
        0 => {
            out[i] = out[0];
            out[0] = 0xeb00_001f | (kt.anyReg(r) << 16) | ((kt.anyReg(r) & 30) << 5);
            i += 1;
        },
        1 => {
            out[i] = 0x5400_0040 | r.uintLessThan(u32, 14);
            out[i + 1] = kt.movi(r);
            i += 2;
        },
        2 => {
            out[i] = kt.movi(r);
            i += 1;
        },
        else => {},
    }
    _ = pc;
    return i;
}

/// Scalar FP that generic.zig translates with a fast path and an
/// interpreter call (FADD, FSUB, FMUL, FDIV, FSQRT, FMAX, FMIN, FMAXNM,
/// FMINNM, FMADD, FMSUB, FNMADD, FNMSUB, SCVTF, UCVTF, FCVTZS, FCVTZU,
/// FCVT) or without one (FMOV, FABS, FNEG, FMOV (immediate),
/// FCSEL), on V0..V7 so that results feed later ops, and the operands
/// they meet: edge FP values put into a register by MOVZ/MOVK and FMOV
/// (zeros, denormals, the smallest and largest normals, values next to
/// powers of two, infinities, quiet and signalling NaNs, either sign; a
/// value of one precision read as the other is mostly a denormal or zero,
/// operands that the fast path takes with a normal result), integers next
/// to 2^24, 2^53, 2^31, 2^63 and 2^64 for the conversions, FPCR with RMode,
/// FZ and DN at random (the fast path needs RNE and no FZ) and FPSR with or
/// without IXC (the hot path needs it set; FMADD, and double
/// FMUL/FDIV/FSQRT with a non-zero result, take the fast path only then),
/// and after half the ops the flags they set (MRS FPSR into a register,
/// then MSR FPSR, XZR). FADD, FSUB, FMUL and FDIV are 3 in 22 picks;
/// SCVTF/UCVTF and FCVTZS/FCVTZU come in both forms (integer in X or in V).
fn genFp(r: std.Random, out: []u32, pc: u64) usize {
    _ = pc;
    const v = struct {
        fn reg(rr: std.Random) u32 {
            return rr.uintLessThan(u32, 8);
        }
    };
    const vd = v.reg(r);
    const vn = v.reg(r);
    const vm = v.reg(r);
    const ftype: u32 = r.uintLessThan(u32, 2) << 22; // single, double
    const x9: u32 = 9;
    switch (r.uintLessThan(u32, 23)) {
        0, 1, 2 => { // an edge value into Vd: top 16 bits by MOVZ, low bits by MOVK
            const dbl = r.boolean();
            const exps = [_]u32{ 0, 1, 2, 3, 579, 580, 581, 0x3fe, 0x3ff, 0x400, 0x41e, 0x41f, 0x433, 0x434, 0x43e, 0x453, 1459, 1460, 1461, 0x7fd, 0x7fe, 0x7ff };
            const sexps = [_]u32{ 0, 1, 2, 3, 0x7e, 0x7f, 0x80, 0x96, 0x97, 0xfd, 0xfe, 0xff };
            const sign: u32 = r.uintLessThan(u32, 2) << 15;
            if (dbl) {
                const e = exps[r.uintLessThan(usize, exps.len)];
                const top: u32 = sign | (e << 4) | switch (r.uintLessThan(u32, 4)) {
                    0 => 0,
                    1 => 8, // quiet bit
                    2 => 15,
                    else => r.uintLessThan(u32, 16),
                };
                out[0] = 0xd2e0_0000 | (top << 5) | x9; // movz x9, #top, lsl 48
                const low: u32 = switch (r.uintLessThan(u32, 4)) {
                    0 => 0,
                    1 => 1,
                    2 => 0xffff,
                    else => r.uintLessThan(u32, 65536),
                };
                out[1] = 0xf280_0000 | (low << 5) | x9; // movk x9, #low
                out[2] = 0x9e67_0000 | (x9 << 5) | vd; // fmov dD, x9
            } else {
                const e = sexps[r.uintLessThan(usize, sexps.len)];
                const top: u32 = sign | (e << 7) | switch (r.uintLessThan(u32, 4)) {
                    0 => 0,
                    1 => 0x40, // quiet bit
                    2 => 0x7f,
                    else => r.uintLessThan(u32, 128),
                };
                out[0] = 0x52a0_0000 | (top << 5) | x9; // movz w9, #top, lsl 16
                const low: u32 = switch (r.uintLessThan(u32, 3)) {
                    0 => 0,
                    1 => 1,
                    else => r.uintLessThan(u32, 65536),
                };
                out[1] = 0x7280_0000 | (low << 5) | x9; // movk w9, #low
                out[2] = 0x1e27_0000 | (x9 << 5) | vd; // fmov sD, w9
            }
            return 3;
        },
        3 => { // an integer next to a precision or range limit into x9
            const tops = [_]u32{ 0x0000, 0x0020, 0x001f, 0x0100, 0x00ff, 0x7fff, 0x8000, 0xffff, 0x4000 };
            out[0] = 0xd2e0_0000 | (tops[r.uintLessThan(usize, tops.len)] << 5) | x9; // movz x9, #t, lsl 48
            out[1] = 0xf280_0000 | (@as(u32, switch (r.uintLessThan(u32, 3)) {
                0 => 0,
                1 => 1,
                else => r.uintLessThan(u32, 65536),
            }) << 5) | x9;
            out[2] = 0xf2a0_0000 | (r.uintLessThan(u32, 65536) << 5) | x9; // movk x9, #r, lsl 16
            return 3;
        },
        4 => { // FPCR: mostly 0, else RMode / FZ / DN at random
            const fc: u32 = if (r.uintLessThan(u32, 3) != 0) 0 else (r.uintLessThan(u32, 8) << 6) | (r.uintLessThan(u32, 2) << 9); // of FPCR >> 16
            out[0] = 0xd2a0_0000 | (fc << 5) | x9; // movz x9, #fc, lsl 16
            out[1] = 0xd51b_4400 | x9; // msr fpcr, x9
            return 2;
        },
        5 => { // FPSR: 0, IXC, or everything
            const fs: u32 = switch (r.uintLessThan(u32, 3)) {
                0 => 0,
                1 => 0x10,
                else => 0x9f,
            };
            out[0] = 0xd280_0000 | (fs << 5) | x9;
            out[1] = 0xd51b_4420 | x9; // msr fpsr, x9
            return 2;
        },
        6, 7, 8 => out[0] = 0x1e20_0800 | ftype | (vm << 16) | (r.uintLessThan(u32, 4) << 12) | (vn << 5) | vd, // fmul, fdiv, fadd, fsub
        9 => out[0] = 0x1e20_4800 | ftype | (vm << 16) | (r.uintLessThan(u32, 4) << 12) | (vn << 5) | vd, // fmax, fmin, fmaxnm, fminnm
        10 => out[0] = 0x1f00_0000 | ftype | (r.uintLessThan(u32, 2) << 21) | (vm << 16) | (r.uintLessThan(u32, 2) << 15) | (v.reg(r) << 10) | (vn << 5) | vd, // fmadd, fmsub, fnmadd, fnmsub
        11 => out[0] = 0x1e20_4000 | ftype | (r.uintLessThan(u32, 4) << 15) | (vn << 5) | vd, // fmov, fabs, fneg, fsqrt
        12 => out[0] = switch (r.uintLessThan(u32, 3)) {
            0 => 0x1e62_4000 | (vn << 5) | vd, // fcvt sD, dN
            1 => 0x1e22_c000 | (vn << 5) | vd, // fcvt dD, sN
            else => 0x1ee2_4000 | (r.uintLessThan(u32, 2) << 15) | (vn << 5) | vd, // fcvt sD, hN / dD, hN
        },
        13 => out[0] = 0x1e20_1000 | ftype | (r.uintLessThan(u32, 256) << 13) | vd, // fmov (immediate)
        14 => { // fcsel after a compare
            out[0] = 0xeb00_001f | (kt.anyReg(r) << 16) | ((kt.anyReg(r) & 30) << 5);
            out[1] = 0x1e20_0c00 | ftype | (vm << 16) | (r.uintLessThan(u32, 16) << 12) | (vn << 5) | vd;
            return 2;
        },
        15 => out[0] = 0x1e22_0000 | (r.uintLessThan(u32, 2) << 31) | ftype | (r.uintLessThan(u32, 2) << 16) | ((if (r.boolean()) x9 else kt.anyReg(r)) << 5) | vd, // scvtf, ucvtf
        // The scalar AdvSIMD forms (the integer in a V register).
        16 => {
            // half the time an integer from x9 (case 3's edge values) first
            if (r.boolean()) {
                out[0] = (if (ftype != 0) @as(u32, 0x9e67_0000) else 0x1e27_0000) | (x9 << 5) | vn; // fmov dN, x9 / sN, w9
                out[1] = 0x5e21_d800 | (r.uintLessThan(u32, 2) << 29) | ftype | (vn << 5) | vd; // scvtf, ucvtf
                return 2;
            }
            out[0] = 0x5e21_d800 | (r.uintLessThan(u32, 2) << 29) | ftype | (vn << 5) | vd;
        },
        17 => out[0] = 0x5ea1_b800 | (r.uintLessThan(u32, 2) << 29) | ftype | (vn << 5) | vd, // fcvtzs, fcvtzu (scalar AdvSIMD)
        18 => out[0] = 0x1e20_0400 | ftype | (vm << 16) | (r.uintLessThan(u32, 16) << 12) | (vn << 5) | r.uintLessThan(u32, 32), // fccmp/e
        19 => out[0] = 0x1e24_0000 | (r.uintLessThan(u32, 2) << 16) | (vn << 5) | kt.anyReg(r), // fcvtas/u Wd, Sn
        22 => out[0] = 0x1e7e_0000 | (vn << 5) | (if (r.boolean()) kt.dst(r) else 31), // fjcvtzs wD, dN
        else => out[0] = 0x1e38_0000 | (r.uintLessThan(u32, 2) << 31) | ftype | (r.uintLessThan(u32, 2) << 16) | (vn << 5) | (if (r.uintLessThan(u32, 8) == 0) 31 else kt.dst(r)), // fcvtzs, fcvtzu (20, 21)
    }
    // Half the time the flags of this op alone: FPSR into a register, then
    // cleared (the end state alone hides a flag that a later op sets too).
    if (r.boolean()) {
        out[1] = 0xd53b_4420 | kt.dst(r); // mrs xD, fpsr
        out[2] = 0xd51b_4420 | 31; // msr fpsr, xzr
        return 3;
    }
    return 1;
}

/// Fused multiply-adds (FMADD, FMSUB, FNMADD, FNMSUB; S and D) over operands
/// whose fused and unfused results differ: the error of a product, x * y -
/// fl(x * y) (FMUL into the addend register, then the FMA), significands
/// at random next to 1 and other powers of two (MOVZ/MOVK, FMOV), exact
/// cancellations of small values (FMOV immediate), signed zeros (FMOV from
/// XZR, FNEG), between `genFp`'s words (edge values with NaN payloads,
/// denormals and infinities, random FPCR, FPSR); FPSR mostly with IXC set,
/// which the hot path needs. After half the FMAs FPSR is read into a
/// register, then set to IXC alone (any other flag an FMA raised shows
/// next time) or cleared.
fn genFma(r: std.Random, out: []u32, pc: u64) usize {
    const vreg = struct {
        fn f(rr: std.Random) u32 {
            return rr.uintLessThan(u32, 8);
        }
    }.f;
    const vd = vreg(r);
    const vn = vreg(r);
    const vm = vreg(r);
    const va = vreg(r);
    const dbl = r.boolean();
    const ftype: u32 = @as(u32, @intFromBool(dbl)) << 22;
    const x9: u32 = 9;
    const fma = 0x1f00_0000 | ftype | (r.uintLessThan(u32, 2) << 21) | (vm << 16) | (r.uintLessThan(u32, 2) << 15) | (va << 10) | (vn << 5);
    var i: usize = 0;
    switch (r.uintLessThan(u32, 12)) {
        0, 1 => return genFp(r, out, pc),
        2 => { // FPSR: IXC, mostly
            out[0] = 0xd280_0000 | ((if (r.uintLessThan(u32, 4) == 0) @as(u32, 0) else 0x10) << 5) | x9;
            out[1] = 0xd51b_4420 | x9; // msr fpsr, x9
            return 2;
        },
        3, 4 => { // a significand at random, exponent next to 0 or at an edge, into Vd
            const sign: u32 = r.uintLessThan(u32, 2) << 15;
            if (dbl) {
                const exps = [_]u32{ 0x3ff, 0x3ff, 0x3fe, 0x400, 0x3c9, 0x001, 0x002, 0x7fe, 0x000 };
                const e = exps[r.uintLessThan(usize, exps.len)];
                out[0] = 0xd2e0_0000 | ((sign | (e << 4) | r.uintLessThan(u32, 16)) << 5) | x9; // movz x9, #top, lsl 48
                out[1] = 0xf2c0_0000 | (r.uintLessThan(u32, 65536) << 5) | x9; // movk x9, #r, lsl 32
                out[2] = 0xf2a0_0000 | (r.uintLessThan(u32, 65536) << 5) | x9; // movk x9, #r, lsl 16
                out[3] = 0x9e67_0000 | (x9 << 5) | vd; // fmov dD, x9
                return 4;
            }
            const exps = [_]u32{ 0x7f, 0x7f, 0x7e, 0x80, 0x66, 0x01, 0x02, 0xfe, 0x00 };
            const e = exps[r.uintLessThan(usize, exps.len)];
            out[0] = 0x52a0_0000 | ((sign | (e << 7) | r.uintLessThan(u32, 128)) << 5) | x9; // movz w9, #top, lsl 16
            out[1] = 0x7280_0000 | (r.uintLessThan(u32, 65536) << 5) | x9; // movk w9, #r
            out[2] = 0x1e27_0000 | (x9 << 5) | vd; // fmov sD, w9
            return 3;
        },
        5 => { // +0.0 or -0.0 into Vd
            out[0] = (if (dbl) @as(u32, 0x9e67_0000) else 0x1e27_0000) | (31 << 5) | vd; // fmov dD, xzr / sD, wzr
            if (r.boolean()) return 1;
            out[1] = 0x1e21_4000 | ftype | (vd << 5) | vd; // fneg
            return 2;
        },
        6 => { // a small exact value (FMOV immediate)
            out[0] = 0x1e20_1000 | ftype | (r.uintLessThan(u32, 256) << 13) | vd;
            return 1;
        },
        7, 8, 9 => { // the product's error: Va = fl(Vn * Vm), then the FMA
            out[0] = 0x1e20_0800 | ftype | (vm << 16) | (vn << 5) | va; // fmul
            i = 1;
        },
        else => {},
    }
    out[i] = fma | vd;
    i += 1;
    if (r.boolean()) {
        out[i] = 0xd53b_4420 | kt.dst(r); // mrs xD, fpsr
        if (r.uintLessThan(u32, 3) == 0) {
            out[i + 1] = 0xd51b_4420 | 31; // msr fpsr, xzr
            return i + 2;
        }
        out[i + 1] = 0xd280_0200 | x9; // movz x9, #0x10 (IXC)
        out[i + 2] = 0xd51b_4420 | x9; // msr fpsr, x9
        return i + 3;
    }
    return i;
}

/// Integer loads into XZR (ops.xzrLoad: generic in the tier, the load kind
/// in the JIT): LDP/LDPSW with Rt or Rt2 = XZR (offset, pre, post), LDR
/// X/W/B/H/SW (unsigned offset, pre, post, register offset) and LDR
/// (literal) into XZR, from a base set by ADD on any data page, the
/// read-only one, the unmapped one, at page ends and misaligned; the
/// other register of a pair now and then the base.
fn genXzrLoad(r: std.Random, out: []u32, pc: u64) usize {
    _ = pc;
    const a: u32 = 25 + r.uintLessThan(u32, 3);
    const b: u32 = switch (r.uintLessThan(u32, 10)) {
        0 => 23,
        1 => 24,
        2 => 31,
        else => 20 + r.uintLessThan(u32, 3),
    };
    const off: u32 = switch (r.uintLessThan(u32, 4)) {
        0 => 4096 - 8 - 64 * r.uintLessThan(u32, 2), // the page end (x21, x22 sit mid-page: 2048 more)
        1 => r.uintLessThan(u32, 64),
        else => 8 * r.uintLessThan(u32, 32),
    };
    out[0] = 0x9100_0000 | ((off & 0xfff) << 10) | (b << 5) | a; // add xA, xB, #off
    const n = if (r.uintLessThan(u32, 8) == 0) 31 else a;
    const other = if (r.uintLessThan(u32, 6) == 0) n else kt.dst(r);
    const imm7 = r.uintLessThan(u32, 8) -% 4 & 0x7f;
    const imm9 = (r.uintLessThan(u32, 64) -% 32) & 0x1ff;
    const pairs = [_]u32{ 0xa940_0000, 0xa8c0_0000, 0xa9c0_0000, 0x2940_0000, 0x28c0_0000, 0x29c0_0000, 0x6940_0000, 0x68c0_0000, 0x69c0_0000 };
    out[1] = switch (r.uintLessThan(u32, 8)) {
        0, 1, 2, 3 => blk: {
            const w = pairs[r.uintLessThan(usize, pairs.len)] | (imm7 << 15) | (n << 5);
            break :blk if (r.boolean()) w | (31 << 10) | other else w | (other << 10) | 31;
        },
        4 => @as(u32, switch (r.uintLessThan(u32, 5)) {
            0 => 0xf940_0000,
            1 => 0xb940_0000,
            2 => 0x3940_0000,
            3 => 0x7940_0000,
            else => 0xb980_0000,
        }) | (r.uintLessThan(u32, 8) << 10) | (n << 5) | 31, // ldr xzr/wzr, [xN, #imm]
        5 => (if (r.boolean()) @as(u32, 0xf840_0400) else 0xf840_0c00) | (imm9 << 12) | (n << 5) | 31, // post, pre
        6 => 0xf860_6800 | (kt.anyReg(r) << 16) | (n << 5) | 31, // ldr xzr, [xN, xM]
        else => 0x5800_0000 | (r.uintLessThan(u32, 64) << 5) | 31, // ldr xzr, literal
    };
    return 2;
}

/// Scalar FP forms off their fast paths (generic.zig `fpSlow`, through
/// opexec.jitFp) over V0..V5 holding mostly NaN, infinite and tiny values
/// (vec.specialFp, FMOV): FADD, FSUB, FMUL, FDIV, FNMUL, FMAX/FMIN(NM),
/// FSQRT, FMADD/FMSUB/FNMADD/FNMSUB, FRINT*, FCVT (S to D, D to S; H to S
/// and D from half edge values under AHP, FZ16, FZ, DN), FCMP/
/// FCMPE (register and #0.0), FCCMP/FCCMPE; FPCR mostly 0 (else FZ, DN or a
/// rounding mode), FPSR mostly IXC alone, read back with NZCV after half
/// the ops and set to IXC again.
fn genFpSpecial(r: std.Random, out: []u32, pc: u64) usize {
    _ = pc;
    const vd = r.uintLessThan(u32, 6);
    const vn = r.uintLessThan(u32, 6);
    const vm = r.uintLessThan(u32, 6);
    const dbl = r.boolean();
    const ftype: u32 = @as(u32, @intFromBool(dbl)) << 22;
    const x9: u32 = 9;
    switch (r.uintLessThan(u32, 18)) {
        0, 1, 2, 3, 4 => {
            vec.specialFp(r, out, dbl);
            out[2] = (if (dbl) @as(u32, 0x9e67_0000) else 0x1e27_0000) | (x9 << 5) | vd; // fmov dD, x9 / sD, w9
            return 3;
        },
        5 => {
            const fc: u32 = if (r.uintLessThan(u32, 4) != 0) 0 else switch (r.uintLessThan(u32, 5)) {
                0 => 1 << 8,
                1 => 1 << 9,
                else => r.uintLessThan(u32, 4) << 6,
            };
            out[0] = 0xd2a0_0000 | (fc << 5) | x9; // movz x9, #fc, lsl 16
            out[1] = 0xd51b_4400 | x9; // msr fpcr, x9
            return 2;
        },
        6 => {
            out[0] = 0xd280_0000 | (@as(u32, switch (r.uintLessThan(u32, 5)) {
                0 => 0,
                1 => 0x9f,
                else => 0x10,
            }) << 5) | x9;
            out[1] = 0xd51b_4420 | x9; // msr fpsr, x9
            return 2;
        },
        7, 8 => out[0] = 0x1e20_0800 | ftype | (vm << 16) | (r.uintLessThan(u32, 4) << 12) | (vn << 5) | vd, // fmul, fdiv, fadd, fsub
        9 => out[0] = 0x1e20_8800 | ftype | (vm << 16) | (vn << 5) | vd, // fnmul
        10 => out[0] = 0x1e20_4800 | ftype | (vm << 16) | (r.uintLessThan(u32, 4) << 12) | (vn << 5) | vd, // fmax, fmin, fmaxnm, fminnm
        11 => out[0] = 0x1e21_c000 | ftype | (vn << 5) | vd, // fsqrt
        12 => out[0] = 0x1f00_0000 | ftype | (r.uintLessThan(u32, 2) << 21) | (vm << 16) | (r.uintLessThan(u32, 2) << 15) | (r.uintLessThan(u32, 6) << 10) | (vn << 5) | vd, // fmadd, fmsub, fnmadd, fnmsub
        13 => out[0] = 0x1e24_4000 | ftype | (([_]u32{ 0, 1, 2, 3, 4, 6, 7 })[r.uintLessThan(usize, 7)] << 15) | (vn << 5) | vd, // frint[npmzaxi]
        14 => {
            if (r.boolean()) {
                out[0] = if (r.boolean()) 0x1e62_4000 | (vn << 5) | vd else 0x1e22_c000 | (vn << 5) | vd; // fcvt sD, dN / dD, sN
            } else { // FPCR (AHP, FZ16, FZ, DN), a half edge value into Vn, fcvt sD/dD, hN, FPSR read
                const fc = vec.pick(r, u32, &.{ 0, 1 << 10, 1 << 3, 1 << 8, 1 << 9, (1 << 10) | (1 << 9), (1 << 10) | (1 << 8) | (1 << 3) });
                const h = vec.pick(r, u32, &.{ 0x0000, 0x0001, 0x03ff, 0x0400, 0x0401, 0x3c00, 0x3555, 0x7bff, 0x7c00, 0x7c01, 0x7dff, 0x7e00, 0x7fff, r.uintLessThan(u32, 0x8000) }) | (r.uintLessThan(u32, 2) << 15);
                out[0] = 0xd2a0_0000 | (fc << 5) | x9; // movz x9, #fc, lsl 16
                out[1] = 0xd51b_4400 | x9; // msr fpcr, x9
                out[2] = 0x5280_0000 | (h << 5) | x9; // movz w9, #h
                out[3] = 0x1e27_0000 | (x9 << 5) | vn; // fmov sN, w9
                out[4] = 0x1ee2_4000 | (r.uintLessThan(u32, 2) << 15) | (vn << 5) | vd; // fcvt sD, hN / dD, hN
                out[5] = 0xd53b_4420 | kt.dst(r); // mrs xD, fpsr
                return 6;
            }
        },
        15, 16 => { // fcmp/fcmpe (register or #0.0), NZCV read
            const zero = r.boolean();
            out[0] = 0x1e20_2000 | ftype | ((if (zero) 0 else vm) << 16) | (vn << 5) | (r.uintLessThan(u32, 2) << 4) | (@as(u32, @intFromBool(zero)) << 3);
            out[1] = 0xd53b_4200 | kt.dst(r); // mrs xD, nzcv
            return 2;
        },
        else => { // fccmp/fccmpe after an integer compare, NZCV read
            out[0] = 0xeb00_001f | (kt.anyReg(r) << 16) | ((kt.anyReg(r) & 30) << 5); // cmp
            out[1] = 0x1e20_0400 | ftype | (vm << 16) | (r.uintLessThan(u32, 16) << 12) | (vn << 5) | (r.uintLessThan(u32, 2) << 4) | r.uintLessThan(u32, 16);
            out[2] = 0xd53b_4200 | kt.dst(r); // mrs xD, nzcv
            return 3;
        },
    }
    if (r.boolean()) {
        out[1] = 0xd53b_4420 | kt.dst(r); // mrs xD, fpsr
        out[2] = 0xd280_0200 | x9; // movz x9, #0x10 (IXC)
        out[3] = 0xd51b_4420 | x9; // msr fpsr, x9
        return 4;
    }
    return 1;
}

test "a64 jit: generic, NaN, infinite and tiny operands" {
    try kt.kind(.generic, genFpSpecial, .{ .rounds = 400, .words = 48 });
    try kt.kind(.generic, genFpSpecial, .{ .seed = 2, .rounds = 400, .words = 48 });
}

test "a64 jit: generic, loads into XZR" {
    try kt.kind(.generic, genXzrLoad, .{});
    try kt.kind(.generic, genXzrLoad, .{ .warm_tlb = true, .seed = 2, .words = 60 });
}

test "a64 jit: generic, scalar FP fast paths" {
    try kt.kind(.generic, genFp, .{ .rounds = 400, .words = 48 });
    try kt.kind(.generic, genFp, .{ .seed = 2, .rounds = 400, .words = 48 });
}

test "a64 jit: generic, fused multiply-add" {
    try kt.kind(.generic, genFma, .{ .rounds = 400, .words = 48 });
    try kt.kind(.generic, genFma, .{ .seed = 2, .rounds = 400, .words = 48 });
}

test "a64 jit: generic, inline forms" {
    try kt.kind(.generic, genFast, .{});
    try kt.kind(.generic, genFast, .{ .seed = 2, .words = 60 });
}

test "a64 jit: generic" {
    try kt.kind(.generic, genGeneric, .{});
    try kt.kind(.generic, genGeneric, .{ .warm_tlb = true, .seed = 2 });
    try kt.kind(.generic, genGeneric, .{ .rwx_code = true, .warm_tlb = true, .seed = 3, .rounds = 100 });
}

/// Scalar FRINTN/P/M/Z/A/X/I, FCVTNS/NU/PS/PU/MS/MU/AS/AU (S/D to W/X),
/// FNMUL and the fixed-point SCVTF/UCVTF/FCVTZS/FCVTZU (#fbits), with their
/// neighbours (FRINT opcode 001101, FCVTA with rmode != 0, FP16 as
/// interpreter calls, dp2 opcode 1001, a W form with scale < 32), on V0..V7 between
/// `genFp`'s words, over values that round differently by mode: FMOV
/// immediates (ties such as 0.5, 2.5, -1.5), values next to 2^23, 2^24,
/// 2^31, 2^32, 2^52, 2^53, 2^63 and 2^64 with a half or other fraction,
/// FPCR with every RMode, FZ and DN, FPSR clear or IXC; after half the ops
/// the flags they set (MRS FPSR, then MSR FPSR, XZR).
fn genFpRound(r: std.Random, out: []u32, pc: u64) usize {
    const vd = r.uintLessThan(u32, 8);
    const vn = r.uintLessThan(u32, 8);
    const vm = r.uintLessThan(u32, 8);
    const ftype: u32 = (if (r.uintLessThan(u32, 32) == 0) @as(u32, 3) else r.uintLessThan(u32, 2)) << 22;
    const xd = if (r.uintLessThan(u32, 8) == 0) 31 else kt.dst(r);
    const sf = kt.sf(r);
    const x9: u32 = 9;
    switch (r.uintLessThan(u32, 16)) {
        0, 1 => return genFp(r, out, pc),
        2 => { // a small exact value (FMOV immediate): halves, quarters, ...
            out[0] = 0x1e20_1000 | (r.uintLessThan(u32, 2) << 22) | (r.uintLessThan(u32, 256) << 13) | vd;
            return 1;
        },
        3 => { // a value next to a rounding or range limit into Vd
            const sign: u32 = r.uintLessThan(u32, 2) << 15;
            if (r.boolean()) {
                const exps = [_]u32{ 0x3fd, 0x3fe, 0x3ff, 0x400, 0x41d, 0x41e, 0x41f, 0x420, 0x432, 0x433, 0x434, 0x43d, 0x43e, 0x43f, 0x440, 0x000, 0x7ff };
                const e = exps[r.uintLessThan(usize, exps.len)];
                const top: u32 = sign | (e << 4) | switch (r.uintLessThan(u32, 4)) {
                    0 => 0,
                    1 => 8,
                    2 => 15,
                    else => r.uintLessThan(u32, 16),
                };
                out[0] = 0xd2e0_0000 | (top << 5) | x9; // movz x9, #top, lsl 48
                const mid: u32 = switch (r.uintLessThan(u32, 4)) {
                    0 => 0,
                    1 => 0x10, // the half of a value next to 2^31
                    2 => 0xffff,
                    else => r.uintLessThan(u32, 65536),
                };
                out[1] = 0xf2a0_0000 | (mid << 5) | x9; // movk x9, #mid, lsl 16
                const low: u32 = switch (r.uintLessThan(u32, 4)) {
                    0 => 0,
                    1 => 1,
                    2 => 0xffff,
                    else => r.uintLessThan(u32, 65536),
                };
                out[2] = 0xf280_0000 | (low << 5) | x9; // movk x9, #low
                out[3] = 0x9e67_0000 | (x9 << 5) | vd; // fmov dD, x9
                return 4;
            }
            const exps = [_]u32{ 0x7d, 0x7e, 0x7f, 0x80, 0x95, 0x96, 0x97, 0x9d, 0x9e, 0x9f, 0xa0, 0xbd, 0xbe, 0xbf, 0xc0, 0x00, 0xff };
            const e = exps[r.uintLessThan(usize, exps.len)];
            const top: u32 = sign | (e << 7) | switch (r.uintLessThan(u32, 4)) {
                0 => 0,
                1 => 0x40,
                2 => 0x7f,
                else => r.uintLessThan(u32, 128),
            };
            out[0] = 0x52a0_0000 | (top << 5) | x9; // movz w9, #top, lsl 16
            const low: u32 = switch (r.uintLessThan(u32, 4)) {
                0 => 0,
                1 => 1,
                2 => 0xffff,
                else => r.uintLessThan(u32, 65536),
            };
            out[1] = 0x7280_0000 | (low << 5) | x9; // movk w9, #low
            out[2] = 0x1e27_0000 | (x9 << 5) | vd; // fmov sD, w9
            return 3;
        },
        4 => { // FPCR: any RMode, FZ, DN
            const fc: u32 = (r.uintLessThan(u32, 8) << 6) | (r.uintLessThan(u32, 2) << 9); // of FPCR >> 16
            out[0] = 0xd2a0_0000 | (fc << 5) | x9; // movz x9, #fc, lsl 16
            out[1] = 0xd51b_4400 | x9; // msr fpcr, x9
            return 2;
        },
        5 => { // FPSR: 0 or IXC
            out[0] = 0xd280_0000 | ((if (r.boolean()) @as(u32, 0) else 0x10) << 5) | x9;
            out[1] = 0xd51b_4420 | x9; // msr fpsr, x9
            return 2;
        },
        6, 7, 8 => { // FRINT*: opcode 001000 .. 001111 (001101 reserved)
            const opc: u32 = if (r.uintLessThan(u32, 16) == 0) 0b001101 else ([_]u32{ 8, 9, 10, 11, 12, 14, 15 })[r.uintLessThan(usize, 7)];
            out[0] = 0x1e20_4000 | ftype | (opc << 15) | (vn << 5) | vd;
        },
        9, 10, 11 => { // FCVT{N,P,M,Z,A}{S,U} to W/X (FCVTA with rmode != 0 reserved)
            const rmode: u32 = if (r.uintLessThan(u32, 3) == 0) 0 else r.uintLessThan(u32, 4);
            const opc: u32 = r.uintLessThan(u32, 2) | (if (r.uintLessThan(u32, 3) == 0 and (rmode == 0 or r.uintLessThan(u32, 8) == 0)) @as(u32, 4) else 0);
            out[0] = 0x1e20_0000 | sf | ftype | (rmode << 19) | (opc << 16) | (vn << 5) | xd;
        },
        12 => out[0] = 0x1e20_0800 | ftype | (vm << 16) | ((if (r.uintLessThan(u32, 16) == 0) @as(u32, 9) else 8) << 12) | (vn << 5) | vd, // fnmul (dp2 opcode 1001 reserved)
        13 => { // SCVTF/UCVTF (fixed point), the integer from x9 half the time
            const scale: u32 = if (sf == 0 and r.uintLessThan(u32, 16) != 0) 32 + r.uintLessThan(u32, 32) else r.uintLessThan(u32, 64);
            out[0] = 0x1e02_0000 | sf | ftype | (r.uintLessThan(u32, 2) << 16) | (scale << 10) | ((if (r.boolean()) x9 else kt.anyReg(r)) << 5) | vd;
        },
        else => { // FCVTZS/FCVTZU (fixed point)
            const scale: u32 = if (sf == 0 and r.uintLessThan(u32, 16) != 0) 32 + r.uintLessThan(u32, 32) else r.uintLessThan(u32, 64);
            out[0] = 0x1e18_0000 | sf | ftype | (r.uintLessThan(u32, 2) << 16) | (scale << 10) | (vn << 5) | xd;
        },
    }
    if (r.boolean()) {
        out[1] = 0xd53b_4420 | kt.dst(r); // mrs xD, fpsr
        out[2] = 0xd51b_4420 | 31; // msr fpsr, xzr
        return 3;
    }
    return 1;
}

test "a64 jit: generic, rounding, directed conversions, FNMUL, fixed point" {
    try kt.kind(.generic, genFpRound, .{ .rounds = 400, .words = 48 });
    try kt.kind(.generic, genFpRound, .{ .seed = 2, .rounds = 400, .words = 48 });
}

test "a64 jit: generic, genFpRound draws every new inline form" {
    // frint: rnd * 2 + h; cvtr: 16 + rnd * 8 + op * 4 + h * 2 + q; cvta:
    // 40 + op * 4 + h * 2 + q; FNMUL: 48 + h; fixed cvtf: 50 + op * 4 + h *
    // 2 + q; fixed cvtz: 58 + the same.
    var seen = [_]u32{0} ** 66;
    var prng = std.Random.DefaultPrng.init(1);
    const r = prng.random();
    var buf: [8]u32 = undefined;
    for (0..20000) |_| {
        const k = genFpRound(r, &buf, kt.code_va);
        for (buf[0..k]) |w| {
            const f = gen.decode(w) orelse continue;
            const shape: usize = @as(usize, f.op & 1) * 4 + @as(usize, f.h) * 2 + @intFromBool(f.q);
            const i: ?usize = switch (f.kind) {
                .frint => @as(usize, f.rnd) * 2 + f.h,
                .cvtr => 16 + @as(usize, f.rnd) * 8 + shape,
                .cvta => 40 + shape,
                .farith => if (f.neg) 48 + @as(usize, f.h) else null,
                .cvtf => if (f.fbits != 0) 50 + shape else null,
                .cvtz => if (f.fbits != 0) 58 + shape else null,
                else => null,
            };
            if (i) |j| seen[j] += 1;
        }
    }
    for (seen, 0..) |n, j| {
        if (j == 10 or j == 11) continue; // frint rnd 5: reserved
        if (n == 0) {
            std.debug.print("genFpRound: form {d} never drawn\n", .{j});
            return error.TestUnexpectedResult;
        }
    }
}

/// FMADD, FMSUB, FNMADD, FNMSUB (S and D) whose exact result is zero from
/// non-zero operands: Va = Vn * Vm by FMUL (exact for short significands,
/// rounded near the ends of the range), FNEG of Va at random, then any of
/// the four forms, so that half the picks cancel exactly; operands with a
/// 1-4 bit significand (MOVZ, FMOV) and exponents from the denormals to the
/// largest (products that underflow leave a tiny non-zero result: the
/// near-cancellation), full significands at exponents whose products lie
/// next to the smallest normal (a residual that rounds to zero, with UFC
/// and IXC), signed zeros, FMOV immediates; `genFma`'s words in
/// between (product errors, edge values, FPCR, FPSR); FPSR with IXC set or
/// clear before the FMA, read after half of them.
fn genFmaZero(r: std.Random, out: []u32, pc: u64) usize {
    const vreg = struct {
        fn f(rr: std.Random) u32 {
            return rr.uintLessThan(u32, 8);
        }
    }.f;
    const vd = vreg(r);
    const vn = vreg(r);
    const vm = vreg(r);
    const va = vreg(r);
    const dbl = r.boolean();
    const ftype: u32 = @as(u32, @intFromBool(dbl)) << 22;
    const x9: u32 = 9;
    switch (r.uintLessThan(u32, 12)) {
        0, 1 => return genFma(r, out, pc),
        2, 3, 4 => { // a short significand at an exponent from the whole range into Vd
            const sign: u32 = r.uintLessThan(u32, 2) << 15;
            if (dbl) {
                const exps = [_]u32{ 0x000, 0x001, 0x002, 0x1ff, 0x200, 0x219, 0x21a, 0x21b, 0x243, 0x244, 0x245, 0x3fe, 0x3ff, 0x400, 0x401, 0x5b4, 0x5b5, 0x7fd, 0x7fe };
                const e = exps[r.uintLessThan(usize, exps.len)];
                out[0] = 0xd2e0_0000 | ((sign | (e << 4) | r.uintLessThan(u32, 16)) << 5) | x9; // movz x9, #top, lsl 48
                out[1] = 0x9e67_0000 | (x9 << 5) | vd; // fmov dD, x9
                return 2;
            }
            const exps = [_]u32{ 0x00, 0x01, 0x02, 0x3f, 0x40, 0x4a, 0x4b, 0x4c, 0x7e, 0x7f, 0x80, 0x81, 0xb3, 0xb4, 0xfd, 0xfe };
            const e = exps[r.uintLessThan(usize, exps.len)];
            out[0] = 0x52a0_0000 | ((sign | (e << 7) | (r.uintLessThan(u32, 16) << 3)) << 5) | x9; // movz w9, #top, lsl 16
            out[1] = 0x1e27_0000 | (x9 << 5) | vd; // fmov sD, w9
            return 2;
        },
        5 => { // a small exact value (FMOV immediate)
            out[0] = 0x1e20_1000 | ftype | (r.uintLessThan(u32, 256) << 13) | vd;
            return 1;
        },
        6 => { // FPSR: IXC or clear
            out[0] = 0xd280_0000 | ((if (r.boolean()) @as(u32, 0) else 0x10) << 5) | x9;
            out[1] = 0xd51b_4420 | x9; // msr fpsr, x9
            return 2;
        },
        7 => { // a full significand at an exponent where two of them multiply to about the smallest normal
            const sign: u32 = r.uintLessThan(u32, 2) << 15;
            if (dbl) {
                const exps = [_]u32{ 0x1f0, 0x1ff, 0x200, 0x210, 0x219, 0x21a, 0x21b, 0x21c, 0x230 };
                const e = exps[r.uintLessThan(usize, exps.len)];
                out[0] = 0xd2e0_0000 | ((sign | (e << 4) | r.uintLessThan(u32, 16)) << 5) | x9; // movz x9, #top, lsl 48
                out[1] = 0xf2c0_0000 | (r.uintLessThan(u32, 65536) << 5) | x9; // movk x9, #r, lsl 32
                out[2] = 0xf280_0000 | (r.uintLessThan(u32, 65536) << 5) | x9; // movk x9, #r
                out[3] = 0x9e67_0000 | (x9 << 5) | vd; // fmov dD, x9
                return 4;
            }
            const exps = [_]u32{ 0x38, 0x3f, 0x40, 0x45, 0x4a, 0x4b, 0x4c, 0x4d, 0x55 };
            const e = exps[r.uintLessThan(usize, exps.len)];
            out[0] = 0x52a0_0000 | ((sign | (e << 7) | r.uintLessThan(u32, 128)) << 5) | x9; // movz w9, #top, lsl 16
            out[1] = 0x7280_0000 | (r.uintLessThan(u32, 65536) << 5) | x9; // movk w9, #r
            out[2] = 0x1e27_0000 | (x9 << 5) | vd; // fmov sD, w9
            return 3;
        },
        else => {},
    }
    // Va = Vn * Vm, negated at random, then one of the four forms.
    var i: usize = 0;
    out[i] = 0x1e20_0800 | ftype | (vm << 16) | (vn << 5) | va; // fmul
    i += 1;
    if (r.boolean()) {
        out[i] = 0x1e21_4000 | ftype | (va << 5) | va; // fneg
        i += 1;
    }
    out[i] = 0x1f00_0000 | ftype | (r.uintLessThan(u32, 2) << 21) | (vm << 16) | (r.uintLessThan(u32, 2) << 15) | (va << 10) | (vn << 5) | vd;
    i += 1;
    if (r.boolean()) {
        out[i] = 0xd53b_4420 | kt.dst(r); // mrs xD, fpsr
        i += 1;
    }
    return i;
}

test "a64 jit: generic, fused multiply-add with exact cancellations" {
    try kt.kind(.generic, genFmaZero, .{ .rounds = 400, .words = 48 });
    try kt.kind(.generic, genFmaZero, .{ .seed = 2, .rounds = 400, .words = 48 });
}
