// Port of js/core/kernel.ts (Kernel): one kernel instance, its imports, task
// switching, IRQs and its exit.
//
// Each kernel task runs on its own wasm stack. The JavaScript host switches
// between them with JSPI: `wasm_switch_to` is a suspending import that parks
// the current stack on a promise and resumes (or starts, through the
// promising export `ret_from_fork`) the next one. A managed host has no
// JSPI, so a wasm stack is an OS thread here (KernelStack): the engine keeps
// one execution context per thread, so each thread's interpreter frames and
// operands are that task's stack. Exactly one of them runs at a time on
// each CPU (an SMP kernel's other CPUs are other instances: Kernel.Smp.cs):
// `wasm_switch_to` releases the next task's thread and blocks the current one
// until some later switch releases it again, which makes the threads
// coroutines (and KernelAffinity keeps a switch's wake-up on the CPU the
// switch frees). The thread of a task that exited runs the next new one. Idle and yield need no suspension at all: poll_oneoff blocks
// the running thread until a deadline or wake() (WasiHost).
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Computerwelt.Unkernel.Devices;
using Computerwelt.Unkernel.Network;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;
using WasmModule = Wacs.Core.Module;

namespace Computerwelt.Unkernel;

/// <summary>Counters of a running kernel.</summary>
public sealed class KernelStats
{
    /// <summary>Task switches (wasm_switch_to).</summary>
    public long Switches;
    /// <summary>Idle waits (poll_oneoff that had to wait).</summary>
    public long Idles;
    /// <summary>Time spent in those waits, in <see cref="System.Diagnostics.Stopwatch"/> ticks.</summary>
    public long IdleTicks;
    /// <summary>Time spent waiting idle.</summary>
    public TimeSpan IdleTime => System.Diagnostics.Stopwatch.GetElapsedTime(0, Interlocked.Read(ref IdleTicks));
    /// <summary>Periodic yields (sched_yield).</summary>
    public long Yields;
    /// <summary>Kernel stacks started (each on an OS thread of its own: a new one, or one kept from a stack that ended).</summary>
    public long StacksStarted;
    /// <summary>
    /// Time from starting a kernel stack to its body running (the OS thread's
    /// creation and first wake-up), in <see cref="System.Diagnostics.Stopwatch"/> ticks.
    /// </summary>
    public long StackStartTicks;
    /// <summary>Time spent starting kernel stacks.</summary>
    public TimeSpan StackStartTime => System.Diagnostics.Stopwatch.GetElapsedTime(0, Interlocked.Read(ref StackStartTicks));
    /// <summary>
    /// Time from a switch resuming a parked stack to that stack running again
    /// (the OS thread's wake-up), in <see cref="System.Diagnostics.Stopwatch"/> ticks.
    /// </summary>
    public long HandoffTicks;
    /// <summary>Time spent waking parked stacks.</summary>
    public TimeSpan HandoffTime => System.Diagnostics.Stopwatch.GetElapsedTime(0, Interlocked.Read(ref HandoffTicks));
    /// <summary>The CPUs the kernel runs on (stats().cpus).</summary>
    public int Cpus { get; internal set; } = 1;
    /// <summary>Why <see cref="Cpus"/> is fewer than asked for (stats().cpuLimit); null when it is not.</summary>
    public CpuLimit? CpuLimit { get; internal set; }
}

/// <summary>
/// One kernel instance. <see cref="BootAsync"/> completes with an
/// <see cref="ExitResult"/> when the kernel halts, panics, traps, hits a host
/// invariant or is stopped.
/// </summary>
public sealed partial class Kernel : IDisposable, IAsyncDisposable
{
    internal const int IrqConsole = 1;
    internal const int IrqNet = 2;
    internal const int IrqBlock = 3;
    internal const int IrqSync = 4;
    internal const int IrqInput = 5;
    internal const int IrqVsock = 6;
    /// <summary>kwvirtio: used buffers or a config change (virtio.ts).</summary>
    internal const int IrqVirtio = 10;
    const int Enodev = 19;

    /// <summary>The thread stack of a kernel task: interpreter and compiled frames run on it.</summary>
    const int TaskThreadStackSize = 16 << 20;

    readonly KernelOptions _opts;
    readonly TaskCompletionSource<ExitResult> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly ManualResetEventSlim _idle = new(false);
    readonly HostImports _imports = new();
    /// <summary>CPU 0: the one every device is served on (and the only one of a UP kernel).</summary>
    readonly KernelCpu _cpu0;
    readonly object _exitLock = new();
    long _irqAddr = -1;
    volatile ExitResult? _result;
    int _booted;

    [ThreadStatic] static KernelStack? t_stack;

