// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
const std = @import("std");

// The guest CPU is AArch64: src/a64 on top of the MMU, block cache and JIT
// core in src/emu and the shared types and softfloat in src/cpu.

/// AArch64 guests (static aarch64-linux-musl C, test/guest/a64/), run under kwemu's
/// kw_a64_run and under qemu-aarch64 by test/a64-test.mjs (outputs must match).
const a64_guests = [_][]const u8{
    "hello",
    "inttest",
    "simdmovetest",
    "cryptotest",
    "atomictest",
    "lsetest",
    "simdtest",
    "fptest",
    "simdfptest",
    "dottest",
    "fp16test",
    "flagmtest",
    "bench",
};
/// A64 builds of portable C guests outside test/guest/a64 (name, source).
const a64_ports = [_][2][]const u8{
    .{ "kbench", "test/guest/kbench.c" },
};
const x64_guests = [_][]const u8{
    "hello",
    "inttest",
    "x87test",
    "ssetest",
    "avxtest",
    "cryptotest",
    "atomictest",
    "edgetest",
    "isa-audit",
    "integer-audit",
    "fp-audit",
    "fault-audit",
    "rng-audit",
    "descriptor-audit",
    "control-audit",
    "x87-audit",
    "x87-fp-audit",
    "fpscalar",
    "intmem",
    "xstate-audit",
    "string-audit",
};
const i386_guests = [_][]const u8{
    "hello32",
    "ia32test",
};
pub fn build(b: *std.Build) void {
    const optimize = b.option(std.builtin.OptimizeMode, "optimize", "Optimization mode for the native library and harness (default: ReleaseFast)") orelse .ReleaseFast;
    const native = b.standardTargetOptions(.{});

    // ---- kwemu: the CPU core as a library for the real kernel -----------------
    // wasm64 relocatable object + static archive with the C ABI of
    // include/kw_emu.h. wasm features: memory64 plus what the kernel's C
    // objects (clang's generic cpu) need anyway: bulk memory, sign-ext,
    // nontrapping-fptoint and mutable globals. No threads/atomics/TLS,
    // unless -Dkwemu-atomics (below).
    const lib_optimize = b.option(std.builtin.OptimizeMode, "lib-optimize", "Optimization mode for libkwemu (default: ReleaseFast)") orelse .ReleaseFast;
    const stats = b.option(bool, "kwemu-stats", "kwemu: block-cache counters (kw_debug_stats export, printed by the harness; default: false)") orelse false;
    // JIT tier (src/emu/jitcore.zig, src/a64/jit): hot blocks are compiled to wasm through the
    // optional host imports unkernel.kw_host_jit_{caps,compile,free}. wasm64
    // only; off by default (the object then has no `unkernel` imports). The
    // tests build a JIT-enabled harness and unit-test module regardless.
    const jit = b.option(bool, "kwemu-jit", "kwemu: wasm JIT tier, needs the unkernel.kw_host_jit_* host imports (default: false)") orelse false;
    const jit_threshold = b.option(u32, "kwemu-jit-threshold", "kwemu: retired instructions in a block before it is compiled (default: 131072)") orelse 1 << 17;
    const jit_grow = b.option(u32, "kwemu-jit-grow", "kwemu: exits from a region towards a compiled block before it joins the region (default: 32768 per KiB of the region's module; 0 = never)") orelse 32768;
    const jit_chain_grow_shift = b.option(u32, "kwemu-jit-chain-grow-shift", "kwemu: exits that stay in compiled code count 2^-N towards region growth (default 0)") orelse 0;
    // wasm atomics in the wasm64 objects, so that a kernel linked with
    // --shared-memory (wasm-ld refuses objects without atomics and bulk
    // memory) can include kwemu. With them (core.smp) exclusives and LSE atomics
    // are atomic, a store-exclusive a compare-and-swap against the value the
    // load-exclusive read, and barriers full barriers, for an SMP kernel's
    // CPUs on one memory.
    const atomics = b.option(bool, "kwemu-atomics", "kwemu: build the wasm64 objects with the atomics feature, for a shared-memory kernel (default: false)") orelse false;
    // kw_run = the A64 reference loop (src/a64/run.zig runRef) instead of
    // the decoded-op tier: the oracle, for comparisons in the kernel.
    const a64_ref = b.option(bool, "kwemu-a64-ref", "kwemu: kw_run runs the A64 reference interpreter instead of the decoded-op tier (default: false)") orelse false;
    // Programs of the A64 tier's randomized block fuzz (src/a64/tier_tests.zig)
    // in `zig build test`, and the first seed.
    const a64_fuzz = b.option(u32, "kwemu-a64-fuzz", "kwemu: programs in the A64 tier-vs-reference block fuzz of zig build test (default: 0 = 300)") orelse 0;
    const a64_fuzz_seed = b.option(u64, "kwemu-a64-fuzz-seed", "kwemu: first seed of the A64 block fuzz (default: 1)") orelse 1;
    const cache_grow_after = b.option(u32, "kwemu-cache-grow-after", "kwemu, for tests: caches that can grow do so after this many compiles, whatever they dropped (default: 0 = never)") orelse 0;
    // The x86 random-instruction fuzz of zig build test-x64-unit (and
    // test-x64-fuzz): instructions, 0 for the default (20000), and its seed.
    const x64_fuzz = b.option(u32, "kwemu-x64-fuzz", "kwemu: instructions in the x86 random-instruction fuzz of zig build test-x64-unit (default: 0 = 20000)") orelse 0;
    const x64_fuzz_seed = b.option(u64, "kwemu-x64-fuzz-seed", "kwemu: seed of the x86 fuzz (default: 1)") orelse 1;
    // The x86 JIT fuzz (src/x64/jit/fuzz.zig) of zig build test-x64-unit and
    // test-x64-jit-fuzz: programs per run, 0 for the default (400), and the
    // first seed. Both reach the tests through the environment.
    const x64_jit_fuzz = b.option(u32, "kwemu-x64-jit-fuzz", "kwemu: programs in each run of the x86 JIT-vs-reference fuzz of zig build test-x64-unit and test-x64-jit-fuzz (default: 0 = 400)") orelse 0;
    const x64_jit_fuzz_seed = b.option(u64, "kwemu-x64-jit-fuzz-seed", "kwemu: first seed of the x86 JIT fuzz (default: 1)") orelse 1;
    // The x86 front end (src/x64, the kw_x64_* exports): off leaves it out
    // of libkwemu and its objects, for a kernel without CONFIG_WASM_X86.
    // The x86 harnesses need it, so install-x64 and test-x64 then fail.
    const x86 = b.option(bool, "kwemu-x86", "kwemu: include the x86-64/i386 front end (src/x64, kw_x64_*) in libkwemu (default: true)") orelse true;
    const kw_opts_mod = kwOptions(b, stats, jit, jit_threshold, jit_grow, jit_chain_grow_shift, cache_grow_after, a64_ref, a64_fuzz, a64_fuzz_seed, x64_fuzz, x64_fuzz_seed, x86);
    const kw_opts_jit_mod = if (jit) kw_opts_mod else kwOptions(b, stats, true, jit_threshold, jit_grow, jit_chain_grow_shift, cache_grow_after, a64_ref, a64_fuzz, a64_fuzz_seed, x64_fuzz, x64_fuzz_seed, x86);
    // Which guest ISA a test harness drives (the library has both front ends).
    const harness_a64 = harnessOptions(b, false);
    const harness_x64 = harnessOptions(b, true);
    const wasm64 = b.resolveTargetQuery(.{
        .cpu_arch = .wasm64,
        .os_tag = .freestanding,
        .cpu_model = .{ .explicit = &std.Target.wasm.cpu.mvp },
        .cpu_features_add = std.Target.wasm.featureSet(if (atomics)
            &.{ .bulk_memory, .sign_ext, .nontrapping_fptoint, .mutable_globals, .atomics }
        else
            &.{ .bulk_memory, .sign_ext, .nontrapping_fptoint, .mutable_globals }),
    });
    const kw_h_wasm = kwHeader(b, wasm64, lib_optimize);
    const kw_h_native = kwHeader(b, native, optimize);
    {
        const inventory = b.addExecutable(.{
            .name = "kwemu-x64-isa-audit",
            .root_module = b.createModule(.{
                .root_source_file = b.path("src/x64_isa_audit.zig"),
                .target = native,
                .optimize = .ReleaseSafe,
                .imports = &.{ .{ .name = "kw_h", .module = kw_h_native }, .{ .name = "kwemu_options", .module = kw_opts_mod } },
            }),
        });
        const run_inventory = b.addRunArtifact(inventory);
        b.step("install-isa-audit", "Install the offline x86 encoding audit runner").dependOn(&b.addInstallArtifact(inventory, .{}).step);
        if (b.args) |args| run_inventory.addArgs(args);
        b.step("isa-audit", "Audit independent x64/i386 encoding representatives from an Intel XED TSV").dependOn(&run_inventory.step);
    }
    const lib_wasm_mod = kwemuModule(b, wasm64, lib_optimize, kw_h_wasm, kw_opts_mod, stats);
    const lib_wasm = b.addLibrary(.{ .name = "kwemu", .linkage = .static, .root_module = lib_wasm_mod });
    // compiler-rt: the x86 front end's 128-bit and x87 arithmetic.
    lib_wasm.bundle_compiler_rt = x86;
    b.installArtifact(lib_wasm); // zig-out/lib/libkwemu.a
    const obj_wasm = b.addObject(.{ .name = "kwemu", .root_module = lib_wasm_mod });
    obj_wasm.bundle_compiler_rt = x86;
    b.getInstallStep().dependOn(&b.addInstallLibFile(obj_wasm.getEmittedBin(), "kwemu.o").step);
    b.getInstallStep().dependOn(&b.addInstallHeaderFile(b.path("include/kw_emu.h"), "kw_emu.h").step);
    const lib_native = b.addLibrary(.{ .name = "kwemu", .linkage = .static, .root_module = kwemuModule(b, native, optimize, kw_h_native, kw_opts_mod, stats) });
    b.getInstallStep().dependOn(&b.addInstallArtifact(lib_native, .{ .dest_dir = .{ .override = .{ .custom = "lib/native" } } }).step);

    // Test harness ("kernel" driving the C ABI only), native and wasm64,
    // the wasm64 one also with the JIT tier (test/a64-test.mjs runs it with
    // the JS host of test/kwemu-jit-host.mjs: it imports
    // unkernel.kw_host_jit_* and exports its function table): kwemu-harness
    // for A64 guests (zig build test), kwemu-x64-harness for x86 ones (zig
    // build test-x64).
    const lib_wasm_jit = if (jit) lib_wasm else b.addLibrary(.{
        .name = "kwemu-jit",
        .linkage = .static,
        .root_module = kwemuModule(b, wasm64, lib_optimize, kw_h_wasm, kw_opts_jit_mod, stats),
    });
    lib_wasm_jit.bundle_compiler_rt = x86;
    const hl: HarnessLibs = .{ .stats = stats, .native = native, .wasm64 = wasm64, .optimize = optimize, .lib_optimize = lib_optimize, .kw_h_native = kw_h_native, .kw_h_wasm = kw_h_wasm, .opts = kw_opts_mod, .opts_jit = kw_opts_jit_mod, .lib_native = lib_native, .lib_wasm = lib_wasm, .lib_wasm_jit = lib_wasm_jit };
    for (addHarnesses(b, hl, "kwemu-harness", harness_a64)) |h| b.installArtifact(h);
    const x64_install = b.step("install-x64", "Install the x86 test harnesses and guests (zig build test-x64 runs them)");
    if (x86) {
        for (addHarnesses(b, hl, "kwemu-x64-harness", harness_x64)) |h| x64_install.dependOn(&b.addInstallArtifact(h, .{}).step);
    } else {
        x64_install.dependOn(&b.addFail("the x86 harnesses need the x86 front end: drop -Dkwemu-x86=false").step);
    }
    // The object a kernel links with the JIT (kernel/build.sh's default), so
    // that test/a64-test.mjs can check its imports too.
    const obj_wasm_jit = if (jit) obj_wasm else b.addObject(.{ .name = "kwemu-jit", .root_module = kwemuModule(b, wasm64, lib_optimize, kw_h_wasm, kw_opts_jit_mod, stats) });
    obj_wasm_jit.bundle_compiler_rt = x86;
    b.getInstallStep().dependOn(&b.addInstallLibFile(obj_wasm_jit.getEmittedBin(), "kwemu-jit.o").step);

    // A64 guests: ARMv8.0-A (the generic cpu: FP and AdvSIMD, no LSE), no
    // auto-vectorization in the test code itself (libc is what it is).
    const a64_target = b.resolveTargetQuery(.{
        .cpu_arch = .aarch64,
        .os_tag = .linux,
        .abi = .musl,
        .cpu_model = .{ .explicit = &std.Target.aarch64.cpu.generic },
    });
    for (a64_guests) |name| addA64Guest(b, a64_target, name, b.fmt("test/guest/a64/{s}.c", .{name}));
    for (a64_ports) |p| addA64Guest(b, a64_target, p[0], p[1]);
    // x86 guests (test/x64-test.mjs compares them with this machine's CPU):
    // installed by install-x64 only.
    {
        const x64_target = b.resolveTargetQuery(.{
            .cpu_arch = .x86_64,
            .os_tag = .linux,
            .abi = .musl,
            .cpu_model = .{ .explicit = &std.Target.x86.cpu.x86_64_v3 },
            .cpu_features_add = std.Target.x86.featureSet(&.{ .aes, .sha, .pclmul, .rdrnd, .rdseed, .fsgsbase, .xsaveopt, .xsavec }),
        });
        for (x64_guests) |name| addX64Guest(b, x64_install, x64_target, "x64", name, b.fmt("test/guest/x64/{s}.c", .{name}));
        addX64Guest(b, x64_install, x64_target, "x64", "kbench", "test/guest/kbench.c");
        addEd25519Guest(b, x64_install, x64_target, "x64");
        const i386_target = b.resolveTargetQuery(.{
            .cpu_arch = .x86,
            .os_tag = .linux,
            .abi = .musl,
            .cpu_model = .{ .explicit = &std.Target.x86.cpu.i686 },
            .cpu_features_add = std.Target.x86.featureSet(&.{ .sse, .sse2, .sse3, .ssse3, .sse4_1, .sse4_2, .avx, .avx2, .fma, .f16c, .bmi, .bmi2, .aes, .sha, .pclmul, .popcnt, .lzcnt, .movbe, .xsave, .xsaveopt, .xsavec }),
        });
        for (i386_guests) |name| addX64Guest(b, x64_install, i386_target, "i386", name, b.fmt("test/guest/i386/{s}.c", .{name}));
        addX64Guest(b, x64_install, i386_target, "i386", "kbench", "test/guest/kbench.c");
        addX64Guest(b, x64_install, i386_target, "i386", "isa-audit", "test/guest/x64/isa-audit.c");
        addX64Guest(b, x64_install, i386_target, "i386", "fp-audit", "test/guest/x64/fp-audit.c");
        addX64Guest(b, x64_install, i386_target, "i386", "fpscalar", "test/guest/x64/fpscalar.c");
        addX64Guest(b, x64_install, i386_target, "i386", "rng-audit", "test/guest/x64/rng-audit.c");
        addX64Guest(b, x64_install, i386_target, "i386", "descriptor-audit", "test/guest/x64/descriptor-audit.c");
        addX64Guest(b, x64_install, i386_target, "i386", "x87-audit", "test/guest/x64/x87-audit.c");
        addX64Guest(b, x64_install, i386_target, "i386", "fault-audit32", "test/guest/x64/fault-audit32.c");
        addX64Guest(b, x64_install, i386_target, "i386", "control-audit", "test/guest/x64/control-audit.c");
        addX64Guest(b, x64_install, i386_target, "i386", "x87-fp-audit", "test/guest/x64/x87-fp-audit.c");
        addX64Guest(b, x64_install, i386_target, "i386", "xstate-audit", "test/guest/x64/xstate-audit.c");
        addX64Guest(b, x64_install, i386_target, "i386", "integer-audit", "test/guest/x64/integer-audit.c");
        addX64Guest(b, x64_install, i386_target, "i386", "string-audit", "test/guest/x64/string-audit.c");
        addEd25519Guest(b, x64_install, i386_target, "i386");
    }

    // A64 coverage classifier (test/a64-coverage.mjs): which raw words the
    // interpreter rejects as ILLEGAL, and the group each one is routed to.
    {
        const a64_classify = b.addExecutable(.{
            .name = "kwemu-a64-classify",
            .root_module = b.createModule(.{
                .root_source_file = b.path("src/a64_classify.zig"),
                .target = native,
                .optimize = optimize,
                .imports = &.{ .{ .name = "kw_h", .module = kw_h_native }, .{ .name = "kwemu_options", .module = kw_opts_mod } },
            }),
        });
        b.installArtifact(a64_classify);
    }

    // ---- tests -------------------------------------------------------------------
    // A64 guests under kwemu (native and wasm64) against qemu-aarch64 (the
    // comparison is skipped, with a note, without qemu-aarch64 on PATH).
    const a64_e2e = b.addSystemCommand(&.{"node"});
    a64_e2e.addFileArg(b.path("test/a64-test.mjs"));
    a64_e2e.addArg(b.getInstallPath(.prefix, ""));
    a64_e2e.step.dependOn(b.getInstallStep());
    a64_e2e.has_side_effects = true;
    const unit_a64 = b.addTest(.{
        .name = "a64-unit",
        .root_module = b.createModule(.{
            .root_source_file = b.path("src/tests_a64.zig"),
            .target = native,
            // ReleaseSafe: the tier's block fuzz runs millions of
            // instructions on two machines; safety checks stay on.
            .optimize = .ReleaseSafe,
            .imports = &.{ .{ .name = "kw_h", .module = kw_h_native }, .{ .name = "kwemu_options", .module = kw_opts_mod } },
        }),
    });
    // The A64 unit tests that run code (the tier's and the JIT's) again as
    // wasm64 with the JIT tier, against an eager JS JIT host
    // (test/kwemu-unit-wasm.mjs): every block compiles on its first entry.
    const unit_a64_wasm = b.addTest(.{
        .name = "a64-unit-jit",
        .root_module = b.createModule(.{
            .root_source_file = b.path("src/tests_a64_wasm.zig"),
            .target = wasm64,
            .optimize = .ReleaseSafe,
            .single_threaded = true,
            .imports = &.{ .{ .name = "kw_h", .module = kw_h_wasm }, .{ .name = "kwemu_options", .module = kw_opts_jit_mod } },
        }),
        .test_runner = .{ .path = b.path("src/test_runner_wasm.zig"), .mode = .simple },
        // Only these: the rest (softfloat, AdvSIMD primitives) is pulled in
        // through imports and does not depend on the JIT.
        .filters = &.{ "a64 tier", "a64 jit" },
    });
    unit_a64_wasm.entry = .disabled;
    unit_a64_wasm.rdynamic = true;
    unit_a64_wasm.export_table = true;
    const unit_a64_wasm_run = b.addSystemCommand(&.{"node"});
    unit_a64_wasm_run.addFileArg(b.path("test/kwemu-unit-wasm.mjs"));
    unit_a64_wasm_run.addFileArg(unit_a64_wasm.getEmittedBin());
    unit_a64_wasm_run.addArgs(&.{ "--name", "a64" });
    unit_a64_wasm_run.has_side_effects = true;
    // Again with a host that offers no SIMD (jitcore.zig cap_simd): the
    // i64 register locals and generic calls instead of v128 code.
    const unit_a64_wasm_nosimd = b.addSystemCommand(&.{"node"});
    unit_a64_wasm_nosimd.addFileArg(b.path("test/kwemu-unit-wasm.mjs"));
    unit_a64_wasm_nosimd.addFileArg(unit_a64_wasm.getEmittedBin());
    unit_a64_wasm_nosimd.addArgs(&.{ "--name", "a64-nosimd" });
    unit_a64_wasm_nosimd.setEnvironmentVariable("KWEMU_JIT_SIMD", "0");
    unit_a64_wasm_nosimd.has_side_effects = true;
    // And with SIMD but no fused multiply-adds (jitcore.zig cap_fma; Safari,
    // or an x86-64 without FMA3): the FMA paths that need no relaxed SIMD.
    const unit_a64_wasm_nofma = b.addSystemCommand(&.{"node"});
    unit_a64_wasm_nofma.addFileArg(b.path("test/kwemu-unit-wasm.mjs"));
    unit_a64_wasm_nofma.addFileArg(unit_a64_wasm.getEmittedBin());
    unit_a64_wasm_nofma.addArgs(&.{ "--name", "a64-nofma" });
    unit_a64_wasm_nofma.setEnvironmentVariable("KWEMU_JIT_FMA", "0");
    unit_a64_wasm_nofma.has_side_effects = true;
    // Again with regions in module format v2 and chaining between modules
    // (jitcore.zig cap_v2, cap_chain), with tail calls and, for v2, without.
    const unit_a64_wasm_v2 = b.addSystemCommand(&.{"node"});
    unit_a64_wasm_v2.addFileArg(b.path("test/kwemu-unit-wasm.mjs"));
    unit_a64_wasm_v2.addFileArg(unit_a64_wasm.getEmittedBin());
    unit_a64_wasm_v2.addArgs(&.{ "--name", "a64-v2" });
    unit_a64_wasm_v2.setEnvironmentVariable("KWEMU_JIT_V2", "1");
    unit_a64_wasm_v2.setEnvironmentVariable("KWEMU_JIT_CHAIN", "1");
    unit_a64_wasm_v2.has_side_effects = true;
    const unit_a64_wasm_v2nt = b.addSystemCommand(&.{"node"});
    unit_a64_wasm_v2nt.addFileArg(b.path("test/kwemu-unit-wasm.mjs"));
    unit_a64_wasm_v2nt.addFileArg(unit_a64_wasm.getEmittedBin());
    unit_a64_wasm_v2nt.addArgs(&.{ "--name", "a64-v2-notail" });
    unit_a64_wasm_v2nt.setEnvironmentVariable("KWEMU_JIT_V2", "1");
    unit_a64_wasm_v2nt.setEnvironmentVariable("KWEMU_JIT_TAIL", "0");
    unit_a64_wasm_v2nt.has_side_effects = true;
    // And as jit.ts runs it by default: one-function regions with chaining.
    const unit_a64_wasm_chain = b.addSystemCommand(&.{"node"});
    unit_a64_wasm_chain.addFileArg(b.path("test/kwemu-unit-wasm.mjs"));
    unit_a64_wasm_chain.addFileArg(unit_a64_wasm.getEmittedBin());
    unit_a64_wasm_chain.addArgs(&.{ "--name", "a64-chain" });
    unit_a64_wasm_chain.setEnvironmentVariable("KWEMU_JIT_CHAIN", "1");
    unit_a64_wasm_chain.has_side_effects = true;
    // WebKit uses the v1 loop instead of tail calls across instances.
    const unit_a64_wasm_loop = b.addSystemCommand(&.{"node"});
    unit_a64_wasm_loop.addFileArg(b.path("test/kwemu-unit-wasm.mjs"));
    unit_a64_wasm_loop.addFileArg(unit_a64_wasm.getEmittedBin());
    unit_a64_wasm_loop.addArgs(&.{ "--name", "a64-loop" });
    unit_a64_wasm_loop.setEnvironmentVariable("KWEMU_JIT_V2", "0");
    unit_a64_wasm_loop.setEnvironmentVariable("KWEMU_JIT_CHAIN", "1");
    unit_a64_wasm_loop.setEnvironmentVariable("KWEMU_JIT_TAIL", "0");
    unit_a64_wasm_loop.has_side_effects = true;
    const test_step = b.step("test", "Run the A64 unit tests (native, and wasm64 with the JIT) and the A64 guests (native, wasm64, wasm64 with the JIT) against qemu-aarch64");
    const test_a64_units = b.step("test-a64-unit", "Run the native and Wasm A64 unit tests, with and without host SIMD");
    const unit_a64_run = b.addRunArtifact(unit_a64);
    test_step.dependOn(&unit_a64_run.step);
    test_step.dependOn(&unit_a64_wasm_run.step);
    test_step.dependOn(&unit_a64_wasm_nosimd.step);
    test_step.dependOn(&unit_a64_wasm_nofma.step);
    test_step.dependOn(&unit_a64_wasm_v2.step);
    test_step.dependOn(&unit_a64_wasm_v2nt.step);
    test_step.dependOn(&unit_a64_wasm_chain.step);
    test_a64_units.dependOn(&unit_a64_run.step);
    test_a64_units.dependOn(&unit_a64_wasm_run.step);
    test_a64_units.dependOn(&unit_a64_wasm_nosimd.step);
    test_a64_units.dependOn(&unit_a64_wasm_nofma.step);
    test_a64_units.dependOn(&unit_a64_wasm_v2.step);
    test_a64_units.dependOn(&unit_a64_wasm_v2nt.step);
    test_a64_units.dependOn(&unit_a64_wasm_chain.step);
    test_a64_units.dependOn(&unit_a64_wasm_loop.step);
    test_step.dependOn(&unit_a64_wasm_loop.step);
    test_step.dependOn(&a64_e2e.step);
    // x86-64 and i386: unit tests, and the guests under kwemu against this
    // machine's CPU (an x86 host).
    const test_x64_step = b.step("test-x64", "Run the x86 unit tests (native, and wasm64 with the JIT) and the x86-64/i386 guests against this x86 machine's CPU");
    const test_x64_units = b.step("test-x64-unit", "Run the native and Wasm x86 unit tests, with and without host SIMD");
    test_x64_step.dependOn(test_x64_units);
    {
        const unit_x64 = b.addTest(.{
            .name = "x64-unit",
            .root_module = b.createModule(.{
                .root_source_file = b.path("src/tests_x64.zig"),
                .target = native,
                .optimize = .ReleaseSafe,
                .imports = &.{ .{ .name = "kw_h", .module = kw_h_native }, .{ .name = "kwemu_options", .module = kw_opts_mod } },
            }),
        });
        const unit_x64_wasm = b.addTest(.{
            .name = "x64-unit-jit",
            .root_module = b.createModule(.{
                .root_source_file = b.path("src/tests_x64_wasm.zig"),
                .target = wasm64,
                .optimize = .ReleaseSafe,
                .single_threaded = true,
                .imports = &.{ .{ .name = "kw_h", .module = kw_h_wasm }, .{ .name = "kwemu_options", .module = kw_opts_jit_mod } },
            }),
            .test_runner = .{ .path = b.path("src/test_runner_wasm.zig"), .mode = .simple },
            .filters = &.{"x64 jit"},
        });
        unit_x64_wasm.entry = .disabled;
        unit_x64_wasm.rdynamic = true;
        unit_x64_wasm.export_table = true;
        // The JIT fuzz alone.
        const fuzz_x64_wasm = b.addTest(.{
            .name = "x64-jit-fuzz",
            .root_module = unit_x64_wasm.root_module,
            .test_runner = .{ .path = b.path("src/test_runner_wasm.zig"), .mode = .simple },
            .filters = &.{"x64 jit fuzz"},
        });
        fuzz_x64_wasm.entry = .disabled;
        fuzz_x64_wasm.rdynamic = true;
        fuzz_x64_wasm.export_table = true;
        const fuzz_x64_step = b.step("test-x64-jit-fuzz", "Run the x86 JIT-vs-reference fuzz in every host variant (-Dkwemu-x64-jit-fuzz=N programs each, -Dkwemu-x64-jit-fuzz-seed=S)");
        for ([_][]const u8{ "", "chain", "loop", "v2", "v2-notail" }) |format| {
            for ([_][]const u8{ "", "nosimd", "nofma" }) |without| {
                for ([_]bool{ false, true }) |fuzz| {
                    const nofma = std.mem.eql(u8, without, "nofma");
                    // FMA3 does not depend on the module format.
                    if (nofma and (format.len != 0 or !fuzz)) continue;
                    const run = b.addSystemCommand(&.{"node"});
                    run.addFileArg(b.path("test/kwemu-unit-wasm.mjs"));
                    run.addFileArg((if (fuzz) fuzz_x64_wasm else unit_x64_wasm).getEmittedBin());
                    run.addArgs(&.{ "--name", b.fmt("x64{s}{s}{s}{s}", .{ if (format.len != 0) "-" else "", format, if (without.len != 0) "-" else "", without }) });
                    if (format.len != 0) run.setEnvironmentVariable("KWEMU_JIT_CHAIN", "1");
                    if (std.mem.startsWith(u8, format, "v2")) run.setEnvironmentVariable("KWEMU_JIT_V2", "1");
                    if (std.mem.eql(u8, format, "loop") or std.mem.eql(u8, format, "v2-notail")) run.setEnvironmentVariable("KWEMU_JIT_TAIL", "0");
                    if (std.mem.eql(u8, without, "nosimd")) run.setEnvironmentVariable("KWEMU_JIT_SIMD", "0");
                    if (nofma) run.setEnvironmentVariable("KWEMU_JIT_FMA", "0");
                    run.setEnvironmentVariable("KWEMU_X64_JIT_FUZZ", b.fmt("{d}", .{x64_jit_fuzz}));
                    run.setEnvironmentVariable("KWEMU_X64_JIT_FUZZ_SEED", b.fmt("{d}", .{x64_jit_fuzz_seed}));
                    run.has_side_effects = true;
                    if (fuzz) fuzz_x64_step.dependOn(&run.step);
                    if (!fuzz or nofma) test_x64_units.dependOn(&run.step);
                }
            }
        }
        const x64_e2e = b.addSystemCommand(&.{"node"});
        x64_e2e.addFileArg(b.path("test/x64-test.mjs"));
        x64_e2e.addArg(b.getInstallPath(.prefix, ""));
        x64_e2e.step.dependOn(b.getInstallStep());
        x64_e2e.step.dependOn(x64_install);
        x64_e2e.has_side_effects = true;
        const unit_x64_run = b.addRunArtifact(unit_x64);
        unit_x64_run.setEnvironmentVariable("KWEMU_X64_JIT_FUZZ", b.fmt("{d}", .{x64_jit_fuzz}));
        unit_x64_run.setEnvironmentVariable("KWEMU_X64_JIT_FUZZ_SEED", b.fmt("{d}", .{x64_jit_fuzz_seed}));
        test_x64_units.dependOn(&unit_x64_run.step);
        // The fuzz alone, with safety checks (ReleaseSafe).
        const fuzz_x64 = b.addTest(.{ .name = "x64-fuzz", .root_module = unit_x64.root_module, .filters = &.{"x64 fuzz"} });
        b.step("test-x64-fuzz", "Run the x86 random-instruction fuzz with safety checks (-Dkwemu-x64-fuzz=N, -Dkwemu-x64-fuzz-seed=S)").dependOn(&b.addRunArtifact(fuzz_x64).step);
        test_x64_step.dependOn(&x64_e2e.step);
    }
}

