// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa
//
// vec_h: the SSE/AVX forms whose operation runs as a function of the
// reference's own code (simd_ops.zig, and the loops below that the reference
// executor calls too) on decoded fields, never decoding the instruction
// again: PCLMULQDQ, PCMPxSTRx, SHA1RNDS4/SHA1NEXTE/SHA1MSG1/SHA1MSG2,
// AESKEYGENASSIST, DPPS/DPPD, PHMINPOSUW, MPSADBW, F16C, RCPPS/RCPSS,
// RSQRTPS/RSQRTSS, PHADDW/D/SW and PHSUBW/D/SW (SSE and VEX), the masked
// moves (VMASKMOVPS/PD, VPMASKMOVD/Q, MASKMOVDQU), the AVX2 gathers and
// LDMXCSR/STMXCSR.
//
// Layout:
//   d          the ModR/M reg field (the destination, or the stored source
//              of a masked store or VCVTPS2PH, MASKMOVDQU's data)
//   e          a register form: vvvv << 4 | r/m; else the memory operand as
//              alu_m's (MASKMOVDQU's [rDI], a gather's base, scale and
//              address size)
//   aux        bit 7: a memory operand (bits 0-5 as alu_m's); bit 6: a
//              legacy 16-byte operand that must be aligned
//   sz         VEX << 7 | L << 6 | the Kind
//   imm        bits 0-31 the raw displacement; 32-35 vvvv; 36-43 the
//              immediate; 44 W (REX.W/VEX.W as the reference reads it);
//              45-48 a gather's index register
//
// Compiled code (jit/vech.zig) checks a memory operand inline, handing back
// on a TLB miss or a page crossing before anything changes, and calls
// `jitVecH`; LDMXCSR and STMXCSR are inline. The decoded tier runs the
// register and load forms here (`exec`) and the masked moves, gathers and
// stores of VCVTPS2PH and MASKMOVDQU through the reference executor, whose
// fault order they need.
const std = @import("std");
const c = @import("state.zig");
const d = @import("decode.zig");
const so = @import("simd_ops.zig");
const sse = @import("sse_avx.zig");
const ops = @import("ops.zig");
const kwemu = @import("../emu/kwemu.zig");
const Op = ops.Op;
const Dec = ops.Dec;
const Regs = c.Regs;
const Cpu = kwemu.Cpu;

pub const Kind = enum(u6) {
    pclmul = 0,
    pcmpestrm = 1,
    pcmpestri = 2,
    pcmpistrm = 3,
    pcmpistri = 4,
    sha1rnds4 = 5,
    sha1nexte = 6,
    sha1msg1 = 7,
    sha1msg2 = 8,
    aeskeygen = 9,
    dpps = 10,
    dppd = 11,
    phminpos = 12,
    mpsadbw = 13,
    cvtph2ps = 14,
    cvtps2ph = 15,
    /// VMASKMOVPS / VMASKMOVPD / VPMASKMOVD (W: Q) loads
    maskload_ps = 16,
    maskload_pd = 17,
    maskload_dq = 18,
    /// ... and stores
    maskstore_ps = 19,
    maskstore_pd = 20,
    maskstore_dq = 21,
    maskmovdqu = 22,
    gather = 23,
    ldmxcsr = 24,
    stmxcsr = 25,
    /// RCPPS/RCPSS/RSQRTPS/RSQRTSS: imm bit 0 RCP, bit 1 scalar
    approx = 26,
    /// PHADDW/D/SW, PHSUBW/D/SW: imm the 0F38 opcode
    phaddsub = 27,
};

pub inline fn kind(o: Op) Kind {
    return @enumFromInt(o.sz & 0x3f);
}

pub inline fn isMem(o: Op) bool {
    return (o.aux & 0x80) != 0;
}

pub inline fn vvvv(o: Op) u4 {
    return @truncate(o.imm >> 32);
}

pub inline fn imm8(o: Op) u8 {
    return @truncate(o.imm >> 36);
}

pub inline fn wBit(o: Op) bool {
    return (o.imm >> 44) & 1 != 0;
}

pub inline fn vidx(o: Op) u4 {
    return @truncate(o.imm >> 45);
}

pub inline fn rm(o: Op) u4 {
    return @truncate(o.e & 0xf);
}

