// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
const std = @import("std");
const builtin = @import("builtin");
const c = @import("state.zig");
const d = @import("decode.zig");
const ops = @import("ops.zig");
const opexec = @import("opexec.zig");
const core = @import("../cpu/core.zig");
const kwemu = @import("../emu/kwemu.zig");
const jc = @import("../emu/jitcore.zig");
const jit = @import("jit/emit.zig");
const Op = ops.Op;
const Cpu = kwemu.Cpu;
const Block = kwemu.Block;
const Regs = c.Regs;

pub const max_block = 64;
const page_mask: u64 = 0xfff;
const key_compat_bit: u64 = 1 << 63;
const cross_slots: usize = (@sizeOf(d.Insn) + @sizeOf(Op) - 1) / @sizeOf(Op);

pub const Blocks = struct {
    /// x86 blocks have their own sets in the block cache (kwemu.zig `blockSetFor`).
    pub const x86 = true;
    pub const max_slots = max_block + 1 + 60;
    pub const LookupError = core.Error;

    comptime {
        std.debug.assert(2 + cross_slots <= max_slots);
        std.debug.assert(@alignOf(d.Insn) <= @alignOf(kwemu.Slot));
    }

    pub inline fn check(_: u64) LookupError!void {}

    pub fn validate(cpu: *Cpu, b: *const Block) bool {
        const page = b.host & ~page_mask;
        const arena = cpu.opArena(Op);
        const at = cpu.opIndex(b.op);
        const o = arena[at..][0..b.ninsn];
        const raw: [*]const u8 = @ptrCast(arena + at + b.n);
        if (o[0].h == .step_cross) {
            const first_off = o[0].off;
            const avail = @as(usize, 4096) - @as(usize, first_off);
            for (0..avail) |k| {
                if (Cpu.hostRead(u8, page + first_off + k) != raw[k]) return false;
            }
            return true;
        }
        // A block's instructions follow one another in its page, and so do
        // their recorded bytes. A cross op's bytes on the next page are
        // checked as it runs.
        const last = o[b.ninsn - 1];
        const first: usize = o[0].off;
        const n = @as(usize, last.off) + (if (last.h == .cross) last.sz else last.len) - first;
        return sameBytes(page + first, raw, n);
    }

    /// Guest memory at `host` holds the `n` bytes at `raw`; reads neither
    /// past them.
    inline fn sameBytes(host: u64, raw: [*]const u8, n: usize) bool {
        const eq = struct {
            inline fn f(comptime T: type, h: u64, r: [*]const u8, at: usize) bool {
                return Cpu.hostRead(T, h + at) == std.mem.readInt(T, r[at..][0..@sizeOf(T)], .little);
            }
        }.f;
        if (n >= 8) {
            var k: usize = 0;
            while (k + 8 < n) : (k += 8) {
                if (!eq(u64, host, raw, k)) return false;
            }
            return eq(u64, host, raw, n - 8);
        }
        if (n >= 4) return eq(u32, host, raw, 0) and eq(u32, host, raw, n - 4);
        for (0..n) |k| {
            if (!eq(u8, host, raw, k)) return false;
        }
        return true;
    }

    pub fn decode(cpu: *Cpu, b: *Block, key: u64, host: u64) void {
        const is_compat = (key >> 32) == 0x8000_0000;
        const pc = if (is_compat) key & 0xffff_ffff else key;
        const start: u32 = @intCast(cpu.priv.ops_used);
        const arena = cpu.opArena(Op);
        const o = arena[start..][0 .. max_block + 1];
        var raw_buf: [max_block * 15]u8 = undefined;
        var raw_len: usize = 0;
        const page = host & ~page_mask;
        const vpage = pc & ~page_mask;
        var n: usize = 0;
        var cur = pc;
        var end = false;
        var mask: u64 = 0;
        var cross_inner: ?Op = null;
        // SIMD VEX forms require enabled XMM/YMM state. Keep raw CPUID
        // features intact; integer BMI VEX forms do not depend on XCR0.
        const isa = cpu.priv.x64.isa & (if (cpu.priv.x64.avx_disabled) ~c.featureBit(.avx) else std.math.maxInt(u64));

        while (n < max_block) {
            const off = cur & page_mask;
            var reader: d.PageReader = .{ .page = page, .off = off };
            const insn = d.decode(&reader, is_compat) catch |e| switch (e) {
                error.CrossPage => {
                    if (crossOp(cpu, page, off, cur, is_compat, isa, raw_len, n)) |x| {
                        for (0..x.insn.len) |k| raw_buf[raw_len + k] = x.insn.raw[k];
                        mask |= chunkBits(off, page_mask);
                        raw_len += x.insn.len;
                        o[n] = x.op;
                        cross_inner = x.inner;
                        n += 1;
                        cur = if (is_compat) (cur +% x.insn.len) & 0xffff_ffff else (cur +% x.insn.len);
                        break;
                    }
                    if (n == 0) {
                        const avail = 4096 - off;
                        for (0..avail) |k| {
                            raw_buf[k] = Cpu.hostRead(u8, page + off + k);
                        }
                        raw_len = @intCast(avail);
                        mask |= @as(u64, 1) << @intCast(off >> 6);
                        o[0] = .{ .h = .step_cross, .off = @intCast(off), .len = 0 };
                        n = 1;
                        end = true;
                        break;
                    }
                    break;
                },
                error.TooLong, error.InvalidVex => {
                    if (n == 0) {
                        // Cache every byte consumed in recognizing the fault,
                        // so changing any prefix or VEX byte invalidates it.
                        const consumed = reader.off - off;
                        for (0..consumed) |k| raw_buf[k] = Cpu.hostRead(u8, page + off + k);
                        raw_len = @intCast(consumed);
                        mask |= chunkBits(off, off + consumed - 1);
                        // No complete instruction was decoded: match step's
                        // zero illegal-instruction metadata, not a prefix byte.
                        o[0] = .{ .h = .trap_ill, .aux = @intFromBool(e == error.TooLong), .off = @intCast(off), .len = @intCast(consumed) };
                        n = 1;
                        end = true;
                    }
                    break;
                },
                error.PageFault, error.GeneralProtection, error.StackSegment, error.AlignmentCheck => unreachable,
            };

            const dec = ops.decode(insn, cur, @intCast(off), @intCast(raw_len), isa);
            for (0..insn.len) |k| {
                raw_buf[raw_len + k] = insn.raw[k];
            }
            const end_off = off + insn.len - 1;
            mask |= chunkBits(off, end_off);
            raw_len += insn.len;
            cur = if (is_compat) (cur +% insn.len) & 0xffff_ffff else (cur +% insn.len);
            var op = dec.op;
            end = dec.ends;
            if (end and n + 1 < max_block and op.h == .jcc_exit) {
                if (dec.target != pc) {
                    op.h = .jcc_side;
                    end = false;
                }
            }
            o[n] = op;
            n += 1;
            if (end or (cur & page_mask) == 0 or (cur & ~page_mask) != vpage) break;
        }

        const ninsn = n;
        if (!end and o[n - 1].h != .step_cross) {
            o[n] = .{ .h = .goto, .imm = cur };
            n += 1;
        }

        const raw_slots = (raw_len + 15) / 16;
        while ((raw_len & 3) != 0) : (raw_len += 1) raw_buf[raw_len] = 0;
        const dst_words: [*]volatile u32 = @ptrCast(arena + start + n);
        const n_words = raw_len / 4;
        for (0..n_words) |k| {
            dst_words[k] = std.mem.readInt(u32, raw_buf[k * 4 ..][0..4], .little);
        }
        const crossing = o[0].h == .step_cross;
        // A crossing wrapper owns one op and one raw-fragment slot. Its
        // decoded instruction is private nursery data, never a second
        // dependency of the block's generation or compiled code.
        if (crossing) crossInsn(cpu, start).len = 0;
        // A cross op's decoded op follows the raw bytes (jit/emit.zig slots).
        if (cross_inner) |inner| {
            o[n - 2].e = @intCast(n + raw_slots);
            arena[start + n + raw_slots] = inner;
        }
        cpu.priv.ops_used += n + raw_slots + @as(usize, if (crossing) cross_slots else 0) + @intFromBool(cross_inner != null);
        b.* = .{
            .pc = key,
            .tgen = 0,
            .host = host,
            .end_pc = cur,
            .op = start,
            .n = @intCast(n),
            .sp_mask = 0,
            .ninsn = @intCast(ninsn),
            .mask = mask,
        };
    }
};

