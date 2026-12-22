namespace Computerwelt.Emulation.Bash;

/// <summary>
/// The lock every <see cref="RealFileSystem"/> over one host directory shares.
/// </summary>
/// <remarks>
/// <para>
/// A path is checked name by name and then handed to the host, which are two steps: between
/// them another session over the same directory could move a link into a place already
/// checked. So a change holds this alone, and reads hold it together, for the whole of an
/// operation. It is keyed by the directory itself, with links in the root's own path followed,
/// so that two spellings of one root share it.
/// </para>
/// <para>
/// It orders the sandboxes of this process. Another program on the host that rewrites the
/// directory meanwhile is not bound by it, and neither are two roots of which one contains
/// the other: a host that shares a directory in either way should not let it hold links out.
/// </para>
/// </remarks>
internal static class HostRootLock
{
    private static readonly Lock s_gate = new();

    private static readonly Dictionary<string, WeakReference<ReaderWriterLockSlim>> s_locks =
        new(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>The lock for the existing host directory <paramref name="root"/>, an absolute path.</summary>
    public static ReaderWriterLockSlim For(string root)
    {
        var key = Canonical(root);

        lock (s_gate)
        {
            if (s_locks.TryGetValue(key, out var held) && held.TryGetTarget(out var existing))
            {
                return existing;
            }

            // Roots come and go with sessions: the ones no file system holds any longer are dropped.
            foreach (var gone in s_locks.Where(static e => !e.Value.TryGetTarget(out _)).Select(static e => e.Key).ToList())
            {
                s_locks.Remove(gone);
            }

            var made = new ReaderWriterLockSlim(LockRecursionPolicy.NoRecursion);
            s_locks[key] = new WeakReference<ReaderWriterLockSlim>(made);
            return made;
        }
    }

    /// <summary><paramref name="path"/> with every link on it followed.</summary>
    private static string Canonical(string path)
    {
        var start = System.IO.Path.GetPathRoot(path) ?? string.Empty;
        var resolved = start;

        foreach (var name in path[start.Length..].Split(
            [System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries))
        {
            resolved = System.IO.Path.Join(resolved, name);

            try
            {
                if (new DirectoryInfo(resolved).ResolveLinkTarget(returnFinalTarget: true) is { } target)
                {
                    // The target's own path may run through links in turn; each step shortens to
                    // a real directory, and the host bounds how many a path may take.
                    resolved = Canonical(target.FullName);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Not ours to look at: the name as given is the best key there is.
            }
        }

        return resolved;
    }
}
