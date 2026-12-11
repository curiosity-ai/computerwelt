// Computerwelt: what RyuJIT measures in a method's IL before it decides to
// optimize it. Past any of its fixed limits (compSetOptimizationLevel in
// src/coreclr/jit/compiler.cpp: DEFAULT_MIN_OPTS_CODE_SIZE 60,000 bytes of
// IL, _INSTR_COUNT 20,000 instructions, _BB_COUNT 2,000 basic blocks,
// _LV_NUM_COUNT 2,000 locals, _LV_REF_COUNT 8,000 local references; not
// configurable in release runtimes) it compiles the method with MinOpts. The
// compiler counts what it emits, and outlines more of a function whose
// methods came out over the limits (LiftoffCompiler.Outlining.cs).
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;

namespace Computerwelt.WebAssembly.Compiler;

/// <summary>The counts of one method's IL that RyuJIT's MinOpts limits apply to.</summary>
internal sealed class ILStats
{
    public int Instructions, LocalRefs, Locals;

    /// <summary>Basic blocks as RyuJIT's fgFindBasicBlocks finds them: one starts after every branch, return or throw, and at every branch target.</summary>
    public int Blocks
    {
        get
        {
            int blocks = 1 + _blockStarts.Count;
            foreach (Label l in _targets)
            {
                if (_marked.TryGetValue(l, out int at) && !_blockStarts.Contains(at) && _targetStarts.Add(at)) blocks++;
            }
            _targetStarts.Clear();
            return blocks + _handlers;
        }
    }

    readonly HashSet<int> _blockStarts = [];
    readonly HashSet<Label> _targets = [];
    readonly Dictionary<Label, int> _marked = [];
    readonly HashSet<int> _targetStarts = [];
    int _handlers;

    const int kMaxILBytes = 60000, kMaxInstructions = 20000, kMaxBlocks = 2000, kMaxLocals = 2000, kMaxLocalRefs = 8000;

    /// <summary>The share of RyuJIT's limits kept as margin (its counts and these differ a little).</summary>
    const double kMargin = 0.95;

    public void Op(OpCode op)
    {
        Instructions++;
        switch (op.FlowControl)
        {
            case FlowControl.Branch:
            case FlowControl.Cond_Branch:
            case FlowControl.Return:
            case FlowControl.Throw:
                _blockStarts.Add(Instructions);
                break;
        }
        short v = op.Value;
        if (v == OpCodes.Ldloc.Value || v == OpCodes.Ldloc_S.Value || v == OpCodes.Ldloc_0.Value || v == OpCodes.Ldloc_1.Value ||
            v == OpCodes.Ldloc_2.Value || v == OpCodes.Ldloc_3.Value || v == OpCodes.Stloc.Value || v == OpCodes.Stloc_S.Value ||
            v == OpCodes.Stloc_0.Value || v == OpCodes.Stloc_1.Value || v == OpCodes.Stloc_2.Value || v == OpCodes.Stloc_3.Value ||
            v == OpCodes.Ldloca.Value || v == OpCodes.Ldloca_S.Value || v == OpCodes.Ldarg.Value || v == OpCodes.Ldarg_S.Value ||
            v == OpCodes.Ldarg_0.Value || v == OpCodes.Ldarg_1.Value || v == OpCodes.Ldarg_2.Value || v == OpCodes.Ldarg_3.Value ||
            v == OpCodes.Starg.Value || v == OpCodes.Starg_S.Value || v == OpCodes.Ldarga.Value || v == OpCodes.Ldarga_S.Value)
        {
            LocalRefs++;
        }
    }

    /// <summary>A branch to <paramref name="label"/>.</summary>
    public void Target(Label label) => _targets.Add(label);

    /// <summary>A label marked at the next instruction.</summary>
    public void Mark(Label label) => _marked[label] = Instructions;

    /// <summary>An exception handler's start (a block of its own).</summary>
    public void Handler() => _handlers++;

    public void Local() => Locals++;

    /// <summary>
    /// How far the method is over RyuJIT's limits (with a margin): the
    /// largest of its counts over their limits; 1 or less is within them.
    /// </summary>
    public double Load(int ilBytes, int parameters)
    {
        double load = ilBytes / (kMaxILBytes * kMargin);
        load = Math.Max(load, Instructions / (kMaxInstructions * kMargin));
        load = Math.Max(load, Blocks / (kMaxBlocks * kMargin));
        load = Math.Max(load, (Locals + parameters) / (kMaxLocals * kMargin));
        load = Math.Max(load, LocalRefs / (kMaxLocalRefs * kMargin));
        return load;
    }

