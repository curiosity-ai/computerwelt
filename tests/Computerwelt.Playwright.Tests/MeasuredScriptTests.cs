using System.Text.Json;
using System.Text.RegularExpressions;
using Computerwelt.Emulation.Python.Runtime;
using Computerwelt.Playwright.Interop;
using Microsoft.Playwright;
using Xunit;

namespace Computerwelt.Playwright.Tests;

/// <summary>
/// The wrapper a script's expression is evaluated in: a string over the cap never leaves the page, and
/// in every other respect it is the driver's own evaluate.
/// </summary>
[Collection(BrowserCollection.Name)]
public sealed partial class MeasuredScriptTests : IAsyncLifetime
{
    private readonly BrowserFixture _browser;
    private PlaywrightScope? _scope;
    private IPage? _page;

    public MeasuredScriptTests(BrowserFixture browser) => _browser = browser;

    private static bool Skipped =>
        Environment.GetEnvironmentVariable("COMPUTERWELT_SKIP_PLAYWRIGHT") == "1";

    public async Task InitializeAsync()
    {
        if (Skipped)
        {
            return;
        }

        Assert.True(_browser.Unavailable is null, _browser.Unavailable);
        _scope = _browser.Session!.CreateScope();

        var context = await _scope.NewContextAsync("chromium", new BrowserNewContextOptions());

        _page = await context.NewPageAsync();
        await _page.SetContentAsync("<p id='one'>one</p><p>two</p>");
    }

    public async Task DisposeAsync()
    {
        if (_scope is not null)
        {
            await _scope.DisposeAsync();
        }
    }

    // The driver's line numbers inside its own script differ by which path called the page's code.
    [GeneratedRegex(@"UtilityScript\.evaluate \(<anonymous>:\d+:\d+\)")]
    private static partial Regex DriverPosition();

    private static async Task<string> OutcomeAsync(Func<Task<JsonElement?>> call)
    {
        try
        {
            return (await call())?.GetRawText() ?? "undefined";
        }
        catch (PlaywrightException exception)
        {
            return DriverPosition().Replace(exception.Message, "UtilityScript.evaluate");
        }
    }

    [Theory]
    [InlineData("'aaaaa'")]
    [InlineData("() => 'aaaaa'")]
    [InlineData("Promise.resolve('aaaaa')")]
    [InlineData("async () => 'aaaaa'")]
    public async Task A_string_over_the_cap_is_replaced_in_the_page(string expression)
    {
        if (Skipped)
        {
            return;
        }

        var script = new MeasuredScript(expression, null, limit: 4, onTarget: false);
        JsonElement? crossed = null;

        await Assert.ThrowsAsync<PyRaise>(() => script.RunAsync(
            async (wrapped, argument) => crossed = await _page!.EvaluateAsync<JsonElement?>(wrapped, argument)));

        // What the driver handed this process is the marker, not the string.
        Assert.StartsWith("over:", crossed?.GetString(), StringComparison.Ordinal);

        var fits = new MeasuredScript(expression, null, limit: 5, onTarget: false);

        Assert.Equal("aaaaa", (await fits.RunAsync((wrapped, argument) => _page!.EvaluateAsync<JsonElement?>(wrapped, argument)))?.GetString());
    }

    [Theory]
    [InlineData("1 + 1")]
    [InlineData("undefined")]
    [InlineData("null")]
    [InlineData("  x => x  ")]
    [InlineData("function (x) { return [arguments.length, x, this === window]; }")]
    [InlineData("async function named(x) { return x; }")]
    [InlineData("var q = 3; q + 1")]
    [InlineData("({ a: [1, { b: 'c' }], d: undefined, f: new Date(0) })")]
    [InlineData("({ toJSON: () => 'json' })")]
    [InlineData("({ then: done => done('thenable') })")]
    [InlineData("document.body")]
    [InlineData("() => window")]
    [InlineData("() => { throw new Error('boom'); }")]
    [InlineData("async () => { await 0; throw new TypeError('later'); }")]
    [InlineData("Promise.reject(new RangeError('no'))")]
    [InlineData("throw 5")]
    [InlineData("nope.x")]
    [InlineData("1 +")]
    [InlineData("(() => { let reads = 0; const o = { get then() { reads++; }, get reads() { return reads; } }; return o; })()")]
    [InlineData("(() => { let seen = 0; return { get v() { return ++seen; } }; })()")]
    public async Task Everything_else_comes_back_as_the_driver_gives_it(string expression)
    {
        if (Skipped)
        {
            return;
        }

        var argument = new object?[] { 1, null, "two" };

        var expected = await OutcomeAsync(() => _page!.EvaluateAsync<JsonElement?>(expression, argument));
        var actual = await OutcomeAsync(() => new MeasuredScript(expression, argument, limit: 1_000, onTarget: false)
            .RunAsync((wrapped, value) => _page!.EvaluateAsync<JsonElement?>(wrapped, value)));

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task An_expression_on_an_element_is_given_the_element_and_the_argument()
    {
        if (Skipped)
        {
            return;
        }

        var one = new MeasuredScript("function (e, x) { return e.textContent + x + arguments.length; }", "!", limit: 1_000, onTarget: true);
        var all = new MeasuredScript("(e, x) => e.length + x", 1, limit: 1_000, onTarget: true);

        Assert.Equal(
            await OutcomeAsync(() => _page!.EvalOnSelectorAsync<JsonElement?>("#one", "function (e, x) { return e.textContent + x + arguments.length; }", "!")),
            await OutcomeAsync(() => one.RunAsync((script, value) => _page!.EvalOnSelectorAsync<JsonElement?>("#one", script, value))));
        Assert.Equal("3", await OutcomeAsync(() => all.RunAsync((script, value) => _page!.EvalOnSelectorAllAsync<JsonElement?>("p", script, value))));
    }

    [Fact]
    public async Task The_expression_runs_once_whether_or_not_its_result_fits()
    {
        if (Skipped)
        {
            return;
        }

        foreach (var limit in new[] { 1, 1_000 })
        {
            await _page!.EvaluateAsync("window.runs = 0");
            await OutcomeAsyncIgnoringRefusal(new MeasuredScript("window.runs++; 'result'", null, limit, onTarget: false));
            Assert.Equal(1, await _page!.EvaluateAsync<int>("window.runs"));
        }
    }

    private async Task OutcomeAsyncIgnoringRefusal(MeasuredScript script)
    {
        try
        {
            await script.RunAsync((wrapped, value) => _page!.EvaluateAsync<JsonElement?>(wrapped, value));
        }
        catch (PyRaise)
        {
        }
    }

    [Fact]
    public async Task A_page_whose_policy_forbids_eval_is_evaluated_in_as_before()
    {
        if (Skipped)
        {
            return;
        }

        await _page!.SetContentAsync(
            "<meta http-equiv='Content-Security-Policy' content=\"script-src 'self'; require-trusted-types-for 'script'\"><p>strict</p>");

        const string EXPRESSION = "() => document.querySelector('p').textContent";

        Assert.Equal(
            await OutcomeAsync(() => _page!.EvaluateAsync<JsonElement?>(EXPRESSION)),
            await OutcomeAsync(() => new MeasuredScript(EXPRESSION, null, limit: 1_000, onTarget: false)
                .RunAsync((wrapped, value) => _page!.EvaluateAsync<JsonElement?>(wrapped, value))));
    }
}
