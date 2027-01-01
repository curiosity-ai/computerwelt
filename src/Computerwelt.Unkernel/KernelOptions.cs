using Computerwelt.Unkernel.Devices;
using Computerwelt.Unkernel.Network;

namespace Computerwelt.Unkernel;

/// <summary>How a <see cref="Kernel"/> is built (js/core/kernel.ts KernelConfig).</summary>
public sealed record KernelOptions
{
    /// <summary>The kernel; default: the bundled one (<see cref="KernelModules.Bundled"/>).</summary>
    public KernelModule? Module { get; init; }

    /// <summary>Guest RAM in MiB: at most 16384 for the wasm64 kernel (the bundled one), 4096 for a 32-bit one (a mapped region). Default 256.</summary>
    public int MemoryMiB { get; init; } = 256;

    /// <summary>The command line; default: the module's bundled one.</summary>
    public string? Cmdline { get; init; }

    /// <summary>Appended to the command line.</summary>
    public string? AppendCmdline { get; init; }

    /// <summary>
    /// The most memory kwemu's caches of decoded and compiled guest code may take on each CPU, in
    /// MiB (kw.cache=, js/core/instance.ts codeCacheMiB): <see cref="Kernel.MinCodeCacheMiB"/> to
    /// <see cref="Kernel.MaxCodeCacheMiB"/>. They start with 9 MiB; a CPU that keeps compiling again
    /// what they dropped takes the rest, which the guest uses until then. Null (the default) leaves
    /// it to the kernel: 24 where the guest's memory is large enough, else 9. Ignored with
    /// <see cref="Restore"/>, whose caches are the snapshot's.
    /// </summary>
    public int? CodeCacheMiB { get; init; }

    /// <summary>The initramfs; default: the module's bundled one.</summary>
    public ReadOnlyMemory<byte>? Initrd { get; init; }

    /// <summary>kwblk disks: /dev/wda, wdb, ...</summary>
    public IReadOnlyList<IBlockDevice> Disks { get; init; } = [];

    /// <summary>Offer kwvsock (AF_VSOCK, guest CID 3, host CID 2): what exec and sessions ride on.</summary>
    public bool Vsock { get; init; } = true;

    /// <summary>
    /// The guest's network (kwnet): null (the default) gives the guest no network interface.
    /// With one, the guest gets eth0 and an address by DHCP, and reaches only what
    /// <see cref="NetworkOptions.AllowedHosts"/> or its policy allows.
    /// </summary>
    public NetworkOptions? Network { get; init; }

    /// <summary>
    /// Host file systems the guest mounts once it takes commands (mounts.ts createKernel({ mounts })):
    /// execs wait for them, and fail with the first <see cref="MountException"/>. Needs <see cref="Vsock"/>.
    /// </summary>
    public IReadOnlyList<MountSpec> Mounts { get; init; } = [];

    /// <summary>
    /// The guest's root on a host file system (GuestRoot.cs): once kwtty answers, the host seeds it
    /// with the initramfs (unless it holds a root already, an <c>/init</c>), serves it over 9p and
    /// the guest pivots into it, so every file the guest has, but for /dev, /proc, /sys and /run,
    /// is a file of this <see cref="Computerwelt.Emulation.Bash.IFileSystem"/>. Null (the default): the root is the initramfs in
    /// guest memory. Needs <see cref="Vsock"/>. With <see cref="Restore"/>: the root the snapshot's
    /// machine had (null takes a copy of the one the snapshot carries).
    /// </summary>
    public Computerwelt.Emulation.Bash.IFileSystem? RootFileSystem { get; init; }

    /// <summary>
    /// Host commands (commands.ts createKernel({ commands })): names to handlers the guest runs
    /// as programs, linked in <c>/run/kw/bin</c> (first on PATH) once kwtty answers. Execs wait
    /// for the links, and fail with the <see cref="HostCommandException"/> if making them failed.
    /// Needs <see cref="Vsock"/>. With <see cref="Restore"/>, the snapshot's links are replaced by these.
    /// </summary>
    public IReadOnlyDictionary<string, HostCommand> Commands { get; init; } = new Dictionary<string, HostCommand>();

