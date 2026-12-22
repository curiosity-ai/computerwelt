// Port of the module helpers of js/core/kernel.ts (moduleIsMemory64,
// moduleIsSharedMemory, bundledBoot) and js/core/load.ts: a compiled kernel
// and what its bundle carries in custom sections.
using System.Text;
using Wacs.Core;

namespace Computerwelt.Unkernel;

/// <summary>
/// A kernel module: vmlinux (wasm64) or vmlinux32.wasm (lowered to a 32-bit memory), or an
/// unkernel bundle of one (the base initramfs, its command line, the data disk template and
/// the SMP patch in custom sections).
/// Parsed once; any number of <see cref="Kernel"/>s boot from it, sharing
/// its decoded module and its compiled code.
/// </summary>
public sealed class KernelModule
{
    /// <summary>The bundle's custom section holding the base initramfs.</summary>
    public const string InitrdSection = "unkernel.initrd";
    /// <summary>The bundle's custom section holding the default command line.</summary>
    public const string CmdlineSection = "unkernel.cmdline";
    /// <summary>The bundle's custom section holding the gzipped kwsparse data disk template.</summary>
    public const string DataDiskSection = "unkernel.datadisk";
    /// <summary>The bundle's patch from the UP kernel to the SMP one (js/core/kpatch.ts).</summary>
    public const string SmpPatchSection = KernelPatch.SmpPatchSection;

    readonly Dictionary<string, ReadOnlyMemory<byte>> _custom;

    KernelModule(byte[] bytes, bool trusted)
    {
        WireBytes = bytes;
        _trusted = trusted;
        _custom = ReadCustomSections(bytes);
    }

    /// <summary>The module's bytes.</summary>
    public ReadOnlyMemory<byte> Bytes => WireBytes;

    internal byte[] WireBytes { get; }

    /// <summary>
    /// The IL compiled for this module's functions, shared by every kernel
    /// booted from it in this process: the first kernel compiles a function,
    /// the later ones reuse its code (and its machine code).
    /// </summary>
    Computerwelt.WebAssembly.Compiler.WasmSharedCode? _sharedCode;
    readonly object _sharedLock = new();

    /// <summary>
    /// The compiled code every kernel of this module shares: what the first
    /// kernels compiled, and the precompiled code image when one was made for
    /// this module (<see cref="KernelImage"/>).
    /// </summary>
    internal Computerwelt.WebAssembly.Compiler.WasmSharedCode SharedCode
    {
        get
        {
            lock (_sharedLock) return _sharedCode ??= KernelImage.SharedCodeFor(this, out _imageStatus);
        }
    }

    /// <summary>Compiles this module's functions into <paramref name="code"/> (KernelImage.Build) instead.</summary>
    internal void UseSharedCode(Computerwelt.WebAssembly.Compiler.WasmSharedCode code)
    {
        lock (_sharedLock) _sharedCode = code;
    }

    string? _imageStatus;

    /// <summary>
    /// Whether the kernels of this module run precompiled code
    /// (<see cref="KernelImage"/>): the number of functions, or why not.
    /// Known once a kernel of the module was booted.
    /// </summary>
    public string? CodeImage
    {
        get
        {
            lock (_sharedLock) return _imageStatus;
        }
    }

    /// <summary>
    /// kwemu's compiled blocks, shared by every kernel of this module. Every such kernel's
    /// memory has at least the module's declared minimum (instantiation refuses a smaller
    /// one), which the blocks' code may then take for granted (WasmSharedCode.MinimumMemoryBytes).
    /// Code compiled for wrapping accesses (<paramref name="wrapMask"/>, WasmSharedCode.WrapMask)
    /// is only ever shared with kernels whose memory wraps with the same mask: a cache per mask.
    /// </summary>
    internal JitCodeCache JitCacheFor(long wrapMask)
    {
        lock (_decodeLock)
        {
            if (!_jitCaches.TryGetValue(wrapMask, out JitCodeCache? cache))
                _jitCaches[wrapMask] = cache = new JitCodeCache { MinimumMemoryBytes = MemoryMinimumBytes(), WrapMask = wrapMask };
            return cache;
        }
    }

