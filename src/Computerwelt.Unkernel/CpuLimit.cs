// Port of js/core/cpu.ts: MAX_CPUS, CpuLimitReason, CpuLimit.
namespace Computerwelt.Unkernel;

/// <summary>Why a kernel runs on fewer CPUs than asked for (cpu.ts CpuLimitReason).</summary>
public enum CpuLimitReason
{
    /// <summary>More than <see cref="Kernel.MaxCpus"/> asked: the kernel gets that many.</summary>
    Max,
    /// <summary>
    /// The module's bundle carries the SMP kernel, but the module given is the UP kernel
    /// (upstream: a WebAssembly.Module compiled without loadKernelModule(source, { smp: true })).
    /// Here <see cref="KernelModule.Smp"/> is derived when more than one CPU is asked, so only a
    /// host that refuses the derivation reaches this. One CPU.
    /// </summary>
    ModuleNotSmp,
    /// <summary>No SMP kernel at all: one CPU.</summary>
    KernelNotSmp,
    /// <summary>Upstream's browser page that is not cross-origin isolated; never here.</summary>
    NotIsolated,
    /// <summary>Upstream's browser main thread; never here.</summary>
    NotWorker,
    /// <summary>A platform or engine without what CPU threads need: one CPU.</summary>
    Unsupported,
    /// <summary>The guest's memory holds kwemu's state for fewer CPUs (<see cref="Kernel.CpusThatFit"/>).</summary>
    Memory,
}

/// <summary>The kernel got fewer CPUs than <see cref="Requested"/> (cpu.ts CpuLimit, stats().cpuLimit).</summary>
public sealed record CpuLimit(int Requested, CpuLimitReason Reason)
{
    /// <summary>The reason as upstream spells it: max, module-not-smp, kernel-not-smp, not-isolated, not-worker, unsupported.</summary>
    public string ReasonName => Reason switch
    {
        CpuLimitReason.Max => "max",
        CpuLimitReason.Memory => "memory",
        CpuLimitReason.ModuleNotSmp => "module-not-smp",
        CpuLimitReason.KernelNotSmp => "kernel-not-smp",
        CpuLimitReason.NotIsolated => "not-isolated",
        CpuLimitReason.NotWorker => "not-worker",
        _ => "unsupported",
    };
}
