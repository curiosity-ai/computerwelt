// SPDX-License-Identifier: MIT
// Copyright (C) 2026 unkernel contributors

// Wasm SIMD ChaCha20-Poly1305 (RFC 8439) helper for the Tailscale / WireGuard
// client (simd.ts, crypto.ts). The host stages inputs in `scratch`, calls one
// export, and reads the output back from `scratch`. Linked with `--stack 0`
// and `--global-base=16` in two Wasm memory pages (128 KiB); all helpers stay
// register/local-only with zero linear stack usage.
//
// Scratch layout (offset 0..48 header, data starting at 48):
//   [0..32]           32-byte key
//   [32..44]          12-byte nonce
//   [48..48+aad]      AAD
//   [48+aad..+len]    plaintext (seal) or ciphertext (open), transformed in place
//   [48+aad+len..+16] 16-byte Poly1305 tag (written by seal, verified by open)

const U32x4 = @Vector(4, u32);
const U8x16 = @Vector(16, u8);
const AEAD_DATA: usize = 48;

var scratch: [65536]u8 align(16) = undefined;

export fn scratchOffset() usize {
    return @intFromPtr(&scratch);
}

inline fn readU32Le(off: usize) u32 {
    const p: *align(1) const u32 = @ptrCast(&scratch[off]);
    return p.*;
}

inline fn writeU32Le(off: usize, v: u32) void {
    const p: *align(1) u32 = @ptrCast(&scratch[off]);
    p.* = v;
}

inline fn loadVecUnaligned(off: usize) U32x4 {
    const p: *align(1) const U32x4 = @ptrCast(&scratch[off]);
    return p.*;
}

inline fn storeVecUnaligned(off: usize, v: U32x4) void {
    const p: *align(1) U32x4 = @ptrCast(&scratch[off]);
    p.* = v;
}

inline fn rotlV(v: U32x4, comptime n: u5) U32x4 {
    if (n == 16) {
        const b: U8x16 = @bitCast(v);
        const s = @shuffle(u8, b, undefined, @Vector(16, i32){ 2, 3, 0, 1, 6, 7, 4, 5, 10, 11, 8, 9, 14, 15, 12, 13 });
        return @bitCast(s);
    }
    if (n == 8) {
        const b: U8x16 = @bitCast(v);
        const s = @shuffle(u8, b, undefined, @Vector(16, i32){ 3, 0, 1, 2, 7, 4, 5, 6, 11, 8, 9, 10, 15, 12, 13, 14 });
        return @bitCast(s);
    }
    const shl: U32x4 = @splat(n);
    const shr: U32x4 = @splat(32 - @as(u32, n));
    return (v << shl) | (v >> shr);
}

inline fn chachaRowRound(r0: *U32x4, r1: *U32x4, r2: *U32x4, r3: *U32x4) void {
    r0.* +%= r1.*;
    r3.* = rotlV(r3.* ^ r0.*, 16);
    r2.* +%= r3.*;
    r1.* = rotlV(r1.* ^ r2.*, 12);
    r0.* +%= r1.*;
    r3.* = rotlV(r3.* ^ r0.*, 8);
    r2.* +%= r3.*;
    r1.* = rotlV(r1.* ^ r2.*, 7);
}

inline fn chachaBlock1(k0: U32x4, k1: U32x4, ctr: u32, n0: u32, n1: u32, n2: u32, out0: *U32x4, out1: *U32x4, out2: *U32x4, out3: *U32x4) void {
    const c0: U32x4 = .{ 0x61707865, 0x3320646e, 0x79622d32, 0x6b206574 };
    const c3: U32x4 = .{ ctr, n0, n1, n2 };
    var r0 = c0;
    var r1 = k0;
    var r2 = k1;
    var r3 = c3;
    var r: usize = 0;
    while (r < 10) : (r += 1) {
        chachaRowRound(&r0, &r1, &r2, &r3);
        r1 = @shuffle(u32, r1, undefined, @Vector(4, i32){ 1, 2, 3, 0 });
        r2 = @shuffle(u32, r2, undefined, @Vector(4, i32){ 2, 3, 0, 1 });
        r3 = @shuffle(u32, r3, undefined, @Vector(4, i32){ 3, 0, 1, 2 });
        chachaRowRound(&r0, &r1, &r2, &r3);
        r1 = @shuffle(u32, r1, undefined, @Vector(4, i32){ 3, 0, 1, 2 });
        r2 = @shuffle(u32, r2, undefined, @Vector(4, i32){ 2, 3, 0, 1 });
        r3 = @shuffle(u32, r3, undefined, @Vector(4, i32){ 1, 2, 3, 0 });
    }
    out0.* = r0 +% c0;
    out1.* = r1 +% k0;
    out2.* = r2 +% k1;
    out3.* = r3 +% c3;
}

