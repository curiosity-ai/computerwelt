using System.Diagnostics;
using System.Text;
using Computerwelt.Emulation.Bash;
using Xunit.Abstractions;

namespace Computerwelt.Unkernel.Tests;

/// <summary>One booted machine for the terminal tests, with a small output limit.</summary>
public sealed class TerminalSandbox : IAsyncLifetime
{
    public LinuxSandbox Linux { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Linux = LinuxSandbox.CreateBuilder()
            .WithEnvironmentVariable("SANDBOX", "yes")
            .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(120), MaxOutputBytes = 1 << 20 })
            .WithLog(_ => { })
            .Build();
        await Linux.StartAsync();
    }

    public Task DisposeAsync() => Linux.DisposeAsync().AsTask();
}

/// <summary>Pty sessions, attach, and streaming subprocesses (tty.ts spawn(), attach()).</summary>
public class TerminalTests(TerminalSandbox fixture, ITestOutputHelper output) : IClassFixture<TerminalSandbox>
{
    LinuxSandbox Linux => fixture.Linux;

    static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    /// <summary>Reads the pty until what it printed (from the start of this call) contains <paramref name="text"/>.</summary>
    static async Task<string> ReadUntil(GuestPty pty, string text)
    {
        using var cts = new CancellationTokenSource(Wait);
        var seen = new StringBuilder();
        var buf = new byte[4096];
        while (!seen.ToString().Contains(text, StringComparison.Ordinal))
        {
            int n;
            try
            {
                n = await pty.ReadAsync(buf, cts.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"no \"{text}\" in: {seen}");
            }
            if (n == 0) throw new EndOfStreamException($"the pty ended before \"{text}\": {seen}");
            seen.Append(Encoding.UTF8.GetString(buf, 0, n));
        }
        return seen.ToString();
    }

