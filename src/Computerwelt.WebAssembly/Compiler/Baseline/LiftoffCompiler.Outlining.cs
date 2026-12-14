// Outlining of big functions into several methods. V8 has no counterpart:
// Liftoff and TurboFan compile a function of any size into one piece of
// machine code. RyuJIT does not: it compiles a method whose IL passes any of
// its fixed size limits (60,000 bytes of IL, 20,000 IL instructions, 2,000
// basic blocks, 2,000 locals or 8,000 local references; compSetOptimizationLevel
// in src/coreclr/jit/compiler.cpp, not configurable in release runtimes) with
// MinOpts: no register allocation, no inlining, no loop optimization. A big
// function is often the hottest one (an interpreter's dispatch loop), and
// MinOpts code runs it several times slower than optimized code.
//
// So a function over the budget is split before it is emitted. A region is
//   - a block, loop or if with no parameters and no results, or
//   - the tail of a block: the instructions after one of its inner blocks up
//     to its end (or its else), entered with the block's stack empty: the
//     arms of a br_table dispatch over nested blocks are tails;
// and regions are chosen top-down, biggest first among those that fit the
// budget, until what stays in a method fits it. The method calls a region's
// method where the region was:
//
//   int region(WasmCode code, CompiledFrames frames, int sp,
//              <locals the region only reads>, ref <locals it writes>,
//              [ref <the function's result>], [int if-condition])
//
// The region is part of its function's frame (it reads the frame's sp and
// records positions in it as the function does). The locals it writes are
// copied in and out through IL locals of the caller set aside for that, so
// the caller's own locals stay enregistrable. A branch out of the region (and
// a return) ends the region's method with the index of its target in the
// region's exits; the caller then takes the branch itself. Regions whose
// exits carry values, and regions with exception handling or tail calls, are
// not outlined.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Wacs.Core.Runtime;

using Label = System.Reflection.Emit.Label;

namespace Computerwelt.WebAssembly.Compiler.Baseline;

internal sealed partial class LiftoffCompiler
{
    /// <summary>
    /// The most wasm instructions a method is given before regions are
    /// outlined. About 8 bytes of IL per instruction, and one local reference
    /// for every two to three: well under RyuJIT's MinOpts limits.
    /// </summary>
    internal static int OutlineBudget = ReadBudget();

    static int ReadBudget() =>
        int.TryParse(Environment.GetEnvironmentVariable("COMPUTERWELT_WASM_OUTLINE_BUDGET"), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out int budget) ? budget : 10000;

    /// <summary>This compile's budget (smaller than <see cref="OutlineBudget"/> after a method came out over RyuJIT's limits).</summary>
    readonly int _budget;
    /// <summary>Whether a method over RyuJIT's limits fails the compile (all but the last attempt).</summary>
    readonly bool _enforceLimits;
    int _parameterCount;

    /// <summary>Throws <see cref="OverLimits"/> if this method is over RyuJIT's MinOpts limits.</summary>
    void CheckLimits()
    {
        if (!_enforceLimits) return;
        ILStats stats = _il switch
        {
            CountingILGenerator c => c.Stats,
            WasmILGenerator w => w.Stats,
            PersistedILGenerator p => p.Stats,
            _ => throw new InvalidOperationException("an IL generator that does not count"),
        };
        double load = stats.Load(_il.ILOffset, _parameterCount);
        if (load > 1) throw new OverLimits(load, $"{_method.Name}: {_il.ILOffset} bytes of IL, {stats}");
    }

    /// <summary>Drops the methods of a compile that is done again.</summary>
    void Abandon()
    {
        if (_method is MethodBuilder builder) _data.SharedCode.Space.Abandon(builder);
    }

    /// <summary>The smallest region worth a method of its own.</summary>
    const int kMinOutlinedRegion = 40;

    /// <summary>
    /// The most exits a region may have. A block with many is the dispatch of
    /// a br_table over nested blocks, entered at every turn of its loop: its
    /// arms (tails) are outlined instead.
    /// </summary>
    const int kMaxRegionExits = 8;

    static readonly bool s_traceRegions = Environment.GetEnvironmentVariable("COMPUTERWELT_TRACE_WASM_OUTLINE") == "1";

    enum RegionKind : byte { Block, If, Tail }

    /// <summary>A region of the function compiled into a method of its own.</summary>
    sealed class OutlinedRegion
    {
        public RegionKind Kind;
        /// <summary>The region's first and last instruction.</summary>
        public int Start, End;
        /// <summary>
        /// The control stack height the region starts at (a block's index on
        /// the control stack; for a tail, its block's index plus one).
        /// </summary>
        public int Depth;
        /// <summary>The control stack indices of the region's branch targets outside it (0: the function, a return).</summary>
        public int[] Exits = [];
        /// <summary>Locals the region reads and does not write (passed by value).</summary>
        public int[] InLocals = [];
        /// <summary>Locals the region writes (passed by reference).</summary>
        public int[] RefLocals = [];
        /// <summary>Locals the region writes that are dead on entry to it and after it (locals of the region's method).</summary>
        public int[] PrivateLocals = [];
        /// <summary>Of <see cref="RefLocals"/>, those dead on entry: their value is not copied in.</summary>
        public int[] RefNotIn = [];
        /// <summary>The calls in the region, and in the function before it (feedback slots).</summary>
        public int Calls, CallsBefore;
        /// <summary>The region may grow a memory (a call, memory.grow or a loop's interrupt check).</summary>
        public bool MayGrowMemory;
        public bool AccessesMemory;

