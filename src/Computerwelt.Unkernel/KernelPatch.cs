// Port of js/core/kpatch.ts and js/core/kremap.ts: the bundle carries the SMP
// kernel as a patch (kernel/tools/kwdiff.mjs) from its UP kernel, applied
// when a kernel boots on more than one CPU.
//
// A patch (KWP1) is a header (flags, the base's and the target's lengths and
// SHA-256 hashes), an optional remap (the base's function, global and type
// indices and data addresses renumbered to the target's, so the byte diff
// that follows sees equal bytes where the kernels call the same function),
// then bsdiff-style controls: copy `add` bytes of the base adding the
// difference runs, then `copy` extra bytes from the patch's tail, then seek.
// The remap is byte for byte the build tool's: both re-encode LEB128s
// minimally and rewrite only what the walk reports.
using System.Security.Cryptography;
using System.Text;

namespace Computerwelt.Unkernel;

internal static class KernelPatch
{
    /// <summary>The custom section of a bundle with the patch from its kernel to the SMP kernel.</summary>
    public const string SmpPatchSection = "unkernel.kernel.smp.kwpatch";
    const string BundlePrefix = "unkernel.";

    sealed class Reader(byte[] buffer, int start, int end)
    {
        public int P = start;
        public readonly int End = end;
        public readonly byte[] B = buffer;

        public long Uleb()
        {
            long v = 0;
            int shift = 0;
            byte c;
            do
            {
                if (P >= End) throw new InvalidDataException("kernel patch: truncated");
                c = B[P++];
                v |= (long)(c & 0x7f) << shift;
                shift += 7;
            } while ((c & 0x80) != 0);
            return v;
        }

        public long Zig()
        {
            long v = Uleb();
            return (v & 1) != 0 ? -((v + 1) / 2) : v / 2;
        }

        public ReadOnlySpan<byte> Take(int n)
        {
            if (P + n > End) throw new InvalidDataException("kernel patch: truncated");
            var r = B.AsSpan(P, n);
            P += n;
            return r;
        }
    }

    /// <summary>
    /// The SMP kernel from a bundle that carries a patch for it: the bundle's
    /// kernel (every section but the unkernel.* ones) patched, followed by the
    /// bundle's other unkernel.* sections; null if the bundle has no patch.
    /// </summary>
    public static byte[]? SmpKernelFromBundle(byte[] bundle)
    {
        var kernel = new MemoryStream();
        var extra = new MemoryStream();
        kernel.Write(bundle, 0, 8);
        (int Start, int End)? patch = null;
        foreach (var (id, start, payload, end) in Sections(bundle))
        {
            if (id == 0)
            {
                (string name, int data) = CustomName(bundle, payload, end);
                if (name == SmpPatchSection)
                {
                    patch = (data, end);
                    continue;
                }
                if (name.StartsWith(BundlePrefix, StringComparison.Ordinal))
                {
                    extra.Write(bundle, start, end - start);
                    continue;
                }
            }
            kernel.Write(bundle, start, end - start);
        }
        if (patch is not { } p) return null;
        byte[] smp = Apply(kernel.ToArray(), bundle, p.Start, p.End);
        var result = new byte[smp.Length + extra.Length];
        smp.CopyTo(result, 0);
        extra.ToArray().CopyTo(result, smp.Length);
        return result;
    }

