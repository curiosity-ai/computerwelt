#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-2.0-or-later
# Copyright (C) 2026 Jeremy Su
"""Check a complete one-kernel report of x86-kernel-bench.mjs and print its medians.

The engines pick the table. "native" alone (from x86-perf-workloads.py):
the native x86 front end's medians, per phase. "x86-64" and "aarch64" (from
isa-perf-workloads.py): first/later medians of both ISAs and their ratio,
x86-64 time / AArch64 time (above one favors AArch64).
"""
import argparse
from collections import Counter
import itertools
import json
import math
from pathlib import Path
import re
from statistics import median

PHASES = ("first", "later")


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("report", type=Path)
    p.add_argument("--json", type=Path, help="ISA reports: also save numeric summaries and ranges")
    a = p.parse_args()

    def require(condition, reason):
        if not condition:
            p.error(reason)

    report = json.loads(a.report.read_text())
    spec = report["spec"]
    require(report.get("timingEligible") is True and not spec.get("diagnostic") and not spec.get("profiles"),
            "diagnostic timings are excluded")
    require(len(spec["kernels"]) == 1, "use one common kernel for all engines")
    kernel = spec["kernels"][0]["name"]
    rounds = spec.get("rounds", 3)
    require(isinstance(rounds, int) and rounds >= 3, "at least three boots required")
    workloads = [w["name"] for w in spec["workloads"]]
    engines = [e["name"] for e in spec["engines"]]
    require(workloads and len(set(workloads)) == len(workloads) and len(set(engines)) == len(engines),
            "distinct workload and engine names required")
    isa = set(engines) == {"x86-64", "aarch64"}
    if not isa:
        require(engines == ["native"], "engines must be x86-64 and aarch64, or native alone")
        require(a.json is None, "--json is for ISA reports")
    references = {r["name"]: r for r in report.get("references", [])}
    if isa:
        require(set(references) == set(workloads) and len(report["references"]) == len(workloads),
                "incomplete or duplicate physical references")

    expected = set(itertools.product(workloads, engines, PHASES, range(rounds)))
    samples = {}
    for s in report["samples"]:
        key = (s["workload"], s["engine"], s["phase"], s["round"])
        require(s["kernel"] == kernel and key in expected and key not in samples, f"unexpected or duplicate sample {key}")
        require(not s.get("warnings") and s["jit"]["failed"] == 0, f"host warning or JIT failure in {key}")
        require(not s.get("profile") and not s.get("kwemu") and not s.get("kwemuBefore"), f"instrumented sample {key}")
        require(isinstance(s["ms"], (float, int)) and math.isfinite(s["ms"]) and s["ms"] > 0, f"invalid elapsed time in {key}")
        if isa:
            ref = references[s["workload"]]
            require(s.get("valid") is True and not s.get("error") and s.get("signal") is None
                    and s["status"] == ref["status"] and s["comparedSha256"] == ref["sha256"],
                    f"invalid execution or output in {key}")
            require(s["jitBefore"]["failed"] == 0, f"host JIT failure in {key}")
        samples[key] = s
    require(samples.keys() == expected, "incomplete sample matrix")
    consoles = report["consoles"]
    require(Counter((c["kernel"], c["round"]) for c in consoles) == Counter((kernel, r) for r in range(rounds)),
            "incomplete or repeated boot records")
    require(all(not c["warnings"] and not re.search(r"Kernel panic|BUG:|Bad page map", c.get("text", ""))
                for c in consoles), "boot failure or host warning during boot")
    if isa:
        expected_setups = Counter((r, kernel, tuple(command)) for r in range(rounds) for command in spec["setup"])
        setups = report.get("setups", [])
        require(Counter((s["round"], s["kernel"], tuple(s["command"])) for s in setups) == expected_setups
                and all(s["status"] == 0 for s in setups), "incomplete or unsuccessful setup")
        isa_table(a, workloads, samples, rounds)
    else:
        require(all(s["valid"] for s in samples.values()), "native execution failed its output or exit checks")
        native_table(workloads, samples, rounds)


def isa_table(a, workloads, samples, rounds):
    summary = []
    print("Times are first/later medians in milliseconds; ratio > 1 favors AArch64.\n")
    print("| Workload | AArch64 | x86-64 | x86-64 / AArch64 |")
    print("| --- | ---: | ---: | ---: |")
    for name in workloads:
        cells = {"aarch64": [], "x86-64": [], "ratio": []}
        for phase in PHASES:
            row = {"workload": name, "phase": phase}
            for engine in ("aarch64", "x86-64"):
                times = [samples[name, engine, phase, r]["ms"] for r in range(rounds)]
                row[engine] = dict(median=median(times), minimum=min(times), maximum=max(times))
                cells[engine].append(f'{row[engine]["median"]:.2f}')
            row["ratio"] = row["x86-64"]["median"] / row["aarch64"]["median"]
            cells["ratio"].append(f'{row["ratio"]:.2f}')
            summary.append(row)
        print(f'| {name} | {" / ".join(cells["aarch64"])} | {" / ".join(cells["x86-64"])} | {" / ".join(cells["ratio"])} |')
    if a.json:
        a.json.write_text(json.dumps(summary, indent=2) + "\n")


def native_table(workloads, samples, rounds):
    print("| Workload | Phase | Median (ms) | Minimum (ms) | Maximum (ms) |")
    print("| --- | --- | ---: | ---: | ---: |")
    for workload, phase in itertools.product(workloads, PHASES):
        times = [samples[workload, "native", phase, r]["ms"] for r in range(rounds)]
        print(f"| {workload} | {phase} | {median(times):.2f} | {min(times):.2f} | {max(times):.2f} |")


if __name__ == "__main__":
    main()
