// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// Wasm SIMD128 pixel conversions for va.ts (BT.601 / BT.709, matching the
// pure-JS formulas).
//
// Build (Zig 0.16.0):
//   zig build-exe graphics/js/va-simd.zig -target wasm32-freestanding \
//     -mcpu=generic+simd128 -O ReleaseFast -fstrip --stack 0 -fno-entry \
//     --export=interleave_uv --export=rgba_to_nv12_va \
//     --export=nv12_to_bgrx \
//     --import-memory --initial-memory=131072 --max-memory=131072 \
//     --global-base=16 -femit-bin=va-simd.wasm

const U8x8 = @Vector(8, u8);
const U8x16 = @Vector(16, u8);
const U16x8 = @Vector(8, u16);
const I16x8 = @Vector(8, i16);
const I32x4 = @Vector(4, i32);
const U32x4 = @Vector(4, u32);
const Sh8 = @Vector(8, u4);
const Sh4 = @Vector(4, u5);

const EVEN8 = [8]i32{ 0, 2, 4, 6, -1, -3, -5, -7 };
const ZIP_LO = [16]i32{ 0, -1, 1, -2, 2, -3, 3, -4, 4, -5, 5, -6, 6, -7, 7, -8 };
const ZIP_HI = [16]i32{ 8, -9, 9, -10, 10, -11, 11, -12, 12, -13, 13, -14, 14, -15, 15, -16 };

inline fn load16(p: [*]const u8) U8x16 {
    return @as(*align(1) const U8x16, @ptrCast(p)).*;
}

inline fn store16(p: [*]u8, v: U8x16) void {
    @as(*align(1) U8x16, @ptrCast(p)).* = v;
}

inline fn store8(p: [*]u8, v: U8x8) void {
    @as(*align(1) U8x8, @ptrCast(p)).* = v;
}

inline fn loadRgba8(p: [*]const u8) struct { r: U16x8, g: U16x8, b: U16x8 } {
    const v0 = load16(p);
    const v1 = load16(p + 16);
    const r8 = @shuffle(u8, v0, v1, [8]i32{ 0, 4, 8, 12, -1, -5, -9, -13 });
    const g8 = @shuffle(u8, v0, v1, [8]i32{ 1, 5, 9, 13, -2, -6, -10, -14 });
    const b8 = @shuffle(u8, v0, v1, [8]i32{ 2, 6, 10, 14, -3, -7, -11, -15 });
    return .{ .r = r8, .g = g8, .b = b8 };
}

inline fn join8(lo: U8x8, hi: U8x8) U8x16 {
    return @shuffle(u8, lo, hi, [16]i32{ 0, 1, 2, 3, 4, 5, 6, 7, -1, -2, -3, -4, -5, -6, -7, -8 });
}

