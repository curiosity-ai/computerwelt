// Computerwelt: canonical (iso-recursive) type identity.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Wacs.Core.Types.Defs;

namespace Wacs.Core.Types
{
    /// <summary>
    /// Computerwelt: a defined type's canonical identity (V8: its canonical type index,
    /// the spec's iso-recursive type equivalence). Two defined types are equivalent
    /// exactly when they are the same <see cref="CanonicalType"/> object, whichever
    /// module (and runtime) they come from: a rec group is interned by its structure,
    /// with the types it refers to outside itself compared by their own canonical
    /// object, so equivalence is decided by structure, never by a hash.
    /// Subtyping is the canonical declared-supertype chain, held as an array indexed by
    /// depth (V8's and Wasmtime's supertype vectors), so a check is one load and one
    /// reference compare, and no chain is walked recursively.
    /// </summary>
    public sealed class CanonicalType
    {
        /// <summary>V8: kV8MaxRttSubtypingDepth, the deepest declared supertype chain.</summary>
        public const int MaxSubtypingDepth = 63;

        internal readonly CanonicalRecGroup Group;
        internal readonly int Projection;

        /// <summary>The supertype chain from its root (index 0) to this type (index <see cref="Depth"/>).</summary>
        CanonicalType[] _supers = null!;

        /// <summary>The number of declared supertypes above this type.</summary>
        public int Depth { get; private set; }

        /// <summary>
        /// Why the type cannot be valid, whatever module declares it (its supertype comes after
        /// it in its group, or its chain is deeper than <see cref="MaxSubtypingDepth"/>); null if none.
        /// </summary>
        public string? Invalid { get; private set; }

        internal CanonicalType(CanonicalRecGroup group, int projection)
        {
            Group = group;
            Projection = projection;
        }

        internal void SetSuper(CanonicalType? super, string? invalid)
        {
            if (invalid is null && super is not null)
            {
                if (super.Invalid is not null) invalid = super.Invalid;
                else if (super.Depth + 1 > MaxSubtypingDepth)
                    invalid = $"subtyping depth is greater than allowed (max {MaxSubtypingDepth})";
            }
            Invalid = invalid;
            if (invalid is not null || super is null)
            {
                // An invalid type is a subtype of itself only (validation refuses it).
                Depth = 0;
                _supers = [this];
                return;
            }
            Depth = super.Depth + 1;
            var supers = new CanonicalType[Depth + 1];
            Array.Copy(super._supers, supers, Depth);
            supers[Depth] = this;
            _supers = supers;
        }

        /// <summary>Whether this type is <paramref name="other"/> or declares it, directly or not, as a supertype.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsSubtypeOf(CanonicalType other)
        {
            if (ReferenceEquals(this, other)) return true;
            CanonicalType[] supers = _supers;
            int d = other.Depth;
            return (uint)d < (uint)supers.Length && ReferenceEquals(supers[d], other);
        }
    }

    /// <summary>Computerwelt: an interned rec group: its canonical types, and the canonical types it refers to.</summary>
    internal sealed class CanonicalRecGroup
    {
        internal readonly CanonicalType[] Types;
        /// <summary>Held so that what the group's structure refers to stays the object its key names.</summary>
        internal readonly CanonicalType[] Externals;

        internal CanonicalRecGroup(int count, CanonicalType[] externals)
        {
            Externals = externals;
            Types = new CanonicalType[count];
            for (int i = 0; i < count; i++) Types[i] = new CanonicalType(this, i);
        }
    }

    /// <summary>
    /// Computerwelt: the interning table of rec groups (V8: TypeCanonicalizer). Process-wide,
    /// because equivalence is a property of structure alone and modules are validated before
    /// any runtime sees them; a group is held weakly, so the table holds what live modules
    /// declare and a guest generating types cannot grow it past what it keeps alive.
    /// </summary>
    public static class TypeCanonicalizer
    {
        // Tokens of a group's structure: an abstract value type is its ValType (negative),
        // a reference to a type is a tag and an index (in the group, or in its externals).
        const long TagRecGroup = 1L << 40;
        const long TagSub = 2L << 40;
        const long TagFunc = 3L << 40;
        const long TagStruct = 4L << 40;
        const long TagArray = 5L << 40;
        const long TagCont = 6L << 40;
        const long TagInternal = 7L << 40;
        const long TagExternal = 8L << 40;
        const long TagField = 9L << 40;
        const long TagOther = 10L << 40;

        sealed class Key : IEquatable<Key>
        {
            public readonly long[] Tokens;
            public readonly CanonicalType[] Externals;
            readonly int _hash;

