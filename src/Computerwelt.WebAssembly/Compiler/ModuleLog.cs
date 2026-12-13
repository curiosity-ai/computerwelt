using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Computerwelt.WebAssembly.Compiler;

/// <summary>
/// A diagnostic, off unless COMPUTERWELT_WASM_MODULE_LOG names a directory: every module
/// attached to an engine, by content. One line per attach in DIR/modules.tsv:
/// <c>sha256 \t bytes \t defined functions \t store address of each defined function (at
/// most 16; "first-last" past that)</c>, and the bytes of each small module (64 KiB or less:
/// kwemu's compiled blocks, not the kernel) as DIR/SHA256.wasm. With the store address in the
/// names the compiler gives its methods (wasm-function[N]@ADDR, wasm-function[N]-region[K]@ADDR),
/// it is what lets a profile of this engine be matched, module by module, with one of another
/// engine that ran the same bytes (bench/codegen-compare). Costs one static read when off.
/// </summary>
internal static class ModuleLog
{
    static readonly string? s_dir = Environment.GetEnvironmentVariable("COMPUTERWELT_WASM_MODULE_LOG");
    static readonly object s_lock = new();
    const int MaxKeptBytes = 64 * 1024;

    public static bool Enabled => s_dir is not null;

    public static void Attached(WasmInstanceData data)
    {
        if (s_dir is null) return;
        try
        {
            byte[] bytes = data.WireBytes;
            string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            int first = data.ImportedFunctionCount, count = data.Code.Length - first;
            var line = new StringBuilder();
            line.Append(hash).Append('\t').Append(bytes.Length.ToString(CultureInfo.InvariantCulture))
                .Append('\t').Append(count.ToString(CultureInfo.InvariantCulture)).Append('\t');
            if (count <= 16)
            {
                for (int i = first; i < data.Code.Length; i++)
                {
                    if (i > first) line.Append(',');
                    line.Append(data.Code[i].Address.Value.ToString(CultureInfo.InvariantCulture));
                }
            }
            else if (count > 0)
            {
                line.Append(data.Code[first].Address.Value.ToString(CultureInfo.InvariantCulture)).Append('-')
                    .Append(data.Code[^1].Address.Value.ToString(CultureInfo.InvariantCulture));
            }
            lock (s_lock)
            {
                Directory.CreateDirectory(s_dir);
                File.AppendAllText(Path.Combine(s_dir, "modules.tsv"), line.Append('\n').ToString());
                string wasm = Path.Combine(s_dir, hash + ".wasm");
                if (bytes.Length <= MaxKeptBytes && !File.Exists(wasm)) File.WriteAllBytes(wasm, bytes);
            }
        }
        catch (IOException e)
        {
            Console.Error.WriteLine("COMPUTERWELT_WASM_MODULE_LOG: " + e.Message);
        }
    }
}
