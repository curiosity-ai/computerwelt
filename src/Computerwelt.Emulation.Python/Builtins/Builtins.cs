using System.Globalization;
using System.Numerics;
using System.Text;
using Computerwelt.Emulation.Python.Runtime;

namespace Computerwelt.Emulation.Python.Builtins;

/// <summary>Builds the builtin namespace.</summary>
/// <remarks>
/// Only the documented subset is present. A name that is absent here is absent from the
/// sandbox — there is no fallback to a host implementation, which is what makes the
/// vocabulary auditable.
/// </remarks>
public static class BuiltinNamespace
{
    /// <summary><c>issubclass(candidate, classes)</c>, where <c>classes</c> may be a tuple of them.</summary>
    private static bool IsSubclass(PyObject candidate, PyObject classes) => (candidate, classes) switch
    {
        (_, PyTuple options) => AnySubclass(candidate, options),
        (PyExceptionType left, PyExceptionType right) => left.IsSubclassOf(right),
        (PyType left, PyType right) => ReferenceEquals(left, right)
            || (ReferenceEquals(left, TypeRegistry.Bool) && ReferenceEquals(right, TypeRegistry.Int))
            || ReferenceEquals(right, TypeRegistry.Object),
        (PyClass left, PyClass right) => left.IsSubclassOf(right),
        (PyClass left, PyExceptionType right) => left.ExceptionType?.IsSubclassOf(right) == true,
        (PyClass left, PyType right) => ReferenceEquals(right, TypeRegistry.Object)
            || (left.BuiltinBase is { } builtin && IsSubclass(builtin, right)),
        (PyExceptionType, PyType right) => ReferenceEquals(right, TypeRegistry.Object),
        (PyExceptionType, PyClass) => false,
        (PyType, PyClass) => false,
        (PyNamedTupleType, PyType right) => ReferenceEquals(right, TypeRegistry.Tuple) || ReferenceEquals(right, TypeRegistry.Object),
        (_, PyType or PyClass or PyExceptionType or PyNamedTupleType) when candidate is not (PyType or PyClass or PyExceptionType or PyNamedTupleType or Modules.DatetimeModule.IPyClassLike) =>
            throw new PyRaise(PyErrors.TypeError("issubclass() arg 1 must be a class")),
        _ => false,
    };

    /// <summary>
    /// <c>issubclass</c> against a tuple, which may nest tuples: each level is charged to
    /// the call depth, as CPython charges it.
    /// </summary>
    private static bool AnySubclass(PyObject candidate, PyTuple options)
    {
        using var level = RecursionGuard.Descend();
        return options.Items.Any(option => IsSubclass(candidate, option));
    }

    /// <summary>Creates the builtin namespace for a machine.</summary>
    public static PyDict Create(VirtualMachine machine) => Populate(machine, new PyDict());

