// Port of the pipes half of js/core/tty.ts: the host's client of kwtty
// (guest/kwbox tty serve, vsock port 1022), which runs a program in the guest
// and carries its stdin, stdout, stderr and exit status as frames:
//   u8 type, u8 flags (bit 0 CRITICAL), u16 len (LE), payload.
// What is ported: OPEN with TERM/ENV/ARG/CWD/PIPES/USER, DATA, STDERR, EOF,
// SIGNAL, EXIT and ERROR, and exec() (run to completion, collect output). The
// pty sessions (RESIZE, DETACH/ATTACH), CONNECT and the default-user probe
// of distro images are not: the base shell's programs run as root.
using System.Buffers.Binary;
using System.Text;

namespace Computerwelt.Unkernel;

/// <summary>A kwtty failure: the errno-style code tty.ts gives (EREMOTE, ETIMEDOUT, ECONNRESET, ENOBUFS, EPROTO, EPIPE, ABORTED).</summary>
public sealed class GuestProcessException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The errno name.</summary>
    public string Code { get; } = code;
}

/// <summary>What <see cref="Kernel.ExecAsync(string, IReadOnlyList{string}?, GuestExecOptions?, CancellationToken)"/> takes.</summary>
public sealed record GuestExecOptions
{
    /// <summary>The working directory. Default the user's home.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Environment variables added to the user's.</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>The guest user, a name or a uid. Default the guest's default user (root on the base shell).</summary>
    public string? User { get; init; }

    /// <summary>Bytes for stdin; stdin then ends.</summary>
    public ReadOnlyMemory<byte> Input { get; init; }

    /// <summary>The most bytes of stdout (and of stderr) kept; past it the program gets SIGKILL and the exec fails with ENOBUFS. Default 64 MiB.</summary>
    public int MaxBuffer { get; init; } = 64 << 20;

    /// <summary>
    /// Past <see cref="MaxBuffer"/>, keep the first bytes and let the program
    /// run on (the result says it was cut short) rather than kill it. As the
    /// shell's MaxOutputBytes does.
    /// </summary>
    public bool TruncateOutput { get; init; }

    /// <summary>How long to wait for the guest's server (it is up shortly after boot) and the program's start. Default 30 s.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The longest the program may run; past it, SIGKILL and an ETIMEDOUT failure. Default none.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>Called with each chunk of stdout as it arrives (it is collected as well).</summary>
    public Action<ReadOnlyMemory<byte>>? OnStdout { get; init; }

    /// <summary>Called with each chunk of stderr as it arrives (it is collected as well).</summary>
    public Action<ReadOnlyMemory<byte>>? OnStderr { get; init; }

    /// <summary>The guest server's vsock port. Default 1022.</summary>
    public uint Port { get; init; } = Kwtty.Port;
}

/// <summary>How a guest program ended, and what it printed.</summary>
public sealed record GuestExecResult(byte[] StdoutBytes, byte[] StderrBytes, int? ExitCode, int? Signal, bool CoreDumped, int Pid)
{
    /// <summary>stdout went over the limit and was cut short (<see cref="GuestExecOptions.TruncateOutput"/>).</summary>
    public bool StdoutTruncated { get; init; }

    /// <summary>stderr went over the limit and was cut short.</summary>
    public bool StderrTruncated { get; init; }

    /// <summary>The shell's view of the status: the exit code, or 128 + the signal.</summary>
    public int Status => ExitCode ?? 128 + (Signal ?? 0);

    /// <summary>stdout, as UTF-8.</summary>
    public string Stdout => Encoding.UTF8.GetString(StdoutBytes);

    /// <summary>stderr, as UTF-8.</summary>
    public string Stderr => Encoding.UTF8.GetString(StderrBytes);

    /// <summary>The signal's name (KILL, TERM, ...), when a signal ended it.</summary>
    public string? SignalName => Signal is int s && s >= 1 && s <= Kwtty.Signals.Length ? Kwtty.Signals[s - 1] : null;
}

