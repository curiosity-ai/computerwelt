// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa
//
// XSAVEC and XRSTOR from compiled code (ctrl.zig jitXstate) against the
// reference executor: every component mask, header and MXCSR, areas that
// cross a page, fault or hold decoded code, and the state the compiled code
// around them keeps in locals.
const std = @import("std");
const t = std.testing;
const kw = @import("kw_h");
const jc = @import("../../emu/jitcore.zig");
const state = @import("../state.zig");
const kwemu = @import("../../emu/kwemu.zig");
const xrun = @import("../run.zig");
const base = @import("tests.zig");
const Machine = base.Machine;

const PTE_R: u64 = 1 << 1;
const PTE_W: u64 = 1 << 2;
const PTE_X: u64 = 1 << 3;

fn run(m: *Machine, budget: u64) u32 {
    m.cpu.budget = budget;
    return xrun.run(m.cpu, &m.regs);
}

fn runRef(m: *Machine, budget: u64) u32 {
    m.cpu.budget = budget;
    return xrun.runRef(m.cpu, &m.regs);
}

const Pair = struct {
    ms: [2]Machine,

    fn init(compat: bool) !Pair {
        return .{ .ms = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) } };
    }

    fn deinit(p: *Pair) void {
        for (&p.ms) |*m| m.deinit();
    }

    fn compare(p: *Pair, budget: u64) !u32 {
        const a = run(&p.ms[0], budget);
        const b = runRef(&p.ms[1], budget);
        try base.expectEqMachines(&p.ms[0], &p.ms[1], a, b);
        if (jc.enabled) try t.expectEqual(@as(u64, 0), p.ms[0].cpu.priv.jit.fails);
        return a;
    }
};

fn randomState(r: std.Random, regs: *state.Regs, compat: bool) void {
    for (0..if (compat) 8 else 16) |i| {
        for (&regs.ymm[i]) |*q| q.* = r.int(u64);
    }
    for (&regs.st) |*x| {
        x.sig = r.int(u64) | (@as(u64, @intFromBool(r.boolean())) << 63);
        x.exp = switch (r.uintLessThan(u8, 4)) {
            0 => 0,
            1 => 0x7fff,
            else => r.int(u16),
        };
        if (r.uintLessThan(u8, 5) == 0) x.* = .{ .sig = 0, .exp = 0 };
    }
    regs.fpu_sw = r.int(u16) & 0x7f7f; // ES and B clear
    regs.fpu_tw = r.int(u16);
    regs.fpu_cw = 0x037f | (r.int(u16) & 0x0c00);
    regs.fpu_fop = r.int(u16) & 0x7ff;
    regs.fpu_rip = r.int(u32);
    regs.fpu_rdp = r.int(u32);
    regs.mxcsr = 0x1f80 | (r.int(u32) & 0xe07f);
}

/// A loop of six passes around XSAVEC [rdi] (RFBM from ESI) and XRSTOR
/// [rdi] (from ECX), with vector registers, MXCSR, x87 and flags live across
/// both. RBX: an MXCSR image.
fn loopCode(buf: *[128]u8, avx: bool) []const u8 {
    const body = [_][]const u8{
        &.{ 0x89, 0xf0 }, // mov eax, esi
        &.{ 0x31, 0xd2 }, // xor edx, edx
        &.{ 0x66, 0x0f, 0xfe, 0xca }, // paddd xmm1, xmm2
        &.{ 0xc5, 0xe5, 0xfe, 0xd9 }, // vpaddd ymm3, ymm3, ymm1
        &.{ 0xf3, 0x0f, 0x59, 0xe5 }, // mulss xmm4, xmm5
        &.{ 0x01, 0xea }, // add edx, ebp (RFBM's high half: not in XCR0)
        &.{ 0x0f, 0xc7, 0x27 }, // xsavec [rdi]
        &.{ 0x66, 0x0f, 0xfe, 0xcb }, // paddd xmm1, xmm3
        &.{ 0xc5, 0xf5, 0xfe, 0xd9 }, // vpaddd ymm3, ymm1, ymm1
        &.{ 0x0f, 0x57, 0xf6 }, // xorps xmm6, xmm6
        &.{ 0x0f, 0xae, 0x13 }, // ldmxcsr [rbx]
        &.{ 0xf3, 0x0f, 0x59, 0xfd }, // mulss xmm7, xmm5
        &.{ 0xdb, 0xe3 }, // fninit
        &.{ 0xd9, 0xe8 }, // fld1
        &.{ 0x89, 0xc8 }, // mov eax, ecx
        &.{ 0x39, 0xf3 }, // cmp ebx, esi
        &.{ 0x0f, 0xae, 0x2f }, // xrstor [rdi]
        &.{ 0xf3, 0x0f, 0x59, 0xe5 }, // mulss xmm4, xmm5
        &.{ 0x0f, 0x92, 0xc0 }, // setb al
        &.{ 0x66, 0x0f, 0xfe, 0xce }, // paddd xmm1, xmm6
        &.{ 0xff, 0xcd }, // dec ebp
    };
    buf[0..5].* = .{ 0xbd, 6, 0, 0, 0 }; // mov ebp, 6
    var n: usize = 5;
    for (body) |x| {
        if (!avx and x[0] == 0xc5) continue;
        @memcpy(buf[n..][0..x.len], x);
        n += x.len;
    }
    buf[n] = 0x75; // jnz loop
    buf[n + 1] = @bitCast(-@as(i8, @intCast(n + 2 - 5)));
    buf[n + 2] = 0xcc;
    return buf[0 .. n + 3];
}

