using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Computerwelt.Emulation.Bash;
using Computerwelt.Emulation.Bash.Builtins;
using Computerwelt.Unkernel;

namespace Computerwelt.Containers.Docker;

/// <summary>
/// <c>docker</c>: the Docker command line over a <see cref="DockerHost"/>. It parses as Docker's
/// does and answers in its words and exit codes (125 for its own errors on <c>run</c>, 1 on the
/// others, the program's own code otherwise), but has no daemon: each container is a machine in
/// this process, its volumes are directories of the shell's own file system, and what it may do
/// is what the host allowed.
/// </summary>
internal sealed class DockerCommand(DockerHost host, string name) : IBuiltin
{
    /// <summary>Docker's exit code for its own failure to run a container.</summary>
    internal const int RunError = 125;

    public string Name { get; } = name;

    public string? LlmHint =>
        $"{Name} run|exec|ps|logs|stop|rm|cp|pull|images|wait: Linux containers (arm64 images the host allows); -v DIR:/path shares this shell's files with the container";

    public string? Help => Usage;

    string Usage => $"""
        Usage:  {Name} COMMAND

        Containers from the images this sandbox allows, each a Linux machine of its own.
        Volumes (-v DIR:PATH) are directories of this shell's file system.

        Commands:
          run       Create and run a new container from an image
          exec      Run a command in a running container
          ps        List containers
          logs      Fetch the output of a container
          stop      Stop one or more running containers
          kill      Kill one or more running containers
          rm        Remove one or more containers
          wait      Block until one or more containers stop, then print their exit codes
          cp        Copy files between a container and this shell's file system
          pull      Download an image from a registry
          images    List images
          version   Show the version information

        Run '{Name} COMMAND --help' for more information on a command.

        """;

    // Docker's commands that this one does not offer, and why.
    static readonly Dictionary<string, string> Unavailable = new(StringComparer.Ordinal)
    {
        ["build"] = "images are built by the host, not by a script",
        ["buildx"] = "images are built by the host, not by a script",
        ["builder"] = "images are built by the host, not by a script",
        ["commit"] = "images are built by the host, not by a script",
        ["push"] = "a script cannot publish images",
        ["login"] = "registry credentials belong to the host",
        ["logout"] = "registry credentials belong to the host",
        ["tag"] = "the image cache belongs to the host",
        ["rmi"] = "the image cache belongs to the host",
        ["load"] = "the image cache belongs to the host",
        ["save"] = "the image cache belongs to the host",
        ["import"] = "the image cache belongs to the host",
        ["export"] = "the image cache belongs to the host",
        ["network"] = "the network is the host's to configure",
        ["volume"] = "volumes are directories of this shell's file system (-v DIR:PATH)",
        ["compose"] = "not offered",
        ["swarm"] = "not offered",
        ["service"] = "not offered",
        ["stack"] = "not offered",
        ["node"] = "not offered",
        ["plugin"] = "not offered",
        ["context"] = "there is no daemon to point at",
        ["system"] = "there is no daemon to inspect",
        ["info"] = "there is no daemon to inspect",
        ["events"] = "there is no daemon to inspect",
        ["start"] = "an exited container keeps its output, not its machine: run a new one",
        ["restart"] = "an exited container keeps its output, not its machine: run a new one",
        ["create"] = "use run",
        ["attach"] = "there is no terminal to attach",
        ["pause"] = "not offered",
        ["unpause"] = "not offered",
        ["update"] = "limits are set when a container is run",
        ["rename"] = "not offered",
        ["inspect"] = "not offered",
        ["top"] = "use exec with ps",
        ["stats"] = "not offered",
        ["port"] = "containers publish no ports",
        ["diff"] = "not offered",
        ["history"] = "not offered",
        ["search"] = "not offered",
    };

    // Options Docker has that are refused here by name, because each would widen what a container reaches.
    static readonly Dictionary<string, string> Refused = new(StringComparer.Ordinal)
    {
        ["privileged"] = "containers are never privileged",
        ["publish"] = "containers publish no ports",
        ["publish-all"] = "containers publish no ports",
        ["mount"] = "use -v DIR:PATH, a directory of this shell's file system",
        ["volumes-from"] = "use -v DIR:PATH",
        ["cap-add"] = "capabilities are fixed",
        ["device"] = "no host devices",
        ["gpus"] = "no host devices",
        ["security-opt"] = "the security profile is fixed",
        ["pid"] = "every container has namespaces of its own",
        ["ipc"] = "every container has namespaces of its own",
        ["uts"] = "every container has namespaces of its own",
        ["userns"] = "every container has namespaces of its own",
        ["cgroup-parent"] = "not offered",
        ["runtime"] = "there is one runtime",
        ["add-host"] = "the network is the host's to configure",
        ["dns"] = "the network is the host's to configure",
        ["host"] = "there is no docker socket",
        ["context"] = "there is no daemon to point at",
        ["tls"] = "there is no docker socket",
        ["tlsverify"] = "there is no docker socket",
    };

