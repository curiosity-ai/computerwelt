// Port of js/core/mounts.ts: host file systems mounted in the guest
// (KernelOptions.Mounts, LinuxSandboxBuilder.WithMount, Kernel.MountAsync).
// Built on the 9p server (NineP/) and kwtty (Tty.cs): the server listens on
// vsock port 564, and a mount runs `kwbox 9p NAME PATH [ro]` in the guest as
// root, which retries its connect while kwtty is not up yet.
//
// What is mounted is a Computerwelt IFileSystem: an InMemoryFileSystem, a
// ReadOnlyFileSystem, the very file system a Bash session uses, or a
// RealFileSystem rooted at a host folder (the one sanctioned way to put host
// files in front of the guest). Every mount uses the 9p client's
// cache=readahead with metatimeout=1000 (kw9p's fixed options): the guest
// reuses names and attributes it has looked up for up to 1 s, then asks the
// host again, so a host change shows within 1 s; each guest write(2)
// reaches the IFileSystem before it returns.
//
// Snapshots (MountSnapshots.cs): a mount survives a restore with its open
// files. The snapshot carries, per mount, its guest path, whether it is
// read-only, and its 9p session with the vsock connection it runs on; a
// restore must be given a file system for each saved path, read-only as it
// was, serves it on that connection again and tells the kernel to keep it.
using Computerwelt.Emulation.Bash;
using Computerwelt.Unkernel.NineP;

namespace Computerwelt.Unkernel;

/// <summary>How a file system is mounted in the guest (mounts.ts MountOptions).</summary>
public sealed record MountOptions
{
    /// <summary>The host answers every change with EROFS, and the guest mounts it read-only. Default false.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>How long mounting (or unmounting) may take, kwtty's start included. Default 30 s; 120 s for boot mounts.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>How long one guest request may take before it fails with ETIMEDOUT (and a log line); zero for never. Default 30 s.</summary>
    public TimeSpan? RequestTimeout { get; init; }

    /// <summary>
    /// The uid and gid every file of the mount shows in the guest (an <see cref="IFileSystem"/>
    /// keeps no owners). Default 1000, an unprivileged user; 0 for files that are root's, as an
    /// image's are in a container. Programs that check who owns a directory before trusting it
    /// (.NET's shared memory for named mutexes, ssh, sudo) see this owner. A restore from a
    /// snapshot must be given the owner the mount had.
    /// </summary>
    public uint? Owner { get; init; }

    /// <summary>
    /// When set, only these paths of the mount (each, and everything below it) show as
    /// <see cref="Owner"/>; every other file shows as root's. A container whose user is not root
    /// gets its home directory as its own and the image's system files as root's, as Docker shows
    /// them, rather than every file as the user's (which let the user replace /etc/passwd or a
    /// setuid program through the overlay above).
    /// </summary>
    public IReadOnlyList<string>? OwnerPaths { get; init; }
}

/// <summary>A file system to mount at boot (<see cref="KernelOptions.Mounts"/>): the guest path, the file system, its options.</summary>
public sealed record MountSpec(string Path, IFileSystem FileSystem, MountOptions? Options = null);

/// <summary>A mount that failed, with mounts.ts's MountErrorCode.</summary>
public sealed class MountException(string code, string message, Exception? inner = null) : IOException(message, inner)
{
    /// <summary>
    /// ENODEV (no vsock, or no 9p in the guest's kernel), ENOENT (no kwbox in the guest),
    /// EBUSY (already a mount point, or busy at unmount), ENOTDIR, EINVAL (a bad path),
    /// ETIMEDOUT, ECONNABORTED (the kernel exited), EREMOTE (the guest failed otherwise).
    /// </summary>
    public string Code { get; } = code;
}

/// <summary>What the guest asked of a mount (mounts.ts MountStats).</summary>
public readonly record struct MountStats(long Requests, long Errors, long BytesRead, long BytesWritten);

