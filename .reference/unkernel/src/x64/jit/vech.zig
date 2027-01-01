// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa
//
// vec_h (ops_h.zig) compiled: a memory operand's checks inline (a TLB miss,
// a page crossing, a misaligned legacy operand or RFLAGS.AC hand back
// before anything changes), then a direct call
// of ops_h.jitVecH, which runs the reference's own code on the registers in
// memory and returns 1, changing nothing, when a float form has an MXCSR
// exception unmasked or an element of a masked move or gather misses the
// TLB (they pass their linear address, compiled code checking only the
// segment). LDMXCSR and STMXCSR are inline.
const std = @import("std");
const ops = @import("../ops.zig");
const oh = ops.vh;
const state = @import("../state.zig");
const jc = @import("../../emu/jitcore.zig");
const jit = @import("emit.zig");
const cm = @import("common.zig");
const Op = ops.Op;
const Use = jit.Use;
const Emit = jit.Emit;
const At = jit.At;
const W = jc.W;

const mxcsr_off: u64 = @offsetOf(state.Regs, "mxcsr");

/// The registers the call reads (GPRs: `read`, vector: `vread`) and writes.
pub fn usage(o: Op) Use {
    const f = oh.F.of(o);
    const d: u8 = f.d;
    const a: u8 = if (f.vex) f.vvvv else f.d;
    const b: u16 = if (f.mem) 0 else cm.vbit(f.rm);
    var u: Use = switch (f.k) {
        .pclmul, .dpps, .dppd, .mpsadbw, .approx, .phaddsub => .{ .vread = cm.vbit(a) | cm.vbit(d) | b, .vwrite = cm.vbit(d) },
        .sha1rnds4, .sha1nexte, .sha1msg1, .sha1msg2, .aeskeygen, .phminpos, .cvtph2ps => .{ .vread = cm.vbit(d) | b, .vwrite = cm.vbit(d) },
        .pcmpestrm, .pcmpestri, .pcmpistrm, .pcmpistri => blk: {
            const explicit = f.k == .pcmpestrm or f.k == .pcmpestri;
            const mask = f.k == .pcmpestrm or f.k == .pcmpistrm;
            break :blk .{
                .read = if (explicit) cm.xbit(state.RAX) | cm.xbit(state.RDX) else 0,
                .write = if (mask) 0 else cm.xbit(state.RCX),
                .vread = cm.vbit(d) | b | (if (mask) cm.vbit(0) else 0),
                .vwrite = if (mask) cm.vbit(0) else 0,
                .flags_read = true,
                .flags_write = true,
            };
        },
        .cvtps2ph => .{ .vread = cm.vbit(d) | b, .vwrite = b },
        .maskload_ps, .maskload_pd, .maskload_dq => .{ .vread = cm.vbit(f.vvvv) | cm.vbit(d), .vwrite = cm.vbit(d) },
        .maskstore_ps, .maskstore_pd, .maskstore_dq => .{ .vread = cm.vbit(f.vvvv) | cm.vbit(d) },
        .maskmovdqu => .{ .vread = cm.vbit(d) | cm.vbit(f.rm) },
        .gather => .{ .vread = cm.vbit(d) | cm.vbit(f.vvvv) | cm.vbit(oh.vidx(o)), .vwrite = cm.vbit(d) | cm.vbit(f.vvvv) },
        .ldmxcsr, .stmxcsr => .{},
    };
    if (f.mem) u.add(jit.mem.memAddrUse(o).with(.{ .flags_read = true }));
    return u;
}

fn masked(k: oh.Kind) bool {
    return switch (k) {
        .maskload_ps, .maskload_pd, .maskload_dq, .maskstore_ps, .maskstore_pd, .maskstore_dq, .maskmovdqu => true,
        else => false,
    };
}

fn storeGpr(e: *Emit, n: u8) void {
    cm.xAddr(e);
    e.get(cm.localGpr(n));
    e.mem(W.i64_store, 3, cm.gprOff(n));
}

fn loadGpr(e: *Emit, n: u8) void {
    cm.xAddr(e);
    e.mem(W.i64_load, 3, cm.gprOff(n));
    e.set(cm.localGpr(n));
}

