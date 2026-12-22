// Port of js/core/wasi.ts: the WASI preview 1 subset the kernel imports
// (arch/wasm/kernel/wasi.c). Clocks, randomness, the console, idle, yield,
// exit, the command line and the initrd. Preview 1 is a wasm32 ABI:
// pointers and sizes are u32.
//
// The JavaScript host suspends the kernel's stack (JSPI) in poll_oneoff,
// sched_yield and proc_exit so that the event loop runs. A .NET host has no
// event loop to give the thread to: poll_oneoff blocks the kernel's thread
// until the deadline or a wake(), sched_yield yields the OS thread, and
// proc_exit unwinds the stack (StackDroppedException).
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Wacs.Core.Runtime;

namespace Computerwelt.Unkernel;

internal sealed class WasiHost
{
    // WASI errno values.
    public const int Success = 0;
    public const int ErrAgain = 6;
    public const int ErrBadf = 8;
    public const int ErrFault = 21;
    public const int ErrInval = 28;
    public const int ErrNoent = 44;
    public const int ErrNotdir = 54;
    public const int ErrRofs = 69;

    const int ClockRealtime = 0;
    const int ClockThreadCputime = 3;
    const int EventtypeClock = 0;
    const int EventtypeFdRead = 1;
    const int EventtypeFdWrite = 2;
    const int SubclockAbstime = 1;
    const int FiletypeCharacterDevice = 2;
    const int FiletypeDirectory = 3;
    const int FiletypeRegularFile = 4;
    const int OflagsCreat = 1;
    const int OflagsDirectory = 2;
    const int OflagsTrunc = 8;

    /// <summary>proc_exit's code for a kernel panic.</summary>
    public const int ExitPanic = 253;

    readonly Kernel _k;
    readonly byte[][] _args;
    readonly Dictionary<int, Fd> _fds = [];
    readonly StringBuilder _stderr = new();
    static readonly long s_epochTicks = Stopwatch.GetTimestamp();

    /// <summary>Added to the host's monotonic clock (a restored snapshot carries its clock on).</summary>
    public double MonoOffsetMs;

    abstract class Fd;
    sealed class StdioFd(int which) : Fd { public readonly int Which = which; }
    sealed class DirFd(byte[] name, Dictionary<string, ReadOnlyMemory<byte>> files) : Fd
    {
        public readonly byte[] Name = name;
        public readonly Dictionary<string, ReadOnlyMemory<byte>> Files = files;
    }
    sealed class FileFd(ReadOnlyMemory<byte> data) : Fd
    {
        public readonly ReadOnlyMemory<byte> Data = data;
        public int Pos;
    }

    public WasiHost(Kernel k, IReadOnlyList<string> args, Dictionary<string, ReadOnlyMemory<byte>> files)
    {
        _k = k;
        _args = new byte[args.Count][];
        for (int i = 0; i < args.Count; i++) _args[i] = Encoding.UTF8.GetBytes(args[i] + "\0");
        _fds[0] = new StdioFd(0);
        _fds[1] = new StdioFd(1);
        _fds[2] = new StdioFd(2);
        _fds[3] = new DirFd("/"u8.ToArray(), files);
    }

    GuestMemory M => _k.Memory;

    /// <summary>The kernel's last stderr output (the panic text), at most 4 KiB.</summary>
    public string Stderr
    {
        get
        {
            lock (_stderr) return _stderr.ToString();
        }
    }

    public double MonotonicMs => Stopwatch.GetElapsedTime(s_epochTicks).TotalMilliseconds + MonoOffsetMs;

    long ClockNs(int id) => id == ClockRealtime
        ? (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) * 100
        : (long)Math.Round(MonotonicMs * 1e6);

    public void AppendStderr(ReadOnlySpan<byte> bytes)
    {
        lock (_stderr)
        {
            _stderr.Append(Encoding.UTF8.GetString(bytes));
            if (_stderr.Length > 4096) _stderr.Remove(0, _stderr.Length - 4096);
        }
    }

    /// <summary>proc_exit: 253 is a panic, anything else an orderly halt.</summary>
    public void Exit(int code)
    {
        if (code == ExitPanic)
        {
            string msg = Stderr.Trim();
            _k.Log($"[host] kernel panic: {msg}");
            _k.Exit(new ExitResult(code, "panic: " + msg, ExitKind.Panic));
        }
        else
        {
            _k.Exit(new ExitResult(code, "halt", ExitKind.Halt));
        }
    }

