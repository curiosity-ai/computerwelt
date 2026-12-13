// Which of upstream's renderer imports Silk.NET's OpenGL ES binding covers.
//
// Upstream's guest GL renderer is virglrenderer compiled to wasm with
// emscripten (virgl.wasm, with virgl.mjs: the SDK's dist, not vendored here).
// Its imports are emscripten's GL layer over WebGL2 ("env" glXxx, the GLES 3
// entry points by name, and kw_glXxx: kw_virgl.c's wrappers of buffer calls
// that WebGL restricts), emscripten_webgl_* (the context), and a handful of
// WASI and syscall stubs. A port that runs the module in this repository's
// engine needs a host function per import; this maps each GL one onto the
// Silk.NET.OpenGLES method of that name, so what is left to write by hand is
// known before anything is written.
using System.Reflection;
using System.Text;

namespace Computerwelt.Unkernel.Gpu;

/// <summary>A wasm module's imports, and which GL ones Silk.NET.OpenGLES has a method for.</summary>
/// <param name="Imports">Every import, "module.name".</param>
/// <param name="Gl">The GL imports (glXxx and kw_glXxx).</param>
/// <param name="Covered">GL imports with a method of Silk.NET.OpenGLES's GL (Silk drops the type suffix: glUniform4fv is Uniform4, glGetIntegerv GetInteger, glEnableIndexedEXT the core Enable(index)).</param>
/// <param name="Extensions">Vendor-suffixed imports (EXT, OES, ARB, KHR) with no core counterpart: Silk.NET.OpenGLES.Extensions.* packages, where the driver has the extension.</param>
/// <param name="Missing">GL imports with neither.</param>
/// <param name="Other">The rest: the context, WASI, syscalls.</param>
public sealed record VirglImportReport(IReadOnlyList<string> Imports, IReadOnlyList<string> Gl, IReadOnlyList<string> Covered, IReadOnlyList<string> Extensions, IReadOnlyList<string> Missing, IReadOnlyList<string> Other);

/// <summary>Reads a wasm module's import section (no code is run) and maps its GL imports onto Silk.NET.OpenGLES.</summary>
public static class VirglImports
{
    /// <summary>The report for <paramref name="module"/>, a wasm binary.</summary>
    public static VirglImportReport Analyze(ReadOnlySpan<byte> module)
    {
        List<(string Module, string Name)> imports = ReadImports(module);
        HashSet<string> methods = typeof(Silk.NET.OpenGLES.GL).GetMethods(BindingFlags.Public | BindingFlags.Instance).Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        var gl = new List<string>();
        var covered = new List<string>();
        var extensions = new List<string>();
        var missing = new List<string>();
        var other = new List<string>();
        foreach ((string mod, string name) in imports)
        {
            string bare = name.StartsWith("kw_gl", StringComparison.Ordinal) ? name[5..] : name.StartsWith("gl", StringComparison.Ordinal) && name.Length > 2 && char.IsUpper(name[2]) ? name[2..] : "";
            if (bare.Length == 0)
            {
                other.Add($"{mod}.{name}");
                continue;
            }
            gl.Add(name);
            string vendor = Vendor.Match(bare).Value;
            string core = bare[..^vendor.Length];
            if (core.EndsWith("Indexed", StringComparison.Ordinal)) core = core[..^"Indexed".Length];
            if (methods.Contains(core) || methods.Contains(TypeSuffix.Replace(core, ""))) covered.Add(name);
            else if (vendor.Length > 0) extensions.Add(name);
            else missing.Add(name);
        }
        return new VirglImportReport([.. imports.Select(i => $"{i.Module}.{i.Name}")], gl, covered, extensions, missing, other);
    }

    static readonly System.Text.RegularExpressions.Regex Vendor = new("(EXT|OES|ARB|KHR)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The C API's type suffix, which Silk.NET folds into overloads.</summary>
    static readonly System.Text.RegularExpressions.Regex TypeSuffix = new("(i_v|i64_v|ui64v|i64v|uiv|iv|fv|ui|i|f|v)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    static List<(string, string)> ReadImports(ReadOnlySpan<byte> b)
    {
        if (b.Length < 8 || b[0] != 0 || b[1] != (byte)'a' || b[2] != (byte)'s' || b[3] != (byte)'m') throw new InvalidDataException("not a wasm module");
        var list = new List<(string, string)>();
        int i = 8;
        while (i < b.Length)
        {
            byte id = b[i++];
            int size = (int)Leb(b, ref i), end = i + size;
            if (id == 2)
            {
                uint n = Leb(b, ref i);
                for (uint k = 0; k < n; k++)
                {
                    string m = Name(b, ref i), name = Name(b, ref i);
                    byte kind = b[i++];
                    switch (kind)
                    {
                        case 0: Leb(b, ref i); break;
                        case 1: i++; Limits(b, ref i); break;
                        case 2: Limits(b, ref i); break;
                        case 3: i += 2; break;
                        case 4: i++; Leb(b, ref i); break;
                        default: throw new InvalidDataException($"import kind {kind}");
                    }
                    list.Add((m, name));
                }
                return list;
            }
            i = end;
        }
        return list;
    }

    static void Limits(ReadOnlySpan<byte> b, ref int i)
    {
        uint flags = Leb(b, ref i);
        Leb(b, ref i);
        if ((flags & 1) != 0) Leb(b, ref i);
    }

    static string Name(ReadOnlySpan<byte> b, ref int i)
    {
        int n = (int)Leb(b, ref i);
        string s = Encoding.UTF8.GetString(b.Slice(i, n));
        i += n;
        return s;
    }

    static uint Leb(ReadOnlySpan<byte> b, ref int i)
    {
        ulong r = 0;
        for (int shift = 0; ; shift += 7)
        {
            byte x = b[i++];
            r |= (ulong)(x & 0x7f) << shift;
            if (x < 0x80) return (uint)r;
        }
    }
}