    /// <summary>Creates a kernel from its options; <see cref="BootAsync"/> starts it.</summary>
    public Kernel(KernelOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _opts = options;
        Console = new KernelConsole(this);
        if (options.ConsoleOutput is { } consoleOutput) Console.Output += b => consoleOutput(b.ToArray());
        Log = options.Log ?? (m => System.Console.Error.WriteLine(m));
        if (options.ConsoleColumns > 0 && options.ConsoleRows > 0) Console.Resize(options.ConsoleColumns, options.ConsoleRows);
        Block = new BlockHost(this, options.Disks);
        VsockDev = new VsockDevice(this, options.Vsock);
        InitMounts();
        HostCommandTable.Check(options.Commands, options.Vsock);
        JitHost = new JitHost(this, options.Jit && !JitHost.OffByEnvironment);
        if (options.RestoreCompiledCode && options.Restore?.JitSlots is { Length: > 0 } js && js[0] is { } slots0) JitHost.Restore(slots0);
        _cpu0 = new KernelCpu(0, JitHost);
        _cpus = [_cpu0];
        NetDev = new NetDevice(this, options.Network);
        if (options.Display is { } display) Display = new Display(this, display);
        // A display brings the keyboard, mouse and tablet with it, as upstream's.
        if (options.Input is not null || options.Display is not null) Input = new InputDevices(this, options.Input ?? new InputOptions());
        if (options.Gpu is { } gpu)
        {
            // virtio-gpu shows its scanout on the display; alone, it gets one with kwfb off (upstream's disabled DisplayHost).
            Display ??= new Display(this, new DisplayOptions(), framebuffer: false);
            Virtio = new VirtioHost(() => Memory, () => RaiseIrq(IrqVirtio), Log);
            Gpu = new VirtioGpu(this, () => Memory, Virtio, Display, gpu, Log);
            Virtio.Add(Gpu);
        }
        if ((options.Gl is not null || options.Vulkan is not null) && !options.Vsock)
            throw new ArgumentException("guest GL and Vulkan need the vsock device (KernelOptions.Vsock)", nameof(options));
        if (options.Gl is { } gl) Gl = new GlHost(this, gl);
        if (options.Vulkan is { } vk) Vulkan = new VulkanHost(this, vk);
    }

    /// <summary>The guest's virtio-gpu device, /dev/dri/card0 (<see cref="KernelOptions.Gpu"/>); null without one.</summary>
    public VirtioGpu? Gpu { get; }

    /// <summary>kwvirtio's host side: the transport of <see cref="Gpu"/>; null without a virtio device.</summary>
    internal VirtioHost? Virtio { get; }

    /// <summary>Guest GL's link (<see cref="KernelOptions.Gl"/>); null without it.</summary>
    public GlHost? Gl { get; }

    /// <summary>Guest Vulkan's link (<see cref="KernelOptions.Vulkan"/>); null without it.</summary>
    public VulkanHost? Vulkan { get; }

    /// <summary>The guest's framebuffer, /dev/fb0 (<see cref="KernelOptions.Display"/>); null without one.</summary>
    public Display? Display { get; }

    /// <summary>The guest's keyboard, mouse and tablet (<see cref="KernelOptions.Input"/>, or a display); null without.</summary>
    public InputDevices? Input { get; }

    /// <summary>The console (hvc0).</summary>
    public KernelConsole Console { get; }

    /// <summary>Counters.</summary>
    public KernelStats Stats { get; } = new();

    /// <summary>The kernel build (its linux_banner), once instantiated.</summary>
    public string Fingerprint { get; private set; } = "";

    /// <summary>Completes with the first exit.</summary>
    public Task<ExitResult> Exited => _exited.Task;

    /// <summary>The exit, once there is one.</summary>
    public ExitResult? Result => _result;

    /// <summary>Time spent decoding the module.</summary>
    public TimeSpan DecodeTime { get; private set; }

    /// <summary>Time spent instantiating the decoded module.</summary>
    public TimeSpan InstantiateOnlyTime { get; private set; }

    /// <summary>Wall-clock time from the call of <see cref="BootAsync"/> to kernel entry.</summary>
    public TimeSpan InstantiateTime { get; private set; }

    internal Action<string> Log { get; }

    internal GuestMemory Memory { get; private set; } = null!;

    internal WasiHost Wasi { get; private set; } = null!;

    internal BlockHost Block { get; }

    internal VsockDevice VsockDev { get; }

    internal JitHost JitHost { get; }

    internal NetDevice NetDev { get; }

    /// <summary>The guest's network (<see cref="KernelOptions.Network"/>), once its driver started; null without one.</summary>
    public NetStack? Network => NetDev.Stack;

    /// <summary>Block I/O on the guest's disks (kwblk), all of them together.</summary>
    public BlockStats BlockStats => Block.Stats;

    /// <summary>kwemu's JIT tier: what it compiled (<see cref="KernelOptions.Jit"/>), on every CPU together.</summary>
    public JitStats Jit => JitStatsAll();

    /// <summary>Whether the kernel's functions compile to IL (<see cref="KernelOptions.Compile"/>).</summary>
    internal bool Compiling => _opts.Compile;

    /// <summary>The host's end of vsock: connect to the guest's ports, or listen for its connections.</summary>
    public VsockHost Vsock => VsockDev.Host;

