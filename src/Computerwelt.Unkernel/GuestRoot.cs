// The guest's root on a host file system (KernelOptions.RootFileSystem,
// LinuxSandboxBuilder.WithRootFileSystem). No upstream counterpart: unkernel's
// base shell runs on the initramfs (rootfs, guest memory), and its distro
// boot pivots into an overlay of a disk image; here the root can instead be
// an IFileSystem the host holds, so the host sees every file the guest sees.
//
// How: once kwtty answers, the host seeds the file system with the initramfs
// it booted (cpio newc, the same bytes the guest unpacked into its rootfs),
// unless it already holds a root (/init), serves it over 9p like any mount
// (every file owned by root), and runs, as root through kwtty, what the base's
// /init does for a distro: kw9p mounts it at /kw/root, /dev /proc /sys /run
// move into it, pivot_root makes it the root of every process (busybox init,
// the kwtty server, ...), and the old root is detached. What stays in guest
// memory is what is a kernel view or runtime state in any Linux: /dev
// (devtmpfs, devpts, /dev/shm), /proc, /sys and /run (where /run/kw/bin, the
// host commands' links, lives); in the host's file system those are empty
// directories. Host mounts (WithMount) are mounted after the pivot, inside it.
//
// Coherence: a guest write(2) reaches the file system before it returns. The
// guest keeps names and attributes it looked up for up to 1 s (kw9p's fixed
// metatimeout), so a host change shows within that, or at once after
// Kernel.DropGuestCachesAsync, which a host command that changed a file runs
// before its guest process exits.
//
// Snapshots: the root is a mount like the others, kept through a snapshot
// with its open files; the snapshot taken in this process also carries a copy
// of the root's files at the snapshot point (KernelSnapshot.HostRoot), and a
// machine resumed from it without a root of its own gets a fresh copy, so
// forks do not share one. A decoded snapshot has no copy: give the root.
using System.Text;
using Computerwelt.Emulation.Bash;
using Computerwelt.Unkernel.NineP;

namespace Computerwelt.Unkernel;

internal sealed partial class MountTable
{
    /// <summary>Where kw9p mounts the root before the pivot, and where the old root goes.</summary>
    const string RootMountPoint = "/kw/root", OldRoot = "/run/kw-old";

    /// <summary>The guest's root, once the guest runs on it.</summary>
    public Mount? Root
    {
        get
        {
            lock (_gate) return _mounts.GetValueOrDefault("/");
        }
    }

