using System.Text.Json.Nodes;

namespace Computerwelt.Agents.Tests;

/// <summary>What each CLI's fluent configuration puts in the environment and the files it writes.</summary>
public class ConfigurationTests
{
    [Fact]
    public void Claude_code_is_quiet_and_pinned_by_default_and_takes_a_gateway()
    {
        ClaudeCode c = new ClaudeCode().WithApiKey("k").WithBaseUrl("https://gateway.example.com/v1").WithModel("m");
        Assert.Equal("1", c.EnvironmentVariables["DISABLE_AUTOUPDATER"]);
        Assert.Equal("1", c.EnvironmentVariables["IS_SANDBOX"]);
        Assert.Equal("k", c.EnvironmentVariables["ANTHROPIC_API_KEY"]);
        Assert.Equal("https://gateway.example.com/v1", c.EnvironmentVariables["ANTHROPIC_BASE_URL"]);
        Assert.Equal("m", c.EnvironmentVariables["ANTHROPIC_MODEL"]);
        Assert.Contains("gateway.example.com", c.AllowedHosts);
        Assert.Contains("api.anthropic.com", c.AllowedHosts);
        Assert.Equal(["claude", "-p", "hi"], c.PromptCommand("hi").Take(3));
    }

    [Fact]
    public void Codex_writes_its_model_into_config_toml_under_its_home()
    {
        Codex c = new Codex().WithApiKey("k").WithModel("gpt-x").WithReasoningEffort("high");
        Assert.Equal("k", c.EnvironmentVariables["OPENAI_API_KEY"]);
        Assert.Equal("k", c.EnvironmentVariables["CODEX_API_KEY"]);
        Assert.Equal("model = \"gpt-x\"\nmodel_reasoning_effort = \"high\"\n", c.ConfigurationFiles["~/.codex/config.toml"]);

        c.WithHome("/srv/codex");
        Assert.False(c.ConfigurationFiles.ContainsKey("~/.codex/config.toml"));
        Assert.Contains("gpt-x", c.ConfigurationFiles["/srv/codex/config.toml"]);
        Assert.Equal("/srv/codex", c.EnvironmentVariables["CODEX_HOME"]);
    }

    [Fact]
    public void Every_key_and_token_is_marked_secret()
    {
        Assert.Equal(["ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN"], new ClaudeCode().WithApiKey("k").WithAuthToken("t").SecretVariables.Order());
        Assert.Equal(["CODEX_API_KEY", "OPENAI_API_KEY"], new Codex().WithApiKey("k").SecretVariables.Order());
        Assert.Equal(["COPILOT_GITHUB_TOKEN", "COPILOT_PROVIDER_API_KEY"], new Copilot().WithGitHubToken("t").WithProvider("openai", "https://x.example.com", "k").SecretVariables.Order());
        Assert.Equal(["WINDSURF_API_KEY"], new Devin().WithWindsurfApiKey("k").SecretVariables);
        Assert.Equal(["XAI_API_KEY"], new Grok().WithApiKey("k").SecretVariables);
        Assert.Equal(["MISTRAL_API_KEY"], new MistralVibe().WithApiKey("k").SecretVariables);
        Assert.Equal(["ANTHROPIC_API_KEY"], new OpenCode().WithApiKey("anthropic", "k").SecretVariables);
        Assert.Equal(["MISTRAL_API_KEY"], new Pi().WithApiKey("mistral", "k").SecretVariables);
        Assert.Throws<ArgumentException>(() => new Pi().WithVersion(".."));
    }

    [Fact]
    public void Toml_strings_are_escaped()
    {
        Codex c = new Codex().WithModel("a\"b\\c");
        Assert.Equal("model = \"a\\\"b\\\\c\"\n", c.ConfigurationFiles["~/.codex/config.toml"]);
    }

