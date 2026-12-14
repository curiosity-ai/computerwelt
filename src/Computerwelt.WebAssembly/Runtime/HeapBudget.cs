// Computerwelt: the runtime's byte budget for the storage wasm code allocates.

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;

namespace Wacs.Core.Runtime
{
    /// <summary>
    /// Computerwelt: the bytes of storage a runtime's wasm code holds — GC arrays and structs,
    /// tables, and the memories its modules define — against <see cref="RuntimeAttributes.MaxHeapBytes"/>.
    /// A charge is the storage's real size (a GC field is a <see cref="Value"/> here, several
    /// times its wasm width), taken before the storage is allocated, so one request cannot ask
    /// the host for more than the budget. A GC object gives its charge back when the .NET GC
    /// collects it; a table or memory lives as long as the store.
    /// </summary>
    public sealed class HeapBudget
    {
        /// <summary>The trap of an allocation over the budget.</summary>
        public const string Exceeded = "allocation exceeds the runtime's heap budget";

        /// <summary>The bytes of a .NET array's header and an object's, as charged for each GC object.</summary>
        const long ObjectOverhead = 64;

        long _used;
        long _sinceCollect;

        /// <summary>The attributes whose <see cref="RuntimeAttributes.MaxHeapBytes"/> is the limit (read at each charge).</summary>
        internal RuntimeAttributes? Attributes;

        /// <summary>The bytes charged and not given back.</summary>
        public long Used => Volatile.Read(ref _used);

        public long Limit => Attributes?.MaxHeapBytes ?? RuntimeAttributes.DefaultMaxHeapBytes;

        /// <summary>Whether <paramref name="bytes"/> more fit; charges them if they do.</summary>
        public bool TryCharge(long bytes)
        {
            if (bytes <= 0) return true;
            long limit = Limit;
            if (bytes > limit) return false;
            if (TryAdd(bytes, limit)) return true;
            // Objects the GC has not yet found dead may hold charges: collect and retry, if an
            // eighth of the budget was charged since the last collection (so a guest cannot have
            // more collections than its allocations would cause anyway by asking in a loop).
            long since = Volatile.Read(ref _sinceCollect);
            if (since < limit / 8 || Interlocked.CompareExchange(ref _sinceCollect, 0, since) != since)
                return false;
            System.GC.Collect();
            System.GC.WaitForPendingFinalizers();
            return TryAdd(bytes, limit);
        }

        bool TryAdd(long bytes, long limit)
        {
            if (Interlocked.Add(ref _used, bytes) <= limit)
            {
                Interlocked.Add(ref _sinceCollect, bytes);
                return true;
            }
            Interlocked.Add(ref _used, -bytes);
            return false;
        }

        /// <summary>Charges <paramref name="bytes"/> or traps.</summary>
        public void Charge(long bytes)
        {
            if (!TryCharge(bytes)) throw new TrapException(Exceeded);
        }

        /// <summary>Gives back a charge.</summary>
        public void Release(long bytes)
        {
            if (bytes > 0) Interlocked.Add(ref _used, -bytes);
        }

        /// <summary>The bytes of a GC object (array or struct) of <paramref name="count"/> fields.</summary>
        public static long ObjectBytes(long count) => ObjectOverhead + Math.Max(0, count) * Unsafe.SizeOf<Value>();

        /// <summary>The bytes of <paramref name="count"/> table entries.</summary>
        public static long TableBytes(long count) => Math.Max(0, count) * Unsafe.SizeOf<Value>();
    }
}
