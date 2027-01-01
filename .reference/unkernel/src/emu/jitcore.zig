// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
//! kwemu JIT tier, the ISA-neutral core (optional: `-Dkwemu-jit`, wasm64
//! builds only). The ISA's emitter (A64: src/a64/jit/emit.zig)
//! instantiates `Jit(I)` with its ISA hooks `I` (see `Jit`), as
//! kwemu.Cpu.lookupIn does for the block cache.
//!
//! Hot decoded blocks (see `Block` in kwemu.zig) are translated into small
//! wasm modules that the host compiles and installs into a slot of the
//! module's function table; `run` then enters a block through
//! `call_indirect` instead of interpreting its ops. Everything the JIT knows
//! comes from the decoded ops, so the existing block-cache rules (tgen
//! check, revalidation, SMC tracking) decide when compiled code may run.
//!
//! Host imports (wasm import module "unkernel"; only referenced when the
//! JIT is compiled in, so the default object has no such imports):
//!   kw_host_jit_caps() -> u32
//!       bit 0: JIT available; bit 1: the memory is 32-bit (memory64-lowered
//!       module: the generated code imports a 32-bit memory and wraps every
//!       address); bit 2: eager (compile on the first entry; tests);
//!       bit 3: the memory is shared (the generated code declares its
//!       import shared, with the largest maximum of its type); bit 4: the
//!       host also offers the kernel's function table as env.table, which a
//!       module may import to call kwemu functions (`Emit.callTable`).
//!       Bits 5..10: SIMD, fused multiply-add, cheap tail calls, module
//!       format v2, chaining, signed and unsigned wide multiply.
//!       Called by kw_cpu_init (and kw_host_reset).
//!   kw_host_jit_compile(ptr, len, slot: u32, flags: u32) -> i32
//!       Compile the `len` bytes at `ptr` (a module importing env.memory,
//!       and env.table where bit 4 of the caps says so, and exporting
//!       function "f") and install "f" into table slot `slot`.
//!       0 = installed, < 0 = failed (the slot is left as it was), > 0 =
//!       installed, and the host's compiles cost so much that the compile
//!       threshold should be the built-in one times 2^(result - 1), at most
//!       2^`max_cost_shift` (`costShift`; 1 = the built-in one again). flags
//!       bit 0 (`compile_warm`): f(x, 0, irqp, jl) returns 0 at once, so the
//!       host may call it to make a lazy engine compile f inside the call.
//!   kw_host_jit_free(slot: u32)
//!       Put the slot's original function back and drop the module.
//!
//! Slots: kwemu owns `npool_max` stub functions; their table indices are the
//! slots. A stub returns "handed back at op 0", so a slot whose code is not
//! installed is harmless. The table never grows.
//!
//! Generated function: f(x, cpu, irqp, jl: i64) -> i64, where x = &regs.x
//! (x[32] is pc in struct kw_regs), irqp = cpu->irq_pending or a zero word, jl =
//! budget for extra self-loop iterations and region members (`run` has
//! already charged the first pass). It returns (jl_left << 8) | code:
//!   0..63    handed back before op k (not executed), registers written back;
//!   64..127  done: the terminator retired (or a stop), pc in x[32];
//!   128 + k  side exit taken at op k, pc in x[32].
//! Guest registers live in wasm locals (loaded on entry, written back at the
//! single exit). Loads and stores inline the data-TLB fast path (`tlbCheck`);
//! a miss (fault, straddle, store into a page holding code, ...) hands the op
//! back to the interpreter. The code depends only on pc and the raw
//! instruction bits (via the ops), never on host addresses (but its CPU's,
//! `tlbAt`, `cpuAddr`) or generations, so a block that is revalidated keeps
//! its slot.
//!
//! A module may hold a region of several blocks, also of several pages (see
//! "regions" below); the code then refers to the block it left from, which
//! it names in cpu.jit.cur (`lastBlock`), and it returns "done" instead of a
//! side exit (having refunded the rest of that block itself).

const std = @import("std");
const builtin = @import("builtin");
const options = @import("kwemu_options");
const kwemu = @import("kwemu.zig");
const core = @import("../cpu/core.zig");
const Cpu = kwemu.Cpu;
const Block = kwemu.Block;

pub const enabled = options.jit and builtin.cpu.arch == .wasm64;

/// Pool entries of the default `struct kw_cpu`, and the most a larger one has
/// (kwemu.zig `Layout`): kwemu owns that many table slots (stub functions).
pub const npool_default: u32 = 1024;
pub const npool_max = kwemu.Layout.of(kwemu.cpu_size_max).npool;
/// 2-way set-associative transfer cache for chained inter-module exits (`chainOut`).
pub const xfer_sets = 1024;
pub const xfer_ways = 2;
pub const xfer_n = xfer_sets * xfer_ways;
const xfer_log_cap = 256;
pub const Xfer = extern struct {
    /// The target block's pc, x86 blocks' with `xfer_x86` flipped.
    pc: u64,
    /// bits 0..23: target Block offset from cpu; bits 24..31: ninsn;
    /// bits 32..43: pool slot index; bits 44..47: the block's member index
    /// in that slot's region; bits 48..63: wasm table index.
    info: u64,
};
/// Module emit buffer.
pub const buf_size = 32 * 1024;
/// Tests only: the bytes of the buffer a module may fill, so that small
/// blocks and regions are cut as large ones are.
pub var test_buf_limit: usize = buf_size;
inline fn bufLimit() usize {
    return if (builtin.is_test) test_buf_limit else buf_size;
}
/// Room for the emission state (`Jit(I).Emit`, the ISA's `EmitExt` with its
/// planner scratch included), which lives in the CPU rather than on the
/// kernel stack (16 KiB, no guard).
pub const emit_size = 8 * 1024;
/// Largest `jl` passed in (keeps `jl << 8` in 63 bits).
pub const max_jl: u64 = (1 << 55) - 1;
/// Result codes (low 8 bits of `enter`'s result): below code_done, op k
/// was handed back; code_done up to code_side, the pass is done and `run`
/// refunds nothing; from code_side, a side exit at op code - code_side.
/// The done codes say why (only statistics look at that): the terminator
/// left (code_done), a region's side exit left (code_done_side, the region
/// already refunded the rest of its member), or a budget, interrupt or
/// member check stopped the code at a block's start (code_done_stop).
/// code_syscall is done too, but `run` does not go on: the block's last
/// instruction was a system call (A64 SVC), which retired with it, pc is
/// past it, and `run` returns the ISA's syscall event. Compiled code
/// chains only the done codes below it (`chainOut`; x86 only those below
/// code_done_stop); statistics count it as a direct terminator.
/// code_retry: nothing of the block at pc ran, and
/// `run` enters that block's own module again at once, with no interrupt
/// or epoch check (an ISA's exit to fill the TLB before a self-loop's pass,
/// A64 mem.zig `loopHead`): nobody sees the state stored there.
pub const code_done = 64;
pub const code_done_side = code_done + 1;
pub const code_done_stop = code_done + 2;
pub const code_syscall = code_done + 3;
pub const code_retry = code_done + 4;
/// Internal to enter: chainOut has charged the next block and set cur_slot.
const code_chain = code_retry + 1;
pub const code_side = 128;

pub const cap_available: u32 = 1;
pub const cap_mem32: u32 = 2;
pub const cap_eager: u32 = 4;
pub const cap_shared: u32 = 8;
pub const cap_table: u32 = 16;
/// The engine compiles fixed-width SIMD (v128 locals and instructions):
/// the ISA may emit them (A64: V registers in v128 locals, AdvSIMD and
/// crypto translated inline). A host sets it only after validating a module
/// with SIMD instructions (V8 on x86-64 needs SSE4.1).
pub const cap_simd: u32 = 32;
/// The engine compiles relaxed SIMD and its f32x4/f64x2 relaxed_madd and
/// relaxed_nmadd are fused (one rounding) on this machine: the ISA may emit
/// them for fused multiply-adds (A64: FMADD and FMLA fast paths). Only with
/// cap_simd. A host sets it only after checking, at start-up, operands whose
/// fused and unfused results differ (the spec allows either).
pub const cap_fma: u32 = 64;

/// The most a host's compile cost may raise the compile threshold, as a
/// shift (`costShift`): with a host that compiles 4x slower than an i7-10700K
/// in Node 24 (about 45 us per KiB of module), 2^18 beat 2^17 by 7% on
/// test/app-bench.mjs and 2^19 was worse again (2026-12-01).
pub const max_cost_shift = 1;
/// The engine's tail calls (`return_call`) are cheap (V8, SpiderMonkey; not
/// JavaScriptCore, 3-7.5 ns per hop): v2 member transfers tail-call the
/// target member; without it they call it and return its result, with a
/// depth cap (`v2_depth`).
pub const cap_tail: u32 = 128;
/// Regions use module format v2 (`emitRegionV2`): one wasm function per
/// member, registers in kw_regs at function boundaries. Without it, a
/// region is one function (a `loop` over a `br_table`).
pub const cap_v2: u32 = 256;
/// Transfers between modules bypass `run` (`Emit.chainOut`): tail-call
/// the next module or, in v1 without cap_tail, let `enter` call it.
pub const cap_chain: u32 = 512;
/// The engine compiles both WebAssembly wide multiply instructions.
pub const cap_wide_mul: u32 = 1024;
/// Exits that stay in compiled code (`chainOut`) cost little, so a region
/// grows along them only after 2^chain_grow_shift times as many exits as
/// along exits through `run` (each grow compiles the region again).
pub const chain_grow_shift = options.jit_chain_grow_shift;
/// v2 without tail calls: member transfers nested deeper than this leave
/// to `run` instead (a module global counts them).
pub const v2_depth = 64;
/// v2: a cluster function's jl carries the position of the member to enter
/// (bits 55..62; `max_jl` keeps jl below them) and, from `f`, bit 63: the
/// member was validated and charged by `run` (enter it unchecked).
pub const v2_pos_shift = 55;

/// The host offers env.table (cap_table), so the ISA may translate ops into
/// calls of kwemu functions (A64: `generic` ops). Set by every CPU's
/// `askHost`; all CPUs of a kernel have the same kind of host.
pub var table_ok: bool = false;
/// The host compiles SIMD (cap_simd); set like `table_ok`.
pub var simd_ok: bool = false;
/// The host's relaxed multiply-adds are fused (cap_fma, with cap_simd); set
/// like `table_ok`.
pub var fma_ok: bool = false;
/// FP guard hoisting (the ISA's `fpBegin`/`fpEntry`; A64: emit.zig): a
/// module is compiled a level lower after this many failed checks within
/// 2^fp_window_shift retired instructions (of the CPU, not of the module:
/// what bounds the time all its hand-backs take). One failure per 64K
/// instructions or fewer costs less than the level gains, and a burst (a
/// new thread, whose FPSR is clear until its first inexact result) costs
/// less than compiling again: the engine runs a new module in its slow tier
/// at first.
pub const fp_miss_limit = 256;
pub const fp_window_shift = 24;
/// A module below the level that the FP state and its blocks' caps allow is
/// compiled again at that level once the CPU's budget or an interrupt
/// stopped it this many times (`fpSample`). The kernel's slices are 200,000
/// instructions, so it ran for about 1.6M, near what a compile costs.
pub const fp_sample_limit = 8;
/// Blocks remembered with a lowered FP level or a mark (`FpCap`): sets of
/// `fp_cap_ways` by pc.
pub const fp_caps = 1024;
pub const fp_cap_ways = 4;
/// A cap holds for 2^(fp_hold_shift + 2 n) instructions, n = 0 at first and
/// one more (up to fp_backoff_max) each time the block's checks fail again
/// within as long after the cap ran out as it had held.
pub const fp_hold_shift = 28;
pub const fp_backoff_max = 6;
/// Unit of `FpCap.until` and `PoolEntry.fp_hold`: 2^24 instructions, so that
/// 32 bits of them last for months.
pub const fp_time_shift = 24;
/// Another block may take the entry of a marked one this long (2^32
/// instructions, in that unit) after it was marked or its cap ran out: more
/// marked blocks in a set than ways then cost a compile each that often, not
/// one per `span_insns_limit` instructions or `fp_miss_limit` hand-backs.
pub const fp_mark_hold = 1 << (32 - fp_time_shift);
/// PoolEntry.fp_up: the module is never raised (nothing in it relies on a
/// level, or compiling it again did not give a higher one).
const fp_no_raise: u8 = 255;
/// The highest FP level of a block whose module failed its checks.
pub const FpCap = extern struct {
    /// ~pc (0: empty).
    key: u64,
    /// The cap holds before this time (cpu.icount >> fp_time_shift). Without
    /// one (level 2): when the block was marked.
    until: u32,
    level: u8,
    backoff: u8,
    /// 1: no TLB check in the block covers more than one access's bytes
    /// (`spanHandBack`). Holds as long as the entry (`fp_mark_hold`).
    narrow: u8 = 0,
    /// 1: an FP op of the block whose result fails its check calls the
    /// interpreter instead of handing back (`fpHandBack`). Holds as `narrow`.
    calls: u8 = 0,

    fn marked(e: *const FpCap) bool {
        return e.narrow != 0 or e.calls != 0;
    }
};
/// A span check across a page end misses on every pass, though each access
/// would hit, and the interpreter runs the rest of the block. Once it ran this
/// many instructions after such hand-backs of a module within
/// 2^fp_window_shift (1/1024 of all), the block that made the last one is
/// compiled again without span checks (`spanHandBack`). Checking each access
/// costs every pass, so a block that crosses only now and then keeps them.
pub const span_insns_limit = 1 << 14;
/// Page windows (A64 mem.zig `ivPlan`): a self-loop takes them only with
/// at least this many passes per entry, as the interpreter counted them
/// while its block counted towards the threshold (`ivCount`); a shorter
/// loop pays more for its probes than for the per-access checks.
pub const iv_trip_min = 8;
/// Page-window hand-backs of one module that per-access checks would not
/// have before its loop is compiled again without windows; hand-backs at
/// accesses that windows would take of a loop left without them below
/// `iv_trip_min` before it is compiled again with them (`ivHandBack`).
pub const iv_miss_limit = 16;
pub const iv_up_limit = 16;
/// Entries of State.iv_trips: (pc >> 2) << iv_key_shift (pc below 2^48) |
/// iv_valid | flags | passes per entry (`iv_passes`; all ones: not known).
pub const iv_trips_n = 1024;
pub const iv_key_shift = 18;
pub const iv_valid: u64 = 1 << 17;
pub const iv_passes: u64 = 0x3fff;
/// No windows: they kept handing back (`ivHandBack`).
pub const iv_no: u64 = 1 << 14;
/// Windows although the loop is short: its checks kept handing back.
pub const iv_force: u64 = 1 << 15;
pub inline fn ivKey(pc: u64) u64 {
    return ((pc ^ (pc >> 46)) << iv_key_shift) | iv_valid;
}
pub inline fn ivEntry(st: *State, pc: u64) *u64 {
    return &st.iv_trips[@intCast((pc ^ (pc >> 2)) & (iv_trips_n - 1))];
}
/// The entry's flags and passes if it is pc's, else `iv_passes` (not known).
pub inline fn ivFields(st: *State, pc: u64) u64 {
    const v = ivEntry(st, pc).*;
    return if (v & ~(iv_valid - 1) == ivKey(pc)) v & (iv_valid - 1) else iv_passes;
}
/// While b counts towards the threshold, `hits` holds its interpreted
/// entries (low 10 bits) and the instructions they ran, self-loop passes
/// included (high 22 bits), both halved when either would overflow, so that
/// their quotient stays (`insns` per call: no division in the interpreter).
/// The entry count stays at least 1 once counted (it is halved rounding
/// up), so `iv_not_loop`, whose low 10 bits are 0, is no count.
pub inline fn ivCount(b: *Block, entries: u32, insns: u64) void {
    var v: u64 = b.jx.hits & 1023;
    var p: u64 = b.jx.hits >> 10;
    while (v + entries > 1023 or p + insns > (1 << 22) - 1) {
        if (v <= 1 and p == 0) break;
        v = (v + 1) >> 1;
        p >>= 1;
    }
    v += entries;
    p = @min(p + insns, (1 << 22) - 1);
    b.jx.hits = @intCast(p << 10 | v);
}
/// `hits` of a block counting towards the threshold that is no self-loop:
/// decided at its first interpreted entry (`ivEnter`), so that later entries
/// of a block that is not a loop cost one compare of a word that `run` has
/// loaded anyway, not a look at its last op.
pub const iv_not_loop: u32 = 0xffff_fc00;
/// An interpreted entry of b while it counts towards the threshold (with
/// SIMD, for page windows): counted if b is a self-loop (`is_loop` of its
/// last op in `ops`, the ISA's, asked only while `hits` is 0: not yet
/// decided).
pub inline fn ivEnter(b: *Block, comptime is_loop: anytype, ops: anytype) void {
    const h = b.jx.hits;
    if (h == iv_not_loop) return;
    if (h == 0 and !is_loop(ops[b.ninsn - 1], b)) {
        b.jx.hits = iv_not_loop;
        return;
    }
    ivCount(b, 1, b.ninsn);
}
/// Most blocks in one compiled region (see "regions" below).
pub const max_members = 16;
/// A region compiled for a page also takes the blocks of that page that have
/// counted at least threshold >> warm_shift towards the compile threshold
/// (`pageWarm`).
const warm_shift = 2;

// Block JIT state (`BlockState.st`): one word, so the per-pass test is a
// single load.
/// Not compiled, and never will be (first op unsupported, compile failed,
/// JIT unavailable).
pub const never: u32 = 0;
/// 1 .. ref_bit-1: interpreted instructions left before the block is
/// compiled. With `compiled` set: member `(st >> member_shift) & 0xff` of
/// the region in pool entry `st & slot_mask`; `ref_bit` is the clock's
/// referenced bit.
pub const compiled: u32 = 1 << 31;
const ref_bit: u32 = 1 << 30;
const member_shift = 16;
const slot_mask: u32 = (1 << member_shift) - 1;

extern "unkernel" fn kw_host_jit_caps() u32;
extern "unkernel" fn kw_host_jit_compile(ptr: [*]const u8, len: usize, slot: u32, flags: u32) i32;
/// kw_host_jit_compile flags: every module returns 0 at once when called
/// with cpu = 0 (see `emitModule`).
const compile_warm: u32 = 1;
extern "unkernel" fn kw_host_jit_free(slot: u32) void;

/// Per-block fields. Empty without the JIT, so the default build keeps the
/// block layout it always had.
pub const BlockState = if (enabled) extern struct {
    /// never / countdown / compiled | ref_bit? | pool entry (see above).
    st: u32 = never,
    /// Compiled: times `run` entered this block right after compiled code of
    /// another region left towards it (see `noteExit`). Counting down: its
    /// interpreted entries and self-loop passes (`ivCount`).
    hits: u32 = 0,
} else extern struct {};

/// JIT bookkeeping inside struct kw_cpu (empty without the JIT).
pub const State = if (enabled) extern struct {
    caps: u32,
    /// `st` of a new block: the compile threshold (`never`: JIT unavailable).
    threshold: u32,
    /// *irq_pending stand-in when cpu->irq_pending is NULL.
    zero: u32,
    /// Written by the stubs (their distinct side effect).
    last_stub: u32,
    /// Clock hand over the pool entries.
    hand: u32,
    /// Largest module emitted so far (bytes).
    max_bytes: u32,
    /// Most members per region (`max_members`; tests lower it).
    region_max: u32,
    /// Exits from a region towards a compiled block of another region, per
    /// KiB of the region's module, after which that block joins the region
    /// (`noteHot`; -Dkwemu-jit-grow, tests change it).
    grow_threshold: u32,
    /// The module that runs (or ran last): its pool entry in bits 0..11 and
    /// the entered block's member index in bits 12..15 (region prologues
    /// dispatch on it). Set by `enter` and by `chainOut`. The v1 loop in
    /// `enter` reads it to call the next module, and `noteExit` uses it to identify the last one.
    cur_slot: u32,
    /// Dirty set count in `xfer` (0 = empty, <= xfer_log_cap = listed in `xfer_log`, > = full clear).
    xfer_log_n: u32,
    /// cap_chain is usable: compiled code looks up the next module.
    chain: bool,
    /// Sets written into `xfer` since the last `clearXfer`.
    xfer_log: [xfer_log_cap]u16,
    /// 2-way MRU transfer cache for chained exits (keyed by target pc).
    xfer: [xfer_sets][xfer_ways]Xfer,
    /// 1024-bit VPN Bloom filter of pages present in `xfer` (lets `flushRange`
    /// skip `clearXfer` for data/heap/stack pages).
    xfer_pages: [16]u64,
    /// Set by `enter`: the entered block; on return, the block the result
    /// code refers to (a region stores the member it left from).
    cur: u64,
    /// Regions recompiled with an added block (a block of their page that
    /// got hot / a block they often left towards), and member blocks
    /// compiled.
    grows: u64,
    exit_grows: u64,
    members_total: u64,
    compiles: u64,
    frees: u64,
    /// Calls into compiled code.
    entries: u64,
    /// Calls that ended "handed back at op k" (counted by `handedBack`).
    handbacks: u64,
    /// Host compile failures and oversized modules.
    fails: u64,
    /// Modules emitted again for a shorter prefix (did not fit the buffer).
    shortened: u64,
    /// Blocks whose first op is not supported.
    skips: u64,
    evictions: u64,
    /// AES tables the compiled AES ops read cpu-relative (`AesTab`;
    /// A64's AESE/AESD/AESMC/AESIMC).
    aes: AesTab,
    /// CRC tables the compiled CRC32/CRC32C ops read cpu-relative
    /// (`CrcTab`; A64's CRC32B/H/W/X, CRC32CB/CH/CW/CX).
    crc: CrcTab,
    /// Address of the guest registers of the running `run` (A64: `struct
    /// kw_regs`), for the ISA's compile hooks; 0 outside `run`.
    run_regs: u64,
    /// FP level of the module emitted last (the ISA's `fpBegin`), for `install`.
    fp_emit_level: u8,
    /// ... whether it has code that a level makes faster and may take one.
    fp_emit_can: bool,
    /// ... until when its blocks' caps hold (0: none does).
    fp_emit_hold: u32,
    /// Pool entry + 1 of a module to compile again at another FP level
    /// (`fpHandBack`, `fpSample`) or without span checks (`spanHandBack`),
    /// for `fpRelevel` at the start of the next `run`.
    fp_again: u32,
    /// Modules compiled again at a higher FP level.
    fp_raises: u32,
    /// Set by a failed FP check before it hands an op back (`fp_fail_entry`
    /// or `fp_fail_value`); `fpHandBack` clears it.
    fp_flag: u32,
    fp_cap: [fp_caps]FpCap,
    /// The self-loop and group whose page-window probe missed and left to
    /// fill the TLB (A64 mem.zig `loopHead`: pc << 4 | 8 | group; 0: none):
    /// a miss there again, or at an earlier group, before every probe of a
    /// pass hit hands the pass back instead (progress when two windows
    /// evict each other's TLB entry). `run` clears it at every hand-back.
    fill_key: u64,
    /// A self-loop's passes per entry as counted before its first compile,
    /// and what its windows did (`ivKey`), for compiles after `hits` took
    /// its compiled meaning.
    iv_trips: [iv_trips_n]u64,
    /// Set before a hand-back that the page windows caused, read by
    /// `ivHandBack`.
    iv_flag: u32,
    /// Set (1) before a hand-back by a check over the span of several
    /// accesses that crosses a page end (`Emit.tlbCheckSpan`), read by
    /// `spanHandBack`.
    span_flag: u32,
    /// Set by a hand-back that names an earlier op than the one whose check
    /// failed (`Emit.handBack`): that op + 1. `missedOp` clears it.
    miss_op: u32,
    /// `fp_again` for the x86 front end's modules (`spanHandBack` only): the
    /// tasks of the two take turns on a CPU, and each compiles its own.
    x86_again: u32,
    buf: [buf_size]u8,
} else extern struct {};