    public async ValueTask<ExecResult> ExecuteAsync(BuiltinContext ctx, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> args = ctx.Arguments;
        int i = 0;
        // Global options: only help and version are offered; the ones that point at a daemon are refused.
        while (i < args.Count && args[i].StartsWith('-') && args[i] != "-")
        {
            string a = args[i];
            if (a is "--help" or "-h") return ExecResult.Ok(Usage);
            if (a is "--version" or "-v") return ExecResult.Ok(VersionLine + "\n");
            string flag = a.TrimStart('-').Split('=')[0];
            if (a is "-H" || Refused.ContainsKey(flag)) return Fail($"{a}: {(a is "-H" ? "there is no docker socket" : Refused[flag])}", RunError);
            return Fail($"unknown flag: {a}\nSee '{Name} --help'.", RunError);
        }
        if (i >= args.Count) return ExecResult.Ok(Usage);
        string command = args[i++];
        List<string> rest = [.. args.Skip(i)];

        // The management-command spellings of the offered commands: docker container ls, docker image pull.
        if (command is "container" or "image" && rest.Count > 0)
        {
            string sub = rest[0];
            string? mapped = (command, sub) switch
            {
                ("container", "ls" or "list" or "ps") => "ps",
                ("container", "run" or "exec" or "logs" or "stop" or "kill" or "rm" or "wait" or "cp") => sub,
                ("container", "remove") => "rm",
                ("image", "ls" or "list") => "images",
                ("image", "pull") => "pull",
                _ => null,
            };
            if (mapped is null) return Fail($"'{command} {sub}' is not available in this sandbox", 1);
            command = mapped;
            rest.RemoveAt(0);
        }

        if (command is "help") return ExecResult.Ok(Usage);
        if (command is "version") return ExecResult.Ok($"Client:\n {VersionLine}\n\nServer:\n Engine: containers on unkernel (Linux on WebAssembly), in this process\n");
        if (Unavailable.TryGetValue(command, out string? why)) return Fail($"'{command}' is not available in this sandbox: {why}", 1);

        Func<BuiltinContext, IReadOnlyList<string>, CancellationToken, ValueTask<ExecResult>>? handler = command switch
        {
            "run" => RunAsync,
            "exec" => ExecAsync,
            "ps" => PsAsync,
            "logs" => LogsAsync,
            "stop" => StopAsync,
            "kill" => KillAsync,
            "rm" => RmAsync,
            "wait" => WaitAsync,
            "cp" => CpAsync,
            "pull" => PullAsync,
            "images" => ImagesAsync,
            _ => null,
        };
        if (handler is null) return Fail($"'{command}' is not a docker command.\nSee '{Name} --help'", 1);
        if (!host.Bind(ctx.FileSystem))
            return Fail("this docker host serves another session: give each session a DockerHost of its own", command == "run" ? RunError : 1);
        try
        {
            return await handler(ctx, rest, cancellationToken).ConfigureAwait(false);
        }
        catch (UsageException e)
        {
            return Fail($"{e.Message}\nSee '{Name} {command} --help'.", RunError);
        }
        catch (Exception e) when (e is not ShellException && !(e is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            // What a registry, an image or a guest program made fail (a malformed manifest, an
            // unreachable host, a hostile /etc/passwd) is the command's error, never a host
            // exception leaving the sandbox.
            return Fail($"Error response from daemon: {e.Message}", command == "run" ? RunError : 1);
        }
    }

    const string VersionLine = "Docker command for Computerwelt containers (API subset: run, exec, ps, logs, stop, kill, rm, wait, cp, pull, images)";

    // ---------------------------------------------------------------- run

    static readonly OptionSpec RunOptions = new(
        flags: ["detach", "rm", "interactive", "tty", "help", "init", "read-only"],
        values: ["name", "env", "env-file", "workdir", "user", "volume", "entrypoint", "hostname", "network", "memory", "pull", "platform"],
        shorts: new() { ['d'] = "detach", ['i'] = "interactive", ['t'] = "tty", ['e'] = "env", ['w'] = "workdir", ['u'] = "user", ['v'] = "volume", ['h'] = "hostname", ['m'] = "memory", ['p'] = "publish", ['P'] = "publish-all" });

    async ValueTask<ExecResult> RunAsync(BuiltinContext ctx, IReadOnlyList<string> args, CancellationToken ct)
    {
        Parsed o = RunOptions.Parse(args, interspersed: false);
        if (o.Has("help")) return ExecResult.Ok(RunHelp);
        if (o.Positionals.Count == 0) throw new UsageException("\"docker run\" requires at least 1 argument.");
        if (o.Has("read-only")) return Fail("--read-only is not offered: the image is read-only already, the container's writes go to its own layer", RunError);

        string typed = o.Positionals[0];
        List<string> commandArgs = [.. o.Positionals.Skip(1)];
        bool detach = o.Has("detach");

        ImageReference reference;
        try
        {
            reference = ImageReference.Parse(typed);
        }
        catch (FormatException e)
        {
            return Fail($"invalid reference format: {e.Message}", RunError);
        }
        if (!host.IsAllowed(reference)) return Fail($"image '{typed}' is not allowed in this sandbox", RunError);

        if (o.Last("platform") is { } platform && platform is not ("linux/arm64" or "linux/arm64/v8" or "arm64"))
            return Fail($"--platform {platform}: containers here are linux/arm64", RunError);

        string? containerName = o.Last("name");
        if (containerName is not null && !IsValidName(containerName))
            return Fail($"Invalid container name ({containerName}), only [a-zA-Z0-9][a-zA-Z0-9_.-] are allowed", RunError);

        int memory = host.Options.MemoryMiB;
        if (o.Last("memory") is { } m)
        {
            if (ParseMemory(m) is not int asked) throw new UsageException($"invalid argument \"{m}\" for \"-m, --memory\" flag");
            if (asked > host.Options.MemoryMiB) return Fail($"--memory {m}: this sandbox allows at most {host.Options.MemoryMiB}m per container", RunError);
            if (asked < DockerHost.MinMemoryMiB) return Fail($"Minimum memory limit allowed is {DockerHost.MinMemoryMiB}MB", RunError);
            memory = asked;
        }

        bool network = host.Options.Network is not null;
        if (o.Last("network") is { } net)
        {
            if (net == "none") network = false;
            else if (net is not ("default" or "bridge")) return Fail($"--network {net}: only 'none' and 'default' are offered", RunError);
        }

        PullPolicy policy = host.Options.PullPolicy;
        if (o.Last("pull") is { } pull)
        {
            PullPolicy? asked = pull switch { "always" => PullPolicy.Always, "missing" => PullPolicy.IfNotPresent, "never" => PullPolicy.Never, _ => null };
            if (asked is null) throw new UsageException($"invalid pull option: '{pull}': must be one of \"always\", \"missing\" or \"never\"");
            if (policy == PullPolicy.Never && asked != PullPolicy.Never) return Fail("--pull: this sandbox runs only images it already has", RunError);
            policy = asked.Value;
        }

        // Environment: -e NAME=VALUE, -e NAME (this shell's value, when it has one), --env-file FILE.
        List<KeyValuePair<string, string>> env = [];
        foreach (string file in o.All("env-file"))
        {
            string text;
            try
            {
                text = await ctx.ReadTextAsync(file, ct).ConfigureAwait(false);
            }
            catch (FileSystemException e)
            {
                return Fail($"open {file}: {e.Message}", RunError);
            }
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.TrimEnd('\r').TrimStart();
                if (line.Length == 0 || line[0] == '#') continue;
                if (!AddEnv(ctx, env, line)) return Fail($"invalid env file {file}: variable '{line}' has white spaces", RunError);
            }
        }
        foreach (string e in o.All("env"))
        {
            if (!AddEnv(ctx, env, e)) return Fail($"invalid environment variable: {e}", RunError);
        }

        // Volumes: directories of this shell's file system, never host paths.
        List<(string Path, IFileSystem Fs, bool ReadOnly)> volumes = [];
        if (o.All("volume").Count > MaxVolumes) return Fail($"{o.All("volume").Count} volumes: this sandbox mounts at most {MaxVolumes} in a container", RunError);
        // The anonymous ones are directories of one file system, so that they share its limits.
        Lazy<IFileSystem> anonymous = new(() => new InMemoryFileSystem(host.AnonymousVolumeLimits));
        foreach (string v in o.All("volume"))
        {
            (string Path, IFileSystem Fs, bool ReadOnly)? volume;
            string? error;
            (volume, error) = await VolumeAsync(ctx, v, anonymous, ct).ConfigureAwait(false);
            if (volume is null) return Fail(error!, RunError);
            volumes.Add(volume.Value);
        }

        // The image, before the container: pulling is the host's code, under the host's policy.
        ContainerImage image;
        StreamData pullNote = default;
        try
        {
            if (policy != PullPolicy.Always && host.Store.TryGetOwn(reference) is { } stored) image = stored;
            else
            {
                if (policy == PullPolicy.Never) return Fail($"No such image: {typed}", RunError);
                pullNote = $"Unable to find image '{reference.ToShortString()}' locally\n";
                image = await Bounded(ctx, ct, t => host.Store.PullAsync(typed, policy, null, t)).ConfigureAwait(false);
                pullNote += $"Digest: {image.ManifestDigest}\nStatus: Downloaded newer image for {image.Reference.ToShortString()}\n";
            }
        }
        catch (ImagePullException e)
        {
            return Fail($"Error response from daemon: {e.Message}", RunError, pullNote);
        }

        List<string> command = o.Last("entrypoint") is { } entrypoint
            ? [.. (entrypoint.Length > 0 ? [entrypoint] : Array.Empty<string>()), .. commandArgs]
            : [.. image.Config.Entrypoint, .. (commandArgs.Count > 0 ? commandArgs : image.Config.Cmd)];
        if (command.Count == 0) return Fail("Error response from daemon: no command specified", RunError, pullNote);

        string id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        containerName ??= GenerateName();
        if (host.NameInUse(containerName))
            return Fail($"Error response from daemon: Conflict. The container name \"/{containerName}\" is already in use. You have to remove (or rename) that container to be able to reuse that name.", RunError, pullNote);
        if (!host.TryReserve())
            return Fail($"Error response from daemon: this sandbox runs at most {host.Options.MaxContainers} container(s) at once: stop one first", RunError, pullNote);

        DockerContainer record = new(id, containerName, typed, command, host.Options.MaxLogBytes) { AutoRemove = o.Has("rm") };
        host.Add(record);

        // A foreground container lives within the shell's run; a detached one up to the host's lifetime.
        TimeSpan remaining = ctx.Budget.Limits.Timeout - ctx.Budget.Elapsed;
        ExecutionLimits limits = new()
        {
            Timeout = detach ? host.Options.MaxLifetime : remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1),
            MaxOutputBytes = ctx.Budget.Limits.MaxOutputBytes,
        };

