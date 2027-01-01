// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
const std = @import("std");
const c = @import("state.zig");
const d = @import("decode.zig");
const core = @import("../cpu/core.zig");

pub inline fn mxcsrRm(mxcsr: u32) u32 {
    return switch ((mxcsr >> 13) & 3) {
        0 => c.fpu.RNE,
        1 => c.fpu.RDN,
        2 => c.fpu.RUP,
        else => c.fpu.RTZ,
    };
}

inline fn daz32(mxcsr: u32, x: u32) u32 {
    if ((mxcsr & (1 << 6)) != 0 and (x & 0x7f80_0000) == 0) return x & 0x8000_0000;
    return x;
}

inline fn daz64(mxcsr: u32, x: u64) u64 {
    if ((mxcsr & (1 << 6)) != 0 and (x & 0x7ff0_0000_0000_0000) == 0) return x & 0x8000_0000_0000_0000;
    return x;
}

pub fn input32(r: *c.Regs, x: u32) u32 {
    if ((x & 0x7f80_0000) == 0 and (x & 0x007f_ffff) != 0 and (r.mxcsr & (1 << 6)) == 0) r.mxcsr |= 2;
    return daz32(r.mxcsr, x);
}

pub fn input64(r: *c.Regs, x: u64) u64 {
    if ((x & 0x7ff0_0000_0000_0000) == 0 and (x & 0x000f_ffff_ffff_ffff) != 0 and (r.mxcsr & (1 << 6)) == 0) r.mxcsr |= 2;
    return daz64(r.mxcsr, x);
}

inline fn ftz32(mxcsr: u32, x: u32, fl: *u32) u32 {
    if ((mxcsr & (1 << 15)) != 0 and (x & 0x7f80_0000) == 0 and (x & 0x7f_ffff) != 0) {
        fl.* |= c.fpu.UF | c.fpu.NX;
        return x & 0x8000_0000;
    }
    return x;
}

inline fn ftz64(mxcsr: u32, x: u64, fl: *u32) u64 {
    if ((mxcsr & (1 << 15)) != 0 and (x & 0x7ff0_0000_0000_0000) == 0 and (x & 0x000f_ffff_ffff_ffff) != 0) {
        fl.* |= c.fpu.UF | c.fpu.NX;
        return x & 0x8000_0000_0000_0000;
    }
    return x;
}

pub inline fn mergeMxcsr(r: *c.Regs, fl: u32) void {
    var m: u32 = 0;
    if ((fl & c.fpu.NV) != 0) m |= 1 << 0;
    if ((fl & c.fpu.DZ) != 0) m |= 1 << 2;
    if ((fl & c.fpu.OF) != 0) m |= 1 << 3;
    if ((fl & c.fpu.UF) != 0) m |= 1 << 4;
    if ((fl & c.fpu.NX) != 0) m |= 1 << 5;
    // Unmasked overflow reports #O without that lane's precision condition.
    if ((m & 8) != 0 and (r.mxcsr & (1 << 10)) == 0) m &= ~@as(u32, 0x20);
    r.mxcsr |= m;
}

pub fn f32Op(r: *c.Regs, a0: u32, b0: u32, comptime op: enum { add, sub, mul, div }) u32 {
    const a = daz32(r.mxcsr, a0);
    const b = daz32(r.mxcsr, b0);
    var fl: u32 = 0;
    if (c.fpu.F32.isNan(a) or c.fpu.F32.isNan(b)) {
        if (c.fpu.F32.isSnan(a) or c.fpu.F32.isSnan(b)) fl |= c.fpu.NV;
        mergeMxcsr(r, fl);
        return if (c.fpu.F32.isNan(a)) (a | 0x0040_0000) else (b | 0x0040_0000);
    }
    if (op != .div or (b & 0x7fff_ffff) != 0) {
        _ = input32(r, a0);
        _ = input32(r, b0);
    }
    const rm = mxcsrRm(r.mxcsr);
    const res = switch (op) {
        .add => c.fpu.F32.add(a, b, rm, &fl),
        .sub => c.fpu.F32.sub(a, b, rm, &fl),
        .mul => c.fpu.F32.mul(a, b, rm, &fl),
        .div => c.fpu.F32.div(a, b, rm, &fl),
    };
    const final = ftz32(r.mxcsr, if (c.fpu.F32.isNan(res)) @as(u32, 0xffc0_0000) else res, &fl);
    mergeMxcsr(r, fl);
    return final;
}

pub fn f64Op(r: *c.Regs, a0: u64, b0: u64, comptime op: enum { add, sub, mul, div }) u64 {
    const a = daz64(r.mxcsr, a0);
    const b = daz64(r.mxcsr, b0);
    var fl: u32 = 0;
    if (c.fpu.F64.isNan(a) or c.fpu.F64.isNan(b)) {
        if (c.fpu.F64.isSnan(a) or c.fpu.F64.isSnan(b)) fl |= c.fpu.NV;
        mergeMxcsr(r, fl);
        return if (c.fpu.F64.isNan(a)) (a | 0x0008_0000_0000_0000) else (b | 0x0008_0000_0000_0000);
    }
    if (op != .div or (b & 0x7fff_ffff_ffff_ffff) != 0) {
        _ = input64(r, a0);
        _ = input64(r, b0);
    }
    const rm = mxcsrRm(r.mxcsr);
    const res = switch (op) {
        .add => c.fpu.F64.add(a, b, rm, &fl),
        .sub => c.fpu.F64.sub(a, b, rm, &fl),
        .mul => c.fpu.F64.mul(a, b, rm, &fl),
        .div => c.fpu.F64.div(a, b, rm, &fl),
    };
    const final = ftz64(r.mxcsr, if (c.fpu.F64.isNan(res)) @as(u64, 0xfff8_0000_0000_0000) else res, &fl);
    mergeMxcsr(r, fl);
    return final;
}

