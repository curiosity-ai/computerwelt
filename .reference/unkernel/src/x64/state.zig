// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
const std = @import("std");
const core = @import("../cpu/core.zig");
const kwemu = @import("../emu/kwemu.zig");
pub const fpu = core.fpu;

comptime {
    std.debug.assert(@import("builtin").cpu.arch.endian() == .little);
}

pub const Cpu = kwemu.Cpu;
pub const Hart = core.Hart;
pub const Error = core.Error || error{ GeneralProtection, StackSegment, AlignmentCheck };
pub const Exit = core.Exit;
pub const smp = core.smp;
pub const sext = core.sext;

pub const StReg = extern struct {
    sig: u64 = 0,
    exp: u16 = 0,
    _pad: [3]u16 = .{ 0, 0, 0 },
};

pub const Regs = extern struct {
    gpr: [16]u64 = @splat(0),
    rip: u64 = 0,
    rflags: u64 = 0x202,
    orig_rax: u64 = 0,
    fs_base: u64 = 0,
    gs_base: u64 = 0,
    cs: u16 = 0x33,
    ss: u16 = 0x2b,
    ds: u16 = 0,
    es: u16 = 0,
    fs: u16 = 0,
    gs: u16 = 0,
    is_compat: u32 = 0,
    tls_base: [3]u32 = @splat(0),
    tls_limit: [3]u32 = @splat(0),
    tls_flags: [3]u32 = @splat(0),
    // Hidden descriptor caches are part of task state, independent of later
    // GDT writes. ES,CS,SS,DS bases; all six segment limits and attributes.
    seg_base: [4]u32 = @splat(0),
    seg_limit: [6]u32 = @splat(0xffff_ffff),
    seg_attr: [6]u32 = .{ 0, 0x00af_fb00, 0x00cf_f300, 0, 0, 0 },
    mxcsr: u32 = 0x1f80,
    xcr0: u64 = 0x7,
    fpu_cw: u16 = 0x037f,
    fpu_sw: u16 = 0,
    fpu_tw: u16 = 0xffff,
    fpu_fop: u16 = 0,
    fpu_rip: u64 = 0,
    fpu_rdp: u64 = 0,
    st: [8]StReg = @splat(.{}),
    ymm: [16][4]u64 align(32) = @splat(.{ 0, 0, 0, 0 }),
    interrupt_shadow: u64 = 0,
    _debug_pad: [3]u64 = @splat(0),
};

pub const Priv = extern struct {
    isa: u64 = 0,
    seen_epoch: u64 = 0,
    epoch_ptr: u64 = 0,
    seen_mark_epoch: u64 = 0,
    tsc_off: u64 = 0,
    mem_segment: u8 = 0,
    debug_changed: bool = false,
    avx_disabled: bool = false,
    /// Memory operands of a segment (`mem_segment`) below this need no check
    /// but the TLB's in the decoded tier, and compiled code runs only while
    /// it is not 0 (`noteEasy`).
    easy_seg: u8 = 0,
    stop_tier: u32 = 0,
    /// Low 32 bits of (start pc + 1) of the last instruction that began in
    /// an interrupt shadow (`beginInstruction`); a MOV SS or POP SS there
    /// does not set the shadow again (Intel: only the first of consecutive
    /// SS loads inhibits interrupts). 0: none.
    shadow_pc: u32 = 0,
    /// Elements a REP string instruction ran beyond the one instruction
    /// the run loops charge (execString), and the extra cost of SS loads
    /// (ctrl.ss_load_charge); the loops take it from the budget and zero it.
    rep_charge: u32 = 0,
    stop_block: u64 = 0,
};

comptime {
    // Consume a reserved byte without moving the existing private fields.
    std.debug.assert(@sizeOf(Priv) == 64);
    std.debug.assert(@offsetOf(Priv, "stop_tier") == 44);
    std.debug.assert(@offsetOf(Priv, "stop_block") == 56);
    std.debug.assert(@offsetOf(Priv, "rep_charge") == 52);
}

pub const St = struct {
    r: *Regs,
    h: *Hart,
    m: *Cpu,

    pub inline fn priv(s: St) *Priv {
        return &s.m.priv.x64;
    }
};