        Container machine;
        try
        {
            // Configured inside the try: a refused setting (or the host's ConfigureContainer throwing)
            // gives the reservation back and fails the run, rather than leaving the shell.
            ContainerBuilder builder = Container.Create(image)
                .WithImageStore(host.Store)
                .WithPullPolicy(PullPolicy.Never)
                .WithHostname(o.Last("hostname") ?? id[..12])
                .WithMemory(memory)
                .WithLimits(limits);
            if (host.Options.Log is { } log) builder.WithLog(log);
            builder.WithEnvironment(env);
            if (o.Last("workdir") is { } workdir) builder.WithWorkingDirectory(workdir);
            if (o.Last("user") is { } user) builder.WithUser(user);
            foreach ((string path, IFileSystem fs, bool ro) in volumes) builder.WithVolume(path, fs, ro);
            if (network && host.Options.Network is { } options) builder.WithNetwork(options);
            if (host.Options.TrustedCertificates is { } pem) builder.WithTrustedCertificates(pem);
            // Last, so that the host's settings win over the script's; but a script that wants no network gets none.
            host.Options.ConfigureContainer?.Invoke(builder);
            if (!network && o.Last("network") == "none") builder.WithoutNetwork();
            machine = await Bounded(ctx, ct, t => builder.StartAsync(t)).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not ShellException and not OperationCanceledException)
        {
            host.Release();
            Finish(record, 125, remove: true);
            return Fail($"Error response from daemon: failed to start container: {e.Message}", RunError, pullNote);
        }
        catch
        {
            host.Release();
            Finish(record, 137, remove: true);
            throw;
        }
        if (!host.Attach(record, machine))
        {
            // Removed (rm -f) while it started.
            try
            {
                await machine.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                host.Release();
            }
            return Fail($"Error response from daemon: container {containerName} was removed while it started", RunError, pullNote);
        }

        ReadOnlyMemory<byte> stdin = o.Has("interactive") ? ctx.Stdin?.Memory ?? default : default;
        if (detach)
        {
            try
            {
                await Bounded(ctx, ct, async t =>
                {
                    await host.StartMainAsync(record, machine, command, stdin, t).ConfigureAwait(false);
                    return 0;
                }).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // Whatever stopped it, the shell's timeout included, no watcher runs yet to give the machine back.
                bool shell = e is ShellException or OperationCanceledException;
                await host.StopAsync(record, shell ? 137 : 127).ConfigureAwait(false);
                if (shell) throw;
                return Fail($"Error response from daemon: failed to start {Join(command)}: {e.Message}", RunError, pullNote);
            }
            return new ExecResult { Stdout = id + "\n", Stderr = pullNote };
        }

