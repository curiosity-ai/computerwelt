using Microsoft.Playwright;

namespace Computerwelt.Playwright;

/// <summary>
/// Which browser a <see cref="PlaywrightSession"/> may drive.
/// </summary>
public enum PlaywrightBrowser
{
    /// <summary>Chromium.</summary>
    Chromium,

    /// <summary>Firefox.</summary>
    Firefox,

    /// <summary>WebKit.</summary>
    Webkit,
}

/// <summary>
/// How the host configures the browser behind the sandbox's <c>playwright</c> module.
/// </summary>
/// <remarks>
/// <para>
/// Everything here is the <i>host's</i> decision and none of it can be widened from inside a
/// script. A browser type absent from <see cref="Browsers"/> is not launchable, a host
/// absent from <see cref="AllowedHosts"/> is not reachable, and the caps below are the
/// script's ceiling rather than its default.
/// </para>
/// <para>
/// This is the one place in this repository where a real operating-system process is
/// started, and it is started here — in host code, before any script runs — precisely so
/// that a script never can. See the package README for why the sandbox's other guarantees
/// still hold around it.
/// </para>
/// </remarks>
public sealed record PlaywrightOptions
{
    /// <summary>
    /// The browser types a script may launch, in the order <c>sync_playwright()</c> offers
    /// them.
    /// </summary>
    /// <remarks>
    /// Each is launched lazily, the first time a script asks for it, and shared by every
    /// script afterwards. Asking for one that is not listed raises
    /// <c>playwright.sync_api.Error</c> naming this setting, rather than quietly launching
    /// something else.
    /// </remarks>
    public IReadOnlyList<PlaywrightBrowser> Browsers { get; init; } = [PlaywrightBrowser.Chromium];

    /// <summary>Whether the browser runs without a visible window. Fixed by the host.</summary>
    public bool Headless { get; init; } = true;

    /// <summary>Extra command-line arguments for the browser process.</summary>
    public IReadOnlyList<string> LaunchArguments { get; init; } = [];

    /// <summary>The browser channel — <c>chrome</c>, <c>msedge</c> — or null for the bundled build.</summary>
    public string? Channel { get; init; }

    /// <summary>An explicit browser executable, or null to use the one Playwright installed.</summary>
    public string? ExecutablePath { get; init; }

    /// <summary>Milliseconds each launch may take.</summary>
    public float LaunchTimeout { get; init; } = 60_000;

    /// <summary>
    /// Milliseconds an action or a navigation may take before Playwright gives up.
    /// </summary>
    /// <remarks>
    /// Applied to every context the sandbox creates. A script may lower it — with
    /// <c>page.set_default_timeout</c> or a per-call <c>timeout=</c> — but not raise it past
    /// this, because a script that waits forever is a script that has escaped the run's
    /// budget.
    /// </remarks>
    public float DefaultTimeout { get; init; } = 30_000;

    /// <summary>
    /// The hosts a page may reach, as patterns.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Empty means <b>nothing is reachable</b> — the same posture the shell takes towards
    /// HTTP — so a sandbox nobody configured cannot browse the internet by accident. A
    /// pattern is a host name, optionally with a leading <c>*.</c> wildcard
    /// (<c>*.example.com</c>) and optionally with a port (<c>localhost:8080</c>); a single
    /// <c>*</c> allows everything, which is a decision worth writing down rather than
    /// stumbling into.
    /// </para>
    /// <para>
    /// The check runs on the navigation a script asked for, so the error names the URL it typed;
    /// on every request a page makes, so a redirect, an image, an iframe or a <c>fetch</c> cannot
    /// reach somewhere the script could not have navigated to itself; and in the session's proxy,
    /// which every context's traffic goes through, so a WebSocket or a worker's request - which no
    /// request route sees - is held to the same list.
    /// </para>
    /// </remarks>
    public IReadOnlyList<string> AllowedHosts { get; init; } = [];

    /// <summary>
    /// Hosts no page may reach, in the same pattern syntax as <see cref="AllowedHosts"/>. A host
    /// on this list is refused even when <see cref="AllowedHosts"/> covers it, a single <c>*</c>
    /// included: it is how a host allows "everything but these", which an allow-list alone cannot say.
    /// </summary>
    public IReadOnlyList<string> DeniedHosts { get; init; } = [];

    /// <summary>
    /// The URL schemes a page may load. <c>file:</c> is not among the defaults and adding it
    /// hands the browser the host's disk, which no other part of this sandbox can reach.
    /// </summary>
    public IReadOnlyList<string> AllowedSchemes { get; init; } = ["http", "https", "about", "data", "blob"];

    /// <summary>How many browser contexts one session may have open at a time.</summary>
    /// <remarks>
    /// A context is roughly a browser profile, and a script that opens them in a loop and
    /// never closes them would otherwise grow without bound. Reaching this raises rather
    /// than blocking.
    /// </remarks>
    public int MaxContexts { get; init; } = 16;

    /// <summary>How many pages one browser context may have open at a time.</summary>
    public int MaxPagesPerContext { get; init; } = 16;

