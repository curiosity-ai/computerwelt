using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Computerwelt.Emulation.Bash;
using Computerwelt.Playwright.Interop;
using Microsoft.Playwright;
using Xunit;

namespace Computerwelt.Playwright.Tests;

/// <summary>
/// A value over <see cref="PlaywrightOptions.MaxTransferBytes"/> is refused before it is brought into this
/// process where its size can be known first, and nothing that fits is.
/// </summary>
[Collection(BrowserCollection.Name)]
public sealed class TransferSizeTests
{
    private const int LIMIT = 1_000;

    private static bool Skipped =>
        Environment.GetEnvironmentVariable("COMPUTERWELT_SKIP_PLAYWRIGHT") == "1";

    // Answers every request with the same bytes, and hangs up afterwards unless told to hold on.
    private sealed class RawServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<TcpClient> _held = [];

        public RawServer(string head, byte[] body, bool hold = false)
        {
            _listener.Start();

            _ = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient client;

                    try
                    {
                        client = await _listener.AcceptTcpClientAsync();
                    }
                    catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
                    {
                        return;
                    }

                    var stream = client.GetStream();
                    var request = string.Empty;
                    var buffer = new byte[4096];

                    while (!request.Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var read = await stream.ReadAsync(buffer);
                        if (read == 0) break;
                        request += Encoding.ASCII.GetString(buffer, 0, read);
                    }

                    var bare = request.StartsWith("HEAD ", StringComparison.Ordinal);

                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n{head}\r\n\r\n"));
                    await stream.WriteAsync(bare ? [] : body);

                    if (hold)
                    {
                        lock (_held) _held.Add(client);
                    }
                    else
                    {
                        client.Dispose();
                    }
                }
            });
        }

        public string Host => $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        public string Url => $"http://{Host}/";

        public void Dispose()
        {
            _listener.Stop();

            lock (_held)
            {
                foreach (var client in _held) client.Dispose();
            }
        }
    }

    private static byte[] Chunked(int bytes, int chunk)
    {
        var body = new StringBuilder();

        for (var sent = 0; sent < bytes; sent += chunk)
        {
            var size = Math.Min(chunk, bytes - sent);
            body.Append(System.Globalization.CultureInfo.InvariantCulture, $"{size:x}\r\n{new string('x', size)}\r\n");
        }

        return Encoding.ASCII.GetBytes(body.Append("0\r\n\r\n").ToString());
    }

    private static Task<PlaywrightSession> SessionAsync(string host) =>
        PlaywrightSession.CreateAsync(BrowserFixture.Options with { MaxTransferBytes = LIMIT, AllowedHosts = [host] });

    private static async Task<string> RunAsync(PlaywrightSession session, string program)
    {
        var bash = Bash.CreateBuilder().WithWorkingDirectory("/").WithPlaywright(session).Build();

        await bash.FileSystem.WriteFileAsync(VPath.Parse("/run.py"), Encoding.UTF8.GetBytes(program));
        var result = await bash.ExecAsync("python /run.py");

        Assert.True(result.ExitCode == 0, result.Stderr.ToString());
        return result.Stdout.ToString();
    }

    private static string Read(string url, string methods) => $$"""
        from playwright.sync_api import sync_playwright, Error

        with sync_playwright() as p:
            page = p.chromium.launch().new_page()
            response = page.goto('{{url}}', wait_until='commit')

            for name in {{methods}}:
                try:
                    print(name, len(getattr(response, name)()))
                except Error as failure:
                    print(name, failure)
        """;

    [Fact]
    public async Task A_body_declared_over_the_cap_is_refused_before_it_arrives()
    {
        if (Skipped)
        {
            return;
        }

        // The body never finishes, so an answer at all means nobody waited for it.
        using var server = new RawServer("Content-Length: 5000", "<p>started"u8.ToArray(), hold: true);
        await using var session = await SessionAsync(server.Host);
        await session.GetBrowserAsync("chromium");

        var clock = Stopwatch.StartNew();
        var printed = await RunAsync(session, Read(server.Url, "['body', 'text', 'json']"));

        Assert.Equal(
            """
            body the response body is 5000 bytes, over PlaywrightOptions.MaxTransferBytes (1000).
            text the response body is over PlaywrightOptions.MaxTransferBytes (1000 bytes).
            json Response.json: the text is over PlaywrightOptions.MaxTransferBytes (1000 bytes).

            """, printed);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task A_body_with_no_declared_length_is_measured_by_what_was_received()
    {
        if (Skipped)
        {
            return;
        }

        using var server = new RawServer("Transfer-Encoding: chunked", Chunked(100_000, 1_000));
        await using var session = await SessionAsync(server.Host);

        // The check afterwards would say 100000, the length of the body it holds.
        Assert.Equal(
            "body the response body is over PlaywrightOptions.MaxTransferBytes (1000).\n",
            await RunAsync(session, Read(server.Url, "['body']")));
    }

    [Fact]
    public async Task A_body_that_fits_is_read_however_much_its_framing_adds()
    {
        if (Skipped)
        {
            return;
        }

        // One byte to a chunk: about 6,000 bytes on the wire for the 1,000 the cap allows.
        using var server = new RawServer("Transfer-Encoding: chunked", Chunked(LIMIT, 1));
        await using var session = await SessionAsync(server.Host);

        Assert.Equal("body 1000\ntext 1000\n", await RunAsync(session, Read(server.Url, "['body', 'text']")));
    }

    [Fact]
    public async Task A_compressed_body_is_held_to_its_decoded_size()
    {
        if (Skipped)
        {
            return;
        }

        using var packed = new MemoryStream();

        using (var gzip = new System.IO.Compression.GZipStream(packed, System.IO.Compression.CompressionLevel.Fastest))
        {
            gzip.Write(Encoding.ASCII.GetBytes(new string('x', 5_000)));
        }

        var body = packed.ToArray();

        using var server = new RawServer($"Content-Encoding: gzip\r\nContent-Length: {body.Length}", body);
        await using var session = await SessionAsync(server.Host);

        Assert.Equal(
            "body the response body is 5000 bytes, over PlaywrightOptions.MaxTransferBytes (1000).\n",
            await RunAsync(session, Read(server.Url, "['body']")));
    }

    [Fact]
    public async Task A_length_declared_for_a_body_that_is_not_sent_refuses_nothing()
    {
        if (Skipped)
        {
            return;
        }

        using var server = new RawServer("Content-Length: 5000", Encoding.ASCII.GetBytes(new string('x', 5_000)));
        await using var session = await SessionAsync(server.Host);
        await using var scope = session.CreateScope();

        var context = await scope.NewContextAsync("chromium", new BrowserNewContextOptions());
        var page = await context.NewPageAsync();
        var response = await page.GotoAsync(server.Url);

        var head = await page.RunAndWaitForResponseAsync(
            () => page.EvaluateAsync("() => { fetch('/head', { method: 'HEAD' }); }"),
            static r => r.Url.EndsWith("/head", StringComparison.Ordinal));

        Assert.True((await ResponseSize.OverAsync(response!, LIMIT)).Over);
        Assert.False((await ResponseSize.OverAsync(head, LIMIT)).Over);
    }

    [Fact]
    public async Task A_page_is_measured_before_its_content_is_read()
    {
        if (Skipped)
        {
            return;
        }

        await using var session = await SessionAsync("allowed.example");

        // The page counts who asks for its markup: the driver reads it from a world of its own, which
        // this does not see, so only the measuring does.
        Assert.Equal(
            """
            True
            measured 1
            True

            """,
            await RunAsync(session, """
                from playwright.sync_api import sync_playwright, Error

                with sync_playwright() as p:
                    page = p.chromium.launch().new_page()
                    page.set_content('<p>small</p>')
                    print(page.content() == '<html><head></head><body><p>small</p></body></html>')
                    page.evaluate('''() => {
                        window.measured = 0;
                        document.body.textContent = 'x'.repeat(2000);
                        Object.defineProperty(document.documentElement, 'outerHTML', { get() { window.measured++; return 'x'.repeat(2000); } });
                    }''')
                    try:
                        page.content()
                    except Error as failure:
                        print('measured', page.evaluate('window.measured'))
                        print(str(failure) == "the page's content is over PlaywrightOptions.MaxTransferBytes (1000 bytes).")
                """));
    }
}