pub const Feature = enum(u6) {
    sse3 = 0,
    pclmulqdq = 1,
    ssse3 = 2,
    fma = 3,
    cx16 = 4,
    sse4_1 = 5,
    sse4_2 = 6,
    movbe = 7,
    popcnt = 8,
    aes = 9,
    xsave = 10,
    avx = 11,
    f16c = 12,
    rdrand = 13,
    bmi1 = 14,
    avx2 = 15,
    bmi2 = 16,
    rdseed = 17,
    sha = 18,
    lzcnt = 19,
    lahf_lm = 20,
    xsaveopt = 21,
    xsavec = 22,
    fsgsbase = 23,
    ia32 = 24,
};

pub inline fn featureBit(f: Feature) u64 {
    return @as(u64, 1) << @intFromEnum(f);
}

pub const implemented: u64 = (1 << 25) - 1;

pub fn consistentIsa(isa_in: u64) u64 {
    var isa = isa_in & implemented;
    if (isa & featureBit(.sse3) == 0) isa &= ~featureBit(.ssse3);
    if (isa & featureBit(.ssse3) == 0) isa &= ~featureBit(.sse4_1);
    if (isa & featureBit(.sse4_1) == 0) isa &= ~featureBit(.sse4_2);
    if (isa & featureBit(.xsave) == 0) isa &= ~(featureBit(.avx) | featureBit(.xsaveopt) | featureBit(.xsavec));
    if (isa & featureBit(.avx) == 0) isa &= ~(featureBit(.avx2) | featureBit(.fma) | featureBit(.f16c));
    return isa;
}

pub inline fn has(s: St, comptime f: Feature) bool {
    return (implemented & featureBit(f) != 0) and (s.priv().isa & featureBit(f) != 0);
}

pub const RAX: u4 = 0;
pub const RCX: u4 = 1;
pub const RDX: u4 = 2;
pub const RBX: u4 = 3;
pub const RSP: u4 = 4;
pub const RBP: u4 = 5;
pub const RSI: u4 = 6;
pub const RDI: u4 = 7;

pub const CF: u64 = 1 << 0;
pub const PF: u64 = 1 << 2;
pub const AF: u64 = 1 << 4;
pub const ZF: u64 = 1 << 6;
pub const SF: u64 = 1 << 7;
pub const TF: u64 = 1 << 8;
pub const IF: u64 = 1 << 9;
pub const DF: u64 = 1 << 10;
pub const OF: u64 = 1 << 11;
pub const ID: u64 = 1 << 21;

pub inline fn parity8(v: u8) u64 {
    return if ((@popCount(v) & 1) == 0) PF else 0;
}

pub inline fn evalCc(rflags: u64, cc: u4) bool {
    const cf = (rflags & CF) != 0;
    const zf = (rflags & ZF) != 0;
    const sf = (rflags & SF) != 0;
    const of = (rflags & OF) != 0;
    const pf = (rflags & PF) != 0;
    return switch (cc) {
        0 => of,
        1 => !of,
        2 => cf,
        3 => !cf,
        4 => zf,
        5 => !zf,
        6 => cf or zf,
        7 => !cf and !zf,
        8 => sf,
        9 => !sf,
        10 => pf,
        11 => !pf,
        12 => sf != of,
        13 => sf == of,
        14 => zf or (sf != of),
        15 => !zf and (sf == of),
    };
}

pub inline fn getGpr(r: *const Regs, idx: u4, size: u8, has_rex: bool) u64 {
    return switch (size) {
        8 => if (!has_rex and idx >= 4 and idx < 8) (r.gpr[idx - 4] >> 8) & 0xff else r.gpr[idx] & 0xff,
        16 => r.gpr[idx] & 0xffff,
        32 => r.gpr[idx] & 0xffff_ffff,
        else => r.gpr[idx],
    };
}

pub inline fn setGpr(r: *Regs, idx: u4, size: u8, has_rex: bool, val: u64) void {
    switch (size) {
        8 => {
            if (!has_rex and idx >= 4 and idx < 8) {
                r.gpr[idx - 4] = (r.gpr[idx - 4] & ~@as(u64, 0xff00)) | ((val & 0xff) << 8);
            } else {
                r.gpr[idx] = (r.gpr[idx] & ~@as(u64, 0xff)) | (val & 0xff);
            }
        },
        16 => r.gpr[idx] = (r.gpr[idx] & ~@as(u64, 0xffff)) | (val & 0xffff),
        32 => r.gpr[idx] = val & 0xffff_ffff,
        else => r.gpr[idx] = val,
    }
}

pub inline fn getAddrReg(r: *const Regs, idx: u4, addr_size: u8) u64 {
    return if (addr_size == 64) r.gpr[idx] else if (addr_size == 32) r.gpr[idx] & 0xffff_ffff else r.gpr[idx] & 0xffff;
}

