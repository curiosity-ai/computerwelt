// Where kernel stack threads run (Linux only; elsewhere every call is a no-op).
//
// Exactly one kernel stack runs at a time, and a task switch wakes one
// thread and parks another. A woken thread normally lands on an idle CPU,
// and waking an idle CPU (an IPI, and on a VM a halted vCPU) is most of what
// a switch costs. The waker parks right after, so its CPU is about to be
// free: a switch pins the thread it resumes to the waker's CPU first, and the
// resumed thread drops that pin once it runs, so the scheduler can still move
// the running kernel wherever it likes.
using System.Runtime.InteropServices;

namespace Computerwelt.Unkernel;

internal static class KernelAffinity
{
    [DllImport("libc", EntryPoint = "sched_getcpu")]
    static extern int SchedGetCpu();

    [DllImport("libc", EntryPoint = "gettid")]
    static extern int GetTid();

    [DllImport("libc", EntryPoint = "sched_setaffinity")]
    static extern int SchedSetAffinity(int tid, nint size, ulong[] mask);

    [DllImport("libc", EntryPoint = "sched_getaffinity")]
    static extern int SchedGetAffinity(int tid, nint size, ulong[] mask);

    const int MaskWords = 16; // 1024 CPUs, glibc's cpu_set_t

    /// <summary>The process's CPUs, as they were at first use: what an unpinned thread may run on.</summary>
    static readonly ulong[]? s_all = Init();

    public static bool Enabled => s_all is not null;

    static ulong[]? Init()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("UNKERNEL_SWITCH_AFFINITY") == "0") return null;
        try
        {
            var all = new ulong[MaskWords];
            if (SchedGetAffinity(0, MaskWords * sizeof(ulong), all) != 0) return null;
            int n = 0;
            foreach (ulong w in all) n += System.Numerics.BitOperations.PopCount(w);
            if (n < 2) return null; // one CPU: nothing to choose
            SchedGetCpu();
            GetTid();
            return all;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>The calling thread's id, or 0.</summary>
    public static int CurrentThreadId() => s_all is null ? 0 : GetTid();

    /// <summary>Pins thread <paramref name="tid"/> to the CPU the caller runs on.</summary>
    public static void PinToCurrentCpu(int tid)
    {
        if (s_all is null || tid == 0) return;
        int cpu = SchedGetCpu();
        if (cpu < 0 || cpu >= MaskWords * 64) return;
        var mask = new ulong[MaskWords];
        mask[cpu >> 6] = 1UL << (cpu & 63);
        SchedSetAffinity(tid, MaskWords * sizeof(ulong), mask);
    }

    /// <summary>Lets the calling thread run on any of the process's CPUs again.</summary>
    public static void Unpin()
    {
        if (s_all is null) return;
        SchedSetAffinity(0, MaskWords * sizeof(ulong), s_all);
    }
}