pub fn f32Sqrt(r: *c.Regs, a0: u32) u32 {
    const a = daz32(r.mxcsr, a0);
    var fl: u32 = 0;
    if (c.fpu.F32.isNan(a)) {
        if (c.fpu.F32.isSnan(a)) fl |= c.fpu.NV;
        mergeMxcsr(r, fl);
        return a | 0x0040_0000;
    }
    _ = input32(r, a0);
    const res = c.fpu.F32.sqrt(a, mxcsrRm(r.mxcsr), &fl);
    const final = ftz32(r.mxcsr, if (c.fpu.F32.isNan(res)) @as(u32, 0xffc0_0000) else res, &fl);
    mergeMxcsr(r, fl);
    return final;
}

pub fn f64Sqrt(r: *c.Regs, a0: u64) u64 {
    const a = daz64(r.mxcsr, a0);
    var fl: u32 = 0;
    if (c.fpu.F64.isNan(a)) {
        if (c.fpu.F64.isSnan(a)) fl |= c.fpu.NV;
        mergeMxcsr(r, fl);
        return a | 0x0008_0000_0000_0000;
    }
    _ = input64(r, a0);
    const res = c.fpu.F64.sqrt(a, mxcsrRm(r.mxcsr), &fl);
    const final = ftz64(r.mxcsr, if (c.fpu.F64.isNan(res)) @as(u64, 0xfff8_0000_0000_0000) else res, &fl);
    mergeMxcsr(r, fl);
    return final;
}

pub fn f32MinMax(r: *c.Regs, a0: u32, b0: u32, is_max: bool) u32 {
    const a = daz32(r.mxcsr, a0);
    const b = daz32(r.mxcsr, b0);
    if (c.fpu.F32.isNan(a) or c.fpu.F32.isNan(b)) {
        r.mxcsr |= 1;
        return b;
    }
    _ = input32(r, a0);
    _ = input32(r, b0);
    const fa: f32 = @bitCast(a);
    const fb: f32 = @bitCast(b);
    if (fa == 0 and fb == 0) return b;
    if (is_max) return if (fa > fb) a else b;
    return if (fa < fb) a else b;
}

pub fn f64MinMax(r: *c.Regs, a0: u64, b0: u64, is_max: bool) u64 {
    const a = daz64(r.mxcsr, a0);
    const b = daz64(r.mxcsr, b0);
    if (c.fpu.F64.isNan(a) or c.fpu.F64.isNan(b)) {
        r.mxcsr |= 1;
        return b;
    }
    _ = input64(r, a0);
    _ = input64(r, b0);
    const fa: f64 = @bitCast(a);
    const fb: f64 = @bitCast(b);
    if (fa == 0 and fb == 0) return b;
    if (is_max) return if (fa > fb) a else b;
    return if (fa < fb) a else b;
}

pub fn f32Cmp(r: *c.Regs, a0: u32, b0: u32, pred: u5) bool {
    const a = daz32(r.mxcsr, a0);
    const b = daz32(r.mxcsr, b0);
    const unord = c.fpu.F32.isNan(a) or c.fpu.F32.isNan(b);
    const sig = switch (pred) {
        0, 3, 4, 7, 8, 11, 12, 15, 17, 18, 21, 22, 25, 26, 29, 30 => false,
        else => true,
    };
    if (unord) {
        if (sig or c.fpu.F32.isSnan(a) or c.fpu.F32.isSnan(b)) r.mxcsr |= 1;
        return switch (pred) {
            3, 4, 5, 6, 8, 9, 10, 15, 19, 20, 21, 22, 24, 25, 26, 31 => true,
            else => false,
        };
    }
    _ = input32(r, a0);
    _ = input32(r, b0);
    const fa: f32 = @bitCast(a);
    const fb: f32 = @bitCast(b);
    return switch (pred & 7) {
        0 => fa == fb,
        1 => fa < fb,
        2 => fa <= fb,
        3 => false,
        4 => fa != fb,
        5 => !(fa < fb),
        6 => !(fa <= fb),
        7 => true,
        else => unreachable,
    };
}