    /// <summary>Fills <paramref name="builtins"/> — the machine's own namespace, typically — with the builtins.</summary>
    public static PyDict Populate(VirtualMachine machine, PyDict builtins)
    {

        void Define(string name, Func<PyObject[], PyDict?, PyObject> implementation) =>
            builtins.Set(new PyStr(name), new PyBuiltinFunction(name, implementation));

        // Builtins that dereference a fixed number of arguments declare it, so a missing
        // one becomes a TypeError rather than a host index error escaping to the script.
        void DefineArity(string name, int minimum, int maximum, Func<PyObject[], PyObject> implementation) =>
            builtins.Set(new PyStr(name), new PyBuiltinFunction(name, arguments =>
            {
                if (minimum == maximum)
                {
                    Arity.Exact(name, arguments, minimum);
                }
                else
                {
                    Arity.Between(name, arguments, minimum, maximum);
                }

                return implementation(arguments);
            }));

        // A few builtins spell their fixed arity the other way round; see `Arity`.
        void DefineExact(string name, int count, Func<PyObject[], PyObject> implementation) =>
            builtins.Set(new PyStr(name), new PyBuiltinFunction(name, arguments =>
            {
                Arity.ExactCount(name, arguments, count);
                return implementation(arguments);
            }));

        builtins.Set(new PyStr("None"), PyNone.Instance);
        builtins.Set(new PyStr("True"), PyBool.True);
        builtins.Set(new PyStr("False"), PyBool.False);
        builtins.Set(new PyStr("Ellipsis"), PyEllipsis.Instance);

        // Assertions are always enabled in the sandbox, so `__debug__` is always true.
        builtins.Set(new PyStr("__debug__"), PyBool.True);
        builtins.Set(new PyStr("NotImplemented"), NotImplementedSingleton.Instance);

        foreach (var (name, type) in PyExceptionType.Registry)
        {
            // `JSONDecodeError` is defined by the json module, not by the language.
            if (name == "JSONDecodeError")
            {
                continue;
            }

            builtins.Set(new PyStr(name), type);
        }

        // Built-in types are first-class objects, not constructor functions, so that
        // `type(x) is int` and `isinstance(x, int)` both hold.
        foreach (var (name, type) in TypeRegistry.All)
        {
            builtins.Set(new PyStr(name), type);
        }

        Define("print", (arguments, keywords) =>
        {
            foreach (var (key, _) in keywords?.Entries ?? [])
            {
                if (key.Display() is not ("sep" or "end" or "file" or "flush"))
                {
                    throw new PyRaise(PyErrors.TypeError(
                        $"print() got an unexpected keyword argument '{key.Display()}'"));
                }
            }

            var separator = Text(Keyword(keywords, "sep"), "sep") ?? " ";
            var end = Text(Keyword(keywords, "end"), "end") ?? "\n";
            machine.Write(string.Join(separator, arguments.Select(static a => a.Display())) + end);
            return PyNone.Instance;
        });

        DefineArity("len", 1, 1, arguments => arguments[0] switch
        {
            // A range knows its length without materialising it, so `len` reaches as far as
            // an ssize_t does rather than as far as a host int.
            PyRange range => PyInt.From(range.LongCount),
            var value => PyInt.From(value.Length()
                ?? throw new PyRaise(PyErrors.TypeError($"object of type '{value.TypeName}' has no len()"))),
        });

        DefineArity("repr", 1, 1, static arguments => new PyStr(arguments[0].Repr()));











        // CPython parses enumerate's arguments by hand rather than through any of the
        // shared parsers, and the quirks of that code are visible: with nothing positional
        // a single keyword must be `iterable` and three keywords report the missing one
        // instead, while a keyword alongside a positional must be `start`.
        Define("enumerate", static (arguments, keywords) =>
        {
            var named = keywords?.Entries.ToList() ?? [];
            var given = new PyObject?[2];

            if (arguments.Length == 0)
            {
                if (named.Count is 0 or > 2)
                {
                    throw new PyRaise(PyErrors.TypeError(
                        "enumerate() missing required argument 'iterable'"));
                }
            }
            else if (arguments.Length + named.Count > 2)
            {
                throw new PyRaise(PyErrors.TypeError(
                    $"enumerate() takes at most 2 arguments ({arguments.Length + named.Count} given)"));
            }

            for (var i = 0; i < arguments.Length; i++)
            {
                given[i] = arguments[i];
            }

            foreach (var (key, value) in named)
            {
                var word = key.Display();

                // With a positional iterable only `start` remains; with a lone keyword only
                // `iterable` is accepted; with two, either order will do.
                var only = arguments.Length > 0 ? "start" : named.Count == 1 ? "iterable" : null;

                if (only is not null ? word != only : word is not ("iterable" or "start"))
                {
                    throw new PyRaise(PyErrors.TypeError(
                        $"'{word}' is an invalid keyword argument for enumerate()"));
                }

                given[word == "iterable" ? 0 : 1] = value;
            }

            if (given[0] is null)
            {
                throw new PyRaise(PyErrors.TypeError("enumerate() missing required argument 'iterable'"));
            }

            // The iterable is checked first, so a bad one is reported before the start value
            // is even looked at — and lazily, so an endless source is fine to enumerate.
            var source = VirtualMachine.RequireIterable(given[0]!).GetEnumerator();
            var index = given[1] is null ? BigInteger.Zero : RequireInt(given[1]!, "enumerate");

            return new PyIterator(
                () => source.MoveNext() ? new PyTuple([PyInt.From(index++), source.Current]) : null,
                "enumerate");
        });

        Define("zip", static (arguments, keywords) =>
        {
            var strict = false;

            foreach (var (key, value) in keywords?.Entries ?? [])
            {
                if (key.Display() != "strict")
                {
                    throw new PyRaise(PyErrors.TypeError(
                        $"zip() got an unexpected keyword argument '{key.Display()}'"));
                }

                strict = value.IsTruthy();
            }

            // Lazy, so zipping against an endless source such as `itertools.count()`
            // terminates: the shortest side ends it.
            var sources = arguments.Select(static a => VirtualMachine.RequireIterable(a).GetEnumerator()).ToList();
            var spent = sources.Count == 0;

            return new PyIterator(
                () =>
                {
                    if (spent)
                    {
                        return null;
                    }

                    var row = new List<PyObject>(sources.Count);

                    for (var i = 0; i < sources.Count; i++)
                    {
                        if (sources[i].MoveNext())
                        {
                            row.Add(sources[i].Current);
                            continue;
                        }

                        spent = true;

                        // Under `strict` the lengths must agree: the argument that ran out
                        // is named, and so is whether it was short or the others were.
                        if (strict && i > 0)
                        {
                            throw new PyRaise(PyErrors.ValueError(
                                $"zip() argument {i + 1} is shorter than argument{Plural(i)}"));
                        }

                        if (strict)
                        {
                            for (var j = 1; j < sources.Count; j++)
                            {
                                if (sources[j].MoveNext())
                                {
                                    throw new PyRaise(PyErrors.ValueError(
                                        $"zip() argument {j + 1} is longer than argument{Plural(j)}"));
                                }
                            }
                        }

                        return null;
                    }

                    return new PyTuple(row);
                },
                "zip");
        });

        builtins.Set(new PyStr("map"), new PyBuiltinFunction("map", arguments =>
        {
            // `map` words its own arity error, and words it as a sentence.
            if (arguments.Length < 2)
            {
                throw new PyRaise(PyErrors.TypeError("map() must have at least two arguments."));
            }

            var function = arguments[0];
            var sources = arguments.Skip(1)
                .Select(static a => VirtualMachine.RequireIterable(a).GetEnumerator()).ToList();

            var spent = false;

            return new PyIterator(
                () =>
                {
                    if (spent)
                    {
                        return null;
                    }

                    var row = new List<PyObject>(sources.Count);

                    foreach (var source in sources)
                    {
                        if (!source.MoveNext())
                        {
                            spent = true;
                            return null;
                        }

                        row.Add(source.Current);
                    }

                    return machine.Call(function, [.. row]);
                },
                "map");
        }));

        DefineArity("filter", 2, 2, arguments =>
        {
            var predicate = arguments[0];
            var source = VirtualMachine.RequireIterable(arguments[1]).GetEnumerator();

            return new PyIterator(
                () =>
                {
                    while (source.MoveNext())
                    {
                        // A None predicate filters on truthiness alone.
                        var keep = predicate is PyNone
                            ? source.Current.IsTruthy()
                            : machine.Call(predicate, [source.Current]).IsTruthy();

                        if (keep)
                        {
                            return source.Current;
                        }
                    }

                    return null;
                },
                "filter");
        });

        Define("sorted", (arguments, keywords) =>
        {
            if (arguments.Length != 1)
            {
                throw new PyRaise(PyErrors.TypeError(
                    $"sorted expected 1 argument, got {arguments.Length}"));
            }

            // The keywords are those of `list.sort`, which is what the complaint names.
            foreach (var (key, _) in keywords?.Entries ?? [])
            {
                if (key.Display() is not ("key" or "reverse"))
                {
                    throw new PyRaise(PyErrors.TypeError(
                        $"sort() got an unexpected keyword argument '{key.Display()}'"));
                }
            }

            return new PyList(Sorting.Sort(machine, VirtualMachine.RequireIterable(arguments[0]), keywords));
        });

        DefineExact("reversed", 1, static arguments =>
        {
            // Being iterable is not enough: reversing needs a sequence with a length and
            // an order, which a one-shot iterator and an unordered set do not have.
            if (arguments[0] is not (PyList or PyTuple or PyStr or PyBytes or PyRange or PyDict or PyDeque)
                && (arguments[0] as PyInstance)?.Dunder("__reversed__") is null)
            {
                throw new PyRaise(PyErrors.TypeError(
                    $"'{arguments[0].TypeName}' object is not reversible"));
            }

            if (arguments[0] is PyInstance instance && instance.Dunder("__reversed__") is { } reverse)
            {
                return instance.Invoke(reverse, []);
            }

            var items = VirtualMachine.RequireIterable(arguments[0]).ToList();
            items.Reverse();
            return new PyIterator(items);
        });

        Define("sum", static (arguments, keywords) =>
        {
            var supplied = arguments.Length + (keywords?.Count ?? 0);

            if (supplied > 2)
            {
                throw new PyRaise(PyErrors.TypeError($"sum() takes at most 2 arguments ({supplied} given)"));
            }

            // The iterable is positional-only, so naming it leaves its slot empty — which
            // is reported before any keyword is looked at.
            if (arguments.Length == 0)
            {
                throw new PyRaise(PyErrors.TypeError("sum() takes at least 1 positional argument (0 given)"));
            }

            foreach (var (key, _) in keywords?.Entries ?? [])
            {
                if (key.Display() != "start")
                {
                    throw new PyRaise(PyErrors.TypeError(
                        $"sum() got an unexpected keyword argument '{key.Display()}'"));
                }
            }

            var total = arguments.Length > 1 ? arguments[1] : Keyword(keywords, "start") ?? PyInt.From(0);

            // Summing strings is almost always a mistake and quadratic when it is not, so
            // CPython refuses and points at the right tool instead.
            if (total is PyStr)
            {
                throw new PyRaise(PyErrors.TypeError("sum() can't sum strings [use ''.join(seq) instead]"));
            }

            if (total is PyBytes)
            {
                throw new PyRaise(PyErrors.TypeError("sum() can't sum bytes [use b''.join(seq) instead]"));
            }

            foreach (var item in VirtualMachine.RequireIterable(arguments[0]))
            {
                total = Operators.Binary("+", total, item);
            }

            return total;
        });

        Define("min", (arguments, keywords) => Extreme(machine, arguments, keywords, smallest: true));
        Define("max", (arguments, keywords) => Extreme(machine, arguments, keywords, smallest: false));

        DefineArity("abs", 1, 1, static arguments => arguments[0] switch
        {
            PyInt integer => PyInt.From(BigInteger.Abs(integer.Value)),
            PyFloat number => new PyFloat(Math.Abs(number.Value)),
            var other => Operators.Unary("abs", other),
        });

        DefineArity("all", 1, 1, static arguments =>
            PyBool.Of(VirtualMachine.RequireIterable(arguments[0]).All(static item => item.IsTruthy())));

        DefineArity("any", 1, 1, static arguments =>
            PyBool.Of(VirtualMachine.RequireIterable(arguments[0]).Any(static item => item.IsTruthy())));

        // Both of round's parameters are keyword-capable in CPython.
        Define("round", static (arguments, keywords) =>
        {
            var supplied = arguments.Length + (keywords?.Count ?? 0);

            if (supplied > 2)
            {
                // With nothing positional the count being complained about is of keywords.
                throw new PyRaise(PyErrors.TypeError(
                    $"round() takes at most 2 {(arguments.Length == 0 ? "keyword arguments" : "arguments")} "
                    + $"({supplied} given)"));
            }

            foreach (var (key, _) in keywords?.Entries ?? [])
            {
                if (key.Display() is not ("number" or "ndigits"))
                {
                    throw new PyRaise(PyErrors.TypeError(
                        $"round() got an unexpected keyword argument '{key.Display()}'"));
                }
            }

            var number = arguments.Length > 0 ? arguments[0] : Keyword(keywords, "number")
                ?? throw new PyRaise(PyErrors.TypeError("round() missing required argument 'number' (pos 1)"));

            var given = arguments.Length > 1 ? arguments[1] : Keyword(keywords, "ndigits");

            // A host value that rounds itself (an ndarray rounds element-wise).
            if (number is IPyOperand operand && operand.Convert("round", given is PyNone ? null : given) is { } rounded)
            {
                return rounded;
            }

            var requested = given is null or PyNone ? BigInteger.Zero : RequireInt(given, "round");

            // A precision wider than any representable number saturates: asking for 10**30
            // digits leaves the value alone, and -10**30 flattens it to zero.
            var digits = requested > 400 ? 400 : requested < -400 ? -400 : (int)requested;

            // A non-finite float has no integral form, but with an explicit precision it
            // is simply returned: rounding it changes nothing.
            if (number is PyFloat { Value: var raw } special && !double.IsFinite(raw))
            {
                if (given is not (null or PyNone))
                {
                    return special;
                }

                throw new PyRaise(double.IsNaN(raw)
                    ? PyErrors.ValueError("cannot convert float NaN to integer")
                    : new PyException(
                        PyExceptionType.OverflowError, "cannot convert float infinity to integer"));
            }

            return number switch
            {
                PyInt integer when digits >= 0 => integer,
                PyInt when digits <= -400 => PyInt.From(BigInteger.Zero),
                // Python rounds half to even, unlike the usual half-away-from-zero.
                // .NET only rounds to 15 decimal places; beyond that a double has no
                // digits left to lose, so the value is already its own rounding.
                PyFloat value => given is null or PyNone
                    ? PyInt.From(new BigInteger(Math.Round(value.Value, MidpointRounding.ToEven)))
                    : digits > 330 ? value
                    : new PyFloat(RoundFloat(value.Value, digits)),
                PyInt integer => PyInt.From(RoundToMultiple(integer.Value, BigInteger.Pow(10, -digits))),
                // A module's number type (Decimal, Fraction) rounds itself, as `__round__` does.
                IPyNumber hosted => hosted.Round(given is null or PyNone ? null : given),
                var other => throw new PyRaise(PyErrors.TypeError(
                    $"type {other.TypeName} doesn't define __round__ method")),
            };
        });

        DefineArity("divmod", 2, 2, static arguments =>
        {
            // The pair is `//` and `%`, but a bad operand names `divmod()` rather than the
            // operator it happened to try first.
            if (arguments[0] is not (PyInt or PyFloat or IPyNumber) || arguments[1] is not (PyInt or PyFloat or IPyNumber))
            {
                throw new PyRaise(PyErrors.TypeError(
                    "unsupported operand type(s) for divmod(): "
                    + $"'{arguments[0].TypeName}' and '{arguments[1].TypeName}'"));
            }

            return new PyTuple([
                Operators.Binary("//", arguments[0], arguments[1]),
                Operators.Binary("%", arguments[0], arguments[1]),
            ]);
        });

        DefineArity("pow", 2, 3, static arguments =>
        {
            if (arguments.Length <= 2)
            {
                return Operators.Binary("**", arguments[0], arguments[1]);
            }

            // The three-argument form is modular exponentiation, which is defined for
            // integers only.
            if (arguments.Any(static a => a is not PyInt))
            {
                throw new PyRaise(PyErrors.TypeError(
                    "pow() 3rd argument not allowed unless all arguments are integers"));
            }

            var modulus = ((PyInt)arguments[2]).Value;

            if (modulus.IsZero)
            {
                throw new PyRaise(PyErrors.ValueError("pow() 3rd argument cannot be 0"));
            }

            var exponent = ((PyInt)arguments[1]).Value;

            if (exponent.Sign < 0)
            {
                throw new PyRaise(PyErrors.ValueError(
                    "pow() 2nd argument cannot be negative when 3rd argument specified"));
            }

            var power = BigInteger.ModPow(((PyInt)arguments[0]).Value, exponent, modulus);

            // The result takes the modulus's sign, as `%` does.
            return PyInt.From(power.Sign != 0 && power.Sign != modulus.Sign ? power + modulus : power);
        });

        DefineArity("hash", 1, 1, static arguments => PyInt.From(arguments[0].PyHash()));

        DefineArity("id", 1, 1, static arguments =>
            PyInt.From(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(arguments[0])));

        DefineArity("chr", 1, 1, static arguments =>
        {
            var code = RequireInt(arguments[0], "chr");

            // Upstream refuses a surrogate as it refuses any value outside the range: its
            // strings hold scalar values only.
            return code < 0 || code > 0x10FFFF || (code >= 0xD800 && code <= 0xDFFF)
                ? throw new PyRaise(PyErrors.ValueError("chr() arg not in range(0x110000)"))
                : new PyStr(char.ConvertFromUtf32((int)code));
        });

        DefineArity("ord", 1, 1, static arguments =>
        {
            var text = arguments[0].Display();

            return text.Length == 1
                ? PyInt.From((long)text[0])
                : text.Length == 2 && char.IsSurrogatePair(text, 0)
                ? PyInt.From(char.ConvertToUtf32(text, 0))
                : throw new PyRaise(PyErrors.TypeError(
                    $"ord() expected a character, but string of length {text.Length} found"));
        });

        DefineArity("bin", 1, 1, static arguments =>
            Prefixed(RequireInt(arguments[0], "bin"), 2, "0b"));

        DefineArity("hex", 1, 1, static arguments =>
            Prefixed(RequireInt(arguments[0], "hex"), 16, "0x"));

        DefineArity("oct", 1, 1, static arguments =>
            Prefixed(RequireInt(arguments[0], "oct"), 8, "0o"));

        DefineArity("isinstance", 2, 2, static arguments =>
            PyBool.Of(TypeRegistry.IsInstance(arguments[0], arguments[1])));

        DefineArity("issubclass", 2, 2, static arguments => PyBool.Of(IsSubclass(arguments[0], arguments[1])));

        DefineArity("iter", 1, 2, arguments =>
        {
            // `iter(callable, sentinel)` builds an iterator that calls until the result
            // equals the sentinel; the sentinel itself is never yielded.
            if (arguments.Length == 2)
            {
                if (arguments[0] is not PyCallable and not PyFunction and not PyBoundMethod)
                {
                    throw new PyRaise(PyErrors.TypeError("iter(v, w): v must be callable"));
                }

                var (callable, sentinel) = (arguments[0], arguments[1]);
                var stopped = false;

                return new PyIterator(
                    () =>
                    {
                        if (stopped)
                        {
                            return null;
                        }

                        PyObject value;

                        try
                        {
                            value = machine.Call(callable, []);
                        }
                        catch (PyRaise raise)
                            when (raise.Exception.ExceptionType == PyExceptionType.StopIteration)
                        {
                            stopped = true;
                            return null;
                        }

                        if (!PyObject.SameOrEqual(value, sentinel))
                        {
                            return value;
                        }

                        stopped = true;
                        return null;
                    },
                    "callable_iterator");
            }

            if (arguments[0] is PyIterator or PyGenerator)
            {
                return arguments[0];
            }

            // A class whose `__iter__` returns self must come back unwrapped: `iter(c) is c`
            // is the contract every hand-written iterator relies on.
            // A filled-but-None `__iter__` opts out: the None is never called, and the
            // object simply is not iterable.
            if (arguments[0] is PyInstance instance && instance.Dunder("__iter__") is { } method and not PyNone)
            {
                var iterator = instance.Invoke(method, []);

                // Whatever `__iter__` hands back must itself be an iterator, or the loop
                // that trusts it would fail somewhere far less informative.
                return iterator is PyIterator or PyGenerator
                    || (iterator is PyInstance produced && produced.Dunder("__next__") is not null)
                    ? iterator
                    : throw new PyRaise(PyErrors.TypeError(
                        $"iter() returned non-iterator of type '{iterator.TypeName}'"));
            }

            return new PyIterator(VirtualMachine.RequireIterable(arguments[0]), IteratorName(arguments[0]));
        });

        DefineArity("next", 1, 2, static arguments =>
        {
            PyObject? value;

            switch (arguments[0])
            {
                case PyIterator iterator:
                    value = iterator.Next();
                    break;

                case PyGenerator generator:
                    value = generator.Next();
                    break;

                // A hand-written iterator is any object with `__next__`; its StopIteration
                // is what a default argument rescues.
                case PyInstance instance when instance.Dunder("__next__") is { } advance:
                    try
                    {
                        value = instance.Invoke(advance, []);
                    }
                    catch (PyRaise raise)
                        when (raise.Exception.ExceptionType == PyExceptionType.StopIteration
                            && arguments.Length > 1)
                    {
                        return arguments[1];
                    }

                    break;

                default:
                    throw new PyRaise(PyErrors.TypeError(
                        $"'{arguments[0].TypeName}' object is not an iterator"));
            }

            if (value is not null)
            {
                return value;
            }

            // A default argument turns exhaustion into a value rather than a raise.
            return arguments.Length > 1 ? arguments[1] : throw new PyRaise(PyErrors.StopIteration());
        });

        DefineArity("getattr", 2, 3, arguments =>
        {
            var name = Arity.AttributeName(arguments[1]);
            var value = Runtime.Attributes.TryGet(machine, arguments[0], name);

            if (value is not null)
            {
                return value;
            }

            return arguments.Length > 2
                ? arguments[2]
                : throw new PyRaise(PyErrors.AttributeError(arguments[0].TypeName, name));
        });

        DefineExact("setattr", 3, static arguments =>
        {
            var name = Arity.AttributeName(arguments[1]);

            return arguments[0].SetAttribute(name, arguments[2])
                ? PyNone.Instance
                : throw new PyRaise(new PyException(
                    PyExceptionType.AttributeError,
                    $"'{arguments[0].TypeName}' object has no attribute '{name}' "
                    + "and no __dict__ for setting new attributes"));
        });

        DefineExact("delattr", 2, static arguments =>
        {
            var name = Arity.AttributeName(arguments[1]);

            return arguments[0].DeleteAttribute(name)
                ? PyNone.Instance
                : throw new PyRaise(PyErrors.AttributeError(arguments[0].TypeName, name));
        });

        DefineExact("hasattr", 2, arguments =>
            PyBool.Of(Runtime.Attributes.TryGet(machine, arguments[0], Arity.AttributeName(arguments[1])) is not null));

        DefineArity("callable", 1, 1, static arguments => PyBool.Of(arguments[0] is PyCallable or PyExceptionType || (arguments[0] is PyInstance callableInstance && callableInstance.Dunder("__call__") is not null)));

        DefineArity("format", 1, 2, static arguments =>
            new PyStr(StringFormatter.Format(arguments[0], arguments.Length > 1 ? arguments[1].Display() : string.Empty)));

        Introspection.Register(machine, builtins);
        DescriptorBuiltins.Register(machine, builtins);

        return builtins;
    }