    public void Register(HostImports imports)
    {
        const string W = "wasi_snapshot_preview1";
        imports.Add(W, "args_sizes_get", (a, r) =>
        {
            uint count = (uint)a[0].Data.Int32, bytes = (uint)a[1].Data.Int32;
            if (!InMemory(count, 4) || !InMemory(bytes, 4))
            {
                r[0] = new Value(ErrFault);
                return;
            }
            M.SetU32(count, (uint)_args.Length);
            M.SetU32(bytes, (uint)_args.Sum(arg => arg.Length));
            r[0] = new Value(Success);
        });
        imports.Add(W, "args_get", (a, r) =>
        {
            uint argv = (uint)a[0].Data.Int32, buf = (uint)a[1].Data.Int32;
            if (!InMemory(argv, 4L * _args.Length) || !InMemory(buf, _args.Sum(arg => (long)arg.Length)))
            {
                r[0] = new Value(ErrFault);
                return;
            }
            for (int i = 0; i < _args.Length; i++)
            {
                M.SetU32(argv + 4 * i, buf);
                _args[i].CopyTo(M.Span(buf, _args[i].Length));
                buf += (uint)_args[i].Length;
            }
            r[0] = new Value(Success);
        });
        imports.Add(W, "clock_time_get", (a, r) =>
        {
            int id = a[0].Data.Int32;
            uint time = (uint)a[2].Data.Int32;
            if (id > ClockThreadCputime && id != ClockRealtime)
            {
                r[0] = new Value(ErrInval);
                return;
            }
            if (id != ClockRealtime) _k.Poll();
            M.SetU64(time, (ulong)ClockNs(id));
            r[0] = new Value(Success);
        });
        imports.Add(W, "random_get", (a, r) =>
        {
            RandomNumberGenerator.Fill(M.Span((uint)a[0].Data.Int32, a[1].Data.Int32));
            r[0] = new Value(Success);
        });
        imports.Add(W, "fd_write", (a, r) => r[0] = new Value(FdWrite(a[0].Data.Int32, (uint)a[1].Data.Int32, a[2].Data.Int32, (uint)a[3].Data.Int32)));
        imports.Add(W, "fd_read", (a, r) => r[0] = new Value(FdRead(a[0].Data.Int32, (uint)a[1].Data.Int32, a[2].Data.Int32, (uint)a[3].Data.Int32)));
        imports.Add(W, "fd_close", (a, r) =>
        {
            int fd = a[0].Data.Int32;
            if (!_fds.TryGetValue(fd, out Fd? f) || f is not FileFd)
            {
                r[0] = new Value(ErrBadf);
                return;
            }
            _fds.Remove(fd);
            r[0] = new Value(Success);
        });
        imports.Add(W, "fd_filestat_get", (a, r) =>
        {
            if (!_fds.TryGetValue(a[0].Data.Int32, out Fd? f))
            {
                r[0] = new Value(ErrBadf);
                return;
            }
            uint buf = (uint)a[1].Data.Int32;
            if (!InMemory(buf, 64))
            {
                r[0] = new Value(ErrFault);
                return;
            }
            M.Span(buf, 64).Clear();
            M.Span(buf + 16, 1)[0] = f switch { FileFd => FiletypeRegularFile, DirFd => FiletypeDirectory, _ => FiletypeCharacterDevice };
            M.SetU64(buf + 24, 1);
            if (f is FileFd file) M.SetU64(buf + 32, (ulong)file.Data.Length);
            r[0] = new Value(Success);
        });
        imports.Add(W, "fd_prestat_get", (a, r) =>
        {
            if (!_fds.TryGetValue(a[0].Data.Int32, out Fd? f) || f is not DirFd dir)
            {
                r[0] = new Value(ErrBadf);
                return;
            }
            uint buf = (uint)a[1].Data.Int32;
            if (!InMemory(buf, 8))
            {
                r[0] = new Value(ErrFault);
                return;
            }
            M.SetU32(buf, 0);
            M.SetU32(buf + 4, (uint)dir.Name.Length);
            r[0] = new Value(Success);
        });
        imports.Add(W, "fd_prestat_dir_name", (a, r) =>
        {
            if (!_fds.TryGetValue(a[0].Data.Int32, out Fd? f) || f is not DirFd dir)
            {
                r[0] = new Value(ErrBadf);
                return;
            }
            int len = Math.Min(a[2].Data.Int32, dir.Name.Length);
            dir.Name.AsSpan(0, len).CopyTo(M.Span((uint)a[1].Data.Int32, len));
            r[0] = new Value(Success);
        });
        imports.Add(W, "path_open", (a, r) => r[0] = new Value(PathOpen(a[0].Data.Int32, (uint)a[2].Data.Int32, a[3].Data.Int32, a[4].Data.Int32, (uint)a[8].Data.Int32)));
        imports.Add(W, "poll_oneoff", (a, r) => r[0] = new Value(PollOneoff((uint)a[0].Data.Int32, (uint)a[1].Data.Int32, a[2].Data.Int32, (uint)a[3].Data.Int32)));
        imports.Add(W, "sched_yield", (a, r) =>
        {
            _k.ThrowIfExited();
            Interlocked.Increment(ref _k.Stats.Yields);
            _k.Yield();
            _k.ThrowIfExited();
            r[0] = new Value(Success);
        });
        imports.Add(W, "proc_exit", (a, r) =>
        {
            Exit(a[0].Data.Int32);
            throw new StackDroppedException();
        });
    }

