// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
// Copyright (C) 2026 Gabriel Pérez
const std = @import("std");
const c = @import("state.zig");
const d = @import("decode.zig");
const intops = @import("intops.zig");
pub const vf = @import("ops_f.zig");
pub const vh = @import("ops_h.zig");

pub const H = enum(u8) {
    nop = 0,
    mov_rr,
    mov_ri,
    movzx_rr,
    movsx_rr,
    alu_rr,
    alu_ri,
    test_rr,
    test_ri,
    shift_ri,
    shift_rc,
    imul_rr,
    imul_ri,
    neg_not_r,
    inc_dec_r,
    cmov_rr,
    setcc_r,
    bit_r,
    lea_m,
    load_u,
    load_s,
    store_r,
    push_r,
    /// PUSH of a memory operand (FF /6; e, aux, imm as alu_m's), sz the
    /// stack width (32 or 64).
    push_m,
    pop_r,
    load_v,
    store_v,
    vec_op,
    jcc_exit,
    jcc_side,
    jmp_f,
    call_f,
    ret_op,
    jmp_r,
    call_r,
    generic,
    step_cross,
    trap_ill,
    goto,
    alu_m,
    jmp_m,
    call_m,
    alu_mem,
    store_i,
    /// INC (d 0), DEC (1), NOT (2) or NEG (3) of a memory operand of sz bits.
    unary_m,
    /// IMUL r(d), r/m: a 32- or 64-bit memory operand. With aux bit 7, IMUL
    /// r(d), r/m, imm (69, 6B): imm packs the raw disp32 and the imm32 as
    /// alu_mem's (immediateMemAddress, memoryImmediate).
    imul_m,
    /// MUL (d 0) or IMUL (d 1) RDX:RAX = RAX * r(e), 32 or 64 bits.
    mul_r,
    /// MUL (d 0) or IMUL (d 1) RDX:RAX = RAX * a memory operand.
    mul_m,
    /// A locked read-modify-write, XCHG with memory, XADD or CMPXCHG with
    /// a memory destination (atomicOp). The decoded tier runs it through
    /// the reference executor; compiled code inline (jit/mem.zig).
    atomic,
    /// An instruction that crosses the page end (tier.zig crossOp): the
    /// first sz bytes on the block's page, the rest on the next one, checked
    /// on every execution. Its decoded op is slot e of the block; imm and d
    /// hold that op's usage (crossUse).
    cross,
    /// CMOVcc r, m (0F 40-4F): d the register | cc << 4, sz 32 or 64, the
    /// operand as alu_m's. The load happens (and faults) whatever cc says.
    cmov_m,
    /// SETcc m8 (0F 90-9F): d the condition, the operand as alu_m's.
    setcc_m,
    /// SHLD (aux bit 0 clear) or SHRD (set) of register d with bits from
    /// register e, 32 or 64 bits: by CL (aux bit 1) or by imm (masked,
    /// never 0).
    shd_r,
    /// MULX r(d & 15), r(d >> 4), m: alu_m's operand, sz 32 or 64.
    mulx_m,
    /// BSF (d bit 4 clear) or BSR (set) into r(d & 15) from register e,
    /// 32 or 64 bits.
    bscan_r,
    /// BSF or BSR as bscan_r's from a memory operand (alu_m's).
    bscan_m,
    /// A vec_op whose second source (s2) is a memory operand (vecMemOp).
    vec_m,
    /// A vector op of VecXKind, laid out as vec_op (sz the VecXKind).
    vec_x,
    /// VFMADD/VFMSUB/VFNMADD/VFNMSUB/VFMADDSUB/VFMSUBADD (fmaOp).
    fma,
    /// An MMX instruction (mmxDecode): sz the MmxKind, bit 7 a memory
    /// operand; d the MMX register of the reg field; e the r/m register
    /// (an MMX register, or the GPR of MOVD/MOVQ) or, with a memory
    /// operand, the memory operand as alu_m's (aux, imm); aux the count of
    /// an immediate shift.
    mmx,
    // Integer forms of intops.zig (jit/intx.zig), laid out there.
    muldiv_r,
    muldiv_m,
    shift_m,
    rc_r,
    sign_fill,
    bt_r,
    bt_m,
    push_i,
    leave,
    movbe_m,
    xchg_rr,
    flag_op,
    /// An SSE/AVX float or float data-movement op (ops_f.zig), laid out as
    /// vec_op (sz the ops_f.Kind).
    vec_f,
    /// A bit_r form with a memory r/m operand (sz 32 or 64): d as bit_r's,
    /// the memory operand as alu_m's but imm (ops.immediateMemAddress) packs
    /// the raw disp32, the BitKind (bits 32-39), the s1 register (40-43) and
    /// RORX's count (44-49). Not MULX (mulx_m).
    bit_m,
    /// An SSE/AVX form run by a function of the reference's code on decoded
    /// fields (ops_h.zig): PCLMULQDQ, PCMPxSTRx, SHA1, F16C, DPPS and the
    /// like, the masked moves, the gathers, LDMXCSR and STMXCSR.
    vec_h,
};

/// The MMX instructions compiled code runs (jit/mmx.zig); the decoded tier
/// runs them as the reference executor does (opexec.execMmx).
pub const MmxKind = enum(u7) {
    /// MOVD mm, r/m32 (0F 6E)
    movd_in,
    /// MOVQ mm, r/m64 (REX.W 0F 6E)
    movq_in,
    /// MOVD r/m32, mm (0F 7E)
    movd_out,
    /// MOVQ r/m64, mm (REX.W 0F 7E)
    movq_out,
    /// MOVQ mm, mm/m64 (0F 6F)
    mov_load,
    /// MOVQ mm/m64, mm (0F 7F)
    mov_store,
    paddq,
    psubq,
    pmuludq,
    pand,
    pandn,
    por,
    pxor,
    /// shifts of the r/m register by aux (0F 73 /6, /2; 0F 72 /6, /2)
    psllq_i,
    psrlq_i,
    pslld_i,
    psrld_i,
    /// shifts by the count in mm/m64 (0F F3, D3)
    psllq,
    psrlq,
    paddd,
    psubd,
    paddb,
    paddw,
    psubb,
    psubw,
    /// shifts of the r/m register by aux (0F 71 /6, /2)
    psllw_i,
    psrlw_i,
    punpckldq,
    punpckhdq,
    emms,
    /// the two-operand ops of sse_avx.zig execIntAluVec on MMX registers
    /// (mmxAluOpcode), mm/m64 the second operand
    punpcklbw,
    punpcklwd,
    packsswb,
    pcmpgtb,
    pcmpgtw,
    pcmpgtd,
    packuswb,
    punpckhbw,
    punpckhwd,
    packssdw,
    pcmpeqb,
    pcmpeqw,
    pcmpeqd,
    psrlw,
    psrld,
    pmullw,
    psubusb,
    psubusw,
    pminub,
    paddusb,
    paddusw,
    pmaxub,
    pavgb,
    psraw,
    psrad,
    pavgw,
    pmulhuw,
    pmulhw,
    psubsb,
    psubsw,
    pminsw,
    paddsb,
    paddsw,
    pmaxsw,
    psllw,
    pslld,
    pmaddwd,
    psadbw,
    /// arithmetic shifts of the r/m register by aux (0F 71 /4, 0F 72 /4)
    psraw_i,
    psrad_i,
    /// PSHUFW mm, mm, imm8 (aux the immediate; the memory form stays generic)
    pshufw,
    /// PMOVMSKB r32, mm (d the GPR, e the MMX register)
    pmovmskb,
    /// PEXTRW r32, mm, imm8 (d the GPR, e the MMX register, aux the immediate)
    pextrw,
    /// PINSRW mm, r32, imm8 (e the GPR, aux the immediate; the memory form
    /// stays generic)
    pinsrw,
    /// MOVNTQ m64, mm
    movntq,
};

/// The 0F opcode of MMX op `k` that execIntAluVec runs, or null.
pub fn mmxAluOpcode(k: MmxKind) ?u8 {
    return switch (k) {
        .paddq => 0xd4,
        .psubq => 0xfb,
        .pmuludq => 0xf4,
        .pand => 0xdb,
        .pandn => 0xdf,
        .por => 0xeb,
        .pxor => 0xef,
        .psllq => 0xf3,
        .psrlq => 0xd3,
        .paddd => 0xfe,
        .psubd => 0xfa,
        .paddb => 0xfc,
        .paddw => 0xfd,
        .psubb => 0xf8,
        .psubw => 0xf9,
        .punpckldq => 0x62,
        .punpckhdq => 0x6a,
        .punpcklbw => 0x60,
        .punpcklwd => 0x61,
        .packsswb => 0x63,
        .pcmpgtb => 0x64,
        .pcmpgtw => 0x65,
        .pcmpgtd => 0x66,
        .packuswb => 0x67,
        .punpckhbw => 0x68,
        .punpckhwd => 0x69,
        .packssdw => 0x6b,
        .pcmpeqb => 0x74,
        .pcmpeqw => 0x75,
        .pcmpeqd => 0x76,
        .psrlw => 0xd1,
        .psrld => 0xd2,
        .pmullw => 0xd5,
        .psubusb => 0xd8,
        .psubusw => 0xd9,
        .pminub => 0xda,
        .paddusb => 0xdc,
        .paddusw => 0xdd,
        .pmaxub => 0xde,
        .pavgb => 0xe0,
        .psraw => 0xe1,
        .psrad => 0xe2,
        .pavgw => 0xe3,
        .pmulhuw => 0xe4,
        .pmulhw => 0xe5,
        .psubsb => 0xe8,
        .psubsw => 0xe9,
        .pminsw => 0xea,
        .paddsb => 0xec,
        .paddsw => 0xed,
        .pmaxsw => 0xee,
        .psllw => 0xf1,
        .pslld => 0xf2,
        .pmaddwd => 0xf5,
        .psadbw => 0xf6,
        else => null,
    };
}

const mmx_alu_kinds = blk: {
    var m: [256]?MmxKind = @splat(null);
    for (@typeInfo(MmxKind).@"enum".fields) |f| {
        const k: MmxKind = @enumFromInt(f.value);
        if (mmxAluOpcode(k)) |op| m[op] = k;
    }
    break :blk m;
};

pub inline fn mmxKind(o: Op) MmxKind {
    return @enumFromInt(o.sz & 0x7f);
}

pub inline fn mmxIsMem(o: Op) bool {
    return (o.sz & 0x80) != 0;
}

/// The bytes the memory operand of MMX op `o` accesses.
pub fn mmxMemBytes(o: Op) u64 {
    return switch (mmxKind(o)) {
        .movd_in, .movd_out => 4,
        else => 8,
    };
}

/// Whether MMX op `o`'s memory operand is written (else read).
pub fn mmxMemWrites(o: Op) bool {
    return switch (mmxKind(o)) {
        .movd_out, .movq_out, .mov_store, .movntq => true,
        else => false,
    };
}

fn mmxDecode(insn: d.Insn, next_raw: u64, off: u16) ?Dec {
    if (insn.is_vex or insn.map != .of or insn.p_66 or insn.p_f2 or insn.p_f3 or insn.p_lock) return null;
    if (insn.op == 0x77) return .{ .op = .{ .h = .mmx, .sz = @intFromEnum(MmxKind.emms), .len = insn.len, .off = off }, .ends = false };
    if (!insn.has_modrm) return null;
    const w = insn.rexW();
    var count: u8 = 0;
    const kind: MmxKind = switch (insn.op) {
        0x6e => if (w) .movq_in else .movd_in,
        0x7e => if (w) .movq_out else .movd_out,
        0x6f => .mov_load,
        0x7f => .mov_store,
        0x71, 0x72, 0x73 => blk: {
            if (!insn.isReg()) return null;
            const sub = (insn.modrm >> 3) & 7;
            count = @truncate(insn.imm);
            break :blk switch (sub) {
                2 => if (insn.op == 0x73) MmxKind.psrlq_i else if (insn.op == 0x72) MmxKind.psrld_i else MmxKind.psrlw_i,
                4 => if (insn.op == 0x72) MmxKind.psrad_i else if (insn.op == 0x71) MmxKind.psraw_i else return null,
                6 => if (insn.op == 0x73) MmxKind.psllq_i else if (insn.op == 0x72) MmxKind.pslld_i else MmxKind.psllw_i,
                else => return null,
            };
        },
        0x70, 0xc4, 0xc5, 0xd7 => blk: {
            if (!insn.isReg()) return null;
            count = @truncate(insn.imm);
            break :blk switch (insn.op) {
                0x70 => MmxKind.pshufw,
                0xc4 => MmxKind.pinsrw,
                0xc5 => MmxKind.pextrw,
                else => MmxKind.pmovmskb,
            };
        },
        0xe7 => if (insn.isReg()) return null else .movntq,
        else => mmx_alu_kinds[insn.op] orelse return null,
    };
    const gpr = kind == .movd_in or kind == .movq_in or kind == .movd_out or kind == .movq_out or kind == .pinsrw;
    // the GPR in the reg field
    const gpr_d = kind == .pmovmskb or kind == .pextrw;
    if (insn.isReg()) return .{
        .op = .{ .h = .mmx, .d = if (gpr_d) insn.regField() else insn.regField() & 7, .e = if (gpr) insn.rmField() else insn.rmField() & 7, .sz = @intFromEnum(kind), .len = insn.len, .aux = count, .off = off },
        .ends = false,
    };
    const me = encodeMem(insn, next_raw, false) orelse return null;
    return .{
        .op = .{ .h = .mmx, .d = insn.regField() & 7, .e = me.e, .sz = @as(u8, @intFromEnum(kind)) | 0x80, .len = insn.len, .aux = me.idx_seg, .off = off, .imm = me.disp },
        .ends = false,
    };
}

pub const BitKind = enum(u8) {
    bswap = 0,
    popcnt = 1,
    lzcnt = 2,
    tzcnt = 3,
    andn = 4,
    shlx = 5,
    shrx = 6,
    sarx = 7,
    rorx = 8,
    blsi = 9,
    blsmsk = 10,
    blsr = 11,
    /// d = e & ((1 << s1[7:0]) - 1), e: s1 << 4 | src as andn's.
    bzhi = 12,
    /// MULX: d (high half) and s1 (low half) = RDX * src, no flags; e as
    /// andn's.
    mulx = 13,
    /// BEXTR d, src, s1 (start s1[7:0], length s1[15:8]); e as andn's.
    bextr = 14,
    /// PDEP / PEXT d, s1 (the source), src (the mask); e as andn's.
    pdep = 15,
    pext = 16,
};

pub const VecKind = enum(u8) {
    vmov = 0,
    vzero = 1,
    vand = 2,
    vandn = 3,
    vor = 4,
    vxor = 5,
    // Byte/word add/sub aux: 0 wrapping, 1 unsigned saturation, 2 signed.
    paddb = 6,
    paddw = 7,
    paddd = 8,
    paddq = 9,
    psubb = 10,
    psubw = 11,
    psubd = 12,
    psubq = 13,
    pcmpeqb = 14,
    pcmpeqw = 15,
    pcmpeqd = 16,
    pcmpeqq = 17,
    pcmpgtb = 18,
    pcmpgtw = 19,
    pcmpgtd = 20,
    pcmpgtq = 21,
    pminub = 22,
    pmaxub = 23,
    pminsb = 24,
    pmaxsb = 25,
    pminsw = 26,
    pmaxsw = 27,
    pminud = 28,
    pmaxud = 29,
    pminsd = 30,
    pmaxsd = 31,
    pmovmskb = 32,
    pshufb = 33,
    pshufd = 34,
    psllw_i = 35,
    psrlw_i = 36,
    psraw_i = 37,
    pslld_i = 38,
    psrld_i = 39,
    psrad_i = 40,
    psllq_i = 41,
    psrlq_i = 42,
    vpbroadcastb = 43,
    vpbroadcastw = 44,
    vpbroadcastd = 45,
    vpbroadcastq = 46,
    mov_g2x = 47,
    mov_x2g = 48,
    aesenc = 49,
    aesenclast = 50,
    aesdec = 51,
    aesdeclast = 52,
    aesimc = 53,
    sha256rnds2 = 54,
    sha256msg1 = 55,
    sha256msg2 = 56,
    pmulld = 57,
    /// scalar SSE float, lane 0 only. aux: bits 0-1 add/sub/mul/div, bit 2 f64, bit 3 move lane 0 instead.
    fp_s = 58,
    unpack = 59,
    movq = 60,
    pshufw = 61,
    palignr = 62,
    /// aux 0: PMULUDQ; aux 1: PMADDWD. Both widen integer products.
    pmul_wide = 63,
};

