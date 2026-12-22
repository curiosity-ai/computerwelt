using Computerwelt.Emulation.Bash;
using Computerwelt.Emulation.Bash.Builtins;
using Computerwelt.Unkernel;

namespace Computerwelt.Containers.Docker;

/// <summary>A container's state, as <c>docker ps</c> shows it.</summary>
public enum DockerContainerState
{
    /// <summary>Its machine is starting.</summary>
    Created,

    /// <summary>Its machine runs.</summary>
    Running,

    /// <summary>Its command ended, or it was stopped: the record and output are kept, not the machine.</summary>
    Exited,
}

/// <summary>A container of a <see cref="DockerHost"/>, as the host sees it.</summary>
public sealed record DockerContainerInfo(
    string Id,
    string Name,
    string Image,
    IReadOnlyList<string> Command,
    DateTimeOffset Created,
    DockerContainerState State,
    int? ExitCode);

/// <summary>
/// The containers of one shell session's <c>docker</c> command, and what the host allows it
/// (<see cref="DockerOptions"/>). Registered with <see cref="DockerExtensions.WithDocker"/>.
/// </summary>
/// <remarks>
/// <para>
/// The host owns it, and disposing it stops every container it started: a <see cref="Bash"/> has
/// no end of its own to stop them at. It serves one session: the first shell file system that
/// runs <c>docker</c> binds it, and another one is refused, so two sessions never see, or stop,
/// each other's containers.
/// </para>
/// <para>
/// Each container is a Linux machine in this process (<see cref="Container"/>), started by the
/// command and never by the script directly; an exited one keeps its record and output, not its
/// machine, so <c>docker start</c> is not offered.
/// </para>
/// </remarks>
public sealed class DockerHost : IAsyncDisposable
{
    readonly object _lock = new();
    readonly List<DockerContainer> _containers = [];
    readonly CancellationTokenSource _closing = new();
    IFileSystem? _session;
    int _machines;
    bool _disposed;

