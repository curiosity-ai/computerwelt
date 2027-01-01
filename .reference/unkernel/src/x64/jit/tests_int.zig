// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
//! The integer forms of intops.zig (jit/intx.zig) against the reference
//! executor: compiled (JIT builds), decoded and reference runs of one loop
//! must agree on every register, flag, byte of memory and event, also when
//! the operand faults or a division raises #DE.
const std = @import("std");
const t = std.testing;
const kw = @import("kw_h");
const jc = @import("../../emu/jitcore.zig");
const state = @import("../state.zig");
const xrun = @import("../run.zig");
const tier = @import("../tier.zig");
const xops = @import("../ops.zig");
const base = @import("tests.zig");
const Machine = base.Machine;
const H = xops.H;

const PTE_R: u64 = 1 << 1;
const PTE_W: u64 = 1 << 2;

/// An instruction and the op it must decode to (`skip` bytes in). `w`:
/// 64-bit mode only.
const Form = struct { b: []const u8, h: H, w: bool = false, skip: u8 = 0 };

fn f(b: []const u8, h: H) Form {
    return .{ .b = b, .h = h };
}

fn fw(b: []const u8, h: H) Form {
    return .{ .b = b, .h = h, .w = true };
}

// Register operands: ESI (DH as a byte register), the memory operand
// [rbx+8]; ECX is the lazy flags producer (and CL), EDI the loop count.
const forms = [_]Form{
    // MUL, IMUL (narrow), DIV, IDIV
    f(&.{ 0xf6, 0xe6 }, .muldiv_r), f(&.{ 0xf6, 0xee }, .muldiv_r), f(&.{ 0xf6, 0xf6 }, .muldiv_r), f(&.{ 0xf6, 0xfe }, .muldiv_r),
    fw(&.{ 0x40, 0xf6, 0xf6 }, .muldiv_r), fw(&.{ 0x40, 0xf6, 0xfe }, .muldiv_r),
    f(&.{ 0x66, 0xf7, 0xe6 }, .muldiv_r), f(&.{ 0x66, 0xf7, 0xee }, .muldiv_r), f(&.{ 0x66, 0xf7, 0xf6 }, .muldiv_r), f(&.{ 0x66, 0xf7, 0xfe }, .muldiv_r),
    f(&.{ 0xf7, 0xf6 }, .muldiv_r),  f(&.{ 0xf7, 0xfe }, .muldiv_r),
    fw(&.{ 0x48, 0xf7, 0xf6 }, .muldiv_r), fw(&.{ 0x48, 0xf7, 0xfe }, .muldiv_r),
    f(&.{ 0xf6, 0x63, 0x08 }, .muldiv_m), f(&.{ 0xf6, 0x6b, 0x08 }, .muldiv_m), f(&.{ 0xf6, 0x73, 0x08 }, .muldiv_m), f(&.{ 0xf6, 0x7b, 0x08 }, .muldiv_m),
    f(&.{ 0x66, 0xf7, 0x63, 0x08 }, .muldiv_m), f(&.{ 0x66, 0xf7, 0x6b, 0x08 }, .muldiv_m), f(&.{ 0x66, 0xf7, 0x73, 0x08 }, .muldiv_m), f(&.{ 0x66, 0xf7, 0x7b, 0x08 }, .muldiv_m),
    f(&.{ 0xf7, 0x73, 0x08 }, .muldiv_m), f(&.{ 0xf7, 0x7b, 0x08 }, .muldiv_m),
    fw(&.{ 0x48, 0xf7, 0x73, 0x08 }, .muldiv_m), fw(&.{ 0x48, 0xf7, 0x7b, 0x08 }, .muldiv_m),
    // RCL, RCR of registers
    f(&.{ 0xd0, 0xd6 }, .rc_r), f(&.{ 0xc0, 0xde, 0x05 }, .rc_r), f(&.{ 0xd2, 0xd6 }, .rc_r), f(&.{ 0xd2, 0xde }, .rc_r),
    f(&.{ 0x66, 0xd1, 0xd6 }, .rc_r), f(&.{ 0x66, 0xc1, 0xde, 0x11 }, .rc_r), f(&.{ 0x66, 0xd3, 0xd6 }, .rc_r),
    f(&.{ 0xd1, 0xd6 }, .rc_r), f(&.{ 0xd1, 0xde }, .rc_r), f(&.{ 0xc1, 0xd6, 0x1f }, .rc_r), f(&.{ 0xc1, 0xde, 0x20 }, .rc_r), f(&.{ 0xd3, 0xd6 }, .rc_r), f(&.{ 0xd3, 0xde }, .rc_r),
    fw(&.{ 0x48, 0xd1, 0xd6 }, .rc_r), fw(&.{ 0x48, 0xc1, 0xde, 0x3f }, .rc_r), fw(&.{ 0x48, 0xc1, 0xd6, 0x21 }, .rc_r), fw(&.{ 0x48, 0xd3, 0xd6 }, .rc_r), fw(&.{ 0x48, 0xd3, 0xde }, .rc_r),
    // CBW, CWDE, CDQE, CWD, CDQ, CQO
    f(&.{ 0x66, 0x98 }, .movsx_rr), f(&.{0x98}, .movsx_rr), fw(&.{ 0x48, 0x98 }, .movsx_rr),
    f(&.{ 0x66, 0x99 }, .sign_fill), f(&.{0x99}, .sign_fill), fw(&.{ 0x48, 0x99 }, .sign_fill),
    // bit tests of registers
    f(&.{ 0x0f, 0xa3, 0xc6 }, .bt_r), f(&.{ 0x0f, 0xab, 0xc6 }, .bt_r), f(&.{ 0x0f, 0xb3, 0xc6 }, .bt_r), f(&.{ 0x0f, 0xbb, 0xc6 }, .bt_r),
    f(&.{ 0x66, 0x0f, 0xab, 0xc6 }, .bt_r), fw(&.{ 0x48, 0x0f, 0xbb, 0xc6 }, .bt_r), f(&.{ 0x0f, 0xab, 0xf6 }, .bt_r),
    f(&.{ 0x0f, 0xba, 0xe6, 0x05 }, .bt_r), f(&.{ 0x0f, 0xba, 0xee, 0x25 }, .bt_r), f(&.{ 0x66, 0x0f, 0xba, 0xf6, 0x0f }, .bt_r), fw(&.{ 0x48, 0x0f, 0xba, 0xfe, 0x3f }, .bt_r),
    // XCHG between registers
    f(&.{ 0x87, 0xc6 }, .xchg_rr), f(&.{ 0x86, 0xf4 }, .xchg_rr), f(&.{ 0x66, 0x87, 0xc6 }, .xchg_rr), fw(&.{ 0x48, 0x87, 0xc6 }, .xchg_rr),
    f(&.{0x96}, .xchg_rr), fw(&.{ 0x48, 0x96 }, .xchg_rr), f(&.{ 0x87, 0xc0 }, .xchg_rr), f(&.{ 0x66, 0x96 }, .xchg_rr),
    // flags
    f(&.{0xf5}, .flag_op), f(&.{0xf8}, .flag_op), f(&.{0xf9}, .flag_op), f(&.{0xfd}, .flag_op), f(&.{0xfc}, .flag_op), f(&.{0x9e}, .flag_op), f(&.{0x9f}, .flag_op),
    // PUSH imm, LEAVE (after push rax; mov ebp, esp)
    f(&.{ 0x6a, 0x80 }, .push_i), f(&.{ 0x68, 0x78, 0x56, 0x34, 0x92 }, .push_i),
    .{ .b = &.{ 0x50, 0x89, 0xe5, 0xc9 }, .h = .leave, .skip = 3 },
};