    /// <summary>The target module's bytes from the base's and the patch (bundle[start, end)); checks both hashes.</summary>
    public static byte[] Apply(byte[] @base, byte[] patchBuffer, int patchStart, int patchEnd)
    {
        var r = new Reader(patchBuffer, patchStart, patchEnd);
        if (!r.Take(4).SequenceEqual("KWP1"u8)) throw new InvalidDataException("kernel patch: not a KWP1 patch");
        long flags = r.Uleb();
        long baseLength = r.Uleb(), targetLength = r.Uleb();
        byte[] baseSha = r.Take(32).ToArray(), targetSha = r.Take(32).ToArray();
        if (@base.Length != baseLength) throw new InvalidDataException($"kernel patch: the base is {@base.Length} bytes, the patch wants {baseLength}");
        if (!SHA256.HashData(@base).AsSpan().SequenceEqual(baseSha))
            throw new InvalidDataException("kernel patch: the base module is not the one the patch was made for");
        byte[] src = @base;
        if ((flags & 1) != 0) src = ApplyRemap(@base, DecodeRemap(r));
        int n = checked((int)r.Uleb());
        var ctrl = new long[n * 3];
        long addTotal = 0, copyTotal = 0;
        for (int i = 0; i < n; i++)
        {
            ctrl[i * 3] = r.Uleb();
            ctrl[i * 3 + 1] = r.Uleb();
            ctrl[i * 3 + 2] = r.Zig();
            addTotal += ctrl[i * 3];
            copyTotal += ctrl[i * 3 + 1];
        }
        // The extra bytes are the tail of the patch; the difference runs are read while walking the controls.
        long extraStart = patchEnd - copyTotal;
        if (extraStart < r.P) throw new InvalidDataException("kernel patch: corrupt extra bytes");
        var output = new byte[checked((int)targetLength)];
        long o = 0, op = 0, dp = 0, ep = extraStart, diffAt = 0, literalEnd = r.P;
        byte[] pb = patchBuffer;
        for (int i = 0; i < n; i++)
        {
            long add = ctrl[i * 3], copy = ctrl[i * 3 + 1], seek = ctrl[i * 3 + 2];
            if (o + add + copy > output.Length || op < 0 || op + add > src.Length) throw new InvalidDataException("kernel patch: corrupt control");
            Array.Copy(src, op, output, o, add);
            // A run can continue across control entries.
            long end = dp + add;
            while (diffAt < end)
            {
                if (r.P == literalEnd)
                {
                    diffAt += r.Uleb();
                    long lit = r.Uleb();
                    literalEnd = r.P + lit;
                    if (diffAt + lit > addTotal) throw new InvalidDataException("kernel patch: corrupt difference bytes");
                    if (literalEnd > extraStart) throw new InvalidDataException("kernel patch: truncated (its difference runs reach into the extra bytes at its end)");
                }
                long changed = Math.Min(end - diffAt, literalEnd - r.P);
                if (changed <= 0) continue;
                long at = o + (diffAt - dp);
                for (long k = 0; k < changed; k++) output[at + k] = (byte)(output[at + k] + pb[r.P + k]);
                diffAt += changed;
                r.P += (int)changed;
            }
            o += add;
            op += add;
            dp = end;
            Array.Copy(pb, ep, output, o, copy);
            o += copy;
            ep += copy;
            op += seek;
        }
        if (r.P != extraStart) throw new InvalidDataException("kernel patch: bytes left between its difference runs and its extra bytes (padded?)");
        if (o != output.Length) throw new InvalidDataException("kernel patch: short output");
        if (!SHA256.HashData(output).AsSpan().SequenceEqual(targetSha))
            throw new InvalidDataException("kernel patch: the result does not match the patch's hash");
        return output;
    }

    // ---- kremap.ts ---------------------------------------------------------------------

    sealed class Remap
    {
        public int[] Funcs = [], Globals = [], Types = [];
        /// <summary>[baseStart, baseEnd, delta] triples, sorted and disjoint.</summary>
        public long[] Data = [];
    }

    static Remap DecodeRemap(Reader r)
    {
        int[] Map()
        {
            int n = checked((int)r.Uleb());
            var m = new int[n];
            long prev = -1;
            for (int i = 0; i < n; i++) m[i] = (int)(prev = prev + 1 + r.Zig());
            return m;
        }
        var remap = new Remap { Funcs = Map(), Globals = Map(), Types = Map() };
        int nd = checked((int)r.Uleb());
        var data = new long[nd * 3];
        long at = 0;
        for (int i = 0; i < nd; i++)
        {
            data[i * 3] = at += r.Uleb();
            data[i * 3 + 1] = at += r.Uleb();
            data[i * 3 + 2] = r.Zig();
        }
        remap.Data = data;
        return remap;
    }

    /// <summary>Section boundaries: (id, start, payload start, end).</summary>
    internal static List<(int Id, int Start, int Payload, int End)> Sections(byte[] w)
    {
        var result = new List<(int, int, int, int)>();
        int p = 8;
        while (p < w.Length)
        {
            int start = p, id = w[p++];
            long size = 0;
            int shift = 0;
            byte c;
            do
            {
                c = w[p++];
                size |= (long)(c & 0x7f) << shift;
                shift += 7;
            } while ((c & 0x80) != 0);
            result.Add((id, start, p, checked(p + (int)size)));
            p += (int)size;
        }
        return result;
    }

    internal static (string Name, int Data) CustomName(byte[] w, int payload, int end)
    {
        int p = payload, n = 0, shift = 0;
        byte c;
        do
        {
            c = w[p++];
            n |= (c & 0x7f) << shift;
            shift += 7;
        } while ((c & 0x80) != 0);
        if (p + n > end) throw new InvalidDataException("kernel bundle: bad custom section");
        return (Encoding.Latin1.GetString(w, p, n), p + n);
    }

    enum Imm { Func, Global, Type, BlockType, Const32, Const64, Offset }

    /// <summary>A growable output buffer that re-encodes LEB128s as kremap.ts's Out does.</summary>
    sealed class Out(int size)
    {
        public byte[] Buf = new byte[size];
        public int N;

