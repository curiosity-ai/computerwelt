// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
//! kwemu: the guest CPU emulator as a freestanding library implementing
//! include/kw_emu.h. No allocator and no global mutable state: everything
//! lives in the caller's `struct kw_cpu` (KW_CPU_SIZE bytes or more) and
//! `struct kw_regs`.
//!
//! MMU: walks Sv48-layout page tables straight out of linear memory
//! (`phys_base + pa`), like hardware, and caches successful translations in
//! three direct-mapped TLBs (read / write / exec) inside kw_cpu. The
//! emulator never writes PTEs: A=0 (or D=0 on a store) raises KW_EV_FAULT.
//! Only translations that were fully permitted are cached, so the kernel
//! must call the flush hooks when it downgrades or removes a PTE (as on real
//! hardware); upgrades need no flush. Linear address 0 is valid
//! (phys_base + pa may be 0): all guest-memory pointers are allowzero.
//!
//! Execution: a cache of decoded blocks ("blocks", see the comment above
//! `Block`), ISA-neutral; the ISA (src/a64/tier.zig) decodes, validates and
//! runs them, and implements the C ABI (src/a64/run.zig).

const std = @import("std");
const builtin = @import("builtin");
const core = @import("../cpu/core.zig");
const c = @import("kw_h");

pub const abi_version: u32 = 10;
/// The smallest size of `struct kw_cpu`, and the largest (`Layout`).
pub const cpu_size: usize = 9 << 20;
pub const cpu_size_max: usize = 24 << 20;

pub const Event = extern struct {
    kind: u32 = 0,
    access: u32 = 0,
    addr: u64 = 0,
    insn: u64 = 0,
};

const page_shift = 12;
const page_size: u64 = 1 << page_shift;
const page_mask: u64 = page_size - 1;
/// Exec TLB sets: two ways each, so 8 MiB of code. A program whose hot
/// code is larger keeps refilling entries, and every refill makes the
/// page's blocks stale (a64/performance.md, Exec TLB).
const tlb_bits = 10;
const tlb_n = 1 << tlb_bits;
/// The exec-TLB sets filled since the last `flushAll` are logged (`XLog`),
/// up to this many, as the data TLBs' fills are (`DLog`): `flushAll` then
/// clears only those sets instead of all 2 * tlb_n entries.
pub const xlog_len = 128;
/// The fill log: set indexes, a set logged when its first way is filled;
/// `n` counts those up to xlog_len + 1 (overflowed: the whole exec TLB
/// must be cleared).
const XLog = extern struct { n: u64, e: [xlog_len]u16 };
/// `flushRange` clears the whole TLBs instead for more pages than this.
const flush_range_max = 256;
/// Data TLB entries (read and write each). The JIT derives its index mask
/// from the array length.
const dtlb_bits = 14;
pub const dtlb_n = 1 << dtlb_bits;
/// The data-TLB fills since the last `flushAll` are logged (`DLog`), up to
/// this many. While the log has not overflowed, every valid data-TLB entry
/// is one of the logged ones, so `flushAll` (every context switch) visits
/// only those instead of 2 * dtlb_n entries.
const dlog_len = 256;
/// The fill log: entry = TLB index | 0x8000 for the write TLB; `n` counts
/// fills up to dlog_len + 1 (overflowed: the whole TLBs must be cleared).
const DLog = extern struct { n: u64, e: [dlog_len]u16 };
/// A reverse map from host page to the valid write-TLB entries that map it,
/// so that `markCode` (a page gets its first marked chunk: about 40K times
/// per run of npm --version, most of them again after nursery resets) and
/// `resetNursery` flag that page's entries without scanning the write TLB.
/// Chains of write-TLB slots by host page: `head[b]` is 1 + the first slot
/// of bucket b (b = host page number modulo dtlb_n), `next[i]` 1 + the slot
/// after slot i in its chain; 0 ends a chain. Invariant: the chain of bucket
/// b holds exactly the valid write-TLB entries whose host page is in b, each
/// once (`translate` links a fill and unlinks the entry it replaces,
/// `flushRange` unlinks, `flushAll` empties every chain). Zeroed memory is
/// the empty map.
const WRmap = extern struct { head: [dtlb_n]u16, next: [dtlb_n]u16 };
/// Unit tests check the reverse map and the write-TLB invariant after every
/// change of marks (`rmapCheck`).
const rmap_check = @import("builtin").is_test;
const invalid_tag = std.math.maxInt(u64);
/// Write-TLB tag flag: the page holds decoded code, so stores must take the
/// slow path (which invalidates the affected blocks). Never matches a vpn.
const code_flag: u64 = 1 << 63;

/// Data TLB entry: host address = va +% add.
const Tlb = extern struct { tag: u64, add: u64 };
/// Exec TLB entry. `gen` is unique per fill (0 = invalid); a block is only
/// trusted on the fast path while the exec entry for its page still has
/// the generation the block was validated under. The exec TLB is 2-way set
/// associative (`tlb_n` sets, entries 2i and 2i+1, the most recently filled
/// first): hot code pages whose vpns collide would otherwise refill each
/// other, and every refill gets a new generation, so all their blocks would
/// be revalidated again and again.
const XTlb = extern struct { tag: u64, add: u64, gen: u64, _pad: u64 = 0 };

const pte_v: u64 = 1 << 0;
const pte_r: u64 = 1 << 1;
const pte_w: u64 = 1 << 2;
const pte_x: u64 = 1 << 3;
const pte_u: u64 = 1 << 4;
const pte_a: u64 = 1 << 6;
const pte_d: u64 = 1 << 7;
const ppn_mask: u64 = (1 << 44) - 1;

// ---- decoded-block cache ----------------------------------------------------------
//
// A block (a superblock: single entry, side exits) is a run of guest
// instructions inside one page in execution order, decoded by the ISA's
// hooks (`lookupIn`; A64: src/a64/tier.zig) into 16-byte op slots of the
// op arena, one op per instruction, so op index == retired-instruction
// count. Blocks are found through a 2-way set-associative table keyed by
// the virtual pc and are trusted without checks only while
//   block.tgen == exec-TLB[pc page].gen.
// Every exec-TLB fill gets a fresh generation, and kw_flush_tlb_all,
// kw_flush_tlb_range (for that page), kw_set_pgd and a guest's instruction
// cache invalidation (A64 IC IVAU, `icInvalidate`) all retire generations.
// A block whose generation is stale is revalidated before it runs: same
// virtual pc, same host (physical) address and the same raw instruction
// bits (the ISA keeps them with the ops); otherwise it is re-decoded. So
// remapping a VA, COW, page reuse and code rewritten by the kernel can
// never run stale code after the flush the kernel must issue anyway (or
// after the guest's invalidation).
//
// Guest stores are tracked exactly: pages holding decoded code are entered
// in `marks` (a hashed set of physical pages with a 64-byte-chunk bitmap),
// and write-TLB entries of such pages carry `code_flag` so stores take the
// slow path. A store hitting a marked chunk retires the generations of
// every exec mapping of that page and ends the current block right after
// the store, so self-modifying code is seen at the next instruction. A
// page whose stores keep missing its marked chunks loses its marks once no
// exec-TLB entry maps it (`staleMarks`): none of its blocks can then run
// before it is revalidated, which marks it again.
//
// The op arena (`Layout.nops`): blocks are decoded into the nursery; when it is
// full only the nursery is discarded (`resetNursery`): the blocks stay in
// the table with their compile countdown and are decoded again on their
// next use. A block's ops are copied to the tenured ring when it is
// compiled (`tenure`), so compiled code survives nursery resets; the ring
// makes room by dropping its oldest blocks and their code. The table's
// replacement keeps the way with more countdown progress (jitcore.zig,
// `victim`).

/// Block table: 4-way set associative (same 32768-block budget as 16384 x 2,
/// cutting 3-way conflict thrashing that drops region members).
pub const block_ways = 4;
const nsets_default: u32 = 8192;
/// The block-table sets of one page of x86 pcs: an aligned run of this many
/// (`Cpu.blockSetFor`; jitcore.zig pageWarmSets).
pub const page_sets = 4096 >> block_pc_shift;
comptime {
    // pc >> block_pc_hi_shift is the same for every pc of a page, and
    // blockSetFor's other terms change only the bits below page_sets and the
    // table's top set bit.
    std.debug.assert(block_pc_hi_shift >= 12 and page_sets >= 4 and page_sets <= nsets_default / 2);
}
/// Op arena (16 bytes per op, 6.31 MiB). With 128K ops, node's startup
/// filled it every ~2M instructions (about 270 resets per `npx --version`,
/// each freeing every compiled block); 384K ops cut npx by ~7%.
/// Two parts: the nursery [0, Priv.nursery), where blocks are decoded, and
/// the tenured part after it, where a block's ops are copied when it is
/// compiled (`tenure`). A full nursery is reset without touching compiled
/// code (`resetNursery`); the tenured part is a ring whose oldest blocks
/// make room (their code is dropped).
const nops_default = 448 * 1024 - dtlb_extra_ops - xfer_extra_ops - fp_extra_ops - iv_extra_ops - pool_extra_ops - xtlb_extra_ops - members_extra_ops;
/// Ops given up for the exec TLB beyond 256 sets and its fill log (48.3
/// KiB: 3K ops), so that KW_CPU_SIZE stays. The nursery shrinks by as much.
const xtlb_extra_ops = (2 * (tlb_n - 256) * @sizeOf(XTlb) + @sizeOf(XLog) + @sizeOf(Slot) - 1) / @sizeOf(Slot);
/// Ops given up for region members as 32-bit block indexes instead of 16-bit
/// ones (jitcore.zig `PoolEntry.members`), so `KW_CPU_SIZE` stays unchanged.
const members_extra_ops = if (jc.enabled) jc.npool_default * jc.max_members * 2 / @sizeOf(Slot) else 0;
/// Ops given up for the JIT transfer cache (`jc.xfer_n` 16-byte entries + log + page filter)
/// so `KW_CPU_SIZE` stays unchanged.
const xfer_extra_ops = if (jc.enabled) jc.xfer_n + 64 else 0;
/// Ops given up for the JIT's FP levels (`jc.fp_cap`), so `KW_CPU_SIZE` stays
/// unchanged.
const fp_extra_ops = if (jc.enabled) (@sizeOf(jc.FpCap) * jc.fp_caps + 32 + 15) / 16 else 0;
/// Ops given up for the JIT's page-window bookkeeping (`jc.iv_trips`), so
/// `KW_CPU_SIZE` stays unchanged.
const iv_extra_ops = if (jc.enabled) (8 * jc.iv_trips_n + 32 + 15) / 16 else 0;
/// Ops given up for what both keep per pool entry (jitcore.zig `PoolEntry`:
/// 22 bytes, 24 with the padding), so `KW_CPU_SIZE` stays unchanged.
const pool_extra_ops = if (jc.enabled) 24 * jc.npool_default / @sizeOf(Slot) else 0;
/// Ops given up for the data TLBs beyond 1024 entries each, the fill log and
/// the write-TLB reverse map (544.5 KiB), in steps of 1024 ops: 35K, so that
/// KW_CPU_SIZE stays. The nursery shrinks by as much.
const dtlb_extra_ops = blk: {
    const extra: usize = 2 * (dtlb_n - 1024) * @sizeOf(Tlb) + @sizeOf(DLog) + @sizeOf(WRmap);
    break :blk (extra + 16 * 1024 - 1) / (16 * 1024) * 1024;
};
/// The tenured ring's size in ops (the nursery has the rest, 275K): it holds
/// the compiled set of one run of a Bun-based program, and a smaller
/// nursery made npm slower (a64/performance.md, Tenured ring).
pub const ten_default = 128 * 1024;
/// Tenured ops are numbered on from Priv.nursery for good (Block.op; the
/// ring position is that number modulo the ring's size, `opIndex`), so a
/// number names one copy and a module's member check (jitcore.zig,
/// checkedEntry) never mistakes a later copy for the one it was emitted
/// from. Past this number every tenured block is dropped and the numbering
/// starts again (`resetTenured`).
const ten_renumber: u32 = 0xf000_0000;
/// Block.op of a block whose ops were discarded by a nursery or tenured
/// reset: its pc, host and compile countdown stay (a re-decode of the same
/// pc and host takes the countdown over), and it is never revalidated.
pub const op_gone: u32 = std.math.maxInt(u32);
/// Code-page marks: `nmarks` entries in sets of `mark_ways`, keyed by host
/// page (`markChunks`).
pub const nmarks = 4096;
pub const mark_ways = 8;
const no_tgen = std.math.maxInt(u64);

