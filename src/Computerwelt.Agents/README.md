# Computerwelt.Agents

A container with coding-agent CLIs installed and configured, set up fluently:

```csharp
await using AgentEnvironment env = await AgentEnvironment.CreateBuilder()
    .WithClaudeCode(c => c.WithApiKey(key).WithModel("claude-sonnet-5-5"))
    .WithCodex(c => c.WithApiKey(openAiKey).WithReasoningEffort("high"))
    .WithWorkspace(new InMemoryFileSystem())          // at /workspace
    .StartAsync();

ExecResult r = await env.RunPromptAsync<ClaudeCode>("list the files here");
```

Each CLI is fetched from its publisher once, checked against the hash the publisher gives,
kept in a cache folder, and turned into a layer the container stacks over its image. A second
environment with the same CLIs starts with no network at all.

## The CLIs

| Builder | Publisher's installer, turned into a download | What runs | Configured by |
|---|---|---|---|
| `WithClaudeCode` | `claude.ai/install.sh`: `downloads.claude.ai/claude-code-releases/{latest,stable}` → `VERSION/manifest.json` (sha256 per platform) → one binary | `claude` | `ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN`, `ANTHROPIC_BASE_URL`, `ANTHROPIC_MODEL`, `CLAUDE_CONFIG_DIR`; auto-update, telemetry and error reporting off; `IS_SANDBOX=1` |
| `WithCodex` | `releases.openai.com/codex/channels/latest` → `release.json` (sha256 digests) → the static musl package | `codex` | `OPENAI_API_KEY` / `CODEX_API_KEY`, `OPENAI_BASE_URL`, `CODEX_HOME`; `model`, `model_reasoning_effort` in `config.toml` |
| `WithCopilot` | npm `@github/copilot` → the platform package `@github/copilot-linux[musl]-arm64` (npm integrity) | `copilot` | `COPILOT_GITHUB_TOKEN`, `COPILOT_MODEL`, `COPILOT_HOME`, `COPILOT_GH_HOST`, `COPILOT_PROVIDER_*`; `COPILOT_AUTO_UPDATE=false` |
| `WithOpenCode` | `opencode.ai/update/api/latest/cli/npm` → npm `@opencode/cli-linux-arm64[-musl]` | `opencode` | a provider's key (`WithApiKey("anthropic", …)`), and the whole config as JSON in `OPENCODE_CONFIG_CONTENT`; auto-update off |
| `WithGrok` | `x.ai/cli/unified/latest` → `agent-host-VERSION-linux-aarch64` and its `.sha256` | `grok` | `XAI_API_KEY`, `GROK_HOME`; `model`, `[cli] auto_update = false` in `config.toml` |
| `WithDevin` | `static.devin.ai/cli/current/manifest.json` (sha256 per platform) → a tarball | `devin` | `WINDSURF_API_KEY`, `DEVIN_MODEL`, `DEVIN_PERMISSION_MODE` |
| `WithPi` | `pi.dev/api/installer/releases/VERSION/package-lock.json`: every package from the npm registry, checked against its integrity; Node.js from `nodejs.org/dist` against `SHASUMS256.txt` | `pi` (on Node 22) | a provider's key, `PI_CODING_AGENT_DIR`, `PI_OFFLINE`; `defaultProvider` / `defaultModel` in `settings.json`; version check off |
| `WithMistralVibe` | PyPI `mistral-vibe`: pip resolves it in a container of the image's own Python (`--dry-run --report`), and the host downloads the wheels it chose (sha256, as PyPI's own JSON gives it to the host) and unpacks them | `vibe`, `vibe-acp` | `MISTRAL_API_KEY`, `VIBE_HOME`, `VIBE_ACTIVE_MODEL`; update checks and telemetry off |

Every CLI also takes `WithVersion` (pin one instead of the latest), `WithEnvironmentVariable`,
`WithConfigurationFile(path, content)` (`~/` is the container user's home) and
`WithAllowedHosts`. The keys and tokens given to them are secret variables
(`WithSecretEnvironmentVariable` for another one): a snapshot of the container leaves their values out.
`PromptCommand(prompt)` is the non-interactive form that each CLI documents,
with its own approval prompts turned off, because the container is the boundary.

Musl images (Alpine) get the musl builds where a publisher has them. Pi needs glibc (Node has
no official musl build) and so does Vibe (its wheels are manylinux only). Either refuses a
musl image by name rather than failing part-way.

## The environment

| Member | |
|---|---|
| `WithImage` | the base image; default `python:3.14-slim` (glibc, Python for Vibe) |
| `WithCacheDirectory(dir)` | `dir/images` and `dir/agents`; default `COMPUTERWELT_IMAGE_CACHE` / `COMPUTERWELT_AGENT_CACHE`, else `$XDG_CACHE_HOME/computerwelt` |
| `WithOffline` | install from the cache only; a CLI that is not in it fails by name |
| `WithWorkspace(fs, path)` | an `IFileSystem` as the working directory |
| `WithAllowedHosts`, `WithoutNetwork` | the network is each CLI's API hosts plus these; or none |
| `WithHttpProxy`, `WithSystemProxy` | the guest's connections through an HTTP proxy (`HTTPS_PROXY`) |
| `WithTrustedCertificates(pem)` | a CA the CLIs trust as well (an intercepting proxy's) |
| `WithMemory`, `WithLimits`, `ConfigureContainer` | the container underneath |
| `PrepareAsync` | download and build the layers without starting anything (warm a cache) |

## The cache

```
agents/
  meta/        version documents and manifests (a "latest" refetched, its last copy used offline)
  downloads/   the publishers' files, by hash: every one verified while it is written, and again when it is used
  layers/      one tar.gz per CLI and version (and platform; Vibe adds the image's digest)
```

A download is checked against its publisher's hash before it is kept, and again each time a layer
is built from it. A document is at most 32 MiB and a download 2 GiB. A finished layer is trusted
because it is there, as are the version documents: nobody publishes a hash for either, so whoever can
write to the folder decides what the containers run. A folder the cache creates is its owner's alone
(mode 0700); one that exists keeps the mode it has. Delete any part of it and the next run rebuilds
that part.
