// What the host reads in, and adds to, the kernel's command line: kwemu's code
// caches (js/core/instance.ts codeCacheArg, kernel.ts boot()) and the CPUs it
// keeps offline (kernel.ts cmdlineMaxCpus).
//
// kw.cache=MiB is the most kwemu's caches of decoded and compiled code may
// take on each CPU, struct kw_cpu included (include/kw_emu.h KW_CPU_SIZE,
// KW_CPU_SIZE_MAX). The caches start with 9 MiB, and a CPU takes the rest once,
// when it keeps compiling again what they dropped; until then the guest uses it
// (arch/wasm/mm/tlb.c kw_cache_lend()).
using System.Globalization;

namespace Computerwelt.Unkernel;

public sealed partial class Kernel
{
    /// <summary>The sizes kw.cache= takes, in MiB (kw_emu.h KW_CPU_SIZE and KW_CPU_SIZE_MAX).</summary>
    public const int MinCodeCacheMiB = 9, MaxCodeCacheMiB = 24;

    /// <summary>The command line this kernel boots with.</summary>
    string _cmdline = "";

    /// <summary>The kernel's own arguments in <paramref name="cmdline"/>: those before "--" (what follows is init's).</summary>
    static IEnumerable<string> KernelArgs(string cmdline) =>
        cmdline.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).TakeWhile(a => a != "--");

    /// <summary><paramref name="cmdline"/> with kw.cache= for <see cref="KernelOptions.CodeCacheMiB"/>, before a "--".</summary>
    internal static string WithCodeCache(string cmdline, int? mib)
    {
        if (mib is not int n) return cmdline;
        if (n is < MinCodeCacheMiB or > MaxCodeCacheMiB)
            throw new ArgumentOutOfRangeException(nameof(KernelOptions.CodeCacheMiB), n, $"CodeCacheMiB: from {MinCodeCacheMiB} to {MaxCodeCacheMiB}");
        string arg = "kw.cache=" + n.ToString(CultureInfo.InvariantCulture);
        if (cmdline.Length == 0) return arg;
        if (cmdline == "--" || cmdline.StartsWith("-- ", StringComparison.Ordinal)) return arg + " " + cmdline;
        int at = cmdline.IndexOf(" -- ", StringComparison.Ordinal);
        if (at < 0 && cmdline.EndsWith(" --", StringComparison.Ordinal)) at = cmdline.Length - 3;
        return at < 0 ? cmdline + " " + arg : cmdline[..at] + " " + arg + cmdline[at..];
    }

    /// <summary>
    /// The MiB of CPU 0's kwemu state a boot must have room for: the last kw.cache= the kernel
    /// takes, else 9 (its own default is more only where far more is free).
    /// </summary>
    internal static int CodeCacheOf(string cmdline)
    {
        int cache = MinCodeCacheMiB;
        foreach (string a in KernelArgs(cmdline))
        {
            if (a.StartsWith("kw.cache=", StringComparison.Ordinal)
                && int.TryParse(a.AsSpan(9), NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n is >= MinCodeCacheMiB and <= MaxCodeCacheMiB)
                cache = n;
        }
        return cache;
    }

    /// <summary>The CPUs <paramref name="cmdline"/> lets the kernel start: nosmp, maxcpus= and nr_cpus= (cmdlineMaxCpus).</summary>
    internal static int CmdlineMaxCpus(string cmdline)
    {
        int max = int.MaxValue, possible = int.MaxValue;
        foreach (string a in KernelArgs(cmdline))
        {
            if (a == "nosmp") max = 1;
            else if (a.StartsWith("maxcpus=", StringComparison.Ordinal) && int.TryParse(a.AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out int m)) max = Math.Max(1, m);
            else if (a.StartsWith("nr_cpus=", StringComparison.Ordinal) && int.TryParse(a.AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0) possible = n;
        }
        return Math.Min(max, possible);
    }
}
