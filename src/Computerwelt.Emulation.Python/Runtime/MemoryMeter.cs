using System.Collections;
using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Computerwelt.Emulation.Python.Compilation;

namespace Computerwelt.Emulation.Python.Runtime;

/// <summary>
/// Measures, approximately, the memory a program holds: everything reachable from its
/// namespace, its modules and its running frames, at the size each object takes here.
/// </summary>
/// <remarks>
/// <para>
/// .NET cannot say how much of the heap belongs to one tenant, so this walks the program's
/// own objects instead, asking each what it holds (<see cref="PyObject.MeasureMemory"/>).
/// Objects are visited once each, and so are large leaves (strings, bytes, big integers) and
/// the storage objects share — an array's buffer, which every view of it points at — which is
/// what keeps <c>[s] * 1000</c> from counting <c>s</c> a thousand times. Small leaves are
/// counted per reference: an overestimate only when one small object is referenced very many
/// times, which costs a few bytes each.
/// </para>
/// <para>
/// The walk is iterative, so a list nested a million deep costs no host stack, and it stops
/// as soon as the total passes the limit it is checking against.
/// </para>
/// <para>
/// A type that says nothing about itself is measured by its fields, whatever they are called
/// and whoever adds the next one: a type nobody remembered to count was how a program kept
/// gigabytes past its limit. The types there are millions of say it themselves, for speed.
/// </para>
/// </remarks>
public sealed class MemoryMeter
{
    /// <summary>Leaves at least this large are visited once, however often they are referenced.</summary>
    private const long SharedLeafThreshold = 256;

    /// <summary>What the runtime puts before an object's fields, and the rounding after them.</summary>
    private const int ObjectHeader = 20;

    private readonly HashSet<object> _visited = new(ReferenceEqualityComparer.Instance);
    private readonly Stack<object> _pending = new();
    private long _total;

    private MemoryMeter()
    {
    }

    /// <summary>Returns the estimate, or a figure past <paramref name="stopAt"/> as soon as it is certain to be.</summary>
    /// <param name="machine">The machine whose program to measure.</param>
    /// <param name="stopAt">The figure past which it does not matter how much more there is.</param>
    /// <param name="objects">
    /// How many objects the last measurement visited, for this one to make room for; set to
    /// how many this one did.
    /// </param>
    internal static long Estimate(VirtualMachine machine, long stopAt, ref int objects)
    {
        var meter = new MemoryMeter();
        meter._visited.EnsureCapacity(objects);

        foreach (var entry in machine.Globals.Entries)
        {
            meter.Follow(entry.Key);
            meter.Follow(entry.Value);
        }

        foreach (var module in machine.Modules.Values)
        {
            meter.Follow(module);
        }

        foreach (var frame in machine.CallStack)
        {
            meter.FollowFrame(frame);
        }

        meter.Drain(stopAt, machine);
        objects = meter._visited.Count;
        return meter._total;
    }

    /// <summary>What <paramref name="values"/> hold between them, for a test to compare.</summary>
    internal static long Estimate(params PyObject[] values)
    {
        var meter = new MemoryMeter();

        foreach (var value in values)
        {
            meter.Follow(value);
        }

        meter.Drain(long.MaxValue);
        return meter._total;
    }

    /// <summary>Adds memory the object being measured holds itself, in bytes.</summary>
    public void Add(long bytes) => _total += bytes;

    /// <summary>Counts <paramref name="value"/>, and later whatever it holds, unless it was already.</summary>
    public void Follow(PyObject? value)
    {
        switch (value)
        {
            // Shared singletons cost nothing per reference.
            case null or PyNone or PyEllipsis or PyBool:
                return;

            case PyInt small when small.GetType() == typeof(PyInt) && small.Value >= -5 && small.Value <= 256:
                return;
        }

        var leaf = LeafSize(value);

        if (leaf < 0)
        {
            if (_visited.Add(value))
            {
                _pending.Push(value);
            }
        }
        else if (leaf < SharedLeafThreshold || _visited.Add(value))
        {
            _total += leaf;
        }
    }

