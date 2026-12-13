// kwemu's micro-benchmarks (upstream's test/guest/kbench.c) under kwemu's own wasm64 test
// harness (src/emu/harness_wasm.zig), on this engine alone: no kernel, no boot, no scheduling.
// What a guest instruction costs here, interpreted (kwemu's decoded-op tier) and compiled
// (kwemu's JIT tier, whose modules this host compiles), against node/run.mjs on V8.
//
//   dotnet run -c Release -- HARNESS.wasm GUEST.elf [--nojit] [--background] [--fma] [--rounds N] NAME N [NAME N]...
//
// --fma offers kwemu caps bit 6 (the engine's relaxed multiply-adds are fused; JitHost checks).
//
// HARNESS: zig-out/bin/kwemu-harness-jit.wasm of the kernel's work tree (build/build-kernel.sh
// leaves it in artifacts/unkernel; `zig build` there makes it), GUEST: zig-out/guest/a64/kbench.elf.
// One JSON line per round: milliseconds, the guest's output (its checksum), compiles.
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Computerwelt.WebAssembly.Compiler;
using Wacs.Core;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;
using WasmModule = Wacs.Core.Module;

string harnessPath = args[0], elfPath = args[1];
bool jit = true, background = false, fma = false, floor = false;
int rounds = 3;
var work = new List<(string Name, string N)>();
for (int i = 2; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--nojit": jit = false; break;
        case "--background": background = true; break;
        case "--fma": fma = true; break;
        case "--floor": floor = true; break;
        case "--rounds": rounds = int.Parse(args[++i]); break;
        default: work.Add((args[i], args[++i])); break;
    }
}

byte[] elf = File.ReadAllBytes(elfPath);
foreach ((string name, string n) in work)
{
    // A machine per workload, as node/run.mjs makes one per run.
    var h = new Harness(File.ReadAllBytes(harnessPath), jit, background, fma) { Floor = floor };
    for (int r = 1; r <= rounds; r++)
    {
        long window0 = (long)(Stopwatch.GetTimestamp() * (1e9 / Stopwatch.Frequency));
        (int status, double ms, string output) = h.Run(elf, ["kbench", name, n]);
        // BENCH_WINDOW_LOG=FILE: the run's start and end, CLOCK_MONOTONIC ns (perf record -k 1's clock), for bench/codegen-compare.
        if (Environment.GetEnvironmentVariable("BENCH_WINDOW_LOG") is { } windowLog)
            File.AppendAllText(windowLog, $"{name} {n}\t{r}\t{window0}\t{(long)(Stopwatch.GetTimestamp() * (1e9 / Stopwatch.Frequency))}\n");
        Console.WriteLine(JsonSerializer.Serialize(new { engine = (jit ? (background ? "c#-bg" : "c#") : "c#-nojit") + (fma ? "-fma" : "") + (floor ? "-floor" : ""), name, n, round = r, status, ms = Math.Round(ms), @out = output, compiles = h.Compiles }));
    }
}

sealed class Harness
{
    readonly WasmRuntime _runtime = new(new RuntimeAttributes { MaxCallStack = 16384 });
    readonly ModuleInstance _instance;
    readonly MemoryInstance _memory = null!;
    readonly TableInstance? _table;
    readonly TableAddr _tableAddr;
    readonly MemAddr _memAddr;
    readonly bool _jit, _background, _fma;
    readonly StringBuilder _out = new();
    readonly Dictionary<int, Value> _saved = [];
    public int Compiles;
    /// <summary>Each block module's code may take the memory's current size for granted (WasmSharedCode.MinimumMemoryBytes), as the kernel's JitCodeCache does with the kernel's declared minimum.</summary>
    public bool Floor;

    static long Pending(long x, long cpu, long irqp, long jl) => jl << 8;
    static readonly Func<long, long, long, long, long> s_pending = Pending;
    static readonly Action<Delegate> s_warm = static d => ((Func<long, long, long, long, long>)d)(0, 0, 0, 0);