pub fn f64Cmp(r: *c.Regs, a0: u64, b0: u64, pred: u5) bool {
    const a = daz64(r.mxcsr, a0);
    const b = daz64(r.mxcsr, b0);
    const unord = c.fpu.F64.isNan(a) or c.fpu.F64.isNan(b);
    const sig = switch (pred) {
        0, 3, 4, 7, 8, 11, 12, 15, 17, 18, 21, 22, 25, 26, 29, 30 => false,
        else => true,
    };
    if (unord) {
        if (sig or c.fpu.F64.isSnan(a) or c.fpu.F64.isSnan(b)) r.mxcsr |= 1;
        return switch (pred) {
            3, 4, 5, 6, 8, 9, 10, 15, 19, 20, 21, 22, 24, 25, 26, 31 => true,
            else => false,
        };
    }
    _ = input64(r, a0);
    _ = input64(r, b0);
    const fa: f64 = @bitCast(a);
    const fb: f64 = @bitCast(b);
    return switch (pred & 7) {
        0 => fa == fb,
        1 => fa < fb,
        2 => fa <= fb,
        3 => false,
        4 => fa != fb,
        5 => !(fa < fb),
        6 => !(fa <= fb),
        7 => true,
        else => unreachable,
    };
}

pub fn f32Fma(r: *c.Regs, a0: u32, b0: u32, c0: u32) u32 {
    const a = daz32(r.mxcsr, a0);
    const b = daz32(r.mxcsr, b0);
    const cv = daz32(r.mxcsr, c0);
    var fl: u32 = 0;
    if (c.fpu.F32.isNan(a) or c.fpu.F32.isNan(b) or c.fpu.F32.isNan(cv)) {
        if (c.fpu.F32.isSnan(a) or c.fpu.F32.isSnan(b) or c.fpu.F32.isSnan(cv)) fl |= c.fpu.NV;
        mergeMxcsr(r, fl);
        if (c.fpu.F32.isNan(a)) return a | 0x0040_0000;
        if (c.fpu.F32.isNan(b)) return b | 0x0040_0000;
        return cv | 0x0040_0000;
    }
    _ = input32(r, a0);
    _ = input32(r, b0);
    _ = input32(r, c0);
    const res = c.fpu.F32.fma(a, b, cv, mxcsrRm(r.mxcsr), &fl);
    const final = ftz32(r.mxcsr, if (c.fpu.F32.isNan(res)) @as(u32, 0xffc0_0000) else res, &fl);
    mergeMxcsr(r, fl);
    return final;
}

pub fn f64Fma(r: *c.Regs, a0: u64, b0: u64, c0: u64) u64 {
    const a = daz64(r.mxcsr, a0);
    const b = daz64(r.mxcsr, b0);
    const cv = daz64(r.mxcsr, c0);
    var fl: u32 = 0;
    if (c.fpu.F64.isNan(a) or c.fpu.F64.isNan(b) or c.fpu.F64.isNan(cv)) {
        if (c.fpu.F64.isSnan(a) or c.fpu.F64.isSnan(b) or c.fpu.F64.isSnan(cv)) fl |= c.fpu.NV;
        mergeMxcsr(r, fl);
        if (c.fpu.F64.isNan(a)) return a | 0x0008_0000_0000_0000;
        if (c.fpu.F64.isNan(b)) return b | 0x0008_0000_0000_0000;
        return cv | 0x0008_0000_0000_0000;
    }
    _ = input64(r, a0);
    _ = input64(r, b0);
    _ = input64(r, c0);
    const res = c.fpu.F64.fma(a, b, cv, mxcsrRm(r.mxcsr), &fl);
    const final = ftz64(r.mxcsr, if (c.fpu.F64.isNan(res)) @as(u64, 0xfff8_0000_0000_0000) else res, &fl);
    mergeMxcsr(r, fl);
    return final;
}

pub fn f32ToInt(r: *c.Regs, a0: u32, rm: u32, comptime bits: u7) u64 {
    const a = daz32(r.mxcsr, a0);
    var fl: u32 = 0;
    if (c.fpu.F32.isNan(a) or (a & 0x7fff_ffff) == 0x7f80_0000) {
        r.mxcsr |= 1;
        return if (bits == 32) 0x8000_0000 else 0x8000_0000_0000_0000;
    }
    const v = c.fpu.F32.toInt(a, rm, true, bits, &fl);
    mergeMxcsr(r, fl);
    if ((fl & c.fpu.NV) != 0) return if (bits == 32) 0x8000_0000 else 0x8000_0000_0000_0000;
    return if (bits == 32) v & 0xffff_ffff else v;
}

pub fn f64ToInt(r: *c.Regs, a0: u64, rm: u32, comptime bits: u7) u64 {
    const a = daz64(r.mxcsr, a0);
    var fl: u32 = 0;
    if (c.fpu.F64.isNan(a) or (a & 0x7fff_ffff_ffff_ffff) == 0x7ff0_0000_0000_0000) {
        r.mxcsr |= 1;
        return if (bits == 32) 0x8000_0000 else 0x8000_0000_0000_0000;
    }
    const v = c.fpu.F64.toInt(a, rm, true, bits, &fl);
    mergeMxcsr(r, fl);
    if ((fl & c.fpu.NV) != 0) return if (bits == 32) 0x8000_0000 else 0x8000_0000_0000_0000;
    return if (bits == 32) v & 0xffff_ffff else v;
}