        ExecResult result;
        try
        {
            result = await Bounded(ctx, ct, async t => await machine.RunAsync(command, new ContainerExecOptions { Stdin = stdin }, t).ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch
        {
            await host.StopAsync(record, 137).ConfigureAwait(false);
            if (record.AutoRemove) host.Remove(record);
            throw;
        }
        record.Stdout.Append(result.Stdout.Span);
        record.Stderr.Append(result.Stderr.Span);
        await host.StopAsync(record, result.ExitCode).ConfigureAwait(false);
        if (record.AutoRemove) host.Remove(record);
        if (result.ExitCode == 124) ctx.Budget.ThrowIfExpired();
        return result with { Stderr = pullNote + Reword(result) };
    }

    /// <summary>The most <c>-v</c> a container takes: each is a mount, with a server of its own.</summary>
    const int MaxVolumes = 32;

    void Finish(DockerContainer record, int code, bool remove)
    {
        record.State = DockerContainerState.Exited;
        record.ExitCode ??= code;
        if (remove) host.Remove(record);
    }

    string RunHelp => $"""
        Usage:  {Name} run [OPTIONS] IMAGE [COMMAND] [ARG...]

        Create and run a new container from an image

        Options:
          -d, --detach               Run container in background and print container ID
              --entrypoint string    Overwrite the default ENTRYPOINT of the image
          -e, --env list             Set environment variables (NAME=VALUE, or NAME to pass this shell's)
              --env-file list        Read in a file of environment variables
          -h, --hostname string      Container host name
          -i, --interactive          Pass this command's stdin to the container
          -m, --memory bytes         Memory limit (at most {host.Options.MemoryMiB}m)
              --name string          Assign a name to the container
              --network string       'none', or 'default' (what the host allows)
              --platform string      linux/arm64, the only one
              --pull string          Pull image before running ("always", "missing", "never")
              --rm                   Automatically remove the container when it exits
          -t, --tty                  Accepted and ignored: output is collected, not a terminal
          -u, --user string          Username or UID (format: <name|uid>[:<group|gid>])
          -v, --volume list          Bind a directory of this shell's file system: DIR:PATH[:ro]
          -w, --workdir string       Working directory inside the container

        """;

    static bool AddEnv(BuiltinContext ctx, List<KeyValuePair<string, string>> env, string entry)
    {
        int eq = entry.IndexOf('=');
        string key = eq < 0 ? entry : entry[..eq];
        if (key.Length == 0 || key.Any(char.IsWhiteSpace)) return false;
        if (eq >= 0) env.Add(new(key, entry[(eq + 1)..]));
        else if (ctx.Environment.TryGetValue(key, out string? value)) env.Add(new(key, value));
        return true;
    }

    async ValueTask<((string Path, IFileSystem Fs, bool ReadOnly)?, string?)> VolumeAsync(BuiltinContext ctx, string spec, Lazy<IFileSystem> anonymous, CancellationToken ct)
    {
        string[] parts = spec.Split(':');
        if (parts.Length == 1)
        {
            // An anonymous volume: an empty directory the container owns.
            if (!parts[0].StartsWith('/')) return (null, $"invalid volume specification: '{spec}'");
            VPath own = VPath.Root.Join("volume-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)));
            await anonymous.Value.CreateDirectoryAsync(own, recursive: true, ct).ConfigureAwait(false);
            await anonymous.Value.ChangeModeAsync(own, 0b111_101_101, ct).ConfigureAwait(false);
            return ((parts[0], new SubtreeFileSystem(anonymous.Value, own), false), null);
        }
        if (parts.Length > 3 || parts[0].Length == 0 || !parts[1].StartsWith('/')) return (null, $"invalid volume specification: '{spec}'");
        bool readOnly = false;
        if (parts.Length == 3)
        {
            foreach (string mode in parts[2].Split(','))
            {
                if (mode == "ro") readOnly = true;
                else if (mode is not ("rw" or "z" or "Z" or "rprivate" or "private")) return (null, $"invalid mode: {mode}");
            }
        }
        string source = parts[0];
        if (!source.StartsWith('/') && !source.StartsWith('.') && !source.StartsWith('~'))
            return (null, $"'{source}': named volumes are not offered: bind a directory of this shell's file system (-v DIR:PATH)");
        if (source.StartsWith('~'))
            source = (ctx.Environment.TryGetValue("HOME", out string? home) ? home : "/") + source[1..];
        VPath path = ctx.ResolvePath(source);
        try
        {
            if (!await ctx.FileSystem.ExistsAsync(path, ct).ConfigureAwait(false))
                await ctx.FileSystem.CreateDirectoryAsync(path, recursive: true, ct).ConfigureAwait(false);
            else if (!(await ctx.FileSystem.StatAsync(path, ct).ConfigureAwait(false)).IsDirectory)
                return (null, $"{source}: only directories can be bound; copy a file in with '{Name} cp'");
        }
        catch (FileSystemException e)
        {
            return (null, $"{source}: {e.Message}");
        }
        IFileSystem view = new SubtreeFileSystem(ctx.FileSystem, path);
        if (readOnly) view = new ReadOnlyFileSystem(view);
        return ((parts[1], view, readOnly), null);
    }

    // ---------------------------------------------------------------- exec

    static readonly OptionSpec ExecOptions = new(
        flags: ["detach", "interactive", "tty", "help", "privileged"],
        values: ["env", "env-file", "workdir", "user"],
        shorts: new() { ['d'] = "detach", ['i'] = "interactive", ['t'] = "tty", ['e'] = "env", ['w'] = "workdir", ['u'] = "user" });

    async ValueTask<ExecResult> ExecAsync(BuiltinContext ctx, IReadOnlyList<string> args, CancellationToken ct)
    {
        Parsed o = ExecOptions.Parse(args, interspersed: false);
        if (o.Has("help"))
            return ExecResult.Ok($"Usage:  {Name} exec [OPTIONS] CONTAINER COMMAND [ARG...]\n\nRun a command in a running container\n\nOptions:\n  -d, --detach         Detached mode: run command in the background\n  -e, --env list       Set environment variables\n      --env-file list  Read in a file of environment variables\n  -i, --interactive    Pass this command's stdin to the command\n  -t, --tty            Accepted and ignored\n  -u, --user string    Username or UID\n  -w, --workdir string Working directory inside the container\n");
        if (o.Has("privileged")) return Fail("--privileged: containers are never privileged", 1);
        if (o.Positionals.Count < 2) throw new UsageException("\"docker exec\" requires at least 2 arguments.");
        DockerContainer? c = host.Find(o.Positionals[0]);
        if (c is null) return NoSuchContainer(o.Positionals[0]);
        if (c.Machine is not { } machine || c.State != DockerContainerState.Running)
            return Fail($"Error response from daemon: container {c.Id} is not running", 1);

        List<KeyValuePair<string, string>> env = [];
        foreach (string file in o.All("env-file"))
        {
            string text;
            try
            {
                text = await ctx.ReadTextAsync(file, ct).ConfigureAwait(false);
            }
            catch (FileSystemException e)
            {
                return Fail($"open {file}: {e.Message}", 1);
            }
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.TrimEnd('\r').TrimStart();
                if (line.Length > 0 && line[0] != '#' && !AddEnv(ctx, env, line)) return Fail($"invalid env file {file}: '{line}'", 1);
            }
        }
        foreach (string e in o.All("env"))
        {
            if (!AddEnv(ctx, env, e)) return Fail($"invalid environment variable: {e}", 1);
        }
        ContainerExecOptions options = new()
        {
            Environment = env.Count > 0 ? env.GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.Ordinal) : null,
            WorkingDirectory = o.Last("workdir"),
            User = o.Last("user"),
            Stdin = o.Has("interactive") ? ctx.Stdin?.Memory ?? default : default,
        };
        List<string> command = [.. o.Positionals.Skip(1)];
        try
        {
            if (o.Has("detach"))
            {
                GuestSubprocess p = await Bounded(ctx, ct, t => machine.SpawnAsync(command, options, t)).ConfigureAwait(false);
                p.CloseStandardInput();
                p.DiscardStandardOutput();
                p.DiscardStandardError();
                return ExecResult.Success;
            }
            ExecResult r = await Bounded(ctx, ct, async t => await machine.RunAsync(command, options, t).ConfigureAwait(false)).ConfigureAwait(false);
            if (r.ExitCode == 124) ctx.Budget.ThrowIfExpired();
            return r with { Stderr = Reword(r) };
        }
        catch (Exception e) when (e is GuestProcessException or IOException or ObjectDisposedException && c.State == DockerContainerState.Exited)
        {
            return Fail($"Error response from daemon: container {c.Id} is not running", 1);
        }
        catch (GuestProcessException e)
        {
            return Fail($"Error response from daemon: {e.Message}", 1);
        }
    }

    // ---------------------------------------------------------------- ps, logs

    static readonly OptionSpec PsOptions = new(
        flags: ["all", "quiet", "no-trunc", "latest", "help"],
        values: [],
        shorts: new() { ['a'] = "all", ['q'] = "quiet", ['l'] = "latest" });

