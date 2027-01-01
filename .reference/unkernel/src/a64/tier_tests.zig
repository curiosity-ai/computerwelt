// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
//! Unit tests of the decoded-op tier (tier.zig, ops.zig, opexec.zig) against
//! the reference loop (run.runRef): the block cache's coherence rules (stores
//! into decoded code, kernel rewrites with flushes, COW copies, aliases, set_pgd,
//! IC IVAU on this and on another CPU), exact budgets, precise faults, the
//! interrupt latency, arena resets, and a randomized block fuzz that runs
//! random instruction soups on two machines (tier and reference) in lockstep
//! (`-Dkwemu-a64-fuzz=N` programs, default 300).

const std = @import("std");
const t = std.testing;
const options = @import("kwemu_options");
const c = @import("common.zig");
const ops = @import("ops.zig");
const tier = @import("tier.zig");
const kwemu = @import("../emu/kwemu.zig");
const jc = @import("../emu/jitcore.zig");
const jit_tests = @import("jit/tests.zig");
const mach = @import("machine.zig");
const Machine = mach.Machine;
const Cpu = kwemu.Cpu;

const R: u64 = 2;
const W: u64 = 4;
const X: u64 = 8;

// ---- an A64 assembler for the few forms the tests use ---------------------------

const A = struct {
    fn movz(rd: u32, imm: u32, hw: u32) u32 {
        return 0xd280_0000 | (hw << 21) | ((imm & 0xffff) << 5) | rd;
    }
    fn movk(rd: u32, imm: u32, hw: u32) u32 {
        return 0xf280_0000 | (hw << 21) | ((imm & 0xffff) << 5) | rd;
    }
    fn addi(rd: u32, rn: u32, imm: u32) u32 {
        return 0x9100_0000 | (imm << 10) | (rn << 5) | rd;
    }
    fn subsi(rd: u32, rn: u32, imm: u32) u32 {
        return 0xf100_0000 | (imm << 10) | (rn << 5) | rd;
    }
    fn ldrx(rt: u32, rn: u32, imm12: u32) u32 {
        return 0xf940_0000 | (imm12 << 10) | (rn << 5) | rt;
    }
    fn strx(rt: u32, rn: u32, imm12: u32) u32 {
        return 0xf900_0000 | (imm12 << 10) | (rn << 5) | rt;
    }
    fn strw(rt: u32, rn: u32, imm12: u32) u32 {
        return 0xb900_0000 | (imm12 << 10) | (rn << 5) | rt;
    }
    fn b(off_words: i32) u32 {
        return 0x1400_0000 | (@as(u32, @bitCast(off_words)) & 0x3ff_ffff);
    }
    fn bl(off_words: i32) u32 {
        return 0x9400_0000 | (@as(u32, @bitCast(off_words)) & 0x3ff_ffff);
    }
    fn bcond(cond: u32, off_words: i32) u32 {
        return 0x5400_0000 | ((@as(u32, @bitCast(off_words)) & 0x7ffff) << 5) | cond;
    }
    fn cbnz(rt: u32, off_words: i32) u32 {
        return 0xb500_0000 | ((@as(u32, @bitCast(off_words)) & 0x7ffff) << 5) | rt;
    }
    fn cbz(rt: u32, off_words: i32) u32 {
        return 0xb400_0000 | ((@as(u32, @bitCast(off_words)) & 0x7ffff) << 5) | rt;
    }
    fn icivau(rt: u32) u32 {
        return 0xd50b_7520 | rt;
    }
    fn br(rn: u32) u32 {
        return 0xd61f_0000 | (rn << 5);
    }
    const ret: u32 = 0xd65f_03c0;
    const isb: u32 = 0xd503_3fdf;
    const nop: u32 = 0xd503_201f;
    const svc: u32 = mach.svc0;
};

fn expectEv(m: *Machine, want: u32, got: u32) !void {
    if (want != got) {
        std.debug.print("event {d}, want {d} (pc 0x{x}, ev addr 0x{x} insn 0x{x})\n", .{ got, want, m.regs.pc, m.cpu.ev.addr, m.cpu.ev.insn });
        return error.TestUnexpectedResult;
    }
}

// ---- coherence -------------------------------------------------------------------

test "a64 tier: a store later in the same block, and into a cached block, takes effect at the next instruction" {
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    const code = 0x10000;
    // x19 = code page; the store rewrites the add at index 4 (in this block,
    // after the store) to add #2, then a second pass of a cached block.
    m.map(code, m.frame(), R | W | X);
    const words = [_]u32{
        A.movz(19, 1, 1), // x19 = 0x10000
        A.movz(1, @truncate(A.addi(0, 0, 2) & 0xffff), 0),
        A.movk(1, @truncate(A.addi(0, 0, 2) >> 16), 1),
        A.strw(1, 19, 4), // word 4
        A.addi(0, 0, 1), // replaced by add x0, x0, #2 before it runs
        A.svc,
    };
    @memcpy(m.at(code)[0 .. words.len * 4], std.mem.sliceAsBytes(&words));
    m.regs.pc = code;
    try expectEv(&m, mach.EV_SYSCALL, m.run(1000));
    try t.expectEqual(@as(u64, 2), m.regs.x[0]);
    // Run the block again from the store (cached, store writes the old
    // word back now: x1 = add #1 encoding).
    m.regs.x[1] = A.addi(0, 0, 1);
    m.regs.x[0] = 0;
    m.regs.pc = code + 12;
    try expectEv(&m, mach.EV_SYSCALL, m.run(1000));
    try t.expectEqual(@as(u64, 1), m.regs.x[0]);
}

test "a64 tier: a store through a writable alias of an exec-only mapping" {
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    const pa = m.frame();
    m.map(0x10000, pa, R | X);
    m.map(0x30000, pa, R | W);
    m.code(0x50000, &.{ A.strw(3, 2, 0), A.svc });
    const words = [_]u32{ A.addi(0, 0, 1), A.svc };
    @memcpy(m.at(0x10000)[0..8], std.mem.sliceAsBytes(&words));
    m.regs.pc = 0x10000;
    try expectEv(&m, mach.EV_SYSCALL, m.run(100));
    try t.expectEqual(@as(u64, 1), m.regs.x[0]);
    // A guest store through the alias: no flush, no IC IVAU.
    m.regs.x[2] = 0x30000;
    m.regs.x[3] = A.addi(0, 0, 5);
    m.regs.pc = 0x50000;
    try expectEv(&m, mach.EV_SYSCALL, m.run(100));
    m.regs.x[0] = 0;
    m.regs.pc = 0x10000;
    try expectEv(&m, mach.EV_SYSCALL, m.run(100));
    try t.expectEqual(@as(u64, 5), m.regs.x[0]);
}

test "a64 tier: stores into code of pages that share a mark set" {
    // More code pages than a mark set has ways, all in one set (host pages
    // nmarks / mark_ways pages apart): marking the later ones evicts the
    // marks of earlier ones, whose blocks must then revalidate (and mark
    // again) before they run. Each page also has a writable alias; the last
    // page's write-TLB entry is filled before anything is marked, so marking
    // it must flag that entry. Every rewrite through an alias must be seen.
    const n = kwemu.mark_ways + 2;
    const stride: u64 = (kwemu.nmarks / kwemu.mark_ways) << 12;
    var m = try Machine.initSize(t.allocator, (n + 2) * stride + (8 << 20));
    defer m.deinit();
    const pa0 = m.frame();
    m.next = (pa0 + (n - 1) * stride - mach.pa_base) + 4096;
    for (0..n) |k| {
        m.map(0x100000 + k * 0x10000, pa0 + k * stride, R | X);
        m.map(0x800000 + k * 0x10000, pa0 + k * stride, R | W);
    }
    m.code(0x50000, &.{ A.strw(3, 2, 0), A.svc });
    const put = struct {
        fn f(mm: *Machine, va: u64, imm: u32) void {
            const w = [_]u32{ A.addi(0, 0, imm), A.svc };
            @memcpy(mm.at(va)[0..8], std.mem.sliceAsBytes(&w));
        }
    }.f;
    const go = struct {
        fn f(mm: *Machine, pc: u64) !u64 {
            mm.regs.x[0] = 0;
            mm.regs.pc = pc;
            try expectEv(mm, mach.EV_SYSCALL, mm.run(100));
            return mm.regs.x[0];
        }
    }.f;
    const store = struct {
        fn f(mm: *Machine, va: u64, v: u64) !void {
            mm.regs.x[2] = va;
            mm.regs.x[3] = v;
            mm.regs.pc = 0x50000;
            try expectEv(mm, mach.EV_SYSCALL, mm.run(100));
        }
    }.f;
    for (0..n) |k| put(&m, 0x100000 + k * 0x10000, @intCast(k + 1));
    try store(&m, 0x800000 + (n - 1) * 0x10000 + 0x800, 0); // before any mark
    for (0..n) |k| try t.expectEqual(@as(u64, k + 1), try go(&m, 0x100000 + k * 0x10000));
    // Rewrite every page through its alias, in two orders, running all
    // pages in between (so marks keep being evicted and taken again).
    for (0..2) |round| {
        for (0..n) |j| {
            const k = if (round == 0) j else n - 1 - j;
            const imm: u32 = @intCast(20 * (round + 1) + k);
            try store(&m, 0x800000 + k * 0x10000, A.addi(0, 0, imm));
            try t.expectEqual(@as(u64, imm), try go(&m, 0x100000 + k * 0x10000));
            for (0..n) |i| _ = try go(&m, 0x100000 + i * 0x10000);
        }
    }
    for (0..n) |k| try t.expectEqual(@as(u64, 40 + k), try go(&m, 0x100000 + k * 0x10000));
}

test "a64 tier: write-TLB entries cached before a page gains code, aliases and colliding host pages" {
    // Every write entry of a page must carry code_flag once the page holds
    // decoded code, also entries filled before (through two writable aliases
    // and the executable mapping's own VA), so that stores, including those
    // of compiled code's inline fast path, take the slow path. Pages whose
    // host frames are dtlb_n frames apart share a bucket of the write-TLB
    // reverse map (kwemu.zig, `WRmap`): entries of other pages in the chain
    // stay unflagged, and flushRange and a refill of the same slot by
    // another VA take entries out of the middle of a chain.
    const nb: u64 = kwemu.dtlb_n;
    var m = try Machine.initSize(t.allocator, (3 * nb + 64) * 4096);
    defer m.deinit();
    const fc = m.frame(); // the code page, with two writable aliases
    const fs = m.frame(); // a page written and run at one VA
    m.next = (fc - mach.pa_base) + nb * 4096;
    const col1 = m.frame(); // same bucket as fc
    m.next = (fc - mach.pa_base) + 2 * nb * 4096;
    const col2 = m.frame(); // same bucket as fc
    const fz = m.frame();
    const xva = 0x100000;
    const w1 = 0x200000;
    const w2 = 0x300000;
    const sva = 0x500000;
    const zva = w1 + nb * 4096; // the write-TLB slot of w1
    // Everything is mapped first: a map flushes this CPU's TLB.
    m.map(xva, fc, R | X);
    m.map(w1, fc, R | W);
    m.map(w2, fc, R | W);
    m.map(sva, fs, R | W | X);
    m.map(0x401000, col1, R | W);
    m.map(0x402000, col2, R | W);
    m.map(zva, fz, R | W);
    m.code(0x50000, &.{ A.strw(3, 2, 0), A.svc });
    const store = struct {
        fn f(mm: *Machine, va: u64, v: u64) !void {
            mm.regs.x[2] = va;
            mm.regs.x[3] = v;
            mm.regs.pc = 0x50000;
            try expectEv(mm, mach.EV_SYSCALL, mm.run(100));
            mm.cpu.rmapCheck();
        }
    }.f;
    const go = struct {
        fn f(mm: *Machine, pc: u64) !u64 {
            mm.regs.x[0] = 0;
            mm.regs.pc = pc;
            try expectEv(mm, mach.EV_SYSCALL, mm.run(100));
            mm.cpu.rmapCheck();
            return mm.regs.x[0];
        }
    }.f;
    const add = struct {
        fn f(imm: u32) u64 {
            return A.addi(0, 0, imm);
        }
    }.f;
    const put = struct {
        fn f(mm: *Machine, va: u64, imm: u32) void {
            const w = [_]u32{ A.addi(0, 0, imm), A.svc };
            @memcpy(mm.at(va)[0..8], std.mem.sliceAsBytes(&w));
        }
    }.f;
    // Fill the write entries before any code: the code page's aliases, the
    // colliding pages, the run-in-place page (twice: the store block is
    // compiled by then where the host compiles eagerly).
    for (0..2) |_| {
        for ([_]u64{ w1, w2, 0x401000, 0x402000, sva }) |va| try store(&m, va + 0x800, 0);
    }
    put(&m, xva, 1);
    put(&m, sva, 1);
    try t.expectEqual(@as(u64, 1), try go(&m, xva));
    try t.expectEqual(@as(u64, 1), try go(&m, sva));
    // Stores through every cached entry are seen at once.
    try store(&m, w1, add(5));
    try t.expectEqual(@as(u64, 5), try go(&m, xva));
    try store(&m, w2, add(7));
    try t.expectEqual(@as(u64, 7), try go(&m, xva));
    try store(&m, sva, add(9));
    try t.expectEqual(@as(u64, 9), try go(&m, sva));
    // Stores to the other pages of the chain leave the code alone.
    try store(&m, 0x401000, add(60));
    try store(&m, 0x402000, add(61));
    try t.expectEqual(@as(u64, 7), try go(&m, xva));
    // flushRange takes w2's entry out of the chain; the refill finds the
    // page marked.
    m.cpu.flushRange(w2, w2 + 4096);
    m.cpu.rmapCheck();
    try store(&m, 0x401000 + 0x800, 0);
    try store(&m, w2, add(11));
    try t.expectEqual(@as(u64, 11), try go(&m, xva));
    // Another VA takes w1's slot (its entry leaves the chain), then w1
    // takes it back.
    try store(&m, zva, 0);
    try store(&m, w1, add(13));
    try t.expectEqual(@as(u64, 13), try go(&m, xva));
    try store(&m, zva + 4, 0);
    try t.expectEqual(@as(u64, 13), try go(&m, xva));
    // A store into a chunk with no code leaves the page's code marked.
    try store(&m, w1 + 0x800, 0);
    try store(&m, w2, add(15));
    try t.expectEqual(@as(u64, 15), try go(&m, xva));
}