/// Memory forms, at [rbx+8].
const mem_forms = [_]Form{
    // shifts and rotates: count 1, immediate (also 0 and above the width), CL
    f(&.{ 0xd0, 0x63, 0x08 }, .shift_m), f(&.{ 0xd0, 0x6b, 0x08 }, .shift_m), f(&.{ 0xd0, 0x7b, 0x08 }, .shift_m), f(&.{ 0xd0, 0x43, 0x08 }, .shift_m),
    f(&.{ 0xd0, 0x4b, 0x08 }, .shift_m), f(&.{ 0xd0, 0x53, 0x08 }, .shift_m), f(&.{ 0xd0, 0x5b, 0x08 }, .shift_m),
    f(&.{ 0xc0, 0x63, 0x08, 0x03 }, .shift_m), f(&.{ 0xc0, 0x7b, 0x08, 0x09 }, .shift_m), f(&.{ 0xc0, 0x4b, 0x08, 0x00 }, .shift_m), f(&.{ 0xc0, 0x53, 0x08, 0x09 }, .shift_m),
    f(&.{ 0xd2, 0x63, 0x08 }, .shift_m), f(&.{ 0xd2, 0x6b, 0x08 }, .shift_m), f(&.{ 0xd2, 0x7b, 0x08 }, .shift_m), f(&.{ 0xd2, 0x43, 0x08 }, .shift_m), f(&.{ 0xd2, 0x5b, 0x08 }, .shift_m),
    f(&.{ 0x66, 0xd1, 0x73, 0x08 }, .shift_m), f(&.{ 0x66, 0xc1, 0x6b, 0x08, 0x11 }, .shift_m), f(&.{ 0x66, 0xd3, 0x7b, 0x08 }, .shift_m), f(&.{ 0x66, 0xd3, 0x4b, 0x08 }, .shift_m), f(&.{ 0x66, 0xd3, 0x53, 0x08 }, .shift_m),
    f(&.{ 0xd1, 0x63, 0x08 }, .shift_m), f(&.{ 0xd1, 0x6b, 0x08 }, .shift_m), f(&.{ 0xc1, 0x7b, 0x08, 0x1f }, .shift_m), f(&.{ 0xc1, 0x43, 0x08, 0x21 }, .shift_m),
    f(&.{ 0xd3, 0x63, 0x08 }, .shift_m), f(&.{ 0xd3, 0x6b, 0x08 }, .shift_m), f(&.{ 0xd3, 0x7b, 0x08 }, .shift_m), f(&.{ 0xd3, 0x43, 0x08 }, .shift_m), f(&.{ 0xd3, 0x4b, 0x08 }, .shift_m),
    f(&.{ 0xd3, 0x53, 0x08 }, .shift_m), f(&.{ 0xd3, 0x5b, 0x08 }, .shift_m), f(&.{ 0xc1, 0x5b, 0x08, 0x01 }, .shift_m),
    fw(&.{ 0x48, 0xd1, 0x63, 0x08 }, .shift_m), fw(&.{ 0x48, 0xc1, 0x7b, 0x08, 0x3f }, .shift_m), fw(&.{ 0x48, 0xd3, 0x6b, 0x08 }, .shift_m),
    fw(&.{ 0x48, 0xd3, 0x43, 0x08 }, .shift_m), fw(&.{ 0x48, 0xd3, 0x53, 0x08 }, .shift_m), fw(&.{ 0x48, 0xd3, 0x5b, 0x08 }, .shift_m), fw(&.{ 0x48, 0xc1, 0x53, 0x08, 0x01 }, .shift_m),
    // bit tests: immediate offsets; register offsets (64-bit mode)
    f(&.{ 0x0f, 0xba, 0x63, 0x08, 0x05 }, .bt_m), f(&.{ 0x0f, 0xba, 0x6b, 0x08, 0x25 }, .bt_m), f(&.{ 0x66, 0x0f, 0xba, 0x73, 0x08, 0x0f }, .bt_m),
    f(&.{ 0x0f, 0xba, 0x7b, 0x08, 0x1f }, .bt_m), fw(&.{ 0x48, 0x0f, 0xba, 0x6b, 0x08, 0x3f }, .bt_m),
    fw(&.{ 0x0f, 0xa3, 0x43, 0x08 }, .bt_m), fw(&.{ 0x0f, 0xab, 0x43, 0x08 }, .bt_m), fw(&.{ 0x66, 0x0f, 0xb3, 0x43, 0x08 }, .bt_m), fw(&.{ 0x48, 0x0f, 0xbb, 0x43, 0x08 }, .bt_m),
    // MOVBE
    f(&.{ 0x0f, 0x38, 0xf0, 0x43, 0x08 }, .movbe_m), f(&.{ 0x66, 0x0f, 0x38, 0xf0, 0x43, 0x08 }, .movbe_m), fw(&.{ 0x48, 0x0f, 0x38, 0xf0, 0x43, 0x08 }, .movbe_m),
    f(&.{ 0x0f, 0x38, 0xf1, 0x73, 0x08 }, .movbe_m), f(&.{ 0x66, 0x0f, 0x38, 0xf1, 0x73, 0x08 }, .movbe_m), fw(&.{ 0x48, 0x0f, 0x38, 0xf1, 0x73, 0x08 }, .movbe_m),
};

