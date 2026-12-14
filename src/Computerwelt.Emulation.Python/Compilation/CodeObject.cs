using Computerwelt.Emulation.Python.Runtime;

namespace Computerwelt.Emulation.Python.Compilation;

/// <summary>
/// A compiled function, module or class body.
/// </summary>
/// <remarks>
/// Everything a frame needs to run is here and nothing that varies per call: the same code
/// object serves every invocation, which is what makes recursion and closures cheap.
/// </remarks>
public sealed class CodeObject
{
    /// <summary>Creates a code object.</summary>
    public CodeObject(string name, string fileName)
    {
        Name = name;
        FileName = fileName;
    }

    /// <summary>The function or module name, as tracebacks report it.</summary>
    public string Name { get; }

    /// <summary>The docstring, when the body opens with a string literal.</summary>
    public string? Doc { get; set; }

    /// <summary>The source file name.</summary>
    public string FileName { get; }

    /// <summary>The instruction stream.</summary>
    public List<Instruction> Instructions { get; } = [];

    /// <summary>The constant pool.</summary>
    public List<PyObject> Constants { get; } = [];

    /// <summary>Names referenced as globals, attributes, or operators.</summary>
    public List<string> Names { get; } = [];

    /// <summary>Local variable names, indexed by slot.</summary>
    public List<string> LocalNames { get; } = [];

    /// <summary>Names of the closure cells this code reads or writes.</summary>
    public List<string> CellNames { get; } = [];

    /// <summary>Nested code objects, referenced by <see cref="OpCode.MakeFunction"/>.</summary>
    public List<CodeObject> NestedCode { get; } = [];

    /// <summary>The declared parameters.</summary>
    public Parsing.ParameterList Parameters { get; set; } = Parsing.ParameterList.Empty;

    private Runtime.PyStr[]? _nameKeys;
    private Runtime.PyStr[]? _localKeys;

    /// <summary>
    /// <see cref="Names"/> as dictionary keys, built once.
    /// </summary>
    /// <remarks>
    /// A global read, write or delete looks its name up in a <c>dict</c>, which needs the
    /// name as a <c>str</c> object. Building that object per execution allocated once per
    /// instruction — for a name that cannot change between one execution and the next.
    /// </remarks>
    internal Runtime.PyStr NameKey(int index) =>
        (_nameKeys ??= new Runtime.PyStr[Names.Count])[index] ??= new Runtime.PyStr(Names[index]);

    /// <summary>The same, for <see cref="LocalNames"/>.</summary>
    internal Runtime.PyStr LocalKey(int index) =>
        (_localKeys ??= new Runtime.PyStr[LocalNames.Count])[index] ??= new Runtime.PyStr(LocalNames[index]);

    private int[]? _parameterSlots;

    /// <summary>
    /// The local slot each declared parameter binds to, in declaration order.
    /// </summary>
    /// <remarks>
    /// Resolved once and kept: binding a call otherwise searched <see cref="LocalNames"/>
    /// by string for every parameter, on every call, which is quadratic in a function's
    /// own size and paid per invocation.
    /// </remarks>
    private bool? _readsEnclosingCells;

    /// <summary>
    /// Whether running this code can read a cell it inherits: it loads, stores or deletes a
    /// cell, reads the implicit <c>__class__</c> cell, or defines code that does.
    /// </summary>
    /// <remarks>
    /// Every method inherits its class body's cells (the <c>__class__</c> cell
    /// zero-argument <c>super()</c> reads is one of them), and copying them into a fresh
    /// dictionary on each call is wasted work for the many methods that never look.
    /// </remarks>
    internal bool ReadsEnclosingCells
    {
        get
        {
            if (_readsEnclosingCells is { } known)
            {
                return known;
            }

            var reads = Instructions.Any(static i => i.OpCode is OpCode.LoadCell or OpCode.StoreCell
                    or OpCode.DeleteCell or OpCode.LoadClassCell)
                || NestedCode.Any(static nested => nested.ReadsEnclosingCells);

            _readsEnclosingCells = reads;
            return reads;
        }
    }

    internal int[] ParameterSlots
    {
        get
        {
            if (_parameterSlots is not null)
            {
                return _parameterSlots;
            }

            var declared = Parameters.Parameters;
            var slots = new int[declared.Count];

            for (var i = 0; i < declared.Count; i++)
            {
                slots[i] = FindLocal(declared[i].Name);
            }

            return _parameterSlots = slots;
        }
    }

    /// <summary>True when the body contains a <c>yield</c>, making calls produce a generator.</summary>
    public bool IsGenerator { get; set; }

    /// <summary>
    /// True for an <c>async def</c> body.
    /// </summary>
    /// <remarks>
    /// Calling one produces a coroutine rather than running the body: the deferral is the
    /// only observable difference in a runtime with no I/O to wait on, and it is what makes
    /// awaiting the same coroutine twice an error.
    /// </remarks>
    public bool IsCoroutine { get; set; }

