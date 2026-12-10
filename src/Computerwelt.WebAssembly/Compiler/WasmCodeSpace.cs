// Computerwelt: where compiled wasm functions live. V8Sharp emits every
// function as a DynamicMethod. RyuJIT compiles a DynamicMethod fully
// optimized on its first call: tiered compilation does not apply to it. A
// kernel boot calls thousands of functions once or twice, and their
// optimizing compile was most of the first boot.
//
// A static method of a type in a (non-collectible) dynamic assembly is
// tiered like any other method: its first compile is RyuJIT's quick Tier0,
// a hot one is recompiled optimized in the background (and a hot loop is
// moved to optimized code by OSR). Those types are never unloaded, so they
// hold code that serves every instance of a module (WasmSharedCode), not
// code of one instance.
using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Linq;
using System.Threading;

namespace System.Runtime.CompilerServices
{
    /// <summary>
    /// Lets the methods of an assembly access the non-public members of the
    /// named one (honoured by the runtime for dynamic assemblies; what a
    /// DynamicMethod's skipVisibility gives).
    /// </summary>
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    internal sealed class IgnoresAccessChecksToAttribute(string assemblyName) : Attribute
    {
        public string AssemblyName { get; } = assemblyName;
    }
}

namespace Computerwelt.WebAssembly.Compiler
{
    /// <summary>
    /// The assembly compiled functions are emitted into: the process's
    /// dynamic one (<see cref="Runtime"/>), whose methods run, or a persisted
    /// one (WasmCodeImage), whose methods are saved and run in a later
    /// process.
    /// </summary>
    internal sealed class WasmCodeSpace
    {
        /// <summary>The dynamic assembly holding tiered compiled functions.</summary>
        public static readonly WasmCodeSpace Runtime = new(null);

        readonly PersistedAssemblyBuilder? _persisted;
        ModuleBuilder? _persistedModule;
        WasmILGenerator.TokenCache? _tokens;
        int _types;

        WasmCodeSpace(PersistedAssemblyBuilder? persisted) => _persisted = persisted;

        /// <summary>A code space saved as the assembly <paramref name="assemblyName"/>; its methods cannot run in this process.</summary>
        public static WasmCodeSpace CreatePersisted(string assemblyName)
        {
            var space = new WasmCodeSpace(new PersistedAssemblyBuilder(new AssemblyName(assemblyName), typeof(object).Assembly, AccessAttributes()));
            space._persistedModule = space._persisted!.DefineDynamicModule(assemblyName);
            return space;
        }

        public bool IsPersisted => _persisted is not null;

        internal PersistedAssemblyBuilder? Persisted => _persisted;

        /// <summary>The namespace of a persisted assembly's function types.</summary>
        public const string PersistedNamespace = "Computerwelt.WebAssembly.Image";

        WasmILGenerator.TokenCache Tokens => LazyInitializer.EnsureInitialized(ref _tokens, () => new WasmILGenerator.TokenCache(CreateRuntimeModule()));

        static CustomAttributeBuilder[] AccessAttributes()
        {
            ConstructorInfo ignore = typeof(System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute).GetConstructor([typeof(string)])!;
            return [.. new[] { typeof(WasmCodeSpace).Assembly, typeof(object).Assembly }
                .Select(a => new CustomAttributeBuilder(ignore, [a.GetName().Name!]))];
        }

        static ModuleBuilder CreateRuntimeModule()
        {
            var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Computerwelt.WebAssembly.Code"), AssemblyBuilderAccess.Run, AccessAttributes());
            return assembly.DefineDynamicModule("Computerwelt.WebAssembly.Code");
        }

        /// <summary>
        /// Whether IL of <paramref name="caller"/> can call <paramref name="target"/>
        /// with a call instruction (else it calls through the function's slot).
        /// A DynamicMethod refers to members by their handles, so it can call any
        /// method but a persisted one; a method of an assembly refers to them by
        /// metadata, by name: it cannot name a DynamicMethod, it names a
        /// persisted method only within its own assembly, and a method of
        /// another assembly only where that name binds to it (an image loaded
        /// in a context of its own, as tests do, has a name the default context
        /// binds to another assembly or to none).
        /// </summary>
        internal static bool CanCallDirectly(MethodInfo caller, MethodInfo target)
        {
            if (target is DynamicMethod) return caller is DynamicMethod;
            if (target is MethodBuilder) return caller is MethodBuilder;
            if (caller is DynamicMethod) return true;
            // The runtime's own dynamic assembly (the only one this compiler defines).
            if (target.Module.Assembly.IsDynamic) return true;
            return System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(target.Module.Assembly) == System.Runtime.Loader.AssemblyLoadContext.Default;
        }