    /// <summary>
    /// The type name of the iterator a value produces, which CPython derives from the
    /// container: <c>list_iterator</c>, <c>str_iterator</c>, and so on.
    /// </summary>
    /// <summary>
    /// Reads a keyword that must be a string, or null when it was absent or None.
    /// </summary>
    private static string? Text(PyObject? value, string name) => value switch
    {
        null or PyNone => null,
        PyStr text => text.Value,
        _ => throw new PyRaise(PyErrors.TypeError(
            $"{name} must be None or a string, not {value.TypeName}")),
    };

    private static string IteratorName(PyObject value) => value switch
    {
        PyList => "list_iterator",
        PyTuple => "tuple_iterator",
        // CPython has a separate, faster iterator for a string that is all ASCII.
        PyStr text => text.Value.All(char.IsAscii) ? "str_ascii_iterator" : "str_iterator",
        PySet => "set_iterator",
        PyDict => "dict_keyiterator",
        PyRange => "range_iterator",
        PyBytes => "bytes_iterator",
        // `dict_keys` iterates as a `dict_keyiterator`, not a `dict_keys_iterator`.
        PyView view => view.TypeName switch
        {
            "dict_keys" => "dict_keyiterator",
            "dict_items" => "dict_itemiterator",
            "dict_values" => "dict_valueiterator",
            var other => other + "_iterator",
        },
        _ => "iterator",
    };

