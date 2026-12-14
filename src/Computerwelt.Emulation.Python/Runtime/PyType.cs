using Computerwelt.Emulation.Python.Builtins;

namespace Computerwelt.Emulation.Python.Runtime;

/// <summary>
/// A built-in type, as a first-class object.
/// </summary>
/// <remarks>
/// <c>type(x) is int</c> and <c>isinstance(x, int)</c> both require the name <c>int</c> to
/// denote one identity that is also callable as a constructor. Modelling built-in types as
/// plain functions — the obvious shortcut — makes both of those false.
/// </remarks>
public sealed class PyType : PyCallable
{
    private readonly Func<PyObject[], PyDict?, PyObject> _construct;
    private readonly Func<PyObject, bool> _matches;

    /// <summary>Creates a type with a constructor and an instance test.</summary>
    public PyType(string name, Func<PyObject, bool> matches, Func<PyObject[], PyDict?, PyObject> construct)
    {
        Name = name;
        _matches = matches;
        _construct = construct;
    }

    /// <inheritdoc />
    public override string Name { get; }

    /// <inheritdoc />
    public override string TypeName => "type";

    /// <inheritdoc />
    public override string Repr() => $"<class '{Name}'>";

    /// <inheritdoc />
    /// <remarks>
    /// <c>list[int]</c> is a type annotation, not an operation: subscripting a type yields
    /// the type itself, which is all a runtime that erases annotations needs it to mean.
    /// </remarks>
    public override PyObject GetItem(PyObject index)
    {
        _ = index;
        return this;
    }

    /// <inheritdoc />
    public override bool PyEquals(PyObject other) => ReferenceEquals(this, other);

    /// <inheritdoc />
    public override System.Numerics.BigInteger PyHash() =>
        new(StringComparer.Ordinal.GetHashCode(Name));

    /// <inheritdoc />
    public override PyObject? GetAttribute(string name)
    {
        if (name is "__name__" or "__qualname__")
        {
            return new PyStr(Name);
        }

        // A type built by a module may carry its own type-level members, such as an
        // alternative constructor.
        if (Members.TryGetValue(name, out var member))
        {
            return member;
        }

        // CPython disables the inherited classmethod on Counter, and it is reachable from
        // the type as well as from an instance.
        if (Name == "Counter" && name == "fromkeys")
        {
            return new PyBuiltinFunction("fromkeys", static _ =>
                throw new PyRaise(new PyException(
                    PyExceptionType.NotImplementedError,
                    "Counter.fromkeys() is undefined.  Use Counter(iterable) instead.")));
        }

        // `int.from_bytes(data, byteorder, signed=False)`.
        if (Name == "int" && name == "from_bytes")
        {
            return new PyBuiltinFunction("from_bytes", (arguments, keywords) =>
            {
                var order = arguments.Length > 1 ? arguments[1] : keywords?.Entries.FirstOrDefault(static e => e.Key.Display() == "byteorder").Value;
                var signed = (arguments.Length > 2 ? arguments[2] : keywords?.Entries.FirstOrDefault(static e => e.Key.Display() == "signed").Value)?.IsTruthy() ?? false;
                var data = arguments.Length > 0 ? arguments[0] : throw new PyRaise(PyErrors.TypeError(
                    "from_bytes() missing required argument 'bytes' (pos 1)"));

                var raw = data switch
                {
                    PyBytes bytes => bytes.Value,
                    _ => [.. (data.Iterate() ?? throw new PyRaise(PyErrors.TypeError(
                        $"cannot convert '{data.TypeName}' object to bytes"))).Select(static b => BuiltinNamespace.RequireByte(b))],
                };

                var little = order?.Display() switch
                {
                    "little" => true,
                    "big" => false,
                    null => false,
                    _ => throw new PyRaise(PyErrors.ValueError("byteorder must be either 'little' or 'big'")),
                };

                return PyInt.From(new System.Numerics.BigInteger(raw, isUnsigned: !signed, isBigEndian: !little));
            });
        }

        // `bytes.fromhex(...)` and `dict.fromkeys(...)` are reached through the type, not
        // an instance.
        if (Name == "bytes" && name == "fromhex")
        {
            return new PyBuiltinFunction("fromhex", static arguments => TypeRegistry.FromHex(arguments[0].Display()));
        }

        if (Name == "bytearray" && name == "fromhex")
        {
            return new PyBuiltinFunction("fromhex", static arguments => new PyByteArray(TypeRegistry.FromHex(arguments[0].Display()).Value));
        }

        // `dict.fromkeys(...)` is reached through the type, not an instance.
        if (Name == "dict" && name == "fromkeys")
        {
            return new PyBuiltinFunction("fromkeys", static arguments =>
            {
                var dict = new PyDict();
                var value = arguments.Length > 1 ? arguments[1] : PyNone.Instance;

                foreach (var key in VirtualMachine.RequireIterable(arguments[0]))
                {
                    dict.Set(key, value);
                }

                return dict;
            });
        }

        return null;
    }

