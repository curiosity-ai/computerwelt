// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
const std = @import("std");
const c = @import("state.zig");
const alu = @import("alu.zig");
const ctrl = @import("ctrl.zig");
const x87 = @import("x87.zig");
const sse_avx = @import("sse_avx.zig");

pub const Map = enum(u2) {
    one = 0,
    of = 1,
    of38 = 2,
    of3a = 3,
};

pub const Insn = struct {
    len: u8 = 0,
    map: Map = .one,
    op: u8 = 0,
    modrm: u8 = 0,
    sib: u8 = 0,
    has_modrm: bool = false,
    has_sib: bool = false,
    has_rex: bool = false,
    rex: u8 = 0,
    p_66: bool = false,
    p_67: bool = false,
    p_f2: bool = false,
    p_f3: bool = false,
    p_lock: bool = false,
    seg: u8 = 0,
    is_vex: bool = false,
    vex_l: u1 = 0,
    vex_w: u1 = 0,
    vex_pp: u2 = 0,
    vex_vvvv: u4 = 0,
    // Keep all four encoded bits for reserved-field checks in compatibility mode.
    vex_vvvv_all_ones: bool = true,
    vex_r: u1 = 0,
    vex_x: u1 = 0,
    vex_b: u1 = 0,
    op_size: u8 = 32,
    addr_size: u8 = 64,
    is_compat: bool = false,
    disp: i64 = 0,
    imm: u64 = 0,
    imm2: u64 = 0,
    raw: [15]u8 = @splat(0),

    pub inline fn mod(self: Insn) u2 {
        return @truncate(self.modrm >> 6);
    }

    pub inline fn regField(self: Insn) u4 {
        const hi: u4 = if (self.is_vex) self.vex_r else if (self.has_rex and (self.rex & 4) != 0) 1 else 0;
        return (hi << 3) | @as(u4, @truncate((self.modrm >> 3) & 7));
    }

    pub inline fn rmField(self: Insn) u4 {
        const hi: u4 = if (self.is_vex) self.vex_b else if (self.has_rex and (self.rex & 1) != 0) 1 else 0;
        return (hi << 3) | @as(u4, @truncate(self.modrm & 7));
    }

    pub inline fn opReg(self: Insn) u4 {
        const hi: u4 = if (self.has_rex and (self.rex & 1) != 0) 1 else 0;
        return (hi << 3) | @as(u4, @truncate(self.op & 7));
    }

    pub inline fn unusedVvvv(self: Insn) bool {
        return self.vex_vvvv == 0 and self.vex_vvvv_all_ones;
    }

    pub inline fn rexW(self: Insn) bool {
        if (self.is_compat) return false;
        return if (self.is_vex) self.vex_w == 1 else (self.has_rex and (self.rex & 8) != 0);
    }

    pub inline fn rexX(self: Insn) u4 {
        if (self.is_vex) return self.vex_x;
        return if (self.has_rex and (self.rex & 2) != 0) 1 else 0;
    }

    pub inline fn rexB(self: Insn) u4 {
        if (self.is_vex) return self.vex_b;
        return if (self.has_rex and (self.rex & 1) != 0) 1 else 0;
    }

    pub inline fn isReg(self: Insn) bool {
        return (self.modrm >> 6) == 3;
    }

    pub inline fn rawWord(self: Insn) u64 {
        var w: u64 = 0;
        const n = @min(@as(usize, self.len), 8);
        for (0..n) |i| w |= @as(u64, self.raw[i]) << @intCast(i * 8);
        return w;
    }
};

pub const DecodeError = c.Error || error{ CrossPage, TooLong, InvalidVex };

pub const CpuReader = struct {
    cpu: *c.Cpu,
    pc: u64,
    is_compat: bool,

    pub inline fn next(self: *CpuReader) DecodeError!u8 {
        const addr = if (self.is_compat) self.pc & 0xffff_ffff else self.pc;
        const b = try self.cpu.fetchByte(addr);
        self.pc +%= 1;
        return b;
    }

    pub inline fn peek(self: *CpuReader) DecodeError!u8 {
        const addr = if (self.is_compat) self.pc & 0xffff_ffff else self.pc;
        return self.cpu.fetchByte(addr);
    }
};

pub const PageReader = struct {
    page: u64,
    off: u64,

    pub inline fn next(self: *PageReader) DecodeError!u8 {
        if (self.off >= 4096) return error.CrossPage;
        const b = c.Cpu.hostRead(u8, self.page + self.off);
        self.off += 1;
        return b;
    }

    pub inline fn peek(self: *PageReader) DecodeError!u8 {
        if (self.off >= 4096) return error.CrossPage;
        return c.Cpu.hostRead(u8, self.page + self.off);
    }
};

fn readN(reader: anytype, insn: *Insn, comptime T: type) DecodeError!T {
    const n = @sizeOf(T);
    if (@as(usize, insn.len) + n > 15) return error.TooLong;
    var buf: [n]u8 = undefined;
    for (0..n) |i| {
        const b = try reader.next();
        insn.raw[insn.len] = b;
        insn.len += 1;
        buf[i] = b;
    }
    return std.mem.readInt(T, &buf, .little);
}

