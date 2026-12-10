// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
//! A64 JIT: CRC32B/H/W/X and CRC32CB/CH/CW/CX inline (FEAT_CRC32; `generic`
//! ops in the tier, emit.zig decodes them here before falling back to an
//! interpreter call). Semantics: crypto.crc32, `Wd = CRC(Wn, the low 8 <<
//! sz bits of Rm)`, reflected, no inversion, the result zero-extended.
//!
//! Slicing-by-8 over the tables in `jc.CrcTab` (cpu-relative, filled by
//! `jitcore.init`): with x = Wn ^ the data (zero-extended), byte j of x of
//! n = 1 << sz bytes contributes t[poly][n - 1 - j][byte], and for B and H
//! x >> 8n is XORed in. One i64.load32_u per data byte, all independent of
//! each other. Module bytes (memory64): B 44, H 64, W 91, X 167; an Rd of
//! XZR emits nothing. Not constant-time on the host (the loads are indexed
//! by data; a64/isa.md, Crypto).
//!
//! Measured (2026-12-05, Node 24 on an i7-10700K, a wasm loop
//! of dependent CRC32X steps): slicing-by-8 127M steps/s, carry-less
//! multiply (core.bitmanip's multiply-and-mask sequence, three 32x32
//! products: fold, Barrett) 52M/s.
//!
//! Translated only while the compiling CPU has CRC32 enabled (kw_set_isa
//! drops compiled code when it changes); otherwise the interpreter call
//! raises ILLEGAL.

const std = @import("std");
const builtin = @import("builtin");
const c = @import("../common.zig");
const ops = @import("../ops.zig");
const kwemu = @import("../../emu/kwemu.zig");
const jc = @import("../../emu/jitcore.zig");
const jit = @import("emit.zig");
const cm = @import("common.zig");
const Use = jit.Use;
const Emit = jit.Emit;
const At = jit.At;
const Cpu = kwemu.Cpu;
const W = jc.W;

pub const Crc = struct {
    /// CRC-32C (else CRC-32)
    castagnoli: bool,
    /// log2 of the data bytes (B, H, W, X)
    sz: u2,
    /// slots (31: XZR)
    d: u8,
    n: u8,
    m: u8,
};

/// Test builds: ops emitted inline (the kind test checks it grew).
pub var emitted: usize = 0;

/// Data-processing 2-source with opcode 010 C sz (dp_reg.twoSource,
/// crypto.crc32): sf 0 S 11010110 Rm 010 C sz Rn Rd with S = 0 and sf set
/// exactly for sz = 3; every other word stays with the interpreter.
pub fn decode(raw: u32) ?Crc {
    if (raw & 0x7fe0_e000 != 0x1ac0_4000) return null;
    const sz: u2 = @intCast((raw >> 10) & 3);
    if ((raw >> 31 != 0) != (sz == 3)) return null;
    return .{
        .castagnoli = raw & (1 << 12) != 0,
        .sz = sz,
        .d = xs(@intCast(raw & 31)),
        .n = xs(@intCast((raw >> 5) & 31)),
        .m = xs(@intCast((raw >> 16) & 31)),
    };
}

fn xs(r: u8) u8 {
    return if (r == 31) ops.zr else r;
}

/// Whether the CPU that compiles runs CRC32 (else the interpreter raises
/// ILLEGAL).
pub fn enabled(e: *Emit, x: Crc) bool {
    _ = x;
    return c.implemented & c.featureBit(.crc32) != 0 and e.cpu().priv.a64.isa & c.featureBit(.crc32) != 0;
}

pub fn usage(x: Crc) Use {
    return cm.rd(x.n).with(cm.rd(x.m)).with(cm.wr(x.d));
}

const crc_off: u64 = jc.priv_off + @offsetOf(@FieldType(Cpu, "priv"), "jit") + @offsetOf(jc.State, "crc");

