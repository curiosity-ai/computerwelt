using System.Runtime.CompilerServices;
using Computerwelt.Emulation.Bash.Interpreter;

namespace Computerwelt.Emulation.Bash;

/// <summary>
/// The memory half of the budget: what <see cref="ExecutionLimits.MaxMemory"/> bounds.
/// </summary>
/// <remarks>
/// <para>
/// Two kinds of memory are counted in two ways. What work in progress holds — output on its way
/// up, a builtin's buffers — is <b>held</b>: added as it grows, and given back when the
/// command that built it ends (<see cref="EnterMemory"/>), however it ends. What the script can
/// reach at any time — variables, arguments, an <c>awk</c> program's arrays — is <b>rooted</b>:
/// allocations are reported (<see cref="NoteAllocation"/>), and when they could add up to the
/// limit the roots are walked to find what is really still there. So a value overwritten a
/// million times counts once, and nothing has to be told when one is dropped.
/// </para>
/// </remarks>
public sealed partial class ExecutionBudget
{
    // What a string or an array element costs beside its characters.
    private const int StringOverhead = 32;

    // A string shorter than this is counted every time it is met rather than looked up among
    // those already counted: the lookup would cost more than the string.
    private const int SharedStringLength = 512;

    private readonly List<object> _roots = [];
    private long _held;
    private long _measured;
    private long _sinceMeasured;

    /// <summary>The size a string is counted at.</summary>
    internal static long SizeOf(string text) => StringOverhead + (2L * text.Length);

    /// <summary>
    /// Counts memory the current command holds until it ends. Throws when that is more than the
    /// limit allows, so call it before allocating when the size is known.
    /// </summary>
    public void HoldMemory(long bytes)
    {
        _held += bytes;
        CheckMemory(0, bytes);
    }

    /// <summary>Gives back memory counted by <see cref="HoldMemory"/> before the command ends.</summary>
    public void ReleaseMemory(long bytes) => _held -= bytes;

    /// <summary>Throws when an allocation of <paramref name="bytes"/> would exceed the limit.</summary>
    /// <remarks>For an operation whose result is sized before it is built, and not kept by the command.</remarks>
    public void CheckAllocation(long bytes) => CheckMemory(bytes, bytes);

    /// <summary>Reports memory that a root keeps, or may.</summary>
    internal void NoteAllocation(long bytes) => CheckMemory(0, bytes, noted: bytes);

    /// <summary>
    /// Adds something to walk when memory is measured: a <see cref="ShellState"/>, a list of
    /// strings, or an <see cref="IMemoryRoot"/>. It is dropped with the scope around it.
    /// </summary>
    internal void AddRoot(object root) => _roots.Add(root);

    /// <summary>Starts a scope at whose end all it held is given back and its roots are dropped.</summary>
    internal MemoryScope EnterMemory() => new(this, _held, _roots.Count);

    // `asked` is not yet allocated; `grown` is what has been added since the last look, asked for
    // or not; `noted` is the part of that which roots hold.
    private void CheckMemory(long asked, long grown, long noted = 0)
    {
        if (Limits.MaxMemory is not { } limit)
        {
            return;
        }

        _measured += noted;
        _sinceMeasured += grown;

        if (_held + _measured + asked <= limit)
        {
            return;
        }

        // The roots may hold less than was reported, so they are measured before anything is
        // refused — but not on every small allocation of a script that is close to its limit.
        if (_sinceMeasured < limit / 16)
        {
            return;
        }

        _measured = MeasureRoots();
        _sinceMeasured = 0;

        if (_held + _measured + asked > limit)
        {
            throw new LimitExceededException("max_memory", limit);
        }
    }

    private long MeasureRoots()
    {
        ThrowIfExpired();
        var measure = new MemoryMeasure();

        foreach (var root in _roots)
        {
            measure.AddRoot(root);
        }

        return measure.Bytes;
    }

    /// <summary>Gives back what was held within it when disposed.</summary>
    internal readonly struct MemoryScope(ExecutionBudget budget, long held, int roots) : IDisposable
    {
        /// <summary>Ends the scope.</summary>
        public void Dispose()
        {
            budget._held = held;

            if (budget._roots.Count > roots)
            {
                budget._roots.RemoveRange(roots, budget._roots.Count - roots);
            }
        }
    }

    /// <summary>One walk of the roots.</summary>
    internal sealed class MemoryMeasure
    {
        private readonly HashSet<object> _seen = new(ReferenceEqualityComparer.Instance);

        /// <summary>What has been counted so far.</summary>
        public long Bytes { get; private set; }

        /// <summary>Counts a string, once if it is large and met again.</summary>
        public void Add(string? text)
        {
            if (text is not null && (text.Length < SharedStringLength || _seen.Add(text)))
            {
                Bytes += SizeOf(text);
            }
        }

        /// <summary>Counts <paramref name="bytes"/> that belong to no string.</summary>
        public void Add(long bytes) => Bytes += bytes;

        /// <summary>True the first time <paramref name="item"/> is met.</summary>
        public bool Visit(object item) => _seen.Add(item);

        internal void AddRoot(object root)
        {
            if (!Visit(root))
            {
                return;
            }

            switch (root)
            {
                case IMemoryRoot measured:
                    measured.Measure(this);
                    break;

                case IReadOnlyList<string> list:
                    AddList(list);
                    break;
            }
        }

        internal void AddList(IReadOnlyList<string> list)
        {
            for (var i = 0; i < list.Count; i++)
            {
                Bytes += Unsafe.SizeOf<nint>();
                Add(list[i]);
            }
        }
    }
}

/// <summary>Something whose reachable memory the budget can measure.</summary>
internal interface IMemoryRoot
{
    /// <summary>Counts everything reachable from here.</summary>
    void Measure(ExecutionBudget.MemoryMeasure measure);
}