        public int Size => End - Start + 1;
    }

    /// <summary>A block of the function (PlanRegions).</summary>
    sealed class BlockInfo
    {
        public int Start, End, Else = -1;
        public byte Opcode;
        public int Params, Results;
        /// <summary>The block's index on the control stack.</summary>
        public int Index;
        public List<BlockInfo> Children = [];
    }

    /// <summary>A region PlanRegions may choose.</summary>
    sealed class RegionCandidate
    {
        public RegionKind Kind;
        public int Start, End, Depth;
        public int Size => End - Start + 1;
    }

    /// <summary>The function's outlined regions by first instruction, biggest first (shared by its regions' compilers).</summary>
    Dictionary<int, List<OutlinedRegion>>? _regions;
    /// <summary>The region this compiler compiles (null: the function).</summary>
    OutlinedRegion? _region;
    /// <summary>The function's call sites by instruction: their constant (regions load their own).</summary>
    Dictionary<int, int> _siteConstants = [];
    /// <summary>The caller's copies of the locals a region writes.</summary>
    LocalBuilder?[]? _xfer;
    readonly LocalBuilder?[] _regionResult = new LocalBuilder?[6];
    LocalBuilder? _regionExit;

    IEnumerable<OutlinedRegion> AllRegions()
    {
        foreach (List<OutlinedRegion> list in _regions!.Values)
        {
            foreach (OutlinedRegion r in list) yield return r;
        }
    }

    /// <summary>Whether instruction <paramref name="inst"/> is inside an outlined region.</summary>
    bool IsOutlined(int inst)
    {
        foreach (OutlinedRegion r in AllRegions())
        {
            if (inst >= r.Start && inst <= r.End) return true;
        }
        return false;
    }

    /// <summary>Whether instruction <paramref name="inst"/> of this region is inside a region outlined from it.</summary>
    bool IsOutlinedFromRegion(int inst)
    {
        OutlinedRegion self = _region!;
        foreach (OutlinedRegion r in AllRegions())
        {
            if (r != self && r.Start >= self.Start && r.End <= self.End && inst >= r.Start && inst <= r.End) return true;
        }
        return false;
    }

    /// <summary>The region to call at instruction <paramref name="inst"/> (null: decode the instruction).</summary>
    OutlinedRegion? OutlinedRegionAt(int inst)
    {
        if (!_regions!.TryGetValue(inst, out List<OutlinedRegion>? list)) return null;
        foreach (OutlinedRegion r in list)
        {
            if (r == _region || (_region is not null && r.End > _region.End)) continue;
            if (_control.Count != r.Depth) continue;
            // A tail starts with its block's stack empty (else it is decoded here).
            if (r.Kind == RegionKind.Tail && _reachable && _asm.Height != ControlAt(0).Base) continue;
            return r;
        }
        return null;
    }

    static void Or(Span<ulong> into, ReadOnlySpan<ulong> set)
    {
        for (int w = 0; w < into.Length; w++) into[w] |= set[w];
    }

