// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa
//
// Random self-loops of float ops under changing MXCSR states and of strided
// memory accesses over pages that come, go and hold the loop's own code,
// and of calls with random stack frames, compared with the reference executor
// (the hoisted MXCSR checks and known-normal lanes of vec.zig and vecf.zig;
// the page windows, hoisted and coalesced TLB checks of mem.zig).
// -Dkwemu-x64-fuzz=N runs N/50 loops of each kind (twice that of the memory
// ones), -Dkwemu-x64-fuzz-seed=S others.
const std = @import("std");
const t = std.testing;
const kw = @import("kw_h");
const kw_options = @import("kwemu_options");
const jc = @import("../../emu/jitcore.zig");
const state = @import("../state.zig");
const xrun = @import("../run.zig");
const base = @import("tests.zig");
const Machine = base.Machine;

const PTE_V: u64 = 1 << 0;
const PTE_R: u64 = 1 << 1;
const PTE_W: u64 = 1 << 2;
const PTE_X: u64 = 1 << 3;

const loops: usize = if (kw_options.x64_fuzz != 0) kw_options.x64_fuzz / 50 else 300;

fn run(m: *Machine, budget: u64) u32 {
    m.cpu.budget = budget;
    return xrun.run(m.cpu, &m.regs);
}

fn runRef(m: *Machine, budget: u64) u32 {
    m.cpu.budget = budget;
    return xrun.runRef(m.cpu, &m.regs);
}

fn expectSame(ms: *[2]Machine, a: u32, b: u32) !void {
    var u = [2]Machine{ ms[0], ms[1] };
    for (&u) |*m| m.mem = m.mem[0..@intCast(m.next)];
    try base.expectEqMachines(&u[0], &u[1], a, b);
}

const Code = struct {
    b: [512]u8 = undefined,
    n: usize = 0,

    fn put(c: *Code, bs: []const u8) void {
        @memcpy(c.b[c.n..][0..bs.len], bs);
        c.n += bs.len;
    }
    /// jcc (0x70 + cc) back to `to`, in its long form.
    fn back(c: *Code, cc: u8, to: usize) void {
        c.put(&.{ 0x0f, 0x80 | cc });
        const rel: i32 = @as(i32, @intCast(to)) - @as(i32, @intCast(c.n + 4));
        c.put(std.mem.asBytes(&rel));
    }
    /// A legacy or VEX SSE instruction: map 1-3, pp, opcode, ModR/M.
    fn sse(c: *Code, vex: bool, map: u8, pp: u8, op: u8, l: u8, w: u8, vvvv: u8, modrm: u8) void {
        if (vex) {
            c.put(&.{ 0xc4, 0xe0 | map, w << 7 | (~vvvv & 15) << 3 | l << 2 | pp, op, modrm });
            return;
        }
        switch (pp) {
            0 => {},
            1 => c.put(&.{0x66}),
            2 => c.put(&.{0xf3}),
            else => c.put(&.{0xf2}),
        }
        c.put(&.{0x0f});
        if (map == 2) c.put(&.{0x38});
        if (map == 3) c.put(&.{0x3a});
        c.put(&.{ op, modrm });
    }
};

// ---- float loops ---------------------------------------------------------------

fn f32Lane(r: std.Random) u32 {
    return switch (r.uintLessThan(u8, 24)) {
        0 => 0,
        1 => 0x8000_0000,
        2 => r.int(u32) & 0x807f_ffff, // denormal
        3 => 0x0080_0000 | (r.int(u32) & 0x8000_0003),
        4 => 0x7f80_0000,
        5 => 0x7fc0_0000 | (r.int(u32) & 0x8000_0fff),
        6 => 0x7f7f_ffff,
        7 => r.int(u32),
        8, 9 => (0x0080_0000 * r.intRangeAtMost(u32, 1, 3)) | (r.int(u32) & 0x8000_0003),
        10...15 => @bitCast(@as(f32, @floatFromInt(r.intRangeAtMost(i32, -16, 16))) * 0.5),
        else => @bitCast(@as(f32, 1.0) + r.float(f32)),
    };
}

fn f64Lane(r: std.Random) u64 {
    return switch (r.uintLessThan(u8, 24)) {
        0 => 0,
        1 => 1 << 63,
        2 => r.int(u64) & 0x800f_ffff_ffff_ffff,
        3 => 0x0010_0000_0000_0000 | (r.int(u64) & 0x8000_0000_0000_0003),
        4 => 0x7ff0_0000_0000_0000,
        5 => 0x7ff8_0000_0000_0000 | (r.int(u64) & 0xfff),
        6 => 0x7fef_ffff_ffff_ffff,
        7 => r.int(u64),
        8, 9 => (0x0010_0000_0000_0000 * r.intRangeAtMost(u64, 1, 3)) | (r.int(u64) & 0x8000_0000_0000_0003),
        10...15 => @bitCast(@as(f64, @floatFromInt(r.intRangeAtMost(i32, -16, 16))) * 0.5),
        else => @bitCast(@as(f64, 1.0) + r.float(f64)),
    };
}

fn lane(r: std.Random, wide: bool) u64 {
    if (wide) return f64Lane(r);
    return f32Lane(r) | @as(u64, f32Lane(r)) << 32;
}

