using System.Numerics;
using Computerwelt.Emulation.Python.Modules;

namespace Computerwelt.Emulation.Python.Runtime;

/// <summary>
/// A resource limit — time or memory — ended the run.
/// </summary>
/// <remarks>
/// <para>
/// Deliberately not a <see cref="PyRaise"/>: the machine's handlers catch only that, so no
/// <c>except</c> or <c>finally</c> in the program sees this one. Upstream makes the same
/// choice for the same reason — a program that could catch a <c>MemoryError</c> could keep
/// the memory it was refused, and one that could catch its timeout could run forever.
/// </para>
/// <para>
/// Whoever started the run turns it into the run's result, carrying <see cref="Exception"/>
/// as the uncaught error, so it never reaches the host as a host exception.
/// </para>
/// </remarks>
public sealed class ResourceLimitExceededException(PyException exception) : Exception(exception.Message)
{
    /// <summary>The Python error the run ends with: <c>MemoryError</c> or <c>TimeoutError</c>.</summary>
    public PyException Exception { get; } = exception;
}

/// <summary>
/// Measures, approximately, the memory a program holds: everything reachable from its
/// namespace, its modules and its running frames, at the size each object takes here.
/// </summary>
/// <remarks>
/// <para>
/// .NET cannot say how much of the heap belongs to one tenant, so this walks the program's
/// own objects instead. Containers are visited once each; so are large leaves (strings,
/// bytes, big integers), which is what keeps <c>[s] * 1000</c> from counting <c>s</c> a
/// thousand times. Small leaves are counted per reference — an overestimate only when one
/// small object is referenced very many times, which costs a few bytes each.
/// </para>
/// <para>
/// The walk is iterative, so a list nested a million deep costs no host stack, and it stops
/// as soon as the total passes the limit it is checking against.
/// </para>
/// </remarks>
internal static class MemoryEstimator
{
    /// <summary>Leaves at least this large are visited once, however often they are referenced.</summary>
    private const long SharedLeafThreshold = 256;

    /// <summary>Returns the estimate, or a figure past <paramref name="stopAt"/> as soon as it is certain to be.</summary>
    public static long Estimate(VirtualMachine machine, long stopAt)
    {
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<PyObject>();
        long total = 0;

        void Push(PyObject? value)
        {
            if (value is null)
            {
                return;
            }

            switch (value)
            {
                // Shared singletons cost nothing per reference.
                case PyNone or PyEllipsis or PyBool:
                    return;

                case PyInt small when small.GetType() == typeof(PyInt) && small.Value >= -5 && small.Value <= 256:
                    return;
            }

            var leaf = LeafSize(value);

            if (leaf >= 0)
            {
                if (leaf < SharedLeafThreshold)
                {
                    total += leaf;
                    return;
                }

                if (visited.Add(value))
                {
                    total += leaf;
                }

                return;
            }

            if (visited.Add(value))
            {
                pending.Push(value);
            }
        }

        foreach (var entry in machine.Globals.Entries)
        {
            Push(entry.Key);
            Push(entry.Value);
        }

        foreach (var module in machine.Modules.Values)
        {
            Push(module);
        }

        foreach (var frame in machine.CallStack)
        {
            PushFrame(frame);
        }

        while (pending.Count > 0 && total <= stopAt)
        {
            var value = pending.Pop();
            total += 32;

            switch (value)
            {
                case PyList list:
                    total += 56 + (8L * list.Items.Capacity);
                    foreach (var item in list.Items)
                    {
                        Push(item);
                    }

                    break;

                case PyTuple tuple:
                    total += 32 + (8L * tuple.Items.Count);
                    foreach (var item in tuple.Items)
                    {
                        Push(item);
                    }

                    break;

                case PyDict dict:
                    total += 96 + (40L * dict.Entries.Count);
                    foreach (var entry in dict.Entries)
                    {
                        Push(entry.Key);
                        Push(entry.Value);
                    }

                    break;

                case PySet set:
                    total += 96 + (40L * set.Count);
                    foreach (var item in set.Items)
                    {
                        Push(item);
                    }

                    break;

                case PyDeque deque:
                    total += 56 + (8L * deque.Items.Capacity);
                    foreach (var item in deque.Items)
                    {
                        Push(item);
                    }

                    break;

                case PyByteArray array:
                    total += 56 + array.Value.Capacity;
                    break;

                case PyInstance instance:
                    Push(instance.Fields);
                    Push(instance.BuiltinValue);
                    break;

                case PyDataclass dataclass:
                    foreach (var field in dataclass.FieldValues)
                    {
                        Push(field);
                    }

                    break;

                case PyClass type:
                    Push(type.Members);
                    break;

                case PyFunction function:
                    Push(function.Defaults);
                    foreach (var cell in function.Closure.Values)
                    {
                        Push(cell.Value);
                    }

                    break;

                case PyBoundMethod bound:
                    Push(bound.Receiver);
                    break;

                case PyMethod method:
                    Push(method.Self);
                    Push(method.Function);
                    break;

                case PyGenerator generator:
                    PushFrame(generator.Frame);
                    break;

                case PyModuleObject module:
                    foreach (var member in module.MemberValues)
                    {
                        Push(member);
                    }

                    break;

                case PyException exception:
                    foreach (var argument in exception.Arguments)
                    {
                        Push(argument);
                    }

                    break;
            }
        }

        return total;

        void PushFrame(VirtualMachine.Frame frame)
        {
            total += 64 + (8L * frame.Locals.Length) + (8L * frame.Stack.Count);

            foreach (var local in frame.Locals)
            {
                Push(local);
            }

            foreach (var item in frame.Stack)
            {
                Push(item);
            }
        }
    }

    /// <summary>The size of a value with no references to follow, or -1 for one that has them.</summary>
    private static long LeafSize(PyObject value) => value switch
    {
        PyStr text => 48 + (2L * text.Value.Length),
        PyBytes bytes => 48 + bytes.Value.Length,
        PyInt integer => 40 + (integer.Value.GetByteCount() is var n && n > 8 ? 24 + n : 0),
        PyFloat => 24,
        PyComplex => 32,
        PyRange => 64,
        PyMemoryStream stream => 64 + (2L * stream.BufferedLength),
        _ => -1,
    };
}