pub inline fn setAddrReg(r: *Regs, idx: u4, addr_size: u8, val: u64) void {
    if (addr_size == 64) {
        r.gpr[idx] = val;
    } else if (addr_size == 32) {
        r.gpr[idx] = val & 0xffff_ffff;
    } else {
        r.gpr[idx] = (r.gpr[idx] & ~@as(u64, 0xffff)) | (val & 0xffff);
    }
}

pub inline fn segBase(r: *const Regs, seg: u8) u64 {
    if (seg == 5) return r.fs_base;
    if (seg == 6) return r.gs_base;
    if (r.is_compat != 0 and seg >= 1 and seg <= 4) return r.seg_base[seg - 1];
    return 0;
}

pub inline fn zeroYmmHi(r: *Regs, idx: u4) void {
    r.ymm[idx][2] = 0;
    r.ymm[idx][3] = 0;
}

pub inline fn getXmm(r: *const Regs, idx: u4) [2]u64 {
    return .{ r.ymm[idx][0], r.ymm[idx][1] };
}

pub inline fn setXmmSse(r: *Regs, idx: u4, v: [2]u64) void {
    r.ymm[idx][0] = v[0];
    r.ymm[idx][1] = v[1];
}

pub inline fn setXmmVex(r: *Regs, idx: u4, v: [2]u64) void {
    r.ymm[idx][0] = v[0];
    r.ymm[idx][1] = v[1];
    r.ymm[idx][2] = 0;
    r.ymm[idx][3] = 0;
}

pub inline fn getYmm(r: *const Regs, idx: u4) [4]u64 {
    return r.ymm[idx];
}

pub inline fn setYmm(r: *Regs, idx: u4, v: [4]u64) void {
    r.ymm[idx] = v;
}

pub inline fn x87Top(r: *const Regs) u3 {
    return @truncate((r.fpu_sw >> 11) & 7);
}

pub inline fn x87SetTop(r: *Regs, top: u3) void {
    r.fpu_sw = (r.fpu_sw & ~@as(u16, 0x3800)) | (@as(u16, top) << 11);
}

pub inline fn x87Phys(r: *const Regs, i: u3) u3 {
    return x87Top(r) +% i;
}

pub inline fn x87Tag(r: *const Regs, phys: u3) u2 {
    return @truncate((r.fpu_tw >> (@as(u4, phys) * 2)) & 3);
}

pub inline fn x87SetTag(r: *Regs, phys: u3, tag: u2) void {
    const sh: u4 = @as(u4, phys) * 2;
    r.fpu_tw = (r.fpu_tw & ~(@as(u16, 3) << sh)) | (@as(u16, tag) << sh);
}

pub inline fn isCanonicalOrCompat(r: *const Regs, va: u64) bool {
    if (r.is_compat != 0) return va < 0x1_0000_0000;
    const top = va >> 47;
    return top == 0 or top == 0x1ffff;
}

pub inline fn maskVa(r: *const Regs, va: u64) u64 {
    return if (r.is_compat != 0) va & 0xffff_ffff else va;
}

pub inline fn canonical(va: u64) bool {
    return (va >> 47) == 0 or (va >> 47) == 0x1ffff;
}

pub fn validBranchTarget(r: *const Regs, target: u64) bool {
    return if (r.is_compat != 0) target <= r.seg_limit[1] else canonical(target);
}

pub fn checkAccessVa(s: St, va: u64) Error!u64 {
    const masked = maskVa(s.r, va);
    if (s.r.is_compat == 0 and !canonical(masked)) {
        return segmentError(s);
    }
    return masked;
}

fn segmentError(s: St) Error {
    return if (s.priv().mem_segment == 3) error.StackSegment else error.GeneralProtection;
}

pub fn accessTrap(s: St, err: Error) Exit {
    return switch (err) {
        error.StackSegment => exception(s, 12, 0, null),
        error.AlignmentCheck => exception(s, 17, 0, null),
        error.GeneralProtection => gpf(s),
        error.PageFault => unreachable,
    };
}

/// Called at the start of an instruction (possibly twice: by the loop and
/// by execInsn; in a decoded block rip stays the block's pc). The
/// instruction that begins in a shadow always starts a block or a step
/// (every tier stops after the instruction that sets it), so rip is its pc
/// then. The mark it leaves is only read (and dropped) by an SS load at
/// that pc (ctrl.ssLoadChained).
pub fn beginInstruction(s: St) void {
    s.priv().mem_segment = 0;
    s.r.rflags &= ~@as(u64, 0x10000);
    if (s.r.interrupt_shadow != 0) {
        @branchHint(.unlikely);
        s.priv().shadow_pc = @truncate(maskVa(s.r, s.r.rip) +% 1);
        s.r.interrupt_shadow = 0;
    }
}