    /// <summary>
    /// Counts host storage a Python object keeps its contents in: an array, a collection, a
    /// buffer, a delegate and what it captured, or an object of the interpreter's own. Anything
    /// else is the host's and costs the program nothing.
    /// </summary>
    public void FollowStorage(object? storage)
    {
        switch (storage)
        {
            case null:
                return;

            case PyObject value:
                Follow(value);
                return;

            case string text:
            {
                var size = 24 + (2L * text.Length);

                if (size < SharedLeafThreshold || _visited.Add(text))
                {
                    _total += size;
                }

                return;
            }

            case BigInteger number:
                _total += number.GetByteCount();
                return;

            // Small, and what it captured is what is visited once: an iterator has one each.
            case Delegate function:
                _total += 64;
                FollowStorage(function.Target);
                return;
        }

        var type = storage.GetType();

        if (type.IsValueType)
        {
            // Boxed to be looked at: its size is part of what holds it.
            WalkFields(storage, Plan.For(type).Fields);
        }
        else if (Plan.For(type).Followed && _visited.Add(storage))
        {
            _pending.Push(storage);
        }
    }

    /// <summary>
    /// Counts what the fields of <paramref name="value"/> hold — all of them, or for a type
    /// that counts its base's itself, those declared by types deriving from <paramref name="below"/>.
    /// </summary>
    public void FollowFields(PyObject value, Type? below = null)
    {
        ArgumentNullException.ThrowIfNull(value);

        var type = value.GetType();

        if (type != below)
        {
            WalkFields(value, Plan.For(type).FieldsBelow(below));
        }
    }

    internal void FollowFrame(VirtualMachine.Frame frame)
    {
        _total += 64 + (8L * frame.Locals.Length) + (8L * frame.Stack.Count);

        foreach (var local in frame.Locals)
        {
            Follow(local);
        }

        foreach (var item in frame.Stack)
        {
            Follow(item);
        }

        foreach (var cell in frame.CapturedCells)
        {
            Follow(cell.Value);
        }

        Follow(frame.CurrentException);

        // Not the program's own namespace for a function of a library's, or of `exec`'s.
        Follow(frame.Globals);
    }

    private void Drain(long stopAt, VirtualMachine? machine = null)
    {
        for (var walked = 1; _total <= stopAt && _pending.TryPop(out var next); walked++)
        {
            // Millions of small objects take a while to walk, and the run's time is passing.
            if (walked % 4096 == 0)
            {
                machine?.CheckClock();
            }

            if (next is PyObject value)
            {
                _total += ObjectHeader;
                value.MeasureMemory(this);
            }
            else
            {
                WalkStorage(next);
            }
        }
    }

    private void WalkStorage(object storage)
    {
        switch (storage)
        {
            case PyObject?[] values:
                _total += 24 + (8L * values.Length);

                foreach (var value in values)
                {
                    Follow(value);
                }

                return;

            case List<PyObject> list:
                _total += 56 + (8L * list.Capacity);

                foreach (var item in list)
                {
                    Follow(item);
                }

                return;

            case Dictionary<string, PyObject> named:
                _total += 96 + (48L * named.Count);

                foreach (var (key, value) in named)
                {
                    FollowStorage(key);
                    Follow(value);
                }

                return;

            case VirtualMachine.Frame frame:
                FollowFrame(frame);
                return;

            case CodeObject code:
                _total += 256 + (16L * code.Instructions.Count);

                foreach (var constant in code.Constants)
                {
                    Follow(constant);
                }

                foreach (var nested in code.NestedCode)
                {
                    FollowStorage(nested);
                }

                return;

            case StringBuilder builder:
                _total += 64 + (2L * builder.Capacity);
                return;

            case MemoryStream stream:
                _total += 64 + stream.Capacity;
                return;

            // What the engine compiled the pattern to, which grows with it.
            case Regex regex:
                _total += 2048 + (32L * regex.ToString().Length);
                return;

            case Match:
                _total += 512;
                return;
        }

        var plan = Plan.For(storage.GetType());

        if (plan.Element is { } element && storage is IEnumerable items)
        {
            var count = storage is ICollection sized ? sized.Count : -1;
            var each = element.Size + plan.EntryOverhead;

            if (count >= 0 && !element.Holds)
            {
                _total += 32 + (count * each);
                return;
            }

            _total += 32;

            foreach (var item in items)
            {
                _total += each;
                FollowStorage(item);
            }

            return;
        }

        _total += ObjectHeader;
        WalkFields(storage, plan.Fields);
    }

