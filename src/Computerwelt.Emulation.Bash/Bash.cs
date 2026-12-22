using Computerwelt.Emulation.Bash.Builtins;
using Computerwelt.Emulation.Bash.Interpreter;
using Computerwelt.Emulation.Bash.Parsing;

namespace Computerwelt.Emulation.Bash;

/// <summary>
/// A sandboxed bash session.
/// </summary>
/// <remarks>
/// <para>
/// One instance is one isolated world: its own filesystem, variables and limits. Two
/// instances share nothing mutable, so a host can run scripts for different tenants
/// concurrently without any further arrangement.
/// </para>
/// <para>
/// State persists between <see cref="ExecAsync(string, CancellationToken)"/> calls, as it
/// would in a terminal session: variables set by one call are visible to the next.
/// Limits, however, are per-call.
/// </para>
/// </remarks>
public sealed class Bash
{
    private readonly CommandTable _commands;

    internal Bash(
        ShellState state,
        IFileSystem fileSystem,
        ExecutionLimits limits,
        CommandTable commands)
    {
        State = state;
        FileSystem = fileSystem;
        Limits = limits;
        _commands = commands;
    }

    /// <summary>Creates a session with the default configuration.</summary>
    public static Bash Create() => new BashBuilder().Build();

    /// <summary>Starts configuring a session.</summary>
    public static BashBuilder CreateBuilder() => new();

    /// <summary>The session's shell state.</summary>
    public ShellState State { get; }

    /// <summary>The session's virtual filesystem.</summary>
    public IFileSystem FileSystem { get; }

    /// <summary>The per-execution limits.</summary>
    public ExecutionLimits Limits { get; }

    /// <summary>The current working directory.</summary>
    public VPath WorkingDirectory => State.WorkingDirectory;

    /// <summary>
    /// The names of every registered command.
    /// </summary>
    /// <remarks>
    /// Names an <see cref="ICommandResolver"/> answers for are not listed: a resolver is
    /// asked about one name at a time and is never enumerated.
    /// </remarks>
    public IReadOnlyCollection<string> BuiltinNames => _commands.Names;

    /// <summary>Runs <paramref name="script"/> and returns its result.</summary>
    public ValueTask<ExecResult> ExecAsync(string script, CancellationToken cancellationToken = default) =>
        ExecAsync(script, new ExecOptions(), cancellationToken);

    /// <summary>Runs <paramref name="script"/> with per-call options.</summary>
    public async ValueTask<ExecResult> ExecAsync(string script, ExecOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        script ??= string.Empty;

        var budget = new ExecutionBudget(Limits, cancellationToken);

        var savedPositional = State.Positional;
        var savedName = State.ScriptName;

        if (options.PositionalParameters is { } positional)
        {
            State.Positional = [.. positional];
        }

        if (options.ScriptName is { } name)
        {
            State.ScriptName = name;
        }

        try
        {
            try
            {
                if (script.Length > Limits.MaxInputBytes)
                {
                    throw new LimitExceededException("max_input_bytes", Limits.MaxInputBytes);
                }

                var parsed = Parser.Parse(script, budget);

                if (State.Options.NoExec)
                {
                    return ExecResult.Success;
                }

                var interpreter = new Interpreter.Interpreter(State, FileSystem, budget, _commands);
                var result = await interpreter.RunAsync(parsed, options.Stdin, cancellationToken);
                State.LastExitCode = result.ExitCode;

                // The EXIT trap runs once the script is finished, whatever ended it, and
                // its output is appended to the script's own.
                var atExit = await interpreter.RunTrapAsync("EXIT", cancellationToken);

                if (!atExit.Stdout.IsEmpty || !atExit.Stderr.IsEmpty)
                {
                    result = result with
                    {
                        Stdout = StreamData.Concat(result.Stdout, atExit.Stdout),
                        Stderr = StreamData.Concat(result.Stderr, atExit.Stderr),
                    };
                }

                return result;
            }
            catch (LimitExceededException e)
            {
                return ExecResult.Error($"bash: {e.Message}\n", ExitCodes.Failure);
            }
            catch (ParseException e)
            {
                // The script, or a fragment parsed at run time that no narrower handler
                // claimed: a syntax error, not a host exception leaving the sandbox.
                return ExecResult.Error($"bash: {e.Message}\n", ExitCodes.Usage);
            }
            catch (InsufficientExecutionStackException)
            {
                // The last resort behind every depth cap: a recursion no cap anticipated
                // reached the end of the host stack's margin.
                return ExecResult.Error(
                    $"bash: resource limit exceeded: max_nesting_depth (limit: {Limits.MaxNestingDepth})\n",
                    ExitCodes.Failure);
            }
            catch (OutOfMemoryException)
            {
                // The host refused an allocation the script asked for. The script's state is
                // unreachable once this unwinds, so the memory comes back; what must not
                // happen is the exception reaching the host as though the host had failed.
                return ExecResult.Error("bash: resource limit exceeded: memory exhausted\n", ExitCodes.Failure);
            }
            catch (ShellException e) when (e.Kind is ShellErrorKind.Timeout or ShellErrorKind.Cancelled)
            {
                return ExecResult.Error($"bash: {e.Message}\n", e.ExitCode);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // The backstop. Every error a script can cause has its own handler nearer to
                // where it arises, with the status and the flow bash gives it; one that none
                // of them anticipated still ends the script, not the host's call.
                return ExecResult.Error($"bash: {e.Message}\n", ExitCodes.Failure);
            }
        }
        finally
        {
            State.Positional = savedPositional;
            State.ScriptName = savedName;

            // The budget is this run's: what the host sets between runs is not measured against it.
            State.Budget = null;
        }
    }

    /// <summary>Sets an exported environment variable.</summary>
    public void SetEnvironmentVariable(string name, string value)
    {
        State.Set(name, value);
        State.GetOrCreate(name).Attributes |= VariableAttributes.Exported;
    }

    /// <summary>Reads a shell variable, or <see langword="null"/> when unset.</summary>
    public string? GetVariable(string name) => State.Get(name);
}

/// <summary>Per-call execution options.</summary>
public sealed record ExecOptions
{
    /// <summary>Standard input for the script.</summary>
    public StreamData? Stdin { get; init; }

    /// <summary>Positional parameters <c>$1</c> onwards for this call.</summary>
    public IReadOnlyList<string>? PositionalParameters { get; init; }

    /// <summary><c>$0</c> for this call.</summary>
    public string? ScriptName { get; init; }
}