const a64_state = @import("../a64/state.zig");
const x64_state = @import("../x64/state.zig");
const a64_tier = @import("../a64/tier.zig");
// ---- x86 code shared between CPUs -------------------------------------------------
//
// x86 has no instruction that announces new code (A64: IC IVAU), so with
// several CPUs (SMP builds, and the unit tests: several struct kw_cpu on one
// memory) a store must find out by itself whether another CPU decoded x86
// code from its page. Each CPU publishes the host pages of its valid x86
// blocks in a shared table (`xs_table`): one reference per CPU and page, held
// by the CPU's code mark of the page (key bit `mark_pub`) and dropped when no
// x86 block of that CPU on the page can be trusted any more (a flush of its
// exec mapping, a mark dropped or evicted, a store into its chunks, a nursery
// reset that does not keep it, a cache reset). Write-TLB fills look a page
// up there and flag the entry (`code_flag`); a store through a flagged
// entry into a published page moves `x64_code_epoch` before and after the
// store (`codeStore`, `finishSmc`), and every x86 CPU retires its blocks
// when it sees the epoch move (src/x64/tier.zig).
//
// Write-TLB entries filled before a page was published are not flagged, so
// a store through one is not seen. A page's first reference moves
// `x64_mark_epoch` and names the page in `xs_ring`; every CPU catches up
// (`x64Sync`) before it drops a write-TLB entry (a fill that replaces one, a
// flush) and at the run-loop checks and kw_x64_run's exit: an entry of a
// newly published page is flagged, and the code epoch moves, since a store
// may have gone through it. A store by an unflagged entry is so published
// at the latest when the writer next leaves kw_x64_run (a system call, an
// interrupt) or ends a decoded block, instead of at once.
//
// What arm64 pays: with no x86 block valid on any CPU (`xs_refs` == 0) a
// write-TLB fill reads that one word (a plain load) and nothing else runs;
// UP builds have none of this. Stores into x86 code by an arm64 task on
// another CPU (shared memory between ISAs) are published only through
// flagged entries.
const x64_multi_cpu = core.smp or builtin.is_test;
/// A u64 with two cache lines to itself (polled by every CPU).
const SharedWord = extern struct { v: u64 align(128) = 0, pad: [120]u8 = @splat(0) };
const NoWord = extern struct {};
/// Moved by stores into published x86 code (src/x64/tier.zig epochCheck,
/// compiled `poll`).
pub var x64_code_epoch: if (x64_multi_cpu) SharedWord else NoWord = .{};
/// Moved by every page's first reference in `xs_table` (`xs_ring` names it).
pub var x64_mark_epoch: if (x64_multi_cpu) SharedWord else NoWord = .{};
/// References in `xs_table` (all CPUs, all pages): 0 = no x86 code to track.
var xs_refs: if (x64_multi_cpu) SharedWord else NoWord = .{};
/// Published host pages: `xs_bins` bins (bin = page number mod xs_bins) of
/// one cache line. Word 0 counts the references that found the bin's other
/// words in use (while it is not 0, every page of the bin counts as
/// published); words 1-7 hold page number << xs_count_bits | references.
/// A page may sit in two words (two CPUs took a free word at once): the
/// page is published while any of them counts, and a release takes one
/// count from any of them, else from word 0.
const xs_bins = 1024;
const xs_ways = 8;
const xs_count_bits = 24;
const xs_count_mask: u64 = (1 << xs_count_bits) - 1;
var xs_table: [if (x64_multi_cpu) xs_bins else 0][xs_ways]u64 align(64) = @splat(@splat(0));
/// Ring of newly published pages: entry `e % xs_ring_n` for mark epoch `e`
/// holds `(e / xs_ring_n) % 4096` << 52 | the publishing CPU's tag << 36 |
/// page number (`xs_pn_all`: every page of a bin, or a page number past 36
/// bits).
const xs_ring_n = 1024;
const xs_pn_bits = 36;
const xs_pn_all: u64 = (1 << xs_pn_bits) - 1;
var xs_ring: [if (x64_multi_cpu) xs_ring_n else 0]u64 = @splat(0);
/// The next CPU's ring tag (`XShared.tag`).
var xs_next_tag: if (x64_multi_cpu) u32 else void = if (x64_multi_cpu) 0 else {};
comptime {
    std.debug.assert(xs_count_bits + xs_pn_bits <= 64 and xs_ring_n == 1024);
}

/// Per CPU: its part of the shared x86 page table.
pub const XShared = extern struct {
    /// The mark epoch this CPU's write TLB has caught up with (`x64Sync`).
    synced: u64 = 0,
    /// Code marks of this CPU that hold a reference (`mark_pub`).
    pubs: u32 = 0,
    /// This CPU's ring entries carry it (its own need no catch-up).
    tag: u32 = 0,
};

/// References in the shared x86 page table (tests).
pub fn x64SharedRefs() u64 {
    return if (x64_multi_cpu) @atomicLoad(u64, &xs_refs.v, .seq_cst) else 0;
}

/// Plain loads of words other CPUs change (as the A64 code epoch, a64/tier.zig
/// epochNow: JavaScriptCore runs a wasm atomic load as a read-modify-write).
inline fn xsLive() bool {
    if (!x64_multi_cpu) return false;
    return @as(*const volatile u64, &xs_refs.v).* != 0;
}
inline fn xsMarkEpoch() u64 {
    return @as(*const volatile u64, &x64_mark_epoch.v).*;
}

/// Whether host page number `pn` is published (some CPU may trust x86 code in it).
fn xsMarked(pn: u64) bool {
    const bin: *const volatile [xs_ways]u64 = &xs_table[@intCast(pn & (xs_bins - 1))];
    if (bin[0] != 0) return true;
    inline for (1..xs_ways) |w| {
        const v = bin[w];
        if (v >> xs_count_bits == pn and v & xs_count_mask != 0) return true;
    }
    return false;
}
/// One slot of the op arena; the ISA views the arena as its own 16-byte
/// op type (`opArena`).
pub const Slot = extern struct { lo: u64, hi: u64 };
/// The ISA-neutral JIT core (block state, slots, cache hooks).
const jc = @import("jitcore.zig");

pub const Block = extern struct {
    pc: u64,
    tgen: u64,
    /// Host address of the first instruction.
    host: u64,
    /// pc after the last instruction (terminator fall-through / link value).
    end_pc: u64,
    op: u32,
    /// Ops (incl. a trailing `goto` when the block does not end in a jump).
    n: u8,
    /// 15 if the block may only run while SP is a multiple of 16 (it uses SP
    /// as the base of an access; tier.zig), else 0.
    sp_mask: u8,
    /// Guest instructions.
    ninsn: u16,
    /// 64-byte chunks of the page the block's instructions occupy.
    mask: u64,
    /// JIT tier (-Dkwemu-jit): compile countdown / compiled slot (see
    /// jitcore.zig); empty otherwise.
    jx: jc.BlockState = .{},
};

/// A page's code mark: `key` is the host page | 1, with the count of stores
/// that missed its marked chunks in `miss_bits` (`codeStore`) and, with
/// several CPUs, `mark_pub` if it holds this CPU's reference in the shared
/// x86 page table; `mask` has a bit per 64-byte chunk that holds decoded
/// code (0: the way is free).
const Mark = extern struct { key: u64, mask: u64 };
/// After this many stores into a page that hit none of its marked chunks,
/// `codeStore` checks whether any block of the page can still run
/// (`staleMarks`).
pub const mark_misses = 255;
const miss_one: u64 = 1 << 4;
const miss_bits: u64 = mark_misses * miss_one;
const mark_pub: u64 = 1 << 1;
/// Key bits that are not the page's identity.
const key_flags: u64 = miss_bits | mark_pub;
comptime {
    std.debug.assert(miss_bits & (1 | mark_pub) == 0 and key_flags >> page_shift == 0);
}

pub const stats_on = @import("kwemu_options").stats;

/// Room for this many op kinds (the ISA's op enum, A64: ops.H) in the
/// per-op counters below.
pub const max_ops = 192;

pub const Stats = extern struct {
    lookups_slow: u64 = 0,
    revalidated: u64 = 0,
    decoded: u64 = 0,
    resets: u64 = 0,
    blocks: u64 = 0,
    block_insns: u64 = 0,
    single_steps: u64 = 0,
    walks_r: u64 = 0,
    walks_w: u64 = 0,
    walks_x: u64 = 0,
    generic_ops: u64 = 0,
    /// Executed ops per handler (ops.H); with the JIT tier, interpreted
    /// ops only. Room for `max_ops` kinds; A64 keeps further counters in
    /// the unused tail (tier.zig `Ar`). harness.zig reads this layout.
    op_hist: [max_ops]u64 = @splat(0),
    /// JIT tier counters; present only with -Dkwemu-stats, so the layout
    /// of struct kw_cpu without it is what it always was.
    jit: if (stats_on) JitStats else extern struct {} = .{},
};

pub const JitStats = extern struct {
    /// Instructions retired by compiled code, and hand-backs (compiled
    /// code returning "handed back at op k").
    insns: u64 = 0,
    handbacks: u64 = 0,
    /// Hand-backs per handler of the op handed back (ops.H).
    hb: [max_ops]u64 = @splat(0),
    /// A64: why instructions ran outside compiled code (tier.zig `Ax`).
    hb_gen: [40]u64 = @splat(0),
    /// How compiled code is entered and left, regions included (see jc.Jx).
    jx: [64]u64 = @splat(0),
    /// Generic operations: A64 words with Rd/Rn cleared (tag 1 << 32),
    /// x86 encoding families (tag 2 << 32), or decoded scalar FP MXCSR
    /// states and operation kinds (tag 3 << 32). Open-addressed triples hold
    /// the tagged key, interpreted executions and calls from compiled code.
    /// The last entry counts what finds no free entry.
    gen_words: [3 * gen_words_n]u64 = @splat(0),
};

pub const gen_words_n = 256;

/// -Dkwemu-stats: count one execution of the `generic` op `raw` in
/// JitStats.gen_words, or (`from_jit`) one call of it from compiled code.
pub fn countGenWord(cpu: *Cpu, raw: u32, from_jit: bool) void {
    if (!stats_on) return;
    const t = &cpu.priv.stats.jit.gen_words;
    const key = @as(u64, raw & 0xffff_fc00) | 1 << 32;
    const hash = (raw >> 10) *% 0x9e37_79b1;
    var i: usize = @intCast(hash >> @clz(@as(u32, gen_words_n - 1)));
    var probes: usize = 0;
    while (true) : (probes += 1) {
        if (probes == 16) {
            i = gen_words_n - 1;
            break;
        }
        if (i == gen_words_n - 1) i = 0;
        if (t[3 * i] == key) break;
        if (t[3 * i] == 0) {
            t[3 * i] = key;
            break;
        }
        i += 1;
    }
    t[3 * i + 1 + @intFromBool(from_jit)] += 1;
}

pub inline fn count(cpu: *Cpu, comptime field: []const u8, n: u64) void {
    if (stats_on) @field(cpu.priv.stats, field) += n;
}

/// -Dkwemu-stats: block-cache counters in the unused tail of JitStats.hb
/// (`Gx.base + i`, past every op kind and before jitcore's `Cx`).
pub const Gx = struct {
    pub const base = 100;
    /// Stores that took the code-page path (`codeStore`), those that hit a
    /// marked chunk (the page's exec generations retired, the block ended),
    /// pages whose mark made room in a full set (`markChunks`), and exec-TLB
    /// entries retired by either.
    pub const cs_calls = 0;
    pub const cs_hits = 1;
    pub const mark_evictions = 2;
    pub const cs_retired = 3;
    /// Per nursery reset (summed): full mark sets / marked pages.
    pub const full_at_reset = 4;
    pub const marked_at_reset = 5;
    /// Block-table replacement (jitcore `victim`): a counting block lost its
    /// way to a new block while the other way was compiled, and the
    /// progress it lost; both ways compiled (a compiled block replaced);
    /// survivors halved and the progress halving took.
    pub const v_by_compiled = 6;
    pub const v_by_compiled_lost = 7;
    pub const v_both_compiled = 8;
    pub const v_halved = 9;
    pub const v_halved_lost = 10;
    /// retireAll calls; IC IVAU (icInvalidate) calls.
    pub const retire_all = 11;
    pub const ic_inval = 12;
    /// Interpreted instructions of blocks counting down, by log2 of the
    /// progress the block had made (`cd_n` buckets; A64 tier.zig
    /// countdownHist), and blocks whose progress crossed 2^15 / 2^16.
    pub const cross15 = 13;
    pub const cross16 = 14;
    pub const cd_hist = 15;
    pub const cd_n = 20;
    /// Pages whose stores missed their marked chunks `mark_misses` times
    /// (`staleMarks`): checked, and of those, marks dropped.
    pub const miss_checks = cd_hist + cd_n;
    pub const mark_drops = miss_checks + 1;
    /// While the caches can grow (`Grow`): blocks the tenured ring dropped,
    /// blocks copied to it that it had dropped before, and the most of
    /// those in one window; switches to the larger layout (`grow`), and
    /// `icount` at the last one.
    pub const ring_drops = mark_drops + 1;
    pub const ring_regens = ring_drops + 1;
    pub const window_regens_max = ring_regens + 1;
    pub const grows = window_regens_max + 1;
    pub const grow_icount = grows + 1;
    /// Block-table replacement: stale compiled blocks replaced in a crowded
    /// set (jitcore `crowded`).
    pub const v_stale = grow_icount + 1;
    /// `flushAll` calls (address-space switches among them), and the data-TLB
    /// fills each threw away, summed (a log that overflowed counts its size).
    pub const flushes = v_stale + 1;
    pub const flushed = flushes + 1;
    pub const end = flushed + 1;
};

pub inline fn gx(cpu: *Cpu, i: usize, n: u64) void {
    if (stats_on) cpu.priv.stats.jit.hb[Gx.base + i] += n;
}