/// Reads an instruction's bytes from the end of one page on into the next.
const TwoPageReader = struct {
    page: u64,
    page2: u64,
    off: u64,

    pub inline fn next(self: *TwoPageReader) d.DecodeError!u8 {
        const b = try self.peek();
        self.off += 1;
        return b;
    }

    pub inline fn peek(self: *TwoPageReader) d.DecodeError!u8 {
        if (self.off >= 4096 + 15) return error.TooLong;
        return if (self.off < 4096) Cpu.hostRead(u8, self.page + self.off) else Cpu.hostRead(u8, self.page2 + self.off - 4096);
    }
};

const CrossOp = struct { insn: d.Insn, op: Op, inner: Op };

/// An instruction at page offset `off` (op n of the block, its bytes from
/// raw offset `raw_off`) that crosses the page end, as a cross op: when the
/// next page is mapped executable now and the instruction is one compiled
/// code runs in line (no terminator, no reference-executor op). Its bytes
/// on the next page are not part of the block's validation: the cross op
/// compares them with that page's bytes, through its exec mapping, each
/// time it runs. Anything else ends the block before it (a step_cross
/// block of its own).
fn crossOp(cpu: *Cpu, page: u64, off: u64, pc: u64, is_compat: bool, isa: u64, raw_off: usize, n: usize) ?CrossOp {
    if (!jc.enabled) return null;
    var va2 = (pc & ~page_mask) +% 4096;
    if (is_compat) va2 &= 0xffff_ffff;
    // A next page past the canonical half faults (#GP) as a fetch.
    if (va2 >> 47 != 0) return null;
    const host2 = cpu.execHostOf(va2) catch return null;
    var reader: TwoPageReader = .{ .page = page, .page2 = host2 & ~page_mask, .off = off };
    const insn = d.decode(&reader, is_compat) catch return null;
    const avail = 4096 - off;
    if (insn.len <= avail) return null;
    // The cross op, its goto, the raw bytes and the decoded op must fit.
    const raw_total = raw_off + insn.len;
    if (n + 2 + (raw_total + 15) / 16 + 1 > Blocks.max_slots) return null;
    const dec = ops.decode(insn, pc, @intCast(off), @intCast(raw_off), isa);
    if (dec.ends or jit.family(dec.op.h) == .none or jit.family(dec.op.h) == .branch or !jit.supported(dec.op)) return null;
    const u = jit.usage(dec.op);
    return .{
        .insn = insn,
        .inner = dec.op,
        .op = .{
            .h = .cross,
            .off = @intCast(off),
            .len = insn.len,
            .sz = @intCast(avail),
            .d = @as(u8, @intFromBool(u.fs_read)) | (@as(u8, @intFromBool(u.flags_read)) << 1) | (@as(u8, @intFromBool(u.flags_write)) << 2),
            .imm = @as(u64, u.read) | (@as(u64, u.write) << 16) | (@as(u64, u.vread) << 32) | (@as(u64, u.vwrite) << 48),
        },
    };
}