    internal void ThrowIfExited()
    {
        if (_result is not null) throw new StackDroppedException();
    }

    /// <summary>
    /// Records the exit (the first one wins), and unwinds every parked stack, on every
    /// CPU: a waiting CPU's wait and a running one's next loop header throw
    /// StackDroppedException (StopCpus).
    /// </summary>
    internal void Exit(ExitResult res)
    {
        lock (_exitLock)
        {
            if (_result is not null) return;
            _result = res;
        }
        foreach (KernelCpu cpu in CpusSnapshot())
        {
            lock (cpu.SwitchLock)
            {
                foreach (KernelStack s in cpu.Parked.Values) s.Drop();
                cpu.Parked.Clear();
                while (cpu.IdleThreads.TryPop(out StackThread? idle)) idle.Quit();
            }
        }
        StopCpus();
        _idle.Set();
        VsockDev.Close();
        NetDev.Close();
        Virtio?.Close();
        SnapshotOnExit(res);
        // Unmapped once the last thread that runs kernel code is gone (each holds a use).
        Mapping?.Dispose();
        _exited.TrySetResult(res);
    }

    internal void Fatal(string msg)
    {
        Log("[host] fatal: " + msg);
        Exit(new ExitResult(255, msg, ExitKind.Fatal));
    }

    /// <summary>
    /// Stops the kernel for good. The exit is recorded at once; the kernel
    /// itself ends at its next suspension point (an idle wait, a periodic
    /// yield or a task switch, at most about 20 ms of guest work away). The
    /// guest is not told, so unflushed disk writes are lost. Host code running for the guest
    /// may still run when this returns: <see cref="DisposeAsync"/> waits for it.
    /// </summary>
    public void Stop(string reason = "stopped by the host", int code = 0) =>
        Exit(new ExitResult(code, reason, ExitKind.Stopped));

    /// <summary>
    /// Runs <paramref name="file"/> (looked up in PATH when it has no "/")
    /// with <paramref name="args"/> in the guest, through kwtty on vsock,
    /// and returns what it printed and how it ended. Waits for the guest's
    /// server, so it may be called right after <see cref="BootAsync"/>.
    /// </summary>
    public Task<GuestExecResult> ExecAsync(string file, IReadOnlyList<string>? args = null, GuestExecOptions? options = null, CancellationToken cancellationToken = default) =>
        AfterMounts(() => Kwtty.ExecAsync(Vsock, file, args, options, cancellationToken));

    /// <summary>Runs <paramref name="script"/> with <c>/bin/sh -c</c> in the guest.</summary>
    public Task<GuestExecResult> RunAsync(string script, GuestExecOptions? options = null, CancellationToken cancellationToken = default) =>
        AfterMounts(() => Kwtty.ExecAsync(Vsock, "/bin/sh", ["-c", script], options, cancellationToken));

    /// <summary>Runs <paramref name="file"/> on a new pty in the guest (no file: a login shell). See <see cref="Kwtty.SpawnPtyAsync"/>.</summary>
    public Task<GuestPty> SpawnPtyAsync(string? file = null, IReadOnlyList<string>? args = null, GuestPtyOptions? options = null, CancellationToken cancellationToken = default) =>
        Kwtty.SpawnPtyAsync(Vsock, file, args, options, cancellationToken);

    /// <summary>Takes over a detachable pty session by its id. See <see cref="Kwtty.AttachPtyAsync(VsockHost, string, GuestAttachOptions?, CancellationToken)"/>.</summary>
    public Task<GuestPty> AttachPtyAsync(string sessionId, GuestAttachOptions? options = null, CancellationToken cancellationToken = default) =>
        Kwtty.AttachPtyAsync(Vsock, sessionId, options, cancellationToken);

    /// <summary>Runs <paramref name="file"/> on pipes, streaming. See <see cref="Kwtty.SpawnSubprocessAsync"/>.</summary>
    public Task<GuestSubprocess> SpawnAsync(string? file, IReadOnlyList<string>? args = null, GuestSpawnOptions? options = null, CancellationToken cancellationToken = default) =>
        Kwtty.SpawnSubprocessAsync(Vsock, file, args, options, cancellationToken);

    /// <summary>Sets a host IRQ bit in wasm_host_irqs and wakes the kernel.</summary>
    internal void RaiseIrq(int bit)
    {
        if (_result is null && _irqAddr >= 0) Memory.OrU32(_irqAddr, 1 << bit);
        Wake();
    }

    /// <summary>Whether CPU 0 has interrupts pending (an IPI from another CPU ends its idle wait: watchIrqWord).</summary>
    internal bool IrqPending => _cpus.Count > 1 && _irqAddr >= 0 && Memory.LoadU32(_irqAddr) != 0;

    internal void ClearIrqBits(int bits)
    {
        if (_irqAddr >= 0) Memory.AndU32(_irqAddr, ~bits);
    }