fn fpOp(c: *Code, r: std.Random, wide: bool, compat: bool) void {
    const reg = r.uintLessThan(u8, 6);
    const rm = r.uintLessThan(u8, 6);
    const v = r.uintLessThan(u8, 6);
    const vex = r.boolean();
    const l: u8 = if (vex) r.uintLessThan(u8, 2) else 0;
    const pd: u8 = @intFromBool(wide);
    const sd: u8 = if (wide) 3 else 2;
    // [rbx + 32 * n], or a register
    const mem = r.uintLessThan(u8, 4) == 0;
    const modrm: u8 = if (mem) 0x43 | reg << 3 else 0xc0 | reg << 3 | rm;
    const disp: u8 = r.uintLessThan(u8, 4) * 32;
    const D = struct {
        fn f(cc: *Code, m: bool, d: u8) void {
            if (m) cc.put(&.{d});
        }
    }.f;
    const reg_only: u8 = 0xc0 | reg << 3 | rm;
    switch (r.uintLessThan(u8, 28)) {
        24, 25 => { // MOVD from EAX, a denormal; MOVQ, MOVDQU, MOVSD/SS or MOVLPS from memory
            const k = r.uintLessThan(u8, 5);
            switch (k) {
                0 => return c.sse(vex, 1, 1, 0x6e, 0, 0, 0, 0xc0 | reg << 3),
                1 => c.sse(vex, 1, 2, 0x7e, 0, 0, 0, 0x43 | reg << 3),
                2 => c.sse(vex, 1, 2, 0x6f, l, 0, 0, 0x43 | reg << 3),
                3 => c.sse(vex, 1, sd, 0x10, 0, 0, 0, 0x43 | reg << 3),
                else => c.sse(vex, 1, 0, 0x12, 0, 0, v, 0x43 | reg << 3),
            }
            c.put(&.{disp});
        },
        26 => { // reg = v - v * 1 where rm holds 1: an exact zero of any product
            c.sse(true, 2, 1, 0xbc, l, pd, v, 0xc0 | reg << 3 | rm);
        },
        0...6 => {
            c.sse(vex, 1, pd, ([_]u8{ 0x58, 0x59, 0x5c, 0x5e, 0x58, 0x59, 0x5d, 0x5f })[r.uintLessThan(usize, 8)], l, 0, v, modrm);
            D(c, mem, disp);
        },
        7...12 => {
            c.sse(vex, 1, sd, ([_]u8{ 0x58, 0x59, 0x5c, 0x5e, 0x58, 0x59, 0x5d, 0x5f })[r.uintLessThan(usize, 8)], 0, 0, v, modrm);
            D(c, mem, disp);
        },
        13 => {
            const scalar = r.boolean();
            c.sse(vex, 1, if (scalar) sd else pd, 0x51, if (scalar) 0 else l, 0, if (scalar) v else 0, modrm);
            D(c, mem, disp);
        },
        14 => c.sse(vex, 1, if (wide) 1 else 3, ([_]u8{ 0x7c, 0x7d, 0xd0 })[r.uintLessThan(usize, 3)], l, 0, v, reg_only),
        15 => {
            c.sse(vex, 1, pd, 0xc2, l, 0, v, modrm);
            D(c, mem, disp);
            c.put(&.{r.uintLessThan(u8, 8)});
        },
        16 => c.sse(vex, 1, r.uintLessThan(u8, 4), 0x5a, 0, 0, 0, reg_only),
        17, 18 => if (compat or !wide) {
            // integer lanes under the float ones: MOVD, PADDD, PSRLD, XORPS, UNPCKLPS
            switch (r.uintLessThan(u8, 4)) {
                0 => c.sse(vex, 1, 1, 0x6e, 0, 0, 0, 0xc0 | reg << 3 | 0),
                1 => c.sse(vex, 1, 1, 0xfe, l, 0, v, reg_only),
                2 => c.sse(vex, 1, 0, 0x57, l, 0, v, reg_only),
                else => c.sse(vex, 1, 0, 0x14, l, 0, v, reg_only),
            }
        } else c.sse(vex, 1, 1, ([_]u8{ 0xd4, 0x14, 0x15, 0x57 })[r.uintLessThan(usize, 4)], l, 0, v, reg_only),
        19 => c.sse(vex, 1, ([_]u8{ 0, 1, 2, 3 })[r.uintLessThan(usize, 4)], 0x10, 0, 0, v, reg_only),
        20 => { // MOVQ2DQ, the stale lanes of a generic op; MOVQ
            if (r.boolean()) c.put(&.{ 0xf3, 0x0f, 0xd6, 0xc0 | reg << 3 | (rm & 7) }) else c.put(&.{ 0xf3, 0x0f, 0x7e, reg_only });
        },
        21 => {
            c.sse(vex, 3, 1, 0x08 + r.uintLessThan(u8, 2), l, 0, 0, reg_only);
            c.put(&.{r.uintLessThan(u8, 5)});
        },
        else => { // 22, 23, 27
            const op = ([_]u8{ 0x90, 0xa0, 0xb0 })[r.uintLessThan(usize, 3)] | (6 + r.uintLessThan(u8, 10));
            c.sse(true, 2, 1, op, r.uintLessThan(u8, 2), pd, v, modrm);
            D(c, mem, disp);
        },
    }
}

const csrs = [_]u32{ 0x1f80, 0x1fa0, 0x1fbe, 0x1fbf, 0x1fe0, 0x1ffe, 0x9fa0, 0x9fbe, 0x9fe0, 0x3fa0, 0x5fbe, 0x7fa0, 0x1ea0, 0x0fa0, 0x1da0, 0x1fa1, 0x1fc0, 0x1f20 };

