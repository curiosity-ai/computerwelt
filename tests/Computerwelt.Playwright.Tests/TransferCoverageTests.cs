using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Computerwelt.Emulation.Bash;
using Xunit;

namespace Computerwelt.Playwright.Tests;

/// <summary>
/// Every member of the API that hands page-controlled data to a script is held to
/// <see cref="PlaywrightOptions.MaxTransferBytes"/>, and a member added later has to say which kind it is.
/// </summary>
[Collection(BrowserCollection.Name)]
public sealed partial class TransferCoverageTests
{
    private const int LIMIT = 1_000;

    /// <summary>
    /// The members whose answer a page or a server decides the size of, each with an expression that
    /// makes it answer with more than <see cref="LIMIT"/> bytes on the page the test opens.
    /// </summary>
    private static readonly Dictionary<string, string> Held = new(StringComparer.Ordinal)
    {
        ["Page.url"] = "page.url",
        ["Page.title"] = "page.title()",
        ["Page.content"] = "page.content()",
        ["Page.text_content"] = "page.text_content('#p')",
        ["Page.inner_text"] = "page.inner_text('#p')",
        ["Page.inner_html"] = "page.inner_html('#p')",
        ["Page.input_value"] = "page.input_value('#i')",
        ["Page.get_attribute"] = "page.get_attribute('#p', 'title')",
        ["Page.select_option"] = "page.select_option('#s', index=0)",
        ["Page.aria_snapshot"] = "page.aria_snapshot()",
        ["Page.evaluate"] = "page.evaluate('document.title')",
        ["Page.eval_on_selector"] = "page.eval_on_selector('#p', 'e => e.title')",
        ["Page.eval_on_selector_all"] = "page.eval_on_selector_all('#p', 'e => e[0].title')",
        ["Page.page_errors"] = "page.page_errors()",
        ["Page.screenshot"] = "page.screenshot()",
        ["Page.pdf"] = "page.pdf()",
        ["Locator.text_content"] = "page.locator('#p').text_content()",
        ["Locator.inner_text"] = "page.locator('#p').inner_text()",
        ["Locator.inner_html"] = "page.locator('#p').inner_html()",
        ["Locator.input_value"] = "page.locator('#i').input_value()",
        ["Locator.aria_snapshot"] = "page.locator('body').aria_snapshot()",
        ["Locator.get_attribute"] = "page.locator('#p').get_attribute('title')",
        ["Locator.all_text_contents"] = "page.locator('li').all_text_contents()",
        ["Locator.all_inner_texts"] = "page.locator('li').all_inner_texts()",
        ["Locator.evaluate"] = "page.locator('#p').evaluate('e => e.title')",
        ["Locator.evaluate_all"] = "page.locator('#p').evaluate_all('e => e[0].title')",
        ["Locator.select_option"] = "page.locator('#s').select_option(index=0)",
        ["Locator.screenshot"] = "page.locator('body').screenshot()",
        ["ElementHandle.text_content"] = "page.query_selector('#p').text_content()",
        ["ElementHandle.inner_text"] = "page.query_selector('#p').inner_text()",
        ["ElementHandle.inner_html"] = "page.query_selector('#p').inner_html()",
        ["ElementHandle.input_value"] = "page.query_selector('#i').input_value()",
        ["ElementHandle.get_attribute"] = "page.query_selector('#p').get_attribute('title')",
        ["ElementHandle.evaluate"] = "page.query_selector('#p').evaluate('e => e.title')",
        ["Response.url"] = "response.url",
        ["Response.status_text"] = "response.status_text",
        ["Response.headers"] = "response.headers",
        ["Response.all_headers"] = "response.all_headers()",
        ["Response.header_value"] = "response.header_value('x-long')",
        ["Response.header_values"] = "response.header_values('x-long')",
        ["Response.text"] = "response.text()",
        ["Response.body"] = "response.body()",
        ["Response.json"] = "response.json()",
        ["Request.url"] = "post.url",
        ["Request.method"] = "odd.method",
        ["Request.headers"] = "post.headers",
        ["Request.all_headers"] = "post.all_headers()",
        ["Request.header_value"] = "post.header_value('x-long')",
        ["Request.post_data"] = "post.post_data",
        ["Request.post_data_buffer"] = "post.post_data_buffer",
        ["Request.post_data_json"] = "post.post_data_json",
        ["ConsoleMessage.text"] = "page.console_messages()[0].text",
        ["ConsoleMessage.location"] = "page.console_messages()[0].location",
        ["BrowserContext.cookies"] = "page.context.cookies()",
        ["BrowserContext.storage_state"] = "page.context.storage_state()",
    };

