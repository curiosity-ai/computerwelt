using System.Numerics;
using System.Text;

namespace Computerwelt.Emulation.Python.Runtime;

/// <summary>
/// Guards against infinite recursion on self-referential containers.
/// </summary>
/// <remarks>
/// <c>a = []; a.append(a)</c> is legal Python, and both <c>repr</c> and <c>==</c> have to
/// terminate on it. CPython prints <c>[...]</c> and treats a container as equal to itself
/// on re-entry; this reproduces both.
/// </remarks>
internal static class RecursionGuard
{
    [ThreadStatic]
    private static HashSet<object>? active;

    /// <summary>
    /// Levels charged on this thread when no machine is running — a host calling
    /// <c>Repr</c> on a value outside a run — with the machine's own default as the limit.
    /// </summary>
    [ThreadStatic]
    private static int t_unhostedDepth;

    /// <summary>The limit applied with no machine running: the default call depth.</summary>
    private static int UnhostedLimit => ExecutionLimits.Default.MaxRecursionDepth;

    /// <summary>The exception for a host stack about to run out: a RecursionError, as CPython raises.</summary>
    internal static PyRaise StackExhausted() =>
        new(new PyException(PyExceptionType.RecursionError, "maximum recursion depth exceeded"));

    /// <summary>
    /// Charges one level of recursion in host code — a container's <c>repr</c>, <c>==</c>,
    /// ordering or hash recursing into its elements — against the same depth the program's
    /// own calls are charged to, as upstream does.
    /// </summary>
    /// <remarks>
    /// A list nested a million deep is a few lines of Python, and walking it recurses once
    /// per level in C#. Unbounded, that is a host stack overflow, which .NET cannot catch:
    /// the process dies, and every tenant in it. Bounded, it is a <c>RecursionError</c> the
    /// program can see and catch.
    /// </remarks>
    public static void Charge()
    {
        if (VirtualMachine.Running is { } machine)
        {
            machine.ChargeRecursion();
            return;
        }

        if (++t_unhostedDepth > UnhostedLimit || !System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            t_unhostedDepth--;
            throw StackExhausted();
        }
    }

    /// <summary>
    /// Raises <c>RecursionError</c> when the host stack is nearly spent, charging no level.
    /// </summary>
    /// <remarks>
    /// For recursion with no scope to charge a level over — an iterator pulling from an
    /// iterator pulling from an iterator, <c>map(f, map(f, …))</c> nested a million deep.
    /// </remarks>
    public static void EnsureStack()
    {
        if (!System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw StackExhausted();
        }
    }

    /// <summary>Gives back a level taken with <see cref="Charge"/>.</summary>
    public static void Release()
    {
        if (VirtualMachine.Running is { } machine)
        {
            machine.ReleaseRecursion();
        }
        else
        {
            t_unhostedDepth--;
        }
    }

    /// <summary>One charged level, released when disposed.</summary>
    public static Level Descend()
    {
        Charge();
        return default;
    }

    /// <summary>
    /// One charged level, refused with <paramref name="refusal"/> as the message — for a walk
    /// CPython names in its error, such as an encoder's or a copier's.
    /// </summary>
    /// <remarks>
    /// The level is the same shared one. A walk that counted only its own nesting would start
    /// again from nothing each time the program called back into it, and the host stack would
    /// run out long before any one count did.
    /// </remarks>
    public static Level Descend(string refusal)
    {
        try
        {
            Charge();
        }
        catch (PyRaise raise) when (raise.Exception.ExceptionType == PyExceptionType.RecursionError)
        {
            throw new PyRaise(new PyException(PyExceptionType.RecursionError, refusal));
        }

        return default;
    }

    /// <summary>A level taken by <see cref="Descend()"/>; a struct, so a per-element use allocates nothing.</summary>
    public readonly struct Level : IDisposable
    {
        /// <inheritdoc />
        public void Dispose() => Release();
    }

    /// <summary>
    /// Enters <paramref name="value"/>, or returns false when already inside it — or when
    /// entering would pass the recursion limit.
    /// </summary>
    /// <remarks>
    /// Entering charges a level of recursion (see <see cref="Charge"/>). A rendering that
    /// cannot go deeper elides the rest as <c>...</c>, which is upstream's answer for a
    /// repr past the limit; a comparison (<see cref="EnterComparison"/>) raises instead.
    /// </remarks>
    public static bool TryEnter(object value)
    {
        active ??= new HashSet<object>(ReferenceEqualityComparer.Instance);

        if (!active.Add(value))
        {
            return false;
        }

        try
        {
            Charge();
        }
        catch (PyRaise raise) when (raise.Exception.ExceptionType == PyExceptionType.RecursionError)
        {
            active.Remove(value);
            return false;
        }

        return true;
    }

    /// <summary>Leaves a container entered with <see cref="TryEnter"/>.</summary>
    public static void Exit(object value)
    {
        if (active?.Remove(value) == true)
        {
            Release();
        }
    }

