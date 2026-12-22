using System.Text;

namespace Computerwelt.Emulation.Bash.Builtins.Jq;

/// <summary>
/// The execution budget of the filter running on this thread, for the operations on values that
/// have no other way to it.
/// </summary>
/// <remarks>
/// Comparing, writing and copying values is done by static functions, called from everywhere,
/// and each can be made to take as long or as much memory as the script likes: a value may hold
/// the same part many times over, so sixty steps of <c>[., .]</c> are written as 2⁶⁰ of them.
/// A filter runs from start to end without leaving its thread, so the budget is set for that
/// thread while it does (<see cref="Enter"/>) and never outlives it: no run sees another's.
/// </remarks>
internal static class JqBudget
{
    [ThreadStatic]
    private static ExecutionBudget? t_current;

    /// <summary>Makes <paramref name="budget"/> this thread's until the scope ends. Do not await within it.</summary>
    public static Scope Enter(ExecutionBudget budget)
    {
        var previous = t_current;
        t_current = budget;
        return new Scope(previous);
    }

    /// <summary>Reports work to the clock.</summary>
    public static void Step(long steps = 1) => t_current?.Poll(steps);

    /// <summary>Checks an allocation before it is made.</summary>
    public static void Check(long bytes) => t_current?.CheckAllocation(bytes);

    /// <summary>Counts text being built, now and then.</summary>
    public static void Check(StringBuilder text) => t_current?.CheckAllocation(2L * text.Length);

    /// <summary>Counts memory held until the command ends, as its inputs are.</summary>
    public static void Hold(long bytes) => t_current?.HoldMemory(bytes);

    /// <summary>Counts memory a value was given.</summary>
    public static void NoteBytes(long bytes) => t_current?.NoteAllocation(bytes);

    /// <summary>Counts a value just made, but not what it is made of.</summary>
    public static JsonValue Note(JsonValue value)
    {
        t_current?.NoteAllocation(SizeOf(value));
        return value;
    }

    /// <summary>Runs <paramref name="build"/>, giving back what it held when it is done.</summary>
    public static JsonValue Built(Func<JsonValue> build)
    {
        if (t_current is not { } budget)
        {
            return build();
        }

        using var memory = budget.EnterMemory();
        return build();
    }

    /// <summary>The size of a value, without the values in it.</summary>
    public static long SizeOf(JsonValue value) => value switch
    {
        JsonString text => 24 + ExecutionBudget.SizeOf(text.Value),
        JsonNumber => 24,
        JsonArray array => 64 + (8L * array.Items.Count),
        JsonObject json => 200 + (64L * json.Count),
        _ => 0,
    };

    /// <summary>The previous budget, put back when disposed.</summary>
    internal readonly struct Scope(ExecutionBudget? previous) : IDisposable
    {
        /// <summary>Ends the scope.</summary>
        public void Dispose() => t_current = previous;
    }
}

/// <summary>
/// The values a filter's running parts hold: what each pipe is feeding, each fold has
/// accumulated, each array has collected.
/// </summary>
internal sealed class JqMemory : IMemoryRoot
{
    private readonly HashSet<Slot> _slots = [];

    /// <summary>Starts a part that holds a value, until disposed.</summary>
    public Slot Hold()
    {
        var slot = new Slot(this);
        _slots.Add(slot);
        return slot;
    }

    /// <summary>Collects a stream into a list, counting it as it grows.</summary>
    public List<JsonValue> Collect(IEnumerable<JsonValue> values)
    {
        // A single value, as most filters yield, needs no counting.
        if (values is JsonValue[] { Length: <= 1 } few)
        {
            return [.. few];
        }

        var items = new List<JsonValue>();
        using var slot = Hold();
        slot.Items = items;

        foreach (var value in values)
        {
            JqBudget.Step();
            items.Add(value);

            if ((items.Count & 255) == 0)
            {
                JqBudget.NoteBytes(256 * 16);
            }
        }

        return items;
    }

    /// <inheritdoc />
    public void Measure(ExecutionBudget.MemoryMeasure measure)
    {
        // A value may be nested as deep as a program cares to make it, so this does not recurse.
        var pending = new Stack<JsonValue>();

        foreach (var slot in _slots)
        {
            measure.Add(slot.Text);

            if (slot.Value is { } value)
            {
                pending.Push(value);
            }

            if (slot.Items is { } items)
            {
                measure.Add(16L * items.Count);
                PushAll(items);
            }

            while (pending.TryPop(out var next))
            {
                JqBudget.Step();

                switch (next)
                {
                    case JsonNumber number when measure.Visit(number):
                        measure.Add(24);
                        break;

                    case JsonString text when measure.Visit(text):
                        measure.Add(24);
                        measure.Add(text.Value);
                        break;

                    case JsonArray array when measure.Visit(array):
                        measure.Add(JqBudget.SizeOf(array));
                        PushAll(array.Items);
                        break;

                    case JsonObject json when measure.Visit(json):
                        measure.Add(JqBudget.SizeOf(json));

                        foreach (var (key, member) in json.Entries())
                        {
                            measure.Add(key);
                            pending.Push(member);
                        }

                        break;
                }
            }
        }

        void PushAll(List<JsonValue> items)
        {
            foreach (var item in items)
            {
                pending.Push(item);
            }
        }
    }

    /// <summary>What one part of a running filter holds.</summary>
    internal sealed class Slot(JqMemory memory) : IDisposable
    {
        /// <summary>The value it is working on.</summary>
        public JsonValue? Value { get; set; }

        /// <summary>The values it has collected.</summary>
        public List<JsonValue>? Items { get; set; }

        /// <summary>The text it has put together.</summary>
        public string? Text { get; set; }

        /// <inheritdoc />
        public void Dispose() => memory._slots.Remove(this);
    }
}