test "a64 tier: another CPU's write entry, cached before the page gains code there" {
    // Code tracking is per kw_cpu: each CPU flags its own write entries when
    // it decodes code of the page. CPU B fills its write entries of page P
    // (through an alias and through P's own VA) before any code, A and then
    // B decode P, and each one's stores through its cached entries are seen
    // by its own next run. B sees A's store after B's own IC IVAU.
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    const pa = m.frame();
    m.map(0x100000, pa, R | W | X);
    m.map(0x200000, pa, R | W);
    m.code(0x50000, &.{ A.strw(3, 2, 0), A.svc });
    m.code(0x60000, &.{ A.movz(9, 0x10, 1), A.icivau(9), A.isb, A.svc });
    const other = try m.newCpu();
    defer m.freeCpu(other);
    other.flushAll();
    var r2: c.Regs = .{};
    const Run = struct {
        fn store(mm: *Machine, cpu: *Cpu, r: *c.Regs, va: u64, v: u64) !void {
            r.x[2] = va;
            r.x[3] = v;
            r.pc = 0x50000;
            cpu.budget = 100;
            if (cpu == mm.cpu) {
                mm.regs = r.*;
                try expectEv(mm, mach.EV_SYSCALL, mm.run(100));
                r.* = mm.regs;
            } else try expectEv(mm, mach.EV_SYSCALL, tier.run(cpu, r));
            cpu.rmapCheck();
        }
        fn go(mm: *Machine, cpu: *Cpu, r: *c.Regs, pc: u64) !u64 {
            r.x[0] = 0;
            r.pc = pc;
            cpu.budget = 100;
            if (cpu == mm.cpu) {
                mm.regs = r.*;
                try expectEv(mm, mach.EV_SYSCALL, mm.run(100));
                r.* = mm.regs;
            } else try expectEv(mm, mach.EV_SYSCALL, tier.run(cpu, r));
            cpu.rmapCheck();
            return r.x[0];
        }
    };
    var r1: c.Regs = .{};
    const w = [_]u32{ A.addi(0, 0, 1), A.svc };
    // Both CPUs fill write entries of P before it holds decoded code.
    for ([_]u64{ 0x200800, 0x100800 }) |va| {
        try Run.store(&m, other, &r2, va, 0);
        try Run.store(&m, m.cpu, &r1, va, 0);
    }
    @memcpy(m.at(0x100000)[0..8], std.mem.sliceAsBytes(&w));
    try t.expectEqual(@as(u64, 1), try Run.go(&m, m.cpu, &r1, 0x100000));
    try t.expectEqual(@as(u64, 1), try Run.go(&m, other, &r2, 0x100000));
    // B's stores through its alias entry and its same-VA entry.
    try Run.store(&m, other, &r2, 0x200000, A.addi(0, 0, 3));
    try t.expectEqual(@as(u64, 3), try Run.go(&m, other, &r2, 0x100000));
    try Run.store(&m, other, &r2, 0x100000, A.addi(0, 0, 4));
    try t.expectEqual(@as(u64, 4), try Run.go(&m, other, &r2, 0x100000));
    // A's own stores through its cached entries.
    try Run.store(&m, m.cpu, &r1, 0x200000, A.addi(0, 0, 5));
    try t.expectEqual(@as(u64, 5), try Run.go(&m, m.cpu, &r1, 0x100000));
    try Run.store(&m, m.cpu, &r1, 0x100000, A.addi(0, 0, 6));
    try t.expectEqual(@as(u64, 6), try Run.go(&m, m.cpu, &r1, 0x100000));
    // B sees A's store once B has run IC IVAU of the line.
    r2.pc = 0x60000;
    other.budget = 100;
    try expectEv(&m, mach.EV_SYSCALL, tier.run(other, &r2));
    try t.expectEqual(@as(u64, 6), try Run.go(&m, other, &r2, 0x100000));
}

/// Stale code marks: a store loop at 0x50000 (`loop: str w5, [x6]; subs x1,
/// x1, #1; b.ne loop; svc`) and a single store at 0x58000 (`str w3, [x2];
/// svc`), both on pages of their own.
const Marks = struct {
    const loop_va: u64 = 0x50000;
    const store_va: u64 = 0x58000;

    fn programs(m: *Machine) void {
        m.code(loop_va, &.{ A.strw(5, 6, 0), A.subsi(1, 1, 1), A.bcond(1, -2), A.svc });
        m.code(store_va, &.{ A.strw(3, 2, 0), A.svc });
    }
    /// `n` stores of w5 at va.
    fn stores(m: *Machine, va: u64, n: u64) !void {
        m.regs.x[1] = n;
        m.regs.x[5] = 0x5a5a_0000 + n;
        m.regs.x[6] = va;
        m.regs.pc = loop_va;
        try expectEv(m, mach.EV_SYSCALL, m.run(1 << 30));
        m.cpu.rmapCheck();
        try t.expectEqual(@as(u32, @truncate(0x5a5a_0000 + n)), std.mem.readInt(u32, m.at(va)[0..4], .little));
    }
    fn store(m: *Machine, va: u64, v: u64) !void {
        m.regs.x[2] = va;
        m.regs.x[3] = v;
        m.regs.pc = store_va;
        try expectEv(m, mach.EV_SYSCALL, m.run(100));
        m.cpu.rmapCheck();
    }
    /// `add x0, x0, #imm; svc` at va (host bytes: not a guest store).
    fn put(m: *Machine, va: u64, imm: u32) void {
        const w = [_]u32{ A.addi(0, 0, imm), A.svc };
        @memcpy(m.at(va)[0..8], std.mem.sliceAsBytes(&w));
    }
    fn go(m: *Machine, pc: u64) !u64 {
        m.regs.x[0] = 0;
        m.regs.pc = pc;
        try expectEv(m, mach.EV_SYSCALL, m.run(100));
        m.cpu.rmapCheck();
        return m.regs.x[0];
    }
    fn host(m: *Machine, pa: u64) u64 {
        return @intFromPtr(m.bytes(pa).ptr);
    }
};

test "a64 tier: stores into a frame whose code is gone stop taking the slow path (stale marks)" {
    // Code runs in four chunks of frame F, then F's mapping goes and F
    // comes back as data (as a frame of freed JIT code, or of a process
    // that exited, is handed out again). Its marks stay at first: each
    // store into it takes the slow path, and from compiled code hands
    // back. After kwemu.mark_misses of them the page is checked, no
    // exec-TLB entry maps it, and the marks go: later stores, compiled ones
    // included, take the fast path.
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    Marks.programs(&m);
    const f = m.frame();
    const cva = 0x100000;
    const dva = 0x200000;
    m.map(cva, f, R | X);
    for (0..4) |k| Marks.put(&m, cva + k * 0x100, @intCast(k + 1));
    for (0..4) |k| try t.expectEqual(@as(u64, k + 1), try Marks.go(&m, cva + k * 0x100));
    try t.expect(m.cpu.isMarked(Marks.host(&m, f)));
    m.unmap(cva);
    m.map(dva, f, R | W);
    // Below the bound the marks stay (no chunk with code is written).
    try Marks.stores(&m, dva + 0x800, kwemu.mark_misses);
    try t.expect(m.cpu.isMarked(Marks.host(&m, f)));
    // The next miss checks the page and drops its marks.
    const hb0 = if (jc.enabled) m.cpu.priv.jit.handbacks else 0;
    try Marks.stores(&m, dva + 0x804, 1);
    try t.expect(!m.cpu.isMarked(Marks.host(&m, f)));
    // Compiled stores into F no longer hand back (only the one above did).
    try Marks.stores(&m, dva + 0x808, 1000);
    try Marks.stores(&m, dva + 0x40, 1000); // a chunk that held code
    if (jc.enabled) try t.expect(m.cpu.priv.jit.handbacks - hb0 <= 1);
    // Code put in F again is marked and tracked again.
    m.unmap(dva);
    m.map(cva, f, R | W | X);
    Marks.put(&m, cva + 0x400, 1);
    try t.expectEqual(@as(u64, 1), try Marks.go(&m, cva + 0x400));
    try t.expect(m.cpu.isMarked(Marks.host(&m, f)));
    try Marks.store(&m, cva + 0x400, A.addi(0, 0, 6));
    try t.expectEqual(@as(u64, 6), try Marks.go(&m, cva + 0x400));
}

test "a64 tier: a page whose code can still run keeps its marks however many stores miss them" {
    // Two pages that hold code a block was validated under (live exec-TLB
    // entries): P is written through its own executable VA, Q through a
    // writable alias of an exec-only mapping. Thousands of stores into
    // their data chunks check them again and again and must leave the marks
    // alone, so the rewrite that follows takes effect at once, in compiled
    // code too. (Dropping the marks of a page whose blocks are still
    // trusted lets the rewrite go unseen.)
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    Marks.programs(&m);
    const p = m.frame();
    const q = m.frame();
    const pva = 0x100000;
    const qva = 0x200000;
    const wva = 0x300000;
    m.map(pva, p, R | W | X);
    m.map(qva, q, R | X);
    m.map(wva, q, R | W);
    Marks.put(&m, pva, 1);
    Marks.put(&m, qva, 1);
    for (0..2) |round| {
        try t.expectEqual(@as(u64, 1 + 4 * round), try Marks.go(&m, pva));
        try t.expectEqual(@as(u64, 1 + 4 * round), try Marks.go(&m, qva));
        try Marks.stores(&m, pva + 0x800, 3 * (kwemu.mark_misses + 1));
        try Marks.stores(&m, wva + 0x800, 3 * (kwemu.mark_misses + 1));
        try t.expect(m.cpu.isMarked(Marks.host(&m, p)));
        try t.expect(m.cpu.isMarked(Marks.host(&m, q)));
        try Marks.store(&m, pva, A.addi(0, 0, @intCast(5 + 4 * round)));
        try Marks.store(&m, wva, A.addi(0, 0, @intCast(5 + 4 * round)));
        try t.expectEqual(@as(u64, 5 + 4 * round), try Marks.go(&m, pva));
        try t.expectEqual(@as(u64, 5 + 4 * round), try Marks.go(&m, qva));
    }
}

test "a64 tier: a self-loop that stores into its own page many times, then rewrites itself" {
    // On a writable code page: `cmp x1, #300; csel x7, x8, x6, eq; str w9,
    // [x7]; add x0, x0, #1; subs x1, x1, #1; b.ne start; svc`. The first 300
    // passes store into a data chunk of the page (more misses than the
    // bound), the pass with x1 = 300 rewrites the add (x8) to add #2,
    // which counts from that pass on. The decoded tier runs further passes
    // of a self-loop without a lookup, so the page must stay tracked while
    // the loop runs. Same registers and icount as the reference loop.
    var ms: [2]Machine = .{ try Machine.init(t.allocator), try Machine.init(t.allocator) };
    defer for (&ms) |*m| m.deinit();
    const cva = 0x100000;
    for (&ms) |*m| {
        m.map(cva, m.frame(), R | W | X);
        const w = [_]u32{
            A.subsi(31, 1, 300),
            0x9a80_0000 | (6 << 16) | (0 << 12) | (8 << 5) | 7, // csel x7, x8, x6, eq
            A.strw(9, 7, 0),
            A.addi(0, 0, 1),
            A.subsi(1, 1, 1),
            A.bcond(1, -5),
            A.svc,
        };
        @memcpy(m.at(cva)[0 .. w.len * 4], std.mem.sliceAsBytes(&w));
        m.regs.x[1] = 600;
        m.regs.x[6] = cva + 0x800;
        m.regs.x[8] = cva + 12;
        m.regs.x[9] = A.addi(0, 0, 2);
        m.regs.pc = cva;
    }
    try expectEv(&ms[1], mach.EV_SYSCALL, ms[1].runRef(1 << 20));
    try expectEv(&ms[0], mach.EV_SYSCALL, ms[0].run(1 << 20));
    try t.expectEqual(@as(u64, 300 + 2 * 300), ms[1].regs.x[0]);
    try t.expectEqual(ms[1].cpu.icount, ms[0].cpu.icount);
    try t.expect(std.mem.eql(u8, std.mem.asBytes(&ms[0].regs), std.mem.asBytes(&ms[1].regs)));
}