test "x64 jit fpmem: random float loops match the reference as MXCSR changes between runs" {
    var prng = std.Random.DefaultPrng.init(kw_options.x64_fuzz_seed +% 0x6670);
    const r = prng.random();
    for (0..loops) |li| {
        const compat = r.boolean();
        const wide = r.boolean();
        var c: Code = .{};
        for (0..r.intRangeAtMost(usize, 1, 9)) |_| fpOp(&c, r, wide, compat);
        c.put(&.{ 0xff, 0xc9 }); // dec ecx
        c.back(5, 0);
        c.put(&.{0xcc});
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| m.code(0x10000, c.b[0..c.n]);
        for (0..8) |round| {
            var regs: [8][4]u64 = undefined;
            for (&regs) |*q| for (q) |*x| {
                x.* = if (round < 2) (if (wide) @bitCast(@as(f64, 1.0) + r.float(f64)) else @as(u64, 0x3f80_0000_3f80_0000) | (r.int(u64) & 0x007f_ffff_007f_ffff)) else lane(r, wide);
            };
            var data: [20]u64 = undefined;
            const denormals = round >= 2 and r.boolean();
            for (&data) |*x| x.* = if (denormals) r.int(u64) & @as(u64, if (wide) 0x800f_ffff_ffff_ffff else 0x807f_ffff_807f_ffff) else lane(r, wide);
            const csr = if (round == 0) 0x1fa0 else csrs[r.uintLessThan(usize, csrs.len)];
            const rax = r.int(u32) & 0x807f_ffff;
            const n = r.intRangeAtMost(u64, 1, 6);
            for (&ms) |*m| {
                const page = m.mapPage(0x20000, PTE_R | PTE_W);
                @memcpy(page[0..160], std.mem.sliceAsBytes(&data));
                m.regs.rip = 0x10000;
                m.regs.mxcsr = csr;
                for (0..8) |i| m.regs.ymm[i] = regs[i];
                m.regs.gpr[state.RAX] = rax;
                m.regs.gpr[state.RCX] = n;
                m.regs.gpr[state.RBX] = 0x20000;
            }
            for (0..3) |_| {
                const budget = r.intRangeAtMost(u64, 1, 40);
                const a = run(&ms[0], budget);
                const b = runRef(&ms[1], budget);
                expectSame(&ms, a, b) catch |err| {
                    std.debug.print("float loop {} round {} compat={} wide={} mxcsr={x} n={} code={x}\n in {any}\n data {any}\n", .{ li, round, compat, wide, csr, n, c.b[0..c.n], regs, data });
                    return err;
                };
                if (a != kw.KW_EV_BUDGET) break;
            }
        }
        if (jc.enabled) try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
    }
}

// ---- memory loops ----------------------------------------------------------------

fn pte(m: *Machine, va: u64) *u64 {
    var pa = m.root;
    var level: u6 = 3;
    while (true) : (level -= 1) {
        const tbl: *[512]u64 = @ptrCast(@alignCast(m.mem[@intCast(pa - 0x8000_0000)..][0..4096].ptr));
        const e = &tbl[@intCast((va >> (12 + 9 * level)) & 511)];
        if (level == 0) return e;
        pa = (e.* >> 10) << 12;
    }
}

const area: u64 = 0x20000;
const n_pages = 6;

/// Give page i of the area permissions `perms` (0: none), as mprotect or munmap.
fn protect(m: *Machine, va: u64, perms: u64) void {
    const e = pte(m, va);
    e.* = (e.* & ~(PTE_V | PTE_R | PTE_W | PTE_X)) | perms | @as(u64, if (perms != 0) PTE_V else 0);
    m.cpu.flushRange(va, va + 4096);
}

