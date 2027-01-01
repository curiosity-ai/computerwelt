// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// A zig program with the ordinary main, whose start looks for the preopened
// directories, and with a function of posix.h's processes: with descriptors
// inherited from 3 on, "/" comes after them, and zig's std has to find it
// there. Run by test/wasi-binfmt.ts:
//   preopen.wasm PATH      prints PATH (from "/"), opened through std, then
//                          "/"'s descriptor
const std = @import("std");

extern "posix_v0" fn start_info(info: *[12]u32, size: u32, known: *u32) i32;

pub fn main(init: std.process.Init) !void {
    const args = try init.minimal.args.toSlice(init.arena.allocator());
    const root = init.preopens.get("/") orelse return error.NoRoot;
    var info: [12]u32 = undefined;
    var known: u32 = 0;
    if (start_info(&info, @sizeOf(@TypeOf(info)), &known) != 0 or root.dir.handle != @as(i32, @bitCast(info[10]))) return error.OtherRoot;
    var buf: [256]u8 = undefined;
    const text = try root.dir.readFile(init.io, args[1], &buf);
    std.debug.print("{s}{d}\n", .{ text, root.dir.handle });
}
