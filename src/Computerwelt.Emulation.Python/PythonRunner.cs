using Computerwelt.Emulation.Python.Builtins;
using Computerwelt.Emulation.Python.Compilation;
using Computerwelt.Emulation.Python.Parsing;
using Computerwelt.Emulation.Python.Runtime;

namespace Computerwelt.Emulation.Python;

/// <summary>
/// Runs Python source in a sandbox.
/// </summary>
/// <remarks>
/// The sandbox has no filesystem, no environment and no network of its own. Anything a
/// script can reach was handed to it by the host — through <see cref="Libraries"/>,
/// <see cref="Modules"/> or an external function — which is the same posture the shell half
/// of this repository takes, and the reason the two can share one virtual filesystem later.
/// </remarks>
public sealed class PythonRunner
{
    /// <summary>Creates a runner with the given limits.</summary>
    public PythonRunner(ExecutionLimits? limits = null) => Limits = limits ?? ExecutionLimits.Default;

    /// <summary>The per-run resource caps.</summary>
    public ExecutionLimits Limits { get; }

    /// <summary>
    /// Modules the host makes importable, by name.
    /// </summary>
    /// <remarks>
    /// One object, shared by every run of this runner. That is fine for a module that holds
    /// no state and wrong for one that does — a counter here is a counter two tenants share.
    /// Prefer <see cref="Libraries"/>, which builds a module per run.
    /// </remarks>
    public Dictionary<string, PyObject> Modules { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Functions the host exposes to the sandbox, by name.
    /// </summary>
    /// <remarks>
    /// This is the only route out. A script cannot open a file, read an environment
    /// variable or make a request except through a function the host put here, which is
    /// what makes the sandbox's outward surface a list the host wrote.
    /// </remarks>
    public Dictionary<string, Func<PyObject[], PyObject>> ExternalFunctions { get; } =
        new(StringComparer.Ordinal);

    /// <summary>
    /// Functions the host exposes to the sandbox, each receiving the run's environment.
    /// </summary>
    /// <remarks>
    /// The same route out as <see cref="ExternalFunctions"/>, for host code that needs to do
    /// its work <i>in</i> the sandbox rather than beside it: each call is handed the
    /// <see cref="PythonHostContext">environment</see> of the run that made it — its
    /// filesystem, working directory, environment and clock. A function that wants none of
    /// that belongs in <see cref="ExternalFunctions"/>; one that wants a module around it
    /// belongs in <see cref="Libraries"/>.
    /// </remarks>
    public Dictionary<string, Func<PythonHostContext, PyObject[], PyObject>> HostFunctions { get; } =
        new(StringComparer.Ordinal);

    /// <summary>
    /// Libraries the host adds to the importable set.
    /// </summary>
    /// <remarks>
    /// The recommended way to extend the sandbox's vocabulary. Unlike <see cref="Modules"/>,
    /// a library is built per run and on first import, so two runs never share one module's
    /// state and a library nothing imports costs nothing. A library's name wins over a
    /// standard module of the same name, and over one in <see cref="Modules"/>.
    /// </remarks>
    public List<PythonLibrary> Libraries { get; } = [];

    /// <summary>
    /// The filesystem the program can reach, or <see langword="null"/> for none.
    /// </summary>
    /// <remarks>
    /// With no filesystem, <c>os</c> and <c>pathlib</c> are not importable and <c>open</c>
    /// is not defined — the sandbox says there is nothing there rather than offering an
    /// interface that always fails.
    /// </remarks>
    public IPyFileSystem? FileSystem { get; set; }

    /// <summary>
    /// <see cref="FileSystem"/> as the program reaches it: a path with a NUL in it is refused
    /// as CPython refuses it (<see cref="NullCheckedFileSystem"/>).
    /// </summary>
    private IPyFileSystem? RunFileSystem => FileSystem is null ? null : NullCheckedFileSystem.Wrap(FileSystem);

    /// <summary>The clock the sandbox reads, which a host may fix for reproducibility.</summary>
    public TimeProvider? TimeProvider { get; set; }

    /// <summary>Values the host defines in the program's global namespace before it runs.</summary>
    public Dictionary<string, PyObject> Variables { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// What <c>sys.argv</c> reports, program name first.
    /// </summary>
    /// <remarks>
    /// Left empty, <c>sys.argv</c> is <c>["&lt;script&gt;"]</c>. A host running Python as a
    /// command fills this in from the real invocation, which is why
    /// <c>python script.py --flag value</c> behaves the way a script expects.
    /// </remarks>
    public List<string> Arguments { get; } = [];

    /// <summary>
    /// What the program reads from standard input, or <see langword="null"/> for none.
    /// </summary>
    /// <remarks>
    /// With none, <c>input()</c> and <c>sys.stdin</c> are absent rather than present and
    /// empty — the same rule the filesystem follows. A host that puts Python in the middle
    /// of a pipeline sets this to whatever the previous stage produced.
    /// </remarks>
    public string? StandardInput { get; set; }

    /// <summary>
    /// How long a <c>time.sleep</c> may still wait, asked at each sleep, or
    /// <see langword="null"/> for as long as it asked (up to <see cref="ExecutionLimits.MaxSleep"/>).
    /// </summary>
    /// <remarks>
    /// For a host running Python inside a wider time budget: the shell's <c>python</c> command
    /// hands it what is left of the shell's timeout, so a sleep is shortened to it exactly as the
    /// shell's own <c>sleep</c> is.
    /// </remarks>
    public Func<TimeSpan>? SleepBudget { get; set; }

    /// <summary>
    /// Whether a program that printed nothing has the value of its trailing expression printed
    /// for it, as an interpreter's prompt does. Default false.
    /// </summary>
    /// <remarks>
    /// For a host answering <c>python -c "2 + 3"</c>. The value's <c>repr</c> may be the
    /// program's own code, so it is taken inside the run and under its limits, where a host
    /// calling <c>Repr()</c> on <see cref="RunResult.Value"/> afterwards would have neither.
    /// </remarks>
    public bool EchoValue { get; set; }

    /// <summary>Runs <paramref name="source"/> and reports what happened.</summary>
    /// <param name="source">The program.</param>
    /// <param name="fileName">What a traceback calls it.</param>
    /// <param name="cancellationToken">
    /// Stops the run from outside: between instructions, and in the middle of a <c>time.sleep</c>.
    /// A cancelled run ends with <see cref="OperationCanceledException"/> rather than a result.
    /// </param>
    public RunResult Run(string source, string fileName = "<stdin>", CancellationToken cancellationToken = default)
    {
        var machine = CreateMachine(fileName);

        machine.Cancellation = cancellationToken;

        try
        {
            return Execute(machine, machine.Globals, source, fileName);
        }
        finally
        {
            // Whatever happened — a clean end, an uncaught exception, a limit reached — the
            // libraries this run built get told it is over, so anything they are holding on
            // the program's behalf is handed back. The result is already built by here, so
            // nothing a callback does can change what the run reported.
            machine.CompleteRun();
        }
    }

    /// <summary>
    /// Opens a session: one machine and one namespace that successive runs — the cells of a
    /// notebook — share, configured from this runner.
    /// </summary>
    public PythonSession StartSession() => new(CreateMachine("<cell>"));

    /// <summary>Builds a machine configured from this runner, its namespace ready to run in.</summary>
    internal VirtualMachine CreateMachine(string fileName)
    {
        var globals = new PyDict();
        // Sized for the builtin names and the exception classes, so filling it never resizes.
        var builtins = new PyDict(256);

        // The builtins close over the machine — `print` writes to its buffers, `sorted`
        // calls back into it — so the namespace is filled after the machine exists rather
        // than passed to its constructor.
        var machine = new VirtualMachine(globals, builtins, Limits) { SleepBudget = SleepBudget };

        BuiltinNamespace.Populate(machine, builtins);

        // One stream object serves both `sys.stdin` and `input()`, so a program that mixes
        // them reads each line once rather than seeing the input twice.
        var standardInput = StandardInput is { } text
            ? new Computerwelt.Emulation.Python.Modules.PyMemoryStream(binary: false, text)
            : null;

        foreach (var (name, module) in Computerwelt.Emulation.Python.Modules.StandardLibrary.Create(
                     machine, TimeProvider, RunFileSystem, Arguments, standardInput))
        {
            machine.Modules[name] = module;
        }

        if (standardInput is not null)
        {
            builtins.Set(
                new PyStr("input"),
                Computerwelt.Emulation.Python.Modules.SysModule.CreateInput(machine, standardInput));
        }

        // `open` exists only when there is somewhere to open a file.
        if (RunFileSystem is { } fileSystem)
        {
            builtins.Set(new PyStr("open"), Computerwelt.Emulation.Python.Modules.OsModule.CreateOpen(fileSystem));
        }

        // Host-supplied modules override the standard set, so an embedder can substitute
        // its own implementation of a name.
        foreach (var (name, module) in Modules)
        {
            machine.Modules[name] = module;
        }

        RegisterLibraries(machine);

        foreach (var (name, implementation) in ExternalFunctions)
        {
            globals.Set(new PyStr(name), new PyBuiltinFunction(name, implementation));
        }

        foreach (var (name, implementation) in HostFunctions)
        {
            // One context per function per run: it reads the environment through the
            // filesystem rather than copying it, so a call made after a `cd` sees the new
            // working directory.
            var context = new PythonHostContext(name, machine, RunFileSystem, TimeProvider ?? System.TimeProvider.System);

            globals.Set(
                new PyStr(name),
                new PyBuiltinFunction(name, arguments => implementation(context, arguments)));
        }

        foreach (var (name, value) in Variables)
        {
            globals.Set(new PyStr(name), value);
        }

        globals.Set(new PyStr("__name__"), new PyStr("__main__"));
        globals.Set(new PyStr("__file__"), new PyStr(fileName));

        return machine;
    }

    /// <summary>Compiles and runs the program, turning however it ended into a result.</summary>
    /// <remarks>
    /// Everything that can call back into the program happens here, inside the run and under
    /// its limits: an exception's message comes from its class's <c>__str__</c>, and an echoed
    /// value's text from its <c>__repr__</c>. The one host exception that leaves is an
    /// <see cref="OperationCanceledException"/>: the cancellation the caller asked for, or one
    /// of the host's own functions'.
    /// </remarks>
    private RunResult Execute(VirtualMachine machine, PyDict globals, string source, string fileName)
    {
        using var running = machine.Enter();

        try
        {
            try
            {
                // The program's own source is parsed and compiled under the run's clock, as
                // exec()'s is: a script of a million lines is work like any other.
                machine.StartClock();
                var code = Compiler.CompileModule(Parser.Parse(source), fileName);
                var value = machine.RunModule(code);

                if (EchoValue && value is not PyNone && machine.StdoutLength == 0)
                {
                    machine.Write(value.Repr() + "\n");
                }

                return Result(succeeded: true) with { Value = value };
            }
            catch (PythonSyntaxError error)
            {
                return Result(succeeded: false) with
                {
                    ExitCode = 1,
                    SyntaxError = error,
                    Traceback = $"  File \"{fileName}\", line {error.Line}\nSyntaxError: {error.Message}",
                };
            }
            catch (PyRaise raise) when (raise.Exception.IsInstanceOf(PyExceptionType.SystemExit))
            {
                // `sys.exit()` and a bare `raise SystemExit` are how a script *asks* to stop, so
                // they are an ordinary ending rather than a crash: no traceback, and the status
                // the script named becomes the command's exit status.
                var (code, message) = SystemExitStatus(raise.Exception);

                if (message is not null)
                {
                    machine.WriteError(message + "\n");
                }

                return Result(succeeded: true) with { ExitCode = code, Exception = raise.Exception };
            }
            catch (PyRaise raise)
            {
                return Result(succeeded: false) with
                {
                    ExitCode = 1,
                    Exception = raise.Exception,
                    Traceback = FormatTraceback(machine, raise.Exception, fileName),
                };
            }
        }
        catch (Exception failure) when (ResourceFailure(failure) is { } exception)
        {
            return Result(succeeded: false) with
            {
                ExitCode = 1,
                Exception = exception,
                Traceback = exception.FormatLimitTraceback(fileName),
            };
        }

        RunResult Result(bool succeeded) => new()
        {
            Succeeded = succeeded,
            Stdout = machine.Stdout,
            Stderr = machine.Stderr,
            Globals = globals,
        };
    }

    /// <summary>
    /// A traceback for the host, held to the output limit: the message in it is as long as the
    /// program made it.
    /// </summary>
    internal static string FormatTraceback(VirtualMachine machine, PyException exception, string fileName)
    {
        var text = exception.FormatTraceback(fileName);

        // Not added to what was printed: a program that filled its output and then failed
        // should report the failure.
        return text.Length <= machine.Limits.MaxOutputCharacters ? text : throw VirtualMachine.OutputLimit(machine.Limits);
    }

    /// <summary>
    /// The Python error a run ends with when a resource gave out underneath it or a host
    /// exception reached the top of the run, or null for one that must reach the host — the
    /// run's cancellation.
    /// </summary>
    /// <remarks>
    /// A limit the machine enforces arrives as <see cref="ResourceLimitExceededException"/>.
    /// The other two are the last resort behind the limits: a recursion no depth cap
    /// anticipated reaching the host stack's margin, and the host refusing an allocation
    /// no measurement saw coming. Each is a resource the program used up — so it ends the
    /// program, as <c>RecursionError</c> or <c>MemoryError</c>, rather than crossing into
    /// the host as though the host had failed.
    /// </remarks>
    internal static PyException? ResourceFailure(Exception failure) => failure switch
    {
        ResourceLimitExceededException limit => limit.Exception,
        PyRaise raise => raise.Exception,
        InsufficientExecutionStackException => new PyException(
            PyExceptionType.RecursionError, "maximum recursion depth exceeded"),
        OutOfMemoryException => new PyException(PyExceptionType.MemoryError, "out of memory"),

        // Outside any frame — compiling the program — nothing else is caught either; what
        // would be a host exception leaving the run is the Python error it amounts to.
        _ => HostErrors.Translate(failure),
    };

    /// <summary>
    /// Arranges for the host's libraries to be built when, and only when, a program imports
    /// one of them.
    /// </summary>
    /// <remarks>
    /// A library's name is taken off the module table first, so that a host replacing a
    /// standard module wins the lookup — the eager entry would otherwise be found before the
    /// resolver was ever asked.
    /// </remarks>
    private void RegisterLibraries(VirtualMachine machine)
    {
        var libraries = new Dictionary<string, PythonLibrary>(StringComparer.Ordinal);

        foreach (var library in Libraries)
        {
            libraries[library.Name] = library;
            machine.Modules.Remove(library.Name);
        }

        var timeProvider = TimeProvider ?? System.TimeProvider.System;

        // The host's libraries are asked first, so one can replace a standard module; the
        // standard modules written in Python are the fallback before "no such module".
        machine.ModuleResolver = name =>
        {
            var library = libraries.TryGetValue(name, out var host) ? host : Computerwelt.Emulation.Python.Modules.BuiltInSources.Find(name);

            // Standard modules too large to build for every run (`numpy`) come last, built on
            // first import like a library.
            return library?.Create(new PythonHostContext(name, machine, RunFileSystem, timeProvider))
                ?? Computerwelt.Emulation.Python.Modules.StandardLibrary.CreateOnDemand(machine, name, RunFileSystem);
        };
    }

    /// <summary>
    /// Turns an uncaught <c>SystemExit</c> into a status and, when the argument was not an
    /// integer, the line CPython prints to standard error before exiting with 1.
    /// </summary>
    private static (int Code, string? Message) SystemExitStatus(PyException exception)
    {
        var argument = exception.Arguments.Count > 0 ? exception.Arguments[0] : PyNone.Instance;

        return argument switch
        {
            PyNone => (0, null),

            // Statuses are a byte on the way out of a process, and scripts do rely on
            // `sys.exit(256)` not reading as success, so the wrap is kept.
            PyInt status => ((int)(((status.Value % 256) + 256) % 256), null),
            _ => (1, MessageOf(argument)),
        };
    }

    /// <summary>The text of an exception or its argument, or CPython's stand-in when its own <c>__str__</c> raises.</summary>
    internal static string MessageOf(PyObject value)
    {
        try
        {
            return value.Display();
        }
        catch (PyRaise)
        {
            return "<exception str() failed>";
        }
    }
}

/// <summary>The outcome of one run.</summary>
public sealed record RunResult
{
    /// <summary>True when the program completed without raising.</summary>
    public required bool Succeeded { get; init; }

    /// <summary>Everything the program printed.</summary>
    public required string Stdout { get; init; }

    /// <summary>Everything the program wrote to standard error.</summary>
    public required string Stderr { get; init; }

    /// <summary>
    /// The status the program asked to exit with: 0 unless it raised.
    /// </summary>
    /// <remarks>
    /// An uncaught exception is 1; <c>sys.exit(n)</c> is <c>n</c>. A host running Python as
    /// a command reports this as the command's exit status.
    /// </remarks>
    public int ExitCode { get; init; }

    /// <summary>The uncaught exception, when one ended the run.</summary>
    public PyException? Exception { get; init; }

    /// <summary>The syntax error, when the source could not be parsed.</summary>
    public PythonSyntaxError? SyntaxError { get; init; }

    /// <summary>The formatted traceback, when the run failed.</summary>
    public string? Traceback { get; init; }

    /// <summary>
    /// The value of the program's last statement, when that was a bare expression.
    /// </summary>
    /// <remarks>
    /// <see cref="PyNone"/> for anything else, so a caller can tell <c>2 + 3</c> from
    /// <c>x = 2 + 3</c> and echo only the first — which is how <c>python -c</c> behaves.
    /// </remarks>
    public PyObject Value { get; init; } = PyNone.Instance;

    /// <summary>The module namespace after the run.</summary>
    public required PyDict Globals { get; init; }

    /// <summary>The exception's class name, or null when the run succeeded.</summary>
    public string? ExceptionType => Exception?.TypeName ?? (SyntaxError is not null ? "SyntaxError" : null);
}