    [Fact]
    public void Copilot_does_not_update_itself()
    {
        Copilot c = new Copilot().WithGitHubToken("t").WithModel("m");
        Assert.Equal("false", c.EnvironmentVariables["COPILOT_AUTO_UPDATE"]);
        Assert.Equal("t", c.EnvironmentVariables["COPILOT_GITHUB_TOKEN"]);
        Assert.Equal("m", c.EnvironmentVariables["COPILOT_MODEL"]);
    }

    [Fact]
    public void Opencode_carries_its_configuration_in_one_variable()
    {
        OpenCode c = new OpenCode().WithApiKey("anthropic", "k").WithModel("anthropic/m").WithBaseUrl("anthropic", "https://proxy.example.com").WithAllowAll();
        Assert.Equal("k", c.EnvironmentVariables["ANTHROPIC_API_KEY"]);
        JsonNode config = JsonNode.Parse(c.EnvironmentVariables["OPENCODE_CONFIG_CONTENT"])!;
        Assert.Equal("anthropic/m", (string?)config["model"]);
        Assert.Equal("allow", (string?)config["permission"]);
        Assert.Equal("https://proxy.example.com", (string?)config["provider"]!["anthropic"]!["options"]!["baseURL"]);
        Assert.Contains("api.anthropic.com", c.AllowedHosts);
        Assert.Contains("proxy.example.com", c.AllowedHosts);
        Assert.Throws<ArgumentException>(() => new OpenCode().WithApiKey("nobody", "k"));
    }

    [Fact]
    public void Grok_turns_auto_update_off_in_its_config()
    {
        Grok g = new Grok().WithApiKey("k").WithModel("grok-x");
        Assert.Equal("k", g.EnvironmentVariables["XAI_API_KEY"]);
        Assert.Equal("model = \"grok-x\"\n[cli]\nauto_update = false\n", g.ConfigurationFiles["~/.grok/config.toml"]);
        Assert.Contains("--no-auto-update", g.PromptCommand("hi"));
    }

    [Fact]
    public void Pi_writes_its_default_model_into_settings()
    {
        Pi p = new Pi().WithApiKey("mistral", "k").WithModel("mistral", "devstral").WithAgentDirectory("/srv/pi");
        Assert.Equal("k", p.EnvironmentVariables["MISTRAL_API_KEY"]);
        JsonNode settings = JsonNode.Parse(p.ConfigurationFiles["/srv/pi/settings.json"])!;
        Assert.Equal("mistral", (string?)settings["defaultProvider"]);
        Assert.Equal("devstral", (string?)settings["defaultModel"]);
        Assert.False(p.ConfigurationFiles.ContainsKey("~/.pi/agent/settings.json"));
    }

    [Fact]
    public void Vibe_and_devin_take_their_variables()
    {
        MistralVibe v = new MistralVibe().WithApiKey("k").WithModel("devstral");
        Assert.Equal("k", v.EnvironmentVariables["MISTRAL_API_KEY"]);
        Assert.Equal("devstral", v.EnvironmentVariables["VIBE_ACTIVE_MODEL"]);
        Devin d = new Devin().WithWindsurfApiKey("w").WithModel("m");
        Assert.Equal("w", d.EnvironmentVariables["WINDSURF_API_KEY"]);
        Assert.Equal("m", d.EnvironmentVariables["DEVIN_MODEL"]);
    }

    [Fact]
    public void Configuration_paths_are_absolute_or_home_relative()
    {
        Assert.Throws<ArgumentException>(() => new ClaudeCode().WithConfigurationFile("relative/file", "x"));
        Assert.Throws<ArgumentException>(() => new ClaudeCode().WithConfigurationFile("/etc/../x", "x"));
        new ClaudeCode().WithConfigurationFile("~/.claude/settings.json", "{}").WithConfigurationFile("/etc/x", "y");
    }

    [Fact]
    public void A_version_pins_what_is_installed()
    {
        Assert.Null(new ClaudeCode().Version);
        Assert.Equal("2.1.0", new ClaudeCode().WithVersion("2.1.0").Version);
    }
}
