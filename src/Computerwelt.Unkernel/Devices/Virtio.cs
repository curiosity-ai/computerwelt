// Port of js/core/virtio.ts: the host side of kwvirtio
// (drivers/virtio/kwvirtio.c), a virtio transport whose "registers" are
// host imports, and split virtqueues that the host reads and writes in the
// kernel's memory.
//
// The kernel runs in the direct map (virtual = physical = linear address)
// and the transport offers no VIRTIO_F_ACCESS_PLATFORM, so every address in
// a ring or a command is an offset into the kernel's memory, checked against
// its length on every access. A device model (IVirtioDeviceModel;
// VirtioGpu.cs) pops descriptor chains, reads the driver's buffers and writes
// its answers in place, and pushes each chain to the used ring, during the
// notify import or later from any thread (a backend may answer later). Every
// push sets the device's interrupt status and raises WASM_IRQ_VIRTIO (10),
// unless the driver asked for no interrupts (VIRTQ_AVAIL_F_NO_INTERRUPT); the
// kernel's handler reads and clears the status (wasm_driver_virtio_interrupt)
// and runs vring_interrupt() on the device's queues. A configuration change
// sets bit 1.
//
// Devices are numbered 0, 1, ... in the order given; wasm_driver_virtio_init
// answers each one's virtio device ID and 0 past the last, so a kernel whose
// host has no devices registers nothing (without the option the import is
// not registered at all, and the stub answers -ENODEV, which kwvirtio reads
// the same way). No import suspends. On an SMP kernel the imports run on CPU 0
// only; the ring indices are read with acquire and written with release
// semantics, since the guest's other CPUs and the host's threads share the
// memory.
//
// Threads. Upstream's host is one event loop. Here the imports run on CPU 0's
// thread and a late answer on whichever thread completes it, so the
// transport's state and every model call are serialized by one lock. The exit
// (Close) takes it too and drops the queues, so nothing touches the memory
// after it is unmapped.
//
// Features: VIRTIO_F_VERSION_1 always, plus the model's; no indirect
// descriptors, no event index, no packed rings, no ACCESS_PLATFORM.
using System.Text.Json.Nodes;
using Wacs.Core.Runtime;

namespace Computerwelt.Unkernel.Devices;

/// <summary>One buffer of a descriptor chain: kernel memory at <paramref name="Address"/>, <paramref name="Length"/> bytes.</summary>
/// <param name="Address">A guest address (an offset into the kernel's memory).</param>
/// <param name="Length">Bytes.</param>
public readonly record struct VirtqBuffer(long Address, int Length);

/// <summary>A descriptor chain the driver made available: what the device reads, then what it writes.</summary>
internal sealed class VirtqChain(int head)
{
    /// <summary>The head descriptor's index, which identifies the chain in the used ring.</summary>
    public readonly int Head = head;
    public readonly List<VirtqBuffer> Readable = [];
    public readonly List<VirtqBuffer> Writable = [];
    /// <summary>Bytes the device may write.</summary>
    public long WritableLength;
    /// <summary>Bytes the device may read.</summary>
    public long ReadableLength;
}

/// <summary>A malformed chain or ring: the device is broken until the driver resets it.</summary>
internal sealed class VirtioException(string message) : Exception(message);

/// <summary>A split virtqueue in kernel memory (virtio.ts Virtqueue).</summary>
internal sealed class Virtqueue
{
    const int DescFNext = 1, DescFWrite = 2, DescFIndirect = 4;
    const int AvailFNoInterrupt = 1;

    readonly GuestMemory _mem;
    readonly Action<Virtqueue> _onPush;

    public Virtqueue(int index, int num, long desc, long avail, long used, GuestMemory mem, Action<Virtqueue> onPush)
    {
        Index = index;
        Num = num;
        Desc = desc;
        Avail = avail;
        Used = used;
        _mem = mem;
        _onPush = onPush;
    }