    /// <summary>What <c>str()</c> and <c>repr()</c> carry, which no member name covers.</summary>
    private static readonly Dictionary<string, string> Shown = new(StringComparer.Ordinal)
    {
        ["str(ConsoleMessage)"] = "str(page.console_messages()[0])",
        ["repr(ConsoleMessage)"] = "repr(page.console_messages()[0])",
        ["repr(Page)"] = "repr(page)",
        ["repr(Response)"] = "repr(response)",
        ["repr(Request)"] = "repr(post)",
    };

    /// <summary>The members that return a value whose size no page decides, by why.</summary>
    private static readonly HashSet<string> Harmless = new(StringComparer.Ordinal)
    {
        // Other objects of this API, whose own members are held, and lists of them.
        "Page.context", "Page.keyboard", "Page.mouse", "Page.goto", "Page.reload", "Page.go_back", "Page.go_forward",
        "Page.wait_for_selector", "Page.query_selector", "Page.query_selector_all", "Page.locator", "Page.get_by_role",
        "Page.get_by_text", "Page.get_by_label", "Page.get_by_placeholder", "Page.get_by_alt_text", "Page.get_by_title",
        "Page.get_by_test_id", "Page.frame_locator", "Page.add_script_tag", "Page.add_style_tag", "Page.console_messages",
        "Page.requests",
        "Locator.first", "Locator.last", "Locator.content_frame", "Locator.nth", "Locator.all", "Locator.locator", "Locator.filter",
        "Locator.or_", "Locator.and_", "Locator.describe", "Locator.get_by_role", "Locator.get_by_text", "Locator.get_by_label",
        "Locator.get_by_placeholder", "Locator.get_by_alt_text", "Locator.get_by_title", "Locator.get_by_test_id",
        "Locator.frame_locator", "Locator.element_handle", "Locator.element_handles",
        "FrameLocator.first", "FrameLocator.last", "FrameLocator.owner", "FrameLocator.nth", "FrameLocator.locator",
        "FrameLocator.frame_locator", "FrameLocator.get_by_role", "FrameLocator.get_by_text", "FrameLocator.get_by_label",
        "FrameLocator.get_by_placeholder", "FrameLocator.get_by_alt_text", "FrameLocator.get_by_title", "FrameLocator.get_by_test_id",
        "ElementHandle.query_selector", "ElementHandle.query_selector_all",
        "Response.request", "Request.redirected_from", "Request.redirected_to", "Request.existing_response", "Request.response",
        "Browser.browser_type", "Browser.contexts", "Browser.new_context", "Browser.new_page",
        "BrowserContext.pages", "BrowserContext.new_page", "BrowserContext.browser",
        "Playwright.chromium", "Playwright.firefox", "Playwright.webkit", "Playwright.devices", "BrowserType.launch",
        "PlaywrightContextManager.start", "PlaywrightContextManager.__enter__",

        // Numbers and flags.
        "Page.viewport_size", "Page.is_closed", "Locator.count", "Locator.bounding_box", "ElementHandle.is_visible",
        "ElementHandle.is_enabled", "ElementHandle.is_checked", "Response.ok", "Response.status", "Response.from_service_worker",
        "Request.is_navigation_request", "ConsoleMessage.timestamp", "Browser.is_connected", "BrowserContext.is_closed",

        // The driver's own words, from a fixed list, and what the script itself gave.
        "Response.http_version", "Request.resource_type", "Request.failure", "ConsoleMessage.type",
        "Browser.version", "BrowserType.name", "Locator.description",

        // Held where it is converted, but only ever a reference for an element: there is no large one to drive it with.
        "ElementHandle.json_value",
    };

    // An arm of a GetAttribute switch: the names it answers to, and what it answers with.
    [GeneratedRegex("""^        (?<names>"\w+"(?:\s+or\s+"\w+")*)\s*=>\s*(?<answer>\S+)""", RegexOptions.Multiline)]
    private static partial Regex Arm();

    [GeneratedRegex("""override string TypeName => (?:"(?<name>\w+)")?""")]
    private static partial Regex Named();

    private static IEnumerable<string> ValueMembers([CallerFilePath] string here = "")
    {
        var api = Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "Computerwelt.Playwright", "Api");

