using System.Diagnostics;
using System.Text;
using Computerwelt.Emulation.Bash;
using Computerwelt.Emulation.Python;
using Microsoft.Playwright;
using Xunit;

namespace Computerwelt.Playwright.Tests;

/// <summary>
/// What a hostile or careless script cannot do to the host or to the browser other tenants share:
/// hold a run past its time, keep calling after it was cancelled, fill the browser with popups,
/// pull more than the transfer cap into the sandbox, or save a download to the host's disk.
/// </summary>
[Collection(BrowserCollection.Name)]
public sealed class SecurityTests
{
    private const string FOREVER = """
        from playwright.sync_api import sync_playwright

        with sync_playwright() as p:
            page = p.chromium.launch().new_page()
            try:
                page.evaluate("new Promise(() => {})")
            except Exception as failure:
                print('caught', type(failure).__name__)
            print('after')
        """;

    private readonly BrowserFixture _browser;

    public SecurityTests(BrowserFixture browser) => _browser = browser;

    private static bool Skipped =>
        Environment.GetEnvironmentVariable("COMPUTERWELT_SKIP_PLAYWRIGHT") == "1";

    private PlaywrightSession Session()
    {
        Assert.True(_browser.Unavailable is null, _browser.Unavailable);
        return _browser.Session!;
    }

    private static async Task<ExecResult> RunAsync(Bash bash, string program)
    {
        await bash.FileSystem.WriteFileAsync(VPath.Parse("/run.py"), Encoding.UTF8.GetBytes(program));
        return await bash.ExecAsync("python /run.py");
    }

