#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-2.0-or-later
# Copyright (C) 2026 Jeremy Su
"""Prepare native AArch64/x86-64 comparisons from an existing application spec.

Use matching platform roots from the same pinned Python and Node image indexes.
All guest files are copied into disposable RAM by x86-kernel-bench.mjs.
"""
import argparse
import hashlib
import json
from pathlib import Path
import shlex
import shutil
import subprocess

p = argparse.ArgumentParser(description=__doc__)
p.add_argument("base", type=Path, help="one-kernel x86-perf-workloads.py specification")
p.add_argument("out", type=Path)
p.add_argument("--python-arm64", required=True, type=Path)
p.add_argument("--node-arm64", required=True, type=Path)
p.add_argument("--coremark-source", required=True, type=Path)
p.add_argument("--zig", default="zig")
a = p.parse_args()
spec = json.loads(a.base.read_text())
if len(spec["kernels"]) != 1 or spec.get("profiles") or spec.get("diagnostic"):
    p.error("use one ordinary, uninstrumented kernel")
if a.out.exists() and any(a.out.iterdir()):
    p.error("choose an empty output directory")
revision = "1f483d5b8316753a742cbf5590caf5bd0a4e4777"
if subprocess.check_output(["git", "-C", str(a.coremark_source), "rev-parse", "HEAD"], text=True).strip() != revision:
    p.error("unexpected CoreMark revision")
if subprocess.check_output(["git", "-C", str(a.coremark_source), "status", "--porcelain"]):
    p.error("CoreMark source has local changes")


def packages(image):
    result = {}
    for block in (image / "var/lib/dpkg/status").read_text().split("\n\n"):
        fields = dict(line.split(": ", 1) for line in block.splitlines() if ": " in line and not line.startswith(" "))
        if fields.get("Status") == "install ok installed":
            result[fields["Package"]] = fields["Version"]
    return result


def elf(image, name, machine):
    with (image / name.lstrip("/")).open("rb") as binary:
        data = binary.read(20)
    if data[:6] != b"\x7fELF\x02\x01" or int.from_bytes(data[18:20], "little") != machine:
        p.error(f"unexpected ELF architecture: {image / name.lstrip('/')}")


roots = {
    "python": {"x86-64": Path(spec["mounts"]["/mnt/python"]), "aarch64": a.python_arm64},
    "node": {"x86-64": Path(spec["mounts"]["/mnt/node"]), "aarch64": a.node_arm64},
}
software = {}
for family, images in roots.items():
    markers = {arch: json.loads((image / ".oci-manifest.json").read_text()) for arch, image in images.items()}
    if markers["x86-64"]["index"] != markers["aarch64"]["index"]:
        p.error(f"{family}: platform roots must come from the same image index")
    versions = {arch: packages(image) for arch, image in images.items()}
    for name in ("libc6", "zlib1g", "coreutils", "dash", "gzip"):
        if versions["x86-64"].get(name) != versions["aarch64"].get(name):
            p.error(f"{family}: package versions differ for {name}")
    binary = "/usr/local/bin/python3" if family == "python" else "/usr/local/bin/node"
    for arch, machine in (("x86-64", 62), ("aarch64", 183)):
        elf(images[arch], binary, machine)
    software[family] = {"images": markers, "packages": versions}

bench = a.out / "assets/bench"
bench.mkdir(parents=True)
old_bench = Path(spec["mounts"]["/mnt/assets"]) / "bench"
for name in ("python-loop.py", "python-mix.py", "cpu.js", "node-crypto.cjs", "spawn.sh", "data8m.bin", "data4m.bin", "numbers.txt"):
    shutil.copyfile(old_bench / name, bench / name)
