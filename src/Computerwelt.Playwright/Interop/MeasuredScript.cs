using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace Computerwelt.Playwright.Interop;

/// <summary>
/// A script's expression, run in the page so that a string over the transfer cap is turned away
/// there instead of being copied into this process first.
/// </summary>
/// <remarks>
/// <para>
/// The expression is evaluated once, by a function that treats it as the driver would: normalised the
/// same way, evaluated in the page's global scope, called when it is a function, awaited when it is a
/// promise. When what comes out is a string longer than the cap, a marker comes back in its place.
/// A string's UTF-8 is never shorter than its length, so only a string the check on this side
/// (<see cref="Values.FromScript"/>) would refuse as well is turned away.
/// </para>
/// <para>
/// Only a string is measured. Measuring an object means walking it, which a proxy or a getter in the
/// page would notice, and the driver walks it a second time to send it; an object is held to the cap on
/// this side alone, once it has arrived. So is a string from a page that replaced <c>Promise</c>.
/// </para>
/// </remarks>
internal sealed partial class MeasuredScript
{
    // The names are what Restore recognises the wrapper's own stack frames by.
    private const string BODY = """
        {
          const held = v => typeof v === 'string' && v.length > limit ? over : v;
          const computerweltSettled = async p => held(await p);
          let r = globalThis.eval(source);
          if (typeof r === 'function') r = r(PARAMETERS);
          return typeof Promise === 'function' && r instanceof Promise ? computerweltSettled(r) : held(r);
        }
        """;

    private static readonly string OnPage =
        "(function computerweltMeasured([source, arg, limit, over]) " + BODY.Replace("PARAMETERS", "arg", StringComparison.Ordinal) + ")";

    private static readonly string OnTarget =
        "(function computerweltMeasured(target, [source, arg, limit, over]) " + BODY.Replace("PARAMETERS", "target, arg", StringComparison.Ordinal) + ")";

    private readonly string _over = $"over:{Guid.NewGuid():N}";
    private readonly long _limit;

    /// <param name="expression">The script's expression, as it was given.</param>
    /// <param name="argument">Its argument, already in the shape the driver sends.</param>
    /// <param name="limit">The longest string to let through.</param>
    /// <param name="onTarget">Whether the driver passes an element, or a list of them, before the argument.</param>
    public MeasuredScript(string expression, object? argument, long limit, bool onTarget)
    {
        _limit = limit;
        Expression = onTarget ? OnTarget : OnPage;
        Argument = new object?[] { Normalize(expression), argument, limit, _over };
    }

    /// <summary>The expression to hand the driver.</summary>
    public string Expression { get; }

    /// <summary>The argument to hand it with.</summary>
    public object Argument { get; }

    /// <summary>Runs it through <paramref name="evaluate"/>, one of the driver's evaluate calls.</summary>
    public async Task<JsonElement?> RunAsync(Func<string, object, Task<JsonElement?>> evaluate)
    {
        JsonElement? result;

        try
        {
            result = await evaluate(Expression, Argument).ConfigureAwait(false);
        }
        catch (PlaywrightException exception) when (exception.Message.Contains("computerwelt", StringComparison.Ordinal))
        {
            throw new PlaywrightException(Restore(exception.Message), exception);
        }

        if (result is { ValueKind: JsonValueKind.String } text && text.ValueEquals(_over))
        {
            throw Values.OverLimit(_limit);
        }

        return result;
    }

    // What the driver does to an expression before evaluating it: a function declaration is not an
    // expression until it is in parentheses.
    private static string Normalize(string expression)
    {
        var trimmed = expression.Trim().Trim('\uFEFF').Trim();

        return FunctionStart().IsMatch(trimmed) ? $"({trimmed})" : trimmed;
    }

    /// <summary>Takes the wrapper's own frames out of a page error's stack, which the message carries.</summary>
    internal static string Restore(string message) =>
        OwnFrame().Replace(NestedLocation().Replace(message, "$1"), string.Empty);

    [GeneratedRegex(@"^(async)?\s*function(\s|\()")]
    private static partial Regex FunctionStart();

    // `eval at computerweltMeasured (eval at evaluate (:311:30))`: the inner location is the one the frame
    // would have had.
    [GeneratedRegex(@"eval at computerweltMeasured \((eval at [^()]*\([^()]*\))\)")]
    private static partial Regex NestedLocation();

    [GeneratedRegex(@"\n[ \t]*at (async )?computerwelt(Measured|Settled) \([^\n]*")]
    private static partial Regex OwnFrame();
}
