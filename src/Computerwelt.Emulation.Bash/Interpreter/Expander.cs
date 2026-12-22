using System.Buffers;
using System.Globalization;
using System.Text;
using Computerwelt.Emulation.Bash.Parsing;

namespace Computerwelt.Emulation.Bash.Interpreter;

/// <summary>
/// Performs word expansion in POSIX order: brace, tilde, parameter, command substitution,
/// arithmetic, word splitting, pathname expansion, then quote removal.
/// </summary>
/// <remarks>
/// <para>
/// The order is not arbitrary and cannot be rearranged. Word splitting happens <i>after</i>
/// parameter expansion, which is why <c>x="a b"; f $x</c> passes two arguments while
/// <c>f "$x"</c> passes one; and pathname expansion happens after splitting, which is why
/// a variable holding <c>*</c> globs but a quoted one does not.
/// </para>
/// <para>
/// Expansion produces a <i>list</i> of fields, not a string. A single word can vanish
/// (<c>$empty</c> unquoted) or become many (<c>"${arr[@]}"</c>), and only a list-valued
/// result can express that.
/// </para>
/// </remarks>
public sealed class Expander
{
    private readonly ShellState _state;
    private readonly IFileSystem _fileSystem;
    private readonly ExecutionBudget _budget;
    private readonly Func<WordPart, CancellationToken, ValueTask<ExecResult>> _runCommandSubstitution;

    /// <summary>Creates an expander bound to one execution.</summary>
    public Expander(
        ShellState state,
        IFileSystem fileSystem,
        ExecutionBudget budget,
        Func<WordPart, CancellationToken, ValueTask<ExecResult>> runCommandSubstitution)
    {
        _state = state;
        _fileSystem = fileSystem;
        _budget = budget;
        _runCommandSubstitution = runCommandSubstitution;
    }

    // Every character that can make a literal mean something other than itself: a brace to
    // expand, a glob metacharacter, a quote, an escape, a tilde, or the start of any
    // substitution. A literal word containing none of them expands to itself, which is the
    // case for a command name and for most arguments, so it is worth recognising before
    // the field machinery starts allocating.
    private static readonly SearchValues<char> ExpansionTriggers =
        SearchValues.Create("{}\\*?[]()~$`'\"");

    /// <summary>
    /// True when <paramref name="word"/> is one unquoted literal that expansion would
    /// hand back unchanged, in which case <paramref name="text"/> is that value.
    /// </summary>
    private static bool IsInertLiteral(Word word, out string text)
    {
        if (word.Parts.Count == 1
            && word.Parts[0] is WordPart.Literal { Quoted: false, Text.Length: > 0 } literal
            && !literal.Text.AsSpan().ContainsAny(ExpansionTriggers))
        {
            text = literal.Text;
            return true;
        }

        text = string.Empty;
        return false;
    }

    /// <summary>Expands one word into zero or more fields.</summary>
    public async ValueTask<List<string>> ExpandAsync(Word word, CancellationToken cancellationToken = default)
    {
        if (IsInertLiteral(word, out var inert))
        {
            _budget.ThrowIfExpired();
            return [inert];
        }

        var fields = await ExpandToFieldsAsync(word, splitting: true, cancellationToken);
        return NoteAllocation(await GlobFieldsAsync(fields, cancellationToken));
    }

    /// <summary>
    /// Expands a word to exactly one field, as assignments, redirection targets, <c>case</c>
    /// subjects and <c>[[ ]]</c> operands require. No splitting or globbing occurs.
    /// </summary>
    public async ValueTask<string> ExpandToStringAsync(Word word, CancellationToken cancellationToken = default)
    {
        var fields = await ExpandToFieldsAsync(word, splitting: false, cancellationToken);
        // A list expansion in a single-field context joins with a space: `x=${arr[@]}` is
        // `1 2 3`, not `123`. Only `"$*"` uses IFS, and it has already joined itself.
        var value = fields.Count switch
        {
            0 => string.Empty,
            1 => Unescape(fields[0]),
            _ => Unescape(string.Join(' ', fields)),
        };

        _budget.NoteAllocation(ExecutionBudget.SizeOf(value));
        return value;
    }

    // What an expansion returns goes into a variable or a command's arguments, which are where
    // it is measured.
    private List<string> NoteAllocation(List<string> values)
    {
        long bytes = 0;

        foreach (var value in values)
        {
            bytes += ExecutionBudget.SizeOf(value);
        }

        _budget.NoteAllocation(bytes);
        return values;
    }

    /// <summary>
    /// Expands a word but leaves glob metacharacters intact, for contexts such as
    /// <c>case</c> patterns and <c>${v#pat}</c> where the result is a pattern, not a path.
    /// </summary>
    public async ValueTask<string> ExpandToPatternAsync(Word word, CancellationToken cancellationToken = default)
    {
        using var memory = _budget.EnterMemory();
        var builder = new StringBuilder();

        foreach (var part in word.Parts)
        {
            var values = await ExpandPartAsync(part, splitting: false, cancellationToken);

            foreach (var value in values)
            {
                _budget.HoldMemory(2L * value.Length);
            }

            // A quoted part contributes literal text, so its metacharacters must be
            // escaped or `case $x in "*") ` would match everything.
            if (part.Quoted)
            {
                foreach (var value in values)
                {
                    builder.Append(EscapePattern(value));
                }
            }
            else
            {
                builder.Append(string.Concat(values));
            }
        }

        return builder.ToString();
    }