fn loadSrc128(e: *Emit, o: Op, at: At, f: oh.F, address: Op) u32 {
    if (!f.mem) return cm.vloLoc(f.rm);
    const align_mask: u64 = if ((o.aux & 0x40) != 0) 15 else 0;
    const off = jit.mem.vecOperand(e, address, at, 16, align_mask);
    e.vop(cm.S.v128_load);
    e.uleb(0);
    e.uleb(off);
    e.set(cm.l_q);
    return cm.l_q;
}

/// 32x32 -> 64 carry-less multiply of (xa ^ xb) and (ya ^ yb) (0xffff_ffff = none),
/// using 4-bit spaced integer multiplies (as a64/jit/vec.zig clmul32). Scratch: l_t + 0..7.
fn clmul32(e: *Emit, xa: u32, xb: u32, ya: u32, yb: u32) void {
    const m0: u64 = 0x1111_1111;
    for (0..2) |s| {
        for (0..4) |i| {
            e.get(if (s == 0) xa else ya);
            const b = if (s == 0) xb else yb;
            if (b != 0xffff_ffff) {
                e.get(b);
                e.op(W.i64_xor);
            }
            e.k64(m0 << @intCast(i));
            e.op(W.i64_and);
            e.set(cm.l_t + @as(u32, @intCast(4 * s + i)));
        }
    }
    const mk: u64 = 0x1111_1111_1111_1111;
    for (0..4) |k| {
        for (0..4) |i| {
            e.get(cm.l_t + @as(u32, @intCast(i)));
            e.get(cm.l_t + 4 + @as(u32, @intCast((k + 4 - i) % 4)));
            e.op(W.i64_mul);
            if (i > 0) e.op(W.i64_xor);
        }
        e.k64(mk << @intCast(k));
        e.op(W.i64_and);
        if (k > 0) e.op(W.i64_or);
    }
}

/// PCLMULQDQ / VPCLMULQDQ: Karatsuba 64x64 -> 128 carry-less multiply.
fn emitPclmul(e: *Emit, f: oh.F, b_loc: u32) void {
    const nf: u32 = 0xffff_ffff;
    const lu = cm.l_u;
    const a_loc = cm.vloLoc(if (f.vex) f.vvvv else f.d);
    const srcs = [2]struct { loc: u32, lane: u8 }{
        .{ .loc = a_loc, .lane = f.imm & 1 },
        .{ .loc = b_loc, .lane = (f.imm >> 4) & 1 },
    };
    for (srcs, 0..) |src, s| {
        e.get(src.loc);
        e.vlane(cm.S.i64x2_extract_lane, src.lane);
        e.set(lu + 4);
        e.get(lu + 4);
        e.k64(0xffff_ffff);
        e.op(W.i64_and);
        e.set(lu + 2 * @as(u32, @intCast(s)));
        e.get(lu + 4);
        e.k64(32);
        e.op(W.i64_shr_u);
        e.set(lu + 2 * @as(u32, @intCast(s)) + 1);
    }
    clmul32(e, lu, nf, lu + 2, nf);
    e.set(lu + 4); // L
    clmul32(e, lu + 1, nf, lu + 3, nf);
    e.set(lu + 5); // H
    clmul32(e, lu, lu + 1, lu + 2, lu + 3);
    e.get(lu + 4);
    e.op(W.i64_xor);
    e.get(lu + 5);
    e.op(W.i64_xor);
    e.set(lu + 6); // M = mid ^ L ^ H
    e.get(lu + 4);
    e.get(lu + 6);
    e.k64(32);
    e.op(W.i64_shl);
    e.op(W.i64_xor);
    e.vop(cm.S.i64x2_splat);
    e.get(lu + 5);
    e.get(lu + 6);
    e.k64(32);
    e.op(W.i64_shr_u);
    e.op(W.i64_xor);
    e.vlane(cm.S.i64x2_replace_lane, 1);
    e.set(cm.vloLoc(f.d));
    if (f.vex) {
        cm.k128(e, 0, 0);
        e.set(cm.vhiLoc(f.d));
    }
}