/// The memory operand's size in bytes.
pub fn memBytes(o: Op) u8 {
    const l = (o.sz & 0x40) != 0;
    return switch (kind(o)) {
        .dpps, .mpsadbw, .maskload_ps, .maskload_pd, .maskload_dq, .maskstore_ps, .maskstore_pd, .maskstore_dq => if (l) 32 else 16,
        .cvtph2ps, .cvtps2ph => if (l) 16 else 8,
        .ldmxcsr, .stmxcsr => 4,
        .gather => 0,
        .approx => if ((imm8(o) & 2) != 0) 4 else if (l) 32 else 16,
        .phaddsub => if (l) 32 else 16,
        else => 16,
    };
}

/// Kinds that write their memory operand.
pub fn memWrites(k: Kind) bool {
    return switch (k) {
        .cvtps2ph, .maskstore_ps, .maskstore_pd, .maskstore_dq, .maskmovdqu, .stmxcsr => true,
        else => false,
    };
}

/// Kinds whose float operations set MXCSR flags (they run here only with
/// every exception masked).
pub fn isFp(k: Kind) bool {
    return switch (k) {
        .dpps, .dppd, .cvtph2ps, .cvtps2ph => true,
        else => false,
    };
}

fn hasFeat(isa: u64, f: c.Feature) bool {
    return ops.hasFeat(isa, f);
}

fn enc(insn: d.Insn, pc: u64, k: Kind, l: u1, imm: u8, off: u16) ?Dec {
    const vex = insn.is_vex;
    const vv: u64 = if (vex) insn.vex_vvvv else 0;
    // W as the reference reads it: PCMPxSTRx REX.W/VEX.W in 64-bit mode
    // only, the VEX forms VEX.W in any mode
    const w = switch (k) {
        .pcmpestrm, .pcmpestri, .pcmpistrm, .pcmpistri => insn.rexW(),
        else => vex and insn.vex_w == 1,
    };
    const head: u64 = (vv << 32) | (@as(u64, imm) << 36) | (@as(u64, @intFromBool(w)) << 44);
    const sz: u8 = (@as(u8, @intFromBool(vex)) << 7) | (@as(u8, l) << 6) | @intFromEnum(k);
    if (insn.isReg()) {
        return .{ .op = .{ .h = .vec_h, .d = insn.regField(), .e = (@as(u8, @truncate(vv)) << 4) | insn.rmField(), .sz = sz, .len = insn.len, .off = off, .imm = head }, .ends = false };
    }
    const next_raw = if (insn.is_compat) (pc +% insn.len) & 0xffff_ffff else (pc +% insn.len);
    const me = ops.encodeMem(insn, next_raw, false) orelse return null;
    // the raw disp32 (ops.immediateMemAddress resolves RIP-relative ones)
    const disp: u64 = @as(u32, @truncate(@as(u64, @bitCast(insn.disp))));
    var o: Op = .{ .h = .vec_h, .d = insn.regField(), .e = me.e, .sz = sz, .len = insn.len, .aux = 0x80 | me.idx_seg, .off = off, .imm = head | disp };
    // Legacy SSE forms with a 16-byte operand but PCMPxSTRx #GP on a
    // misaligned one (sse_avx.zig legacyNeedsAlignment).
    if (!vex and memBytes(o) == 16 and switch (k) {
        .pcmpestrm, .pcmpestri, .pcmpistrm, .pcmpistri => false,
        else => true,
    }) o.aux |= 0x40;
    if (k == .gather) {
        // The VSIB index is a vector register: keep it apart from alu_m's index.
        const vi: u64 = (@as(u64, insn.rexX()) << 3) | ((insn.sib >> 3) & 7);
        o.aux = (o.aux & ~@as(u8, 0xf)) | ops.mem_no_index;
        o.imm |= vi << 45;
    }
    return .{ .op = o, .ends = false };
}

