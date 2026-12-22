// Computerwelt: compiled code saved for a later process. A process that
// runs a large module spends its first seconds compiling it: decoding,
// the Liftoff port's IL, the dynamic assembly's types, and RyuJIT. An
// image is the methods WasmSharedCode would hold, compiled ahead of time
// into an assembly of their own (a PersistedAssemblyBuilder), with a
// manifest that says which function each is and the constants it reads.
// The assembly can be compiled to machine code ahead of time too
// (ReadyToRun), which takes RyuJIT out of the first run as well: R2R code
// is used from the first call, and hot methods are still recompiled at
// tier 1.
//
// A process that loads the image installs its methods as shared code that
// another instance compiled (WasmCode.InstallShared): a function in the
// image is never compiled, one that is not is compiled as before. An image
// applies to one module (its wire bytes' SHA-256) and one build of this
// engine (its module version id): the methods call the engine's members
// and read constants laid out by this compiler, so any other pairing is
// refused rather than run.
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using Computerwelt.WebAssembly.Compiler.Baseline;
using Wacs.Core.Runtime;
using Wacs.Core.Types.Defs;

namespace Computerwelt.WebAssembly.Compiler;

/// <summary>Saves and loads compiled code ahead of time (see the file's comment).</summary>
public static class WasmCodeImage
{
    /// <summary>The manifest's resource name in an image assembly.</summary>
    public const string ManifestResource = "Computerwelt.WebAssembly.Image.manifest";

    const uint Magic = 0x49_57_57_43; // "CWWI"
    const int FormatVersion = 4;

    enum Tag : byte { Float = 1, Double = 2, CallSite = 3, Value = 4 }

    /// <summary>What <see cref="Save"/> wrote.</summary>
    public readonly record struct SaveResult(int Functions, int Unsupported, int Dependent, int ILBytes);

    /// <summary>
    /// Shared code whose functions are emitted into a persisted assembly named
    /// <paramref name="assemblyName"/>: attach it to an instance
    /// (<see cref="WasmEngine.Attach"/>), compile the functions the image
    /// should hold (<see cref="WasmEngine.CompileNow"/>), then <see cref="Save"/>.
    /// Nothing compiled into it runs in this process: the functions run in
    /// the interpreter.
    /// </summary>
    /// <param name="fixedMemory0">compile for instances whose memory 0 never changes size
    /// (<see cref="WasmSharedCode.FixedMemory0"/>); such an image loads only into shared code that says so too</param>
    /// <param name="minimumMemoryBytes">what memory 0 has at least (<see cref="WasmSharedCode.MinimumMemoryBytes"/>);
    /// such an image loads only into shared code that vouches for as much</param>
    /// <param name="wrapMask">how memory 0's accesses wrap (<see cref="WasmSharedCode.WrapMask"/>); such an
    /// image loads only into shared code of the same mask</param>
    public static WasmSharedCode CreateBuilder(string assemblyName, bool fixedMemory0 = false, long minimumMemoryBytes = 0, long wrapMask = 0) =>
        new() { TieredJit = true, FixedMemory0 = fixedMemory0, MinimumMemoryBytes = minimumMemoryBytes, WrapMask = wrapMask, Space = WasmCodeSpace.CreatePersisted(assemblyName) };

    /// <summary>The identity of this build of the engine, which an image must match.</summary>
    public static Guid EngineVersion => typeof(WasmCodeImage).Assembly.ManifestModule.ModuleVersionId;

    /// <summary>
    /// Writes the assembly of <paramref name="code"/> (from <see cref="CreateBuilder"/>)
    /// to <paramref name="output"/>, with the manifest of its functions that
    /// can serve another process: a function whose constants are objects of
    /// this process (an interpreter instruction, a function reference) is
    /// left out, and so is every function that calls one directly.
    /// </summary>
    public static SaveResult Save(WasmSharedCode code, ReadOnlySpan<byte> wireBytes, Stream output)
    {
        WasmCodeSpace space = code.Space;
        PersistedAssemblyBuilder assembly = space.Persisted ?? throw new ArgumentException("not shared code of a persisted space (WasmCodeImage.CreateBuilder)", nameof(code));

        var candidates = new SortedDictionary<int, (WasmSharedCode.Entry Entry, byte[] Constants)>();
        int unsupported = 0;
        foreach (var (index, entry) in code.Entries)
        {
            if (entry.Method is not MethodBuilder builder || builder.Module.Assembly != assembly) continue;
            byte[]? constants = WriteConstants(entry.Constants);
            if (constants is null)
            {
                unsupported++;
                continue;
            }
            candidates[index] = (entry, constants);
        }
        // A method calls its direct callees' methods with their WasmCode, whose constants must
        // be the ones the callee's method reads: the image holds a function only with them.
        int dependent = 0;
        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (var (index, (entry, _)) in candidates)
            {
                foreach (int callee in entry.DirectCallees)
                {
                    if (callee != index && !candidates.ContainsKey(callee))
                    {
                        candidates.Remove(index);
                        dependent++;
                        changed = true;
                        break;
                    }
                }
                if (changed) break;
            }
        }

