using Computerwelt.Emulation.Python.Compilation;

namespace Computerwelt.Emulation.Python.Runtime;

/// <summary>Anything that can be called.</summary>
public abstract class PyCallable : PyObject
{
    /// <summary>The name reported in error messages and by <c>__name__</c>.</summary>
    public abstract string Name { get; }

    /// <inheritdoc />
    /// <remarks>
    /// A callable is hashable by identity, which is what lets a function be a dict key —
    /// a dispatch table keyed by function is an ordinary thing to write.
    /// </remarks>
    public override System.Numerics.BigInteger PyHash() =>
        System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);

    /// <inheritdoc />
    public override PyObject? GetAttribute(string name) =>
        name is "__name__" or "__qualname__" ? new PyStr(Name) : null;
}

/// <summary>A function defined in Python.</summary>
public sealed class PyFunction : PyCallable
{
    /// <summary>Creates a function from compiled code, its captured cells and its defaults.</summary>
    public PyFunction(CodeObject code, Dictionary<string, PyCell> closure, PyDict globals, PyDict? defaults = null)
    {
        Code = code;
        Closure = closure;
        Globals = globals;
        Defaults = defaults ?? new PyDict();
    }

    /// <summary>
    /// Default values, keyed by parameter name, evaluated once when the function was
    /// defined — which is why a mutable default is shared across calls.
    /// </summary>
    public PyDict Defaults { get; }

    /// <summary>The compiled body.</summary>
    public CodeObject Code { get; }

    /// <summary>The cells captured from enclosing scopes.</summary>
    public Dictionary<string, PyCell> Closure { get; }

    /// <summary>The module globals this function was defined in.</summary>
    public PyDict Globals { get; }

    /// <summary>The instance bound to this function, when accessed through one.</summary>
    public PyObject? BoundSelf { get; init; }

    /// <inheritdoc />
    public override string Name => Code.Name;

    /// <inheritdoc />
    public override string TypeName => "function";

    /// <inheritdoc />
    public override void MeasureMemory(MemoryMeter meter)
    {
        ArgumentNullException.ThrowIfNull(meter);

        meter.Follow(Defaults);
        meter.Follow(Globals);
        meter.Follow(BoundSelf);
        meter.FollowStorage(Code);

        // What `f.name = value` stored, and the defaults laid out by position.
        meter.FollowStorage(_fields);
        meter.FollowStorage(_defaultsByPosition);

        foreach (var cell in Closure.Values)
        {
            meter.Follow(cell.Value);
        }
    }

    /// <inheritdoc />
    public override string Repr() => $"<function {Code.Name}>";

    /// <summary>
    /// Returns a copy of this function bound to <paramref name="instance"/>, or the
    /// function itself when it already carries a receiver.
    /// </summary>
    /// <remarks>
    /// A bound method is not itself a descriptor, so storing one in a class body — as
    /// `__init__ = recorder.record` does — keeps the receiver it was bound to.
    /// </remarks>
    public PyFunction Bind(PyObject instance) =>
        BoundSelf is not null
            ? this
            : new(Code, Closure, Globals, Defaults) { BoundSelf = instance, _fields = _fields, _defaultsByPosition = DefaultsByPosition };

    private PyObject?[]? _defaultsByPosition;

    /// <summary>
    /// The default of each positional parameter, by position (null where there is none) —
    /// <see cref="Defaults"/> read once instead of by name on every call. Shared with the
    /// bound copies, so a method pays for it once.
    /// </summary>
    internal PyObject?[] DefaultsByPosition
    {
        get
        {
            if (_defaultsByPosition is { } known)
            {
                return known;
            }

            var declared = Code.Parameters.Parameters;
            var defaults = new PyObject?[declared.Count];

            for (var i = 0; i < declared.Count; i++)
            {
                if (Defaults.Count > 0 && Defaults.TryGetValue(new PyStr(declared[i].Name), out var value))
                {
                    defaults[i] = value;
                }
            }

            _defaultsByPosition = defaults;
            return defaults;
        }
    }

    /// <summary>
    /// Attributes a program has set on the function — <c>__wrapped__</c>, a renamed
    /// <c>__name__</c>, a counter a decorator keeps. Shared with the bound copies, so setting
    /// one through an instance is seen through the class.
    /// </summary>
    internal Dictionary<string, PyObject> Fields
    {
        // Made on first write: almost no function ever has an attribute set on it, and a
        // bound method is a copy made per method access.
        get => _fields ??= new(StringComparer.Ordinal);
        init => _fields = value;
    }

