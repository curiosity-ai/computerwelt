// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
//! Cross-front-end invariants of the shared block and JIT region caches.
const std = @import("std");
const builtin = @import("builtin");
const t = std.testing;
const mach = @import("../a64/machine.zig");
const kwemu = @import("kwemu.zig");
const jc = @import("jitcore.zig");
const xrun = @import("../x64/run.zig");
const XRegs = @import("../x64/state.zig").Regs;
const core = @import("../cpu/core.zig");

fn x86Block(cpu: *kwemu.Cpu, index: usize) bool {
    return cpu.blockSetFor(true, cpu.blocks()[index].pc) == (index & ~@as(usize, kwemu.block_ways - 1));
}

fn expectRegionIsas(cpu: *kwemu.Cpu) !void {
    if (jc.enabled) {
        for (jc.pool(cpu), 0..) |*entry, slot| {
            const owner = entry.owner;
            if (owner == 0) continue;
            // The original owner or a guest can have been evicted. A live
            // home establishes the module's ISA; stale op numbers are not
            // executable copies of the entry that now occupies that slot.
            var x86: ?bool = null;
            for (jc.pool(cpu)[slot].members) |member| {
                if (member != 0 and jc.slotOf(&cpu.blocks()[member - 1]) == slot + 1) {
                    x86 = x86Block(cpu, member - 1);
                    break;
                }
            }
            try t.expect(x86 != null);
            for (jc.pool(cpu)[slot].members, jc.pool(cpu)[slot].member_op) |member, op| {
                if (member == 0 or @as(u16, @truncate(cpu.blocks()[member - 1].op)) != op) continue;
                if (x86Block(cpu, member - 1) != x86.?) {
                    std.debug.print("mixed ISA region slot={} owner={} member={} owner_pc={x} member_pc={x}\n", .{
                        slot, owner - 1, member - 1, cpu.blocks()[owner - 1].pc, cpu.blocks()[member - 1].pc,
                    });
                    return error.TestUnexpectedResult;
                }
            }
        }
    }
}

test "a64 jit: shared regions retain ISA identity within one code page" {
    for ([_]bool{ false, true }) |x86_first| {
        var ms: [2]mach.Machine = .{ try mach.Machine.init(t.allocator), try mach.Machine.init(t.allocator) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            // ADD X0,X0,#1; SVC, and an x86 PXOR/INT3 elsewhere in the page.
            // Neither block is a self-loop, so its region can accept members.
            var words: [64]u32 = @splat(0xd503201f);
            words[0] = 0x91000400;
            words[1] = mach.svc0;
            m.code(0x10000, &words);
            @memcpy(m.at(0x10080)[0..5], &[_]u8{ 0x66, 0x0f, 0xef, 0xc0, 0xcc });
        }
        var xr: [2]XRegs = .{ .{}, .{} };
        for (&xr) |*r| {
            r.rip = 0x10080;
            r.ymm[0] = @splat(0xffff_ffff_ffff_ffff);
        }
        for (0..2) |stage| {
            if ((stage == 0) == x86_first) {
                for (&ms) |*m| m.cpu.budget = 100;
                const xe = xrun.run(ms[0].cpu, &xr[0]);
                const xref = xrun.runRef(ms[1].cpu, &xr[1]);
                try t.expectEqual(xref, xe);
                try t.expectEqualDeep(xr[1], xr[0]);
            } else {
                const ae = ms[0].run(100);
                const aref = ms[1].runRef(100);
                try t.expectEqual(aref, ae);
                try t.expectEqualDeep(ms[1].regs, ms[0].regs);
            }
            try expectRegionIsas(ms[0].cpu);
        }
        try t.expectEqual(ms[1].cpu.icount, ms[0].cpu.icount);
        try expectRegionIsas(ms[0].cpu);
        if (jc.enabled) {
            try t.expect(ms[0].cpu.priv.jit.compiles >= 2);
            try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
        }
    }
}

fn branch(from: u64, to: u64) u32 {
    return 0x14000000 | (@as(u32, @truncate((to -% from) >> 2)) & 0x03ffffff);
}

