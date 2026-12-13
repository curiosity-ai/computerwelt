// Copyright 2026 Curiosity GmbH
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

// V8Sharp: the frames of compiled wasm code (V8Sharp's wasm compiler, in the
// engine project). Compiled functions run on the .NET stack, not on the
// interpreter's call stack, so each one records its function and, before
// each call, its position here, as V8's frames hold a pc. Stack traces merge
// these frames with the interpreter's: every entry into compiled code from
// the interpreter (or from the embedder) opens a segment that records the
// interpreter's call-stack height at that point.

using System;
using System.Runtime.CompilerServices;
using Wacs.Core.Instructions;

namespace Wacs.Core.Runtime
{
    /// <summary>
    /// The compiled-code half of the wasm call stack. Compiled code reads and
    /// writes the arrays directly; everything else goes through the methods.
    /// </summary>
    public interface ICompiledFunctionCode
    {
        /// <summary>
        /// Runs the function with its arguments on <paramref name="context"/>'s
        /// operand stack and pushes its results (the interpreter calling
        /// compiled code).
        /// </summary>
        void InvokeFromInterpreter(ExecContext context);
    }

    public sealed class CompiledFrames
    {
        /// <summary>The deepest compiled call stack (with the interpreter's: V8's stack limit).</summary>
        public const int MaxFrames = 32768;

        /// <summary>The store address of each frame's function.</summary>
        public readonly int[] Func = new int[MaxFrames + 1];

        /// <summary>
        /// Each frame's position: the linked instruction index of the call it
        /// is in (or of the trap), as the interpreter's frames record it.
        /// </summary>
        public readonly int[] Pc = new int[MaxFrames + 1];

        /// <summary>The number of compiled frames.</summary>
        public int Sp;

        /// <summary>The frame count at which entering another frame overflows.</summary>
        public int Limit = MaxFrames;

        /// <summary>
        /// The native stack address above which a compiled frame has room
        /// enough without asking the runtime (the maximum: not known).
        /// </summary>
        public nuint StackLimit = nuint.MaxValue;

        /// <summary>
        /// The native stack of the thread these frames are bound to, as [StackLow, StackLow +
        /// StackSize) (<see cref="BindToCurrentThread"/>; size 0: not known). Compiled code that
        /// finds these frames through <c>WasmInstanceData.ActiveFrames</c> uses them only when the
        /// address of its own frame lies in the range: live threads' stacks do not overlap, so they
        /// are then the calling thread's.
        /// </summary>
        public nuint StackLow;
        public nuint StackSize;

        /// <summary>Records the calling thread's native stack as these frames' (when a thread takes them).</summary>
        internal void BindToCurrentThread()
        {
            StackLimit = nuint.MaxValue;
            if (!NativeStack.TryGetCurrent(out nuint low, out nuint size)) low = size = 0;
            // Size first to 0: a reader on another thread sees no range rather than half of one.
            StackSize = 0;
            StackLow = low;
            StackSize = size;
        }

        /// <summary>Extra results of a multi-value return (results 1..n-1; result 0 is the return value).</summary>
        public Value[] Returns = new Value[64];

        // Segments: entries into compiled code from the interpreter or the
        // embedder, in order.
        int[] _segStart = new int[64];
        int[] _segWacsHeight = new int[64];
        int[] _segCallerPc = new int[64];
        int _segCount;

        public int SegmentCount => _segCount;

        /// <summary>Opens a segment at the current frame count (an entry into compiled code).</summary>
        public void PushSegment(int wacsHeight, int callerPc)
        {
            if (_segCount == _segStart.Length)
            {
                Array.Resize(ref _segStart, _segCount * 2);
                Array.Resize(ref _segWacsHeight, _segCount * 2);
                Array.Resize(ref _segCallerPc, _segCount * 2);
            }
            _segStart[_segCount] = Sp;
            _segWacsHeight[_segCount] = wacsHeight;
            _segCallerPc[_segCount] = callerPc;
            _segCount++;
        }

        /// <summary>Closes segments down to <paramref name="count"/> (an entry returned or threw).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void PopSegments(int count) => _segCount = count;

        // Inlined positions (V8: the inlining positions of source positions
        // in optimized code). A frame whose pc is at or below InlinedPcBase is
        // in code inlined into it: entry InlinedPcBase - pc names the inlined
        // frames, innermost first, and the frame's own pc (its call site).
        public const int InlinedPcBase = -16;

        /// <summary>
        /// An inlined position: the inlined frames (innermost first: function
        /// indices in the physical frame's module, pcs relative to each
        /// function, so that code shared by a module's instances names each
        /// instance's frames) and the physical frame's pc, or, when the
        /// function was inlined for a tail call of the physical frame's
        /// function, no pc: the outermost inlined frame replaces that frame.
        /// </summary>
        public sealed class InlinedPosition
        {
            public readonly int[] Funcs;
            public readonly int[] Pcs;
            public readonly int FramePc;
            public readonly bool ReplacesFrame;

            public InlinedPosition(int[] funcs, int[] pcs, int framePc, bool replacesFrame = false)
            {
                Funcs = funcs;
                Pcs = pcs;
                FramePc = framePc;
                ReplacesFrame = replacesFrame;
            }
        }

        // Computerwelt: the table is process-wide, not per execution context:
        // code compiled on one thread runs on others (one per suspended stack).
        static InlinedPosition[] _inlined = new InlinedPosition[16];
        static int _inlinedCount;
        static readonly object _inlinedLock = new();

        /// <summary>Registers an inlined position and returns the pc that names it.</summary>
        public int AddInlinedPosition(InlinedPosition position)
        {
            lock (_inlinedLock)
            {
                if (_inlinedCount == _inlined.Length) Array.Resize(ref _inlined, _inlinedCount * 2);
                _inlined[_inlinedCount] = position;
                return InlinedPcBase - _inlinedCount++;
            }
        }

        /// <summary>The inlined position a pc names, or null for an ordinary pc.</summary>
        public InlinedPosition? InlinedAt(int pc)
        {
            if (pc > InlinedPcBase) return null;
            int index = InlinedPcBase - pc;
            lock (_inlinedLock)
            {
                return index < _inlinedCount ? _inlined[index] : null;
            }
        }

        public Value[] EnsureReturns(int count)
        {
            if (Returns.Length < count) Returns = new Value[Math.Max(count, Returns.Length * 2)];
            return Returns;
        }

        /// <summary>
        /// The merged frames (interpreted and compiled), bottom first:
        /// for each, whether it is compiled and its index on its own stack.
        /// </summary>
        internal (bool Compiled, int Index, int CallerPc)[] Merge(int wacsCount)
        {
            var merged = new (bool, int, int)[wacsCount + Sp];
            int n = 0, wi = 0;
            for (int s = 0; s < _segCount; s++)
            {
                int start = _segStart[s];
                int end = s + 1 < _segCount ? _segStart[s + 1] : Sp;
                if (start >= Sp) break;
                if (end > Sp) end = Sp;
                int height = Math.Min(_segWacsHeight[s], wacsCount);
                while (wi < height) merged[n++] = (false, wi++, -1);
                for (int c = start; c < end; c++)
                {
                    // The first frame of a segment records the pc of the
                    // interpreted frame below it (its caller).
                    merged[n++] = (true, c, c == start ? _segCallerPc[s] : -1);
                }
            }
            while (wi < wacsCount) merged[n++] = (false, wi++, -1);
            if (n != merged.Length) Array.Resize(ref merged, n);
            return merged;
        }
    }
}