/// The vec_h op of `insn`, or null.
pub fn decode(insn: d.Insn, pc: u64, off: u16, isa: u64) ?Dec {
    if (!insn.has_modrm or insn.p_lock) return null;
    const vex = insn.is_vex;
    if (vex and !hasFeat(isa, .avx)) return null;
    const p66 = !vex and insn.p_66 and !insn.p_f2 and !insn.p_f3;
    const p0 = !vex and !insn.p_66 and !insn.p_f2 and !insn.p_f3;
    const pp1 = vex and insn.vex_pp == 1;
    const l: u1 = if (vex) insn.vex_l else 0;
    const unused = vex and insn.vex_vvvv == 0;
    const reg = insn.isReg();
    const imm: u8 = @truncate(insn.imm);
    switch (insn.map) {
        .of => switch (insn.op) {
            0xae => {
                if (reg) return null;
                const sub = (insn.modrm >> 3) & 7;
                if (sub != 2 and sub != 3) return null;
                if (!(p0 or (vex and insn.vex_pp == 0 and l == 0 and unused))) return null;
                return enc(insn, pc, if (sub == 2) .ldmxcsr else .stmxcsr, 0, 0, off);
            },
            0xf7 => {
                if (!reg or !(p66 or (pp1 and unused and l == 0))) return null;
                // [rDI] in the data segment (an override but for FS/GS only in i386 if DS)
                if (insn.addr_size == 16) return null;
                var seg: u8 = 0;
                switch (insn.seg) {
                    0 => {},
                    5 => seg = ops.mem_fs,
                    6 => seg = ops.mem_gs,
                    else => if (insn.is_compat and insn.seg != 4) return null,
                }
                const addr32: u8 = @intFromBool(insn.addr_size == 32);
                return .{ .op = .{
                    .h = .vec_h,
                    .d = insn.regField(),
                    .e = (addr32 << 7) | c.RDI,
                    .sz = (@as(u8, @intFromBool(vex)) << 7) | @intFromEnum(Kind.maskmovdqu),
                    .len = insn.len,
                    .aux = 0x80 | seg | ops.mem_no_index,
                    .off = off,
                    // the register holding the mask, as a register form's r/m
                    .imm = @as(u64, insn.rmField()) << 49,
                }, .ends = false };
            },
            0x52, 0x53 => {
                const rcp: u8 = @intFromBool(insn.op == 0x53);
                // packed: VEX with vvvv unused; scalar: VEX.L=0
                if (p0 or (vex and insn.vex_pp == 0 and unused)) return enc(insn, pc, .approx, l, rcp, off);
                const f3 = !vex and insn.p_f3 and !insn.p_66 and !insn.p_f2;
                if (f3 or (vex and insn.vex_pp == 2 and l == 0)) return enc(insn, pc, .approx, 0, rcp | 2, off);
            },
            else => {},
        },
        .of38 => switch (insn.op) {
            0x01, 0x02, 0x03, 0x05, 0x06, 0x07 => if ((p66 and hasFeat(isa, .ssse3)) or (pp1 and (l == 0 or hasFeat(isa, .avx2)))) return enc(insn, pc, .phaddsub, l, insn.op, off),
            0xc8, 0xc9, 0xca => if (p0 and hasFeat(isa, .sha)) {
                return enc(insn, pc, switch (insn.op) {
                    0xc8 => .sha1nexte,
                    0xc9 => .sha1msg1,
                    else => .sha1msg2,
                }, 0, 0, off);
            },
            0x41 => if ((p66 and hasFeat(isa, .sse4_1)) or (pp1 and l == 0 and unused)) return enc(insn, pc, .phminpos, 0, 0, off),
            0x13 => if (pp1 and unused and insn.vex_w == 0 and hasFeat(isa, .f16c)) return enc(insn, pc, .cvtph2ps, l, 0, off),
            0x2c, 0x2d, 0x2e, 0x2f => if (pp1 and !reg and insn.vex_w == 0) {
                const k: Kind = switch (insn.op) {
                    0x2c => .maskload_ps,
                    0x2d => .maskload_pd,
                    0x2e => .maskstore_ps,
                    else => .maskstore_pd,
                };
                return enc(insn, pc, k, l, 0, off);
            },
            0x8c, 0x8e => if (pp1 and !reg and hasFeat(isa, .avx2)) return enc(insn, pc, if (insn.op == 0x8c) .maskload_dq else .maskstore_dq, l, 0, off),
            0x90, 0x91, 0x92, 0x93 => if (pp1 and !reg and insn.has_sib and insn.addr_size != 16 and hasFeat(isa, .avx2)) {
                const dst = insn.regField();
                const vi: u4 = (@as(u4, insn.rexX()) << 3) | @as(u4, @truncate((insn.sib >> 3) & 7));
                if (dst == insn.vex_vvvv or dst == vi or insn.vex_vvvv == vi) return null;
                // (op bit 0: qword indices, as the reference reads 0x91 and 0x93)
                return enc(insn, pc, .gather, l, insn.op & 1, off);
            },
            else => {},
        },
        .of3a => switch (insn.op) {
            0x44 => if (((p66 and hasFeat(isa, .pclmulqdq)) or (pp1 and l == 0 and hasFeat(isa, .pclmulqdq)))) return enc(insn, pc, .pclmul, 0, imm, off),
            0x60, 0x61, 0x62, 0x63 => if ((p66 and hasFeat(isa, .sse4_2)) or (pp1 and unused and l == 0)) {
                const k: Kind = switch (insn.op) {
                    0x60 => .pcmpestrm,
                    0x61 => .pcmpestri,
                    0x62 => .pcmpistrm,
                    else => .pcmpistri,
                };
                return enc(insn, pc, k, 0, imm, off);
            },
            0xcc => if (p0 and hasFeat(isa, .sha)) return enc(insn, pc, .sha1rnds4, 0, imm, off),
            0xdf => if ((p66 and hasFeat(isa, .aes)) or (pp1 and unused and l == 0 and hasFeat(isa, .aes))) return enc(insn, pc, .aeskeygen, 0, imm, off),
            0x40 => if ((p66 and hasFeat(isa, .sse4_1)) or pp1) return enc(insn, pc, .dpps, l, imm, off),
            0x41 => if ((p66 and hasFeat(isa, .sse4_1)) or (pp1 and l == 0)) return enc(insn, pc, .dppd, 0, imm, off),
            0x42 => if ((p66 and hasFeat(isa, .sse4_1)) or (pp1 and (l == 0 or hasFeat(isa, .avx2)))) return enc(insn, pc, .mpsadbw, l, imm, off),
            0x1d => if (pp1 and unused and insn.vex_w == 0 and hasFeat(isa, .f16c)) return enc(insn, pc, .cvtps2ph, l, imm, off),
            else => {},
        },
        .one => {},
    }
    return null;
}

