namespace Computerwelt.Emulation.Bash;

/// <summary>
/// The live accounting of one execution against its <see cref="ExecutionLimits"/>.
/// </summary>
/// <remarks>
/// One budget instance is threaded through the parser, interpreter and every builtin, so
/// that work anywhere in the tree draws from the same pool. Charging throws
/// <see cref="LimitExceededException"/> at the moment of exhaustion rather than returning
/// a status, because a script that has blown its budget has no valid continuation.
/// </remarks>
public sealed partial class ExecutionBudget
{
    private readonly long _deadlineTicks;
    private int _commands;
    private int _totalLoopIterations;
    private long _workUnits;
    private long _polled;
    private CancellationToken _innerCancellation;
    private long _parserFuel;
    private long _parserDeadlineTicks = long.MaxValue;

    /// <summary>Creates a budget for <paramref name="limits"/>.</summary>
    public ExecutionBudget(ExecutionLimits limits, CancellationToken cancellationToken = default)
    {
        Limits = limits;
        CancellationToken = cancellationToken;
        StartedAt = TimeProvider.System.GetTimestamp();
        _deadlineTicks = Deadline(StartedAt, limits.Timeout);
    }

    /// <summary>The limits this budget enforces.</summary>
    public ExecutionLimits Limits { get; }

    /// <summary>Host cancellation for the execution.</summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>Timestamp captured when the execution began.</summary>
    public long StartedAt { get; }

    /// <summary>Elapsed wall-clock time since the execution began.</summary>
    public TimeSpan Elapsed => TimeProvider.System.GetElapsedTime(StartedAt);

    /// <summary>Commands executed so far.</summary>
    public int CommandCount => _commands;

    /// <summary>Current shell function call depth.</summary>
    public int FunctionDepth { get; private set; }

    /// <summary>Current compound-command / expansion nesting depth.</summary>
    public int NestingDepth { get; private set; }

    /// <summary>Charges one command against the budget.</summary>
    public void ChargeCommand()
    {
        ThrowIfExpired();

        if (++_commands > Limits.MaxCommands)
        {
            throw new LimitExceededException("max_commands", Limits.MaxCommands);
        }
    }

    /// <summary>
    /// Charges one iteration of a loop. <paramref name="loopIteration"/> is the iteration
    /// index within the current loop, checked against the per-loop cap; the global cap is
    /// tracked internally.
    /// </summary>
    public void ChargeLoopIteration(int loopIteration)
    {
        ThrowIfExpired();

        if (loopIteration > Limits.MaxLoopIterations)
        {
            throw new LimitExceededException("max_loop_iterations", Limits.MaxLoopIterations);
        }

        if (++_totalLoopIterations > Limits.MaxTotalLoopIterations)
        {
            throw new LimitExceededException("max_total_loop_iterations", Limits.MaxTotalLoopIterations);
        }
    }

    /// <summary>Charges abstract work units, for operations whose cost is not one command.</summary>
    public void ChargeWork(long units)
    {
        long before = _workUnits;
        _workUnits += units;
        if (_workUnits > Limits.MaxWorkUnits)
        {
            throw new LimitExceededException("max_work_units", Limits.MaxWorkUnits);
        }

        // The clock and the host's cancellation are read every 64 Ki units: a builtin that loops
        // inside one command (a sed loop, a replacement over a large value) stops at the timeout
        // rather than when it is done.
        if ((before ^ _workUnits) >> 16 != 0)
        {
            ThrowIfExpired();
        }
    }

    /// <summary>
    /// Reports steps of a loop that is not charged as work, so that the clock and the host's
    /// cancellation are read every 64 Ki of them.
    /// </summary>
    /// <remarks>
    /// For work that is ordinary for its input — a sort's comparisons, a pattern's steps — and
    /// so has no business spending the script's work units, but that the input can make long.
    /// </remarks>
    public void Poll(long steps = 1)
    {
        long before = _polled;
        _polled = unchecked(_polled + steps);

        if ((before ^ _polled) >> 16 != 0)
        {
            ThrowIfExpired();
        }
    }

    /// <summary>
    /// The longest one regular-expression match may run: a second, or what is left of the run.
    /// </summary>
    public TimeSpan RegexTimeout
    {
        get
        {
            ThrowIfExpired();
            var left = TimeProvider.System.GetElapsedTime(TimeProvider.System.GetTimestamp(), _deadlineTicks);
            return left < MinRegexTimeout ? MinRegexTimeout : left > MaxRegexTimeout ? MaxRegexTimeout : left;
        }
    }

    private static readonly TimeSpan MinRegexTimeout = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan MaxRegexTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Has the clock's checks also end the work when <paramref name="cancellation"/> does, for a
    /// command with a time limit of its own; the returned scope ends that.
    /// </summary>
    internal CancellationScope EnterCancellation(CancellationToken cancellation)
    {
        var scope = new CancellationScope(this, _innerCancellation);
        _innerCancellation = cancellation;
        return scope;
    }