    /// <summary>
    /// The locals live before each instruction (and before instruction n,
    /// none): words of (localCount + 63) / 64 per instruction. A backward
    /// pass over the block structure, repeated until the loops' labels
    /// settle. Null for a function this does not take (exception handling,
    /// branches on references), whose regions copy every local they use.
    /// </summary>
    ulong[]? LocalLiveness(int n, int localCount, List<BlockInfo> blocks, int[][] targets, int[] local, byte[] flags,
        byte kRead, byte kWrite, byte kDisallowed)
    {
        const int kMaxPasses = 32;
        int words = (localCount + 63) >> 6;
        if ((long)(n + 1) * words > 1 << 24) return null;
        for (int i = 0; i < n; i++)
        {
            byte op = _bytes[(int)_offsets[i]];
            if ((flags[i] & kDisallowed) != 0 && op is not (0x12 or 0x13 or 0x15)) return null;
        }
        var blockAt = new BlockInfo?[n];
        foreach (BlockInfo b in blocks)
        {
            blockAt[b.Start] = b;
            if (b.End >= 0 && b.End < n) blockAt[b.End] = b;
        }
        var live = new ulong[(n + 1) * words];
        // Per block: its label's live set (a loop: at its start; else after its end), and for an if what is live after it and at its else arm.
        var label = new ulong[blocks.Count + 1][];
        var after = new ulong[blocks.Count + 1][];
        var elseArm = new ulong[blocks.Count + 1][];
        var id = new Dictionary<BlockInfo, int>(blocks.Count);
        for (int k = 0; k < blocks.Count; k++)
        {
            id[blocks[k]] = k + 1;
            label[k + 1] = new ulong[words];
            after[k + 1] = new ulong[words];
            elseArm[k + 1] = new ulong[words];
        }
        label[0] = new ulong[words];
        var cur = new ulong[words];
        var stack = new List<int>();
        for (int pass = 0; pass < kMaxPasses; pass++)
        {
            bool changed = false;
            Array.Clear(cur);
            stack.Clear();
            stack.Add(0);
            // The function's own end (instruction n - 1) ends the root: nothing is live after it.
            live.AsSpan((n - 1) * words, words).Clear();
            for (int i = n - 2; i >= 0; i--)
            {
                byte op = _bytes[(int)_offsets[i]];
                switch (op)
                {
                    case 0x0b:
                    {
                        int b = id[blockAt[i]!];
                        if (blockAt[i]!.Opcode != 0x03) cur.CopyTo(label[b], 0);
                        cur.CopyTo(after[b], 0);
                        stack.Add(b);
                        break;
                    }
                    case 0x05:
                    {
                        int b = stack[^1];
                        cur.CopyTo(elseArm[b], 0);
                        after[b].CopyTo(cur, 0);
                        break;
                    }
                    case 0x02:
                        stack.RemoveAt(stack.Count - 1);
                        break;
                    case 0x03:
                    {
                        int b = stack[^1];
                        stack.RemoveAt(stack.Count - 1);
                        ulong[] l = label[b];
                        for (int w = 0; w < words; w++)
                        {
                            ulong merged = l[w] | cur[w];
                            if (merged != l[w])
                            {
                                l[w] = merged;
                                changed = true;
                            }
                        }
                        break;
                    }
                    case 0x04:
                    {
                        int b = stack[^1];
                        stack.RemoveAt(stack.Count - 1);
                        Or(cur, blockAt[i]!.Else >= 0 ? elseArm[b] : after[b]);
                        break;
                    }
                    case 0x0c:
                        label[stack[targets[i][0]]].CopyTo(cur, 0);
                        break;
                    case 0x0d:
                        Or(cur, label[stack[targets[i][0]]]);
                        break;
                    case 0x0e:
                        Array.Clear(cur);
                        foreach (int t in targets[i]) Or(cur, label[stack[t]]);
                        break;
                    case 0x00 or 0x08 or 0x0f or 0x12 or 0x13 or 0x15:
                        Array.Clear(cur);
                        break;
                    default:
                        if ((flags[i] & kWrite) != 0) cur[local[i] >> 6] &= ~(1UL << local[i]);
                        if ((flags[i] & kRead) != 0) cur[local[i] >> 6] |= 1UL << local[i];
                        break;
                }
                cur.CopyTo(live, i * words);
            }
            if (!changed) return live;
        }
        return null;
    }

    static int ArityOf(BlockInfo b) => b.Opcode == 0x03 ? b.Params : b.Results;