// ---- semantics ---------------------------------------------------------------

inline fn getL32(v: [4]u64, i: usize) u32 {
    return @truncate(v[i >> 1] >> @intCast((i & 1) * 32));
}

inline fn setL32(v: *[4]u64, i: usize, val: u32) void {
    const sh: u6 = @intCast((i & 1) * 32);
    v[i >> 1] = (v[i >> 1] & ~(@as(u64, 0xffff_ffff) << sh)) | (@as(u64, val) << sh);
}

inline fn getL16(v: [4]u64, i: usize) u16 {
    return @truncate(v[i >> 2] >> @intCast((i & 3) * 16));
}

inline fn setL16(v: *[4]u64, i: usize, val: u16) void {
    const sh: u6 = @intCast((i & 3) * 16);
    v[i >> 2] = (v[i >> 2] & ~(@as(u64, 0xffff) << sh)) | (@as(u64, val) << sh);
}

inline fn getL8(v: [4]u64, i: usize) u8 {
    return @truncate(v[i >> 3] >> @intCast((i & 7) * 8));
}

pub inline fn writeVec(r: *Regs, dst: u4, is_vex: bool, l: u1, v: [4]u64) void {
    if (!is_vex) {
        r.ymm[dst][0] = v[0];
        r.ymm[dst][1] = v[1];
    } else if (l == 0) {
        r.ymm[dst] = .{ v[0], v[1], 0, 0 };
    } else {
        r.ymm[dst] = v;
    }
}

/// The fields one execution needs (from an Op, or a compiled call's meta).
pub const F = struct {
    k: Kind,
    d: u4,
    vvvv: u4,
    rm: u4,
    vex: bool,
    l: u1,
    w: bool,
    mem: bool,
    imm: u8,

    pub fn of(o: Op) F {
        return .{
            .k = kind(o),
            .d = @truncate(o.d),
            .vvvv = vvvv(o),
            .rm = if (kind(o) == .maskmovdqu) @truncate(o.imm >> 49) else if (isMem(o)) 0 else rm(o),
            .vex = (o.sz & 0x80) != 0,
            .l = @intFromBool((o.sz & 0x40) != 0),
            .w = wBit(o),
            .mem = isMem(o),
            .imm = imm8(o),
        };
    }

    pub fn meta(f: F) u64 {
        return @as(u64, f.d) | (@as(u64, f.vvvv) << 4) | (@as(u64, f.rm) << 8) | (@as(u64, @intFromEnum(f.k)) << 12) |
            (@as(u64, @intFromBool(f.vex)) << 18) | (@as(u64, f.l) << 19) | (@as(u64, @intFromBool(f.w)) << 20) |
            (@as(u64, @intFromBool(f.mem)) << 21) | (@as(u64, f.imm) << 24);
    }

    pub fn ofMeta(m: u64) F {
        return .{
            .d = @truncate(m),
            .vvvv = @truncate(m >> 4),
            .rm = @truncate(m >> 8),
            .k = @enumFromInt(@as(u6, @truncate(m >> 12))),
            .vex = (m >> 18) & 1 != 0,
            .l = @truncate(m >> 19),
            .w = (m >> 20) & 1 != 0,
            .mem = (m >> 21) & 1 != 0,
            .imm = @truncate(m >> 24),
        };
    }
};

