// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
//! MOVS and STOS (jit/string.zig, ctrl.moveBatch): every tier against a
//! model that moves one element at a time, and compiled loops against the
//! reference executor.
const std = @import("std");
const t = std.testing;
const kw = @import("kw_h");
const jc = @import("../../emu/jitcore.zig");
const state = @import("../state.zig");
const xrun = @import("../run.zig");
const opexec = @import("../opexec.zig");
const segment = @import("../segment.zig");
const base = @import("tests.zig");
const Machine = base.Machine;

const PTE_R: u64 = 1 << 1;
const PTE_W: u64 = 1 << 2;
const PTE_X: u64 = 1 << 3;
const RAX = state.RAX;
const RCX = state.RCX;
const RSI = state.RSI;
const RDI = state.RDI;
const RBX = state.RBX;
const RBP = state.RBP;

fn run(m: *Machine, reference: bool, budget: u64) u32 {
    m.cpu.budget = budget;
    return if (reference) xrun.runRef(m.cpu, &m.regs) else xrun.run(m.cpu, &m.regs);
}

const Insn = struct { store: bool, step: u8, rep: u8 };

fn encode(i: Insn, buf: []u8) usize {
    var n: usize = 0;
    if (i.rep != 0) {
        buf[n] = i.rep;
        n += 1;
    }
    if (i.step == 2 or i.step == 8) {
        buf[n] = if (i.step == 2) 0x66 else 0x48;
        n += 1;
    }
    buf[n] = @as(u8, if (i.store) 0xaa else 0xa4) + @intFromBool(i.step > 1);
    return n + 1;
}

fn randomInsn(rnd: std.Random, compat: bool) Insn {
    return .{
        .store = rnd.boolean(),
        .step = @as(u8, 1) << rnd.uintLessThan(u3, if (compat) 3 else 4),
        .rep = switch (rnd.uintLessThan(u8, 8)) {
            0 => 0,
            1 => 0xf2,
            else => 0xf3,
        },
    };
}

fn expectSame(a: *const Machine, b: *const Machine, ev_a: u32, ev_b: u32) !void {
    try t.expectEqual(ev_b, ev_a);
    try t.expectEqual(b.cpu.ev, a.cpu.ev);
    try t.expectEqual(b.cpu.icount, a.cpu.icount);
    try t.expectEqualSlices(u64, &b.regs.gpr, &a.regs.gpr);
    try t.expectEqual(b.regs.rip, a.regs.rip);
    try t.expectEqual(b.regs.rflags, a.regs.rflags);
    try t.expect(std.mem.eql(u8, std.mem.asBytes(&a.regs), std.mem.asBytes(&b.regs)));
    try t.expect(std.mem.eql(u8, a.mem, b.mem));
    if (jc.enabled) try t.expectEqual(@as(u64, 0), a.cpu.priv.jit.fails);
}