    ValueTask<ExecResult> PsAsync(BuiltinContext ctx, IReadOnlyList<string> args, CancellationToken ct)
    {
        Parsed o = PsOptions.Parse(args, interspersed: true);
        if (o.Has("help")) return Ok($"Usage:  {Name} ps [OPTIONS]\n\nList containers\n\nOptions:\n  -a, --all        Show all containers (default shows just running)\n  -l, --latest     Show the latest created container\n      --no-trunc   Don't truncate output\n  -q, --quiet      Only display container IDs\n");
        if (o.Positionals.Count > 0) throw new UsageException($"\"docker ps\" accepts no arguments.");
        bool noTrunc = o.Has("no-trunc");
        IEnumerable<DockerContainer> list = host.Snapshot().Reverse();
        if (o.Has("latest")) list = list.Take(1);
        else if (!o.Has("all")) list = list.Where(c => c.State != DockerContainerState.Exited);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        StringBuilder sb = new();
        if (o.Has("quiet"))
        {
            foreach (DockerContainer c in list) sb.Append(noTrunc ? c.Id : c.Id[..12]).Append('\n');
            return Ok(sb.ToString());
        }
        List<string[]> rows = [["CONTAINER ID", "IMAGE", "COMMAND", "CREATED", "STATUS", "PORTS", "NAMES"]];
        foreach (DockerContainer c in list)
        {
            string cmd = Join(c.Command);
            if (!noTrunc && cmd.Length > 20) cmd = cmd[..19] + "…";
            string status = c.State switch
            {
                DockerContainerState.Created => "Created",
                DockerContainerState.Running => "Up " + Human(now - (c.Started ?? c.Created)),
                _ => $"Exited ({c.ExitCode}) {Human(now - (c.Finished ?? now))} ago",
            };
            rows.Add([noTrunc ? c.Id : c.Id[..12], c.Image, $"\"{cmd}\"", Human(now - c.Created) + " ago", status, "", c.Name]);
        }
        return Ok(Table(rows));
    }

    static readonly OptionSpec LogsOptions = new(flags: ["help", "follow"], values: ["tail"], shorts: new() { ['f'] = "follow", ['n'] = "tail" });

    ValueTask<ExecResult> LogsAsync(BuiltinContext ctx, IReadOnlyList<string> args, CancellationToken ct)
    {
        Parsed o = LogsOptions.Parse(args, interspersed: true);
        if (o.Has("help")) return Ok($"Usage:  {Name} logs [OPTIONS] CONTAINER\n\nFetch the output of a container\n\nOptions:\n  -n, --tail string   Number of lines to show from the end of the logs (default \"all\")\n");
        if (o.Has("follow")) return ValueTask.FromResult(Fail("--follow is not offered: a command here returns its output when it ends; use 'wait' and then 'logs'", 1));
        if (o.Positionals.Count != 1) throw new UsageException("\"docker logs\" requires exactly 1 argument.");
        DockerContainer? c = host.Find(o.Positionals[0]);
        if (c is null) return ValueTask.FromResult(NoSuchContainer(o.Positionals[0]));
        byte[] stdout = c.Stdout.ToArray(), stderr = c.Stderr.ToArray();
        if (o.Last("tail") is { } tail and not "all")
        {
            if (!int.TryParse(tail, NumberStyles.None, CultureInfo.InvariantCulture, out int n)) throw new UsageException($"invalid argument \"{tail}\" for \"-n, --tail\" flag");
            stdout = Tail(stdout, n);
            stderr = Tail(stderr, n);
        }
        StreamData err = stderr;
        if (c.Stdout.Truncated || c.Stderr.Truncated)
            err += $"{Name}: the logs of {c.Name} were cut at {host.Options.MaxLogBytes} bytes per stream\n";
        return ValueTask.FromResult(new ExecResult { Stdout = stdout, Stderr = err });
    }

    static byte[] Tail(byte[] data, int lines)
    {
        if (lines == 0) return [];
        int end = data.Length;
        if (end > 0 && data[end - 1] == '\n') end--;
        int start = end;
        for (int seen = 0; start > 0; start--)
        {
            if (data[start - 1] == '\n' && ++seen == lines) break;
        }
        return data[start..];
    }

    // ---------------------------------------------------------------- stop, kill, rm, wait

    static readonly OptionSpec StopOptions = new(flags: ["help"], values: ["time", "signal"], shorts: new() { ['t'] = "time", ['s'] = "signal" });