/// Emulator-private part of struct kw_cpu.
const Priv = extern struct {
    hart: core.Hart,
    fault_addr: u64,
    fault_access: u32,
    /// Set by a store that hit decoded code / by IC IVAU: end the block.
    /// Bit 0 ends the block; bit 1 publishes a shared x86 code write after
    /// the instruction completes (writeHost runs before the actual store).
    smc: u32,
    gen: u64,
    /// Next free op of the nursery / end of the nursery (= start of the
    /// tenured ring) / the ring's next free and oldest used op (numbers, see
    /// `ten_renumber`) / its size - 1 (a power of two; tests shrink both
    /// parts).
    ops_used: u64,
    nursery: u64,
    ten_head: u64,
    ten_tail: u64,
    ten_mask: u64,
    /// Counters, maintained only with -Dkwemu-stats (see `Stats`).
    stats: Stats,
    tlb_r: [dtlb_n]Tlb,
    tlb_w: [dtlb_n]Tlb,
    dlog: DLog,
    wrmap: WRmap,
    xlog: XLog,
    tlb_x: [2 * tlb_n]XTlb,
    marks: [nmarks]Mark,
    /// Where the arrays after `Cpu` lie and how long they are.
    lay: Layout,
    grow: Grow,
    /// The bytes of a compiled load that crossed a page end (`jitLoadSplit`).
    split: [jc.split_max / 8]u64,
    /// JIT tier bookkeeping (-Dkwemu-jit); empty otherwise.
    jit: jc.State,
    a64: a64_state.Priv,
    x64: x64_state.Priv,
    /// Several CPUs: this CPU's part of the shared x86 page table.
    xs: XShared,
    /// IA32_TSC_AUX (kw_x64_set_tsc_aux): what RDTSCP returns in ECX. After
    /// the fields compiled code reaches, so it moves none of them.
    tsc_aux: u32,
    /// The data TLBs may hold a translation at or above 2^47: A64's user
    /// addresses have 48 bits, x86's lower half 47. x86 code compiled for a
    /// TLB hit does not look at the address again, so an x86 run starts
    /// without any (`beginLowRun`) and fills none (`low_only`).
    high_fill: bool,
    /// Set while an x86 run has the CPU.
    low_only: bool,
    /// The JIT's emission state while it emits a module (-Dkwemu-jit; empty
    /// otherwise): off the kernel stack. Stays the last field.
    emit: jc.EmitArea,
};

inline fn hostLoad(comptime T: type, addr: u64) T {
    return std.mem.littleToNative(T, @as(*allowzero align(1) const T, @ptrFromInt(@as(usize, @intCast(addr)))).*);
}
inline fn hostStore(comptime T: type, addr: u64, v: T) void {
    @as(*allowzero align(1) T, @ptrFromInt(@as(usize, @intCast(addr)))).* = std.mem.nativeToLittle(T, v);
}
inline fn chunkMask(off: u64, len: u64) u64 {
    const lo: u6 = @intCast(off >> 6);
    const hi: u6 = @intCast((off + len - 1) >> 6);
    const top: u64 = if (hi == 63) std.math.maxInt(u64) else (@as(u64, 2) << hi) - 1;
    return top & ~((@as(u64, 1) << lo) - 1);
}
/// Low bits of pc discarded by `blockSet` (2: AArch64 instructions are 4-byte
/// aligned, so shifting by 1 left set bit 0 zero inside every 32 KiB window).
pub const block_pc_shift: u6 = 2;
/// What `blockSet` shifts pc's high part by: the low part's width in the
/// default block table. The larger table uses the same shift, so that it is
/// a constant.
pub const block_pc_hi_shift: u6 = block_pc_shift + @ctz(@as(u64, nsets_default));

/// The arrays whose length follows the size `kw_cpu_init` was given. They lie
/// after `Cpu` in this order: the block table (4 ways per set), the JIT's
/// pool entries, per block-table set the way the next new block replaces,
/// and the op arena. Offsets are bytes from the cpu.
pub const Layout = extern struct {
    /// Block-table sets - 1.
    set_mask: u32,
    nblocks: u32,
    /// JIT pool entries (jitcore.zig `PoolEntry`).
    npool: u32,
    /// Op slots: the nursery and the tenured ring (`ring`, a power of two).
    nops: u32,
    ring: u32,
    pool: u32,
    victim: u32,
    ops: u32,

    pub const blocks: usize = @sizeOf(Cpu);

    /// The tenured ring is the largest power of two of ops within a third
    /// of the size, and the JIT's pool grows with it (128 ops per entry).
    /// The block table doubles once, at 16 MiB. What is left goes to the
    /// nursery. The exec TLB keeps its size (.agents/a64/performance.md,
    /// Exec TLB).
    pub fn of(size: usize) Layout {
        const log2 = std.math.log2_int;
        const ring_shift: u5 = @intCast(log2(usize, size / 3) - log2(usize, cpu_size / 3));
        const table_shift: u5 = @intCast(@min(1, log2(usize, size / 4) - log2(usize, cpu_size / 4)));
        var l = grown(ring_shift, table_shift);
        // The default size keeps the op arena it always had.
        l.nops = @intCast(nops_default + (size - cpu_size - (l.ops - grown(0, 0).ops)) / @sizeOf(Slot));
        return l;
    }

    fn grown(ring_shift: u5, table_shift: u5) Layout {
        const nsets: u32 = nsets_default << table_shift;
        const npool: u32 = if (jc.enabled) jc.npool_default << ring_shift else 0;
        const pool: u32 = @intCast(blocks + block_ways * nsets * @sizeOf(Block));
        const victim: u32 = pool + npool * @sizeOf(jc.PoolEntry);
        return .{
            .set_mask = nsets - 1,
            .nblocks = block_ways * nsets,
            .npool = npool,
            .nops = 0,
            .ring = @as(u32, ten_default) << ring_shift,
            .pool = pool,
            .victim = victim,
            .ops = std.mem.alignForward(u32, victim + nsets, @alignOf(Slot)),
        };
    }
};

/// Growing the caches at run time. The kernel reserves `max` bytes and the
/// caches start with the layout of `cpu_size` (`Cpu.cache_size`). A
/// program whose hot code the tenured ring cannot hold keeps compiling
/// blocks the ring has just dropped; one whose code fits drops another
/// program's leftovers and never asks for them again. So the ring counts,
/// per `window` blocks it drops, how many blocks arrive that it dropped
/// before (it remembers a dropped block in `Cpu.dropped`), and at
/// `regens_to_grow` or more of them the CPU switches to the layout of `max`
/// (`Cpu.grow`), once and for good (.agents/a64/performance.md, Cache size,
/// has the ratios measured).
pub const Grow = extern struct {
    /// kw_cpu_init's `size`.
    max: u64,
    /// In the current window: blocks dropped, and dropped blocks that came back.
    drops: u32,
    regens: u32,
    /// A window reached `regens_to_grow`: `grow` at the next compile.
    due: u32,
    /// Not growth, but it fills the padding: evictions in the block table's
    /// current window (jitcore.zig `crowded`).
    crowd: u32 = 0,

    pub const window = 256;
    pub const regens_to_grow = window / 4;
    /// Entries of `Cpu.dropped`: a block comes back a few thousand drops
    /// after its own on a compile, and an entry lasts until another dropped
    /// block takes it.
    pub const dropped_n = 16 * 1024;
};

/// The set of an A64 block (`x86` false) or an x86 one, in a table of
/// `set_mask` + 1 sets. x86 blocks start at any byte, so their hash also
/// takes the two pc bits A64's drops, and bit 63, which keeps i386 keys
/// (pc | 1 << 63) apart from x86-64 ones. Those terms are zero for an A64
/// pc, so the two ISAs' blocks of the same pc are always in different sets
/// (the table's top set bit is flipped): a block whose pc matches in the set
/// an ISA looks in was decoded by that ISA, and switching between an arm64
/// and an x86 task (a kw_set_pgd, so a revalidation) needs no flush.
pub inline fn blockSetOf(set_mask: u32, comptime x86: bool, pc: u64) usize {
    const mask: u64 = set_mask;
    const h = (pc >> block_pc_shift) ^ (pc >> block_pc_hi_shift);
    if (!x86) return @intCast((h & mask) * block_ways);
    const hx = h ^ (pc & ((1 << block_pc_shift) - 1)) ^ (pc >> 63) ^ ((mask + 1) / 2);
    return @intCast((hx & mask) * block_ways);
}

/// Whether the block hooks `D` (lookupIn) are an x86 front end's.
inline fn isX86(comptime D: type) bool {
    return @hasDecl(D, "x86") and D.x86;
}

/// An i386 block key (pc | 1 << 63) as its virtual address.
inline fn keyVa(pc: u64) u64 {
    return if ((pc >> 32) == 0x8000_0000) pc & 0xffff_ffff else pc;
}

