using System.Text;
using Computerwelt.Emulation.Python;
using Computerwelt.Emulation.Python.Runtime;

namespace Computerwelt.Playwright.Interop;

/// <summary>
/// One run's view of the browser backend.
/// </summary>
/// <remarks>
/// <para>
/// Built when a program first imports <c>playwright</c> and discarded when the run ends, so
/// it carries no state between tenants. What it holds is the run's environment — its virtual
/// filesystem, its limits — plus the host's session, which is shared and read-only from
/// here.
/// </para>
/// <para>
/// It is also where the two halves of the impedance mismatch are absorbed: Playwright's .NET
/// API is asynchronous and Python's <c>sync_api</c> is not, and every file path a script
/// hands to Playwright names a file in the sandbox rather than on the host's disk.
/// </para>
/// </remarks>
internal sealed class Bridge
{
    private readonly CancellationToken _cancellationToken;

    public Bridge(PythonHostContext context, PlaywrightScope scope, CancellationToken cancellationToken)
    {
        Context = context;
        Scope = scope;
        _cancellationToken = cancellationToken;
    }

    /// <summary>The run's environment: its filesystem, working directory and limits.</summary>
    public PythonHostContext Context { get; }

    /// <summary>
    /// The tenant's share of the browser backend: its host list and its cap. Every context this
    /// run opens goes through it, so the host can see what the tenant has open.
    /// </summary>
    public PlaywrightScope Scope { get; }

    /// <summary>The host's browser backend, shared with every other run.</summary>
    public PlaywrightSession Session => Scope.Session;

    /// <summary>The host's configuration.</summary>
    public PlaywrightOptions Options => Session.Options;

    /// <summary>What the browser may reach.</summary>
    public NavigationPolicy Policy => Scope.Policy;

    /// <summary>Every browser context this run opened or picked up, so all of them can be closed at once.</summary>
    public List<Api.PyBrowserContext> Contexts { get; } = [];

    /// <summary>Whether the contexts an earlier run left open have been wrapped for this one.</summary>
    public bool Adopted { get; set; }

    /// <summary>
    /// Lets go of what this run has open: closes it, or - for a scope that keeps its contexts between
    /// runs (<see cref="PlaywrightScopeOptions.KeepContextsBetweenRuns"/>) - only stops tracking it, leaving
    /// the contexts and their pages for the tenant's next run.
    /// </summary>
    /// <remarks>
    /// Reached three ways, and the third is the one that matters: <c>p.stop()</c>, the exit
    /// of a <c>with sync_playwright()</c> block, and the end of the run itself. The first two
    /// are the program tidying up after itself; the last is what happens when it did not,
    /// which is the case a shared browser needs protecting from.
    /// </remarks>
    public void ReleaseAll()
    {
        if (Scope.Options.KeepContextsBetweenRuns)
        {
            Contexts.Clear();
            return;
        }

        CloseAll();
    }

    /// <summary>
    /// What the end of the run does: lets go of everything (<see cref="ReleaseAll"/>) with waits no
    /// longer held to the run, whose deadline may be what ended it.
    /// </summary>
    public void RunCompleted() => Teardown(ReleaseAll);

    /// <summary>
    /// Closes every context this run has, including the ones it picked up from an earlier run, and hands
    /// the slots back to the session. What <c>browser.close()</c> asks for, and what ends a run of a scope
    /// that does not keep its contexts.
    /// </summary>
    public void CloseAll()
    {
        // Copied first: closing a context takes it out of this list.
        foreach (var context in Contexts.ToArray())
        {
            context.CloseQuietly();
        }

        Contexts.Clear();
    }

