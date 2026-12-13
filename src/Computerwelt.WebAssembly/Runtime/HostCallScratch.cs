// Computerwelt: the arguments and results of a call into a span host function
// (HostFunction.SpanHostFunc), in a buffer of the calling thread's execution
// context rather than two arrays per call.
using System;
using System.Runtime.CompilerServices;

namespace Wacs.Core.Runtime
{
    /// <summary>
    /// A stack of <see cref="Value"/>s for host calls, one per
    /// <see cref="ExecContext"/> (so one per thread of a runtime, never shared
    /// between concurrent calls). A call rents a slice, passes spans over it,
    /// and releases it in a finally: a host function that re-enters wasm,
    /// which calls a host function again, rents the slice above, so calls
    /// nest as the wasm call stack does. A released slice is cleared, so a
    /// reference it held is neither kept alive nor seen by a later call.
    /// </summary>
    public sealed class HostCallScratch
    {
        Value[] _buffer = new Value[16];
        int _top;

        /// <summary>The height in use (0 between calls).</summary>
        public int Height => _top;

        /// <summary>
        /// Rents <paramref name="count"/> values at <paramref name="start"/> of
        /// the returned array. A larger array replaces the buffer when it is
        /// full; slices rented before stay in the array they were rented from.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Value[] Rent(int count, out int start)
        {
            start = _top;
            if (_buffer.Length - start < count) Grow(count);
            _top = start + count;
            return _buffer;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void Grow(int count)
        {
            // The slices below stay where they are: their callers hold the old array.
            _buffer = new Value[Math.Max(_buffer.Length * 2, _top + count)];
        }

        /// <summary>Releases the slice rented at <paramref name="start"/> of <paramref name="buffer"/>, and every slice above it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Release(Value[] buffer, int start)
        {
            int end = Math.Min(_top, buffer.Length);
            if (end > start) Array.Clear(buffer, start, end - start);
            _top = start;
        }
    }
}
