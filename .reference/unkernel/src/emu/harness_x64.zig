// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
const std = @import("std");
const builtin = @import("builtin");
const kw = @import("kw_h");

pub const Host = struct {
    write: *const fn (fd: i32, bytes: []const u8) void,
    now_ns: *const fn () u64,
    entropy: ?*const fn ([]u8) bool = null,
};

pub const Options = struct {
    slice: u64 = 2_000_000,
    stats: bool = false,
    verbose: bool = false,
    ref: bool = false,
    fake_time: bool = false,
};

extern fn kw_x64_debug_run_ref(cpu: *kw.struct_kw_cpu, regs: *kw.struct_kw_x64_regs) u32;
const kw_options = @import("kwemu_options");
extern fn kw_debug_stats(cpu: *kw.struct_kw_cpu, out: *[11 + 192 + 2 + 192 + 40 + 64 + 3 * 256]u64) void;

pub const max_args = 1024;
const page: u64 = 4096;
const pa_base: u64 = 0x8000_0000;

const pte_v: u64 = 1 << 0;
const pte_r: u64 = 1 << 1;
const pte_w: u64 = 1 << 2;
const pte_x: u64 = 1 << 3;
const pte_u: u64 = 1 << 4;
const pte_a: u64 = 1 << 6;
const pte_d: u64 = 1 << 7;
const pte_resv: u64 = 1 << 8;
const prot_bits = pte_r | pte_w | pte_x;

const stack_top_64: u64 = 0x3f_ffff_0000;
const mmap_base_64: u64 = 0x3f_0000_0000;
const stack_top_32: u64 = 0xf000_0000;
const mmap_base_32: u64 = 0xe000_0000;
const stack_size: u64 = 8 << 20;

const ENOENT = 2;
const EBADF = 9;
const ENOMEM = 12;
const EFAULT = 14;
const EINVAL = 22;
const ENOTTY = 25;
const ESPIPE = 29;
const ENOSYS = 38;

const RAX = 0;
const RCX = 1;
const RDX = 2;
const RBX = 3;
const RSP = 4;
const RBP = 5;
const RSI = 6;
const RDI = 7;
const R8 = 8;
const R9 = 9;
const R10 = 10;

pub const Stats = struct {
    syscalls: u64 = 0,
    demand_faults: u64 = 0,
    ad_faults: u64 = 0,
    spurious_faults: u64 = 0,
    slices: u64 = 0,
};

