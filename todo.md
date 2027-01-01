# Computerwelt port: task ledger

Two Rust upstreams are being ported into one .NET library:

| Part | Upstream | Reference | Acceptance corpus |
|---|---|---|---|
| shell | [bashkit](https://github.com/everruns/bashkit) | `.reference/bashkit/` | `tests/spec/` (2,521 cases) |
| python | [monty](https://github.com/pydantic/monty) | `.reference/monty/` | `tests/monty-spec/` (568 fixtures) |

Phases 0–10 below cover the shell. Phases 11–17 cover the Python interpreter.

Status legend: `[ ]` not started · `[~]` in progress / partial · `[x]` done

Upstream reference: `.reference/bashkit/crates/bashkit/src/`
Acceptance suite: `tests/spec/` (2,521 runnable cases after dropping the out-of-scope
`typescript` suite). Ratchet file: `tests/spec/baseline.json`. Upstream's `python` suite
needs a command that exists only once both halves are joined, so it lives with the
agent-operation tests instead — see below.

**Current state — shell:** solution builds clean, 156 unit tests green,
**2,521 / 2,521 conformance cases passing (100 %)**, 27 cases skipped by upstream
directive.

**Current state — python:** tokenizer, parser, bytecode compiler, VM, core types,
builtins, the stdlib subset, dunder dispatch and the external-function boundary are all in
place. **557 / 558 fixtures passing (99.8 %)**, with 112 unit tests covering what the
corpus does not reach. No host exception escapes to a script.

**Current state — joined:** 26 integration tests over one filesystem (notebook sessions among them), and 244 green in
`tests/Computerwelt.AgentTests/` — 153 covering the shell and Python operations a caller
actually performs, plus upstream's 57 `python` command cases.

**Extensions:** 67 fixtures in `tests/monty-extensions/` cover behaviour upstream does not
have. They are kept apart from upstream's corpus deliberately — see below.

**Current state — browser:** `Computerwelt.Playwright` is a separate, optional package that
makes Playwright's Python `sync_api` importable inside the sandbox over Microsoft's .NET
driver. 40 tests: the navigation policy on its own, 22 browser scenarios written as Python
and run through the shell's `python` command, and 5 covering what happens to a context when
the script that opened it stops caring. See "The browser add-on" below.

**Current state — linux:** `Computerwelt.Unkernel` is a separate, optional package (.NET 11)
that runs unkernel (Linux 7.4 compiled to wasm, aarch64 user space) on a managed wasm
engine, `Computerwelt.WebAssembly`. It boots the bundled base shell, runs programs through
kwtty over vsock, and takes `Bash`'s shapes (`ExecResult`, `ExecutionLimits`, `IFileSystem`,
`WithLinux`), with pty sessions, streaming subprocesses, snapshots (save, restore,
fork), and a network that is off unless the host adds one and reaches only the hosts it
allows. See "The Linux sandbox" below.

The one remaining fixture is a documented divergence, not a gap — see below.

| suite | passing |
|---|---|
| `bash` | 2,094 / 2,094 |
| `grep` | 95 / 95 |
| `sed` | 80 / 80 |
| `jq` | 124 / 124 |
| `awk` | 126 / 126 |
| `yq` | 26 / 26 |

## Agent-operation coverage  (`tests/Computerwelt.AgentTests/`)

The two conformance corpora prove each builtin is individually right. They say much less
about the handful of shapes a caller actually types: read a file, search a tree, patch a
source file with a short Python program, check the result. That suite was written by
replaying a real working session against this repository and turning each operation into a
test — 153 of them, plus upstream's 57-case `python` command corpus, which had never been
ported because the command it exercises only exists once both halves are joined.

Replaying found five defects the corpora between them did not:

| Found | Was | Now |
|---|---|---|
| A generator with a second `yield` in it | `ArgumentOutOfRangeException` out of the host — `yield` left no value where the compiler's `Pop` expected one | The yield expression evaluates to `None`, as it does in CPython. Covered by `GeneratorTests` |
| `sys.argv` | The constant `['<script>']`, so no script could read its own options | The invocation as written: `-c`, `-`, or the script's path, then the arguments |
| `sys.exit(n)` / `raise SystemExit(n)` | Exit status 1 and a traceback, so `python check.py \|\| handle` never fired | Status `n`, no traceback; a non-integer argument prints and exits 1 |
| `python -c "2 + 3"` | Printed nothing | Echoes the value, as upstream's corpus pins. Only for `-c`: a heredoc patch script ending in `open(p, 'w').write(s)` must not emit a stray byte count |
| `python` in the middle of a pipeline | `input` and `sys.stdin` did not exist | Both read the shell's standard input, when the program did not come from it |

## Extensions beyond Monty  (`tests/monty-extensions/`)

Some of what the agent suite wanted was not a defect but an absence: upstream Monty has no
way to match a pattern against a filename, and no way to walk a tree. Those are now
implemented, and because they are additions rather than ports they are tested apart from
upstream's corpus — a fixture in `tests/monty-extensions/` fails on upstream Monty by
construction, usually at the import. `COMPUTERWELT_SKIP_EXTENSIONS=1` switches the folder
off, which is the check that the port still stands on upstream's corpus alone.

| Added | Surface | Fixture |
|---|---|---|
| `glob` | `glob`, `iglob`, `escape`, `has_magic`; `**` with `recursive=`, `root_dir=`, `include_hidden=` | `glob__patterns.py` |
| `fnmatch` | `fnmatch`, `fnmatchcase`, `filter`, `translate` — no filesystem needed, so importable without one | `fnmatch__patterns.py` |
| `os.walk` | top-down and bottom-up, `onerror`, and pruning via the directory list | `os__walk.py` |
| `os.scandir` | `DirEntry` with `name`, `path`, `is_dir`, `is_file`, `stat`, `__fspath__`; a context manager | `os__scandir.py` |
| `os.path` | `relpath`, `commonpath`, `commonprefix`, `realpath`, `normcase`, `lexists`, `getmtime`, `expanduser`; `normpath` now collapses `..` | `os__path_extended.py` |
| `import os.path` | `os.path` and `posixpath` are importable names for the object `os.path` already was; `import a.b` binds `a`, as CPython does | `os__path_extended.py` |
| `Path.glob` / `rglob` / `match` / `full_match` / `walk` | upstream's `Path` had `iterdir` and nothing more | `pathlib__glob.py` |
| `os.walk(..., max_depth=N)` | not CPython's either — a bound the caller asks for, which ends the walk cleanly | `os__walk_depth.py` |
| `io` | `io.open`, `StringIO`, `BytesIO`, `UnsupportedOperation` | `io__module.py` |
| `sys.argv`, `sys.exit`, `input`, `sys.stdin` | the host-facing four from the previous round | `sys__*.py` |
| `json` | `dump`/`load`, `default=`, `check_circular`, every decoder hook (`object_hook`, `object_pairs_hook`, `parse_float`, `parse_int`, `parse_constant`), `strict`, `JSONEncoder`/`JSONDecoder`, `cls=`, `json.decoder`/`json.encoder`, and `JSONDecodeError.msg/doc/pos/lineno/colno` — upstream rejects all of these by name. The decoder now follows the JSON number grammar and whitespace set, validates `\u` escapes digit by digit, refuses a BOM on text, detects the encoding of bytes, and caps nesting at the recursion limit instead of recursing on the host's stack | `json__hooks_and_classes.py` |
| `random` | the whole module: a Mersenne Twister seeded as `_randommodule.c` seeds it, with `random.py`'s algorithms drawing in the same order, so **a seeded run reproduces CPython's numbers** — `random`, `getrandbits`, `randbytes`, `randrange`, `randint`, `choice`, `shuffle`, `sample` (with `counts`), `choices`, `uniform`, `triangular`, `gauss`, `normalvariate`, `lognormvariate`, `expovariate`, `vonmisesvariate`, `gammavariate`, `betavariate`, `paretovariate`, `weibullvariate`, `binomialvariate`, `getstate`/`setstate`, `Random`, `SystemRandom`. Every expected value in the fixture was produced by CPython 3.13 | `random__cpython_vectors.py`, `random__behaviour.py` |
| `csv` | a port of `_csv.c` and `csv.py`: `reader`/`writer` (the same state machine and quoting decisions), all six `QUOTE_*` modes, dialects and the registry, `field_size_limit`, `DictReader`, `DictWriter`, `Sniffer` (`sniff`, `has_header`). Over any iterable of strings and anything with `write`, so no filesystem is needed. Expected values produced by CPython 3.13 | `csv__cpython_behaviour.py`, `csv__files.py` |
| `functools`, `operator`, `string`, `textwrap`, `shlex`, `contextlib`, `statistics` | written **in Python** (`src/.../Modules/Source/*.py`, embedded and compiled in the sandbox on first import — see "Modules written in Python" below), and checked line for line against CPython 3.13. `functools`: `reduce`, `partial`, `wraps`, `lru_cache`, `cache`, `cmp_to_key`. `statistics`: exact rational arithmetic, so `mean`, `variance`, `stdev`, `quantiles`, `correlation`, `linear_regression`… agree with CPython to the last digit | `functools__behaviour.py`, `operator__behaviour.py`, `string_shlex_contextlib__behaviour.py`, `textwrap__behaviour.py`, `statistics__behaviour.py` |
| `heapq`, `bisect`, `copy`, `time` | in C#. `heapq` sifts exactly as CPython does, so a printed heap has the same layout; `copy.deepcopy` keeps a memo (cycles) and honours `__copy__`/`__deepcopy__`; `time.sleep` **really waits**, like the shell's `sleep`: refused past `ExecutionLimits.MaxSleep` (one hour by default, the shell's under `python`), shortened to `PythonRunner.SleepBudget` (the shell's remaining timeout under `python`), ended by cancellation | `heapq_bisect_copy_time__behaviour.py` |
| `hashlib`, `hmac`, `base64`, `binascii`, `uuid` | in C#, over the platform primitives. No `sha224`, `blake2`, `scrypt`, `uuid1` (MAC address) | `hashlib_hmac_base64_uuid__behaviour.py` |
| core corrections | generator `send`/`throw`/`close`; settable function attributes and docstrings; `float.as_integer_ratio`; `int.from_bytes`; an **exact `math.fsum`** (it was a plain sum); **correctly rounded big-integer `/` and `float(int)`** (they truncated, and `10**400 / 10**399` overflowed); `raise … from None`; multi-argument `str(exc)`; `issubclass` with a tuple; `callable` on instances; `\Z` in `re` (it never matched) | `core__numbers_generators_misc.py` |
| `__call__` | an instance whose class defines it is callable, and goes wherever a function goes. Upstream lists the dunder among the protocols it does not dispatch (`limitations/classes.md`) | `class__call.py` |

Where the three newest modules deliberately differ from CPython:

- **No subclassing of these C# types.** Python classes inherit now (see "The notebook
  round"), but `json.JSONEncoder`, `csv.Dialect` and `random.Random` are host types, not
  Python classes, so `class E(json.JSONEncoder)` is refused as an unacceptable base. What
  replaces each: `cls=`
  accepts the built-in class or any factory returning an object with `encode` / `decode`;
  a dialect is a name, a built-in class, or any object with the right attributes; `default=`
  covers the encoder case almost every subclass exists for.
- **`csv` and `open(..., newline='')`.** The idiom CPython's docs prescribe is refused here (see
  the table above), and `monty-spec/open__fs.py` pins that. `csv` does not need it — nothing
  translates line endings — so a script that leaves `newline=''` out behaves identically.
- **`json.JSONEncoder.iterencode`** returns the document as one chunk. **`DictWriter`**'s
  "fields not in fieldnames" message lists them in the dict's order, where CPython's order is a
  set's. **`csv.Error`** is named `Error`, as CPython's `__name__` is, so an uncaught one
  prints `Error: …` where CPython prints `_csv.Error: …`.
- **`random` caps what one call may build** — 2^27 bits for `getrandbits`/`randbytes`, 2^24
  items for `choices`/`sample` — and raises `MemoryError` past it, because the instruction
  limit does not count work done inside a builtin. The module draws on host entropy when
  unseeded (and for `SystemRandom`), the one place the sandbox reads from outside itself.

### Modules written in Python

`Modules/Source/*.py` are embedded resources, compiled **inside the sandbox** on first import
and cached for the run — so they are under the run's limits, reach exactly what any program
reaches, and keep module state per tenant. A module appears in the importable set only by
having a file there (or an entry in `StandardLibrary`), which keeps the surface a list somebody
wrote. They are valid CPython as written, which is what made them checkable: each was run
under CPython 3.13 and in the sandbox over the same script, and diffed.

Choose Python for a module that is mostly logic over the object model (`textwrap`,
`statistics`, `contextlib`); choose C# for loops a program may run a million times
(`heapq`, `bisect`) or where the platform has the primitive (`hashlib`).

When these were written, exception classes could not be defined in Python source, so
`statistics.StatisticsError` lives in a hidden `_hostexc` module, and `del obj.attr` did
not exist. Both work now (see "The notebook round"); the modules were not rewritten to use
them. `str.translate` and `str.format_map` still do not exist, and `functools.total_ordering`,
`cached_property`, `singledispatch` and `statistics.NormalDist` are still not ported.

One engine sits behind `fnmatch`, `glob` and `Path.glob`, because CPython's three agree on
what a pattern means and differ only in what they match it against. `os.walk` is iterative
and lazy: iterative because recursion would spend the *host's* stack on the depth of a tree
the program chose, and lazy because pruning only works if the descent happens after the
caller's turn.

### Depth is bounded twice, for two different reasons

| | What it is | What happens at it |
|---|---|---|
| `FsLimits.MaxDepth` (64) | the shell filesystem's cap on the path it will **create** | `mkdir` refuses — the tree simply cannot get deeper |
| `ExecutionLimits.MaxDirectoryDepth` (64) | how deep a **traversal** will descend | raises `OSError`, because a walk that quietly stopped part-way would report a subset of the tree as though it were all of it |
| `os.walk(..., max_depth=N)` | the **caller's** own bound, relative to `top` | ends the walk cleanly — this is someone asking for less, not a limit being hit |

The first is the real containment: nothing can walk depth that cannot exist. It now covers
the whole path rather than just directories — a file sits one level below the directory
holding it, so capping directories alone left the deepest thing in the tree one past the
limit. The second matters only for a host that supplies its own `IPyFileSystem` over
storage this sandbox did not build, where a tree can be arbitrarily deep or, through a link
to its own ancestor, bottomless. `DepthLimitTests` walks exactly that filesystem.

Making the traversal cap useful turned up a related hole: `ShellFileSystem` translated only
some failures into Python exceptions, so `os.makedirs` past the depth limit threw a
`FileSystemException` straight out of `ExecAsync` — a host exception leaving the sandbox
rather than an error the program could catch. Every call now goes through one guarded
chokepoint that maps `FileSystemErrorKind` onto the matching Python exception.

Recorded, not fixed, because upstream defines the surface and this port follows it:

| Absent | Note |
|---|---|
| `open(..., newline='')` | Refused, though nothing here translates line endings and it would describe what already happens. `tests/monty-spec/open__fs.py` pins the refusal; binary mode is the way to ask for exact bytes |
| `shutil`, `argparse`, `difflib`, `tempfile`, `struct`, … | Not ported. `StandardLibrarySurfaceTests` lists the set in both directions, so adding one is a deliberate edit rather than a silent widening |

### Host stack, time and memory: the limits a script used to get round

A security review found three ways a script could end the host process or outlast its
budget, all now closed, each with tests (`NestingLimitTests`, `RealFileSystemReadLimitTests`,
and `ResourceLimitTests` in the Python and joined suites).

| Hole | What it was | What bounds it now |
|---|---|---|
| Host stack overflow | every recursive-descent parser and evaluator had no depth guard, so `$(( $(cat f) ))` over 100k `(`, `awk`/`bc`/`expr`/`sed`/`jq`/`yq` over the same, Python source nested 200k deep, or `repr`/`==`/`hash` of a list nested a million deep killed the process — .NET cannot catch a stack overflow | depth caps where the language has one (bash parser: upstream's 100, clamped to 256, `AST nesting too deep`; arithmetic: bash's 1024, `expression recursion level exceeded`; Python source: Monty's 200, `Source is too deeply nested`, counting each link of a flat chain as Monty does; container `repr`/`==`/ordering/`hash`: charged to the call depth as upstream does — a repr past it elides as `[...]`, the rest raise `RecursionError`; jq filters and YAML: 256, the JSON reader's), and `RuntimeHelpers.TryEnsureSufficientExecutionStack` as the backstop at every recursion point (`HostStack` in the shell, `RecursionGuard.EnsureStack` in Python), raising the same errors |
| Flat input that recursed anyway | `a; b; c` parsed right-recursively, a function body was a left-deep chain executed by recursion, `elif` recursed in parser and interpreter, and line numbers were recounted from the start for every command (parsing quadratic) | lists and `elif` chains parsed and run in loops; the line count carried forward |
| Quadratic memory before the stack ran out | `{a,{a,…}}`, `${x:-${x:-…}}` and `@(@(…))` copied the rest of the text at every level | brace expansion's total work (64M chars), word nesting (128), extglob groups per match (256) |
| Python timeout | checked every 1024 instructions, so one `sorted` of 2M items ran a minute past it | `VirtualMachine.Checkpoint` (cancellation, `ExecutionLimits.Timeout`, memory) called from the instruction loop and, through `Tick`, inside sorting, `join`, `repr`, iteration, sequence equality and repetition; the shell's `python` passes what is left of the shell's timeout as the deadline. A timeout is a `TimeoutError` no `except` can catch, as upstream |
| Python memory | unbounded until `OutOfMemoryException` came out of `ExecAsync` | `ExecutionLimits.MaxMemory` (default 256 MiB, `PythonOptions.MaxMemory` in the join): what the program can reach is walked (`MemoryEstimator`) every quarter-limit the thread allocates, plus a running builtin's own work in progress; operations that size a result up front (`*`, `+`, `join`, `**`, `<<`, big-int products, `ljust`, format widths, `replace`) are refused before they allocate. A `MemoryError` no `except` can catch. `OutOfMemoryException` and `InsufficientExecutionStackException` are translated at `PythonRunner`/`PythonSession` and `Bash.ExecAsync` as a last resort |
| `eval ")"` | `ParseException` out of `ExecAsync` | status 2 and the script carries on, for `eval`, `source`, traps, aliases and substitutions |
| `RealFileSystem` | reading a host FIFO blocked forever (.NET reports special files as regular), reads had no size cap, `offset + length` could wrap | the host's file type is asked of the kernel (`statx`/`stat`) and anything but a regular file refused; reads held to `MaxFileBytes` as they arrive; size sums saturate |

Found on the way and fixed: `if … elif` dropped the first condition and branch when an
`elif` followed (the outer `if` was replaced by the `elif`), and `int.bit_length` shifted one
bit at a time (quadratic, and uninterruptible).

Still open: the time limit cannot interrupt a single call into host code — one big-integer
multiplication (bounded to seconds by charging products at 16x their size), one regex match
(bounded by the regex timeout), one extglob match. The bash interpreter's own timeout is
still polled between commands, so a single long builtin (an extglob pattern with heavy
backtracking) can overrun it. Memory is measured per run, approximately, at .NET object sizes;
a host-supplied `PythonRunner.Modules` object is counted against every run that reaches it.

### Python, second pass: host recursion, host exceptions, loops and allocations

A second review of the Python half (`SandboxHardeningTests` in the Python and joined suites;
every case failed before its fix) found what the first left open:

| Hole | What it was | What bounds it now |
|---|---|---|
| Host recursion that is not a Python call | `ChainMap` holding itself or nested 100k deep, nested tuples in `isinstance`/`issubclass`, `slice`/`SimpleNamespace`/`namedtuple`/dict-view/exception `repr` and `==`, a 200k-deep `yield from` chain, a `__cause__` cycle or 100k-long chain in a traceback, `df.query`/`df.eval` over `'(' * 100000`, `with a, a, …` and comprehensions of 100k `for` clauses, itertools `combinations` recursing per element — each a process-ending stack overflow | charged to the call depth (`RecursionGuard`), elided in `repr`, cycle-checked and iterative in `FormatTraceback`; `with` items and comprehension clauses charged to the source nesting budget as upstream charges `with` items; a stack probe in the compiler; the query parser capped at the source nesting depth; itertools lazy |
| .NET exceptions out of `Run` | the frame loop caught only `PyRaise`: `chr(-1)`, `bytes([256])`, `'%c' % 2**31`, regex timeouts, a host function's own exception, … left the sandbox | `HostErrors.Translate` in every frame: the nearest Python family by .NET type (`OverflowError`, `ValueError`, `IndexError`, `KeyError`, regex timeout as upstream's `re.PatternError`, else `RuntimeError`), catchable; cancellation, resource limits and `OutOfMemoryException` still pass through. The listed call sites raise CPython's own error and message |
| Native loops past the timeout | `random.randint(1, 0)` looped forever; `math.comb`/`perm`/`lcm`/`prod`/`isqrt`; `hex`/`oct`/`bin`/`format` and `int(s, 16)`/radix literals quadratic; itertools materialised everything; pandas frames, dummies, products, `cut`, `describe` sized after building; `array_split`, `polyval`; `Decimal` fixed-point grouping quadratic; parsing and compiling never checked; constants, names and locals looked up linearly | validation as CPython validates; `Tick` in those loops; linear power-of-two radix conversion both ways; Newton seeded from the bit length; result sizes checked before building; parse and compile under the run's clock; dictionary-indexed slots and constants |
| Allocations past the memory cap | `json.dumps(indent=10**8)`, `StringIO`/`BytesIO`/file `seek` then write, `strftime` of a long format, `to_bytes(10**9)`, `'x' * n` built through a growing concatenation | `CheckAllocation` before each; memory streams charged to the program by the estimator; repetition built at its final size |
| Small correctness | `open('a\0b')` created the file; a write after a seek past the end landed at the end; `raise e` dropped `e.__cause__`; `fnmatch('[z-a]')` was a regex parse error and a star-heavy pattern exponential; host-object conversion had no total budget or depth | `ValueError: embedded null byte` at the filesystem boundary (`NullCheckedFileSystem`); writes at the position, zero-filled; the cause kept; CPython's translation of reversed ranges and a linear wildcard matcher; one item budget across nested collections, depth charged |

Still open: a regex match is bounded by its 2 s timeout (then `re.PatternError`), not by the
run's clock. `BytesIO` stores bytes as decoded text, so non-UTF-8 bytes do not round trip
(found, not fixed: outside this pass).

The call sites that answered through the generic translation now raise CPython 3.13's error and
wording (`CPythonErrorWordingTests`): `date.fromordinal` (C int overflow, `ordinal must be >= 1`,
`year 10000 is out of range`), and `datetime.fromordinal`, which was missing; `fromtimestamp` and
`utcfromtimestamp` name the year out of range, or overflow time_t; `zoneinfo` answers at the ends of
the calendar (its lookups stayed inside .NET's range by moving a few days in); `re` counts are C
ssize_t (past it an OverflowError, and `maxsplit` near the int maximum no longer wraps); the
itertools counts are ssize_t, and `product` refuses a pool count CPython refuses (`repeat argument
too large`). `struct.unpack_from` with a huge offset already matched. Left: `permutations(x, r)`
with a huge `r` is empty where CPython runs out of memory allocating its indices, and zone offsets
before the first transition come from .NET's data, which rounds local mean time to the minute.

## The notebook round  (sessions, the language gaps, the data stack)

The goal was a Python shell inside the product in the style of a notebook: code people
paste from tutorials has to run, cells have to share state, and results have to come back
as something a front end can render. Everything below is an extension in the sense of the
previous section — fixtures in `tests/monty-extensions/`, each of them also checked under
CPython 3.13 — and none of it contradicts a non-xfail fixture in `tests/monty-spec/`. The
two upstream fixtures that pin the old refusals (`parse_error__complex.py`,
`import__star_error.py`) are `xfail=cpython`, which the runner skips.

### Sessions  (`PythonSession`, `Modules/DisplayModule.cs`)

`PythonRunner.StartSession()` (or `PythonOptions.StartSession(fileSystem)` over a shell's
VFS) keeps one machine and one namespace across cells. Per cell: a fresh instruction budget,
call depth and output buffer — so history cannot starve a cell and one runaway cell is
stopped like a script. `CellResult.Outputs` is ordered: stream text, every `display(...)`,
the trailing expression's value (suppressed by a trailing `;`), then the error. Each is a
MIME bundle — `text/plain` always, plus whatever `_repr_html_` / `_repr_markdown_` /
`_repr_svg_` / `_repr_png_` / `_repr_json_` / `_repr_mimebundle_` the value offers.
`IPython.display` (`display`, `HTML`, `Markdown`, `SVG`, `JSON`, `Latex`, `Image`,
`clear_output`) exists in sessions only. `_`, `_N` and `Out` hold results. A
`CancellationToken` stops a cell at the next 1024th instruction as `KeyboardInterrupt`; it
is a host exception, so no `except` in the cell can swallow it. `sys.exit()` ends the cell,
not the session. Nothing renders: what a host does with HTML a program produced is the host's
decision. 16 unit tests (`SessionTests`) and 4 joined (`NotebookTests`).

A host building an editor around a session has two more calls. `Variables()` lists the
cells' variables (modules and `_`-names left out, repr capped at 80 characters, a repr that
raises shown as the type). `Complete(source, cursor)` answers names in scope or the
attributes of a *dotted name* (`math.sq`, `value.up`) by attribute lookup only, so it never
calls a function the person wrote: `f().up` completes nothing, and a test pins that `f`
did not run.

### Host objects  (`HostObjects/`)

`PyHostObject.Wrap(value, policy)` hands a program a C# object it reaches by attribute: properties read, methods
called (by `Name` or `snake_case`, positional or keyword, overloads tried in order), results converted. What is
reachable is a `HostObjectPolicy`: only members *declared by* an exposed type (so `GetType()` and the framework's
members are not there), named members hidden (`Internals`), and a value of a type the policy does not expose arrives as
its text, never as an object. Text types (an id) cross as strings and are read back through `Parse`.
A `Task` result is awaited by blocking the calling thread — the one blocking wait in the bridge, sound because a
cell runs on a thread of its own; a host must not drive a session from a thread with a synchronisation context.
A cancellation stays an `OperationCanceledException`, so no `except` in the program swallows an interrupt.

Names are Pythonic by default (`HostObjectPolicy.NameStyle`): members are listed, completed and shown in `snake_case`
(`StartAt` is `start_at`, `AsUIDEnumerable` is `as_uid_enumerable`, a keyword `userUID` is `user_uid`), and the declared
spelling is still accepted on lookup. `HostNames.ToPython` is the conversion, public so a host's generated modules agree.