        void Grow(int k)
        {
            if (N + k <= Buf.Length) return;
            Array.Resize(ref Buf, Math.Max(Buf.Length * 2, N + k));
        }

        public void Bytes(byte[] src, int start, int end)
        {
            int length = end - start;
            Grow(length);
            Array.Copy(src, start, Buf, N, length);
            N += length;
        }

        public void Uleb(long v)
        {
            Grow(10);
            N = WriteUleb(N, (ulong)v);
        }

        int WriteUleb(int at, ulong v)
        {
            do
            {
                byte b = (byte)(v & 0x7f);
                v >>= 7;
                if (v != 0) b |= 0x80;
                Buf[at++] = b;
            } while (v != 0);
            return at;
        }

        public int ReserveSize(int width)
        {
            Grow(width);
            int at = N;
            N += width;
            return at;
        }

        public void FinishSize(int at, int width)
        {
            int start = at + width;
            int length = N - start;
            int actual = 1;
            for (int v = length; v >= 128; v >>= 7) actual++;
            int shift = actual - width;
            // Most bodies keep their original length field width.
            if (shift != 0)
            {
                if (shift > 0) Grow(shift);
                Array.Copy(Buf, start, Buf, start + shift, N - start);
                N += shift;
            }
            WriteUleb(at, (ulong)length);
        }

        public void Sleb(long v)
        {
            Grow(11);
            for (;;)
            {
                byte b = (byte)(v & 0x7f);
                v >>= 7;
                if ((v == 0 && (b & 0x40) == 0) || (v == -1 && (b & 0x40) != 0))
                {
                    Buf[N++] = b;
                    return;
                }
                Buf[N++] = (byte)(b | 0x80);
            }
        }
    }

    delegate void ImmVisitor(Imm kind, long value, int start, int end);

    /// <summary>
    /// Walks one function body's instructions, reporting each index or address
    /// immediate (walkBody). An address is reported only within the data
    /// bounds, and only when it fits what kremap.ts reads as a number (a signed
    /// LEB128 of at most 7 bytes).
    /// </summary>
    static void WalkBody(byte[] w, int p, int end, ImmVisitor imm, long boundsLo, long boundsHi)
    {
        long Uleb()
        {
            long v = 0;
            int shift = 0;
            byte c;
            do
            {
                c = w[p++];
                v |= (long)(c & 0x7f) << shift;
                shift += 7;
            } while ((c & 0x80) != 0);
            return v;
        }
        // The value, and whether it took more than 7 bytes (a bigint upstream, never an address).
        (long Value, bool Big) Sleb()
        {
            int s0 = p;
            long v = 0;
            int shift = 0;
            byte c;
            do
            {
                c = w[p++];
                if (shift < 64) v |= (long)(c & 0x7f) << shift;
                shift += 7;
            } while ((c & 0x80) != 0);
            if ((c & 0x40) != 0 && shift < 64) v |= -1L << shift;
            return (v, p - s0 > 7);
        }
        void Address(Imm kind, long v, bool big, int start)
        {
            if (!big && v >= boundsLo && v < boundsHi) imm(kind, v, start, p);
        }
        void MemArg()
        {
            long a = Uleb();
            if ((a & 0x40) != 0) Uleb();
            int s = p;
            long o = Uleb();
            // A uleb of more than 53 bits is beyond what upstream reads exactly; no address is that large.
            Address(Imm.Offset, o, false, s);
        }
        void BlockType()
        {
            byte b = w[p];
            if (b == 0x40 || (b >= 0x6f && b <= 0x7f))
            {
                p++;
                return;
            }
            int s = p;
            long t = Sleb().Value;
            imm(Imm.BlockType, t, s, p);
        }
        long nl = Uleb();
        for (long i = 0; i < nl; i++)
        {
            Uleb();
            p++;
        }
        while (p < end)
        {
            byte op = w[p++];
            if (op <= 0x01 || op == 0x05 || op == 0x0b || op == 0x0f || op == 0x1a || op == 0x1b || (op >= 0x45 && op <= 0xc4) || op == 0xd1) continue;
            switch (op)
            {
                case 0x02: case 0x03: case 0x04: BlockType(); break;
                case 0x0c: case 0x0d: case 0x20: case 0x21: case 0x22: case 0x25: case 0x26: Uleb(); break;
                case 0x0e:
                {
                    long n = Uleb();
                    for (long i = 0; i <= n; i++) Uleb();
                    break;
                }
                case 0x10: case 0x12: case 0xd2:
                {
                    int s = p;
                    long f = Uleb();
                    imm(Imm.Func, f, s, p);
                    break;
                }
                case 0x11: case 0x13:
                {
                    int s = p;
                    long t = Uleb();
                    imm(Imm.Type, t, s, p);
                    Uleb();
                    break;
                }
                case 0x1c:
                {
                    long n = Uleb();
                    p += (int)n;
                    break;
                }
                case 0x23: case 0x24:
                {
                    int s = p;
                    long g = Uleb();
                    imm(Imm.Global, g, s, p);
                    break;
                }
                case 0x3f: case 0x40: Uleb(); break;
                case 0x41:
                {
                    int s = p;
                    var (v, big) = Sleb();
                    Address(Imm.Const32, v, big, s);
                    break;
                }
                case 0x42:
                {
                    int s = p;
                    var (v, big) = Sleb();
                    Address(Imm.Const64, v, big, s);
                    break;
                }
                case 0x43: p += 4; break;
                case 0x44: p += 8; break;
                case 0xd0: p++; break;
                case 0xfc:
                {
                    long sub = Uleb();
                    if (sub <= 7) break;
                    if (sub is 9 or 11 or 13 or 15 or 16 or 17) Uleb();
                    else if (sub is 8 or 10 or 12 or 14)
                    {
                        Uleb();
                        Uleb();
                    }
                    else throw new InvalidDataException($"kremap: unknown opcode 0xfc {sub}");
                    break;
                }
                case 0xfe:
                {
                    long sub = Uleb();
                    if (sub == 3) p++;
                    else MemArg();
                    break;
                }
                default:
                    if (op >= 0x28 && op <= 0x3e)
                    {
                        MemArg();
                        break;
                    }
                    throw new InvalidDataException($"kremap: unknown opcode 0x{op:x} at {p - 1}");
            }
        }
    }