test "x64 jit xstate: XSAVEC and XRSTOR match the reference for every mask and area" {
    var prng = std.Random.DefaultPrng.init(0x7873_7461);
    const r = prng.random();
    // Areas on one page, ending at its end, and crossing it at a header, a
    // register and a component boundary.
    const areas = [_]u64{ 0x20000, 0x20cc0, 0x20dc0, 0x20e00, 0x20f00, 0x20fc0, 0x20d00 };
    for ([_]bool{ false, true }) |compat| for ([_]u64{ 7, 3 }) |xcr0| {
        var p = try Pair.init(compat);
        defer p.deinit();
        for (&p.ms) |*m| {
            var buf: [128]u8 = undefined;
            m.code(0x10000, loopCode(&buf, xcr0 == 7));
            for ([_]u64{ 0x20000, 0x21000, 0x30000 }) |va| _ = m.mapPage(va, PTE_R | PTE_W);
        }
        const initial = p.ms[0].regs;
        for (0..8) |save| for (0..8) |restore| for (areas) |area| {
            var regs = initial;
            randomState(r, &regs, compat);
            regs.xcr0 = xcr0;
            regs.rip = 0x10000;
            regs.gpr[state.RDI] = area;
            regs.gpr[state.RSI] = save | (r.int(u32) & 0xf0);
            regs.gpr[state.RCX] = restore | (r.int(u32) & 0xf0);
            regs.gpr[state.RBX] = 0x30000;
            const csr = 0x1f80 | (r.int(u32) & 0xe07f);
            const fill = r.int(u8);
            for (&p.ms) |*m| {
                m.regs = regs;
                for ([_]u64{ 0x20000, 0x21000 }) |va| @memset(m.mapPage(va, PTE_R | PTE_W), fill);
                std.mem.writeInt(u32, m.mapPage(0x30000, PTE_R | PTE_W)[0..4], csr, .little);
            }
            const ev = p.compare(1000) catch |err| {
                std.debug.print("compat={} xcr0={} save={x} restore={x} area={x} mxcsr={x}\n", .{ compat, xcr0, save, restore, area, regs.mxcsr });
                return err;
            };
            try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), ev);
        };
    };
}