pub fn f16ToF32(r: *c.Regs, a: u16) u32 {
    var fl: u32 = 0;
    if (c.fpu.F16.isNan(a)) {
        if (c.fpu.F16.isSnan(a)) fl |= c.fpu.NV;
        mergeMxcsr(r, fl);
        const s: u32 = if ((a & 0x8000) != 0) 0x8000_0000 else 0;
        return s | 0x7fc0_0000 | (@as(u32, a & 0x03ff) << 13);
    }
    const res = c.fpu.F32.fromOther(u16, a, c.fpu.RNE, &fl);
    mergeMxcsr(r, fl);
    return res;
}

pub fn f32ToF16(r: *c.Regs, a0: u32, imm: u8) u16 {
    const a = daz32(r.mxcsr, a0);
    var fl: u32 = 0;
    if (c.fpu.F32.isNan(a)) {
        if (c.fpu.F32.isSnan(a)) fl |= c.fpu.NV;
        mergeMxcsr(r, fl);
        const s: u16 = if ((a & 0x8000_0000) != 0) 0x8000 else 0;
        return s | 0x7e00 | @as(u16, @truncate((a >> 13) & 0x03ff));
    }
    const rm: u32 = if ((imm & 4) != 0) mxcsrRm(r.mxcsr) else switch (imm & 3) {
        0 => c.fpu.RNE,
        1 => c.fpu.RDN,
        2 => c.fpu.RUP,
        else => c.fpu.RTZ,
    };
    _ = input32(r, a0);
    const res = c.fpu.F16.fromOther(u32, a, rm, &fl);
    mergeMxcsr(r, fl);
    return res;
}

pub fn round32(r: *c.Regs, a0: u32, rm: u32, exact: bool) u32 {
    const a = daz32(r.mxcsr, a0);
    if (c.fpu.F32.isNan(a)) {
        if (c.fpu.F32.isSnan(a)) r.mxcsr |= 1;
        return a | 0x0040_0000;
    }
    var fl: u32 = 0;
    const result = c.fpu.F32.roundInt(a, rm, exact, &fl);
    mergeMxcsr(r, fl);
    return result;
}

pub fn round64(r: *c.Regs, a0: u64, rm: u32, exact: bool) u64 {
    const a = daz64(r.mxcsr, a0);
    if (c.fpu.F64.isNan(a)) {
        if (c.fpu.F64.isSnan(a)) r.mxcsr |= 1;
        return a | 0x0008_0000_0000_0000;
    }
    var fl: u32 = 0;
    const result = c.fpu.F64.roundInt(a, rm, exact, &fl);
    mergeMxcsr(r, fl);
    return result;
}

pub fn aesEnc(state_in: [2]u64, rk: [2]u64, last: bool) [2]u64 {
    var bytes: [16]u8 = undefined;
    std.mem.writeInt(u64, bytes[0..8], state_in[0], .little);
    std.mem.writeInt(u64, bytes[8..16], state_in[1], .little);
    const shifted = [16]u8{
        core.aes.sbox[bytes[0]],  core.aes.sbox[bytes[5]],  core.aes.sbox[bytes[10]], core.aes.sbox[bytes[15]],
        core.aes.sbox[bytes[4]],  core.aes.sbox[bytes[9]],  core.aes.sbox[bytes[14]], core.aes.sbox[bytes[3]],
        core.aes.sbox[bytes[8]],  core.aes.sbox[bytes[13]], core.aes.sbox[bytes[2]],  core.aes.sbox[bytes[7]],
        core.aes.sbox[bytes[12]], core.aes.sbox[bytes[1]],  core.aes.sbox[bytes[6]],  core.aes.sbox[bytes[11]],
    };
    var out: [16]u8 = undefined;
    for (0..4) |col| {
        const w = std.mem.readInt(u32, shifted[col * 4 ..][0..4], .little);
        const mw = if (last) w else core.aes.mixColumn(w);
        std.mem.writeInt(u32, out[col * 4 ..][0..4], mw, .little);
    }
    return .{
        std.mem.readInt(u64, out[0..8], .little) ^ rk[0],
        std.mem.readInt(u64, out[8..16], .little) ^ rk[1],
    };
}

pub fn aesDec(state_in: [2]u64, rk: [2]u64, last: bool) [2]u64 {
    var bytes: [16]u8 = undefined;
    std.mem.writeInt(u64, bytes[0..8], state_in[0], .little);
    std.mem.writeInt(u64, bytes[8..16], state_in[1], .little);
    const shifted = [16]u8{
        core.aes.inv_sbox[bytes[0]],  core.aes.inv_sbox[bytes[13]], core.aes.inv_sbox[bytes[10]], core.aes.inv_sbox[bytes[7]],
        core.aes.inv_sbox[bytes[4]],  core.aes.inv_sbox[bytes[1]],  core.aes.inv_sbox[bytes[14]], core.aes.inv_sbox[bytes[11]],
        core.aes.inv_sbox[bytes[8]],  core.aes.inv_sbox[bytes[5]],  core.aes.inv_sbox[bytes[2]],  core.aes.inv_sbox[bytes[15]],
        core.aes.inv_sbox[bytes[12]], core.aes.inv_sbox[bytes[9]],  core.aes.inv_sbox[bytes[6]],  core.aes.inv_sbox[bytes[3]],
    };
    var out: [16]u8 = undefined;
    for (0..4) |col| {
        const w = std.mem.readInt(u32, shifted[col * 4 ..][0..4], .little);
        const mw = if (last) w else core.aes.invMixColumn(w);
        std.mem.writeInt(u32, out[col * 4 ..][0..4], mw, .little);
    }
    return .{
        std.mem.readInt(u64, out[0..8], .little) ^ rk[0],
        std.mem.readInt(u64, out[8..16], .little) ^ rk[1],
    };
}