    public Harness(byte[] wasm, bool jit, bool background, bool fma)
    {
        _jit = jit;
        _fma = fma;
        _background = background;
        WasmModule module = BinaryModuleParser.ParseWasm(wasm, lazyFunctionBodies: true);
        var types = new TypesSpace(module);
        var imports = new IAddress?[module.Imports.Length];
        for (int i = 0; i < imports.Length; i++)
        {
            WasmModule.Import im = module.Imports[i];
            if (im.Desc is not WasmModule.ImportDesc.FuncDesc fd) throw new NotSupportedException(im.Name);
            var type = (FunctionType)types[fd.TypeIndex].Expansion;
            HostFunction.RawHostFunc f = (im.ModuleName, im.Name) switch
            {
                ("env", "host_write") => (_, a, _) => _out.Append(Encoding.UTF8.GetString(_memory!.Span(a[1].Data.Int64, (int)a[2].Data.Int64))),
                ("env", "host_now_ns") => (_, _, r) => r[0] = new Value((double)Stopwatch.GetTimestamp() * 1e9 / Stopwatch.Frequency),
                ("unkernel", "kw_host_jit_caps") => (_, _, r) => r[0] = new Value(_jit ? 1 | 16 | 32 | 128 | 512 | (_fma ? 64 : 0) : 0),
                ("unkernel", "kw_host_jit_compile") => (_, a, r) => r[0] = new Value(Compile(a[0].Data.Int64, a[1].Data.Int64, a[2].Data.Int32, a[3].Data.Int32)),
                ("unkernel", "kw_host_jit_free") => (_, a, _) => Free(a[0].Data.Int32),
                _ => throw new NotSupportedException($"{im.ModuleName}.{im.Name}"),
            };
            imports[i] = _runtime.AllocateHostFunction(im.ModuleName, im.Name, type, f);
        }
        _instance = _runtime.InstantiateModule(module, imports, new RuntimeOptions());
        WasmEngine.Get(_runtime).Attach(_instance, wasm);
        foreach (ExportInstance e in _instance.Exports)
        {
            if (e.Value is ExternalValue.Memory m) { _memAddr = m.Address; _memory = _runtime.RuntimeStore[m.Address]; }
            if (e.Value is ExternalValue.Table t) { _tableAddr = t.Address; _table = _runtime.RuntimeStore[t.Address]; }
        }
        if (_memory is null) throw new InvalidOperationException("no memory export");
    }

    FuncAddr Export(string name) => _instance.Exports.First(e => e.Name == name).Value is ExternalValue.Function f ? f.Address : throw new InvalidOperationException(name);

    public (int Status, double Ms, string Output) Run(byte[] elf, string[] argv)
    {
        _out.Clear();
        byte[] args = Encoding.UTF8.GetBytes(string.Join('\0', argv) + "\0");
        long buf = _runtime.Invoke(Export("kwh_buf"), [new Value((long)(elf.Length + args.Length))])[0].Data.Int64;
        elf.CopyTo(_memory.Span(buf, elf.Length));
        args.CopyTo(_memory.Span(buf + elf.Length, args.Length));
        var sw = Stopwatch.StartNew();
        int status = _runtime.Invoke(Export("kwh_run"), [new Value((long)elf.Length), new Value((long)args.Length), new Value(0)])[0].Data.Int32;
        return (status, sw.Elapsed.TotalMilliseconds, _out.ToString().Trim());
    }

    // What JitHost.Install does, without its statistics, cache and restore.
    int Compile(long ptr, long len, int slot, int flags)
    {
        try
        {
            byte[] bytes = _memory.Span(ptr, (int)len).ToArray();
            WasmModule module = BinaryModuleParser.ParseWasm(bytes, lazyFunctionBodies: true);
            var imports = new IAddress?[module.Imports.Length];
            for (int i = 0; i < imports.Length; i++)
            {
                WasmModule.Import im = module.Imports[i];
                imports[i] = im.Desc switch
                {
                    WasmModule.ImportDesc.MemDesc => _memAddr,
                    WasmModule.ImportDesc.TableDesc => _tableAddr,
                    _ => throw new InvalidOperationException($"the module imports {im.ModuleName}.{im.Name}"),
                };
            }
            ModuleInstance instance = _runtime.InstantiateModule(module, imports, new RuntimeOptions());
            FuncAddr f = instance.Exports.First(e => e.Name == "f").Value is ExternalValue.Function fn ? fn.Address : default;
            WasmEngine engine = WasmEngine.Get(_runtime);
            engine.Attach(instance, bytes, Floor ? new WasmSharedCode { MinimumMemoryBytes = (long)_memory.ByteLength } : null);
            bool queued = _background && engine.CompileInBackground(f, s_pending, s_warm);
            if (!queued && !engine.CompileNow(f)) return -1;
            List<Value> elements = _table!.Elements;
            _saved.TryAdd(slot, elements[slot]);
            elements[slot] = new Value(ValType.FuncRef, f.Value);
            Compiles++;
            return 0;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Console.Error.WriteLine($"compile into slot {slot} failed: {e.Message}");
            return -1;
        }
    }

    void Free(int slot)
    {
        if (_saved.Remove(slot, out Value stub)) _table!.Elements[slot] = stub;
    }
}