test "a64 jit: a foreign block replacing a region guest is excluded on rebuild" {
    if (!jc.enabled) return error.SkipZigTest;
    var ms: [2]mach.Machine = .{ try mach.Machine.init(t.allocator), try mach.Machine.init(t.allocator) };
    defer for (&ms) |*m| m.deinit();
    for (&ms) |*m| {
        var words: [64]u32 = @splat(0xd503201f);
        words[0] = 0x91000400;
        words[1] = branch(0x10004, 0x20000);
        words[16] = 0x91000442;
        words[17] = mach.svc0;
        m.code(0x10000, &words);
        words[0] = 0x91000421;
        words[1] = branch(0x20004, 0x10000);
        m.code(0x20000, &words);
        m.regs.pc = 0x10000;
        m.cpu.priv.jit.grow_threshold = 0;
    }
    try t.expectEqual(ms[1].runRef(100), ms[0].run(100));
    try t.expectEqualDeep(ms[1].regs, ms[0].regs);
    try t.expect(ms[0].cpu.priv.jit.exit_grows != 0);

    const cpu = ms[0].cpu;
    var source: ?usize = null;
    var guest: u32 = 0;
    for (jc.pool(cpu), 0..) |*entry, slot| {
            const owner = entry.owner;
        if (owner == 0) continue;
        for (jc.pool(cpu)[slot].members) |member| {
            if (member != 0 and jc.slotOf(&cpu.blocks()[member - 1]) != slot + 1) {
                source = slot;
                guest = member - 1;
                break;
            }
        }
        if (source != null) break;
    }
    try t.expect(source != null);
    const owner_pc = cpu.blocks()[jc.pool(cpu)[source.?].owner - 1].pc;
    const resume_pc = (owner_pc & ~@as(u64, 4095)) + 0x40;
    const set = @as(usize, guest) & ~@as(usize, kwemu.block_ways - 1);
    var pcs: [kwemu.block_ways + 1]u64 = undefined;
    var n: usize = 0;
    var pc: u64 = 0x30000;
    while (n < pcs.len and pc < 0x300000) : (pc += 4) {
        if (cpu.blockSetFor(true, pc) != set or pc & 4095 > 4091) continue;
        if (n != 0 and pc >> 12 == pcs[n - 1] >> 12) continue;
        pcs[n] = pc;
        n += 1;
    }
    try t.expectEqual(pcs.len, n);
    for (&ms) |*m| for (pcs) |at| {
        m.code(at & ~@as(u64, 4095), &.{0xd503201f});
        @memcpy(m.at(at)[0..5], &[_]u8{ 0x66, 0x0f, 0xef, 0xc0, 0xcc });
    };
    // Keep every way hot, so the normal cache replacement policy really
    // reuses the guest's entry rather than repeatedly evicting a cold way.
    for (pcs) |at| {
        var xr: [2]XRegs = .{ .{}, .{} };
        for (&xr) |*r| r.rip = at;
        for (&ms) |*m| m.cpu.budget = 100;
        try t.expectEqual(xrun.runRef(ms[1].cpu, &xr[1]), xrun.run(cpu, &xr[0]));
        try t.expectEqualDeep(xr[1], xr[0]);
        if (x86Block(cpu, guest)) break;
    }
    try t.expect(x86Block(cpu, guest));
    try t.expect(jc.pool(cpu)[source.?].owner != 0);
    for (&ms) |*m| m.regs.pc = resume_pc;
    try t.expectEqual(ms[1].runRef(100), ms[0].run(100));
    try t.expectEqualDeep(ms[1].regs, ms[0].regs);
    try t.expectEqual(ms[1].cpu.icount, cpu.icount);
    try expectRegionIsas(cpu);
    try t.expectEqual(@as(u64, 0), cpu.priv.jit.fails);
}

/// Every member of a live module that is still the decode it was compiled
/// from is x86-64 code, or every one i386 code.
fn expectRegionModes(cpu: *kwemu.Cpu) !void {
    for (jc.pool(cpu)) |*entry| {
        if (entry.owner == 0) continue;
        var mode: ?u64 = null;
        for (entry.members, entry.member_op) |member, op| {
            if (member == 0) continue;
            const b = &cpu.blocks()[member - 1];
            if (@as(u16, @truncate(b.op)) != op) continue;
            if (mode) |x| try t.expectEqual(x, b.pc >> 63);
            mode = b.pc >> 63;
        }
    }
}

test "a64 jit: a block of the other x86 mode replacing a region guest is excluded on rebuild" {
    if (!jc.enabled) return error.SkipZigTest;
    // Wine runs i386 programs beside an x86-64 wineserver: a block-table
    // entry that a member of the server's region had holds an i386 block when
    // the region is compiled again. Together in one module, the epilogue of
    // the one emitted last cut the server's RIP to 32 bits.
    const hi: u64 = 1 << 32;
    var ms: [2]mach.Machine = .{ try mach.Machine.init(t.allocator), try mach.Machine.init(t.allocator) };
    defer for (&ms) |*m| m.deinit();
    for (&ms) |*m| {
        m.code(hi + 0x10000, &.{0xd503201f});
        m.code(hi + 0x20000, &.{0xd503201f});
        @memcpy(m.at(hi + 0x10000)[0..8], &[_]u8{ 0x48, 0xff, 0xc0, 0xe9, 0xf8, 0xff, 0x00, 0x00 }); // inc rax; jmp 0x20000
        @memcpy(m.at(hi + 0x20000)[0..8], &[_]u8{ 0x48, 0xff, 0xc1, 0xe9, 0xf8, 0xff, 0xfe, 0xff }); // inc rcx; jmp 0x10000
        for ([_]u64{ 0x10040, 0x20040 }) |at| @memcpy(m.at(hi + at)[0..4], &[_]u8{ 0x48, 0xff, 0xc2, 0xcc }); // inc rdx; int3
        m.cpu.priv.jit.grow_threshold = 0;
    }
    const both = struct {
        fn run(xs: *[2]mach.Machine, rip: u64, compat: bool) !void {
            var xr: [2]XRegs = .{ .{}, .{} };
            for (xs, &xr) |*m, *r| {
                r.rip = rip;
                r.is_compat = @intFromBool(compat);
                m.cpu.budget = 100;
            }
            try t.expectEqual(xrun.runRef(xs[1].cpu, &xr[1]), xrun.run(xs[0].cpu, &xr[0]));
            try t.expectEqualDeep(xr[1], xr[0]);
        }
    }.run;
    try both(&ms, hi + 0x10000, false);
    const cpu = ms[0].cpu;
    try t.expect(cpu.priv.jit.exit_grows != 0);
    var source: ?usize = null;
    var guest: u32 = 0;
    for (jc.pool(cpu), 0..) |*entry, slot| {
        if (entry.owner == 0) continue;
        for (entry.members) |member| {
            if (member == 0 or jc.slotOf(&cpu.blocks()[member - 1]) == slot + 1) continue;
            source = slot;
            guest = member - 1;
        }
    }
    const owner_pc = cpu.blocks()[jc.pool(cpu)[source orelse return error.TestUnexpectedResult].owner - 1].pc;
    // i386 blocks of the guest's set, until one has its entry.
    const set = @as(usize, guest) & ~@as(usize, kwemu.block_ways - 1);
    const ia32: u64 = 1 << 63;
    var pc: u64 = 0x30000;
    while (cpu.blocks()[guest].pc & ia32 == 0 and pc < 0x300000) : (pc += 1) {
        if (cpu.blockSetFor(true, pc | ia32) != set or pc & 4095 > 4090) continue;
        for (&ms) |*m| {
            m.code(pc & ~@as(u64, 4095), &.{0xd503201f});
            @memcpy(m.at(pc)[0..2], &[_]u8{ 0x40, 0xcc }); // inc eax; int3
        }
        try both(&ms, pc, true);
        pc |= 4095; // one a page
    }
    try t.expect(cpu.blocks()[guest].pc & ia32 != 0);
    try t.expect(jc.pool(cpu)[source.?].owner != 0);
    // A new block of the region's page has the region compiled again.
    const grows = cpu.priv.jit.grows;
    try both(&ms, (owner_pc & ~@as(u64, 4095)) + 0x40, false);
    try t.expect(cpu.priv.jit.grows > grows);
    try expectRegionModes(cpu);
    try both(&ms, hi + 0x10000, false);
    try both(&ms, hi + 0x20000, false);
    try expectRegionModes(cpu);
    try t.expectEqual(ms[1].cpu.icount, cpu.icount);
    try t.expectEqual(@as(u64, 0), cpu.priv.jit.fails);
}

