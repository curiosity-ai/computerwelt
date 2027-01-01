// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// Wasm SIMD128 pixel conversions for camera-pixels.ts (BT.601, matching the
// pure-JS formulas).
//
// Build (Zig 0.16.0):
//   zig build-exe js/core/camera-simd.zig -target wasm32-freestanding \
//     -mcpu=generic+simd128 -O ReleaseFast -fstrip --stack 0 -fno-entry \
//     --export=rgba_to_420 --export=rgba_to_yuyv \
//     --export=interleave_uv --export=deinterleave_uv \
//     --export=yuv420_to_yuyv_row \
//     --import-memory --initial-memory=131072 --max-memory=131072 \
//     --global-base=16 -femit-bin=camera-simd.wasm

const U8x8 = @Vector(8, u8);
const U8x16 = @Vector(16, u8);
const U16x8 = @Vector(8, u16);
const I16x8 = @Vector(8, i16);
const Sh8 = @Vector(8, u4);

const EVEN8 = [8]i32{ 0, 2, 4, 6, -1, -3, -5, -7 };
const ODD8 = [8]i32{ 1, 3, 5, 7, -2, -4, -6, -8 };
const ZIP_LO = [16]i32{ 0, -1, 1, -2, 2, -3, 3, -4, 4, -5, 5, -6, 6, -7, 7, -8 };
const ZIP_HI = [16]i32{ 8, -9, 9, -10, 10, -11, 11, -12, 12, -13, 13, -14, 14, -15, 15, -16 };
const UNZIP_EVEN = [16]i32{ 0, 2, 4, 6, 8, 10, 12, 14, -1, -3, -5, -7, -9, -11, -13, -15 };
const UNZIP_ODD = [16]i32{ 1, 3, 5, 7, 9, 11, 13, 15, -2, -4, -6, -8, -10, -12, -14, -16 };

inline fn load16(p: [*]const u8) U8x16 {
    return @as(*align(1) const U8x16, @ptrCast(p)).*;
}

inline fn store16(p: [*]u8, v: U8x16) void {
    @as(*align(1) U8x16, @ptrCast(p)).* = v;
}

inline fn store8(p: [*]u8, v: U8x8) void {
    @as(*align(1) U8x8, @ptrCast(p)).* = v;
}

inline fn load8(p: [*]const u8) U8x8 {
    return @as(*align(1) const U8x8, @ptrCast(p)).*;
}

inline fn loadRgba8(p: [*]const u8) struct { r: U16x8, g: U16x8, b: U16x8 } {
    const v0 = load16(p);
    const v1 = load16(p + 16);
    const r8 = @shuffle(u8, v0, v1, [8]i32{ 0, 4, 8, 12, -1, -5, -9, -13 });
    const g8 = @shuffle(u8, v0, v1, [8]i32{ 1, 5, 9, 13, -2, -6, -10, -14 });
    const b8 = @shuffle(u8, v0, v1, [8]i32{ 2, 6, 10, 14, -3, -7, -11, -15 });
    return .{ .r = r8, .g = g8, .b = b8 };
}

inline fn yVec8(r: U16x8, g: U16x8, b: U16x8) U8x8 {
    const sum = r * @as(U16x8, @splat(66)) + g * @as(U16x8, @splat(129)) + b * @as(U16x8, @splat(25)) + @as(U16x8, @splat(128));
    return @truncate((sum >> @as(Sh8, @splat(8))) + @as(U16x8, @splat(16)));
}

inline fn uVec8(r: U16x8, g: U16x8, b: U16x8) U8x8 {
    const ri: I16x8 = @intCast(r);
    const gi: I16x8 = @intCast(g);
    const bi: I16x8 = @intCast(b);
    const sum = ri * @as(I16x8, @splat(-38)) + gi * @as(I16x8, @splat(-74)) + bi * @as(I16x8, @splat(112)) + @as(I16x8, @splat(128));
    return @truncate(@as(U16x8, @bitCast((sum >> @as(Sh8, @splat(8))) + @as(I16x8, @splat(128)))));
}