            public Key(long[] tokens, CanonicalType[] externals)
            {
                Tokens = tokens;
                Externals = externals;
                var h = new HashCode();
                foreach (long t in tokens) h.Add(t);
                foreach (CanonicalType e in externals) h.Add(RuntimeHelpers.GetHashCode(e));
                _hash = h.ToHashCode();
            }

            public bool Equals(Key? other)
            {
                if (other is null || other._hash != _hash) return false;
                if (!Tokens.AsSpan().SequenceEqual(other.Tokens)) return false;
                if (Externals.Length != other.Externals.Length) return false;
                for (int i = 0; i < Externals.Length; i++)
                {
                    if (!ReferenceEquals(Externals[i], other.Externals[i])) return false;
                }
                return true;
            }

            public override bool Equals(object? obj) => obj is Key k && Equals(k);
            public override int GetHashCode() => _hash;
        }

        static readonly Dictionary<Key, WeakReference<CanonicalRecGroup>> s_groups = new();
        static int s_sweepAt = 1024;

        /// <summary>The number of interned groups (live or not yet swept), for tests.</summary>
        internal static int Count
        {
            get { lock (s_groups) return s_groups.Count; }
        }

        /// <summary>
        /// Canonicalizes the rec group whose first type is <paramref name="defs"/>[<paramref name="first"/>]
        /// (the types before it already canonical) and sets each of its defined types' canonical type.
        /// </summary>
        internal static void Canonicalize(RecursiveType recType, List<DefType> defs, int first)
        {
            var tokens = new List<long>();
            var externals = new List<CanonicalType>();
            SubType[] subs = recType.SubTypes;
            tokens.Add(TagRecGroup | (uint)subs.Length);
            foreach (SubType sub in subs)
            {
                tokens.Add(TagSub | (sub.Final ? 1L : 0L));
                tokens.Add(sub.SuperTypeIndexes.Length);
                foreach (TypeIdx super in sub.SuperTypeIndexes)
                    AddIndex(super.Value, 0, first, defs, tokens, externals);
                switch (sub.Body)
                {
                    case FunctionType ft:
                        tokens.Add(TagFunc | (uint)ft.ParameterTypes.Types.Length);
                        foreach (ValType t in ft.ParameterTypes.Types) AddValType(t, first, defs, tokens, externals);
                        tokens.Add(ft.ResultType.Types.Length);
                        foreach (ValType t in ft.ResultType.Types) AddValType(t, first, defs, tokens, externals);
                        break;
                    case StructType st:
                        tokens.Add(TagStruct | (uint)st.FieldTypes.Length);
                        foreach (FieldType f in st.FieldTypes) AddField(f, first, defs, tokens, externals);
                        break;
                    case ArrayType at:
                        tokens.Add(TagArray);
                        AddField(at.ElementType, first, defs, tokens, externals);
                        break;
                    case ContType ct:
                        tokens.Add(TagCont);
                        AddValType(ct.FuncTypeRef, first, defs, tokens, externals);
                        break;
                    default:
                        throw new FormatException($"Unknown composite type {sub.Body}");
                }
            }

            var key = new Key(tokens.ToArray(), externals.ToArray());
            CanonicalRecGroup group;
            lock (s_groups)
            {
                if (!s_groups.TryGetValue(key, out WeakReference<CanonicalRecGroup>? weak) || !weak.TryGetTarget(out group!))
                {
                    group = new CanonicalRecGroup(subs.Length, key.Externals);
                    for (int i = 0; i < subs.Length; i++)
                    {
                        CanonicalType? super = null;
                        string? invalid = null;
                        TypeIdx[] supers = subs[i].SuperTypeIndexes;
                        if (supers.Length > 0)
                        {
                            int y = supers[0].Value;
                            if (y >= first + i) invalid = $"supertype {y} of type {first + i} is not defined before it";
                            else super = y >= first ? group.Types[y - first] : defs[y].Canonical;
                        }
                        group.Types[i].SetSuper(super, invalid);
                    }
                    s_groups[key] = new WeakReference<CanonicalRecGroup>(group);
                    if (s_groups.Count >= s_sweepAt) Sweep();
                }
            }
            for (int i = 0; i < subs.Length; i++) defs[first + i].Canonical = group.Types[i];
        }

        static void Sweep()
        {
            var dead = new List<Key>();
            foreach (var (k, weak) in s_groups)
            {
                if (!weak.TryGetTarget(out _)) dead.Add(k);
            }
            foreach (Key k in dead) s_groups.Remove(k);
            s_sweepAt = Math.Max(1024, s_groups.Count * 2);
        }

        static void AddField(FieldType f, int first, List<DefType> defs, List<long> tokens, List<CanonicalType> externals)
        {
            tokens.Add(TagField | (byte)f.Mut);
            AddValType(f.StorageType, first, defs, tokens, externals);
        }

