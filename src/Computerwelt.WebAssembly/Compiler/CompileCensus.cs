using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Computerwelt.WebAssembly.Compiler;

/// <summary>
/// A diagnostic, off unless COMPUTERWELT_WASM_CENSUS names a file: how the IL compiler
/// lowered each instruction it compiled, counted per instruction compiled (not per
/// execution). "generic:" is the interpreter fallback (an instruction executed through
/// the operand stack), "simd-call:" a WasmSimd method RyuJIT is not asked to inline,
/// "helper:" and "runtime:" calls of RuntimeWasm. Written when the process exits,
/// sorted by count.
/// </summary>
internal static class CompileCensus
{
    static readonly string? s_path = Environment.GetEnvironmentVariable("COMPUTERWELT_WASM_CENSUS");
    static readonly ConcurrentDictionary<string, long> s_counts = new();

    public static bool Enabled => s_path is not null;

    static CompileCensus()
    {
        if (s_path is null) return;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Write();
    }

    public static void Count(string what)
    {
        if (s_path is null) return;
        s_counts.AddOrUpdate(what, 1, static (_, n) => n + 1);
    }

    public static void CountCall(string kind, MethodInfo method)
    {
        if (s_path is null) return;
        bool inline = (method.MethodImplementationFlags & MethodImplAttributes.AggressiveInlining) != 0;
        Count((inline ? kind + "-inline:" : kind + "-call:") + method.Name);
    }

    public static void Write()
    {
        if (s_path is null) return;
        File.WriteAllLines(s_path, s_counts.OrderByDescending(p => p.Value).Select(p => $"{p.Value,10} {p.Key}"));
    }
}