inline fn vVec8(r: U16x8, g: U16x8, b: U16x8) U8x8 {
    const ri: I16x8 = @intCast(r);
    const gi: I16x8 = @intCast(g);
    const bi: I16x8 = @intCast(b);
    const sum = ri * @as(I16x8, @splat(112)) + gi * @as(I16x8, @splat(-94)) + bi * @as(I16x8, @splat(-18)) + @as(I16x8, @splat(128));
    return @truncate(@as(U16x8, @bitCast((sum >> @as(Sh8, @splat(8))) + @as(I16x8, @splat(128)))));
}

inline fn yScalar(r: u32, g: u32, b: u32) u8 {
    return @truncate(((66 * r + 129 * g + 25 * b + 128) >> 8) + 16);
}

inline fn uScalar(r: i32, g: i32, b: i32) u8 {
    return @truncate(@as(u32, @bitCast(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128)));
}

inline fn vScalar(r: i32, g: i32, b: i32) u8 {
    return @truncate(@as(u32, @bitCast(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128)));
}

inline fn join8(lo: U8x8, hi: U8x8) U8x16 {
    return @shuffle(u8, lo, hi, [16]i32{ 0, 1, 2, 3, 4, 5, 6, 7, -1, -2, -3, -4, -5, -6, -7, -8 });
}

inline fn zip8(a: U8x8, b: U8x8) U8x16 {
    return @shuffle(u8, a, b, ZIP_LO);
}

inline fn pairAvg2x2(a0: U16x8, a1: U16x8, b0: U16x8, b1: U16x8) U16x8 {
    const s0 = a0 + a1;
    const s1 = b0 + b1;
    const ev = @shuffle(u16, s0, s1, EVEN8);
    const od = @shuffle(u16, s0, s1, ODD8);
    return (ev + od + @as(U16x8, @splat(2))) >> @as(Sh8, @splat(2));
}

inline fn pairAvg2(a: U16x8, b: U16x8) U16x8 {
    // Do floor((x + y) / 2) in full 16-byte U8x16 to avoid LLVM's <8 x i8> replace_lane scalarization.
    const ab: U8x16 = @shuffle(u8, @as(U8x16, @bitCast(a)), @as(U8x16, @bitCast(b)), [16]i32{ 0, 2, 4, 6, 8, 10, 12, 14, -1, -3, -5, -7, -9, -11, -13, -15 });
    const ev = @shuffle(u8, ab, ab, [16]i32{ 0, 2, 4, 6, 8, 10, 12, 14, 0, 2, 4, 6, 8, 10, 12, 14 });
    const od = @shuffle(u8, ab, ab, [16]i32{ 1, 3, 5, 7, 9, 11, 13, 15, 1, 3, 5, 7, 9, 11, 13, 15 });
    const avg = (ev & od) + ((ev ^ od) >> @as(@Vector(16, u3), @splat(1)));
    return @shuffle(u8, avg, avg, [8]i32{ 0, 1, 2, 3, 4, 5, 6, 7 });
}

