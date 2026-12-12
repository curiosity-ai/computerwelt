// A live view of a running machine, as a system monitor shows one: what the guest
// says about itself (its /proc: CPU time, memory, load, tasks, processes, and df),
// read by one shell per sample, joined to what only the host can count (block and
// network bytes, the emulator's task switches, idle time and JIT). Rates are the
// difference between two samples, so the first sample has none.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Computerwelt.Emulation.Bash;
using Computerwelt.Unkernel.Network;

namespace Computerwelt.Unkernel;

/// <summary>CPU time, as the guest counts it (/proc/stat), and its load.</summary>
public sealed record CpuSample
{
    /// <summary>Of every CPU together, the share busy since the last sample (0 to 100); 0 on the first.</summary>
    public double BusyPercent { get; init; }
    /// <summary>The same, one per CPU.</summary>
    public IReadOnlyList<double> PerCpuBusyPercent { get; init; } = [];
    /// <summary>Load averages over 1, 5 and 15 minutes (/proc/loadavg).</summary>
    public double Load1 { get; init; }
    /// <summary>Load average over 5 minutes.</summary>
    public double Load5 { get; init; }
    /// <summary>Load average over 15 minutes.</summary>
    public double Load15 { get; init; }
    /// <summary>Tasks runnable now.</summary>
    public int TasksRunning { get; init; }
    /// <summary>Tasks that exist (threads included).</summary>
    public int Tasks { get; init; }
    /// <summary>Guest context switches per second since the last sample.</summary>
    public double SwitchesPerSecond { get; init; }
}

/// <summary>Memory, as the guest counts it (/proc/meminfo), in bytes.</summary>
public sealed record MemorySample
{
    /// <summary>Memory the guest has.</summary>
    public long Total { get; init; }
    /// <summary>In use by programs and the kernel: not free and not cache.</summary>
    public long Used { get; init; }
    /// <summary>Buffers, page cache and reclaimable slab: given back when a program needs it.</summary>
    public long Cache { get; init; }
    /// <summary>Of <see cref="Cache"/>: the page cache (Cached).</summary>
    public long PageCache { get; init; }
    /// <summary>Not used at all.</summary>
    public long Free { get; init; }
    /// <summary>What a program could get without swapping (MemAvailable).</summary>
    public long Available { get; init; }
    /// <summary>Swap the guest has; 0 without.</summary>
    public long SwapTotal { get; init; }
    /// <summary>Swap in use.</summary>
    public long SwapUsed { get; init; }
}

/// <summary>A mounted file system's usage (df), in bytes.</summary>
public sealed record FileSystemUsage(string MountPoint, string Source, long Size, long Used);

/// <summary>The guest's disks: block I/O the host served, and the file systems' usage.</summary>
public sealed record DiskSample
{
    /// <summary>Bytes read per second since the last sample.</summary>
    public double ReadBytesPerSecond { get; init; }
    /// <summary>Bytes written per second since the last sample.</summary>
    public double WriteBytesPerSecond { get; init; }
    /// <summary>Bytes read since boot.</summary>
    public long BytesRead { get; init; }
    /// <summary>Bytes written since boot.</summary>
    public long BytesWritten { get; init; }
    /// <summary>The file systems mounted in the guest's root namespace, as df lists them.</summary>
    public IReadOnlyList<FileSystemUsage> FileSystems { get; init; } = [];
}

/// <summary>The guest's network, as the host's stack counts it (frames in and out, connections, lookups).</summary>
public sealed record NetworkSample
{
    /// <summary>Bytes the guest received per second since the last sample.</summary>
    public double InBytesPerSecond { get; init; }
    /// <summary>Bytes the guest sent per second since the last sample.</summary>
    public double OutBytesPerSecond { get; init; }
    /// <summary>Bytes the guest received since its network started.</summary>
    public long BytesIn { get; init; }
    /// <summary>Bytes the guest sent since its network started.</summary>
    public long BytesOut { get; init; }
    /// <summary>TCP connections the guest opened.</summary>
    public long TcpConnections { get; init; }
    /// <summary>DNS queries answered.</summary>
    public long DnsQueries { get; init; }
    /// <summary>Connections, flows and lookups the policy refused.</summary>
    public long Refused { get; init; }
}