        static void AddValType(ValType t, int first, List<DefType> defs, List<long> tokens, List<CanonicalType> externals)
        {
            if (t.IsDefType())
            {
                AddIndex(t.Index().Value, (int)(t & ValType.NullableRef), first, defs, tokens, externals);
            }
            else
            {
                tokens.Add(TagOther);
                tokens.Add((int)t);
            }
        }

        static void AddIndex(int index, int flags, int first, List<DefType> defs, List<long> tokens, List<CanonicalType> externals)
        {
            if (index >= defs.Count)
                throw new FormatException("Types cannot forward-declare beyond the recursive block.");
            if (index >= first)
            {
                tokens.Add(TagInternal | (uint)flags);
                tokens.Add(index - first);
            }
            else
            {
                tokens.Add(TagExternal | (uint)flags);
                tokens.Add(externals.Count);
                externals.Add(defs[index].Canonical);
            }
        }
    }
}

namespace Wacs.Core.Runtime.Types
{
    using Wacs.Core.Types;
    using Wacs.Core.Types.Defs;

    /// <summary>Computerwelt: the signature check of an indirect call, on canonical types.</summary>
    public static class SignatureCheck
    {
        /// <summary>The defined type of a store function, if it has one (a wasm function always does).</summary>
        public static DefType? DefTypeOf(IFunctionInstance function) => function switch
        {
            FunctionInstance f => f.DefType,
            HostFunction { DefType: { } d } => d,
            _ => null,
        };

        /// <summary>
        /// Whether <paramref name="function"/> (of any module, or the host) may be called as
        /// <paramref name="expected"/> (a type of the module whose <paramref name="types"/> are given):
        /// by canonical type when it has a defined type; else (a host function) structurally, which is
        /// only sound for a signature that names no type index (an index of which module?), so one that
        /// does never matches.
        /// </summary>
        public static bool Matches(IFunctionInstance function, DefType expected, TypesSpace types)
        {
            if (DefTypeOf(function) is { } actual) return actual.Matches(expected, types);
            if (expected.Expansion is not FunctionType ft) return false;
            FunctionType host = function.Type;
            foreach (ValType t in host.ParameterTypes.Types) if (t.IsDefType()) return false;
            foreach (ValType t in host.ResultType.Types) if (t.IsDefType()) return false;
            return host.Matches(ft, types);
        }
    }

    /// <summary>
    /// Computerwelt: value types of two modules compared (an import's against the exported
    /// entity's). A type index means a type of its own module, so each side's defined type is
    /// given resolved, and two are compared by canonical type, never by index.
    /// </summary>
    public static class CrossModuleTypes
    {
        /// <summary>Resolves a value type's defined type in its own module's <paramref name="types"/> (null for none).</summary>
        public static DefType? Resolve(ValType t, TypesSpace types) =>
            t.IsDefType() && types.Contains(t.Index()) ? types[t.Index()] : null;

        /// <summary>Whether <paramref name="a"/> (whose defined type is <paramref name="aDef"/>) is a subtype of <paramref name="b"/> (<paramref name="bDef"/>).</summary>
        public static bool Matches(ValType a, DefType? aDef, ValType b, DefType? bDef)
        {
            if (a.IsDefType() && aDef is null) return false;
            if (b.IsDefType() && bDef is null) return false;
            if (!a.IsDefType() && !b.IsDefType()) return a.Matches(b, null);
            if (!a.IsRefType() || !b.IsRefType()) return false;
            if (a.IsNullable() && !b.IsNullable()) return false;
            if (aDef is not null && bDef is not null) return aDef.Matches(bDef, null);
            if (aDef is not null)
            {
                // A defined type is below the abstract type of its kind.
                ValType kind = aDef.Expansion switch
                {
                    StructType => ValType.Struct,
                    ArrayType => ValType.Array,
                    FunctionType => ValType.FuncRef,
                    ContType => ValType.ContRef,
                    _ => ValType.Bot,
                };
                if (kind == ValType.Bot) return false;
                if (!a.IsNullable()) kind = kind.AsNonNullable();
                return kind.Matches(b, null);
            }
            // An abstract type is below a defined one only if it is the bottom of its hierarchy.
            ValType bottom = bDef!.Expansion switch
            {
                StructType or ArrayType => ValType.None,
                FunctionType => ValType.NoFunc,
                ContType => ValType.NoCont,
                _ => ValType.Bot,
            };
            return a == ValType.Bot || (bottom != ValType.Bot && a.AsNullable() == bottom);
        }

        /// <summary>Whether both are the same type (a mutable global's, a table's element type).</summary>
        public static bool Equivalent(ValType a, DefType? aDef, ValType b, DefType? bDef) =>
            Matches(a, aDef, b, bDef) && Matches(b, bDef, a, aDef);
    }
}
