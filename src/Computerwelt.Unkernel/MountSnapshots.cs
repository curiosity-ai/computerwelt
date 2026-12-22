// Port of js/core/mounts.ts (MountsSnapshot, snapshotMountMismatch(),
// MountTable.restore()) and the restore half of instance.ts's mounts: host
// file systems through a snapshot.
//
// At the snapshot point each 9p session is quiet (every guest task is
// parked, no request in flight), so it is saved as it is: per mount its
// guest path, whether it is read-only, the export's name, msize, fids, and
// the vsock connection's ports and credit counters, in the vsock device's
// entry (devices.vsock.mounts, upstream's JSON). A restore must be given a
// file system for each saved path, read-only as it was (the restored guest
// has it mounted so); it serves each on the connection the snapshot kept,
// opens the open files again by path, and tells the kernel to keep exactly
// these connections (VsockDevice.Keep). The files are the given file
// system's: nothing of them is in the snapshot. Mounts not in the snapshot
// are mounted once the restored kernel runs, as at boot.
//
// Every mount here numbers its files by path (upstream's `inodes: "path"`:
// an IFileSystem has no inode numbers, P9Backend.cs), so each saved mount
// says so in upstream's JSON, and a restore may be given a copy of the tree
// rather than the same one (another InMemoryFileSystem with the same files, a
// folder deleted and created again under a RealFileSystem): the restored
// guest's directories, current directories included, and its open files keep
// their inode numbers wherever the same path holds the same kind of file.
using System.Globalization;
using System.Text.Json.Nodes;
using Computerwelt.Emulation.Bash;
using Computerwelt.Unkernel.NineP;

namespace Computerwelt.Unkernel;

internal sealed partial class MountTable
{
    /// <summary>
    /// Why <paramref name="given"/> cannot resume a snapshot with <paramref name="saved"/>, or null
    /// (mounts.ts snapshotMountMismatch()): each saved mount path must be given, read-only as it was.
    /// </summary>
    internal static string? Mismatch(MountsSnapshot? saved, IReadOnlyList<MountSpec> given)
    {
        foreach (MountSnapshot m in saved?.Mounts ?? [])
        {
            MountSpec? g = Find(given, m.Path);
            if (g is null) return $"the snapshot has a host file system at {m.Path}, which this machine is not given (mounts)";
            if ((g.Options?.ReadOnly ?? false) != m.ReadOnly) return $"the host file system at {m.Path} is {(m.ReadOnly ? "" : "not ")}read-only in the snapshot";
        }
        return null;
    }

    /// <summary>A given mount's normalized path; "/" is the guest's root (GuestRoot.cs).</summary>
    static string Key(MountSpec g) => g.Path == "/" ? "/" : NormalizeMountPath(g.Path);

    static MountSpec? Find(IReadOnlyList<MountSpec> given, string path)
    {
        foreach (MountSpec g in given)
            if (Key(g) == path) return g;
        return null;
    }

    /// <summary>
    /// A restore, before the kernel runs (<see cref="Mismatch"/> was null): serve each saved mount
    /// from the given file system on the connection the snapshot kept (mounts.ts restore()).
    /// Returns the connections the kernel is to keep and the given mounts that were not in the
    /// snapshot, which <see cref="MountAll"/> mounts once the kernel runs.
    /// </summary>
    public async Task<(HashSet<(uint GuestPort, uint HostPort)> Keep, IReadOnlyList<MountSpec> Remaining)> RestoreAsync(MountsSnapshot saved, IReadOnlyList<MountSpec> given)
    {
        var keep = new HashSet<(uint, uint)>();
        if (saved.Mounts.Count == 0) return (keep, given);
        if (!_kernel.VsockDev.Enabled) throw new MountException("ENODEV", "host file systems in a snapshot need the vsock device");
        P9Server server;
        lock (_gate) server = _server ??= new P9Server(_kernel.Vsock, _kernel.Log, _kernel.HostWork);
        server.Next = Math.Max(server.Next, saved.Next);
        foreach (MountSnapshot m in saved.Mounts)
        {
            MountSpec g = Find(given, m.Path)!;
            VsockConnSnapshot conn = m.Export.Conn ?? throw new MountException("EINVAL", $"{m.Path}: the snapshot has no connection for it");
            VsockConnection c = _kernel.Vsock.Adopt(conn);
            // The kernel's socket: guest port (the connection's remote end), host port.
            keep.Add((conn.RemotePort, conn.LocalPort));
            P9Export exp = await server.RestoreExportAsync(g.FileSystem, m.ReadOnly, g.Options?.RequestTimeout ?? DefaultRequestTimeout, m.Export, c,
                m.Path == "/" ? 0u : g.Options?.Owner ?? P9.DefaultOwner, m.Path == "/" ? null : g.Options?.OwnerPaths).ConfigureAwait(false);
            var h = new Mount(this, exp, m.Path, g.FileSystem, m.ReadOnly) { State = 1 };
            lock (_gate) _mounts[m.Path] = h;
            Watch(h);
        }
        var rest = new List<MountSpec>();
        foreach (MountSpec g in given)
        {
            string p = Key(g);
            bool inSnapshot = false;
            foreach (MountSnapshot m in saved.Mounts) inSnapshot |= m.Path == p;
            if (!inSnapshot) rest.Add(g);
        }
        return (keep, rest);
    }

    // --- JSON: upstream's MountsSnapshot, as the vsock device's "mounts" ---------------------

