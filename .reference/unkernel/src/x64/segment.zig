// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
//! Linux user-mode GDT descriptors and architectural segment caches.
const c = @import("state.zig");

pub const Descriptor = struct { base: u64 = 0, limit: u32 = 0xffff_ffff, rights: u32 };

// The Linux user ABI's GDT: flat user code/data and three per-thread TLS
// descriptors. Kernel-only descriptors are inaccessible at CPL=3; no LDT is
// installed by this kernel. Rights retain the architectural descriptor bits.
pub fn descriptor(r: *const c.Regs, selector: u16) ?Descriptor {
    if ((selector & 4) != 0 or (selector & ~@as(u16, 3)) == 0) return null;
    const index = selector >> 3;
    switch (index) {
        4 => return .{ .rights = 0x00cf_fb00 },
        5 => return .{ .rights = 0x00cf_f300 },
        6 => return .{ .rights = 0x00af_fb00 },
        12...14 => {
            const slot = index - 12;
            const flags = r.tls_flags[slot];
            if ((flags & 0x8000_0000) == 0) return null;
            const contents = (flags >> 1) & 3;
            const kind: u32 = (contents << 2) | ((~flags >> 2) & 2) | 1;
            const rights: u32 = (kind << 8) | 0x7000 | ((~flags & 0x20) << 10) |
                ((flags & 0x40) << 14) | ((flags & 1) << 22) | ((flags & 0x10) << 19);
            const limit = r.tls_limit[slot] & 0xfffff;
            return .{ .rights = rights, .base = r.tls_base[slot], .limit = if ((flags & 0x10) != 0) (limit << 12) | 0xfff else limit };
        },
        else => return null,
    }
}

pub fn install(r: *c.Regs, index: u3, selector: u16, desc: ?Descriptor) void {
    switch (index) {
        0 => r.es = selector,
        1 => r.cs = selector,
        2 => r.ss = selector,
        3 => r.ds = selector,
        4 => r.fs = selector,
        5 => r.gs = selector,
        else => unreachable,
    }
    const base = if (desc) |d| d.base else 0;
    if (index < 4) r.seg_base[index] = @truncate(base) else if (index == 4) r.fs_base = base else r.gs_base = base;
    r.seg_limit[index] = if (desc) |d| d.limit else 0;
    r.seg_attr[index] = if (desc) |d| d.rights else 0;
    if (index == 1) r.is_compat = @intFromBool((desc.?.rights & 0x200000) == 0);
}

// Zero means success; failures encode vector and selector error code just as
// KW_EV_GPF does. This entry is also used by the kernel when it loads selectors.
pub fn load(r: *c.Regs, index: u3, selector: u16) u64 {
    if (index >= 6) return (@as(u64, 13) << 32);
    const null_selector = (selector & ~@as(u16, 3)) == 0;
    if (null_selector) {
        if (index == 1 or index == 2) return (@as(u64, 13) << 32);
        install(r, index, selector, null);
        return 0;
    }
    const desc = descriptor(r, selector) orelse return (@as(u64, 13) << 32) | (selector & 0xfffc);
    const code = (desc.rights & 0x800) != 0;
    const rw = (desc.rights & 0x200) != 0;
    if ((index == 1 and (!code or (selector & 3) != 3)) or (index == 2 and ((selector & 3) != 3 or code or !rw)) or (index != 1 and code and !rw))
        return (@as(u64, 13) << 32) | (selector & 0xfffc);
    if ((desc.rights & 0x8000) == 0) return (@as(u64, if (index == 2) 12 else 11) << 32) | (selector & 0xfffc);
    install(r, index, selector, desc);
    return 0;
}