    /// <summary>Binds positional and keyword arguments to a builtin's parameter names.</summary>
    /// <param name="function">The builtin's name, for the error messages.</param>
    /// <param name="names">The parameter names, in order.</param>
    /// <param name="arguments">The positional arguments.</param>
    /// <param name="keywords">The keyword arguments, if any.</param>
    /// <returns>One slot per name, null where nothing was given.</returns>
    private static PyObject?[] Bind(string function, string[] names, PyObject[] arguments, PyDict? keywords)
    {
        if (arguments.Length > names.Length)
        {
            throw new PyRaise(PyErrors.TypeError(
                $"{function} expected at most {names.Length} arguments, got {arguments.Length}"));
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
                    $"{function}() got an unexpected keyword argument '{key.Display()}'"));
            }

            if (given[position] is not null)
            {
                throw new PyRaise(PyErrors.TypeError(
                    $"{function}() got multiple values for argument '{names[position]}'"));
            }

            given[position] = value;
        }

        return given;
    }

    /// <summary>Names the arguments before position <paramref name="count"/>, singular or as a range.</summary>
    private static string Plural(int count) => count == 1 ? " 1" : $"s 1-{count}";

    private static PyObject? Keyword(PyDict? keywords, string name) =>
        keywords is not null && keywords.TryGetValue(new PyStr(name), out var value) ? value : null;

    private static bool IsNaN(PyObject value) => value is PyFloat number && double.IsNaN(number.Value);

    private static PyObject Extreme(VirtualMachine machine, PyObject[] arguments, PyDict? keywords, bool smallest)
    {
        var name = smallest ? "min" : "max";

        foreach (var (keyword, _) in keywords?.Entries ?? [])
        {
            if (keyword.Display() is not ("key" or "default"))
            {
                throw new PyRaise(PyErrors.TypeError(
                    $"{name}() got an unexpected keyword argument '{keyword.Display()}'"));
            }
        }

        if (arguments.Length == 0)
        {
            throw new PyRaise(PyErrors.TypeError($"{name} expected at least 1 argument, got 0"));
        }

        // One iterable argument means "over its elements"; several mean "among them".
        var items = arguments.Length == 1
            ? VirtualMachine.RequireIterable(arguments[0]).ToList()
            : [.. arguments];

        // A default only makes sense for the one-iterable form: with several candidates
        // there is always an answer, so asking for a fallback is a mistake.
        if (arguments.Length > 1 && Keyword(keywords, "default") is not null)
        {
            throw new PyRaise(PyErrors.TypeError(
                $"Cannot specify a default for {name}() with multiple positional arguments"));
        }

        if (items.Count == 0)
        {
            var fallback = Keyword(keywords, "default");

            return fallback ?? throw new PyRaise(PyErrors.ValueError($"{name}() iterable argument is empty"));
        }

        // An explicit `key=None` asks for the identity, not for None to be called.
        var key = Keyword(keywords, "key") is { } given and not PyNone ? given : null;
        var best = items[0];
        var bestKey = key is null ? best : machine.Call(key, [best]);

        foreach (var item in items.Skip(1))
        {
            var itemKey = key is null ? item : machine.Call(key, [item]);

            // A NaN orders against nothing, so it never displaces the running best — the
            // first element wins by default, exactly as CPython's loop leaves it. A pair
            // with no ordering for any other reason is still an error.
            var comparison = itemKey.PyCompare(bestKey)
                ?? (IsNaN(itemKey) || IsNaN(bestKey)
                    ? 0
                    : throw new PyRaise(PyErrors.TypeError(
                        $"'{(smallest ? "<" : ">")}' not supported between instances of "
                        + $"'{itemKey.TypeName}' and '{bestKey.TypeName}'")));

            if (smallest ? comparison < 0 : comparison > 0)
            {
                best = item;
                bestKey = itemKey;
            }
        }

        return best;
    }

    /// <summary>
    /// Rounds an integer to the nearest multiple, halves going to the even multiple.
    /// </summary>
    /// <remarks>
    /// This is what <c>round(1250, -2)</c> asks for. Doing it in floating point would lose
    /// the exactness that makes an integer round trip.
    /// </remarks>
    /// <summary>
    /// <c>round(x, n)</c> for a float, as CPython does it: on the exact binary value of
    /// <paramref name="value"/>, half to even, then back to the nearest double.
    /// </summary>
    /// <remarks>
    /// Rounding the double directly (<c>Math.Round</c>) treats <c>2.675</c> as a tie,
    /// but the double nearest 2.675 is 2.67499999999999982236431605997495353221893310546875,
    /// so CPython answers 2.67. Working on the exact rational is what gets that right.
    /// </remarks>
    internal static double RoundFloat(double value, int digits)
    {
        if (value == 0 || !double.IsFinite(value))
        {
            return value;
        }

        // value = mantissa * 2**exponent, exactly.
        var bits = BitConverter.DoubleToInt64Bits(value);
        var exponent = (int)((bits >> 52) & 0x7FF);
        var mantissa = new BigInteger(bits & 0xFFFFFFFFFFFFFL);

        if (exponent == 0)
        {
            exponent = 1;
        }
        else
        {
            mantissa += BigInteger.One << 52;
        }

        exponent -= 1075;

        // scaled = value * 10**digits = numerator / denominator.
        var numerator = mantissa;
        var denominator = BigInteger.One;

        if (exponent >= 0)
        {
            numerator <<= exponent;
        }
        else
        {
            denominator <<= -exponent;
        }

        if (digits >= 0)
        {
            numerator *= BigInteger.Pow(10, digits);
        }
        else
        {
            denominator *= BigInteger.Pow(10, -digits);
        }

        var quotient = BigInteger.DivRem(numerator, denominator, out var remainder);
        var doubled = remainder * 2;

        if (doubled > denominator || (doubled == denominator && !quotient.IsEven))
        {
            quotient += 1;
        }

        double result;

        if (quotient.IsZero)
        {
            result = 0;
        }
        else
        {
            var text = quotient.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "e" + (-digits).ToString(System.Globalization.CultureInfo.InvariantCulture);
            result = double.Parse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
        }

        if (double.IsInfinity(result))
        {
            throw new PyRaise(new PyException(PyExceptionType.OverflowError, "rounded value too large to represent"));
        }

        // A value rounded away to nothing keeps its sign: -0.4 to 0 digits is -0.0.
        return Math.CopySign(result, value);
    }

    private static BigInteger RoundToMultiple(BigInteger value, BigInteger multiple)
    {
        var quotient = BigInteger.DivRem(value, multiple, out var remainder);

        if (remainder.IsZero)
        {
            return value;
        }

        var doubled = BigInteger.Abs(remainder) * 2;
        var rounds = doubled > multiple || (doubled == multiple && !quotient.IsEven);

        return rounds ? (quotient + value.Sign) * multiple : quotient * multiple;
    }

    private static PyStr Prefixed(BigInteger value, int radix, string prefix)
    {
        var digits = StringFormatterAccess.FormatRadix(BigInteger.Abs(value), radix);
        return new PyStr((value.Sign < 0 ? "-" : string.Empty) + prefix + digits);
    }

    /// <summary>Reads one item of an iterable of byte values: an int in <c>range(0, 256)</c>.</summary>
    internal static byte RequireByte(PyObject value)
    {
        var integer = RequireInt(value, "bytes");

        return integer < 0 || integer > 255
            ? throw new PyRaise(PyErrors.ValueError("bytes must be in range(0, 256)"))
            : (byte)integer;
    }

    /// <summary>Reads an argument that must be an integer.</summary>
    /// <remarks>
    /// A float is refused rather than truncated: <c>hex(1.5)</c> is a mistake in the call,
    /// and silently rounding it would hide one.
    /// </remarks>
    internal static BigInteger RequireInt(PyObject value, string function)
    {
        _ = function;

        return value is PyInt integer
            ? integer.Value
            : throw new PyRaise(PyErrors.TypeError(
                $"'{value.TypeName}' object cannot be interpreted as an integer"));
    }
}