inline fn readByte(reader: anytype, insn: *Insn) DecodeError!u8 {
    if (insn.len >= 15) return error.TooLong;
    const b = try reader.next();
    insn.raw[insn.len] = b;
    insn.len += 1;
    return b;
}

pub fn decode(reader: anytype, is_compat: bool) DecodeError!Insn {
    var insn: Insn = .{ .is_compat = is_compat };
    while (true) {
        const b = try reader.peek();
        switch (b) {
            0x26 => {
                _ = try readByte(reader, &insn);
                insn.seg = 1;
                insn.has_rex = false;
                insn.rex = 0;
            },
            0x2e => {
                _ = try readByte(reader, &insn);
                insn.seg = 2;
                insn.has_rex = false;
                insn.rex = 0;
            },
            0x36 => {
                _ = try readByte(reader, &insn);
                insn.seg = 3;
                insn.has_rex = false;
                insn.rex = 0;
            },
            0x3e => {
                _ = try readByte(reader, &insn);
                insn.seg = 4;
                insn.has_rex = false;
                insn.rex = 0;
            },
            0x64 => {
                _ = try readByte(reader, &insn);
                insn.seg = 5;
                insn.has_rex = false;
                insn.rex = 0;
            },
            0x65 => {
                _ = try readByte(reader, &insn);
                insn.seg = 6;
                insn.has_rex = false;
                insn.rex = 0;
            },
            0x66 => {
                _ = try readByte(reader, &insn);
                insn.p_66 = true;
                insn.has_rex = false;
                insn.rex = 0;
            },
            0x67 => {
                _ = try readByte(reader, &insn);
                insn.p_67 = true;
                insn.has_rex = false;
                insn.rex = 0;
            },
            0xf0 => {
                _ = try readByte(reader, &insn);
                insn.p_lock = true;
                insn.has_rex = false;
                insn.rex = 0;
            },
            0xf2 => {
                _ = try readByte(reader, &insn);
                insn.p_f2 = true;
                insn.p_f3 = false;
                insn.has_rex = false;
                insn.rex = 0;
            },
            0xf3 => {
                _ = try readByte(reader, &insn);
                insn.p_f3 = true;
                insn.p_f2 = false;
                insn.has_rex = false;
                insn.rex = 0;
            },
            0x40...0x4f => {
                if (is_compat) break;
                _ = try readByte(reader, &insn);
                insn.has_rex = true;
                insn.rex = b;
            },
            else => break,
        }
    }

    const op0 = try readByte(reader, &insn);
    if ((op0 == 0xc4 or op0 == 0xc5) and (!is_compat or ((try reader.peek()) & 0xc0) == 0xc0)) {
        if (insn.has_rex or insn.p_66 or insn.p_f2 or insn.p_f3 or insn.p_lock) return error.InvalidVex;
        insn.is_vex = true;
        if (op0 == 0xc5) {
            const v1 = try readByte(reader, &insn);
            insn.vex_r = if (is_compat) 0 else @truncate((~v1 >> 7) & 1);
            insn.vex_x = 0;
            insn.vex_b = 0;
            insn.vex_w = 0;
            insn.vex_vvvv_all_ones = (v1 & 0x78) == 0x78;
            insn.vex_vvvv = @truncate((~v1 >> 3) & (if (is_compat) @as(u8, 7) else @as(u8, 15)));
            insn.vex_l = @truncate((v1 >> 2) & 1);
            insn.vex_pp = @truncate(v1 & 3);
            insn.map = .of;
        } else {
            const v1 = try readByte(reader, &insn);
            const v2 = try readByte(reader, &insn);
            insn.vex_r = if (is_compat) 0 else @truncate((~v1 >> 7) & 1);
            insn.vex_x = if (is_compat) 0 else @truncate((~v1 >> 6) & 1);
            insn.vex_b = if (is_compat) 0 else @truncate((~v1 >> 5) & 1);
            const mmmmm = v1 & 0x1f;
            insn.map = switch (mmmmm) {
                1 => .of,
                2 => .of38,
                3 => .of3a,
                else => return error.InvalidVex,
            };
            insn.vex_w = @truncate((v2 >> 7) & 1);
            insn.vex_vvvv_all_ones = (v2 & 0x78) == 0x78;
            insn.vex_vvvv = @truncate((~v2 >> 3) & (if (is_compat) @as(u8, 7) else @as(u8, 15)));
            insn.vex_l = @truncate((v2 >> 2) & 1);
            insn.vex_pp = @truncate(v2 & 3);
        }
        insn.op = try readByte(reader, &insn);
    } else if (op0 == 0x0f) {
        const op1 = try readByte(reader, &insn);
        if (op1 == 0x38) {
            insn.map = .of38;
            insn.op = try readByte(reader, &insn);
        } else if (op1 == 0x3a) {
            insn.map = .of3a;
            insn.op = try readByte(reader, &insn);
        } else {
            insn.map = .of;
            insn.op = op1;
        }
    } else {
        insn.map = .one;
        insn.op = op0;
    }

    insn.addr_size = if (is_compat) (if (insn.p_67) @as(u8, 16) else @as(u8, 32)) else (if (insn.p_67) @as(u8, 32) else @as(u8, 64));
    insn.op_size = computeOpSize(&insn);

    if (hasModrm(&insn)) {
        insn.has_modrm = true;
        insn.modrm = try readByte(reader, &insn);
        const m = insn.mod();
        const rm = insn.modrm & 7;
        // MOV CR/DR always names a register; ModR/M.mod is ignored.
        if (m != 3 and !(insn.map == .of and insn.op >= 0x20 and insn.op <= 0x23)) {
            if (insn.addr_size == 16) {
                if (m == 0 and rm == 6) {
                    insn.disp = @as(i16, @bitCast(try readN(reader, &insn, u16)));
                } else if (m == 1) {
                    insn.disp = @as(i8, @bitCast(try readByte(reader, &insn)));
                } else if (m == 2) {
                    insn.disp = @as(i16, @bitCast(try readN(reader, &insn, u16)));
                }
            } else {
                if (rm == 4) {
                    insn.has_sib = true;
                    insn.sib = try readByte(reader, &insn);
                    const base = insn.sib & 7;
                    if (m == 0 and base == 5) {
                        insn.disp = @as(i32, @bitCast(try readN(reader, &insn, u32)));
                    } else if (m == 1) {
                        insn.disp = @as(i8, @bitCast(try readByte(reader, &insn)));
                    } else if (m == 2) {
                        insn.disp = @as(i32, @bitCast(try readN(reader, &insn, u32)));
                    }
                } else if (m == 0 and rm == 5) {
                    insn.disp = @as(i32, @bitCast(try readN(reader, &insn, u32)));
                } else if (m == 1) {
                    insn.disp = @as(i8, @bitCast(try readByte(reader, &insn)));
                } else if (m == 2) {
                    insn.disp = @as(i32, @bitCast(try readN(reader, &insn, u32)));
                }
            }
        }
    }

    const ik = immKind(&insn);
    switch (ik) {
        .none => {},
        .i8 => insn.imm = try readByte(reader, &insn),
        .i16 => insn.imm = try readN(reader, &insn, u16),
        .i32 => insn.imm = try readN(reader, &insn, u32),
        .iz => insn.imm = if (insn.op_size == 16) try readN(reader, &insn, u16) else try readN(reader, &insn, u32),
        .iv => {
            if (insn.op_size == 64) {
                insn.imm = try readN(reader, &insn, u64);
            } else if (insn.op_size == 16) {
                insn.imm = try readN(reader, &insn, u16);
            } else {
                insn.imm = try readN(reader, &insn, u32);
            }
        },
        .moffs => {
            insn.imm = switch (insn.addr_size) {
                16 => try readN(reader, &insn, u16),
                32 => try readN(reader, &insn, u32),
                else => try readN(reader, &insn, u64),
            };
        },
        .i16_i8 => {
            insn.imm = try readN(reader, &insn, u16);
            insn.imm2 = try readByte(reader, &insn);
        },
        .far_ptr => {
            insn.imm = if (insn.op_size == 16) try readN(reader, &insn, u16) else try readN(reader, &insn, u32);
            insn.imm2 = try readN(reader, &insn, u16);
        },
    }
    // VBLENDVPS, VBLENDVPD and VPBLENDVB name a register in imm[7:4]; its top
    // bit is ignored outside long mode.
    if (insn.is_compat and insn.is_vex and insn.map == .of3a and insn.op >= 0x4a and insn.op <= 0x4c) insn.imm &= 0x7f;
    return insn;
}