    /// <summary>
    /// Chooses the regions to outline (null: the function fits in one method).
    /// </summary>
    Dictionary<int, List<OutlinedRegion>>? PlanRegions()
    {
        int n = _offsets.Length;
        if (_inline is not null || n <= _budget) return null;
        int localCount = _localKinds.Length;
        int functionResults = _function.Type.ResultType.Types.Length;
        int savedPos = _pos;

        // The block structure, and what each instruction does that matters here.
        var root = new BlockInfo { Start = -1, End = n - 1, Results = functionResults, Index = 0 };
        var blocks = new List<BlockInfo>();
        var stack = new List<BlockInfo> { root };
        var depth = new int[n];
        var targets = new int[n][];
        var flags = new byte[n];
        const byte kCall = 1, kGrow = 2, kMemory = 4, kDisallowed = 8, kRead = 16, kWrite = 32;
        var local = new int[n];
        for (int i = 0; i < n; i++)
        {
            int pos = (int)_offsets[i];
            byte op = _bytes[pos];
            depth[i] = stack.Count;
            switch (op)
            {
                case 0x02:
                case 0x03:
                case 0x04:
                {
                    _pos = pos + 1;
                    var (p, r) = ReadBlockType();
                    var b = new BlockInfo { Start = i, Opcode = op, Params = p.Length, Results = r.Length, Index = stack.Count };
                    stack[^1].Children.Add(b);
                    blocks.Add(b);
                    stack.Add(b);
                    if (op == 0x03) flags[i] |= kGrow;
                    break;
                }
                case 0x05:
                    stack[^1].Else = i;
                    break;
                case 0x0b:
                    if (stack.Count > 1)
                    {
                        stack[^1].End = i;
                        stack.RemoveAt(stack.Count - 1);
                    }
                    break;
                case 0x0c:
                case 0x0d:
                {
                    int p = pos + 1;
                    targets[i] = [stack.Count - 1 - (int)ReadLeb(ref p)];
                    break;
                }
                case 0x0e:
                {
                    int p = pos + 1;
                    uint count = ReadLeb(ref p);
                    var t = new int[count + 1];
                    for (uint k = 0; k <= count; k++) t[k] = stack.Count - 1 - (int)ReadLeb(ref p);
                    targets[i] = t;
                    break;
                }
                case 0x0f:
                    targets[i] = [0];
                    break;
                case >= 0x10 and <= 0x15:
                    flags[i] |= kCall | kGrow;
                    // Tail calls replace the frame the region is part of.
                    if (op is 0x12 or 0x13 or 0x15) flags[i] |= kDisallowed;
                    break;
                case 0x20:
                case 0x21:
                case 0x22:
                {
                    int p = pos + 1;
                    local[i] = (int)ReadLeb(ref p);
                    flags[i] |= op == 0x20 ? kRead : kWrite;
                    break;
                }
                case >= 0x28 and <= 0x3f:
                    flags[i] |= kMemory;
                    break;
                case 0x40:
                    flags[i] |= kMemory | kGrow;
                    break;
                // Exception handling (its regions and their depths) and the
                // branches that carry references stay in the function's method.
                case 0x06 or 0x07 or 0x09 or 0x18 or 0x19 or 0x1f or 0xd5 or 0xd6 or WasmOpcodes.kGCPrefix:
                    flags[i] |= kDisallowed;
                    break;
            }
        }
        _pos = savedPos;
        var callsBefore = new int[n + 1];
        for (int i = 0; i < n; i++) callsBefore[i + 1] = callsBefore[i] + ((flags[i] & kCall) != 0 ? 1 : 0);

        // The exits of a range entered at control stack height d: its branch targets below d.
        List<int>? Exits(int start, int end, int d)
        {
            var exits = new List<int>();
            for (int i = start; i <= end; i++)
            {
                if ((flags[i] & kDisallowed) != 0) return null;
                if (targets[i] is not { } t) continue;
                foreach (int target in t)
                {
                    if (target >= d || exits.Contains(target)) continue;
                    BlockInfo b = target == 0 ? root : FindBlock(target, start);
                    if (target == 0 ? functionResults > 1 : ArityOf(b) != 0) return null;
                    exits.Add(target);
                    if (exits.Count > kMaxRegionExits) return null;
                }
            }
            exits.Sort();
            return exits;
        }

        // The enclosing block of instruction `at` at control stack index `index`.
        BlockInfo FindBlock(int index, int at)
        {
            BlockInfo b = root;
            while (b.Index < index)
            {
                BlockInfo? next = null;
                foreach (BlockInfo c in b.Children)
                {
                    if (c.Start <= at && at <= c.End)
                    {
                        next = c;
                        break;
                    }
                }
                b = next!;
            }
            return b;
        }

        // The candidates: blocks, and the tails of blocks.
        var candidates = new List<RegionCandidate>();
        foreach (BlockInfo b in blocks)
        {
            if (b.Params == 0 && b.Results == 0 && b.End - b.Start + 1 >= kMinOutlinedRegion)
            {
                candidates.Add(new RegionCandidate { Kind = b.Opcode == 0x04 ? RegionKind.If : RegionKind.Block, Start = b.Start, End = b.End, Depth = b.Index });
            }
        }
        foreach (BlockInfo b in (IEnumerable<BlockInfo>)[root, .. blocks])
        {
            if (b.Results != 0 || (b.Opcode == 0x03 && b.Params != 0)) continue;
            foreach (BlockInfo c in b.Children)
            {
                int end = b.Else > c.End ? b.Else - 1 : b.End - 1;
                if (end - c.End >= kMinOutlinedRegion)
                {
                    candidates.Add(new RegionCandidate { Kind = RegionKind.Tail, Start = c.End + 1, End = end, Depth = b.Index + 1 });
                }
            }
        }
        candidates.Sort((a, b) => b.Size.CompareTo(a.Size));

        var chosen = new List<RegionCandidate>();
        var exitsOf = new Dictionary<RegionCandidate, List<int>>();
        bool Valid(RegionCandidate c)
        {
            if (exitsOf.ContainsKey(c)) return true;
            List<int>? exits = Exits(c.Start, c.End, c.Depth);
            if (exits is null) return false;
            exitsOf[c] = exits;
            return true;
        }

        // Splits [start, end] (a method's instructions) until what stays in it fits the budget.
        void Split(int start, int end, RegionCandidate? self)
        {
            var mine = new List<RegionCandidate>();
            int Remaining()
            {
                int size = end - start + 1;
                foreach (RegionCandidate m in mine) size -= m.Size - 1;
                return size;
            }
            bool Inside(RegionCandidate c) => c.Start >= start && c.End <= end && c != self && !(self is not null && c.Start == self.Start && c.End == self.End);
            bool Free(RegionCandidate c)
            {
                if (c.Size > _budget || !Inside(c)) return false;
                foreach (RegionCandidate m in mine)
                {
                    if (c.Start <= m.End && m.Start <= c.End) return false;
                }
                return Valid(c);
            }
            // The biggest regions that fit, first; but where the biggest is
            // most of the method (a loop's whole body, say, which would then
            // copy its locals in and out on every iteration), the smallest
            // that takes the method under the budget (a tenth of the budget
            // at least, so that the call costs little against its work).
            while (Remaining() > _budget)
            {
                int remaining = Remaining();
                RegionCandidate? pick = null;
                foreach (RegionCandidate c in candidates)
                {
                    if (Free(c))
                    {
                        pick = c;
                        break;
                    }
                }
                if (pick is null) break;
                if (pick.Size > remaining * 3 / 4)
                {
                    int needed = Math.Max(remaining - _budget, _budget / 10);
                    // Candidates are sorted biggest first: the last free one at least `needed` is the smallest.
                    foreach (RegionCandidate c in candidates)
                    {
                        if (c.Size < needed) break;
                        if (c.Size < pick.Size && Free(c)) pick = c;
                    }
                }
                mine.Add(pick);
            }
            // Then regions that need splitting themselves, smallest first (the
            // biggest would be most of this method, moved to another).
            var big = new List<RegionCandidate>();
            for (int ci = candidates.Count - 1; ci >= 0; ci--)
            {
                RegionCandidate c = candidates[ci];
                if (Remaining() <= _budget) break;
                if (c.Size <= _budget || !Inside(c)) continue;
                bool overlaps = false;
                foreach (RegionCandidate m in big)
                {
                    if (c.Start <= m.End && m.Start <= c.End) { overlaps = true; break; }
                }
                if (overlaps || !Valid(c)) continue;
                // It takes the regions already chosen inside it.
                mine.RemoveAll(m => m.Start >= c.Start && m.End <= c.End);
                bool crosses = false;
                foreach (RegionCandidate m in mine)
                {
                    if (c.Start <= m.End && m.Start <= c.End) { crosses = true; break; }
                }
                if (crosses) continue;
                mine.Add(c);
                big.Add(c);
            }
            chosen.AddRange(mine);
            foreach (RegionCandidate c in big) Split(c.Start, c.End, c);
        }
        Split(0, n - 1, null);
        if (chosen.Count == 0) return null;

        // Which locals are live where: what a region needs copied in, and
        // what it has to copy out (null: every local the region uses).
        ulong[]? live = LocalLiveness(n, localCount, blocks, targets, local, flags, kRead, kWrite, kDisallowed);
        int words = (localCount + 63) >> 6;
        bool Live(ReadOnlySpan<ulong> set, int l) => (set[l >> 6] & (1UL << l)) != 0;

        var regions = new Dictionary<int, List<OutlinedRegion>>();
        foreach (RegionCandidate c in chosen)
        {
            var read = new bool[localCount];
            var written = new bool[localCount];
            bool grow = false, memory = false;
            for (int i = c.Start; i <= c.End; i++)
            {
                byte f = flags[i];
                if ((f & kRead) != 0) read[local[i]] = true;
                if ((f & kWrite) != 0) written[local[i]] = true;
                grow |= (f & kGrow) != 0;
                memory |= (f & kMemory) != 0;
            }
            // Live at the region's entry, and where its exits continue.
            ReadOnlySpan<ulong> liveIn = default;
            var liveOut = new ulong[words];
            if (live is not null)
            {
                liveIn = live.AsSpan(c.Start * words, words);
                Or(liveOut, live.AsSpan((c.End + 1) * words, words));
                foreach (int t in exitsOf[c])
                {
                    if (t == 0) continue;
                    BlockInfo b = FindBlock(t, c.Start);
                    // A branch to a loop continues at its start; to a block, after its end.
                    Or(liveOut, live.AsSpan((b.Opcode == 0x03 ? b.Start + 1 : b.End + 1) * words, words));
                }
            }
            var inLocals = new List<int>();
            var refLocals = new List<int>();
            var privateLocals = new List<int>();
            var notIn = new List<int>();
            for (int l = 0; l < localCount; l++)
            {
                if (!written[l])
                {
                    if (read[l]) inLocals.Add(l);
                    continue;
                }
                bool needIn = live is null || Live(liveIn, l);
                bool needOut = live is null || Live(liveOut, l);
                if (needOut)
                {
                    refLocals.Add(l);
                    if (!needIn) notIn.Add(l);
                }
                else if (needIn)
                {
                    // Written, but no value it writes is read after it: in by value.
                    inLocals.Add(l);
                }
                else
                {
                    privateLocals.Add(l);
                }
            }
            var r = new OutlinedRegion
            {
                Kind = c.Kind,
                Start = c.Start,
                End = c.End,
                Depth = c.Depth,
                Exits = [.. exitsOf[c]],
                InLocals = [.. inLocals],
                RefLocals = [.. refLocals],
                PrivateLocals = [.. privateLocals],
                RefNotIn = [.. notIn],
                Calls = callsBefore[c.End + 1] - callsBefore[c.Start],
                CallsBefore = callsBefore[c.Start],
                MayGrowMemory = grow,
                AccessesMemory = memory,
            };
            if (!regions.TryGetValue(r.Start, out List<OutlinedRegion>? list)) regions[r.Start] = list = [];
            list.Add(r);
            list.Sort((a, b) => b.End.CompareTo(a.End));
            if (s_traceRegions)
            {
                Console.Error.WriteLine($"[wasm-outline] function #{_code.FunctionIndex} {r.Kind} {r.Start}..{r.End} depth {r.Depth} exits [{string.Join(",", r.Exits)}] in {r.InLocals.Length} ref {r.RefLocals.Length} (not in {r.RefNotIn.Length}) own {r.PrivateLocals.Length} calls {r.Calls}");
            }
        }
        return regions;
    }