const xtier = @import("../x64/tier.zig");

/// The physical address of the frame mapped at `va` in `m`.
fn paAt(m: *mach.Machine, va: u64) u64 {
    return mach.pa_base + (@intFromPtr(m.at(va).ptr) - @intFromPtr(m.mem.ptr)) - (va & 4095);
}

test "a64 jit: a tenured x86 block keeps its code mark across a nursery reset" {
    for ([_]bool{ false, true }) |compat| {
        var m = try mach.Machine.init(t.allocator);
        defer m.deinit();
        m.code(0x10000, &.{0xd503201f});
        // NOP; NOP; INT3 (valid in both modes)
        @memcpy(m.at(0x10080)[0..3], &[_]u8{ 0x90, 0x90, 0xcc });
        m.map(0x20000, paAt(&m, 0x10000), 2 | 4); // R|W alias of the code frame
        // An i386 block's key has bit 63 set: the nursery reset must look
        // its page up by its virtual address.
        const key: u64 = 0x10080 | (@as(u64, @intFromBool(compat)) << 63);
        const b = try m.cpu.lookupIn(xtier.Blocks, key);
        try t.expect(m.cpu.isMarked(b.host));
        m.cpu.tenure(b, 32); // as a compile does
        m.cpu.resetNursery();
        try t.expect(m.cpu.isMarked(b.host));
        // Rewrite the first NOP into INT3 through the alias: the block is
        // stale and must not be found valid.
        try m.cpu.store(u8, 0x20080, 0xcc);
        m.cpu.finishSmc();
        const b2 = try m.cpu.lookupIn(xtier.Blocks, key);
        try t.expect(xtier.Blocks.validate(m.cpu, b2));
    }
}

test "a64 jit: x86 code leaves the shared page table when it is gone" {
    const base = kwemu.x64SharedRefs();
    var m = try mach.Machine.init(t.allocator);
    defer m.deinit();
    m.code(0x10000, &.{0xd503201f});
    @memcpy(m.at(0x10080)[0..3], &[_]u8{ 0x90, 0x90, 0xcc });
    const pa = paAt(&m, 0x10000);
    m.map(0x20000, pa, 2 | 4);
    const other = try m.newCpu();
    defer m.freeCpu(other);
    _ = try m.cpu.lookupIn(xtier.Blocks, 0x10080);
    try t.expectEqual(base + 1, kwemu.x64SharedRefs());
    // Another CPU's stores into the page take the code path.
    try other.store(u8, 0x20800, 1);
    other.finishSmc();
    try t.expect(other.writeFast(0x20800, 1) == null);
    // The x86 code's exec mapping goes (an unmap, a switch to another
    // address space): its reference goes with it, and a fill no longer
    // flags the frame, wherever its stores come from (an arm64 task's data).
    m.cpu.flushRange(0x10000, 0x11000);
    try t.expectEqual(base, kwemu.x64SharedRefs());
    other.flushAll();
    try other.store(u8, 0x20800, 2);
    other.finishSmc();
    try t.expect(other.writeFast(0x20800, 1) != null);
    // Decoded again (it is still mapped): published again; a flush of
    // everything gives it back too.
    _ = try m.cpu.lookupIn(xtier.Blocks, 0x10080);
    try t.expectEqual(base + 1, kwemu.x64SharedRefs());
    m.cpu.flushAll();
    try t.expectEqual(base, kwemu.x64SharedRefs());
    _ = try m.cpu.lookupIn(xtier.Blocks, 0x10080);
    m.cpu.resetCache();
    try t.expectEqual(base, kwemu.x64SharedRefs());
}