    public int Index { get; }
    public int Num { get; }
    public long Desc { get; }
    public long Avail { get; }
    public long Used { get; }

    /// <summary>The next available-ring slot the device has not taken.</summary>
    public int LastAvail;

    /// <summary>
    /// False once the driver reset the device or took the queue down (its rings may be freed
    /// memory now), or the kernel exited: Pop and Push do nothing, a late answer is dropped.
    /// </summary>
    public bool Alive = true;

    /// <summary>Chains made available and not popped yet.</summary>
    public int Pending() => (_mem.LoadU16(Avail + 2) - LastAvail) & 0xffff;

    /// <summary>The driver asked for no used-buffer interrupts (virtqueue_disable_cb).</summary>
    public bool NoInterrupt() => (_mem.U16(Avail) & AvailFNoInterrupt) != 0;

    /// <summary>Takes the next available chain, or null. Throws <see cref="VirtioException"/> on a malformed one.</summary>
    public VirtqChain? Pop()
    {
        if (!Alive || Pending() == 0) return null;
        long size = _mem.Length;
        int head = _mem.U16(Avail + 4 + 2 * (LastAvail % Num));
        LastAvail = (LastAvail + 1) & 0xffff;
        if (head >= Num) throw new VirtioException($"queue {Index}: head {head} out of range");
        var chain = new VirtqChain(head);
        int i = head;
        for (int n = 0; ; n++)
        {
            if (n >= Num) throw new VirtioException($"queue {Index}: descriptor loop at {head}");
            long d = Desc + 16L * i;
            ulong addr = _mem.U64(d);
            uint len = _mem.U32(d + 8);
            int flags = _mem.U16(d + 12);
            int next = _mem.U16(d + 14);
            if ((flags & DescFIndirect) != 0) throw new VirtioException($"queue {Index}: indirect descriptor (not negotiated)");
            if (addr > (ulong)size || len > (ulong)size - addr || len > int.MaxValue)
                throw new VirtioException($"queue {Index}: buffer 0x{addr:x}+{len} outside memory");
            var b = new VirtqBuffer((long)addr, (int)len);
            if ((flags & DescFWrite) != 0)
            {
                chain.Writable.Add(b);
                chain.WritableLength += len;
            }
            else
            {
                if (chain.Writable.Count > 0) throw new VirtioException($"queue {Index}: readable descriptor after a writable one");
                chain.Readable.Add(b);
                chain.ReadableLength += len;
            }
            if ((flags & DescFNext) == 0) break;
            if (next >= Num) throw new VirtioException($"queue {Index}: next {next} out of range");
            i = next;
        }
        return chain;
    }

    /// <summary>A copy of the chain's readable bytes (at most <paramref name="max"/>).</summary>
    public byte[] Read(VirtqChain chain, int max = int.MaxValue)
    {
        int total = (int)Math.Min(max, chain.ReadableLength);
        var output = new byte[total];
        int off = 0;
        foreach (VirtqBuffer b in chain.Readable)
        {
            if (off >= total) break;
            int n = Math.Min(b.Length, total - off);
            _mem.Span(b.Address, n).CopyTo(output.AsSpan(off));
            off += n;
        }
        return output;
    }

    /// <summary>Writes <paramref name="data"/> into the chain's writable buffers; the bytes written.</summary>
    public int Write(VirtqChain chain, ReadOnlySpan<byte> data)
    {
        // A queue the driver reset or replaced: its buffers may be memory the guest reuses.
        if (!Alive) return 0;
        int off = 0;
        foreach (VirtqBuffer b in chain.Writable)
        {
            if (off >= data.Length) break;
            int n = Math.Min(b.Length, data.Length - off);
            data.Slice(off, n).CopyTo(_mem.Span(b.Address, n));
            off += n;
        }
        return off;
    }