inline fn qr4(a: *U32x4, b: *U32x4, c: *U32x4, d: *U32x4) void {
    a.* +%= b.*;
    d.* = rotlV(d.* ^ a.*, 16);
    c.* +%= d.*;
    b.* = rotlV(b.* ^ c.*, 12);
    a.* +%= b.*;
    d.* = rotlV(d.* ^ a.*, 8);
    c.* +%= d.*;
    b.* = rotlV(b.* ^ c.*, 7);
}

inline fn transposeXor4(off: usize, v0: U32x4, v1: U32x4, v2: U32x4, v3: U32x4) void {
    const t0 = @shuffle(u32, v0, v1, @Vector(4, i32){ 0, 1, -1, -2 });
    const t1 = @shuffle(u32, v2, v3, @Vector(4, i32){ 0, 1, -1, -2 });
    const t2 = @shuffle(u32, v0, v1, @Vector(4, i32){ 2, 3, -3, -4 });
    const t3 = @shuffle(u32, v2, v3, @Vector(4, i32){ 2, 3, -3, -4 });
    const b0 = @shuffle(u32, t0, t1, @Vector(4, i32){ 0, 2, -1, -3 });
    const b1 = @shuffle(u32, t0, t1, @Vector(4, i32){ 1, 3, -2, -4 });
    const b2 = @shuffle(u32, t2, t3, @Vector(4, i32){ 0, 2, -1, -3 });
    const b3 = @shuffle(u32, t2, t3, @Vector(4, i32){ 1, 3, -2, -4 });
    storeVecUnaligned(off, loadVecUnaligned(off) ^ b0);
    storeVecUnaligned(off + 64, loadVecUnaligned(off + 64) ^ b1);
    storeVecUnaligned(off + 128, loadVecUnaligned(off + 128) ^ b2);
    storeVecUnaligned(off + 192, loadVecUnaligned(off + 192) ^ b3);
}

inline fn xorTailWord(off: usize, rem: usize, w: u32) void {
    if (rem > 0) scratch[off] ^= @truncate(w);
    if (rem > 1) scratch[off + 1] ^= @truncate(w >> 8);
    if (rem > 2) scratch[off + 2] ^= @truncate(w >> 16);
    if (rem > 3) scratch[off + 3] ^= @truncate(w >> 24);
}

inline fn xorTailVec(off: usize, rem: usize, v: U32x4) void {
    if (rem == 0) return;
    if (rem >= 16) {
        storeVecUnaligned(off, loadVecUnaligned(off) ^ v);
        return;
    }
    xorTailWord(off, rem, v[0]);
    if (rem > 4) xorTailWord(off + 4, rem - 4, v[1]);
    if (rem > 8) xorTailWord(off + 8, rem - 8, v[2]);
    if (rem > 12) xorTailWord(off + 12, rem - 12, v[3]);
}