fn crossInsn(cpu: *Cpu, at: usize) *d.Insn {
    return @ptrCast(@alignCast(cpu.opArena(Op) + at + 2));
}

/// Validate bytes through current executable mappings on every use. In
/// particular, the second page need not be marked as decoded code. Read
/// the first fragment before translating the second page: changed prefixes
/// can shorten the instruction or fault without fetching that page at all.
fn crossMatches(s: c.St, pc: u64, insn: *const d.Insn) c.Error!bool {
    const first = @min(@as(usize, insn.len), 4096 - @as(usize, @intCast(pc & page_mask)));
    const host = try s.m.execHostOf(pc);
    for (0..first) |k| {
        if (Cpu.hostRead(u8, host + k) != insn.raw[k]) return false;
    }
    if (first < insn.len) {
        const tail = try s.m.execHostOf(c.maskVa(s.r, pc +% first));
        for (first..insn.len) |k| {
            if (Cpu.hostRead(u8, tail + k - first) != insn.raw[k]) return false;
        }
    }
    return true;
}

noinline fn stepCross(s: c.St, cached: *d.Insn) c.Error!c.Exit {
    c.beginInstruction(s);
    const pc = c.maskVa(s.r, s.r.rip);
    _ = try c.checkAccessVa(s, pc);
    if (cached.len == 0 or !try crossMatches(s, pc, cached)) {
        cached.len = 0;
        var reader: d.CpuReader = .{ .cpu = s.m, .pc = pc, .is_compat = s.r.is_compat != 0 };
        cached.* = d.decode(&reader, s.r.is_compat != 0) catch |err| switch (err) {
            error.PageFault => return error.PageFault,
            error.TooLong => return c.gpf(s),
            error.InvalidVex => return c.ill(s, 0),
            error.CrossPage, error.GeneralProtection, error.StackSegment, error.AlignmentCheck => unreachable,
        };
    }
    const next = c.maskVa(s.r, pc +% cached.len);
    const result = try d.execInsn(s, cached.*, next);
    if (result == .next) s.r.rip = next;
    return result;
}

