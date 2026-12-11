// memory.atomic.wait / notify for an SMP kernel's CPUs (cpu.ts: a secondary
// CPU idles in the kernel itself, memory.atomic.wait32 on its word of pending
// interrupts, and a CPU that raises an IPI sets bits there and notifies).
// One policy is shared by every CPU's runtime, so a notify from one reaches a
// wait on another. Upstream ends a session by terminating the CPU threads; a
// managed thread cannot be terminated, so the exit wakes every waiter here and
// its wait throws StackDroppedException, which unwinds that CPU's stack.
using Wacs.Core.Runtime.Concurrency;
using Wacs.Core.Runtime.Types;

namespace Computerwelt.Unkernel;

internal sealed class KernelWaits(Kernel kernel) : IConcurrencyPolicy
{
    sealed class Waiter(MemoryInstance memory, long address)
    {
        public readonly MemoryInstance Memory = memory;
        public readonly long Address = address;
        public readonly ManualResetEventSlim Event = new(false);
        public bool Notified;
    }

    readonly object _lock = new();
    readonly List<Waiter> _waiters = [];
    bool _exited;

    /// <summary>CPU 0's word of pending interrupts (wasm_host_irqs): a notify there ends its idle wait (watchIrqWord).</summary>
    public long IrqWord0 = -1;

    public ConcurrencyPolicyMode Mode => ConcurrencyPolicyMode.HostDefined;

    public int Wait32(MemoryInstance mem, long addr, int expected, long timeoutNs) =>
        Wait(mem, addr, timeoutNs, () => Volatile.Read(ref mem.RefAs<int>((nuint)addr)) == expected);

    public int Wait64(MemoryInstance mem, long addr, long expected, long timeoutNs) =>
        Wait(mem, addr, timeoutNs, () => Interlocked.Read(ref mem.RefAs<long>((nuint)addr)) == expected);

    int Wait(MemoryInstance mem, long addr, long timeoutNs, Func<bool> equal)
    {
        var w = new Waiter(mem, addr);
        lock (_lock)
        {
            if (_exited) throw new StackDroppedException();
            if (!equal()) return 2;
            _waiters.Add(w);
        }
        // Rounded up to whole milliseconds: a wait never ends before its time.
        int ms = timeoutNs < 0 ? Timeout.Infinite : (int)Math.Min(int.MaxValue, (timeoutNs + 999_999) / 1_000_000);
        bool signaled = w.Event.Wait(ms);
        lock (_lock)
        {
            if (!w.Notified) _waiters.Remove(w);
            if (_exited) throw new StackDroppedException();
        }
        w.Event.Dispose();
        return signaled && w.Notified ? 0 : 1;
    }

    public int Notify(MemoryInstance mem, long addr, int maxWaiters)
    {
        int woken = 0;
        lock (_lock)
        {
            for (int i = 0; i < _waiters.Count && (maxWaiters < 0 || woken < maxWaiters);)
            {
                Waiter w = _waiters[i];
                if (w.Address != addr || !ReferenceEquals(w.Memory, mem))
                {
                    i++;
                    continue;
                }
                w.Notified = true;
                w.Event.Set();
                _waiters.RemoveAt(i);
                woken++;
            }
        }
        if (addr == IrqWord0) kernel.Wake();
        return woken;
    }

    /// <summary>The kernel ended: every wait, now or later, unwinds its stack.</summary>
    public void Exit()
    {
        lock (_lock)
        {
            _exited = true;
            foreach (Waiter w in _waiters) w.Event.Set();
            _waiters.Clear();
        }
    }
}