    async ValueTask<ExecResult> StopAsync(BuiltinContext ctx, IReadOnlyList<string> args, CancellationToken ct)
    {
        Parsed o = StopOptions.Parse(args, interspersed: true);
        if (o.Has("help")) return ExecResult.Ok($"Usage:  {Name} stop [OPTIONS] CONTAINER [CONTAINER...]\n\nStop one or more running containers\n\nOptions:\n  -t, --time int   Seconds to wait before killing the container (default 10)\n");
        if (o.Positionals.Count == 0) throw new UsageException("\"docker stop\" requires at least 1 argument.");
        int seconds = 10;
        if (o.Last("time") is { } t && !int.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out seconds))
            throw new UsageException($"invalid argument \"{t}\" for \"-t, --time\" flag");
        string signal = o.Last("signal") ?? "SIGTERM";
        StringBuilder stdout = new(), stderr = new();
        foreach (string target in o.Positionals)
        {
            DockerContainer? c = host.Find(target);
            if (c is null)
            {
                stderr.Append($"Error response from daemon: No such container: {target}\n");
                continue;
            }
            if (c.State == DockerContainerState.Running)
            {
                if (c.Machine is { } machine && c.Main is { } watcher && seconds > 0 && await SignalAsync(ctx, ct, c, machine, signal).ConfigureAwait(false))
                {
                    await Bounded(ctx, ct, async token =>
                    {
                        await Task.WhenAny(watcher, Task.Delay(TimeSpan.FromSeconds(seconds), token)).ConfigureAwait(false);
                        return 0;
                    }).ConfigureAwait(false);
                }
                await host.StopAsync(c, 137).ConfigureAwait(false);
            }
            stdout.Append(target).Append('\n');
        }
        return new ExecResult { Stdout = stdout.ToString(), Stderr = stderr.ToString(), ExitCode = stderr.Length > 0 ? 1 : 0 };
    }

    static readonly OptionSpec KillOptions = new(flags: ["help"], values: ["signal"], shorts: new() { ['s'] = "signal" });

    async ValueTask<ExecResult> KillAsync(BuiltinContext ctx, IReadOnlyList<string> args, CancellationToken ct)
    {
        Parsed o = KillOptions.Parse(args, interspersed: true);
        if (o.Has("help")) return ExecResult.Ok($"Usage:  {Name} kill [OPTIONS] CONTAINER [CONTAINER...]\n\nKill one or more running containers\n");
        if (o.Positionals.Count == 0) throw new UsageException("\"docker kill\" requires at least 1 argument.");
        string? signal = o.Last("signal");
        StringBuilder stdout = new(), stderr = new();
        foreach (string target in o.Positionals)
        {
            DockerContainer? c = host.Find(target);
            if (c is null)
            {
                stderr.Append($"Error response from daemon: No such container: {target}\n");
                continue;
            }
            if (c.State != DockerContainerState.Running)
            {
                stderr.Append($"Error response from daemon: Cannot kill container: {target}: container {c.Id} is not running\n");
                continue;
            }
            if (signal is not null and not ("KILL" or "SIGKILL" or "9") && c.Machine is { } machine)
            {
                if (!await SignalAsync(ctx, ct, c, machine, signal).ConfigureAwait(false))
                {
                    stderr.Append($"Error response from daemon: Cannot kill container: {target}: signal {signal} not sent (not a signal, or no process left)\n");
                    continue;
                }
            }
            else await host.StopAsync(c, 137).ConfigureAwait(false);
            stdout.Append(target).Append('\n');
        }
        return new ExecResult { Stdout = stdout.ToString(), Stderr = stderr.ToString(), ExitCode = stderr.Length > 0 ? 1 : 0 };
    }

    /// <summary>Signals every process in the container; false when the signal is not one, or the container ended meanwhile.</summary>
    async Task<bool> SignalAsync(BuiltinContext ctx, CancellationToken ct, DockerContainer c, Container machine, string signal)
    {
        try
        {
            return await Bounded(ctx, ct, async t => await machine.SignalAllAsync(signal, t).ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch (Exception e) when (e is ArgumentException or GuestProcessException or IOException or ObjectDisposedException)
        {
            return false;
        }
    }

    static readonly OptionSpec RmOptions = new(flags: ["help", "force", "volumes"], values: [], shorts: new() { ['f'] = "force", ['v'] = "volumes" });

    async ValueTask<ExecResult> RmAsync(BuiltinContext ctx, IReadOnlyList<string> args, CancellationToken ct)
    {
        Parsed o = RmOptions.Parse(args, interspersed: true);
        if (o.Has("help")) return ExecResult.Ok($"Usage:  {Name} rm [OPTIONS] CONTAINER [CONTAINER...]\n\nRemove one or more containers\n\nOptions:\n  -f, --force   Force the removal of a running container\n");
        if (o.Positionals.Count == 0) throw new UsageException("\"docker rm\" requires at least 1 argument.");
        StringBuilder stdout = new(), stderr = new();
        foreach (string target in o.Positionals)
        {
            DockerContainer? c = host.Find(target);
            if (c is null)
            {
                stderr.Append($"Error response from daemon: No such container: {target}\n");
                continue;
            }
            if (c.State != DockerContainerState.Exited)
            {
                if (!o.Has("force"))
                {
                    stderr.Append($"Error response from daemon: cannot remove container \"/{c.Name}\": container is running: stop the container before removing or force remove\n");
                    continue;
                }
                await host.StopAsync(c, 137).ConfigureAwait(false);
            }
            host.Remove(c);
            stdout.Append(target).Append('\n');
        }
        return new ExecResult { Stdout = stdout.ToString(), Stderr = stderr.ToString(), ExitCode = stderr.Length > 0 ? 1 : 0 };
    }

    static readonly OptionSpec WaitOptions = new(flags: ["help"], values: [], shorts: []);

    async ValueTask<ExecResult> WaitAsync(BuiltinContext ctx, IReadOnlyList<string> args, CancellationToken ct)
    {
        Parsed o = WaitOptions.Parse(args, interspersed: true);
        if (o.Has("help")) return ExecResult.Ok($"Usage:  {Name} wait CONTAINER [CONTAINER...]\n\nBlock until one or more containers stop, then print their exit codes\n");
        if (o.Positionals.Count == 0) throw new UsageException("\"docker wait\" requires at least 1 argument.");
        StringBuilder stdout = new(), stderr = new();
        foreach (string target in o.Positionals)
        {
            DockerContainer? c = host.Find(target);
            if (c is null)
            {
                stderr.Append($"Error response from daemon: No such container: {target}\n");
                continue;
            }
            if (c.State != DockerContainerState.Exited && c.Main is { } watcher)
                await Bounded(ctx, ct, async token =>
                {
                    await watcher.WaitAsync(token).ConfigureAwait(false);
                    return 0;
                }).ConfigureAwait(false);
            stdout.Append(c.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "-1").Append('\n');
        }
        return new ExecResult { Stdout = stdout.ToString(), Stderr = stderr.ToString(), ExitCode = stderr.Length > 0 ? 1 : 0 };
    }

    // ---------------------------------------------------------------- cp

    static readonly OptionSpec CpOptions = new(flags: ["help", "archive", "follow-link", "quiet"], values: [], shorts: new() { ['a'] = "archive", ['L'] = "follow-link", ['q'] = "quiet" });

    async ValueTask<ExecResult> CpAsync(BuiltinContext ctx, IReadOnlyList<string> args, CancellationToken ct)
    {
        Parsed o = CpOptions.Parse(args, interspersed: true);
        if (o.Has("help"))
            return ExecResult.Ok($"Usage:  {Name} cp CONTAINER:SRC_PATH DEST_PATH\n        {Name} cp SRC_PATH CONTAINER:DEST_PATH\n\nCopy files between a container and this shell's file system\n");
        if (o.Positionals.Count != 2) throw new UsageException("\"docker cp\" requires exactly 2 arguments.");
        (string? fromContainer, string fromPath) = SplitContainerPath(o.Positionals[0]);
        (string? toContainer, string toPath) = SplitContainerPath(o.Positionals[1]);
        if ((fromContainer is null) == (toContainer is null))
            return Fail(fromContainer is null ? "must specify at least one container source" : "copying between containers is not supported", 1);
        if (fromPath == "-" || toPath == "-") return Fail("'-' (a tar stream) is not offered: copy files or directories", 1);
        string target = fromContainer ?? toContainer!;
        DockerContainer? c = host.Find(target);
        if (c is null) return NoSuchContainer(target);
        if (c.Machine is not { } machine || c.State != DockerContainerState.Running)
            return Fail($"Error response from daemon: container {c.Id} is not running: an exited container keeps its output, not its files", 1);
        try
        {
            if (fromContainer is not null)
                await Bounded(ctx, ct, async t =>
                {
                    await machine.CopyFromAsync(fromPath, ctx.FileSystem, ctx.ResolvePath(toPath), t).ConfigureAwait(false);
                    return 0;
                }).ConfigureAwait(false);
            else
                await Bounded(ctx, ct, async t =>
                {
                    await machine.CopyToAsync(ctx.FileSystem, ctx.ResolvePath(fromPath), toPath, t).ConfigureAwait(false);
                    return 0;
                }).ConfigureAwait(false);
        }
        catch (FileSystemException e)
        {
            return Fail($"{(fromContainer is null ? fromPath : toPath)}: {e.Message}", 1);
        }
        catch (Exception e) when (e is IOException or GuestProcessException)
        {
            return Fail($"Error response from daemon: {e.Message}", 1);
        }
        return ExecResult.Success;
    }

    static (string? Container, string Path) SplitContainerPath(string arg)
    {
        // Docker's rule: a colon before any slash names a container; a path starting with / or . is local.
        if (arg.StartsWith('/') || arg.StartsWith('.')) return (null, arg);
        int colon = arg.IndexOf(':');
        if (colon <= 0) return (null, arg);
        int slash = arg.IndexOf('/');
        if (slash >= 0 && slash < colon) return (null, arg);
        return (arg[..colon], arg[(colon + 1)..]);
    }

    // ---------------------------------------------------------------- pull, images

    static readonly OptionSpec PullOptions = new(flags: ["help", "quiet", "all-tags"], values: ["platform"], shorts: new() { ['q'] = "quiet", ['a'] = "all-tags" });

    async ValueTask<ExecResult> PullAsync(BuiltinContext ctx, IReadOnlyList<string> args, CancellationToken ct)
    {
        Parsed o = PullOptions.Parse(args, interspersed: true);
        if (o.Has("help")) return ExecResult.Ok($"Usage:  {Name} pull [OPTIONS] NAME[:TAG|@DIGEST]\n\nDownload an image from a registry\n");
        if (o.Has("all-tags")) return Fail("--all-tags is not offered", 1);
        if (o.Positionals.Count != 1) throw new UsageException("\"docker pull\" requires exactly 1 argument.");
        if (o.Last("platform") is { } platform && platform is not ("linux/arm64" or "linux/arm64/v8" or "arm64"))
            return Fail($"--platform {platform}: containers here are linux/arm64", 1);
        string typed = o.Positionals[0];
        ImageReference reference;
        try
        {
            reference = ImageReference.Parse(typed);
        }
        catch (FormatException e)
        {
            return Fail($"invalid reference format: {e.Message}", 1);
        }
        if (!host.IsAllowed(reference)) return Fail($"image '{typed}' is not allowed in this sandbox", 1);
        ContainerImage image;
        try
        {
            image = await Bounded(ctx, ct, t => host.Store.PullAsync(typed, host.Options.PullPolicy == PullPolicy.Never ? PullPolicy.Never : PullPolicy.Always, null, t)).ConfigureAwait(false);
        }
        catch (ImagePullException e)
        {
            return Fail($"Error response from daemon: {e.Message}", 1);
        }
        if (o.Has("quiet")) return ExecResult.Ok(image.Reference + "\n");
        return ExecResult.Ok($"{reference.ManifestReference}: Pulling from {reference.Repository}\nDigest: {image.ManifestDigest}\nStatus: Image is up to date for {image.Reference.ToShortString()}\n{image.Reference}\n");
    }

    static readonly OptionSpec ImagesOptions = new(flags: ["help", "quiet", "no-trunc", "all"], values: [], shorts: new() { ['q'] = "quiet", ['a'] = "all" });

    ValueTask<ExecResult> ImagesAsync(BuiltinContext ctx, IReadOnlyList<string> args, CancellationToken ct)
    {
        Parsed o = ImagesOptions.Parse(args, interspersed: true);
        if (o.Has("help")) return Ok($"Usage:  {Name} images [OPTIONS] [REPOSITORY[:TAG]]\n\nList the images this sandbox may run\n");
        // Only the images the host allows: the cache may be shared, and what others pulled (with
        // credentials of their own above all) is not this session's to see.
        IEnumerable<ContainerImage> images = host.Store.List(credentialed: false).Where(i => host.IsAllowed(i.Reference));
        if (o.Positionals.Count > 0)
        {
            string filter = o.Positionals[0];
            images = images.Where(i => i.Reference.ToShortString().StartsWith(filter, StringComparison.Ordinal) || i.Reference.ToString().StartsWith(filter, StringComparison.Ordinal));
        }
        StringBuilder sb = new();
        if (o.Has("quiet"))
        {
            foreach (ContainerImage i in images) sb.Append(o.Has("no-trunc") ? i.ConfigDigest : i.Id).Append('\n');
            return Ok(sb.ToString());
        }
        List<string[]> rows = [["REPOSITORY", "TAG", "IMAGE ID", "SIZE"]];
        foreach (ContainerImage i in images)
        {
            string shortName = i.Reference.ToShortString();
            int at = shortName.IndexOf('@');
            string repoAndTag = at >= 0 ? shortName[..at] : shortName;
            int colon = repoAndTag.LastIndexOf(':');
            string repository = colon > repoAndTag.LastIndexOf('/') && colon >= 0 ? repoAndTag[..colon] : repoAndTag;
            rows.Add([repository, i.Reference.Tag ?? "<none>", o.Has("no-trunc") ? i.ConfigDigest : i.Id, Size(i.Size)]);
        }
        return Ok(Table(rows));
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// Runs <paramref name="work"/> within what is left of the shell's run: when that runs out the
    /// shell's own timeout is raised, as every other command reaching it does.
    /// </summary>
    async Task<T> Bounded<T>(BuiltinContext ctx, CancellationToken ct, Func<CancellationToken, Task<T>> work)
    {
        ctx.Budget.ThrowIfExpired();
        TimeSpan remaining = ctx.Budget.Limits.Timeout - ctx.Budget.Elapsed + TimeSpan.FromMilliseconds(20);
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct, host.Closing);
        cts.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        try
        {
            return await work(cts.Token).ConfigureAwait(false);
        }
        catch (Exception) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            ctx.Budget.ThrowIfExpired();
            if (host.Closing.IsCancellationRequested) throw new ShellException(ShellErrorKind.Cancelled, $"{Name}: the docker host was disposed");
            throw;
        }
    }

    static string Reword(ExecResult r)
    {
        // The Linux sandbox reports a program it cannot start as "linux: exec ...": say it as Docker does.
        string err = r.Stderr.ToString();
        return r.ExitCode is ExitCodes.NotFound or ExitCodes.NotExecutable && err.StartsWith("linux: ", StringComparison.Ordinal)
            ? "docker: Error response from daemon: " + err["linux: ".Length..]
            : err;
    }

    ExecResult NoSuchContainer(string target) => Fail($"Error response from daemon: No such container: {target}", 1);

    ExecResult Fail(string message, int code, StreamData before = default) =>
        new() { Stderr = before + (StreamData)$"{Name}: {message}\n", ExitCode = code };

    static ValueTask<ExecResult> Ok(string text) => ValueTask.FromResult(ExecResult.Ok(text));

    static string Join(IEnumerable<string> words) => string.Join(' ', words);

    internal static bool IsValidName(string s) =>
        s.Length > 0 && char.IsAsciiLetterOrDigit(s[0]) && s.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or '-');

    /// <summary>A memory size as Docker reads one (b, k, m, g; no suffix is bytes), in MiB; null when it is not one.</summary>
    internal static int? ParseMemory(string text)
    {
        string s = text.Trim().ToLowerInvariant();
        if (s.EndsWith('b') && s.Length > 1 && !char.IsAsciiDigit(s[^2])) s = s[..^1];
        long unit = 1;
        if (s.Length > 0 && s[^1] is 'b' or 'k' or 'm' or 'g')
        {
            unit = s[^1] switch { 'k' => 1L << 10, 'm' => 1L << 20, 'g' => 1L << 30, _ => 1 };
            s = s[..^1];
        }
        if (!decimal.TryParse(s, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal value) || value <= 0) return null;
        decimal mib = value * unit / (1 << 20);
        return mib > int.MaxValue ? int.MaxValue : (int)Math.Ceiling(mib);
    }

    static string Human(TimeSpan t)
    {
        double s = Math.Max(0, t.TotalSeconds);
        return s switch
        {
            < 1 => "Less than a second",
            < 2 => "1 second",
            < 60 => $"{(int)s} seconds",
            < 120 => "About a minute",
            < 3600 => $"{(int)(s / 60)} minutes",
            < 7200 => "About an hour",
            < 172800 => $"{(int)(s / 3600)} hours",
            _ => $"{(int)(s / 86400)} days",
        };
    }

    static string Size(long bytes) => bytes switch
    {
        < 1000 => $"{bytes}B",
        < 1_000_000 => (bytes / 1e3).ToString("0.##", CultureInfo.InvariantCulture) + "kB",
        < 1_000_000_000 => (bytes / 1e6).ToString("0.##", CultureInfo.InvariantCulture) + "MB",
        _ => (bytes / 1e9).ToString("0.##", CultureInfo.InvariantCulture) + "GB",
    };

    static string Table(List<string[]> rows)
    {
        int[] widths = new int[rows[0].Length];
        foreach (string[] row in rows)
            for (int c = 0; c < row.Length; c++) widths[c] = Math.Max(widths[c], row[c].Length);
        StringBuilder sb = new();
        foreach (string[] row in rows)
        {
            for (int c = 0; c < row.Length; c++)
            {
                if (c == row.Length - 1) sb.Append(row[c]);
                else sb.Append(row[c].PadRight(widths[c] + 3));
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    static readonly string[] Adjectives = ["brave", "calm", "eager", "fervent", "gentle", "happy", "jolly", "keen", "lucid", "merry", "nifty", "quiet", "sharp", "tender", "vivid", "witty", "zen", "bold", "clever", "dreamy"];
    static readonly string[] Nouns = ["turing", "lovelace", "hopper", "dijkstra", "knuth", "ritchie", "thompson", "liskov", "hamilton", "noether", "curie", "euler", "gauss", "shannon", "babbage", "kay", "lamport", "torvalds", "wirth", "backus"];

    string GenerateName()
    {
        for (int attempt = 0; ; attempt++)
        {
            string n = $"{Adjectives[RandomNumberGenerator.GetInt32(Adjectives.Length)]}_{Nouns[RandomNumberGenerator.GetInt32(Nouns.Length)]}";
            if (attempt > 8) n += RandomNumberGenerator.GetInt32(10);
            if (!host.NameInUse(n)) return n;
        }
    }

    // ---------------------------------------------------------------- option parsing

    /// <summary>A usage error: Docker's flag errors, exit code 125.</summary>
    sealed class UsageException(string message) : Exception(message);

    /// <summary>The options a subcommand takes: Docker's spellings (--name value, --name=value, -abc, -eK=V, -e K=V).</summary>
    internal sealed class OptionSpec(string[] flags, string[] values, Dictionary<char, string> shorts)
    {
        public Parsed Parse(IReadOnlyList<string> args, bool interspersed)
        {
            Parsed p = new();
            for (int i = 0; i < args.Count; i++)
            {
                string a = args[i];
                if (a == "--")
                {
                    p.Positionals.AddRange(args.Skip(i + 1));
                    break;
                }
                if (a.Length < 2 || a[0] != '-')
                {
                    p.Positionals.Add(a);
                    if (!interspersed)
                    {
                        p.Positionals.AddRange(args.Skip(i + 1));
                        break;
                    }
                    continue;
                }
                if (a.StartsWith("--", StringComparison.Ordinal))
                {
                    string body = a[2..];
                    int eq = body.IndexOf('=');
                    string key = eq < 0 ? body : body[..eq];
                    if (Refused.TryGetValue(key, out string? why) && !flags.Contains(key) && !values.Contains(key))
                        throw new UsageException($"--{key} is refused in this sandbox: {why}");
                    if (flags.Contains(key))
                    {
                        if (eq >= 0 && body[(eq + 1)..] is "false" or "0") p.Flags.Remove(key);
                        else p.Flags.Add(key);
                    }
                    else if (values.Contains(key))
                    {
                        if (eq >= 0) p.Add(key, body[(eq + 1)..]);
                        else if (i + 1 < args.Count) p.Add(key, args[++i]);
                        else throw new UsageException($"flag needs an argument: --{key}");
                    }
                    else throw new UsageException($"unknown flag: --{key}");
                    continue;
                }
                // A cluster of short options; the first that takes a value takes the rest of the word, or the next one.
                for (int j = 1; j < a.Length; j++)
                {
                    char ch = a[j];
                    if (!shorts.TryGetValue(ch, out string? key)) throw new UsageException($"unknown shorthand flag: '{ch}' in {a}");
                    if (Refused.TryGetValue(key, out string? why) && !flags.Contains(key) && !values.Contains(key))
                        throw new UsageException($"-{ch} (--{key}) is refused in this sandbox: {why}");
                    if (flags.Contains(key))
                    {
                        p.Flags.Add(key);
                        continue;
                    }
                    string value;
                    if (j + 1 < a.Length) value = a[(j + 1)..].StartsWith('=') ? a[(j + 2)..] : a[(j + 1)..];
                    else if (i + 1 < args.Count) value = args[++i];
                    else throw new UsageException($"flag needs an argument: '{ch}' in -{ch}");
                    p.Add(key, value);
                    break;
                }
            }
            return p;
        }
    }

    internal sealed class Parsed
    {
        readonly Dictionary<string, List<string>> _values = new(StringComparer.Ordinal);
        public HashSet<string> Flags { get; } = new(StringComparer.Ordinal);
        public List<string> Positionals { get; } = [];
        public void Add(string key, string value)
        {
            if (!_values.TryGetValue(key, out List<string>? list)) _values[key] = list = [];
            list.Add(value);
        }
        public bool Has(string flag) => Flags.Contains(flag);
        public string? Last(string key) => _values.TryGetValue(key, out List<string>? list) ? list[^1] : null;
        public IReadOnlyList<string> All(string key) => _values.TryGetValue(key, out List<string>? list) ? list : [];
    }
}