fn computeOpSize(insn: *const Insn) u8 {
    if (insn.is_vex) return if (!insn.is_compat and insn.vex_w == 1) 64 else 32;
    if (insn.map == .one) {
        if (!insn.is_compat and (insn.op == 0xe8 or insn.op == 0xe9)) return 64;
        switch (insn.op) {
            0x68, 0x6a, 0x8f, 0x50...0x5f, 0x9c, 0x9d, 0xc2, 0xc3, 0xe8, 0xe9, 0xeb, 0xe0...0xe3 => {
                if (!insn.is_compat and insn.rexW()) return 64;
                if (insn.p_66) return 16;
                return if (insn.is_compat) 32 else 64;
            },
            else => {},
        }
    } else if (insn.map == .of) {
        if (!insn.is_compat and insn.op >= 0x80 and insn.op <= 0x8f) return 64;
        switch (insn.op) {
            0xa0, 0xa1, 0xa8, 0xa9, 0x80...0x8f => {
                if (!insn.is_compat and insn.rexW()) return 64;
                if (insn.p_66) return 16;
                return if (insn.is_compat) 32 else 64;
            },
            else => {},
        }
    }
    if (!insn.is_compat and insn.has_rex and (insn.rex & 8) != 0) return 64;
    if (insn.p_66) return 16;
    return 32;
}