/// One pool entry: a table slot and the region compiled into it. The entries
/// lie after `Cpu` (kwemu.zig `Layout`).
pub const PoolEntry = if (enabled) extern struct {
    /// Virtual page of the region (of the block it was first compiled
    /// for); | page_closed when it takes no further members.
    page: u64,
    /// The ops (bit k: op k) of a self-loop left without windows below
    /// `iv_trip_min` that windows would take (`ivHandBack`).
    iv_sites: u64,
    /// Block index + 1, 0 = free.
    owner: u32,
    /// Module size in bytes.
    size: u16,
    /// Failed FP checks since `fp_since` (`fpHandBack`), and the FP level
    /// (0: each op guarded).
    fp_miss: u16,
    fp_level: u8,
    /// Page-window hand-backs, and hand-backs at `iv_sites` (`ivHandBack`).
    iv_miss: u8,
    iv_up: u8,
    /// Times it was stopped below the FP level it could have (`fpSample`).
    fp_up: u8,
    /// Low 32 bits of the instruction count >> 8 at the first failed check
    /// that `fp_miss` counts.
    fp_since: u32,
    /// Not raised before this time (FpCap.until): a copy of its blocks'
    /// caps, which other blocks may evict.
    fp_hold: u32,
    /// Block index + 1 of each region member (0: none). A member that was
    /// re-decoded since is dead: its `st` no longer names this entry, and
    /// the region's code never enters it again.
    members: [max_members]u32,
    /// The low 16 bits of each member's `op` when it was compiled (its
    /// code is that decode; see `noteHot`).
    member_op: [max_members]u16,
    /// Instructions the interpreter ran after hand-backs by span checks across
    /// a page end since `span_since` (the instruction count >> 16,
    /// `spanHandBack`).
    span_insns: u16,
    span_since: u16,
} else extern struct {};

pub inline fn pool(cpu: *const Cpu) []PoolEntry {
    return @as([*]PoolEntry, @ptrFromInt(@intFromPtr(cpu) + cpu.priv.lay.pool))[0..cpu.priv.lay.npool];
}

/// Room for the `Emit` of the module being emitted (`newEmit`), the last
/// field of struct kw_cpu's private part (kwemu.zig `Priv.emit`), so that no
/// field compiled code addresses moves.
pub const EmitArea = if (enabled) extern struct {
    w: [emit_size / 8]u64,
} else extern struct {};

/// Tables for the compiled AES ops, filled by `init` from core.aes
/// (compiled code may only address cpu-relative data, never the library's
/// own constants). te[x]: MixColumns of the column (S[x], 0, 0, 0); a byte
/// in row r contributes rotl(te[x], 8 r). td[x]: InvMixColumns of (S^-1[x],
/// 0, 0, 0). im[x]: InvMixColumns of (x, 0, 0, 0). s, is: the S-box and its
/// inverse. mc[x]: MixColumns of (x, 0, 0, 0).
pub const AesTab = extern struct {
    te: [256]u32,
    td: [256]u32,
    im: [256]u32,
    s: [256]u8,
    is: [256]u8,
    mc: [256]u32,
};

/// Slicing-by-8 tables for the compiled CRC ops, filled by `init`: t[p][k][b]
/// is the reflected CRC, without inversion, of byte b followed by k zero
/// bytes, for p = 0 CRC-32 (reflected polynomial 0xEDB88320) and p = 1
/// CRC-32C (0x82F63B78).
pub const CrcTab = extern struct {
    t: [2][8][256]u32,
};
pub const crc_polys = [2]u32{ 0xEDB8_8320, 0x82F6_3B78 };

// ---- slots -----------------------------------------------------------------------

pub const JitFn = *const fn (x: u64, cpu: u64, irqp: u64, jl: u64) callconv(.c) u64;

fn Stub(comptime id: u32) type {
    return struct {
        fn f(x: u64, cpu: u64, irqp: u64, jl: u64) callconv(.c) u64 {
            _ = x;
            _ = irqp;
            const off = @offsetOf(Cpu, "priv") + @offsetOf(@FieldType(Cpu, "priv"), "jit") + @offsetOf(State, "last_stub");
            const p: *volatile u32 = @ptrFromInt(cpu + off);
            p.* = id;
            return jl << 8; // handed back at op 0, nothing retired
        }
    };
}

/// The stubs; pool entry i lives in table slot @intFromPtr(stubs[i]).
const stubs: [npool_max]JitFn = blk: {
    @setEvalBranchQuota(20 * npool_max);
    var p: [npool_max]JitFn = undefined;
    for (0..npool_max) |i| p[i] = &Stub(i).f;
    break :blk p;
};

inline fn tableSlot(i: usize) u32 {
    return @intCast(@intFromPtr(stubs[i]));
}

fn blockIndex(cpu: *Cpu, b: *const Block) u32 {
    return @intCast((@intFromPtr(b) - @intFromPtr(cpu.blocks().ptr)) / @sizeOf(Block));
}

/// Ask the host what it offers and set the compile threshold from it.
fn askHost(cpu: *Cpu) void {
    const st = &cpu.priv.jit;
    st.caps = kw_host_jit_caps();
    table_ok = st.caps & cap_available != 0 and st.caps & cap_table != 0;
    simd_ok = st.caps & cap_available != 0 and st.caps & cap_simd != 0;
    fma_ok = simd_ok and st.caps & cap_fma != 0;
    st.threshold = if (st.caps & cap_available == 0)
        never
    else if (st.caps & cap_eager != 0)
        1
    else
        std.math.clamp(options.jit_threshold, 1, ref_bit - 1);
    stubRange(cpu);
}

/// The table indices of the pool's stubs, and with them whether compiled
/// code may enter other modules itself.
fn stubRange(cpu: *Cpu) void {
    const st = &cpu.priv.jit;
    // A chained exit names a pool entry's table index in 16 bits (`enter`;
    // the linker places the stubs in no particular order).
    var hi: u32 = 0;
    for (0..cpu.priv.lay.npool) |i| hi = @max(hi, tableSlot(i));
    const fits = hi <= std.math.maxInt(u16);
    // Only tail calls need the table index. The v1 loop indexes the stubs.
    const required = cap_available | cap_chain | cap_table;
    const can_transfer = if (st.caps & cap_tail != 0) fits else st.caps & cap_v2 == 0;
    st.chain = st.caps & required == required and can_transfer;
}

/// kw_host_jit_compile's result r > 0: the host's compiles are costly, the
/// threshold of blocks decoded from now on is the built-in one times
/// 2^(r - 1), bounded by `max_cost_shift` (an eager host, or none, keeps
/// its own). 0 (old hosts, the test host) changes nothing.
pub fn costShift(st: *State, r: i32) void {
    if (r <= 0 or st.caps & cap_available == 0 or st.caps & cap_eager != 0) return;
    const sh: u5 = @intCast(@min(r - 1, max_cost_shift));
    st.threshold = std.math.clamp(options.jit_threshold <<| sh, 1, ref_bit - 1);
}

/// kw_host_reset: the host that compiled the slots is gone. Forget every
/// slot without kw_host_jit_free and ask the new host. The caller then
/// drops all blocks (resetCache), which finds no slot left to free.
pub fn forgetHost(cpu: *Cpu) void {
    const st = &cpu.priv.jit;
    // Volatile stores: no memset import in the wasm object.
    const entries: []volatile PoolEntry = pool(cpu);
    for (entries) |*e| {
        e.owner = 0;
        for (0..max_members) |j| e.members[j] = 0;
    }
    // No block may name a slot any more: re-decoding one would free it.
    const bs: []volatile Block = cpu.blocks();
    for (bs) |*b| {
        b.jx.st = never;
        b.jx.hits = 0;
    }
    askHost(cpu);
    st.xfer_log_n = xfer_log_cap + 1;
    clearXfer(cpu);
}

/// Flipped in the key of an x86 block's transfer-cache entry, and so in the
/// pc an x86 module probes with: an A64 and an x86 block of the same pc
/// never take each other's entry, even with both ISAs in one address space
/// (the kernel runs one per address space, and kw_set_pgd clears the cache,
/// but nothing else enforces it; the unit tests mix them). An x86 key is
/// then not a pc A64 code can branch to (a BR target is `untag`ged: bits
/// 56-63 clear, or bit 55 set), and an A64 block's pc (below 2^48) is not
/// one an x86 module probes with (its targets are canonical or i386 keys).
/// The set (`xferSet`) does not depend on it.
pub const xfer_x86: u64 = page_x86;

pub inline fn xferSet(pc: u64) usize {
    return @intCast(((pc >> 2) ^ (pc >> 13)) & (xfer_sets - 1));
}

/// Sentinel pc for empty `xfer[s][*]`: guaranteed to hash to a different set,
/// so no 64-bit target pc (even an unaligned/non-canonical `BR Xn`) can match.
inline fn emptyXferPc(s: usize) u64 {
    return if (s == 0) std.math.maxInt(u64) ^ 4 else std.math.maxInt(u64);
}

pub inline fn xferHasPage(cpu: *const Cpu, vpn: u64) bool {
    const st = &cpu.priv.jit;
    if (st.xfer_log_n == 0) return false;
    return (st.xfer_pages[@intCast((vpn >> 6) & 15)] & (@as(u64, 1) << @intCast(vpn & 63))) != 0;
}

pub fn clearXfer(cpu: *Cpu) void {
    const st = &cpu.priv.jit;
    const n = st.xfer_log_n;
    if (n == 0) return;
    const xs: [*]volatile [xfer_ways]Xfer = &st.xfer;
    if (n <= xfer_log_cap) {
        for (st.xfer_log[0..n]) |s| {
            const epc = emptyXferPc(s);
            xs[s][0].pc = epc;
            xs[s][1].pc = epc;
        }
    } else {
        for (0..xfer_sets) |s| {
            const epc = emptyXferPc(s);
            xs[s][0].pc = epc;
            xs[s][1].pc = epc;
        }
    }
    const xp: [*]volatile u64 = &st.xfer_pages;
    for (0..16) |i| xp[i] = 0;
    st.xfer_log_n = 0;
}

/// Drop the entry of the block at `pc` (either ISA's key: same set).
inline fn dropXfer(cpu: *Cpu, pc: u64) void {
    if (pc != std.math.maxInt(u64)) {
        const s = xferSet(pc);
        const epc = emptyXferPc(s);
        const set = &cpu.priv.jit.xfer[s];
        for (set) |*x| {
            if (x.pc == pc or x.pc == pc ^ xfer_x86) x.pc = epc;
        }
    }
}

/// Called by kw_cpu_init after the block has been zeroed.
pub fn init(cpu: *Cpu) void {
    const st = &cpu.priv.jit;
    askHost(cpu);
    st.xfer_log_n = xfer_log_cap + 1;
    clearXfer(cpu);
    st.region_max = max_members;
    // 0: never (no member counts that many exits)
    st.grow_threshold = if (options.jit_grow == 0) std.math.maxInt(u32) else options.jit_grow;
    // Volatile stores: no memcpy import in the wasm object.
    const t: *volatile AesTab = &st.aes;
    const A = core.aes;
    for (0..256) |i| {
        t.te[i] = A.mixColumn(A.sbox[i]);
        t.td[i] = A.invMixColumn(A.inv_sbox[i]);
        t.im[i] = A.invMixColumn(@intCast(i));
        t.s[i] = A.sbox[i];
        t.is[i] = A.inv_sbox[i];
        t.mc[i] = A.mixColumn(@intCast(i));
    }
    const ct: *volatile CrcTab = &st.crc;
    for (crc_polys, 0..) |poly, p| {
        for (0..256) |b| {
            var x: u32 = @intCast(b);
            for (0..8) |_| x = (x >> 1) ^ (poly & (0 -% (x & 1)));
            ct.t[p][0][b] = x;
        }
        for (1..8) |k| for (0..256) |b| {
            const v = ct.t[p][k - 1][b];
            ct.t[p][k][b] = ct.t[p][0][v & 0xff] ^ (v >> 8);
        };
    }
}

/// The pool has more entries than it had (kwemu.zig `Cpu.grow`, which has
/// freed every slot and zeroed the entries).
pub fn poolResized(cpu: *Cpu) void {
    cpu.priv.jit.hand = 0;
    stubRange(cpu);
}

/// Initial JIT state of a newly decoded block.
pub inline fn newBlock(cpu: *Cpu) BlockState {
    return .{ .st = cpu.priv.jit.threshold };
}

/// Block-table replacement (kwemu lookupSlow): of a set's ways, the one
/// with less to lose: an empty way, else the one with least countdown
/// progress (compiled counts as more than any); ties go to the next way in
/// rotation. On a real eviction (all ways occupied), surviving
/// counting ways lose half their progress, so a block that stopped running
/// does not keep its way for ever. Nor does a compiled one: where counting
/// blocks keep evicting each other (`crowded`), or every way is compiled, the
/// one that has gone without a validation for longest goes (`staleWay`).
/// Compiled code outlives its process, and in caches that have grown neither
/// the ring nor the pool may ever drop it: two hot blocks left with one way
/// between them then ran decoded, and were decoded again at every turn, until
/// the next boot.
/// `state` is the set's byte: the rotation in the low bits, `crowded`'s
/// count above them.
pub fn victim(cpu: *Cpu, ways: *[kwemu.block_ways]Block, state: *u8) usize {
    const start: usize = state.* & (kwemu.block_ways - 1);
    var w: usize = start;
    var min_h: u32 = std.math.maxInt(u32);
    var any_compiled = false;
    for (0..kwemu.block_ways) |k| {
        const i = (start + k) & (kwemu.block_ways - 1);
        const h = heatOf(cpu, &ways[i]);
        if (h == std.math.maxInt(u32)) any_compiled = true;
        if (h < min_h) {
            min_h = h;
            w = i;
        }
    }
    if (min_h == std.math.maxInt(u32)) {
        if (kwemu.stats_on) kwemu.gx(cpu, kwemu.Gx.v_both_compiled, 1);
        return staleWay(cpu, ways) orelse start;
    }
    if (ways[w].pc == std.math.maxInt(u64)) return w; // empty way: not an eviction
    if (kwemu.stats_on and any_compiled and min_h != 0) {
        kwemu.gx(cpu, kwemu.Gx.v_by_compiled, 1);
        kwemu.gx(cpu, kwemu.Gx.v_by_compiled_lost, min_h);
    }
    if (any_compiled and crowded(cpu, state)) {
        if (staleWay(cpu, ways)) |i| {
            kwemu.gx(cpu, kwemu.Gx.v_stale, 1);
            return i;
        }
    }
    const thresh = cpu.priv.jit.threshold;
    // Halve only one surviving counting way (matching 2-way's 1-block decay
    // rate so abandoned blocks still age out without starving active ones).
    for (1..kwemu.block_ways) |k| {
        const keep = &ways[(w + k) & (kwemu.block_ways - 1)];
        const s = keep.jx.st;
        if (s != never and s < compiled) {
            kwemu.gx(cpu, kwemu.Gx.v_halved, 1);
            kwemu.gx(cpu, kwemu.Gx.v_halved_lost, (thresh -| s) / 2);
            keep.jx.st = s + (thresh -| s) / 2;
            break;
        }
    }
    return w;
}

/// Evictions of a counting block from one set, beside compiled ones, within
/// `crowd_window` such evictions in the whole table, at which a stale
/// compiled block gives way. Hot blocks that share a way get there within
/// microseconds; cold code (npm: 7 such evictions per set and run) spreads
/// over the sets and does not push out what a later process runs again.
pub const crowd_limit = 32;
pub const crowd_window = 8192;

/// Counts such an eviction in the set's byte; true at every `crowd_limit`-th
/// of a window.
fn crowded(cpu: *Cpu, state: *u8) bool {
    const one = kwemu.block_ways;
    comptime std.debug.assert(crowd_limit * one <= 256);
    const n = &cpu.priv.grow.crowd;
    n.* += 1;
    if (n.* >= crowd_window) {
        n.* = 0;
        cpu.clearCrowds();
    }
    if (state.* / one < crowd_limit - 1) {
        state.* += one;
        return false;
    }
    state.* &= one - 1;
    return true;
}

/// Of a set's compiled blocks whose page has no exec-TLB entry of the
/// generation they were last validated under (another process's, or not run
/// since the last flush), the one validated longest ago.
fn staleWay(cpu: *Cpu, ways: *[kwemu.block_ways]Block) ?usize {
    var way: ?usize = null;
    for (ways, 0..) |*b, i| {
        if (b.jx.st < compiled or current(cpu, b)) continue;
        if (way == null or b.tgen < ways[way.?].tgen) way = i;
    }
    return way;
}

fn heatOf(cpu: *Cpu, b: *const Block) u32 {
    if (b.pc == std.math.maxInt(u64)) return 0;
    const s = b.jx.st;
    if (s >= compiled) return std.math.maxInt(u32);
    if (s == never) return 0;
    return cpu.priv.jit.threshold -| s;
}

/// Pool entry + 1 of b's code, 0 = not compiled.
pub inline fn slotOf(b: *const Block) u32 {
    return if (b.jx.st >= compiled) (b.jx.st & slot_mask) + 1 else 0;
}

/// Member index of a compiled block in its region.
pub inline fn memberOf(b: *const Block) usize {
    return (b.jx.st >> member_shift) & 0xff;
}

/// Why a pool entry is freed (Jx.free_why): its region is compiled again
/// with an added block (a block of its page that got hot / a block it was
/// often left towards: `grows`, `exit_grows`), the
/// pool's clock needs the entry, the tenured ring dropped its last home
/// member's ops, or anything else (that block was decoded again or its
/// table entry replaced; a cache reset).
const Why = enum(u8) { grow, exit_grow, clock, ring, other };

/// Give pool entry `i` back to the host and detach it from its blocks.
fn freeSlot(cpu: *Cpu, i: usize, why: Why) void {
    const st = &cpu.priv.jit;
    jx(cpu, Jx.free_why + @intFromEnum(why), 1);
    for (&pool(cpu)[i].members) |*m| {
        if (m.* == 0) continue;
        const b = &cpu.blocks()[m.* - 1];
        if (slotOf(b) == i + 1) {
            dropXfer(cpu, b.pc);
            b.jx.st = st.threshold; // recompiled when hot again
            b.jx.hits = 0; // `ivCount` counts anew
        }
        m.* = 0;
    }
    pool(cpu)[i].owner = 0;
    kw_host_jit_free(tableSlot(i));
    st.frees += 1;
}

/// A block is about to be overwritten: drop its code. A region with other
/// live members stays: its code checks a member's `st` before entering it,
/// and the overwrite resets that.
pub inline fn drop(cpu: *Cpu, b: *Block) void {
    if (b.jx.st >= compiled) dropMember(cpu, b, .other);
}

/// The tenured ring drops b's ops (kwemu.zig, `tenMakeRoom`): its code goes
/// as in `drop`, and it is compiled again once it has counted to the
/// threshold again.
pub fn evict(cpu: *Cpu, b: *Block) void {
    if (b.jx.st >= compiled) {
        dropMember(cpu, b, .ring);
        b.jx.st = cpu.priv.jit.threshold;
        b.jx.hits = 0; // `ivCount` counts anew
    }
}

noinline fn dropMember(cpu: *Cpu, b: *Block, why: Why) void {
    dropXfer(cpu, b.pc);
    const i = b.jx.st & slot_mask;
    const me = blockIndex(cpu, b) + 1;
    b.jx.st = never;
    for (pool(cpu)[i].members) |m| {
        if (m != 0 and m != me and slotOf(&cpu.blocks()[m - 1]) == i + 1) return;
    }
    freeSlot(cpu, i, why);
}

/// Free every slot in use (cache reset).
pub fn releaseAll(cpu: *Cpu) void {
    for (pool(cpu), 0..) |e, i| {
        if (e.owner != 0) freeSlot(cpu, i, .other);
    }
}

/// Clock: whether a live member of pool entry i was entered from `run`
/// since the last sweep; clears the referenced bits.
fn referenced(cpu: *Cpu, i: usize) bool {
    var any = false;
    for (pool(cpu)[i].members) |m| {
        if (m == 0) continue;
        const b = &cpu.blocks()[m - 1];
        if (slotOf(b) == i + 1 and b.jx.st & ref_bit != 0) {
            b.jx.st &= ~ref_bit;
            any = true;
        }
    }
    return any;
}

/// A free pool entry, evicting one (clock, second chance) if none is free.
fn allocSlot(cpu: *Cpu) usize {
    const st = &cpu.priv.jit;
    var tries: usize = 0;
    while (true) : (tries += 1) {
        const i = st.hand;
        st.hand = (i + 1) % cpu.priv.lay.npool;
        const o = pool(cpu)[i].owner;
        if (o == 0) return i;
        if (referenced(cpu, i) and tries < 2 * cpu.priv.lay.npool) continue; // second chance
        freeSlot(cpu, i, .clock);
        st.evictions += 1;
        return i;
    }
}

/// A compile (gathering a region, emitting its module, the host's compile
/// and the slot bookkeeping) is a window in which other CPUs need not wait
/// for this one's TLB flushes (kw_emu.h, "jit_busy / flush_all"):
/// nothing in it runs guest code or reads guest memory or a page table
/// (only struct kw_cpu: decoded ops, exec-TLB generations, the emit
/// buffer). Without atomics (one CPU) nobody sets flush_all, and these
/// are plain stores and loads.
inline fn windowOpen(cpu: *Cpu) void {
    @atomicStore(u32, &cpu.jit_busy, 1, .seq_cst);
}

