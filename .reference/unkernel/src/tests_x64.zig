// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
const std = @import("std");
const kw = @import("kw_h");
const c = @import("x64/state.zig");
const d = @import("x64/decode.zig");
const ctrl = @import("x64/ctrl.zig");
const x87 = @import("x64/x87.zig");
const xrun = @import("x64/run.zig");
const kwemu = @import("emu/kwemu.zig");

const SliceReader = struct {
    buf: []const u8,
    pos: usize = 0,

    pub fn next(self: *SliceReader) d.DecodeError!u8 {
        if (self.pos >= self.buf.len) return error.CrossPage;
        const b = self.buf[self.pos];
        self.pos += 1;
        return b;
    }

    pub fn peek(self: *SliceReader) d.DecodeError!u8 {
        if (self.pos >= self.buf.len) return error.CrossPage;
        return self.buf[self.pos];
    }
};

test "x64 decode: 64-bit REX vs 32-bit INC/DEC r32" {
    const bytes = [_]u8{ 0x40, 0x01, 0xc0 };
    var r64: SliceReader = .{ .buf = &bytes };
    const i64_d = try d.decode(&r64, false);
    try std.testing.expectEqual(@as(u8, 3), i64_d.len);
    try std.testing.expect(i64_d.has_rex);
    try std.testing.expectEqual(@as(u8, 0x01), i64_d.op);

    var r32: SliceReader = .{ .buf = &bytes };
    const i32_d = try d.decode(&r32, true);
    try std.testing.expectEqual(@as(u8, 1), i32_d.len);
    try std.testing.expect(!i32_d.has_rex);
    try std.testing.expectEqual(@as(u8, 0x40), i32_d.op);
}

test "x64 decode: 32-bit LDS vs VEX C5" {
    const lds_bytes = [_]u8{ 0xc5, 0x05, 0x10, 0x20, 0x30, 0x40 };
    var r_lds: SliceReader = .{ .buf = &lds_bytes };
    const i_lds = try d.decode(&r_lds, true);
    try std.testing.expect(!i_lds.is_vex);
    try std.testing.expectEqual(@as(u8, 0xc5), i_lds.op);
    try std.testing.expectEqual(@as(u8, 6), i_lds.len);

    const vex_bytes = [_]u8{ 0xc5, 0xfc, 0x58, 0xc1 };
    var r_vex: SliceReader = .{ .buf = &vex_bytes };
    const i_vex = try d.decode(&r_vex, true);
    try std.testing.expect(i_vex.is_vex);
    try std.testing.expectEqual(@as(u1, 1), i_vex.vex_l);
    try std.testing.expectEqual(@as(u8, 0x58), i_vex.op);
}

/// The set masks of the default block table and of the one a grown cache has.
const set_masks = [_]u32{ kwemu.Layout.of(kwemu.cpu_size).set_mask, kwemu.Layout.of(kwemu.cpu_size_max).set_mask };

test "x64 blockSet: bit 63 isolates 32-bit and 64-bit keys" {
    const pc: u64 = 0x401000;
    for (set_masks) |mask| {
        const s64 = kwemu.blockSetOf(mask, true, pc);
        const s32 = kwemu.blockSetOf(mask, true, pc | (@as(u64, 1) << 63));
        try std.testing.expect(s64 != s32);
    }
}

test "x64 blockSet: an x86 block never shares a set with the A64 block of its pc" {
    for (set_masks) |mask| {
        var pc: u64 = 0x400000;
        while (pc < 0x480000) : (pc += 4) {
            const key = pc | (@as(u64, 1) << 63);
            try std.testing.expect(kwemu.blockSetOf(mask, true, pc) != kwemu.blockSetOf(mask, false, pc));
            try std.testing.expect(kwemu.blockSetOf(mask, true, key) != kwemu.blockSetOf(mask, false, key));
        }
    }
}

test "x64 x87: extF80 basic arithmetic and rounding" {
    var sw: u16 = 0;
    const one: x87.F80 = .{ .sig = 0x8000_0000_0000_0000, .exp = 0x3fff };
    const three: x87.F80 = .{ .sig = 0xc000_0000_0000_0000, .exp = 0x4000 };
    const third_dn = x87.div80(one, three, 64, c.fpu.RDN, &sw);
    const third_up = x87.div80(one, three, 64, c.fpu.RUP, &sw);
    try std.testing.expectEqual(third_dn.sig + 1, third_up.sig);
    try std.testing.expect((sw & 0x20) != 0);
}

test "x64 consistentIsa: dependency closure" {
    const no_xsave = c.implemented & ~c.featureBit(.xsave);
    const res = c.consistentIsa(no_xsave);
    try std.testing.expect((res & c.featureBit(.avx)) == 0);
    try std.testing.expect((res & c.featureBit(.avx2)) == 0);
    try std.testing.expect((res & c.featureBit(.fma)) == 0);
}

