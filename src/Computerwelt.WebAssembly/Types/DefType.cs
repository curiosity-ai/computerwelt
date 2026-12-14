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
using System.Linq;
using Wacs.Core.Utilities;

namespace Wacs.Core.Types
{
    public class DefType
    {
        public readonly TypeIdx DefIndex;
        private readonly int Projection;
        public readonly RecursiveType RecType;

        private int _computedHash;

        public CompositeType Expansion;

        public List<DefType> SuperTypes = null!;

        public DefType(RecursiveType recType, int proj, TypeIdx def)
        {
            RecType = recType;
            Projection = proj;
            DefIndex = def;
            Expansion = RecType.SubTypes[Projection].Body;

            var hash = new StableHash();
            hash.Add(nameof(DefType));
            _computedHash = hash.ToHashCode();
        }

        public SubType Unroll => RecType.SubTypes[Projection];

        public void ComputeHash()
        {
            var hash = new StableHash();
            hash.Add(nameof(DefType));
            hash.Add(RecType.GetHashCode());
            hash.Add(Projection);
            _computedHash = hash.ToHashCode();
        }

        public override int GetHashCode() => _computedHash;

        /// <summary>
        /// Computerwelt: the type's canonical identity (<see cref="TypeCanonicalizer"/>), set when the
        /// module's types are unrolled. Equivalence and subtyping are decided on it, never on a hash:
        /// the hash is a 32-bit sum that colliding types share.
        /// </summary>
        public CanonicalType Canonical = null!;

        /// <summary>
        /// https://webassembly.github.io/gc/core/bikeshed/index.html#defined-types⑤
        /// https://webassembly.github.io/gc/core/bikeshed/index.html#rolling-and-unrolling①
        /// Computerwelt: on canonical types (whatever module either comes from), without recursion.
        /// </summary>
        public bool Matches(DefType other, TypesSpace? types) => Canonical.IsSubtypeOf(other.Canonical);

        /// <summary>Computerwelt: whether both are the same type (iso-recursive equivalence).</summary>
        public bool Equivalent(DefType other) => ReferenceEquals(Canonical, other.Canonical);
    }
}