    /// <summary>A host for one session's containers, allowed what <paramref name="options"/> allows.</summary>
    public DockerHost(DockerOptions? options = null)
    {
        Options = options ?? new DockerOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(Options.MaxContainers, 1, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(Options.MemoryMiB, MinMemoryMiB, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(Options.MaxLogBytes, 0, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(Options.MaxExitedContainers, 0, nameof(options));
        if (Options.ImageStore is { } store) Store = store;
        else Store = _ownedStore = new ImageStore();
    }

    readonly ImageStore? _ownedStore;

    /// <summary>The least memory a container gets, in MiB: what a container takes (ContainerBuilder.MinMemoryMiB).</summary>
    public const int MinMemoryMiB = ContainerBuilder.MinMemoryMiB;

    /// <summary>What the host allows.</summary>
    public DockerOptions Options { get; }

    /// <summary>Where images come from.</summary>
    public ImageStore Store { get; }

    /// <summary>The containers, running and exited, oldest first.</summary>
    public IReadOnlyList<DockerContainerInfo> Containers
    {
        get
        {
            lock (_lock) return [.. _containers.Select(c => c.Info)];
        }
    }

    /// <summary>The <c>docker</c> command over this host.</summary>
    public IBuiltin AsBuiltin(string name = "docker") => new DockerCommand(this, name);

    /// <summary>What a container's anonymous volumes (<c>-v /path</c>) hold, all of them together.</summary>
    internal FsLimits AnonymousVolumeLimits { get; init; } = new();

    internal CancellationToken Closing => _closing.Token;

    internal Action<string> Log => Options.Log ?? (_ => { });

    /// <summary>Binds the host to <paramref name="session"/> on first use; false for any other session.</summary>
    internal bool Bind(IFileSystem session)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _session ??= session;
            return ReferenceEquals(_session, session);
        }
    }

    /// <summary>Whether <paramref name="reference"/> is an image the host allows (<see cref="DockerOptions.AllowedImages"/>).</summary>
    internal bool IsAllowed(ImageReference reference) => Options.AllowedImages.Any(p => Matches(p.Trim(), reference));

    /// <summary>
    /// Whether <paramref name="pattern"/>, read the way <see cref="ImageReference.Parse"/> reads a
    /// reference, names <paramref name="r"/>. Each part is matched against its own, so that a
    /// wildcard for a repository or a tag never reaches another registry's.
    /// </summary>
    static bool Matches(string pattern, ImageReference r)
    {
        if (pattern == "*") return true;
        string s = pattern;
        string? digest = null, tag = null;
        if (s.IndexOf('@') is >= 0 and int at) (s, digest) = (s[..at], s[(at + 1)..]);
        if (s.LastIndexOf(':') is var colon && colon > s.LastIndexOf('/')) (s, tag) = (s[..colon], s[(colon + 1)..]);

        string registry = ImageReference.DockerHub;
        int slash = s.IndexOf('/');
        if (slash > 0 && s[..slash] is var head && (head.Contains('.') || head.Contains(':') || head.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
        {
            registry = head.ToLowerInvariant();
            if (registry is "index.docker.io" or "registry-1.docker.io") registry = ImageReference.DockerHub;
            s = s[(slash + 1)..];
        }
        if (!Glob(registry, r.Registry)) return false;

        // On Docker Hub a name of one component is an official image (alpine is library/alpine).
        string repository = registry == ImageReference.DockerHub && s != "*" && !s.Contains('/') ? "library/" + s : s;
        if (!Glob(repository, r.Repository)) return false;

        if (digest is not null) return r.Digest is not null && Glob(digest, r.Digest) && (tag is null || r.Tag is not null && Glob(tag, r.Tag));
        // No tag is latest, as in a reference, unless the name ends in a wildcard: that takes any tag.
        tag ??= s.EndsWith('*') ? "*" : "latest";
        // A digest names any image of the repository whatever tag is written with it, so only a
        // pattern open to every tag allows one it does not name.
        return r.Digest is not null ? tag == "*" : Glob(tag, r.Tag ?? "latest");
    }

    static bool Glob(string pattern, string text)
    {
        // '*' is any run of characters; everything else matches itself.
        int p = 0, t = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = t;
            }
            else if (p < pattern.Length && pattern[p] == text[t])
            {
                p++;
                t++;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++mark;
            }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }

    /// <summary>Takes a machine slot for a container about to start; false at the limit.</summary>
    internal bool TryReserve()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_machines >= Options.MaxContainers) return false;
            _machines++;
            return true;
        }
    }

    internal void Release()
    {
        lock (_lock) _machines--;
    }

    internal bool NameInUse(string name)
    {
        lock (_lock) return _containers.Any(c => c.Name == name);
    }

    internal void Add(DockerContainer c)
    {
        lock (_lock) _containers.Add(c);
    }

    internal bool Remove(DockerContainer c)
    {
        lock (_lock) return _containers.Remove(c);
    }

    /// <summary>
    /// Marks a record as ended, its machine given back, and drops the oldest ended ones past
    /// <see cref="DockerOptions.MaxExitedContainers"/>: each keeps its output, and a script may run
    /// containers for as long as its session lives.
    /// </summary>
    void End(DockerContainer c)
    {
        lock (_lock)
        {
            c.Ended = true;
            int over = _containers.Count(e => e.Ended) - Options.MaxExitedContainers;
            if (over > 0) _containers.RemoveAll(e => e.Ended && over-- > 0);
        }
    }

    /// <summary>The container a script named: its name, its id, or a prefix of its id that only it has.</summary>
    internal DockerContainer? Find(string nameOrId)
    {
        lock (_lock)
        {
            if (_containers.FirstOrDefault(c => c.Name == nameOrId || c.Id == nameOrId) is { } exact) return exact;
            if (nameOrId.Length == 0 || !nameOrId.All(char.IsAsciiHexDigitLower)) return null;
            var matches = _containers.Where(c => c.Id.StartsWith(nameOrId, StringComparison.Ordinal)).Take(2).ToList();
            return matches.Count == 1 ? matches[0] : null;
        }
    }

    internal IReadOnlyList<DockerContainer> Snapshot()
    {
        lock (_lock) return [.. _containers];
    }

    /// <summary>Gives a started machine to its record; false when the record was removed or stopped while it started.</summary>
    internal bool Attach(DockerContainer c, Container machine)
    {
        lock (_lock)
        {
            if (_disposed || c.State != DockerContainerState.Created || !_containers.Contains(c)) return false;
            c.Machine = machine;
            c.State = DockerContainerState.Running;
            c.Started = DateTimeOffset.UtcNow;
            return true;
        }
    }

    /// <summary>
    /// Starts a detached container's command and the watcher that collects its output and ends the
    /// machine when it exits, or when <see cref="DockerOptions.MaxLifetime"/> is reached. The lifetime
    /// counts from here, so it bounds the start too; when this throws, the caller stops the container.
    /// </summary>
    internal async Task StartMainAsync(DockerContainer c, Container machine, IReadOnlyList<string> command, ReadOnlyMemory<byte> stdin, CancellationToken cancellationToken)
    {
        c.Life.CancelAfter(Options.MaxLifetime);
        CancellationToken life = c.Life.Token;
        GuestSubprocess process;
        using (CancellationTokenSource starting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, life))
        {
            try
            {
                process = await machine.SpawnAsync(command, null, starting.Token).ConfigureAwait(false);
                c.MainProcess = process;
                if (!stdin.IsEmpty) await process.WriteAsync(stdin, starting.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (life.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new IOException($"the container ended, or reached its lifetime limit ({Options.MaxLifetime}), before it had taken its input");
            }
        }
        process.CloseStandardInput();
        c.Main = Task.Run(async () =>
        {
            int? code = null;
            try
            {
                Task output = Pump(process.ReadStandardOutputAsync(life), c.Stdout);
                Task error = Pump(process.ReadStandardErrorAsync(life), c.Stderr);
                TtyEnd end = await process.WaitForExitAsync(life).ConfigureAwait(false);
                await Task.WhenAll(output, error).ConfigureAwait(false);
                code = end.Status;
            }
            catch (Exception e) when (e is OperationCanceledException or GuestProcessException or IOException or ObjectDisposedException)
            {
                if (life.IsCancellationRequested && c.State == DockerContainerState.Running && !_closing.IsCancellationRequested)
                {
                    byte[] note = System.Text.Encoding.UTF8.GetBytes($"docker: {c.Name} reached its lifetime limit ({Options.MaxLifetime}) and was killed\n");
                    c.Stderr.Append(note);
                }
                else if (e is GuestProcessException g && !life.IsCancellationRequested)
                {
                    c.Stderr.Append(System.Text.Encoding.UTF8.GetBytes($"docker: {g.Message}\n"));
                }
            }
            finally
            {
                // However it ended: a machine nobody stops keeps its slot, and its memory.
                await StopAsync(c, code ?? 137).ConfigureAwait(false);
                if (c.AutoRemove) Remove(c);
            }
        }, CancellationToken.None);
    }

    static async Task Pump(IAsyncEnumerable<ReadOnlyMemory<byte>> chunks, BoundedLog log)
    {
        await foreach (ReadOnlyMemory<byte> chunk in chunks.ConfigureAwait(false)) log.Append(chunk.Span);
    }

    /// <summary>
    /// Ends the container's machine with <paramref name="exitCode"/> (the first code recorded wins),
    /// keeping its record. Safe to call more than once and from any thread.
    /// </summary>
    internal async ValueTask StopAsync(DockerContainer c, int exitCode)
    {
        Container? machine;
        lock (_lock)
        {
            machine = c.Machine;
            c.Machine = null;
            if (c.State != DockerContainerState.Exited)
            {
                c.State = DockerContainerState.Exited;
                c.ExitCode ??= exitCode;
                c.Finished = DateTimeOffset.UtcNow;
            }
        }
        if (machine is null)
        {
            // Stopped before it had a machine (its start gives the slot back), or by another caller.
            if (c.Main is null) End(c);
            return;
        }
        try
        {
            c.Life.Cancel();
        }
        catch (AggregateException e)
        {
            Log($"docker: {c.Name}: {e.InnerException?.Message}");
        }
        try
        {
            await machine.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            Release();
            End(c);
        }
    }

    /// <summary>Stops every container; the command refuses to run afterwards.</summary>
    public async ValueTask DisposeAsync()
    {
        IReadOnlyList<DockerContainer> all;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            all = [.. _containers];
        }
        await _closing.CancelAsync().ConfigureAwait(false);
        foreach (DockerContainer c in all) await StopAsync(c, 137).ConfigureAwait(false);
        foreach (DockerContainer c in all)
        {
            if (c.Main is { } main)
            {
                try
                {
                    await main.ConfigureAwait(false);
                }
                catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
                {
                }
            }
        }
        _closing.Dispose();
        _ownedStore?.Dispose();
    }
}

