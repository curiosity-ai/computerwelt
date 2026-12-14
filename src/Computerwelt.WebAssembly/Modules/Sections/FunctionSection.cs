// Copyright 2024 Kelvin Nishikawa
// 
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
// 
//     http://www.apache.org/licenses/LICENSE-2.0
// 
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using Wacs.Core.Validation;
using Wacs.Core.Attributes;
using Wacs.Core.Instructions;
using Wacs.Core.OpCodes;
using Wacs.Core.Text;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;
using Wacs.Core.Utilities;

namespace Wacs.Core
{
    public partial class Module
    {
        public List<Function> Funcs { get; internal set; } = new();

        public List<Function> ValidationFuncs => ImportedFunctions.Concat(Funcs).ToList();

        /// <summary>
        /// @Spec 2.5.3 Functions
        /// </summary>
        public class Function : IRenderable
        {
            public bool ElementDeclared = false;
            public FuncIdx Index;

            public bool IsImport = false;
            public string Id { get; set; } = "";

            //Function Section only parses the type indices
            public TypeIdx TypeIndex { get; internal set; }

            //Locals and Body get parsed in the Code Section
            public ValType[] Locals { get; internal set; } = null!;
            Expression? _body;
            uint[]? _offsets;
            byte[]? _lazyBytes;
            bool _lazyAsmJs;

            /// <summary>
            /// The body. Computerwelt: a body decoded lazily is decoded anew
            /// at each read (its instructions are linked per instance), so
            /// read it once (FunctionInstance.Body).
            /// </summary>
            public Expression Body
            {
                get => _body ?? (_lazyBytes is not null ? DecodeBody(out _) : null!);
                internal set => _body = value;
            }

            /// <summary>Computerwelt: the body is decoded when used (<see cref="BinaryModuleParser.ParseWasm(byte[], bool)"/>).</summary>
            public bool HasLazyBody => _body is null && _lazyBytes is not null;

            /// <summary>
            /// Computerwelt: whether a body left undecoded may hold memory.init or data.drop
            /// (0xfc, then a LEB128 of 8 or 9), from its bytes alone: false means it holds neither,
            /// so the decode-time check of a module without a data count section need not decode it.
            /// A true may be an immediate that looks like one; the caller decodes the body then.
            /// </summary>
            internal bool LazyBodyMayHoldDataSegmentOps()
            {
                System.ReadOnlySpan<byte> body = new System.ReadOnlySpan<byte>(_lazyBytes, (int)BodyOffset, (int)(BodyEnd - BodyOffset));
                for (int i = System.MemoryExtensions.IndexOf(body, (byte)0xfc); i >= 0 && i + 1 < body.Length; )
                {
                    if ((body[i + 1] & 0x7f) is 8 or 9) return true;
                    int next = System.MemoryExtensions.IndexOf(body.Slice(i + 1), (byte)0xfc);
                    if (next < 0) break;
                    i += 1 + next;
                }
                return false;
            }

            internal void SetLazyBody(byte[] bytes, uint bodyOffset, uint bodyEnd, bool asmJs)
            {
                _lazyBytes = bytes;
                _lazyAsmJs = asmJs;
                BodyOffset = bodyOffset;
                BodyEnd = bodyEnd;
            }

            Expression DecodeBody(out uint[] offsets)
            {
                var stream = new MemoryStream(_lazyBytes!, writable: false) { Position = BodyOffset };
                using var reader = new BinaryReader(stream);
                bool saved = BinaryModuleParser.AsmJsOpcodesAllowed;
                BinaryModuleParser.AsmJsOpcodesAllowed = _lazyAsmJs;
                try
                {
                    var body = Module.FuncLocalsBody.Parse(reader);
                    if (stream.Position != BodyEnd)
                        throw new System.FormatException($"Function[{Index.Value}] body ends at {stream.Position:x}, expected {BodyEnd:x}");
                    offsets = body.InstructionOffsets;
                    return body.Body;
                }
                finally
                {
                    BinaryModuleParser.AsmJsOpcodesAllowed = saved;
                }
            }

            /// <summary>
            /// V8Sharp: the module offset of each instruction of the body, in
            /// linked order (for wasm frames in stack traces).
            /// </summary>
            public uint[] InstructionOffsets
            {
                get
                {
                    if (_offsets is null && _lazyBytes is not null && _body is null)
                    {
                        DecodeBody(out uint[] offsets);
                        _offsets = offsets;
                    }
                    return _offsets ?? System.Array.Empty<uint>();
                }
                internal set => _offsets = value;
            }