    private Dictionary<string, PyObject>? _fields;

    /// <inheritdoc />
    public override PyObject? GetAttribute(string name) =>
        _fields?.GetValueOrDefault(name)
        ?? (name == "__doc__" ? (Code.Doc is { } doc ? new PyStr(doc) : PyNone.Instance) : base.GetAttribute(name));

    /// <inheritdoc />
    public override bool SetAttribute(string name, PyObject value)
    {
        Fields[name] = value;
        return true;
    }

    /// <inheritdoc />
    public override bool DeleteAttribute(string name) =>
        Fields.Remove(name) ? true : throw new PyRaise(PyErrors.AttributeError(TypeName, name));
}

/// <summary>A function implemented in C#.</summary>
public class PyBuiltinFunction : PyCallable
{
    private readonly Func<PyObject[], PyDict?, PyObject> _implementation;

    /// <summary>Creates a builtin from a delegate taking positional and keyword arguments.</summary>
    public PyBuiltinFunction(string name, Func<PyObject[], PyDict?, PyObject> implementation)
    {
        Name = name;
        _implementation = implementation;
    }

    /// <summary>
    /// Creates a builtin that takes only positional arguments.
    /// </summary>
    /// <remarks>
    /// Passing a keyword to one of these is an error, not something to ignore: CPython's
    /// builtins written in C accept no keywords at all, and a script that spells an
    /// argument as a keyword needs to hear about it.
    /// </remarks>
    public PyBuiltinFunction(string name, Func<PyObject[], PyObject> implementation)
        : this(name, (arguments, keywords) =>
        {
            RejectKeywords(name, keywords);
            return implementation(arguments);
        })
    {
    }

    /// <summary>Raises when a positional-only builtin was given keyword arguments.</summary>
    internal static void RejectKeywords(string name, PyDict? keywords)
    {
        if (keywords is { Count: > 0 })
        {
            throw new PyRaise(PyErrors.TypeError($"{name}() takes no keyword arguments"));
        }
    }

    /// <inheritdoc />
    public override string Name { get; }

    /// <summary>
    /// What kind of callable this presents as.
    /// </summary>
    /// <remarks>
    /// Some of the standard library is written in Python upstream even where it is written
    /// in C# here — <c>asyncio.gather</c> among them — and a program that prints one sees
    /// the Python spelling.
    /// </remarks>
    public string Kind { get; init; } = "builtin_function_or_method";

    /// <summary>
    /// Whether this stands in for a Python function and so takes its receiver when it is
    /// found as a method.
    /// </summary>
    /// <remarks>
    /// A <c>builtin_function_or_method</c> is not a descriptor in CPython, so
    /// <c>__init__ = print</c> in a class body is called with the constructor's arguments
    /// and no <c>self</c>. The methods <c>@dataclass</c> synthesizes are written in Python
    /// upstream, so they bind — this flag tells the two apart.
    /// </remarks>
    public bool BindsAsMethod { get; init; }

    /// <inheritdoc />
    public override string TypeName => Kind;

    /// <inheritdoc />
    public override string Repr() =>
        Kind == "function"
            ? $"<function {Name} at 0x{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this):x8}>"
            : $"<built-in function {Name}>";

    /// <summary>Invokes the builtin.</summary>
    public PyObject Invoke(PyObject[] arguments, PyDict? keywords = null) =>
        _implementation(arguments, keywords);
}

/// <summary>A builtin bound to a receiver, as a method of a built-in type.</summary>
public sealed class PyBoundMethod : PyCallable
{
    private readonly Func<PyObject, PyObject[], PyDict?, PyObject>? _implementation;
    private readonly Func<PyObject, PyObject[], PyObject>? _positional;

    /// <summary>Creates a bound method taking only positional arguments.</summary>
    /// <remarks>
    /// The delegate is kept as given rather than wrapped in one that rejects keywords:
    /// a method is bound on every attribute access, and a wrapper would be a closure each time.
    /// </remarks>
    public PyBoundMethod(string name, PyObject receiver, Func<PyObject, PyObject[], PyObject> implementation)
    {
        Name = name;
        Receiver = receiver;
        _positional = implementation;
    }