fn emitSha1Rnds4(e: *Emit, f: oh.F, b_loc: u32) void {
    var st = [5]u32{ cm.l_w, cm.l_w + 1, cm.l_w + 2, cm.l_w + 3, cm.l_w + 4 };
    const d_loc = cm.vloLoc(f.d);
    for (0..4) |i| {
        e.get(d_loc);
        e.vlane(cm.S.i32x4_extract_lane, @intCast(3 - i));
        e.set(st[i]);
    }
    e.k32(0);
    e.set(st[4]);
    const func_id = f.imm & 3;
    const k_const: i32 = @bitCast(switch (func_id) {
        0 => @as(u32, 0x5a82_7999),
        1 => @as(u32, 0x6ed9_eba1),
        2 => @as(u32, 0x8f1b_bcdc),
        else => @as(u32, 0xca62_c1d6),
    });
    for (0..4) |i| {
        // next_a = f(b, c, d) + rotl(a, 5) + w[i] + k + ee
        switch (func_id) {
            0 => { // ((c ^ d) & b) ^ d
                e.get(st[2]);
                e.get(st[3]);
                e.op(W.i32_xor);
                e.get(st[1]);
                e.op(W.i32_and);
                e.get(st[3]);
                e.op(W.i32_xor);
            },
            1, 3 => { // b ^ c ^ d
                e.get(st[1]);
                e.get(st[2]);
                e.op(W.i32_xor);
                e.get(st[3]);
                e.op(W.i32_xor);
            },
            else => { // (b & c) | ((b | c) & d)
                e.get(st[1]);
                e.get(st[2]);
                e.op(W.i32_and);
                e.get(st[1]);
                e.get(st[2]);
                e.op(W.i32_or);
                e.get(st[3]);
                e.op(W.i32_and);
                e.op(W.i32_or);
            },
        }
        e.get(st[0]);
        e.k32(5);
        e.op(W.i32_rotl);
        e.op(0x6a); // i32.add
        e.get(b_loc);
        e.vlane(cm.S.i32x4_extract_lane, @intCast(3 - i));
        e.op(0x6a);
        e.k32(k_const);
        e.op(0x6a);
        e.get(st[4]);
        e.op(0x6a);
        e.set(st[4]);
        e.get(st[1]);
        e.k32(30);
        e.op(W.i32_rotl);
        e.set(st[1]);
        const next = [5]u32{ st[4], st[0], st[1], st[2], st[3] };
        st = next;
    }
    e.get(st[3]);
    e.vop(cm.S.i32x4_splat);
    e.get(st[2]);
    e.vlane(cm.S.i32x4_replace_lane, 1);
    e.get(st[1]);
    e.vlane(cm.S.i32x4_replace_lane, 2);
    e.get(st[0]);
    e.vlane(cm.S.i32x4_replace_lane, 3);
    e.set(d_loc);
}

fn emitSha1Nexte(e: *Emit, f: oh.F, b_loc: u32) void {
    const d_loc = cm.vloLoc(f.d);
    e.get(b_loc);
    e.get(b_loc);
    e.vlane(cm.S.i32x4_extract_lane, 3);
    e.get(d_loc);
    e.vlane(cm.S.i32x4_extract_lane, 3);
    e.k32(30);
    e.op(W.i32_rotl);
    e.op(0x6a); // i32.add
    e.vlane(cm.S.i32x4_replace_lane, 3);
    e.set(d_loc);
}

fn emitSha1Msg1(e: *Emit, f: oh.F, b_loc: u32) void {
    const d_loc = cm.vloLoc(f.d);
    e.get(d_loc);
    e.get(b_loc);
    e.get(d_loc);
    e.vop(cm.S.i8x16_shuffle);
    e.ops(&.{ 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23 });
    e.vop(cm.S.v128_xor);
    e.set(d_loc);
}

fn emitSha1Msg2(e: *Emit, f: oh.F, b_loc: u32) void {
    const d_loc = cm.vloLoc(f.d);
    // e3 = rotl(d3 ^ s2, 1), e2 = rotl(d2 ^ s1, 1), e1 = rotl(d1 ^ s0, 1), e0 = rotl(d0 ^ e3, 1)
    for ([_]struct { lane: u8, slane: u8, out: u32 }{
        .{ .lane = 3, .slane = 2, .out = cm.l_w + 3 },
        .{ .lane = 2, .slane = 1, .out = cm.l_w + 2 },
        .{ .lane = 1, .slane = 0, .out = cm.l_w + 1 },
    }) |step| {
        e.get(d_loc);
        e.vlane(cm.S.i32x4_extract_lane, step.lane);
        e.get(b_loc);
        e.vlane(cm.S.i32x4_extract_lane, step.slane);
        e.op(W.i32_xor);
        e.k32(1);
        e.op(W.i32_rotl);
        e.set(step.out);
    }
    e.get(d_loc);
    e.vlane(cm.S.i32x4_extract_lane, 0);
    e.get(cm.l_w + 3);
    e.op(W.i32_xor);
    e.k32(1);
    e.op(W.i32_rotl);
    e.vop(cm.S.i32x4_splat);
    e.get(cm.l_w + 1);
    e.vlane(cm.S.i32x4_replace_lane, 1);
    e.get(cm.l_w + 2);
    e.vlane(cm.S.i32x4_replace_lane, 2);
    e.get(cm.l_w + 3);
    e.vlane(cm.S.i32x4_replace_lane, 3);
    e.set(d_loc);
}