pub fn segmentAddress(s: St, segment: u8, offset: u64) u64 {
    s.priv().mem_segment = segment;
    return maskVa(s.r, offset +% segBase(s.r, segment));
}

pub fn checkSegmentAccess(s: St, va: u64, size: u64, writing: bool) Error!void {
    const segment = s.priv().mem_segment;
    if (s.r.is_compat == 0 or segment == 0) return;
    const slot = segment - 1;
    const attr = s.r.seg_attr[slot];
    if ((attr & 0x8000) == 0) return segmentError(s);
    if (writing) {
        if ((attr & 0xa00) != 0x200) return segmentError(s);
    } else if ((attr & 0xa00) == 0x800) return segmentError(s);
    const offset = (maskVa(s.r, va) -% segBase(s.r, segment)) & 0xffff_ffff;
    const end = offset +% (size - 1);
    if (end < offset) return segmentError(s);
    const limit = s.r.seg_limit[slot];
    if ((attr & 0xc00) == 0x400) {
        const maximum: u64 = if ((attr & 0x400000) != 0) 0xffff_ffff else 0xffff;
        if (offset <= limit or end > maximum) return segmentError(s);
    } else if (end > limit) return segmentError(s);
}

pub inline fn checkAccessRange(s: St, va: u64, size: u64) Error!u64 {
    const mva = try checkAccessVa(s, va);
    if (s.r.is_compat == 0) {
        const end = mva +% (size - 1);
        if (end < mva) return segmentError(s);
        _ = try checkAccessVa(s, end);
    }
    return mva;
}

/// Fault now, before anything is written, unless every byte of one access
/// of `size` (at most 4096) bytes at the masked address `mva` allows
/// `access`. As on hardware, the fault address (CR2) is the first byte of the
/// access in the page that faults: mva, or the start of the second page.
/// (FXSAVE, FNSAVE, FNSTENV and XSAVE are several accesses.)
pub fn probeAccess(s: St, mva: u64, size: u64, access: core.Access) core.Error!void {
    try s.m.probe(mva, access);
    const last = maskVa(s.r, mva +% (size - 1));
    if (last >> 12 != mva >> 12) try s.m.probe(last & ~@as(u64, 0xfff), access);
}

pub fn checkAlignment(s: St, va: u64, size: u64, writing: bool) Error!void {
    if (size <= 1 or (s.r.rflags & 0x40000) == 0 or (va & (size - 1)) == 0) return;
    // Paging has priority over #AC. Probe without changing data or registers.
    const access: core.Access = if (writing) .write else .read;
    try probeAccess(s, va, size, access);
    return error.AlignmentCheck;
}

/// Set `easy_seg` from the registers: when a run starts, and after the
/// reference executor ran an instruction (nothing else changes EFLAGS.AC, the
/// mode or a segment's cache). With AC clear, 64-bit mode checks nothing a
/// TLB hit does not imply (`Cpu.beginLowRun`), and compatibility mode
/// nothing while DS and SS are flat and CS's limit is 4 GiB; an access past
/// 4 GiB crosses a page.
pub fn noteEasy(s: St) void {
    const r = s.r;
    var flat: u8 = 7;
    if (r.is_compat != 0) {
        flat = if (r.seg_limit[1] == 0xffff_ffff) 5 else 0;
        for ([_]u8{ 2, 3 }) |i| {
            if ((r.seg_attr[i] & 0x8e00) != 0x8200 or r.seg_base[i] != 0 or r.seg_limit[i] != 0xffff_ffff) flat = 0;
        }
    }
    s.priv().easy_seg = if (r.rflags & 0x40000 != 0) 0 else flat;
}

pub inline fn readMem(s: St, comptime T: type, va: u64) Error!T {
    try checkSegmentAccess(s, va, @sizeOf(T), false);
    const mva = try checkAccessRange(s, va, @sizeOf(T));
    if (@sizeOf(T) < 16) try checkAlignment(s, mva, @sizeOf(T), false);
    return s.m.load(T, mva);
}

/// A read belonging to a read-modify-write operand is a write access for
/// page-fault reporting, even when the fault prevents the read completing.
/// Keep the original address, validation order and non-paging exceptions.
pub fn rmwReadError(s: St, err: Error) Error {
    if (err == error.PageFault) s.m.priv.fault_access = @intFromEnum(core.Access.write);
    return err;
}