    /// <summary>The root first, then the boot mounts inside it.</summary>
    async Task RootThenMountsAsync(IFileSystem root, ReadOnlyMemory<byte>? initrd, IReadOnlyList<MountSpec> list)
    {
        try
        {
            await MountRootAsync(root, initrd, BootTimeout, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _kernel.Log("[host] " + e.Message);
            throw;
        }
        if (list.Count > 0) await MountAllAsync(list).ConfigureAwait(false);
    }

    /// <summary>Seeds <paramref name="fs"/> with the initramfs, serves it, and makes it the guest's root.</summary>
    async Task MountRootAsync(IFileSystem fs, ReadOnlyMemory<byte>? initrd, TimeSpan timeout, CancellationToken ct)
    {
        if (!await fs.ExistsAsync("/init", ct).ConfigureAwait(false))
        {
            if (initrd is not { Length: > 0 } cpio) throw new MountException("EINVAL", "root: no initramfs to seed the root file system with, and it holds no root (/init)");
            await GuestRoot.SeedAsync(fs, cpio, ct).ConfigureAwait(false);
        }
        Mount h;
        lock (_gate)
        {
            if (_mounts.ContainsKey("/")) throw new MountException("EBUSY", "root: the guest has a host root already");
            try
            {
                _server ??= new P9Server(_kernel.Vsock, _kernel.Log, _kernel.HostWork);
            }
            catch (VsockException e)
            {
                throw new MountException("EBUSY", $"cannot serve 9p on vsock port {P9.Port}: {e.Message}", e);
            }
            P9Export exp = _server.Add(fs, false, DefaultRequestTimeout, owner: 0);
            exp.Attacher = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
            h = new Mount(this, exp, "/", fs, false);
            _mounts.Add("/", h);
        }
        Watch(h);
        string script = $$"""
            set -e
            cd {{RootMountPoint}}
            mkdir -p dev proc sys run tmp
            for m in dev proc sys run; do mount --move /$m {{RootMountPoint}}/$m; done
            mkdir -p .{{OldRoot}}
            pivot_root . .{{OldRoot}}
            cd /
            set +e
            umount {{OldRoot}}/tmp 2>/dev/null
            for p in /proc/[0-9]*; do
              case $(readlink $p/cwd 2>/dev/null) in {{OldRoot}} | {{OldRoot}}/*) kill -9 ${p#/proc/} 2>/dev/null ;; esac
            done
            umount -l {{OldRoot}} 2>/dev/null
            exit 0
            """;
        GuestExecResult r;
        try
        {
            // kw9p runs as the process the host starts, not under a shell: the export takes an
            // attach only from that pid (P9Export.Attacher).
            r = await GuestRun("/bin/mkdir", ["-p", RootMountPoint], timeout, ct).ConfigureAwait(false);
            if (r.ExitCode == 0) r = await GuestRun(Kwbox, ["9p", h.Export.Name, RootMountPoint], timeout, ct, h.Export.Attacher).ConfigureAwait(false);
            if (r.ExitCode == 0) r = await GuestRun("/bin/sh", ["-c", script], timeout, ct).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            h.Export.Attacher?.TrySetResult(0);
            h.Gone();
            if (e is OperationCanceledException) throw;
            string code = (e as GuestProcessException)?.Code ?? "";
            if (_down || code is "ECONNABORTED" or "ECONNRESET") throw new MountException("ECONNABORTED", "root: the kernel exited", e);
            throw new MountException(code == "ETIMEDOUT" ? "ETIMEDOUT" : "EREMOTE", "root: " + e.Message, e);
        }
        if (r.ExitCode != 0)
        {
            h.Export.Attacher?.TrySetResult(0);
            h.Gone();
            string text = (r.Stderr.Length > 0 ? r.Stderr : r.Stdout).Trim();
            int nl = text.LastIndexOf('\n');
            throw new MountException("EREMOTE", "root: " + (nl >= 0 ? text[(nl + 1)..] : text.Length > 0 ? text : $"the pivot exited with {r.Status}"));
        }
        if (h.State == 0) h.State = 1;
    }

    /// <summary>Drops the guest's cached names, attributes and pages (of every file system), so it asks the host again.</summary>
    public async Task DropCachesAsync(CancellationToken ct)
    {
        GuestExecResult r = await GuestRun("/bin/sh", ["-c", "echo 2 > /proc/sys/vm/drop_caches"], DefaultTimeout, ct).ConfigureAwait(false);
        if (r.ExitCode != 0) throw new MountException("EREMOTE", "drop_caches: " + r.Stderr.Trim());
    }
}

/// <summary>The guest's base image as files of an <see cref="IFileSystem"/>, and copies of one.</summary>
internal static class GuestRoot
{
    /// <summary>
    /// Writes the files of <paramref name="cpio"/> (newc, the initramfs format) into
    /// <paramref name="fs"/>: directories, files and symbolic links with their modes and
    /// times. Device nodes, FIFOs and sockets are left out (devtmpfs has the devices).
    /// </summary>
    public static async Task SeedAsync(IFileSystem fs, ReadOnlyMemory<byte> cpio, CancellationToken ct)
    {
        int at = 0;
        // Hard links: the data comes with the last name of an inode; the others are written then.
        var links = new Dictionary<uint, List<string>>();
        while (at + 110 <= cpio.Length)
        {
            ReadOnlySpan<byte> h = cpio.Span.Slice(at, 110);
            if (!h[..6].SequenceEqual("070701"u8) && !h[..6].SequenceEqual("070702"u8))
                throw new InvalidDataException($"initramfs: not a cpio newc archive at offset {at}");
            uint Field(int i) => uint.Parse(Encoding.ASCII.GetString(cpio.Span.Slice(at + 6 + i * 8, 8)), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
            uint ino = Field(0), mode = Field(1), nlink = Field(4), mtime = Field(5), size = Field(6), nameSize = Field(11);
            int nameAt = at + 110;
            string name = Encoding.UTF8.GetString(cpio.Span.Slice(nameAt, (int)nameSize - 1));
            int dataAt = Align4(nameAt + (int)nameSize);
            ReadOnlyMemory<byte> data = cpio.Slice(dataAt, (int)size);
            at = Align4(dataAt + (int)size);
            if (name == "TRAILER!!!") break;
            VPath path = VPath.Parse("/" + name);
            int perm = (int)(mode & 0xFFF);
            DateTimeOffset time = DateTimeOffset.FromUnixTimeSeconds(mtime);
            switch (mode & 0xF000)
            {
                case 0x4000:
                    if (!path.IsRoot) await fs.CreateDirectoryAsync(path, true, ct).ConfigureAwait(false);
                    await fs.ChangeModeAsync(path, perm, ct).ConfigureAwait(false);
                    await fs.SetModifiedTimeAsync(path, time, ct).ConfigureAwait(false);
                    break;
                case 0x8000:
                    await Parent(fs, path, ct).ConfigureAwait(false);
                    await fs.WriteFileAsync(path, data, ct).ConfigureAwait(false);
                    await fs.ChangeModeAsync(path, perm, ct).ConfigureAwait(false);
                    await fs.SetModifiedTimeAsync(path, time, ct).ConfigureAwait(false);
                    if (nlink > 1)
                    {
                        if (!links.TryGetValue(ino, out List<string>? names)) links[ino] = names = [];
                        names.Add(path.Value);
                        if (size > 0)
                            foreach (string other in names)
                                if (other != path.Value) await fs.WriteFileAsync(other, data, ct).ConfigureAwait(false);
                    }
                    break;
                case 0xA000:
                    await Parent(fs, path, ct).ConfigureAwait(false);
                    if (await fs.ExistsAsync(path, ct).ConfigureAwait(false) || await IsLink(fs, path, ct).ConfigureAwait(false))
                        await fs.RemoveAsync(path, false, ct).ConfigureAwait(false);
                    await fs.CreateSymlinkAsync(Encoding.UTF8.GetString(data.Span), path, ct).ConfigureAwait(false);
                    break;
                default:
                    break; // a device node, FIFO or socket
            }
        }
    }

    static int Align4(int n) => (n + 3) & ~3;

    static async ValueTask Parent(IFileSystem fs, VPath path, CancellationToken ct)
    {
        if (path.Parent is { } p && !p.IsRoot && !await fs.ExistsAsync(p, ct).ConfigureAwait(false)) await fs.CreateDirectoryAsync(p, true, ct).ConfigureAwait(false);
    }

    static async ValueTask<bool> IsLink(IFileSystem fs, VPath path, CancellationToken ct)
    {
        try
        {
            return (await fs.StatLinkAsync(path, ct).ConfigureAwait(false)).IsSymlink;
        }
        catch (FileSystemException)
        {
            return false;
        }
    }

    /// <summary>
    /// A copy of <paramref name="from"/> in a new <see cref="InMemoryFileSystem"/> with its limits:
    /// directories, files and links, with modes and times. Synchronous over the file system's
    /// calls: it runs at the snapshot point, where nothing may wait on the guest.
    /// </summary>
    public static InMemoryFileSystem Copy(IFileSystem from)
    {
        var to = new InMemoryFileSystem(from.Limits);
        CopyDir(from, to, VPath.Root, 0);
        return to;
    }

    static T Sync<T>(ValueTask<T> t) => t.IsCompletedSuccessfully ? t.Result : t.AsTask().GetAwaiter().GetResult();

    static void Sync(ValueTask t)
    {
        if (!t.IsCompletedSuccessfully) t.AsTask().GetAwaiter().GetResult();
    }

    /// <summary>How deep a seeded tree may go: the walk recurses, and must not exhaust a host stack.</summary>
    const int MaxCopyDepth = 256;

    static void CopyDir(IFileSystem from, IFileSystem to, VPath dir, int depth)
    {
        if (depth > MaxCopyDepth) throw new InvalidOperationException($"the root file system nests deeper than {MaxCopyDepth} directories at {dir.Value}");
        FileMetadata dm = Sync(from.StatAsync(dir));
        foreach (DirectoryEntry e in Sync(from.ReadDirectoryAsync(dir)))
        {
            VPath p = dir.Join(e.Name);
            FileMetadata m = Sync(from.StatLinkAsync(p));
            switch (m.Type)
            {
                case FileType.Directory:
                    Sync(to.CreateDirectoryAsync(p, true));
                    CopyDir(from, to, p, depth + 1);
                    break;
                case FileType.Symlink:
                    if (Sync(to.ExistsAsync(p))) Sync(to.RemoveAsync(p, true));
                    Sync(to.CreateSymlinkAsync(Sync(from.ReadSymlinkAsync(p)), p));
                    break;
                case FileType.File:
                    Sync(to.WriteFileAsync(p, Sync(from.ReadFileAsync(p))));
                    Sync(to.ChangeModeAsync(p, m.Mode));
                    Sync(to.SetModifiedTimeAsync(p, m.ModifiedAt));
                    break;
                default:
                    break;
            }
        }
        Sync(to.ChangeModeAsync(dir, dm.Mode));
        Sync(to.SetModifiedTimeAsync(dir, dm.ModifiedAt));
    }
}