test "a64 jit: a store through a write-TLB entry older than another CPU's x86 decode is published" {
    // mov eax, imm32; int3
    const prog = [_]u8{ 0xb8, 1, 0, 0, 0, 0xcc };
    for (0..3) |how| {
        var m = try mach.Machine.init(t.allocator);
        defer m.deinit();
        m.code(0x10000, &.{0xd503201f});
        @memcpy(m.at(0x10000)[0..prog.len], &prog);
        m.map(0x20000, paAt(&m, 0x10000), 2 | 4);
        // A data page whose write-TLB entry takes the alias's slot (mapped
        // now: mapping flushes the reader's blocks).
        const va = 0x20000 + @as(u64, m.cpu.priv.tlb_w.len) * 4096;
        m.mapData(va, 1);
        const writer = try m.newCpu();
        defer m.freeCpu(writer);
        // The writer maps the page for writing while it holds no code.
        try writer.store(u8, 0x20800, 0);
        writer.finishSmc();
        try t.expect(writer.writeFast(0x20001, 1) != null);
        // The reader decodes x86 code from it.
        var xr: XRegs = .{};
        xr.rip = 0x10000;
        m.cpu.budget = 100;
        _ = xrun.run(m.cpu, &xr);
        try t.expectEqual(@as(u64, 1), xr.gpr[0]);
        // The writer's old entry stores past every check (as compiled code
        // or the decoded tier's fast path does) ...
        const host = writer.writeFast(0x20001, 1) orelse return error.TestUnexpectedResult;
        kwemu.Cpu.hostWrite(u8, host, 2);
        // ... and catches up at its next exit from kw_x64_run, before it
        // drops the entry, or in its run loop's check.
        switch (how) {
            0 => writer.x64Leave(),
            1 => {
                // A fill into the same write-TLB slot.
                try writer.store(u8, va, 0);
                writer.finishSmc();
            },
            else => writer.syncX64WriteTlb(),
        }
        // From now on its stores into the page are seen at once, and the
        // reader's block of the old bytes is gone.
        try t.expect(writer.writeFast(0x20001, 1) == null);
        xr.rip = 0x10000;
        m.cpu.budget = 100;
        _ = xrun.run(m.cpu, &xr);
        try t.expectEqual(@as(u64, 2), xr.gpr[0]);
    }
}

test "a64 jit: A64 and x86 blocks of one pc keep apart in the transfer cache" {
    if (!jc.enabled) return error.SkipZigTest;
    var ms: [2]mach.Machine = .{ try mach.Machine.init(t.allocator), try mach.Machine.init(t.allocator) };
    defer for (&ms) |*m| m.deinit();
    const p: u64 = 0x10000;
    for (&ms) |*m| {
        // At p, valid in both: 90 90 90 90 is ADRP X16 and four NOPs; then
        // eb 10 00 14 is B p+4+0x43ac and JMP p+0x16, where an INT3 waits.
        var words: [64]u32 = @splat(0xd503201f);
        words[0] = 0x90909090;
        words[1] = 0x140010eb;
        m.code(p, &words);
        m.at(p + 0x16)[0] = 0xcc;
        var svc: [256]u32 = @splat(0xd503201f);
        svc[0x3b0 / 4] = mach.svc0;
        m.code(0x14000, &svc);
        // Callers on pages of their own, whose blocks take other sets of
        // the transfer cache: A64 B p; x86 JMP p.
        var a: [128]u32 = @splat(0xd503201f);
        a[0x100 / 4] = branch(0x11100, p);
        m.code(0x11000, &a);
        m.code(0x12000, &.{0xd503201f});
        @memcpy(m.at(0x12200)[0..5], &[_]u8{ 0xe9, 0xfb, 0xdd, 0xff, 0xff });
    }
    var xr: [2]XRegs = .{ .{}, .{} };
    // Twice each, A64 first and x86 first: the second pass of each caller
    // finds its target in the transfer cache (with chaining, compiled code
    // probes it), next to the other ISA's block of the same pc.
    for (0..2) |round| for ([_]bool{ round == 0, round != 0 }) |a64| {
        if (a64) {
            for (&ms) |*m| m.regs.pc = 0x11100;
            const ae = ms[0].run(100);
            try t.expectEqual(ms[1].runRef(100), ae);
            try t.expectEqualDeep(ms[1].regs, ms[0].regs);
        } else {
            for (&xr) |*r| r.rip = 0x12200;
            for (&ms) |*m| m.cpu.budget = 100;
            const xe = xrun.run(ms[0].cpu, &xr[0]);
            try t.expectEqual(xrun.runRef(ms[1].cpu, &xr[1]), xe);
            try t.expectEqualDeep(xr[1], xr[0]);
        }
    };
    // Both blocks of p were entered; their entries differ in `xfer_x86`.
    try t.expect(jc.xferSet(p) != jc.xferSet(0x11100) and jc.xferSet(p) != jc.xferSet(0x12200));
    var keys: [2]bool = .{ false, false };
    for (ms[0].cpu.priv.jit.xfer[jc.xferSet(p)]) |x| {
        if (x.pc == p) keys[0] = true;
        if (x.pc == p ^ jc.xfer_x86) keys[1] = true;
    }
    try t.expect(keys[0] and keys[1]);
    try expectRegionIsas(ms[0].cpu);
}