pub const Machine = struct {
    host: Host,
    opt: Options,
    mem: []align(4096) u8,
    next_frame: u64 = 0,
    root: u64 = 0,
    cpu: *kw.struct_kw_cpu,
    regs: kw.struct_kw_x64_regs = std.mem.zeroes(kw.struct_kw_x64_regs),
    brk_start: u64 = 0,
    brk: u64 = 0,
    mmap_top: u64 = mmap_base_64,
    is_32: bool = false,
    exit_code: ?u8 = null,
    rng: u64 = 0x9e37_79b9_7f4a_7c15,
    stats: Stats = .{},

    pub fn init(host: Host, opt: Options, mem: []align(4096) u8, cpu_block: *align(8) [kw.KW_CPU_SIZE]u8) Machine {
        var m: Machine = .{ .host = host, .opt = opt, .mem = mem, .cpu = @ptrCast(cpu_block) };
        kw.kw_cpu_init(m.cpu, kw.KW_CPU_SIZE);
        m.cpu.phys_base = @intFromPtr(mem.ptr) -% pa_base;
        m.root = m.allocFrame();
        kw.kw_set_pgd(m.cpu, m.root);
        return m;
    }

    fn print(m: *Machine, comptime fmt: []const u8, args: anytype) void {
        var buf: [512]u8 = undefined;
        m.host.write(2, std.fmt.bufPrint(&buf, fmt, args) catch return);
    }

    fn allocFrame(m: *Machine) u64 {
        if (m.next_frame + page > m.mem.len) {
            m.print("harness: out of physical memory\n", .{});
            @panic("oom");
        }
        const pa = pa_base + m.next_frame;
        m.next_frame += page;
        return pa;
    }

    fn hostPtr(m: *Machine, pa: u64) [*]u8 {
        return m.mem.ptr + @as(usize, @intCast(pa - pa_base));
    }

    fn table(m: *Machine, pa: u64) *[512]u64 {
        return @ptrCast(@alignCast(m.hostPtr(pa)));
    }

    fn slot(m: *Machine, va: u64, create: bool) ?*u64 {
        var t = m.root;
        var level: u6 = 3;
        while (level > 0) : (level -= 1) {
            const e = &m.table(t)[@intCast((va >> (12 + 9 * level)) & 511)];
            if (e.* & pte_v == 0) {
                if (!create) return null;
                e.* = ((m.allocFrame() >> 12) << 10) | pte_v;
            }
            t = (e.* >> 10) << 12;
        }
        return &m.table(t)[@intCast((va >> 12) & 511)];
    }

    fn protPte(prot: u64) u64 {
        var p: u64 = 0;
        if (prot & 1 != 0) p |= pte_r;
        if (prot & 2 != 0) p |= pte_w | pte_r;
        if (prot & 4 != 0) p |= pte_x;
        return p;
    }

    fn reserve(m: *Machine, start: u64, end: u64, prot: u64) void {
        var va = start;
        while (va < end) : (va += page) {
            const s = m.slot(va, true).?;
            if (s.* & pte_v != 0) {
                s.* = (s.* & ~prot_bits) | protPte(prot);
            } else s.* = pte_resv | protPte(prot);
        }
        kw.kw_flush_tlb_range(m.cpu, start, end);
    }

    fn unmap(m: *Machine, start: u64, end: u64) void {
        var va = start;
        while (va < end) : (va += page) {
            if (m.slot(va, false)) |s| s.* = 0;
        }
        kw.kw_flush_tlb_range(m.cpu, start, end);
    }

    fn protect(m: *Machine, start: u64, end: u64, prot: u64) void {
        var va = start;
        while (va < end) : (va += page) {
            const s = m.slot(va, false) orelse continue;
            if (s.* & (pte_v | pte_resv) != 0) s.* = (s.* & ~prot_bits) | protPte(prot);
        }
        kw.kw_flush_tlb_range(m.cpu, start, end);
    }

    fn populate(m: *Machine, s: *u64) void {
        const frame = m.allocFrame();
        s.* = ((frame >> 12) << 10) | (s.* & prot_bits) | pte_v | pte_u;
        m.stats.demand_faults += 1;
    }

    fn userPage(m: *Machine, va: u64) ?[]u8 {
        const s = m.slot(va, false) orelse return null;
        if (s.* & pte_v == 0) {
            if (s.* & pte_resv == 0) return null;
            m.populate(s);
        }
        const off: usize = @intCast(va & (page - 1));
        return m.hostPtr(((s.* >> 10) & ((1 << 44) - 1)) << 12)[off..page];
    }

    fn copyOut(m: *Machine, va: u64, bytes: []const u8) bool {
        var done: usize = 0;
        while (done < bytes.len) {
            const p = m.userPage(va + done) orelse return false;
            const n = @min(p.len, bytes.len - done);
            @memcpy(p[0..n], bytes[done..][0..n]);
            done += n;
        }
        return true;
    }

    fn copyIn(m: *Machine, va: u64, out: []u8) bool {
        var done: usize = 0;
        while (done < out.len) {
            const p = m.userPage(va + done) orelse return false;
            const n = @min(p.len, out.len - done);
            @memcpy(out[done..][0..n], p[0..n]);
            done += n;
        }
        return true;
    }

    fn put32(m: *Machine, va: u64, v: u32) void {
        var b: [4]u8 = undefined;
        std.mem.writeInt(u32, &b, v, .little);
        _ = m.copyOut(va, &b);
    }

    fn get32(m: *Machine, va: u64) ?u32 {
        var b: [4]u8 = undefined;
        if (!m.copyIn(va, &b)) return null;
        return std.mem.readInt(u32, &b, .little);
    }

    fn put64(m: *Machine, va: u64, v: u64) void {
        var b: [8]u8 = undefined;
        std.mem.writeInt(u64, &b, v, .little);
        _ = m.copyOut(va, &b);
    }

    fn get64(m: *Machine, va: u64) ?u64 {
        var b: [8]u8 = undefined;
        if (!m.copyIn(va, &b)) return null;
        return std.mem.readInt(u64, &b, .little);
    }

    pub fn load(m: *Machine, image: []const u8, argv: []const []const u8, envp: []const []const u8) !void {
        const rd = struct {
            fn f(comptime T: type, b: []const u8, off: u64) T {
                return std.mem.readInt(T, b[@intCast(off)..][0..@sizeOf(T)], .little);
            }
        }.f;
        if (image.len < 52 or !std.mem.eql(u8, image[0..4], "\x7fELF") or image[5] != 1) return error.BadElf;

        m.regs.rflags = 0x202;
        m.regs.mxcsr = 0x1f80;
        m.regs.xcr0 = 0x7;
        m.regs.fpu_cw = 0x037f;
        m.regs.fpu_tw = 0xffff;

        const ei_class = image[4];
        const machine = rd(u16, image, 18);
        if (ei_class == 2) {
            if (image.len < 64 or machine != 62) return error.NotX86_64;
            m.is_32 = false;
            m.regs.is_compat = 0;
            m.regs.cs = 0x33;
            m.regs.ss = 0x2b;
            m.mmap_top = mmap_base_64;
            try m.loadElf64(image, argv, envp);
            _ = kw.kw_x64_load_segment(&m.regs, 1, 0x33);
            _ = kw.kw_x64_load_segment(&m.regs, 2, 0x2b);
        } else if (ei_class == 1) {
            if (machine != 3) return error.NotI386;
            m.is_32 = true;
            m.regs.is_compat = 1;
            m.regs.cs = 0x23;
            m.regs.ss = 0x2b;
            m.regs.ds = 0x2b;
            m.regs.es = 0x2b;
            m.mmap_top = mmap_base_32;
            try m.loadElf32(image, argv, envp);
            _ = kw.kw_x64_load_segment(&m.regs, 1, 0x23);
            _ = kw.kw_x64_load_segment(&m.regs, 2, 0x2b);
            _ = kw.kw_x64_load_segment(&m.regs, 0, 0x2b);
            _ = kw.kw_x64_load_segment(&m.regs, 3, 0x2b);
        } else {
            return error.BadElf;
        }
    }

    fn loadElf64(m: *Machine, image: []const u8, argv: []const []const u8, envp: []const []const u8) !void {
        const rd = struct {
            fn f(comptime T: type, b: []const u8, off: u64) T {
                return std.mem.readInt(T, b[@intCast(off)..][0..@sizeOf(T)], .little);
            }
        }.f;
        const etype = rd(u16, image, 16);
        const entry0 = rd(u64, image, 24);
        const phoff = rd(u64, image, 32);
        const phentsize = rd(u16, image, 54);
        const phnum = rd(u16, image, 56);
        const bias: u64 = if (etype == 3) 0x1000_0000 else 0;

        var phdr_va: u64 = 0;
        var max_end: u64 = 0;
        for (0..phnum) |i| {
            const ph = phoff + i * phentsize;
            const ptype = rd(u32, image, ph);
            const pflags = rd(u32, image, ph + 4);
            const off = rd(u64, image, ph + 8);
            const vaddr = rd(u64, image, ph + 16) + bias;
            const filesz = rd(u64, image, ph + 32);
            const memsz = rd(u64, image, ph + 40);
            if (ptype == 3) return error.DynamicElf;
            if (ptype == 6) phdr_va = vaddr;
            if (ptype != 1 or memsz == 0) continue;
            if (phdr_va == 0 and off <= phoff and phoff < off + filesz) phdr_va = vaddr + (phoff - off);
            const start = vaddr & ~(page - 1);
            const end = (vaddr + memsz + page - 1) & ~(page - 1);
            var prot: u64 = 0;
            if (pflags & 4 != 0) prot |= 1;
            if (pflags & 2 != 0) prot |= 2;
            if (pflags & 1 != 0) prot |= 4;
            var va = start;
            while (va < end) : (va += page) {
                const s = m.slot(va, true).?;
                s.* |= protPte(prot);
                if (s.* & pte_v == 0) s.* |= pte_resv;
            }
            if (!m.copyOut(vaddr, image[@intCast(off)..][0..@intCast(filesz)])) return error.BadElf;
            max_end = @max(max_end, end);
        }
        m.brk_start = max_end;
        m.brk = max_end;

        m.reserve(stack_top_64 - stack_size, stack_top_64, 3);
        var sp = stack_top_64 - 256;
        if (argv.len + envp.len > max_args) return error.TooManyArgs;
        var ptrs: [max_args]u64 = undefined;
        var n: usize = 0;
        for (argv) |a| {
            sp -= a.len + 1;
            _ = m.copyOut(sp, a);
            _ = m.copyOut(sp + a.len, &.{0});
            ptrs[n] = sp;
            n += 1;
        }
        for (envp) |e| {
            sp -= e.len + 1;
            _ = m.copyOut(sp, e);
            _ = m.copyOut(sp + e.len, &.{0});
            ptrs[n] = sp;
            n += 1;
        }
        sp -= 16;
        const random_va = sp;
        var rnd: [16]u8 = undefined;
        for (&rnd) |*b| b.* = @truncate(m.random());
        _ = m.copyOut(random_va, &rnd);
        const hwcap: u64 = 0x178bfbff;
        const auxv = [_][2]u64{
            .{ 3, phdr_va }, .{ 4, phentsize }, .{ 5, phnum },         .{ 6, page },
            .{ 7, 0 },       .{ 8, 0 },         .{ 9, entry0 + bias }, .{ 11, 0 },
            .{ 12, 0 },      .{ 13, 0 },        .{ 14, 0 },            .{ 16, hwcap },
            .{ 17, 100 },    .{ 23, 0 },        .{ 25, random_va },    .{ 31, if (argv.len > 0) ptrs[0] else 0 },
            .{ 0, 0 },
        };
        const words = 1 + argv.len + 1 + envp.len + 1 + auxv.len * 2;
        sp = (sp - words * 8) & ~@as(u64, 15);
        var w = sp;
        m.put64(w, argv.len);
        w += 8;
        for (0..argv.len) |i| {
            m.put64(w, ptrs[i]);
            w += 8;
        }
        m.put64(w, 0);
        w += 8;
        for (0..envp.len) |i| {
            m.put64(w, ptrs[argv.len + i]);
            w += 8;
        }
        m.put64(w, 0);
        w += 8;
        for (auxv) |av| {
            m.put64(w, av[0]);
            m.put64(w + 8, av[1]);
            w += 16;
        }
        m.regs.rip = entry0 + bias;
        m.regs.gpr[RSP] = sp;
    }

    fn loadElf32(m: *Machine, image: []const u8, argv: []const []const u8, envp: []const []const u8) !void {
        const rd = struct {
            fn f(comptime T: type, b: []const u8, off: u64) T {
                return std.mem.readInt(T, b[@intCast(off)..][0..@sizeOf(T)], .little);
            }
        }.f;
        const etype = rd(u16, image, 16);
        const entry0 = rd(u32, image, 24);
        const phoff = rd(u32, image, 28);
        const phentsize = rd(u16, image, 42);
        const phnum = rd(u16, image, 44);
        const bias: u64 = if (etype == 3) 0x0800_0000 else 0;

        var phdr_va: u64 = 0;
        var max_end: u64 = 0;
        for (0..phnum) |i| {
            const ph = phoff + i * phentsize;
            const ptype = rd(u32, image, ph);
            const off = rd(u32, image, ph + 4);
            const vaddr = @as(u64, rd(u32, image, ph + 8)) + bias;
            const filesz = rd(u32, image, ph + 16);
            const memsz = rd(u32, image, ph + 20);
            const pflags = rd(u32, image, ph + 24);
            if (ptype == 3) return error.DynamicElf;
            if (ptype == 6) phdr_va = vaddr;
            if (ptype != 1 or memsz == 0) continue;
            if (phdr_va == 0 and off <= phoff and phoff < off + filesz) phdr_va = vaddr + (phoff - off);
            const start = vaddr & ~(page - 1);
            const end = (vaddr + memsz + page - 1) & ~(page - 1);
            var prot: u64 = 0;
            if (pflags & 4 != 0) prot |= 1;
            if (pflags & 2 != 0) prot |= 2;
            if (pflags & 1 != 0) prot |= 4;
            var va = start;
            while (va < end) : (va += page) {
                const s = m.slot(va, true).?;
                s.* |= protPte(prot);
                if (s.* & pte_v == 0) s.* |= pte_resv;
            }
            if (!m.copyOut(vaddr, image[@intCast(off)..][0..@intCast(filesz)])) return error.BadElf;
            max_end = @max(max_end, end);
        }
        m.brk_start = max_end;
        m.brk = max_end;

        m.reserve(stack_top_32 - stack_size, stack_top_32, 3);
        var sp = stack_top_32 - 256;
        if (argv.len + envp.len > max_args) return error.TooManyArgs;
        var ptrs: [max_args]u32 = undefined;
        var n: usize = 0;
        for (argv) |a| {
            sp -= a.len + 1;
            _ = m.copyOut(sp, a);
            _ = m.copyOut(sp + a.len, &.{0});
            ptrs[n] = @truncate(sp);
            n += 1;
        }
        for (envp) |e| {
            sp -= e.len + 1;
            _ = m.copyOut(sp, e);
            _ = m.copyOut(sp + e.len, &.{0});
            ptrs[n] = @truncate(sp);
            n += 1;
        }
        sp -= 16;
        const random_va: u32 = @truncate(sp);
        var rnd: [16]u8 = undefined;
        for (&rnd) |*b| b.* = @truncate(m.random());
        _ = m.copyOut(random_va, &rnd);
        const auxv = [_][2]u32{
            .{ 3, @truncate(phdr_va) }, .{ 4, phentsize }, .{ 5, phnum },                    .{ 6, @truncate(page) },
            .{ 7, 0 },                  .{ 8, 0 },         .{ 9, @truncate(entry0 + bias) }, .{ 11, 0 },
            .{ 12, 0 },                 .{ 13, 0 },        .{ 14, 0 },                       .{ 16, 0x178bfbff },
            .{ 17, 100 },               .{ 23, 0 },        .{ 25, random_va },               .{ 31, if (argv.len > 0) ptrs[0] else 0 },
            .{ 0, 0 },
        };
        const words = 1 + argv.len + 1 + envp.len + 1 + auxv.len * 2;
        sp = (sp - words * 4) & ~@as(u64, 15);
        var w = sp;
        m.put32(w, @truncate(argv.len));
        w += 4;
        for (0..argv.len) |i| {
            m.put32(w, ptrs[i]);
            w += 4;
        }
        m.put32(w, 0);
        w += 4;
        for (0..envp.len) |i| {
            m.put32(w, ptrs[argv.len + i]);
            w += 4;
        }
        m.put32(w, 0);
        w += 4;
        for (auxv) |av| {
            m.put32(w, av[0]);
            m.put32(w + 4, av[1]);
            w += 8;
        }
        m.regs.rip = (entry0 + bias) & 0xffff_ffff;
        m.regs.gpr[RSP] = sp & 0xffff_ffff;
    }

    fn pc(m: *const Machine) u64 {
        return m.regs.rip;
    }

    fn random(m: *Machine) u64 {
        m.rng ^= m.rng << 13;
        m.rng ^= m.rng >> 7;
        m.rng ^= m.rng << 17;
        return m.rng;
    }

    fn step(m: *Machine, budget: u64) u32 {
        m.cpu.budget = budget;
        return if (m.opt.ref) kw_x64_debug_run_ref(m.cpu, &m.regs) else kw.kw_x64_run(m.cpu, &m.regs);
    }

    fn service(m: *Machine, kind: u32) void {
        const ev = m.cpu.ev;
        switch (kind) {
            kw.KW_EV_BUDGET => m.stats.slices += 1,
            kw.KW_EV_INTERRUPT => {},
            kw.KW_EV_SYSCALL => {
                if (ev.insn != kw.KW_SYSCALL_64) m.syscall32(ev.insn) else m.syscall64();
            },
            kw.KW_EV_FAULT => m.fault(ev.addr, ev.access),
            kw.KW_EV_ILLEGAL => m.die(4, "illegal instruction 0x{x} at rip=0x{x}", .{ ev.insn, m.pc() }),
            kw.KW_EV_BREAKPOINT => m.die(5, "breakpoint at rip=0x{x}", .{m.pc()}),
            kw.KW_EV_MISALIGNED => m.die(7, "misaligned access at 0x{x} rip=0x{x}", .{ ev.addr, m.pc() }),
            kw.KW_EV_FPE => m.die(8, "arithmetic exception ({d}) at rip=0x{x}", .{ ev.insn, m.pc() }),
            kw.KW_EV_GPF => m.die(11, "general protection fault at rip=0x{x}", .{m.pc()}),
            kw.KW_EV_ENTROPY => {
                var bytes: [8]u8 = @splat(0);
                const success = if (m.host.entropy) |fill| fill(&bytes) else false;
                kw.kw_x64_complete_entropy(m.cpu, &m.regs, std.mem.readInt(u64, &bytes, .little), @intFromBool(success));
            },
            else => m.die(6, "unknown event {d}", .{kind}),
        }
    }

    fn now(m: *Machine) u64 {
        return if (m.opt.fake_time) m.cpu.icount * 10 else m.host.now_ns();
    }

    pub fn run(m: *Machine) u8 {
        const t0 = m.host.now_ns();
        while (m.exit_code == null) m.service(m.step(m.opt.slice));
        const dt = @max(m.host.now_ns() - t0, 1);
        if (m.opt.stats and kw_options.stats) m.printKwStats();
        if (m.opt.stats) {
            const n = m.cpu.icount;
            const mips = @as(f64, @floatFromInt(n)) / @as(f64, @floatFromInt(dt)) * 1000.0;
            m.print("[kwemu] instret={d} time={d}ms MIPS={d:.1} syscalls={d} demand_faults={d} ad_faults={d} spurious={d} frames={d}\n", .{
                n,                     dt / 1_000_000,    mips,                    m.stats.syscalls,
                m.stats.demand_faults, m.stats.ad_faults, m.stats.spurious_faults, m.next_frame / page,
            });
        }
        return m.exit_code.?;
    }

    fn printKwStats(m: *Machine) void {
        var st: [11 + 192 + 2 + 192 + 40 + 64 + 3 * 256]u64 = undefined;
        kw_debug_stats(m.cpu, &st);
        m.print("[kwemu-stats] lookups_slow={d} revalidated={d} decoded={d} resets={d} blocks={d} block_insns={d} single_steps={d} walks r/w/x={d}/{d}/{d} generic={d}\n", .{
            st[0], st[1], st[2], st[3], st[4], st[5], st[6], st[7], st[8], st[9], st[10],
        });
        m.print("[kwemu-ops]", .{});
        for (st[11..][0..192], 0..) |v, i| {
            if (v != 0) m.print(" {d}:{d}", .{ i, v });
        }
        const ji = 11 + 192;
        m.print("\n[kwemu-jit] insns={d} handbacks={d}\n", .{ st[ji], st[ji + 1] });
        m.print("[kwemu-generic]", .{});
        const words = st[ji + 2 + 192 + 40 + 64 ..][0 .. 3 * 256];
        for (0..256) |i| {
            if ((words[3 * i] >> 32 == 2 or words[3 * i] == 0) and (words[3 * i + 1] != 0 or words[3 * i + 2] != 0))
                m.print(" {x}:{d}/{d}", .{ words[3 * i] & 0xffff_ffff, words[3 * i + 1], words[3 * i + 2] });
        }
        m.print("\n[kwemu-fp]", .{});
        for (0..256) |i| {
            if (words[3 * i] >> 32 == 3)
                m.print(" {x}:{d}", .{ words[3 * i] & 0xffff_ffff, words[3 * i + 1] });
        }
        m.print("\n[kwemu-cross]", .{});
        for (0..256) |i| {
            const tag = words[3 * i] >> 48;
            if (tag == 4 or tag == 5)
                m.print(" {s}@{x}:{d}", .{ if (tag == 5) "i386" else "x64", words[3 * i] & 0xffff_ffff_ffff, words[3 * i + 1] });
        }
        m.print("\n", .{});
    }

    fn die(m: *Machine, sig: u8, comptime fmt: []const u8, args: anytype) void {
        m.print("[harness] " ++ fmt ++ "\n", args);
        m.exit_code = 128 + sig;
    }

    fn fault(m: *Machine, va: u64, access: u32) void {
        const pg = va & ~(page - 1);
        const s = m.slot(va, false) orelse return m.die(11, "segfault at 0x{x} (no table) rip=0x{x}", .{ va, m.pc() });
        const pte = s.*;
        if (pte & pte_v == 0) {
            if (pte & pte_resv == 0) return m.die(11, "segfault at 0x{x} rip=0x{x}", .{ va, m.pc() });
            m.populate(s);
            return;
        }
        const need: u64 = switch (access) {
            kw.KW_ACCESS_READ => pte_r,
            kw.KW_ACCESS_WRITE => pte_w,
            else => pte_x,
        };
        if (pte & need == 0 or pte & pte_u == 0)
            return m.die(11, "protection fault ({d}) at 0x{x} rip=0x{x}", .{ access, va, m.pc() });
        const new = pte | pte_a | (if (access == kw.KW_ACCESS_WRITE) pte_d else 0);
        if (new == pte) {
            m.stats.spurious_faults += 1;
            if (m.stats.spurious_faults > 1000) return m.die(11, "fault loop at 0x{x}", .{va});
        } else m.stats.ad_faults += 1;
        s.* = new;
        kw.kw_flush_tlb_range(m.cpu, pg, pg + page);
    }

    fn neg(e: u64) u64 {
        return 0 -% e;
    }

    fn syscall64(m: *Machine) void {
        m.stats.syscalls += 1;
        const nr = m.regs.gpr[RAX];
        const a = [6]u64{ m.regs.gpr[RDI], m.regs.gpr[RSI], m.regs.gpr[RDX], m.regs.gpr[R10], m.regs.gpr[R8], m.regs.gpr[R9] };
        const ret: u64 = switch (nr) {
            0 => 0,
            1 => m.sysWrite(a[0], a[1], a[2]),
            2, 257, 21, 269, 267 => neg(ENOENT),
            3 => 0,
            5, 262, 332 => neg(ENOSYS),
            8 => neg(ESPIPE),
            9 => m.sysMmap(a[0], a[1], a[2], a[3], a[4], false),
            10 => blk: {
                m.protect(a[0], a[0] + pageUp(a[1]), a[2]);
                break :blk 0;
            },
            11 => blk: {
                if (a[0] & (page - 1) != 0) break :blk neg(EINVAL);
                m.unmap(a[0], a[0] + pageUp(a[1]));
                break :blk 0;
            },
            12 => m.sysBrk(a[0]),
            13, 14, 131 => 0,
            16 => neg(ENOTTY),
            20 => blk: {
                var total: u64 = 0;
                for (0..a[2]) |i| {
                    const base = m.get64(a[1] + i * 16) orelse break :blk neg(EFAULT);
                    const len = m.get64(a[1] + i * 16 + 8) orelse break :blk neg(EFAULT);
                    const r = m.sysWrite(a[0], base, len);
                    if (@as(i64, @bitCast(r)) < 0) break :blk r;
                    total += r;
                }
                break :blk total;
            },
            25 => neg(ENOMEM),
            28 => 0,
            35, 24 => 0,
            39, 186 => 1,
            60, 231 => {
                m.exit_code = @truncate(a[0]);
                return;
            },
            63 => blk: {
                var u: [6 * 65]u8 = @splat(0);
                for ([_][]const u8{ "Linux", "kwemu", "7.3.4", "#1", "x86_64", "" }, 0..) |s, i| @memcpy(u[i * 65 ..][0..s.len], s);
                break :blk if (m.copyOut(a[0], &u)) 0 else neg(EFAULT);
            },
            102, 104, 107, 108, 110 => 0,
            158 => blk: {
                switch (a[0]) {
                    0x1001 => m.regs.gs_base = a[1],
                    0x1002 => m.regs.fs_base = a[1],
                    0x1003 => m.put64(a[1], m.regs.fs_base),
                    0x1004 => m.put64(a[1], m.regs.gs_base),
                    else => break :blk neg(EINVAL),
                }
                break :blk 0;
            },
            202 => 0,
            218 => 1,
            228 => blk: {
                const ns = m.now();
                m.put64(a[1], ns / 1_000_000_000);
                m.put64(a[1] + 8, ns % 1_000_000_000);
                break :blk 0;
            },
            234, 200, 62 => {
                const sig = if (nr == 234) a[2] else a[1];
                m.die(@truncate(sig), "killed by signal {d}", .{sig});
                return;
            },
            273 => 0,
            302, 97, 334 => neg(ENOSYS),
            318 => blk: {
                var i: u64 = 0;
                while (i < a[1]) : (i += 1) _ = m.copyOut(a[0] + i, &.{@as(u8, @truncate(m.random()))});
                break :blk a[1];
            },
            else => blk: {
                if (m.opt.verbose) m.print("[harness] unimplemented x64 syscall {d}\n", .{nr});
                break :blk neg(ENOSYS);
            },
        };
        m.regs.gpr[RAX] = ret;
    }

    fn syscall32(m: *Machine, entry_kind: u64) void {
        m.stats.syscalls += 1;
        const nr: u32 = @truncate(m.regs.gpr[RAX]);
        var a = [6]u32{
            @truncate(m.regs.gpr[RBX]), @truncate(m.regs.gpr[RCX]), @truncate(m.regs.gpr[RDX]),
            @truncate(m.regs.gpr[RSI]), @truncate(m.regs.gpr[RDI]), @truncate(m.regs.gpr[RBP]),
        };
        if (entry_kind == kw.KW_SYSCALL_SYSENTER) {
            a[5] = m.get32(a[5]) orelse {
                m.regs.gpr[RAX] = neg(EFAULT);
                return;
            };
        }
        const ret: u64 = switch (nr) {
            1, 252 => {
                m.exit_code = @truncate(a[0]);
                return;
            },
            3 => 0,
            4 => m.sysWrite(a[0], a[1], a[2]),
            5, 295, 33, 307 => neg(ENOENT),
            6 => 0,
            19, 140 => neg(ESPIPE),
            20, 224 => 1,
            45 => m.sysBrk(a[0]),
            54 => neg(ENOTTY),
            91 => blk: {
                if (a[0] & (page - 1) != 0) break :blk neg(EINVAL);
                m.unmap(a[0], @as(u64, a[0]) + pageUp(a[1]));
                break :blk 0;
            },
            122 => blk: {
                var u: [6 * 65]u8 = @splat(0);
                for ([_][]const u8{ "Linux", "kwemu", "7.3.4", "#1", "x86_64", "" }, 0..) |s, i| @memcpy(u[i * 65 ..][0..s.len], s);
                break :blk if (m.copyOut(a[0], &u)) 0 else neg(EFAULT);
            },
            125 => blk: {
                m.protect(a[0], @as(u64, a[0]) + pageUp(a[1]), a[2]);
                break :blk 0;
            },
            146 => blk: {
                var total: u64 = 0;
                for (0..a[2]) |i| {
                    const base = m.get32(a[1] + i * 8) orelse break :blk neg(EFAULT);
                    const len = m.get32(a[1] + i * 8 + 4) orelse break :blk neg(EFAULT);
                    const r = m.sysWrite(a[0], base, len);
                    if (@as(i64, @bitCast(r)) < 0) break :blk r;
                    total += r;
                }
                break :blk total;
            },
            162, 158, 174, 175, 186, 219, 240, 311 => 0,
            192 => m.sysMmap(a[0], a[1], a[2], a[3], @as(u64, @bitCast(@as(i64, @as(i32, @bitCast(a[4]))))), true),
            197, 195, 300, 383 => neg(ENOSYS),
            199, 200, 201, 202, 24, 47, 49, 50 => 0,
            243 => blk: {
                const entry_raw = m.get32(a[0]) orelse break :blk neg(EFAULT);
                const base = m.get32(a[0] + 4) orelse break :blk neg(EFAULT);
                const limit = m.get32(a[0] + 8) orelse break :blk neg(EFAULT);
                const flags = m.get32(a[0] + 12) orelse break :blk neg(EFAULT);
                const empty = base == 0 and limit == 0 and ((flags & 0x7f) == 0 or (flags & 0x7f) == 0x28);
                if (!empty and ((flags & 1) == 0 or ((flags >> 1) & 3) > 1 or (flags & 0x20) != 0)) break :blk neg(EINVAL);
                const idx: u32 = if (@as(i32, @bitCast(entry_raw)) == -1) blk_idx: {
                    for (m.regs.tls_flags, 0..) |f, i| if (f == 0) break :blk_idx @as(u32, @intCast(i)) + 12;
                    break :blk neg(3); // ESRCH: no free TLS descriptor.
                } else entry_raw;
                if (idx < 12 or idx > 14) break :blk neg(EINVAL);
                m.regs.tls_base[idx - 12] = base;
                m.regs.tls_limit[idx - 12] = limit;
                m.regs.tls_flags[idx - 12] = if (empty) 0 else (flags & 0x7f) | 0x8000_0000;
                if ((m.regs.fs & 0xfffc) == (idx << 3)) {
                    if (kw.kw_x64_load_segment(&m.regs, 4, (idx << 3) | 3) != 0) _ = kw.kw_x64_load_segment(&m.regs, 4, 0);
                }
                if ((m.regs.gs & 0xfffc) == (idx << 3)) {
                    if (kw.kw_x64_load_segment(&m.regs, 5, (idx << 3) | 3) != 0) _ = kw.kw_x64_load_segment(&m.regs, 5, 0);
                }
                m.put32(a[0], idx);
                break :blk 0;
            },
            244 => blk: {
                const idx = m.get32(a[0]) orelse break :blk neg(EFAULT);
                if (idx < 12 or idx > 14) break :blk neg(EINVAL);
                m.put32(a[0] + 4, m.regs.tls_base[idx - 12]);
                m.put32(a[0] + 8, m.regs.tls_limit[idx - 12]);
                m.put32(a[0] + 12, if (m.regs.tls_flags[idx - 12] == 0) 0x28 else m.regs.tls_flags[idx - 12] & 0x7f);
                break :blk 0;
            },
            258 => 1,
            265 => blk: {
                const ns = m.now();
                m.put32(a[1], @truncate(ns / 1_000_000_000));
                m.put32(a[1] + 4, @truncate(ns % 1_000_000_000));
                break :blk 0;
            },
            403 => blk: {
                const ns = m.now();
                m.put64(a[1], ns / 1_000_000_000);
                m.put64(a[1] + 8, ns % 1_000_000_000);
                break :blk 0;
            },
            270, 238, 37 => {
                const sig = if (nr == 270) a[2] else a[1];
                m.die(@truncate(sig), "killed by signal {d}", .{sig});
                return;
            },
            340, 191, 356 => neg(ENOSYS),
            355 => blk: {
                var i: u64 = 0;
                while (i < a[1]) : (i += 1) _ = m.copyOut(@as(u64, a[0]) + i, &.{@as(u8, @truncate(m.random()))});
                break :blk a[1];
            },
            else => blk: {
                if (m.opt.verbose) m.print("[harness] unimplemented x86 syscall {d}\n", .{nr});
                break :blk neg(ENOSYS);
            },
        };
        // A long-mode caller of int 0x80 sees the full syscall result,
        // including the high bits of a negative errno.
        m.regs.gpr[RAX] = if (m.regs.is_compat != 0) ret & 0xffff_ffff else ret;
    }

    fn pageUp(v: u64) u64 {
        return (v + page - 1) & ~(page - 1);
    }

    fn sysWrite(m: *Machine, fd: u64, buf: u64, len: u64) u64 {
        if (fd != 1 and fd != 2) return neg(EBADF);
        var done: u64 = 0;
        while (done < len) {
            const p = m.userPage(buf + done) orelse return if (done > 0) done else neg(EFAULT);
            const n = @min(p.len, len - done);
            m.host.write(@intCast(fd), p[0..@intCast(n)]);
            done += n;
        }
        return len;
    }

    fn sysBrk(m: *Machine, want: u64) u64 {
        if (want < m.brk_start) return m.brk;
        const old_end = pageUp(m.brk);
        const new_end = pageUp(want);
        if (new_end > old_end) m.reserve(old_end, new_end, 3) else if (new_end < old_end) m.unmap(new_end, old_end);
        m.brk = want;
        return m.brk;
    }

    fn sysMmap(m: *Machine, addr: u64, len0: u64, prot: u64, flags: u64, fd: u64, force_32: bool) u64 {
        const MAP_FIXED = 0x10;
        const MAP_ANONYMOUS = 0x20;
        const MAP_32BIT = 0x40;
        if (flags & MAP_ANONYMOUS == 0 or @as(i64, @bitCast(fd)) != -1) return neg(ENOSYS);
        if (len0 == 0) return neg(EINVAL);
        const len = pageUp(len0);
        var va: u64 = undefined;
        if (flags & MAP_FIXED != 0) {
            if (addr & (page - 1) != 0) return neg(EINVAL);
            va = addr;
            m.unmap(va, va + len);
        } else {
            if ((force_32 or (flags & MAP_32BIT) != 0) and m.mmap_top > 0x8000_0000 and !m.is_32) {
                va = 0x7000_0000 - len;
            } else {
                m.mmap_top -= len;
                va = m.mmap_top;
            }
        }
        m.reserve(va, va + len, prot);
        return va;
    }
};

