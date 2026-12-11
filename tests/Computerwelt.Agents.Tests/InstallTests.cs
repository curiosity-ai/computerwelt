namespace Computerwelt.Agents.Tests;

/// <summary>
/// Each CLI installed from its publisher into a container, and run. These download (hundreds of
/// megabytes the first time) and boot a kernel, so they run only with
/// <c>COMPUTERWELT_AGENT_TESTS=1</c>. They use the default caches (<c>COMPUTERWELT_IMAGE_CACHE</c>,
/// <c>COMPUTERWELT_AGENT_CACHE</c>), the host's <c>HTTPS_PROXY</c> if it has one, and trust the PEM
/// file <c>COMPUTERWELT_TEST_CA</c> names.
/// </summary>
public class InstallTests
{
    static bool Enabled => Environment.GetEnvironmentVariable("COMPUTERWELT_AGENT_TESTS") == "1";

    static AgentEnvironmentBuilder Builder()
    {
        AgentEnvironmentBuilder b = AgentEnvironment.CreateBuilder().WithSystemProxy().WithLog(_ => { });
        if (Environment.GetEnvironmentVariable("COMPUTERWELT_TEST_CA") is { Length: > 0 } ca) b.WithTrustedCertificates(File.ReadAllText(ca));
        return b;
    }

    [Theory]
    [InlineData("claude", "(Claude Code)")]
    [InlineData("codex", "codex-cli")]
    [InlineData("copilot", "GitHub Copilot CLI")]
    [InlineData("opencode", "opencode")]
    [InlineData("grok", "grok")]
    [InlineData("devin", "devin")]
    [InlineData("pi", "")]
    [InlineData("vibe", "vibe")]
    public async Task Installs_and_runs(string id, string banner)
    {
        if (!Enabled) return;
        AgentEnvironmentBuilder b = Builder();
        _ = id switch
        {
            "claude" => b.WithClaudeCode(),
            "codex" => b.WithCodex(),
            "copilot" => b.WithCopilot(),
            "opencode" => b.WithOpenCode(),
            "grok" => b.WithGrok(),
            "devin" => b.WithDevin(),
            "pi" => b.WithPi(),
            "vibe" => b.WithMistralVibe(),
            _ => throw new ArgumentOutOfRangeException(nameof(id)),
        };
        await using AgentEnvironment env = await b.StartAsync();
        AgentCli agent = Assert.Single(env.Agents, a => a.Id == id);
        Assert.NotNull(agent.InstalledVersion);
        Emulation.Bash.ExecResult r = await env.RunAsync(agent.VersionCommand);
        Assert.True(r.ExitCode == 0, $"{agent.Name}: exit {r.ExitCode}\n{r.Stdout}\n{r.Stderr}");
        string output = r.Stdout.ToString() + r.Stderr.ToString();
        Assert.Contains(agent.InstalledVersion, output, StringComparison.Ordinal);
        Assert.Contains(banner, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Configuration_reaches_the_container()
    {
        if (!Enabled) return;
        await using AgentEnvironment env = await Builder()
            .WithCodex(c => c.WithApiKey("sk-test").WithModel("gpt-test"))
            .WithEnvironmentVariable("EXTRA", "1")
            .StartAsync();
        Emulation.Bash.ExecResult r = await env.ExecAsync("echo $OPENAI_API_KEY $EXTRA; cat ~/.codex/config.toml; command -v codex");
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("sk-test 1\nmodel = \"gpt-test\"\n/usr/local/bin/codex\n", r.Stdout.ToString());
    }
}
