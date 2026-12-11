// Computerwelt: an IL encoder for the methods of WasmCodeSpace. The
// runtime's ILGenerator for a MethodBuilder resolves a metadata token for
// every member it emits (about a microsecond each, a type reference and a
// member reference looked up in the module's metadata every time); the
// compiler emits a call or a field access every few instructions, so a
// kernel's first boot spent seconds there. This one wraps it: it caches
// the tokens per module and emits a token operand as a number, which the
// runtime's generator writes as it is.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;

namespace Computerwelt.WebAssembly.Compiler;

internal sealed class WasmILGenerator : ILGenerator
{
    /// <summary>Tokens of the members code in a module refers to, and the stack change of calling a method.</summary>
    internal sealed class TokenCache(ModuleBuilder module)
    {
        public readonly ModuleBuilder Module = module;

        /// <summary>The stack change of calling each method WasmCodeSpace defined (a function calls the regions outlined from it, and they call it).</summary>
        public readonly ConcurrentDictionary<MethodBuilder, int> Builders = new(ReferenceEqualityComparer.Instance);
        readonly ConcurrentDictionary<object, (int Token, int StackChange)> _tokens = new(ReferenceEqualityComparer.Instance);

        public (int Token, int StackChange) Get(object member) =>
            _tokens.TryGetValue(member, out var t) ? t : _tokens.GetOrAdd(member, Resolve(member));

        (int, int) Resolve(object member) => member switch
        {
            MethodInfo m => (IsInstantiation(m) ? TokenFromIL(il => il.Emit(OpCodes.Call, m)) : Module.GetMethodMetadataToken(m),
                CallStackChange(m, m.GetParameters().Length, m.ReturnType)),
            ConstructorInfo c => (IsInstantiation(c) ? TokenFromIL(il => il.Emit(OpCodes.Newobj, c)) : Module.GetMethodMetadataToken(c),
                CallStackChange(c, c.GetParameters().Length, typeof(void))),
            FieldInfo f => (f.DeclaringType is { IsGenericType: true } ? TokenFromIL(il => il.Emit(OpCodes.Ldsfld, f)) : Module.GetFieldMetadataToken(f), 0),
            Type t => (t.IsGenericType || t.HasElementType ? TokenFromIL(il => il.Emit(OpCodes.Castclass, t)) : Module.GetTypeMetadataToken(t), 0),
            string s => (Module.GetStringMetadataToken(s), 0),
            _ => throw new NotSupportedException(member.GetType().Name),
        };

        static bool IsInstantiation(MethodBase m) => m.IsGenericMethod || m.DeclaringType is { IsGenericType: true };

        int _scratch;

        /// <summary>
        /// A token the module's public API does not make (a generic
        /// instantiation: MethodSpec, a member of a TypeSpec): the runtime's
        /// generator makes it for the one instruction of a method of its own,
        /// never called, whose body is then read back.
        /// </summary>
        int TokenFromIL(Action<ILGenerator> emit)
        {
            int n = Interlocked.Increment(ref _scratch);
            TypeBuilder type = Module.DefineType("<token>" + n.ToString(System.Globalization.CultureInfo.InvariantCulture),
                TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Abstract);
            MethodBuilder method = type.DefineMethod("M", MethodAttributes.Private | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
            ILGenerator il = method.GetILGenerator();
            emit(il);
            il.Emit(OpCodes.Ret);
            byte[] body = type.CreateType().GetMethod("M", BindingFlags.NonPublic | BindingFlags.Static)!.GetMethodBody()!.GetILAsByteArray()!;
            return BitConverter.ToInt32(body, 1);
        }
    }

    static int CallStackChange(MethodBase m, int parameters, Type returnType) =>
        (returnType == typeof(void) ? 0 : 1) - parameters - (m.IsStatic || m is ConstructorInfo ? 0 : 1);

    readonly TokenCache _tokens;
    readonly MethodBuilder _method;
    readonly int _methodStackChange;
    readonly ILGenerator _inner;
    // The runtime ILGenerator's estimate of the stack depth (RuntimeILGenerator.UpdateStackSize),
    // with the stack change of the calls it does not see (they reach it as an opcode and a token).
    int _depth, _targetDepth, _maxDepth, _depthAdjustment;

