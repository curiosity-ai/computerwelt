using System.Runtime.CompilerServices;

namespace Computerwelt.Emulation.Bash;

/// <summary>
/// The backstop behind every depth cap: refuses to recurse once the host stack is nearly
/// spent.
/// </summary>
/// <remarks>
/// <para>
/// A stack overflow in .NET cannot be caught — it ends the process, and with it every other
/// tenant the host was serving. The parsers and evaluators cap their own nesting where the
/// shell defines a cap; this covers the recursions no cap anticipated (a word nested inside
/// a word inside a word) by turning the last of the stack into the same limit error a
/// configured cap raises.
/// </para>
/// <para>
/// The probe reads the thread's stack bounds and compares, so it is cheap enough for every
/// level of a recursion.
/// </para>
/// </remarks>
internal static class HostStack
{
    /// <summary>Throws <see cref="LimitExceededException"/> when too little stack is left to recurse.</summary>
    /// <param name="limit">The nesting limit to name in the error.</param>
    public static void Ensure(long limit = 100)
    {
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw new LimitExceededException("max_nesting_depth", limit);
        }
    }
}
