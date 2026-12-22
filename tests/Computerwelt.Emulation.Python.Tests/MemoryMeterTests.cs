using System.Reflection;
using System.Reflection.Emit;
using Computerwelt.Emulation.Python.Runtime;
using Xunit;

namespace Computerwelt.Emulation.Python.Tests;

/// <summary>
/// That the memory limit sees what a program holds, whatever kind of object holds it.
/// </summary>
/// <remarks>
/// The measurement used to be a switch over the types somebody had listed, and every other
/// type weighed 32 bytes: a numpy array of eight megabytes, a deque's subclass, an attribute
/// set on a function. The first two tests are what stops the next type from being missed.
/// </remarks>
public class MemoryMeterTests
{
    private static IEnumerable<Type> ObjectTypes() =>
        typeof(PyObject).Assembly.GetTypes().Where(static t => typeof(PyObject).IsAssignableFrom(t) && t != typeof(PyObject));

    private static MethodInfo? OwnMeasure(Type type) => type.GetMethod(
        nameof(PyObject.MeasureMemory), BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);

    /// <summary>
    /// A type measured by its fields has no field the measurement passes over without knowing
    /// that it may. When this fails for a new type: teach <see cref="MemoryMeter"/> the field's
    /// type, or override <c>MeasureMemory</c>.
    /// </summary>
    [Fact]
    public void Every_type_measured_by_its_fields_has_only_fields_that_can_be_measured()
    {
        var missed = ObjectTypes()
            .Where(static type => type.GetMethod(nameof(PyObject.MeasureMemory))!.DeclaringType == typeof(PyObject))
            .SelectMany(static type => MemoryMeter.Unaccounted(type).Select(field => $"{type.FullName}.{field.Name}: {field.FieldType}"))
            .ToList();

        Assert.True(missed.Count == 0, string.Join("\n", missed));
    }

    /// <summary>
    /// A type that measures itself reads each field it declares that can hold memory, and one
    /// that inherits another's measurement has none the inherited one could not know of.
    /// </summary>
    [Fact]
    public void Every_type_that_measures_itself_accounts_for_each_of_its_fields()
    {
        // Counted, or free, in a way its own code does not show.
        var known = new HashSet<string>(StringComparer.Ordinal)
        {
            "PyBoundMethod.<Name>k__BackingField",         // the interpreter's own string
            "PyHostObject.<Target>k__BackingField",        // the host's
            "PySet._cachedHash",                            // one machine word
            "PyHostObject._members",                       // shared by every object of the type
        };

        var missed = new List<string>();

        foreach (var type in ObjectTypes())
        {
            var measure = type.GetMethod(nameof(PyObject.MeasureMemory))!;

            if (measure.DeclaringType == typeof(PyObject))
            {
                continue;
            }

            var read = OwnMeasure(type) is { } own ? FieldsRead(own) : [];

            // The bases that measure their derived types' fields too say so by asking for them.
            var inherited = type != measure.DeclaringType && measure.DeclaringType is { } from && (from == typeof(PyDict) || from == typeof(PyTuple));

            missed.AddRange(MemoryMeter.Holding(type)
                .Where(field => !inherited && !read.Contains(field) && !known.Contains($"{type.Name}.{field.Name}"))
                .Select(field => $"{type.FullName}.{field.Name}: {field.FieldType}"));
        }

        Assert.True(missed.Count == 0, string.Join("\n", missed));
    }

    /// <summary>The fields a method's code loads, directly or through a property of the same type.</summary>
    private static HashSet<FieldInfo> FieldsRead(MethodInfo method)
    {
        var fields = new HashSet<FieldInfo>();
        var code = method.GetMethodBody()!.GetILAsByteArray()!;

        for (var i = 0; i + 4 < code.Length; i++)
        {
            // Every offset is tried, not every instruction: a token found inside an operand
            // resolves to nothing, or to something this type does not declare.
            if (code[i] != OpCodes.Ldfld.Value && code[i] != OpCodes.Call.Value && code[i] != OpCodes.Callvirt.Value)
            {
                continue;
            }

            try
            {
                switch (method.Module.ResolveMember(BitConverter.ToInt32(code, i + 1)))
                {
                    case FieldInfo field:
                        fields.Add(field);
                        break;

                    case MethodInfo getter when getter.DeclaringType == method.DeclaringType && getter.Name.StartsWith("get_", StringComparison.Ordinal):
                        fields.UnionWith(FieldsRead(getter));
                        break;
                }
            }
            catch (Exception error) when (error is ArgumentException or BadImageFormatException)
            {
                // Not a token.
            }
        }

        return fields;
    }
}