/// Before the form: what makes a division's dividend usable (none; clear,
/// sign extend or shrink RDX) and a bit offset of -512 to 511 in EAX.
const pres = [_][]const u8{
    &.{},
    &.{ 0x31, 0xd2 }, // xor edx, edx
    &.{0x99}, // cdq
    &.{ 0x48, 0x99 }, // cqo
    &.{ 0x48, 0xc1, 0xea, 0x02 }, // shr rdx, 2
    &.{ 0x25, 0xff, 0x03, 0x00, 0x00, 0x2d, 0x00, 0x02, 0x00, 0x00 }, // and eax, 0x3ff; sub eax, 0x200
};

fn nextSeed(seed: *u64) u64 {
    seed.* = seed.* *% 6364136223846793005 +% 1442695040888963407;
    return seed.*;
}

const edges = [_]u64{ 0, 1, 2, 3, 0xff, 0x80, 0x7f, 0xffff, 0x8000, 0x7fff, 0xffff_ffff, 0x8000_0000, 0x7fff_ffff, 0xffff_ffff_ffff_ffff, 0x8000_0000_0000_0000, 0x7fff_ffff_ffff_ffff, 0xffff_ffff_ffff_fffe, 0x1_0000_0000, 0x0123_4567_89ab_cdef, 0xffff_ff80, 0xffff_ffff_ffff_ff80 };