pub fn emit(e: *Emit, o: Op, at: At) void {
    const f = oh.F.of(o);
    var next = jit.branch.stripKey(at.pc) +% o.len;
    if (e.x.is_compat) next &= 0xffff_ffff;
    const address = ops.immediateMemAddress(o, next, e.x.is_compat);
    switch (f.k) {
        .pclmul => {
            const b_loc = loadSrc128(e, o, at, f, address);
            return emitPclmul(e, f, b_loc);
        },
        .sha1rnds4 => {
            const b_loc = loadSrc128(e, o, at, f, address);
            return emitSha1Rnds4(e, f, b_loc);
        },
        .sha1nexte => {
            const b_loc = loadSrc128(e, o, at, f, address);
            return emitSha1Nexte(e, f, b_loc);
        },
        .sha1msg1 => {
            const b_loc = loadSrc128(e, o, at, f, address);
            return emitSha1Msg1(e, f, b_loc);
        },
        .sha1msg2 => {
            const b_loc = loadSrc128(e, o, at, f, address);
            return emitSha1Msg2(e, f, b_loc);
        },
        .ldmxcsr => {
            jit.mem.loadScalar(e, address, at, 4);
            e.set(cm.l_t);
            e.get(cm.l_t);
            e.k64(0xffff_0000);
            e.op(W.i64_and);
            e.k64(0);
            e.op(W.i64_ne);
            e.open(W.@"if", W.void_t);
            e.handBack(at.k, at.pc);
            e.close();
            cm.xAddr(e);
            e.get(cm.l_t);
            e.mem(W.i64_store32, 2, mxcsr_off);
            jit.vec.invalidateMxcsr(e);
            return;
        },
        .stmxcsr => {
            const off = jit.mem.storeOperand(e, address, at, 4);
            cm.xAddr(e);
            e.mem(W.i64_load32_u, 2, mxcsr_off);
            e.mem(W.i64_store32, 0, off);
            return;
        },
        else => {},
    }
    // No function table on this host: the decoded tier runs the op.
    if (!e.table) return e.handBack(at.k, at.pc);
    const inlined = f.k == .gather and inlineGather(e, o);
    if (inlined) {
        e.open(W.block, W.void_t); // done
        e.open(W.block, W.void_t); // the call
        gather32(e, o);
        e.op(W.br);
        e.uleb(1);
        e.close();
    }
    const u = usage(o);
    // The call works on the registers in memory.
    for (0..16) |n| {
        if ((u.vread | u.vwrite) & cm.vbit(@intCast(n)) != 0) cm.storeV(e, @intCast(n));
    }
    if (f.k == .gather) {
        const base: u8 = o.e & 0x1f;
        if (base < 16) storeGpr(e, base);
    }
    if (f.k == .pcmpestrm or f.k == .pcmpestri) {
        storeGpr(e, state.RAX);
        storeGpr(e, state.RDX);
    }
    if (u.flags_write) {
        // The reference reads and writes RFLAGS in memory.
        jit.alu.exactNow(e);
        cm.xAddr(e);
        e.get(cm.l_rflags);
        e.mem(W.i64_store, 3, cm.rflags_off);
    }
    e.get(jc.l_x);
    e.get(jc.l_cpu);
    e.k64(if (f.k == .gather) oh.gatherMeta(o) else f.meta());
    if (masked(f.k)) {
        // the linear address: the helper checks each masked element
        jit.mem.emitVaRaw(e, address, cm.l_va);
        jit.mem.segmentCheck(e, at, ops.memSegment(address), if (f.k == .maskmovdqu) 16 else oh.memBytes(o), oh.memWrites(f.k));
        e.get(cm.l_va);
    } else if (f.mem and f.k != .gather) {
        const n: u64 = oh.memBytes(o);
        const align_mask: u64 = if ((o.aux & 0x40) != 0) 15 else 0;
        const off = if (oh.memWrites(f.k)) jit.mem.storeOperand(e, address, at, n) else jit.mem.vecOperand(e, address, at, n, align_mask);
        if (e.mem32) e.op(W.i64_ext_u);
        if (off != 0) {
            e.k64(off);
            e.op(W.i64_add);
        }
    } else e.k64(0);
    e.callTable(@intFromPtr(&oh.jitVecH));
    e.op(W.i64_eqz);
    e.op(W.i32_eqz);
    e.open(W.@"if", W.void_t);
    e.handBack(at.k, at.pc);
    e.close();
    for (0..16) |n| {
        if (u.vwrite & cm.vbit(@intCast(n)) != 0) cm.loadV(e, @intCast(n));
    }
    if (u.write & cm.xbit(state.RCX) != 0) loadGpr(e, state.RCX);
    if (u.flags_write) {
        cm.xAddr(e);
        e.mem(W.i64_load, 3, cm.rflags_off);
        e.set(cm.l_rflags);
    }
    if (oh.isFp(f.k)) jit.vec.invalidateMxcsr(e);
    if (inlined) e.close();
}

