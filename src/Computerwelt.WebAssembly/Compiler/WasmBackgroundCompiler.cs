// Computerwelt: compiles functions off the thread that runs wasm. V8 compiles
// a module's code on background threads (its compile jobs) and installs it in
// the jump table when done; here a function asked for in the background keeps
// a placeholder entry the caller supplies (one that is safe to call meanwhile)
// until its IL is generated and RyuJIT has compiled it, and then gets its
// compiled entry. Used for kwemu's JIT blocks (Computerwelt.Unkernel's
// JitHost), whose stubs are safe to call before the code is there, and for
// tier-ups (WasmCode.TierUp), whose old code runs until the new is installed.
using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Computerwelt.WebAssembly.Compiler;

internal sealed class WasmBackgroundCompiler(string threadName, int threads = 1)
{
    /// <summary>kwemu's JIT blocks (WasmEngine.CompileInBackground).</summary>
    public static readonly WasmBackgroundCompiler Blocks = new("wasm background compile");

    /// <summary>
    /// Tier-ups, on a thread of their own: one of a large function takes
    /// a hundred milliseconds or more, which JIT blocks queued behind it
    /// would spend interpreted.
    /// </summary>
    public static readonly WasmBackgroundCompiler TierUps = new("wasm tier-up compile");

    /// <summary>
    /// A restored machine's JIT blocks, put back all at once (hundreds of them): on
    /// threads of their own, all but one of the machine's cores, so the blocks kwemu
    /// asks for after the restore are not queued behind them. RyuJIT compiles
    /// different methods on different threads at once.
    /// COMPUTERWELT_JIT_RESTORE_THREADS sets how many.
    /// </summary>
    public static readonly WasmBackgroundCompiler Restores = new("wasm restore compile",
        int.TryParse(Environment.GetEnvironmentVariable("COMPUTERWELT_JIT_RESTORE_THREADS"), out int n) && n > 0
            ? n : Math.Max(1, Environment.ProcessorCount - 1));

    readonly ConcurrentQueue<Action> _jobs = new();
    readonly SemaphoreSlim _signal = new(0);
    int _started;
    int _pending;

    /// <summary>Jobs queued and not finished.</summary>
    internal int Pending => Volatile.Read(ref _pending);

    public void Enqueue(Action job)
    {
        Interlocked.Increment(ref _pending);
        _jobs.Enqueue(job);
        _signal.Release();
        if (Interlocked.Exchange(ref _started, 1) == 0)
        {
            for (int i = 0; i < Math.Max(1, threads); i++)
                new Thread(Loop) { IsBackground = true, Name = threadName }.Start();
        }
    }

    // Experiment knob: a nice value for compile threads (Linux), so a guest's kernel
    // thread is not queued behind them on a busy machine.
    static readonly int s_nice = int.TryParse(Environment.GetEnvironmentVariable("COMPUTERWELT_JIT_NICE"), out int v) ? v : 0;

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "setpriority")]
    static extern int SetPriority(int which, int who, int prio);

    void Loop()
    {
        if (s_nice != 0 && OperatingSystem.IsLinux())
        {
            try { SetPriority(0, 0, s_nice); } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        }
        while (true)
        {
            _signal.Wait();
            RunOne();
        }
    }

    // A frame of its own: the job (and through it an engine and its instance, memory and
    // all) is unreachable once it has run, not kept by this thread's stack while it waits.
    [MethodImpl(MethodImplOptions.NoInlining)]
    void RunOne()
    {
        if (!_jobs.TryDequeue(out Action? job)) return;
        try
        {
            job();
        }
        catch (Exception)
        {
            // A job reports its own failures; one that throws leaves its
            // function with its placeholder.
        }
        finally
        {
            Interlocked.Decrement(ref _pending);
        }
    }

    /// <summary>
    /// DynamicMethod.GetMethodDescriptor: the runtime handle of a dynamic
    /// method, which <see cref="RuntimeHelpers.PrepareMethod(RuntimeMethodHandle)"/>
    /// takes. A DynamicMethod has no public handle (its MethodHandle throws),
    /// so RyuJIT would compile it at its first call, on the thread that makes
    /// it; null if this runtime has no such method (the code is then compiled
    /// there, as before).
    /// </summary>
    static readonly MethodInfo? s_getMethodDescriptor =
        typeof(DynamicMethod).GetMethod("GetMethodDescriptor", BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes);

    /// <summary>Has RyuJIT compile <paramref name="method"/> now, on this thread (best effort).</summary>
    public static void Prepare(DynamicMethod method)
    {
        if (s_getMethodDescriptor is null) return;
        try
        {
            if (s_getMethodDescriptor.Invoke(method, null) is RuntimeMethodHandle handle) RuntimeHelpers.PrepareMethod(handle);
        }
        catch (Exception e) when (e is TargetInvocationException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            // Not prepared: RyuJIT compiles it at its first call instead.
        }
    }
}