    /// <summary>Type-level attributes beyond the built-in ones, by name.</summary>
    public Dictionary<string, PyObject> Members { get; } = new(StringComparer.Ordinal);

    /// <summary>Constructs an instance.</summary>
    public PyObject Construct(PyObject[] arguments, PyDict? keywords) => _construct(arguments, keywords);

    /// <summary>True when <paramref name="value"/> is an instance of this type.</summary>
    public bool Matches(PyObject value) => _matches(value);
}

/// <summary>The built-in type objects, and the mapping from a value to its type.</summary>
public static class TypeRegistry
{
    private static readonly Dictionary<string, PyType> BuiltIn = new(StringComparer.Ordinal);

    // Types made for host values on demand, and the process-wide ones a module registers
    // (numpy's ndarray). Kept apart from the built-ins: every run's builtins are copied from
    // those, and a type one run caused to exist must not appear among another run's names.
    private static readonly Dictionary<string, PyType> Hosted = new(StringComparer.Ordinal);

    /// <summary>
    /// Every built-in type, by name. Fixed once the registry is initialised: it is copied into
    /// every run's builtins, so nothing a run does may add to it.
    /// </summary>
    public static IReadOnlyDictionary<string, PyType> All => BuiltIn;

    private static PyType Define(string name, Func<PyObject, bool> matches, Func<PyObject[], PyDict?, PyObject> construct)
    {
        var type = new PyType(name, matches, construct);
        BuiltIn[name] = type;
        return type;
    }

    /// <summary>
    /// Registers a process-wide type object as the type of host values named
    /// <paramref name="type"/>'s name. Only for a type with no per-run state: every run that
    /// asks <c>type(x)</c> of such a value gets this one object.
    /// </summary>
    internal static void RegisterHosted(PyType type)
    {
        lock (Hosted)
        {
            Hosted.TryAdd(type.Name, type);
        }
    }

    /// <summary><c>object</c>.</summary>
    public static PyType Object { get; } = Define("object", static _ => true, static (_, _) => PyNone.Instance);

    /// <summary><c>type</c>.</summary>
    public static PyType Type { get; } = Define(
        "type",
        static value => value is PyType or PyClass or PyExceptionType or PyNamedTupleType,
        static (arguments, keywords) =>
        {
            // `type(x)` asks what something is; `type(name, bases, namespace)` makes a new
            // class, which is how a decorator or a factory builds one at runtime.
            if (arguments.Length == 3)
            {
                // CPython validates name, then bases, then the namespace — and only then
                // complains about keywords, which is why the order matters here.
                var name = arguments[0] switch
                {
                    PyStr text => text.Value,
                    var bad => throw new PyRaise(PyErrors.TypeError(
                        $"type.__new__() argument 1 must be str, not {Clinic(bad)}")),
                };

                if (arguments[1] is not PyTuple)
                {
                    throw new PyRaise(PyErrors.TypeError(
                        $"type.__new__() argument 2 must be tuple, not {Clinic(arguments[1])}"));
                }

                if (arguments[2] is not PyDict namespaceDict)
                {
                    throw new PyRaise(PyErrors.TypeError(
                        $"type.__new__() argument 3 must be dict, not {Clinic(arguments[2])}"));
                }

                // Keywords reach `__init_subclass__`, which takes none — so the complaint
                // names the class being built rather than `type`.
                if (keywords is { Count: > 0 })
                {
                    throw new PyRaise(PyErrors.TypeError(
                        $"{name}.__init_subclass__() takes no keyword arguments"));
                }

                // The namespace is copied, so later edits to the caller's dict do not
                // reach into the class.
                var members = new PyDict();

                foreach (var (key, value) in namespaceDict.Entries)
                {
                    members.Set(key, value);
                }

                var bases = ((PyTuple)arguments[1]).Items;
                var machine = bases.OfType<PyClass>().Select(static b => b.Machine).FirstOrDefault(static m => m is not null);

                return new PyClass(name, members, bases, machine);
            }

            if (arguments.Length != 1)
            {
                PyBuiltinFunction.RejectKeywords("type", keywords);
                throw new PyRaise(PyErrors.TypeError("type() takes 1 or 3 arguments"));
            }

            PyBuiltinFunction.RejectKeywords("type", keywords);
            return Of(arguments[0]);
        });