    /// <summary>
    /// How many network connections one browser context may have open at a time; one past it is
    /// refused, which the page sees as a network error.
    /// </summary>
    /// <remarks>
    /// Every connection a page, a frame or a worker opens is one through the session's proxy, and
    /// holds two sockets in the host's process. The cap is each context's own, so one that reaches it
    /// takes nothing from another. It is well above what a browser opens by itself for one context;
    /// WebSockets are what a page can add to that.
    /// </remarks>
    public int MaxConnectionsPerContext { get; init; } = 128;

    /// <summary>
    /// How many network connections every context of the session may have open together; one past it
    /// is closed as it arrives.
    /// </summary>
    /// <remarks>
    /// The default is <see cref="MaxContexts"/> times <see cref="MaxConnectionsPerContext"/>, both at
    /// their defaults. A host raising either raises this with it: below their product, a few contexts
    /// at their own caps can leave none for the others.
    /// </remarks>
    public int MaxConnections { get; init; } = 2048;

    /// <summary>
    /// Milliseconds a network connection may stay open without a byte in either direction before it is
    /// closed, or 0 for no limit.
    /// </summary>
    /// <remarks>
    /// Traffic one way keeps the connection open both ways. Ten minutes is far past the ping
    /// interval of a WebSocket that has one, and past what most servers and routers allow one that has none.
    /// </remarks>
    public float ConnectionIdleTimeout { get; init; } = 600_000;

    /// <summary>The largest value a page or a server decides the size of that may cross into the sandbox: a text, a list of them in total, a response body, a screenshot, a PDF.</summary>
    /// <remarks>
    /// The sandbox's filesystem has a quota of its own, but a body is materialised in memory
    /// before it reaches the filesystem at all, so it needs a bound here too.
    /// </remarks>
    public int MaxTransferBytes { get; init; } = 32 * 1024 * 1024;

    /// <summary>
    /// A viewport applied to every context the sandbox creates, or null for Playwright's.
    /// </summary>
    /// <remarks>
    /// Set, it wins over a <c>viewport=</c> a script passes to <c>new_context</c> — it is
    /// how a host pins what a screenshot will look like. Left null, which is the default,
    /// the script decides, and <see cref="DefaultViewport"/> (or Playwright's own default) applies
    /// when it does not.
    /// </remarks>
    public (int Width, int Height)? Viewport { get; init; }

    /// <summary>
    /// The viewport a context gets when the script asks for none, or null for Playwright's own
    /// (1280×720).
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="Viewport"/> this is only a default: a <c>viewport=</c> or
    /// <c>no_viewport=True</c> the script passes to <c>new_context</c> or <c>new_page</c> is
    /// honoured, and so is <c>page.set_viewport_size</c>. When both are set, <see cref="Viewport"/>
    /// wins.
    /// </remarks>
    public (int Width, int Height)? DefaultViewport { get; init; }

    /// <summary>The viewport a context is opened with, given the one the script asked for.</summary>
    internal ViewportSize? ViewportFor(ViewportSize? requested) =>
        Viewport is { } pinned ? new() { Width = pinned.Width, Height = pinned.Height }
        : requested is not null ? requested
        : DefaultViewport is { } fallback ? new() { Width = fallback.Width, Height = fallback.Height }
        : null;

    /// <summary>
    /// Confines the driver and every browser it launches with Landlock, or null to start them
    /// unconfined.
    /// </summary>
    /// <remarks>
    /// The navigation policy above decides what a page may ask for; the sandbox decides what the
    /// browser process could reach if it were made to ask for anything else. See
    /// <see cref="PlaywrightSandboxOptions"/>.
    /// </remarks>
    public PlaywrightSandboxOptions? Sandbox { get; init; }

    /// <summary>
    /// Where the driver and every browser it launches keep their temporary files, or null for the
    /// host's own temporary directory.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A browser writes more there than one expects: the profile of every browser launched
    /// without a <see cref="PlaywrightScopeOptions.ProfileDirectory"/>, the artifacts a page
    /// produces, Chromium's own scratch files. Set, the directory is created and handed to the
    /// driver as its <c>TMPDIR</c> - the host process's environment is left alone - and under
    /// <see cref="Sandbox"/> it is the temporary directory
    /// <see cref="PlaywrightSandboxOptions.AllowTemporaryDirectory"/> grants, instead of the
    /// host's.
    /// </para>
    /// <para>
    /// On a version of the Playwright package this cannot hand a variable to, the driver keeps the
    /// host's temporary directory, and a sandboxed session grants that one as well and says so in
    /// <see cref="PlaywrightSession.SandboxStatus"/>.
    /// </para>
    /// </remarks>
    public string? TemporaryDirectory { get; init; }

    /// <summary>Turns a browser type into the name the Python API spells it with.</summary>
    internal static string NameOf(PlaywrightBrowser browser) => browser switch
    {
        PlaywrightBrowser.Firefox => "firefox",
        PlaywrightBrowser.Webkit => "webkit",
        _ => "chromium",
    };
}