/// The kinds of vec_x (a second table: VecKind is full). aux and imm as vec_op's.
pub const VecXKind = enum(u8) {
    packsswb = 0,
    packssdw = 1,
    packuswb = 2,
    packusdw = 3,
    pavgb = 4,
    pavgw = 5,
    pmullw = 6,
    pmulhw = 7,
    pmulhuw = 8,
    pmuldq = 9,
    pminuw = 10,
    pmaxuw = 11,
    pabsb = 12,
    pabsw = 13,
    pabsd = 14,
    psignb = 15,
    psignw = 16,
    psignd = 17,
    psadbw = 18,
    /// imm: the byte count
    pslldq = 19,
    psrldq = 20,
    /// shifts by the count in s2's low quadword
    psrlw = 21,
    psrld = 22,
    psrlq = 23,
    psraw = 24,
    psrad = 25,
    psllw = 26,
    pslld = 27,
    psllq = 28,
    /// imm: the blend control
    pblendw = 29,
    vpblendd = 30,
    /// imm bits 0-3: the mask register (xmm0 for the legacy form); bits
    /// 4-5: the element, 0 bytes, 1 dwords (BLENDVPS), 2 qwords (BLENDVPD)
    pblendvb = 31,
    /// imm bits 0-2: 0 BW, 1 BD, 2 BQ, 3 WD, 4 WQ, 5 DQ; bit 3 zero-extend
    pmovx = 32,
    /// per-lane counts (AVX2); imm bit 0: 64-bit lanes
    psllv = 33,
    psrlv = 34,
    psrav = 35,
    pmulhrsw = 36,
    pmaddubsw = 37,
    /// PEXTRB/W/D/Q to GPR d from s2; imm bits 0-3 the lane, 4-5 log2 bytes
    pextr = 38,
    /// PINSRB/W/D/Q: d = s1 with a lane from GPR s2; imm as pextr's
    pinsr = 39,
    // Scalar SSE/AVX float (lane 0; d = s1 with lane 0 replaced). imm bit 0:
    // f64 (sd) instead of f32 (ss).
    /// SQRTSS/SQRTSD
    fsqrt = 40,
    /// MINSS/MINSD, imm bit 1: MAXSS/MAXSD
    fminmax = 41,
    /// CVTSI2SS/CVTSI2SD from GPR s2, imm bit 1: a 64-bit source
    fcvtsi = 42,
    /// CMPSS/CMPSD, imm bits 4-6: the predicate (0-7 only)
    fcmp = 43,
};

pub const Op = extern struct {
    h: H,
    d: u8 = 0,
    e: u8 = 0,
    sz: u8 = 0,
    len: u8 = 0,
    aux: u8 = 0,
    off: u16 = 0,
    imm: u64 = 0,
};

comptime {
    std.debug.assert(@sizeOf(Op) == 16);
    for (@typeInfo(VecKind).@"enum".fields) |f| std.debug.assert(f.value < 64);
}

pub const Dec = struct {
    op: Op,
    ends: bool,
    target: u64 = 0,
};

inline fn sextVal(v: u64, bits: u8) u64 {
    return switch (bits) {
        8 => @bitCast(@as(i64, @as(i8, @bitCast(@as(u8, @truncate(v)))))),
        16 => @bitCast(@as(i64, @as(i16, @bitCast(@as(u16, @truncate(v)))))),
        32 => @bitCast(@as(i64, @as(i32, @bitCast(@as(u32, @truncate(v)))))),
        else => v,
    };
}

pub inline fn gpr8Code(reg: u4, has_rex: bool) u8 {
    if (!has_rex and reg >= 4 and reg < 8) return 16 + (@as(u8, reg) - 4);
    return reg;
}

pub inline fn hasFeat(isa: u64, f: c.Feature) bool {
    return (c.implemented & c.featureBit(f) != 0) and (isa & c.featureBit(f) != 0);
}

pub const MemEnc = struct {
    e: u8,
    idx_seg: u8,
    disp: u64,
};

// A memory operand's aux bits 0-5 (`idx_seg`): bits 0-3 the index register
// (`mem_no_index`, RSP's code, for none: RSP is never an index), bit 4 a GS
// and bit 5 an FS override. Other segment prefixes are encoded only where they
// select the default segment anyway: always in 64-bit mode (ignored there),
// in compatibility mode DS for a base other than ESP/EBP and SS for those.
pub const mem_no_index: u8 = 4;
pub const mem_gs: u8 = 0x10;
pub const mem_fs: u8 = 0x20;

pub inline fn memIndex(o: Op) ?u4 {
    const idx: u4 = @truncate(o.aux);
    return if (idx == mem_no_index) null else idx;
}

/// The segment of memory op `o` (state.segBase numbering): 0 for LEA, FS 5,
/// GS 6, else SS for an RSP/RBP/R12/R13 base and DS otherwise.
pub fn memSegment(o: Op) u8 {
    if (o.h == .lea_m) return 0;
    if ((o.aux & mem_fs) != 0) return 5;
    if ((o.aux & mem_gs) != 0) return 6;
    const base = o.e & 0x1f;
    return if (base == 4 or base == 5 or base == 12 or base == 13) 3 else 4;
}

/// The memory operand of `insn` as alu_m's (e, aux, imm), for compiled code
/// that runs a generic op's form itself (jit/x87.zig); null if none.
pub fn memOperand(insn: d.Insn, next_raw: u64) ?Op {
    const me = encodeMem(insn, next_raw, false) orelse return null;
    return .{ .h = .alu_m, .e = me.e, .aux = me.idx_seg, .len = insn.len, .imm = me.disp };
}

pub fn encodeMem(insn: d.Insn, next_raw: u64, is_lea: bool) ?MemEnc {
    if (!insn.has_modrm or insn.isReg() or insn.addr_size == 16 or insn.p_lock) return null;
    const m = insn.mod();
    const rm = insn.modrm & 7;
    var base: u8 = 16;
    var idx: u8 = mem_no_index;
    var scale: u8 = 0;
    var disp: u64 = @bitCast(insn.disp);
    if (insn.has_sib) {
        scale = @truncate(insn.sib >> 6);
        const idx_raw: u4 = (@as(u4, insn.rexX()) << 3) | @as(u4, @truncate((insn.sib >> 3) & 7));
        const base_raw: u4 = (@as(u4, insn.rexB()) << 3) | @as(u4, @truncate(insn.sib & 7));
        base = if ((insn.sib & 7) == 5 and m == 0) 16 else base_raw;
        idx = idx_raw;
    } else if (m == 0 and rm == 5) {
        base = 17;
        disp = if (insn.is_compat) @as(u32, @truncate(disp)) else (next_raw +% disp);
    } else {
        base = insn.rmField();
    }
    var seg: u8 = 0;
    if (!is_lea) switch (insn.seg) {
        0 => {},
        5 => seg = mem_fs,
        6 => seg = mem_gs,
        else => if (insn.is_compat and insn.seg != @as(u8, if (base == 4 or base == 5) 3 else 4)) return null,
    };
    const addr32: u8 = @intFromBool(insn.addr_size == 32);
    return .{
        .e = (addr32 << 7) | (scale << 5) | base,
        .idx_seg = seg | idx,
        .disp = disp,
    };
}

// Memory-destination ALU/TEST packs the register code and ALU kind into d.
// aux keeps the normal index/FS fields, bit 6 selects TEST, and bit 7 an
// immediate. Immediate forms pack raw disp32 and imm32 into the one slot;
// resolve RIP/EIP-relative displacement only when constructing the address.
fn aluMemEnc(insn: d.Insn, me: MemEnc, size: u8, kind: u8, reg: u8, immediate: ?u64, test_only: bool, off: u16) Dec {
    const payload = if (immediate) |iv|
        @as(u64, @as(u32, @truncate(@as(u64, @bitCast(insn.disp))))) | (@as(u64, @as(u32, @truncate(iv))) << 32)
    else
        me.disp;
    return .{
        .op = .{
            .h = .alu_mem,
            .d = reg | (kind << 5),
            .e = me.e,
            .sz = size,
            .len = insn.len,
            .aux = me.idx_seg | (if (test_only) @as(u8, 0x40) else 0) | (if (immediate != null) @as(u8, 0x80) else 0),
            .off = off,
            .imm = payload,
        },
        .ends = false,
    };
}

pub fn aluMemAddress(o: Op, next_pc: u64, compat: bool) Op {
    return if ((o.aux & 0x80) != 0) immediateMemAddress(o, next_pc, compat) else o;
}

/// Memory forms with an immediate pack raw disp32 below imm32. Preserve
/// absolute i386 addressing and resolve RIP/EIP-relative addresses at use.
fn unaryMem(insn: d.Insn, me: MemEnc, size: u8, kind: u8, off: u16) Dec {
    return .{
        .op = .{ .h = .unary_m, .d = kind, .e = me.e, .sz = size, .len = insn.len, .aux = me.idx_seg, .off = off, .imm = me.disp },
        .ends = false,
    };
}

pub fn immediateMemAddress(o: Op, next_pc: u64, compat: bool) Op {
    var address = o;
    address.imm = sextVal(@as(u32, @truncate(o.imm)), 32);
    if (o.e & 0x1f == 17 and !compat) address.imm +%= next_pc;
    return address;
}

// ---- atomic ops ----------------------------------------------------------
//
// LOCK-prefixed read-modify-writes and the exchanges with a memory operand.
// On one CPU (no -Dkwemu-atomics) a locked ALU op or INC/DEC/NOT/NEG is the
// unlocked one (the reference executor's own path: one write check, then
// the read and the write), so it decodes to alu_mem or unary_m. Everything
// else is an atomic op, which the decoded tier runs through the reference
// executor and compiled code inline (jit/mem.zig emitAtomic):
//   e, imm, aux bits 0-5   the memory operand, as alu_m's (form 1: imm as
//                          alu_mem's immediate forms)
//   aux bits 6-7           the form: 0 ALU op with register d bits 0-4, 1 ALU
//                          op with an immediate, 2 unary, 3 exchange
//   d bits 5-7             forms 0, 1: the ALU kind (ADD, OR, AND, SUB, XOR;
//                          ADC and SBB under LOCK stay generic on SMP);
//                          2: 0 INC, 1 DEC, 2 NOT, 3 NEG; 3: bits 5-6 0 XCHG,
//                          1 XADD, 2 CMPXCHG, bit 7 locked (XCHG always)
// 16-byte CMPXCHG16B, the bit tests and ADC/SBB on SMP stay generic.

pub const AtomicForm = enum(u2) { alu_reg, alu_imm, unary, exchange };

/// Whether atomic ops are made: only where compiled code runs them inline
/// (JIT builds; SMP ones when ctrl.zig's pair lock is public, jit/mem.zig).
/// Elsewhere they stay generic ops, which keep their packed decode.
pub const atomic_ops = @import("../emu/jitcore.zig").enabled and (!c.smp or @hasDecl(@import("ctrl.zig"), "pair_lock"));

pub inline fn atomicForm(o: Op) AtomicForm {
    return @enumFromInt(o.aux >> 6);
}

fn atomicOp(insn: d.Insn, next_raw: u64, off: u16) ?Dec {
    if (insn.is_vex or !insn.has_modrm or insn.isReg()) return null;
    const exchange: ?u8 = switch (insn.map) {
        .one => if (insn.op == 0x86 or insn.op == 0x87) 0 else null,
        .of => switch (insn.op) {
            0xc0, 0xc1 => 1,
            0xb0, 0xb1 => 2,
            else => null,
        },
        else => null,
    };
    if (exchange == null and !insn.p_lock) return null;
    var plain = insn;
    plain.p_lock = false;
    const me = encodeMem(plain, next_raw, false) orelse return null;
    const sub: u8 = (insn.modrm >> 3) & 7;
    const byte_op = insn.op & 1 == 0;
    const size: u8 = if (byte_op) 8 else insn.op_size;
    const reg: u8 = if (size == 8) gpr8Code(insn.regField(), insn.has_rex) else insn.regField();
    if (exchange) |x| {
        if (!atomic_ops) return null;
        const locked: u8 = @intFromBool(x == 0 or insn.p_lock);
        return atomicDec(insn, me, size, .exchange, reg | x << 5 | locked << 7, me.disp, off);
    }
    if (insn.map != .one) return null;
    switch (insn.op) {
        0x00, 0x01, 0x08, 0x09, 0x10, 0x11, 0x18, 0x19, 0x20, 0x21, 0x28, 0x29, 0x30, 0x31 => {
            const kind: u8 = (insn.op >> 3) & 7;
            if (!c.smp) return aluMemEnc(plain, me, size, kind, reg, null, false, off);
            if (kind == 2 or kind == 3 or !atomic_ops) return null;
            return atomicDec(insn, me, size, .alu_reg, reg | kind << 5, me.disp, off);
        },
        0x80, 0x81, 0x83 => {
            const sz: u8 = if (insn.op == 0x80) 8 else insn.op_size;
            const iv: u64 = if (insn.op == 0x83) sextVal(insn.imm, 8) else sextVal(insn.imm, 32);
            if (!c.smp) return aluMemEnc(plain, me, sz, sub, 0, iv, false, off);
            if (sub == 2 or sub == 3 or !atomic_ops) return null;
            const payload = @as(u64, @as(u32, @truncate(@as(u64, @bitCast(insn.disp))))) | (@as(u64, @as(u32, @truncate(iv))) << 32);
            return atomicDec(insn, me, sz, .alu_imm, sub << 5, payload, off);
        },
        0xfe, 0xff, 0xf6, 0xf7 => {
            // validEncoding: FE/FF /0 /1, F6/F7 /2 /3.
            if (!c.smp) return unaryMem(plain, me, size, sub, off);
            if (!atomic_ops) return null;
            return atomicDec(insn, me, size, .unary, sub << 5, me.disp, off);
        },
        else => return null,
    }
}

fn atomicDec(insn: d.Insn, me: MemEnc, size: u8, form: AtomicForm, dd: u8, imm: u64, off: u16) Dec {
    return .{
        .op = .{ .h = .atomic, .d = dd, .e = me.e, .sz = size, .len = insn.len, .aux = me.idx_seg | @as(u8, @intFromEnum(form)) << 6, .off = off, .imm = imm },
        .ends = false,
    };
}

pub fn memoryImmediate(o: Op) u64 {
    return sextVal(o.imm >> 32, 32);
}

/// add/sub/mul/div of opcode 58/5c/59/5e
fn fpScalarKind(op: u8) u64 {
    return switch (op) {
        0x58 => 0,
        0x5c => 1,
        0x59 => 2,
        else => 3,
    };
}