/// <summary>The emulator the guest runs on: kwemu's JIT, the kernel's task switches and idle time, the host.</summary>
public sealed record EmulatorSample
{
    /// <summary>CPUs the kernel runs on.</summary>
    public int Cpus { get; init; }
    /// <summary>Whether the JIT tier is on and kwemu asked for it.</summary>
    public bool Jit { get; init; }
    /// <summary>aarch64 blocks compiled to WebAssembly and installed.</summary>
    public long BlocksCompiled { get; init; }
    /// <summary>Compiled blocks installed now.</summary>
    public long LiveBlocks { get; init; }
    /// <summary>Time spent compiling them.</summary>
    public TimeSpan CompileTime { get; init; }
    /// <summary>Size of the compiled modules, in bytes.</summary>
    public long CompiledBytes { get; init; }
    /// <summary>Kernel task switches per second since the last sample (each a host thread handoff).</summary>
    public double TaskSwitchesPerSecond { get; init; }
    /// <summary>The share of time the kernel waited idle since the last sample (0 to 100).</summary>
    public double IdlePercent { get; init; }
    /// <summary>Guest memory, as the host maps it, in bytes.</summary>
    public long GuestMemoryBytes { get; init; }
    /// <summary>What the kernel runs on: the host's OS, architecture and runtime.</summary>
    public string RunsOn { get; init; } = "";
    /// <summary>How the guest is isolated from the host.</summary>
    public string Isolation { get; init; } = "";
}

/// <summary>One guest process (/proc/PID/stat).</summary>
public sealed record ProcessSample
{
    /// <summary>Its pid, in the guest's root namespace.</summary>
    public int Pid { get; init; }
    /// <summary>Its name (comm).</summary>
    public string Name { get; init; } = "";
    /// <summary>Its state letter: R running, S sleeping, D waiting on I/O, Z zombie, ...</summary>
    public char State { get; init; }
    /// <summary>CPU it used since the last sample, as a share of one CPU (0 to 100 per CPU); 0 on the first sample.</summary>
    public double CpuPercent { get; init; }
    /// <summary>Resident memory, in bytes.</summary>
    public long ResidentBytes { get; init; }
}

/// <summary>One reading of a machine (<see cref="SystemMonitor.SampleAsync"/>).</summary>
public sealed record SystemSample
{
    /// <summary>When it was taken.</summary>
    public DateTimeOffset At { get; init; }
    /// <summary>Time since the previous sample, which the rates are over; zero on the first.</summary>
    public TimeSpan Interval { get; init; }
    /// <summary>CPU.</summary>
    public CpuSample Cpu { get; init; } = new();
    /// <summary>Memory.</summary>
    public MemorySample Memory { get; init; } = new();
    /// <summary>Disks.</summary>
    public DiskSample Disk { get; init; } = new();
    /// <summary>The network; null when the machine has none.</summary>
    public NetworkSample? Network { get; init; }
    /// <summary>The emulator.</summary>
    public EmulatorSample Emulator { get; init; } = new();
    /// <summary>The busiest processes: by CPU since the last sample, then by memory (at most <see cref="SystemMonitor.MaxProcesses"/>).</summary>
    public IReadOnlyList<ProcessSample> Processes { get; init; } = [];
}

/// <summary>What a <see cref="SystemMonitor"/> looks at: the whole machine (the default), or one container on it.</summary>
public sealed record SystemMonitorOptions
{
    /// <summary>
    /// A guest directory that is the root of what is monitored (a container's root). File systems
    /// mounted at it or below are reported as seen from it (<c>/</c>, <c>/repo</c>), and the rest are dropped.
    /// Null: every file system of the machine, as the guest's root namespace sees it.
    /// </summary>
    public string? Root { get; init; }