    int FdWrite(int fd, uint iovs, int n, uint nwritten)
    {
        if (!_fds.TryGetValue(fd, out Fd? f) || f is not StdioFd { Which: 1 or 2 } stdio) return ErrBadf;
        int total = 0;
        for (int i = 0; i < n; i++)
        {
            uint p = M.U32(iovs + 8 * i), len = M.U32(iovs + 8 * i + 4);
            if (len == 0) continue;
            var bytes = M.Span(p, (int)len);
            if (stdio.Which == 1) _k.ConsoleWrite(bytes);
            else AppendStderr(bytes);
            total += (int)len;
        }
        M.SetU32(nwritten, (uint)total);
        return Success;
    }

    int FdRead(int fd, uint iovs, int n, uint nread)
    {
        if (!_fds.TryGetValue(fd, out Fd? f)) return ErrBadf;
        int total = 0;
        if (f is StdioFd { Which: 0 })
        {
            for (int i = 0; i < n; i++)
            {
                uint p = M.U32(iovs + 8 * i), len = M.U32(iovs + 8 * i + 4);
                int got = _k.Console.ReadInput(M.Span(p, (int)len));
                total += got;
                if (got < len) break;
            }
            if (total == 0 && n > 0) return ErrAgain;
        }
        else if (f is FileFd file)
        {
            for (int i = 0; i < n; i++)
            {
                uint p = M.U32(iovs + 8 * i), len = M.U32(iovs + 8 * i + 4);
                int take = (int)Math.Min(len, file.Data.Length - file.Pos);
                file.Data.Span.Slice(file.Pos, take).CopyTo(M.Span(p, take));
                file.Pos += take;
                total += take;
                if (take < len) break;
            }
        }
        else
        {
            return ErrBadf;
        }
        M.SetU32(nread, (uint)total);
        return Success;
    }

    int PathOpen(int dirfd, uint path, int pathLen, int oflags, uint opened)
    {
        if (!_fds.TryGetValue(dirfd, out Fd? d)) return ErrBadf;
        if (d is not DirFd dir) return ErrNotdir;
        if ((oflags & (OflagsCreat | OflagsTrunc)) != 0) return ErrRofs;
        string name = Encoding.UTF8.GetString(M.Span(path, pathLen));
        while (name.StartsWith("./", StringComparison.Ordinal) || name.StartsWith('/')) name = name[(name[0] == '.' ? 2 : 1)..];
        if (!dir.Files.TryGetValue(name, out var data)) return ErrNoent;
        if ((oflags & OflagsDirectory) != 0) return ErrNotdir;
        int fd = 4;
        while (_fds.ContainsKey(fd)) fd++;
        _fds[fd] = new FileFd(data);
        M.SetU32(opened, (uint)fd);
        return Success;
    }

    struct Subscription
    {
        public ulong Userdata;
        public byte Tag;
        public int Clock;
        public long Deadline;
        public int Fd;
    }