fn hasModrm(insn: *const Insn) bool {
    if (insn.is_vex) {
        return switch (insn.map) {
            .of => switch (insn.op) {
                0x77 => false,
                else => true,
            },
            else => true,
        };
    }
    return switch (insn.map) {
        .one => switch (insn.op) {
            0x00...0x03, 0x08...0x0b, 0x10...0x13, 0x18...0x1b, 0x20...0x23, 0x28...0x2b, 0x30...0x33, 0x38...0x3b, 0x62, 0x63, 0x69, 0x6b, 0x80...0x8f, 0xc0, 0xc1, 0xc4, 0xc5, 0xc6, 0xc7, 0xd0...0xd3, 0xd8...0xdf, 0xf6, 0xf7, 0xfe, 0xff => true,
            else => false,
        },
        .of => switch (insn.op) {
            0x00...0x03, 0x0d, 0x10...0x1f, 0x20...0x23, 0x28...0x2f, 0x38, 0x3a, 0x40...0x4f, 0x50...0x76, 0x78...0x7f, 0x90...0x9f, 0xa3, 0xa4, 0xa5, 0xab, 0xac, 0xad, 0xae, 0xaf, 0xb0...0xc7, 0xd0...0xff => true,
            else => false,
        },
        .of38, .of3a => true,
    };
}

const ImmKind = enum { none, i8, i16, i32, iz, iv, moffs, i16_i8, far_ptr };

fn immKind(insn: *const Insn) ImmKind {
    if (insn.is_vex) {
        return switch (insn.map) {
            .of => switch (insn.op) {
                0x70, 0x71, 0x72, 0x73, 0xc2, 0xc4, 0xc5, 0xc6 => .i8,
                else => .none,
            },
            .of38 => switch (insn.op) {
                else => .none,
            },
            .of3a => .i8,
            .one => .none,
        };
    }
    return switch (insn.map) {
        .one => switch (insn.op) {
            0x04, 0x0c, 0x14, 0x1c, 0x24, 0x2c, 0x34, 0x3c, 0x6a, 0x6b, 0x70...0x7f, 0x80, 0x82, 0x83, 0xa8, 0xb0...0xb7, 0xc0, 0xc1, 0xc6, 0xcd, 0xd4, 0xd5, 0xe0...0xe7, 0xeb => .i8,
            0x05, 0x0d, 0x15, 0x1d, 0x25, 0x2d, 0x35, 0x3d, 0x68, 0x69, 0x81, 0xa9, 0xc7, 0xe8, 0xe9 => .iz,
            0xb8...0xbf => .iv,
            0xa0...0xa3 => .moffs,
            0xc2, 0xca => .i16,
            0xc8 => .i16_i8,
            0x9a, 0xea => .far_ptr,
            0xf6 => if ((insn.modrm & 0x38) <= 0x08) .i8 else .none,
            0xf7 => if ((insn.modrm & 0x38) <= 0x08) .iz else .none,
            else => .none,
        },
        .of => switch (insn.op) {
            0x80...0x8f => .iz,
            0x70, 0x71, 0x72, 0x73, 0xa4, 0xac, 0xba, 0xc2, 0xc4, 0xc5, 0xc6 => .i8,
            else => .none,
        },
        .of38 => .none,
        .of3a => .i8,
    };
}

pub fn dataSegment(insn: Insn) u8 {
    return if (insn.seg >= 5 or (insn.is_compat and insn.seg != 0)) insn.seg else 4;
}

pub fn effectiveSegment(insn: Insn) u8 {
    if (insn.map == .one and insn.op == 0x8d) return 0; // LEA never uses a segment.
    if (insn.seg >= 5 or (insn.is_compat and insn.seg != 0)) return insn.seg;
    if (!insn.has_modrm) return 4;
    if (insn.addr_size == 16) {
        const rm = insn.modrm & 7;
        return if (rm == 2 or rm == 3 or (rm == 6 and insn.mod() != 0)) 3 else 4;
    }
    const base = if (insn.has_sib) (insn.sib & 7) else (insn.modrm & 7);
    if (base == 5 and insn.mod() == 0) return 4;
    return if (base == 4 or base == 5) 3 else 4;
}

pub fn effectiveAddressRaw(r: *const c.Regs, insn: Insn, next_rip: u64) u64 {
    var base: u64 = 0;
    if (insn.addr_size == 16) {
        const m = insn.mod();
        const rm = insn.modrm & 7;
        base = switch (rm) {
            0 => r.gpr[c.RBX] +% r.gpr[c.RSI],
            1 => r.gpr[c.RBX] +% r.gpr[c.RDI],
            2 => r.gpr[c.RBP] +% r.gpr[c.RSI],
            3 => r.gpr[c.RBP] +% r.gpr[c.RDI],
            4 => r.gpr[c.RSI],
            5 => r.gpr[c.RDI],
            6 => if (m == 0) 0 else r.gpr[c.RBP],
            7 => r.gpr[c.RBX],
            else => unreachable,
        };
        const off: u64 = (base +% @as(u64, @bitCast(insn.disp))) & 0xffff;
        return off +% c.segBase(r, effectiveSegment(insn));
    }
    const m = insn.mod();
    const rm = insn.modrm & 7;
    var addr: u64 = 0;
    if (insn.has_sib) {
        const scale: u6 = @truncate(insn.sib >> 6);
        const idx_raw: u4 = (@as(u4, insn.rexX()) << 3) | @as(u4, @truncate((insn.sib >> 3) & 7));
        const base_raw: u4 = (@as(u4, insn.rexB()) << 3) | @as(u4, @truncate(insn.sib & 7));
        if ((insn.sib & 7) != 5 or m != 0) {
            addr = c.getAddrReg(r, base_raw, insn.addr_size);
        }
        if (idx_raw != 4) {
            addr +%= c.getAddrReg(r, idx_raw, insn.addr_size) << scale;
        }
        addr +%= @as(u64, @bitCast(insn.disp));
    } else if (m == 0 and rm == 5) {
        if (insn.is_compat) {
            addr = @as(u64, @bitCast(insn.disp));
        } else {
            addr = next_rip +% @as(u64, @bitCast(insn.disp));
        }
    } else {
        addr = c.getAddrReg(r, insn.rmField(), insn.addr_size) +% @as(u64, @bitCast(insn.disp));
    }
    if (insn.addr_size == 32) addr &= 0xffff_ffff;
    return addr +% c.segBase(r, effectiveSegment(insn));
}