test "x64 jit string: MOVS and STOS match the per-element model at overlaps, page ends and faults" {
    const n_pages = 4;
    const data: u64 = 0x100000;
    const len = n_pages * 4096;
    var prng = std.Random.DefaultPrng.init(0x3057);
    const rnd = prng.random();
    for (0..700) |iter| {
        const compat = rnd.boolean();
        const insn = randomInsn(rnd, compat);
        const step: u64 = insn.step;
        const down = rnd.uintLessThan(u8, 3) == 0;
        const reference = rnd.uintLessThan(u8, 3) == 0;
        // a page that is missing or read-only
        const bad: ?u64 = if (rnd.boolean()) rnd.uintLessThan(u64, n_pages) else null;
        const read_only = rnd.boolean();
        var code: [8]u8 = undefined;
        const n = encode(insn, &code);
        code[n] = 0xcc;
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        m.code(0x10000, code[0 .. n + 1]);
        // (neighbours in the address space lie apart in memory)
        var pages: [n_pages]?[]u8 = @splat(null);
        for ([_]usize{ 2, 0, 3, 1 }) |p| {
            const is_bad = bad != null and bad.? == p;
            if (is_bad and !read_only) continue;
            pages[p] = m.mapPage(data + p * 4096, PTE_R | (if (is_bad) 0 else PTE_W));
        }
        var start: [len]u8 = undefined;
        rnd.bytes(&start);
        // Often close together, on either side.
        const src = rnd.uintLessThan(u64, len - 8);
        const dst = switch (rnd.uintLessThan(u8, 3)) {
            0 => rnd.uintLessThan(u64, len - 8),
            1 => @min(src + rnd.uintLessThan(u64, 40), len - 8),
            else => src -| rnd.uintLessThan(u64, 40),
        };
        const room = if (down) @min(src, dst) / step + 1 else (len - @max(src, dst)) / step;
        const count = if (rnd.uintLessThan(u8, 4) == 0) rnd.uintLessThan(u64, room + 1) else rnd.uintLessThan(u64, @min(room, 90) + 1);
        const fill: u64 = switch (rnd.uintLessThan(u8, 3)) {
            0 => 0,
            1 => 0x5a5a_5a5a_5a5a_5a5a,
            else => rnd.int(u64),
        };
        errdefer std.debug.print("iter={} compat={} insn={} down={} reference={} bad={?} ro={} src={x} dst={x} count={}\n", .{ iter, compat, insn, down, reference, bad, read_only, src, dst, count });

        var want = start;
        var left = if (insn.rep != 0) count else 1;
        var s = src;
        var d = dst;
        var fault: ?struct { addr: u64, write: bool } = null;
        if (insn.rep != 0 or room >= 1) while (left > 0) {
            if (bad) |p| {
                const first = p * 4096;
                if (!insn.store and !read_only and s < first + 4096 and s + step > first) {
                    fault = .{ .addr = data + @max(s, first), .write = false };
                    break;
                }
                if (d < first + 4096 and d + step > first) {
                    fault = .{ .addr = data + @max(d, first), .write = true };
                    break;
                }
            }
            var v: [8]u8 = undefined;
            if (insn.store) std.mem.writeInt(u64, &v, fill, .little) else @memcpy(v[0..insn.step], want[@intCast(s)..][0..insn.step]);
            @memcpy(want[@intCast(d)..][0..insn.step], v[0..insn.step]);
            if (!insn.store) s = if (down) s -% step else s + step;
            d = if (down) d -% step else d + step;
            left -= 1;
        } else {} else continue;

        // Twice: the TLB holds the pages in the second pass.
        for (0..2) |_| {
            for (pages, 0..) |page, p| if (page) |x| @memcpy(x, start[p * 4096 ..][0..4096]);
            m.regs.gpr = @splat(0x7777_0000);
            m.regs.gpr[RSI] = data + src;
            m.regs.gpr[RDI] = data + dst;
            m.regs.gpr[RCX] = count;
            m.regs.gpr[RAX] = if (compat) fill & 0xffff_ffff else fill;
            m.regs.rflags = 0x8d7 | @as(u64, if (down) state.DF else 0);
            m.regs.rip = 0x10000;
            const ev = run(&m, reference, 1 << 30);
            if (fault) |x| {
                try t.expectEqual(@as(u32, kw.KW_EV_FAULT), ev);
                try t.expectEqual(x.addr, m.cpu.ev.addr);
                try t.expectEqual(@as(u32, if (x.write) kw.KW_ACCESS_WRITE else kw.KW_ACCESS_READ), m.cpu.ev.access);
                try t.expectEqual(@as(u64, 0x10000), m.regs.rip);
            } else try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), ev);
            const mask: u64 = if (compat) 0xffff_ffff else ~@as(u64, 0);
            try t.expectEqual((data +% s) & mask, m.regs.gpr[RSI]);
            try t.expectEqual((data +% d) & mask, m.regs.gpr[RDI]);
            try t.expectEqual(if (insn.rep != 0) left else count, m.regs.gpr[RCX]);
            try t.expectEqual(@as(u64, 0x8d5), m.regs.rflags & 0x8d5);
            for (pages, 0..) |page, p| if (page) |x| try t.expectEqualSlices(u8, want[p * 4096 ..][0..4096], x);
        }
        if (jc.enabled) try t.expectEqual(@as(u64, 0), m.cpu.priv.jit.fails);
    }
}

const Loop = struct { bytes: [80]u8, n: usize, at: usize };