/// An fp_s add/sub/mul/div between registers (pp 2 is ss, 3 is sd). With an exception unmasked in MXCSR the
/// decoded tier runs it through the reference executor, which raises #XM exactly.
fn fpScalarEnc(d_reg: u4, s1: u4, s2: u4, is_vex: bool, op: u8, pp: u2, len: u8, off: u16) Dec {
    return vecOpEnc(d_reg, s1, s2, is_vex, 0, .fp_s, fpScalarKind(op) | (@as(u64, @intFromBool(pp == 3)) << 2), len, off);
}

fn packedSaturation(opcode: u8) u64 {
    return switch (opcode) {
        0xd8, 0xd9, 0xdc, 0xdd => 1,
        0xe8, 0xe9, 0xec, 0xed => 2,
        else => 0,
    };
}

pub fn vecOpEnc(d_reg: u4, s1: u4, s2: u4, is_vex: bool, l: u1, kind: VecKind, imm: u64, len: u8, off: u16) Dec {
    const sz: u8 = (@as(u8, @intFromBool(is_vex)) << 7) | (@as(u8, l) << 6) | @intFromEnum(kind);
    return .{
        .op = .{
            .h = .vec_op,
            .d = d_reg,
            .e = (@as(u8, s1) << 4) | @as(u8, s2),
            .sz = sz,
            .len = len,
            .aux = @truncate(imm),
            .off = off,
            .imm = imm,
        },
        .ends = false,
    };
}

pub fn vecMoveMemEnc(insn: d.Insn, next_pc: u64, bytes: u8, store: bool, off: u16) ?Dec {
    const me = encodeMem(insn, next_pc, false) orelse return null;
    return .{
        .op = .{ .h = if (store) .store_v else .load_v, .d = insn.regField(), .e = me.e, .sz = bytes | (if (insn.is_vex) @as(u8, 0x80) else 0), .len = insn.len, .aux = me.idx_seg, .off = off, .imm = me.disp },
        .ends = false,
    };
}

fn unpackControl(op: u8) u8 {
    return switch (op) {
        0x60...0x62 => op - 0x60,
        0x68...0x6a => 4 | (op - 0x68),
        0x6c => 3,
        else => 7,
    };
}

/// Byte indexes for a 128-bit interleave. AVX2 applies the same permutation
/// independently to each 128-bit lane. Bit 2 selects the high source half.
pub fn unpackMask(control: u8) [16]u8 {
    const log: u3 = @truncate(control & 3);
    const bytes = @as(u8, 1) << log;
    const first: u8 = if (control & 4 != 0) 8 else 0;
    var mask: [16]u8 = undefined;
    for (&mask, 0..) |*value, i| {
        const at: u8 = @intCast(i);
        value.* = first + ((at >> (log + 1)) << log) + (at & (bytes - 1)) + (((at >> log) & 1) << 4);
    }
    return mask;
}

// ---- generic ops: the decoded instruction, packed ----------------------------
//
// A generic op runs the reference executor. Its decode (d.Insn) is packed into
// fields the op does not otherwise use, so that the decoded tier and compiled
// code (opexec.jitGeneric) rebuild it from the op and the block's raw bytes
// instead of decoding the bytes again at every execution:
//   imm bits 0-11   the instruction's offset in the block's raw bytes
//   imm bits 12-63  lo: bit 0 valid, map, opcode, ModR/M, SIB, prefixes, sizes
//   d, e, aux       hi: immediate size, VEX fields
// The displacement and immediate are read back from the raw bytes (they end
// the instruction). `packGeneric` keeps a packing only if unpacking it gives
// the decoder's result field for field; anything else stays unpacked (decoded
// at every execution, as before).

const raw_off_bits = 12;

fn sizeCode(n: u64) ?u3 {
    return switch (n) {
        0 => 0,
        1 => 1,
        2 => 2,
        4 => 3,
        8 => 4,
        else => null,
    };
}

fn codeSize(c3: u64) usize {
    return switch (c3 & 7) {
        0 => 0,
        1 => 1,
        2 => 2,
        3 => 4,
        else => 8,
    };
}

fn widthCode(w: u8) ?u2 {
    return switch (w) {
        8 => 0,
        16 => 1,
        32 => 2,
        64 => 3,
        else => null,
    };
}

inline fn readLe(raw: [*]const u8, n: usize) u64 {
    return switch (n) {
        1 => raw[0],
        2 => std.mem.readInt(u16, raw[0..2], .little),
        4 => std.mem.readInt(u32, raw[0..4], .little),
        else => std.mem.readInt(u64, raw[0..8], .little),
    };
}

/// The instruction packed into generic op `o` (from the raw bytes `raw`, the
/// instruction's own), or null when the op holds no packing.
pub fn unpackGeneric(o: Op, raw: [*]const u8) ?d.Insn {
    var insn: d.Insn = undefined;
    return if (unpackInto(o, raw, &insn)) insn else null;
}

/// `unpackGeneric` into `insn`; false (and `insn` undefined) without a packing.
pub fn unpackInto(o: Op, raw: [*]const u8, insn: *d.Insn) bool {
    const lo = o.imm >> raw_off_bits;
    if (lo & 1 == 0) return false;
    const hi: u64 = @as(u64, o.d) | @as(u64, o.e) << 8 | @as(u64, o.aux) << 16;
    const len: usize = @min(o.len, 15);
    const dsz = codeSize(lo >> 47);
    const isz = codeSize(hi);
    if (isz + dsz > len) return false;
    insn.* = .{
        .len = o.len,
        .map = @enumFromInt(@as(u2, @truncate(lo >> 1))),
        .op = @truncate(lo >> 3),
        .modrm = @truncate(lo >> 11),
        .sib = @truncate(lo >> 19),
        .has_modrm = lo >> 27 & 1 != 0,
        .has_sib = lo >> 28 & 1 != 0,
        .has_rex = lo >> 29 & 1 != 0,
        .rex = if (lo >> 29 & 1 != 0) 0x40 | @as(u8, @truncate(lo >> 30 & 0xf)) else 0,
        .p_66 = lo >> 34 & 1 != 0,
        .p_67 = lo >> 35 & 1 != 0,
        .p_f2 = lo >> 36 & 1 != 0,
        .p_f3 = lo >> 37 & 1 != 0,
        .p_lock = lo >> 38 & 1 != 0,
        .seg = @truncate(lo >> 39 & 7),
        .op_size = @as(u8, 8) << @as(u3, @truncate(lo >> 42 & 3)),
        .addr_size = @as(u8, 8) << @as(u3, @truncate(lo >> 44 & 3)),
        .is_compat = lo >> 46 & 1 != 0,
        .is_vex = hi >> 3 & 1 != 0,
        .vex_l = @truncate(hi >> 4),
        .vex_w = @truncate(hi >> 5),
        .vex_pp = @truncate(hi >> 6),
        .vex_vvvv = @truncate(hi >> 8),
        .vex_vvvv_all_ones = hi >> 12 & 1 != 0,
        .vex_r = @truncate(hi >> 13),
        .vex_x = @truncate(hi >> 14),
        .vex_b = @truncate(hi >> 15),
        .imm = if (isz != 0) readLe(raw + len - isz, isz) else 0,
        .disp = if (dsz != 0) blk: {
            const v = readLe(raw + len - isz - dsz, dsz);
            const sh: u6 = @intCast(64 - 8 * dsz);
            break :blk @as(i64, @bitCast(v << sh)) >> sh;
        } else 0,
        .raw = @splat(0),
    };
    @memcpy(insn.raw[0..len], raw[0..len]);
    return true;
}

fn eqlInsn(a: d.Insn, b: d.Insn) bool {
    inline for (@typeInfo(d.Insn).@"struct".fields) |f| {
        if (!std.meta.eql(@field(a, f.name), @field(b, f.name))) return false;
    }
    return true;
}

/// The displacement bytes the decoder reads after ModR/M and SIB.
fn dispBytes(insn: d.Insn) u64 {
    if (!insn.has_modrm or insn.isReg()) return 0;
    if (insn.map == .of and insn.op >= 0x20 and insn.op <= 0x23) return 0;
    const m = insn.mod();
    const rm = insn.modrm & 7;
    if (insn.addr_size == 16) return if (m == 0 and rm == 6) 2 else if (m == 1) 1 else if (m == 2) 2 else 0;
    const base5 = if (rm == 4) (insn.sib & 7) == 5 else rm == 5;
    return if (m == 0 and base5) 4 else if (m == 1) 1 else if (m == 2) 4 else 0;
}

fn packedGeneric(insn: d.Insn, off: u16, raw_off: u16) Op {
    const o: Op = .{ .h = .generic, .sz = if (insn.is_compat) 1 else 0, .len = insn.len, .off = off, .imm = raw_off };
    if (raw_off >> raw_off_bits != 0 or insn.imm2 != 0) return o;
    const op_c = widthCode(insn.op_size) orelse return o;
    const ad_c = widthCode(insn.addr_size) orelse return o;
    const ds = dispBytes(insn);
    const lo: u64 = 1 | @as(u64, @intFromEnum(insn.map)) << 1 | @as(u64, insn.op) << 3 | @as(u64, insn.modrm) << 11 |
        @as(u64, insn.sib) << 19 | @as(u64, @intFromBool(insn.has_modrm)) << 27 | @as(u64, @intFromBool(insn.has_sib)) << 28 |
        @as(u64, @intFromBool(insn.has_rex)) << 29 | @as(u64, insn.rex & 0xf) << 30 | @as(u64, @intFromBool(insn.p_66)) << 34 |
        @as(u64, @intFromBool(insn.p_67)) << 35 | @as(u64, @intFromBool(insn.p_f2)) << 36 | @as(u64, @intFromBool(insn.p_f3)) << 37 |
        @as(u64, @intFromBool(insn.p_lock)) << 38 | @as(u64, insn.seg & 7) << 39 | @as(u64, op_c) << 42 | @as(u64, ad_c) << 44 |
        @as(u64, @intFromBool(insn.is_compat)) << 46 | @as(u64, sizeCode(ds) orelse return o) << 47;
    const vex: u64 = @as(u64, @intFromBool(insn.is_vex)) << 3 | @as(u64, insn.vex_l) << 4 |
        @as(u64, insn.vex_w) << 5 | @as(u64, insn.vex_pp) << 6 | @as(u64, insn.vex_vvvv) << 8 |
        @as(u64, @intFromBool(insn.vex_vvvv_all_ones)) << 12 | @as(u64, insn.vex_r) << 13 | @as(u64, insn.vex_x) << 14 |
        @as(u64, insn.vex_b) << 15;
    // The immediate is zero-extended: the smallest width that holds it
    // first, then wider ones (an immediate of 0 or 1 still has its bytes).
    const least: u64 = if (insn.imm == 0) 0 else if (insn.imm >> 8 == 0) 1 else if (insn.imm >> 16 == 0) 2 else if (insn.imm >> 32 == 0) 4 else 8;
    for ([_]u64{ 0, 1, 2, 4, 8 }) |is| {
        if (is < least) continue;
        if (is + ds >= insn.len) break;
        const hi = vex | sizeCode(is).?;
        var p = o;
        p.imm = raw_off | lo << raw_off_bits;
        p.d = @truncate(hi);
        p.e = @truncate(hi >> 8);
        p.aux = @truncate(hi >> 16);
        if (unpackGeneric(p, &insn.raw)) |u| if (eqlInsn(u, insn)) return p;
    }
    return o;
}

/// The BitKind of VEX 0F38 F2, F3, F5 or F7 (not MULX), or null.
fn bmiKind(insn: d.Insn, isa: u64) ?BitKind {
    const pp = insn.vex_pp;
    return switch (insn.op) {
        0xf2 => if (pp == 0 and hasFeat(isa, .bmi1)) .andn else null,
        0xf3 => if (pp == 0 and hasFeat(isa, .bmi1)) switch ((insn.modrm >> 3) & 7) {
            1 => .blsr,
            2 => .blsmsk,
            3 => .blsi,
            else => null,
        } else null,
        0xf5 => if (!hasFeat(isa, .bmi2)) null else switch (pp) {
            0 => .bzhi,
            2 => .pext,
            3 => .pdep,
            else => null,
        },
        0xf7 => switch (pp) {
            0 => if (hasFeat(isa, .bmi1)) .bextr else null,
            1 => if (hasFeat(isa, .bmi2)) .shlx else null,
            2 => if (hasFeat(isa, .bmi2)) .sarx else null,
            3 => if (hasFeat(isa, .bmi2)) .shrx else null,
        },
        else => null,
    };
}

/// A bit_m op (H.bit_m), or null for an operand alu_m cannot describe.
fn bitMem(insn: d.Insn, next_raw: u64, k: BitKind, dst: u8, s1: u8, sz: u8, count: u8, off: u16) ?Dec {
    const me = encodeMem(insn, next_raw, false) orelse return null;
    const disp: u64 = @as(u32, @truncate(@as(u64, @bitCast(insn.disp))));
    return .{ .op = .{
        .h = .bit_m,
        .d = dst,
        .e = me.e,
        .sz = sz,
        .len = insn.len,
        .aux = me.idx_seg,
        .off = off,
        .imm = disp | (@as(u64, @intFromEnum(k)) << 32) | (@as(u64, s1 & 15) << 40) | (@as(u64, count & 63) << 44),
    }, .ends = false };
}

/// Whether BitKind `k` reads register s1 (e bits 4-7 of bit_r).
pub fn bitHasS1(k: BitKind) bool {
    return switch (k) {
        .andn, .bzhi, .bextr, .shlx, .shrx, .sarx, .pdep, .pext, .mulx => true,
        else => false,
    };
}

/// The bit_r op bit_m `o` runs, its r/m source aside (register 0).
pub fn bitMemOp(o: Op) Op {
    const k: BitKind = @enumFromInt(@as(u8, @truncate(o.imm >> 32)));
    const s1: u8 = if (bitHasS1(k)) @truncate((o.imm >> 40) & 15) else 0;
    return .{ .h = .bit_r, .d = o.d, .e = s1 << 4, .sz = o.sz, .len = o.len, .aux = @intFromEnum(k), .off = o.off, .imm = (o.imm >> 44) & 63 };
}

