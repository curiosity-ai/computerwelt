// Port of ExitKind and ExitResult (js/core/kernel.ts).
namespace Computerwelt.Unkernel;

/// <summary>How a kernel run ended.</summary>
public enum ExitKind
{
    /// <summary>An orderly power-off (code 0), halt (1) or restart (2).</summary>
    Halt,
    /// <summary>A kernel panic (code 253).</summary>
    Panic,
    /// <summary>A wasm trap or a host exception inside the kernel (code 254).</summary>
    Trap,
    /// <summary>A host runtime invariant broke (code 255).</summary>
    Fatal,
    /// <summary>The host stopped the kernel (<see cref="Kernel.Stop"/>), or a limit did.</summary>
    Stopped,
}

/// <summary>How a kernel run ended: the code, a reason and its kind.</summary>
public sealed record ExitResult(int Code, string Reason, ExitKind Kind, Exception? Error = null);

/// <summary>
/// Unwinds a kernel stack that will never run again (js/core/wasi.ts
/// STACK_DROPPED): a parked task of a stopped kernel, the previous task of a
/// switch away from a dead one, or the stack that called proc_exit. It runs
/// no kernel code on its way out.
/// </summary>
public sealed class StackDroppedException() : Exception("unkernel stack dropped");
