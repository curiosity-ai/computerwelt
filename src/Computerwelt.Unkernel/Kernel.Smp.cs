// Port of js/core/kernel.ts (startCpu, the SMP imports) and js/core/cpu.ts
// (runCpu): the CPUs of an SMP kernel, and the guest memory they share.
//
// Each CPU is another instance of the same module on the same shared memory,
// as upstream: CPU 0's instance is the one every device is served on; another
// CPU's imports are only what any CPU needs (task switching, the clocks,
// randomness, console output, panic text, exit, kwemu's JIT into its own
// table), and any other import ends the session. Upstream runs a CPU in a
// worker thread whose tasks are JSPI stacks; here a CPU is a WasmRuntime of
// its own (its execution contexts, globals such as __stack_pointer, compiled
// code bound to its instance) whose tasks are threads (KernelStack), exactly
// one of them running at a time, as on CPU 0. So up to N kernel threads run
// at once. A secondary CPU idles in memory.atomic.wait32 on its word of
// pending interrupts (KernelWaits); CPU 0 idles in poll_oneoff, which another
// CPU's IPI (bits in wasm_host_irqs, then a notify) ends.
//
// Upstream ends a session by terminating the CPU threads. A managed thread
// cannot be terminated: the exit drops every parked stack (their Park
// throws), wakes every wait (it throws), and asks each CPU's running code to
// stop at its next loop header (StackGuard), so every thread unwinds.
using System.Diagnostics;
using Computerwelt.WebAssembly.Compiler;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;
using WasmModule = Wacs.Core.Module;

namespace Computerwelt.Unkernel;

/// <summary>One CPU of a kernel: its instance of the module, and the stacks of the tasks it runs.</summary>
internal sealed class KernelCpu(int index, JitHost jit)
{
    public readonly int Index = index;
    public WasmRuntime Runtime = null!;
    public ModuleInstance Instance = null!;

    /// <summary>The compiled code's view of <see cref="Instance"/> (null while it is interpreted).</summary>
    public Computerwelt.WebAssembly.Compiler.WasmInstanceData? Data =>
        s_noActiveFrames ? null : Instance?.Compiler as Computerwelt.WebAssembly.Compiler.WasmInstanceData;

    /// <summary>COMPUTERWELT_NO_ACTIVE_FRAMES=1: the stacks do not declare their turns (for measuring ActiveFrames).</summary>
    static readonly bool s_noActiveFrames = Environment.GetEnvironmentVariable("COMPUTERWELT_NO_ACTIVE_FRAMES") == "1";
    public FuncAddr RetFromFork;
    /// <summary>kwemu's JIT on this CPU: modules compiled into this instance's table.</summary>
    public readonly JitHost Jit = jit;
    /// <summary>Tasks parked on this CPU, by task.</summary>
    public readonly Dictionary<long, KernelStack> Parked = [];
    /// <summary>Guards <see cref="Parked"/> and <see cref="IdleThreads"/>.</summary>
    public readonly object SwitchLock = new();
    /// <summary>Idle stack threads kept for this CPU's next stack.</summary>
    public readonly Stack<StackThread> IdleThreads = new();
    /// <summary>Asks this CPU's running code to stop (the exit).</summary>
    public StackGuard? Guard;
}

public sealed partial class Kernel
{
    /// <summary>The most CPUs the SMP kernel runs on (cpu.ts MAX_CPUS, NR_CPUS of kw_smp.config).</summary>
    public const int MaxCpus = 16;

    /// <summary>
    /// What each CPU past the first takes of the guest's memory with the smallest code caches: kwemu's
    /// state (KW_CPU_SIZE, 9 MiB), the kernel's own per-CPU data, and room to run in.
    /// </summary>
    public const int KwCpuMiB = MinCodeCacheMiB + 3;

    /// <summary>
    /// The CPUs a kernel of <paramref name="memoryMiB"/> boots on: the kernel with one CPU needs about
    /// 48 MiB, and each further CPU <see cref="KwCpuMiB"/>, or more when the command line asks for larger
    /// code caches (<see cref="KernelOptions.CodeCacheMiB"/>; the kernel's own default is larger only
    /// where memory is plenty). Past it little or nothing is left for programs, or the boot fails
    /// (measured: todo.md), so fewer are started, with the reason.
    /// </summary>
    public static int CpusThatFit(int memoryMiB, int codeCacheMiB = MinCodeCacheMiB) =>
        1 + Math.Max(0, (memoryMiB - 39 - codeCacheMiB) / (codeCacheMiB + KwCpuMiB - MinCodeCacheMiB));

