// Computerwelt: the IL generator of a persisted code space (WasmCodeImage).
// A compile can be abandoned part-way (a method over RyuJIT's limits is
// compiled again with a smaller outlining budget; a bailout), and a
// PersistedAssemblyBuilder cannot drop a method once defined: every method
// it defined is written when the assembly is saved, so its body must be
// complete. This generator records what the compiler emits and writes it
// into the method's own generator only when the method is finished; an
// abandoned method gets a body that throws, and nothing calls it.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;

namespace Computerwelt.WebAssembly.Compiler;

internal sealed class PersistedILGenerator : ILGenerator
{
    enum Kind : byte
    {
        Op, OpByte, OpShort, OpInt, OpLong, OpFloat, OpDouble, OpLabel, OpLabels, OpLocal, OpString, OpType, OpField,
        OpConstructor, OpMethod, Mark, BeginTry, BeginFilter, BeginCatch, BeginFinally, BeginFault, EndTry,
    }

    readonly record struct Entry(Kind Kind, OpCode Op, long Bits, object? Operand);

    sealed class Local(Type type, bool pinned, int index) : LocalBuilder
    {
        public override bool IsPinned => pinned;
        public override int LocalIndex => index;
        public override Type LocalType => type;
        protected override void SetLocalSymInfoCore(string name) { }
    }

    readonly List<Entry> _entries = [];
    readonly List<Local> _locals = [];
    int _labels;
    int _offset;

    /// <summary>What RyuJIT counts of the body (LiftoffCompiler.Outlining.cs).</summary>
    public readonly ILStats Stats = new();

    /// <summary>An estimate of the size of the IL so far (the outlining budget's measure; the writer may encode some operands shorter).</summary>
    public override int ILOffset => _offset;

    void Add(Kind kind, OpCode op, int operandSize, long bits = 0, object? operand = null)
    {
        Stats.Op(op);
        _offset += op.Size + operandSize;
        _entries.Add(new Entry(kind, op, bits, operand));
    }

    /// <summary>The encoded size of a local access: the writer picks the short forms (ldloc.0, ldloc.s ...).</summary>
    static int LocalAccessSize(OpCode op, int index)
    {
        short v = op.Value;
        bool hasIndexForm = v == OpCodes.Ldloc.Value || v == OpCodes.Stloc.Value;
        if (hasIndexForm && index < 4) return 1;
        return index < 256 ? 2 : 4;
    }

    public override void Emit(OpCode opcode) => Add(Kind.Op, opcode, 0);
    public override void Emit(OpCode opcode, byte arg) => Add(Kind.OpByte, opcode, 1, arg);
    public override void Emit(OpCode opcode, short arg) => Add(Kind.OpShort, opcode, 2, arg);
    public override void Emit(OpCode opcode, int arg) => Add(Kind.OpInt, opcode, 4, arg);
    public override void Emit(OpCode opcode, long arg) => Add(Kind.OpLong, opcode, 8, arg);
    public override void Emit(OpCode opcode, float arg) => Add(Kind.OpFloat, opcode, 4, BitConverter.SingleToInt32Bits(arg));
    public override void Emit(OpCode opcode, double arg) => Add(Kind.OpDouble, opcode, 8, BitConverter.DoubleToInt64Bits(arg));

    public override void Emit(OpCode opcode, Label label)
    {
        Stats.Target(label);
        Add(Kind.OpLabel, opcode, opcode.OperandType == OperandType.ShortInlineBrTarget ? 1 : 4, operand: label);
    }

    public override void Emit(OpCode opcode, Label[] labels)
    {
        foreach (Label l in labels) Stats.Target(l);
        Add(Kind.OpLabels, opcode, 4 + 4 * labels.Length, operand: (Label[])labels.Clone());
    }

    public override void Emit(OpCode opcode, LocalBuilder local)
    {
        Add(Kind.OpLocal, opcode, LocalAccessSize(opcode, local.LocalIndex) - opcode.Size, operand: local);
    }