pub inline fn writeMem(s: St, comptime T: type, va: u64, v: T) Error!void {
    try checkSegmentAccess(s, va, @sizeOf(T), true);
    const mva = try checkAccessRange(s, va, @sizeOf(T));
    if (@sizeOf(T) < 16) try checkAlignment(s, mva, @sizeOf(T), true);
    return s.m.store(T, mva, v);
}

// AVX masked accesses, gathers and F16C explicitly suppress #AC while still
// applying segment and paging protection to each accessed element.
pub inline fn readMemNoAlign(s: St, comptime T: type, va: u64) Error!T {
    try checkSegmentAccess(s, va, @sizeOf(T), false);
    return s.m.load(T, try checkAccessRange(s, va, @sizeOf(T)));
}

pub inline fn writeMemNoAlign(s: St, comptime T: type, va: u64, value: T) Error!void {
    try checkSegmentAccess(s, va, @sizeOf(T), true);
    return s.m.store(T, try checkAccessRange(s, va, @sizeOf(T)), value);
}

pub inline fn readMem128(s: St, va: u64) Error![2]u64 {
    try checkSegmentAccess(s, va, 16, false);
    const mva = try checkAccessRange(s, va, 16);
    const lo = try s.m.load(u64, mva);
    const hi = try s.m.load(u64, maskVa(s.r, mva +% 8));
    return .{ lo, hi };
}

pub inline fn writeMem128(s: St, va: u64, v: [2]u64) Error!void {
    try checkSegmentAccess(s, va, 16, true);
    const mva = try checkAccessRange(s, va, 16);
    const mva2 = maskVa(s.r, mva +% 8);
    // Both pages before either store (the halves need not be aligned, so
    // the first can cross too).
    try probeAccess(s, mva, 16, .write);
    try s.m.store(u64, mva, v[0]);
    try s.m.store(u64, mva2, v[1]);
}

/// 16-byte atomicity on SMP. Intel guarantees that the aligned 16-byte
/// accesses of MOVAPS, MOVAPD, MOVDQA and their VEX.128 forms are atomic on
/// CPUs with AVX, and libatomic (GCC 13 and later) builds its 16-byte
/// atomic loads and stores on VMOVDQA when CPUID reports AVX and CX16 on an
/// Intel or AMD vendor; its compare-and-swap is LOCK CMPXCHG16B. These
/// accesses go through one seqlock per stripe of host addresses: writers
/// (aligned stores, CMPXCHG16B) take it, loads retry until they saw no
/// writer. Other accesses do not take part. Single CPU builds use the plain
/// accesses.
const Stripe16 = extern struct {
    seq: u32 align(64) = 0,
    _pad: [60]u8 = @splat(0),
};
/// `pub` for compiled code (jit/mem.zig load16Atomic, store16Atomic).
pub var stripes16: [64]Stripe16 = @splat(.{});

inline fn stripe16(host: u64) *u32 {
    return &stripes16[@intCast((host >> 4) & 63)].seq;
}

/// Takes the writer side of the stripe of the 16-byte location at `host`.
pub fn lock16(host: u64) *u32 {
    const p = stripe16(host);
    while (true) {
        const v = @atomicLoad(u32, p, .monotonic);
        if ((v & 1) == 0 and @cmpxchgWeak(u32, p, v, v +% 1, .acquire, .monotonic) == null) return p;
        std.atomic.spinLoopHint();
    }
}

pub fn unlock16(p: *u32) void {
    @atomicStore(u32, p, @atomicLoad(u32, p, .monotonic) +% 1, .release);
}

/// The 16-byte aligned load of MOVAPS, MOVAPD and MOVDQA (`va` aligned).
pub fn readMem128Atomic(s: St, va: u64) Error![2]u64 {
    if (!smp) return readMem128(s, va);
    try checkSegmentAccess(s, va, 16, false);
    const mva = try checkAccessRange(s, va, 16);
    const host: u64 = @intFromPtr(try s.m.readPtr([2]u64, mva));
    const words: *[2]u64 = @ptrFromInt(@as(usize, @intCast(host)));
    const seq = stripe16(host);
    while (true) {
        const before = @atomicLoad(u32, seq, .acquire);
        if ((before & 1) != 0) {
            std.atomic.spinLoopHint();
            continue;
        }
        const lo = @atomicLoad(u64, &words[0], .acquire);
        const hi = @atomicLoad(u64, &words[1], .acquire);
        if (@atomicLoad(u32, seq, .acquire) == before) return .{ lo, hi };
    }
}