pub fn effectiveAddress(s: c.St, insn: Insn, next_rip: u64) c.Error!u64 {
    s.priv().mem_segment = effectiveSegment(insn);
    const va = effectiveAddressRaw(s.r, insn, next_rip);
    return c.checkAccessVa(s, va);
}

pub fn step(s: c.St) c.Error!c.Exit {
    c.beginInstruction(s);
    const start_rip = c.maskVa(s.r, s.r.rip);
    _ = try c.checkAccessVa(s, start_rip);
    var reader: CpuReader = .{ .cpu = s.m, .pc = start_rip, .is_compat = s.r.is_compat != 0 };
    const insn = decode(&reader, s.r.is_compat != 0) catch |e| switch (e) {
        error.PageFault => return error.PageFault,
        error.TooLong => return c.gpf(s),
        error.InvalidVex => return c.ill(s, 0),
        error.CrossPage, error.GeneralProtection, error.StackSegment, error.AlignmentCheck => unreachable,
    };
    const next_rip = c.maskVa(s.r, start_rip +% insn.len);
    const ex = try execInsn(s, insn, next_rip);
    if (ex == .next) s.r.rip = next_rip;
    return ex;
}

pub fn execInsn(s: c.St, insn: Insn, next_rip: u64) c.Error!c.Exit {
    c.beginInstruction(s);
    const old_flags = s.r.rflags;
    defer if (((old_flags ^ s.r.rflags) & 0x100) != 0) {
        s.priv().debug_changed = true;
    };
    // REP compares retain flags from completed iterations. Other faulting
    // instructions must not expose arithmetic flags calculated before a store.
    const string = insn.map == .one and (insn.op >= 0xa4 and insn.op <= 0xaf) and insn.op != 0xa8 and insn.op != 0xa9;
    errdefer if (!string) {
        s.r.rflags = old_flags;
    };
    if (!validEncoding(insn)) return c.ill(s, insn.rawWord());
    // One function per opcode map keeps each frame small (see dispatch).
    return switch (insn.map) {
        .one => dispatch(.one, s, insn, next_rip),
        .of => dispatch(.of, s, insn, next_rip),
        .of38 => dispatch(.of38, s, insn, next_rip),
        .of3a => dispatch(.of3a, s, insn, next_rip),
    };
}