test "a64 jit: an XCR0 change drops x86 blocks only" {
    var m = try mach.Machine.init(t.allocator);
    defer m.deinit();
    var words: [64]u32 = @splat(0xd503201f);
    words[0] = 0x91000400;
    words[1] = mach.svc0;
    m.code(0x10000, &words);
    @memcpy(m.at(0x10080)[0..2], &[_]u8{ 0x90, 0xcc });
    _ = m.run(100);
    var xr: XRegs = .{};
    xr.rip = 0x10080;
    m.cpu.budget = 100;
    _ = xrun.run(m.cpu, &xr);
    const a = &m.cpu.blocks()[blockAt(m.cpu, false, 0x10000) orelse return error.TestUnexpectedResult];
    const a_op = a.op;
    try t.expect(blockAt(m.cpu, true, 0x10080) != null);
    xr.rip = 0x10080;
    xr.xcr0 = 1; // AVX off
    m.cpu.budget = 100;
    _ = xrun.run(m.cpu, &xr);
    // The x86 block was decoded again; the A64 one is the same decode.
    try t.expectEqual(@as(u64, 0x10000), a.pc);
    try t.expectEqual(a_op, a.op);
    m.regs.pc = 0x10000;
    _ = m.run(100);
    try t.expectEqual(a_op, a.op);
}

fn blockAt(cpu: *kwemu.Cpu, x86: bool, pc: u64) ?usize {
    const set = if (x86) cpu.blockSetFor(true, pc) else cpu.blockSetFor(false, pc);
    for (set..set + kwemu.block_ways) |i| if (cpu.blocks()[i].pc == pc) return i;
    return null;
}

test "a64 jit: RDTSCP and RDPID return the CPU's TSC_AUX" {
    var m = try mach.Machine.init(t.allocator);
    defer m.deinit();
    m.code(0x10000, &.{0xd503201f});
    // rdtscp; rdpid r9; int3
    @memcpy(m.at(0x10000)[0..9], &[_]u8{ 0x0f, 0x01, 0xf9, 0xf3, 0x41, 0x0f, 0xc7, 0xf9, 0xcc });
    for ([_]u32{ 0, 3, 0x1002 }) |aux| {
        xrun.kw_x64_set_tsc_aux(m.cpu, aux);
        var xr: XRegs = .{};
        xr.rip = 0x10000;
        xr.gpr[1] = 0xdead_beef_dead_beef;
        xr.gpr[9] = 0xdead_beef_dead_beef;
        m.cpu.budget = 100;
        _ = xrun.run(m.cpu, &xr);
        try t.expectEqual(@as(u64, aux), xr.gpr[1]);
        try t.expectEqual(@as(u64, aux), xr.gpr[9]);
    }
}

test "a64 jit: x86 code the kernel wrote is decoded again (kw_x64_code_written)" {
    // mov eax, imm32; int3
    const prog = [_]u8{ 0xb8, 1, 0, 0, 0, 0xcc };
    for ([_]bool{ false, true }) |other_cpu| {
        var m = try mach.Machine.init(t.allocator);
        defer m.deinit();
        m.code(0x10000, &.{0xd503201f});
        @memcpy(m.at(0x10000)[0..prog.len], &prog);
        const kernel = if (other_cpu) try m.newCpu() else m.cpu;
        defer if (other_cpu) m.freeCpu(kernel);
        var want: u64 = 1;
        for (0..3) |_| {
            var xr: XRegs = .{};
            xr.rip = 0x10000;
            m.cpu.budget = 100;
            _ = xrun.run(m.cpu, &xr);
            try t.expectEqual(want, xr.gpr[0]);
            // The kernel writes the immediate (a copy_to_user: no guest
            // store), on this CPU or another one.
            want += 1;
            const host = @intFromPtr(m.at(0x10001).ptr);
            @as(*u8, @ptrFromInt(host)).* = @intCast(want);
            xrun.kw_x64_code_written(kernel, host, 1);
        }
        // Bytes beside the code: the block stays valid.
        xrun.kw_x64_code_written(kernel, @intFromPtr(m.at(0x10800).ptr), 64);
        var xr: XRegs = .{};
        xr.rip = 0x10000;
        m.cpu.budget = 100;
        _ = xrun.run(m.cpu, &xr);
        try t.expectEqual(want, xr.gpr[0]);
    }
}

test "a64 jit: x86 pageWarm reads the page's block sets as the probe of every byte would" {
    if (!jc.enabled) return error.SkipZigTest;
    const C = @import("../x64/jit/emit.zig").C;
    var m = try mach.Machine.init(t.allocator);
    defer m.deinit();
    var prng = std.Random.DefaultPrng.init(0x5eed);
    const rnd = prng.random();
    // Two pages whose x86 pcs share block sets (bits 12-14 equal), filled
    // with NOPs (every byte starts a block) and an INT3 at each end.
    const pages = [_]u64{ 0x10000, 0x18000 };
    for (pages) |p| {
        m.code(p, &.{0xd503201f});
        @memset(m.at(p)[0..4096], 0x90);
        m.at(p)[4095] = 0xcc;
    }
    const thr = m.cpu.priv.jit.threshold;
    for (0..200) |round| {
        m.cpu.resetCache();
        var idx: [600]u32 = undefined;
        var n: usize = 0;
        for (0..600) |_| {
            const p = pages[rnd.uintLessThan(usize, 2)];
            const key = p + rnd.uintLessThan(u64, 4095) | (@as(u64, @intFromBool(round % 3 == 2)) << 63);
            const b = try m.cpu.lookupIn(xtier.Blocks, key);
            b.jx.st = switch (rnd.uintLessThan(u32, 4)) {
                0 => jc.never,
                else => 1 + rnd.uintLessThan(u32, thr),
            };
            idx[n] = @intCast((@intFromPtr(b) - @intFromPtr(m.cpu.blocks().ptr)) / @sizeOf(kwemu.Block));
            n += 1;
        }
        for (0..8) |_| {
            const b = &m.cpu.blocks()[idx[rnd.uintLessThan(usize, n)]];
            if (b.pc == std.math.maxInt(u64)) continue;
            var pre: [3]u32 = undefined;
            const npre = rnd.uintLessThan(usize, 4);
            for (pre[0..npre]) |*p| p.* = idx[rnd.uintLessThan(usize, n)];
            const limit = 1 + rnd.uintLessThan(usize, jc.max_members);
            if (npre >= limit) continue;
            try t.expect(C.pageWarmMatchesProbe(m.cpu, b, pre[0..npre], limit));
        }
    }
}