    /// <summary>A secondary CPU cannot serve a kwblk request: kwblk hands it to CPU 0 (block.ts SUBMIT_DEFER).</summary>
    const int SubmitDefer = 2;

    /// <summary>
    /// The most guest memory of a 32-bit kernel (65536 pages, 4 GiB) and of the wasm64
    /// kernel (V8's memory64 limit, 16 GiB, which upstream's hosts have).
    /// </summary>
    public const int MaxMemoryMiB32 = 4096, MaxMemoryMiB64 = 16384;

    /// <summary>
    /// COMPUTERWELT_UNKERNEL_MEMORY=array keeps guest memory in a managed byte[] (at most
    /// 2047 MiB, no copy-on-write forks): the backing before the mapped one, for comparing them.
    /// </summary>
    static readonly bool s_arrayMemory = Environment.GetEnvironmentVariable("COMPUTERWELT_UNKERNEL_MEMORY") == "array";

    /// <summary>Whether guest memory is a managed array (COMPUTERWELT_UNKERNEL_MEMORY=array) rather than a mapping.</summary>
    internal static bool ArrayMemory => s_arrayMemory;

    /// <summary>Every CPU started, CPU 0 first (grows as the kernel brings CPUs up).</summary>
    readonly List<KernelCpu> _cpus;
    readonly object _cpusLock = new();
    readonly object _consoleLock = new();
    KernelWaits? _waits;
    KernelModule? _module;
    MemAddr _memAddr;
    /// <summary>The address of __wasm_init_memory_flag (wasm_init_flag): 0 for a UP kernel.</summary>
    long _initFlag;
    /// <summary>The CPUs offered to the kernel (wasm_cpu_count).</summary>
    int _cpuCount = 1;
    /// <summary>CPUs instantiated ahead of their turn (<see cref="PrestartCpus"/>).</summary>
    readonly Dictionary<int, Task<KernelCpu>> _standby = [];

    /// <summary>The mapped region guest memory lives in (null: a managed array).</summary>
    internal MappedMemory? Mapping { get; private set; }

    /// <summary>The CPUs offered to the kernel (wasm_cpu_count); <see cref="KernelStats.Cpus"/>.</summary>
    internal int CpuCount => _cpuCount;

    /// <summary>kwemu's JIT counters per CPU, CPU 0 first (jitStatsPerCpu).</summary>
    public IReadOnlyList<JitStats> JitPerCpu
    {
        get
        {
            KernelCpu[] cpus = CpusSnapshot();
            var all = new JitStats[cpus.Length];
            for (int i = 0; i < cpus.Length; i++) all[i] = cpus[i].Jit.Stats;
            return all;
        }
    }

    JitStats JitStatsAll()
    {
        KernelCpu[] cpus = CpusSnapshot();
        return cpus.Length == 1 ? JitHost.Stats : JitStats.Sum(JitPerCpu);
    }

    KernelCpu[] CpusSnapshot()
    {
        lock (_cpusLock) return [.. _cpus];
    }

    /// <summary>
    /// The module to run, and the CPUs: more than one runs the SMP kernel (the bundle's patch,
    /// KernelModule.Smp), on at most <see cref="MaxCpus"/>; a kernel that cannot gets one, and
    /// <see cref="KernelStats.CpuLimit"/> says why (kernel.ts's constructor).
    /// </summary>
    KernelModule ChooseModule(KernelModule kmod)
    {
        int asked = _opts.Cpus > 0 ? _opts.Cpus : _opts.Restore?.Cpus ?? 1;
        CpuLimitReason? limit = null;
        int cpus = 1;
        if (asked > 1)
        {
            KernelModule? smp = kmod.Smp;
            if (smp is null)
            {
                limit = CpuLimitReason.KernelNotSmp;
                Log($"[host] this kernel is not SMP: {asked} CPUs asked, it runs on one");
            }
            else if (!_opts.Compile)
            {
                // A CPU's thread stops at the exit only where compiled code checks for
                // interrupts (loop headers); the interpreter does not.
                limit = CpuLimitReason.Unsupported;
                Log("[host] the interpreter cannot run CPU threads (KernelOptions.Compile is off): the kernel runs on one CPU");
            }
            else
            {
                kmod = smp;
                cpus = asked;
                if (asked > MaxCpus)
                {
                    limit = CpuLimitReason.Max;
                    cpus = MaxCpus;
                    Log($"[host] {asked} CPUs asked: the SMP kernel runs on at most {MaxCpus}");
                }
                int cache = CodeCacheOf(_cmdline), fit = CpusThatFit(_opts.MemoryMiB, cache);
                if (_opts.Restore is null && cpus > fit)
                {
                    limit = CpuLimitReason.Memory;
                    cpus = fit;
                    Log($"[host] {asked} CPUs asked: {_opts.MemoryMiB} MiB of memory holds kwemu's state for {fit} (each CPU past the first takes {cache + KwCpuMiB - MinCodeCacheMiB} MiB)");
                }
            }
        }
        _cpuCount = cpus;
        Stats.Cpus = cpus;
        if (limit is { } reason) Stats.CpuLimit = new CpuLimit(asked, reason);
        if (kmod.IsSmp) _waits = new KernelWaits(this);
        return kmod;
    }