    readonly Dictionary<long, JitCodeCache> _jitCaches = [];

    /// <summary>The kernel's memory import's declared minimum, in bytes (0 if it imports none).</summary>
    long MemoryMinimumBytes()
    {
        foreach (Module.Import i in Decode().Imports)
        {
            if (i.Desc is Module.ImportDesc.MemDesc m) return m.MemDef.Limits.Minimum * 65536;
        }
        return 0;
    }

    /// <summary>
    /// Loads a module from its bytes, which must not change afterwards. It is validated when the
    /// first kernel boots from it, which takes a second or more for a whole kernel, and not again
    /// for later ones: keep the <see cref="KernelModule"/> rather than loading it per kernel
    /// (<see cref="KernelOptions.SkipValidation"/> leaves it out).
    /// </summary>
    public static KernelModule FromBytes(byte[] bytes) => FromBytes(bytes, trusted: false);

    /// <summary>The package's own kernel: the build checked its bytes against a pinned SHA-256.</summary>
    internal static KernelModule FromBundle(byte[] bytes) => FromBytes(bytes, trusted: true);

    /// <summary>A module of the same bytes, with nothing decoded or compiled yet.</summary>
    internal KernelModule Fresh() => new(WireBytes, _trusted);

    static KernelModule FromBytes(byte[] bytes, bool trusted)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length < 8 || bytes[0] != 0 || bytes[1] != (byte)'a' || bytes[2] != (byte)'s' || bytes[3] != (byte)'m')
            throw new InvalidDataException("not a WebAssembly module");
        return new KernelModule(bytes, trusted);
    }

    /// <summary>Loads a module from a file.</summary>
    public static KernelModule FromFile(string path) => FromBytes(File.ReadAllBytes(path));

    /// <summary>A custom section's payload, if the module has one of that name.</summary>
    public ReadOnlyMemory<byte>? CustomSection(string name) => _custom.TryGetValue(name, out var s) ? s : (ReadOnlyMemory<byte>?)null;

    /// <summary>The bundled base initramfs (newc cpio), or null.</summary>
    public ReadOnlyMemory<byte>? BundledInitrd => CustomSection(InitrdSection);

    /// <summary>The bundled command line, or null.</summary>
    public string? BundledCmdline => CustomSection(CmdlineSection) is { } s ? Encoding.UTF8.GetString(s.Span) : null;

    /// <summary>The bundled data disk template (gzipped kwsparse), or null.</summary>
    public ReadOnlyMemory<byte>? BundledDataDisk => CustomSection(DataDiskSection);

    /// <summary>moduleIsMemory64: the linker's target_features lists memory64 (the unlowered vmlinux).</summary>
    public bool IsMemory64 => Feature("memory64") ?? true;

    /// <summary>moduleIsSharedMemory: a guess from wasm atomics (an SMP or KW_SHARED_MEMORY kernel).</summary>
    public bool IsSharedMemory => Feature("atomics") ?? false;

    /// <summary>The bundle carries the SMP kernel as a patch (<see cref="Smp"/>).</summary>
    public bool HasSmpPatch => _custom.ContainsKey(SmpPatchSection);

    /// <summary>
    /// An SMP kernel (CONFIG_SMP): it imports wasm_cpu_start, and boots on as many CPUs as
    /// <see cref="KernelOptions.Cpus"/> asks for, one instance of the module per CPU on one shared memory.
    /// </summary>
    public bool IsSmp
    {
        get
        {
            foreach (Module.Import i in Decode().Imports)
            {
                if (i.ModuleName == "unkernel" && i.Name == "wasm_cpu_start") return true;
            }
            return false;
        }
    }

    KernelModule? _smp;
    readonly object _smpLock = new();

    /// <summary>
    /// The SMP kernel this bundle carries as a patch (loadKernelModule(source, { smp: true })):
    /// derived once and kept, with its own compiled code; this module itself if it is SMP already;
    /// null if it is neither. Throws <see cref="InvalidDataException"/> if the patch does not apply.
    /// </summary>
    public KernelModule? Smp
    {
        get
        {
            if (!HasSmpPatch) return IsSmp ? this : null;
            lock (_smpLock)
            {
                return _smp ??= new KernelModule(KernelPatch.SmpKernelFromBundle(WireBytes)!, _trusted);
            }
        }
    }

    /// <summary>Whether this is the package's own kernel (or made from it), whose bytes the build pinned by their SHA-256.</summary>
    readonly bool _trusted;

    /// <summary>Whether the module needs no (further) validation: it is the package's own, or was validated.</summary>
    internal bool Validated => _trusted || Volatile.Read(ref _validations) > 0;

    /// <summary>How often the module was validated: once, however many kernels boot from it.</summary>
    internal int Validations => Volatile.Read(ref _validations);
    int _validations;
    readonly object _validateLock = new();

    /// <summary>
    /// Validates the module unless it was already or is the package's own: once for every kernel
    /// of it, since what is decoded does not change. Throws <see cref="Wacs.Core.Validation.ValidationException"/>
    /// or <see cref="FormatException"/> if it is invalid. A whole kernel takes a second or more.
    /// </summary>
    internal void Validate(Wacs.Core.Runtime.RuntimeAttributes attributes)
    {
        if (Validated) return;
        lock (_validateLock)
        {
            if (Validated) return;
            Decode().ValidateAndThrow(attributes);
            Volatile.Write(ref _validations, _validations + 1);
        }
    }

    Module? _decoded;
    readonly object _decodeLock = new();

    /// <summary>
    /// The decoded module, shared by every kernel booted from this one: its
    /// function bodies are decoded per instance and only when used (the IL
    /// tier compiles from the wire bytes, so most never are), which leaves
    /// the decoded module unchanged by instantiation.
    /// </summary>
    internal Module Decode()
    {
        lock (_decodeLock)
        {
            return _decoded ??= BinaryModuleParser.ParseWasm(WireBytes, lazyFunctionBodies: true);
        }
    }

    bool? Feature(string feature)
    {
        if (CustomSection("target_features") is not { } sec) return null;
        ReadOnlySpan<byte> b = sec.Span;
        int p = 0;
        for (uint n = Leb(b, ref p); n > 0 && p < b.Length; n--)
        {
            byte prefix = b[p++];
            int len = (int)Leb(b, ref p);
            string name = Encoding.UTF8.GetString(b.Slice(p, len));
            p += len;
            if (name == feature) return prefix != (byte)'-';
        }
        return false;
    }

    static uint Leb(ReadOnlySpan<byte> b, ref int p)
    {
        uint v = 0;
        int shift = 0;
        byte c;
        do
        {
            c = b[p++];
            v |= (uint)(c & 0x7f) << shift;
            shift += 7;
        } while ((c & 0x80) != 0);
        return v;
    }

    static Dictionary<string, ReadOnlyMemory<byte>> ReadCustomSections(byte[] bytes)
    {
        var result = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        int p = 8;
        while (p < bytes.Length)
        {
            byte id = bytes[p++];
            int size = (int)Leb(bytes, ref p);
            int end = p + size;
            if (id == 0)
            {
                int q = p;
                int nameLen = (int)Leb(bytes, ref q);
                string name = Encoding.UTF8.GetString(bytes, q, nameLen);
                q += nameLen;
                result.TryAdd(name, new ReadOnlyMemory<byte>(bytes, q, end - q));
            }
            p = end;
        }
        return result;
    }
}