/// loop: add eax, edx (lazy flags); lea rsi, [rbx + src]; lea rdi, [rbx +
/// dst]; mov ecx, count; [std]; INSN; [cld]; adc edx, eax; dec ebp; jnz
/// loop; int3. `at`: the instruction's offset.
fn loopCode(insn: Insn, src: i32, dst: i32, count: u32, down: bool, compat: bool) Loop {
    var l: Loop = .{ .bytes = undefined, .n = 0, .at = 0 };
    const b = &l.bytes;
    var n: usize = 0;
    b[0..2].* = .{ 0x01, 0xd0 };
    n = 2;
    for ([_]u8{ 0xb3, 0xbb }, [_]i32{ src, dst }) |modrm, off| {
        if (!compat) {
            b[n] = 0x48;
            n += 1;
        }
        b[n..][0..2].* = .{ 0x8d, modrm };
        std.mem.writeInt(i32, b[n + 2 ..][0..4], off, .little);
        n += 6;
    }
    b[n] = 0xb9;
    std.mem.writeInt(u32, b[n + 1 ..][0..4], count, .little);
    n += 5;
    if (down) {
        b[n] = 0xfd;
        n += 1;
    }
    l.at = n;
    n += encode(insn, b[n..]);
    if (down) {
        b[n] = 0xfc;
        n += 1;
    }
    b[n..][0..5].* = .{ 0x11, 0xc2, 0xff, 0xcd, 0x75 };
    n += 5;
    b[n] = @bitCast(@as(i8, @intCast(-@as(isize, @intCast(n + 1)))));
    b[n + 1] = 0xcc;
    l.n = n + 2;
    return l;
}

fn runPair(ms: *[2]Machine, budget: u64) !u32 {
    const a = run(&ms[0], false, budget);
    const b = run(&ms[1], true, budget);
    try expectSame(&ms[0], &ms[1], a, b);
    return a;
}

test "x64 jit string: compiled loops match the reference with segments, AC, code pages and small budgets" {
    var prng = std.Random.DefaultPrng.init(0x3058);
    const rnd = prng.random();
    const data: u64 = 0x20000;
    for (0..500) |iter| {
        const compat = rnd.boolean();
        const insn = randomInsn(rnd, compat);
        const down = rnd.uintLessThan(u8, 6) == 0;
        // The data page before the unmapped, read-only or executable one.
        const second = rnd.uintLessThan(u8, 4);
        const near_end = rnd.boolean();
        const src: i32 = if (near_end) 0xf00 + @as(i32, rnd.uintLessThan(u8, 255)) else 0x200 + @as(i32, rnd.uintLessThan(u16, 600));
        const dst: i32 = switch (rnd.uintLessThan(u8, 3)) {
            0 => src + rnd.intRangeAtMost(i32, -30, 30),
            1 => 0xf00 + @as(i32, rnd.uintLessThan(u8, 255)),
            else => 0x900 + @as(i32, rnd.uintLessThan(u8, 255)),
        };
        const count = if (rnd.uintLessThan(u8, 6) == 0) rnd.uintLessThan(u32, 900) else rnd.uintLessThan(u32, 40);
        const l = loopCode(insn, src, dst, count, down, compat);
        // 0: nothing; 1: AC set; 2: ES with a base and a limit; 3: ES read-only
        const twist = if (rnd.boolean()) 0 else rnd.uintLessThan(u8, if (compat) 4 else 2);
        errdefer std.debug.print("iter={} compat={} insn={} down={} second={} src={x} dst={x} count={} twist={}\n", .{ iter, compat, insn, down, second, src, dst, count, twist });
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        const seed = rnd.int(u64);
        for (&ms) |*m| {
            var fill = std.Random.DefaultPrng.init(seed);
            fill.random().bytes(m.mapPage(data, PTE_R | PTE_W));
            switch (second) {
                0 => {},
                1 => fill.random().bytes(m.mapPage(data + 4096, PTE_R)),
                else => fill.random().bytes(m.mapPage(data + 4096, PTE_R | PTE_W)),
            }
            m.code(0x10000, l.bytes[0..l.n]);
            m.regs.rip = 0x10000;
            for (&m.regs.gpr) |*g| g.* = fill.random().int(u32);
            if (rnd.boolean()) m.regs.gpr[RAX] = 0;
            m.regs.gpr[RBX] = data;
            m.regs.gpr[RBP] = 20;
            m.regs.rflags = 0x202;
            switch (twist) {
                1 => m.regs.rflags |= 0x40000,
                2 => segment.install(&m.regs, 0, 0x63, .{ .base = 0x100, .limit = 0x20fff, .rights = 0x40f300 }),
                3 => segment.install(&m.regs, 0, 0x63, .{ .rights = 0xcff100 }),
                else => {},
            }
        }
        ms[1].regs = ms[0].regs;
        if (rnd.boolean()) {
            _ = try runPair(&ms, 1 << 20);
            continue;
        }
        // In small slices the tiers stop at different instructions (blocks
        // charge ahead): the outcome is the same.
        const budget = 1 + rnd.uintLessThan(u64, 200);
        var ev: [2]u32 = undefined;
        for (&ms, 0..) |*m, i| {
            ev[i] = kw.KW_EV_BUDGET;
            while (ev[i] == kw.KW_EV_BUDGET) ev[i] = run(m, i == 1, budget);
            m.cpu.icount = 0;
        }
        try expectSame(&ms[0], &ms[1], ev[0], ev[1]);
    }
}