/// <summary>The kwtty protocol and its exec client.</summary>
public static class Kwtty
{
    /// <summary>The guest server's vsock port.</summary>
    public const uint Port = 1022;
    internal const ushort Version = 1;
    internal const int MaxWrite = 4096;
    internal const int HeaderSize = 4;
    internal const int MaxPayload = 0xffff;
    internal const byte FlagCritical = 1;
    internal const byte OptCritical = 0x80;
    internal const byte Open = 1, Data = 2, Resize = 3, SignalFrame = 6, Eof = 7;
    internal const byte Opened = 1, Exit = 4, Error = 5, Stderr = 8;
    internal const byte OptTerm = 1, OptEnv = 2, OptArg = 3, OptCwd = 4, OptPipes = 5, OptConnect = 6, OptUser = 7;
    const int OpenedSize = 14;
    const int RetryMs = 100;

    /// <summary>Signal names by number - 1, as kwtty takes them.</summary>
    public static readonly string[] Signals = ["HUP", "INT", "QUIT", "ILL", "TRAP", "ABRT", "BUS", "FPE", "KILL", "USR1", "SEGV", "USR2", "PIPE", "ALRM", "TERM",
        "CHLD", "CONT", "STOP", "TSTP", "TTIN", "TTOU", "URG", "XCPU", "XFSZ", "VTALRM", "PROF", "WINCH", "IO", "PWR", "SYS"];