    /// <summary>Names a value's type the way the argument clinic does: <c>None</c>, not <c>NoneType</c>.</summary>
    private static string Clinic(PyObject value) => value is PyNone ? "None" : value.TypeName;

    /// <summary><c>NoneType</c>.</summary>
    public static PyType NoneType { get; } = Define(
        "NoneType", static value => value is PyNone, static (_, _) => PyNone.Instance);

    /// <summary><c>bool</c>.</summary>
    public static PyType Bool { get; } = Define(
        "bool",
        static value => value is PyBool,
        static (arguments, _) => PyBool.Of(arguments.Length > 0 && arguments[0].IsTruthy()));

    /// <summary><c>int</c>. <c>bool</c> is a subtype, so a bool is an int.</summary>
    public static PyType Int { get; } = Define(
        "int", static value => value is PyInt, static (arguments, keywords) => Builtins.Conversions.ToInt(arguments, keywords));

    /// <summary><c>float</c>.</summary>
    public static PyType Float { get; } = Define(
        "float", static value => value is PyFloat, static (arguments, _) => Builtins.Conversions.ToFloat(arguments));

    /// <summary><c>str</c>.</summary>
    public static PyType Str { get; } = Define("str", static value => value is PyStr, BuildStr);

    /// <summary><c>bytes</c>.</summary>
    public static PyType Bytes { get; } = Define(
        "bytes",
        static value => value is PyBytes,
        static (arguments, keywords) => Builtins.Conversions.ToBytes(arguments, keywords));

    /// <summary><c>complex</c>.</summary>
    public static PyType Complex { get; } = Define(
        "complex",
        static value => value is PyComplex,
        static (arguments, keywords) => PyComplex.Construct(arguments, keywords));

    /// <summary><c>bytearray</c>.</summary>
    public static PyType ByteArray { get; } = Define(
        "bytearray",
        static value => value is PyByteArray,
        static (arguments, keywords) => PyByteArray.Construct(arguments, keywords));

    /// <summary><c>list</c>.</summary>
    public static PyType List { get; } = Define(
        "list",
        static value => value is PyList,
        static (arguments, _) => new PyList(
            arguments.Length == 0 ? [] : VirtualMachine.RequireIterable(arguments[0]).ToList()));

    /// <summary><c>tuple</c>.</summary>
    public static PyType Tuple { get; } = Define(
        "tuple",
        static value => value is PyTuple,
        static (arguments, _) => new PyTuple(
            arguments.Length == 0 ? [] : VirtualMachine.RequireIterable(arguments[0]).ToList()));

    /// <summary><c>set</c>.</summary>
    public static PyType Set { get; } = Define(
        "set",
        static value => value is PySet { IsFrozen: false },
        static (arguments, _) => new PySet(
            arguments.Length == 0 ? [] : VirtualMachine.RequireIterable(arguments[0])));

    /// <summary><c>frozenset</c>.</summary>
    public static PyType FrozenSet { get; } = Define(
        "frozenset",
        static value => value is PySet { IsFrozen: true },
        static (arguments, _) => new PySet(
            arguments.Length == 0 ? [] : VirtualMachine.RequireIterable(arguments[0]))
        {
            IsFrozen = true,
        });

    /// <summary><c>dict</c>.</summary>
    public static PyType Dict { get; } = Define("dict", static value => value is PyDict, BuildDict);

    /// <summary><c>range</c>.</summary>
    public static PyType Range { get; } = Define("range", static value => value is PyRange, BuildRange);