fn value(seed: *u64) u64 {
    const x = nextSeed(seed);
    return switch (x >> 61) {
        0, 1 => nextSeed(seed),
        2 => nextSeed(seed) & 0xff,
        3 => nextSeed(seed) & 0xffff,
        else => edges[(x >> 20) % edges.len],
    };
}

fn setup(m: *Machine, code: []const u8, addr: u64, next_page: bool, writable: bool, seed0: u64, iters: u64, stride: u64) void {
    var seed = seed0;
    const p0: [*]u64 = @ptrCast(@alignCast(m.mapPage(0x20000, PTE_R | (if (writable) PTE_W else 0)).ptr));
    for (0..512) |i| p0[i] = value(&seed);
    if (next_page) {
        const p1: [*]u64 = @ptrCast(@alignCast(m.mapPage(0x21000, PTE_R | PTE_W).ptr));
        for (0..512) |i| p1[i] = value(&seed);
    }
    m.mapPage(0x40000 - 8192, PTE_R | PTE_W)[0] = 0;
    _ = m.mapPage(0x40000 - 4096, PTE_R | PTE_W);
    m.code(0x10000, code);
    m.regs.rip = 0x10000;
    for (&m.regs.gpr, 0..) |*g, i| g.* = value(&seed) ^ (i & 1);
    m.regs.gpr[state.RSP] = 0x40000 - 256;
    m.regs.gpr[state.RBX] = addr -% 8;
    m.regs.gpr[state.RDI] = iters;
    if (stride != std.math.maxInt(u64)) m.regs.gpr[state.RSI] = stride;
    m.regs.rflags = 0x202 | (value(&seed) & 0x8d5);
    m.cpu.icount = 0;
}

fn expectSame(a: *const Machine, b: *const Machine, ev_a: u32, ev_b: u32) !void {
    if (ev_a != ev_b or a.cpu.ev.access != b.cpu.ev.access or a.cpu.ev.addr != b.cpu.ev.addr or a.cpu.ev.insn != b.cpu.ev.insn or a.cpu.icount != b.cpu.icount) {
        std.debug.print("event mismatch: tier=({},{},{x},{x},ic={}) ref=({},{},{x},{x},ic={}) rip=({x},{x})\n", .{
            ev_a, a.cpu.ev.access, a.cpu.ev.addr, a.cpu.ev.insn, a.cpu.icount,
            ev_b, b.cpu.ev.access, b.cpu.ev.addr, b.cpu.ev.insn, b.cpu.icount,
            a.regs.rip, b.regs.rip,
        });
        return error.TestUnexpectedResult;
    }
    if (!std.mem.eql(u8, std.mem.asBytes(&a.regs), std.mem.asBytes(&b.regs))) {
        std.debug.print("regs mismatch at rip={x}: fl=({x},{x})\n", .{ a.regs.rip, a.regs.rflags, b.regs.rflags });
        for (0..16) |i| {
            if (a.regs.gpr[i] != b.regs.gpr[i]) std.debug.print("  gpr[{}]: tier={x} ref={x}\n", .{ i, a.regs.gpr[i], b.regs.gpr[i] });
        }
        return error.TestUnexpectedResult;
    }
    if (!std.mem.eql(u8, a.mem, b.mem)) {
        std.debug.print("mem mismatch at rip={x}\n", .{a.regs.rip});
        return error.TestUnexpectedResult;
    }
}

var pool: ?*[2]Machine = null;
var pool_key: u8 = 0;

fn pair(compat: bool, next: bool, writable: bool) !*[2]Machine {
    const key: u8 = @as(u8, @intFromBool(compat)) | (@as(u8, @intFromBool(next)) << 1) | (@as(u8, @intFromBool(writable)) << 2);
    if (pool) |p| {
        if (pool_key == key) return p;
        freePool();
    }
    const p = try t.allocator.create([2]Machine);
    p.* = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
    pool = p;
    pool_key = key;
    return p;
}

fn freePool() void {
    if (pool) |p| {
        for (p) |*m| m.deinit();
        t.allocator.destroy(p);
        pool = null;
    }
}