    public WasmILGenerator(TokenCache tokens, MethodBuilder method, Type returnType, Type[] parameterTypes, int size)
    {
        _tokens = tokens;
        _method = method;
        _methodStackChange = (returnType == typeof(void) ? 0 : 1) - parameterTypes.Length;
        _inner = method.GetILGenerator(size);
    }

    public override int ILOffset => _inner.ILOffset;

    /// <summary>
    /// Ends the body. The runtime's generator counted a call as no change to
    /// the stack, so its estimate of the stack depth may fall short of
    /// this one: unreachable code after the body (as many pushes as this
    /// estimate, then a throw) raises it to at least this one.
    /// </summary>
    public void Complete()
    {
        int depth = _maxDepth + _targetDepth + _depthAdjustment;
        for (int i = 0; i < depth; i++) _inner.Emit(OpCodes.Ldnull);
        _inner.Emit(OpCodes.Throw);
    }

    /// <summary>What RyuJIT counts of the body (LiftoffCompiler.Outlining.cs).</summary>
    public readonly ILStats Stats = new();

    void Track(OpCode op, int stackChange)
    {
        Stats.Op(op);
        _depth += stackChange;
        if (_depth < 0)
        {
            _depthAdjustment -= _depth;
            _depth = 0;
        }
        else if (_depth > _targetDepth)
        {
            _targetDepth = _depth;
        }
        if (EndsBlock(op))
        {
            _maxDepth += _targetDepth;
            _targetDepth = 0;
            _depth = 0;
        }
    }

    static bool EndsBlock(OpCode op) => op.FlowControl is FlowControl.Branch or FlowControl.Return or FlowControl.Throw ||
        op.Value == OpCodes.Endfinally.Value || op.Value == OpCodes.Endfilter.Value;

    static int StackChange(OpCode op) => Push(op.StackBehaviourPush) - Pop(op.StackBehaviourPop);

    static int Push(StackBehaviour b) => b switch
    {
        StackBehaviour.Push0 or StackBehaviour.Varpush => 0,
        StackBehaviour.Push1_push1 => 2,
        _ => 1,
    };

    static int Pop(StackBehaviour b) => b switch
    {
        StackBehaviour.Pop0 or StackBehaviour.Varpop => 0,
        StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
        StackBehaviour.Popi_popi_popi or StackBehaviour.Popref_popi_popi or StackBehaviour.Popref_popi_popi8 or
            StackBehaviour.Popref_popi_popr4 or StackBehaviour.Popref_popi_popr8 or StackBehaviour.Popref_popi_popref or
            StackBehaviour.Popref_popi_pop1 => 3,
        _ => 2,
    };

    public override void Emit(OpCode opcode) { Track(opcode, StackChange(opcode)); _inner.Emit(opcode); }

    public override void Emit(OpCode opcode, byte arg) { Track(opcode, StackChange(opcode)); _inner.Emit(opcode, arg); }

    public override void Emit(OpCode opcode, short arg) { Track(opcode, StackChange(opcode)); _inner.Emit(opcode, arg); }

    public override void Emit(OpCode opcode, int arg) { Track(opcode, StackChange(opcode)); _inner.Emit(opcode, arg); }

    public override void Emit(OpCode opcode, long arg) { Track(opcode, StackChange(opcode)); _inner.Emit(opcode, arg); }

    public override void Emit(OpCode opcode, float arg) { Track(opcode, StackChange(opcode)); _inner.Emit(opcode, arg); }

    public override void Emit(OpCode opcode, double arg) { Track(opcode, StackChange(opcode)); _inner.Emit(opcode, arg); }

    public override void Emit(OpCode opcode, Label label) { Track(opcode, StackChange(opcode)); Stats.Target(label); _inner.Emit(opcode, label); }

    public override void Emit(OpCode opcode, Label[] labels) { Track(opcode, StackChange(opcode)); foreach (Label l in labels) Stats.Target(l); _inner.Emit(opcode, labels); }

    public override void Emit(OpCode opcode, LocalBuilder local) { Track(opcode, StackChange(opcode)); _inner.Emit(opcode, local); }

    public override void Emit(OpCode opcode, SignatureHelper signature) => throw new NotSupportedException("signature operand");