fn kwOptions(b: *std.Build, stats: bool, jit: bool, jit_threshold: u32, jit_grow: u32, jit_chain_grow_shift: u32, cache_grow_after: u32, a64_ref: bool, a64_fuzz: u32, a64_fuzz_seed: u64, x64_fuzz: u32, x64_fuzz_seed: u64, x86: bool) *std.Build.Module {
    const o = b.addOptions();
    o.addOption(bool, "x86", x86);
    o.addOption(bool, "a64_ref", a64_ref);
    o.addOption(u32, "a64_fuzz", a64_fuzz);
    o.addOption(u64, "a64_fuzz_seed", a64_fuzz_seed);
    o.addOption(u32, "x64_fuzz", x64_fuzz);
    o.addOption(u64, "x64_fuzz_seed", x64_fuzz_seed);
    o.addOption(bool, "stats", stats);
    o.addOption(bool, "jit", jit);
    o.addOption(u32, "jit_threshold", jit_threshold);
    o.addOption(u32, "jit_grow", jit_grow);
    o.addOption(u32, "cache_grow_after", cache_grow_after);
    o.addOption(u32, "jit_chain_grow_shift", jit_chain_grow_shift);
    return o.createModule();
}

fn harnessOptions(b: *std.Build, x64: bool) *std.Build.Module {
    const o = b.addOptions();
    o.addOption(bool, "x64", x64);
    return o.createModule();
}