    /// <summary>Ends an idle wait (poll_oneoff).</summary>
    internal void Wake() => _idle.Set();

    /// <summary>Before poll_oneoff looks for ready events.</summary>
    internal void ArmIdle() => _idle.Reset();

    internal void IdleWait(TimeSpan timeout) => _idle.Wait(timeout);

    /// <summary>sched_yield: the kernel's periodic yield while user code is busy.</summary>
    internal void Yield() => Thread.Yield();

    /// <summary>Every monotonic clock read (the end of every slice): host polling.</summary>
    internal void Poll()
    {
    }

    internal void ConsoleWrite(ReadOnlySpan<byte> bytes)
    {
        // Deviation: upstream's CPUs write into a console ring (console-ring.ts) that CPU 0's
        // host empties in order; here every CPU's thread is in this process, so each write
        // goes out directly, one at a time.
        if (_cpus.Count == 1)
        {
            Console.Emit(bytes);
            return;
        }
        lock (_consoleLock) Console.Emit(bytes);
    }

    /// <summary>
    /// Instantiates and boots. Completes with the <see cref="ExitResult"/>
    /// when the kernel halts; throws if it cannot start (memory,
    /// instantiation, initrd size).
    /// </summary>
    public Task<ExitResult> BootAsync()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(Kernel));
        if (Interlocked.Exchange(ref _booted, 1) != 0) throw new InvalidOperationException("the kernel was booted already");
        var started = Stopwatch.StartNew();
        WasmRuntime runtime;
        ModuleInstance instance;
        ReadOnlyMemory<byte>? initrd;
        try
        {
            (runtime, instance, initrd) = Instantiate(started);
        }
        catch
        {
            ReleaseBootUse();
            throw;
        }
        // The use AllocateGuestMemory took for the boot is held until the first stack runs.
        try
        {
            // Stopped or disposed while instantiating: no stack is started.
            if (_result is not null || _disposed) throw new ObjectDisposedException(nameof(Kernel), "the kernel was stopped while it booted");
            StartFirstStack(runtime, instance, initrd, started);
        }
        catch
        {
            // Refused before any stack ran (a snapshot from another kernel, a missing export, an
            // initrd too large): the use goes, so the memory is unmapped when the kernel is disposed
            // (a huge-pages restore holds a whole copy of the snapshot there).
            ReleaseBootUse();
            throw;
        }
        ReleaseBootUse();
        if (_opts.Restore is { Input.Length: > 0 } withInput) Console.Write(withInput.Input.Span);
        StartBootMounts();
        StartBootCommands();
        Gl?.Start();
        Vulkan?.Start();
        // A restored guest's virtio-gpu driver read a display size this host does not know: offer the current one.
        if (_opts.Restore is not null) Gpu?.DisplayChanged(force: true);
        return _exited.Task;
    }

    /// <summary>BootAsync's part between instantiating and running the first stack (all of it can refuse).</summary>
    void StartFirstStack(WasmRuntime runtime, ModuleInstance instance, ReadOnlyMemory<byte>? initrd, Stopwatch started)
    {
        _initrd = initrd;

        long Global(string name)
        {
            foreach (ExportInstance e in instance.Exports)
            {
                if (e.Name == name && e.Value is ExternalValue.Global g) return runtime.RuntimeStore[g.Address].Value.Data.Int64;
            }
            throw new InvalidOperationException("missing export " + name);
        }
        FuncAddr Func(string name)
        {
            foreach (ExportInstance e in instance.Exports)
            {
                if (e.Name == name && e.Value is ExternalValue.Function f) return f.Address;
            }
            throw new InvalidOperationException("missing export " + name);
        }

        _irqAddr = Global("wasm_host_irqs");
        if (_waits is not null) _waits.IrqWord0 = _irqAddr;
        Fingerprint = Memory.CString(Global("linux_banner"), 512).Trim();
        foreach (ExportInstance e in instance.Exports) _canResume |= e.Name == "kw_resume" && e.Value is ExternalValue.Function;
        if (initrd is { Length: > 0 } r2)
        {
            long memSize = Memory.Length;
            long start = (memSize - r2.Length) / 4096 * 4096;
            // Beside the kernel: 32 MiB, and CPU 0's kwemu state (Cmdline.cs).
            long needed = Global("_end") + ((32L + CodeCacheOf(_cmdline)) << 20);
            if (start < needed)
                throw new InvalidOperationException($"not enough memory for the {r2.Length / 1048576.0:F1} MiB initrd (have {memSize / 1048576} MiB, need at least {(needed + r2.Length + 1048575) / 1048576 + 1} MiB)");
        }
        KernelSnapshot? restore = _opts.Restore;
        if (restore is not null) LoadSnapshot(restore, Global("_end"));
        // Console input that arrived before the IRQ word was known.
        if (Console.InputQueued > 0 || (Console.Size != 0 && restore is null)) Memory.OrU32(_irqAddr, 1 << IrqConsole);

        _cpu0.RetFromFork = Func("ret_from_fork");
        foreach (ExportInstance e in instance.Exports)
        {
            if (e.Name == "__wasm_init_memory_flag" && e.Value is ExternalValue.Global g)
            {
                Value v = runtime.RuntimeStore[g.Address].Value;
                _initFlag = v.Type == ValType.I64 ? v.Data.Int64 : (uint)v.Data.Int32;
            }
        }
        string entryName = restore is null ? "_start" : "kw_resume";
        FuncAddr entry = Func(entryName);
        InstantiateTime = started.Elapsed;
        PrestartCpus(restore is null ? _cmdline : null);
        StartStack(_cpu0, new KernelStack(_cpu0, Stats), () => runtime.Invoke(entry, []), entryName);
    }


    /// <summary>
    /// Decodes, instantiates and attaches the compiler and the JIT host, without
    /// running anything (BootAsync's first half; KernelImage compiles into an
    /// instance made this way).
    /// </summary>
    internal (WasmRuntime Runtime, ModuleInstance Instance, ReadOnlyMemory<byte>? Initrd) Instantiate(Stopwatch started)
    {
        KernelModule given = _opts.Module ?? KernelModules.Bundled;
        // First: the CPUs that fit in the memory depend on it.
        string cmdline = _opts.Cmdline ?? given.BundledCmdline ?? "";
        if (_opts.AppendCmdline is { Length: > 0 } extra) cmdline = cmdline.Length == 0 ? extra : cmdline + " " + extra;
        cmdline = WithCodeCache(cmdline, _opts.CodeCacheMiB);
        _cmdline = cmdline;
        KernelModule kmod = ChooseModule(given);

        // A restore takes neither an initrd nor the configured memory size: the snapshot's memory is the machine.
        if (_opts.Restore is { } restore) CheckRestore(restore, kmod);
        ReadOnlyMemory<byte>? initrd = _opts.Restore is null ? _opts.Initrd ?? kmod.BundledInitrd : null;

        WasmModule module = kmod.Decode();
        DecodeTime = started.Elapsed;
        var runtime = _cpu0.Runtime = NewCpuRuntime();

        MemAddr memAddr = runtime.AddMemory(AllocateGuestMemory(kmod));
        var memInstance = runtime.RuntimeStore[memAddr];
        Memory = new GuestMemory(memInstance);

        var files = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        if (initrd is { Length: > 0 } rd) files["initrd"] = rd;
        Wasi = new WasiHost(this, cmdline.Length > 0 ? ["vmlinux", cmdline] : ["vmlinux"], files);

        RegisterImports();
        var missing = new List<string>();
        IAddress?[] imports = _imports.Resolve(runtime, module, memAddr, missing);
        if (missing.Count > 0 && _opts.LogMissingImports) Log("[host] warning: unresolved imports: " + string.Join(", ", missing));
        if (!_opts.SkipValidation) kmod.Validate(runtime.GetExecContext().Attributes);
        ModuleInstance instance = runtime.InstantiateModule(module, imports, new RuntimeOptions { SkipModuleValidation = true });
        InstantiateOnlyTime = started.Elapsed - DecodeTime;
        _cpu0.Instance = instance;
        AttachCpu(_cpu0, kmod, memAddr);
        _module = kmod;
        return (runtime, instance, initrd);
    }

    /// <summary>
    /// Runs <paramref name="body"/> on a new kernel stack (a thread of its
    /// own). The stack ends when its body returns (a fatal host invariant:
    /// kernel tasks never return), throws StackDroppedException (dropped),
    /// or traps.
    /// </summary>
    /// <remarks>
    /// The thread of a stack that ended is kept for the next one
    /// (<see cref="StackThread"/>): every fork starts a stack and every exit
    /// ends one, and starting a thread (with its wasm execution context, a
    /// few hundred KiB) cost 150 - 350 us of a switch, where waking a kept
    /// one costs what a task switch does.
    /// </remarks>
    void StartStack(KernelCpu cpu, KernelStack stack, Action body, string what)
    {
        Interlocked.Increment(ref Stats.StacksStarted);
        long started = Stopwatch.GetTimestamp();
        StackThread? kept;
        lock (cpu.SwitchLock) cpu.IdleThreads.TryPop(out kept);
        if (kept is not null)
        {
            // The caller parks or ends right after (a switch): wake the
            // kept thread on the CPU it frees, as KernelStack.Resume does.
            KernelAffinity.PinToCurrentCpu(kept.Tid);
            kept.Assign(stack, body, what, started, pinned: true);
            return;
        }
        // Every guest task is an OS thread of this process (with a 16 MiB stack reserved): a kernel that
        // starts more than MaxStacks at once (the untrusted kernel calls wasm_switch_to with isNew as it
        // likes) ends, rather than exhaust the process's threads or address space for every other kernel.
        if (Interlocked.Increment(ref _stackThreads) > MaxStacks)
        {
            Interlocked.Decrement(ref _stackThreads);
            Fatal($"more than {MaxStacks} kernel stacks at once");
            throw new StackDroppedException();
        }
        // And the process's bound, across every kernel in it: two guests each under their own bound
        // could still exhaust the process's threads or mappings between them.
        if (Interlocked.Increment(ref s_processStackThreads) > MaxProcessStacks)
        {
            Interlocked.Decrement(ref s_processStackThreads);
            Interlocked.Decrement(ref _stackThreads);
            Fatal($"more than {MaxProcessStacks} kernel stacks in this process at once");
            throw new StackDroppedException();
        }
        var thread = new StackThread();
        thread.Assign(stack, body, what, started, pinned: false);
        try
        {
            new Thread(() => RunStackThread(cpu, thread), TaskThreadStackSize)
            {
                IsBackground = true,
                Name = cpu.Index == 0 ? "unkernel task" : "unkernel task (CPU " + cpu.Index + ")",
            }.Start();
        }
        catch (Exception e) when (e is OutOfMemoryException or ThreadStartException)
        {
            ReleaseStackThread();
            Fatal($"cannot start a thread for a kernel stack ({Volatile.Read(ref _stackThreads)} running): {e.Message}");
            throw new StackDroppedException();
        }
    }

    /// <summary>
    /// The most kernel stacks (OS threads) one kernel has at once, kept idle ones included. A guest's
    /// tasks are bounded by its pid_max (32768 by default) and its memory; this is the host's own bound,
    /// below the default vm.max_map_count's room for thread stacks, since the kernel is untrusted.
    /// </summary>
    internal const int DefaultMaxStacks = 16384;

    /// <summary>This kernel's bound (<see cref="DefaultMaxStacks"/>; tests lower it).</summary>
    internal int MaxStacks = DefaultMaxStacks;

    int _stackThreads;

    static int s_processStackThreads;

    /// <summary>
    /// The most kernel stacks (OS threads) all the kernels of this process have at once. Each guest task
    /// is a thread with a reserved stack and its mappings, and the guest is untrusted: the default stays
    /// well below what the default vm.max_map_count leaves for them. A kernel that would pass it ends.
    /// </summary>
    public static int MaxProcessStacks { get; set; } = 24576;

    /// <summary>Kernel stack threads alive in this process, across every kernel.</summary>
    internal static int ProcessLiveStacks => Volatile.Read(ref s_processStackThreads);

    void ReleaseStackThread()
    {
        Interlocked.Decrement(ref _stackThreads);
        Interlocked.Decrement(ref s_processStackThreads);
    }

    /// <summary>Kernel stack threads alive now (running, parked or kept idle).</summary>
    internal int LiveStacks => Volatile.Read(ref _stackThreads);

    /// <summary>The most stack threads kept idle: a burst of exits leaves no more than this many behind.</summary>
    const int MaxIdleThreads = 8;

    void RunStackThread(KernelCpu cpu, StackThread thread)
    {
        thread.Tid = KernelAffinity.CurrentThreadId();
        // A use of the mapped memory: it stays mapped while this thread may run kernel code.
        MappedMemory? mapping = Memory.Instance.Mapping;
        if (mapping is not null && !mapping.AddUser())
        {
            ReleaseStackThread();
            return;
        }
        try
        {
            while (thread.Take(out KernelStack? stack, out Action? body, out string? what, out long started, out bool pinned))
            {
                Interlocked.Add(ref Stats.StackStartTicks, Stopwatch.GetTimestamp() - started);
                if (pinned) KernelAffinity.Unpin();
                stack.Tid = thread.Tid;
                stack.Gate = thread.Gate;
                t_stack = stack;
                try
                {
                    // This thread runs the CPU's code now (WasmInstanceData.ActiveFrames).
                    cpu.Data?.EnterThread();
                    body();
                    Fatal(what + " returned");
                }
                catch (StackDroppedException)
                {
                }
                catch (Exception e) when (IsStackDropped(e))
                {
                }
                catch (Exception e)
                {
                    OnTrap(e, cpu.Index);
                }
                finally
                {
                    t_stack = null;
                }
                // The invocation unwound everything it pushed on this thread's
                // execution context (WasmRuntime.Invoke), so the next stack
                // can start on it. Anything else ends the thread.
                if (cpu.Runtime.CallStackHeight != 0) return;
                lock (cpu.SwitchLock)
                {
                    if (_result is not null || cpu.IdleThreads.Count >= MaxIdleThreads) return;
                    cpu.IdleThreads.Push(thread);
                }
            }
        }
        finally
        {
            cpu.Data?.LeaveThread();
            cpu.Runtime.ReleaseExecContext();
            thread.Gate.Dispose();
            mapping?.RemoveUser();
            ReleaseStackThread();
        }
    }

    static bool IsStackDropped(Exception e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
        {
            if (x is StackDroppedException) return true;
        }
        return false;
    }

    void OnTrap(Exception e, int cpu = 0)
    {
        if (_result is not null) return;
        string msg = cpu > 0 ? $"CPU {cpu}: {e.Message}" : e.Message;
        Log("[host] wasm trap: " + msg);
        Exit(new ExitResult(254, msg, ExitKind.Trap, e));
    }

    /// <summary>
    /// wasm_switch_to(prev, next, isNew, prevDead): park the current task's
    /// stack (unless it is dead) and run <paramref name="next"/>, starting it
    /// on a fresh stack through ret_from_fork when it is new. Returns the
    /// task that switched back to this one.
    /// </summary>
    long SwitchTo(long prev, long next, bool isNew, bool prevDead)
    {
        KernelStack cur = t_stack ?? throw new InvalidOperationException("wasm_switch_to outside a kernel stack");
        KernelCpu cpu = cur.Cpu;
        KernelStack? resume = null, stale = null;
        lock (cpu.SwitchLock)
        {
            ThrowIfExited();
            Interlocked.Increment(ref Stats.Switches);
            if (!prevDead) cpu.Parked[prev] = cur;
            // A task struct reused: whatever was parked under it is gone.
            if (isNew) cpu.Parked.Remove(next, out stale);
            else if (!cpu.Parked.Remove(next, out resume)) Fatal($"switch to unknown task 0x{next:x}" + (cpu.Index > 0 ? $" on CPU {cpu.Index}" : ""));
        }
        // Wake the next stack outside the lock: pinned to this CPU, it
        // preempts this thread at once, and would find the lock still held.
        stale?.Drop();
        if (isNew)
        {
            FuncAddr retFromFork = cpu.RetFromFork;
            StartStack(cpu, new KernelStack(cpu, Stats), () => cpu.Runtime.Invoke(retFromFork, [new Value(prev), new Value(next)]), "ret_from_fork");
        }
        else if (resume is not null)
        {
            KernelAffinity.PinToCurrentCpu(resume.Tid);
            resume.Resume(prev);
        }
        if (prevDead) throw new StackDroppedException();
        long switchedFrom = cur.Park();
        // Back on this stack: its thread runs the CPU's code again (WasmInstanceData.ActiveFrames:
        // the prologues of its functions then find its frames without a thread-static read).
        cpu.Data?.EnterThread();
        return switchedFrom;
    }

    void RegisterImports()
    {
        const string U = "unkernel";
        var k = this;
        _imports.Add(U, "wasm_switch_to", (a, r) =>
            r[0] = new Value(k.SwitchTo(a[0].Data.Int64, a[1].Data.Int64, a[2].Data.Int32 != 0, a[3].Data.Int32 != 0)));
        RegisterSnapshotImport();
        _imports.Add(U, "wasm_dump_stacktrace", (a, r) =>
        {
            long buf = a[0].Data.Int64, max = a[1].Data.Int64;
            if (max > 0) k.Memory.Span(buf, 1)[0] = 0;
        });
        _imports.Add(U, "wasm_driver_console_size", (a, r) => r[0] = new Value(k.Console.Size));
        _imports.Add(U, "wasm_init_flag", (a, r) => r[0] = new Value(k._initFlag));
        _imports.Add(U, "wasm_cpu_count", (a, r) => r[0] = new Value(k.CpuCount));
        _imports.Add(U, "wasm_cpu_start", (a, r) => r[0] = new Value(k.StartCpu(a[0].Data.Int32, a[1].Data.Int64)));
        _imports.Add(U, "wasm_stack_drop", (a, r) => k.DropStack(a[0].Data.Int64));
        // IRQ_SYNC's work item reports the start and the end of its ksys_sync() (sync.c), which upstream's
        // requestSync() waits for before it asks whether the disks' stores are durable. Nothing here raises
        // IRQ_SYNC: a disk takes its writes synchronously, and a snapshot seals the disks at its own point.
        _imports.Add(U, "wasm_sync_begin", static (_, _) => { });
        _imports.Add(U, "wasm_sync_end", static (_, _) => { });
        // kwemu's JIT tier (JitHost.cs).
        JitHost.Register(_imports);
        // kwnet: without a network (KernelOptions.Network) the guest has no interface.
        NetDev.Register(_imports);
        Block.Register(_imports);
        VsockDev.Register(_imports);
        // kwfb and kwinput: without them, their probes answer -ENODEV (HostImports) and the guest has no such device.
        Display?.Register(_imports);
        Input?.Register(_imports);
        // kwvirtio: without a virtio device its probe answers -ENODEV, and the kernel registers nothing.
        Virtio?.Register(_imports);
        Wasi.Register(_imports);
        _ = Enodev;
    }

    /// <summary>The host code running for the guest now (command handlers, mounts' file systems).</summary>
    internal HostWork HostWork { get; } = new();

    /// <summary>How long <see cref="DisposeAsync"/> waits for host code that still runs for the guest.</summary>
    internal static readonly TimeSpan HostWorkLimit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Stops the kernel if it still runs, and waits for the host code running for its guest to end:
    /// command handlers (whose cancellation token fires) and calls to a mounted file system. For 5
    /// seconds at most: what has not ended by then is logged and left running. A handler that
    /// disposes the kernel it runs for is not waited for.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Dispose();
        int left = await HostWork.CloseAsync(HostWorkLimit).ConfigureAwait(false);
        if (left > 0) Log($"[host] disposed with {left} host command{(left == 1 ? "" : "s")} or mount request{(left == 1 ? "" : "s")} still running after {HostWorkLimit.TotalSeconds:0} s");
    }

    /// <summary>
    /// Stops the kernel if it still runs. Host code running for its guest may still run when this
    /// returns: <see cref="DisposeAsync"/> waits for it.
    /// </summary>
    public void Dispose()
    {
        _disposed = true;
        if (_result is null && _booted != 0) Stop("disposed");
        // A kernel instantiated but never booted gives back the boot's use, so its memory is unmapped
        // with it. A boot in progress gives its own back (BootAsync): releasing it here would let a
        // Stop unmap the memory under Instantiate.
        if (Volatile.Read(ref _booted) == 0) ReleaseBootUse();
        // Not disposed itself: a boot racing this one may still reach the idle wait, and a set or
        // reset of a disposed event would throw on a kernel thread.
        _idle.Set();
    }

    volatile bool _disposed;
}