    /// <summary>
    /// Runs an asynchronous driver call to completion and reports its result to the script.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The VM is a synchronous interpreter — <c>page.click()</c> is one bytecode call that
    /// must have finished by the time the next instruction runs — so the wait happens here,
    /// once, at the boundary. The work is started on the thread pool rather than awaited in
    /// place: blocking on a task whose continuations want the calling context is how a
    /// deadlock is written, and the calling context here belongs to whatever host thread is
    /// running the script.
    /// </para>
    /// <para>
    /// The wait is bounded three ways, because some driver calls have no timeout of their own
    /// (<c>page.evaluate("new Promise(() => {})")</c> never settles). The run's cancellation and
    /// the library's end it at once, and its deadline (<see cref="ExecutionLimits.Timeout"/>, which
    /// over the shell is what is left of the shell's timeout) ends it within a poll; both end the
    /// run the way the interpreter ends it between instructions — a cancellation the program
    /// cannot catch, a <c>TimeoutError</c> it cannot catch — and close every context the run has,
    /// so the abandoned call has nothing left to wait on. With neither, the wait still ends at
    /// <see cref="Ceiling"/>, past every timeout the driver itself applies, as the
    /// <c>TimeoutError</c> a driver timeout would have raised.
    /// </para>
    /// <para>
    /// Anything thrown is translated on the way out, so no .NET exception type is ever
    /// visible to a program.
    /// </para>
    /// </remarks>
    public T Block<T>(Func<Task<T>> work)
    {
        var task = Start(work);

        Wait(task);

        try
        {
            return task.GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            throw Errors.Translate(exception, Cut);
        }
    }

    /// <summary>Runs an asynchronous driver call that produces nothing.</summary>
    public void Block(Func<Task> work)
    {
        var task = Start(async () =>
        {
            await work().ConfigureAwait(false);
            return true;
        });

        Wait(task);

        try
        {
            task.GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            throw Errors.Translate(exception, Cut);
        }
    }

    /// <summary>How often a wait looks at the run's deadline.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>How long closing a run's contexts may take once the run itself is over.</summary>
    private static readonly TimeSpan TeardownWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The longest any one driver call is waited for when nothing else ends it: the longer of the
    /// host's two driver timeouts, and a few seconds for the driver to report its own.
    /// </summary>
    public TimeSpan Ceiling =>
        TimeSpan.FromMilliseconds(Math.Max(Options.DefaultTimeout, Options.LaunchTimeout)) + TimeSpan.FromSeconds(5);

    // Set while the run's contexts are being closed on its way out: the run's deadline has passed by
    // then, or its cancellation has been asked for, and the closing must still happen.
    private int _teardown;

    /// <summary>Whether the run has been told to stop: by its own cancellation or by the library's.</summary>
    private bool Cancelled =>
        _cancellationToken.IsCancellationRequested || Context.Machine.Cancellation.IsCancellationRequested;

    private Task<T> Start<T>(Func<Task<T>> work)
    {
        if (_teardown == 0)
        {
            Stopping();
        }

        return Task.Run(work, CancellationToken.None);
    }

    // Waits for a driver call to finish, or for the run to be over.
    private void Wait(Task task)
    {
        if (_teardown > 0)
        {
            if (!Settle(task, TeardownWait, CancellationToken.None))
            {
                Abandon(task);
                throw Errors.Timeout("the browser did not finish closing in time");
            }

            return;
        }

        var ceiling = System.Diagnostics.Stopwatch.GetTimestamp()
            + (long)(Ceiling.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);

        while (!Settle(task, PollInterval, Combined()))
        {
            if (Stopping(task))
            {
                return;
            }

            if (System.Diagnostics.Stopwatch.GetTimestamp() > ceiling)
            {
                Abandon(task);
                throw Errors.Timeout(
                    $"the browser did not answer within {Ceiling.TotalSeconds:0.#}s, the longest any call is waited for "
                    + "(PlaywrightOptions.DefaultTimeout and LaunchTimeout)");
            }
        }

        // A call that failed because the run was cancelled under it is the cancellation, not a
        // driver error the program could catch.
        if (task.IsFaulted || task.IsCanceled)
        {
            Stopping(task);
        }
    }

