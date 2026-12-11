// The bridge from the Bash extension model to host commands: an IBuiltin (a
// DelegateBuiltin, a command of the Bash half, an IShellExtension's) run for a
// guest process (LinuxSandboxBuilder.WithBuiltin, HostCommands.FromBuiltin).
// No upstream counterpart: commands.ts has only the handler form.
//
// Per guest invocation the builtin gets a BuiltinContext of its own:
//   name, arguments   the guest process's
//   State             a fresh ShellState: the working directory is the guest's
//                     cwd, the guest's environment as exported variables
//   FileSystem        the guest's own files as the guest process sees them
//                     (HostCommandContext.FileSystem): by default a file server
//                     the guest runs as that process (GuestFileSystem.cs); with
//                     the opt-in host root (GuestRoot.cs) that file system and
//                     the mounts in place (GuestMountView). Either way the cwd
//                     and every path mean what they mean in the guest
//   Budget            the sandbox's ExecutionLimits, cancelled when the guest
//                     process is gone or the timeout passes
//   Stdin             the guest's stdin read to its end before the builtin runs
//                     (a Bash builtin takes its input whole), capped at
//                     MaxOutputBytes; none when stdin is a terminal, as a Bash
//                     builtin has none when nothing is piped or redirected
//   Hooks             none: there is no shell to call back into, so a builtin
//                     that runs other commands (xargs, find -exec) fails
// Its ExecResult goes back as bytes: stdout, then stderr, then the exit status.
using Computerwelt.Emulation.Bash;
using Computerwelt.Emulation.Bash.Builtins;
using Computerwelt.Emulation.Bash.Interpreter;

namespace Computerwelt.Unkernel;

/// <summary>Host commands made from the Bash half's extension model.</summary>
public static class HostCommands
{
    /// <summary>
    /// <paramref name="builtin"/> as a host command: each guest process that runs it gets a
    /// <see cref="BuiltinContext"/> of its own (the guest's arguments, environment and working
    /// directory, the guest's file system (<see cref="HostCommandContext.FileSystem"/>), its stdin read whole) and runs
    /// under <paramref name="limits"/> (default <see cref="ExecutionLimits.Default"/>): the timeout
    /// (exit 124), and <see cref="ExecutionLimits.MaxOutputBytes"/> for stdin, stdout and stderr
    /// each (past it the command fails, saying so on stderr).
    /// </summary>
    public static HostCommand FromBuiltin(IBuiltin builtin, ExecutionLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(builtin);
        ExecutionLimits l = limits ?? ExecutionLimits.Default;
        return ctx => RunAsync(builtin, l, ctx);
    }

    static async ValueTask<HostCommandResult> RunAsync(IBuiltin builtin, ExecutionLimits limits, HostCommandContext ctx)
    {
        string name = ctx.Name;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.CancellationToken);
        cts.CancelAfter(limits.Timeout);
        CancellationToken ct = cts.Token;
        try
        {
            StreamData? stdin = null;
            if (!ctx.StdinIsTerminal)
            {
                try
                {
                    stdin = StreamData.FromBytes(await ctx.ReadAllStdinAsync(limits.MaxOutputBytes, ct).ConfigureAwait(false));
                }
                catch (IOException e) when (!ctx.CancellationToken.IsCancellationRequested)
                {
                    await Write(ctx.Stderr, $"{name}: {e.Message} (MaxOutputBytes)\n", ct).ConfigureAwait(false);
                    return 1;
                }
            }

            var state = new ShellState { WorkingDirectory = VPath.Parse(ctx.WorkingDirectory.StartsWith('/') ? ctx.WorkingDirectory : "/" + ctx.WorkingDirectory) };
            foreach ((string k, string v) in ctx.Environment)
            {
                state.Set(k, v);
                if (state.LookupRaw(k) is { } variable) variable.Attributes |= VariableAttributes.Exported;
            }
            var context = new BuiltinContext(name, ctx.Arguments, state, ctx.FileSystem, new ExecutionBudget(limits, ct), stdin);

            ExecResult r;
            try
            {
                r = await builtin.ExecuteAsync(context, ct).ConfigureAwait(false);
            }
            catch (ShellException e) when (!ct.IsCancellationRequested)
            {
                await Write(ctx.Stderr, $"{name}: {Unprefixed(e.Message, name)}\n", ct).ConfigureAwait(false);
                return e.ExitCode;
            }

            int code = r.ExitCode;
            bool cut = await Out(ctx.Stdout, r.Stdout, r.StdoutTruncated, limits, ct).ConfigureAwait(false);
            cut |= await Out(ctx.Stderr, r.Stderr, r.StderrTruncated, limits, ct).ConfigureAwait(false);
            if (cut)
            {
                await Write(ctx.Stderr, $"{name}: output truncated at {limits.MaxOutputBytes} bytes (MaxOutputBytes)\n", ct).ConfigureAwait(false);
                if (code == 0) code = 1;
            }
            return code;
        }
        catch (OperationCanceledException) when (!ctx.CancellationToken.IsCancellationRequested)
        {
            // The timeout: as `timeout` and LinuxSandbox.ExecAsync report it.
            await Write(ctx.Stderr, $"{name}: timed out after {limits.Timeout.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}s\n", default).ConfigureAwait(false);
            return 124;
        }
        catch (Exception e) when (e is not OperationCanceledException && !ctx.CancellationToken.IsCancellationRequested)
        {
            // As a handler's throw (stderr, exit 1), without the name twice ("xargs: xargs: ...").
            await Write(ctx.Stderr, $"{name}: {Unprefixed(e.Message, name)}\n", default).ConfigureAwait(false);
            return 1;
        }
    }

    static string Unprefixed(string message, string name) =>
        message.StartsWith(name + ": ", StringComparison.Ordinal) ? message[(name.Length + 2)..] : message;

    /// <summary>Writes <paramref name="data"/> up to the cap; true when it was cut (here or by the builtin).</summary>
    static async ValueTask<bool> Out(Stream s, StreamData data, bool truncated, ExecutionLimits limits, CancellationToken ct)
    {
        if (data.Length > limits.MaxOutputBytes)
        {
            await s.WriteAsync(data.Memory[..(int)limits.MaxOutputBytes], ct).ConfigureAwait(false);
            return true;
        }
        if (!data.IsEmpty) await s.WriteAsync(data.Memory, ct).ConfigureAwait(false);
        return truncated;
    }

    static ValueTask Write(Stream s, string text, CancellationToken ct) => s.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text), ct);
}