/// The 16-byte aligned store of MOVAPS, MOVAPD and MOVDQA (`va` aligned).
pub fn writeMem128Atomic(s: St, va: u64, v: [2]u64) Error!void {
    if (!smp) return writeMem128(s, va, v);
    try checkSegmentAccess(s, va, 16, true);
    const mva = try checkAccessRange(s, va, 16);
    const host: u64 = @intFromPtr(try s.m.rmwPtr([2]u64, mva));
    const words: *[2]u64 = @ptrFromInt(@as(usize, @intCast(host)));
    const seq = lock16(host);
    @atomicStore(u64, &words[0], v[0], .monotonic);
    @atomicStore(u64, &words[1], v[1], .monotonic);
    unlock16(seq);
}

pub inline fn readMem256(s: St, va: u64) Error![4]u64 {
    try checkSegmentAccess(s, va, 32, false);
    const mva = try checkAccessRange(s, va, 32);
    const w0 = try s.m.load(u64, mva);
    const w1 = try s.m.load(u64, maskVa(s.r, mva +% 8));
    const w2 = try s.m.load(u64, maskVa(s.r, mva +% 16));
    const w3 = try s.m.load(u64, maskVa(s.r, mva +% 24));
    return .{ w0, w1, w2, w3 };
}

pub inline fn writeMem256(s: St, va: u64, v: [4]u64) Error!void {
    try checkSegmentAccess(s, va, 32, true);
    const mva = try checkAccessRange(s, va, 32);
    // Both pages (32 bytes span at most two) before any store.
    try probeAccess(s, mva, 32, .write);
    try s.m.store(u64, mva, v[0]);
    try s.m.store(u64, maskVa(s.r, mva +% 8), v[1]);
    try s.m.store(u64, maskVa(s.r, mva +% 16), v[2]);
    try s.m.store(u64, maskVa(s.r, mva +% 24), v[3]);
}

pub fn ill(s: St, raw: u64) Exit {
    @branchHint(.cold);
    s.h.trap = .illegal;
    s.h.trap_val = raw;
    return .trap;
}

pub fn fpe(s: St, code: u64) Exit {
    @branchHint(.cold);
    s.h.trap = .fpe;
    s.h.trap_val = code;
    return .trap;
}

pub fn retiredTrap(h: *const Hart) bool {
    return h.trap == .syscall or h.trap == .entropy or h.trap == .breakpoint or
        (h.trap == .gpf and (h.trap_val >> 63) != 0);
}

pub fn exception(s: St, vector: u8, code: u32, next_rip: ?u64) Exit {
    s.h.trap = .gpf;
    s.h.trap_val = (@as(u64, vector) << 32) | code;
    if (next_rip) |pc| {
        s.h.trap_val |= @as(u64, 1) << 63;
        s.r.rip = pc;
    }
    return .trap;
}

pub fn gpf(s: St) Exit {
    @branchHint(.cold);
    s.h.trap = .gpf;
    s.h.trap_val = 0;
    return .trap;
}

pub fn bp(s: St, next_rip: u64, opcode: u8) Exit {
    @branchHint(.cold);
    s.h.trap = .breakpoint;
    s.h.trap_val = opcode;
    s.r.rip = next_rip;
    return .trap;
}

pub fn misaligned(s: St, addr: u64) Exit {
    @branchHint(.cold);
    s.h.trap = .misaligned;
    s.h.trap_val = addr;
    return .trap;
}

pub fn syscall(s: St, entry_kind: u64) Exit {
    s.h.trap = .syscall;
    s.h.trap_val = entry_kind;
    return .trap;
}

pub fn entropy(s: St, next_rip: u64, dst: u4, size: u8) Exit {
    s.h.trap = .entropy;
    s.h.trap_val = @as(u64, dst) | (@as(u64, size) << 8);
    s.r.rip = next_rip;
    return .trap;
}

pub fn completeEntropy(s: St, value: u64, success: bool) void {
    if (s.h.trap != .entropy) return;
    const dst: u4 = @truncate(s.h.trap_val);
    const size: u8 = @truncate(s.h.trap_val >> 8);
    setGpr(s.r, dst, size, true, if (success) value else 0);
    s.r.rflags = (s.r.rflags & ~(OF | SF | ZF | AF | PF | CF)) | (if (success) CF else @as(u64, 0));
    s.h.trap = .budget;
}
