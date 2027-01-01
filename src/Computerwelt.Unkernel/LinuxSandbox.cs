using Computerwelt.Emulation.Bash;
using Computerwelt.Emulation.Bash.Builtins;
using System.Text.Json.Nodes;
using Computerwelt.Unkernel.Network;

namespace Computerwelt.Unkernel;

/// <summary>
/// A Linux machine in the sandbox: a real kernel (unkernel) with aarch64 user
/// space, run in this process on the managed WebAssembly engine. The shape is
/// <see cref="Bash"/>'s: built once by a <see cref="LinuxSandboxBuilder"/>,
/// then <see cref="ExecAsync(string, CancellationToken)"/> takes a script and
/// returns an <see cref="ExecResult"/> under the same <see cref="ExecutionLimits"/>.
/// </summary>
/// <remarks>
/// <para>
/// What the guest can reach is what the kernel imports: its own memory, the
/// disks it was given, the console and vsock to this host. There is no network
/// device unless the host adds one (<see cref="LinuxSandboxBuilder.WithNetwork(NetworkOptions)"/>),
/// and then it reaches only the hosts it allows. There is no process. Files cross through
/// <see cref="ImportAsync"/> and <see cref="ExportAsync"/> (copies), or are shared by
/// <see cref="MountAsync"/> (9p over vsock): either way over a Computerwelt <see cref="IFileSystem"/>,
/// so a host folder reaches the guest only as a <see cref="RealFileSystem"/> the host built.
/// </para>
/// <para>
/// Two sandboxes share nothing mutable: each has its own kernel, memory and
/// disks. Compiled code is shared between kernels of one module (it holds no
/// state of either).
/// </para>
/// </remarks>
public sealed partial class LinuxSandbox : IAsyncDisposable, IDisposable
{
    readonly KernelOptions _kernelOptions;
    readonly ExecutionLimits _limits;
    readonly IReadOnlyDictionary<string, string> _env;
    readonly string? _cwd;
    readonly string? _user;
    readonly IReadOnlyList<(IFileSystem Fs, VPath From, string To)> _imports;
    readonly SemaphoreSlim _startLock = new(1, 1);
    Kernel? _kernel;
    Task? _started;
    // Set inside BootAsync: the imports it runs must not wait for the boot they are part of.
    readonly AsyncLocal<bool> _booting = new();
    // What programs get: the trust and proxy variables of HTTP interception (set at boot), then the host's.
    IReadOnlyDictionary<string, string> _execEnv;

    internal LinuxSandbox(KernelOptions kernelOptions, ExecutionLimits limits, IReadOnlyDictionary<string, string> env, string? cwd, string? user,
        IReadOnlyList<(IFileSystem, VPath, string)> imports)
    {
        _kernelOptions = kernelOptions;
        _limits = limits;
        _env = env;
        _cwd = cwd;
        _user = user;
        _imports = imports;
        _execEnv = env;
    }

    /// <summary>A sandbox with the defaults: the bundled kernel, 256 MiB.</summary>
    public static LinuxSandbox Create() => new LinuxSandboxBuilder().Build();

    /// <summary>A builder.</summary>
    public static LinuxSandboxBuilder CreateBuilder() => new();

    /// <summary>The limits every <see cref="ExecAsync(string, CancellationToken)"/> runs under.</summary>
    public ExecutionLimits Limits => _limits;

    /// <summary>The kernel, once <see cref="StartAsync"/> has begun.</summary>
    public Kernel? Kernel => _kernel;

