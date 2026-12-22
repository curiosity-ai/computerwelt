using System.Text.RegularExpressions;
using Computerwelt.Emulation.Python.Parsing;

namespace Computerwelt.Emulation.Python.Runtime;

/// <summary>
/// Turns a .NET exception thrown by the interpreter's own C# — a builtin, a module, a host
/// function — into the Python exception the program sees instead.
/// </summary>
/// <remarks>
/// <para>
/// The machine's handlers catch <see cref="PyRaise"/>. Anything else thrown under a frame
/// used to leave the run as a host exception: <c>chr(-1)</c> reaching .NET's own range
/// check, a checked conversion overflowing, a regular expression timing out. That is the
/// sandbox leaking, not an error the program can handle — so every frame translates what
/// it catches here, and the program gets a Python exception it can <c>except</c>.
/// </para>
/// <para>
/// Call sites where CPython names a specific error raise it themselves; this is the
/// backstop for the ones nobody anticipated, and it picks the nearest Python family by the
/// .NET type: an overflow is an <c>OverflowError</c>, a bad argument a <c>ValueError</c>, a
/// missing index an <c>IndexError</c>, a regular expression failing at match time
/// upstream's <c>re.PatternError</c>, and anything else a <c>RuntimeError</c>.
/// </para>
/// <para>
/// A few exceptions are not the program's to catch and pass through untouched: the run's
/// cancellation, a resource limit (<see cref="ResourceLimitExceededException"/>), the host
/// running out of memory, and the interpreter's own internal signals. Whoever started the
/// run turns those into its result.
/// </para>
/// </remarks>
internal static class HostErrors
{
    /// <summary>
    /// The Python exception <paramref name="failure"/> becomes, or null when it must pass
    /// through untranslated.
    /// </summary>
    public static PyException? Translate(Exception failure) => failure switch
    {
        PyRaise => null,
        OperationCanceledException => null,
        ResourceLimitExceededException => null,
        OutOfMemoryException => null,
        PyList.UnorderedPair => null,
        ThreadInterruptedException => null,

        PythonSyntaxError syntax => new PyException(PyExceptionType.SyntaxError, syntax.Message),

        // A host stack nearly spent is a recursion too deep, whichever code noticed it.
        InsufficientExecutionStackException => new PyException(
            PyExceptionType.RecursionError, "maximum recursion depth exceeded"),

        // Upstream's engine has a backtracking limit where .NET has a match timeout, and a
        // match that hits it raises re.PatternError there; so it does here. CPython has
        // neither and would simply run for as long as the backtracking takes.
        RegexMatchTimeoutException => new PyException(
            PyExceptionType.PatternError,
            "Error executing regex: Max limit for backtracking count exceeded"),
        RegexParseException parse => new PyException(PyExceptionType.PatternError, Clean(parse.Message)),

        OverflowException overflow => new PyException(PyExceptionType.OverflowError, Clean(overflow.Message)),
        DivideByZeroException => new PyException(PyExceptionType.ZeroDivisionError, "division by zero"),
        ArgumentException argument => new PyException(PyExceptionType.ValueError, Clean(argument.Message)),
        FormatException format => new PyException(PyExceptionType.ValueError, Clean(format.Message)),
        IndexOutOfRangeException => new PyException(PyExceptionType.IndexError, "index out of range"),
        KeyNotFoundException missing => new PyException(PyExceptionType.KeyError, Clean(missing.Message)),
        InvalidCastException cast => new PyException(PyExceptionType.TypeError, Clean(cast.Message)),
        UnauthorizedAccessException denied => new PyException(PyExceptionType.PermissionError, Clean(denied.Message)),
        IOException io => new PyException(PyExceptionType.OSError, Clean(io.Message)),
        AggregateException { InnerExceptions.Count: 1 } aggregate => Translate(aggregate.InnerExceptions[0]),
        _ => new PyException(PyExceptionType.RuntimeError, Clean(failure.Message)),
    };

    /// <summary>
    /// What a <c>Sort</c> of the host's was carrying out of a comparison, or null when
    /// <paramref name="failure"/> is that sort's own.
    /// </summary>
    /// <remarks>
    /// <c>List.Sort</c> and <c>Array.Sort</c> wrap whatever their comparison throws. A comparison
    /// that calls <c>__lt__</c> throws the program's own errors — and the limits and the
    /// cancellation, which wrapped would be translated into something the program can catch.
    /// </remarks>
    public static Exception? Carried(InvalidOperationException failure) =>
        failure.InnerException is PyRaise or OperationCanceledException or ResourceLimitExceededException or OutOfMemoryException
            ? failure.InnerException
            : null;

    /// <summary>
    /// A .NET message without the parameter name .NET appends, which names a C# argument
    /// the program never saw.
    /// </summary>
    private static string Clean(string message)
    {
        var at = message.IndexOf(" (Parameter '", StringComparison.Ordinal);
        return at >= 0 ? message[..at] : message;
    }
}