            /// <summary>V8Sharp: the module offset of the body (its locals declarations).</summary>
            public uint BodyOffset { get; internal set; }

            /// <summary>Computerwelt: the module offset just past the body (its final end).</summary>
            public uint BodyEnd { get; internal set; }

            public int Size => (Locals.Length > 0?1:0) + Body.Size;

            public bool RenderStack { get; set; } = false;

            public void RenderText(StreamWriter writer, Module module, string indent)
            {
                var id = string.IsNullOrWhiteSpace(Id) ? $" (;{Index.Value};)" : $" (;{Id};)";
                var type = $" (type {TypeIndex.Value})";
                var functionType = (FunctionType)module.Types[(int)TypeIndex.Value];
                var param = functionType.ParameterTypes.Arity > 0
                    ? functionType.ParameterTypes.ToParameters()
                    : "";
                var result = functionType.ResultType.Arity > 0
                    ? functionType.ResultType.ToResults()
                    : "";
                
                var head = $"{indent}(func{id}{type}{param}{result}";
                
                writer.Write(head);
                indent += "  ";
                if (Locals.Length > 0)
                {
                    var localtypes = string.Join(" ", Locals.Select(v => v.ToWat()));
                    var locals = $"{indent}(local {localtypes})";
                    writer.WriteLine();
                    writer.Write(locals);
                }

                var fakeContext = new FakeContext(module, this);
                StackRenderer stackRenderer = new(null, RenderStack, context:fakeContext);
                fakeContext.PushControlFrame(OpCode.Func, functionType);
                RenderInstructions(writer, indent, 0, module, Body.Instructions, stackRenderer);
                fakeContext.PopControlFrame();
                writer.WriteLine(")");
            }

            public bool IsFullyDeclared(IWasmValidationContext ctx) => 
                ElementDeclared || Index.Value < ctx.FunctionIndex.Value;

            private void RenderInstructions(StreamWriter writer, string indent, int depth, Module module, InstructionSequence seq, StackRenderer stackRenderer)
            {
                Wacs.Core.BinaryModuleParser.EnsureStack(); // Computerwelt: recursion over block nesting
                foreach (var inst in seq)
                {
                    switch (inst)
                    {
                        case InstElse:
                        case InstEnd:
                            //Skip and handle in block rendering
                            break;
                        case IBlockInstruction blockInst:
                        {
                            depth += 1;
                            stackRenderer.FakeContext.LastEvent = "[";
                            var mnemonic = inst.Op.GetMnemonic();
                            var funcType = ComputeBlockType(blockInst.BlockType, module);
                            var blockParams = funcType.ParameterTypes.Arity > 0
                                ? funcType.ParameterTypes.ToParameters()
                                : "";
                            var blockResults = funcType.ResultType.Arity > 0
                                ? funcType.ResultType.ToResults()
                                : "";
                            var label = $"  ;; label = @{depth}";
                            var instText = $"{stackRenderer}{indent}{mnemonic}{blockParams}{blockResults}{label}";
                            writer.WriteLine();
                            writer.Write(instText);

                            var blockIndent = indent + "  ";
                        
                            for (int b = 0; b < blockInst.Count; ++b)
                            {
                                stackRenderer.FakeContext.LastEvent = "[";
                                stackRenderer.ProcessInstruction(inst);
                                
                                var blockSeq = blockInst.GetBlock(b).Instructions;
                                // stackRenderer.FakeContext.DummyContext.Frame.ForceLabels(depth+1);
                                RenderInstructions(writer, blockIndent, depth, module, blockSeq, stackRenderer.SubRenderer());

                                var lastInst = blockSeq.LastInstruction;
                                if (InstructionBase.IsElseOrEnd(lastInst))
                                {
                                    stackRenderer.FakeContext.LastEvent = InstructionBase.IsEnd(lastInst) ? "[" : "][";
                                    stackRenderer.ProcessInstruction(inst);
                                    // stackRenderer.FakeContext.DummyContext.Frame.ForceLabels(depth);
                                    var endLabel = $" (;< @{depth} ;)";
                                    var subText = $"{stackRenderer}{indent}{lastInst.RenderText(stackRenderer.FakeContext.DummyContext)}{endLabel}";
                                    writer.WriteLine();
                                    writer.Write(subText);
                                }
                            }

                            depth -= 1;
                            break;
                        }
                        default:
                        {
                            stackRenderer.ProcessInstruction(inst);
                            var instText = $"{stackRenderer}{indent}{inst.RenderText(stackRenderer.FakeContext.DummyContext)}";
                            writer.WriteLine();
                            writer.Write(instText);
                            break;
                        }
                    }
                }
            }

