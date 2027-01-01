// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
//! Root of the kwemu library build (static archive + relocatable object).
//! The contract is include/kw_emu.h: the A64 C ABI is exported from
//! a64/run.zig and the x86 one (kw_x64_*) from x64/run.zig, both on top of
//! the MMU and block cache in emu/kwemu.zig. `zig build -Dkwemu-x86=false`
//! leaves the x86 one out.

comptime {
    @import("a64/run.zig").exportAbi();
    if (@import("kwemu_options").x86) @import("x64/run.zig").exportAbi();
}

/// Safety checks are compiled out in release builds; anything that still
/// panics just traps (no formatting, no imports from the embedding kernel).
pub const panic = @import("std").debug.no_panic;