const HarnessLibs = struct {
    stats: bool,
    native: std.Build.ResolvedTarget,
    wasm64: std.Build.ResolvedTarget,
    optimize: std.builtin.OptimizeMode,
    lib_optimize: std.builtin.OptimizeMode,
    kw_h_native: *std.Build.Module,
    kw_h_wasm: *std.Build.Module,
    opts: *std.Build.Module,
    opts_jit: *std.Build.Module,
    lib_native: *std.Build.Step.Compile,
    lib_wasm: *std.Build.Step.Compile,
    lib_wasm_jit: *std.Build.Step.Compile,
};

/// NAME (native), NAME.wasm and NAME-jit.wasm.
fn addHarnesses(b: *std.Build, l: HarnessLibs, name: []const u8, which: *std.Build.Module) [3]*std.Build.Step.Compile {
    const harness_native = b.addExecutable(.{
        .name = name,
        .root_module = b.createModule(.{
            .root_source_file = b.path("src/emu/harness_native.zig"),
            .target = l.native,
            .optimize = l.optimize,
            .imports = &.{ .{ .name = "kw_h", .module = l.kw_h_native }, .{ .name = "kwemu_options", .module = l.opts }, .{ .name = "harness_options", .module = which } },
        }),
    });
    harness_native.root_module.linkLibrary(l.lib_native);
    const harness_wasm = b.addExecutable(.{
        .name = name,
        .root_module = b.createModule(.{
            .root_source_file = b.path("src/emu/harness_wasm.zig"),
            .target = l.wasm64,
            .optimize = l.lib_optimize,
            .strip = l.lib_optimize != .Debug and !l.stats,
            .imports = &.{ .{ .name = "kw_h", .module = l.kw_h_wasm }, .{ .name = "kwemu_options", .module = l.opts }, .{ .name = "harness_options", .module = which } },
        }),
    });
    harness_wasm.entry = .disabled;
    harness_wasm.rdynamic = true;
    harness_wasm.root_module.linkLibrary(l.lib_wasm);
    const harness_jit = b.addExecutable(.{
        .name = b.fmt("{s}-jit", .{name}),
        .root_module = b.createModule(.{
            .root_source_file = b.path("src/emu/harness_wasm.zig"),
            .target = l.wasm64,
            .optimize = l.lib_optimize,
            .strip = l.lib_optimize != .Debug and !l.stats,
            .imports = &.{ .{ .name = "kw_h", .module = l.kw_h_wasm }, .{ .name = "kwemu_options", .module = l.opts_jit }, .{ .name = "harness_options", .module = which } },
        }),
    });
    harness_jit.entry = .disabled;
    harness_jit.rdynamic = true;
    harness_jit.export_table = true;
    harness_jit.root_module.linkLibrary(l.lib_wasm_jit);
    return .{ harness_native, harness_wasm, harness_jit };
}

