namespace Computerwelt.Emulation.Python.Runtime;

/// <summary>
/// A resource limit — time or memory — ended the run.
/// </summary>
/// <remarks>
/// <para>
/// Deliberately not a <see cref="PyRaise"/>: the machine's handlers catch only that, so no
/// <c>except</c> or <c>finally</c> in the program sees this one. Upstream makes the same
/// choice for the same reason — a program that could catch a <c>MemoryError</c> could keep
/// the memory it was refused, and one that could catch its timeout could run forever.
/// </para>
/// <para>
/// Whoever started the run turns it into the run's result, carrying <see cref="Exception"/>
/// as the uncaught error, so it never reaches the host as a host exception.
/// </para>
/// </remarks>
public sealed class ResourceLimitExceededException(PyException exception) : Exception(exception.Message)
{
    /// <summary>The Python error the run ends with: <c>MemoryError</c> or <c>TimeoutError</c>.</summary>
    public PyException Exception { get; } = exception;
}