/// <summary>The <c>NotImplemented</c> singleton returned by unsupported dunder operations.</summary>
internal sealed class NotImplementedSingleton : PyObject
{
    private NotImplementedSingleton()
    {
    }

    public static NotImplementedSingleton Instance { get; } = new();

    public override string TypeName => "NotImplementedType";

    public override string Repr() => "NotImplemented";

    /// <inheritdoc />
    /// <remarks>
    /// Truth-testing NotImplemented is almost always a comparison whose result was never
    /// checked, so CPython refuses rather than quietly answering true.
    /// </remarks>
    public override bool IsTruthy() =>
        throw new PyRaise(PyErrors.TypeError(
            "NotImplemented should not be used in a boolean context"));

    public override bool PyEquals(PyObject other) => other is NotImplementedSingleton;
}

/// <summary>Exposes the radix formatter without widening its visibility further.</summary>
internal static class StringFormatterAccess
{
    public static string FormatRadix(BigInteger value, int radix) =>
        Runtime.StringFormatter.FormatRadix(value, radix, upper: false);
}

/// <summary>The <c>int()</c>, <c>float()</c> and <c>bytes()</c> conversions.</summary>
/// <remarks>Shared with <see cref="TypeRegistry"/>, which exposes them as type objects.</remarks>
public static class Conversions
{
    /// <summary>Implements <c>int()</c>.</summary>
    public static PyObject ToInt(PyObject[] arguments, PyDict? keywords = null)
    {
        // CPython reaches int() by two routes whose arity messages differ: the vectorcall
        // fast path when there are no keywords, the argument clinic parser otherwise.
        var keywordCount = keywords?.Entries.Count ?? 0;

        if (keywordCount == 0 && arguments.Length > 2)
        {
            throw new PyRaise(PyErrors.TypeError(
                $"int expected at most 2 arguments, got {arguments.Length}"));
        }

        if (arguments.Length + keywordCount > 2)
        {
            // With nothing positional the count being complained about is of keywords.
            throw new PyRaise(PyErrors.TypeError(
                $"int() takes at most 2 {(arguments.Length == 0 ? "keyword arguments" : "arguments")} "
                + $"({arguments.Length + keywordCount} given)"));
        }

        // The value is positional-only; `base` is the sole name a caller may spell.
        PyObject? given = arguments.Length > 1 ? arguments[1] : null;

        foreach (var (key, value) in keywords?.Entries ?? [])
        {
            if (key.Display() != "base")
            {
                throw new PyRaise(PyErrors.TypeError(
                    $"int() got an unexpected keyword argument '{key.Display()}'"));
            }

            if (given is not null)
            {
                throw new PyRaise(PyErrors.TypeError(
                    "int() takes at most 2 arguments (3 given)"));
            }

            given = value;
        }

        if (arguments.Length == 0)
        {
            // A base with nothing to apply it to is reported before the base itself is
            // looked at, so `int(base='q')` complains about the missing string.
            return given is null
                ? PyInt.From(0)
                : throw new PyRaise(PyErrors.TypeError("int() missing string argument"));
        }

        // A bool is an int, but not a base: `int('1', True)` asks for base 1. And a base
        // wider than an ssize_t clamps rather than overflows, landing out of range anyway.
        var requested = given is null ? 10 : BuiltinNamespace.RequireInt(given, "int");
        var radix = (int)BigInteger.Clamp(requested, int.MinValue, int.MaxValue);

        if (radix != 0 && radix is < 2 or > 36)
        {
            throw new PyRaise(PyErrors.ValueError("int() base must be >= 2 and <= 36, or 0"));
        }

        // Only a string source takes a base at all.
        if (given is not null && arguments[0] is not (PyStr or PyBytes))
        {
            throw new PyRaise(PyErrors.TypeError("int() can't convert non-string with explicit base"));
        }

        switch (arguments[0])
        {
            case PyBool flag:
                return PyInt.From(flag.Value ? 1 : 0);

            case PyInt integer:
                return integer;

            case PyFloat number:
                if (double.IsNaN(number.Value) || double.IsInfinity(number.Value))
                {
                    throw new PyRaise(PyErrors.ValueError(
                        $"cannot convert float {(double.IsNaN(number.Value) ? "NaN" : "infinity")} to integer"));
                }

                return PyInt.From(new BigInteger(Math.Truncate(number.Value)));

            // A bytes literal is read as the ASCII text it spells, byte for byte, and only
            // ASCII whitespace pads it: a UTF-8 encoded non-breaking space is data, not
            // padding, and must not be trimmed away into a valid number.
            case PyBytes raw:
                return ParseInt(string.Concat(raw.Value.Select(static b => (char)b)), true, radix, raw);

            case PyStr text:
                return ParseInt(text.Value, false, radix, text);

            case IPyOperand operand when given is null && operand.Convert("int", null) is { } converted:
                return converted;
            // A module's number type (Decimal, Fraction) truncates itself.
            case IPyNumber number:
                return PyInt.From(number.Truncate());

            default:
                throw new PyRaise(PyErrors.TypeError(
                    $"int() argument must be a string, a bytes-like object or a real number, not '{arguments[0].TypeName}'"));
        }
    }