test "a64 tier: a nursery reset marks only code that can still run" {
    // F's and G's blocks (tenured when compiled) were run; F's mapping
    // goes, G's block runs again. A nursery reset rebuilds the marks from
    // tenured blocks: G's (valid) are marked, so a store into G is seen at
    // once; F's (no longer valid) are not, and come back only if F's code
    // is revalidated. Without the JIT nothing is tenured: the reset drops
    // every block and every mark.
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    Marks.programs(&m);
    const f = m.frame();
    const g = m.frame();
    const fva = 0x100000;
    const gva = 0x200000;
    m.map(fva, f, R | X);
    m.map(gva, g, R | W | X);
    Marks.put(&m, fva, 1);
    Marks.put(&m, gva, 1);
    try t.expectEqual(@as(u64, 1), try Marks.go(&m, fva));
    try t.expectEqual(@as(u64, 1), try Marks.go(&m, gva));
    m.unmap(fva);
    try t.expectEqual(@as(u64, 1), try Marks.go(&m, gva));
    m.cpu.resetNursery();
    m.cpu.rmapCheck();
    try t.expect(!m.cpu.isMarked(Marks.host(&m, f)));
    try t.expectEqual(jc.enabled, m.cpu.isMarked(Marks.host(&m, g)));
    try Marks.store(&m, gva, A.addi(0, 0, 3));
    try t.expectEqual(@as(u64, 3), try Marks.go(&m, gva));
    // F mapped again with its old code: revalidated, marked, tracked.
    m.map(fva, f, R | W | X);
    try t.expectEqual(@as(u64, 1), try Marks.go(&m, fva));
    try t.expect(m.cpu.isMarked(Marks.host(&m, f)));
    try Marks.store(&m, fva, A.addi(0, 0, 4));
    try t.expectEqual(@as(u64, 4), try Marks.go(&m, fva));
}

test "a64 tier: one CPU drops a page's stale marks, both go on seeing changes to its code" {
    // Both CPUs decode P's code. On CPU A a flush leaves P's block
    // unvalidated, and stores into P's data through an alias drop A's marks
    // of P; B's marks stay. B's rewrite is seen by B at once and by A (which
    // revalidates the block before it runs), A's later rewrite by A at once
    // (marked again) and by B after A's IC IVAU (the code epoch).
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    Marks.programs(&m);
    const pva = 0x100000;
    const wva = 0x200000;
    const p = m.frame();
    m.map(pva, p, R | X);
    m.map(wva, p, R | W);
    m.code(0x60000, &.{ A.movz(9, 0x10, 1), A.icivau(9), A.isb, A.svc });
    const other = try m.newCpu();
    defer m.freeCpu(other);
    other.flushAll();
    var r2: c.Regs = .{};
    const B = struct {
        fn run(mm: *Machine, cpu: *Cpu, r: *c.Regs, pc: u64) !void {
            r.pc = pc;
            cpu.budget = 100;
            try expectEv(mm, mach.EV_SYSCALL, tier.run(cpu, r));
            cpu.rmapCheck();
        }
    };
    Marks.put(&m, pva, 1);
    try t.expectEqual(@as(u64, 1), try Marks.go(&m, pva));
    r2.x[0] = 0;
    try B.run(&m, other, &r2, pva);
    try t.expectEqual(@as(u64, 1), r2.x[0]);
    m.cpu.flushRange(pva, pva + 4096);
    try Marks.stores(&m, wva + 0x800, kwemu.mark_misses + 1);
    try t.expect(!m.cpu.isMarked(Marks.host(&m, p)));
    try t.expect(other.isMarked(Marks.host(&m, p)));
    // B rewrites the code through the alias.
    r2.x[2] = wva;
    r2.x[3] = A.addi(0, 0, 5);
    try B.run(&m, other, &r2, Marks.store_va);
    r2.x[0] = 0;
    try B.run(&m, other, &r2, pva);
    try t.expectEqual(@as(u64, 5), r2.x[0]);
    try t.expectEqual(@as(u64, 5), try Marks.go(&m, pva));
    try t.expect(m.cpu.isMarked(Marks.host(&m, p)));
    // A rewrites it.
    try Marks.store(&m, wva, A.addi(0, 0, 9));
    try t.expectEqual(@as(u64, 9), try Marks.go(&m, pva));
    r2.x[0] = 0;
    try B.run(&m, other, &r2, pva);
    try t.expectEqual(@as(u64, 5), r2.x[0]); // A's store is not tracked on B
    m.regs.pc = 0x60000;
    try expectEv(&m, mach.EV_SYSCALL, m.run(100));
    r2.x[0] = 0;
    try B.run(&m, other, &r2, pva);
    try t.expectEqual(@as(u64, 9), r2.x[0]);
}

test "a64 tier: kernel rewrite + flush, COW copy, set_pgd, and a rewrite made visible only by IC IVAU" {
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    const pa = m.frame();
    m.map(0x10000, pa, R | X);
    // Mapped before anything is decoded: a map flushes this CPU's TLB.
    m.code(0x20000, &.{ A.movz(9, 1, 1), A.icivau(9), A.isb, A.svc });
    const put = struct {
        fn f(mm: *Machine, va: u64, imm: u32) void {
            const w = [_]u32{ A.addi(0, 0, imm), A.svc };
            @memcpy(mm.at(va)[0..8], std.mem.sliceAsBytes(&w));
        }
    }.f;
    const go = struct {
        fn f(mm: *Machine) !u64 {
            mm.regs.x[0] = 0;
            mm.regs.pc = 0x10000;
            try expectEv(mm, mach.EV_SYSCALL, mm.run(100));
            return mm.regs.x[0];
        }
    }.f;
    put(&m, 0x10000, 1);
    try t.expectEqual(@as(u64, 1), try go(&m));
    // The kernel rewrites the page and flushes it.
    put(&m, 0x10000, 2);
    m.cpu.flushRange(0x10000, 0x11000);
    try t.expectEqual(@as(u64, 2), try go(&m));
    // A COW copy with a change at a new physical page.
    const pa2 = m.frame();
    @memcpy(m.bytes(pa2), m.bytes(pa));
    m.map(0x10000, pa2, R | X); // flushes
    put(&m, 0x10000, 3);
    try t.expectEqual(@as(u64, 3), try go(&m));
    // set_pgd drops everything (same table here).
    put(&m, 0x10000, 4);
    kwemu.setPgd(m.cpu, m.root);
    try t.expectEqual(@as(u64, 4), try go(&m));
    // Without a flush, the decoded block stays (as on hardware without
    // IC IVAU); the guest's IC IVAU of the line makes it visible.
    put(&m, 0x10000, 5);
    try t.expectEqual(@as(u64, 4), try go(&m));
    m.regs.pc = 0x20000;
    try expectEv(&m, mach.EV_SYSCALL, m.run(100));
    try t.expectEqual(@as(u64, 5), try go(&m));
}

test "a64 tier: a flush of everything drops every exec-TLB entry, whether its fill log holds them or overflowed" {
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    // Frame A at 303 pages, the last three 4 MiB above the first three
    // (second ways of their exec-TLB sets); frame B replaces one of them.
    const pa = m.frame();
    const pb = m.frame();
    const va = struct {
        fn f(i: usize) u64 {
            return if (i < 300) 0x10000 + @as(u64, i) * 0x1000 else 0x410000 + @as(u64, i - 300) * 0x1000;
        }
    }.f;
    for (0..303) |i| m.map(va(i), pa, R | X);
    const put = struct {
        fn f(mm: *Machine, frame: u64, imm: u32) void {
            const w = [_]u32{ A.addi(0, 0, imm), A.svc };
            @memcpy(mm.bytes(frame)[0..8], std.mem.sliceAsBytes(&w));
        }
    }.f;
    const go = struct {
        fn f(mm: *Machine, pc: u64) !u64 {
            mm.regs.x[0] = 0;
            mm.regs.pc = pc;
            try expectEv(mm, mach.EV_SYSCALL, mm.run(100));
            return mm.regs.x[0];
        }
    }.f;
    put(&m, pb, 99);
    // Pages run before the flush: two ways of one set and another set;
    // as many sets as the log holds; one more; all; a few after an overflow.
    var all: [303]usize = undefined;
    for (&all, 0..) |*p, i| p.* = i;
    const rounds = [_][]const usize{ &.{ 302, 2, 301 }, all[0..kwemu.xlog_len], all[0 .. kwemu.xlog_len + 1], &all, &.{ 5, 300, 0 } };
    var imm: u32 = 1;
    for (rounds) |pages| {
        put(&m, pa, imm);
        kwemu.setPgd(m.cpu, m.root);
        for (pages) |p| try t.expectEqual(@as(u64, imm), try go(&m, va(p)));
        // Rewritten behind kwemu's back: the blocks stay trusted.
        put(&m, pa, imm + 1);
        try t.expectEqual(@as(u64, imm), try go(&m, va(pages[0])));
        // The first page now maps frame B (a map flushes everything): an
        // entry that survived would run frame A there (its translation),
        // or the old block elsewhere (its generation).
        m.map(va(pages[0]), pb, R | X);
        for (0..303) |i| try t.expectEqual(@as(u64, if (i == pages[0]) 99 else imm + 1), try go(&m, va(i)));
        m.map(va(pages[0]), pa, R | X);
        imm += 2;
    }
}

test "a64 tier: IC IVAU on another CPU makes this CPU's decoded code stale (code epoch)" {
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    const other = try m.newCpu();
    defer m.freeCpu(other);
    const pa = m.frame();
    m.map(0x10000, pa, R | W | X);
    other.flushAll();
    const put = struct {
        fn f(mm: *Machine, imm: u32) void {
            const w = [_]u32{ A.addi(0, 0, imm), A.svc };
            @memcpy(mm.at(0x10000)[0..8], std.mem.sliceAsBytes(&w));
        }
    }.f;
    put(&m, 1);
    const go = struct {
        fn f(mm: *Machine) !u64 {
            mm.regs.x[0] = 0;
            mm.regs.pc = 0x10000;
            try expectEv(mm, mach.EV_SYSCALL, mm.run(100));
            return mm.regs.x[0];
        }
    }.f;
    var r2: c.Regs = .{};
    // The other CPU's program (mapped first: a map flushes this CPU).
    m.code(0x20000, &.{
        A.movz(9, 1, 1), // x9 = 0x10000
        A.movz(1, @truncate(A.addi(0, 0, 7) & 0xffff), 0),
        A.movk(1, @truncate(A.addi(0, 0, 7) >> 16), 1),
        A.strw(1, 9, 0),
        A.svc,
        A.icivau(9),
        A.svc,
    });
    try t.expectEqual(@as(u64, 1), try go(&m)); // decoded on this CPU
    // The other CPU stores new code (its stores are not tracked here)...
    other.flushAll();
    r2.pc = 0x20000;
    other.budget = 100;
    try t.expectEqual(@as(u32, mach.EV_SYSCALL), tier.run(other, &r2));
    // ...and without IC IVAU this CPU keeps running what it decoded.
    try t.expectEqual(@as(u64, 1), try go(&m));
    // IC IVAU there: here the next kw_run sees it.
    other.budget = 100;
    try t.expectEqual(@as(u32, mach.EV_SYSCALL), tier.run(other, &r2));
    try t.expectEqual(@as(u64, 7), try go(&m));
}

test "a64 tier: IC IVAU on another CPU reaches a CPU inside kw_run at its next block boundary" {
    // Needs host threads (not in the wasm64 unit tests).
    if (@import("builtin").single_threaded) return error.SkipZigTest else return crossCpuInsideRun();
}

fn crossCpuInsideRun() !void {
    // CPU A spins in one kw_run: `loop: add x5, x5, #1; str x5, [x6];
    // bl f; cbz x0, loop; svc` where f is `mov x0, #0; ret`. CPU B (another
    // thread), once A is looping, rewrites f to return 1 and executes
    // IC IVAU. A must leave the loop by the SVC, without returning to the
    // kernel in between.
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    const other = try m.newCpu();
    defer m.freeCpu(other);
    m.map(0x10000, m.frame(), R | W | X);
    m.mapData(0x40000, 1);
    const f = 0x10800;
    m.code(0x20000, &.{
        A.movz(9, @truncate(f), 0),
        A.movk(9, @truncate(f >> 16), 1),
        A.movz(1, @truncate(A.movz(0, 1, 0) & 0xffff), 0),
        A.movk(1, @truncate(A.movz(0, 1, 0) >> 16), 1),
        A.strw(1, 9, 0),
        A.icivau(9),
        A.svc,
    });
    other.flushAll();
    const loop = [_]u32{ A.addi(5, 5, 1), A.strx(5, 6, 0), A.bl(@intCast((f - 0x10008) / 4)), A.cbz(0, -3), A.svc };
    @memcpy(m.at(0x10000)[0..20], std.mem.sliceAsBytes(&loop));
    const fw = [_]u32{ A.movz(0, 0, 0), A.ret };
    @memcpy(m.at(f)[0..8], std.mem.sliceAsBytes(&fw));
    m.cpu.flushAll();
    m.regs.x[6] = 0x40000;
    m.regs.pc = 0x10000;
    const counter: *volatile u64 = @ptrCast(@alignCast(m.at(0x40000).ptr));
    const B = struct {
        fn run(cpu: *Cpu, cnt: *volatile u64) void {
            while (cnt.* < 1000) std.atomic.spinLoopHint();
            var r: c.Regs = .{};
            r.pc = 0x20000;
            cpu.budget = 100;
            _ = tier.run(cpu, &r);
        }
    };
    const th = try std.Thread.spawn(.{}, B.run, .{ other, counter });
    const ev = m.run(100_000_000);
    th.join();
    try expectEv(&m, mach.EV_SYSCALL, ev);
    try t.expectEqual(@as(u64, 1), m.regs.x[0]);
}

// ---- exactness -------------------------------------------------------------------