    static async Task<string> ReadToEnd(Stream s)
    {
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    [Fact]
    public async Task AnInteractiveShell_RunsWhatIsTyped_AndExits()
    {
        await using GuestPty sh = await Linux.OpenTerminalAsync();
        Assert.True(sh.Pid > 0);
        Assert.True(sh.Pts >= 0);
        Assert.Equal(80, sh.Columns);
        await sh.WriteAsync("echo $((6 * 7)) $SANDBOX $TERM\n");
        string seen = await ReadUntil(sh, "42 yes xterm-256color\r\n");
        Assert.Contains("echo $((6 * 7))", seen, StringComparison.Ordinal); // the terminal echoes what was typed
        await sh.WriteAsync("exit 3\n");
        TtyEnd end = await sh.WaitForExitAsync().WaitAsync(Wait);
        Assert.Equal(TtyEndKind.Exited, end.Kind);
        Assert.Equal(3, end.ExitCode);
        Assert.Equal(3, sh.ExitCode);
    }

    [Fact]
    public async Task SttySize_IsTheSpawnSize_ThenTheResize()
    {
        await using (GuestPty stty = await Linux.OpenTerminalAsync("stty", ["size"], new GuestPtyOptions { Columns = 100, Rows = 30 }))
        {
            Assert.Equal("30 100\r\n", await ReadToEnd(stty.Output));
            Assert.Equal(0, (await stty.WaitForExitAsync()).ExitCode);
        }

        await using GuestPty sh = await Linux.OpenTerminalAsync("sh");
        sh.Resize(132, 43);
        Assert.Equal((132, 43), (sh.Columns, sh.Rows));
        await sh.WriteAsync("stty size; echo do''ne\n");
        string seen = await ReadUntil(sh, "done");
        Assert.Contains("43 132\r\n", seen, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CtrlC_InterruptsTheForegroundProgram()
    {
        await using GuestPty sh = await Linux.OpenTerminalAsync("sh");
        await sh.WriteAsync("echo sta''rt; sleep 60\n");
        await ReadUntil(sh, "start\r\n");
        await Task.Delay(300);
        var clock = Stopwatch.StartNew();
        await sh.WriteAsync("\u0003");
        await sh.WriteAsync("echo back $((1 + 1))\n");
        await ReadUntil(sh, "back 2\r\n");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task Kill_SendsTheSignalToTheProgram()
    {
        await using GuestPty sleep = await Linux.OpenTerminalAsync("sleep", ["60"]);
        sleep.Kill("SIGINT");
        TtyEnd end = await sleep.WaitForExitAsync().WaitAsync(Wait);
        Assert.Equal(TtyEndKind.Signaled, end.Kind);
        Assert.Equal("INT", end.SignalName);
        Assert.Equal(128 + 2, end.Status);
        Assert.Throws<ArgumentOutOfRangeException>(() => sleep.Kill("NOPE"));
    }

    [Fact]
    public async Task ADetachableSession_IsTakenOverByAttach_AndKeepsRunning()
    {
        GuestPty first = await Linux.OpenTerminalAsync("sh", ["-c", "i=0; while :; do echo tick $i; i=$((i+1)); sleep 0.1; done"],
            new GuestPtyOptions { Detachable = true, DetachTimeout = TimeSpan.FromSeconds(30), Columns = 90, Rows = 20 });
        Assert.NotNull(first.SessionId);
        Assert.Equal(32, first.SessionId!.Length);
        await ReadUntil(first, "tick 2\r\n");
        TtySessionSnapshot saved = Assert.Single(Kwtty.DetachableSessions(Linux.Kernel!.Vsock), s => s.Id == first.SessionId);
        Assert.Equal((first.Pid, first.Pts, 90, 20), (saved.Pid, saved.Pts, saved.Columns, saved.Rows));

        await using GuestPty second = await Linux.AttachTerminalAsync(first.SessionId);
        TtyEnd lost = await first.WaitForExitAsync().WaitAsync(Wait);
        Assert.Equal(TtyEndKind.Lost, lost.Kind);
        Assert.Equal(first.Pid, second.Pid);
        Assert.Equal(first.Pts, second.Pts);
        Assert.Equal(first.SessionId, second.SessionId);
        Assert.Null(first.ReplayBytes);
        Assert.True(second.ReplayBytes > 0, $"replay: {second.ReplayBytes}");
        // The replay, then output the program goes on printing.
        string seen = await ReadUntil(second, "tick 1\r\n");
        int last = int.Parse(seen.TrimEnd()[(seen.TrimEnd().LastIndexOf(' ') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        await ReadUntil(second, $"tick {last + 5}\r\n");

        await second.CloseAsync();
        Assert.Equal(TtyEndKind.Closed, second.End!.Kind);
        Assert.DoesNotContain(Kwtty.DetachableSessions(Linux.Kernel.Vsock), s => s.Id == first.SessionId);
        // Hung up: the session is gone.
        var e = await Assert.ThrowsAsync<GuestProcessException>(() => Linux.AttachTerminalAsync(first.SessionId!));
        Assert.Equal("ENOENT", e.Code);
    }

    [Fact]
    public async Task AttachingAnUnknownSession_IsENOENT()
    {
        var e = await Assert.ThrowsAsync<GuestProcessException>(() => Linux.AttachTerminalAsync("no-such-session"));
        Assert.Equal("ENOENT", e.Code);
    }

    [Fact]
    public async Task ASubprocess_EchoesStdinAsItIsWritten()
    {
        await using GuestSubprocess cat = await Linux.SpawnAsync("cat");
        var buf = new byte[256];
        foreach (string line in new[] { "one\n", "two\n", "three\n" })
        {
            await cat.WriteAsync(line);
            var got = new StringBuilder();
            while (got.Length < line.Length)
            {
                int n = await cat.StandardOutput.ReadAsync(buf).AsTask().WaitAsync(Wait);
                Assert.NotEqual(0, n);
                got.Append(Encoding.UTF8.GetString(buf, 0, n));
            }
            Assert.Equal(line, got.ToString());
        }
        cat.CloseStandardInput();
        Assert.Equal(0, await cat.StandardOutput.ReadAsync(buf));
        Assert.Equal(TtyEndKind.Exited, (await cat.WaitForExitAsync()).Kind);
        Assert.Equal(0, cat.ExitCode);
        var e = await Assert.ThrowsAsync<GuestProcessException>(() => cat.WriteAsync("late"));
        Assert.Equal("EPIPE", e.Code);
    }

    [Fact]
    public async Task ASubprocess_StreamsStdoutAndStderrApart()
    {
        await using GuestSubprocess p = await Linux.SpawnAsync("sh", ["-c", "echo out; echo err >&2; read x; echo \"got $x\"; echo $SANDBOX >&2; exit 5"]);
        Task<string> stdout = ReadToEnd(p.StandardOutput);
        Task<string> stderr = ReadToEnd(p.StandardError);
        await using (Stream stdin = p.StandardInput)
            await stdin.WriteAsync("line\n"u8.ToArray());
        TtyEnd end = await p.WaitForExitAsync().WaitAsync(Wait);
        Assert.Equal(5, end.ExitCode);
        Assert.Equal("out\ngot line\n", await stdout);
        Assert.Equal("err\nyes\n", await stderr);
    }

    [Fact]
    public async Task ASubprocess_ChunksComeAsTheProgramPrints()
    {
        await using GuestSubprocess p = await Linux.SpawnAsync("sh", ["-c", "echo a; sleep 0.3; echo b"]);
        p.DiscardStandardError();
        var chunks = new List<string>();
        await foreach (ReadOnlyMemory<byte> c in p.ReadStandardOutputAsync()) chunks.Add(Encoding.UTF8.GetString(c.Span));
        Assert.Equal(["a\n", "b\n"], chunks);
    }

    [Fact]
    public async Task Cancellation_KillsTheProgram()
    {
        using var cts = new CancellationTokenSource();
        GuestSubprocess p = await Linux.SpawnAsync("sleep", ["60"], cancellationToken: cts.Token);
        int pid = p.Pid;
        Assert.Equal(0, (await Linux.ExecAsync($"kill -0 {pid}")).ExitCode);
        cts.CancelAfter(200);
        var e = await Assert.ThrowsAsync<GuestProcessException>(() => p.WaitForExitAsync().WaitAsync(Wait));
        Assert.Equal("ABORTED", e.Code);
        Assert.True(p.HasEnded);
        for (int i = 0; ; i++)
        {
            if ((await Linux.ExecAsync($"kill -0 {pid} 2>/dev/null")).ExitCode != 0) break;
            Assert.True(i < 100, "the program is still running");
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task TheOutputLimit_AppliesToStreamedOutput()
    {
        await using GuestSubprocess p = await Linux.SpawnAsync("seq", ["1", "400000"]);
        p.DiscardStandardError();
        using var ms = new MemoryStream();
        var e = await Assert.ThrowsAsync<GuestProcessException>(() => p.StandardOutput.CopyToAsync(ms).WaitAsync(Wait));
        Assert.Equal("ENOBUFS", e.Code);
        Assert.Equal(1 << 20, ms.Length);
        Assert.StartsWith("1\n2\n3\n", Encoding.ASCII.GetString(ms.GetBuffer(), 0, 16), StringComparison.Ordinal);
        await Assert.ThrowsAsync<GuestProcessException>(() => p.WaitForExitAsync());

        // Options lower the sandbox's limit, on a pty too.
        await using GuestPty pty = await Linux.OpenTerminalAsync("seq", ["1", "100000"], new GuestPtyOptions { MaxOutputBytes = 1000, Timeout = TimeSpan.FromHours(1) });
        e = await Assert.ThrowsAsync<GuestProcessException>(() => ReadToEnd(pty.Output).WaitAsync(Wait));
        Assert.Equal("ENOBUFS", e.Code);
    }

    [Fact]
    public async Task TheTimeout_KillsTheSession()
    {
        await using GuestPty pty = await Linux.OpenTerminalAsync("sleep", ["60"], new GuestPtyOptions { Timeout = TimeSpan.FromSeconds(1) });
        var e = await Assert.ThrowsAsync<GuestProcessException>(() => pty.WaitForExitAsync().WaitAsync(Wait));
        Assert.Equal("ETIMEDOUT", e.Code);
    }

    [Fact]
    public async Task AProgramThatCannotStart_SaysWhatFailed()
    {
        var e = await Assert.ThrowsAsync<GuestProcessException>(() => Linux.SpawnAsync("no-such-program"));
        Assert.Equal("EREMOTE", e.Code);
        Assert.Equal("exec", e.Stage);
        Assert.Equal("ENOENT", e.GuestCode);
        e = await Assert.ThrowsAsync<GuestProcessException>(() => Linux.OpenTerminalAsync("true", options: new GuestPtyOptions { WorkingDirectory = "/no/such/dir" }));
        Assert.Equal("chdir", e.Stage);
    }

    [Fact]
    public async Task Keystrokes_RoundTripThroughThePty()
    {
        await using GuestPty cat = await Linux.OpenTerminalAsync("cat");
        var buf = new byte[256];
        // Warm up, then time single keystrokes echoed by the terminal.
        var times = new List<double>();
        for (int i = 0; i < 60; i++)
        {
            var clock = Stopwatch.StartNew();
            await cat.WriteAsync("x"u8.ToArray());
            int n = await cat.ReadAsync(buf).AsTask().WaitAsync(Wait);
            Assert.Equal("x", Encoding.ASCII.GetString(buf, 0, n));
            if (i >= 10) times.Add(clock.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        output.WriteLine($"keystroke echo (the pty's line discipline): median {times[times.Count / 2]:0.00} ms, p90 {times[times.Count * 9 / 10]:0.00} ms");
        // A line through the program: the echo, then cat's copy of it.
        await cat.WriteAsync("\n"u8.ToArray());
        // The copy and not only the echo: left unread, it could land between the next line and its copy.
        await ReadUntil(cat, new string('x', 60) + "\r\n");
        times.Clear();
        for (int i = 0; i < 40; i++)
        {
            var clock = Stopwatch.StartNew();
            await cat.WriteAsync("ab\n"u8.ToArray());
            await ReadUntil(cat, "ab\r\nab\r\n");
            if (i >= 10) times.Add(clock.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        output.WriteLine($"line through cat: median {times[times.Count / 2]:0.00} ms, p90 {times[times.Count * 9 / 10]:0.00} ms");
        cat.Kill("KILL");
        Assert.Equal(TtyEndKind.Signaled, (await cat.WaitForExitAsync()).Kind);
    }
}