/// <summary>
/// The requests of one 9P message type a mount answered (<see cref="Mount.RequestStats"/>): how many,
/// the time from their arrival to their answer (queueing included), and the time the handler took.
/// </summary>
public readonly record struct MountRequestStats(string Message, long Count, TimeSpan Latency, TimeSpan Handler);

/// <summary>What kind of change the guest made through a mount (memfs.ts MemoryFsChange.type).</summary>
public enum MountChangeKind
{
    /// <summary>A file was created.</summary>
    Create,
    /// <summary>A file was written.</summary>
    Write,
    /// <summary>A file was truncated (opened with O_TRUNC, or its size set).</summary>
    Truncate,
    /// <summary>Mode or times changed.</summary>
    SetAttr,
    /// <summary>A directory was made.</summary>
    Mkdir,
    /// <summary>A symbolic link was made (<see cref="MountChange.To"/> is its target).</summary>
    Symlink,
    /// <summary>A name was removed.</summary>
    Remove,
    /// <summary>A name was renamed (<see cref="MountChange.To"/> is the new path).</summary>
    Rename,
}

/// <summary>One change the guest made, by its path in the mounted file system.</summary>
public sealed record MountChange(MountChangeKind Kind, string Path, string? To = null);

/// <summary>A host file system mounted in the guest (mounts.ts Mount).</summary>
public sealed class Mount
{
    readonly MountTable _table;
    internal readonly P9Export Export;
    internal volatile int State; // 0 mounting, 1 mounted, 2 unmounting, 3 gone

    internal Mount(MountTable table, P9Export export, string path, IFileSystem fs, bool readOnly)
    {
        _table = table;
        Export = export;
        Path = path;
        FileSystem = fs;
        ReadOnly = readOnly;
        export.OnChange = (kind, p, to) => Changed?.Invoke(new MountChange(kind, p, to));
    }

    /// <summary>The guest path.</summary>
    public string Path { get; }

    /// <summary>The file system served.</summary>
    public IFileSystem FileSystem { get; }

    /// <summary>Whether every change is refused (EROFS).</summary>
    public bool ReadOnly { get; }

    /// <summary>True while the guest has it mounted (false once unmounted, by <see cref="UnmountAsync"/> or in the guest, or at exit).</summary>
    public bool IsMounted => State is 1 or 2;

    /// <summary>Requests, errors, and payload bytes the guest read and wrote.</summary>
    public MountStats Stats
    {
        get
        {
            P9Stats s = Export.Stats;
            return new(Interlocked.Read(ref s.Requests), Interlocked.Read(ref s.Errors), Interlocked.Read(ref s.BytesRead), Interlocked.Read(ref s.BytesWritten));
        }
    }

    /// <summary>The requests answered so far, by 9P message type (diagnostics: where a mount's time goes).</summary>
    public IReadOnlyList<MountRequestStats> RequestStats
    {
        get
        {
            P9Stats s = Export.Stats;
            var list = new List<MountRequestStats>();
            for (int t = 0; t < 256; t++)
            {
                long n = Interlocked.Read(ref s.Answered[t]);
                if (n == 0) continue;
                list.Add(new MountRequestStats(NineP.P9.MessageName((byte)t), n,
                    System.Diagnostics.Stopwatch.GetElapsedTime(0, Interlocked.Read(ref s.Ticks[t])),
                    System.Diagnostics.Stopwatch.GetElapsedTime(0, Interlocked.Read(ref s.HandlerTicks[t]))));
            }
            return list;
        }
    }

    /// <summary>
    /// Every change the guest makes through this mount, as it is made (memfs.ts onChange). Raised
    /// on the server's thread before the guest's request is answered: keep handlers short.
    /// </summary>
    public event Action<MountChange>? Changed;

    /// <summary>Unmounts it in the guest and stops serving it. Throws a <see cref="MountException"/> EBUSY while a guest process uses it.</summary>
    public Task UnmountAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) => _table.UnmountAsync(this, timeout, cancellationToken);

    /// <summary>Gone (unmounted, failed, or the kernel exited): free the path and stop serving.</summary>
    internal void Gone()
    {
        State = 3;
        _table.Release(this);
        Export.Remove();
    }
}