    public override void Emit(OpCode opcode, string str) => EmitToken(opcode, _tokens.Get(str).Token, StackChange(opcode));

    public override void Emit(OpCode opcode, Type cls) => EmitToken(opcode, _tokens.Get(cls).Token, StackChange(opcode));

    public override void Emit(OpCode opcode, FieldInfo field)
    {
        EmitToken(opcode, _tokens.Get(field).Token, StackChange(opcode));
    }

    public override void Emit(OpCode opcode, ConstructorInfo con)
    {
        (int token, int change) = _tokens.Get(con);
        // newobj pushes the object; a call to a base constructor pops it.
        EmitToken(opcode, token, opcode.Value == OpCodes.Newobj.Value ? change + 1 : change - 1);
    }

    public override void Emit(OpCode opcode, MethodInfo meth)
    {
        if (ReferenceEquals(meth, _method))
        {
            // The method's own token: the runtime's generator knows it.
            Track(opcode, opcode.StackBehaviourPop == StackBehaviour.Varpop ? _methodStackChange : StackChange(opcode));
            _inner.Emit(opcode, meth);
            return;
        }
        if (meth is MethodBuilder builder)
        {
            if (!_tokens.Builders.TryGetValue(builder, out int builderChange)) throw new NotSupportedException("a call to another method being built");
            // The runtime's generator makes the token of a method of its module.
            Track(opcode, opcode.StackBehaviourPop == StackBehaviour.Varpop ? builderChange : StackChange(opcode));
            _inner.Emit(opcode, meth);
            return;
        }
        (int token, int change) = _tokens.Get(meth);
        EmitToken(opcode, token, opcode.StackBehaviourPop == StackBehaviour.Varpop ? change : StackChange(opcode));
    }

    void EmitToken(OpCode opcode, int token, int stackChange)
    {
        Track(opcode, stackChange);
        _inner.Emit(opcode, token);
    }

    public override void EmitCall(OpCode opcode, MethodInfo methodInfo, Type[]? optionalParameterTypes)
    {
        if (optionalParameterTypes is { Length: > 0 }) throw new NotSupportedException("varargs");
        Emit(opcode, methodInfo);
    }

    public override void EmitCalli(OpCode opcode, CallingConventions callingConvention, Type? returnType, Type[]? parameterTypes, Type[]? optionalParameterTypes) =>
        throw new NotSupportedException("calli");

    public override void EmitCalli(OpCode opcode, System.Runtime.InteropServices.CallingConvention unmanagedCallConv, Type? returnType, Type[]? parameterTypes) =>
        throw new NotSupportedException("calli");

    public override LocalBuilder DeclareLocal(Type localType, bool pinned)
    {
        Stats.Local();
        return _inner.DeclareLocal(localType, pinned);
    }

    public override Label DefineLabel() => _inner.DefineLabel();

    public override void MarkLabel(Label loc)
    {
        Stats.Mark(loc);
        _inner.MarkLabel(loc);
    }

    public override Label BeginExceptionBlock() => _inner.BeginExceptionBlock();

    // The handlers start with the exception on the stack; the runtime's
    // generator emits the leave (or endfilter) that ends what came before.
    public override void BeginExceptFilterBlock()
    {
        Track(OpCodes.Leave, 0);
        Track(OpCodes.Nop, 1);
        _inner.BeginExceptFilterBlock();
    }

    public override void BeginCatchBlock(Type? exceptionType)
    {
        Track(OpCodes.Leave, 0);
        Track(OpCodes.Nop, 1);
        _inner.BeginCatchBlock(exceptionType);
    }

    public override void BeginFinallyBlock()
    {
        Track(OpCodes.Leave, 0);
        _inner.BeginFinallyBlock();
    }

    public override void BeginFaultBlock()
    {
        Track(OpCodes.Leave, 0);
        _inner.BeginFaultBlock();
    }

    public override void EndExceptionBlock()
    {
        Track(OpCodes.Leave, 0);
        _inner.EndExceptionBlock();
    }

    public override void BeginScope() => _inner.BeginScope();

    public override void EndScope() => _inner.EndScope();

    public override void UsingNamespace(string usingNamespace) => _inner.UsingNamespace(usingNamespace);
}
