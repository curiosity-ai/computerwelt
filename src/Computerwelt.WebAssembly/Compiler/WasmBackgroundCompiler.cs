// Computerwelt: compiles functions off the thread that runs wasm. V8 compiles
// a module's code on background threads (its compile jobs) and installs it in
// the jump table when done; here a function asked for in the background keeps
// a placeholder entry the caller supplies (one that is safe to call meanwhile)
// until its IL is generated and RyuJIT has compiled it, and then gets its
// compiled entry. Used for kwemu's JIT blocks (Computerwelt.Unkernel's
// JitHost), whose stubs are safe to call before the code is there.
using System;
using System.Collections.Concurrent;
using System.Threading;

namespace Computerwelt.WebAssembly.Compiler;

internal static class WasmBackgroundCompiler
{
    static readonly ConcurrentQueue<Action> s_jobs = new();
    static readonly SemaphoreSlim s_signal = new(0);
    static int s_started;

    /// <summary>Jobs queued and not finished.</summary>
    internal static int Pending => Volatile.Read(ref s_pending);
    static int s_pending;

    public static void Enqueue(Action job)
    {
        Interlocked.Increment(ref s_pending);
        s_jobs.Enqueue(job);
        s_signal.Release();
        if (Interlocked.Exchange(ref s_started, 1) == 0)
        {
            new Thread(Loop) { IsBackground = true, Name = "wasm background compile" }.Start();
        }
    }

    static void Loop()
    {
        while (true)
        {
            s_signal.Wait();
            if (!s_jobs.TryDequeue(out Action? job)) continue;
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
                Interlocked.Decrement(ref s_pending);
            }
        }
    }
}