/// loop: add ecx, esi (lazy flags); <pre>; <form>; pushf (the flags to the
/// compared stack); add rbx, rsi; dec edi; jnz loop; int3. Returns the
/// length and the form's offset.
fn loopCode(buf: []u8, pre: []const u8, form: []const u8, compat: bool) struct { n: usize, at: usize } {
    var n: usize = 0;
    buf[0..2].* = .{ 0x01, 0xf1 };
    n += 2;
    @memcpy(buf[n..][0..pre.len], pre);
    n += pre.len;
    const at = n;
    @memcpy(buf[n..][0..form.len], form);
    n += form.len;
    const tail = [_]u8{ 0x9c, 0x48, 0x01, 0xf3, 0xff, 0xcf, 0x75 };
    // (compatibility mode: without the REX.W of add rbx, rsi)
    for (tail, 0..) |byte, i| {
        if (compat and i == 1) continue;
        buf[n] = byte;
        n += 1;
    }
    buf[n] = @bitCast(@as(i8, @intCast(-@as(isize, @intCast(n + 1)))));
    buf[n + 1] = 0xcc;
    return .{ .n = n + 2, .at = at };
}

fn compare(code: []const u8, compat: bool, addr: u64, next_page: bool, writable: bool, seed: u64, iters: u64, stride: u64) !u32 {
    const ms = try pair(compat, next_page, writable);
    for (ms) |*m| setup(m, code, addr, next_page, writable, seed, iters, stride);
    ms[0].cpu.budget = 100_000;
    const a = xrun.run(ms[0].cpu, &ms[0].regs);
    ms[1].cpu.budget = 100_000;
    const b = xrun.runRef(ms[1].cpu, &ms[1].regs);
    try expectSame(&ms[0], &ms[1], a, b);
    if (jc.enabled) try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
    return a;
}

/// The op of the loop's block at byte offset `at`.
fn opAt(m: *Machine, compat: bool, at: usize) !H {
    const blk = try m.cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
    const o = m.cpu.opArena(xops.Op)[m.cpu.opIndex(blk.op)..][0..blk.ninsn];
    for (o) |op| if (op.off == at) return op.h;
    return error.TestUnexpectedResult;
}

fn checkForm(form: Form, compat: bool, pre: []const u8, addr: u64, next: bool, writable: bool, seed: u64, iters: u64, stride: u64) !void {
    var buf: [64]u8 = undefined;
    const c = loopCode(&buf, pre, form.b, compat);
    _ = compare(buf[0..c.n], compat, addr, next, writable, seed, iters, stride) catch |err| {
        std.debug.print("form {x} pre {x} compat={} addr={x} next={} writable={} seed={x}\n", .{ form.b, pre, compat, addr, next, writable, seed });
        return err;
    };
    const ms = pool.?;
    const h = opAt(&ms[0], compat, c.at + form.skip) catch return;
    if (h != form.h) {
        std.debug.print("form {x}: decoded as {s}, not {s}\n", .{ form.b, @tagName(h), @tagName(form.h) });
        return error.TestUnexpectedResult;
    }
}

test "x64 jit int: register forms match the reference, with #DE and lazy flags around them" {
    defer freePool();
    var seed: u64 = 0x1e_0001;
    for ([_]bool{ false, true }) |compat| for (forms) |form| for (pres, 0..) |pre, pi| for (0..3) |_| {
        if (compat and (form.w or pi == 3 or pi == 4)) continue;
        seed +%= 0x9e37_79b9;
        try checkForm(form, compat, pre, 0x20010, true, true, seed, 24, std.math.maxInt(u64));
    };
}

test "x64 jit int: memory forms match the reference at page splits and faults" {
    defer freePool();
    const Sc = struct { addr: u64, next: bool, writable: bool = true };
    const scs = [_]Sc{
        .{ .addr = 0x20010, .next = true },
        .{ .addr = 0x20023, .next = true },
        .{ .addr = 0x20ff8, .next = true }, // later passes split the page end
        .{ .addr = 0x20ff8, .next = false }, // ... into an unmapped page
        .{ .addr = 0x30010, .next = false }, // unmapped
        .{ .addr = 0x20010, .next = false, .writable = false }, // read-only
    };
    var seed: u64 = 0x1e_0002;
    for ([_]bool{ false, true }) |compat| for (scs) |sc| for (mem_forms ++ forms[14..26].*) |form| for ([_]usize{ 0, 1, 2, 5 }) |pi| {
        if (compat and form.w) continue;
        seed +%= 0x9e37_79b9;
        try checkForm(form, compat, pres[pi], sc.addr, sc.next, sc.writable, seed, 6, 3);
    };
}