    /// <summary>Reads an integer literal out of the text a str or bytes source spells.</summary>
    /// <param name="source">The literal text.</param>
    /// <param name="asciiOnly">Whether only ASCII whitespace counts as padding.</param>
    /// <param name="radix">The base, or 0 to take it from the prefix.</param>
    /// <param name="original">The argument, which the error message repeats verbatim.</param>
    private static PyObject ParseInt(string source, bool asciiOnly, int radix, PyObject original)
    {
        var trimmed = asciiOnly ? source.Trim(' ', '\t', '\n', '\r', '\v', '\f') : source.Trim();
        var digitsOnly = trimmed.Replace("_", string.Empty, StringComparison.Ordinal);

        // The digit limit exists because conversion from a non-power-of-two base is
        // quadratic; base 2, 4, 8, 16 and 32 convert digit by digit and are exempt.
        var effective = radix == 0 ? 10 : radix;
        var quadratic = (effective & (effective - 1)) != 0;

        // A malformed literal gets the ordinary complaint however long it is, so the limit
        // applies only once every character is known to be a digit in this base.
        if (quadratic
            && digitsOnly.TrimStart('-', '+') is { Length: > PyInt.MaxStringDigits } digits
            && digits.All(c => DigitValue(c) is var d && d >= 0 && d < effective))
        {
            throw new PyRaise(PyErrors.ValueError(
                $"Exceeds the limit ({PyInt.MaxStringDigits} digits) for integer string conversion: "
                + $"value has {digits.Length} digits; use sys.set_int_max_str_digits() to increase the limit"));
        }

        return TryParseRadix(trimmed, radix, out var parsed)
            ? PyInt.From(parsed)
            : throw new PyRaise(PyErrors.ValueError(
                $"invalid literal for int() with base {radix}: {original.Repr()}"));
    }

