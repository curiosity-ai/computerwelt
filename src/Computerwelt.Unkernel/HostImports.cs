using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;
using WasmModule = Wacs.Core.Module;

namespace Computerwelt.Unkernel;

/// <summary>
/// A host function: arguments in, results out (the engine's span calling
/// convention: slices of the calling thread's scratch, valid for the call only).
/// </summary>
internal delegate void HostFunc(ReadOnlySpan<Value> args, Span<Value> results);

/// <summary>The host functions a kernel instance imports, by module and name.</summary>
internal sealed class HostImports
{
    readonly Dictionary<(string Module, string Name), HostFunc> _funcs = [];

    public void Add(string module, string name, HostFunc func) => _funcs[(module, name)] = func;

    public bool Contains(string module, string name) => _funcs.ContainsKey((module, name));

    /// <summary>The function registered as <paramref name="module"/>.<paramref name="name"/>.</summary>
    public HostFunc Get(string module, string name) => _funcs[(module, name)];

    /// <summary>
    /// Resolves every import of <paramref name="module"/>: functions from this
    /// table, memories from <paramref name="memory"/>. An import the host
    /// lacks is stubbed as js/core/kernel.ts does: a device probe
    /// (wasm_driver_*_init) answers -ENODEV, so the kernel registers nothing
    /// for it, and anything else traps when called.
    /// </summary>
    public IAddress?[] Resolve(WasmRuntime runtime, WasmModule module, MemAddr memory, List<string> missing)
    {
        var types = new TypesSpace(module);
        var result = new IAddress?[module.Imports.Length];
        for (int i = 0; i < module.Imports.Length; i++)
        {
            WasmModule.Import import = module.Imports[i];
            switch (import.Desc)
            {
                case WasmModule.ImportDesc.MemDesc:
                    result[i] = memory;
                    break;
                case WasmModule.ImportDesc.FuncDesc fd:
                {
                    var type = (FunctionType)types[fd.TypeIndex].Expansion;
                    if (!_funcs.TryGetValue((import.ModuleName, import.Name), out HostFunc? f))
                    {
                        missing.Add(import.ModuleName + "." + import.Name);
                        string name = import.Name;
                        bool probe = import.ModuleName == "unkernel" && name.StartsWith("wasm_driver_", StringComparison.Ordinal) && name.EndsWith("_init", StringComparison.Ordinal);
                        f = probe
                            ? (_, r) => r[0] = type.ResultType.Types[0] == ValType.I64 ? new Value(-19L) : new Value(-19)
                            : (_, _) => throw new InvalidOperationException($"unresolved kernel import {import.ModuleName}.{name} called");
                    }
                    HostFunc func = f;
                    result[i] = runtime.AllocateSpanHostFunction(import.ModuleName, import.Name, type, (_, a, r) => func(a, r));
                    break;
                }
                default:
                    throw new NotSupportedException($"kernel import {import.ModuleName}.{import.Name}: only functions and the memory are supported");
            }
        }
        return result;
    }
}