    /// <summary>
    /// Enters a container for a comparison, refusing to re-enter one already being
    /// compared.
    /// </summary>
    /// <remarks>
    /// Rendering a cycle can elide it with <c>...</c>, but comparing one has no such
    /// answer: CPython gives up and raises, and so does this rather than inventing a
    /// verdict or overflowing the host stack.
    /// </remarks>
    public static void EnterComparison(object value)
    {
        if (!TryEnter(value))
        {
            throw new PyRaise(new PyException(
                PyExceptionType.RecursionError, "maximum recursion depth exceeded in comparison"));
        }
    }
}

/// <summary><c>list</c>.</summary>
public sealed class PyList : PyObject
{
    /// <summary>Creates a list wrapping <paramref name="items"/>, which it then owns.</summary>
    public PyList(List<PyObject>? items = null) => Items = items ?? [];

    /// <summary>The elements.</summary>
    public List<PyObject> Items { get; }

    /// <inheritdoc />
    public override string TypeName => "list";

    /// <inheritdoc />
    public override void MeasureMemory(MemoryMeter meter)
    {
        ArgumentNullException.ThrowIfNull(meter);

        meter.Add(56 + (8L * Items.Capacity));

        foreach (var item in Items)
        {
            meter.Follow(item);
        }
    }

    /// <inheritdoc />
    public override bool IsTruthy() => Items.Count > 0;

    /// <inheritdoc />
    public override int? Length() => Items.Count;

    /// <inheritdoc />
    /// <remarks>
    /// The iteration follows the live list by index rather than a copy, so appending
    /// inside a <c>for</c> extends the loop — a Python behaviour scripts rely on, and a
    /// snapshot would hide.
    /// </remarks>
    public override IEnumerable<PyObject>? Iterate()
    {
        for (var i = 0; i < Items.Count; i++)
        {
            VirtualMachine.Tick();
            yield return Items[i];
        }
    }

    /// <inheritdoc />
    public override string Repr()
    {
        if (!RecursionGuard.TryEnter(this))
        {
            return "[...]";
        }

        try
        {
            // Walked by index against the live list, as CPython's does: an element whose
            // `__repr__` shortens or extends the list changes what the rest of the repr
            // sees, and re-reading the count each step is also what keeps that safe.
            var text = new System.Text.StringBuilder("[");

            for (var i = 0; i < Items.Count; i++)
            {
                if (i > 0)
                {
                    text.Append(", ");
                }

                VirtualMachine.Tick();
                text.Append(Items[i].Repr());
            }

            return text.Append(']').ToString();
        }
        finally
        {
            RecursionGuard.Exit(this);
        }
    }

    /// <inheritdoc />
    public override bool PyEquals(PyObject other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is not PyList list)
        {
            return false;
        }

        RecursionGuard.EnterComparison(this);