/// The instructions of one opcode map: the whole decoder switch in one
/// function would need over a KiB of kernel stack for every instruction.
noinline fn dispatch(comptime map: Map, s: c.St, insn: Insn, next_rip: u64) c.Error!c.Exit {
    if (insn.map != map) unreachable;
    if (insn.is_vex) {
        if (insn.map == .of38) {
            switch (insn.op) {
                0xf2, 0xf3, 0xf5, 0xf6, 0xf7 => {
                    const bmi1 = insn.op == 0xf2 or insn.op == 0xf3 or (insn.op == 0xf7 and insn.vex_pp == 0);
                    if (if (bmi1) !c.has(s, .bmi1) else !c.has(s, .bmi2)) return c.ill(s, insn.rawWord());
                    return alu.execVexBmi(s, insn, next_rip);
                },
                else => {},
            }
        } else if (insn.map == .of3a and insn.op == 0xf0) {
            if (!c.has(s, .bmi2)) return c.ill(s, insn.rawWord());
            return alu.execVexRorx(s, insn, next_rip);
        } else if (insn.map == .of and insn.op == 0xae) {
            if (!c.has(s, .avx) or (s.r.xcr0 & 6) != 6) return c.ill(s, insn.rawWord());
            return ctrl.execGrp15(s, insn, next_rip);
        }
        return sse_avx.execVex(s, insn, next_rip);
    }

    switch (insn.map) {
        .one => switch (insn.op) {
            0x00...0x05, 0x08...0x0d, 0x10...0x15, 0x18...0x1d, 0x20...0x25, 0x28...0x2d, 0x30...0x35, 0x38...0x3d => return alu.execAlu(s, insn, next_rip),
            0x27, 0x2f, 0x37, 0x3f => return alu.execBcd(s, insn),
            0x40...0x4f => return alu.execIncDec32(s, insn),
            0x50...0x5f => return ctrl.execPushPopReg(s, insn),
            0x06, 0x07, 0x0e, 0x16, 0x17, 0x1e, 0x1f => return ctrl.execPushPopSeg(s, insn, next_rip),
            0x60, 0x61 => return alu.execPushaPopa(s, insn),
            0x62 => return alu.execBound(s, insn, next_rip),
            0x63 => return if (insn.is_compat) alu.execArpl(s, insn, next_rip) else alu.execMovsxd(s, insn, next_rip),
            0x68, 0x6a => return ctrl.execPushImm(s, insn),
            0x69, 0x6b => return alu.execImul3(s, insn, next_rip),
            0x70...0x7f => return ctrl.execJcc(s, insn, next_rip),
            0x80...0x83 => return alu.execGrp1(s, insn, next_rip),
            0x84, 0x85 => return alu.execTestRm(s, insn, next_rip),
            0x86, 0x87 => return ctrl.execXchgRm(s, insn, next_rip),
            0x88...0x8b => return alu.execMovRm(s, insn, next_rip),
            0x8c, 0x8e => return ctrl.execMovSeg(s, insn, next_rip),
            0x8d => return alu.execLea(s, insn, next_rip),
            0x8f => return ctrl.execPopRm(s, insn, next_rip),
            0x90...0x97 => return alu.execXchgAcc(s, insn),
            0x98, 0x99 => return alu.execSignExt(s, insn),
            0x9a, 0xea => return ctrl.execFarBranch(s, insn, next_rip),
            0x9b => return x87.execWait(s),
            0x9c, 0x9d => return ctrl.execFlagsStack(s, insn),
            0x9e, 0x9f => return alu.execSahfLahf(s, insn),
            0xa0...0xa3 => return alu.execMovMoffs(s, insn),
            0xa4...0xa7, 0xaa...0xaf => return ctrl.execString(s, insn, next_rip),
            0xa8, 0xa9 => return alu.execTestAcc(s, insn),
            0xb0...0xbf => return alu.execMovImm(s, insn),
            0xc0, 0xc1 => return alu.execShift(s, insn, next_rip),
            0xc2, 0xc3 => return ctrl.execRet(s, insn),
            0xca, 0xcb, 0xcf => return ctrl.execFarReturn(s, insn),
            0xc4, 0xc5 => return ctrl.execLesLds(s, insn, next_rip),
            0xc6, 0xc7 => return alu.execMovRmImm(s, insn, next_rip),
            0xc8, 0xc9 => return alu.execEnterLeave(s, insn),
            0xcc, 0xf1 => return c.bp(s, next_rip, insn.op),
            0xcd => return ctrl.execInt(s, insn, next_rip),
            0xce => return if (!insn.is_compat) c.ill(s, insn.rawWord()) else if ((s.r.rflags & c.OF) != 0) c.exception(s, 4, 0, next_rip) else .next,
            0xd0...0xd3 => return alu.execShift(s, insn, next_rip),
            0xd4, 0xd5 => return alu.execAamAad(s, insn),
            0xd6 => return alu.execSalc(s, insn),
            0xd7 => return alu.execXlat(s, insn),
            0xd8...0xdf => return x87.exec(s, insn, next_rip),
            0x6c...0x6f, 0xe4...0xe7, 0xec...0xef, 0xf4 => return c.gpf(s),
            0xe0...0xe3 => return ctrl.execLoopJcxz(s, insn, next_rip),
            0xe8, 0xe9, 0xeb => return ctrl.execBranchRel(s, insn, next_rip),
            0xf5, 0xf8...0xfd => return alu.execFlagBit(s, insn),
            0xf6, 0xf7 => return alu.execGrp3(s, insn, next_rip),
            0xfe => return alu.execGrp4(s, insn, next_rip),
            0xff => return ctrl.execGrp5(s, insn, next_rip),
            else => return c.ill(s, insn.rawWord()),
        },
        .of => switch (insn.op) {
            0x05 => return ctrl.execSyscall(s, insn, next_rip),
            0x06, 0x08, 0x09, 0x30, 0x32, 0x33, 0x35 => return c.gpf(s),
            0x07 => return if (insn.is_compat) c.ill(s, insn.rawWord()) else c.gpf(s),
            0x20...0x23 => return ctrl.execMovSystem(s, insn),
            0x00 => return ctrl.execGrp6(s, insn, next_rip),
            0x02, 0x03 => return ctrl.execDescriptorQuery(s, insn, next_rip),
            0x0b, 0xb9, 0xff => return c.ill(s, insn.rawWord()),
            0x0d, 0x18 => return .next,
            0x10...0x17, 0x28...0x2f, 0x50...0x76, 0x77, 0x78...0x7f, 0xc2, 0xc4...0xc6, 0xd0...0xfe => return sse_avx.execLegacy(s, insn, next_rip),
            0x19...0x1f => return .next,
            0x31 => return ctrl.execRdtsc(s, false),
            0x34 => return ctrl.execSysenter(s, insn, next_rip),
            0x40...0x4f => return alu.execCmovcc(s, insn, next_rip),
            0x80...0x8f => return ctrl.execJcc(s, insn, next_rip),
            0x90...0x9f => return alu.execSetcc(s, insn, next_rip),
            0xa0, 0xa1, 0xa8, 0xa9 => return ctrl.execPushPopSeg(s, insn, next_rip),
            0xa2 => return ctrl.execCpuid(s),
            0xa3, 0xab, 0xb3, 0xba, 0xbb => return alu.execBitTest(s, insn, next_rip),
            0xa4, 0xa5, 0xac, 0xad => return alu.execShldShrd(s, insn, next_rip),
            0xae => return ctrl.execGrp15(s, insn, next_rip),
            0xaf => return alu.execImul2(s, insn, next_rip),
            0xb0, 0xb1 => return ctrl.execCmpxchg(s, insn, next_rip),
            0xb2, 0xb4, 0xb5 => return ctrl.execLssLfsLgs(s, insn, next_rip),
            0xb6, 0xb7, 0xbe, 0xbf => return alu.execMovxz(s, insn, next_rip),
            0xb8 => return if (insn.p_f3) alu.execPopcnt(s, insn, next_rip) else c.ill(s, insn.rawWord()),
            0xbc, 0xbd => return alu.execBitScan(s, insn, next_rip),
            0xc0, 0xc1 => return ctrl.execXadd(s, insn, next_rip),
            0xc3 => return alu.execMovnti(s, insn, next_rip),
            0xc7 => return ctrl.execGrp9(s, insn, next_rip),
            0xc8...0xcf => return alu.execBswap(s, insn),
            0x01 => return ctrl.exec0f01(s, insn, next_rip),
            else => return c.ill(s, insn.rawWord()),
        },
        .of38 => switch (insn.op) {
            0xf0, 0xf1 => return if (insn.p_f2) alu.execCrc32(s, insn, next_rip) else alu.execMovbe(s, insn, next_rip),
            0xf6 => return alu.execAdcxAdox(s, insn, next_rip),
            else => return sse_avx.execLegacy(s, insn, next_rip),
        },
        .of3a => return sse_avx.execLegacy(s, insn, next_rip),
    }
}