    /// <summary>A compiler for <paramref name="region"/> of <paramref name="caller"/>'s function.</summary>
    LiftoffCompiler(LiftoffCompiler caller, OutlinedRegion region)
    {
        _code = caller._code;
        _rootCode = caller._rootCode;
        _tierUp = caller._tierUp;
        _dynamicMethods = caller._dynamicMethods;
        _constants = caller._constants;
        _data = caller._data;
        _function = caller._function;
        _module = caller._module;
        _bytes = caller._bytes;
        _offsets = caller._offsets;
        _instructionObjects = caller._instructionObjects;
        _rootMethod = caller._rootMethod;
        _regionMethods = caller._regionMethods;
        _budget = caller._budget;
        _enforceLimits = caller._enforceLimits;
        _maxILForInlining = caller._maxILForInlining;
        _region = region;
        _regions = caller._regions;
        _siteConstants = caller._siteConstants;
        _collectFeedback = caller._collectFeedback;
        _cacheMemories = caller._cacheMemories && region.AccessesMemory;
        _localWritten = caller._localWritten;
        // What the caller checked at the call is checked in the region (it runs after).
        foreach (BoundsFact f in caller._boundsFacts) _boundsFacts.Add(f with { Depth = 0 });
        _memoriesFixed = caller._memoriesFixed;
        _localKinds = caller._localKinds;
        _totalLocals = caller._totalLocals;
        var types = new List<Type> { typeof(WasmCode), typeof(CompiledFrames), typeof(int) };
        foreach (int l in region.InLocals) types.Add(WasmKinds.ClrType(_localKinds[l]));
        foreach (int l in region.RefLocals) types.Add(WasmKinds.ClrType(_localKinds[l]).MakeByRefType());
        if (RegionResultKind(region) is { } result) types.Add(WasmKinds.ClrType(result).MakeByRefType());
        if (region.Kind == RegionKind.If) types.Add(typeof(int));
        string name = "wasm-function[" + _code.FunctionIndex.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                      "]-region[" + region.Start.ToString(System.Globalization.CultureInfo.InvariantCulture) + "]";
        int ilSize = Math.Max(256, region.Size * 12);
        // A region's method is of its function's kind: the two call each other.
        if (caller._method is MethodBuilder)
        {
            (_method, _il) = _data.SharedCode.Space.DefineMethod(name, typeof(int), [.. types], ilSize);
        }
        else
        {
            // The function's store address, as its own method's name carries it: a profiler
            // tells apart the regions of the many modules whose function 0 this is.
            var method = new DynamicMethod(name + "@" + _code.Address.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                typeof(int), [.. types], typeof(LiftoffCompiler).Module, skipVisibility: true)
            {
                InitLocals = false,
            };
            _dynamicMethods.Add(method);
            _method = method;
            _il = new CountingILGenerator(method.GetILGenerator(ilSize));
        }
        _parameterCount = types.Count;
        _asm = new LiftoffAssembler(_il) { LoadNaN = EmitLoadOpaqueConstant };
    }