    /// <summary>
    /// A display (kwfb: /dev/fb0) of the size wanted; null (the default) gives the guest no
    /// framebuffer. With one the guest also gets a keyboard, a mouse and a tablet (kwinput), as upstream.
    /// </summary>
    public DisplayOptions? Display { get; init; }

    /// <summary>
    /// A keyboard, a relative mouse and a tablet (kwinput: /dev/input/event0..2), with or without a
    /// display; null (the default) gives none unless <see cref="Display"/> is set.
    /// </summary>
    public InputOptions? Input { get; init; }

    /// <summary>
    /// A virtio-gpu device (kwvirtio: /dev/dri/card0, driver virtio_gpu, KMS on one scanout), whose
    /// scanout <see cref="Kernel.Display"/> shows instead of kwfb's pixels while a KMS client has a
    /// framebuffer on it; 2D unless <see cref="GpuOptions.Backend"/> gives a 3D side. Its size is the
    /// display's (without <see cref="Display"/>, a display with no /dev/fb0 at 640x480). Null (the
    /// default): no virtio device.
    /// </summary>
    public GpuOptions? Gpu { get; init; }

    /// <summary>
    /// Guest GL over vtest: vsock port 1019 served by <see cref="GlOptions.Renderer"/> (the guest's
    /// forwarder, <c>kwbox vtest</c>, carries Mesa's virpipe clients there). Needs <see cref="Vsock"/>.
    /// Null (the default): none.
    /// </summary>
    public GlOptions? Gl { get; init; }

    /// <summary>
    /// Guest Vulkan: vsock port 1018 served by <see cref="VulkanOptions.Renderer"/> (the guest's ICD,
    /// libvulkan_kw.so, which a base built with KW_VK=1 carries). Needs <see cref="Vsock"/>. Null
    /// (the default): none.
    /// </summary>
    public VulkanOptions? Vulkan { get; init; }

    /// <summary>The console's columns (0: unknown).</summary>
    public int ConsoleColumns { get; init; }

    /// <summary>The console's rows (0: unknown).</summary>
    public int ConsoleRows { get; init; }

    /// <summary>Receives the console's output (also <see cref="Kernel.Console"/>'s event).</summary>
    public Action<ReadOnlyMemory<byte>>? ConsoleOutput { get; init; }

    /// <summary>Host diagnostics; default: standard error.</summary>
    public Action<string>? Log { get; init; }

    /// <summary>Log the imports this host does not provide (they are stubbed).</summary>
    public bool LogMissingImports { get; init; }

    /// <summary>
    /// Compile the kernel's functions to IL on their first call (default),
    /// rather than interpret every one of them.
    /// </summary>
    public bool Compile { get; init; } = true;

    /// <summary>
    /// Offer kwemu's JIT tier (default): hot guest code is compiled to small
    /// wasm modules, which this host compiles to IL. False: kwemu interprets
    /// everything.
    /// </summary>
    public bool Jit { get; init; } = true;

    /// <summary>
    /// Resume this snapshot (<see cref="Kernel.SnapshotAsync"/>) instead of
    /// booting: same kernel build, and <see cref="Disks"/> must be the
    /// snapshot's, unchanged (<see cref="KernelSnapshot.ForkDisks"/> gives
    /// fresh ones). The memory size is the snapshot's; the command line and
    /// the initrd are ignored.
    /// </summary>
    public KernelSnapshot? Restore { get; init; }

    /// <summary>
    /// With <see cref="Restore"/>: install the compiled blocks the snapshot carries
    /// (<see cref="KernelSnapshot.JitModules"/>) and have kwemu keep its decoded and compiled
    /// code, instead of starting over as upstream does. Off by default: the compiles a
    /// restore then does at once made a resume slower (6 to 10 s on two CPUs, 6 to 14 s on
    /// four) and the builds after it no faster (todo.md, "Compiling C# in a container").
    /// </summary>
    public bool RestoreCompiledCode { get; init; }