inline fn chunkBits(lo_off: u64, hi_off: u64) u64 {
    const lo: u6 = @intCast(lo_off >> 6);
    const hi: u6 = @intCast(hi_off >> 6);
    const top: u64 = if (hi == 63) std.math.maxInt(u64) else (@as(u64, 2) << hi) - 1;
    return top & ~((@as(u64, 1) << lo) - 1);
}

pub fn pcAt(cpu: *Cpu, b: *const Block, k: usize) u64 {
    const base_pc = if ((b.pc >> 32) == 0x8000_0000) b.pc & 0xffff_ffff else b.pc;
    const vpage = base_pc & ~page_mask;
    if (k >= b.ninsn) return b.end_pc;
    const op = cpu.opArena(Op)[cpu.opIndex(b.op) + k];
    return vpage + op.off;
}

pub const multi_cpu = c.smp or builtin.is_test;

inline fn epochNow() u64 {
    if (!multi_cpu) return 0;
    return @as(*const volatile u64, &kwemu.x64_code_epoch.v).*;
}

inline fn markEpochNow() u64 {
    if (!multi_cpu) return 0;
    return @atomicLoad(u64, &kwemu.x64_mark_epoch.v, .acquire);
}

pub fn epochInit(cpu: *Cpu) void {
    if (!multi_cpu) return;
    cpu.priv.x64.seen_epoch = epochNow();
    cpu.priv.x64.epoch_ptr = @intFromPtr(&kwemu.x64_code_epoch.v);
    cpu.priv.x64.seen_mark_epoch = markEpochNow();
}

noinline fn markCatchUp(cpu: *Cpu, m: u64) void {
    cpu.priv.x64.seen_mark_epoch = m;
    cpu.syncX64WriteTlb();
}

inline fn markCheck(cpu: *Cpu) void {
    if (!multi_cpu) return;
    const m = markEpochNow();
    if (m != cpu.priv.x64.seen_mark_epoch) markCatchUp(cpu, m);
}

inline fn epochCheck(cpu: *Cpu) bool {
    if (!multi_cpu) return false;
    markCheck(cpu);
    const e = epochNow();
    if (e == cpu.priv.x64.seen_epoch) return false;
    epochCatchUp(cpu, e);
    return true;
}