Completion reads *declared types*, not values: `HostShape` follows `Q().StartAt('x').` by each method's return type
(a task's result type looked through) under the same policy, calling nothing; a Python call is still not followed.
`PythonLibrary.FromSource(name, source, hostNames)` gives a library source host-built names (the object it builds its
members from); `PythonSession.Initialize(source)` runs setup (`from lib import *`) without counting as a cell.
10 tests in `HostObjectTests`. Not covered: generic methods, delegates (not callable from Python), indexers.

### The language

| Added | Notes | Fixture |
|---|---|---|
| inheritance | C3 MRO, zero-argument `super()` through an implicit `__class__` cell (`OpCode.LoadClassCell`), `__init_subclass__`, `__set_name__`, `__class_getitem__`, `type(name, bases, ns)` | `class__inheritance.py` |
| exception subclasses | a class deriving from an exception gets a synthetic `PyExceptionType` (`PyClass.ExceptionType`), so `raise`/`except`/tracebacks are unchanged; instances are `PyException`s carrying `UserClass` | `class__inheritance.py` |
| descriptors | `property` (getter/setter/deleter), `classmethod`, `staticmethod`, user descriptors with `__get__`/`__set__`/`__delete__`; CPython's lookup order (data descriptor, instance, class) | `class__inheritance.py` |
| attribute hooks | `__getattr__` (only for attribute *access* — the interpreter's own dunder probes bypass it, as CPython's do), `__getattribute__`, `__setattr__`, `__delattr__`, `del obj.attr`, `delattr` | `class__inheritance.py` |
| built-in bases | `class D(dict)`, `list`, `set`, `str`, `int`, `float`, `tuple`, `bytes`, `frozenset`: the instance carries the built-in value (`PyInstance.BuiltinValue`) and every protocol it does not override falls through to it; `__missing__` on dict subclasses | `class__inheritance.py` |
| typing classes | `class P(NamedTuple)` with defaults and methods, `TypedDict`, `Generic[T]`/`Protocol` dropped from bases, `TypeVar`/`NewType`/`cast`/`overload` callable | `class__inheritance.py` |
| `match` | every pattern kind and guards, compiled to bytecode with a failure pop-ladder (five `Match*` opcodes); `match` stays a soft keyword | `match__statement.py` |
| `complex`, `cmath` | literals, arithmetic, hashing equal to the real part, `complex('1+2j')` | `complex__numbers.py` |
| `bytearray` | mutation, slices, and every `bytes` method re-wrapped | `bytearray__type.py` |
| `from m import *` | `__all__`, else public names; module level only | `import__star.py` |
| introspection | `dir`, `globals`, `locals`, `vars`, `eval`, `exec`, `compile` — same compiler, same machine, same limits; nested `exec` charges the recursion limit | `builtins__introspection.py` |
| set ordering | `<=`/`<`/`>=`/`>` between sets | `builtins__introspection.py` |

Two conformance bugs fixed: `round(x, n)` rounds the exact binary value half-to-even
(`round(2.675, 2) == 2.67`), and `dataclasses` was rewritten — every `field()` option,
`default_factory`, inherited fields, `__post_init__`, `order=`, `frozen=` enforced (with
CPython's frozen/non-frozen inheritance check), `kw_only`, `__match_args__`, recursive
`asdict`/`astuple`, `replace` (`round__exact.py`, `dataclass__extended.py`).

`SandboxBoundaryTests` used to pin that `eval`/`exec` do not exist. That test now pins the
boundary itself: `__import__` stays absent, `exec` reaches only importable modules, and a
self-executing string ends in `RecursionError`.

Cost, measured with the Release CLI against the previous commit: a loop of 4M `p.x` reads is
~3% slower (MRO lookup, cached per class and invalidated by a global epoch whenever any class
namespace changes); start-up is unchanged because every module added in this round is built
on first import (`StandardLibrary.CreateOnDemand`).

### The standard library

| Added | Where | Fixture |
|---|---|---|
| `enum` | C#; class-level behaviour (`Color(1)`, `Color['RED']`, iteration) is a `ClassBehaviour` on `PyClass` — what a metaclass does in CPython | `enum__behaviour.py` |
| `abc`, `collections.abc` | C#; abstract methods enforced at instantiation; the ABCs answer `isinstance` structurally and may be named as bases | `abc__behaviour.py` |
| `logging` | Python | `logging_traceback__behaviour.py` |
| `traceback`, `sys.exc_info`, `sys.exception` | C# | `logging_traceback__behaviour.py` |
| `decimal`, `fractions`, `struct`, `zlib`, `gzip`, `zipfile`, `zoneinfo`, `secrets`, `types` | C# | one fixture each |
| `difflib`, `pprint`, `calendar`, `html`, `urllib.parse`, `warnings` | Python | one fixture each |
| `itertools` (`groupby`, `starmap`, `tee`, `batched`, `combinations_with_replacement`), `collections.ChainMap`, `math.dist` | C# | `itertools_collections_math__extras.py` |

Limits worth knowing: decompression is capped at 64 MiB per member (and an inflate decoder of
our own, `Inflater.cs`, because `DeflateStream` cannot report truncation or where a stream
ended), `zipfile` sanitizes member names so extraction stays inside its target, `zoneinfo`
validates keys before touching the host tz database. Fixed along the way: `yield a, b`
yielded only `a`, and `str.center` padded on the wrong side.

Not done: `UserDict`/`UserList`/`UserString` (subclass `dict`/`list`/`str` directly instead),
`decimal`'s `exp`/`ln`/flags, `HtmlDiff`, binary round-tripping through `io.BytesIO`
(pre-existing), `groupby` collects each group when it hands it out.

### numpy  (`Modules/Numpy/`)

A core of numpy in C#, built on first import. N-dimensional strided arrays with views that
share memory (slices, `.T`, `reshape`), broadcasting, integer/slice/`...`/`newaxis`/mask/
fancy indexing and assignment, numpy's own `repr` algorithm, int64 wrap-around, pairwise
float sums, ufuncs, reductions with `axis`, shape and set functions, `linalg` (`inv`, `det`
via slogdet, `solve`, `norm`, `eigh`, `cholesky`, `lstsq`), `polyfit`, and `np.random` whose
legacy seeded stream reproduces numpy's. Operators reach it through `IPyOperand`. One call may
build at most 2^24 elements and do 2^30 element operations. Absent: numpy scalar types
(elements are Python numbers), complex dtypes, general `eig`/`svd`/`qr`, `out=`/`where=`,
structured and datetime dtypes, file I/O. `default_rng` is deterministic but not PCG64.
Large contiguous operations run on SIMD kernels (see "numpy and pandas, SIMD round" below),
which can differ from numpy in the last digits of transcendentals, sums and matrix
products; under 64 elements every path is the exact one. Nine `numpy__*.py` fixtures.

### pandas  (`Modules/Pandas/`)

A C# subset following pandas 2.2, built on first import. Series, DataFrame and Index;
`[]`/`.loc`/`.iloc`/`.at`/`.iat` reads and writes; label-aligned arithmetic; reductions,
rolling/expanding windows and missing-data methods; groupby (named aggregation,
`transform`, `apply`), merge/join/concat, pivot/pivot_table/melt/crosstab/get_dummies/cut;
`.str` and `.dt`; `read_csv`/`to_csv`/`read_json`/`to_json` over the VFS (a URL is refused);
`query`/`eval` over a parser of its own that refuses dunders; text display with pandas'
truncation and `_repr_html_`, so a session shows a frame as a table. `.values`/`to_numpy()`
return numpy arrays. One call may build at most 2^24 cells. Numeric columns are stored
unboxed (`double[]`/`long[]`/`bool[]`) and boxed on first object-wise read. Nine
`pandas__*.py` fixtures and `PandasHostTests`.

It finds its run through `VirtualMachine.Running` (set for the span of a run, keyed by
machine) rather than thread state of its own: a session's cells can land on different
threads, and a pooled thread must never carry one tenant's pandas into another's run.
`SessionTests` interleaves two sessions across thread-pool threads to pin this.

Divergences: no real MultiIndex (multi-key results are tuple-labelled; level-wise operations
are absent); copy-on-write semantics (pandas 3's rule); timestamps to the microsecond and
`Timestamp - Timestamp` is a `datetime.timedelta`; stable sorts; rolling sums are not
compensated; `read_json` does not parse dates; strings are `object` dtype. Absent:
Categorical, Period, `ewm`, `resample`, tz-aware timestamps, `sample(weights=)`, `@var` in
`query`, SQL/Excel/Parquet/pickle/HTTP.

Operators for both packages go through one hook, `IPyOperand`: a host type answers binary,
reflected, in-place, unary and comparison operators and `int()`/`float()`/`round()` itself,
returning null for "not mine". `type(np.array([1])).__name__` reads `numpy.ndarray`, where
CPython says `ndarray`.

## The browser add-on  (`src/Computerwelt.Playwright/`)

A separate package, so a consumer who does not want a browser does not get one, and the
`Computerwelt` package's dependency graph is unchanged. The specification is
[playwright-python](https://github.com/microsoft/playwright-python)'s `sync_api` — read the
same way the Rust trees are read — and the implementation is Microsoft's .NET
`Microsoft.Playwright` driver. The mapping is method by method; the interesting part is
everything around it.

### Six decisions worth recording

**The host launches the browser; the script gets a handle.** This is the whole answer to
"how does a sandbox that spawns no process drive a browser". `PlaywrightSession` starts the
driver and the browser in host code, before any script is parsed. Inside the sandbox
`p.chromium.launch()` returns a view onto what is already running, and a launch option a
script passes — `headless`, `args`, `executable_path`, `proxy` — is **refused by name**.
Ignoring it would have been easier and would have left a script believing it had asked for
something. A browser type the host did not list is not launchable at all.

**The allowlist is enforced where the requests are, not where the script is.** Checking
`page.goto` only would be theatre: a page redirects, loads images, embeds iframes and calls
`fetch` on its own behalf, and none of that goes through `goto`. So every context the
sandbox opens carries a `RouteAsync("**/*")` filter that aborts anything
`PlaywrightOptions.AllowedHosts` does not allow. A route never sees a WebSocket handshake or a
request a worker makes, though, so the route is not the boundary either: every context is
opened through the session's own loopback proxy (`Interop/BrowserProxy`), signed in with
credentials of its own that map to its policy, with loopback included (`<-loopback>`), and the
proxy decides each `CONNECT` tunnel and plain HTTP request before anything leaves the machine.
The browser itself is launched through the proxy with no credentials, so a context opened
without them reaches nothing; a caller-supplied `Proxy` is refused. Under a TCP-confining
sandbox the kernel holds the browser to the proxy's port and the proxy enforces
`AllowedTcpPorts` on what it connects to. `goto` is *also* checked, purely so the
error names the URL the script typed. The default is empty — nothing reachable — and `file:`
is not an allowed scheme with or without a wildcard, because it would hand the browser the
host's disk.

**Every path is a virtual path.** Playwright will happily write a screenshot, a PDF or a
storage state to a host path, and read an upload from one; it is never asked to. The bytes
come back to this process and go out through the run's `IFileSystem`, and an upload is sent
as a `FilePayload` the sandbox read. That costs a copy and buys the property that a path
traversal in a script has nothing to reach. `record_video_dir`, `record_har_path` and
`downloads_path` are refused rather than redirected, because there is nowhere honest to put
them.

**A context per script is the isolation unit.** Playwright isolates cookies, storage and
cache per *context*, not per browser — so one browser shared by every tenant, with a context
per run, is both the cheap arrangement and the correct one. `browser.close()` therefore
closes what the calling script opened and leaves the browser running for everyone else,
which is the one place this port deliberately does less than upstream. `MaxContexts` and
`MaxPagesPerContext` bound what a script that never closes anything can accumulate.

**Unknown keywords are errors.** The upstream API is almost all keyword arguments, and every
method here names the ones it understands; anything left over is a `TypeError`, as CPython
gives you. Silently dropping `wait_until='networkidle'` would leave a program believing it
waited. The one exception is `no_wait_after`, which the driver itself has turned into a
no-op and which upstream still accepts.

**The translation is total.** The first version matched `PlaywrightException` and let
anything else through, and the browser scenarios found the hole immediately: the .NET
driver raises the framework's own `System.TimeoutException` for a wait that ran out, so a
timeout escaped into a script as a host exception it could neither catch nor print. Now
anything that is not already a `PyRaise` becomes `playwright.sync_api.Error`, with the
exception's type name kept in the message so a genuine host bug is still identifiable rather
than disguised as a browser failure. A wait that ran out becomes `TimeoutError`, which
derives from `Error` as upstream's does. Neither class is in `PyExceptionType.Registry`, so
an unregistered sandbox cannot even name them — which is why `DefineHostException` exists
alongside the built-in set.

### Hosting it for many tenants: scopes and the Landlock sandbox

A host that serves many conversations from one browser needs three things the first round
did not have, and all three are now in the package.

**A scope per tenant.** `PlaywrightSession.CreateScope(PlaywrightScopeOptions)` hands out one
tenant's share of the session: its own host list (which *replaces* the session's, so a scope
can be narrower as well as wider), its own cap on contexts, and a `ConfigureContext` hook the
host runs on every context before the script sees it — an init script that signs the page in,
cookies, headers. `WithPlaywright(scope)` routes a sandbox's contexts through it, and the scope
exposes `Contexts` and `Pages` so the host can watch what a tenant's browser is doing (a live
view) without the script's cooperation. Disposing a scope closes what it left open and leaves
the browser to everyone else. `WithPlaywright(Func<PlaywrightScope>)` resolves the scope at
import time, per run, for a sandbox that is built once while its browser comes and goes; a
resolver that throws `PlaywrightUnavailableException` becomes the program's `ImportError`.

**A kernel-enforced sandbox around the browser.** The navigation policy decides what a page
may ask for. `PlaywrightOptions.Sandbox` decides what the browser process could reach if it
were made to ask for something else: the driver is started from a thread confined by a
Landlock ruleset, so the driver and every browser it launches inherit it, and the host
process is never restricted. The grants are the system library paths, the driver, the
browsers directory, the temporary directory (where the driver puts each profile), `/dev/shm`,
and whatever the host adds; `AllowedTcpPorts` confines TCP connects on ABI 4+.
`PlaywrightSession.SandboxStatus` says what was actually enforced; `Required` refuses to start
unconfined. Two kernel rules shaped the code: a rule may only grant rights the ruleset handles
(`FileSystem.CORE` handles no sockets or FIFOs), and a rule on a regular file may not grant a
directory-only right — both are `EINVAL`, and the first version hit both. `/run` is not
granted (container secrets live there); `/proc` is, safely, because Landlock also scopes
ptrace and so a confined browser cannot read the host's `/proc/<pid>/environ`.

**Where the browser writes.** `PlaywrightOptions.TemporaryDirectory` becomes the driver's
`TMPDIR` (through the .NET package's internal driver-environment table, filled only while the
driver starts, so the host's environment is untouched) and, under the sandbox, replaces `/tmp`
in the grant. `PlaywrightScopeOptions.ProfileDirectory` makes a tenant's contexts persistent
contexts — a browser process each, over numbered profile folders, the lowest free one reused —
so its storage survives between runs and never sits in the shared browser. Options are copied
onto the persistent-context type by name, which refuses the one it has no slot for
(`StorageState`) instead of dropping it. A persistent context opens with a blank page, which is
closed so a new context looks like one.

Writing the port test found a bug upstream of us: the `Landlock` package's `AddPortRule` never
passed the port to the kernel, so every port rule allowed port 0 (fixed in
curiosity-ai/landlock-sharp#1).

**An installer that reports.** `PlaywrightBrowsers.InstallAsync(browsers, output)` streams the
driver's output line by line, and `GetInstallationsAsync` / `IsInstalledAsync` ask the driver
(`install --dry-run`) which build it would launch and whether it is on disk — after an upgrade
the previous build's folder is still there and is not the one that will run.

### What it found in the rest of the port

| Found | Was | Now |
|---|---|---|
| `open(path, 'rb')` on a file with any byte that is not valid UTF-8 | The file object held its content as a decoded `string`, so a binary read round-tripped through UTF-8: every invalid byte became U+FFFD and the length changed. A screenshot written and read back was not the screenshot. | `read`, `readline`, `readlines`, iteration, `seek(…, 2)` and `writelines` work on bytes when the mode is binary. Covered by `BinaryFileTests`, which uses a byte-backed filesystem — the string-backed one the other tests use could not have caught this |

That defect had been invisible to both corpora, which read and write text. It is the same
lesson `Computerwelt.AgentTests` keeps teaching: the failures live where the pieces meet.

### Sizes a page chooses, and the proxy's connections

Every value whose size a page or a server decides is held to `MaxTransferBytes`, through
`PlaywrightObject.Held`; `TransferCoverageTests` enumerates the members and fails on one it does not
know. Where the size can be known first the value is refused before the transfer: a string an
`evaluate` produces is measured in the page by a wrapper that runs the expression once
(`MeasuredScript`), markup before it is read, a response by its `Content-Length` or by what was
received (`ResponseSize`). The rest is measured on arrival, so it is in host memory once: objects and
arrays from `evaluate`, element text, compressed responses, `storage_state`.

The proxy's connections are bounded: `MaxConnectionsPerContext` (128), `MaxConnections` (2048) and
`ConnectionIdleTimeout` (ten minutes). Web workers and iframes count against no cap; the run's
deadline bounds them, or the host's sweep under `KeepContextsBetweenRuns`. Tested on Chromium only.

### Deliberately absent

| Absent | Why |
|---|---|
| `playwright.async_api` | The interpreter runs a program to completion synchronously; there is no event loop to await on. The import fails with a sentence saying so, rather than being missing |
| `page.on(...)`, `expect_event`, `wait_for_event` | Nothing can call into the VM while a script is blocked in it. The pull-based accessors the driver records — `console_messages()`, `requests()`, `page_errors()` — do the same job in a shape a synchronous interpreter can honour |
| `page.route(...)`, `context.route(...)` | Request filtering is the host's, and it is already installed; a script-installed handler would sit in front of it |
| `expose_function`, `expose_binding`, `add_locator_handler` | The same reason as events: they call back from the browser's thread |
| `launch_persistent_context`, `connect`, `connect_over_cdp` | A profile on the host's disk, and a browser the host did not launch |
| `expect.set_options(...)` | The driver holds that default in a process-wide static, so one script setting it would change another tenant's assertions. Per-call `timeout=` does the same job for one caller |
| Frames, workers, tracing, CDP | Not modelled. `page.frame_locator(selector)` covers reaching into an `iframe` |

### Three things the first round left open, and what closing them took

**A run-end hook.** A script that never called `p.stop()` and never used
`with sync_playwright()` left its contexts open until the session was disposed — one leaked
context per careless run, on a browser every tenant shares. `VirtualMachine.WhenRunCompleted`
now lets a library register work for the end of the run, and `PythonRunner.Run` calls it in a
`finally`, so it happens however the run ended: a clean finish, an uncaught exception, or a
limit reached with no program left to run anything. The Playwright library registers one
callback per run, which closes whatever that run still holds.

The hook is general and belongs to the Python half rather than to this package: a library
holding a handle, a lease or a connection has the same problem. A callback that throws is
swallowed, and this is the one place in the port where that is right — the program has ended
and its result is decided, so there is nobody left to report to, and a failure to hand a
resource back must not turn an orderly ending into a crash. `RunCompletionTests` covers all
five endings; `LifetimeTests` covers the browser case, and each of its three release tests
fails if the callback is not registered.

**`__call__`.** `VirtualMachine.Call` had no arm for it, so an object could not be made
callable in either language. It now follows the dunder — for a host object and for a
user-defined instance alike — which upstream does not do:
`.reference/monty/limitations/classes.md` lists `__call__` among the protocols a user
instance does not get, so this is an addition and lives in
`tests/monty-extensions/class__call.py`. It contradicts nothing upstream pins: an instance
whose class has no `__call__` is still not callable with the same message, which
`tests/monty-spec/class__type_errors.py` asserts.

The chain is followed in a bounded loop rather than by recursing back into `Call`. Two
objects whose `__call__` is the other would otherwise spend the host's stack on a shape the
program chose, which is a crash rather than an error a program can catch. When the chain ends
on something that is not callable the message names *that* — `'int' object is not callable`
for `__call__ = 3` — which is both CPython's answer and the rule the port already follows for
a non-callable `__contains__`.

`expect` stays a plain function despite this, but now for the reason that actually justifies
it: `expect.set_options` sets a process-wide static in the driver, so one tenant calling it
would change another's assertions.

**Regular expressions.** `get_by_text`, `filter(has_text=)`, `to_have_text`, `to_have_url`
and a dozen others are `str | Pattern` upstream, and the two mean different things — a string
matches loosely, case-insensitively and by substring; a pattern matches as written. Reading
only the string form would have silently turned one into the other. `Matcher` now reads
either, and `ReModule.PyPattern` exposes its compiled .NET form, so the translation from
Python's regular-expression syntax happens once, in the module that owns it, rather than
again here.

Two edges worth recording. A sequence mixing strings and patterns is refused by name, because
the driver has an overload for a sequence of each and none for a mixture — flattening it
would have picked one silently. And `to_have_attribute(name)` with no value asserts that the
attribute is *present*, which the driver cannot express directly, so it is sent as a pattern
matching any value; an absent attribute has no value to match and still fails.

### Still open

- **A callable protocol for the remaining dunders.** `__call__` is now dispatched;
  `__getitem__`, `__setitem__` and the arithmetic dunders on user classes are not, and
  upstream does not dispatch them either. Adding one is the same shape of work as this was.
- **A predicate where upstream accepts one.** `page.wait_for_url` and `page.frame` take
  `str | Pattern | Callable[[str], bool]`; the first two are read. A callable would have to
  run on the driver's thread while the interpreter is blocked, which is the same obstacle
  the event API hits.

## The Linux sandbox  (`src/Computerwelt.Unkernel/`, `src/Computerwelt.WebAssembly/`)

Upstream: [unkernel](https://github.com/pithings/unkernel), vendored at
`.reference/unkernel/` (commit `9734344`; `VENDORED.md` says what was kept). Its
`js/core/` is the specification for the host.

### Done

- [x] `Computerwelt.WebAssembly`: V8Sharp.Wasm (WACS) and V8Sharp's Liftoff IL compiler,
      without the JS wrappers and asm.js; per-thread execution context and frames (a kernel
      runs each task on its own thread).
- [x] Compiled code shared between instances of one module (`WasmSharedCode`): call sites
      and feedback per instance, direct callees installed before their caller. Found by
      two kernels booting at once: shared call sites called the other instance's functions,
      and a shared caller could call a callee still lazy in this instance.
- [x] `Kernel`: imports, the WASI subset, task switching on threads (JSPI in JS), exit, stop.
- [x] kwblk (`MemoryDisk`, `FileDisk`, `CowDisk`), kwvsock (connect, listen, credit flow
      control, orderly close and reset), kwtty on pipes (exec: stdin, stdout, stderr, exit
      status, signals, cwd, env, user, output cap, timeout).
- [x] kwtty sessions (`TtySessions.cs`, tty.ts spawnPty / attachPty / spawnSubprocess):
      `GuestPty` (size, TERM, write, read as a Stream or chunks, resize, signals, hangup,
      `TtyEnd`), `GuestSubprocess` (stdin written as it goes and closable, stdout and stderr
      streamed apart), the feature bits, start failures with stage and errno
      (ttyStartFailure), detachable sessions (DETACH, ATTACH, REPLAY: takeover by id).
      Under the sandbox's limits (timeout, output per stream: SIGKILL, then ETIMEDOUT /
      ENOBUFS); the token kills the program. `LinuxSandbox.OpenTerminalAsync`,
      `AttachTerminalAsync`, `SpawnAsync`. Keystroke echo 0.13 ms, a line through `cat`
      0.2 – 0.4 ms.
- [x] Snapshots (`Snapshot.cs`, `KernelSnapshots.cs`; snapshot.ts and kernel.ts): the
      wasm_snapshot_point handshake (park, copy the memory without free pages, seal the
      disks; `Stop`, `Commit` with its timeout, `Hold`, `DropCaches`), `KernelSnapshot`
      with upstream's KWSNAP1 encoding (checked both ways against the Node SDK with the
      same kernel: a Node snapshot restores here and re-encodes byte for byte, one of
      ours restores in Node), the restore's refusals (kernel build, CPUs, disks, devices)
      with upstream's messages, `KernelOptions.Restore` entering at kw_resume, the guest
      clock carried on, vsock connections reset, detachable terminals kept
      (`KernelSnapshot.Ttys`, `AttachTerminalAsync(TtySessionSnapshot)`). Fork:
      `Kernel.Fork`, `LinuxSandbox.Fork`/`ForkAsync`, `LinuxSandboxBuilder.FromSnapshot`;
      `MemoryDisk` and `CowDisk` freeze at a seal so each fork gets a `CowDisk` over the
      snapshot's disks. 17 MiB for the idle 256 MiB base shell, taken in about 50 ms;
      decode and restore to the first exec 125 – 170 ms against 320 – 475 ms for a boot
      (bench lock, with the code image); snapshot plus 3 forks to their first exec
      340 – 400 ms.
- [x] Host file systems (9p mounts; `NineP/`, `Mounts.cs`, `MountSnapshots.cs`; 9p.ts and
      mounts.ts): a 9P2000.L server on vsock port 564 over any `IFileSystem`, mounted by
      the guest's `kwbox 9p` with upstream's options (cache=readahead, metatimeout=1000,
      msize 128 KiB). `WithMount` (at boot, execs wait for it), `MountAsync` /
      `UnmountAsync` at run time, `Mount.Changed`, `Mount.Stats`, `MountException` codes.
      Read-only enforced in the server (EROFS). `FsLimits` reach the guest as EFBIG /
      ENOSPC / ENAMETOOLONG. Fids are invalidated (ESTALE) once their path is removed, so a
      kept fid cannot reach through a name swapped for a symlink. A mount survives a
      snapshot with its open files (upstream's `devices.vsock.mounts` JSON, the restore's
      refusals, the connections kept with `VsockDevice.Keep`, `VsockHost.Adopt`).
      `RealFileSystem` (host folder) and `ReadOnlyFileSystem` ported for it. A Bash
      session's own file system mounts, so guest and Bash share one VFS. 16 MB through
      the mount: read 130 – 210 MB/s, write 75 – 180 MB/s (bench lock).
- [x] Host commands (`Commands.cs`, `Kernel.Commands.cs`; commands.ts): host code the guest
      runs as programs, `/run/kw/bin/NAME` links made by `kwbox cmd sync` through kwtty, kwcmd's
      frames on vsock port 1020 (ARG/ENV/START, STDIN pulls, DATA/STDERR, EXIT with a status or a
      signal, ERROR for a name the host does not have). `KernelOptions.Commands`,
      `Kernel.AddCommandAsync`/`RemoveCommandAsync`, `HostCommandContext` (arguments, env, cwd,
      pid/uid/gid, tty flags and size, stdin on demand, stdout/stderr streams, cancellation when
      the guest process dies), a throw → `NAME: message` and exit 1, `HostCommandException`
      codes. The Bash bridge: `LinuxSandboxBuilder.WithBuiltin` (an `IBuiltin` or a delegate),
      `WithBuiltins`, `WithExtension`, `WithoutBuiltin`, `WithCommand`; `LinuxSandbox.AddBuiltinAsync`,
      `AddCommandAsync`, `RemoveCommandAsync`; `HostCommands.FromBuiltin`. A builtin runs with a
      `BuiltinContext` per guest process: the guest's own files as that process sees them and
      its cwd unchanged; stdin read whole (none on a terminal); the sandbox's limits (timeout
      124; `MaxOutputBytes` on stdin, stdout and stderr fails the command with a message).
      Commands carry into a fork and are re-linked by a restore's builder.
- [x] The guest file system (`GuestFileSystem.cs`; no upstream counterpart), the default for
      `HostCommandContext.FileSystem` and a builtin's `FileSystem`: the root stays in guest memory
      and a kwwasi process (guest/src/kwwasi.c, vsock 1021, protocol 3) serves the command's
      calls as the invoking process. A root control server per kernel checks `/proc/PID/exe` is
      kwbox and reads the fs uid/gid, umask, root and mount namespace; the server is `nsenter -t
      PID -m -r -F -S UID -G GID kwwasi` (no supplementary groups), checked after it connects;
      the connection is matched by a token in its environment. Idle servers kept by identity (4
      per identity, 16 in all). A pid claimed by two live connections gets no server, and a
      running one is revoked. The residual (a forged claim procfs cannot disprove) is accepted:
      a sandbox serves one agent, so its guest users do not distrust each other. Every `IFileSystem` call and `IRandomAccessFileSystem`; chmod by a
      helper (`chmod` under the same nsenter). No cache drop: writes go through the guest kernel.
      Costs (code image, bench lock, warm): a command with no file access 1.2 - 1.4 ms, one that
      reads a small file 2.1 - 4.1 ms, writes one 2.9 - 3.2 ms; 16 MiB read + write 470 - 600
      MB/s; 100 small files 123 ms (host root: 10 - 19 ms); boot as without commands.
- [x] The root on a host file system (`GuestRoot.cs`; no upstream counterpart):
      `KernelOptions.RootFileSystem`, `LinuxSandboxBuilder.WithRootFileSystem` (opt-in: a builtin
      no longer turns it on), `LinuxSandbox.RootFileSystem`, `Kernel.DropGuestCachesAsync`. A
      command's file system is the root and the mounts on the host (`GuestMountView`); a command
      that wrote drops the guest's caches before its process exits (7 - 10 ms). Seeded from the
      initramfs (cpio newc), served over 9p (files owned by root), pivoted into as the base's
      /init does for a distro; /dev, /proc, /sys, /run stay guest-only. Through snapshots as a
      mount, with a copy of its files carried by the in-process snapshot for restores and forks.
      Costs (code image, bench lock): boot 150 → 290 – 350 ms, a program start 0.5 → 1.3 ms,
      16 MiB to /tmp 1.6 GB/s → 125 – 270 MB/s, small-file create/read/remove about 10× slower
      than tmpfs; a trivial host command 1 → 3.7 ms a call.
- [x] `LinuxSandbox` / `LinuxSandboxBuilder`: `ExecAsync` → `ExecResult` under
      `ExecutionLimits` (124 on timeout, 127 not found, truncation flagged),
      `ImportAsync`/`ExportAsync` over `IFileSystem`, `BashBuilder.WithLinux`.
- [x] The kernel in the package: `build/build-kernel.sh` (upstream's `kernel/build.sh`:
      toolchain, kernel, datadisk, base; UP only), and the MSBuild embedding (built kernel,
      else the committed kernel/unkernel.wasm, SHA-256 checked). The from-source build runs on
      a developer machine and its bundle is committed; no pipeline builds the kernel.

### Re-vendored to `9734344` (pithings/unkernel, 143 commits on `60e46a0`'s upstream)

Upstream moved on at [pithings/unkernel](https://github.com/pithings/unkernel); the
`curiosity-ai/unkernel` fork is behind it. Linux v7.4 (was v7.3.8), KW_ABI_VERSION 10 (11
with our patch), x86-64 programs beside arm64 ones, kwwasi protocol 12.

`kernel/unkernel.wasm` is built from it, with four of our patches (`kernel/README.md`); three are
superseded upstream (the larger op arena, the wider block table, scalar FP in vector registers).

Ported to the host:

- [x] `CpusThatFit`, measured again: kwemu's state is 9 MiB a CPU by default (it was 48), so a CPU is counted
      as 12 MiB (its cache + 3) past the 48 MiB the first needs. Booted and run at each boundary: 48 / 60 / 72 /
      84 MiB with 1 / 2 / 3 / 4 CPUs, 228 MiB with 16; with `CodeCacheMiB` 24, 63 / 90 / 117 / 144 / 468 MiB.
- [x] `cdfbc80` `d5947d1` `f14505e` `b09f162` the code caches' size: `KernelOptions.CodeCacheMiB` /
      `WithCodeCache` (`kw.cache=`, 9 to 24 MiB a CPU), and the boot's memory check counts it.
- [x] `c509229` the secondary CPUs instantiated during the boot (`PrestartCpus`), as many as the
      command line lets the kernel start (`nosmp`, `maxcpus=`, `nr_cpus=`).
- [x] `ae628c3` a snapshot point that host queues keep busy is asked for again by the kernel
      (ten times, 10 ms apart), instead of by `LinuxSandbox` after the fact.
- [x] `0a77c9b` a mount waits for a snapshot in progress, and a snapshot is refused while a mount is.
- [x] `8de8ee5` boot mounts inside other mounts are mounted after them, whatever their order.
- [x] `a3e2f1f` a 9p create keeps O_APPEND: writes go to the file's end on the host.
- [x] `b078c0f` TCP keepalives and zero-window probes are answered.
- [x] `9ef069f` (the host's part) an attach tells how much of its output is replay (`GuestPty.ReplayBytes`).
- [x] `4b9faa3` the documentation ranges 192.0.2.0/24 and 203.0.113.0/24 are `Denied`; the rest of upstream's
      list already was denied or private. Not 198.51.100.0/24: `NetRoutes` gives its addresses to routed names.
- [x] `91567d7` `e4155be` (the wire format alone) kwwasi's START at version 12. WASI programs themselves do
      not run here: the host uses kwwasi only as its file server.
- [x] `6a1d57d` the imports `wasm_sync_begin` / `wasm_sync_end`, which the kernel now has; nothing here
      waits on a guest sync (disks take writes synchronously).
- [x] `9cf4f18` (one behaviour) a virtio-gpu transfer in a converted format is black past its backing.

Arrive with the rebuilt kernel, nothing to port: every `kernel:`, `kwemu:`, `a64:`, `a64/jit:`, `jit:`,
`jitcore:`, `x64 jit:`, `smp:`, `guest:` and `kwtest:` commit (`a07e870` x86-64, `1239788` v7.4, `e38d275`
FP16, off unless `kw.isa=+fp16`, `954fb7e` busybox r35 among them).

Not applicable:

- Already so here: `00fc8eb` (`KernelSnapshot.ForkDisks`), `1a240f4` an offline backend (a network with no allowed
  hosts), `4088b53` file transfer helpers (`IFileSystem` import and export), `c9b4a84` `fbfe227` `f14432f` `e4ac8d8`
  `ca031c2` `20964c9` `41c0da8` `12893dd` (JavaScript's allocations, views and async writes).
- Features this host does not have: WASI programs (`wasi:`), the browser page, its workers and its WebGL/WebGPU
  renderers (`web:`, `gl:`, `vk:`, `d5006d3`, `982f296`, `56e03f9`, `9ed4458`, `9869d86`, `2fb4987`, `d2489fc`), camera and
  VA-API (`daab3ee`, `04ee0ec`), Tailscale (`73f66ae`), Wine (`242405b`), `vm.fetch()` (`6e96290`, `0e50c3d`, `dcefafe`,
  `201a834`), the guest WebSocket client (`c0475a8`), split HTTP images (`82f377e`), the Node CLI
  (`d5a8075`, `b5bf4ab`), two machines writing one `FileDisk` after a restore (`f529533`: a writable
  `FileDisk` is refused in a snapshot).

Measured against the kernel before (each with its own host code and code images, 4 vCPU, other load on the
machine at times; medians, ms unless said):

| | before | now |
|---|---|---|
| first boot to first exec | 729 | 703 |
| shell loop 20k | 2141 | 1914 |
| seq\|sort\|md5sum 100k | 3850 | 3320 |
| gzip 4 MB | 435 | 393 |
| stdin 16 MB | 608 | 483 |
| fork+exec 50x (21 runs) | 40 | 44 |
| sha256 20 MB (14 to 18 runs) | 1165 | 1038 |
| `dotnet build`, no-op, 4 CPUs (3 runs) | 34.1 s (30.9 to 35.7) | 37.5 s (33.4 to 39.6) |
| `dotnet build`, edit, 4 CPUs (3 runs) | 39.5 s (38.8 to 41.1) | 34.2 s (30.1 to 35.3) |

So the three patches upstream superseded are not missed in a `dotnet build` beyond its noise (three runs
each cannot tell the no-op rows apart); fork+exec is about a tenth slower.

Left:

- [ ] fork+exec: where the 10 % went (not looked into).
- [x] `ImageContentOnDiskTests.A_built_image_holds_its_tree_in_memory_not_its_bytes` failed by what else the
      process held: it measured the whole heap, so its own 64 MiB array (when it ran first) and what earlier tests'
      machines released seconds later both counted. It now counts the arrays the image and its store reach. The test
      was wrong, not the store: an image on disk holds about 1 MiB.
- [ ] `294f213` batching fragmented kwblk reads and writes (speed only).
- [ ] Snapshot encoding version 2 (disk overlays inside the file): refused by version, with a message.
- [ ] x86-64 programs run by the bundled kernel: nothing here tests them with a real x86-64 image, and
      `Computerwelt.Containers` still pulls `linux/arm64` only.

### Re-vendored to `60e46a0` (upstream PR #1, twelve commits on `8d0d14a`)

The committed `kernel/unkernel.wasm` (and the code images built from it) predates this: it
was built from `8d0d14a`, and its pinned SHA-256 is unchanged. The kwemu, guest and kernel
commits below arrive only when `build/build-kernel.sh` (then `build/build-image.sh`) is
run again. `build/kernel-patches/` still applies: `kwemu-larger-op-arena.patch` was
regenerated for one moved context line (`abi_version` is 7 now), with the same change;
`kwemu-keep-jit-across-restore.patch` applies as it was (offset only).

- [x] `9ee2bda` mounts `inodes: "path"` (#164): nothing to add to `MountOptions`, because
      this host has only that mode: an `IFileSystem` has no inode numbers, so qid.path has
      always been the hash of the path, and a restore has always reopened files by path
      alone. What changed: each saved mount now carries `inodes: "path"` in upstream's
      JSON, as mounts.ts writes it for such an export (read back leniently: a mount without
      it is a snapshot of this host from before, numbered the same way; any other value is
      malformed), and a restore onto a copy of the tree is tested (a 9p session restored
      onto another file system keeps its inode numbers; a guest process whose current
      directory is on the mount goes on in a machine restored with a copy). Not
      detectable: a snapshot of the Node host with its default (`backend`) numbering
      restored here gives the guest new inode numbers, so its directories answer ESTALE.
- Not applicable: `88d94a0` FCVT from half inline (#318), `ca24925` page-straddling
      vector loads (#319), `c62cd44` TBI0 branch targets and the `kw_run` entry pc (#316,
      KW_ABI_VERSION 7): kwemu, in the kernel. The host protocol is unchanged: the straddling
      loads call `Cpu.jitLoadSplit` through `env.table`, which `JitHost` already offers
      (caps bit 4), and the new SIMD ops (`i32x4.extend_{low,high}_i16x8_u`) are ones the
      engine compiles already. This host does not check KW_ABI_VERSION.
- Not applicable: `8c60aa6` mkfs.erofs at exit with `-Efragments` (a guest build tool's
      patch), and the pins it brought (busybox-static r32, erofs-utils from GitHub, the ext4
      size guess): the kernel build.
- Not applicable: `8f60041` small console chunks copied into blocks in the output
      backlog (#315): `KernelConsole` keeps no backlog; output goes to `Output` handlers
      as it comes.
- Not applicable: `5e3c87b` `HttpBase` cache turns (#271): browser HTTP-cache
      behaviour of HTTP disks, which this host does not have (no `HttpBase`).
- Not applicable: `6bddc48` FileDisk flushes off the kernel's thread (#236) and its
      revert `3eabe4d`: no net change.
- Not applicable: `82fd4ee` Node 24.20 (#324), `999a157` wterm's WebGL renderer (#326),
      `60e46a0` Hex in the web page's Tools: Node and browser only (`web/` is not vendored).

### kwtty: left

- [ ] CONNECT (connectGuest: a raw stream to a TCP port on the guest's loopback) and the
      default-user probe of distro images (watchDefaultUser): the base shell is root's.
- [ ] `ExecAsync` keeps its own tuned path rather than being built on `GuestSubprocess`.
- [x] A path with a percent-encoded unreserved character is accepted and forwarded as written (it was refused with 400): apt
      asks for every Debian package whose version has a `~` as `%7e`. Path rules compare the path as written, so
      `/%61dmin` passes a rule for `/admin`: decided by the owner, who does not count it as a threat here. Encoded slashes,
      backslashes and NUL, and plain dot segments (`..;` too), stay refused. Verified: `CanonicalPathTests`, `HttpInterceptionTests`; apt in Debian downloading a `~` package.
- [ ] An interactive terminal in `Computerwelt.Cli` (it does not host the Linux sandbox yet).

### Mounts: left

- [ ] Requests of one connection run one at a time (9p.ts runs 16 behind a path gate);
      fids are found by path only (an `IFileSystem` has no inode numbers, so 9p.ts's
      lookup by directory identity has nothing to key on, and a restore takes a file at
      the same path as the same file: upstream's `inodes: "path"`, always).
- [ ] An open file is a path: once the guest unlinks or replaces its name, its reads and
      writes answer ESTALE (upstream's MemoryFs keeps the orphaned node).
- [ ] Owners are not kept (uid/gid 1000, chown accepted and ignored, as nodeFs); hard
      links EPERM; xattrs and device nodes EOPNOTSUPP; access times not settable.
- [ ] The object-tree shorthand of `mounts` (a plain object as a MemoryFs) is not
      ported: give an `InMemoryFileSystem`. `MemoryFs.onChange` (host-side changes) has no
      `IFileSystem` counterpart; `Mount.Changed` reports the guest's changes.
- [ ] Worker mode (a mount served on the owner while the worker holds the kernel) does
      not exist here: the server runs in the kernel's process, as inline mode.
- [ ] `OverlayFileSystem` and `MountableFileSystem` are not ported yet (Phase 3), so
      they cannot be mounted.
- [ ] A shared writable `mmap` of a file on a mount fails with EINVAL: kw9p mounts with
      `cache=readahead`, and Linux's 9p allows it only with a write-back cache, which
      upstream's metatimeout patch refuses to combine with (a refresh could truncate pages
      still to be written). .NET's apphost step maps its output this way, so `dotnet build`
      in a mounted repository needs `-p:UseAppHost=false`. Needs an upstream kw9p mode
      (`cache=mmap`, without metatimeout) for the mounts that ask for it, and a kernel rebuild.

### Host commands: left

- [ ] A builtin's stdin is read whole before it runs (a Bash builtin takes it whole), so a host
      command whose stdin is a pipe that never ends waits for it (redirect `</dev/null`); on a
      terminal it gets none. The low-level `HostCommand` reads on demand, as upstream.
- [ ] A builtin has no shell hooks (`xargs`, `find -exec`, `timeout CMD` fail, saying so): there
      is no shell on the host side to run the inner command in.
- [ ] No `WithCommandResolver` counterpart: the guest needs every name as a link, so the names
      must be enumerable before a guest process can run one.
- [ ] Upstream's `string`/`Uint8Array` return shorthand (written to stdout) is not ported: a
      handler writes to `Stdout` and returns a status.
- [ ] `SpawnAsync`/`SpawnPtyAsync` do not wait for the boot commands (nor for the boot mounts);
      `ExecAsync`/`RunAsync` and the sandbox's `StartAsync` do.
- [ ] Host root: the copy a snapshot carries is in-process only (not in the KWSNAP1 encoding),
      so a decoded snapshot needs the root given; it is taken at the snapshot point while a host
      command may still be writing through its view (that command's connection is reset in the
      restored machine anyway). Hard links, device nodes, FIFOs and sockets cannot be made in it.
      Every program is loaded over 9p (about 1 ms more per exec); a writable overlay over a
      read-only image (`OverlayFileSystem`, not ported) would let the image's pages be shared.
- [ ] Host root: dropping the guest's caches after a writing command is global (`drop_caches`),
      not per file: kw9p's metatimeout is compiled in, and 9P2000.L has no server-to-client
      invalidation. (The default guest file system needs none.)
- [ ] Guest file system: supplementary groups are not carried (busybox has no tool that sets an
      arbitrary group list; `su`/kwtty's USER would take /etc/group's, which can be more), nor
      capabilities beyond the uid, nor a user namespace: less access, never more. kwwasi's stat
      has no owner (`Uid`/`Gid` read 0) and there is no statfs (`GetUsage` is zero). chmod costs
      a guest process per call. One request at a time per server, so 100 small files cost about
      5 round trips each (pipelining the requests of one call would cut it). A chrooted process
      gets a server only when its root has `/usr/lib/kw/kwwasi` and `/dev/null`. The pid in
      kwcmd's START stays a claim: the two-claims check closes it in practice, not in principle
      (a kernel-side proof would need the vsock port of the process's socket, which no procfs
      file gives).

### Snapshots: left

- [ ] Other devices (sound, camera, ...): `KernelSnapshot.Devices` keeps what a
      snapshot of another host had, and the device check refuses a mismatch; vsock, the
      network (its MAC, as upstream), the display and input save and restore state here.
- [x] SMP snapshots (the CPU count recorded, a restore needs as many, forks take the
      snapshot's) and wasm64 ones (the memory type recorded and checked).
- [ ] A writable `FileDisk` in a snapshot (upstream keeps its generation in a
      `<image>.kwsnap` sidecar file); refused here. A read-only one's stamp has the mtime
      in 100 ns units, so it does not match a stamp the Node host made for the same file.
- [x] Memory pages shared between forks: a restore maps the snapshot's memory copy-on-write
      (written once into a template region), and copies again only what instantiation
      wrote below the kernel image's end.
- [ ] With `Stop`, the kernel stack unwinds at the snapshot point instead of answering 0
      and ending at the next suspension point: nothing at all runs after the copy.
- [x] Host-side bounds against an untrusted kernel and snapshot (`HostBoundsTests`, `NinePTests`,
      `JitCodeCacheTests`): 9p fids per session (16384, then EMFILE) and connections waiting to
      attach (64, the oldest reset; 30 s to attach); export names `fsN-<128 random bits>`; Vulkan
      streams (8); kernel stack threads per kernel (16384, then a fatal exit); the JIT code cache
      (64 MiB of modules, LRU, unvalidated first); 64 MiB queued for a guest per vsock connection
      (then a reset; stdin writers pace themselves at 8 MiB); poll_oneoff and vsock_send sizes checked
      against memory first; snapshot sizes checked before allocating, only `SnapshotException` escapes.
- [ ] The attach name still reaches the guest in kw9p's argv, readable in `/proc/PID/cmdline` by any
      guest user for the moment between kw9p's start and its mount(2). Closing that needs kw9p to
      read the name from stdin or an fd (a guest change); a hijack makes root's mount fail (EBUSY),
      which removes the export.

### Measured  (`bench/Computerwelt.Unkernel.Benchmarks/compare.sh`, 4 vCPU, ms)

The same workloads through this host (with the code image, below) and through unkernel's
own Node SDK (V8, Node 24 with `--experimental-wasm-jspi`), with and without kwemu's JIT
(`--no-jit`), third round, one session under the bench lock, nothing else running
(2026-12-10, after the JIT-capabilities and exec-latency rounds, with terminals, snapshots,
the network and mounts merged):

| workload | C# (kwemu JIT) | C# `--no-jit` | node (kwemu JIT) | node `--no-jit` |
|---|---|---|---|---|
| boot to first exec, first kernel in the process | 470 | 481 | 188 | 188 |
| boot to first exec, later kernels | 146 | 152 | 142 | 142 |
| `exec true` (latency) | 2.0 | 1.8 | 1.1 | 1.1 |
| shell loop, 20k iterations | 2,054 | 3,454 | 871 | 2,195 |
| 50 × fork+exec `/bin/true` | 41 | 42 | 16 | 15 |
| `seq 1 100000 \| sort -r \| md5sum` | 3,504 | 8,680 | 1,742 | 4,318 |
| gzip -1, 4 MB | 329 | 2,239 | 218 | 1,161 |
| 16 MB out of the guest | 681 | 4,237 | 509 | 1,927 |
| 16 MB into the guest | 510 | 3,409 | 394 | 1,749 |

The previous session (the JIT agent's, under load): first boot 479 / 484, later boots
290 / 149, `exec true` 2.1 / 1.7, shell loop 2,070 / 3,284, fork+exec 43 / 28, seq
3,532 / 8,837, gzip 334 / 2,236, out 756 / 4,062, in 513 / 3,527.

The session before the JIT-capabilities round (SIMD, tail calls and chaining off): shell
loop 2,469, seq 4,575, gzip 824, out 762, in 597 with the JIT (Node 934 / 1,852 / 227 /
529 / 402).

Before the exec-latency work, from the previous clean session: boot 756 / 619 and
446 / 316, `exec true` 8.2 / 9, fork+exec 171 / 74 (Node: 182 / 195, 145 / 148, 1.1 / 1.3,
16 / 15). Node's first boot measured 182 there and 354 in the loaded session.

Without kwemu's JIT the kernel runs 1.5 – 2.1× slower than on V8; with it, 1.3 – 2.2× on
the throughput rows (kwemu's JIT gives V8 2.3×, this host 1.6×, on the shell loop; on
gzip V8 5.4×, this host 6.7×). The
first boot is 4× V8's (it was 16 – 25× before the code image: 4,787 / 4,234); exec and
fork+exec were 5 – 10× and are now 1.6 – 2× (see "Exec and fork latency"). Before the round of compiled-code work below the throughput rows
were 4,143 / 11,579 / 3,713 (shell loop, seq, gzip, `--no-jit`) and kwemu's JIT gave
nothing (shell loop 5,850 with it).

### Not at parity yet: where the remaining gap is

- [ ] Per JIT block entry (shell loop, steady state, chaining on): about 39 % of the
      samples in block roots are their entry, before the first instruction of the guest
      block: the thread-static read of the frames (`__tls_get_addr`), the frame push and
      native-stack check, the memory's base and length, ~20 guest registers loaded from
      the register file, and the `br_table` dispatch. Then `CallIndirect*` 7 %
      (megamorphic, into another instance), `kw_run` 5 %, the delegate thunk 1 %.
      kwemu's blocks are about 10,000 wasm instructions, so most are split into regions,
      which copy the live guest registers each way (10 % of the time).
- [ ] Without the JIT, `kw_run` (kwemu's interpreter dispatch) is the hottest function
      and runs 1.5 – 2.1× V8's time; its image code calls property getters of the
      engine out of line and reads field offsets through indirection cells (ReadyToRun,
      no cross-assembly inlining) until it tiers up.
- [x] First boot 4.8 s → 0.75 s: the code image (`KernelImage`, below).
- [ ] First boot, the rest (0.75 s vs 0.18 s): decode 50 ms, instantiate 90 ms, then the
      boot itself, in ReadyToRun code (no cross-assembly inlining until a method is hot
      enough for tier 1) and in the functions the training did not reach.
- [x] Exec and fork latency 8 – 9 ms → 2.1 ms (Node 1.2 – 1.3), fork+exec 74 – 171 →
      31 – 37 ms (Node 15 – 18): see "Exec and fork latency" below.
- [ ] Exec and fork latency, the rest: guest CPU in kernel code (kw_run and the exec
      path), the first exec after a boot (12 – 37 ms: RyuJIT tier-1 promotions and
      tier-ups still compiling), kwemu block compiles decoded and instantiated on the
      kernel's thread (`JitHost`, about 1.3 – 2 ms per new process with the JIT on).
- [x] kwemu's SIMD, tail-call and chaining capabilities: on by default (below).

### Compiled code: what RyuJIT gets, and what it costs

- **MinOpts.** RyuJIT compiles a method over its limits (60000 bytes of IL, 20000
  instructions, 2000 basic blocks or locals, 8000 local references; release builds ignore
  `DOTNET_JITMinOpts*`) without optimizing it. Large functions are split into region
  methods (`LiftoffCompiler.Outlining.cs`); `ILStats` measures every emitted method the
  way RyuJIT counts, and a function with a method over a limit is compiled again with a
  smaller budget and inlining limit. Check with `DOTNET_JitDisasmSummary=1`. Still over:
  the roots of wasm functions 15790 and 15803 (cold) and some kwemu blocks' roots, where a
  smaller budget makes the root bigger (each region call copies its locals).
- **Region calls copy only live locals.** A liveness pass over the block structure
  decides per local whether a region needs it in, out, both or neither (LLVM reuses wasm
  locals for unrelated values). kw_run's hottest region copied 45 locals each way, now 1.
  The planner no longer moves most of a method into one region (a kwemu module's loop
  body, called per iteration).
- **kwemu's blocks** compile on a background thread (`JitHost`, the stub stands in until
  the code is installed: a RyuJIT compile of one is 10 – 20 ms, which on the kernel's
  thread cost more than the blocks saved). Their register loads share one bounds check
  (checks implied by an earlier one on every path are elided), frames are not zeroed, the
  native stack check is a compare with a per-thread limit, and the megamorphic
  call_indirect into them skips the type lookup once a target was checked.
- **A block's regions compile on the background thread too.** RyuJIT compiles a
  DynamicMethod at its first call, so the regions of a background-compiled block were
  compiled on the kernel's thread when it first ran. The compiler emits a warmer
  (`WasmCode.RegionWarmer`) that calls each region once with no frames (a region given
  none returns at once); the background compile runs it before installing the code.
- **No feedback or tier-up in a module with one function.** A kwemu block module has
  nothing to inline but itself; its tier-up recompiled the same code synchronously on
  the kernel's thread (with chaining on, first run of the shell loop 3,870 → 2,790 ms).
  A tier-up with no site that saw a same-instance target is skipped.
- **call_indirect across instances compares canonical types.** kwemu's identical block
  types are distinct `DefType` objects, so remembering the last matched one thrashed (8 M
  slow-path calls per shell-loop run with chaining on). The fast path and the side array
  compare `DefType.Canonical`, the interned iso-recursive type (`TypeCanonicalizer`): one
  reference compare, as the 32-bit hash it replaced was, measured the same (3.9 – 4.0 ns
  per megamorphic call either way). The hash had been the type identity, and it is a
  31x + value sum: two signatures with equal hashes forged a funcref from an i31.
- **Engine hardening (a review of the engine as a sandbox for guest-generated modules).**
  Block nesting is bounded (`BinaryModuleParser.MaxControlNesting`, 4096; the kernel's
  deepest is 407) and every recursive walk of the instruction tree checks the native
  stack, so a deep body is a `FormatException` or an `InsufficientExecutionStackException`,
  not a process abort; supertype chains are at most 63 deep and declared before their
  subtypes; typed imports (tables, globals, functions, tags) compare canonical types, and
  every import is checked when the embedder resolves imports itself too (a guest JIT
  module's declared memory minimum elides bounds checks); atomic.wait sleeps in 20 ms
  slices polling the engine's interrupts and the context's cancellation, and drops empty
  wait slots; `RuntimeAttributes.MaxHeapBytes` (4 GiB) bounds GC objects at their real
  size (a field is a 24-byte `Value`), tables and module-defined memories; the switch
  runtime's operand stack is bounds-checked and it refuses memory64; a released function's
  entry traps, inline caches included. Left: GC objects pay a finalizer each (their charge
  comes back when collected), and a failed instantiation keeps its tables' and memories'
  charges.
- **Left, per block entry**: see "Not at parity yet". Ideas: pass the frames to direct
  callees instead of a thread-static read; make the megamorphic cross-instance call
  cheaper (no feedback stores once a site is megamorphic); keep hot dispatch inline by
  profile (count region entries in the first tier, plan the tier-up around them).
- **Tiered code** waited for the call-counting delay, which restarts whenever a method is
  first called, so hot kernel code stayed at Tier0 through a boot (`exec true` 8 – 10 ms,
  fork+exec 115 – 150 ms). The engine's package sets the application's
  `System.Runtime.TieredCompilation.CallCountingDelayMs` to 0 (`buildTransitive/`; the
  benchmark and the tests import it), which also took the first boot from 5.6 to 4.8 s.

### Exec and fork latency

Measured with a harness that boots once and times `exec true` and 50 × fork+exec in a
loop (`perf` with `DOTNET_PerfMapEnabled=1`, `KernelStats`), under the bench lock:

- **Tier-ups compiled on the kernel's thread.** The second exec after a boot took about
  100 ms: a function crossing its tiering budget was recompiled with inlining (IL, then
  RyuJIT's fully optimized compile of the `DynamicMethod` on its first call) in the
  middle of the guest's work, and more did on later execs. Tier-ups now compile on their
  own background thread (`WasmBackgroundCompiler.TierUps`; the inlining plan is taken on
  the caller's thread, the methods are JIT-compiled with `PrepareMethod` before they are
  installed; `wasm_sync_tier_up` restores the old behaviour). `exec true` 10 → 4 ms.
- **A thread per kernel stack.** A fork starts a stack, an exec and an exit end some: a
  thread start cost about 170 us and each new thread's execution context about 300 KB
  (the frames arrays). Ended stacks' threads now wait for the next stack (up to 8 kept,
  their execution context reused once its call stack is empty). fork+exec 64 – 70 → 41 –
  46 ms, `exec true` 3.1 – 3.5 → 2.4 – 2.8 ms (harness, steady state).
- **The handoff.** About 17 switches per `exec true`. Waking the next stack with a
  `Monitor.Pulse` under the switch lock, while the woken thread is pinned to the waker's
  CPU, made the wakee preempt the waker and spin on the lock. Stacks now wake through an
  eventfd (`ThreadGate`, a `Monitor` elsewhere or with `UNKERNEL_EVENTFD=0`), outside the
  lock: median 3.0 → 2.5 ms per exec, 38.5 → 34.8 ms per fork+exec. Pinning still wins
  with it (3.1 vs 3.8 ms, 44 vs 56 ms with pinning off).
- **kwtty's connect retry.** Upstream's host retries a refused kwtty connect when the
  guest's server knocks (a request to a port nothing listens on); the host now does too
  (`Vsock.OnKnock`). The bundled kernel's kwtty does not knock yet, so a boot still waits
  on the 100 ms retries, like Node's.
- **Left:** most of the kernel thread is now wasm (kw_run and the kernel's exec path),
  which runs 2 – 3× slower than on V8; RyuJIT's background thread keeps promoting the
  ReadyToRun image's methods to tier 1 for thousands of execs after a boot (about 20 %
  of samples); a guest sleep under 1 ms becomes a re-poll (`ManualResetEventSlim` waits
  in whole milliseconds, as `setTimeout` does).

### Where the I/O rows' time goes

Measured with `UNKERNEL_BENCH_STATS=1` (switches, idle waits, wake-up time, process CPU per
workload) and `perf` with `DOTNET_PerfMapEnabled=1`, `--no-jit`:

- **The kernel never waits for the host.** In every I/O row the kernel's thread is busy
  the whole time (idle waits: 0 to 0.6 ms per run); process CPU is at or above wall time.
  The gap to Node is guest CPU. In `stdout 16 MB` about half of the kernel thread's
  samples are one function, kwemu's interpreter loop, which RyuJIT compiles with MinOpts
  (it is over its size limits), and 5 % more are calls to `StackGuard.HasPendingInterrupts`
  that MinOpts does not inline. (Both fixed since: see "Compiled code" above.)
- **Task switches** (25k for 16 MB out, 7.5k in, 17 per `exec true`) cost 20 to 50 us of
  wake-up each when the woken thread lands on an idle CPU. A switch now pins the thread it
  resumes to the CPU it frees (`KernelAffinity`): wake-up time 450 → 200 ms for 16 MB out,
  180 → 60 ms in. Spinning instead of sleeping was tried and lost (it takes the CPU the
  running stack needs).
- **Host imports** (`Value[]` per call through `CallWithValues`) and vsock packets are
  under 2 % of the kernel thread. Output now collects in chunks rather than a doubling
  `MemoryStream`, and payloads are not copied again on receipt: 131 → 83 MiB allocated
  for 16 MB out.
- **Tiered code and exec latency:** with the Tier0-first code space, `exec true` and
  fork+exec measured 8 – 10 and 120 – 150 ms (6 – 7 and 80 – 100 before it): the
  call-counting delay kept hot kernel code at Tier0. Fixed by the package's
  `CallCountingDelayMs=0` (above).

### Caching compiled code

What a kernel costs before it runs, and what is reused (`--rounds 3`, ms):

| | before | now: first kernel | now: later kernels |
|---|---|---|---|
| decode the module (WACS) | 0.8 – 1.3 s per kernel | 50 – 90 ms, once per process | none: shared |
| instantiate | 0.25 – 1.6 s | 80 – 130 ms | 20 – 30 ms |
| boot to first exec | 9.3 s, then 1.5 – 2.3 s | 4.2 – 4.9 s | 0.34 – 0.6 s |
| heap after boot, besides guest memory | about 290 MB per kernel | about 80 MB | |

- **Decode once, link lazily.** `KernelModule` decodes with
  `BinaryModuleParser.ParseWasm(bytes, lazyFunctionBodies: true)`: the function bodies
  stay undecoded, an instance decodes a body when it uses it and links it (for the
  interpreter) on its first interpreted call. The decoded module is then not changed by
  instantiation, so every kernel shares it. The IL tier compiles from the wire bytes, so
  with it a kernel links nothing (no function bails out) and the interpreter's millions
  of instruction objects are never made.
- **Tier0 first.** A `DynamicMethod` is compiled fully optimized on its first call;
  compiled functions that serve every instance (`WasmSharedCode.TieredJit`) are emitted
  instead as static methods of a dynamic assembly (`WasmCodeSpace`), which RyuJIT tiers:
  Tier0 first, optimized in the background when hot, OSR for hot loops. That took the
  JIT of the first boot from about 7 s to 2.5 s with the same steady-state speed. Their
  `WasmILGenerator` caches metadata tokens (the runtime's generator resolves one per
  emit, which cost seconds), and a background thread JIT-compiles each method as its
  type is created. Code of one instance (tier-ups, instance-specific constants) stays a
  `DynamicMethod`, so those types are only ever made once per module.
- **Left in the first boot:** IL generation (about 1.2 s), Tier0 JIT on the boot thread
  of what the background thread has not reached (about 1 s), `TypeBuilder.CreateType`
  (about 0.2 ms per function, 0.75 s), and the guest's own work.
- **Across processes: the code image** (`WasmCodeImage`, `KernelImage`,
  `build/build-image.sh`). The image builder boots the kernel twice (kwemu's JIT on and
  off) through `KernelImage.DefaultTraining`, then compiles the 3,880 functions those
  compiled (4,094 with what compile-ahead adds) into a `PersistedAssemblyBuilder`, with a
  manifest of each function's method, constants (floats, call sites, default values:
  every function of this kernel's had only those), direct callees and feedback sites.
  crossgen2 compiles it to machine code; the package carries it (44 MB, 24 MB of the
  compressed package with the kernel). A kernel of that module installs a function from
  it on the first call, as code another instance compiled. Building it takes about 20 s.

  | first kernel, boot to first exec | ms |
  |---|---|
  | no image | 4,800 |
  | IL image (no machine code) | 3,400 |
  | ReadyToRun image | 1,250 |
  | ReadyToRun image, TieredPGO off | 760 (620 `--no-jit`) |

  TieredPGO is off for applications of the package (`buildTransitive/`): with it, a hot
  ReadyToRun method is recompiled with instrumentation first, and a function that loops
  for long from one call stays there (gzip 4 MB settled at 1.55 s, not 0.9 s).
  Functions compiled at run time call image functions directly only when the image is
  the one its name binds to (`WasmCodeSpace.CanCallDirectly`): a test loads a second
  image from bytes, whose calls by name reached the first one's methods.

### Allocations on the engine's per-call paths

Measured with `GC.GetAllocatedBytesForCurrentThread` around small exported functions,
compiled and with `COMPUTERWELT_WASM_INTERPRETER=1` (bytes per operation, before → after):

| Path | Before | After | What it was |
|---|---|---|---|
| a host import called by wasm (2 args, 1 result) | 144 | 0 | an argument array and a result array per call, in the interpreter (`HostFunction.Invoke`) and from compiled code (the value stub) |
| `WasmRuntime.Invoke` of a 2-arg, 1-result function | 112 | 56 | `GetExecContext`'s `GetOrAdd` lambda captured `this`: a closure and a delegate per call (the 56 left is the result array the API returns) |
| `call_indirect` in the interpreter | 32 | 0 | `DefType.Matches` used `SuperTypes.Any(lambda)`: its closure was allocated on entry, the equal-hash fast path included |
| a `CreateInvokerFunc` delegate's call | 600 | 256 | the invoker was created (validated and wrapped) on every call; now at the first call, and kept |

The host-call change is a new calling convention rather than pooling of the old one:
`HostFunction.SpanHostFunc` (`WasmRuntime.AllocateSpanHostFunction`) takes
`ReadOnlySpan<Value>` arguments and a `Span<Value>` of results, slices of the calling
thread's `ExecContext.HostScratch`: a bump-allocated stack, rented and released (and
cleared) in a `finally`, so nested calls (a host function re-entering wasm) take the slice
above, and a span cannot be kept past the call. The array convention (`RawHostFunc`) is
unchanged and still allocates, because its arrays are the host's to keep. The kernel's
imports (`HostImports`) use spans. `WasmRuntime.Invoke(addr, args, results)` writes results
to a span; compiled code calling a function the compiler left to the interpreter uses it.
`HostCallTests` covers both tiers, nesting across a growing buffer, a throwing host and
the zero-allocation call.

In the Linux sandbox, all allocations of the process per exec: `true` 139 → 117 KiB,
`dd` of 4 MiB 323 → 294 KiB, the shell loop of 3,000 iterations 58.0 → 56.3 MiB (that one
is noise around what the JIT allocates, below). Left, and why:

- [ ] The shell loop's ~24 MiB per run is kwemu's JIT: about 11 blocks compiled per run even
      warm (each a parse, an instantiation of ~8 KiB and a RyuJIT compile through
      Reflection.Emit). The compiler's own allocations belong to the IL compiler, not here.
- [ ] A new thread's `ExecContext` costs ~430 KiB (the compiled frames' two 32,769-entry
      arrays, a 2,048-value operand stack, 512 primed frames). Kernel stack threads are
      kept (`MaxIdleThreads`), so this is paid per burst, not per fork; shrinking the frame
      arrays means growing them from compiled code, which the IL compiler indexes directly.
- [ ] V128 values in the interpreter box into a `VecRef` per push: changing that is
      changing `Value`'s layout. The compiled tier keeps them in registers.
- [ ] `WasmRuntime.Invoke` still returns a fresh `Value[]` (its contract); the span overload
      is the allocation-free route.

### Not yet

- [x] kwemu's JIT (`kw_host_jit_*`): the kernel emits wasm for hot aarch64 code, compiled
      here in the background (`JitHost`). 1.6 – 6.9× over `--no-jit`; V8 gets 2.3 – 5.4×.
- [x] kwemu's JIT capabilities SIMD, tail calls and chaining: offered by default
      (`KW_JIT_SIMD=0`, `KW_JIT_TAIL=0`, `KW_JIT_CHAIN=0` turn them off). SIMD took gzip
      from 824 to 334 ms (kwemu otherwise interprets every NEON instruction); chaining,
      once block tier-ups and the type-check thrash were fixed, the shell loop 2,201 →
      2,038 and seq 4,680 → 3,496 in one session.
- [ ] V2 (`KW_JIT_V2=1`) is opt-in, not measured faster. FMA (relaxed SIMD) and WIDE_MUL
      (`i64.mul_wide`) need engine support WACS does not have; Node 24 offers no
      WIDE_MUL either.
- [ ] The persisted compiled assembly (above).
- [x] Lazy decode (above).
- [x] A system monitor (`SystemMonitor`): one guest shell per sample reads /proc (stat, meminfo,
      loadavg, every PID's stat) and df; the host adds block and network bytes (`Kernel.BlockStats`,
      `NetStats.RxBytes`/`TxBytes`, new), task switches, idle time and the JIT. Rates against the
      previous sample. `SystemMonitorParseTests`, `SystemMonitorTests` (booted), and on Debian in
      `Debian_Boots`.
- [x] A container-scoped monitor (`SystemMonitorOptions { Root, NamespaceHolderPid }`,
      `Container.CreateSystemMonitor()`): df and the `/proc` read run through `nsenter -m` into the
      holder's mount namespace in the same shell, so file systems are those under the root as the
      container sees them and processes are its pid namespace's (from the `/proc` mounted at
      `Root/proc`, its own numbering) rather than Computerwelt's plumbing and every machine process.
      CPU, memory and host counters stay machine-wide. `SystemMonitorContainerParseTests`, a booted
      namespace holder in `SystemMonitorTests`, and opt-in in `ContainerTests`.
- [x] The distro images: `DistroDisk` (distro.ts: erofs/ext4 probe, the KWDISTRO header, the
      identity the Node host records, read-only, stamped `sha256=` in snapshots), `WithDistro` (the
      first disk, whatever the call order), `DistroImages` (the pinned release's Debian 13.7 and
      Alpine 3.24, downloaded once and checked by size and SHA-256, a `.verified` sidecar).
      `DistroTests`; Debian booted, snapshotted and restored (fork and by path) opt-in with
      `COMPUTERWELT_DISTRO_TESTS=1`. Not ported: the KWDISTRO prefetch/background hints (the image
      is a host file, read on demand) and the default-user probe (below).

### SMP, mapped guest memory, wasm64  (cpu.ts, kpatch.ts, kremap.ts, kernel.ts)

- [x] `KernelPatch` (kpatch.ts, kremap.ts): `KernelModule.Smp` derives the SMP kernel from
      the bundle's patch, byte for byte upstream's (SHA-256 pinned in a test).
- [x] Engine: atomics compiled to `Interlocked`/`Volatile` (no generic fallback), unaligned
      atomics trap, memory64 effective addresses trap on 64-bit overflow (the interpreter
      wrapped), table64; `RuntimeAttributes.ShareInstanceStateWithSharedMemory` (off for a
      kernel: an instance's globals are its CPU's).
- [x] `MappedMemory`: guest memory in an anonymous mapped region at its full size (the
      engine's `MemoryInstance` takes either backing; the IL tier loads the base through
      `MemoryInstance.BaseOf`; a fixed-size shared memory keeps base and size in locals).
      Up to 16384 MiB for the bundled (wasm64) kernel, 4096 MiB for a 32-bit one. One unsafe block.
      Copy-on-write forks. Host threads hold a use of the region while they touch it, so
      the exit unmaps it only when the last one is done.
- [x] `KernelOptions.Cpus` / `WithCpus`: an instance and a runtime per CPU on the one memory,
      the secondaries' imports as cpu.ts's (anything else ends the session), IPIs and idle
      through `KernelWaits` (CPU 0's `poll_oneoff` ends on an IPI: watchIrqWord),
      `wasm_stack_drop`, `wasm_init_flag`, `kw_secondary_entry` / `kw_secondary_resume`,
      the exit unwinding every CPU's threads (waits throw, running code is interrupted at
      loop headers), the JIT per CPU (`CapShared`; `Kernel.Jit` sums, `JitPerCpu`),
      `Stats.Cpus`, `Stats.CpuLimit` (`max`, `kernel-not-smp`, `unsupported`).
- [x] wasm64 host: the memory type from the module (`IsMemory64`), more than 4 GiB, JIT caps
      without `CapMem32`, snapshots record it. `TheWasm64Kernel_Boots_WithMoreThan4GiB` boots
      the bundled kernel with 4608 MiB on two CPUs, runs a loop with the JIT and snapshots
      (`COMPUTERWELT_UNKERNEL_WASM64` names another: a bundle, or a bare vmlinux with
      `_INITRD` and `_CMDLINE`). A 32-bit kernel still runs when given
      (`KernelOptions.Module`); `A32BitKernel_RunsWhenGiven` runs upstream's 32-bit bundle
      when `COMPUTERWELT_UNKERNEL_WASM32` names it (build-kernel.sh leaves it in
      artifacts/kernel/unkernel32.wasm).
- [x] The bundled kernel is the wasm64 one (it was upstream's 32-bit vmlinux32.wasm, lowered
      from the same vmlinux by wasm-opt): bundled by upstream's bundle.mjs as upstream bundles
      the 32-bit one (base initramfs, command line, data disk template, the UP->SMP patch made
      against vmlinux64-smp.wasm; kpatch.ts and `KernelPatch` both derive vmlinux64-smp.wasm
      from it, hash pinned in SmpModuleTests). 15.8 MiB against 12.5 MiB. First, two fixes in
      the engine that the switch needed: every memory64 access called
      `RuntimeWasm.EffectiveAddress64` and no memory64 check was elided (the wasm64 kernel ran
      the benchmark 2 - 4.3x slower); the check is now inline with one branch (the count of
      in-bounds indices, saturated at 0, against the index: no 64-bit overflow), and runs from
      an unwritten local are checked once, as for a 32-bit memory. With two branches, kwemu's
      blocks took RyuJIT twice as long to compile (gzip 12% slower). And a module without a
      data count section (vmlinux has none; wasm-opt adds one) decoded every lazy body at load
      to look for memory.init (0.5 s): only bodies whose bytes may hold one are decoded now.
      Measured after (bench lock, 1 CPU, JIT on, code images, median of three processes, last
      of three rounds, ms, 32-bit / 64-bit): first boot 482 / 466, later boot 166 / 166
      (median of 22 boots), exec 2.1 / 2.0, shell loop 20k 2051 / 2074, fork+exec 50x 42 / 40,
      seq|sort|md5sum 3560 / 3623, gzip 4 MB 330 / 347, stdout 16 MB 715 / 698, stdin 16 MB
      512 / 538, sha256 20 MB 976 / 1045 (an earlier set: 954 / 946). Two CPUs, 4x sha256 in
      parallel: 2183 / 2168. vmlinux through `wasm-opt -O2` (as the lowering does) was no
      faster here, so the kernel is upstream's vmlinux as linked.
- [x] A code image for the SMP kernel: `Computerwelt.Unkernel.Image.Smp.dll`, trained on two
      CPUs (the SMP kernel is another module, so another image); build-image.sh makes both,
      now for the wasm64 kernel (40.5 MB and 48.3 MB, against 44.3 and 51.8 for the 32-bit one).
- [ ] Console from every CPU goes out directly under a lock (upstream: a console ring CPU 0
      empties); kwblk requests all go to CPU 0 (upstream: F_ANY_CPU disks read on any CPU).
- [ ] Several CPUs need the IL tier: the interpreter has no interrupt check to stop a
      running CPU at the exit (`CpuLimit` `unsupported`).
- [ ] The SMP kernel boots slower (a later boot about 1 s on 2 or 4 CPUs against 160 ms on
      one; upstream 345 against 145) and single-threaded work on it costs up to a quarter
      more; four parallel jobs on four CPUs run 2.7x faster than on one (upstream 3.1x).
      Table in the Unkernel README ("Several CPUs").
- [ ] A guard region (4 GiB + offset reserved, no bounds checks) is not possible: an access
      beyond the memory would fault in the process instead of trapping, and .NET cannot
      turn that fault into an exception.

### Display and input  (`Devices/`: display.ts, input.ts)

- [x] kwfb (`Display`): `KernelOptions.Display` / `LinuxSandboxBuilder.WithDisplay` (off by
      default: no /dev/fb0), the size offered (or a provider, `SetSize`), the physical size
      from a DPI, mode changes (`OnChange`, `ModeChanged`), `ReadFrame` (a copy, or into a
      span), `ReadRgba`, `FramesAsync` (a pull on a timer), `DisplayFrame.ToRgba`/`ToPpm`,
      stats. The host reads the pixels from any thread while the kernel runs (upstream reads
      while it is suspended): a frame may be torn either way.
- [x] kwinput (`InputDevices`): keyboard, relative mouse, tablet, with upstream's open-state
      rules (presses only while open, held keys released at a close, no repeats), the queue
      bound, `LinuxKeys` (upstream's DOM code table plus aliases). A display implies it, as
      upstream; `KernelOptions.Input` / `WithInput` also give it alone (then a restore checks
      its presence, which upstream's device check does not cover).
- [x] Snapshots: `devices.display` and `devices.input` in upstream's shape; restore replays
      the attachment and the open state. 11 tests (`DisplayInputTests`): the devices present
      and absent, a pattern drawn in the guest read on the host (and EBUSY on a second
      open, the detach at close), keys, a key held at close, mouse, tablet, conversions and
      key names, snapshot and restore with a picture up, refusals.
- [ ] Not ported: sound (kwsnd: playback, capture, the PCM rings) and the camera (kwcam:
      raw formats, the test pattern, H.264 chunks): the bundled kernel has both drivers
      (its imports include wasm_driver_sound_* and wasm_driver_camera_*), and their probes
      answer -ENODEV here. VA (kw VA-API on WebCodecs) is a browser codec path, not ported.
      A display in `Computerwelt.Cli`: none.

### GPU  (`Devices/`: virtio.ts, virtio-gpu.ts, gl.ts, gl-stream.ts, vk.ts; `src/Computerwelt.Unkernel.Gpu/`)

- [x] kwvirtio (`VirtioHost`, `Virtqueue`): the nine `wasm_driver_virtio_*` imports, IRQ 10,
      split rings read and written in guest memory (indices with acquire/release), malformed
      chains break the device until a reset, late answers serialized by one lock and dropped
      after a reset or the exit. The bundled kernel has kwvirtio and `virtio_gpu` built in.
- [x] virtio-gpu 2D (`VirtioGpu`, `WithGpu`): display info, EDID (`FitSize`, `MakeEdid`, as
      upstream's), 2D resources with scattered backing, scanout into a host copy (format
      conversion), transfers, flushes (`OnFlush`), cursor queue; the scanout takes
      `Kernel.Display` over (`Display.SetScanout`; a display with kwfb off when the gpu comes
      alone); `Display.SetSize` is a hotplug (config interrupt); `devices.gpu` in snapshots,
      refused while resources are held; `DisplayChanged(force)` after a restore.
      `IGpuBackend` for 3D: features, capsets, commands with `GpuBackendContext` (guest
      memory checked, refused after the exit), late answers (fenced in order, unfenced
      holding the queue), `ReadScanout` for a backend's picture.
- [x] Guest GL link (`GlHost`, `VtestStreamHost`, `IVtestRenderer`, `WithGl`): vsock 1019,
      upstream's mux framing and back pressure, the forwarder started after boot
      (`kwbox vtest bridge --link vsock:2:1019 --daemon`), `kw.gl=1`.
- [x] Guest Vulkan link (`VulkanHost`, `IVulkanRenderer`, `WithVulkan`): vsock 1018, a renderer
      connection per stream, a renderer-side close after its last replies.
- [x] 16 tests: `GpuDeviceTests` (a driver written in the test drives the rings: probe, EDID,
      a dumb buffer on the scanout read by the display, conversion, errors and fences, a
      malformed chain, late fenced/unfenced answers and a reset, transport save/restore),
      `VtestStreamTests` (framing, back pressure, a broken frame), `GpuGuestTests` on a booted
      kernel (card0 + renderD128, connector "connected 800x600" and its EDID byte for byte,
      the forwarder linked with /tmp/.virgl_test, a Vulkan stream through `kwbox vsock connect
      1018`, a snapshot's `devices.gpu` and the restore check).
- [x] `Computerwelt.Unkernel.Gpu` (optional package, Silk.NET.OpenGLES / Silk.NET.WebGPU):
      `HeadlessGles` (EGL surfaceless, GLES 3.2 on llvmpipe here, its own thread),
      `WebGpuProbe` (wgpu-native: llvmpipe through lavapipe here), `VirglImports`
      (virgl.wasm's 166 GL imports: 158 core in Silk.NET.OpenGLES, 4 EXT/OES, 4 not in GLES).
      3 tests (`HostGpuTests`), each passing with a reason when the native library is absent.
      The evaluation is in its README.
- [ ] A renderer. Upstream's are browser ones, none ported: (1) virgl.wasm in
      `Computerwelt.WebAssembly` with its GL imports on `HeadlessGles` + Silk.NET, plus
      virgl.mjs's `Renderer` (vtest) and gl-gpu.ts's `VirglGpuBackend` (virtio-gpu 3D) — needs
      the module vendored or built (gl/wasm and its virglrenderer are not in `.reference`);
      (2) vk-host.ts/vk-exec.ts (~4,100 lines) on Silk.NET.WebGPU with kwvk-naga.wasm in the
      engine (it has no imports) — needs vk/PROTOCOL.md and only matters with the guest ICD.
      A native libvirglrenderer by P/Invoke is the shortcut, but parses guest command streams
      in native host code.
- [ ] Guest side, needs a kernel/initramfs rebuild (not done: the committed kernel is pinned):
      `KW_VK=1` puts `/usr/lib/kw/libvulkan_kw.so` and `/usr/share/vulkan/icd.d/kw_icd.json`
      into the base's kw layer (built by upstream's vk/icd/build.sh, which needs the Vulkan
      headers on the build host; vk/ is not vendored either), `KW_VA=1` puts
      `usr/lib/aarch64-linux-gnu/dri/kw_drv_video.so` (and the `virtio_gpu_drv_video.so` link)
      there. No kernel config change: kw_defconfig already has `CONFIG_KWVIRTIO`,
      `CONFIG_DRM_VIRTIO_GPU(_KMS)`, and kwbox links vtest-bridge. Mesa itself is in no image
      (a distro's `apt-get install mesa-utils`).
- [ ] A KMS scenario on a booted kernel that draws (a dumb buffer through the DRM ioctls): the
      base has no such program; the device path is covered by `GpuDeviceTests` instead.

### Network  (`Network/`: net.ts, net-policy.ts, net-fetch.ts, js/node/net.ts)

- [x] kwnet (`NetDevice`) and `NetStack`: ARP, DHCP, DNS, ICMP echo to the gateway and
      DNS address, TCP (flow control, half-close, retransmission, window probes), UDP
      flows; upstream's addresses and constants. Snapshots keep the MAC; a restore needs
      the same network (or none), and the guest's connections are reset.
- [x] Backends: `INetBackend`; `DirectBackend` over host sockets (the only code that
      reaches the network; a name never connects to loopback); `NetRoutes` (`Hosts`
      mapping, and net-fetch.ts's routes with an `HttpMessageHandler`).
- [x] Policy, always in front: `AllowedHosts` (empty: nothing), then `Policy`; SNI and
      Host sniffing on 443/80 with connect-by-name; name lookups are policed too
      (upstream passes them through: a refused name never reaches the host's resolver).
- [x] `KernelOptions.Network`, `LinuxSandboxBuilder.WithNetwork`, `Kernel.Network` (stats).
      12 tests: interface and route, ping, DNS allowed and refused, multi-MB both ways with
      half-close, refusals that never reach the server, sniffed Host routed by the policy,
      reset on port 80, HTTP routes, UDP round trip, snapshot and fork, no interface without
      a network; unit tests for the allow list and the sniffers (a real .NET ClientHello).
- Measured (32 MiB through the gateway, `nc`, bench lock): download 31.6 MB/s against
  Node's 38.4; upload from a pipe 21.7 against 32.1 (from a file 160 MB/s). Segments to the
  guest are MSS-sized (1460) as upstream: about 23k frames, each two imports and a copy.
- [x] HTTP interception (`Network/Http/`, adapted from gvx's HttpProxy): with
      `NetworkOptions.HttpInterception`, allowed connections on 443/80 are terminated
      here (a per-sandbox ECDSA CA, leaves per SNI in an LRU of 1024), each HTTP/1.1
      request is parsed strictly (gvx's smuggling rules), matched against `HttpRule`s
      (set/add/remove headers, deny) and sent on a validated upstream connection to the
      SNI name. Secrets (`HttpSecret`, values or per-request providers) only in `https`
      rules naming one host; never in the guest, logs, audit or stats. `Host` must equal the
      connection's name (`421`). The CA is installed in the guest's bundles at boot with the
      trust variables; a snapshot records its SHA-256 and a restore with another CA is
      refused. 101 tests: the parser corpus, rule validation and matching, the CA and
      leaves, whole sessions through the policy backend (HTTP and HTTPS loopback upstreams,
      secrets, providers failing, 421, deny, smuggling, upstream validation, caps); 8 in a
      booted guest (header over HTTP and HTTPS, other hosts untouched, 421, deny, the CA
      and variables installed, no secret or key in the guest, snapshot/restore and another
      CA refused). Measured: 32 MiB over HTTPS 7.2 s against 7.15 s direct (TLS in the
      guest dominates); plain HTTP 0.18 s against 0.08 s.
- [x] A sniffed Host or SNI that is an address literal (`127.0.0.1`, `127.1`, `2130706433`,
      `0x7f000001`) is held to the stack's address rules before connect-by-name: with
      `AllowedHosts = ["*"]` it reached the host's loopback. 11 cases.
- [x] Explicit proxy (`HttpInterceptionOptions.ExplicitProxy`, off by default) on
      `10.0.2.3:3128`: absolute form decided per request with an upstream per authority
      (`https://` absolute form, as busybox `wget` sends it, gets a validated upstream TLS
      connection); `CONNECT` first-request-only, its target put to the policy before the
      tunnel opens (`403` at once, unroutable addresses included), TLS inside intercepted
      with SNI required to equal the CONNECT host, plain HTTP inside parsed for that host;
      `Proxy-Connection`/`Proxy-Authorization` dropped; `NetPolicyInfo.ViaProxy`. Programs
      get `http_proxy`/`https_proxy`/`no_proxy` (both cases) unless the host sets a proxy
      variable. 19 host tests, 5 in a booted guest (busybox `wget` through it, HTTP and
      HTTPS with the secret, refusals, deny, a direct connection still intercepted).
- [x] A refusal that says why: `NetPolicyVerdict.Reason` (`RefuseBecause(reason)`, source-compatible
      with every existing verdict). The explicit proxy answers a refused `CONNECT` or absolute-form
      request with it: the body (UTF-8, its length in bytes), and the status line
      (`403 Forbidden: <reason>`, printable ASCII on one line, at most 200 characters), since a
      client reporting a failed `CONNECT` (curl, Python's `http.client`, busybox `wget`) shows the
      status line and never the body. Without a reason the proxy's own wording goes the same way.
      A reset, ICMP or NXDOMAIN carries no text, so the reason is the proxy's only. 10 host tests,
      1 in a booted guest (busybox `wget` prints it for http and https).
- [x] HTTP/2 to the guest (`Http2`, off by default): `Http2Session` and `Hpack` (RFC 9113,
      7541, no dependency), rules per stream on decoded fields, `421` per stream, limits
      against rapid reset, ping/settings/empty-frame/priority floods, CONTINUATION floods,
      HPACK bombs, unread-response buffering. Upstream through `SocketsHttpHandler` whose
      connections go through the inner backend: HTTP/2 when the origin offers it, else
      HTTP/1.1. 46 host tests (HttpClient forced to HTTP/2 directly and through CONNECT,
      a Kestrel HTTP/2 origin, raw-frame violations and attacks, RFC 7541's examples); no
      guest test, as the base image has no HTTP/2 client. Measured host-side (HttpClient as
      the guest, loopback HTTP/1.1 origin): small HTTPS p50 143 µs over HTTP/1.1, 172 µs
      over HTTP/2 (59 µs direct); 16 at a time 20.0k against 21.1k req/s; 32 MiB 842
      against 832 MiB/s. The explicit proxy adds nothing measurable over transparent
      interception (plain HTTP p50 142 against 139 µs).
- [ ] HTTP interception, not done: interception on ports other than 443/80 (the sniffer's
      ports) and the explicit proxy for other ports than the CONNECT target's; a validating
      HTTPS client in the base image (busybox `wget` has none, so in-guest HTTPS tests use
      `--no-check-certificate` or the proxy's `https://` absolute form); response header
      rules; two threads per HTTP/1.1 connection rather than the event loop. HTTP/2: no
      request trailers (the stream is reset), no extended CONNECT (WebSocket over HTTP/2;
      clients fall back to HTTP/1.1), no server push; secrets on the HTTP/2 path pass
      through `HttpRequestMessage` strings, which cannot be zeroed (HTTP/1.1 zeroes its
      bytes); with an HTTP/1.1 origin one guest connection can open up to
      `Http2MaxConcurrentStreams` upstream connections, outside `MaxConnections`.
- [ ] Not ported: the Tailscale tunnel, Wisp, the remote tunnel; the backend's `ping`
      hook (no built-in backend upstream has one: other pings are "administratively
      prohibited"); prefetching of pipelined route requests. Inbound connections, IPv6 and
      IP fragments are absent upstream too.
- [ ] A host-supplied `Backend` is not closed when a kernel exits (forks share it); its
      connections are.
- [ ] `MountTests.AHostChange_ShowsInTheGuestWithinTheMetadataTimeout` failed once in the
      full suite twice (after the four-branch merge, and again after the host-commands and
      HTTP merges; no message kept either time) in about 25 full runs;
      the change shows after about 1.0 s each time.
- [ ] kwemu JIT improvements proposed upstream (pithings/unkernel#306: PRs 295, 297, 298, 303,
      304, 305, 307, 308; -19.5% JIT wasm, -13% compiles, -22% decodes, -9% to -12% wall on
      Node). They live in kwemu, inside unkernel.wasm, not in this host: take them by bumping
      the pinned kernel once released, or by building the fork with them through the pipeline;
      then rebuild the code image and rerun compare.sh. #297, #303 and #304 cut the block-entry
      cost that dominates this host's JIT profile.
- [x] `build/build-kernel.sh` ran end to end here (clang 22, Zig 0.16, Node 24; about 41 min
      on 4 cores at nice 19, from a clean tree: 32 min of it LLVM's lld): unkernel.wasm 12.5 MiB with the SMP patch, plus
      vmlinux64.wasm and vmlinux64-smp.wasm. Embedded in place of the npm kernel (code image
      rebuilt) it passes the Unkernel suite, 247/247. Two fixes it needed: upstream's pinned
      busybox-static (Alpine 3.24 r31) is gone from Alpine's CDN, so the script pins r32 in the
      work copy (BUSYBOX_STATIC_APK/SHA256 override it); and the base layer is built with
      KW_VK=0 KW_VA=0, the browser SDK's Vulkan and VA-API guest drivers, which this host does
      not offer (gl/bridge/vtest-bridge.c is vendored, since kwbox links it).
- [x] That build is committed as kernel/unkernel.wasm and is what the release embeds, in
      place of the npm release (the Azure kernel pipeline and the Computerwelt.Unkernel.Kernel
      package are gone). A checkout with artifacts/kernel/unkernel.wasm embeds that instead.
- [ ] compare.sh still runs Node on the npm release 0.3.0-261208-e33fa0c, a different kernel
      from the one this host embeds: the 32-bit vmlinux32.wasm (this host embeds the wasm64
      one), with the Vulkan/VA drivers and busybox r31.

### Hardening  (`JitHostTests`, `KernelValidationTests`, `BlockRequestTests`, `DisposeTests`, `HostBoundsTests`)

- [x] `NetPolicyVerdict.AllowPublic`: a `Policy` could not ask for what `AllowedHosts`' `*` gets (`PublicOnly` was
      internal), so a host whose own rules had a `*` answered `Allow`, and its guests reached private
      networks: 10/8, 172.16/12, 192.168/16, 100.64/10, by address or by a name resolving there. `AllowPublic` is the
      wildcard's answer given by the policy: a private destination is refused, a name is connected `PublicOnly`.
      Verified: `AddressPolicyTests.APolicysAllowPublic_ReachesWhatTheWildcardReaches`, the network test classes (246)

A review of the host's side of the guest's interfaces, and of the engine as far as it got:
- Background JIT compiles run no guest code (`PrepareMethod`) and hold the mapping while they work.
- A module's counts are bounded by the bytes left, and its locals by 4 Mi in all; a compile that
  runs out of memory is a refused compile.
- A kernel the host supplies is validated, once per `KernelModule` (seconds; `SkipValidation` leaves
  it out). Code images record `WrapMask` and `MinimumMemoryBytes`, so older images are refused.
- Disk requests are copied before they are checked; no disk is written past its size.
- A host command's user comes from the guest kernel, for the pid it stamped (`GetUserAsync`).
- vtest clients are capped; exports refuse links in the destination; `DisposeAsync` waits up to 5 s
  for host commands and 9p calls.
- The network stack drops a packet whose IPv4 header length or TCP data offset does not fit it,
  rather than reading header bytes as payload.

Open:
- An export checks and then writes, until `IFileSystem` has a write that follows no link.
- `Dispose` and `Stop` do not wait for host work; GL, Vulkan and network serving are not counted.
- Eagerly parsed modules keep no bytes for `ModuleCompiler.Attach` to compare.
- The engine review did not reach GC casts, exceptions, stack switching, atomics or whether the
  validator is complete; the WebAssembly spec's `.wast` corpus is not in the repository.
- Fail now and then in full runs on a loaded 4-core machine, before this work too:
  `A_wrapped_machine_runs_snapshots_and_restores`,
  `ARestore_KeepsTheCompiledBlocks_SoAHotLoopIsNotCompiledAgain`.

## Containers and agent CLIs  (`src/Computerwelt.Containers/`, `src/Computerwelt.Agents/`)

### Done

- [x] A tag's cache entry was kept by the image's name alone, so what a mirror resolved a Docker Hub name to was
      served to a pull of that name from Docker Hub (or another mirror) that trusted the cache. Entries are kept by
      the source asked (API host, or mirror and path); an entry from before is a miss, and the manifest is fetched
      once. Verifying a cached image asks with a `HEAD` first (`RegistryClient.GetManifestDigestAsync`) and serves the
      cache when the digest matches: one HEAD against Docker Hub, which is not counted as a pull, instead of a
      manifest GET per pull. Verified: `RegistryTests` (new: `Verifying_a_cached_image_asks_with_a_HEAD_and_still_
      refuses_who_may_not_read_it`, `A_registry_that_names_no_digest_is_verified_with_the_manifest`,
      `What_a_mirror_resolved_a_name_to_is_never_served_for_the_registry_itself`; the first and third fail before),
      the Containers suite (189), and `alpine:3.22` from Docker Hub: the second verified pull is one HEAD
- [x] `Container.Create(image)`: an OCI image pulled for `linux/arm64` (auth from the
      registry's challenge, digests checked), cached content-addressed, flattened into one
      read-only `IFileSystem`, and run as an overlayfs root (9p lowers, tmpfs upper) in fresh
      pid/mount/uts/ipc namespaces. Exec is `nsenter` twice (namespaces, then root and cwd):
      one `nsenter -r` leaves `/proc` empty. The image's `Env`, `User`, `WorkingDir`,
      `Entrypoint`/`Cmd`; volumes as `IFileSystem`s; a CA bundle for an intercepting proxy.
- [x] `NetworkOptions.HttpProxy`: the direct backend tunnels each guest connection through
      HTTP `CONNECT`, behind the same allowlist; how a sandbox behind a corporate proxy reaches
      anything.
- [x] Eight CLIs as layers, each from its publisher's own channel and hash: Claude Code,
      Codex, Copilot, OpenCode, Grok Build, Devin (native binaries); pi (its release lockfile,
      on Node 22); Mistral Vibe (pip resolves in the image, the host fetches the wheels).
      All eight install into `python:3.14-slim` and answer `--version`
      (`Computerwelt.Agents.Tests`, `COMPUTERWELT_AGENT_TESTS=1`).
- [x] Two defects the installs found elsewhere: `InMemoryFileSystem` resolved a relative
      link part-way through a path against the whole path's parent (a stack overflow on
      Debian's `/lib -> usr/lib`); `TarReader` overflows on GNU base-256 owner ids, which npm
      tarballs carry (.NET 11's `TarReader` reads them).
- [x] A disposed kernel was never collected: the module's process-wide JIT code cache kept
      the compiling instance's own call sites, whose inline caches reach its code, engine,
      host functions and kernel, guest memory included. Every machine a process ran stayed
      allocated, and the fourth 2 GB container in one process failed with
      `OutOfMemoryException`. Shared code now carries fresh call sites (`WasmCodeManager`),
      and the background compiler no longer keeps its last job on its stack
      (`LifetimeTests`).
- [x] Every image a store ever ran stayed built in memory: `ImageStore` kept each flattened
      root in a dictionary for the store's life, so a host running containers of four SDK
      images held ~520 MB of managed memory after their containers were gone (measured from
      Stage, one store per server). It now keeps the images a running container uses (held
      by the container, weakly by the store) and the `IdleImagesKept` (default 1) most
      recently used; the rest are built again from their layers when next needed. A disposed
      `Container` drops its lowers (`ImageStoreMemoryTests`).
- [x] A built image's file contents live on disk, not in memory: `LayerArchive` appends each
      regular file's bytes to one content file per image (`ImageContentFile`, under `roots/`,
      unlinked as soon as it is open, delete-on-close on Windows) and the tree keeps them as
      `ExternalFileContent` (new in `InMemoryFileSystem`: reads go to the content, a copy shares
      it, a write copies it in first); once the layers are applied the file is mapped read-only.
      A 64 MiB image held 64 MiB of managed memory, now 1.4 MiB (`ImageContentOnDiskTests`);
      `ImageStore.KeepImageFilesInMemory` restores the old behaviour. Containers boot and run
      from it (`ContainerTests`, opt-in)
- [x] Guest memory and snapshots that the operating system can page out without swap. On Linux a
      guest's memory is a file in `MappedMemory.BackingDirectory` (the temporary folder, or
      `$COMPUTERWELT_MEMORY_DIR`; `none` for anonymous memory) with no name once open,
      preallocated so a full disk fails the allocation rather than a page fault (SIGBUS); a
      region that cannot have its space is anonymous memory, as on Windows and macOS. A
      snapshot's memory is no longer an array per used 64 KiB chunk: it is one region laid out as
      the memory (a sparse file, written with plain writes, then mapped read-only; the paging
      file on Windows), and it is the copy-on-write template itself, so a restored snapshot no
      longer holds a second, anonymous copy (`SnapshotTests`)
- [ ] `InMemoryFileSystem` contents (the Bash sandbox's files, and a host's builtins' working
      trees) stay in managed memory: large files could spill to a file in the temporary folder
      the same way
- [x] `Reads_owner_ids_in_base_256` asserted that `TarReader` alone refuses a base-256 owner id;
      .NET 11's reads it. The test now pins only that a layer with one applies
- [x] Registries as a multi-tenant host needs them (`RegistryOptions`): credentials per pull
      (`ImagePullOptions.Credentials` / `.Client`, `ContainerBuilder.WithRegistryCredentials`),
      with a cached image re-resolved at the registry before it is served to a pull that brought
      its own credentials; static bearer tokens (`RegistryCredentials.FromBearerToken`); mirrors
      with a path prefix and no fallback to the origin; plain HTTP only for listed hosts;
      per-host certificate authorities (`RegistryClient.CreateHttpHandler`);
      `ForgetAuthentication`. A TLS refusal is no longer retried. Tested against an in-process
      fake registry and a loopback TLS server (`RegistryTests`).

### Measured  (4 vCPU, cached image)

| | first time | from the cache |
|---|---|---|
| `python:3.14-slim` pulled and flattened | 3.7 s | 0.6 s |
| container started | ~5 s | |
| six native CLIs | ~55 s (downloads) | ~10 s, then 0.1–1 s for each `--version` |
| pi (122 npm packages + Node) | ~5 s | `pi --version` 19 s (Node starting a large bundle under emulation) |
| Mistral Vibe | ~6 min, nearly all pip's resolver in the guest (19 min when pip also installed there) | `vibe --version` 7 s |
| Copilot's first run | | 15 s: it unpacks its own bundle into `~/.copilot` |

### Left

- [ ] Copilot unpacks its bundle on the first run of every container; pre-unpacking it at
      install time would save that, if its layout under `COPILOT_HOME` is stable.
- [ ] Vibe's resolution is the slow part (pip fetching metadata through the emulated TLS
      stack); resolving on the host from PyPI's JSON API and the image's tags would avoid the
      guest, at the cost of reimplementing pip's resolver.
- [ ] The settings each CLI reads from a file were taken from its documentation, not from
      its source where none is published: Grok's `[cli] auto_update`, Vibe's
      `VIBE_ENABLE_*` variables. They are harmless if ignored, but unverified.
- [x] `docker` in the Bash sandbox (`BashBuilder.WithDocker(DockerHost)`): run, exec, ps, logs,
      stop, kill, rm, wait, cp, pull, images; volumes are directories of the shell's file system
      (`SubtreeFileSystem`); images by allowlist; cap on machines at once; foreground containers
      inside the shell's timeout. Unit tests for parsing, refusals and the subtree view; opt-in
      scenarios on real containers.
- [ ] `docker` has no `start` (an exited container keeps its output, not its machine), no
      `logs -f`, no `inspect`, and `-t` is accepted but output is collected, not a terminal.
- [ ] Only `linux/arm64` images: there is no emulation of another architecture.
- [ ] `DockerOptions` has no per-host registry credentials: a `DockerHost` pulls with its
      store's client, so tenants with different credentials need a store (or client) each.
- [x] `ImageContentOnDiskTests.A_built_image_holds_its_tree_in_memory_not_its_bytes` failed now and
      then: it measured the whole process's heap, other tests' leavings included.

### Hardening  (`RegistryTests`, `ImageStoreMemoryTests`, `BootedContainerTests`, `DockerCommandTests`, `InstallerTests`)

- Registry: allowlist patterns are matched as normalised references; a digest pull never moves a
  tag; a script's docker sees no image pulled with credentials; no cookies; manifests hold at most
  128 layers, and sizes are checked before a blob is fetched.
- Building an image counts every entry and byte, skipped ones included (`ArchiveBudget`), and is
  cancelled when nobody waits. `TarHeaderStream` is gone: .NET 11's `TarReader` reads those headers.
- docker: `run -d` is bound by the shell's timeout and `MaxLifetime` from the start and always gives
  its machine back; `ConfigureContainer` is applied last (`--network none` still wins); at most 32
  volumes, anonymous ones under one limit; `MaxExitedContainers` (64).
- [ ] A container's root is a chroot, not its mount namespace's root (`Container.EnterArgv`: `nsenter -r`), so a program that
      calls `setns(CLONE_NEWNS)` lands in the machine's own root. Darling does (its `shellspawn` prefix), and cannot open
      its prefix. With the container's root moved onto `/` in its namespace (`mount --move`, tried by hand on the machine) it works.
- Containers: `--` before every command given to nsenter; copies, reads and writes run in the
  container's root; no volume through a symbolic link; passwd and group at most 1 MiB.
- Secrets: `WithSecretEnvironmentVariable`; a snapshot's header names them without values and a
  restore must be given them. A snapshot stays a secret: guest memory may hold them.
- Agents: publisher documents and downloads are bounded, cached downloads re-hashed on use, and
  Vibe's wheels checked against PyPI's own JSON rather than the resolver container's report.
- `UnkernelCommittedRequired=true` (the pipeline) checks the kernel's hash whatever its source.
- [ ] Every process in an agent's container can read every key it was given: the documented design,
      unless the network adds the key (`HttpInterceptionOptions`).
- [ ] Finished layers and version documents in the agent cache are trusted because they are there.
- [ ] `--` before the prompt for Codex, Claude Code and OpenCode: unverified, so not passed.
- [ ] SDK version pinning, NuGet lock files, and a publishing job separate from the build.

### Compiling C# in a container  (`bench/Computerwelt.Unkernel.DotnetBuild/`)

`mcr.microsoft.com/dotnet/sdk:11.0` (Ubuntu 26.04, SDK 11.0.101) runs unmodified: `dotnet new
console`, `restore` and `build` all work offline (no package outside the SDK). The benchmark
prepares the container once, snapshots it (`Container.SnapshotAsync`, 370 – 530 MiB) and
resumes it per round; `linux` mode runs the same steps on a bare `LinuxSandbox` with the
image's files from a host directory, which `node/dotnet-build.mjs` runs on upstream's npm SDK.

- [x] `Container.SnapshotAsync` / `ContainerBuilder.FromSnapshot` / `ContainerSnapshot.Encode`:
      a container's machine (writable layer and running processes included) and the host's
      state for it; resumed with the same image, layers and volume paths
      (`A_snapshot_resumes_with_its_writable_layer_and_volumes`).
- [x] **The build servers could not start.** The image's files showed as uid 1000, and .NET's
      named mutexes refuse a shared-memory directory the user does not own
      (`/root/.dotnet/corefx/Runtime/SharedMemory`: "does not have the expected owner"), so
      the MSBuild server ("the current server state could not be determined") and Roslyn's
      `VBCSCompiler` ("cannot connect to the server") never ran and every build started a cold
      `csc`. Image layers are now mounted owned by the container's user
      (`MountOptions.Owner`; root for most images, as Docker shows them), and both servers run
      and are in the snapshot, warm.
- [x] `Mount.RequestStats`: per 9P message type, how many, latency (queueing included) and
      handler time.

Measured (4 vCPU, 1 guest CPU, code image, seconds):

| step | Node, npm 0.3.0 (32-bit kernel) | Node, `kernel/unkernel.wasm` | C#, before | C#, warm servers from the snapshot |
|---|---|---|---|---|
| `dotnet new console` | 20.0 | 21.7 | 33.0 | |
| `dotnet restore` | 28.2 | 32.2 | 45.0 | |
| first `dotnet build` | 82.8 | 102.0 | 149.1 (Csc ~66) | 242 once, before the snapshot (both servers start and JIT on one CPU) |
| no-op build | 23.5 | 25.6 | 34.0 | 32.1 (MSBuild 10.6; first after a resume 53.4) |
| build after an edit | 84.6 (Csc 58.8) | 87.1 (Csc 61.9) | 100.2 (Csc 65.4) | **46.0 – 47.0 (Csc 10.5 – 12.5)** |

Where the time goes (an edit build from the snapshot, before the fix: 104 s):

- **Not file access.** Guest `/proc/stat`: 99.6 s user, 0.3 s system, 2.8 s iowait. The 9p
  mount answered 4,000 requests (getattr, walk, lopen, clunk) in under 0.1 s of handler time;
  no major faults (the page cache is warm in the snapshot).
- **Emulated CPU.** `perf` (`DOTNET_PerfMapEnabled=1`) of the kernel's thread: 51 % in kernel
  wasm (the code image), of which kwemu's pre-decoded interpreter `a64.opexec.runOps` 24 %,
  `kw_run` 10 %, `a64.tier.Blocks.decode` + `validate` 10 % (re-decoding guest code);
  16 % in compiled kwemu blocks. Most of the guest's code runs interpreted.
- **Compiling more of it is slower here.** kwemu compiles a block after 131,072 retired
  instructions (`-Dkwemu-jit-threshold`; doubled while this host reports compiles as slow).
  Each compile costs ~1.5 ms of decode and instantiate on the kernel's thread and ~18 ms of
  RyuJIT on a background thread (V8's Liftoff: ~1 ms in all), and blocks are freed about as
  often as they are compiled (each `dotnet` process has new address spaces). Measured with
  the guest's `linux` steps: the threshold a quarter (kernel patched in four places) compiled
  6.4x the blocks, 35 s of instantiate on the kernel's thread, and every step got slower
  (first build 139 -> 171 s, edit 100 -> 119 s); the "normal" cost (`KW_JIT_COST=1`, half
  the threshold) 104 -> 108 s. Three background compile threads instead of one changed
  nothing (139 vs 144 s, 100 vs 103 s), so it was not kept.
- Guest knobs that changed nothing: `DOTNET_EnableWriteXorExecute=0` (102 s),
  `DOTNET_TieredPGO=0` (99.5 s). A second edit build in the same machine: 100 s.

Second round (the kernel rebuilt here from `.reference/unkernel` with two patches under
`build/kernel-patches/`; the committed `kernel/unkernel.wasm` is unchanged):

- **Guest ASLR off** (`--no-aslr`): no help. The in-process block cache hit 16 – 20 % of the
  blocks a build compiles with it off, 13 – 21 % with it on.
- **Compiled blocks kept across a restore** (`kwemu-keep-jit-across-restore.patch`, caps bit
  2048; the snapshot carries each slot's module, `jitBytes`, and the host reinstalls them on a
  thread pool): works (a hot loop after a restore compiles 21 blocks instead of 97, a test),
  but a `dotnet build` is no faster: the first after a resume ~39 – 40 s no-op and ~50 s edit
  either way. ~130 compiles instead of ~420, and they were never the cost.
- **A larger op arena** (`kwemu-larger-op-arena.patch`: 2.3 M ops, 512 K tenured; the CPU block
  40 MiB): block decode + validate fell from ~23 % to ~14 % of the kernel's time, and a warm
  no-op build used 21 s of kernel CPU instead of ~31 s (33 s wall). The first build before the
  snapshot: 231 s instead of 262 – 268 s.
- **Allocations** (`--profile`, Memory.Introspect's EventPipe allocation tracing): 1.07 GiB in
  a resumed no-op build, nearly all on the compile threads (IL buffers, liveness bit sets,
  region planning) and module validation; GC pauses 0.4 – 0.5 s. Not the bottleneck.
- **Scheduling**: wall time is emulated CPU time. The guest's `/proc/stat` shows 56.7 s user in
  a 57.4 s edit build; task-switch handoffs (`KernelStats.HandoffTicks`, now in the bench's
  output) cost 0.1 – 0.2 s a build, and the machine was 74 % idle. Without switch affinity,
  with one restore thread, or with the compile threads at nice 10, builds took the same time.
  (The per-thread run-queue wait the bench prints is not a cost: it vanishes without affinity
  and the wall time does not move.)
- **RyuJIT compiles in parallel**: different methods concurrently; the engine holds a lock only
  to register finished code. A restore compiles its modules on `ProcessorCount - 1` threads
  (`COMPUTERWELT_JIT_RESTORE_THREADS`). Ordinary block compiles stay on one thread: their queue
  is rarely deeper than one, and more threads changed nothing.

Where an edit build's time goes now (steady state, the second edit after a resume, 46.7 s;
`perf` of the whole process, kernel functions named from `vmlinux64.wasm`):

| | % |
|---|---|
| `a64.opexec.runOps` (the decoded-op interpreter) and its outlined regions | 37 |
| compiled kwemu blocks | 18 |
| `a64.tier.Blocks.decode` + `validate` + `Cpu.markChunks` + `Cpu.lookupSlow` | 16 |
| `kw_run` (the dispatch loop: block lookup, budget, JIT entry) | 13 |
| other kwemu (`decode.exec`, `translate`, `execGeneric`, `loadAtomic`, ...) | ~5 |
| RyuJIT on the background thread | 3.5 |
| everything else | ~7 |

So 92 % of the CPU is the kernel's own code running in the engine: what remains is kwemu's
efficiency as wasm (its interpreter and per-block dispatch) and this engine's code for it
(`runOps` is split into regions to stay under RyuJIT's MinOpts limits, and a region takes the
locals it writes by reference), not file access, allocation or scheduling.

Third round: kwemu's own counters, and the two changes that moved the build.

- **Counters.** `kernel/build.sh stats` builds kwemu with -Dkwemu-stats; bundled as wasm64
  (`bundle.mjs` on its `vmlinux`) and given with the bench's `--kernel`, `JitStats.Kwemu` reads
  `kw_debug_stats` at each compile and the bench prints per-command deltas (`kwemu`): an edit
  build interpreted **77 %** of its guest instructions (9.4 G against 2.9 G compiled), ran
  468 M interpreted blocks of ~20 instructions, decoded 16.3 M blocks (each ran ~29 times
  before it was thrown away), revalidated 34 M (every `kw_set_pgd`, ~1,360 blocks a switch)
  and reset the nursery 222 times. A warm no-op build runs ~11 G guest instructions.
- **The block table was the limit, not the arena** (`kwemu-wider-block-table.patch`): 32 K
  blocks against a nursery with room for ~90 K, and an evicted block loses its compile
  countdown. 128 K blocks (members widened to u32, the CPU block 48 MiB): decodes a quarter,
  nursery resets a quarter, 3-4x the blocks compiled. On the real kernel 4-9 % (edits 45.3 to
  41.3 s on average, same engine); the stats kernel, where decoding costs more, halved.
  The kernel boots in 88 MiB or more.
- **Compiled blocks cost as much as interpreting.** Per guest instruction the kernel thread
  spent the same in kwemu's compiled code as in its interpreter (shares over the counters'
  instructions, before and after the wider table), so compiling more did not shorten a
  build. ~30 % of compiled-code time is a block's entry: the method prologue (the frames
  lookup, the frame push, the memories) and loading guest registers that RyuJIT then
  spills. Against Node (`compare.sh`, steady state): with the JIT tier 1.3x (sha256) to
  2.4x (shell loop) slower; without it 1.4x - 2.1x.
- **Bounds checks were most of the interpreter's gap to V8.** kwemu's interpreter alone
  (`seq | sort | md5sum`, `--no-jit`): 8.0 s here, 4.3 s on Node, 5.6 s with the checks
  dropped (an experiment). A memory64 check now skips the clamp where the module's declared
  minimum covers offset + size (the kernel declares 50 MiB): 6.8 s, traps unchanged
  (`Memory64BoundsCheckTests`). `dotnet build` edits 50-56 s to 35-43.5 s.
- Measured and not kept: the frames bound to the running thread instead of a thread-static
  lookup per call, unchecked frame stores, the loop interrupt check through a hoisted
  reference, three block-compile threads, compile threads at nice 10 (all within noise);
  outline budgets 2000-6000 (6000: 4 % on the interpreter, the rest slower).

| step (seconds) | the committed kernel before | + wider table + bounds checks |
|---|---|---|
| first no-op after a resume | 47 - 49 | 44 |
| edit build | 49 - 56 | 35 - 43.5 |
| warm no-op | 32 - 35 | 30 - 32 |

Fourth round, on the bounds checks and a compiled block's entry (all measured with the
code image, interleaved A/B; none kept):

- A cached limit (size less 64 KiB, kept with the size) and one compare per access, the
  last 64 KiB checked exactly out of line: 10.7 s against 6.8 s with the check out of line
  as a runtime call (a call there costs every access the registers it clobbers), 9.5 s with
  it inline (one more live local, recomputed after every call). The near-end path ran 0.6 M
  times in the run, so it was the code, not the path.
- Frameless compiled blocks (no frames lookup, stack check or frame record for a function
  that calls nothing but in tail position, 280 of 315 of kwemu's modules; the runtime gave
  them a frame when reporting a trap): within noise on the shell loop, `seq | sort` and
  4x sha256. What the annotation showed at a block's entry is mostly the indirect call
  landing there.
- Tiered block methods (a quick Tier0 compile, Tier1 when hot) instead of optimized
  DynamicMethods: within noise, as three compile threads were. Compile latency is not
  what limits these workloads.
- Profiling note: a profile is only valid with the code image in use (`boot to first exec`
  says "image N functions"; any rebuild of Computerwelt.WebAssembly after
  build/build-image.sh makes it stale, and the kernel's functions are then compiled on the
  kernel's thread) and with `DOTNET_EnableWriteXorExecute=0` (otherwise compiled code is in
  `memfd:doublemapper` and unresolved). Compiled blocks now carry their store address in
  their name only in a profiling build, not committed.

Fifth round: more guest CPUs, the largest gain of all (the SMP kernel, a host thread per
CPU; 4 vCPU host; snapshots prepared with `prepare --cpus N`):

| step (seconds) | 1 CPU | 2 CPUs | 4 CPUs |
|---|---|---|---|
| first build, before the snapshot | 231 - 312 | 132 | 95 |
| resume | 8 | 10 | 13 - 14 |
| first no-op after a resume | 44 | 31.5 | 40 - 47 |
| edit build | 35 - 43.5 | 21 - 31 | 20 - 32 |
| warm no-op | 30 - 32 | 20 | 18 |

A build is several processes at once (the CLI, the MSBuild and compiler servers), and the
kernel's work spreads over its CPUs. Two CPUs on a four-core host give most of it; with
four, a restore's compiles (every CPU's modules) compete with the CPUs for the host's cores.
`ContainerBuilder.WithCpus` and `AgentEnvironmentBuilder.WithCpus` now offer it (default 1;
a container's memory is at least 96 MiB, the kernel booting in 88).

Guest runtime knobs for the CLI process (2 CPUs): `DOTNET_TieredCompilation=0` slower (warm
no-op 27-29 s against 21-22: every method optimized at once costs more than re-tiering
saves); `DOTNET_TC_CallCountThreshold=100000 DOTNET_TieredPGO=0` within noise.

Sixth round: micro-benchmarks, and code changes from them.

`bench/Computerwelt.Unkernel.KwemuBench` runs kwemu's own micro-benchmarks (kbench: fib, sha,
interp, mem, fp) under kwemu's wasm64 test harness on the engine alone, and the same module on
Node; `kbench.json` runs them inside the kernel on both hosts. What they showed:

- **On the engine alone kwemu is about as fast as on V8**, interpreted and compiled, except in
  floating point. So most of the gap the kernel showed is the kernel's context, and FP.
- **Fused multiply-adds** (`FmaProbe`, caps bit 64): kwemu handed every FMADD to its interpreter
  because this host did not offer them; relaxed_madd / relaxed_nmadd are now compiled
  (`WasmSimd.F64x2Qfma` and friends, `Vector128.FusedMultiplyAdd`) and offered where the probe
  finds them fused, as upstream's hosts do: fp 10 1050 -> 780 ms.
- **Lane access as intrinsics**: `WasmSimd`'s wrappers depend on RyuJIT inlining them, and in a
  large method (a kwemu region) its inlining budget runs out, leaving a call that passes the
  vector through memory; extract/replace lane now emit `Vector128.As/GetElement/WithElement`
  directly: fp 60 1565 -> 1340 ms.
- **A memory floor for kwemu's blocks** (`WasmSharedCode.MinimumMemoryBytes`): a block imports
  the kernel's memory with a one-page minimum, so every bounds check kept its clamp; the
  kernel's JitCodeCache vouches for the kernel's declared minimum (about 50 MiB; instantiation
  ensures it, Attach refuses a smaller memory): sha -7 %, fib -9 %, interp -13 %, mem -20 %.
- Inside the kernel, against Node (ms, C# / Node): fib 34 115 / 97, sha 60 1292 / 1147,
  interp 20 270 / 229, mem 30 217-349 / 170, fp 60 705-862 / 531. `dotnet build` on 2 CPUs:
  edits 27-28 then 20.5-23.5 s (from 31.5-32.7), warm no-op 18.7-22.8 s.
- Compiled blocks are named with their store address (`wasm-function[0]@N`), so a profile
  tells them apart.
- Workflow: an image is accepted only by the engine build the image builder loaded; build the
  solution, then `build/build-image.sh`, then build nothing (copy `artifacts/image` into a
  bench's or test's output if it was built before).

Seventh round: what the engine did not handle, and what a block's entry cost.

- **Wide multiply** (caps bit 10): like the FMA, a capability upstream's hosts offer and this one
  did not, so kwemu emitted UMULH and SMULH as four 32-bit multiplies and their carries. The
  engine had no wide arithmetic at all; it now parses, validates, interprets and compiles
  i64.add128, sub128, mul_wide_s and mul_wide_u (`Math.BigMul`, one 64x64->128 multiply), and
  JitHost offers it (`KW_JIT_WIDE_MUL=0` turns it off). `WideArithmeticTests`.
- **The SIMD census** (`COMPUTERWELT_WASM_CENSUS=FILE`, `CompileCensus`): how the IL compiler
  lowered each instruction it compiled. Over kbench and a resumed `dotnet build` no instruction
  took the generic (interpreted) path and every SIMD method but three rare ones (popcnt, two
  extending multiplies) was inlined: SIMD coverage is not where the time goes.
- **Tier0 helpers**: where RyuJIT's inline budget runs out in a large block it calls the WasmSimd
  method instead, and that method ran its Tier0 code (WasmSimd.B, I64x2Splat, F64x2Qfma were
  in profiles, QuickJitted). Every WasmSimd method is now AggressiveOptimization as well, which
  still inlines (checked) and compiles any left call optimized at once.
- **Call sites loaded at every entry**: the prologue loaded each call_indirect/call_ref site
  object (a load, a type check, a spill) into a local; a kwemu block with chaining has a site
  per exit (98 in one fp block), all loaded at every entry. Each is now loaded at its call:
  kbench fp 200 in the kernel 2400 -> 2180-2260 ms; cold `csc` in the SDK container (2 CPUs,
  medians of four) 50.0 -> 45.1 s; the no-op build unchanged within its noise.
- **Typed, not stringly**: the compiler decided fp16, lane kinds and operand kinds of SIMD
  instructions from their names ("f16", "extract_lane", "i8x16"...) and signature strings,
  and found each WasmSimd method by reflection per instruction compiled; `SimdOpcodes` is a
  table by opcode built once (`SimdOpcodeTableTests` checks it against the names). The
  WasmSignature cache's key was a string of the kinds' letters built at every lookup; it is
  the kinds now.

Measured and not kept:

- Bounds checks are the whole kbench mem gap inside the kernel: without them (measurement only)
  mem 150 is 843-861 ms, Node's 815-838 (ours 1010-1040). kwemu's TLB makes every guest access
  three wasm accesses, each checked. A constant-limit check (the memory's size at compile time
  as an immediate, an exact check out of line) was no faster with the slow path inline and 20%
  slower as a call: the branches, not the register or the subtraction, cost. Merging the TLB
  accesses' checks is not exact (the tag load's branch to the miss path comes between them).
- A process-wide "interrupt pending" flag for the back-edge check (one compare instead of two
  dependent loads) would make one tenant's pending interrupt every tenant's slow path: not done.

Workloads from the build (`DotnetBuild run --cmd`): `dotnet --version` (2.4-3 s), the built
program (2.4-2.6 s), cold `csc` of the project (42-52 s), the no-op build (18-24 s); the first
round after a resume is slower (blocks compiled afresh). Rounds vary by 10 %.

Left:

- [ ] Every compiled function's entry looks up its thread's frames through a thread-static
  (a helper call, not inlined, in every kwemu block's prologue); outlined regions take them as
  a parameter already. Passing them to every function needs a parameter in every signature.
- [x] Bounds checks inside the kernel: `GuestMemoryAccess.Wrapped` (eighth round).
- [x] kwemu's FMA through i64s: `kwemu-fma-in-vector-registers.patch` (eighth round). The other
  scalar FP operations still read their operands through i64 locals (their fast-path checks
  work on the bits); setScalar's write is now one register move here (below).

Eighth round: the FP patch, opt-in wrapping memory, and strings and reflection.

- **kwemu's FMA on the vector registers** (`build/kernel-patches/kwemu-fma-in-vector-registers.patch`,
  the kernel rebuilt): fmaFused extracted lane 0 of each operand into an i64 and splatted it
  back before relaxed_madd, and did the same with the result: four moves between the vector and
  integer register files per FMADD. The registers now go in whole (only lane 0 of the result is
  used; lanes do not trap) and the destination is written from the result vector, masked.
  Bit-exact (kwemu's unit tests pass in every configuration: FMA, no FMA, no SIMD, chaining, v2).
  kbench fp 200 in the kernel 2218-2235 -> 2060-2120 ms; V8 under kwemu's harness 1.75-2.5 ->
  1.57-2.04 s. The arena patch's tier test of arena resets now fills the larger arena (it failed
  since that patch: 12000 blocks no longer reset it).
- **setScalar's write** (i64x2.splat, then replace_lane 1 with 0, for every scalar FP result):
  the engine compiles replace_lane 1 with a constant 0 as CreateScalar of lane 0 as a double, one
  register move (vmovq xmm, xmm) where it was an integer zero and an insert.
  `ReplaceLaneWithZeroTests` (a signalling NaN's bits survive).
- **`GuestMemoryAccess.Wrapped`** (opt-in; `LinuxSandboxBuilder`/`ContainerBuilder.WithMemoryAccess`,
  `KernelOptions.MemoryAccess`): kwemu's blocks mask an address into the next power of two of
  the memory's size and add the offset (`WasmSharedCode.WrapMask`), with no check and no branch.
  The mapping is reserved to the power of two plus 1 MiB and Attach refuses a smaller one, so
  every address stays in the guest's own region; an access past the end, a kernel or kwemu bug,
  reads or writes the guest's own bytes or the unused reservation instead of trapping. The
  kernel's memory never grows; its image stays checked; wrapped code has its own JIT cache; a
  restore maps the snapshot's template at the larger size. kbench in the kernel (new kernel):
  mem 150 1041-1081 -> 868-971 ms (V8 815-838), fp 200 2060-2120 -> 1944-1982 (V8 ~1680).
  `WrappedMemoryTests`, `WrappedGuestMemoryTests`.
- **Strings and reflection**: the IL compiler's runtime helpers were looked up by name in a
  dictionary built by reflection (the atomics built the name by concatenation); they are method
  groups the C# compiler binds now. Lane intrinsics came from MakeGenericMethod at every lane
  instruction; the background compiler invoked a private runtime method through MethodInfo.Invoke
  (an UnsafeAccessor now). What reflection remains is one-time MethodInfo lookups by nameof for
  IL emission, and WACS's general host-binding API (arbitrary user delegates), off our paths.
- On the `dotnet build` workloads neither change shows (medians of four, 2 CPUs; old kernel on
  its own snapshot, new kernel on a fresh one): cold csc 44.0 / 46.8 / 47.5 s (old, new,
  new wrapped; ranges 42-48, 45-51, 44-48), no-op build 20.1 / 21.9 / 22.1 s, the built program
  2.4 / 2.7 / 2.6 s. The guest code a build runs is integer and branch code, most of it
  interpreted by kwemu, not kwemu's compiled memory or FP code; the differences are inside the
  spread, and the two kernels ran from different snapshots.

Ninth round: the rest of the FP gap.

- V8's code for kbench fp's hot block (node --perf-prof, perf inject) is the same shape as ours:
  it bounds-checks memory64 accesses too (against code constants), spills vectors around the
  TLB-miss calls, and runs kwemu's flag and range checks. Its hot path is 129 instructions per
  iteration against our 146: 13 more `lea` (our checks compute limit - offset from the length
  register; wrapping memory removes them), 3 more unconditional jumps (RyuJIT lays the TLB-miss
  arm in line, V8 defers it) and a few more spills. The FP instructions themselves match or beat
  V8's (one broadcast load where V8 does mov, vmovq, vmovddup, vpinsrq).
- Tried and not kept: (1) saving only the vectors live across each call (liveness from the
  outliner's analysis) into an address-taken area, so RyuJIT keeps them in registers through the
  loop; it did (xmm28-31, no reloads), and kbench fp got 5 % slower in the kernel and no faster
  under the harness: the stack round trip was not what bounded the loop. Plain local copies are
  undone by RyuJIT's copy propagation, a save area through ldloca by its promotion; only
  volatile accesses survive. (2) kwemu's cached blocks as tiered methods (WasmSharedCode.TieredJit:
  Tier0 with instrumentation, then Tier1 with the real profile): 8 % slower over 2 s and still
  4 % slower over 5 s. (3) A larger outlining budget (30000, 60000): within noise.
- Kept: vector locals are zeroed with Vector128.Zero, not ldloca + initobj (an address-taken
  local is not enregistered); neutral on kbench.
- Where fp stands in the kernel: 2060-2120 ms checked, 1944-1982 wrapped, V8 about 1680.

- [x] Containers (and agent environments, and `docker run`) default to two CPUs where the
      host has four or more cores (`ContainerBuilder.DefaultCpus`); two boot in 96 MiB.
- [x] With four CPUs a restore was slower (13 s, and its first build 40-47 s): the snapshot's
      compiled blocks, put back at once, compete with the CPUs for the host's cores. Without
      them (`COMPUTERWELT_JIT_RESTORE=0` then): 4 CPUs resume 14 -> 6 s, first no-op 42-45 ->
      24-27 s; 2 CPUs resume 10.4 -> 6.1 s, builds equal or a little faster; 1 CPU resume
      9.5 -> 5.6 s, builds a few seconds faster. So it is now opt-in
      (`FromSnapshot(snapshot, restoreCompiledCode: true)`, `KernelOptions.RestoreCompiledCode`);
      snapshots still carry the blocks.
- [ ] The rest of the bounds checks (6.8 against 5.6 s): what is left per access is a
      subtraction, a compare and a branch. Guard pages are not available for a memory64
      (any 64-bit index), and masking would replace the trap with a wrap.
- [ ] A compiled block's entry: the prologue and the register loads, ~30 % of compiled time.
- [ ] Revalidation after every address-space switch (`kw_set_pgd` retires every block):
      ASID-tagged generations in kwemu and the kernel's TLB code.
- [ ] Make a block compile cheap enough that a lower threshold pays: the synchronous
      instantiate (1.5 ms a block on the kernel's thread) and RyuJIT's 18 ms. A cheaper tier
      (a baseline IL emitter that skips the optimizer for blocks, or the interpreter's form
      for cold ones) would let kwemu compile far more of a JIT-heavy guest.
- [ ] `dotnet build` spends ~21 s outside MSBuild with the servers warm: the CLI client, a
      new process each time. More guest CPUs (`--cpus`) would let the servers' first start
      overlap the build.

Tenth round: the code itself, against V8's, block by block (`bench/codegen-compare/`).

`codegen_compare.py run --workload harness|kernel --bench fp:60 ...` profiles a kbench run on
both engines with perf (cpu-clock, only inside the measured run), pairs the code both generated
for the same wasm (kwemu blocks by the SHA-256 of their bytes, the kernel's or harness's
functions by index: V8 runs this repository's kernel through `bench.mjs --kernel`), and writes
per pair both disassemblies with per-instruction samples, hot-path instruction counts, a
histogram of instruction kinds, and a ranking by excess time. Hooks, opt-in: the engine's
`COMPUTERWELT_WASM_MODULE_LOG=DIR` (`ModuleLog`), regions named with their store address
(`wasm-function[N]-region[K]@ADDR`), `BENCH_WINDOW_LOG` in the four bench programs, and a
preloaded `v8-names.mjs` that names V8's blocks by hash. First run (4 vCPU, shared):

| bench | wall ours / V8 ms | compiled wasm, paired: ours / V8 ms | of which kwemu blocks | the module's own functions |
|---|---|---|---|---|
| harness fp 30 | 2663 / 359 | 367 / 295 | 242 / 232 | 125 / 64 |
| harness mem 15 | 1280 / 151 | 157 / 111 | 142 / 102 | 15 / 8 |
| kernel fp 60 | 1113 / 559 | 810 / 531 | 501 / 466 | 309 / 65 |
| kernel mem 120 | 868 / 941 | 834 / 904 | 810 / 887 | 24 / 17 |

- **The blocks are close to V8's**: kbench fp's hottest block 332 / 335 ms in the kernel and
  158 / 169 under the harness; mem's blocks are faster than V8's in the kernel (440 / 469,
  291 / 312). What remains in a block is its entry: the thread-static frames lookup
  (`WasmInstanceData.get_Frames`, 80 ms of the fp run outside any unit), the frame record and
  the guest registers stored to stack slots, where V8's prologue is six instructions (block
  3a267f5c: 46.5 / 29.2 ms, +94 stack loads, +64 stack stores on the hot path).
- **The kernel's own functions are 4-8x V8's** in fp: `.La64.fp.exec` 48 / 12, `runOps`
  38 / 8, `fp.dp2` 35 / 4.8, `decode.exec` 27 / 3.2, `fparith.mulAdd` 23.5 / 3.8,
  `execGeneric` 19.8 / 1.2 ms. All of them ran the code image's ReadyToRun code (292 ms
  `[PreJIT]` against 2 ms of Tier1 rejits): the image is compiled outside the engine's version
  bubble, so every field offset of an engine type is loaded from an indirection cell
  (`mov rcx,[rip+X]; mov r8d,[rax+rcx]`) and accessors are calls through cells, not inlined
  (`MemoryInstance.BaseOf` 26 ms, `ReportStubBlock<MethodCallThunk>` 63 ms, `__tls_get_addr`
  29 ms). Hot-path kinds summed over the top units: +689 stack loads, +474 stack stores,
  +462 lea, +482 mov-imm, +151 indirect calls.
- **The runtime's tiered JIT is busy throughout**: the `.NET Tiered JIT` thread took 1.1 s of
  CPU in the 1.1 s fp run (477 image methods rejitted at Tier1 inside it) and 0.87 s in mem's
  0.87 s, a core of a four-core host, and the hot kwemu functions were still on their
  ReadyToRun code at the end. `DOTNET_TieredCompilation=0` (image code kept, never rejitted):
  fp 60 within noise (985-1116 against 1092-1170 ms).
- Under the harness most of our time is RyuJIT compiling (2.46 s CPU in fp 30's 2.66 s run):
  the harness compiles every block inside the run; V8's Liftoff does it in a millisecond.

- [ ] Compile the code image inside the engine's version bubble (crossgen2 `--inputbubble`
      with Computerwelt.WebAssembly.dll as an input): `KernelImage` already refuses every
      other engine build, so it costs no compatibility, and the image's field accesses and
      small accessors would compile as the JIT's do. Then measure the tiered JIT's rejits again.
- [ ] A compiled block's entry (above, and the ninth round's item).

## The security review: limits a script could get round

Each half of the sandbox was reviewed for ways past its limits, and what was found is fixed with
a regression test that fails, crashes or never returns on the code before it, except where noted.

### Shell  (`SandboxLimitTests`, `BudgetLifetimeTests`)

`ExecutionLimits.MaxMemory` (256 MiB; Strict 64 MiB; Permissive 4 GiB; null is unlimited) bounds
the shell's live state and builtins' work in progress; the virtual filesystem stays under
`FsLimits`. It counts an estimate, so the process can peak at several times it. A new builtin that
accumulates uses `OutputText`, `Budget.HoldMemory` or `CheckAllocation`; a long loop calls
`Budget.Poll`; a regex takes `Budget.RegexTimeout`; anything that runs another command goes
through `Interpreter.EnterNested`. `ParserTimeout` is enforced per parse. A run's budget ends with
the run: what the host sets between runs is not charged to it.

- Not shown failing before: the brace-product, repeated-`**` and glob-charging tests.
- Left: a line of thousands of `exec` words takes seconds and ~390 MB before it is refused.
- Known differences from bash: a circular nameref reads as unset instead of being an error;
  `${@:n:m}` is off by one; `${x//*/z}` replaces twice; three-argument `[ a -a b ]` ignores its
  right side; `printf '\xHH'` above 0x7f writes UTF-8 and `cat` is lossy on binary files.

### Python  (`SandboxReviewTests`, `MemoryMeterTests`)

Host recursion that follows a program's nesting is charged to the one `RecursionGuard`; no module
keeps a depth of its own. Memory is measured by `PyObject.MeasureMemory`, by default over every
field, with shared storage counted once; `MemoryMeterTests` fails for a type that is not accounted
for. `MaxOutputCharacters` is enforced over stdout, stderr and displays. The deadline and
cancellation are checked every 32 instructions and at every builtin, regexes are clamped to the
time left, and gcd and division of enormous integers are refused. Nothing a program's `__str__`,
`__repr__` or properties raise reaches the host, and completion runs none of them.
`ZoneInfo('localtime')` is not a key.

- Known limits: the estimate counts dicts, sets and instances at about half their real size and
  does not see garbage, so a process can briefly exceed it several times over; one uninterruptible
  .NET call can overrun a deadline by a second or two.
- `'{:{}}'.format(a, b)` restarts automatic numbering in the nested field, unlike CPython.

### File systems: limits on the routes around a write

A review of the file systems found routes past `FsLimits` (`FileSystemLimitTests`, `TreeWalkTests`, `RealFileSystemTests`, `RealFileSystemReadLimitTests`, `FileSystemErrorTests`):
- In memory: a file renamed onto itself left the quota; a rename, or a path through a link, passed `MaxDepth`; a directory moved into itself through a link was detached; directories (`MaxDirectories`, 10,000 as upstream) and links were not counted; a truncated file kept its memory; releasing a tree recursed.
- Host files: every `RealFileSystem` over one directory shares a lock, so nothing changes between a path's check and its use; a link out of the root is not moved; `CopyAsync` refuses special files and is capped as it reads; errors never carry a host path; Windows device names and trailing dots or spaces are refused there.
- Commands: `cp -r`, `chmod -R`, `grep -r` and `tree` followed links and charged nothing, so a few links outlasted the timeout.
- Python: `os.remove`, `os.rmdir` and `os.rename` report the refusal, not a missing file.
- Left: another host process, or a root nested in another, is not bound by the lock; a file grown in blocks holds up to twice its counted size; `Glob.cs`'s recursive walk has no stack probe; an in-memory rename still replaces an empty directory with a file and a file with a directory, which upstream refuses; the Windows name rules have not been run on Windows.

### What it cost

The shell corpus is about 5% slower (geometric mean of 96 cases, best of four alternating runs)
and allocates 2% less; subshells, redirections and very small commands pay most, 15–30%, for the
accounting around each command. Python's shared workloads are mostly within noise, up to about 10%
where the interpreter loop dominates. Measured on a machine that was also doing other work.

## Known divergences

| Fixture | Why |
|---|---|
| `id__non_overlapping_lifetimes_same_types.py` | Asserts `id([]) == id([])`: upstream allocates from a heap of recycled slots, so a temporary's id is handed to the next object of the same shape. Here an object's identity is the host runtime's, and the host frees objects when its collector chooses rather than when the last reference drops — so an id is never recycled. Reproducing the assertion would mean either making distinct live objects share an id or forcing a collection inside `id()`, and a sandbox that can make its host collect on demand is a denial-of-service vector. Upstream's own corpus marks the sibling file `xfail=cpython`, so this family tests heap behaviour rather than language behaviour. |

---

## Phase 0 — Groundwork

- [x] Vendor upstream into `.reference/bashkit/` (CI/CD + eval result blobs stripped)
- [x] `CLAUDE.md` — architecture, invariants, Rust→C# idiom map
- [x] `todo.md` — this ledger
- [x] Solution, `Directory.Build.props`, `Directory.Packages.props` (net10.0, nullable,
      warnings-as-errors, central package management)
- [x] Copy upstream spec cases into `tests/spec/`
- [x] `Computerwelt.Emulation.Bash.SpecTests` harness: spec file parser + ratchet runner + `report` mode

## Phase 1 — Core primitives  (`src/Computerwelt.Emulation.Bash/Core/`)

Upstream: `stream.rs`, `error.rs`, `interpreter/state.rs`, `fs/posix.rs`

- [x] `VPath` — POSIX-only virtual path value type (normalize, join, parent, filename,
      extension, absolute/relative, `..` resolution without touching the host FS)
- [x] `StreamData` — byte-oriented stdio payload with lossy UTF-8 view
- [x] `ExecResult` — stdout/stderr/exit code/control flow/truncation flags
- [x] `ControlFlow` — none / break(n) / continue(n) / return(code) / exit(code)
- [x] `ShellException` + error taxonomy (`Error` variants from `error.rs`)
- [x] `ExitCodes` constants (127 not-found, 126 not-executable, 2 usage, 128+n signals)

## Phase 2 — Limits  (`src/Computerwelt.Emulation.Bash/Limits/`)

Upstream: `limits.rs` (73 KB), `profile.rs`

- [x] `ExecutionLimits` — commands, loop iterations, total loop iterations, function
      depth, timeout, parser timeout, input size, output size, work units
- [x] `ExecutionBudget` — shared counters for commands, loop iterations, work units,
      parser fuel, function/nesting depth, wall-clock deadline and cancellation
- [ ] `SessionLimits` + `ExecutionCounters` — cross-exec accounting
- [ ] `MemoryLimits` / `MemoryBudget` — live intermediate byte tracking with leases
- [ ] `ExecutionProfile` presets (strict / default / permissive)

## Phase 3 — Virtual filesystem  (`src/Computerwelt.Emulation.Bash/FileSystems/`)

Upstream: `fs/` (~400 KB)

- [x] `IFileSystem` — async read/write/append/mkdir/remove/stat/readdir/exists/rename/
      copy/symlink/readlink/chmod/set-mtime/usage/limits
- [x] `Metadata`, `DirEntry`, `FileType`, `FsUsage`, `FsLimits`, `FsError` factories
- [x] `InMemoryFileSystem` — full backend (files, dirs, symlinks, modes, mtimes, quota)
- [ ] Symlink loop detection + `O_NOFOLLOW`-equivalent resolution rules
- [ ] `OverlayFileSystem` — copy-on-write lower/upper with whiteouts
- [ ] `MountableFileSystem` — mount table, longest-prefix routing
- [x] `ReadOnlyFileSystem` wrapper (refuses with `ReadOnly`, EROFS, where readonly.rs
      uses PermissionDenied)
- [x] `RealFileSystem` — opt-in host backend with jail root + escape checks (realfs.rs:
      virtual resolution one name at a time, links resolved against the root, no writes
      through a leaf symlink, no link that could lead out, atomic writes via a temp sibling)
- [x] `IRandomAccessFileSystem` (port addition): block reads and writes, truncate; the
      in-memory, read-only and real backends implement it (the 9p server uses it)
- [ ] `ISearchCapable` fast-path for `grep`/`rg`/`find`
- [ ] Namespace / `posix.rs` path-resolution conformance suite
      (`tests/support/filesystem_security_conformance.rs` upstream)

## Phase 4 — Parser  (`src/Computerwelt.Emulation.Bash/Parsing/`)

Upstream: `parser/` (~340 KB)

- [x] `Token` + `TokenKind` (words, literal/quoted/quoted-glob words, operators,
      redirect ops, heredoc ops, keywords)
- [x] `Lexer` — quoting state machine, escapes, `$`-forms, backticks, arithmetic `$((`,
      command subst `$(`, process subst `<(`/`>(`, heredoc collection, line continuation,
      comments, operator maximal-munch
- [x] AST records — `Script`, `Command`, `SimpleCommand`, `Pipeline`, `CommandList`,
      `CompoundCommand` (+ if/for/select/arith-for/while/until/case/subshell/group/
      `[[ ]]`/`(( ))`/coproc/time), `FunctionDef`, `Word`, `WordPart`, `ParameterOp`,
      `Redirect`, `Assignment`
- [x] `Parser` — recursive descent over the token stream, fuel budgeted
- [x] Heredoc `<<-` tab stripping + quoted-delimiter (no-expansion) semantics
- [ ] `select`, `coproc`, `time`, process substitution parsing
- [ ] Parse-error messages and exit code 2 parity (`parse-errors.test.sh`)
- [~] Parse fuel wired; parser wall-clock timeout not yet separate from execution timeout
- [~] `Span` on nodes; not yet complete or used by analysis
- [ ] A subscripted assignment inside a substitution does not parse: `$(m[b]=2; echo x)`
      reports an unmatched `)`, because the scanner that finds the substitution's end does
      not account for the bracket. Found while benchmarking; predates this work

## Phase 5 — Interpreter  (`src/Computerwelt.Emulation.Bash/Interpreter/`)

Upstream: `interpreter/` (~730 KB — the largest single area)

- [x] `ShellState` — variables (scalar/indexed/associative), attributes (export/readonly/
      integer/nameref), functions, aliases, options (`set -e/-u/-x/-o pipefail`, `shopt`),
      positional params, special params (`$?`, `$$`, `$!`, `$#`, `$@`, `$*`, `$_`)
- [x] Scope stack with `local` and dynamic scoping semantics
- [x] `Interpreter` — command lists, `&&`/`||`, `;`, pipelines, subshells, groups
- [x] Control flow — `if`, `while`, `until`, `for`, C-style `for`, `case`
- [x] Function definition + invocation, call depth limits, `return`
- [x] Word expansion pipeline in correct order: brace → tilde → parameter → command
      subst → arithmetic → word split → glob → quote removal
- [x] Parameter expansion operators — `:-` `:=` `:?` `:+` `#` `##` `%` `%%` `/` `//`
      `^` `^^` `,` `,,` `:off:len` `!prefix*` `!name[@]` `@Q/E/P/A/a/U/L`
- [x] Arithmetic evaluator — full C precedence, `**`, ternary, comma, assignment ops,
      pre/post inc/dec, bases (`0x`, `0`, `N#ddd`), variable auto-resolution
- [x] Redirections — `>` `>>` `<` `<<` `<<<` `<>` `>&` `<&` `&>` `&>>`, fd dup/close,
      per-command scoping
- [x] Pipelines with `pipefail` + `PIPESTATUS`
- [x] Globbing — `*`, `?`, `[...]`, character classes, `**` under `globstar`,
      `extglob` (`?()` `*()` `+()` `@()` `!()`), dotfile rules, `nullglob`/`failglob`
- [x] Brace expansion — lists, numeric/alpha ranges with increment, nesting
- [ ] Command substitution trailing-newline stripping + nested quoting edge cases
- [x] `[[ ]]` conditional expressions incl. `=~` regex + `BASH_REMATCH`
- [x] Arrays: indexed, associative, splat, append, slicing, `${!arr[@]}`, `${!prefix*}`
- [x] A scalar operation on an array addresses element 0, both ways round: `x=(a b c); x=z`
      leaves `z b c` and `x+=z` leaves `az b c` (appending an element is what `x+=(z)` is
      for), while `${x+set}`, `${x-…}` and `[ -v x ]` ask whether element 0 exists — so
      `x=()`, an array starting at `x[1]`, and an associative array with no `[0]` are all
      unset although they are declared. Found while benchmarking, when the fork rewrite
      needed the shapes pinned; `VariableStorageTests` covers it, every case checked
      against bash 5.2
- [~] `trap`: `EXIT` and `ERR` fire; `DEBUG` and `RETURN` do not
- [ ] Job control simulation (`&`, `jobs`, `wait`, `%1`)
- [~] `set -e` fires and is suppressed after `&&`/`||`/`!`; the full context list is unverified
- [~] `set -x` emits `+ cmd` to stderr; `PS4` and structured `TraceEvent` not yet
- [ ] Process substitution execution
- [ ] `time` keyword, `coproc`
- [x] `IFS` field splitting with the whitespace / non-whitespace separator distinction

## Phase 6 — Builtins  (`src/Computerwelt.Emulation.Bash/Builtins/`)

~160 commands. `IBuiltin`, `BuiltinContext` and the `ArgCursor` option parser are in
place, along with `ShellHooks` for the builtins that call back into the shell
(`eval`, `source`, `command`, `xargs`, `find -exec`). 71 commands are registered.

### Shell builtins
- [x] `echo` `printf` `true` `false` `:` `exit` `cd` `pwd` `test` `[`
- [x] `export` `unset` `set` `shift` `local` `readonly` `read` `shopt`
- [x] `declare`/`typeset` `alias` `unalias` `type`
- [x] `eval` `source`/`.` `trap` `which` `hash` `command` `getopts` `let`
- [ ] `mapfile`/`readarray` `caller` `times` `wait` `kill`
- [ ] `compgen` `fc` `history` `help` `ulimit` `umask`
- [~] `trap` records handlers; they are not yet fired on EXIT/ERR/DEBUG

### File & directory
- [x] `cat` `ls` `mkdir` `rm` `cp` `mv` `touch` `basename` `dirname`
- [x] `find` `rmdir` `ln` `chmod` `stat` `truncate` `mktemp` `realpath` `readlink`
      `pushd` `popd` `dirs`
- [ ] `tree` `chown` `file` `mkfifo` `less` `du` `df`

### Text processing
- [x] `head` `tail` `wc` `sort` `uniq` `rev` `tac` `seq` `yes`
- [x] `grep` (+ `egrep`, `fgrep`) `sed` `cut` `tr` `nl` `paste`
- [ ] `awk` `column` `comm` `diff` `patch` `join` `split` `fold` `expand` `unexpand`
      `strings` `shuf` `csv` `template` `envsubst` `iconv`
- [ ] `rg` (ripgrep subset)

### Data formats
- [ ] `jq` (full JSON query language — large sub-project) `yq` `tomlq` `json`
- [ ] `base64` `md5sum` `sha1sum` `sha256sum` `od` `xxd` `hexdump`

### Archives
- [ ] `tar` `gzip` `gunzip` `bzip2` `bunzip2` `bzcat` `zip` `unzip`

### Math / misc
- [x] `expr` `env` `printenv`
- [x] `sleep` `xargs` `tee` `id` `whoami` `hostname` `uname`
- [x] `date` `timeout`
- [ ] `bc` `numfmt` `semver` `retry` `watch` `parallel`
- [ ] `clear` `assert` `verify` `dotenv` `glob` `log`

### Network (allowlist-gated)
- [ ] `curl` `wget` `http`

### Optional / feature-gated
- [ ] `git` (virtual git over the VFS) — upstream marks experimental
- [ ] `ssh` / `scp` / `sftp`
- [ ] `python`, `typescript`, `sqlite` embeddings — **out of scope**; upstream delegates
      to third-party Rust engines with no .NET equivalent. Track as "not ported".

## Phase 7 — Public facade  (`src/Computerwelt.Emulation.Bash/`)

Upstream: `lib.rs`, `tool.rs`, `tool_def.rs`, `tool_registry.rs`

- [x] `Bash` — `ExecAsync`, cwd/env accessors, `FileSystem` property
- [x] `BashBuilder` — fs, env, cwd, limits, username/hostname, custom builtins
- [~] `ExecOptions` — arg0, positional params, stdin done; streaming callback not
- [ ] Streaming output callbacks + `IAsyncEnumerable<StreamChunk>`
- [ ] `ExecutionHandle` / host-call protocol (`host_call.rs`)
- [ ] `Hooks` (pre/post command interception)
- [ ] Mounts (`HostMount`, `HostMounts`, `Mount`/`Unmount`)
- [ ] `Credential` injection + redaction
- [ ] `ITool` / `BashTool` LLM contract: description, system prompt, discovery metadata
- [ ] `ToolRegistry`, `ToolDef`, scripted-tool orchestration

## Phase 8 — Analysis, snapshot, network, tracing

- [ ] `ScriptAnalysis` — commands, args, file writes, network reach, *before* execution
- [ ] `Snapshot` — shell state + VFS content graph, chunking, restore
- [ ] `NetworkAllowlist` — per-domain rules, default deny
- [ ] `IHttpTransport` abstraction + `HttpLimits`
- [ ] `TraceEvent` / `TraceMode` structured tracing
- [ ] `LogConfig` + secret redaction

## Phase 9 — Hosting surfaces

- [x] `Computerwelt.Cli` — run a script, `-c`, REPL, with `python` available
- [x] Host commands — `IShellExtension` for a set granted as one unit, `ICommandResolver`
      for a name space too large to enumerate, `DelegateBuiltin` for the one-liner, and
      `WithoutBuiltin` for a deny-list. See *Extending the sandbox* below
- [x] Host commands reach the environment — `BuiltinContext` gained `Environment`,
      `ReadTextAsync`, `WriteTextAsync` and `ReadTextIfExistsAsync`, so custom functionality
      written in C# is a few lines over the sandbox's own filesystem
- [ ] `BuiltinRegistry` — a host-owned registry that can be mutated after `Build()`, for a
      REPL or an FFI binding that registers callbacks at runtime (upstream has one)
- [ ] Hook interceptors (`before_exec`, `after_exec`, `before_tool`, `on_exit`)
- [ ] NuGet packaging metadata, symbols, deterministic build
- [ ] Public API surface tests (`PublicAPI.Shipped.txt`)
- [x] Benchmarks (`BenchmarkDotNet`) mirroring `crates/bashkit-bench` — `bench/Computerwelt.Benchmarks/`
      carries upstream's 96 cases verbatim, plus session, parser, filesystem and Python
      micro-benchmarks and a stopwatch mode for the edit loop. See *Performance* below

## Phase 10 — Hardening

- [ ] Port the 280+ threat-model mitigations (`.reference/bashkit/knowledge/security/`)
- [ ] Property tests for parser/expansion (`proptest_security.rs` equivalent, FsCheck)
- [ ] Fuzz targets for lexer/parser/arithmetic (`fuzz/`)
- [x] Fill in the ratchet to 100 % of non-skipped spec cases

---

## Performance — the Python half, allocation round

Measured with BenchmarkDotNet (`--job short`, MemoryDiagnoser) over `PythonBenchmarks.Run*`
and the new `NotebookBenchmarks`, each a whole `PythonRunner.Run` (so start-up is in every
row), before and after this round on the same container. The sources of each allocation were
found with an in-process `GCAllocationTick` sampler, not guessed.

| Benchmark | Before (mean / allocated) | After (mean / allocated) |
|---|---|---|
| RunHelloWorld | 74 µs / 174 KB | 11 µs / 37 KB |
| RunFibonacci (`fib(18)`) | 3,635 µs / 3,395 KB | 2,698 µs / 62 KB |
| RunCalls | 1,034 µs / 1,122 KB | 699 µs / 172 KB |
| RunNumericLoop | 1,856 µs / 911 KB | 1,558 µs / 500 KB |
| RunTextProcessing | 1,001 µs / 1,015 KB | 884 µs / 767 KB |
| RunMethods (classes, `super`, a property) | 4,561 µs / 6,088 KB | 2,194 µs / 720 KB |
| RunDataclasses | 3,468 µs / 4,624 KB | 1,376 µs / 1,231 KB |
| RunEnums | 1,860 µs / 1,594 KB | 1,410 µs / 544 KB |
| RunMatch | 1,245 µs / 1,124 KB | 1,017 µs / 579 KB |
| RunNumpy | 2,207 µs / 2,474 KB | 1,760 µs / 1,907 KB |
| RunPandas | 1,367 µs / 1,292 KB | 1,188 µs / 765 KB |
| SessionCell | 48 µs / 27 KB | 47 µs / 26 KB |

What changed, by where the bytes were:

- **Hoisted closures.** A lambda capturing a local makes the compiler allocate its closure on
  entry to the declaring method, even when the lambda's branch is never taken. Three such
  sites were on the hottest paths — the coroutine lambda in `CallFunction`, the error-reporting
  LINQ in `BindArguments`, the set lambdas in `Operators.InPlace` — so every call and every
  `+=` paid for one. Each now lives in a method of its own; `+=` also stopped slicing a fresh
  `+` string per execution.
- **Frames.** A plain function's frame cannot outlive its call, so finished frames are kept
  per machine (`_framePool`, at most 256) with their stack and block lists, and their locals
  are rented from `ArrayPool<PyObject?>.Shared` and returned cleared — cleared because the
  pool is process-wide and a slot must never hand one tenant's object to another. Generator
  and coroutine frames are excluded. A call from bytecode reads its arguments off the caller's
  stack as a span; binding copies them before anything can run.
- **Binding.** Positional calls of methods and calls relying on trailing defaults take the
  fast path (defaults read once per function, `PyFunction.DefaultsByPosition`). A method no
  longer copies its class body's cells into a dictionary per call unless its code reads a cell
  (`CodeObject.ReadsEnclosingCells`) — a regression the inheritance round introduced, since
  every method inherits the `__class__` cell.
- **Method calls.** `obj.m(args)` compiles to `LoadMethod`/`CallMethod`: a function found on
  the class (with no `__getattribute__` override and no instance field of that name) is
  called with the receiver as its first argument, with no bound method made; `super().m()`
  likewise, and instantiation passes the receiver to `__init__` through a rented buffer.
  Builtin bound methods no longer wrap their delegate in an arity- or keyword-checking closure
  per bind — `PyBoundMethod` checks itself.
- **Name keys.** `PyDict` takes a plain `string` probe (`PyKey(string)` hashes as the `str`
  would), so instance fields, class members and the MRO walk stop allocating a `PyStr` per
  lookup; `self.x = v` keys the field with the code's cached name. `PyFunction`'s attribute
  dictionary is made on first write.
- **Start-up.** Every standard module is built on first import
  (`StandardLibrary.CreateOnDemand`); host code that needs one goes through
  `VirtualMachine.Import`. The builtins fill the machine's namespace directly, presized.
- **Modules.** numpy's element loops rent their position lists (`NdArray.RentOffsets`); pandas'
  groupby reuses one key buffer instead of a LINQ list, closure and delegate per row;
  dataclass ordering compares field by field instead of building two tuples per comparison;
  `EnterRecursion` and `VirtualMachine.Enter` return structs.

Against CPython 3.13 on the same thirteen workloads (`--vs-cpython`, table in
`bench/Computerwelt.Benchmarks/README.md`): fresh, the sandbox is 5–200× faster than a fresh
`python3` process; warm, pure-Python code is 2–12× slower than CPython's `exec`, numpy 13×,
pandas on par. The interpreter loop itself — calls and boxed arithmetic — is the gap.

Still pointing somewhere: the integer objects a loop over values past the small-int cache
makes (most of `RunNumericLoop`), the strings text processing makes by nature, and the parse
and compile of a session cell, which is most of `SessionCell`.

## Performance — numpy and pandas, SIMD round

Warm ratios against the real packages went from 5–32× to 1.4–1.9× on million-element numpy
work, 3.0× for matrix products (1.6× against single-threaded OpenBLAS) and 3.5× on a 100,000-row pandas frame (table, method and
the accuracy notes in `bench/Computerwelt.Benchmarks/README.md`, "The numeric kernels").

- **numpy element-wise** (`NdSimd.cs`): contiguous operands of 64+ elements, or a scalar,
  go to `TensorPrimitives`; comparisons are `Vector256` compares stored four bools at a
  time; `//`, `%`, `fmod` are typed loops over the exact rule; int/int true division is a
  float loop; int64 times a scalar is a `Vector256` loop (the primitive's scalar form is
  not vectorised). Results are allocated uninitialised.
- **Masks** (`NdSimd.Masks.cs`): `a[m]`, `a[m] = scalar`, `where`, `count_nonzero`, bool
  `sum`, eight mask bytes per test.
- **Reductions** (`Reductions.Simd.cs`): whole array, leading axes and trailing axes, for
  `sum`, `mean`/`var`/`std`, `min`/`max`, `argmin`/`argmax`; `norm` is a dot product.
- **Matrix products** (`LinAlg.Gemm.cs`): packed 8×16 `Vector512` FMA GEMM on AVX-512
  (128-deep strips), 4×8 `Vector256` elsewhere, above 2^14
  multiply-adds, dot products for matrix-vector, row axpys for vector-matrix, i-k-j int64.
  Single-threaded on purpose. LU and the triangular solves update rows with `MultiplyAdd`,
  rounding exactly as the scalar loops did.
- **Strided operands** (`NdSimd.Rows`, `SharedLayout`, `Dense`): a row or column
  broadcast over a matrix runs row by row without a copy; a transposed (dense, permuted)
  operand runs over its memory and the result keeps its layout; anything else is gathered
  once with a strided copy per innermost run.
- **pandas** (`PdCore.cs`, `PdVector.cs`): numeric columns are unboxed arrays, boxed on
  demand; operators, comparisons, `& | ^`, reductions, boolean selection, `Take` and
  single int/float-key groupby read them. `RangeIndex` is unboxed too. The pairwise sum is
  numpy's, now in two vector accumulators, bit for bit.
- **Tiering**: short-loop kernels sat at tier 0 inside the busy interpreter (the pandas
  pairwise sum 80× below its optimised speed), so the port's kernels carry
  `AggressiveOptimization`. `TensorPrimitives` cannot be marked; a host may set
  `TieredCompilationQuickJitForLoops=false` (60–150 ms of start-up for full speed from the
  first call). Nothing in this repository sets it.

The 512-bit GEMM first ran *slower* than the 256-bit one (20 vs 33 GFLOPS): the call after
its loop made the JIT keep the accumulators on the stack. Moving the loop into a call-free
method fixed it (50 GFLOPS); the 256-bit kernel gained from the same split.

Tried and rejected: `x ** y` as `exp(y·log x)` (1.8× faster, but `4.0 ** 1.5` printed as
`7.999999999999998`); spreading GEMM over cores (one tenant's program would take the host's
CPUs).

Still pointing somewhere: allocation — every intermediate of a million-element expression is
a fresh 8 MB large-object array the GC clears and collects, which is most of what separates
`np_elementwise` from numpy now; matrix products past what one core does (the kernel is at
~90% of single-threaded OpenBLAS; the gap left is the work around it); pandas columns built from Python lists, whose cost
is the interpreter; `groupby` on multiple or string keys, which still hashes boxed keys.

## Performance

Measured with `bench/Computerwelt.Benchmarks/`, which carries bashkit's own 96-case corpus
(`crates/bashkit-bench/src/cases.rs`) unedited. Every number below is from one 4-CPU
machine and only compares with the others beside it. The per-case rows are BenchmarkDotNet;
the corpus row is the stopwatch report, which counts a session built per case as upstream's
in-process runner does.

| | before | after |
|---|--:|--:|
| corpus, 96 cases | 41.7 MB | 20.7 MB |
| build a session | 9.18 µs · 27.4 KB | 3.70 µs · 8.9 KB |
| build a session and `echo hello` | 12.5 µs · 32.3 KB | 6.45 µs · 12.1 KB |
| `echo hello` on a warm session | 2.56 µs · 4.7 KB | 1.86 µs · 3.1 KB |
| shell `fib 10` (recursive, substitutions) | 4.19 ms · 5.95 MB | 2.85 ms · 2.76 MB |
| shell `fib 12` | 10.9 ms · 16.2 MB | 7.58 ms · 7.57 MB |
| python `fib(18)` | 6.73 ms · 9.74 MB | 4.02 ms · 3.23 MB |
| python: 500 f-strings and a dict tally | 39.0 ms · 2.90 MB | 1.01 ms · 0.93 MB |

Allocation is where the change is: the corpus makes half the garbage it did. Wall-clock
followed only where allocation was the work — a recursive shell function is 1.4× faster, a
Python one 1.7×, and standing a session up 2.5× — while the corpus's own total time moved
less than this machine's run-to-run spread, because most of those cases are bound by
interpretation rather than by the allocator. The corpus row is therefore given in bytes
only; a time for it would be reporting noise.

What changed, in the order the measurements pointed at:

- [x] **The default command table is shared.** Building a session registered ~160 builtin
      instances into a fresh dictionary; a session that takes the standard set unchanged
      now gets one shared `FrozenDictionary`. Sound because a builtin is already required
      to be stateless and thread-safe — the same instance serves every execution and every
      subshell of one session. Anything the host altered still builds its own table
- [x] **A variable allocates storage only when it needs it.** Every `ShellVariable` eagerly
      built a `SortedDictionary` *and* a `Dictionary`, so a scalar cost four objects. A
      scalar — or a one-element array such as `FUNCNAME` — is now one string field, and the
      map appears when a second subscript does
- [x] **A subshell borrows its parent's variables instead of copying them.** A fork used to
      clone every variable in scope; a forked scope now starts empty and keeps a link to
      the scope it came from, copying a variable in the first time it touches one. Copying
      on *read* rather than on write is what makes it safe without auditing every caller:
      no reference to a parent's variable ever leaves `ShellState`, so no path can write
      through one. `SubshellIsolationTests` states the property in 27 cases, each checked
      against bash 5.2
- [x] **A substitution body is parsed once.** `$(...)` re-parsed its text on every
      execution, so a recursive function re-parsed per call. The parse is kept on the AST
      node — whose lifetime is exactly the script's, so nothing can grow — and every reuse
      is charged the parser fuel the first parse cost, because skipping the work must not
      skip the accounting
- [x] **An inert literal skips expansion.** A word that is one unquoted literal with no
      expansion trigger in it — a command name, a flag, most arguments — is handed back as
      it stands instead of going through field builders, escaping and an unescape pass.
      `SearchValues<char>` answers "does this contain a trigger" in one vectorised scan
- [x] **The word parser has the same fast path**, so a plain word is not rebuilt through a
      `StringBuilder` into a copy of the string the lexer already produced
- [x] **Quoted text is escaped in runs**, not character by character, again via
      `SearchValues<char>`
- [x] **A decimal literal in arithmetic is parsed from the span**, not from a substring,
      and `FUNCNAME` is rebuilt into one buffer rather than a list per function entry and
      exit
- [x] **Python's integer→string guard is a constant.** `BigInteger.Pow(10, 4300)` was
      evaluated on *every* integer that became a string — `str(i)`, an f-string, a `print`.
      Hoisting it made string-producing Python 14–39× faster
- [x] **Python binds an ordinary call directly.** Argument binding allocated a list, a set,
      a dict and two LINQ chains per call and searched `LocalNames` by string per
      parameter. A call with one argument per parameter and nothing to reconcile now fills
      the slots from a table cached on the code object
- [x] **Python shares its small integers** (CPython's -5..256), which identity here already
      made indistinguishable: `1 is 1` is true, so sharing changes nothing observable
- [x] **The Python VM stopped rebuilding what it already knows.** A global's name became a
      fresh `str` object on every read, write and delete; a string re-hashed on every
      dictionary lookup; a frame allocated a closure dictionary whether or not anything was
      captured, and hashed a name against it on every local read. Each is now built once

What the measurements still point at:

- [ ] **A frame per Python call is five allocations** — the frame, its stack, its block
      list, its locals and the argument array. Pooling them is the standard answer and the
      hazard is generators, which keep a frame alive after the call returns
- [ ] **Arithmetic is still parsed per evaluation.** Unlike a substitution body it has no
      AST to cache — the evaluator parses and evaluates in one pass — so caching means
      giving it one. The measurement says the parse is worth about 150 bytes and 0.3 µs of
      an evaluation's ~370 bytes: a 692-line rewrite of a component this heavily specified
      is not worth that, so this stays open rather than half-done
- [ ] **The argument list is copied per command** (`words[1..]`), and `BuiltinContext`
      could take a segment over the expanded words instead. Worth ~50 bytes a command
      against a public shape change
- [ ] **Python's `int` is a `BigInteger`.** A `long` fast path in the arithmetic operators
      would cut what remains of numeric work; the shared small integers took the allocation
      out of it, and what is left is BigInteger's own arithmetic

---

## Deliberately out of scope

| Upstream area | Reason |
|---|---|
| bashkit `typescript` / `sqlite` builtins | Wrap third-party Rust engines (ZapCode, Turso) with no .NET counterpart |
| `bashkit-capi`, `bashkit-wasm`, `bashkit-js`, `bashkit-python` | FFI/binding crates; .NET consumers use the library directly |
| `bashkit-eval` | LLM benchmark harness, not runtime behaviour |
| `bashkit-coreutils-port` | Rust-specific codegen tooling |
| `monty-type-checking` | Wraps [`ty`](https://docs.astral.sh/ty/), an external type checker |
| `monty-js`, `monty-python`, `monty-wasm-runtime`, `monty-proto` | Binding and transport crates |
| `monty-typeshed` | Type stubs, only needed by the type checker |
| CPython compatibility beyond Monty's documented subset | `.reference/monty/limitations/` is the contract for `tests/monty-spec/`. Where this port goes further — inheritance, `match`, complex, the extra stdlib, numpy/pandas — it is an extension with its own fixtures, and it never contradicts a non-xfail upstream fixture. Still out: user metaclasses, `pip`, C extensions, threads, processes, network |

---

# Python interpreter (Monty port)

Upstream reference: `.reference/monty/crates/monty/src/` (~139k lines of Rust).
Acceptance suite: `tests/monty-spec/` — 568 `.py` fixtures whose bodies are `assert`
statements, so a case passes when it runs to completion without raising. Fixtures with a
trailing `TRACEBACK:` docstring or a `# Raise=` comment additionally pin the error
message. `# xfail=monty` marks fixtures upstream itself does not pass.

Monty compiles to bytecode and runs a VM. The port keeps that architecture: both the
startup speed and the snapshot-at-a-call-boundary feature depend on it, and a tree-walking
shortcut would foreclose them.

## Phase 11 — Groundwork

- [x] Vendor upstream into `.reference/monty/` (CI/CD stripped)
- [x] Copy the 568-fixture corpus into `tests/monty-spec/`
- [x] `src/Computerwelt.Emulation.Python/`, `src/Computerwelt.Emulation.Python.Cli/` and `tests/Computerwelt.Emulation.Python.SpecTests/`
- [x] Fixture parser: `assert`-only cases, `# Raise=`, `TRACEBACK:`, `# xfail=` directives
- [x] Ratchet runner + `tests/monty-spec/baseline.json`

## Phase 12 — Front end  (`src/Computerwelt.Emulation.Python/Parsing/`)

Upstream: `parse.rs`, `expressions.rs`, `fstring.rs`, `source_map.rs`

- [x] Tokenizer: significant indentation, implicit line joining, string prefixes
      (`r`, `b`, `f`, `rb`), numeric literals
- [x] Expression grammar with Python's precedence, comparison chaining, walrus,
      conditional expressions, lambdas, starred and keyword arguments
- [x] Statement grammar: assignment and augmented assignment, `if`/`elif`/`else`,
      `while`, `for`/`else`, `try`/`except`/`else`/`finally`, `with`, `def`, `class`,
      `import`, `global`/`nonlocal`, `assert`, `del`, `raise`, `return`, `yield`
- [x] Comprehensions (list, set, dict, generator) with their own scope
- [x] f-strings: nested expressions, `!r`/`!s`/`!a`, format specs, `=` debug form
- [x] Type annotations parsed (and, as Monty does at runtime, ignored)
- [x] Source line and column on every node
- [ ] Remaining parser gaps — 7 fixtures still fail to parse
- [ ] Parse-error messages matching CPython's, since fixtures compare them
- [x] `match` statements (PEP 634) — an extension; see "The notebook round"

## Phase 13 — Compiler  (`src/Computerwelt.Emulation.Python/Compilation/`)

Upstream: `bytecode/` (620 KB — the largest single area)

- [x] Instruction set (60 opcodes) and the `CodeObject` container
- [x] Scope resolution: locals, cells, globals, `global`/`nonlocal`, with the pre-pass
      that makes a name local throughout a function that assigns it anywhere
- [x] Expression and statement lowering
- [x] Control-flow lowering: loops with `break`/`continue`/`else`, exception blocks,
      `with` and its cleanup paths
- [x] Function objects: defaults, `*args`/`**kwargs`, keyword-only, closures, decorators
- [x] Class bodies as functions producing a namespace
- [x] Comprehension lowering into implicit functions
- [~] Generators lower to `Yield`/`YieldFrom`; coroutines do not
- [x] Default values evaluated at definition time in the enclosing scope, so a
      mutable default is shared across calls
- [ ] Constant folding and the peepholes upstream applies
- [ ] Compile-time limits: bytecode size, constant count, nesting depth

## Phase 14 — Runtime  (`src/Computerwelt.Emulation.Python/Runtime/`)

Upstream: `run.rs`, `function.rs`, `heap/`, `heap_data.rs`, `resource_checks.rs`

- [x] The interpreter loop, its frame stack and its block stack
- [x] Exception raising, propagation, chaining (`__context__`, `__cause__`) and
      traceback construction
- [x] `try`/`except`/`finally` unwinding
- [x] Iterator protocol and context-manager protocol
- [x] `print` capture into stdout/stderr buffers rather than a real console
- [~] Resource limits: instruction count and recursion depth enforced; a host
      `CancellationToken` (`VirtualMachine.Cancellation`) interrupts at the next 1024th
      instruction, which is how a host imposes wall-clock limits; memory is not capped
- [~] Generators run on a second, suspendable loop, so a generator holds a live
      enumerator rather than a serializable frame — this is what blocks snapshotting
- [ ] `yield`'s value being sent back in (`gen.send`)
- [ ] `asyncio` and real coroutines
- [ ] Object heap with cycle collection (currently the .NET GC)
- [ ] Tracebacks quoting the offending source line

## Phase 15 — Types and builtins  (`src/Computerwelt.Emulation.Python/Types/`, `src/Computerwelt.Emulation.Python/Builtins/`)

Upstream: `types/` (1.1 MB), `builtins/` (188 KB)

- [x] `int` (arbitrary precision), `float`, `bool`, `NoneType`, `Ellipsis`
- [x] `str` with 40 methods, plus the `%` and format mini-languages
- [x] `bytes`, `list`, `tuple`, `dict` (insertion-ordered), `set`, `range`, `slice`
- [x] User-defined classes, with inheritance (C3 MRO), `super()`, descriptors and
      built-in/exception bases — an extension; user metaclasses remain refused
- [x] Exception hierarchy with CPython's message wording
- [x] `complex`, `bytearray` — extensions
- [ ] `memoryview`
- [x] Dunder dispatch on user classes: `__repr__` `__str__` `__bool__` `__eq__`
      `__hash__` `__lt__` `__len__` `__iter__` `__next__` `__contains__`
      `__getitem__` `__setitem__` `__delitem__`, the arithmetic dunders and their
      reflected forms, `__neg__` `__pos__` `__invert__`
- [x] Builtins: `len` `range` `print` `sorted` `enumerate` `zip` `map` `filter` `sum`
      `min` `max` `abs` `all` `any` `repr` `str` `int` `float` `bool` `list` `dict`
      `set` `tuple` `isinstance` `issubclass` `type` `getattr` `setattr` `hasattr`
      `callable` `iter` `next` `reversed` `round` `divmod` `pow` `hash` `id` `chr`
      `ord` `bin` `hex` `oct` `format` `bytes` `frozenset`
- [x] Arithmetic with Python's semantics: floor division toward negative infinity,
      modulo taking the divisor's sign, `**` promoting to float on a negative exponent

## Phase 16 — Standard library subset  (`src/Computerwelt.Emulation.Python/Modules/`)

Upstream: `modules/` — the permitted set and nothing more.

- [x] `math`, `json`, `sys`, `typing`, `__future__`, `re`, `datetime`, `dataclasses`
- [x] `random`, `csv`, and the rest of `json` — see "Extensions beyond Monty"
- [x] `collections` (`Counter`, `defaultdict`, `namedtuple`, `OrderedDict`, `deque`)
- [x] `itertools`
- [x] `os` and `pathlib` — routed through this repo's `IFileSystem`, so Python and bash
      see one filesystem
- [x] `unicodedata`, `asyncio`, `gc` — `unicodedata` carries its own Unicode 16.0.0 tables
      (categories, combining classes, names, decompositions) and implements normalization
      itself, so no answer depends on the host's ICU or on its globalization mode
- [~] `itertools.count` and `repeat` are bounded rather than infinite, since results are
      materialized rather than lazy

## Phase 17 — Host integration

Upstream: `crates/monty-types/`, `crates/monty-fs/`, bashkit's `builtins/python.rs`

- [x] `ExecutionLimits` and the `PythonRunner` facade
- [x] `Computerwelt.Emulation.Python.Cli` — run a script or `-c` source
- [x] `Computerwelt.Cli` — the product driver, shell plus `python`
- [x] External functions — the only route to anything outside the sandbox, mirroring how
      Monty blocks filesystem, environment and network by default
- [x] `PyDataclass` — the record shape the host boundary passes structured values in
- [x] Host libraries — `PythonLibrary`, built per run and on first import, written in C#
      (`FromFactory`, `FromFunctions`) or in Python (`FromSource`). See *Extending the
      sandbox* below
- [x] Host functions with the environment — `PythonHostContext` carries the run's
      filesystem, working directory, environment, limits and clock, so custom functionality
      implemented in C# runs *inside* the sandbox rather than beside it
- [ ] Host object model: converting between .NET values and Monty objects — host code still
      builds its `PyObject`s by hand
- [ ] Async external functions (`async_call`, `async_fail`)
- [ ] Snapshot and resume at an external-call boundary
- [x] Wire the `python` builtin into the shell, sharing the VFS — the payoff for porting
      both halves. `src/Computerwelt/` adds `python` / `python3` as shell commands, with
      `os`, `os.path` and `open` backed by the shell's `IFileSystem`, and 12 integration
      tests covering both directions plus the isolation guarantees.
- [ ] Share the *budget* too: Python currently gets its own instruction limit rather than
      drawing on the shell's `ExecutionBudget`


---

## Extending the sandbox

Both halves take host extensions, and the two APIs are shaped by the same rule: a host adds
*vocabulary*, never *authority*. Nothing registered here gets a capability the sandbox did
not already have — host code runs under the same limits, against the same virtual
filesystem, with no process, no host disk and no network of its own.

| Point | Shape | Where |
|---|---|---|
| `WithBuiltin` | `IBuiltin`, or a delegate | `src/Computerwelt.Emulation.Bash/Extensibility/DelegateBuiltin.cs` |
| `WithExtension` | `IShellExtension` | `.../Extensibility/IShellExtension.cs` |
| `WithCommandResolver` | `ICommandResolver` | `.../Extensibility/ICommandResolver.cs` |
| `WithoutBuiltin` | a name | `src/Computerwelt.Emulation.Bash/BashBuilder.cs` |
| `PythonRunner.Libraries`, `PythonOptions.Libraries` | `PythonLibrary` | `src/Computerwelt.Emulation.Python/Extensibility/` |
| `PythonRunner.HostFunctions`, `PythonOptions.HostFunctions` | `Func<PythonHostContext, PyObject[], PyObject>` | `.../Extensibility/PythonHostContext.cs` |
| `WithPlaywright` | a `PlaywrightSession`, a `PlaywrightScope`, or a `Func<PlaywrightScope>` | `src/Computerwelt.Playwright/PlaywrightExtensions.cs` |
| `VirtualMachine.WhenRunCompleted` | an `Action` | `src/Computerwelt.Emulation.Python/Runtime/VirtualMachine.cs` |

### The four decisions worth recording

**A resolver is consulted last.** After shell functions, after registered commands, and
after the search for a script in the virtual filesystem — the same order upstream's
`CommandResolver` uses. It can therefore fill an open-ended name space without being able to
shadow anything that already exists, and the cost is that its names are not enumerable:
`type`, `command -v` and `Bash.BuiltinNames` do not list them. That is the honest report,
since the host cannot enumerate the space either.

**Withholding is applied after every registration.** `WithoutBuiltin` runs last in `Build()`,
so the order the host called things in cannot matter and an extension cannot re-grant a name
the host took away. The name ends up absent rather than present-and-refusing, which is the
posture the rest of the sandbox takes: a capability that was never registered is a much
stronger property than one that is registered and guarded.

**A Python library is a recipe, not a module.** `PythonRunner.Modules` hands one object to
every run; that is right for a constant table and wrong for anything a program can mutate,
because one tenant's state would become the next one's. `Libraries` asks for a fresh module
on first import of each run — which is also the only moment at which a library *written in
Python* can be built, since running its source needs the machine that is asking. Lazy
resolution goes through `VirtualMachine.ModuleResolver`; a name no library claims is still
`ModuleNotFoundError`, so the importable set stays the closed list the host wrote.

**Host C# is handed the environment, not a way to find one.** `BuiltinContext` and
`PythonHostContext` carry the same set — the virtual filesystem, the working directory, the
environment, the limits, the clock — and both read it live, so a `cd` the script performed
is where host code finds itself. `PythonHostContext.RequireFileSystem` turns "there is no
storage" into a Python `OSError`, because a host exception reaching a sandboxed program is
the sandbox leaking rather than an error the program can handle. Nothing compiles C# from
inside a script: host code is registered by the host, before the session is built.

### Coverage

| Suite | Cases |
|---|---|
| `Computerwelt.Emulation.Bash.Tests/ExtensibilityTests` | 22 — dispatch, override, withholding, resolver ordering, budget charging, the context helpers, two sessions sharing one command |
| `Computerwelt.Emulation.Python.Tests/ExtensibilityTests` | 27 — host and source libraries, host functions over a filesystem, per-run freshness, laziness, cycles, a library that will not compile, limits |
| `Computerwelt.Tests/ExtensibilityTests` | 12 — a host command, a host library and a host function over one filesystem |
| `Computerwelt.Playwright.Tests` | 57 — the navigation policy on its own, 22 browser scenarios written as Python, 5 on what happens to a context when the script that opened it stops caring, 11 on scopes, resolvers, captures and the installer, and 6 on the Landlock sandbox |

`samples/Computerwelt.Sample.Extensibility/` is every point in one runnable program.

Eleventh round: where a build's guest time goes, and the kernel image.

- A no-op build's guest threads (2 CPUs, by kernel function, names from the module's name
  section): kwemu's interpreter runOps ~30 %, compiled blocks 23 %, kw_run 14 %, decoding
  (Blocks.validate, decode, markChunks, lookupSlow) ~13 %, the kernel's task switch 6 %. The
  background compilers used as much CPU as a guest CPU (1300 blocks in the first build).
- runOps' dispatch per guest instruction, as compiled: the op load's bounds check, the kind byte,
  a jump table, the op pointer spilled, and the interrupt check at the loop's back edge (~5.5 %
  of runOps: the spilled instance pointer reloaded, then two dependent loads). A function with a
  loop now keeps its stack guard in a local (one load).
- The image is compiled with the engine in its version bubble (build-image.sh, --inputbubble):
  outside it every engine field offset was an indirection cell and every accessor a call, and the
  kernel's functions ran 4-8x V8's until Tier1 replaced them (bench/codegen-compare). Boot to
  first exec 653-696 -> 536-623 ms; kbench fp 60 in the kernel 1081-1089 -> 853-886 ms (JIT on),
  7182-7591 -> 6573-6594 (interpreted); long interpreted runs unchanged (runOps reaches Tier1
  either way). `--opt-cross-module` alone measured no gain.
- The dotnet build workloads, this round against the round before (2 CPUs, medians of four):
  csc 48.7 -> 44.8 s (ranges 43-54, 43-50), no-op build 21.7 -> 21.2 s, the built program 2.7 ->
  2.6 s: inside the spread.

Left:

- [x] runOps against V8's code for it (bench/codegen-compare, kernel workload with kwemu's JIT off).
- [x] The Tier1 rejits of image methods take a core during a run; with the bubble image they may
  matter less: measure a build with DOTNET_TieredCompilation settings for the host.
- [x] A block's entry looks up its thread's frames through a thread-static (a helper call).

Twelfth round: the interpreter against V8, and memory 0 after a call.

- bench/codegen-compare `--no-jit` (kwemu's JIT off on both sides), kbench sha and interp in the
  kernel: runOps is at V8's speed (765 ms against 775 for sha 5; hot path 846 instructions against
  835). What is left is kw_run (1.3-1.5x V8), and in it the reload of memory 0's base and size
  after each call to runOps: five dependent loads (the memories array, its bounds, the instance,
  its mapping, the length).
- WasmSharedCode.FixedMemory0: memory 0 never changes size or moves (mapped, maximum = size;
  Attach refuses anything else). Its base and size are re-read after a call from two fields of
  WasmInstanceData. Keeping them from entry instead, live across calls, measured 1-5 % slower:
  RyuJIT spills such a value at its definition, and runOps' hot loop then reloads it from the
  stack. The kernel, its image and kwemu's block cache set it (an image compiled with it loads
  only into shared code with it). Interpreted kbench in the kernel: interp 20 1392-1481 ->
  1328-1378 ms, sha 30 4867-4965 -> 4694-4924; with kwemu's JIT, neutral to a few % better.
  dotnet build workloads (2 CPUs, six each): csc median 48.4 -> 46.3 s, no-op 20.4 -> 19.2 s.
- Loading a bubble image against another build of the engine is a fail-fast (MVID mismatch), not
  the refusal it was: the test host died on a stale image. KernelImage now reads the image's
  engine id from the file before loading it (WasmCodeImage.MatchesEngine).
- Host tiering, same tree, six runs each (csc / no-op medians): default 43.9 / 18.4 s;
  DOTNET_TieredCompilation=0 48.0 / 21.0 s; DOTNET_TieredPGO=0 44.4 / 18.9 s. The Tier1 rejits pay
  for the core they take: the default stays.
- The thread-static frames lookup at a function's entry is under 0.1 % of a build's profile: left.

Left:

- [ ] kw_run's remaining excess over V8 (1.3x): spills around the call to runOps.
- [ ] The interpreter now matches V8; what separates a build from Node is kwemu itself running
  77 % of guest instructions interpreted: any further large gain is in kwemu (its decoder, its
  promotion of hot code), a kernel patch and rebuild.

Thirteenth round: inside kwemu, the blocks checked again after every process switch.

- Counters (stats kernel, 1 CPU, steady no-op build): 5.26 G guest instructions (68 %
  interpreted), 181 M interpreted blocks, 25 M slow lookups, **21.7 M blocks checked again**
  (raw words compared, `Blocks.validate`) against 3.5 M decoded. Profile of the release kernel:
  `Blocks.validate` 7.4 % of the guest threads' time, `Blocks.decode` 5.3 %, lookupSlow and
  markChunks 2.5 %, runOps 29 %, compiled blocks 27 %, kw_run 15.5 %.
- `kw_set_pgd` dropped the whole TLB: every block after a switch between processes was checked
  again. kwemu now keeps the exec TLB of the address space it leaves (8 copies) and puts it back
  when that space returns under the same TLB generation, which the kernel takes anew for an mm at
  every flush of it, loaded or not (`build/kernel-patches/kwemu-xtlb-kept-across-switches.patch`,
  with a patch added to the Linux series; `kw_set_pgd(cpu, pgd, gen)`, ABI 8). Every path that
  retires live generations reaches the copies (code stores, marks lost or evicted, IC IVAU, the
  code epoch, host reset, kw_flush_tlb_all, a flush during a compile); a kwemu unit test covers
  them. 90 % of switches find their copy; checks 21.7 M -> 14.7 M.
- The rest were refills: 512 exec-TLB entries hold less than the code a build runs, and each
  refill checks every block of its page again. 2048 sets of two: checks 6.9 M, exec walks 1.5 M ->
  0.46 M. Copying 128 KiB at each switch then cost more than it saved where processes switch
  constantly (a pipe 7 % slower), so a log of the sets filled since the switch bounds a switch's
  work (save, restore, clear, and the retire scans) to those.
- Release kernel, same engine and image build (`bench/Computerwelt.Unkernel.Benchmarks --kernel`,
  1 CPU, eight runs): spawning `ls` 600 times ~940 -> ~820 ms, `yes | head -c 30M | md5sum` ~3700
  -> ~3570 ms, `seq | sort` unchanged; 2 CPUs within noise. `dotnet build` (2 CPUs, fresh
  snapshots, nine each): no-op 25.6 / 26.1 s, csc 43.4 / 43.3 s: no change. Shipped: the kernel
  (`kernel/unkernel.wasm`), its pins and README.
- Lessons for measuring: the stats kernel exaggerates the slow paths (it showed 13-15 % for the
  first version, which the release kernel did not), and a snapshot's state moves a no-op build by
  more than any of this (16-20 s on one snapshot, 25-30 s on a fresh one of the same kernel):
  compare fresh snapshots, or kernels in the Benchmarks project, which needs no snapshot.

Left:

- [ ] Decoding (5 % of a build): 3.4 M blocks a no-op build, 46 nursery resets.
- [x] kw_run's per-block dispatch (15 % of a build's guest time in the profile): tried and not
  kept. runOps went on into the next decoded block where `run` would only interpret it (cached
  and trusted, fits the budget, not compiled nor at the end of its countdown, nothing pending),
  doing the accounting `run` does between blocks (passes, side-exit refund, charge, countdown,
  the interrupt and epoch poll); kwemu tests passed. Kernels in the Benchmarks project, 1 CPU,
  kwemu's JIT off (where it matters most): inlined into runOps, sha 3.18 -> 3.35 s and sort
  10.1 -> 10.45 s (runOps' dispatch loop got worse code); as a call, every workload within noise.
  A call into the chaining costs what the return to `run` did, and the part of kw_run's share
  that was the memory base reloaded after each runOps call went with FixedMemory0 (twelfth round).
- [x] With 2 CPUs the copies are dropped at every code epoch (IC IVAU by the guest's .NET JIT on
  the other CPU); per-page retiring instead of retireAll would keep more of them. Tried and not
  kept: each bump recorded its page in a ring of 64 (a seqlock per slot), and a CPU catching up
  retired only the pages it held decoded code on, or everything when the ring had wrapped or a
  slot was torn (kwemu tests passed, a new one for both paths). `dotnet build`, 2 CPUs, fresh
  snapshots of each kernel, nine runs: no-op 26.1 -> 30.0 s, csc 41.8 -> 45.0 s, every no-op run
  of it slower than every one without; the shell workloads (no IC IVAU) unchanged. Why it is slower
  is not known: a guess is that blocks kept trusted across a JIT's bumps keep chained compiled
  regions that retireAll used to break, or that the catch-ups' scans (up to 64 pages over the log
  and the copies) cost more than they save.

Fourteenth round: measured again from scratch, and kwemu's JIT costs a dotnet build more than it saves.

- Fresh profile, steady no-op build, 2 CPUs (current kernel and engine): the guest-CPU threads 68 %
  of the process's samples, the block compiler 16 %. Inside the guest threads: runOps 33 %, compiled
  blocks 27 %, kw_run 14 % (half of it the block-table lookup: stalls after the table loads, the
  table 7 MiB), decoding 7.7 %, validate 4.2 % (7.4 % before the exec-TLB change),
  CallIndirectMiss 1.8 %, __tls_get_addr 1 %.
- **kwemu's JIT off** (COMPUTERWELT_KWEMU_JIT=0, both CPUs; nine runs each, fresh snapshot): no-op
  build 26.0 -> 21.4 s, csc 40.6 -> 35.7 s, host CPU 75 -> 44 and 108 -> 72 CPU-s. Same snapshot,
  profiled: with the JIT the guest threads used 24.5 CPU-s against 15.1, the compiled blocks taking
  more samples than the interpreter time they replaced, and the compiler thread 12 CPU-s more. On
  kbench (long loops) compiled code is 4-7x the interpreter and on busybox pipelines 2-4x, so the
  JIT is right there and wrong for a build's spread of lukewarm blocks.
- Why compiles are dear: the compiler thread's CPU is 86 % RyuJIT (optimizing; ~20 ms a module,
  modules ~9.5 KiB of wasm), 5 % CLR, 2.4 % our wasm -> IL, 1.6 % Reflection.Emit. The prologue of
  a compiled block is ~19 % of compiled-block time (thread-static frames lookup through a helper,
  frame push, stack check).
- Compile threshold: kwemu lets a slow host raise it 2x at most (max_cost_shift = 1, tuned on Node,
  ~1 ms a block). With the cap at 2^4 (a kwemu patch, kept out: scratchpad
  kwemu-z2-cost-shift.patch) and KW_JIT_COST pinning the host's answer, 2 CPUs, six runs each:

  | threshold | no-op build | csc |
  |---|---|---|
  | 2^18 (now) | 26.2 s | 41.0 s |
  | 2^19 | 22.9 s | 38.3 s |
  | 2^20 | 22.3 s | 37.3 s |
  | 2^21 | 21.0 s | 33.6 s |
  | JIT off | 21.4 s | 33.2 s |

  And busybox, 1 CPU (2^18 / 2^21 / off, ms): kbench interp 148 / 165 / 705, sort 5.1 / 5.8 /
  10.6 s, a shell while-loop 1.75 / 2.2 / 2.6 s, yes|head|md5sum 6.4 / 6.2 / 14.6 s, gzip 390 /
  380 / 1780, spawning ls 960 / 855 / 810. A higher threshold trades the two: not decided.
- RyuJIT's Tier 0 as a cheap first tier (blocks as tiered methods of a dynamic assembly): only
  blocks without explicit tail calls start at Tier 0 (kwemu's return_call made most of them
  "Optimized" at once; KW_JIT_TAIL=0 lets 308 of 310 start at Tier 0). With it, 2 CPUs, six runs
  each: no-op build 26.9 -> 30.3 s, csc 44.8 -> 47.1 s, more host CPU: Tier-0 code runs slower than
  kwemu's interpreter and hot blocks pay for Tier 1 anyway. Tail calls themselves cost nothing
  measurable. Not kept.
- dotnet/runtime#127203 (DynamicMethod compiles >10x slower since .NET 10 preview 7, fixed in 11.0.1):
  not ours. 11.0.1 against rc.3, same binaries: 21.8 / 21.4 ms of compile CPU per block, builds
  within noise.
- Wasmtime (studied, read-only): not usable as the kernel's engine (the kernel stacks run as
  blocking host threads interleaved on one instance, which its per-store LIFO activation state
  cannot hold). Portable ideas, ranked: a lighter prologue (no frame bookkeeping in leaf code),
  call_indirect through a funcref side array with canonical type ids checked inline, a cross-process
  cache of compiled blocks, a cheaper instantiate for kwemu's fixed module shape, a constant bound for
  a fixed memory in code compiled at run time.

Left:

- [x] Pick the JIT policy: 2^20 (fifteenth round).
- [x] Make compiled blocks cheaper to enter: the prologue, fifteenth round; the call_indirect side
  array, sixteenth round.

Fifteenth round: the JIT threshold at 2^20, and frameless leaf functions.

- Threshold: build/kernel-patches/kwemu-host-cost-shift.patch (max_cost_shift 1 -> 4) in the shipped
  kernel, and JitHost answers 4 (2^20) while its compiles are slow (`JitHost.SlowCost`).
- Frameless functions (Wasmtime's and V8's leaf frames; LiftoffCompiler.Frameless): a function that
  calls nothing but in tail position, has no exception handlers, no outlined regions, nothing
  inlined and fewer than 1024 locals skips the frames lookup, the stack check and the frame record.
  Traps and the interrupt check push its frame from the code and position they are handed
  (RuntimeWasm.PushFramelessFrame). The flag goes with shared code and the code image (format 3).
  33 of the 50 functions compiled at run time in kbench qualify. COMPUTERWELT_WASM_ALWAYS_FRAMES=1
  turns it off.
- Measured on a fresh snapshot of the new kernel, 2 CPUs, three interleaved passes of three runs
  (medians of nine; host CPU-s in brackets):

  | | no-op build | cold csc |
  |---|---|---|
  | both (shipped) | 23.1 s (65) | 37.5 s (79) |
  | frames always kept | 23.6 s (65) | 39.5 s (84) |
  | threshold 2^18 | 23.6 s (68) | 41.2 s (104) |

  The threshold takes csc 9 % faster with a quarter less host CPU; the frameless prologue about 5 %
  on csc. The no-op build moved within its spread (18.8-28.1 s) this time, less than the sweep's
  26.2 -> 22.3 s. kbench (long loops inside a block, few entries): frameless within noise, as in the
  eleventh round.

Sixteenth round: call_indirect through a side array of each table (Wasmtime's funcref array).

- TableInstance.CallTargets: per slot, the function address it held, its code and the hash of the
  type it was checked against. A site's miss into another instance finds the entry inline instead of
  calling CallIndirectMiss (an engine lookup and a rewrite of the site's cache). An entry holds only
  while its slot holds the same function, its type hash is the site's, and its code was not
  released, so table writes need no hook. COMPUTERWELT_WASM_NO_CALL_TARGETS=1 turns it off.
- It is used: one no-op build made 85.2 M calls through the side array against 68 K misses
  (1,901 entries made).
- Measured (fresh snapshot, 2 CPUs, three interleaved passes of three, medians of nine): no-op
  build 21.7 s with it, 21.6 s without; csc 35.9 s / 36.2 s; host CPU 59 / 60 and 76 / 77 CPU-s.
  No difference this measurement resolves: the miss path was 1.8 % of the profile, and runs spread
  about 10 %.
  Kept: it removes 85 M runtime calls a build, in about 60 lines.
- Fresh profile after the threshold (steady no-op build, 2 CPUs): the block compiler 1.5 % of the
  process (16 % before); in the guest threads runOps 39 %, compiled blocks 20 %, kw_run 16 % (stalls
  after its block-table loads), decode 6 %, validate 5 %.
- Huge pages (KernelOptions.HugePages, WithHugePages, --huge-pages; opt-in): the guest's memory was a
  shared file mapping in 4 KiB pages (ab8b58d: pageable without swap), and shared mappings get no
  transparent huge pages here (shmem_enabled never; a file on a disk file system never). With it the
  memory is private anonymous memory with MADV_HUGEPAGE, and a restore copies the snapshot's used
  chunks into it (~0.2 s for 650 MiB) instead of mapping them copy-on-write. Two measurements, fresh
  snapshot, 2 CPUs, interleaved, medians:

  | | no-op build | cold csc | host CPU (csc) |
  |---|---|---|---|
  | file mapping (default) | 20.9 / 21.3 s | 35.0 / 35.7 s | 74 / 76 |
  | huge pages | 18.9 / 21.0 s | 32.7 / 33.5 s | 69 / 72 |

  (first: an experimental version, eight and nine runs; second: the committed one, nine each.) csc 6-7 % faster in both, the no-op build 10 % in the first and
  within noise in the second. Fresh boots (kbench, busybox): kbench mem ~10 % faster, the rest within
  noise. Off by default for what it gives up: memory the OS pages out without swap, and pages shared
  between forks of one snapshot. A host whose tmpfs gives shared memory huge pages could keep the file
  mapping instead (BackingDirectory on such a tmpfs, madvise on the mapping): not testable here.
  Containers turn it on by default (ContainerBuilder.WithHugePages); off Linux it changes nothing.
- Four guest CPUs now beat two on this four-core host: kwemu's compiles, which competed with the CPUs
  for the host's cores in the fifth round, are 1.5 % of the process at 2^20. Snapshots of each,
  huge pages, three interleaved passes of three, medians of nine (host CPU-s):

  | | 2 CPUs | 4 CPUs |
  |---|---|---|
  | cold csc | 35.8 s (76) | 21.7 s (84) |
  | edit build | 23.9 s (50) | 18.0 s (68) |
  | no-op build | 19.5 s (54) | 18.6 s (68) |

  The first build before the snapshot: 59.8 s on four (111 s on two, before huge pages).
  ContainerBuilder.DefaultCpus is now four on hosts of four cores or more (was two), and so is the
  agents' default, which is the same.
- The largest single stall left: kw_run's block-table lookup, the tag loads of a set's two ways (a
  cache miss each, often on two lines: 56-byte blocks, 112-byte sets), ~36 % of kw_run's samples and
  ~6 % of a build. Keeping a set's two tags in one cache line is a kwemu layout change (Block is
  extern and the JIT emits its offsets): not done.

Seventeenth round: the block-table lookup, measured before changing it.

- Counters for which way serves a lookup (a counters kernel; no-op build): way 0 115.9 M, way 1
  123.8 M, slow 13.0 M of 252.4 M blocks (the edit build and a second no-op the same). The ways are
  filled alternately and way 0 is tested first, so the two stall spots in kw_run's annotation read
  as: wait for way 0's line, mispredict, wait for way 1's.
- Tried and not kept: both ways' tags loaded and tested before a branch (a kwemu patch). Profiled
  on the same 15 s of a no-op build, kw_run took as many samples as before (5,426 against 5,413),
  the stall now at the first compare (41 % of kw_run's samples, 32 % over two spots before): the
  cost is the first touch of the set's line, which kw_run needs anyway for the block's other
  fields, and speculation already overlapped the second load. dotnet build, 4 CPUs, nine runs
  (each kernel on its own snapshot): no-op 19.6 -> 18.7 s, csc 23.3 -> 22.7 s, edit 19.2 -> 18.2 s,
  ranges overlapping; fresh boots (no snapshot, kernels swapped), four pairs: sort -2.7 %, sha256
  -5 %, kbench mem +8 %, interp +5 %, fork+exec +20 %, the rest within 3 %. No consistent gain.
- So the padding to 64-byte blocks proposed above would not help either: the miss is the block's
  own line, touched by every dispatch that is not chained. What would: fewer lookups (more of the
  dispatch staying in compiled code), or a table whose hot part stays in L2 (2 MiB a core here;
  the table is 7 MiB since kwemu-wider-block-table.patch, which cut decodes by three quarters).

Eighteenth round: the interpreter (runOps), measured.

- Where runOps' samples go (steady no-op build, 2 CPUs): the dispatch (advance 16 bytes, load the
  op, range check, one shared indirect jump) 18.7 %, of which the interrupt check before every op
  ~3 % (the stack guard reloaded from a stack slot) and the op load's bounds check ~1.5 %; the
  function's prologue ~12 %, since runOps is entered once per interpreted block (250 M times a
  build): its frames looked up through a thread-static read (__tls_get_addr on Linux), the stack
  checks and the frame record.
- A bench for engine changes on the interpreter alone: fresh boots, 1 CPU, kwemu's JIT off
  (COMPUTERWELT_KWEMU_JIT=0), base and experiment interleaved; identical builds differ by at most
  2.5 % in median over three pairs.
- Upper bound of the thread-static read: one frames object for every thread (an experiment, unsound
  with several threads): kbench fp -16 %, fork+exec -31 %, gzip -8 %, stdin -6 %, interp -6 %,
  sort -5 %, sha -5 %.
- WasmInstanceData.ActiveFrames (kept): a CPU's instance runs one kernel stack at a time, and each
  stack declares its turn (EnterThread) when it starts and whenever Park returns. A prologue takes
  the active frames when the address of its own frame lies in their thread's native stack
  (CompiledFrames.StackLow/StackSize, from pthread_getattr_np and the like when a context is bound
  to a thread): live threads' stacks never overlap, so they are its own and so is the stack limit;
  otherwise it looks them up as before. A cache filled by any thread was rejected: a dead thread's
  frames could match a new thread on the reused stack, with a stack limit that is not its own.
  Interpreter-only: fp -10 %, stdin -5 %, gzip -4.5 %, stdout -4 %, sort -3.4 %, interp -2.7 %;
  sha and fork+exec unchanged (less than the bound). runOps' prologue went from ~12 % to 2.5 % of its
  samples during kbench sha, __tls_get_addr from 1 % to 0.01 % of the process. dotnet build (4 CPUs,
  same binaries, COMPUTERWELT_NO_ACTIVE_FRAMES=1 against without, nine runs): no-op 17.3 / 16.8 s,
  csc 21.4 / 21.7 s, edit 17.0 / 17.6 s, within the spread.
- Left in the dispatch: the per-op interrupt check (a local that stays in a register, or a check
  every N ops: kwemu's own budget already bounds a block), and the single indirect jump (a
  dispatch replicated at the end of each case, so each op kind predicts its successor).
- Testing note: `dotnet test` with a build can recompile Computerwelt.WebAssembly, after which the
  copied code image is refused ("compiled by another build"): build, build-image, copy, then test
  with --no-build.
- Upper bound of removing the per-op interrupt check altogether (an experiment, unsound: a guest
  loop could no longer be interrupted): interpreter-only workloads mostly within the 2.5 % noise
  (interp +2 %, sha 0, mem 0, gzip 0, fp -2.3 %), a few faster (fib -7.9 %, stdin -4.9 %, sort -3.7 %).
  A cheaper check would recover part of that: not pursued.
- The ceiling for all engine work on the interpreter: kwemu's own harness, kbench with kwemu's JIT
  off, on three hosts (ms, second runs):

  | | native x86-64 (ReleaseFast) | Node 24 / V8 | this engine |
  |---|---|---|---|
  | fib 34 | 355 | 558-577 | 657 |
  | sha 60 | 6,020 | 9,688-9,817 | 9,496 |
  | interp 20 | 1,000 | 1,468 | 1,374 |

  This engine runs kwemu's interpreter as fast as V8 (fib 15 % slower), and native code is
  1.37-1.85x faster than either: the most that dispatch, register allocation, bounds checks and the
  rest could give back together. A dispatch duplicated at every handler (runOps has one back edge,
  `br $label`, after a shared continuation) would take part of it, and V8 does not do it either.


A correctness review of the session's work (five independent reviewers, read-only, each finding
confirmed by running it or by reading; the critical ones checked again before fixing).

- Fixed, critical (each with a regression test that fails on the old code):
  - Wrapped memory (`WasmSharedCode.WrapMask`): an access whose address was already checked
    (a bounds fact on its local) skipped the mask, so a second access from the same local reached
    past the reservation. A wrapped access now neither records nor uses facts. And the tail test
    (`offset + size <= WrapTailBytes`) could overflow for an offset near 2^64: written as
    `size <= WrapTailBytes - offset` after `offset <= WrapTailBytes` (`WrappedMemoryTests`).
  - Frameless and probe-free functions were chosen by local count alone, while a function's frame
    also holds its operand stack (on the IL evaluation stack, which RyuJIT spills): a deep-operand
    function could overflow the host thread's stack without a check. The compiler now estimates
    the frame (locals by type, inlined callees' too, and the operand stack's peak); over 16 KiB a
    function keeps its frame and stack check, over 48 KiB it is left to the interpreter
    (`LargeFrameTests`).
  - Atomics on memory32 cast the effective address to `int`: past 2 GiB they wrapped negative and
    reached before the memory (wait/notify, rmw, cmpxchg, interpreter and compiled; SIMD lane
    loads too). Addresses stay `long` throughout (`HighAddressAtomicsTests`, a 2.5 GiB memory).
- Fixed, important:
  - `JitCodeCache`: a module compiled for one CPU was offered to the next as already validated
    before its first instantiation had succeeded; it is now marked validated only once one has
    (`JitCodeCacheTests`).
  - The exec-TLB patch: an op-arena reset freed blocks the saved copies still named (now dropped
    with it); the generation bump lacked a full barrier; and switching to an mm while this CPU's
    TLB was marked stale cleared the mark without flushing. Kernel rebuilt (kwemu's suite passes in
    every configuration).
  - CPUs beyond what guest memory holds (48 MiB of kwemu state each past the first, then) left the guest
    out of memory at boot: capped, reason `memory` (`CpuLimit_CapsCpusByMemory`). Docker's minimum
    `-m` is the container's (96 MiB), and a refused option releases its machine slot.
  - A restore refused by its checks left the mapped memory held: the boot now holds its use only
    while the first stack starts.
  - virtio-gpu: commands over 1 MiB are refused before being copied, at most 4096 resources and
    256 MiB of host copies (`Commands_AndResources_AreBounded`); the GL link takes messages up to
    64 MiB (upstream: 512) and at most 8 links.
- Fixed, minor: a late GPU answer is not written into a queue the driver replaced; a snapshot's
  virtqueues pass the checks the guest's own setup does; frame-size arithmetic in `Display` is
  checked; `HeadlessGles` sets its result when the driver throws, survives `Dispose` from a work
  item, and terminates the shared surfaceless display only with its last context; a kernel stack
  thread withdraws its frames from `ActiveFrames` as it ends; `ContainerBuilder.StartAsync`
  disposes the store and sandbox it made when it fails before the container owns them. Huge pages
  are off again by default for containers (the file mapping pages out without swap).
- Left, documented: per-connection reply queues on vsock (GL, Vulkan) are bounded only by the
  guest's credit, not by a host byte cap; `KernelImage.Find`'s fallback load path does not repeat
  the engine check (the path is the package's own directory); side-array entries keep released
  JIT blocks alive until the slot is reused (bounded by the table); a frameless frame pushed at
  `MaxFrames` reports the overflow one frame late; image layers show as the container user's even
  when the image's files were root's; wrapped mode preallocates its 1 MiB tail on disk; two
  threshold-heat effects in the exec-TLB patch (a restored copy keeps its countdowns; keepHost
  resets the threshold) are performance, not correctness; `Display.SetScanout` notifies while
  holding its gate.

A security review (five reviewers, read-only, each finding confirmed by running it where it could
be; the fixes by four agents in their own worktrees and by hand, merged and tested together).

- Leftovers of the correctness review, closed: `Display` notifies after the virtio lock is
  released; wrapped memory refuses a size that is not a power of two (the mask's reach is
  preallocated on disk); a frameless frame at the frame limit takes the spare slot; side-array
  entries of a released block are dropped; container layers are root's except a non-root user's
  home (`MountOptions.OwnerPaths`); vsock reply queues are capped per connection (64 MiB). The
  code image's fallback load path was already checked (its manifest names the engine before any
  of its code runs), and the exec-TLB patch's two heat effects are intended (a host's slowness is
  read again after a restore; a restored copy keeps its countdowns).
- Unkernel host:
  - Critical: a host command's pid was believed if that process ran kwbox, which root daemons
    do: any guest user named one and ran a builtin as root. kwvsock now stamps each connection
    request with the connecting tgid (a new kernel patch) and the claim must match it
    (`AForgedPid_IsRefused`). Under a host root, only root in init's root and mount namespace
    gets the root view; anyone else is served by the guest as itself.
  - Bounded: kwblk requests (within the disk, segments summing to the request); JIT modules may
    not define memories, tables, segments, tags or a start function; host-command arguments and
    environment (2 MiB), commands at once (256); kwwasi handshakes (1 MiB START, 64 at once); 9p
    fids per session (16384) and waiting connections (64), with unguessable export names;
    Vulkan links (8); kernel stack threads (16384, fatal past it); the JIT code cache (64 MiB,
    LRU, unvalidated entries first); snapshot decoding (every size checked before allocating,
    only `SnapshotException` escapes); `poll_oneoff` and `vsock_send` sizes.
  - Export (`ExportAsync`, `docker cp`): the guest's listing was split on newlines, so a name
    holding one wrote outside the target with the guest's setuid bit. NUL-separated records,
    paths checked to stay inside, permission bits only.
  - Network: TCP data past the advertised window is dropped (512 KiB backstop); at most 1024
    connections and 128 half-open; one address deny set for typed and resolved addresses
    (0/8 reached host loopback; `*` now means public addresses only, private ones must be named);
    HTTP/2 HEADERS count against the queue budget; incremental sniffing;
    `/x/..;/admin` refused; 32 pipelined requests and 64 queued answers; 32 DNS lookups; TRACE
    refused under a secret rule; domain fronting documented.
- Host files: `RealFileSystem` never sets set-user-ID or set-group-ID; the 9p server creates
  nothing with them.
- Containers: `..` in a reference escaped the image cache and let one tenant replace another's
  cached image (and passed the allowlist): references follow the distribution grammar and cache
  paths are checked. A cached blob is reused only for a repository it was fetched from. Manifests
  and token answers at most 4 MiB, a blob no longer than declared, the hidden content file capped
  by bytes written (replaced files included). Any failure of `docker` is an error exit. Image
  links at /etc, /dev... are replaced before setup writes there; volume views act in one step.
- 9p: an export being mounted takes an attach only from the kw9p the host started (its pid from
  kwtty, the connection's from kwvsock's stamp): the attach name is on kw9p's command line, which
  any user can read. The host root's boot mount runs kw9p directly for it.
- Guest file server replies: every length is the guest's (short replies, write counts, dirent
  name lengths, the handshake's token) and refused as its error.
- Engine (agent): block nesting capped at 4096 and stack checks in every recursive walk; subtype
  depth 63, matched iteratively; type identity by canonical (interned) types, not a 32-bit hash
  (colliding signatures forged function references); `memory.atomic.wait` wakes for interrupts;
  a heap budget (`RuntimeAttributes.MaxHeapBytes`, 4 GiB) for arrays, structs, tables and module
  memories; import type checks run even when the host resolves imports (a JIT module could claim a
  huge memory minimum and skip bounds checks); typed cross-module imports by canonical type; the
  switch runtime's address arithmetic and operand stack checked; released code traps.
- Shell and Python (agent): every recursion a script drives is bounded (bash parser at
  `MaxNestingDepth`, arithmetic 1024, awk, jq, YAML, words, extglob, brace expansion; Python
  source at Monty's 200, repr/eq/hash against the call depth) with stack checks as a backstop;
  `;` lists, elif chains and left-deep chains run in loops (an elif bug dropped the first branch);
  a Python deadline checked inside long builtins and the shell's timeout carried into `python`;
  `ExecutionLimits.MaxMemory` (256 MiB) with prechecks on sized results; `eval ")"` is status 2;
  `RealFileSystem` refuses FIFOs and devices and caps reads; size sums saturate.
- Playwright: Chromium sends no unproxied UDP and Firefox has no peer connections (WebRTC went
  around the proxy); WebKit has no switch, which the README says.
- Second pass over these fixes (a reviewer reading the diff): a pull or `TryGet` by digest
  skipped the blob provenance (now the manifest, config and layers must each have come from the
  named repository, and an index's platform manifest too); an export could write through a link
  its own listing made (files below a listed link are refused, links are made last); the volume
  lock is per inner file system, not per view; a layer's download cap is also bounded by the
  image limit when the manifest claims a huge size; a flood of 9p connections no longer evicts the
  kw9p the host is waiting for; a host command runs as the process the kernel stamped (a process
  in a pid namespace only knows its own number, so comparing it with the claim refused it); the
  IPv4 protocol-assignment, benchmarking and 6to4-relay ranges are denied (the TEST-NETs are left
  public: the tests use them as stand-in hosts and they route nowhere).
- Left, documented: a process that keeps a connection after its pid is reused can make another
  user's host command fail its single-claim check (denial of service only; the identity checks
  hold); the host-command (256) and kwwasi-handshake (64) caps are shared by every guest user, so
  one can fill them (per-uid shares would need the uid before the identity lookup); with an upstream
  HTTP proxy, `DirectBackend` checks the address it resolved but sends `CONNECT name`, so the
  proxy resolves again (a host's proxy is its own infrastructure, and many refuse CONNECT by
  address); WebKit has no WebRTC switch; `HeapBudget` may run a full collection on the guest's
  thread at most once per eighth of its budget.
- Third reviewer (shell builtins, Agents, GPU), re-run against the merged tree: the shell agent's
  fixes had closed most of its stack overflows; left were jq/yq recursive filters (the lazy
  iterators' recursive disposal after the probe fired, now a counted call depth of 1000) and
  find's parser and its left-deep and/or chains (n-ary now, nesting capped at 256). Also: tar
  refuses sizes the archive cannot hold (a negative one looped forever), decompresses within the
  file system's limit, strips a leading '/' and refuses '..' as GNU tar; printf widths and
  precisions over 10 M are refused; brace ranges are counted before they are built (and one up to
  long.MaxValue ends); a variable holds at most 64 M characters (`MaxVariableBytes`); shuf draws
  `-n` from a huge range without building it; the work charge reads the clock every 64 Ki units,
  and sed charges each step and what a substitution makes; any builtin failure that is not a limit,
  the timeout or cancellation is its error status (exit 1), not a host exception out of `ExecAsync`;
  Vibe's pip resolve sees a scratch /out (only the sdist fallback writes the layer); an agent
  package entry below a link its archive made is refused. Left: `yes` fills the output limit and
  stops (pipelines are not streamed, so a consumer that wanted more gets less); the GPU package
  has no guest-reachable path yet, and a ported renderer will need every guest pointer and length
  validated.
- Fourth round (Playwright, the Python half, the Linux sandbox's lifecycle, isolation between
  tenants):
  - Playwright (agent): a cyclic value passed to `evaluate` is refused (it would have overflowed
    the host's stack); every bridge wait carries the run's cancellation and deadline, and closes
    the contexts on cancel; an address-checked proxy applies the deny set to resolved addresses
    (`[::ffff:169.254.169.254]` and names resolving inward no longer get through), `*` meaning
    public addresses only; downloads off; popups count against the page cap; `evaluate`, text and
    JSON transfers within `MaxTransferBytes`; `executable_path` refused.
  - Isolation: every `import pathlib` wrote its `PosixPath`, closed over that run's file system,
    into the process-wide type registry that every new run's builtins are copied from, so one
    tenant read and wrote another's files through `PosixPath(...)` or `type(p)`. A path carries its
    run's type (`IPyHostTyped`), the built-in registry is fixed after initialisation, and types
    made for host values live apart from it. The awk regex cache was unbounded and shared (1024
    entries, cleared when full). Process substitution files are numbered per session. Guest memory
    and snapshots went to `/tmp/computerwelt-memory` (predictable, default permissions, files 0644
    until unlinked): another local user could open one in that moment and read the guest's memory
    from then on. They go to a 0700 folder of the process's own, files 0600; image content files are
    owner-only. Kernel stacks are capped across the process (`Kernel.MaxProcessStacks`, 24576), not
    only per kernel. A ref or blob only a credentialed pull fetched is not served from the cache to
    the store's own client, which asks the registry again.
  - Lifecycle: frame reads (`Display`) copy under a use of the mapping and refuse once the kernel
    exited (a read after Stop touched unmapped memory and killed the process); the boot holds its
    use from where the mapping is made, so a Stop racing `Instantiate` cannot unmap memory the data
    segments are written into; a sandbox disposed while it boots stops the kernel or never boots
    one; a kernel disposed before booting refuses to; container snapshot headers are bounded (1 MiB)
    and every field checked; seeding a host root caps its depth (256).
  - Left, documented: the kwemu JIT code cache is shared by the kernels of a process, so a guest can
    time whether a block was compiled already (another tenant ran that code); the background
    compilers serve every kernel from one queue (no fairness between tenants); the engine's table
    of inlined positions grows for the process's life; `docker images` lists what other tenants
    pulled (filtered by the allowlist); sandboxes given one `HttpInterceptionOptions` share its CA
    and leaf cache; Playwright's Landlock grants the browser the whole temporary folder (the
    memory folder is now 0700 and the browser's own user's); a snapshot's memory size is the
    snapshot's (at most 16 GiB, the most a guest has), not the restoring host's setting.