        foreach (var file in Directory.EnumerateFiles(api, "*.cs"))
        {
            var source = File.ReadAllText(file).ReplaceLineEndings("\n");
            var types = Named().Matches(source);

            foreach (Match arm in Arm().Matches(source))
            {
                // Those that answer with nothing, a flag or a refusal carry no data.
                if (Regex.IsMatch(arm.Groups["answer"].Value, @"^(Action|Assert|Predicate|Unsupported)\(|^throw$"))
                {
                    continue;
                }

                var type = types.Last(t => t.Index < arm.Index).Groups["name"].Value;

                foreach (Match name in Regex.Matches(arm.Groups["names"].Value, @"\w+(?="")"))
                {
                    yield return $"{type}.{name.Value}";
                }
            }
        }
    }

    [Fact]
    public void Every_member_that_returns_a_value_is_held_to_the_cap_or_known_not_to_need_it()
    {
        var members = ValueMembers().ToHashSet(StringComparer.Ordinal);

        Assert.True(members.Count > 100, $"found only {members.Count} members: the scan no longer matches the source");

        var unclassified = members.Where(m => !Held.ContainsKey(m) && !Harmless.Contains(m)).Order(StringComparer.Ordinal).ToList();

        Assert.True(unclassified.Count == 0,
            "These members return a value and this test does not know them. If a page or a server decides how large it is, answer it "
            + "through PlaywrightObject's Held methods and add it to Held; otherwise to Harmless: " + string.Join(", ", unclassified));

        var gone = Held.Keys.Concat(Harmless).Where(m => !members.Contains(m)).ToList();

        Assert.True(gone.Count == 0, "These are listed and no longer exist: " + string.Join(", ", gone));
    }

    private static async Task<string> RunAsync(int limit, string body)
    {
        var text = new string('x', LIMIT * 2);
        var item = new string('y', LIMIT * 3 / 5);    // fits alone; two do not
        var html = $"""
            <title>{text}</title><p id=p title={text}>{text}</p><input id=i value={text}>
            <select id=s><option value={text}>{text}</option></select><ul><li>{item}</li><li>{item}</li></ul>
            <script>console.log('x'.repeat(2000))</script>
            """;

        using var server = new RawServer(
            $"X-Long: {text}\r\nSet-Cookie: a={text}\r\nContent-Length: {html.Length}", Encoding.ASCII.GetBytes(html), reason: text);
        await using var session = await PlaywrightSession.CreateAsync(
            BrowserFixture.Options with { MaxTransferBytes = limit, AllowedHosts = [server.Host] });

        var bash = Bash.CreateBuilder().WithWorkingDirectory("/").WithPlaywright(session).Build();
        var program = $$"""
            from json import JSONDecodeError
            from playwright.sync_api import sync_playwright, expect, Error

            with sync_playwright() as p:
                page = p.chromium.launch().new_page()
                response = page.goto('{{server.Url}}?' + 'x' * 2000)
                page.evaluate('''async () => {
                    const long = 'x'.repeat(2000);
                    for (const part of ['y', 'z']) setTimeout(() => { throw new Error(part.repeat(600)); });
                    await fetch(location.href, { method: 'POST', body: JSON.stringify(long), headers: { 'X-Long': long } });
                    await fetch(location.href, { method: long });
                    await new Promise(done => setTimeout(done, 50));
                }''')
                post, odd = [r for r in page.requests() if r.resource_type == 'fetch'][:2]

            {{string.Join('\n', body.Split('\n').Select(static l => "    " + l))}}
            """;

        await bash.FileSystem.WriteFileAsync(VPath.Parse("/run.py"), Encoding.UTF8.GetBytes(program));
        var result = await bash.ExecAsync("python /run.py");

        Assert.True(result.ExitCode == 0, result.Stderr.ToString());
        return result.Stdout.ToString();
    }

    // Prints the name of every member that did not end the way it should.
    private static string Probe(bool refused) => string.Join('\n', Held.Concat(Shown).Select(member => $$"""
        try:
            value = {{member.Value}}
            print('{{member.Key}} answered', type(value).__name__) if {{(refused ? "True" : "not value")}} else None
        except Error as failure:
            print('{{member.Key}} raised', str(failure)[:200]) if {{(refused ? "'MaxTransferBytes' not in str(failure)" : "True")}} else None
        except JSONDecodeError:
            print('{{member.Key}} was decoded') if {{(refused ? "True" : "False")}} else None    # the page is not JSON
        """));

    private static bool Skipped =>
        Environment.GetEnvironmentVariable("COMPUTERWELT_SKIP_PLAYWRIGHT") == "1";

    [Fact]
    public async Task Every_held_member_refuses_an_answer_over_the_cap()
    {
        if (!Skipped)
        {
            Assert.Equal(string.Empty, await RunAsync(LIMIT, Probe(refused: true)));
        }
    }

    [Fact]
    public async Task Every_held_member_answers_under_it()
    {
        if (!Skipped)
        {
            Assert.Equal(string.Empty, await RunAsync(32 * 1024 * 1024, Probe(refused: false)));
        }
    }

    [Fact]
    public async Task An_error_the_page_wrote_is_cut_and_stays_the_error_it_was()
    {
        if (Skipped)
        {
            return;
        }

        Assert.Equal("""
            Error True True
            AssertionError True

            """, await RunAsync(LIMIT, """
            try:
                page.evaluate("() => { throw new Error('boom' + 'x'.repeat(5000)); }")
            except Error as failure:
                print(type(failure).__name__, 'boom' in str(failure), len(str(failure)) <= 1000)
            try:
                expect(page.locator('#p')).to_have_text('other', timeout=100)
            except AssertionError as failure:
                print(type(failure).__name__, len(str(failure)) <= 1000)
            """));
    }
}