    /// <summary>
    /// Boots the kernel and waits until the guest takes commands (its kwtty
    /// server answers). Called by the first exec when not called before.
    /// </summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        Task? t = _started;
        return t ?? StartSlowAsync(cancellationToken);
    }

    async Task StartSlowAsync(CancellationToken cancellationToken)
    {
        await _startLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _started ??= BootAsync();
        }
        finally
        {
            _startLock.Release();
        }
        await _started.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    async Task BootAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var k = new Kernel(_kernelOptions);
        // Published under the lock Dispose takes: a Dispose racing this boot either sees the
        // kernel and stops it, or this sees the sandbox disposed and never boots one.
        lock (_life)
        {
            if (_disposed)
            {
                k.Dispose();
                throw new ObjectDisposedException(nameof(LinuxSandbox));
            }
            _kernel = k;
        }
        _booting.Value = true;
        Task<ExitResult> exited = k.BootAsync();
        // The first exec waits for the guest's server: that is "booted".
        Task<GuestExecResult> ready = k.ExecAsync("true", null, new GuestExecOptions { ConnectTimeout = TimeSpan.FromMinutes(5) });
        Task first = await Task.WhenAny(ready, exited).ConfigureAwait(false);
        if (first == exited)
            throw new InvalidOperationException($"the kernel exited while booting: {exited.Result.Reason} (code {exited.Result.Code})", exited.Result.Error);
        await ready.ConfigureAwait(false);
        // Guest GL: the guest's vtest forwarder (gl.ts GlHost: right after the boot, and after a restore, where it exits at once if one runs).
        if (_kernelOptions.Gl is { Forwarder: true } && k.Gl is { } gl) await gl.StartForwarderAsync().ConfigureAwait(false);
        if (_kernelOptions.Network?.HttpInterception is { } http)
        {
            var env = new Dictionary<string, string>(StringComparer.Ordinal);
            if (http.InstallCertificate)
            {
                foreach ((string key, string value) in await InstallInterceptionTrustAsync(k, http).ConfigureAwait(false)) env[key] = value;
            }
            if (http.ExplicitProxy && !HostSetsAProxy(_env))
            {
                foreach ((string key, string value) in ProxyEnvironment(http.ExplicitProxyPort)) env[key] = value;
            }
            foreach ((string key, string value) in _env) env[key] = value;
            _execEnv = env;
        }
        foreach ((IFileSystem fs, VPath from, string to) in _imports) await ImportAsync(fs, from, to).ConfigureAwait(false);
    }

    /// <summary>
    /// Makes the guest trust the HTTP interception CA (<see cref="HttpInterceptionOptions.InstallCertificate"/>),
    /// as root, and gives its programs the trust variables the host did not set itself. Run at
    /// every boot, a restore included: it changes nothing where the CA is installed already.
    /// </summary>
    async Task<Dictionary<string, string>> InstallInterceptionTrustAsync(Kernel k, HttpInterceptionOptions http)
    {
        TimeSpan timeout = TimeSpan.FromMinutes(1);
        Dictionary<string, string> trust = await GuestTrust.InstallAsync(async (script, args, input) =>
        {
            GuestExecResult r = await k.ExecAsync("/bin/sh", ["-c", script, .. args],
                new GuestExecOptions { User = "root", WorkingDirectory = "/", Input = input, Timeout = timeout, ConnectTimeout = timeout }).ConfigureAwait(false);
            return (r.Status, System.Text.Encoding.UTF8.GetString(r.StdoutBytes), r.Stderr);
        }, HttpInterceptionState.Of(http).Authority).ConfigureAwait(false);
        return trust;
    }

    static readonly string[] s_proxyVariables = ["http_proxy", "https_proxy", "no_proxy", "all_proxy"];

    /// <summary>Whether the host's own environment names a proxy (any case): then none is added.</summary>
    internal static bool HostSetsAProxy(IReadOnlyDictionary<string, string> env)
    {
        foreach (string key in env.Keys)
        {
            foreach (string v in s_proxyVariables)
            {
                if (string.Equals(key, v, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// The variables that point programs at the explicit proxy (<see cref="HttpInterceptionOptions.ExplicitProxy"/>),
    /// in both cases, as clients read one or the other; the stack's own addresses and loopback go direct.
    /// </summary>
    internal static Dictionary<string, string> ProxyEnvironment(int port)
    {
        string url = "http://10.0.2.3:" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        const string noProxy = "localhost,127.0.0.1,::1,10.0.2.2,10.0.2.3";
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["http_proxy"] = url,
            ["https_proxy"] = url,
            ["HTTP_PROXY"] = url,
            ["HTTPS_PROXY"] = url,
            ["no_proxy"] = noProxy,
            ["NO_PROXY"] = noProxy,
        };
    }

    GuestExecOptions Options(ReadOnlyMemory<byte> input, string? cwd = null) => new()
    {
        Input = input,
        Environment = _execEnv,
        WorkingDirectory = cwd ?? _cwd,
        User = _user,
        MaxBuffer = (int)Math.Min(_limits.MaxOutputBytes, int.MaxValue),
        TruncateOutput = true,
        Timeout = _limits.Timeout,
    };

    async Task<Kernel> Ready(CancellationToken ct)
    {
        if (_booting.Value) return _kernel!;
        await StartAsync(ct).ConfigureAwait(false);
        return _kernel!;
    }

    /// <summary>Runs <paramref name="script"/> with <c>/bin/sh -c</c> in the guest.</summary>
    public ValueTask<ExecResult> ExecAsync(string script, CancellationToken cancellationToken = default) =>
        ExecAsync(script, ReadOnlyMemory<byte>.Empty, cancellationToken);

    /// <summary>Runs <paramref name="script"/> with <c>/bin/sh -c</c> in the guest, with <paramref name="stdin"/>.</summary>
    public async ValueTask<ExecResult> ExecAsync(string script, ReadOnlyMemory<byte> stdin, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(script);
        if (script.Length > _limits.MaxInputBytes)
            return ExecResult.Error($"linux: the script is {script.Length} bytes (MaxInputBytes is {_limits.MaxInputBytes})\n", ExitCodes.Usage);
        return await RunAsync("/bin/sh", ["-c", script], stdin, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <paramref name="file"/> (looked up in PATH when it has no "/") with
    /// <paramref name="args"/> in the guest. A program the guest cannot start
    /// is exit code 127 (not found) or 126, as a shell reports it; a limit
    /// reached is an <see cref="ExecResult"/> with exit code 124 (timeout).
    /// </summary>
    public async ValueTask<ExecResult> RunAsync(string file, IReadOnlyList<string> args, ReadOnlyMemory<byte> stdin = default, string? workingDirectory = null,
        CancellationToken cancellationToken = default)
    {
        Kernel k = await Ready(cancellationToken).ConfigureAwait(false);
        try
        {
            GuestExecResult r = await k.ExecAsync(file, args, Options(stdin, workingDirectory), cancellationToken).ConfigureAwait(false);
            return new ExecResult
            {
                Stdout = StreamData.FromBytes(r.StdoutBytes),
                Stderr = StreamData.FromBytes(r.StderrBytes),
                ExitCode = r.Status,
                StdoutTruncated = r.StdoutTruncated,
                StderrTruncated = r.StderrTruncated,
            };
        }
        catch (GuestProcessException e) when (e.Code == "EREMOTE" && e.Message.StartsWith("kwtty: exec ", StringComparison.Ordinal))
        {
            int code = e.Message.EndsWith("No such file or directory", StringComparison.Ordinal) ? ExitCodes.NotFound : ExitCodes.NotExecutable;
            return ExecResult.Error($"linux: {e.Message["kwtty: ".Length..]}\n", code);
        }
        catch (GuestProcessException e) when (e.Code == "ETIMEDOUT" && !cancellationToken.IsCancellationRequested)
        {
            return ExecResult.Error($"linux: {file}: timed out after {_limits.Timeout.TotalSeconds:0.###}s\n", 124);
        }
    }

    // The file operations below run the guest's busybox. A container's (Computerwelt.Containers) are
    // the same ones run by "enter", the argv prefix that puts a program in its namespaces and root:
    // a path is then resolved there, links in it included, rather than in the machine's own root.
    // The image need not have a shell: the prefix's child is given the guest's /bin as descriptor 9
    // and runs busybox from it, which /proc/self/fd reaches from inside another root.
    const string Entered = "/proc/self/fd/9/busybox";

    /// <summary>The argv running <paramref name="script"/>, in which "@@" stands before each program's name.</summary>
    static List<string> Script(IReadOnlyList<string>? enter, string script, params ReadOnlySpan<string> args) =>
        enter is null
            ? ["/bin/sh", "-c", script.Replace("@@", "", StringComparison.Ordinal), "sh", .. args]
            : ["/bin/sh", "-c", "exec 9</bin && exec \"$@\"", "sh", .. enter, Entered, "sh", "-c", script.Replace("@@", Entered + " ", StringComparison.Ordinal), "sh", .. args];

    ValueTask<ExecResult> RunScriptAsync(IReadOnlyList<string>? enter, string script, ReadOnlyMemory<byte> stdin, CancellationToken ct, params ReadOnlySpan<string> args)
    {
        List<string> argv = Script(enter, script, args);
        return RunAsync(argv[0], argv[1..], stdin, "/", ct);
    }

    /// <summary>Writes <paramref name="content"/> to <paramref name="guestPath"/>, creating its directory.</summary>
    public ValueTask WriteFileAsync(string guestPath, ReadOnlyMemory<byte> content, int mode = 0b110_100_100, CancellationToken cancellationToken = default) =>
        WriteFileInAsync(guestPath, content, mode, null, cancellationToken);

    internal async ValueTask WriteFileInAsync(string guestPath, ReadOnlyMemory<byte> content, int mode, IReadOnlyList<string>? enter, CancellationToken cancellationToken)
    {
        ExecResult r = await RunScriptAsync(enter, "@@mkdir -p \"$(@@dirname \"$1\")\" && @@cat > \"$1\" && @@chmod \"$2\" \"$1\"", content, cancellationToken,
            guestPath, Convert.ToString(mode & 0xfff, 8)).ConfigureAwait(false);
        if (r.ExitCode != 0) throw new IOException($"linux: writing {guestPath}: {r.Stderr.ToString().TrimEnd()}");
    }

    /// <summary>Reads <paramref name="guestPath"/>.</summary>
    public ValueTask<byte[]> ReadFileAsync(string guestPath, CancellationToken cancellationToken = default) => ReadFileInAsync(guestPath, null, cancellationToken);

    internal async ValueTask<byte[]> ReadFileInAsync(string guestPath, IReadOnlyList<string>? enter, CancellationToken cancellationToken)
    {
        Kernel k = await Ready(cancellationToken).ConfigureAwait(false);
        List<string> argv = enter is null ? ["cat", "--", guestPath] : Script(enter, "exec @@cat -- \"$1\"", guestPath);
        GuestExecResult r = await k.ExecAsync(argv[0], argv[1..], Options(default, "/") with { TruncateOutput = false, Timeout = null }, cancellationToken).ConfigureAwait(false);
        if (r.Status != 0) throw new IOException($"linux: reading {guestPath}: {r.Stderr.TrimEnd()}");
        return r.StdoutBytes;
    }

    /// <summary>
    /// Mounts <paramref name="fileSystem"/> at the guest path <paramref name="guestPath"/>, served
    /// over 9p: the guest reads and writes it in place (no copy), and a change from either side
    /// shows on the other within a second. Mount the <see cref="Bash.FileSystem"/> of a shell to
    /// share one tree between the shell, Python and the guest.
    /// </summary>
    public async Task<Mount> MountAsync(string guestPath, IFileSystem fileSystem, bool readOnly = false, CancellationToken cancellationToken = default)
    {
        Kernel k = await Ready(cancellationToken).ConfigureAwait(false);
        return await k.MountAsync(guestPath, fileSystem, new MountOptions { ReadOnly = readOnly }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The file systems the guest has mounted now, by guest path (none before the kernel starts).</summary>
    public IReadOnlyDictionary<string, Mount> Mounts => _kernel?.Mounts ?? new Dictionary<string, Mount>();

    /// <summary>
    /// Copies <paramref name="from"/> (a file or a directory tree) of a
    /// Computerwelt file system into the guest at <paramref name="to"/>.
    /// Symbolic links are copied as links; modes are kept.
    /// </summary>
    public ValueTask ImportAsync(IFileSystem fileSystem, VPath from, string to, CancellationToken cancellationToken = default) =>
        ImportInAsync(fileSystem, from, to, null, cancellationToken);

    internal async ValueTask ImportInAsync(IFileSystem fileSystem, VPath from, string to, IReadOnlyList<string>? enter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        FileMetadata m = await fileSystem.StatLinkAsync(from, cancellationToken).ConfigureAwait(false);
        switch (m.Type)
        {
            case FileType.File:
                await WriteFileInAsync(to, await fileSystem.ReadFileAsync(from, cancellationToken).ConfigureAwait(false), m.Mode, enter, cancellationToken).ConfigureAwait(false);
                break;
            case FileType.Symlink:
            {
                string target = await fileSystem.ReadSymlinkAsync(from, cancellationToken).ConfigureAwait(false);
                await Check(RunScriptAsync(enter, "@@mkdir -p \"$(@@dirname \"$2\")\" && @@ln -sfn \"$1\" \"$2\"", default, cancellationToken, target, to), to).ConfigureAwait(false);
                break;
            }
            case FileType.Directory:
                await Check(RunScriptAsync(enter, "@@mkdir -p -- \"$1\"", default, cancellationToken, to), to).ConfigureAwait(false);
                foreach (DirectoryEntry e in await fileSystem.ReadDirectoryAsync(from, cancellationToken).ConfigureAwait(false))
                    await ImportInAsync(fileSystem, from.Join(e.Name), to.TrimEnd('/') + "/" + e.Name, enter, cancellationToken).ConfigureAwait(false);
                break;
            default:
                break; // a FIFO has no content to carry
        }
    }

    /// <summary>
    /// Copies <paramref name="from"/> (a file or a directory tree) out of the
    /// guest into a Computerwelt file system at <paramref name="to"/>, under
    /// that file system's limits. A symbolic link already there below
    /// <paramref name="to"/>, where the tree has a file or a directory, is not
    /// followed: the export fails with an <see cref="IOException"/>
    /// (<paramref name="to"/> itself may be one).
    /// </summary>
    public ValueTask ExportAsync(string from, IFileSystem fileSystem, VPath to, CancellationToken cancellationToken = default) =>
        ExportInAsync(from, fileSystem, to, null, cancellationToken);

    internal async ValueTask ExportInAsync(string from, IFileSystem fileSystem, VPath to, IReadOnlyList<string>? enter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        // One listing, NUL-separated records of three fields: the type, the path relative to `from`
        // (./...), and the mode in octal or a link's target. Every name reaches here as an argument,
        // never through a line-splitting read: a name holding a newline cannot forge a record.
        ExecResult list = await RunScriptAsync(enter, """
            cd -- "$1" 2>/dev/null || { [ -e "$1" ] && printf 'f\0.\0%s\0' "$(@@stat -c %a -- "$1")"; exit; }
            @@find . -mindepth 1 -exec @@sh -c '
              for p; do
                if [ -L "$p" ]; then printf "l\0%s\0" "$p"; @@readlink -- "$p"; printf "\0"
                elif [ -d "$p" ]; then printf "d\0%s\0%s\0" "$p" "$(@@stat -c %a -- "$p")"
                elif [ -f "$p" ]; then printf "f\0%s\0%s\0" "$p" "$(@@stat -c %a -- "$p")"; fi
              done' sh {} +
            """, default, cancellationToken, from).ConfigureAwait(false);
        if (list.ExitCode != 0 || list.StdoutTruncated) throw new IOException($"linux: listing {from}: {list.Stderr.ToString().TrimEnd()}");
        string[] fields = list.Stdout.ToString().Split('\0');
        // Split leaves one empty field after the last NUL.
        if (fields.Length < 4 || fields.Length % 3 != 1 || fields[^1].Length != 0)
        {
            if (fields is [""]) throw new FileNotFoundException($"linux: {from}: No such file or directory");
            throw new IOException($"linux: listing {from}: a malformed listing");
        }
        if (fields is ["f", ".", var onlyMode, ""])
        {
            await fileSystem.WriteFileAsync(to, await ReadFileInAsync(from, enter, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            _ = onlyMode;
            return;
        }
        var records = new List<(string Kind, string Name, string Third)>();
        for (int i = 0; i + 2 < fields.Length; i += 3)
        {
            string kind = fields[i], rel = fields[i + 1], third = fields[i + 2];
            // The path is the guest's: ./ and then names, none empty, "." or "..", so it can only
            // name something inside the export's target.
            if (!rel.StartsWith("./", StringComparison.Ordinal) || rel.Length == 2
                || rel[2..].Split('/').Any(c => c.Length == 0 || c is "." or ".."))
                throw new IOException($"linux: listing {from}: a path that leaves it ({rel.Replace("\n", "\\n", StringComparison.Ordinal)})");
            if (kind is not ("l" or "d" or "f")) throw new IOException($"linux: listing {from}: a malformed record");
            records.Add((kind, rel[2..], third));
        }
        // Nothing is written through a link this export makes: a file or directory below a path the
        // listing gives as a link is refused (a guest that swaps a directory for a link while it is
        // listed, or lies, would otherwise have the destination follow it out of the target), and
        // the links themselves are made last.
        var links = new HashSet<string>(records.Where(r => r.Kind == "l").Select(r => r.Name), StringComparer.Ordinal);
        foreach ((string kind, string name, _) in records)
        {
            if (kind == "l") continue;
            for (int slash = name.IndexOf('/'); slash > 0; slash = name.IndexOf('/', slash + 1))
                if (links.Contains(name[..slash])) throw new IOException($"linux: listing {from}: {name} is below a symbolic link");
            if (links.Contains(name)) throw new IOException($"linux: listing {from}: {name} is listed twice");
        }
        await fileSystem.CreateDirectoryAsync(to, true, cancellationToken).ConfigureAwait(false);
        foreach ((string kind, string name, string third) in records)
        {
            if (kind == "l") continue;
            VPath dst = to.Join(name);
            if (third.Length is 0 or > 4 || !third.All(c => c is >= '0' and <= '7'))
                throw new IOException($"linux: listing {from}: a malformed record");
            // Permission bits only: the guest's set-user-ID, set-group-ID and sticky bits stay there.
            int mode = Convert.ToInt32(third, 8) & 0x1FF;
            byte[]? content = kind == "f" ? await ReadFileInAsync(from.TrimEnd('/') + "/" + name, enter, cancellationToken).ConfigureAwait(false) : null;
            await RefuseLinksAsync(fileSystem, to, name, cancellationToken).ConfigureAwait(false);
            if (content is null) await fileSystem.CreateDirectoryAsync(dst, true, cancellationToken).ConfigureAwait(false);
            else await fileSystem.WriteFileAsync(dst, content, cancellationToken).ConfigureAwait(false);
            await fileSystem.ChangeModeAsync(dst, mode, cancellationToken).ConfigureAwait(false);
        }
        foreach ((string kind, string name, string third) in records)
        {
            if (kind != "l") continue;
            string target = third.EndsWith('\n') ? third[..^1] : third;
            if (name.LastIndexOf('/') is > 0 and int parent) await RefuseLinksAsync(fileSystem, to, name[..parent], cancellationToken).ConfigureAwait(false);
            await fileSystem.CreateSymlinkAsync(target, to.Join(name), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Refuses a symbolic link at any component of <paramref name="name"/> (names between slashes) below
    /// <paramref name="to"/>. One left by an earlier export has a target the guest chose, and writing
    /// through it would write wherever that is. Looked at right before each write: an
    /// <see cref="IFileSystem"/> has no write that does not follow links.
    /// </summary>
    static async Task RefuseLinksAsync(IFileSystem fileSystem, VPath to, string name, CancellationToken cancellationToken)
    {
        for (int end = name.IndexOf('/'); ; end = name.IndexOf('/', end + 1))
        {
            VPath path = to.Join(end < 0 ? name : name[..end]);
            try
            {
                if ((await fileSystem.StatLinkAsync(path, cancellationToken).ConfigureAwait(false)).Type == FileType.Symlink)
                    throw new IOException($"linux: {path}: a symbolic link is in the way of the export, which does not write through it");
            }
            catch (FileSystemException e) when (e.FsKind == FileSystemErrorKind.NotFound)
            {
                return; // nor is anything below it
            }
            if (end < 0) return;
        }
    }

    static async Task Check(ValueTask<ExecResult> run, string path)
    {
        ExecResult r = await run.ConfigureAwait(false);
        if (r.ExitCode != 0) throw new IOException($"linux: {path}: {r.Stderr.ToString().TrimEnd()}");
    }

    /// <summary>The host commands the guest has now, by name (none before the kernel starts).</summary>
    public IReadOnlyCollection<string> Commands => (IReadOnlyCollection<string>?)_kernel?.Commands.Keys ?? [];

    /// <summary>
    /// Adds <paramref name="builtin"/> as a host command at run time (<see cref="LinuxSandboxBuilder.WithBuiltin(IBuiltin)"/>
    /// at boot): a guest process that runs its name runs it here, under this sandbox's limits.
    /// Completes once the guest has the name on PATH.
    /// </summary>
    public async Task AddBuiltinAsync(IBuiltin builtin, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(builtin);
        await AddCommandAsync(builtin.Name, HostCommands.FromBuiltin(builtin, _limits), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The guest's root file system when it is a host file system (<see cref="LinuxSandboxBuilder.WithRootFileSystem"/>):
    /// every file of the guest but /dev, /proc, /sys and /run, read and
    /// written in place. Null when the root is in guest memory. A change made here shows in the
    /// guest within 1 s, or at once after <see cref="Kernel.DropGuestCachesAsync"/>.
    /// </summary>
    public IFileSystem? RootFileSystem => _kernel?.RootFileSystem ?? _kernelOptions.RootFileSystem;

    /// <summary>Adds a host command at run time (<see cref="Kernel.AddCommandAsync"/>).</summary>
    public async Task AddCommandAsync(string name, HostCommand handler, CancellationToken cancellationToken = default)
    {
        HostCommandTable.CheckName(name);
        Kernel k = await Ready(cancellationToken).ConfigureAwait(false);
        await k.AddCommandAsync(name, handler, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes a host command: the name leaves the guest's PATH. A guest process running it goes on.</summary>
    public async Task RemoveCommandAsync(string name, CancellationToken cancellationToken = default)
    {
        Kernel k = await Ready(cancellationToken).ConfigureAwait(false);
        await k.RemoveCommandAsync(name, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A <c>linux</c> command for a <see cref="Bash"/> session: <c>linux CMD [ARGS...]</c>
    /// runs CMD in this machine, with the command's stdin, and returns its output
    /// and status. Registered with <see cref="UnkernelExtensions.WithLinux"/>.
    /// </summary>
    public IBuiltin AsBuiltin(string name = "linux") => new DelegateBuiltin(name, async (ctx, ct) =>
    {
        if (ctx.Arguments.Count == 0) return ExecResult.Usage(name, "usage: " + name + " COMMAND [ARG]...");
        IReadOnlyList<string> a = ctx.Arguments;
        string[] rest = new string[a.Count - 1];
        for (int i = 1; i < a.Count; i++) rest[i - 1] = a[i];
        return await RunAsync(a[0], rest, ctx.Stdin?.Memory ?? default, null, ct).ConfigureAwait(false);
    }, llmHint: name + " CMD [ARGS...]: run a command on a real Linux machine (aarch64, busybox-style tools); its files are separate from this shell's", help: "usage: " + name + " COMMAND [ARG]...\nRuns COMMAND in the Linux sandbox and prints its output.\n");

    volatile bool _disposed;
    readonly Lock _life = new();

    /// <summary>
    /// Stops the kernel. Disk writes not flushed by the guest are lost. Host commands and calls to
    /// a mounted file system may still run when this returns: <see cref="DisposeAsync"/> waits for them.
    /// </summary>
    public void Dispose()
    {
        Kernel? k;
        lock (_life)
        {
            if (_disposed) return;
            _disposed = true;
            k = _kernel;
        }
        k?.Dispose();
        // _startLock is not disposed: a StartAsync racing this may still be waiting on it, and
        // a SemaphoreSlim whose wait handle was never asked for holds nothing to release.
    }

    /// <summary>
    /// Stops the kernel, and waits for the host commands and the calls to mounted file systems still
    /// running for the guest, for 5 seconds at most (<see cref="Kernel.DisposeAsync"/>).
    /// </summary>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return _kernel is { } k ? k.DisposeAsync() : ValueTask.CompletedTask;
    }
}

/// <summary>Builds a <see cref="LinuxSandbox"/>, as <see cref="BashBuilder"/> builds a <see cref="Bash"/>.</summary>
public sealed class LinuxSandboxBuilder
{
    KernelModule? _module;
    int _memoryMiB = 256;
    int _cpus;
    string? _appendCmdline;
    readonly List<IBlockDevice> _disks = [];
    DistroDisk? _distro;
    ExecutionLimits _limits = ExecutionLimits.Default;
    readonly Dictionary<string, string> _env = new(StringComparer.Ordinal);
    string? _cwd;
    string? _user;
    Action<string>? _log;
    Action<ReadOnlyMemory<byte>>? _console;
    bool _compile = true;
    NetworkOptions? _network;
    Devices.DisplayOptions? _display;
    Devices.InputOptions? _input;
    Devices.GpuOptions? _gpu;
    Devices.GlOptions? _gl;
    Devices.VulkanOptions? _vulkan;
    readonly List<(IFileSystem, VPath, string)> _imports = [];
    readonly List<MountSpec> _mounts = [];
    readonly Dictionary<string, IBuiltin> _builtins = new(StringComparer.Ordinal);
    readonly Dictionary<string, HostCommand> _commands = new(StringComparer.Ordinal);
    readonly HashSet<string> _withheld = new(StringComparer.Ordinal);
    IFileSystem? _root;
    bool _hostRoot;
    KernelSnapshot? _restore;

    /// <summary>
    /// Resume <paramref name="snapshot"/> instead of booting
    /// (<see cref="KernelOptions.Restore"/>): the memory size is the
    /// snapshot's. Without <see cref="WithDisk"/>, each sandbox built gets
    /// disks of its own over the snapshot's (<see cref="KernelSnapshot.ForkDisks"/>),
    /// so one builder makes any number of forks; with it, the disks given must
    /// be the snapshot's, unchanged. The kernel must be the one it was saved by.
    /// <paramref name="restoreCompiledCode"/>: <see cref="KernelOptions.RestoreCompiledCode"/>.
    /// </summary>
    public LinuxSandboxBuilder FromSnapshot(KernelSnapshot snapshot, bool restoreCompiledCode = false)
    {
        _restore = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        _restoreCompiledCode = restoreCompiledCode;
        return this;
    }

    bool _restoreCompiledCode;

    /// <summary>The kernel to run; default the bundled one.</summary>
    public LinuxSandboxBuilder WithKernel(KernelModule module)
    {
        _module = module ?? throw new ArgumentNullException(nameof(module));
        return this;
    }

    /// <summary>
    /// CPUs (<see cref="KernelOptions.Cpus"/>): more than one runs the SMP kernel the bundle
    /// carries, a host thread per CPU. Default 1; with <see cref="FromSnapshot"/>, the snapshot's.
    /// </summary>
    public LinuxSandboxBuilder WithCpus(int cpus)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cpus, 1);
        _cpus = cpus;
        return this;
    }

    /// <summary>
    /// How the guest's compiled code reaches its memory (<see cref="KernelOptions.MemoryAccess"/>):
    /// <see cref="GuestMemoryAccess.Wrapped"/> drops the bounds checks of kwemu's blocks for
    /// accesses that wrap inside the guest's own memory. A host choice, not the machine's: it
    /// applies to a restore as to a boot.
    /// </summary>
    public LinuxSandboxBuilder WithMemoryAccess(GuestMemoryAccess access)
    {
        _memoryAccess = access;
        return this;
    }

    GuestMemoryAccess _memoryAccess;

    int? _codeCacheMiB;

    /// <summary>The most memory kwemu's code caches may take on each CPU (<see cref="KernelOptions.CodeCacheMiB"/>).</summary>
    public LinuxSandboxBuilder WithCodeCache(int mib)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(mib, Kernel.MinCodeCacheMiB);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(mib, Kernel.MaxCodeCacheMiB);
        _codeCacheMiB = mib;
        return this;
    }

    /// <summary>
    /// The guest's memory in anonymous memory with transparent huge pages (<see cref="KernelOptions.HugePages"/>):
    /// faster, at the cost of memory the OS can page out without swap and of copy-on-write restores.
    /// A host choice, not the machine's: it applies to a restore as to a boot.
    /// </summary>
    public LinuxSandboxBuilder WithHugePages(bool hugePages = true)
    {
        _hugePages = hugePages;
        return this;
    }

    bool _hugePages;

    /// <summary>
    /// Guest RAM in MiB: 16 to 16384 with the bundled kernel, the wasm64 one (guest memory is
    /// mapped, not a managed array); at most 4096 with a 32-bit kernel. Default 256. The bundled
    /// kernel boots in 88 MiB or more: each guest CPU's emulator takes 48 MiB of it for its
    /// decoded-code arena and block table (build/kernel-patches/kwemu-larger-op-arena.patch,
    /// kwemu-wider-block-table.patch).
    /// </summary>
    public LinuxSandboxBuilder WithMemory(int mebibytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(mebibytes, 16);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(mebibytes, Kernel.MaxMemoryMiB64);
        _memoryMiB = mebibytes;
        return this;
    }

    /// <summary>Adds a disk: /dev/wda, /dev/wdb, ... in the order added (after the distro image, <see cref="WithDistro(DistroDisk)"/>).</summary>
    public LinuxSandboxBuilder WithDisk(IBlockDevice disk)
    {
        ArgumentNullException.ThrowIfNull(disk);
        if (_disks.Count + (_distro is null ? 0 : 1) == 16) throw new InvalidOperationException("at most 16 disks (/dev/wda to /dev/wdp), the distro image included");
        _disks.Add(disk);
        return this;
    }

    /// <summary>
    /// Boots <paramref name="distro"/> (distro.ts, createKernel({ distro })): a read-only image labelled
    /// <c>kwroot</c> that the base initramfs mounts under an overlay root and runs the init of, instead of
    /// the base shell. It is the first disk (/dev/wda), before those of <see cref="WithDisk"/>, and is never
    /// written: the root's changes stay in guest memory. Programs run as the image's default user unless
    /// <see cref="WithUsername"/> names another. <see cref="DistroImages"/> fetches the release's images.
    /// With <see cref="FromSnapshot"/>, it must be the snapshot's image (its SHA-256, or the same file).
    /// </summary>
    public LinuxSandboxBuilder WithDistro(DistroDisk distro)
    {
        ArgumentNullException.ThrowIfNull(distro);
        if (_distro is null && _disks.Count == 16) throw new InvalidOperationException("at most 16 disks (/dev/wda to /dev/wdp), the distro image included");
        _distro = distro;
        return this;
    }

    /// <summary>Boots the image file at <paramref name="path"/> (<see cref="WithDistro(DistroDisk)"/>), stamped in snapshots with <paramref name="sha256"/> when given.</summary>
    public LinuxSandboxBuilder WithDistro(string path, string? sha256 = null) => WithDistro(DistroDisk.Open(path, sha256, _log));

    /// <summary>Appended to the kernel command line.</summary>
    public LinuxSandboxBuilder WithKernelArguments(string args)
    {
        _appendCmdline = _appendCmdline is null ? args : _appendCmdline + " " + args;
        return this;
    }

    /// <summary>The limits every exec runs under: <see cref="ExecutionLimits.Timeout"/>, <see cref="ExecutionLimits.MaxOutputBytes"/> and <see cref="ExecutionLimits.MaxInputBytes"/> apply.</summary>
    public LinuxSandboxBuilder WithLimits(ExecutionLimits limits)
    {
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        return this;
    }

    /// <summary>An environment variable every program gets.</summary>
    public LinuxSandboxBuilder WithEnvironmentVariable(string name, string value)
    {
        _env[name] = value;
        return this;
    }

    /// <summary>The working directory of every program. Default the user's home.</summary>
    public LinuxSandboxBuilder WithWorkingDirectory(string path)
    {
        _cwd = path;
        return this;
    }

    /// <summary>The guest user programs run as. Default the image's default user (root on the base shell).</summary>
    public LinuxSandboxBuilder WithUsername(string username)
    {
        _user = username;
        return this;
    }

    /// <summary>
    /// Mounts <paramref name="fileSystem"/> at <paramref name="guestPath"/> as the guest boots
    /// (served over 9p, not copied); the first exec waits for it. <paramref name="readOnly"/>:
    /// every change is refused with EROFS.
    /// </summary>
    public LinuxSandboxBuilder WithMount(string guestPath, IFileSystem fileSystem, bool readOnly = false) =>
        WithMount(guestPath, fileSystem, new MountOptions { ReadOnly = readOnly });

    /// <summary>
    /// Mounts <paramref name="fileSystem"/> at <paramref name="guestPath"/> with
    /// <paramref name="options"/> (read-only, timeouts, the owner its files show).
    /// </summary>
    public LinuxSandboxBuilder WithMount(string guestPath, IFileSystem fileSystem, MountOptions options)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(options);
        _mounts.Add(new MountSpec(MountTable.NormalizeMountPath(guestPath), fileSystem, options));
        return this;
    }

    /// <summary>
    /// Registers a host command (<see cref="BashBuilder.WithBuiltin(IBuiltin)"/>'s counterpart):
    /// the guest gets <c>/run/kw/bin/NAME</c>, first on PATH, and a guest process that runs it
    /// runs <paramref name="builtin"/> here, the same shared instance, with a
    /// <see cref="BuiltinContext"/> of its own (<see cref="HostCommands.FromBuiltin"/>): the
    /// guest's arguments, environment and working directory, its stdin, and the guest's own files
    /// as the guest process sees them (<see cref="HostCommandContext.FileSystem"/>: reached
    /// through a file server the guest runs as that process, or, with
    /// <see cref="WithRootFileSystem"/>, the host file system the root is on), under
    /// <see cref="WithLimits"/>. A later registration of a name replaces an earlier one. The name
    /// must be a file name (letters, digits, <c>. _ + -</c>, not starting with <c>.</c> or <c>-</c>).
    /// </summary>
    public LinuxSandboxBuilder WithBuiltin(IBuiltin builtin)
    {
        ArgumentNullException.ThrowIfNull(builtin);
        HostCommandTable.CheckName(builtin.Name);
        _commands.Remove(builtin.Name);
        _builtins[builtin.Name] = builtin;
        return this;
    }

    /// <summary>Registers a host command implemented by a delegate (a <see cref="DelegateBuiltin"/>).</summary>
    public LinuxSandboxBuilder WithBuiltin(string name, Func<BuiltinContext, CancellationToken, ValueTask<ExecResult>> run, string? llmHint = null, string? help = null) =>
        WithBuiltin(new DelegateBuiltin(name, run, llmHint, help));

    /// <summary>Registers a host command implemented by a synchronous delegate (a <see cref="DelegateBuiltin"/>).</summary>
    public LinuxSandboxBuilder WithBuiltin(string name, Func<BuiltinContext, ExecResult> run, string? llmHint = null, string? help = null) =>
        WithBuiltin(new DelegateBuiltin(name, run, llmHint, help));

    /// <summary>Registers several host commands. A later name replaces an earlier one.</summary>
    public LinuxSandboxBuilder WithBuiltins(params IBuiltin[] builtins) => WithBuiltins((IEnumerable<IBuiltin>)builtins);

    /// <summary>Registers several host commands. A later name replaces an earlier one.</summary>
    public LinuxSandboxBuilder WithBuiltins(IEnumerable<IBuiltin> builtins)
    {
        ArgumentNullException.ThrowIfNull(builtins);
        foreach (IBuiltin b in builtins) WithBuiltin(b);
        return this;
    }

    /// <summary>Registers an extension's commands as one unit (<see cref="BashBuilder.WithExtension"/>'s counterpart).</summary>
    public LinuxSandboxBuilder WithExtension(IShellExtension extension)
    {
        ArgumentNullException.ThrowIfNull(extension);
        return WithBuiltins(extension.Builtins);
    }

    /// <summary>
    /// Registers a host command in the low-level form (<see cref="KernelOptions.Commands"/>):
    /// the handler reads stdin as it goes, streams stdout and stderr, and sees the guest
    /// process's pid, uid, terminal and cancellation. It runs under no limit of the sandbox's:
    /// it is host code, and enforces what it needs.
    /// </summary>
    public LinuxSandboxBuilder WithCommand(string name, HostCommand handler)
    {
        HostCommandTable.CheckName(name);
        ArgumentNullException.ThrowIfNull(handler);
        _builtins.Remove(name);
        _commands[name] = handler;
        return this;
    }

    /// <summary>
    /// Withholds a host command (<see cref="BashBuilder.WithoutBuiltin"/>'s counterpart): applied
    /// after every registration, so it wins over an extension that contributes the name.
    /// </summary>
    public LinuxSandboxBuilder WithoutBuiltin(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        _withheld.Add(name);
        return this;
    }

    /// <summary>
    /// Puts the guest's root on a host file system (<see cref="KernelOptions.RootFileSystem"/>): once
    /// the guest takes commands it pivots into <paramref name="fileSystem"/>, seeded with the base
    /// image unless it holds a root already (an <c>/init</c>), so every file of the guest but /dev,
    /// /proc, /sys and /run is the host's, and a builtin sees exactly what the guest process
    /// running it sees (<see cref="LinuxSandbox.RootFileSystem"/>), read and written on the host
    /// without a guest process in between. Null: a fresh <see cref="InMemoryFileSystem"/> capped,
    /// as the guest's own root was, at half the memory. Opt-in: without it builtins reach the
    /// guest's files through the guest. Costs: the root seeded and pivoted at boot, every file
    /// operation of the guest a 9p round trip to the host (each program loaded over it), and the
    /// guest's caches dropped after a command that wrote.
    /// </summary>
    public LinuxSandboxBuilder WithRootFileSystem(IFileSystem? fileSystem = null)
    {
        _hostRoot = true;
        _root = fileSystem;
        return this;
    }

    /// <summary>Copies a tree of a Computerwelt file system into the guest once it has booted.</summary>
    public LinuxSandboxBuilder WithFiles(IFileSystem fileSystem, VPath from, string to)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        _imports.Add((fileSystem, from, to));
        return this;
    }

    /// <summary>Where host diagnostics go; default standard error.</summary>
    public LinuxSandboxBuilder WithLog(Action<string> log)
    {
        _log = log;
        return this;
    }

    /// <summary>Receives the kernel's console (boot messages, and the console shell).</summary>
    public LinuxSandboxBuilder WithConsoleOutput(Action<ReadOnlyMemory<byte>> output)
    {
        _console = output;
        return this;
    }

    /// <summary>
    /// Gives the guest a network interface (eth0, 10.0.2.15 by DHCP, DNS at 10.0.2.3) that
    /// reaches only what <paramref name="options"/> allows: nothing, unless
    /// <see cref="NetworkOptions.AllowedHosts"/> or <see cref="NetworkOptions.Policy"/> says so.
    /// Without this the guest has no network interface at all.
    /// </summary>
    public LinuxSandboxBuilder WithNetwork(NetworkOptions options)
    {
        _network = options ?? throw new ArgumentNullException(nameof(options));
        // Invalid rules fail here, not at boot; the CA is made now when the host gave none.
        if (options.HttpInterception is { } http) _ = HttpInterceptionState.Of(http);
        return this;
    }

    /// <summary>A network that reaches <paramref name="allowedHosts"/> (<see cref="NetworkOptions.AllowedHosts"/>'s patterns) and nothing else.</summary>
    public LinuxSandboxBuilder WithNetwork(params string[] allowedHosts) =>
        WithNetwork(new NetworkOptions { AllowedHosts = [.. allowedHosts] });

    /// <summary>
    /// Gives the guest a framebuffer (/dev/fb0, the size <paramref name="options"/> wants, 640x480 by
    /// default) and, with it, a keyboard, a mouse and a tablet (/dev/input/event0..2). The host reads
    /// frames and sends input through <see cref="Kernel.Display"/> and <see cref="Kernel.Input"/>.
    /// Without this the guest has neither.
    /// </summary>
    public LinuxSandboxBuilder WithDisplay(Devices.DisplayOptions? options = null)
    {
        _display = options ?? new Devices.DisplayOptions();
        return this;
    }

    /// <summary>
    /// Gives the guest a keyboard, a mouse and a tablet (/dev/input/event0..2) without a display, or
    /// a callback for their open state (<see cref="Devices.InputOptions"/>).
    /// </summary>
    public LinuxSandboxBuilder WithInput(Devices.InputOptions? options = null)
    {
        _input = options ?? new Devices.InputOptions();
        return this;
    }

    /// <summary>
    /// Gives the guest a virtio-gpu (/dev/dri/card0: KMS on one scanout), whose picture the host
    /// reads through <see cref="Kernel.Display"/> while a KMS client shows a framebuffer; 2D unless
    /// <paramref name="options"/> gives a 3D backend (<see cref="Devices.IGpuBackend"/>). Without
    /// <see cref="WithDisplay"/> the display has no /dev/fb0.
    /// </summary>
    public LinuxSandboxBuilder WithGpu(Devices.GpuOptions? options = null)
    {
        _gpu = options ?? new Devices.GpuOptions();
        return this;
    }

    /// <summary>
    /// Guest GL through the host's vtest renderer (vsock port 1019): the guest's forwarder is started
    /// after the boot, and <c>kw.gl=1</c> on the command line makes the guest's profile point Mesa at
    /// it (GALLIUM_DRIVER=virpipe when there is no render node), as upstream's page does.
    /// </summary>
    public LinuxSandboxBuilder WithGl(Devices.GlOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Renderer);
        _gl = options;
        return this;
    }

    /// <summary>
    /// Guest Vulkan through the host's renderer (vsock port 1018). The guest needs the kw ICD
    /// (libvulkan_kw.so), which the embedded kernel's base does not carry (built with KW_VK=0).
    /// </summary>
    public LinuxSandboxBuilder WithVulkan(Devices.VulkanOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Renderer);
        _vulkan = options;
        return this;
    }

    /// <summary>Interpret every kernel function rather than compile them to IL (slow; for diagnosis).</summary>
    public LinuxSandboxBuilder WithoutCompilation()
    {
        _compile = false;
        return this;
    }

    static bool SnapshotHasHostRoot(KernelSnapshot s)
    {
        foreach (JsonNode? m in s.Devices["vsock"]?["mounts"]?["mounts"] as JsonArray ?? [])
            if ((string?)m?["path"] == "/") return true;
        return false;
    }

    /// <summary>The sandbox. Nothing boots until its first use (or <see cref="LinuxSandbox.StartAsync"/>).</summary>
    public LinuxSandbox Build()
    {
        Action<ReadOnlyMemory<byte>>? console = _console;
        var commands = new Dictionary<string, HostCommand>(_commands, StringComparer.Ordinal);
        foreach ((string name, IBuiltin b) in _builtins) commands[name] = HostCommands.FromBuiltin(b, _limits);
        foreach (string name in _withheld) commands.Remove(name);
        IFileSystem? root = _root;
        if (_restore is null)
        {
            if (root is null && _hostRoot)
            {
                long cap = (long)_memoryMiB << 19; // half the memory, as the initramfs root's tmpfs
                root = new InMemoryFileSystem(new FsLimits { MaxTotalBytes = cap, MaxFileBytes = cap, MaxFiles = 1_000_000, MaxDirectories = 1_000_000 });
            }
        }
        else if (_hostRoot && root is null && !_restore.HasRootFileSystem && !SnapshotHasHostRoot(_restore))
            throw new InvalidOperationException("the snapshot's machine has its root in guest memory: a restore cannot move it to a host file system (WithRootFileSystem)");
        var options = new KernelOptions
        {
            Module = _module,
            MemoryMiB = _memoryMiB,
            Cpus = _cpus > 0 ? _cpus : _restore is null ? 1 : 0,
            CodeCacheMiB = _codeCacheMiB,
            AppendCmdline = _gl is null ? _appendCmdline : string.IsNullOrEmpty(_appendCmdline) ? "kw.gl=1" : _appendCmdline + " kw.gl=1",
            Disks = _restore is not null && _disks.Count == 0 && _distro is null ? _restore.ForkDisks() : _distro is null ? [.. _disks] : [_distro, .. _disks],
            Restore = _restore,
            RestoreCompiledCode = _restoreCompiledCode,
            MemoryAccess = _memoryAccess,
            HugePages = _hugePages,
            Log = _log,
            Compile = _compile,
            ConsoleOutput = console,
            Network = _network,
            Display = _display,
            Input = _input,
            Gpu = _gpu,
            Gl = _gl,
            Vulkan = _vulkan,
            Mounts = [.. _mounts],
            Commands = commands,
            RootFileSystem = root,
        };
        return new LinuxSandbox(options, _limits, new Dictionary<string, string>(_env, StringComparer.Ordinal), _cwd, _user, [.. _imports]);
    }
}

/// <summary>Configuration points for the Linux sandbox on the rest of Computerwelt.</summary>
public static class UnkernelExtensions
{
    /// <summary>
    /// Adds the <c>linux</c> command to a shell: <c>linux uname -a</c> runs
    /// <c>uname -a</c> on <paramref name="sandbox"/>. The machine is the
    /// host's, shared by every session the builder makes; it boots on first use.
    /// </summary>
    public static BashBuilder WithLinux(this BashBuilder builder, LinuxSandbox sandbox, string name = "linux")
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(sandbox);
        return builder.WithBuiltin(sandbox.AsBuiltin(name));
    }
}