    /// <summary>Returns the chain to the driver with <paramref name="length"/> bytes written, and tells the transport.</summary>
    public void Push(VirtqChain chain, int length)
    {
        if (!Alive) return;
        int idx = _mem.U16(Used + 2);
        long e = Used + 4 + 8L * (idx % Num);
        _mem.SetU32(e, (uint)chain.Head);
        _mem.SetU32(e + 4, (uint)length);
        // The element before the index: the store is a release.
        _mem.StoreU16(Used + 2, (ushort)(idx + 1));
        _onPush(this);
    }

    public JsonObject SaveState() => new()
    {
        ["num"] = Num,
        ["desc"] = Desc,
        ["avail"] = Avail,
        ["used"] = Used,
        ["lastAvail"] = LastAvail,
    };
}

/// <summary>
/// A device model behind the transport (virtio.ts VirtioDeviceModel). The transport owns the
/// status, the features and the queues; the model answers the config space and serves its
/// queues. Every call is made under the transport's lock.
/// </summary>
internal interface IVirtioDeviceModel
{
    /// <summary>Virtio device ID (16: GPU).</summary>
    int DeviceId { get; }

    /// <summary>Device feature bits (VIRTIO_F_VERSION_1 is added by the transport).</summary>
    ulong Features();

    /// <summary>Largest size of each queue; the queue count is the length.</summary>
    IReadOnlyList<int> QueueSizes { get; }

    /// <summary>The config space (read at call time; little endian).</summary>
    byte[] Config();

    /// <summary>The driver wrote <paramref name="data"/> at <paramref name="offset"/> of the config space.</summary>
    void ConfigWrite(int offset, ReadOnlySpan<byte> data);

    /// <summary>The driver accepted these features (before FEATURES_OK).</summary>
    void SetFeatures(ulong features);

    /// <summary>The driver set DRIVER_OK: the queues are live.</summary>
    void Ready(IReadOnlyList<Virtqueue?> queues);

    /// <summary>Reset (status 0) or the queues went away: forget everything the driver told.</summary>
    void Reset();

    /// <summary>Queue <paramref name="q"/> has new available chains (the notify import; never block for long).</summary>
    void Notify(Virtqueue q);

    /// <summary>Why a snapshot cannot be taken now (resources the host would lose), or "".</summary>
    string Blocker();

    /// <summary>The part of <see cref="Blocker"/> that lasts while a guest program runs, or "".</summary>
    string Held();
}

/// <summary>Counters of the transport (virtio.ts VirtioStats).</summary>
public sealed class VirtioStats
{
    /// <summary>wasm_driver_virtio_notify calls.</summary>
    public long Notifies;
    /// <summary>Chains returned to the used rings.</summary>
    public long Pushes;
    /// <summary>Interrupts raised.</summary>
    public long Interrupts;
}

/// <summary>The transport: the imports, each device's status, features, queues and interrupt status (virtio.ts VirtioHost).</summary>
internal sealed class VirtioHost
{
    internal const ulong FVersion1 = 1UL << 32;
    const int StatusDriverOk = 4;
    const int StatusNeedsReset = 0x40;
    const int IntVring = 1, IntConfig = 2;

    sealed class Slot(IVirtioDeviceModel model)
    {
        public readonly IVirtioDeviceModel Model = model;
        public int Status;
        public ulong Features;
        public int Isr;
        public Virtqueue?[] Queues = [];
    }

    readonly List<Slot> _devices = [];
    readonly Func<GuestMemory> _memory;
    readonly Action _raise;
    readonly Action<string> _log;
    bool _closed;

    /// <summary>Serializes the transport and its models: the imports, late answers and the exit.</summary>
    internal readonly object Gate = new();

    public VirtioHost(Func<GuestMemory> memory, Action raise, Action<string> log)
    {
        _memory = memory;
        _raise = raise;
        _log = log;
    }

    /// <summary>The kernel asked for device 0 (it has kwvirtio).</summary>
    public bool Probed { get; private set; }

    public VirtioStats Stats { get; } = new();

    public bool Enabled => _devices.Count > 0;