const XsStress = struct {
    const pages = 10; // more than a bin's seven words: its overflow count too
    const code_va: u64 = 0x100000;
    const alias_va: u64 = 0x400000;
    m: *mach.Machine,
    published: [pages]u32 = @splat(1),
    stop: bool = false,
    stale: u32 = 0,
    runs: u32 = 0,
    writes: u32 = 0,

    fn reader(s: *XsStress, cpu: *kwemu.Cpu, seed: u64) void {
        var prng = std.Random.DefaultPrng.init(seed);
        const rnd = prng.random();
        while (!@atomicLoad(bool, &s.stop, .acquire)) {
            const k = rnd.uintLessThan(usize, pages);
            const p0 = @atomicLoad(u32, &s.published[k], .acquire);
            var xr: XRegs = .{};
            xr.rip = code_va + k * 4096;
            cpu.budget = 100;
            _ = xrun.run(cpu, &xr);
            if (xr.gpr[0] < p0) _ = @atomicRmw(u32, &s.stale, .Add, 1, .monotonic);
            _ = @atomicRmw(u32, &s.runs, .Add, 1, .monotonic);
            // Churn: give pages back (their references) and take them again.
            switch (rnd.uintLessThan(u32, 64)) {
                0 => cpu.flushRange(xr.rip & ~@as(u64, 4095), (xr.rip & ~@as(u64, 4095)) + 4096),
                1 => cpu.flushAll(),
                else => {},
            }
        }
    }

    fn writer(s: *XsStress, cpu: *kwemu.Cpu, first: usize, step: usize, seed: u64) void {
        var prng = std.Random.DefaultPrng.init(seed);
        const rnd = prng.random();
        var k = first;
        while (!@atomicLoad(bool, &s.stop, .acquire)) : (k = if (k + step < pages) k + step else first) {
            const v = s.published[k] + 1;
            cpu.store(u32, alias_va + k * 4096 + 4, v) catch unreachable;
            cpu.finishSmc();
            // What kw_x64_run's exit and kw_x64_sync do before the
            // kernel acts (a futex wake-up of the code's runner).
            cpu.x64Leave();
            @atomicStore(u32, &s.published[k], v, .release);
            _ = @atomicRmw(u32, &s.writes, .Add, 1, .monotonic);
            // Now and then a data page's fill, which may replace the
            // alias's write-TLB entry.
            if (rnd.uintLessThan(u32, 16) == 0) cpu.store(u8, alias_va + pages * 4096 + rnd.uintLessThan(u64, 64) * 4096, 1) catch unreachable;
        }
    }
};

test "a64 jit: the shared x86 page table under CPUs that run, write and drop x86 code at once" {
    if (builtin.single_threaded) return error.SkipZigTest;
    const base = kwemu.x64SharedRefs();
    // Code frames 4 MiB apart: the same bin of the shared table.
    var m = try mach.Machine.initSize(t.allocator, 48 << 20);
    defer m.deinit();
    var s: XsStress = .{ .m = &m };
    // Page tables first (frames of their own), then the code frames.
    for (0..XsStress.pages) |k| {
        m.map(XsStress.code_va + k * 4096, 0, 0);
        m.map(XsStress.alias_va + k * 4096, 0, 0);
    }
    for (0..64) |k| m.map(XsStress.alias_va + (XsStress.pages + k) * 4096, 0, 0);
    for (0..XsStress.pages) |k| {
        while ((m.next + @intFromPtr(m.mem.ptr)) >> 12 & 1023 != @intFromPtr(m.mem.ptr) >> 12 & 1023) _ = m.frame();
        const pa = m.frame();
        // nop x3; mov eax, imm32 (the imm aligned at +4); int3
        @memcpy(m.bytes(pa)[0..9], &[_]u8{ 0x90, 0x90, 0x90, 0xb8, 1, 0, 0, 0, 0xcc });
        m.map(XsStress.code_va + k * 4096, pa, 2 | 8);
        m.map(XsStress.alias_va + k * 4096, pa, 2 | 4);
    }
    for (0..64) |k| m.map(XsStress.alias_va + (XsStress.pages + k) * 4096, m.frame(), 2 | 4);
    var cpus: [6]*kwemu.Cpu = undefined;
    for (&cpus) |*c| c.* = try m.newCpu();
    defer for (cpus) |c| m.freeCpu(c);
    var th: [6]std.Thread = undefined;
    for (0..4) |i| th[i] = try std.Thread.spawn(.{}, XsStress.reader, .{ &s, cpus[i], i + 1 });
    for (4..6) |i| th[i] = try std.Thread.spawn(.{}, XsStress.writer, .{ &s, cpus[i], i - 4, 2, i + 1 });
    while (@atomicLoad(u32, &s.runs, .monotonic) < 200_000 or @atomicLoad(u32, &s.writes, .monotonic) < 20_000) std.atomic.spinLoopHint();
    @atomicStore(bool, &s.stop, true, .release);
    for (th) |h| h.join();
    try t.expectEqual(@as(u32, 0), s.stale);
    try t.expect(s.runs > 1000 and s.writes > 1000);
    // Every reference is given back with the CPUs' caches.
    for (cpus) |c| c.resetCache();
    try t.expectEqual(base, kwemu.x64SharedRefs());
}

