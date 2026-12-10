// SPDX-License-Identifier: MIT
// Copyright (C) 2026 mizchi
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>

// The SDK's Wasm SIMD helpers (simd.ts). The host copies its input into
// scratch, calls one function, and reads any output back from scratch.
// The build links data from address 16 (--global-base), since a Zig pointer
// may not be 0, and gives the module two pages to hold it.

const Bytes = @Vector(16, u8);
var scratch: [65536]u8 align(16) = undefined;

export fn scratchOffset() usize {
    return @intFromPtr(&scratch);
}

/// 1 when the first `length` bytes are all zero; `length` is whole 64-byte groups.
export fn isZero(length: usize) u32 {
    const group = 4 * @sizeOf(Bytes);
    if (length > scratch.len or length % group != 0) return 0;
    var i: usize = 0;
    while (i < length) : (i += group) {
        const lanes: *const [4]Bytes = @ptrCast(@alignCast(&scratch[i]));
        const any = lanes[0] | lanes[1] | lanes[2] | lanes[3];
        if (@reduce(.Or, any != @as(Bytes, @splat(0)))) return 0;
    }
    return 1;
}

/// Swap red and blue in place. alpha_mask is 0xff000000 for XRGB and 0 for ARGB.
export fn rgba(length: usize, alpha_mask: u32) void {
    const order: @Vector(16, i32) = .{ 2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15 };
    const alpha: Bytes = @bitCast(@as(@Vector(4, u32), @splat(alpha_mask)));
    if (length > scratch.len or length % @sizeOf(Bytes) != 0) return;
    var i: usize = 0;
    while (i < length) : (i += @sizeOf(Bytes)) {
        const lanes: *Bytes = @ptrCast(@alignCast(&scratch[i]));
        lanes.* = @shuffle(u8, lanes.*, undefined, order) | alpha;
    }
}

/// The sum of the big-endian 16-bit words of an Internet checksum, unfolded;
/// an odd last byte is padded with zero.
export fn sum16(length: usize) u32 {
    const Words = @Vector(8, u16);
    // One IPv4 packet's length fits in a 16-bit field, and its sum in u32.
    if (length > 65535) return 0;
    var accum: @Vector(8, u32) = @splat(0);
    var i: usize = 0;
    while (i + @sizeOf(Words) <= length) : (i += @sizeOf(Words)) {
        const lanes: *const Words = @ptrCast(@alignCast(&scratch[i]));
        const shift: @Vector(8, u4) = @splat(8);
        const network = (lanes.* << shift) | (lanes.* >> shift);
        accum += @intCast(network);
    }
    var sum: u32 = @reduce(.Add, accum);
    while (i + 1 < length) : (i += 2) sum += (@as(u32, scratch[i]) << 8) | scratch[i + 1];
    if (i < length) sum += @as(u32, scratch[i]) << 8;
    return sum;
}