    /// <summary><c>slice</c>.</summary>
    public static PyType Slice { get; } = Define(
        "slice",
        static value => value is PySlice,
        static (arguments, _) => arguments.Length switch
        {
            0 => throw new PyRaise(PyErrors.TypeError("slice expected at least 1 argument, got 0")),
            1 => new PySlice(null, arguments[0], null),
            2 => new PySlice(arguments[0], arguments[1], null),
            3 => new PySlice(arguments[0], arguments[1], arguments[2]),
            _ => throw new PyRaise(PyErrors.TypeError(
                $"slice expected at most 3 arguments, got {arguments.Length}")),
        });

    /// <summary><c>property</c>: <c>property(fget, fset, fdel, doc)</c>, usually as a decorator.</summary>
    public static PyType Property { get; } = Define(
        "property",
        static value => value is PyProperty,
        static (arguments, keywords) =>
        {
            PyObject? Argument(int position, string name) =>
                arguments.Length > position
                    ? arguments[position]
                    : keywords is not null && keywords.TryGetValue(new PyStr(name), out var value) ? value : null;

            if (arguments.Length > 4)
            {
                throw new PyRaise(PyErrors.TypeError($"property expected at most 4 arguments, got {arguments.Length}"));
            }

            return new PyProperty(Argument(0, "fget"), Argument(1, "fset"), Argument(2, "fdel"), Argument(3, "doc"));
        });

    /// <summary><c>classmethod</c>.</summary>
    public static PyType ClassMethod { get; } = Define(
        "classmethod",
        static value => value is PyClassMethod,
        static (arguments, keywords) =>
        {
            PyBuiltinFunction.RejectKeywords("classmethod", keywords);
            Arity.Exact("classmethod", arguments, 1);
            return new PyClassMethod(arguments[0]);
        });

    /// <summary><c>staticmethod</c>.</summary>
    public static PyType StaticMethod { get; } = Define(
        "staticmethod",
        static value => value is PyStaticMethod,
        static (arguments, keywords) =>
        {
            PyBuiltinFunction.RejectKeywords("staticmethod", keywords);
            Arity.Exact("staticmethod", arguments, 1);
            return new PyStaticMethod(arguments[0]);
        });

    /// <summary><c>function</c>.</summary>
    public static PyType Function { get; } = Define(
        "function",
        static value => value is PyFunction,
        static (_, _) => throw new PyRaise(PyErrors.TypeError("cannot create 'function' instances")));

    /// <summary><c>generator</c>.</summary>
    public static PyType Generator { get; } = Define(
        "generator",
        static value => value is PyGenerator,
        static (_, _) => throw new PyRaise(PyErrors.TypeError("cannot create 'generator' instances")));

    /// <summary>The type object for a value.</summary>
    public static PyObject Of(PyObject value) => value switch
    {
        // A user-defined instance reports its own class, and a class reports `type`.
        PyInstance instance => instance.Class,
        PyException exception => (PyObject?)exception.UserClass ?? exception.ExceptionType,
        PyClass or PyType or PyExceptionType => Type,
        PyBool => Bool,
        PyInt => Int,
        PyFloat => Float,
        PyStr => Str,
        PyBytes => Bytes,
        PyByteArray => ByteArray,
        PyComplex => Complex,
        PyList => List,
        PyCounter => PyCounter.Type,
        // A defaultdict reports the type object its own module made, so `type(d) is
        // defaultdict` holds within an interpreter without sharing one across them.
        Modules.PyDefaultDict defaults => defaults.Type,
        PyDeque => PyDeque.Type,
        // A named tuple reports its own class, which is what makes `type(p) is Point` hold.
        PyNamedTuple named => named.Type,
        PyTuple => Tuple,
        PySet { IsFrozen: true } => FrozenSet,
        PySet => Set,
        PyDict => Dict,
        PyRange => Range,
        PySlice => Slice,
        PyNone => NoneType,
        PyFunction => Function,
        PyGenerator => Generator,
        // A host record names its own type; the type object is made on demand and cached,
        // so `type(x) is type(y)` holds for two records of the same shape.
        PyDataclass record => Named(record.Name),
        // A module's class (Decimal, Fraction, ZoneInfo, ...) names its own type object,
        // which may be per run, so `type(x) is decimal.Decimal` holds within a run.
        IPyHostTyped hosted => hosted.Type,
        // Anything else answers with a type object named for itself, made on demand and
        // cached, so `type(x) is type(y)` holds for two values of the same host type.
        _ => Named(value.TypeName),
    };