    /// <summary>A CPU's runtime: one per instance, all sharing the kernel's waits.</summary>
    WasmRuntime NewCpuRuntime() => new(new RuntimeAttributes
    {
        // The kernel's own stack is in linear memory (__stack_pointer);
        // the engine's frames are the wasm call depth of one task.
        MaxCallStack = 16384,
        // Each instance runs on one thread at a time: its globals are its own
        // (a CPU's __stack_pointer), not shared state behind a lock.
        ShareInstanceStateWithSharedMemory = false,
        ConcurrencyPolicy = (Wacs.Core.Runtime.Concurrency.IConcurrencyPolicy?)_waits ?? new Wacs.Core.Runtime.Concurrency.NotSupportedPolicy(),
    });

    /// <summary>Attaches the IL tier, the exit's interrupt and the JIT host to a CPU's new instance.</summary>
    void AttachCpu(KernelCpu cpu, KernelModule kmod, MemAddr memAddr)
    {
        _memAddr = memAddr;
        if (_opts.Compile)
        {
            // The IL tier (V8Sharp's Liftoff port): functions compile to IL on
            // their first call, which RyuJIT compiles to machine code.
            var engine = WasmEngine.Get(cpu.Runtime);
            engine.Attach(cpu.Instance, kmod.WireBytes, kmod.SharedCode);
            StackGuard guard = cpu.Guard = engine.StackGuard;
            guard.OnInterrupt = () =>
            {
                if (_result is null) return;
                guard.RequestInterrupt();
                throw new StackDroppedException();
            };
        }
        cpu.Jit.Attach(cpu.Runtime, cpu.Instance, memAddr, kmod.JitCacheFor(_wrapMask));
    }

    /// <summary>The exit, on every CPU: waits end and running code stops at its next check.</summary>
    void StopCpus()
    {
        _waits?.Exit();
        foreach (KernelCpu cpu in CpusSnapshot()) cpu.Guard?.RequestInterrupt();
    }

    /// <summary>
    /// The guest's memory: its pages fixed at boot (or the snapshot's), in a mapped region
    /// (MappedMemory) that a restore may take as a copy-on-write view of the snapshot's.
    /// Shared (the SMP kernel's import) when the module asks for it.
    /// </summary>
    MemoryInstance AllocateGuestMemory(KernelModule kmod)
    {
        int mib = _opts.MemoryMiB;
        long bytes = _opts.Restore is { } snap ? snap.MemoryBytes : (long)mib * 1024 * 1024;
        if (bytes <= 0 || bytes % 65536 != 0) throw new ArgumentOutOfRangeException(nameof(KernelOptions.MemoryMiB), mib, "guest memory must be a positive number of MiB");
        int max = kmod.IsMemory64 ? MaxMemoryMiB64 : MaxMemoryMiB32;
        if (bytes > (long)max << 20)
            throw new ArgumentOutOfRangeException(nameof(KernelOptions.MemoryMiB), mib,
                kmod.IsMemory64 ? $"guest memory: at most {max} MiB" : $"guest memory: at most {max} MiB (more needs the wasm64 kernel)");
        long pages = bytes / 65536;
        var type = new MemoryType(new Limits(kmod.IsMemory64 ? AddrType.I64 : AddrType.I32, pages, pages, kmod.IsSharedMemory));
        if (s_arrayMemory)
        {
            if (bytes > Array.MaxLength)
                throw new ArgumentOutOfRangeException(nameof(KernelOptions.MemoryMiB), mib, "guest memory in a managed array (COMPUTERWELT_UNKERNEL_MEMORY=array): at most 2047 MiB");
            return new MemoryInstance(type);
        }
        long capacity = bytes;
        if (_opts.MemoryAccess == GuestMemoryAccess.Wrapped)
        {
            if (!kmod.IsMemory64)
                throw new ArgumentException("GuestMemoryAccess.Wrapped needs the wasm64 kernel", nameof(KernelOptions.MemoryAccess));
            // The mask reaches the next power of two, and all of it is space on disk (allocated up
            // front, so that a write can never fault on a full disk): a memory of another size would
            // pay for up to twice itself in space the guest cannot use.
            if (!System.Numerics.BitOperations.IsPow2((ulong)bytes))
                throw new ArgumentException($"GuestMemoryAccess.Wrapped needs a power-of-two memory size, not {bytes >> 20} MiB", nameof(KernelOptions.MemoryMiB));
            // The mask's reach and the tail of offsets past it, all in this memory's own mapping.
            capacity = WasmSharedCode.WrapCapacity(bytes);
            _wrapMask = WasmSharedCode.WrapMaskFor(bytes);
        }
        // Huge pages are Linux's (transparent huge pages): elsewhere the setting changes nothing, a
        // restore included, which keeps its copy-on-write view.
        Mapping = _opts.HugePages && OperatingSystem.IsLinux()
            ? _opts.Restore?.AnonymousMemory(capacity) ?? MappedMemory.CreateAnonymous(capacity, hugePages: true)
            : _opts.Restore?.CopyOnWriteMemory(capacity) ?? MappedMemory.Create(capacity);
        // The boot's own use, taken where the mapping is made: instantiating writes the data
        // segments into it, and a Stop or Dispose racing the boot must not unmap it under that.
        // BootAsync gives it back once the first stack runs (or the boot is refused).
        if (Mapping.AddUser()) Volatile.Write(ref _bootHeld, 1);
        // An exit that came while the memory was made (a huge-pages restore copies the snapshot
        // first) found no mapping to dispose.
        if (_result is not null) Mapping.Dispose();
        return new MemoryInstance(type, Mapping);
    }