test "x64 jit string: copies and fills over the running code take effect at once" {
    // The code page is writable and executable; the loop's instruction
    // overwrites `mov edx, 1` behind it (its immediate) from a page of
    // other immediates, one per pass.
    for ([_]bool{ false, true }) |compat| for ([_]Insn{
        .{ .store = false, .step = 1, .rep = 0xf3 }, .{ .store = false, .step = 4, .rep = 0xf3 },
        .{ .store = false, .step = 4, .rep = 0 },    .{ .store = true, .step = 1, .rep = 0xf3 },
        .{ .store = true, .step = 4, .rep = 0 },     .{ .store = true, .step = 4, .rep = 0xf3 },
    }) |insn| {
        var code: [64]u8 = undefined;
        // mov eax, ebp; mov esi, ebx; mov edi, IMM; mov ecx, count
        code[0..14].* = .{ 0x89, 0xe8, 0x89, 0xde, 0xbf, 0, 0, 1, 0, 0xb9, if (insn.step == 1) 4 else 1, 0, 0, 0 };
        var n: usize = 14;
        n += encode(insn, code[n..]);
        code[5] = @intCast(n + 1);
        // mov edx, 1; lea esp, [rsp + rdx] (the sum)
        code[n..][0..8].* = .{ 0xba, 1, 0, 0, 0, 0x8d, 0x24, 0x14 };
        n += 8;
        // add ebx, 4; dec ebp; jnz 0; int3
        code[n..][0..6].* = .{ 0x83, 0xc3, 4, 0xff, 0xcd, 0x75 };
        n += 6;
        code[n] = @bitCast(@as(i8, @intCast(-@as(isize, @intCast(n + 1)))));
        code[n + 1] = 0xcc;
        n += 2;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            _ = m.mapPage(0x10000, PTE_R | PTE_W | PTE_X);
            m.code(0x10000, code[0..n]);
            const p = m.mapPage(0x20000, PTE_R | PTE_W);
            for (0..1024) |i| std.mem.writeInt(u32, p[i * 4 ..][0..4], @intCast(i * 3 + 1), .little);
            m.regs.rip = 0x10000;
            m.regs.gpr[RBX] = 0x20000;
            m.regs.gpr[RBP] = 40;
            m.regs.gpr[state.RSP] = 0;
        }
        // (stores into decoded code go element by element, which costs more
        // units than the reference's batch)
        const ev = [2]u32{ run(&ms[0], false, 1 << 20), run(&ms[1], true, 1 << 20) };
        for (&ms) |*m| m.cpu.icount = 0;
        try expectSame(&ms[0], &ms[1], ev[0], ev[1]);
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), ev[0]);
        var sum: u64 = 0;
        for (0..40) |i| sum += if (!insn.store) i * 3 + 1 else if (insn.step == 4) 40 - i else (40 - i) * 0x0101_0101;
        try t.expectEqual(sum & 0xffff_ffff, ms[0].regs.gpr[state.RSP]);
    };
}