noinline fn chachaXorScratch(data_off: usize, len: usize) void {
    const k0 = loadVecUnaligned(0);
    const k1 = loadVecUnaligned(16);
    const n0 = readU32Le(32);
    const n1 = readU32Le(36);
    const n2 = readU32Le(40);
    var pos: usize = 0;
    var ctr: u32 = 1;

    // 4-block vertical SIMD fast path (256 bytes per iteration, zero intra-round shuffles).
    if (len >= 256) {
        const c0: U32x4 = @splat(0x61707865);
        const c1: U32x4 = @splat(0x3320646e);
        const c2: U32x4 = @splat(0x79622d32);
        const c3: U32x4 = @splat(0x6b206574);
        const vk0: U32x4 = @splat(k0[0]);
        const vk1: U32x4 = @splat(k0[1]);
        const vk2: U32x4 = @splat(k0[2]);
        const vk3: U32x4 = @splat(k0[3]);
        const vk4: U32x4 = @splat(k1[0]);
        const vk5: U32x4 = @splat(k1[1]);
        const vk6: U32x4 = @splat(k1[2]);
        const vk7: U32x4 = @splat(k1[3]);
        const vn0: U32x4 = @splat(n0);
        const vn1: U32x4 = @splat(n1);
        const vn2: U32x4 = @splat(n2);
        while (pos + 256 <= len) : (pos += 256) {
            const vctr: U32x4 = .{ ctr, ctr +% 1, ctr +% 2, ctr +% 3 };
            var x0 = c0;
            var x1 = c1;
            var x2 = c2;
            var x3 = c3;
            var x4 = vk0;
            var x5 = vk1;
            var x6 = vk2;
            var x7 = vk3;
            var x8 = vk4;
            var x9 = vk5;
            var x10 = vk6;
            var x11 = vk7;
            var x12 = vctr;
            var x13 = vn0;
            var x14 = vn1;
            var x15 = vn2;
            var r: usize = 0;
            while (r < 10) : (r += 1) {
                qr4(&x0, &x4, &x8, &x12);
                qr4(&x1, &x5, &x9, &x13);
                qr4(&x2, &x6, &x10, &x14);
                qr4(&x3, &x7, &x11, &x15);
                qr4(&x0, &x5, &x10, &x15);
                qr4(&x1, &x6, &x11, &x12);
                qr4(&x2, &x7, &x8, &x13);
                qr4(&x3, &x4, &x9, &x14);
            }
            const o = data_off + pos;
            transposeXor4(o, x0 +% c0, x1 +% c1, x2 +% c2, x3 +% c3);
            transposeXor4(o + 16, x4 +% vk0, x5 +% vk1, x6 +% vk2, x7 +% vk3);
            transposeXor4(o + 32, x8 +% vk4, x9 +% vk5, x10 +% vk6, x11 +% vk7);
            transposeXor4(o + 48, x12 +% vctr, x13 +% vn0, x14 +% vn1, x15 +% vn2);
            ctr +%= 4;
        }
    }

    // 1-block row-SIMD for remaining full 64-byte blocks and final partial block.
    while (pos + 64 <= len) : (pos += 64) {
        var b0: U32x4 = undefined;
        var b1: U32x4 = undefined;
        var b2: U32x4 = undefined;
        var b3: U32x4 = undefined;
        chachaBlock1(k0, k1, ctr, n0, n1, n2, &b0, &b1, &b2, &b3);
        const o = data_off + pos;
        storeVecUnaligned(o, loadVecUnaligned(o) ^ b0);
        storeVecUnaligned(o + 16, loadVecUnaligned(o + 16) ^ b1);
        storeVecUnaligned(o + 32, loadVecUnaligned(o + 32) ^ b2);
        storeVecUnaligned(o + 48, loadVecUnaligned(o + 48) ^ b3);
        ctr +%= 1;
    }
    if (pos < len) {
        var b0: U32x4 = undefined;
        var b1: U32x4 = undefined;
        var b2: U32x4 = undefined;
        var b3: U32x4 = undefined;
        chachaBlock1(k0, k1, ctr, n0, n1, n2, &b0, &b1, &b2, &b3);
        const o = data_off + pos;
        const rem = len - pos;
        xorTailVec(o, rem, b0);
        if (rem > 16) xorTailVec(o + 16, rem - 16, b1);
        if (rem > 32) xorTailVec(o + 32, rem - 32, b2);
        if (rem > 48) xorTailVec(o + 48, rem - 48, b3);
    }
}