/// Run form `f` with its r/m source `b` (a register's value, or the memory
/// operand read), or for a kind that writes memory with its operand at host
/// address `host`. The float kinds run only with every MXCSR exception
/// masked (the callers check). Not the masked moves and gathers (jitMasked,
/// jitGather).
pub fn run(r: *Regs, f: F, b: [4]u64, host: u64) void {
    const a_reg: u4 = if (f.vex) f.vvvv else f.d;
    switch (f.k) {
        .pclmul => {
            const a = r.ymm[a_reg];
            const res = so.pclmul(.{ a[0], a[1] }, .{ b[0], b[1] }, f.imm);
            writeVec(r, f.d, f.vex, 0, .{ res[0], res[1], 0, 0 });
        },
        .pcmpestrm, .pcmpestri, .pcmpistrm, .pcmpistri => {
            const explicit = f.k == .pcmpestrm or f.k == .pcmpestri;
            const ret_mask = f.k == .pcmpestrm or f.k == .pcmpistrm;
            so.pcmpStr(r, c.getXmm(r, f.d), .{ b[0], b[1] }, f.imm, explicit, ret_mask, f.w);
            if (f.vex and ret_mask) c.zeroYmmHi(r, 0);
        },
        .sha1rnds4 => c.setXmmSse(r, f.d, so.sha1Rnds4(c.getXmm(r, f.d), .{ b[0], b[1] }, f.imm)),
        .sha1nexte => c.setXmmSse(r, f.d, so.sha1Nexte(c.getXmm(r, f.d), .{ b[0], b[1] })),
        .sha1msg1 => c.setXmmSse(r, f.d, so.sha1Msg1(c.getXmm(r, f.d), .{ b[0], b[1] })),
        .sha1msg2 => c.setXmmSse(r, f.d, so.sha1Msg2(c.getXmm(r, f.d), .{ b[0], b[1] })),
        .aeskeygen => {
            const res = so.aesKeygenAssist(.{ b[0], b[1] }, f.imm);
            writeVec(r, f.d, f.vex, 0, .{ res[0], res[1], 0, 0 });
        },
        .dpps => {
            const a = r.ymm[a_reg];
            var out: [4]u64 = @splat(0);
            for (0..(if (f.vex and f.l == 1) @as(usize, 2) else 1)) |lane| so.dpps(r, a, b, f.imm, lane, &out);
            writeVec(r, f.d, f.vex, f.l, out);
        },
        .dppd => {
            const a = r.ymm[a_reg];
            var out: [4]u64 = @splat(0);
            so.dppd(r, a, b, f.imm, &out);
            writeVec(r, f.d, f.vex, 0, out);
        },
        .phminpos => writeVec(r, f.d, f.vex, 0, so.phminpos(b)),
        .mpsadbw => writeVec(r, f.d, f.vex, f.l, so.mpsadbw(r.ymm[a_reg], b, f.imm, if (f.vex and f.l == 1) 2 else 1)),
        .cvtph2ps => {
            const src: [4]u64 = if (f.mem) b else if (f.l == 1) .{ b[0], b[1], 0, 0 } else .{ b[0], 0, 0, 0 };
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            for (0..(if (f.l == 1) @as(usize, 8) else 4)) |i| setL32(&out, i, so.f16ToF32(r, getL16(src, i)));
            writeVec(r, f.d, true, f.l, out);
        },
        .cvtps2ph => {
            const src = r.ymm[f.d];
            var out: [4]u64 = .{ 0, 0, 0, 0 };
            for (0..(if (f.l == 1) @as(usize, 8) else 4)) |i| setL16(&out, i, so.f32ToF16(r, getL32(src, i), f.imm));
            if (!f.mem) {
                writeVec(r, f.rm, true, 0, .{ out[0], out[1], 0, 0 });
            } else {
                const p: [*]u8 = @ptrFromInt(@as(usize, @intCast(host)));
                std.mem.writeInt(u64, p[0..8], out[0], .little);
                if (f.l == 1) std.mem.writeInt(u64, p[8..16], out[1], .little);
            }
        },
        .approx => {
            const rcp = (f.imm & 1) != 0;
            var out = r.ymm[a_reg];
            if ((f.imm & 2) != 0) {
                setL32(&out, 0, so.approx(getL32(b, 0), rcp));
            } else for (0..(if (f.l == 1) @as(usize, 8) else 4)) |i| setL32(&out, i, so.approx(getL32(b, i), rcp));
            writeVec(r, f.d, f.vex, f.l, out);
        },
        .phaddsub => writeVec(r, f.d, f.vex, f.l, sse.execSsse3(f.imm, r.ymm[a_reg], b, if (f.l == 1) 32 else 16).?),
        .maskload_ps, .maskload_pd, .maskload_dq, .maskstore_ps, .maskstore_pd, .maskstore_dq, .maskmovdqu, .ldmxcsr, .stmxcsr, .gather => unreachable,
    }
}