    /// <summary>The parser fuel charged so far.</summary>
    /// <remarks>
    /// Read so that a re-execution which reuses an already-parsed body can charge what
    /// parsing it cost the first time: skipping the work must not skip the accounting, or
    /// a loop around a substitution would parse for free after its first pass.
    /// </remarks>
    public long ParserFuel => _parserFuel;

    /// <summary>Charges parser fuel. Called per token and per production.</summary>
    public void ChargeParserFuel(long units = 1)
    {
        _parserFuel += units;
        if (_parserFuel > Limits.MaxParserFuel)
        {
            throw new LimitExceededException("max_parser_fuel", Limits.MaxParserFuel);
        }

        if ((_parserFuel & 0xFF) == 0)
        {
            ThrowIfParsingExpired();

            // More at once is a parse charged again rather than made again.
            if (units == 1)
            {
                // The tree lives as long as what runs it: as long as the scope around the parse.
                HoldMemory(256 * ParsedBytesPerFuel);
            }
        }
    }

    /// <summary>
    /// Starts the clock of one parse, which <see cref="ExecutionLimits.ParserTimeout"/> bounds;
    /// the returned scope puts back the one around it.
    /// </summary>
    internal ParsingScope EnterParsing()
    {
        var scope = new ParsingScope(this, _parserDeadlineTicks);
        _parserDeadlineTicks = Math.Min(_parserDeadlineTicks, Deadline(TimeProvider.System.GetTimestamp(), Limits.ParserTimeout));
        return scope;
    }

    // What a token or a production leaves in the tree, about.
    private const int ParsedBytesPerFuel = 32;

    private void ThrowIfParsingExpired()
    {
        // As the interpreter reports a cancellation it notices between commands.
        CancellationToken.ThrowIfCancellationRequested();
        ThrowIfExpired();

        if (TimeProvider.System.GetTimestamp() > _parserDeadlineTicks)
        {
            throw new ShellException(
                ShellErrorKind.Timeout,
                $"parsing timed out after {Limits.ParserTimeout.TotalSeconds:0.###}s");
        }
    }

    // A timeout too long to express as a timestamp is no timeout.
    private static long Deadline(long from, TimeSpan timeout)
    {
        var ticks = timeout.TotalSeconds * TimeProvider.System.TimestampFrequency;
        return ticks >= long.MaxValue - from ? long.MaxValue : from + (long)ticks;
    }

    /// <summary>Enters a shell function frame; the returned scope restores the depth.</summary>
    public DepthScope EnterFunction()
    {
        if (++FunctionDepth > Limits.MaxFunctionDepth)
        {
            FunctionDepth--;
            throw new LimitExceededException("max_function_depth", Limits.MaxFunctionDepth);
        }

        return new DepthScope(this, isFunction: true);
    }

    /// <summary>Enters a nested construct; the returned scope restores the depth.</summary>
    public DepthScope EnterNesting()
    {
        if (++NestingDepth > Limits.MaxNestingDepth)
        {
            NestingDepth--;
            throw new LimitExceededException("max_nesting_depth", Limits.MaxNestingDepth);
        }

        return new DepthScope(this, isFunction: false);
    }

    /// <summary>Throws if the execution has timed out or been cancelled.</summary>
    public void ThrowIfExpired()
    {
        if (CancellationToken.IsCancellationRequested)
        {
            throw new ShellException(ShellErrorKind.Cancelled, "execution cancelled");
        }

        _innerCancellation.ThrowIfCancellationRequested();

        if (TimeProvider.System.GetTimestamp() > _deadlineTicks)
        {
            throw new ShellException(
                ShellErrorKind.Timeout,
                $"execution timed out after {Limits.Timeout.TotalSeconds:0.###}s");
        }
    }

    /// <summary>Puts back the cancellation that applied before when disposed.</summary>
    internal readonly struct CancellationScope(ExecutionBudget budget, CancellationToken previous) : IDisposable
    {
        /// <summary>Ends the scope.</summary>
        public void Dispose() => budget._innerCancellation = previous;
    }

    /// <summary>Puts back the clock of the parse around this one when disposed.</summary>
    internal readonly struct ParsingScope(ExecutionBudget budget, long previous) : IDisposable
    {
        /// <summary>Ends the parse.</summary>
        public void Dispose() => budget._parserDeadlineTicks = previous;
    }

    /// <summary>Restores a depth counter when disposed.</summary>
    public readonly struct DepthScope : IDisposable
    {
        private readonly ExecutionBudget? _budget;
        private readonly bool _isFunction;

        internal DepthScope(ExecutionBudget budget, bool isFunction)
        {
            _budget = budget;
            _isFunction = isFunction;
        }

        /// <summary>Leaves the frame.</summary>
        public void Dispose()
        {
            if (_budget is null)
            {
                return;
            }

            if (_isFunction)
            {
                _budget.FunctionDepth--;
            }
            else
            {
                _budget.NestingDepth--;
            }
        }
    }
}