    private void WalkFields(object holder, Plan.Field[] fields)
    {
        foreach (var field in fields)
        {
            _total += 8;
            FollowStorage(field.Info.GetValue(holder));
        }
    }

    /// <summary>The size of a value with no references to follow, or -1 for one that has them.</summary>
    private static long LeafSize(PyObject value) => value switch
    {
        PyStr text => 48 + (2L * text.Value.Length) + text.IndexSize,
        PyBytes bytes => 48 + bytes.Value.Length,
        PyInt integer => 40 + (integer.Value.GetByteCount() is var n && n > 8 ? 24 + n : 0),
        PyFloat => 24,
        PyComplex => 32,
        PyRange => 64,
        _ => -1,
    };

    /// <summary>
    /// The fields of <paramref name="type"/> that could hold memory and that
    /// <see cref="FollowFields"/> would nonetheless pass over, because nothing here says what
    /// their type is: neither how to count it nor that it is not the program's. A test asks
    /// this of every type there is.
    /// </summary>
    internal static IEnumerable<FieldInfo> Unaccounted(Type type) =>
        Plan.InstanceFields(type).Where(static field =>
            Plan.Holds(field.FieldType) && !Plan.IsKnown(field.FieldType) && !Plan.IsHosts(field.FieldType));

    /// <summary>The fields of <paramref name="type"/> itself that hold memory of the program's.</summary>
    internal static IEnumerable<FieldInfo> Holding(Type type) =>
        Plan.InstanceFields(type).Where(field =>
            field.DeclaringType == type && Plan.Holds(field.FieldType) && !Plan.IsHosts(field.FieldType));

    /// <summary>How the instances of one type are walked: worked out once per type, by reflection.</summary>
    private sealed class Plan
    {
        private static readonly ConcurrentDictionary<Type, Plan> Plans = new();

        private static readonly Assembly Own = typeof(PyObject).Assembly;

        private Plan(Type type)
        {
            Followed = IsKnown(type) && !IsHosts(type);
            Element = ElementOf(type);

            // A hash table's entry also has its hash code, its link and its bucket.
            EntryOverhead = type.IsArray || typeof(IList).IsAssignableFrom(type) ? 0 : 16;

            Fields = [.. InstanceFields(type)
                .Where(field => Holds(field.FieldType) && !IsHosts(field.FieldType) && (IsOurs(type) || HoldsValues(field.FieldType)))
                .Select(static field => new Field(field))];
        }

        public bool Followed { get; }

        public Field[] Fields { get; }

        /// <summary>What a collection's items are, or null for a type that is not a collection.</summary>
        public ElementType? Element { get; }

        public int EntryOverhead { get; }

        public static Plan For(Type type) => Plans.GetOrAdd(type, static t => new Plan(t));

        public Field[] FieldsBelow(Type? below) => below is null
            ? Fields
            : [.. Fields.Where(field => below.IsAssignableFrom(field.Info.DeclaringType) && field.Info.DeclaringType != below)];

        public static IEnumerable<FieldInfo> InstanceFields(Type type)
        {
            for (var level = type; level is not null && level != typeof(object) && level != typeof(PyObject); level = level.BaseType)
            {
                foreach (var field in level.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    yield return field;
                }
            }
        }