test "x64 jit string: i386 addresses wrap at 4 GiB" {
    for ([_]Insn{
        .{ .store = false, .step = 1, .rep = 0xf3 }, .{ .store = false, .step = 4, .rep = 0xf3 },
        .{ .store = true, .step = 1, .rep = 0xf3 },  .{ .store = true, .step = 4, .rep = 0xf3 },
        .{ .store = false, .step = 4, .rep = 0 },    .{ .store = true, .step = 1, .rep = 0 },
    }) |insn| for ([_]i32{ -0x80, -0x40, -4, -1 }) |dst| for ([_]bool{ false, true }) |down| {
        // (32-bit elements that straddle the end fault in the model above)
        if (insn.step == 4 and dst == -1) continue;
        const l = loopCode(insn, 0x20000, if (down) -dst else dst, 64, down, true);
        var ms: [2]Machine = .{ try Machine.init(t.allocator, true), try Machine.init(t.allocator, true) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            for (m.mapPage(0x20000, PTE_R | PTE_W), 0..) |*b, i| b.* = @truncate(i *% 13);
            _ = m.mapPage(0x1f000, PTE_R | PTE_W);
            _ = m.mapPage(0xffff_f000, PTE_R | PTE_W);
            _ = m.mapPage(0, PTE_R | PTE_W);
            m.code(0x10000, l.bytes[0..l.n]);
            m.regs.rip = 0x10000;
            m.regs.gpr[RBX] = 0;
            m.regs.gpr[RBP] = 20;
        }
        errdefer std.debug.print("insn={} dst={} down={}\n", .{ insn, dst, down });
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), try runPair(&ms, 1 << 20));
        const n: i64 = if (insn.rep != 0) 64 * @as(i64, insn.step) else insn.step;
        const at: i64 = if (down) @as(i64, -dst) - n else @as(i64, dst) + n;
        try t.expectEqual(@as(u64, @as(u32, @bitCast(@as(i32, @intCast(at))))), ms[0].regs.gpr[RDI]);
    };
}

test "x64 jit string: a compiled loop charges large copies to its budget" {
    if (!jc.enabled) return;
    // 4 KiB a pass: 64 units and the loop's own instructions.
    for ([_]bool{ false, true }) |compat| for ([_]Insn{
        .{ .store = false, .step = 1, .rep = 0xf3 }, .{ .store = true, .step = 1, .rep = 0xf3 },
        .{ .store = false, .step = 4, .rep = 0xf3 }, .{ .store = true, .step = 4, .rep = 0xf3 },
    }) |insn| for ([_]i32{ 0, 8 }) |off| {
        // (off 8: over a page end, through the reference executor)
        const l = loopCode(insn, off, 0x4000 + off, 4096 / @as(u32, insn.step), false, compat);
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            for (0..8) |p| _ = m.mapPage(0x20000 + p * 4096, PTE_R | PTE_W);
            m.code(0x10000, l.bytes[0..l.n]);
            m.regs.rip = 0x10000;
            m.regs.gpr[RBX] = 0x20000;
            m.regs.gpr[RBP] = 1 << 20;
        }
        errdefer std.debug.print("compat={} insn={} off={}\n", .{ compat, insn, off });
        for (0..4) |_| {
            const before = ms[0].regs.gpr[RBP];
            try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), run(&ms[0], false, 40_000));
            const passes = before - ms[0].regs.gpr[RBP];
            try t.expect(passes >= 40_000 / 80 and passes <= 40_000 / 64 + 2);
        }
        if (jc.enabled) try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
    };
}

test "x64 jit string: one-page copies and fills run without the reference executor" {
    if (!jc.enabled) return;
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |store| for ([_]u8{ 1, 2, 4, 8 }) |step| for ([_]u8{ 0, 0xf3 }) |rep| {
        if (compat and step == 8) continue;
        const insn: Insn = .{ .store = store, .step = step, .rep = rep };
        const l = loopCode(insn, 0x100, 0x900, 24, false, compat);
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        if (ms[0].cpu.priv.jit.caps & jc.cap_table == 0) return;
        for (&ms) |*m| {
            for (m.mapPage(0x20000, PTE_R | PTE_W), 0..) |*b, i| b.* = @truncate(i *% 7);
            // (add eax, edx keeps EAX's bytes equal: EDX stays 0 with EAX)
            m.code(0x10000, l.bytes[0..l.n]);
            m.regs.rip = 0x10000;
            m.regs.gpr[RBX] = 0x20000;
            m.regs.gpr[RBP] = 500;
        }
        errdefer std.debug.print("compat={} insn={}\n", .{ compat, insn });
        const before = opexec.generic_calls;
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), try runPair(&ms, 1 << 20));
        // The first call fills the TLB.
        try t.expect(opexec.generic_calls - before <= 2);
        try t.expect(ms[0].cpu.priv.jit.handbacks <= 2);
    };
}
