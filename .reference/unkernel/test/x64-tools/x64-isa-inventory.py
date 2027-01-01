# SPDX-License-Identifier: GPL-2.0-or-later
# Copyright (C) 2026 Jeremy Su
"""Build an offline Intel XED inventory, separate from the emulated CPU.

Run this host tool where compilation is allowed. XED supplies independent
encoding data, not an execution backend or a semantic correctness verdict.
Unprobed templates stay visible and are never counted as passing coverage.
"""
import argparse
import collections
import hashlib
import json
from pathlib import Path
import re
import subprocess

BASELINE = """I86 I186 I286PROTECTED I286REAL I386 I486 I486REAL
PENTIUMREAL PPRO PPRO_UD0_LONG PPRO_UD0_SHORT CMOV FAT_NOP PREFETCH_NOP
RDPMC SEP LONGMODE X87 FCMOV FCOMI PENTIUMMMX SSE2MMX SSE SSE2
SSEMXCSR SSE_PREFETCH FXSAVE FXSAVE64 CLFSH PAUSE""".split()
FEATURES = {
    "sse3": ["SSE3", "SSE3X87"],
    "pclmulqdq": ["PCLMULQDQ"], "ssse3": ["SSSE3", "SSSE3MMX"],
    "fma": ["FMA"], "cx16": ["CMPXCHG16B"], "sse4_1": ["SSE4"],
    "sse4_2": ["SSE42"], "movbe": ["MOVBE"], "popcnt": ["POPCNT"],
    "aes": ["AES", "AVXAES"], "xsave": ["XSAVE"], "avx": ["AVX"],
    "f16c": ["F16C"], "rdrand": ["RDRAND"], "bmi1": ["BMI1"],
    "avx2": ["AVX2", "AVX2GATHER"], "bmi2": ["BMI2"], "rdseed": ["RDSEED"],
    "sha": ["SHA"], "lzcnt": ["LZCNT"], "lahf_lm": ["LAHF"],
    "xsaveopt": ["XSAVEOPT"], "xsavec": ["XSAVEC"], "fsgsbase": ["RDWRFSGS"],
    "ia32": [],
}
# CPUID also advertises RDTSCP and RDPID unconditionally, outside the
# feature-mask enum.
FIXED_EXTRA = ["RDTSCP", "RDPID"]


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--xed", required=True, type=Path)
    parser.add_argument("--out", required=True, type=Path)
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[2]
    xed, out = args.xed.resolve(), args.out.resolve()
    out.mkdir(parents=True, exist_ok=True)
    enum = re.search(r"pub const Feature = enum\(u6\) \{(.*?)\n\};", (root / "src/x64/state.zig").read_text(), re.S)
    declared = set(re.findall(r"^\s*(\w+)\s*=", enum[1], re.M))
    if declared != set(FEATURES):
        raise RuntimeError(f"feature inventory drift: missing={declared-set(FEATURES)}, stale={set(FEATURES)-declared}")
    selected = sorted(set(BASELINE + FIXED_EXTRA + [s for sets in FEATURES.values() for s in sets]))
    (out / "isa-sets.txt").write_text("\n".join(selected) + "\n")
    binary = out / "xed-inventory"
    subprocess.run(["cc", "-O2", "-Wall", "-Wextra", "-I" + str(xed / "obj/wkit/include/xed"),
                    str(root / "test/x64-tools/x64-xed-inventory.c"), str(xed / "obj/libxed.a"), "-o", str(binary)], check=True)
    table = out / "all-templates.tsv"
    with table.open("w") as stream:
        subprocess.run([str(binary)], stdout=stream, check=True)
    templates = []
    for line in table.read_text().splitlines():
        fields = line.split("\t")
        if fields[3] not in selected:
            continue
        templates.append(dict(index=int(fields[0]), mnemonic=fields[1], iform=fields[2], isa_set=fields[3],
                              extension=fields[4], category=fields[5], ring0=fields[6] == "1",
                              operands=fields[7].split(";"), attributes=fields[8].strip(",").split(",")))
    cases = out / "encodings.tsv"
    with (out / "generation.log").open("w") as log:
        subprocess.run([str(binary), "--encodings", str(out / "isa-sets.txt"), str(cases)], stderr=log, check=True)
    probed = set()
    modes = collections.Counter()
    with cases.open() as stream:
        for line in stream:
            fields = line.rstrip().split("\t")
            probed.add(int(fields[8]))
            modes[fields[0]] += 1
    revision = subprocess.check_output(["git", "-C", str(xed), "rev-parse", "HEAD"], text=True).strip()
    result = dict(source="https://github.com/intelxed/xed", source_license="Apache-2.0",
                  revision=revision, declared_features=sorted(declared), isa_sets=selected,
                  templates=len(templates), distinct_iforms=len({t["iform"] for t in templates}),
                  representatives=dict(modes), templates_probed=len(probed),
                  unprobed_templates=[t for t in templates if t["index"] not in probed],
                  coverage_limit="Encoding inventory and sampled representatives; not semantic correctness or exhaustive prefix/register/input coverage.",
                  templates_sha256=digest(table), encodings_sha256=digest(cases))
    (out / "target-templates.json").write_text(json.dumps(templates, indent=2) + "\n")
    (out / "summary.json").write_text(json.dumps(result, indent=2) + "\n")
    print(json.dumps({k: v for k, v in result.items() if k != "unprobed_templates"}, indent=2))
    print(f"Unprobed templates: {len(result['unprobed_templates'])}; preserved in summary.json")


if __name__ == "__main__":
    main()
