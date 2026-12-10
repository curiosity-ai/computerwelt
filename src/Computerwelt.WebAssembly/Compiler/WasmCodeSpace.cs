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
    /// <summary>The dynamic assembly holding tiered compiled functions.</summary>
    internal static class WasmCodeSpace
    {
        static WasmILGenerator.TokenCache? s_tokens;
        static int s_types;

        static WasmILGenerator.TokenCache Tokens => LazyInitializer.EnsureInitialized(ref s_tokens, () => new WasmILGenerator.TokenCache(Create()));

        static ModuleBuilder Create()
        {
            var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Computerwelt.WebAssembly.Code"), AssemblyBuilderAccess.Run);
            ConstructorInfo ignore = typeof(System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute).GetConstructor([typeof(string)])!;
            foreach (Assembly a in (Assembly[])[typeof(WasmCodeSpace).Assembly, typeof(object).Assembly])
                assembly.SetCustomAttribute(new CustomAttributeBuilder(ignore, [a.GetName().Name!]));
            return assembly.DefineDynamicModule("Computerwelt.WebAssembly.Code");
        }

        /// <summary>A static method <paramref name="name"/> in a type of its own, and the generator of its body.</summary>
        public static (MethodBuilder Method, WasmILGenerator IL) DefineMethod(string name, Type returnType, Type[] parameterTypes, int ilSize)
        {
            int n = Interlocked.Increment(ref s_types);
            WasmILGenerator.TokenCache tokens = Tokens;
            TypeBuilder type = tokens.Module.DefineType("F" + n.ToString(System.Globalization.CultureInfo.InvariantCulture),
                TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Abstract);
            MethodBuilder method = type.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static, returnType, parameterTypes);
            return (method, new WasmILGenerator(tokens, method, returnType, parameterTypes, ilSize));
        }

        /// <summary>Gives the method its body and creates its type; the method to call.</summary>
        public static MethodInfo Finish(MethodBuilder method, WasmILGenerator il)
        {
            il.Complete();
            Type type = ((TypeBuilder)method.DeclaringType!).CreateType();
            return type.GetMethod(method.Name, BindingFlags.Public | BindingFlags.Static)!;
        }
    }
}