    /// <summary>Creates a bound method over <paramref name="receiver"/>.</summary>
    public PyBoundMethod(string name, PyObject receiver, Func<PyObject, PyObject[], PyDict?, PyObject> implementation)
    {
        Name = name;
        Receiver = receiver;
        _implementation = implementation;
    }

    /// <inheritdoc />
    public override string Name { get; }

    /// <summary>The object the method was reached through.</summary>
    public PyObject Receiver { get; }

    /// <inheritdoc />
    public override string TypeName => "builtin_function_or_method";

    /// <inheritdoc />
    public override void MeasureMemory(MemoryMeter meter)
    {
        ArgumentNullException.ThrowIfNull(meter);

        // The name is the interpreter's own; the implementation may be a closure.
        meter.Follow(Receiver);
        meter.FollowStorage(_implementation);
        meter.FollowStorage(_positional);
    }

    /// <inheritdoc />
    public override string Repr() => $"<built-in method {Name} of {Receiver.TypeName} object>";

    /// <summary>The fewest positional arguments the method takes, when it checks.</summary>
    internal int Minimum { get; init; }

    /// <summary>The most positional arguments the method takes, when it checks.</summary>
    internal int Maximum { get; init; } = int.MaxValue;

    /// <summary>Invokes the method.</summary>
    public PyObject Invoke(PyObject[] arguments, PyDict? keywords = null)
    {
        if (arguments.Length < Minimum || arguments.Length > Maximum)
        {
            throw new PyRaise(BuiltinMethods.ArityError(Name, Receiver, arguments.Length, Minimum, Maximum));
        }

        if (_positional is { } positional)
        {
            PyBuiltinFunction.RejectKeywords(Name, keywords);
            return positional(Receiver, arguments);
        }

        return _implementation!(Receiver, arguments, keywords);
    }
}

/// <summary>
/// A mutable box holding a variable captured by a closure.
/// </summary>
/// <remarks>
/// Closures capture the variable, not its value: an inner function sees a later assignment
/// by the outer one. A cell is the indirection that makes that true.
/// </remarks>
public sealed class PyCell
{
    /// <summary>The current value, or null while unbound.</summary>
    public PyObject? Value { get; set; }
}

/// <summary>An iterator over a materialized sequence of values.</summary>
public class PyIterator : PyObject
{
    private readonly Func<PyObject?> _advance;

    /// <summary>Creates an iterator over <paramref name="values"/>.</summary>
    /// <param name="values">What to iterate.</param>
    /// <param name="typeName">
    /// The Python type name, which differs per source: <c>iter([])</c> is a
    /// <c>list_iterator</c> and <c>iter("")</c> a <c>str_iterator</c>. Scripts do check.
    /// </param>
    public PyIterator(IEnumerable<PyObject> values, string typeName = "iterator")
    {
        var enumerator = values.GetEnumerator();
        _advance = () => enumerator.MoveNext() ? enumerator.Current : null;
        TypeName = typeName;
    }

    /// <summary>
    /// Creates an iterator driven by a function rather than a sequence.
    /// </summary>
    /// <remarks>
    /// A C# iterator block cannot be re-entered — its state machine reports itself
    /// exhausted — and Python code reached through <c>iter(f, sentinel)</c> or a
    /// <c>__next__</c> can call <c>next</c> on the very iterator being advanced. A plain
    /// function has no such state to alias.
    /// </remarks>
    public PyIterator(Func<PyObject?> advance, string typeName)
    {
        _advance = advance;
        TypeName = typeName;
    }

    /// <inheritdoc />
    public override string TypeName { get; }

    /// <summary>
    /// A repr for an iterator that shows its state, such as <c>count(2, 2)</c>.
    /// </summary>
    /// <remarks>
    /// Most iterators print as an opaque object, but itertools' generators show their
    /// arguments — and <c>count</c> shows its current position rather than its start.
    /// </remarks>
    public Func<string>? Describe { get; init; }

    /// <inheritdoc />
    public override string Repr() => Describe?.Invoke() ?? $"<{TypeName} object>";

    /// <summary>Advances the iterator. Returns null when exhausted.</summary>
    public virtual PyObject? Next()
    {
        // An iterator over an iterator over an iterator advances by recursion.
        RecursionGuard.EnsureStack();
        VirtualMachine.Tick();
        return _advance();
    }

    /// <inheritdoc />
    public override IEnumerable<PyObject>? Iterate()
    {
        while (Next() is { } value)
        {
            yield return value;
        }
    }
}