inline fn zip8(a: U8x8, b: U8x8) U8x16 {
    return @shuffle(u8, a, b, ZIP_LO);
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

inline fn yVec8C(r: U16x8, g: U16x8, b: U16x8, yr: u16, yg: u16, yb: u16) U8x8 {
    const sum = r * @as(U16x8, @splat(yr)) + g * @as(U16x8, @splat(yg)) + b * @as(U16x8, @splat(yb)) + @as(U16x8, @splat(128));
    return @truncate((sum >> @as(Sh8, @splat(8))) + @as(U16x8, @splat(16)));
}

inline fn cVec8C(r: U16x8, g: U16x8, b: U16x8, cr: i16, cg: i16, cb: i16) U8x8 {
    const ri: I16x8 = @intCast(r);
    const gi: I16x8 = @intCast(g);
    const bi: I16x8 = @intCast(b);
    const sum = ri * @as(I16x8, @splat(cr)) + gi * @as(I16x8, @splat(cg)) + bi * @as(I16x8, @splat(cb)) + @as(I16x8, @splat(128));
    return @truncate(@as(U16x8, @bitCast((sum >> @as(Sh8, @splat(8))) + @as(I16x8, @splat(128)))));
}

/// Convert `rows` of tightly packed RGBA (width * 4 bytes/row) into tightly packed
/// Y (width bytes/row) and point-sampled NV12 UV (even rows, even columns; ((width + 1) >> 1) * 2 bytes/row),
/// bit-for-bit identical to va.ts frameToNv12() for BT.601 (bt709 == 0) and BT.709 (bt709 != 0).
export fn rgba_to_nv12_va(in_off: u32, y_off: u32, uv_off: u32, width: u32, rows: u32, bt709: u32) void {
    const yr: u16 = if (bt709 != 0) 47 else 66;
    const yg: u16 = if (bt709 != 0) 157 else 129;
    const yb: u16 = if (bt709 != 0) 16 else 25;
    const ur: i16 = if (bt709 != 0) -26 else -38;
    const ug: i16 = if (bt709 != 0) -87 else -74;
    const ub: i16 = 112;
    const vg: i16 = if (bt709 != 0) -102 else -94;
    const vb: i16 = if (bt709 != 0) -10 else -18;
    const w4 = width * 4;
    const uv_stride = ((width + 1) >> 1) * 2;
    var row: u32 = 0;
    while (row < rows) : (row += 1) {
        const src: [*]const u8 = @ptrFromInt(in_off + row * w4);
        const dst_y: [*]u8 = @ptrFromInt(y_off + row * width);
        const even_row = (row & 1) == 0;
        const dst_uv: [*]u8 = @ptrFromInt(uv_off + (row >> 1) * uv_stride);
        var x: u32 = 0;
        if (even_row) {
            while (x + 16 <= width) : (x += 16) {
                const pa = loadRgba8(src + x * 4);
                const pb = loadRgba8(src + (x + 8) * 4);
                store16(dst_y + x, join8(yVec8C(pa.r, pa.g, pa.b, yr, yg, yb), yVec8C(pb.r, pb.g, pb.b, yr, yg, yb)));
                const re = @shuffle(u16, pa.r, pb.r, EVEN8);
                const ge = @shuffle(u16, pa.g, pb.g, EVEN8);
                const be = @shuffle(u16, pa.b, pb.b, EVEN8);
                store16(dst_uv + x, zip8(cVec8C(re, ge, be, ur, ug, ub), cVec8C(re, ge, be, ub, vg, vb)));
            }
            while (x < width) : (x += 1) {
                const i = x * 4;
                const r: i32 = src[i];
                const g: i32 = src[i + 1];
                const b: i32 = src[i + 2];
                dst_y[x] = @truncate(@as(u32, @intCast(((@as(i32, yr) * r + @as(i32, yg) * g + @as(i32, yb) * b + 128) >> 8) + 16)));
                if ((x & 1) == 0) {
                    dst_uv[x] = @truncate(@as(u32, @bitCast(((@as(i32, ur) * r + @as(i32, ug) * g + @as(i32, ub) * b + 128) >> 8) + 128)));
                    dst_uv[x + 1] = @truncate(@as(u32, @bitCast(((@as(i32, ub) * r + @as(i32, vg) * g + @as(i32, vb) * b + 128) >> 8) + 128)));
                }
            }
        } else {
            while (x + 16 <= width) : (x += 16) {
                const pa = loadRgba8(src + x * 4);
                const pb = loadRgba8(src + (x + 8) * 4);
                store16(dst_y + x, join8(yVec8C(pa.r, pa.g, pa.b, yr, yg, yb), yVec8C(pb.r, pb.g, pb.b, yr, yg, yb)));
            }
            while (x < width) : (x += 1) {
                const i = x * 4;
                const r: u32 = src[i];
                const g: u32 = src[i + 1];
                const b: u32 = src[i + 2];
                dst_y[x] = @truncate(((@as(u32, yr) * r + @as(u32, yg) * g + @as(u32, yb) * b + 128) >> 8) + 16);
            }
        }
    }
}

inline fn clamp255(v: I32x4) U32x4 {
    const cl: I32x4 = @max(@min(v, @as(I32x4, @splat(255))), @as(I32x4, @splat(0)));
    return @bitCast(cl);
}

inline fn storeU32x4(p: [*]u8, v: U32x4) void {
    @as(*align(1) U32x4, @ptrCast(p)).* = v;
}

inline fn satScalar(v: i32) u8 {
    const s = v >> 20;
    return if (s <= 0) 0 else if (s >= 255) 255 else @intCast(s);
}

/// Convert `rows` of tightly packed NV12 (`count` pixels/row; Y at y_off,
/// interleaved CbCr at uv_off with stride `((count + 1) & ~1)`) to tightly
/// packed BGRX (B, G, R, 255) at out_off using Q20 fixed-point coefficients.
export fn nv12_to_bgrx(
    y_off: u32,
    uv_off: u32,
    out_off: u32,
    count: u32,
    rows: u32,
    cy: i32,
    y_bias: i32,
    cbu: i32,
    cgu: i32,
    cgv: i32,
    crv: i32,
) void {
    const uv_stride = (count + 1) & ~@as(u32, 1);
    const out_stride = count * 4;
    const v_cy: I32x4 = @splat(cy);
    const v_bias: I32x4 = @splat(y_bias);
    const v_cbu: I32x4 = @splat(cbu);
    const v_cgu: I32x4 = @splat(cgu);
    const v_cgv: I32x4 = @splat(cgv);
    const v_crv: I32x4 = @splat(crv);
    const v_128: I32x4 = @splat(128);
    const sh20: Sh4 = @splat(20);
    const sh8: Sh4 = @splat(8);
    const sh16: Sh4 = @splat(16);
    const alpha32: U32x4 = @splat(0xff000000);
    const zero16: U8x16 = @splat(0);

    var row: u32 = 0;
    while (row < rows) : (row += 1) {
        const yp: [*]const u8 = @ptrFromInt(y_off + row * count);
        const uvp: [*]const u8 = @ptrFromInt(uv_off + (row >> 1) * uv_stride);
        const dst: [*]u8 = @ptrFromInt(out_off + row * out_stride);
        var x: u32 = 0;
        while (x + 16 <= count) : (x += 16) {
            const y16 = load16(yp + x);
            const c16 = load16(uvp + x);
            inline for (0..4) |g| {
                const off = g * 4;
                const yv: I32x4 = @bitCast(@shuffle(u8, y16, zero16, [16]i32{
                    off, -1, -1, -1, off + 1, -1, -1, -1, off + 2, -1, -1, -1, off + 3, -1, -1, -1,
                }));
                const cb: I32x4 = @as(I32x4, @bitCast(@shuffle(u8, c16, zero16, [16]i32{
                    off, -1, -1, -1, off, -1, -1, -1, off + 2, -1, -1, -1, off + 2, -1, -1, -1,
                }))) - v_128;
                const cr: I32x4 = @as(I32x4, @bitCast(@shuffle(u8, c16, zero16, [16]i32{
                    off + 1, -1, -1, -1, off + 1, -1, -1, -1, off + 3, -1, -1, -1, off + 3, -1, -1, -1,
                }))) - v_128;
                const yy = yv * v_cy + v_bias;
                const bv = clamp255((yy + cb * v_cbu) >> sh20);
                const gv = clamp255((yy - cb * v_cgu - cr * v_cgv) >> sh20);
                const rv = clamp255((yy + cr * v_crv) >> sh20);
                storeU32x4(dst + (x + off) * 4, bv | (gv << sh8) | (rv << sh16) | alpha32);
            }
        }
        while (x < count) : (x += 1) {
            const ci = x & ~@as(u32, 1);
            const yy = @as(i32, yp[x]) * cy + y_bias;
            const u = @as(i32, uvp[ci]) - 128;
            const v = @as(i32, uvp[ci + 1]) - 128;
            const o = x * 4;
            dst[o] = satScalar(yy + u * cbu);
            dst[o + 1] = satScalar(yy - u * cgu - v * cgv);
            dst[o + 2] = satScalar(yy + v * crv);
            dst[o + 3] = 255;
        }
    }
}