test "a64 tier: a fault in the middle of a block is precise" {
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    m.code(0x10000, &.{ A.addi(0, 0, 1), A.addi(1, 1, 1), A.ldrx(2, 3, 0), A.addi(4, 4, 1), A.svc });
    m.regs.x[3] = 0x70000; // unmapped
    try expectEv(&m, mach.EV_FAULT, m.run(1000));
    try t.expectEqual(@as(u64, 0x10008), m.regs.pc);
    try t.expectEqual(@as(u64, 2), m.cpu.icount);
    try t.expectEqual(@as(u64, 998), m.cpu.budget);
    try t.expectEqual(@as(u64, 1), m.regs.x[0]);
    try t.expectEqual(@as(u64, 0), m.regs.x[4]);
    try t.expectEqual(@as(u64, 0x70000), m.cpu.ev.addr);
    // A store pair whose second half is on an unmapped page: nothing written.
    m.mapData(0x40000, 1);
    m.code(0x11000, &.{ 0xa900_0ca2, A.svc }); // stp x2, x3, [x5]
    m.regs.x[5] = 0x40ff8;
    m.regs.x[2] = 0x1111;
    m.regs.x[3] = 0x2222;
    m.regs.pc = 0x11000;
    try expectEv(&m, mach.EV_FAULT, m.run(1000));
    try t.expectEqual(@as(u64, 0x11000), m.regs.pc);
    try t.expectEqual(@as(u64, 0x41000), m.cpu.ev.addr); // the first byte that faults
    try t.expectEqual(@as(u64, 0), std.mem.readInt(u64, m.at(0x40ff8)[0..8], .little));
}

test "a64 tier: a store across a page end faults at its first byte in the faulting page" {
    const Case = struct { word: u32, size: u64 };
    const cases = [_]Case{
        .{ .word = 0x2881_0c02, .size = 8 }, // stp w2, w3, [x0], #8
        .{ .word = 0xa900_0c02, .size = 16 }, // stp x2, x3, [x0]
        .{ .word = 0xa881_0c02, .size = 16 }, // stp x2, x3, [x0], #16
        .{ .word = 0x6c81_1404, .size = 16 }, // stp d4, d5, [x0], #16
        .{ .word = 0xac81_1404, .size = 32 }, // stp q4, q5, [x0], #32
        .{ .word = 0x3d80_0005, .size = 16 }, // str q5, [x0]
        .{ .word = 0x3c81_0405, .size = 16 }, // str q5, [x0], #16
        .{ .word = 0x4c00_2004, .size = 64 }, // st1 {v4.16b-v7.16b}, [x0]
        .{ .word = 0x4c9f_2004, .size = 64 }, // st1 {v4.16b-v7.16b}, [x0], #64
        .{ .word = 0x4c9f_8004, .size = 32 }, // st2 {v4.16b, v5.16b}, [x0], #32
        .{ .word = 0x4c9f_4004, .size = 48 }, // st3 {v4.16b-v6.16b}, [x0], #48
        .{ .word = 0x4c9f_0004, .size = 64 }, // st4 {v4.16b-v7.16b}, [x0], #64
        .{ .word = 0x4dbf_a404, .size = 32 }, // st4 {v4.d-v7.d}[1], [x0], #32
    };
    const Engine = enum { reference, tier, jit };
    const page0 = 0x40000;
    const page1 = 0x41000;
    for ([_]Engine{ .reference, .tier, .jit }) |engine| {
        if (engine == .jit and !jc.enabled) continue;
        for (cases) |case| {
            var m = try Machine.init(t.allocator);
            defer m.deinit();
            if (jc.enabled) m.cpu.priv.jit.threshold = if (engine == .jit) 1 else jc.never;
            const pa0 = m.frame();
            const pa1 = m.frame();
            m.code(0x10000, &.{ A.addi(1, 1, 1), case.word, A.svc });
            m.map(page0, pa0, R | W);
            for (2..4) |i| m.regs.x[i] = 0x1111_1111_1111_1111 * @as(u64, i);
            for (4..8) |i| m.regs.v[i] = @as(u128, 0x1111_1111_1111_1111_1111_1111_1111_1111) * i;
            const go = struct {
                fn go(mm: *Machine, e: Engine, va: u64) u32 {
                    mm.regs.pc = 0x10000;
                    mm.regs.x[0] = va;
                    return if (e == .reference) mm.runRef(100) else mm.run(100);
                }
            }.go;
            // Within a page the store completes (and its block is compiled).
            for (0..2) |_| try expectEv(&m, mach.EV_SYSCALL, go(&m, engine, page0));
            try t.expect(!std.mem.allEqual(u8, m.bytes(pa0)[0..@intCast(case.size)], 0));
            if (jc.enabled and engine == .jit) try t.expect(m.cpu.priv.jit.compiles >= 1);

            // The protection of each page (0: unmapped), and whether the
            // first one faults.
            const Pages = struct { p0: u64, p1: u64, first: bool };
            for ([_]Pages{
                .{ .p0 = R | W, .p1 = 0, .first = false },
                .{ .p0 = R | W, .p1 = R, .first = false },
                .{ .p0 = R, .p1 = R | W, .first = true },
                .{ .p0 = 0, .p1 = R | W, .first = true },
                .{ .p0 = R, .p1 = 0, .first = true },
            }) |pages| {
                if (pages.p0 != 0) m.map(page0, pa0, pages.p0) else m.unmap(page0);
                if (pages.p1 != 0) m.map(page1, pa1, pages.p1) else m.unmap(page1);
                for ([_]u64{ 1, case.size / 2, case.size - 1 }) |before| {
                    @memset(m.bytes(pa0), 0xa5);
                    @memset(m.bytes(pa1), 0xa5);
                    const va = page1 - before;
                    // A warm TLB for the page the store starts in.
                    if (!pages.first) try m.cpu.probe(va, .write);
                    try expectEv(&m, mach.EV_FAULT, go(&m, engine, va));
                    try t.expectEqual(if (pages.first) va else page1, m.cpu.ev.addr);
                    try t.expectEqual(@as(u32, 1), m.cpu.ev.access);
                    try t.expectEqual(@as(u64, 0x10004), m.regs.pc);
                    try t.expectEqual(va, m.regs.x[0]); // no writeback
                    try t.expect(std.mem.allEqual(u8, m.bytes(pa0), 0xa5));
                    try t.expect(std.mem.allEqual(u8, m.bytes(pa1), 0xa5));
                }
            }
        }
    }
}

test "a64 tier: budgets that end inside a block, and the interrupt poll at block ends" {
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    var words: [40]u32 = undefined;
    for (&words) |*w| w.* = A.addi(0, 0, 1);
    words[39] = A.b(-39);
    m.code(0x10000, &words);
    for (1..200) |budget| {
        m.regs.x[0] = 0;
        m.regs.pc = 0x10000;
        const ic = m.cpu.icount;
        try expectEv(&m, mach.EV_BUDGET, m.run(budget));
        try t.expectEqual(ic + budget, m.cpu.icount);
        try t.expectEqual(@as(u64, budget - budget / 40), m.regs.x[0]);
        try t.expectEqual(0x10000 + (budget % 40) * 4, m.regs.pc);
        try t.expectEqual(@intFromEnum(tier.StopTier.budget), m.cpu.priv.a64.stop_tier);
    }
    // Interrupt: a doorbell rung by a store is seen at the end of that block.
    m.mapData(0x40000, 1);
    const bell: *volatile u32 = @ptrCast(@alignCast(m.at(0x40000).ptr));
    m.cpu.irq_pending = bell;
    var body: [64]u32 = undefined;
    for (&body) |*w| w.* = A.addi(0, 0, 1);
    body[10] = A.strw(5, 6, 0); // ring
    body[63] = A.b(-63);
    m.code(0x12000, &body);
    m.regs.x[5] = 1;
    m.regs.x[6] = 0x40000;
    m.regs.pc = 0x12000;
    const ic = m.cpu.icount;
    try expectEv(&m, mach.EV_INTERRUPT, m.run(100000));
    try t.expect(m.cpu.icount - ic <= 64);
    try t.expect(m.cpu.icount - ic >= 11);
    // The stop names the tier that saw it and the block that ran before
    // (kw_debug_last_stop): this one, decoded or compiled.
    const st = m.cpu.priv.a64.stop_tier;
    try t.expect(st == @intFromEnum(tier.StopTier.decoded) or st == @intFromEnum(tier.StopTier.compiled) or
        st == @intFromEnum(tier.StopTier.reference));
    try t.expectEqual(@as(u64, if (@import("run.zig").use_ref) 0 else 0x12000), m.cpu.priv.a64.stop_block);
    // Still pending: the next kw_run returns at its entry, having run nothing.
    const ic2 = m.cpu.icount;
    try expectEv(&m, mach.EV_INTERRUPT, m.run(100000));
    try t.expectEqual(ic2, m.cpu.icount);
    try t.expectEqual(@intFromEnum(tier.StopTier.entry), m.cpu.priv.a64.stop_tier);
    try t.expectEqual(@as(u64, 0), m.cpu.priv.a64.stop_block);
    bell.* = 0;
    m.cpu.irq_pending = null;
}

test "a64 tier: an interrupt stop inside a compiled region names the member that ran last" {
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    m.mapData(0x40000, 1);
    const bell: *volatile u32 = @ptrCast(@alignCast(m.at(0x40000).ptr));
    // A chain of four blocks on one page, A -> B -> C -> D -> A, no self
    // loop; C stores x5 into the doorbell. Indirect branches end each block
    // (direct ones in the page are followed into one superblock).
    var page = [_]u32{0} ** (0x400 / 4);
    page[0x000 / 4 ..][0..3].* = .{ A.addi(0, 0, 1), A.addi(1, 1, 1), A.br(7) }; // A
    page[0x100 / 4 ..][0..2].* = .{ A.addi(0, 0, 1), A.br(8) }; // B
    page[0x200 / 4 ..][0..3].* = .{ A.strw(5, 6, 0), A.addi(0, 0, 1), A.br(9) }; // C
    page[0x300 / 4 ..][0..2].* = .{ A.addi(0, 0, 1), A.br(10) }; // D
    m.code(0x10000, &page);
    m.regs.x[6] = 0x40000;
    m.regs.x[7] = 0x10100;
    m.regs.x[8] = 0x10200;
    m.regs.x[9] = 0x10300;
    m.regs.x[10] = 0x10000;
    m.regs.pc = 0x10000;
    // Warm up with a silent doorbell: everything compiled, into one region
    // (one module per page), and the doorbell's page in the data TLB.
    m.cpu.irq_pending = bell;
    try expectEv(&m, mach.EV_BUDGET, m.run(100000));
    // Ring it: C's store raises the interrupt, D's checked entry sees it.
    m.regs.x[5] = 1;
    m.regs.pc = 0x10000;
    const entries = if (jc.enabled) m.cpu.priv.jit.entries else 0;
    try expectEv(&m, mach.EV_INTERRUPT, m.run(100000));
    try t.expectEqual(@as(u64, 0x10300), m.regs.pc);
    if (@import("run.zig").use_ref) {
        try t.expectEqual(@as(u64, 0), m.cpu.priv.a64.stop_block);
    } else {
        try t.expectEqual(@as(u64, 0x10200), m.cpu.priv.a64.stop_block);
        if (jc.enabled) {
            // One entry into the region at A, which ran on to C.
            try t.expectEqual(entries + 1, m.cpu.priv.jit.entries);
            try t.expectEqual(@intFromEnum(tier.StopTier.compiled), m.cpu.priv.a64.stop_tier);
        } else try t.expectEqual(@intFromEnum(tier.StopTier.decoded), m.cpu.priv.a64.stop_tier);
    }
    bell.* = 0;
    m.cpu.irq_pending = null;
}

