using System.Text.Json.Nodes;

namespace Computerwelt.Unkernel.Devices;

/// <summary>Reading the numbers of a device's snapshot entry, whether made here (typed values) or decoded (JSON numbers).</summary>
internal static class DeviceJson
{
    public static long Long(JsonNode? n)
    {
        if (n is not JsonValue v) return 0;
        if (v.TryGetValue(out long l)) return l;
        if (v.TryGetValue(out int i)) return i;
        if (v.TryGetValue(out uint u)) return u;
        if (v.TryGetValue(out double d) && double.IsFinite(d)) return (long)d;
        return 0;
    }

    public static int Int(JsonNode? n) => (int)Math.Clamp(Long(n), int.MinValue, int.MaxValue);

    public static double Double(JsonNode? n)
    {
        if (n is not JsonValue v) return 0;
        if (v.TryGetValue(out double d)) return d;
        return Long(n);
    }

    public static bool Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue(out bool b) && b;

    public static JsonArray Array(IEnumerable<int> values)
    {
        var a = new JsonArray();
        foreach (int v in values) a.Add(v);
        return a;
    }
}