    /// <summary>
    /// A snapshot's mounts as upstream's JSON: { next, mounts: [{ path, readOnly, inodes: "path", export: { name, conn, msize, fids } }] }.
    /// Upstream writes <c>inodes</c> only for an export numbered by path, which every export here is.
    /// </summary>
    internal static JsonObject ToJson(MountsSnapshot s)
    {
        var mounts = new JsonArray();
        foreach (MountSnapshot m in s.Mounts)
        {
            var fids = new JsonArray();
            foreach (P9FidSnapshot f in m.Export.Fids)
            {
                var o = new JsonObject { ["fid"] = f.Fid, ["path"] = f.Path, ["type"] = TypeName(f.Type) };
                if (f.Open)
                    o["open"] = new JsonObject
                    {
                        ["read"] = f.Read, ["write"] = f.Write, ["append"] = f.Append,
                        ["ino"] = P9.Inode(f.Path).ToString(CultureInfo.InvariantCulture),
                    };
                if (f.Orphan) o["orphan"] = true;
                if (f.Gone) o["gone"] = true;
                if (f.Dir is { } dir)
                {
                    var entries = new JsonArray();
                    foreach (DirectoryEntry e in dir) entries.Add(new JsonObject { ["name"] = e.Name, ["type"] = TypeName(e.Type) });
                    o["dir"] = entries;
                }
                fids.Add(o);
            }
            var exp = new JsonObject { ["name"] = m.Export.Name };
            if (m.Export.Conn is { } c)
                exp["conn"] = new JsonObject
                {
                    ["localPort"] = c.LocalPort, ["remotePort"] = c.RemotePort, ["rxCnt"] = c.RxCnt, ["fwdCnt"] = c.FwdCnt,
                    ["sentFwd"] = c.SentFwd, ["peerBufAlloc"] = c.PeerBufAlloc, ["peerFwdCnt"] = c.PeerFwdCnt, ["txCnt"] = c.TxCnt,
                };
            exp["msize"] = m.Export.MSize;
            exp["fids"] = fids;
            mounts.Add(new JsonObject { ["path"] = m.Path, ["readOnly"] = m.ReadOnly, ["inodes"] = InodesByPath, ["export"] = exp });
        }
        return new JsonObject { ["next"] = s.Next, ["mounts"] = mounts };
    }

    /// <summary>A mount's <c>inodes</c> in upstream's JSON when its qid.path is the hash of the path (mounts.ts MountsSnapshot).</summary>
    internal const string InodesByPath = "path";

    /// <summary>
    /// Reads what <see cref="ToJson"/> wrote; null for none. Throws a <see cref="SnapshotException"/> if it is malformed.
    /// A mount without <c>inodes</c> (a snapshot from before this host wrote it) is read as numbered by path,
    /// which is how this host has always served it; any value but "path" is malformed, as upstream writes no other.
    /// </summary>
    internal static MountsSnapshot? FromJson(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        try
        {
            var list = new List<MountSnapshot>();
            foreach (JsonNode? mn in o["mounts"] as JsonArray ?? [])
            {
                JsonObject m = mn!.AsObject();
                if (m["inodes"] is { } inodes && (string?)inodes != InodesByPath)
                    throw new FormatException($"{(string?)m["path"]}: inodes {inodes.ToJsonString()} (this host numbers a mount's files by path)");
                JsonObject e = m["export"]!.AsObject();
                var fids = new List<P9FidSnapshot>();
                JsonArray fidArray = e["fids"] as JsonArray ?? [];
                if (fidArray.Count > P9.MaxFids) throw new FormatException($"{fidArray.Count} fids (at most {P9.MaxFids})");
                foreach (JsonNode? fn in fidArray)
                {
                    JsonObject f = fn!.AsObject();
                    JsonObject? open = f["open"] as JsonObject;
                    List<DirectoryEntry>? dir = null;
                    if (f["dir"] is JsonArray d)
                    {
                        dir = [];
                        foreach (JsonNode? x in d) dir.Add(new DirectoryEntry((string)x!["name"]!, TypeOf((string)x["type"]!)));
                    }
                    if (!P9.IsWalked((string)f["path"]!)) throw new FormatException($"a fid at {f["path"]!.ToJsonString()}, not a path from the root");
                    fids.Add(new P9FidSnapshot((uint)f["fid"]!, (string)f["path"]!, TypeOf((string)f["type"]!), open is not null,
                        open is not null && (bool)open["read"]!, open is not null && (bool)open["write"]!, open is not null && (bool)open["append"]!,
                        f["orphan"] is not null && (bool)f["orphan"]!, f["gone"] is not null && (bool)f["gone"]!, dir));
                }
                VsockConnSnapshot? conn = e["conn"] is JsonObject c
                    ? new VsockConnSnapshot((uint)c["localPort"]!, (uint)c["remotePort"]!, (uint)c["rxCnt"]!, (uint)c["fwdCnt"]!,
                        (uint)c["sentFwd"]!, (uint)c["peerBufAlloc"]!, (uint)c["peerFwdCnt"]!, (uint)c["txCnt"]!)
                    : null;
                list.Add(new MountSnapshot((string)m["path"]!, (bool)m["readOnly"]!, new P9ExportSnapshot((string)e["name"]!, conn, (int)e["msize"]!, fids)));
            }
            return new MountsSnapshot((int?)o["next"] ?? 1, list);
        }
        catch (Exception x) when (x is InvalidOperationException or NullReferenceException or FormatException or InvalidCastException
            or OverflowException or KeyNotFoundException or ArgumentException or System.Text.Json.JsonException)
        {
            throw new SnapshotException("snapshot: its host file systems (devices.vsock.mounts) are malformed: " + x.Message);
        }
    }

    static string TypeName(FileType t) => t switch
    {
        FileType.Directory => "dir",
        FileType.Symlink => "symlink",
        _ => "file",
    };

    static FileType TypeOf(string s) => s switch
    {
        "dir" => FileType.Directory,
        "symlink" => FileType.Symlink,
        "file" => FileType.File,
        _ => throw new FormatException($"file type \"{s}\""),
    };
}
