// Port of the snapshot half of js/core/kernel.ts (Kernel.snapshot(),
// snapshotPoint(), holdForCommit(), loadSnapshot(), saveDevices(),
// restoreDevices(), and boot()'s restore checks).
//
// The handshake: the host raises WASM_IRQ_SNAPSHOT (and WASM_IRQ_DROP_CACHES);
// kwparkd parks every task (arch/wasm/kernel/park.c) and, at the consistent
// point, calls wasm_snapshot_point(0, blocker, free_map, free_bits), during
// which the host copies the memory; a failed cycle calls it with the errno and
// the task that did not park. The host answers 0 and every task resumes on a
// fresh stack, or the kernel stops there. A restored snapshot enters at the
// export kw_resume instead of _start.
//
// JavaScript suspends that import on a promise for snapshot({ commit }); here
// the import runs on a kernel stack's own thread, which simply blocks while
// the commit (and a hold) runs, every other task parked.
using System.Diagnostics;
using System.Text.Json.Nodes;
using Wacs.Core.Runtime;

namespace Computerwelt.Unkernel;

public sealed partial class Kernel
{
    /// <summary>Park every task and call wasm_snapshot_point (SnapshotAsync).</summary>
    internal const int IrqSnapshot = 8;
    /// <summary>With IrqSnapshot: sync and drop the file caches before that snapshot.</summary>
    internal const int IrqDropCaches = 11;
    const int Ebusy = 16;

    /// <summary>A SnapshotAsync waiting for the kernel's consistent point.</summary>
    sealed class SnapshotWaiter(SnapshotOptions options, CancellationToken cancellation)
    {
        public readonly SnapshotOptions Options = options;
        public readonly CancellationToken Cancellation = cancellation;
        /// <summary>The IRQ bits that ask for it (with IrqDropCaches or not), raised again for a retry.</summary>
        public int Bits;
        /// <summary>Snapshot points refused so far for host queues (<see cref="SnapshotLimits.BusyRetries"/>).</summary>
        public int Retries;
        public readonly TaskCompletionSource<KernelSnapshot> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Stop => Options.Stop || Options.Commit is not null;
    }

    readonly object _snapshotLock = new();
    SnapshotWaiter? _snapshotWaiter;
    volatile bool _snapshotHeld;
    Task? _snapshotSettled;

    /// <summary>The snapshot in progress, until it settles; null without one (a mount waits for it).</summary>
    internal Task? SnapshotInProgress => Volatile.Read(ref _snapshotSettled) is { IsCompleted: false } t ? t : null;

    /// <summary>Cancelled at the exit: a held commit's (or hold's) token.</summary>
    readonly CancellationTokenSource _exitCts = new();
    bool _canResume;

    /// <summary>Resumed from a snapshot (<see cref="KernelOptions.Restore"/>).</summary>
    public bool Restored { get; private set; }

    /// <summary>
    /// Called with each snapshot at its consistent point, before a commit or
    /// the result: where a host component adds its own state (a device's
    /// entry in <see cref="KernelSnapshot.Devices"/>). Runs on the kernel's thread,
    /// every task parked.
    /// </summary>
    internal Action<KernelSnapshot>? OnSnapshot;

    /// <summary>
    /// Called on a restore once the snapshot's memory is in and before the
    /// kernel runs: where a host component takes back what it saved (host
    /// file systems: their sessions, and the vsock connections the kernel is
    /// to keep, VsockDevice.Keep).
    /// </summary>
    internal Action<KernelSnapshot>? OnRestore;