    int ReadSubscriptions(uint inp, int n, Span<Subscription> subs)
    {
        for (int i = 0; i < n; i++)
        {
            uint b = inp + 48u * (uint)i;
            ref Subscription s = ref subs[i];
            s.Userdata = M.U64(b);
            s.Tag = M.Span(b + 8, 1)[0];
            if (s.Tag == EventtypeClock)
            {
                s.Clock = (int)M.U32(b + 16);
                long timeout = (long)M.U64(b + 24);
                bool abs = (M.U16(b + 40) & SubclockAbstime) != 0;
                s.Deadline = abs ? timeout : ClockNs(s.Clock) + timeout;
            }
            else
            {
                s.Fd = (int)M.U32(b + 16);
            }
        }
        return n;
    }

    /// <summary>The ready events of <paramref name="subs"/>, written at <paramref name="out"/>; their count.</summary>
    int WriteReady(ReadOnlySpan<Subscription> subs, uint @out, bool write)
    {
        int count = 0;
        foreach (ref readonly Subscription s in subs)
        {
            ushort error = 0;
            ulong nbytes = 0;
            if (s.Tag == EventtypeClock)
            {
                if (ClockNs(s.Clock) < s.Deadline) continue;
            }
            else if (!_fds.TryGetValue(s.Fd, out Fd? f) || f is DirFd)
            {
                error = ErrBadf;
            }
            else if (s.Tag == EventtypeFdRead)
            {
                if (f is StdioFd { Which: 0 })
                {
                    int q = _k.Console.InputQueued;
                    if (q == 0) continue;
                    nbytes = (ulong)q;
                }
                else if (f is FileFd file)
                {
                    nbytes = (ulong)(file.Data.Length - file.Pos);
                }
                else
                {
                    error = ErrBadf;
                }
            }
            else if (s.Tag != EventtypeFdWrite || f is StdioFd { Which: 0 })
            {
                error = ErrBadf;
            }
            if (write)
            {
                uint b = @out + 32u * (uint)count;
                M.Span(b, 32).Clear();
                M.SetU64(b, s.Userdata);
                M.SetU16(b + 8, error);
                M.Span(b + 10, 1)[0] = s.Tag;
                M.SetU64(b + 16, nbytes);
            }
            count++;
        }
        return count;
    }

    /// <summary><paramref name="length"/> bytes at <paramref name="address"/> lie in guest memory, and their 32-bit addresses do not wrap.</summary>
    bool InMemory(uint address, long length) => length >= 0 && address + length <= Math.Min(M.Length, 1L << 32);

    int PollOneoff(uint inp, uint @out, int nsubs, uint nevents)
    {
        _k.ThrowIfExited();
        if (nsubs <= 0) return ErrInval;
        // nsubs is the kernel's: the subscriptions (48 bytes each) and the events (32 each) must be in
        // memory before anything is allocated for them, so a count past it is EFAULT, not an allocation
        // of the kernel's choosing.
        if (!InMemory(inp, 48L * nsubs) || !InMemory(@out, 32L * nsubs) || !InMemory(nevents, 4)) return ErrFault;
        Span<Subscription> subs = nsubs <= 8 ? stackalloc Subscription[nsubs] : new Subscription[nsubs];
        ReadSubscriptions(inp, nsubs, subs);
        // The idle wait: reset the wake signal before looking, so that a
        // wake() between the look and the wait is not lost.
        _k.ArmIdle();
        int ready = WriteReady(subs, @out, write: false);
        if (ready > 0)
        {
            M.SetU32(nevents, (uint)WriteReady(subs, @out, write: true));
            return Success;
        }
        Interlocked.Increment(ref _k.Stats.Idles);
        long wait = long.MaxValue;
        foreach (ref readonly Subscription s in subs)
        {
            if (s.Tag == EventtypeClock) wait = Math.Min(wait, s.Deadline - ClockNs(s.Clock));
        }
        long idleStart = Stopwatch.GetTimestamp();
        // SMP: an IPI from another CPU (wasm_host_irqs is not 0) ends the wait
        // too; its sender notifies, which wakes this one (watchIrqWord).
        if (!_k.IrqPending) _k.IdleWait(wait == long.MaxValue ? Timeout.InfiniteTimeSpan : TimeSpan.FromTicks(Math.Max(0, wait / 100)));
        Interlocked.Add(ref _k.Stats.IdleTicks, Stopwatch.GetTimestamp() - idleStart);
        _k.ThrowIfExited();
        M.SetU32(nevents, (uint)WriteReady(subs, @out, write: true));
        return Success;
    }
}