const Mem = struct {
    c: Code = .{},
    r: std.Random,
    compat: bool,
    stack: bool,
    /// How many of five accesses go through FS.
    fs: u8,
    /// Loads change nothing that is stored, and stores write NOP bytes: what
    /// overwrites the loop stays harmless.
    moves: bool,

    /// ModR/M, SIB and displacement of a random operand: reg field `reg`.
    fn operand(g: *Mem, reg: u8) void {
        const r = g.r;
        const b = ([_]u8{ 3, 6, 7, 5 })[r.uintLessThan(usize, 4)]; // rbx rsi rdi rbp
        const disp: i8 = switch (r.uintLessThan(u8, 5)) {
            0 => 0,
            1 => r.int(i8),
            else => @intCast(@as(i32, r.intRangeAtMost(i32, -8, 15)) * 8),
        };
        if (g.fs == 3 and !g.compat and r.boolean()) { // [disp32], off FS when prefixed
            g.c.put(&.{ 0x04 | reg << 3, 0x25 });
            const at: u32 = @intCast(area + 0x1000 + r.uintLessThan(u32, 8) * 4);
            return g.c.put(std.mem.asBytes(&at));
        }
        switch (r.uintLessThan(u8, 8)) {
            0...4 => g.c.put(&.{ 0x40 | reg << 3 | b, @bitCast(disp) }),
            // [base + rdx * scale + disp8]
            5, 6 => g.c.put(&.{ 0x44 | reg << 3, r.uintLessThan(u8, 4) << 6 | 2 << 3 | b, @bitCast(disp) }),
            // [rdx * 4 + disp32]
            else => {
                g.c.put(&.{ 0x04 | reg << 3, 2 << 6 | 2 << 3 | 5 });
                const at: u32 = @intCast(area + r.uintLessThan(u32, 0x3000));
                g.c.put(std.mem.asBytes(&at));
            },
        }
    }

    fn rexw(g: *Mem) void {
        if (!g.compat and g.r.uintLessThan(u8, 8) != 0) g.c.put(&.{0x48});
    }

    fn step(g: *Mem) void {
        const r = g.r;
        const k = r.uintLessThan(u8, 30);
        if (g.fs == 3 and !g.compat and r.uintLessThan(u8, 8) == 0) return g.c.put(&.{ 0xf3, 0x48, 0x0f, 0xae, 0xd2 }); // wrfsbase rdx
        if (g.moves) switch (k) {
            0...3 => { // cmp eax, [m]
                g.c.put(&.{0x3b});
                return g.operand(0);
            },
            8, 10, 11, 12, 14, 23...29 => return g.c.put(&.{0x90}),
            else => {},
        };
        // an FS segment access: the thread area of a few bytes to a page
        if (!g.compat and k <= 11 and r.uintLessThan(u8, 5) < g.fs) g.c.put(&.{0x64});
        switch (k) {
            0...3 => { // mov eax, [m]
                g.c.put(&.{0x8b});
                g.operand(0);
            },
            4...7 => { // mov [m], eax
                g.c.put(&.{0x89});
                g.operand(0);
            },
            8 => { // movzx eax, byte [m] / word
                g.c.put(&.{ 0x0f, 0xb6 + r.uintLessThan(u8, 2) });
                g.operand(0);
            },
            9 => { // mov [m], al
                g.c.put(&.{0x88});
                g.operand(0);
            },
            10 => { // add eax, [m]
                g.c.put(&.{0x03});
                g.operand(0);
            },
            11 => { // add [m], eax
                g.c.put(&.{0x01});
                g.operand(0);
            },
            12 => { // movdqu xmm0, [m]
                g.c.put(&.{ 0xf3, 0x0f, 0x6f });
                g.operand(0);
            },
            13 => { // movdqu [m], xmm0
                g.c.put(&.{ 0xf3, 0x0f, 0x7f });
                g.operand(0);
            },
            14 => { // vmovdqu ymm1, [m]
                g.c.put(&.{ 0xc5, 0xfe, 0x6f });
                g.operand(1);
            },
            15 => { // vmovdqu [m], ymm1
                g.c.put(&.{ 0xc5, 0xfe, 0x7f });
                g.operand(1);
            },
            16 => { // vpaddd ymm2, ymm1, [m]
                g.c.put(&.{ 0xc5, 0xf5, 0xfe });
                g.operand(2);
            },
            17 => { // movaps xmm3, [m]
                g.c.put(&.{ 0x0f, 0x28 });
                g.operand(3);
            },
            18...21 => { // add/sub pointer or index, imm
                g.rexw();
                const reg = ([_]u8{ 3, 6, 7, 5, 2 })[r.uintLessThan(usize, 5)];
                const sub: u8 = if (r.uintLessThan(u8, 3) == 0) 0xe8 else 0xc0;
                if (r.uintLessThan(u8, 4) == 0) {
                    g.c.put(&.{ 0x81, sub | reg });
                    const imm: i32 = ([_]i32{ 256, 512, 1024, 2048, 2040, 4096, 24 })[r.uintLessThan(usize, 7)];
                    g.c.put(std.mem.asBytes(&imm));
                } else g.c.put(&.{ 0x83, sub | reg, ([_]u8{ 1, 4, 8, 16, 32, 64, 12, 24 })[r.uintLessThan(usize, 8)] });
            },
            22 => { // lea ptr, [ptr + disp8]
                g.rexw();
                const reg = ([_]u8{ 3, 6, 7, 5 })[r.uintLessThan(usize, 4)];
                g.c.put(&.{ 0x8d, 0x40 | reg << 3 | reg, r.int(u8) });
            },
            23 => { // inc/dec edx or mov rsi, rdi
                if (r.boolean()) {
                    g.rexw();
                    g.c.put(&.{ 0xff, if (r.boolean()) 0xc2 else 0xca });
                } else {
                    g.rexw();
                    g.c.put(&.{ 0x89, 0xfe });
                }
            },
            24, 25 => if (g.stack) { // push/pop, push imm
                switch (r.uintLessThan(u8, 6)) {
                    0, 1 => g.c.put(&.{0x50}),
                    2 => g.c.put(&.{ 0x66, 0x50 }),
                    3 => g.c.put(&.{ 0x6a, r.int(u8) }),
                    4 => g.c.put(&.{0x58}),
                    else => g.c.put(&.{ 0x66, 0x58 }),
                }
            } else g.c.put(&.{0x90}),
            26 => { // a side exit: test al, 0x55; jz +1 (over the int3 below)
                g.c.put(&.{ 0xa8, @as(u8, 1) << r.uintLessThan(u3, 7) });
                g.c.put(&.{ 0x75, 0x00 }); // jnz next: both ways the same place
            },
            27 => { // adc eax, 1; an op that keeps CF live
                g.c.put(&.{ 0x83, 0xd0, 0x01 });
            },
            28 => if (r.uintLessThan(u8, 3) == 0) g.c.put(&.{ 0x9c, 0x9d }) else g.c.put(&.{0x90}), // pushf; popf
            else => { // fsincos-free generic op: xchg [m], eax
                g.c.put(&.{0x87});
                g.operand(0);
            },
        }
    }
};