    /// <summary>The value of a digit character, or -1 when it is not one.</summary>
    private static int DigitValue(char c) =>
        char.IsAsciiDigit(c) ? c - '0'
        : char.IsAsciiLetter(c) ? char.ToLowerInvariant(c) - 'a' + 10
        : -1;

    private static bool TryParseRadix(string text, int radix, out BigInteger value)
    {
        value = BigInteger.Zero;

        if (text.Length == 0)
        {
            return false;
        }

        var negative = text[0] == '-';

        if (text[0] is '-' or '+')
        {
            text = text[1..];
        }

        // Base 0 asks for the prefix to decide, defaulting to decimal.
        var detect = radix == 0;

        if (detect)
        {
            radix = 10;
        }

        // A literal may carry a radix prefix, which must agree with the requested base.
        var hadPrefix = false;

        if (text.Length > 2 && text[0] == '0')
        {
            var prefix = char.ToLowerInvariant(text[1]);
            var prefixRadix = prefix switch { 'x' => 16, 'o' => 8, 'b' => 2, _ => 0 };

            // A prefix is only a prefix when it agrees with the base being read. In base
            // 16 `b` is a digit, so `int('0b10', 16)` is 0xb10, not binary 10.
            if (prefixRadix != 0 && (detect || radix == 10 || radix == prefixRadix))
            {
                radix = prefixRadix;
                text = text[2..];
                hadPrefix = true;
            }
        }

        // An underscore is a digit separator, so it may only stand between digits — with one
        // exception, the one that may follow a radix prefix (`0x_ff`).
        if (hadPrefix && text.StartsWith('_'))
        {
            text = text[1..];
        }

        if (text.Length == 0 || text[0] == '_' || text[^1] == '_'
            || text.Contains("__", StringComparison.Ordinal))
        {
            return false;
        }

        text = text.Replace("_", string.Empty, StringComparison.Ordinal);

        if (text.Length == 0)
        {
            return false;
        }

        // With no base given, a leading zero would be ambiguous — `010` was octal in Python
        // 2 — so it is rejected outright unless the whole literal is zeros.
        if (detect && radix == 10 && text.Length > 1 && text[0] == '0' && text.Any(static c => c != '0'))
        {
            return false;
        }

        foreach (var c in text)
        {
            var digit = DigitValue(c);

            if (digit < 0 || digit >= radix)
            {
                return false;
            }
        }

        value = Numbers.ParseDigits(text, radix);
        value = negative ? -value : value;
        return true;
    }