pub const Cpu = extern struct {
    phys_base: u64,
    pgd: u64,
    irq_pending: ?*const volatile u32,
    budget: u64,
    icount: u64,
    ev: Event,
    /// 1 while kwemu compiles (jitcore.zig windowOpen): another CPU may then set
    /// `flush_all` instead of waiting for this one's flush.
    jit_busy: u32,
    flush_all: u32,
    /// The size whose layout the caches have: `cpu_size` while they can
    /// grow, then kw_cpu_init's `size`.
    cache_size: u64,
    /// Set by the caller while the bytes past `cache_size` are lent out
    /// (kw_emu.h, "Lending the reserve"): `cache_ask` instead of `grow`.
    cache_hold: u32,
    cache_ask: u32,
    priv: Priv,

    // ---- the arrays after the struct (`Layout`) -------------------------------

    inline fn after(self: *const Cpu, comptime T: type, off: usize) [*]T {
        return @ptrFromInt(@intFromPtr(self) + off);
    }

    pub inline fn blocks(self: *const Cpu) []Block {
        return self.after(Block, Layout.blocks)[0..self.priv.lay.nblocks];
    }

    /// Index of way 0 of an A64 pc's set (`block_ways` consecutive ways). Uses
    /// pc bits 2..27 cleanly across the sets of the default table.
    pub inline fn blockSet(self: *const Cpu, pc: u64) usize {
        return self.blockSetFor(false, pc);
    }

    /// `blockSetOf` in this CPU's block table.
    pub inline fn blockSetFor(self: *const Cpu, comptime x86: bool, pc: u64) usize {
        return blockSetOf(self.priv.lay.set_mask, x86, pc);
    }

    /// Whether block number `i` holds an A64 block (else an x86 one, or none).
    inline fn isA64Block(self: *const Cpu, b: *const Block, i: usize) bool {
        return self.blockSetFor(false, b.pc) == i & ~@as(usize, block_ways - 1);
    }

    // ---- TLB ------------------------------------------------------------------

    /// An x86 run begins: from here to `endLowRun` a data-TLB hit implies an
    /// address below 2^47. An address space belongs to one ISA and
    /// `kw_set_pgd` flushes, so this flush is for a host that mixes them.
    pub fn beginLowRun(self: *Cpu) void {
        if (self.priv.high_fill) self.flushAll();
        self.priv.low_only = true;
    }

    pub fn endLowRun(self: *Cpu) void {
        self.priv.low_only = false;
    }

    pub fn flushAll(self: *Cpu) void {
        self.priv.high_fill = false;
        if (x64_multi_cpu) self.xsFlushAll();
        const d = &self.priv.dlog;
        gx(self, Gx.flushes, 1);
        gx(self, Gx.flushed, d.n);
        if (d.n <= dlog_len) {
            // Every valid data-TLB entry was logged at its fill, so clearing
            // the logged ones clears them all, and emptying the reverse-map
            // bucket of each logged write entry that is still valid empties
            // every chain.
            for (d.e[0..@intCast(d.n)]) |x| {
                const i: usize = x & 0x7fff;
                if (x >> 15 != 0) {
                    self.rmapEmpty(i);
                    self.priv.tlb_w[i].tag = invalid_tag;
                } else self.priv.tlb_r[i].tag = invalid_tag;
            }
        } else {
            // Volatile stores: keep LLVM from turning this into a memset call.
            inline for (.{ &self.priv.tlb_r, &self.priv.tlb_w }) |tlb| {
                const p: [*]volatile Tlb = tlb;
                for (0..dtlb_n) |i| p[i].tag = invalid_tag;
            }
            const h: [*]volatile u16 = &self.priv.wrmap.head;
            for (0..dtlb_n) |i| h[i] = 0;
        }
        d.n = 0;
        // Only `translate` fills an exec-TLB entry, and it logs the set.
        const xl = &self.priv.xlog;
        if (xl.n <= xlog_len) {
            for (xl.e[0..@intCast(xl.n)]) |set| {
                for (self.priv.tlb_x[2 * @as(usize, set) ..][0..2]) |*x| {
                    x.tag = invalid_tag;
                    x.gen = 0;
                }
            }
        } else {
            const x: [*]volatile XTlb = &self.priv.tlb_x;
            for (0..2 * tlb_n) |i| {
                x[i].tag = invalid_tag;
                x[i].gen = 0;
            }
        }
        xl.n = 0;
        if (jc.enabled) jc.clearXfer(self);
        if (rmap_check) {
            self.rmapCheck();
            for (&self.priv.tlb_x) |*x| if (x.tag != invalid_tag or x.gen != 0) @panic("flushAll: an exec-TLB entry outside the logged sets");
        }
    }

    pub fn flushRange(self: *Cpu, start: u64, end: u64) void {
        if (end <= start) return;
        const first = start >> page_shift;
        const last = (end - 1) >> page_shift;
        if (last - first >= flush_range_max) return self.flushAll();
        if (x64_multi_cpu) {
            if (xsLive()) self.x64Sync();
        }
        var vpn = first;
        var xhit = false;
        while (true) : (vpn += 1) {
            const i: usize = @intCast(vpn & (tlb_n - 1));
            const d: usize = @intCast(vpn & (dtlb_n - 1));
            if (self.priv.tlb_r[d].tag == vpn) self.priv.tlb_r[d].tag = invalid_tag;
            if (self.priv.tlb_w[d].tag & ~code_flag == vpn) {
                self.rmapUnlink(d);
                self.priv.tlb_w[d].tag = invalid_tag;
            }
            for (self.priv.tlb_x[2 * i ..][0..2]) |*x| {
                if (x.tag == vpn) {
                    x.tag = invalid_tag;
                    x.gen = 0;
                    xhit = true;
                    if (x64_multi_cpu) {
                        if (self.priv.xs.pubs != 0) self.xsUnmapped((vpn << page_shift) +% x.add);
                    }
                }
            }
            if (jc.enabled and !xhit and jc.xferHasPage(self, vpn)) xhit = true;
            if (vpn == last) break;
        }
        if (xhit and jc.enabled) jc.clearXfer(self);
        if (rmap_check) self.rmapCheck();
    }

    /// Retire every exec-TLB generation: each block is revalidated (same
    /// pc, host address and raw bits) before it runs again. Decoded code
    /// stays in the arena, so blocks that did not change cost one compare
    /// of their raw words.
    pub fn retireAll(self: *Cpu) void {
        gx(self, Gx.retire_all, 1);
        for (&self.priv.tlb_x) |*e| {
            if (e.gen != 0) e.gen = self.newGen();
        }
        if (jc.enabled) jc.clearXfer(self);
    }

    /// A64 IC IVAU (by VA, to the point of unification; the I-cache is PIPT
    /// as CTR_EL0 says): retire the generations of every exec mapping of
    /// the physical page that holds `va`, and end the running block
    /// (`smc`). Cheap when that page holds no decoded code (the code-page
    /// filter says so): new code written for the first time costs only the
    /// two exec-TLB ways of va's own page. No permission check and no fault
    /// (an unmapped va has no decoded code that could still be trusted: its
    /// unmap was flushed).
    pub fn icInvalidate(self: *Cpu, va: u64) void {
        gx(self, Gx.ic_inval, 1);
        const vpn = va >> page_shift;
        var xhit = false;
        for (self.priv.tlb_x[2 * @as(usize, @intCast(vpn & (tlb_n - 1))) ..][0..2]) |*e| {
            if (e.tag == vpn and e.gen != 0) {
                e.gen = self.newGen();
                xhit = true;
            }
        }
        if (self.hostPageOf(va)) |page| {
            if (self.isMarked(page)) {
                xhit = true;
                for (&self.priv.tlb_x) |*e| {
                    if (e.gen != 0 and e.tag != invalid_tag and (e.tag << page_shift) +% e.add == page) e.gen = self.newGen();
                }
            }
        }
        if (xhit and jc.enabled) jc.clearXfer(self);
        self.priv.smc |= 1;
    }

    /// Host address of the page mapped at `va` (any permission), without a
    /// fault or a TLB fill; null if it is not mapped.
    fn hostPageOf(self: *Cpu, va: u64) ?u64 {
        const vpn = va >> page_shift;
        const x = self.priv.tlb_x[2 * @as(usize, @intCast(vpn & (tlb_n - 1))) ..][0..2];
        for (x) |e| if (e.tag == vpn) return (vpn << page_shift) +% e.add;
        const r = self.priv.tlb_r[@intCast(vpn & (dtlb_n - 1))];
        if (r.tag == vpn) return (vpn << page_shift) +% r.add;
        if (va >> 48 != 0) return null;
        var table = self.pgd;
        var level: u6 = 3;
        while (true) : (level -= 1) {
            const e = hostLoad(u64, self.phys_base +% table +% ((va >> (page_shift + 9 * @as(u6, level))) & 511) * 8);
            if (e & pte_v == 0) return null;
            if (e & (pte_r | pte_w | pte_x) != 0) {
                if (level != 0) return null;
                return self.phys_base +% (((e >> 10) & ppn_mask) << page_shift);
            }
            if (level == 0) return null;
            table = ((e >> 10) & ppn_mask) << page_shift;
        }
    }

    /// Host address of `va` if the read TLB maps all `len` bytes from it
    /// within one page (else null: take the per-access path).
    pub inline fn readFast(self: *Cpu, va: u64, comptime len: u64) ?u64 {
        const e = &self.priv.tlb_r[@intCast((va >> page_shift) & (dtlb_n - 1))];
        return if (e.tag == (va +% (len - 1)) >> page_shift) va +% e.add else null;
    }
    /// Host address of `va` if the write TLB maps all `len` bytes from it
    /// within one page and the page holds no decoded code (else null: take
    /// the per-access path, which tracks stores into code).
    pub inline fn writeFast(self: *Cpu, va: u64, comptime len: u64) ?u64 {
        const e = &self.priv.tlb_w[@intCast((va >> page_shift) & (dtlb_n - 1))];
        return if (e.tag == (va +% (len - 1)) >> page_shift) va +% e.add else null;
    }
    pub inline fn hostRead(comptime T: type, addr: u64) T {
        return hostLoad(T, addr);
    }
    pub inline fn hostWrite(comptime T: type, addr: u64, v: T) void {
        hostStore(T, addr, v);
    }

    inline fn newGen(self: *Cpu) u64 {
        self.priv.gen += 1;
        return self.priv.gen;
    }

    // ---- page-table walk ----------------------------------------------------

    fn fault(self: *Cpu, va: u64, access: core.Access) core.Error {
        @branchHint(.cold);
        self.priv.fault_addr = va;
        self.priv.fault_access = @intFromEnum(access);
        return error.PageFault;
    }

    /// Walk the page table for `va` and fill the TLB. Returns the host
    /// address of the page.
    noinline fn translate(self: *Cpu, va: u64, access: core.Access) core.Error!u64 {
        switch (access) {
            .read => count(self, "walks_r", 1),
            .write => count(self, "walks_w", 1),
            .exec => count(self, "walks_x", 1),
        }
        // User addresses are the whole 48 bits the four levels index (as
        // arm64's TTBR0 with 48-bit VAs): no sign-extended upper half.
        if (va >> 47 != 0) {
            if (va >> 48 != 0 or self.priv.low_only) return self.fault(va, access);
            self.priv.high_fill = true;
        }
        var table = self.pgd;
        var level: u6 = 3;
        const pte: u64 = while (true) : (level -= 1) {
            const idx = (va >> (page_shift + 9 * @as(u6, level))) & 511;
            const e = hostLoad(u64, self.phys_base +% table +% idx * 8);
            if (e & pte_v == 0) return self.fault(va, access);
            if (e & (pte_r | pte_w | pte_x) != 0) {
                if (level != 0) return self.fault(va, access); // no superpages
                break e;
            }
            if (level == 0) return self.fault(va, access);
            table = ((e >> 10) & ppn_mask) << page_shift;
        };
        const need: u64 = switch (access) {
            .read => pte_r | pte_u | pte_a,
            .write => pte_w | pte_u | pte_a | pte_d,
            .exec => pte_x | pte_u | pte_a,
        };
        if (pte & need != need) return self.fault(va, access);
        if (pte & (pte_w | pte_r) == pte_w) return self.fault(va, access); // reserved
        const host = self.phys_base +% (((pte >> 10) & ppn_mask) << page_shift);
        const vpn = va >> page_shift;
        const i: usize = @intCast(vpn & (tlb_n - 1));
        const add = host -% (vpn << page_shift);
        switch (access) {
            .read => {
                const d: u16 = @intCast(vpn & (dtlb_n - 1));
                self.priv.tlb_r[d] = .{ .tag = vpn, .add = add };
                self.logFill(d);
            },
            .write => {
                const d: u16 = @intCast(vpn & (dtlb_n - 1));
                // No x86 code valid anywhere: one plain load (none in UP builds).
                const shared_marked = if (x64_multi_cpu) xsLive() and self.xsFill(host) else false;
                if (self.priv.tlb_w[d].tag != invalid_tag) self.rmapUnlink(d);
                self.priv.tlb_w[d] = .{ .tag = if (shared_marked or self.isMarked(host)) vpn | code_flag else vpn, .add = add };
                self.rmapLink(d, host);
                if (rmap_check) self.rmapCheck();
                self.logFill(d | 0x8000);
            },
            .exec => {
                const x = self.priv.tlb_x[2 * i ..][0..2];
                if (x[0].tag != invalid_tag) {
                    x[1] = x[0];
                } else if (x[1].tag == invalid_tag) {
                    // The set's first fill since `flushAll` (or since
                    // `flushRange` emptied it: then it is logged twice).
                    const xl = &self.priv.xlog;
                    if (xl.n < xlog_len) xl.e[@intCast(xl.n)] = @intCast(i);
                    if (xl.n <= xlog_len) xl.n += 1;
                }
                x[0] = .{ .tag = vpn, .add = add, .gen = self.newGen() };
            },
        }
        return host;
    }

    /// Note a data-TLB fill (`DLog`).
    inline fn logFill(self: *Cpu, x: u16) void {
        const d = &self.priv.dlog;
        if (d.n < dlog_len) d.e[@intCast(d.n)] = x;
        if (d.n <= dlog_len) d.n += 1;
    }

    /// Host address of `va` for a read (no straddle handling).
    inline fn readHost(self: *Cpu, va: u64) core.Error!u64 {
        const vpn = va >> page_shift;
        const e = &self.priv.tlb_r[@intCast(vpn & (dtlb_n - 1))];
        if (e.tag == vpn) return va +% e.add;
        return (try self.translate(va, .read)) + (va & page_mask);
    }

    /// Host address of `va` for an exec fetch.
    inline fn execHost(self: *Cpu, va: u64) core.Error!u64 {
        const vpn = va >> page_shift;
        const x = self.priv.tlb_x[2 * @as(usize, @intCast(vpn & (tlb_n - 1))) ..][0..2];
        if (x[0].tag == vpn) return va +% x[0].add;
        if (x[1].tag == vpn) return va +% x[1].add;
        return (try self.translate(va, .exec)) + (va & page_mask);
    }

    /// Generation of pc's exec-TLB entry (0 if it has none).
    inline fn execGen(self: *Cpu, pc: u64) u64 {
        const vpn = pc >> page_shift;
        const x = self.priv.tlb_x[2 * @as(usize, @intCast(vpn & (tlb_n - 1))) ..][0..2];
        return if (x[0].tag == vpn) x[0].gen else if (x[1].tag == vpn) x[1].gen else 0;
    }

    /// Generation of the exec-TLB entry of pc's page (0 if it has none).
    pub fn execGenOf(self: *Cpu, pc: u64) u64 {
        return self.execGen(keyVa(pc));
    }

    /// Host address of `va` for a write of `len` bytes that stays in the
    /// page; handles stores into pages with decoded code.
    fn writeHost(self: *Cpu, va: u64, len: u64) core.Error!u64 {
        const vpn = va >> page_shift;
        const i: usize = @intCast(vpn & (dtlb_n - 1));
        const e = &self.priv.tlb_w[i];
        if (e.tag == vpn) return va +% e.add;
        if (e.tag != vpn | code_flag) _ = try self.translate(va, .write);
        const host = va +% e.add;
        if (e.tag & code_flag != 0 and !self.codeStore(host, len)) e.tag = vpn; // page has no code left
        return host;
    }

    // ---- write-TLB reverse map (`WRmap`) --------------------------------------

    inline fn rmapBucket(host_page: u64) usize {
        return @intCast((host_page >> page_shift) & (dtlb_n - 1));
    }

    /// Host page of write-TLB entry `e` (valid; the shift drops code_flag).
    inline fn wHostPage(e: Tlb) u64 {
        return (e.tag << page_shift) +% e.add;
    }

    /// Slot `i` was just filled with a mapping of host `page`'s page.
    inline fn rmapLink(self: *Cpu, i: usize, page: u64) void {
        const r = &self.priv.wrmap;
        const b = rmapBucket(page);
        r.next[i] = r.head[b];
        r.head[b] = @intCast(i + 1);
    }

    /// Take valid slot `i` out of its chain (before it is replaced or
    /// invalidated). Chains average under one entry per bucket.
    fn rmapUnlink(self: *Cpu, i: usize) void {
        const r = &self.priv.wrmap;
        var p: *u16 = &r.head[rmapBucket(wHostPage(self.priv.tlb_w[i]))];
        while (p.* != 0) : (p = &r.next[p.* - 1]) {
            if (p.* - 1 == i) {
                p.* = r.next[i];
                return;
            }
        }
        unreachable; // a valid entry is in the chain of its bucket
    }

    /// flushAll with the fill log: empty the chain that holds slot `i` if it
    /// is valid.
    inline fn rmapEmpty(self: *Cpu, i: usize) void {
        const e = self.priv.tlb_w[i];
        if (e.tag != invalid_tag) self.priv.wrmap.head[rmapBucket(wHostPage(e))] = 0;
    }

    /// Set code_flag on every write-TLB entry that maps host `page`.
    inline fn rmapFlag(self: *Cpu, page: u64) void {
        const r = &self.priv.wrmap;
        var p = r.head[rmapBucket(page)];
        while (p != 0) : (p = r.next[p - 1]) {
            const e = &self.priv.tlb_w[p - 1];
            if (e.tag & code_flag == 0 and wHostPage(e.*) == page) e.tag |= code_flag;
        }
    }

    /// Tests: the reverse map holds exactly the valid write entries, each in
    /// the chain of its bucket once, and no valid entry of a marked page
    /// lacks code_flag (the invariant of `markCode`).
    pub fn rmapCheck(self: *Cpu) void {
        const r = &self.priv.wrmap;
        var seen = [_]bool{false} ** dtlb_n;
        for (0..dtlb_n) |b| {
            var p = r.head[b];
            while (p != 0) : (p = r.next[p - 1]) {
                const i = p - 1;
                if (seen[i]) @panic("rmap: slot in two chains or a cycle");
                seen[i] = true;
                const e = self.priv.tlb_w[i];
                if (e.tag == invalid_tag) @panic("rmap: invalid entry in a chain");
                if (rmapBucket(wHostPage(e)) != b) @panic("rmap: entry in the wrong chain");
            }
        }
        for (self.priv.tlb_w, 0..) |e, i| {
            if (e.tag == invalid_tag) continue;
            if (!seen[i]) @panic("rmap: valid entry in no chain");
            if (e.tag & code_flag == 0 and self.isMarked(wHostPage(e))) @panic("rmap: marked page with an unflagged write entry");
        }
    }

    // ---- decoded-code tracking ------------------------------------------------

    /// The ways of the mark set of `host_page`.
    inline fn markSet(self: *Cpu, host_page: u64) *[mark_ways]Mark {
        const i: usize = @intCast((host_page >> page_shift) & (nmarks / mark_ways - 1));
        return self.priv.marks[i * mark_ways ..][0..mark_ways];
    }

    /// The mark of `page` (its key: `page | 1`, miss count aside), or null.
    inline fn markOf(self: *Cpu, page: u64) ?*Mark {
        for (self.markSet(page)) |*m| if (m.key & ~key_flags == page | 1) return m;
        return null;
    }

    /// Whether the page holding host address `host` has a marked chunk
    /// (pub for the tests).
    pub fn isMarked(self: *Cpu, host: u64) bool {
        const m = self.markOf(host & ~page_mask) orelse return false;
        return m.mask != 0;
    }

    /// Record that `mask` chunks of `page` hold decoded code; stores to a
    /// page that gets its first marked chunk take the slow path from now on
    /// (its write-TLB entries are found through the reverse map, `WRmap`).
    /// x86 with several CPUs: and hold this CPU's reference to the page in
    /// the shared table (`xsHold`); true if that published the page (its
    /// first reference: the caller checks the block's bytes again).
    fn markCode(self: *Cpu, comptime x86: bool, page: u64, mask: u64) bool {
        if (x86 and x64_multi_cpu) {
            const first = self.markChunks(page, mask);
            if (first) self.rmapFlag(page);
            const announced = self.xsHold(page);
            if (first and rmap_check) self.rmapCheck();
            return announced;
        }
        if (!self.markChunks(page, mask)) return false;
        self.rmapFlag(page);
        if (rmap_check) self.rmapCheck();
        return false;
    }

    /// lookupSlow: x86 block `b` was decoded or revalidated and its page
    /// published only then (`markCode` true). A store by another CPU between
    /// the reads of the decode and the publication went through a write-TLB
    /// entry that the publication did not flag, and that CPU need not catch
    /// up before it drops the entry: read the bytes again now that the page
    /// is published (the publication's read-modify-writes order this after
    /// it). A difference moves the code epoch, so this CPU (at its next
    /// check, after running the block once, as concurrent cross-modifying
    /// code may) and every other one check their blocks again.
    fn xsRecheck(self: *Cpu, comptime D: type, b: *const Block) void {
        if (!x64_multi_cpu) return;
        if (!D.validate(self, b)) _ = @atomicRmw(u64, &x64_code_epoch.v, .Add, 1, .seq_cst);
    }

    // ---- x86 code shared between CPUs (see `x64_code_epoch`) --------------------

    /// This CPU has valid x86 code in `page` (its mark was just set): hold a
    /// reference in the shared table. A page's first reference is
    /// announced in the ring (`xsAnnounce`); true then.
    fn xsHold(self: *Cpu, page: u64) bool {
        const m = self.markOf(page) orelse unreachable;
        if (m.key & mark_pub != 0) return false;
        m.key |= mark_pub;
        self.priv.xs.pubs += 1;
        _ = @atomicRmw(u64, &xs_refs.v, .Add, 1, .seq_cst);
        const pn = page >> page_shift;
        const bin = &xs_table[@intCast(pn & (xs_bins - 1))];
        const fits = pn < @as(u64, 1) << (64 - xs_count_bits);
        const first: ?u64 = blk: {
            retry: while (fits) {
                for (bin[1..]) |*w| {
                    const v = @atomicLoad(u64, w, .seq_cst);
                    if (v >> xs_count_bits != pn or v & xs_count_mask == 0) continue;
                    if (@cmpxchgStrong(u64, w, v, v + 1, .seq_cst, .seq_cst) == null) break :blk null;
                    continue :retry;
                }
                for (bin[1..]) |*w| {
                    const v = @atomicLoad(u64, w, .seq_cst);
                    if (v & xs_count_mask != 0) continue;
                    if (@cmpxchgStrong(u64, w, v, pn << xs_count_bits | 1, .seq_cst, .seq_cst) == null) break :blk pn;
                    continue :retry;
                }
                break;
            }
            // No word free: the bin's count (every page of the bin published).
            break :blk if (@atomicRmw(u64, &bin[0], .Add, 1, .seq_cst) == 0) xs_pn_all else null;
        };
        if (first) |p| self.xsAnnounce(p);
        return first != null;
    }

    /// Give back the reference mark `m` holds.
    fn xsLetGo(self: *Cpu, m: *Mark) void {
        m.key &= ~mark_pub;
        self.priv.xs.pubs -= 1;
        const pn = (m.key & ~page_mask) >> page_shift;
        const bin = &xs_table[@intCast(pn & (xs_bins - 1))];
        retry: while (true) {
            for (bin[1..]) |*w| {
                const v = @atomicLoad(u64, w, .seq_cst);
                if (v >> xs_count_bits != pn or v & xs_count_mask == 0) continue;
                if (@cmpxchgStrong(u64, w, v, v - 1, .seq_cst, .seq_cst) == null) break :retry;
                continue :retry;
            }
            // Counted in the bin's word 0 (or moved there: counts of one page
            // are interchangeable).
            _ = @atomicRmw(u64, &bin[0], .Sub, 1, .seq_cst);
            break;
        }
        _ = @atomicRmw(u64, &xs_refs.v, .Sub, 1, .seq_cst);
    }

    /// Give back every reference this CPU holds.
    fn xsLetGoAll(self: *Cpu) void {
        if (self.priv.xs.pubs == 0) return;
        for (&self.priv.marks) |*m| {
            if (m.key & mark_pub != 0) self.xsLetGo(m);
        }
    }

    /// Page number `pn` (or every page of a bin: `xs_pn_all`) got its first
    /// reference: move the mark epoch and name the page in the ring.
    fn xsAnnounce(self: *Cpu, pn: u64) void {
        const e = @atomicRmw(u64, &x64_mark_epoch.v, .Add, 1, .seq_cst) +% 1;
        const v = xsLap(e) << 52 | @as(u64, self.priv.xs.tag & 0xffff) << xs_pn_bits | @min(pn, xs_pn_all);
        @atomicStore(u64, &xs_ring[@intCast(e % xs_ring_n)], v, .seq_cst);
    }

    /// The lap of ring entry `e` (1-4095: a zeroed entry belongs to none).
    inline fn xsLap(e: u64) u64 {
        return (e / xs_ring_n) % 4095 + 1;
    }

    /// Catch this CPU's write TLB up with the pages published since it last
    /// did: flag its entries of those pages (later stores take `codeStore`)
    /// and, if it had any, move the code epoch, since a store through one
    /// before may have changed code another CPU validated. Called by
    /// src/x64/tier.zig when the mark epoch moved, at kw_x64_run's exit
    /// (`x64Leave`), and before a write-TLB entry is replaced or flushed
    /// (`xsFill`, `flushAll`, `flushRange`), so that no entry leaves unseen.
    pub fn x64Sync(self: *Cpu) void {
        if (!x64_multi_cpu) return;
        const m = @atomicLoad(u64, &x64_mark_epoch.v, .seq_cst);
        const from = self.priv.xs.synced;
        if (m == from) return;
        self.priv.xs.synced = m;
        var any = false;
        // Overrun, an entry not yet written, or a whole bin: every entry.
        var all = m -% from > xs_ring_n;
        var e = from;
        while (!all and e != m) {
            e +%= 1;
            const v = @atomicLoad(u64, &xs_ring[@intCast(e % xs_ring_n)], .seq_cst);
            if (v >> 52 != xsLap(e)) {
                all = true;
            } else if ((v >> xs_pn_bits) & 0xffff != self.priv.xs.tag & 0xffff) {
                // Another CPU's page (its own were flagged when it marked them).
                const pn = v & xs_pn_all;
                if (pn == xs_pn_all) all = true else any = self.rmapFlagAll(pn << page_shift) or any;
            }
        }
        if (all) {
            for (&self.priv.tlb_w) |*w| {
                if (w.tag == invalid_tag or !xsMarked(wHostPage(w.*) >> page_shift)) continue;
                w.tag |= code_flag;
                any = true;
            }
        }
        if (any) {
            const old = @atomicRmw(u64, &x64_code_epoch.v, .Add, 1, .seq_cst);
            // This CPU's own blocks need no retiring for it.
            if (old == self.priv.x64.seen_epoch) self.priv.x64.seen_epoch = old +% 1;
            if (rmap_check) self.rmapCheck();
        }
    }

    /// The x86 run loop's name for `x64Sync` (src/x64/tier.zig).
    pub fn syncX64WriteTlb(self: *Cpu) void {
        self.x64Sync();
    }

    /// kw_x64_run returns (src/x64/run.zig), and kw_x64_sync after kw_run:
    /// catch up before the kernel acts on what the task did (a futex wake-up
    /// of a thread that runs the code it wrote).
    pub fn x64Leave(self: *Cpu) void {
        if (!x64_multi_cpu) return;
        // A full barrier first: a store of this CPU still buffered in the
        // host is then seen by any CPU that publishes its page after this
        // CPU's check (it reads the bytes again, `xsRecheck`), or this
        // check sees that publication.
        _ = @atomicRmw(u32, &self.priv.hart.fence_word, .Add, 0, .seq_cst);
        if (xsLive() and xsMarkEpoch() != self.priv.xs.synced) self.x64Sync();
    }

    /// kw_x64_code_written: the kernel wrote [host, host + len) other than
    /// through a guest store (copy_to_user, a page-cache write,
    /// process_vm_writev), after the write. x86 code expects any write to
    /// be seen by the next fetch, so the blocks decoded from those bytes
    /// must be checked again before they run: this CPU's through its marks,
    /// as a store into them (`codeStore`), the other CPUs' through the
    /// shared table and the code epoch. Cheap when no decoded code is there:
    /// a mark-set probe per page, and with several CPUs one plain load
    /// while no x86 block is valid anywhere.
    pub fn x64CodeWritten(self: *Cpu, host: u64, len: u64) void {
        if (len == 0) return;
        const end = host +% len;
        var page = host & ~page_mask;
        var shared = false;
        const live = x64_multi_cpu and xsLive();
        while (true) : (page +%= page_size) {
            const lo = if (page < host) host - page else 0;
            const hi = if (end -% page < page_size) end -% page else page_size;
            if (self.markOf(page)) |m| {
                const bits = chunkMask(lo, hi - lo);
                if (m.mask & bits != 0) {
                    gx(self, Gx.cs_hits, 1);
                    m.mask &= ~bits;
                    self.unmarkPage(page);
                    if (x64_multi_cpu and m.mask == 0 and m.key & mark_pub != 0) self.xsLetGo(m);
                }
            }
            if (live and !shared) shared = xsMarked(page >> page_shift);
            if (end -% page <= page_size) break;
        }
        // After the write (the caller's contract), so a CPU that sees the
        // epoch move reads the new bytes when it revalidates.
        if (x64_multi_cpu and shared) _ = @atomicRmw(u64, &x64_code_epoch.v, .Add, 1, .seq_cst);
    }

    /// kw_x64_set_tsc_aux / RDTSCP (src/x64/ctrl.zig).
    pub fn setX64TscAux(self: *Cpu, v: u32) void {
        self.priv.tsc_aux = v;
    }
    pub inline fn x64TscAux(self: *const Cpu) u32 {
        return self.priv.tsc_aux;
    }

    /// A write-TLB fill of host address `host` while x86 code is valid on
    /// some CPU: catch up first (the fill may replace an entry), then
    /// whether the page is published.
    noinline fn xsFill(self: *Cpu, host: u64) bool {
        if (xsMarkEpoch() != self.priv.xs.synced) self.x64Sync();
        return xsMarked(host >> page_shift);
    }

    /// flushAll: catch up before the write TLB goes, and give back every
    /// reference (no exec-TLB entry is left, so no x86 block of this CPU is
    /// valid; each one marks its page again when it is revalidated).
    fn xsFlushAll(self: *Cpu) void {
        if (xsLive() and xsMarkEpoch() != self.priv.xs.synced) self.x64Sync();
        self.xsLetGoAll();
    }

    /// flushRange dropped an exec-TLB entry of host `page`: give back its
    /// reference if no other entry maps the page (none of its blocks is valid).
    fn xsUnmapped(self: *Cpu, page: u64) void {
        const m = self.markOf(page) orelse return;
        if (m.key & mark_pub == 0) return;
        for (&self.priv.tlb_x) |e| {
            if (e.tag != invalid_tag and (e.tag << page_shift) +% e.add == page) return;
        }
        self.xsLetGo(m);
    }

    /// Set code_flag on every write-TLB entry that maps host `page`; true if
    /// there is one.
    fn rmapFlagAll(self: *Cpu, page: u64) bool {
        const r = &self.priv.wrmap;
        var any = false;
        var p = r.head[rmapBucket(page)];
        while (p != 0) : (p = r.next[p - 1]) {
            const e = &self.priv.tlb_w[p - 1];
            if (wHostPage(e.*) != page) continue;
            e.tag |= code_flag;
            any = true;
        }
        return any;
    }

    /// Drop every x86 block and its compiled code, and nothing of A64's
    /// (src/x64/run.zig: XCR0 changed, or the enabled x86 features: the x86
    /// decoder depends on them).
    pub fn dropX86Blocks(self: *Cpu) void {
        for (self.blocks(), 0..) |*b, i| {
            if (b.pc == std.math.maxInt(u64) or self.isA64Block(b, i)) continue;
            if (jc.enabled) jc.drop(self, b);
            b.pc = std.math.maxInt(u64);
            b.tgen = no_tgen;
            b.op = op_gone;
        }
        if (jc.enabled) jc.clearXfer(self);
        if (x64_multi_cpu) self.xsLetGoAll();
    }

    /// The mark part of `markCode`; true if `page` had no marked chunk
    /// before (its write-TLB entries need the flag; later fills check
    /// `isMarked`, and a store clears an entry's flag only when the page has
    /// no marked chunk left). Marks are exact, one per page: a page that
    /// finds its set full takes a way whose page has no marked chunk left,
    /// else another way, and that page's exec-TLB generations are retired
    /// (`unmarkPage`), so none of its blocks runs again before it is
    /// revalidated, which marks it again. (A slot shared by the pages that
    /// hashed to it, as before 2026-12-01, flagged the stores of every page
    /// of the slot, and one of them that hit a shared chunk retired every
    /// exec-TLB generation: ~180K times per run of Firefox's page load.)
    fn markChunks(self: *Cpu, page: u64, mask: u64) bool {
        const set = self.markSet(page);
        const key = page | 1;
        var free: ?*Mark = null;
        for (set) |*m| {
            if (m.key & ~key_flags == key) {
                const was = m.mask;
                m.mask |= mask;
                return was == 0;
            }
            if (free == null and m.mask == 0) free = m;
        }
        const m = free orelse blk: {
            // Full: a way picked by the low bits of the generation counter.
            const v = &set[@intCast(self.priv.gen & (mark_ways - 1))];
            gx(self, Gx.mark_evictions, 1);
            self.unmarkPage(v.key & ~page_mask);
            break :blk v;
        };
        // The way's page has no valid block of this CPU left (no marked
        // chunk, or its generations were just retired).
        if (x64_multi_cpu and m.key & mark_pub != 0) self.xsLetGo(m);
        m.key = key;
        m.mask = mask;
        return true;
    }

    /// Retire the exec-TLB generations of every mapping of host `page`: its
    /// blocks are revalidated (same raw words) before they run again.
    fn unmarkPage(self: *Cpu, page: u64) void {
        for (&self.priv.tlb_x) |*e| {
            if (e.gen != 0 and e.tag != invalid_tag and (e.tag << page_shift) +% e.add == page) {
                gx(self, Gx.cs_retired, 1);
                e.gen = self.newGen();
            }
        }
        // Unconditional: the transfer cache may name blocks of this page
        // whose exec-TLB entry was already evicted.
        if (jc.enabled) jc.clearXfer(self);
    }

    pub fn finishSmc(self: *Cpu) void {
        if (x64_multi_cpu and self.priv.smc & 2 != 0) {
            // A reader may have consumed codeStore's early epoch and
            // validated the old bytes before the writer actually stored.
            // Publish again before any later guest instruction can expose
            // completion. Both ISAs and raw-pointer atomics finish here.
            _ = @atomicRmw(u64, &x64_code_epoch.v, .Add, 1, .seq_cst);
        }
        self.priv.smc = 0;
    }

    /// A store of `len` bytes at host address `host` (in a code-flagged
    /// page). Invalidates the blocks it may hit. Returns whether the page
    /// still holds marked code.
    noinline fn codeStore(self: *Cpu, host: u64, len: u64) bool {
        const page = host & ~page_mask;
        gx(self, Gx.cs_calls, 1);
        var hit = false;
        var shared = false;
        const m = self.markOf(page);
        if (m) |mk| {
            const bits = chunkMask(host & page_mask, len);
            if (mk.mask & bits != 0) {
                gx(self, Gx.cs_hits, 1);
                mk.mask &= ~bits;
                self.unmarkPage(page);
                hit = true;
                if (x64_multi_cpu and mk.mask == 0 and mk.key & mark_pub != 0) self.xsLetGo(mk);
            } else if (mk.mask != 0) {
                if (mk.key & miss_bits != miss_bits) mk.key += miss_one else self.staleMarks(mk, page);
            }
        }
        // Another CPU may trust x86 code of the page (no x86 code anywhere:
        // one plain load).
        if (x64_multi_cpu and xsLive()) {
            if (xsMarked(page >> page_shift)) {
                self.priv.smc |= 2;
                _ = @atomicRmw(u64, &x64_code_epoch.v, .Add, 1, .seq_cst);
                hit = true;
                shared = true;
            }
        }
        if (hit) self.priv.smc |= 1;
        // A published page stays flagged: other CPUs' decodes of it are not
        // in this CPU's marks.
        return (if (m) |mk| mk.mask != 0 else false) or shared;
    }

    /// `page` missed its marked chunks `mark_misses` times since it was last
    /// checked. If no exec-TLB entry maps it, drop its marks: a frame that
    /// held code of an unmapped mapping or of a process that is gone (the
    /// kernel hands it out again as data, or as a stack) would otherwise
    /// send every store into it down the slow path, and from compiled code
    /// back to `run`, until a nursery reset or a store into a marked chunk.
    ///
    /// Safe without retiring a generation or ending the running block: a
    /// block is trusted (`lookupIn`, the JIT's checked entries and chained
    /// lookups) only while its tgen is the generation of a live exec-TLB
    /// entry of its pc's page; a generation is unique to one fill (or one
    /// retire, which keeps the entry's tag and add), and flushes zero it with
    /// the tag. So that entry maps the block's host page, and a page that no
    /// entry maps holds no trusted block, nor one running now (blocks in
    /// flight, a compiled function's checked members included, were trusted
    /// when they started, and nothing in a block or in compiled code changes
    /// the exec TLB). Each of the page's blocks is revalidated by
    /// `lookupSlow` before it runs again, which marks it again. Marks are
    /// per kw_cpu, and another CPU's stores never consult them (the code
    /// epoch covers those: a64/tier.md, Coherence).
    noinline fn staleMarks(self: *Cpu, m: *Mark, page: u64) void {
        gx(self, Gx.miss_checks, 1);
        for (&self.priv.tlb_x) |*e| {
            if (e.gen != 0 and e.tag != invalid_tag and (e.tag << page_shift) +% e.add == page) {
                m.key &= ~miss_bits;
                return;
            }
        }
        gx(self, Gx.mark_drops, 1);
        if (x64_multi_cpu and m.key & mark_pub != 0) self.xsLetGo(m);
        m.* = .{ .key = 0, .mask = 0 };
        if (jc.enabled) jc.clearXfer(self);
    }

    /// Drop every decoded block and all compiled code (kw_cpu_init,
    /// kw_set_isa, kw_host_reset, tests).
    pub fn resetCache(self: *Cpu) void {
        self.clearDropped();
        self.dropCache();
    }

    /// The blocks the tenured ring dropped, by `droppedAt`, while the caches
    /// can still grow: in the last bytes of the reserved size, which the
    /// layout in use does not reach.
    fn dropped(self: *Cpu) *[Grow.dropped_n]u32 {
        std.debug.assert(self.cache_size + @sizeOf([Grow.dropped_n]u32) <= self.priv.grow.max);
        return @ptrFromInt(@intFromPtr(self) + self.priv.grow.max - @sizeOf([Grow.dropped_n]u32));
    }

    /// Where `dropped` keeps b, and what it keeps of it (never 0: an empty
    /// entry). A block is its pc and its host address: another program's
    /// code at the same pc is not the block that was dropped, the same
    /// binary's in another process is.
    inline fn droppedAt(b: *const Block) struct { usize, u32 } {
        const key = (b.pc >> block_pc_shift) *% 0x9e37_79b9_7f4a_7c15 ^ (b.host >> block_pc_shift) *% 0xc2b2_ae3d_27d4_eb4f ^
            // (x86 blocks start at any byte.)
            ((b.pc & ((1 << block_pc_shift) - 1)) << 1);
        return .{ @intCast(key >> (64 - @ctz(@as(usize, Grow.dropped_n)))), @as(u32, @truncate(key)) | 1 };
    }

    /// (`due` stays: a host reset between the request for the reserve and
    /// the growth must not leave the reserve taken and unused.)
    fn clearDropped(self: *Cpu) void {
        self.priv.grow.drops = 0;
        self.priv.grow.regens = 0;
        if (self.cache_size == self.priv.grow.max) return;
        // Volatile stores: no memset import in the wasm object.
        const tags: [*]volatile u32 = self.dropped();
        for (0..Grow.dropped_n) |i| tags[i] = 0;
    }

    /// The tenured ring drops b's ops.
    fn noteDropped(self: *Cpu, b: *const Block) void {
        const g = &self.priv.grow;
        if (self.cache_size == g.max) return;
        gx(self, Gx.ring_drops, 1);
        const at, const tag = droppedAt(b);
        self.dropped()[at] = tag;
        g.drops += 1;
        if (g.drops < Grow.window) return;
        if (stats_on) {
            const most = &self.priv.stats.jit.hb[Gx.base + Gx.window_regens_max];
            most.* = @max(most.*, g.regens);
        }
        if (g.regens >= Grow.regens_to_grow) g.due = 1;
        g.drops = 0;
        g.regens = 0;
    }

    /// A new window of block-table evictions: every set counts from 0
    /// (jitcore.zig `crowded`), and keeps its rotation.
    pub fn clearCrowds(self: *Cpu) void {
        const nsets = @as(usize, self.priv.lay.set_mask) + 1;
        // Volatile, eight sets at a time: no memset import in the wasm object.
        const w: [*]align(1) volatile u64 = @ptrCast(self.after(u8, self.priv.lay.victim));
        for (0..nsets / 8) |i| w[i] &= 0x0101_0101_0101_0101 * @as(u64, block_ways - 1);
    }

    /// b's ops are copied to the tenured ring.
    fn noteTenured(self: *Cpu, b: *const Block) void {
        const g = &self.priv.grow;
        if (self.cache_size == g.max) return;
        const at, const tag = droppedAt(b);
        if (self.dropped()[at] != tag) return;
        self.dropped()[at] = 0;
        gx(self, Gx.ring_regens, 1);
        g.regens += 1;
    }

    /// Whether the caches should switch to the larger layout now (jitcore.zig `compile`).
    pub inline fn growDue(self: *const Cpu) bool {
        return self.priv.grow.due != 0;
    }

    /// Switch to the layout of the reserved size. Every array after `Cpu`
    /// moves or changes its length (the block table's sets split, compiled
    /// code names pool entries and blocks by their offsets), so every
    /// decoded block and all compiled code go, as in `resetCache`: `run`
    /// calls this between blocks and looks its block up again. It touches
    /// only struct kw_cpu (jitcore.zig, the compile window).
    pub fn grow(self: *Cpu) void {
        std.debug.assert(self.cache_size < self.priv.grow.max);
        gx(self, Gx.grows, 1);
        // (`run` adds a slice's instructions when it returns: as of its start.)
        if (stats_on) self.priv.stats.jit.hb[Gx.base + Gx.grow_icount] = self.icount;
        self.dropCache();
        self.setLayout(@intCast(self.priv.grow.max));
        // The block table and the pool entries now lie where ops did.
        const words: [*]volatile u64 = @ptrFromInt(@intFromPtr(self) + Layout.blocks);
        for (0..(self.priv.lay.ops - Layout.blocks) / 8) |i| words[i] = 0;
        self.dropCache();
        if (jc.enabled) jc.poolResized(self);
    }

    fn setLayout(self: *Cpu, size: usize) void {
        self.cache_size = size;
        self.priv.lay = .of(size);
        self.priv.nursery = self.priv.lay.nops - self.priv.lay.ring;
        self.priv.ten_mask = self.priv.lay.ring - 1;
        self.priv.grow.due = 0;
    }

    fn dropCache(self: *Cpu) void {
        count(self, "resets", 1);
        if (stats_on) for (self.blocks(), 0..) |*b, i| if (self.isA64Block(b, i)) a64_tier.axLost(self, b, true);
        if (jc.enabled) {
            jc.releaseAll(self);
            jc.clearXfer(self);
        }
        // Volatile stores: no memset import in the wasm object.
        const bs: [*]volatile Block = self.blocks().ptr;
        for (0..self.priv.lay.nblocks) |i| {
            bs[i].pc = std.math.maxInt(u64);
            bs[i].tgen = no_tgen;
        }
        self.clearMarks();
        self.priv.ops_used = 0;
        self.priv.ten_head = self.priv.nursery;
        self.priv.ten_tail = self.priv.nursery;
    }

    fn clearMarks(self: *Cpu) void {
        if (x64_multi_cpu) self.xsLetGoAll();
        const ms: [*]volatile Mark = &self.priv.marks;
        for (0..nmarks) |i| {
            ms[i].key = 0;
            ms[i].mask = 0;
        }
    }

    /// The nursery is full: discard the ops of every block decoded there.
    /// Compiled blocks keep running (their ops are in the tenured part); the
    /// other blocks stay in the table with their pc, host and compile
    /// countdown (`op_gone`), so a block that is decoded again goes on
    /// counting where it was instead of starting over. (pub for the tests)
    pub noinline fn resetNursery(self: *Cpu) void {
        count(self, "resets", 1);
        if (stats_on) a64_tier.axReset(self);
        if (stats_on) for (0..nmarks / mark_ways) |i| {
            var n: usize = 0;
            for (self.priv.marks[i * mark_ways ..][0..mark_ways]) |m| n += @intFromBool(m.mask != 0);
            gx(self, Gx.marked_at_reset, n);
            if (n == mark_ways) gx(self, Gx.full_at_reset, 1);
        };
        // Code marks are rebuilt from the blocks whose ops stay (tenured
        // blocks) and that are valid under the current exec-TLB fill of
        // their page: any other block is revalidated, and so marked again,
        // before it runs (`staleMarks` says why). Marking every tenured
        // block would bring back the marks of code that is gone (another
        // process's, an unmapped JIT page's) at every reset. (An x86 block's
        // pc is its key: `keyVa`.)
        //
        // Several CPUs: a page whose x86 blocks stay valid keeps its
        // reference in the shared table (its mark keeps its key with
        // `mark_pub` meanwhile), the others give theirs back. A valid x86
        // block always has one, so with none held the rebuild is the plain one.
        const xs_keep = x64_multi_cpu and self.priv.xs.pubs != 0;
        if (xs_keep) {
            for (&self.priv.marks) |*m| {
                m.mask = 0;
                m.key = if (m.key & mark_pub != 0) m.key & ~miss_bits else 0;
            }
        } else self.clearMarks();
        const bs: [*]volatile Block = self.blocks().ptr;
        for (0..self.priv.lay.nblocks) |i| {
            if (bs[i].pc == std.math.maxInt(u64) or bs[i].op == op_gone) continue;
            if (bs[i].op < self.priv.nursery) {
                if (jc.enabled) std.debug.assert(bs[i].jx.st < jc.compiled);
                bs[i].op = op_gone;
                bs[i].tgen = no_tgen;
            } else if (bs[i].tgen != 0 and bs[i].tgen == self.execGen(keyVa(bs[i].pc))) {
                const page = bs[i].host & ~page_mask;
                _ = self.markChunks(page, bs[i].mask);
                // Valid before the reset (its reference was held or given
                // back just now, so no store went unseen): no recheck.
                if (xs_keep and self.blockSetFor(false, bs[i].pc) != i & ~@as(usize, block_ways - 1)) _ = self.xsHold(page);
            }
        }
        if (xs_keep) {
            for (&self.priv.marks) |*m| {
                if (m.mask != 0) continue;
                if (m.key & mark_pub != 0) self.xsLetGo(m);
                m.key = 0;
            }
        }
        // Stores into the marked pages take the slow path (markCode does
        // this per page).
        for (&self.priv.marks) |*m| {
            if (m.mask != 0) self.rmapFlag(m.key & ~page_mask);
        }
        if (rmap_check) self.rmapCheck();
        if (jc.enabled) jc.clearXfer(self);
        self.priv.ops_used = 0;
    }

    /// Free every compiled module and discard the ops of every block copied
    /// to the tenured ring (they keep pc, host and countdown, as in
    /// `resetNursery`); the numbering starts again. Their code marks stay
    /// until the next nursery reset (marks may cover more than decoded code).
    pub fn resetTenured(self: *Cpu) void {
        if (stats_on) a64_tier.axTenReset(self);
        if (jc.enabled) {
            jc.releaseAll(self);
            jc.clearXfer(self);
        }
        const bs: [*]volatile Block = self.blocks().ptr;
        for (0..self.priv.lay.nblocks) |i| {
            if (bs[i].pc == std.math.maxInt(u64) or bs[i].op == op_gone) continue;
            if (bs[i].op >= self.priv.nursery) {
                bs[i].op = op_gone;
                bs[i].tgen = no_tgen;
            }
        }
        self.priv.ten_head = self.priv.nursery;
        self.priv.ten_tail = self.priv.nursery;
    }

    /// The tenured numbering is close to its end (`ten_renumber`).
    pub inline fn tenuredWorn(self: *const Cpu) bool {
        return self.priv.ten_head >= ten_renumber;
    }

    /// Arena index of the op numbered `op` (Block.op + k).
    pub inline fn opIndex(self: *const Cpu, op: u64) usize {
        const n = self.priv.nursery;
        return @intCast(if (op < n) op else n + ((op - n) & self.priv.ten_mask));
    }

    /// A record of the tenured ring: one slot before a block's ops.
    const TenRecord = extern struct {
        /// Block index (`no_block`: padding up to the ring's end).
        block: u32,
        /// Slots, this one included.
        size: u32,
        _: u64 = 0,
    };
    const no_block = std.math.maxInt(u32);

    fn tenRecord(self: *Cpu, at: u64) *volatile TenRecord {
        return @ptrCast(&self.opArena(Slot)[self.opIndex(at)]);
    }

    /// Make room for `n` slots at the ring's head: the oldest records go.
    /// Their blocks' ops are discarded (`op_gone`, countdown and table entry
    /// kept, as in `resetNursery`) and their compiled code dropped.
    fn tenMakeRoom(self: *Cpu, n: u64) void {
        std.debug.assert(n <= self.priv.ten_mask + 1);
        while (self.priv.ten_head + n - self.priv.ten_tail > self.priv.ten_mask + 1) {
            const r = self.tenRecord(self.priv.ten_tail);
            if (r.block != no_block) {
                const b = &self.blocks()[r.block];
                if (b.op == self.priv.ten_tail + 1) {
                    self.noteDropped(b);
                    if (stats_on and self.isA64Block(b, r.block)) a64_tier.axTenEvict(self, b);
                    if (jc.enabled) jc.evict(self, b);
                    b.op = op_gone;
                    b.tgen = no_tgen;
                }
            }
            self.priv.ten_tail += r.size;
        }
    }

    /// b is about to be compiled: copy its `slots` arena slots (ops and
    /// whatever the ISA keeps after them) to the tenured ring, unless they
    /// are there already. The nursery copy stays as it is until the next
    /// nursery reset (`run` may still be running it). This may drop the
    /// ring's oldest blocks (`tenMakeRoom`): the caller checks the blocks it
    /// holds for `op_gone`.
    pub fn tenure(self: *Cpu, b: *Block, slots: u32) void {
        if (b.op >= self.priv.nursery) return;
        const need: u64 = slots + 1;
        const size = self.priv.ten_mask + 1;
        // A record does not wrap around the ring's end: pad up to it.
        const at = (self.priv.ten_head - self.priv.nursery) & self.priv.ten_mask;
        if (at + need > size) {
            self.tenMakeRoom(size - at);
            self.tenRecord(self.priv.ten_head).* = .{ .block = no_block, .size = @intCast(size - at) };
            self.priv.ten_head += size - at;
        }
        self.tenMakeRoom(need);
        const head = self.priv.ten_head;
        self.tenRecord(head).* = .{
            .block = @intCast((@intFromPtr(b) - @intFromPtr(self.blocks().ptr)) / @sizeOf(Block)),
            .size = @intCast(need),
        };
        const src: [*]const volatile Slot = @ptrCast(&self.opArena(Slot)[b.op]);
        const dst: [*]volatile Slot = @ptrCast(&self.opArena(Slot)[self.opIndex(head + 1)]);
        for (0..slots) |i| dst[i] = src[i];
        self.priv.ten_head = head + need;
        b.op = @intCast(head + 1);
        self.noteTenured(b);
    }

    // ---- memory interface used by the ISA's instructions ----------------------

    pub inline fn load(self: *Cpu, comptime T: type, va: u64) core.Error!T {
        const e = &self.priv.tlb_r[@intCast((va >> page_shift) & (dtlb_n - 1))];
        if (e.tag == (va +% (@sizeOf(T) - 1)) >> page_shift) return hostLoad(T, va +% e.add);
        return self.loadSlow(T, va);
    }

    /// `load` if the TLB has the address, else null.
    pub inline fn loadHit(self: *Cpu, comptime T: type, va: u64) ?T {
        const e = &self.priv.tlb_r[@intCast((va >> page_shift) & (dtlb_n - 1))];
        return if (e.tag == (va +% (@sizeOf(T) - 1)) >> page_shift) hostLoad(T, va +% e.add) else null;
    }

    /// `store` if the TLB has the address, else false.
    pub inline fn storeHit(self: *Cpu, comptime T: type, va: u64, v: T) bool {
        const e = &self.priv.tlb_w[@intCast((va >> page_shift) & (dtlb_n - 1))];
        if (e.tag != (va +% (@sizeOf(T) - 1)) >> page_shift) return false;
        hostStore(T, va +% e.add, v);
        return true;
    }

    noinline fn loadSlow(self: *Cpu, comptime T: type, va: u64) core.Error!T {
        if ((va & page_mask) + @sizeOf(T) <= page_size) return hostLoad(T, try self.readHost(va));
        const b0 = try self.readHost(va);
        const second = (va | page_mask) +% 1;
        const b1 = try self.readHost(second);
        const n0: usize = @intCast(second -% va); // wraps for an access that crosses 2^64
        var buf: [@sizeOf(T)]u8 = undefined;
        for (0..@sizeOf(T)) |k| buf[k] = if (k < n0) hostLoad(u8, b0 + k) else hostLoad(u8, b1 + (k - n0));
        return std.mem.readInt(T, &buf, .little);
    }

    /// A load in compiled code missed the data TLB (jitcore `tlbCheckSplit`).
    /// Within one page: fill the read TLB as the interpreter's load would and
    /// return the host address of va. If its `size` bytes at va cross a page
    /// end and both pages are readable: copy them to priv.split and return
    /// its address. Compiled code loads from there and runs on. A fault
    /// returns 0: compiled code hands the op back, and the interpreter raises
    /// it. Called through env.table (type 0); `x` is unused.
    pub fn jitLoadSplit(x: u64, cpu: u64, va: u64, size: u64) callconv(.c) u64 {
        _ = x;
        const self: *Cpu = @ptrFromInt(@as(usize, @intCast(cpu)));
        const second = (va | page_mask) +% 1;
        const n0 = second -% va; // wraps for an access that crosses 2^64
        if (n0 >= size) {
            const host = self.readHost(va) catch return 0;
            if (stats_on and jc.enabled) self.priv.stats.jit.hb[jc.Cx.base + jc.Cx.fill] += 1;
            return host;
        }
        const b0 = self.readHost(va) catch return 0;
        const b1 = self.readHost(second) catch return 0;
        const buf: [*]u8 = @ptrCast(&self.priv.split);
        for (0..@intCast(size)) |k| buf[k] = if (k < n0) hostLoad(u8, b0 + k) else hostLoad(u8, b1 + (k - n0));
        if (stats_on and jc.enabled) self.priv.stats.jit.hb[jc.Cx.base + jc.Cx.split] += 1;
        return @intFromPtr(buf);
    }

    /// A64 page windows (mem.zig `fillExit`): fill the data-TLB entry of an
    /// access of `req & 0xff` bytes (0: 256) at va (a store if `req & 0x100`) as the
    /// interpreter's load or store would; nonzero if it did. 0 for a fault,
    /// a store to a page that holds decoded code (its stores stay the
    /// interpreter's, which tracks them) or an access that crosses a page
    /// end; such a straddle of readable pages counts against the windows
    /// (`jc.ivHandBack`) with `req & 0x200`: a vector load is among the
    /// accesses, whose own check would run on through `jitLoadSplit`, or (x86)
    /// no access of a costly group crosses the end itself. Called
    /// through env.table (type 0); `x` is unused.
    pub fn jitWindowFill(x: u64, cpu: u64, va: u64, req: u64) callconv(.c) u64 {
        _ = x;
        const self: *Cpu = @ptrFromInt(@as(usize, @intCast(cpu)));
        if (self.windowFill(va, req)) {
            if (stats_on and jc.enabled) self.priv.stats.jit.hb[jc.Cx.base + jc.Cx.iv_fill] += 1;
            return 1;
        }
        if (stats_on and jc.enabled) self.priv.stats.jit.hb[jc.Cx.base + jc.Cx.iv_fill_fail] += 1;
        return 0;
    }

    fn windowFill(self: *Cpu, va: u64, req: u64) bool {
        if ((va & page_mask) + ((req -% 1) & 0xff) + 1 > page_size) {
            if (jc.enabled and req & 0x200 != 0) {
                _ = self.readHost(va) catch return false;
                _ = self.readHost((va | page_mask) +% 1) catch return false;
                self.priv.jit.iv_flag = 1;
            }
            return false;
        }
        if (req & 0x100 != 0) {
            const vpn = va >> page_shift;
            const e = &self.priv.tlb_w[@intCast(vpn & (dtlb_n - 1))];
            if (e.tag != vpn) {
                if (e.tag != vpn | code_flag) _ = self.translate(va, .write) catch return false;
                if (e.tag != vpn) return false;
            }
        } else _ = self.readHost(va) catch return false;
        return true;
    }

    /// Returns true if the store hit decoded code (the block must end).
    pub inline fn storeChk(self: *Cpu, comptime T: type, va: u64, v: T) core.Error!bool {
        const e = &self.priv.tlb_w[@intCast((va >> page_shift) & (dtlb_n - 1))];
        if (e.tag == (va +% (@sizeOf(T) - 1)) >> page_shift) {
            hostStore(T, va +% e.add, v);
            return false;
        }
        try self.storeSlow(T, va, v);
        return self.priv.smc != 0;
    }

    pub inline fn store(self: *Cpu, comptime T: type, va: u64, v: T) core.Error!void {
        _ = try self.storeChk(T, va, v);
    }

    noinline fn storeSlow(self: *Cpu, comptime T: type, va: u64, v: T) core.Error!void {
        const off = va & page_mask;
        if (off + @sizeOf(T) <= page_size) return hostStore(T, try self.writeHost(va, @sizeOf(T)), v);
        // Translate both pages first so a fault leaves memory untouched.
        const second = (va | page_mask) +% 1;
        const n0 = second -% va; // wraps for an access that crosses 2^64
        const b0 = try self.writeHost(va, n0);
        const b1 = try self.writeHost(second, @sizeOf(T) - n0);
        var buf: [@sizeOf(T)]u8 = undefined;
        std.mem.writeInt(T, &buf, v, .little);
        for (0..@sizeOf(T)) |k| {
            if (k < n0) hostStore(u8, b0 + k, buf[k]) else hostStore(u8, b1 + (k - n0), buf[k]);
        }
    }

    /// The instruction word at `va`, which is 4-byte aligned (the A64
    /// callers check pc first), so it stays in its page.
    pub inline fn fetch(self: *Cpu, va: u64) core.Error!u32 {
        return hostLoad(u32, try self.execHost(va));
    }

    pub inline fn fetchByte(self: *Cpu, va: u64) core.Error!u8 {
        return hostLoad(u8, try self.execHost(va));
    }

    pub inline fn execHostOf(self: *Cpu, va: u64) core.Error!u64 {
        return self.execHost(va);
    }

    /// For an atomic load (a load-exclusive when CPUs share the memory):
    /// read permission, in-page.
    pub inline fn readPtr(self: *Cpu, comptime T: type, va: u64) core.Error!*allowzero align(1) T {
        return @ptrFromInt(@as(usize, @intCast(try self.readHost(va))));
    }

    /// In-page read-modify-write (aligned atomics). W implies R in a valid PTE.
    pub inline fn rmwPtr(self: *Cpu, comptime T: type, va: u64) core.Error!*allowzero align(1) T {
        return @ptrFromInt(@as(usize, @intCast(try self.writeHost(va, @sizeOf(T)))));
    }

    /// Fault now unless the byte at `va` may be accessed as `access`; fills
    /// the TLB and has no other effect (a write probe does not count as a
    /// store into decoded code). Instructions with several accesses (A64
    /// pairs, structures) probe every page before their first store.
    pub fn probe(self: *Cpu, va: u64, access: core.Access) core.Error!void {
        switch (access) {
            .read => _ = try self.readHost(va),
            .write => {
                const vpn = va >> page_shift;
                if (self.priv.tlb_w[@intCast(vpn & (dtlb_n - 1))].tag & ~code_flag != vpn) _ = try self.translate(va, .write);
            },
            .exec => _ = try self.execHost(va),
        }
    }

    // ---- block lookup / decode --------------------------------------------------
    //
    // The cache machinery (block table, generations, revalidation, code-page
    // marks, arena resets) is ISA-neutral; what a block's ops are, how they
    // are decoded and how a block is checked against memory comes from a
    // comptime hook type `D` (A64: src/a64/tier.zig `Blocks`):
    //   D.max_slots: u32                 op-arena slots one block may use
    //   D.LookupError: error set         core.Error plus anything D.check returns
    //   D.check(pc) D.LookupError!void   before the exec fetch of a new block
    //   D.validate(cpu, b) bool          same raw instruction bits as decoded
    //   D.decode(cpu, b, pc, host)       fill b.{pc, host, end_pc, op, n,
    //                                    ninsn, mask} and its arena slots,
    //                                    starting at ops_used (advance it)

    /// The block at `pc`, decoded by `D` if no trusted copy is cached.
    pub inline fn lookupIn(self: *Cpu, comptime D: type, pc: u64) D.LookupError!*Block {
        const set = self.blockSetFor(isX86(D), pc);
        // A generation is unique to one fill, so a block whose tgen equals
        // either entry of pc's exec-TLB set was validated under that live
        // fill of its own page. `lookupSlow` reuses an existing pc way, so pc
        // appears at most once in a set.
        inline for (0..block_ways) |way| {
            const b = &self.blocks().ptr[set + way];
            if (b.pc == pc) {
                const va = if (isX86(D)) keyVa(pc) else pc;
                const x = self.priv.tlb_x[2 * @as(usize, @intCast((va >> page_shift) & (tlb_n - 1))) ..][0..2];
                if (b.tgen == x[0].gen or b.tgen == x[1].gen) return b;
                return self.lookupSlow(D, set, pc);
            }
        }
        return self.lookupSlow(D, set, pc);
    }

    noinline fn lookupSlow(self: *Cpu, comptime D: type, set: usize, pc: u64) D.LookupError!*Block {
        count(self, "lookups_slow", 1);
        try D.check(pc);
        const va = if (isX86(D)) keyVa(pc) else pc;
        const host = try self.execHost(va);
        const gen = self.execGen(va);
        const ways = self.blocks().ptr[set..][0..block_ways];
        for (ways) |*b| {
            if (b.pc == pc and b.host == host and b.op != op_gone and D.validate(self, b)) {
                b.tgen = gen;
                if (self.markCode(isX86(D), host & ~page_mask, b.mask)) self.xsRecheck(D, b);
                count(self, "revalidated", 1);
                return b;
            }
        }
        count(self, "decoded", 1);
        const v = &self.after(u8, self.priv.lay.victim)[set / block_ways];
        // Reuse a way that already holds this pc (stale copy), else the victim.
        const way: usize = for (ways, 0..) |*b, i| {
            if (b.pc == pc) break i;
        } else blk: {
            const w = if (jc.enabled) jc.victim(self, ways, v) else v.*;
            v.* = (v.* & ~@as(u8, block_ways - 1)) | ((v.* + 1) & (block_ways - 1));
            break :blk w;
        };
        const b = &self.blocks().ptr[set + way];
        if (self.priv.ops_used + D.max_slots > self.priv.nursery) self.resetNursery();
        // The same pc and host decoded again (after a reset discarded its
        // ops, or with new contents): it goes on counting towards the
        // compile threshold.
        const heat: u32 = if (jc.enabled and b.pc == pc and b.host == host and b.jx.st < jc.compiled) b.jx.st else jc.never;
        if (!isX86(D) and stats_on) a64_tier.axDecode(self, b, pc, host);
        if (!isX86(D) and stats_on and heat == jc.never) a64_tier.axLost(self, b, false);
        if (jc.enabled) jc.drop(self, b); // its code belongs to the old contents
        D.decode(self, b, pc, host);
        b.tgen = gen;
        b.jx = if (jc.enabled) jc.newBlock(self) else .{};
        if (jc.enabled and heat != jc.never) b.jx.st = heat;
        if (self.markCode(isX86(D), host & ~page_mask, b.mask)) self.xsRecheck(D, b);
        return b;
    }

    /// The op arena as `T` (a 16-byte op type of some ISA).
    pub inline fn opArena(self: *const Cpu, comptime T: type) [*]T {
        comptime std.debug.assert(@sizeOf(T) == @sizeOf(Slot) and @alignOf(T) <= @alignOf(Slot));
        return self.after(T, self.priv.lay.ops);
    }
};

