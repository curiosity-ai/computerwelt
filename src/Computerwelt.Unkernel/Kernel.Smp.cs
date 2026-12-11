// Port of js/core/kernel.ts and js/core/cpu.ts: the CPUs of an SMP kernel,
// and the guest memory they share.
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;

namespace Computerwelt.Unkernel;

public sealed partial class Kernel
{
    /// <summary>The most CPUs the SMP kernel runs on (cpu.ts MAX_CPUS, NR_CPUS of kw_smp.config).</summary>
    public const int MaxCpus = 16;

    /// <summary>
    /// The most guest memory: what a 32-bit kernel addresses (4 GiB, less the page the
    /// kernel cannot map); a wasm64 kernel is held to the same, as upstream's hosts are.
    /// </summary>
    public const int MaxMemoryMiB = 4095;

    /// <summary>
    /// COMPUTERWELT_UNKERNEL_MEMORY=array keeps guest memory in a managed byte[] (at most
    /// 2047 MiB, no copy-on-write forks): the backing before the mapped one, for comparing them.
    /// </summary>
    static readonly bool s_arrayMemory = Environment.GetEnvironmentVariable("COMPUTERWELT_UNKERNEL_MEMORY") == "array";

    /// <summary>The mapped region guest memory lives in (null: a managed array).</summary>
    internal MappedMemory? Mapping { get; private set; }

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
        long pages = bytes / 65536;
        var type = new MemoryType(new Limits(kmod.IsMemory64 ? AddrType.I64 : AddrType.I32, pages, pages, kmod.IsSharedMemory));
        if (s_arrayMemory)
        {
            if (bytes > Array.MaxLength)
                throw new ArgumentOutOfRangeException(nameof(KernelOptions.MemoryMiB), mib, "guest memory in a managed array (COMPUTERWELT_UNKERNEL_MEMORY=array): at most 2047 MiB");
            return new MemoryInstance(type);
        }
        if (bytes > (long)MaxMemoryMiB << 20)
            throw new ArgumentOutOfRangeException(nameof(KernelOptions.MemoryMiB), mib, $"guest memory: at most {MaxMemoryMiB} MiB");
        Mapping = _opts.Restore?.CopyOnWriteMemory() ?? MappedMemory.Create(bytes);
        return new MemoryInstance(type, Mapping);
    }
}