test "x64 jit fpmem: random strided memory loops match the reference while pages change" {
    var prng = std.Random.DefaultPrng.init(kw_options.x64_fuzz_seed +% 0x6d65);
    const r = prng.random();
    for (0..loops * 2) |li| {
        const compat = r.boolean();
        const smc = r.uintLessThan(u8, 5) == 0;
        const wrap = compat and r.uintLessThan(u8, 5) == 0;
        var g: Mem = .{ .r = r, .compat = compat, .stack = r.uintLessThan(u8, 3) == 0, .fs = r.uintLessThan(u8, 4), .moves = smc };
        for (0..r.intRangeAtMost(usize, 1, 10)) |_| g.step();
        g.c.put(&.{ 0xff, 0xc9 }); // dec ecx
        g.c.back(5, 0);
        g.c.put(&.{0xcc});
        const c = &g.c;
        const code_at: u64 = if (smc) area + 0x2f00 - 0x200 else 0x10000;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        const lo: u64 = if (wrap) 0xffff_e000 else area;
        for (&ms) |*m| {
            for (0..n_pages) |i| {
                const va = if (compat) (lo + i * 4096) & 0xffff_ffff else lo + i * 4096;
                const p = m.mapPage(va, PTE_R | PTE_W);
                for (p, 0..) |*x, k| x.* = if (smc) 0x90 else @truncate(k *% 7 +% i *% 31 +% 1);
            }
            m.code(code_at, c.b[0..c.n]);
        }
        const init_regs = ms[0].regs;
        for (0..3) |round| {
            var gpr: [16]u64 = undefined;
            for (&gpr) |*x| {
                x.* = lo + 0x1000 + r.uintLessThan(u64, 0x3000);
                if (r.uintLessThan(u8, 4) != 0) x.* &= ~@as(u64, 7);
                if (compat) x.* &= 0xffff_ffff;
            }
            gpr[state.RDX] = r.uintLessThan(u64, 64);
            gpr[state.RCX] = r.intRangeAtMost(u64, 1, 300);
            gpr[state.RSP] &= ~@as(u64, 7);
            for (&ms) |*m| {
                m.regs = init_regs;
                for (0..8) |i| m.regs.gpr[i] = gpr[i];
                m.regs.gpr[state.RAX] = if (smc) 0x9090_9090 else 0x1234_5678;
                if (smc) for (0..4) |i| {
                    m.regs.ymm[i] = @splat(0x9090_9090_9090_9090);
                };
                m.regs.rip = code_at;
                if (!compat) m.regs.fs_base = gpr[8] & 0x7f8;
                m.regs.mxcsr = 0x1fa0;
            }
            if (smc) for (&ms) |*m| m.code(code_at, c.b[0..c.n]);
            for (0..12) |slice| {
                // mprotect, munmap or a page back again between the slices
                if (r.uintLessThan(u8, 2) == 0) {
                    const va = (lo + r.uintLessThan(u64, n_pages) * 4096) & @as(u64, if (compat) 0xffff_ffff else ~@as(u64, 0));
                    const x: u64 = if (smc and va == code_at & ~@as(u64, 0xfff)) PTE_X else 0;
                    const perms = ([_]u64{ 0, PTE_R, PTE_R | PTE_W, PTE_R | PTE_W })[r.uintLessThan(usize, 4)];
                    if (x == 0 or perms & PTE_W != 0) for (&ms) |*m| protect(m, va, perms | x);
                }
                const budget = r.intRangeAtMost(u64, 1, 900);
                const a = run(&ms[0], budget);
                const b = runRef(&ms[1], budget);
                expectSame(&ms, a, b) catch |err| {
                    std.debug.print("memory loop {} round {} slice {} compat={} smc={} wrap={} code={x}\n gpr {any}\n", .{ li, round, slice, compat, smc, wrap, c.b[0..c.n], gpr });
                    return err;
                };
                if (a == kw.KW_EV_FAULT) {
                    // as a demand fault or a COW break, or the end of it
                    const va = ms[1].cpu.ev.addr & ~@as(u64, 0xfff);
                    var known = false;
                    for (0..n_pages) |i| {
                        const p = lo + i * 4096;
                        known = known or va == if (compat) p & 0xffff_ffff else p;
                    }
                    if (!known) break;
                    const x: u64 = if (smc and va == code_at & ~@as(u64, 0xfff)) PTE_X else 0;
                    for (&ms) |*m| protect(m, va, PTE_R | PTE_W | x);
                } else if (a != kw.KW_EV_BUDGET) break;
            }
        }
        if (jc.enabled) try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
    }
}