pub fn aesImc(src: [2]u64) [2]u64 {
    var b: [16]u8 = undefined;
    std.mem.writeInt(u64, b[0..8], src[0], .little);
    std.mem.writeInt(u64, b[8..16], src[1], .little);
    var out: [16]u8 = undefined;
    for (0..4) |col| {
        const w = std.mem.readInt(u32, b[col * 4 ..][0..4], .little);
        std.mem.writeInt(u32, out[col * 4 ..][0..4], core.aes.invMixColumn(w), .little);
    }
    return .{
        std.mem.readInt(u64, out[0..8], .little),
        std.mem.readInt(u64, out[8..16], .little),
    };
}

pub fn aesKeygenAssist(src: [2]u64, rcon: u8) [2]u64 {
    const subWord = struct {
        fn f(w: u32) u32 {
            return @as(u32, core.aes.sbox[@as(u8, @truncate(w))]) |
                (@as(u32, core.aes.sbox[@as(u8, @truncate(w >> 8))]) << 8) |
                (@as(u32, core.aes.sbox[@as(u8, @truncate(w >> 16))]) << 16) |
                (@as(u32, core.aes.sbox[@as(u8, @truncate(w >> 24))]) << 24);
        }
    }.f;
    const x1: u32 = @truncate(src[0] >> 32);
    const x3: u32 = @truncate(src[1] >> 32);
    const w0 = subWord(x1);
    const w1 = std.math.rotr(u32, w0, 8) ^ @as(u32, rcon);
    const w2 = subWord(x3);
    const w3 = std.math.rotr(u32, w2, 8) ^ @as(u32, rcon);
    return .{
        @as(u64, w0) | (@as(u64, w1) << 32),
        @as(u64, w2) | (@as(u64, w3) << 32),
    };
}

pub fn pclmul(a: [2]u64, b: [2]u64, imm: u8) [2]u64 {
    const va = a[@intCast(imm & 1)];
    const vb = b[@intCast((imm >> 4) & 1)];
    return .{ core.bitmanip.clmul(va, vb), core.bitmanip.clmulh(va, vb) };
}

pub fn sha1Rnds4(dst: [2]u64, src: [2]u64, imm: u8) [2]u64 {
    var a: u32 = @truncate(dst[1] >> 32);
    var b: u32 = @truncate(dst[1]);
    var cc: u32 = @truncate(dst[0] >> 32);
    var dd: u32 = @truncate(dst[0]);
    var ee: u32 = 0;
    const w = [4]u32{
        @truncate(src[1] >> 32),
        @truncate(src[1]),
        @truncate(src[0] >> 32),
        @truncate(src[0]),
    };
    const func_id = imm & 3;
    for (0..4) |i| {
        const f: u32 = switch (func_id) {
            0 => (b & cc) | ((~b) & dd),
            1, 3 => b ^ cc ^ dd,
            2 => (b & cc) | (b & dd) | (cc & dd),
            else => unreachable,
        };
        const k: u32 = switch (func_id) {
            0 => 0x5a82_7999,
            1 => 0x6ed9_eba1,
            2 => 0x8f1b_bcdc,
            3 => 0xca62_c1d6,
            else => unreachable,
        };
        const next_a = f +% std.math.rotl(u32, a, 5) +% w[i] +% k +% ee;
        ee = dd;
        dd = cc;
        cc = std.math.rotl(u32, b, 30);
        b = a;
        a = next_a;
    }
    return .{
        @as(u64, dd) | (@as(u64, cc) << 32),
        @as(u64, b) | (@as(u64, a) << 32),
    };
}

pub fn sha1Nexte(dst: [2]u64, src: [2]u64) [2]u64 {
    const e: u32 = @truncate(dst[1] >> 32);
    const s3: u32 = @truncate(src[1] >> 32);
    const s2: u32 = @truncate(src[1]);
    const s1: u32 = @truncate(src[0] >> 32);
    const s0: u32 = @truncate(src[0]);
    const r3 = s3 +% std.math.rotl(u32, e, 30);
    return .{
        @as(u64, s0) | (@as(u64, s1) << 32),
        @as(u64, s2) | (@as(u64, r3) << 32),
    };
}

pub fn sha1Msg1(dst: [2]u64, src: [2]u64) [2]u64 {
    const dv = [4]u32{ @truncate(dst[0]), @truncate(dst[0] >> 32), @truncate(dst[1]), @truncate(dst[1] >> 32) };
    const s = [4]u32{ @truncate(src[0]), @truncate(src[0] >> 32), @truncate(src[1]), @truncate(src[1] >> 32) };
    return .{
        @as(u64, dv[0] ^ s[2]) | (@as(u64, dv[1] ^ s[3]) << 32),
        @as(u64, dv[2] ^ dv[0]) | (@as(u64, dv[3] ^ dv[1]) << 32),
    };
}