// SDM Vol. 2 VEX forms: reserved vvvv encodes 1111b (decoded here as
// zero). Scalar merge moves and immediate packed shifts use vvvv operands.
fn validVexForm(insn: Insn) bool {
    const pp = insn.vex_pp;
    const unused = insn.unusedVvvv();
    const short = insn.vex_l == 0;
    return switch (insn.map) {
        .of => switch (insn.op) {
            0x10, 0x11 => unused or (pp >= 2 and insn.isReg()),
            0x12 => switch (pp) {
                0 => short,
                1 => short and !insn.isReg(),
                2, 3 => unused,
            },
            0x16 => switch (pp) {
                0 => short,
                1 => short and !insn.isReg(),
                2 => unused,
                3 => false,
            },
            0x13, 0x17 => pp <= 1 and unused and short and !insn.isReg(),
            0x28, 0x29 => pp <= 1 and unused,
            0x2b => pp <= 1 and unused and !insn.isReg(),
            0x2c, 0x2d => pp >= 2 and unused,
            0x50 => pp <= 1 and unused and insn.isReg(),
            0x51 => pp >= 2 or unused,
            0x52, 0x53 => pp == 2 or (pp == 0 and unused),
            0x5b => pp != 3 and unused,
            0xd6 => pp == 1 and unused and short,
            0xf7 => pp == 1 and unused and short and insn.isReg(),
            0x6f, 0x7f => (pp == 1 or pp == 2) and unused,
            0x6e => pp == 1 and unused and short,
            0x7e => (pp == 1 or pp == 2) and unused and short,
            0x70 => pp != 0 and unused,
            0x71, 0x72 => pp == 1 and insn.isReg() and switch ((insn.modrm >> 3) & 7) {
                2, 4, 6 => true,
                else => false,
            },
            0x73 => pp == 1 and insn.isReg() and switch ((insn.modrm >> 3) & 7) {
                2, 3, 6, 7 => true,
                else => false,
            },
            0xc5 => pp == 1 and unused and short and insn.isReg(),
            0xd7 => pp == 1 and unused and insn.isReg(),
            0xf4, 0xf5 => pp == 1,
            0xd8, 0xd9, 0xdc, 0xdd, 0xe8, 0xe9, 0xec, 0xed => pp == 1,
            0x5a => pp >= 2 or unused,
            0xe6 => pp != 0 and unused,
            else => true,
        },
        .of38 => switch (insn.op) {
            // (VEX.0F38 opcodes that exist; the rest are #UD)
            0x10...0x12, 0x14, 0x15, 0x1b, 0x1f, 0x26, 0x27, 0x42...0x44, 0x48...0x57, 0x5b...0x77, 0x7a...0x8b, 0x8d, 0x8f, 0x94, 0x95, 0xa0...0xa5, 0xb0...0xb5, 0xc0...0xda, 0xe0...0xf1, 0xf4, 0xf8...0xff => false,
            0xf2 => pp == 0 and short,
            0xf3 => pp == 0 and short and switch ((insn.modrm >> 3) & 7) {
                1, 2, 3 => true,
                else => false,
            },
            0xf5 => pp != 1 and short,
            0xf6 => pp == 3 and short,
            0xf7 => short,
            0x13 => pp == 1 and unused and insn.vex_w == 0,
            0x18, 0x58, 0x59, 0x78, 0x79 => pp == 1 and unused and insn.vex_w == 0,
            0x19 => pp == 1 and unused and insn.vex_w == 0 and !short,
            0x1a, 0x5a => pp == 1 and unused and insn.vex_w == 0 and !short and !insn.isReg(),
            0x20...0x25, 0x30...0x35 => pp == 1 and unused,
            0x17 => pp == 1 and unused,
            0x2a => pp == 1 and unused and !insn.isReg(),
            0x16, 0x36 => pp == 1 and !short and insn.vex_w == 0,
            0xdb => pp == 1 and unused and short,
            else => true,
        },
        .of3a => switch (insn.op) {
            0x14...0x17 => pp == 1 and unused and short,
            0x1d => pp == 1 and unused and insn.vex_w == 0,
            0xf0 => pp == 3 and unused and short,
            0x00, 0x01 => pp == 1 and unused and !short and insn.vex_w == 1,
            0x06, 0x18, 0x38 => pp == 1 and !short and insn.vex_w == 0,
            0x19, 0x39 => pp == 1 and unused and !short and insn.vex_w == 0,
            0x08, 0x09 => pp == 1 and unused,
            0x4a...0x4c => pp == 1 and insn.vex_w == 0,
            0x60...0x63 => pp == 1 and unused and short,
            0xdf => pp == 1 and unused and short,
            else => true,
        },
        .one => false,
    };
}