test "x64 jit fpmem: values that decay into denormals match the reference under DAZ and FTZ at every guard level" {
    // loop: <mul> x0, x1; <add> x2, x0; <max> x3, x0; dec ecx; jnz loop; int3
    // x0 halves from 2^8 smallest normals to zero, so the module compiled
    // for normal values meets denormal results, then denormal operands.
    for ([_]bool{ false, true }) |compat| for ([_]u8{ 0, 1, 2, 3 }) |pp| for (csrs) |csr| {
        const wide = pp & 1 != 0;
        var c: Code = .{};
        c.sse(false, 1, pp, 0x59, 0, 0, 0, 0xc1);
        c.sse(false, 1, pp, 0x58, 0, 0, 0, 0xd0);
        c.sse(false, 1, pp, 0x5f, 0, 0, 0, 0xd8);
        c.put(&.{ 0xff, 0xc9 });
        c.back(5, 0);
        c.put(&.{0xcc});
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        const start: u64 = if (wide) @bitCast(std.math.ldexp(@as(f64, 1), -1014)) else @as(u32, @bitCast(std.math.ldexp(@as(f32, 1), -118)));
        const half: u64 = if (wide) @bitCast(@as(f64, 0.5)) else @as(u32, @bitCast(@as(f32, 0.5)));
        for (&ms) |*m| {
            m.code(0x10000, c.b[0..c.n]);
            m.regs.rip = 0x10000;
            m.regs.mxcsr = csr;
            m.regs.gpr[state.RCX] = 90;
            m.regs.ymm[0] = @splat(if (wide) start else start | start << 32);
            m.regs.ymm[1] = @splat(if (wide) half else half | half << 32);
        }
        for (0..500) |_| {
            const a = run(&ms[0], 7);
            const b = runRef(&ms[1], 7);
            expectSame(&ms, a, b) catch |err| {
                std.debug.print("decay pp={} compat={} mxcsr={x}\n", .{ pp, compat, csr });
                return err;
            };
            if (a != kw.KW_EV_BUDGET) break;
        }
    };
}

test "x64 jit fpmem: a loop over 256 bytes a pass keeps its read window on read-only pages" {
    // loop: vpaddq ymm(i), ymm(i), [rsi+32*i], i = 0..7; add rsi, 256; dec ecx; jnz loop; int3
    if (!jc.enabled) return;
    var c: Code = .{};
    for (0..8) |i| {
        const disp: i32 = @intCast(32 * i);
        const v: u8 = @intCast(i);
        c.put(&.{ 0xc5, 0x85 | (~v & 15) << 3, 0xd4, 0x86 | v << 3 });
        c.put(std.mem.asBytes(&disp));
    }
    c.put(&.{ 0x48, 0x81, 0xc6, 0, 1, 0, 0, 0xff, 0xc9 });
    c.back(5, 0);
    c.put(&.{0xcc});
    var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
    defer for (&ms) |*m| m.deinit();
    const pages = 32;
    for (&ms) |*m| {
        m.code(0x10000, c.b[0..c.n]);
        for (0..pages) |i| for (m.mapPage(area + i * 4096, PTE_R), 0..) |*x, k| {
            x.* = @truncate(k *% 7 +% i *% 31);
        };
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RSI] = area;
        m.regs.gpr[state.RCX] = pages * 16;
    }
    const a = run(&ms[0], 20000);
    const b = runRef(&ms[1], 20000);
    try expectSame(&ms, a, b);
    try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
    // the last pass goes on to INT3 with no hand-back; a page takes a fill
    try t.expect(ms[0].cpu.priv.jit.handbacks <= 2);
    try t.expectEqual(@as(u64, 0), jc.ivFields(&ms[0].cpu.priv.jit, 0x10000) & jc.iv_no);
}

test "x64 jit fpmem: large binary64 products stay compiled" {
    // loop: mulpd xmm0, xmm1; dec ecx; jnz loop; int3 (1e300 * 1.0, and -1.5 * 2^1022)
    if (!jc.enabled) return;
    const code = [_]u8{ 0x66, 0x0f, 0x59, 0xc1, 0xff, 0xc9, 0x75, 0xf8, 0xcc };
    for ([_]u32{ 0x1fa0, 0x1fe0 }) |csr| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, &code);
            m.regs.rip = 0x10000;
            m.regs.mxcsr = csr;
            m.regs.gpr[state.RCX] = 100;
            m.regs.ymm[0] = .{ @bitCast(@as(f64, 1e300)), 0xffd8_0000_0000_0000, 0, 0 };
            m.regs.ymm[1] = .{ @bitCast(@as(f64, 1)), @bitCast(@as(f64, 1)), 0, 0 };
        }
        const a = run(&ms[0], 1000);
        const b = runRef(&ms[1], 1000);
        try expectSame(&ms, a, b);
        try t.expect(jc.simd_ok == false or ms[0].cpu.priv.jit.handbacks <= 2);
    }
}

test "x64 jit fpmem: a loop of long strides drops windows that keep crossing page ends" {
    // loop: add rax, [rsi+disp]... ; add rsi, stride; dec ecx; jnz loop; int3
    if (!jc.enabled) return;
    const S = struct { stride: u32, disps: []const u8, keep: bool };
    for ([_]S{
        .{ .stride = 312, .disps = &.{ 0, 56, 112, 120 }, .keep = false },
        .{ .stride = 24, .disps = &.{ 0, 8, 16 }, .keep = true },
    }) |l| {
        var c: Code = .{};
        for (l.disps) |disp| c.put(&.{ 0x48, 0x03, 0x46, disp });
        c.put(&.{ 0x48, 0x81, 0xc6 });
        c.put(std.mem.asBytes(&l.stride));
        c.put(&.{ 0xff, 0xc9 });
        c.back(5, 0);
        c.put(&.{0xcc});
        var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        const pages = 100;
        for (&ms) |*m| {
            m.code(0x10000, c.b[0..c.n]);
            for (0..pages) |i| for (m.mapPage(area + i * 4096, PTE_R), 0..) |*x, k| {
                x.* = @truncate(k *% 7 +% i *% 31);
            };
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RSI] = area;
            m.regs.gpr[state.RCX] = (pages - 1) * 4096 / l.stride;
        }
        const a = run(&ms[0], 200000);
        const b = runRef(&ms[1], 200000);
        try expectSame(&ms, a, b);
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        const st = &ms[0].cpu.priv.jit;
        try t.expectEqual(!l.keep, jc.ivFields(st, 0x10000) & jc.iv_no != 0);
        // (then each page takes a hand-back for its TLB miss)
        if (!l.keep) try t.expect(st.handbacks <= pages + jc.iv_miss_limit + 2);
    }
}

