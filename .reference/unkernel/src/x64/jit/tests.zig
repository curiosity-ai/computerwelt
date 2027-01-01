// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
const std = @import("std");
const t = std.testing;
const kw = @import("kw_h");
const kwemu = @import("../../emu/kwemu.zig");
const jc = @import("../../emu/jitcore.zig");
const state = @import("../state.zig");
const xrun = @import("../run.zig");
const tier = @import("../tier.zig");
const emit_mod = @import("emit.zig");
const mem_jit = emit_mod.mem;

const Cpu = kwemu.Cpu;
const Regs = xrun.Regs;

pub const Hook = struct {
    irq: ?*u32 = null,
    cpu: ?*Cpu = null,
    flush_every: u32 = 0,
    compiles: u32 = 0,
    flushes: u32 = 0,
};

pub var hook: Hook = .{};

pub fn compileHook() void {
    hook.compiles += 1;
    if (hook.irq) |p| p.* = 1;
    if (hook.cpu) |cpu| {
        if (hook.flush_every != 0 and hook.compiles % hook.flush_every == 0) {
            if (@atomicLoad(u32, &cpu.jit_busy, .seq_cst) == 1) {
                @atomicStore(u32, &cpu.flush_all, 1, .seq_cst);
                hook.flushes += 1;
            }
        }
    }
}

const pa_base: u64 = 0x8000_0000;
const PTE_V: u64 = 1 << 0;
const PTE_R: u64 = 1 << 1;
const PTE_W: u64 = 1 << 2;
const PTE_X: u64 = 1 << 3;
const PTE_U: u64 = 1 << 4;
const PTE_A: u64 = 1 << 6;
const PTE_D: u64 = 1 << 7;

pub const Machine = struct {
    gpa: std.mem.Allocator,
    mem: []align(4096) u8,
    next: u64 = 0,
    root: u64 = 0,
    cpu: *Cpu,
    cpu_size: usize = kwemu.cpu_size,
    regs: Regs = .{},

    pub fn init(gpa: std.mem.Allocator, is_compat: bool) !Machine {
        return initCpuSize(gpa, is_compat, kwemu.cpu_size);
    }

    pub fn initCpuSize(gpa: std.mem.Allocator, is_compat: bool, cpu_size: usize) !Machine {
        const mem = try gpa.alignedAlloc(u8, .fromByteUnits(4096), 2 << 20);
        @memset(mem, 0);
        const cpu_mem = try gpa.alignedAlloc(u8, .fromByteUnits(8), cpu_size);
        const cpu: *Cpu = @ptrCast(cpu_mem.ptr);
        xrun.cpuInit(cpu, cpu_size);
        var m: Machine = .{ .gpa = gpa, .mem = mem, .cpu = cpu, .cpu_size = cpu_size };
        if (is_compat) {
            m.regs.is_compat = 1;
            m.regs.cs = 0x23;
            m.regs.ss = 0x2b;
            _ = @import("../segment.zig").load(&m.regs, 0, 0x2b);
            _ = @import("../segment.zig").load(&m.regs, 3, 0x2b);
            _ = @import("../segment.zig").load(&m.regs, 1, 0x23);
        }
        cpu.phys_base = @intFromPtr(mem.ptr) -% pa_base;
        m.root = m.frame();
        kwemu.setPgd(cpu, m.root);
        return m;
    }

    pub fn deinit(m: *Machine) void {
        m.cpu.resetCache();
        m.gpa.free(m.mem);
        const p: [*]align(8) u8 = @ptrCast(m.cpu);
        const sl: []align(8) u8 = p[0..m.cpu_size];
        m.gpa.free(sl);
    }

    fn frame(m: *Machine) u64 {
        const pa = pa_base + m.next;
        m.next += 4096;
        return pa;
    }

    fn bytes(m: *Machine, pa: u64) []u8 {
        return m.mem[@intCast(pa - pa_base)..][0..4096];
    }

    fn tbl(m: *Machine, pa: u64) *[512]u64 {
        return @ptrCast(@alignCast(m.bytes(pa).ptr));
    }

    fn slot(m: *Machine, va: u64) *u64 {
        var t_pa = m.root;
        var level: u6 = 3;
        while (level > 0) : (level -= 1) {
            const e = &m.tbl(t_pa)[@intCast((va >> (12 + 9 * level)) & 511)];
            if (e.* & PTE_V == 0) {
                const f = m.frame();
                e.* = ((f >> 12) << 10) | PTE_V;
            }
            t_pa = (e.* >> 10) << 12;
        }
        return &m.tbl(t_pa)[@intCast((va >> 12) & 511)];
    }

    pub fn mapPage(m: *Machine, va: u64, perms: u64) []u8 {
        const s = m.slot(va);
        if (s.* & PTE_V == 0) {
            const pa = m.frame();
            s.* = ((pa >> 12) << 10) | PTE_V | PTE_U | PTE_A | PTE_D | perms;
            return m.bytes(pa);
        }
        s.* |= perms | PTE_U | PTE_A | PTE_D;
        return m.bytes((s.* >> 10) << 12);
    }

    pub fn code(m: *Machine, va: u64, bs: []const u8) void {
        var off: usize = 0;
        var cur = va;
        while (off < bs.len) {
            const page = m.mapPage(cur & ~@as(u64, 0xfff), PTE_R | PTE_X);
            const p_off: usize = @intCast(cur & 0xfff);
            const n = @min(4096 - p_off, bs.len - off);
            @memcpy(page[p_off..][0..n], bs[off..][0..n]);
            off += n;
            cur +%= n;
        }
        m.cpu.flushRange(va, va + bs.len + 4096);
    }

    fn mapData(m: *Machine, va: u64, npages: usize, perms: u64) void {
        for (0..npages) |i| {
            _ = m.mapPage(va + i * 4096, perms);
        }
    }

    fn setupStack(m: *Machine, sp_top: u64) void {
        m.mapData(sp_top - 8192, 2, PTE_R | PTE_W);
        m.regs.gpr[state.RSP] = sp_top - 256;
    }

    /// The machine with only the memory handed out so far, for tests that
    /// compare after very many short runs.
    fn used(m: *const Machine) Machine {
        var u = m.*;
        u.mem = m.mem[0..@intCast(m.next)];
        return u;
    }

    fn run(m: *Machine, budget: u64) u32 {
        m.cpu.budget = budget;
        return xrun.run(m.cpu, &m.regs);
    }

    fn runRef(m: *Machine, budget: u64) u32 {
        m.cpu.budget = budget;
        return xrun.runRef(m.cpu, &m.regs);
    }
};

pub fn expectEqMachines(a: *const Machine, b: *const Machine, ev_a: u32, ev_b: u32) !void {
    if (ev_a != ev_b or a.cpu.ev.access != b.cpu.ev.access or a.cpu.ev.addr != b.cpu.ev.addr or a.cpu.ev.insn != b.cpu.ev.insn or a.cpu.icount != b.cpu.icount) {
        std.debug.print("ev/icount mismatch: tier=({},{},{x},insn={x},ic={}) ref=({},{},{x},insn={x},ic={}) rip=({x},{x})\n", .{
            ev_a,       a.cpu.ev.access, a.cpu.ev.addr, a.cpu.ev.insn, a.cpu.icount,
            ev_b,       b.cpu.ev.access, b.cpu.ev.addr, b.cpu.ev.insn, b.cpu.icount,
            a.regs.rip, b.regs.rip,
        });
        return error.TestUnexpectedResult;
    }
    if (!std.mem.eql(u8, std.mem.asBytes(&a.regs), std.mem.asBytes(&b.regs))) {
        std.debug.print("regs mismatch at rip={x}: fl=({x},{x})\n", .{ a.regs.rip, a.regs.rflags, b.regs.rflags });
        for (0..16) |i| {
            if (a.regs.gpr[i] != b.regs.gpr[i]) {
                std.debug.print("  gpr[{}]: tier={x} ref={x}\n", .{ i, a.regs.gpr[i], b.regs.gpr[i] });
            }
        }
        for (0..16) |i| {
            if (!std.mem.eql(u64, &a.regs.ymm[i], &b.regs.ymm[i])) {
                std.debug.print("  ymm[{}]: tier={any} ref={any}\n", .{ i, a.regs.ymm[i], b.regs.ymm[i] });
            }
        }
        inline for (@typeInfo(state.Regs).@"struct".fields) |f| {
            const x = &@field(a.regs, f.name);
            const y = &@field(b.regs, f.name);
            if (!std.mem.eql(u8, std.mem.asBytes(x), std.mem.asBytes(y))) std.debug.print("  {s}: tier={any} ref={any}\n", .{ f.name, x.*, y.* });
        }
        return error.TestUnexpectedResult;
    }
    if (!std.mem.eql(u8, a.mem, b.mem)) {
        std.debug.print("mem mismatch at rip={x}\n", .{a.regs.rip});
        return error.TestUnexpectedResult;
    }
}

fn expectMoveComplete(ms: *[2]Machine) !void {
    const actual = ms[0].run(100);
    const reference = ms[1].runRef(100);
    try expectEqMachines(&ms[0], &ms[1], actual, reference);
    try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), actual);
}

test "x64 jit: new vector paths retain feature and reserved-field faults" {
    const invalid = [_][]const u8{
        &.{ 0xc5, 0xea, 0x7e, 7 }, // MOVQ with reserved vvvv
        &.{ 0xc5, 0xfe, 0x7e, 7 }, // MOVQ with L=1
        &.{ 0xc5, 0xe9, 0xd6, 7 }, // MOVQ store with reserved vvvv
        &.{ 0xc4, 0xe1, 0xfd, 0x6e, 7 }, // MOVD/Q with L=1
    };
    for ([_]bool{ false, true }) |compat| {
        for (invalid) |code| {
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                m.code(0x10000, code);
                moveTestRegs(&m.regs);
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RDI] = 0x20000;
            }
            const actual = ms[0].run(100);
            try expectEqMachines(&ms[0], &ms[1], actual, ms[1].runRef(100));
            try t.expectEqual(@as(u32, kw.KW_EV_ILLEGAL), actual);
            try t.expectEqual(@as(u64, 0), ms[0].cpu.icount);
        }
        for ([_]state.Feature{ .avx, .avx2 }) |feature| for ([_]u8{ 0x60, 0x61, 0x62, 0x68, 0x69, 0x6a, 0x6c, 0x6d }) |opcode| {
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                m.code(0x10000, &.{ 0xc5, 0xfd, opcode, 0xc1 });
                m.cpu.priv.x64.isa &= ~state.featureBit(feature);
                m.regs.rip = 0x10000;
                m.regs.ymm[0] = @splat(0x1122_3344_5566_7788);
                m.regs.ymm[1] = @splat(0x89ab_cdef_0123_4567);
            }
            const actual = ms[0].run(100);
            try expectEqMachines(&ms[0], &ms[1], actual, ms[1].runRef(100));
            try t.expectEqual(@as(u32, kw.KW_EV_ILLEGAL), actual);
            try t.expectEqual(@as(u64, 0), ms[0].cpu.icount);
        };
    }
}

test "x64 jit: generic profiling combines registers and retains opcode selectors" {
    const D = @import("../decode.zig");
    const key = @import("../opexec.zig").genericEncoding;
    const unpack: D.Insn = .{ .map = .of, .op = 0x61, .p_66 = true, .has_modrm = true, .modrm = 0xc8 };
    var another = unpack;
    another.modrm = 0xf8;
    try t.expectEqual(key(unpack), key(another));
    another.modrm = 0x38;
    try t.expect(key(unpack) != key(another));
    for ([_]D.Insn{
        .{ .map = .one, .op = 0xc0, .has_modrm = true, .modrm = 0xe8 },
        .{ .map = .of, .op = 0x71, .p_66 = true, .has_modrm = true, .modrm = 0xd0 },
        .{ .map = .of38, .op = 0xf3, .is_vex = true, .has_modrm = true, .modrm = 0xc8 },
        .{ .map = .one, .op = 0xd9, .has_modrm = true, .modrm = 0xe8 },
    }) |insn| {
        var other = insn;
        other.modrm ^= 0x10;
        try t.expect(key(insn) != key(other));
    }
}

test "x64 jit: MOVQ clears the right lanes without changing its source or MXCSR" {
    const O = @import("../ops.zig");
    const cases = [_]struct { code: []const u8, extended: bool = false }{
        .{ .code = &.{ 0xf3, 0x0f, 0x7e, 0xc1 } },
        .{ .code = &.{ 0xf3, 0x0f, 0x7e, 0xc0 } },
        .{ .code = &.{ 0x66, 0x0f, 0xd6, 0xc1 } },
        .{ .code = &.{ 0x66, 0x0f, 0xd6, 0xc0 } },
        .{ .code = &.{ 0xc5, 0xfa, 0x7e, 0xc1 } },
        .{ .code = &.{ 0xc5, 0xfa, 0x7e, 0xc0 } },
        .{ .code = &.{ 0xc5, 0xf9, 0xd6, 0xc1 } },
        .{ .code = &.{ 0xc5, 0xf9, 0xd6, 0xc0 } },
        .{ .code = &.{ 0xc4, 0xe1, 0xfa, 0x7e, 0xc1 } },
        .{ .code = &.{ 0xc4, 0xe1, 0xf9, 0xd6, 0xc1 } },
        .{ .code = &.{ 0xf3, 0x45, 0x0f, 0x7e, 0xfe }, .extended = true },
        .{ .code = &.{ 0x66, 0x45, 0x0f, 0xd6, 0xfe }, .extended = true },
        .{ .code = &.{ 0xc4, 0x41, 0x7a, 0x7e, 0xfe }, .extended = true },
        .{ .code = &.{ 0xc4, 0x41, 0x79, 0xd6, 0xfe }, .extended = true },
    };
    for ([_]bool{ false, true }) |compat| for (cases) |tc| {
        if (compat and tc.extended) continue;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, tc.code);
            m.code(0x10000 + tc.code.len, &.{0xcc});
        }
        const block = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
        const decoded = ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(block.op)];
        try t.expectEqual(O.H.vec_op, decoded.h);
        try t.expectEqual(@intFromEnum(O.VecKind.movq), decoded.sz & 0x3f);
        for (0..16) |sample| {
            for (&ms) |*m| {
                for (&m.regs.ymm, 0..) |*r, reg| {
                    for (r, 0..) |*lane, i| lane.* = 0xfedc_ba98_7654_3210 ^ (@as(u64, reg) *% 0x1234_5678_9abc_def1) ^ (@as(u64, sample) << @intCast(i * 9));
                }
                m.regs.rip = 0x10000;
                m.regs.rflags = 0xad7;
                m.regs.mxcsr = 0xa5a5;
                m.cpu.icount = 0;
            }
            try expectMoveComplete(&ms);
        }
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    };
}

test "x64 jit: MOVD and MOVQ memory operands keep exact width and fault state" {
    const cases = [_]struct { code: []const u8, bytes: u8, writing: bool = false, gpr_w: bool = false, rex: bool = false }{
        .{ .code = &.{ 0x66, 0x0f, 0x6e, 7 }, .bytes = 4 },
        .{ .code = &.{ 0x66, 0x48, 0x0f, 0x6e, 7 }, .bytes = 8, .rex = true },
        .{ .code = &.{ 0x66, 0x0f, 0x7e, 7 }, .bytes = 4, .writing = true },
        .{ .code = &.{ 0x66, 0x48, 0x0f, 0x7e, 7 }, .bytes = 8, .writing = true, .rex = true },
        .{ .code = &.{ 0xf3, 0x0f, 0x7e, 7 }, .bytes = 8 },
        .{ .code = &.{ 0x66, 0x0f, 0xd6, 7 }, .bytes = 8, .writing = true },
        .{ .code = &.{ 0xc5, 0xf9, 0x6e, 7 }, .bytes = 4 },
        .{ .code = &.{ 0xc4, 0xe1, 0xf9, 0x6e, 7 }, .bytes = 8, .gpr_w = true },
        .{ .code = &.{ 0xc5, 0xf9, 0x7e, 7 }, .bytes = 4, .writing = true },
        .{ .code = &.{ 0xc4, 0xe1, 0xf9, 0x7e, 7 }, .bytes = 8, .writing = true, .gpr_w = true },
        .{ .code = &.{ 0xc5, 0xfa, 0x7e, 7 }, .bytes = 8 },
        .{ .code = &.{ 0xc5, 0xf9, 0xd6, 7 }, .bytes = 8, .writing = true },
    };
    for ([_]bool{ false, true }) |compat| for (cases) |tc| {
        if (compat and tc.rex) continue;
        const bytes: u64 = if (compat and tc.gpr_w) 4 else tc.bytes;
        for (0..8) |fault| for ([_]bool{ false, true }) |stack| for ([_]bool{ false, true }) |warm| {
            var code: [16]u8 = undefined;
            @memcpy(code[0..3], &[_]u8{ 0x83, 0xc0, 1 });
            @memcpy(code[3..][0..tc.code.len], tc.code);
            var n = 3 + tc.code.len;
            if (stack) {
                code[n - 1] = 4;
                code[n] = 0x24;
                n += 1;
            }
            code[n] = 0xcc;
            n += 1;
            const target: u64 = switch (fault) {
                2, 3 => 0x21001 - bytes,
                4 => 0x21000 - bytes,
                5 => 0x20021,
                6 => 0x0000_8000_0002_0020,
                else => 0x20020,
            };
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                m.code(0x10000, code[0..n]);
                const base = target & ~@as(u64, 4095);
                @memset(m.mapPage(base, PTE_R | PTE_W), 0xa5);
                @memset(m.mapPage(base + 4096, PTE_R | PTE_W), 0x5a);
                if (warm) {
                    _ = try m.cpu.load(u64, base);
                    try m.cpu.store(u64, base, 0xa5a5_a5a5_a5a5_a5a5);
                }
                if (fault == 1) m.slot(base).* &= ~PTE_W;
                if (fault == 2 or fault == 4) m.slot(base + 4096).* = 0;
                if (fault == 3) m.slot(base + 4096).* &= ~PTE_W;
                if (fault != 6) m.cpu.flushRange(base, base + 8192);
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RAX] = 0x7fff_ffff;
                m.regs.gpr[if (stack) state.RSP else state.RDI] = if (compat) @as(u32, @truncate(target)) else target;
                m.regs.rflags = 0xad7 | (if (fault == 5) @as(u64, 1) << 18 else 0);
                m.regs.mxcsr = 0xa5a5;
                for (&m.regs.ymm, 0..) |*r, reg| r.* = .{ @as(u64, reg) ^ 0x0123_4567_89ab_cdef, 0xfedc_ba98_7654_3210, 0x1357_9bdf_0246_8ace, 0xff00_ff00_ff00_ff00 };
                if (fault == 7) m.regs.seg_limit[if (stack) @as(usize, 2) else 3] = 0x20020;
            }
            if (fault == 0) {
                const O = @import("../ops.zig");
                const block = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
                const decoded = ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(block.op) + 1];
                try t.expectEqual(if (tc.writing) O.H.store_v else O.H.load_v, decoded.h);
                try t.expectEqual(bytes, decoded.sz & 0x3f);
                try expectMoveComplete(&ms);
            } else try expectEqMachines(&ms[0], &ms[1], ms[0].run(100), ms[1].runRef(100));
            if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        };
    };
}

test "x64 jit: scalar vector code stores publish before the next instruction" {
    const cases = [_]struct { code: []const u8, rex: bool = false }{
        .{ .code = &.{ 0x66, 0x0f, 0x7e, 7 } },
        .{ .code = &.{ 0x66, 0x48, 0x0f, 0x7e, 7 }, .rex = true },
        .{ .code = &.{ 0x66, 0x0f, 0xd6, 7 } },
        .{ .code = &.{ 0xc5, 0xf9, 0x7e, 7 } },
        .{ .code = &.{ 0xc4, 0xe1, 0xf9, 0x7e, 7 } },
        .{ .code = &.{ 0xc5, 0xf9, 0xd6, 7 } },
    };
    for ([_]bool{ false, true }) |compat| for (cases) |tc| for ([_]bool{ false, true }) |cached| {
        if (compat and tc.rex) continue;
        const target: u64 = if (cached) 0x18000 else 0x10020;
        const target_code = [_]u8{ 0xb8, 0x11, 0x22, 0x33, 0x44, 0xcc, 0x90, 0x90, 0x90 };
        var code: [48]u8 = undefined;
        @memcpy(code[0..tc.code.len], tc.code);
        var n = tc.code.len;
        if (cached) {
            code[n] = 0xe9;
            const disp: u32 = @truncate(target -% (0x10000 + n + 5));
            for (0..4) |i| code[n + 1 + i] = @truncate(disp >> @intCast(i * 8));
            n += 5;
        } else {
            @memset(code[n..32], 0x90);
            @memcpy(code[32..][0..target_code.len], &target_code);
            n = 32 + target_code.len;
        }
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, code[0..n]);
            _ = m.mapPage(0x10000, PTE_R | PTE_W | PTE_X);
            if (cached) {
                m.code(target, &target_code);
                _ = m.mapPage(target, PTE_R | PTE_W | PTE_X);
            }
            moveTestRegs(&m.regs);
            m.regs.rip = target;
        }
        if (cached) {
            try expectMoveComplete(&ms);
            if (jc.enabled) try t.expect(jitStats(&ms[0]).compiles != 0);
        }
        for (&ms) |*m| {
            moveTestRegs(&m.regs);
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RDI] = target + 1;
            m.regs.ymm[0][0] = 0x9090_90cc_deca_fbad;
            m.regs.mxcsr = 0xa5a5;
            m.cpu.icount = 0;
        }
        try expectMoveComplete(&ms);
        try t.expectEqual(@as(u64, 0xdeca_fbad), ms[0].regs.gpr[state.RAX]);
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    };
}

test "x64 jit: scalar FP loop faults preserve the preceding iteration flags" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |double| for ([_]bool{ false, true }) |vex| {
        const pp: u8 = if (double) 3 else 2;
        const code = [_]u8{
            if (vex) 0xc5 else if (double) 0xf2 else 0xf3,
            if (vex) 0xf8 | pp else 0x0f,
            0x5e,
            0xc1,
            if (vex) 0xc5 else if (double) 0xf2 else 0xf3,
            if (vex) 0xf0 | pp else 0x0f,
            0x5c,
            0xca,
            0x83,
            0xc0,
            1,
            0xeb,
            0xf3,
        };
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, &code);
            m.regs.rip = 0x10000;
            m.regs.rflags = 0xad7;
            m.regs.mxcsr = 0x1d80; // Divide-by-zero is unmasked.
            const one: u64 = if (double) 0x3ff0_0000_0000_0000 else 0x3f80_0000;
            for (0..3) |i| m.regs.ymm[i][0] = one;
        }
        const actual = ms[0].run(64);
        const reference = ms[1].runRef(64);
        try expectEqMachines(&ms[0], &ms[1], actual, reference);
        try t.expectEqual(ms[1].cpu.ev.insn, ms[0].cpu.ev.insn);
        try t.expectEqual(@as(u32, kw.KW_EV_FPE), actual);
        try t.expectEqual(@as(u64, 4), ms[0].cpu.icount);
        try t.expectEqual(@as(u64, 0x10000), ms[0].regs.rip);
        try t.expectEqual(@as(u64, 1), ms[0].regs.gpr[state.RAX]);
        if (jc.enabled) try t.expect(jitStats(&ms[0]).entries != 0);
    };
}

test "x64 jit: cached AVX paths follow XCR0 across calls" {
    const cases = [_][]const u8{
        &.{ 0xc5, 0xf1, 0x61, 0xc2 }, // VPUNPCKLWD
        &.{ 0xc5, 0xf1, 0xf4, 0xc2 }, // VPMULUDQ
        &.{ 0xc5, 0xfd, 0xf5, 0xc2 }, // VPMADDWD
        &.{ 0xc5, 0xf1, 0xdc, 0xc2 }, // VPADDUSB
        &.{ 0xc5, 0xfd, 0xdd, 0xc2 }, // VPADDUSW
        &.{ 0xc5, 0xf1, 0xd8, 0xc2 }, // VPSUBUSB
        &.{ 0xc5, 0xfd, 0xd9, 0xc2 }, // VPSUBUSW
        &.{ 0xc5, 0xf1, 0xec, 0xc2 }, // VPADDSB
        &.{ 0xc5, 0xfd, 0xed, 0xc2 }, // VPADDSW
        &.{ 0xc5, 0xf1, 0xe8, 0xc2 }, // VPSUBSB
        &.{ 0xc5, 0xfd, 0xe9, 0xc2 }, // VPSUBSW
        &.{ 0xc5, 0xfa, 0x7e, 0xc1 }, // VMOVQ register
        &.{ 0xc5, 0xfa, 0x7e, 7 }, // VMOVQ load
        &.{ 0xc5, 0xf9, 0xd6, 7 }, // VMOVQ store
        &.{ 0xc5, 0xfb, 0x70, 0xc1, 0xe4 }, // VPSHUFLW
        &.{ 0xc4, 0xe3, 0x71, 0x0f, 0xc2, 7 }, // VPALIGNR
        &.{ 0xc5, 0xf0, 0x58, 0xc2 }, // VADDPS
        &.{ 0xc5, 0xf1, 0xef, 0xc2 }, // VPXOR
        &.{ 0xc5, 0xf4, 0x58, 0xc2 }, // VADDPS ymm
        &.{ 0xc4, 0xe2, 0x71, 0xdc, 0xc2 }, // VAESENC
        &.{ 0xc5, 0xfa, 0x6f, 7 }, // VMOVDQU load
        &.{ 0xc5, 0xfa, 0x7f, 7 }, // VMOVDQU store
        &.{ 0xc5, 0xfb, 0x10, 7 }, // VMOVSD load
    };
    for ([_]bool{ false, true }) |compat| for (cases) |code| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, code);
            m.code(0x10000 + code.len, &.{0xcc});
            @memset(m.mapPage(0x20000, PTE_R | PTE_W), 0xa5);
        }
        for ([_]u64{ 7, 3, 7, 5, 7, 1, 7, 2, 7, 4, 7, 0, 7, 6 }) |xcr0| {
            for (&ms) |*m| {
                moveTestRegs(&m.regs);
                m.regs.rip = 0x10000;
                m.regs.xcr0 = xcr0;
                m.regs.gpr[state.RDI] = if (xcr0 & 6 == 6) 0x20020 else 0x30000;
                m.regs.mxcsr = 0x1f80;
                for (&m.regs.ymm, 0..) |*r, reg| r.* = .{ 0x3f80_0000_3f80_0000 ^ @as(u64, reg), 0x4000_0000_4000_0000, 0x1357_9bdf_2468_ace0, 0xff00_ff00_ff00_ff00 };
                m.cpu.icount = 0;
            }
            if (xcr0 & 6 == 6) {
                try expectMoveComplete(&ms);
                if (jc.enabled) try t.expect(jitStats(&ms[0]).compiles != 0);
            } else {
                const actual = ms[0].run(100);
                const reference = ms[1].runRef(100);
                try expectEqMachines(&ms[0], &ms[1], actual, reference);
                try t.expectEqual(@as(u32, kw.KW_EV_ILLEGAL), reference);
                try t.expectEqual(ms[1].cpu.ev.insn, ms[0].cpu.ev.insn);
                try t.expectEqual(@as(u64, 0), ms[0].cpu.icount);
            }
            if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        }
    };
}

test "x64 jit: disabling AVX state preserves hardware CPUID and compiled integer VEX" {
    const O = @import("../ops.zig");
    const cases = [_]struct { code: []const u8, first: O.H, cpuid: bool = false }{
        .{ .code = &.{ 0xb8, 1, 0, 0, 0, 0x0f, 0xa2, 0xcc }, .first = .mov_ri, .cpuid = true },
        .{ .code = &.{ 0xc4, 0xe2, 0x70, 0xf2, 0xc2, 0xcc }, .first = .bit_r },
        .{ .code = &.{ 0xc4, 0xe3, 0x7b, 0xf0, 0xc1, 13, 0xcc }, .first = .bit_r },
        .{ .code = &.{ 0xc4, 0xe2, 0x69, 0xf7, 0xc1, 0xcc }, .first = .bit_r },
    };
    for ([_]bool{ false, true }) |compat| for (cases) |tc| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, tc.code);
            moveTestRegs(&m.regs);
            m.regs.rip = 0x10000;
            m.regs.xcr0 = 0;
        }
        try expectMoveComplete(&ms);
        const block = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
        try t.expectEqual(tc.first, ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(block.op)].h);
        if (tc.cpuid) try t.expect(ms[0].regs.gpr[state.RCX] & (1 << 28) != 0);
        if (jc.enabled) {
            try t.expect(jitStats(&ms[0]).compiles != 0);
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        }
    };
}

test "x64 jit: saturating packed add and subtract retain wrapping variants and every lane" {
    const O = @import("../ops.zig");
    const aliases = [_][3]u8{ .{ 0, 0, 1 }, .{ 0, 0, 0 }, .{ 1, 0, 1 }, .{ 3, 1, 2 }, .{ 15, 14, 13 } };
    const opcodes = [_]u8{ 0xd8, 0xd9, 0xdc, 0xdd, 0xe8, 0xe9, 0xec, 0xed, 0xf8, 0xf9, 0xfc, 0xfd };
    const patterns = [_]u64{
        0,                     0xffff_ffff_ffff_ffff, 0x0101_0101_0101_0101,
        0x7f7f_7f7f_7f7f_7f7f, 0x8080_8080_8080_8080, 0x7fff_7fff_7fff_7fff,
        0x8000_8000_8000_8000, 0x0001_0001_0001_0001, 0xfffe_fffe_fffe_fffe,
        0x0000_ffff_7fff_8000, 0x0123_4567_89ab_cdef,
    };
    var seed: u64 = 0x0182_7364_a5b6_c7d8;
    for ([_]bool{ false, true }) |compat| for (opcodes) |opcode| for (0..3) |form| {
        for (aliases) |alias| for ([_]bool{ false, true }) |w| {
            if (compat and (alias[0] >= 8 or alias[2] >= 8 or (form != 0 and alias[1] >= 8) or (form == 0 and w))) continue;
            const first = if (form == 0) alias[0] else alias[1];
            var code: [8]u8 = undefined;
            var n: usize = 0;
            if (form == 0) {
                code[n] = 0x66;
                n += 1;
                if (w or alias[0] >= 8 or alias[2] >= 8) {
                    code[n] = 0x40 | @as(u8, if (w) 8 else 0) | @as(u8, if (alias[0] >= 8) 4 else 0) | @as(u8, if (alias[2] >= 8) 1 else 0);
                    n += 1;
                }
                code[n] = 0x0f;
                n += 1;
            } else {
                code[n] = 0xc4;
                code[n + 1] = 0x41 | @as(u8, if (alias[0] < 8) 0x80 else 0) | @as(u8, if (alias[2] < 8) 0x20 else 0);
                code[n + 2] = (@as(u8, if (w) 1 else 0) << 7) | ((15 - first) << 3) | @as(u8, if (form == 2) 4 else 0) | 1;
                n += 3;
            }
            code[n] = opcode;
            code[n + 1] = 0xc0 | ((alias[0] & 7) << 3) | (alias[2] & 7);
            code[n + 2] = 0xcc;
            n += 3;
            const word = opcode & 1 != 0;
            const subtract = opcode & 4 == 0;
            const saturation: u8 = if (opcode >= 0xf0) 0 else if (opcode >= 0xe0) 2 else 1;
            const kind: O.VecKind = if (subtract) (if (word) .psubw else .psubb) else (if (word) .paddw else .paddb);
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| m.code(0x10000, code[0..n]);
            for (0..2) |_| for (patterns) |a| for (patterns) |b| {
                var input: [16][4]u64 = undefined;
                for (&input) |*r| for (r) |*lane| {
                    seed = seed *% 6364136223846793005 +% 1;
                    lane.* = seed;
                };
                input[first] = .{ a, ~a, a ^ 0x1234_5678_9abc_def0, ~a ^ 0xfedc_ba98_7654_3210 };
                input[alias[2]] = .{ b, ~b, b ^ 0xfedc_ba98_7654_3210, ~b ^ 0x1234_5678_9abc_def0 };
                for (&ms) |*m| {
                    moveTestRegs(&m.regs);
                    m.regs.ymm = input;
                    m.regs.rip = 0x10000;
                    m.regs.mxcsr = 0xa5a5;
                    m.cpu.icount = 0;
                }
                const block = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
                const op = ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(block.op)];
                try t.expectEqual(O.H.vec_op, op.h);
                try t.expectEqual(@intFromEnum(kind), op.sz & 0x3f);
                try t.expectEqual(saturation, op.aux);
                try expectMoveComplete(&ms);
                // An independent widened-integer oracle checks every active
                // lane, including cases where both source registers alias.
                const bits: u6 = if (word) 16 else 8;
                const mask: u64 = if (word) 0xffff else 0xff;
                const sign: i32 = if (word) 32768 else 128;
                for (0..(if (form == 2) @as(usize, 256) else 128) / bits) |lane| {
                    const q = lane * bits / 64;
                    const shift: u6 = @intCast(lane * bits % 64);
                    var x: i32 = @intCast((input[first][q] >> shift) & mask);
                    var y: i32 = @intCast((input[alias[2]][q] >> shift) & mask);
                    if (saturation == 2) {
                        if (x >= sign) x -= sign * 2;
                        if (y >= sign) y -= sign * 2;
                    }
                    const z = if (subtract) x - y else x + y;
                    const result: i32 = switch (saturation) {
                        1 => std.math.clamp(z, 0, @as(i32, @intCast(mask))),
                        2 => std.math.clamp(z, -sign, sign - 1),
                        else => z,
                    };
                    const expected = @as(u32, @bitCast(result)) & @as(u32, @intCast(mask));
                    try t.expectEqual(expected, @as(u32, @intCast((ms[0].regs.ymm[alias[0]][q] >> shift) & mask)));
                }
            };
            if (jc.enabled) {
                try t.expect(jitStats(&ms[0]).compiles != 0);
                try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
            }
        };
    };
}

test "x64 jit: widening packed multiplies preserve aliases, overflow and upper lanes" {
    const O = @import("../ops.zig");
    const aliases = [_][3]u8{ .{ 0, 0, 1 }, .{ 0, 0, 0 }, .{ 1, 0, 1 }, .{ 3, 1, 2 }, .{ 15, 14, 13 } };
    const patterns = [_]u64{
        0,                     0xffff_ffff_ffff_ffff, 0x8000_8000_8000_8000,
        0x7fff_7fff_7fff_7fff, 0x0001_ffff_8000_0000, 0xffff_ffff_0000_0000,
        0x0000_0000_ffff_ffff, 0x8000_0000_7fff_ffff, 0x0123_4567_89ab_cdef,
    };
    var seed: u64 = 0x8294_1367_ace0_fdb5;
    for ([_]bool{ false, true }) |compat| for (0..2) |kind| for (0..3) |form| {
        for (aliases) |alias| for ([_]bool{ false, true }) |w| {
            if (compat and (alias[0] >= 8 or alias[2] >= 8 or (form != 0 and alias[1] >= 8) or (form == 0 and w))) continue;
            const first = if (form == 0) alias[0] else alias[1];
            var code: [8]u8 = undefined;
            var n: usize = 0;
            if (form == 0) {
                code[n] = 0x66;
                n += 1;
                if (w or alias[0] >= 8 or alias[2] >= 8) {
                    code[n] = 0x40 | @as(u8, if (w) 8 else 0) | @as(u8, if (alias[0] >= 8) 4 else 0) | @as(u8, if (alias[2] >= 8) 1 else 0);
                    n += 1;
                }
                code[n] = 0x0f;
                n += 1;
            } else {
                code[n] = 0xc4;
                code[n + 1] = 0x41 | @as(u8, if (alias[0] < 8) 0x80 else 0) | @as(u8, if (alias[2] < 8) 0x20 else 0);
                code[n + 2] = (@as(u8, if (w) 1 else 0) << 7) | ((15 - first) << 3) | @as(u8, if (form == 2) 4 else 0) | 1;
                n += 3;
            }
            code[n] = 0xf4 + @as(u8, @intCast(kind));
            code[n + 1] = 0xc0 | ((alias[0] & 7) << 3) | (alias[2] & 7);
            code[n + 2] = 0xcc;
            n += 3;
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| m.code(0x10000, code[0..n]);
            for (0..2) |_| for (patterns) |a| for (patterns) |b| {
                var input: [16][4]u64 = undefined;
                for (&input) |*r| for (r) |*lane| {
                    seed = seed *% 6364136223846793005 +% 1;
                    lane.* = seed;
                };
                input[first] = .{ a, ~a, a ^ 0x1234_5678_9abc_def0, ~a ^ 0xfedc_ba98_7654_3210 };
                input[alias[2]] = .{ b, ~b, b ^ 0xfedc_ba98_7654_3210, ~b ^ 0x1234_5678_9abc_def0 };
                for (&ms) |*m| {
                    moveTestRegs(&m.regs);
                    m.regs.ymm = input;
                    m.regs.rip = 0x10000;
                    m.regs.mxcsr = 0xa5a5;
                    m.cpu.icount = 0;
                }
                const block = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
                const op = ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(block.op)];
                try t.expectEqual(O.H.vec_op, op.h);
                try t.expectEqual(@intFromEnum(O.VecKind.pmul_wide), op.sz & 0x3f);
                try t.expectEqual(@as(u8, @intCast(kind)), op.aux);
                try expectMoveComplete(&ms);
                if (kind == 1 and a == patterns[2] and b == patterns[2])
                    try t.expectEqual(@as(u64, 0x8000_0000_8000_0000), ms[0].regs.ymm[alias[0]][0]);
                if (kind == 0 and a == patterns[1] and b == patterns[1])
                    try t.expectEqual(@as(u64, 0xffff_fffe_0000_0001), ms[0].regs.ymm[alias[0]][0]);
            };
            if (jc.enabled) try t.expect(jitStats(&ms[0]).compiles != 0);
        };
    };
}

test "x64 jit: widening multiply feature faults and reference-only encodings" {
    const O = @import("../ops.zig");
    const cases = [_]struct { code: []const u8, feature: ?state.Feature = null, event: u32 = kw.KW_EV_ILLEGAL }{
        .{ .code = &.{ 0x0f, 0xf4, 0xc1 }, .event = kw.KW_EV_BREAKPOINT },
        .{ .code = &.{ 0x0f, 0xf5, 0xc1 }, .event = kw.KW_EV_BREAKPOINT },
        .{ .code = &.{ 0x66, 0x0f, 0xf4, 7 }, .event = kw.KW_EV_FAULT },
        .{ .code = &.{ 0xc5, 0xf9, 0xf5, 7 }, .event = kw.KW_EV_FAULT },
        .{ .code = &.{ 0xc5, 0xf9, 0xf4, 0xc1 }, .feature = .avx },
        .{ .code = &.{ 0xc5, 0xf9, 0xf5, 7 }, .feature = .avx },
        .{ .code = &.{ 0xc5, 0xfd, 0xf4, 0xc1 }, .feature = .avx2 },
        .{ .code = &.{ 0xc5, 0xfd, 0xf5, 7 }, .feature = .avx2 },
        .{ .code = &.{ 0xf0, 0x66, 0x0f, 0xf4, 0xc1 } },
    };
    for ([_]bool{ false, true }) |compat| for (cases) |tc| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, tc.code);
            m.code(0x10000 + tc.code.len, &.{0xcc});
            if (tc.feature) |feature| _ = xrun.setIsa(m.cpu, state.implemented & ~state.featureBit(feature));
            moveTestRegs(&m.regs);
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RDI] = 0x30000;
        }
        const block = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
        // Supported memory forms compile as vec_m (jit/vec.zig), MMX PMULUDQ
        // and PMADDWD as mmx ops (jit/mmx.zig).
        const want: O.H = if (tc.event == kw.KW_EV_FAULT) .vec_m else if (tc.code[0] == 0x0f) .mmx else .generic;
        try t.expectEqual(want, ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(block.op)].h);
        const actual = ms[0].run(100);
        try expectEqMachines(&ms[0], &ms[1], actual, ms[1].runRef(100));
        try t.expectEqual(ms[1].cpu.ev.insn, ms[0].cpu.ev.insn);
        try t.expectEqual(tc.event, actual);
        if (tc.event != kw.KW_EV_BREAKPOINT) try t.expectEqual(@as(u64, 0), ms[0].cpu.icount);
    };
}

test "x64 jit: saturating arithmetic retains MMX and memory fallbacks and fault priority" {
    const O = @import("../ops.zig");
    const cases = [_]struct { vex: bool = false, ymm: bool = false, memory: bool = false, mmx: bool = false, locked: bool = false, missing: ?state.Feature = null }{
        .{ .mmx = true },
        .{ .memory = true },
        .{ .vex = true, .memory = true },
        .{ .vex = true, .ymm = true, .memory = true },
        .{ .vex = true, .missing = .avx },
        .{ .vex = true, .memory = true, .missing = .avx },
        .{ .vex = true, .ymm = true, .missing = .avx2 },
        .{ .vex = true, .ymm = true, .memory = true, .missing = .avx2 },
        .{ .locked = true },
        .{ .memory = true, .locked = true },
        .{ .vex = true, .locked = true },
        .{ .vex = true, .ymm = true, .memory = true, .locked = true },
    };
    for ([_]bool{ false, true }) |compat| for ([_]u8{ 0xd8, 0xd9, 0xdc, 0xdd, 0xe8, 0xe9, 0xec, 0xed }) |opcode| for (cases) |tc| {
        var code: [6]u8 = undefined;
        var n: usize = 0;
        if (tc.locked) {
            code[n] = 0xf0;
            n += 1;
        }
        if (tc.vex) {
            code[n] = 0xc5;
            code[n + 1] = if (tc.ymm) 0xfd else 0xf9;
            n += 2;
        } else {
            if (!tc.mmx) {
                code[n] = 0x66;
                n += 1;
            }
            code[n] = 0x0f;
            n += 1;
        }
        code[n] = opcode;
        code[n + 1] = if (tc.memory) 7 else 0xc1;
        code[n + 2] = 0xcc;
        n += 3;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, code[0..n]);
            if (tc.missing) |feature| _ = xrun.setIsa(m.cpu, state.implemented & ~state.featureBit(feature));
            moveTestRegs(&m.regs);
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RDI] = 0x30000;
        }
        const block = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
        // LOCK before VEX is rejected while decoding the prefixes; legacy
        // LOCK reaches the common encoding check in the generic executor.
        // Supported memory forms compile as vec_m (jit/vec.zig).
        const handler: O.H = if (tc.locked and tc.vex) .trap_ill else if (tc.mmx) .mmx else if (tc.memory and !tc.locked and tc.missing == null) .vec_m else .generic;
        try t.expectEqual(handler, ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(block.op)].h);
        const actual = ms[0].run(100);
        try expectEqMachines(&ms[0], &ms[1], actual, ms[1].runRef(100));
        try t.expectEqual(ms[1].cpu.ev.insn, ms[0].cpu.ev.insn);
        const event: u32 = if (tc.locked or tc.missing != null) kw.KW_EV_ILLEGAL else if (tc.memory) kw.KW_EV_FAULT else kw.KW_EV_BREAKPOINT;
        try t.expectEqual(event, actual);
        try t.expectEqual(@as(u64, if (tc.mmx) 2 else 0), ms[0].cpu.icount);
    };
}

test "x64 jit: cached failed VEX decodes retain fresh reference metadata" {
    const O = @import("../ops.zig");
    const cases = [_]struct { code: []const u8, only64: bool = false }{
        .{ .code = &.{ 0xf0, 0xc5, 0xf9, 0xd9, 0xc1 } },
        .{ .code = &.{ 0x66, 0xc5, 0xf9, 0xd9, 0xc1 } },
        .{ .code = &.{ 0xf2, 0xc5, 0xf9, 0xd9, 0xc1 } },
        .{ .code = &.{ 0xf3, 0xc5, 0xf9, 0xd9, 0xc1 } },
        .{ .code = &.{ 0x48, 0xc5, 0xf9, 0xd9, 0xc1 }, .only64 = true },
        .{ .code = &.{ 0xf0, 0xc4, 0xe1, 0xf9, 0xd9, 0xc1 } },
        .{ .code = &.{ 0xc4, 0xe0, 0xf9, 0xd9, 0xc1 } },
        .{ .code = &.{ 0xc4, 0xe4, 0xf9, 0xd9, 0xc1 } },
    };
    for ([_]bool{ false, true }) |compat| for (cases) |tc| {
        if (compat and tc.only64) continue;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| m.code(0x10000, tc.code);
        for (0..3) |_| {
            for (&ms) |*m| {
                moveTestRegs(&m.regs);
                m.regs.rip = 0x10000;
                m.cpu.icount = 0;
            }
            const actual = ms[0].run(100);
            try expectEqMachines(&ms[0], &ms[1], actual, ms[1].runRef(100));
            try t.expectEqual(@as(u32, kw.KW_EV_ILLEGAL), actual);
            try t.expectEqual(@as(u64, 0), ms[0].cpu.ev.insn);
            try t.expectEqual(@as(u64, 0), ms[0].cpu.icount);
            const block = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
            try t.expectEqual(O.H.trap_ill, ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(block.op)].h);
        }
    };
}

test "x64 jit: invalid packed integer prefixes raise UD before operand faults" {
    for ([_]bool{ false, true }) |compat| for ([_]u8{ 0xf4, 0xf5, 0xd8, 0xd9, 0xdc, 0xdd, 0xe8, 0xe9, 0xec, 0xed }) |opcode| for ([_]u8{ 0, 2, 3 }) |pp| for ([_]bool{ false, true }) |memory| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        const code = [_]u8{ 0xc5, 0xf8 | pp, opcode, if (memory) 7 else 0xc1, 0xcc };
        for (&ms) |*m| {
            m.code(0x10000, &code);
            moveTestRegs(&m.regs);
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RDI] = 0x30000;
        }
        const actual = ms[0].run(100);
        try expectEqMachines(&ms[0], &ms[1], actual, ms[1].runRef(100));
        try t.expectEqual(ms[1].cpu.ev.insn, ms[0].cpu.ev.insn);
        try t.expectEqual(@as(u32, kw.KW_EV_ILLEGAL), actual);
        try t.expectEqual(@as(u64, 0), ms[0].cpu.icount);
        try t.expectEqual(@as(u64, 0x10000), ms[0].regs.rip);
    };
}

test "x64 jit: word shuffles and byte align cover every immediate and lane boundary" {
    const O = @import("../ops.zig");
    const aliases = [_][3]u8{ .{ 0, 0, 1 }, .{ 0, 0, 0 }, .{ 1, 0, 1 }, .{ 3, 1, 2 }, .{ 15, 14, 13 } };
    for ([_]bool{ false, true }) |compat| for (0..3) |kind| for (0..3) |form| {
        for (aliases) |alias| for ([_]bool{ false, true }) |w| {
            if (compat and (alias[0] >= 8 or (kind == 2 and form != 0 and alias[1] >= 8) or alias[2] >= 8 or (form == 0 and w))) continue;
            var code: [4096]u8 = @splat(0x90);
            for (0..256) |imm| {
                var n = imm * 16;
                if (form == 0) {
                    code[n] = if (kind == 2) 0x66 else if (kind == 0) 0xf2 else 0xf3;
                    n += 1;
                    if (w or alias[0] >= 8 or alias[2] >= 8) {
                        code[n] = 0x40 | @as(u8, if (w) 8 else 0) | @as(u8, if (alias[0] >= 8) 4 else 0) | @as(u8, if (alias[2] >= 8) 1 else 0);
                        n += 1;
                    }
                    code[n] = 0x0f;
                    n += 1;
                    if (kind == 2) {
                        code[n] = 0x3a;
                        n += 1;
                    }
                } else {
                    code[n] = 0xc4;
                    code[n + 1] = @as(u8, if (kind == 2) 0x43 else 0x41) | @as(u8, if (alias[0] < 8) 0x80 else 0) | @as(u8, if (alias[2] < 8) 0x20 else 0);
                    const first = if (kind == 2) alias[1] else 0;
                    code[n + 2] = (@as(u8, if (w) 1 else 0) << 7) | ((15 - first) << 3) | @as(u8, if (form == 2) 4 else 0) | @as(u8, if (kind == 2) 1 else if (kind == 0) 3 else 2);
                    n += 3;
                }
                code[n] = if (kind == 2) 0x0f else 0x70;
                code[n + 1] = 0xc0 | ((alias[0] & 7) << 3) | (alias[2] & 7);
                code[n + 2] = @intCast(imm);
                code[n + 3] = 0xcc;
            }
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| m.code(0x10000, &code);
            var seed: u64 = 0x3141_5926_5358_9793;
            for (0..2) |_| for (0..256) |imm| {
                const pc = 0x10000 + imm * 16;
                var input: [16][4]u64 = undefined;
                for (&input) |*r| for (r) |*lane| {
                    seed = seed *% 6364136223846793005 +% 1;
                    lane.* = seed;
                };
                for (&ms) |*m| {
                    moveTestRegs(&m.regs);
                    m.regs.ymm = input;
                    m.regs.rip = pc;
                    m.regs.mxcsr = 0xa5a5;
                    m.cpu.icount = 0;
                }
                const block = try ms[0].cpu.lookupIn(tier.Blocks, pc | (@as(u64, @intFromBool(compat)) << 63));
                const decoded = ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(block.op)];
                try t.expectEqual(O.H.vec_op, decoded.h);
                try t.expectEqual(@intFromEnum(if (kind == 2) O.VecKind.palignr else O.VecKind.pshufw), decoded.sz & 0x3f);
                try expectMoveComplete(&ms);
            };
            if (jc.enabled) {
                try t.expect(jitStats(&ms[0]).compiles != 0);
                try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
            }
        };
    };
}

test "x64 jit: packed shuffle and align feature faults precede operand access" {
    const cases = [_]struct { code: []const u8, feature: state.Feature }{
        .{ .code = &.{ 0x66, 0x0f, 0x3a, 0x0f, 0xc1, 0 }, .feature = .ssse3 },
        .{ .code = &.{ 0x66, 0x0f, 0x3a, 0x0f, 7, 255 }, .feature = .ssse3 },
        .{ .code = &.{ 0xc4, 0xe3, 0x7d, 0x0f, 0xc1, 0 }, .feature = .avx2 },
        .{ .code = &.{ 0xc4, 0xe3, 0x7d, 0x0f, 7, 255 }, .feature = .avx2 },
        .{ .code = &.{ 0xc5, 0xff, 0x70, 0xc1, 0 }, .feature = .avx2 },
        .{ .code = &.{ 0xc5, 0xfe, 0x70, 7, 255 }, .feature = .avx2 },
        .{ .code = &.{ 0xc5, 0xfb, 0x70, 7, 255 }, .feature = .avx },
    };
    for ([_]bool{ false, true }) |compat| for (cases) |tc| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, tc.code);
            m.code(0x10000 + tc.code.len, &.{0xcc});
            m.cpu.priv.x64.isa &= ~state.featureBit(tc.feature);
            moveTestRegs(&m.regs);
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RDI] = 0x30000;
            m.regs.mxcsr = 0xa5a5;
        }
        const actual = ms[0].run(100);
        const reference = ms[1].runRef(100);
        try expectEqMachines(&ms[0], &ms[1], actual, reference);
        if (reference != kw.KW_EV_ILLEGAL) std.debug.print("missing feature fault: compat={} feature={s} code={any} event={}\n", .{ compat, @tagName(tc.feature), tc.code, reference });
        try t.expectEqual(@as(u32, kw.KW_EV_ILLEGAL), reference);
        try t.expectEqual(@as(u64, 0), ms[1].cpu.icount);
    };
}

test "x64 jit: unpack keeps 128-bit lane boundaries and aliased sources" {
    const O = @import("../ops.zig");
    const aliases = [_][3]u8{ .{ 0, 0, 1 }, .{ 1, 0, 1 }, .{ 0, 0, 0 }, .{ 3, 1, 2 }, .{ 15, 14, 13 } };
    for ([_]bool{ false, true }) |compat| for ([_]u8{ 0x60, 0x61, 0x62, 0x68, 0x69, 0x6a, 0x6c, 0x6d }) |opcode| {
        for (0..3) |form| for (aliases) |alias| for ([_]bool{ false, true }) |w| {
            if (compat and (alias[0] >= 8 or (form != 0 and alias[1] >= 8) or alias[2] >= 8 or (form == 0 and w))) continue;
            const dst = alias[0];
            const first = if (form == 0) dst else alias[1];
            const second = alias[2];
            var code: [8]u8 = undefined;
            var n: usize = 0;
            if (form == 0) {
                code[n] = 0x66;
                n += 1;
                if (w or dst >= 8 or second >= 8) {
                    code[n] = 0x40 | @as(u8, if (w) 8 else 0) | @as(u8, if (dst >= 8) 4 else 0) | @as(u8, if (second >= 8) 1 else 0);
                    n += 1;
                }
                code[n] = 0x0f;
                n += 1;
            } else {
                code[n] = 0xc4;
                code[n + 1] = 0x41 | @as(u8, if (dst < 8) 0x80 else 0) | @as(u8, if (second < 8) 0x20 else 0);
                code[n + 2] = (@as(u8, if (w) 1 else 0) << 7) | ((15 - first) << 3) | @as(u8, if (form == 2) 4 else 0) | 1;
                n += 3;
            }
            code[n] = opcode;
            code[n + 1] = 0xc0 | ((dst & 7) << 3) | (second & 7);
            code[n + 2] = 0xcc;
            n += 3;
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| m.code(0x10000, code[0..n]);
            const block = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
            const decoded = ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(block.op)];
            try t.expectEqual(O.H.vec_op, decoded.h);
            try t.expectEqual(@intFromEnum(O.VecKind.unpack), decoded.sz & 0x3f);
            var seed: u64 = 0x3141_5926_5358_9793;
            for (0..16) |_| {
                var input: [16][4]u64 = undefined;
                for (&input) |*r| for (r) |*lane| {
                    seed = seed *% 6364136223846793005 +% 1;
                    lane.* = seed;
                };
                for (&ms) |*m| {
                    m.regs.ymm = input;
                    m.regs.rip = 0x10000;
                    m.regs.rflags = 0xad7;
                    m.regs.mxcsr = 0xa5a5;
                    m.cpu.icount = 0;
                }
                try expectMoveComplete(&ms);
            }
            if (jc.enabled) {
                try t.expect(jitStats(&ms[0]).compiles != 0);
                try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
            }
        };
    };
}

test "x64 jit: immediate code stores retire before current and cached instructions" {
    for ([_]bool{ false, true }) |compat| for ([_]u8{ 8, 16, 32, 64 }) |width| {
        if (compat and width == 64) continue;
        for ([_]bool{ false, true }) |cached| {
            const target: u64 = if (cached) 0x18000 else 0x10020;
            const immediate_at = target + @as(u64, if (compat) 1 else 2);
            var target_code: [12]u8 = undefined;
            var tn: usize = 0;
            if (!compat) {
                target_code[tn] = 0x48;
                tn += 1;
            }
            target_code[tn] = 0xb8;
            tn += 1;
            const initial: u64 = 0x1122_3344_5566_7788;
            for (0..@as(usize, if (compat) 4 else 8)) |i| {
                target_code[tn] = @truncate(initial >> @intCast(i * 8));
                tn += 1;
            }
            target_code[tn] = 0xcc;
            tn += 1;
            var code: [48]u8 = undefined;
            var n: usize = 0;
            if (width == 16) {
                code[n] = 0x66;
                n += 1;
            }
            if (width == 64) {
                code[n] = 0x48;
                n += 1;
            }
            code[n] = if (width == 8) 0xc6 else 0xc7;
            code[n + 1] = 7;
            n += 2;
            const bytes: usize = if (width == 64) 4 else width >> 3;
            for (0..bytes) |i| code[n + i] = @truncate(@as(u32, 0x8000_ff81) >> @intCast(i * 8));
            n += bytes;
            if (cached) {
                code[n] = 0xe9;
                const disp: u32 = @truncate(target -% (0x10000 + n + 5));
                for (0..4) |i| code[n + 1 + i] = @truncate(disp >> @intCast(i * 8));
                n += 5;
            } else {
                @memset(code[n..32], 0x90);
                @memcpy(code[32..][0..tn], target_code[0..tn]);
                n = 32 + tn;
            }
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                m.code(0x10000, code[0..n]);
                _ = m.mapPage(0x10000, PTE_R | PTE_W | PTE_X);
                if (cached) {
                    m.code(target, target_code[0..tn]);
                    _ = m.mapPage(target, PTE_R | PTE_W | PTE_X);
                }
                moveTestRegs(&m.regs);
                m.regs.rip = target;
            }
            if (cached) {
                try expectMoveComplete(&ms);
                if (jc.enabled) try t.expect(jitStats(&ms[0]).compiles != 0);
            }
            for (&ms) |*m| {
                moveTestRegs(&m.regs);
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RDI] = immediate_at;
                m.cpu.icount = 0;
            }
            try expectMoveComplete(&ms);
            if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        }
    };
}

test "x64 jit: MOV faults preserve flags, retirement and every destination byte" {
    for ([_]bool{ false, true }) |compat| for ([_]u8{ 8, 16, 32, 64 }) |width| {
        if (compat and width == 64) continue;
        for (0..3) |form| for (0..12) |fault| for ([_]bool{ false, true }) |stack| for ([_]bool{ false, true }) |warm| {
            var code: [20]u8 = undefined;
            @memcpy(code[0..3], &[_]u8{ 0x83, 0xc0, 1 }); // a preceding lazy ADD
            var n: usize = 3;
            if (width == 16) {
                code[n] = 0x66;
                n += 1;
            }
            if (width == 64) {
                code[n] = 0x48;
                n += 1;
            }
            code[n] = if (form == 0) (if (width == 8) @as(u8, 0xc6) else 0xc7) else @as(u8, if (width == 8) 0x88 else 0x89) | @as(u8, if (form == 2) 2 else 0);
            n += 1;
            const reg: u8 = if (form != 0 and width == 8) 4 else 0; // AH
            code[n] = (reg << 3) | @as(u8, if (stack) 4 else 7);
            n += 1;
            if (stack) {
                code[n] = 0x24;
                n += 1;
            }
            if (form == 0) {
                const bytes: usize = if (width == 64) 4 else width >> 3;
                for (0..bytes) |i| code[n + i] = @truncate(@as(u32, 0x8000_ff80) >> @intCast(i * 8));
                n += bytes;
            }
            code[n] = 0xcc;
            n += 1;
            const target: u64 = switch (fault) {
                3, 4 => 0x20fff,
                8 => 0x0000_8000_0002_0020,
                9 => 0x0000_7fff_ffff_fffc,
                10 => 0x20021,
                else => 0x20020,
            };
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                m.code(0x10000, code[0..n]);
                const base = target & ~@as(u64, 4095);
                @memset(m.mapPage(base, PTE_R | PTE_W), 0xa5);
                @memset(m.mapPage(base + 4096, PTE_R | PTE_W), 0x5a);
                if (warm) {
                    _ = try m.cpu.load(u64, base);
                    try m.cpu.store(u64, base, 0xa5a5_a5a5_a5a5_a5a5);
                }
                switch (fault) {
                    1 => m.slot(base).* &= ~PTE_W,
                    2 => m.slot(base).* = 0,
                    3 => m.slot(base + 4096).* = 0,
                    4 => m.slot(base + 4096).* &= ~PTE_W,
                    5 => m.slot(base).* &= ~PTE_A,
                    6 => m.slot(base).* &= ~PTE_D,
                    7 => m.slot(base).* &= ~PTE_R,
                    else => {},
                }
                // Permissions and A/D changes require the MMU's normal flush.
                // Keep the A64-filled high translation warm for fault 8.
                if (fault != 8) m.cpu.flushRange(base, base + 8192);
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RAX] = 0x7fff_ffff;
                m.regs.gpr[if (stack) state.RSP else state.RDI] = if (compat) @as(u32, @truncate(target)) else target;
                m.regs.rflags = 0xad7 | (if (fault == 10) @as(u64, 1) << 18 else 0);
                if (fault == 11) {
                    m.regs.seg_limit[if (stack) @as(usize, 2) else 3] = 0x20020;
                }
            }
            const actual = ms[0].run(100);
            const reference = ms[1].runRef(100);
            try expectEqMachines(&ms[0], &ms[1], actual, reference);
            if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        };
    };
}

fn moveTestRegs(r: *Regs) void {
    const edges = [_]u64{ 0, 1, 0x7f, 0x80, 0xff, 0x8000, 0xffff, 0x8000_0000, 0xffff_ffff, 0x0123_4567_89ab_cdef };
    const high = [_]u64{ 0x81, 0x7f, 0xff, 1 };
    for (&r.gpr, 0..) |*value, i| value.* = 0xface_0000_0000_0000 | (@as(u64, i) << 32) | (edges[i % edges.len] ^ (if (i < 4) high[i] << 8 else 0));
    r.rflags = 0xad7;
}

test "x64 jit: immediate stores reconstruct relative, indexed and segmented addresses" {
    const O = @import("../ops.zig");
    for ([_]bool{ false, true }) |compat| for ([_]u8{ 8, 16, 32, 64 }) |width| {
        if (compat and width == 64) continue;
        for (0..7) |mode| {
            if (compat and (mode == 4 or mode == 6)) continue;
            for ([_]u32{ 0, 0x80, 0x8000_0000, 0xffff_ffff }) |value| {
                const pc: u64 = if (mode == 6) 0x1_0001_0000 else 0x10000;
                const target: u64 = 0x20020;
                var code: [20]u8 = undefined;
                var n: usize = 0;
                if (mode == 3) {
                    code[n] = 0x64;
                    n += 1;
                }
                if (mode == 4 or mode == 6) {
                    code[n] = 0x67;
                    n += 1;
                }
                if (width == 16) {
                    code[n] = 0x66;
                    n += 1;
                }
                if (width == 64) {
                    code[n] = 0x48;
                    n += 1;
                }
                code[n] = if (width == 8) 0xc6 else 0xc7;
                n += 1;
                var disp_at: ?usize = null;
                switch (mode) {
                    1 => {
                        code[n] = 0x84;
                        code[n + 1] = 0x8f;
                        n += 2;
                        disp_at = n;
                        n += 4;
                    },
                    2, 6 => {
                        code[n] = 5;
                        n += 1;
                        disp_at = n;
                        n += 4;
                    },
                    3 => {
                        code[n] = 0x87;
                        n += 1;
                        disp_at = n;
                        n += 4;
                    },
                    5 => {
                        code[n] = 4;
                        code[n + 1] = 0x24;
                        n += 2;
                    },
                    else => {
                        code[n] = 7;
                        n += 1;
                    },
                }
                const bytes: usize = if (width == 64) 4 else width >> 3;
                for (0..bytes) |i| code[n + i] = @truncate(value >> @intCast(i * 8));
                n += bytes;
                if (disp_at) |at| {
                    const displacement: u32 = if (mode == 1) 0x14 else if (mode == 3) 0xffff_ffe0 else @truncate(if (compat) target else target -% (pc + n));
                    for (0..4) |i| code[at + i] = @truncate(displacement >> @intCast(i * 8));
                }
                code[n] = 0xcc;
                n += 1;
                var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
                defer for (&ms) |*m| m.deinit();
                for (&ms) |*m| {
                    m.code(pc, code[0..n]);
                    @memset(m.mapPage(0x20000, PTE_R | PTE_W), 0xa5);
                    moveTestRegs(&m.regs);
                    m.regs.rip = pc;
                    m.regs.gpr[state.RDI] = switch (mode) {
                        1 => 0x20000,
                        3 => 0x40,
                        4 => 0x1234_0000_0002_0020,
                        else => target,
                    };
                    m.regs.gpr[state.RCX] = 3;
                    m.regs.gpr[state.RSP] = target;
                    if (compat and mode == 3) _ = @import("../segment.zig").load(&m.regs, 4, 0x2b);
                    m.regs.fs_base = if (mode == 3) 0x20000 else 0;
                }
                const block = try ms[0].cpu.lookupIn(tier.Blocks, pc | (@as(u64, @intFromBool(compat)) << 63));
                // A compatibility-mode FS override compiles with the full
                // descriptor check (mem.segmentCheck).
                try t.expectEqual(O.H.store_i, ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(block.op)].h);
                try expectMoveComplete(&ms);
                if (jc.enabled) {
                    try t.expect(jitStats(&ms[0]).compiles != 0);
                    try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
                }
            }
        }
    };
}

test "x64 jit: MOV retains partial registers and all byte aliases" {
    const O = @import("../ops.zig");
    for ([_]bool{ false, true }) |compat| for ([_]u8{ 8, 16, 32, 64 }) |width| {
        if (compat and width == 64) continue;
        for ([_]bool{ false, true }) |rex| {
            if (compat and rex) continue;
            const nreg: u8 = if (rex) 16 else 8;
            for (0..nreg) |reg| for (0..nreg) |rm| for ([_]bool{ false, true }) |direction| {
                var code: [8]u8 = undefined;
                var n: usize = 0;
                if (width == 16) {
                    code[n] = 0x66;
                    n += 1;
                }
                if (!compat and (rex or width == 64)) {
                    code[n] = 0x40 | @as(u8, if (width == 64) 8 else 0) | (@as(u8, @intCast(reg >> 3)) << 2) | @as(u8, @intCast(rm >> 3));
                    n += 1;
                }
                code[n] = @as(u8, if (width == 8) 0x88 else 0x89) | @as(u8, if (direction) 2 else 0);
                code[n + 1] = 0xc0 | (@as(u8, @intCast(reg & 7)) << 3) | @as(u8, @intCast(rm & 7));
                code[n + 2] = 0xcc;
                n += 3;
                var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
                defer for (&ms) |*m| m.deinit();
                for (&ms) |*m| {
                    m.code(0x10000, code[0..n]);
                    moveTestRegs(&m.regs);
                    m.regs.rip = 0x10000;
                }
                const block = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
                try t.expectEqual(O.H.mov_rr, ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(block.op)].h);
                try expectMoveComplete(&ms);
                if (jc.enabled) {
                    try t.expect(jitStats(&ms[0]).compiles != 0);
                    try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
                }
            };
        }
    };
}

test "x64 jit: MOV immediates preserve aliases and sign extend only qword forms" {
    const O = @import("../ops.zig");
    for ([_]bool{ false, true }) |compat| for ([_]u8{ 8, 16, 32, 64 }) |width| {
        if (compat and width == 64) continue;
        for ([_]bool{ false, true }) |rex| {
            if (compat and rex) continue;
            const nreg: u8 = if (rex) 16 else 8;
            for (0..nreg) |reg| for ([_]bool{ false, true }) |group| for ([_]u64{ 0, 0x80, 0x8000_0000, 0xffff_ffff_ffff_ffff }) |value| {
                var code: [16]u8 = undefined;
                var n: usize = 0;
                if (width == 16) {
                    code[n] = 0x66;
                    n += 1;
                }
                if (!compat and (rex or width == 64)) {
                    code[n] = 0x40 | @as(u8, if (width == 64) 8 else 0) | @as(u8, @intCast(reg >> 3));
                    n += 1;
                }
                if (group) {
                    code[n] = if (width == 8) 0xc6 else 0xc7;
                    code[n + 1] = 0xc0 | @as(u8, @intCast(reg & 7));
                    n += 2;
                } else {
                    code[n] = @as(u8, if (width == 8) 0xb0 else 0xb8) | @as(u8, @intCast(reg & 7));
                    n += 1;
                }
                const bytes: usize = if (group and width == 64) 4 else width >> 3;
                for (0..bytes) |i| code[n + i] = @truncate(value >> @intCast(i * 8));
                n += bytes;
                code[n] = 0xcc;
                n += 1;
                var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
                defer for (&ms) |*m| m.deinit();
                for (&ms) |*m| {
                    m.code(0x10000, code[0..n]);
                    moveTestRegs(&m.regs);
                    m.regs.rip = 0x10000;
                }
                const block = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
                try t.expectEqual(O.H.mov_ri, ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(block.op)].h);
                try expectMoveComplete(&ms);
                if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
            };
        }
    };
}

test "x64 jit: MOV memory widths retain aliases, flags and surrounding bytes" {
    const O = @import("../ops.zig");
    for ([_]bool{ false, true }) |compat| for ([_]u8{ 8, 16, 32, 64 }) |width| {
        if (compat and width == 64) continue;
        for ([_]bool{ false, true }) |rex| {
            if (compat and rex) continue;
            const nreg: u8 = if (rex) 16 else 8;
            for (0..nreg) |reg| for ([_]bool{ false, true }) |store| {
                var code: [8]u8 = undefined;
                var n: usize = 0;
                if (width == 16) {
                    code[n] = 0x66;
                    n += 1;
                }
                if (!compat and (rex or width == 64)) {
                    code[n] = 0x40 | @as(u8, if (width == 64) 8 else 0) | (@as(u8, @intCast(reg >> 3)) << 2);
                    n += 1;
                }
                code[n] = @as(u8, if (width == 8) 0x88 else 0x89) | @as(u8, if (store) 0 else 2);
                code[n + 1] = (@as(u8, @intCast(reg & 7)) << 3) | 7;
                code[n + 2] = 0xcc;
                n += 3;
                var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
                defer for (&ms) |*m| m.deinit();
                for (&ms) |*m| {
                    m.code(0x10000, code[0..n]);
                    const page = m.mapPage(0x20000, PTE_R | PTE_W);
                    @memset(page, 0xa5);
                    std.mem.writeInt(u64, page[32..40], 0xfedc_8000_89ab_80ff, .little);
                    moveTestRegs(&m.regs);
                    m.regs.rip = 0x10000;
                    m.regs.gpr[state.RDI] = 0x20020;
                }
                const block = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
                try t.expectEqual(if (store) O.H.store_r else O.H.load_u, ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(block.op)].h);
                try expectMoveComplete(&ms);
                if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
            };
        }
    };
}

fn jitStats(m: *Machine) if (jc.enabled) *jc.State else void {
    if (jc.enabled) return &m.cpu.priv.jit;
}

test "x64 jit: shared MMU hits cannot bypass x86 canonical address checks" {
    if (!jc.enabled) return error.SkipZigTest;
    const cases = [_][]const u8{
        &.{ 0x48, 0x8b, 0x07 }, // scalar load
        &.{ 0x48, 0x89, 0x07 }, // scalar store
        &.{ 0x48, 0x03, 0x07 }, // memory ALU
        &.{ 0xff, 0x27 }, // memory JMP
        &.{ 0xff, 0x17 }, // memory CALL
        &.{ 0x0f, 0x10, 0x07 }, // vector load
        &.{ 0x0f, 0x11, 0x07 }, // vector store
        &.{0x50}, // push
        &.{0x58}, // pop
        &.{0xc3}, // return
    };
    for (cases) |code| for ([_]bool{ false, true }) |stack| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            const high: u64 = 0x0000_8000_0000_0000;
            _ = m.mapPage(high, PTE_R | PTE_W);
            // Direct MMU access models an A64 task filling this CPU's TLB.
            // This address is valid for that MMU but noncanonical for x86.
            try m.cpu.store(u64, high, 0x18000);
            _ = try m.cpu.load(u64, high);
            m.code(0x18000, &.{0xcc});
            m.code(0x10000, code);
            m.regs.rip = 0x10000;
            m.regs.rflags = 0xad7;
            m.regs.gpr[state.RAX] = 0xabcdef;
            m.regs.gpr[state.RDI] = high;
            m.regs.gpr[state.RSP] = high + @as(u64, if (code[0] == 0x50) 8 else 0);
            // The SS form must retain #SS priority and fault metadata.
            if (stack and code.len == 3) m.code(0x10000, &.{ code[0], code[1], 0x04, 0x24 });
        }
        const a = ms[0].run(100);
        const b = ms[1].runRef(100);
        try expectEqMachines(&ms[0], &ms[1], a, b);
        try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    };
}

test "x64 jit audit: scalar and widening memory operands stop at their architectural width" {
    const cases = [_]struct { bytes: []const u8, width: u64 }{
        .{ .bytes = &.{ 0xf3, 0x0f, 0x51, 0x07 }, .width = 4 },
        .{ .bytes = &.{ 0xf2, 0x0f, 0x51, 0x07 }, .width = 8 },
        .{ .bytes = &.{ 0xf2, 0x0f, 0x12, 0x07 }, .width = 8 },
        .{ .bytes = &.{ 0xc5, 0xfb, 0x12, 0x07 }, .width = 8 },
        .{ .bytes = &.{ 0xf3, 0x0f, 0x58, 0x07 }, .width = 4 },
        .{ .bytes = &.{ 0xf2, 0x0f, 0x58, 0x07 }, .width = 8 },
        .{ .bytes = &.{ 0xf3, 0x0f, 0xc2, 0x07, 0 }, .width = 4 },
        .{ .bytes = &.{ 0xf2, 0x0f, 0xc2, 0x07, 0 }, .width = 8 },
        .{ .bytes = &.{ 0x0f, 0x5a, 0x07 }, .width = 8 },
        .{ .bytes = &.{ 0xf3, 0x0f, 0xe6, 0x07 }, .width = 8 },
        .{ .bytes = &.{ 0x66, 0x0f, 0x3a, 0x0a, 0x07, 0 }, .width = 4 },
        .{ .bytes = &.{ 0x66, 0x0f, 0x3a, 0x0b, 0x07, 0 }, .width = 8 },
        .{ .bytes = &.{ 0xc4, 0xe2, 0x79, 0x99, 0x07 }, .width = 4 },
        .{ .bytes = &.{ 0xc4, 0xe2, 0xf9, 0x99, 0x07 }, .width = 8 },
    };
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |reference| for (cases) |case| {
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        m.code(0x10000, case.bytes);
        m.code(0x10000 + case.bytes.len, &.{ 0xcd, 0x80 });
        const page = m.mapPage(0x20000, PTE_R | PTE_W);
        @memset(page[4080..], 0x3f);
        m.regs.gpr[state.RDI] = 0x21000 - case.width;
        m.regs.rip = 0x10000;
        const ev = if (reference) m.runRef(100) else m.run(100);
        if (ev != kw.KW_EV_SYSCALL) std.debug.print("scalar width failure: {any}, compat={}, reference={}, ev={}\n", .{ case.bytes, compat, reference, ev });
        try t.expectEqual(@as(u32, kw.KW_EV_SYSCALL), ev);
        try t.expectEqual(@as(u64, 2), m.cpu.icount);
    };
}

test "x64 jit audit: invalid LOCK and VTEST forms fault before side effects" {
    const cases = [_][]const u8{
        &.{ 0xf0, 0x01, 0xc0 }, // LOCK ADD eax,eax
        &.{ 0xf0, 0x90 }, // LOCK NOP
        &.{ 0xf0, 0x0f, 0xa2 }, // LOCK CPUID
        &.{ 0xf0, 0x88, 0x07 }, // LOCK MOV m8,al
        &.{ 0xf0, 0x89, 0x07 }, // LOCK MOV m32,eax
        &.{ 0xf0, 0x8b, 0x07 }, // LOCK MOV eax,m32
        &.{ 0xf0, 0xc6, 0x07, 0 }, // LOCK MOV m8,imm8
        &.{ 0xf0, 0xc7, 0x07, 0, 0, 0, 0 }, // LOCK MOV m32,imm32
        &.{ 0xf0, 0x66, 0xc7, 0x07, 1, 0 }, // LOCK MOV m16,imm16
        &.{ 0xc4, 0xe2, 0xf9, 0x0e, 0xc9 }, // VTESTPS W=1
        &.{ 0xc4, 0xe2, 0x71, 0x0e, 0xc9 }, // reserved vvvv
        &.{ 0xc5, 0xf9, 0x77 }, // VZEROUPPER pp=66
        &.{ 0xc5, 0xfc, 0xae, 0x17 }, // VLDMXCSR L=1
        &.{ 0xc5, 0xf9, 0xae, 0x17 }, // VLDMXCSR pp=66
        &.{ 0xc5, 0xf8, 0xae, 0x07 }, // no VEX FXSAVE
    };
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |reference| for (cases) |bytes| {
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        m.code(0x10000, bytes);
        m.code(0x10000 + bytes.len, &.{ 0xcd, 0x80 });
        m.regs.rip = 0x10000;
        m.regs.gpr[0] = 0x12345678;
        m.regs.ymm[1] = .{ 1, 2, 3, 4 };
        const before = m.regs;
        try t.expectEqual(@as(u32, kw.KW_EV_ILLEGAL), if (reference) m.runRef(100) else m.run(100));
        try t.expectEqual(@as(u64, 0), m.cpu.icount);
        try t.expectEqualDeep(before, m.regs);
    };
}

test "x64 jit audit: gather commits progress and normalizes mask before page fault" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        // vpgatherdd ymm0,[rdi+ymm1*4],ymm2
        m.code(0x10000, &.{ 0xc4, 0xe2, 0x6d, 0x90, 0x04, 0x8f, 0xcd, 0x80 });
        const data = m.mapPage(0x20000, PTE_R | PTE_W);
        std.mem.writeInt(u32, data[4092..][0..4], 0x12345678, .little);
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RDI] = 0x20ffc;
        m.regs.ymm[0] = .{ 0xaaaaaaaaaaaaaaaa, 0xbbbbbbbbbbbbbbbb, 0xcccccccccccccccc, 0xdddddddddddddddd };
        m.regs.ymm[1] = .{ 0x0000000100000000, 0, 0, 0 };
        m.regs.ymm[2] = .{ 0x8000000180000001, 0x7fffffff00000001, 0, 0 };
        try t.expectEqual(@as(u32, kw.KW_EV_FAULT), if (reference) m.runRef(100) else m.run(100));
        try t.expectEqual(@as(u64, 0x21000), m.cpu.ev.addr);
        try t.expectEqual(@as(u64, 0x10000), m.regs.rip);
        try t.expectEqual(@as(u64, 0), m.cpu.icount);
        try t.expectEqual(@as(u64, 0xaaaaaaaa12345678), m.regs.ymm[0][0]);
        try t.expectEqual(@as(u64, 0xffffffff00000000), m.regs.ymm[2][0]);
        try t.expectEqual(@as(u64, 0), m.regs.ymm[2][1]);
    };
}

test "x64 jit audit: PALIGNR reads both complete source vectors" {
    for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, false);
        defer m.deinit();
        m.regs.ymm[0] = .{ 0xffffffffffffffff, 0, 0, 0 };
        m.regs.ymm[1] = .{ 0, 0x8000000000000000, 0, 0 };
        m.code(0x10000, &.{ 0x66, 0x0f, 0x3a, 0x0f, 0xc1, 7, 0xcd, 0x80 });
        m.regs.rip = 0x10000;
        try t.expectEqual(@as(u32, kw.KW_EV_SYSCALL), if (reference) m.runRef(100) else m.run(100));
        try t.expectEqual(@as(u64, 0xffffffffffffff80), m.regs.ymm[0][1]);
    }
}

test "x64 jit audit: unmasked SSE exceptions preserve destination and flags" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |reference| for ([_]u32{ 0, 4 }) |sticky| {
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        m.code(0x10000, &.{ 0xf3, 0x0f, 0x5e, 0xc1, 0xcd, 0x80 }); // divss xmm0,xmm1
        m.regs.rip = 0x10000;
        m.regs.mxcsr = (0x1f80 & ~@as(u32, 1 << 9)) | sticky;
        m.regs.ymm[0] = .{ 0xaaaaaaaa3f800000, 2, 3, 4 };
        const before = m.regs;
        try t.expectEqual(@as(u32, kw.KW_EV_FPE), if (reference) m.runRef(100) else m.run(100));
        try t.expectEqualDeep(before.ymm, m.regs.ymm);
        try t.expectEqual(before.rflags, m.regs.rflags);
        try t.expectEqual(before.rip, m.regs.rip);
        try t.expectEqual(before.mxcsr | 4, m.regs.mxcsr);
        try t.expectEqual(@as(u64, 0), m.cpu.icount);
    };
}

test "x64 jit: scalar FP guards preserve MXCSR, exceptions and register merges" {
    const pairs32 = [_][2]u64{
        .{ 0x3f800000, 0x40490fdb }, .{ 0x80000000, 0 },          .{ 0, 0 },                   .{ 0x3f800000, 0 },
        .{ 0x7f7fffff, 0x40000000 }, .{ 0x00800000, 0x3f000000 }, .{ 1, 0x3f800000 },          .{ 0x7fa00001, 0x3f800000 },
        .{ 0x7fc00001, 0xff800000 }, .{ 0x7f800000, 0x7f800000 }, .{ 0x00800001, 0x00800000 }, .{ 0x72000000, 0x0d800000 },
    };
    const pairs64 = [_][2]u64{
        .{ 0x3ff0000000000000, 0x400921fb54442d18 }, .{ 0x8000000000000000, 0 },                  .{ 0, 0 },                                   .{ 0x3ff0000000000000, 0 },
        .{ 0x7fefffffffffffff, 0x4000000000000000 }, .{ 0x0010000000000000, 0x3fe0000000000000 }, .{ 1, 0x3ff0000000000000 },                  .{ 0x7ff4000000000001, 0x3ff0000000000000 },
        .{ 0x7ff8000000000001, 0xfff0000000000000 }, .{ 0x7ff0000000000000, 0x7ff0000000000000 }, .{ 0x0010000000000001, 0x0010000000000000 }, .{ 0x6000000000000000, 0x1000000000000000 },
    };
    const csrs = [_]u32{ 0x1f80, 0x1fa0, 0x1fbf, 0x3f80, 0x5f80, 0x7f80, 0x9f80, 0x1fc0, 0x9fc0, 0x1f00, 0x1e80, 0x1d80, 0x1b80, 0x1780, 0x0f80 };
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        const initial = ms[0].regs;
        for ([_]bool{ false, true }) |wide| for ([_]bool{ false, true }) |vex| for ([_]u8{ 0x10, 0x11, 0x58, 0x59, 0x5c, 0x5e }) |opcode| {
            const bytes: [5]u8 = if (vex)
                .{ 0xc5, if (wide) 0xf3 else 0xf2, opcode, 0xc2, 0xcc } // dst xmm0, upper lanes xmm1, rhs xmm2
            else
                .{ if (wide) 0xf2 else 0xf3, 0x0f, opcode, 0xc2, 0xcc };
            for (&ms) |*m| m.code(0x10000, &bytes);
            for (if (wide) pairs64 else pairs32) |pair| for (csrs) |csr| {
                for (&ms) |*m| {
                    m.regs = initial;
                    m.regs.rip = 0x10000;
                    m.regs.mxcsr = csr;
                    m.regs.rflags = 0xad7;
                    for (0..3) |i| m.regs.ymm[i] = .{ 0xaaaaaaaa_55555555, 2 + i, 3 + i, 4 + i };
                    // Test old-destination merging and VEX's distinct source.
                    m.regs.ymm[0][0] = (if (wide) @as(u64, 0) else 0xaaaa5555_00000000) | pair[0];
                    m.regs.ymm[1][0] = (if (wide) @as(u64, 0) else 0xbbbb6666_00000000) | pair[0];
                    m.regs.ymm[2][0] = (if (wide) @as(u64, 0) else 0xcccc7777_00000000) | pair[1];
                }
                const a = ms[0].run(100);
                const b = ms[1].runRef(100);
                expectEqMachines(&ms[0], &ms[1], a, b) catch |err| {
                    std.debug.print("scalar FP mode={} wide={} vex={} op={x} inputs={x}/{x} mxcsr={x}\n", .{ compat, wide, vex, opcode, pair[0], pair[1], csr });
                    return err;
                };
            };
        };
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    }
}

test "x64 jit: scalar FP control guards reload after MXCSR changes" {
    const csrs = [_]u32{ 0x1f80, 0x1fa0, 0x3f80, 0x5f80, 0x7f80, 0x9fc0, 0x0f80 };
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |wide| for (csrs) |csr| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            const data = m.mapPage(0x20000, PTE_R | PTE_W);
            std.mem.writeInt(u32, data[0..4], csr, .little);
            const p: u8 = if (wide) 0xf2 else 0xf3;
            m.code(0x10000, &.{
                p, 0x0f, 0x58, 0xc1, // establish the guard: addss/sd xmm0,xmm1
                0x66, 0x0f, 0x38, 0x00, 0xdc, // pshufb uses SIMD scratch locals
                p, 0x0f, 0x59, 0xc2, // reuse it: mulss/sd xmm0,xmm2
                0x0f, 0xae, 0x17, // ldmxcsr [rdi] invalidates the cached controls
                p,    0x0f, 0x58, 0xc1, // new rounding, PE state or exception mask
                0xcc,
            });
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RDI] = 0x20000;
            m.regs.rflags = 0xad7;
            m.regs.mxcsr = 0x1fa0;
            m.regs.ymm[0][0] = if (wide) 0x3ff0000000000000 else 0x3f800000;
            m.regs.ymm[1][0] = if (wide) 0x3ca0000000000000 else 0x33800000;
            m.regs.ymm[2][0] = m.regs.ymm[0][0];
            m.regs.ymm[3] = .{ 0x0123456789abcdef, 0xfedcba9876543210, 3, 4 };
            m.regs.ymm[4] = .{ 0x0706050403020100, 0x0f0e0d0c0b0a0908, 5, 6 };
        }
        const a = ms[0].run(100);
        const b = ms[1].runRef(100);
        try expectEqMachines(&ms[0], &ms[1], a, b);
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    };
}

test "x64 jit: scalar FP memory faults precede arithmetic and preserve all state" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |wide| for ([_]bool{ false, true }) |vex| for ([_]u8{ 0x10, 0x11, 0x58, 0x59, 0x5c, 0x5e }) |opcode| for (0..8) |scenario| {
        if (vex and opcode >= 0x58) continue;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            const high: u64 = 0x0000_8000_0000_0000;
            m.mapData(0x20000, 1, PTE_R | PTE_W);
            if (!compat and scenario == 6) _ = m.mapPage(high, PTE_R | PTE_W);
            var code: [12]u8 = .{ 0x01, 0xda, if (wide) 0xf2 else 0xf3, 0x0f, opcode, if (scenario == 7) 0x04 else 0x07, 0x24, 0xcc, 0, 0, 0, 0 };
            if (vex) {
                code[2] = 0xc5;
                code[3] = if (wide) 0xfb else 0xfa;
            }
            var len: usize = 8;
            if (scenario != 7) {
                code[6] = 0xcc;
                len = 7;
            }
            m.code(0x10000, code[0..len]);
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RBX] = 0x7fffffff;
            m.regs.gpr[state.RDX] = 1;
            const va: u64 = switch (scenario) {
                1 => 0x21000,
                2 => 0x20fff,
                3 => 0x20001,
                6 => if (compat) 0x20000 else high,
                else => 0x20000,
            };
            m.regs.gpr[state.RDI] = va;
            m.regs.gpr[state.RSP] = va;
            m.regs.mxcsr = if (scenario == 4) 0 else 0x1fa0;
            m.regs.ymm[0] = .{ if (wide) 0x7ff4000000000001 else 0x7fa00001, 2, 3, 4 };
            m.regs.rflags = 0xad7 | (if (scenario == 3) @as(u64, 0x40000) else 0);
            if (scenario != 1 and scenario != 2) {
                try m.cpu.store(u64, va, if (wide) 0x3ff0000000000000 else 0x3f800000);
                _ = try m.cpu.load(u64, va);
            }
            if (scenario == 5) {
                m.slot(va).* &= ~PTE_W;
                m.cpu.flushRange(va, va + 4096);
            }
            if (compat and scenario == 6) m.regs.seg_limit[3] = 0x1ffff;
            if (compat and scenario == 7) m.regs.seg_attr[2] = 0;
        }
        const a = ms[0].run(100);
        const b = ms[1].runRef(100);
        try expectEqMachines(&ms[0], &ms[1], a, b);
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    };
}

test "x64 jit audit: XSAVE component isolation and XRSTOR validation" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        const data = m.mapPage(0x20000, PTE_R | PTE_W);
        @memset(data, 0x5a);
        std.mem.writeInt(u64, data[512..][0..8], 6, .little);
        m.code(0x10000, &.{ 0x0f, 0xae, 0x27, 0xcd, 0x80 }); // xsave [rdi]
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RDI] = 0x20000;
        m.regs.gpr[state.RAX] = 1; // x87 only
        try t.expectEqual(@as(u32, kw.KW_EV_SYSCALL), if (reference) m.runRef(100) else m.run(100));
        try t.expectEqual(@as(u64, 7), std.mem.readInt(u64, data[512..][0..8], .little));
        try t.expectEqual(@as(u32, 0x5a5a5a5a), std.mem.readInt(u32, data[24..][0..4], .little));
        try t.expect(std.mem.allEqual(u8, data[160..416], 0x5a));
        try t.expect(std.mem.allEqual(u8, data[520..576], 0x5a));
        try t.expect(std.mem.allEqual(u8, data[576..832], 0x5a));

        // x87-only restore must not read poisoned MXCSR or touch SSE state.
        @memset(data[512..576], 0);
        std.mem.writeInt(u64, data[512..][0..8], 1, .little);
        m.code(0x10000, &.{ 0x0f, 0xae, 0x2f, 0xcd, 0x80 }); // xrstor [rdi]
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RAX] = 1;
        m.regs.mxcsr = 0x3f80;
        m.regs.ymm[0] = .{ 11, 22, 33, 44 };
        try t.expectEqual(@as(u32, kw.KW_EV_SYSCALL), if (reference) m.runRef(100) else m.run(100));
        try t.expectEqual(@as(u32, 0x3f80), m.regs.mxcsr);
        try t.expectEqualDeep([4]u64{ 11, 22, 33, 44 }, m.regs.ymm[0]);

        // Unsupported state bits and reserved header fields must fault.
        std.mem.writeInt(u64, data[512..][0..8], 8, .little);
        m.regs.rip = 0x10000;
        const before = m.regs;
        try t.expectEqual(@as(u32, kw.KW_EV_GPF), if (reference) m.runRef(100) else m.run(100));
        try t.expectEqualDeep(before, m.regs);
        std.mem.writeInt(u64, data[512..][0..8], 0, .little);
        m.regs.gpr[state.RDI] = 0x20010;
        try t.expectEqual(@as(u32, kw.KW_EV_GPF), if (reference) m.runRef(100) else m.run(100));
    };
}

test "x64 jit audit: operand override on near branches preserves mode rules" {
    for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, false);
        defer m.deinit();
        m.setupStack(0x80000);
        const sp = m.regs.gpr[state.RSP];
        // 66 CALL still has rel32 and pushes a 64-bit return address.
        m.code(0x10000, &.{ 0x66, 0xe8, 2, 0, 0, 0, 0xcd, 0x80, 0xc3 });
        m.regs.rip = 0x10000;
        try t.expectEqual(@as(u32, kw.KW_EV_SYSCALL), if (reference) m.runRef(100) else m.run(100));
        try t.expectEqual(sp, m.regs.gpr[state.RSP]);
        try t.expectEqual(@as(u64, 0x10008), m.regs.rip);
        try t.expectEqual(@as(u64, 0x10006), try m.cpu.load(u64, sp - 8));
        try t.expectEqual(@as(u64, 3), m.cpu.icount);
    }
    for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, true);
        defer m.deinit();
        m.code(0x10000, &.{ 0x66, 0x0f, 0x84, 10, 0 });
        m.code(0x000f, &.{ 0xcd, 0x80 });
        m.regs.rflags |= state.ZF;
        m.regs.rip = 0x10000;
        try t.expectEqual(@as(u32, kw.KW_EV_SYSCALL), if (reference) m.runRef(100) else m.run(100));
        try t.expectEqual(@as(u64, 0x11), m.regs.rip);
    }
}

test "x64 jit audit: MMX read-only operations enter MMX state" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        m.code(0x10000, &.{ 0x0f, 0xd7, 0xc1, 0xcd, 0x80 }); // pmovmskb eax,mm1
        m.regs.rip = 0x10000;
        state.x87SetTop(&m.regs, 3);
        m.regs.st[1].sig = 0x8080808080808080;
        try t.expectEqual(@as(u32, kw.KW_EV_SYSCALL), if (reference) m.runRef(100) else m.run(100));
        try t.expectEqual(@as(u64, 255), m.regs.gpr[state.RAX]);
        try t.expectEqual(@as(u16, 0), m.regs.fpu_tw);
        try t.expectEqual(@as(u3, 0), state.x87Top(&m.regs));
    };
}

test "x64 jit audit: XSAVE feature gating and advertised XGETBV subleaf" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        m.code(0x10000, &.{ 0x0f, 0x01, 0xd0, 0xcd, 0x80 });
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RCX] = 1;
        m.regs.ymm[3][2] = 123;
        try t.expectEqual(@as(u32, kw.KW_EV_SYSCALL), if (reference) m.runRef(100) else m.run(100));
        try t.expectEqual(@as(u64, 4), m.regs.gpr[state.RAX]);
        _ = xrun.setIsa(m.cpu, state.implemented & ~state.featureBit(.xsave));
        m.regs.rip = 0x10000;
        try t.expectEqual(@as(u32, kw.KW_EV_ILLEGAL), if (reference) m.runRef(100) else m.run(100));
        m.code(0x10000, &.{ 0x0f, 0xae, 0x27, 0xcd, 0x80 });
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RDI] = 0xdeadbeef; // unavailable XSAVE wins over alignment/PF
        try t.expectEqual(@as(u32, kw.KW_EV_ILLEGAL), if (reference) m.runRef(100) else m.run(100));
        m.code(0x10000, &.{ 0xc5, 0xf8, 0xae, 0x17, 0xcd, 0x80 }); // VLDMXCSR
        m.regs.rip = 0x10000;
        try t.expectEqual(@as(u32, kw.KW_EV_ILLEGAL), if (reference) m.runRef(100) else m.run(100));
        _ = xrun.setIsa(m.cpu, state.implemented);
        m.regs.xcr0 = 3;
        m.regs.rip = 0x10000;
        try t.expectEqual(@as(u32, kw.KW_EV_ILLEGAL), if (reference) m.runRef(100) else m.run(100));
        _ = xrun.setIsa(m.cpu, state.implemented & ~state.featureBit(.sse3));
        m.code(0x10000, &.{ 0xf2, 0x0f, 0x12, 0x07, 0xcd, 0x80 }); // MOVDDUP
        m.regs.rip = 0x10000;
        try t.expectEqual(@as(u32, kw.KW_EV_ILLEGAL), if (reference) m.runRef(100) else m.run(100));
    };
}

test "x64 jit audit: noncanonical data addresses and crossing operands raise GP before page faults" {
    const cases = [_]struct { code: []const u8, width: u64 }{
        .{ .code = &.{ 0x48, 0x8b, 0x07 }, .width = 8 },
        .{ .code = &.{ 0x48, 0x89, 0x07 }, .width = 8 },
        .{ .code = &.{ 0xf3, 0x0f, 0x6f, 0x07 }, .width = 16 },
        .{ .code = &.{ 0xf3, 0x0f, 0x7f, 0x07 }, .width = 16 },
        .{ .code = &.{ 0xc5, 0xfe, 0x6f, 0x07 }, .width = 32 },
        .{ .code = &.{ 0xc5, 0xfe, 0x7f, 0x07 }, .width = 32 },
        .{ .code = &.{ 0xf3, 0x0f, 0x58, 0x07 }, .width = 4 },
    };
    for ([_]bool{ false, true }) |reference| for (cases) |case| {
        var m = try Machine.init(t.allocator, false);
        defer m.deinit();
        m.code(0x10000, case.code);
        m.code(0x10000 + case.code.len, &.{ 0xcd, 0x80 });
        _ = m.mapPage(0x20000, PTE_R | PTE_W);
        // Warm the same decoded block and compiled region before changing only
        // the operand address. This also exercises JIT memory hand-backs.
        for (0..40) |_| {
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RDI] = 0x20000;
            try t.expectEqual(@as(u32, kw.KW_EV_SYSCALL), if (reference) m.runRef(100) else m.run(100));
        }
        for ([_]u64{ 0x0000_8000_0000_0000, 0xffff_7fff_ffff_ffff, 0x0000_8000_0000_0000 - case.width / 2 }) |addr| {
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RDI] = addr;
            m.regs.ymm[0] = .{ 1, 2, 3, 4 };
            const before = m.regs;
            const retired = m.cpu.icount;
            try t.expectEqual(@as(u32, kw.KW_EV_GPF), if (reference) m.runRef(100) else m.run(100));
            try t.expectEqual(retired, m.cpu.icount);
            try t.expectEqualDeep(before, m.regs);
        }
    };
}

test "x64 jit audit: entropy completion preserves operand widths, retirement and failure semantics" {
    const cases = [_]struct { bytes: []const u8, size: u8 }{
        .{ .bytes = &.{ 0x66, 0x0f, 0xc7, 0xf0 }, .size = 16 },
        .{ .bytes = &.{ 0x0f, 0xc7, 0xf0 }, .size = 32 },
        .{ .bytes = &.{ 0x48, 0x0f, 0xc7, 0xf0 }, .size = 64 },
        .{ .bytes = &.{ 0x66, 0x0f, 0xc7, 0xf8 }, .size = 16 },
        .{ .bytes = &.{ 0x0f, 0xc7, 0xf8 }, .size = 32 },
        .{ .bytes = &.{ 0x48, 0x0f, 0xc7, 0xf8 }, .size = 64 },
    };
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |reference| for ([_]bool{ false, true }) |success| for (cases) |case| {
        if (compat and case.size == 64) continue;
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        m.code(0x10000, case.bytes);
        m.code(0x10000 + case.bytes.len, &.{ 0xcd, 0x80 });
        m.regs.rip = 0x10000;
        const initial: u64 = 0xffeeddccbbaa9988;
        const value: u64 = 0x1122334455667788;
        m.regs.gpr[state.RAX] = initial;
        m.regs.rflags = 0xad7;
        try t.expectEqual(@as(u32, kw.KW_EV_ENTROPY), if (reference) m.runRef(100) else m.run(100));
        try t.expectEqual(@as(u64, 1), m.cpu.icount);
        try t.expectEqual(@as(u64, 0x10000 + case.bytes.len), m.regs.rip);
        try t.expectEqual(initial, m.regs.gpr[state.RAX]);
        try t.expectEqual(@as(u64, 0xad7), m.regs.rflags);
        state.completeEntropy(.{ .r = &m.regs, .h = &m.cpu.priv.hart, .m = m.cpu }, value, success);
        const generated: u64 = if (success) value else 0;
        const expected = switch (case.size) {
            16 => (initial & ~@as(u64, 0xffff)) | (generated & 0xffff),
            32 => generated & 0xffff_ffff,
            else => generated,
        };
        try t.expectEqual(expected, m.regs.gpr[state.RAX]);
        try t.expectEqual(@as(u64, 0x202) | (if (success) state.CF else @as(u64, 0)), m.regs.rflags);
        try t.expectEqual(@as(u32, kw.KW_EV_SYSCALL), if (reference) m.runRef(100) else m.run(100));
        try t.expectEqual(@as(u64, 2), m.cpu.icount);
    };
}

test "x64 jit audit: llama VTESTPS encoding preserves vectors and defines all arithmetic flags" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |reference| for ([_]u64{ 0, 0x80000000 }) |sign| {
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        m.code(0x10000, &.{ 0xc4, 0xe2, 0x79, 0x0e, 0xc9, 0xcd, 0x80 });
        m.regs.rip = 0x10000;
        m.regs.rflags = 0x202 | state.CF | state.ZF | state.OF | state.SF | state.AF | state.PF;
        m.regs.ymm[1] = .{ sign, 0x12345678, 0xdeadbeef, 0xffffffffffffffff };
        const before = m.regs.ymm;
        try t.expectEqual(@as(u32, kw.KW_EV_SYSCALL), if (reference) m.runRef(100) else m.run(100));
        try t.expectEqualDeep(before, m.regs.ymm);
        try t.expectEqual(@as(u64, 0x202 | state.CF) | (if (sign == 0) state.ZF else @as(u64, 0)), m.regs.rflags);
    };
}

test "x64 jit audit: reciprocal special values ignore DAZ and FTZ without exceptions" {
    const cases = [_]struct { input: u32, rcp: u32, rsqrt: u32 }{
        .{ .input = 1, .rcp = 0x7f800000, .rsqrt = 0x7f800000 },
        .{ .input = 0x80000001, .rcp = 0xff800000, .rsqrt = 0xff800000 },
        .{ .input = 0x7f7fffff, .rcp = 0, .rsqrt = 0 }, // only RCP checked for finite inputs
        .{ .input = 0x7f800000, .rcp = 0, .rsqrt = 0 },
        .{ .input = 0xff800000, .rcp = 0x80000000, .rsqrt = 0xffc00000 },
        .{ .input = 0x7f812345, .rcp = 0x7fc12345, .rsqrt = 0x7fc12345 },
    };
    for ([_]bool{ false, true }) |reference| for ([_]u32{ 0x1f80, 0x9fc0 }) |mxcsr| for (cases) |case| for ([_]u8{ 0x53, 0x52 }) |op| {
        if (case.input == 0x7f7fffff and op == 0x52) continue;
        var m = try Machine.init(t.allocator, false);
        defer m.deinit();
        m.code(0x10000, &.{ 0xf3, 0x0f, op, 0xc1, 0xcd, 0x80 });
        m.regs.rip = 0x10000;
        m.regs.mxcsr = mxcsr;
        m.regs.ymm[1][0] = case.input;
        try t.expectEqual(@as(u32, kw.KW_EV_SYSCALL), if (reference) m.runRef(100) else m.run(100));
        try t.expectEqual(if (op == 0x53) case.rcp else case.rsqrt, @as(u32, @truncate(m.regs.ymm[0][0])));
        try t.expectEqual(mxcsr, m.regs.mxcsr);
    };
}

test "x64 jit: a hand-back resumes at op k with flags and regs preserved" {
    var m = try Machine.init(t.allocator, false);
    defer m.deinit();
    m.code(0x10000, &.{
        0xbb, 0x01, 0x00, 0x00, 0x00,
        0xb9, 0x05, 0x00, 0x00, 0x00,
        0x01, 0xcb, 0x0f, 0x31, 0x01,
        0xcb, 0x0f, 0x05,
    });
    m.regs.rip = 0x10000;
    try t.expectEqual(@as(u32, kw.KW_EV_SYSCALL), m.run(100));
    try t.expectEqual(@as(u64, 0x10012), m.regs.rip);
    try t.expectEqual(@as(u64, 6), m.cpu.icount);
    try t.expectEqual(@as(u64, 11), m.regs.gpr[state.RBX]);
    if (jc.enabled) {
        const st = jitStats(&m);
        try t.expect(st.compiles >= 1);
        try t.expect(st.handbacks >= 1);
        try t.expectEqual(@as(u64, 0), st.fails);
    }
}

test "x64 jit: unconditional branch synchronization retains exact flags in regions and exits" {
    const O = @import("../ops.zig");
    const producers = [_]struct { code: []const u8, only64: bool = false, insns: usize = 1 }{
        .{ .code = &.{ 0x80, 0xc3, 1 } }, // ADD BL, 1
        .{ .code = &.{ 0x66, 0x83, 0xc3, 1 } }, // ADD BX, 1
        .{ .code = &.{ 0x83, 0xc3, 1 } }, // ADD EBX, 1
        .{ .code = &.{ 0x48, 0x83, 0xc3, 1 }, .only64 = true },
        .{ .code = &.{ 0x83, 0xeb, 1 } }, // SUB EBX, 1
        .{ .code = &.{ 0x80, 0xeb, 1 } }, // SUB BL, 1
        .{ .code = &.{ 0x66, 0x83, 0xeb, 1 } }, // SUB BX, 1
        .{ .code = &.{ 0x48, 0x83, 0xeb, 1 }, .only64 = true },
        .{ .code = &.{ 0x85, 0xdb } }, // TEST EBX, EBX
        .{ .code = &.{ 0x84, 0xdb } }, // TEST BL, BL
        .{ .code = &.{ 0x66, 0x85, 0xdb } }, // TEST BX, BX
        .{ .code = &.{ 0x48, 0x85, 0xdb }, .only64 = true },
        .{ .code = &.{ 0xff, 0xc3 } }, // INC EBX keeps CF
        .{ .code = &.{ 0xd1, 0xe3 } }, // SHL EBX, 1
        .{ .code = &.{ 0xd0, 0xe3 } }, // SHL BL, 1
        .{ .code = &.{ 0x66, 0xd1, 0xe3 } }, // SHL BX, 1
        .{ .code = &.{ 0x48, 0xd1, 0xe3 }, .only64 = true },
        // A warmed load skips its conditional hand-back arm. That arm's
        // synchronization must not erase lazy flags on the hit path.
        .{ .code = &.{ 0x83, 0xc3, 1, 0x8b, 0x57, 8 }, .insns = 2 },
    };
    const branches = [_]O.H{ .ret_op, .jmp_r, .jmp_m, .call_r, .call_m, .jmp_f, .call_f, .jcc_exit, .goto };
    const values = [_]u64{ 0, 0xf, 0x7f, 0xff, 0x7fff, 0xffff, 0x7fff_ffff, 0xffff_ffff, 0x7fff_ffff_ffff_ffff, 0xffff_ffff_ffff_ffff };
    for ([_]bool{ false, true }) |compat| for (producers) |producer| for (branches) |branch| {
        if (compat and producer.only64) continue;
        const direct = branch == .jmp_f or branch == .call_f or branch == .jcc_exit;
        for (0..(if (branch == .jcc_exit) @as(usize, 16) else 1)) |cc| {
            var target: u64 = if (direct) 0x20000 else 0x10800;
            var code: [tier.max_block + 32]u8 = @splat(0x90);
            @memcpy(code[0..producer.code.len], producer.code);
            var n = producer.code.len;
            if (branch == .jcc_exit) n += tier.max_block - 1 - producer.insns;
            if (branch == .goto) n += tier.max_block - producer.insns;
            switch (branch) {
                .goto => target = 0x10000 + n,
                .ret_op => {
                    code[n] = 0xc3;
                    n += 1;
                },
                .jmp_r, .jmp_m, .call_r, .call_m => {
                    code[n] = 0xff;
                    code[n + 1] = switch (branch) {
                        .jmp_r => 0xe0,
                        .jmp_m => 0x27,
                        .call_r => 0xd0,
                        else => 0x17,
                    };
                    n += 2;
                },
                else => {
                    if (branch == .jcc_exit) {
                        code[n] = 0x0f;
                        code[n + 1] = 0x80 + @as(u8, @intCast(cc));
                        n += 2;
                    } else {
                        code[n] = if (branch == .call_f) 0xe8 else 0xe9;
                        n += 1;
                    }
                    std.mem.writeInt(u32, code[n..][0..4], @intCast(target - (0x10000 + n + 4)), .little);
                    n += 4;
                },
            }
            code[n] = 0xcc;
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                m.code(0x10000, code[0 .. n + 1]);
                m.code(target, &.{ 0x9c, 0x5d, 0xcc }); // Save every flag, then stop.
                _ = m.mapPage(0x30000, PTE_R | PTE_W);
                _ = m.mapPage(0x40000, PTE_R | PTE_W);
            }
            const key: u64 = @as(u64, @intFromBool(compat)) << 63;
            const source = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | key);
            const destination = try ms[0].cpu.lookupIn(tier.Blocks, target | key);
            _ = try ms[0].cpu.lookupIn(tier.Blocks, (0x10000 + n) | key);
            const ops_ = ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(source.op)..][0..source.n];
            try t.expectEqual(branch, ops_[ops_.len - 1].h);
            // The first pass compiles a region; later passes hit it with
            // every flag producer, incoming CF and budget boundary below.
            const budgets = [_]u64{ tier.max_block + 16, 1, 2, 3, 4, tier.max_block - 1, tier.max_block, tier.max_block + 1, tier.max_block + 2, tier.max_block + 3 };
            for (values) |value| for ([_]u64{ 0, 1 }) |cf| for (budgets) |budget| {
                for (&ms) |*m| {
                    moveTestRegs(&m.regs);
                    m.regs.rip = 0x10000;
                    m.regs.rflags = (m.regs.rflags & ~@as(u64, 1)) | cf;
                    m.regs.gpr[state.RBX] = value;
                    m.regs.gpr[state.RAX] = target;
                    m.regs.gpr[state.RDI] = 0x30000;
                    m.regs.gpr[state.RSP] = 0x40800;
                    std.mem.writeInt(u64, m.mapPage(0x30000, PTE_R | PTE_W)[0..8], target, .little);
                    std.mem.writeInt(u64, m.mapPage(0x40000, PTE_R | PTE_W)[0x800..0x808], target, .little);
                    m.cpu.icount = 0;
                }
                const actual = ms[0].run(budget);
                try expectEqMachines(&ms[0], &ms[1], actual, ms[1].runRef(budget));
            };
            if (jc.enabled) {
                try t.expect(jitStats(&ms[0]).compiles != 0);
                try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
                const source_idx: u32 = @intCast((@intFromPtr(source) - @intFromPtr(ms[0].cpu.blocks().ptr)) / @sizeOf(kwemu.Block) + 1);
                const target_idx: u32 = @intCast((@intFromPtr(destination) - @intFromPtr(ms[0].cpu.blocks().ptr)) / @sizeOf(kwemu.Block) + 1);
                var shared = false;
                for (jc.pool(ms[0].cpu)) |*entry| {
                    const members = entry.members;
                    var has_source = false;
                    var has_target = false;
                    for (members) |member| {
                        has_source = has_source or member == source_idx;
                        has_target = has_target or member == target_idx;
                    }
                    if (has_source and has_target) shared = true;
                }
                try t.expect(shared);
            }
        }
    };
}

test "x64 jit: branch faults preserve flags after a skipped load hand-back" {
    const O = @import("../ops.zig");
    const producers = [_][]const u8{
        &.{ 0x83, 0xc3, 1, 0x8b, 0x0e }, // ADD EBX, 1; MOV ECX, [RSI]
        &.{ 0xff, 0xc3, 0x8b, 0x0e }, // INC EBX; MOV ECX, [RSI]
        &.{ 0x66, 0xd1, 0xe3, 0x8b, 0x0e }, // SHL BX, 1; MOV ECX, [RSI]
    };
    const branches = [_]O.H{ .ret_op, .jmp_r, .jmp_m, .call_r, .call_m };
    for ([_]bool{ false, true }) |compat| for (producers) |producer| for (branches) |branch| {
        var code: [16]u8 = undefined;
        @memcpy(code[0..producer.len], producer);
        var n = producer.len;
        if (branch == .ret_op) {
            code[n] = 0xc3;
            n += 1;
        } else {
            code[n] = 0xff;
            code[n + 1] = switch (branch) {
                .jmp_r => 0xe0,
                .jmp_m => 0x27,
                .call_r => 0xd0,
                else => 0x17,
            };
            n += 2;
        }
        code[n] = 0xcc;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, code[0 .. n + 1]);
            m.code(0x10800, &.{0xcc});
            _ = m.mapPage(0x30000, PTE_R | PTE_W);
            _ = m.mapPage(0x32000, PTE_R | PTE_W);
            _ = m.mapPage(0x40000, PTE_R | PTE_W);
        }
        const key: u64 = @as(u64, @intFromBool(compat)) << 63;
        _ = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | key);
        _ = try ms[0].cpu.lookupIn(tier.Blocks, 0x10800 | key);
        // Start each series with a valid pass to warm both data TLBs and
        // compiled control flow, then change only live architectural state.
        for ([_]u64{ 0, 0x7fff_ffff, 0xffff_ffff }) |value| for ([_]u64{ 0, 1 }) |cf| for (0..5) |fault| {
            const call_or_ret = branch == .ret_op or branch == .call_r or branch == .call_m;
            const memory = branch == .jmp_m or branch == .call_m;
            if ((fault == 1 and !call_or_ret) or (fault == 2 and !memory) or (fault == 3 and compat)) continue;
            const target: u64 = if (fault == 3) 0x0000_8000_0000_0000 else if (fault == 4) 0x60000 else 0x10800;
            for (&ms) |*m| {
                moveTestRegs(&m.regs);
                m.regs.rip = 0x10000;
                m.regs.rflags = (m.regs.rflags & ~@as(u64, 1)) | cf;
                m.regs.gpr[state.RBX] = value;
                m.regs.gpr[state.RAX] = target;
                m.regs.gpr[state.RDI] = if (fault == 2) 0x70000 else 0x30000;
                m.regs.gpr[state.RSI] = 0x32000;
                m.regs.gpr[state.RSP] = if (fault == 1) 0x70000 else 0x40800;
                std.mem.writeInt(u64, m.mapPage(0x30000, PTE_R | PTE_W)[0..8], target, .little);
                std.mem.writeInt(u64, m.mapPage(0x40000, PTE_R | PTE_W)[0x800..0x808], target, .little);
                m.cpu.icount = 0;
            }
            const actual = ms[0].run(100);
            try expectEqMachines(&ms[0], &ms[1], actual, ms[1].runRef(100));
            const event: u32 = if (fault == 0) kw.KW_EV_BREAKPOINT else if (fault == 3) kw.KW_EV_GPF else kw.KW_EV_FAULT;
            try t.expectEqual(event, actual);
            try t.expectEqual(@as(u64, if (fault == 0) 4 else if (fault == 4) 3 else 2), ms[0].cpu.icount);
        };
        if (jc.enabled) {
            try t.expect(jitStats(&ms[0]).compiles != 0);
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        }
    };
}

test "x64 jit: self-loop retires exact budget in 64-bit and 32-bit modes" {
    for ([_]bool{ false, true }) |compat| {
        for ([_]u64{ 1, 2, 3, 999, 1000, 1001 }) |budget| {
            var m = try Machine.init(t.allocator, compat);
            defer m.deinit();
            m.code(0x10000, &.{
                0xb8, 0x07, 0x00, 0x00, 0x00,
                0xeb, 0xf9,
            });
            m.regs.rip = 0x10000;
            try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), m.run(budget));
            try t.expectEqual(budget, m.cpu.icount);
            try t.expectEqual(@as(u64, if (budget % 2 == 0) 0x10000 else 0x10005), m.regs.rip);
            try t.expectEqual(@as(u64, 7), m.regs.gpr[state.RAX]);
            if (jc.enabled and budget >= 1000) {
                try t.expect(jitStats(&m).entries <= 2);
                try t.expectEqual(@as(u64, 0), jitStats(&m).fails);
            }
        }
    }
}

test "x64 jit: compiled self-loop polls irq_pending at back edge" {
    if (!jc.enabled) return error.SkipZigTest;
    var m = try Machine.init(t.allocator, false);
    defer m.deinit();
    var irq: u32 = 0;
    m.cpu.irq_pending = &irq;
    m.code(0x10000, &.{
        0xb8, 0x07, 0x00, 0x00, 0x00,
        0xeb, 0xf9,
    });
    m.regs.rip = 0x10000;
    hook = .{ .irq = &irq };
    defer hook = .{};
    try t.expectEqual(@as(u32, kw.KW_EV_INTERRUPT), m.run(100_000));
    try t.expectEqual(@as(u64, 2), m.cpu.icount);
    try t.expectEqual(@as(u64, 0x10000), m.regs.rip);
}

test "x64 jit: a code store publishes invalidation after the bytes change" {
    var reader = try Machine.init(t.allocator, false);
    defer reader.deinit();
    var writer = try Machine.init(t.allocator, false);
    defer writer.deinit();
    reader.code(0x10000, &.{ 0x90, 0x90, 0x90, 0xb8, 1, 0, 0, 0, 0xcc });
    _ = reader.mapPage(0x10000, PTE_R | PTE_W | PTE_X);
    writer.cpu.phys_base = reader.cpu.phys_base;
    kwemu.setPgd(writer.cpu, reader.root);
    reader.regs.rip = 0x10000;
    _ = reader.run(100);
    try t.expectEqual(@as(u64, 1), reader.regs.gpr[state.RAX]);

    // An aligned atomic RMW gets its pointer before changing memory. Let
    // the other CPU retire the early epoch and validate the old bytes in
    // that window; an instruction-boundary notification must invalidate
    // that decode again after the writer has actually stored the new bytes.
    const pointer = try writer.cpu.rmwPtr(u32, 0x10004);
    reader.regs.rip = 0x10000;
    _ = reader.run(100);
    try t.expectEqual(@as(u64, 1), reader.regs.gpr[state.RAX]);
    const aligned: *allowzero u32 = @alignCast(pointer);
    @atomicStore(u32, aligned, 2, .seq_cst);
    writer.cpu.finishSmc();
    reader.regs.rip = 0x10000;
    _ = reader.run(100);
    try t.expectEqual(@as(u64, 2), reader.regs.gpr[state.RAX]);
}

test "x64 jit: compiled self-loop polls code epoch at back edge" {
    if (!jc.enabled) return error.SkipZigTest;
    for ([_]bool{ false, true }) |changed| {
        var m = try Machine.init(t.allocator, false);
        defer m.deinit();
        m.code(0x10000, &.{
            0xb8, 0x07, 0x00, 0x00, 0x00,
            0xeb, 0xf9,
        });
        m.regs.rip = 0x10000;
        var fake: u64 = m.cpu.priv.x64.seen_epoch +% @intFromBool(changed);
        m.cpu.priv.x64.epoch_ptr = @intFromPtr(&fake);
        try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), m.run(1000));
        try t.expectEqual(@as(u64, 1000), m.cpu.icount);
        try t.expectEqual(@as(u64, 0x10000), m.regs.rip);
        const entries = jitStats(&m).entries;
        if (changed) try t.expect(entries >= 450) else try t.expectEqual(@as(u64, 1), entries);
    }
}

test "x64 jit: compiled self-loop leaves when another CPU publishes x86 code" {
    if (!jc.enabled) return error.SkipZigTest;
    for ([_]bool{ false, true }) |changed| {
        var m = try Machine.init(t.allocator, false);
        defer m.deinit();
        // mov [rdi], eax; jmp back: a store loop on a writable page.
        m.code(0x10000, &.{ 0x89, 0x07, 0xeb, 0xfc });
        _ = m.mapPage(0x20000, PTE_R | PTE_W);
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RDI] = 0x20000;
        try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), m.run(1000));
        const b = try m.cpu.lookupIn(tier.Blocks, 0x10000);
        try t.expect(emit_mod.C.ready(m.cpu, b) == .compiled);
        // The run loop has caught up with the mark epoch; a page published
        // by another CPU now moves it under the running loop.
        const seen = m.cpu.priv.x64.seen_mark_epoch;
        try t.expectEqual(kwemu.x64_mark_epoch.v, seen);
        if (changed) m.cpu.priv.x64.seen_mark_epoch = seen +% 1;
        m.regs.rip = 0x10000;
        const ret = jc.enter(m.cpu, b, &m.regs.gpr, 100);
        m.cpu.priv.x64.seen_mark_epoch = seen;
        try t.expectEqual(jc.code_done_stop, ret & 0xff);
        // Changed: the loop leaves at its first back edge, its budget unused.
        try t.expectEqual(@as(u64, if (changed) 100 else 0), ret >> 8);
    }
}

/// jc.enter as run calls it: caught up with the pages published so far
/// (tier.zig markCheck), which the compiled poll would otherwise leave for.
fn enterCaughtUp(cpu: *kwemu.Cpu, b: *kwemu.Block, x: [*]u64, budget: u64) u64 {
    cpu.priv.x64.seen_mark_epoch = kwemu.x64_mark_epoch.v;
    return jc.enter(cpu, b, x, budget);
}

fn expectCrossStep(ms: *[2]Machine, budget: u64) !u32 {
    const actual = ms[0].run(budget);
    const reference = ms[1].runRef(budget);
    try expectEqMachines(&ms[0], &ms[1], actual, reference);
    try t.expectEqual(ms[1].cpu.ev.insn, ms[0].cpu.ev.insn);
    try t.expectEqual(ms[1].cpu.budget, ms[0].cpu.budget);
    if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    return actual;
}

fn crossRegs(m: *Machine, pc: u64) void {
    const saved = m.regs;
    m.regs = .{ .is_compat = saved.is_compat, .cs = saved.cs, .ss = saved.ss, .ds = saved.ds, .es = saved.es, .fs = saved.fs, .gs = saved.gs, .tls_base = saved.tls_base, .tls_limit = saved.tls_limit, .tls_flags = saved.tls_flags, .seg_base = saved.seg_base, .seg_limit = saved.seg_limit, .seg_attr = saved.seg_attr };
    moveTestRegs(&m.regs);
    m.regs.rip = pc;
    m.regs.gpr[state.RAX] = 0x1234_5678;
    m.regs.gpr[state.RCX] = 4;
    m.regs.gpr[state.RDX] = 0;
    m.regs.gpr[state.RSP] = 0x3ff00;
    m.regs.gpr[state.RSI] = 0x20000;
    m.regs.gpr[state.RDI] = 0x21000;
    m.regs.fs_base = 0x1000;
    m.regs.mxcsr = 0x1f80;
    for (&m.regs.ymm, 0..) |*v, i| v.* = .{ 0x3ff0_0000_0000_0000 + i, 0xbff0_0000_0000_0000 + i, 0xface_0000 + i, 0xbeef_0000 + i };
}

test "x64 jit: crossing instructions retain full reference semantics at every split" {
    const cases = [_]struct { code: []const u8, long_only: bool = false }{
        .{ .code = &.{ 0x39, 0xd1 } },
        .{ .code = &.{ 0x4c, 0x39, 0xd1 }, .long_only = true },
        .{ .code = &.{ 0xb8, 5, 0, 0, 0 } },
        .{ .code = &.{ 0x66, 0xb8, 0x12, 0x34 } },
        .{ .code = &.{ 0x48, 0xb8, 1, 2, 3, 4, 5, 6, 7, 8 }, .long_only = true },
        .{ .code = &.{ 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0xb8, 0x12, 0x34 } },
        .{ .code = &.{ 0x0f, 0xaf, 0xc1 } },
        .{ .code = &.{ 0xc1, 0xe0, 3 } },
        .{ .code = &.{ 0x8b, 7 } },
        .{ .code = &.{ 0x89, 7 } },
        .{ .code = &.{ 0x83, 7, 5 } },
        .{ .code = &.{ 0xf0, 0x83, 7, 5 } },
        .{ .code = &.{ 0x64, 0x8b, 7 } },
        .{ .code = &.{ 0x67, 0x8b, 7 } },
        .{ .code = &.{ 0x0f, 0xb1, 7 } },
        .{ .code = &.{ 0x75, 0 } },
        .{ .code = &.{ 0xe9, 0, 0, 0, 0 } },
        .{ .code = &.{ 0xe8, 0, 0, 0, 0 } },
        .{ .code = &.{ 0xc2, 0x10, 0 } },
        .{ .code = &.{ 0xf3, 0xa4 } },
        .{ .code = &.{ 0xf2, 0xa6 } },
        .{ .code = &.{ 0x0f, 0x05 } },
        .{ .code = &.{ 0xcd, 0x80 } },
        .{ .code = &.{ 0x0f, 0x01, 0xd1 } },
        .{ .code = &.{ 0xf3, 0x0f, 0x58, 0xc1 } },
        .{ .code = &.{ 0xf2, 0x0f, 0x5e, 7 } },
        .{ .code = &.{ 0xf3, 0x0f, 0x7f, 7 } },
        .{ .code = &.{ 0xc5, 0xf5, 0x61, 0xc2 } },
        .{ .code = &.{ 0xc4, 0xe3, 0x75, 0x0f, 0xc2, 17 } },
        .{ .code = &.{ 0xd9, 0xe8 } },
        .{ .code = &.{ 0xd8, 7 } },
        .{ .code = &.{ 0xf7, 0xf2 } },
        .{ .code = &.{ 0x0f, 0x0b } },
    };
    for ([_]bool{ false, true }) |compat| for (cases) |tc| {
        if (compat and tc.long_only) continue;
        for (1..tc.code.len) |split| {
            const pc = 0x11000 - split;
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                m.code(pc, tc.code);
                m.mapData(0x20000, 3, PTE_R | PTE_W);
                m.setupStack(0x40000);
            }
            // A fresh decode followed by two cache hits. Vary live state,
            // including masked FP controls; the cache holds no operands.
            for (0..3) |sample| {
                for (&ms) |*m| {
                    crossRegs(m, pc);
                    m.regs.gpr[state.RAX] +%= sample;
                    m.regs.gpr[state.RDX] = sample;
                    m.regs.gpr[state.RCX] += sample;
                    m.regs.ymm[1][0] ^= @as(u64, sample) << 52;
                    m.regs.rflags ^= if (sample == 1) state.ZF else 0;
                    m.regs.mxcsr |= if (sample == 2) 0x6000 else 0;
                }
                _ = try expectCrossStep(&ms, 1);
            }
        }
    };
}

test "x64 jit: crossing cache checks both fragments and current executable mappings" {
    for ([_]bool{ false, true }) |compat| for (0..10) |change| {
        const pc: u64 = 0x10ffe;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(pc, &.{ 0xb8, 1, 2, 3, 4 });
            crossRegs(m, pc);
        }
        try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), try expectCrossStep(&ms, 1));
        // The first page's bytes are the block's (a tracked store or a
        // remap retires it, as any block's); the second page's are checked
        // at every execution, so they may also change directly. A
        // second-page store need not retire the block's generation.
        for (&ms) |*m| {
            crossRegs(m, pc);
            const page = m.mapPage(0x11000, PTE_R | PTE_W | PTE_X);
            switch (change) {
                0 => page[0] = 0xaa,
                1 => try m.cpu.store(u8, 0x11001, 0xbb),
                2 => {
                    _ = m.mapPage(0x10000, PTE_R | PTE_W | PTE_X);
                    try m.cpu.store(u8, 0x10ffe, 0xb9);
                },
                3 => {
                    _ = m.mapPage(0x10000, PTE_R | PTE_W | PTE_X);
                    try m.cpu.store(u8, 0x10ffe, 0xcc);
                    m.slot(0x11000).* = 0;
                    m.cpu.flushRange(0x11000, 0x12000);
                },
                4, 5 => {
                    m.slot(if (change == 4) 0x10000 else 0x11000).* &= ~PTE_X;
                    m.cpu.flushRange(0x10000, 0x12000);
                },
                6, 7 => {
                    const va: u64 = if (change == 6) 0x10000 else 0x11000;
                    const old = m.bytes((m.slot(va).* >> 10) << 12);
                    const pa = m.frame();
                    @memcpy(m.bytes(pa), old);
                    m.bytes(pa)[if (change == 6) 0xfff else 0] = 0xcc;
                    m.slot(va).* = ((pa >> 12) << 10) | PTE_V | PTE_U | PTE_A | PTE_D | PTE_R | PTE_X;
                    m.cpu.flushRange(va, va + 4096);
                },
                8 => {
                    _ = m.mapPage(0x10000, PTE_R | PTE_W | PTE_X);
                    try m.cpu.store(u16, 0x10ffe, 0x0b0f);
                    m.slot(0x11000).* = 0;
                    m.cpu.flushRange(0x11000, 0x12000);
                },
                9 => {
                    _ = m.mapPage(0x10000, PTE_R | PTE_W | PTE_X);
                    try m.cpu.store(u8, 0x10ffe, 0x90);
                    m.slot(0x11000).* = 0;
                    m.cpu.flushRange(0x11000, 0x12000);
                },
                else => unreachable,
            }
        }
        _ = try expectCrossStep(&ms, 1);
        if (change == 0) try t.expectEqual(@as(u64, 0x0403_aa01), ms[0].regs.gpr[state.RAX]);
        if (change == 3) try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), ms[0].cpu.ev.kind);
        if (change == 8) try t.expectEqual(@as(u32, kw.KW_EV_ILLEGAL), ms[0].cpu.ev.kind);
        if (change == 9) {
            try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), ms[0].cpu.ev.kind);
            try t.expectEqual(pc + 1, ms[0].regs.rip);
        }
        if (change == 4 or change == 5) {
            try t.expectEqual(@as(u32, kw.KW_EV_FAULT), ms[0].cpu.ev.kind);
            try t.expectEqual(@as(u32, kw.KW_ACCESS_EXEC), ms[0].cpu.ev.access);
            try t.expectEqual(@as(u64, if (change == 4) pc else 0x11000), ms[0].cpu.ev.addr);
            for (&ms) |*m| {
                _ = m.mapPage(if (change == 4) 0x10000 else 0x11000, PTE_R | PTE_X);
                crossRegs(m, pc);
            }
            _ = try expectCrossStep(&ms, 1);
            try t.expectEqual(@as(u64, 0x0403_0201), ms[0].regs.gpr[state.RAX]);
        }
    };
}

test "x64 jit: crossing cache follows address spaces sharing only the first code page" {
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        var roots: [2][2]u64 = undefined;
        for (&ms, 0..) |*m, i| {
            m.code(0x10ffe, &.{ 0xb8, 1, 2, 3, 4 });
            roots[i][0] = m.root;
            const first = m.slot(0x10000).*;
            m.root = m.frame();
            roots[i][1] = m.root;
            m.slot(0x10000).* = first;
            m.code(0x11000, &.{ 5, 6, 7 });
        }
        for (0..6) |round| {
            for (&ms, 0..) |*m, i| {
                m.root = roots[i][round % 2];
                kwemu.setPgd(m.cpu, m.root);
                crossRegs(m, 0x10ffe);
            }
            _ = try expectCrossStep(&ms, 1);
            try t.expectEqual(@as(u64, if (round % 2 == 0) 0x0403_0201 else 0x0706_0501), ms[0].regs.gpr[state.RAX]);
        }
    }
}

test "x64 jit: crossing fetch faults retain prefix priority and compat PC wrapping" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |second_present| {
        for (1..15) |split| {
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                const page = m.mapPage(0x10000, PTE_R | PTE_X);
                @memset(page[4096 - split ..], 0x66);
                if (second_present) @memset(m.mapPage(0x11000, PTE_R | PTE_X), 0x66);
                crossRegs(m, 0x11000 - split);
            }
            _ = try expectCrossStep(&ms, 1);
            try t.expectEqual(@as(u64, 0), ms[0].cpu.icount);
            try t.expectEqual(@as(u32, if (second_present) kw.KW_EV_GPF else kw.KW_EV_FAULT), ms[0].cpu.ev.kind);
        }
    };
    for (1..5) |split| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, true), try Machine.init(t.allocator, true) };
        defer for (&ms) |*m| m.deinit();
        const code = [_]u8{ 0xb8, 1, 2, 3, 4 };
        const pc = 0x1_0000_0000 - split;
        for (&ms) |*m| {
            m.code(pc, code[0..split]);
            m.code(0, code[split..]);
        }
        for (0..3) |_| {
            for (&ms) |*m| crossRegs(m, pc);
            _ = try expectCrossStep(&ms, 1);
            try t.expectEqual(@as(u64, 5 - split), ms[0].regs.rip);
            try t.expectEqual(@as(u64, 0x0403_0201), ms[0].regs.gpr[state.RAX]);
        }
    }
}

test "x64 jit: warm crossing instructions preserve operand faults and partial REP progress" {
    const cases = [_][]const u8{
        &.{ 0x8b, 7 },             &.{ 0x89, 7 },             &.{ 0x83, 7, 5 },          &.{ 0xf0, 0x83, 7, 5 },
        &.{ 0xf3, 0x0f, 0x6f, 7 }, &.{ 0xf3, 0x0f, 0x7f, 7 }, &.{ 0xc5, 0xfe, 0x6f, 7 }, &.{ 0xc5, 0xfe, 0x7f, 7 },
        &.{ 0xf2, 0x0f, 0x5e, 7 }, &.{ 0xf3, 0xa4 },          &.{ 0xf2, 0xa6 },
    };
    for ([_]bool{ false, true }) |compat| for (cases) |code| for (0..4) |fault| {
        const pc = 0x11000 - code.len + 1;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(pc, code);
            m.mapData(0x20000, 3, PTE_R | PTE_W);
            // REPNE CMPS must continue after the first comparison before
            // the missing destination page can expose partial progress.
            @memset(m.mapPage(0x20000, PTE_R | PTE_W)[0..16], 0x5a);
            crossRegs(m, pc);
        }
        _ = try expectCrossStep(&ms, 1);
        for (&ms) |*m| {
            crossRegs(m, pc);
            m.regs.rflags |= 0x10000;
            m.regs.interrupt_shadow = 1;
            switch (fault) {
                0 => {
                    m.regs.gpr[state.RDI] = 0x21fff;
                    m.slot(0x22000).* = 0;
                    m.cpu.flushRange(0x22000, 0x23000);
                },
                1 => {
                    m.slot(0x21000).* &= ~PTE_W;
                    m.cpu.flushRange(0x21000, 0x22000);
                },
                2 => {
                    m.regs.gpr[state.RDI] = if (compat) 0x50000 else 0x8000_0000_0000;
                },
                3 => {
                    m.regs.gpr[state.RDI] = 0x21001;
                    m.regs.rflags |= 1 << 18;
                },
                else => unreachable,
            }
        }
        _ = try expectCrossStep(&ms, 1);
        try t.expectEqual(@as(u64, 0), ms[0].regs.rflags & 0x10000);
        try t.expectEqual(@as(u64, 0), ms[0].regs.interrupt_shadow);
        if (fault == 0 and code.len == 2 and (code[0] == 0xf2 or code[0] == 0xf3)) {
            try t.expectEqual(@as(u64, 3), ms[0].regs.gpr[state.RCX]);
            try t.expectEqual(pc, ms[0].regs.rip);
        }
    };
}

test "x64 jit: crossing stores publish modified following code before execution" {
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10fff, &.{ 0xc6, 7, 0xcc, 0x90, 0xcc });
            _ = m.mapPage(0x11000, PTE_R | PTE_W | PTE_X);
            crossRegs(m, 0x11002);
        }
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), try expectCrossStep(&ms, 100));
        for (&ms) |*m| {
            m.cpu.icount = 0;
            crossRegs(m, 0x10fff);
            m.regs.gpr[state.RDI] = 0x11002;
        }
        // Cache the crossing store and restore the original next opcode.
        _ = try expectCrossStep(&ms, 1);
        for (&ms) |*m| {
            try m.cpu.store(u8, 0x11002, 0x90);
            crossRegs(m, 0x10fff);
            m.regs.gpr[state.RDI] = 0x11002;
        }
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), try expectCrossStep(&ms, 10));
        try t.expectEqual(@as(u64, 0x11003), ms[0].regs.rip);
        try t.expectEqual(@as(u64, 3), ms[0].cpu.icount);
    }
}

test "x64 jit: cached crossing scalar FP uses live MXCSR and precise XM faults" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |double| {
        const code = [_]u8{ if (double) 0xf2 else 0xf3, 0x0f, 0x5e, 0xc1 };
        for (1..code.len) |split| {
            const pc = 0x11000 - split;
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                m.code(pc, &code);
                crossRegs(m, pc);
            }
            _ = try expectCrossStep(&ms, 1);
            for ([_]u32{ 0x1f80, 0x1d80, 0x3f80, 0x5f80, 0x7f80, 0x9fc0 }) |mxcsr| {
                for (&ms) |*m| {
                    crossRegs(m, pc);
                    m.regs.mxcsr = mxcsr;
                    m.regs.ymm[0][0] = if (double) 0x3ff0_0000_0000_0000 else 0x3f80_0000;
                    m.regs.ymm[1][0] = 0;
                }
                const before = ms[0].cpu.icount;
                const actual = try expectCrossStep(&ms, 1);
                if (mxcsr == 0x1d80) {
                    try t.expectEqual(@as(u32, kw.KW_EV_FPE), actual);
                    try t.expectEqual(before, ms[0].cpu.icount);
                    try t.expectEqual(pc, ms[0].regs.rip);
                }
            }
        }
    };
}

test "x64 jit: cached crossing instructions preserve SS shadow and TF boundaries" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |popf| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        const code = if (popf) &[_]u8{ 0x66, 0x9d, 0x90 } else &[_]u8{ 0x8e, 0xd0, 0x90 };
        for (&ms) |*m| {
            m.code(0x10fff, code);
            m.setupStack(0x40000);
            crossRegs(m, 0x10fff);
            m.regs.gpr[state.RAX] = 0x2b;
            try m.cpu.store(u16, m.regs.gpr[state.RSP], 0x202);
        }
        _ = try expectCrossStep(&ms, 1);
        var irq: u32 = 1;
        for (&ms) |*m| {
            crossRegs(m, 0x10fff);
            m.regs.gpr[state.RAX] = 0x2b;
            m.regs.rflags |= 0x10000;
            if (popf) {
                try m.cpu.store(u16, m.regs.gpr[state.RSP], 0x302);
            } else {
                m.regs.interrupt_shadow = 1;
                m.cpu.irq_pending = &irq;
            }
        }
        const before = ms[0].cpu.icount;
        // A MOV SS that begins in a shadow sets none: the pending interrupt
        // is taken right after it.
        try t.expectEqual(@as(u32, kw.KW_EV_INTERRUPT), try expectCrossStep(&ms, if (popf) 10 else 1));
        try t.expectEqual(before + 1, ms[0].cpu.icount);
        try t.expectEqual(@as(u64, 0x11001), ms[0].regs.rip);
        try t.expectEqual(@as(u64, 0), ms[0].regs.rflags & 0x10000);
        if (popf) {
            try t.expect(ms[0].regs.rflags & 0x100 != 0);
        } else {
            try t.expectEqual(@as(u64, 0), ms[0].regs.interrupt_shadow);
            // Not in a shadow, the crossing MOV SS sets one and the
            // interrupt waits for the next instruction.
            irq = 0;
            for (&ms) |*m| {
                crossRegs(m, 0x10fff);
                m.regs.gpr[state.RAX] = 0x2b;
            }
            try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), try expectCrossStep(&ms, 1));
            try t.expectEqual(@as(u64, 1), ms[0].regs.interrupt_shadow);
            irq = 1;
            try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), try expectCrossStep(&ms, 1));
            try t.expectEqual(@as(u64, 0), ms[0].regs.interrupt_shadow);
            try t.expectEqual(@as(u32, kw.KW_EV_INTERRUPT), try expectCrossStep(&ms, 1));
        }
    };
}

test "x64 jit: crossing caches survive nursery churn without sharing instruction state" {
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            for (0..24) |i| m.code(0x10ffe + 8192 * i, &.{ 0xb8, @intCast(i), 0, 0, 0 });
            m.cpu.priv.nursery = 256;
            m.cpu.resetCache();
        }
        for (0..4) |round| for (0..24) |i| {
            for (&ms) |*m| crossRegs(m, 0x10ffe + 8192 * i);
            _ = try expectCrossStep(&ms, 1);
            try t.expectEqual(@as(u64, i), ms[0].regs.gpr[state.RAX]);
            if (round == 2) for (&ms) |*m| m.cpu.resetCache();
        };
    }
}

test "x64 jit: cross-page region forms in 64-bit and 32-bit modes" {
    for ([_]bool{ false, true }) |compat| {
        var budgets: [24]u64 = undefined;
        for (0..20) |i| budgets[i] = i + 1;
        budgets[20..].* = .{ 1000, 9999, 10000, 10001 };
        for (budgets) |budget| {
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                m.code(0x10000, &.{
                    0xb8, 0x01, 0x00, 0x00, 0x00,
                    0xba, 0x03, 0x00, 0x00, 0x00,
                    0xe9, 0xf1, 0xff, 0x00, 0x00,
                });
                m.code(0x20000, &.{
                    0xb9, 0x05, 0x00, 0x00, 0x00,
                    0xe9, 0xf6, 0xff, 0xfe, 0xff,
                });
                m.regs.rip = 0x10000;
                for (0..4) |k| m.regs.gpr[k] = 0x1111 * (k + 7);
                if (jc.enabled) m.cpu.priv.jit.grow_threshold = 1;
            }
            const ev_t = ms[0].run(budget);
            const ev_r = ms[1].runRef(budget);
            try expectEqMachines(&ms[0], &ms[1], ev_t, ev_r);
            if (jc.enabled and budget >= 1000) {
                const st = jitStats(&ms[0]);
                try t.expect(st.exit_grows >= 1);
                try t.expect(st.entries < 100);
                try t.expectEqual(@as(u64, 0), st.fails);
            }
        }
    }
}

test "x64 jit: mixed-mode region exits preserve architectural RIP" {
    if (!jc.enabled) return error.SkipZigTest;
    var ms: [2]Machine = .{ try Machine.init(t.allocator, true), try Machine.init(t.allocator, true) };
    defer for (&ms) |*m| m.deinit();
    for (&ms) |*m| {
        m.setupStack(0x40000);
        // A hot near jump in each mode gives the JIT a cross-page region.
        // Far returns themselves hand back to the dispatcher to change CS.
        m.code(0x10000, &.{ 0xe9, 0xfb, 0x0f, 0x00, 0x00 }); // jmp 0x11000
        m.code(0x11000, &.{ 0x40, 0x6a, 0x33, 0x68, 0x00, 0x00, 0x02, 0x00, 0xcb });
        m.code(0x20000, &.{ 0xe9, 0xfb, 0x0f, 0x00, 0x00 }); // jmp 0x21000
        m.code(0x21000, &.{ 0x6a, 0x23, 0x68, 0x00, 0x00, 0x01, 0x00, 0x48, 0xcb });
        m.regs.rip = 0x10000;
        m.cpu.priv.jit.grow_threshold = 1;
    }
    // Nine instructions per round trip. Stop immediately before and after
    // each far return once both near edges have warmed up.
    for ([_]u64{ 900, 4, 1, 3, 1 }, [_]u64{ 0x10000, 0x11008, 0x20000, 0x21007, 0x10000 }, [_]u64{ 1, 1, 0, 0, 1 }) |budget, rip, compat| {
        const compiled = ms[0].run(budget);
        const reference = ms[1].runRef(budget);
        try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), reference);
        try expectEqMachines(&ms[0], &ms[1], compiled, reference);
        try t.expectEqual(rip, ms[0].regs.rip);
        try t.expectEqual(compat, ms[0].regs.is_compat);
    }
    try t.expect(jitStats(&ms[0]).exit_grows > 0);
}

test "x64 jit: flush during compile looks block up again" {
    if (!jc.enabled) return error.SkipZigTest;
    var m = try Machine.init(t.allocator, false);
    defer m.deinit();
    m.code(0x10000, &.{
        0xb8, 0x01, 0x00, 0x00, 0x00,
        0xb9, 0x05, 0x00, 0x00, 0x00,
        0x0f, 0x05,
    });
    m.regs.rip = 0x10000;
    hook = .{ .cpu = m.cpu, .flush_every = 1 };
    defer hook = .{};
    try t.expectEqual(@as(u32, kw.KW_EV_SYSCALL), m.run(100));
    try t.expectEqual(@as(u64, 0x1000c), m.regs.gpr[state.RCX]);
    try t.expectEqual(@as(u64, 3), m.cpu.icount);
    try t.expect(hook.flushes >= 1);
}

test "x64 jit: nursery resets and tenured ring keep running variable-length code" {
    for ([_]u64{ 512, 2048, 8192 }) |ten| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            var buf: [64]u8 = undefined;
            for (0..14) |p| {
                const va = 0x40000 + p * 4096;
                var idx: usize = 0;
                for (0..10) |_| {
                    buf[idx..][0..4].* = .{ 0x48, 0x83, 0xc3, 0x01 };
                    idx += 4;
                }
                const disp: i32 = 4096 - @as(i32, @intCast(idx + 5));
                buf[idx] = 0xe9;
                std.mem.writeInt(i32, buf[idx + 1 ..][0..4], disp, .little);
                idx += 5;
                m.code(va, buf[0..idx]);
            }
            const last = 0x40000 + 14 * 4096;
            const back_disp: i32 = @as(i32, @intCast(@as(i64, 0x40000) - @as(i64, @intCast(last + 9))));
            var tail: [11]u8 = .{
                0x48, 0xff, 0xc9,
                0x0f, 0x85, 0,
                0,    0,    0,
                0x0f, 0x05,
            };
            std.mem.writeInt(i32, tail[5..9], back_disp, .little);
            m.code(last, &tail);
            m.regs.rip = 0x40000;
            m.regs.gpr[state.RCX] = 8;
            m.cpu.priv.nursery = 300;
            m.cpu.priv.ten_mask = ten - 1;
            m.cpu.resetCache();
        }
        const ev_t = ms[0].run(1 << 20);
        const ev_r = ms[1].runRef(1 << 20);
        try expectEqMachines(&ms[0], &ms[1], ev_t, ev_r);
        try t.expectEqual(@as(u32, kw.KW_EV_SYSCALL), ev_t);
        try t.expectEqual(@as(u64, 1120), ms[0].regs.gpr[state.RBX]);
    }
}

fn pushInsn(buf: []u8, pos: *usize, insn: []const u8) void {
    @memcpy(buf[pos.*..][0..insn.len], insn);
    pos.* += insn.len;
}

test "x64 jit: targeted ALU, lazy flags, shifts, imul, cmov, setcc, bmi, stack, fs tls" {
    var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
    defer for (&ms) |*m| m.deinit();
    var prog: [512]u8 = undefined;
    var n: usize = 0;

    pushInsn(&prog, &n, &.{ 0xb8, 0xff, 0xff, 0xff, 0x7f });
    pushInsn(&prog, &n, &.{ 0xbb, 0x02, 0x00, 0x00, 0x00 });
    pushInsn(&prog, &n, &.{ 0x01, 0xd8 });
    pushInsn(&prog, &n, &.{ 0x0f, 0x90, 0xc1 });
    pushInsn(&prog, &n, &.{ 0x48, 0x89, 0xc2 });
    pushInsn(&prog, &n, &.{ 0x48, 0x83, 0xc2, 0x05 });
    pushInsn(&prog, &n, &.{ 0x48, 0x83, 0xda, 0x01 });
    pushInsn(&prog, &n, &.{ 0x48, 0x83, 0xd2, 0x01 });
    pushInsn(&prog, &n, &.{ 0x48, 0xff, 0xc0 });
    pushInsn(&prog, &n, &.{ 0x48, 0xff, 0xc8 });
    pushInsn(&prog, &n, &.{ 0x48, 0xf7, 0xd8 });
    pushInsn(&prog, &n, &.{ 0x48, 0xf7, 0xd0 });
    pushInsn(&prog, &n, &.{ 0x48, 0xc1, 0xe0, 0x03 });
    pushInsn(&prog, &n, &.{ 0x48, 0xc1, 0xf8, 0x01 });
    pushInsn(&prog, &n, &.{ 0x48, 0xd3, 0xe0 });
    pushInsn(&prog, &n, &.{ 0x48, 0x0f, 0xaf, 0xc3 });
    pushInsn(&prog, &n, &.{ 0x48, 0x6b, 0xf0, 0xfd });
    pushInsn(&prog, &n, &.{ 0x48, 0x39, 0xde });
    pushInsn(&prog, &n, &.{ 0x48, 0x0f, 0x4c, 0xc6 });
    pushInsn(&prog, &n, &.{ 0x0f, 0xc8 });
    pushInsn(&prog, &n, &.{ 0xf3, 0x48, 0x0f, 0xb8, 0xc0 });
    pushInsn(&prog, &n, &.{ 0xf3, 0x48, 0x0f, 0xbd, 0xd8 });
    pushInsn(&prog, &n, &.{ 0xf3, 0x48, 0x0f, 0xbc, 0xc8 });
    pushInsn(&prog, &n, &.{ 0xc4, 0xe2, 0xe2, 0xf7, 0xc3 });
    pushInsn(&prog, &n, &.{0x50});
    pushInsn(&prog, &n, &.{0x5f});
    pushInsn(&prog, &n, &.{ 0x64, 0x48, 0x89, 0x04, 0x25, 0x20, 0x00, 0x00, 0x00 });
    pushInsn(&prog, &n, &.{ 0x64, 0x4c, 0x8b, 0x04, 0x25, 0x20, 0x00, 0x00, 0x00 });
    pushInsn(&prog, &n, &.{ 0x0f, 0x05 });

    for (&ms) |*m| {
        m.mapData(0x20000, 1, PTE_R | PTE_W);
        m.setupStack(0x30000);
        m.regs.fs_base = 0x20000;
        m.regs.gpr[state.RCX] = 2;
        m.code(0x10000, prog[0..n]);
        m.regs.rip = 0x10000;
    }
    const ev_t = ms[0].run(1000);
    const ev_r = ms[1].runRef(1000);
    try expectEqMachines(&ms[0], &ms[1], ev_t, ev_r);
    try t.expectEqual(@as(u32, kw.KW_EV_SYSCALL), ev_t);
}

test "x64 jit: targeted SIMD, AVX2, AES-NI, SHA-256" {
    var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
    defer for (&ms) |*m| m.deinit();
    var prog: [512]u8 = undefined;
    var n: usize = 0;

    pushInsn(&prog, &n, &.{ 0xc5, 0xfd, 0x6f, 0x07 });
    pushInsn(&prog, &n, &.{ 0xc5, 0xfd, 0x6f, 0x4f, 0x20 });
    pushInsn(&prog, &n, &.{ 0xc5, 0xfd, 0xfe, 0xd1 });
    pushInsn(&prog, &n, &.{ 0xc5, 0xed, 0xef, 0xd8 });
    pushInsn(&prog, &n, &.{ 0xc4, 0xe2, 0x65, 0x00, 0xe1 });
    pushInsn(&prog, &n, &.{ 0xc5, 0xfd, 0xd7, 0xc4 });
    pushInsn(&prog, &n, &.{ 0x66, 0x0f, 0x38, 0xdc, 0xc1 });
    pushInsn(&prog, &n, &.{ 0x66, 0x0f, 0x38, 0xdd, 0xc1 });
    pushInsn(&prog, &n, &.{ 0x66, 0x0f, 0x38, 0xdb, 0xd0 });
    pushInsn(&prog, &n, &.{ 0x66, 0x0f, 0x38, 0xde, 0xc2 });
    pushInsn(&prog, &n, &.{ 0x66, 0x0f, 0x38, 0xdf, 0xc2 });
    pushInsn(&prog, &n, &.{ 0x0f, 0x38, 0xcc, 0xc1 });
    pushInsn(&prog, &n, &.{ 0x0f, 0x38, 0xcd, 0xc1 });
    pushInsn(&prog, &n, &.{ 0x0f, 0x38, 0xcb, 0xc9 });
    pushInsn(&prog, &n, &.{ 0xc5, 0xfd, 0x7f, 0x4f, 0x40 });
    pushInsn(&prog, &n, &.{ 0xc5, 0xf8, 0x77 });
    pushInsn(&prog, &n, &.{ 0x0f, 0x05 });

    for (&ms) |*m| {
        m.mapData(0x20000, 2, PTE_R | PTE_W);
        const dp = m.bytes((m.slot(0x20000).* >> 10) << 12);
        for (0..64) |i| dp[i] = @truncate(i * 13 + 7);
        m.regs.gpr[state.RDI] = 0x20000;
        m.code(0x10000, prog[0..n]);
        m.regs.rip = 0x10000;
    }
    const ev_t = ms[0].run(1000);
    const ev_r = ms[1].runRef(1000);
    try expectEqMachines(&ms[0], &ms[1], ev_t, ev_r);
    try t.expectEqual(@as(u32, kw.KW_EV_SYSCALL), ev_t);
}

fn genRandomProgram(r: std.Random, buf: []u8, code_va: u64, data_va: u64, is_compat: bool) usize {
    var pos: usize = 0;
    const n_steps: usize = 20 + r.uintLessThan(usize, 24);
    for (0..n_steps) |_| {
        if (pos + 24 >= buf.len) break;
        const d: u8 = @intCast(r.uintLessThan(u32, if (is_compat) 7 else 14));
        const s: u8 = @intCast(r.uintLessThan(u32, if (is_compat) 7 else 14));
        const d_lo = d & 7;
        const s_lo = s & 7;
        const rex_w: u8 = if (is_compat) 0 else @intFromBool(r.boolean());
        const rex: u8 = 0x40 | (rex_w << 3) | ((s >> 3) << 2) | (d >> 3);
        const modrm: u8 = 0xc0 | (s_lo << 3) | d_lo;

        switch (r.uintLessThan(u32, 19)) {
            0 => {
                const opk: u8 = @intCast(r.uintLessThan(u32, 8));
                const opc: u8 = (opk << 3) | 1;
                if (!is_compat and (rex != 0x40)) {
                    buf[pos] = rex;
                    pos += 1;
                }
                buf[pos] = opc;
                buf[pos + 1] = modrm;
                pos += 2;
            },
            1 => {
                const opk: u8 = @intCast(r.uintLessThan(u32, 8));
                if (!is_compat and (rex_w != 0 or d >= 8)) {
                    buf[pos] = 0x40 | (rex_w << 3) | (d >> 3);
                    pos += 1;
                }
                buf[pos] = 0x83;
                buf[pos + 1] = 0xc0 | (opk << 3) | d_lo;
                buf[pos + 2] = r.int(u8);
                pos += 3;
            },
            2 => {
                if (!is_compat and (rex_w != 0 or d >= 8)) {
                    buf[pos] = 0x40 | (rex_w << 3) | (d >> 3);
                    pos += 1;
                }
                buf[pos] = 0xb8 | d_lo;
                std.mem.writeInt(u32, buf[pos + 1 ..][0..4], r.int(u32), .little);
                pos += 5;
                if (rex_w != 0) {
                    buf[pos - 5] = 0x40 | (d >> 3);
                }
            },
            3 => {
                const sub: u8 = switch (r.uintLessThan(u32, 3)) {
                    0 => 4,
                    1 => 5,
                    else => 7,
                };
                if (!is_compat and (rex_w != 0 or d >= 8)) {
                    buf[pos] = 0x40 | (rex_w << 3) | (d >> 3);
                    pos += 1;
                }
                buf[pos] = 0xc1;
                buf[pos + 1] = 0xc0 | (sub << 3) | d_lo;
                buf[pos + 2] = @intCast(r.uintLessThan(u32, 40));
                pos += 3;
            },
            4 => {
                if (!is_compat and (rex_w != 0 or d >= 8 or s >= 8)) {
                    buf[pos] = 0x40 | (rex_w << 3) | ((d >> 3) << 2) | (s >> 3);
                    pos += 1;
                }
                buf[pos] = 0x0f;
                buf[pos + 1] = 0xaf;
                buf[pos + 2] = 0xc0 | (d_lo << 3) | s_lo;
                pos += 3;
            },
            5 => {
                const cc: u8 = @intCast(r.uintLessThan(u32, 16));
                if (!is_compat and (rex_w != 0 or d >= 8 or s >= 8)) {
                    buf[pos] = 0x40 | (rex_w << 3) | ((d >> 3) << 2) | (s >> 3);
                    pos += 1;
                }
                buf[pos] = 0x0f;
                buf[pos + 1] = 0x40 | cc;
                buf[pos + 2] = 0xc0 | (d_lo << 3) | s_lo;
                pos += 3;
            },
            6 => {
                const cc: u8 = @intCast(r.uintLessThan(u32, 16));
                if (!is_compat and d >= 8) {
                    buf[pos] = 0x40 | (d >> 3);
                    pos += 1;
                }
                buf[pos] = 0x0f;
                buf[pos + 1] = 0x90 | cc;
                buf[pos + 2] = 0xc0 | d_lo;
                pos += 3;
            },
            7 => {
                const is_dec: u8 = @intFromBool(r.boolean());
                if (!is_compat and (rex_w != 0 or d >= 8)) {
                    buf[pos] = 0x40 | (rex_w << 3) | (d >> 3);
                    pos += 1;
                }
                buf[pos] = 0xff;
                buf[pos + 1] = 0xc0 | (is_dec << 3) | d_lo;
                pos += 2;
            },
            8 => {
                if (!is_compat and (rex_w != 0 or d >= 8)) {
                    buf[pos] = 0x40 | (rex_w << 3) | (d >> 3);
                    pos += 1;
                }
                buf[pos] = 0xf7;
                buf[pos + 1] = 0xd0 | (if (r.boolean()) @as(u8, 8) else @as(u8, 0)) | d_lo;
                pos += 2;
            },
            9 => {
                const base_reg: u8 = 7;
                const off_imm: u32 = @intCast(r.uintLessThan(u32, 64) * 8);
                if (!is_compat) {
                    buf[pos] = 0x40 | (rex_w << 3) | ((d >> 3) << 2);
                    pos += 1;
                }
                buf[pos] = if (r.boolean()) 0x8b else 0x89;
                buf[pos + 1] = 0x80 | (d_lo << 3) | base_reg;
                std.mem.writeInt(i32, buf[pos + 2 ..][0..4], @intCast(off_imm), .little);
                pos += 6;
            },
            10 => {
                const xd: u8 = @intCast(r.uintLessThan(u32, if (is_compat) 8 else 16));
                const xs: u8 = @intCast(r.uintLessThan(u32, if (is_compat) 8 else 16));
                const op_b: u8 = switch (r.uintLessThan(u32, 5)) {
                    0 => 0xfe,
                    1 => 0xef,
                    2 => 0x76,
                    3 => 0xda,
                    else => 0xf8,
                };
                buf[pos] = 0x66;
                pos += 1;
                if (!is_compat and (xd >= 8 or xs >= 8)) {
                    buf[pos] = 0x40 | ((xd >> 3) << 2) | (xs >> 3);
                    pos += 1;
                }
                buf[pos] = 0x0f;
                buf[pos + 1] = op_b;
                buf[pos + 2] = 0xc0 | ((xd & 7) << 3) | (xs & 7);
                pos += 3;
            },
            11 => {
                buf[pos] = 0x50 | d_lo;
                buf[pos + 1] = 0x58 | s_lo;
                pos += 2;
            },
            12 => {
                const cc: u8 = @intCast(r.uintLessThan(u32, 16));
                buf[pos] = 0x70 | cc;
                buf[pos + 1] = 0x03;
                buf[pos + 2] = 0x83;
                buf[pos + 3] = 0xc0 | d_lo;
                buf[pos + 4] = 0x17;
                pos += 5;
            },
            13 => {
                buf[pos] = 0x0f;
                buf[pos + 1] = 0xc8 | d_lo;
                pos += 2;
            },
            14 => {
                if (is_compat) {
                    buf[pos] = 0x90;
                    pos += 1;
                } else {
                    const xd: u8 = @intCast(r.uintLessThan(u32, 8));
                    const xs: u8 = @intCast(r.uintLessThan(u32, 8));
                    buf[pos..][0..5].* = .{ 0xc5, 0xfd ^ (xs << 3), 0xfe, 0xc0 | (xd << 3) | xs, 0x90 };
                    pos += 5;
                }
            },
            15 => {
                // XSAVEC or XRSTOR [rdi + 0x400], RFBM whatever EAX holds
                const enc: [3]u8 = if (r.boolean()) .{ 0x0f, 0xc7, 0xa7 } else .{ 0x0f, 0xae, 0xaf };
                buf[pos..][0..7].* = enc ++ [4]u8{ 0, 4, 0, 0 };
                pos += 7;
            },
            16 => {
                // push rcx; push rdi; lea rsi, [rdi + d8]; mov ecx, count;
                // [std]; [rep] movs/stos; cld; pop rdi; pop rcx
                buf[pos..][0..2].* = .{ 0x51, 0x57 };
                pos += 2;
                if (!is_compat) {
                    buf[pos] = 0x48;
                    pos += 1;
                }
                const count: u8 = if (r.boolean()) r.int(u8) else r.uintLessThan(u8, 9);
                buf[pos..][0..8].* = .{ 0x8d, 0x77, r.int(u8), 0xb9, count, 0, 0, 0 };
                pos += 8;
                if (r.uintLessThan(u32, 5) == 0) {
                    buf[pos] = 0xfd;
                    pos += 1;
                }
                if (r.uintLessThan(u32, 4) != 0) {
                    buf[pos] = 0xf3;
                    pos += 1;
                }
                if (r.uintLessThan(u32, 4) == 0) {
                    buf[pos] = 0x66;
                    pos += 1;
                }
                if (rex_w != 0) {
                    buf[pos] = 0x48;
                    pos += 1;
                }
                buf[pos..][0..4].* = .{ ([_]u8{ 0xa4, 0xa5, 0xaa, 0xab })[r.uintLessThan(usize, 4)], 0xfc, 0x5f, 0x59 };
                pos += 4;
            },
            17 => {
                // [cmp;] ROL, ROR, SHL, SHR or SAR of a byte or word, in a
                // register or [rdi + d8], by an immediate, 1 or CL
                if (r.boolean()) {
                    buf[pos..][0..2].* = .{ 0x39, modrm };
                    pos += 2;
                }
                const wide: u8 = @intFromBool(r.boolean());
                if (wide != 0) {
                    buf[pos] = 0x66;
                    pos += 1;
                }
                const in_mem = r.boolean();
                if (!is_compat and !in_mem and (d >= 8 or r.boolean())) {
                    buf[pos] = 0x40 | (d >> 3);
                    pos += 1;
                }
                const kind = ([_]u8{ 0, 1, 4, 5, 7 })[r.uintLessThan(usize, 5)] << 3;
                const form = ([_]u8{ 0xc0, 0xd0, 0xd2 })[r.uintLessThan(usize, 3)];
                buf[pos] = form | wide;
                buf[pos + 1] = if (in_mem) 0x47 | kind else 0xc0 | kind | d_lo;
                pos += 2;
                if (in_mem) {
                    buf[pos] = r.uintLessThan(u8, 128);
                    pos += 1;
                }
                if (form == 0xc0) {
                    buf[pos] = r.uintLessThan(u8, 40);
                    pos += 1;
                }
            },
            else => {
                if (!is_compat) {
                    buf[pos] = 0x48;
                    pos += 1;
                }
                buf[pos..][0..3].* = .{ 0x85, modrm, 0x90 };
                pos += 3;
            },
        }
        if (pos + 24 >= buf.len) break;
        _ = .{ code_va, data_va };
    }

    if (pos + 16 < buf.len) {
        buf[pos..][0..11].* = .{
            0x83, 0xe9,                                                      0x01,
            0x75, @bitCast(@as(i8, -@as(i8, @intCast(@min(pos + 5, 110))))), 0x0f,
            0x05, 0x90,                                                      0x90,
            0x90, 0x90,
        };
        if (is_compat) {
            buf[pos + 5] = 0xcd;
            buf[pos + 6] = 0x80;
        }
        if (pos > 105) {
            buf[pos + 3] = 0x90;
            buf[pos + 4] = 0x90;
        }
        pos += 7;
    }
    return pos;
}

test "x64 jit: regression edge cases (shift-1 OF, sbb signed Jcc, generic loop end, head load before add)" {
    const cases = [_]struct {
        code: []const u8,
        rcx: u64 = 1,
        rdx: u64 = 0,
        rdi_val: u64 = 0x1234,
        flags: u64 = 0x202,
    }{
        .{ .code = &.{ 0xb8, 0x00, 0x00, 0x00, 0x40, 0xd1, 0xe0, 0x0f, 0x90, 0xc3, 0x7c, 0x02, 0xfe, 0xc3, 0x7e, 0x01, 0x90, 0x0f, 0x05 } },
        .{ .code = &.{ 0xb8, 0xff, 0xff, 0xff, 0x7f, 0xd1, 0xe8, 0x0f, 0x90, 0xc3, 0x7f, 0x02, 0xfe, 0xc3, 0x0f, 0x05 } },
        .{ .code = &.{ 0xb8, 0x05, 0x00, 0x00, 0x00, 0x19, 0xc0, 0x7c, 0x02, 0xfe, 0xc3, 0x7e, 0x02, 0xfe, 0xc2, 0x0f, 0x05 }, .flags = 0x203 },
        .{ .code = &.{ 0xb8, 0x01, 0x00, 0x00, 0x00, 0xe2, 0xfe, 0xe3, 0x02, 0xeb, 0x02, 0x0f, 0x05 }, .rcx = 4 },
        .{ .code = &.{ 0x48, 0x8b, 0x07, 0x48, 0x83, 0xc0, 0x05, 0x48, 0xff, 0xc9, 0x75, 0xf4, 0x0f, 0x05 }, .rcx = 5 },
    };

    for (cases) |tc| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.mapData(0x20000, 1, PTE_R | PTE_W);
            const dp = m.bytes((m.slot(0x20000).* >> 10) << 12);
            std.mem.writeInt(u64, dp[0..8], tc.rdi_val, .little);
            m.setupStack(0x30000);
            m.regs.gpr[state.RDI] = 0x20000;
            m.regs.gpr[state.RCX] = tc.rcx;
            m.regs.gpr[state.RDX] = tc.rdx;
            m.regs.rflags = tc.flags;
            m.code(0x10000, tc.code);
            m.regs.rip = 0x10000;
        }
        const ev_t = ms[0].run(1000);
        const ev_r = ms[1].runRef(1000);
        try expectEqMachines(&ms[0], &ms[1], ev_t, ev_r);
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    }
}

test "x64 jit: ROL/ROR counts, flag preservation, lazy inputs and CL destination alias" {
    const values = [_]u64{ 0, 1, 0xffff_ffff_ffff_ffff, 0x8000_0000_0000_0001, 0xffff_ffff_8000_0000, 0x1234_5678_9abc_def0 };
    const counts = [_]u8{ 0, 1, 2, 31, 32, 33, 63, 64, 65, 127, 128, 255 };
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for ([_]u8{ 32, 64 }) |width| {
            if (compat and width == 64) continue;
            for ([_]u8{ 0, 1 }) |direction| for ([_]u8{ 0, 1 }) |dst| for ([_]bool{ false, true }) |cl| for ([_]bool{ false, true }) |lazy| for (counts) |count| {
                var bytes: [16]u8 = undefined;
                var n: usize = 0;
                if (lazy) {
                    // ADD edx,ebx makes SZAP lazy before the partial flag writer.
                    bytes[n..][0..2].* = .{ 0x01, 0xda };
                    n += 2;
                }
                if (width == 64) {
                    bytes[n] = 0x48;
                    n += 1;
                }
                bytes[n] = if (cl) 0xd3 else 0xc1;
                bytes[n + 1] = 0xc0 | (direction << 3) | dst;
                n += 2;
                if (!cl) {
                    bytes[n] = count;
                    n += 1;
                }
                bytes[n] = 0xcc;
                n += 1;
                for (&ms) |*m| m.code(0x10000, bytes[0..n]);
                for (values) |value| for ([_]u64{ 0x202, 0xad7 }) |flags| {
                    for (&ms) |*m| {
                        var regs: Regs = .{};
                        // Retain the mode's segment caches established by init.
                        if (compat) {
                            regs = m.regs;
                            regs.gpr = @splat(0);
                        }
                        regs.rip = 0x10000;
                        regs.rflags = flags;
                        regs.gpr[state.RBX] = 0x7fff_ffff;
                        regs.gpr[state.RDX] = 1;
                        regs.gpr[state.RCX] = count;
                        regs.gpr[dst] = if (cl and dst == state.RCX) (value & ~@as(u64, 255)) | count else value;
                        m.regs = regs;
                    }
                    const a = ms[0].run(100);
                    const b = ms[1].runRef(100);
                    try expectEqMachines(&ms[0], &ms[1], a, b);
                };
            };
        }
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    }
}

test "x64 jit: byte and word ALU preserve partial registers and every condition" {
    const values = [_]u64{ 0, 1, 0xf, 0x10, 0x7f, 0x80, 0xff, 0x100, 0x7fff, 0x8000, 0xffff, 0xffff_ffff_ffff_ffff };
    const Form = enum { rr, reverse, group, accumulator, test_rr, test_group, test_accumulator, signed_group };
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        const initial = ms[0].regs;
        for ([_]u8{ 8, 16 }) |width| for (0..8) |operation| for (std.enums.values(Form)) |form| {
            if (@intFromEnum(form) >= @intFromEnum(Form.test_rr) and form != .signed_group and operation != 0) continue;
            if (form == .signed_group and width == 8) continue;
            for ([_]u8{ 0, 4, 7 }) |raw_dst| for ([_]bool{ false, true }) |rex| {
                if (rex and (compat or width == 16)) continue;
                for (values) |rhs| {
                    var code: [128]u8 = undefined;
                    var n: usize = 0;
                    if (width == 16) {
                        code[n] = 0x66;
                        n += 1;
                    }
                    if (rex) {
                        code[n] = 0x40;
                        n += 1;
                    }
                    const op: u8 = @intCast(operation << 3);
                    const wide: u8 = @intFromBool(width == 16);
                    switch (form) {
                        .rr, .reverse => {
                            code[n] = op | wide | (if (form == .reverse) @as(u8, 2) else 0);
                            // REX changes AH/BH to SPL/DIL. Exercise both
                            // operand directions and an aliased accumulator.
                            code[n + 1] = 0xc0 | raw_dst;
                            n += 2;
                        },
                        .group, .signed_group => {
                            code[n] = if (form == .signed_group) 0x83 else 0x80 | wide;
                            code[n + 1] = 0xc0 | op | raw_dst;
                            n += 2;
                        },
                        .accumulator => {
                            code[n] = op | 4 | wide;
                            n += 1;
                        },
                        .test_rr => {
                            code[n] = 0x84 | wide;
                            code[n + 1] = 0xc0 | raw_dst;
                            n += 2;
                        },
                        .test_group => {
                            code[n] = 0xf6 | wide;
                            code[n + 1] = 0xc0 | raw_dst;
                            n += 2;
                        },
                        .test_accumulator => {
                            code[n] = 0xa8 | wide;
                            n += 1;
                        },
                    }
                    if (form != .rr and form != .reverse and form != .test_rr) {
                        code[n] = @truncate(rhs);
                        n += 1;
                        if (width == 16 and form != .signed_group) {
                            code[n] = @truncate(rhs >> 8);
                            n += 1;
                        }
                    }
                    // Snapshot every condition without changing flags or
                    // GPRs, so the ALU result remains visible at the exit.
                    for (0..16) |cc| {
                        code[n..][0..4].* = .{ 0x0f, @as(u8, 0x90) + @as(u8, @intCast(cc)), 0x46, @intCast(cc) };
                        n += 4;
                    }
                    code[n] = 0xcc;
                    n += 1;
                    for (&ms) |*m| {
                        m.mapData(0x20000, 1, PTE_R | PTE_W);
                        m.code(0x10000, code[0..n]);
                    }
                    const key = @as(u64, 0x10000) | (@as(u64, @intFromBool(compat)) << 63);
                    const block = try ms[0].cpu.lookupIn(tier.Blocks, key);
                    const decoded = ms[0].cpu.opArena(@import("../ops.zig").Op)[ms[0].cpu.opIndex(block.op)];
                    try t.expect(decoded.h == .alu_rr or decoded.h == .alu_ri or decoded.h == .test_rr or decoded.h == .test_ri);
                    for (values) |lhs| for ([_]u64{ 0x202, 0xad7 }) |flags| {
                        for (&ms) |*m| {
                            m.regs = initial;
                            m.regs.rip = 0x10000;
                            m.regs.rflags = flags;
                            m.regs.gpr = @splat(0x1234_5678_abcd_0000 | lhs);
                            m.regs.gpr[state.RAX] = 0xfedc_ba98_7654_0000 | rhs;
                            m.regs.gpr[state.RSI] = 0x20000;
                        }
                        const a = ms[0].run(100);
                        const b = ms[1].runRef(100);
                        try expectEqMachines(&ms[0], &ms[1], a, b);
                    };
                }
            };
        };
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    }
}

test "x64 jit: narrow lazy ALU conditions and carry chains" {
    const pairs = [_][2]u64{ .{ 0, 0 }, .{ 0x7f, 1 }, .{ 0x80, 0xff }, .{ 0x7fff, 1 }, .{ 0x8000, 0xffff }, .{ 0xffff, 1 } };
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        const initial = ms[0].regs;
        for ([_]u8{ 8, 16 }) |width| for (0..8) |operation| for (0..16) |cc| {
            var code: [16]u8 = undefined;
            var n: usize = 0;
            if (width == 16) {
                code[n] = 0x66;
                n += 1;
            }
            code[n] = @as(u8, @intCast(operation << 3)) | @as(u8, @intFromBool(width == 16));
            code[n + 1] = 0xc8; // op al/ax, cl/cx
            n += 2;
            code[n..][0..3].* = .{ 0x0f, 0x90 + @as(u8, @intCast(cc)), 0xc2 }; // setcc dl
            n += 3;
            // ADC/SBB consume the lazy carry after each condition check.
            code[n..][0..4].* = .{ 0x10, 0xdb, 0x18, 0xff }; // adc bl,bl; sbb bh,bh
            n += 4;
            code[n] = 0xcc;
            n += 1;
            for (&ms) |*m| m.code(0x10000, code[0..n]);
            for (pairs) |pair| for ([_]u64{ 0x202, 0xad7 }) |flags| {
                for (&ms) |*m| {
                    m.regs = initial;
                    m.regs.rip = 0x10000;
                    m.regs.rflags = flags;
                    m.regs.gpr[state.RAX] = 0xabcd_1234_5678_0000 | pair[0];
                    m.regs.gpr[state.RCX] = 0x9876_abcd_4321_0000 | pair[1];
                    m.regs.gpr[state.RBX] = 0x1234_5678_9abc_ffff;
                }
                const a = ms[0].run(100);
                const b = ms[1].runRef(100);
                expectEqMachines(&ms[0], &ms[1], a, b) catch |err| {
                    std.debug.print("narrow mode={} width={} op={} cc={} pair={x}/{x} flags={x}\n", .{ compat, width, operation, cc, pair[0], pair[1], flags });
                    return err;
                };
            };
        };
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    }
}

test "x64 jit: byte and word shifts preserve partial aliases and masked counts" {
    const Form = enum { immediate, one, cl };
    const counts = [_]u8{ 0, 1, 2, 7, 8, 9, 15, 16, 17, 31, 32, 33, 63, 64, 255 };
    const values = [_]u64{ 0, 1, 0x7f, 0x80, 0xff, 0x7fff, 0x8000, 0xffff };
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        const initial = ms[0].regs;
        for ([_]u8{ 8, 16 }) |width| for ([_]u8{ 0, 1, 4, 5, 6, 7 }) |kind| for (std.enums.values(Form)) |form| for (counts) |count| {
            if (form == .one and count != 1) continue;
            for ([_]u8{ 0, 1, 4, 7 }) |dst| for ([_]u8{ 0, 0x40, 0x41 }) |rex_byte| {
                const rex = rex_byte != 0;
                if (rex and (compat or (width == 16 and rex_byte == 0x40))) continue;
                var code: [8]u8 = undefined;
                var n: usize = 0;
                if (width == 16) {
                    code[n] = 0x66;
                    n += 1;
                }
                if (rex) {
                    code[n] = rex_byte;
                    n += 1;
                }
                code[n] = (switch (form) {
                    .immediate => @as(u8, 0xc0),
                    .one => 0xd0,
                    .cl => 0xd2,
                }) | @as(u8, @intFromBool(width == 16));
                code[n + 1] = 0xc0 | (kind << 3) | dst;
                n += 2;
                if (form == .immediate) {
                    code[n] = count;
                    n += 1;
                }
                code[n] = 0xcc;
                n += 1;
                for (&ms) |*m| m.code(0x10000, code[0..n]);
                const block = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
                const op = ms[0].cpu.opArena(@import("../ops.zig").Op)[ms[0].cpu.opIndex(block.op)];
                if (form != .cl and count & 31 == 0) {
                    try t.expectEqual(@import("../ops.zig").H.nop, op.h);
                } else {
                    try t.expectEqual(if (form == .cl) @import("../ops.zig").H.shift_rc else .shift_ri, op.h);
                    try t.expectEqual(width, op.sz);
                }
                const high = width == 8 and !rex and dst >= 4;
                const slot = if (high) dst - 4 else dst + (if (rex_byte & 1 != 0) @as(u8, 8) else 0);
                const shift: u6 = if (high) 8 else 0;
                const mask: u64 = if (width == 8) 0xff else 0xffff;
                for (values) |value| for ([_]u64{ 0x246, 0xad7 }) |flags| {
                    for (&ms) |*m| {
                        m.regs = initial;
                        m.regs.rip = 0x10000;
                        m.regs.rflags = flags;
                        m.regs.gpr = @splat(0x1234_5678_9abc_def0);
                        m.regs.gpr[slot] = (m.regs.gpr[slot] & ~(mask << shift)) | ((value & mask) << shift);
                        if (form == .cl) m.regs.gpr[state.RCX] = (m.regs.gpr[state.RCX] & ~@as(u64, 0xff)) | count;
                    }
                    const a = ms[0].run(100);
                    const b = ms[1].runRef(100);
                    expectEqMachines(&ms[0], &ms[1], a, b) catch |err| {
                        std.debug.print("narrow shift compat={} width={} kind={} form={s} count={} dst={} rex={x} value={x} flags={x}\n", .{ compat, width, kind, @tagName(form), count, dst, rex_byte, value, flags });
                        return err;
                    };
                };
            };
        };
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    }
}

test "x64 jit: narrow shift lazy flags feed every condition and carry chain" {
    const values = [_]u64{ 0, 1, 0x7f, 0x80, 0x7fff, 0x8000, 0xffff };
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        const initial = ms[0].regs;
        for ([_]u8{ 8, 16 }) |width| for ([_]u8{ 0, 1, 4, 5, 6, 7 }) |kind| for ([_]bool{ false, true }) |cl| for ([_]u8{ 0, 1, 2, 8, 16, 31, 32, 255 }) |count| for (0..16) |cc| {
            var code: [24]u8 = undefined;
            code[0..2].* = .{ 0x01, 0xda }; // preceding lazy ADD survives a zero count or rotate
            var n: usize = 2;
            if (width == 16) {
                code[n] = 0x66;
                n += 1;
            }
            code[n] = (if (cl) @as(u8, 0xd2) else 0xc0) | @as(u8, @intFromBool(width == 16));
            code[n + 1] = 0xc0 | (kind << 3) | (if (width == 8) @as(u8, 4) else 0); // AH or AX
            n += 2;
            if (!cl) {
                code[n] = count;
                n += 1;
            }
            code[n..][0..7].* = .{ 0x70 + @as(u8, @intCast(cc)), 5, 0xbf, 0xef, 0xbe, 0xad, 0xde };
            n += 7;
            code[n..][0..5].* = .{ 0x10, 0xdb, 0x18, 0xff, 0xcc }; // ADC BL,BL; SBB BH,BH; INT3
            n += 5;
            for (&ms) |*m| m.code(0x10000, code[0..n]);
            for (values) |value| {
                for (&ms) |*m| {
                    m.regs = initial;
                    m.regs.rip = 0x10000;
                    m.regs.rflags = 0xad7;
                    m.regs.gpr[state.RAX] = if (width == 8) 0x1234_5678_abcd_00ef | ((value & 0xff) << 8) else 0x1234_5678_abcd_0000 | value;
                    m.regs.gpr[state.RBX] = if (value & 1 == 0) 0xffff_ffff else 0;
                    m.regs.gpr[state.RDX] = 1;
                    m.regs.gpr[state.RCX] = count;
                }
                const a = ms[0].run(100);
                const b = ms[1].runRef(100);
                expectEqMachines(&ms[0], &ms[1], a, b) catch |err| {
                    std.debug.print("shift flags compat={} width={} kind={} cl={} count={} cc={} value={x}\n", .{ compat, width, kind, cl, count, cc, value });
                    return err;
                };
            }
        };
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    }
}

test "x64 jit: memory ALU and TEST preserve widths, high bytes and carry" {
    const values = [_]u64{ 0, 1, 0x7f, 0x80, 0xff, 0x7fff, 0x8000, 0xffff, 0x7fff_ffff, 0x8000_0000, 0x8000_0000_0000_0000, 0xffff_ffff_ffff_ffff };
    const Form = enum { mem_reg, reg_mem, immediate, short_immediate, test_reg, test_immediate };
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        const initial = ms[0].regs;
        for (&ms) |*m| m.mapData(0x20000, 1, PTE_R | PTE_W);
        for ([_]u8{ 8, 16, 32, 64 }) |width| {
            if (compat and width == 64) continue;
            for (std.enums.values(Form)) |form| for (0..8) |operation| {
                if ((form == .test_reg or form == .test_immediate) and operation != 0) continue;
                if (form == .short_immediate and width == 8) continue;
                for ([_]u64{ 0, 1, 0x81, 0xffff_ffff_ffff_ffff }) |rhs| {
                    var code: [32]u8 = undefined;
                    var n: usize = 0;
                    if (width == 16) {
                        code[n] = 0x66;
                        n += 1;
                    }
                    if (width == 64) {
                        code[n] = 0x48;
                        n += 1;
                    }
                    const reg: u8 = if (width == 8) 4 else 1; // AH, or CX/ECX/RCX
                    const op: u8 = @intCast(operation << 3);
                    const wide: u8 = @intFromBool(width != 8);
                    const immediate = form == .immediate or form == .short_immediate or form == .test_immediate;
                    code[n] = switch (form) {
                        .mem_reg => op | wide,
                        .reg_mem => op | wide | 2,
                        .immediate => 0x80 | wide,
                        .short_immediate => 0x83,
                        .test_reg => 0x84 | wide,
                        .test_immediate => 0xf6 | wide,
                    };
                    code[n + 1] = 0x47 | (if (immediate) (if (form == .test_immediate) @as(u8, 0) else op) else reg << 3);
                    code[n + 2] = 8; // [rdi+8]
                    n += 3;
                    if (immediate) {
                        const bytes: usize = if (width == 8 or form == .short_immediate) 1 else if (width == 16) 2 else 4;
                        for (0..bytes) |i| code[n + i] = @truncate(rhs >> @as(u6, @intCast(i * 8)));
                        n += bytes;
                    }
                    code[n] = 0xcc;
                    n += 1;
                    for (&ms) |*m| m.code(0x10000, code[0..n]);
                    const key = @as(u64, 0x10000) | (@as(u64, @intFromBool(compat)) << 63);
                    const block = try ms[0].cpu.lookupIn(tier.Blocks, key);
                    const decoded = ms[0].cpu.opArena(@import("../ops.zig").Op)[ms[0].cpu.opIndex(block.op)];
                    try t.expectEqual(if (form == .reg_mem) @import("../ops.zig").H.alu_m else .alu_mem, decoded.h);
                    for (values) |lhs| for ([_]u64{ 0x202, 0xad7 }) |flags| {
                        for (&ms) |*m| {
                            m.regs = initial;
                            m.regs.rip = 0x10000;
                            m.regs.rflags = flags;
                            m.regs.gpr[state.RDI] = 0x20000;
                            m.regs.gpr[state.RAX] = 0x1234_5678_abcd_00ef | ((rhs & 0xff) << 8);
                            m.regs.gpr[state.RCX] = rhs;
                            const data = m.bytes((m.slot(0x20000).* >> 10) << 12);
                            @memset(data, 0xa5);
                            std.mem.writeInt(u64, data[8..16], lhs, .little);
                        }
                        const a = ms[0].run(100);
                        const b = ms[1].runRef(100);
                        expectEqMachines(&ms[0], &ms[1], a, b) catch |err| {
                            std.debug.print("memory ALU compat={} width={} form={s} op={} lhs={x} rhs={x} flags={x}\n", .{ compat, width, @tagName(form), operation, lhs, rhs, flags });
                            return err;
                        };
                    };
                }
            };
        }
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    }
}

test "x64 jit: memory ALU faults preserve preceding lazy flags and all bytes" {
    for ([_]bool{ false, true }) |compat| for ([_]u8{ 8, 16, 32, 64 }) |width| {
        if (compat and width == 64) continue;
        for (0..9) |operation| for ([_]bool{ false, true }) |immediate| for (0..12) |scenario| {
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                const high = scenario == 10 and !compat;
                const base: u64 = if (high) 0x0000_8000_0000_0000 else 0x20000;
                const data = m.mapPage(base, PTE_R | PTE_W);
                @memset(data, 0x81);
                if (scenario == 4 or scenario == 5) {
                    const next = m.mapPage(base + 4096, PTE_R | (if (scenario == 5) PTE_W else 0));
                    @memset(next, 0x7f);
                }
                if (scenario == 1 or scenario == 7) m.slot(base).* &= ~PTE_W;
                const stack = scenario == 8 or scenario == 11;
                var code: [32]u8 = undefined;
                code[0..2].* = .{ 0x01, 0xda }; // lazy ADD flags must survive any later fault
                var n: usize = 2;
                if (width == 16) {
                    code[n] = 0x66;
                    n += 1;
                }
                if (width == 64) {
                    code[n] = 0x48;
                    n += 1;
                }
                const wide: u8 = @intFromBool(width != 8);
                const test_only = operation == 8;
                code[n] = if (test_only) (if (immediate) @as(u8, 0xf6) else 0x84) | wide else if (immediate) 0x80 | wide else @as(u8, @intCast(operation << 3)) | wide;
                code[n + 1] = (if (stack) @as(u8, 0x45) else 0x47) | (if (immediate) (if (test_only) @as(u8, 0) else @as(u8, @intCast(operation << 3))) else 8);
                code[n + 2] = 0; // [rbp+0] selects SS; [rdi+0] selects DS
                n += 3;
                if (immediate) {
                    const bytes: usize = if (width == 8) 1 else if (width == 16) 2 else 4;
                    @memset(code[n..][0..bytes], 0xff);
                    n += bytes;
                }
                code[n] = 0xcc;
                m.code(0x10000, code[0 .. n + 1]);
                const addr = base + switch (scenario) {
                    2 => @as(u64, 4096),
                    3, 4, 5 => 4095,
                    6, 7 => 1,
                    else => 0,
                };
                m.regs.rip = 0x10000;
                m.regs.rflags = 0xad7 | (if (scenario == 6 or scenario == 7) @as(u64, 0x40000) else 0);
                m.regs.gpr[state.RDI] = addr;
                m.regs.gpr[state.RBP] = addr;
                m.regs.gpr[state.RBX] = 0xffff_ffff;
                m.regs.gpr[state.RDX] = 1;
                m.regs.gpr[state.RCX] = 0xffff_ffff_ffff_ffff;
                if (compat and scenario == 8) m.regs.seg_attr[2] &= ~@as(u32, 0x200);
                if (compat and scenario == 9) m.regs.seg_limit[3] = 0x1ffff;
                if (compat and scenario == 11) m.regs.seg_attr[2] = 0;
                if (high) _ = try m.cpu.load(u64, base); // A64-valid, x86-noncanonical warm translation
            }
            const a = ms[0].run(100);
            const b = ms[1].runRef(100);
            expectEqMachines(&ms[0], &ms[1], a, b) catch |err| {
                std.debug.print("memory ALU fault compat={} width={} op={} immediate={} scenario={}\n", .{ compat, width, operation, immediate, scenario });
                return err;
            };
            if (a == kw.KW_EV_FAULT) {
                const expected: u32 = if (operation < 7) kw.KW_ACCESS_WRITE else kw.KW_ACCESS_READ;
                try t.expectEqual(expected, ms[0].cpu.ev.access);
                try t.expectEqual(expected, ms[1].cpu.ev.access);
            }
            if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        };
    };
}

test "x64 jit: ALU read-modify-write page faults report write access" {
    const cases = [_]struct { bytes: []const u8, writing: bool }{
        .{ .bytes = &.{ 0x01, 0x07 }, .writing = true },
        .{ .bytes = &.{ 0x10, 0x07 }, .writing = true },
        .{ .bytes = &.{ 0x66, 0x19, 0x07 }, .writing = true },
        .{ .bytes = &.{ 0x83, 0x07, 1 }, .writing = true },
        .{ .bytes = &.{ 0xf0, 0x83, 0x07, 1 }, .writing = true },
        .{ .bytes = &.{ 0xf0, 0x11, 0x07 }, .writing = true },
        .{ .bytes = &.{ 0x03, 0x07 }, .writing = false },
        .{ .bytes = &.{ 0x39, 0x07 }, .writing = false },
        .{ .bytes = &.{ 0x83, 0x3f, 1 }, .writing = false },
        .{ .bytes = &.{ 0xf7, 0x07, 1, 0, 0, 0 }, .writing = false },
    };
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |reference| for (cases) |tc| for ([_]bool{ false, true }) |cross_page| {
        // A byte operand cannot cross a page; use the wholly absent case.
        if (cross_page and tc.bytes[0] == 0x10) continue;
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        if (cross_page) m.mapData(0x20000, 1, PTE_R | PTE_W);
        m.code(0x10000, tc.bytes);
        m.regs.rip = 0x10000;
        m.regs.rflags = 0xad7;
        m.regs.gpr[state.RDI] = if (cross_page) 0x20fff else 0x20000;
        const before = m.regs;
        try t.expectEqual(@as(u32, kw.KW_EV_FAULT), if (reference) m.runRef(1) else m.run(1));
        try t.expectEqual(@as(u32, if (tc.writing) kw.KW_ACCESS_WRITE else kw.KW_ACCESS_READ), m.cpu.ev.access);
        try t.expectEqual(@as(u64, if (cross_page) 0x21000 else 0x20000), m.cpu.ev.addr);
        try t.expectEqualDeep(before, m.regs);
        try t.expectEqual(@as(u64, 0), m.cpu.icount);
    };
}

test "x64 jit: memory ALU addressing preserves relative PCs, aliases and signed immediates" {
    const Op = @import("../ops.zig").Op;
    const H = @import("../ops.zig").H;
    const cases = [_]struct { bytes: []const u8, pc: u64 = 0x10000, base: u64 = 0x1fff8, compat: ?bool = null, fs: u64 = 0, kind: H = .alu_mem }{
        .{ .bytes = &.{ 0x83, 0x05, 0xf9, 0xff, 0x00, 0x00, 0x81 }, .compat = false }, // positive RIP displacement
        .{ .bytes = &.{ 0x83, 0x05, 0xf9, 0xff, 0xfe, 0xff, 0x81 }, .pc = 0x30000, .compat = false },
        .{ .bytes = &.{ 0x83, 0x05, 0x00, 0x00, 0x02, 0x00, 0x81 }, .compat = true }, // absolute disp32
        .{ .bytes = &.{ 0x83, 0x05, 0x00, 0x00, 0x02, 0x00, 0x81 }, .pc = 0xffff_fff0, .compat = true },
        .{ .bytes = &.{ 0x81, 0x84, 0x8f, 0x00, 0x00, 0x00, 0x00, 0x34, 0x12, 0x00, 0x80 } }, // base + index*4, imm32
        .{ .bytes = &.{ 0x48, 0x81, 0x84, 0x8f, 0x00, 0x00, 0x00, 0x00, 0x34, 0x12, 0x00, 0x80 }, .compat = false }, // sign-extended imm32
        .{ .bytes = &.{ 0x81, 0x04, 0x25, 0x00, 0x00, 0x02, 0x00, 0xff, 0xff, 0xff, 0xff } }, // no-base SIB
        .{ .bytes = &.{ 0x67, 0x83, 0x47, 0x08, 0x81 }, .base = 0xffff_ffff_0001_fff8, .compat = false },
        .{ .bytes = &.{ 0x67, 0x83, 0x05, 0xf8, 0xff, 0x00, 0x00, 0x81 }, .compat = false }, // EIP-relative
        .{ .bytes = &.{ 0x64, 0x83, 0x47, 0xf8, 0x81 }, .base = 0x10008, .fs = 0x10000, .compat = false },
        .{ .bytes = &.{ 0x00, 0x67, 0x08 } }, // AH
        .{ .bytes = &.{ 0x40, 0x00, 0x67, 0x08 }, .compat = false }, // SPL with REX
        .{ .bytes = &.{ 0x01, 0x7f, 0x08 } }, // source aliases address base
        .{ .bytes = &.{ 0x03, 0x7f, 0x08 }, .kind = .alu_m }, // destination aliases address base
        .{ .bytes = &.{ 0x66, 0x3b, 0x7f, 0x08 }, .kind = .alu_m },
        .{ .bytes = &.{ 0xf0, 0x83, 0x47, 0x08, 0x01 }, .kind = if (!state.smp) .alu_mem else if (@import("../ops.zig").atomic_ops) .atomic else .generic }, // LOCK: the unlocked form on one CPU
    };
    for ([_]bool{ false, true }) |compat| for (cases) |tc| {
        if (tc.compat != null and tc.compat.? != compat) continue;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            const data = m.mapPage(0x20000, PTE_R | PTE_W);
            std.mem.writeInt(u64, data[0..8], 0x8000_0000_ffff_ffff, .little);
            m.code(tc.pc, tc.bytes);
            m.code(tc.pc + tc.bytes.len, &.{0xcc});
            m.regs.rip = tc.pc;
            m.regs.rflags = 0xad7;
            m.regs.gpr[state.RAX] = 0x1234_5678_abcd_80ef;
            m.regs.gpr[state.RDI] = tc.base;
            m.regs.gpr[state.RCX] = 2;
            m.regs.gpr[state.RSP] = 0x1234_80;
            m.regs.fs_base = tc.fs;
        }
        const block = try ms[0].cpu.lookupIn(tier.Blocks, tc.pc | (@as(u64, @intFromBool(compat)) << 63));
        const decoded = ms[0].cpu.opArena(Op)[ms[0].cpu.opIndex(block.op)];
        try t.expectEqual(tc.kind, decoded.h);
        const a = ms[0].run(100);
        const b = ms[1].runRef(100);
        try expectEqMachines(&ms[0], &ms[1], a, b);
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    };
}

test "x64 jit: memory ALU code writes end the current block and invalidate cached targets" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |same_block| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            if (same_block) {
                m.code(0x10000, &.{ 0x80, 0x07, 0x01, 0xb8, 0x01, 0x00, 0x00, 0x00, 0xcc });
                m.slot(0x10000).* |= PTE_W;
                m.regs.gpr[state.RDI] = 0x10004;
            } else {
                m.code(0x18000, &.{ 0xb8, 0x01, 0x00, 0x00, 0x00, 0xcc });
                m.slot(0x18000).* |= PTE_W;
                m.code(0x10000, &.{ 0x80, 0x07, 0x01, 0xe9, 0xf8, 0x7f, 0x00, 0x00 });
                m.regs.gpr[state.RDI] = 0x18001;
            }
            m.regs.rflags = 0xad7;
        }
        if (!same_block) {
            for (&ms) |*m| m.regs.rip = 0x18000;
            const a = ms[0].run(100);
            const b = ms[1].runRef(100);
            try expectEqMachines(&ms[0], &ms[1], a, b);
        }
        for (&ms) |*m| m.regs.rip = 0x10000;
        const a = ms[0].run(100);
        const b = ms[1].runRef(100);
        try expectEqMachines(&ms[0], &ms[1], a, b);
        try t.expectEqual(@as(u64, 2), ms[0].regs.gpr[state.RAX]);
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    };
}

test "x64 jit: memory-source ALU preserves aliases, carry and fault state" {
    for ([_]bool{ false, true }) |compat| for ([_]u8{ 32, 64 }) |width| {
        if (compat and width == 64) continue;
        for (0..8) |operation| for (0..6) |scenario| {
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                m.mapData(0x20000, 1, PTE_R | PTE_W);
                const data = m.bytes((m.slot(0x20000).* >> 10) << 12);
                @memset(data, 0xff);
                var bytes: [16]u8 = undefined;
                // Lazy ADD flags must be available to ADC/SBB, and must
                // survive a fault in any of the eight memory-source ops.
                bytes[0..2].* = .{ 0x01, 0xda };
                var n: usize = 2;
                if (width == 64) {
                    bytes[n] = 0x48;
                    n += 1;
                }
                bytes[n] = 0x03 + @as(u8, @intCast(operation)) * 8;
                bytes[n + 1] = if (scenario == 5) 0x3f else 0x07; // dst==base (RDI), or RAX
                bytes[n + 2] = 0xcc;
                m.code(0x10000, bytes[0 .. n + 3]);
                m.regs.rip = 0x10000;
                m.regs.rflags = 0x202 | (if (scenario == 4) @as(u64, 0x40000) else 0);
                m.regs.gpr[state.RAX] = 0xffff_ffff_8000_0000;
                m.regs.gpr[state.RBX] = 0xffff_ffff;
                m.regs.gpr[state.RDX] = 1;
                m.regs.gpr[state.RDI] = switch (scenario) {
                    1 => 0x20fff, // straddles into an unmapped page
                    2 => 0x21000, // first byte unmapped
                    3 => if (compat) 0xffff_fffd else 0x0000_7fff_ffff_fffd,
                    4 => 0x20001, // AC fault with otherwise valid pages
                    else => 0x20000,
                };
            }
            const a = ms[0].run(100);
            const b = ms[1].runRef(100);
            try expectEqMachines(&ms[0], &ms[1], a, b);
            if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        };
    };
}

test "x64 jit: indirect memory branches preserve source, target and stack fault priority" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |call| for (0..8) |scenario| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.mapData(0x20000, 1, PTE_R | PTE_W);
            m.setupStack(0x40000);
            m.code(0x18000, &.{0xcc});
            const stack_source = scenario == 5 or scenario == 7;
            const bytes: []const u8 = if (stack_source)
                (if (call) &.{ 0x01, 0xda, 0xff, 0x14, 0x24 } else &.{ 0x01, 0xda, 0xff, 0x24, 0x24 })
            else
                (if (call) &.{ 0x01, 0xda, 0xff, 0x17 } else &.{ 0x01, 0xda, 0xff, 0x27 });
            m.code(0x10000, bytes);
            m.regs.rip = 0x10000;
            m.regs.rflags = 0xad7 | (if (scenario == 6) @as(u64, 0x40000) else 0);
            m.regs.gpr[state.RBX] = 0xffff_ffff;
            m.regs.gpr[state.RDX] = 1;
            m.regs.gpr[state.RDI] = switch (scenario) {
                1 => 0x21000,
                2 => 0x20fff,
                6 => 0x20001,
                else => 0x20000,
            };
            const target: u64 = if (scenario == 3 and !compat) 0x0000_8000_0000_0000 else 0x18000;
            const va = if (stack_source) m.regs.gpr[state.RSP] else m.regs.gpr[state.RDI];
            if (scenario != 1 and scenario != 2) {
                const page = m.bytes((m.slot(va).* >> 10) << 12);
                const at: usize = @intCast(va & 0xfff);
                if (compat) std.mem.writeInt(u32, page[at..][0..4], @truncate(target), .little) else std.mem.writeInt(u64, page[at..][0..8], target, .little);
            }
            if (scenario == 3 and compat) m.regs.seg_limit[1] = 0x17fff;
            if (scenario == 4) m.slot(m.regs.gpr[state.RSP]).* &= ~PTE_W;
            if (scenario == 7 and compat) m.regs.seg_attr[2] = 0;
        }
        const a = ms[0].run(100);
        const b = ms[1].runRef(100);
        try expectEqMachines(&ms[0], &ms[1], a, b);
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    };
}

test "x64 jit: compatibility indirect targets honor CS limits before stack changes" {
    const cases = [_][]const u8{ &.{ 0xff, 0xe0 }, &.{ 0xff, 0xd0 }, &.{ 0xff, 0x27 }, &.{ 0xff, 0x17 }, &.{0xc3} };
    for (cases) |code| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, true), try Machine.init(t.allocator, true) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.mapData(0x20000, 1, PTE_R | PTE_W);
            m.setupStack(0x40000);
            m.code(0x18000, &.{0xcc});
            m.code(0x10000, code);
            for ([_]u64{ 0x20000, m.regs.gpr[state.RSP] }) |va| {
                const page = m.bytes((m.slot(va).* >> 10) << 12);
                std.mem.writeInt(u32, page[@as(usize, @intCast(va & 0xfff))..][0..4], 0x18000, .little);
            }
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RAX] = 0x18000;
            m.regs.gpr[state.RDI] = 0x20000;
            m.regs.seg_limit[1] = 0x17fff;
        }
        const a = ms[0].run(100);
        const b = ms[1].runRef(100);
        try expectEqMachines(&ms[0], &ms[1], a, b);
    }
}

const ByteReader = struct {
    buf: []const u8,
    pos: usize = 0,

    pub fn next(self: *ByteReader) @import("../decode.zig").DecodeError!u8 {
        if (self.pos >= self.buf.len) return error.CrossPage;
        self.pos += 1;
        return self.buf[self.pos - 1];
    }

    pub fn peek(self: *ByteReader) @import("../decode.zig").DecodeError!u8 {
        if (self.pos >= self.buf.len) return error.CrossPage;
        return self.buf[self.pos];
    }
};

fn genericOf(bytes: []const u8, compat: bool) !?struct { op: @import("../ops.zig").Op, insn: @import("../decode.zig").Insn } {
    const dec = @import("../decode.zig");
    const xops = @import("../ops.zig");
    var rd: ByteReader = .{ .buf = bytes };
    const insn = dec.decode(&rd, compat) catch return null;
    const o = xops.decode(insn, 0x10000, 0, 0, std.math.maxInt(u64)).op;
    if (o.h != .generic) return null;
    if (xops.unpackGeneric(o, &insn.raw)) |u| {
        inline for (@typeInfo(dec.Insn).@"struct".fields) |f| {
            try t.expect(std.meta.eql(@field(u, f.name), @field(insn, f.name)));
        }
    }
    return .{ .op = o, .insn = insn };
}

test "x64 jit: generic ops carry their decode exactly" {
    const xops = @import("../ops.zig");
    // Frequent generic forms: x87, IMUL/MUL with memory, INC/PUSH m, SSE
    // conversions and compares, VEX, a 64-bit moffs.
    const common = [_][]const u8{
        &.{ 0xd9, 0xc0 },                         &.{ 0xdd, 0x05, 0x78, 0x56, 0x34, 0x12 },
        &.{ 0xde, 0xc9 },                         &.{ 0xd9, 0x45, 0xf8 },
        &.{ 0xdb, 0x6c, 0x24, 0x10 },             &.{ 0xdf, 0xe0 },
        &.{ 0xdd, 0x9c, 0x24, 0x00, 0x01, 0x00, 0x00 },
        &.{ 0x0f, 0xaf, 0x44, 0x24, 0x08 },       &.{ 0xf7, 0xe1 },
        &.{ 0xf7, 0x64, 0x24, 0x04 },             &.{ 0xff, 0x00 },
        &.{ 0xff, 0x74, 0x24, 0x04 },             &.{ 0x6b, 0x04, 0x24, 0x05 },
        &.{ 0xf2, 0x0f, 0x51, 0xc1 },             &.{ 0x66, 0x0f, 0x2e, 0xc1 },
        &.{ 0xf3, 0x0f, 0x2c, 0xc1 },             &.{ 0xc5, 0xf8, 0x77 },
        &.{ 0x48, 0xa1, 1, 2, 3, 4, 5, 6, 7, 8 },
    };
    for (common) |bytes| {
        for ([_]bool{ false, true }) |compat| {
            if (compat and bytes[0] == 0x48) continue;
            const g = (try genericOf(bytes, compat)) orelse continue;
            if (xops.unpackGeneric(g.op, &g.insn.raw) == null) {
                std.debug.print("not packed: {x} compat={}\n", .{ bytes, compat });
                return error.TestUnexpectedResult;
            }
        }
    }
    // Random bytes: whatever is packed unpacks to the decoder's result.
    var prng = std.Random.DefaultPrng.init(7);
    const r = prng.random();
    var packed_n: usize = 0;
    var generic_n: usize = 0;
    for (0..20000) |_| {
        var buf: [15]u8 = undefined;
        r.bytes(&buf);
        const g = (try genericOf(&buf, r.boolean())) orelse continue;
        generic_n += 1;
        if (xops.unpackGeneric(g.op, &g.insn.raw) != null) packed_n += 1;
    }
    try t.expect(packed_n * 10 >= generic_n * 9);
}

test "x64 jit: regression for exact and rounded x87 stores in the same block" {
    for ([_]bool{ false, true }) |wide| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            // fld tbyte [rbx]; fstp dword/qword [rbx+16]; jmp start
            m.code(0x10000, &.{ 0xdb, 0x2b, if (wide) 0xdd else 0xd9, 0x5b, 16, 0xeb, 0xf9 });
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RBX] = 0x20000;
        }
        for (0..4) |rm| {
            // The last two round up to infinity in the single and the double format.
            const values = [_]struct { u64, u16 }{
                .{ 0x8000000000000000, 0x3fff }, .{ 0x8000000000000001, 0x3fff }, .{ 0xffffffffffffffff, 0x3fff },
                .{ 0, 0x8000 },                  .{ 0xffffffffffffffff, 0x407e }, .{ 0xffffffffffffffff, 0x43fe },
            };
            for (values) |value| {
                for (&ms) |*m| {
                    const data = m.mapPage(0x20000, PTE_R | PTE_W);
                    std.mem.writeInt(u64, data[0..8], value[0], .little);
                    std.mem.writeInt(u16, data[8..10], value[1], .little);
                    m.regs.fpu_cw = 0x37f | (@as(u16, @intCast(rm)) << 10);
                    m.regs.fpu_sw = 0;
                }
                const budget = 3 * 256;
                const ev = ms[0].run(budget);
                try expectEqMachines(&ms[0], &ms[1], ev, ms[1].runRef(budget));
                const a = ms[0].mapPage(0x20000, PTE_R);
                const b = ms[1].mapPage(0x20000, PTE_R);
                try t.expectEqualSlices(u8, b[16..24], a[16..24]);
            }
        }
        if (jc.enabled) try t.expect(jitStats(&ms[0]).entries != 0);
    }
}

test "x64 jit: x87 generic ops keep lazy flags and registers around the call" {
    // Each case follows a lazy ADD (which also writes RDX, still unspilled)
    // and precedes flag and register consumers, in a three-iteration loop.
    const x87 = [_][]const u8{
        &.{ 0xdd, 0x03 }, // fld qword [rbx]
        &.{ 0xdd, 0x04, 0x13 }, // fld qword [rbx+rdx]
        &.{ 0xdb, 0x43, 0x08 }, // fild dword [rbx+8]
        &.{ 0xdd, 0x5b, 0x10 }, // fstp qword [rbx+16]
        &.{ 0xd9, 0x73, 0x20 }, // fnstenv [rbx+32]
        &.{ 0xdb, 0xf1 }, // fcomi st0, st1
        &.{ 0xdf, 0xe9 }, // fucomip st0, st1
        &.{ 0xdf, 0xe0 }, // fnstsw ax
        &.{ 0xda, 0xc1 }, // fcmovb st0, st1
        &.{ 0xdb, 0xd1 }, // fcmovnbe st0, st1
        &.{ 0xd9, 0xc9 }, // fxch st1
        &.{ 0xde, 0xc1 }, // faddp st1, st0
        &.{ 0x67, 0xdd, 0x07 }, // fld qword [bx] (compat) / [ebx] (64-bit)
    };
    for ([_]bool{ false, true }) |compat| for (x87) |op| for (0..3) |scenario| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        var code: [64]u8 = undefined;
        var n: usize = 0;
        const head = [_]u8{ 0xd9, 0xe8, 0xd9, 0xee, 0x01, 0xca }; // fld1; fldz; add edx, ecx
        @memcpy(code[n..][0..head.len], &head);
        n += head.len;
        @memcpy(code[n..][0..op.len], op);
        n += op.len;
        // setb al; sete cl; adc esi, edx; mov [rbx+64], esi; dec edi; jnz start
        const tail = [_]u8{ 0x0f, 0x92, 0xc0, 0x0f, 0x94, 0xc1, 0x11, 0xd6, 0x89, 0x73, 0x40, 0xff, 0xcf };
        @memcpy(code[n..][0..tail.len], &tail);
        n += tail.len;
        code[n] = 0x75;
        code[n + 1] = @bitCast(@as(i8, @intCast(-@as(isize, @intCast(n + 2)))));
        code[n + 2] = 0xcc;
        n += 3;
        for (&ms) |*m| {
            const data = m.mapPage(0x20000, PTE_R | PTE_W);
            for (0..64) |i| std.mem.writeInt(u64, data[i * 8 ..][0..8], @bitCast(@as(f64, @floatFromInt(i)) * 1.5 - 7.0), .little);
            m.setupStack(0x40000);
            m.code(0x10000, code[0..n]);
            m.regs.rip = 0x10000;
            m.regs.rflags = 0x2d7;
            m.regs.gpr[state.RBX] = if (scenario == 1) 0x30000 else 0x20000;
            // scenario 2: the first iterations run, then RDX walks off the page
            m.regs.gpr[state.RDX] = if (scenario == 2) 0xf00 else 8;
            m.regs.gpr[state.RCX] = if (scenario == 2) 0x40 else 0xffff_fff8;
            m.regs.gpr[state.RSI] = 0x1234;
            m.regs.gpr[state.RDI] = 3;
            m.regs.gpr[state.RAX] = 0x5555_5555;
        }
        const a = ms[0].run(1000);
        const b = ms[1].runRef(1000);
        expectEqMachines(&ms[0], &ms[1], a, b) catch |err| {
            std.debug.print("x87 generic compat={} op={x} scenario={}\n", .{ compat, op, scenario });
            return err;
        };
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    };
}

test "x64 jit: segment overrides and the compatibility flat-segment guard" {
    // compat: DS and SS accesses (with redundant DS/SS prefixes), non-redundant
    // DS/ES prefixes (reference executor), GS loads and read-modify-writes, a
    // DS load from DI in the middle, a stack-memory loop counter.
    const compat_code = [_]u8{
        0x8b, 0x03, // mov eax, [ebx]
        0x89, 0x44, 0x24, 0x04, // mov [esp+4], eax
        0x8b, 0x4d, 0x08, // mov ecx, [ebp+8]
        0x36, 0x8b, 0x54, 0x24, 0x08, // mov edx, ss:[esp+8]
        0x3e, 0x8b, 0x53, 0x04, // mov edx, ds:[ebx+4]
        0x3e, 0x03, 0x55, 0x08, // add edx, ds:[ebp+8]
        0x26, 0x03, 0x53, 0x04, // add edx, es:[ebx+4]
        0x65, 0x8b, 0x73, 0x14, // mov esi, gs:[ebx+0x14]
        0x65, 0x01, 0x33, // add gs:[ebx], esi
        0x89, 0x04, 0xbb, // mov [ebx+edi*4], eax
        0x8e, 0xdf, // mov ds, di
        0x8b, 0x43, 0x08, // mov eax, [ebx+8]
        0x83, 0x2c, 0x24, 0x01, // sub dword [esp], 1
        0x75, 0xd1, // jnz start
        0xcc,
    };
    // 64-bit: GS and FS, ignored ES/CS/SS/DS prefixes, an R12 index.
    const long_code = [_]u8{
        0x65, 0x48, 0x8b, 0x43, 0x14, // mov rax, gs:[rbx+0x14]
        0x65, 0x48, 0x8b, 0x13, // mov rdx, gs:[rbx]
        0x65, 0x48, 0x01, 0x43, 0x08, // add gs:[rbx+8], rax
        0x64, 0x48, 0x8b, 0x4b, 0x10, // mov rcx, fs:[rbx+16]
        0x26, 0x48, 0x8b, 0x33, // mov rsi, es:[rbx]
        0x2e, 0x48, 0x89, 0x73, 0x18, // mov cs:[rbx+24], rsi
        0x36, 0x48, 0x03, 0x7c, 0x24, 0x08, // add rdi, ss:[rsp+8]
        0x4a, 0x8b, 0x04, 0xa3, // mov rax, [rbx+r12*4]
        0x48, 0x83, 0x2c, 0x24, 0x01, // sub qword [rsp], 1
        0x75, 0xd3, // jnz start
        0xcc,
    };
    for ([_]bool{ true, false }) |compat| {
        const code: []const u8 = if (compat) &compat_code else &long_code;
        for (0..9) |variant| {
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                const data = m.mapPage(0x20000, PTE_R | PTE_W);
                for (0..512) |i| std.mem.writeInt(u64, data[i * 8 ..][0..8], 0x0101_0101_0000_0003 *% (i + 1), .little);
                m.setupStack(0x40000);
                m.code(0x10000, code);
            }
            // Variant 0 compiles; later runs reuse the code under a changed state.
            for ([_]usize{ 0, variant }) |v| {
                for (&ms) |*m| {
                    m.regs.rip = 0x10000;
                    m.regs.gpr[state.RSP] = 0x40000 - 256;
                    std.mem.writeInt(u64, m.mapPage(0x3f000, PTE_R | PTE_W)[0xf00..][0..8], 3, .little);
                    m.regs.gpr[state.RBX] = 0x20000;
                    m.regs.gpr[state.RBP] = 0x40000 - 256;
                    m.regs.gpr[state.RDI] = if (v == 1) 0 else 0x2b;
                    m.regs.gpr[12] = 5;
                    m.regs.gs_base = 0x100;
                    m.regs.fs_base = 0x200;
                    if (compat) {
                        _ = @import("../segment.zig").load(&m.regs, 3, 0x2b);
                        _ = @import("../segment.zig").load(&m.regs, 2, 0x2b);
                        m.regs.seg_attr[5] = 0x00cf_f300;
                        m.regs.seg_limit[5] = 0xffff_ffff;
                        switch (v) {
                            2 => m.regs.seg_base[3] = 0x100,
                            3 => m.regs.seg_limit[3] = 0x20003,
                            4 => m.regs.seg_limit[2] = 0x3fe00,
                            5 => m.regs.seg_limit[5] = 0x10,
                            6 => m.regs.seg_attr[2] &= ~@as(u32, 0x200),
                            7 => m.regs.seg_attr[3] &= ~@as(u32, 0x200),
                            8 => m.regs.seg_attr[2] = 0,
                            else => {},
                        }
                    } else if (v == 2) m.regs.gs_base = 0x8000_0000_0000;
                }
                const a = ms[0].run(1000);
                const b = ms[1].runRef(1000);
                expectEqMachines(&ms[0], &ms[1], a, b) catch |err| {
                    std.debug.print("segment guard compat={} variant={}\n", .{ compat, v });
                    return err;
                };
                if (v == 0) try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
                if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
            }
        }
    }
}

test "x64 jit: alignment checking follows AC set or cleared inside compiled code" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |set| for ([_]bool{ false, true }) |ac_first| {
        var code: [40]u8 = undefined;
        var n: usize = 0;
        const head = [_]u8{ 0x8b, 0x43, 0x01, 0x9c }; // mov eax, [rbx+1]; pushf
        @memcpy(code[n..][0..head.len], &head);
        n += head.len;
        const flip = if (set) [_]u8{ 0x81, 0x0c, 0x24, 0x00, 0x00, 0x04, 0x00 } else [_]u8{ 0x81, 0x24, 0x24, 0xff, 0xff, 0xfb, 0xff };
        @memcpy(code[n..][0..flip.len], &flip);
        n += flip.len;
        const tail = [_]u8{ 0x9d, 0x8b, 0x4b, 0x01, 0x66, 0x89, 0x53, 0x03, 0xff, 0xcf, 0x75 }; // popf; mov ecx, [rbx+1]; mov [rbx+3], dx; dec edi; jnz
        @memcpy(code[n..][0..tail.len], &tail);
        n += tail.len;
        code[n] = @bitCast(@as(i8, @intCast(-@as(isize, @intCast(n + 1)))));
        code[n + 1] = 0xcc;
        n += 2;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            _ = m.mapPage(0x20000, PTE_R | PTE_W);
            m.setupStack(0x40000);
            m.code(0x10000, code[0..n]);
        }
        // A first run compiles with AC clear; the second starts with AC as given.
        for ([_]bool{ false, ac_first }) |ac| {
            for (&ms) |*m| {
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RSP] = 0x40000 - 256;
                m.regs.gpr[state.RBX] = 0x20000;
                m.regs.gpr[state.RDI] = 3;
                m.regs.rflags = 0x202 | (if (ac) @as(u64, 0x40000) else 0);
            }
            const a = ms[0].run(1000);
            const b = ms[1].runRef(1000);
            expectEqMachines(&ms[0], &ms[1], a, b) catch |err| {
                std.debug.print("AC compat={} set={} ac={}\n", .{ compat, set, ac });
                return err;
            };
            if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        }
    };
}

/// What a loop of `expectChecksFollow` runs between two accesses: a load of
/// state that the checks of compiled code and of the decoded tier's fast
/// path assume (state.Priv.easy_seg).
const CheckLoad = enum { popf, iret, mov_ds, pop_ds, lds, mov_es, les, mov_ss, pop_ss, lss, jmp_far, ret_far, compat_call };

/// The loop reads iteration ESI's selector (u16 at 0x20000, far pointer at
/// 0x20400) or flags (0x20800) through GS, loads it by `load`, accesses DS,
/// SS and ES aligned and not, and runs EDI times.
fn checkLoop(buf: []u8, load: CheckLoad, compat: bool) usize {
    const base: u32 = 0x10000;
    var n: usize = 0;
    // mov eax, gs:[rbp+rsi*4+0x800]; mov dx, gs:[rbp+rsi*2]
    pushInsn(buf, &n, &.{ 0x65, 0x8b, 0x84, 0xb5, 0x00, 0x08, 0x00, 0x00, 0x65, 0x66, 0x8b, 0x54, 0x75, 0x00 });
    switch (load) {
        .popf => pushInsn(buf, &n, &.{ 0x50, 0x9d }),
        .iret => {
            // (rsp in rcx, 64-bit IRET pops SS:RSP too) push flags, CS, target
            if (!compat) pushInsn(buf, &n, &.{ 0x48, 0x89, 0xe1, 0x6a, 0x2b, 0x51 });
            pushInsn(buf, &n, &.{ 0x50, 0x6a, if (compat) 0x23 else 0x33, 0x68 });
            const after = base + @as(u32, @intCast(n)) + 4 + (if (compat) @as(u32, 1) else 2);
            pushInsn(buf, &n, &std.mem.toBytes(after));
            pushInsn(buf, &n, if (compat) &.{0xcf} else &.{ 0x48, 0xcf });
        },
        .mov_ds => pushInsn(buf, &n, &.{ 0x8e, 0xda }),
        .mov_es => pushInsn(buf, &n, &.{ 0x8e, 0xc2 }),
        .mov_ss => pushInsn(buf, &n, &.{ 0x8e, 0xd2 }),
        .pop_ds => pushInsn(buf, &n, &.{ 0x52, 0x1f }),
        .pop_ss => pushInsn(buf, &n, &.{ 0x52, 0x17 }),
        .lds => pushInsn(buf, &n, &.{ 0x65, 0xc5, 0x8c, 0xf5, 0x00, 0x04, 0x00, 0x00 }),
        .les => pushInsn(buf, &n, &.{ 0x65, 0xc4, 0x8c, 0xf5, 0x00, 0x04, 0x00, 0x00 }),
        .lss => pushInsn(buf, &n, &.{ 0x65, 0x0f, 0xb2, 0x8c, 0xf5, 0x00, 0x04, 0x00, 0x00 }),
        .jmp_far => pushInsn(buf, &n, &.{ 0x65, 0xff, 0xac, 0xf5, 0x00, 0x04, 0x00, 0x00 }),
        .ret_far => {
            pushInsn(buf, &n, &.{ 0x52, 0x68 });
            const after = base + @as(u32, @intCast(n)) + 5;
            pushInsn(buf, &n, &std.mem.toBytes(after));
            pushInsn(buf, &n, &.{0xcb});
        },
        .compat_call => {
            // mov ds, edx; push 0x23; push target; retfq
            pushInsn(buf, &n, &.{ 0x8e, 0xda, 0x6a, 0x23, 0x68 });
            const target = base + @as(u32, @intCast(n)) + 6;
            pushInsn(buf, &n, &std.mem.toBytes(target));
            pushInsn(buf, &n, &.{ 0x48, 0xcb });
            // (32-bit) mov eax, [ebx]; mov [ebx+9], eax; jmp 0x33:after
            pushInsn(buf, &n, &.{ 0x8b, 0x03, 0x89, 0x43, 0x09, 0xea });
            const after = base + @as(u32, @intCast(n)) + 6;
            pushInsn(buf, &n, &std.mem.toBytes(after));
            pushInsn(buf, &n, &.{ 0x33, 0x00 });
        },
    }
    // (the instruction a shadow covers) nop; mov eax, [rbx]; add [rbx+4], eax
    pushInsn(buf, &n, &.{ 0x90, 0x8b, 0x03, 0x01, 0x43, 0x04 });
    // push rax; pop rcx; mov ecx, [rbx+9]; mov [rbx+0x11], cx
    pushInsn(buf, &n, &.{ 0x50, 0x59, 0x8b, 0x4b, 0x09, 0x66, 0x89, 0x4b, 0x11 });
    // mov eax, es:[rbx+0x20]; test al, al; jns +0 (taken); add [rsp-8], ecx
    pushInsn(buf, &n, &.{ 0x26, 0x8b, 0x43, 0x20, 0x84, 0xc0, 0x79, 0x00, 0x01, 0x4c, 0x24, 0xf8 });
    // movdqu xmm0, [rbx]; add esi, 1; sub edi, 1; jnz; int3
    pushInsn(buf, &n, &.{ 0xf3, 0x0f, 0x6f, 0x03, 0x83, 0xc6, 0x01, 0x83, 0xef, 0x01, 0x0f, 0x85 });
    pushInsn(buf, &n, &std.mem.toBytes(-@as(i32, @intCast(n + 4))));
    pushInsn(buf, &n, &.{0xcc});
    return n;
}

const checks_n = 48;

fn setupChecks(m: *Machine, code: []const u8, load: CheckLoad, sel: u16, flat_sel: u16) void {
    const compat = m.regs.is_compat != 0;
    const table = m.mapPage(0x20000, PTE_R | PTE_W);
    const far_pc: ?usize = if (load == .jmp_far) std.mem.indexOf(u8, code, &.{ 0x65, 0xff, 0xac }).? + 8 else null;
    for (0..checks_n) |i| {
        // Loaded for iterations 12 to 15 and 30.
        const odd = (i >= 12 and i < 16) or i == 30;
        std.mem.writeInt(u16, table[i * 2 ..][0..2], if (odd) sel else flat_sel, .little);
        std.mem.writeInt(u32, table[0x400 + i * 8 ..][0..4], if (far_pc) |o| 0x10000 + @as(u32, @intCast(o)) else 0x55, .little);
        std.mem.writeInt(u16, table[0x404 + i * 8 ..][0..2], if (odd) sel else flat_sel, .little);
        std.mem.writeInt(u32, table[0x800 + i * 4 ..][0..4], if (odd) 0x40a02 else 0x202, .little);
    }
    const data = m.mapPage(0x21000, PTE_R | PTE_W);
    for (0..1024) |i| std.mem.writeInt(u32, data[i * 4 ..][0..4], 0x0101_0103 *% @as(u32, @intCast(i + 1)), .little);
    m.setupStack(0x40000);
    m.code(0x10000, code);
    m.regs.rip = 0x10000;
    m.regs.gpr[state.RSP] = 0x40000 - 0x400;
    m.regs.gpr[state.RBP] = 0x20000;
    m.regs.gpr[state.RBX] = 0x21000;
    m.regs.gpr[state.RSI] = 0;
    m.regs.gpr[state.RDI] = checks_n;
    // set_thread_area's descriptors: a limit inside the data, a base, and a
    // read-only one; or, for CS, code with a limit past and inside the loop.
    m.regs.tls_base = .{ 0, 0x100, 0 };
    m.regs.tls_limit = .{ 0x21007, 0xfffff, 0xfffff };
    m.regs.tls_flags = .{ 0x8000_0041, 0x8000_0051, 0x8000_0059 };
    if (load == .jmp_far or load == .ret_far) {
        m.regs.tls_base = .{ 0, 0, 0 };
        m.regs.tls_limit = .{ 0x10fff, 0x10000 + @as(u32, @intCast(code.len)) - 24, 0xfffff };
        m.regs.tls_flags = .{ 0x8000_0045, 0x8000_0045, 0x8000_0055 };
    }
    flatChecks(m);
    if (compat) _ = segments.load(&m.regs, 5, 0x2b);
}

const segments = @import("../segment.zig");

fn flatChecks(m: *Machine) void {
    m.regs.rflags &= ~@as(u64, 0x40000);
    if (m.regs.is_compat != 0) _ = segments.load(&m.regs, 1, 0x23);
    for ([_]u3{ 0, 2, 3 }) |i| _ = segments.load(&m.regs, i, 0x2b);
}

/// Runs the loop on both machines, `budget` instructions at a time, and
/// after each fault as a handler that repairs the state would leave it.
fn expectChecksFollow(ms: *[2]Machine, load: CheckLoad, budget: u64) !usize {
    var faults: usize = 0;
    var resumed: u64 = 0;
    for (0..20000) |_| {
        // (past the last iteration that loads the other state)
        const late = ms[0].regs.gpr[state.RSI] > 31;
        const entries = if (jc.enabled) jitStats(&ms[0]).entries else 0;
        const a = ms[0].run(budget);
        const b = ms[1].runRef(budget);
        try expectEqMachines(&ms[0], &ms[1], a, b);
        if (jc.enabled and late) resumed += jitStats(&ms[0]).entries - entries;
        if (a == kw.KW_EV_BREAKPOINT) {
            if (jc.enabled and budget == 200) try t.expect(resumed != 0);
            return faults;
        }
        if (a == kw.KW_EV_BUDGET) continue;
        try t.expectEqual(@as(u32, kw.KW_EV_GPF), a);
        faults += 1;
        for (ms) |*m| {
            flatChecks(m);
            m.regs.gpr[state.RDX] = 0x2b; // (a refused selector)
            if (load == .pop_ss) try m.cpu.store(u32, m.regs.gpr[state.RSP], 0x2b);
            // The far operands' selector.
            const sel = m.bytes((m.slot(0x20000).* >> 10) << 12)[@intCast(0x404 + m.regs.gpr[state.RSI] * 8)..][0..2];
            if (std.mem.readInt(u16, sel, .little) != 0x23) std.mem.writeInt(u16, sel, 0x2b, .little);
        }
    }
    return error.TestUnexpectedResult;
}

test "x64 jit: compiled loops follow every load of AC, a segment, CS and the mode" {
    for ([_]bool{ true, false }) |compat| for (std.enums.values(CheckLoad)) |load| {
        const code_seg = load == .jmp_far or load == .ret_far;
        switch (load) {
            .popf, .iret => {},
            .compat_call => if (compat) continue,
            else => if (!compat) continue, // no effect on 64-bit addresses
        }
        var code: [160]u8 = undefined;
        const n = checkLoop(&code, load, compat);
        const flat: u16 = if (code_seg) 0x23 else 0x2b;
        // The flat selector, a null one and the three TLS descriptors.
        for ([_]u16{ flat, 0, 0x63, 0x6b, 0x73 }) |sel| {
            if (code_seg and (sel == 0 or sel == 0x73)) continue; // (0: the transfer itself faults, always)
            if ((load == .popf or load == .iret) and sel != 0x2b) continue;
            for ([_]u64{ 1 << 20, 200, 17, 1 }) |budget| {
                var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
                defer for (&ms) |*m| m.deinit();
                for (&ms) |*m| setupChecks(m, code[0..n], load, sel, flat);
                const faults = expectChecksFollow(&ms, load, budget) catch |err| {
                    std.debug.print("compat={} load={s} sel={x} budget={}\n", .{ compat, @tagName(load), sel, budget });
                    return err;
                };
                // AC: the first unaligned access of each odd iteration faults
                // (the handler clears it), and so do null and limited DS.
                const least: usize, const most: usize = switch (load) {
                    .popf, .iret => .{ 5, 5 },
                    .mov_ds, .pop_ds, .lds, .compat_call => if (sel == 0 or sel == 0x63 or sel == 0x73) .{ 5, 99 } else .{ 0, 0 },
                    .mov_ss, .pop_ss, .lss => if (sel == 0 or sel == 0x63 or sel == 0x73) .{ 5, 99 } else .{ 0, 0 },
                    .jmp_far, .ret_far => if (sel == 0x6b) .{ 5, 99 } else .{ 0, 0 },
                    .mov_es, .les => if (sel == 0 or sel == 0x63) .{ 5, 99 } else .{ 0, 0 },
                };
                if (faults < least or faults > most) {
                    std.debug.print("compat={} load={s} sel={x} budget={}: {} faults\n", .{ compat, @tagName(load), sel, budget, faults });
                    return error.TestUnexpectedResult;
                }
                if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
            }
        }
    };
}

test "x64 jit: state the kernel changes between two runs of a compiled loop" {
    // As signal delivery and sigreturn, ptrace, set_thread_area, a context
    // switch or a snapshot restore do: `run` takes the state it is entered
    // with, whatever the previous run left in the CPU's private part.
    var prng = std.Random.DefaultPrng.init(0x6b77_6163);
    const r = prng.random();
    for ([_]bool{ true, false }) |compat| for (0..24) |_| {
        var code: [160]u8 = undefined;
        const n = checkLoop(&code, .popf, compat);
        @memset(code[14..16], 0x90); // (no load of its own)
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| setupChecks(m, code[0..n], .popf, 0x2b, 0x2b);
        var compiled: u64 = 0;
        var done = false;
        for (0..400) |_| {
            const budget = 1 + r.uintLessThan(u64, 90);
            const before = if (jc.enabled) jitStats(&ms[0]).entries else 0;
            // Compiled code may run only in the state it assumes.
            var easy = ms[0].regs.rflags & 0x40000 == 0;
            if (compat) for ([_]usize{ 1, 2, 3 }) |i| {
                if (ms[0].regs.seg_base[i] != 0 or ms[0].regs.seg_limit[i] != 0xffff_ffff) easy = false;
                if (i != 1 and ms[0].regs.seg_attr[i] & 0x8a00 != 0x8200) easy = false;
            };
            const a = ms[0].run(budget);
            const b = ms[1].runRef(budget);
            try expectEqMachines(&ms[0], &ms[1], a, b);
            if (jc.enabled) {
                if (!easy) try t.expectEqual(before, jitStats(&ms[0]).entries);
                compiled += jitStats(&ms[0]).entries - before;
            }
            if (a == kw.KW_EV_BREAKPOINT) {
                done = true;
                for (&ms) |*m| {
                    m.regs.rip = 0x10000;
                    m.regs.gpr[state.RSI] = 0;
                    m.regs.gpr[state.RDI] = checks_n;
                }
            }
            const what = r.uintLessThan(u8, 9);
            const stale = r.int(u8);
            for (&ms) |*m| {
                if (a == kw.KW_EV_GPF) flatChecks(m);
                switch (what) {
                    0 => m.regs.rflags |= 0x40000,
                    1 => _ = segments.load(&m.regs, 3, 0x63),
                    2 => _ = segments.load(&m.regs, 3, 0x6b),
                    3 => _ = segments.load(&m.regs, 2, 0x6b),
                    4 => _ = segments.load(&m.regs, 3, 0),
                    5 => if (compat) {
                        m.regs.seg_limit[1] = 0x10fff;
                    },
                    6 => _ = segments.load(&m.regs, 0, 0x63),
                    else => flatChecks(m),
                }
                m.cpu.priv.x64.easy_seg = stale;
            }
        }
        try t.expect(done);
        if (jc.enabled) try t.expect(compiled > 20);
    };
}

test "x64 jit: a loop closed by LOOP or left by JECXZ chains" {
    // The branch runs in the reference executor and jumps: that is no stop.
    for ([_]bool{ false, true }) |compat| for ([_][]const u8{
        &.{ 0x83, 0xc3, 0x01, 0xe2, 0xfb }, // add ebx, 1; loop
        &.{ 0x83, 0xc3, 0x01, 0xff, 0xc9, 0x67, 0xe3, 0x02, 0xeb, 0xf6 }, // add ebx, 1; dec ecx; jecxz +2; jmp
    }) |body| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, body);
            m.code(0x10000 + body.len, &.{0xcc});
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RCX] = 2000;
        }
        const a = ms[0].run(1 << 20);
        try expectEqMachines(&ms[0], &ms[1], a, ms[1].runRef(1 << 20));
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        if (jc.enabled) {
            const st = jitStats(&ms[0]);
            try t.expect(st.entries != 0);
            if (st.chain) try t.expect(st.entries < 200); // (not v2 without tail calls)
        }
    };
}

test "x64 jit: a run entered in a shadow or with RF set goes on past its first instruction" {
    for ([_]bool{ false, true }) |compat| for ([_][]const u8{
        &.{ 0x90, 0xff, 0xe5 }, // nop; jmp rbp
        &.{ 0x8e, 0xd0, 0x90, 0xff, 0xe5 }, // mov ss, eax first
        &.{ 0x9c, 0x5a, 0xff, 0xe5 }, // pushf; pop rdx; jmp rbp
    }) |first| for (0..4) |how| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, first);
            // mov ss, eax; nop; pushf; pop rcx; add ebx, 1; int3
            m.code(0x20000, &.{ 0x8e, 0xd0, 0x90, 0x9c, 0x59, 0x83, 0xc3, 0x01, 0xcc });
            m.setupStack(0x40000);
        }
        for (1..14) |budget| for (0..3) |_| {
            for (&ms) |*m| {
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RSP] = 0x40000 - 0x100;
                m.regs.gpr[state.RAX] = 0x2b;
                m.regs.gpr[state.RBP] = 0x20000;
                m.regs.rflags = 0x202 | (if (how & 1 != 0) @as(u64, 0x10000) else 0);
                m.regs.interrupt_shadow = how >> 1;
            }
            const a = ms[0].run(budget);
            try expectEqMachines(&ms[0], &ms[1], a, ms[1].runRef(budget));
            const c = ms[0].run(20);
            try expectEqMachines(&ms[0], &ms[1], c, ms[1].runRef(20));
        };
        if (jc.enabled) try t.expect(jitStats(&ms[0]).entries != 0);
    };
}

test "x64 jit: IRET and POPF load RF and TF before a warm block" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |iret| for ([_]u32{ 0x202, 0x10202, 0x302, 0x10302, 0x50202 }) |flags| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, if (!iret) &.{ 0x9d, 0xeb, 0x0d } else if (compat) &.{0xcf} else &.{ 0x48, 0xcf });
            // nop; pushf; pop rcx; add ebx, 1; int3
            m.code(0x10010, &.{ 0x90, 0x9c, 0x59, 0x83, 0xc3, 0x01, 0xcc });
            m.setupStack(0x40000);
        }
        for (0..12) |i| {
            for (&ms) |*m| {
                m.regs.rip = if (i < 4) 0x10010 else 0x10000; // (warm first)
                m.regs.rflags = 0x202;
                m.regs.gpr[state.RSP] = 0x40000 - 0x100;
                const frame = if (iret) [_]u64{ 0x10010, if (compat) 0x23 else 0x33, flags, 0x40000 - 0x200, 0x2b } else [_]u64{flags} ** 5;
                for (frame, 0..) |v, k| {
                    if (compat) try m.cpu.store(u32, 0x40000 - 0x100 + k * 4, @truncate(v)) else try m.cpu.store(u64, 0x40000 - 0x100 + k * 8, v);
                }
                m.cpu.finishSmc();
            }
            for (0..8) |_| {
                const a = ms[0].run(if (i & 1 == 0) 50 else 3);
                try expectEqMachines(&ms[0], &ms[1], a, ms[1].runRef(if (i & 1 == 0) 50 else 3));
                if (a == kw.KW_EV_BREAKPOINT) break;
            }
        }
    };
}

test "x64 jit: system calls are recognised by their exact bytes" {
    const forms = [_][]const u8{
        &.{ 0x0f, 0x05 },
        &.{ 0xcd, 0x80 },
        &.{ 0xcd, 0x81 },
        &.{ 0x0f, 0x34 },
        &.{ 0x0f, 0x07 },
        &.{ 0x66, 0x0f, 0x05 },
        &.{ 0x48, 0x0f, 0x05 },
        &.{ 0xf3, 0x0f, 0x05 },
        &.{ 0xf0, 0x0f, 0x05 },
        &.{ 0x2e, 0xcd, 0x80 },
        &.{ 0xf0, 0xcd, 0x80 },
        &.{ 0x48, 0xcd, 0x80 },
    };
    for ([_]bool{ false, true }) |compat| for (forms) |form| for ([_]usize{ 0, 1, 3 }) |lead| for (0..4) |how| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            for (0..lead) |k| m.code(0x10000 + k * 3, &.{ 0x83, 0xc3, 0xff }); // add ebx, -1
            m.code(0x10000 + lead * 3, form);
            m.code(0x10000 + lead * 3 + form.len, &.{ 0x90, 0xcc });
            m.setupStack(0x40000);
        }
        for (0..4) |_| {
            for (&ms) |*m| {
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RCX] = 0x1234;
                m.regs.gpr[11] = 0x5678;
                m.regs.rflags = 0xa47 | (if (how & 1 != 0) @as(u64, 0x10000) else 0);
                m.regs.interrupt_shadow = how >> 1;
            }
            const a = ms[0].run(50);
            try expectEqMachines(&ms[0], &ms[1], a, ms[1].runRef(50));
        }
    };
}

test "x64 jit: decoded INC, DEC and NEG leave the reference's flags" {
    const vals = [_]u64{ 0, 1, 0xf, 0x10, 0x7f, 0x80, 0xff, 0x7fff, 0x8000, 0xffff, 0x7fff_ffff, 0x8000_0000, 0xffff_ffff, 0x7fff_ffff_ffff_ffff, 0x8000_0000_0000_0000, 0xffff_ffff_ffff_ffff };
    for ([_]bool{ false, true }) |compat| for ([_]u8{ 0xc0, 0xc8, 0xd8 }) |rm| for ([_]bool{ false, true }) |memory| for ([_]u8{ 8, 16, 32, 64 }) |size| {
        if (compat and size == 64) continue;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        var code: [5]u8 = undefined;
        var n: usize = 0;
        if (size == 16 or size == 64) pushInsn(&code, &n, &.{if (size == 16) 0x66 else 0x48});
        const modrm = if (memory) (rm & 0x38) | 7 else rm; // [rdi] or al/eax
        pushInsn(&code, &n, &.{ @as(u8, if (rm == 0xd8) 0xf6 else 0xfe) | @intFromBool(size != 8), modrm, 0xcc });
        for (&ms) |*m| {
            // Decoded, not compiled.
            if (jc.enabled) m.cpu.priv.jit.threshold = std.math.maxInt(u16);
            m.code(0x10000, code[0..n]);
            _ = m.mapPage(0x20000, PTE_R | PTE_W);
        }
        for (vals) |v| for ([_]u64{ 0x202, 0xad7 }) |flags| {
            for (&ms) |*m| {
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RDI] = 0x20000;
                m.regs.gpr[state.RAX] = v;
                m.regs.rflags = flags;
                if (memory) try m.cpu.store(u64, 0x20000, v);
            }
            const a = ms[0].run(8);
            try expectEqMachines(&ms[0], &ms[1], a, ms[1].runRef(8));
            try t.expectEqual(try ms[1].cpu.load(u64, 0x20000), try ms[0].cpu.load(u64, 0x20000));
        };
    };
}

test "x64 jit: a decoded access is not served by another page's TLB entry" {
    // Two hits, then the same TLB set by a non-canonical address, an
    // unmapped page and a read-only one.
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |store| for ([_]u64{ 1 << 47, 1 << 52, 1 << 63, 0x100_0000, 0x200_0000 }) |bit| {
        if (compat and bit > 0xffff_ffff) continue;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            if (jc.enabled) m.cpu.priv.jit.threshold = std.math.maxInt(u16);
            // mov eax, [rbx]; mov eax, [rbx+4]; mov eax, [rcx] or mov [rcx], eax; int3
            m.code(0x10000, &.{ 0x8b, 0x03, 0x8b, 0x43, 0x04, if (store) 0x89 else 0x8b, 0x01, 0xcc });
            _ = m.mapPage(0x20000, PTE_R | PTE_W);
            if (bit == 0x200_0000) _ = m.mapPage(0x20000 | bit, PTE_R);
        }
        for (0..3) |_| {
            for (&ms) |*m| {
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RBX] = 0x20000;
                m.regs.gpr[state.RCX] = 0x20000 | bit;
            }
            const a = ms[0].run(8);
            try expectEqMachines(&ms[0], &ms[1], a, ms[1].runRef(8));
            try t.expect((a == kw.KW_EV_BREAKPOINT) == (bit == 0x200_0000 and !store));
        }
    };
}

test "x64 jit: INC/DEC/NEG/NOT, IMUL and MUL with memory operands match the reference" {
    // forms[i]: the instruction bytes after optional 66/REX.W prefixes; the
    // operand is [rbx+8] (or [ebx+8]).
    const forms = [_][]const u8{
        &.{ 0xfe, 0x43, 0x08 }, // inc byte
        &.{ 0xfe, 0x4b, 0x08 }, // dec byte
        &.{ 0xff, 0x43, 0x08 }, // inc
        &.{ 0xff, 0x4b, 0x08 }, // dec
        &.{ 0xf6, 0x5b, 0x08 }, // neg byte
        &.{ 0xf6, 0x53, 0x08 }, // not byte
        &.{ 0xf7, 0x5b, 0x08 }, // neg
        &.{ 0xf7, 0x53, 0x08 }, // not
        &.{ 0x0f, 0xaf, 0x53, 0x08 }, // imul edx, [rbx+8]
        &.{ 0xf7, 0x63, 0x08 }, // mul [rbx+8]
        &.{ 0xf7, 0x6b, 0x08 }, // imul [rbx+8]
        &.{ 0xf7, 0xe1 }, // mul ecx
        &.{ 0xf7, 0xe9 }, // imul ecx
    };
    const values = [_]u64{ 0, 1, 0x7f, 0x80, 0xff, 0x7fff, 0x8000, 0x7fff_ffff, 0x8000_0000, 0xffff_ffff, 0x7fff_ffff_ffff_ffff, 0x8000_0000_0000_0000, 0xffff_ffff_ffff_ffff, 0x1234_5678_9abc_def0 };
    for ([_]bool{ false, true }) |compat| for (forms, 0..) |form, fi| for ([_]u8{ 0, 0x66, 0x48 }) |prefix| for (0..5) |scenario| {
        if (compat and prefix == 0x48) continue;
        if (fi == 8 and prefix == 0x66) continue;
        var code: [32]u8 = undefined;
        var n: usize = 0;
        // stc or clc through a lazy producer: add ecx, esi sets CF from data
        code[n..][0..2].* = .{ 0x01, 0xf1 };
        n += 2;
        if (prefix != 0) {
            code[n] = prefix;
            n += 1;
        }
        @memcpy(code[n..][0..form.len], form);
        n += form.len;
        // adc eax, eax; sbb ebp, ebp; setcc consumers; loop back once
        const tail = [_]u8{ 0x11, 0xc0, 0x0f, 0x9c, 0xc1, 0x0f, 0x90, 0xc5, 0x0f, 0x94, 0xc6, 0x0f, 0x98, 0xc2, 0x0f, 0x9a, 0xc4, 0xff, 0xcf, 0x75 };
        @memcpy(code[n..][0..tail.len], &tail);
        n += tail.len;
        code[n] = @bitCast(@as(i8, @intCast(-@as(isize, @intCast(n + 1)))));
        code[n + 1] = 0xcc;
        n += 2;
        for (values, 0..) |v, vi| {
            if (scenario != 0 and vi != 4) continue;
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                const data = m.mapPage(0x20000, PTE_R | (if (scenario == 1) 0 else PTE_W));
                std.mem.writeInt(u64, data[8..16], v, .little);
                std.mem.writeInt(u64, data[16..24], v ^ 0x5555, .little);
                if (scenario == 3) _ = m.mapPage(0x21000, PTE_R | PTE_W);
                m.setupStack(0x40000);
                m.code(0x10000, code[0..n]);
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RBX] = switch (scenario) {
                    2 => 0x30000,
                    3, 4 => 0x20ffa,
                    else => 0x20000,
                };
                m.regs.gpr[state.RCX] = 0xffff_ffff_ffff_fff0 +% vi;
                m.regs.gpr[state.RSI] = vi *% 3;
                m.regs.gpr[state.RDX] = 0x1_0000_0003 *% (vi + 1);
                m.regs.gpr[state.RAX] = values[(vi + 3) % values.len];
                m.regs.gpr[state.RDI] = 2;
                m.regs.rflags = 0x202 | (if (scenario == 4) @as(u64, 0x40000) else 0);
            }
            const a = ms[0].run(1000);
            const b = ms[1].runRef(1000);
            expectEqMachines(&ms[0], &ms[1], a, b) catch |err| {
                std.debug.print("unary/imul memory compat={} form={} prefix={x} scenario={} value={x}\n", .{ compat, fi, prefix, scenario, v });
                return err;
            };
            if (a == kw.KW_EV_FAULT) try t.expectEqual(ms[1].cpu.ev.access, ms[0].cpu.ev.access);
            if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        }
    };
}

test "x64 jit: coalesced TLB checks around vector accesses, with and without host SIMD" {
    // loop: mov eax, [rbx]; movdqu xmm0, [rbx+0x10]; add eax, [rbx+8];
    // movdqu [rbx+0x20], xmm0; mov [rbx+4], eax; paddd xmm0, xmm0;
    // mov edx, [rbx+0x30]; add [rbx+0x34], edx; dec edi; jnz loop; int3
    // (without host SIMD the vector ops are interpreter calls between the
    // scalar accesses of one cluster)
    const code = [_]u8{
        0x8b, 0x03,
        0xf3, 0x0f, 0x6f, 0x43, 0x10,
        0x03, 0x43, 0x08,
        0xf3, 0x0f, 0x7f, 0x43, 0x20,
        0x89, 0x43, 0x04,
        0x66, 0x0f, 0xfe, 0xc0,
        0x8b, 0x53, 0x30,
        0x01, 0x53, 0x34,
        0xff, 0xcf,
        0x75, 0xe2,
        0xcc,
    };
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.setupStack(0x40000);
            m.code(0x10000, &code);
            const data = m.mapPage(0x20000, PTE_R | PTE_W);
            for (data, 0..) |*x, i| x.* = @truncate(i *% 13 +% 1);
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RDI] = 50;
            m.regs.gpr[state.RBX] = 0x20100;
        }
        const a = ms[0].run(5000);
        const b = ms[1].runRef(5000);
        errdefer std.debug.print("vector clusters compat={} event={}\n", .{ compat, a });
        try expectEqMachines(&ms[0], &ms[1], a, b);
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        if (jc.enabled) {
            try t.expect(jitStats(&ms[0]).compiles != 0);
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        }
    }
}

test "x64 jit: coalesced TLB checks keep every access's fault and store exact" {
    for ([_]bool{ false, true }) |compat| for (0..9) |scenario| {
        // loop: push rbx; push rsi; mov eax, [rbx]; add eax, [rbx+8];
        // mov [rbx+0x10], eax; lea rcx, [rbx+0x20]; mov edx, [rcx+4];
        // add rbx, 8; mov [rbx-4], edx; mov esi, [rsp]; inc dword [rbx+0x30];
        // mov eax, [0x22010]; add eax, [0x22018]; pop rsi; pop rcx;
        // dec edi; jnz loop; int3
        var code: [64]u8 = undefined;
        var n: usize = 0;
        const parts = [_][]const u8{
            &.{ 0x53, 0x56, 0x8b, 0x03, 0x03, 0x43, 0x08, 0x89, 0x43, 0x10 },
            &.{ 0x8d, 0x4b, 0x20 },
            &.{ 0x8b, 0x51, 0x04 },
            &.{ 0x83, 0xc3, 0x08 },
            &.{ 0x89, 0x53, 0xfc, 0x8b, 0x34, 0x24, 0xff, 0x43, 0x30, 0x8b, 0x04, 0x25, 0x10, 0x20, 0x02, 0x00, 0x03, 0x04, 0x25, 0x18, 0x20, 0x02, 0x00, 0x5e, 0x59, 0xff, 0xcf, 0x75 },
        };
        for (parts, 0..) |part, i| {
            // REX.W for LEA and ADD in 64-bit mode (a DEC EAX in i386).
            if (!compat and (i == 1 or i == 3)) {
                code[n] = 0x48;
                n += 1;
            }
            @memcpy(code[n..][0..part.len], part);
            n += part.len;
        }
        code[n] = @bitCast(@as(i8, @intCast(-@as(isize, @intCast(n + 1)))));
        code[n + 1] = 0xcc;
        n += 2;
        if (scenario == 8 and !compat) continue;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms, 0..) |*m, mi| {
            _ = mi;
            m.setupStack(0x40000);
            m.code(0x10000, code[0..n]);
            const data = m.mapPage(0x20000, PTE_R | PTE_W);
            for (data, 0..) |*x, i| x.* = @truncate(i *% 7 +% 3);
            switch (scenario) {
                // The second page: writable, absent, read-only.
                1, 7 => _ = m.mapPage(0x21000, PTE_R | PTE_W),
                3 => _ = m.mapPage(0x21000, PTE_R),
                else => {},
            }
            if (scenario != 5) _ = m.mapPage(0x22000, PTE_R | PTE_W);
            // Stores into the code page.
            if (scenario == 6) _ = m.mapPage(0x10000, PTE_W);
            if (scenario == 8) {
                _ = m.mapPage(0xffff_f000, PTE_R | PTE_W);
                _ = m.mapPage(0, PTE_R | PTE_W);
            }
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RDI] = 60;
            m.regs.gpr[state.RBX] = switch (scenario) {
                1, 2, 3 => 0x20e80,
                6 => 0x10100,
                // Ranges that end past the page from the first pass on.
                7 => 0x20fd8,
                // i386: the addresses wrap past 4 GiB into page 0.
                8 => 0xffff_ff40,
                else => 0x20000,
            };
            // A push into the absent page below the stack.
            if (scenario == 4) m.regs.gpr[state.RSP] = if (compat) 0x3e004 else 0x3e008;
            m.regs.gpr[state.RSI] = 0x1234_5678;
        }
        const a = ms[0].run(5000);
        const b = ms[1].runRef(5000);
        errdefer std.debug.print("coalesced TLB compat={} scenario={} event={}\n", .{ compat, scenario, a });
        try expectEqMachines(&ms[0], &ms[1], a, b);
        if (a == kw.KW_EV_FAULT) try t.expectEqual(ms[1].cpu.ev.access, ms[0].cpu.ev.access);
        if (scenario == 0 or scenario == 1) try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        if (scenario == 2 or scenario == 3 or scenario == 4 or scenario == 5) try t.expectEqual(@as(u32, kw.KW_EV_FAULT), a);
        if (jc.enabled) {
            try t.expect(jitStats(&ms[0]).compiles != 0);
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        }
    };
}

/// Both machines up to the INT3: the same registers and count (the caller
/// compares memory, which is large, after many runs).
fn expectEqRun(ms: *[2]Machine) !void {
    try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), ms[0].run(1000));
    try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), ms[1].runRef(1000));
    try t.expectEqual(ms[1].cpu.icount, ms[0].cpu.icount);
    try t.expect(std.mem.eql(u8, std.mem.asBytes(&ms[0].regs), std.mem.asBytes(&ms[1].regs)));
}

/// `n` runs of the code at 0x10000 with RBX and RSP = va on the JIT and the
/// reference: the same end state each time. Returns the hand-backs but for the INT3's, a
/// block of its own whose op is always handed back.
fn spanRuns(ms: *[2]Machine, va: u64, n: usize) !u64 {
    const was = if (jc.enabled) jitStats(&ms[0]).handbacks else 0;
    for (0..n) |i| {
        for (ms) |*m| {
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RBX] = va;
            m.regs.gpr[state.RSP] = va;
            m.regs.gpr[state.RAX] = 6;
            m.regs.gpr[state.RCX] = i;
            m.regs.gpr[state.RDX] = @as(u32, @truncate(~i));
        }
        try expectEqRun(ms);
    }
    try t.expect(std.mem.eql(u8, ms[0].mem, ms[1].mem));
    return if (jc.enabled) jitStats(&ms[0]).handbacks - was -| n else 0;
}

const span_rest = [_]u8{0x90} ** 40; // what the interpreter runs after a hand-back
const span_progs = [_][]const u8{
    // A cluster of a block: mov [rbx], ecx; mov [rbx+16], edx;
    // mov esi, [rbx]; mov edi, [rbx+16]; ...; jmp the int3
    &[_]u8{ 0x89, 0x0b, 0x89, 0x53, 0x10, 0x8b, 0x33, 0x8b, 0x7b, 0x10 } ++ span_rest ++ [_]u8{ 0xeb, 0x00, 0xcc },
    // Stack slots: mov [rsp], ecx; mov [rsp+0x40], edx; mov esi, [rsp]; ...
    &[_]u8{ 0x89, 0x0c, 0x24, 0x89, 0x54, 0x24, 0x40, 0x8b, 0x34, 0x24 } ++ span_rest ++ [_]u8{ 0xeb, 0x00, 0xcc },
    // A self-loop's preheader: mov esi, [rbx]; mov edi, [rbx+16]; ...;
    // add ebp, esi; dec eax; jnz the first mov; int3
    &[_]u8{ 0x8b, 0x33, 0x8b, 0x7b, 0x10 } ++ span_rest ++ [_]u8{ 0x01, 0xf5, 0xff, 0xc8, 0x75, 0xcd, 0xcc },
    // A loop of two blocks (a region's hoisted check): jmp the next
    // instruction before the add
    &[_]u8{ 0x8b, 0x33, 0x8b, 0x7b, 0x10 } ++ span_rest ++ [_]u8{ 0xeb, 0x00, 0x01, 0xf5, 0xff, 0xc8, 0x75, 0xcb, 0xcc },
};
/// Hand-backs that reach the limit (at most 64 instructions follow one), and
/// more than it takes.
const span_least = jc.span_insns_limit / 64;
const span_enough = jc.span_insns_limit / span_rest.len;

test "x64 jit: a block whose shared TLB check keeps crossing a page end is compiled again with a check for each access" {
    for ([_]bool{ false, true }) |compat| for (span_progs, 0..) |bytes, prog| {
        const key = 0x10000 | @as(u64, @intFromBool(compat)) << 63;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, bytes);
            m.mapData(0x40000, 2, PTE_R | PTE_W);
        }
        errdefer std.debug.print("compat={} prog={}\n", .{ compat, prog });
        // Within a page nothing is handed back once the TLB is filled.
        _ = try spanRuns(&ms, 0x40100, 4);
        const in_page = try spanRuns(&ms, 0x40100, 100);
        // One access on each side of the page end, now and then: too few in
        // any window, and nothing is compiled again.
        const rare = if (jc.enabled) jitStats(&ms[0]).compiles else 0;
        for (0..4) |_| {
            _ = try spanRuns(&ms, 0x40ff0, span_least / 8);
            for (&ms) |*m| m.cpu.icount += 1 << jc.fp_window_shift;
        }
        if (jc.enabled) {
            try t.expectEqual(@as(u64, 0), in_page);
            try t.expectEqual(rare, jitStats(&ms[0]).compiles);
            try t.expect(!jc.narrowChecks(ms[0].cpu, key));
        }
        // On every pass: a bounded number of hand-backs, then none.
        const crossing = try spanRuns(&ms, 0x40ff0, 2 * span_enough);
        const compiles = if (jc.enabled) jitStats(&ms[0]).compiles else 0;
        const after = try spanRuns(&ms, 0x40ff0, 200);
        if (jc.enabled) {
            errdefer std.debug.print("{} hand-backs, then {}\n", .{ crossing, after });
            try t.expect(crossing >= span_least and crossing < 2 * span_enough);
            try t.expect(jc.narrowChecks(ms[0].cpu, key));
            try t.expect(!jc.narrowChecks(ms[0].cpu, key ^ 1 << 63));
            try t.expectEqual(@as(u64, 0), after);
        }
        // An access that crosses the end itself is still handed back, and
        // compiles nothing again.
        const own = try spanRuns(&ms, 0x40ffe, 2 * span_enough);
        if (jc.enabled) {
            try t.expect(own >= 2 * span_enough);
            try t.expectEqual(compiles, jitStats(&ms[0]).compiles);
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        }
    };
}

test "x64 jit: accesses on both sides of a page end keep their faults with shared and with separate TLB checks" {
    for ([_]bool{ false, true }) |compat| for (span_progs, 0..) |bytes, prog| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, bytes);
            m.mapData(0x40000, 2, PTE_R | PTE_W);
            // The second page absent, the first absent, the second read-only.
            _ = m.mapPage(0x42000, PTE_R | PTE_W);
            _ = m.mapPage(0x45000, PTE_R | PTE_W);
            _ = m.mapPage(0x46000, PTE_R | PTE_W);
            _ = m.mapPage(0x47000, PTE_R);
        }
        for (0..2) |pass| {
            errdefer std.debug.print("compat={} prog={} pass={}\n", .{ compat, prog, pass });
            _ = try spanRuns(&ms, 0x40100, 4);
            for ([_]u64{ 0x42ff0, 0x44ff0, 0x46ff0 }, 0..) |va, i| for (0..3) |_| {
                for (&ms) |*m| {
                    m.regs.rip = 0x10000;
                    m.regs.gpr[state.RBX] = va;
                    m.regs.gpr[state.RSP] = va;
                    m.regs.gpr[state.RAX] = 6;
                    m.regs.gpr[state.RCX] = 0x1111;
                    m.regs.gpr[state.RDX] = 0x2222;
                }
                const a = ms[0].run(1000);
                try expectEqMachines(&ms[0], &ms[1], a, ms[1].runRef(1000));
                // (The loops only read.)
                const faults = i != 2 or prog < 2;
                try t.expectEqual(@as(u32, if (faults) kw.KW_EV_FAULT else kw.KW_EV_BREAKPOINT), a);
                if (faults) {
                    const at = if (i == 1) va else va + @as(u64, if (prog == 1) 0x40 else 16);
                    try t.expectEqual(at, ms[0].cpu.ev.addr);
                }
            };
            if (pass == 0) _ = try spanRuns(&ms, 0x40ff0, 2 * span_enough);
            if (jc.enabled) try t.expect(jc.narrowChecks(ms[0].cpu, 0x10000 | @as(u64, @intFromBool(compat)) << 63));
        }
    };
}

test "x64 jit: a store of a page-crossing cluster into its own block takes effect with shared and with separate TLB checks" {
    // At 0x11010: mov [rbx], ecx; mov [rbx+0x60], edx (0x11050: the opcode
    // and three immediate bytes of the mov ecx, imm32 below); nops up to
    // there; mov ecx, imm32; int3.
    const bytes = [_]u8{ 0x89, 0x0b, 0x89, 0x53, 0x60 } ++ [_]u8{0x90} ** 59 ++ [_]u8{ 0xb9, 1, 2, 3, 4, 0xcc };
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x11010, &bytes);
            _ = m.mapPage(0x10000, PTE_R | PTE_W);
            _ = m.mapPage(0x11000, PTE_R | PTE_W);
        }
        for (0..3 * span_enough) |i| {
            errdefer std.debug.print("compat={} run={}\n", .{ compat, i });
            // The same bytes three times in four.
            const imm: u32 = @truncate(i / 4);
            for (&ms) |*m| {
                m.regs.rip = 0x11010;
                m.regs.gpr[state.RBX] = 0x10ff0;
                m.regs.gpr[state.RCX] = i;
                m.regs.gpr[state.RDX] = 0xb9 | imm << 8;
            }
            try expectEqRun(&ms);
            try t.expectEqual(@as(u64, 0x0400_0000 | (imm & 0xff_ffff)), ms[0].regs.gpr[state.RCX]);
        }
        try t.expect(std.mem.eql(u8, ms[0].mem, ms[1].mem));
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    }
}

test "x64 jit: locked read-modify-writes and exchanges match the reference" {
    const O = @import("../ops.zig");
    const both = [_][]const u8{
        &.{ 0x0f, 0xb0, 0x7b, 0x5c }, // cmpxchg [rbx+0x5c], bh (fails at first)
        &.{ 0x87, 0x43, 0x48 }, // xchg [rbx+0x48], eax
        &.{ 0xf0, 0x0f, 0xb1, 0x73, 0x58 }, // lock cmpxchg [rbx+0x58], esi
        &.{ 0xf0, 0x01, 0x43, 0x00 }, // lock add [rbx], eax
        &.{ 0xf0, 0x09, 0x4b, 0x08 }, // lock or [rbx+8], ecx
        &.{ 0xf0, 0x21, 0x53, 0x10 }, // lock and [rbx+0x10], edx
        &.{ 0xf0, 0x29, 0x73, 0x18 }, // lock sub [rbx+0x18], esi
        &.{ 0xf0, 0x31, 0x7b, 0x20 }, // lock xor [rbx+0x20], edi
        &.{ 0xf0, 0x83, 0x43, 0x28, 0x85 }, // lock add dword [rbx+0x28], -0x7b
        &.{ 0xf0, 0x80, 0x73, 0x30, 0x81 }, // lock xor byte [rbx+0x30], 0x81
        &.{ 0x66, 0xf0, 0x81, 0x6b, 0x32, 0x34, 0x92 }, // lock sub word [rbx+0x32], 0x9234
        &.{ 0xf0, 0x81, 0x63, 0x34, 0xff, 0x0f, 0xff, 0xff }, // lock and dword [rbx+0x34], 0xffff0fff
        &.{ 0xf0, 0xff, 0x43, 0x38 }, // lock inc dword [rbx+0x38]
        &.{ 0xf0, 0xfe, 0x4b, 0x3c }, // lock dec byte [rbx+0x3c]
        &.{ 0xf0, 0xf7, 0x53, 0x40 }, // lock not dword [rbx+0x40]
        &.{ 0xf0, 0xf7, 0x5b, 0x44 }, // lock neg dword [rbx+0x44]
        &.{ 0xf0, 0x66, 0xf7, 0x5b, 0x46 }, // lock neg word [rbx+0x46]
        &.{0x9c}, // pushf (the flags reach memory and a register)
        &.{0x5a}, // pop edx
        &.{ 0x86, 0x63, 0x4c }, // xchg [rbx+0x4c], ah
        &.{ 0xf0, 0x0f, 0xc1, 0x4b, 0x50 }, // lock xadd [rbx+0x50], ecx
        &.{ 0x0f, 0xc1, 0x53, 0x54 }, // xadd [rbx+0x54], edx
        &.{ 0xf0, 0x10, 0x43, 0x60 }, // lock adc [rbx+0x60], eax (generic on SMP)
        &.{ 0xf0, 0x66, 0x0f, 0xb1, 0x4b, 0x62 }, // lock cmpxchg [rbx+0x62], cx
        &.{ 0xf0, 0x0f, 0xc0, 0x6b, 0x64 }, // lock xadd [rbx+0x64], ch
        &.{0x9c}, // pushf
        &.{0x5f}, // pop edi
    };
    const only64 = [_][]const u8{
        &.{ 0xf0, 0x48, 0x21, 0x53, 0x68 }, // lock and [rbx+0x68], rdx
        &.{ 0x48, 0x87, 0x43, 0x70 }, // xchg [rbx+0x70], rax
        &.{ 0xf0, 0x48, 0x0f, 0xb1, 0x4b, 0x78 }, // lock cmpxchg [rbx+0x78], rcx
        &.{ 0xf0, 0x48, 0x83, 0x6b, 0x78, 0x03 }, // lock sub qword [rbx+0x78], 3
        &.{0x9c}, // pushf
        &.{ 0x41, 0x58 }, // pop r8
        &.{ 0xf0, 0x4c, 0x0f, 0xc1, 0x43, 0x68 }, // lock xadd [rbx+0x68], r8
        &.{ 0xf0, 0x41, 0x80, 0x43, 0x6f, 0x7f }, // lock add byte [r11+0x6f], 0x7f (r11 = rbx)
    };
    for ([_]bool{ false, true }) |compat| for (0..8) |scenario| {
        // loop: the forms above; add eax, 0x01010101; add ecx, 7; rol edx, 5;
        // dec ebp; jnz loop (rel32); int3
        var code: [256]u8 = undefined;
        var n: usize = 0;
        for (both) |x| {
            @memcpy(code[n..][0..x.len], x);
            n += x.len;
        }
        if (!compat) for (only64) |x| {
            @memcpy(code[n..][0..x.len], x);
            n += x.len;
        };
        const tail = [_]u8{ 0x05, 0x01, 0x01, 0x01, 0x01, 0x83, 0xc1, 0x07, 0xc1, 0xc2, 0x05, 0xff, 0xcd, 0x0f, 0x85 };
        @memcpy(code[n..][0..tail.len], &tail);
        n += tail.len;
        const back: i32 = -@as(i32, @intCast(n + 4));
        std.mem.writeInt(i32, code[n..][0..4], back, .little);
        code[n + 4] = 0xcc;
        n += 5;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.setupStack(0x40000);
            m.code(0x10000, code[0..n]);
            const data = m.mapPage(0x20000, if (scenario == 3) PTE_R else PTE_R | PTE_W);
            for (data, 0..) |*x, i| x.* = @truncate(i *% 37 +% 11);
            // The first CMPXCHG (BH vs AL) fails and leaves a read-only
            // page alone; the second (ESI) succeeds on the first pass.
            std.mem.writeInt(u32, data[0x58..0x5c], 0x8765_4321, .little);
            if (scenario == 2) _ = m.mapPage(0x21000, PTE_R | PTE_W);
            // Stores into the code page.
            if (scenario == 5) _ = m.mapPage(0x10000, PTE_W);
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RBP] = 400;
            m.regs.gpr[state.RBX] = switch (scenario) {
                // Misaligned within the page; past its end into another.
                1 => 0x20003,
                2 => 0x20fa0,
                4 => 0x50000, // absent
                5 => 0x10200,
                6 => 0x20001,
                else => 0x20000,
            };
            m.regs.gpr[11] = m.regs.gpr[state.RBX];
            m.regs.gpr[state.RAX] = 0xfedc_ba98_8765_4321;
            m.regs.gpr[state.RCX] = 0x1111_2222_3333_4444;
            m.regs.gpr[state.RDX] = 0x0f0f_f0f0_5a5a_a5a5;
            m.regs.gpr[state.RSI] = 0x7777_8888_9999_aaaa;
            m.regs.gpr[state.RDI] = 0x0123_4567_89ab_cdef;
            m.regs.gpr[8] = 0x8000_0000_0000_0001;
            m.regs.rflags = 0x203;
        }
        const blk = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
        const first = ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(blk.op)..][0..blk.n];
        // LOCK ADD: an atomic op on SMP, else the unlocked form; XCHG atomic
        // (generic where compiled code cannot run it inline).
        const atomic: O.H = if (O.atomic_ops) .atomic else .generic;
        try t.expectEqual(if (state.smp) atomic else O.H.alu_mem, first[3].h);
        try t.expectEqual(atomic, first[1].h);
        if (scenario == 7) {
            // The page turns read-only under the compiled loop (50 passes
            // in: at its head).
            const per_pass = both.len + tail.len / 3 + if (compat) 0 else only64.len;
            try expectEqMachines(&ms[0], &ms[1], ms[0].run(50 * per_pass), ms[1].runRef(50 * per_pass));
            try t.expectEqual(@as(u64, 0x10000), ms[0].regs.rip);
            for (&ms) |*m| {
                m.slot(0x20000).* &= ~PTE_W;
                m.cpu.flushRange(0x20000, 0x21000);
                // A read refills the read TLB: only a write check misses.
                try m.cpu.probe(0x20000, .read);
            }
        }
        const a = ms[0].run(20000);
        const b = ms[1].runRef(20000);
        errdefer std.debug.print("atomic compat={} scenario={} event={}\n", .{ compat, scenario, a });
        try expectEqMachines(&ms[0], &ms[1], a, b);
        if (a == kw.KW_EV_FAULT) try t.expectEqual(ms[1].cpu.ev.access, ms[0].cpu.ev.access);
        try t.expectEqual(@as(u32, switch (scenario) {
            3, 4, 7 => kw.KW_EV_FAULT,
            else => kw.KW_EV_BREAKPOINT,
        }), a);
        if (jc.enabled) {
            if (scenario == 0) try t.expect(jitStats(&ms[0]).compiles != 0);
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        }
    };
}

test "x64 jit: PUSH of a memory operand reads, then pushes, exactly" {
    const O = @import("../ops.zig");
    for ([_]bool{ false, true }) |compat| for (0..5) |scenario| {
        // loop: push [rbx+8]; push [rbx+rcx*4+0x10]; push [rsp+4]; pop eax;
        // pop edx; pop esi; add [rbx+8], eax; add ecx, 1; and ecx, 7;
        // dec edi; jnz loop; int3
        const code = [_]u8{
            0xff, 0x73, 0x08,
            0xff, 0x74, 0x8b, 0x10,
            0xff, 0x74, 0x24, 0x04,
            0x58, 0x5a, 0x5e,
            0x01, 0x43, 0x08,
            0x83, 0xc1, 0x01,
            0x83, 0xe1, 0x07,
            0xff, 0xcf,
            0x75, 0xe5,
            0xcc,
        };
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.setupStack(0x40000);
            m.code(0x10000, &code);
            const data = m.mapPage(0x20000, PTE_R | PTE_W);
            for (data, 0..) |*x, i| x.* = @truncate(i *% 29 +% 5);
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RDI] = 60;
            m.regs.gpr[state.RCX] = 3;
            m.regs.gpr[state.RBX] = switch (scenario) {
                1 => 0x20fd8, // the indexed operand runs into an absent page
                3 => 0x10100, // operands in the code page
                else => 0x20000,
            };
            // The stack's next push goes to an absent page.
            if (scenario == 2) m.regs.gpr[state.RSP] = 0x3e000;
            // The ADD stores into the code page.
            if (scenario == 3) _ = m.mapPage(0x10000, PTE_W);
        }
        const blk = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
        try t.expectEqual(O.H.push_m, ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(blk.op)].h);
        if (scenario == 4) {
            // The stack page turns read-only under the compiled loop (30
            // passes in: at its head); its read TLB entry stays.
            try expectEqMachines(&ms[0], &ms[1], ms[0].run(30 * 11), ms[1].runRef(30 * 11));
            try t.expectEqual(@as(u64, 0x10000), ms[0].regs.rip);
            for (&ms) |*m| {
                const page = (m.regs.gpr[state.RSP] - 8) & ~@as(u64, 0xfff);
                m.slot(page).* &= ~PTE_W;
                m.cpu.flushRange(page, page + 0x1000);
                try m.cpu.probe(page, .read);
            }
        }
        const a = ms[0].run(5000);
        const b = ms[1].runRef(5000);
        errdefer std.debug.print("push_m compat={} scenario={} event={}\n", .{ compat, scenario, a });
        try expectEqMachines(&ms[0], &ms[1], a, b);
        if (a == kw.KW_EV_FAULT) try t.expectEqual(ms[1].cpu.ev.access, ms[0].cpu.ev.access);
        try t.expectEqual(@as(u32, switch (scenario) {
            1, 2, 4 => kw.KW_EV_FAULT,
            else => kw.KW_EV_BREAKPOINT,
        }), a);
        if (jc.enabled) {
            if (scenario == 0) try t.expect(jitStats(&ms[0]).compiles != 0);
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        }
    };
}

test "x64 jit: instructions crossing a page end run compiled and see the next page change" {
    const O = @import("../ops.zig");
    const crossers = [_][]const u8{
        &.{ 0xb8, 0x78, 0x56, 0x34, 0x12 }, // mov eax, 0x12345678
        &.{ 0x81, 0x83, 0x00, 0x01, 0x00, 0x00, 0x44, 0x33, 0x22, 0x11 }, // add dword [rbx+0x100], 0x11223344
        &.{ 0x69, 0xc3, 0x34, 0x12, 0x00, 0x00 }, // imul eax, ebx, 0x1234
        &.{ 0x66, 0x0f, 0x6e, 0xc0 }, // movd xmm0, eax
        &.{ 0x8b, 0x84, 0x9b, 0x10, 0x00, 0x00, 0x00 }, // mov eax, [rbx+rbx*4+0x10]
    };
    for ([_]bool{ false, true }) |compat| for (crossers, 0..) |x, xi| for (1..x.len) |split| for (0..5) |scenario| {
        // start: add ecx, 1; add byte [rsi], 1 (scenario 1: x's last byte);
        // x (split bytes before 0x11000); add ebx, eax; dec edi; jnz start;
        // int3
        var code: [48]u8 = undefined;
        var n: usize = 0;
        const head = [_]u8{ 0x83, 0xc1, 0x01, 0x80, 0x06, 0x01 };
        @memcpy(code[n..][0..head.len], &head);
        n += head.len;
        @memcpy(code[n..][0..x.len], x);
        n += x.len;
        const tail = [_]u8{ 0x01, 0xc3, 0xff, 0xcf, 0x75 };
        @memcpy(code[n..][0..tail.len], &tail);
        n += tail.len;
        code[n] = @bitCast(@as(i8, @intCast(-@as(isize, @intCast(n + 1)))));
        code[n + 1] = 0xcc;
        n += 2;
        const start: u64 = 0x11000 - head.len - split;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.setupStack(0x40000);
            m.code(start, code[0..n]);
            _ = m.mapPage(0x20000, PTE_R | PTE_W);
            _ = m.mapPage(0x30000, PTE_R | PTE_W);
            m.regs.rip = start;
            m.regs.gpr[state.RDI] = 200;
            m.regs.gpr[state.RBX] = 0x20000;
            // Scenario 1 changes the next page's byte of x every pass.
            if (scenario == 1) _ = m.mapPage(0x11000, PTE_W);
            m.regs.gpr[state.RSI] = if (scenario == 1) start + head.len + x.len - 1 else 0x30000;
        }
        var a = ms[0].run(300);
        var b = ms[1].runRef(300);
        errdefer std.debug.print("crossing compat={} insn={} split={} scenario={}\n", .{ compat, xi, split, scenario });
        try expectEqMachines(&ms[0], &ms[1], a, b);
        if (scenario >= 2) {
            // The next page goes (2), loses exec (3), or its last byte of x
            // changes under the compiled block (4).
            for (&ms) |*m| {
                const s = m.slot(0x11000);
                switch (scenario) {
                    2 => s.* = 0,
                    3 => s.* &= ~PTE_X,
                    else => m.bytes((s.* >> 10) << 12)[x.len - split - 1] ^= 0x40,
                }
                if (scenario != 4) m.cpu.flushRange(0x11000, 0x12000);
            }
        }
        a = ms[0].run(5000);
        b = ms[1].runRef(5000);
        try expectEqMachines(&ms[0], &ms[1], a, b);
        if (a == kw.KW_EV_FAULT) try t.expectEqual(ms[1].cpu.ev.access, ms[0].cpu.ev.access);
        if (jc.enabled) {
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
            if (scenario == 0) {
                // The loop's block holds the crossing instruction and runs compiled.
                const blk = try ms[0].cpu.lookupIn(tier.Blocks, start | (@as(u64, @intFromBool(compat)) << 63));
                const o = ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(blk.op)..][0..blk.n];
                try t.expectEqual(O.H.cross, o[2].h);
                try t.expect(emit_mod.C.ready(ms[0].cpu, blk) == .compiled);
            }
        }
    };
}

test "x64 jit: regression for near RET with unsigned stack adjustment" {
    for ([_]bool{ false, true }) |compat| {
        for ([_]u16{ 0, 4, 0x8000, 0xffff }) |pop| {
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                // mov esp, 0x30000; call callee; jmp start; callee: ret imm16
                m.code(0x10000, &.{ 0xbc, 0, 0, 3, 0, 0xe8, 2, 0, 0, 0, 0xeb, 0xf4, 0xc2, @truncate(pop), @truncate(pop >> 8) });
                m.setupStack(0x30000);
                m.regs.rip = 0x10000;
            }
            const budget = 4 * 512 + 3;
            const ev = ms[0].run(budget);
            try expectEqMachines(&ms[0], &ms[1], ev, ms[1].runRef(budget));
            try t.expectEqual(@as(u64, 0x1000a), ms[0].regs.rip);
            try t.expectEqual(@as(u64, 0x30000) + pop, ms[0].regs.gpr[state.RSP]);
            const cpu = ms[0].cpu;
            const blk = try cpu.lookupIn(tier.Blocks, 0x1000c | (@as(u64, @intFromBool(compat)) << 63));
            const op = cpu.opArena(@import("../ops.zig").Op)[cpu.opIndex(blk.op)];
            try t.expect(op.h == .ret_op and op.imm == pop);

            // A fault reading the return address must leave SP untouched.
            for (&ms) |*m| {
                m.regs.rip = 0x1000c;
                m.regs.gpr[state.RSP] = 0x50000;
            }
            const fault = ms[0].run(1);
            try expectEqMachines(&ms[0], &ms[1], fault, ms[1].runRef(1));
            try t.expectEqual(@as(u64, 0x50000), ms[0].regs.gpr[state.RSP]);
        }
    }
}

test "x64 jit: near RET with a stack adjustment wraps ESP in compat mode" {
    var ms: [2]Machine = .{ try Machine.init(t.allocator, true), try Machine.init(t.allocator, true) };
    defer for (&ms) |*m| m.deinit();
    for (&ms) |*m| {
        // mov esp, 0xfffffff8; call callee; jmp start; callee: ret 0x10
        m.code(0x10000, &.{ 0xbc, 0xf8, 0xff, 0xff, 0xff, 0xe8, 2, 0, 0, 0, 0xeb, 0xf4, 0xc2, 0x10, 0 });
        _ = m.mapPage(0xfffff000, PTE_R | PTE_W);
        m.regs.rip = 0x10000;
    }
    const budget = 4 * 512 + 3;
    const ev = ms[0].run(budget);
    try expectEqMachines(&ms[0], &ms[1], ev, ms[1].runRef(budget));
    try t.expectEqual(@as(u64, 0x1000a), ms[0].regs.rip);
    try t.expectEqual(@as(u64, 8), ms[0].regs.gpr[state.RSP]);
    if (jc.enabled) try t.expect(jitStats(&ms[0]).entries != 0);
}

test "x64 jit: returns to call sites and to pushed addresses inside a region" {
    // 0x10000: loop: call f; add esi, eax; push after; ret (to `after`, not a
    //          call return site); after: dec edi; jnz loop; int3
    // f (0x10040): lea eax, [rsi+1]; ret
    var code: [0x50]u8 = @splat(0x90);
    const main = [_]u8{ 0xe8, 0x3b, 0x00, 0x00, 0x00, 0x01, 0xc6, 0x68, 0x0e, 0x00, 0x01, 0x00, 0xc3, 0xcc, 0xff, 0xcf, 0x75, 0xee, 0xcc };
    @memcpy(code[0..main.len], &main);
    const f = [_]u8{ 0x8d, 0x46, 0x01, 0xc3 };
    @memcpy(code[0x40..][0..f.len], &f);
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.setupStack(0x40000);
            m.code(0x10000, &code);
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RDI] = 300;
        }
        const a = ms[0].run(100000);
        const b = ms[1].runRef(100000);
        try expectEqMachines(&ms[0], &ms[1], a, b);
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        try t.expectEqual(@as(u64, 0x10013), ms[0].regs.rip);
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    }
}

test "x64 jit: compatibility direct targets honor a CS limit lowered after compilation" {
    // JMP rel32, CALL rel32, CMP + JZ rel32 (a side exit) and JZ rel32 as the
    // block's terminator, all to 0x18000; the same code runs first under a
    // flat CS (compiled), then under a limit below the target (#GP, no push).
    const cases = [_][]const u8{
        &.{ 0xe9, 0xfb, 0x7f, 0x00, 0x00 },
        &.{ 0xe8, 0xfb, 0x7f, 0x00, 0x00 },
        &.{ 0x39, 0xc0, 0x0f, 0x84, 0xf8, 0x7f, 0x00, 0x00, 0x90, 0xcc },
        &.{ 0x39, 0xc0, 0x0f, 0x84, 0xf8, 0x7f, 0x00, 0x00 },
    };
    for (cases) |code| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, true), try Machine.init(t.allocator, true) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.setupStack(0x40000);
            m.code(0x18000, &.{0xcc});
            m.code(0x10000, code);
            m.regs.rip = 0x10000;
        }
        for ([_]u32{ 0xffff_ffff, 0x17fff, 0x18000, 0x17fff }) |limit| {
            for (&ms) |*m| {
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RSP] = 0x40000 - 256;
                m.regs.seg_limit[1] = limit;
            }
            const a = ms[0].run(100);
            const b = ms[1].runRef(100);
            try expectEqMachines(&ms[0], &ms[1], a, b);
            try t.expectEqual(@as(u32, if (limit < 0x18000) kw.KW_EV_GPF else kw.KW_EV_BREAKPOINT), a);
        }
    }
}

/// As expectEqMachines, for a slice of a random program. The tiers take the
/// charge of a REP MOVS or STOS (ctrl.zig `repCharge`) at different
/// instructions, compiled code with the rest of its block still to run: a
/// slice that a charge ends may end later in it. The reference then runs on
/// to the same instruction.
fn expectEqSlices(ms: *[2]Machine, prog: []const u8, ev_t: u32, ev_r: u32) !void {
    const strings = std.mem.indexOf(u8, prog, &.{ 0xfc, 0x5f, 0x59 }) != null; // genRandomProgram's case 16
    var ev = ev_r;
    if (strings and ev == kw.KW_EV_BUDGET and ms[0].cpu.icount == ms[1].cpu.icount) {
        for (0..tier.max_block) |_| {
            if (ev != kw.KW_EV_BUDGET or (ev == ev_t and ms[0].regs.rip == ms[1].regs.rip)) break;
            ev = ms[1].runRef(1);
        }
        ms[1].cpu.icount = ms[0].cpu.icount;
    }
    try expectEqMachines(&ms[0], &ms[1], ev_t, ev);
}

test "x64 jit: randomized 64-bit instruction fuzz vs reference in lockstep" {
    var prog: [512]u8 = undefined;
    for (1..121) |seed| {
        var prng = std.Random.DefaultPrng.init(seed);
        const r = prng.random();
        const len = genRandomProgram(r, &prog, 0x10000, 0x20000, false);

        var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.mapData(0x20000, 2, PTE_R | PTE_W);
            m.setupStack(0x40000);
            m.code(0x10000, prog[0..len]);
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RDI] = 0x20000;
            m.regs.gpr[state.RCX] = 3;
            if (seed % 5 == 0) {
                m.cpu.priv.nursery = 240;
                m.cpu.priv.ten_mask = 511;
                m.cpu.resetCache();
            }
        }
        for (0..8) |i| ms[0].regs.ymm[i] = .{ r.int(u64), r.int(u64), r.int(u64), r.int(u64) };
        for (0..14) |i| {
            if (i != state.RDI and i != state.RSP and i != state.RCX) ms[0].regs.gpr[i] = r.int(u64);
        }
        ms[1].regs = ms[0].regs;
        if (jc.enabled and seed % 7 == 0) hook = .{ .cpu = ms[0].cpu, .flush_every = 1 };
        defer hook = .{};

        const budget: u64 = 100 + (seed % 3) * 1000;
        const ev_t = ms[0].run(budget);
        const ev_r = ms[1].runRef(budget);
        errdefer std.debug.print("seed {} code {x}\n", .{ seed, prog[0..len] });
        try expectEqSlices(&ms, prog[0..len], ev_t, ev_r);
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    }
}

test "x64 jit: randomized 32-bit compat instruction fuzz vs reference in lockstep" {
    var prog: [512]u8 = undefined;
    for (1..81) |seed| {
        var prng = std.Random.DefaultPrng.init(seed + 10000);
        const r = prng.random();
        const len = genRandomProgram(r, &prog, 0x10000, 0x20000, true);

        var ms: [2]Machine = .{ try Machine.init(t.allocator, true), try Machine.init(t.allocator, true) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.mapData(0x20000, 2, PTE_R | PTE_W);
            m.setupStack(0x40000);
            m.code(0x10000, prog[0..len]);
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RDI] = 0x20000;
            m.regs.gpr[state.RCX] = 3;
        }
        for (0..8) |i| ms[0].regs.ymm[i] = .{ r.int(u64), r.int(u64), r.int(u64), r.int(u64) };
        for (0..7) |i| {
            if (i != state.RDI and i != state.RSP and i != state.RCX) ms[0].regs.gpr[i] = r.int(u32);
        }
        ms[1].regs = ms[0].regs;
        const budget: u64 = 100 + (seed % 3) * 1000;
        const ev_t = ms[0].run(budget);
        const ev_r = ms[1].runRef(budget);
        errdefer std.debug.print("seed {} code {x}\n", .{ seed, prog[0..len] });
        try expectEqSlices(&ms, prog[0..len], ev_t, ev_r);
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    }
}

test "x64 jit audit: INT1 and INT3 retire once and preserve complete prefixed return PC" {
    const cases = [_][]const u8{ &.{0xf1}, &.{0xcc}, &.{ 0xcd, 0x03 }, &.{ 0x66, 0xf1 }, &.{ 0x66, 0xcc }, &.{ 0x67, 0xcd, 0x03 } };
    for ([_]bool{ false, true }) |compat| for (cases) |code| {
        var ms = [_]Machine{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, code);
            m.regs.rip = 0x10000;
        }
        const kt = ms[0].run(1);
        const kr = ms[1].runRef(1);
        try expectEqMachines(&ms[0], &ms[1], kt, kr);
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), kt);
        try t.expectEqual(@as(u64, 1), ms[0].cpu.icount);
        try t.expectEqual(@as(u64, 0x10000) + code.len, ms[0].regs.rip);
        try t.expectEqual(@as(u64, if (code[code.len - 1] == 3) 0xcd else code[code.len - 1]), ms[0].cpu.ev.insn);
    };
}

test "x64 jit audit: control/debug register ModR/M has no address bytes and reserved registers stay UD" {
    const cases = [_]struct { code: []const u8, kind: u32 }{
        .{ .code = &.{ 0x0f, 0x20, 0x04 }, .kind = kw.KW_EV_GPF },
        .{ .code = &.{ 0x0f, 0x21, 0x84 }, .kind = kw.KW_EV_GPF },
        .{ .code = &.{ 0x0f, 0x22, 0x45 }, .kind = kw.KW_EV_GPF },
        .{ .code = &.{ 0x0f, 0x20, 0xc8 }, .kind = kw.KW_EV_ILLEGAL },
    };
    for ([_]bool{ false, true }) |compat| for (cases) |tc| {
        var ms = [_]Machine{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10ffd, tc.code);
            m.regs.rip = 0x10ffd;
        }
        const kt = ms[0].run(1);
        const kr = ms[1].runRef(1);
        try expectEqMachines(&ms[0], &ms[1], kt, kr);
        try t.expectEqual(tc.kind, kt);
        try t.expectEqual(@as(u64, 0), ms[0].cpu.icount);
        try t.expectEqual(@as(u64, 0x10ffd), ms[0].regs.rip);
    };
}

test "x64 jit audit: SYSCALL clobbers RCX/R11 and follows the Intel mode rules" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        m.code(0x10000, &.{ 0x0f, 0x05 });
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RCX] = 0x1234;
        m.regs.gpr[11] = 0x5678;
        m.regs.rflags = 0xa47;
        const kind = if (reference) m.runRef(1) else m.run(1);
        try t.expectEqual(@as(u32, if (compat) kw.KW_EV_ILLEGAL else kw.KW_EV_SYSCALL), kind);
        try t.expectEqual(@as(u64, if (compat) 0x1234 else 0x10002), m.regs.gpr[state.RCX]);
        try t.expectEqual(@as(u64, if (compat) 0x5678 else 0xa47), m.regs.gpr[11]);
        try t.expectEqual(@as(u64, if (compat) 0 else 1), m.cpu.icount);
    };
}

test "x64 jit audit: x87 pending exceptions retire arithmetic but fault on WAIT, and FNSTSW does not wait" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        m.code(0x10000, &.{ 0xd9, 0xee, 0xd9, 0xe8, 0xd8, 0xf1, 0xdf, 0xe0, 0x9b });
        m.regs.rip = 0x10000;
        m.regs.fpu_cw = 0x37b;
        try t.expectEqual(@as(u32, kw.KW_EV_FPE), if (reference) m.runRef(20) else m.run(20));
        try t.expectEqual(@as(u64, 4), m.cpu.icount);
        try t.expectEqual(@as(u64, 0x10008), m.regs.rip);
        try t.expectEqual((@as(u64, 16) << 32) | 3, m.cpu.ev.insn);
        try t.expectEqual(@as(u16, 0xb084), m.regs.fpu_sw);
        try t.expectEqual(@as(u64, 0xb084), m.regs.gpr[state.RAX]);
        try t.expectEqual(@as(u64, 0x10004), m.regs.fpu_rip);
        try t.expectEqual(@as(u16, 0xf1), m.regs.fpu_fop);
    };
}

test "x64 jit audit: x87 memory faults precede new arithmetic exceptions and preserve all FP state" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        m.code(0x10000, &.{ 0xd9, 0x1f }); // FSTP m32: empty ST0, unmapped destination.
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RDI] = 0x20000;
        m.regs.fpu_sw = 0x200;
        const before = m.regs;
        try t.expectEqual(@as(u32, kw.KW_EV_FAULT), if (reference) m.runRef(1) else m.run(1));
        try t.expectEqualDeep(before, m.regs);
        try t.expectEqual(@as(u64, 0), m.cpu.icount);
    };
}

test "x64 jit audit: overlength encodings raise GP and UD0 fetches its ModR/M" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        const code = [_]u8{0x66} ** 15 ++ [_]u8{0x90};
        m.code(0x10000, &code);
        m.regs.rip = 0x10000;
        try t.expectEqual(@as(u32, kw.KW_EV_GPF), if (reference) m.runRef(1) else m.run(1));
        try t.expectEqual(@as(u64, 0), m.cpu.icount);
        m.code(0x10ffe, &.{ 0x0f, 0xff });
        m.regs.rip = 0x10ffe;
        // UD0 is 0F FF /r: the ModR/M byte lies in the unmapped next page.
        try t.expectEqual(@as(u32, kw.KW_EV_FAULT), if (reference) m.runRef(1) else m.run(1));
        try t.expectEqual(@as(u64, 0), m.cpu.icount);
        try t.expectEqual(@as(u64, 0x10ffe), m.regs.rip);
        m.code(0x10100, &.{ 0x0f, 0xff, 0xc0 });
        m.regs.rip = 0x10100;
        try t.expectEqual(@as(u32, kw.KW_EV_ILLEGAL), if (reference) m.runRef(1) else m.run(1));
        try t.expectEqual(@as(u64, 0), m.cpu.icount);
        try t.expectEqual(@as(u64, 0x10100), m.regs.rip);
    };
}

test "x64 jit audit: segment protection checks remain active with warm TLB and compiled blocks" {
    const cases = [_]struct { code: []const u8, offset: u64, limit: u32, rights: u32, segment: u3, vector: u32, fault_offset: ?u64 = null }{
        .{ .code = &.{ 0x8b, 0x07 }, .offset = 13, .limit = 15, .rights = 0x40f300, .segment = 3, .vector = 13 },
        .{ .code = &.{ 0x8b, 0x45, 0 }, .offset = 13, .limit = 15, .rights = 0x40f300, .segment = 2, .vector = 12 },
        .{ .code = &.{ 0x89, 0x07 }, .offset = 0, .limit = 15, .rights = 0x40f100, .segment = 3, .vector = 13 },
        .{ .code = &.{ 0x8b, 0x07 }, .offset = 0, .limit = 15, .rights = 0, .segment = 3, .vector = 13 },
        .{ .code = &.{ 0x8b, 0x07 }, .offset = 255, .limit = 255, .rights = 0x40f700, .segment = 3, .vector = 13 },
        .{ .code = &.{ 0xf3, 0x0f, 0x6f, 0x07 }, .offset = 8, .limit = 15, .rights = 0x40f300, .segment = 3, .vector = 13 },
        .{ .code = &.{ 0x8b, 0x07 }, .offset = 0, .fault_offset = 0xffff_fffd, .limit = 0xffff_ffff, .rights = 0x00cf_f300, .segment = 3, .vector = 13 },
        .{ .code = &.{ 0x89, 0x45, 0 }, .offset = 0, .fault_offset = 0xffff_fffd, .limit = 0xffff_ffff, .rights = 0x00cf_f300, .segment = 2, .vector = 12 },
    };
    for (cases) |tc| for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, true);
        defer m.deinit();
        m.mapData(0x20000, 1, PTE_R | PTE_W);
        var code: [8]u8 = undefined;
        @memcpy(code[0..tc.code.len], tc.code);
        code[tc.code.len] = 0xcd;
        code[tc.code.len + 1] = 0x80;
        m.code(0x10000, code[0 .. tc.code.len + 2]);
        // Compiled and warm with a flat segment, then loaded with another.
        m.regs.gpr[state.RDI] = 0x20000 + tc.offset;
        m.regs.gpr[state.RBP] = 0x20000 + tc.offset;
        for (0..40) |_| {
            m.regs.rip = 0x10000;
            _ = if (reference) m.runRef(5) else m.run(5);
        }
        if (jc.enabled and !reference) try t.expect(jitStats(&m).entries > 0);
        @import("../segment.zig").install(&m.regs, tc.segment, 0x63, .{ .base = 0x20000, .rights = 0x40f300 });
        m.regs.gpr[state.RDI] = tc.offset;
        m.regs.gpr[state.RBP] = tc.offset;
        for (0..4) |_| {
            m.regs.rip = 0x10000;
            _ = if (reference) m.runRef(5) else m.run(5);
        }
        if (tc.fault_offset) |offset| {
            m.regs.gpr[state.RDI] = offset;
            m.regs.gpr[state.RBP] = offset;
        }
        m.regs.seg_limit[tc.segment] = tc.limit;
        m.regs.seg_attr[tc.segment] = tc.rights;
        m.regs.rip = 0x10000;
        const before = m.regs;
        const count = m.cpu.icount;
        try t.expectEqual(@as(u32, kw.KW_EV_GPF), if (reference) m.runRef(5) else m.run(5));
        try t.expectEqual(if (tc.vector == 13) @as(u64, 0) else @as(u64, tc.vector) << 32, m.cpu.ev.insn);
        try t.expectEqual(count, m.cpu.icount);
        try t.expectEqualDeep(before, m.regs);
    };
}

test "x64 jit audit: REP batches preserve segment bases and partial progress on segment fault" {
    for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, true);
        defer m.deinit();
        const source = m.mapPage(0x20000, PTE_R | PTE_W);
        @memset(source, 0x5a);
        const dest = m.mapPage(0x30000, PTE_R | PTE_W);
        @memset(dest, 0xa5);
        @import("../segment.zig").install(&m.regs, 3, 0x63, .{ .base = 0x20000, .rights = 0x40f300 });
        @import("../segment.zig").install(&m.regs, 0, 0x6b, .{ .base = 0x30000, .limit = 31, .rights = 0x40f300 });
        m.code(0x10000, &.{ 0xf3, 0xa4 });
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RCX] = 64;
        try t.expectEqual(@as(u32, kw.KW_EV_GPF), if (reference) m.runRef(5) else m.run(5));
        try t.expectEqual(@as(u64, 0), m.cpu.ev.insn);
        try t.expectEqual(@as(u64, 32), m.regs.gpr[state.RCX]);
        try t.expectEqual(@as(u64, 32), m.regs.gpr[state.RSI]);
        try t.expectEqual(@as(u64, 32), m.regs.gpr[state.RDI]);
        try t.expectEqual(@as(u64, 0x10000), m.regs.rip);
        for (dest[0..32]) |v| try t.expectEqual(@as(u8, 0x5a), v);
        try t.expectEqual(@as(u8, 0xa5), dest[32]);
    }
}

test "x64 jit audit: invalid branch targets fault before retirement or stack mutation" {
    for ([_]u8{ 0xd0, 0xe0, 0xc3 }) |opcode| for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, false);
        defer m.deinit();
        m.setupStack(0x40000);
        const sp = m.regs.gpr[state.RSP];
        m.code(0x10000, if (opcode == 0xc3) &.{0xc3} else &.{ 0xff, opcode });
        m.code(0x11000, &.{ 0x0f, 0x05 });
        for (0..40) |_| {
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RSP] = sp;
            m.regs.gpr[state.RAX] = 0x11000;
            try m.cpu.store(u64, sp, 0x11000);
            _ = if (reference) m.runRef(1) else m.run(1);
        }
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RSP] = sp;
        m.regs.gpr[state.RAX] = 0x8000_0000_0000;
        try m.cpu.store(u64, sp, 0x8000_0000_0000);
        try m.cpu.store(u64, sp - 8, 0xa5a5a5a5a5a5a5a5);
        const before = m.regs;
        const count = m.cpu.icount;
        try t.expectEqual(@as(u32, kw.KW_EV_GPF), if (reference) m.runRef(5) else m.run(5));
        try t.expectEqualDeep(before, m.regs);
        try t.expectEqual(count, m.cpu.icount);
        try t.expectEqual(@as(u64, 0xa5a5a5a5a5a5a5a5), try m.cpu.load(u64, sp - 8));
        if (jc.enabled and !reference) try t.expect(jitStats(&m).compiles > 0);
    };
    for ([_][]const u8{ &.{ 0xeb, 7 }, &.{ 0xe9, 7, 0, 0, 0 }, &.{ 0xe8, 7, 0, 0, 0 }, &.{ 0x74, 7 } }) |code| for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, false);
        defer m.deinit();
        m.setupStack(0x40000);
        m.code(0x7fff_ffff_fff8, code);
        m.regs.rip = 0x7fff_ffff_fff8;
        m.regs.rflags |= state.ZF;
        const before = m.regs;
        try t.expectEqual(@as(u32, kw.KW_EV_GPF), if (reference) m.runRef(5) else m.run(5));
        try t.expectEqualDeep(before, m.regs);
        try t.expectEqual(@as(u64, 0), m.cpu.icount);
    };
}

test "x64 jit audit: alignment-check scalar faults, vector exemptions, and paging priority" {
    const cases = [_]struct { code: []const u8, align_fault: bool }{
        .{ .code = &.{ 0x66, 0x8b, 0x07 }, .align_fault = true },
        .{ .code = &.{ 0x8b, 0x07 }, .align_fault = true },
        .{ .code = &.{ 0x48, 0x8b, 0x07 }, .align_fault = true },
        .{ .code = &.{ 0x89, 0x07 }, .align_fault = true },
        .{ .code = &.{ 0xf3, 0x0f, 0x10, 0x07 }, .align_fault = true },
        .{ .code = &.{ 0xf3, 0x0f, 0x6f, 0x07 }, .align_fault = false },
        .{ .code = &.{ 0xc5, 0xfe, 0x6f, 0x07 }, .align_fault = false },
    };
    for (cases) |tc| for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, false);
        defer m.deinit();
        m.mapData(0x20000, 1, PTE_R | PTE_W);
        m.code(0x10000, tc.code);
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RDI] = 0x20001;
        m.regs.rflags |= 0x40000;
        const before = m.regs;
        try t.expectEqual(@as(u32, if (tc.align_fault) kw.KW_EV_GPF else kw.KW_EV_BUDGET), if (reference) m.runRef(1) else m.run(1));
        if (tc.align_fault) {
            try t.expectEqual(@as(u64, 17) << 32, m.cpu.ev.insn);
            try t.expectEqualDeep(before, m.regs);
        }
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RDI] = 0x30001;
        try t.expectEqual(@as(u32, kw.KW_EV_FAULT), if (reference) m.runRef(1) else m.run(1));
    };
}

test "x64 jit audit: faulting scalar read-modify-write preserves arithmetic flags" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        m.mapData(0x20000, 1, PTE_R);
        m.code(0x10000, &.{ 0x83, 0x07, 1 });
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RDI] = 0x20000;
        m.regs.rflags = 0x246;
        const before = m.regs;
        try t.expectEqual(@as(u32, kw.KW_EV_FAULT), if (reference) m.runRef(1) else m.run(1));
        try t.expectEqualDeep(before, m.regs);
        try t.expectEqual(@as(u64, 0), m.cpu.icount);
    };
}

test "x64 jit audit: zero-count shifts zero-extend register destinations and check memory writes" {
    const codes = [_][]const u8{ &.{ 0xc1, 0xe0, 0 }, &.{ 0xd3, 0xe0 }, &.{ 0xd3, 0xe8 }, &.{ 0xd3, 0xf8 }, &.{ 0xc1, 0xc0, 0 }, &.{ 0xc1, 0xd0, 0 }, &.{ 0x0f, 0xa4, 0xd0, 0 }, &.{ 0x0f, 0xac, 0xd0, 0 } };
    for (codes) |code| for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, false);
        defer m.deinit();
        m.code(0x10000, code);
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RAX] = 0xfedcba9876543210;
        m.regs.rflags = 0xad7;
        try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), if (reference) m.runRef(1) else m.run(1));
        try t.expectEqual(@as(u64, 0x76543210), m.regs.gpr[state.RAX]);
        try t.expectEqual(@as(u64, 0xad7), m.regs.rflags);
    };
    for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, false);
        defer m.deinit();
        m.mapData(0x20000, 1, PTE_R);
        m.code(0x10000, &.{ 0xc1, 0x27, 0 });
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RDI] = 0x20000;
        const before = m.regs;
        try t.expectEqual(@as(u32, kw.KW_EV_FAULT), if (reference) m.runRef(1) else m.run(1));
        try t.expectEqualDeep(before, m.regs);
    }
}

test "x64 jit audit: FSGSBASE rejects noncanonical bases before changing segment state" {
    for ([_]u8{ 0xd0, 0xd8 }) |modrm| for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, false);
        defer m.deinit();
        m.code(0x10000, &.{ 0xf3, 0x48, 0x0f, 0xae, modrm });
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RAX] = 0x8000_0000_0000;
        const before = m.regs;
        try t.expectEqual(@as(u32, kw.KW_EV_GPF), if (reference) m.runRef(1) else m.run(1));
        try t.expectEqualDeep(before, m.regs);
        try t.expectEqual(@as(u64, 0), m.cpu.icount);
    };
}

test "x64 jit audit: TF transitions stop at the exact instruction boundary" {
    for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, false);
        defer m.deinit();
        m.setupStack(0x40000);
        const sp = m.regs.gpr[state.RSP];
        m.code(0x10000, &.{ 0x50, 0x9d, 0x90, 0x90, 0x0f, 0x05 });
        for (0..40) |_| {
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RAX] = 0x202;
            m.regs.gpr[state.RSP] = sp;
            _ = if (reference) m.runRef(20) else m.run(20);
        }
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RAX] = 0x302;
        m.regs.gpr[state.RSP] = sp;
        const count = m.cpu.icount;
        try t.expectEqual(@as(u32, kw.KW_EV_INTERRUPT), if (reference) m.runRef(20) else m.run(20));
        try t.expectEqual(@as(u64, 0x10002), m.regs.rip);
        try t.expectEqual(count + 2, m.cpu.icount);
        try t.expectEqual(sp, m.regs.gpr[state.RSP]);
        try t.expect((m.regs.rflags & 0x100) != 0);
        try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), if (reference) m.runRef(1) else m.run(1));
        try t.expectEqual(@as(u64, 0x10003), m.regs.rip);
        if (jc.enabled and !reference) try t.expect(jitStats(&m).compiles > 0);
    }
}

test "x64 jit audit: SS shadow persists across calls and inhibits only the following boundary" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        m.code(0x10000, &.{ 0x8e, 0xd0, 0x90, 0x90 });
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RAX] = 0x2b;
        try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), if (reference) m.runRef(1) else m.run(1));
        try t.expectEqual(@as(u64, 1), m.regs.interrupt_shadow);
        var irq: u32 = 1;
        m.cpu.irq_pending = &irq;
        try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), if (reference) m.runRef(1) else m.run(1));
        try t.expectEqual(@as(u64, 0), m.regs.interrupt_shadow);
        try t.expectEqual(@as(u64, 0x10003), m.regs.rip);
        try t.expectEqual(@as(u32, kw.KW_EV_INTERRUPT), if (reference) m.runRef(1) else m.run(1));
    };
    for ([_]bool{ false, true }) |compat| {
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        m.code(0x10ffe, &.{ 0x8e, 0xd0, 0x90, 0x90 });
        for (0..40) |_| {
            m.regs.rip = 0x10ffe;
            m.regs.gpr[state.RAX] = 0x2b;
            m.regs.interrupt_shadow = 0;
            try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), m.run(1));
        }
        try t.expectEqual(@as(u64, 1), m.regs.interrupt_shadow);
        if (jc.enabled) try t.expect(jitStats(&m).compiles > 0);
        var irq: u32 = 1;
        m.cpu.irq_pending = &irq;
        try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), m.run(1));
        try t.expectEqual(@as(u64, 0), m.regs.interrupt_shadow);
        try t.expectEqual(@as(u64, 0x11001), m.regs.rip);
        try t.expectEqual(@as(u32, kw.KW_EV_INTERRUPT), m.run(1));
    }
}

test "x64 jit audit: native VEX reserved fields fault before state or memory changes" {
    const fixtures = @import("vex_encoding_cases.zig");
    const segment = @import("../segment.zig");
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        const initial = m.regs;
        const data = m.mapPage(0x20000, PTE_R | PTE_W);
        for (fixtures.cases) |tc| for (0..16) |vi| {
            for (0..2) |l| for (0..2) |w| for (0..2) |memory| for (0..2) |b| {
                const vvvv: u8 = @intCast(vi);
                m.regs = initial;
                if (compat) {
                    _ = segment.load(&m.regs, 0, 0x2b);
                    _ = segment.load(&m.regs, 3, 0x2b);
                }
                @memset(&m.regs.gpr, 0x20000);
                @memset(data, 0);
                var bytes = tc.bytes;
                bytes[1] ^= @as(u8, @intCast(b)) << 5;
                bytes[2] |= (@as(u8, @intCast(w)) << 7) | ((15 - vvvv) << 3) | (@as(u8, @intCast(l)) << 2);
                if (memory != 0) bytes[4] &= 0x3f;
                m.code(0x10000, bytes[0..tc.len]);
                m.regs.rip = 0x10000;
                const index: u8 = @intCast(vi * 16 + l * 8 + w * 4 + memory * 2 + b);
                const invalid = (((if (compat) tc.ud32 else tc.ud64) >> index) & 1) != 0;
                const before = m.regs;
                const count = m.cpu.icount;
                const event = if (reference) m.runRef(1) else m.run(1);
                if (event != @as(u32, if (invalid) kw.KW_EV_ILLEGAL else kw.KW_EV_BUDGET)) {
                    std.debug.print("VEX {s} compat={} vvvv={} L={} W={} mem={} event={} expectedUD={}\n", .{ tc.name, compat, vvvv, l, w, memory, event, invalid });
                    return error.TestUnexpectedResult;
                }
                if (invalid) {
                    try t.expectEqualDeep(before, m.regs);
                    try t.expectEqual(count, m.cpu.icount);
                    try t.expect(std.mem.allEqual(u8, data[0..64], 0));
                } else try t.expectEqual(count + 1, m.cpu.icount);
            };
        };
    };
}

test "x64 jit audit: VEX W1 GPR operands retain compatibility-mode dword memory widths" {
    const cases = [_][]const u8{ &.{ 0xc4, 0xe1, 0xf9, 0x6e, 0x07 }, &.{ 0xc4, 0xe2, 0xf8, 0xf7, 0x07 } };
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |reference| for (cases) |code| {
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        const data = m.mapPage(0x20000, PTE_R | PTE_W);
        std.mem.writeInt(u32, data[4092..4096], 0x11223344, .little);
        m.code(0x10000, code);
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RDI] = 0x20ffc;
        m.regs.gpr[state.RAX] = 0x2000;
        const before = m.regs;
        try t.expectEqual(@as(u32, if (compat) kw.KW_EV_BUDGET else kw.KW_EV_FAULT), if (reference) m.runRef(1) else m.run(1));
        if (!compat) try t.expectEqualDeep(before, m.regs);
    };
}

test "x64 jit audit: disabled BMI features raise UD before touching an unmapped operand" {
    const cases = [_]struct { code: []const u8, feature: state.Feature }{
        .{ .code = &.{ 0xc4, 0xe2, 0x78, 0xf2, 0x07 }, .feature = .bmi1 },
        .{ .code = &.{ 0xc4, 0xe2, 0x78, 0xf3, 0x17 }, .feature = .bmi1 },
        .{ .code = &.{ 0xc4, 0xe2, 0x78, 0xf7, 0x07 }, .feature = .bmi1 },
        .{ .code = &.{ 0xc4, 0xe2, 0x78, 0xf5, 0x07 }, .feature = .bmi2 },
        .{ .code = &.{ 0xc4, 0xe2, 0x7b, 0xf6, 0x07 }, .feature = .bmi2 },
        .{ .code = &.{ 0xc4, 0xe3, 0x7b, 0xf0, 0x07, 0 }, .feature = .bmi2 },
    };
    for (cases) |tc| for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |reference| {
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        m.cpu.priv.x64.isa &= ~(@as(u64, 1) << @intFromEnum(tc.feature));
        m.code(0x10000, tc.code);
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RDI] = 0x20000;
        const before = m.regs;
        try t.expectEqual(@as(u32, kw.KW_EV_ILLEGAL), if (reference) m.runRef(1) else m.run(1));
        try t.expectEqualDeep(before, m.regs);
        try t.expectEqual(@as(u64, 0), m.cpu.icount);
    };
}

test "x64 jit: every forward member retains checked-entry guards and exact state" {
    if (!jc.enabled) return error.SkipZigTest;
    // Enter the compiled module directly to observe a rejected checked
    // entry before run can validate it and resume. The first block is
    // charged by the caller; compare its architectural effects to fresh
    // execution, and account separately for the returned extra budget.
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, &.{ 0x83, 0xc3, 1, 0xff, 0xe0 }); // ADD EBX, 1; JMP AX
            for (1..jc.max_members) |i| {
                m.code(0x10000 + i * 64, &.{ 0x83, 0xc2, 1, 0x83, 0xc6, 1, 0xff, 0xe5 }); // ADD; ADD; JMP BP
            }
        }
        const key: u64 = @as(u64, @intFromBool(compat)) << 63;
        const source = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | key);
        for (1..jc.max_members) |i| _ = try ms[0].cpu.lookupIn(tier.Blocks, (0x10000 + i * 64) | key);
        try t.expect(emit_mod.C.ready(ms[0].cpu, source) == .compiled);
        const members = jc.pool(ms[0].cpu)[jc.slotIndex(source)].members;
        for (members) |member| try t.expect(member != 0);
        try t.expectEqual(@as(u64, 2), source.ninsn);
        // Members are in the region's emission order, not the page's.
        for (members) |member| {
            const target = &ms[0].cpu.blocks()[member - 1];
            if (target == source) continue;
            try t.expectEqual(@as(u64, 3), target.ninsn);
            for (0..5) |guard| {
                for (&ms) |*m| {
                    moveTestRegs(&m.regs);
                    m.regs.rip = 0x10000;
                    m.regs.gpr[state.RAX] = target.pc & 0xffff_ffff;
                    m.regs.gpr[state.RBP] = 0x10000;
                    m.regs.gpr[state.RBX] = 0xffff_ffff;
                    m.cpu.icount = 0;
                }
                const old_op = target.op;
                const old_gen = target.tgen;
                if (guard == 2) target.op +%= 1;
                if (guard == 3) target.tgen = std.math.maxInt(u64);
                var irq: u32 = @intFromBool(guard == 1);
                ms[0].cpu.irq_pending = &irq;
                const extra: u64 = if (guard == 0) target.ninsn - 1 else if (guard == 4) target.ninsn else 100;
                const ret = enterCaughtUp(ms[0].cpu, source, &ms[0].regs.gpr, extra);
                ms[0].cpu.irq_pending = null;
                target.op = old_op;
                target.tgen = old_gen;
                const retired: u64 = source.ninsn + (if (guard == 4) target.ninsn else @as(u64, 0));
                try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), ms[1].runRef(retired));
                try t.expectEqual(@as(u64, jc.code_done_stop), ret & 0xff);
                try t.expectEqual(extra - (retired - source.ninsn), ret >> 8);
                try t.expectEqual(retired, ms[1].cpu.icount);
                // enter itself never updates icount; run accounts the
                // charged block and the returned budget exactly once.
                try t.expectEqual(@as(u64, 0), ms[0].cpu.icount);
                try t.expectEqual(if (guard == 4) target else source, jc.lastBlock(ms[0].cpu));
                try t.expectEqualSlices(u8, std.mem.asBytes(&ms[1].regs), std.mem.asBytes(&ms[0].regs));
                try t.expectEqualSlices(u8, ms[1].mem, ms[0].mem);
            }
        }
        try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    }
}
test "x64 jit: deferred flags cross preserving members before every consumer" {
    const producers = [_]struct { code: []const u8, only64: bool = false }{
        .{ .code = &.{0x90} }, // An architectural incoming value, mode zero.
        .{ .code = &.{ 0x80, 0xc3, 1 } },
        .{ .code = &.{ 0x66, 0x83, 0xc3, 1 } },
        .{ .code = &.{ 0x83, 0xc3, 1 } },
        .{ .code = &.{ 0x48, 0x83, 0xc3, 1 }, .only64 = true },
        .{ .code = &.{ 0x80, 0xeb, 1 } },
        .{ .code = &.{ 0x66, 0x83, 0xeb, 1 } },
        .{ .code = &.{ 0x83, 0xeb, 1 } },
        .{ .code = &.{ 0x48, 0x83, 0xeb, 1 }, .only64 = true },
        .{ .code = &.{ 0x84, 0xdb } },
        .{ .code = &.{ 0x66, 0x85, 0xdb } },
        .{ .code = &.{ 0x85, 0xdb } },
        .{ .code = &.{ 0x48, 0x85, 0xdb }, .only64 = true },
        .{ .code = &.{ 0x80, 0xd3, 1 } },
        .{ .code = &.{ 0x66, 0x83, 0xd3, 1 } },
        .{ .code = &.{ 0x83, 0xd3, 1 } },
        .{ .code = &.{ 0x48, 0x83, 0xd3, 1 }, .only64 = true },
        .{ .code = &.{ 0x80, 0xdb, 1 } },
        .{ .code = &.{ 0x66, 0x83, 0xdb, 1 } },
        .{ .code = &.{ 0x83, 0xdb, 1 } },
        .{ .code = &.{ 0x48, 0x83, 0xdb, 1 }, .only64 = true },
        .{ .code = &.{ 0xd0, 0xe3 } },
        .{ .code = &.{ 0x66, 0xd1, 0xe3 } },
        .{ .code = &.{ 0xd1, 0xe3 } },
        .{ .code = &.{ 0x48, 0xd1, 0xe3 }, .only64 = true },
        .{ .code = &.{ 0xd3, 0xe3 } }, // A zero or variable count can leave exact flags.
        .{ .code = &.{ 0xff, 0xc3 } },
        .{ .code = &.{ 0x48, 0xff, 0xc3 }, .only64 = true },
        .{ .code = &.{ 0xff, 0xcb } },
        .{ .code = &.{ 0x48, 0xff, 0xcb }, .only64 = true },
    };
    const others = [_][]const u8{
        &.{0x90},         &.{ 0x83, 0xd2, 0 },    &.{ 0x83, 0xda, 0 }, &.{ 0xff, 0xc3 },
        &.{ 0xd1, 0xc3 }, &.{ 0x0f, 0xaf, 0xd3 }, &.{ 0xd3, 0xe3 },
    };
    const values = [_]u64{ 0, 1, 0xf, 0x7f, 0xff, 0x7fff, 0xffff, 0x7fff_ffff, 0xffff_ffff, 0x7fff_ffff_ffff_ffff, 0xffff_ffff_ffff_ffff };
    for ([_]bool{ false, true }) |compat| for (producers) |producer| for (0..32 + others.len) |consumer| {
        if (compat and producer.only64) continue;
        var source: [16]u8 = undefined;
        @memcpy(source[0..producer.code.len], producer.code);
        source[producer.code.len..][0..2].* = .{ 0xff, 0xe0 }; // JMP AX
        var third: [16]u8 = undefined;
        var n: usize = 0;
        if (consumer < 16) {
            third[0..3].* = .{ 0x0f, 0x90 + @as(u8, @intCast(consumer)), 0xc1 }; // SETcc CL
            n = 3;
        } else if (consumer < 32) {
            third[0..3].* = .{ 0x0f, 0x40 + @as(u8, @intCast(consumer - 16)), 0xd3 }; // CMOVcc EDX, EBX
            n = 3;
        } else {
            const code = others[consumer - 32];
            @memcpy(third[0..code.len], code);
            n = code.len;
        }
        third[n..][0..7].* = .{ 0xbd, 0x00, 0x04, 0x01, 0, 0xff, 0xe5 };
        n += 7;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, source[0 .. producer.code.len + 2]);
            m.code(0x10100, &.{ 0x8b, 0x16, 0xbd, 0, 2, 1, 0, 0xff, 0xe5 });
            // ADDSD has a conditional MXCSR hand-back guard even for an
            // exact result, and writes vector temporaries without flags.
            m.code(0x10200, &.{ 0xf2, 0x0f, 0x58, 0xc1, 0xbd, 0, 3, 1, 0, 0xff, 0xe5 });
            m.code(0x10300, third[0..n]);
            m.code(0x10400, &.{ 0x9c, 0x5d, 0xcc });
            _ = m.mapPage(0x30000, PTE_R | PTE_W);
            _ = m.mapPage(0x40000, PTE_R | PTE_W);
        }
        const key: u64 = @as(u64, @intFromBool(compat)) << 63;
        var blocks: [5]*kwemu.Block = undefined;
        for (&blocks, 0..) |*block, i| block.* = try ms[0].cpu.lookupIn(tier.Blocks, (0x10000 + 256 * i) | key);
        for (values, 0..) |value, vi| for ([_]u64{ 0, 1 }) |cf| {
            // Test every boundary once per producer/consumer, plus every
            // edge and incoming CF through the complete chain.
            const rounds: usize = if (vi == 0 and cf == 0) 17 else 1;
            for (0..rounds) |round| {
                const budget: u64 = if (round == 0) 128 else round;
                for (&ms) |*m| {
                    moveTestRegs(&m.regs);
                    m.regs.rip = 0x10000;
                    m.regs.rflags = (m.regs.rflags & ~@as(u64, 1)) | cf;
                    m.regs.gpr[state.RAX] = 0x10100;
                    m.regs.gpr[state.RBX] = value;
                    m.regs.gpr[state.RCX] = value & 63;
                    m.regs.gpr[state.RSI] = 0x30000;
                    m.regs.gpr[state.RSP] = 0x40800;
                    m.regs.mxcsr = if ((vi + @as(usize, @intCast(cf))) & 1 == 0) 0x1f80 else 0x1d80;
                    m.regs.ymm[0][0] = 0x3ff0_0000_0000_0000;
                    m.regs.ymm[1][0] = 0x3ff0_0000_0000_0000;
                    m.cpu.icount = 0;
                }
                const actual = ms[0].run(budget);
                try expectEqMachines(&ms[0], &ms[1], actual, ms[1].runRef(budget));
            }
        };
        if (jc.enabled) {
            const members = jc.pool(ms[0].cpu)[jc.slotIndex(blocks[0])].members;
            for (blocks) |block| {
                const index: u32 = @intCast((@intFromPtr(block) - @intFromPtr(ms[0].cpu.blocks().ptr)) / @sizeOf(kwemu.Block) + 1);
                try t.expect(std.mem.indexOfScalar(u32, &members, index) != null);
            }
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        }
    };
}

test "x64 jit: deferred flags remain precise on memory, FP, stack and IRQ exits" {
    const producers = [_][]const u8{
        &.{ 0x83, 0xc3, 1 }, // ADD EBX, 1
        &.{ 0x83, 0xd3, 1 }, // ADC EBX, 1: actual result includes incoming CF
        &.{ 0x66, 0xd1, 0xe3 }, // SHL BX, 1: CF/OF already architectural
    };
    for ([_]bool{ false, true }) |compat| for (producers) |producer| {
        var source: [16]u8 = undefined;
        @memcpy(source[0..producer.len], producer);
        source[producer.len..][0..2].* = .{ 0xff, 0xe0 };
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, source[0 .. producer.len + 2]);
            m.code(0x10100, &.{ 0x8b, 0x16, 0xbd, 0, 2, 1, 0, 0xff, 0xe5 });
            m.code(0x10200, &.{ 0xf2, 0x0f, 0x5e, 0xc1, 0xbd, 0, 3, 1, 0, 0xff, 0xe5 });
            m.code(0x10300, &.{ 0x9c, 0x5d, 0xcc });
            _ = m.mapPage(0x30000, PTE_R | PTE_W);
            _ = m.mapPage(0x40000, PTE_R | PTE_W);
        }
        const key: u64 = @as(u64, @intFromBool(compat)) << 63;
        for (0..4) |i| _ = try ms[0].cpu.lookupIn(tier.Blocks, (0x10000 + 256 * i) | key);
        for ([_]u64{ 0, 0x7fff_ffff, 0xffff_ffff }) |value| for ([_]u64{ 0, 1 }) |cf| for (0..4) |fault| {
            for (&ms) |*m| {
                moveTestRegs(&m.regs);
                m.regs.rip = 0x10000;
                m.regs.rflags = (m.regs.rflags & ~@as(u64, 1)) | cf;
                m.regs.gpr[state.RAX] = 0x10100;
                m.regs.gpr[state.RBX] = value;
                m.regs.gpr[state.RSI] = if (fault == 1) 0x70000 else 0x30000;
                m.regs.gpr[state.RSP] = if (fault == 3) 0x70000 else 0x40800;
                m.regs.mxcsr = if (fault == 2) 0x1d80 else 0x1f80;
                m.regs.ymm[0][0] = 0x3ff0_0000_0000_0000;
                m.regs.ymm[1][0] = if (fault == 2) 0 else 0x3ff0_0000_0000_0000;
                m.cpu.icount = 0;
            }
            const actual = ms[0].run(128);
            try expectEqMachines(&ms[0], &ms[1], actual, ms[1].runRef(128));
            try t.expectEqual(@as(u32, if (fault == 0) kw.KW_EV_BREAKPOINT else if (fault == 2) kw.KW_EV_FPE else kw.KW_EV_FAULT), actual);
            const counts = [_]u64{ 11, 2, 5, 8 };
            try t.expectEqual(counts[fault], ms[0].cpu.icount);
            if (fault != 0) try t.expectEqual(@as(u64, if (fault == 1) 0x10100 else if (fault == 2) 0x10200 else 0x10300), ms[0].regs.rip);
        };

        // Reuse a second chain with a doorbell store between the producer
        // and consumer. A warm store rings it inside compiled execution;
        // the next checked entry must stop with the producer's exact flags.
        for (&ms) |*m| {
            m.code(0x10100, &.{ 0x89, 0x17, 0xbd, 0, 3, 1, 0, 0xff, 0xe5 });
            m.cpu.resetCache();
        }
        var irq_blocks: [3]*kwemu.Block = undefined;
        for (&irq_blocks, [_]u64{ 0x10000, 0x10100, 0x10300 }) |*block, pc| block.* = try ms[0].cpu.lookupIn(tier.Blocks, pc | key);
        // Shared code-page marks survive earlier machines and can flag
        // reused allocator pages. Select ordinary data frames in both
        // machines: a code-store hand-back may poll immediately after the
        // store, which would not exercise the following checked entry.
        while (true) {
            var fast = true;
            for (&ms) |*m| {
                try t.expect(m.next + 4096 <= m.mem.len);
                const pa = m.frame();
                m.slot(0x30000).* = ((pa >> 12) << 10) | PTE_V | PTE_R | PTE_W | PTE_U | PTE_A | PTE_D;
                m.cpu.flushRange(0x30000, 0x31000);
                _ = try m.cpu.storeChk(u32, 0x30000, 0);
                m.cpu.finishSmc();
                fast = (m.cpu.writeFast(0x30000, 4) != null) and fast;
            }
            if (fast) break;
        }
        for (&ms) |*m| m.cpu.irq_pending = @ptrCast(@alignCast(m.mapPage(0x30000, PTE_R | PTE_W).ptr));
        for ([_]u64{ 0, 0x7fff_ffff, 0xffff_ffff }) |value| for ([_]u64{ 0, 1 }) |cf| for ([_]u64{ 0, 1 }) |ring| {
            for (&ms) |*m| {
                moveTestRegs(&m.regs);
                m.regs.rip = 0x10000;
                m.regs.rflags = (m.regs.rflags & ~@as(u64, 1)) | cf;
                m.regs.gpr[state.RAX] = 0x10100;
                m.regs.gpr[state.RBX] = value;
                m.regs.gpr[state.RDX] = ring;
                m.regs.gpr[state.RDI] = 0x30000;
                m.regs.gpr[state.RSP] = 0x40800;
                m.regs.mxcsr = 0x1f80;
                std.mem.writeInt(u32, m.mapPage(0x30000, PTE_R | PTE_W)[0..4], 0, .little);
                m.cpu.icount = 0;
            }
            const actual = ms[0].run(128);
            try expectEqMachines(&ms[0], &ms[1], actual, ms[1].runRef(128));
            try t.expectEqual(@as(u32, if (ring == 0) kw.KW_EV_BREAKPOINT else kw.KW_EV_INTERRUPT), actual);
            if (ring == 1) {
                try t.expectEqual(@as(u64, 0x10300), ms[0].regs.rip);
                try t.expectEqual(@as(u64, 5), ms[0].cpu.icount);
            }
        };
        if (jc.enabled) {
            try t.expect(jitStats(&ms[0]).compiles != 0);
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
            const members = jc.pool(ms[0].cpu)[jc.slotIndex(irq_blocks[0])].members;
            // With chaining a hot block does not join a region that has
            // several live members (`findRegion`): it gets its own module.
            if (!ms[0].cpu.priv.jit.chain) for (irq_blocks) |block| {
                const index: u32 = @intCast((@intFromPtr(block) - @intFromPtr(ms[0].cpu.blocks().ptr)) / @sizeOf(kwemu.Block) + 1);
                if (std.mem.indexOfScalar(u32, &members, index) == null)
                    std.debug.print("deferred IRQ region missing pc={x}, compat={}, producer={any}, members={any}\n", .{ block.pc, compat, producer, members });
                try t.expect(std.mem.indexOfScalar(u32, &members, index) != null);
            };
        }
    };
}

test "x64 jit: mixed deferred kinds share a helper and survive member self branches" {
    const producers = [_][]const u8{
        &.{0x90},
        &.{ 0x80, 0xc3, 1 },
        &.{ 0x66, 0x83, 0xc3, 1 },
        &.{ 0x83, 0xc3, 1 },
        &.{ 0x48, 0x83, 0xc3, 1 },
        &.{ 0x80, 0xeb, 1 },
        &.{ 0x66, 0x83, 0xeb, 1 },
        &.{ 0x83, 0xeb, 1 },
        &.{ 0x48, 0x83, 0xeb, 1 },
        &.{ 0x84, 0xdb },
        &.{ 0x66, 0x85, 0xdb },
        &.{ 0x85, 0xdb },
        &.{ 0x48, 0x85, 0xdb },
        &.{ 0xd0, 0xe3 },
        &.{ 0x66, 0xd1, 0xe3 },
    };
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            for (producers, 0..) |producer, i| {
                if (compat and producer[0] == 0x48) continue;
                var code: [16]u8 = undefined;
                @memcpy(code[0..producer.len], producer);
                code[producer.len..][0..2].* = .{ 0xff, 0xe0 };
                m.code(0x10000 + 64 * i, code[0 .. producer.len + 2]);
            }
            // A preserving load, carry/parity consumers and a carry producer.
            // JMP AX first enters this member and then branches to itself.
            m.code(0x10f00, &.{ 0x8b, 0x16, 0x0f, 0x92, 0xc2, 0x0f, 0x9a, 0xc6, 0x83, 0xd3, 1, 0xff, 0xe0 });
            _ = m.mapPage(0x30000, PTE_R | PTE_W);
        }
        const key: u64 = @as(u64, @intFromBool(compat)) << 63;
        var blocks: [jc.max_members]?*kwemu.Block = @splat(null);
        for (producers, 0..) |producer, i| {
            if (compat and producer[0] == 0x48) continue;
            blocks[i] = try ms[0].cpu.lookupIn(tier.Blocks, (0x10000 + 64 * i) | key);
        }
        blocks[producers.len] = try ms[0].cpu.lookupIn(tier.Blocks, 0x10f00 | key);
        for (producers, 0..) |producer, i| {
            if (compat and producer[0] == 0x48) continue;
            for ([_]u64{ 0, 0x7f, 0xff, 0xffff, 0x7fff_ffff, 0xffff_ffff, 0xffff_ffff_ffff_ffff }) |value| for ([_]u64{ 0, 1 }) |cf| for (0..25) |round| {
                for (&ms) |*m| {
                    moveTestRegs(&m.regs);
                    m.regs.rip = 0x10000 + 64 * i;
                    m.regs.rflags = (m.regs.rflags & ~@as(u64, 1)) | cf;
                    m.regs.gpr[state.RAX] = 0x10f00;
                    m.regs.gpr[state.RBX] = value;
                    m.regs.gpr[state.RSI] = 0x30000;
                    m.cpu.icount = 0;
                }
                const budget: u64 = if (round == 0) 128 else round;
                const actual = ms[0].run(budget);
                try expectEqMachines(&ms[0], &ms[1], actual, ms[1].runRef(budget));
            };
        }
        if (jc.enabled) {
            const members = jc.pool(ms[0].cpu)[jc.slotIndex(blocks[0].?)].members;
            for (blocks) |maybe_block| if (maybe_block) |block| {
                const index: u32 = @intCast((@intFromPtr(block) - @intFromPtr(ms[0].cpu.blocks().ptr)) / @sizeOf(kwemu.Block) + 1);
                try t.expect(std.mem.indexOfScalar(u32, &members, index) != null);
            };
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        }
    }
}

test "x64 jit: deferred loop flags survive a later MXCSR change before a head fault" {
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |overflow| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            // The first ADD overwrites flags, but the following iteration
            // can fault before reaching it: LDMXCSR changes the FP guard
            // after that ADD, and the last ADD leaves different flags.
            m.code(0x10000, &.{
                0xf2, 0x0f, 0x10, 0xc2, // MOVSD XMM0, XMM2
                0xf2, 0x0f, 0x5e, 0xc1, // DIVSD XMM0, XMM1
                0x83, 0xc3, 1, // ADD EBX, 1
                0x0f, 0xae, 0x16, // LDMXCSR [SI]
                0x66, 0x0f, 0xef, 0xc9, // PXOR XMM1, XMM1
                0x83, 0xc2, 1, // ADD EDX, 1
                0xeb, 0xe9, // JMP 0x10000
            });
            _ = m.mapPage(0x30000, PTE_R | PTE_W);
        }
        for ([_]bool{ false, true }) |fault| {
            for (&ms) |*m| {
                moveTestRegs(&m.regs);
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RBX] = if (overflow) 0 else 0x7fff_ffff;
                m.regs.gpr[state.RDX] = if (overflow) 0x7fff_ffff else 0;
                m.regs.gpr[state.RSI] = 0x30000;
                m.regs.ymm[1][0] = 0x3ff0_0000_0000_0000;
                m.regs.ymm[2][0] = 0x3ff0_0000_0000_0000;
                m.regs.mxcsr = 0x1f80;
                std.mem.writeInt(u32, m.mapPage(0x30000, PTE_R | PTE_W)[0..4], if (fault) 0x1d80 else 0x1f80, .little);
                m.cpu.icount = 0;
            }
            const entries: u64 = if (jc.enabled) jitStats(&ms[0]).entries else 0;
            const budget: u64 = if (fault) 128 else 42;
            const actual = ms[0].run(budget);
            try expectEqMachines(&ms[0], &ms[1], actual, ms[1].runRef(budget));
            try t.expectEqual(@as(u32, if (fault) kw.KW_EV_FPE else kw.KW_EV_BUDGET), actual);
            try t.expectEqual(@as(u64, if (fault) 8 else 42), ms[0].cpu.icount);
            try t.expectEqual(@as(u64, if (fault) 0x10004 else 0x10000), ms[0].regs.rip);
            // The first division must run compiled and take the back edge;
            // an initially exceptional operand would hand back too early.
            if (fault and jc.enabled) try t.expectEqual(entries + 1, jitStats(&ms[0]).entries);
        }
        if (jc.enabled) {
            const key: u64 = @as(u64, @intFromBool(compat)) << 63;
            const block = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | key);
            try t.expect(emit_mod.C.selfLoop(ms[0].cpu, block));
            try t.expect(jitStats(&ms[0]).entries != 0);
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        }
    };
}

test "x64 jit: indirect region search keeps full targets, exact exits and every entry guard" {
    if (!jc.enabled) return error.SkipZigTest;
    const endings = [_][]const u8{
        &.{ 0xff, 0xe0 }, // JMP AX
        &.{ 0xff, 0x20 }, // JMP [AX]
        &.{ 0xff, 0xd0 }, // CALL AX
        &.{ 0xff, 0x10 }, // CALL [AX]
        &.{0xc3}, // RET
    };
    for ([_]bool{ false, true }) |compat| for ([_]usize{ 2, 3, 7, 8, 15, 16 }) |count| for (endings, 0..) |ending, form| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        const key: u64 = @as(u64, @intFromBool(compat)) << 63;
        // The owner is in the middle of the PC order. Membership order
        // must not be treated as a sorted target list.
        const start: u64 = 0x10000 + (count / 2) * 64;
        for (&ms) |*m| {
            for (0..count) |i| {
                const pc = 0x10000 + i * 64;
                // A region's RET searches only members that follow a call
                // (branch.isCallReturnSite); a CALL rel32 right before each
                // member, never executed, makes every member one. A member
                // at a page start counts as one already.
                if (i != 0) m.code(pc - 5, &.{ 0xe8, 0, 0, 0, 0 });
                if (pc == start) {
                    var code: [5]u8 = .{ 0x83, 0xc3, 1, 0, 0 };
                    @memcpy(code[3..][0..ending.len], ending);
                    m.code(pc, code[0 .. 3 + ending.len]);
                } else m.code(pc, &.{ 0x83, 0xc2, 1, 0xff, 0xe5 });
            }
        }
        // Calls must use actual fast writable frames, even when earlier
        // machines left shared code marks on allocator-reused pages.
        for ([_]u64{ 0x30000, 0x40000 }) |va| while (true) {
            var fast = true;
            for (&ms) |*m| {
                try t.expect(m.next + 4096 <= m.mem.len);
                const pa = m.frame();
                m.slot(va).* = ((pa >> 12) << 10) | PTE_V | PTE_R | PTE_W | PTE_U | PTE_A | PTE_D;
                m.cpu.flushRange(va, va + 4096);
                _ = try m.cpu.storeChk(u64, va, 0);
                m.cpu.finishSmc();
                fast = (m.cpu.writeFast(va, 8) != null) and fast;
            }
            if (fast) break;
        };
        // Match run's entry housekeeping before bypassing its dispatcher.
        // Preparing allocator-reused data frames can publish an epoch;
        // direct entry must begin with validated decoded blocks.
        for (&ms) |*m| try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), m.run(0));
        const source = try ms[0].cpu.lookupIn(tier.Blocks, start | key);
        for (0..count) |i| _ = try ms[0].cpu.lookupIn(tier.Blocks, (0x10000 + i * 64) | key);
        try t.expect(emit_mod.C.ready(ms[0].cpu, source) == .compiled);
        const members = jc.pool(ms[0].cpu)[jc.slotIndex(source)].members;
        var member_count: usize = 0;
        for (members) |member| member_count += @intFromBool(member != 0);
        try t.expectEqual(count, member_count);
        for (0..count + 7) |which| {
            const external = [_]u64{ 0xffff, 0x10001, 0x10020, 0x10000 + count * 64, 0x10400, 0x20000, if (compat) 0x20040 else 0x1_0000_0000 + start };
            const pc: u64 = if (which < count) 0x10000 + which * 64 else external[which - count];
            const target = if (which < count) try ms[0].cpu.lookupIn(tier.Blocks, pc | key) else null;
            for (0..6) |guard| {
                if (target == null and guard != 0) continue;
                if (target == source and (guard == 2 or guard == 3)) continue;
                for (&ms) |*m| {
                    moveTestRegs(&m.regs);
                    m.regs.rip = start;
                    m.regs.gpr[state.RAX] = if (form == 1 or form == 3) 0x30000 else pc;
                    m.regs.gpr[state.RBP] = start;
                    m.regs.gpr[state.RBX] = 0xffff_ffff;
                    m.regs.gpr[state.RSP] = 0x40800;
                    m.cpu.icount = 0;
                    for ([_]u64{ 0x30000, 0x407f0, 0x407f8, 0x40800, 0x40808 }) |va| {
                        _ = try m.cpu.storeChk(u64, va, pc);
                        m.cpu.finishSmc();
                        _ = try m.cpu.load(u64, va);
                        try t.expect(m.cpu.writeFast(va, 8) != null);
                    }
                    if (compat) {
                        _ = try m.cpu.storeChk(u32, 0x40804, @intCast(pc));
                        m.cpu.finishSmc();
                    }
                }
                for (&ms) |*m| try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), m.run(0));
                for (0..count) |i| _ = try ms[0].cpu.lookupIn(tier.Blocks, (0x10000 + i * 64) | key);
                const old_op = if (target) |b| b.op else 0;
                const old_gen = if (target) |b| b.tgen else 0;
                if (guard == 2) target.?.op +%= 1;
                if (guard == 3) target.?.tgen = std.math.maxInt(u64);
                var irq: u32 = @intFromBool(guard == 1);
                ms[0].cpu.irq_pending = &irq;
                const old_epoch_ptr = ms[0].cpu.priv.x64.epoch_ptr;
                var changed_epoch = ms[0].cpu.priv.x64.seen_epoch +% 1;
                if (guard == 5) ms[0].cpu.priv.x64.epoch_ptr = @intFromPtr(&changed_epoch);
                const extra: u64 = if (guard == 0) 0 else if (guard == 4) 2 else 100;
                const ret = enterCaughtUp(ms[0].cpu, source, &ms[0].regs.gpr, extra);
                ms[0].cpu.irq_pending = null;
                ms[0].cpu.priv.x64.epoch_ptr = old_epoch_ptr;
                if (target) |b| {
                    b.op = old_op;
                    b.tgen = old_gen;
                }
                const retired: u64 = if (guard == 4) 4 else 2;
                try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), ms[1].runRef(retired));
                const expected: u64 = if (target == null) jc.code_done else jc.code_done_stop;
                errdefer std.debug.print("indirect search compat={} count={} form={} target={x} guard={} ret={x} source/op/gen={x}/{x}/{x} target_ninsn/op/gen={x}/{x}/{x} epoch/seen={x}/{x}\n", .{ compat, count, form, pc, guard, ret, source.pc, source.op, source.tgen, if (target) |b| b.ninsn else 0, old_op, old_gen, kwemu.x64_code_epoch.v, ms[0].cpu.priv.x64.seen_epoch });
                try t.expectEqual(expected, ret & 0xff);
                try t.expectEqual(extra - (retired - 2), ret >> 8);
                try t.expectEqual(@as(u64, 0), ms[0].cpu.icount);
                try t.expectEqual(retired, ms[1].cpu.icount);
                try t.expectEqual(if (guard == 4) target.? else source, jc.lastBlock(ms[0].cpu));
                try t.expectEqualSlices(u8, std.mem.asBytes(&ms[1].regs), std.mem.asBytes(&ms[0].regs));
                try t.expectEqualSlices(u8, ms[1].mem, ms[0].mem);
            }
        }
        try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    };
}

test "x64 jit: memory flag producers preserve incoming state until all checks pass" {
    if (!jc.enabled) return error.SkipZigTest;
    const cases = [_]struct { opcode: u8, writes: bool }{
        .{ .opcode = 0x13, .writes = false }, // ADC EDX, [EDI]
        .{ .opcode = 0x1b, .writes = false }, // SBB EDX, [EDI]
        .{ .opcode = 0x11, .writes = true }, // ADC [EDI], EDX
        .{ .opcode = 0x19, .writes = true }, // SBB [EDI], EDX
    };
    for ([_]bool{ false, true }) |compat| for (cases) |form| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, &.{ 0x83, 0xc3, 1, 0xff, 0xe0 }); // ADD EBX, 1; JMP AX
            m.code(0x10100, &.{ form.opcode, 0x17, 0x0f, 0x9a, 0xc5, 0xcc }); // producer; SETP CH; INT3
            _ = m.mapPage(0x30000, PTE_R | PTE_W);
            _ = m.mapPage(0x40000, PTE_R);
        }
        // Ensure the success case reaches a compiled store, including
        // after allocator reuse from other machines that marked code.
        while (true) {
            var fast = true;
            for (&ms) |*m| {
                try t.expect(m.next + 4096 <= m.mem.len);
                const pa = m.frame();
                m.slot(0x30000).* = ((pa >> 12) << 10) | PTE_V | PTE_R | PTE_W | PTE_U | PTE_A | PTE_D;
                m.cpu.flushRange(0x30000, 0x31000);
                _ = try m.cpu.storeChk(u64, 0x30000, 0);
                m.cpu.finishSmc();
                fast = (m.cpu.writeFast(0x30000, 8) != null) and fast;
            }
            if (fast) break;
        }
        for (&ms) |*m| try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), m.run(0));
        const key: u64 = @as(u64, @intFromBool(compat)) << 63;
        const source = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | key);
        const target = try ms[0].cpu.lookupIn(tier.Blocks, 0x10100 | key);
        try t.expect(emit_mod.C.ready(ms[0].cpu, source) == .compiled);
        try t.expect(jc.slotOf(source) != 0 and jc.slotOf(source) == jc.slotOf(target));
        for ([_]u64{ 0xf, 0x7fff_ffff, 0xffff_ffff }) |value| for (0..6) |scenario| {
            for (&ms) |*m| {
                moveTestRegs(&m.regs);
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RAX] = 0x10100;
                m.regs.gpr[state.RBX] = value;
                m.regs.gpr[state.RDX] = 0xffff_ffff;
                m.regs.gpr[state.RDI] = switch (scenario) {
                    0 => 0x30000,
                    1 => 0x30fff, // crosses into an unmapped page
                    2 => 0x50000, // first byte unmapped
                    3, 5 => 0x30001, // unaligned: #AC with a present page, or AC clear
                    else => 0x40000, // write-protected
                };
                if (scenario == 3) m.regs.rflags |= 0x40000;
                m.cpu.icount = 0;
                _ = try m.cpu.storeChk(u64, 0x30000, 0x101);
                m.cpu.finishSmc();
                _ = try m.cpu.load(u32, 0x30000);
                _ = try m.cpu.load(u32, 0x40000);
            }
            const n = jitStats(&ms[0]).entries;
            const actual = ms[0].run(128);
            try expectEqMachines(&ms[0], &ms[1], actual, ms[1].runRef(128));
            const fault = (scenario != 0 and scenario < 4) or (scenario == 4 and form.writes);
            try t.expectEqual(@as(u32, if (scenario == 3) kw.KW_EV_GPF else if (fault) kw.KW_EV_FAULT else kw.KW_EV_BREAKPOINT), actual);
            try t.expectEqual(@as(u64, if (fault) 2 else 5), ms[0].cpu.icount);
            // Compiled code ran the producer, except with EFLAGS.AC set
            // (state.Priv.easy_seg).
            try t.expectEqual(@as(u64, if (scenario == 3) 0 else 1), jitStats(&ms[0]).entries - n);
            if (fault) try t.expectEqual(@as(u64, 0x10100), ms[0].regs.rip);
        };
    };
}

test "x64 jit: module chains charge the destination and preserve mode and flags" {
    if (!jc.enabled) return error.SkipZigTest;
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, &.{ 0x83, 0xc3, 1, 0xff, 0xe0 }); // ADD EBX,1; JMP AX
            m.code(0x20000, &.{ 0x83, 0xd2, 0, 0xff, 0xe5 }); // ADC EDX,0; JMP BP
            try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), m.run(0));
            m.cpu.priv.jit.region_max = 1;
            m.cpu.priv.jit.grow_threshold = 0;
        }
        const key: u64 = @as(u64, @intFromBool(compat)) << 63;
        const source = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | key);
        const target = try ms[0].cpu.lookupIn(tier.Blocks, 0x20000 | key);
        try t.expect(emit_mod.C.ready(ms[0].cpu, source) == .compiled);
        try t.expect(emit_mod.C.ready(ms[0].cpu, target) == .compiled);
        try t.expect(jc.slotIndex(source) != jc.slotIndex(target));
        for (0..4) |guard| {
            // A chained entry goes through the transfer cache, which only
            // `enter` fills: enter the target once (no extra budget).
            moveTestRegs(&ms[0].regs);
            ms[0].regs.gpr[state.RBP] = 0x10000;
            _ = enterCaughtUp(ms[0].cpu, target, &ms[0].regs.gpr, 0);
            for (&ms) |*m| {
                moveTestRegs(&m.regs);
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RAX] = 0x20000;
                m.regs.gpr[state.RBP] = 0x10000;
                m.regs.gpr[state.RBX] = 0xffff_ffff;
                m.cpu.icount = 0;
            }
            // An invalidation (a flush, a store into code) clears the cache.
            if (guard == 2) jc.clearXfer(ms[0].cpu);
            var irq: u32 = @intFromBool(guard == 1);
            ms[0].cpu.irq_pending = &irq;
            const extra: u64 = if (guard == 3) 1 else 2;
            const ret = enterCaughtUp(ms[0].cpu, source, &ms[0].regs.gpr, extra);
            ms[0].cpu.irq_pending = null;
            const chained = ms[0].cpu.priv.jit.chain and guard == 0;
            const retired: u64 = if (chained) 4 else 2;
            try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), ms[1].runRef(retired));
            try t.expectEqual(extra - (retired - 2), ret >> 8);
            try t.expectEqual(if (chained) target else source, jc.lastBlock(ms[0].cpu));
            try t.expectEqualDeep(ms[1].regs, ms[0].regs);
        }
    }
}

fn moduleFunctionCount(bytes: []const u8) !u32 {
    var pos: usize = 8;
    while (pos < bytes.len) {
        const section = bytes[pos];
        pos += 1;
        var len: u32 = 0;
        var shift: u5 = 0;
        while (true) {
            const byte = bytes[pos];
            pos += 1;
            len |= @as(u32, byte & 0x7f) << shift;
            if (byte < 0x80) break;
            shift += 7;
        }
        if (section == 3) return bytes[pos]; // this fixture has <128 functions
        pos += len;
    }
    return error.MissingFunctionSection;
}

test "x64 jit: v2 clusters share flag recovery and store the architectural PC" {
    if (!jc.enabled) return error.SkipZigTest;
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, &.{ 0x83, 0xc3, 1, 0xff, 0xe0 });
            m.code(0x10100, &.{ 0x83, 0xd2, 0, 0xcc });
            try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), m.run(0));
        }
        const key: u64 = @as(u64, @intFromBool(compat)) << 63;
        const source = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | key);
        const target = try ms[0].cpu.lookupIn(tier.Blocks, 0x10100 | key);
        try t.expect(emit_mod.C.ready(ms[0].cpu, source) == .compiled);
        try t.expectEqual(jc.slotOf(source), jc.slotOf(target));
        const st = &ms[0].cpu.priv.jit;
        if (st.caps & jc.cap_v2 != 0) {
            // f, two separate clusters, and one shared flag helper. This
            // prevents a v1 fallback from satisfying the differential.
            try t.expectEqual(@as(u32, 4), try moduleFunctionCount(st.buf[0..jc.pool(ms[0].cpu)[jc.slotIndex(source)].size]));
        }
        for (1..8) |budget| {
            for (&ms) |*m| {
                moveTestRegs(&m.regs);
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RAX] = 0x10100;
                m.regs.gpr[state.RBX] = 0xffff_ffff;
                m.cpu.icount = 0;
            }
            const actual = ms[0].run(budget);
            try expectEqMachines(&ms[0], &ms[1], actual, ms[1].runRef(budget));
        }
        // A stack return can reach the source again. Its conservative edge
        // closes the cycle, retaining deferred state within one cluster.
        ms[0].code(0x10100, &.{ 0x83, 0xd2, 0, 0xc3 });
        ms[0].cpu.resetCache();
        try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), ms[0].run(0));
        const cyclic = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | key);
        _ = try ms[0].cpu.lookupIn(tier.Blocks, 0x10100 | key);
        try t.expect(emit_mod.C.ready(ms[0].cpu, cyclic) == .compiled);
        try t.expectEqual(@as(u32, 2), try moduleFunctionCount(st.buf[0..jc.pool(ms[0].cpu)[jc.slotIndex(cyclic)].size]));
    }
}

test "x64 jit: chaining returns debug changes and SS shadows to the dispatcher" {
    if (!jc.enabled) return error.SkipZigTest;
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |shadow| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        const next: u64 = if (shadow) 0x10002 else 0x10001;
        for (&ms) |*m| {
            m.code(0x10000, if (shadow) &.{ 0x8e, 0xd0 } else &.{0x9d});
            m.code(next, &.{ 0x83, 0xc3, 1, 0xff, 0xe5 });
            m.setupStack(0x40000);
            const sp = m.regs.gpr[state.RSP];
            if (compat) try m.cpu.store(u32, sp, 0x302) else try m.cpu.store(u64, sp, 0x302);
            m.cpu.finishSmc();
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RAX] = 0x2b;
            m.regs.gpr[state.RBP] = next;
            try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), m.run(0));
            m.cpu.priv.jit.region_max = 1;
            m.cpu.priv.jit.grow_threshold = 0;
        }
        const key: u64 = @as(u64, @intFromBool(compat)) << 63;
        const source = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | key);
        const target = try ms[0].cpu.lookupIn(tier.Blocks, next | key);
        try t.expect(emit_mod.C.ready(ms[0].cpu, source) == .compiled);
        try t.expect(emit_mod.C.ready(ms[0].cpu, target) == .compiled);
        const ret = enterCaughtUp(ms[0].cpu, source, &ms[0].regs.gpr, 100);
        _ = ms[1].runRef(1);
        const refund: u64 = if (ret & 0xff >= jc.code_side) source.ninsn - ((ret & 0xff) - jc.code_side + 1) else 0;
        try t.expectEqual(100 + source.ninsn - 1, (ret >> 8) + refund);
        try t.expectEqual(source, jc.lastBlock(ms[0].cpu));
        try t.expectEqualDeep(ms[1].regs, ms[0].regs);
        try t.expectEqual(shadow, ms[0].regs.interrupt_shadow != 0);
        try t.expectEqual(!shadow, ms[0].cpu.priv.x64.debug_changed);
    };
}

test "x64 jit: far returns select the destination mode before chaining" {
    if (!jc.enabled) return error.SkipZigTest;
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, if (compat) &.{0xcb} else &.{ 0x48, 0xcb });
            m.code(0x20000, &.{ 0x48, 0x83, 0xc0, 1, 0xcc }); // REX or DEC EAX
            m.setupStack(0x40000);
            const sp = m.regs.gpr[state.RSP];
            if (compat) {
                try m.cpu.store(u32, sp, 0x20000);
                try m.cpu.store(u32, sp + 4, 0x33);
            } else {
                try m.cpu.store(u64, sp, 0x20000);
                try m.cpu.store(u64, sp + 8, 0x23);
            }
            m.cpu.finishSmc();
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RAX] = 0xffff_ffff;
            try t.expectEqual(@as(u32, kw.KW_EV_BUDGET), m.run(0));
        }
        const key: u64 = @as(u64, @intFromBool(compat)) << 63;
        // Install both decodes at the same VA. A wrong-mode chain must not
        // pass merely because its destination was not compiled yet.
        for ([_]u64{ 0, @as(u64, 1) << 63 }) |mode| {
            const b = try ms[0].cpu.lookupIn(tier.Blocks, 0x20000 | mode);
            try t.expect(emit_mod.C.ready(ms[0].cpu, b) == .compiled);
        }
        const source = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | key);
        try t.expect(emit_mod.C.ready(ms[0].cpu, source) == .compiled);
        const actual = ms[0].run(20);
        try expectEqMachines(&ms[0], &ms[1], actual, ms[1].runRef(20));
        try t.expectEqual(@as(u64, @intFromBool(!compat)), ms[0].regs.is_compat);
    }
}

test "x64 jit: aligned 16-byte vector moves take the stripe seqlock on SMP builds" {
    const mem_mod = @import("mem.zig");
    const O = @import("../ops.zig");
    const visible = @hasDecl(state, "stripes16");
    // The stripe sequence of a host address (state.zig stripe16).
    const Stripes = struct {
        fn seqOf(host: u64) *u32 {
            if (!visible) unreachable;
            return &state.stripes16[@intCast((host >> 4) & 63)].seq;
        }
    };
    if (visible) {
        // Compiled code computes the stripe as state.zig's lock16 takes it.
        for ([_]u64{ 0, 16, 0x1230, 0x7ff0, 0x10_0000 + 0x3f0, 0xdead_beef_0 }) |h| {
            const p = state.lock16(h);
            state.unlock16(p);
            try t.expectEqual(@intFromPtr(Stripes.seqOf(h)), @intFromPtr(p));
        }
    }
    // movdqa xmm0, [rdi]; movdqa [rsi], xmm0; vmovdqa xmm1, [rdi+16];
    // vmovdqa [rsi+16], xmm1; movaps [rsi+32], xmm0; movdqu [rsi+48], xmm1;
    // int3. The six accesses use stripes 0, 4, 1, 5, 6 and 7 (one each).
    const code = [_]u8{
        0x66, 0x0f, 0x6f, 0x07,
        0x66, 0x0f, 0x7f, 0x06,
        0xc5, 0xf9, 0x6f, 0x4f, 0x10,
        0xc5, 0xf9, 0x7f, 0x4e, 0x10,
        0x0f, 0x29, 0x46, 0x20,
        0xf3, 0x0f, 0x7f, 0x4e, 0x30,
        0xcc,
    };
    const stripe_va = [_]u64{ 0x20000, 0x20040, 0x20010, 0x20050, 0x20060, 0x20070 };
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        var host_page: u64 = 0;
        for (&ms, 0..) |*m, i| {
            m.setupStack(0x40000);
            m.code(0x10000, &code);
            const data = m.mapPage(0x20000, PTE_R | PTE_W);
            for (data, 0..) |*x, j| x.* = @truncate(j *% 37 +% 11);
            if (i == 0) host_page = @intFromPtr(data.ptr);
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RDI] = 0x20000;
            m.regs.gpr[state.RSI] = 0x20040;
        }
        var before: [stripe_va.len]u32 = @splat(0);
        if (visible) {
            for (stripe_va, 0..) |va, j| before[j] = @atomicLoad(u32, Stripes.seqOf(host_page + (va & 0xfff)), .seq_cst);
        }
        try expectMoveComplete(&ms);
        const key = 0x10000 | (@as(u64, @intFromBool(compat)) << 63);
        const blk = try ms[0].cpu.lookupIn(tier.Blocks, key);
        const ops_of = ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(blk.op)..][0..blk.n];
        for ([_]usize{ 0, 1, 2, 3, 4 }) |k| try t.expect(mem_mod.isV16Atomic(ops_of[k]) == state.smp);
        try t.expect(!mem_mod.isV16Atomic(ops_of[5]));
        // On SMP builds every aligned store takes and releases its stripe
        // (+2), in each machine (the stripes are keyed by the page offset);
        // loads and the unaligned store leave theirs alone. On one CPU no
        // stripe moves.
        if (visible) {
            for (stripe_va, 0..) |va, j| {
                const now = @atomicLoad(u32, Stripes.seqOf(host_page + (va & 0xfff)), .seq_cst);
                const takes = state.smp and (j == 1 or j == 3 or j == 4);
                try t.expectEqual(before[j] +% @as(u32, if (takes) 4 else 0), now);
            }
        }
        const compiled = jc.enabled and jc.simd_ok and emit_mod.C.ready(ms[0].cpu, blk) == .compiled;
        if (!compiled) continue;
        // Another CPU holds the stripe of access j: compiled code hands that
        // op back before changing anything (the decoded tier then waits).
        // On one CPU the stripes are not looked at: the block runs to the
        // INT3, which compiled code hands back. Without the stripes' address
        // an SMP build hands back every aligned access (op 0 first).
        for (stripe_va, 0..) |va, j| {
            const saved = ms[0].regs;
            const seq: ?*u32 = if (visible) Stripes.seqOf(host_page + (va & 0xfff)) else null;
            const saved_seq = if (seq) |p| @atomicLoad(u32, p, .seq_cst) else 0;
            if (seq) |p| @atomicStore(u32, p, saved_seq | 1, .seq_cst);
            const ret = enterCaughtUp(ms[0].cpu, blk, &ms[0].regs.gpr, 100);
            if (seq) |p| @atomicStore(u32, p, saved_seq, .seq_cst);
            const op_k: u64 = if (j == 5) 6 else j;
            const want: u64 = if (state.smp and j != 5) (if (mem_mod.v16_inline) op_k else 0) else if (state.smp and !mem_mod.v16_inline) 0 else 6;
            errdefer std.debug.print("compat={} access={} ret={x}\n", .{ compat, j, ret });
            try t.expectEqual(want, ret & 0xff);
            ms[0].regs = saved;
        }
    }
}

test "x64 jit: an untracked write to a crossing instruction's first page takes effect after a flush" {
    const O = @import("../ops.zig");
    // A kernel write that bypasses store tracking (ptrace POKETEXT,
    // /proc/PID/mem: copy_to_user_page) is followed by a flush of the
    // page's TLB entries (flush_icache_user_page). The block holding a
    // crossing instruction is keyed and validated on its first page only,
    // so that flush must make it see the new first-page bytes.
    // start: add ecx, 1; mov eax, 0x44332211 (split bytes before 0x11000);
    // add ebx, eax; dec edi; jnz start; int3
    for ([_]bool{ false, true }) |compat| for (1..5) |split| for (0..3) |what| {
        const code = [_]u8{ 0x83, 0xc1, 0x01, 0xb8, 0x11, 0x22, 0x33, 0x44, 0x01, 0xc3, 0xff, 0xcf, 0x75, 0xf2, 0xcc };
        const start: u64 = 0x11000 - 3 - split;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.setupStack(0x40000);
            m.code(start, &code);
            m.regs.rip = start;
            m.regs.gpr[state.RDI] = 400;
        }
        var a = ms[0].run(300);
        var b = ms[1].runRef(300);
        errdefer std.debug.print("untracked compat={} split={} what={}\n", .{ compat, split, what });
        try expectEqMachines(&ms[0], &ms[1], a, b);
        if (jc.enabled) {
            const blk = try ms[0].cpu.lookupIn(tier.Blocks, start | (@as(u64, @intFromBool(compat)) << 63));
            const o = ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(blk.op)..][0..blk.n];
            try t.expectEqual(O.H.cross, o[1].h);
            try t.expect(emit_mod.C.ready(ms[0].cpu, blk) == .compiled);
        }
        // The write goes straight to the frame (no tracked store), then the
        // first page's TLB entries are flushed: 0, the crossing MOV's last
        // first-page byte (its opcode at split 1: MOV EDX instead); 1, the
        // ADD before it; 2, both, flushing both pages.
        for (&ms) |*m| {
            const page = m.bytes((m.slot(0x10000).* >> 10) << 12);
            const mov_last: usize = 0xfff;
            if (what != 1) page[mov_last] = if (split == 1) 0xba else page[mov_last] ^ 0x5a;
            if (what != 0) page[0x1000 - 3 - split + 2] = 3;
            m.cpu.flushRange(0x10000, if (what == 2) 0x12000 else 0x11000);
        }
        a = ms[0].run(5000);
        b = ms[1].runRef(5000);
        try expectEqMachines(&ms[0], &ms[1], a, b);
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        // The new bytes ran: the old ones leave EBX = 400 * 0x44332211 and
        // ECX = 400 (with EDX = 0 at split 1).
        if (what != 1) try t.expect(ms[0].regs.gpr[state.RBX] != @as(u64, @as(u32, @truncate(400 *% @as(u64, 0x44332211)))) or split == 1);
        if (what != 1 and split == 1) try t.expect(ms[0].regs.gpr[state.RDX] != 0);
        if (what != 0) try t.expect(ms[0].regs.gpr[state.RCX] != 400);
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    };
}

test "x64 jit: CMOVcc, SETcc and IMUL-immediate with memory operands and MOV moffs match the reference" {
    const O = @import("../ops.zig");
    // forms[i]: bytes after optional 66/REX.W prefixes; ModRM forms use
    // [rbx+8] (or [ebx+8]); moffs forms (`abs`) take the operand's address
    // after them, of the address size (64-bit mode: 8 bytes, 4 with 67;
    // compatibility mode: 4, 2 with 67).
    const Form = struct { b: []const u8, abs: bool = false, rip: bool = false, imm: []const u8 = &.{}, h: O.H };
    const forms = [_]Form{
        .{ .b = &.{ 0x0f, 0x44, 0x53, 0x08 }, .h = .cmov_m }, // cmove edx, [rbx+8]
        .{ .b = &.{ 0x0f, 0x45, 0x53, 0x08 }, .h = .cmov_m }, // cmovne
        .{ .b = &.{ 0x0f, 0x42, 0x53, 0x08 }, .h = .cmov_m }, // cmovb
        .{ .b = &.{ 0x0f, 0x4c, 0x53, 0x08 }, .h = .cmov_m }, // cmovl
        .{ .b = &.{ 0x0f, 0x94, 0x43, 0x08 }, .h = .setcc_m }, // sete [rbx+8]
        .{ .b = &.{ 0x0f, 0x9f, 0x43, 0x08 }, .h = .setcc_m }, // setg
        .{ .b = &.{ 0x0f, 0x92, 0x43, 0x09 }, .h = .setcc_m }, // setb [rbx+9]
        .{ .b = &.{0xa0}, .abs = true, .h = .load_u }, // mov al, moffs
        .{ .b = &.{0xa1}, .abs = true, .h = .load_u }, // mov eax, moffs
        .{ .b = &.{0xa2}, .abs = true, .h = .store_r }, // mov moffs, al
        .{ .b = &.{0xa3}, .abs = true, .h = .store_r }, // mov moffs, eax
        .{ .b = &.{ 0x67, 0xa1 }, .abs = true, .h = .load_u }, // address-size override
        .{ .b = &.{ 0x3e, 0xa3 }, .abs = true, .h = .store_r }, // DS override
        .{ .b = &.{ 0x2e, 0xa1 }, .abs = true, .h = .load_u }, // CS override (compatibility mode: generic)
        .{ .b = &.{ 0x64, 0xa1 }, .abs = true, .h = .load_u }, // FS override
        .{ .b = &.{ 0x69, 0x53, 0x08 }, .imm = &.{ 0x01, 0x00, 0x01, 0x80 }, .h = .imul_m }, // imul edx, [rbx+8], imm32
        .{ .b = &.{ 0x6b, 0x53, 0x08 }, .imm = &.{0x9c}, .h = .imul_m }, // imul edx, [rbx+8], imm8
        .{ .b = &.{ 0x6b, 0x6b, 0x08 }, .imm = &.{0x7f}, .h = .imul_m }, // imul ebp, [rbx+8], imm8
        .{ .b = &.{ 0x69, 0x15 }, .rip = true, .imm = &.{ 0x35, 0x00, 0x00, 0x00 }, .h = .imul_m }, // imul edx, [rip/abs], imm32
    };
    const values = [_]u64{ 0, 1, 0x80, 0xffff_ffff, 0x8000_0000_0000_0000, 0x1234_5678_9abc_def0 };
    for ([_]bool{ false, true }) |compat| for (forms, 0..) |form, fi| for ([_]u8{ 0, 0x66, 0x48 }) |prefix| for (0..5) |scenario| {
        if (compat and prefix == 0x48) continue;
        // CMOVcc and IMUL have no 16-bit fast form; SETcc and byte moffs
        // ignore 66.
        if (prefix == 0x66 and (form.h == .cmov_m or form.h == .imul_m)) continue;
        const base: u64 = switch (scenario) {
            2 => 0x30000,
            3, 4 => 0x20ffa,
            else => 0x20000,
        };
        var code: [56]u8 = undefined;
        var n: usize = 0;
        // add ecx, esi: the condition comes from a lazy producer
        code[n..][0..2].* = .{ 0x01, 0xf1 };
        n += 2;
        if (prefix != 0) {
            code[n] = prefix;
            n += 1;
        }
        @memcpy(code[n..][0..form.b.len], form.b);
        n += form.b.len;
        var form_ok = true;
        if (form.abs) {
            const a67 = form.b[0] == 0x67;
            const width: usize = if (compat) (if (a67) 2 else 4) else (if (a67) 4 else 8);
            // A 16-bit address cannot reach the data page: one value only.
            if (width == 2 and scenario != 2) form_ok = false;
            std.mem.writeInt(u64, code[n..][0..8], base + 8, .little);
            n += width;
        }
        if (!form_ok) continue;
        if (form.rip) {
            // 64-bit mode: relative to the instruction's end; compatibility
            // mode: an absolute disp32.
            const end: u64 = 0x10000 + n + 4 + form.imm.len;
            const target = base + 8;
            std.mem.writeInt(u32, code[n..][0..4], @truncate(if (compat) target else target -% end), .little);
            n += 4;
        }
        @memcpy(code[n..][0..form.imm.len], form.imm);
        n += form.imm.len;
        // adc eax, eax; setl cl; add edx, eax; dec edi; jnz back; int3
        const tail = [_]u8{ 0x11, 0xc0, 0x0f, 0x9c, 0xc1, 0x01, 0xc2, 0xff, 0xcf, 0x75 };
        @memcpy(code[n..][0..tail.len], &tail);
        n += tail.len;
        code[n] = @bitCast(@as(i8, @intCast(-@as(isize, @intCast(n + 1)))));
        code[n + 1] = 0xcc;
        n += 2;
        for (values, 0..) |v, vi| {
            if (scenario != 0 and vi != 3) continue;
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                const data = m.mapPage(0x20000, PTE_R | (if (scenario == 1) 0 else PTE_W));
                std.mem.writeInt(u64, data[8..16], v, .little);
                if (scenario == 3) _ = m.mapPage(0x21000, PTE_R | PTE_W);
                m.setupStack(0x40000);
                m.code(0x10000, code[0..n]);
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RBX] = base;
                m.regs.gpr[state.RCX] = 0xffff_ffff_ffff_fff0 +% vi;
                m.regs.gpr[state.RSI] = vi *% 7;
                m.regs.gpr[state.RDX] = 0x1_0000_0003 *% (vi + 1);
                m.regs.gpr[state.RAX] = values[(vi + 2) % values.len];
                m.regs.gpr[state.RDI] = 3;
                m.regs.rflags = 0x202 | (if (scenario == 4) @as(u64, 0x40000) else 0);
            }
            const a = ms[0].run(1000);
            const b = ms[1].runRef(1000);
            expectEqMachines(&ms[0], &ms[1], a, b) catch |err| {
                std.debug.print("cmov/setcc/moffs compat={} form={} prefix={x} scenario={} value={x}\n", .{ compat, fi, prefix, scenario, v });
                return err;
            };
            if (a == kw.KW_EV_FAULT) try t.expectEqual(ms[1].cpu.ev.access, ms[0].cpu.ev.access);
            if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
            if (scenario == 0 and vi == 0) {
                const blk = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
                const o = ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(blk.op)..][0..blk.n];
                const want = if (compat and form.b[0] == 0x2e) O.H.generic else form.h;
                errdefer std.debug.print("decoded compat={} form={} prefix={x}: {s}\n", .{ compat, fi, prefix, @tagName(o[1].h) });
                try t.expectEqual(want, o[1].h);
            }
        }
    };
}

test "x64 jit: 8- and 16-bit register INC, DEC, NOT and NEG match the reference" {
    const O = @import("../ops.zig");
    // Each form, then: seto ch; sete dh; sets dl; setp ah; setl cl; adc
    // eax, eax; dec edi; jnz back; int3. Registers hold values with bits
    // above the operand width set.
    const forms = [_][]const u8{
        &.{ 0xf6, 0xdb }, // neg bl
        &.{ 0xf6, 0xdf }, // neg bh
        &.{ 0xf6, 0xd3 }, // not bl
        &.{ 0xf6, 0xd7 }, // not bh
        &.{ 0x40, 0xf6, 0xde }, // neg sil (REX)
        &.{ 0x66, 0xf7, 0xdb }, // neg bx
        &.{ 0x66, 0xf7, 0xd6 }, // not si
        &.{ 0xfe, 0xc3 }, // inc bl
        &.{ 0xfe, 0xcf }, // dec bh
        &.{ 0x41, 0xfe, 0xc8 }, // dec r8b
        &.{ 0x66, 0xff, 0xc3 }, // inc bx
        &.{ 0x66, 0xff, 0xce }, // dec si
        &.{ 0x66, 0x43 }, // inc bx (compatibility mode only)
        &.{ 0x66, 0x4e }, // dec si (compatibility mode only)
    };
    const values = [_]u64{ 0, 1, 0x7f, 0x80, 0xff, 0x7fff, 0x8000, 0xffff, 0x1234_5678_9abc_80ff, 0xffff_ffff_ffff_7f00 };
    for ([_]bool{ false, true }) |compat| for (forms, 0..) |form, fi| {
        const rex = form[0] & 0xf0 == 0x40 and form.len == 3;
        if (compat and rex) continue;
        if (!compat and fi >= 12) continue;
        var code: [40]u8 = undefined;
        var n: usize = 0;
        @memcpy(code[n..][0..form.len], form);
        n += form.len;
        const tail = [_]u8{ 0x0f, 0x90, 0xc5, 0x0f, 0x94, 0xc6, 0x0f, 0x98, 0xc2, 0x0f, 0x9a, 0xc4, 0x0f, 0x9c, 0xc1, 0x11, 0xc0, 0xff, 0xcf, 0x75 };
        @memcpy(code[n..][0..tail.len], &tail);
        n += tail.len;
        code[n] = @bitCast(@as(i8, @intCast(-@as(isize, @intCast(n + 1)))));
        code[n + 1] = 0xcc;
        n += 2;
        for (values, 0..) |v, vi| for ([_]u64{ 0x202, 0x203 }) |fl| {
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                m.setupStack(0x40000);
                m.code(0x10000, code[0..n]);
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RBX] = v;
                m.regs.gpr[state.RSI] = v ^ 0x0101;
                m.regs.gpr[8] = v *% 3;
                m.regs.gpr[state.RAX] = values[(vi + 3) % values.len];
                m.regs.gpr[state.RDI] = 3;
                m.regs.rflags = fl;
            }
            const a = ms[0].run(1000);
            const b = ms[1].runRef(1000);
            expectEqMachines(&ms[0], &ms[1], a, b) catch |err| {
                std.debug.print("narrow unary compat={} form={} value={x} flags={x}\n", .{ compat, fi, v, fl });
                return err;
            };
            if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
            if (vi == 0 and fl == 0x202) {
                const blk = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
                const o = ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(blk.op)..][0..blk.n];
                try t.expect(o[0].h == .neg_not_r or o[0].h == .inc_dec_r);
            }
        };
    };
}

test "x64 jit: SHLD and SHRD between registers match the reference" {
    const O = @import("../ops.zig");
    // mov ecx, count; back: each form (dst ebx/rbx, src esi/rsi), then:
    // seto dh; sete ah; sets ch; setp dl; adc eax, eax; dec edi; jnz back;
    // int3.
    const forms = [_][]const u8{
        &.{ 0x0f, 0xa5, 0xf3 }, // shld ebx, esi, cl
        &.{ 0x0f, 0xad, 0xf3 }, // shrd ebx, esi, cl
        &.{ 0x48, 0x0f, 0xa5, 0xf3 }, // shld rbx, rsi, cl
        &.{ 0x48, 0x0f, 0xad, 0xf3 }, // shrd rbx, rsi, cl
        &.{ 0x0f, 0xa4, 0xf3, 0x01 }, // shld ebx, esi, 1
        &.{ 0x0f, 0xac, 0xf3, 0x07 }, // shrd ebx, esi, 7
        &.{ 0x0f, 0xa4, 0xf3, 0x20 }, // shld ebx, esi, 32 (0: generic)
        &.{ 0x48, 0x0f, 0xa4, 0xf3, 0x3f }, // shld rbx, rsi, 63
        &.{ 0x48, 0x0f, 0xac, 0xf3, 0x01 }, // shrd rbx, rsi, 1
        &.{ 0x48, 0x0f, 0xac, 0xf3, 0x41 }, // shrd rbx, rsi, 65 (1)
        &.{ 0x66, 0x0f, 0xa5, 0xf3 }, // shld bx, si, cl (generic)
    };
    const counts = [_]u32{ 0, 1, 2, 7, 31, 32, 33, 63, 64, 0x101 };
    const values = [_]u64{ 0, 0x8000_0000_0000_0001, 0x7fff_ffff, 0x1234_5678_9abc_def0, 0xffff_ffff_ffff_ffff };
    for ([_]bool{ false, true }) |compat| for (forms, 0..) |form, fi| {
        if (compat and form[0] == 0x48) continue;
        const cl = form[form.len - 2] == 0xa5 or form[form.len - 2] == 0xad;
        for (counts) |count| {
            if (!cl and count != 0) continue;
            var code: [48]u8 = undefined;
            var n: usize = 0;
            code[0] = 0xb9;
            std.mem.writeInt(u32, code[1..5], count, .little);
            n = 5;
            const start = n;
            @memcpy(code[n..][0..form.len], form);
            n += form.len;
            const tail = [_]u8{ 0x0f, 0x90, 0xc6, 0x0f, 0x94, 0xc4, 0x0f, 0x98, 0xc5, 0x0f, 0x9a, 0xc2, 0x11, 0xc0, 0xff, 0xcf, 0x75 };
            @memcpy(code[n..][0..tail.len], &tail);
            n += tail.len;
            code[n] = @bitCast(@as(i8, @intCast(-@as(isize, @intCast(n + 1 - start)))));
            code[n + 1] = 0xcc;
            n += 2;
            for (values, 0..) |v, vi| for ([_]u64{ 0x202, 0xad7 }) |fl| {
                var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
                defer for (&ms) |*m| m.deinit();
                for (&ms) |*m| {
                    m.setupStack(0x40000);
                    m.code(0x10000, code[0..n]);
                    m.regs.rip = 0x10000;
                    m.regs.gpr[state.RBX] = v;
                    m.regs.gpr[state.RSI] = values[(vi + 2) % values.len] ^ 0x5a5a;
                    m.regs.gpr[state.RAX] = v *% 3;
                    m.regs.gpr[state.RDI] = 3;
                    m.regs.rflags = fl;
                }
                const a = ms[0].run(1000);
                const b = ms[1].runRef(1000);
                expectEqMachines(&ms[0], &ms[1], a, b) catch |err| {
                    std.debug.print("shld/shrd compat={} form={} count={} value={x} flags={x}\n", .{ compat, fi, count, v, fl });
                    return err;
                };
                if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
                if (vi == 0 and fl == 0x202) {
                    const blk = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
                    const o = ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(blk.op)..][0..blk.n];
                    try t.expectEqual(if (fi == 6 or fi == 10) O.H.generic else O.H.shd_r, o[1].h);
                }
            };
        }
    };
}

test "x64 jit: BZHI matches the reference" {
    const O = @import("../ops.zig");
    // back: bzhi eax, ebx, ecx (or rax, rbx, rcx); seto dh; sete ah; sets
    // ch; setb dl; adc esi, esi; dec edi; jnz back; int3
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |w| {
        if (compat and w) continue;
        const code = [_]u8{ 0xc4, 0xe2, if (w) 0xf0 else 0x70, 0xf5, 0xc3, 0x0f, 0x90, 0xc6, 0x0f, 0x94, 0xc4, 0x0f, 0x98, 0xc5, 0x0f, 0x92, 0xc2, 0x11, 0xf6, 0xff, 0xcf, 0x75, 0xe9, 0xcc };
        for ([_]u64{ 0, 1, 7, 31, 32, 33, 63, 64, 255, 0x105, 0xffff_ffff_ffff_ff20 }) |index| for ([_]u64{ 0, 0xffff_ffff_ffff_ffff, 0x8000_0000_8000_0000, 0x1234_5678_9abc_def0 }) |v| {
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                m.setupStack(0x40000);
                m.code(0x10000, &code);
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RBX] = v;
                m.regs.gpr[state.RCX] = index;
                m.regs.gpr[state.RAX] = 0x5555_5555_5555_5555;
                m.regs.gpr[state.RDI] = 3;
                m.regs.rflags = 0xad7;
            }
            const a = ms[0].run(1000);
            const b = ms[1].runRef(1000);
            expectEqMachines(&ms[0], &ms[1], a, b) catch |err| {
                std.debug.print("bzhi compat={} w={} index={x} value={x}\n", .{ compat, w, index, v });
                return err;
            };
            if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
            const blk = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
            try t.expectEqual(O.H.bit_r, ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(blk.op)].h);
        };
    };
}

test "x64 jit: opcode 82 is undefined in 64-bit mode and an ADD alias in compatibility mode" {
    // back: add al, 1 (82 /0 ib); dec edi; jnz back; int3
    const code = [_]u8{ 0x82, 0xc0, 0x01, 0xff, 0xcf, 0x75, 0xf9, 0xcc };
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.setupStack(0x40000);
            m.code(0x10000, &code);
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RDI] = 300;
            m.regs.gpr[state.RAX] = 0;
        }
        const a = ms[0].run(5000);
        const b = ms[1].runRef(5000);
        try expectEqMachines(&ms[0], &ms[1], a, b);
        try t.expectEqual(@as(u32, if (compat) kw.KW_EV_BREAKPOINT else kw.KW_EV_ILLEGAL), a);
        if (compat) try t.expectEqual(@as(u64, 300 & 0xff), ms[0].regs.gpr[state.RAX] & 0xff);
    }
}

test "x64 jit: MULX with register and memory sources matches the reference" {
    const O = @import("../ops.zig");
    // back: add ecx, esi (lazy flags live across MULX); form; adc ebp, ebp;
    // add eax, [rbx]; dec edi; jnz back; int3
    const Form = struct { b: []const u8, h: O.H };
    const forms = [_]Form{
        .{ .b = &.{ 0xc4, 0xe2, 0x73, 0xf6, 0xc3 }, .h = .bit_r }, // mulx eax, ecx, ebx
        .{ .b = &.{ 0xc4, 0xe2, 0xf3, 0xf6, 0xc3 }, .h = .bit_r }, // mulx rax, rcx, rbx
        .{ .b = &.{ 0xc4, 0xe2, 0x7b, 0xf6, 0xc3 }, .h = .bit_r }, // mulx eax, eax, ebx
        .{ .b = &.{ 0xc4, 0xe2, 0xfb, 0xf6, 0xc2 }, .h = .bit_r }, // mulx rax, rax, rdx
        .{ .b = &.{ 0xc4, 0xe2, 0x73, 0xf6, 0x43, 0x08 }, .h = .mulx_m }, // mulx eax, ecx, [rbx+8]
        .{ .b = &.{ 0xc4, 0xe2, 0xf3, 0xf6, 0x43, 0x08 }, .h = .mulx_m }, // mulx rax, rcx, [rbx+8]
        .{ .b = &.{ 0xc4, 0xe2, 0xd3, 0xf6, 0x53, 0x08 }, .h = .mulx_m }, // mulx rdx, rbp, [rbx+8]
    };
    const values = [_]u64{ 0, 1, 0xffff_ffff, 0xffff_ffff_ffff_ffff, 0x8000_0000_0000_0001, 0x1234_5678_9abc_def0 };
    for ([_]bool{ false, true }) |compat| for (forms, 0..) |form, fi| for (0..3) |scenario| {
        if (compat and form.b[2] & 0x80 != 0) continue;
        var code: [32]u8 = undefined;
        var n: usize = 0;
        code[0..2].* = .{ 0x01, 0xf1 };
        n = 2;
        @memcpy(code[n..][0..form.b.len], form.b);
        n += form.b.len;
        const tail = [_]u8{ 0x11, 0xed, 0x03, 0x03, 0xff, 0xcf, 0x75 };
        @memcpy(code[n..][0..tail.len], &tail);
        n += tail.len;
        code[n] = @bitCast(@as(i8, @intCast(-@as(isize, @intCast(n + 1)))));
        code[n + 1] = 0xcc;
        n += 2;
        for (values, 0..) |v, vi| {
            if (scenario != 0 and vi != 5) continue;
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                const data = m.mapPage(0x20000, PTE_R | PTE_W);
                std.mem.writeInt(u64, data[0..8], 0x55, .little);
                std.mem.writeInt(u64, data[8..16], values[(vi + 2) % values.len], .little);
                m.setupStack(0x40000);
                m.code(0x10000, code[0..n]);
                m.regs.rip = 0x10000;
                // scenario 1: the operand's page is unmapped; 2: it crosses
                m.regs.gpr[state.RBX] = switch (scenario) {
                    1 => 0x30000,
                    2 => 0x20ffc,
                    else => 0x20000,
                };
                m.regs.gpr[state.RDX] = v;
                m.regs.gpr[state.RCX] = 0xffff_fff0 +% vi;
                m.regs.gpr[state.RSI] = vi *% 5;
                m.regs.gpr[state.RAX] = 7;
                m.regs.gpr[state.RDI] = 3;
                m.regs.rflags = 0x202;
            }
            const a = ms[0].run(1000);
            const b = ms[1].runRef(1000);
            expectEqMachines(&ms[0], &ms[1], a, b) catch |err| {
                std.debug.print("mulx compat={} form={} scenario={} value={x}\n", .{ compat, fi, scenario, v });
                return err;
            };
            if (a == kw.KW_EV_FAULT) try t.expectEqual(ms[1].cpu.ev.access, ms[0].cpu.ev.access);
            if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
            if (scenario == 0 and vi == 0) {
                const blk = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
                try t.expectEqual(form.h, ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(blk.op) + 1].h);
            }
        }
    };
}

test "x64 jit: BSF and BSR with register and memory sources match the reference" {
    const O = @import("../ops.zig");
    // back: add ecx, esi (lazy flags); form; seto dh; sete ah; sets ch; setb
    // dl; adc ebp, ebp; dec edi; jnz back; int3
    const Form = struct { b: []const u8, h: O.H };
    const forms = [_]Form{
        .{ .b = &.{ 0x0f, 0xbc, 0xc3 }, .h = .bscan_r }, // bsf eax, ebx
        .{ .b = &.{ 0x0f, 0xbd, 0xc3 }, .h = .bscan_r }, // bsr eax, ebx
        .{ .b = &.{ 0x48, 0x0f, 0xbc, 0xc3 }, .h = .bscan_r }, // bsf rax, rbx
        .{ .b = &.{ 0x48, 0x0f, 0xbd, 0xc3 }, .h = .bscan_r }, // bsr rax, rbx
        .{ .b = &.{ 0x0f, 0xbd, 0xdb }, .h = .bscan_r }, // bsr ebx, ebx
        .{ .b = &.{ 0x0f, 0xbc, 0x43, 0x08 }, .h = .bscan_m }, // bsf eax, [rbx+8]
        .{ .b = &.{ 0x48, 0x0f, 0xbd, 0x43, 0x08 }, .h = .bscan_m }, // bsr rax, [rbx+8]
        .{ .b = &.{ 0x66, 0x0f, 0xbd, 0xc3 }, .h = .generic }, // bsr ax, bx
    };
    const values = [_]u64{ 0, 1, 0x8000_0000, 0x1_0000_0000, 0x8000_0000_0000_0000, 0x0000_0100_0000_0010 };
    for ([_]bool{ false, true }) |compat| for (forms, 0..) |form, fi| for (0..3) |scenario| {
        if (compat and form.b[0] == 0x48) continue;
        var code: [32]u8 = undefined;
        var n: usize = 0;
        code[0..2].* = .{ 0x01, 0xf1 };
        n = 2;
        @memcpy(code[n..][0..form.b.len], form.b);
        n += form.b.len;
        const tail = [_]u8{ 0x0f, 0x90, 0xc6, 0x0f, 0x94, 0xc4, 0x0f, 0x98, 0xc5, 0x0f, 0x92, 0xc2, 0x11, 0xed, 0xff, 0xcf, 0x75 };
        @memcpy(code[n..][0..tail.len], &tail);
        n += tail.len;
        code[n] = @bitCast(@as(i8, @intCast(-@as(isize, @intCast(n + 1)))));
        code[n + 1] = 0xcc;
        n += 2;
        for (values, 0..) |v, vi| {
            if (scenario != 0 and vi != 5) continue;
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                const data = m.mapPage(0x20000, PTE_R | PTE_W);
                std.mem.writeInt(u64, data[8..16], v, .little);
                m.setupStack(0x40000);
                m.code(0x10000, code[0..n]);
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RBX] = switch (scenario) {
                    1 => 0x30000,
                    2 => 0x20ffc,
                    else => if (form.h == .bscan_m) 0x20000 else v,
                };
                m.regs.gpr[state.RAX] = 0xdead_beef_1234_5678;
                m.regs.gpr[state.RCX] = 0xffff_fff0 +% vi;
                m.regs.gpr[state.RSI] = vi *% 5;
                m.regs.gpr[state.RDI] = 3;
                m.regs.rflags = 0x202;
            }
            const a = ms[0].run(1000);
            const b = ms[1].runRef(1000);
            expectEqMachines(&ms[0], &ms[1], a, b) catch |err| {
                std.debug.print("bsf/bsr compat={} form={} scenario={} value={x}\n", .{ compat, fi, scenario, v });
                return err;
            };
            if (a == kw.KW_EV_FAULT) try t.expectEqual(ms[1].cpu.ev.access, ms[0].cpu.ev.access);
            if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
            if (scenario == 0 and vi == 0) {
                const blk = try ms[0].cpu.lookupIn(tier.Blocks, 0x10000 | (@as(u64, @intFromBool(compat)) << 63));
                try t.expectEqual(form.h, ms[0].cpu.opArena(O.Op)[ms[0].cpu.opIndex(blk.op) + 1].h);
            }
        }
    };
}

test "x64 jit: hoisted self-loop TLB checks keep every access exact" {
    // loop: mov eax, [rbx]; add eax, [rbx+0x40]; mov [rbx+0x10], eax;
    // add [rbx+0x14], edx; mov ecx, [0x22010]; add [0x22018], ecx;
    // cmp edi, esi; je out; mov [rbx+0x20], edi; mov edx, [rbx+0x24];
    // dec edi; jnz loop; out: int3
    const code = [_]u8{
        0x8b, 0x03,
        0x03, 0x43, 0x40,
        0x89, 0x43, 0x10,
        0x01, 0x53, 0x14,
        0x8b, 0x0c, 0x25, 0x10, 0x20, 0x02, 0x00,
        0x01, 0x0c, 0x25, 0x18, 0x20, 0x02, 0x00,
        0x39, 0xf7,
        0x74, 0x0a,
        0x89, 0x7b, 0x20,
        0x8b, 0x53, 0x24,
        0xff, 0xcf,
        0x75, 0xd9,
        0xcc,
    };
    for ([_]bool{ false, true }) |compat| for (0..8) |scenario| {
        if (scenario == 6 and !compat) continue;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        const before = mem_jit.hoist_count.pre;
        for (&ms) |*m| {
            m.setupStack(0x40000);
            m.code(0x10000, &code);
            const data = m.mapPage(0x20000, if (scenario == 3) PTE_R else PTE_R | PTE_W);
            for (data, 0..) |*x, i| x.* = @truncate(i *% 5 +% 1);
            _ = m.mapPage(0x22000, PTE_R | PTE_W);
            switch (scenario) {
                // The ranges cross into the next page: mapped, absent.
                1 => _ = m.mapPage(0x21000, PTE_R | PTE_W),
                // Stores into the code page (not into the loop).
                4 => _ = m.mapPage(0x10000, PTE_W),
                // i386: the range wraps past 4 GiB into page 0.
                6 => {
                    _ = m.mapPage(0xffff_f000, PTE_R | PTE_W);
                    _ = m.mapPage(0, PTE_R | PTE_W);
                },
                // Alignment checking on, a misaligned base.
                7 => m.regs.rflags |= 0x40000,
                else => {},
            }
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RDI] = 80;
            m.regs.gpr[state.RSI] = 9;
            m.regs.gpr[state.RBX] = switch (scenario) {
                1, 2 => 0x20fd0,
                4 => 0x10100,
                6 => 0xffff_ffd0,
                7 => 0x20101,
                else => 0x20100,
            };
        }
        const a = ms[0].run(20000);
        const b = ms[1].runRef(20000);
        errdefer std.debug.print("hoisted self-loop compat={} scenario={} event={}\n", .{ compat, scenario, a });
        try expectEqMachines(&ms[0], &ms[1], a, b);
        if (a == kw.KW_EV_FAULT) try t.expectEqual(ms[1].cpu.ev.access, ms[0].cpu.ev.access);
        if (scenario == 0) try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        if (scenario == 2 or scenario == 3) try t.expectEqual(@as(u32, kw.KW_EV_FAULT), a);
        if (jc.enabled) {
            // With EFLAGS.AC set nothing is compiled (state.Priv.easy_seg).
            try t.expectEqual(scenario != 7, jitStats(&ms[0]).compiles != 0);
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
            if (scenario == 0) try t.expect(mem_jit.hoist_count.pre > before);
        }
    };
}

test "x64 jit: hoisted self-loop TLB checks around integer and x87 forms" {
    // loop: mov eax, [rbx]; shl dword [rbx+0x30], 1; bt dword [rbx+0x34], 3;
    // push 5; pop rcx; add [rbx+0x10], eax; add [rbx+0x14], ecx;
    // (x87: fld dword [rbx+0x20]; fstp dword [rbx+0x24], a generic op
    // compiled inline, a barrier;) dec edi; jnz loop; int3
    const head = [_]u8{ 0x8b, 0x03, 0xd1, 0x63, 0x30, 0x0f, 0xba, 0x63, 0x34, 0x03, 0x6a, 0x05, 0x59, 0x01, 0x43, 0x10, 0x01, 0x4b, 0x14 };
    const fp = [_]u8{ 0xd9, 0x43, 0x20, 0xd9, 0x5b, 0x24 };
    for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |x87| for (0..3) |scenario| {
        var code: [40]u8 = undefined;
        var n: usize = 0;
        @memcpy(code[0..head.len], &head);
        n = head.len;
        if (x87) {
            @memcpy(code[n..][0..fp.len], &fp);
            n += fp.len;
        }
        const tail = [_]u8{ 0xff, 0xcf, 0x75, @bitCast(-@as(i8, @intCast(n + 4))), 0xcc };
        @memcpy(code[n..][0..tail.len], &tail);
        n += tail.len;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        const before = mem_jit.hoist_count.pre;
        for (&ms) |*m| {
            m.setupStack(0x40000);
            m.code(0x10000, code[0..n]);
            const data = m.mapPage(0x20000, if (scenario == 1) PTE_R else PTE_R | PTE_W);
            for (data, 0..) |*x, i| x.* = @truncate(i *% 7 +% 3);
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RDI] = 60;
            // Scenario 2: the shifted operand crosses into an absent page.
            m.regs.gpr[state.RBX] = if (scenario == 2) 0x20fd0 else 0x20100;
        }
        const a = ms[0].run(20000);
        const b = ms[1].runRef(20000);
        errdefer std.debug.print("hoisted intx/x87 loop compat={} x87={} scenario={} event={}\n", .{ compat, x87, scenario, a });
        try expectEqMachines(&ms[0], &ms[1], a, b);
        if (a == kw.KW_EV_FAULT) try t.expectEqual(ms[1].cpu.ev.access, ms[0].cpu.ev.access);
        try t.expectEqual(@as(u32, if (scenario == 0) kw.KW_EV_BREAKPOINT else kw.KW_EV_FAULT), a);
        if (jc.enabled) {
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
            // The integer forms take part; the x87 form ends the hoist.
            if (scenario == 0) try t.expectEqual(!x87, mem_jit.hoist_count.pre > before);
        }
    };
}

test "x64 jit: hoisted region TLB checks keep every access exact" {
    // loop: mov eax, [rbx]; add eax, [rbx+8]; test edi, 1; jz even;
    // mov [rbx+0x10], eax; add dword [rbx+0x14], 3; jmp next;
    // even: mov ecx, [0x22010]; add [rbx+0x18], ecx;
    // next: dec edi; jnz loop; int3
    const code = [_]u8{
        0x8b, 0x03,
        0x03, 0x43, 0x08,
        0xf7, 0xc7, 0x01, 0x00, 0x00, 0x00,
        0x74, 0x09,
        0x89, 0x43, 0x10,
        0x83, 0x43, 0x14, 0x03,
        0xeb, 0x0a,
        0x8b, 0x0c, 0x25, 0x10, 0x20, 0x02, 0x00,
        0x01, 0x4b, 0x18,
        0xff, 0xcf,
        0x75, 0xdc,
        0xcc,
    };
    for ([_]bool{ false, true }) |compat| for (0..6) |scenario| {
        if (scenario == 4 and !compat) continue;
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        const before = mem_jit.hoist_count.rg;
        for (&ms) |*m| {
            m.setupStack(0x40000);
            m.code(0x10000, &code);
            const data = m.mapPage(0x20000, if (scenario == 2) PTE_R else PTE_R | PTE_W);
            for (data, 0..) |*x, i| x.* = @truncate(i *% 3 +% 7);
            _ = m.mapPage(0x22000, PTE_R | PTE_W);
            switch (scenario) {
                // The read range crosses into the next page.
                1 => _ = m.mapPage(0x21000, PTE_R | PTE_W),
                // Stores into the code page (not into the loop).
                3 => _ = m.mapPage(0x10000, PTE_W),
                // i386: the ranges wrap past 4 GiB into page 0.
                4 => {
                    _ = m.mapPage(0xffff_f000, PTE_R | PTE_W);
                    _ = m.mapPage(0, PTE_R | PTE_W);
                },
                // Alignment checking on, a misaligned base.
                5 => m.regs.rflags |= 0x40000,
                else => {},
            }
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RDI] = 3000;
            m.regs.gpr[state.RBX] = switch (scenario) {
                1 => 0x20ff8,
                3 => 0x10100,
                4 => 0xffff_fff8,
                5 => 0x20102,
                else => 0x20100,
            };
        }
        const a = ms[0].run(200000);
        const b = ms[1].runRef(200000);
        errdefer std.debug.print("hoisted region compat={} scenario={} event={}\n", .{ compat, scenario, a });
        try expectEqMachines(&ms[0], &ms[1], a, b);
        if (a == kw.KW_EV_FAULT) try t.expectEqual(ms[1].cpu.ev.access, ms[0].cpu.ev.access);
        if (scenario == 0) try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        if (scenario == 2) try t.expectEqual(@as(u32, kw.KW_EV_FAULT), a);
        if (jc.enabled) {
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
            if (scenario == 0 and jitStats(&ms[0]).caps & jc.cap_v2 == 0) try t.expect(mem_jit.hoist_count.rg > before);
        }
    };
}

test "x64 jit: region TLB checks are made again after their register changes" {
    // Two loops of two blocks each (no self-loop): mov edi, 300;
    // a: mov eax, [rbx]; add [rbx+8], eax; jmp b; b: dec edi; jnz a;
    // jmp out; out: add rbx, 0x1000; the same loop again; int3. Run again
    // from the start: once the region has both loops, one run of it
    // checks rbx's range again in the second.
    for ([_]bool{ false, true }) |compat| for (0..2) |scenario| {
        var code: [64]u8 = undefined;
        var n: usize = 0;
        const loop = [_]u8{ 0xbf, 0x2c, 0x01, 0x00, 0x00, 0x8b, 0x03, 0x01, 0x43, 0x08, 0xeb, 0x01, 0xcc, 0xff, 0xcf, 0x75, 0xf4, 0xeb, 0x01, 0xcc };
        const parts = [_][]const u8{ &loop, &.{ 0x81, 0xc3, 0x00, 0x10, 0x00, 0x00 }, &loop, &.{0xcc} };
        for (parts, 0..) |part, i| {
            if (!compat and i == 1) {
                code[n] = 0x48;
                n += 1;
            }
            @memcpy(code[n..][0..part.len], part);
            n += part.len;
        }
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.setupStack(0x40000);
            m.code(0x10000, code[0..n]);
            for (0..3) |p| {
                const data = m.mapPage(0x20000 + 0x1000 * p, if (scenario == 1 and p == 1) PTE_R else PTE_R | PTE_W);
                for (data, 0..) |*x, i| x.* = @truncate(i *% 11 +% p);
            }
        }
        for (0..6) |rep| {
            for (&ms) |*m| {
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RBX] = 0x20100;
            }
            const a = ms[0].run(400000);
            const b = ms[1].runRef(400000);
            errdefer std.debug.print("region register change compat={} scenario={} rep={} event={}\n", .{ compat, scenario, rep, a });
            try expectEqMachines(&ms[0], &ms[1], a, b);
            // Scenario 1: loop_b's page is read-only.
            try t.expectEqual(@as(u32, if (scenario == 1) kw.KW_EV_FAULT else kw.KW_EV_BREAKPOINT), a);
        }
        for (0..3) |p| {
            const pa = ms[0].slot(0x20000 + 0x1000 * p).* >> 10 << 12;
            const pb = ms[1].slot(0x20000 + 0x1000 * p).* >> 10 << 12;
            try t.expectEqualSlices(u8, ms[1].bytes(pb), ms[0].bytes(pa));
        }
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    };
}

test "x64 jit: INC and DEC keep both a newly produced carry and the one saved on a back edge" {
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| m.code(0x10000, &.{
            0x83, 0xc3, 1, // add ebx, 1
            0xeb, 0, // jmp loop
            0xff, 0xc2, // loop: inc edx
            0xff, 0xc9, // dec ecx
            0x75, 0xfa, // jnz loop
            0xcc,
        });
        // First enter from ADD with the opposite of the initial CF. Then
        // re-enter with CF already kept. Stop on either side of DEC as well.
        for ([_]u64{ 0, 1 }) |carry| for ([_]u64{ 128, 6, 7, 8, 35, 128 }) |budget| {
            for (&ms) |*m| {
                m.regs.rip = 0x10000;
                m.regs.rflags = 0x202 | (carry ^ 1);
                m.regs.gpr[state.RBX] = if (carry != 0) 0xffff_ffff else 0;
                m.regs.gpr[state.RCX] = 16;
                m.regs.gpr[state.RDX] = 0x7fff_fffc;
                m.cpu.icount = 0;
            }
            const actual = ms[0].run(budget);
            try expectEqMachines(&ms[0], &ms[1], actual, ms[1].runRef(budget));
            try t.expectEqual(carry, ms[0].regs.rflags & 1);
        };
        if (jc.enabled) try t.expect(ms[0].cpu.priv.jit.entries != 0);
    }
}

test "x64 jit: ADC and SBB read both a newly produced carry and the one DEC kept on a back edge" {
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| m.code(0x10000, &.{
            0x83, 0xc3, 1, // add ebx, 1
            0xeb, 0, // jmp loop
            0x11, 0xf2, // loop: adc edx, esi
            0x8d, 0x36, // lea esi, [rsi]
            0xff, 0xc9, // dec ecx
            0x75, 0xf8, // jnz loop
            0x19, 0xd7, // sbb edi, edx
            0xcc,
        });
        for ([_]u64{ 0, 1 }) |carry| for ([_]u64{ 0x7fff_fff0, 0xffff_fffd, 1 }) |step| for ([_]u64{ 160, 3, 4, 5, 6, 7, 8, 67, 160 }) |budget| {
            for (&ms) |*m| {
                m.regs.rip = 0x10000;
                m.regs.rflags = 0x202 | (carry ^ 1);
                m.regs.gpr[state.RBX] = if (carry != 0) 0xffff_ffff else 0;
                m.regs.gpr[state.RCX] = 16;
                m.regs.gpr[state.RDX] = 0x7fff_fffc;
                m.regs.gpr[state.RSI] = step;
                m.regs.gpr[state.RDI] = 5;
                m.cpu.icount = 0;
            }
            const actual = ms[0].run(budget);
            try expectEqMachines(&ms[0], &ms[1], actual, ms[1].runRef(budget));
        };
        if (jc.enabled) try t.expect(ms[0].cpu.priv.jit.entries != 0);
    }
}

test "x64 jit: a generic op runs in the last block of the grown block table, and growth between slices changes nothing" {
    // One machine that grows after `grow_at` slices beside the reference.
    for (0..4) |grow_at| {
        var ms: [2]Machine = .{ try Machine.initCpuSize(t.allocator, false, kwemu.cpu_size_max), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        // The first address of a page end whose set is the grown table's last.
        const sets = (1 << 16) / kwemu.block_ways;
        var pc: u64 = 0x20000;
        while (kwemu.blockSetOf(sets - 1, true, pc) != (1 << 16) - kwemu.block_ways) pc += 1;
        for (&ms) |*m| {
            // l: CPUID is a generic op, which compiled code finds by its block's index.
            m.code(pc, &.{
                0x9f, // lahf
                0x0f, 0xa2, // cpuid
                0x48, 0xff, 0xc6, // inc rsi
                0x48, 0xff, 0xcf, // dec rdi
                0x75, 0xf5, // jnz l
                0xcc,
            });
            m.regs.rip = pc;
            m.regs.gpr[state.RDI] = 3000;
        }
        var slice: usize = 0;
        while (true) : (slice += 1) {
            if (slice == grow_at) ms[0].cpu.grow();
            const kt = ms[0].run(777);
            const kr = ms[1].runRef(777);
            try expectEqMachines(&ms[0], &ms[1], kt, kr);
            if (kr == kw.KW_EV_BREAKPOINT) break;
        }
        try t.expect(slice >= grow_at);
        try t.expectEqual(@as(usize, 1 << 16), ms[0].cpu.blocks().len);
        try t.expectEqual(@as(u64, 3000), ms[0].regs.gpr[state.RSI]);
        if (jc.enabled) try t.expect(jitStats(&ms[0]).compiles > 0);
    }
}

test "x64 jit: regression for opposite signs in FCOM and FCOMI" {
    // The compare, how many operands it pops and whether it sets EFLAGS.
    const forms = [_]struct { []const u8, u8, bool }{
        .{ &.{ 0xd8, 0xd1 }, 0, false }, // fcom st1
        .{ &.{ 0xdb, 0xf1 }, 0, true }, // fcomi st0, st1
        .{ &.{ 0xd8, 0xd9 }, 1, false }, // fcomp st1
        .{ &.{ 0xde, 0xd9 }, 2, false }, // fcompp
        .{ &.{ 0xda, 0xe9 }, 2, false }, // fucompp
        .{ &.{ 0xdf, 0xf1 }, 1, true }, // fcomip st0, st1
        .{ &.{ 0xdf, 0xe9 }, 1, true }, // fucomip st0, st1
        .{ &.{ 0xd8, 0x13 }, 0, false }, // fcom dword [ebx]
        .{ &.{ 0xd8, 0x1b }, 1, false }, // fcomp dword [ebx]
    };
    for ([_]bool{ false, true }) |compat| {
        for (forms) |form| {
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            // fld [ebx]; fld [ebx+4]; compare; fstp st0 for what is left; jmp start
            var code: [16]u8 = undefined;
            var n: usize = 0;
            for ([_]u8{ 0xd9, 0x03, 0xd9, 0x43, 4 }) |b| {
                code[n] = b;
                n += 1;
            }
            @memcpy(code[n..][0..form[0].len], form[0]);
            n += form[0].len;
            for (form[1]..2) |_| {
                code[n] = 0xdd;
                code[n + 1] = 0xd8;
                n += 2;
            }
            code[n] = 0xeb;
            code[n + 1] = @bitCast(-@as(i8, @intCast(n + 2)));
            n += 2;
            for (&ms) |*m| {
                m.code(0x10000, code[0..n]);
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RBX] = 0x20000;
            }
            for ([_][2]f32{ .{ 1, -1 }, .{ -1, 1 }, .{ -1, -1 }, .{ 0, -0.0 }, .{ -0.0, 0 } }) |pair| {
                for (&ms) |*m| {
                    const data = m.mapPage(0x20000, PTE_R | PTE_W);
                    std.mem.writeInt(u32, data[0..4], @bitCast(pair[0]), .little);
                    std.mem.writeInt(u32, data[4..8], @bitCast(pair[1]), .little);
                }
                const budget = 6 * 512;
                const ev = ms[0].run(budget);
                try expectEqMachines(&ms[0], &ms[1], ev, ms[1].runRef(budget));
                const flags = if (form[2]) ms[0].regs.rflags else ms[0].regs.fpu_sw >> 8;
                const expected: u64 = if (pair[1] == pair[0]) 0x40 else if (pair[1] < pair[0]) 1 else 0;
                try t.expectEqual(expected, flags & 0x45);
            }
            if (jc.enabled) try t.expect(jitStats(&ms[0]).entries != 0);
        }
    }
}

test "x64 jit: an access into a faulting page reports its first byte there" {
    // Physical CPU oracle: a user program's si_addr on a Ryzen 9 9950X3D, 2026-12-26.
    const forms = [_]struct { []const u8, u64 }{
        .{ &.{ 0x0f, 0x11, 0x03 }, 16 }, // movups [rbx], xmm0
        .{ &.{ 0xc5, 0xfc, 0x11, 0x03 }, 32 }, // vmovups [rbx], ymm0
        .{ &.{ 0xdb, 0x3b }, 10 }, // fstp tbyte [rbx]
        .{ &.{ 0xdf, 0x33 }, 10 }, // fbstp [rbx]
        .{ &.{ 0xf0, 0x0f, 0xc7, 0x0b }, 8 }, // lock cmpxchg8b [rbx]
        .{ &.{ 0x48, 0x89, 0x03 }, 8 }, // mov [rbx], rax
    };
    for (forms) |form| {
        for ([_]u64{ 1, 3, form[1] - 1 }) |before| {
            var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                m.code(0x10000, &.{ 0xd9, 0xee }); // fldz
                m.code(0x10002, form[0]);
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RBX] = 0x21000 - before;
                @memset(m.mapPage(0x20000, PTE_R | PTE_W), 0xa5);
                _ = m.mapPage(0x21000, PTE_R);
            }
            try expectEqMachines(&ms[0], &ms[1], ms[0].run(100), ms[1].runRef(100));
            for (&ms) |*m| {
                try t.expectEqual(@as(u32, kw.KW_EV_FAULT), m.cpu.ev.kind);
                try t.expectEqual(@as(u64, 0x21000), m.cpu.ev.addr);
                for (m.mapPage(0x20000, PTE_R | PTE_W)) |b| try t.expectEqual(@as(u8, 0xa5), b);
            }
        }
    }
}

test "x64 jit: PUSHA and POPA fault as eight accesses" {
    // Physical CPU oracle: an i386 program's si_addr, registers and memory on
    // a Ryzen 9 9950X3D, 2026-12-27 (fault-audit32.c has the same cases).
    const boundary: u64 = 0x21000;
    const Case = struct { bytes: []const u8, step: u64, push: bool };
    for ([_]Case{
        .{ .bytes = &.{0x60}, .step = 4, .push = true }, // pushad
        .{ .bytes = &.{ 0x66, 0x60 }, .step = 2, .push = true }, // pushaw
        .{ .bytes = &.{0x61}, .step = 4, .push = false }, // popad
        .{ .bytes = &.{ 0x66, 0x61 }, .step = 2, .push = false }, // popaw
    }) |case| for ([_]bool{ false, true }) |high| for (1..8 * case.step) |below| {
        const frame = boundary - below;
        // The slot that faults first, and the first byte of it in the bad page.
        var slot: u64 = if (case.push) 7 else 0;
        while (if (high) frame + (slot + 1) * case.step <= boundary else frame + slot * case.step >= boundary) {
            if (case.push) slot -= 1 else slot += 1;
        }
        const at = frame + slot * case.step;
        const want = if (high) @max(at, boundary) else at;
        const sp = if (case.push) frame + 8 * case.step else frame;

        var ms: [2]Machine = .{ try Machine.init(t.allocator, true), try Machine.init(t.allocator, true) };
        defer for (&ms) |*m| m.deinit();
        var before: Regs = undefined;
        for (&ms) |*m| {
            m.code(0x10000, case.bytes);
            m.regs.rip = 0x10000;
            for (0..8) |i| m.regs.gpr[i] = 0x01010101 * (i + 1);
            m.regs.gpr[state.RSP] = sp;
            before = m.regs;
            const bad: u64 = if (case.push) PTE_R else 0;
            @memset(m.mapPage(0x20000, if (high) PTE_R | PTE_W else bad), 0xa5);
            @memset(m.mapPage(boundary, if (high) bad else PTE_R | PTE_W), 0xa5);
        }
        try expectEqMachines(&ms[0], &ms[1], ms[0].run(100), ms[1].runRef(100));
        for (&ms) |*m| {
            try t.expectEqual(@as(u32, kw.KW_EV_FAULT), m.cpu.ev.kind);
            try t.expectEqual(want, m.cpu.ev.addr);
            try t.expectEqual(@as(u64, 0x10000), m.regs.rip);
            var gpr = before.gpr;
            if (!case.push) for (0..slot) |i| if (i != 3) {
                const mask: u64 = (@as(u64, 1) << @intCast(8 * case.step)) - 1;
                gpr[7 - i] = (gpr[7 - i] & ~mask) | (0xa5a5a5a5 & mask);
            };
            try t.expectEqualSlices(u64, &gpr, &m.regs.gpr);
            for ([_]u64{ 0x20000, boundary }) |page| for (m.mapPage(page, 0), page..) |b, va| {
                const pushed = case.push and va >= at + case.step and va < sp;
                const reg = 7 -% (va -% frame) / case.step;
                const v = if (pushed) before.gpr[@intCast(reg)] >> @intCast(8 * ((va - frame) % case.step)) else 0xa5;
                try t.expectEqual(@as(u8, @truncate(v)), b);
            };
        }
    };
}

test "x64 jit: flags are dead only where nothing can see them" {
    const Blocks = @import("../tier.zig").Blocks;
    const alu = @import("alu.zig");
    const Case = struct { code: []const u8, dead: []const usize, head_dead: bool };
    for ([_]Case{
        // ADD; ADD; INT3: only the first one's
        .{ .code = &.{ 0x01, 0xc1, 0x01, 0xd3, 0xcc }, .dead = &.{0}, .head_dead = true },
        // SHL 3; IMUL; LEA; TEST: moves, products and shifts in between see nothing
        .{ .code = &.{ 0xc1, 0xe0, 3, 0x0f, 0xaf, 0xc1, 0x8d, 0x04, 0x01, 0x85, 0xc0, 0xcc }, .dead = &.{ 0, 1, 2 }, .head_dead = true },
        // INC keeps CF, which its reader needs from the ADD
        .{ .code = &.{ 0x01, 0xc1, 0xff, 0xc3, 0xcc }, .dead = &.{}, .head_dead = true },
        // INC; ADD: all of INC's, and the incoming CF
        .{ .code = &.{ 0xff, 0xc3, 0x01, 0xc1, 0xcc }, .dead = &.{0}, .head_dead = true },
        // A load may fault with the ADD's flags
        .{ .code = &.{ 0x01, 0xc1, 0x8b, 0x03, 0x01, 0xc1, 0xcc }, .dead = &.{1}, .head_dead = true },
        // SBB reads CF
        .{ .code = &.{ 0x01, 0xc1, 0x19, 0xc0, 0x01, 0xc1, 0xcc }, .dead = &.{1}, .head_dead = true },
        // SHL CL may keep all of them
        .{ .code = &.{ 0xd3, 0xe0, 0xcc }, .dead = &.{}, .head_dead = false },
    }) |case| {
        var m = try Machine.init(t.allocator, false);
        defer m.deinit();
        m.code(0x10000, case.code);
        const b = try m.cpu.lookupIn(Blocks, 0x10000);
        const l = alu.liveness(emit_mod.ops(m.cpu, b));
        try t.expectEqual(case.dead.len, l.dead.count());
        for (case.dead) |k| try t.expect(l.dead.isSet(k));
        try t.expectEqual(case.head_dead, l.head_dead);
    }
    // The longest block: its last instruction and the goto are ops 63 and 64.
    var m = try Machine.init(t.allocator, false);
    defer m.deinit();
    m.code(0x10000, &(([_]u8{ 0x01, 0xc1 } ** 70) ++ .{0xcc}));
    const b = try m.cpu.lookupIn(Blocks, 0x10000);
    const l = alu.liveness(emit_mod.ops(m.cpu, b));
    try t.expectEqual(@as(usize, 63), l.dead.count());
    try t.expect(!l.dead.isSet(63) and !l.dead.isSet(64));
}

test "x64 jit: every flag producer and condition at every width matches the reference" {
    // [producer][condition]; the condition is read by SETcc and by Jcc, the
    // complete flags after it by INT3 (whose hand-back stores them). Every
    // producer, on a register and in memory, also follows each kind of lazy
    // state. A memory form may fault with that state's flags, so they are
    // live until it replaces them; before a register form that replaces all
    // six they are dead.
    const Producer = struct { op: u8, modrm: u8, imm: ?u8 = null };
    const producers = [_]Producer{
        .{ .op = 0x00, .modrm = 0xc8 }, // ADD
        .{ .op = 0x08, .modrm = 0xc8 }, // OR
        .{ .op = 0x10, .modrm = 0xc8 }, // ADC
        .{ .op = 0x18, .modrm = 0xc8 }, // SBB
        .{ .op = 0x20, .modrm = 0xc8 }, // AND
        .{ .op = 0x28, .modrm = 0xc8 }, // SUB
        .{ .op = 0x38, .modrm = 0xc8 }, // CMP
        .{ .op = 0x84, .modrm = 0xc8 }, // TEST
        .{ .op = 0x84, .modrm = 0xc0 }, // TEST same
        .{ .op = 0x80, .modrm = 0xf8, .imm = 0x80 }, // CMP imm8
        .{ .op = 0xf6, .modrm = 0xd8 }, // NEG
        .{ .op = 0xfe, .modrm = 0xc0 }, // INC
        .{ .op = 0xfe, .modrm = 0xc8 }, // DEC
        .{ .op = 0xd0, .modrm = 0xe0 }, // SHL 1
        .{ .op = 0xd0, .modrm = 0xe8 }, // SHR 1
        .{ .op = 0xd0, .modrm = 0xf8 }, // SAR 1
        .{ .op = 0xc0, .modrm = 0xe8, .imm = 3 }, // SHR 3
        .{ .op = 0xc0, .modrm = 0xe0, .imm = 7 }, // SHL 7
        .{ .op = 0xc0, .modrm = 0xf8, .imm = 5 }, // SAR 5
        .{ .op = 0xd2, .modrm = 0xe0 }, // SHL CL
        .{ .op = 0xd2, .modrm = 0xe8 }, // SHR CL
        .{ .op = 0xd2, .modrm = 0xf8 }, // SAR CL
        .{ .op = 0xc0, .modrm = 0xc0, .imm = 3 }, // ROL 3
        .{ .op = 0xd0, .modrm = 0xc8 }, // ROR 1
    };
    const before = [_]?Producer{
        null,
        .{ .op = 0x38, .modrm = 0xca }, // CMP EDX, ECX
        .{ .op = 0x00, .modrm = 0xca }, // ADD
        .{ .op = 0x18, .modrm = 0xca }, // SBB
        .{ .op = 0x20, .modrm = 0xca }, // AND
        .{ .op = 0xfe, .modrm = 0xca }, // DEC EDX
        .{ .op = 0xc0, .modrm = 0xea, .imm = 3 }, // SHR EDX, 3
    };
    const values = [_]u64{ 0, 1, 0x7f, 0x80, 0xff, 0x7fff, 0x8000, 0xffff, 0x7fff_ffff, 0x8000_0000, 0xffff_ffff, 0x7fff_ffff_ffff_ffff, 0x8000_0000_0000_0000, 0xffff_ffff_ffff_ffff, 0x1234_5678_9abc_def0 };
    var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
    defer for (&ms) |*m| m.deinit();
    for (&ms) |*m| m.mapData(0x20000, 1, PTE_R | PTE_W);
    var pc: u64 = 0x100000;
    var program: usize = 0;
    for (before) |first| for (producers) |p| for ([_]u8{ 8, 16, 32, 64 }) |size| for (0..16) |cc| for ([_]bool{ false, true }) |jump| for ([_]bool{ false, true }) |mem| {
        if (if (first == null) mem else jump == (cc & 4 != 0)) continue;
        var code: [24]u8 = undefined;
        var n: usize = 0;
        for ([_]?Producer{ first, p }, 0..) |maybe, k| {
            const x = maybe orelse continue;
            if (size == 16) pushInsn(&code, &n, &.{0x66}) else if (size == 64) pushInsn(&code, &n, &.{0x48});
            // 83 /7 ib is CMP's immediate form of 80 at the other widths.
            pushInsn(&code, &n, &.{ x.op + @as(u8, if (size == 8) 0 else if (x.op == 0x80) 3 else 1), if (mem and k == 1) x.modrm & 0x38 | 3 else x.modrm }); // [RBX]
            if (x.imm) |imm| pushInsn(&code, &n, &.{imm});
        }
        const tail: []const u8 = if (jump)
            &.{ 0x70 | @as(u8, @intCast(cc)), 2, 0x89, 0xc7, 0xcc } // Jcc +2; MOV EDI, EAX; INT3
        else
            &.{ 0x0f, 0x90 | @as(u8, @intCast(cc)), 0xc2, 0xcc }; // SETcc DL; INT3
        @memcpy(code[n..][0..tail.len], tail);
        for (&ms) |*m| m.code(pc, code[0 .. n + tail.len]);
        for (values, 0..) |a, i| for (values, 0..) |b, j| {
            if (if (first == null) (i + j + cc) % 3 != 0 else (i * values.len + j + program) % 53 != 0) continue;
            for (&ms) |*m| {
                m.regs.rip = pc;
                m.regs.gpr[state.RAX] = a;
                m.regs.gpr[state.RCX] = b;
                m.regs.gpr[state.RDX] = if (first == null or i & 1 != 0) 0x5555 else b;
                m.regs.gpr[state.RBX] = 0x20000;
                std.mem.writeInt(u64, m.mapPage(0x20000, 0)[0..8], a, .little);
                m.regs.gpr[state.RDI] = 0;
                m.regs.rflags = if ((i ^ j) & 1 != 0) 0xad7 else 0x202;
            }
            const x = ms[0].run(100);
            const y = ms[1].runRef(100);
            expectEqMachines(&ms[0].used(), &ms[1].used(), x, y) catch |err| {
                std.debug.print("after {any}: producer {x} /{x} size {} cc {} jump {} mem {} a={x} b={x}\n", .{ first, p.op, p.modrm, size, cc, jump, mem, a, b });
                return err;
            };
        };
        program += 1;
        pc = 0x100000 + (pc + 32) % 0x4000;
    };
    try t.expectEqualSlices(u8, ms[1].mem, ms[0].mem);
    if (jc.enabled) {
        try t.expect(jitStats(&ms[0]).compiles != 0);
        try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    }
}

test "x64 jit: a byte or word shift after a live compare leaves its own flags" {
    // A shift of memory may fault with the compare's flags, which are lazy
    // then, without a result, until the shift replaces them.
    const between = [_][]const u8{
        &.{},
        &.{ 0x8b, 0x77, 0x40 }, // MOV ESI, [RDI + 64]
        &.{ 0x0f, 0x92, 0xc2 }, // SETB DL
        &.{0x72}, // JB to the INT3
    };
    const operands = [_][2]u64{ .{ 5, 5 }, .{ 0x8000_0000, 1 }, .{ 1, 2 } };
    const values = [_]u64{ 0, 1, 0x50, 0x81, 0x8001 };
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| m.mapData(0x20000, 1, PTE_R | PTE_W);
        var pc: u64 = 0x100000;
        for (between) |mid| for ([_]u8{ 8, 16 }) |size| for ([_]u8{ 4, 5, 7 }) |kind| for ([_]bool{ false, true }) |mem| for ([_]?u8{ null, 4 }) |count| for (0..16) |cc| for ([_]bool{ false, true }) |jump| {
            var code: [32]u8 = undefined;
            var n: usize = 0;
            pushInsn(&code, &n, &.{ 0x39, 0xd8 }); // CMP EAX, EBX
            pushInsn(&code, &n, mid);
            const jb = mid.len == 1;
            if (jb) n += 1;
            const jb_end = n;
            if (size == 16) pushInsn(&code, &n, &.{0x66});
            const wide: u8 = @intFromBool(size == 16);
            const modrm: u8 = (if (mem) @as(u8, 0x07) else 0xc1) | (kind << 3); // [RDI], or CL and CX
            if (count) |c| pushInsn(&code, &n, &.{ 0xc0 | wide, modrm, c }) else pushInsn(&code, &n, &.{ 0xd0 | wide, modrm });
            pushInsn(&code, &n, if (jump)
                &.{ 0x70 | @as(u8, @intCast(cc)), 2, 0x89, 0xc6, 0xcc } // Jcc +2; MOV ESI, EAX; INT3
            else
                &.{ 0x0f, 0x90 | @as(u8, @intCast(cc)), 0xc2, 0xcc }); // SETcc DL; INT3
            if (jb) code[jb_end - 1] = @intCast(n - 1 - jb_end);
            for (&ms) |*m| m.code(pc, code[0..n]);
            for (operands) |ab| for (values) |v| {
                for (&ms) |*m| {
                    m.regs.rip = pc;
                    m.regs.gpr[state.RAX] = ab[0];
                    m.regs.gpr[state.RBX] = ab[1];
                    m.regs.gpr[state.RCX] = v;
                    m.regs.gpr[state.RDX] = 0x5555;
                    m.regs.gpr[state.RSI] = 0;
                    m.regs.gpr[state.RDI] = 0x20000;
                    m.regs.rflags = 0x202;
                    std.mem.writeInt(u64, m.mapPage(0x20000, 0)[0..8], v, .little);
                }
                const x = ms[0].run(100);
                const y = ms[1].runRef(100);
                expectEqMachines(&ms[0].used(), &ms[1].used(), x, y) catch |err| {
                    std.debug.print("compat {} code {x} a={x} b={x} value={x}\n", .{ compat, code[0..n], ab[0], ab[1], v });
                    return err;
                };
            };
            pc = 0x100000 + (pc + 32) % 0x4000;
        };
        try t.expectEqualSlices(u8, ms[1].mem, ms[0].mem);
        if (jc.enabled) {
            try t.expect(jitStats(&ms[0]).compiles != 0);
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        }
    }
}

test "x64 jit: revalidation sees a change of any byte of a block, and of none around it" {
    const Blocks = @import("../tier.zig").Blocks;
    // Blocks of 1 to 40 bytes (NOPs, a five-byte MOV between), then INT3,
    // at every alignment; and one whose last instruction leaves the page.
    for ([_]bool{ false, true }) |compat| for (0..41) |n| for ([_]u64{ 0, 1, 5 }) |at| for ([_]bool{ false, true }) |cross| {
        var m = try Machine.init(t.allocator, compat);
        defer m.deinit();
        var code: [48]u8 = @splat(0x90);
        if (n >= 9) code[2..7].* = .{ 0xb8, 1, 2, 3, 4 };
        const end: usize = if (cross) n + 5 else n + 1;
        if (cross) code[n..][0..5].* = .{ 0xb9, 5, 6, 7, 8 } else code[n] = 0xcc;
        code[end] = 0xcc;
        const first = if (cross) n + 1 + at / 5 else end; // bytes in the first page
        const pc: u64 = if (cross) 0x11000 - first else 0x10100 + at;
        // Without the JIT a block ends before a crossing instruction that
        // is not its first.
        const here = if (cross and !jc.enabled and n != 0) n else first;
        const page = m.mapPage(0x10000, PTE_R | PTE_X);
        const next = m.mapPage(0x11000, PTE_R | PTE_X);
        const off: usize = @intCast(pc & 0xfff);
        for (code[0 .. end + 1], 0..) |byte, k| {
            if (off + k < 4096) page[off + k] = byte else next[off + k - 4096] = byte;
        }
        const b = try m.cpu.lookupIn(Blocks, pc | (@as(u64, @intFromBool(compat)) << 63));
        try t.expect(Blocks.validate(m.cpu, b));
        const lo = off - @min(off, 9);
        for (lo..@min(4096, off + here + 9)) |k| {
            page[k] ^= 0x41;
            try t.expectEqual(k < off or k >= off + here, Blocks.validate(m.cpu, b));
            page[k] ^= 0x41;
        }
    };
}

test "x64 jit: inline SSE4.2 CRC32 matches the reference across widths, registers, memory and faults" {
    const cases = [_]struct { bytes: []const u8, compat_ok: bool }{
        .{ .bytes = &.{ 0xf2, 0x0f, 0x38, 0xf0, 0xc3 }, .compat_ok = true }, // crc32 eax, bl
        .{ .bytes = &.{ 0xf2, 0x0f, 0x38, 0xf0, 0xc4 }, .compat_ok = true }, // crc32 eax, ah (high byte)
        .{ .bytes = &.{ 0x66, 0xf2, 0x0f, 0x38, 0xf1, 0xc3 }, .compat_ok = true }, // crc32 eax, bx
        .{ .bytes = &.{ 0xf2, 0x0f, 0x38, 0xf1, 0xc3 }, .compat_ok = true }, // crc32 eax, ebx
        .{ .bytes = &.{ 0xf2, 0x48, 0x0f, 0x38, 0xf0, 0xc3 }, .compat_ok = false }, // crc32 rax, bl
        .{ .bytes = &.{ 0xf2, 0x48, 0x0f, 0x38, 0xf1, 0xc3 }, .compat_ok = false }, // crc32 rax, rbx
        .{ .bytes = &.{ 0xf2, 0x0f, 0x38, 0xf0, 0x06 }, .compat_ok = true }, // crc32 eax, byte [rsi]
        .{ .bytes = &.{ 0x66, 0xf2, 0x0f, 0x38, 0xf1, 0x06 }, .compat_ok = true }, // crc32 eax, word [rsi]
        .{ .bytes = &.{ 0xf2, 0x0f, 0x38, 0xf1, 0x06 }, .compat_ok = true }, // crc32 eax, dword [rsi]
        .{ .bytes = &.{ 0xf2, 0x48, 0x0f, 0x38, 0xf1, 0x06 }, .compat_ok = false }, // crc32 rax, qword [rsi]
    };
    const addrs = [_]u64{ 0x20000, 0x20003, 0x20ffd, 0x30000 };
    for ([_]bool{ false, true }) |compat| {
        for (cases) |tc| {
            if (compat and !tc.compat_ok) continue;
            var code: [16]u8 = undefined;
            @memcpy(code[0..tc.bytes.len], tc.bytes);
            code[tc.bytes.len] = 0xcc;
            for (addrs) |addr| {
                var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
                defer for (&ms) |*m| m.deinit();
                for (&ms) |*m| {
                    m.code(0x10000, code[0 .. tc.bytes.len + 1]);
                    const p0 = m.mapPage(0x20000, PTE_R);
                    const p1 = m.mapPage(0x21000, PTE_R);
                    for (0..4096) |i| {
                        p0[i] = @truncate(i *% 73 +% 19);
                        p1[i] = @truncate(i *% 41 +% 7);
                    }
                    m.regs.rip = 0x10000;
                    m.regs.gpr[state.RAX] = 0xdead_beef_1234_5678;
                    m.regs.gpr[state.RBX] = 0x0123_4567_89ab_cdef;
                    m.regs.gpr[state.RSI] = addr;
                    m.regs.rflags = 0x246;
                }
                const a = ms[0].run(100);
                const b = ms[1].runRef(100);
                try expectEqMachines(&ms[0].used(), &ms[1].used(), a, b);
            }
        }
    }
    // Loop of 64-bit CRC32 compiles and matches reference; SSE4.2 disabled still raises #UD.
    const loop_code = [_]u8{
        0xf2, 0x48, 0x0f, 0x38, 0xf1, 0x06, // crc32 rax, qword [rsi]
        0x48, 0x83, 0xc6, 0x08, // add rsi, 8
        0xff, 0xc9, // dec ecx
        0x75, 0xf2, // jnz -14
        0xcc,
    };
    for ([_]bool{ true, false }) |has_sse42| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            if (!has_sse42) m.cpu.priv.x64.isa &= ~(@as(u64, 1) << @intFromEnum(state.Feature.sse4_2));
            m.code(0x10000, &loop_code);
            const p = m.mapPage(0x20000, PTE_R);
            for (0..4096) |i| p[i] = @truncate(i *% 131 +% 5);
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RAX] = 0x9876_5432;
            m.regs.gpr[state.RSI] = 0x20000;
            m.regs.gpr[state.RCX] = 200;
        }
        const a = ms[0].run(5000);
        const b = ms[1].runRef(5000);
        try expectEqMachines(&ms[0].used(), &ms[1].used(), a, b);
        if (has_sse42 and jc.enabled) {
            try t.expect(jitStats(&ms[0]).compiles != 0);
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        }
    }
}

test "x64 jit: coalesced CALL, RET, PUSH imm and LEAVE match the reference including page-boundary faults" {
    // main (0x10000): loop: call callee (+7); dec ecx; jnz loop (-9); int3
    // callee (0x1000a): push rbp/ebp; mov rbp/ebp, rsp/esp; push 0x42; add eax, [rsp]; leave; ret
    const code64 = [_]u8{
        0xe8, 0x05, 0x00, 0x00, 0x00, // call 0x1000a
        0xff, 0xc9, // dec ecx
        0x75, 0xf7, // jnz 0x10000
        0xcc, // int3
        0x55, // push rbp
        0x48, 0x89, 0xe5, // mov rbp, rsp
        0x6a, 0x42, // push 0x42
        0x03, 0x04, 0x24, // add eax, [rsp]
        0xc9, // leave
        0xc3, // ret
    };
    const code32 = [_]u8{
        0xe8, 0x05, 0x00, 0x00, 0x00, // call 0x1000a
        0x49, // dec ecx
        0x75, 0xf8, // jnz 0x10000
        0x90, 0xcc, // nop; int3
        0x55, // push ebp
        0x89, 0xe5, // mov ebp, esp
        0x6a, 0x42, // push 0x42
        0x03, 0x04, 0x24, // add eax, [esp]
        0xc9, // leave
        0xc3, // ret
    };
    for ([_]bool{ false, true }) |compat| {
        const code = if (compat) &code32 else &code64;
        // Normal stack + boundary stacks where PUSH/CALL or LEAVE/RET straddles an unmapped page
        const sps = [_]u64{ 0x20800, 0x20010, 0x20008, 0x20004, 0x20ff8, 0x20ffc };
        for (sps) |sp| {
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                m.code(0x10000, code);
                _ = m.mapPage(0x20000, PTE_R | PTE_W);
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RSP] = sp;
                m.regs.gpr[state.RBP] = 0x20900;
                m.regs.gpr[state.RCX] = 40;
                m.regs.gpr[state.RAX] = 1;
            }
            const a = ms[0].run(4000);
            const b = ms[1].runRef(4000);
            try expectEqMachines(&ms[0].used(), &ms[1].used(), a, b);
            if (sp == 0x20800 and jc.enabled) {
                try t.expect(jitStats(&ms[0]).compiles != 0);
                try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
            }
        }
    }
}

test "x64 jit: cold hand-backs and budget stops preserve deferred flags through the epilogue" {
    // Region with two members:
    // A (0x10000): add eax, ebx; mov ecx, [rsi]; jmp B (+0)
    // B (0x10006): sub edx, ecx; dec ebp; jnz A (-11); int3
    const code = [_]u8{
        0x01, 0xd8, // add eax, ebx
        0x8b, 0x0e, // mov ecx, [rsi]
        0xeb, 0x00, // jmp +0 (splits block into member B)
        0x29, 0xca, // sub edx, ecx
        0xff, 0xcd, // dec ebp
        0x75, 0xf4, // jnz -12 (0x10000)
        0xcc, // int3
    };
    for ([_]bool{ false, true }) |compat| {
        // 1) Small-budget stops inside the region (checkedEntry stop path)
        for ([_]u64{ 7, 13, 29, 500 }) |budget| {
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                m.code(0x10000, &code);
                std.mem.writeInt(u32, m.mapPage(0x20000, PTE_R)[0..4], 0x1357_2468, .little);
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RAX] = 0x7fff_fff0;
                m.regs.gpr[state.RBX] = 0x25;
                m.regs.gpr[state.RDX] = 0x8000_0005;
                m.regs.gpr[state.RSI] = 0x20000;
                m.regs.gpr[state.RBP] = 40;
                m.regs.rflags = 0x203;
            }
            const a = ms[0].run(budget);
            const b = ms[1].runRef(budget);
            try expectEqMachines(&ms[0].used(), &ms[1].used(), a, b);
        }
        // 2) Cold TLB hand-back right after ADD (static lazy flags -> deferState -> epilogue)
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, &code);
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RAX] = 0xffff_fffe;
            m.regs.gpr[state.RBX] = 5;
            m.regs.gpr[state.RSI] = 0x30000; // unmapped -> fault after ADD
            m.regs.gpr[state.RBP] = 5;
            m.regs.rflags = 0x202;
        }
        const a = ms[0].run(50);
        const b = ms[1].runRef(50);
        try expectEqMachines(&ms[0].used(), &ms[1].used(), a, b);
    }
}

test "x64 jit: FS-segment accesses coalesce and hoist in 64-bit mode" {
    // 1. Self-loop reading fs:[0x28] and fs:[-8] and writing fs:[0x30].
    const self_loop = [_]u8{
        0x64, 0x48, 0x8b, 0x04, 0x25, 0x28, 0x00, 0x00, 0x00, // mov rax, fs:[0x28]
        0x64, 0x48, 0x03, 0x04, 0x25, 0xf8, 0xff, 0xff, 0xff, // add rax, fs:[-8]
        0x64, 0x48, 0x89, 0x04, 0x25, 0x30, 0x00, 0x00, 0x00, // mov fs:[0x30], rax
        0xff, 0xcf, // dec edi
        0x75, 0xe1, // jnz -31
        0xcc,
    };
    for (0..5) |scenario| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        const before = mem_jit.hoist_count.pre;
        for (&ms) |*m| {
            m.setupStack(0x40000);
            m.code(0x10000, &self_loop);
            const data = m.mapPage(0x20000, if (scenario == 3) PTE_R else PTE_R | PTE_W);
            for (data, 0..) |*x, i| x.* = @truncate(i *% 5 +% 3);
            if (scenario == 1) {
                const next = m.mapPage(0x21000, PTE_R | PTE_W);
                for (next, 0..) |*x, i| x.* = @truncate(i *% 7 +% 1);
            }
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RDI] = 80;
            m.regs.fs_base = switch (scenario) {
                1, 2 => 0x20fe0,
                4 => 0x0001_0000_0000_0000,
                else => 0x20100,
            };
        }
        const a = ms[0].run(20000);
        const b = ms[1].runRef(20000);
        errdefer std.debug.print("fs self-loop scenario={} event={}\n", .{ scenario, a });
        try expectEqMachines(&ms[0], &ms[1], a, b);
        if (scenario == 0 or scenario == 1) try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        if (scenario == 2 or scenario == 3) try t.expectEqual(@as(u32, kw.KW_EV_FAULT), a);
        if (jc.enabled) {
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
            if (scenario == 0) try t.expect(mem_jit.hoist_count.pre > before);
        }
    }

    // 2. Two-block region loop with WRFSBASE switching fs_base between loops.
    const rg_loop = [_]u8{
        0xbf, 0x2c, 0x01, 0x00, 0x00, // mov edi, 300
        0x64, 0x48, 0x8b, 0x04, 0x25, 0x28, 0x00, 0x00, 0x00, // mov rax, fs:[0x28]
        0x64, 0x48, 0x01, 0x04, 0x25, 0x30, 0x00, 0x00, 0x00, // add fs:[0x30], rax
        0xeb, 0x01, 0xcc, // jmp +1 (force 2-block loop)
        0xff, 0xcf, // dec edi
        0x75, 0xe7, // jnz -25
        0xeb, 0x01, 0xcc, // jmp +1
    };
    const wrfs = [_]u8{
        0x48, 0x81, 0xc3, 0x00, 0x20, 0x00, 0x00, // add rbx, 0x2000
        0xf3, 0x48, 0x0f, 0xae, 0xd3, // wrfsbase rbx
    };
    var rg_code: [rg_loop.len * 2 + wrfs.len + 1]u8 = undefined;
    @memcpy(rg_code[0..rg_loop.len], &rg_loop);
    @memcpy(rg_code[rg_loop.len..][0..wrfs.len], &wrfs);
    @memcpy(rg_code[rg_loop.len + wrfs.len ..][0..rg_loop.len], &rg_loop);
    rg_code[rg_code.len - 1] = 0xcc;
    {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        const before = mem_jit.hoist_count.rg;
        for (&ms) |*m| {
            m.setupStack(0x40000);
            m.code(0x10000, &rg_code);
            const p0 = m.mapPage(0x20000, PTE_R | PTE_W);
            const p2 = m.mapPage(0x22000, PTE_R | PTE_W);
            for (p0, 0..) |*x, i| x.* = @truncate(i *% 3 +% 7);
            for (p2, 0..) |*x, i| x.* = @truncate(i *% 11 +% 5);
        }
        for (0..2) |_| {
            for (&ms) |*m| {
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RBX] = 0x20100;
                m.regs.fs_base = 0x20100;
            }
            const a = ms[0].run(200000);
            const b = ms[1].runRef(200000);
            try expectEqMachines(&ms[0], &ms[1], a, b);
            try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        }
        if (jc.enabled) {
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
            if (jitStats(&ms[0]).caps & jc.cap_v2 == 0) try t.expect(mem_jit.hoist_count.rg > before);
        }
    }

    // 3. Straight-line stack-canary + TLS coalesced block.
    const canary = [_]u8{
        0x64, 0x48, 0x8b, 0x04, 0x25, 0x28, 0x00, 0x00, 0x00, // mov rax, fs:[0x28]
        0x48, 0x89, 0x04, 0x24, // mov [rsp], rax
        0x64, 0x48, 0x83, 0x04, 0x25, 0xf8, 0xff, 0xff, 0xff, 0x01, // add qword fs:[-8], 1
        0x64, 0x48, 0x3b, 0x04, 0x25, 0x28, 0x00, 0x00, 0x00, // cmp rax, fs:[0x28]
        0x75, 0x02, // jne +2
        0x90, 0xcc, // nop; int3
        0x0f, 0x0b, // ud2
    };
    for ([_]u64{ 0x20100, 0x20fe0, 0x22100 }) |fs_base| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.setupStack(0x40000);
            m.code(0x10000, &canary);
            const p0 = m.mapPage(0x20000, PTE_R | PTE_W);
            for (p0, 0..) |*x, i| x.* = @truncate(i +% 1);
            _ = m.mapPage(0x22000, PTE_R); // read-only: write to fs:[-8] faults
            m.regs.rip = 0x10000;
            m.regs.fs_base = fs_base;
        }
        const a = ms[0].run(1000);
        const b = ms[1].runRef(1000);
        try expectEqMachines(&ms[0], &ms[1], a, b);
    }
}

test "x64 jit: cf_only liveness and MULX carry chains match the reference" {
    // 64-bit multi-precision carry chain: add + mulx + adc + prechecked load +
    // sbb + logic-clears-CF + cmovb/jb, plus dead-flag overwrites.
    const code64 = [_]u8{
        0x48, 0x8b, 0x37, // mov rsi, [rdi] (head TLB check)
        0x48, 0x01, 0xf0, // add rax, rsi (cf_only -> adc below)
        0xc4, 0xe2, 0xb3, 0xf6, 0xdf, // mulx rbx, r9, rdi (flags = .none)
        0x49, 0x11, 0xd8, // adc r8, rbx (cf_only -> adc below)
        0x48, 0x8b, 0x77, 0x08, // mov rsi, [rdi + 8] (prechecked .use)
        0x4c, 0x11, 0xc6, // adc rsi, r8 (cf_only -> jb below)
        0x72, 0x04, // jb +4
        0x48, 0x83, 0xc0, 0x01, // add rax, 1
        0x48, 0x29, 0xd8, // sub rax, rbx (cf_only -> sbb below)
        0x66, 0x0f, 0xef, 0xc0, // pxor xmm0, xmm0 (non-faulting)
        0x4c, 0x19, 0xc9, // sbb rcx, r9 (cf_only -> cmovb)
        0x48, 0x0f, 0x42, 0xc1, // cmovb rax, rcx
        0x48, 0x31, 0xd2, // xor rdx, rdx (cf_only -> adc)
        0x48, 0x11, 0xc2, // adc rdx, rax (dead -> overwritten by xor)
        0x48, 0x31, 0xf6, // xor rsi, rsi (all flags live at int3)
        0xcc,
    };
    const vals = [_]u64{ 0, 1, 0x7fff_ffff_ffff_ffff, 0x8000_0000_0000_0000, 0xffff_ffff_ffff_ffff, 0x1234_5678_9abc_def1 };
    {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, &code64);
            const page = m.mapPage(0x20000, PTE_R | PTE_W);
            std.mem.writeInt(u64, page[0..8], 0xffff_ffff_ffff_fff0, .little);
            std.mem.writeInt(u64, page[8..16], 0x8000_0000_0000_0001, .little);
        }
        for (vals) |a| for (vals) |b| {
            for (&ms) |*m| {
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RAX] = a;
                m.regs.gpr[state.RCX] = b;
                m.regs.gpr[state.RDX] = a ^ 0x5555_aaaa;
                m.regs.gpr[state.RDI] = 0x20000;
                m.regs.gpr[8] = b +% 7;
                m.regs.rflags = 0x202;
                m.cpu.icount = 0;
            }
            const x = ms[0].run(200);
            const y = ms[1].runRef(200);
            try expectEqMachines(&ms[0].used(), &ms[1].used(), x, y);
        };
        if (jc.enabled) {
            try t.expect(jitStats(&ms[0]).compiles != 0);
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        }
    }
    // 32-bit compat carry/borrow chain with dead and cf_only producers.
    const code32 = [_]u8{
        0x01, 0xd8, // add eax, ebx (cf_only)
        0xfe, 0xca, // dec dl (preserves CF under cf_only)
        0x87, 0xd9, // xchg ecx, ebx (non-faulting)
        0x11, 0xca, // adc edx, ecx (cf_only)
        0xff, 0xc0, // inc eax (preserves CF under cf_only)
        0x29, 0xd0, // sub eax, edx (cf_only)
        0x19, 0xd9, // sbb ecx, ebx (cf_only -> setb)
        0x0f, 0x92, 0xc0, // setb al
        0x09, 0xd2, // or edx, edx (cf_only -> adc)
        0x11, 0xc2, // adc edx, eax (all live at int3)
        0xcc,
    };
    const vals32 = [_]u64{ 0, 1, 0x7fff_ffff, 0x8000_0000, 0xffff_ffff };
    {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, true), try Machine.init(t.allocator, true) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| m.code(0x10000, &code32);
        for (vals32) |a| for (vals32) |b| {
            for (&ms) |*m| {
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RAX] = a;
                m.regs.gpr[state.RBX] = b;
                m.regs.gpr[state.RCX] = a ^ 0x1357_9bdf;
                m.regs.gpr[state.RDX] = b +% 3;
                m.regs.rflags = 0x202;
                m.cpu.icount = 0;
            }
            const x = ms[0].run(200);
            const y = ms[1].runRef(200);
            try expectEqMachines(&ms[0].used(), &ms[1].used(), x, y);
        };
        if (jc.enabled) {
            try t.expect(jitStats(&ms[0]).compiles != 0);
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        }
    }
}

test "x64 jit: inline carryOnly preserves CF across all deferred flag kinds and widths" {
    // Producer block -> jmp -> consumer block (inc edx; adc r8d/eax, esi; dec ecx; jnz).
    // The jump forces deferred flags (l_flag_kind) into carryOnly across every
    // add/sub/logic/shift width and exact state, with both initial CF=0 and CF=1.
    const producers = [_]struct { bytes: []const u8, compat_ok: bool }{
        .{ .bytes = &.{ 0x00, 0xfb }, .compat_ok = true }, // add bl, bh (add8)
        .{ .bytes = &.{ 0x66, 0x01, 0xf3 }, .compat_ok = true }, // add bx, si (add16)
        .{ .bytes = &.{ 0x01, 0xf3 }, .compat_ok = true }, // add ebx, esi (add32)
        .{ .bytes = &.{ 0x48, 0x01, 0xf3 }, .compat_ok = false }, // add rbx, rsi (add64)
        .{ .bytes = &.{ 0x28, 0xfb }, .compat_ok = true }, // sub bl, bh (sub8)
        .{ .bytes = &.{ 0x66, 0x29, 0xf3 }, .compat_ok = true }, // sub bx, si (sub16)
        .{ .bytes = &.{ 0x29, 0xf3 }, .compat_ok = true }, // sub ebx, esi (sub32)
        .{ .bytes = &.{ 0x48, 0x29, 0xf3 }, .compat_ok = false }, // sub rbx, rsi (sub64)
        .{ .bytes = &.{ 0x20, 0xfb }, .compat_ok = true }, // and bl, bh (logic8)
        .{ .bytes = &.{ 0x66, 0x21, 0xf3 }, .compat_ok = true }, // and bx, si (logic16)
        .{ .bytes = &.{ 0x21, 0xf3 }, .compat_ok = true }, // and ebx, esi (logic32)
        .{ .bytes = &.{ 0x48, 0x21, 0xf3 }, .compat_ok = false }, // and rbx, rsi (logic64)
        .{ .bytes = &.{ 0xd1, 0xeb }, .compat_ok = true }, // shr ebx, 1 (shift32, cf_kept)
        .{ .bytes = &.{0xf9}, .compat_ok = true }, // stc (exact)
    };
    const inputs = [_][2]u64{
        .{ 0x0000_0000_0000_00ff, 0x0000_0000_0000_0101 },
        .{ 0x0000_0000_ffff_fffe, 0x0000_0000_0000_0005 },
        .{ 0xffff_ffff_ffff_fff0, 0x0000_0000_0000_0020 },
        .{ 0x0000_0000_0000_1234, 0x0000_0000_0000_5678 },
    };
    for ([_]bool{ false, true }) |compat| {
        for (producers) |prod| {
            if (compat and !prod.compat_ok) continue;
            var code: [32]u8 = undefined;
            var n: usize = 0;
            @memcpy(code[n..][0..prod.bytes.len], prod.bytes);
            n += prod.bytes.len;
            // jmp +0 (split into two blocks so producer defers flags into l_flag_kind)
            code[n..][0..2].* = .{ 0xeb, 0x00 };
            n += 2;
            // consumer: inc edx (carryOnly via keepCf); adc eax, esi; sbb edi, edx; dec ecx; jnz producer; int3
            const tail = [_]u8{ 0xff, 0xc2, 0x11, 0xf0, 0x19, 0xd7, 0xff, 0xc9, 0x75 };
            @memcpy(code[n..][0..tail.len], &tail);
            n += tail.len;
            code[n] = @bitCast(@as(i8, @intCast(-@as(isize, @intCast(n + 1)))));
            code[n + 1] = 0xcc;
            n += 2;
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| m.code(0x10000, code[0..n]);
            for (inputs) |inp| for ([_]u64{ 0, 1 }) |cf| {
                for (&ms) |*m| {
                    m.regs.rip = 0x10000;
                    m.regs.rflags = 0x202 | cf;
                    m.regs.gpr[state.RBX] = inp[0];
                    m.regs.gpr[state.RSI] = inp[1];
                    m.regs.gpr[state.RCX] = 8;
                    m.regs.gpr[state.RDX] = 0x7fff_fffc;
                    m.regs.gpr[state.RAX] = 10;
                    m.regs.gpr[state.RDI] = 20;
                    m.cpu.icount = 0;
                }
                const a = ms[0].run(400);
                try expectEqMachines(&ms[0], &ms[1], a, ms[1].runRef(400));
                try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
            };
            if (jc.enabled) {
                try t.expect(jitStats(&ms[0]).entries != 0);
                try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
            }
        }
    }
}

test "x64 jit: SIB coalesced TLB checks keep faults, page crossings and index updates exact" {
    // loop: mov eax, [rbx+rcx*8]; add eax, [rbx+rcx*8+8]; mov [rbx+rcx*8], eax;
    // inc rcx/ecx; add eax, [rbx+rcx*8]; mov edx, [rcx*4+0x22010];
    // add edx, [rcx*4+0x22014]; add eax, [rbx+rcx*1+4]; add eax, [rcx+rbx*1+8];
    // dec edi; jnz loop; int3
    for ([_]bool{ false, true }) |compat| for (0..5) |scenario| {
        if (scenario == 4 and !compat) continue;
        var code: [64]u8 = undefined;
        var n: usize = 0;
        const p0 = [_]u8{
            0x8b, 0x04, 0xcb, // mov eax, [rbx+rcx*8]
            0x03, 0x44, 0xcb, 0x08, // add eax, [rbx+rcx*8+8]
            0x89, 0x04, 0xcb, // mov [rbx+rcx*8], eax
        };
        @memcpy(code[n..][0..p0.len], &p0);
        n += p0.len;
        if (!compat) {
            code[n] = 0x48; // REX.W for inc rcx
            n += 1;
        }
        const p1 = [_]u8{
            0xff, 0xc1, // inc rcx/ecx
            0x03, 0x04, 0xcb, // add eax, [rbx+rcx*8]
            0x8b, 0x14, 0x8d, 0x10, 0x20, 0x02, 0x00, // mov edx, [rcx*4+0x22010]
            0x03, 0x14, 0x8d, 0x14, 0x20, 0x02, 0x00, // add edx, [rcx*4+0x22014]
            0x03, 0x44, 0x0b, 0x04, // add eax, [rbx+rcx*1+4]
            0x03, 0x44, 0x19, 0x08, // add eax, [rcx+rbx*1+8]
            0xff, 0xcf, 0x75, // dec edi; jnz loop
        };
        @memcpy(code[n..][0..p1.len], &p1);
        n += p1.len;
        code[n] = @bitCast(@as(i8, @intCast(-@as(isize, @intCast(n + 1)))));
        code[n + 1] = 0xcc;
        n += 2;

        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, code[0..n]);
            const d0 = m.mapPage(0x20000, PTE_R | PTE_W);
            for (d0, 0..) |*x, i| x.* = @truncate(i *% 11 +% 5);
            switch (scenario) {
                1 => _ = m.mapPage(0x21000, PTE_R | PTE_W), // cross into writable page
                2 => {}, // cross into absent page -> fault
                3 => _ = m.mapPage(0x21000, PTE_R), // cross into read-only page -> write fault
                4 => {
                    _ = m.mapPage(0xffff_f000, PTE_R | PTE_W);
                    _ = m.mapPage(0, PTE_R | PTE_W);
                },
                else => {},
            }
            const d2 = m.mapPage(0x22000, PTE_R | PTE_W);
            for (d2, 0..) |*x, i| x.* = @truncate(i *% 13 +% 1);
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RBX] = switch (scenario) {
                1, 2, 3 => 0x20fc0,
                4 => 0xffff_ffd0,
                else => 0x20000,
            };
            m.regs.gpr[state.RCX] = 2;
            m.regs.gpr[state.RDI] = 16;
        }
        const a = ms[0].run(4000);
        const b = ms[1].runRef(4000);
        errdefer std.debug.print("SIB coalesced compat={} scenario={} event={}\n", .{ compat, scenario, a });
        try expectEqMachines(&ms[0], &ms[1], a, b);
        if (a == kw.KW_EV_FAULT) try t.expectEqual(ms[1].cpu.ev.access, ms[0].cpu.ev.access);
        if (scenario == 0 or scenario == 1 or scenario == 4) try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        if (scenario == 2 or scenario == 3) try t.expectEqual(@as(u32, kw.KW_EV_FAULT), a);
        if (jc.enabled) {
            try t.expect(jitStats(&ms[0]).compiles != 0);
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        }
    };
}

test "x64 jit mem: self-loop page windows across pages, straddles, faults, flags and SMC" {
    // 1. Forward copy across 3 pages (aligned, straddling page boundary, and unmapped fault)
    {
        const code = [_]u8{
            0x8b, 0x06, // mov eax, [rsi]
            0x89, 0x07, // mov [rdi], eax
            0x48, 0x83, 0xc6, 0x04, // add rsi, 4
            0x48, 0x83, 0xc7, 0x04, // add rdi, 4
            0x48, 0xff, 0xc9, // dec rcx
            0x75, 0xef, // jne -17
            0xcc, // int3
        };
        const cases = [_]struct { src: u64, dst: u64, count: u64, ev: u32 }{
            .{ .src = 0x20000, .dst = 0x30000, .count = 2500, .ev = kw.KW_EV_BREAKPOINT },
            .{ .src = 0x20ffa, .dst = 0x30ffe, .count = 1200, .ev = kw.KW_EV_BREAKPOINT },
            .{ .src = 0x22f80, .dst = 0x30000, .count = 64, .ev = kw.KW_EV_FAULT },
            .{ .src = 0x20000, .dst = 0x32f80, .count = 64, .ev = kw.KW_EV_FAULT },
        };
        for (cases) |c| {
            var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                m.code(0x10000, &code);
                for (0..3) |p| {
                    const sp = m.mapPage(0x20000 + p * 4096, PTE_R);
                    for (sp, 0..) |*b, idx| b.* = @truncate(idx *% 37 +% p *% 13 +% 1);
                    _ = m.mapPage(0x30000 + p * 4096, PTE_R | PTE_W);
                }
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RSI] = c.src;
                m.regs.gpr[state.RDI] = c.dst;
                m.regs.gpr[state.RCX] = c.count;
            }
            const a = ms[0].run(40000);
            const b = ms[1].runRef(40000);
            try expectEqMachines(&ms[0].used(), &ms[1].used(), a, b);
            try t.expectEqual(c.ev, a);
            try t.expectEqualSlices(u8, ms[1].mem, ms[0].mem);
        }
    }
    // 2. Backward copy across 3 pages (aligned and straddling)
    {
        const code = [_]u8{
            0x48, 0x83, 0xee, 0x04, // sub rsi, 4
            0x48, 0x83, 0xef, 0x04, // sub rdi, 4
            0x8b, 0x06, // mov eax, [rsi]
            0x89, 0x07, // mov [rdi], eax
            0x48, 0xff, 0xc9, // dec rcx
            0x75, 0xef, // jne -17
            0xcc,
        };
        for ([_]u64{ 0x22ff0, 0x22ffe }) |start| {
            var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                m.code(0x10000, &code);
                for (0..3) |p| {
                    const sp = m.mapPage(0x20000 + p * 4096, PTE_R);
                    for (sp, 0..) |*b, idx| b.* = @truncate(idx *% 19 +% p *% 7 +% 3);
                    _ = m.mapPage(0x30000 + p * 4096, PTE_R | PTE_W);
                }
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RSI] = start;
                m.regs.gpr[state.RDI] = start + 0x10000;
                m.regs.gpr[state.RCX] = 2200;
            }
            const a = ms[0].run(40000);
            const b = ms[1].runRef(40000);
            try expectEqMachines(&ms[0].used(), &ms[1].used(), a, b);
            try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
            try t.expectEqualSlices(u8, ms[1].mem, ms[0].mem);
        }
    }
    // 3. Indexed read+write sharing in 64-bit and 32-bit compat mode (plus RO fault)
    {
        const code64 = [_]u8{
            0x8b, 0x04, 0x8b, // mov eax, [rbx + rcx*4]
            0x83, 0xc0, 0x07, // add eax, 7
            0x89, 0x04, 0x8b, // mov [rbx + rcx*4], eax
            0x48, 0xff, 0xc1, // inc rcx
            0x48, 0x39, 0xd1, // cmp rcx, rdx
            0x72, 0xef, // jb -17
            0xcc,
        };
        const code32 = [_]u8{
            0x8b, 0x04, 0x8b, // mov eax, [ebx + ecx*4]
            0x83, 0xc0, 0x07, // add eax, 7
            0x89, 0x04, 0x8b, // mov [ebx + ecx*4], eax
            0x41, // inc ecx
            0x39, 0xd1, // cmp ecx, edx
            0x72, 0xf2, // jb -14
            0xcc,
        };
        for ([_]bool{ false, true }) |compat| for ([_]bool{ false, true }) |ro_last| {
            var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                m.code(0x10000, if (compat) &code32 else &code64);
                for (0..3) |p| {
                    const flags: u64 = if (ro_last and p == 2) PTE_R else (PTE_R | PTE_W);
                    const sp = m.mapPage(0x20000 + p * 4096, flags);
                    for (sp, 0..) |*b, idx| b.* = @truncate(idx +% p);
                }
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RBX] = 0x20000;
                m.regs.gpr[state.RCX] = 0;
                m.regs.gpr[state.RDX] = 2500;
            }
            const a = ms[0].run(40000);
            const b = ms[1].runRef(40000);
            try expectEqMachines(&ms[0].used(), &ms[1].used(), a, b);
            try t.expectEqual(@as(u32, if (ro_last) kw.KW_EV_FAULT else kw.KW_EV_BREAKPOINT), a);
            try t.expectEqualSlices(u8, ms[1].mem, ms[0].mem);
        };
    }
    // 4. Unrolled 4x merged offsets (aligned and straddling) + lazy CF across page crossings
    {
        const unroll = [_]u8{
            0x03, 0x06, // add eax, [rsi]
            0x03, 0x46, 0x04, // add eax, [rsi+4]
            0x03, 0x46, 0x08, // add eax, [rsi+8]
            0x03, 0x46, 0x0c, // add eax, [rsi+12]
            0x48, 0x8d, 0x76, 0x10, // lea rsi, [rsi+16]
            0x48, 0xff, 0xc9, // dec rcx
            0x75, 0xec, // jne -20
            0xcc,
        };
        const carry = [_]u8{
            0x13, 0x06, // adc eax, [rsi]
            0x48, 0x8d, 0x76, 0x04, // lea rsi, [rsi+4]
            0x48, 0xff, 0xc9, // dec rcx
            0x75, 0xf5, // jne -11
            0xcc,
        };
        for ([_]u64{ 0x20000, 0x20ff8 }) |start| {
            var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                m.code(0x10000, &unroll);
                for (0..3) |p| {
                    const sp = m.mapPage(0x20000 + p * 4096, PTE_R);
                    for (sp, 0..) |*b, idx| b.* = @truncate(idx *% 53 +% p *% 11);
                }
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RSI] = start;
                m.regs.gpr[state.RCX] = 500;
            }
            const a = ms[0].run(40000);
            const b = ms[1].runRef(40000);
            try expectEqMachines(&ms[0].used(), &ms[1].used(), a, b);
            try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        }
        {
            var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
            defer for (&ms) |*m| m.deinit();
            for (&ms) |*m| {
                m.code(0x10000, &carry);
                for (0..3) |p| {
                    const sp = m.mapPage(0x20000 + p * 4096, PTE_R);
                    for (sp, 0..) |*b, idx| b.* = @truncate(0x80 +% idx *% 29 +% p *% 17);
                }
                m.regs.rip = 0x10000;
                m.regs.gpr[state.RAX] = 0x7fff_fff0;
                m.regs.gpr[state.RSI] = 0x20000;
                m.regs.gpr[state.RCX] = 2500;
                m.regs.rflags = 0x203; // CF = 1
            }
            const a = ms[0].run(40000);
            const b = ms[1].runRef(40000);
            try expectEqMachines(&ms[0].used(), &ms[1].used(), a, b);
            try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        }
    }
    // 5. Strided store crossing from writable data page into code page (SMC safety)
    {
        const code = [_]u8{
            0x89, 0x07, // mov [rdi], eax
            0x48, 0x83, 0xc7, 0x04, // add rdi, 4
            0x48, 0xff, 0xc9, // dec rcx
            0x75, 0xf5, // jne -11
            0xcc,
        };
        var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            _ = m.mapPage(0x0f000, PTE_R | PTE_W);
            const cp = m.mapPage(0x10000, PTE_R | PTE_W | PTE_X);
            @memcpy(cp[0x800 .. 0x800 + code.len], &code);
            m.regs.rip = 0x10800;
            m.regs.gpr[state.RAX] = 0x9090_9090;
            m.regs.gpr[state.RDI] = 0x0ff80;
            m.regs.gpr[state.RCX] = 48;
        }
        const a = ms[0].run(10000);
        const b = ms[1].runRef(10000);
        try expectEqMachines(&ms[0].used(), &ms[1].used(), a, b);
        try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        try t.expectEqualSlices(u8, ms[1].mem, ms[0].mem);
    }
}

test "x64 jit: self-loop page windows keep strided loads, stores, faults and code-page stores exact" {
    // Scenarios:
    // 0: positive stride +24 (non-power-of-two) across writable page boundary
    // 1: negative stride -24 across writable page boundary
    // 2: positive stride running into an unmapped second page (#PF read)
    // 3: positive stride running into a read-only second page (#PF write)
    // 4: store into the loop's own code page (SMC must take effect)
    // 5: compat-mode 4 GiB wraparound across 0xffff_f000 -> 0x0
    for ([_]bool{ false, true }) |compat| for (0..6) |scenario| {
        if (scenario == 5 and !compat) continue;
        // loop: mov eax, [rbx+rcx*1]; add eax, [rsi]; mov [rbx+rcx*1], eax;
        // add/sub rcx, 24; add/sub rsi, 8; dec edi; jnz loop; int3
        const neg = scenario == 1;
        var code: [48]u8 = undefined;
        var n: usize = 0;
        const head = [_]u8{
            0x8b, 0x04, 0x0b, // mov eax, [rbx+rcx]
            0x03, 0x06, // add eax, [rsi]
            0x89, 0x04, 0x0b, // mov [rbx+rcx], eax
        };
        @memcpy(code[n..][0..head.len], &head);
        n += head.len;
        if (!compat) {
            code[n] = 0x48; // REX.W
            n += 1;
        }
        code[n..][0..3].* = .{ 0x83, if (neg) 0xe9 else 0xc1, 24 }; // add/sub rcx, 24
        n += 3;
        if (!compat) {
            code[n] = 0x48; // REX.W
            n += 1;
        }
        code[n..][0..3].* = .{ 0x83, if (neg) 0xee else 0xc6, 8 }; // add/sub rsi, 8
        n += 3;
        code[n..][0..3].* = .{ 0xff, 0xcf, 0x75 }; // dec edi; jnz loop
        n += 3;
        code[n] = @bitCast(@as(i8, @intCast(-@as(isize, @intCast(n + 1)))));
        code[n + 1] = 0xcc;
        n += 2;

        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, code[0..n]);
            const p0 = m.mapPage(0x20000, PTE_R | PTE_W);
            for (p0, 0..) |*x, i| x.* = @truncate(i *% 5 +% 1);
            switch (scenario) {
                0, 1 => {
                    const p1 = m.mapPage(0x21000, PTE_R | PTE_W);
                    for (p1, 0..) |*x, i| x.* = @truncate(i *% 9 +% 2);
                },
                2 => {}, // unmapped 0x21000
                3 => {
                    const p1 = m.mapPage(0x21000, PTE_R);
                    for (p1, 0..) |*x, i| x.* = @truncate(i *% 9 +% 2);
                },
                4 => _ = m.mapPage(0x10000, PTE_W), // writable code page
                5 => {
                    _ = m.mapPage(0xffff_f000, PTE_R | PTE_W);
                    _ = m.mapPage(0, PTE_R | PTE_W);
                },
                else => {},
            }
            const s0 = m.mapPage(0x30000, PTE_R);
            for (s0, 0..) |*x, i| x.* = @truncate(i *% 3 +% 7);
            const s1 = m.mapPage(0x31000, PTE_R);
            for (s1, 0..) |*x, i| x.* = @truncate(i *% 11 +% 4);
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RBX] = switch (scenario) {
                0, 2, 3 => 0x20e00,
                1 => 0x20f00,
                4 => 0x10100,
                5 => 0xffff_ff00,
                else => 0x20000,
            };
            m.regs.gpr[state.RCX] = if (neg) 0x300 else 0;
            m.regs.gpr[state.RSI] = if (neg) 0x31100 else 0x30f00;
            m.regs.gpr[state.RDI] = 48;
        }
        const a = ms[0].run(10000);
        const b = ms[1].runRef(10000);
        errdefer std.debug.print("iv loop compat={} scenario={} event={}\n", .{ compat, scenario, a });
        try expectEqMachines(&ms[0], &ms[1], a, b);
        if (a == kw.KW_EV_FAULT) try t.expectEqual(ms[1].cpu.ev.access, ms[0].cpu.ev.access);
        if (scenario == 2 or scenario == 3) try t.expectEqual(@as(u32, kw.KW_EV_FAULT), a) else try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), a);
        if (jc.enabled) {
            try t.expect(jitStats(&ms[0]).compiles != 0);
            try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
        }
    };
}

test "x64 jit: unaligned vector loads crossing page ends stay compiled through tlbCheckSplit" {
    // loop: vmovdqu ymm0, [rbx]; vpaddq ymm1, ymm1, ymm0; add rbx, 32; dec ecx; jnz loop; int3
    const code = [_]u8{
        0xc5, 0xfe, 0x6f, 0x03, // vmovdqu ymm0, [rbx]
        0xc5, 0xf5, 0xd4, 0xc8, // vpaddq ymm1, ymm1, ymm0
        0x48, 0x83, 0xc3, 0x20, // add rbx, 32
        0xff, 0xc9, // dec ecx
        0x75, 0xf0, // jnz loop
        0xcc,
    };
    for ([_]bool{ true, false }) |mapped_next| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, &code);
            const p0 = m.mapPage(0x20000, PTE_R);
            for (p0, 0..) |*x, i| x.* = @truncate(i *% 7 +% 3);
            if (mapped_next) {
                const p1 = m.mapPage(0x21000, PTE_R);
                for (p1, 0..) |*x, i| x.* = @truncate(i *% 13 +% 9);
            }
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RBX] = 0x20f15; // unaligned: straddles 0x21000
            m.regs.gpr[state.RCX] = 16;
        }
        const a = ms[0].run(4000);
        const b = ms[1].runRef(4000);
        try expectEqMachines(&ms[0], &ms[1], a, b);
        try t.expectEqual(if (mapped_next) @as(u32, kw.KW_EV_BREAKPOINT) else @as(u32, kw.KW_EV_FAULT), a);
        if (jc.enabled) try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    }
}

test "x64 jit: a translated prefix of a block keeps the flags live at its hand-back" {
    // add eax, ebx; mov edx, ecx; mov esi, ecx; adc ecx, 0; xor edi, edi; int3
    // Only CF is live from ADD to ADC, but a module that stops in between
    // hands back and needs the exact flags there.
    const code = [_]u8{ 0x01, 0xd8, 0x89, 0xca, 0x89, 0xce, 0x83, 0xd1, 0x00, 0x31, 0xff, 0xcc };
    if (!jc.enabled) return;
    var m = try Machine.init(t.allocator, false);
    defer m.deinit();
    m.code(0x10000, &code);
    m.regs.rip = 0x10000;
    try t.expectEqual(@as(u32, kw.KW_EV_BREAKPOINT), m.run(64));
    const b = for (m.cpu.blocks()) |*b| {
        if (b.n >= 5 and @import("branch.zig").stripKey(b.pc) == 0x10000) break b;
    } else return error.NoBlock;
    for (1..b.n + 1) |n| {
        var limit: usize = n;
        _ = try emit_mod.C.emitModule(m.cpu, b, null, &limit);
        try t.expectEqual(n, limit);
    }
}

test "x64 jit: a scalar FP op with a prechecked memory operand keeps the flags it hands back with" {
    // mov ecx, [rsi]; add eax, ebx; OPss/OPsd xmm0, [rsi + 8]; adc edx, 0 (or
    // xor edx, edx); xor edi, edi; int3
    // The operand shares the load's TLB check, but the operation still hands
    // back on its own (a denormal input), and raises #XM when it is unmasked.
    if (!jc.enabled) return;
    for ([_]bool{ false, true }) |compat| for ([_]u8{ 0xf3, 0xf2 }) |width| for ([_]u8{ 0x58, 0x59, 0x5c, 0x5e }) |fp| for ([_]bool{ false, true }) |dead| {
        const code = [_]u8{ 0x8b, 0x0e, 0x01, 0xd8, width, 0x0f, fp, 0x46, 0x08 } ++
            (if (dead) [_]u8{ 0x31, 0xd2, 0x90 } else [_]u8{ 0x83, 0xd2, 0x00 }) ++ [_]u8{ 0x31, 0xff, 0xcc };
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, &code);
            // 1 as an f32 and as an f64: the smallest denormal
            std.mem.writeInt(u64, m.mapPage(0x20000, PTE_R)[8..16], 1, .little);
        }
        // The second value unmasks the denormal exception.
        for ([_]u32{ 0x1f80, 0x1e80 }) |mxcsr| for ([_]u64{ 1, 0xffff_ffff }) |ebx| {
            for (&ms) |*m| {
                m.regs.rip = 0x10000;
                m.regs.rflags = 0x202;
                m.regs.mxcsr = mxcsr;
                m.regs.gpr[state.RAX] = 1;
                m.regs.gpr[state.RBX] = ebx;
                m.regs.gpr[state.RDX] = 5;
                m.regs.gpr[state.RSI] = 0x20000;
                m.regs.ymm[0][0] = if (width == 0xf3) 0x3f80_0000 else 0x3ff0_0000_0000_0000;
                m.cpu.icount = 0;
            }
            const a = ms[0].run(100);
            const b = ms[1].runRef(100);
            try expectEqMachines(&ms[0].used(), &ms[1].used(), a, b);
        };
        try t.expect(jitStats(&ms[0]).compiles != 0);
        try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    };
}

test "x64 jit: a page-window loop keeps only the carry between its accesses, exact at every exit" {
    // loop: mov eax, [rsi]; add [rdi], eax; mov eax, [rsi + 4]; adc [rdi + 4], eax;
    // adc edx, 0; lea esi/rsi, [rsi + 8]; lea edi/rdi, [rdi + 8]; dec ecx; jne loop; int3
    if (!jc.enabled) return;
    const head = [_]u8{ 0x8b, 0x06, 0x01, 0x07, 0x8b, 0x46, 0x04, 0x11, 0x47, 0x04, 0x83, 0xd2, 0x00 };
    const code32 = head ++ [_]u8{ 0x8d, 0x76, 0x08, 0x8d, 0x7f, 0x08, 0xff, 0xc9, 0x75, 0xe9, 0xcc };
    const code64 = head ++ [_]u8{ 0x48, 0x8d, 0x76, 0x08, 0x48, 0x8d, 0x7f, 0x08, 0xff, 0xc9, 0x75, 0xe7, 0xcc };
    // The destination: aligned to its page, a pair astride the page end, a
    // read-only second page, none.
    for ([_]bool{ false, true }) |compat| for (0..4) |scenario| for ([_]u64{ 40000, 997 }) |slice| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            m.code(0x10000, if (compat) &code32 else &code64);
            for (0..3) |p| {
                for (m.mapPage(0x20000 + p * 4096, PTE_R), 0..) |*x, i| x.* = @truncate((i *% 97) ^ (i >> 3) ^ p);
                if (p != 0 and scenario == 3) continue;
                for (m.mapPage(0x30000 + p * 4096, if (p != 0 and scenario == 2) PTE_R else PTE_R | PTE_W), 0..) |*x, i| x.* = @truncate((i *% 61) ^ (i >> 2));
            }
            m.regs.rip = 0x10000;
            m.regs.gpr[state.RSI] = 0x20000;
            m.regs.gpr[state.RDI] = if (scenario == 1) 0x30004 else 0x30000;
            m.regs.gpr[state.RCX] = 1200;
        }
        const last: u32 = if (scenario < 2) kw.KW_EV_BREAKPOINT else kw.KW_EV_FAULT;
        for (0..40) |_| {
            const a = ms[0].run(slice);
            const b = ms[1].runRef(slice);
            try expectEqMachines(&ms[0].used(), &ms[1].used(), a, b);
            if (a != kw.KW_EV_BUDGET) {
                try t.expectEqual(last, a);
                break;
            }
        } else return error.TestUnexpectedResult;
        const st = jitStats(&ms[0]);
        try t.expect(st.compiles != 0);
        try t.expectEqual(@as(u64, 0), st.fails);
        const b = for (ms[0].cpu.blocks()) |*b| {
            if (b.ninsn == 9 and emit_mod.branch.stripKey(b.pc) == 0x10000) break b;
        } else return error.NoBlock;
        var limit: usize = b.n;
        _ = try emit_mod.C.emitModule(ms[0].cpu, b, null, &limit);
        const e: *const emit_mod.C.Emit = @ptrCast(&ms[0].cpu.priv.emit);
        try t.expect(e.x.mem.n_iv != 0);
        // the ADD and the first ADC, across the load between them
        try t.expect(e.x.alu.cf_only_ops.isSet(1) and e.x.alu.cf_only_ops.isSet(2) and e.x.alu.cf_only_ops.isSet(3));
        // the second ADC: DEC keeps its carry for the branch
        try t.expect(!e.x.alu.cf_only_ops.isSet(4) and !e.x.alu.dead_ops.isSet(4));
    };
}

test "x64 jit: a carry kept alone reaches every kind of consumer and exit" {
    // producer; op that keeps CF or all flags; checked load; consumer; end
    // The load is the second of a pair, so nothing can leave between the
    // producer and a consumer that needs only CF. The others (and the ends)
    // need every flag the producer left, or the consumer's own.
    if (!jc.enabled) return;
    const Case = struct { b: []const u8, compat: ?bool = null };
    const producers = [_]Case{
        .{ .b = &.{ 0x01, 0xd8 } }, // add eax, ebx
        .{ .b = &.{ 0x28, 0xdc } }, // sub ah, bl
        .{ .b = &.{ 0x39, 0xd8 } }, // cmp eax, ebx
        .{ .b = &.{ 0x66, 0x11, 0xd8 } }, // adc ax, bx
        .{ .b = &.{ 0x19, 0xd8 } }, // sbb eax, ebx
        .{ .b = &.{ 0xf7, 0xd8 } }, // neg eax
        .{ .b = &.{ 0x21, 0xd8 } }, // and eax, ebx
        .{ .b = &.{ 0xc1, 0xe0, 0x03 } }, // shl eax, 3
        .{ .b = &.{ 0x03, 0x46, 0x04 } }, // add eax, [rsi + 4]
        .{ .b = &.{ 0x48, 0x01, 0xd8 }, .compat = false }, // add rax, rbx
    };
    const between = [_]Case{
        .{ .b = &.{0x90} }, // nop
        .{ .b = &.{ 0xff, 0xc0 } }, // inc eax
        .{ .b = &.{ 0xfe, 0xcc } }, // dec ah
        .{ .b = &.{ 0xc4, 0xe2, 0x43, 0xf6, 0xd8 } }, // mulx ebx, edi, eax
        .{ .b = &.{ 0xd3, 0xe0 } }, // shl eax, cl (cl 0: every flag stays)
        .{ .b = &.{ 0x0f, 0xbc, 0xd8 } }, // bsf ebx, eax (only ZF)
    };
    const consumers = [_]Case{
        .{ .b = &.{ 0x11, 0xd2 } }, // adc edx, edx
        .{ .b = &.{ 0x1a, 0xf2 } }, // sbb dh, dl
        .{ .b = &.{ 0x13, 0x56, 0x08 } }, // adc edx, [rsi + 8]
        .{ .b = &.{ 0x0f, 0x92, 0xc2 } }, // setb dl
        .{ .b = &.{ 0x0f, 0x43, 0xd3 } }, // cmovae edx, ebx
        .{ .b = &.{ 0x0f, 0x96, 0xc2 } }, // setbe dl
        .{ .b = &.{ 0x0f, 0x9a, 0xc2 } }, // setp dl
        .{ .b = &.{ 0xd1, 0xd2 } }, // rcl edx, 1
        .{ .b = &.{ 0xd3, 0xda } }, // rcr edx, cl (cl 0: every flag stays)
        .{ .b = &.{ 0xf5, 0x11, 0xd2 } }, // cmc; adc edx, edx
        .{ .b = &.{ 0x9f, 0x88, 0xe2 } }, // lahf; mov dl, ah
        .{ .b = &.{ 0x9c, 0x5a } }, // pushf; pop rdx
        .{ .b = &.{ 0x72, 0x01, 0x42 }, .compat = true }, // jb +1; inc edx
        .{ .b = &.{0x27}, .compat = true }, // daa
        .{ .b = &.{0x37}, .compat = true }, // aaa
    };
    const ends = [_][]const u8{
        &.{0xcc}, // the consumer's flags
        &.{ 0x31, 0xff, 0xcc }, // xor edi, edi
        &.{ 0x8b, 0x7d, 0x00, 0xcc }, // mov edi, [rbp]: a fault
        &.{ 0xf3, 0x0f, 0x58, 0x46, 0x0c, 0x31, 0xff, 0xcc }, // addss xmm0, [rsi + 12]; xor edi, edi
    };
    for ([_]bool{ false, true }) |compat| {
        var ms: [2]Machine = .{ try Machine.init(t.allocator, compat), try Machine.init(t.allocator, compat) };
        defer for (&ms) |*m| m.deinit();
        for (&ms) |*m| {
            const d = m.mapPage(0x20000, PTE_R);
            for ([_]u32{ 1, 0xffff_fffe, 0x7fff_ffff, 1 }, 0..) |v, i| std.mem.writeInt(u32, d[i * 4 ..][0..4], v, .little);
            m.setupStack(0x31000);
        }
        var at: u64 = 0x10000;
        for (producers) |p| for (between) |b| for (consumers) |c| for (ends) |end| {
            if ((p.compat orelse compat) != compat or (c.compat orelse compat) != compat) continue;
            var code: [40]u8 = undefined;
            var n: usize = 0;
            // mov ecx, [rsi] heads the TLB check; and ecx, 1
            for ([_][]const u8{ &.{ 0x8b, 0x0e, 0x83, 0xe1, 0x01, 0xff, 0xc9 }, p.b, b.b, &.{ 0x8b, 0x7e, 0x04 }, c.b, end }) |s| {
                @memcpy(code[n..][0..s.len], s);
                n += s.len;
            }
            if ((at & 0xfff) + n > 4096) at = (at | 0xfff) + 1;
            for (&ms) |*m| m.code(at, code[0..n]);
            for ([_][2]u64{ .{ 0xffff_fff5, 0x1b }, .{ 0x7fff_7f7f, 0x8000_80ff }, .{ 0, 0 } }) |v| for ([_]u64{ 0x202, 0xad7 }) |fl| {
                for (&ms) |*m| {
                    m.regs.rip = at;
                    m.regs.rflags = fl;
                    m.regs.mxcsr = 0x1f80;
                    m.regs.gpr = @splat(0x5a);
                    m.regs.gpr[state.RAX] = v[0];
                    m.regs.gpr[state.RBX] = v[1];
                    m.regs.gpr[state.RSI] = 0x20000;
                    m.regs.gpr[state.RBP] = 0x40000;
                    m.regs.gpr[state.RSP] = 0x30f00;
                    m.regs.ymm[0][0] = 0x3f80_0000;
                    m.cpu.icount = 0;
                }
                const x = ms[0].run(100);
                const y = ms[1].runRef(100);
                errdefer std.debug.print("compat={} code={x}\n", .{ compat, code[0..n] });
                try expectEqMachines(&ms[0].used(), &ms[1].used(), x, y);
            };
            at += n;
            if (at > 0x1c000) at = 0x10000;
        };
        try t.expect(jitStats(&ms[0]).compiles != 0);
        try t.expectEqual(@as(u64, 0), jitStats(&ms[0]).fails);
    }
}

test "x64 jit: a self-loop reading constant pages 2^63 apart compiles" {
    // loop: mov rax, 0x7ffffffffffff000; mov ecx, [rax]; mov ecx, [-4096];
    // dec edi; jnz loop; int3
    // The two constant pages are further apart than an i64 holds.
    const code = [_]u8{
        0x48, 0xb8, 0x00, 0xf0, 0xff, 0xff, 0xff, 0xff, 0xff, 0x7f,
        0x8b, 0x08,
        0x8b, 0x0c, 0x25, 0x00, 0xf0, 0xff, 0xff,
        0xff, 0xcf,
        0x75, 0xe9,
        0xcc,
    };
    if (!jc.enabled) return;
    var ms: [2]Machine = .{ try Machine.init(t.allocator, false), try Machine.init(t.allocator, false) };
    defer for (&ms) |*m| m.deinit();
    for (&ms) |*m| {
        m.code(0x10000, &code);
        m.regs.rip = 0x10000;
        m.regs.gpr[state.RDI] = 4;
    }
    const ev = ms[0].run(64);
    try expectEqMachines(&ms[0], &ms[1], ev, ms[1].runRef(64));
    const b = for (ms[0].cpu.blocks()) |*b| {
        if (@import("branch.zig").stripKey(b.pc) == 0x10000) break b;
    } else return error.NoBlock;
    var limit: usize = b.n;
    _ = try emit_mod.C.emitModule(ms[0].cpu, b, null, &limit);
}