/// End the window and do the flush another CPU asked for meanwhile, if
/// any. True if it did: every block revalidates, and the one `run` was
/// about to run may be gone, so `run` must look it up again before it runs
/// anything. (An interrupt raised meanwhile is taken where the interpreter
/// takes it, after that block.)
fn windowClose(cpu: *Cpu) bool {
    @atomicStore(u32, &cpu.jit_busy, 0, .seq_cst);
    if (@atomicRmw(u32, &cpu.flush_all, .Xchg, 0, .seq_cst) == 0) return false;
    cpu.flushAll();
    return true;
}

/// What `ready` decided for a pass through a block: interpret it, run its
/// compiled code, or neither: a compile asked `run` to look the block up
/// again first (`windowClose`).
pub const Go = enum { interp, compiled, again };

/// The interpreter's self-loop over b continues while `left >= limit`
/// (instead of `left >= b.ninsn`), so the JIT adds no work to that loop:
/// a compiled block (the interpreter finished a handed-back pass) stops at
/// once and re-enters through `enter`; a block counting towards its
/// threshold stops when the countdown runs out (charged by `loopDone`), so
/// the next pass is compiled; anything else keeps b.ninsn.
pub inline fn loopLimit(b: *const Block, is_compiled: bool, left: u64) u64 {
    if (is_compiled) return std.math.maxInt(u64);
    const s = b.jx.st;
    if (s == never) return b.ninsn;
    return @max(@as(u64, b.ninsn) + 1, left -| s);
}

/// The interpreter leaves b after `n` more instructions in its self-loop.
pub inline fn loopDone(b: *Block, n: u64) void {
    const s = b.jx.st;
    if (s != never and s < compiled) b.jx.st = @intCast(@max(1, s -| n));
}

/// Run `b`'s compiled code (`ready` returned .compiled) with `jl` extra
/// self-loop instructions allowed; returns (jl_left << 8) | code. Not
/// inlined: keeps the indirect call out of the interpreter's hot loop.
/// `run` has charged b in full; a region charges every further member it
/// enters against `jl` the same way, and `code` refers to `lastBlock`.
pub noinline fn enter(cpu: *Cpu, b: *Block, x: [*]u64, jl: u64) u64 {
    const s = b.jx.st;
    b.jx.st = s | ref_bit; // referenced (clock)
    const slot = s & slot_mask;
    const member: u32 = (s >> member_shift) & 0xff;
    comptime std.debug.assert(npool_max <= 4096 and max_members <= 16);
    const sm: u32 = slot | (member << 12);
    const st = &cpu.priv.jit;
    const tidx: u64 = tableSlot(slot);
    const boff: u64 = @intFromPtr(b) - @intFromPtr(cpu);
    if (tidx < (1 << 16) and boff < (1 << 24) and b.ninsn < 256) {
        const info = boff | (@as(u64, b.ninsn) << 24) | (@as(u64, sm) << 32) | (tidx << 48);
        // The module's front end is its region's (`page_x86`).
        const key = b.pc ^ (pool(cpu)[slot].page & xfer_x86);
        const xs = xferSet(b.pc);
        const set = &st.xfer[xs];
        if (set[0].pc == key) {
            set[0].info = info;
        } else {
            set[1] = set[0];
            set[0] = .{ .pc = key, .info = info };
        }
        const vpn = b.pc >> 12;
        st.xfer_pages[@intCast((vpn >> 6) & 15)] |= @as(u64, 1) << @intCast(vpn & 63);
        const n = st.xfer_log_n;
        if (n < xfer_log_cap) {
            st.xfer_log[n] = @intCast(xs);
            st.xfer_log_n = n + 1;
        } else {
            st.xfer_log_n = xfer_log_cap + 1;
        }
    }
    st.entries += 1;
    st.cur = @intFromPtr(b);
    st.cur_slot = sm;
    const irqp: u64 = if (cpu.irq_pending) |p| @intFromPtr(p) else @intFromPtr(&st.zero);
    var next = slot;
    var budget = jl;
    while (true) {
        const result = stubs[next](@intFromPtr(x), @intFromPtr(cpu), irqp, budget);
        if (result & 0xff != code_chain) return result;

        next = st.cur_slot & 0xfff;
        budget = result >> 8;
    }
}

/// Pool entry of the module whose code returned from `enter` (the entered
/// one, or the last one chained to): the region an exit left (`noteExit`).
pub inline fn lastSlot(cpu: *Cpu) u32 {
    return cpu.priv.jit.cur_slot & 0xfff;
}

/// `enter` returned "handed back" (the interpreter finishes the pass).
pub inline fn handedBack(cpu: *Cpu) void {
    cpu.priv.jit.handbacks += 1;
}

/// The `fp_cap` entries of pc: its page number folded in, so that blocks at
/// the same offset of different pages (page-aligned functions) do not share
/// a set.
pub fn fpCapSet(cpu: *Cpu, pc: u64) *[fp_cap_ways]FpCap {
    const set: usize = @intCast(((pc >> 2) ^ (pc >> 12)) & (fp_caps / fp_cap_ways - 1));
    return cpu.priv.jit.fp_cap[set * fp_cap_ways ..][0..fp_cap_ways];
}

fn fpCapFind(cpu: *Cpu, pc: u64) ?*FpCap {
    for (fpCapSet(cpu, pc)) |*e| if (e.key == ~pc) return e;
    return null;
}

/// An entry of pc's set for the block at pc, which has none: one that holds
/// neither a live cap nor a young mark, the longest unused. Without one:
/// null, or (`force`) the one that ends first, unmarked if one is.
fn fpCapTake(cpu: *Cpu, pc: u64, now: u32, force: bool) ?*FpCap {
    var best: ?*FpCap = null;
    var best_rank: u64 = std.math.maxInt(u64);
    for (fpCapSet(cpu, pc)) |*e| {
        const ends = if (e.key == 0) 0 else @as(u64, e.until) + if (e.marked()) @as(u64, fp_mark_hold) else 0;
        const free = ends <= now;
        if (!free and !force) continue;
        const rank = ends | @as(u64, @intFromBool(!free)) << 40 | @as(u64, @intFromBool(!free and e.marked())) << 41;
        if (rank < best_rank) {
            best = e;
            best_rank = rank;
        }
    }
    const e = best orelse return null;
    e.* = .{ .key = ~pc, .until = now, .level = 2, .backoff = 0 };
    return e;
}

fn fpTime(insns: u64) u32 {
    return @truncate(insns >> fp_time_shift);
}

/// The cap on the FP level of modules that hold the block at pc, if one
/// holds now (as of the start of this `run`, when icount was last added to).
fn fpCapOf(cpu: *Cpu, pc: u64) ?*const FpCap {
    const e = fpCapFind(cpu, pc) orelse return null;
    return if (e.level < 2 and fpTime(cpu.icount) < e.until) e else null;
}

/// Highest FP level a module holding the block at pc may take now: 2 unless
/// a module with it failed its checks often, not long ago.
pub fn fpCap(cpu: *Cpu, pc: u64) u8 {
    return if (fpCapOf(cpu, pc)) |e| e.level else 2;
}

/// `level` lowered to the cap of the block at pc. `hold` then covers the
/// cap's end, unless it is the FP state that allows less.
pub fn fpCapped(cpu: *Cpu, pc: u64, level: u8, hold: *u32) u8 {
    const e = fpCapOf(cpu, pc) orelse return level;
    if (e.level <= level) hold.* = @max(hold.*, e.until);
    return @min(level, e.level);
}

/// Cap the block at pc at `level`. A cap that ran out and is needed again
/// soon holds four times as long, so a block whose values keep failing is
/// compiled a number of times that grows with the logarithm of the time it
/// runs; one whose last cap ran out longer ago than it held starts afresh.
fn fpLower(cpu: *Cpu, pc: u64, level: u8, now: u32) void {
    const e = fpCapFind(cpu, pc) orelse fpCapTake(cpu, pc, now, true).?;
    if (e.level == 2) {
        e.level = level; // new, or made by `fpMark`: the first cap
    } else if (now < e.until) {
        e.level = @min(e.level, level); // another step down of the same try
    } else {
        e.level = level;
        e.backoff = if (now - e.until > fpHold(e.backoff)) 0 else @min(e.backoff + 1, fp_backoff_max);
    }
    e.until = now +| fpHold(e.backoff);
}

fn fpHold(backoff: u8) u32 {
    return @as(u32, 1) << @intCast(fp_hold_shift - fp_time_shift + 2 * @as(u32, backoff));
}

/// The `fp_cap` entry of the block at pc to mark (`narrow`, `calls`), or null
/// while other blocks' young marks and live caps hold its set: blocks of a
/// module could take an entry from each other, and each time compile it.
fn fpMark(cpu: *Cpu, pc: u64, insns: u64) ?*FpCap {
    return fpCapFind(cpu, pc) orelse fpCapTake(cpu, pc, fpTime(insns), false);
}

/// State.fp_flag: the check of the FP state where a member starts, or that
/// of one op's result or of a run's (A64 vec.zig, FP check segments).
pub const fp_fail_entry = 1;
pub const fp_fail_value = 2;

/// After a hand-back from pool entry s in block b, `insns` instructions
/// retired so far: a failed FP check counts against its module; at
/// `fp_miss_limit` of them within 2^fp_window_shift instructions it is
/// compiled again at the start of the next `run` (`fpRelevel`; until then
/// its checks keep handing back). If the last one was a result's, at the
/// level it could have and with b marked to call the interpreter for such
/// results: a lower level's check passes none that a higher one's rejects.
/// If it was the FP state's (or b cannot be marked), one level lower
/// (`fpLower` caps its blocks). True if the
/// hand-back was a failed FP check (which `ivHandBack` must not count: an
/// entry check hands op 0 back, which may be a page-window site).
pub fn fpHandBack(cpu: *Cpu, s: u32, b: *const Block, insns: u64) bool {
    return fpHandBackFor(cpu, s, b, insns, false);
}

pub fn fpHandBackFor(cpu: *Cpu, s: u32, b: *const Block, insns: u64, comptime x86: bool) bool {
    const st = &cpu.priv.jit;
    const again = if (x86) &st.x86_again else &st.fp_again;
    if (st.fp_flag == 0) return false;
    const value = st.fp_flag == fp_fail_value;
    st.fp_flag = 0;
    const p = &pool(cpu)[s];
    if (p.owner == 0 or p.fp_level == 0) return true;
    const t: u32 = @truncate(insns >> 8);
    if (p.fp_miss == 0 or t -% p.fp_since >= 1 << (fp_window_shift - 8)) {
        p.fp_miss = 0;
        p.fp_since = t;
    }
    p.fp_miss +|= 1;
    if (p.fp_miss < fp_miss_limit or again.* != 0) return true;
    again.* = s + 1;
    if (value and table_ok) if (fpMark(cpu, b.pc, insns)) |e| {
        e.calls = 1;
        return true;
    };
    const lower = p.fp_level - 1;
    for (p.members, p.member_op) |m, o| {
        if (m == 0) continue;
        const x = &cpu.blocks()[m - 1];
        if (@as(u16, @truncate(x.op)) != o) continue; // the table entry holds another block now
        fpLower(cpu, x.pc, lower, fpTime(insns));
    }
    return true;
}

/// After a hand-back before op `code`: the op whose check failed, which is a
/// later one when the ISA had it name the start of a run of ops that is run
/// again as a whole (A64 vec.zig, FP check segments). What counts per access
/// (`ivHandBack`) takes this op; what resumes, or counts the instructions
/// left to the interpreter, takes `code`.
pub inline fn missedOp(cpu: *Cpu, code: u32) u32 {
    const st = &cpu.priv.jit;
    const m = st.miss_op;
    if (m == 0) return code;
    st.miss_op = 0;
    return m - 1;
}

/// After a hand-back at op `code` (`missedOp`) from pool entry s, b's own module. A
/// hand-back that per-access checks would not have (`iv_flag`: two groups
/// whose fills evict each other's TLB entry, or a vector load's group
/// across the end of a readable page) counts against the module; at `iv_miss_limit` the self-loop keeps no
/// windows (State.iv_trips) and the module is freed. A hand-back at an
/// access that windows would take (`iv_sites`) of a loop left without them
/// counts too; at `iv_up_limit` the loop is compiled again with windows (a
/// cluster check spanning a page end that the accesses themselves do not
/// cross misses on every pass, a window would not). A failed FP check
/// (`fp`, from `fpHandBack`) counts toward neither: an FP entry check
/// hands op 0 back, which may be a window site, and its own count lowers
/// the module's FP level.
pub fn ivHandBack(cpu: *Cpu, s: u32, b: *const Block, code: u32, fp: bool) void {
    const st = &cpu.priv.jit;
    const window = st.iv_flag != 0;
    st.iv_flag = 0;
    // The interpreter runs the pass: a fill's retry has made progress.
    st.fill_key = 0;
    // Only a self-loop's own module counts (a region's guest copy of the
    // loop hands its misses back, A64 mem.zig `loopHead`).
    if (fp or pool(cpu)[s].owner == 0 or slotOf(b) != s + 1) return;
    if (window) {
        pool(cpu)[s].iv_miss +|= 1;
        if (pool(cpu)[s].iv_miss < iv_miss_limit) return;
        ivEntry(st, b.pc).* = ivKey(b.pc) | iv_no | (ivFields(st, b.pc) & iv_passes);
        freeSlot(cpu, s, .other);
        return;
    }
    if (pool(cpu)[s].iv_sites >> @intCast(code) & 1 == 0) return;
    pool(cpu)[s].iv_up +|= 1;
    if (pool(cpu)[s].iv_up < iv_up_limit) return;
    ivEntry(st, b.pc).* = ivKey(b.pc) | iv_force | (ivFields(st, b.pc) & iv_passes);
    freeSlot(cpu, s, .other);
}

/// After a hand-back before op `code` from pool entry s in block b, `insns`
/// instructions retired so far: after a span check across a page end
/// (`span_flag`) the instructions left to the interpreter count against the
/// module; at `span_insns_limit` b keeps no span checks and the module is
/// compiled again at the start of the next `run` of its front end
/// (`fpRelevel`; `x86`: which).
pub fn spanHandBack(cpu: *Cpu, s: u32, b: *const Block, code: u32, insns: u64, comptime x86: bool) void {
    const st = &cpu.priv.jit;
    const again = if (x86) &st.x86_again else &st.fp_again;
    if (st.span_flag == 0) return;
    st.span_flag = 0;
    const p = &pool(cpu)[s];
    if (p.owner == 0) return; // `ivHandBack` freed it
    const t: u16 = @truncate(insns >> 16);
    if (p.span_insns == 0 or t -% p.span_since >= 1 << (fp_window_shift - 16)) {
        p.span_insns = 0;
        p.span_since = t;
    }
    p.span_insns +|= @intCast(b.ninsn -| code);
    if (p.span_insns < span_insns_limit or again.* != 0) return;
    const e = fpMark(cpu, b.pc, insns) orelse {
        p.span_insns = 0;
        return;
    };
    e.narrow = 1;
    again.* = s + 1;
}

/// Whether the block at pc is compiled without span checks.
pub fn narrowChecks(cpu: *Cpu, pc: u64) bool {
    const e = fpCapFind(cpu, pc) orelse return false;
    return e.narrow != 0;
}

/// Whether the FP ops of the block at pc call the interpreter for a result
/// that fails their check.
pub fn fpCalls(cpu: *Cpu, pc: u64) bool {
    const e = fpCapFind(cpu, pc) orelse return false;
    return e.calls != 0;
}

/// The block whose code returned from `enter`: the entered block, or the
/// region member it left from. The result code refers to that block.
pub inline fn lastBlock(cpu: *Cpu) *Block {
    return @ptrFromInt(@as(usize, @intCast(cpu.priv.jit.cur)));
}

/// The pool entry `enter` is about to run (for `noteExit`).
pub inline fn slotIndex(b: *const Block) u32 {
    return b.jx.st & slot_mask;
}

// ---- statistics (-Dkwemu-stats) ----------------------------------------------------

/// Indices into Stats.jit.jx.
pub const Jx = struct {
    /// Calls from `run` into compiled code.
    pub const entries = 0;
    /// Compiled passes that handed an op back to the interpreter.
    pub const handbacks = 1;
    /// Compiled passes that left through a side exit (regions' included) /
    /// the terminator (conditional branch, jal, goto) / a jalr terminator.
    /// With exit_stop and handbacks these add up to entries.
    pub const exit_side = 2;
    pub const exit_direct = 3;
    pub const exit_jalr = 4;
    /// The block run next after a compiled pass that left through an exit
    /// (not a stop): 5 + 4 * (left through a jalr terminator) + 2 * (same
    /// page) + (compiled).
    pub const next = 5;
    /// ... of which the same block again / a block that is never compiled.
    pub const next_self = 13;
    pub const next_never = 14;
    /// Region code: branches from one member into another (or itself) /
    /// to a member that was not valid (stale tgen, re-decoded) / to a
    /// member when the budget or a pending interrupt stopped it / to a pc
    /// that is no member (these return to `run`).
    pub const region_hops = 15;
    pub const region_stale = 16;
    pub const region_stop = 17;
    pub const region_out = 18;
    /// The compiled block run next after a compiled pass is a member of the
    /// region that was entered / a self-loop's own module / in another
    /// region (... of which the entered region was closed or full).
    pub const next_same_region = 19;
    pub const next_selfloop = 20;
    pub const next_other_region = 21;
    pub const next_other_full = 22;
    /// Region code: branches from one member towards a member on another
    /// page (counted at the branch site, before the checked entry).
    pub const region_cross = 23;
    /// Compiled passes stopped at a block's start: the budget did not
    /// cover the next pass or member, an interrupt was pending, or a
    /// member's checked entry failed (code_done_stop); or a page-window
    /// probe missed and filled the TLB (code_retry).
    pub const exit_stop = 24;
    /// ... of exit_side: side exits of a region member (code_done_side).
    pub const exit_side_region = 25;
    /// How a compiled pass left (Xr) by the block `run` looked up next
    /// (Nx): next_by + n_nx * reason + class. Counted for every pass but
    /// hand-backs, unless `run` returned first (budget used up, interrupt
    /// pending), so a row adds up to at most its exit counter.
    pub const next_by = 26;
    pub const n_nx = 7;
    /// Lazy state (A64: NZCV) materialised by compiled code, by where
    /// (`Emit.site`): an exit to `run` or a hand-back, a self-loop's or
    /// member's own back edge, a branch to another member, right after a
    /// producer whose result reaches the member's end, before a call of the
    /// interpreter (and MRS NZCV).
    pub const sync_site = next_by + 4 * n_nx;
    pub const n_sites = 5;
    /// Pool entries freed (modules given back to the host), by `Why`.
    pub const free_why = sync_site + n_sites;
    pub const end = free_why + 5;
};

/// -Dkwemu-stats: counters of module format v2 and chaining, in the unused
/// tail of JitStats.hb (indices past every op kind): transfers between
/// modules (`chainOut`), "done" exits that returned to `run` all the
/// same (not compiled, budget, interrupt, ...), and branches between the
/// clusters of a v2 module (`transferV2`).
pub const Cx = struct {
    pub const base = 160;
    pub const chained = 0;
    pub const chain_left = 1;
    pub const v2_xfer = 2;
    /// Loads that crossed a page end and ran on (`tlbCheckSplit`).
    pub const split = 3;
    /// Loads that missed the data TLB within a page and ran on (`Cpu.jitLoadSplit`).
    pub const fill = 4;
    /// A64 page windows: probe misses whose fill at the exit worked, and
    /// those whose fill failed (the pass handed back; Cpu.jitWindowFill).
    pub const iv_fill = 5;
    pub const iv_fill_fail = 6;
};

/// Most bytes of one access through `tlbCheckSplit` (Cpu.jitLoadSplit's
/// buffer).
pub const split_max = 64;

/// Exit reasons of Jx.next_by.
pub const Xr = enum(u32) { side, direct, jalr, stop };

/// Classes of the block run next, in Jx.next_by (the first that holds):
/// the block left, again / never compiled / not compiled yet / compiled:
/// a member of the region left / a self-loop's own module / in another
/// region, and the region left could still grow / ... and the region left
/// is closed or full.
pub const Nx = enum(u32) { self, never, interp, same_region, selfloop, other, other_full };

inline fn jx(cpu: *Cpu, i: usize, n: u64) void {
    if (kwemu.stats_on) cpu.priv.stats.jit.jx[i] += n;
}

// ---- wasm encoding -------------------------------------------------------------------