test "x64 jit int: 64- and 32-bit division take every path to the quotient" {
    defer freePool();
    // (RDX:RAX, divisor): RDX zero, the sign extension, below the divisor
    // (128-bit), above it (#DE), the one signed overflow and a zero divisor.
    const cases = [_][3]u64{
        .{ 0, 1000, 7 },                                          .{ 0, 0xffff_ffff_ffff_ffff, 0xffff_ffff_ffff_ffff },
        .{ 0xffff_ffff_ffff_ffff, 0xffff_ffff_ffff_fff0, 7 },     .{ 0xffff_ffff_ffff_ffff, 0x8000_0000_0000_0000, 0xffff_ffff_ffff_ffff },
        .{ 5, 0x1234_5678_9abc_def0, 0x9000_0000_0000_0001 },   .{ 0x8_0000_0000_0000_0000 >> 4, 3, 0x7fff_ffff_ffff_ffff },
        .{ 9, 0, 9 },                                             .{ 0, 5, 0 },
        .{ 0xffff_ffff_ffff_fffe, 1, 0xffff_ffff_ffff_ffff },     .{ 0x4000_0000_0000_0000, 0, 0x8000_0000_0000_0001 },
        .{ 0xffff_ffff_ffff_ff00, 0x1234, 0xffff_ffff_ffff_f000 }, .{ 0x0000_0000_0000_00ff, 0, 0x7fff_ffff_ffff_ffff },
        // (32-bit: the signed overflow, its sign extension, a quotient of 2^31)
        .{ 0x8000_0000, 0, 0xffff_ffff },                         .{ 0xffff_ffff, 0x8000_0000, 0xffff_ffff },
        .{ 0x4000_0000, 0, 0x8000_0000 },                         .{ 0xffff_ffff_c000_0000, 0, 0x8000_0000 },
    };
    // mov rax, r8; mov rdx, r9; div/idiv r10 (r10d); pushf; dec edi; jnz; int3
    for ([_]u8{ 0x49, 0x41 }) |rex| for ([_]u8{ 0xf2, 0xfa }) |modrm| for (cases) |cs| {
        const code = [_]u8{ 0x4c, 0x89, 0xc0, 0x4c, 0x89, 0xca, rex, 0xf7, modrm, 0x9c, 0xff, 0xcf, 0x75, 0xf2, 0xcc };
        const ms = try pair(false, true, true);
        for (ms) |*m| {
            setup(m, &code, 0x20010, true, true, 5, 20, std.math.maxInt(u64));
            m.regs.gpr[8] = cs[1];
            m.regs.gpr[9] = cs[0];
            m.regs.gpr[10] = cs[2];
        }
        ms[0].cpu.budget = 100_000;
        const a = xrun.run(ms[0].cpu, &ms[0].regs);
        ms[1].cpu.budget = 100_000;
        const b = xrun.runRef(ms[1].cpu, &ms[1].regs);
        expectSame(&ms[0], &ms[1], a, b) catch |err| {
            std.debug.print("rex {x} modrm {x} case {any}\n", .{ rex, modrm, cs });
            return err;
        };
        if (jc.enabled) try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
    };
}

test "x64 jit int: string instructions between compiled ops keep registers and flags" {
    defer freePool();
    // back: add eax, edx; mov esi, ebx; lea edi, [ebx+0x400]; mov ecx, 37;
    // rep movsb; adc eax, eax; lodsb; std; scasb; cld; mov ecx, 9;
    // rep stosb; sbb edx, eax; setb ah; dec ebp; jnz back; int3
    const code = [_]u8{
        0x01, 0xd0, 0x89, 0xde, 0x8d, 0xbb, 0x00, 0x04, 0x00, 0x00, 0xb9, 0x25, 0x00, 0x00, 0x00,
        0xf3, 0xa4, 0x11, 0xc0, 0xac, 0xfd, 0xae, 0xfc, 0xb9, 0x09, 0x00, 0x00, 0x00, 0xf3, 0xaa,
        0x19, 0xc2, 0x0f, 0x92, 0xc4, 0xff, 0xcd, 0x75, 0xd9, 0xcc,
    };
    for ([_]bool{ false, true }) |compat| {
        const ms = try pair(compat, true, true);
        for (ms) |*m| {
            setup(m, &code, 0x20010, true, true, 11, 0, 0);
            m.regs.gpr[state.RBX] = 0x20100;
            m.regs.gpr[state.RBP] = 30;
        }
        ms[0].cpu.budget = 100_000;
        const a = xrun.run(ms[0].cpu, &ms[0].regs);
        ms[1].cpu.budget = 100_000;
        const b = xrun.runRef(ms[1].cpu, &ms[1].regs);
        try expectSame(&ms[0], &ms[1], a, b);
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        if (jc.enabled) try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
    }
}