/// Convert `rows` (even) of RGBA (width x 4 bytes/row, width even) into I420 (planar != 0) or NV12 (planar == 0).
export fn rgba_to_420(in_off: u32, y_off: u32, u_off: u32, v_off: u32, width: u32, rows: u32, planar: u32) void {
    const w4 = width * 4;
    const cw = width >> 1;
    var row: u32 = 0;
    while (row < rows) : (row += 2) {
        const src0: [*]const u8 = @ptrFromInt(in_off + row * w4);
        const src1: [*]const u8 = @ptrFromInt(in_off + (row + 1) * w4);
        const dst_y0: [*]u8 = @ptrFromInt(y_off + row * width);
        const dst_y1: [*]u8 = @ptrFromInt(y_off + (row + 1) * width);
        const crow = row >> 1;
        const dst_u: [*]u8 = @ptrFromInt(u_off + crow * (if (planar != 0) cw else width));
        const dst_v: [*]u8 = @ptrFromInt(v_off + crow * cw);

        var x: u32 = 0;
        while (x + 16 <= width) : (x += 16) {
            const p0a = loadRgba8(src0 + x * 4);
            const p0b = loadRgba8(src0 + (x + 8) * 4);
            const p1a = loadRgba8(src1 + x * 4);
            const p1b = loadRgba8(src1 + (x + 8) * 4);

            store16(dst_y0 + x, join8(yVec8(p0a.r, p0a.g, p0a.b), yVec8(p0b.r, p0b.g, p0b.b)));
            store16(dst_y1 + x, join8(yVec8(p1a.r, p1a.g, p1a.b), yVec8(p1b.r, p1b.g, p1b.b)));

            const rm = pairAvg2x2(p0a.r, p1a.r, p0b.r, p1b.r);
            const gm = pairAvg2x2(p0a.g, p1a.g, p0b.g, p1b.g);
            const bm = pairAvg2x2(p0a.b, p1a.b, p0b.b, p1b.b);
            const u8o = uVec8(rm, gm, bm);
            const v8o = vVec8(rm, gm, bm);

            if (planar != 0) {
                store8(dst_u + (x >> 1), u8o);
                store8(dst_v + (x >> 1), v8o);
            } else {
                store16(dst_u + x, zip8(u8o, v8o));
            }
        }
        while (x < width) : (x += 2) {
            const i = x * 4;
            const r00: u32 = src0[i];
            const g00: u32 = src0[i + 1];
            const b00: u32 = src0[i + 2];
            const r01: u32 = src0[i + 4];
            const g01: u32 = src0[i + 5];
            const b01: u32 = src0[i + 6];
            const r10: u32 = src1[i];
            const g10: u32 = src1[i + 1];
            const b10: u32 = src1[i + 2];
            const r11: u32 = src1[i + 4];
            const g11: u32 = src1[i + 5];
            const b11: u32 = src1[i + 6];
            dst_y0[x] = yScalar(r00, g00, b00);
            dst_y0[x + 1] = yScalar(r01, g01, b01);
            dst_y1[x] = yScalar(r10, g10, b10);
            dst_y1[x + 1] = yScalar(r11, g11, b11);
            const rm: i32 = @intCast((r00 + r01 + r10 + r11 + 2) >> 2);
            const gm: i32 = @intCast((g00 + g01 + g10 + g11 + 2) >> 2);
            const bm: i32 = @intCast((b00 + b01 + b10 + b11 + 2) >> 2);
            if (planar != 0) {
                dst_u[x >> 1] = uScalar(rm, gm, bm);
                dst_v[x >> 1] = vScalar(rm, gm, bm);
            } else {
                dst_u[x] = uScalar(rm, gm, bm);
                dst_u[x + 1] = vScalar(rm, gm, bm);
            }
        }
    }
}

/// Convert `rows` of RGBA (width x 4 bytes/row, width even) into packed YUYV (width x 2 bytes/row).
export fn rgba_to_yuyv(in_off: u32, out_off: u32, width: u32, rows: u32) void {
    const w4 = width * 4;
    const w2 = width * 2;
    var row: u32 = 0;
    while (row < rows) : (row += 1) {
        const src: [*]const u8 = @ptrFromInt(in_off + row * w4);
        const dst: [*]u8 = @ptrFromInt(out_off + row * w2);
        var x: u32 = 0;
        while (x + 16 <= width) : (x += 16) {
            const pa = loadRgba8(src + x * 4);
            const pb = loadRgba8(src + (x + 8) * 4);
            const y_all = join8(yVec8(pa.r, pa.g, pa.b), yVec8(pb.r, pb.g, pb.b));
            const rm = pairAvg2(pa.r, pb.r);
            const gm = pairAvg2(pa.g, pb.g);
            const bm = pairAvg2(pa.b, pb.b);
            const uv = zip8(uVec8(rm, gm, bm), vVec8(rm, gm, bm));
            store16(dst + x * 2, @shuffle(u8, y_all, uv, ZIP_LO));
            store16(dst + x * 2 + 16, @shuffle(u8, y_all, uv, ZIP_HI));
        }
        while (x < width) : (x += 2) {
            const i = x * 4;
            const o = x * 2;
            const r0: u32 = src[i];
            const g0: u32 = src[i + 1];
            const b0: u32 = src[i + 2];
            const r1: u32 = src[i + 4];
            const g1: u32 = src[i + 5];
            const b1: u32 = src[i + 6];
            const r: i32 = @intCast((r0 + r1) >> 1);
            const g: i32 = @intCast((g0 + g1) >> 1);
            const b: i32 = @intCast((b0 + b1) >> 1);
            dst[o] = yScalar(r0, g0, b0);
            dst[o + 1] = uScalar(r, g, b);
            dst[o + 2] = yScalar(r1, g1, b1);
            dst[o + 3] = vScalar(r, g, b);
        }
    }
}