const SpForm = struct { word: u32, name: []const u8 };
/// Loads and stores with SP as the base, one or more per group file and
/// index mode.
const sp_forms = [_]SpForm{
    .{ .word = 0xf940_03e2, .name = "ldr x2, [sp]" },
    .{ .word = 0xf940_07e2, .name = "ldr x2, [sp, #8]" },
    .{ .word = 0xf840_83e2, .name = "ldur x2, [sp, #8]" },
    .{ .word = 0x3940_03e2, .name = "ldrb w2, [sp]" },
    .{ .word = 0x7980_03e2, .name = "ldrsh x2, [sp]" },
    .{ .word = 0xf940_03ff, .name = "ldr xzr, [sp]" },
    .{ .word = 0xf867_6be2, .name = "ldr x2, [sp, x7]" },
    .{ .word = 0xf841_07e2, .name = "ldr x2, [sp], #16" },
    .{ .word = 0xf840_8fe2, .name = "ldr x2, [sp, #8]!" },
    .{ .word = 0xf900_03e3, .name = "str x3, [sp]" },
    .{ .word = 0x3900_0fe3, .name = "strb w3, [sp, #3]" },
    .{ .word = 0xf827_6be3, .name = "str x3, [sp, x7]" },
    .{ .word = 0xf81f_0fe3, .name = "str x3, [sp, #-16]!" },
    .{ .word = 0xf800_87e3, .name = "str x3, [sp], #8" },
    .{ .word = 0xa940_13e2, .name = "ldp x2, x4, [sp]" },
    .{ .word = 0xa940_7be2, .name = "ldp x2, x30, [sp]" },
    .{ .word = 0xa8c1_13e2, .name = "ldp x2, x4, [sp], #16" },
    .{ .word = 0x2940_13e2, .name = "ldp w2, w4, [sp]" },
    .{ .word = 0xa9bf_13e3, .name = "stp x3, x4, [sp, #-16]!" },
    .{ .word = 0xa800_93e3, .name = "stnp x3, x4, [sp, #8]" },
    .{ .word = 0x6d40_0be1, .name = "ldp d1, d2, [sp]" },
    .{ .word = 0xad00_0be1, .name = "stp q1, q2, [sp]" },
    .{ .word = 0xfd40_03e1, .name = "ldr d1, [sp]" },
    .{ .word = 0x3dc0_03e1, .name = "ldr q1, [sp]" },
    .{ .word = 0x3c9f_0fe1, .name = "str q1, [sp, #-16]!" },
    .{ .word = 0x4c40_7fe1, .name = "ld1 {v1.2d}, [sp]" },
    .{ .word = 0x0cdf_7fe1, .name = "ld1 {v1.1d}, [sp], #8" },
    .{ .word = 0x4c87_7fe1, .name = "st1 {v1.2d}, [sp], x7" },
    .{ .word = 0x0d00_83e1, .name = "st1 {v1.s}[0], [sp]" },
    .{ .word = 0x4d40_cfe1, .name = "ld1r {v1.2d}, [sp]" },
    .{ .word = 0xc85f_7fe2, .name = "ldxr x2, [sp]" },
    .{ .word = 0x085f_7fe2, .name = "ldxrb w2, [sp]" },
    .{ .word = 0xc85f_ffe2, .name = "ldaxr x2, [sp]" },
    .{ .word = 0xc802_7fe3, .name = "stxr w2, x3, [sp]" },
    .{ .word = 0xc87f_13e2, .name = "ldxp x2, x4, [sp]" },
    .{ .word = 0xc822_13e3, .name = "stxp w2, x3, x4, [sp]" },
    .{ .word = 0xc8df_ffe2, .name = "ldar x2, [sp]" },
    .{ .word = 0xc89f_ffe3, .name = "stlr x3, [sp]" },
    .{ .word = 0xf8bf_c3e2, .name = "ldapr x2, [sp]" },
    .{ .word = 0xd940_83e2, .name = "ldapur x2, [sp, #8]" },
    .{ .word = 0xd900_83e3, .name = "stlur x3, [sp, #8]" },
    .{ .word = 0xf823_03e2, .name = "ldadd x3, x2, [sp]" },
    .{ .word = 0xf823_83e2, .name = "swp x3, x2, [sp]" },
    .{ .word = 0xc8a2_7fe3, .name = "cas x2, x3, [sp]" },
    .{ .word = 0x4822_7fe4, .name = "casp x2, x3, x4, x5, [sp]" },
};
/// Words that only look like it, or use SP otherwise.
const sp_no_access = [_]SpForm{
    .{ .word = 0xf980_03e0, .name = "prfm pldl1keep, [sp]" },
    .{ .word = 0xf880_03e0, .name = "prfum pldl1keep, [sp]" },
    .{ .word = 0xf8a7_6be0, .name = "prfm pldl1keep, [sp, x7]" },
    .{ .word = 0x9100_23e2, .name = "add x2, sp, #8" },
    .{ .word = 0x9100_03e2, .name = "mov x2, sp" },
    .{ .word = 0xd100_23ff, .name = "sub sp, sp, #8" },
    .{ .word = 0x9100_003f, .name = "mov sp, x1" },
    .{ .word = 0xf940_0022, .name = "ldr x2, [x1]" },
    .{ .word = 0xf900_003f, .name = "str xzr, [x1]" },
    .{ .word = 0x5800_0042, .name = "ldr x2, . + 8" },
};

fn spMachine(sp: u64, word: u32) !Machine {
    var m = try Machine.init(t.allocator);
    m.mapData(0x40000, 1);
    for (m.at(0x40000), 0..) |*b, i| b.* = @truncate(i *% 7 +% 3);
    m.code(0x10000, &.{ A.movz(9, 9, 0), word, A.nop, A.svc, A.nop, A.nop });
    for (0..9) |i| m.regs.x[i] = 0x1111 * (i + 1);
    m.regs.x[1] = 0x40108;
    m.regs.x[7] = 16;
    for (&m.regs.v, 0..) |*v, i| v.* = @as(u128, 0x0123_4567_89ab_cdef) * (i + 1);
    m.regs.sp = sp;
    return m;
}

test "a64 tier: SP alignment: an access with a misaligned SP as its base faults with SP as the address and no effect" {
    for (sp_forms) |f| for ([_]u64{ 0x40808, 0x40801, 0x4080f, 0x90008 }) |sp| for ([_]bool{ false, true }) |ref| {
        errdefer std.debug.print("{s}, sp 0x{x}, {s}\n", .{ f.name, sp, if (ref) "reference" else "kw_run" });
        var m = try spMachine(0x40800, f.word);
        defer m.deinit();
        // Aligned: no fault. This also decodes (and compiles) the block and
        // fills the TLBs, so that the next run is the fast path.
        for (0..2) |_| {
            m.regs.sp = 0x40800;
            m.regs.pc = 0x10000;
            try expectEv(&m, mach.EV_SYSCALL, if (ref) m.runRef(100) else m.run(100));
        }
        var fresh = try spMachine(sp, f.word);
        defer fresh.deinit();
        m.regs = fresh.regs;
        const mem = try t.allocator.dupe(u8, m.at(0x40000));
        defer t.allocator.free(mem);
        const n = m.cpu.icount;
        try expectEv(&m, mach.EV_MISALIGNED, if (ref) m.runRef(100) else m.run(100));
        try t.expectEqual(sp, m.cpu.ev.addr);
        try t.expectEqual(@as(u32, 1), m.cpu.ev.access);
        try t.expectEqual(n + 1, m.cpu.icount);
        fresh.regs.x[9] = 9;
        fresh.regs.pc = 0x10004;
        try t.expect(std.mem.eql(u8, std.mem.asBytes(&fresh.regs), std.mem.asBytes(&m.regs)));
        try t.expectEqualSlices(u8, mem, m.at(0x40000));
    };
}

test "a64 tier: SP alignment: aligned accesses match the reference, and a misaligned SP without an access does not fault" {
    for (sp_forms) |f| {
        errdefer std.debug.print("{s}\n", .{f.name});
        try spSame(0x40800, f.word);
    }
    for (sp_no_access) |f| for ([_]u64{ 0x40800, 0x40808 }) |sp| {
        errdefer std.debug.print("{s}, sp 0x{x}\n", .{ f.name, sp });
        try spSame(sp, f.word);
    };
}

test "a64 tier: SP alignment: a data alignment fault at the address in a misaligned SP is not one of SP" {
    // ldxr x2, [x5] with x5 = sp; ldapur x2, [sp, #1] with an aligned SP
    for ([_]u32{ 0xc85f_7ca2, 0xd940_13e2 }, [_]u64{ 0x40801, 0x40800 }) |w, sp| for ([_]bool{ false, true }) |ref| {
        var m = try spMachine(sp, w);
        defer m.deinit();
        m.regs.x[5] = sp;
        try expectEv(&m, mach.EV_MISALIGNED, if (ref) m.runRef(100) else m.run(100));
        try t.expectEqual(@as(u64, 0x40801), m.cpu.ev.addr);
        try t.expectEqual(@as(u32, 0), m.cpu.ev.access);
    };
}

fn spSame(sp: u64, word: u32) !void {
    var a = try spMachine(sp, word);
    defer a.deinit();
    var r = try spMachine(sp, word);
    defer r.deinit();
    try expectEv(&r, mach.EV_SYSCALL, r.runRef(100));
    try expectEv(&a, mach.EV_SYSCALL, a.run(100));
    try t.expect(std.mem.eql(u8, std.mem.asBytes(&a.regs), std.mem.asBytes(&r.regs)));
    try t.expectEqualSlices(u8, r.at(0x40000), a.at(0x40000));
}

/// SP is x1 in every pass, misaligned after x3 passes.
const sp_loops = [_][]const u32{
    // One loop: the block after the MOV runs the access.
    &.{
        0x9100_003f, // mov sp, x1
        0xf940_03e2, // ldr x2, [sp]
        A.subsi(3, 3, 1),
        0x9a81_00a1, // csel x1, x5, x1, eq
        A.b(-4),
    },
    // SP decremented past a multiple of 16 by a store's writeback.
    &.{
        0x9100_003f, // mov sp, x1
        0xf81f_0fe2, // str x2, [sp, #-16]!
        A.subsi(3, 3, 1),
        A.bcond(1, 2), // b.ne . + 8
        0xf800_87e2, // str x2, [sp], #8
        0xa940_13e2, // ldp x2, x4, [sp]
        A.b(-6),
    },
    // Through a call and a return.
    &.{
        A.bl(2),
        A.b(-1),
        A.subsi(3, 3, 1),
        0x9a81_00a1, // csel x1, x5, x1, eq
        0x9100_003f, // mov sp, x1
        0xa940_13e2, // ldp x2, x4, [sp]
        A.ret,
    },
    // A block that would end with the MOV (or ADD) right before its own start.
    &.{
        0x9100_003f, // mov sp, x1
        A.b(3),
        A.nop,
        0x9100_003f, // mov sp, x1
        0xf940_03e2, // ldr x2, [sp]
        A.subsi(3, 3, 1),
        0x9a81_00a1, // csel x1, x5, x1, eq
        A.b(-5),
    },
    // A self-loop that keeps SP as it is.
    &.{
        0x9100_003f, // mov sp, x1
        0xf940_03e2, // ldr x2, [sp]
        A.subsi(6, 6, 1),
        A.bcond(1, -2), // b.ne . - 8
        A.movz(6, 5, 0),
        A.subsi(3, 3, 1),
        0x9a81_00a1, // csel x1, x5, x1, eq
        A.b(-7),
    },
    // The MOV (or ADD) as the last of `max_block` instructions.
    &([_]u32{A.addi(8, 8, 1)} ** (tier.max_block - 1) ++ [_]u32{
        0x9100_003f, // mov sp, x1
        0xf940_03e2, // ldr x2, [sp]
        A.subsi(3, 3, 1),
        0x9a81_00a1, // csel x1, x5, x1, eq
        A.b(-(tier.max_block + 3)),
    }),
    // A writeback whose store hits decoded code of another page in the pass
    // that leaves SP misaligned: the block ends early (SMC).
    &.{
        0x9100_003f, // mov sp, x1
        0x0c87_7fe1, // st1 {v1.1d}, [sp], x7
        0xf940_03e2, // ldr x2, [sp]
        A.subsi(3, 3, 1),
        0x9a81_0161, // csel x1, x11, x1, eq
        0x9a87_0127, // csel x7, x9, x7, eq
        A.bl(1024 - 6), // to the second page: nop, nop, nop, ret
        A.b(-7),
    },
};

test "a64 jit: SP alignment: a loop whose SP becomes misaligned faults at the access in compiled regions" {
    for (sp_loops, 0..) |loop, li| for ([_]u64{ 1, 7, 100, 5000 }) |slice| for (0..16) |mode| {
        errdefer std.debug.print("loop {d}, slices of {d}, mode {d}\n", .{ li, slice, mode });
        var ms: [2]Machine = .{ try Machine.init(t.allocator), try Machine.init(t.allocator) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.mapData(0x40000, 1);
            m.code(0x10000, loop);
            // The MOVs as they are (`mov_sp`), or as ADD SP, X1, XZR, which
            // ends its block.
            if (mode & 8 != 0) for (loop, 0..) |w, i| {
                if (w == 0x9100_003f) std.mem.writeInt(u32, m.at(0x10000 + 4 * i)[0..4], 0x8b3f_603f, .little);
            };
            m.regs.x[1] = 0x40800;
            m.regs.x[3] = 300;
            m.regs.x[5] = 0x40808;
            m.regs.x[6] = 5;
            const p2 = m.frame();
            m.map(0x11000, p2, R | W | X);
            for ([_]u32{ A.nop, A.nop, A.nop, A.ret }, 0..) |w, i| std.mem.writeInt(u32, m.bytes(p2)[4 * i ..][0..4], w, .little);
            m.regs.x[7] = 16;
            m.regs.x[9] = 8;
            m.regs.x[11] = 0x11000;
            m.regs.v[1] = 0xd503_201f_d503_201f; // nop, nop
        }
        if (jc.enabled) {
            const st = &ms[0].cpu.priv.jit;
            st.grow_threshold = 1;
            st.chain = mode & 1 != 0 and st.chain;
            if (mode & 4 != 0) { // every block a module of its own
                st.region_max = 1;
                st.grow_threshold = std.math.maxInt(u32);
            }
            if (mode & 2 != 0) st.caps |= jc.cap_v2 else st.caps &= ~jc.cap_v2;
        }
        while (true) {
            const kt = ms[0].run(slice);
            const kr = ms[1].runRef(slice);
            try t.expectEqual(kr, kt);
            try t.expectEqual(ms[1].cpu.icount, ms[0].cpu.icount);
            try t.expect(std.mem.eql(u8, std.mem.asBytes(&ms[0].regs), std.mem.asBytes(&ms[1].regs)));
            if (kt == mach.EV_BUDGET) continue;
            try expectEv(&ms[0], mach.EV_MISALIGNED, kt);
            try t.expectEqual(ms[1].cpu.ev.addr, ms[0].cpu.ev.addr);
            break;
        }
        try t.expectEqual(@as(u64, 8), ms[0].regs.sp & 15);
        try t.expectEqualSlices(u8, ms[1].at(0x40000), ms[0].at(0x40000));
        if (jc.enabled and slice >= 100) try t.expect(ms[0].cpu.priv.jit.entries > 0);
    };
}