        /// <summary>A static method <paramref name="name"/> in a type of its own, and the generator of its body.</summary>
        public (MethodBuilder Method, ILGenerator IL) DefineMethod(string name, Type returnType, Type[] parameterTypes, int ilSize)
        {
            int n = Interlocked.Increment(ref _types);
            string typeName = "F" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (_persistedModule is { } persisted)
            {
                // Public: functions compiled in the process that loads the image call these directly.
                TypeBuilder ptype = persisted.DefineType(PersistedNamespace + "." + typeName,
                    TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Abstract);
                MethodBuilder pmethod = ptype.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static, returnType, parameterTypes);
                pmethod.InitLocals = false;
                return (pmethod, new PersistedILGenerator());
            }
            WasmILGenerator.TokenCache tokens = Tokens;
            TypeBuilder type = tokens.Module.DefineType(typeName, TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Abstract);
            MethodBuilder method = type.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static, returnType, parameterTypes);
            // The compiler initializes the locals that need it (LiftoffCompiler.EmitPrologue).
            method.InitLocals = false;
            tokens.Builders[method] = (returnType == typeof(void) ? 0 : 1) - parameterTypes.Length;
            return (method, new WasmILGenerator(tokens, method, returnType, parameterTypes, ilSize));
        }

        /// <summary>Forgets a method whose body was not finished (its compile is done again, differently).</summary>
        public void Abandon(MethodBuilder method)
        {
            if (IsPersisted)
            {
                // The method stays in the assembly: it gets a body, and nothing calls it.
                ILGenerator il = method.GetILGenerator();
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Throw);
                ((TypeBuilder)method.DeclaringType!).CreateType();
                return;
            }
            Tokens.Builders.TryRemove(method, out _);
        }

        /// <summary>Gives the method its body and creates its type; the method to call (a persisted space's: the builder).</summary>
        public MethodInfo Finish(MethodBuilder method, ILGenerator il)
        {
            if (il is PersistedILGenerator recorded)
            {
                recorded.WriteTo(method.GetILGenerator());
                ((TypeBuilder)method.DeclaringType!).CreateType();
                return method;
            }
            ((WasmILGenerator)il).Complete();
            Tokens.Builders.TryRemove(method, out _);
            Type type = ((TypeBuilder)method.DeclaringType!).CreateType();
            MethodInfo created = type.GetMethod(method.Name, BindingFlags.Public | BindingFlags.Static)!;
            Prepare(created);
            return created;
        }
        // RyuJIT compiles a method on its first call, on the calling thread.
        // A function compiled ahead of its first call (a callee of the
        // function being compiled) is JIT-compiled here in the background
        // meanwhile; a call that comes first waits for that compile or does it.
        static readonly System.Collections.Concurrent.ConcurrentQueue<RuntimeMethodHandle> s_prepare = new();
        static readonly SemaphoreSlim s_prepareSignal = new(0);
        static int s_prepareStarted;

        static void Prepare(MethodInfo method)
        {
            s_prepare.Enqueue(method.MethodHandle);
            s_prepareSignal.Release();
            if (Interlocked.Exchange(ref s_prepareStarted, 1) == 0)
            {
                new Thread(PrepareLoop) { IsBackground = true, Name = "wasm code prepare", Priority = ThreadPriority.BelowNormal }.Start();
            }
        }

        static void PrepareLoop()
        {
            while (true)
            {
                s_prepareSignal.Wait();
                if (s_prepare.TryDequeue(out RuntimeMethodHandle handle))
                {
                    try
                    {
                        System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(handle);
                    }
                    catch (Exception)
                    {
                        // The first call compiles it, and reports what went wrong.
                    }
                }
            }
        }
    }
}