pub fn lockstep(t: *Machine, r: *Machine, seed: u64) u8 {
    var rng: u64 = seed *% 2 +% 1;
    var events: u64 = 0;
    r.opt.ref = true;
    if (comptime !builtin.cpu.arch.isWasm()) @extern(*bool, .{ .name = "kwemu_x64_rep_charges" }).* = false;
    t.opt.fake_time = true;
    r.opt.fake_time = true;
    while (t.exit_code == null) {
        rng ^= rng << 13;
        rng ^= rng >> 7;
        rng ^= rng << 17;
        const slice: u64 = switch (rng & 7) {
            0, 1 => 1 + (rng >> 8) % 8,
            2, 3 => 1 + (rng >> 8) % 200,
            4, 5, 6 => 1 + (rng >> 8) % 20000,
            else => 1 + (rng >> 8) % 200_000,
        };
        const kt = t.step(slice);
        const delta = t.cpu.icount - r.cpu.icount;
        const kr = r.step(switch (kt) {
            kw.KW_EV_BUDGET, kw.KW_EV_INTERRUPT, kw.KW_EV_SYSCALL, kw.KW_EV_ENTROPY, kw.KW_EV_BREAKPOINT => delta,
            kw.KW_EV_GPF => if ((t.cpu.ev.insn >> 63) != 0) delta else delta + 1,
            else => delta + 1,
        });
        events += 1;
        const want: u32 = if (kt == kw.KW_EV_INTERRUPT) kw.KW_EV_BUDGET else kt;
        var bad = kr != want or t.cpu.icount != r.cpu.icount or !std.mem.eql(u8, std.mem.asBytes(&t.regs), std.mem.asBytes(&r.regs));
        if (kt != kw.KW_EV_BUDGET and kt != kw.KW_EV_INTERRUPT and !std.mem.eql(u8, std.mem.asBytes(&t.cpu.ev), std.mem.asBytes(&r.cpu.ev))) bad = true;
        if (!bad and (events % 64 == 0 or kt == kw.KW_EV_SYSCALL)) {
            bad = t.next_frame != r.next_frame or !std.mem.eql(u8, t.mem[0..@intCast(t.next_frame)], r.mem[0..@intCast(r.next_frame)]);
        }
        if (bad) {
            t.print("[lockstep] difference after event {d} (slice {d}): kw_run {d} at icount {d} rip=0x{x}, reference {d} at icount {d} rip=0x{x}\n", .{
                events, slice, kt, t.cpu.icount, t.regs.rip, kr, r.cpu.icount, r.regs.rip,
            });
            for (0..16) |i| if (t.regs.gpr[i] != r.regs.gpr[i]) t.print("[lockstep] gpr[{d}]: 0x{x} vs 0x{x}\n", .{ i, t.regs.gpr[i], r.regs.gpr[i] });
            if (t.regs.rflags != r.regs.rflags) t.print("[lockstep] rflags: 0x{x} vs 0x{x}\n", .{ t.regs.rflags, r.regs.rflags });
            if (t.regs.mxcsr != r.regs.mxcsr) t.print("[lockstep] mxcsr: 0x{x} vs 0x{x}\n", .{ t.regs.mxcsr, r.regs.mxcsr });
            return 99;
        }
        r.opt.verbose = false;
        if (kt == kw.KW_EV_ENTROPY) {
            // One independent entropy sample, supplied to both execution
            // paths after comparing their request and pre-completion state.
            var bytes: [8]u8 = @splat(0);
            const success = if (t.host.entropy) |fill| fill(&bytes) else false;
            const value = std.mem.readInt(u64, &bytes, .little);
            kw.kw_x64_complete_entropy(t.cpu, &t.regs, value, @intFromBool(success));
            kw.kw_x64_complete_entropy(r.cpu, &r.regs, value, @intFromBool(success));
        } else {
            t.service(kt);
            r.service(kt);
        }
    }
    if (t.opt.stats) t.print("[lockstep] {d} events, {d} instructions, identical\n", .{ events, t.cpu.icount });
    return t.exit_code.?;
}