test "x64 jit fpmem: FMA with PE clear, exact cancellations, denormals and NaNs match the reference without hand-backs" {
    // loop: vfmadd231pd ymm0, ymm1, ymm2; vfnmadd213ss xmm3, xmm1, [rbx];
    // vfmaddsub132ps ymm4, ymm5, [rbx]; dec ecx; jnz loop; int3
    const code = [_]u8{
        0xc4, 0xe2, 0xf5, 0xb8, 0xc2,
        0xc4, 0xe2, 0x71, 0xad, 0x1b,
        0xc4, 0xe2, 0x55, 0x96, 0x23,
        0xff, 0xc9, 0x75, 0xed, 0xcc,
    };
    const f = struct {
        fn d(x: f64) u64 {
            return @bitCast(x);
        }
    }.d;
    const one = @as(u64, 0x3f80_0000_3f80_0000);
    const cases = [_]struct { c: u64, a: u64, b: u64, m: u64 }{
        .{ .c = f(1), .a = f(2), .b = f(3), .m = one }, // exact: PE stays clear
        .{ .c = f(-6), .a = f(2), .b = f(3), .m = one }, // +0 of a cancellation
        .{ .c = f(-0.0), .a = f(-0.0), .b = f(3), .m = 0x8000_0000_0000_0000 },
        .{ .c = f(1), .a = 1, .b = f(3), .m = 0x0000_0001_807f_ffff }, // denormals
        .{ .c = 0x7ff4_0000_0000_0001, .a = f(2), .b = 0x7ff8_0000_0000_0123, .m = 0xffc0_0005_7fa0_0001 },
        .{ .c = f(1), .a = 0x7ff0_0000_0000_0000, .b = f(0), .m = 0x7f80_0000_0000_0000 },
        // the exact sum lies below the denormals: zero with UE and PE
        .{ .c = 0x0010_0000_0000_0000, .a = 0xa000_0000_0000_0001, .b = 0x1fff_ffff_ffff_fffe, .m = one },
        .{ .c = f(0.1), .a = f(0.3), .b = f(0.7), .m = 0x3f99_999a_3e4c_cccd }, // sets PE
    };
    for ([_]bool{ false, true }) |compat| for ([_]u32{ 0x1f80, 0x1fa0, 0x1fbe, 0x9fc0, 0x3f80, 0x1f00 }) |csr| for (cases, 0..) |v, i| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, &code);
            @memset(@as([*]u64, @ptrCast(@alignCast(m.mapPage(0x20000, PTE_R).ptr)))[0..8], v.m);
            m.regs.rip = 0x10000;
            m.regs.mxcsr = csr;
            m.regs.gpr[state.RCX] = 20;
            m.regs.gpr[state.RBX] = 0x20000;
            m.regs.ymm[0] = .{ v.c, f(1.5), v.c, f(0.1) };
            m.regs.ymm[1] = .{ v.a, f(1.25), v.a, f(1) };
            m.regs.ymm[2] = .{ v.b, f(0.5), v.b, f(0) };
            m.regs.ymm[3] = @splat(one);
            m.regs.ymm[4] = @splat(v.m);
            m.regs.ymm[5] = @splat(one);
        }
        const a = run(&ms[0], 1000);
        const b = runRef(&ms[1], 1000);
        errdefer std.debug.print("fma case {} compat={} mxcsr={x}\n", .{ i, compat, csr });
        try expectSame(&ms, a, b);
        // (a TLB miss, and an FP level that does not hold)
        if (jc.enabled and jc.simd_ok and csr & 0x7f80 == 0x1f80) try t.expect(ms[0].cpu.priv.jit.handbacks <= 2);
    };
}

