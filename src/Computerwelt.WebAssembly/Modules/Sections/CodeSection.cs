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

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;
using Wacs.Core.Utilities;

namespace Wacs.Core
{
    public partial class Module
    {
        public CodeDesc[] Codes { get; internal set; } = Array.Empty<CodeDesc>();

        /// <summary>
        /// @Spec 2.5.3 Functions
        /// </summary>
        public class FuncLocalsBody
        {
            private FuncLocalsBody((uint Number, ValType Type)[] compressedLocals, Expression expr) => 
                (CompressedLocals, Body) = (compressedLocals, expr);

            private (uint Number, ValType Type)[] CompressedLocals { get; }
            public Expression Body { get; }

            public long NumberOfLocals => CompressedLocals.Sum(t => t.Number);

            public ValType[] Locals => 
                CompressedLocals
                    .SelectMany(local => Enumerable.Repeat(local.Type, (int)local.Number))
                    .ToArray();

            private static (uint Number, ValType Type) ParseCompressedLocal(BinaryReader reader)
            {
                uint count = reader.ReadLeb128_u32();
                var expr = ValTypeParser.Parse(reader);
                return (count, expr);
            }

            /// <summary>V8Sharp: the module offset of each instruction, in linked order.</summary>
            public uint[] InstructionOffsets { get; private set; } = Array.Empty<uint>();

            /// <summary>V8Sharp: the module offset of the body (its locals declarations).</summary>
            public uint BodyOffset { get; private set; }

            public static FuncLocalsBody Parse(BinaryReader reader)
            {
                uint bodyOffset = (uint)reader.BaseStream.Position;
                var locals = reader.ParseVector(ParseCompressedLocal);
                var saved = BinaryModuleParser.InstructionOffsetRecorder;
                var offsets = new List<uint>();
                BinaryModuleParser.InstructionOffsetRecorder = offsets;
                try
                {
                    return new FuncLocalsBody(locals, Expression.ParseFunc(reader))
                    {
                        InstructionOffsets = offsets.ToArray(),
                        BodyOffset = bodyOffset,
                    };
                }
                finally
                {
                    BinaryModuleParser.InstructionOffsetRecorder = saved;
                }
            }
        }

        public class CodeDesc
        {
            private CodeDesc(uint size, FuncLocalsBody code) => (Size, Code) = (size, code);
            private CodeDesc(ValType[] locals, uint bodyOffset, uint bodyEnd) =>
                (Code, LazyLocals, BodyOffset, BodyEnd) = (null!, locals, bodyOffset, bodyEnd);
            private uint Size { get; }
            public FuncLocalsBody Code { get; }

            /// <summary>Computerwelt: the locals of a body left undecoded (<see cref="BinaryModuleParser.ParseWasm(byte[], bool)"/>).</summary>
            internal ValType[]? LazyLocals { get; }
            internal uint BodyOffset { get; }
            internal uint BodyEnd { get; }

            /// <summary>Computerwelt: reads the locals and skips the instructions, which are decoded when used.</summary>
            internal static CodeDesc ParseLazy(BinaryReader reader, ref long moduleLocals)
            {
                uint size = reader.ReadLeb128_u32();
                long start = reader.BaseStream.Position;
                var compressed = reader.ParseVector(r => (r.ReadLeb128_u32(), ValTypeParser.Parse(r)));
                long total = 0;
                foreach (var (n, _) in compressed) total += n;
                if (total > BinaryModuleParser.MaximumFunctionLocals)
                    throw new FormatException($"Function locals count {total} exceeds maximum allowed {BinaryModuleParser.MaximumFunctionLocals}");
                BinaryModuleParser.CountLocals(ref moduleLocals, total);
                var locals = new ValType[total];
                int i = 0;
                foreach (var (n, type) in compressed)
                {
                    for (uint k = 0; k < n; k++) locals[i++] = type;
                }
                long end = start + size;
                if (end > reader.BaseStream.Length || reader.BaseStream.Position > end)
                    throw new FormatException($"Malformed code size {size:x} at {start:x}");
                reader.BaseStream.Position = end;
                return new CodeDesc(locals, (uint)start, (uint)end);
            }

            public static CodeDesc Parse(BinaryReader reader)
            {
                uint size = reader.ReadLeb128_u32();
                var start = reader.BaseStream.Position;
                var code = new CodeDesc(size, FuncLocalsBody.Parse(reader));
                var end = start + size;
                if (reader.BaseStream.Position != end)
                    throw new FormatException($"Malformed code size: expected {code.Size:x} bytes, but got {(int)(reader.BaseStream.Position - start):x} at {reader.BaseStream.Position:x}");
                return code;
            }
        }
    }
    
    public static partial class BinaryModuleParser
    {
        /// <summary>
        /// @Spec 5.5.13. Code Section
        /// </summary>
        private static Module.CodeDesc[] ParseCodeSection(BinaryReader reader, Module module) =>
            module.LazyWireBytes is null
                ? reader.ParseVector(Module.CodeDesc.Parse)
                : ParseLazyCode(reader);

        private static Module.CodeDesc[] ParseLazyCode(BinaryReader reader)
        {
            long moduleLocals = 0;
            return reader.ParseVector(r => Module.CodeDesc.ParseLazy(r, ref moduleLocals));
        }

        /// <summary>Computerwelt: adds a function's locals to its module's, bounded by <see cref="MaximumModuleLocals"/>.</summary>
        internal static void CountLocals(ref long moduleLocals, long locals)
        {
            moduleLocals += locals;
            if (moduleLocals > MaximumModuleLocals)
                throw new FormatException($"the module's functions declare more than {MaximumModuleLocals} locals");
        }

        /// <summary>
        /// @Spec 5.5.13. Code Section
        /// </summary>
        private static void PatchFuncSection(Module module)
        {
            if (module.Funcs.Count != module.Codes.Length)
                throw new FormatException($"Module functions section count {module.Funcs.Count} must equal the code count {module.Codes.Length}");
            
            long moduleLocals = 0;
            for (int i = 0, l = module.Codes.Length; i < l; ++i)
            {
                if (module.Codes[i].LazyLocals is { } lazyLocals)
                {
                    module.Funcs[i].Locals = lazyLocals;
                    module.Funcs[i].SetLazyBody(module.LazyWireBytes!, module.Codes[i].BodyOffset, module.Codes[i].BodyEnd, module.LazyAsmJs);
                    continue;
                }
                var localsbody = module.Codes[i].Code;
                if (localsbody.NumberOfLocals > MaximumFunctionLocals)
                    throw new FormatException($"Function[{i}] locals count {localsbody.NumberOfLocals} exceeds maximum allowed {MaximumFunctionLocals}");
                CountLocals(ref moduleLocals, localsbody.NumberOfLocals);
                
                module.Funcs[i].Locals = localsbody.Locals;
                module.Funcs[i].Body = localsbody.Body;
                module.Funcs[i].InstructionOffsets = localsbody.InstructionOffsets;
                module.Funcs[i].BodyOffset = localsbody.BodyOffset;
                module.Funcs[i].BodyEnd = (uint)(localsbody.InstructionOffsets.Length == 0 ? localsbody.BodyOffset : localsbody.InstructionOffsets[^1] + 1);
            }

            module.Codes = Array.Empty<Module.CodeDesc>();
        }
    }    
}