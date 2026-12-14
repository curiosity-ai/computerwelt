// Copyright 2026 Kelvin Nishikawa
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Wacs.Core.Runtime.Types;

namespace Wacs.Core.Runtime.Concurrency
{
    /// <summary>
    /// Concurrency policy that actually blocks on <c>atomic.wait</c> and
    /// wakes waiters on <c>atomic.notify</c>. Maintains a wait queue keyed
    /// on <c>(MemoryInstance, address)</c> pairs, with waiters registered
    /// via <see cref="ManualResetEventSlim"/>.
    /// <para>
    /// Thread-safety: the queue itself is a
    /// <see cref="ConcurrentDictionary{TKey,TValue}"/>; per-slot waiter lists
    /// are guarded by a small lock, so concurrent waits and notifies on the
    /// same address are safe.
    /// </para>
    /// <para>
    /// Computerwelt: a wait sleeps in slices of at most <see cref="SliceMs"/> and polls its
    /// context's interrupts between them, so a host can stop a thread whatever timeout the
    /// guest asked for (infinite included); and a slot is removed once it has no waiters, so
    /// waits on distinct addresses do not grow the queue without bound.
    /// </para>
    /// </summary>
    public sealed class HostDefinedPolicy : IConcurrencyPolicy
    {
        /// <summary>The longest a wait sleeps before it polls for interrupts.</summary>
        public const int SliceMs = 20;

        public ConcurrencyPolicyMode Mode => ConcurrencyPolicyMode.HostDefined;

        private readonly ConcurrentDictionary<WaitKey, WaitSlot> _slots =
            new ConcurrentDictionary<WaitKey, WaitSlot>();

        /// <summary>The number of addresses with a slot (waiters, or a notify in progress), for tests.</summary>
        internal int SlotCount => _slots.Count;