test "x64 jit fpmem: random stack frames match the reference across page ends and page changes" {
    // main: outer loop { inner loop { body; call f; body }; } int3
    // f: push rbp; mov rbp, rsp; body; leave; ret / ret imm16
    var prng = std.Random.DefaultPrng.init(kw_options.x64_fuzz_seed +% 0x7374);
    const r = prng.random();
    const Body = struct {
        /// Balanced pushes and pops, and accesses off RSP, RBP and RBX.
        fn put(c: *Code, rr: std.Random, compat: bool) void {
            var bytes: [8]u8 = undefined;
            var depth: usize = 0;
            for (0..rr.intRangeAtMost(usize, 1, 6)) |_| {
                const reg = rr.uintLessThan(u8, 2) * 2; // eax, edx
                const disp: u8 = @bitCast(rr.intRangeAtMost(i8, -8, 7) * 4);
                switch (rr.uintLessThan(u8, 11)) {
                    0, 1 => { // push r
                        const w = rr.uintLessThan(u8, 3) == 0;
                        if (w) c.put(&.{0x66});
                        c.put(&.{0x50 | reg});
                        bytes[depth] = if (w) 2 else 8;
                        depth += 1;
                    },
                    2, 3 => { // push imm8 / imm16 / imm32
                        const w = rr.uintLessThan(u8, 3) == 0;
                        if (w) c.put(&.{ 0x66, 0x68, rr.int(u8), rr.int(u8) }) else if (rr.boolean()) c.put(&.{ 0x6a, rr.int(u8) }) else c.put(&.{ 0x68, rr.int(u8), rr.int(u8), rr.int(u8), rr.int(u8) });
                        bytes[depth] = if (w) 2 else 8;
                        depth += 1;
                    },
                    4, 5 => if (depth != 0) { // pop r
                        depth -= 1;
                        if (bytes[depth] == 2) c.put(&.{0x66});
                        c.put(&.{0x58 | reg});
                    },
                    6 => c.put(&.{ 0x8b, 0x44 | reg << 3, 0x24, disp }), // mov r, [rsp+disp]
                    7 => c.put(&.{ 0x03, 0x45 | reg << 3, disp }), // add r, [rbp+disp]
                    8 => c.put(&.{ 0x89, 0x43 | reg << 3, disp }), // mov [rbx+disp], r
                    9 => c.put(&.{ 0xf3, 0x0f, 0x6f, 0x44, 0x24, disp }), // movdqu xmm0, [rsp+disp]
                    else => if (!compat) c.put(&.{ 0x64, 0x03, 0x04 | reg << 3, 0x25, 0x40, 0, 0, 0 }) else c.put(&.{ 0x01, 0xc2 }), // add r, fs:[0x40]; add edx, eax
                }
            }
            while (depth != 0) {
                depth -= 1;
                if (bytes[depth] == 2) c.put(&.{0x66});
                c.put(&.{0x58});
            }
        }
    };
    for (0..loops) |li| {
        const compat = r.boolean();
        const imm: u8 = if (r.boolean()) 0 else r.intRangeAtMost(u8, 1, 3) * 8;
        var c: Code = .{};
        c.put(&.{ 0xbe, 20, 0, 0, 0 }); // mov esi, 20
        const outer = c.n;
        c.put(&.{ 0xb9, r.intRangeAtMost(u8, 1, 30), 0, 0, 0 }); // mov ecx, n
        const inner = c.n;
        Body.put(&c, r, compat);
        for (0..imm / 8) |_| if (compat) c.put(&.{ 0x50, 0x50 }) else c.put(&.{0x50});
        c.put(&.{ 0xe8, 0, 0, 0, 0 });
        const call = c.n;
        Body.put(&c, r, compat);
        c.put(&.{ 0xff, 0xc9 });
        c.back(5, inner);
        c.put(&.{ 0xff, 0xce });
        c.back(5, outer);
        c.put(&.{0xcc});
        std.mem.writeInt(i32, c.b[call - 4 ..][0..4], @intCast(c.n - call), .little);
        c.put(&.{0x55});
        if (!compat) c.put(&.{0x48});
        c.put(&.{ 0x89, 0xe5 });
        Body.put(&c, r, compat);
        c.put(&.{0xc9});
        if (imm == 0) c.put(&.{0xc3}) else c.put(&.{ 0xc2, imm, 0 });

        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            for (0..4) |i| for (m.mapPage(area + i * 4096, PTE_R | PTE_W), 0..) |*x, k| {
                x.* = @truncate(k *% 7 +% i *% 31);
            };
            m.code(0x10000, c.b[0..c.n]);
        }
        const init_regs = ms[0].regs;
        for (0..4) |round| {
            const sp = area + 0x2000 + r.uintLessThan(u64, 24) * 4 + (if (r.uintLessThan(u8, 4) == 0) r.uintLessThan(u64, 4) else 0);
            const bx = area + 0x1000 + r.uintLessThan(u64, 16) * 4;
            for (&ms) |*m| {
                m.regs = init_regs;
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RSP] = sp;
                m.regs.gpr[state.RBP] = sp;
                m.regs.gpr[state.RBX] = bx;
                if (!compat) m.regs.fs_base = area + 0xfc0;
            }
            for (0..60) |_| {
                if (r.uintLessThan(u8, 3) == 0) {
                    const va = area + r.uintLessThan(u64, 4) * 4096;
                    const perms = ([_]u64{ 0, PTE_R, PTE_R | PTE_W })[r.uintLessThan(usize, 3)];
                    for (&ms) |*m| protect(m, va, perms);
                }
                const budget = r.intRangeAtMost(u64, 1, 4000);
                const a = run(&ms[0], budget);
                const b = runRef(&ms[1], budget);
                expectSame(&ms, a, b) catch |err| {
                    std.debug.print("stack loop {} round {} compat={} code={x} rsp={x}\n", .{ li, round, compat, c.b[0..c.n], sp });
                    return err;
                };
                if (a == kw.KW_EV_FAULT) {
                    const va = ms[1].cpu.ev.addr & ~@as(u64, 0xfff);
                    if (va < area or va >= area + 4 * 4096) break;
                    for (&ms) |*m| protect(m, va, PTE_R | PTE_W);
                } else if (a != kw.KW_EV_BUDGET) break;
            }
        }
        if (jc.enabled) try t.expectEqual(@as(u64, 0), ms[0].cpu.priv.jit.fails);
    }
}