    /// <summary>
    /// A guest process (by its pid in the guest's root namespace) whose mount namespace holds
    /// <see cref="Root"/> and whose pid namespace's <c>/proc</c> is mounted at <c>Root/proc</c>: a
    /// container's holder. File systems and processes are then read inside that mount namespace,
    /// so the processes listed are the container's, numbered as the container numbers them.
    /// Null: the guest's root namespace (every process of the machine).
    /// </summary>
    public int? NamespaceHolderPid { get; init; }
}

/// <summary>
/// Samples a running <see cref="LinuxSandbox"/> for a system monitor. Each sample runs one
/// shell in the guest's root namespace (it reads /proc and runs df, and is the only thing the
/// guest does for it) and reads the host's counters; rates are against the previous sample, so
/// keep one monitor per machine and sample it every few seconds. Samples are taken one at a time.
/// </summary>
/// <remarks>
/// With <see cref="SystemMonitorOptions"/> naming a container's root and holder, the file systems
/// and processes are the container's (read through <c>nsenter -m</c> into its mount namespace, in
/// the same shell); CPU, memory, load and the host counters (disk and network bytes, the emulator)
/// stay the machine's, which is the container's alone.
/// </remarks>
public sealed class SystemMonitor
{
    /// <summary>The most processes a sample lists.</summary>
    public const int MaxProcesses = 25;

    const string MachineScript =
        "cat /proc/stat; echo @@mem; cat /proc/meminfo; echo @@load; cat /proc/loadavg; " +
        "echo @@df; df -kP 2>/dev/null; echo @@ps; cat /proc/[0-9]*/stat 2>/dev/null; true";

    readonly LinuxSandbox _sandbox;
    readonly string _script;
    readonly string? _root;
    readonly SemaphoreSlim _one = new(1, 1);
    Previous? _previous;

    /// <summary>A monitor of the whole machine.</summary>
    public SystemMonitor(LinuxSandbox sandbox) : this(sandbox, new SystemMonitorOptions())
    {
    }