comptime {
    // Layout must match include/kw_emu.h exactly.
    std.debug.assert(@sizeOf(usize) == 8); // pointer field in kw_cpu
    // The default size holds what it always did, and every size the nursery
    // of the default at least.
    const default = Layout.of(cpu_size);
    std.debug.assert(default.ops + nops_default * @sizeOf(Slot) <= cpu_size);
    std.debug.assert(default.nops == nops_default and default.ring == ten_default);
    for (cpu_size >> 20..(cpu_size_max >> 20) + 1) |mib| {
        const l = Layout.of(mib << 20);
        std.debug.assert(l.ops + @as(usize, l.nops) * @sizeOf(Slot) <= mib << 20);
        std.debug.assert(l.nops - l.ring >= nops_default - ten_default);
        std.debug.assert(l.npool <= jc.npool_max);
    }
    // Compiled code names a block by its offset from the cpu in 24 bits (jitcore.zig `enter`).
    std.debug.assert(Layout.of(cpu_size_max).pool <= 1 << 24);
    // DLog: 15-bit indices; WRmap: 1 + slot in a u16.
    std.debug.assert(dtlb_bits >= 10 and dtlb_bits <= 14);
    std.debug.assert(dlog_len < 1 << 16);
    std.debug.assert(tlb_bits <= 16); // XLog: set indexes in a u16
    // harness.zig reads this layout
    std.debug.assert(@sizeOf(Stats) == (11 + 192 + (if (stats_on) 2 + 192 + 40 + 64 + 3 * gen_words_n else 0)) * 8);
    if (stats_on) std.debug.assert(jc.Jx.end <= 64);
    std.debug.assert(cpu_size == c.KW_CPU_SIZE and cpu_size_max == c.KW_CPU_SIZE_MAX);
    std.debug.assert(abi_version == c.KW_ABI_VERSION);
    std.debug.assert(@alignOf(Cpu) == 8);
    std.debug.assert(@sizeOf(Slot) == 16);
    for (.{ "phys_base", "pgd", "irq_pending", "budget", "icount", "ev", "jit_busy", "flush_all", "cache_size", "cache_hold", "cache_ask" }) |f|
        std.debug.assert(@offsetOf(Cpu, f) == @offsetOf(c.struct_kw_cpu, f));
    std.debug.assert(@offsetOf(Cpu, "priv") >= @sizeOf(c.struct_kw_cpu));
    std.debug.assert(@sizeOf(Event) == @sizeOf(c.struct_kw_event));
    for (.{ "kind", "access", "addr", "insn" }) |f|
        std.debug.assert(@offsetOf(Event, f) == @offsetOf(c.struct_kw_event, f));
    // struct kw_regs and the KW_ISA_* bits are checked in src/a64/run.zig.
    for (.{ "budget", "syscall", "fault", "illegal", "breakpoint", "misaligned", "interrupt" }, .{
        c.KW_EV_BUDGET, c.KW_EV_SYSCALL, c.KW_EV_FAULT, c.KW_EV_ILLEGAL, c.KW_EV_BREAKPOINT, c.KW_EV_MISALIGNED, c.KW_EV_INTERRUPT,
    }) |name, v| std.debug.assert(@intFromEnum(@field(core.Kind, name)) == v);
    std.debug.assert(@intFromEnum(core.Access.read) == c.KW_ACCESS_READ);
    std.debug.assert(@intFromEnum(core.Access.write) == c.KW_ACCESS_WRITE);
    std.debug.assert(@intFromEnum(core.Access.exec) == c.KW_ACCESS_EXEC);
}