test "a64 jit: an x86 module noted to be compiled again waits for x86 to run" {
    if (!jc.enabled) return error.SkipZigTest;
    var m = try mach.Machine.init(t.allocator);
    defer m.deinit();
    const words: [64]u32 = @splat(0xd503201f);
    m.code(0x10000, &words);
    // mov [rbx], ecx; mov [rbx+16], edx; 40 nops; jmp next; int3
    m.code(0x11000, &words);
    @memcpy(m.at(0x11000)[0..48], &[_]u8{ 0x89, 0x0b, 0x89, 0x53, 0x10 } ++ [_]u8{0x90} ** 40 ++ [_]u8{ 0xeb, 0x00, 0xcc });
    m.at(0x10000)[0..4].* = @bitCast(@as(u32, mach.svc0));
    m.mapData(0x40000, 2);
    const st = &m.cpu.priv.jit;
    var xr: XRegs = .{};
    var runs: usize = 0;
    while (st.x86_again == 0) : (runs += 1) {
        try t.expect(runs < jc.span_insns_limit);
        xr.rip = 0x11000;
        xr.gpr[3] = 0x40ff0; // the accesses lie on both sides of a page end
        m.cpu.budget = 100;
        _ = xrun.run(m.cpu, &xr);
    }
    try t.expect(jc.narrowChecks(m.cpu, 0x11000));
    const slot = st.x86_again - 1;
    const owner = jc.pool(m.cpu)[slot].owner;
    // An A64 task's turn leaves the module and the note alone.
    m.regs.pc = 0x10000;
    _ = m.run(100);
    try t.expectEqual(slot + 1, st.x86_again);
    try t.expectEqual(owner, jc.pool(m.cpu)[slot].owner);
    const was = .{ st.compiles, st.handbacks };
    for (0..8) |_| {
        xr.rip = 0x11000;
        m.cpu.budget = 100;
        _ = xrun.run(m.cpu, &xr);
    }
    try t.expectEqual(@as(u32, 0), st.x86_again);
    try t.expectEqual(was[0] + 1, st.compiles);
    try t.expectEqual(was[1] + 8, st.handbacks); // the INT3, each run
    try expectRegionIsas(m.cpu);
}

test "a64 jit: an x86 note leaves an A64 module that has taken its pool entry alone" {
    if (!jc.enabled) return error.SkipZigTest;
    var m = try mach.Machine.init(t.allocator);
    defer m.deinit();
    var words: [64]u32 = @splat(0xd503201f);
    words[40] = mach.svc0;
    m.code(0x10000, &words);
    m.code(0x11000, &words);
    m.at(0x11000)[0..4].* = .{ 0x90, 0x90, 0xeb, 0xfc }; // nop; nop; jmp to the first
    m.regs.pc = 0x10000;
    _ = m.run(100);
    const st = &m.cpu.priv.jit;
    const slot = for (jc.pool(m.cpu), 0..) |p, i| {
        if (p.owner != 0) break i;
    } else return error.TestUnexpectedResult;
    const p = &jc.pool(m.cpu)[slot];
    const owner = p.owner;
    // Noted for x86 before the entry was reused, and due for A64 as well.
    p.span_insns = jc.span_insns_limit;
    st.x86_again = @intCast(slot + 1);
    st.fp_again = @intCast(slot + 1);
    const frees = st.frees;
    var xr: XRegs = .{};
    xr.rip = 0x11000;
    m.cpu.budget = 100;
    _ = xrun.run(m.cpu, &xr);
    try t.expectEqual(@as(u32, 0), st.x86_again);
    try t.expectEqual(frees, st.frees);
    try t.expectEqual(owner, p.owner);
    // A64's own note still acts on it.
    const compiles = st.compiles;
    m.regs.pc = 0x10000;
    _ = m.run(100);
    try t.expectEqual(@as(u32, 0), st.fp_again);
    try t.expectEqual(compiles + 1, st.compiles);
}

/// `out.len` pcs of one block-table set, each in a page of its own.
fn sameSet(cpu: *kwemu.Cpu, comptime x86: bool, out: []u64) !void {
    var n: usize = 0;
    var pc: u64 = 0x40040;
    const set = cpu.blockSetFor(x86, pc);
    while (n < out.len) : (pc += 4) {
        if (cpu.blockSetFor(x86, pc) != set or pc & 4095 > 4000) continue;
        if (n != 0 and pc >> 12 == out[n - 1] >> 12) continue;
        out[n] = pc;
        n += 1;
    }
}