/// One word of `spFuzz`: accesses through SP and changes of SP that mostly
/// keep it aligned, so that the code around them stays compiled. x12 and
/// x15 are the values that may be misaligned, x13 and x14 never are.
fn spWord(r: std.Random, i: usize, n: usize) u32 {
    const S = struct {
        fn off(rr: std.Random, at: usize, len: usize) i32 { // to a word of the program
            const lo: i32 = @max(-@as(i32, @intCast(at)), -90);
            const hi: i32 = @min(@as(i32, @intCast(len - at)) - 1, 90);
            return rr.intRangeAtMost(i32, lo, hi);
        }
    };
    return switch (r.uintLessThan(u32, 32)) {
        0...8 => while (true) {
            const w = sp_forms[r.uintLessThan(usize, sp_forms.len)].word;
            if (w != 0xa940_7be2) break w; // (x30 is a return address)
        },
        9 => sp_no_access[r.uintLessThan(usize, 5)].word,
        10 => 0x9100_019f, // mov sp, x12
        11 => 0x8b3f_619f, // add sp, x12, xzr
        12 => 0x9100_01bf, // mov sp, x13
        13 => 0x9100_01df, // mov sp, x14
        14 => 0x8b2f_63ff, // add sp, sp, x15
        15 => 0xcb2f_63ff, // sub sp, sp, x15
        16 => 0x927c_ed9f, // and sp, x12, #~15
        17 => 0xd100_83ff, // sub sp, sp, #32
        18 => 0x9100_83ff, // add sp, sp, #32
        19 => switch (r.uintLessThan(u32, 12)) {
            0 => 0x9100_23ff, // add sp, sp, #8
            1 => 0x0c9f_7fe1, // st1 {v1.1d}, [sp], #8
            2 => 0x6dbe_8be1, // stp d1, d2, [sp, #-24]!
            else => A.nop,
        },
        20, 21 => A.b(S.off(r, i, n)),
        22 => A.bl(S.off(r, i, n)),
        23 => A.ret,
        24, 25 => 0x3600_0000 | (r.uintLessThan(u32, 2) << 24) | (r.uintLessThan(u32, 6) << 19) | ((@as(u32, @bitCast(S.off(r, i, n))) & 0x3fff) << 5) | 10, // tbz/tbnz w10
        26, 27 => A.addi(10, 10, 1 + 2 * r.uintLessThan(u32, 8)),
        28 => 0x8b22_63e9, // add x9, sp, x2
        else => A.addi(8, 8, 1),
    };
}

/// Random programs of `spWord` in lockstep with the reference, with every
/// kind of region and transfer; between slices the "kernel" changes SP and
/// x12, as a signal, sigreturn or ptrace may.
fn spFuzz(gpa: std.mem.Allocator, seed: u64, slices: usize) !void {
    var prng = Rng.init(seed);
    const r = prng.random();
    var prog: [600]u32 = undefined;
    const n = 20 + r.uintLessThan(usize, prog.len - 20);
    var i: usize = 0;
    while (i < n) {
        if (r.uintLessThan(u32, 40) == 0) { // a run that fills a block
            const end = @min(n, i + 50 + r.uintLessThan(usize, 20));
            while (i < end) : (i += 1) prog[i] = A.addi(8, 8, 1);
        } else {
            prog[i] = spWord(r, i, n);
            i += 1;
        }
    }
    prog[n - 1] = A.b(-@as(i32, @intCast(n - 1)));
    const code: u64 = 0x10000;
    const mid: u64 = 0x42000;
    var ms: [2]Machine = .{ try Machine.init(gpa), try Machine.init(gpa) };
    defer for (&ms) |*m| m.deinit();
    for (&ms) |*m| {
        const pa = m.frame();
        @memcpy(m.bytes(pa)[0 .. 4 * n], std.mem.sliceAsBytes(prog[0..n]));
        m.map(code, pa, R | W | X);
        m.mapData(0x40000, 4);
        m.regs.pc = code;
        m.regs.sp = mid;
        m.regs.x[7] = 16;
        m.regs.x[12] = mid;
        m.regs.x[13] = mid + 0x100;
        m.regs.x[14] = mid - 0x340;
        m.regs.x[15] = 16;
        m.regs.x[30] = code;
    }
    if (jc.enabled) {
        const st = &ms[0].cpu.priv.jit;
        st.threshold = if (r.boolean()) 1 else 1 + r.uintLessThan(u32, 200);
        st.region_max = if (r.boolean()) 1 else 1 + r.uintLessThan(u32, jc.max_members);
        st.grow_threshold = if (r.boolean()) 1 else std.math.maxInt(u32);
        st.chain = r.uintLessThan(u32, 4) != 0 and st.chain;
        if (r.boolean()) st.caps |= jc.cap_v2 else st.caps &= ~jc.cap_v2;
    }
    for (0..slices) |k| {
        errdefer std.debug.print("a64 sp fuzz seed {d}: slice {d}, pc 0x{x} (reference 0x{x}), sp 0x{x} (0x{x})\n", .{ seed, k, ms[0].regs.pc, ms[1].regs.pc, ms[0].regs.sp, ms[1].regs.sp });
        const slice = 1 + r.uintLessThan(u64, if (r.boolean()) 100 else 1000);
        const kt = ms[0].run(slice);
        const kr = ms[1].runRef(slice);
        try t.expectEqual(kr, kt);
        try t.expectEqual(ms[1].cpu.icount, ms[0].cpu.icount);
        try t.expect(std.mem.eql(u8, std.mem.asBytes(&ms[0].regs), std.mem.asBytes(&ms[1].regs)));
        if (kt != mach.EV_BUDGET) try t.expect(std.mem.eql(u8, std.mem.asBytes(&ms[0].cpu.ev), std.mem.asBytes(&ms[1].cpu.ev)));
        if (k % 8 == 0) try t.expect(std.mem.eql(u8, ms[0].mem[0..@intCast(ms[0].next)], ms[1].mem[0..@intCast(ms[1].next)]));
        const what = r.uintLessThan(u32, 24);
        const odd = 1 + r.uintLessThan(u64, 15);
        const into_code = code + 16 * r.uintLessThan(u64, 256);
        for (&ms) |*m| {
            switch (kt) {
                mach.EV_BUDGET => {},
                mach.EV_MISALIGNED => {
                    if (m.regs.pc & 3 != 0) m.regs.pc = code;
                    if (what % 4 == 0) m.regs.pc += 4 else m.regs.sp &= ~@as(u64, 15);
                },
                mach.EV_FAULT => {
                    m.regs.sp = mid;
                    if (m.regs.pc < code or m.regs.pc >= code + 4 * n) m.regs.pc = code else m.regs.pc += 4;
                },
                else => m.regs.pc = code,
            }
            switch (what) {
                0 => m.regs.sp = mid + odd,
                1 => m.regs.sp = mid,
                2 => m.regs.x[12] = mid + odd,
                3...5 => m.regs.x[12] = mid,
                6 => m.regs.x[15] = 8,
                7, 8 => m.regs.x[15] = 16,
                9 => m.regs.sp = into_code, // stores change the program
                10 => m.regs.pc = code,
                else => {},
            }
        }
    }
}

test "a64 tier fuzz: SP alignment: random programs around SP, tier (wasm64 unit tests: the JIT) vs reference" {
    // A program runs far longer than one of the block fuzz.
    const n: u64 = @max(options.a64_fuzz / 10, 300);
    for (0..n) |k| try spFuzz(t.allocator, options.a64_fuzz_seed + k, 100);
}

test "a64 tier: arena resets keep running the right code" {
    var m = try Machine.initSize(t.allocator, 64 << 20);
    defer m.deinit();
    // 12000 pages, each a block of 40 adds and a branch to the next page:
    // more ops than the arena holds.
    const n = 12000;
    var words: [41]u32 = undefined;
    for (0..40) |i| words[i] = A.addi(0, 0, 1);
    words[40] = A.b(@intCast((4096 - 160) / 4));
    for (0..n) |p| m.code(0x100000 + p * 4096, &words);
    m.code(0x100000 + n * 4096, &.{A.svc});
    m.regs.pc = 0x100000;
    try expectEv(&m, mach.EV_SYSCALL, m.run(1 << 40));
    try t.expectEqual(@as(u64, 40 * n), m.regs.x[0]);
    try t.expect(m.cpu.priv.ops_used < 41 * n);
}

// ---- randomized block fuzz -------------------------------------------------------

const code_va: u64 = 0x10000;
const code_pages = 2;
const data_va: u64 = 0x40000; // x20, x21, x22, sp: 4 RW pages
const lazy_va: u64 = 0x44000; // x23: mapped on its first fault, unmapped at random
const ro_va: u64 = 0x45000; // x24: read only
const bell_off: u64 = 0xff0; // in the first data page

const Rng = std.Random.DefaultPrng;

/// Destination registers the generator may use (not the bases).
fn dst(r: std.Random) u32 {
    const v = r.uintLessThan(u32, 24);
    return if (v >= 19) v + 7 else v; // 0..18, 26..30 (x31 separately)
}
fn anyReg(r: std.Random) u32 {
    return r.uintLessThan(u32, 32);
}
fn base(r: std.Random) u32 {
    return switch (r.uintLessThan(u32, 6)) {
        0 => 20,
        1 => 21,
        2 => 22,
        3 => 23,
        4 => 24,
        else => 31,
    };
}

