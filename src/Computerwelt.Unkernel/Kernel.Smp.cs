// Port of js/core/kernel.ts and js/core/cpu.ts: the CPUs of an SMP kernel.
namespace Computerwelt.Unkernel;

public sealed partial class Kernel
{
    /// <summary>The most CPUs the SMP kernel runs on (cpu.ts MAX_CPUS, NR_CPUS of kw_smp.config).</summary>
    public const int MaxCpus = 16;
}