    /// <summary>A monitor of what <paramref name="options"/> name.</summary>
    public SystemMonitor(LinuxSandbox sandbox, SystemMonitorOptions options)
    {
        _sandbox = sandbox ?? throw new ArgumentNullException(nameof(sandbox));
        ArgumentNullException.ThrowIfNull(options);
        _root = options.Root is null ? null : CheckRoot(options.Root);
        if (options.NamespaceHolderPid is int holder)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(holder, 1, nameof(options));
            if (_root is null) throw new ArgumentException("a namespace holder needs the Root its /proc is mounted under", nameof(options));
            string enter = $"/bin/nsenter -t {holder} -m";
            string proc = _root == "/" ? "/proc" : _root + "/proc";
            _script = "cat /proc/stat; echo @@mem; cat /proc/meminfo; echo @@load; cat /proc/loadavg; " +
                $"echo @@df; {enter} df -kP 2>/dev/null; echo @@ps; {enter} /bin/sh -c 'cat \"$0\"/[0-9]*/stat 2>/dev/null' '{proc}'; true";
        }
        else
        {
            _script = MachineScript;
        }
    }

    static string CheckRoot(string root)
    {
        if (!root.StartsWith('/') || root.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '_' or '-')))
            throw new ArgumentException($"'{root}' is not an absolute guest path of letters, digits, '/', '.', '_' and '-'", nameof(root));
        string trimmed = root.TrimEnd('/');
        return trimmed.Length == 0 ? "/" : trimmed;
    }

    sealed record Previous(long Ticks, GuestReading Guest, long DiskRead, long DiskWritten, long NetIn, long NetOut, long Switches, long IdleTicks);

    /// <summary>Takes a sample. Throws <see cref="InvalidOperationException"/> when the machine is not running.</summary>
    public async Task<SystemSample> SampleAsync(CancellationToken cancellationToken = default)
    {
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Kernel k = _sandbox.Kernel ?? throw new InvalidOperationException("linux: the machine is not running");
            ExecResult r = await _sandbox.RunAsync("/bin/sh", ["-c", _script], default, "/", cancellationToken).ConfigureAwait(false);
            if (r.ExitCode != 0) throw new InvalidOperationException($"linux: reading the guest's /proc: {r.Stderr.ToString().TrimEnd()}");
            GuestReading guest = GuestReading.Parse(r.Stdout.ToString(), _root);

            long now = Stopwatch.GetTimestamp();
            BlockStats block = k.BlockStats;
            NetStats? net = k.Network?.Stats;
            JitStats jit = k.Jit;
            var current = new Previous(now, guest, Interlocked.Read(ref block.BytesRead), Interlocked.Read(ref block.BytesWritten),
                net is null ? 0 : Interlocked.Read(ref net.TxBytes), net is null ? 0 : Interlocked.Read(ref net.RxBytes),
                Interlocked.Read(ref k.Stats.Switches), Interlocked.Read(ref k.Stats.IdleTicks));

            Previous? p = _previous;
            _previous = current;
            double seconds = p is null ? 0 : Stopwatch.GetElapsedTime(p.Ticks, now).TotalSeconds;
            double Rate(long a, long b) => seconds > 0 ? Math.Max(0, a - b) / seconds : 0;

            return new SystemSample
            {
                At       = DateTimeOffset.UtcNow,
                Interval = TimeSpan.FromSeconds(seconds),
                Cpu      = guest.Cpu(p?.Guest, seconds),
                Memory   = guest.Memory(),
                Disk     = new DiskSample
                {
                    BytesRead           = current.DiskRead,
                    BytesWritten        = current.DiskWritten,
                    ReadBytesPerSecond  = p is null ? 0 : Rate(current.DiskRead, p.DiskRead),
                    WriteBytesPerSecond = p is null ? 0 : Rate(current.DiskWritten, p.DiskWritten),
                    FileSystems         = guest.FileSystems,
                },
                Network = net is null ? null : new NetworkSample
                {
                    BytesIn           = current.NetIn,
                    BytesOut          = current.NetOut,
                    InBytesPerSecond  = p is null ? 0 : Rate(current.NetIn, p.NetIn),
                    OutBytesPerSecond = p is null ? 0 : Rate(current.NetOut, p.NetOut),
                    TcpConnections    = Interlocked.Read(ref net.TcpOpened),
                    DnsQueries        = Interlocked.Read(ref net.Dns),
                    Refused           = Interlocked.Read(ref net.Refused),
                },
                Emulator = new EmulatorSample
                {
                    Cpus                  = k.Stats.Cpus,
                    Jit                   = jit.Enabled && jit.Requested,
                    BlocksCompiled        = jit.Compiled,
                    LiveBlocks            = jit.Live,
                    CompileTime           = jit.CompileTime,
                    CompiledBytes         = jit.Bytes,
                    TaskSwitchesPerSecond = p is null ? 0 : Rate(current.Switches, p.Switches),
                    IdlePercent           = p is null || seconds <= 0 ? 0
                        : Math.Clamp(Stopwatch.GetElapsedTime(0, Math.Max(0, current.IdleTicks - p.IdleTicks)).TotalSeconds / (seconds * Math.Max(1, k.Stats.Cpus)) * 100, 0, 100),
                    GuestMemoryBytes      = k.Memory.Length,
                    RunsOn                = $"{RuntimeInformation.OSDescription.Trim()} · {RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()} · {RuntimeInformation.FrameworkDescription}",
                    Isolation             = "WebAssembly in this process: no host process, no host system calls",
                },
                Processes = guest.Processes(p?.Guest),
            };
        }
        finally
        {
            _one.Release();
        }
    }
}