pub fn sha1Msg2(dst: [2]u64, src: [2]u64) [2]u64 {
    const dv = [4]u32{ @truncate(dst[0]), @truncate(dst[0] >> 32), @truncate(dst[1]), @truncate(dst[1] >> 32) };
    const s = [4]u32{ @truncate(src[0]), @truncate(src[0] >> 32), @truncate(src[1]), @truncate(src[1] >> 32) };
    const e3 = std.math.rotl(u32, dv[3] ^ s[2], 1);
    const e2 = std.math.rotl(u32, dv[2] ^ s[1], 1);
    const e1 = std.math.rotl(u32, dv[1] ^ s[0], 1);
    const e0 = std.math.rotl(u32, dv[0] ^ e3, 1);
    return .{
        @as(u64, e0) | (@as(u64, e1) << 32),
        @as(u64, e2) | (@as(u64, e3) << 32),
    };
}

pub fn sha256Rnds2(dst: [2]u64, src: [2]u64, xmm0: [2]u64) [2]u64 {
    var a: u32 = @truncate(src[1] >> 32);
    var b: u32 = @truncate(src[1]);
    var e: u32 = @truncate(src[0] >> 32);
    var f: u32 = @truncate(src[0]);
    var cc: u32 = @truncate(dst[1] >> 32);
    var dd: u32 = @truncate(dst[1]);
    var g: u32 = @truncate(dst[0] >> 32);
    var h: u32 = @truncate(dst[0]);
    const wk = [2]u32{ @truncate(xmm0[0]), @truncate(xmm0[0] >> 32) };
    for (0..2) |i| {
        const ch = (e & f) ^ ((~e) & g);
        const maj = (a & b) ^ (a & cc) ^ (b & cc);
        const s0 = std.math.rotr(u32, a, 2) ^ std.math.rotr(u32, a, 13) ^ std.math.rotr(u32, a, 22);
        const s1 = std.math.rotr(u32, e, 6) ^ std.math.rotr(u32, e, 11) ^ std.math.rotr(u32, e, 25);
        const t1 = h +% s1 +% ch +% wk[i];
        const t2 = s0 +% maj;
        h = g;
        g = f;
        f = e;
        e = dd +% t1;
        dd = cc;
        cc = b;
        b = a;
        a = t1 +% t2;
    }
    return .{
        @as(u64, f) | (@as(u64, e) << 32),
        @as(u64, b) | (@as(u64, a) << 32),
    };
}

pub fn sha256Msg1(dst: [2]u64, src: [2]u64) [2]u64 {
    const dv = [4]u32{ @truncate(dst[0]), @truncate(dst[0] >> 32), @truncate(dst[1]), @truncate(dst[1] >> 32) };
    const s0: u32 = @truncate(src[0]);
    const w_in = [4]u32{ dv[1], dv[2], dv[3], s0 };
    var out: [4]u32 = undefined;
    for (0..4) |i| {
        const sig0 = std.math.rotr(u32, w_in[i], 7) ^ std.math.rotr(u32, w_in[i], 18) ^ (w_in[i] >> 3);
        out[i] = dv[i] +% sig0;
    }
    return .{
        @as(u64, out[0]) | (@as(u64, out[1]) << 32),
        @as(u64, out[2]) | (@as(u64, out[3]) << 32),
    };
}

pub fn sha256Msg2(dst: [2]u64, src: [2]u64) [2]u64 {
    const dv = [4]u32{ @truncate(dst[0]), @truncate(dst[0] >> 32), @truncate(dst[1]), @truncate(dst[1] >> 32) };
    const s2: u32 = @truncate(src[1]);
    const s3: u32 = @truncate(src[1] >> 32);
    const sig1 = struct {
        fn f(x: u32) u32 {
            return std.math.rotr(u32, x, 17) ^ std.math.rotr(u32, x, 19) ^ (x >> 10);
        }
    }.f;
    const w0 = dv[0] +% sig1(s2);
    const w1 = dv[1] +% sig1(s3);
    const w2 = dv[2] +% sig1(w0);
    const w3 = dv[3] +% sig1(w1);
    return .{
        @as(u64, w0) | (@as(u64, w1) << 32),
        @as(u64, w2) | (@as(u64, w3) << 32),
    };
}

// 8-, 16- and 32-bit lanes of a vector as four qwords.
inline fn lane32(v: [4]u64, i: usize) u32 {
    return @truncate(v[i >> 1] >> @intCast((i & 1) * 32));
}

inline fn setLane32(v: *[4]u64, i: usize, val: u32) void {
    const sh: u6 = @intCast((i & 1) * 32);
    v[i >> 1] = (v[i >> 1] & ~(@as(u64, 0xffff_ffff) << sh)) | (@as(u64, val) << sh);
}

inline fn lane16(v: [4]u64, i: usize) u16 {
    return @truncate(v[i >> 2] >> @intCast((i & 3) * 16));
}

inline fn setLane16(v: *[4]u64, i: usize, val: u16) void {
    const sh: u6 = @intCast((i & 3) * 16);
    v[i >> 2] = (v[i >> 2] & ~(@as(u64, 0xffff) << sh)) | (@as(u64, val) << sh);
}