    /// <summary>Whether the boot holds a use of <see cref="Mapping"/> (taken in AllocateGuestMemory).</summary>
    int _bootHeld;

    /// <summary>Gives back the use AllocateGuestMemory took for the boot, once, whoever asks first.</summary>
    void ReleaseBootUse()
    {
        if (Interlocked.Exchange(ref _bootHeld, 0) == 1) Mapping?.RemoveUser();
    }

    /// <summary>The wrap mask of this kernel's memory (GuestMemoryAccess.Wrapped), or 0.</summary>
    long _wrapMask;

    /// <summary>
    /// Instantiates every CPU past the first in the background as the kernel starts (prestartCpus),
    /// so that it overlaps CPU 0's early boot or resume and each is ready at its turn (the kernel
    /// brings them up one after another, each waiting for the last). Not those
    /// <paramref name="cmdline"/> keeps offline (null at a restore: the kernel does not read one).
    /// </summary>
    void PrestartCpus(string? cmdline)
    {
        int cpus = Math.Min(_cpuCount, cmdline is null ? int.MaxValue : CmdlineMaxCpus(cmdline));
        if (cpus <= 1) return;
        lock (_cpusLock)
        {
            for (int c = 1; c < cpus; c++)
            {
                int n = c;
                Task<KernelCpu> t = _standby[n] = Task.Run(() => InstantiateCpu(n));
                _ = t.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    /// <summary>
    /// wasm_cpu_start(cpu, idle): start CPU <paramref name="index"/> on its idle task (startCpu),
    /// on the instance <see cref="PrestartCpus"/> made, or a new one without it. A restored kernel
    /// starts its CPUs only to resume them (kw_secondary_resume).
    /// </summary>
    int StartCpu(int index, long idle)
    {
        const int Enosys = 38;
        if (t_stack is { Cpu.Index: > 0 }) return -Enosys; // only CPU 0 starts CPUs
        if (_module is null || index < 1 || index >= _cpuCount || _result is not null) return -Enosys;
        Task<KernelCpu>? ready;
        lock (_cpusLock) _standby.Remove(index, out ready);
        KernelCpu? cpu = null;
        if (ready is not null)
        {
            try
            {
                cpu = ready.GetAwaiter().GetResult();
            }
            catch (Exception e) when (e is not StackDroppedException)
            {
                Log($"[host] CPU {index}: preparing it ahead of its turn failed ({e.Message}); starting it afresh");
            }
        }
        try
        {
            cpu ??= InstantiateCpu(index);
        }
        catch (Exception e) when (e is not StackDroppedException)
        {
            Fatal($"CPU {index}: instantiation failed: {e.Message}");
            return -Enosys;
        }
        lock (_cpusLock) _cpus.Add(cpu);
        string entryName = Restored ? "kw_secondary_resume" : "kw_secondary_entry";
        FuncAddr entry = default;
        bool found = false;
        foreach (ExportInstance e in cpu.Instance.Exports)
        {
            if (e.Name == entryName && e.Value is ExternalValue.Function f)
            {
                entry = f.Address;
                found = true;
            }
        }
        if (!found)
        {
            Fatal($"CPU {index}: this kernel has no {entryName} export");
            return -Enosys;
        }
        if (_result is not null) cpu.Guard?.RequestInterrupt();
        StartStack(cpu, new KernelStack(cpu, Stats), () => cpu.Runtime.Invoke(entry, [new Value(idle)]), entryName);
        return 0;
    }

    /// <summary>CPU <paramref name="index"/>'s instance of the module, on the kernel's memory (runCpu's instantiation).</summary>
    KernelCpu InstantiateCpu(int index)
    {
        // Ahead of its turn this runs on a pool thread: it holds a use of the mapped memory, as a kernel thread does.
        MappedMemory? mapping = Memory.Instance.Mapping;
        if (mapping is not null && !mapping.AddUser()) throw new StackDroppedException();
        try
        {
            return InstantiateCpuCore(index);
        }
        finally
        {
            mapping?.RemoveUser();
        }
    }

    KernelCpu InstantiateCpuCore(int index)
    {
        KernelModule kmod = _module!;
        if (_initFlag == 0 || Memory.LoadU32(_initFlag) != 2)
            throw new InvalidOperationException($"the data-segment flag at {_initFlag} is not 2: a new instance would initialise the memory again");
        var cpu = new KernelCpu(index, new JitHost(this, _opts.Jit && !JitHost.OffByEnvironment));
        if (_opts.RestoreCompiledCode && _opts.Restore?.JitSlots is { } js && index < js.Length && js[index] is { } slots) cpu.Jit.Restore(slots);
        cpu.Runtime = NewCpuRuntime();
        MemAddr mem = cpu.Runtime.AddMemory(Memory.Instance);
        var imports = new HostImports();
        RegisterSecondaryImports(imports, cpu);
        WasmModule module = kmod.Decode();
        for (int i = 0; i < module.Imports.Length; i++)
        {
            WasmModule.Import import = module.Imports[i];
            if (import.Desc is not WasmModule.ImportDesc.FuncDesc) continue;
            if (imports.Contains(import.ModuleName, import.Name)) continue;
            string name = import.ModuleName + "." + import.Name;
            imports.Add(import.ModuleName, import.Name, (_, _) =>
            {
                Fatal($"CPU {index}: the kernel called {name}, which only CPU 0's host serves");
                throw new StackDroppedException();
            });
        }
        IAddress?[] resolved = imports.Resolve(cpu.Runtime, module, mem, []);
        // CPU 0's instance is of the same module, validated (or not) for it.
        cpu.Instance = cpu.Runtime.InstantiateModule(module, resolved, new RuntimeOptions { SkipModuleValidation = true });
        foreach (ExportInstance e in cpu.Instance.Exports)
        {
            if (e.Name == "ret_from_fork" && e.Value is ExternalValue.Function f) cpu.RetFromFork = f.Address;
        }
        AttachCpu(cpu, kmod, mem);
        return cpu;
    }

    /// <summary>What another CPU's host serves (cpu.ts runCpu's imports), from CPU 0's where they are the same.</summary>
    void RegisterSecondaryImports(HostImports imports, KernelCpu cpu)
    {
        const string W = "wasi_snapshot_preview1", U = "unkernel";
        foreach (string name in (string[])["clock_time_get", "random_get", "fd_write", "sched_yield", "proc_exit"])
            imports.Add(W, name, _imports.Get(W, name));
        foreach (string name in (string[])["wasm_switch_to", "wasm_stack_drop", "wasm_dump_stacktrace", "wasm_init_flag", "wasm_cpu_count", "wasm_cpu_start"])
            imports.Add(U, name, _imports.Get(U, name));
        // Deviation: upstream's other CPUs read disks that their platform can read on
        // their own thread (F_ANY_CPU); every request goes to CPU 0 here, whose
        // host is the one the disks were given to.
        imports.Add(U, "wasm_driver_block_submit", (a, r) => r[0] = new Value(SubmitDefer));
        cpu.Jit.Register(imports);
    }

    /// <summary>wasm_stack_drop(task): the task moved to another CPU; its stack here never runs again.</summary>
    void DropStack(long task)
    {
        KernelCpu cpu = t_stack?.Cpu ?? _cpu0;
        KernelStack? stale;
        lock (cpu.SwitchLock) cpu.Parked.Remove(task, out stale);
        stale?.Drop();
    }
}