fn kwHeader(b: *std.Build, target: std.Build.ResolvedTarget, optimize: std.builtin.OptimizeMode) *std.Build.Module {
    const tc = b.addTranslateC(.{
        .root_source_file = b.path("include/kw_emu.h"),
        .target = target,
        .optimize = optimize,
        .link_libc = false,
    });
    return tc.createModule();
}

fn kwemuModule(b: *std.Build, target: std.Build.ResolvedTarget, optimize: std.builtin.OptimizeMode, kw_h: *std.Build.Module, opts: *std.Build.Module, stats: bool) *std.Build.Module {
    return b.createModule(.{
        .root_source_file = b.path("src/libkwemu.zig"),
        .target = target,
        .optimize = optimize,
        .single_threaded = true,
        .stack_protector = false,
        .strip = optimize != .Debug and !stats,
        .imports = &.{ .{ .name = "kw_h", .module = kw_h }, .{ .name = "kwemu_options", .module = opts } },
    });
}

fn addA64Guest(b: *std.Build, target: std.Build.ResolvedTarget, name: []const u8, src: []const u8) void {
    const mod = b.createModule(.{ .target = target, .optimize = .ReleaseFast, .link_libc = true });
    mod.addCSourceFile(.{ .file = b.path(src), .flags = &.{ "-std=gnu11", "-Wall", "-fno-vectorize", "-fno-slp-vectorize" } });
    mod.linkSystemLibrary("m", .{});
    const exe = b.addExecutable(.{ .name = b.fmt("a64-{s}", .{name}), .root_module = mod, .linkage = .static });
    installGuest(b, exe, b.fmt("a64/{s}", .{name}));
}