    /// <summary>Adds a device; its number is the order of addition. Only before the kernel probes.</summary>
    public int Add(IVirtioDeviceModel model)
    {
        _devices.Add(new Slot(model));
        return _devices.Count - 1;
    }

    /// <summary>The model's configuration changed: tell the driver (config interrupt).</summary>
    public void ConfigChanged(IVirtioDeviceModel model)
    {
        lock (Gate)
        {
            Slot? d = _devices.Find(s => s.Model == model);
            if (d is null || (d.Status & StatusDriverOk) == 0 || _closed) return;
            d.Isr |= IntConfig;
            Stats.Interrupts++;
        }
        _raise();
    }

    Slot? At(int dev) => (uint)dev < (uint)_devices.Count ? _devices[dev] : null;

    static void DropQueues(Slot d)
    {
        foreach (Virtqueue? q in d.Queues) if (q is not null) q.Alive = false;
        d.Queues = [];
    }

    void ResetSlot(Slot d)
    {
        d.Status = 0;
        d.Features = 0;
        d.Isr = 0;
        DropQueues(d);
        try
        {
            d.Model.Reset();
        }
        catch (Exception e)
        {
            _log($"[virtio] reset: {e.Message}");
        }
    }

    void Pushed(Slot d, Virtqueue q)
    {
        Stats.Pushes++;
        if (q.NoInterrupt()) return;
        d.Isr |= IntVring;
        Stats.Interrupts++;
        _raise();
    }

    /// <summary>A model failed on a queue (a malformed chain): the device needs a reset.</summary>
    void Broken(Slot d, Exception e)
    {
        _log($"[virtio] device {d.Model.DeviceId}: {e.Message}; the device stops");
        d.Status |= StatusNeedsReset;
        DropQueues(d);
    }

    /// <summary>Runs a late answer of a model under the lock: nothing once the kernel has exited.</summary>
    internal void Later(Action action)
    {
        lock (Gate)
        {
            if (_closed) return;
            action();
        }
        RunAfter();
    }

    readonly List<Action> _after = [];

    /// <summary>Work a model hands out of the lock (it calls this under <see cref="Gate"/>): run once the lock is released.</summary>
    internal void AfterUnlock(Action action) => _after.Add(action);

    void RunAfter()
    {
        Action[] run;
        lock (Gate)
        {
            if (_after.Count == 0) return;
            run = [.. _after];
            _after.Clear();
        }
        foreach (Action a in run) a();
    }

    /// <summary>A queue's device failed while answering late (the model calls it under the lock).</summary>
    internal void Fail(Virtqueue q, Exception e)
    {
        foreach (Slot d in _devices)
        {
            if (Array.IndexOf(d.Queues, q) >= 0)
            {
                Broken(d, e);
                return;
            }
        }
    }

    static long Ptr(in Value v) => v.Type == Wacs.Core.Types.Defs.ValType.I64 ? v.Data.Int64 : (uint)v.Data.Int32;

    static ulong U64(in Value v) => v.Type == Wacs.Core.Types.Defs.ValType.I64 ? (ulong)v.Data.Int64 : (uint)v.Data.Int32;