// ---- C ABI -----------------------------------------------------------------------

/// kw_cpu_init: `size` is whole MiB from `cpu_size` to `cpu_size_max`. The
/// caches start with the layout of `cpu_size`, and only its bytes and
/// `dropped` are written before they grow, so a host commits no memory for
/// the rest until then. A `size` whose ring is no larger than `cpu_size`'s
/// is used in full at once: what `Grow` measures is what the ring cannot hold.
pub fn cpuInit(cpu: *Cpu, size: usize) void {
    std.debug.assert(size >= cpu_size and size <= cpu_size_max and size % (1 << 20) == 0);
    const first = if (Layout.of(size).ring > Layout.of(cpu_size).ring) cpu_size else size;
    const words: [*]volatile u64 = @ptrCast(cpu);
    for (0..first / 8) |i| words[i] = 0;
    cpu.priv.hart = .{}; // no exclusive monitor open
    cpu.priv.gen = 1;
    cpu.priv.grow.max = size;
    cpu.setLayout(first);
    cpu.priv.dlog.n = dlog_len + 1; // every entry may hold anything
    cpu.priv.xlog.n = xlog_len + 1;
    if (x64_multi_cpu) {
        cpu.priv.xs.tag = @atomicRmw(u32, &xs_next_tag, .Add, 1, .seq_cst);
        cpu.priv.xs.synced = @atomicLoad(u64, &x64_mark_epoch.v, .seq_cst);
    }
    cpu.flushAll();
    cpu.resetCache();
    if (jc.enabled) jc.init(cpu);
}