// Constraints shared by the reference executor and decoded/JIT specialization.
// An optimized handler must not turn an architecturally invalid form into an op.
/// Mandatory prefixes of legacy SSE forms: an opcode whose forms are
/// defined for no prefix and 66 only (the MMX and SSE2 integer ops, the
/// packed logic ops, ...), for 66 only, or for no prefix only is #UD with
/// any other (F2 before F3 before 66, as execLegacy picks).
fn validLegacyPrefix(insn: Insn) bool {
    const pp: u2 = if (insn.p_f2) 3 else if (insn.p_f3) 2 else if (insn.p_66) 1 else 0;
    return switch (insn.map) {
        .of => switch (insn.op) {
            0x14, 0x15, 0x28, 0x29, 0x2b, 0x2e, 0x2f, 0x50, 0x54...0x57, 0xc6 => pp <= 1,
            0x60...0x6b, 0x6e, 0x71...0x76, 0xd1...0xd5, 0xd7...0xdf, 0xe0...0xe5, 0xe7...0xef, 0xf1...0xfe => pp <= 1,
            0x6c, 0x6d => pp == 1,
            else => true,
        },
        .of38 => switch (insn.op) {
            0x00...0x0b, 0x1c...0x1e => pp <= 1,
            0x10, 0x14, 0x15, 0x17, 0x20...0x25, 0x28...0x2b, 0x30...0x35, 0x37...0x41, 0xdb...0xdf => pp == 1,
            0xc8...0xcd => pp == 0,
            else => true,
        },
        .of3a => switch (insn.op) {
            0x0f => pp <= 1,
            0xcc => pp == 0,
            0x08...0x0e, 0x14...0x17, 0x20...0x22, 0x40...0x42, 0x44, 0x60...0x63, 0xdf => pp == 1,
            else => true,
        },
        else => true,
    };
}

pub fn validEncoding(insn: Insn) bool {
    if (insn.p_lock) {
        if (!insn.has_modrm or insn.isReg()) return false;
        const sub = (insn.modrm >> 3) & 7;
        return switch (insn.map) {
            .one => switch (insn.op) {
                0x00, 0x01, 0x08, 0x09, 0x10, 0x11, 0x18, 0x19, 0x20, 0x21, 0x28, 0x29, 0x30, 0x31, 0x86, 0x87 => true,
                0x80...0x83 => sub != 7,
                0xf6, 0xf7 => sub == 2 or sub == 3,
                0xfe, 0xff => sub <= 1,
                else => false,
            },
            .of => switch (insn.op) {
                0xab, 0xb0, 0xb1, 0xb3, 0xbb, 0xc0, 0xc1 => true,
                0xba => sub >= 5,
                0xc7 => sub == 1,
                else => false,
            },
            else => false,
        };
    }
    if (!insn.is_vex and !validLegacyPrefix(insn)) return false;
    if (insn.is_vex) {
        if (!validVexForm(insn)) return false;
        if (insn.map == .of and insn.op == 0xae) {
            const sub = (insn.modrm >> 3) & 7;
            return !insn.isReg() and (sub == 2 or sub == 3) and insn.vex_pp == 0 and insn.vex_l == 0 and insn.unusedVvvv();
        }
        if (insn.map == .of and insn.op == 0x77) return insn.vex_pp == 0 and insn.unusedVvvv();
        if (insn.map == .of38 and (insn.op == 0x0e or insn.op == 0x0f)) return insn.vex_pp == 1 and insn.unusedVvvv() and insn.vex_w == 0;
        if (insn.map == .of3a and (insn.op == 0x20 or insn.op == 0x21 or insn.op == 0x22)) return insn.vex_pp == 1 and insn.vex_l == 0;
    }
    return true;
}