const Poly = struct {
    r0: u32,
    r1: u32,
    r2: u32,
    r3: u32,
    r4: u32,
    s1: u32,
    s2: u32,
    s3: u32,
    s4: u32,
    h0: u32 = 0,
    h1: u32 = 0,
    h2: u32 = 0,
    h3: u32 = 0,
    h4: u32 = 0,
    pad0: u32,
    pad1: u32,
    pad2: u32,
    pad3: u32,

    fn init(k0: U32x4, k1: U32x4) Poly {
        const t0 = k0[0];
        const t1 = k0[1];
        const t2 = k0[2];
        const t3 = k0[3];
        const r0 = t0 & 0x03ffffff;
        const r1 = ((t0 >> 26) | (t1 << 6)) & 0x03ffff03;
        const r2 = ((t1 >> 20) | (t2 << 12)) & 0x03ffc0ff;
        const r3 = ((t2 >> 14) | (t3 << 18)) & 0x03f03fff;
        const r4 = (t3 >> 8) & 0x000fffff;
        return .{
            .r0 = r0,
            .r1 = r1,
            .r2 = r2,
            .r3 = r3,
            .r4 = r4,
            .s1 = r1 * 5,
            .s2 = r2 * 5,
            .s3 = r3 * 5,
            .s4 = r4 * 5,
            .pad0 = k1[0],
            .pad1 = k1[1],
            .pad2 = k1[2],
            .pad3 = k1[3],
        };
    }

    inline fn blockWords(self: *Poly, t0: u32, t1: u32, t2: u32, t3: u32) void {
        const h0: u64 = self.h0 + (t0 & 0x03ffffff);
        const h1: u64 = self.h1 + (((t0 >> 26) | (t1 << 6)) & 0x03ffffff);
        const h2: u64 = self.h2 + (((t1 >> 20) | (t2 << 12)) & 0x03ffffff);
        const h3: u64 = self.h3 + (((t2 >> 14) | (t3 << 18)) & 0x03ffffff);
        const h4: u64 = self.h4 + ((t3 >> 8) | (1 << 24));

        const r0: u64 = self.r0;
        const r1: u64 = self.r1;
        const r2: u64 = self.r2;
        const r3: u64 = self.r3;
        const r4: u64 = self.r4;
        const s1: u64 = self.s1;
        const s2: u64 = self.s2;
        const s3: u64 = self.s3;
        const s4: u64 = self.s4;

        const d0 = h0 * r0 + h1 * s4 + h2 * s3 + h3 * s2 + h4 * s1;
        var d1 = h0 * r1 + h1 * r0 + h2 * s4 + h3 * s3 + h4 * s2;
        var d2 = h0 * r2 + h1 * r1 + h2 * r0 + h3 * s4 + h4 * s3;
        var d3 = h0 * r3 + h1 * r2 + h2 * r1 + h3 * r0 + h4 * s4;
        var d4 = h0 * r4 + h1 * r3 + h2 * r2 + h3 * r1 + h4 * r0;

        var c: u64 = d0 >> 26;
        var nh0: u32 = @truncate(d0 & 0x03ffffff);
        d1 += c;
        c = d1 >> 26;
        var nh1: u32 = @truncate(d1 & 0x03ffffff);
        d2 += c;
        c = d2 >> 26;
        const nh2: u32 = @truncate(d2 & 0x03ffffff);
        d3 += c;
        c = d3 >> 26;
        const nh3: u32 = @truncate(d3 & 0x03ffffff);
        d4 += c;
        c = d4 >> 26;
        const nh4: u32 = @truncate(d4 & 0x03ffffff);
        nh0 += @as(u32, @truncate(c)) * 5;
        const c2 = nh0 >> 26;
        nh0 &= 0x03ffffff;
        nh1 += c2;

        self.h0 = nh0;
        self.h1 = nh1;
        self.h2 = nh2;
        self.h3 = nh3;
        self.h4 = nh4;
    }

    inline fn readTailWord(off: usize, rem: usize) u32 {
        var w: u32 = 0;
        if (rem > 0) w |= scratch[off];
        if (rem > 1) w |= @as(u32, scratch[off + 1]) << 8;
        if (rem > 2) w |= @as(u32, scratch[off + 2]) << 16;
        if (rem > 3) w |= @as(u32, scratch[off + 3]) << 24;
        return w;
    }

    inline fn mulScalar(h0: *u64, h1: *u64, h2: *u64, h3: *u64, h4: *u64, r0: u64, r1: u64, r2: u64, r3: u64, r4: u64, s1: u64, s2: u64, s3: u64, s4: u64) void {
        const a0 = h0.*;
        const a1 = h1.*;
        const a2 = h2.*;
        const a3 = h3.*;
        const a4 = h4.*;
        const d0 = a0 * r0 + a1 * s4 + a2 * s3 + a3 * s2 + a4 * s1;
        var d1 = a0 * r1 + a1 * r0 + a2 * s4 + a3 * s3 + a4 * s2;
        var d2 = a0 * r2 + a1 * r1 + a2 * r0 + a3 * s4 + a4 * s3;
        var d3 = a0 * r3 + a1 * r2 + a2 * r1 + a3 * r0 + a4 * s4;
        var d4 = a0 * r4 + a1 * r3 + a2 * r2 + a3 * r1 + a4 * r0;
        var c = d0 >> 26;
        var n0 = d0 & 0x03ffffff;
        d1 += c;
        c = d1 >> 26;
        var n1 = d1 & 0x03ffffff;
        d2 += c;
        c = d2 >> 26;
        const n2 = d2 & 0x03ffffff;
        d3 += c;
        c = d3 >> 26;
        const n3 = d3 & 0x03ffffff;
        d4 += c;
        c = d4 >> 26;
        const n4 = d4 & 0x03ffffff;
        n0 += c * 5;
        const c2 = n0 >> 26;
        n0 &= 0x03ffffff;
        n1 += c2;
        h0.* = n0;
        h1.* = n1;
        h2.* = n2;
        h3.* = n3;
        h4.* = n4;
    }

    inline fn updatePadded(self: *Poly, off: usize, len: usize, comptime fast2way: bool) void {
        var i: usize = 0;
        if (fast2way and len >= 32) {
            // 2-way parallel scalar u64 accumulation using r^2 mod (2^130 - 5).
            const r0: u64 = self.r0;
            const r1: u64 = self.r1;
            const r2: u64 = self.r2;
            const r3: u64 = self.r3;
            const r4: u64 = self.r4;
            const s1: u64 = self.s1;
            const s2: u64 = self.s2;
            const s3: u64 = self.s3;
            const s4: u64 = self.s4;
            var rr0 = r0;
            var rr1 = r1;
            var rr2 = r2;
            var rr3 = r3;
            var rr4 = r4;
            mulScalar(&rr0, &rr1, &rr2, &rr3, &rr4, r0, r1, r2, r3, r4, s1, s2, s3, s4);
            const ss1 = rr1 * 5;
            const ss2 = rr2 * 5;
            const ss3 = rr3 * 5;
            const ss4 = rr4 * 5;

            const a0 = readU32Le(off);
            const a1 = readU32Le(off + 4);
            const a2 = readU32Le(off + 8);
            const a3 = readU32Le(off + 12);
            const b0 = readU32Le(off + 16);
            const b1 = readU32Le(off + 20);
            const b2 = readU32Le(off + 24);
            const b3 = readU32Le(off + 28);
            var e0: u64 = self.h0 + (a0 & 0x03ffffff);
            var e1: u64 = self.h1 + (((a0 >> 26) | (a1 << 6)) & 0x03ffffff);
            var e2: u64 = self.h2 + (((a1 >> 20) | (a2 << 12)) & 0x03ffffff);
            var e3: u64 = self.h3 + (((a2 >> 14) | (a3 << 18)) & 0x03ffffff);
            var e4: u64 = self.h4 + ((a3 >> 8) | (1 << 24));
            var o0: u64 = b0 & 0x03ffffff;
            var o1: u64 = ((b0 >> 26) | (b1 << 6)) & 0x03ffffff;
            var o2: u64 = ((b1 >> 20) | (b2 << 12)) & 0x03ffffff;
            var o3: u64 = ((b2 >> 14) | (b3 << 18)) & 0x03ffffff;
            var o4: u64 = (b3 >> 8) | (1 << 24);
            i = 32;

            while (i + 32 <= len) : (i += 32) {
                mulScalar(&e0, &e1, &e2, &e3, &e4, rr0, rr1, rr2, rr3, rr4, ss1, ss2, ss3, ss4);
                mulScalar(&o0, &o1, &o2, &o3, &o4, rr0, rr1, rr2, rr3, rr4, ss1, ss2, ss3, ss4);
                const p = off + i;
                const x0 = readU32Le(p);
                const x1 = readU32Le(p + 4);
                const x2 = readU32Le(p + 8);
                const x3 = readU32Le(p + 12);
                const y0 = readU32Le(p + 16);
                const y1 = readU32Le(p + 20);
                const y2 = readU32Le(p + 24);
                const y3 = readU32Le(p + 28);
                e0 += x0 & 0x03ffffff;
                e1 += ((x0 >> 26) | (x1 << 6)) & 0x03ffffff;
                e2 += ((x1 >> 20) | (x2 << 12)) & 0x03ffffff;
                e3 += ((x2 >> 14) | (x3 << 18)) & 0x03ffffff;
                e4 += (x3 >> 8) | (1 << 24);
                o0 += y0 & 0x03ffffff;
                o1 += ((y0 >> 26) | (y1 << 6)) & 0x03ffffff;
                o2 += ((y1 >> 20) | (y2 << 12)) & 0x03ffffff;
                o3 += ((y2 >> 14) | (y3 << 18)) & 0x03ffffff;
                o4 += (y3 >> 8) | (1 << 24);
            }

            // Combine: even * r^2 + odd * r.
            mulScalar(&e0, &e1, &e2, &e3, &e4, rr0, rr1, rr2, rr3, rr4, ss1, ss2, ss3, ss4);
            mulScalar(&o0, &o1, &o2, &o3, &o4, r0, r1, r2, r3, r4, s1, s2, s3, s4);
            var h0: u32 = @truncate(e0 + o0);
            var h1: u32 = @truncate(e1 + o1);
            var h2: u32 = @truncate(e2 + o2);
            var h3: u32 = @truncate(e3 + o3);
            var h4: u32 = @truncate(e4 + o4);
            var cc = h0 >> 26;
            h0 &= 0x03ffffff;
            h1 += cc;
            cc = h1 >> 26;
            h1 &= 0x03ffffff;
            h2 += cc;
            cc = h2 >> 26;
            h2 &= 0x03ffffff;
            h3 += cc;
            cc = h3 >> 26;
            h3 &= 0x03ffffff;
            h4 += cc;
            cc = h4 >> 26;
            h4 &= 0x03ffffff;
            h0 += cc * 5;
            cc = h0 >> 26;
            h0 &= 0x03ffffff;
            h1 += cc;
            self.h0 = h0;
            self.h1 = h1;
            self.h2 = h2;
            self.h3 = h3;
            self.h4 = h4;
        }
        while (i + 16 <= len) : (i += 16) {
            const p = off + i;
            self.blockWords(readU32Le(p), readU32Le(p + 4), readU32Le(p + 8), readU32Le(p + 12));
        }
        if (i < len) {
            const p = off + i;
            const rem = len - i;
            const w0 = readTailWord(p, rem);
            const w1 = if (rem > 4) readTailWord(p + 4, rem - 4) else 0;
            const w2 = if (rem > 8) readTailWord(p + 8, rem - 8) else 0;
            const w3 = if (rem > 12) readTailWord(p + 12, rem - 12) else 0;
            self.blockWords(w0, w1, w2, w3);
        }
    }

    inline fn finish(self: *Poly) U32x4 {
        var h0 = self.h0;
        var h1 = self.h1;
        var h2 = self.h2;
        var h3 = self.h3;
        var h4 = self.h4;

        var c = h1 >> 26;
        h1 &= 0x03ffffff;
        h2 += c;
        c = h2 >> 26;
        h2 &= 0x03ffffff;
        h3 += c;
        c = h3 >> 26;
        h3 &= 0x03ffffff;
        h4 += c;
        c = h4 >> 26;
        h4 &= 0x03ffffff;
        h0 += c * 5;
        c = h0 >> 26;
        h0 &= 0x03ffffff;
        h1 += c;

        // g = h + 5 - 2^130; select g when h >= 2^130 - 5 (no borrow).
        var g0 = h0 +% 5;
        c = g0 >> 26;
        g0 &= 0x03ffffff;
        var g1 = h1 +% c;
        c = g1 >> 26;
        g1 &= 0x03ffffff;
        var g2 = h2 +% c;
        c = g2 >> 26;
        g2 &= 0x03ffffff;
        var g3 = h3 +% c;
        c = g3 >> 26;
        g3 &= 0x03ffffff;
        const g4 = h4 +% c -% (1 << 26);

        const mask: u32 = (g4 >> 31) -% 1;
        const nmask = ~mask;
        h0 = (h0 & nmask) | (g0 & mask);
        h1 = (h1 & nmask) | (g1 & mask);
        h2 = (h2 & nmask) | (g2 & mask);
        h3 = (h3 & nmask) | (g3 & mask);
        h4 = (h4 & nmask) | (g4 & mask);

        const w0: u64 = h0 | (h1 << 26);
        const w1: u64 = (h1 >> 6) | (h2 << 20);
        const w2: u64 = (h2 >> 12) | (h3 << 14);
        const w3: u64 = (h3 >> 18) | (h4 << 8);

        var f: u64 = w0 + self.pad0;
        const m0: u32 = @truncate(f);
        f = w1 + self.pad1 + (f >> 32);
        const m1: u32 = @truncate(f);
        f = w2 + self.pad2 + (f >> 32);
        const m2: u32 = @truncate(f);
        f = w3 + self.pad3 + (f >> 32);
        const m3: u32 = @truncate(f);
        return .{ m0, m1, m2, m3 };
    }
};