    /// <summary>Gets, creating if needed, the type object for a host-supplied name.</summary>
    private static PyType Named(string name)
    {
        if (BuiltIn.TryGetValue(name, out var builtIn))
        {
            return builtIn;
        }

        lock (Hosted)
        {
            if (Hosted.TryGetValue(name, out var known))
            {
                return known;
            }

            var type = new PyType(
                name,
                value => value.TypeName == name,
                static (_, _) =>
                throw new PyRaise(PyErrors.TypeError("cannot create instances of a host type")));

            Hosted[name] = type;
            return type;
        }
    }

    /// <summary>
    /// Parses <c>bytes.fromhex</c>'s argument: hex digit pairs, optionally separated by
    /// spaces, but never split across one.
    /// </summary>
    internal static PyBytes FromHex(string text)
    {
        var bytes = new List<byte>();

        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                continue;
            }

            if (!Uri.IsHexDigit(text[i]))
            {
                throw new PyRaise(PyErrors.ValueError(
                    $"non-hexadecimal number found in fromhex() arg at position {i}"));
            }

            if (i + 1 == text.Length)
            {
                throw new PyRaise(PyErrors.ValueError(
                    "fromhex() arg must contain an even number of hexadecimal digits"));
            }

            if (!Uri.IsHexDigit(text[i + 1]))
            {
                throw new PyRaise(PyErrors.ValueError(
                    $"non-hexadecimal number found in fromhex() arg at position {i + 1}"));
            }

