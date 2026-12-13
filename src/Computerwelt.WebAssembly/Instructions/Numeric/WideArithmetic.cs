using System;
using Wacs.Core.OpCodes;
using Wacs.Core.Runtime;
using Wacs.Core.Types.Defs;

namespace Wacs.Core.Instructions.Numeric
{
    // The wide-arithmetic proposal (https://github.com/WebAssembly/wide-arithmetic):
    // 128-bit add and subtract over (low, high) pairs, and 64x64->128 multiplies.
    // kwemu emits the multiplies for UMULH and SMULH where a host offers them.
    public partial class NumericInst
    {
        public static readonly NumericInst I64Add128 = new(ExtCode.I64Add128, ExecuteI64Add128, ValidateWide(4), -2);
        public static readonly NumericInst I64Sub128 = new(ExtCode.I64Sub128, ExecuteI64Sub128, ValidateWide(4), -2);
        public static readonly NumericInst I64MulWideS = new(ExtCode.I64MulWideS, ExecuteI64MulWideS, ValidateWide(2), 0);
        public static readonly NumericInst I64MulWideU = new(ExtCode.I64MulWideU, ExecuteI64MulWideU, ValidateWide(2), 0);

        /// <summary>[i64 x <paramref name="pops"/>] -> [i64 i64]</summary>
        static ValidationDelegate ValidateWide(int pops) =>
            context =>
            {
                for (int i = 0; i < pops; i++) context.OpStack.PopType(ValType.I64);
                context.OpStack.PushType(ValType.I64);
                context.OpStack.PushType(ValType.I64);
            };

        public static UInt128 Pair(long lo, long hi) => new((ulong)hi, (ulong)lo);

        static void PushPair(ExecContext context, UInt128 r)
        {
            context.OpStack.PushI64((long)(ulong)r);
            context.OpStack.PushI64((long)(ulong)(r >> 64));
        }

        static void ExecuteI64Add128(ExecContext context)
        {
            long bh = context.OpStack.PopI64(), bl = context.OpStack.PopI64();
            long ah = context.OpStack.PopI64(), al = context.OpStack.PopI64();
            PushPair(context, Pair(al, ah) + Pair(bl, bh));
        }

        static void ExecuteI64Sub128(ExecContext context)
        {
            long bh = context.OpStack.PopI64(), bl = context.OpStack.PopI64();
            long ah = context.OpStack.PopI64(), al = context.OpStack.PopI64();
            PushPair(context, Pair(al, ah) - Pair(bl, bh));
        }

        static void ExecuteI64MulWideS(ExecContext context)
        {
            long b = context.OpStack.PopI64(), a = context.OpStack.PopI64();
            long hi = Math.BigMul(a, b, out long lo);
            context.OpStack.PushI64(lo);
            context.OpStack.PushI64(hi);
        }

        static void ExecuteI64MulWideU(ExecContext context)
        {
            ulong b = (ulong)context.OpStack.PopI64(), a = (ulong)context.OpStack.PopI64();
            ulong hi = Math.BigMul(a, b, out ulong lo);
            context.OpStack.PushI64((long)lo);
            context.OpStack.PushI64((long)hi);
        }
    }
}