/// <summary>A mount as a snapshot keeps it (mounts.ts MountsSnapshot's entries).</summary>
internal sealed record MountSnapshot(string Path, bool ReadOnly, P9ExportSnapshot Export);

/// <summary>The mounts of a kernel as a snapshot keeps them: the 9p server's next export number, and each mount.</summary>
internal sealed record MountsSnapshot(int Next, IReadOnlyList<MountSnapshot> Mounts);

/// <summary>The mounts of one kernel (mounts.ts MountTable).</summary>
internal sealed partial class MountTable
{
    /// <summary>The guest's tools as one program (guest/src/kwbox.c): `kwbox TOOL ARGS`.</summary>
    internal const string Kwbox = "/usr/bin/kwbox";

    static readonly TimeSpan BootTimeout = TimeSpan.FromSeconds(120);
    static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(30);

    readonly Kernel _kernel;
    readonly object _gate = new();
    readonly Dictionary<string, Mount> _mounts = new(StringComparer.Ordinal);
    /// <summary>Paths of the mounts that wait for a snapshot in progress (guarded by <see cref="_gate"/>).</summary>
    readonly HashSet<string> _waiting = new(StringComparer.Ordinal);
    P9Server? _server;
    Task? _boot;
    volatile bool _down;

    public MountTable(Kernel kernel)
    {
        _kernel = kernel;
        _ = kernel.Exited.ContinueWith(_ => Shutdown(), TaskScheduler.Default);
    }

    /// <summary>The boot mounts (and the root) while they run, or null.</summary>
    internal Task? Boot => _boot;

    public IReadOnlyDictionary<string, Mount> Mounts
    {
        get
        {
            lock (_gate) return new Dictionary<string, Mount>(_mounts, StringComparer.Ordinal);
        }
    }

    /// <summary>"/a//b/" → "/a/b"; EINVAL for a relative path, "..", "/", a NUL or a comma (mounts.ts normalizeMountPath).</summary>
    internal static string NormalizeMountPath(string path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/' || path.Contains('\0', StringComparison.Ordinal) || path.Contains(',', StringComparison.Ordinal))
            throw new MountException("EINVAL", $"mount path \"{path}\": an absolute guest path");
        var parts = new List<string>();
        foreach (string p in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (p == ".") continue;
            if (p == "..") throw new MountException("EINVAL", $"mount path \"{path}\": no \"..\" parts");
            parts.Add(p);
        }
        if (parts.Count == 0) throw new MountException("EINVAL", "mount path \"/\": not over the root");
        return "/" + string.Join('/', parts);
    }