/// <summary>One container's record: its machine while it has one, its output, how it ended.</summary>
internal sealed class DockerContainer(string id, string name, string image, IReadOnlyList<string> command, int maxLogBytes)
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Image { get; } = image;
    public IReadOnlyList<string> Command { get; } = command;
    public DateTimeOffset Created { get; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? Started { get; set; }
    public DateTimeOffset? Finished { get; set; }
    public DockerContainerState State { get; set; } = DockerContainerState.Created;
    public int? ExitCode { get; set; }
    public Container? Machine { get; set; }
    public bool AutoRemove { get; init; }

    /// <summary>Its machine is given back: only the record is left. Set under the host's lock.</summary>
    public bool Ended { get; set; }
    public BoundedLog Stdout { get; } = new(maxLogBytes);
    public BoundedLog Stderr { get; } = new(maxLogBytes);

    /// <summary>The detached main process, and the task that waits for it.</summary>
    public GuestSubprocess? MainProcess { get; set; }
    public Task? Main { get; set; }

    /// <summary>Cancelled when the machine ends.</summary>
    public CancellationTokenSource Life { get; } = new();

    public DockerContainerInfo Info => new(Id, Name, Image, Command, Created, State, ExitCode);
}

/// <summary>Output kept up to a size; what comes after is counted, not kept.</summary>
internal sealed class BoundedLog(int max)
{
    readonly MemoryStream _bytes = new();

    public bool Truncated { get; private set; }

    public void Append(ReadOnlySpan<byte> data)
    {
        lock (_bytes)
        {
            int room = (int)Math.Max(0, max - _bytes.Length);
            if (data.Length > room) Truncated = true;
            _bytes.Write(data[..Math.Min(room, data.Length)]);
        }
    }

    public byte[] ToArray()
    {
        lock (_bytes) return _bytes.ToArray();
    }
}

/// <summary>The <c>docker</c> command on a shell.</summary>
public static class DockerExtensions
{
    /// <summary>
    /// Adds <c>docker</c> to a shell: containers of the images <paramref name="host"/> allows, with
    /// volumes from the shell's own files. The host is the caller's, serves one session and is
    /// disposed by the caller, which stops its containers.
    /// </summary>
    public static BashBuilder WithDocker(this BashBuilder builder, DockerHost host, string name = "docker")
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(host);
        return builder.WithBuiltin(host.AsBuiltin(name));
    }
}
