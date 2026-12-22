using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Computerwelt.Emulation.Python.Runtime;

namespace Computerwelt.Playwright.Interop;

/// <summary>
/// Carries values across the boundary between the sandbox and the page.
/// </summary>
/// <remarks>
/// The wire between them is JSON, which is narrower than either side: a Python object with
/// no JSON shape cannot be sent, and a JavaScript value with none cannot be returned. Both
/// directions say so rather than approximating — a set that arrived as a list, or a
/// <c>function</c> that arrived as <c>None</c>, is a bug the script would find much later.
/// </remarks>
internal static class Values
{
    /// <summary>
    /// How deep a value sent to the page may nest. Past it the value is refused, which also bounds
    /// the host's own stack: the conversion recurses once per level.
    /// </summary>
    public const int MaxDepth = 64;

    /// <summary>How deep a value the page returns may nest before it is refused.</summary>
    public const int MaxReturnDepth = 256;

    /// <summary>Turns a Python value into the argument <c>evaluate</c> sends to the page.</summary>
    /// <remarks>
    /// A container that holds itself - <c>l = []; l.append(l)</c> - has no JSON shape, and walking
    /// it would recurse until the host's stack ran out, so it is refused as <c>ValueError</c>, the
    /// way <c>json.dumps</c> refuses it. Only the containers on the path being walked count: the
    /// same list reached twice from different places is a tree, and is sent twice.
    /// </remarks>
    public static object? ToScript(PyObject? value, string where) =>
        ToScript(value, where, new HashSet<PyObject>(ReferenceEqualityComparer.Instance), 0);

    private static object? ToScript(PyObject? value, string where, HashSet<PyObject> path, int depth)
    {
        VirtualMachine.Tick();

        switch (value)
        {
            case null or PyNone:
                return null;
            case PyBool flag:
                return flag.Value;
            case PyInt integer:
                return Number(integer.Value);
            case PyFloat number:
                return number.Value;
            case PyStr text:
                return text.Value;
            case PyList or PyTuple or PyDict:
                break;
            default:
                throw new PyRaise(PyErrors.TypeError(
                    $"{where}: cannot send a '{value.TypeName}' to the page; "
                    + "the argument must be None, a bool, a number, a str, a list, a tuple or a dict"));
        }

        if (depth >= MaxDepth)
        {
            throw new PyRaise(PyErrors.ValueError(
                $"{where}: the value nests more than {MaxDepth} levels deep to be sent to the page"));
        }

        if (!path.Add(value))
        {
            throw new PyRaise(PyErrors.ValueError($"{where}: circular reference detected"));
        }

        try
        {
            return value switch
            {
                PyList list => Sequence(list.Items, where, path, depth),
                PyTuple tuple => Sequence(tuple.Items, where, path, depth),
                _ => Mapping((PyDict)value, where, path, depth),
            };
        }
        finally
        {
            path.Remove(value);
        }
    }

    private static object?[] Sequence(IReadOnlyList<PyObject> items, string where, HashSet<PyObject> path, int depth)
    {
        var result = new object?[items.Count];

        for (var i = 0; i < result.Length; i++)
        {
            result[i] = ToScript(items[i], where, path, depth + 1);
        }

        return result;
    }

    /// <summary>Turns what the page returned into a Python value.</summary>
    /// <param name="element">The value, or null for <c>undefined</c>.</param>
    /// <param name="limit">
    /// How many bytes the value may amount to (<see cref="PlaywrightOptions.MaxTransferBytes"/>):
    /// its strings and keys as UTF-8, and a few bytes for every other value.
    /// </param>
    public static PyObject FromScript(JsonElement? element, long limit = long.MaxValue)
    {
        if (element is not { } value)
        {
            return PyNone.Instance;
        }

        var budget = limit;
        return FromJson(value, ref budget, limit, 0);
    }

    /// <summary>Turns a JSON value into the Python one that matches it.</summary>
    public static PyObject FromJson(JsonElement element, long limit = long.MaxValue)
    {
        var budget = limit;
        return FromJson(element, ref budget, limit, 0);
    }

    // Every value costs at least this much against the budget, so a million empty arrays are
    // not free.
    private const int NODE_COST = 8;

    private static void Charge(ref long budget, long limit, long bytes)
    {
        budget -= bytes;

        if (budget < 0)
        {
            throw OverLimit(limit);
        }
    }

    /// <summary>What a value the page returned is refused with when it is over the cap.</summary>
    public static PyRaise OverLimit(long limit) => Errors.Fail(
        $"the value the page returned is over PlaywrightOptions.MaxTransferBytes ({limit} bytes).");