/// A float kind with an MXCSR exception unmasked, or a form the decoded
/// tier leaves to the reference executor (`exec`).
inline fn fpMasked(r: *const Regs) bool {
    return (r.mxcsr & 0x1f80) == 0x1f80;
}

/// The memory operand's address (alu_m's, resolved), as opexec.calcEa.
pub fn address(o: Op, next_pc: u64, compat: bool) Op {
    return ops.immediateMemAddress(o, next_pc, compat);
}

/// vec_h `o` in the decoded tier: false if the reference executor must run
/// it (an unmasked exception for a float kind, a masked move, a gather, a
/// store of VCVTPS2PH or MASKMOVDQU); else it ran here. `va` reads the
/// memory operand's address (opexec.calcEa) for a memory form.
pub fn exec(s: c.St, o: Op, va_raw: u64) c.Error!bool {
    const r = s.r;
    const f = F.of(o);
    switch (f.k) {
        .maskload_ps, .maskload_pd, .maskload_dq, .maskstore_ps, .maskstore_pd, .maskstore_dq, .maskmovdqu, .gather => return false,
        .cvtps2ph => if (f.mem) {
            if (!fpMasked(r)) return false;
            const va = try c.checkAccessVa(s, va_raw);
            var buf: [16]u8 = undefined;
            run(r, f, .{ 0, 0, 0, 0 }, @intFromPtr(&buf));
            const lo = std.mem.readInt(u64, buf[0..8], .little);
            if (f.l == 1) try c.writeMem128(s, va, .{ lo, std.mem.readInt(u64, buf[8..16], .little) }) else try c.writeMemNoAlign(s, u64, va, lo);
            return true;
        },
        .ldmxcsr => {
            const va = try c.checkAccessVa(s, va_raw);
            const v = try c.readMem(s, u32, va);
            if ((v & 0xffff_0000) != 0) return error.GeneralProtection;
            r.mxcsr = v;
            return true;
        },
        .stmxcsr => {
            const va = try c.checkAccessVa(s, va_raw);
            try c.writeMem(s, u32, va, r.mxcsr);
            return true;
        },
        else => {},
    }
    if (isFp(f.k) and !fpMasked(r)) return false;
    var b: [4]u64 = .{ 0, 0, 0, 0 };
    if (f.mem) {
        const va = try c.checkAccessVa(s, va_raw);
        const n = memBytes(o);
        if ((o.aux & 0x40) != 0 and (va & 15) != 0) return error.GeneralProtection;
        b = switch (n) {
            4 => .{ try c.readMem(s, u32, va), 0, 0, 0 },
            8 => .{ try c.readMemNoAlign(s, u64, va), 0, 0, 0 },
            32 => try c.readMem256(s, va),
            else => blk: {
                const x = try c.readMem128(s, va);
                break :blk .{ x[0], x[1], 0, 0 };
            },
        };
    } else b = r.ymm[f.rm];
    run(r, f, b, 0);
    return true;
}