/// 32-bit elements at 32-bit indices, 64-bit code, no FS or GS: what LLVM
/// (llvmpipe) uses to sample textures.
fn inlineGather(e: *Emit, o: Op) bool {
    return e.simd and !e.x.is_compat and !oh.wBit(o) and oh.imm8(o) & 1 == 0 and o.e >> 7 == 0 and o.aux & (ops.mem_fs | ops.mem_gs) == 0;
}

/// Gather `o` (`inlineGather`) with every element's mask set and every
/// element in a page of the data TLB; else leaves for the innermost block,
/// nothing changed.
fn gather32(e: *Emit, o: Op) void {
    const f = oh.F.of(o);
    const halves: u32 = if (o.sz & 0x40 != 0) 2 else 1;
    const base = cm.l_t;
    const index = [2]u32{ cm.vloLoc(oh.vidx(o)), cm.vhiLoc(oh.vidx(o)) };
    const mask = [2]u32{ cm.vloLoc(f.vvvv), cm.vhiLoc(f.vvvv) };
    for (0..halves) |h| {
        e.get(mask[h]);
        e.vop(cm.S.i32x4_bitmask);
        if (h != 0) e.op(W.i32_and);
    }
    e.k32(15);
    e.op(W.i32_ne);
    e.op(W.br_if);
    e.uleb(0);
    e.k64(@bitCast(@as(i64, @as(i32, @bitCast(@as(u32, @truncate(o.imm)))))));
    if (o.e & 0x1f < 16) {
        e.get(cm.localGpr(o.e & 0x1f));
        e.op(W.i64_add);
    }
    e.set(base);
    for (0..halves) |h| for (0..4) |lane| {
        e.get(index[h]);
        e.vlane(cm.S.i32x4_extract_lane, @intCast(lane));
        e.op(W.i64_ext_s);
        e.k64((o.e >> 5) & 3);
        e.op(W.i64_shl);
        e.get(base);
        e.op(W.i64_add);
        e.set(cm.l_va);
        e.tlbProbe(jc.tlb_r_off, 4);
        e.op(W.br_if);
        e.uleb(0);
        if (e.mem32) e.get(cm.l_e32) else e.get(cm.l_e);
        e.mem(W.i64_load, 3, e.tlbAt(jc.tlb_r_off) + 8);
        e.get(cm.l_va);
        e.op(W.i64_add);
        e.addr();
        const out = cm.l_q + @as(u32, @intCast(h));
        if (lane != 0) e.get(out);
        e.vop(if (lane == 0) cm.S.v128_load32_zero else cm.S.v128_load32_lane);
        e.uleb(0);
        e.uleb(0);
        if (lane != 0) e.op(@intCast(lane));
        e.set(out);
    };
    for ([_]u32{ cm.vloLoc(f.d), cm.vhiLoc(f.d) }, 0..) |l, h| {
        if (h < halves) e.get(cm.l_q + @as(u32, @intCast(h))) else cm.k128(e, 0, 0);
        e.set(l);
    }
    for (mask) |l| {
        cm.k128(e, 0, 0);
        e.set(l);
    }
}