pub fn decode(insn: d.Insn, pc: u64, off: u16, raw_off: u16, isa: u64) Dec {
    // 82 (an alias of 80) is #UD in 64-bit mode (alu.zig execGrp1).
    if (!d.validEncoding(insn) or (!insn.is_vex and insn.map == .one and insn.op == 0x82 and !insn.is_compat)) return .{
        .op = packedGeneric(insn, off, raw_off),
        .ends = true,
    };
    const next_raw = if (insn.is_compat) (pc +% insn.len) & 0xffff_ffff else (pc +% insn.len);
    if (atomicOp(insn, next_raw, off)) |dec| return dec;
    if (mmxDecode(insn, next_raw, off)) |dec| return dec;

    if (!insn.is_vex and insn.map == .one) {
        switch (insn.op) {
            0x90 => {
                if (insn.opReg() == 0) {
                    return .{ .op = .{ .h = .nop, .len = insn.len, .off = off }, .ends = false };
                }
            },
            0x40...0x4f => if (insn.is_compat) {
                return .{
                    .op = .{
                        .h = .inc_dec_r,
                        .d = @truncate(insn.op & 7),
                        .sz = insn.op_size,
                        .len = insn.len,
                        .aux = @intFromBool(insn.op >= 0x48),
                        .off = off,
                    },
                    .ends = false,
                };
            },
            0x50...0x57 => if (insn.op_size != 16) {
                return .{ .op = .{ .h = .push_r, .d = insn.opReg(), .sz = insn.op_size, .len = insn.len, .off = off }, .ends = false };
            },
            0x58...0x5f => if (insn.op_size != 16) {
                return .{ .op = .{ .h = .pop_r, .d = insn.opReg(), .sz = insn.op_size, .len = insn.len, .off = off }, .ends = false };
            },
            0x63 => if (!insn.is_compat and (insn.op_size == 32 or insn.op_size == 64)) {
                if (insn.isReg()) {
                    return .{
                        .op = .{
                            .h = if (insn.op_size == 64) .movsx_rr else .mov_rr,
                            .d = insn.regField(),
                            .e = insn.rmField(),
                            .sz = insn.op_size,
                            .len = insn.len,
                            .aux = 32,
                            .off = off,
                        },
                        .ends = false,
                    };
                } else if (insn.op_size == 64) {
                    if (encodeMem(insn, next_raw, false)) |me| {
                        return .{
                            .op = .{
                                .h = .load_s,
                                .d = insn.regField(),
                                .e = me.e,
                                .sz = 64,
                                .len = insn.len,
                                .aux = (2 << 6) | me.idx_seg,
                                .off = off,
                                .imm = me.disp,
                            },
                            .ends = false,
                        };
                    }
                }
            },
            0x69, 0x6b => if (insn.op_size == 32 or insn.op_size == 64) {
                const iv = if (insn.op == 0x6b) sextVal(insn.imm, 8) else sextVal(insn.imm, 32);
                if (!insn.isReg()) {
                    // IMUL r, m, imm: imul_m with the immediate (alu_mem's
                    // packing: raw disp32 and imm32, aux bit 7).
                    const me = encodeMem(insn, next_raw, false) orelse return .{ .op = packedGeneric(insn, off, raw_off), .ends = false };
                    return .{
                        .op = .{
                            .h = .imul_m,
                            .d = insn.regField(),
                            .e = me.e,
                            .sz = insn.op_size,
                            .len = insn.len,
                            .aux = me.idx_seg | 0x80,
                            .off = off,
                            .imm = @as(u64, @as(u32, @truncate(@as(u64, @bitCast(insn.disp))))) | (@as(u64, @as(u32, @truncate(iv))) << 32),
                        },
                        .ends = false,
                    };
                }
                return .{
                    .op = .{
                        .h = .imul_ri,
                        .d = insn.regField(),
                        .e = insn.rmField(),
                        .sz = insn.op_size,
                        .len = insn.len,
                        .off = off,
                        .imm = iv,
                    },
                    .ends = false,
                };
            },
            0x70...0x7f => {
                const rel = sextVal(insn.imm, 8);
                const tgt = if (insn.is_compat) (next_raw +% rel) & 0xffff_ffff else (next_raw +% rel);
                return .{
                    .op = .{ .h = .jcc_exit, .d = @truncate(insn.op & 0xf), .len = insn.len, .off = off, .imm = tgt },
                    .ends = true,
                    .target = tgt,
                };
            },
            0xe9, 0xeb => if (!insn.p_66 or !insn.is_compat) {
                const rel = if (insn.op == 0xeb) sextVal(insn.imm, 8) else sextVal(insn.imm, 32);
                const tgt = if (insn.is_compat) (next_raw +% rel) & 0xffff_ffff else (next_raw +% rel);
                return .{
                    .op = .{ .h = .jmp_f, .len = insn.len, .off = off, .imm = tgt },
                    .ends = true,
                    .target = tgt,
                };
            },
            0xe8 => if (!insn.p_66 or !insn.is_compat) {
                const rel = sextVal(insn.imm, 32);
                const tgt = if (insn.is_compat) (next_raw +% rel) & 0xffff_ffff else (next_raw +% rel);
                return .{
                    .op = .{ .h = .call_f, .sz = if (insn.is_compat) 32 else 64, .len = insn.len, .off = off, .imm = tgt },
                    .ends = true,
                    .target = tgt,
                };
            },
            0xc2, 0xc3 => if (!insn.p_66) {
                // PE32 stdcall uses the same near return, followed by
                // an unsigned stack adjustment after a successful pop.
                return .{
                    .op = .{
                        .h = .ret_op,
                        .sz = if (insn.is_compat) 32 else 64,
                        .len = insn.len,
                        .off = off,
                        .imm = if (insn.op == 0xc2) insn.imm & 0xffff else 0,
                    },
                    .ends = true,
                };
            },
            0x84, 0x85 => {
                const size: u8 = if (insn.op == 0x84) 8 else insn.op_size;
                if (insn.isReg()) return .{
                    .op = .{ .h = .test_rr, .d = if (size == 8) gpr8Code(insn.rmField(), insn.has_rex) else insn.rmField(), .e = if (size == 8) gpr8Code(insn.regField(), insn.has_rex) else insn.regField(), .sz = size, .len = insn.len, .off = off },
                    .ends = false,
                };
                if (encodeMem(insn, next_raw, false)) |me|
                    return aluMemEnc(insn, me, size, 4, if (size == 8) gpr8Code(insn.regField(), insn.has_rex) else insn.regField(), null, true, off);
            },
            0x88...0x8b => {
                const size: u8 = if (insn.op & 1 == 0) 8 else insn.op_size;
                const store = insn.op & 2 == 0;
                const reg: u8 = if (size == 8) gpr8Code(insn.regField(), insn.has_rex) else insn.regField();
                if (insn.isReg()) {
                    const rm: u8 = if (size == 8) gpr8Code(insn.rmField(), insn.has_rex) else insn.rmField();
                    return .{
                        .op = .{ .h = .mov_rr, .d = if (store) rm else reg, .e = if (store) reg else rm, .sz = size, .len = insn.len, .off = off },
                        .ends = false,
                    };
                } else if (encodeMem(insn, next_raw, false)) |me| {
                    const wbits: u8 = switch (size) {
                        8 => 0,
                        16 => 1,
                        32 => 2,
                        else => 3,
                    };
                    return .{
                        .op = .{
                            .h = if (store) .store_r else .load_u,
                            .d = reg,
                            .e = me.e,
                            .sz = size,
                            .len = insn.len,
                            .aux = (wbits << 6) | me.idx_seg,
                            .off = off,
                            .imm = me.disp,
                        },
                        .ends = false,
                    };
                }
            },
            // MOV AL/eAX/rAX <-> moffs: an absolute address of the address
            // size (alu.zig execMovMoffs), as MOV with a mod 0 disp32 and no
            // base (a 64-bit moffs too: the address is the whole field).
            0xa0...0xa3 => if (insn.addr_size != 16 and !insn.p_lock and
                (!insn.is_compat or insn.seg == 0 or insn.seg >= 4))
            {
                const size: u8 = if (insn.op & 1 == 0) 8 else insn.op_size;
                const seg: u8 = switch (insn.seg) {
                    5 => mem_fs,
                    6 => mem_gs,
                    else => 0,
                };
                const wbits: u8 = switch (size) {
                    8 => 0,
                    16 => 1,
                    32 => 2,
                    else => 3,
                };
                const addr32: u8 = @intFromBool(insn.addr_size == 32);
                return .{
                    .op = .{
                        .h = if (insn.op >= 0xa2) .store_r else .load_u,
                        .d = c.RAX,
                        .e = (addr32 << 7) | 16,
                        .sz = size,
                        .len = insn.len,
                        .aux = (wbits << 6) | seg | mem_no_index,
                        .off = off,
                        .imm = if (insn.addr_size == 32) insn.imm & 0xffff_ffff else insn.imm,
                    },
                    .ends = false,
                };
            },
            0x8d => if (!insn.isReg() and (insn.op_size == 32 or insn.op_size == 64)) {
                if (encodeMem(insn, next_raw, true)) |me| {
                    return .{
                        .op = .{
                            .h = .lea_m,
                            .d = insn.regField(),
                            .e = me.e,
                            .sz = insn.op_size,
                            .len = insn.len,
                            .aux = me.idx_seg,
                            .off = off,
                            .imm = me.disp,
                        },
                        .ends = false,
                    };
                }
            },
            0xa8, 0xa9 => {
                const size: u8 = if (insn.op == 0xa8) 8 else insn.op_size;
                return .{
                    .op = .{ .h = .test_ri, .d = c.RAX, .sz = size, .len = insn.len, .off = off, .imm = if (size == 64) sextVal(insn.imm, 32) else insn.imm },
                    .ends = false,
                };
            },
            0xb0...0xbf => {
                const size: u8 = if (insn.op < 0xb8) 8 else insn.op_size;
                return .{
                    .op = .{ .h = .mov_ri, .d = if (size == 8) gpr8Code(insn.opReg(), insn.has_rex) else insn.opReg(), .sz = size, .len = insn.len, .off = off, .imm = insn.imm },
                    .ends = false,
                };
            },
            0xc6, 0xc7 => if (((insn.modrm >> 3) & 7) == 0) {
                const size: u8 = if (insn.op == 0xc6) 8 else insn.op_size;
                if (insn.isReg()) return .{
                    .op = .{ .h = .mov_ri, .d = if (size == 8) gpr8Code(insn.rmField(), insn.has_rex) else insn.rmField(), .sz = size, .len = insn.len, .off = off, .imm = if (size == 64) sextVal(insn.imm, 32) else insn.imm },
                    .ends = false,
                };
                if (encodeMem(insn, next_raw, false)) |me| return .{
                    .op = .{ .h = .store_i, .e = me.e, .sz = size, .len = insn.len, .aux = me.idx_seg, .off = off, .imm = @as(u64, @as(u32, @truncate(@as(u64, @bitCast(insn.disp))))) | (@as(u64, @as(u32, @truncate(insn.imm))) << 32) },
                    .ends = false,
                };
            },
            0xc0, 0xc1, 0xd0, 0xd1, 0xd2, 0xd3 => if (insn.isReg()) {
                const size: u8 = if (insn.op & 1 == 0) 8 else insn.op_size;
                const dst = if (size == 8) gpr8Code(insn.rmField(), insn.has_rex) else @as(u8, insn.rmField());
                const sub: u3 = @truncate((insn.modrm >> 3) & 7);
                if (sub <= 1 or sub >= 4) {
                    // 0/1/2: SHL/SHR/SAR; 3/4: ROL/ROR. Rotates preserve
                    // SZAP, unlike shifts; both mask the count to 5/6 bits.
                    const kind: u8 = if (sub <= 1) 3 + @as(u8, sub) else if (sub == 5) 1 else if (sub == 7) 2 else 0;
                    if (insn.op == 0xd2 or insn.op == 0xd3) {
                        return .{
                            .op = .{ .h = .shift_rc, .d = dst, .sz = size, .len = insn.len, .aux = kind, .off = off },
                            .ends = false,
                        };
                    }
                    const raw_cnt: u8 = if (insn.op == 0xd0 or insn.op == 0xd1) 1 else @truncate(insn.imm);
                    const cnt = raw_cnt & (if (size == 64) @as(u8, 63) else @as(u8, 31));
                    if (cnt == 0) {
                        return .{ .op = if (size == 32)
                            .{ .h = .mov_rr, .d = insn.rmField(), .e = insn.rmField(), .sz = 32, .len = insn.len, .off = off }
                        else
                            .{ .h = .nop, .len = insn.len, .off = off }, .ends = false };
                    }
                    return .{
                        .op = .{ .h = .shift_ri, .d = dst, .sz = size, .len = insn.len, .aux = kind, .off = off, .imm = cnt },
                        .ends = false,
                    };
                }
            },
            0xf6, 0xf7 => {
                const sub: u3 = @truncate((insn.modrm >> 3) & 7);
                const size: u8 = if (insn.op == 0xf6) 8 else insn.op_size;
                if ((sub == 2 or sub == 3) and !insn.isReg()) {
                    if (encodeMem(insn, next_raw, false)) |me| return unaryMem(insn, me, size, sub, off);
                }
                if ((sub == 4 or sub == 5) and (size == 32 or size == 64)) {
                    const signed: u8 = @intFromBool(sub == 5);
                    if (insn.isReg()) return .{
                        .op = .{ .h = .mul_r, .d = signed, .e = insn.rmField(), .sz = size, .len = insn.len, .off = off },
                        .ends = false,
                    };
                    if (encodeMem(insn, next_raw, false)) |me| return .{
                        .op = .{ .h = .mul_m, .d = signed, .e = me.e, .sz = size, .len = insn.len, .aux = me.idx_seg, .off = off, .imm = me.disp },
                        .ends = false,
                    };
                }
                if (sub <= 1) {
                    if (insn.isReg()) return .{
                        .op = .{ .h = .test_ri, .d = if (size == 8) gpr8Code(insn.rmField(), insn.has_rex) else insn.rmField(), .sz = size, .len = insn.len, .off = off, .imm = if (size == 64) sextVal(insn.imm, 32) else insn.imm },
                        .ends = false,
                    };
                    if (encodeMem(insn, next_raw, false)) |me|
                        return aluMemEnc(insn, me, size, 4, 0, insn.imm, true, off);
                } else if (insn.isReg() and (sub == 2 or sub == 3)) {
                    return .{
                        .op = .{ .h = .neg_not_r, .d = if (size == 8) gpr8Code(insn.rmField(), insn.has_rex) else insn.rmField(), .sz = size, .len = insn.len, .aux = @intFromBool(sub == 3), .off = off },
                        .ends = false,
                    };
                }
            },
            0xfe => if ((insn.modrm >> 3) & 7 <= 1) {
                if (insn.isReg()) return .{
                    .op = .{ .h = .inc_dec_r, .d = gpr8Code(insn.rmField(), insn.has_rex), .sz = 8, .len = insn.len, .aux = (insn.modrm >> 3) & 7, .off = off },
                    .ends = false,
                };
                if (encodeMem(insn, next_raw, false)) |me| return unaryMem(insn, me, 8, (insn.modrm >> 3) & 7, off);
            },
            0xff => if (insn.isReg()) {
                const sub: u3 = @truncate((insn.modrm >> 3) & 7);
                if (sub <= 1) {
                    return .{
                        .op = .{ .h = .inc_dec_r, .d = insn.rmField(), .sz = insn.op_size, .len = insn.len, .aux = sub, .off = off },
                        .ends = false,
                    };
                } else if (sub == 2 and (!insn.p_66 or !insn.is_compat)) {
                    return .{
                        .op = .{ .h = .call_r, .d = insn.rmField(), .sz = if (insn.is_compat) 32 else 64, .len = insn.len, .off = off },
                        .ends = true,
                    };
                } else if (sub == 4 and (!insn.p_66 or !insn.is_compat)) {
                    return .{
                        .op = .{ .h = .jmp_r, .d = insn.rmField(), .sz = if (insn.is_compat) 32 else 64, .len = insn.len, .off = off },
                        .ends = true,
                    };
                }
            } else if ((insn.modrm >> 3) & 7 <= 1) {
                if (encodeMem(insn, next_raw, false)) |me| return unaryMem(insn, me, insn.op_size, (insn.modrm >> 3) & 7, off);
            } else if (!insn.p_66 or !insn.is_compat) {
                const sub: u3 = @truncate((insn.modrm >> 3) & 7);
                if (sub == 2 or sub == 4) {
                    if (encodeMem(insn, next_raw, false)) |me| return .{
                        .op = .{ .h = if (sub == 2) .call_m else .jmp_m, .e = me.e, .sz = if (insn.is_compat) 32 else 64, .len = insn.len, .aux = me.idx_seg, .off = off, .imm = me.disp },
                        .ends = true,
                    };
                }
                if (sub == 6 and !insn.p_66) {
                    if (encodeMem(insn, next_raw, false)) |me| return .{
                        .op = .{ .h = .push_m, .e = me.e, .sz = if (insn.is_compat) 32 else 64, .len = insn.len, .aux = me.idx_seg, .off = off, .imm = me.disp },
                        .ends = false,
                    };
                }
            },
            0x00,
            0x01,
            0x02,
            0x03,
            0x08,
            0x09,
            0x0a,
            0x0b,
            0x10,
            0x11,
            0x12,
            0x13,
            0x18,
            0x19,
            0x1a,
            0x1b,
            0x20,
            0x21,
            0x22,
            0x23,
            0x28,
            0x29,
            0x2a,
            0x2b,
            0x30,
            0x31,
            0x32,
            0x33,
            0x38,
            0x39,
            0x3a,
            0x3b,
            => if (!insn.p_lock) {
                const size: u8 = if (insn.op & 1 == 0) 8 else insn.op_size;
                const opk: u8 = @truncate((insn.op >> 3) & 7);
                const to_reg = (insn.op & 2) != 0;
                if (insn.isReg()) {
                    const dst_r = if (to_reg) insn.regField() else insn.rmField();
                    const src_r = if (to_reg) insn.rmField() else insn.regField();
                    return .{
                        .op = .{ .h = .alu_rr, .d = if (size == 8) gpr8Code(dst_r, insn.has_rex) else dst_r, .e = if (size == 8) gpr8Code(src_r, insn.has_rex) else src_r, .sz = size, .len = insn.len, .aux = opk, .off = off },
                        .ends = false,
                    };
                } else if (encodeMem(insn, next_raw, false)) |me| {
                    const reg = if (size == 8) gpr8Code(insn.regField(), insn.has_rex) else @as(u8, insn.regField());
                    if (!to_reg) return aluMemEnc(insn, me, size, opk, reg, null, false, off);
                    return .{
                        .op = .{ .h = .alu_m, .d = reg | (opk << 5), .e = me.e, .sz = size, .len = insn.len, .aux = me.idx_seg, .off = off, .imm = me.disp },
                        .ends = false,
                    };
                }
            },
            0x04, 0x05, 0x0c, 0x0d, 0x14, 0x15, 0x1c, 0x1d, 0x24, 0x25, 0x2c, 0x2d, 0x34, 0x35, 0x3c, 0x3d => {
                const size: u8 = if (insn.op & 1 == 0) 8 else insn.op_size;
                const opk: u8 = @truncate((insn.op >> 3) & 7);
                return .{
                    .op = .{ .h = .alu_ri, .d = c.RAX, .sz = size, .len = insn.len, .aux = opk, .off = off, .imm = if (size == 64) sextVal(insn.imm, 32) else insn.imm },
                    .ends = false,
                };
            },
            0x80, 0x81, 0x82, 0x83 => {
                const size: u8 = if (insn.op == 0x80 or insn.op == 0x82) 8 else insn.op_size;
                const opk: u8 = @truncate((insn.modrm >> 3) & 7);
                const iv: u64 = if (insn.op == 0x83) sextVal(insn.imm, 8) else sextVal(insn.imm, 32);
                if (insn.isReg()) return .{
                    .op = .{ .h = .alu_ri, .d = if (size == 8) gpr8Code(insn.rmField(), insn.has_rex) else insn.rmField(), .sz = size, .len = insn.len, .aux = opk, .off = off, .imm = iv },
                    .ends = false,
                };
                if (encodeMem(insn, next_raw, false)) |me|
                    return aluMemEnc(insn, me, size, opk, 0, iv, false, off);
            },
            else => {},
        }
    } else if (!insn.is_vex and insn.map == .of) {
        const pp: u2 = if (insn.p_f2) 3 else if (insn.p_f3) 2 else if (insn.p_66) 1 else 0;
        switch (insn.op) {
            0x0d, 0x18, 0x1c...0x1f => {
                return .{ .op = .{ .h = .nop, .len = insn.len, .off = off }, .ends = false };
            },
            0x40...0x4f => if (insn.op_size == 32 or insn.op_size == 64) {
                if (insn.isReg()) return .{
                    .op = .{ .h = .cmov_rr, .d = insn.regField(), .e = insn.rmField(), .sz = insn.op_size, .len = insn.len, .aux = @truncate(insn.op & 0xf), .off = off },
                    .ends = false,
                };
                if (encodeMem(insn, next_raw, false)) |me| return .{
                    .op = .{ .h = .cmov_m, .d = insn.regField() | (@as(u8, @truncate(insn.op & 0xf)) << 4), .e = me.e, .sz = insn.op_size, .len = insn.len, .aux = me.idx_seg, .off = off, .imm = me.disp },
                    .ends = false,
                };
            },
            0x80...0x8f => if (!insn.p_66 or !insn.is_compat) {
                const rel = sextVal(insn.imm, 32);
                const tgt = if (insn.is_compat) (next_raw +% rel) & 0xffff_ffff else (next_raw +% rel);
                return .{
                    .op = .{ .h = .jcc_exit, .d = @truncate(insn.op & 0xf), .len = insn.len, .off = off, .imm = tgt },
                    .ends = true,
                    .target = tgt,
                };
            },
            0x90...0x9f => {
                if (insn.isReg()) return .{
                    .op = .{ .h = .setcc_r, .d = gpr8Code(insn.rmField(), insn.has_rex), .len = insn.len, .aux = @truncate(insn.op & 0xf), .off = off },
                    .ends = false,
                };
                if (encodeMem(insn, next_raw, false)) |me| return .{
                    .op = .{ .h = .setcc_m, .d = @truncate(insn.op & 0xf), .e = me.e, .sz = 8, .len = insn.len, .aux = me.idx_seg, .off = off, .imm = me.disp },
                    .ends = false,
                };
            },
            0xa4, 0xa5, 0xac, 0xad => if (insn.isReg() and (insn.op_size == 32 or insn.op_size == 64)) {
                const cl = insn.op & 1 != 0;
                const cnt: u64 = if (cl) 0 else insn.imm & (if (insn.op_size == 64) @as(u64, 63) else 31);
                if (cl or cnt != 0) return .{
                    .op = .{ .h = .shd_r, .d = insn.rmField(), .e = insn.regField(), .sz = insn.op_size, .len = insn.len, .aux = @as(u8, @intFromBool(insn.op >= 0xac)) | (@as(u8, @intFromBool(cl)) << 1), .off = off, .imm = cnt },
                    .ends = false,
                };
            },
            0xaf => if (insn.op_size == 32 or insn.op_size == 64) {
                if (insn.isReg()) return .{
                    .op = .{ .h = .imul_rr, .d = insn.regField(), .e = insn.rmField(), .sz = insn.op_size, .len = insn.len, .off = off },
                    .ends = false,
                };
                if (encodeMem(insn, next_raw, false)) |me| return .{
                    .op = .{ .h = .imul_m, .d = insn.regField(), .e = me.e, .sz = insn.op_size, .len = insn.len, .aux = me.idx_seg, .off = off, .imm = me.disp },
                    .ends = false,
                };
            },
            0xb6, 0xb7 => if (insn.op_size == 32 or insn.op_size == 64) {
                const src_bits: u8 = if (insn.op == 0xb6) 8 else 16;
                if (insn.isReg()) {
                    const e_reg = if (src_bits == 8) gpr8Code(insn.rmField(), insn.has_rex) else insn.rmField();
                    return .{
                        .op = .{ .h = .movzx_rr, .d = insn.regField(), .e = e_reg, .sz = insn.op_size, .len = insn.len, .aux = src_bits, .off = off },
                        .ends = false,
                    };
                } else if (encodeMem(insn, next_raw, false)) |me| {
                    const wbits: u8 = if (src_bits == 8) 0 else 1;
                    return .{
                        .op = .{ .h = .load_u, .d = insn.regField(), .e = me.e, .sz = insn.op_size, .len = insn.len, .aux = (wbits << 6) | me.idx_seg, .off = off, .imm = me.disp },
                        .ends = false,
                    };
                }
            },
            0xbe, 0xbf => if (insn.op_size == 32 or insn.op_size == 64) {
                const src_bits: u8 = if (insn.op == 0xbe) 8 else 16;
                if (insn.isReg()) {
                    const e_reg = if (src_bits == 8) gpr8Code(insn.rmField(), insn.has_rex) else insn.rmField();
                    return .{
                        .op = .{ .h = .movsx_rr, .d = insn.regField(), .e = e_reg, .sz = insn.op_size, .len = insn.len, .aux = src_bits, .off = off },
                        .ends = false,
                    };
                } else if (encodeMem(insn, next_raw, false)) |me| {
                    const wbits: u8 = if (src_bits == 8) 0 else 1;
                    return .{
                        .op = .{ .h = .load_s, .d = insn.regField(), .e = me.e, .sz = insn.op_size, .len = insn.len, .aux = (wbits << 6) | me.idx_seg, .off = off, .imm = me.disp },
                        .ends = false,
                    };
                }
            },
            0xb8 => if (insn.p_f3 and (insn.op_size == 32 or insn.op_size == 64) and hasFeat(isa, .popcnt)) {
                if (!insn.isReg()) {
                    if (bitMem(insn, next_raw, .popcnt, insn.regField(), 0, insn.op_size, 0, off)) |x| return x;
                } else return .{
                    .op = .{ .h = .bit_r, .d = insn.regField(), .e = insn.rmField(), .sz = insn.op_size, .len = insn.len, .aux = @intFromEnum(BitKind.popcnt), .off = off },
                    .ends = false,
                };
            },
            0xbc, 0xbd => if (insn.p_f3) {
                const bk: BitKind = if (insn.op == 0xbc) .tzcnt else .lzcnt;
                if ((insn.op_size == 32 or insn.op_size == 64) and hasFeat(isa, if (insn.op == 0xbc) .bmi1 else .lzcnt)) {
                    if (!insn.isReg()) {
                        if (bitMem(insn, next_raw, bk, insn.regField(), 0, insn.op_size, 0, off)) |x| return x;
                    } else return .{
                        .op = .{ .h = .bit_r, .d = insn.regField(), .e = insn.rmField(), .sz = insn.op_size, .len = insn.len, .aux = @intFromEnum(bk), .off = off },
                        .ends = false,
                    };
                }
            } else if (insn.op_size == 32 or insn.op_size == 64) {
                const d_rev: u8 = insn.regField() | (@as(u8, @intFromBool(insn.op == 0xbd)) << 4);
                if (insn.isReg()) return .{
                    .op = .{ .h = .bscan_r, .d = d_rev, .e = insn.rmField(), .sz = insn.op_size, .len = insn.len, .off = off },
                    .ends = false,
                };
                if (encodeMem(insn, next_raw, false)) |me| return .{
                    .op = .{ .h = .bscan_m, .d = d_rev, .e = me.e, .sz = insn.op_size, .len = insn.len, .aux = me.idx_seg, .off = off, .imm = me.disp },
                    .ends = false,
                };
            },
            0xc8...0xcf => if (insn.op_size == 32 or insn.op_size == 64) {
                return .{
                    .op = .{ .h = .bit_r, .d = insn.opReg(), .e = insn.opReg(), .sz = insn.op_size, .len = insn.len, .aux = @intFromEnum(BitKind.bswap), .off = off },
                    .ends = false,
                };
            },
            0x10, 0x11, 0x28, 0x29, 0x6f, 0x7f => {
                const is_store = insn.op == 0x11 or insn.op == 0x29 or insn.op == 0x7f;
                const aligned = insn.op == 0x28 or insn.op == 0x29 or ((insn.op == 0x6f or insn.op == 0x7f) and pp == 1);
                const valid_pp = if (insn.op == 0x6f or insn.op == 0x7f) (pp == 1 or pp == 2) else (pp <= 1);
                if (insn.op <= 0x11 and pp >= 2) {
                    // movss / movsd: a register form merges lane 0; a load zeroes the rest of the xmm register.
                    const f64b: u8 = @intFromBool(pp == 3);
                    if (insn.isReg()) {
                        const d_reg = if (is_store) insn.rmField() else insn.regField();
                        const s_reg = if (is_store) insn.regField() else insn.rmField();
                        return vecOpEnc(d_reg, d_reg, s_reg, false, 0, .fp_s, 8 | (f64b << 2), insn.len, off);
                    } else if (encodeMem(insn, next_raw, false)) |me| {
                        return .{
                            .op = .{
                                .h = if (is_store) .store_v else .load_v,
                                .d = insn.regField(),
                                .e = me.e,
                                .sz = if (f64b != 0) 8 else 4,
                                .len = insn.len,
                                .aux = me.idx_seg,
                                .off = off,
                                .imm = me.disp,
                            },
                            .ends = false,
                        };
                    }
                } else if (valid_pp) {
                    if (insn.isReg()) {
                        const d_reg = if (is_store) insn.rmField() else insn.regField();
                        const s_reg = if (is_store) insn.regField() else insn.rmField();
                        return vecOpEnc(d_reg, d_reg, s_reg, false, 0, .vmov, 0, insn.len, off);
                    } else if (encodeMem(insn, next_raw, false)) |me| {
                        return .{
                            .op = .{
                                .h = if (is_store) .store_v else .load_v,
                                .d = insn.regField(),
                                .e = me.e,
                                .sz = 16,
                                .len = insn.len,
                                .aux = (@as(u8, @intFromBool(aligned)) << 7) | me.idx_seg,
                                .off = off,
                                .imm = me.disp,
                            },
                            .ends = false,
                        };
                    }
                }
            },
            0x58, 0x59, 0x5c, 0x5e => if (pp >= 2) {
                if (insn.isReg()) {
                    return fpScalarEnc(insn.regField(), insn.regField(), insn.rmField(), false, insn.op, pp, insn.len, off);
                } else if (encodeMem(insn, next_raw, false)) |me| {
                    // addss xmm, m32 and the like: a scalar load_v with sz bit 6 set, the operation in aux bits 6-7
                    return .{
                        .op = .{
                            .h = .load_v,
                            .d = insn.regField(),
                            .e = me.e,
                            .sz = 0x40 | @as(u8, if (pp == 3) 8 else 4),
                            .len = insn.len,
                            .aux = (@as(u8, @truncate(fpScalarKind(insn.op))) << 6) | me.idx_seg,
                            .off = off,
                            .imm = me.disp,
                        },
                        .ends = false,
                    };
                }
            },
            0x54, 0x55, 0x56, 0x57, 0xdb, 0xdf, 0xeb, 0xef => if (insn.isReg()) {
                if (insn.op >= 0xdb and pp != 1) {} else {
                    const vk: VecKind = switch (insn.op) {
                        0x54, 0xdb => .vand,
                        0x55, 0xdf => .vandn,
                        0x56, 0xeb => .vor,
                        else => .vxor,
                    };
                    return vecOpEnc(insn.regField(), insn.regField(), insn.rmField(), false, 0, vk, 0, insn.len, off);
                }
            },
            0xd7 => if (pp == 1 and insn.isReg()) {
                return vecOpEnc(insn.regField(), 0, insn.rmField(), false, 0, .pmovmskb, 0, insn.len, off);
            },
            0x6e => if (pp == 1) {
                if (insn.isReg()) return vecOpEnc(insn.regField(), 0, insn.rmField(), false, 0, .mov_g2x, if (insn.rexW()) 64 else 32, insn.len, off);
                if (vecMoveMemEnc(insn, next_raw, if (insn.rexW()) 8 else 4, false, off)) |op| return op;
            },
            0x7e => if (pp == 1 or pp == 2) {
                if (insn.isReg()) {
                    if (pp == 2) return vecOpEnc(insn.regField(), 0, insn.rmField(), false, 0, .movq, 0, insn.len, off);
                    return vecOpEnc(insn.rmField(), 0, insn.regField(), false, 0, .mov_x2g, if (insn.rexW()) 64 else 32, insn.len, off);
                }
                if (vecMoveMemEnc(insn, next_raw, if (pp == 2 or insn.rexW()) 8 else 4, pp == 1, off)) |op| return op;
            },
            0xd6 => if (pp == 1) {
                if (insn.isReg()) return vecOpEnc(insn.rmField(), 0, insn.regField(), false, 0, .movq, 0, insn.len, off);
                if (vecMoveMemEnc(insn, next_raw, 8, true, off)) |op| return op;
            },
            0x60...0x62, 0x68...0x6a, 0x6c, 0x6d => if (pp == 1 and insn.isReg()) {
                return vecOpEnc(insn.regField(), insn.regField(), insn.rmField(), false, 0, .unpack, unpackControl(insn.op), insn.len, off);
            },
            0xf4, 0xf5 => if (pp == 1 and insn.isReg()) {
                return vecOpEnc(insn.regField(), insn.regField(), insn.rmField(), false, 0, .pmul_wide, insn.op & 1, insn.len, off);
            },
            0x70 => if (pp != 0 and insn.isReg()) {
                const kind: VecKind = if (pp == 1) .pshufd else .pshufw;
                const control = (insn.imm & 0xff) | (@as(u64, @intFromBool(pp == 2)) << 8);
                return vecOpEnc(insn.regField(), 0, insn.rmField(), false, 0, kind, control, insn.len, off);
            },
            0x71, 0x72, 0x73 => if (pp == 1 and insn.isReg()) {
                const sub: u3 = @truncate((insn.modrm >> 3) & 7);
                const vk: ?VecKind = if (insn.op == 0x71) switch (sub) {
                    2 => .psrlw_i,
                    4 => .psraw_i,
                    6 => .psllw_i,
                    else => null,
                } else if (insn.op == 0x72) switch (sub) {
                    2 => .psrld_i,
                    4 => .psrad_i,
                    6 => .pslld_i,
                    else => null,
                } else switch (sub) {
                    2 => .psrlq_i,
                    6 => .psllq_i,
                    else => null,
                };
                if (vk) |k| return vecOpEnc(insn.rmField(), insn.rmField(), insn.rmField(), false, 0, k, insn.imm & 0xff, insn.len, off);
            },
            0x64...0x66, 0x74...0x76, 0xd4, 0xd8...0xda, 0xdc...0xde, 0xe8...0xea, 0xec...0xee, 0xf8...0xfe => if (pp == 1 and insn.isReg()) {
                const vk: ?VecKind = switch (insn.op) {
                    0xdc, 0xec, 0xfc => .paddb,
                    0xdd, 0xed, 0xfd => .paddw,
                    0xfe => .paddd,
                    0xd4 => .paddq,
                    0xd8, 0xe8, 0xf8 => .psubb,
                    0xd9, 0xe9, 0xf9 => .psubw,
                    0xfa => .psubd,
                    0xfb => .psubq,
                    0x74 => .pcmpeqb,
                    0x75 => .pcmpeqw,
                    0x76 => .pcmpeqd,
                    0x64 => .pcmpgtb,
                    0x65 => .pcmpgtw,
                    0x66 => .pcmpgtd,
                    0xda => .pminub,
                    0xde => .pmaxub,
                    0xea => .pminsw,
                    0xee => .pmaxsw,
                    else => null,
                };
                if (vk) |k| return vecOpEnc(insn.regField(), insn.regField(), insn.rmField(), false, 0, k, packedSaturation(insn.op), insn.len, off);
            },
            else => {},
        }
    } else if (!insn.is_vex and insn.map == .of38) {
        if (insn.p_66 and insn.isReg()) {
            const dst = insn.regField();
            const rm = insn.rmField();
            switch (insn.op) {
                0x00 => if (hasFeat(isa, .ssse3)) return vecOpEnc(dst, dst, rm, false, 0, .pshufb, 0, insn.len, off),
                0x29 => if (hasFeat(isa, .sse4_1)) return vecOpEnc(dst, dst, rm, false, 0, .pcmpeqq, 0, insn.len, off),
                0x37 => if (hasFeat(isa, .sse4_2)) return vecOpEnc(dst, dst, rm, false, 0, .pcmpgtq, 0, insn.len, off),
                0x38 => if (hasFeat(isa, .sse4_1)) return vecOpEnc(dst, dst, rm, false, 0, .pminsb, 0, insn.len, off),
                0x39 => if (hasFeat(isa, .sse4_1)) return vecOpEnc(dst, dst, rm, false, 0, .pminsd, 0, insn.len, off),
                0x3b => if (hasFeat(isa, .sse4_1)) return vecOpEnc(dst, dst, rm, false, 0, .pminud, 0, insn.len, off),
                0x3c => if (hasFeat(isa, .sse4_1)) return vecOpEnc(dst, dst, rm, false, 0, .pmaxsb, 0, insn.len, off),
                0x3d => if (hasFeat(isa, .sse4_1)) return vecOpEnc(dst, dst, rm, false, 0, .pmaxsd, 0, insn.len, off),
                0x3f => if (hasFeat(isa, .sse4_1)) return vecOpEnc(dst, dst, rm, false, 0, .pmaxud, 0, insn.len, off),
                0x40 => if (hasFeat(isa, .sse4_1)) return vecOpEnc(dst, dst, rm, false, 0, .pmulld, 0, insn.len, off),
                0xdb => if (hasFeat(isa, .aes)) return vecOpEnc(dst, dst, rm, false, 0, .aesimc, 0, insn.len, off),
                0xdc => if (hasFeat(isa, .aes)) return vecOpEnc(dst, dst, rm, false, 0, .aesenc, 0, insn.len, off),
                0xdd => if (hasFeat(isa, .aes)) return vecOpEnc(dst, dst, rm, false, 0, .aesenclast, 0, insn.len, off),
                0xde => if (hasFeat(isa, .aes)) return vecOpEnc(dst, dst, rm, false, 0, .aesdec, 0, insn.len, off),
                0xdf => if (hasFeat(isa, .aes)) return vecOpEnc(dst, dst, rm, false, 0, .aesdeclast, 0, insn.len, off),
                else => {},
            }
        } else if (!insn.p_66 and !insn.p_f2 and !insn.p_f3 and insn.isReg() and hasFeat(isa, .sha)) {
            const dst = insn.regField();
            const rm = insn.rmField();
            switch (insn.op) {
                0xcb => return vecOpEnc(dst, dst, rm, false, 0, .sha256rnds2, 0, insn.len, off),
                0xcc => return vecOpEnc(dst, dst, rm, false, 0, .sha256msg1, 0, insn.len, off),
                0xcd => return vecOpEnc(dst, dst, rm, false, 0, .sha256msg2, 0, insn.len, off),
                else => {},
            }
        }
    } else if (!insn.is_vex and insn.map == .of3a and insn.op == 0x0f) {
        if (insn.p_66 and !insn.p_f2 and !insn.p_f3 and insn.isReg() and hasFeat(isa, .ssse3)) {
            return vecOpEnc(insn.regField(), insn.regField(), insn.rmField(), false, 0, .palignr, insn.imm & 0xff, insn.len, off);
        }
    } else if (insn.is_vex) {
        if (insn.map == .of38 and insn.op == 0xf6 and insn.vex_pp == 3 and !insn.isReg() and hasFeat(isa, .bmi2)) {
            if (encodeMem(insn, next_raw, false)) |me| return .{
                .op = .{ .h = .mulx_m, .d = insn.regField() | (@as(u8, insn.vex_vvvv) << 4), .e = me.e, .sz = if (insn.rexW()) 64 else 32, .len = insn.len, .aux = me.idx_seg, .off = off, .imm = me.disp },
                .ends = false,
            };
        }
        if (insn.map == .of38 and !insn.isReg()) {
            const sz: u8 = if (insn.rexW()) 64 else 32;
            if (bmiKind(insn, isa)) |k| {
                if (bitMem(insn, next_raw, k, if (k == .blsi or k == .blsmsk or k == .blsr) insn.vex_vvvv else insn.regField(), insn.vex_vvvv, sz, 0, off)) |x| return x;
            }
        } else if (insn.map == .of3a and insn.op == 0xf0 and insn.vex_pp == 3 and !insn.isReg() and hasFeat(isa, .bmi2)) {
            const sz: u8 = if (insn.rexW()) 64 else 32;
            if (bitMem(insn, next_raw, .rorx, insn.regField(), 0, sz, @truncate(insn.imm & (sz - 1)), off)) |x| return x;
        }
        if (insn.map == .of38 and insn.isReg()) {
            const sz: u8 = if (insn.rexW()) 64 else 32;
            switch (insn.op) {
                0xf5, 0xf7 => if (bmiKind(insn, isa)) |k| switch (k) {
                    .bextr, .pdep, .pext => return .{ .op = .{ .h = .bit_r, .d = insn.regField(), .e = (@as(u8, insn.vex_vvvv) << 4) | insn.rmField(), .sz = sz, .len = insn.len, .aux = @intFromEnum(k), .off = off }, .ends = false },
                    else => {},
                },
                else => {},
            }
            switch (insn.op) {
                0xf2 => if (insn.vex_pp == 0 and hasFeat(isa, .bmi1)) {
                    return .{ .op = .{ .h = .bit_r, .d = insn.regField(), .e = (@as(u8, insn.vex_vvvv) << 4) | insn.rmField(), .sz = sz, .len = insn.len, .aux = @intFromEnum(BitKind.andn), .off = off }, .ends = false };
                },
                0xf3 => if (insn.vex_pp == 0 and hasFeat(isa, .bmi1)) {
                    const sub: u3 = @truncate((insn.modrm >> 3) & 7);
                    const bk: ?BitKind = switch (sub) {
                        1 => .blsr,
                        2 => .blsmsk,
                        3 => .blsi,
                        else => null,
                    };
                    if (bk) |k| {
                        return .{ .op = .{ .h = .bit_r, .d = insn.vex_vvvv, .e = insn.rmField(), .sz = sz, .len = insn.len, .aux = @intFromEnum(k), .off = off }, .ends = false };
                    }
                },
                0xf6 => if (insn.vex_pp == 3 and hasFeat(isa, .bmi2)) {
                    return .{ .op = .{ .h = .bit_r, .d = insn.regField(), .e = (@as(u8, insn.vex_vvvv) << 4) | insn.rmField(), .sz = sz, .len = insn.len, .aux = @intFromEnum(BitKind.mulx), .off = off }, .ends = false };
                },
                0xf5 => if (insn.vex_pp == 0 and hasFeat(isa, .bmi2)) {
                    return .{ .op = .{ .h = .bit_r, .d = insn.regField(), .e = (@as(u8, insn.vex_vvvv) << 4) | insn.rmField(), .sz = sz, .len = insn.len, .aux = @intFromEnum(BitKind.bzhi), .off = off }, .ends = false };
                },
                0xf7 => if (insn.vex_pp >= 1 and insn.vex_pp <= 3 and hasFeat(isa, .bmi2)) {
                    const bk: BitKind = switch (insn.vex_pp) {
                        1 => .shlx,
                        2 => .sarx,
                        else => .shrx,
                    };
                    return .{ .op = .{ .h = .bit_r, .d = insn.regField(), .e = (@as(u8, insn.vex_vvvv) << 4) | insn.rmField(), .sz = sz, .len = insn.len, .aux = @intFromEnum(bk), .off = off }, .ends = false };
                },
                else => {},
            }
        } else if (insn.map == .of3a and insn.op == 0xf0 and insn.vex_pp == 3 and insn.isReg() and hasFeat(isa, .bmi2)) {
            const sz: u8 = if (insn.rexW()) 64 else 32;
            return .{ .op = .{ .h = .bit_r, .d = insn.regField(), .e = insn.rmField(), .sz = sz, .len = insn.len, .aux = @intFromEnum(BitKind.rorx), .off = off, .imm = insn.imm & (sz - 1) }, .ends = false };
        }
        if (hasFeat(isa, .avx)) {
            const is_256 = insn.vex_l == 1;
            const allow_256_int = !is_256 or hasFeat(isa, .avx2);
            const pp = insn.vex_pp;
            if (insn.map == .of) {
                switch (insn.op) {
                    0x77 => {
                        return vecOpEnc(0, 0, 0, true, insn.vex_l, .vzero, insn.vex_l, insn.len, off);
                    },
                    0x10, 0x11, 0x28, 0x29, 0x6f, 0x7f => {
                        const is_store = insn.op == 0x11 or insn.op == 0x29 or insn.op == 0x7f;
                        const aligned = insn.op == 0x28 or insn.op == 0x29 or ((insn.op == 0x6f or insn.op == 0x7f) and pp == 1);
                        const valid_pp = if (insn.op == 0x6f or insn.op == 0x7f) (pp == 1 or pp == 2) else (pp <= 1);
                        if (insn.op <= 0x11 and pp >= 2) {
                            // vmovss / vmovsd: register forms take the upper lanes from vvvv; a load zeroes to bit 255.
                            const f64b: u8 = @intFromBool(pp == 3);
                            if (insn.isReg()) {
                                const d_reg = if (is_store) insn.rmField() else insn.regField();
                                const s_reg = if (is_store) insn.regField() else insn.rmField();
                                return vecOpEnc(d_reg, insn.vex_vvvv, s_reg, true, 0, .fp_s, 8 | (f64b << 2), insn.len, off);
                            } else if (insn.vex_vvvv == 0) {
                                if (encodeMem(insn, next_raw, false)) |me| {
                                    return .{
                                        .op = .{
                                            .h = if (is_store) .store_v else .load_v,
                                            .d = insn.regField(),
                                            .e = me.e,
                                            .sz = (@as(u8, 1) << 7) | (if (f64b != 0) @as(u8, 8) else 4),
                                            .len = insn.len,
                                            .aux = me.idx_seg,
                                            .off = off,
                                            .imm = me.disp,
                                        },
                                        .ends = false,
                                    };
                                }
                            }
                        } else if (valid_pp) {
                            if (insn.isReg()) {
                                const d_reg = if (is_store) insn.rmField() else insn.regField();
                                const s_reg = if (is_store) insn.regField() else insn.rmField();
                                return vecOpEnc(d_reg, d_reg, s_reg, true, insn.vex_l, .vmov, 0, insn.len, off);
                            } else if (encodeMem(insn, next_raw, false)) |me| {
                                return .{
                                    .op = .{
                                        .h = if (is_store) .store_v else .load_v,
                                        .d = insn.regField(),
                                        .e = me.e,
                                        .sz = (@as(u8, 1) << 7) | (if (is_256) @as(u8, 32) else @as(u8, 16)),
                                        .len = insn.len,
                                        .aux = (@as(u8, @intFromBool(aligned)) << 7) | me.idx_seg,
                                        .off = off,
                                        .imm = me.disp,
                                    },
                                    .ends = false,
                                };
                            }
                        }
                    },
                    0x58, 0x59, 0x5c, 0x5e => if (pp >= 2 and insn.isReg()) {
                        return fpScalarEnc(insn.regField(), insn.vex_vvvv, insn.rmField(), true, insn.op, pp, insn.len, off);
                    },
                    0x54, 0x55, 0x56, 0x57, 0xdb, 0xdf, 0xeb, 0xef => if (insn.isReg()) {
                        const is_int = insn.op >= 0xdb;
                        if (!(is_int and pp != 1) and (!is_int or allow_256_int)) {
                            const vk: VecKind = switch (insn.op) {
                                0x54, 0xdb => .vand,
                                0x55, 0xdf => .vandn,
                                0x56, 0xeb => .vor,
                                else => .vxor,
                            };
                            return vecOpEnc(insn.regField(), insn.vex_vvvv, insn.rmField(), true, insn.vex_l, vk, 0, insn.len, off);
                        }
                    },
                    0xd7 => if (pp == 1 and insn.isReg() and allow_256_int) {
                        return vecOpEnc(insn.regField(), 0, insn.rmField(), true, insn.vex_l, .pmovmskb, 0, insn.len, off);
                    },
                    0x6e => if (pp == 1 and insn.vex_l == 0) {
                        if (insn.isReg()) return vecOpEnc(insn.regField(), 0, insn.rmField(), true, 0, .mov_g2x, if (insn.rexW()) 64 else 32, insn.len, off);
                        if (vecMoveMemEnc(insn, next_raw, if (insn.rexW()) 8 else 4, false, off)) |op| return op;
                    },
                    0x7e => if ((pp == 1 or pp == 2) and insn.vex_l == 0) {
                        if (insn.isReg()) {
                            if (pp == 2) return vecOpEnc(insn.regField(), 0, insn.rmField(), true, 0, .movq, 0, insn.len, off);
                            return vecOpEnc(insn.rmField(), 0, insn.regField(), true, 0, .mov_x2g, if (insn.rexW()) 64 else 32, insn.len, off);
                        }
                        if (vecMoveMemEnc(insn, next_raw, if (pp == 2 or insn.rexW()) 8 else 4, pp == 1, off)) |op| return op;
                    },
                    0xd6 => if (pp == 1 and insn.vex_l == 0) {
                        if (insn.isReg()) return vecOpEnc(insn.rmField(), 0, insn.regField(), true, 0, .movq, 0, insn.len, off);
                        if (vecMoveMemEnc(insn, next_raw, 8, true, off)) |op| return op;
                    },
                    0x60...0x62, 0x68...0x6a, 0x6c, 0x6d => if (pp == 1 and insn.isReg() and allow_256_int) {
                        return vecOpEnc(insn.regField(), insn.vex_vvvv, insn.rmField(), true, insn.vex_l, .unpack, unpackControl(insn.op), insn.len, off);
                    },
                    0xf4, 0xf5 => if (pp == 1 and insn.isReg() and allow_256_int) {
                        return vecOpEnc(insn.regField(), insn.vex_vvvv, insn.rmField(), true, insn.vex_l, .pmul_wide, insn.op & 1, insn.len, off);
                    },
                    0x70 => if (pp != 0 and insn.isReg() and allow_256_int) {
                        const kind: VecKind = if (pp == 1) .pshufd else .pshufw;
                        const control = (insn.imm & 0xff) | (@as(u64, @intFromBool(pp == 2)) << 8);
                        return vecOpEnc(insn.regField(), 0, insn.rmField(), true, insn.vex_l, kind, control, insn.len, off);
                    },
                    0x71, 0x72, 0x73 => if (pp == 1 and insn.isReg() and allow_256_int) {
                        const sub: u3 = @truncate((insn.modrm >> 3) & 7);
                        const vk: ?VecKind = if (insn.op == 0x71) switch (sub) {
                            2 => .psrlw_i,
                            4 => .psraw_i,
                            6 => .psllw_i,
                            else => null,
                        } else if (insn.op == 0x72) switch (sub) {
                            2 => .psrld_i,
                            4 => .psrad_i,
                            6 => .pslld_i,
                            else => null,
                        } else switch (sub) {
                            2 => .psrlq_i,
                            6 => .psllq_i,
                            else => null,
                        };
                        if (vk) |k| return vecOpEnc(insn.vex_vvvv, insn.rmField(), insn.rmField(), true, insn.vex_l, k, insn.imm & 0xff, insn.len, off);
                    },
                    0x64...0x66, 0x74...0x76, 0xd4, 0xd8...0xda, 0xdc...0xde, 0xe8...0xea, 0xec...0xee, 0xf8...0xfe => if (pp == 1 and insn.isReg() and allow_256_int) {
                        const vk: ?VecKind = switch (insn.op) {
                            0xdc, 0xec, 0xfc => .paddb,
                            0xdd, 0xed, 0xfd => .paddw,
                            0xfe => .paddd,
                            0xd4 => .paddq,
                            0xd8, 0xe8, 0xf8 => .psubb,
                            0xd9, 0xe9, 0xf9 => .psubw,
                            0xfa => .psubd,
                            0xfb => .psubq,
                            0x74 => .pcmpeqb,
                            0x75 => .pcmpeqw,
                            0x76 => .pcmpeqd,
                            0x64 => .pcmpgtb,
                            0x65 => .pcmpgtw,
                            0x66 => .pcmpgtd,
                            0xda => .pminub,
                            0xde => .pmaxub,
                            0xea => .pminsw,
                            0xee => .pmaxsw,
                            else => null,
                        };
                        if (vk) |k| return vecOpEnc(insn.regField(), insn.vex_vvvv, insn.rmField(), true, insn.vex_l, k, packedSaturation(insn.op), insn.len, off);
                    },
                    else => {},
                }
            } else if (insn.map == .of38 and insn.isReg() and pp == 1 and allow_256_int) {
                const dst = insn.regField();
                const rm = insn.rmField();
                switch (insn.op) {
                    0x00 => return vecOpEnc(dst, insn.vex_vvvv, rm, true, insn.vex_l, .pshufb, 0, insn.len, off),
                    0x18, 0x58 => return vecOpEnc(dst, 0, rm, true, insn.vex_l, .vpbroadcastd, 0, insn.len, off),
                    0x19, 0x59 => return vecOpEnc(dst, 0, rm, true, insn.vex_l, .vpbroadcastq, 0, insn.len, off),
                    0x78 => if (hasFeat(isa, .avx2)) return vecOpEnc(dst, 0, rm, true, insn.vex_l, .vpbroadcastb, 0, insn.len, off),
                    0x79 => if (hasFeat(isa, .avx2)) return vecOpEnc(dst, 0, rm, true, insn.vex_l, .vpbroadcastw, 0, insn.len, off),
                    0x29 => return vecOpEnc(dst, insn.vex_vvvv, rm, true, insn.vex_l, .pcmpeqq, 0, insn.len, off),
                    0x37 => return vecOpEnc(dst, insn.vex_vvvv, rm, true, insn.vex_l, .pcmpgtq, 0, insn.len, off),
                    0x38 => return vecOpEnc(dst, insn.vex_vvvv, rm, true, insn.vex_l, .pminsb, 0, insn.len, off),
                    0x39 => return vecOpEnc(dst, insn.vex_vvvv, rm, true, insn.vex_l, .pminsd, 0, insn.len, off),
                    0x3b => return vecOpEnc(dst, insn.vex_vvvv, rm, true, insn.vex_l, .pminud, 0, insn.len, off),
                    0x3c => return vecOpEnc(dst, insn.vex_vvvv, rm, true, insn.vex_l, .pmaxsb, 0, insn.len, off),
                    0x3d => return vecOpEnc(dst, insn.vex_vvvv, rm, true, insn.vex_l, .pmaxsd, 0, insn.len, off),
                    0x3f => return vecOpEnc(dst, insn.vex_vvvv, rm, true, insn.vex_l, .pmaxud, 0, insn.len, off),
                    0x40 => return vecOpEnc(dst, insn.vex_vvvv, rm, true, insn.vex_l, .pmulld, 0, insn.len, off),
                    0xdb => if (hasFeat(isa, .aes) and insn.vex_l == 0) return vecOpEnc(dst, 0, rm, true, 0, .aesimc, 0, insn.len, off),
                    0xdc => if (hasFeat(isa, .aes) and insn.vex_l == 0) return vecOpEnc(dst, insn.vex_vvvv, rm, true, 0, .aesenc, 0, insn.len, off),
                    0xdd => if (hasFeat(isa, .aes) and insn.vex_l == 0) return vecOpEnc(dst, insn.vex_vvvv, rm, true, 0, .aesenclast, 0, insn.len, off),
                    0xde => if (hasFeat(isa, .aes) and insn.vex_l == 0) return vecOpEnc(dst, insn.vex_vvvv, rm, true, 0, .aesdec, 0, insn.len, off),
                    0xdf => if (hasFeat(isa, .aes) and insn.vex_l == 0) return vecOpEnc(dst, insn.vex_vvvv, rm, true, 0, .aesdeclast, 0, insn.len, off),
                    else => {},
                }
            } else if (insn.map == .of3a and insn.op == 0x0f and pp == 1 and insn.isReg() and allow_256_int) {
                return vecOpEnc(insn.regField(), insn.vex_vvvv, insn.rmField(), true, insn.vex_l, .palignr, insn.imm & 0xff, insn.len, off);
            }
        }
    }

    if (intops.decode(insn, next_raw, off, isa)) |dec| return dec;
    if (vh.decode(insn, pc, off, isa)) |dec| return dec;
    if (vf.decode(insn, pc, off, isa)) |dec| return dec;
    if (vecXDecode(insn, isa, off)) |dec| return dec;
    if (fpXDecode(insn, isa, off)) |dec| return dec;
    if (fmaDecode(insn, pc, isa, off)) |dec| return dec;
    if (vecMemDecode(insn, pc, off, raw_off, isa)) |dec| return dec;
    const ends = isEndingInsn(insn);
    return .{
        .op = packedGeneric(insn, off, raw_off),
        .ends = ends,
    };
}

