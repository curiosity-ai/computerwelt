using Computerwelt.Emulation.Bash;

namespace Computerwelt.Unkernel;

/// <summary>Interactive terminals and streaming programs on the sandbox (tty.ts spawn() and attach()).</summary>
public sealed partial class LinuxSandbox
{
    /// <summary>
    /// Opens a terminal: <paramref name="file"/> (no file: the user's login
    /// shell) on a pty of its own. The sandbox's environment, working
    /// directory and user apply as to an exec, and so do its limits:
    /// <see cref="ExecutionLimits.Timeout"/> for the session's life and
    /// <see cref="ExecutionLimits.MaxOutputBytes"/> for what it prints (options
    /// may lower them, not raise them). <paramref name="cancellationToken"/>
    /// kills the program.
    /// </summary>
    public async Task<GuestPty> OpenTerminalAsync(string? file = null, IReadOnlyList<string>? args = null, GuestPtyOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Kernel k = await Ready(cancellationToken).ConfigureAwait(false);
        return await k.SpawnPtyAsync(file, args, (GuestPtyOptions)Apply(options ?? new GuestPtyOptions()), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Takes over a detachable terminal (<see cref="GuestPtyOptions.Detachable"/>)
    /// by its <see cref="GuestPty.SessionId"/>; the connection that had it
    /// ends <see cref="TtyEndKind.Lost"/>. Under the sandbox's limits, as
    /// <see cref="OpenTerminalAsync"/>.
    /// </summary>
    public async Task<GuestPty> AttachTerminalAsync(string sessionId, GuestAttachOptions? options = null, CancellationToken cancellationToken = default)
    {
        Kernel k = await Ready(cancellationToken).ConfigureAwait(false);
        options ??= new GuestAttachOptions();
        options = options with { MaxOutputBytes = MinOutput(options.MaxOutputBytes), Timeout = MinTimeout(options.Timeout) };
        return await k.AttachPtyAsync(sessionId, options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts <paramref name="file"/> on pipes: stdin written as it goes,
    /// stdout and stderr streamed apart while it runs. Under the sandbox's
    /// environment and limits, as <see cref="OpenTerminalAsync"/>.
    /// </summary>
    public async Task<GuestSubprocess> SpawnAsync(string file, IReadOnlyList<string>? args = null, GuestSpawnOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        Kernel k = await Ready(cancellationToken).ConfigureAwait(false);
        return await k.SpawnAsync(file, args, Apply(options ?? new GuestSpawnOptions()), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The sandbox's environment, directory, user and limits under <paramref name="o"/> (its record type kept).</summary>
    GuestSpawnOptions Apply(GuestSpawnOptions o)
    {
        Dictionary<string, string> env = new(_execEnv, StringComparer.Ordinal);
        if (o.Environment is not null)
            foreach ((string key, string value) in o.Environment) env[key] = value;
        return o with
        {
            Environment = env,
            WorkingDirectory = o.WorkingDirectory ?? _cwd,
            User = o.User ?? _user,
            MaxOutputBytes = MinOutput(o.MaxOutputBytes),
            Timeout = MinTimeout(o.Timeout),
        };
    }

    long MinOutput(long? asked) => Math.Min(asked ?? long.MaxValue, _limits.MaxOutputBytes);

    TimeSpan MinTimeout(TimeSpan? asked) => asked is TimeSpan t && t < _limits.Timeout ? t : _limits.Timeout;
}