pub fn setPgd(cpu: *Cpu, pgd: u64) void {
    cpu.pgd = pgd;
    cpu.flushAll();
    cpu.priv.hart.resv = core.no_resv;
}

pub fn clearReservation(cpu: *Cpu) void {
    cpu.priv.hart.resv = core.no_resv;
}

/// kw_host_reset: the memory now belongs to a new module instance, whose
/// table holds the stubs again. Forget compiled code without freeing it,
/// ask the new host for its JIT, then drop every decoded block.
pub fn hostReset(cpu: *Cpu) void {
    if (jc.enabled) jc.forgetHost(cpu);
    cpu.resetCache();
}

/// -Dkwemu-stats with the JIT only (not part of the ABI): the struct kw_cpu
/// whose emit buffer is `buf` (the pointer kw_host_jit_compile receives),
/// so a host can find the cpu to pass to kw_debug_stats. Exported by
/// src/a64/run.zig.
pub fn kw_debug_cpu_of_jit_buf(buf: usize) callconv(.c) usize {
    return buf - (@offsetOf(Cpu, "priv") + @offsetOf(Priv, "jit") + @offsetOf(jc.State, "buf"));
}

// Named for the filter of the wasm64+jit unit tests (build.zig), where the pool has entries.
test "a64 jit: Layout.of scales the caches with struct kw_cpu's size" {
    const t = std.testing;
    // MiB, ring ops, block-table sets.
    for ([_][3]u32{ .{ 9, 128, 8192 }, .{ 11, 128, 8192 }, .{ 12, 256, 8192 }, .{ 16, 256, 16384 }, .{ 23, 256, 16384 }, .{ 24, 512, 16384 } }) |row| {
        const l = Layout.of(@as(usize, row[0]) << 20);
        try t.expectEqual(row[1] * 1024, l.ring);
        try t.expectEqual(row[2], l.set_mask + 1);
        if (jc.enabled) try t.expectEqual(l.ring / 128, l.npool);
    }
}

// Named for the filter of the wasm64+jit unit tests (build.zig), which import it.
test "a64 jit: kw_debug_cpu_of_jit_buf finds the cpu of its emit buffer" {
    if (!jc.enabled) return error.SkipZigTest;
    const cpu = try std.testing.allocator.create(Cpu);
    defer std.testing.allocator.destroy(cpu);
    try std.testing.expectEqual(@intFromPtr(cpu), kw_debug_cpu_of_jit_buf(@intFromPtr(&cpu.priv.jit.buf)));
}