    /// <summary>Implements <c>float()</c>.</summary>
    public static PyObject ToFloat(PyObject[] arguments)
    {
        if (arguments.Length == 0)
        {
            return new PyFloat(0);
        }

        switch (arguments[0])
        {
            case PyBool flag:
                return new PyFloat(flag.Value ? 1 : 0);

            case PyInt integer:
                return new PyFloat(Numbers.ToDouble(integer.Value));

            case PyFloat number:
                return number;

            case PyStr text:
            {
                var trimmed = text.Value.Trim().Replace("_", string.Empty, StringComparison.Ordinal);

                var special = trimmed.ToLowerInvariant() switch
                {
                    "inf" or "+inf" or "infinity" or "+infinity" => double.PositiveInfinity,
                    "-inf" or "-infinity" => double.NegativeInfinity,
                    "nan" or "+nan" or "-nan" => double.NaN,
                    _ => (double?)null,
                };

                if (special is { } value)
                {
                    return new PyFloat(value);
                }

                if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                {
                    return new PyFloat(parsed);
                }

                throw new PyRaise(PyErrors.ValueError($"could not convert string to float: {text.Repr()}"));
            }

            // A host value with conversions of its own (a one-element ndarray).
            case IPyOperand operand when operand.Convert("float", null) is { } converted:
                return converted;
            // A module's number type (Decimal, Fraction) converts itself.
            case IPyNumber number:
                return new PyFloat(number.ToDouble());

            default:
                throw new PyRaise(PyErrors.TypeError(
                    $"float() argument must be a string or a real number, not '{arguments[0].TypeName}'"));
        }
    }

    /// <summary>Reads a bytes() argument that must be a string.</summary>
    private static string? Named(PyObject? value, string name) => value switch
    {
        null => null,
        PyStr text => text.Value,

        // The argument clinic spells a lone None as "None", not "NoneType".
        PyNone => throw new PyRaise(PyErrors.TypeError(
            $"bytes() argument '{name}' must be str, not None")),
        _ => throw new PyRaise(PyErrors.TypeError(
            $"bytes() argument '{name}' must be str, not {value.TypeName}")),
    };

    /// <summary>Implements <c>bytes()</c>.</summary>
    /// <remarks>
    /// Every parameter is positional-or-keyword, so <c>bytes(source='x', encoding='utf-8')</c>
    /// works — and giving one both ways is an error naming the parameter and its position.
    /// </remarks>
    public static PyObject ToBytes(PyObject[] arguments, PyDict? keywords)
    {
        string[] names = ["source", "encoding", "errors"];

        // The clinic counts positionals and keywords together before it inspects either.
        if (arguments.Length + (keywords?.Count ?? 0) > names.Length)
        {
            throw new PyRaise(PyErrors.TypeError(
                $"bytes() takes at most {names.Length} arguments "
                + $"({arguments.Length + (keywords?.Count ?? 0)} given)"));
        }

        var given = new PyObject?[names.Length];

        for (var i = 0; i < names.Length; i++)
        {
            given[i] = arguments.Length > i ? arguments[i] : null;
        }

        foreach (var (key, value) in keywords?.Entries ?? [])
        {
            var position = Array.IndexOf(names, key.Display());

            if (position < 0)
            {
                throw new PyRaise(PyErrors.TypeError(
                    $"bytes() got an unexpected keyword argument '{key.Display()}'"));
            }

            if (given[position] is not null)
            {
                throw new PyRaise(PyErrors.TypeError(
                    $"argument for bytes() given by name ('{names[position]}') "
                    + $"and position ({position + 1})"));
            }

            given[position] = value;
        }

        // An encoding or an error handler only means anything for a str source, and the
        // encoding is checked first.
        if (given[0] is not PyStr)
        {
            if (given[1] is not null)
            {
                throw new PyRaise(PyErrors.TypeError("encoding without a string argument"));
            }

            if (given[2] is not null)
            {
                throw new PyRaise(PyErrors.TypeError("errors without a string argument"));
            }
        }

        if (given[0] is not { } source)
        {
            return new PyBytes([]);
        }

        arguments = [.. given.TakeWhile(static value => value is not null).Select(static value => value!)];

        switch (source)
        {
            case PyBytes bytes:
                return bytes;

            case PyInt size:
            {
                if (size.Value < 0)
                {
                    throw new PyRaise(PyErrors.ValueError("negative count"));
                }

                if (size.Value > 100_000_000)
                {
                    throw new PyRaise(new PyException(PyExceptionType.OverflowError, "cannot fit 'int' into a size"));
                }

                return new PyBytes(new byte[(int)size.Value]);
            }

            case PyStr text when given[1] is not null:
                return new PyBytes(Codecs.Encode(
                    text.Value,
                    Named(given[1], "encoding")!,
                    Named(given[2], "errors") ?? "strict"));

            case PyStr:
                throw new PyRaise(PyErrors.TypeError("string argument without an encoding"));

            default:
                return new PyBytes([.. VirtualMachine.RequireIterable(source)
                    .Select(static item => BuiltinNamespace.RequireByte(item))]);
        }
    }
}