fn addX64Guest(b: *std.Build, step: *std.Build.Step, target: std.Build.ResolvedTarget, dir: []const u8, name: []const u8, src: []const u8) void {
    const mod = b.createModule(.{ .target = target, .optimize = .ReleaseFast, .link_libc = true });
    mod.addCSourceFile(.{ .file = b.path(src), .flags = &.{ "-std=gnu11", "-Wall", "-fno-vectorize", "-fno-slp-vectorize" } });
    mod.linkSystemLibrary("m", .{});
    const exe = b.addExecutable(.{ .name = b.fmt("{s}-{s}", .{ dir, name }), .root_module = mod, .linkage = .static });
    installGuestTo(b, step, exe, b.fmt("{s}/{s}", .{ dir, name }));
}

fn addEd25519Guest(b: *std.Build, step: *std.Build.Step, target: std.Build.ResolvedTarget, dir: []const u8) void {
    const mod = b.createModule(.{
        .root_source_file = b.path("test/guest/x64/ed25519test.zig"),
        .target = target,
        .optimize = .ReleaseFast,
    });
    const exe = b.addExecutable(.{ .name = b.fmt("{s}-ed25519test", .{dir}), .root_module = mod });
    installGuestTo(b, step, exe, b.fmt("{s}/ed25519test", .{dir}));
}

fn installGuest(b: *std.Build, exe: *std.Build.Step.Compile, name: []const u8) void {
    installGuestTo(b, b.getInstallStep(), exe, name);
}

fn installGuestTo(b: *std.Build, step: *std.Build.Step, exe: *std.Build.Step.Compile, name: []const u8) void {
    const inst = b.addInstallArtifact(exe, .{
        .dest_dir = .{ .override = .{ .custom = "guest" } },
        .dest_sub_path = b.fmt("{s}.elf", .{name}),
    });
    step.dependOn(&inst.step);
}
