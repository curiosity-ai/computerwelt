# Computerwelt.Playwright

Playwright's **Python `sync_api`** inside the Computerwelt sandbox, driven by Microsoft's
.NET Playwright bindings.

A script running under the sandbox's `python` command writes what it would write anywhere
else:

```python
from playwright.sync_api import sync_playwright, expect

with sync_playwright() as p:
    browser = p.chromium.launch()
    page = browser.new_page()
    page.goto("https://example.com/")

    expect(page.get_by_role("heading")).to_have_text("Example Domain")
    page.screenshot(path="/report/home.png")
```

…and `/report/home.png` is a file in the **virtual** filesystem, which the shell around the
script can `ls`, `cat` and pipe. Nothing was written to the host's disk.

## Adding it

```csharp
// Once, at start-up: put the browsers on the machine. Skip it if your image has them,
// or if PLAYWRIGHT_BROWSERS_PATH points at a shared directory.
await PlaywrightBrowsers.InstallAsync([PlaywrightBrowser.Chromium]);

// Host-owned, shared, and disposed by you. This is the only thing that starts a process.
await using var session = await PlaywrightSession.CreateAsync(new PlaywrightOptions
{
    Browsers = [PlaywrightBrowser.Chromium],
    AllowedHosts = ["*.example.com", "localhost:8080"],
    DefaultTimeout = 15_000,
    DefaultViewport = (1440, 900), // when a script asks for no size; Viewport = (...) would pin it instead
});

var bash = Bash.CreateBuilder()
    .WithWorkingDirectory("/work")
    .WithPlaywright(session)      // = WithPython(options.WithPlaywright(session))
    .Build();
```

The same session works at the other two configuration points:

```csharp
new PythonRunner().WithPlaywright(session);            // Python on its own
options.WithPlaywright(session);                       // an existing PythonOptions
```

A sandbox that does not register it has no importable `playwright` and no route to a
browser, exactly as a sandbox with no filesystem has no `open`.

## Many tenants, one browser: scopes

A host serving many sandboxes from one browser gives each a **scope**: its own host list, its
own cap, and host code that runs on every context it opens.

```csharp
await using var scope = session.CreateScope(new PlaywrightScopeOptions
{
    AllowedHosts = ["*.example.com", "localhost:8080"],   // replaces the session's list
    MaxContexts = 2,
    ConfigureContext = (context, ct) => context.AddInitScriptAsync("localStorage.setItem('k', 'v')"),
});

var bash = Bash.CreateBuilder().WithPlaywright(scope).Build();

foreach (var page in scope.Pages)                          // what the tenant has open, right now
{
    var jpeg = await page.ScreenshotAsync(new() { Type = ScreenshotType.Jpeg });
}
```

`OnCapture` hands the host every screenshot and PDF a tenant's scripts take, with or without a
`path=` — for a host that keeps them with a conversation or shows them to a person.

A scope with a `ProfileDirectory` keeps its tenant's browser state on disk instead of in the
shared browser: every context it opens is a persistent context — a browser process of its own —
over a numbered folder below that directory (`chromium-1`, then `chromium-2` for a second open
at the same time). The next context takes the lowest free folder, so a tenant opening one
context per run keeps its cookies and local storage from run to run. It costs a browser process
per open context, and a `storage_state` cannot be loaded into one.

```csharp
await using var scope = session.CreateScope(new PlaywrightScopeOptions
{
    ProfileDirectory = Path.Combine(scratch, "browser", tenantId),
});
```

`KeepContextsBetweenRuns = true` goes one step further than the profile: the contexts and pages a run
opened are still open when it ends, so a tenant's next script finds the page it left. The end of the run,
`p.stop()` and the exit of a `with sync_playwright()` block only detach; `browser.close()`,
`context.close()` and `page.close()` close for real, as does disposing the scope. The next run picks them
up through `browser.contexts` and `context.pages`:

```python
with sync_playwright() as p:
    browser = p.chromium.launch()
    context = browser.contexts[0] if browser.contexts else browser.new_context()
    page    = context.pages[0] if context.pages else context.new_page()
```

Nothing ends a session nobody comes back to, so the host sweeps: `PlaywrightScope.LastActivity` moves when
a context opens and when a run starts or ends, and `ActiveRuns` says whether a script is using the browser
now. Kept contexts count against `MaxContexts`, and a page's `console_messages()` / `page_errors()` /
`requests()` start again in each run.