test "x64 jit int: rep stos of a value whose bytes differ" {
    defer freePool();
    // back: mov ecx, r8d/esi; rep stos; add eax, edx; add edi, 5; inc esi;
    // dec ebp; jnz back; int3: counts from 0, unaligned, across pages
    for ([_]bool{ false, true }) |compat| for (0..3) |size| {
        if (compat and size == 2) continue;
        var buf: [32]u8 = undefined;
        var n: usize = 0;
        const add = struct {
            fn bytes(to: []u8, at: *usize, b: []const u8) void {
                @memcpy(to[at.*..][0..b.len], b);
                at.* += b.len;
            }
        }.bytes;
        add(&buf, &n, &.{ 0x89, 0xf1, 0xf3 });
        add(&buf, &n, ([_][]const u8{ &.{ 0x66, 0xab }, &.{0xab}, &.{ 0x48, 0xab } })[size]);
        add(&buf, &n, &.{ 0x01, 0xd0, 0x83, 0xc7, 0x05, 0x83, 0xc6, 0x01, 0x83, 0xed, 0x01, 0x75 });
        buf[n] = @bitCast(-@as(i8, @intCast(n + 1)));
        n += 1;
        add(&buf, &n, &.{0xcc});
        const ms = try pair(compat, true, true);
        for (ms) |*m| {
            setup(m, buf[0..n], 0x20010, true, true, 11, 0, 0);
            m.regs.gpr[state.RAX] = 0x1122_3344;
            m.regs.gpr[state.RDX] = 0x0103_0507;
            m.regs.gpr[state.RSI] = 0;
            m.regs.gpr[state.RDI] = 0x20103;
            m.regs.gpr[state.RBP] = 40;
        }
        ms[0].cpu.budget = 100_000;
        const a = xrun.run(ms[0].cpu, &ms[0].regs);
        ms[1].cpu.budget = 100_000;
        const b = xrun.runRef(ms[1].cpu, &ms[1].regs);
        try expectSame(&ms[0], &ms[1], a, b);
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        if (jc.enabled) try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
    };
}