        try
        {
            return SequenceEquals(Items, list.Items);
        }
        finally
        {
            RecursionGuard.Exit(this);
        }
    }

    /// <inheritdoc />
    public override int? PyCompare(PyObject other) =>
        other is PyList list ? CompareSequences(Items, list.Items) : null;

    /// <inheritdoc />
    public override PyObject GetItem(PyObject index) => SequenceOps.GetItem(Items, index, "list", static items => new PyList(items));

    /// <inheritdoc />
    public override void SetItem(PyObject index, PyObject value)
    {
        if (index is PySlice slice)
        {
            SequenceOps.SetSlice(Items, slice, value);
            return;
        }

        if (index is not PyInt integer)
        {
            throw new PyRaise(PyErrors.TypeError($"list indices must be integers or slices, not {index.TypeName}"));
        }

        Items[PyStr.Normalize(integer.ToIndex(), Items.Count, "list assignment index out of range")] = value;
    }

    /// <inheritdoc />
    public override void DeleteItem(PyObject index)
    {
        if (index is PySlice slice)
        {
            var (start, _, step, count) = slice.Resolve(Items.Count);
            var positions = Enumerable.Range(0, count).Select(i => start + (i * step)).OrderDescending();

            foreach (var position in positions)
            {
                Items.RemoveAt(position);
            }

            return;
        }

        if (index is not PyInt integer)
        {
            throw new PyRaise(PyErrors.TypeError($"list indices must be integers or slices, not {index.TypeName}"));
        }

        Items.RemoveAt(PyStr.Normalize(integer.ToIndex(), Items.Count, "list assignment index out of range"));
    }

    internal static bool SequenceEquals(IReadOnlyList<PyObject> left, IReadOnlyList<PyObject> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            VirtualMachine.Tick();

            if (!SameOrEqual(left[i], right[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Signals that two sequences differ first at a pair that has no ordering.
    /// </summary>
    /// <remarks>
    /// It carries the pair so the comparison operator can name it, and so a NaN among them
    /// can answer false instead of raising.
    /// </remarks>
    internal sealed class UnorderedPair(PyObject left, PyObject right) : Exception
    {
        public PyObject Left { get; } = left;

        public PyObject Right { get; } = right;
    }

    internal static int CompareSequences(IReadOnlyList<PyObject> left, IReadOnlyList<PyObject> right)
    {
        // Ordering recurses into the first differing pair, which may itself be a sequence.
        using var level = RecursionGuard.Descend();

        var shared = Math.Min(left.Count, right.Count);

        for (var i = 0; i < shared; i++)
        {
            VirtualMachine.Tick();

            if (SameOrEqual(left[i], right[i]))
            {
                continue;
            }

            // The first differing pair decides; if it cannot be ordered, neither can the
            // sequences, which the caller reports (a NaN there makes the answer false
            // rather than an error).
            return left[i].PyCompare(right[i])
                ?? throw new UnorderedPair(left[i], right[i]);
        }

        return left.Count.CompareTo(right.Count);
    }
}

/// <summary><c>tuple</c>.</summary>
public class PyTuple : PyObject
{
    /// <summary>Creates a tuple.</summary>
    public PyTuple(IReadOnlyList<PyObject> items) => Items = items;

    /// <summary>The empty tuple.</summary>
    public static PyTuple Empty { get; } = new([]);

    /// <summary>The elements.</summary>
    public IReadOnlyList<PyObject> Items { get; }

    /// <inheritdoc />
    public override string TypeName => "tuple";

    /// <inheritdoc />
    public override void MeasureMemory(MemoryMeter meter)
    {
        ArgumentNullException.ThrowIfNull(meter);

        meter.Add(32 + (8L * Items.Count));

        foreach (var item in Items)
        {
            meter.Follow(item);
        }

        meter.FollowFields(this, below: typeof(PyTuple));
    }

    /// <inheritdoc />
    public override bool IsTruthy() => Items.Count > 0;

    /// <inheritdoc />
    public override int? Length() => Items.Count;

    /// <inheritdoc />
    public override IEnumerable<PyObject>? Iterate() => Items;

    /// <inheritdoc />
    public override string Repr()
    {
        if (!RecursionGuard.TryEnter(this))
        {
            return "(...)";
        }

        try
        {
            // A one-element tuple needs its trailing comma, or it reads as a
            // parenthesized value.
            return Items.Count == 1
                ? "(" + Items[0].Repr() + ",)"
                : "(" + string.Join(", ", Items.Select(static i => i.Repr())) + ")";
        }
        finally
        {
            RecursionGuard.Exit(this);
        }
    }

    /// <inheritdoc />
    public override bool PyEquals(PyObject other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is not PyTuple tuple || tuple.Items.Count != Items.Count)
        {
            return false;
        }

        RecursionGuard.EnterComparison(this);

        try
        {
            return PyList.SequenceEquals(Items, tuple.Items);
        }
        finally
        {
            RecursionGuard.Exit(this);
        }
    }

    /// <inheritdoc />
    public override int? PyCompare(PyObject other) =>
        other is PyTuple tuple ? PyList.CompareSequences(Items, tuple.Items) : null;

    /// <inheritdoc />
    public override BigInteger PyHash()
    {
        // A tuple of tuples hashes by recursion, as deep as the nesting goes.
        using var level = RecursionGuard.Descend();
        var hash = new BigInteger(0x345678);

        foreach (var item in Items)
        {
            hash = ((hash * 1000003) ^ item.PyHash()) & 0xFFFFFFFFFFFFFFF;
        }

        return hash;
    }

    /// <inheritdoc />
    public override PyObject GetItem(PyObject index) =>
        SequenceOps.GetItem(Items, index, "tuple", static items => new PyTuple(items));
}

/// <summary>Shared sequence indexing and slicing.</summary>
internal static class SequenceOps
{
    public static PyObject GetItem<T>(IReadOnlyList<PyObject> items, PyObject index, string typeName, Func<List<PyObject>, T> build)
        where T : PyObject
    {
        if (index is PySlice slice)
        {
            var (start, _, step, count) = slice.Resolve(items.Count);
            var result = new List<PyObject>(count);

            for (var i = 0; i < count; i++)
            {
                result.Add(items[start + (i * step)]);
            }

            return build(result);
        }

        if (index is not PyInt integer)
        {
            throw new PyRaise(PyErrors.TypeError(
                $"{typeName} indices must be integers or slices, not {index.TypeName}"));
        }

        return items[PyStr.Normalize(integer.ToIndex(), items.Count, $"{typeName} index out of range")];
    }

    public static void SetSlice(List<PyObject> items, PySlice slice, PyObject value)
    {
        var replacement = value.Iterate()?.ToList()
            ?? throw new PyRaise(PyErrors.TypeError("can only assign an iterable"));

        var (start, _, step, count) = slice.Resolve(items.Count);

        if (step == 1)
        {
            items.RemoveRange(start, count);
            items.InsertRange(start, replacement);
            return;
        }

        // An extended slice must be replaced element for element.
        if (replacement.Count != count)
        {
            throw new PyRaise(PyErrors.ValueError(
                $"attempt to assign sequence of size {replacement.Count} to extended slice of size {count}"));
        }

        for (var i = 0; i < count; i++)
        {
            items[start + (i * step)] = replacement[i];
        }
    }
}

/// <summary>
/// <c>dict</c>, preserving insertion order as Python guarantees.
/// </summary>
/// <remarks>
/// Keys are wrapped in <see cref="PyKey"/> so that <see cref="Dictionary{TKey,TValue}"/>
/// uses Python's hash and equality rather than .NET's — <c>1</c>, <c>1.0</c> and
/// <c>True</c> must be the same key, which reference or structural .NET equality would get
/// wrong in both directions.
/// </remarks>
public class PyDict : PyObject
{
    private readonly Dictionary<PyKey, int> _index;
    private readonly List<KeyValuePair<PyObject, PyObject>> _entries;

    /// <summary>Creates an empty dict.</summary>
    public PyDict()
    {
        _index = [];
        _entries = [];
    }

    /// <summary>Creates an empty dict sized for <paramref name="capacity"/> entries, so filling it never resizes.</summary>
    public PyDict(int capacity)
    {
        _index = new Dictionary<PyKey, int>(capacity);
        _entries = new List<KeyValuePair<PyObject, PyObject>>(capacity);
    }

    /// <summary>A shared empty dictionary, for bootstrapping.</summary>
    public static PyDict Empty { get; } = new();

    /// <inheritdoc />
    public override string TypeName => "dict";

    /// <inheritdoc />
    public override void MeasureMemory(MemoryMeter meter)
    {
        ArgumentNullException.ThrowIfNull(meter);

        // The entries, with the index over the same keys.
        meter.Add(96 + (40L * (_entries.Count + _index.Count) / 2));

        foreach (var (key, value) in _entries)
        {
            meter.Follow(key);
            meter.Follow(value);
        }

        meter.FollowFields(this, below: typeof(PyDict));
    }

    /// <summary>The entries, in insertion order.</summary>
    public IReadOnlyList<KeyValuePair<PyObject, PyObject>> Entries => _entries;

    /// <summary>The number of entries.</summary>
    public int Count => _entries.Count;

    /// <inheritdoc />
    public override bool IsTruthy() => _entries.Count > 0;

    /// <inheritdoc />
    public override int? Length() => _entries.Count;

    /// <inheritdoc />
    /// <remarks>
    /// The size is re-checked on every step: growing or shrinking a dictionary while
    /// looping over it would otherwise silently visit the wrong keys.
    /// </remarks>
    public override IEnumerable<PyObject>? Iterate() => IterateKeys();

    private IEnumerable<PyObject> IterateKeys()
    {
        var expected = _entries.Count;

        for (var i = 0; i < _entries.Count; i++)
        {
            yield return _entries[i].Key;

            if (_entries.Count != expected)
            {
                throw new PyRaise(PyErrors.RuntimeError("dictionary changed size during iteration"));
            }
        }
    }

    /// <inheritdoc />
    public override string Repr()
    {
        if (!RecursionGuard.TryEnter(this))
        {
            return "{...}";
        }

        try
        {
            // Walked by index against the live dict, as CPython's does. The pair is read
            // before either half is formatted, so an entry that deletes itself while its
            // key prints still shows its value.
            var text = new System.Text.StringBuilder("{");

            for (var i = 0; i < _entries.Count; i++)
            {
                if (i > 0)
                {
                    text.Append(", ");
                }

                var (key, value) = _entries[i];
                text.Append(key.Repr()).Append(": ").Append(value.Repr());
            }

            return text.Append('}').ToString();
        }
        finally
        {
            RecursionGuard.Exit(this);
        }
    }

    /// <inheritdoc />
    public override bool PyEquals(PyObject other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is not PyDict dict || dict.Count != Count)
        {
            return false;
        }

        RecursionGuard.EnterComparison(this);

        try
        {
            foreach (var (key, value) in _entries)
            {
                // Values compare through RichCompareBool upstream, so an identical object
                // matches without `__eq__` being asked — even one that always says no.
                if (!dict.TryGetValue(key, out var otherValue) || !SameOrEqual(value, otherValue))
                {
                    return false;
                }
            }

            return true;
        }
        finally
        {
            RecursionGuard.Exit(this);
        }
    }

    /// <inheritdoc />
    public override bool Contains(PyObject item) => TryGetValue(item, out _);

    /// <inheritdoc />
    public override PyObject GetItem(PyObject index) =>
        TryGetValue(index, out var value) ? value : throw new PyRaise(PyErrors.KeyError(index));

    /// <inheritdoc />
    public override void SetItem(PyObject index, PyObject value) => Set(index, value);

    /// <inheritdoc />
    public override void DeleteItem(PyObject index)
    {
        if (!Remove(index))
        {
            throw new PyRaise(PyErrors.KeyError(index));
        }
    }

    /// <summary>Looks up the <c>str</c> key <paramref name="key"/> without allocating one.</summary>
    public bool TryGetValue(string key, out PyObject value)
    {
        if (_index.TryGetValue(new PyKey(key), out var position))
        {
            value = _entries[position].Value;
            return true;
        }

        value = PyNone.Instance;
        return false;
    }

    /// <summary>Whether the <c>str</c> key <paramref name="key"/> is present, without allocating one.</summary>
    public bool ContainsKey(string key) => _index.ContainsKey(new PyKey(key));

    /// <summary>
    /// Sets the <c>str</c> key <paramref name="key"/>; a <see cref="PyStr"/> is made only when
    /// the key is new, since the dict has to store one.
    /// </summary>
    public void Set(string key, PyObject value)
    {
        if (_index.TryGetValue(new PyKey(key), out var position))
        {
            _entries[position] = new KeyValuePair<PyObject, PyObject>(_entries[position].Key, value);
            return;
        }

        Set(new PyStr(key), value);
    }

    /// <summary>Removes the <c>str</c> key <paramref name="key"/>.</summary>
    public bool Remove(string key) =>
        _index.TryGetValue(new PyKey(key), out var position) && Remove(_entries[position].Key);

    /// <summary>Reads a value by key.</summary>
    public bool TryGetValue(PyObject key, out PyObject value)
    {
        if (_index.TryGetValue(PyKey.For(key, "dict key"), out var position))
        {
            value = _entries[position].Value;
            return true;
        }

        value = PyNone.Instance;
        return false;
    }

    /// <summary>Inserts or replaces a value, keeping the original insertion position.</summary>
    public void Set(PyObject key, PyObject value)
    {
        var wrapped = PyKey.For(key, "dict key");

        if (_index.TryGetValue(wrapped, out var position))
        {
            _entries[position] = new KeyValuePair<PyObject, PyObject>(_entries[position].Key, value);
            return;
        }

        _index[wrapped] = _entries.Count;
        _entries.Add(new KeyValuePair<PyObject, PyObject>(key, value));
    }

    /// <summary>Removes a key. Returns false when it was absent.</summary>
    public bool Remove(PyObject key)
    {
        var wrapped = PyKey.For(key, "dict key");

        if (!_index.Remove(wrapped, out var position))
        {
            return false;
        }

        _entries.RemoveAt(position);

        // Every later entry shifted down by one.
        foreach (var entry in _index.Where(pair => pair.Value > position).ToList())
        {
            _index[entry.Key] = entry.Value - 1;
        }

        return true;
    }

    /// <summary>Removes every entry.</summary>
    public void Clear()
    {
        _index.Clear();
        _entries.Clear();
    }

    /// <summary>A shallow copy.</summary>
    public PyDict Copy()
    {
        var copy = Blank();

        foreach (var (key, value) in _entries)
        {
            copy.Set(key, value);
        }

        return copy;
    }

    /// <summary>
    /// A new, empty dict of this kind.
    /// </summary>
    /// <remarks>
    /// A subclass copies to its own type — `defaultdict(int, ...).copy()` is a defaultdict
    /// with the same factory, not a plain dict.
    /// </remarks>
    protected virtual PyDict Blank() => new();

    /// <summary>
    /// A new dict of this kind as its no-argument constructor would build it.
    /// </summary>
    /// <remarks>
    /// This is what the `fromkeys` classmethod builds. It differs from <see cref="Blank"/>
    /// for a defaultdict: a copy keeps the factory, `cls()` has none.
    /// </remarks>
    public virtual PyDict Fresh() => new();
}

/// <summary>Wraps a key so a .NET dictionary uses Python's hash and equality.</summary>
/// <remarks>
/// The hash is taken once, when the key is wrapped, for two reasons: a Python
/// <c>__hash__</c> may be arbitrarily expensive, and hashing may raise — which must happen
/// where the caller can say what the key was being used for, not from inside a .NET
/// dictionary operation.
/// </remarks>
internal readonly struct PyKey : IEquatable<PyKey>
{
    private readonly int _hash;
    private readonly string? _text;

    public PyKey(PyObject value)
    {
        Value = value;
        _hash = value.PyHash().GetHashCode();
    }

    /// <summary>
    /// A probe for the key <c>str(text)</c> that needs no <see cref="PyStr"/>: it hashes as
    /// that string would (<see cref="PyStr.PyHash"/>) and equals a stored <c>str</c> key with
    /// the same characters. Attribute names are looked up this way, on every access, so it
    /// is the difference between a lookup and an allocation.
    /// </summary>
    public PyKey(string text)
    {
        Value = null!;
        _text = text;
        _hash = new BigInteger(StringComparer.Ordinal.GetHashCode(text)).GetHashCode();
    }

    private PyKey(PyObject value, int hash)
    {
        Value = value;
        _hash = hash;
    }

    public PyObject Value { get; }

    /// <summary>Wraps a key, saying what it was being used for if hashing refuses.</summary>
    public static PyKey For(PyObject value, string role)
    {
        try
        {
            return new PyKey(value);
        }
        catch (PyRaise raise) when (raise.Exception.ExceptionType == PyExceptionType.TypeError)
        {
            throw new PyRaise(PyErrors.TypeError(
                $"cannot use '{value.TypeName}' as a {role} ({raise.Exception.Message})"));
        }
    }

    // Identity first, as `PyObject_RichCompareBool` does: a NaN is its own dict key even
    // though it equals nothing, including itself.
    public bool Equals(PyKey other)
    {
        if (_text is not null || other._text is not null)
        {
            var text = _text ?? other._text;
            var stored = _text is null ? Value : other.Value;

            return stored is null
                ? string.Equals(_text, other._text, StringComparison.Ordinal)
                : stored switch
                {
                    PyStr str => string.Equals(str.Value, text, StringComparison.Ordinal),
                    PyInstance { BuiltinValue: PyStr inner } => string.Equals(inner.Value, text, StringComparison.Ordinal),
                    _ => false,
                };
        }

        return PyObject.SameOrEqual(Value, other.Value);
    }

    public override bool Equals(object? obj) => obj is PyKey other && Equals(other);

    public override int GetHashCode() => _hash;
}

/// <summary><c>set</c>.</summary>
public sealed class PySet : PyObject
{
    private readonly Dictionary<PyKey, PyObject> _items = [];

    /// <summary>Creates a set, optionally seeded from <paramref name="items"/>.</summary>
    public PySet(IEnumerable<PyObject>? items = null)
    {
        if (items is null)
        {
            return;
        }

        foreach (var item in items)
        {
            Add(item);
        }
    }

    /// <summary>
    /// True for a <c>frozenset</c>, which differs from a set only in being immutable and
    /// therefore hashable.
    /// </summary>
    public bool IsFrozen { get; init; }

    /// <inheritdoc />
    public override string TypeName => IsFrozen ? "frozenset" : "set";

    /// <inheritdoc />
    public override void MeasureMemory(MemoryMeter meter)
    {
        ArgumentNullException.ThrowIfNull(meter);

        meter.Add(96 + (40L * _items.Count));

        foreach (var item in _items.Values)
        {
            meter.Follow(item);
        }
    }

    /// <summary>The members, in insertion order.</summary>
    public IReadOnlyCollection<PyObject> Items => _items.Values;

    /// <summary>The number of members.</summary>
    public int Count => _items.Count;

    /// <inheritdoc />
    public override bool IsTruthy() => _items.Count > 0;

    /// <inheritdoc />
    public override int? Length() => _items.Count;

    /// <inheritdoc />
    public override IEnumerable<PyObject>? Iterate() => Walk();

    /// <summary>Walks the members, refusing to continue if the set was resized.</summary>
    /// <remarks>
    /// Growing or shrinking a set while something iterates it would silently skip or repeat
    /// members, so it raises instead — the same guard a dict has.
    /// </remarks>
    private IEnumerable<PyObject> Walk()
    {
        var expected = _items.Count;

        foreach (var item in _items.Values.ToList())
        {
            yield return item;

            if (_items.Count != expected)
            {
                throw new PyRaise(PyErrors.RuntimeError("Set changed size during iteration"));
            }
        }
    }

    /// <inheritdoc />
    public override bool Contains(PyObject item) => _items.ContainsKey(PyKey.For(item, "set element"));

    /// <inheritdoc />
    public override string Repr()
    {
        // A frozenset of frozensets renders by recursion.
        using var level = RecursionGuard.Descend();

        // There is no empty-set literal; `set()` is the only way to write one. A frozenset
        // always names its type, since `{1, 2}` would read back as a set.
        if (_items.Count == 0)
        {
            return IsFrozen ? "frozenset()" : "set()";
        }

        // A snapshot, unlike a list's or a dict's: a member whose `__repr__` mutates the set
        // changes nothing about what this repr prints.
        var members = "{" + string.Join(", ", _items.Values.ToList().Select(static i => i.Repr())) + "}";
        return IsFrozen ? "frozenset(" + members + ")" : members;
    }

    /// <inheritdoc />
    public override BigInteger PyHash()
    {
        if (!IsFrozen)
        {
            return base.PyHash();
        }

        // A frozenset cannot change, so its hash is worked out once, as CPython does. That
        // is also what lets `frozenset({y})` be built over a deeply nested `y` without
        // re-walking the whole nesting at every level.
        if (_cachedHash is { } cached)
        {
            return cached;
        }

        using var level = RecursionGuard.Descend();
        var computed = ComputeFrozenHash();
        _cachedHash = computed;
        return computed;
    }

    private BigInteger? _cachedHash;

    private BigInteger ComputeFrozenHash()
    {
        // Order must not matter, so the members' hashes are combined commutatively.
        var hash = BigInteger.Zero;

        foreach (var item in _items.Values)
        {
            hash ^= item.PyHash();
        }

        return hash;
    }

    /// <inheritdoc />
    /// <remarks>
    /// A set-like dict view compares equal to a set of the same members, from either side —
    /// `{'a'} == d.keys()` and `d.keys() == {'a'}` both hold.
    /// </remarks>
    public override bool PyEquals(PyObject other) => other switch
    {
        PySet set => set.Count == Count && _items.Keys.All(set._items.ContainsKey),
        PyView { IsSetLike: true } view => view.PyEquals(this),
        _ => false,
    };

    /// <summary>Adds a member. Returns false when it was already present.</summary>
    public bool Add(PyObject item) => _items.TryAdd(PyKey.For(item, "set element"), item);

    /// <summary>Removes a member. Returns false when it was absent.</summary>
    public bool Remove(PyObject item) => _items.Remove(PyKey.For(item, "set element"));

    /// <summary>Removes every member.</summary>
    public void Clear() => _items.Clear();
}

/// <summary><c>range</c>.</summary>
public sealed class PyRange : PyObject
{
    /// <summary>Creates a range.</summary>
    public PyRange(BigInteger start, BigInteger stop, BigInteger step)
    {
        if (step.IsZero)
        {
            throw new PyRaise(PyErrors.ValueError("range() arg 3 must not be zero"));
        }

        Start = start;
        Stop = stop;
        Step = step;
    }

    /// <summary>The first value.</summary>
    public BigInteger Start { get; }

    /// <summary>The exclusive bound.</summary>
    public BigInteger Stop { get; }

    /// <summary>The increment.</summary>
    public BigInteger Step { get; }

    /// <inheritdoc />
    public override string TypeName => "range";

    /// <inheritdoc />
    /// <remarks>
    /// A range is immutable, so it is hashable — by the values it yields, which is why
    /// two ranges that describe the same sequence hash alike however they were spelled.
    /// </remarks>
    public override BigInteger PyHash()
    {
        var count = Count;

        // An empty range hashes as an empty sequence, and a one-element range ignores its
        // step, because neither is observable in what the range yields.
        return count.IsZero
            ? new PyTuple([]).PyHash()
            : new PyTuple(count.IsOne
                ? [PyInt.From(count), PyInt.From(Start)]
                : [PyInt.From(count), PyInt.From(Start), PyInt.From(Step)]).PyHash();
    }

    /// <summary>
    /// The number of values the range yields, as <c>len()</c> reports it.
    /// </summary>
    /// <remarks>
    /// CPython's <c>len</c> returns an ssize_t, so a range of up to 2**63-1 members has a
    /// length while a longer one raises — a boundary two fixtures pin exactly.
    /// </remarks>
    public BigInteger LongCount =>
        Count <= long.MaxValue
            ? Count
            : throw new PyRaise(new PyException(
                PyExceptionType.OverflowError, "Python int too large to convert to C ssize_t"));

    /// <summary>The number of values the range yields.</summary>
    public BigInteger Count
    {
        get
        {
            var span = Step > 0 ? Stop - Start : Start - Stop;
            if (span <= 0)
            {
                return BigInteger.Zero;
            }

            return ((span - 1) / BigInteger.Abs(Step)) + 1;
        }
    }

    /// <inheritdoc />
    public override bool IsTruthy() => Count > 0;

    /// <inheritdoc />
    public override int? Length()
    {
        var count = Count;

        // A range may be longer than an int can hold; `len()` on one is an OverflowError
        // in CPython too, not a host crash. `len()` itself goes through LongCount, which
        // has ssize_t's reach — this is the narrower host-side limit.
        if (count > int.MaxValue)
        {
            throw new PyRaise(new PyException(
                PyExceptionType.OverflowError, count > long.MaxValue
                    ? "Python int too large to convert to C ssize_t"
                    : "cannot fit 'int' into an index-sized integer"));
        }

        return (int)count;
    }

    /// <inheritdoc />
    public override string Repr() =>
        Step.IsOne ? $"range({Start}, {Stop})" : $"range({Start}, {Stop}, {Step})";

    /// <inheritdoc />
    /// <remarks>
    /// Two ranges are equal when they yield the same sequence, not when they were spelled
    /// alike: `range(0, 3, 2) == range(0, 4, 2)`, and every empty range equals every other.
    /// </remarks>
    public override bool PyEquals(PyObject other)
    {
        if (other is not PyRange range)
        {
            return false;
        }

        var count = Count;

        return count == range.Count
            && (count.IsZero || (Start == range.Start && (count.IsOne || Step == range.Step)));
    }

    /// <inheritdoc />
    /// <remarks>
    /// Membership is arithmetic, never a scan: a range may hold more members than could be
    /// enumerated in any amount of time, and `x in range(-(2**63), 2**63 - 1, 3)` is
    /// expected to answer at once. A non-number is simply absent rather than a type error.
    /// </remarks>
    public override bool Contains(PyObject item)
    {
        BigInteger value;

        switch (item)
        {
            case PyInt integer:
                value = integer.Value;
                break;

            // A float belongs only when it is exactly one of the members; 2.0**63 is a
            // whole number but still outside a range that stops at 2**63-1.
            case PyFloat { Value: var number }
                when !double.IsNaN(number) && !double.IsInfinity(number) && Math.Floor(number) == number:
                value = new BigInteger(number);
                break;

            default:
                return false;
        }

        var offset = value - Start;

        return !BigInteger.Remainder(offset, Step).IsZero
            ? false
            : offset / Step is var index && index >= 0 && index < Count;
    }

    /// <inheritdoc />
    public override IEnumerable<PyObject>? Iterate()
    {
        var count = Count;

        for (BigInteger i = 0; i < count; i++)
        {
            VirtualMachine.Tick();
            yield return PyInt.From(Start + (i * Step));
        }
    }

    /// <inheritdoc />
    public override PyObject GetItem(PyObject index)
    {
        // Slicing a range yields a range rather than a list — the point of the type is that
        // it never materialises its members.
        if (index is PySlice slice)
        {
            var length = Length() ?? 0;
            var (from, _, by, taken) = slice.Resolve(length);
            var first = Start + (from * Step);
            var stride = Step * by;

            return new PyRange(first, first + (taken * stride), taken == 0 ? Step : stride);
        }

        if (index is not PyInt integer)
        {
            throw new PyRaise(PyErrors.TypeError($"range indices must be integers, not {index.TypeName}"));
        }

        var count = Count;
        var position = integer.Value < 0 ? count + integer.Value : integer.Value;

        if (position < 0 || position >= count)
        {
            throw new PyRaise(PyErrors.IndexError("range object index out of range"));
        }

        return PyInt.From(Start + (position * Step));
    }
}

/// <summary>
/// A <c>dict_keys</c>, <c>dict_values</c> or <c>dict_items</c> view.
/// </summary>
/// <remarks>
/// A view is not a list, and the difference is observable: its type name appears in error
/// messages and <c>repr</c>, and the key and item views take part in the set operators
/// while the value view does not.
/// </remarks>
public sealed class PyView : PyObject
{
    private readonly PyDict _source;
    private readonly Func<KeyValuePair<PyObject, PyObject>, PyObject> _select;

    /// <summary>Creates a view.</summary>
    /// <param name="typeName">The Python type name, such as <c>dict_keys</c>.</param>
    /// <param name="source">The dict the view reads.</param>
    /// <param name="select">What each entry contributes: its key, its value, or the pair.</param>
    /// <param name="isSetLike">Whether the view supports the set operators.</param>
    public PyView(
        string typeName,
        PyDict source,
        Func<KeyValuePair<PyObject, PyObject>, PyObject> select,
        bool isSetLike)
    {
        TypeName = typeName;
        _source = source;
        _select = select;
        IsSetLike = isSetLike;
    }

    // A view is a window on its dict, not a copy of it: what it yields is recomputed on
    // every read, so a dict mutated after the view was taken shows the new contents.
    private List<PyObject> Members => [.. _source.Entries.Select(_select)];


    /// <inheritdoc />
    public override string TypeName { get; }

    /// <summary>Whether this view participates in the set operators.</summary>
    public bool IsSetLike { get; }

    /// <inheritdoc />
    public override int? Length() => Members.Count;

    /// <inheritdoc />
    public override bool IsTruthy() => Members.Count > 0;

    /// <inheritdoc />
    public override IEnumerable<PyObject>? Iterate() => Walk();

    /// <summary>Walks the dict entry by entry, refusing to continue if it was resized.</summary>
    /// <remarks>
    /// The check is what CPython's `di_used` guard does: growing or shrinking a dict while
    /// something iterates it would silently skip or repeat entries, so it raises instead.
    /// </remarks>
    private IEnumerable<PyObject> Walk()
    {
        var expected = _source.Entries.Count;

        for (var i = 0; i < _source.Entries.Count; i++)
        {
            yield return _select(_source.Entries[i]);

            if (_source.Entries.Count != expected)
            {
                throw new PyRaise(PyErrors.RuntimeError("dictionary changed size during iteration"));
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// An items view answers by looking the key up, so an unhashable one is an error rather
    /// than a miss — a pair whose key could never be in a dict is not simply absent.
    /// </remarks>
    public override bool Contains(PyObject item)
    {
        // The set-like views answer by looking the key up, so an unhashable one is an error
        // rather than a miss — a key that could never be in a dict is not simply absent. A
        // values view is a linear scan by value and takes any probe at all.
        var probe = TypeName switch
        {
            "dict_keys" => item,
            "dict_items" when item is PyTuple { Items: [var key, _] } => key,
            _ => null,
        };

        if (probe is not null)
        {
            _ = PyKey.For(probe, "dict key");
        }

        return Members.Any(candidate => SameOrEqual(candidate, item));
    }

    /// <inheritdoc />
    public override string Repr()
    {
        // A view's members may be views of dicts holding views, nested without end, or
        // the dict it views: elided past the depth or on a cycle, as containers are.
        if (!RecursionGuard.TryEnter(this))
        {
            return "...";
        }

        try
        {
            return TypeName + "([" + string.Join(", ", Members.Select(static i => i.Repr())) + "])";
        }
        finally
        {
            RecursionGuard.Exit(this);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Only the set-like views compare by contents. A values view has no rich comparison at
    /// all upstream, so it falls back to identity: two separate ones are never equal, even
    /// over the same dict.
    /// </remarks>
    public override bool PyEquals(PyObject other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        using var level = RecursionGuard.Descend();

        return IsSetLike && other switch
        {
            PyView view => view.IsSetLike
                && Members.Count == view.Members.Count
                && Members.All(item => view.Members.Any(item.PyEquals)),

            PySet set => Members.Count == set.Count && Members.All(set.Contains),
            _ => false,
        };
    }
}