fn isEndingInsn(insn: d.Insn) bool {
    if (insn.is_vex) return false;
    return switch (insn.map) {
        .one => switch (insn.op) {
            0x70...0x7f, 0xc2, 0xc3, 0xca, 0xcb, 0xcc, 0xcd, 0xce, 0xcf, 0xe0...0xe3, 0xe8, 0xe9, 0xeb, 0xf4 => true,
            0xff => blk: {
                const sub = (insn.modrm >> 3) & 7;
                break :blk sub >= 2 and sub <= 5;
            },
            else => false,
        },
        .of => switch (insn.op) {
            0x05, 0x0b, 0x34, 0x80...0x8f, 0xb9, 0xff => true,
            else => false,
        },
        else => false,
    };
}

// ---- vector ops with a memory operand --------------------------------------
//
// An SSE/AVX instruction whose r/m operand is memory decodes as the vec_op of
// its register form (the same decode with that operand a register) when the
// kind reads that operand as s2 only (`vecMemKind`); s2 then comes from memory.
// vec_m packs:
//   d, sz            the vec_op's
//   e, aux bits 0-5  the memory operand, as alu_m's
//   aux bit 7        legacy SSE 16-byte operand: #GP unless 16-byte aligned
//   imm bits 0-31    the raw displacement (vecMemAddress resolves it, as
//                    immediateMemAddress)
//   imm bits 32-35   the vec_op's s1
//   imm bits 36-47   the vec_op's imm (and aux, its low byte)
//   imm bits 48-55   the operand's size in bytes: 1, 2, 4, 8 (broadcasts),
//                    16 or 32; 16 with L set loads both halves (VBROADCASTx128)
//   imm bit 56       not a vec_op: a vec_x, or with bit 57 a vec_f