/// wasm opcodes (all MVP)
pub const W = struct {
    pub const block = 0x02;
    pub const loop = 0x03;
    pub const @"if" = 0x04;
    pub const @"else" = 0x05;
    pub const end = 0x0b;
    pub const br = 0x0c;
    pub const br_if = 0x0d;
    pub const br_table = 0x0e;
    pub const drop = 0x1a;
    pub const select = 0x1b;
    pub const local_get = 0x20;
    pub const local_set = 0x21;
    pub const local_tee = 0x22;
    pub const i32_load = 0x28;
    pub const i64_load = 0x29;
    pub const i32_load16_u = 0x2f;
    pub const i64_store = 0x37;
    pub const i32_const = 0x41;
    pub const i64_const = 0x42;
    pub const i32_eqz = 0x45;
    pub const i32_eq = 0x46;
    pub const i64_eqz = 0x50;
    pub const i64_eq = 0x51;
    pub const i64_ne = 0x52;
    pub const i64_lt_s = 0x53;
    pub const i64_lt_u = 0x54;
    pub const i64_ge_s = 0x59;
    pub const i64_ge_u = 0x5a;
    pub const i32_and = 0x71;
    pub const i32_or = 0x72;
    pub const i32_shl = 0x74;
    pub const i32_shr_s = 0x75;
    pub const i32_shr_u = 0x76;
    pub const i32_div_s = 0x6d;
    pub const i32_div_u = 0x6e;
    pub const i32_rem_s = 0x6f;
    pub const i32_rem_u = 0x70;
    pub const i64_add = 0x7c;
    pub const i64_sub = 0x7d;
    pub const i64_mul = 0x7e;
    pub const i64_div_s = 0x7f;
    pub const i64_div_u = 0x80;
    pub const i64_rem_s = 0x81;
    pub const i64_rem_u = 0x82;
    pub const i64_and = 0x83;
    pub const i64_or = 0x84;
    pub const i64_xor = 0x85;
    pub const i64_shl = 0x86;
    pub const i64_shr_s = 0x87;
    pub const i64_shr_u = 0x88;
    pub const i32_wrap = 0xa7;
    pub const i64_ext_s = 0xac;
    pub const i64_ext_u = 0xad;
    pub const void_t = 0x40;
    pub const i64_t = 0x7e;
    pub const i32_t = 0x7f;
    pub const f64_t = 0x7c;
    pub const @"return" = 0x0f;
    pub const call = 0x10;
    pub const return_call = 0x12;
    pub const i32_add = 0x6a;
    pub const i32_sub = 0x6b;
    pub const i32_ge_u = 0x4f;
    pub const global_get = 0x23;
    pub const global_set = 0x24;
    pub const i32_store = 0x36;
    pub const i64_load8_s = 0x30;
    pub const i64_load8_u = 0x31;
    pub const i64_load16_s = 0x32;
    pub const i64_load16_u = 0x33;
    pub const i64_load32_s = 0x34;
    pub const i64_load32_u = 0x35;
    pub const i64_store8 = 0x3c;
    pub const i64_store16 = 0x3d;
    pub const i64_store32 = 0x3e;
    pub const f64_const = 0x44;
    pub const i32_ne = 0x47;
    pub const i64_gt_s = 0x55;
    pub const i64_gt_u = 0x56;
    pub const i64_le_s = 0x57;
    pub const i64_le_u = 0x58;
    pub const f32_eq = 0x5b;
    pub const f32_lt = 0x5d;
    pub const f32_le = 0x5f;
    pub const f64_eq = 0x61;
    pub const f64_ne = 0x62;
    pub const f64_lt = 0x63;
    pub const f64_gt = 0x64;
    pub const f64_le = 0x65;
    pub const f64_ge = 0x66;
    pub const i32_xor = 0x73;
    pub const i32_rotl = 0x77;
    pub const i32_rotr = 0x78;
    pub const i64_rotl = 0x89;
    pub const i64_rotr = 0x8a;
    pub const i64_clz = 0x79;
    pub const i64_ctz = 0x7a;
    pub const i64_popcnt = 0x7b;
    pub const i32_clz = 0x67;
    pub const i32_ctz = 0x68;
    pub const i32_popcnt = 0x69;
    pub const f32_sqrt = 0x91;
    pub const f64_ceil = 0x9b;
    pub const f64_floor = 0x9c;
    pub const f64_trunc = 0x9d;
    pub const f64_nearest = 0x9e;
    pub const f64_sqrt = 0x9f;
    pub const f64_add = 0xa0;
    pub const f64_sub = 0xa1;
    pub const f64_mul = 0xa2;
    pub const f64_div = 0xa3;
    pub const i64_trunc_f64_s = 0xb0;
    pub const i64_trunc_f64_u = 0xb1;
    pub const f32_convert_i32_s = 0xb2;
    pub const f32_convert_i32_u = 0xb3;
    pub const f32_convert_i64_s = 0xb4;
    pub const f32_convert_i64_u = 0xb5;
    pub const f32_demote = 0xb6;
    pub const f64_convert_i32_s = 0xb7;
    pub const f64_convert_i32_u = 0xb8;
    pub const f64_convert_i64_s = 0xb9;
    pub const f64_convert_i64_u = 0xba;
    pub const f64_promote = 0xbb;
    pub const i32_reinterpret = 0xbc;
    pub const i64_reinterpret = 0xbd;
    pub const f32_reinterpret = 0xbe;
    pub const f64_reinterpret = 0xbf;
};

/// The generated function's parameters (locals 0..3); every other local is
/// the ISA's (`I.locals`).
pub const l_x = 0;
pub const l_cpu = 1;
pub const l_irq = 2;
pub const l_jl = 3;

pub const priv_off = @offsetOf(Cpu, "priv");
pub const tlb_r_off = priv_off + @offsetOf(@FieldType(Cpu, "priv"), "tlb_r");
pub const tlb_w_off = priv_off + @offsetOf(@FieldType(Cpu, "priv"), "tlb_w");
/// Data-TLB index mask applied to va >> 8: (entries - 1) * 16-byte entries.
const dtlb_mask: u64 = (@typeInfo(@FieldType(@FieldType(Cpu, "priv"), "tlb_r")).array.len - 1) << 4;

const blocks_off = kwemu.Layout.blocks;
const tlb_x_off = priv_off + @offsetOf(@FieldType(Cpu, "priv"), "tlb_x");
const XTlb = @typeInfo(@FieldType(@FieldType(Cpu, "priv"), "tlb_x")).array.child;
/// Exec-TLB sets (2 ways each).
const xtlb_sets = @typeInfo(@FieldType(@FieldType(Cpu, "priv"), "tlb_x")).array.len / 2;
pub const jit_off = priv_off + @offsetOf(@FieldType(Cpu, "priv"), "jit");
const jst_off = @offsetOf(Block, "jx") + @offsetOf(BlockState, "st");

/// Region locals (`I.l_region` ..+3): `br_table` index of the code to run
/// next (2 m = member m's checked entry, 2 m + 1 = member m itself; see
/// `emitMembers`), the address of the member being run (stored to
/// cpu.jit.cur on exit), the tgen of a member while its checked entry tests
/// it, and the members checked in this run of the function (a bit per
/// position, `checkedEntry`).
pub const n_region_locals = 4;

pub const Error = error{ Unsupported, Overflow };

// ---- regions -------------------------------------------------------------------------
//
// A compiled module holds a region: up to `max_members` decoded blocks
// (members), on any number of pages, not just one block. Guest registers
// stay in wasm locals across the whole region: a member that leaves through
// its terminator (an indirect jump compares its target against every
// member's pc) or a side exit towards a member (itself included) continues
// there inside the module, through a `loop` over a `br_table`. The table has
// two entries per member: its checked entry (the checks below, then the
// member) and the member itself (only for the member `run` entered; an
// indirect jump to the start of the member being run continues in the
// member's own loop). A branch site only sets the index and branches to the
// loop, so a module carries the checks once per member, not once per branch
// site and target. Only exits to other pcs, hand-backs and stops return to
// `run`.
//
// Home and guest members: a block's `st` names one region, its home, and
// `run` enters the block only through that module. A region may also hold
// copies of blocks whose home is another region (guests). A member's code
// depends only on its decoded ops, so a copy is exact as long as the block
// still holds the same decode; the checks below do not look at `st`.
//
// Entering a member: `run` looked the entered block up, so it is valid
// under its page's current exec-TLB fill. A branch to a member m (from any
// member, m itself included) goes through m's checked entry:
//  - blocks[m].op is the op number m had when the module was emitted.
//    Members' ops are in the tenured ring (kwemu.zig, `tenure`), numbered
//    on for good, and a re-decode gives a block nursery ops (another
//    number), so this is "still the same decode".
//  - m is valid under the current fill of its own page: blocks[m].tgen
//    is the generation of one of the two exec-TLB entries of m's page's
//    set, exactly what `lookup` checks. Nothing in compiled code changes
//    the exec TLB or a block (stores into code hand back), so a check made
//    here holds until the function returns: these two are made at the
//    first entry into m in a run of the function only (l_g has a bit per
//    member checked; the entered member's is set), and again after an
//    interpreter call that stored into decoded code or ran IC IVAU
//    (`forgetChecks`).
//  - like `run`: the budget covers all of m (jl >= its instructions) and
//    `I.poll` says nothing stops it (no interrupt pending; on A64 SMP, no
//    code changed by another CPU).
// Then it charges m in full and enters it; a side exit first refunds the
// rest of the member it leaves, so `jl` stays exact. Every member entry
// polls, so the irq word is read at least every 64 instructions. If a check
// fails, the module returns "done" with pc = the member's start, and `run`
// takes over (looks it up, revalidates or re-decodes it). `cpu.jit.cur`
// names the member a hand-back came from (`lastBlock`). Nothing in compiled
// code frees or reuses a slot or rewrites a block (only `run` does, between
// entries), so a region never outlives its members while it runs.
//
// The emitted code depends on pc, the raw instruction bits, cpu-relative
// layout offsets, the members' block-table positions and op indices, never
// on other host addresses, generations or the pool entry: a revalidated member
// keeps its code. Regions are formed when a block gets hot (`compile`):
// that block, the members of an open region of its page that has room
// (replaced; with chaining, only regions with one live home or stale
// code in that block's slot), the blocks of its page that have counted a
// quarter of the threshold (`pageWarm`: otherwise each of them, when hot,
// compiles the region again), then blocks reachable from those through
// branch and call-return targets (`I.targets`) that are already decoded,
// valid under their page's current fill and not compiled elsewhere, on any
// page, in breadth-first order.
// They grow later along hot exits (`noteHot`): a block compiled in another
// region (a self-loop's own module included), on any page, that `run`
// often enters right after the region left joins it as a guest. A member that is re-decoded only loses its own
// entry (`dropMember`); copies of it in other regions fail the op check
// from then on. A region is freed when no home member is left (a member
// re-decoded, or its ops dropped from the tenured ring), when the clock
// evicts it, when it is grown (replaced) or on a cache reset; a nursery
// reset leaves it alone.

/// The blocks of a region being compiled (indices into cpu.blocks();
/// [0] is the block that got hot) and its emission state.
pub const Region = struct {
    cpu: *Cpu,
    n: usize = 0,
    idx: [max_members]u32 = undefined,
    /// Member being emitted, and number of members in the current `emitMembersOf` list.
    cur: usize = 0,
    k: usize = 0,
    /// Nesting levels of the dispatch loop and of the current member's loop.
    top: u32 = 0,
    self: u32 = 0,
    /// v2 (`emitRegionV2` sets them): per member, its cluster (function 1 +
    /// cluster holds it) and its position in that function's `br_table`.
    cl: [max_members]u8 = undefined,
    pos: [max_members]u8 = undefined,
    /// Byte offset in `State.buf` of each member's 5-byte padded `b.op`
    /// i32.const in `checkedEntry`, patched after `tenure` succeeds.
    op_patch: [max_members]usize = undefined,

    pub fn block(rg: *const Region, m: usize) *const Block {
        return &rg.cpu.blocks()[rg.idx[m]];
    }
    /// Member whose block starts at pc.
    pub fn memberAt(rg: *const Region, pc: u64) ?usize {
        for (0..rg.n) |m| {
            if (rg.block(m).pc == pc) return m;
        }
        return null;
    }
};

/// PoolEntry.page flag: the region takes no further members (it did not fit,
/// or it is a self-loop's module of its own).
const page_closed: u64 = 1 << 63;
// A virtual page number uses at most 52 bits. Keep a region's front end
// separate from its page: A64 and x86 code may occupy the same virtual page.
const page_x86: u64 = 1 << 62;

/// Bit 63 of an x86 block's key tells i386 code from x86-64 (kwemu.zig
/// `keyVa`); in a virtual page number it is this one.
const page_i386: u64 = 1 << 51;

/// `st` of member m of the region in pool entry i (without ref_bit).
inline fn memberSt(i: usize, m: usize) u32 {
    return compiled | (@as(u32, @intCast(m)) << member_shift) | @as(u32, @intCast(i));
}

/// Pool entry of an open region of b's page with room for another member
/// whose live (home) members on that page are on b's host page; with
/// chaining, one with a single live member or stale code in b's slot.
fn findRegion(comptime x86: bool, cpu: *Cpu, b: *const Block, limit: usize) ?usize {
    const st = &cpu.priv.jit;
    const page = (b.pc >> 12) | (if (x86) page_x86 else 0);
    for (0..cpu.priv.lay.npool) |i| {
        if (pool(cpu)[i].owner == 0 or pool(cpu)[i].page != page) continue;
        var n: usize = 0;
        var live: usize = 0;
        var same = true;
        var stale = false;
        for (pool(cpu)[i].members) |m| {
            if (m == 0) continue;
            n += 1;
            const o = &cpu.blocks()[m - 1];
            // b is not compiled: a member in its slot is stale code
            stale = stale or o == b;
            if (slotOf(o) != i + 1) continue;
            live += 1;
            if ((o.pc ^ b.pc) >> 12 == 0) same = same and o.host >> 12 == b.host >> 12;
        }
        // Chaining can enter an existing multi-block module while the
        // newly hot block compiles separately. Avoid recompiling those
        // live members unless the edges become hot enough to grow later,
        // or the region holds stale code in b's slot (its members'
        // transfers to b would fail the op check and leave to `run`,
        // unchained, until an exit grow).
        if (st.chain and live > 1 and !stale) continue;
        if (same and live > 0 and n < limit) return i;
    }
    return null;
}

/// Whether block c is valid under the current exec-TLB fill of its page
/// (what `lookup` checks).
fn current(cpu: *Cpu, c: *const Block) bool {
    return c.tgen != 0 and c.tgen == cpu.execGenOf(c.pc);
}

fn addMember(rg: *Region, i: u32) void {
    for (rg.idx[0..rg.n]) |j| if (j == i) return;
    rg.idx[rg.n] = i;
    rg.n += 1;
}