    /// <summary>Expands every word in a list, concatenating the resulting fields.</summary>
    public async ValueTask<List<string>> ExpandAllAsync(IReadOnlyList<Word> words, CancellationToken cancellationToken = default)
    {
        var result = new List<string>(words.Count);
        using var memory = _budget.EnterMemory();
        _budget.AddRoot(result);

        foreach (var word in words)
        {
            // The inert case is appended directly rather than through a one-element list
            // per word: a command line is mostly inert words, and this is the hottest
            // loop in the interpreter.
            if (IsInertLiteral(word, out var inert))
            {
                _budget.ThrowIfExpired();
                result.Add(inert);
                continue;
            }

            result.AddRange(await ExpandAsync(word, cancellationToken));
        }

        return result;
    }

    private async ValueTask<List<string>> ExpandToFieldsAsync(Word word, bool splitting, CancellationToken cancellationToken)
    {
        _budget.ThrowIfExpired();
        HostStack.Ensure(_budget.Limits.MaxNestingDepth);

        // Brace expansion runs on the whole word's source text before anything else, so it
        // is applied to the reconstructed literal form and each result re-expanded.
        var braceExpanded = ExpandBraces(word);
        if (braceExpanded is not null)
        {
            var expanded = new List<string>();
            using var braces = _budget.EnterMemory();
            _budget.AddRoot(expanded);

            foreach (var text in braceExpanded)
            {
                // An empty alternative is still a word: `echo {,a}` prints two.
                if (text.Length == 0)
                {
                    expanded.Add(string.Empty);
                    continue;
                }

                expanded.AddRange(NoteAllocation(await ExpandToFieldsAsync(WordParser.Parse(text), splitting, cancellationToken)));
            }

            return expanded;
        }

        using var memory = _budget.EnterMemory();

        // Fields accumulate as a list of (text, camePartlyFromQuotes) so that splitting can
        // tell `$x` from `"$x"` at the level of individual characters.
        var fields = new List<FieldBuilder> { new(_budget) };

        foreach (var part in word.Parts)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (part is WordPart.Parameter splat && IsSplat(splat))
            {
                await AppendSplatAsync(fields, splat, splitting, cancellationToken);
                continue;
            }

            var values = await ExpandPartAsync(part, splitting, cancellationToken);
            if (values.Count == 0)
            {
                continue;
            }

            var shouldSplit = splitting && !part.Quoted && PartIsSplittable(part);

            for (var i = 0; i < values.Count; i++)
            {
                if (i > 0)
                {
                    fields.Add(new FieldBuilder(_budget));
                }

                if (shouldSplit)
                {
                    AppendSplit(fields, values[i]);
                }
                else
                {
                    fields[^1].Append(values[i], quoted: part.Quoted);
                }
            }
        }

        var result = new List<string>(fields.Count);
        foreach (var field in fields)
        {
            // An unquoted expansion that produced nothing contributes no field at all;
            // a quoted one contributes an empty field.
            if (field.IsEmpty && !field.HasQuotedContent)
            {
                continue;
            }

            result.Add(field.ToString());
        }