/// Compiled code's call (jit/vech.zig) for form `meta` (F.meta, or
/// gatherMeta), its memory operand checked and at host address `host` (all
/// of it in one page; a masked move's linear address instead): 1, changing
/// nothing, when a float kind has an exception unmasked, or an element of
/// a masked move or gather is not in the TLB; else 0.
pub fn jitVecH(regs_ptr: u64, cpu_ptr: u64, meta: u64, host: u64) callconv(.c) u64 {
    const r: *Regs = @ptrFromInt(@as(usize, @intCast(regs_ptr)));
    const f = F.ofMeta(meta);
    const cpu: *Cpu = @ptrFromInt(@as(usize, @intCast(cpu_ptr)));
    switch (f.k) {
        .gather => return jitGather(r, cpu, meta),
        .maskload_ps, .maskload_pd, .maskload_dq, .maskstore_ps, .maskstore_pd, .maskstore_dq, .maskmovdqu => return jitMasked(r, cpu, f, host),
        else => {},
    }
    if (isFp(f.k) and !fpMasked(r)) return 1;
    var b: [4]u64 = .{ 0, 0, 0, 0 };
    if (f.mem and !memWrites(f.k)) {
        const p: [*]const u8 = @ptrFromInt(@as(usize, @intCast(host)));
        const n: usize = switch (f.k) {
            .dpps, .mpsadbw, .phaddsub => if (f.l == 1) 32 else 16,
            .cvtph2ps => if (f.l == 1) 16 else 8,
            .approx => if ((f.imm & 2) != 0) 4 else if (f.l == 1) 32 else 16,
            else => 16,
        };
        if (n == 4) {
            b[0] = std.mem.readInt(u32, p[0..4], .little);
        } else for (0..n / 8) |i| b[i] = std.mem.readInt(u64, p[i * 8 ..][0..8], .little);
    } else if (!f.mem) b = r.ymm[f.rm];
    run(r, f, b, host);
    return 0;
}

// ---- masked moves and gathers --------------------------------------------------

/// The host address of the `size` bytes at linear address `va` from the
/// data TLB (write: the write TLB, which misses on a page holding decoded
/// code), or null: a non-canonical address, a page crossing or a miss.
fn tlbHost(s: c.St, va: u64, comptime size: u64, write: bool) ?u64 {
    const mva = c.checkAccessRange(s, va, size) catch return null;
    return if (write) s.m.writeFast(mva, size) else s.m.readFast(mva, size);
}

/// A masked move at linear address `va` (compiled code checked its
/// segment: flat, or the whole operand within the limit): every masked
/// element's host address first (1 on any miss, nothing changed: the
/// reference executor then runs it element by element), then the move.
fn jitMasked(r: *Regs, cpu: *Cpu, f: F, va: u64) u64 {
    const s: c.St = .{ .r = r, .h = &cpu.priv.hart, .m = cpu };
    var host: [16]u64 = undefined;
    if (f.k == .maskmovdqu) {
        const a = r.ymm[f.d];
        const m = r.ymm[f.rm];
        for (0..16) |i| {
            if ((getL8(m, i) & 0x80) != 0) host[i] = tlbHost(s, va +% i, 1, true) orelse return 1;
        }
        for (0..16) |i| {
            if ((getL8(m, i) & 0x80) != 0) Cpu.hostWrite(u8, host[i], getL8(a, i));
        }
        return 0;
    }
    const mask = r.ymm[f.vvvv];
    const store = memWrites(f.k);
    const q = f.k == .maskload_pd or f.k == .maskstore_pd or ((f.k == .maskload_dq or f.k == .maskstore_dq) and f.w);
    const n: usize = if (q) (if (f.l == 1) @as(usize, 4) else 2) else (if (f.l == 1) @as(usize, 8) else 4);
    for (0..n) |i| {
        const on = if (q) (mask[i] >> 63) != 0 else (getL32(mask, i) >> 31) != 0;
        if (!on) continue;
        host[i] = (if (q) tlbHost(s, va +% i * 8, 8, store) else tlbHost(s, va +% i * 4, 4, store)) orelse return 1;
    }
    if (store) {
        const v = r.ymm[f.d];
        for (0..n) |i| {
            if (q) {
                if ((mask[i] >> 63) != 0) Cpu.hostWrite(u64, host[i], v[i]);
            } else if ((getL32(mask, i) >> 31) != 0) Cpu.hostWrite(u32, host[i], getL32(v, i));
        }
        return 0;
    }
    var out: [4]u64 = .{ 0, 0, 0, 0 };
    for (0..n) |i| {
        if (q) {
            if ((mask[i] >> 63) != 0) out[i] = Cpu.hostRead(u64, host[i]);
        } else if ((getL32(mask, i) >> 31) != 0) setL32(&out, i, Cpu.hostRead(u32, host[i]));
    }
    writeVec(r, f.d, true, f.l, out);
    return 0;
}