/// The JIT for one ISA. `I` is a namespace of hooks; the core calls nothing
/// else of the ISA:
///
///   Op, Use                     the ISA's 16-byte op type; register usage,
///                               with `fn add(*Use, Use)`
///   EmitExt                     the ISA's per-module emission state
///                               (`Emit.x`), default-initialised
///   l_npc, l_code, l_va, l_e    i64 locals the core uses: next pc, result
///                               code, a data address and its TLB entry
///   l_x32, l_e32                i32 locals for a memory32 kernel: the low
///                               half of `x` (set by `prologue`) and the
///                               TLB entry's or transfer-cache set's offset
///   l_region                    first of `n_region_locals` i64 locals,
///                               declared by `locals` when `region`
///   ops(cpu, b) []const Op      b's ops (b.n of them, terminator last)
///   slots(b) u32                op-arena slots b uses (ops and anything
///                               the ISA keeps after them; `tenure`)
///   supported(o) bool           translated (else handed back before it)
///   blockUse(ops) Use           usage of a translated prefix
///   beginModule(e, cpu, b, rg) (optional)
///                               before anything of a module is emitted
///   beginMember(e, ops)         a block's or member's code starts (ops: its
///                               translated prefix): reset per-member state
///   helperCount(e, use) u32     helper functions the module needs (type
///                               1, after f; the core adds an i32 global)
///   helperParams(e) (optional)  type 1's i64 parameter count (default 3)
///   warmHelpers(e) (optional)   warm helpers from f(cpu = 0), without
///                               accessing CPU or guest memory
///   locals(e, region)           the local declarations after the params
///   prologue(e, use), epilogue(e, use)
///                               load / write back the registers (the core
///                               then stores l_npc to x[32])
///   emitHelpers(e)              the helper function bodies
///   emitOp(e, o, k, pc, b, self_loop)
///   nextPc(o, pc) u64           pc of the next op in block order
///   selfLoop(last, b) bool      b's terminator `last` branches to b.pc
///   targets(o, b) [2]?u64       pcs op o of member b may continue at that
///                               may join its region (branch targets, call
///                               return sites)
///   memberTail(e, rg, b, last)  after member b's terminator: branch to the
///                               members it may continue at (`toMember`,
///                               `targetIf`); falls through to "leave"
///   indirect(last) bool         statistics: an indirect-jump terminator
///   poll(e)                     push an i32, nonzero: stop at this block
///                               or member start (interrupt pending, ...)
///   sync(e)                     make lazy ISA state architectural in its
///                               locals before an exit, hand-back or failed
///                               check, on that path only; also the default
///                               for member transfers and back edges
///   syncTransfer(e) (optional)  preserve ISA state in runtime locals before
///                               another member's checked entry
///   syncHead(e) (optional)      instead of sync before a branch back to the
///                               start of the block or member being emitted
///                               (a loop head): may skip state overwritten
///                               before any possible fault, hand-back or use
pub fn Jit(comptime I: type) type {
    return struct {
        const Op = I.Op;
        const Use = I.Use;
        const x86_blocks = @hasDecl(I, "x86_blocks") and I.x86_blocks;
        const isa_page: u64 = if (x86_blocks) page_x86 else 0;

        pub const Emit = struct {
            buf: *[buf_size]u8,
            pos: usize = 0,
            ok: bool = true,
            mem32: bool,
            /// The kernel's memory is shared (cap_shared): the import says so.
            shared: bool = false,
            /// The module imports the kernel's function table (cap_table).
            table: bool = false,
            /// The engine compiles SIMD (cap_simd).
            simd: bool = false,
            wide_mul: bool = false,
            /// The module's register usage (what its prologue loads), from
            /// before the prologue on.
            use: ?*const Use = null,
            /// Open blocks/loops/ifs; the exit block is the outermost.
            nest: u32 = 0,
            /// Highest local index the code got, set or teed so far (an ISA
            /// may declare only the locals up to it).
            top: u32 = 0,
            /// Emitting the members of a region (see `emitMembers`).
            rg: ?*Region = null,
            /// A complete plain self-loop, rather than a region or prefix.
            self_loop: bool = false,
            /// The ISA's emission state.
            x: I.EmitExt = .{},
            /// Statistics: which kind of site the next `I.sync` serves
            /// (Jx.sync_site + site).
            site: u8 = 0,
            /// Emitting a v2 region (`emitRegionV2`): member m is function
            /// 1 + m, and a branch to another member stores the running
            /// member's registers and calls that function.
            v2: bool = false,
            /// Tail calls between modules and between v2 members (cap_tail).
            tail: bool = false,
            /// cap_chain usable (State.chain): `chainOut` at every exit.
            chain: bool = false,
            /// Where the body of function 0 starts (its locals) while that
            /// body is emitted, else 0: only its `if`s are hinted.
            body: usize = 0,
            /// The `if`s of that body hinted unlikely so far. Their offsets in
            /// the body wait as u16 at the end of `buf`, the first one last,
            /// until `hintSection` builds the section from them; a module
            /// whose code grows into them goes without hints.
            nhints: usize = 0,
            /// Bytes of the module's branch hint section.
            hint_len: usize = 0,

            fn init(st: *State, region: ?*Region) Emit {
                return .{
                    .buf = &st.buf,
                    .mem32 = st.caps & cap_mem32 != 0,
                    .shared = st.caps & cap_shared != 0,
                    .table = st.caps & cap_table != 0,
                    .simd = st.caps & cap_simd != 0,
                    .wide_mul = st.caps & cap_wide_mul != 0,
                    .rg = region,
                    .chain = st.chain,
                    .tail = st.caps & cap_tail != 0,
                };
            }

            pub fn op(e: *Emit, b: u8) void {
                if (e.pos < bufLimit()) {
                    e.buf[e.pos] = b;
                    e.pos += 1;
                } else e.ok = false;
            }
            pub fn ops(e: *Emit, bs: []const u8) void {
                for (bs) |b| e.op(b);
            }
            pub fn uleb(e: *Emit, v0: u64) void {
                var v = v0;
                while (true) {
                    const b: u8 = @truncate(v & 0x7f);
                    v >>= 7;
                    if (v == 0) return e.op(b);
                    e.op(b | 0x80);
                }
            }
            pub fn sleb(e: *Emit, v0: i64) void {
                var v = v0;
                while (true) {
                    const b: u8 = @truncate(@as(u64, @bitCast(v)) & 0x7f);
                    v >>= 7;
                    if ((v == 0 and b & 0x40 == 0) or (v == -1 and b & 0x40 != 0)) return e.op(b);
                    e.op(b | 0x80);
                }
            }
            /// Patch a 5-byte padded signed LEB128 i32 at `at`.
            pub fn patchSleb32(buf: *[buf_size]u8, at: usize, v0: i32) void {
                var v: i64 = v0;
                for (0..5) |i| {
                    const b: u8 = @truncate(@as(u64, @bitCast(v)) & 0x7f);
                    v >>= 7;
                    buf[at + i] = if (i < 4) b | 0x80 else b;
                }
            }
            /// A 5-byte (padded) u32 LEB placeholder; returns its position.
            pub fn reserve(e: *Emit) usize {
                const at = e.pos;
                e.ops(&.{ 0x80, 0x80, 0x80, 0x80, 0x00 });
                return at;
            }
            /// Patch a placeholder with the byte count from after it to the end.
            pub fn patch(e: *Emit, at: usize) void {
                if (!e.ok) return;
                var v: u32 = @intCast(e.pos - at - 5);
                for (0..5) |i| {
                    e.buf[at + i] = @as(u8, @truncate(v & 0x7f)) | (if (i < 4) @as(u8, 0x80) else 0);
                    v >>= 7;
                }
            }
            /// The CPU whose block is being compiled (the owner of `buf`).
            pub fn cpu(e: *const Emit) *Cpu {
                const priv: *@FieldType(Cpu, "priv") = @alignCast(@fieldParentPtr("jit", @as(*State, @alignCast(@fieldParentPtr("buf", e.buf)))));
                return @alignCast(@fieldParentPtr("priv", priv));
            }
            pub fn k64(e: *Emit, v: u64) void {
                e.op(W.i64_const);
                e.sleb(@bitCast(v));
            }
            /// A SIMD instruction (prefix 0xfd, opcode as a u32 LEB).
            pub fn vop(e: *Emit, code: u32) void {
                e.op(0xfd);
                e.uleb(code);
            }
            /// A SIMD lane instruction (extract/replace_lane) with its lane.
            pub fn vlane(e: *Emit, code: u32, lane: u8) void {
                e.vop(code);
                e.op(lane);
            }
            pub fn k32(e: *Emit, v: i32) void {
                e.op(W.i32_const);
                e.sleb(v);
            }
            pub fn get(e: *Emit, l: u32) void {
                if (l > e.top) e.top = l;
                e.op(W.local_get);
                e.uleb(l);
            }
            pub fn set(e: *Emit, l: u32) void {
                if (l > e.top) e.top = l;
                e.op(W.local_set);
                e.uleb(l);
            }
            pub fn tee(e: *Emit, l: u32) void {
                if (l > e.top) e.top = l;
                e.op(W.local_tee);
                e.uleb(l);
            }
            pub fn kf(e: *Emit, v: f64) void {
                e.op(W.f64_const);
                const u: u64 = @bitCast(v);
                for (0..8) |i| e.op(@truncate(u >> @intCast(8 * i)));
            }
            pub fn call(e: *Emit, f: u32) void {
                e.op(W.call);
                e.uleb(f);
            }
            pub fn gget(e: *Emit) void {
                e.ops(&.{ W.global_get, 0 });
            }
            pub fn gset(e: *Emit) void {
                e.ops(&.{ W.global_set, 0 });
            }
            /// local l (i64) as f64 / an f32 held in the low 32 bits, widened.
            pub fn getD(e: *Emit, l: u32) void {
                e.get(l);
                e.op(W.f64_reinterpret);
            }
            pub fn getS(e: *Emit, l: u32) void {
                e.get(l);
                e.ops(&.{ W.i32_wrap, W.f32_reinterpret, W.f64_promote });
            }
            /// The i64 address on the stack becomes a memory address operand.
            pub fn addr(e: *Emit) void {
                if (e.mem32) e.op(W.i32_wrap);
            }
            pub fn mem(e: *Emit, opc: u8, alignment: u8, off: u64) void {
                e.op(opc);
                e.uleb(alignment);
                e.uleb(off);
            }
            /// Push *irqp (the CPU's word of pending interrupts). With a shared
            /// memory another CPU sets it (an IPI: a TLB shootdown waits for the
            /// answer), so the load is atomic (i32.atomic.load: a plain load in V8,
            /// a read-modify-write in JavaScriptCore, so each CPU's word needs a
            /// cache line of its own): an engine may hoist a plain load out of a loop
            /// that stores nothing, which would leave a compiled self-loop deaf.
            pub fn irqWord(e: *Emit) void {
                e.get(l_irq);
                e.addr();
                if (e.shared) {
                    e.ops(&.{ 0xfe, 0x10 }); // i32.atomic.load
                    e.uleb(2);
                    e.uleb(0);
                } else e.mem(W.i32_load, 2, 0);
            }
            pub fn open(e: *Emit, kind: u8, bt: u8) void {
                e.op(kind);
                e.op(bt);
                e.nest += 1;
            }
            pub fn close(e: *Emit) void {
                e.op(W.end);
                e.nest -= 1;
            }
            /// Branch to the end of the exit block (the epilogue).
            pub fn brExit(e: *Emit) void {
                e.op(W.br);
                e.uleb(e.nest - 1);
            }
            /// Call the kwemu function at table index `f` (type 0: four i64
            /// arguments on the stack, an i64 result) through env.table.
            pub fn callTable(e: *Emit, f: u64) void {
                std.debug.assert(e.table);
                if (e.mem32) e.k32(@intCast(f)) else e.k64(f);
                e.op(0x11); // call_indirect
                e.uleb(0); // type 0
                e.uleb(0); // table 0
            }
            /// Leave with pc = npc and result code `code` (branch to the exit
            /// with `brExit`, or fall through to it at the block's end).
            pub fn exit(e: *Emit, npc: u64, code: u64) void {
                e.site = 0;
                if (@hasDecl(I, "syncExit")) I.syncExit(e, code) else I.sync(e);
                e.k64(npc);
                e.set(I.l_npc);
                e.k64(code);
                e.set(I.l_code);
            }
            /// Leave the function: hand op k (at pc) back to the interpreter,
            /// or the earlier op that the ISA goes back to (`handBackStart`:
            /// it has put the registers back, and `missedOp` tells k).
            /// Op `code_done` is the `goto` of a full block, handed back when
            /// the module has no room for it: the code then reads as done,
            /// which is what a `goto` to pc is.
            pub fn handBack(e: *Emit, k: usize, pc: u64) void {
                if (@hasDecl(I, "handBackStart")) if (I.handBackStart(e)) |s| {
                    if (s.k != k) {
                        const off = e.cpuAddr(jit_off + @offsetOf(State, "miss_op"));
                        e.k32(@intCast(k + 1));
                        e.mem(W.i32_store, 2, off);
                    }
                    e.exit(s.pc, s.k);
                    e.brExit();
                    return;
                };
                e.exit(pc, k);
                e.brExit();
            }

            /// The `if` emitted next is rarely taken: note it for the module's
            /// branch hint section (`hintSection`).
            pub fn hintUnlikely(e: *Emit) void {
                comptime std.debug.assert(buf_size <= 1 << 16);
                if (e.body == 0) return;
                const at = buf_size - 2 * (e.nhints + 1);
                if (at < e.pos) return;
                std.mem.writeInt(u16, e.buf[at..][0..2], @intCast(e.pos - e.body), .little);
                e.nhints += 1;
            }
            fn hint(e: *const Emit, i: usize) usize {
                return std.mem.readInt(u16, e.buf[buf_size - 2 * (i + 1) ..][0..2], .little);
            }
            /// Insert the custom section `metadata.code.branch_hint` (the
            /// branch hinting proposal, part of WebAssembly 3.0) in front of
            /// the code section, whose id byte is at `code_at`: every noted
            /// `if` of function 0 is unlikely. An engine lays such an arm out
            /// of the hot path; without hints V8 leaves half or more of the
            /// data-TLB miss arms in it. Engines that do not know the section
            /// skip it, and it is left out when the buffer has no room for it.
            /// Returns the number of bytes the code section moved by.
            fn hintSection(e: *Emit, code_at: usize) usize {
                const name = "metadata.code.branch_hint";
                const n = e.nhints;
                const room = buf_size - 2 * n;
                if (n == 0 or e.pos > room) return 0;
                // name, one function: index 0 and its hints (offset, size 1, value 0)
                var payload: usize = 1 + name.len + 1 + 1 + ulebLen(n);
                for (0..n) |i| payload += ulebLen(e.hint(i)) + 2;
                const len = 1 + ulebLen(payload) + payload;
                if (e.pos + len > room) return 0;
                std.mem.copyBackwards(u8, e.buf[code_at + len .. e.pos + len], e.buf[code_at..e.pos]);
                const end = e.pos + len;
                e.pos = code_at;
                e.op(0x00);
                e.uleb(payload);
                e.op(name.len);
                e.ops(name);
                e.ops(&.{ 0x01, 0x00 });
                e.uleb(n);
                for (0..n) |i| {
                    e.uleb(e.hint(i));
                    e.ops(&.{ 0x01, 0x00 });
                }
                std.debug.assert(e.pos == code_at + len);
                e.pos = end;
                e.hint_len = len;
                return len;
            }
            fn ulebLen(v: usize) usize {
                return if (v < 1 << 7) 1 else if (v < 1 << 14) 2 else 3;
            }

            /// Push the memory address operand for `cpu + off` and return the
            /// load/store offset immediate. On a memory32 kernel below 2 GiB,
            /// bake `cpu + off` into the offset immediate (`i32.const 0`).
            pub fn cpuAddr(e: *Emit, off: u64) u64 {
                const abs = @intFromPtr(e.cpu()) + off;
                if (e.mem32 and abs < (1 << 31)) {
                    e.k32(0);
                    return abs;
                }
                e.get(l_cpu);
                e.addr();
                return off;
            }

            /// Push the tag of the data-TLB entry for the address in `I.l_va`
            /// (TLB at `tlb_off`) and keep the entry's offset from `tlbAt` in
            /// `I.l_e32` (memory32) or `I.l_e` (memory64).
            fn tlbTag(e: *Emit, tlb_off: u64) void {
                const add_cpu = !e.cpuInOffset();
                if (e.mem32) {
                    if (add_cpu) {
                        e.get(l_cpu);
                        e.op(W.i32_wrap);
                    }
                    e.get(I.l_va);
                    e.op(W.i32_wrap);
                    e.k32(8);
                    e.op(W.i32_shr_u);
                    e.k32(@intCast(dtlb_mask));
                    e.op(W.i32_and);
                    if (add_cpu) e.op(W.i32_add);
                    e.tee(I.l_e32);
                    e.mem(W.i64_load, 3, e.tlbAt(tlb_off));
                } else {
                    if (add_cpu) e.get(l_cpu);
                    e.get(I.l_va);
                    e.k64(8);
                    e.op(W.i64_shr_u);
                    e.k64(dtlb_mask);
                    e.op(W.i64_and);
                    if (add_cpu) e.op(W.i64_add);
                    e.tee(I.l_e);
                    e.addr();
                    e.mem(W.i64_load, 3, e.tlbAt(tlb_off));
                }
            }
            /// The CPU's address goes into the offset immediate of the loads
            /// from TLB entries (`tlbAt`), so that a check adds no `cpu`, when
            /// the offset stays below 2 GiB: V8 on x86-64 puts a larger one in
            /// a register of its own. A module runs only on the CPU it was
            /// emitted for (kwemu.md, Per-CPU code).
            fn cpuInOffset(e: *const Emit) bool {
                return @intFromPtr(e.cpu()) + @max(tlb_r_off, tlb_w_off) + 8 < 1 << 31;
            }
            /// The offset immediate of the loads from the TLB at `tlb_off`,
            /// to which `I.l_e` / `I.l_e32` adds the entry's offset (`tlbTag`).
            pub fn tlbAt(e: *const Emit, tlb_off: u64) u64 {
                return if (e.cpuInOffset()) @intFromPtr(e.cpu()) + tlb_off else tlb_off;
            }
            /// After the tag of the entry in `I.l_e` / `I.l_e32` matched: push
            /// the host address of `I.l_va` as a memory operand.
            fn tlbHost(e: *Emit, tlb_off: u64) void {
                if (e.mem32) {
                    e.get(I.l_e32);
                    e.mem(W.i32_load, 2, e.tlbAt(tlb_off) + 8);
                    e.get(I.l_va);
                    e.op(W.i32_wrap);
                    e.op(W.i32_add);
                } else {
                    e.get(I.l_e);
                    e.addr();
                    e.mem(W.i64_load, 3, e.tlbAt(tlb_off) + 8);
                    e.get(I.l_va);
                    e.op(W.i64_add);
                }
            }

            /// Inline data-TLB lookup for an access of `size` bytes at the
            /// address in local `I.l_va`: leaves the host address on the stack
            /// (as a memory operand), or hands op k (at pc) back on a miss
            /// (same test as Cpu.load/storeChk: tag == vpn of the last byte).
            /// `tlb_off`: tlb_r_off or tlb_w_off.
            pub fn tlbCheck(e: *Emit, k: usize, pc: u64, tlb_off: u64, size: u64) void {
                e.tlbMiss(tlb_off, size);
                e.handBack(k, pc);
                e.close();
                e.tlbHost(tlb_off);
            }

            /// Opens the `if` of `tlbCheck`'s miss.
            fn tlbMiss(e: *Emit, tlb_off: u64, size: u64) void {
                e.tlbTag(tlb_off);
                e.get(I.l_va);
                if (size > 1) {
                    e.k64(size - 1);
                    e.op(W.i64_add);
                }
                e.k64(12);
                e.op(W.i64_shr_u);
                e.op(W.i64_ne);
                e.hintUnlikely();
                e.open(W.@"if", W.void_t);
            }

            /// `tlbCheck` of the `size` bytes that several accesses share: a
            /// miss because they cross a page end is flagged for
            /// `spanHandBack`.
            pub fn tlbCheckSpan(e: *Emit, k: usize, pc: u64, tlb_off: u64, size: u64) void {
                e.tlbMiss(tlb_off, size);
                const sf_off = e.cpuAddr(jit_off + @offsetOf(State, "span_flag"));
                e.get(I.l_va);
                e.k64(4095);
                e.op(W.i64_and);
                e.k64(size - 1);
                e.op(W.i64_add);
                e.k64(12);
                e.op(W.i64_shr_u);
                e.op(W.i32_wrap);
                e.mem(W.i32_store, 2, sf_off);
                e.handBack(k, pc);
                e.close();
                e.tlbHost(tlb_off);
            }

            /// `tlbCheck` for a load of `size` bytes (at most `split_max`)
            /// that runs on after a miss: Cpu.jitLoadSplit fills the TLB and
            /// returns the host address, or copies a straddling access's
            /// bytes from both pages to its buffer, and the code loads from
            /// there; a fault still hands op k back. Without env.table, plain
            /// `tlbCheck`.
            pub fn tlbCheckSplit(e: *Emit, k: usize, pc: u64, size: u64) void {
                std.debug.assert(size <= split_max);
                if (!e.table) return e.tlbCheck(k, pc, tlb_r_off, size);
                e.tlbTag(tlb_r_off);
                e.get(I.l_va);
                if (size > 1) {
                    e.k64(size - 1);
                    e.op(W.i64_add);
                }
                e.k64(12);
                e.op(W.i64_shr_u);
                e.op(W.i64_ne);
                e.hintUnlikely();
                e.open(W.@"if", if (e.mem32) W.i32_t else W.i64_t);
                e.get(l_x);
                e.get(l_cpu);
                e.get(I.l_va);
                e.k64(size);
                e.callTable(@intFromPtr(&Cpu.jitLoadSplit));
                e.tee(I.l_e);
                e.op(W.i64_eqz);
                e.open(W.@"if", W.void_t);
                e.handBack(k, pc);
                e.close();
                e.get(I.l_e);
                e.addr();
                e.op(W.@"else");
                e.tlbHost(tlb_r_off);
                e.close();
            }

            /// The test of `tlbCheck` without leaving: pushes an i32, nonzero
            /// when the `size` bytes at `I.l_va` miss the TLB at `tlb_off`;
            /// `I.l_e` / `I.l_e32` then holds the entry's offset (its addend at
            /// `tlbAt(tlb_off) + 8` from there). An `if` on it is a miss arm: `hintUnlikely` it.
            pub fn tlbProbe(e: *Emit, tlb_off: u64, size: u64) void {
                e.tlbTag(tlb_off);
                e.get(I.l_va);
                if (size > 1) {
                    e.k64(size - 1);
                    e.op(W.i64_add);
                }
                e.k64(12);
                e.op(W.i64_shr_u);
                e.op(W.i64_ne);
            }

            /// Self-loop back edge: stop (pc = block start, done) when `I.poll`
            /// says so or when the budget does not cover another pass, else
            /// charge the pass and branch to the loop head. The self-loop's
            /// `loop` is the innermost open block when this is emitted at the
            /// terminator's top level (`I.emitOp` with self_loop). In a region
            /// (a self-loop that joined one as a guest) it is the branch to the
            /// running member's own start (`toMember`), whose loop is `rg.self`.
            pub fn backEdge(e: *Emit, b: *const Block) void {
                if (e.rg) |rg| return e.toMember(rg, rg.cur);
                I.poll(e);
                e.get(l_jl);
                e.k64(b.ninsn);
                e.op(W.i64_lt_u);
                e.op(W.i32_or);
                e.open(W.@"if", W.void_t);
                e.exit(b.pc, code_done_stop);
                e.brExit();
                e.close();
                e.get(l_jl);
                e.k64(b.ninsn);
                e.op(W.i64_sub);
                e.set(l_jl);
                // the loop head: an ISA may know state is dead there
                e.site = 1;
                if (@hasDecl(I, "syncHead")) I.syncHead(e) else I.sync(e);
                e.op(W.br);
                e.uleb(e.nest - 2); // the loop
            }

            /// if (l_npc == member t's pc) toMember(t)
            pub fn targetIf(e: *Emit, rg: *Region, t: usize) void {
                e.get(I.l_npc);
                e.k64(rg.block(t).pc);
                e.op(W.i64_eq);
                e.open(W.@"if", W.void_t);
                e.toMember(rg, t);
                e.close();
            }

            /// Branch to member t's checked entry. A branch to the start of the
            /// member being run (an indirect jump) needs no op or generation
            /// test, and continues in the member's own loop.
            pub fn toMember(e: *Emit, rg: *Region, t: usize) void {
                if (t == rg.cur) {
                    const b = rg.block(t);
                    I.poll(e);
                    e.get(l_jl);
                    e.k64(b.ninsn);
                    e.op(W.i64_lt_u);
                    e.op(W.i32_or);
                    e.open(W.@"if", W.void_t);
                    e.statInc(Jx.region_stop);
                    e.exit(b.pc, code_done_stop);
                    e.brExit();
                    e.close();
                    e.get(l_jl);
                    e.k64(b.ninsn);
                    e.op(W.i64_sub);
                    e.set(l_jl);
                    e.statInc(Jx.region_hops);
                    e.site = 1;
                    if (@hasDecl(I, "syncHead")) I.syncHead(e) else I.sync(e);
                    e.op(W.br);
                    e.uleb(e.nest - rg.self);
                    return;
                }
                if ((rg.block(t).pc ^ rg.block(rg.cur).pc) >> 12 != 0) e.statInc(Jx.region_cross);
                if (e.v2 and rg.cl[t] != rg.cl[rg.cur]) return e.transferV2(rg, t);
                const pos_cur: usize = if (e.v2) rg.pos[rg.cur] else rg.cur;
                const pos_t: usize = if (e.v2) rg.pos[t] else t;
                e.site = 2;
                if (@hasDecl(I, "syncToMember")) I.syncToMember(e, t) else if (@hasDecl(I, "syncTransfer")) I.syncTransfer(e) else I.sync(e);
                if (pos_t > pos_cur) {
                    // Structured forward branch directly to member t's checked entry,
                    // bypassing the dispatch loop and br_table indirect jump.
                    const nest_target = rg.top + 2 * @as(u32, @intCast(rg.k)) - 2 * @as(u32, @intCast(pos_t));
                    e.op(W.br);
                    e.uleb(e.nest - nest_target);
                } else {
                    e.k64(2 * @as(u64, pos_t));
                    e.set(l_next);
                    e.op(W.br);
                    e.uleb(e.nest - rg.top);
                }
            }

            /// Code ran that may have changed blocks or exec-TLB entries (an
            /// interpreter call that stored into decoded code or ran IC IVAU):
            /// the next checked entry into every member checks it again.
            pub fn forgetChecks(e: *Emit) void {
                if (e.rg == null) return;
                e.k64(0);
                e.set(l_g);
            }

            /// v2: leave the running member for member t (another one): make
            /// lazy state architectural, store what the member wrote, and call
            /// t's function (whose head is t's checked entry) in tail position.
            /// Without tail calls the call nests; past `v2_depth` levels the
            /// member leaves to `run` instead, with pc = t's start.
            fn transferV2(e: *Emit, rg: *Region, t: usize) void {
                e.statCx(Cx.v2_xfer);
                e.site = 2;
                I.sync(e);
                I.epilogue(e, e.use.?.*);
                // The member t's function names if its checked entry stops.
                e.curV2(rg);
                if (!e.tail) {
                    e.gget();
                    e.k32(v2_depth);
                    e.op(W.i32_ge_u);
                    e.open(W.@"if", W.void_t);
                    e.leaveV2(rg, rg.block(t).pc, code_done_stop);
                    e.close();
                    e.gget();
                    e.k32(1);
                    e.op(W.i32_add);
                    e.gset();
                }
                e.get(l_x);
                e.get(l_cpu);
                e.get(l_irq);
                e.get(l_jl);
                if (rg.pos[t] != 0) {
                    e.k64(@as(u64, rg.pos[t]) << v2_pos_shift);
                    e.op(W.i64_or);
                }
                if (e.tail) {
                    e.op(W.return_call);
                    e.uleb(1 + @as(u64, rg.cl[t]));
                    return;
                }
                e.call(1 + @as(u32, rg.cl[t]));
                e.gget();
                e.k32(1);
                e.op(W.i32_sub);
                e.gset();
                e.op(W.@"return");
            }

            /// v2: return to `run` from the running member's function with
            /// pc = npc and result code `code`, its registers already stored
            /// (or never loaded).
            fn leaveV2(e: *Emit, rg: *Region, npc: u64, code: u64) void {
                e.k64(npc);
                e.set(I.l_npc);
                e.storePc();
                e.curV2(rg);
                e.get(l_jl);
                e.k64(8);
                e.op(W.i64_shl);
                e.k64(code);
                e.op(W.i64_or);
                e.op(W.@"return");
            }

            fn storePc(e: *Emit) void {
                if (@hasDecl(I, "storePc")) return I.storePc(e);
                e.get(l_x);
                e.addr();
                e.get(I.l_npc);
                e.mem(W.i64_store, 3, 32 * 8);
            }

            /// v2: cpu.jit.cur = the running member's block (`lastBlock`).
            fn curV2(e: *Emit, rg: *Region) void {
                e.get(l_cpu);
                e.addr();
                e.get(l_cpu);
                e.k64(blocks_off + @as(u64, rg.idx[rg.cur]) * @sizeOf(Block));
                e.op(W.i64_add);
                e.mem(W.i64_store, 3, jit_off + @offsetOf(State, "cur"));
            }

            /// Side exit at op k of member b towards pc: refund the rest of b,
            /// then continue at a member or leave ("done": `run` refunds
            /// nothing).
            pub fn regionSide(e: *Emit, rg: *Region, pc: u64, k: usize, b: *const Block) void {
                const refund = b.ninsn - (k + 1);
                if (refund > 0) {
                    e.get(l_jl);
                    e.k64(refund);
                    e.op(W.i64_add);
                    e.set(l_jl);
                }
                if (rg.memberAt(pc)) |t| return e.toMember(rg, t);
                e.statInc(Jx.region_out);
                e.exit(pc, code_done_side);
                e.brExit();
            }

            /// At a function's single exit (registers stored, x[32] = l_npc),
            /// before `regionExit` names the member in cpu.jit.cur (l_cur must
            /// survive this code), with cap_chain: if the code is "done" (not
            /// code_syscall, and for x86 never a checked-entry stop,
            /// code_done_stop) and the transfer cache (`State.xfer`) has l_npc,
            /// go on to its block without returning to `run`: the region need
            /// not grow, the budget covers the block, `I.poll` (interrupts,
            /// the code epoch) says nothing stops it; then charge it, name it
            /// in cpu.jit.cur and cur_slot and transfer to its slot (a tail
            /// call, or with cap_tail clear through `enter`'s loop). Anything
            /// else returns to `run`, which does the rest (lookupSlow, the
            /// threshold, single steps, events). `side_ninsn`: a module of
            /// one block, whose side exits return code_side + k: refund the
            /// rest of the block here first (as `run` would), as a region's
            /// side exits do.
            /// The transfer-cache key of the target (`xfer_x86`).
            inline fn xferKey(e: *Emit) void {
                e.get(I.l_npc);
                if (x86_blocks) {
                    e.k64(xfer_x86);
                    e.op(W.i64_xor);
                }
            }

            pub fn chainOut(e: *Emit, side_ninsn: ?u64, can_grow: bool) void {
                if (!e.chain) return;
                if (side_ninsn) |ni| {
                    e.get(I.l_code);
                    e.k64(code_side);
                    e.op(W.i64_ge_u);
                    e.open(W.@"if", W.void_t);
                    e.get(l_jl);
                    e.k64(ni - 1 + code_side);
                    e.op(W.i64_add);
                    e.get(I.l_code);
                    e.op(W.i64_sub);
                    e.set(l_jl);
                    e.k64(code_done_side);
                    e.set(I.l_code);
                    e.close();
                }
                const lt = l_tg; // a region local of the core, free at the exit
                const xfer_off = jit_off + @offsetOf(State, "xfer");
                const xfer_mask: u64 = (xfer_sets - 1) << 5;
                // done, but not code_syscall (`run` raises the event), nor for x86
                // a checked-entry stop
                e.get(I.l_code);
                e.k64(code_done);
                e.op(W.i64_sub);
                e.k64((if (x86_blocks) code_done_stop else code_syscall) - code_done);
                e.op(W.i64_lt_u);
                e.open(W.@"if", W.void_t);
                e.open(W.block, W.void_t); // leave: return to run
                // 2-way MRU transfer cache probe (populated by `enter`,
                // invalidated on TLB flush / slot free / code invalidation):
                if (e.mem32) {
                    const xfer_abs = @intFromPtr(e.cpu()) + xfer_off;
                    const add_cpu = xfer_abs + 24 >= (1 << 31);
                    const xbase = if (add_cpu) xfer_off else xfer_abs;
                    if (add_cpu) {
                        e.get(l_cpu);
                        e.op(W.i32_wrap);
                    }
                    e.get(I.l_npc);
                    e.op(W.i32_wrap);
                    e.tee(I.l_e32);
                    e.k32(3);
                    e.op(W.i32_shl);
                    e.get(I.l_e32);
                    e.k32(8);
                    e.op(W.i32_shr_u);
                    e.op(W.i32_xor);
                    e.k32(@intCast(xfer_mask));
                    e.op(W.i32_and);
                    if (add_cpu) e.op(W.i32_add);
                    e.set(I.l_e32);
                    e.open(W.block, W.void_t); // hit
                    e.get(I.l_e32);
                    e.mem(W.i64_load, 3, xbase);
                    xferKey(e);
                    e.op(W.i64_eq);
                    e.open(W.@"if", W.void_t);
                    e.get(I.l_e32);
                    e.mem(W.i64_load, 3, xbase + 8);
                    e.set(lt);
                    e.op(W.br);
                    e.uleb(1); // hit
                    e.close();
                    e.get(I.l_e32);
                    e.mem(W.i64_load, 3, xbase + 16);
                    xferKey(e);
                    e.op(W.i64_ne);
                    e.op(W.br_if);
                    e.uleb(1); // miss -> leave (return to run, populates xfer)
                    e.get(I.l_e32);
                    e.mem(W.i64_load, 3, xbase + 24);
                    e.set(lt);
                    e.close(); // hit
                } else {
                    e.get(l_cpu);
                    e.get(I.l_npc);
                    e.k64(3);
                    e.op(W.i64_shl);
                    e.get(I.l_npc);
                    e.k64(8);
                    e.op(W.i64_shr_u);
                    e.op(W.i64_xor);
                    e.k64(xfer_mask);
                    e.op(W.i64_and);
                    e.op(W.i64_add);
                    e.set(I.l_e);
                    e.open(W.block, W.void_t); // hit
                    e.get(I.l_e);
                    e.addr();
                    e.mem(W.i64_load, 3, xfer_off);
                    xferKey(e);
                    e.op(W.i64_eq);
                    e.open(W.@"if", W.void_t);
                    e.get(I.l_e);
                    e.addr();
                    e.mem(W.i64_load, 3, xfer_off + 8);
                    e.set(lt);
                    e.op(W.br);
                    e.uleb(1); // hit
                    e.close();
                    e.get(I.l_e);
                    e.addr();
                    e.mem(W.i64_load, 3, xfer_off + 16);
                    xferKey(e);
                    e.op(W.i64_ne);
                    e.op(W.br_if);
                    e.uleb(1); // miss -> leave (return to run, populates xfer)
                    e.get(I.l_e);
                    e.addr();
                    e.mem(W.i64_load, 3, xfer_off + 24);
                    e.set(lt);
                    e.close(); // hit
                }
                // Hit: lt holds packed target info (boff:24 | ninsn:8 | slot:12 | member:4 | tidx:16)
                e.get(lt);
                e.k64(24);
                e.op(W.i64_shr_u);
                e.k64(0xff);
                e.op(W.i64_and);
                e.set(I.l_va); // target ninsn
                // Open regions count exit-growth hits on targets of another slot.
                if (can_grow) {
                    const own = l_next;
                    const h = l_g; // l_cur must survive for regionExit if chaining leaves
                    const hits_off = @offsetOf(Block, "jx") + @offsetOf(BlockState, "hits");
                    const cs_off = e.cpuAddr(jit_off + @offsetOf(State, "cur_slot"));
                    e.mem(W.i64_load32_u, 2, cs_off);
                    e.k64(0xfff);
                    e.op(W.i64_and);
                    e.set(own);
                    e.get(lt);
                    e.k64(32);
                    e.op(W.i64_shr_u);
                    e.k64(0xfff);
                    e.op(W.i64_and);
                    e.get(own);
                    e.op(W.i64_ne);
                    e.open(W.@"if", W.void_t);
                    e.get(l_cpu);
                    e.get(own);
                    e.k64(@sizeOf(PoolEntry));
                    e.op(W.i64_mul);
                    e.op(W.i64_add);
                    e.tee(own);
                    e.addr();
                    e.mem(W.i64_load, 3, e.cpu().priv.lay.pool + @offsetOf(PoolEntry, "page"));
                    e.k64(page_closed);
                    e.op(W.i64_and);
                    e.op(W.i64_eqz);
                    e.open(W.@"if", W.void_t);
                    e.get(l_cpu);
                    e.get(lt);
                    e.k64(0xffffff);
                    e.op(W.i64_and);
                    e.op(W.i64_add);
                    e.tee(I.l_e);
                    e.addr();
                    e.mem(W.i64_load32_u, 2, hits_off);
                    e.k64(1);
                    e.op(W.i64_add);
                    e.set(h);
                    e.get(h);
                    const gt_off = e.cpuAddr(jit_off + @offsetOf(State, "grow_threshold"));
                    e.mem(W.i64_load32_u, 2, gt_off);
                    // max(1, size >> 10)
                    e.get(own);
                    e.addr();
                    e.mem(W.i64_load16_u, 1, e.cpu().priv.lay.pool + @offsetOf(PoolEntry, "size"));
                    e.k64(10);
                    e.op(W.i64_shr_u);
                    e.set(own);
                    e.k64(1);
                    e.get(own);
                    e.get(own);
                    e.op(W.i64_eqz);
                    e.op(W.select); // size >> 10 == 0 ? 1 : size >> 10
                    e.op(W.i64_mul);
                    if (chain_grow_shift != 0) {
                        e.k64(chain_grow_shift);
                        e.op(W.i64_shl);
                    }
                    e.op(W.i64_ge_u);
                    e.op(W.br_if);
                    e.uleb(2); // leave
                    e.get(I.l_e);
                    e.addr();
                    e.get(h);
                    e.mem(W.i64_store32, 2, hits_off);
                    e.close();
                    e.close();
                }
                // the budget covers it, nothing stops it
                e.get(l_jl);
                e.get(I.l_va);
                e.op(W.i64_lt_u);
                e.op(W.br_if);
                e.uleb(0);
                I.poll(e);
                e.op(W.br_if);
                e.uleb(0);
                // charge, cur, cur_slot, tail-call target table slot
                e.get(l_jl);
                e.get(I.l_va);
                e.op(W.i64_sub);
                e.set(l_jl);
                const cur_off = e.cpuAddr(jit_off + @offsetOf(State, "cur"));
                e.get(l_cpu);
                e.get(lt);
                e.k64(0xffffff);
                e.op(W.i64_and);
                e.op(W.i64_add);
                e.mem(W.i64_store, 3, cur_off);
                const slot_off = e.cpuAddr(jit_off + @offsetOf(State, "cur_slot"));
                e.get(lt);
                e.k64(32);
                e.op(W.i64_shr_u);
                e.k64(0xffff);
                e.op(W.i64_and);
                e.mem(W.i64_store32, 2, slot_off);
                e.statCx(Cx.chained);
                if (e.tail) {
                    e.tailCallSlot(lt);
                } else {
                    // Unwind to enter before the next call so chains use constant stack.
                    e.get(l_jl);
                    e.k64(8);
                    e.op(W.i64_shl);
                    e.k64(code_chain);
                    e.op(W.i64_or);
                    e.op(W.@"return");
                }
                e.close(); // leave
                e.statCx(Cx.chain_left);
                e.close(); // if done
            }

            fn tailCallSlot(e: *Emit, lt: u32) void {
                e.get(l_x);
                e.get(l_cpu);
                e.get(l_irq);
                e.get(l_jl);
                e.get(lt);
                e.k64(48);
                e.op(W.i64_shr_u);
                if (e.mem32) e.op(W.i32_wrap);
                e.op(0x13); // return_call_indirect
                e.uleb(0); // type 0
                e.uleb(0); // table 0
            }

            /// -Dkwemu-stats: count JitStats.hb[Cx.base + i] (`Cx`).
            pub fn statCx(e: *Emit, i: usize) void {
                if (!kwemu.stats_on) return;
                e.statAt(priv_off + @offsetOf(@FieldType(Cpu, "priv"), "stats") + @offsetOf(kwemu.Stats, "jit") + @offsetOf(kwemu.JitStats, "hb") + 8 * (Cx.base + i));
            }

            /// -Dkwemu-stats: count Stats.jx[i] in the generated code.
            pub fn statInc(e: *Emit, i: usize) void {
                if (!kwemu.stats_on) return;
                e.statAt(priv_off + @offsetOf(@FieldType(Cpu, "priv"), "stats") + @offsetOf(kwemu.Stats, "jit") + @offsetOf(kwemu.JitStats, "jx") + 8 * i);
            }

            fn statAt(e: *Emit, off: u64) void {
                const a1 = e.cpuAddr(off);
                const a2 = e.cpuAddr(off);
                e.mem(W.i64_load, 3, a2);
                e.k64(1);
                e.op(W.i64_add);
                e.mem(W.i64_store, 3, a1);
            }
        };

        const l_next = I.l_region;
        const l_cur = I.l_region + 1;
        const l_tg = I.l_region + 2;
        const l_g = I.l_region + 3;

        /// Compile b (it got hot); true: `run` must look b up again before it
        /// runs anything (`windowClose`).
        noinline fn compile(cpu: *Cpu, b: *Block) bool {
            @branchHint(.cold);
            const st = &cpu.priv.jit;
            if (!I.supported(I.ops(cpu, b)[0])) {
                b.jx.st = never;
                st.skips += 1;
                return false;
            }
            // Compiled blocks' ops live in the tenured ring (kwemu.zig, `Layout`),
            // numbered on for good; when the numbers run out, everything
            // compiled goes (b's ops may go with it: look it up again).
            if (cpu.tenuredWorn()) {
                cpu.resetTenured();
                if (b.op == kwemu.op_gone) return true;
            }
            windowOpen(cpu);
            // An interrupt that is already pending (an IPI sent just before the
            // window opened, whose sender may now be waiting) is taken first: the
            // block runs interpreted this pass, and its next pass compiles it.
            if (cpu.irq_pending) |p| {
                if (p.* != 0) return windowClose(cpu);
            }
            // The ring keeps dropping blocks that get hot again: the caches
            // take the larger layout, and b is gone with every other block.
            const forced = options.cache_grow_after != 0 and st.compiles >= options.cache_grow_after and cpu.cache_size < cpu.priv.grow.max;
            if (cpu.growDue() or forced) {
                // (Another CPU's kernel may clear cache_hold after it took the
                // bytes back: acquire, so that its last accesses to them come
                // before the grown caches write them; read again at the next
                // compile.)
                if (@atomicLoad(u32, &cpu.cache_hold, .acquire) == 0) {
                    cpu.grow();
                    _ = windowClose(cpu);
                    return true;
                }
                cpu.cache_ask = 1;
            }
            var rg: Region = .{ .cpu = cpu };
            gatherRegion(cpu, b, &rg);
            install(cpu, &rg, b.pc >> 12, null, 0);
            // Making room in the tenured ring may have dropped b's ops.
            return windowClose(cpu) or b.op == kwemu.op_gone;
        }

        /// Compile region `rg` (member 0 first) into a free pool entry for virtual
        /// page `page` and make it the home of every member that is not compiled
        /// elsewhere (the others are guests: their code is copied into this module,
        /// but `run` keeps entering them through their own region).
        /// `grow`: rg is the region in pool entry grow.? with a block added. If it
        /// does not fit the buffer, that region stays as it is (closed) instead of
        /// being cut: a cut would drop members, which then run interpreted until
        /// they get hot again; it also stays, closed, if the host refuses the
        /// new module, and is freed only once that is compiled. Otherwise member
        /// 0 is the block that got hot, which is never compiled again if this
        /// fails. Called inside the window
        /// (`windowOpen`).
        fn install(cpu: *Cpu, rg: *Region, page: u64, grow: ?u32, min_grow_n: usize) void {
            const st = &cpu.priv.jit;
            const b: *Block = &cpu.blocks()[rg.idx[0]];
            const hot = grow == null;
            // A module that does not fit the buffer is emitted again with less in
            // it: a region drops the members found last, down to b alone, and then
            // b is emitted for a shorter prefix (the rest is handed back), so a
            // block of many large ops is still compiled. Either way no other block
            // joins this region later (it would only push others out). Every retry
            // emits strictly less, so this ends; a module that did not fit is never
            // handed to the host. The code does not depend on the pool entry, so it
            // is emitted before one is taken.
            // Emit first, and tenure only the members that actually fit in the
            // emit buffer: avoids evicting live tenured blocks for members that
            // overflow and are dropped. Each member's `checkedEntry` reserves a
            // 5-byte i32.const for its op number, patched once tenured.
            var closed = false;
            var limit: usize = b.n;
            var len: usize = 0;
            while (true) {
                const saved_idx = rg.idx;
                len = while (true) {
                    var work_rg = rg.*;
                    if (work_rg.n > 1) orderRegionRpo(cpu, &work_rg);
                    const b0 = if (work_rg.n > 1) work_rg.block(0) else b;
                    if (emitModuleClosed(cpu, b0, if (work_rg.n > 1) &work_rg else null, &limit, closed)) |n| {
                        if (work_rg.n > 1) {
                            rg.idx = work_rg.idx;
                            rg.op_patch = work_rg.op_patch;
                        }
                        break n;
                    } else |e| switch (e) {
                        error.Unsupported => {
                            if (hot) b.jx.st = never;
                            st.skips += 1;
                            return;
                        },
                        error.Overflow => {
                            closed = true;
                            rg.idx = saved_idx;
                            if (grow) |g| {
                                if (rg.n > min_grow_n) {
                                    rg.n = @max(min_grow_n, rg.n - 1);
                                    continue;
                                }
                                // (`fpRelevel` of a block of its own.)
                                if (rg.n == 1 and limit > 1) {
                                    limit = limit * 3 / 4;
                                    continue;
                                }
                                pool(cpu)[g].page |= page_closed;
                                return;
                            }
                            if (rg.n > 1) {
                                rg.n = if (rg.n > 4) rg.n * 3 / 4 else rg.n - 1;
                                st.shortened += 1;
                            } else if (limit > 1) {
                                limit = limit * 3 / 4;
                                st.shortened += 1;
                            } else {
                                b.jx.st = never;
                                st.fails += 1;
                                return;
                            }
                        },
                    }
                };
                for (rg.idx[0..rg.n]) |x| {
                    const m = &cpu.blocks()[x];
                    cpu.tenure(m, I.slots(m));
                }
                if (b.op == kwemu.op_gone) return;
                var kept: usize = 0;
                for (rg.idx[0..rg.n]) |x| {
                    if (cpu.blocks()[x].op == kwemu.op_gone) continue;
                    rg.idx[kept] = x;
                    kept += 1;
                }
                if (kept == rg.n) break;
                // Rare: tenuring a new member evicted an already-tenured member
                // of this region; re-emit once with the surviving members.
                rg.n = kept;
            }
            if (rg.n > 1) {
                for (0..rg.n) |m| {
                    Emit.patchSleb32(&st.buf, rg.op_patch[m], @bitCast(cpu.blocks()[rg.idx[m]].op));
                }
            }
            // (This may take the region being grown, or making room in the
            // tenured ring may have freed it already.)
            const i = allocSlot(cpu);
            // A guest-only module would never be entered (cut down to its
            // guests). The members at home in the region being grown move here.
            var home = false;
            for (rg.idx[0..rg.n]) |x| {
                const m = &cpu.blocks()[x];
                home = home or m.jx.st < compiled or (grow != null and slotOf(m) == grow.? + 1);
            }
            if (!home) return;
            st.max_bytes = @max(st.max_bytes, @as(u32, @intCast(len)));
            // What a region's size decides (`noteHot`) is its code: the branch
            // hints, which an engine may skip, do not count.
            pool(cpu)[i].size = @intCast(len - @as(*const Emit, @ptrCast(&cpu.priv.emit)).hint_len);
            const r = kw_host_jit_compile(&st.buf, len, tableSlot(i), compile_warm);
            if (r < 0) {
                if (grow) |g| {
                    pool(cpu)[g].page |= page_closed;
                } else if (hot) {
                    b.jx.st = never;
                }
                st.fails += 1;
                return;
            }
            if (grow) |g| {
                if (pool(cpu)[g].owner != 0) freeSlot(cpu, g, .exit_grow);
                st.exit_grows += 1;
            }
            costShift(st, r);
            pool(cpu)[i].owner = rg.idx[0] + 1;
            pool(cpu)[i].fp_level = st.fp_emit_level;
            pool(cpu)[i].fp_miss = 0;
            pool(cpu)[i].span_insns = 0;
            pool(cpu)[i].fp_up = if (st.fp_emit_can) 0 else fp_no_raise;
            pool(cpu)[i].fp_hold = st.fp_emit_hold;
            pool(cpu)[i].iv_miss = 0;
            pool(cpu)[i].iv_up = 0;
            pool(cpu)[i].iv_sites = if (@hasDecl(I, "ivSites")) I.ivSites(@ptrCast(&cpu.priv.emit)) else 0;
            // A self-loop's own module takes no members either: `findRegion` would
            // otherwise pull it into the next region of its page (kbench fp's dgemm
            // loop: 457 MIPS as a member, 540 on its own).
            if (rg.n == 1 and selfLoop(cpu, b)) closed = true;
            if (rg.n >= @min(st.region_max, max_members)) closed = true;
            pool(cpu)[i].page = page | isa_page | (if (closed) page_closed else 0);
            for (0..max_members) |m| {
                pool(cpu)[i].members[m] = if (m < rg.n) @intCast(rg.idx[m] + 1) else 0;
                if (m >= rg.n) continue;
                const x = &cpu.blocks()[rg.idx[m]];
                pool(cpu)[i].member_op[m] = @truncate(x.op);
                if (x.jx.st < compiled) {
                    x.jx.st = memberSt(i, m) | ref_bit;
                    x.jx.hits = 0; // `ivCount`'s; from now on `noteHot`'s
                }
            }
            st.members_total += rg.n;
            st.compiles += 1;
        }

        /// `run` is about to enter compiled block `b` right after compiled code of
        /// the region in pool entry `s` left (terminator or side exit) towards it.
        /// Cheap unless b is compiled in another region. True: a grow compiled, and
        /// `run` must look b up again (`windowClose`).
        pub inline fn noteExit(cpu: *Cpu, s: u32, b: *Block) bool {
            if (b.jx.st < compiled or b.jx.st & slot_mask == s) return false;
            // noteHot's first test, inline: most such exits leave closed regions.
            if (pool(cpu)[s].page & (page_closed | page_x86) != isa_page) return false;
            return noteHot(cpu, s, b);
        }

        /// Region growth along hot exits: a block compiled in another region
        /// (on any page, the region's own included) that `run` entered
        /// `grow_threshold` times per KiB of the region's module right after a
        /// region left towards it, joins the region that left last as a guest
        /// member (it keeps its own module, which `run` still enters). Calls,
        /// returns and jumps into other pages (libc, PLT stubs, functions that
        /// span pages), blocks of the page compiled into other modules, and
        /// self-loops entered from the region (their module stays their home)
        /// then stay inside one module. Closed or full regions are left alone
        /// (`noteExit` tests closed ones before the call).
        /// Compiled, valid, usable block at pc `t` that can join a growing region
        /// as a guest member (excluding self-loops so their own module stays hot).
        fn hotGuest(cpu: *Cpu, t: u64) ?u32 {
            const set = cpu.blockSetFor(x86_blocks, t);
            for (cpu.blocks()[set..][0..kwemu.block_ways], set..) |*c, i| {
                if (c.pc != t) continue;
                if (c.jx.st < compiled or !usable(cpu, c) or !current(cpu, c) or selfLoop(cpu, c)) return null;
                return @intCast(i);
            }
            return null;
        }

        noinline fn noteHot(cpu: *Cpu, s: u32, b: *Block) bool {
            const st = &cpu.priv.jit;
            // Called on every such exit: only the cheap tests before counting.
            if (pool(cpu)[s].page & (page_closed | page_x86) != isa_page) return false;
            b.jx.hits += 1;
            // A grow recompiles the whole region: the bigger it is, the more exits
            // it takes (grow_threshold per KiB of module).
            const need = st.grow_threshold *| @max(1, pool(cpu)[s].size >> 10);
            if (b.jx.hits < need) return false;
            b.jx.hits = 0;
            // Already a member with this decode: the region stopped before it
            // (budget, interrupt, a page revalidated since).
            const me = blockIndex(cpu, b) + 1;
            for (pool(cpu)[s].members, pool(cpu)[s].member_op) |m, o| {
                if (m == me and o == @as(u16, @truncate(b.op))) return false;
            }
            const limit = @min(st.region_max, max_members);
            var rg: Region = .{ .cpu = cpu };
            for (pool(cpu)[s].members) |m| {
                if (m != 0 and stays(cpu, m - 1, pool(cpu)[s].page)) addMember(&rg, m - 1);
            }
            if (rg.n == 0 or rg.n >= limit) {
                pool(cpu)[s].page |= page_closed; // full: stop counting its exits
                return false;
            }
            const orig_n = rg.n;
            addMember(&rg, blockIndex(cpu, b));
            const min_grow_n = rg.n;
            const batch_cap = @min(limit, min_grow_n + 4);
            // Batched grow: also pull other warm compiled targets already climbing
            // toward grow from existing members, plus compiled 1-hop direct targets
            // of the newly added guest `b`, collapsing multi-step grows into one.
            const warm_hits = @max(1, need >> 2);
            for (0..orig_n) |mi| {
                if (rg.n >= batch_cap) break;
                const m = rg.block(mi);
                for (I.ops(cpu, m)) |o| {
                    for (I.targets(o, m)) |t| {
                        if (rg.n >= batch_cap) break;
                        if (t) |pc| if (hotGuest(cpu, pc)) |ci| {
                            const c = &cpu.blocks()[ci];
                            if (c.jx.hits >= warm_hits) {
                                c.jx.hits = 0;
                                addMember(&rg, ci);
                            }
                        };
                    }
                }
            }
            var q: usize = orig_n;
            while (q < rg.n and rg.n < batch_cap) : (q += 1) {
                const m = rg.block(q);
                for (I.ops(cpu, m)) |o| {
                    for (I.targets(o, m)) |t| {
                        if (rg.n >= batch_cap) break;
                        if (t) |pc| if (hotGuest(cpu, pc)) |ci| {
                            cpu.blocks()[ci].jx.hits = 0;
                            addMember(&rg, ci);
                        };
                    }
                }
            }
            windowOpen(cpu);
            install(cpu, &rg, pool(cpu)[s].page, s, min_grow_n);
            // Making room in the tenured ring may have dropped b's ops.
            return windowClose(cpu) or b.op == kwemu.op_gone;
        }

        /// The budget or an interrupt stopped `run` and the module in pool
        /// entry s ran last. These stops sample the running code by its
        /// instructions, so a module that is often here is hot, and what
        /// follows costs compiled code nothing: below the FP level it could
        /// have now, it is noted for `fpRelevel` at the fp_sample_limit-th
        /// stop. (Not compiled here: an interrupt may be waiting.)
        pub fn fpSample(cpu: *Cpu, s: u32) void {
            if (!@hasDecl(I, "fpStateLevel") or s >= cpu.priv.lay.npool) return;
            const p = &pool(cpu)[s];
            if (p.owner == 0 or p.fp_up == fp_no_raise or p.fp_level >= I.fpStateLevel(cpu)) return;
            const again = relevelSlot(cpu);
            if (fpTime(cpu.icount) < p.fp_hold or again.* != 0) return;
            p.fp_up += 1;
            if (p.fp_up < fp_sample_limit) return;
            p.fp_up = 0;
            again.* = s + 1;
        }

        /// `run` starts: compile the module that `fpHandBack`, `fpSample` or
        /// `spanHandBack` noted again
        /// at the level that the FP state (maybe another task's
        /// now) and its members' caps allow. It keeps its members: freed
        /// blocks would run interpreted until each is hot again and then
        /// gather into other, often smaller, regions.
        pub inline fn fpRelevel(cpu: *Cpu) void {
            if (relevelSlot(cpu).* != 0) fpRelevelSlot(cpu);
        }

        inline fn relevelSlot(cpu: *Cpu) *u32 {
            return if (x86_blocks) &cpu.priv.jit.x86_again else &cpu.priv.jit.fp_again;
        }

        noinline fn fpRelevelSlot(cpu: *Cpu) void {
            @branchHint(.cold);
            const st = &cpu.priv.jit;
            const again = relevelSlot(cpu);
            const s = again.* - 1;
            again.* = 0;
            if (s >= cpu.priv.lay.npool) return; // (the pool never shrinks)
            const p = &pool(cpu)[s];
            if (p.owner == 0) return;
            // A module of the other front end has taken the entry since.
            if (p.page & page_x86 != if (x86_blocks) page_x86 else 0) return;
            const old = p.fp_level;
            // (Its blocks were capped, or one was marked `calls`.)
            const lower = p.fp_miss >= fp_miss_limit;
            const narrow = p.span_insns >= span_insns_limit;
            // (A module that could not be raised is still lowered.)
            if (!lower and !narrow and p.fp_up == fp_no_raise) return;
            var level = if (@hasDecl(I, "fpStateLevel")) I.fpStateLevel(cpu) else old;
            var hold: u32 = 0;
            var rg: Region = .{ .cpu = cpu };
            for (p.members, p.member_op) |m, o| {
                if (m == 0) continue;
                const b = &cpu.blocks()[m - 1];
                if (@as(u16, @truncate(b.op)) != o or !stays(cpu, m - 1, p.page)) continue; // another block now
                level = fpCapped(cpu, b.pc, level, &hold);
                addMember(&rg, m - 1);
            }
            if (!lower and !narrow and level <= old) {
                p.fp_hold = hold; // a cap from another module with the block
                return;
            }
            const n = st.exit_grows;
            if (rg.n != 0) {
                windowOpen(cpu);
                install(cpu, &rg, p.page & ~page_closed, s, rg.n);
                // `run` has looked no block up yet.
                _ = windowClose(cpu);
            }
            if (st.exit_grows != n) {
                st.exit_grows = n; // no added block
                if (!lower and level > old) st.fp_raises += 1;
            } else if (p.owner != 0 and p.fp_level == old) {
                // It did not fit (a lower level's code is larger) or the host
                // refused it.
                if (lower or narrow) freeSlot(cpu, s, .other) else p.fp_up = fp_no_raise;
            }
        }

        /// A decoded block that may be a region member: a self-loop only as a
        /// guest (compiled in its own module).
        fn usable(cpu: *Cpu, b: *const Block) bool {
            // A guest's block-table entry may have been evicted and reused by
            // the other front end. Check identity before interpreting its ops.
            return b.pc != std.math.maxInt(u64) and b.op != kwemu.op_gone and
                cpu.blockSetFor(x86_blocks, b.pc) == (@as(usize, blockIndex(cpu, b)) & ~@as(usize, kwemu.block_ways - 1)) and
                I.supported(I.ops(cpu, b)[0]) and
                (b.jx.st >= compiled or !selfLoop(cpu, b));
        }

        /// Whether the block in block-table entry `i`, which a member of the
        /// region of `page` (PoolEntry.page) had, may be a member of the module
        /// that replaces it. The entry may hold another block by now, which does
        /// no harm unless it is code of the other mode: an i386 member's exits
        /// store a 32-bit RIP, and a module has one epilogue for all.
        fn stays(cpu: *Cpu, i: u32, page: u64) bool {
            const b = &cpu.blocks()[i];
            return usable(cpu, b) and (!x86_blocks or ((b.pc >> 12) ^ page) & page_i386 == 0);
        }

        /// What an interpreted instruction counts towards the threshold: an
        /// x86 one twice, so x86 blocks compile after half as many (their
        /// decoded tier is slower next to their compiled code; x64.md).
        pub const count_rate = if (x86_blocks) 2 else 1;

        /// A pass through `b` is about to run: whether it runs compiled. Counts the
        /// pass towards the threshold and compiles the block once it is hot. One
        /// load and no store for a block that is never compiled.
        pub inline fn ready(cpu: *Cpu, b: *Block) Go {
            const s = b.jx.st;
            if (s >= compiled) return .compiled;
            if (s == never) return .interp;
            const n: u32 = @as(u32, b.ninsn) * count_rate;
            if (s > n) {
                b.jx.st = s - n;
                return .interp;
            }
            if (compile(cpu, b)) return .again;
            return if (b.jx.st >= compiled) .compiled else .interp;
        }

        /// Statistics: how the compiled pass of `b` that returned `code` left it:
        /// 0 = handed back, else Jx.exit_*.
        pub fn countExit(cpu: *Cpu, b: *const Block, code: u32) u32 {
            jx(cpu, Jx.entries, 1);
            const kind: u32 = if (code < code_done)
                Jx.handbacks
            else if (code >= code_side or code == code_done_side)
                Jx.exit_side
            else if (code == code_done_stop or code == code_retry)
                Jx.exit_stop
            else if (I.indirect(I.ops(cpu, b)[b.n - 1]))
                Jx.exit_jalr
            else
                Jx.exit_direct;
            jx(cpu, kind, 1);
            if (code == code_done_side) jx(cpu, Jx.exit_side_region, 1);
            return if (kind == Jx.handbacks) 0 else kind;
        }

        /// Statistics: block `b` runs after a compiled pass of `from` that left it
        /// the way `kind` (countExit) says.
        pub fn countNext(cpu: *Cpu, kind: u32, from: *const Block, b: *const Block, slot: u32) void {
            const xr: Xr = switch (kind) {
                Jx.exit_side => .side,
                Jx.exit_jalr => .jalr,
                Jx.exit_stop => .stop,
                else => .direct,
            };
            var nx: Nx = if (b == from) .self else if (b.jx.st == never) .never else .interp;
            if (kind != Jx.exit_stop) {
                const same_page = (from.pc ^ b.pc) >> 12 == 0;
                const i = Jx.next + 4 * @as(usize, @intFromBool(kind == Jx.exit_jalr)) + 2 * @as(usize, @intFromBool(same_page)) + @intFromBool(b.jx.st >= compiled);
                jx(cpu, i, 1);
                if (b == from) jx(cpu, Jx.next_self, 1);
                if (b.jx.st == never) jx(cpu, Jx.next_never, 1);
            }
            if (b.jx.st >= compiled) {
                const s = b.jx.st & slot_mask;
                const st = &cpu.priv.jit;
                const nc: Nx = if (s == slot)
                    .same_region
                else if (pool(cpu)[s].members[1] == 0 and selfLoop(cpu, b))
                    .selfloop
                else full: {
                    var n: usize = 0;
                    for (pool(cpu)[slot].members) |m| n += @intFromBool(m != 0);
                    break :full if (pool(cpu)[slot].page & page_closed != 0 or n >= st.region_max) .other_full else .other;
                };
                if (kind != Jx.exit_stop) switch (nc) {
                    .same_region => jx(cpu, Jx.next_same_region, 1),
                    .selfloop => jx(cpu, Jx.next_selfloop, 1),
                    .other => jx(cpu, Jx.next_other_region, 1),
                    .other_full => {
                        jx(cpu, Jx.next_other_region, 1);
                        jx(cpu, Jx.next_other_full, 1);
                    },
                    else => unreachable,
                };
                if (nx != .self) nx = nc;
            }
            jx(cpu, Jx.next_by + Jx.n_nx * @as(usize, @intFromEnum(xr)) + @intFromEnum(nx), 1);
        }

        /// Translate block `b`, at most its first `limit.*` ops, or region `rg`
        /// (whose member 0 is b; members are emitted in full and `limit` only
        /// reports b's translated prefix), into a module in cpu.priv.jit.buf;
        /// returns its length. On error.Overflow, `limit.*` is the number of ops of
        /// b that were emitted.
        pub fn emitModule(cpu: *Cpu, b: *const Block, rg: ?*Region, limit: *usize) Error!usize {
            return emitModuleClosed(cpu, b, rg, limit, false);
        }

        /// A fresh Emit in cpu.priv.emit: the emission state (with the
        /// ISA's planner scratch) stays off the kernel stack. One module is
        /// emitted at a time per CPU, as in `buf`.
        fn newEmit(cpu: *Cpu, rg: ?*Region) *Emit {
            comptime std.debug.assert(@sizeOf(Emit) <= emit_size and @alignOf(Emit) <= 8);
            const e: *Emit = @ptrCast(&cpu.priv.emit);
            e.* = Emit.init(&cpu.priv.jit, rg);
            return e;
        }

        fn emitModuleClosed(cpu: *Cpu, b: *const Block, rg: ?*Region, limit: *usize, closed: bool) Error!usize {
            const all = I.ops(cpu, b);
            var u: usize = 0;
            const lim = if (rg != null) all.len else limit.*;
            while (u < all.len and u < lim and I.supported(all[u])) u += 1;
            if (u == 0) return error.Unsupported;
            limit.* = u;
            cpu.priv.jit.fp_emit_level = 0;
            cpu.priv.jit.fp_emit_can = false;
            cpu.priv.jit.fp_emit_hold = 0;
            const max_m = @min(cpu.priv.jit.region_max, max_members);
            if (rg) |r| if (cpu.priv.jit.caps & cap_v2 != 0) {
                if (try emitRegionV2(cpu, r, closed or r.n >= max_m)) |len| return len;
            };
            const full = u == all.len;
            const self_loop = rg == null and full and I.selfLoop(all[all.len - 1], b);
            const can_grow = !closed and !self_loop and (if (rg) |r| r.n < max_m else max_m > 1);

            const e = newEmit(cpu, rg);
            e.self_loop = self_loop;
            if (@hasDecl(I, "beginModule")) I.beginModule(e, cpu, b, rg);
            if (@hasDecl(I, "fpBegin")) I.fpBegin(e, cpu, b, rg);
            // b's per-member state (a region's members set their own).
            I.beginMember(e, all[0..u]);
            // A region's prologue and epilogue cover the union over its members:
            // one member may enter another without returning. Every register the
            // code writes is loaded as well: a hand-back writes all of them back,
            // including those the executed part did not reach.
            var use = I.blockUse(all[0..u]);
            if (rg) |r| regionUse(cpu, r, &use);
            const nfn: u32 = 1 + I.helperCount(e, use);

            e.ops(&.{ 0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00 });
            // Type 0 is f and table calls. Type 1 is the ISA's all-i64 helper signature.
            const helper_params: u8 = if (@hasDecl(I, "helperParams")) I.helperParams(e) else 3;
            e.ops(&.{ 0x01, 13 + helper_params, 0x02, 0x60, 0x04, W.i64_t, W.i64_t, W.i64_t, W.i64_t, 0x01, W.i64_t });
            e.ops(&.{ 0x60, helper_params });
            for (0..helper_params) |_| e.op(W.i64_t);
            e.ops(&.{ 0x01, W.i64_t });
            // import env.memory: memory64 (flags 4) or memory32, min 0; a shared
            // memory (flags | 3) needs a maximum, which an import matches when the
            // memory's is not larger: 65536 pages (4 GiB) for memory32, 262144
            // (16 GiB, the kernel's --max-memory) for memory64.
            // With cap_table also env.table: funcref, min 0, table64 unless the
            // kernel was lowered (memory64 and table64 lowering go together).
            const table_len = 14; // the entry below
            const mem_len: u8 = if (e.shared) 0x12 else 0x0f;
            e.ops(&.{ 0x02, mem_len + (if (e.table) @as(u8, table_len) else 0), if (e.table) 0x02 else 0x01 });
            e.ops(&.{ 0x03, 'e', 'n', 'v', 0x06, 'm', 'e', 'm', 'o', 'r', 'y', 0x02 });
            if (e.shared)
                e.ops(&.{ if (e.mem32) 0x03 else 0x07, 0x00, 0x80, 0x80, if (e.mem32) 0x04 else 0x10 })
            else
                e.ops(&.{ if (e.mem32) 0x00 else 0x04, 0x00 });
            if (e.table) {
                e.ops(&.{ 0x03, 'e', 'n', 'v', 0x05, 't', 'a', 'b', 'l', 'e', 0x01, 0x70 });
                e.ops(&.{ if (e.mem32) 0x00 else 0x04, 0x00 });
            }
            // functions: f (type 0), then the helpers (type 1)
            e.ops(&.{ 0x03, @intCast(1 + nfn), @intCast(nfn), 0x00 });
            for (1..nfn) |_| e.op(0x01);
            // the helpers' status word: global 0, mutable i32 (not exported)
            if (nfn > 1) e.ops(&.{ 0x06, 0x06, 0x01, 0x7f, 0x01, W.i32_const, 0x00, W.end });
            // export "f"
            e.ops(&.{ 0x07, 0x05, 0x01, 0x01, 'f', 0x00, 0x00 });
            const code_at = e.pos;
            e.op(0x0a);
            const code_sec = e.reserve();
            e.uleb(nfn);
            const body = e.reserve();
            e.body = e.pos;
            I.locals(e, rg != null);

            // cpu == 0 (never from `run`): warm helpers and return without
            // memory accesses. The host calls f inside kw_host_jit_compile,
            // so that an engine that compiles a
            // function only at its first call (V8) does it there, inside the
            // jit_busy window, instead of in `run`'s first call (kw_emu.h).
            e.get(l_cpu);
            e.op(W.i64_eqz);
            e.open(W.@"if", W.void_t);
            if (@hasDecl(I, "warmHelpers")) I.warmHelpers(e);
            e.k64(0);
            e.op(W.@"return");
            e.close();

            e.use = &use;
            I.prologue(e, use);
            e.open(W.block, W.void_t); // exit
            if (rg) |r| {
                if (@hasDecl(I, "beginRegion")) I.beginRegion(e, cpu, r, use);
                emitMembers(e, cpu, r);
            } else {
                if (@hasDecl(I, "fpEntry")) I.fpEntry(e, b, all[0..u]);
                if (self_loop) {
                    if (@hasDecl(I, "loopPreheader")) I.loopPreheader(e, b, all[0..u]);
                    e.open(W.loop, W.void_t);
                    if (@hasDecl(I, "loopHead")) I.loopHead(e, b);
                }
                var pc = b.pc;
                for (all[0..u], 0..) |o, k| {
                    I.emitOp(e, o, k, pc, b, self_loop);
                    pc = I.nextPc(o, pc);
                }
                if (!full) e.handBack(u, pc);
                if (self_loop) e.close();
            }
            e.close();

            // epilogue: write back, pc, return (jl << 8) | code
            I.epilogue(e, use);
            e.storePc();
            e.chainOut(if (rg == null) b.ninsn else null, can_grow);
            if (rg != null) regionExit(e);
            e.get(l_jl);
            e.k64(8);
            e.op(W.i64_shl);
            e.get(I.l_code);
            e.op(W.i64_or);
            e.op(W.end);
            e.patch(body);
            e.body = 0;
            I.emitHelpers(e);
            e.patch(code_sec);
            if (!e.ok) return error.Overflow;
            const moved = e.hintSection(code_at);
            // `install` patches the members' op numbers in afterwards.
            if (rg) |r| for (r.op_patch[0..r.n]) |*at| {
                at.* += moved;
            };
            return e.pos;
        }

        /// Module format v2 for region `rg` (cap_v2). The members are split
        /// into clusters: the strongly connected components of the branches
        /// between them (`I.clusterEdges`: jumps, side exits, fall-throughs,
        /// a call's return site, an indirect jump to every member; not the
        /// callee of a call, nor a return), so a loop stays in one function.
        /// Function 0 is `f`, which calls the cluster function of the member
        /// `run` entered (cpu.jit.cur); function 1 + c is cluster c, a v1
        /// region body over its members (registers in locals, loaded in its
        /// prologue and stored at its exit, a `loop` over a `br_table`, a
        /// checked entry per member). A branch to a member of another cluster
        /// stores the running cluster's registers and calls that cluster's
        /// function (`transferV2`), which enters the member through its
        /// checked entry; jl carries the member's position (`v2_pos_shift`).
        /// A region that is a single cluster is emitted as v1 (null).
        fn emitRegionV2(cpu: *Cpu, rg: *Region, closed: bool) Error!?usize {
            const n = rg.n;
            // Edges and their transitive closure (n <= max_members bits).
            var reach: [max_members]u32 = undefined;
            for (0..n) |m| {
                const b = rg.block(m);
                var r: u32 = 0;
                const all = I.ops(cpu, b);
                for (all) |o| {
                    if (!I.supported(o)) break;
                    const ed = I.clusterEdges(o, b);
                    if (ed.all) r |= (@as(u32, 1) << @intCast(n)) - 1;
                    for (ed.t) |t| if (t) |pc| if (rg.memberAt(pc)) |x| {
                        r |= @as(u32, 1) << @intCast(x);
                    };
                }
                reach[m] = r;
            }
            for (0..n) |k| for (0..n) |i| {
                if (reach[i] & (@as(u32, 1) << @intCast(k)) != 0) reach[i] |= reach[k];
            };
            var nc: u8 = 0;
            var size: [max_members]u8 = undefined;
            for (0..n) |m| {
                const me = @as(u32, 1) << @intCast(m);
                var c: ?u8 = null;
                for (0..m) |j| {
                    const jb = @as(u32, 1) << @intCast(j);
                    if (reach[m] & jb != 0 and reach[j] & me != 0) {
                        c = rg.cl[j];
                        break;
                    }
                }
                if (c) |x| {
                    rg.cl[m] = x;
                    rg.pos[m] = size[x];
                    size[x] += 1;
                } else {
                    rg.cl[m] = nc;
                    rg.pos[m] = 0;
                    size[nc] = 1;
                    nc += 1;
                }
            }
            if (nc == 1) return null;

            const e = newEmit(cpu, rg);
            if (@hasDecl(I, "beginModule")) I.beginModule(e, cpu, rg.block(0), rg);
            e.v2 = true;
            var region_use: Use = .{};
            regionUse(cpu, rg, &region_use);
            const nh = I.helperCount(e, region_use);
            if (@hasDecl(I, "setHelperBase")) I.setHelperBase(e, 1 + @as(u32, nc));

            e.ops(&.{ 0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00 });
            // Type 0: entries and clusters. Type 1: ISA helpers.
            const hp: u8 = if (@hasDecl(I, "helperParams")) I.helperParams(e) else 3;
            e.ops(&.{ 0x01, 13 + hp, 0x02, 0x60, 0x04, W.i64_t, W.i64_t, W.i64_t, W.i64_t, 0x01, W.i64_t, 0x60, hp });
            for (0..hp) |_| e.op(W.i64_t);
            e.ops(&.{ 0x01, W.i64_t });
            // imports: as emitModule
            const table_len = 14;
            const mem_len: u8 = if (e.shared) 0x12 else 0x0f;
            e.ops(&.{ 0x02, mem_len + (if (e.table) @as(u8, table_len) else 0), if (e.table) 0x02 else 0x01 });
            e.ops(&.{ 0x03, 'e', 'n', 'v', 0x06, 'm', 'e', 'm', 'o', 'r', 'y', 0x02 });
            if (e.shared)
                e.ops(&.{ if (e.mem32) 0x03 else 0x07, 0x00, 0x80, 0x80, if (e.mem32) 0x04 else 0x10 })
            else
                e.ops(&.{ if (e.mem32) 0x00 else 0x04, 0x00 });
            if (e.table) {
                e.ops(&.{ 0x03, 'e', 'n', 'v', 0x05, 't', 'a', 'b', 'l', 'e', 0x01, 0x70 });
                e.ops(&.{ if (e.mem32) 0x00 else 0x04, 0x00 });
            }
            // functions: f and the clusters, all type 0
            e.op(0x03);
            const fsec = e.reserve();
            e.uleb(1 + @as(u64, nc) + nh);
            for (0..1 + @as(usize, nc)) |_| e.op(0x00);
            for (0..nh) |_| e.op(0x01);
            e.patch(fsec);
            // without tail calls: global 0, the nesting depth of cluster calls
            if (!e.tail) e.ops(&.{ 0x06, 0x06, 0x01, 0x7f, 0x01, W.i32_const, 0x00, W.end });
            e.ops(&.{ 0x07, 0x05, 0x01, 0x01, 'f', 0x00, 0x00 });
            e.op(0x0a);
            const code_sec = e.reserve();
            e.uleb(1 + @as(u64, nc) + nh);

            // f: the cpu == 0 call (kw_host_jit_compile) calls every cluster
            // the same way, so a lazy engine compiles all of them there.
            {
                const body = e.reserve();
                e.op(0x00); // no locals
                e.get(l_cpu);
                e.op(W.i64_eqz);
                e.open(W.@"if", W.void_t);
                if (@hasDecl(I, "warmHelpers")) I.warmHelpers(e);
                for (0..nc) |c| {
                    for (0..4) |_| e.k64(0);
                    e.call(@intCast(1 + c));
                    e.op(W.drop);
                }
                e.k64(0);
                e.op(W.@"return");
                e.close();
                if (!e.tail) {
                    e.k32(0);
                    e.gset();
                }
                for (0..n) |_| e.open(W.block, W.void_t);
                // the entered member: cur_slot >> 12
                const cs_off = e.cpuAddr(jit_off + @offsetOf(State, "cur_slot"));
                e.mem(W.i32_load, 2, cs_off);
                e.k32(12);
                e.op(W.i32_shr_u);
                e.op(W.br_table);
                e.uleb(n);
                for (0..n) |i| e.uleb(i);
                e.uleb(n - 1);
                for (0..n) |m| {
                    e.close();
                    e.get(l_x);
                    e.get(l_cpu);
                    e.get(l_irq);
                    e.get(l_jl);
                    // unchecked, at its position
                    e.k64(@as(u64, 1) << 63 | @as(u64, rg.pos[m]) << v2_pos_shift);
                    e.op(W.i64_or);
                    if (e.tail) {
                        e.op(W.return_call);
                        e.uleb(1 + @as(u64, rg.cl[m]));
                    } else {
                        e.call(1 + @as(u32, rg.cl[m]));
                        e.op(W.@"return");
                    }
                }
                e.op(W.end);
                e.patch(body);
            }

            var list: [max_members]u8 = undefined;
            for (0..nc) |c| {
                var k: usize = 0;
                for (0..n) |m| if (rg.cl[m] == c) {
                    list[k] = @intCast(m);
                    k += 1;
                };
                var use: Use = .{};
                for (list[0..k]) |m| {
                    const all = I.ops(cpu, rg.block(m));
                    var u: usize = 0;
                    while (u < all.len and I.supported(all[u])) u += 1;
                    use.add(I.blockUse(all[0..u]));
                }
                e.top = 0;
                e.nest = 0;
                const body = e.reserve();
                I.locals(e, true);
                e.get(l_cpu);
                e.op(W.i64_eqz);
                e.open(W.@"if", W.void_t);
                e.k64(0);
                e.op(W.@"return");
                e.close();
                // l_next = 2 pos + unchecked; l_cur = cpu.jit.cur (the entered
                // member, or the member that called: `transferV2` stores it);
                // l_g = the members checked so far (`checkedEntry`): from `f`
                // the entered one (run validated it), else none.
                e.get(l_jl);
                e.k64(v2_pos_shift - 1);
                e.op(W.i64_shr_u);
                e.k64(0x1fe);
                e.op(W.i64_and);
                e.get(l_jl);
                e.k64(63);
                e.op(W.i64_shr_u);
                e.op(W.i64_or);
                e.set(l_next);
                e.get(l_cpu);
                e.addr();
                e.mem(W.i64_load, 3, jit_off + @offsetOf(State, "cur"));
                e.set(l_cur);
                e.get(l_jl);
                e.k64(0);
                e.op(W.i64_lt_s);
                e.open(W.@"if", W.void_t);
                e.k64(1);
                e.get(l_jl);
                e.k64(v2_pos_shift);
                e.op(W.i64_shr_u);
                e.k64(0xff);
                e.op(W.i64_and);
                e.op(W.i64_shl);
                e.set(l_g);
                e.close();
                e.get(l_jl);
                e.k64(max_jl);
                e.op(W.i64_and);
                e.set(l_jl);
                e.use = &use;
                I.prologue(e, use);
                e.open(W.block, W.void_t); // exit
                emitMembersOf(e, cpu, rg, list[0..k]);
                e.close();
                I.epilogue(e, use);
                e.storePc();
                e.chainOut(null, !closed);
                regionExit(e);
                e.get(l_jl);
                e.k64(8);
                e.op(W.i64_shl);
                e.get(I.l_code);
                e.op(W.i64_or);
                e.op(W.end);
                if (@hasDecl(I, "finishLocals")) I.finishLocals(e) else I.emitHelpers(e);
                e.patch(body);
            }
            if (@hasDecl(I, "emitModuleHelpers")) I.emitModuleHelpers(e);
            e.patch(code_sec);
            if (!e.ok) return error.Overflow;
            return e.pos;
        }

        /// Index of the decoded block at pc t that may join b's region: valid under
        /// the current fill of its page (on b's page: also on b's host page), not
        /// compiled, compilable, no self-loop.
        fn candidate(cpu: *Cpu, b: *const Block, t: u64) ?u32 {
            const set = cpu.blockSetFor(x86_blocks, t);
            for (cpu.blocks()[set..][0..kwemu.block_ways], set..) |*c, i| {
                if (c.pc != t) continue;
                if ((t ^ b.pc) >> 12 == 0) {
                    if (c.tgen != b.tgen or c.host >> 12 != b.host >> 12) continue;
                } else if (!current(cpu, c)) continue;
                if (c.jx.st == never or c.jx.st >= compiled or !I.supported(I.ops(cpu, c)[0]) or selfLoop(cpu, c)) return null;
                return @intCast(i);
            }
            return null;
        }

        /// A block that branches or jumps back to its own start keeps a module of
        /// its own: as a plain wasm loop that loads only its own registers it is
        /// faster than inside a region, and much cheaper to leave and re-enter
        /// (data-TLB misses hand back to `run` every few passes in loops over large
        /// arrays).
        pub fn selfLoop(cpu: *Cpu, b: *const Block) bool {
            return I.selfLoop(I.ops(cpu, b)[b.n - 1], b);
        }

        /// Collect the region for b (see above).
        fn gatherRegion(cpu: *Cpu, b: *Block, rg: *Region) void {
            const st = &cpu.priv.jit;
            const limit = @min(st.region_max, max_members);
            rg.idx[0] = blockIndex(cpu, b);
            rg.n = 1;
            if (limit <= 1 or selfLoop(cpu, b)) return;
            if (findRegion(x86_blocks, cpu, b, limit)) |i| {
                for (pool(cpu)[i].members) |m| {
                    if (m != 0 and stays(cpu, m - 1, pool(cpu)[i].page)) addMember(rg, m - 1);
                }
                freeSlot(cpu, i, .grow);
                st.grows += 1;
            }
            pageWarm(cpu, b, rg, limit);
            var q: usize = 0;
            while (q < rg.n and rg.n < limit) : (q += 1) {
                const m = rg.block(q);
                for (I.ops(cpu, m)) |o| {
                    for (I.targets(o, m)) |t| {
                        if (rg.n == limit) return;
                        if (t) |pc| if (candidate(cpu, b, pc)) |i| addMember(rg, i);
                    }
                }
            }
        }

        /// Add the blocks of b's page that could be members (`candidate`) and have
        /// counted at least threshold >> warm_shift: most of them would get hot
        /// later, one at a time, and each would compile the region again to join
        /// it (`findRegion`), lowest pc first. A64 probes every pc of the page
        /// (instructions are 4-byte aligned); x86 (`pageWarmSets`) reads the
        /// block-table sets of the page instead. Runs before the breadth-first
        /// search, so a module that does not fit the buffer drops cold members
        /// first.
        fn pageWarm(cpu: *Cpu, b: *const Block, rg: *Region, limit: usize) void {
            const min = cpu.priv.jit.threshold >> warm_shift;
            if (x86_blocks) return pageWarmSets(cpu, b, rg, limit, min);
            const step: u64 = 4;
            const base = b.pc & ~@as(u64, 0xfff);
            var pc = base;
            while (pc < base + 4096 and rg.n < limit) : (pc += step) {
                const i = candidate(cpu, b, pc) orelse continue;
                if (heatOf(cpu, &cpu.blocks()[i]) >= min) addMember(rg, i);
            }
        }

        /// Tests: the members `pageWarm` adds to a region of `b` holding
        /// `pre`, and those the probe of every pc of the page (x86: every
        /// byte) adds, are the same, in the same order.
        pub fn pageWarmMatchesProbe(cpu: *Cpu, b: *const Block, pre: []const u32, limit: usize) bool {
            if (!builtin.is_test) @compileError("tests only");
            var rgs: [2]Region = undefined;
            for (&rgs) |*rg| {
                rg.n = pre.len;
                @memcpy(rg.idx[0..pre.len], pre);
            }
            pageWarm(cpu, b, &rgs[0], limit);
            const min = cpu.priv.jit.threshold >> warm_shift;
            const step: u64 = if (x86_blocks) 1 else 4;
            const base = b.pc & ~@as(u64, 0xfff);
            var pc = base;
            while (pc < base + 4096 and rgs[1].n < limit) : (pc += step) {
                const i = candidate(cpu, b, pc) orelse continue;
                if (heatOf(cpu, &cpu.blocks()[i]) >= min) addMember(&rgs[1], i);
            }
            return std.mem.eql(u32, rgs[0].idx[0..rgs[0].n], rgs[1].idx[0..rgs[1].n]);
        }

        /// `pageWarm` for x86, whose blocks start at any byte: probing every pc
        /// would be 4096 lookups (4 ways each). The pcs of one page (and one
        /// key space: x86-64, or i386 with bit 63) fall in one aligned run of
        /// `kwemu.page_sets` sets (`kwemu.blockSetOf`: bits 12 and up of the pc
        /// do not move inside a page, so the set's bits above the low ten do
        /// not; those take every value), so reading those sets' ways once finds the same
        /// blocks; the lowest pcs are added, as the probe in pc order would.
        fn pageWarmSets(cpu: *Cpu, b: *const Block, rg: *Region, limit: usize, min: u32) void {
            const ways = kwemu.block_ways;
            const run = kwemu.page_sets;
            const first = cpu.blockSetFor(true, b.pc) / ways & ~@as(usize, run - 1);
            const want = limit -| rg.n;
            if (want == 0) return;
            var sel_pc: [max_members]u64 = undefined;
            var sel_i: [max_members]u32 = undefined;
            var n: usize = 0;
            for (first * ways..(first + run) * ways) |i| {
                const c = &cpu.blocks()[i];
                if (c.pc >> 12 != b.pc >> 12) continue;
                const set = i & ~@as(usize, ways - 1);
                if (cpu.blockSetFor(true, c.pc) != set) continue;
                // `candidate` for c's pc: the first way of the set that
                // matches it decides.
                if (c.tgen != b.tgen or c.host >> 12 != b.host >> 12) continue;
                var earlier = false;
                for (cpu.blocks()[set..i]) |*e| {
                    if (e.pc == c.pc and e.tgen == b.tgen and e.host >> 12 == b.host >> 12) earlier = true;
                }
                if (earlier) continue;
                if (c.jx.st == never or c.jx.st >= compiled or !I.supported(I.ops(cpu, c)[0]) or selfLoop(cpu, c)) continue;
                if (heatOf(cpu, c) < min) continue;
                const idx: u32 = @intCast(i);
                if (std.mem.indexOfScalar(u32, rg.idx[0..rg.n], idx) != null) continue;
                if (n == want and c.pc >= sel_pc[n - 1]) continue;
                var k = if (n == want) n - 1 else n;
                while (k > 0 and sel_pc[k - 1] > c.pc) : (k -= 1) {
                    sel_pc[k] = sel_pc[k - 1];
                    sel_i[k] = sel_i[k - 1];
                }
                sel_pc[k] = c.pc;
                sel_i[k] = idx;
                if (n < want) n += 1;
            }
            for (sel_i[0..n]) |i| addMember(rg, i);
        }

        /// Reorder `rg.idx[0..rg.n]` in reverse post-order (RPO) over static edges so
        /// non-back-edges go forward (`pos_t > pos_cur` -> direct structured `br`) and
        /// fall-through successors land immediately after their predecessor (`pos + 1` ->
        /// zero-instruction fall-through).
        fn orderRegionRpo(cpu: *Cpu, rg: *Region) void {
            const n = rg.n;
            if (n < 2) return;
            var edges: [max_members][8]u8 = undefined;
            var n_ed: [max_members]u8 = @splat(0);
            var in_deg: [max_members]u8 = @splat(0);
            for (0..n) |m| {
                const blk = rg.block(m);
                const all = I.ops(cpu, blk);
                var u: usize = 0;
                while (u < all.len and I.supported(all[u])) u += 1;
                var seen: u32 = @as(u32, 1) << @intCast(m);
                var fall_m: ?u8 = null;
                for (all[0..u]) |o| {
                    const ts = I.targets(o, blk);
                    for (ts, 0..) |t_opt, ti| {
                        const pc = t_opt orelse continue;
                        const t = rg.memberAt(pc) orelse continue;
                        const tb = @as(u32, 1) << @intCast(t);
                        if (seen & tb != 0) continue;
                        seen |= tb;
                        in_deg[t] +|= 1;
                        // Visit branch targets first and fall-through last in DFS so
                        // fall-through lands at pos + 1 in reverse post-order.
                        if (ti == 1 and pc == blk.end_pc) {
                            fall_m = @intCast(t);
                        } else if (n_ed[m] < 7) {
                            edges[m][n_ed[m]] = @intCast(t);
                            n_ed[m] += 1;
                        }
                    }
                }
                if (fall_m) |fm| {
                    edges[m][n_ed[m]] = fm;
                    n_ed[m] += 1;
                }
            }
            var visited: u32 = 0;
            var post: [max_members]u8 = undefined;
            var n_post: usize = 0;
            var stack_m: [max_members]u8 = undefined;
            var stack_i: [max_members]u8 = undefined;
            const dfs = struct {
                fn run(start: usize, vis: *u32, ed: *const [max_members][8]u8, ned: *const [max_members]u8, po: *[max_members]u8, npo: *usize, sm: *[max_members]u8, si: *[max_members]u8) void {
                    const sb = @as(u32, 1) << @intCast(start);
                    if (vis.* & sb != 0) return;
                    vis.* |= sb;
                    var sp: usize = 1;
                    sm[0] = @intCast(start);
                    si[0] = 0;
                    while (sp > 0) {
                        const cur = sm[sp - 1];
                        const ei = si[sp - 1];
                        if (ei < ned[cur]) {
                            si[sp - 1] = ei + 1;
                            const nxt = ed[cur][ei];
                            const nb = @as(u32, 1) << @intCast(nxt);
                            if (vis.* & nb == 0) {
                                vis.* |= nb;
                                sm[sp] = nxt;
                                si[sp] = 0;
                                sp += 1;
                            }
                        } else {
                            po[npo.*] = cur;
                            npo.* += 1;
                            sp -= 1;
                        }
                    }
                }
            };
            if (in_deg[0] == 0) dfs.run(0, &visited, &edges, &n_ed, &post, &n_post, &stack_m, &stack_i);
            for (1..n) |m| {
                if (in_deg[m] == 0) dfs.run(m, &visited, &edges, &n_ed, &post, &n_post, &stack_m, &stack_i);
            }
            for (0..n) |m| {
                dfs.run(m, &visited, &edges, &n_ed, &post, &n_post, &stack_m, &stack_i);
            }
            var new_idx: [max_members]u32 = undefined;
            for (0..n) |i| new_idx[i] = rg.idx[post[n - 1 - i]];
            for (0..n) |i| rg.idx[i] = new_idx[i];
        }

        /// OR the register usage of members 1.. into `use` (member 0 is the block
        /// emitModule was called for).
        fn regionUse(cpu: *Cpu, rg: *const Region, use: *Use) void {
            for (1..rg.n) |m| {
                const all = I.ops(cpu, rg.block(m));
                var u: usize = 0;
                while (u < all.len and I.supported(all[u])) u += 1;
                use.add(I.blockUse(all[0..u]));
            }
        }

        /// The body of a region (inside the exit block): dispatch to the entered
        /// member, then every member, each after its checked entry. The `br_table`
        /// targets are, in order, checked entry 0, member 0, checked entry 1, ...:
        /// a checked entry falls through into its member, and a member never falls
        /// through (every path of it ends in a branch).
        fn emitMembers(e: *Emit, cpu: *Cpu, rg: *Region) void {
            // l_g = 1 << m (entered member is checked), l_next = 2 * m + 1.
            // cur_slot packs slot (bits 0..11) | member (bits 12..15), avoiding
            // a dependent load of cur->jx.st from the block table on every entry.
            const cs_off = e.cpuAddr(jit_off + @offsetOf(State, "cur_slot"));
            e.mem(W.i64_load32_u, 2, cs_off);
            e.k64(12);
            e.op(W.i64_shr_u);
            e.tee(l_next);
            e.k64(1);
            e.get(l_next);
            e.op(W.i64_shl);
            e.set(l_g); // the entered member is checked (run looked it up)
            e.k64(1);
            e.op(W.i64_shl);
            e.k64(1);
            e.op(W.i64_or);
            e.set(l_next);
            var all: [max_members]u8 = undefined;
            for (0..rg.n) |m| all[m] = @intCast(m);
            emitMembersOf(e, cpu, rg, all[0..rg.n]);
        }

        /// The dispatch loop over the members in `list` (all of a v1 region, or
        /// one v2 cluster, where member list[i] has position i), from l_next.
        fn emitMembersOf(e: *Emit, cpu: *Cpu, rg: *Region, list: []const u8) void {
            const k = list.len;
            rg.k = k;
            e.open(W.loop, W.void_t);
            rg.top = e.nest;
            for (0..2 * k) |_| e.open(W.block, W.void_t);
            e.get(l_next);
            e.op(W.i32_wrap);
            e.op(W.br_table);
            e.uleb(2 * k);
            for (0..2 * k) |i| e.uleb(i);
            e.uleb(2 * k - 1);
            for (list) |m| {
                e.close();
                checkedEntry(e, rg, m);
                e.close();
                emitMember(e, cpu, rg, m);
            }
            e.close();
        }

        fn emitMember(e: *Emit, cpu: *Cpu, rg: *Region, m: usize) void {
            const b = rg.block(m);
            const all = I.ops(cpu, b);
            var u: usize = 0;
            while (u < all.len and I.supported(all[u])) u += 1;
            rg.cur = m;
            // A member may be entered first: its own state starts afresh.
            I.beginMember(e, all[0..u]);
            e.k64(@intFromPtr(cpu) + blocks_off + @as(u64, rg.idx[m]) * @sizeOf(Block));
            e.set(l_cur);
            if (@hasDecl(I, "fpEntry")) I.fpEntry(e, b, all[0..u]);
            // A self-loop (a guest: its home is a module of its own) branches
            // back to its start through `backEdge`, as in that module.
            const self_loop = u == all.len and I.selfLoop(all[all.len - 1], b);
            if (self_loop and @hasDecl(I, "loopPreheader")) I.loopPreheader(e, b, all[0..u]);
            e.open(W.loop, W.void_t);
            rg.self = e.nest;
            if (self_loop and @hasDecl(I, "loopHead")) I.loopHead(e, b);
            var pc = b.pc;
            for (all[0..u], 0..) |o, k| {
                I.emitOp(e, o, k, pc, b, self_loop);
                pc = I.nextPc(o, pc);
            }
            if (u < all.len) {
                e.handBack(u, pc);
            } else {
                // Direct region terminators already branched on every path; indirect
                // and leaving terminators finish through memberTail + region_out.
                if (!I.memberTail(e, rg, b, all[all.len - 1])) {
                    e.statInc(Jx.region_out);
                    e.brExit();
                }
            }
            e.close();
        }

        /// Member m's checked entry (see above): checks, charge, then fall through
        /// into m; or return to `run` with pc = m's start.
        fn checkedEntry(e: *Emit, rg: *Region, m: usize) void {
            if (@hasDecl(I, "beginCheckedEntry")) I.beginCheckedEntry(e, m);
            const b = rg.block(m);
            const at = blocks_off + @as(u64, rg.idx[m]) * @sizeOf(Block);
            const bit = @as(u64, 1) << @intCast(if (e.v2) rg.pos[m] else m);
            // At every entry: nothing stops it, the budget covers it.
            I.poll(e);
            e.get(l_jl);
            e.k64(b.ninsn);
            e.op(W.i64_lt_u);
            e.op(W.i32_or);
            e.open(W.@"if", W.void_t);
            e.statInc(Jx.region_stop);
            e.exit(b.pc, code_done_stop);
            e.brExit();
            e.close();
            // At the first entry into m in this run of the function (l_g, the
            // members checked so far; compiled code changes no block and no
            // exec-TLB entry, and `forgetChecks` clears it after an
            // interpreter call that may have): the same decoded block (its
            // ops have the number they had when this module was emitted;
            // tenured op numbers are never reused), valid under the current
            // fill of its page (its tgen is the generation of one of the two
            // exec-TLB entries of its page's set, like `lookup`).
            e.get(l_g);
            e.k64(bit);
            e.op(W.i64_and);
            e.op(W.i64_eqz);
            e.open(W.@"if", W.void_t);
            const op_off = e.cpuAddr(at + @offsetOf(Block, "op"));
            e.mem(W.i32_load, 2, op_off);
            e.op(W.i32_const);
            rg.op_patch[m] = e.reserve();
            if (e.ok) Emit.patchSleb32(e.buf, rg.op_patch[m], @bitCast(b.op));
            e.op(W.i32_ne);
            const set: u64 = tlb_x_off + 2 * ((b.pc >> 12) % xtlb_sets) * @sizeOf(XTlb) + @offsetOf(XTlb, "gen");
            const tg_off = e.cpuAddr(at + @offsetOf(Block, "tgen"));
            e.mem(W.i64_load, 3, tg_off);
            e.tee(l_tg);
            const s0_off = e.cpuAddr(set);
            e.mem(W.i64_load, 3, s0_off);
            e.op(W.i64_ne);
            e.get(l_tg);
            const s1_off = e.cpuAddr(set + @sizeOf(XTlb));
            e.mem(W.i64_load, 3, s1_off);
            e.op(W.i64_ne);
            e.op(W.i32_and);
            e.op(W.i32_or);
            e.open(W.@"if", W.void_t);
            e.statInc(Jx.region_stale);
            e.exit(b.pc, code_done_stop);
            e.brExit();
            e.close();
            e.get(l_g);
            e.k64(bit);
            e.op(W.i64_or);
            e.set(l_g);
            e.close();
            e.get(l_jl);
            e.k64(b.ninsn);
            e.op(W.i64_sub);
            e.set(l_jl);
            e.statInc(Jx.region_hops);
        }

        /// Epilogue part: name the member the code leaves from.
        fn regionExit(e: *Emit) void {
            const cur_off = e.cpuAddr(jit_off + @offsetOf(State, "cur"));
            e.get(l_cur);
            e.mem(W.i64_store, 3, cur_off);
        }
    };
}

comptime {
    // TLB index (va >> 8) & dtlb_mask assumes 16-byte entries, a power-of-two
    // count, and read and write TLBs of the same length. On a memory32 kernel
    // `tlbTag` takes it from the low half of va, so the mask ends below bit 24.
    std.debug.assert(dtlb_mask >> 24 == 0);
    std.debug.assert(@sizeOf(@typeInfo(@FieldType(@FieldType(Cpu, "priv"), "tlb_r")).array.child) == 16);
    std.debug.assert(std.math.isPowerOfTwo(@typeInfo(@FieldType(@FieldType(Cpu, "priv"), "tlb_r")).array.len));
    std.debug.assert(@typeInfo(@FieldType(@FieldType(Cpu, "priv"), "tlb_r")).array.len ==
        @typeInfo(@FieldType(@FieldType(Cpu, "priv"), "tlb_w")).array.len);
}