    /// <summary>Waits up to <paramref name="time"/> for the task, cancellably; true once it has finished.</summary>
    private static bool Settle(Task task, TimeSpan time, CancellationToken cancellationToken)
    {
        try
        {
            return task.Wait(time, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // One of the run's tokens; reported by the caller's next look at the run.
            return task.IsCompleted;
        }
        catch (AggregateException)
        {
            // The task failed; its exception is read and translated by Block.
            return true;
        }
    }

    // The token a wait is interrupted by: the run's, when the library has none of its own.
    private CancellationToken Combined() =>
        _cancellationToken.CanBeCanceled ? _cancellationToken : Context.Machine.Cancellation;

    /// <summary>
    /// Ends the run if it has been told to stop or has run out of time: closes its contexts, then
    /// throws what the interpreter throws between instructions — an <see cref="OperationCanceledException"/>,
    /// or the run's uncatchable <c>TimeoutError</c>. Returns false otherwise.
    /// </summary>
    private bool Stopping(Task? abandoned = null)
    {
        Exception? stop = null;

        if (Cancelled)
        {
            stop = new OperationCanceledException(
                _cancellationToken.IsCancellationRequested ? _cancellationToken : Context.Machine.Cancellation);
        }
        else
        {
            try
            {
                // The interpreter's own check: its deadline, its memory, its cancellation. What it
                // throws is what the run ends with, and no `except` in the program can catch it.
                Context.Machine.Checkpoint();
            }
            catch (Exception exception)
            {
                stop = exception;
            }
        }

        if (stop is null)
        {
            return false;
        }

        if (abandoned is not null)
        {
            Abandon(abandoned);
        }

        Abort();
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(stop);
        return true;
    }

    /// <summary>Whether the run is being torn down - its contexts closed after its end or abort.</summary>
    public bool Aborted { get; private set; }

    // The run is over while a driver call is in flight: everything it has open is closed, for real
    // even under KeepContextsBetweenRuns, because what an interrupted call left behind is unknown.
    private void Abort()
    {
        if (Aborted)
        {
            return;
        }

        Aborted = true;
        Teardown(CloseAll);
    }

    /// <summary>Runs <paramref name="work"/> with waits bounded by <see cref="TeardownWait"/> rather than by the run.</summary>
    private void Teardown(Action work)
    {
        _teardown++;

        try
        {
            work();
        }
        finally
        {
            _teardown--;
        }
    }

    // A call nobody waits for any more: its failure, when it comes, is observed rather than left to
    // the finalizer.
    private static void Abandon(Task task) =>
        task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    /// <summary>
    /// Turns what the page returned into a Python value, held to
    /// <see cref="PlaywrightOptions.MaxTransferBytes"/> like every other transfer.
    /// </summary>
    public PyObject Returned(System.Text.Json.JsonElement? element) =>
        Values.FromScript(element, Options.MaxTransferBytes);

    /// <summary>
    /// Evaluates a script's expression with one of the driver's evaluate calls. A string over
    /// <see cref="PlaywrightOptions.MaxTransferBytes"/> is refused in the page, before it is sent
    /// (<see cref="MeasuredScript"/>); everything else is checked as it is turned into a Python value.
    /// </summary>
    /// <param name="expression">The expression, as the script gave it.</param>
    /// <param name="argument">Its argument, converted (<see cref="Values.ToScript(PyObject?, string)"/>).</param>
    /// <param name="onTarget">Whether the driver passes an element, or a list of them, before the argument.</param>
    /// <param name="evaluate">The driver's call, given the expression and argument to make it with.</param>
    public PyObject Evaluate(
        string expression, object? argument, bool onTarget,
        Func<string, object, Task<System.Text.Json.JsonElement?>> evaluate) =>
        Returned(Block(() => new MeasuredScript(expression, argument, Options.MaxTransferBytes, onTarget).RunAsync(evaluate)));

    /// <summary>Refuses text from the browser larger than <see cref="PlaywrightOptions.MaxTransferBytes"/>.</summary>
    public string Bounded(string text, string what)
    {
        if (text.Length > Options.MaxTransferBytes / 3 && Encoding.UTF8.GetByteCount(text) > Options.MaxTransferBytes)
        {
            throw OverLimit(what);
        }

        return text;
    }

    /// <summary>Refuses texts from the browser that are together larger than the cap.</summary>
    public void Bounded(IEnumerable<string?> texts, string what)
    {
        var left = (long)Options.MaxTransferBytes;

        foreach (var text in texts)
        {
            left -= Encoding.UTF8.GetByteCount(text ?? string.Empty);

            if (left < 0)
            {
                throw OverLimit(what);
            }
        }
    }

    /// <summary>
    /// The message of a failed call, cut to fit the cap: it can quote the page, and what a page throws is
    /// as long as the page likes. Cut rather than refused, so the failure stays the one it was.
    /// </summary>
    public string Cut(string message)
    {
        const string NOTE = "... (cut at PlaywrightOptions.MaxTransferBytes)";

        // A character is at most three bytes of UTF-8, so this many always fit.
        var keep = (Options.MaxTransferBytes / 3) - NOTE.Length;

        if (message.Length <= Options.MaxTransferBytes / 3 || Encoding.UTF8.GetByteCount(message) <= Options.MaxTransferBytes)
        {
            return message;
        }

        keep = Math.Max(keep, 0);

        return message[..(keep > 0 && char.IsHighSurrogate(message[keep - 1]) ? keep - 1 : keep)] + NOTE;
    }

    /// <summary>What text over the cap is refused with.</summary>
    public PyRaise OverLimit(string what) => Errors.Fail(
        $"{what} is over PlaywrightOptions.MaxTransferBytes ({Options.MaxTransferBytes} bytes).");

    /// <summary>
    /// Clamps a timeout a script asked for to the host's ceiling.
    /// </summary>
    /// <remarks>
    /// A script may wait for less than the host allows and never for more: the ceiling is
    /// what keeps a run inside its budget, and a <c>timeout=</c> argument is a request, not
    /// a grant.
    /// </remarks>
    public float? Timeout(double? milliseconds) =>
        milliseconds is null ? null : (float)Math.Min(milliseconds.Value, Options.DefaultTimeout);

    /// <summary>Refuses a URL the host's policy does not allow.</summary>
    public void RequireAllowed(string url)
    {
        if (!Policy.IsAllowed(url))
        {
            throw Errors.Fail(Policy.Refusal(url));
        }
    }

    /// <summary>
    /// Reads a file from the <i>sandbox's</i> filesystem.
    /// </summary>
    /// <remarks>
    /// Every path in this API is a virtual one. A script that uploads a file with
    /// <c>set_input_files('/tmp/report.csv')</c> uploads the bytes the sandbox holds under
    /// that name, and the browser is handed those bytes rather than a path it could open —
    /// which is what keeps a path traversal from becoming a read of the host's disk.
    /// </remarks>
    public byte[] Read(string path)
    {
        var bytes = Context.RequireFileSystem().Read(path);

        if (bytes.Length > Options.MaxTransferBytes)
        {
            throw Errors.Fail(
                $"{path} is {bytes.Length} bytes, over PlaywrightOptions.MaxTransferBytes "
                + $"({Options.MaxTransferBytes}).");
        }

        return bytes;
    }

    /// <summary>
    /// Tells the host about a screenshot or PDF the script took, through
    /// <see cref="PlaywrightScopeOptions.OnCapture"/>.
    /// </summary>
    public void Captured(PlaywrightCaptureKind kind, byte[] bytes, string? path, string? pageUrl)
    {
        if (Scope.Options.OnCapture is not { } onCapture)
        {
            return;
        }

        var contentType = kind == PlaywrightCaptureKind.Pdf ? "application/pdf" : PlaywrightCapture.ImageType(bytes);

        try
        {
            onCapture(new PlaywrightCapture(kind, bytes, contentType, path is null ? null : Absolute(path), pageUrl));
        }
#pragma warning disable CA1031 // The host's bookkeeping failing is not the script's error, and no host exception may reach it.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private string Absolute(string path) =>
        path.StartsWith('/') ? path : Context.WorkingDirectory.TrimEnd('/') + "/" + path;

    /// <summary>Reads a file from the sandbox as UTF-8 text.</summary>
    public string ReadText(string path) => Encoding.UTF8.GetString(Read(path));

    /// <summary>
    /// Writes bytes the browser produced — a screenshot, a PDF, a trace — into the sandbox.
    /// </summary>
    /// <remarks>
    /// Playwright would happily write these to a host path itself; it is never asked to.
    /// The bytes come back to this process and go out through the run's filesystem, so a
    /// screenshot lands where the surrounding shell can <c>ls</c> it and nowhere else.
    /// </remarks>
    public void Write(string path, byte[] bytes)
    {
        if (bytes.Length > Options.MaxTransferBytes)
        {
            throw Errors.Fail(
                $"{bytes.Length} bytes is over PlaywrightOptions.MaxTransferBytes "
                + $"({Options.MaxTransferBytes}).");
        }

        Context.RequireFileSystem().Write(path, bytes);
    }
}
