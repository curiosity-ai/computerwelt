using System.Text.RegularExpressions;

namespace Computerwelt.Emulation.Python.Runtime;

/// <summary>
/// A regular expression whose matches take no longer than they may: the engine's own limit, or
/// what the running program has left when that is less.
/// </summary>
/// <remarks>
/// <para>
/// .NET cannot interrupt a match, only time it out, and the timeout belongs to the compiled
/// expression. So a program close to its deadline is matched with a copy compiled for less. The
/// copies are for a limit halved, and halved again, so that a loop of matches compiles a few of
/// them and not one per match; a match may outlast the deadline by as much as was left.
/// </para>
/// <para>
/// The two ways to run out are different errors. A match that reaches the engine's own limit is
/// upstream's <c>re.PatternError</c>, which a program can catch; one that reaches the program's
/// deadline is the end of the run.
/// </para>
/// <para>Safe to share between threads: the copy last used is kept, and replacing it is atomic.</para>
/// </remarks>
internal sealed class BoundedRegex(string pattern, RegexOptions options, TimeSpan most)
{
    private Regex? _clamped;

    /// <summary>The expression with the engine's own limit.</summary>
    public Regex Full { get; } = new(pattern, options, most);

    /// <summary>The matches in <paramref name="subject"/>, found as they are asked for, with the clock checked at each.</summary>
    public IEnumerable<Match> Matches(string subject)
    {
        for (var match = Match(subject); match.Success; match = Timed(match.NextMatch))
        {
            yield return match;
        }
    }

    /// <summary>The first match, or an unsuccessful one.</summary>
    public Match Match(string subject)
    {
        var regex = Current();
        return Timed(() => regex.Match(subject));
    }

    /// <summary>Whether <paramref name="subject"/> matches anywhere.</summary>
    public bool IsMatch(string subject) => Match(subject).Success;

    private Regex Current()
    {
        var left = VirtualMachine.TimeLeft(most);

        if (left >= most)
        {
            return Full;
        }

        var limit = most;

        while (limit / 2 >= left)
        {
            limit /= 2;
        }

        if (limit == most)
        {
            return Full;
        }

        if (_clamped is not { } clamped || clamped.MatchTimeout != limit)
        {
            _clamped = clamped = new Regex(pattern, options, limit);
        }

        return clamped;
    }

    private Match Timed(Func<Match> step)
    {
        VirtualMachine.Running?.CheckClock();

        try
        {
            return step();
        }
        catch (RegexMatchTimeoutException timeout)
        {
            VirtualMachine.Running?.Checkpoint();

            // A copy's limit is never less than what was left, so the deadline is here or, by
            // the engine's coarser clock, a moment away: the run ends by it, not by this.
            while (timeout.MatchTimeout < most && VirtualMachine.Running is { } machine)
            {
                Thread.Sleep(1);
                machine.Checkpoint();
            }

            throw;
        }
    }
}