/// <summary>
/// One kernel task's wasm stack: an OS thread that runs only while the task
/// does, and otherwise waits in <see cref="Park"/> (the JSPI suspension of the
/// JavaScript host). It sleeps without spinning: a parked task is usually
/// resumed long after it parked, and a spinning stack takes a CPU from the
/// one that runs. What makes the wake-up cheap is where it happens
/// (<see cref="KernelAffinity"/>).
/// </summary>
internal sealed class KernelStack(KernelCpu cpu, KernelStats stats)
{
    readonly KernelStats _stats = stats;

    /// <summary>The CPU the stack's task runs on: its stack lives in that CPU's instance.</summary>
    public readonly KernelCpu Cpu = cpu;
    long _resumeWith;
    long _resumedAt;
    int _signaled;
    volatile bool _dropped;

    /// <summary>The OS thread id (Linux), for <see cref="KernelAffinity"/>.</summary>
    public int Tid;

    /// <summary>The wake-up of the thread the stack runs on (set before it runs).</summary>
    public ThreadGate Gate = null!;

    /// <summary>Blocks until resumed; the task that switched to this one.</summary>
    public long Park()
    {
        while (Volatile.Read(ref _signaled) == 0) Gate.Wait();
        _signaled = 0;
        Interlocked.Add(ref _stats.HandoffTicks, Stopwatch.GetTimestamp() - _resumedAt);
        KernelAffinity.Unpin();
        if (_dropped) throw new StackDroppedException();
        return _resumeWith;
    }