        var manifest = new MemoryStream();
        using (var w = new BinaryWriter(manifest, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write(Magic);
            w.Write(FormatVersion);
            w.Write(EngineVersion.ToByteArray());
            w.Write(SHA256.HashData(wireBytes));
            w.Write(code.FixedMemory0);
            w.Write(code.MinimumMemoryBytes);
            w.Write(code.WrapMask);
            w.Write(candidates.Count);
            foreach (var (index, (entry, constants)) in candidates)
            {
                w.Write(index);
                w.Write(entry.Method.DeclaringType!.FullName!);
                w.Write(entry.Method.Name);
                w.Write(constants.Length);
                w.Write(constants);
                w.Write(entry.DirectCallees.Length);
                foreach (int c in entry.DirectCallees) w.Write(c);
                if (entry.FeedbackSites is { } sites)
                {
                    w.Write(sites.Length);
                    foreach ((int instruction, int constant) in sites)
                    {
                        w.Write(instruction);
                        w.Write(constant);
                    }
                }
                else
                {
                    w.Write(-1);
                }
                w.Write(entry.Frameless);
            }
        }

        MetadataBuilder metadata = assembly.GenerateMetadata(out BlobBuilder il, out BlobBuilder fieldData);
        var resources = new BlobBuilder();
        resources.WriteInt32((int)manifest.Length);
        resources.WriteBytes(manifest.ToArray());
        metadata.AddManifestResource(ManifestResourceAttributes.Public, metadata.GetOrAddString(ManifestResource), default, 0);
        var pe = new ManagedPEBuilder(
            new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll | Characteristics.ExecutableImage),
            new MetadataRootBuilder(metadata), il, fieldData, managedResources: resources, flags: CorFlags.ILOnly,
            deterministicIdProvider: content => new BlobContentId(Guid.NewGuid(), 0x04030201));
        var blob = new BlobBuilder();
        pe.Serialize(blob);
        blob.WriteContentTo(output);
        return new SaveResult(candidates.Count, unsupported, dependent, il.Count);
    }

    /// <summary>
    /// Installs the functions of <paramref name="image"/> into
    /// <paramref name="into"/>, if it was made for <paramref name="wireBytes"/>
    /// by this build of the engine. Returns the number of functions it holds,
    /// or 0 with the reason it does not apply.
    /// </summary>
    public static int Load(Assembly image, ReadOnlySpan<byte> wireBytes, WasmSharedCode into, out string? reason)
    {
        using Stream? s = image.GetManifestResourceStream(ManifestResource);
        if (s is null)
        {
            reason = $"{image.GetName().Name} has no code image manifest";
            return 0;
        }
        using var r = new BinaryReader(s);
        if (r.ReadUInt32() != Magic || r.ReadInt32() != FormatVersion)
        {
            reason = "the image's format is not this engine's";
            return 0;
        }
        if (new Guid(r.ReadBytes(16)) != EngineVersion)
        {
            reason = "the image was compiled by another build of Computerwelt.WebAssembly";
            return 0;
        }
        if (!r.ReadBytes(32).AsSpan().SequenceEqual(SHA256.HashData(wireBytes)))
        {
            reason = "the image was compiled from another module";
            return 0;
        }
        if (r.ReadBoolean() && !into.FixedMemory0)
        {
            // Its code reads memory 0's base and size once: wrong where the memory can grow.
            reason = "the image takes memory 0 to never change size, and this shared code does not";
            return 0;
        }
        long minimum = r.ReadInt64(), wrapMask = r.ReadInt64();
        if (minimum > into.MinimumMemoryBytes)
        {
            // Its code leaves out bounds checks a smaller memory needs.
            reason = $"the image takes memory 0 to have {minimum} bytes or more, and this shared code's may be smaller";
            return 0;
        }
        if (wrapMask != into.WrapMask)
        {
            // Its code reaches wherever its own mask does, checked against no memory's size.
            reason = $"the image's accesses to memory 0 wrap at another mask ({wrapMask:x}, this shared code's {into.WrapMask:x})";
            return 0;
        }
        int count = r.ReadInt32();
        var entries = new Dictionary<int, ImageFunction>(count);
        for (int i = 0; i < count; i++)
        {
            int index = r.ReadInt32();
            string type = r.ReadString();
            string method = r.ReadString();
            object[] constants = ReadConstants(r.ReadBytes(r.ReadInt32()));
            var callees = new int[r.ReadInt32()];
            for (int c = 0; c < callees.Length; c++) callees[c] = r.ReadInt32();
            int sites = r.ReadInt32();
            (int, int)[]? feedback = null;
            if (sites >= 0)
            {
                feedback = new (int, int)[sites];
                for (int f = 0; f < sites; f++) feedback[f] = (r.ReadInt32(), r.ReadInt32());
            }
            bool frameless = r.ReadBoolean();
            entries[index] = new ImageFunction(type, method, constants, callees, feedback, frameless);
        }
        into.AttachImage(image, entries);
        reason = null;
        return count;
    }

    /// <summary>
    /// Whether the image file at <paramref name="path"/> was compiled by this build of the
    /// engine, read from the file without loading it. Check before loading an image: one
    /// compiled ahead of time with the engine in its version bubble (crossgen2 --inputbubble)
    /// is bound to that build's exact engine, and the runtime ends the process when it loads
    /// one against another (an MVID mismatch is a fail-fast, not an exception).
    /// </summary>
    public static bool MatchesEngine(string path, out string? reason)
    {
        try
        {
            using var file = File.OpenRead(path);
            using var pe = new PEReader(file);
            if (!pe.HasMetadata || pe.PEHeaders.CorHeader is not { } cor)
            {
                reason = $"{Path.GetFileName(path)} is not a managed assembly";
                return false;
            }
            MetadataReader md = pe.GetMetadataReader();
            foreach (ManifestResourceHandle h in md.ManifestResources)
            {
                ManifestResource res = md.GetManifestResource(h);
                if (!md.StringComparer.Equals(res.Name, ManifestResource) || !res.Implementation.IsNil) continue;
                PEMemoryBlock block = pe.GetSectionData(cor.ResourcesDirectory.RelativeVirtualAddress);
                BlobReader r = block.GetReader((int)res.Offset, block.Length - (int)res.Offset);
                r.ReadInt32(); // the resource's length
                if (r.ReadUInt32() != Magic || r.ReadInt32() != FormatVersion)
                {
                    reason = "the image's format is not this engine's";
                    return false;
                }
                if (new Guid(r.ReadBytes(16)) != EngineVersion)
                {
                    reason = "the image was compiled by another build of Computerwelt.WebAssembly";
                    return false;
                }
                reason = null;
                return true;
            }
            reason = $"{Path.GetFileName(path)} has no code image manifest";
            return false;
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            reason = "not readable: " + e.Message;
            return false;
        }
    }

    /// <summary>A function of a loaded image, resolved to its method on first use.</summary>
    internal sealed record ImageFunction(string Type, string Method, object[] Constants, int[] DirectCallees, (int Instruction, int Constant)[]? FeedbackSites, bool Frameless)
    {
        public WasmSharedCode.Entry Resolve(Assembly image)
        {
            MethodInfo method = image.GetType(Type, throwOnError: true)!.GetMethod(Method, BindingFlags.Public | BindingFlags.Static)
                ?? throw new MissingMethodException(Type, Method);
            return new WasmSharedCode.Entry(method, Constants, DirectCallees, FeedbackSites, Frameless);
        }
    }

    static byte[]? WriteConstants(object[] constants)
    {
        var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(constants.Length);
        foreach (object c in constants)
        {
            switch (c)
            {
                case float f:
                    w.Write((byte)Tag.Float);
                    w.Write(BitConverter.SingleToInt32Bits(f));
                    break;
                case double d:
                    w.Write((byte)Tag.Double);
                    w.Write(BitConverter.DoubleToInt64Bits(d));
                    break;
                case WasmCallSite site:
                    w.Write((byte)Tag.CallSite);
                    w.Write(site.CallIndex);
                    w.Write(site.TypeIndex);
                    break;
                case Value v:
                    // A wasm value the compiler made from the module alone: a local's
                    // default or a null reference (a v128 zero holds a VecRef).
                    bool vec = false;
                    if (v.GcRef is not null)
                    {
                        if (v.GcRef is not VecRef { V128: { I64x2_0: 0, I64x2_1: 0 } } || v.Type != ValType.V128) return null;
                        vec = true;
                    }
                    w.Write((byte)Tag.Value);
                    w.Write((int)v.Type);
                    w.Write(v.Data.Int64);
                    w.Write(v.Data.Set);
                    w.Write(vec);
                    break;
                default:
                    return null;
            }
        }
        w.Flush();
        return ms.ToArray();
    }

    static object[] ReadConstants(byte[] bytes)
    {
        using var r = new BinaryReader(new MemoryStream(bytes));
        var constants = new object[r.ReadInt32()];
        for (int i = 0; i < constants.Length; i++)
        {
            switch ((Tag)r.ReadByte())
            {
                case Tag.Float:
                    constants[i] = BitConverter.Int32BitsToSingle(r.ReadInt32());
                    break;
                case Tag.Double:
                    constants[i] = BitConverter.Int64BitsToDouble(r.ReadInt64());
                    break;
                case Tag.CallSite:
                    constants[i] = new WasmCallSite(r.ReadInt32(), r.ReadInt32());
                    break;
                case Tag.Value:
                {
                    var type = (ValType)r.ReadInt32();
                    long data = r.ReadInt64();
                    bool set = r.ReadBoolean();
                    if (r.ReadBoolean())
                    {
                        constants[i] = new Value(type);
                        break;
                    }
                    Value v = default;
                    v.Type = type;
                    v.Data.Int64 = data;
                    v.Data.Set = set;
                    constants[i] = v;
                    break;
                }
                default:
                    throw new InvalidDataException("unknown constant in a code image");
            }
        }
        return constants;
    }
}