            bytes.Add(Convert.ToByte(text.Substring(i, 2), 16));
            i++;
        }

        return new PyBytes([.. bytes]);
    }

    /// <summary>True when <paramref name="value"/> is an instance of <paramref name="type"/>.</summary>
    public static bool IsInstance(PyObject value, PyObject type)
    {
        switch (type)
        {
            case PyTuple tuple:
            {
                // A tuple of types may nest tuples, as deep as a loop builds it; CPython
                // charges each level to the recursion limit, and so does this.
                using var level = RecursionGuard.Descend();
                return tuple.Items.Any(item => IsInstance(value, item));
            }

            case PyExceptionType exceptionType:
                return value is PyException exception && exception.IsInstanceOf(exceptionType);

            case PyClass pyClass:
                return value switch
                {
                    PyInstance instance => instance.Class.IsSubclassOf(pyClass),
                    PyException raised => pyClass.ExceptionType is { } exceptionType && raised.IsInstanceOf(exceptionType),
                    _ => false,
                };

            case PyNamedTupleType namedTuple:
                return value is PyNamedTuple named && ReferenceEquals(named.Type, namedTuple);

            case PyType builtin:
                // `bool` is a subtype of `int`, so a bool satisfies both.
                if (ReferenceEquals(builtin, Int) && value is PyBool)
                {
                    return true;
                }

                // A class that names an interface (`class M(Mapping)`) is one of it.
                if (value is PyInstance declaring && declaring.Class.Mro.Any(c => c.Bases.Contains(builtin)))
                {
                    return true;
                }

                // An instance of a class extending a built-in is an instance of the built-in.
                if (value is PyInstance { BuiltinValue: { } inner } && !ReferenceEquals(builtin, Object))
                {
                    return builtin.Matches(inner) && !ReferenceEquals(builtin, Bool);
                }

                return builtin.Matches(value);

            // A class object a module supplies — the datetime types among them — answers
            // for itself.
            case Modules.DatetimeModule.IPyClassLike classLike:
                return classLike.Matches(value);

            // A value that is plainly not a type — a string, a number, a container — is a
            // mistake in the call rather than a false answer. Anything else that acts as a
            // constructor is left to answer for itself.
            case PyStr or PyInt or PyFloat or PyList or PyDict or PySet or PyNone or PyBytes:
                throw new PyRaise(PyErrors.TypeError(
                    "isinstance() arg 2 must be a type, a tuple of types, or a union"));

            default:
                return false;
        }
    }

    private static PyObject BuildDict(PyObject[] arguments, PyDict? keywords)
    {
        var dict = new PyDict();

        if (arguments.Length > 0)
        {
            // A mapping is copied entry by entry; anything else is read as a sequence of
            // pairs.
            // A module's mapping type (ChainMap, mappingproxy) copies as the dict it presents.
            var source = arguments[0] as PyDict ?? (arguments[0] as IPyMapping)?.Snapshot();

            if (source is not null)
            {
                foreach (var (key, value) in source.Entries)
                {
                    dict.Set(key, value);
                }
            }
            else
            {
                var index = 0;

                foreach (var pair in VirtualMachine.RequireIterable(arguments[0]))
                {
                    var items = VirtualMachine.RequireIterable(pair).ToList();

                    // Each element must be a two-item sequence; anything else is the
                    // error CPython reports rather than a host index failure.
                    if (items.Count != 2)
                    {
                        throw new PyRaise(PyErrors.ValueError(
                            $"dictionary update sequence element #{index} has length {items.Count}; 2 is required"));
                    }

                    dict.Set(items[0], items[1]);
                    index++;
                }
            }
        }

        if (keywords is not null)
        {
            foreach (var (key, value) in keywords.Entries)
            {
                dict.Set(key, value);
            }
        }

        return dict;
    }

    /// <summary>
    /// Builds a <c>str</c>: the display of one object, or a decoding of a bytes-like one.
    /// </summary>
    /// <remarks>
    /// CPython reaches this by two different routes, and their arity messages differ — the
    /// vectorcall fast path is taken when there are no keywords, the argument clinic parser
    /// otherwise. Scripts see both wordings, so both are reproduced.
    /// </remarks>
    private static PyObject BuildStr(PyObject[] arguments, PyDict? keywords)
    {
        string[] names = ["object", "encoding", "errors"];
        var keywordCount = keywords?.Entries.Count() ?? 0;

        if (keywordCount == 0 && arguments.Length > names.Length)
        {
            throw new PyRaise(PyErrors.TypeError(
                $"str expected at most {names.Length} arguments, got {arguments.Length}"));
        }

        if (arguments.Length + keywordCount > names.Length)
        {
            throw new PyRaise(PyErrors.TypeError(
                $"str() takes at most {names.Length} arguments ({arguments.Length + keywordCount} given)"));
        }

        var given = new PyObject?[names.Length];

        for (var i = 0; i < arguments.Length; i++)
        {
            given[i] = arguments[i];
        }

        foreach (var (key, value) in keywords?.Entries ?? [])
        {
            var position = Array.IndexOf(names, key.Display());

            if (position < 0)
            {
                throw new PyRaise(PyErrors.TypeError(
                    $"str() got an unexpected keyword argument '{key.Display()}'"));
            }

            if (given[position] is not null)
            {
                throw new PyRaise(PyErrors.TypeError(
                    $"argument for str() given by name ('{names[position]}') and position ({position + 1})"));
            }

            given[position] = value;
        }

        // A missing object is the empty string even when a codec was named — there is
        // nothing to decode, so the decoding arguments are never looked at.
        if (given[0] is null)
        {
            return new PyStr(string.Empty);
        }

        if (given[1] is null && given[2] is null)
        {
            return new PyStr(given[0]!.Display());
        }

        var source = given[0] switch
        {
            PyBytes bytes => bytes.Value,
            PyStr => throw new PyRaise(PyErrors.TypeError("decoding str is not supported")),
            var other => throw new PyRaise(PyErrors.TypeError(
                $"decoding to str: need a bytes-like object, {other!.TypeName} found")),
        };

        return new PyStr(Codecs.Decode(source, Codec(given[1], "encoding", "utf-8"), Codec(given[2], "errors", "strict")));
    }

    /// <summary>Reads a codec name argument, which must be a string when it is given at all.</summary>
    private static string Codec(PyObject? value, string name, string fallback) => value switch
    {
        null => fallback,
        PyStr text => text.Value,
        _ => throw new PyRaise(PyErrors.TypeError($"str() argument '{name}' must be str, not {value.TypeName}")),
    };

    private static PyObject BuildRange(PyObject[] arguments, PyDict? keywords)
    {
        _ = keywords;

        return arguments.Length switch
        {
            1 => new PyRange(0, Bound(arguments[0]), 1),
            2 => new PyRange(Bound(arguments[0]), Bound(arguments[1]), 1),
            3 => new PyRange(Bound(arguments[0]), Bound(arguments[1]), Bound(arguments[2])),
            _ => throw new PyRaise(PyErrors.TypeError($"range expected at most 3 arguments, got {arguments.Length}")),
        };

        static System.Numerics.BigInteger Bound(PyObject value) => value is PyInt integer
            ? integer.Value
            : throw new PyRaise(PyErrors.TypeError(
                $"'{value.TypeName}' object cannot be interpreted as an integer"));
    }
}