pub fn emit(e: *Emit, x: Crc, at: At) void {
    _ = at;
    if (builtin.is_test) emitted += 1;
    if (x.d == ops.zr) return; // nothing to write, nothing can fail
    const lx = cm.l_t;
    const nb: u32 = @as(u32, 1) << x.sz;
    // x = Wn ^ data, zero-extended (B, H: the bits above the data are Wn's)
    cm.get(e, x.n);
    if (x.sz == 3) {
        e.k64(0xffff_ffff);
        e.op(W.i64_and);
    }
    cm.get(e, x.m);
    if (x.sz < 2) {
        e.k64(if (x.sz == 0) 0xff else 0xffff);
        e.op(W.i64_and);
    }
    e.op(W.i64_xor);
    if (x.sz != 3) {
        e.k64(0xffff_ffff);
        e.op(W.i64_and);
    }
    e.set(lx);
    const tab = crc_off + @as(u64, @intFromBool(x.castagnoli)) * @sizeOf([8][256]u32);
    for (0..nb) |j| {
        // the byte's table offset (4 * byte) plus cpu
        e.get(lx);
        if (j == 0) {
            e.k64(2);
            e.op(W.i64_shl);
        } else {
            e.k64(8 * j - 2);
            e.op(W.i64_shr_u);
        }
        e.k64(0x3fc);
        e.op(W.i64_and);
        e.get(jc.l_cpu);
        e.op(W.i64_add);
        e.addr();
        e.mem(W.i64_load32_u, 2, tab + @as(u64, nb - 1 - @as(u32, @intCast(j))) * @sizeOf([256]u32));
        if (j > 0) e.op(W.i64_xor);
    }
    if (x.sz < 2) {
        e.get(lx);
        e.k64(8 * nb);
        e.op(W.i64_shr_u);
        e.op(W.i64_xor);
    }
    cm.set(e, x.d);
}

// ---- tests ---------------------------------------------------------------------------

const kt = @import("kindtest.zig");
const crypto = @import("../crypto.zig");
const mach = @import("../machine.zig");
const run_mod = @import("../run.zig");

/// A CRC32 word: every form (C, sz) with its sf, Rd mostly a destination
/// (now and then XZR), Rn and Rm any register (31: XZR), Rd = Rn half the
/// time (an accumulator, as zlib's loops); one in 32 a neighbour at random
/// (sf, S or bit 30 flipped, another 2-source opcode: the tier's divides
/// and shifts, ILLEGAL MTE and PACGA words, which end the program).
fn crcWord(r: std.Random) u32 {
    const sz = r.uintLessThan(u32, 4);
    const d = if (r.uintLessThan(u32, 16) == 0) 31 else kt.dst(r);
    const n = if (r.boolean()) d else kt.anyReg(r);
    var w: u32 = 0x1ac0_4000 | (@as(u32, @intFromBool(sz == 3)) << 31) | (kt.anyReg(r) << 16) |
        (r.uintLessThan(u32, 2) << 12) | (sz << 10) | (n << 5) | d;
    if (r.uintLessThan(u32, 32) == 0) switch (r.uintLessThan(u32, 4)) {
        0 => w ^= 1 << 31,
        1 => w ^= 1 << 29,
        2 => w ^= 1 << 30,
        else => w = (w & ~@as(u32, 0xfc00)) | (r.uintLessThan(u32, 64) << 10),
    };
    return w;
}

/// CRC32 words between moves of edge data into their operands (MOVZ/MOVN
/// of a 16-bit chunk, also all ones and the sign bits) and loads of data
/// (LDR X/W from the data pages, as a checksum loop reads its input).
fn genCrc(r: std.Random, out: []u32, pc: u64) usize {
    _ = pc;
    switch (r.uintLessThan(u32, 8)) {
        0 => {
            const hw = r.uintLessThan(u32, 4);
            const imm: u32 = switch (r.uintLessThan(u32, 4)) {
                0 => 0,
                1 => 0xffff,
                2 => 0x8000,
                else => r.uintLessThan(u32, 65536),
            };
            out[0] = (if (r.boolean()) @as(u32, 0xd280_0000) else 0x9280_0000) | (hw << 21) | (imm << 5) | kt.dst(r); // movz, movn
            out[1] = crcWord(r);
            return 2;
        },
        1 => {
            out[0] = (if (r.boolean()) @as(u32, 0xf940_0000) else 0xb940_0000) | (r.uintLessThan(u32, 64) << 10) | ((20 + r.uintLessThan(u32, 3)) << 5) | kt.dst(r); // ldr x/w, [x20..22, #imm]
            out[1] = crcWord(r);
            return 2;
        },
        else => {
            out[0] = crcWord(r);
            return 1;
        },
    }
}