    /// <summary>v moved by the data range that holds it, or v.</summary>
    static long MapData(long[] data, long v)
    {
        int lo = 0, hi = data.Length / 3 - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (v < data[mid * 3]) hi = mid - 1;
            else if (v >= data[mid * 3 + 1]) lo = mid + 1;
            else return v + data[mid * 3 + 2];
        }
        return v;
    }

    /// <summary>The base module with its code section's indices (and data addresses) renumbered.</summary>
    static byte[] ApplyRemap(byte[] @base, Remap m)
    {
        (int Id, int Start, int Payload, int End)? found = null;
        foreach (var s in Sections(@base))
        {
            if (s.Id == 10)
            {
                found = s;
                break;
            }
        }
        if (found is not { } code) return @base;
        int p = code.Payload;
        long Uleb()
        {
            long v = 0;
            int shift = 0;
            byte c;
            do
            {
                c = @base[p++];
                v |= (long)(c & 0x7f) << shift;
                shift += 7;
            } while ((c & 0x80) != 0);
            return v;
        }
        long n = Uleb();
        var output = new Out(@base.Length + (1 << 16));
        output.Bytes(@base, 0, code.Start + 1);
        int codeWidth = code.Payload - code.Start - 1;
        int codeSize = output.ReserveSize(codeWidth);
        output.Uleb(n);
        // The first start and the last end bound every value MapData can move.
        long boundsLo = m.Data.Length > 0 ? m.Data[0] : long.MaxValue;
        long boundsHi = m.Data.Length > 0 ? m.Data[^2] : long.MinValue;
        static long Map(int[] t, long v) => v < t.Length ? t[v] : v;
        for (long i = 0; i < n; i++)
        {
            int sizeAt = p;
            long size = Uleb();
            int start = p, end = checked(p + (int)size);
            int width = start - sizeAt;
            int functionSize = output.ReserveSize(width);
            int last = start;
            WalkBody(@base, start, end, (kind, v, s, e) =>
            {
                long nv;
                switch (kind)
                {
                    case Imm.Func: nv = Map(m.Funcs, v); break;
                    case Imm.Global: nv = Map(m.Globals, v); break;
                    case Imm.Type: case Imm.BlockType: nv = Map(m.Types, v); break;
                    case Imm.Offset: nv = MapData(m.Data, v); break;
                    default:
                        if (v <= 0 || v > 0xffffffffL) return;
                        nv = MapData(m.Data, v);
                        break;
                }
                if (nv == v) return;
                output.Bytes(@base, last, s);
                if (kind is Imm.Const32 or Imm.Const64 or Imm.BlockType) output.Sleb(nv);
                else output.Uleb(nv);
                last = e;
            }, boundsLo, boundsHi);
            output.Bytes(@base, last, end);
            output.FinishSize(functionSize, width);
            p = end;
        }
        output.FinishSize(codeSize, codeWidth);
        output.Bytes(@base, code.End, @base.Length);
        return output.Buf.AsSpan(0, output.N).ToArray();
    }
}