        return result;
    }

    /// <summary>
    /// Only expansions are subject to word splitting; literal text in the script is not.
    /// <c>echo a b</c> is two words because the parser said so, not because of splitting.
    /// </summary>
    private static bool PartIsSplittable(WordPart part) =>
        part is WordPart.Parameter or WordPart.CommandSubstitution or WordPart.Arithmetic;

    private List<string>? ExpandBraces(Word word)
    {
        // Braces only expand when they appear unquoted in the word's literal text.
        var text = new StringBuilder();
        var sawBrace = false;

        foreach (var part in word.Parts)
        {
            if (part is not WordPart.Literal literal)
            {
                return null;
            }

            if (part.Quoted)
            {
                text.Append(EscapeBraces(literal.Text));
                continue;
            }

            if (literal.Text.Contains('{', StringComparison.Ordinal))
            {
                sawBrace = true;
            }

            text.Append(literal.Text);
        }

        if (!sawBrace)
        {
            return null;
        }

        var expansions = BraceExpander.Expand(text.ToString(), _budget.Limits);
        return expansions.Count > 1 ? expansions : null;
    }

    private static string EscapeBraces(string text) =>
        text.Replace("{", "\\{", StringComparison.Ordinal)
            .Replace("}", "\\}", StringComparison.Ordinal)
            .Replace(",", "\\,", StringComparison.Ordinal);

    /// <summary>
    /// Expands and then evaluates an arithmetic expression.
    /// </summary>
    /// <remarks>
    /// The text inside <c>$(( ))</c> is expanded before it is parsed as arithmetic, so
    /// <c>$(( $1 * $(f) ))</c> means what it looks like it means. Doing it the other way
    /// round leaves the evaluator staring at a <c>$</c> it cannot read.
    /// </remarks>
    public async ValueTask<long> EvaluateArithmeticAsync(string expression, CancellationToken cancellationToken = default)
    {
        var expanded = expression.Contains('$', StringComparison.Ordinal)
            ? await ExpandToStringAsync(WordParser.Parse(expression), cancellationToken)
            : expression;

        return ArithmeticEvaluator.Evaluate(_state, expanded);
    }

    private async ValueTask<List<string>> ExpandPartAsync(WordPart part, bool splitting, CancellationToken cancellationToken)
    {
        HostStack.Ensure(_budget.Limits.MaxNestingDepth);

        switch (part)
        {
            case WordPart.Literal literal:
                return [literal.Text];

            case WordPart.Tilde tilde:
                return [ExpandTilde(tilde.User)];

            case WordPart.Arithmetic arithmetic:
            {
                var value = await EvaluateArithmeticAsync(arithmetic.Expression, cancellationToken);
                return [value.ToString(CultureInfo.InvariantCulture)];
            }

            case WordPart.CommandSubstitution substitution:
            {
                var result = await _runCommandSubstitution(substitution, cancellationToken);
                // Command substitution strips every trailing newline.
                return [result.Stdout.ToString().TrimEnd('\n')];
            }

            case WordPart.ProcessSubstitution substitution:
                return [await ExpandProcessSubstitutionAsync(substitution, cancellationToken)];

            case WordPart.Parameter parameter:
                return await ExpandParameterAsync(parameter, splitting, cancellationToken);

            default:
                return [];
        }
    }

    /// <summary>
    /// Expands <c>&lt;(...)</c> by running the command and handing back a path to its
    /// output.
    /// </summary>
    /// <remarks>
    /// bash names a pipe under <c>/dev/fd</c>; there are no descriptors here, so the output
    /// is materialised into a file instead. The difference is only visible to a command that
    /// inspects the path, and everything that simply reads it — <c>cat</c>, <c>diff</c>,
    /// <c>paste</c>, a redirection — behaves identically.
    /// </remarks>
    private async ValueTask<string> ExpandProcessSubstitutionAsync(
        WordPart.ProcessSubstitution substitution,
        CancellationToken cancellationToken)
    {
        var path = VPath.Parse($"/tmp/.bashkit-procsub-{Interlocked.Increment(ref _state.ProcessSubstitutions)}");
        await _fileSystem.CreateDirectoryAsync(VPath.Parse("/tmp"), recursive: true, cancellationToken);

        if (substitution.Output)
        {
            // `>(cmd)` runs after the writer, once the file it wrote is complete. With no
            // concurrency the two cannot overlap, so the command is deferred rather than
            // being fed as the writer produces output.
            await _fileSystem.WriteFileAsync(path, ReadOnlyMemory<byte>.Empty, cancellationToken);
            _pendingWriters.Add((path, substitution.Script));
            return path.Value;
        }

        var result = await _runCommandSubstitution(substitution, cancellationToken);
        await _fileSystem.WriteFileAsync(path, result.Stdout.Memory, cancellationToken);
        return path.Value;
    }

    private readonly List<(VPath Path, string Script)> _pendingWriters = [];

    /// <summary>
    /// Takes the <c>&gt;(...)</c> commands waiting for the file they read to be written.
    /// </summary>
    public List<(VPath Path, string Script)> TakePendingWriters()
    {
        if (_pendingWriters.Count == 0)
        {
            return [];
        }

        var pending = new List<(VPath, string)>(_pendingWriters);
        _pendingWriters.Clear();
        return pending;
    }

    private string ExpandTilde(string user)
    {
        if (user.Length == 0)
        {
            return _state.Get("HOME") ?? "/root";
        }

        if (user == "+")
        {
            return _state.WorkingDirectory.Value;
        }

        if (user == "-")
        {
            return _state.Get("OLDPWD") ?? _state.WorkingDirectory.Value;
        }

        // There is no user database in the sandbox, so a named tilde stays literal.
        return "~" + user;
    }

    private async ValueTask AppendSplatAsync(List<FieldBuilder> fields, WordPart.Parameter parameter, bool splitting, CancellationToken cancellationToken)
    {
        var values = GetSplatValues(parameter);

        // A default or alternate on a list applies to the list as a whole: `${@-x}` yields
        // `x` when there are no positional parameters, not one `x` per parameter.
        if (parameter.Operation is ParameterOp.UseDefault or ParameterOp.UseDefaultUnsetOnly
            or ParameterOp.UseAlternate or ParameterOp.UseAlternateSetOnly)
        {
            var isSet = values.Count > 0;
            var isNull = string.Join(_state.FirstIfsCharacter(), values).Length == 0;

            var argument = parameter.Argument is null
                ? string.Empty
                : await ExpandToStringAsync(parameter.Argument, cancellationToken);

            string[] replacement = [argument];

            values = parameter.Operation switch
            {
                ParameterOp.UseDefaultUnsetOnly => isSet ? values : replacement,
                ParameterOp.UseDefault => isSet && !isNull ? values : replacement,
                ParameterOp.UseAlternateSetOnly => isSet ? replacement : [],
                _ => isSet && !isNull ? replacement : [],
            };
        }

        // `${arr[*]}` joins like `$*`; only the `@` form is one field per element. With an
        // empty IFS there is no separator to join on and no splitting to undo it, so the
        // unquoted form keeps the elements apart, as bash does.
        if ((parameter.Name == "*" || parameter.Index == "*")
            && !(splitting && !parameter.Quoted && _state.Ifs.Length == 0))
        {
            var joined = string.Join(_state.FirstIfsCharacter(), values);

            if (parameter.Quoted || !splitting)
            {
                fields[^1].Append(joined, quoted: true);
            }
            else
            {
                AppendSplit(fields, joined);
            }

            return;
        }

        // `"$@"` produces one field per positional parameter, however they are quoted.
        for (var i = 0; i < values.Count; i++)
        {
            if (i > 0)
            {
                fields.Add(new FieldBuilder(_budget));
            }

            if (parameter.Quoted || !splitting)
            {
                fields[^1].Append(values[i], quoted: true);
            }
            else
            {
                AppendSplit(fields, values[i]);
            }
        }
    }

    /// <summary>
    /// True for the forms that expand to a <i>list</i> rather than one value: <c>$@</c>,
    /// <c>$*</c>, <c>${arr[@]}</c> and <c>${arr[*]}</c>. A length or index query on the same
    /// syntax is a single value and must not take this path.
    /// </summary>
    private static bool IsSplat(WordPart.Parameter parameter) =>
        !parameter.LengthOf
        && !parameter.IndirectRef
        && (parameter.Name is "@" or "*" || parameter.Index is "@" or "*");

    private IReadOnlyList<string> GetSplatValues(WordPart.Parameter parameter)
    {
        var values = parameter.Index is "@" or "*"
            ? _state.Lookup(parameter.Name)?.Elements ?? []
            : _state.Positional;

        // `${arr[@]:offset:length}` slices the list, not each element.
        if (parameter.Operation == ParameterOp.Substring && parameter.Argument is { } spec)
        {
            values = Slice(values, spec.LiteralText);
        }

        return values;
    }

    /// <summary>Applies an <c>offset[:length]</c> slice to a list of elements.</summary>
    private IReadOnlyList<string> Slice(IReadOnlyList<string> values, string spec)
    {
        var (offsetText, lengthText) = SplitSubstringSpec(spec);
        var offset = Clamp(ArithmeticEvaluator.Evaluate(_state, offsetText));

        if (offset < 0)
        {
            offset = Math.Max(0, values.Count + offset);
        }

        if (offset >= values.Count)
        {
            return [];
        }

        if (lengthText is null)
        {
            return [.. values.Skip(offset)];
        }

        var length = Clamp(ArithmeticEvaluator.Evaluate(_state, lengthText));

        if (length < 0)
        {
            var end = values.Count + length;
            return end <= offset ? [] : [.. values.Skip(offset).Take(end - offset)];
        }

        return [.. values.Skip(offset).Take(length)];
    }

    private async ValueTask<List<string>> ExpandParameterAsync(WordPart.Parameter parameter, bool splitting, CancellationToken cancellationToken)
    {
        if (parameter.IndirectRef)
        {
            // `${!arr[@]}` lists an array's subscripts rather than dereferencing.
            if (parameter.Index is "@" or "*")
            {
                var keys = _state.Lookup(parameter.Name)?.Keys ?? [];
                return [.. keys];
            }

            // `${!prefix*}` and `${!prefix@}` list the names of matching variables.
            if (parameter.Name.EndsWith('*') || parameter.Name.EndsWith('@'))
            {
                var prefix = parameter.Name[..^1];
                var names = _state.AllVariables()
                    .Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
                    .Select(static pair => pair.Key)
                    .OrderBy(static name => name, StringComparer.Ordinal)
                    .ToList();

                return names;
            }

            // `${!ref}` on a nameref yields the name it points at rather than dereferencing
            // twice — the nameref has already done one hop.
            if (_state.LookupRaw(parameter.Name) is { } raw && raw.Attributes.HasFlag(VariableAttributes.NameRef))
            {
                return [raw.Value];
            }

            var target = _state.Get(parameter.Name);

            if (string.IsNullOrEmpty(target))
            {
                return [string.Empty];
            }

            // The dereferenced name is then subject to the operator, so `${!name:-x}` tests
            // the variable `name` points at rather than `name` itself.
            var referenced = _state.Lookup(target);
            var referencedValue = referenced?.Value ?? string.Empty;
            var referencedIsSet = referenced is { IsUnset: false };

            if (parameter.Operation is ParameterOp.AssignDefault or ParameterOp.AssignDefaultUnsetOnly)
            {
                var assignTo = parameter with { Name = target, IndirectRef = false };
                return [await ApplyOperatorAsync(assignTo, referencedValue, referencedIsSet, cancellationToken)];
            }

            return [await ApplyOperatorAsync(parameter, referencedValue, referencedIsSet, cancellationToken)];
        }

        // Array splats are handled by the caller, but `${arr[@]}` reaching here means it
        // was used in a single-field context.
        if (parameter.Index is "@" or "*")
        {
            var variable = _state.Lookup(parameter.Name);
            var elements = variable?.Elements ?? [];

            if (parameter.LengthOf)
            {
                return [elements.Count.ToString(CultureInfo.InvariantCulture)];
            }

            return parameter.Name is "@" or "*"
                ? [.. _state.Positional]
                : [.. elements];
        }

        var value = ResolveParameterValue(parameter, out var isSet);

        if (parameter.LengthOf)
        {
            if (parameter.Name is "@" or "*")
            {
                return [_state.Positional.Count.ToString(CultureInfo.InvariantCulture)];
            }

            var applied = await ApplyOperatorAsync(parameter, value, isSet, cancellationToken);
            return [applied.Length.ToString(CultureInfo.InvariantCulture)];
        }

        var result = await ApplyOperatorAsync(parameter, value, isSet, cancellationToken);

        if (!isSet && parameter.Operation == ParameterOp.None && _state.Options.NoUnset
            && !IsSpecialName(parameter.Name))
        {
            throw new ShellException(ShellErrorKind.Internal, $"{parameter.Name}: unbound variable");
        }

        return [result];
    }

    private static bool IsSpecialName(string name) =>
        name.Length == 1 && !char.IsAsciiLetter(name[0]) && name[0] != '_';

    private string ResolveParameterValue(WordPart.Parameter parameter, out bool isSet)
    {
        if (_state.GetSpecial(parameter.Name) is { } special)
        {
            isSet = true;
            return special;
        }

        var variable = _state.Lookup(parameter.Name);

        // A nameref may point at an array element, in which case reading the reference
        // reads that element: `typeset -n ref='a[2]'`.
        if (parameter.Index is null
            && _state.LookupRaw(parameter.Name) is { } reference
            && reference.Attributes.HasFlag(VariableAttributes.NameRef)
            && reference.Value.IndexOf('[', StringComparison.Ordinal) is var bracket and > 0
            && reference.Value.EndsWith(']')
            && variable is not null)
        {
            var element = variable.GetElement(ResolveSubscript(variable, reference.Value[(bracket + 1)..^1]));
            isSet = element is not null;
            return element ?? string.Empty;
        }

        if (parameter.Index is { } subscript)
        {
            if (variable is null)
            {
                isSet = false;
                return string.Empty;
            }

            var key = ResolveSubscript(variable, subscript);
            var element = variable.GetElement(key);
            isSet = element is not null;
            return element ?? string.Empty;
        }

        if (variable is null || variable.IsUnset)
        {
            isSet = false;
            return string.Empty;
        }

        isSet = true;
        return variable.Value;
    }

    /// <summary>
    /// Resolves an array subscript to the key it names.
    /// </summary>
    /// <remarks>
    /// The subscript is source text, and what it means depends on the array: an associative
    /// array's subscript is a <i>string</i> after expansion, while an indexed array's is an
    /// arithmetic expression. Expanding first is what makes <c>${a[$i]}</c> work for both,
    /// and treating an associative subscript as arithmetic would turn every key into 0.
    /// </remarks>
    private string ResolveSubscript(ShellVariable variable, string subscript)
    {
        var expanded = ExpandSubscriptText(subscript);

        return variable.IsAssociative
            ? expanded
            : ArithmeticEvaluator.Evaluate(_state, expanded).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Expands the parameter references inside an array subscript, synchronously.
    /// </summary>
    /// <remarks>
    /// Subscripts are resolved deep inside value lookup where there is nothing to await on,
    /// and they only ever contain simple expansions — so this handles <c>$name</c> and
    /// <c>${name}</c> and leaves everything else alone.
    /// </remarks>
    public string ExpandSubscriptText(string subscript)
    {
        if (!subscript.Contains('$', StringComparison.Ordinal))
        {
            return subscript;
        }

        var builder = new StringBuilder(subscript.Length);

        for (var i = 0; i < subscript.Length; i++)
        {
            if (subscript[i] != '$' || i + 1 >= subscript.Length)
            {
                builder.Append(subscript[i]);
                continue;
            }

            var start = i + 1;
            var braced = subscript[start] == '{';

            if (braced)
            {
                var close = subscript.IndexOf('}', start);

                if (close < 0)
                {
                    builder.Append(subscript[i]);
                    continue;
                }

                builder.Append(_state.Get(subscript[(start + 1)..close]) ?? string.Empty);
                i = close;
                continue;
            }

            var end = start;

            while (end < subscript.Length && (char.IsAsciiLetterOrDigit(subscript[end]) || subscript[end] == '_'))
            {
                end++;
            }

            if (end == start)
            {
                builder.Append(subscript[i]);
                continue;
            }

            builder.Append(_state.Get(subscript[start..end]) ?? string.Empty);
            i = end - 1;
        }

        return builder.ToString();
    }

    private async ValueTask<string> ApplyOperatorAsync(WordPart.Parameter parameter, string value, bool isSet, CancellationToken cancellationToken)
    {
        var op = parameter.Operation;
        if (op == ParameterOp.None)
        {
            return value;
        }

        var argument = parameter.Argument;
        var isNullOrUnset = !isSet || value.Length == 0;

        switch (op)
        {
            case ParameterOp.BadSubstitution:
                throw new ShellException(ShellErrorKind.Internal, $"${{{parameter.Name}}}: bad substitution");

            case ParameterOp.UseDefault:
                return isNullOrUnset && argument is not null
                    ? await ExpandToStringAsync(argument, cancellationToken)
                    : value;

            case ParameterOp.UseDefaultUnsetOnly:
                return !isSet && argument is not null
                    ? await ExpandToStringAsync(argument, cancellationToken)
                    : value;

            case ParameterOp.AssignDefault or ParameterOp.AssignDefaultUnsetOnly:
            {
                var shouldAssign = op == ParameterOp.AssignDefault ? isNullOrUnset : !isSet;
                if (!shouldAssign)
                {
                    return value;
                }

                var replacement = argument is null ? string.Empty : await ExpandToStringAsync(argument, cancellationToken);

                // `${m[k]:=v}` assigns the element, not the array.
                if (parameter.Index is { } subscript)
                {
                    var array = _state.GetOrCreateForAssignment(parameter.Name);
                    var key = ResolveSubscript(array, subscript);

                    if (array.IsAssociative)
                    {
                        array.SetAssociative(key, replacement);
                    }
                    else
                    {
                        array.SetIndexed(long.Parse(key, CultureInfo.InvariantCulture), replacement);
                    }
                }
                else
                {
                    _state.Set(parameter.Name, replacement);
                }

                return replacement;
            }

            case ParameterOp.ErrorIfUnset or ParameterOp.ErrorIfUnsetOnly:
            {
                var shouldError = op == ParameterOp.ErrorIfUnset ? isNullOrUnset : !isSet;
                if (!shouldError)
                {
                    return value;
                }

                var message = argument is null || argument.Parts.Count == 0
                    ? "parameter null or not set"
                    : await ExpandToStringAsync(argument, cancellationToken);

                throw new ShellException(ShellErrorKind.Internal, $"{parameter.Name}: {message}");
            }

            case ParameterOp.UseAlternate:
                return isNullOrUnset
                    ? string.Empty
                    : argument is null ? string.Empty : await ExpandToStringAsync(argument, cancellationToken);

            case ParameterOp.UseAlternateSetOnly:
                return !isSet
                    ? string.Empty
                    : argument is null ? string.Empty : await ExpandToStringAsync(argument, cancellationToken);

            case ParameterOp.RemoveSmallestPrefix or ParameterOp.RemoveLargestPrefix:
            {
                var pattern = argument is null ? string.Empty : await ExpandToPatternAsync(argument, cancellationToken);
                var length = PatternMatcher.MatchPrefix(value, pattern, op == ParameterOp.RemoveLargestPrefix, _budget, caseInsensitive: false, _state.Options.ExtGlob);
                return length > 0 ? value[length..] : value;
            }

            case ParameterOp.RemoveSmallestSuffix or ParameterOp.RemoveLargestSuffix:
            {
                var pattern = argument is null ? string.Empty : await ExpandToPatternAsync(argument, cancellationToken);
                var start = PatternMatcher.MatchSuffix(value, pattern, op == ParameterOp.RemoveLargestSuffix, _budget, caseInsensitive: false, _state.Options.ExtGlob);
                return start >= 0 && start < value.Length ? value[..start] : value;
            }

            case ParameterOp.ReplaceFirst or ParameterOp.ReplaceAll
                or ParameterOp.ReplacePrefix or ParameterOp.ReplaceSuffix:
            {
                var pattern = argument is null ? string.Empty : await ExpandToPatternAsync(argument, cancellationToken);
                var replacement = parameter.Replacement is null
                    ? string.Empty
                    : await ExpandToStringAsync(parameter.Replacement, cancellationToken);
                return Replace(value, pattern, replacement, op);
            }

            case ParameterOp.Substring:
            {
                var spec = argument is null ? string.Empty : await ExpandToStringAsync(argument, cancellationToken);
                return Substring(value, spec);
            }

            case ParameterOp.UpperFirst or ParameterOp.UpperAll
                or ParameterOp.LowerFirst or ParameterOp.LowerAll:
            {
                var pattern = argument is null || argument.Parts.Count == 0
                    ? "?"
                    : await ExpandToPatternAsync(argument, cancellationToken);
                return ChangeCase(value, pattern, op);
            }

            case ParameterOp.Transform:
            {
                var spec = argument is null ? string.Empty : await ExpandToStringAsync(argument, cancellationToken);

                // `${x@A}` prints the assignment that would recreate the variable, so it
                // needs the name as well as the value.
                return spec == "A"
                    ? $"{parameter.Name}='{value.Replace("'", "'\\''", StringComparison.Ordinal)}'"
                    : Transform(value, spec);
            }

            default:
                return value;
        }
    }

    private string Replace(string value, string pattern, string replacement, ParameterOp op)
    {
        switch (op)
        {
            case ParameterOp.ReplacePrefix:
            {
                var length = PatternMatcher.MatchPrefix(value, pattern, longest: true, _budget, caseInsensitive: false, _state.Options.ExtGlob);
                return length >= 0 ? replacement + value[length..] : value;
            }

            case ParameterOp.ReplaceSuffix:
            {
                var start = PatternMatcher.MatchSuffix(value, pattern, longest: true, _budget, caseInsensitive: false, _state.Options.ExtGlob);
                return start >= 0 ? value[..start] + replacement : value;
            }
        }

        var builder = new StringBuilder();
        var position = 0;
        var search = new PatternSearch(value, pattern, _budget, caseInsensitive: false, _state.Options.ExtGlob);
        using var memory = _budget.EnterMemory();

        while (position <= value.Length)
        {
            if (search.Find(position) is not { } found)
            {
                break;
            }

            _budget.ChargeWork(1 + found.Start - position + replacement.Length);
            _budget.HoldMemory(2L * (found.Start - position + replacement.Length));
            builder.Append(value, position, found.Start - position);
            builder.Append(replacement);

            // A zero-length match would loop forever, so always advance at least one char.
            var next = found.Start + Math.Max(found.Length, 1);
            if (found.Length == 0 && found.Start < value.Length)
            {
                builder.Append(value[found.Start]);
            }

            position = next;

            if (op == ParameterOp.ReplaceFirst)
            {
                break;
            }
        }

        if (position <= value.Length)
        {
            builder.Append(value, position, value.Length - position);
        }

        return builder.ToString();
    }

    private string Substring(string value, string spec)
    {
        var parts = SplitSubstringSpec(spec);
        var offset = Clamp(ArithmeticEvaluator.Evaluate(_state, parts.Offset));

        if (offset < 0)
        {
            offset = Math.Max(0, value.Length + offset);
        }

        if (offset >= value.Length)
        {
            return string.Empty;
        }

        if (parts.Length is null)
        {
            return value[offset..];
        }

        var length = Clamp(ArithmeticEvaluator.Evaluate(_state, parts.Length));

        // A negative length names an offset from the end rather than a count.
        if (length < 0)
        {
            var end = value.Length + length;
            return end <= offset ? string.Empty : value[offset..end];
        }

        return length >= value.Length - offset ? value[offset..] : value.Substring(offset, length);
    }

    /// <summary>
    /// An offset or length as an <c>int</c>. A larger one means the same as the largest: past the
    /// end. Truncating it to 32 bits would make it mean somewhere in the middle.
    /// </summary>
    private static int Clamp(long value) => (int)Math.Clamp(value, -int.MaxValue, int.MaxValue);

    private static (string Offset, string? Length) SplitSubstringSpec(string spec)
    {
        var depth = 0;
        for (var i = 0; i < spec.Length; i++)
        {
            switch (spec[i])
            {
                case '(' or '[':
                    depth++;
                    break;
                case ')' or ']':
                    depth--;
                    break;
                case ':' when depth == 0:
                    return (spec[..i], spec[(i + 1)..]);
            }
        }

        return (spec, null);
    }

    private string ChangeCase(string value, string pattern, ParameterOp op)
    {
        var toUpper = op is ParameterOp.UpperFirst or ParameterOp.UpperAll;
        var all = op is ParameterOp.UpperAll or ParameterOp.LowerAll;
        var builder = new StringBuilder(value.Length);
        var done = false;

        // A pattern is asked once about each character the value has, however often it has it.
        var answers = new Dictionary<char, bool>();

        bool Matches(char c)
        {
            if (!answers.TryGetValue(c, out var matches))
            {
                matches = PatternMatcher.IsMatch(c.ToString(), pattern, _budget, caseInsensitive: false, _state.Options.ExtGlob);
                answers[c] = matches;
            }

            return matches;
        }

        foreach (var c in value)
        {
            _budget.Poll();

            if (!done && Matches(c))
            {
                builder.Append(toUpper ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c));
                if (!all)
                {
                    done = true;
                }

                continue;
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    private static string Transform(string value, string spec) => spec switch
    {
        "Q" => Quote(value),
        "a" => string.Empty,
        "E" => WordParser.DecodeAnsiC(value),
        "U" => value.ToUpperInvariant(),
        "L" => value.ToLowerInvariant(),
        "u" => value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value[1..],
        "P" => value,
        _ => value,
    };

    /// <summary>Quotes a value so re-reading it by the shell yields the same string.</summary>
    internal static string Quote(string value)
    {
        if (value.Length == 0)
        {
            return "''";
        }

        if (value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '/' or '-' or ':' or '=' or '@' or '+' or ','))
        {
            return value;
        }

        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    /// <summary>
    /// Splits <paramref name="text"/> on <c>IFS</c> and appends the resulting fields.
    /// </summary>
    /// <remarks>
    /// POSIX distinguishes two kinds of <c>IFS</c> character. A run of <c>IFS</c>
    /// <i>whitespace</i> is one delimiter and is stripped from both ends of the input;
    /// a non-whitespace one always delimits, so a leading <c>_</c> with <c>IFS=_</c>
    /// yields an empty first field. Collapsing the two — the obvious implementation —
    /// gets `${#}` wrong for exactly the inputs scripts use this for.
    /// </remarks>
    private void AppendSplit(List<FieldBuilder> fields, string text)
    {
        var ifs = _state.Ifs;

        if (ifs.Length == 0 || text.Length == 0)
        {
            fields[^1].Append(text, quoted: false);
            return;
        }

        bool IsWhitespaceSeparator(char c) => char.IsWhiteSpace(c) && ifs.Contains(c, StringComparison.Ordinal);
        bool IsSeparator(char c) => ifs.Contains(c, StringComparison.Ordinal);

        var position = 0;

        // Leading IFS whitespace is discarded, but a leading non-whitespace separator is
        // a real delimiter and opens an empty field.
        while (position < text.Length && IsWhitespaceSeparator(text[position]))
        {
            position++;
        }

        if (position >= text.Length)
        {
            return;
        }

        var first = true;

        while (true)
        {
            var start = position;
            while (position < text.Length && !IsSeparator(text[position]))
            {
                position++;
            }

            _budget.Poll(position - start + 1);

            if (!first)
            {
                fields.Add(new FieldBuilder(_budget));
            }

            fields[^1].Append(text[start..position], quoted: false);
            fields[^1].MarkQuoted();
            first = false;

            if (position >= text.Length)
            {
                return;
            }

            // One delimiter is: optional IFS whitespace, at most one non-whitespace
            // separator, then optional IFS whitespace.
            while (position < text.Length && IsWhitespaceSeparator(text[position]))
            {
                position++;
            }

            if (position < text.Length && IsSeparator(text[position]) && !IsWhitespaceSeparator(text[position]))
            {
                position++;
            }

            while (position < text.Length && IsWhitespaceSeparator(text[position]))
            {
                position++;
            }

            // A trailing delimiter does not open another field.
            if (position >= text.Length)
            {
                return;
            }
        }
    }

    /// <summary>Expands each field as a pathname pattern where it contains metacharacters.</summary>
    private async ValueTask<List<string>> GlobFieldsAsync(List<string> fields, CancellationToken cancellationToken)
    {
        if (_state.Options.NoGlob)
        {
            return [.. fields.Select(Unescape)];
        }

        var result = new List<string>(fields.Count);

        foreach (var field in fields)
        {
            if (!PatternMatcher.HasMetacharacters(field, _state.Options.ExtGlob))
            {
                result.Add(Unescape(field));
                continue;
            }

            var matches = await Glob.ExpandAsync(_fileSystem, _state, field, _budget, cancellationToken);

            if (matches.Count == 0)
            {
                if (_state.Options.FailGlob)
                {
                    throw new GlobFailureException($"no match: {field}");
                }

                if (!_state.Options.NullGlob)
                {
                    result.Add(Unescape(field));
                }

                continue;
            }

            result.AddRange(matches);
        }

        return result;
    }

    private static string EscapePattern(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is '*' or '?' or '[' or ']' or '\\')
            {
                builder.Append('\\');
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    /// <summary>
    /// One field under construction. It tracks whether any quoted content contributed,
    /// which decides whether an empty result survives as an empty field or disappears.
    /// </summary>
    /// <summary>
    /// One field under construction.
    /// </summary>
    /// <remarks>
    /// The text is accumulated in escaped form: a glob metacharacter that came from quoted
    /// content is written with a backslash before it. That is what lets a later pathname
    /// expansion tell <c>echo *</c> from <c>echo "*"</c>, which is information the plain
    /// text no longer carries. <see cref="Unescape"/> undoes it for every consumer that
    /// wants the value rather than the pattern.
    /// </remarks>
    private sealed class FieldBuilder
    {
        // What an empty field costs: a script can make one per character of a value.
        private const int Overhead = 128;

        private readonly StringBuilder _text = new();
        private readonly ExecutionBudget _budget;

        // Held until the expansion that made the field ends.
        public FieldBuilder(ExecutionBudget budget)
        {
            _budget = budget;
            budget.HoldMemory(Overhead);
        }

        public bool HasQuotedContent { get; private set; }

        public bool IsEmpty => _text.Length == 0;

        // Quoted text keeps its metacharacters as data, so each one is escaped here and
        // unescaped again once globbing has had its look. The runs between them are the
        // common case and are copied whole.
        private static readonly SearchValues<char> PatternMetacharacters =
            SearchValues.Create("*?[]\\()");

        public void Append(string value, bool quoted)
        {
            _budget.HoldMemory(2L * value.Length);

            if (!quoted)
            {
                _text.Append(value);
                return;
            }

            HasQuotedContent = true;

            var remaining = value.AsSpan();
            while (!remaining.IsEmpty)
            {
                var next = remaining.IndexOfAny(PatternMetacharacters);
                if (next < 0)
                {
                    _text.Append(remaining);
                    return;
                }

                _text.Append(remaining[..next]).Append('\\').Append(remaining[next]);
                remaining = remaining[(next + 1)..];
            }
        }

        public void MarkQuoted() => HasQuotedContent = true;

        public override string ToString() => _text.ToString();
    }

    /// <summary>Removes the escaping <see cref="FieldBuilder"/> added.</summary>
    private static string Unescape(string field)
    {
        if (!field.Contains('\\', StringComparison.Ordinal))
        {
            return field;
        }

        var builder = new StringBuilder(field.Length);

        for (var i = 0; i < field.Length; i++)
        {
            if (field[i] == '\\' && i + 1 < field.Length)
            {
                i++;
            }

            builder.Append(field[i]);
        }

        return builder.ToString();
    }
}