        /// <summary>Whether a value of this type is, or has, a reference.</summary>
        public static bool Holds(Type type) =>
            !type.IsPrimitive && !type.IsEnum && !type.IsPointer
            && (!type.IsValueType || InstanceFields(type).Any(static field => field.FieldType != field.DeclaringType && Holds(field.FieldType)));

        /// <summary>
        /// What is the host's, or shared by every run of the process, and so never the
        /// program's to be charged for.
        /// </summary>
        public static bool IsHosts(Type type) =>
            type == typeof(VirtualMachine)
            || type == typeof(ExecutionLimits)
            || type == typeof(PythonHostContext)
            || type == typeof(Modules.StandardLibraryContext)
            || type == typeof(HostObjects.HostObjectPolicy)
            || type == typeof(HostObjects.HostShape)
            || type == typeof(TimeZoneInfo)
            || type == typeof(TimeSpan) || type == typeof(DateTime)
            || typeof(IPyFileSystem).IsAssignableFrom(type)
            || typeof(TimeProvider).IsAssignableFrom(type)
            || typeof(MemberInfo).IsAssignableFrom(type)
            || (type.Assembly == Own && type.Namespace == typeof(Parsing.Parser).Namespace);

        /// <summary>
        /// Whether <see cref="WalkStorage"/> has a way to count this type, or it is one whose
        /// instances are looked at to see: an interface, <c>object</c>.
        /// </summary>
        public static bool IsKnown(Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;

            return typeof(PyObject).IsAssignableFrom(type)
                || type.Assembly == Own
                || type.IsGenericParameter
                || type == typeof(object) || type == typeof(string) || type == typeof(BigInteger)
                || type == typeof(StringBuilder) || type == typeof(MemoryStream)
                || type == typeof(Regex) || type == typeof(Match) || typeof(Delegate).IsAssignableFrom(type)
                || type.IsArray
                || typeof(IEnumerator).IsAssignableFrom(type)
                || typeof(ITuple).IsAssignableFrom(type)
                || type.Namespace?.StartsWith("System.Collections", StringComparison.Ordinal) == true
                || type.Namespace == "System.Linq"

                // A host's type: only for the values of ours it holds.
                || type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false);
        }

        private static bool IsOurs(Type type) =>
            type.Assembly == Own || type.Assembly == typeof(object).Assembly || type.Assembly == typeof(Enumerable).Assembly
            || type.Namespace?.StartsWith("System.Collections", StringComparison.Ordinal) == true;

        /// <summary>
        /// Whether a field declared with this type holds Python values. For a type outside this
        /// assembly the rest is the host's data, which the program neither made nor can grow.
        /// </summary>
        private static bool HoldsValues(Type type) =>
            typeof(PyObject).IsAssignableFrom(type)
            || (type.IsArray && HoldsValues(type.GetElementType()!))
            || (type.IsGenericType && IsKnown(type) && !typeof(Delegate).IsAssignableFrom(type)
                && type.GetGenericArguments().Any(static argument => HoldsValues(argument)));

        private static ElementType? ElementOf(Type type)
        {
            if (type.IsArray)
            {
                return new ElementType(type.GetElementType()!);
            }

            if (type.Namespace?.StartsWith("System.Collections", StringComparison.Ordinal) != true
                || typeof(IEnumerator).IsAssignableFrom(type))
            {
                return null;
            }

            var collection = type.GetInterfaces().FirstOrDefault(static i =>
                i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));

            return collection is null ? null : new ElementType(collection.GetGenericArguments()[0]);
        }

        public readonly record struct Field(FieldInfo Info);

        public sealed class ElementType(Type type)
        {
            private static readonly MethodInfo SizeOf = typeof(Unsafe).GetMethod(nameof(Unsafe.SizeOf))!;

            public bool Holds { get; } = Plan.Holds(type);

            public int Size { get; } = (int)SizeOf.MakeGenericMethod(type).Invoke(null, null)!;
        }
    }
}