    public override string ToString() => $"{Instructions} instructions, {Blocks} blocks, {Locals} locals, {LocalRefs} local references";
}

/// <summary>An IL generator that counts what it emits (<see cref="ILStats"/>) into the generator of a DynamicMethod.</summary>
internal sealed class CountingILGenerator(ILGenerator inner) : ILGenerator
{
    public readonly ILStats Stats = new();

    public override int ILOffset => inner.ILOffset;

    public override void Emit(OpCode opcode) { Stats.Op(opcode); inner.Emit(opcode); }
    public override void Emit(OpCode opcode, byte arg) { Stats.Op(opcode); inner.Emit(opcode, arg); }
    public override void Emit(OpCode opcode, short arg) { Stats.Op(opcode); inner.Emit(opcode, arg); }
    public override void Emit(OpCode opcode, int arg) { Stats.Op(opcode); inner.Emit(opcode, arg); }
    public override void Emit(OpCode opcode, long arg) { Stats.Op(opcode); inner.Emit(opcode, arg); }
    public override void Emit(OpCode opcode, float arg) { Stats.Op(opcode); inner.Emit(opcode, arg); }
    public override void Emit(OpCode opcode, double arg) { Stats.Op(opcode); inner.Emit(opcode, arg); }
    public override void Emit(OpCode opcode, Label label) { Stats.Op(opcode); Stats.Target(label); inner.Emit(opcode, label); }
    public override void Emit(OpCode opcode, Label[] labels) { Stats.Op(opcode); foreach (Label l in labels) Stats.Target(l); inner.Emit(opcode, labels); }
    public override void Emit(OpCode opcode, LocalBuilder local) { Stats.Op(opcode); inner.Emit(opcode, local); }
    public override void Emit(OpCode opcode, SignatureHelper signature) { Stats.Op(opcode); inner.Emit(opcode, signature); }
    public override void Emit(OpCode opcode, string str) { Stats.Op(opcode); inner.Emit(opcode, str); }
    public override void Emit(OpCode opcode, Type cls) { Stats.Op(opcode); inner.Emit(opcode, cls); }
    public override void Emit(OpCode opcode, FieldInfo field) { Stats.Op(opcode); inner.Emit(opcode, field); }
    public override void Emit(OpCode opcode, ConstructorInfo con) { Stats.Op(opcode); inner.Emit(opcode, con); }
    public override void Emit(OpCode opcode, MethodInfo meth) { Stats.Op(opcode); inner.Emit(opcode, meth); }

    public override void EmitCall(OpCode opcode, MethodInfo methodInfo, Type[]? optionalParameterTypes)
    {
        Stats.Op(opcode);
        inner.EmitCall(opcode, methodInfo, optionalParameterTypes);
    }

    public override void EmitCalli(OpCode opcode, System.Reflection.CallingConventions callingConvention, Type? returnType, Type[]? parameterTypes, Type[]? optionalParameterTypes)
    {
        Stats.Op(opcode);
        inner.EmitCalli(opcode, callingConvention, returnType, parameterTypes, optionalParameterTypes);
    }

    public override void EmitCalli(OpCode opcode, System.Runtime.InteropServices.CallingConvention unmanagedCallConv, Type? returnType, Type[]? parameterTypes)
    {
        Stats.Op(opcode);
        inner.EmitCalli(opcode, unmanagedCallConv, returnType, parameterTypes);
    }

    public override LocalBuilder DeclareLocal(Type localType, bool pinned)
    {
        Stats.Local();
        return inner.DeclareLocal(localType, pinned);
    }

    public override Label DefineLabel() => inner.DefineLabel();

    public override void MarkLabel(Label loc)
    {
        Stats.Mark(loc);
        inner.MarkLabel(loc);
    }

    public override Label BeginExceptionBlock() => inner.BeginExceptionBlock();
    public override void BeginExceptFilterBlock() { Stats.Handler(); inner.BeginExceptFilterBlock(); }
    public override void BeginCatchBlock(Type? exceptionType) { Stats.Handler(); inner.BeginCatchBlock(exceptionType); }
    public override void BeginFinallyBlock() { Stats.Handler(); inner.BeginFinallyBlock(); }
    public override void BeginFaultBlock() { Stats.Handler(); inner.BeginFaultBlock(); }
    public override void EndExceptionBlock() { Stats.Handler(); inner.EndExceptionBlock(); }
    public override void BeginScope() => inner.BeginScope();
    public override void EndScope() => inner.EndScope();
    public override void UsingNamespace(string usingNamespace) => inner.UsingNamespace(usingNamespace);
}