test "a64 jit crc: decode against the reference" {
    // Every word decode accepts is one crypto.crc32 runs as that form: the
    // whole 2-source space (sf, bit 30, S, opcode) with fixed registers.
    for (0..2) |sf| for (0..2) |b30| for (0..2) |s| for (0..64) |opc| {
        const w: u32 = 0x1ac0_0000 | (@as(u32, @intCast(sf)) << 31) | (@as(u32, @intCast(b30)) << 30) | (@as(u32, @intCast(s)) << 29) |
            (2 << 16) | (@as(u32, @intCast(opc)) << 10) | (1 << 5) | 0;
        const crc = sf == (if (opc & 3 == 3) @as(usize, 1) else 0) and b30 == 0 and s == 0 and opc >> 3 == 0b010;
        const x = decode(w);
        try std.testing.expectEqual(crc, x != null);
        if (x) |v| {
            try std.testing.expectEqual(@as(u2, @intCast(opc & 3)), v.sz);
            try std.testing.expectEqual(opc & 4 != 0, v.castagnoli);
            try std.testing.expect(v.d == 0 and v.n == 1 and v.m == 2);
        }
    };
    const z = decode(0x9adf_5fff).?; // crc32cx wzr, wzr, xzr
    try std.testing.expect(z.d == ops.zr and z.n == ops.zr and z.m == ops.zr);
    // The tables are crypto.zig's CRC.
    if (jc.enabled) {
        var m = try mach.Machine.init(std.testing.allocator);
        defer m.deinit();
        const t = &m.cpu.priv.jit.crc.t;
        for (0..256) |b| for (0..8) |k| {
            const v = @as(u64, b) << @intCast(8 * k);
            try std.testing.expectEqual(crypto.crcUpdate(crypto.crc32_poly, 0, v, 3), t[0][7 - k][b]);
            try std.testing.expectEqual(crypto.crcUpdate(crypto.crc32c_poly, 0, v, 3), t[1][7 - k][b]);
        };
    }
}

test "a64 jit crc: CRC32 and CRC32C" {
    const before = emitted;
    try kt.kind(.generic, genCrc, .{});
    try kt.kind(.generic, genCrc, .{ .seed = 2, .words = 60 });
    try kt.kind(.generic, genCrc, .{ .seed = 3, .rounds = 400, .words = 8 });
    if (jc.enabled) try std.testing.expect(emitted > before);
}

test "a64 jit crc: compiled only while CRC32 is enabled" {
    var m = try mach.Machine.init(std.testing.allocator);
    defer m.deinit();
    const words = [_]u32{ 0xd280_00a5, 0x9ac2_4c20, 0x1ac2_5020, mach.svc0 }; // movz x5, #5; crc32x w0, w1, x2; crc32cb w0, w1, w2
    for (0..2) |on| {
        _ = run_mod.setIsa(m.cpu, if (on == 1) std.math.maxInt(u64) else ~c.featureBit(.crc32));
        m.code(0x10000, &words);
        m.regs.x[0] = 0x1234_5678_0000_0000;
        m.regs.x[1] = 0xdead_beef_ffff_ffff;
        m.regs.x[2] = 0x1234_5678_9abc_def0;
        const before = emitted;
        const ev = m.run(100);
        if (on == 0) {
            try std.testing.expectEqual(@as(u32, mach.EV_ILLEGAL), ev);
            try std.testing.expectEqual(@as(u64, 0x9ac2_4c20), m.cpu.ev.insn);
            try std.testing.expectEqual(@as(u64, 0x10004), m.regs.pc);
            try std.testing.expectEqual(@as(u64, 0x1234_5678_0000_0000), m.regs.x[0]);
            try std.testing.expectEqual(before, emitted);
        } else {
            try std.testing.expectEqual(@as(u32, mach.EV_SYSCALL), ev);
            try std.testing.expectEqual(@as(u64, crypto.crcUpdate(crypto.crc32c_poly, 0xffff_ffff, 0x9abc_def0, 0)), m.regs.x[0]);
            if (jc.enabled) try std.testing.expect(emitted > before);
        }
    }
}