/// <summary>What the guest printed for one sample, parsed.</summary>
internal sealed class GuestReading
{
    /// <summary>The sum of every CPU's jiffies, and of the idle ones (idle + iowait), per CPU (index 0 is the total "cpu" line).</summary>
    public List<(long Total, long Idle)> CpuTimes { get; } = [];
    public long ContextSwitches { get; private set; }
    public Dictionary<string, long> MemInfo { get; } = new(StringComparer.Ordinal);
    public double[] Load { get; } = new double[3];
    public int Running { get; private set; }
    public int Tasks { get; private set; }
    public List<FileSystemUsage> FileSystems { get; } = [];
    /// <summary>By pid: name, state, utime + stime (jiffies), rss (pages).</summary>
    public Dictionary<int, (string Name, char State, long Ticks, long RssPages)> Procs { get; } = [];

    const long PageSize = 4096;

    /// <summary>The root file systems are reported from (null: all, as they are).</summary>
    string? _root;

    public static GuestReading Parse(string text, string? root = null)
    {
        var g = new GuestReading { _root = root is null or "/" ? null : root };
        string section = "stat";
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.StartsWith("@@", StringComparison.Ordinal)) { section = line[2..]; continue; }
            if (line.Length == 0) continue;
            switch (section)
            {
                case "stat": g.ParseStat(line); break;
                case "mem":  g.ParseMem(line); break;
                case "load": g.ParseLoad(line); break;
                case "df":   g.ParseDf(line); break;
                case "ps":   g.ParseProc(line); break;
            }
        }
        return g;
    }

    void ParseStat(string line)
    {
        string[] f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (f.Length > 4 && f[0].StartsWith("cpu", StringComparison.Ordinal))
        {
            long total = 0, idle = 0;
            // user nice system idle iowait irq softirq steal (guest and guest_nice are already in user and nice)
            for (int i = 1; i < f.Length && i <= 8; i++)
            {
                long v = Long(f[i]);
                total += v;
                if (i is 4 or 5) idle += v;
            }
            CpuTimes.Add((total, idle));
        }
        else if (f.Length == 2 && f[0] == "ctxt") ContextSwitches = Long(f[1]);
    }

    void ParseMem(string line)
    {
        int colon = line.IndexOf(':');
        if (colon <= 0) return;
        string[] f = line[(colon + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (f.Length == 0) return;
        long v = Long(f[0]);
        MemInfo[line[..colon]] = f.Length > 1 && f[1] == "kB" ? v * 1024 : v;
    }

    void ParseLoad(string line)
    {
        string[] f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < 3 && i < f.Length; i++) Load[i] = double.TryParse(f[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0;
        if (f.Length > 3)
        {
            string[] rt = f[3].Split('/');
            if (rt.Length == 2)
            {
                Running = (int)Long(rt[0]);
                Tasks   = (int)Long(rt[1]);
            }
        }
    }

    void ParseDf(string line)
    {
        // Filesystem 1024-blocks Used Available Capacity Mounted-on
        string[] f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (f.Length < 6 || !long.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long size)) return;
        string mount = string.Join(' ', f[5..]);
        if (_root is not null)
        {
            // Seen from the root: the root itself is "/", what is below it keeps its rest, the rest is dropped.
            if (mount == _root) mount = "/";
            else if (mount.StartsWith(_root + "/", StringComparison.Ordinal)) mount = mount[_root.Length..];
            else return;
        }
        if (size == 0 || mount.StartsWith("/proc", StringComparison.Ordinal) || mount.StartsWith("/sys", StringComparison.Ordinal) || mount.StartsWith("/dev", StringComparison.Ordinal)) return;
        if (FileSystems.Exists(x => x.MountPoint == mount)) return;
        FileSystems.Add(new FileSystemUsage(mount, f[0], size * 1024, Long(f[2]) * 1024));
    }

    void ParseProc(string line)
    {
        // pid (comm) state ppid ... utime(14) stime(15) ... rss(24); comm may hold spaces and parentheses.
        int open = line.IndexOf(" (", StringComparison.Ordinal), close = line.LastIndexOf(") ", StringComparison.Ordinal);
        if (open <= 0 || close < open || !int.TryParse(line.AsSpan(0, open), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid)) return;
        string name = line[(open + 2)..close];
        string[] f = line[(close + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // f[0] is field 3 (state), so field n is f[n - 3].
        if (f.Length < 22) return;
        Procs[pid] = (name, f[0].Length > 0 ? f[0][0] : '?', Long(f[11]) + Long(f[12]), Long(f[21]));
    }

    public CpuSample Cpu(GuestReading? p, double seconds)
    {
        double Busy(int i)
        {
            if (p is null || i >= CpuTimes.Count || i >= p.CpuTimes.Count) return 0;
            long dt = CpuTimes[i].Total - p.CpuTimes[i].Total, di = CpuTimes[i].Idle - p.CpuTimes[i].Idle;
            return dt <= 0 ? 0 : Math.Clamp((dt - di) * 100.0 / dt, 0, 100);
        }

        var perCpu = new List<double>();
        for (int i = 1; i < CpuTimes.Count; i++) perCpu.Add(Busy(i));
        return new CpuSample
        {
            BusyPercent       = Busy(0),
            PerCpuBusyPercent = perCpu,
            Load1             = Load[0],
            Load5             = Load[1],
            Load15            = Load[2],
            TasksRunning      = Running,
            Tasks             = Tasks,
            SwitchesPerSecond = p is null || seconds <= 0 ? 0 : Math.Max(0, ContextSwitches - p.ContextSwitches) / seconds,
        };
    }

    public MemorySample Memory()
    {
        long M(string key) => MemInfo.TryGetValue(key, out long v) ? v : 0;
        long total = M("MemTotal"), free = M("MemFree"), cache = M("Buffers") + M("Cached") + M("SReclaimable");
        return new MemorySample
        {
            Total     = total,
            Free      = free,
            Cache     = cache,
            PageCache = M("Cached"),
            Used      = Math.Max(0, total - free - cache),
            Available = MemInfo.ContainsKey("MemAvailable") ? M("MemAvailable") : free + cache,
            SwapTotal = M("SwapTotal"),
            SwapUsed  = Math.Max(0, M("SwapTotal") - M("SwapFree")),
        };
    }

    public IReadOnlyList<ProcessSample> Processes(GuestReading? p)
    {
        // A share of one CPU: the process's jiffies over the jiffies one CPU had in the interval.
        double perCpuTicks = 0;
        if (p is not null && CpuTimes.Count > 0 && p.CpuTimes.Count > 0)
            perCpuTicks = (CpuTimes[0].Total - p.CpuTimes[0].Total) / (double)Math.Max(1, CpuTimes.Count - 1);

        return Procs
           .Select(kv =>
           {
               double cpu = 0;
               if (perCpuTicks > 0 && p!.Procs.TryGetValue(kv.Key, out var before) && before.Name == kv.Value.Name)
                   cpu = Math.Clamp((kv.Value.Ticks - before.Ticks) * 100.0 / perCpuTicks, 0, 100.0 * Math.Max(1, CpuTimes.Count - 1));
               return new ProcessSample { Pid = kv.Key, Name = kv.Value.Name, State = kv.Value.State, CpuPercent = cpu, ResidentBytes = kv.Value.RssPages * PageSize };
           })
           .OrderByDescending(x => x.CpuPercent)
           .ThenByDescending(x => x.ResidentBytes)
           .ThenBy(x => x.Pid)
           .Take(SystemMonitor.MaxProcesses)
           .ToList();
    }

    static long Long(string s) => long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : 0;
}