        private readonly struct WaitKey : System.IEquatable<WaitKey>
        {
            public readonly MemoryInstance Mem;
            public readonly long Addr;

            public WaitKey(MemoryInstance mem, long addr) { Mem = mem; Addr = addr; }

            public bool Equals(WaitKey other) =>
                ReferenceEquals(Mem, other.Mem) && Addr == other.Addr;

            public override bool Equals(object? obj) => obj is WaitKey k && Equals(k);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Mem);
                    return (h * 397) ^ Addr.GetHashCode();
                }
            }
        }

        private sealed class Waiter
        {
            public readonly ManualResetEventSlim Event = new ManualResetEventSlim(false);
            public bool Notified;
        }

        private sealed class WaitSlot
        {
            public readonly object Sync = new object();
            public readonly List<Waiter> Waiters = new List<Waiter>();
            /// <summary>Taken out of the queue (under <see cref="Sync"/>): whoever finds it takes the key's current slot instead.</summary>
            public bool Removed;
        }

        public int Wait32(MemoryInstance mem, long addr, int expected, long timeoutNs) =>
            Wait32(null!, mem, addr, expected, timeoutNs);

        public int Wait64(MemoryInstance mem, long addr, long expected, long timeoutNs) =>
            Wait64(null!, mem, addr, expected, timeoutNs);

        public int Wait32(ExecContext context, MemoryInstance mem, long addr, int expected, long timeoutNs)
        {
            // Re-check value under the slot's sync so that a notifier who
            // holds the lock can't race past us between the equality
            // check and our enqueue.
            var key = new WaitKey(mem, addr);
            var slot = LockSlot(key);
            var waiter = new Waiter();
            try
            {
                if (mem.AtomicLoadInt32(addr) != expected)
                {
                    RemoveIfEmpty(key, slot);
                    return 2;
                }
                slot.Waiters.Add(waiter);
            }
            finally
            {
                Monitor.Exit(slot.Sync);
            }
            return WaitAndDequeue(context, key, slot, waiter, timeoutNs);
        }

        public int Wait64(ExecContext context, MemoryInstance mem, long addr, long expected, long timeoutNs)
        {
            var key = new WaitKey(mem, addr);
            var slot = LockSlot(key);
            var waiter = new Waiter();
            try
            {
                if (mem.AtomicLoadInt64(addr) != expected)
                {
                    RemoveIfEmpty(key, slot);
                    return 2;
                }
                slot.Waiters.Add(waiter);
            }
            finally
            {
                Monitor.Exit(slot.Sync);
            }
            return WaitAndDequeue(context, key, slot, waiter, timeoutNs);
        }

        public int Notify(MemoryInstance mem, long addr, int maxWaiters)
        {
            var key = new WaitKey(mem, addr);
            while (true)
            {
                if (!_slots.TryGetValue(key, out var slot)) return 0;
                lock (slot.Sync)
                {
                    // Removed while we looked it up: the key's current slot (if any) is another.
                    if (slot.Removed) continue;
                    int woken = 0;
                    int take = maxWaiters < 0 || maxWaiters > slot.Waiters.Count
                        ? slot.Waiters.Count : maxWaiters;
                    for (int i = 0; i < take; i++)
                    {
                        var w = slot.Waiters[i];
                        w.Notified = true;
                        w.Event.Set();
                        woken++;
                    }
                    if (take > 0) slot.Waiters.RemoveRange(0, take);
                    RemoveIfEmpty(key, slot);
                    return woken;
                }
            }
        }

        /// <summary>The key's slot, created if need be, with its lock held.</summary>
        private WaitSlot LockSlot(WaitKey key)
        {
            while (true)
            {
                var slot = _slots.GetOrAdd(key, static _ => new WaitSlot());
                Monitor.Enter(slot.Sync);
                if (!slot.Removed) return slot;
                Monitor.Exit(slot.Sync);
            }
        }

        /// <summary>Under the slot's lock: takes a slot without waiters out of the queue.</summary>
        private void RemoveIfEmpty(WaitKey key, WaitSlot slot)
        {
            if (slot.Waiters.Count != 0 || slot.Removed) return;
            slot.Removed = true;
            _slots.TryRemove(new KeyValuePair<WaitKey, WaitSlot>(key, slot));
        }

        private int WaitAndDequeue(ExecContext? context, WaitKey key, WaitSlot slot, Waiter waiter, long timeoutNs)
        {
            long deadline = Deadline(timeoutNs);
            try
            {
                while (true)
                {
                    if (waiter.Event.Wait(NextSlice(deadline)) && waiter.Notified) return 0;
                    if (Stopwatch.GetTimestamp() >= deadline) break;
                    // An interrupt may throw (the host stopping the thread): the finally dequeues.
                    context?.PollInterrupts();
                }
            }
            finally
            {
                lock (slot.Sync)
                {
                    if (!waiter.Notified) slot.Waiters.Remove(waiter);
                    RemoveIfEmpty(key, slot);
                }
                // Past the lock no notifier can reach the waiter any more.
                waiter.Event.Dispose();
            }
            return waiter.Notified ? 0 : 1; // notified after the timeout: woken
        }

        /// <summary>The <see cref="Stopwatch"/> timestamp a wait of <paramref name="timeoutNs"/> ends at (negative: never).</summary>
        internal static long Deadline(long timeoutNs)
        {
            if (timeoutNs < 0) return long.MaxValue;
            double ticks = timeoutNs * (Stopwatch.Frequency / 1e9);
            long now = Stopwatch.GetTimestamp();
            return ticks >= long.MaxValue - now ? long.MaxValue : now + (long)ticks;
        }

        /// <summary>How long to sleep before polling again: at most <see cref="SliceMs"/>, never past the deadline.</summary>
        internal static TimeSpan NextSlice(long deadline)
        {
            long remaining = deadline - Stopwatch.GetTimestamp();
            if (remaining <= 0) return TimeSpan.Zero;
            long sliceTicks = Stopwatch.Frequency * SliceMs / 1000;
            if (remaining > sliceTicks) return TimeSpan.FromMilliseconds(SliceMs);
            return TimeSpan.FromTicks(Math.Max(1, (long)(remaining * (TimeSpan.TicksPerSecond / (double)Stopwatch.Frequency))));
        }
    }
}
