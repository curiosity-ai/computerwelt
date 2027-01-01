// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
const jit_tests = @import("x64/jit/tests.zig");
const jit_fuzz = @import("x64/jit/fuzz.zig");

export fn kwemu_test_compile_hook() void {
    jit_tests.compileHook();
}

/// `n` programs from seed `seed` in the JIT fuzz (n = 0: the default).
export fn kwemu_test_fuzz(n: u64, seed: u64) void {
    jit_fuzz.programs = n;
    jit_fuzz.first_seed = seed;
}

/// The JIT fuzz's running program, for a host that sees a trap: its seed and
/// number of instructions, the flags of the ones to leave out, and a dump.
export fn kwemu_test_fuzz_seed() u64 {
    return jit_fuzz.current_seed;
}
export fn kwemu_test_fuzz_insns() u32 {
    return jit_fuzz.insnCount();
}
export fn kwemu_test_fuzz_nops() [*]bool {
    return &jit_fuzz.nops;
}
export fn kwemu_test_fuzz_print() void {
    jit_fuzz.printProgram();
}

test {
    _ = @import("tests_x64_interp.zig");
    _ = @import("x64/jit/emit.zig");
    _ = jit_tests;
    _ = jit_fuzz;
    _ = @import("x64/jit/tests_vec.zig");
    _ = @import("x64/jit/tests_mmx.zig");
    _ = @import("x64/jit/tests_fp.zig");
    _ = @import("x64/jit/tests_x87.zig");
    _ = @import("x64/jit/tests_int.zig");
    _ = @import("x64/jit/tests_string.zig");
    _ = @import("x64/jit/tests_vecf.zig");
    _ = @import("x64/jit/tests_vech.zig");
    _ = @import("x64/jit/tests_xstate.zig");
    _ = @import("x64/jit/tests_fpmem.zig");
    _ = @import("emu/kwemu.zig");
}
