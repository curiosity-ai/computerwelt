# Computerwelt.WebAssembly

A WebAssembly engine in managed C#, with no native code: the engine
`Computerwelt.Unkernel` runs its Linux kernel on.

It is two things, both vendored from V8Sharp (the C# port of V8):

- **`Wacs.Core`**, the WACS interpreter (Apache-2.0, see `LICENSE` and
  `NOTICE`): the binary format, validation, the store and an interpreter
  covering the 3.0 feature set (memory64, multi-memory, exceptions, tail
  calls, SIMD, GC types). Namespaces are kept as upstream has them, so the
  tree diffs against V8Sharp.Wasm by eye.
- **`Computerwelt.WebAssembly.Compiler`**, V8Sharp's port of V8's Liftoff
  baseline compiler (and its inlining heuristics) to IL: each wasm function
  is compiled on its first call to a `DynamicMethod`, which RyuJIT then
  compiles to machine code; code shared by every instance of a module
  (`WasmSharedCode.TieredJit`) goes to a static method of a dynamic
  assembly instead, which RyuJIT tiers (`WasmCodeSpace`). A function the compiler cannot take falls back
  to the interpreter, one function at a time.

## What changed from V8Sharp

- **No JavaScript.** The JS-to-wasm wrappers and asm.js are gone; the flags
  V8's isolate carried live in `WasmCompilerFlags`, with V8's defaults.
- **Many threads per runtime.** V8Sharp runs a runtime on one thread. A
  kernel here runs each of its tasks on a thread of its own (one at a time),
  so the execution context and the compiled frames are per thread, read
  through `WasmInstanceData.Context` rather than cached in the instance.
- **Code shared between instances.** `WasmSharedCode` holds what one
  instance of a module compiled; another instance of the same module takes
  it instead of compiling again. A method reads everything
  instance-specific through the `WasmCode` it is called with; call sites
  (their inline caches) are per instance, and a function installed from the
  shared code installs the functions it calls directly first.
- **Tiered methods.** With `WasmSharedCode.TieredJit` the shared code is
  emitted as static methods of a dynamic assembly (through
  `WasmILGenerator`, which caches metadata tokens), JIT-compiled at Tier0
  first and in the background; V8Sharp's `DynamicMethod`s are compiled fully
  optimized on their first call. The package sets the application's
  `System.Runtime.TieredCompilation.CallCountingDelayMs` to 0
  (`buildTransitive/`; `ComputerweltWasmCallCountingDelay=false` keeps the
  runtime's 100 ms): the runtime counts calls only after a pause in first
  calls, and a boot has none, so hot functions stayed at Tier0 past it.
- **Tier-ups in the background.** As in V8 (and unlike V8Sharp, which
  compiles them where they are triggered), a tier-up is a background job
  (`WasmBackgroundCompiler.TierUps`): the feedback is turned into an inlining
  plan on the thread that triggered it, the IL is emitted on the tier-up
  thread and RyuJIT compiles every method of it there
  (`RuntimeHelpers.PrepareMethod` through the DynamicMethod's runtime handle),
  and only then is the new code installed; the old code runs meanwhile. A
  tier-up of a large function took 15 to 100 ms of IL and about as much of
  RyuJIT on the thread running wasm. `WasmCompilerFlags.wasm_sync_tier_up`
  (V8: `--wasm-sync-tier-up`) compiles them in place, for tests.
- **Methods RyuJIT optimizes.** RyuJIT compiles a method over its limits
  (60000 bytes of IL, 20000 instructions, 2000 blocks or locals, 8000 local
  references) with MinOpts. Large functions are split into region methods
  (`LiftoffCompiler.Outlining.cs`); `ILStats` measures every emitted method,
  and a function with one over a limit is compiled again with a smaller
  outlining budget.
- **Code images** (`WasmCodeImage`). The shared code can be emitted into a
  `PersistedAssemblyBuilder` instead (`WasmCodeImage.CreateBuilder`; the
  methods are recorded by `PersistedILGenerator` and written when finished,
  so an abandoned compile leaves a method that throws rather than a broken
  assembly) and saved with a manifest: per function, its method, its
  constants, its direct callees and its feedback sites. `WasmCodeImage.Load`
  installs it into the `WasmSharedCode` of a later process, which then takes
  those functions as code another instance compiled. Only constants made from
  the module alone can be saved (floats, call sites, default values); a
  function with another, and every function calling it directly, is left
  out. An image is refused for another module or another build of this
  engine. Compiled to machine code with crossgen2, it takes RyuJIT out of the
  first run too.
- **Lazy function bodies** (`BinaryModuleParser.ParseWasm(bytes,
  lazyFunctionBodies: true)`, WACS): an instance decodes a body when it
  uses it and links it on its first interpreted call, so one decoded module
  serves every instance.

## Using it

```csharp
var engine = WasmEngine.Get(runtime);          // a Wacs.Core.Runtime.WasmRuntime
engine.Attach(instance, wireBytes, sharedCode); // compile its functions lazily
```

Set `COMPUTERWELT_WASM_INTERPRETER=1` to interpret everything,
`COMPUTERWELT_WASM_COMPILE_LOG=1` to log each compiled function to stderr (IL
size, time, bail-outs).