    public override void Emit(OpCode opcode, SignatureHelper signature) => throw new NotSupportedException("signature operand");
    public override void Emit(OpCode opcode, string str) => Add(Kind.OpString, opcode, 4, operand: str);
    public override void Emit(OpCode opcode, Type cls) => Add(Kind.OpType, opcode, 4, operand: cls);
    public override void Emit(OpCode opcode, FieldInfo field) => Add(Kind.OpField, opcode, 4, operand: field);
    public override void Emit(OpCode opcode, ConstructorInfo con) => Add(Kind.OpConstructor, opcode, 4, operand: con);
    public override void Emit(OpCode opcode, MethodInfo meth) => Add(Kind.OpMethod, opcode, 4, operand: meth);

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
        var local = new Local(localType, pinned, _locals.Count);
        _locals.Add(local);
        return local;
    }

    public override Label DefineLabel() => CreateLabel(_labels++);

    public override void MarkLabel(Label loc)
    {
        Stats.Mark(loc);
        _entries.Add(new Entry(Kind.Mark, default, 0, loc));
    }

    public override Label BeginExceptionBlock()
    {
        Label end = DefineLabel();
        _entries.Add(new Entry(Kind.BeginTry, default, 0, end));
        return end;
    }

    // The writer emits the leave that ends each part (5 bytes).
    void Part(Kind kind, Type? type = null)
    {
        _offset += 5;
        _entries.Add(new Entry(kind, default, 0, type));
    }

    public override void BeginExceptFilterBlock() { Stats.Handler(); Part(Kind.BeginFilter); }
    public override void BeginCatchBlock(Type? exceptionType) { Stats.Handler(); Part(Kind.BeginCatch, exceptionType); }
    public override void BeginFinallyBlock() { Stats.Handler(); Part(Kind.BeginFinally); }
    public override void BeginFaultBlock() { Stats.Handler(); Part(Kind.BeginFault); }
    public override void EndExceptionBlock() { Stats.Handler(); Part(Kind.EndTry); }
    public override void BeginScope() { }
    public override void EndScope() { }
    public override void UsingNamespace(string usingNamespace) { }

    /// <summary>Writes the recorded body into <paramref name="il"/>, the method's own generator.</summary>
    public void WriteTo(ILGenerator il)
    {
        var locals = new LocalBuilder[_locals.Count];
        for (int i = 0; i < locals.Length; i++) locals[i] = il.DeclareLocal(_locals[i].LocalType, _locals[i].IsPinned);
        var labels = new Label?[_labels];
        Label Map(Label l) => labels[l.Id] ??= il.DefineLabel();
        foreach (Entry e in _entries)
        {
            switch (e.Kind)
            {
                case Kind.Op: il.Emit(e.Op); break;
                case Kind.OpByte: il.Emit(e.Op, (byte)e.Bits); break;
                case Kind.OpShort: il.Emit(e.Op, (short)e.Bits); break;
                case Kind.OpInt: il.Emit(e.Op, (int)e.Bits); break;
                case Kind.OpLong: il.Emit(e.Op, e.Bits); break;
                case Kind.OpFloat: il.Emit(e.Op, BitConverter.Int32BitsToSingle((int)e.Bits)); break;
                case Kind.OpDouble: il.Emit(e.Op, BitConverter.Int64BitsToDouble(e.Bits)); break;
                case Kind.OpLabel: il.Emit(e.Op, Map((Label)e.Operand!)); break;
                case Kind.OpLabels:
                {
                    var source = (Label[])e.Operand!;
                    var mapped = new Label[source.Length];
                    for (int i = 0; i < source.Length; i++) mapped[i] = Map(source[i]);
                    il.Emit(e.Op, mapped);
                    break;
                }
                case Kind.OpLocal: il.Emit(e.Op, locals[((LocalBuilder)e.Operand!).LocalIndex]); break;
                case Kind.OpString: il.Emit(e.Op, (string)e.Operand!); break;
                case Kind.OpType: il.Emit(e.Op, (Type)e.Operand!); break;
                case Kind.OpField: il.Emit(e.Op, (FieldInfo)e.Operand!); break;
                case Kind.OpConstructor: il.Emit(e.Op, (ConstructorInfo)e.Operand!); break;
                case Kind.OpMethod: il.Emit(e.Op, (MethodInfo)e.Operand!); break;
                case Kind.Mark: il.MarkLabel(Map((Label)e.Operand!)); break;
                case Kind.BeginTry:
                    // The end label is the writer's own: later leaves to it use that one.
                    labels[((Label)e.Operand!).Id] = il.BeginExceptionBlock();
                    break;
                case Kind.BeginFilter: il.BeginExceptFilterBlock(); break;
                case Kind.BeginCatch: il.BeginCatchBlock((Type?)e.Operand); break;
                case Kind.BeginFinally: il.BeginFinallyBlock(); break;
                case Kind.BeginFault: il.BeginFaultBlock(); break;
                case Kind.EndTry: il.EndExceptionBlock(); break;
            }
        }
    }
}