/// A block at `at` that adds 1 to X0/RAX and goes to `to`, or (`loop`) one that
/// takes 1 from X1/RCX, goes to `to` unless that leaves 0, and then traps.
fn putBlock(m: *mach.Machine, comptime x86: bool, at: u64, to: u64, loop: bool) void {
    m.code(at & ~@as(u64, 4095), &.{0xd503201f});
    if (x86) {
        var c: [12]u8 = @splat(0xcc);
        c[0..3].* = if (loop) .{ 0x48, 0xff, 0xc9 } else .{ 0x48, 0xff, 0xc0 }; // dec rcx / inc rax
        const len: usize = if (loop) 6 else 5;
        if (loop) c[3..5].* = .{ 0x0f, 0x85 } else c[3] = 0xe9; // jnz / jmp
        std.mem.writeInt(u32, c[3 + len - 4 ..][0..4], @truncate(to -% (at + 3 + len)), .little);
        @memcpy(m.at(at)[0..c.len], &c);
    } else {
        const d: u32 = @truncate((to -% (at + 4)) >> 2);
        const w: [3]u32 = if (loop)
            .{ 0xf100_0421, 0x5400_0001 | (d & 0x7ffff) << 5, mach.svc0 } // subs x1, x1, #1; b.ne
        else
            .{ 0x9100_0400, 0x1400_0000 | (d & 0x3ff_ffff), mach.svc0 }; // add x0, x0, #1; b
        for (w, 0..) |x, i| std.mem.writeInt(u32, m.at(at + 4 * i)[0..4], x, .little);
    }
}

fn runAt(m: *mach.Machine, comptime x86: bool, pc: u64, count: u64) !u64 {
    if (x86) {
        var r: XRegs = .{};
        r.rip = pc;
        r.gpr[1] = count;
        m.cpu.budget = 1 << 30;
        try t.expectEqual(@intFromEnum(core.Kind.breakpoint), xrun.run(m.cpu, &r));
        return r.gpr[0];
    }
    m.regs.x[0] = 0;
    m.regs.x[1] = count;
    m.regs.pc = pc;
    try t.expectEqual(@as(u32, mach.EV_SYSCALL), m.run(1 << 30));
    return m.regs.x[0];
}

fn compiledAt(cpu: *kwemu.Cpu, x86: bool, pc: u64) bool {
    return if (blockAt(cpu, x86, pc)) |i| jc.slotOf(&cpu.blocks()[i]) != 0 else false;
}

test "a64 jit: hot blocks get a way from compiled code that no longer runs" {
    if (!jc.enabled) return error.SkipZigTest;
    inline for (.{ false, true }) |x86| {
        var m = try mach.Machine.init(t.allocator);
        defer m.deinit();
        const st = &m.cpu.priv.jit;
        var pcs: [kwemu.block_ways + 1]u64 = undefined;
        try sameSet(m.cpu, x86, &pcs);
        const old = pcs[0 .. kwemu.block_ways - 1];
        // A process whose compiled code takes all ways but one ...
        st.threshold = 1;
        for (old) |pc| {
            putBlock(&m, x86, pc, pc + 0x20, true);
            _ = try runAt(&m, x86, pc, 1);
            try t.expect(compiledAt(m.cpu, x86, pc));
        }
        // ... is gone, and a loop of two blocks shares the last one.
        m.cpu.flushAll();
        st.threshold = 1000;
        const a = pcs[pcs.len - 2];
        const b = pcs[pcs.len - 1];
        putBlock(&m, x86, a, b, false);
        putBlock(&m, x86, b, a, true);
        const passes = 5000;
        try t.expectEqual(@as(u64, passes), try runAt(&m, x86, a, passes));
        try t.expect(compiledAt(m.cpu, x86, a) and compiledAt(m.cpu, x86, b));
        // The one validated longest ago went, and no other.
        for (old, 0..) |pc, i| try t.expectEqual(i != 0, compiledAt(m.cpu, x86, pc));
    }
}

test "a64 jit: evictions spread over time leave compiled code alone" {
    if (!jc.enabled) return error.SkipZigTest;
    inline for (.{ false, true }) |x86| {
        var m = try mach.Machine.init(t.allocator);
        defer m.deinit();
        const st = &m.cpu.priv.jit;
        const n = kwemu.block_ways - 1;
        var pcs: [n + 1 + 2 * jc.crowd_limit]u64 = undefined;
        try sameSet(m.cpu, x86, &pcs);
        for (pcs) |pc| putBlock(&m, x86, pc, pc + 0x20, true);
        st.threshold = 1;
        for (pcs[0..n]) |pc| _ = try runAt(&m, x86, pc, 1);
        m.cpu.flushAll();
        st.threshold = 1000;
        // The last way changes hands crowd_limit - 1 times in one window ...
        for (pcs[n..][0..jc.crowd_limit]) |pc| _ = try runAt(&m, x86, pc, 1);
        for (pcs[0..n]) |pc| try t.expect(compiledAt(m.cpu, x86, pc));
        // ... and as often in the next one (the first of these opens it).
        m.cpu.priv.grow.crowd = jc.crowd_window - 1;
        for (pcs[n + jc.crowd_limit ..][0 .. jc.crowd_limit - 1]) |pc| _ = try runAt(&m, x86, pc, 1);
        for (pcs[0..n]) |pc| try t.expect(compiledAt(m.cpu, x86, pc));
        // Once more takes one of the three.
        _ = try runAt(&m, x86, pcs[pcs.len - 1], 1);
        var left: usize = 0;
        for (pcs[0..n]) |pc| left += @intFromBool(compiledAt(m.cpu, x86, pc));
        try t.expectEqual(n - 1, left);
    }
}