    /// <summary>What JSON text over the cap is refused with.</summary>
    public static PyRaise TextOverLimit(string where, long limit) => Errors.Fail(
        $"{where}: the text is over PlaywrightOptions.MaxTransferBytes ({limit} bytes).");

    private static PyObject FromJson(JsonElement element, ref long budget, long limit, int depth)
    {
        VirtualMachine.Tick();
        Charge(ref budget, limit, NODE_COST);

        switch (element.ValueKind)
        {
            case JsonValueKind.Null or JsonValueKind.Undefined:
                return PyNone.Instance;

            case JsonValueKind.True:
                return PyBool.True;

            case JsonValueKind.False:
                return PyBool.False;

            case JsonValueKind.String:
            {
                var text = element.GetString() ?? string.Empty;
                Charge(ref budget, limit, Encoding.UTF8.GetByteCount(text));
                return new PyStr(text);
            }

            case JsonValueKind.Number:
                // JavaScript has one number type, so `2` comes back as `2` and not `2.0`:
                // a whole number becomes an int, which is what a script comparing it to a
                // count expects.
                return element.TryGetInt64(out var integer)
                    ? PyInt.From(integer)
                    : new PyFloat(element.GetDouble());
        }

        if (depth >= MaxReturnDepth)
        {
            throw Errors.Fail($"the value the page returned nests more than {MaxReturnDepth} levels deep");
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            var items = new List<PyObject>(Math.Min(element.GetArrayLength(), 1024));

            foreach (var item in element.EnumerateArray())
            {
                items.Add(FromJson(item, ref budget, limit, depth + 1));
            }

            return new PyList(items);
        }

        var dictionary = new PyDict();

        foreach (var property in element.EnumerateObject())
        {
            Charge(ref budget, limit, Encoding.UTF8.GetByteCount(property.Name));
            dictionary.Set(new PyStr(property.Name), FromJson(property.Value, ref budget, limit, depth + 1));
        }

        return dictionary;
    }

    /// <summary>Turns a mapping the driver produced — headers, cookies — into a <c>dict</c>.</summary>
    public static PyDict FromMapping(IEnumerable<KeyValuePair<string, string>> entries)
    {
        var dictionary = new PyDict();

        foreach (var (key, value) in entries)
        {
            dictionary.Set(new PyStr(key), new PyStr(value));
        }

        return dictionary;
    }

    /// <summary>Turns a sequence of strings into a <c>list</c>.</summary>
    public static PyList FromStrings(IEnumerable<string?> values) =>
        new([.. values.Select(static value => value is null ? (PyObject)PyNone.Instance : new PyStr(value))]);

    /// <summary>
    /// A <c>str</c>, or <c>None</c> when the driver had nothing to report. For the driver's own words;
    /// what a page wrote is held to the transfer cap (<c>PlaywrightObject.Held</c>).
    /// </summary>
    public static PyObject FromOptional(string? value) => value is null ? PyNone.Instance : new PyStr(value);

    /// <summary>Parses JSON the driver returned as text — a response body, a storage state.</summary>
    /// <param name="text">The JSON.</param>
    /// <param name="where">What a decoding error names.</param>
    /// <param name="limit">How many bytes the text, and the value it decodes to, may amount to.</param>
    public static PyObject FromJsonText(string text, string where, long limit = long.MaxValue)
    {
        if (limit != long.MaxValue && Encoding.UTF8.GetByteCount(text) > limit)
        {
            throw TextOverLimit(where, limit);
        }

        try
        {
            // JsonDocument's own depth cap (64) holds for text; the walk is capped as well.
            using var document = JsonDocument.Parse(text);
            return FromJson(document.RootElement, limit);
        }
        catch (JsonException error)
        {
            throw new PyRaise(new PyException(
                PyExceptionType.JsonDecodeError, $"{where}: {error.Message}"));
        }
    }

    private static object Number(BigInteger value)
    {
        // JavaScript numbers are doubles, so an integer past 2^53 cannot survive the trip
        // intact. Saying so beats sending a number the page would silently round.
        if (value < long.MinValue || value > long.MaxValue)
        {
            throw new PyRaise(PyErrors.ValueError(
                $"{value.ToString(CultureInfo.InvariantCulture)} is too large to send to the page"));
        }

        return (long)value;
    }

    private static Dictionary<string, object?> Mapping(PyDict dictionary, string where, HashSet<PyObject> path, int depth)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);

        foreach (var (key, value) in dictionary.Entries)
        {
            if (key is not PyStr text)
            {
                throw new PyRaise(PyErrors.TypeError(
                    $"{where}: a dict sent to the page must have str keys, not '{key.TypeName}'"));
            }

            result[text.Value] = ToScript(value, where, path, depth + 1);
        }

        return result;
    }
}