    void Signal()
    {
        Volatile.Write(ref _signaled, 1);
        Gate.Set();
    }

    public void Resume(long prev)
    {
        _resumeWith = prev;
        _resumedAt = Stopwatch.GetTimestamp();
        Signal();
    }

    /// <summary>Unwinds the stack: its Park throws and it runs no kernel code.</summary>
    public void Drop()
    {
        _dropped = true;
        Signal();
    }
}

/// <summary>
/// The OS thread of a kernel stack, kept once its stack ended to run the
/// next one (<see cref="Kernel"/>'s StartStack). Idle, it sleeps without
/// spinning, as a parked <see cref="KernelStack"/> does.
/// </summary>
internal sealed class StackThread
{
    readonly object _lock = new();
    KernelStack? _stack;
    Action? _body;
    string? _what;
    long _started;
    bool _pinned, _quit;

    /// <summary>The OS thread id (Linux), for <see cref="KernelAffinity"/>.</summary>
    public int Tid;

    /// <summary>The thread's wake-up, for its idle waits and for the stacks it runs.</summary>
    public readonly ThreadGate Gate = new();

    public void Assign(KernelStack stack, Action body, string what, long started, bool pinned)
    {
        lock (_lock)
        {
            _stack = stack;
            _body = body;
            _what = what;
            _started = started;
            _pinned = pinned;
        }
        Gate.Set();
    }

    /// <summary>Ends the thread once it is idle (the kernel exited).</summary>
    public void Quit()
    {
        lock (_lock) _quit = true;
        Gate.Set();
    }

    /// <summary>Waits for the next stack; false when the thread is to end.</summary>
    public bool Take([NotNullWhen(true)] out KernelStack? stack, [NotNullWhen(true)] out Action? body, [NotNullWhen(true)] out string? what, out long started, out bool pinned)
    {
        for (;;)
        {
            lock (_lock)
            {
                if (_body is not null || _quit)
                {
                    stack = _stack;
                    body = _body;
                    what = _what;
                    started = _started;
                    pinned = _pinned;
                    _stack = null;
                    _body = null;
                    _what = null;
                    return body is not null && stack is not null && what is not null;
                }
            }
            Gate.Wait();
        }
    }
}