    /// <summary>Run <paramref name="fn"/> once the boot mounts are done; throws the first <see cref="MountException"/> if one failed.</summary>
    public Task<T> Gate<T>(Func<Task<T>> fn)
    {
        Task? boot = _boot;
        return boot is null || boot.IsCompletedSuccessfully ? fn() : After(boot, fn);

        static async Task<T> After(Task boot, Func<Task<T>> fn)
        {
            await boot.ConfigureAwait(false);
            return await fn().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Mounts <see cref="KernelOptions.Mounts"/> once kwtty answers; with <paramref name="root"/>,
    /// first makes it the guest's root (GuestRoot.cs), seeded from <paramref name="initrd"/>.
    /// </summary>
    public void MountAll(IReadOnlyList<MountSpec> list, IFileSystem? root = null, ReadOnlyMemory<byte>? initrd = null)
    {
        if (list.Count == 0 && root is null) return;
        // Checked before anything is mounted: a bad path fails the boot, not a later exec.
        foreach (MountSpec m in list) NormalizeMountPath(m.Path);
        _boot = root is null ? MountAllAsync(list) : RootThenMountsAsync(root, initrd, list);
        _boot.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default); // reported to the execs that waited
    }

    /// <summary>All at once, but one inside others after them: mounted first, it would be hidden by them (mounts.ts mountAll()).</summary>
    async Task MountAllAsync(IReadOnlyList<MountSpec> list)
    {
        var paths = new string[list.Count];
        for (int i = 0; i < list.Count; i++) paths[i] = NormalizeMountPath(list[i].Path);
        var runs = new Task[list.Count];
        foreach (int i in Enumerable.Range(0, list.Count).OrderBy(i => paths[i].Length))
        {
            // Every outer path is shorter, so its run is there.
            var outer = new List<Task>();
            for (int j = 0; j < list.Count; j++)
                if (runs[j] is { } t && paths[i].StartsWith(paths[j] + "/", StringComparison.Ordinal)) outer.Add(t);
            runs[i] = MountAfterAsync(list[i], outer);
        }
        try
        {
            await Task.WhenAll(runs).ConfigureAwait(false);
        }
        catch
        {
            foreach (Task t in runs)
                if (t.Exception?.InnerException is { } e) _kernel.Log("[host] " + e.Message);
            foreach (Task t in runs)
                if (t.Exception?.InnerException is { } e) throw e;
            throw;
        }
    }

    async Task MountAfterAsync(MountSpec m, List<Task> outer)
    {
        // An outer mount that failed fails the boot on its own.
        if (outer.Count > 0) await Task.WhenAll(outer).ContinueWith(static t => _ = t.Exception, TaskScheduler.Default).ConfigureAwait(false);
        MountOptions o = m.Options ?? new MountOptions();
        await MountAsync(m.Path, m.FileSystem, o with { Timeout = o.Timeout ?? BootTimeout }, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>A mount that waits for the snapshot in progress, or null: the next snapshot is refused until it is made.</summary>
    internal string? WaitingMount()
    {
        lock (_gate) return _waiting.Count == 0 ? null : _waiting.First();
    }

    /// <summary>
    /// Waits for the snapshots in progress, at most until <paramref name="end"/>: the guest runs on between
    /// two tries of a busy snapshot point, where a mount half made would keep it busy (mounts.ts #afterSnapshots).
    /// </summary>
    async Task AfterSnapshots(string p, long end, CancellationToken ct)
    {
        if (_kernel.SnapshotInProgress is null) return;
        lock (_gate)
            if (_mounts.ContainsKey(p) || !_waiting.Add(p)) throw new MountException("EBUSY", $"{p}: already mounted by this host");
        try
        {
            while (_kernel.SnapshotInProgress is { } snapshot)
            {
                TimeSpan left = TimeSpan.FromMilliseconds(Math.Max(1, end - Environment.TickCount64));
                try
                {
                    await snapshot.WaitAsync(left, ct).ConfigureAwait(false);
                }
                catch (TimeoutException e) when (!snapshot.IsCompleted)
                {
                    throw new MountException("ETIMEDOUT", $"mount {p}: a snapshot is in progress and did not finish within the time given", e);
                }
                catch (Exception) when (snapshot.IsCompleted)
                {
                    // Refused or given up: whoever asked for it is told; the mount goes on.
                }
            }
        }
        finally
        {
            lock (_gate) _waiting.Remove(p);
        }
        if (_down) throw new MountException("ECONNABORTED", $"mount {p}: the kernel exited");
    }

    public async Task<Mount> MountAsync(string path, IFileSystem fs, MountOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fs);
        options ??= new MountOptions();
        if (!_kernel.VsockDev.Enabled) throw new MountException("ENODEV", "host file systems need the vsock device, which this kernel has not: it was created with Vsock = false");
        if (_down) throw new MountException("ECONNABORTED", "the kernel exited");
        string p = NormalizeMountPath(path);
        TimeSpan timeout = options.Timeout ?? DefaultTimeout;
        long end = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        await AfterSnapshots(p, end, cancellationToken).ConfigureAwait(false);
        timeout = TimeSpan.FromMilliseconds(Math.Max(1, end - Environment.TickCount64));
        Mount h;
        lock (_gate)
        {
            if (_mounts.ContainsKey(p) || _waiting.Contains(p)) throw new MountException("EBUSY", $"{p}: already mounted by this host");
            try
            {
                _server ??= new P9Server(_kernel.Vsock, _kernel.Log, _kernel.HostWork);
            }
            catch (VsockException e)
            {
                throw new MountException("EBUSY", $"cannot serve 9p on vsock port {P9.Port}: {e.Message}", e);
            }
            P9Export exp = _server.Add(fs, options.ReadOnly, options.RequestTimeout ?? DefaultRequestTimeout, options.Owner ?? P9.DefaultOwner, options.OwnerPaths);
            exp.Attacher = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
            h = new Mount(this, exp, p, fs, options.ReadOnly);
            _mounts.Add(p, h);
        }
        Watch(h);
        GuestExecResult r;
        try
        {
            string[] args = options.ReadOnly ? ["9p", h.Export.Name, p, "ro"] : ["9p", h.Export.Name, p];
            r = await GuestRun(Kwbox, args, timeout, cancellationToken, h.Export.Attacher).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            h.Export.Attacher?.TrySetResult(0);
            h.Gone();
            string msg = e.Message;
            string code = (e as GuestProcessException)?.Code ?? "";
            if (_down || code is "ECONNABORTED" or "ECONNRESET") throw new MountException("ECONNABORTED", $"mount {p}: the kernel exited", e);
            if (code == "ETIMEDOUT")
                throw new MountException("ETIMEDOUT", $"mount {p}: " + (msg.Contains("timeout", StringComparison.Ordinal) ? msg : $"no answer from the guest's kwtty within {timeout.TotalMilliseconds} ms (an image without kwtty, or still booting?)"), e);
            if (code == "EREMOTE" && msg.Contains($"exec {Kwbox}: No such file", StringComparison.Ordinal))
                throw new MountException("ENOENT", $"mount {p}: the guest has no {Kwbox} (a base from before kwbox)", e);
            if (e is OperationCanceledException) throw;
            throw new MountException("EREMOTE", $"mount {p}: {msg}", e);
        }
        if (r.ExitCode != 0)
        {
            h.Export.Attacher?.TrySetResult(0);
            h.Gone();
            // kw9p's last line is "kw9p: what: text (errno N)".
            string text = (r.Stderr.Length > 0 ? r.Stderr : r.Stdout).Trim();
            int nl = text.LastIndexOf('\n');
            if (nl >= 0) text = text[(nl + 1)..];
            int errno = 0;
            int at = text.LastIndexOf("(errno ", StringComparison.Ordinal);
            if (at >= 0 && text.EndsWith(')'))
            {
                _ = int.TryParse(text.AsSpan(at + 7, text.Length - at - 8), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out errno);
                text = text[..at].TrimEnd();
            }
            if (text.StartsWith("kw9p: ", StringComparison.Ordinal)) text = text[6..];
            string why = $"mount {p}: {(text.Length > 0 ? text : $"kw9p exited with {r.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? $"signal {r.Signal}"}")}";
            throw errno switch
            {
                19 => new MountException("ENODEV", why + " (the guest's kernel has no 9p file system, CONFIG_9P_FS)"),
                16 => new MountException("EBUSY", why),
                20 => new MountException("ENOTDIR", why),
                _ => new MountException("EREMOTE", why),
            };
        }
        if (_down)
        {
            h.Gone();
            throw new MountException("ECONNABORTED", $"mount {p}: the kernel exited");
        }
        if (h.State == 0) h.State = 1;
        return h;
    }

    /// <summary>Unmounted in the guest (umount by hand, or the connection failed): the handle is gone.</summary>
    void Watch(Mount h) =>
        h.Export.OnConnection = connected =>
        {
            if (!connected && h.State == 1)
            {
                _kernel.Log($"[host] {h.Path} was unmounted in the guest");
                h.Gone();
            }
        };

    /// <summary>Run a guest program as root with a deadline over the whole run (mounts.ts guestRun).</summary>
    Task<GuestExecResult> GuestRun(string file, string[] args, TimeSpan timeout, CancellationToken ct, TaskCompletionSource<uint>? attacher = null) =>
        Kwtty.ExecAsync(_kernel.Vsock, file, args, new GuestExecOptions
        {
            User = "root",
            WorkingDirectory = "/",
            ConnectTimeout = timeout,
            Timeout = timeout,
            Started = attacher is null ? null : pid => attacher.TrySetResult((uint)pid),
        }, ct);

    /// <summary>A handle is gone: free its path.</summary>
    internal void Release(Mount h)
    {
        lock (_gate)
            if (_mounts.TryGetValue(h.Path, out Mount? m) && m == h) _mounts.Remove(h.Path);
    }

    public async Task UnmountAsync(Mount h, TimeSpan? timeout, CancellationToken ct)
    {
        if (h.Path == "/") throw new MountException("EBUSY", "/: the guest's root cannot be unmounted");
        if (h.State is 3 or 0 || _down)
        {
            h.Gone();
            return;
        }
        if (h.State == 2) throw new MountException("EBUSY", $"{h.Path}: an unmount is already running");
        h.State = 2;
        GuestExecResult r;
        try
        {
            r = await GuestRun("umount", [h.Path], timeout ?? DefaultTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            if (_down || (e as GuestProcessException)?.Code is "ECONNABORTED" or "ECONNRESET")
            {
                h.Gone();
                return;
            }
            h.State = 1;
            if (e is OperationCanceledException) throw;
            throw new MountException((e as GuestProcessException)?.Code == "ETIMEDOUT" ? "ETIMEDOUT" : "EREMOTE", $"unmount {h.Path}: {e.Message}", e);
        }
        string text = (r.Stderr.Length > 0 ? r.Stderr : r.Stdout).Trim();
        if (r.ExitCode != 0 && !(text.Contains("not mounted", StringComparison.OrdinalIgnoreCase) || text.Contains("Invalid argument", StringComparison.OrdinalIgnoreCase)
            || text.Contains("No such file", StringComparison.OrdinalIgnoreCase)))
        {
            h.State = 1;
            throw new MountException(text.Contains("busy", StringComparison.OrdinalIgnoreCase) ? "EBUSY" : "EREMOTE",
                $"unmount {h.Path}: {(text.Length > 0 ? text : $"umount exited with {r.ExitCode}")}");
        }
        // The guest closes the connection as it drops the mount; give it a moment before resetting.
        DateTime end = DateTime.UtcNow.AddSeconds(2);
        while (h.Export.Connected && DateTime.UtcNow < end && !_down) await Task.Delay(10, ct).ConfigureAwait(false);
        h.Gone();
    }

    /// <summary>At the snapshot point: why the mounts cannot be saved now, or null (mounts.ts snapshotBusy()).</summary>
    public string? SnapshotBusy()
    {
        if (_boot is { IsCompleted: false }) return "the boot mounts are still being mounted";
        lock (_gate)
        {
            foreach (Mount h in _mounts.Values)
            {
                if (h.State != 1) return $"{h.Path} is being {(h.State == 0 ? "mounted" : "unmounted")}";
                if (h.Export.Busy() is { } b) return $"host file system {h.Path}: {b}";
            }
        }
        return null;
    }

    /// <summary>At the snapshot point (<see cref="SnapshotBusy"/> was null): the mounts, or null without any (mounts.ts save()).</summary>
    public MountsSnapshot? Save()
    {
        lock (_gate)
        {
            if (_mounts.Count == 0 || _server is null) return null;
            var list = new List<MountSnapshot>(_mounts.Count);
            foreach (Mount h in _mounts.Values) list.Add(new MountSnapshot(h.Path, h.ReadOnly, h.Export.Save()));
            return new MountsSnapshot(_server.Next, list);
        }
    }

    /// <summary>The kernel exited: every mount is gone.</summary>
    public void Shutdown()
    {
        P9Server? server;
        lock (_gate)
        {
            if (_down) return;
            _down = true;
            foreach (Mount h in _mounts.Values) h.State = 3;
            _mounts.Clear();
            server = _server;
        }
        server?.Close();
    }
}