/// The meta of gather `o` for jitGather: d, vvvv, the index register, the
/// kind as F.meta's; L (18), W (19), qword indices (20), the segment
/// (21-23), the base code (24-28, 16: none), address size 32 (29), scale
/// (30-31), the displacement (32-63).
pub fn gatherMeta(o: Op) u64 {
    const seg: u64 = memSegmentCode(o);
    return @as(u64, o.d & 15) | (@as(u64, vvvv(o)) << 4) | (@as(u64, vidx(o)) << 8) | (@as(u64, @intFromEnum(Kind.gather)) << 12) |
        (@as(u64, @intFromBool((o.sz & 0x40) != 0)) << 18) | (@as(u64, @intFromBool(wBit(o))) << 19) | (@as(u64, imm8(o) & 1) << 20) |
        (seg << 21) | (@as(u64, o.e & 0x1f) << 24) | (@as(u64, o.e >> 7) << 29) | (@as(u64, (o.e >> 5) & 3) << 30) | ((o.imm & 0xffff_ffff) << 32);
}

/// The segment register code of memory operand `o` (as ops.memSegment; the
/// default in 64-bit mode is any non-FS/GS code).
fn memSegmentCode(o: Op) u8 {
    return ops.memSegment(o);
}

/// A gather from compiled code: every masked element's checks and its
/// in-page TLB entry first (1 on any failure or miss, nothing changed: the
/// decoded tier then runs the reference, which completes elements one by
/// one), then the reference's final state.
fn jitGather(r: *Regs, cpu: *Cpu, meta: u64) u64 {
    const s: c.St = .{ .r = r, .h = &cpu.priv.hart, .m = cpu };
    const dst: u4 = @truncate(meta);
    const mreg: u4 = @truncate(meta >> 4);
    const xreg: u4 = @truncate(meta >> 8);
    const is_256 = (meta >> 18) & 1 != 0;
    const elem_64 = (meta >> 19) & 1 != 0;
    const idx_64 = (meta >> 20) & 1 != 0;
    const segment: u8 = @truncate((meta >> 21) & 7);
    const base_code: u8 = @truncate((meta >> 24) & 0x1f);
    const addr32 = (meta >> 29) & 1 != 0;
    const scale: u6 = @truncate((meta >> 30) & 3);
    const disp: u64 = @bitCast(@as(i64, @as(i32, @bitCast(@as(u32, @truncate(meta >> 32))))));
    const base_va: u64 = if (base_code < 16) (if (addr32) r.gpr[base_code] & 0xffff_ffff else r.gpr[base_code]) else 0;
    const idx_vec = r.ymm[xreg];
    var dst_vec = r.ymm[dst];
    var mask_vec = r.ymm[mreg];
    const count: usize = if (!idx_64 and !elem_64) (if (is_256) 8 else 4) else (if (is_256) 4 else 2);
    const size: u64 = if (elem_64) 8 else 4;
    var vals: [8]u64 = undefined;
    for (0..count) |i| {
        const mbit = if (elem_64) (mask_vec[i] >> 63) != 0 else (getL32(mask_vec, i) >> 31) != 0;
        if (!mbit) continue;
        const raw_idx: i64 = if (idx_64) @bitCast(idx_vec[i]) else @as(i32, @bitCast(getL32(idx_vec, i)));
        var va = base_va +% (@as(u64, @bitCast(raw_idx)) << scale) +% disp;
        if (addr32) va &= 0xffff_ffff;
        va = c.checkAccessVa(s, c.segmentAddress(s, segment, va)) catch return 1;
        c.checkSegmentAccess(s, va, size, false) catch return 1;
        vals[i] = if (elem_64) Cpu.hostRead(u64, tlbHost(s, va, 8, false) orelse return 1) else Cpu.hostRead(u32, tlbHost(s, va, 4, false) orelse return 1);
    }
    for (0..count) |i| {
        if (elem_64) {
            if ((mask_vec[i] >> 63) != 0) dst_vec[i] = vals[i];
            mask_vec[i] = 0;
        } else {
            if ((getL32(mask_vec, i) >> 31) != 0) setL32(&dst_vec, i, @truncate(vals[i]));
            setL32(&mask_vec, i, 0);
        }
    }
    if (idx_64 and !elem_64 and !is_256) {
        dst_vec[1] = 0;
        mask_vec[1] = 0;
    }
    if (is_256 and idx_64 and !elem_64) {
        dst_vec[2] = 0;
        dst_vec[3] = 0;
        mask_vec[2] = 0;
        mask_vec[3] = 0;
    }
    const out_l: u1 = if (is_256 and !(idx_64 and !elem_64)) 1 else 0;
    writeVec(r, dst, true, out_l, dst_vec);
    writeVec(r, mreg, true, out_l, mask_vec);
    return 0;
}