/// One random instruction (or a short sequence) at word index `i`.
fn gen(r: std.Random, out: []u32, i: usize) usize {
    const rd = dst(r);
    const rn = anyReg(r);
    const rm = if (r.uintLessThan(u32, 6) == 0) rn else anyReg(r); // equal operands now and then
    const sf: u32 = r.uintLessThan(u32, 2) << 31;
    const k = r.uintLessThan(u32, 100);
    const words_left = out.len - i;
    const off = struct {
        fn f(rr: std.Random, lo: i32, hi: i32) i32 {
            return rr.intRangeAtMost(i32, lo, hi);
        }
    }.f;
    var w: u32 = undefined;
    switch (k) {
        0...5 => w = 0x1100_0000 | sf | (r.uintLessThan(u32, 8) << 29) | (r.uintLessThan(u32, 2) << 22) | (r.uintLessThan(u32, 4096) << 10) | (rn << 5) | (if (r.boolean()) rd else 31), // add/sub imm
        6...9 => w = 0x0b00_0000 | sf | (r.uintLessThan(u32, 4) << 29) | (r.uintLessThan(u32, 4) << 22) | (rm << 16) | (r.uintLessThan(u32, 64) << 10) | (rn << 5) | (if (r.boolean()) rd else 31), // add/sub shifted
        10...12 => w = 0x0b20_0000 | sf | (r.uintLessThan(u32, 4) << 29) | (rm << 16) | (r.uintLessThan(u32, 8) << 13) | (r.uintLessThan(u32, 6) << 10) | (rn << 5) | (if (r.boolean()) rd else 31), // add/sub extended
        13...16 => w = 0x0a00_0000 | sf | (r.uintLessThan(u32, 4) << 29) | (r.uintLessThan(u32, 4) << 22) | (r.uintLessThan(u32, 2) << 21) | (rm << 16) | (r.uintLessThan(u32, 64) << 10) | (rn << 5) | (if (r.boolean()) rd else 31), // logical shifted
        17...19 => w = 0x1200_0000 | sf | (r.uintLessThan(u32, 4) << 29) | (r.uintLessThan(u32, 2) << 22) | (r.uintLessThan(u32, 4096) << 10) | (rn << 5) | (if (r.boolean()) rd else 31), // logical imm
        20...22 => w = 0x1280_0000 | sf | (r.uintLessThan(u32, 4) << 29) | (r.uintLessThan(u32, 4) << 21) | (r.uintLessThan(u32, 65536) << 5) | rd, // move wide
        23 => w = 0x1000_0000 | (r.uintLessThan(u32, 2) << 31) | (r.uintLessThan(u32, 4) << 29) | (r.uintLessThan(u32, 1 << 19) << 5) | rd, // adr, adrp
        24...27 => w = 0x1300_0000 | sf | (r.uintLessThan(u32, 4) << 29) | (if (sf != 0) @as(u32, 1) << 22 else 0) | (r.uintLessThan(u32, 64) << 16) | (r.uintLessThan(u32, 64) << 10) | (rn << 5) | rd, // bitfield
        28 => w = 0x1380_0000 | sf | (if (sf != 0) @as(u32, 1) << 22 else 0) | (rm << 16) | (r.uintLessThan(u32, 64) << 10) | (rn << 5) | rd, // extr
        29...31 => w = 0x1a40_0000 | sf | (r.uintLessThan(u32, 2) << 30) | (1 << 29) | (rm << 16) | (r.uintLessThan(u32, 16) << 12) | (r.uintLessThan(u32, 2) << 11) | (rn << 5) | r.uintLessThan(u32, 16), // ccmp/ccmn
        32...34 => w = 0x1a80_0000 | sf | (r.uintLessThan(u32, 2) << 30) | (rm << 16) | (r.uintLessThan(u32, 16) << 12) | (r.uintLessThan(u32, 2) << 10) | (rn << 5) | rd, // csel family
        35...36 => w = 0x1ac0_0000 | sf | (rm << 16) | (r.uintLessThan(u32, 16) << 10) | (rn << 5) | rd, // 2-source
        37...38 => w = 0x1b00_0000 | sf | (r.uintLessThan(u32, 8) << 21) | (rm << 16) | (r.uintLessThan(u32, 2) << 15) | (anyReg(r) << 10) | (rn << 5) | rd, // 3-source
        39 => w = switch (r.uintLessThan(u32, 4)) { // 1-source, ADC/SBC
            0 => 0x5ac0_0000 | sf | (r.uintLessThan(u32, 6) << 10) | (rn << 5) | rd,
            else => 0x1a00_0000 | sf | (r.uintLessThan(u32, 4) << 29) | (rm << 16) | (rn << 5) | rd,
        },
        40...54 => { // loads and stores, single register
            const size = r.uintLessThan(u32, 4);
            const v: u32 = if (r.uintLessThan(u32, 5) == 0) 1 else 0;
            const opc = r.uintLessThan(u32, 4);
            const rt = if (v == 1) anyReg(r) else if (opc & 1 == 0 or opc >= 2) (if (r.uintLessThan(u32, 8) == 0) 31 else dst(r)) else dst(r);
            const bn = base(r);
            w = 0x3800_0000 | (size << 30) | (v << 26) | (opc << 22) | (bn << 5) | rt;
            switch (r.uintLessThan(u32, 5)) {
                0, 1 => w |= (1 << 24) | (r.uintLessThan(u32, 64) << 10), // unsigned offset
                2 => w |= ((@as(u32, @bitCast(off(r, -256, 255))) & 0x1ff) << 12) | (r.uintLessThan(u32, 4) << 10), // unscaled, post, unpriv, pre
                3 => w |= (1 << 21) | (dst(r) << 16) | ((2 + 4 * r.uintLessThan(u32, 2) + r.uintLessThan(u32, 2)) << 13) | (r.uintLessThan(u32, 2) << 12) | (2 << 10), // register offset
                else => w |= ((@as(u32, @bitCast(off(r, -32, 32))) & 0x1ff) << 12) | (@as(u32, if (r.boolean()) 1 else 3) << 10), // pre/post small
            }
        },
        55...62 => { // pairs
            const v: u32 = if (r.uintLessThan(u32, 4) == 0) 1 else 0;
            const opc = r.uintLessThan(u32, 3);
            const l = r.uintLessThan(u32, 2);
            const t1 = if (v == 1) anyReg(r) else if (l == 1) dst(r) else anyReg(r);
            const t2 = if (v == 1) anyReg(r) else if (l == 1) dst(r) else anyReg(r);
            w = 0x2800_0000 | (opc << 30) | (v << 26) | (r.uintLessThan(u32, 4) << 23) | (l << 22) | ((@as(u32, @bitCast(off(r, -8, 8))) & 0x7f) << 15) | (t2 << 10) | (base(r) << 5) | t1;
        },
        63 => w = 0x1800_0000 | (r.uintLessThan(u32, 4) << 30) | (r.uintLessThan(u32, 2) << 26) | ((@as(u32, @bitCast(off(r, -200, 200))) & 0x7ffff) << 5) | dst(r), // literal
        64...68 => w = A.bcond(r.uintLessThan(u32, 16), off(r, -12, 24)),
        69...71 => w = (if (r.boolean()) @as(u32, 0x3400_0000) else 0xb400_0000) | (r.uintLessThan(u32, 2) << 24) | ((@as(u32, @bitCast(off(r, -12, 24))) & 0x7ffff) << 5) | anyReg(r), // cbz/cbnz
        72...73 => w = 0x3600_0000 | (r.uintLessThan(u32, 2) << 31) | (r.uintLessThan(u32, 2) << 24) | (r.uintLessThan(u32, 32) << 19) | ((@as(u32, @bitCast(off(r, -12, 24))) & 0x3fff) << 5) | anyReg(r), // tbz
        74...75 => w = A.b(off(r, -16, 40)),
        76 => w = A.bl(off(r, -16, 600)),
        77 => if (words_left >= 3) { // adr x16, target; [orr x16, x16, #tag;] br/blr x16
            const tgt: i32 = off(r, -20, 40);
            const imm: u32 = @bitCast(tgt * 4);
            out[i] = 0x1000_0000 | ((imm & 3) << 29) | (((imm >> 2) & 0x7ffff) << 5) | 16;
            var n: usize = 1;
            if (r.boolean()) {
                // bit 60, the top byte, or bit 55 (kept: faults)
                const masks = [_]u32{ 0xb244_0210, 0xb248_1e10, 0xb249_0210 };
                out[i + n] = masks[r.uintLessThan(usize, masks.len)];
                n += 1;
            }
            out[i + n] = (if (r.boolean()) @as(u32, 0xd61f_0000) else 0xd63f_0000) | (16 << 5);
            return n + 1;
        } else {
            w = A.nop;
        },
        78 => w = A.ret,
        79...80 => if (words_left >= 3) { // SMC: build a word, store it into the code
            const nw = A.addi(dst(r), dst(r), r.uintLessThan(u32, 4096));
            out[i] = A.movz(25, nw & 0xffff, 0);
            out[i + 1] = A.movk(25, nw >> 16, 1);
            out[i + 2] = 0xb900_0000 | (r.uintLessThan(u32, code_pages * 1024) << 10) | (19 << 5) | 25;
            return 3;
        } else {
            w = A.nop;
        },
        81 => w = switch (r.uintLessThan(u32, 4)) {
            0 => A.icivau(19),
            1 => A.isb,
            2 => 0xd503_3bbf, // dmb ish
            else => 0xd50b_7b20 | 19, // dc cvau, x19
        },
        82 => w = A.svc,
        83 => w = switch (r.uintLessThan(u32, 3)) {
            0 => 0xd420_0000, // brk #0
            1 => 0x0000_0000 | r.uintLessThan(u32, 65536), // udf
            else => r.int(u32),
        },
        84...87 => w = switch (r.uintLessThan(u32, 10)) { // FP and AdvSIMD
            0 => 0x1e60_2800 | (r.uintLessThan(u32, 32) << 16) | (r.uintLessThan(u32, 32) << 5) | r.uintLessThan(u32, 32), // fadd d
            1 => 0x9e67_0000 | (rn << 5) | r.uintLessThan(u32, 32), // fmov d, x
            2 => 0x6f00_e400 | r.uintLessThan(u32, 32), // movi v.2d, #0
            3 => 0x4ea0_1c00 | (r.uintLessThan(u32, 32) << 16) | (r.uintLessThan(u32, 32) << 5) | r.uintLessThan(u32, 32), // mov v.16b
            4 => 0x4ea0_8400 | (r.uintLessThan(u32, 32) << 16) | (r.uintLessThan(u32, 32) << 5) | r.uintLessThan(u32, 32), // add v.4s
            5 => 0x1e62_0000 | (rn << 5) | r.uintLessThan(u32, 32), // scvtf d, w
            6 => 0x1e60_2000 | (r.uintLessThan(u32, 32) << 16) | (r.uintLessThan(u32, 32) << 5), // fcmp d
            8 => 0x5e21_d800 | (r.uintLessThan(u32, 2) << 29) | (r.uintLessThan(u32, 2) << 22) | (r.uintLessThan(u32, 32) << 5) | r.uintLessThan(u32, 32), // scvtf/ucvtf s|d, s|d
            9 => 0x5ea1_b800 | (r.uintLessThan(u32, 2) << 29) | (r.uintLessThan(u32, 2) << 22) | (r.uintLessThan(u32, 32) << 5) | r.uintLessThan(u32, 32), // fcvtzs/fcvtzu s|d, s|d
            else => 0x9e66_0000 | (r.uintLessThan(u32, 32) << 5) | rd, // fmov x, d
        },
        88...89 => w = switch (r.uintLessThan(u32, 9)) { // system registers, FEAT_FlagM
            0 => 0xd53b_4200 | rd, // mrs nzcv
            1 => 0xd51b_4200 | rn, // msr nzcv
            2 => 0xd53b_d040 | rd, // mrs tpidr_el0
            3 => 0xd51b_d040 | rn, // msr tpidr_el0
            4 => 0xd53b_e040 | rd, // mrs cntvct_el0
            5 => 0xd500_401f, // cfinv
            6 => 0xba00_0400 | (r.uintLessThan(u32, 64) << 15) | (rn << 5) | r.uintLessThan(u32, 16), // rmif
            7 => 0x3a00_080d | (r.uintLessThan(u32, 2) << 14) | (rn << 5), // setf8, setf16
            else => 0xd53b_4400 | rd, // mrs fpcr
        },
        90 => w = switch (r.uintLessThan(u32, 3)) { // exclusives on x20
            0 => 0xc85f_7c00 | (20 << 5) | dst(r), // ldxr
            1 => 0xc800_7c00 | (dst(r) << 16) | (20 << 5) | anyReg(r), // stxr
            else => 0xc8df_fc00 | (20 << 5) | dst(r), // ldar
        },
        91 => w = 0xb900_0000 | (@as(u32, @intCast(bell_off / 4)) << 10) | (20 << 5) | 27, // str w27, [x20, #bell]: doorbell
        92 => { // LSE atomics on a base: LD<op>/SWP (some reserved o3/opc), CAS, CASP
            const size = r.uintLessThan(u32, 4);
            const ar = r.uintLessThan(u32, 4) << 22; // A, R
            const lo0 = (r.uintLessThan(u32, 2) << 22) | (r.uintLessThan(u32, 2) << 15); // CAS(P): L, o0
            const bn = base(r);
            const even = [_]u32{ 0, 2, 4, 6, 8, 10, 12, 14, 16, 26, 28, 30 }; // pairs that leave the bases alone
            w = switch (r.uintLessThan(u32, 5)) {
                0, 1 => 0x3820_0000 | (size << 30) | ar | (anyReg(r) << 16) | (r.uintLessThan(u32, if (r.uintLessThan(u32, 8) == 0) 16 else 9) << 12) | (bn << 5) | (if (r.uintLessThan(u32, 4) == 0) 31 else dst(r)),
                2, 3 => (size << 30) | 0x08a0_7c00 | lo0 | ((if (r.uintLessThan(u32, 6) == 0) 31 else dst(r)) << 16) | (bn << 5) | anyReg(r), // cas
                else => (r.uintLessThan(u32, 2) << 30) | 0x0820_7c00 | lo0 | (even[r.uintLessThan(usize, even.len)] << 16) | (bn << 5) | (2 * r.uintLessThan(u32, 16)), // casp
            };
        },
        93 => w = A.nop,
        else => w = 0x9100_0000 | (r.uintLessThan(u32, 64) << 10) | (rn << 5) | rd,
    }
    out[i] = w;
    return 1;
}

const Fz = struct {
    m: [2]Machine,
    lazy_pa: [2]u64 = .{ 0, 0 },
    rng: Rng,
    events: usize = 0,

    fn both(f: *Fz, comptime func: anytype, args: anytype) void {
        for (&f.m) |*m| @call(.auto, func, .{m} ++ args);
    }
};

fn fuzzSetup(gpa: std.mem.Allocator, seed: u64) !Fz {
    var f: Fz = .{ .m = .{ try Machine.init(gpa), try Machine.init(gpa) }, .rng = Rng.init(seed) };
    const r = f.rng.random();
    var prog: [code_pages * 1024]u32 = undefined;
    var i: usize = 0;
    while (i < prog.len) i += gen(r, &prog, i);
    var regs: c.Regs = .{};
    const edges = [_]u64{ 0, 1, 2, 0x7fff_ffff, 0x8000_0000, 0xffff_ffff, 0x1_0000_0000, 0x7fff_ffff_ffff_ffff, 0x8000_0000_0000_0000, std.math.maxInt(u64), 0xffff_ffff_8000_0000, 0x8000_0000_ffff_ffff };
    for (0..31) |k| regs.x[k] = switch (r.uintLessThan(u32, 8)) {
        0 => r.uintLessThan(u64, 16),
        1 => r.int(u64),
        2 => @as(u64, r.int(u32)),
        3 => 0 -% r.uintLessThan(u64, 16),
        4, 5 => edges[r.uintLessThan(usize, edges.len)],
        6 => if (k > 0) regs.x[r.uintLessThan(usize, k)] else 0, // equal operands
        else => r.uintLessThan(u64, 4096),
    };
    for (&regs.v) |*v| v.* = (@as(u128, r.int(u64)) << 64) | r.int(u64);
    regs.nzcv = r.uintLessThan(u32, 16) << 28;
    regs.x[19] = code_va;
    regs.x[20] = data_va + 64;
    regs.x[21] = data_va + 0x1000 + 512;
    regs.x[22] = data_va + 0x2000 + 2048;
    regs.x[23] = lazy_va + 1024;
    regs.x[24] = ro_va + 256;
    regs.x[27] = 1 + r.uintLessThan(u64, 1000);
    regs.sp = data_va + 0x3800;
    regs.pc = code_va;
    for (&f.m) |*m| {
        for (0..code_pages) |p| {
            const pa = m.frame();
            @memcpy(m.bytes(pa), std.mem.sliceAsBytes(prog[p * 1024 ..][0..1024]));
            m.map(code_va + p * 4096, pa, R | W | X);
        }
        for (0..4) |p| {
            const pa = m.frame();
            for (m.bytes(pa), 0..) |*b, j| b.* = @truncate(j *% 7 +% p *% 13 +% seed);
            m.map(data_va + p * 4096, pa, R | W);
        }
        const ro = m.frame();
        for (m.bytes(ro), 0..) |*b, j| b.* = @truncate(j *% 3);
        m.map(ro_va, ro, R);
        m.regs = regs;
    }
    // The tier's machine takes the doorbell; the reference runs to the
    // same instruction count (it would poll at other points).
    f.m[0].cpu.irq_pending = @ptrCast(@alignCast(f.m[0].at(data_va + bell_off).ptr));
    return f;
}

/// Totals of the JIT fuzz (wasm64 unit tests).
var jit_totals: struct { compiles: u64 = 0, entries: u64 = 0, handbacks: u64 = 0, grows: u64 = 0, flushes: u64 = 0 } = .{};