inline fn lane8(v: [4]u64, i: usize) u8 {
    return @truncate(v[i >> 3] >> @intCast((i & 7) * 8));
}

/// DPPS of 128-bit lane `lane` of a and b into `out`.
pub fn dpps(r: *c.Regs, a: [4]u64, b: [4]u64, imm: u8, lane: usize, out: *[4]u64) void {
    var prod: [4]u32 = @splat(0);
    for (0..4) |i| {
        if ((imm & (@as(u8, 0x10) << @intCast(i))) != 0) prod[i] = f32Op(r, lane32(a, lane * 4 + i), lane32(b, lane * 4 + i), .mul);
    }
    const sum = f32Op(r, f32Op(r, prod[0], prod[1], .add), f32Op(r, prod[2], prod[3], .add), .add);
    for (0..4) |i| setLane32(out, lane * 4 + i, if ((imm & (@as(u8, 1) << @intCast(i))) != 0) sum else 0);
}

/// DPPD into the low 128 bits of `out`.
pub fn dppd(r: *c.Regs, a: [4]u64, b: [4]u64, imm: u8, out: *[4]u64) void {
    const p0 = if ((imm & 0x10) != 0) f64Op(r, a[0], b[0], .mul) else @as(u64, 0);
    const p1 = if ((imm & 0x20) != 0) f64Op(r, a[1], b[1], .mul) else @as(u64, 0);
    const sum = f64Op(r, p0, p1, .add);
    out[0] = if ((imm & 1) != 0) sum else 0;
    out[1] = if ((imm & 2) != 0) sum else 0;
}

/// MPSADBW of the first `nlanes` 128-bit lanes.
pub fn mpsadbw(a: [4]u64, b: [4]u64, imm: u8, nlanes: usize) [4]u64 {
    var out: [4]u64 = @splat(0);
    for (0..nlanes) |lane| {
        const ctrl = imm >> @as(u3, @intCast(lane * 3));
        const ao = lane * 16 + ((ctrl >> 2) & 1) * 4;
        const bo = lane * 16 + (ctrl & 3) * 4;
        for (0..8) |i| {
            var sum: u16 = 0;
            for (0..4) |j| {
                const x = lane8(a, ao + i + j);
                const y = lane8(b, bo + j);
                sum += @max(x, y) - @min(x, y);
            }
            setLane16(&out, lane * 8 + i, sum);
        }
    }
    return out;
}

/// PHMINPOSUW.
pub fn phminpos(b: [4]u64) [4]u64 {
    var min: u16 = 0xffff;
    var pos: u64 = 0;
    for (0..8) |i| {
        const val = lane16(b, i);
        if (val < min) {
            min = val;
            pos = i;
        }
    }
    return .{ @as(u64, min) | (pos << 16), 0, 0, 0 };
}