A sandbox built once whose browser may come and go later registers a resolver instead —
`WithPlaywright(() => current ?? throw new PlaywrightUnavailableException("the browser is off"))`
— which is asked on each run's first `import playwright`; what it throws becomes the program's
`ImportError`.

## Confining the browser with Landlock

The navigation policy decides what a page may *ask* for. `PlaywrightOptions.Sandbox` decides
what the browser process can reach if it is ever made to ask for anything else:

```csharp
await using var session = await PlaywrightSession.CreateAsync(new PlaywrightOptions
{
    AllowedHosts = ["*.example.com"],
    TemporaryDirectory = "/srv/browser-scratch/temp",       // the driver's TMPDIR; /tmp is not granted
    Sandbox = new PlaywrightSandboxOptions
    {
        ReadWritePaths = ["/srv/browser-scratch"],         // profiles go below here
        AllowedTcpPorts = [80, 443],                       // Landlock ABI 4+ (Linux 6.7)
        Required = true,                                   // refuse to start unconfined
    },
});

Console.WriteLine(session.SandboxStatus);                  // sandboxed with Landlock ABI 7, TCP ports confined
```

The driver is started from a throw-away thread confined by a
[Landlock](https://landlock.io) ruleset, so the driver and every browser it launches inherit
it and the host process is never restricted. Granted by default: the system library paths
(`/usr`, `/lib`, `/etc`, `/proc`, `/sys`, …), the application and runtime directories, the
driver, the browsers directory, the temporary directory (where the driver creates each
profile — `PlaywrightOptions.TemporaryDirectory` when the host set one, which then replaces the
host's `/tmp` in the grant) and `/dev/shm`. Everything else — the host's data, its home directory, `/run` — is
denied by the kernel. Off Linux, or on a kernel without Landlock, the session starts
unconfined and `SandboxStatus` says why, unless `Required` is set.

The ruleset is fixed when the session starts, so a scope's `ProfileDirectory` has to lie below
a path it already grants — and that path has to exist then. `CreateScope` refuses one that does
not, rather than handing out a browser that cannot write its profile.

`TemporaryDirectory` reaches the driver without touching the host's environment: the .NET
package's internal driver-environment table is filled for the moment the driver starts and
emptied again. On a package version that moved it, the driver keeps the host's temporary
directory, a sandboxed session grants that too, and `SandboxStatus.Reason` says so.

## Installing the browsers

`PlaywrightBrowsers.InstallAsync(browsers, line => log(line))` streams the driver's progress as
it downloads, and is a no-op on an up-to-date machine. `GetInstallationsAsync` /
`IsInstalledAsync` ask the driver which build it would launch and whether it is on disk.

## The one deliberate exception, stated plainly

Computerwelt's first rule is **no process spawning**, and a browser is a process. This
package does not weaken that rule so much as move it outside the sandbox, and the
distinction is worth being precise about:

- The browser is started by **host code**, from `PlaywrightSession`, before any script runs.
- `p.chromium.launch()` does **not** launch anything. It hands back a handle to what the
  host already started, and a launch option a script passes — `headless=False`, `args=…`,
  `executable_path=…` — is refused by name rather than ignored, because those are decisions
  the host already made.
- A browser type absent from `PlaywrightOptions.Browsers` is not launchable at all.
- Nothing a script does outlives `PlaywrightSession.DisposeAsync()`.

Everything else the sandbox promises still holds, and holds *because* of how this package is
written rather than by luck:

| Promise | How it survives a browser |
|---|---|
| No ambient network | `AllowedHosts` is empty by default, so a sandbox nobody configured reaches nothing. The check runs on `page.goto` for the error message, as a request filter on every context, **and** in the session's loopback proxy that every context's traffic goes through — so a redirect, an iframe, an image, a `fetch()`, a WebSocket or a worker's request cannot reach somewhere the script could not have navigated to itself. A refused plain HTTP request fails as a network error; a refused tunnel (HTTPS, WebSocket) fails to connect. `file:` is not an allowed scheme, with or without a wildcard. `DeniedHosts` (session or scope; a scope adds to its session's) is refused before the allow-list is read, so `AllowedHosts = ["*"]` with a few denied hosts means "everything but these". Hosts are compared in one spelling — no trailing dot, an address as the address it is — so `169.254.169.254.`, `[::ffff:169.254.169.254]`, `2852039166` and `0xa9.0xfe.0xa9.0xfe` are all the denied `169.254.169.254`. **`*` means the public internet**: loopback, link-local (cloud metadata), multicast and unspecified addresses (`0`, `127.0.0.1`, `[::1]`, `localhost`) are reached only through an entry that is the address itself or `localhost`, and private ranges (10/8, 172.16/12, 192.168/16, 100.64/10, fc00::/7) only through an entry other than `*`. The proxy resolves every name itself, checks every address it resolves to against the same rules and against `DeniedHosts`, and connects to the address it checked — so a name that resolves to the metadata service, or to this machine, is refused even under an allowed wildcard, and a second lookup cannot answer differently (the name still reaches the server in `Host` and SNI). WebRTC is the one way a page sends traffic around the proxy (STUN and TURN over UDP, with names it resolves itself): Chromium is launched with `--force-webrtc-ip-handling-policy=disable_non_proxied_udp` and Firefox with peer connections off. Loopback goes through the proxy too: Chromium by the `<-loopback>` bypass rule, Firefox by `network.proxy.allow_hijacking_localhost`. WebKit has neither switch — it may send WebRTC and a page's requests to this machine around the proxy (the request filter still sees a page's own requests, not its WebSockets) — so a host whose policy must hold against hostile pages uses Chromium or Firefox. |
| No ambient filesystem | Every path in this API is a virtual one. A screenshot, a PDF and a storage state come back to this process as bytes and go out through the run's `IFileSystem`; an upload or an init script is read from it. The driver is never given a path it could open, so a traversal has nothing to reach. `record_video_dir`, `record_har_path` and `downloads_path` are refused, and every context is opened with downloads off (`AcceptDownloads = false`, persistent contexts included, whatever host code asked for), so a page cannot make the driver save a file on the host's disk. |
| Deterministic limits | `MaxContexts`, `MaxPagesPerContext` and `MaxTransferBytes` are enforced and raise when reached. A popup the page opens (`window.open`, `target=_blank`) counts against `MaxPagesPerContext` and is closed as it appears past it. The proxy counts connections: one context may have `MaxConnectionsPerContext` (128) open — a tunnel past it is answered 503 and a plain request reset, both a network error to the page, and no other context is affected — and the whole session `MaxConnections` (2048, which is `MaxContexts` times the first at their defaults: raise it with them). A connection without a byte either way for `ConnectionIdleTimeout` (ten minutes) is closed, a quiet WebSocket included; traffic one way keeps it open. **Web workers and iframes count against no cap**: a page may start as many as it likes, and what bounds them is the run's deadline (`ExecutionLimits.Timeout`, or the shell's), at whose end the run's contexts close and everything in them goes too. A host serving pages or scripts it does not trust therefore sets one; and with `KeepContextsBetweenRuns` the contexts, workers and frames included, outlive the run until the host sweeps them. Their network connections do count, against the page's context. `MaxTransferBytes` holds for every value whose size a page or a server decides, as well as for files read and written: `evaluate` results, `page.content()`, the text, markup, value and attributes of an element, `page.title()`, `page.url`, response bodies, headers, a request's `post_data`, console messages, page errors, cookies, `storage_state`, screenshots and PDFs. A list or a mapping is held to it in total. A driver error that quotes the page is cut to it instead, so it stays the error it was. Where the size can be known first, a value over it is refused before it reaches this process: a string from an `evaluate` and the page's markup are measured in the page, a response by its `Content-Length` or by what was received for it. Everything else is measured once it arrives, an object an `evaluate` returns and a compressed response included, and refused before the script sees it. A value sent to the page that contains itself, or nests more than 64 levels, is a `ValueError` rather than a walk of the host's stack. `DefaultTimeout` is a ceiling, not a default: a script may wait for less and never for more, including through `set_default_timeout` and `wait_for_timeout`. A driver call cannot outlive the run: its deadline (`ExecutionLimits.Timeout`; under the shell, what is left of the shell's timeout) and its cancellation end the wait, close the run's contexts and end the program — as the uncatchable `TimeoutError` a run's deadline always is, or as a cancellation no `except` sees. With neither, a call that has no driver timeout of its own (`page.evaluate("new Promise(() => {})")`) still ends as `TimeoutError` past the longer of `DefaultTimeout` and `LaunchTimeout`, plus five seconds. |
| Multi-tenant isolation | One browser, one **context** per script — which is the unit Playwright isolates cookies, storage and cache on. Two tenants over one session share nothing they can observe. `browser.close()` closes what the calling script opened and leaves the browser running for everyone else, and the run's contexts go back at the end of the run whether the script asked or not — a clean finish, an uncaught exception and a limit reached all release them. |
| No host exception reaches a script | Every driver call is translated: a Playwright failure becomes `playwright.sync_api.Error`, a wait that ran out becomes `TimeoutError`, and anything else becomes `Error` with the type name kept in the message. Neither class is a builtin, so an unregistered sandbox cannot even name them. The two things that are deliberately *not* translated are the run's end — its cancellation and its resource limits — which stay as uncatchable as they are everywhere else in the interpreter. `BrowserType.executable_path` is refused rather than answered: it is a path on the host. |

