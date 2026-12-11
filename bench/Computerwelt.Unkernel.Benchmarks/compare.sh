#!/usr/bin/env bash
# Runs the workloads on Computerwelt.Unkernel and on the original unkernel
# (Node, with and without kwemu's JIT), and prints a table of the last
# round's times (the steady state) and the first boot.
#
#   UNKERNEL_PKG=/path/to/unkernel/package bench/Computerwelt.Unkernel.Benchmarks/compare.sh [rounds]
#
# The SDK needs JSPI: Node 24 with --experimental-wasm-jspi (the default
# NODE_FLAGS), or a Node where it has shipped (NODE_FLAGS=""). NODE picks
# the binary.
#
# The C# side runs as built (--no-build): build it, then build/build-image.sh --no-build,
# before calling this. A build here would give Computerwelt.WebAssembly a new identity
# after every commit, and the code image built for the old one would be refused, which
# turns the first-boot row into a measurement of compiling the kernel at run time.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
rounds="${1:-3}"
out="$(mktemp -d)"
node="${NODE:-node}"
flags="${NODE_FLAGS---experimental-wasm-jspi}"
dotnet run -c Release --no-build --project "$here" -- --rounds "$rounds" > "$out/cs.jsonl"
dotnet run -c Release --no-build --project "$here" -- --rounds "$rounds" --no-jit > "$out/csnojit.jsonl"
"$node" $flags "$here/node/bench.mjs" --rounds "$rounds" > "$out/node.jsonl"
"$node" $flags "$here/node/bench.mjs" --rounds "$rounds" --no-jit > "$out/nodejit.jsonl"
cat "$out"/*.jsonl > "$out/all.jsonl"
node -e '
const rows = require("fs").readFileSync(process.argv[1], "utf8").trim().split("\n").map(JSON.parse);
const engines = [...new Set(rows.map(r => r.engine))];
const names = [...new Set(rows.map(r => r.name))];
const last = Math.max(...rows.map(r => r.round));
const cell = (e, n, round) => rows.find(r => r.engine === e && r.name === n && r.round === round);
console.log(["workload (ms)", ...engines].join(" | "));
for (const n of names) for (const round of n === "boot to first exec" ? [1, last] : [n === "load module" ? 0 : last]) {
  const label = n === "boot to first exec" ? `${n} (round ${round})` : n;
  console.log([label, ...engines.map(e => { const c = cell(e, n, round); return c ? `${c.ms}${c.note && !c.note.startsWith("instantiate") ? " (" + c.note + ")" : ""}` : "-"; })].join(" | "));
}' "$out/all.jsonl"
echo "raw results: $out"