pub fn vecMemKind(k: VecKind) bool {
    return switch (k) {
        .vand, .vandn, .vor, .vxor, .paddb, .paddw, .paddd, .paddq, .psubb, .psubw, .psubd, .psubq => true,
        .pcmpeqb, .pcmpeqw, .pcmpeqd, .pcmpeqq, .pcmpgtb, .pcmpgtw, .pcmpgtd, .pcmpgtq => true,
        .pminub, .pmaxub, .pminsb, .pmaxsb, .pminsw, .pmaxsw, .pminud, .pmaxud, .pminsd, .pmaxsd => true,
        .pmulld, .pmul_wide, .unpack, .pshufb, .pshufd, .pshufw, .palignr => true,
        .vpbroadcastb, .vpbroadcastw, .vpbroadcastd, .vpbroadcastq => true,
        .fp_s => true,
        .aesenc, .aesenclast, .aesdec, .aesdeclast, .aesimc, .sha256rnds2, .sha256msg1, .sha256msg2 => true,
        else => false,
    };
}

/// vec_m `o` runs a vec_x or a vec_f (not a vec_op).
pub fn vecMemIsX(o: Op) bool {
    return (o.imm >> 56) & 1 != 0;
}

/// vec_m `o` runs a vec_f.
pub fn vecMemIsF(o: Op) bool {
    return (o.imm >> 57) & 1 != 0;
}