    /// <summary>
    /// Saves the machine: the kernel parks every task and, at the point where
    /// all of its state is in memory, the host copies the memory (leaving out
    /// the free pages) and seals the disks (their content at that point is
    /// what the snapshot records; disks are not copied). Without
    /// <see cref="SnapshotOptions.Stop"/> the guest keeps running, and its
    /// next write to a disk makes the snapshot unrestorable with that disk
    /// (a fork of it is not affected: <see cref="KernelSnapshot.ForkDisks"/>).
    /// Fails if a task does not park within 2 s (the error names it), if I/O
    /// is still in flight at the snapshot point after
    /// <see cref="SnapshotLimits.BusyRetries"/> more tries (the guest runs on
    /// in between), or if a disk cannot be part of a snapshot. vsock
    /// connections do not survive a restore (the guest's get reset).
    /// </summary>
    /// <param name="options">Stop, commit, hold, drop caches.</param>
    /// <param name="cancellationToken">Gives the request up while the kernel has not reached its consistent point.</param>
    public Task<KernelSnapshot> SnapshotAsync(SnapshotOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new SnapshotOptions();
        if (_irqAddr < 0 || _result is not null) return Task.FromException<KernelSnapshot>(new SnapshotException("snapshot: the kernel is not running"));
        if (options.Hold is not null && options.Commit is null) return Task.FromException<KernelSnapshot>(new ArgumentException("snapshot: hold needs commit", nameof(options)));
        if (!_canResume) return Task.FromException<KernelSnapshot>(new SnapshotException("snapshot: this kernel cannot resume one (no kw_resume)"));
        // State only a device's host holds (virtio-gpu resources and 3D contexts) while a guest program
        // runs: refused at once, as the snapshot point would, instead of after parking the guest.
        if (Virtio?.Held() is { Length: > 0 } held)
            return Task.FromException<KernelSnapshot>(new SnapshotException($"snapshot: {held} in flight (a program holds them)"));
        if (_mountTable?.WaitingMount() is { } mounting)
            return Task.FromException<KernelSnapshot>(new SnapshotException($"snapshot: {mounting} is being mounted") { InFlight = true });
        for (int i = 0; i < Block.Disks.Count; i++)
        {
            string why = "";
            if (Block.Disks[i] is not ISnapshotDisk d) why = "it does not support snapshots";
            else
            {
                try
                {
                    d.SnapshotState();
                }
                catch (InvalidOperationException e)
                {
                    why = e.Message;
                }
            }
            if (why.Length > 0) return Task.FromException<KernelSnapshot>(new SnapshotException($"snapshot: disk {SnapshotChecks.DiskName(i)}: {why}"));
        }
        var w = new SnapshotWaiter(options, cancellationToken);
        // Both bits at once: the kernel takes them together (one it does not know is ignored).
        w.Bits = 1 << IrqSnapshot | ((options.DropCaches ?? w.Stop) ? 1 << IrqDropCaches : 0);
        lock (_snapshotLock)
        {
            if (_snapshotWaiter is not null || _snapshotHeld) return Task.FromException<KernelSnapshot>(new SnapshotException("snapshot: one is in progress"));
            _snapshotWaiter = w;
            Volatile.Write(ref _snapshotSettled, w.Done.Task);
        }
        if (cancellationToken.CanBeCanceled)
        {
            // Given up before the consistent point: the kernel's call then finds
            // no waiter and answers EBUSY, and every task resumes.
            cancellationToken.Register(() => GiveUpSnapshot(w));
        }
        AskForSnapshot(w);
        return w.Done.Task;
    }

    void AskForSnapshot(SnapshotWaiter w)
    {
        if (_result is null) Memory.OrU32(_irqAddr, w.Bits);
        Wake();
    }

    /// <summary>The request was cancelled: gives it up unless the kernel is at its consistent point.</summary>
    void GiveUpSnapshot(SnapshotWaiter w)
    {
        lock (_snapshotLock)
        {
            if (_snapshotWaiter != w) return;
            _snapshotWaiter = null;
        }
        w.Done.TrySetCanceled(w.Cancellation);
    }