    internal static byte[] Frame(byte type, ReadOnlySpan<byte> payload, byte flags = 0)
    {
        if (payload.Length > MaxPayload) throw new ArgumentException($"kwtty: a frame payload of {payload.Length} bytes (at most {MaxPayload})");
        var f = new byte[HeaderSize + payload.Length];
        f[0] = type;
        f[1] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(2), (ushort)payload.Length);
        payload.CopyTo(f.AsSpan(HeaderSize));
        return f;
    }

    /// <summary>OPEN's payload for a program on pipes (encodeTtyOpen with <c>pipes</c>, cols = rows = 0).</summary>
    internal static byte[] EncodeOpen(string file, IReadOnlyList<string> args, GuestExecOptions o)
    {
        var b = new MemoryStream();
        Span<byte> head = stackalloc byte[10];
        head.Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(head, Version);
        b.Write(head);
        void Opt(byte tag, ReadOnlySpan<byte> value)
        {
            b.WriteByte(tag);
            b.WriteByte((byte)(value.Length & 0xff));
            b.WriteByte((byte)(value.Length >> 8));
            b.Write(value);
        }
        if (o.Environment is not null)
            foreach ((string k, string v) in o.Environment)
            {
                if (k.Length == 0 || k.Contains('=') || k.Contains('\0') || v.Contains('\0'))
                    throw new ArgumentException($"kwtty: environment variable \"{k}\": a name must be non-empty without \"=\", and neither may contain NUL");
                byte[] kv = Encoding.UTF8.GetBytes(k + "=" + v);
                if (kv.Length > MaxPayload) throw new ArgumentException($"kwtty: environment variable {k} is too long");
                Opt(OptEnv, kv);
            }
        if (file.Length == 0) throw new ArgumentException("kwtty: the program name is empty");
        Opt(OptArg | OptCritical, Encoding.UTF8.GetBytes(Check(file, "argument")));
        foreach (string a in args) Opt(OptArg | OptCritical, Encoding.UTF8.GetBytes(Check(a, "argument")));
        if (o.WorkingDirectory is not null)
        {
            if (o.WorkingDirectory.Length == 0) throw new ArgumentException("kwtty: cwd is empty");
            Opt(OptCwd | OptCritical, Encoding.UTF8.GetBytes(Check(o.WorkingDirectory, "cwd")));
        }
        Opt(OptPipes | OptCritical, default);
        string u = o.User ?? "";
        if (u.Length > 64 || u.Contains(':') || u.Contains('\n') || u.Contains('\0') || (o.User is not null && u.Length == 0))
            throw new ArgumentException($"kwtty: user \"{o.User}\" is not a uid or a name of 1 to 64 characters without \":\", newline or NUL");
        // A guest from before USER runs every session as root: it may ignore a request for root or for its default.
        Opt((byte)(OptUser | (u is "" or "root" or "0" ? 0 : OptCritical)), Encoding.UTF8.GetBytes(u));
        if (b.Length > MaxPayload) throw new ArgumentException($"kwtty: the OPEN frame would be {b.Length} bytes (at most {MaxPayload}); pass less environment");
        return b.ToArray();
    }

    static string Check(string s, string what) =>
        s.Contains('\0') ? throw new ArgumentException($"kwtty: {what} \"{s}\" contains NUL") : s;

    /// <summary>Splits a byte stream into frames, however it is chunked.</summary>
    internal sealed class FrameParser
    {
        byte[] _buf = new byte[8192];
        int _start, _end;

        public void Push(ReadOnlySpan<byte> data)
        {
            if (_end + data.Length > _buf.Length)
            {
                int live = _end - _start;
                if (live + data.Length > _buf.Length) Array.Resize(ref _buf, Math.Max(_buf.Length * 2, live + data.Length));
                Buffer.BlockCopy(_buf, _start, _buf, 0, live);
                _start = 0;
                _end = live;
                if (_end + data.Length > _buf.Length)
                {
                    var nb = new byte[Math.Max(_buf.Length * 2, _end + data.Length)];
                    Buffer.BlockCopy(_buf, 0, nb, 0, _end);
                    _buf = nb;
                }
            }
            data.CopyTo(_buf.AsSpan(_end));
            _end += data.Length;
        }

        /// <summary>The next whole frame; its payload is valid until the next <see cref="Push"/>.</summary>
        public bool Next(out byte type, out byte flags, out ReadOnlyMemory<byte> payload)
        {
            type = flags = 0;
            payload = default;
            if (_end - _start < HeaderSize) return false;
            int n = BinaryPrimitives.ReadUInt16LittleEndian(_buf.AsSpan(_start + 2));
            if (_end - _start < HeaderSize + n) return false;
            type = _buf[_start];
            flags = _buf[_start + 1];
            payload = _buf.AsMemory(_start + HeaderSize, n);
            _start += HeaderSize + n;
            if (_start == _end) _start = _end = 0;
            return true;
        }
    }

    /// <summary>
    /// What a program printed: chunks that never move, joined once at the
    /// end (a MemoryStream doubles and copies, which for 16 MB of output is
    /// 64 MB of large-object allocations).
    /// </summary>
    sealed class OutputBuffer
    {
        const int ChunkSize = 1 << 20;
        readonly List<byte[]> _full = [];
        byte[] _cur = [];
        int _at;

        public long Length { get; private set; }

        public void Write(ReadOnlySpan<byte> data)
        {
            while (!data.IsEmpty)
            {
                if (_at == _cur.Length)
                {
                    if (_cur.Length > 0) _full.Add(_cur);
                    _cur = new byte[Length == 0 ? Math.Max(data.Length, 4096) : ChunkSize];
                    _at = 0;
                }
                int n = Math.Min(data.Length, _cur.Length - _at);
                data[..n].CopyTo(_cur.AsSpan(_at));
                _at += n;
                Length += n;
                data = data[n..];
            }
        }

        public byte[] ToArray()
        {
            var all = new byte[Length];
            int at = 0;
            foreach (byte[] c in _full)
            {
                c.CopyTo(all, at);
                at += c.Length;
            }
            _cur.AsSpan(0, _at).CopyTo(all.AsSpan(at));
            return all;
        }
    }

    /// <summary>Connects to the guest server, retrying while it is not listening yet (still booting).</summary>
    static async Task<VsockConnection> ConnectRetry(VsockHost vsock, uint port, DateTime deadline, CancellationToken ct)
    {
        // kwtty serve knocks on the host's `port` once it listens: try again
        // then rather than at the next retry. A knock during an attempt counts.
        TaskCompletionSource knocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using IDisposable knocks = vsock.OnKnock(port, () => Volatile.Read(ref knocked).TrySetResult());
        for (;;)
        {
            ct.ThrowIfCancellationRequested();
            TimeSpan left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) throw TimedOut(port);
            Volatile.Write(ref knocked, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            Task knock = knocked.Task;
            try
            {
                return await vsock.ConnectAsync(port, left, ct).ConfigureAwait(false);
            }
            catch (VsockException e) when (e.Code == "ECONNREFUSED")
            {
                // The guest server is not listening yet (still booting, or respawning).
                TimeSpan wait = TimeSpan.FromMilliseconds(Math.Min(RetryMs, (deadline - DateTime.UtcNow).TotalMilliseconds));
                if (wait > TimeSpan.Zero && !knock.IsCompleted)
                    await Task.WhenAny(knock, Task.Delay(wait, ct)).ConfigureAwait(false);
            }
            catch (VsockException e) when (e.Code == "ETIMEDOUT")
            {
                throw TimedOut(port);
            }
            catch (VsockException e) when (e.Code == "ECONNABORTED")
            {
                throw new GuestProcessException("ECONNABORTED", "kwtty: the kernel exited", e);
            }
        }
    }

    static GuestProcessException TimedOut(uint port) =>
        new("ETIMEDOUT", $"kwtty: no terminal server on vsock port {port} in time (is \"kwbox tty serve\" running in the guest?)");

    /// <summary>
    /// Runs <paramref name="file"/> with <paramref name="args"/> on pipes,
    /// feeds it the input, and returns what it printed and how it ended.
    /// </summary>
    public static async Task<GuestExecResult> ExecAsync(VsockHost vsock, string file, IReadOnlyList<string>? args = null, GuestExecOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new GuestExecOptions();
        byte[] open = Frame(Open, EncodeOpen(file, args ?? [], options));
        DateTime deadline = DateTime.UtcNow + options.ConnectTimeout;
        VsockConnection conn = await ConnectRetry(vsock, options.Port, deadline, cancellationToken).ConfigureAwait(false);
        var parser = new FrameParser();
        var buf = new byte[64 * 1024];
        try
        {
            _ = conn.Write(open);
            int pid;
            using (var openCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                openCts.CancelAfter(Max(deadline - DateTime.UtcNow, TimeSpan.FromMilliseconds(1)));
                try
                {
                    pid = await ReadOpened(conn, parser, buf, openCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw TimedOut(options.Port);
                }
            }
            _ = FeedAsync(conn, options.Input);
            return await Collect(conn, parser, buf, pid, options, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            conn.Reset();
            throw;
        }
    }

    static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    static async Task<int> ReadOpened(VsockConnection conn, FrameParser parser, byte[] buf, CancellationToken ct)
    {
        for (;;)
        {
            while (parser.Next(out byte type, out byte flags, out ReadOnlyMemory<byte> p))
            {
                if (type == Opened)
                {
                    if (p.Length < OpenedSize) throw new GuestProcessException("EPROTO", $"kwtty: an OPENED frame of {p.Length} bytes");
                    ushort version = BinaryPrimitives.ReadUInt16LittleEndian(p.Span);
                    if (version is < 1 or > Version) throw new GuestProcessException("EPROTO", $"kwtty: the guest chose version {version} (this client speaks 1 to {Version})");
                    return (int)BinaryPrimitives.ReadUInt32LittleEndian(p.Span[6..]);
                }
                if (type == Error) throw new GuestProcessException("EREMOTE", "kwtty: " + Encoding.UTF8.GetString(p.Span));
                if (type is Data or Exit || (flags & FlagCritical) != 0)
                    throw new GuestProcessException("EPROTO", $"kwtty: frame type {type} before OPENED");
            }
            int n;
            try
            {
                n = await conn.ReadAsync(buf, ct).ConfigureAwait(false);
            }
            catch (VsockException e)
            {
                throw new GuestProcessException("ECONNRESET", "kwtty: the connection was reset before OPENED", e);
            }
            if (n == 0) throw new GuestProcessException("ECONNRESET", "kwtty: the guest closed the connection before OPENED");
            parser.Push(buf.AsSpan(0, n));
        }
    }

    /// <summary>
    /// stdin: DATA frames of at most 4096 bytes, then EOF, all queued at once
    /// as tty.ts's sendData does (the guest's credit paces them). A failure
    /// means the program ended first (EPIPE).
    /// </summary>
    static async Task FeedAsync(VsockConnection conn, ReadOnlyMemory<byte> input)
    {
        Task last = Task.CompletedTask;
        for (int i = 0; i < input.Length; i += MaxWrite)
        {
            last = conn.Write(Frame(Data, input.Span.Slice(i, Math.Min(MaxWrite, input.Length - i))));
            if (last.IsFaulted) break;
        }
        if (!last.IsFaulted) last = conn.Write(Frame(Eof, default));
        // The frames go out in order and fail together: the last one's end is all of theirs.
        try
        {
            await last.ConfigureAwait(false);
        }
        catch (VsockException)
        {
        }
    }

    static async Task<GuestExecResult> Collect(VsockConnection conn, FrameParser parser, byte[] buf, int pid, GuestExecOptions o, CancellationToken ct)
    {
        var stdout = new OutputBuffer();
        var stderr = new OutputBuffer();
        bool outCut = false, errCut = false;
        GuestProcessException? failure = null;
        void Kill()
        {
            _ = conn.Write(Frame(SignalFrame, "KILL"u8, FlagCritical)).ContinueWith(static _ => { }, TaskScheduler.Default);
        }
        void Fail(GuestProcessException e)
        {
            if (failure is not null) return;
            failure = e;
            Kill();
        }
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (o.Timeout is TimeSpan t) runCts.CancelAfter(t);
        using CancellationTokenRegistration reg = runCts.Token.Register(() =>
            Fail(ct.IsCancellationRequested
                ? new GuestProcessException("ABORTED", "kwtty: exec() was aborted; the program got SIGKILL")
                : new GuestProcessException("ETIMEDOUT", $"kwtty: the program ran past its timeout ({o.Timeout}); it got SIGKILL")));
        try
        {
            for (;;)
            {
                while (parser.Next(out byte type, out byte flags, out ReadOnlyMemory<byte> p))
                {
                    switch (type)
                    {
                        case Data:
                        case Stderr:
                        {
                            OutputBuffer dst = type == Data ? stdout : stderr;
                            if (failure is not null || p.IsEmpty) break;
                            if (dst.Length + p.Length > o.MaxBuffer && o.TruncateOutput)
                            {
                                int room = (int)Math.Max(0, o.MaxBuffer - dst.Length);
                                if (room > 0) dst.Write(p.Span[..room]);
                                if (type == Data) outCut = true;
                                else errCut = true;
                                break;
                            }
                            if (dst.Length + p.Length > o.MaxBuffer)
                            {
                                Fail(new GuestProcessException("ENOBUFS", $"kwtty: {(type == Data ? "stdout" : "stderr")} went over MaxBuffer ({o.MaxBuffer} bytes); the program got SIGKILL"));
                                break;
                            }
                            dst.Write(p.Span);
                            (type == Data ? o.OnStdout : o.OnStderr)?.Invoke(p.ToArray());
                            break;
                        }
                        case Exit:
                        {
                            if (p.Length < 3) throw new GuestProcessException("EPROTO", $"kwtty: an EXIT frame of {p.Length} bytes");
                            byte how = p.Span[0], code = p.Span[1], core = p.Span[2];
                            if (failure is not null) throw failure;
                            return how switch
                            {
                                0 => new GuestExecResult(stdout.ToArray(), stderr.ToArray(), code, null, false, pid) { StdoutTruncated = outCut, StderrTruncated = errCut },
                                1 => new GuestExecResult(stdout.ToArray(), stderr.ToArray(), null, code, core == 1, pid) { StdoutTruncated = outCut, StderrTruncated = errCut },
                                _ => throw new GuestProcessException("EPROTO", $"kwtty: EXIT with how {how}"),
                            };
                        }
                        case Error:
                            throw failure ?? new GuestProcessException("EREMOTE", "kwtty: " + Encoding.UTF8.GetString(p.Span));
                        case Opened:
                            throw new GuestProcessException("EPROTO", "kwtty: a second OPENED");
                        default:
                            if ((flags & FlagCritical) != 0) throw new GuestProcessException("EPROTO", $"kwtty: an unknown critical frame (type {type})");
                            break;
                    }
                }
                int n;
                try
                {
                    n = await conn.ReadAsync(buf, CancellationToken.None).ConfigureAwait(false);
                }
                catch (VsockException e)
                {
                    throw failure ?? new GuestProcessException("ECONNRESET", "kwtty: the session was lost before the program exited (did the kernel exit?)", e);
                }
                if (n == 0) throw failure ?? new GuestProcessException("ECONNRESET", "kwtty: the session was lost before the program exited (did the kernel exit?)");
                parser.Push(buf.AsSpan(0, n));
            }
        }
        finally
        {
            conn.Close();
        }
    }
}