    [Fact]
    public async Task A_promise_that_never_settles_cannot_outlive_the_shells_timeout()
    {
        if (Skipped)
        {
            return;
        }

        var session = Session();
        var before = session.OpenContexts;

        var bash = Bash.CreateBuilder()
            .WithWorkingDirectory("/")
            .WithLimits(new Emulation.Bash.ExecutionLimits { Timeout = TimeSpan.FromSeconds(3) })
            .WithPlaywright(session)
            .Build();

        var clock = Stopwatch.StartNew();
        var result = await RunAsync(bash, FOREVER);

        // The run ended at its deadline, and the program could neither catch that nor go on after it.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"took {clock.Elapsed}");
        Assert.NotEqual(0, result.ExitCode);
        Assert.DoesNotContain("caught", result.Stdout.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("after", result.Stdout.ToString(), StringComparison.Ordinal);

        // And what it had open went back.
        Assert.Equal(before, session.OpenContexts);
    }

    [Fact]
    public async Task A_python_runs_deadline_ends_a_pending_driver_call_as_an_uncatchable_TimeoutError()
    {
        if (Skipped)
        {
            return;
        }

        var session = Session();
        var before = session.OpenContexts;
        var runner = new PythonRunner(new Emulation.Python.Runtime.ExecutionLimits { Timeout = TimeSpan.FromSeconds(2) })
            .WithPlaywright(session);

        var result = await Task.Run(() => runner.Run(FOREVER));

        Assert.False(result.Succeeded);
        Assert.Equal("TimeoutError", result.Exception?.ExceptionType.Name);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Equal(before, session.OpenContexts);
    }

    [Fact]
    public async Task Cancelling_a_run_ends_a_pending_driver_call_and_the_program_cannot_catch_it()
    {
        if (Skipped)
        {
            return;
        }

        var session = Session();
        var before = session.OpenContexts;
        var runner = new PythonRunner().WithPlaywright(session);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var clock = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Task.Run(() => runner.Run(FOREVER, "<stdin>", cancellation.Token)));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"took {clock.Elapsed}");
        Assert.Equal(before, session.OpenContexts);
    }

    [Fact]
    public async Task With_no_deadline_a_call_with_no_driver_timeout_still_ends_as_a_TimeoutError()
    {
        if (Skipped)
        {
            return;
        }

        await using var session = await PlaywrightSession.CreateAsync(BrowserFixture.Options with
        {
            DefaultTimeout = 1_000,
            LaunchTimeout = 30_000,
        });

        await session.GetBrowserAsync("chromium");

        // Launched already, so the wait is the evaluate's: the ceiling is the longer driver timeout
        // and a few seconds; this test tolerates the launch timeout's 30.
        var runner = new PythonRunner().WithPlaywright(session);
        var clock = Stopwatch.StartNew();

        var result = await Task.Run(() => runner.Run(FOREVER.Replace("except Exception", "except TimeoutError", StringComparison.Ordinal)
            .Replace("from playwright.sync_api import sync_playwright", "from playwright.sync_api import sync_playwright, TimeoutError", StringComparison.Ordinal)));

        Assert.True(result.Succeeded, result.Traceback);
        Assert.Equal("caught TimeoutError\nafter\n", result.Stdout);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task Popups_count_against_the_page_cap()
    {
        if (Skipped)
        {
            return;
        }

        await using var session = await PlaywrightSession.CreateAsync(BrowserFixture.Options with { MaxPagesPerContext = 2 });
        await using var scope = session.CreateScope(new PlaywrightScopeOptions { KeepContextsBetweenRuns = true });

        var bash = Bash.CreateBuilder().WithWorkingDirectory("/").WithPlaywright(scope).Build();

        var result = await RunAsync(bash, """
            from playwright.sync_api import sync_playwright, Error

            with sync_playwright() as p:
                context = p.chromium.launch().new_context()
                page = context.new_page()
                page.evaluate("for (let i = 0; i < 8; i++) window.open('about:blank')")
                page.wait_for_timeout(1500)

                try:
                    context.new_page()
                    print('opened')
                except Error as failure:
                    print('refused', 'MaxPagesPerContext' in str(failure))
            """);

        Assert.True(result.ExitCode == 0, result.Stderr.ToString());
        Assert.Equal("refused True\n", result.Stdout.ToString());
        Assert.InRange(scope.Pages.Count, 1, 2);
    }

    [Fact]
    public async Task What_the_page_hands_back_is_held_to_the_transfer_cap()
    {
        if (Skipped)
        {
            return;
        }

        using var page = LocalPage.Start(new string('x', 4_000));

        await using var session = await PlaywrightSession.CreateAsync(BrowserFixture.Options with
        {
            MaxTransferBytes = 1_000,
            AllowedHosts = [$"127.0.0.1:{page.Port}"],
        });

        var bash = Bash.CreateBuilder().WithWorkingDirectory("/").WithPlaywright(session).Build();

        var result = await RunAsync(bash, $$"""
            from playwright.sync_api import sync_playwright, Error

            def refused(call):
                try:
                    call()
                    return 'allowed'
                except Error as failure:
                    return 'refused' if 'MaxTransferBytes' in str(failure) else str(failure)

            with sync_playwright() as p:
                page = p.chromium.launch().new_page()
                response = page.goto('{{page.Url}}')

                print(refused(lambda: page.evaluate("'a'.repeat(5000)")))
                print(refused(lambda: page.evaluate("Array.from({length: 2000}, () => 0)")))
                print(refused(lambda: page.content()))
                print(refused(lambda: response.text()))
                print(refused(lambda: response.json()))
                print(refused(lambda: response.body()))
                print(page.evaluate("'small'"))
            """);

        Assert.True(result.ExitCode == 0, result.Stderr.ToString());
        Assert.Equal("refused\nrefused\nrefused\nrefused\nrefused\nrefused\nsmall\n", result.Stdout.ToString());
    }

    [Fact]
    public async Task A_context_never_accepts_downloads_even_when_asked_to()
    {
        if (Skipped)
        {
            return;
        }

        await using var scope = Session().CreateScope();

        var context = await scope.NewContextAsync("chromium", new BrowserNewContextOptions { AcceptDownloads = true });

        try
        {
            var page = await context.NewPageAsync();
            await page.SetContentAsync("<a href='data:text/plain,hello' download='hello.txt'>save</a>");

            var download = await page.RunAndWaitForDownloadAsync(() => page.ClickAsync("a"));

            Assert.NotNull(await download.FailureAsync());
        }
        finally
        {
            await context.CloseAsync();
        }
    }
}