/// Interleave `count` bytes of U and `count` bytes of V into `2 * count` bytes [U0, V0, ...].
export fn interleave_uv(u_off: u32, v_off: u32, out_off: u32, count: u32) void {
    const u: [*]const u8 = @ptrFromInt(u_off);
    const v: [*]const u8 = @ptrFromInt(v_off);
    const dst: [*]u8 = @ptrFromInt(out_off);
    var i: u32 = 0;
    while (i + 16 <= count) : (i += 16) {
        const uv0 = load16(u + i);
        const vv0 = load16(v + i);
        store16(dst + i * 2, @shuffle(u8, uv0, vv0, ZIP_LO));
        store16(dst + i * 2 + 16, @shuffle(u8, uv0, vv0, ZIP_HI));
    }
    while (i < count) : (i += 1) {
        dst[i * 2] = u[i];
        dst[i * 2 + 1] = v[i];
    }
}

/// Deinterleave `2 * count` bytes [U0, V0, ...] into `count` bytes of U and `count` bytes of V.
export fn deinterleave_uv(in_off: u32, u_off: u32, v_off: u32, count: u32) void {
    const src: [*]const u8 = @ptrFromInt(in_off);
    const u: [*]u8 = @ptrFromInt(u_off);
    const v: [*]u8 = @ptrFromInt(v_off);
    var i: u32 = 0;
    while (i + 16 <= count) : (i += 16) {
        const a = load16(src + i * 2);
        const b = load16(src + i * 2 + 16);
        store16(u + i, @shuffle(u8, a, b, UNZIP_EVEN));
        store16(v + i, @shuffle(u8, a, b, UNZIP_ODD));
    }
    while (i < count) : (i += 1) {
        u[i] = src[i * 2];
        v[i] = src[i * 2 + 1];
    }
}

/// Pack one row of Y (`width` bytes, even) and chroma (planar U/V if is_nv12 == 0, else interleaved UV at u_off) into YUYV (`2 * width` bytes).
export fn yuv420_to_yuyv_row(y_off: u32, u_off: u32, v_off: u32, out_off: u32, width: u32, is_nv12: u32) void {
    const y: [*]const u8 = @ptrFromInt(y_off);
    const u: [*]const u8 = @ptrFromInt(u_off);
    const v: [*]const u8 = @ptrFromInt(v_off);
    const dst: [*]u8 = @ptrFromInt(out_off);
    var x: u32 = 0;
    while (x + 16 <= width) : (x += 16) {
        const yv = load16(y + x);
        const uv = if (is_nv12 != 0) load16(u + x) else zip8(load8(u + (x >> 1)), load8(v + (x >> 1)));
        store16(dst + x * 2, @shuffle(u8, yv, uv, ZIP_LO));
        store16(dst + x * 2 + 16, @shuffle(u8, yv, uv, ZIP_HI));
    }
    while (x < width) : (x += 2) {
        const o = x * 2;
        dst[o] = y[x];
        dst[o + 2] = y[x + 1];
        if (is_nv12 != 0) {
            dst[o + 1] = u[x];
            dst[o + 3] = u[x + 1];
        } else {
            dst[o + 1] = u[x >> 1];
            dst[o + 3] = v[x >> 1];
        }
    }
}
