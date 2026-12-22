using Computerwelt.Emulation.Python.Runtime;
using Computerwelt.Playwright.Interop;

namespace Computerwelt.Playwright.Api;

/// <summary>
/// Base of every object <c>playwright.sync_api</c> hands a script.
/// </summary>
/// <remarks>
/// <para>
/// Each is a thin view onto one driver object. They hold no copies of what the browser
/// knows — <c>page.url</c> asks the driver every time — because a script's picture of the
/// page has to be the page's, not a snapshot from whenever the wrapper was built.
/// </para>
/// <para>
/// Attributes are answered by name rather than reflected, which is what keeps the reachable
/// surface a list somebody wrote: a method absent from the switch is absent from the API,
/// and a script gets <c>AttributeError</c> instead of something half-implemented.
/// </para>
/// </remarks>
internal abstract class PlaywrightObject : PyObject
{
    protected PlaywrightObject(Bridge bridge) => Bridge = bridge;

    /// <summary>The run's environment and the host's browser session.</summary>
    protected Bridge Bridge { get; }

    /// <inheritdoc />
    public override string Repr() => $"<{TypeName}>";

    /// <summary>Builds a bound method, named as a traceback would spell it.</summary>
    protected PyObject Method(string name, Func<Arguments, PyObject> body) =>
        new PyBuiltinFunction(
            $"{TypeName}.{name}",
            (positional, keywords) => body(new Arguments($"{TypeName}.{name}", positional, keywords)));

    /// <summary>Builds a bound method that returns nothing, as most actions do.</summary>
    protected PyObject Action(string name, Action<Arguments> body) =>
        Method(name, arguments =>
        {
            body(arguments);
            return PyNone.Instance;
        });

    /// <summary>
    /// Text a page or a server wrote, as the answer to <paramref name="name"/>: a <c>str</c>, or
    /// <c>None</c> when there is none, refused over <see cref="PlaywrightOptions.MaxTransferBytes"/>.
    /// </summary>
    /// <remarks>
    /// Whatever a page decides the size of is answered through this and its siblings, never as a value
    /// built on the spot. <c>TransferCoverageTests</c> lists the members, and fails on one it does not know.
    /// </remarks>
    protected PyObject Held(string name, string? text) =>
        text is null ? PyNone.Instance : new PyStr(Bridge.Bounded(text, $"{TypeName}.{name}"));

    /// <summary>A list of texts, held to the cap in total.</summary>
    protected PyObject Held(string name, IEnumerable<string> texts)
    {
        var all = texts.ToArray();

        Bridge.Bounded(all, $"{TypeName}.{name}");
        return Values.FromStrings(all);
    }

    /// <summary>A mapping of texts - headers - held to the cap in total, its keys included.</summary>
    protected PyObject Held(string name, IEnumerable<KeyValuePair<string, string>> entries)
    {
        var all = entries.ToArray();

        Bridge.Bounded(all.SelectMany(static e => new[] { e.Key, e.Value }), $"{TypeName}.{name}");
        return Values.FromMapping(all);
    }

    /// <summary>Bytes, held to the cap.</summary>
    protected PyObject Held(string name, byte[] bytes) =>
        bytes.Length > Bridge.Options.MaxTransferBytes ? throw Bridge.OverLimit($"{TypeName}.{name}") : new PyBytes(bytes);

    /// <summary>
    /// Reports that a member exists upstream and is not implemented here.
    /// </summary>
    /// <remarks>
    /// Used where the absence would otherwise be mistaken for a typo. A script that reaches
    /// for one of these is told what it asked for and why it is not available, which is a
    /// better answer than an <c>AttributeError</c> naming a method the documentation says
    /// exists.
    /// </remarks>
    protected PyObject Unsupported(string name, string reason) =>
        new PyBuiltinFunction($"{TypeName}.{name}", (_, _) =>
            throw Errors.Fail($"{TypeName}.{name}() is not available in this sandbox: {reason}"));
}