/// The vec_op (or vec_x) that vec_m `o` runs, with s2 the register `s2`.
pub fn vecMemOp(o: Op, s2: u4) Op {
    const param: u64 = (o.imm >> 36) & 0xfff;
    return .{
        .h = if (vecMemIsF(o)) .vec_f else if (vecMemIsX(o)) .vec_x else .vec_op,
        .d = o.d,
        .e = (@as(u8, @as(u4, @truncate(o.imm >> 32))) << 4) | s2,
        .sz = o.sz,
        .len = o.len,
        .aux = @truncate(param),
        .off = o.off,
        .imm = param,
    };
}

/// A register that vec_m `o`'s vec_op does not otherwise name, for s2:
/// neither its destination nor s1, nor xmm0 (SHA256RNDS2 and PBLENDVB read
/// it), nor VPBLENDVB's mask register.
pub fn vecMemScratch(o: Op) u4 {
    const s1: u4 = @truncate(o.imm >> 32);
    const mask: u4 = if (vecMemIsX(o) and !vecMemIsF(o) and (o.sz & 0x3f) == @intFromEnum(VecXKind.pblendvb)) @truncate(o.imm >> 36) else 0;
    var x: u4 = 1;
    while (x == o.d or x == s1 or x == mask) x += 1;
    return x;
}

pub fn vecMemBytes(o: Op) u8 {
    return @truncate(o.imm >> 48);
}

/// vec_m `o` with imm the resolved displacement, for address computation.
pub fn vecMemAddress(o: Op, next_pc: u64, compat: bool) Op {
    return immediateMemAddress(o, next_pc, compat);
}

fn vecMemDecode(insn: d.Insn, pc: u64, off: u16, raw_off: u16, isa: u64) ?Dec {
    if (!insn.has_modrm or insn.isReg() or !(insn.is_vex or insn.map == .of or insn.map == .of38 or insn.map == .of3a)) return null;
    const next_raw = if (insn.is_compat) (pc +% insn.len) & 0xffff_ffff else (pc +% insn.len);
    const me = encodeMem(insn, next_raw, false) orelse return null;
    const disp: u64 = @as(u32, @truncate(@as(u64, @bitCast(insn.disp))));
    // VBROADCASTI128 / VBROADCASTF128: memory only, both halves one load
    if (insn.is_vex and insn.map == .of38 and (insn.op == 0x5a or insn.op == 0x1a) and insn.vex_pp == 1 and insn.vex_l == 1 and insn.vex_w == 0 and insn.vex_vvvv == 0 and hasFeat(isa, if (insn.op == 0x5a) .avx2 else .avx)) {
        const sz: u8 = 0x80 | 0x40 | @intFromEnum(VecKind.vmov);
        return .{ .op = .{ .h = .vec_m, .d = insn.regField(), .e = me.e, .sz = sz, .len = insn.len, .aux = me.idx_seg, .off = off, .imm = disp | (@as(u64, 16) << 48) }, .ends = false };
    }
    var reg = insn;
    const reg_f = insn.regField();
    const vvvv: u8 = if (insn.is_vex) insn.vex_vvvv else 0xff;
    const hi: u8 = @as(u8, insn.rexB()) << 3;
    var low: u8 = 1;
    while (low < 8 and (hi | low == reg_f or hi | low == vvvv)) low += 1;
    const rm = hi | low;
    reg.modrm = 0xc0 | (insn.modrm & 0x38) | low;
    reg.has_sib = false;
    reg.disp = 0;
    const dec = decode(reg, pc, off, raw_off, isa);
    if ((dec.op.h != .vec_op and dec.op.h != .vec_x and dec.op.h != .vec_f) or dec.ends) return null;
    const v = dec.op;
    const is_f = v.h == .vec_f;
    const is_x = v.h == .vec_x or is_f;
    if ((v.e & 0xf) != rm or (v.e >> 4) == rm or v.d == rm) return null;
    if (is_f) {
        if (!vf.memKind(v)) return null;
    } else if (is_x) {
        const xk: VecXKind = @enumFromInt(v.sz & 0x3f);
        if (!vecXMemKind(xk) or (xk == .pblendvb and (v.imm & 0xf) == rm)) return null;
    } else if (!vecMemKind(@enumFromInt(v.sz & 0x3f))) return null;
    // fp_s: arithmetic only (VMOVSS/VMOVSD with memory are load_v/store_v)
    if (!is_x and (v.sz & 0x3f) == @intFromEnum(VecKind.fp_s) and (v.aux & 8) != 0) return null;
    const is_vex = (v.sz & 0x80) != 0;
    const bytes: u8 = if (is_f) vf.memBytes(v) else if (is_x) vecXMemBytes(v) else switch (@as(VecKind, @enumFromInt(v.sz & 0x3f))) {
        .fp_s => if ((v.aux & 4) != 0) 8 else 4,
        .vpbroadcastb => 1,
        .vpbroadcastw => 2,
        .vpbroadcastd => 4,
        .vpbroadcastq => 8,
        else => if ((v.sz & 0x40) != 0) 32 else 16,
    };
    if (v.imm > 0xfff) return null;
    const aligned = !is_vex and bytes == 16;
    return .{
        .op = .{
            .h = .vec_m,
            .d = v.d,
            .e = me.e,
            .sz = v.sz,
            .len = insn.len,
            .aux = me.idx_seg | (if (aligned) @as(u8, 0x80) else 0),
            .off = off,
            .imm = disp | (@as(u64, v.e >> 4) << 32) | (v.imm << 36) | (@as(u64, bytes) << 48) | (@as(u64, @intFromBool(is_x)) << 56) | (@as(u64, @intFromBool(is_f)) << 57),
        },
        .ends = false,
    };
}