    /// <summary>
    /// How the guest code kwemu compiles reaches the guest's memory (default
    /// <see cref="GuestMemoryAccess.Checked"/>). <see cref="GuestMemoryAccess.Wrapped"/> is an
    /// opt-in for speed; see there for what it changes.
    /// </summary>
    public GuestMemoryAccess MemoryAccess { get; init; }

    /// <summary>
    /// The guest's memory in private anonymous memory with transparent huge pages asked for
    /// (Linux; <see cref="Wacs.Core.Runtime.Types.MappedMemory.CreateAnonymous"/>), instead of a
    /// file in <see cref="Wacs.Core.Runtime.Types.MappedMemory.BackingDirectory"/>. kwemu's
    /// accesses to the guest's memory, its block table and its TLB are spread over far more pages
    /// than the host's TLB holds at 4 KiB: with 2 MiB pages a `dotnet build` in the guest ran 7-10 %
    /// faster with a tenth less host CPU (todo.md, the sixteenth round). Off by default, for what
    /// it gives up: the memory is no longer a file the OS can page out without swap, and a restore
    /// (<see cref="Restore"/>) copies the snapshot's pages into it (about 0.2 s for 650 MiB) instead
    /// of mapping them copy-on-write, so forks of one snapshot no longer share the pages they only
    /// read. Without transparent huge pages on the host it is anonymous memory with 4 KiB pages.
    /// Linux only: on Windows and macOS the setting changes nothing (the memory and restores are
    /// as without it).
    /// </summary>
    public bool HugePages { get; init; }

    /// <summary>
    /// Boot <see cref="Module"/> without validating it: only for a module whose bytes the host
    /// vouches for, since the engine compiles an invalid one into code that may do anything. By
    /// default a module the host gives is validated once, at the first boot from it
    /// (<see cref="KernelModule.FromBytes(byte[])"/>); the kernel the package carries never is, its
    /// bytes having been checked at build time.
    /// </summary>
    public bool SkipValidation { get; init; }

    /// <summary>
    /// CPUs (cpu.ts, createKernel({ cpus })): more than one runs the SMP kernel the bundle carries
    /// as a patch (<see cref="KernelModule.Smp"/>), one instance of it per CPU on one shared
    /// memory, each on its own host thread. Default 1. Capped at <see cref="Kernel.MaxCpus"/>; a
    /// kernel that cannot run several gets one, and <see cref="KernelStats.CpuLimit"/> says why.
    /// With <see cref="Restore"/>: 0 (the snapshot's count) or the snapshot's count.
    /// </summary>
    public int Cpus { get; init; } = 1;
}

/// <summary>How kwemu's compiled blocks (the guest's code) access the kernel's memory.</summary>
public enum GuestMemoryAccess
{
    /// <summary>
    /// Every access is bounds-checked, and one past the end of the memory traps, as
    /// WebAssembly specifies.
    /// </summary>
    Checked,

    /// <summary>
    /// Accesses wrap instead: an address is masked into the next power of two of the memory's
    /// size (WasmSharedCode.WrapMask), with no check and no branch. Every address stays inside
    /// the memory's own reservation, so the sandbox is exactly as contained; what changes is
    /// that an access past the end of the memory, which only a bug in the kernel or kwemu
    /// makes, reads or writes another byte of this guest's memory (or the unused reservation
    /// beyond it) instead of stopping the machine with a trap. The kernel's memory never grows,
    /// so nothing written past its end ever becomes part of it. The kernel's own code (its
    /// image) is checked either way. Needs the wasm64 kernel; the reservation is the next power
    /// of two plus 1 MiB of address space, committed only where touched.
    /// </summary>
    Wrapped,
}