    internal void Register(HostImports imports)
    {
        const string U = "unkernel";
        imports.Add(U, "wasm_driver_virtio_init", (a, r) =>
        {
            lock (Gate)
            {
                Probed = true;
                r[0] = new Value(At(a[0].Data.Int32)?.Model.DeviceId ?? 0);
            }
        });
        imports.Add(U, "wasm_driver_virtio_features", (a, r) =>
        {
            lock (Gate)
            {
                Slot? d = At(a[0].Data.Int32);
                r[0] = new Value((long)(d is null ? 0 : d.Model.Features() | FVersion1));
            }
        });
        imports.Add(U, "wasm_driver_virtio_set_features", (a, r) =>
        {
            lock (Gate)
            {
                Slot? d = At(a[0].Data.Int32);
                if (d is null)
                {
                    r[0] = new Value(-19);
                    return;
                }
                ulong offered = d.Model.Features() | FVersion1, f = U64(a[1]);
                if ((f & ~offered) != 0)
                {
                    r[0] = new Value(-22);
                    return;
                }
                d.Features = f;
                d.Model.SetFeatures(f);
                r[0] = new Value(0);
            }
        });
        imports.Add(U, "wasm_driver_virtio_config", (a, _) =>
        {
            lock (Gate)
            {
                Slot? d = At(a[0].Data.Int32);
                int off = a[1].Data.Int32;
                long at = Ptr(a[2]);
                int n = a[3].Data.Int32;
                bool write = a[4].Data.Int32 != 0;
                if (d is null || n < 0 || off < 0) return;
                GuestMemory mem = _memory();
                if (write)
                {
                    d.Model.ConfigWrite(off, mem.Span(at, n));
                    return;
                }
                byte[] cfg = d.Model.Config();
                Span<byte> dst = mem.Span(at, n);
                dst.Clear();
                if (off < cfg.Length) cfg.AsSpan(off, Math.Min(n, cfg.Length - off)).CopyTo(dst);
            }
        });
        imports.Add(U, "wasm_driver_virtio_status", (a, _) =>
        {
            lock (Gate)
            {
                Slot? d = At(a[0].Data.Int32);
                if (d is null) return;
                int status = a[1].Data.Int32 & 0xff;
                if (status == 0) ResetSlot(d);
                else
                {
                    int was = d.Status;
                    d.Status = status;
                    if ((status & StatusDriverOk) != 0 && (was & StatusDriverOk) == 0) d.Model.Ready(d.Queues);
                }
            }
            RunAfter();
        });
        imports.Add(U, "wasm_driver_virtio_queue_max", (a, r) =>
        {
            lock (Gate)
            {
                Slot? d = At(a[0].Data.Int32);
                int i = a[1].Data.Int32;
                r[0] = new Value(d is not null && (uint)i < (uint)d.Model.QueueSizes.Count ? d.Model.QueueSizes[i] : 0);
            }
        });
        imports.Add(U, "wasm_driver_virtio_queue_set", (a, r) =>
        {
            lock (Gate) r[0] = new Value(QueueSet(At(a[0].Data.Int32), a[1].Data.Int32, a[2].Data.Int32, Ptr(a[3]), Ptr(a[4]), Ptr(a[5])));
        });
        imports.Add(U, "wasm_driver_virtio_notify", (a, _) =>
        {
            lock (Gate)
            {
                Stats.Notifies++;
                Slot? d = At(a[0].Data.Int32);
                int i = a[1].Data.Int32;
                Virtqueue? q = d is not null && (uint)i < (uint)d.Queues.Length ? d.Queues[i] : null;
                if (d is null || q is null) return;
                try
                {
                    d.Model.Notify(q);
                }
                catch (Exception e) when (e is VirtioException or ArgumentOutOfRangeException)
                {
                    Broken(d, e);
                }
            }
            RunAfter();
        });
        imports.Add(U, "wasm_driver_virtio_interrupt", (a, r) =>
        {
            lock (Gate)
            {
                Slot? d = At(a[0].Data.Int32);
                int isr = d?.Isr ?? 0;
                if (d is not null) d.Isr = 0;
                r[0] = new Value(isr);
            }
        });
    }

    int QueueSet(Slot? d, int i, int n, long desc, long avail, long used)
    {
        if (d is null || (uint)i >= (uint)d.Model.QueueSizes.Count) return -2;
        if (d.Queues.Length < d.Model.QueueSizes.Count) Array.Resize(ref d.Queues, d.Model.QueueSizes.Count);
        if (d.Queues[i] is { } old) old.Alive = false;
        if (n == 0)
        {
            d.Queues[i] = null;
            return 0;
        }
        GuestMemory mem = _memory();
        if (!QueueFits(d, i, n, desc, avail, used, mem.Length)) return -22;
        d.Queues[i] = new Virtqueue(i, n, desc, avail, used, mem, q => Pushed(d, q));
        return 0;
    }