            //TODO: This doesn't really work...
            private FunctionType ComputeBlockType(ValType type, Module module) =>
                type switch
                {
                    ValType.Empty => new FunctionType(ResultType.Empty, ResultType.Empty),
                    ValType.I32 => new FunctionType(ResultType.Empty, new ResultType(ValType.I32)),
                    ValType.F32 => new FunctionType(ResultType.Empty, new ResultType(ValType.F32)),
                    ValType.F64 => new FunctionType(ResultType.Empty, new ResultType(ValType.F64)),
                    ValType.I64 => new FunctionType(ResultType.Empty, new ResultType(ValType.I64)),
                    ValType.V128 => new FunctionType(ResultType.Empty, new ResultType(ValType.V128)),
                    ValType.FuncRef => new FunctionType(ResultType.Empty, new ResultType(ValType.FuncRef)),
                    ValType.ExternRef => new FunctionType(ResultType.Empty, new ResultType(ValType.ExternRef)),
                    //TODO: not so much...
                    _ => module.Types[(int)((TypeIdx)(uint)type).Value]
                };

            /// <summary>
            /// @Spec 3.4.1. Functions
            /// </summary>
            // V8Sharp: plain code instead of a FluentValidation validator.
            public static class Validator
            {
                public static void Validate(Function func, WasmValidationContext vContext)
                {
                    var types = vContext.Types;
                    // @Spec 3.4.1.1
                    if (!types.Contains(func.TypeIndex))
                    {
                        throw new ValidationException($"Function.TypeIndex not within Module.Types");
                    }

                    if (func.IsImport)
                        return;

                    if (func.Locals.Length > vContext.Attributes.MaxFunctionLocals)
                        throw new ValidationException(
                            $"Function[{func.Index}] locals count {func.Locals.Length} exceeds maximum allowed {vContext.Attributes.MaxFunctionLocals}");

                    for (int index = 0; index < func.Locals.Length; index++)
                    {
                        var localType = func.Locals[index];
                        if (!localType.Validate(vContext.Types))
                            throw new ValidationException($"Function[{func.Index}] Local[{index}] had invalid type:{localType}");
                    }

                    var type = types[func.TypeIndex];
                    var funcType = type.Expansion as FunctionType;
                    if (funcType is null)
                        throw new ValidationException($"Function[{func.Index}] type {type} is not a FuncType.");

                    for (int index = 0; index < funcType.ParameterTypes.Types.Length; index++)
                    {
                        var paramType = funcType.ParameterTypes.Types[index];
                        if (!paramType.Validate(vContext.Types))
                            throw new ValidationException($"Function[{func.Index}] Parameter[{index}] had invalid type:{paramType}");
                    }
                    for (int index = 0; index < funcType.ResultType.Types.Length; index++)
                    {
                        var resType = funcType.ResultType.Types[index];
                        if (!resType.Validate(vContext.Types))
                            throw new ValidationException($"Function[{func.Index}] Result[{index}] had invalid type:{resType}");
                    }

                    vContext.FunctionIndex = func.Index;
                    vContext.SetExecFrame(funcType, func.Locals);
                    vContext.InstructionCounter = 0;
                    vContext.InstructionOffsets = func.InstructionOffsets;

                    //*Expression Validator also validates result types
                    try
                    {
                        Expression.Validator.Validate(func.Body, funcType.ResultType, vContext);
                    }
                    catch (ValidationException exc) when (exc.FunctionIndex < 0)
                    {
                        exc.FunctionIndex = (int)func.Index.Value;
                        throw;
                    }
                }
            }
        }
    }

    public static partial class BinaryModuleParser
    {
        private static Module.Function ParseIndex(BinaryReader reader) =>
            new() {
                TypeIndex = (TypeIdx)reader.ReadLeb128_u32(),
            };

        /// <summary>
        /// @Spec 5.5.6 Function Section
        /// </summary>
        private static Module.Function[] ParseFunctionSection(BinaryReader reader) =>
            reader.ParseVector(ParseIndex);
    }
}