    /// <summary>The kind of the function result a region returns (null: it does not return a value).</summary>
    WasmKind? RegionResultKind(OutlinedRegion region)
    {
        if (region.Exits.Length == 0 || region.Exits[0] != 0) return null;
        var results = _function.Type.ResultType.Types;
        return results.Length == 1 ? WasmKinds.Of(results[0]) : null;
    }

    static int RegionResultArg(OutlinedRegion region) => 3 + region.InLocals.Length + region.RefLocals.Length;

    /// <summary>Emits the region's method (prologue, body, exits).</summary>
    void CompileRegion()
    {
        OutlinedRegion r = _region!;
        ILGenerator il = _il;
        _dataLocal = il.DeclareLocal(typeof(WasmInstanceData));
        _framesLocal = il.DeclareLocal(typeof(CompiledFrames));
        _spLocal = il.DeclareLocal(typeof(int));
        _pcsLocal = il.DeclareLocal(typeof(int[]));
        // Called with no frames by its function's region warmer: returns at once.
        Label body = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Brtrue, body);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(body);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, s_codeInstance);
        il.Emit(OpCodes.Stloc, _dataLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stloc, _framesLocal);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Stloc, _spLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldfld, s_framesPc);
        il.Emit(OpCodes.Stloc, _pcsLocal);

        _memSize = new LocalBuilder?[_data.Memories.Length];
        _memBase = new LocalBuilder?[_data.Memories.Length];
        if (_cacheMemories)
        {
            for (int m = 0; m < _data.Memories.Length; m++)
            {
                if (!MemoryCacheable(m)) continue;
                _memSize[m] = il.DeclareLocal(typeof(long));
                _memBase[m] = il.DeclareLocal(typeof(byte).MakeByRefType());
            }
            ReloadMemories(entry: true);
        }

        // The locals: IL locals of the region's, copied in from the arguments.
        _asm.ParamCount = 0;
        _asm.Locals = new LocalBuilder?[_localKinds.Length];
        _asm.LocalKinds = _localKinds;
        int arg = 3;
        foreach (int l in r.InLocals)
        {
            LocalBuilder local = _asm.Locals[l] = il.DeclareLocal(WasmKinds.ClrType(_localKinds[l]));
            il.Emit(OpCodes.Ldarg, (short)arg++);
            il.Emit(OpCodes.Stloc, local);
        }
        foreach (int l in r.RefLocals)
        {
            Type type = WasmKinds.ClrType(_localKinds[l]);
            LocalBuilder local = _asm.Locals[l] = il.DeclareLocal(type);
            if (Array.IndexOf(r.RefNotIn, l) >= 0)
            {
                arg++;
                continue;
            }
            il.Emit(OpCodes.Ldarg, (short)arg++);
            il.Emit(OpCodes.Ldobj, type);
            il.Emit(OpCodes.Stloc, local);
        }
        foreach (int l in r.PrivateLocals) _asm.Locals[l] = il.DeclareLocal(WasmKinds.ClrType(_localKinds[l]));

        // The call sites of the region's own instructions.
        int functionIndex = (int)_function.Index.Value;
        for (int i = r.Start; i <= r.End; i++)
        {
            int pos = (int)_offsets[i];
            byte op = _bytes[pos];
            if (op is not (0x11 or 0x14) || IsOutlinedFromRegion(i)) continue;
            int k = _siteConstants[i];
            if (op == 0x11)
            {
                int p = pos + 1;
                ReadLeb(ref p);
                EnsureTableElements((int)ReadLeb(ref p));
            }
            _callSites[(functionIndex, i)] = (k, (WasmCallSite)_constants[k]);
        }
        _callIndex = r.CallsBefore;

        // The controls around the region: the function, and blocks whose
        // labels are the region's exits.
        WasmKind[] functionResults = WasmKinds.Of(_function.Type.ResultType.Types);
        for (int t = 0; t < r.Depth; t++)
        {
            _control.Add(t == 0
                ? new Control { Kind = ControlKind.Function, Results = functionResults, Reachable = true }
                : new Control { Kind = ControlKind.Block, Label = il.DefineLabel(), Reachable = true });
        }
        if (r.Kind == RegionKind.If)
        {
            il.Emit(OpCodes.Ldarg, (short)(RegionResultArg(r) + (RegionResultKind(r) is null ? 0 : 1)));
            _asm.PushStack(WasmKind.I32);
        }
        _pos = (int)_offsets[r.Start];
        _instIndex = r.Start;
        while (_instIndex <= r.End)
        {
            if (_offsets[_instIndex] != _pos) Unsupported("instruction offsets do not match the interpreter's");
            if (_instIndex != r.Start && OutlinedRegionAt(_instIndex) is { } nested)
            {
                EmitOutlinedRegion(nested);
            }
            else
            {
                DecodeInstruction();
            }
            _instIndex++;
            _asm.ReleaseTemps();
        }
        if (_control.Count != r.Depth || (_reachable && _asm.Height != 0)) Unsupported("region does not end where planned");
        if (_reachable)
        {
            EmitRegionExit(0);
        }
        for (int j = 0; j < r.Exits.Length; j++)
        {
            int t = r.Exits[j];
            if (t == 0) continue;
            Control c = _control[t];
            if (!c.BranchedTo) continue;
            il.MarkLabel(c.Label);
            EmitRegionExit(j + 1);
        }
        EmitUnreachableEnd();
    }

    /// <summary>Copies the written locals out and returns <paramref name="exit"/>.</summary>
    void EmitRegionExit(int exit)
    {
        OutlinedRegion r = _region!;
        int arg = 3 + r.InLocals.Length;
        foreach (int l in r.RefLocals)
        {
            _il.Emit(OpCodes.Ldarg, (short)arg++);
            _il.Emit(OpCodes.Ldloc, _asm.Locals[l]!);
            _il.Emit(OpCodes.Stobj, WasmKinds.ClrType(_localKinds[l]));
        }
        _il.Emit(OpCodes.Ldc_I4, exit);
        _il.Emit(OpCodes.Ret);
    }

    /// <summary>A return from inside a region: the result to the caller's, and the return's exit.</summary>
    void RegionReturn()
    {
        OutlinedRegion r = _region!;
        WasmKind[] results = _control[0].Results;
        _asm.SpillStackEntries(0);
        if (results.Length == 1)
        {
            _asm.PopToStack(1);
            Type type = WasmKinds.ClrType(results[0]);
            LocalBuilder value = _asm.Temp(results[0]);
            _il.Emit(OpCodes.Stloc, value);
            _il.Emit(OpCodes.Ldarg, (short)RegionResultArg(r));
            _il.Emit(OpCodes.Ldloc, value);
            _il.Emit(OpCodes.Stobj, type);
        }
        // Exits[0] is the function (exits are sorted).
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Ret);
        _reachable = false;
    }

    /// <summary>
    /// Emits the call of an outlined region in place of its instructions,
    /// and the branches to its exits; skips the region's instructions.
    /// </summary>
    void EmitOutlinedRegion(OutlinedRegion r)
    {
        if (_reachable) EmitRegionCall(r);
        _callIndex = r.CallsBefore + r.Calls;
        _instIndex = r.End;
        _pos = (int)_offsets[r.End + 1];
    }

    void EmitRegionCall(OutlinedRegion r)
    {
        // Computerwelt: regions nest (a compile per level): a stack check, not an overflow.
        Wacs.Core.BinaryModuleParser.EnsureStack();
        var compiler = new LiftoffCompiler(this, r);
        compiler.CompileRegion();
        try
        {
            compiler.CheckFrame(region: true);
            compiler.CheckLimits();
        }
        catch (OverLimits)
        {
            compiler.Abandon();
            throw;
        }
        MethodInfo regionMethod = compiler._method is MethodBuilder builder
            ? _data.SharedCode.Space.Finish(builder, compiler._il)
            : compiler._method;
        if (regionMethod is DynamicMethod dynamicRegion) _regionMethods.Add(dynamicRegion);
        _genericCount += compiler._genericCount;
        _instanceSpecific |= compiler._instanceSpecific;
        _directCallees.UnionWith(compiler._directCallees);
        _inlinedCalls += compiler._inlinedCalls;

        ILGenerator il = _il;
        // Nothing stays on the IL stack or refers to a local the region may write.
        _asm.SpillAll();
        _xfer ??= new LocalBuilder?[_localKinds.Length];
        foreach (int l in r.RefLocals)
        {
            LocalBuilder x = _xfer[l] ??= il.DeclareLocal(WasmKinds.ClrType(_localKinds[l]));
            if (Array.IndexOf(r.RefNotIn, l) >= 0) continue;
            _asm.LoadLocal(l);
            il.Emit(OpCodes.Stloc, x);
        }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, _framesLocal);
        il.Emit(OpCodes.Ldloc, _spLocal);
        foreach (int l in r.InLocals) _asm.LoadLocal(l);
        foreach (int l in r.RefLocals) il.Emit(OpCodes.Ldloca, _xfer[l]!);
        WasmKind? resultKind = RegionResultKind(r);
        LocalBuilder? result = null;
        if (resultKind is { } kind)
        {
            result = _regionResult[(int)kind] ??= il.DeclareLocal(WasmKinds.ClrType(kind));
            il.Emit(OpCodes.Ldloca, result);
        }
        if (r.Kind == RegionKind.If)
        {
            _asm.LoadSettled(_asm.Height - 1);
            _asm.Drop();
        }
        il.Emit(OpCodes.Call, regionMethod);
        _regionExit ??= il.DeclareLocal(typeof(int));
        il.Emit(OpCodes.Stloc, _regionExit);
        foreach (int l in r.RefLocals)
        {
            il.Emit(OpCodes.Ldloc, _xfer[l]!);
            _asm.StoreLocal(l);
        }
        if (r.MayGrowMemory) ReloadMemories();
        _reachable = true;
        if (r.Exits.Length == 0) return;
        var labels = new Label[r.Exits.Length + 1];
        Label fallThrough = il.DefineLabel();
        labels[0] = fallThrough;
        for (int j = 0; j < r.Exits.Length; j++) labels[j + 1] = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, _regionExit);
        il.Emit(OpCodes.Switch, labels);
        il.Emit(OpCodes.Br, fallThrough);
        for (int j = 0; j < r.Exits.Length; j++)
        {
            il.MarkLabel(labels[j + 1]);
            int t = r.Exits[j];
            if (t == 0)
            {
                List<VarState> saved = _asm.Snapshot();
                if (resultKind is { } k)
                {
                    il.Emit(OpCodes.Ldloc, result!);
                    _asm.PushStack(k);
                }
                DoReturn();
                _asm.Restore(saved);
            }
            else
            {
                Control target = _control[t];
                if (target.Kind == ControlKind.Loop) EmitBackEdgeTierUpCheck(target);
                EmitJump(target);
            }
        }
        il.MarkLabel(fallThrough);
        _reachable = true;
    }

    /// <summary>
    /// A method that calls each of a function's region methods with no
    /// frames, which they return from at once: called on a background thread
    /// (<see cref="WasmCode.Compile(Action{Delegate}?)"/> with a warm action),
    /// it has RyuJIT compile them there. A DynamicMethod is compiled at its
    /// first call, and a region's is otherwise first called by the function's
    /// code on the thread that runs it (10 - 20 ms for a region of a kwemu block).
    /// </summary>
    static Action? BuildRegionWarmer(List<DynamicMethod> regions, int functionIndex)
    {
        if (regions.Count == 0) return null;
        var warmer = new DynamicMethod("wasm-function[" + functionIndex.ToString(System.Globalization.CultureInfo.InvariantCulture) + "]-warm-regions",
            typeof(void), Type.EmptyTypes, typeof(LiftoffCompiler).Module, skipVisibility: true);
        ILGenerator il = warmer.GetILGenerator();
        var dummies = new Dictionary<Type, LocalBuilder>();
        foreach (DynamicMethod region in regions)
        {
            ParameterInfo[] parameters = region.GetParameters();
            for (int i = 0; i < parameters.Length; i++)
            {
                Type type = parameters[i].ParameterType;
                if (!type.IsValueType && !type.IsByRef)
                {
                    il.Emit(OpCodes.Ldnull);
                    continue;
                }
                Type element = type.IsByRef ? type.GetElementType()! : type;
                if (!dummies.TryGetValue(element, out LocalBuilder? dummy)) dummies[element] = dummy = il.DeclareLocal(element);
                il.Emit(type.IsByRef ? OpCodes.Ldloca : OpCodes.Ldloc, dummy);
            }
            il.Emit(OpCodes.Call, region);
            il.Emit(OpCodes.Pop);
        }
        il.Emit(OpCodes.Ret);
        return warmer.CreateDelegate<Action>();
    }
}