/// `w`: REX.W/VEX.W (64-bit lengths and index; never in i386).
pub fn pcmpStr(r: *c.Regs, dst: [2]u64, src: [2]u64, imm: u8, explicit_len: bool, ret_mask: bool, w: bool) void {
    const is_16 = (imm & 1) != 0;
    const is_signed = (imm & 2) != 0;
    const agg = (imm >> 2) & 3;
    const pol = (imm >> 4) & 3;
    const out_sel = (imm & 64) != 0;
    const n_lanes: usize = if (is_16) 8 else 16;

    const getElem = struct {
        fn f(v: [2]u64, idx: usize, w16: bool, sgn: bool) i32 {
            const word = v[idx >> (if (w16) 2 else 3)];
            const sh: u6 = @intCast((idx & (if (w16) @as(usize, 3) else @as(usize, 7))) * (if (w16) @as(usize, 16) else @as(usize, 8)));
            const raw = word >> sh;
            if (w16) {
                const u: u16 = @truncate(raw);
                return if (sgn) @as(i16, @bitCast(u)) else u;
            }
            const u: u8 = @truncate(raw);
            return if (sgn) @as(i8, @bitCast(u)) else u;
        }
    }.f;

    var len_a: usize = n_lanes;
    var len_b: usize = n_lanes;
    if (explicit_len) {
        const ra: i64 = if (w) @bitCast(r.gpr[c.RAX]) else @as(i32, @bitCast(@as(u32, @truncate(r.gpr[c.RAX]))));
        const rd: i64 = if (w) @bitCast(r.gpr[c.RDX]) else @as(i32, @bitCast(@as(u32, @truncate(r.gpr[c.RDX]))));
        const abs_a: u64 = if (ra < 0) 0 -% @as(u64, @bitCast(ra)) else @bitCast(ra);
        const abs_b: u64 = if (rd < 0) 0 -% @as(u64, @bitCast(rd)) else @bitCast(rd);
        len_a = @min(n_lanes, abs_a);
        len_b = @min(n_lanes, abs_b);
    } else {
        for (0..n_lanes) |i| {
            if (getElem(dst, i, is_16, false) == 0) {
                len_a = i;
                break;
            }
        }
        for (0..n_lanes) |i| {
            if (getElem(src, i, is_16, false) == 0) {
                len_b = i;
                break;
            }
        }
    }

    var int_res1: u16 = 0;
    switch (agg) {
        0 => {
            for (0..len_b) |j| {
                const bv = getElem(src, j, is_16, is_signed);
                for (0..len_a) |i| {
                    if (getElem(dst, i, is_16, is_signed) == bv) {
                        int_res1 |= @as(u16, 1) << @intCast(j);
                        break;
                    }
                }
            }
        },
        1 => {
            for (0..len_b) |j| {
                const bv = getElem(src, j, is_16, is_signed);
                var k: usize = 0;
                while (k + 1 < len_a) : (k += 2) {
                    const lo = getElem(dst, k, is_16, is_signed);
                    const hi = getElem(dst, k + 1, is_16, is_signed);
                    if (bv >= lo and bv <= hi) {
                        int_res1 |= @as(u16, 1) << @intCast(j);
                        break;
                    }
                }
            }
        },
        2 => {
            for (0..n_lanes) |i| {
                if (i >= len_a and i >= len_b) {
                    int_res1 |= @as(u16, 1) << @intCast(i);
                } else if (i < len_a and i < len_b and getElem(dst, i, is_16, is_signed) == getElem(src, i, is_16, is_signed)) {
                    int_res1 |= @as(u16, 1) << @intCast(i);
                }
            }
        },
        3 => {
            for (0..n_lanes) |j| {
                var match = true;
                // The SDM aggregation ends at the vector boundary, allowing a
                // matching prefix there. Invalid A elements force true; valid
                // A paired with invalid B forces false (SDM Vol. 2, 4.1.6).
                for (0..n_lanes - j) |i| {
                    if (i >= len_a) continue;
                    if (j + i >= len_b or getElem(dst, i, is_16, is_signed) != getElem(src, j + i, is_16, is_signed)) {
                        match = false;
                        break;
                    }
                }
                if (match) int_res1 |= @as(u16, 1) << @intCast(j);
            }
        },
        else => unreachable,
    }

    const full_mask: u16 = if (n_lanes == 16) 0xffff else 0xff;
    const valid_b_mask: u16 = if (len_b == 16) 0xffff else (@as(u16, 1) << @intCast(len_b)) - 1;
    var int_res2: u16 = switch (pol) {
        0 => int_res1,
        1 => (~int_res1) & full_mask,
        2 => int_res1,
        3 => ((~int_res1) & valid_b_mask) | (int_res1 & ~valid_b_mask & full_mask),
        else => unreachable,
    };
    int_res2 &= full_mask;

    if (ret_mask) {
        if (out_sel) {
            if (is_16) {
                var lo: u64 = 0;
                var hi: u64 = 0;
                for (0..4) |i| {
                    if ((int_res2 & (@as(u16, 1) << @intCast(i))) != 0) lo |= @as(u64, 0xffff) << @intCast(i * 16);
                    if ((int_res2 & (@as(u16, 1) << @intCast(i + 4))) != 0) hi |= @as(u64, 0xffff) << @intCast(i * 16);
                }
                r.ymm[0][0] = lo;
                r.ymm[0][1] = hi;
            } else {
                var lo: u64 = 0;
                var hi: u64 = 0;
                for (0..8) |i| {
                    if ((int_res2 & (@as(u16, 1) << @intCast(i))) != 0) lo |= @as(u64, 0xff) << @intCast(i * 8);
                    if ((int_res2 & (@as(u16, 1) << @intCast(i + 8))) != 0) hi |= @as(u64, 0xff) << @intCast(i * 8);
                }
                r.ymm[0][0] = lo;
                r.ymm[0][1] = hi;
            }
        } else {
            r.ymm[0][0] = int_res2;
            r.ymm[0][1] = 0;
        }
    } else {
        const idx: u64 = if (int_res2 == 0) n_lanes else if (out_sel) (15 - @as(u64, @clz(int_res2))) else @as(u64, @ctz(int_res2));
        c.setGpr(r, c.RCX, if (w) 64 else 32, true, idx);
    }

    var f = r.rflags & ~(c.CF | c.ZF | c.SF | c.OF | c.AF | c.PF);
    if (int_res2 != 0) f |= c.CF;
    if (len_b < n_lanes) f |= c.ZF;
    if (len_a < n_lanes) f |= c.SF;
    if ((int_res2 & 1) != 0) f |= c.OF;
    r.rflags = f;
}

/// RCPPS/RSQRTPS on one lane (`rcp`: RCP): the exactly rounded reciprocal
/// (square root), with denormal inputs as signed zero and tiny results
/// flushed, independently of DAZ/FTZ. They never update the MXCSR flags.
pub fn approx(v: u32, rcp: bool) u32 {
    const sign = v & 0x8000_0000;
    const mag = v & 0x7fff_ffff;
    if (mag > 0x7f80_0000) return v | 0x0040_0000;
    if (mag < 0x0080_0000) return sign | 0x7f80_0000;
    if (!rcp and sign != 0) return 0xffc0_0000;
    if (mag == 0x7f80_0000) return sign;
    const fv: f32 = @bitCast(v);
    const res: f32 = if (rcp) 1.0 / fv else 1.0 / @sqrt(fv);
    const bits: u32 = @bitCast(res);
    return if ((bits & 0x7fff_ffff) < 0x0080_0000) sign else bits;
}