test "x64 jit xstate: XRSTOR headers, MXCSR and REX.W forms match the reference" {
    var prng = std.Random.DefaultPrng.init(0x7872_7374);
    const r = prng.random();
    const c63 = @as(u64, 1) << 63;
    // XSTATE_BV, XCOMP_BV, a reserved qword, MXCSR
    const headers = [_][4]u64{
        .{ 7, 0, 0, 0x1f80 },       .{ 0, 0, 0, 0x3f80 },             .{ 2, 0, 0, 0x1fa0 },         .{ 4, 0, 0, 0x5f80 },
        .{ 1, 0, 0, 0x1f80 },       .{ 5, c63 | 7, 0, 0x7f80 },       .{ 0, c63 | 7, 0, 0x1f81 },   .{ 7, c63 | 7, 0, 0x9fc0 },
        .{ 2, c63 | 2, 0, 0x1fbf }, .{ 4, c63 | 6, 0, 0xffff },       .{ 7, c63 | 3, 0, 0x1f80 },   .{ 8, 0, 0, 0x1f80 },
        .{ 7, c63 | 8, 0, 0x1f80 }, .{ 7, 1, 0, 0x1f80 },             .{ 7, 0, 1, 0x1f80 },         .{ 7, c63 | 7, 1, 0x1f80 },
        .{ 7, 0, 0, 0x1_1f80 },     .{ 5, c63 | 7, 0, ~@as(u32, 0) }, .{ 2, c63 | 7, 0, 0x1_0000 },
    };
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |wide| {
        if (compat and wide) continue;
        var p = try Pair.init(compat);
        defer p.deinit();
        for (&p.ms) |*m| {
            // xrstor [rdi]; xsavec [rsi]; int3
            m.code(0x10000, if (wide) &.{ 0x48, 0x0f, 0xae, 0x2f, 0x48, 0x0f, 0xc7, 0x26, 0xcc } else &.{ 0x0f, 0xae, 0x2f, 0x0f, 0xc7, 0x26, 0xcc });
            for ([_]u64{ 0x20000, 0x21000, 0x22000, 0x23000 }) |va| _ = m.mapPage(va, PTE_R | PTE_W);
        }
        const initial = p.ms[0].regs;
        for (headers) |h| for (0..8) |mask| for ([_]u64{ 0x20040, 0x20e80 }) |area| {
            var regs = initial;
            randomState(r, &regs, compat);
            regs.fpu_rip = r.int(u64);
            regs.fpu_rdp = r.int(u64);
            regs.rip = 0x10000;
            regs.gpr[state.RDI] = area;
            regs.gpr[state.RSI] = area + 0x2000;
            regs.gpr[state.RAX] = mask;
            var img: [832]u8 = undefined;
            r.bytes(&img);
            for (0..8) |i| if (r.boolean()) std.mem.writeInt(u16, img[40 + i * 16 ..][0..2], if (r.boolean()) 0 else 0x7fff, .little);
            std.mem.writeInt(u32, img[24..28], @truncate(h[3]), .little);
            @memset(img[512..576], 0);
            for (0..3) |i| std.mem.writeInt(u64, img[512 + i * 8 ..][0..8], h[i], .little);
            for (&p.ms) |*m| {
                m.regs = regs;
                const pages = [2][]u8{ m.mapPage(0x20000, PTE_R | PTE_W), m.mapPage(0x21000, PTE_R | PTE_W) };
                for (img, 0..) |b, i| {
                    const at: usize = @intCast(area - 0x20000 + i);
                    pages[at >> 12][at & 0xfff] = b;
                }
            }
            _ = p.compare(100) catch |err| {
                std.debug.print("compat={} wide={} header={any} mask={x} area={x}\n", .{ compat, wide, h, mask, area });
                return err;
            };
        };
    };
}

test "x64 jit xstate: faults change nothing and stores reach decoded code" {
    for ([_]bool{ false, true }) |compat| {
        // xsavec / xrstor [rdi], then xmm0 += xmm1 and out
        for ([_][3]u8{ .{ 0x0f, 0xc7, 0x27 }, .{ 0x0f, 0xae, 0x2f } }) |form| {
            var p = try Pair.init(compat);
            defer p.deinit();
            for (&p.ms) |*m| {
                m.code(0x10000, &.{ 0x66, 0x0f, 0xfe, 0xc1, 0x01, 0xdb, form[0], form[1], form[2], 0x66, 0x0f, 0xfe, 0xc1, 0xcc });
                _ = m.mapPage(0x20000, PTE_R | PTE_W);
                _ = m.mapPage(0x22000, PTE_R); // read-only, and nothing at 0x21000, 0x23000
                _ = m.mapPage(0x24000, PTE_R | PTE_W);
                _ = m.mapPage(0x25000, PTE_R);
            }
            const initial = p.ms[0].regs;
            for ([_]u64{ 0x20000, 0x20d00, 0x20dc0, 0x20e00, 0x22000, 0x22f00, 0x24e00, 0x20008, 0x7fff_f000 }) |area| for (0..8) |mask| {
                for (&p.ms) |*m| {
                    m.regs = initial;
                    m.regs.rip = 0x10000;
                    m.regs.gpr[state.RDI] = area;
                    m.regs.gpr[state.RAX] = mask;
                    m.regs.gpr[state.RBX] = 0x8000_0000;
                    m.regs.ymm[0] = .{ 1, 2, 3, 4 };
                    m.regs.ymm[1] = .{ 5, 6, 7, 8 };
                }
                _ = p.compare(100) catch |err| {
                    std.debug.print("compat={} form={x} area={x} mask={x}\n", .{ compat, form, area, mask });
                    return err;
                };
            };
        }
        // The area lies on the running code's page, and over the code.
        var p = try Pair.init(compat);
        defer p.deinit();
        for (&p.ms) |*m| {
            // mov eax, 7; xor edx, edx; xsavec [rdi]; dec ecx; jnz -13; int3
            m.code(0x10340, &.{ 0xb8, 7, 0, 0, 0, 0x31, 0xd2, 0x0f, 0xc7, 0x27, 0xff, 0xc9, 0x75, 0xf2, 0xcc });
            _ = m.mapPage(0x10000, PTE_R | PTE_W | PTE_X);
        }
        const start = p.ms[0].regs;
        for ([_]u64{ 0x10400, 0x10000 }) |area| {
            for (&p.ms) |*m| {
                m.regs = start;
                m.regs.rip = 0x10340;
                m.regs.gpr[state.RDI] = area;
                m.regs.gpr[state.RCX] = 40;
            }
            const ev = try p.compare(400);
            if (area == 0x10400) try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), ev);
        }
    }
}

