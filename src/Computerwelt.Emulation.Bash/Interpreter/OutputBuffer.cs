namespace Computerwelt.Emulation.Bash.Interpreter;

/// <summary>
/// One stream's output as it accumulates: bytes, appended without being copied again each time.
/// </summary>
/// <remarks>
/// What it holds is counted against the execution's memory as it grows; the scope the owner
/// opened (<see cref="ExecutionBudget.EnterMemory"/>) gives it back.
/// </remarks>
internal struct OutputBuffer
{
    private readonly ExecutionBudget _budget;
    private readonly long _keep;
    private readonly bool _bounded;
    private StreamData _only;
    private byte[]? _bytes;
    private int _length;

    /// <summary>Creates a buffer.</summary>
    /// <param name="budget">The execution's budget.</param>
    /// <param name="bounded">
    /// True when the output goes nowhere but to the end of a run, which keeps
    /// <see cref="ExecutionLimits.MaxOutputBytes"/> of it: one byte more is kept here, enough to
    /// see there that some were dropped, and the rest never takes up memory.
    /// </param>
    public OutputBuffer(ExecutionBudget budget, bool bounded)
    {
        _budget = budget;
        _bounded = bounded && budget.Limits.MaxOutputBytes < Array.MaxLength;
        _keep = _bounded ? budget.Limits.MaxOutputBytes + 1 : Array.MaxLength;
    }

    /// <summary>How many bytes it holds.</summary>
    public readonly int Length => _bytes is null ? _only.Length : _length;

    /// <summary>Appends <paramref name="data"/>.</summary>
    public void Append(StreamData data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        var length = Length;

        // The common case is one command's output, passed on as it is.
        if (length == 0 && data.Length <= _keep)
        {
            _budget.HoldMemory(data.Length);
            _only = data;
            return;
        }

        if (!_bounded && data.Length > _keep - length)
        {
            // One stream has outgrown what an array can hold, whatever the limit is.
            throw new LimitExceededException("max_memory", _keep);
        }

        var span = data.Span[..(int)Math.Min(data.Length, Math.Max(0, _keep - length))];

        if (span.IsEmpty)
        {
            return;
        }

        var needed = (long)length + span.Length;

        if (_bytes is null || needed > _bytes.Length)
        {
            var capacity = (int)Math.Min(Math.Max(needed, Math.Max(256, 2L * (_bytes?.Length ?? 0))), Array.MaxLength);
            _budget.HoldMemory(capacity - (_bytes?.Length ?? _only.Length));

            var grown = new byte[capacity];
            (_bytes is null ? _only.Span : _bytes.AsSpan(0, _length)).CopyTo(grown);
            _bytes = grown;
            _length = length;
            _only = StreamData.Empty;
        }

        span.CopyTo(_bytes.AsSpan(_length));
        _length += span.Length;
    }

    /// <summary>Appends <paramref name="text"/> as UTF-8.</summary>
    public void Append(string text) => Append(StreamData.FromText(text));

    /// <summary>Everything appended.</summary>
    public readonly StreamData ToStream() =>
        _bytes is null ? _only : StreamData.CopyFrom(_bytes.AsSpan(0, _length));
}