noinline fn epochCatchUp(cpu: *Cpu, e: u64) void {
    cpu.priv.x64.seen_epoch = e;
    cpu.retireAll();
}

pub inline fn quiet(cpu: *Cpu) bool {
    if (cpu.irq_pending) |p| if (p.* != 0) return false;
    return !epochCheck(cpu);
}

pub const StopTier = enum(u32) { none = 0, entry = 1, reference = 2, decoded = 3, compiled = 4, budget = 5 };

fn event(cpu: *Cpu, kind: core.Kind, access: u32, addr: u64, insn: u64) u32 {
    cpu.ev = .{ .kind = @intFromEnum(kind), .access = access, .addr = addr, .insn = insn };
    return @intFromEnum(kind);
}

pub fn stopEvent(cpu: *Cpu, kind: core.Kind, tier_: StopTier, block_pc: u64) u32 {
    cpu.priv.x64.stop_tier = @intFromEnum(tier_);
    cpu.priv.x64.stop_block = block_pc;
    return event(cpu, kind, 0, 0, 0);
}

pub fn trapEvent(cpu: *Cpu, regs: *Regs) u32 {
    const h = &cpu.priv.hart;
    cpu.finishSmc();
    return switch (h.trap) {
        .syscall => event(cpu, .syscall, 0, 0, h.trap_val),
        .breakpoint => event(cpu, .breakpoint, 0, regs.rip, h.trap_val),
        .misaligned => event(cpu, .misaligned, 0, h.trap_val, 0),
        .fpe => event(cpu, .fpe, 0, regs.rip, h.trap_val),
        .gpf => event(cpu, .gpf, 0, regs.rip, h.trap_val),
        .entropy => event(cpu, .entropy, 0, 0, h.trap_val),
        else => event(cpu, .illegal, 0, regs.rip, h.trap_val),
    };
}

/// The work of REP string instructions beyond one instruction each
/// (ctrl.execString), taken from the budget.
inline fn takeRepCharge(cpu: *Cpu) u64 {
    const charge = cpu.priv.x64.rep_charge;
    if (charge != 0) cpu.priv.x64.rep_charge = 0;
    return charge;
}