// ---- vec_x: the further vector integer kinds --------------------------------

pub fn vecXEnc(d_reg: u4, s1: u4, s2: u4, is_vex: bool, l: u1, kind: VecXKind, imm: u64, len: u8, off: u16) Dec {
    var r = vecOpEnc(d_reg, s1, s2, is_vex, l, .vmov, imm, len, off);
    r.op.h = .vec_x;
    r.op.sz = (r.op.sz & 0xc0) | @intFromEnum(kind);
    return r;
}

fn vecXDecode(insn: d.Insn, isa: u64, off: u16) ?Dec {
    if (!insn.has_modrm or !insn.isReg()) return null;
    const vex = insn.is_vex;
    if (vex and !hasFeat(isa, .avx)) return null;
    const pp: u2 = if (vex) insn.vex_pp else if (insn.p_f2) 3 else if (insn.p_f3) 2 else if (insn.p_66) 1 else 0;
    if (pp != 1) return null;
    if (!vex and (insn.p_f2 or insn.p_f3)) return null;
    const l: u1 = if (vex) insn.vex_l else 0;
    if (l == 1 and !hasFeat(isa, .avx2)) return null;
    const dst = insn.regField();
    const rm = insn.rmField();
    const s1: u4 = if (vex) insn.vex_vvvv else dst;
    const ssse3 = vex or hasFeat(isa, .ssse3);
    const sse41 = vex or hasFeat(isa, .sse4_1);
    switch (insn.map) {
        .of => {
            const k: ?VecXKind = switch (insn.op) {
                0x63 => .packsswb,
                0x6b => .packssdw,
                0x67 => .packuswb,
                0xe0 => .pavgb,
                0xe3 => .pavgw,
                0xd5 => .pmullw,
                0xe5 => .pmulhw,
                0xe4 => .pmulhuw,
                0xf6 => .psadbw,
                0xd1 => .psrlw,
                0xd2 => .psrld,
                0xd3 => .psrlq,
                0xe1 => .psraw,
                0xe2 => .psrad,
                0xf1 => .psllw,
                0xf2 => .pslld,
                0xf3 => .psllq,
                else => null,
            };
            if (k) |kind| return vecXEnc(dst, s1, rm, vex, l, kind, 0, insn.len, off);
            if (insn.op == 0xc4 or insn.op == 0xc5) {
                if (vex and (l != 0 or (insn.op == 0xc5 and insn.vex_vvvv != 0))) return null;
                const lane: u64 = (insn.imm & 7) | (1 << 4);
                if (insn.op == 0xc5) return vecXEnc(dst, 0, rm, vex, 0, .pextr, lane, insn.len, off);
                return vecXEnc(dst, s1, rm, vex, 0, .pinsr, lane, insn.len, off);
            }
            if (insn.op == 0x73) {
                const sub = (insn.modrm >> 3) & 7;
                if (sub != 3 and sub != 7) return null;
                // the destination is vvvv (VEX) or r/m
                return vecXEnc(if (vex) insn.vex_vvvv else rm, rm, rm, vex, l, if (sub == 7) .pslldq else .psrldq, insn.imm & 0xff, insn.len, off);
            }
        },
        .of38 => {
            if (vex and insn.op >= 0x45 and insn.op <= 0x47) {
                if (!hasFeat(isa, .avx2)) return null;
                if (insn.op == 0x46 and insn.vex_w == 1) return null;
                const kind: VecXKind = switch (insn.op) {
                    0x45 => .psrlv,
                    0x46 => .psrav,
                    else => .psllv,
                };
                return vecXEnc(dst, s1, rm, true, l, kind, insn.vex_w, insn.len, off);
            }
            const k: ?VecXKind = switch (insn.op) {
                0x2b => if (sse41) .packusdw else null,
                0x28 => if (sse41) .pmuldq else null,
                0x3a => if (sse41) .pminuw else null,
                0x3e => if (sse41) .pmaxuw else null,
                0x08 => if (ssse3) .psignb else null,
                0x09 => if (ssse3) .psignw else null,
                0x0a => if (ssse3) .psignd else null,
                0x0b => if (ssse3) .pmulhrsw else null,
                0x04 => if (ssse3) .pmaddubsw else null,
                else => null,
            };
            if (k) |kind| return vecXEnc(dst, s1, rm, vex, l, kind, 0, insn.len, off);
            const u: ?VecXKind = switch (insn.op) {
                0x1c => if (ssse3) .pabsb else null,
                0x1d => if (ssse3) .pabsw else null,
                0x1e => if (ssse3) .pabsd else null,
                else => null,
            };
            if (vex and insn.vex_vvvv != 0 and (u != null or (insn.op >= 0x20 and insn.op <= 0x35))) return null;
            if (u) |kind| return vecXEnc(dst, 0, rm, vex, l, kind, 0, insn.len, off);
            if ((insn.op >= 0x20 and insn.op <= 0x25) or (insn.op >= 0x30 and insn.op <= 0x35)) {
                if (!sse41) return null;
                return vecXEnc(dst, 0, rm, vex, l, .pmovx, (insn.op & 7) | (if (insn.op >= 0x30) @as(u64, 8) else 0), insn.len, off);
            }
            if (insn.op == 0x10 and !vex and sse41) return vecXEnc(dst, s1, rm, false, 0, .pblendvb, 0, insn.len, off);
        },
        .of3a => {
            if ((insn.op >= 0x14 and insn.op <= 0x16) or insn.op == 0x20 or insn.op == 0x22) {
                if (!sse41 or (vex and l != 0)) return null;
                const wide_op = insn.op == 0x16 or insn.op == 0x22;
                if (vex and insn.vex_w == 1 and (insn.is_compat or !wide_op)) return null;
                const q = wide_op and (if (vex) insn.vex_w == 1 else insn.rexW());
                const lg: u64 = switch (insn.op) {
                    0x14, 0x20 => 0,
                    0x15 => 1,
                    else => if (q) 3 else 2,
                };
                const lane: u64 = (insn.imm & ((@as(u64, 16) >> @intCast(lg)) - 1)) | (lg << 4);
                if (insn.op <= 0x16) {
                    if (vex and insn.vex_vvvv != 0) return null;
                    return vecXEnc(rm, 0, dst, vex, 0, .pextr, lane, insn.len, off);
                }
                return vecXEnc(dst, s1, rm, vex, 0, .pinsr, lane, insn.len, off);
            }
            if (insn.op == 0x0e and sse41) return vecXEnc(dst, s1, rm, vex, l, .pblendw, insn.imm & 0xff, insn.len, off);
            if (vex and insn.op == 0x02 and hasFeat(isa, .avx2) and insn.vex_w == 0) return vecXEnc(dst, s1, rm, true, l, .vpblendd, insn.imm & 0xff, insn.len, off);
            if (vex and insn.op == 0x4c and insn.vex_w == 0) return vecXEnc(dst, s1, rm, true, l, .pblendvb, (insn.imm >> 4) & 0xf, insn.len, off);
        },
        else => {},
    }
    return null;
}

/// vec_x kinds that read their r/m operand only as s2 (vec_m can take them).
pub fn vecXMemKind(k: VecXKind) bool {
    return switch (k) {
        .pslldq, .psrldq, .pextr, .pinsr, .fcvtsi => false,
        else => true,
    };
}

/// vec_x `o` is a scalar float kind (fpXDecode).
pub fn isFpX(o: Op) bool {
    return switch (@as(VecXKind, @enumFromInt(o.sz & 0x3f))) {
        .fsqrt, .fminmax, .fcvtsi, .fcmp => true,
        else => false,
    };
}

/// vec_m `o` is a scalar float op: fp_s arithmetic or a scalar float vec_x.
pub fn vecMemIsFp(o: Op) bool {
    if (vecMemIsF(o)) return false;
    return if (vecMemIsX(o)) isFpX(o) else (o.sz & 0x3f) == @intFromEnum(VecKind.fp_s);
}

/// The size of vec_x `o`'s r/m operand when it is memory.
pub fn vecXMemBytes(o: Op) u8 {
    const k: VecXKind = @enumFromInt(o.sz & 0x3f);
    const wide = (o.sz & 0x40) != 0;
    return switch (k) {
        .psrlw, .psrld, .psrlq, .psraw, .psrad, .psllw, .pslld, .psllq => 16,
        .fsqrt, .fminmax, .fcvtsi, .fcmp => if ((o.imm & 1) != 0) 8 else 4,
        .pmovx => blk: {
            const from: u8 = switch (o.imm & 7) {
                0, 3, 5 => 8,
                1, 4 => 4,
                else => 2,
            };
            break :blk if (wide) from * 2 else from;
        },
        else => if (wide) 32 else 16,
    };
}

// ---- vec_x: scalar SSE/AVX float ------------------------------------------
//
// SQRTSS/SD, MINSS/SD, MAXSS/SD, CMPSS/SD (F3/F2 0F 51, 5D, 5F, C2) and
// CVTSI2SS/SD (F3/F2 0F 2A) with a register r/m, legacy and VEX.L=0 (vvvv
// supplies the upper lanes). Memory forms of the first four come through
// vecMemDecode.
// The decoded tier runs them itself with every MXCSR exception masked (as the
// reference executor computes them, opexec.execFpX), else through the
// reference executor; compiled code hands back whenever the result or the
// MXCSR flags could differ from the wasm computation (jit/vec.zig emitFpX).
// Without wasm SIMD, compiled code calls opexec.jitGeneric for them, which
// runs them as the decoded tier does, without decoding them again.

fn fpXDecode(insn: d.Insn, isa: u64, off: u16) ?Dec {
    if (!insn.has_modrm or !insn.isReg() or insn.map != .of) return null;
    const vex = insn.is_vex;
    if (vex and !hasFeat(isa, .avx)) return null;
    const pp: u2 = if (vex) insn.vex_pp else if (insn.p_f2) 3 else if (insn.p_f3) 2 else if (insn.p_66) 1 else 0;
    if (pp < 2) return null;
    // VEX.L=1 (LIG, never emitted by compilers) is left to the reference
    if (vex and insn.vex_l == 1) return null;
    // legacy forms with more than one of 66, F2 and F3 are left to the reference
    if (!vex and (insn.p_66 or (insn.p_f2 and insn.p_f3))) return null;
    const dst = insn.regField();
    const s1: u4 = if (vex) insn.vex_vvvv else dst;
    const f64b: u64 = @intFromBool(pp == 3);
    return switch (insn.op) {
        0x51 => vecXEnc(dst, s1, insn.rmField(), vex, 0, .fsqrt, f64b, insn.len, off),
        0x5d, 0x5f => vecXEnc(dst, s1, insn.rmField(), vex, 0, .fminmax, f64b | (@as(u64, @intFromBool(insn.op == 0x5f)) << 1), insn.len, off),
        0x2a => vecXEnc(dst, s1, insn.rmField(), vex, 0, .fcvtsi, f64b | (@as(u64, @intFromBool(insn.rexW())) << 1), insn.len, off),
        // legacy predicates are imm & 7, VEX's imm & 31
        0xc2 => vecXEnc(dst, s1, insn.rmField(), vex, 0, .fcmp, f64b | ((insn.imm & (if (vex) @as(u64, 31) else 7)) << 4), insn.len, off),
        else => null,
    };
}

// ---- FMA ---------------------------------------------------------------------
//
// fma packs VEX 0F38 96-9F, A6-AF, B6-BF:
//   d                 the destination (and first source) register
//   e, aux bits 0-5   the memory operand as alu_m's, when aux bit 7 is set;
//                     else e is vvvv << 4 | r/m register
//   imm bits 0-31     the raw displacement (as vec_m's)
//   imm bits 32-35    vvvv
//   imm bits 40-47    the opcode
//   imm bit 48        VEX.W (f64), bit 49 VEX.L
// With every MXCSR exception masked the decoded tier runs it as jitFma
// computes it (else through the reference executor); compiled code calls
// opexec.jitFma, which hands back if an exception is unmasked.

fn fmaDecode(insn: d.Insn, pc: u64, isa: u64, off: u16) ?Dec {
    if (!insn.is_vex or insn.map != .of38 or insn.vex_pp != 1 or !insn.has_modrm or !hasFeat(isa, .fma)) return null;
    if (!(insn.op >= 0x96 and insn.op <= 0xbf and (insn.op & 0x0f) >= 0x06)) return null;
    const low = insn.op & 0x0f;
    const is_scalar = low != 6 and low != 7 and (low & 1) != 0;
    const l: u64 = if (is_scalar) 0 else insn.vex_l;
    const head: u64 = (@as(u64, insn.vex_vvvv) << 32) | (@as(u64, insn.op) << 40) | (@as(u64, insn.vex_w) << 48) | (l << 49);
    if (insn.isReg()) {
        return .{ .op = .{ .h = .fma, .d = insn.regField(), .e = (@as(u8, insn.vex_vvvv) << 4) | insn.rmField(), .len = insn.len, .off = off, .imm = head }, .ends = false };
    }
    const next_raw = if (insn.is_compat) (pc +% insn.len) & 0xffff_ffff else (pc +% insn.len);
    const me = encodeMem(insn, next_raw, false) orelse return null;
    const disp: u64 = @as(u32, @truncate(@as(u64, @bitCast(insn.disp))));
    return .{ .op = .{ .h = .fma, .d = insn.regField(), .e = me.e, .len = insn.len, .aux = 0x80 | me.idx_seg, .off = off, .imm = head | disp }, .ends = false };
}

pub fn fmaBytes(o: Op) u8 {
    const op: u8 = @truncate(o.imm >> 40);
    const low = op & 0x0f;
    const w = (o.imm >> 48) & 1 != 0;
    if (low != 6 and low != 7 and (low & 1) != 0) return if (w) 8 else 4;
    return if ((o.imm >> 49) & 1 != 0) 32 else 16;
}
