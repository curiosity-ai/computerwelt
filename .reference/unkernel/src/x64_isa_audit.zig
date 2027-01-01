// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
//! Offline decoding/dispatch audit of independently generated Intel XED forms.
//! A recognized dispatch is not evidence that its semantics are correct.
const std = @import("std");
const d = @import("x64/decode.zig");
const c = @import("x64/state.zig");
const Machine = @import("x64/jit/tests.zig").Machine;

const Reader = struct {
    bytes: [15]u8 = @splat(0),
    pos: usize = 0,
    pub fn next(self: *@This()) d.DecodeError!u8 {
        if (self.pos >= 15) return error.TooLong;
        defer self.pos += 1;
        return self.bytes[self.pos];
    }
    pub fn peek(self: *@This()) d.DecodeError!u8 {
        if (self.pos >= 15) return error.TooLong;
        return self.bytes[self.pos];
    }
};

pub fn main(init: std.process.Init) !u8 {
    const args = try init.minimal.args.toSlice(init.arena.allocator());
    if (args.len != 2) return error.ExpectedEncodingTsv;
    const text = try std.Io.Dir.cwd().readFileAlloc(init.io, args[1], init.gpa, .limited(256 << 20));
    defer init.gpa.free(text);
    var machines = [_]Machine{ try Machine.init(init.gpa, false), try Machine.init(init.gpa, true) };
    defer for (&machines) |*m| m.deinit();
    for (&machines) |*m| {
        var va: u64 = 0x20000;
        while (va <= 0x41000) : (va += 4096) _ = m.mapPage(va, 2 | 4);
        _ = m.mapPage(0x10000, 2 | 4 | 8);
    }
    const stdout = std.Io.File.stdout();
    var lines = std.mem.splitScalar(u8, text, '\n');
    var count: usize = 0;
    var decode_errors: usize = 0;
    var length_errors: usize = 0;
    var ud_candidates: usize = 0;
    while (lines.next()) |line| {
        if (line.len == 0) continue;
        var fields: [10][]const u8 = undefined;
        var split = std.mem.splitScalar(u8, line, '\t');
        for (&fields) |*field| field.* = split.next() orelse return error.BadEncodingTsv;
        const compat = std.mem.eql(u8, fields[0], "32");
        const length = try std.fmt.parseInt(u8, fields[1], 10);
        var reader: Reader = .{};
        if (fields[2].len != length * 2 or length > 15) return error.BadEncodingTsv;
        for (0..length) |i| reader.bytes[i] = try std.fmt.parseInt(u8, fields[2][i * 2 ..][0..2], 16);
        count += 1;
        const insn = d.decode(&reader, compat) catch |err| {
            decode_errors += 1;
            var buf: [2048]u8 = undefined;
            try stdout.writeStreamingAll(init.io, try std.fmt.bufPrint(&buf, "decode_error:{s}\t{s}\n", .{ @errorName(err), line }));
            continue;
        };
        if (insn.len != length) {
            length_errors += 1;
            var buf: [2048]u8 = undefined;
            try stdout.writeStreamingAll(init.io, try std.fmt.bufPrint(&buf, "length_error:{d}\t{s}\n", .{ insn.len, line }));
            continue;
        }
        const m = &machines[@intFromBool(compat)];
        m.regs = .{};
        m.cpu.priv.hart = .{};
        m.cpu.priv.smc = 0;
        if (compat) {
            m.regs.is_compat = 1;
            m.regs.cs = 0x23;
            m.regs.ds = 0x2b;
            m.regs.es = 0x2b;
            const segments = @import("x64/segment.zig");
            _ = segments.load(&m.regs, 0, 0x2b);
            _ = segments.load(&m.regs, 1, 0x23);
            _ = segments.load(&m.regs, 2, 0x2b);
            _ = segments.load(&m.regs, 3, 0x2b);
        }
        @memset(&m.regs.gpr, 0x20000);
        m.regs.gpr[c.RCX] = 2;
        m.regs.gpr[c.RDX] = 0;
        m.regs.gpr[c.RSP] = 0x40800;
        m.regs.rip = 0x10000;
        m.code(0x10000, &reader.bytes);
        const s: c.St = .{ .r = &m.regs, .h = &m.cpu.priv.hart, .m = m.cpu };
        const result = d.execInsn(s, insn, @as(u64, 0x10000) + length);
        const status: []const u8 = if (result) |exit| switch (exit) {
            .next => "dispatched",
            .jump => "control_transfer",
            .trap => switch (s.h.trap) {
                .illegal => blk: {
                    if (std.mem.startsWith(u8, fields[3], "UD") or std.mem.eql(u8, fields[3], "RSM") or (compat and (std.mem.eql(u8, fields[3], "SYSCALL") or std.mem.eql(u8, fields[3], "SYSRET")))) break :blk "intentional_ud";
                    ud_candidates += 1;
                    break :blk "ud_candidate";
                },
                .gpf => "gpf_unvalidated",
                .fpe => "fpe_unvalidated",
                .entropy => "entropy_request",
                .syscall => "syscall_request",
                else => "trap_unvalidated",
            },
        } else |err| switch (err) {
            error.PageFault => "page_fault_unvalidated",
            error.GeneralProtection => "gpf_unvalidated",
            error.StackSegment => "ss_unvalidated",
            error.AlignmentCheck => "ac_unvalidated",
        };
        var buf: [2048]u8 = undefined;
        try stdout.writeStreamingAll(init.io, try std.fmt.bufPrint(&buf, "{s}\t{s}\n", .{ status, line }));
    }
    var buf: [256]u8 = undefined;
    try stdout.writeStreamingAll(init.io, try std.fmt.bufPrint(&buf, "# representatives={d} decode_errors={d} length_errors={d} ud_candidates={d}\n", .{ count, decode_errors, length_errors, ud_candidates }));
    return if (decode_errors + length_errors + ud_candidates != 0) 1 else 0;
}