for arch, target, cpu in (("x86-64", "x86_64-linux-musl", "x86_64"), ("aarch64", "aarch64-linux-musl", "generic")):
    source = a.coremark_source
    command = [a.zig, "cc", "-target", target, "-mcpu=" + cpu, "-O2", "-static",
               "-DITERATIONS=3000", "-DPERFORMANCE_RUN=1", "-DVALIDATION_RUN=0", "-DMULTITHREAD=1",
               "-DUSE_PTHREAD=0", "-DUSE_FORK=0", "-DUSE_SOCKET=0", '-DFLAGS_STR="-O2"',
               "-I" + str(source), "-I" + str(source / "posix"),
               *[str(source / name) for name in ("core_main.c", "core_list_join.c", "core_matrix.c", "core_state.c", "core_util.c", "posix/core_portme.c")],
               "-o", str(bench / ("coremark-" + arch))]
    subprocess.run(command, check=True)
    software["coremark-" + arch] = {"revision": revision, "command": command}

spec["engines"] = [{"name": arch, "roots": {"/" + family: "/" + family + "-" + arch for family in roots}}
                   for arch in ("x86-64", "aarch64")]
old_assets = spec["mounts"]["/mnt/assets"]
spec["mounts"] = {"/mnt/assets": old_assets, "/mnt/bench": str(bench)}
spec["setup"] = []
for family, images in roots.items():
    for arch, image in images.items():
        dest = "/" + family + "-" + arch
        mount = "/mnt/" + family + "-" + arch
        spec["mounts"][mount] = str(image)
        # x86 roots need the A64 command wrapper's loader and libraries.
        # A64 roots retain their own distribution libraries.
        libraries = f"cp -a /mnt/assets/lib/. {dest}/lib/ && " if arch == "x86-64" else ""
        command = (f"mkdir -p {dest} && cp -a {mount}/. {dest}/ && " + libraries +
                   f"cp -L /mnt/assets/usr/bin/kw-arm-sh {dest}/usr/bin/kw-arm-sh && "
                   f"cp -a /mnt/bench {dest}/bench && cp {dest}/bench/coremark-{arch} {dest}/bench/coremark && "
                   f"mkdir -p {dest}/proc {dest}/sys {dest}/dev && "
                   f"mount --bind /proc {dest}/proc && mount --bind /sys {dest}/sys && mount --bind /dev {dest}/dev")
        spec["setup"].append(["sh", "-c", command])

# Fail before timing if the actual language or compression-library versions
# differ. Record both outputs in the benchmark report's setup results.
for family, command in (
    ("python", ["/usr/local/bin/python3", "-c", "import sys,zlib; print(sys.version.split()[0], zlib.ZLIB_VERSION, zlib.ZLIB_RUNTIME_VERSION)"]),
    ("node", ["/usr/local/bin/node", "-p", "JSON.stringify(process.versions)"]),
):
    commands = [shlex.join(["chroot", "/" + family + "-" + arch, *command]) for arch in ("x86-64", "aarch64")]
    spec["setup"].append(["sh", "-c", f'x=$({commands[0]}) && y=$({commands[1]}) && printf "%s\\n%s\\n" "$x" "$y" && test "$x" = "$y"'])
for workload in spec["workloads"]:
    if workload["name"] == "coremark3000":
        workload["root"] = "/python"
        workload["argv"][0] = "/bench/coremark"
        workload["host"]["file"] = str(bench / "coremark-x86-64")
spec["env"] = {"LC_ALL": "C", "PYTHONHASHSEED": "0"}
spec["software"] = software
spec["inputs"] = [str(f) for images in roots.values() for image in images.values()
                  for f in sorted(image.rglob("*")) if f.is_file() and not f.is_symlink()]
spec["inputs"] += [str(old_bench / name) for name in ("python-loop.py", "python-mix.py", "cpu.js", "node-crypto.cjs", "spawn.sh", "data8m.bin", "data4m.bin", "numbers.txt")]
spec["inputs"] += [str(f) for directory in ("lib", "usr/bin") for f in sorted((Path(old_assets) / directory).rglob("*"))
                   if f.is_file() and not f.is_symlink()]
spec["inputManifest"] = str(a.out / "inputs.sha256")
with (a.out / "inputs.sha256").open("w") as manifest:
    for f in sorted(bench.rglob("*")):
        manifest.write(hashlib.sha256(f.read_bytes()).hexdigest() + "  " + str(f.relative_to(a.out)) + "\n")
(a.out / "applications.json").write_text(json.dumps(spec, indent=2) + "\n")
print(a.out / "applications.json")
