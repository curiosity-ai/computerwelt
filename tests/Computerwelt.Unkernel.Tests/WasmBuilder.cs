namespace Computerwelt.Unkernel.Tests;

/// <summary>Assembles small WebAssembly modules for the engine's tests (no text format here).</summary>
internal sealed class WasmBuilder
{
    public const byte I32 = 0x7f, I64 = 0x7e;

    readonly List<(byte[] Params, byte[] Results)> _types = [];
    readonly List<byte[]> _imports = [];
    readonly List<int> _funcTypes = [];
    int _importedFuncs;
    readonly List<byte[]> _bodies = [];
    readonly List<(string Name, byte Kind, int Index)> _exports = [];
    byte[]? _memory;
    byte[]? _table;
    readonly List<byte[]> _elements = [];

    public int Type(byte[] parameters, byte[] results)
    {
        for (int i = 0; i < _types.Count; i++)
        {
            if (_types[i].Params.AsSpan().SequenceEqual(parameters) && _types[i].Results.AsSpan().SequenceEqual(results)) return i;
        }
        _types.Add((parameters, results));
        return _types.Count - 1;
    }

    /// <summary>Imports env.memory: limits flags (1 max, 2 shared, 4 memory64), minimum and maximum pages.</summary>
    public WasmBuilder ImportMemory(int flags, long min, long max)
    {
        var b = new List<byte>();
        b.AddRange(Name("env"));
        b.AddRange(Name("memory"));
        b.Add(0x02);
        b.Add((byte)flags);
        b.AddRange(Uleb(min));
        if ((flags & 1) != 0) b.AddRange(Uleb(max));
        _imports.Add([.. b]);
        return this;
    }

    /// <summary>Imports a function (before any <see cref="Func"/>): its function index.</summary>
    public int ImportFunc(string module, string name, byte[] parameters, byte[] results)
    {
        var b = new List<byte>();
        b.AddRange(Name(module));
        b.AddRange(Name(name));
        b.Add(0x00);
        b.AddRange(Uleb(Type(parameters, results)));
        _imports.Add([.. b]);
        return _importedFuncs++;
    }

    /// <summary>Defines memory 0 and exports it as "memory".</summary>
    public WasmBuilder Memory(int flags, long min, long max)
    {
        var b = new List<byte> { (byte)flags };
        b.AddRange(Uleb(min));
        if ((flags & 1) != 0) b.AddRange(Uleb(max));
        _memory = [.. b];
        _exports.Add(("memory", 2, 0));
        return this;
    }

    /// <summary>Defines table 0 of funcref (flags 4: table64) holding <paramref name="funcs"/> from index 0.</summary>
    public WasmBuilder Table(int flags, params int[] funcs)
    {
        var b = new List<byte> { 0x70, (byte)flags };
        b.AddRange(Uleb(funcs.Length));
        if ((flags & 1) != 0) b.AddRange(Uleb(funcs.Length));
        _table = [.. b];
        var e = new List<byte> { 0x00 };
        // The offset expression: i64.const 0 for a table64, i32.const 0 otherwise.
        e.AddRange((flags & 4) != 0 ? [0x42, 0x00, 0x0b] : [0x41, 0x00, 0x0b]);
        e.AddRange(Uleb(funcs.Length));
        foreach (int f in funcs) e.AddRange(Uleb(f));
        _elements.Add([.. e]);
        return this;
    }

    /// <summary>Adds a function (body: its instructions, without locals or end) and exports it.</summary>
    public int Func(string? export, byte[] parameters, byte[] results, IEnumerable<byte> code, params (int Count, byte Type)[] locals)
    {
        _funcTypes.Add(Type(parameters, results));
        var body = new List<byte>();
        body.AddRange(Uleb(locals.Length));
        foreach (var (count, type) in locals)
        {
            body.AddRange(Uleb(count));
            body.Add(type);
        }
        body.AddRange(code);
        body.Add(0x0b);
        _bodies.Add([.. body]);
        int index = _importedFuncs + _funcTypes.Count - 1;
        if (export is not null) _exports.Add((export, 0, index));
        return index;
    }

    public byte[] Build()
    {
        var m = new List<byte> { 0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00 };
        Section(m, 1, Vec(_types.Count, i =>
        {
            var t = new List<byte> { 0x60 };
            t.AddRange(Uleb(_types[i].Params.Length));
            t.AddRange(_types[i].Params);
            t.AddRange(Uleb(_types[i].Results.Length));
            t.AddRange(_types[i].Results);
            return t;
        }));
        if (_imports.Count > 0) Section(m, 2, Vec(_imports.Count, i => _imports[i]));
        Section(m, 3, Vec(_funcTypes.Count, i => Uleb(_funcTypes[i])));
        if (_table is not null) Section(m, 4, Vec(1, _ => _table));
        if (_memory is not null) Section(m, 5, Vec(1, _ => _memory));
        Section(m, 7, Vec(_exports.Count, i =>
        {
            var e = new List<byte>();
            e.AddRange(Name(_exports[i].Name));
            e.Add(_exports[i].Kind);
            e.AddRange(Uleb(_exports[i].Index));
            return e;
        }));
        if (_elements.Count > 0) Section(m, 9, Vec(_elements.Count, i => _elements[i]));
        Section(m, 10, Vec(_bodies.Count, i =>
        {
            var b = new List<byte>();
            b.AddRange(Uleb(_bodies[i].Length));
            b.AddRange(_bodies[i]);
            return b;
        }));
        return [.. m];
    }

    static void Section(List<byte> m, byte id, List<byte> content)
    {
        m.Add(id);
        m.AddRange(Uleb(content.Count));
        m.AddRange(content);
    }

    static List<byte> Vec(int n, Func<int, IEnumerable<byte>> item)
    {
        var v = new List<byte>();
        v.AddRange(Uleb(n));
        for (int i = 0; i < n; i++) v.AddRange(item(i));
        return v;
    }

    static List<byte> Name(string s)
    {
        var b = new List<byte>();
        b.AddRange(Uleb(s.Length));
        b.AddRange(System.Text.Encoding.UTF8.GetBytes(s));
        return b;
    }

    public static List<byte> Uleb(long v)
    {
        var b = new List<byte>();
        ulong u = (ulong)v;
        do
        {
            byte x = (byte)(u & 0x7f);
            u >>= 7;
            b.Add(u != 0 ? (byte)(x | 0x80) : x);
        } while (u != 0);
        return b;
    }

    public static List<byte> Sleb(long v)
    {
        var b = new List<byte>();
        while (true)
        {
            byte x = (byte)(v & 0x7f);
            v >>= 7;
            if ((v == 0 && (x & 0x40) == 0) || (v == -1 && (x & 0x40) != 0))
            {
                b.Add(x);
                return b;
            }
            b.Add((byte)(x | 0x80));
        }
    }
}