/// BMI1, BMI2, POPCNT, LZCNT and TZCNT: EAX (EDX: VEX.vvvv) from ESI or
/// [rbx+8], 32 and 64 bits (VEX.W also in compatibility mode).
const bmi_forms = [_]Form{
    f(&.{ 0xf3, 0x0f, 0xb8, 0xc6 }, .bit_r),             f(&.{ 0xf3, 0x0f, 0xb8, 0x43, 0x08 }, .bit_m),
    fw(&.{ 0xf3, 0x48, 0x0f, 0xb8, 0x43, 0x08 }, .bit_m), f(&.{ 0xf3, 0x0f, 0xbc, 0x43, 0x08 }, .bit_m),
    f(&.{ 0xf3, 0x0f, 0xbd, 0x43, 0x08 }, .bit_m),       fw(&.{ 0xf3, 0x48, 0x0f, 0xbd, 0x43, 0x08 }, .bit_m),
    fw(&.{ 0xf3, 0x48, 0x0f, 0xbc, 0x43, 0x08 }, .bit_m),
    // ANDN, BLSR, BLSMSK, BLSI, BZHI, PEXT, PDEP, BEXTR, SHLX, SARX, SHRX, RORX
    f(&.{ 0xc4, 0xe2, 0x68, 0xf2, 0x43, 0x08 }, .bit_m), f(&.{ 0xc4, 0xe2, 0xe8, 0xf2, 0x43, 0x08 }, .bit_m),
    f(&.{ 0xc4, 0xe2, 0x68, 0xf3, 0x4b, 0x08 }, .bit_m), f(&.{ 0xc4, 0xe2, 0x68, 0xf3, 0x53, 0x08 }, .bit_m),
    f(&.{ 0xc4, 0xe2, 0xe8, 0xf3, 0x5b, 0x08 }, .bit_m), f(&.{ 0xc4, 0xe2, 0x68, 0xf3, 0x5b, 0x08 }, .bit_m),
    f(&.{ 0xc4, 0xe2, 0x68, 0xf5, 0x43, 0x08 }, .bit_m), f(&.{ 0xc4, 0xe2, 0xe8, 0xf5, 0x43, 0x08 }, .bit_m),
    f(&.{ 0xc4, 0xe2, 0x6a, 0xf5, 0x43, 0x08 }, .bit_m), f(&.{ 0xc4, 0xe2, 0xea, 0xf5, 0x43, 0x08 }, .bit_m),
    f(&.{ 0xc4, 0xe2, 0x6b, 0xf5, 0x43, 0x08 }, .bit_m), f(&.{ 0xc4, 0xe2, 0xeb, 0xf5, 0x43, 0x08 }, .bit_m),
    f(&.{ 0xc4, 0xe2, 0x68, 0xf7, 0x43, 0x08 }, .bit_m), f(&.{ 0xc4, 0xe2, 0xe8, 0xf7, 0x43, 0x08 }, .bit_m),
    f(&.{ 0xc4, 0xe2, 0x69, 0xf7, 0x43, 0x08 }, .bit_m), f(&.{ 0xc4, 0xe2, 0xea, 0xf7, 0x43, 0x08 }, .bit_m),
    f(&.{ 0xc4, 0xe2, 0x6b, 0xf7, 0x43, 0x08 }, .bit_m), f(&.{ 0xc4, 0xe2, 0xeb, 0xf7, 0x43, 0x08 }, .bit_m),
    f(&.{ 0xc4, 0xe3, 0x7b, 0xf0, 0x43, 0x08, 0x05 }, .bit_m), f(&.{ 0xc4, 0xe3, 0xfb, 0xf0, 0x43, 0x08, 0x3d }, .bit_m),
    // the register forms new with bit_m: PEXT, PDEP, BEXTR (and the
    // source register as the destination)
    f(&.{ 0xc4, 0xe2, 0x6a, 0xf5, 0xc6 }, .bit_r), f(&.{ 0xc4, 0xe2, 0xeb, 0xf5, 0xc6 }, .bit_r),
    f(&.{ 0xc4, 0xe2, 0x68, 0xf7, 0xc6 }, .bit_r), f(&.{ 0xc4, 0xe2, 0xe8, 0xf7, 0xc6 }, .bit_r),
    f(&.{ 0xc4, 0xe2, 0x6b, 0xf5, 0xf6 }, .bit_r), f(&.{ 0xc4, 0xe2, 0x6a, 0xf5, 0xd6 }, .bit_r),
    f(&.{ 0xc4, 0xe2, 0x68, 0xf7, 0xd6 }, .bit_r),
};

test "x64 jit int: BMI, POPCNT, LZCNT and TZCNT memory forms match the reference at page splits and faults" {
    defer freePool();
    const Sc = struct { addr: u64, next: bool, writable: bool = true };
    const scs = [_]Sc{
        .{ .addr = 0x20010, .next = true },
        .{ .addr = 0x20023, .next = true },
        .{ .addr = 0x20ff8, .next = true },
        .{ .addr = 0x20ff8, .next = false },
        .{ .addr = 0x30010, .next = false },
        .{ .addr = 0x20010, .next = false, .writable = false },
    };
    // EDX: a BEXTR control or a PDEP/PEXT source in range (else random)
    const pre_bextr = [_]u8{ 0x81, 0xe2, 0x3f, 0x3f, 0x00, 0x00 }; // and edx, 0x3f3f
    var seed: u64 = 0x1e_0b01;
    for ([_]bool{ false, true }) |compat| for (scs) |sc| for (bmi_forms) |form| for ([_][]const u8{ &.{}, &pre_bextr }) |pre| for (0..2) |_| {
        if (compat and form.w) continue;
        seed +%= 0x9e37_79b9;
        try checkForm(form, compat, pre, sc.addr, sc.next, sc.writable, seed, 6, 3);
    };
}

test "x64 jit int: BMI memory forms stay compiled in a loop" {
    if (!jc.enabled) return;
    defer freePool();
    for (bmi_forms) |form| {
        if (form.h != .bit_m) continue;
        var buf: [64]u8 = undefined;
        const c = loopCode(&buf, &.{}, form.b, false);
        freePool();
        const ms = try pair(false, true, true);
        for (ms) |*m| setup(m, buf[0..c.n], 0x20010, true, true, 0x77, 400, 0);
        ms[0].cpu.budget = 100_000;
        const a = xrun.run(ms[0].cpu, &ms[0].regs);
        ms[1].cpu.budget = 100_000;
        const b = xrun.runRef(ms[1].cpu, &ms[1].regs);
        try expectSame(&ms[0], &ms[1], a, b);
        if (ms[0].cpu.priv.jit.handbacks > 2) {
            std.debug.print("form {x}: {} hand-backs\n", .{ form.b, ms[0].cpu.priv.jit.handbacks });
            return error.TestUnexpectedResult;
        }
    }
}
