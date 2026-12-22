using System.Runtime.ExceptionServices;

namespace Computerwelt.Emulation.Bash.Builtins;

/// <summary>Sorting whose comparisons may end the run.</summary>
internal static class GuardedSort
{
    /// <summary>
    /// Runs a sort. The library wraps whatever a comparison throws; a limit or a cancellation is
    /// passed on as itself.
    /// </summary>
    public static T Run<T>(Func<T> sort)
    {
        try
        {
            return sort();
        }
        catch (InvalidOperationException e) when (e.InnerException is ShellException or OperationCanceledException)
        {
            ExceptionDispatchInfo.Throw(e.InnerException);
            throw;
        }
    }
}