noinline fn polyAeadTag(aad_len: usize, ct_len: usize) U32x4 {
    const k0 = loadVecUnaligned(0);
    const k1 = loadVecUnaligned(16);
    var b0: U32x4 = undefined;
    var b1: U32x4 = undefined;
    var b2: U32x4 = undefined;
    var b3: U32x4 = undefined;
    chachaBlock1(k0, k1, 0, readU32Le(32), readU32Le(36), readU32Le(40), &b0, &b1, &b2, &b3);
    var p = Poly.init(b0, b1);
    if (aad_len > 0) p.updatePadded(AEAD_DATA, aad_len, false);
    p.updatePadded(AEAD_DATA + aad_len, ct_len, true);
    p.blockWords(@truncate(aad_len), 0, @truncate(ct_len), 0);
    return p.finish();
}

/// ChaCha20-Poly1305 seal in place: encrypts scratch[48+aad..+len] and writes
/// the 16-byte tag at scratch[48+aad+len..+16]. Returns 1 on success, 0 if out of range.
export fn chacha20poly1305Seal(aad_len: usize, pt_len: usize) u32 {
    if (aad_len > scratch.len or pt_len > scratch.len or AEAD_DATA + aad_len + pt_len + 16 > scratch.len) return 0;
    chachaXorScratch(AEAD_DATA + aad_len, pt_len);
    const tag = polyAeadTag(aad_len, pt_len);
    const toff = AEAD_DATA + aad_len + pt_len;
    writeU32Le(toff, tag[0]);
    writeU32Le(toff + 4, tag[1]);
    writeU32Le(toff + 8, tag[2]);
    writeU32Le(toff + 12, tag[3]);
    return 1;
}

/// ChaCha20-Poly1305 open in place: verifies the 16-byte tag at scratch[48+aad+ct..+16]
/// in constant time, and only if valid decrypts scratch[48+aad..+ct]. Returns 1 if valid.
export fn chacha20poly1305Open(aad_len: usize, ct_len: usize) u32 {
    if (aad_len > scratch.len or ct_len > scratch.len or AEAD_DATA + aad_len + ct_len + 16 > scratch.len) return 0;
    const tag = polyAeadTag(aad_len, ct_len);
    const toff = AEAD_DATA + aad_len + ct_len;
    const diff = (tag[0] ^ readU32Le(toff)) |
        (tag[1] ^ readU32Le(toff + 4)) |
        (tag[2] ^ readU32Le(toff + 8)) |
        (tag[3] ^ readU32Le(toff + 12));
    if (diff != 0) return 0;
    chachaXorScratch(AEAD_DATA + aad_len, ct_len);
    return 1;
}