    /// <summary>
    /// The snapshot point was busy with what the host has queued: the kernel resumes every task and
    /// takes it, and the same request, still in progress, is raised again a moment later.
    /// </summary>
    void RetrySnapshot(SnapshotWaiter w)
    {
        w.Retries++;
        lock (_snapshotLock) _snapshotWaiter = w;
        // While the point had the waiter, a cancellation or the exit found none to end.
        if (w.Cancellation.IsCancellationRequested) GiveUpSnapshot(w);
        if (_result is { } ended) SnapshotOnExit(ended);
        _ = Task.Delay(SnapshotLimits.BusyRetryDelay, CancellationToken.None).ContinueWith(_ =>
        {
            lock (_snapshotLock)
                if (_snapshotWaiter != w) return;
            AskForSnapshot(w);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>The exit: a snapshot asked for that never reached its consistent point fails, a held commit is told.</summary>
    void SnapshotOnExit(ExitResult res)
    {
        SnapshotWaiter? w;
        lock (_snapshotLock)
        {
            w = _snapshotWaiter;
            _snapshotWaiter = null;
        }
        w?.Done.TrySetException(new SnapshotException($"snapshot: the kernel ended before its consistent point ({res.Reason})"));
        try
        {
            _exitCts.Cancel();
        }
        catch (AggregateException)
        {
        }
    }

    static long Ptr(in Value v) => v.Type == Wacs.Core.Types.Defs.ValType.I64 ? v.Data.Int64 : (uint)v.Data.Int32;

    void RegisterSnapshotImport() =>
        _imports.Add("unkernel", "wasm_snapshot_point", (a, r) =>
            r[0] = new Value(SnapshotPoint(a[0].Data.Int32, Ptr(a[1]), Ptr(a[2]), Ptr(a[3]))));

    /// <summary>
    /// wasm_snapshot_point: the end of a snapshot cycle. On the kernel's
    /// thread, every other task parked; a commit holds the kernel here.
    /// </summary>
    int SnapshotPoint(int result, long blocker, long freeMap, long freeBits)
    {
        SnapshotWaiter? w;
        lock (_snapshotLock)
        {
            w = _snapshotWaiter;
            _snapshotWaiter = null;
        }
        if (w is null) return -Ebusy;
        string who = blocker != 0 ? Memory.CString(blocker, 64) : "";
        if (result != 0)
        {
            w.Done.TrySetException(new SnapshotException($"snapshot: errno {-result}{(who.Length > 0 && who != "-" ? $", {who} did not park" : "")}"));
            return 0;
        }
        string busy = string.Join(", ", new[] { NetDev.Blocker(), VsockDev.Blocker(), Virtio?.Blocker() ?? "" }.Where(s => s.Length > 0));
        if (busy.Length > 0)
        {
            // Not for state a guest program holds on a device, which lasts while it runs.
            if (w.Retries < SnapshotLimits.BusyRetries && Virtio?.Held() is not { Length: > 0 })
            {
                RetrySnapshot(w);
                return -Ebusy;
            }
            w.Done.TrySetException(new SnapshotException($"snapshot: {busy} in flight") { InFlight = true });
            return -Ebusy;
        }
        // The memory first: a copy that cannot be allocated refuses the snapshot before any disk is sealed.
        SnapshotMemory memory;
        long freeBytes;
        try
        {
            ReadOnlySpan<byte> free = freeBits > 0 ? Memory.Span(freeMap, (int)((freeBits + 7) / 8)) : default;
            memory = SnapshotMemory.Capture(Memory, free, freeBits, out freeBytes);
        }
        catch (OutOfMemoryException e)
        {
            w.Done.TrySetException(new SnapshotException($"snapshot: the memory could not be copied ({e.Message})", e));
            return -Ebusy;
        }
        // The disks' content at this point (no request in flight) becomes
        // durable; their next writes start a new generation.
        var disks = new DiskSnapshotState[Block.Disks.Count];
        var contents = new IBlockDevice?[disks.Length];
        var readOnly = new bool[disks.Length];
        for (int i = 0; i < disks.Length; i++)
        {
            try
            {
                DiskSnapshotSeal seal = ((ISnapshotDisk)Block.Disks[i]).SnapshotSeal();
                disks[i] = seal.State;
                contents[i] = seal.Content;
                readOnly[i] = Block.Disks[i].ReadOnly;
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or InvalidCastException)
            {
                w.Done.TrySetException(new SnapshotException($"snapshot: disk {SnapshotChecks.DiskName(i)}: {e.Message}", e));
                return -Ebusy;
            }
        }
        var snap = new KernelSnapshot(Fingerprint, _cpuCount, _module?.IsMemory64 ?? false, memory, freeBytes, Wasi.MonotonicMs, Console.Size,
            Console.PendingInput(), disks, SaveDevices(), contents, readOnly);
        // The detachable sessions open now (upstream KernelInstance's onSnapshot):
        // the restored guest keeps them through its connection reset.
        foreach (TtySessionSnapshot t in Kwtty.DetachableSessions(Vsock)) snap.Ttys.Add(t);
        // kwemu's compiled code: every CPU is out of kw_run, so no slot changes under this.
        if (_opts.Jit)
        {
            KernelCpu[] cpus = CpusSnapshot();
            var jit = new KeyValuePair<int, byte[]>[]?[_cpuCount];
            foreach (KernelCpu c in cpus) if (c.Index < jit.Length) jit[c.Index] = c.Jit.Slots();
            snap.JitSlots = jit;
        }
        try
        {
            OnSnapshot?.Invoke(snap);
        }
        catch (Exception e)
        {
            Log("[host] snapshot: a host component failed to add its state: " + e.Message);
        }
        if (w.Options.Commit is not null) return HoldForCommit(w, snap);
        w.Done.TrySetResult(snap);
        if (!w.Stop) return 0;
        // Upstream answers 0 and the kernel ends at its next suspension point;
        // here the stack unwinds at once, so not even kwparkd's resume runs
        // after the copy.
        Stop("stopped after a snapshot");
        throw new StackDroppedException();
    }

    /// <summary>
    /// A snapshot with a commit, at the consistent point: run the commit (and
    /// a hold), blocking this kernel stack. Committed: stop here for good.
    /// Not committed: answer 0, and the kernel resumes every task as after a
    /// snapshot without stop. Host events meanwhile only queue or set IRQ bits.
    /// </summary>
    int HoldForCommit(SnapshotWaiter w, KernelSnapshot snap)
    {
        _snapshotHeld = true;
        long heldWall = DateTime.UtcNow.Ticks, heldMono = Stopwatch.GetTimestamp();
        TimeSpan limit = w.Options.CommitTimeout;
        bool timedOut = false;
        using (var given = CancellationTokenSource.CreateLinkedTokenSource(_exitCts.Token))
        {
            try
            {
                Task commit = Task.Run(() => w.Options.Commit!(snap, given.Token), CancellationToken.None);
                if (!commit.Wait(limit < TimeSpan.Zero ? TimeSpan.Zero : limit, CancellationToken.None) && !commit.IsCompleted)
                {
                    timedOut = true;
                    given.Cancel();
                    throw new TimeoutException($"the commit did not finish within {(long)limit.TotalMilliseconds} ms");
                }
                commit.GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                if (!given.IsCancellationRequested) given.Cancel();
                LeaveHold(heldWall, heldMono);
                Exception cause = e is AggregateException { InnerException: { } inner } ? inner : e;
                ExitResult? ended = _result;
                w.Done.TrySetException(new SnapshotCommitException(
                    $"snapshot: not committed ({cause.Message}); {(ended is not null ? $"the kernel has ended ({ended.Reason})" : "the kernel runs on")}", timedOut, cause));
                if (ended is not null) throw new StackDroppedException();
                return 0;
            }
        }
        if (w.Options.Hold is { } hold && _result is null)
        {
            SnapshotHoldDecision how;
            using var held = CancellationTokenSource.CreateLinkedTokenSource(_exitCts.Token);
            try
            {
                Task<SnapshotHoldDecision> t = Task.Run(() => hold(snap, held.Token), CancellationToken.None);
                // The kernel's end decides too ("ended").
                Task.WaitAny([t, Exited], CancellationToken.None);
                how = t.IsCompletedSuccessfully ? t.Result : SnapshotHoldDecision.Stop;
                if (t.IsFaulted) Log($"[host] snapshot: the hold failed ({t.Exception?.InnerException?.Message}); stopping at the snapshot");
            }
            catch (Exception e) when (e is AggregateException or InvalidOperationException)
            {
                Log($"[host] snapshot: the hold failed ({e.Message}); stopping at the snapshot");
                how = SnapshotHoldDecision.Stop;
            }
            if (how == SnapshotHoldDecision.Continue && _result is null)
            {
                LeaveHold(heldWall, heldMono);
                w.Done.TrySetResult(snap);
                return 0;
            }
        }
        _snapshotHeld = false;
        Stop("stopped after a snapshot");
        w.Done.TrySetResult(snap);
        throw new StackDroppedException();
    }

    /// <summary>
    /// The kernel goes on from a snapshot point where it waited: its clocks
    /// have advanced by the wait, and by however much more the host's wall
    /// clock moved than its monotonic one, so the guest's wall clock stays right.
    /// </summary>
    void LeaveHold(long heldWall, long heldMono)
    {
        _snapshotHeld = false;
        double lag = TimeSpan.FromTicks(DateTime.UtcNow.Ticks - heldWall).TotalMilliseconds - Stopwatch.GetElapsedTime(heldMono).TotalMilliseconds;
        if (lag > SnapshotLimits.HoldClockLagMs && _result is null)
        {
            Wasi.MonoOffsetMs += lag;
            Log($"[host] snapshot: the host's monotonic clock fell {lag / 1000:F1} s behind its wall clock while the kernel waited; the guest's moves on by that");
        }
    }

    /// <summary>Whether this machine has a device of a kind a snapshot records (devicesPresent()).</summary>
    bool DevicePresent(string kind) => kind switch
    {
        "vsock" => VsockDev.Enabled,
        "network" => NetDev.Enabled,
        "display" => Display is { FramebufferEnabled: true },
        "gpu" => Gpu is not null,
        _ => false,
    };

    /// <summary>The host side of each configured device, at the snapshot point (null: its driver had not started).</summary>
    JsonObject SaveDevices()
    {
        var d = new JsonObject();
        if (VsockDev.Enabled) d["vsock"] = VsockDev.SaveState();
        if (NetDev.Enabled) d["network"] = NetDev.SaveState();
        if (Display is { FramebufferEnabled: true }) d["display"] = Display.SaveState();
        if (Gpu is not null) d["gpu"] = Virtio!.Probed ? Devices.VirtioGpu.SaveState(Virtio) : null;
        if (Input is not null) d["input"] = Input.SaveState();
        return d;
    }

    /// <summary>Gives each device's host side the state the kernel told the old one; the restored kernel does not tell it again.</summary>
    void RestoreDevices(JsonObject d)
    {
        if (d["vsock"] is JsonObject v) VsockDev.RestoreState(v);
        if (d["network"] is JsonObject n) NetDev.RestoreState(n);
        if (d["display"] is JsonObject disp) Display?.RestoreState(disp);
        if (d["input"] is JsonObject inp) Input?.RestoreState(inp);
        if (d["gpu"] is JsonObject gpu && gpu["transport"] is JsonArray transport) Virtio?.RestoreState(transport);
    }

    /// <summary>Takes over a detachable pty session as a snapshot recorded it (<see cref="KernelSnapshot.Ttys"/>).</summary>
    public Task<GuestPty> AttachPtyAsync(TtySessionSnapshot session, GuestAttachOptions? options = null, CancellationToken cancellationToken = default) =>
        Kwtty.AttachPtyAsync(Vsock, session, options, cancellationToken);

    /// <summary>boot()'s checks of KernelOptions.Restore, before anything is allocated.</summary>
    void CheckRestore(KernelSnapshot s, KernelModule kmod)
    {
        if (s.Memory64 != kmod.IsMemory64)
            throw new SnapshotException(s.Memory64 ? "snapshot: it is of the wasm64 kernel; this one is the 32-bit kernel" : "snapshot: it is of the 32-bit kernel; this one is the wasm64 kernel");
        string? why = SnapshotChecks.CpuMismatch(s, _cpuCount)
            ?? SnapshotChecks.DiskMismatch(s.Disks, Block.Disks)
            ?? SnapshotChecks.DeviceMismatch(s.Devices, DevicePresent)
            ?? NetDev.Mismatch(s.Devices)
            ?? InputMismatch(s.Devices);
        if (why is not null) throw new SnapshotException("snapshot: " + why);
    }

    /// <summary>
    /// Upstream's input comes only with a display, so its device check leaves input out; here
    /// input can be given alone (<see cref="KernelOptions.Input"/>), and the restored kernel has
    /// kwinput exactly when the snapshot's had, so its presence must match too.
    /// </summary>
    string? InputMismatch(JsonObject saved)
    {
        bool had = saved.ContainsKey("input");
        if (had && Input is null) return "the snapshot has an input device, which this machine is not given";
        if (!had && Input is not null) return "the snapshot has no input device, but this machine is given one";
        return null;
    }

    /// <summary>Puts a snapshot into the fresh instance's memory (loadSnapshot), before kw_resume runs.</summary>
    void LoadSnapshot(KernelSnapshot s, long kernelEnd)
    {
        if (!_canResume) throw new SnapshotException("snapshot: this kernel cannot resume one (no kw_resume)");
        if (s.Fingerprint != Fingerprint)
            throw new SnapshotException($"snapshot: saved by another kernel build (\"{s.Fingerprint}\", this one is \"{Fingerprint}\")");
        // Overwrites the data segments that instantiation applied; the
        // kernel then enters at kw_resume, never at _start.
        s.Memory.RestoreInto(Memory, kernelEnd, onTemplate: Mapping is not null);
        // Requests raised before the snapshot are gone; a console of another
        // size makes hvc_wasm read the new one.
        bool resized = Console.Size != 0 && Console.Size != s.ConsoleSize;
        Memory.SetU32(_irqAddr, resized ? 1u << IrqConsole : 0);
        if (Console.Size == 0) Console.Size = s.ConsoleSize;
        Wasi.MonoOffsetMs = s.MonotonicMs - (Wasi.MonotonicMs - Wasi.MonoOffsetMs);
        RestoreDevices(s.Devices);
        OnRestore?.Invoke(s);
        Restored = true;
    }

    /// <summary>
    /// <paramref name="count"/> kernels resumed from <paramref name="snapshot"/>
    /// (not booted yet), each with disks of its own
    /// (<see cref="KernelSnapshot.ForkDisks"/>) and its own copy of the memory,
    /// otherwise built from <paramref name="options"/>. They share nothing
    /// mutable, and go their own ways from the snapshot point.
    /// </summary>
    public static Kernel[] Fork(KernelSnapshot snapshot, int count, KernelOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        var kernels = new Kernel[count];
        KernelOptions o = options ?? new KernelOptions();
        for (int i = 0; i < count; i++) kernels[i] = new Kernel(o with { Restore = snapshot, Disks = snapshot.ForkDisks() });
        return kernels;
    }
}