pub fn run(cpu: *Cpu, regs: *Regs) u32 {
    const start = cpu.budget;
    var left = start;
    defer {
        left -|= takeRepCharge(cpu);
        cpu.budget = left;
        cpu.icount +%= start - left;
    }
    _ = epochCheck(cpu);
    cpu.priv.x64.debug_changed = false;
    const irq = cpu.irq_pending;
    if (irq) |p| if (p.* != 0 and regs.interrupt_shadow == 0) return stopEvent(cpu, .interrupt, .entry, 0);
    if (jc.enabled) cpu.priv.jit.run_regs = @intFromPtr(regs);
    defer if (jc.enabled) {
        cpu.priv.jit.run_regs = 0;
    };
    if (jc.enabled) jit.C.fpRelevel(cpu);
    const x: [*]u64 = @ptrCast(&regs.gpr);
    const h = &cpu.priv.hart;
    const s: c.St = .{ .r = regs, .h = h, .m = cpu };
    c.noteEasy(s);
    var arena = cpu.opArena(Op);
    var xs: u32 = std.math.maxInt(u32);
    var left_region = false;
    var xk: u32 = 0;
    var xb: *const Block = undefined;

    while (true) {
        left -|= takeRepCharge(cpu);
        if (cpu.priv.x64.debug_changed) return stopEvent(cpu, .interrupt, .decoded, 0);
        if (left == 0) {
            if (jc.enabled) jit.C.fpSample(cpu, xs);
            return stopEvent(cpu, .budget, .budget, 0);
        }
        cpu.priv.x64.mem_segment = 0;
        const pc_va = c.maskVa(regs, regs.rip);
        _ = c.checkAccessVa(s, pc_va) catch {
            _ = c.gpf(s);
            return trapEvent(cpu, regs);
        };
        const key = pc_va | (@as(u64, @intFromBool(regs.is_compat != 0)) << 63);
        const b = cpu.lookupIn(Blocks, key) catch {
            left_region = false;
            return event(cpu, .fault, cpu.priv.fault_access, cpu.priv.fault_addr, 0);
        };
        if (jc.enabled and left_region) {
            if (kwemu.stats_on) jit.C.countNext(cpu, xk, xb, b, xs);
            left_region = false;
            if (jit.C.noteExit(cpu, xs, b)) continue;
        }
        var blk = b;
        var first_op = arena + cpu.opIndex(blk.op);
        if (blk.ninsn > left or first_op[0].h == .step_cross) {
            kwemu.count(cpu, "single_steps", 1);
            if (kwemu.stats_on and first_op[0].h == .step_cross) {
                cpu.priv.stats.op_hist[@intFromEnum(ops.H.step_cross)] += 1;
                opexec.countCrossStep(cpu, pc_va, regs.is_compat != 0);
            }
            const e = (if (first_op[0].h == .step_cross)
                stepCross(s, crossInsn(cpu, cpu.opIndex(blk.op)))
            else
                d.step(s)) catch |err| {
                cpu.finishSmc();
                if (err != error.PageFault) {
                    _ = c.accessTrap(s, err);
                    return trapEvent(cpu, regs);
                }
                return event(cpu, .fault, cpu.priv.fault_access, cpu.priv.fault_addr, 0);
            };
            cpu.finishSmc();
            c.noteEasy(s);
            switch (e) {
                .next => left -= 1,
                .jump => {
                    left -= 1;
                    if (irq) |p| if (p.* != 0 and regs.interrupt_shadow == 0) return stopEvent(cpu, .interrupt, .reference, pc_va);
                },
                .trap => {
                    if (c.retiredTrap(h)) left -= 1;
                    return trapEvent(cpu, regs);
                },
            }
            _ = epochCheck(cpu);
            continue;
        }

        kwemu.count(cpu, "blocks", 1);
        kwemu.count(cpu, "block_insns", blk.ninsn);
        const b_insns = blk.ninsn;
        left -= b_insns;
        var o = first_op;
        var cap = left;

        // No compiled code while the checks it leaves out are needed
        // (state.Priv.easy_seg), nor counting towards any.
        const native = jc.enabled and cpu.priv.x64.easy_seg != 0;
        if (native) {
            const go = jit.C.ready(cpu, blk);
            if (go == .again) {
                // As in src/a64/tier.zig: a flush came during the compile, or
                // the caches grew instead (the block table and the op arena
                // moved), so blk may be gone.
                left += b_insns;
                arena = cpu.opArena(Op);
                continue;
            }
            if (go == .compiled) {
                // Pages this CPU has just published (a decode, a compile)
                // moved the mark epoch too: catch up, or the compiled poll
                // (jit/emit.zig) leaves at its first back edge.
                markCheck(cpu);
                // The first instruction may begin in a shadow or with RF
                // set; compiled code stops after an op that leaves either.
                c.beginInstruction(s);
                var entered = blk;
                var jl: u64 = 0;
                var ret: u64 = 0;
                while (true) {
                    jl = @min(left, jc.max_jl);
                    ret = jc.enter(cpu, entered, x, jl);
                    // The module that returned (with chaining, maybe not blk's):
                    // noteExit compares it with the target's, as chainOut does.
                    xs = jc.lastSlot(cpu);
                    left = left - jl + (ret >> 8);
                    blk = jc.lastBlock(cpu);
                    // A page-window probe of blk's self-loop (its own module)
                    // missed and filled the TLB before the pass ran
                    // (jc.code_retry): enter it again at once, charged as
                    // above; no interrupt or epoch check, as nothing ran.
                    if (ret & 0xff != jc.code_retry) break;
                    left -= blk.ninsn;
                    entered = blk;
                }
                first_op = arena + cpu.opIndex(blk.op);
                const code: u32 = @intCast(ret & 0xff);
                if (kwemu.stats_on) {
                    const st = &cpu.priv.stats.jit;
                    const charged = b_insns +% (jl -% (ret >> 8));
                    st.insns += if (code >= jc.code_side)
                        charged - (blk.ninsn - (code - jc.code_side + 1))
                    else if (code >= jc.code_done)
                        charged
                    else
                        charged - (blk.ninsn - code);
                    if (code < jc.code_done) {
                        st.handbacks += 1;
                        st.hb[@intFromEnum(first_op[code].h)] += 1;
                    }
                    xk = jit.C.countExit(cpu, blk, code);
                    xb = blk;
                }
                const blk_va = if ((blk.pc >> 32) == 0x8000_0000) blk.pc & 0xffff_ffff else blk.pc;
                if (code >= jc.code_done) {
                    if (code >= jc.code_side) left += blk.ninsn - (code - jc.code_side + 1);
                    left_region = true;
                    if (irq) |p| if (p.* != 0 and regs.interrupt_shadow == 0) {
                        jit.C.fpSample(cpu, xs);
                        return stopEvent(cpu, .interrupt, .compiled, blk_va);
                    };
                    _ = epochCheck(cpu);
                    continue;
                }
                jc.handedBack(cpu);
                const fp_fail = jc.fpHandBackFor(cpu, xs, blk, cpu.icount +% (start - left), true);
                jc.ivHandBack(cpu, xs, blk, jc.missedOp(cpu, code), fp_fail);
                if (!fp_fail) jc.spanHandBack(cpu, xs, blk, code, cpu.icount +% (start - left), true);
                o = first_op + code;
                cap = 0;
            } else if (blk.jx.st != jc.never) {
                cap = @min(left, blk.jx.st / jit.C.count_rate);
                jc.ivEnter(blk, jit.selfLoop, first_op);
            }
        }

        const blk_va = if ((blk.pc >> 32) == 0x8000_0000) blk.pc & 0xffff_ffff else blk.pc;
        const raw_base: [*]const u8 = @ptrCast(first_op + blk.n);
        const vpage = blk_va & ~page_mask;
        const res = opexec.runOps(o, first_op, raw_base, regs, cpu, blk_va, vpage, blk.ninsn, cap);
        const passes = cap - res.left;
        left -= passes;
        if (native and passes != 0) {
            if (blk.jx.st != jc.never and blk.jx.st < jc.compiled and blk.jx.hits != jc.iv_not_loop) jc.ivCount(blk, 0, passes);
            jc.loopDone(blk, passes * jit.C.count_rate);
        }

        if (res.next == .done) {
            if (irq) |p| if (p.* != 0 and regs.interrupt_shadow == 0) return stopEvent(cpu, .interrupt, .decoded, blk_va);
            _ = epochCheck(cpu);
            continue;
        }
        const k: usize = (@intFromPtr(res.op) - @intFromPtr(first_op)) / @sizeOf(Op);
        if (res.next == .side) {
            left += blk.ninsn - (k + 1);
            cpu.finishSmc();
            if (irq) |p| if (p.* != 0 and regs.interrupt_shadow == 0) return stopEvent(cpu, .interrupt, .decoded, blk_va);
            _ = epochCheck(cpu);
            continue;
        }
        left += blk.ninsn - k;
        cpu.finishSmc();
        switch (res.next) {
            .done, .side, .cross => unreachable,
            .fault => {
                regs.rip = pcAt(cpu, blk, k);
                return event(cpu, .fault, cpu.priv.fault_access, cpu.priv.fault_addr, 0);
            },
            .trap => {
                if (c.retiredTrap(h)) {
                    left -= 1;
                } else {
                    regs.rip = pcAt(cpu, blk, k);
                }
                return trapEvent(cpu, regs);
            },
        }
    }
}