test "x64 jit xstate: FS bases and limits match the reference" {
    for ([_]bool{ false, true }) |compat| {
        var p = try Pair.init(compat);
        defer p.deinit();
        for (&p.ms) |*m| {
            // xsavec fs:[rdi]; paddd xmm0, xmm1; xrstor fs:[rdi]; int3
            m.code(0x10000, &.{ 0x64, 0x0f, 0xc7, 0x27, 0x66, 0x0f, 0xfe, 0xc1, 0x64, 0x0f, 0xae, 0x2f, 0xcc });
            for ([_]u64{ 0x20000, 0x21000 }) |va| _ = m.mapPage(va, PTE_R | PTE_W);
        }
        const initial = p.ms[0].regs;
        for ([_]u32{ 0xffff_ffff, 0x0fff, 0x07ff, 0x033f, 0x0320, 0x023f, 0x0100 }) |limit| for ([_]u64{ 3, 7 }) |mask| for (0..3) |_| {
            for (&p.ms) |*m| {
                m.regs = initial;
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RAX] = mask;
                m.regs.fs_base = 0x20e00;
                m.regs.seg_limit[4] = limit;
                m.regs.seg_attr[4] = 0x00cf_f300;
                m.regs.ymm[0] = .{ 1, 2, 3, 4 };
                m.regs.ymm[1] = .{ 5, 6, 7, 8 };
            }
            const ev = p.compare(100) catch |err| {
                std.debug.print("compat={} limit={x} mask={x}\n", .{ compat, limit, mask });
                return err;
            };
            if (!compat) try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), ev);
        };
    }
}

test "x64 jit xstate: a warm loop runs without hand-backs" {
    // mov eax, 7; xor edx, edx; xsavec [rsp]; xrstor [rsp]; dec ebp; jnz; int3
    const code = [_]u8{ 0xb8, 7, 0, 0, 0, 0x31, 0xd2, 0x0f, 0xc7, 0x24, 0x24, 0x0f, 0xae, 0x2c, 0x24, 0xff, 0xcd, 0x75, 0xed, 0xcc };
    for ([_]bool{ false, true }) |compat| for ([_]u64{ 0x20000, 0x20e00 }) |area| {
        var p = try Pair.init(compat);
        defer p.deinit();
        for (&p.ms) |*m| {
            m.code(0x10000, &code);
            for ([_]u64{ 0x20000, 0x21000 }) |va| _ = m.mapPage(va, PTE_R | PTE_W);
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RSP] = area;
            m.regs.gpr[state.RBP] = 500;
        }
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), try p.compare(10000));
        // One miss per instruction and page at most, and the INT3.
        if (jc.enabled and jc.table_ok) try t.expect(p.ms[0].cpu.priv.jit.handbacks <= 5);
        if (kwemu.stats_on) try t.expect(p.ms[0].cpu.priv.stats.generic_ops <= 5);
    };
}
