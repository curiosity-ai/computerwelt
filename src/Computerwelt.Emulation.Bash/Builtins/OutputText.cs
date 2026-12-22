using System.Text;

namespace Computerwelt.Emulation.Bash.Builtins;

/// <summary>
/// The text a builtin builds up: a <see cref="StringBuilder"/> whose size and work count against
/// the execution.
/// </summary>
/// <remarks>
/// A builtin's output is where its loops leave their mark, whatever they loop over, so this is
/// where they are bounded: every append reports a step to the clock, and growth is counted as
/// memory before it happens. What it holds is given back when the builtin ends.
/// </remarks>
internal sealed class OutputText(ExecutionBudget budget)
{
    private readonly StringBuilder _text = new();

    // Counted ahead in steps, so that a loop appending a character at a time is not counting one
    // at a time.
    private long _counted;

    /// <summary>The number of characters.</summary>
    public int Length
    {
        get => _text.Length;
        set => _text.Length = value;
    }

    /// <summary>The character at <paramref name="index"/>.</summary>
    public char this[int index] => _text[index];

    public OutputText Append(string? text)
    {
        Grow(text?.Length ?? 0);
        _text.Append(text);
        return this;
    }

    public OutputText Append(char c)
    {
        Grow(1);
        _text.Append(c);
        return this;
    }

    public OutputText Append(char c, int count)
    {
        Grow(count);
        _text.Append(c, count);
        return this;
    }

    public OutputText Append(string text, int start, int count)
    {
        Grow(count);
        _text.Append(text, start, count);
        return this;
    }

    public OutputText Append(ReadOnlySpan<char> text)
    {
        Grow(text.Length);
        _text.Append(text);
        return this;
    }

    public OutputText Append(OutputText text)
    {
        Grow(text.Length);
        _text.Append(text._text);
        return this;
    }

    public OutputText Append(StringBuilder text)
    {
        Grow(text.Length);
        _text.Append(text);
        return this;
    }

    public OutputText Append(int value)
    {
        Grow(11);
        _text.Append(value);
        return this;
    }

    public OutputText Append(long value)
    {
        Grow(20);
        _text.Append(value);
        return this;
    }

    public OutputText Clear()
    {
        _text.Clear();
        return this;
    }

    public override string ToString()
    {
        budget.CheckAllocation(2L * _text.Length);
        return _text.ToString();
    }

    private void Grow(int count)
    {
        budget.Poll(1 + (count >> 4));

        var needed = 2L * ((long)_text.Length + count);

        if (needed > _counted)
        {
            var step = Math.Max(needed - _counted, 1024);
            budget.HoldMemory(step);
            _counted += step;
        }
    }
}