fn fuzzOne(gpa: std.mem.Allocator, seed: u64, max_insns: u64) !void {
    var f = try fuzzSetup(gpa, seed);
    defer for (&f.m) |*m| m.deinit();
    const r = f.rng.random();
    const T = &f.m[0];
    const Rm = &f.m[1];
    {
        // Half the runs on a small op arena: nursery resets (blocks keep
        // their table entry and countdown, their ops are decoded again) and,
        // with the JIT, a tenured ring that drops its oldest compiled blocks
        // happen during the run. A separate random stream, as below.
        var ar = Rng.init(seed ^ 0x3c6e_f372_fe94_f82b);
        if (ar.random().boolean()) {
            T.cpu.priv.nursery = 100 + ar.random().uintLessThan(u64, 3000);
            T.cpu.priv.ten_mask = (@as(u64, 2048) << ar.random().uintLessThan(u6, 3)) - 1;
            T.cpu.resetCache();
        }
    }
    if (jc.enabled) {
        // The JIT machine: a random compile threshold (eager or after a few
        // passes), region size and growth threshold, and a flush asked for
        // during every other compile (another CPU; jitcore.zig windowClose).
        // A separate random stream: the programs stay those of the native run.
        var jr = Rng.init(seed ^ 0x6a09_e667_f3bc_c908);
        const st = &T.cpu.priv.jit;
        st.threshold = if (jr.random().boolean()) 1 else 1 + jr.random().uintLessThan(u32, 200);
        st.region_max = 1 + jr.random().uintLessThan(u32, jc.max_members);
        st.grow_threshold = switch (jr.random().uintLessThan(u32, 3)) {
            0 => 1,
            1 => 16,
            else => 1 << 20,
        };
        jit_tests.hook = .{ .cpu = T.cpu, .flush_every = 2 };
    }
    defer if (jc.enabled) {
        const st = &T.cpu.priv.jit;
        jit_totals.compiles += st.compiles;
        jit_totals.entries += st.entries;
        jit_totals.handbacks += st.handbacks;
        jit_totals.grows += st.grows + st.exit_grows;
        jit_totals.flushes += jit_tests.hook.flushes;
        jit_tests.hook = .{};
    };
    while (T.cpu.icount < max_insns and f.events < 4000) {
        const slice: u64 = switch (r.uintLessThan(u32, 4)) {
            0 => 1 + r.uintLessThan(u64, 8),
            1 => 1 + r.uintLessThan(u64, 70),
            2 => 1 + r.uintLessThan(u64, 500),
            else => 1 + r.uintLessThan(u64, 5000),
        };
        const kt = T.run(slice);
        const delta = T.cpu.icount - Rm.cpu.icount;
        const kr = Rm.runRef(switch (kt) {
            mach.EV_BUDGET, mach.EV_INTERRUPT, mach.EV_SYSCALL => delta,
            else => delta + 1,
        });
        f.events += 1;
        const want: u32 = if (kt == mach.EV_INTERRUPT) mach.EV_BUDGET else kt;
        var bad = kr != want or T.cpu.icount != Rm.cpu.icount or !std.mem.eql(u8, std.mem.asBytes(&T.regs), std.mem.asBytes(&Rm.regs));
        if (kt != mach.EV_BUDGET and kt != mach.EV_INTERRUPT and !std.mem.eql(u8, std.mem.asBytes(&T.cpu.ev), std.mem.asBytes(&Rm.cpu.ev))) bad = true;
        if (!bad and (f.events % 8 == 0 or kt == mach.EV_FAULT) and !std.mem.eql(u8, T.mem[0..@intCast(T.next)], Rm.mem[0..@intCast(Rm.next)])) bad = true;
        if (bad) {
            std.debug.print("a64 fuzz seed {d}: event {d}, slice {d}: tier {d} icount {d} pc 0x{x}, reference {d} icount {d} pc 0x{x}\n", .{
                seed, f.events, slice, kt, T.cpu.icount, T.regs.pc, kr, Rm.cpu.icount, Rm.regs.pc,
            });
            std.debug.print("  ev tier {any}\n  ev ref  {any}\n", .{ T.cpu.ev, Rm.cpu.ev });
            for (0..31) |k| if (T.regs.x[k] != Rm.regs.x[k]) std.debug.print("  x{d}: 0x{x} vs 0x{x}\n", .{ k, T.regs.x[k], Rm.regs.x[k] });
            if (T.regs.sp != Rm.regs.sp) std.debug.print("  sp: 0x{x} vs 0x{x}\n", .{ T.regs.sp, Rm.regs.sp });
            if (T.regs.nzcv != Rm.regs.nzcv) std.debug.print("  nzcv: 0x{x} vs 0x{x}\n", .{ T.regs.nzcv, Rm.regs.nzcv });
            for (0..32) |k| if (T.regs.v[k] != Rm.regs.v[k]) std.debug.print("  v{d} differs\n", .{k});
            if (T.regs.tpidr_el0 != Rm.regs.tpidr_el0 or T.regs.fpsr != Rm.regs.fpsr) std.debug.print("  tpidr/fpsr differ\n", .{});
            if (!std.mem.eql(u8, T.mem[0..@intCast(T.next)], Rm.mem[0..@intCast(Rm.next)])) std.debug.print("  memory differs\n", .{});
            return error.TestUnexpectedResult;
        }
        // The "kernel": the same reaction on both machines.
        const ev = T.cpu.ev;
        switch (kt) {
            mach.EV_BUDGET, mach.EV_INTERRUPT => for (&f.m) |*m| std.mem.writeInt(u32, m.at(data_va + bell_off)[0..4], 0, .little),
            mach.EV_SYSCALL => {
                const v = r.int(u64);
                for (&f.m) |*m| m.regs.x[0] = v;
            },
            mach.EV_FAULT => {
                if (ev.addr >> 12 == lazy_va >> 12 and T.paOf(lazy_va) == 0) {
                    for (&f.m, 0..) |*m, j| {
                        if (f.lazy_pa[j] == 0) {
                            f.lazy_pa[j] = m.frame();
                            for (m.bytes(f.lazy_pa[j]), 0..) |*b, q| b.* = @truncate(q *% 5);
                        }
                        m.map(lazy_va, f.lazy_pa[j], R | W);
                    }
                } else if (ev.access == 2) {
                    for (&f.m) |*m| m.regs.pc = code_va;
                } else for (&f.m) |*m| {
                    m.regs.pc += 4;
                    m.regs.x[20] = data_va + 64;
                    m.regs.x[21] = data_va + 0x1000 + 512;
                    m.regs.x[22] = data_va + 0x2000 + 2048;
                    m.regs.x[23] = lazy_va + 1024;
                    m.regs.x[24] = ro_va + 256;
                    m.regs.sp = data_va + 0x3800;
                }
            },
            mach.EV_MISALIGNED => for (&f.m) |*m| {
                // SP misaligned: go on with it now and then (the next access
                // through it faults again), else align it.
                if (ev.addr == m.regs.sp and f.events % 4 != 0) m.regs.sp &= ~@as(u64, 15);
                if (m.regs.pc & 3 != 0) m.regs.pc = code_va else m.regs.pc += 4;
            },
            else => for (&f.m) |*m| {
                m.regs.pc += 4; // illegal, breakpoint
            },
        }
        for (&f.m) |*m| kwemu.clearReservation(m.cpu);
        // Now and then the kernel changes things under the code.
        switch (r.uintLessThan(u32, 40)) {
            0 => for (&f.m) |*m| m.cpu.flushAll(),
            1 => for (&f.m) |*m| m.cpu.flushRange(code_va + 4096, code_va + 8192),
            2 => for (&f.m) |*m| kwemu.setPgd(m.cpu, m.root),
            3 => { // kernel rewrite of a code word, then the flush it owes
                const at = code_va + 4 * r.uintLessThan(u64, code_pages * 1024);
                var one: [3]u32 = undefined;
                _ = gen(r, &one, 2);
                for (&f.m) |*m| {
                    std.mem.writeInt(u32, m.at(at)[0..4], one[2], .little);
                    m.cpu.flushRange(at, at + 4);
                }
            },
            4 => { // COW: the second code page moves to a copy, maybe changed
                const at = 4 * r.uintLessThan(u64, 1024);
                var one: [3]u32 = undefined;
                _ = gen(r, &one, 2);
                const change = r.boolean();
                for (&f.m) |*m| {
                    const old = m.paOf(code_va + 4096);
                    const pa = m.frame();
                    @memcpy(m.bytes(pa), m.bytes(old));
                    if (change) std.mem.writeInt(u32, m.bytes(pa)[@intCast(at)..][0..4], one[2], .little);
                    m.map(code_va + 4096, pa, R | W | X);
                }
            },
            5 => if (T.paOf(lazy_va) != 0) for (&f.m) |*m| m.unmap(lazy_va),
            else => {},
        }
    }
}

test "a64 tier fuzz: random instruction soups, tier (wasm64 unit tests: the JIT) vs reference in lockstep (budgets, faults, irq, SMC, flushes, COW)" {
    // SP misaligned in a block that would lead back to its own start, and
    // with an op handed back in a v2 region.
    for ([_]u64{ 1223, 10967 }) |seed| try fuzzOne(t.allocator, seed, 30_000);
    const n: u64 = if (options.a64_fuzz != 0) options.a64_fuzz else 300;
    for (0..n) |k| {
        // A long run names its programs: a panic does not say the seed.
        if (options.a64_fuzz != 0 and (n <= 64 or k % 64 == 0)) std.debug.print("a64 fuzz: seeds from {d}\n", .{options.a64_fuzz_seed + k});
        try fuzzOne(t.allocator, options.a64_fuzz_seed + k, 30_000);
    }
    if (jc.enabled) std.debug.print("a64 jit fuzz: {d} programs: {d} compiles ({d} regions grown), {d} entries, {d} hand-backs, {d} flushes during a compile\n", .{
        n, jit_totals.compiles, jit_totals.grows, jit_totals.entries, jit_totals.handbacks, jit_totals.flushes,
    });
}

fn checkFpWords(comptime T: type, words: []const u32, edges: []const T) !void {
    var m = try Machine.init(t.allocator);
    defer m.deinit();
    var ref = try Machine.init(t.allocator);
    defer ref.deinit();
    for (words, 0..) |word, i| {
        const pc = 0x10000 + i * 4096;
        m.code(pc, &.{ word, A.svc });
        ref.code(pc, &.{ word, A.svc });
        for (edges, 0..) |a, j| {
            const b = edges[(j + 1) % edges.len];
            try checkFpModes(T, &m, &ref, pc, a, b);
        }
    }
}

fn checkFpModes(comptime T: type, m: *Machine, ref: *Machine, pc: u64, a: T, b: T) !void {
    const lanes = 128 / @bitSizeOf(T);
    var n = [_]T{a} ** lanes;
    n[1] = b;
    for ([_]u32{ 0, 1 << 24, 1 << 25, 3 << 24, 3 << 22 }) |fc| {
        for ([_]u32{ 0, 16 }) |fs| {
            m.regs.pc = pc;
            m.regs.fpcr = fc;
            m.regs.fpsr = fs;
            m.regs.v[0] = ~@as(u128, 0);
            m.regs.v[1] = @bitCast(n);
            m.regs.v[2] = @bitCast([_]T{b} ** lanes);
            ref.regs = m.regs;
            try expectEv(ref, mach.EV_SYSCALL, ref.runRef(8));
            try expectEv(m, mach.EV_SYSCALL, m.run(8));
            try t.expectEqual(ref.regs.v[0], m.regs.v[0]);
            try t.expectEqual(ref.regs.fpsr, m.regs.fpsr);
        }
    }
}

const edgeS = [_]u32{ 0, 0x7f800000, 0xff800000, 0x80000000, 0, 1, 0x007fffff, 0x00800000, 0x7f7fffff, 0x7fc00001, 0x7f800001, 0x3fc00000, 0x40000000 };
const edgeD = [_]u64{ 0, 0x7ff0000000000000, 0xfff0000000000000, 0x8000000000000000, 0, 1, 0x000fffffffffffff, 0x0010000000000000, 0x7fefffffffffffff, 0x7ff8000000000001, 0x7ff0000000000001, 0x3ff8000000000000, 0x4000000000000000 };

test "a64 tier: scalar pairwise FP results and status" {
    try checkFpWords(u32, &.{ 0x7e30d820, 0x7e30c820, 0x7eb0c820, 0x7e30f820, 0x7eb0f820 }, &edgeS);
    try checkFpWords(u64, &.{ 0x7e70d820, 0x7e70c820, 0x7ef0c820, 0x7e70f820, 0x7ef0f820 }, &edgeD);
}

test "a64 tier: FMULX including zero times infinity results and status" {
    try checkFpWords(u32, &.{ 0x5e22dc20, 0xe22dc20, 0x4e22dc20, 0x7f829020, 0x2f829020, 0x6f829020 }, &edgeS);
    try checkFpWords(u64, &.{ 0x5e62dc20, 0x4e62dc20, 0x7fc29020, 0x6fc29020 }, &edgeD);
}

test "a64 tier: FRECPS and FRSQRTS results and status" {
    try checkFpWords(u32, &.{ 0x5e22fc20, 0xe22fc20, 0x4e22fc20, 0x5ea2fc20, 0xea2fc20, 0x4ea2fc20 }, &edgeS);
    try checkFpWords(u64, &.{ 0x5e62fc20, 0x4e62fc20, 0x5ee2fc20, 0x4ee2fc20 }, &edgeD);
}