    /// <summary>Adds a constant, reusing an existing slot when the value is already present.</summary>
    /// <remarks>
    /// Integers and strings — nearly every constant — are found through a dictionary;
    /// anything else by comparison against the other non-indexed constants. Scanning every
    /// constant for each new one made a hundred thousand literal cases quadratic to compile.
    /// </remarks>
    public int AddConstant(PyObject value)
    {
        var key = ConstantKey(value);

        if (key is not null && _constantIndex.TryGetValue(key.Value, out var known))
        {
            return known;
        }

        if (key is null)
        {
            foreach (var i in _unindexedConstants)
            {
                if (Constants[i].GetType() == value.GetType() && Constants[i].PyEquals(value))
                {
                    return i;
                }
            }
        }

        Constants.Add(value);
        var slot = Constants.Count - 1;

        if (key is not null)
        {
            _constantIndex[key.Value] = slot;
        }
        else
        {
            _unindexedConstants.Add(slot);
        }

        return slot;
    }

    private readonly Dictionary<(Type, object), int> _constantIndex = [];
    private readonly List<int> _unindexedConstants = [];

    /// <summary>The dictionary key of a constant that equals only what shares it, or null.</summary>
    private static (Type, object)? ConstantKey(PyObject value) => value switch
    {
        PyInt integer when value.GetType() == typeof(PyInt) => (typeof(PyInt), integer.Value),
        PyStr text when value.GetType() == typeof(PyStr) => (typeof(PyStr), text.Value),
        _ => null,
    };

    /// <summary>Adds a name, reusing an existing slot.</summary>
    public int AddName(string name) => Slot(Names, ref _nameIndex, name);

    /// <summary>Returns a local's slot, allocating one if needed.</summary>
    public int LocalSlot(string name) => Slot(LocalNames, ref _localIndex, name);

    /// <summary>A local's slot, or -1 when the code has no such local.</summary>
    /// <remarks>
    /// A short list is searched (faster than hashing for the usual handful of locals); a
    /// long one through the index, under a lock, since a code object can be run by more
    /// than one machine.
    /// </remarks>
    public int FindLocal(string name)
    {
        if (LocalNames.Count <= ShortList)
        {
            return LocalNames.IndexOf(name);
        }

        var index = _localIndex ??= new SlotIndex();

        lock (index)
        {
            for (; index.Synced < LocalNames.Count; index.Synced++)
            {
                index.Slots.TryAdd(LocalNames[index.Synced], index.Synced);
            }

            return index.Slots.TryGetValue(name, out var slot) ? slot : -1;
        }
    }

    /// <summary>Up to this many names, a linear search beats a dictionary.</summary>
    private const int ShortList = 16;

    private SlotIndex? _nameIndex;
    private SlotIndex? _localIndex;

    /// <summary>
    /// The slot of <paramref name="name"/> in an append-only list of names, appending it
    /// when absent. A dictionary follows the list, catching up on whatever was appended
    /// since: a linear search per lookup made a function of a hundred thousand parameters
    /// — or a module importing that many names — quadratic to compile.
    /// </summary>
    private static int Slot(List<string> names, ref SlotIndex? index, string name)
    {
        if (names.Count <= ShortList && names.IndexOf(name) is var found and >= 0)
        {
            return found;
        }

        index ??= new SlotIndex();

        lock (index)
        {
            return SlotLocked(names, index, name);
        }
    }

    private static int SlotLocked(List<string> names, SlotIndex index, string name)
    {
        for (; index.Synced < names.Count; index.Synced++)
        {
            index.Slots.TryAdd(names[index.Synced], index.Synced);
        }

        if (index.Slots.TryGetValue(name, out var slot))
        {
            return slot;
        }

        names.Add(name);
        index.Slots[name] = names.Count - 1;
        index.Synced = names.Count;
        return names.Count - 1;
    }

    /// <summary>A name-to-slot dictionary and how much of its list it has seen.</summary>
    private sealed class SlotIndex
    {
        public Dictionary<string, int> Slots { get; } = new(StringComparer.Ordinal);

        public int Synced { get; set; }
    }

    /// <summary>A human-readable disassembly, for debugging the compiler.</summary>
    public string Disassemble()
    {
        var builder = new System.Text.StringBuilder();
        builder.Append("code ").Append(Name).Append('\n');

        for (var i = 0; i < Instructions.Count; i++)
        {
            var instruction = Instructions[i];
            builder.Append(i.ToString("D4", System.Globalization.CultureInfo.InvariantCulture))
                .Append("  ").Append(instruction.OpCode.ToString().PadRight(20))
                .Append(instruction.Operand);

            switch (instruction.OpCode)
            {
                case OpCode.LoadConst when instruction.Operand < Constants.Count:
                    builder.Append("  (").Append(Constants[instruction.Operand].Repr()).Append(')');
                    break;

                case OpCode.LoadGlobal or OpCode.StoreGlobal or OpCode.LoadAttr or OpCode.StoreAttr
                    when instruction.Operand < Names.Count:
                    builder.Append("  (").Append(Names[instruction.Operand]).Append(')');
                    break;

                case OpCode.LoadLocal or OpCode.StoreLocal when instruction.Operand < LocalNames.Count:
                    builder.Append("  (").Append(LocalNames[instruction.Operand]).Append(')');
                    break;
            }

            builder.Append('\n');
        }

        return builder.ToString();
    }
}