    /// <summary>A queue the device takes: its size a power of two within the device's, its rings aligned and inside guest memory.</summary>
    static bool QueueFits(Slot d, int i, int n, long desc, long avail, long used, long size) =>
        n > 0 && n <= d.Model.QueueSizes[i] && (n & (n - 1)) == 0
        && desc >= 0 && avail >= 0 && used >= 0 && desc <= size - 16L * n && avail <= size - 6 - 2L * n && used <= size - 6 - 8L * n
        && (avail & 1) == 0 && (used & 3) == 0;

    /// <summary>Why a snapshot cannot be taken now, or "".</summary>
    public string Blocker()
    {
        lock (Gate) return string.Join(", ", _devices.Select(d => d.Model.Blocker()).Where(s => s.Length > 0));
    }

    /// <summary>State only the host holds while a guest program runs: a snapshot is refused before the guest parks.</summary>
    public string Held()
    {
        lock (Gate) return string.Join(", ", _devices.Select(d => d.Model.Held()).Where(s => s.Length > 0));
    }

    /// <summary>Each device's transport state (the models keep nothing a snapshot needs while <see cref="Blocker"/> is "").</summary>
    public JsonArray SaveState()
    {
        lock (Gate)
        {
            var a = new JsonArray();
            foreach (Slot d in _devices)
            {
                var queues = new JsonArray();
                foreach (Virtqueue? q in d.Queues) queues.Add(q?.SaveState());
                a.Add(new JsonObject
                {
                    ["status"] = d.Status,
                    ["features"] = d.Features.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["isr"] = d.Isr,
                    ["queues"] = queues,
                });
            }
            return a;
        }
    }

    /// <summary>A restored snapshot: the kernel does not set its queues up again.</summary>
    public void RestoreState(JsonArray s)
    {
        lock (Gate)
        {
            Probed = true;
            GuestMemory mem = _memory();
            for (int i = 0; i < s.Count && i < _devices.Count; i++)
            {
                if (s[i] is not JsonObject t) continue;
                Slot d = _devices[i];
                d.Status = DeviceJson.Int(t["status"]);
                d.Features = ulong.TryParse((string?)t["features"], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ulong f) ? f : 0;
                d.Isr = DeviceJson.Int(t["isr"]);
                d.Model.SetFeatures(d.Features);
                var queues = new Virtqueue?[d.Model.QueueSizes.Count];
                if (t["queues"] is JsonArray qs)
                {
                    for (int qi = 0; qi < qs.Count && qi < queues.Length; qi++)
                    {
                        if (qs[qi] is not JsonObject q) continue;
                        int num = DeviceJson.Int(q["num"]);
                        long desc = DeviceJson.Long(q["desc"]), avail = DeviceJson.Long(q["avail"]), used = DeviceJson.Long(q["used"]);
                        // A snapshot is input: its queues pass the checks the guest's own setup does.
                        if (!QueueFits(d, qi, num, desc, avail, used, mem.Length))
                            throw new InvalidDataException($"snapshot: virtio device {i} queue {qi} does not fit guest memory");
                        var vq = new Virtqueue(qi, num, desc, avail, used, mem, x => Pushed(d, x))
                        {
                            LastAvail = DeviceJson.Int(q["lastAvail"]),
                        };
                        queues[qi] = vq;
                    }
                }
                d.Queues = queues;
                if ((d.Status & StatusDriverOk) != 0) d.Model.Ready(d.Queues);
            }
        }
        RunAfter();
    }

    /// <summary>The kernel exited: every queue is dropped, late answers are ignored.</summary>
    public void Close()
    {
        lock (Gate)
        {
            _closed = true;
            foreach (Slot d in _devices) DropQueues(d);
        }
        RunAfter();
    }
}
