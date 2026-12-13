// The counters of a kernel built with -Dkwemu-stats (JitStats.Kwemu): the layout of
// struct Stats in src/emu/kwemu.zig, as upstream's js/cli.ts printKwemuStats reads it.
namespace Computerwelt.Unkernel;

/// <summary>Named words of kwemu's counters (<see cref="JitStats.Kwemu"/>).</summary>
public static class KwemuCounters
{
    /// <summary>Handler kinds the op histogram has room for (kwemu's max_ops).</summary>
    internal const int MaxOps = 192;
    /// <summary>The words kw_debug_stats writes: 11 counters, the op histogram, then the JIT's (insns, handbacks, hand-backs per handler, Ax reasons, Jx exits, generic words).</summary>
    public const int Words = 11 + MaxOps + 2 + MaxOps + 40 + 64 + 3 * 256;

    internal const int LookupsSlow = 0, Revalidated = 1, Decoded = 2, Resets = 3, Blocks = 4, BlockInsns = 5,
        SingleSteps = 6, WalksR = 7, WalksW = 8, WalksX = 9, Generic = 10;
    /// <summary>The first word of the per-handler histogram of interpreted ops.</summary>
    internal const int OpHistogram = 11;
    /// <summary>Instructions retired by compiled code, and its hand-backs.</summary>
    internal const int CompiledInsns = 11 + MaxOps, Handbacks = 12 + MaxOps;
    /// <summary>
    /// The first of A64's reasons ops ran outside compiled code (tier.zig Ax): never, countdown,
    /// tail_static, tail_dyn, hb_static, hb_dyn, lost_drop, lost_reset, blocks_lost_drop,
    /// blocks_lost_reset, then the core's compiles, skips, fails, shortened, evictions, frees.
    /// </summary>
    internal const int Reasons = 11 + 2 * MaxOps + 2;
    /// <summary>The first exit counter (jitcore.zig Jx): entries 0, handbacks 1, side 2, direct 3, jalr 4.</summary>
    internal const int Exits = 11 + 2 * MaxOps + 2 + 40;
    /// <summary>
    /// The first block-cache counter (kwemu.zig Gx, in the unused tail of the per-handler
    /// hand-backs): cs_calls 0, cs_hits 1, retire_all 11, ic_inval 12, mark_drops 36, then the
    /// saved exec TLBs (build/kernel-patches/kwemu-xtlb-kept-across-switches.patch): saves 37,
    /// restores 38, stale 39, misses 40.
    /// </summary>
    internal const int Gx = 11 + MaxOps + 2 + 100;

    /// <summary>The named counters of <paramref name="now"/> less those of <paramref name="before"/> (null: from zero).</summary>
    public static Dictionary<string, ulong> Delta(ulong[] now, ulong[]? before)
    {
        ulong D(int i) => now[i] - (before?[i] ?? 0);
        return new Dictionary<string, ulong>
        {
            ["interpreted_insns"] = D(BlockInsns),
            ["compiled_insns"] = D(CompiledInsns),
            ["blocks"] = D(Blocks),
            ["decoded"] = D(Decoded),
            ["revalidated"] = D(Revalidated),
            ["lookups_slow"] = D(LookupsSlow),
            ["nursery_resets"] = D(Resets),
            ["single_steps"] = D(SingleSteps),
            ["walks_x"] = D(WalksX),
            ["generic_ops"] = D(Generic),
            ["compiled_entries"] = D(Exits),
            ["handbacks"] = D(Handbacks),
            ["ops_never_compiled"] = D(Reasons + 0),
            ["ops_counting_down"] = D(Reasons + 1),
            ["ops_after_handback"] = D(Reasons + 2) + D(Reasons + 3),
            ["ops_lost_to_drop"] = D(Reasons + 6),
            ["ops_lost_to_reset"] = D(Reasons + 7),
            ["blocks_lost_to_drop"] = D(Reasons + 8),
            ["blocks_lost_to_reset"] = D(Reasons + 9),
            ["compiles"] = D(Reasons + 10),
            ["compile_skips"] = D(Reasons + 11),
            ["compile_fails"] = D(Reasons + 12),
            ["evictions"] = D(Reasons + 14),
            ["frees"] = D(Reasons + 15),
            ["code_stores"] = D(Gx + 0),
            ["code_store_hits"] = D(Gx + 1),
            ["retire_all"] = D(Gx + 11),
            ["ic_ivau"] = D(Gx + 12),
            ["mark_drops"] = D(Gx + 36),
            ["xtlb_saves"] = D(Gx + 37),
            ["xtlb_restores"] = D(Gx + 38),
            ["xtlb_stale"] = D(Gx + 39),
            ["xtlb_misses"] = D(Gx + 40),
            ["lookup_way0"] = D(Gx + 41),
            ["lookup_way1"] = D(Gx + 42),
            ["lookup_way0_stale"] = D(Gx + 43),
        };
    }
}