fn testSlot(mem: []align(4096) u8, root: u64, va: u64, next_frame: *u64) *u64 {
    const pa_base: u64 = 0x8000_0000;
    var t = root;
    var level: u6 = 3;
    while (level > 0) : (level -= 1) {
        const tbl: *[512]u64 = @ptrCast(@alignCast(mem.ptr + @as(usize, @intCast(t - pa_base))));
        const e = &tbl[@intCast((va >> (12 + 9 * level)) & 511)];
        if (e.* & 1 == 0) {
            const f = pa_base + next_frame.*;
            next_frame.* += 4096;
            e.* = ((f >> 12) << 10) | 1;
        }
        t = (e.* >> 10) << 12;
    }
    const leaf_tbl: *[512]u64 = @ptrCast(@alignCast(mem.ptr + @as(usize, @intCast(t - pa_base))));
    return &leaf_tbl[@intCast((va >> 12) & 511)];
}

test "x64 cross-page fault precision and single-byte page end" {
    const pa_base: u64 = 0x8000_0000;
    const mem = try std.heap.page_allocator.alignedAlloc(u8, .fromByteUnits(4096), 256 * 1024);
    defer std.heap.page_allocator.free(mem);
    @memset(mem, 0);
    const cpu_buf = try std.testing.allocator.alignedAlloc(u8, .fromByteUnits(8), kwemu.cpu_size);
    defer std.testing.allocator.free(cpu_buf);
    const cpu: *kwemu.Cpu = @ptrCast(cpu_buf.ptr);
    xrun.cpuInit(cpu, kwemu.cpu_size);
    cpu.phys_base = @intFromPtr(mem.ptr) -% pa_base;
    var next_frame: u64 = 4096;
    const root: u64 = pa_base;
    kwemu.setPgd(cpu, root);

    const code_va: u64 = 0x400000;
    const code_frame = pa_base + next_frame;
    next_frame += 4096;
    const s = testSlot(mem, root, code_va, &next_frame);
    s.* = ((code_frame >> 12) << 10) | (1 << 0) | (1 << 1) | (1 << 3) | (1 << 4) | (1 << 6);
    const code_ptr = mem.ptr + @as(usize, @intCast(code_frame - pa_base));
    code_ptr[0xfff] = 0x90;

    var regs: c.Regs = .{ .rip = code_va + 0xfff };
    regs.gpr[c.RAX] = 0x1234;
    cpu.budget = 1;
    const ev1 = xrun.run(cpu, &regs);
    try std.testing.expectEqual(@as(u32, kw.KW_EV_BUDGET), ev1);
    try std.testing.expectEqual(code_va + 0x1000, regs.rip);

    code_ptr[0xfff] = 0xb8;
    cpu.flushRange(code_va, code_va + 4096);
    regs.rip = code_va + 0xfff;
    regs.gpr[c.RAX] = 0x5678;
    cpu.budget = 10;
    const ev2 = xrun.run(cpu, &regs);
    try std.testing.expectEqual(@as(u32, kw.KW_EV_FAULT), ev2);
    try std.testing.expectEqual(@as(u32, kw.KW_ACCESS_EXEC), cpu.ev.access);
    try std.testing.expectEqual(code_va + 0x1000, cpu.ev.addr);
    try std.testing.expectEqual(code_va + 0xfff, regs.rip);
    try std.testing.expectEqual(@as(u64, 0x5678), regs.gpr[c.RAX]);
}

test "x64 cpuid single source of truth vs kw_set_isa" {
    const cpu_buf = try std.testing.allocator.alignedAlloc(u8, .fromByteUnits(8), kwemu.cpu_size);
    defer std.testing.allocator.free(cpu_buf);
    const cpu: *kwemu.Cpu = @ptrCast(cpu_buf.ptr);
    xrun.cpuInit(cpu, kwemu.cpu_size);
    const masked = xrun.setIsa(cpu, c.implemented & ~c.featureBit(.avx));
    try std.testing.expect((masked & c.featureBit(.avx)) == 0);
    try std.testing.expect((masked & c.featureBit(.avx2)) == 0);
    var regs: c.Regs = .{};
    regs.gpr[c.RAX] = 1;
    const st: c.St = .{ .r = &regs, .h = &cpu.priv.hart, .m = cpu };
    _ = ctrl.execCpuid(st);
    try std.testing.expect((regs.gpr[c.RCX] & (1 << 28)) == 0);
    regs.gpr[c.RAX] = 7;
    regs.gpr[c.RCX] = 0;
    _ = ctrl.execCpuid(st);
    try std.testing.expect((regs.gpr[c.RBX] & (1 << 5)) == 0);
    // RDPID runs whatever the mask, and CPUID says so.
    try std.testing.expect((regs.gpr[c.RCX] & (1 << 22)) != 0);
}

test {
    _ = @import("tests_x64_interp.zig");
    _ = @import("x64/jit/emit.zig");
    _ = @import("x64/jit/tests.zig");
    _ = @import("x64/jit/fuzz.zig");
    _ = @import("x64/jit/tests_vec.zig");
    _ = @import("x64/jit/tests_mmx.zig");
    _ = @import("x64/jit/tests_fp.zig");
    _ = @import("x64/jit/tests_x87.zig");
    _ = @import("x64/jit/tests_int.zig");
    _ = @import("x64/jit/tests_string.zig");
    _ = @import("x64/jit/tests_vecf.zig");
    _ = @import("x64/jit/tests_vech.zig");
    _ = @import("x64/jit/tests_xstate.zig");
    _ = @import("x64/jit/tests_fpmem.zig");
}