## What is implemented

The mapping is from the **Python** `sync_api` to the .NET driver, method by method:
`sync_playwright`, `Playwright`, `BrowserType`, `Browser`, `BrowserContext`, `Page`,
`Locator`, `FrameLocator`, `ElementHandle`, `Request`, `Response`, `ConsoleMessage`,
`Keyboard`, `Mouse`, and `expect()` with its locator and page assertions in both the
`to_*` and `not_to_*` forms.

Keyword arguments are read by name and **anything left over is a `TypeError`**, as CPython
gives you. That is deliberate: silently dropping `wait_until="networkidle"` would leave a
program believing it waited.

Arguments upstream types as `str | Pattern` take either, and the distinction is kept because
the two mean different things — a string matches loosely, case-insensitively and by
substring, a pattern matches as written:

```python
import re

page.get_by_role("button", name=re.compile(r"^Save"))
page.locator("p").filter(has_text=re.compile(r"\d+"))
expect(page).to_have_url(re.compile(r"^https://example\.com/orders/\d+$"))
```

A sequence mixing strings and patterns is refused by name: the driver has an overload for a
sequence of each and none for a mixture, and flattening one would pick a meaning silently.

### What is not, and why

| Absent | Why |
|---|---|
| `playwright.async_api` | The interpreter runs a program to completion synchronously; there is no event loop to await on. The import fails with a sentence saying so. |
| `page.on(...)`, `expect_event`, `wait_for_event` | Nothing can call into the interpreter while a script is blocked in it. Use the pull-based accessors the driver records for you: `page.console_messages()`, `page.requests()`, `page.page_errors()`. |
| `page.route(...)`, `context.route(...)` | Request filtering is the host's, and it is already installed. A script-installed handler would sit in front of it. |
| `expose_function`, `expose_binding`, `add_locator_handler` | The same reason as events: they call back from the browser's thread. |
| `launch_persistent_context`, `connect`, `connect_over_cdp` | A profile on the host's disk, and a browser the host did not launch. A host that wants a tenant's profile kept gives its scope a `ProfileDirectory`. |
| `expect.set_options(...)` | The driver holds that default in a process-wide static, so one script setting it would change another tenant's assertions. Per-call `timeout=` does the same job for one caller. |
| A callable where upstream accepts one — `wait_for_url(lambda url: …)` | It would have to run on the driver's thread while the interpreter is blocked, which is the same obstacle the event API hits. A string or a pattern covers it. |
| Frames, workers, tracing, CDP | Not modelled. `page.frame_locator(selector)` covers reaching into an `iframe`. |

Each of these reports what was asked for and why it is unavailable, rather than being
missing and looking like a typo.

## Testing it

`tests/Computerwelt.Playwright.Tests/` has three parts. `NavigationPolicyTests` covers the
security boundary with no browser at all. `ScenarioTests` is a corpus of Python programs run
through the shell's `python` command against a real Chromium — written as fixtures, because
the thing under test is a Python API and the test should be the Python a caller would write.
`LifetimeTests` covers what happens to a context when the script that opened it stops caring:
no `close()`, an uncaught exception, a limit reached.

No scenario reaches the network: the pages are `set_content` and `data:` URLs, and the one
that names a real host is asserting that it is refused. The fixture installs a browser with
`PlaywrightBrowsers.InstallAsync` if the machine has none, which is also the only place this
repository dogfoods that helper.

```bash
dotnet test tests/Computerwelt.Playwright.Tests
COMPUTERWELT_SKIP_PLAYWRIGHT=1 dotnet test    # no browser available
```
